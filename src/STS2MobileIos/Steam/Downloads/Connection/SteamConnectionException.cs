namespace STS2MobileIos.Steam.Downloads.Connection;

/// <summary>A failed Steam connection, distinct from a local storage failure.</summary>
public sealed class SteamConnectionException(string message, Exception? innerException = null)
    : IOException(message, innerException);
