using System.Runtime.ExceptionServices;
using SteamKit2;
using SteamKit2.Discovery;
using STS2MobileIos.Steam.Downloads.Connection;
using STS2MobileIos.Steam.Downloads.Network;

namespace STS2SteamBootstrap;

/// <summary>Connects the QR sign-in client without losing directory or transport failures.</summary>
internal sealed class QrSignInClient : IDisposable
{
    private static readonly TimeSpan DirectoryTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan CallbackPollInterval = TimeSpan.FromMilliseconds(25);

    private readonly SteamNetworkDiagnostics _diagnostics = new();
    private readonly PolicyServerListProvider _servers;
    private readonly SteamClient _steam;
    private readonly CallbackManager _callbacks;
    private readonly CancellationTokenSource _end = new();
    private readonly CancellationToken _endToken;
    private readonly SemaphoreSlim _fetchGate = new(1, 1);
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly object _callbackGate = new();
    private readonly IDisposable _connectedSubscription;
    private readonly IDisposable _disconnectedSubscription;
    private readonly Task _pump;
    private IReadOnlyList<ServerRecord>? _candidates;
    private TaskCompletionSource? _attempt;
    private Exception? _terminalFailure;
    private bool _connected;
    private int _disposed;

    public QrSignInClient()
    {
        _endToken = _end.Token;
        _servers = new PolicyServerListProvider(_diagnostics);
        _steam = new SteamClient(SteamClientConfiguration.Create(_servers, _diagnostics));
        _callbacks = new CallbackManager(_steam);
        _connectedSubscription = _callbacks.Subscribe<SteamClient.ConnectedCallback>(_ =>
        {
            if (_endToken.IsCancellationRequested || _attempt == null) return;
            _connected = true;
            _attempt.TrySetResult();
        });
        _disconnectedSubscription = _callbacks.Subscribe<SteamClient.DisconnectedCallback>(callback =>
        {
            _connected = false;
            if (callback.UserInitiated || _endToken.IsCancellationRequested) return;
            _attempt?.TrySetException(new SteamConnectionException(
                "Steam closed the connection before QR sign-in.", _diagnostics.LastError));
        });
        _pump = Task.Run(PumpCallbacks);
    }

    public SteamClient Client => _steam;

    /// <summary>
    /// Fetch outside CMClient.Connect: SteamKit otherwise replaces directory exceptions
    /// with a DisconnectedCallback that contains no underlying exception.
    /// </summary>
    public async Task FetchServersAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _endToken);
        await _fetchGate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            if (_candidates != null) return;
            var servers = await _servers.FetchServerListAsync(linked.Token)
                .WaitAsync(DirectoryTimeout, linked.Token).ConfigureAwait(false);
            linked.Token.ThrowIfCancellationRequested();
            var candidates = SteamConnectionRetry.SelectCandidates(servers);
            if (candidates.Count == 0)
                throw new SteamConnectionException("Steam returned no permitted connection servers.");
            _candidates = candidates;
        }
        finally { _fetchGate.Release(); }
    }

    public async Task ConnectAsync(CancellationToken cancellationToken,
        Action<int, int>? attemptProgress = null)
    {
        ThrowIfDisposed();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _endToken);
        await _connectGate.WaitAsync(linked.Token).ConfigureAwait(false);
        bool completed = false;
        try
        {
            await FetchServersAsync(linked.Token).ConfigureAwait(false);
            lock (_callbackGate)
            {
                ThrowIfUnavailable();
                if (_connected)
                {
                    completed = true;
                    return;
                }
            }
            await SteamConnectionRetry.RunAsync(_candidates!, ConnectOneAsync,
                linked.Token, attemptProgress).ConfigureAwait(false);
            completed = true;
        }
        finally
        {
            // A cancellation can win immediately after the successful callback.
            if (!completed) StopConnection();
            _connectGate.Release();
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
                ResetConnectionLocked();
                _diagnostics.BeginAttempt();
                _attempt = attempt;
                // Explicit endpoints prevent SmartCMServerList from silently reusing
                // the first candidate or replacing an exception with an empty result.
                _steam.Connect(server);
            }
            await attempt.Task.WaitAsync(AttemptTimeout, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (TimeoutException error)
        {
            failure = new SteamConnectionException("The Steam connection attempt timed out.",
                _diagnostics.LastError ?? error);
        }
        catch (Exception error) { failure = error; }

        lock (_callbackGate)
        {
            if (failure == null && !_connected)
                failure = new SteamConnectionException("Steam closed the connection before QR sign-in.",
                    _diagnostics.LastError);
            if (ReferenceEquals(_attempt, attempt)) _attempt = null;
            if (failure != null)
            {
                try { ResetConnectionLocked(); }
                catch (Exception cleanupError)
                {
                    _terminalFailure = cleanupError;
                    // Cancellation remains cancellation; never turn closing the
                    // client into a failure attributed to the next endpoint.
                    if (!cancellationToken.IsCancellationRequested)
                        failure = new InvalidOperationException("The Steam connection could not be closed.",
                            new AggregateException(failure, cleanupError));
                }
            }
        }
        if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private async Task PumpCallbacks()
    {
        try
        {
            while (!_endToken.IsCancellationRequested)
            {
                lock (_callbackGate)
                {
                    // Do not hold the lifecycle lock while waiting for a message.
                    // A bounded batch also lets cancellation and the next attempt
                    // acquire it even when callbacks are continuously arriving.
                    for (int count = 0; count < 32 && !_endToken.IsCancellationRequested; count++)
                        if (!_callbacks.RunCallbacks()) break;
                }
                await Task.Delay(CallbackPollInterval, _endToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_endToken.IsCancellationRequested) { }
        catch (Exception error)
        {
            lock (_callbackGate)
            {
                _terminalFailure = error;
                _attempt?.TrySetException(new InvalidOperationException("Steam callback processing stopped.", error));
                _attempt = null;
                try { ResetConnectionLocked(); }
                catch (Exception) { /* Preserve the original callback failure. */ }
            }
        }
    }

    // Callback delivery and connection replacement use the same lock. SteamKit's
    // Disconnect contract posts the old disconnect before returning, so draining
    // its queue with no active attempt fences those events from the next TCS.
    private void ResetConnectionLocked()
    {
        _attempt = null;
        _connected = false;
        _steam.Disconnect();
        while (_callbacks.RunCallbacks()) { }
    }

    private void StopConnection()
    {
        lock (_callbackGate)
        {
            try { ResetConnectionLocked(); }
            catch (Exception error) { _terminalFailure ??= error; }
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    private void ThrowIfUnavailable()
    {
        ThrowIfDisposed();
        if (_terminalFailure != null)
            throw new InvalidOperationException("Steam callback processing is unavailable.", _terminalFailure);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _end.Cancel();
        lock (_callbackGate)
        {
            _attempt?.TrySetCanceled(_endToken);
            try { ResetConnectionLocked(); }
            catch (Exception error) { _terminalFailure ??= error; }
            _connectedSubscription.Dispose();
            _disconnectedSubscription.Dispose();
        }
        try { _pump.Wait(TimeSpan.FromSeconds(2)); }
        catch (AggregateException) { /* Failure was already retained by the pump. */ }
        _end.Dispose();
    }
}
