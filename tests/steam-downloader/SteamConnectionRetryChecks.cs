using SteamKit2;
using SteamKit2.Discovery;
using STS2MobileIos.Steam.Downloads.Connection;

internal static class SteamConnectionRetryChecks
{
    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static ServerRecord Server(string host, int port = 443) =>
        ServerRecord.CreateServer(host, port, ProtocolTypes.WebSocket);

    private static Task NoDelay(TimeSpan _, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public static async Task RunAsync()
    {
        ServerRecord[] directory =
        [
            Server("cmp1-hkg1.steamserver.net", 27018),
            Server("not-steam.example"),
            ServerRecord.CreateServer("cmp0-hkg1.steamserver.net", 443, ProtocolTypes.Tcp),
            Server("cmp1-hkg1.steamserver.net"),
            Server("CMP1-HKG1.STEAMSERVER.NET"),
            Server("cmp1-sgp1.steamserver.net"),
            Server("cmp1-tyo3.steamserver.net"),
            Server("cmp1-sea1.steamserver.net")
        ];
        var selected = SteamConnectionRetry.SelectCandidates(directory);
        Assert(selected.Select(server => server.GetHost()).SequenceEqual(new[]
        {
            "cmp1-hkg1.steamserver.net", "cmp1-sgp1.steamserver.net", "cmp1-tyo3.steamserver.net"
        }), "Candidates were not restricted to three distinct permitted WSS endpoints");

        var visits = new List<string>();
        var progress = new List<(int Current, int Total)>();
        await SteamConnectionRetry.RunAsync(directory, (server, _) =>
        {
            visits.Add(server.GetHost());
            return visits.Count == 1
                ? Task.FromException(new SteamConnectionException("Synthetic first-server failure"))
                : Task.CompletedTask;
        }, CancellationToken.None, (current, total) => progress.Add((current, total)), NoDelay);
        Assert(visits.SequenceEqual(new[] { "cmp1-hkg1.steamserver.net", "cmp1-sgp1.steamserver.net" }) &&
               progress.SequenceEqual(new[] { (1, 3), (2, 3) }),
            "The retry did not advance to a distinct server or did not stop after success");

        visits.Clear();
        var transportFailure = new HttpRequestException("Synthetic transport failure");
        Exception[] failures =
        [
            new SteamConnectionException("Synthetic transport failure", transportFailure),
            new TimeoutException("Synthetic second-server timeout"),
            new SteamConnectionException("Synthetic disconnect without a transport exception")
        ];
        try
        {
            await SteamConnectionRetry.RunAsync(directory, (server, _) =>
            {
                visits.Add(server.GetHost());
                return Task.FromException(failures[visits.Count - 1]);
            }, CancellationToken.None, delay: NoDelay);
            throw new Exception("Exhausted connection attempts did not fail");
        }
        catch (SteamConnectionException error)
        {
            Assert(error.InnerException is AggregateException aggregate &&
                   aggregate.InnerExceptions.Count == 3 &&
                   aggregate.InnerExceptions.SequenceEqual(failures) &&
                   ReferenceEquals(aggregate.InnerExceptions[0].GetBaseException(), transportFailure),
                "The final connection error discarded one or more transport exceptions");
        }
        Assert(visits.Count == 3 && visits.Distinct().Count() == 3,
            "Connection retries exceeded the three-server limit or repeated an endpoint");

        var firstAttemptStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishFirstAttempt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int inFlight = 0, highestInFlight = 0, serialAttempts = 0;
        Task serialRun = SteamConnectionRetry.RunAsync(directory, async (_, _) =>
        {
            int current = Interlocked.Increment(ref inFlight);
            highestInFlight = Math.Max(highestInFlight, current);
            int number = Interlocked.Increment(ref serialAttempts);
            try
            {
                if (number == 1)
                {
                    firstAttemptStarted.TrySetResult();
                    await finishFirstAttempt.Task.ConfigureAwait(false);
                    throw new SteamConnectionException("Synthetic deferred failure");
                }
            }
            finally { Interlocked.Decrement(ref inFlight); }
        }, CancellationToken.None, delay: NoDelay);
        await firstAttemptStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert(serialAttempts == 1 && !serialRun.IsCompleted,
            "Another endpoint was started while the first attempt was in progress");
        finishFirstAttempt.TrySetResult();
        await serialRun.WaitAsync(TimeSpan.FromSeconds(2));
        Assert(serialAttempts == 2 && highestInFlight == 1 && inFlight == 0,
            "Connection attempts overlapped or continued after success");

        int attempts = 0;
        using (var cancellation = new CancellationTokenSource())
        {
            try
            {
                await SteamConnectionRetry.RunAsync(directory, (_, _) =>
                {
                    attempts++;
                    cancellation.Cancel();
                    return Task.FromException(new SteamConnectionException("Synthetic cancelled connection"));
                }, cancellation.Token, delay: NoDelay);
                throw new Exception("Cancellation was converted into a connection failure");
            }
            catch (OperationCanceledException) { }
        }
        Assert(attempts == 1, "Cancellation started another connection attempt");

        var unexpected = new InvalidOperationException("Synthetic callback failure");
        attempts = 0;
        try
        {
            await SteamConnectionRetry.RunAsync(directory, (_, _) =>
            {
                attempts++;
                return Task.FromException(unexpected);
            }, CancellationToken.None, delay: NoDelay);
            throw new Exception("A non-network failure was swallowed");
        }
        catch (Exception error) when (ReferenceEquals(error, unexpected)) { }
        Assert(attempts == 1, "A non-network failure was retried");

        attempts = 0;
        try
        {
            await SteamConnectionRetry.RunAsync([Server("not-steam.example")], (_, _) =>
            {
                attempts++;
                return Task.CompletedTask;
            }, CancellationToken.None, delay: NoDelay);
            throw new Exception("An empty permitted server list was accepted");
        }
        catch (SteamConnectionException) { }
        Assert(attempts == 0, "An unapproved connection endpoint reached the transport");

        Console.WriteLine("Steam connection retry checks passed: distinct WSS servers, bounded attempts, cancellation and retained transport errors.");
    }
}
