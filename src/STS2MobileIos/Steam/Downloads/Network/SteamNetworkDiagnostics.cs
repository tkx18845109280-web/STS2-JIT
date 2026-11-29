namespace STS2MobileIos.Steam.Downloads.Network;

/// <summary>
/// Retains the real transport exception before SteamKit reduces a failed
/// WebSocket connection to DisconnectedCallback. No request data is logged.
/// Each attempt has a generation so a late failure cannot replace a newer one.
/// </summary>
public sealed class SteamNetworkDiagnostics
{
    private readonly object _gate = new();
    private long _generation;
    private Exception? _lastError;

    public Exception? LastError { get { lock (_gate) return _lastError; } }
    internal long Generation { get { lock (_gate) return _generation; } }

    public long BeginAttempt()
    {
        lock (_gate)
        {
            _lastError = null;
            return ++_generation;
        }
    }

    internal void RecordFailure(long generation, Exception error)
    {
        lock (_gate)
            if (generation == _generation) _lastError = error;
    }
}
