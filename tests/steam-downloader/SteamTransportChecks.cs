using System.Net;
using System.Net.Sockets;
using STS2MobileIos.Steam.Downloads.Connection;
using STS2MobileIos.Steam.Downloads.Network;

internal static class SteamTransportChecks
{
    private sealed class Transport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        {
            Interlocked.Increment(ref Calls);
            return send(request, cancellation);
        }
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellation) =>
            SendAsync(request, cancellation).GetAwaiter().GetResult();
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static async Task<Exception> Capture(Task operation)
    {
        try { await operation; }
        catch (Exception error) { return error; }
        throw new Exception("The operation should have failed.");
    }

    private static HttpRequestMessage Request(string uri = "https://api.steampowered.com/") => new(HttpMethod.Get, uri);

    public static async Task RunAsync()
    {
        int checks = 0;
        var diagnostics = new SteamNetworkDiagnostics();
        diagnostics.BeginAttempt();
        var original = new HttpRequestException(HttpRequestError.NameResolutionError,
            "private-URL-must-not-be-logged", new SocketException((int)SocketError.HostNotFound));
        using (var invoker = new HttpMessageInvoker(new SteamOnlyHandler(
            new Transport((_, _) => Task.FromException<HttpResponseMessage>(original)), diagnostics: diagnostics)))
        using (var request = Request())
        {
            Require(ReferenceEquals(await Capture(invoker.SendAsync(request, CancellationToken.None)), original),
                "The guarded handler replaced the transport exception.");
            Require(ReferenceEquals(diagnostics.LastError, original), "The real DNS/TLS error was not retained.");
        }
        ++checks;

        // The previous socket may finish shutting down after a retry begins.
        // Its error must not replace the current endpoint's evidence.
        var late = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var newer = new HttpRequestException(HttpRequestError.SecureConnectionError, "fixture TLS failure");
        int requests = 0;
        using (var invoker = new HttpMessageInvoker(new SteamOnlyHandler(new Transport((_, _) =>
            Interlocked.Increment(ref requests) == 1 ? late.Task : Task.FromException<HttpResponseMessage>(newer)),
            diagnostics: diagnostics)))
        using (var first = Request())
        using (var second = Request())
        {
            diagnostics.BeginAttempt();
            Task<HttpResponseMessage> oldRequest = invoker.SendAsync(first, CancellationToken.None);
            diagnostics.BeginAttempt();
            await Capture(invoker.SendAsync(second, CancellationToken.None));
            late.SetException(original);
            await Capture(oldRequest);
            Require(ReferenceEquals(diagnostics.LastError, newer), "An older request overwrote the current failure.");
            diagnostics.BeginAttempt();
            Require(diagnostics.LastError == null, "A new attempt inherited a stale transport error.");
        }
        ++checks;

        using (var invoker = new HttpMessageInvoker(new SteamOnlyHandler(new Transport((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden))), diagnostics: diagnostics)))
        using (var request = Request())
        using (var response = await invoker.SendAsync(request, CancellationToken.None))
        {
            Require(response.StatusCode == HttpStatusCode.Forbidden, "HTTP protocol handling was changed.");
            Require(diagnostics.LastError is HttpRequestException { StatusCode: HttpStatusCode.Forbidden },
                "A rejected HTTP/WebSocket handshake lost its numeric status.");
        }
        ++checks;

        var blockedTransport = new Transport((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        using (var invoker = new HttpMessageInvoker(new SteamOnlyHandler(blockedTransport, diagnostics: diagnostics)))
        using (var request = Request("https://unapproved.example.invalid/?token=private-fixture"))
        {
            Exception rejected = await Capture(invoker.SendAsync(request, CancellationToken.None));
            Require(rejected is NetworkPolicyException && blockedTransport.Calls == 0,
                "Diagnostics bypassed the destination policy.");
            Require(ReferenceEquals(diagnostics.LastError, rejected), "Policy rejection evidence was discarded.");
        }
        ++checks;

        using (var invoker = new HttpMessageInvoker(new SteamOnlyHandler(new Transport((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.TemporaryRedirect))), diagnostics: diagnostics)))
        using (var request = Request())
        {
            Exception rejected = await Capture(invoker.SendAsync(request, CancellationToken.None));
            Require(rejected is NetworkPolicyException, "Diagnostics allowed a previously rejected redirect.");
        }
        ++checks;

        using (var invoker = new HttpMessageInvoker(new SteamOnlyHandler(new Transport((_, _) =>
            Task.FromException<HttpResponseMessage>(original)), diagnostics: diagnostics)))
        using (var request = Request())
        {
            diagnostics.BeginAttempt();
            try { using var response = invoker.Send(request, CancellationToken.None); }
            catch (Exception error)
            {
                Require(ReferenceEquals(error, original) && ReferenceEquals(diagnostics.LastError, original),
                    "The synchronous transport path lost the original exception.");
            }
            Require(ReferenceEquals(diagnostics.LastError, original), "Synchronous diagnostics were not called.");
        }
        ++checks;

        // Run the real SteamDirectory request construction with a fake handler.
        // SteamKit changes HttpClient.Timeout to 100 seconds; the provider must
        // still cancel the underlying request at its independent deadline.
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        HttpClient? owned = null;
        TimeSpan? steamKitTimeout = null;
        var waiting = new Transport(async (_, cancellation) =>
        {
            steamKitTimeout = owned!.Timeout;
            try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellation); }
            finally { if (cancellation.IsCancellationRequested) canceled.TrySetResult(); }
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var provider = new PolicyServerListProvider(
            () => owned = new HttpClient(waiting) { Timeout = TimeSpan.FromMilliseconds(1) },
            TimeSpan.FromMilliseconds(500));
        Exception timeout = await Capture(provider.FetchServerListAsync());
        await canceled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Require(timeout is TimeoutException, "Directory deadline was not reported as a timeout.");
        Require(steamKitTimeout == TimeSpan.FromSeconds(100), "The test did not exercise SteamKit's timeout override.");
        ++checks;

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelable = new Transport(async (_, cancellation) =>
        {
            entered.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellation); }
            finally { if (cancellation.IsCancellationRequested) requestCanceled.TrySetResult(); }
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var end = new CancellationTokenSource();
        provider = new PolicyServerListProvider(() => new HttpClient(cancelable), TimeSpan.FromSeconds(10));
        Task<IEnumerable<SteamKit2.Discovery.ServerRecord>> pending = provider.FetchServerListAsync(end.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        end.Cancel();
        Require(await Capture(pending) is OperationCanceledException, "User cancellation became a network timeout.");
        await requestCanceled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        ++checks;

        Console.WriteLine($"Steam transport checks passed: {checks} groups (real causes, request generations, policy and bounded cancellation).");
    }
}
