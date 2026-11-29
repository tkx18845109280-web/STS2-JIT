using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using STS2MobileIos.Steam.Downloads.Connection;
using STS2MobileIos.Steam.Downloads.Depot;

namespace STS2SteamBootstrap;

internal static class SetupFailureDescription
{
    // Stage and exception types are the evidence for these fixed descriptions.
    // Never infer a cause from Message/Data or expose endpoint/account text.
    internal static string Describe(Exception error, SetupStage stage)
    {
        // Preserve explicit business failures before inspecting transport
        // wrappers; a failed ownership check is not a network diagnosis.
        if (error is UnauthorizedAccessException)
            return "Steam did not confirm that this account owns the game.";
        if (error is SteamLoginFailedException)
            return "Steam sign-in failed.";
        if (error is InvalidDataException)
            return "The downloaded game files could not be prepared for this launcher version.";
        if (error is TimeoutException)
            return "Steam did not respond.";
        if (error is SteamContentServerException content)
            return content.Failure switch
            {
                SteamContentServerFailure.DirectoryRejected => "Steam rejected the content-server directory request.",
                SteamContentServerFailure.NoEligibleServers when content.Received == 0 =>
                    "Steam did not provide any content servers for this game.",
                SteamContentServerFailure.NoEligibleServers =>
                    "Steam's content-server list had no permitted HTTPS server for this game.",
                _ => "Steam content-server discovery failed.",
            };

        if (ContainsConnectionFailure(error) || (error is IOException && IsConnectionStage(stage)))
            return ConnectionDescription(stage);
        if (error is IOException && stage == SetupStage.Download)
            return "Game transfer or file access failed. Check the connection and available storage before retrying.";
        if (error is IOException)
            return "Storage or file access failed. Check free space before retrying.";
        return "Game setup stopped.";
    }

    private static bool IsConnectionStage(SetupStage stage) =>
        stage is SetupStage.Connect or SetupStage.ServerDirectory or SetupStage.QrAuth or SetupStage.Poll;

    private static string ConnectionDescription(SetupStage stage) => stage switch
    {
        SetupStage.ServerDirectory => "Could not reach Steam's server directory. Check the network connection before retrying.",
        SetupStage.QrAuth => "Steam QR sign-in could not complete because the connection failed.",
        SetupStage.Poll => "The Steam connection was interrupted while waiting for sign-in approval.",
        SetupStage.Download => "The Steam connection failed while downloading game files. Retry to resume.",
        _ => "The Steam connection failed. Check the network connection before retrying.",
    };

    private static bool ContainsConnectionFailure(Exception error)
    {
        // Retry failures can contain an AggregateException with several
        // attempts. Bound traversal, and do not use user-overridable equality.
        const int maximum = 8;
        var pending = new Queue<Exception>();
        var seen = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        pending.Enqueue(error);
        while (pending.Count > 0 && seen.Count < maximum)
        {
            Exception current = pending.Dequeue();
            if (!seen.Add(current)) continue;
            if (current is SteamConnectionException or HttpRequestException or WebSocketException or SocketException)
                return true;
            if (current is AggregateException aggregate)
            {
                foreach (Exception inner in aggregate.InnerExceptions.Take(maximum)) pending.Enqueue(inner);
            }
            else if (current.InnerException is { } inner) pending.Enqueue(inner);
        }
        return false;
    }
}
