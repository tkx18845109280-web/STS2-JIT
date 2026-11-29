using System.Net;
using ProtoBuf;
using SteamKit2;
using SteamKit2.CDN;
using SteamKit2.Internal;
using STS2MobileIos.Steam.Downloads;
using STS2MobileIos.Steam.Downloads.Connection;
using STS2MobileIos.Steam.Downloads.Depot;
using STS2MobileIos.Steam.Downloads.Network;

internal static class SteamContentServerChecks
{
    private const uint AppId = SteamGameDownloader.AppId;
    private const string Host = "cache-fixture.steamcontent.com";
    private const string VHost = "cache-virtual-fixture.steamcontent.com";
    private static readonly TimeSpan TestDeadline = TimeSpan.FromSeconds(3);

    private sealed class Transport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation) =>
            send(request, cancellation);
    }

    private static void Require(bool value, string message)
    {
        if (!value) throw new Exception(message);
    }

    private static CContentServerDirectory_ServerInfo Row(string host = Host,
        string? vhost = null, string https = "optional", float load = 1) => new()
    {
        host = host,
        vhost = vhost ?? host,
        https_support = https,
        type = "CDN",
        weighted_load = load,
    };

    private static CContentServerDirectory_GetServersForSteamPipe_Response Body(params CContentServerDirectory_ServerInfo[] rows)
    {
        var response = new CContentServerDirectory_GetServersForSteamPipe_Response();
        response.servers.AddRange(rows);
        return response;
    }

    private static SteamContentServerReply Reply(EResult result = EResult.OK,
        CContentServerDirectory_GetServersForSteamPipe_Response? body = null) =>
        new(result, body ?? Body(Row()));

    private static async Task<Exception> Capture(Func<Task> operation)
    {
        try { await operation().WaitAsync(TestDeadline); }
        catch (Exception error) { return error; }
        throw new Exception("The operation unexpectedly succeeded.");
    }

    private static int CheckSelection()
    {
        // Real public protobuf records retain the optional TLS advertisement
        // that SteamKit's convenience Server conversion used to discard.
        var selection = SteamContentServers.Select(Body(Row(https: "optional"),
            Row("cache-mandatory.steamcontent.com", https: "mandatory")), AppId);
        Require(selection.Servers.Count == 2 && selection.Received == 2 && selection.Https == 2 &&
            selection.AllowedHosts == 2 && selection.Eligible == 2, "Advertised TLS servers were lost");
        Require(selection.Servers.All(server => server.Protocol == Server.ConnectionProtocol.HTTPS && server.Port == 443),
            "Optional TLS was left on HTTP/80");

        var emptyVHost = SteamContentServers.Select(Body(Row(vhost: "")), AppId);
        Require(emptyVHost.Servers.Single().VHost == Host && emptyVHost.Servers.Single().Host == Host,
            "An empty VHost did not safely use the validated Host");
        var distinctVHost = SteamContentServers.Select(Body(Row(vhost: VHost)), AppId);
        Require(distinctVHost.Servers.Single().VHost == VHost, "The actual virtual destination was not retained");

        var proxy = Row();
        proxy.use_as_proxy = true;
        var china = Row();
        china.steam_china_only = true;
        var otherApp = Row();
        otherApp.allowed_app_ids.Add(AppId + 1);
        CContentServerDirectory_ServerInfo[] rejected =
        [
            Row(https: ""), Row(https: "none"), Row(https: "unknown"),
            Row("unapproved.example.invalid", VHost), Row(vhost: "unapproved.example.invalid"),
            Row(vhost: "127.0.0.1"), Row(vhost: "user@cache-fixture.steamcontent.com"),
            proxy, china, otherApp,
        ];
        foreach (var row in rejected)
        {
            var denied = SteamContentServers.Select(Body(row), AppId);
            Require(denied.Received == 1 && denied.Eligible == 0 && denied.Servers.Count == 0,
                "A server bypassed TLS, destination, proxy, region or app restrictions");
        }
        var thisApp = Row();
        thisApp.allowed_app_ids.Add(AppId);
        Require(SteamContentServers.Select(Body(thisApp), AppId).Servers.Count == 1,
            "An explicitly permitted app was incorrectly rejected");

        var orderedBody = Body();
        for (int index = 11; index >= 0; --index)
            orderedBody.servers.Add(Row($"cache-{index}.steamcontent.com", load: index));
        orderedBody.servers.Add(Row("cache-duplicate.steamcontent.com", "CACHE-0.STEAMCONTENT.COM", load: 0.5f));
        var ordered = SteamContentServers.Select(orderedBody, AppId);
        Require(ordered.Received == 13 && ordered.Eligible == 13, "Pre-limit selection counts were lost");
        Require(ordered.Servers.Select(server => server.VHost).SequenceEqual(
                Enumerable.Range(0, 8).Select(index => $"cache-{index}.steamcontent.com")),
            "Load ordering, case-insensitive VHost de-duplication or the eight-server limit failed");

        var empty = SteamContentServers.Select(Body(), AppId);
        Require(empty.Received == 0 && empty.Https == 0 && empty.AllowedHosts == 0 &&
            empty.Eligible == 0 && empty.Servers.Count == 0, "An empty directory acquired fabricated servers");
        return 5;
    }

    private static async Task<int> CheckActualCdnRequestAsync()
    {
        Uri? captured = null;
        var stopped = new HttpRequestException("Synthetic request capture; no network transport exists.");
        var configuration = SteamConfiguration.Create(builder => builder.WithHttpClientFactory(_ =>
            new HttpClient(new SteamOnlyHandler(new Transport((request, _) =>
            {
                captured = request.RequestUri;
                return Task.FromException<HttpResponseMessage>(stopped);
            })))));
        var steam = new SteamClient(configuration); // Never Connect or LogOn.
        using var cdn = new Client(steam);
        Server server = SteamContentServers.Select(Body(Row(vhost: VHost)), AppId).Servers.Single();
        await Capture(() => cdn.DownloadManifestAsync(1, 2, 3, server, new byte[32]));
        Require(captured is { Scheme: "https", Port: 443 } && captured.IdnHost == VHost,
            "The real CDN client did not send HTTPS/443 to the validated virtual host");
        Require(SteamNetworkPolicy.IsAllowed(captured), "The real CDN request bypassed the destination policy");
        return 1;
    }

    private static HttpResponseMessage ProtobufReply(CContentServerDirectory_GetServersForSteamPipe_Response body,
        EResult result = EResult.OK)
    {
        using var bytes = new MemoryStream();
        Serializer.Serialize(bytes, body);
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(bytes.ToArray()),
        };
        response.Headers.Add("x-eresult", ((int)result).ToString(System.Globalization.CultureInfo.InvariantCulture));
        return response;
    }

    private static string QueryValue(Uri uri, string name)
    {
        foreach (string part in uri.Query.TrimStart('?').Split('&'))
        {
            string[] pair = part.Split('=', 2);
            if (Uri.UnescapeDataString(pair[0]) == name && pair.Length == 2)
                return Uri.UnescapeDataString(pair[1].Replace('+', ' '));
        }
        throw new Exception("The SDK did not encode the expected protobuf query parameter.");
    }

    private static async Task<int> CheckGlobalHttpAsync()
    {
        Uri? captured = null;
        SteamContentServerReply reply = await SteamContentServers.FetchGlobalAsync(() =>
            new HttpClient(new SteamOnlyHandler(new Transport((request, _) =>
            {
                captured = request.RequestUri;
                return Task.FromResult(ProtobufReply(Body(Row(vhost: VHost))));
            }))), CancellationToken.None).WaitAsync(TestDeadline);
        Require(captured is { Scheme: "https", Port: 443 } && captured.IdnHost == "api.steampowered.com" &&
            captured.AbsolutePath.Contains("IContentServerDirectoryService/GetServersForSteamPipe/v1", StringComparison.Ordinal),
            "Global discovery did not use the official HTTPS API route");
        using var requestBytes = new MemoryStream(Convert.FromBase64String(QueryValue(captured!, "input_protobuf_encoded")));
        var requestBody = Serializer.Deserialize<CContentServerDirectory_GetServersForSteamPipe_Request>(requestBytes);
        Require(requestBody.cell_id == 0 && requestBody.max_servers == 50, "Global discovery used the wrong cell or server bound");
        Require(reply.Result == EResult.OK && reply.Body.servers.Single().https_support == "optional" &&
            SteamContentServers.Select(reply.Body, AppId).Servers.Single().VHost == VHost,
            "Actual SDK protobuf parsing lost the optional TLS advertisement");

        var rejected = await SteamContentServers.FetchGlobalAsync(() =>
            new HttpClient(new Transport((_, _) => Task.FromResult(ProtobufReply(Body(Row()), EResult.AccessDenied)))),
            CancellationToken.None).WaitAsync(TestDeadline);
        Require(rejected.Result == EResult.AccessDenied, "An unsuccessful WebAPI result was silently treated as OK");
        return 2;
    }

    private static async Task<int> CheckFallbackAsync()
    {
        var calls = new List<string>();
        var selected = await SteamContentServers.LoadAsync(AppId,
            _ => { calls.Add("session"); return Task.FromResult(Reply()); },
            _ => { calls.Add("global"); return Task.FromResult(Reply()); }, CancellationToken.None);
        Require(selected.Count == 1 && calls.SequenceEqual(new[] { "session" }), "Session success unnecessarily called global discovery");

        calls.Clear();
        selected = await SteamContentServers.LoadAsync(AppId,
            _ => { calls.Add("session"); return Task.FromResult(Reply(body: Body(Row(https: "none")))); },
            _ => { calls.Add("global"); return Task.FromResult(Reply()); }, CancellationToken.None);
        Require(selected.Count == 1 && calls.SequenceEqual(new[] { "session", "global" }),
            "No eligible session server did not lead to exactly one global lookup");

        calls.Clear();
        var sessionNetworkError = new HttpRequestException("Synthetic session failure.");
        selected = await SteamContentServers.LoadAsync(AppId,
            _ => { calls.Add("session"); return Task.FromException<SteamContentServerReply>(sessionNetworkError); },
            _ => { calls.Add("global"); return Task.FromResult(Reply()); }, CancellationToken.None);
        Require(selected.Count == 1 && calls.Count == 2, "A session transport failure did not permit the global fallback");

        Exception rejected = await Capture(() => SteamContentServers.LoadAsync(AppId,
            _ => Task.FromResult(Reply(EResult.AccessDenied)),
            _ => Task.FromResult(Reply(EResult.Fail)), CancellationToken.None));
        Require(rejected is SteamContentServerException
            { Route: SteamContentDirectoryRoute.GlobalHttps, Failure: SteamContentServerFailure.DirectoryRejected, Result: EResult.Fail },
            "Non-OK populated replies were accepted or lost their final classification");
        Require(rejected.InnerException is AggregateException rejectionCauses && rejectionCauses.InnerExceptions.Count == 2 &&
            rejectionCauses.InnerExceptions[0] is SteamContentServerException
                { Route: SteamContentDirectoryRoute.SteamSession, Result: EResult.AccessDenied },
            "The first rejected route was discarded");

        Exception noServers = await Capture(() => SteamContentServers.LoadAsync(AppId,
            _ => Task.FromResult(Reply(body: Body())),
            _ => Task.FromResult(Reply(body: Body(Row(https: "none")))), CancellationToken.None));
        Require(noServers is SteamContentServerException
            { Route: SteamContentDirectoryRoute.GlobalHttps, Failure: SteamContentServerFailure.NoEligibleServers,
                Result: EResult.OK, Received: 1, Https: 0, AllowedHosts: 0, Eligible: 0 },
            "The final no-server reason or selection counts were lost");
        Require(noServers.InnerException is AggregateException emptyCauses && emptyCauses.InnerExceptions.Count == 2 &&
            emptyCauses.InnerExceptions[0] is SteamContentServerException { Received: 0 },
            "Empty directory and filtered directory evidence were conflated");

        var globalNetworkError = new HttpRequestException("Synthetic global failure.");
        Exception network = await Capture(() => SteamContentServers.LoadAsync(AppId,
            _ => Task.FromException<SteamContentServerReply>(sessionNetworkError),
            _ => Task.FromException<SteamContentServerReply>(globalNetworkError), CancellationToken.None));
        Require(network is SteamConnectionException && network.InnerException is AggregateException transportCauses &&
            transportCauses.InnerExceptions.SequenceEqual(new[] { sessionNetworkError, globalNetworkError }),
            "The final network failure did not retain both original exceptions");

        calls.Clear();
        var unexpected = new InvalidOperationException("Synthetic programming error.");
        Exception surfaced = await Capture(() => SteamContentServers.LoadAsync(AppId,
            _ => Task.FromException<SteamContentServerReply>(unexpected),
            _ => { calls.Add("global"); return Task.FromResult(Reply()); }, CancellationToken.None));
        Require(ReferenceEquals(surfaced, unexpected) && calls.Count == 0, "A non-directory failure was hidden by a retry");
        return 7;
    }

    private static async Task<int> CheckCancellationAsync()
    {
        int globalCalls = 0;
        using var user = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<IReadOnlyList<Server>> pending = SteamContentServers.LoadAsync(AppId,
            async token =>
            {
                entered.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                finally { if (token.IsCancellationRequested) canceled.TrySetResult(); }
                return Reply();
            }, _ => { ++globalCalls; return Task.FromResult(Reply()); }, user.Token);
        await entered.Task.WaitAsync(TestDeadline);
        user.Cancel();
        Require(await Capture(() => pending) is OperationCanceledException && globalCalls == 0,
            "User cancellation was converted into a global fallback");
        await canceled.Task.WaitAsync(TestDeadline);

        var sessionCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var selected = await SteamContentServers.LoadAsync(AppId,
            async token =>
            {
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                finally { if (token.IsCancellationRequested) sessionCanceled.TrySetResult(); }
                return Reply();
            }, _ => Task.FromResult(Reply()), CancellationToken.None, TimeSpan.FromMilliseconds(100));
        Require(selected.Count == 1, "A route deadline did not permit bounded global fallback");
        await sessionCanceled.Task.WaitAsync(TestDeadline);

        var httpCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception timedOut = await Capture(() => SteamContentServers.LoadAsync(AppId,
            _ => Task.FromResult(Reply(body: Body())),
            token => SteamContentServers.FetchGlobalAsync(() => new HttpClient(new Transport(async (_, httpToken) =>
            {
                try { await Task.Delay(Timeout.InfiniteTimeSpan, httpToken); }
                finally { if (httpToken.IsCancellationRequested) httpCanceled.TrySetResult(); }
                return ProtobufReply(Body(Row()));
            })), token), CancellationToken.None, TimeSpan.FromMilliseconds(200)));
        await httpCanceled.Task.WaitAsync(TestDeadline);
        Require(timedOut is SteamConnectionException && timedOut.InnerException is AggregateException causes &&
            causes.InnerExceptions.Count == 2 && causes.InnerExceptions[0] is SteamContentServerException &&
            causes.InnerExceptions[1] is TimeoutException,
            "Global deadline did not cancel the real SDK request or preserve both route failures");
        return 3;
    }

    public static async Task RunAsync()
    {
        int checks = CheckSelection();
        checks += await CheckActualCdnRequestAsync();
        checks += await CheckGlobalHttpAsync();
        checks += await CheckFallbackAsync();
        checks += await CheckCancellationAsync();
        Console.WriteLine($"Steam content-server checks passed: {checks} groups (TLS metadata, real SDK requests, two routes, retained failures and cancellation).");
    }
}
