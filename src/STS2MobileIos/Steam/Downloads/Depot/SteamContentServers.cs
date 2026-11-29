using System.Net;
using SteamKit2;
using SteamKit2.CDN;
using SteamKit2.Internal;
using STS2MobileIos.Steam.Downloads.Connection;
using STS2MobileIos.Steam.Downloads.Network;

namespace STS2MobileIos.Steam.Downloads.Depot;

internal readonly record struct SteamContentServerReply(
    EResult Result, CContentServerDirectory_GetServersForSteamPipe_Response Body);

internal readonly record struct SteamContentServerSelection(
    IReadOnlyList<Server> Servers, int Received, int Https, int AllowedHosts, int Eligible);

/// <summary>
/// Reads the original HTTPS advertisement before SteamKit's convenience conversion loses it.
/// A regional session directory may contain no eligible endpoints; one global HTTPS lookup can follow.
/// </summary>
internal static class SteamContentServers
{
    private const int MaximumSelectedServers = 8;
    private const uint MaximumDirectoryServers = 50;
    private static readonly TimeSpan DirectoryTimeout = TimeSpan.FromSeconds(15);

    internal static Task<IReadOnlyList<Server>> LoadAsync(SteamConnection connection, uint appId,
        CancellationToken cancellationToken) => LoadAsync(appId,
            token => FetchSessionAsync(connection, token),
            token => FetchGlobalAsync(() => SteamHttpClient.Create(), token), cancellationToken);

