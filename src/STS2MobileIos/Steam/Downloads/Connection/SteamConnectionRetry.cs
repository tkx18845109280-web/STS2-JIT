using SteamKit2.Discovery;
namespace STS2MobileIos.Steam.Downloads.Connection;

/// <summary>A bounded sequence of distinct, policy-approved Steam connection endpoints.</summary>
public static class SteamConnectionRetry
{
    public const int MaximumAttempts = 3;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(300);

    public static IReadOnlyList<ServerRecord> SelectCandidates(IEnumerable<ServerRecord> servers) =>
        servers.Where(PolicyServerListProvider.IsReachable)
            .DistinctBy(server => server.GetHost(), StringComparer.OrdinalIgnoreCase)
            .Take(MaximumAttempts)
            .ToArray();

    public static async Task RunAsync(IEnumerable<ServerRecord> servers,
        Func<ServerRecord, CancellationToken, Task> connect,
        CancellationToken cancellationToken,
        Action<int, int>? attemptProgress = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var candidates = SelectCandidates(servers);
        if (candidates.Count == 0)
            throw new SteamConnectionException("Steam returned no permitted connection servers.");

        delay ??= static (duration, cancellation) => Task.Delay(duration, cancellation);
        var failures = new List<Exception>(candidates.Count);
        for (int index = 0; index < candidates.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            attemptProgress?.Invoke(index + 1, candidates.Count);
            try
            {
                await connect(candidates[index], cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                return;
            }
            catch (Exception error) when (error is SteamConnectionException or TimeoutException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                failures.Add(error);
            }

            if (index + 1 < candidates.Count)
                await delay(RetryDelay, cancellationToken).ConfigureAwait(false);
        }

        throw new SteamConnectionException("Steam could not connect to the available servers.",
            new AggregateException("The Steam connection attempts failed.", failures));
    }
}
