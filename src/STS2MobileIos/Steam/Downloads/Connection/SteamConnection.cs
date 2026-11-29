using ProtoBuf;
using System.Runtime.ExceptionServices;
using SteamKit2;
using SteamKit2.Discovery;
using STS2MobileIos.Steam.Downloads.Abstractions;
using STS2MobileIos.Steam.Downloads.Lobby;
using STS2MobileIos.Steam.Downloads.Network;

namespace STS2MobileIos.Steam.Downloads.Connection;

/// <summary>
/// The signed-in Steam connection. It connects on first use, disconnects after a quiet period, and
/// reconnects with exponential backoff, so callers never manage the socket themselves.
/// </summary>
/// <remarks>
/// Connecting fetches the restricted directory, then tries at most three distinct endpoints,
/// each for up to <see cref="ConnectTimeout"/>. Callers on the UI thread use <see cref="Task.Run(Func{Task})"/>.
/// </remarks>
public sealed class SteamConnection : ILobbyConnection, IDisposable
{
    private const string Tag = "Connection";
    private static readonly TimeSpan DirectoryTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CallbackPollInterval = TimeSpan.FromMilliseconds(25);
    private static readonly TimeSpan CallbackThreadJoin = TimeSpan.FromSeconds(2);
    private const int InitialBackoffMs = 2000;
    private const int MaxBackoffMs = 32000;

    private readonly string _accountName;
    private readonly string _refreshToken;
    private readonly ILogger _logger;
    private readonly SteamNetworkDiagnostics _diagnostics = new();
    private readonly PolicyServerListProvider _servers;
    private readonly SteamClient _client;
    private readonly CallbackManager _callbacks;
    private readonly SteamUser _user;
    private readonly SteamApps _apps;
    private readonly SteamContent _content;
    private readonly SteamMatchmaking _matchmaking;
    private readonly SteamUnifiedMessages _unifiedMessages;
    private readonly object _stateLock = new();
    private readonly object _callbackGate = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly CancellationTokenSource _disposed = new();
    private readonly CancellationToken _disposedToken;
    private readonly List<IDisposable> _subscriptions = [];
    private TaskCompletionSource? _attempt;
    private Exception? _terminalFailure;
    private bool _transportConnected;
    private bool _loggedOn;
    private int _disposeStarted;
    private Thread? _callbackThread;
    private Timer? _idleTimer;
    private volatile int _backoffMs;
    private int _idleHolds;
    private volatile ConnectionState _state;
    private volatile string? _personaName;

