using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using SteamKit2;
using SteamKit2.Discovery;
using STS2MobileIos.Steam.Downloads.Abstractions;
using STS2MobileIos.Steam.Downloads.Connection;
using STS2MobileIos.Steam.Downloads.Network;

internal static class SteamSignedConnectionChecks
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(2);

    private sealed class SilentLogger : ILogger
    {
        public void Info(string tag, string message, Exception? exception = null) { }
        public void Warn(string tag, string message, Exception? exception = null) { }
        public void Error(string tag, string message, Exception? exception = null) { }
    }

    private static void Require(bool value, string message)
    {
        if (!value) throw new Exception(message);
    }

    // Drive the real CallbackManager and production subscriptions without
    // opening a socket. Reflection only establishes the otherwise network-owned
    // attempt/state boundary; none of Connect, LogOn or Steam HTTP is invoked.
    private static T Field<T>(SteamConnection connection, string name) =>
        (T)typeof(SteamConnection).GetField(name, PrivateInstance)!.GetValue(connection)!;

    private static void SetField(SteamConnection connection, string name, object value) =>
        typeof(SteamConnection).GetField(name, PrivateInstance)!.SetValue(connection, value);

    private static void State(SteamConnection connection, ConnectionState state) =>
        typeof(SteamConnection).GetProperty(nameof(SteamConnection.State))!.SetValue(connection, state);

    private static void Invoke(SteamConnection connection, string method, params object[] arguments) =>
        typeof(SteamConnection).GetMethod(method, PrivateInstance)!.Invoke(connection, arguments);

    private static SteamClient.DisconnectedCallback Disconnected(bool userInitiated) =>
        (SteamClient.DisconnectedCallback)Activator.CreateInstance(typeof(SteamClient.DisconnectedCallback),
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null, args: [userInitiated], culture: null)!;

    private static SteamUser.LoggedOnCallback RejectedLogin(EResult result)
    {
        // This test is about callback consumption, not packet decoding. Supply
        // the same result and invalid job ID that a logon response would carry.
        var callback = (SteamUser.LoggedOnCallback)RuntimeHelpers.GetUninitializedObject(typeof(SteamUser.LoggedOnCallback));
        typeof(SteamUser.LoggedOnCallback).GetProperty(nameof(callback.Result))!.SetValue(callback, result);
        typeof(CallbackMsg).GetProperty(nameof(callback.JobID))!.SetValue(callback, JobID.Invalid);
        return callback;
    }

    private static TaskCompletionSource NewAttempt(SteamConnection connection)
    {
        var attempt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        State(connection, ConnectionState.Connecting);
        SetField(connection, "_attempt", attempt);
        SetField(connection, "_transportConnected", true);
        return attempt;
    }

    private static Exception Failure(Task task)
    {
        Require(SpinWait.SpinUntil(() => task.IsCompleted, Deadline), "A callback did not promptly wake the connection waiter.");
        try { task.GetAwaiter().GetResult(); }
        catch (Exception error) { return error; }
        throw new Exception("The connection waiter succeeded after a failure callback.");
    }

    public static async Task RunAsync()
    {
        using var connection = new SteamConnection("offline-test-account", "offline-test-token", new SilentLogger());
        object callbackGate = Field<object>(connection, "_callbackGate");
        object stateLock = Field<object>(connection, "_stateLock");
        var diagnostics = Field<SteamNetworkDiagnostics>(connection, "_diagnostics");
        TaskCompletionSource attempt;
        var transportFailure = new HttpRequestException("Synthetic transport failure",
            new SocketException((int)SocketError.ConnectionRefused));
        lock (callbackGate)
        {
            attempt = NewAttempt(connection);
            long generation = diagnostics.BeginAttempt();
            typeof(SteamNetworkDiagnostics).GetMethod("RecordFailure", PrivateInstance)!
                .Invoke(diagnostics, [generation, transportFailure]);
        }
        Exception disconnect;
        lock (stateLock)
        {
            Invoke(connection, "StartCallbackThread");
            connection.Client.PostCallback(Disconnected(userInitiated: false));
            disconnect = Failure(attempt.Task);
        }
        Require(disconnect is SteamConnectionException && ReferenceEquals(disconnect.InnerException, transportFailure),
            "Signed-in connection lost the typed transport exception or blocked on the state lock.");
        Thread originalPump = Field<Thread>(connection, "_callbackThread");

        // An old queued disconnect must be consumed before the next attempt's
        // waiter is installed, rather than aborting the new endpoint.
        lock (callbackGate)
        {
            connection.Client.PostCallback(Disconnected(userInitiated: false));
            Invoke(connection, "ResetConnectionLocked", false);
            diagnostics.BeginAttempt();
            attempt = NewAttempt(connection);
        }
        var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (connection.Subscribe<SteamClient.DisconnectedCallback>(_ => delivered.TrySetResult()))
        {
            connection.Client.PostCallback(Disconnected(userInitiated: true));
            await delivered.Task.WaitAsync(Deadline);
            lock (callbackGate)
                Require(!attempt.Task.IsCompleted, "Old or user-initiated callbacks failed a fresh endpoint attempt.");
        }

        lock (callbackGate)
        {
            Invoke(connection, "ResetConnectionLocked", false);
            attempt = NewAttempt(connection);
        }
        connection.Client.PostCallback(RejectedLogin(EResult.InvalidPassword));
        Exception rejected = Failure(attempt.Task);
        Require(rejected is SteamLoginFailedException login && login.Result == EResult.InvalidPassword,
            "A Steam credential rejection was converted into a transport failure.");
        int tries = 0;
        try
        {
            await SteamConnectionRetry.RunAsync([
                ServerRecord.CreateServer("cmp1-hkg1.steamserver.net", 443, ProtocolTypes.WebSocket),
                ServerRecord.CreateServer("cmp1-sgp1.steamserver.net", 443, ProtocolTypes.WebSocket)
            ], (_, _) => { ++tries; return Task.FromException(rejected); }, CancellationToken.None);
            throw new Exception("A rejected credential was silently accepted.");
        }
        catch (Exception error) when (ReferenceEquals(error, rejected)) { }
        Require(tries == 1, "A rejected credential was submitted to another server.");

        lock (callbackGate)
        {
            Invoke(connection, "ResetConnectionLocked", false);
            State(connection, ConnectionState.Backoff);
        }
        connection.Flush();
        Require(connection.State == ConnectionState.Idle && ReferenceEquals(originalPump, Field<Thread>(connection, "_callbackThread")) &&
            originalPump.IsAlive, "Flush leaked the connection state or replaced the callback pump.");
        Invoke(connection, "StartCallbackThread");
        Require(ReferenceEquals(originalPump, Field<Thread>(connection, "_callbackThread")), "A reconnect created a second callback pump.");

        lock (callbackGate) attempt = NewAttempt(connection);
        connection.Dispose();
        Require(attempt.Task.IsCanceled && !originalPump.IsAlive && connection.State == ConnectionState.Idle,
            "Dispose during Connecting did not cancel the waiter and stop the callback pump.");
        connection.Dispose(); // Idempotent even after the cancellation source is disposed.

        foreach (ConnectionState state in new[] { ConnectionState.Idle, ConnectionState.Backoff })
        {
            using var inactive = new SteamConnection("offline-test-account", "offline-test-token", new SilentLogger());
            State(inactive, state);
            Invoke(inactive, "StartCallbackThread");
            Thread pump = Field<Thread>(inactive, "_callbackThread");
            inactive.Dispose();
            Require(!pump.IsAlive && inactive.State == ConnectionState.Idle,
                $"Dispose in {state} left its callback pump or connection active.");
        }

        Console.WriteLine("Signed Steam connection checks passed: prompt transport failure, callback fencing, terminal credential rejection and pump cleanup.");
    }
}
