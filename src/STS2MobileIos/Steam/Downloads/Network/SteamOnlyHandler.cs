namespace STS2MobileIos.Steam.Downloads.Network;

/// <summary>
/// Checks every request against <see cref="SteamNetworkPolicy"/> before it is sent, and refuses
/// redirects instead of following them.
/// </summary>
public sealed class SteamOnlyHandler : DelegatingHandler
{
    private readonly CloudStorageAccess _cloudStorage;
    private readonly SteamNetworkDiagnostics? _diagnostics;

    public SteamOnlyHandler() : this(diagnostics: null) { }
    public SteamOnlyHandler(SteamNetworkDiagnostics? diagnostics)
        : this(CreateTransport(), CloudStorageAccess.None, diagnostics) { }

    // Internal injection allows tests to run without contacting any server.
    internal SteamOnlyHandler(HttpMessageHandler transport, CloudStorageAccess cloudStorage = CloudStorageAccess.None,
        SteamNetworkDiagnostics? diagnostics = null) : base(transport)
    {
        _cloudStorage = cloudStorage;
        _diagnostics = diagnostics;
    }

    /// <summary>
    /// The one handler that may also GET from Steam Cloud's storage hosts
    /// (<see cref="SteamNetworkPolicy.IsCloudStorage"/>). Every other rule still applies.
    /// </summary>
    internal static SteamOnlyHandler ForCloudDownloads() => new(CreateTransport(), CloudStorageAccess.Download);

    /// <summary>
    /// The one handler that may PUT or POST to Steam Cloud's storage hosts, and that refuses every other method
    /// (<see cref="CloudStorageAccess.Upload"/>). Every other rule still applies.
    /// </summary>
    internal static SteamOnlyHandler ForCloudUploads() => new(CreateTransport(), CloudStorageAccess.Upload);

    private static SocketsHttpHandler CreateTransport() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false
    };

    protected override HttpResponseMessage Send(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        long generation = _diagnostics?.Generation ?? 0;
        try
        {
            Validate(request);
            return ObserveResponse(RejectRedirect(base.Send(request, cancellationToken)), generation);
        }
        catch (Exception error)
        {
            _diagnostics?.RecordFailure(generation, error);
            throw;
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        long generation = _diagnostics?.Generation ?? 0;
        try
        {
            Validate(request);
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            return ObserveResponse(RejectRedirect(response), generation);
        }
        catch (Exception error)
        {
            _diagnostics?.RecordFailure(generation, error);
            throw;
        }
    }

    private HttpResponseMessage ObserveResponse(HttpResponseMessage response, long generation)
    {
        // Keep protocol handling in SteamKit. Preserve only a numeric error
        // status when its WebSocket layer would otherwise discard the cause.
        if ((int)response.StatusCode >= 400)
            _diagnostics?.RecordFailure(generation, new HttpRequestException(
                "A Steam HTTP request returned an error status.", null, response.StatusCode));
        return response;
    }

    private void Validate(HttpRequestMessage request)
    {
        switch (_cloudStorage)
        {
            case CloudStorageAccess.Download:
                if (!(request.Method == HttpMethod.Get && SteamNetworkPolicy.IsCloudStorage(request.RequestUri)))
                    SteamNetworkPolicy.RequireAllowed(request.RequestUri);
                break;
            case CloudStorageAccess.Upload:
                if (request.Method != HttpMethod.Put && request.Method != HttpMethod.Post)
                    throw new NetworkPolicyException(NetworkPolicyFailure.Method);
                if (!SteamNetworkPolicy.IsCloudStorage(request.RequestUri))
                    SteamNetworkPolicy.RequireAllowed(request.RequestUri);
                break;
            default:
                SteamNetworkPolicy.RequireAllowed(request.RequestUri);
                break;
        }
        // Prevent an allowed destination from tunnelling a different virtual host.
        if (request.Headers.Host is { } host &&
            !string.Equals(host, request.RequestUri!.IdnHost, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(host, request.RequestUri.IdnHost + ":443", StringComparison.OrdinalIgnoreCase))
            throw new NetworkPolicyException(NetworkPolicyFailure.HostOverride);
    }

    private static HttpResponseMessage RejectRedirect(HttpResponseMessage response)
    {
        if ((int)response.StatusCode is >= 300 and <= 399)
        {
            response.Dispose();
            throw new NetworkPolicyException(NetworkPolicyFailure.Redirect);
        }
        return response;
    }
}