    public SteamConnection(string accountName, string refreshToken, ILogger logger)
    {
        _accountName = accountName;
        _refreshToken = refreshToken;
        _logger = logger;
        _disposedToken = _disposed.Token;
        _servers = new PolicyServerListProvider(_diagnostics);
        _client = new SteamClient(SteamClientConfiguration.Create(_servers, _diagnostics));
        _callbacks = new CallbackManager(_client);
        _user = _client.GetHandler<SteamUser>()!;
        _apps = _client.GetHandler<SteamApps>()!;
        _content = _client.GetHandler<SteamContent>()!;
        _matchmaking = _client.GetHandler<SteamMatchmaking>()!;
        _unifiedMessages = _client.GetHandler<SteamUnifiedMessages>()!;
        _unifiedMessages.CreateService<SteamKit2.Internal.Cloud>();
        _unifiedMessages.CreateService<SteamKit2.Internal.PublishedFile>();
        _unifiedMessages.CreateService<SteamKit2.Internal.Authentication>();
        _subscriptions.Add(_callbacks.Subscribe<SteamClient.ConnectedCallback>(_ =>
        {
            // These built-in callbacks run under _callbackGate, never _stateLock:
            // Connect owns _stateLock while waiting for this attempt to finish.
            if (_disposedToken.IsCancellationRequested || State != ConnectionState.Connecting || _attempt == null) return;
            _transportConnected = true;
            try
            {
                _user.LogOn(new SteamUser.LogOnDetails
                {
                    Username = _accountName,
                    AccessToken = _refreshToken,
                    ShouldRememberPassword = true,
                });
            }
            catch (Exception error) { _attempt.TrySetException(error); }
        }));
        _subscriptions.Add(_callbacks.Subscribe<SteamClient.DisconnectedCallback>(callback =>
        {
            _transportConnected = false;
            _loggedOn = false;
            if (callback.UserInitiated || _disposedToken.IsCancellationRequested) return;
            if (State == ConnectionState.Connecting)
                _attempt?.TrySetException(new SteamConnectionException(
                    "Steam closed the connection before sign-in completed.", _diagnostics.LastError));
            else if (State == ConnectionState.Connected)
            {
                _logger.Warn(Tag, "Dropped unexpectedly");
                EnterBackoff();
            }
        }));
        _subscriptions.Add(_callbacks.Subscribe<SteamUser.LoggedOnCallback>(callback =>
        {
            if (_disposedToken.IsCancellationRequested || State != ConnectionState.Connecting || _attempt == null) return;
            // A credential rejection is terminal for this login. Keep its type
            // intact so SteamLoginRecovery alone decides whether to clear it.
            if (callback.Result != EResult.OK)
                _attempt.TrySetException(new SteamLoginFailedException(callback.Result));
            else if (_attempt.TrySetResult())
                _loggedOn = true;
        }));
        // Steam sends the account's Steam name (the one other players see) just after sign-in. It is kept across reconnects.
        _subscriptions.Add(_callbacks.Subscribe<SteamUser.AccountInfoCallback>(callback =>
        {
            if (!string.IsNullOrWhiteSpace(callback.PersonaName)) _personaName = callback.PersonaName;
        }));
    }

    /// <summary>The account's Steam name, once Steam has sent it after a sign-in; null before then.</summary>
    public string? PersonaName => _personaName;

    public ConnectionState State { get => _state; private set => _state = value; }

    public SteamClient Client => _client;

    public bool IsConnected => State == ConnectionState.Connected;

    public SteamApps Apps
    {
        get
        {
            EnsureConnected();
            return _apps;
        }
    }

    public SteamContent Content
    {
        get
        {
            EnsureConnected();
            return _content;
        }
    }

    /// <summary>Steam lobbies (src/STS2Mobile.Steam/Lobby). Connects first, like the other handlers.</summary>
    public SteamMatchmaking Matchmaking
    {
        get
        {
            EnsureConnected();
            return _matchmaking;
        }
    }

    /// <summary>Runs <paramref name="handler"/> on the connection's callback thread for each callback of that type.</summary>
    public IDisposable Subscribe<TCallback>(Action<TCallback> handler) where TCallback : CallbackMsg => _callbacks.Subscribe(handler);

    /// <summary>
    /// Keeps the connection open while something needs it between requests, such as a lobby we are in, which Steam leaves
    /// for us when the connection closes. Each call is paired with <see cref="ResumeIdleTimeout"/>.
    /// </summary>
    public void SuspendIdleTimeout()
    {
        lock (_stateLock)
        {
            _idleHolds++;
            StopIdleTimer();
        }
    }

    public void ResumeIdleTimeout()
    {
        lock (_stateLock)
        {
            if (_idleHolds > 0) _idleHolds--;
            if (_idleHolds == 0 && State == ConnectionState.Connected) ResetIdleTimer();
        }
    }

    /// <summary>Sends one request to Steam's Cloud service. Requests go out one at a time.</summary>
    public async Task<TResult> SendCloudAsync<TRequest, TResult>(string method, TRequest request)
        where TRequest : IExtensible, new()
        where TResult : IExtensible, new()
    {
        var (result, body) = await SendServiceAsync<TRequest, TResult>("Cloud", method, request).ConfigureAwait(false);
        if (result != EResult.OK) throw new CloudRequestException(method, result);
        return body;
    }

