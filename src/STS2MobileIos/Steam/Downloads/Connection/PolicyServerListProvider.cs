using SteamKit2;
using SteamKit2.Discovery;
using STS2MobileIos.Steam.Downloads.Network;

namespace STS2MobileIos.Steam.Downloads.Connection;

/// <summary>
/// Supplies SteamKit with connection servers that the network policy can actually reach.
/// Steam's directory also lists servers on other ports; offering those would only produce
/// connection attempts the policy rejects, so they are filtered out before SteamKit sees them.
/// </summary>
public sealed class PolicyServerListProvider : IServerListProvider
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Func<HttpClient> _createHttp;
    private readonly TimeSpan _directoryTimeout;
    private IReadOnlyList<ServerRecord> _servers = [];

    public PolicyServerListProvider(SteamNetworkDiagnostics? diagnostics = null)
        : this(() => SteamHttpClient.Create(diagnostics: diagnostics), TimeSpan.FromSeconds(15)) { }

    internal PolicyServerListProvider(Func<HttpClient> createHttp, TimeSpan directoryTimeout)
    {
        _createHttp = createHttp;
        _directoryTimeout = directoryTimeout;
    }

    public DateTime LastServerListRefresh { get; private set; }

    public static bool IsReachable(ServerRecord server) =>
        server.ProtocolTypes.HasFlag(ProtocolTypes.WebSocket) &&
        SteamNetworkPolicy.IsAllowed(new UriBuilder("wss", server.GetHost(), server.GetPort()).Uri);

    public Task<IEnumerable<ServerRecord>> FetchServerListAsync() => FetchServerListAsync(CancellationToken.None);

    public async Task<IEnumerable<ServerRecord>> FetchServerListAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_servers.Count == 0)
            {
                // The directory request itself goes through the guarded Steam HTTP client.
                using var http = _createHttp();
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                deadline.CancelAfter(_directoryTimeout);
                // SteamKit replaces HttpClient.Timeout with its own 100-second
                // WebAPI default. Cancel the owned client independently so a
                // failed directory lookup cannot outlive this bounded request.
                using var registration = deadline.Token.Register(() =>
                {
                    try { http.CancelPendingRequests(); }
                    catch (ObjectDisposedException) { }
                });
                var directory = SteamConfiguration.Create(builder => builder
                    .WithProtocolTypes(ProtocolTypes.WebSocket)
                    .WithHttpClientFactory(_ => http));
                try
                {
                    Store(await SteamDirectory.LoadAsync(directory).WaitAsync(deadline.Token).ConfigureAwait(false));
                }
                catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
                {
                    throw new TimeoutException("The Steam server directory request timed out.", error);
                }
                if (_servers.Count == 0)
                    throw new NetworkPolicyException(NetworkPolicyFailure.InvalidDestination);
            }
            return _servers;
        }
        finally { _gate.Release(); }
    }

    public Task UpdateServerListAsync(IEnumerable<ServerRecord> endpoints)
    {
        Store(endpoints);
        return Task.CompletedTask;
    }

    private void Store(IEnumerable<ServerRecord> endpoints)
    {
        _servers = endpoints.Where(IsReachable).ToList();
        LastServerListRefresh = DateTime.UtcNow;
    }
}
