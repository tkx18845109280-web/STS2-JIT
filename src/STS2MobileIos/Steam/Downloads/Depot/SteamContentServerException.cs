using SteamKit2;

namespace STS2MobileIos.Steam.Downloads.Depot;

public enum SteamContentDirectoryRoute { SteamSession, GlobalHttps }
public enum SteamContentServerFailure { DirectoryRejected, NoEligibleServers }

/// <summary>Fixed result codes and counts for directory failures, without server addresses or credentials.</summary>
public sealed class SteamContentServerException : Exception
{
    internal SteamContentServerException(SteamContentDirectoryRoute route, SteamContentServerFailure failure,
        EResult result, SteamContentServerSelection selection, Exception? inner = null)
        : base(failure == SteamContentServerFailure.DirectoryRejected
            ? "Steam did not accept the content-server directory request."
            : "Steam did not provide an eligible HTTPS content server.", inner)
    {
        Route = route;
        Failure = failure;
        Result = result;
        Received = selection.Received;
        Https = selection.Https;
        AllowedHosts = selection.AllowedHosts;
        Eligible = selection.Eligible;
    }

    public SteamContentDirectoryRoute Route { get; }
    public SteamContentServerFailure Failure { get; }
    public EResult Result { get; }
    public int Received { get; }
    public int Https { get; }
    public int AllowedHosts { get; }
    public int Eligible { get; }
}