    /// <summary>Sends an authenticated Steam Workshop request through the existing Steam connection.</summary>
    public async Task<TResult> SendPublishedFileAsync<TRequest, TResult>(string method, TRequest request)
        where TRequest : IExtensible, new()
        where TResult : IExtensible, new()
    {
        var (result, body) = await SendServiceAsync<TRequest, TResult>("PublishedFile", method, request).ConfigureAwait(false);
        if (result != EResult.OK) throw new InvalidOperationException("Steam Workshop " + method + " failed: " + result);
        return body;
    }

    /// <summary>
    /// Asks Steam to revoke the refresh token this connection signs in with, for good, so that nothing can sign in with it again. Connects
    /// first if needed. Throws when Steam cannot be reached or does not answer OK.
    /// </summary>
    public async Task RevokeRefreshTokenAsync()
    {
        var request = new SteamKit2.Internal.CAuthentication_Token_Revoke_Request
        {
            token = _refreshToken,
            revoke_action = SteamKit2.Internal.EAuthTokenRevokeAction.k_EAuthTokenRevokePermanent,
        };
        var (result, _) = await SendServiceAsync<SteamKit2.Internal.CAuthentication_Token_Revoke_Request, SteamKit2.Internal.CAuthentication_Token_Revoke_Response>(
            "Authentication", "RevokeToken", request).ConfigureAwait(false);
        if (result != EResult.OK) throw new InvalidOperationException("Authentication.RevokeToken failed: " + result);
        _logger.Info(Tag, "Refresh token revoked");
    }

    /// <summary>One request to a Steam service that this connection registered in its constructor, one at a time.</summary>
    private async Task<(EResult Result, TResult Body)> SendServiceAsync<TRequest, TResult>(string service, string method, TRequest request)
        where TRequest : IExtensible, new()
        where TResult : IExtensible, new()
    {
        EnsureConnected();
        await _sendLock.WaitAsync(_disposedToken).ConfigureAwait(false);
        try
        {
            var response = await _unifiedMessages.SendMessage<TRequest, TResult>($"{service}.{method}#1", request).ToTask().ConfigureAwait(false);
            return (response.Result, response.Body);
        }
        finally
        {
            // Dispose may have disposed the semaphore while this request was in flight; there is
            // then no lock left to release.
            try { _sendLock.Release(); }
            catch (ObjectDisposedException) { }
        }
    }

    /// <summary>
    /// Closes the socket without signing off, as a lost network would, for a test (<c>STS2_STEAM_DROP_AFTER</c>). The connection then
    /// waits out its backoff and reconnects on the next request.
    /// </summary>
    public void Drop(string reason)
    {
        lock (_callbackGate)
        {
            if (State != ConnectionState.Connected || _disposedToken.IsCancellationRequested) return;
            _logger.Warn(Tag, "Dropping the connection: " + reason);
            EnterBackoff();
            ResetConnectionLocked(logOff: false);
        }
    }

    /// <summary>Waits for a request in flight, then disconnects.</summary>
    public void Flush()
    {
        lock (_stateLock)
        {
            if (Volatile.Read(ref _disposeStarted) != 0) return;
            bool drain = State == ConnectionState.Connected;
            StopIdleTimer();
            lock (_callbackGate) State = ConnectionState.Draining;
            if (drain)
            {
                _logger.Info(Tag, "Draining...");
                if (_sendLock.Wait(DrainTimeout)) _sendLock.Release();
                else _logger.Warn(Tag, "Drain timed out, forcing disconnect");
            }
            StopConnection();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0) return;
        // Wake directory fetches, backoff and sign-in before waiting for their
        // state lock. Disposing during Connecting must not wait out every CM.
        _disposed.Cancel();
        lock (_stateLock)
        {
            StopIdleTimer();
            StopConnection();
            lock (_callbackGate)
                foreach (var subscription in _subscriptions) subscription.Dispose();
        }
        bool stopped = _callbackThread == null || _callbackThread == Thread.CurrentThread ||
            _callbackThread.Join(CallbackThreadJoin);
        // A user callback can take longer than the join budget. Never start a
        // replacement pump or dispose the wait handle still used by that one.
        if (stopped) _disposed.Dispose();
        _sendLock.Dispose();
    }

