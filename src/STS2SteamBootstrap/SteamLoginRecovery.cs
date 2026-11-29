using SteamKit2;
using STS2MobileIos.Steam.Downloads.Connection;

namespace STS2SteamBootstrap;

/// <summary>
/// A stored refresh token can expire or be revoked independently of this app.
/// Recover only from an explicit Steam logon rejection, never from a network
/// failure or a denied game/depot ownership request. No credentials are logged.
/// </summary>
public static class SteamLoginRecovery
{
    // These are the access-token rejection results handled by SteamRE's
    // DepotDownloader Steam3Session.LogOnCallback. This policy applies only to
    // SteamLoginFailedException from the account logon callback.
    private static bool IsRejected(EResult result) => result is
        EResult.InvalidPassword or EResult.InvalidSignature or EResult.AccessDenied
        or EResult.Expired or EResult.Revoked;

    public static async Task<TResult> RunAsync<TCredential, TResult>(
        TCredential? storedCredential,
        Func<Task<TCredential>> approveQrLogin,
        Func<TCredential, Task<TResult>> useCredential,
        Action clearStoredCredential,
        Action? onStoredLoginRejected = null) where TCredential : class
    {
        TCredential credential = storedCredential ?? await approveQrLogin().ConfigureAwait(false);
        try
        {
            return await useCredential(credential).ConfigureAwait(false);
        }
        catch (SteamLoginFailedException error) when (IsRejected(error.Result))
        {
            clearStoredCredential();
            // A just-approved login must not enter an endless QR retry loop.
            if (storedCredential is null) throw;
        }

        onStoredLoginRejected?.Invoke();
        credential = await approveQrLogin().ConfigureAwait(false);
        try
        {
            return await useCredential(credential).ConfigureAwait(false);
        }
        catch (SteamLoginFailedException error) when (IsRejected(error.Result))
        {
            clearStoredCredential();
            throw;
        }
    }
}
