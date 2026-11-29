using SteamKit2;
using STS2MobileIos.Steam.Downloads.Connection;
using STS2SteamBootstrap;

internal static class SteamLoginRecoveryChecks
{
    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    public static async Task RunAsync()
    {
        foreach (EResult result in new[] { EResult.InvalidPassword, EResult.InvalidSignature,
                     EResult.AccessDenied, EResult.Expired, EResult.Revoked })
        {
            int qr = 0, clear = 0, attempts = 0;
            int downloaded = await SteamLoginRecovery.RunAsync("stored-fixture",
                () => { qr++; return Task.FromResult("new-fixture"); },
                credential =>
                {
                    attempts++;
                    return credential == "stored-fixture"
                        ? Task.FromException<int>(new SteamLoginFailedException(result))
                        : Task.FromResult(42);
                }, () => clear++);
            Assert(downloaded == 42 && qr == 1 && clear == 1 && attempts == 2,
                "Explicit stored logon rejection did not trigger exactly one fresh QR attempt");
        }

        foreach (Exception failure in new Exception[]
        {
            new IOException("Synthetic network failure"), new TimeoutException(), new OperationCanceledException(),
            new UnauthorizedAccessException("Synthetic ownership rejection"),
            new SteamLoginFailedException(EResult.NoConnection),
            new SteamLoginFailedException(EResult.Timeout),
            new SteamLoginFailedException(EResult.ServiceUnavailable),
            new SteamLoginFailedException(EResult.RateLimitExceeded)
        })
        {
            int qr = 0, clear = 0;
            try
            {
                await SteamLoginRecovery.RunAsync("stored-fixture",
                    () => { qr++; return Task.FromResult("new-fixture"); },
                    _ => Task.FromException<int>(failure), () => clear++);
                throw new Exception("A non-authentication failure was swallowed");
            }
            catch (Exception observed) when (ReferenceEquals(observed, failure)) { }
            Assert(qr == 0 && clear == 0, "A network, cancellation or ownership failure erased saved credentials");
        }

        foreach (bool hadStored in new[] { false, true })
        {
            int qr = 0, clear = 0, attempts = 0;
            var rejected = new SteamLoginFailedException(EResult.InvalidPassword);
            try
            {
                await SteamLoginRecovery.RunAsync(hadStored ? "stored-fixture" : null,
                    () => { qr++; return Task.FromResult("new-fixture"); },
                    _ => { attempts++; return Task.FromException<int>(rejected); }, () => clear++);
                throw new Exception("A repeatedly rejected login was accepted");
            }
            catch (SteamLoginFailedException observed) when (ReferenceEquals(observed, rejected)) { }
            Assert(qr == 1 && clear == (hadStored ? 2 : 1) && attempts == (hadStored ? 2 : 1),
                "A fresh rejected login caused a QR loop or left the rejected token stored");
        }

        int successfulQr = 0, successfulClear = 0;
        int reused = await SteamLoginRecovery.RunAsync("valid-fixture",
            () => { successfulQr++; return Task.FromResult("unneeded-fixture"); },
            _ => Task.FromResult(17), () => successfulClear++);
        Assert(reused == 17 && successfulQr == 0 && successfulClear == 0,
            "A valid stored login was not reused");

        int qrAfterKeychainFailure = 0;
        var keychainFailure = new IOException("Synthetic Keychain failure");
        try
        {
            await SteamLoginRecovery.RunAsync("rejected-fixture",
                () => { qrAfterKeychainFailure++; return Task.FromResult("new-fixture"); },
                _ => Task.FromException<int>(new SteamLoginFailedException(EResult.Expired)),
                () => throw keychainFailure);
            throw new Exception("Keychain failure was swallowed");
        }
        catch (IOException observed) when (ReferenceEquals(observed, keychainFailure)) { }
        Assert(qrAfterKeychainFailure == 0, "Login continued after rejected-token cleanup failed");
        Console.WriteLine("Steam login recovery checks passed: rejection-only reset, one QR retry, no credential loss on network or ownership errors.");
    }
}