    private void EnsureConnected()
    {
        lock (_stateLock)
        {
            ThrowIfDisposed();
            if (State != ConnectionState.Connected) Connect();
            ResetIdleTimer();
        }
    }

    /// <summary>Connects and signs in. Called with <see cref="_stateLock"/> held.</summary>
    private void Connect()
    {
        ThrowIfDisposed();
        if (State == ConnectionState.Backoff)
        {
            _logger.Info(Tag, $"Waiting {_backoffMs}ms backoff before reconnect...");
            _disposedToken.WaitHandle.WaitOne(_backoffMs);
            _disposedToken.ThrowIfCancellationRequested();
        }
        try
        {
            lock (_callbackGate)
            {
                ThrowIfUnavailable();
                State = ConnectionState.Connecting;
                ResetConnectionLocked(logOff: true);
            }
            StartCallbackThread();
            _diagnostics.BeginAttempt();
            // SteamKit otherwise catches directory failures inside Connect and
            // turns them into an uninformative DisconnectedCallback.
            var servers = _servers.FetchServerListAsync(_disposedToken)
                .WaitAsync(DirectoryTimeout, _disposedToken).GetAwaiter().GetResult();
            SteamConnectionRetry.RunAsync(servers, ConnectOneAsync, _disposedToken,
                (current, total) => _logger.Info(Tag, $"Connecting to Steam server {current} of {total}..."))
                .GetAwaiter().GetResult();
            lock (_callbackGate)
            {
                _disposedToken.ThrowIfCancellationRequested();
                if (!_transportConnected || !_loggedOn)
                    throw new SteamConnectionException("Steam disconnected immediately after sign-in.", _diagnostics.LastError);
                _backoffMs = 0;
                State = ConnectionState.Connected;
            }
            _logger.Info(Tag, "Connected to Steam");
        }
        catch
        {
            lock (_callbackGate)
            {
                try { ResetConnectionLocked(logOff: true); }
                catch (Exception cleanupError) { _terminalFailure ??= cleanupError; }
                if (!_disposedToken.IsCancellationRequested) EnterBackoff();
            }
            _logger.Error(Tag, "Steam connection failed.");
            // Preserve SteamLoginFailedException and cancellation unchanged.
            throw;
        }
    }