    internal static async Task<IReadOnlyList<Server>> LoadAsync(uint appId,
        Func<CancellationToken, Task<SteamContentServerReply>> sessionDirectory,
        Func<CancellationToken, Task<SteamContentServerReply>> globalDirectory,
        CancellationToken cancellationToken, TimeSpan? requestTimeout = null)
    {
        var failures = new List<Exception>(2);
        var routes = new[]
        {
            (Route: SteamContentDirectoryRoute.SteamSession, Fetch: sessionDirectory),
            (Route: SteamContentDirectoryRoute.GlobalHttps, Fetch: globalDirectory),
        };
        foreach (var route in routes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(requestTimeout ?? DirectoryTimeout);
            try
            {
                SteamContentServerReply reply = await route.Fetch(deadline.Token)
                    .WaitAsync(deadline.Token).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                // An unsuccessful CM/WebAPI response can carry an empty (or even populated)
                // body. Do not mistake it for a successful server-directory lookup.
                if (reply.Result != EResult.OK)
                    throw new SteamContentServerException(route.Route, SteamContentServerFailure.DirectoryRejected,
                        reply.Result, new SteamContentServerSelection([], 0, 0, 0, 0));
                SteamContentServerSelection selection = Select(reply.Body, appId);
                if (selection.Servers.Count == 0)
                    throw new SteamContentServerException(route.Route, SteamContentServerFailure.NoEligibleServers,
                        reply.Result, selection);
                return selection.Servers;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (OperationCanceledException error) when (deadline.IsCancellationRequested)
            {
                failures.Add(new TimeoutException("The Steam content-server directory request timed out.", error));
            }
            catch (Exception error) when (IsDirectoryFailure(error))
            {
                cancellationToken.ThrowIfCancellationRequested();
                failures.Add(error);
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        var causes = new AggregateException("The Steam content-server directory attempts failed.", failures);
        if (failures[^1] is SteamContentServerException last)
            throw new SteamContentServerException(last.Route, last.Failure, last.Result,
                new SteamContentServerSelection([], last.Received, last.Https, last.AllowedHosts, last.Eligible), causes);
        throw new SteamConnectionException("Steam download servers could not be discovered.", causes);
    }

    private static bool IsDirectoryFailure(Exception error) =>
        error is SteamContentServerException or HttpRequestException or IOException or TimeoutException
            or WebAPIRequestException or AsyncJobFailedException or OperationCanceledException;

    private static async Task<SteamContentServerReply> FetchSessionAsync(SteamConnection connection,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // OpenAsync has already obtained the depot key over this signed-in session.
        var service = connection.Client.GetHandler<SteamUnifiedMessages>()!.CreateService<ContentServerDirectory>();
        var request = new CContentServerDirectory_GetServersForSteamPipe_Request
        {
            cell_id = connection.Client.CellID ?? 0,
            max_servers = MaximumDirectoryServers,
        };
        var response = await service.GetServersForSteamPipe(request).ToTask()
            .WaitAsync(cancellationToken).ConfigureAwait(false);
        return new SteamContentServerReply(response.Result, response.Body);
    }

    internal static async Task<SteamContentServerReply> FetchGlobalAsync(Func<HttpClient> createHttp,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var http = createHttp();
        var configuration = SteamConfiguration.Create(builder => builder.WithHttpClientFactory(_ => http));
        using var directory = configuration.GetAsyncWebAPIInterface("IContentServerDirectoryService");
        // SteamKit sets a 100-second timeout when constructing this interface. The caller's
        // independent deadline owns cancellation, including the actual underlying HTTP request.
        directory.Timeout = Timeout.InfiniteTimeSpan;
        using var registration = cancellationToken.Register(() =>
        {
            try { http.CancelPendingRequests(); }
            catch (ObjectDisposedException) { }
        });
        cancellationToken.ThrowIfCancellationRequested();
        var request = new CContentServerDirectory_GetServersForSteamPipe_Request
        {
            cell_id = 0,
            max_servers = MaximumDirectoryServers,
        };
        var response = await directory.CallProtobufAsync<
            CContentServerDirectory_GetServersForSteamPipe_Response,
            CContentServerDirectory_GetServersForSteamPipe_Request>(
                HttpMethod.Get, "GetServersForSteamPipe", request, version: 1)
            .WaitAsync(cancellationToken).ConfigureAwait(false);
        return new SteamContentServerReply(response.Result, response.Body);
    }

    internal static SteamContentServerSelection Select(
        CContentServerDirectory_GetServersForSteamPipe_Response response, uint appId)
    {
        ArgumentNullException.ThrowIfNull(response);
        var eligible = new List<(Server Server, float Load)>();
        int https = 0;
        int allowedHosts = 0;
        foreach (var record in response.servers)
        {
            // SteamKit 3.4's ConvertServerList maps "optional" to HTTP/80 and discards this
            // field. Both values explicitly advertise TLS; unavailable/unknown values do not.
            if (!string.Equals(record.https_support, "mandatory", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(record.https_support, "optional", StringComparison.OrdinalIgnoreCase)) continue;
            ++https;
            string host = record.host;
            string vhost = string.IsNullOrEmpty(record.vhost) ? host : record.vhost;
            // CDN.Client.BuildCommand connects to VHost, not Host. Validate the actual
            // destination too, before constructing the endpoint used for manifests/chunks.
            if (!SteamNetworkPolicy.IsAllowedHost(host) || !SteamNetworkPolicy.IsAllowedHost(vhost)) continue;
            ++allowedHosts;
            if (record.use_as_proxy || record.steam_china_only ||
                (record.allowed_app_ids.Count > 0 && !record.allowed_app_ids.Contains(appId))) continue;
            // The public conversion preserves a direct HTTPS destination without mutating
            // SteamKit's internal setters or enabling HTTP, redirects or certificate bypasses.
            Server server = new DnsEndPoint(vhost, 443);
            eligible.Add((server, record.weighted_load));
        }
        Server[] selected = eligible.OrderBy(item => item.Load)
            .DistinctBy(item => item.Server.VHost, StringComparer.OrdinalIgnoreCase)
            .Take(MaximumSelectedServers).Select(item => item.Server).ToArray();
        return new SteamContentServerSelection(selected, response.servers.Count, https, allowedHosts, eligible.Count);
    }
}