    private async Task ConnectOneAsync(ServerRecord server, CancellationToken cancellationToken)
    {
        var attempt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? failure = null;
        try
        {
            lock (_callbackGate)
            {
                ThrowIfUnavailable();
                cancellationToken.ThrowIfCancellationRequested();
                ResetConnectionLocked(logOff: true);
                _diagnostics.BeginAttempt();
                _attempt = attempt;
                _client.Connect(server);
            }
            await attempt.Task.WaitAsync(ConnectTimeout, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (TimeoutException error)
        {
            failure = new SteamConnectionException("The Steam sign-in connection attempt timed out.",
                _diagnostics.LastError ?? error);
        }
        catch (Exception error) { failure = error; }

        lock (_callbackGate)
        {
            if (cancellationToken.IsCancellationRequested)
                failure = new OperationCanceledException(cancellationToken);
            else if (attempt.Task.IsFaulted)
                // A rejection/callback failure can arrive just as the outer
                // deadline expires. Observe it before fencing this attempt;
                // never classify an already received rejection as a retryable
                // timeout and submit the same credential to another endpoint.
                failure = attempt.Task.Exception!.InnerExceptions[0];
            if (failure == null && (!_transportConnected || !_loggedOn))
                failure = new SteamConnectionException("Steam closed the connection before sign-in completed.",
                    _diagnostics.LastError);
            if (ReferenceEquals(_attempt, attempt)) _attempt = null;
            if (failure != null)
            {
                try { ResetConnectionLocked(logOff: true); }
                catch (Exception cleanupError)
                {
                    _terminalFailure = cleanupError;
                    // Credential rejection and cancellation retain their exact
                    // semantics even when best-effort socket cleanup also fails.
                    if (failure is not SteamLoginFailedException && !cancellationToken.IsCancellationRequested)
                        failure = new InvalidOperationException("The Steam connection could not be closed.",
                            new AggregateException(failure, cleanupError));
                }
            }
        }
        if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private void StartCallbackThread()
    {
        // The pump is created once for this connection's entire lifetime. Flush
        // and endpoint retries replace only the socket, not the callback thread.
        if (_callbackThread != null) return;
        _callbackThread = new Thread(PumpCallbacks)
        {
            IsBackground = true,
            Name = "SteamConnectionCallbacks",
        };
        _callbackThread.Start();
    }

    private void PumpCallbacks()
    {
        try
        {
            while (!_disposedToken.IsCancellationRequested)
            {
                lock (_callbackGate)
                {
                    for (int count = 0; count < 32 && !_disposedToken.IsCancellationRequested; count++)
                        if (!_callbacks.RunCallbacks()) break;
                }
                if (_disposedToken.IsCancellationRequested) break;
                _disposedToken.WaitHandle.WaitOne(CallbackPollInterval);
            }
        }
        catch (Exception error)
        {
            lock (_callbackGate)
            {
                _terminalFailure = error;
                _attempt?.TrySetException(new InvalidOperationException("Steam callback processing stopped.", error));
                _attempt = null;
                try { ResetConnectionLocked(logOff: false); }
                catch (Exception) { /* Preserve the original callback failure. */ }
                if (!_disposedToken.IsCancellationRequested) EnterBackoff();
            }
        }
    }

    // _callbackGate is held. Disconnect posts its final callback before it
    // returns; drain that queue with no active TCS before assigning a new one.
    private void ResetConnectionLocked(bool logOff)
    {
        bool wasLoggedOn = _loggedOn;
        _attempt = null;
        _transportConnected = false;
        _loggedOn = false;
        if (logOff && wasLoggedOn)
        {
            try { _user.LogOff(); }
            catch (Exception) { _logger.Info(Tag, "Log off failed while closing the connection."); }
        }
        _client.Disconnect();
        while (_callbacks.RunCallbacks()) { }
    }

    // _stateLock is held; the built-in callbacks do not acquire that lock.
    private void StopConnection()
    {
        lock (_callbackGate)
        {
            _attempt?.TrySetCanceled(_disposedToken.IsCancellationRequested ? _disposedToken : new CancellationToken(true));
            State = ConnectionState.Draining;
            try { ResetConnectionLocked(logOff: true); }
            catch (Exception error)
            {
                _terminalFailure ??= error;
                _logger.Info(Tag, "Disconnect failed while closing the connection.");
            }
            State = ConnectionState.Idle;
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeStarted) != 0, this);

    private void ThrowIfUnavailable()
    {
        ThrowIfDisposed();
        if (_terminalFailure != null)
            throw new InvalidOperationException("Steam callback processing is unavailable.", _terminalFailure);
    }

    private void EnterBackoff()
    {
        _backoffMs = _backoffMs == 0 ? InitialBackoffMs : Math.Min(_backoffMs * 2, MaxBackoffMs);
        State = ConnectionState.Backoff;
    }

    private void ResetIdleTimer()
    {
        StopIdleTimer();
        if (_idleHolds > 0) return;
        _idleTimer = new Timer(_ =>
        {
            lock (_stateLock)
            {
                if (State != ConnectionState.Connected || _idleHolds > 0 || _disposedToken.IsCancellationRequested) return;
                _logger.Info(Tag, "Idle timeout, disconnecting");
                StopIdleTimer();
                StopConnection();
            }
        }, null, IdleTimeout, Timeout.InfiniteTimeSpan);
    }

    private void StopIdleTimer()
    {
        _idleTimer?.Dispose();
        _idleTimer = null;
    }
}
