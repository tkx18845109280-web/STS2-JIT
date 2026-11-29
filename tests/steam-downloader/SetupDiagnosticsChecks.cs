using System.Collections;
using System.Runtime.CompilerServices;
using STS2SteamBootstrap;

internal static class SetupDiagnosticsChecks
{
    private const string Secret = "private-token-fixture-39f3c801";
    private const string SignedUrl = "https://signed.example.test/depot?token=" + Secret;
    private const string SourcePath = "/private/account/secret-source/SteamLogin.cs";

    private sealed class HostileException(Exception inner) : Exception(Secret, inner)
    {
        public int TextReads;
        public override string Message { get { ++TextReads; throw new Exception("Message was inspected"); } }
        public override IDictionary Data { get { ++TextReads; throw new Exception("Data was inspected"); } }
        public override string StackTrace { get { ++TextReads; return SourcePath + " " + SignedUrl; } }
        public override string ToString() { ++TextReads; throw new Exception("ToString was inspected"); }
    }

    private static void Require(bool value, string message)
    {
        if (!value) throw new Exception(message);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void UnsupportedFixture()
    {
        var error = new PlatformNotSupportedException(SignedUrl);
        error.Data["secret-key-" + Secret] = SourcePath;
        throw error;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Exception NestedFixture()
    {
        try
        {
            try { UnsupportedFixture(); }
            catch (Exception inner) { throw new InvalidOperationException(Secret, inner); }
        }
        catch (Exception outer)
        {
            outer.Data[SignedUrl] = Secret;
            return outer;
        }
        throw new Exception("Fixture did not throw");
    }

    private static void RequireNoSecrets(string text)
    {
        Require(!text.Contains(Secret, StringComparison.Ordinal), "Diagnostic exposed a message or Data secret");
        Require(!text.Contains(SignedUrl, StringComparison.Ordinal), "Diagnostic exposed a signed URL");
        Require(!text.Contains(SourcePath, StringComparison.Ordinal), "Diagnostic exposed an overridden source path");
        Require(!text.Contains("SetupDiagnosticsChecks.cs", StringComparison.Ordinal), "Diagnostic exposed a source filename");
        Require(!text.Contains("/workspace/", StringComparison.Ordinal), "Diagnostic exposed a build source path");
        Require(!text.Contains("https:", StringComparison.Ordinal), "Diagnostic exposed a URL");
    }

    public static void Run()
    {
        string directory = Path.Combine(Path.GetTempPath(), "sts2-diagnostic-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        int checks = 0;
        try
        {
            Exception error = NestedFixture();
            SetupDiagnosticResult saved = SetupDiagnostics.Record(error, SetupStage.CreateSteamClient, directory);
            string file = Path.Combine(directory, SetupDiagnostics.LogFileName);
            string report = File.ReadAllText(file);
            Require(saved.LogWritten, "Successful write was not reported");
            Require(report.Contains("stage=create-steam-client", StringComparison.Ordinal), "Fixed stage missing");
            Require(report.Contains("System.InvalidOperationException", StringComparison.Ordinal) &&
                report.Contains("System.PlatformNotSupportedException", StringComparison.Ordinal), "Nested exception types missing");
            Require(report.Contains("hresult=0x80131539", StringComparison.Ordinal), "Platform-not-supported HResult missing");
            Require(report.Contains("SetupDiagnosticsChecks.NestedFixture", StringComparison.Ordinal) &&
                report.Contains("SetupDiagnosticsChecks.UnsupportedFixture", StringComparison.Ordinal), "Safe method stacks missing");
            Require(saved.UserDetails.Contains("Method: SetupDiagnosticsChecks.UnsupportedFixture", StringComparison.Ordinal),
                "UI did not prefer the originating inner method");
            Require(saved.UserDetails.Contains("Details saved to " + SetupDiagnostics.LogFileName, StringComparison.Ordinal),
                "Successful diagnostic path missing from UI");
            Require(saved.UserDetails.Length < 700, "UI contains an excessive stack dump");
            RequireNoSecrets(report);
            RequireNoSecrets(saved.UserDetails);
            ++checks;

            // Exception text accessors may be overridden. Only real frame
            // metadata is accepted, never the overridden StackTrace string.
            var hostile = new HostileException(error);
            var safe = SetupDiagnostics.Record(hostile, SetupStage.Connect, directory);
            Require(safe.LogWritten, "Hostile text getters prevented diagnostics");
            report = File.ReadAllText(file);
            Require(report.Contains("HostileException", StringComparison.Ordinal), "Original hostile type lost");
            Require(report.Contains("System.PlatformNotSupportedException", StringComparison.Ordinal), "Hostile wrapper hid inner error");
            Require(hostile.TextReads == 0, "Diagnostic accessed exception message/data/stack text");
            Require(!report.Contains("method-diagnostics-unavailable", StringComparison.Ordinal), "Diagnostic read a hostile exception text getter");
            RequireNoSecrets(report);
            RequireNoSecrets(safe.UserDetails);
            ++checks;

            // A real filesystem failure must not replace the original error
            // with the IOException caused by trying to save diagnostics.
            string blocker = Path.Combine(directory, "not-a-directory");
            File.WriteAllText(blocker, "fixture");
            var unsaved = SetupDiagnostics.Record(error, SetupStage.Download, blocker);
            Require(!unsaved.LogWritten, "Failed file write was reported as saved");
            Require(unsaved.UserDetails.Contains("System.InvalidOperationException", StringComparison.Ordinal), "Original error replaced after write failure");
            Require(unsaved.UserDetails.Contains("SetupDiagnosticsChecks.UnsupportedFixture", StringComparison.Ordinal), "Useful method lost after write failure");
            Require(unsaved.UserDetails.Contains("Could not save", StringComparison.Ordinal) &&
                !unsaved.UserDetails.Contains("Details saved", StringComparison.Ordinal), "UI falsely claims a diagnostic exists");
            RequireNoSecrets(unsaved.UserDetails);
            ++checks;

            var absent = SetupDiagnostics.Record(new PlatformNotSupportedException(Secret), SetupStage.ReadLogin, null);
            Require(!absent.LogWritten && absent.UserDetails.Contains("Method: unavailable", StringComparison.Ordinal),
                "Missing path/stack was not handled honestly");
            RequireNoSecrets(absent.UserDetails);
            ++checks;

            var aggregate = new AggregateException(Secret, error, new NotSupportedException(SignedUrl));
            var combined = SetupDiagnostics.Record(aggregate, SetupStage.Poll, directory);
            report = File.ReadAllText(file);
            Require(combined.LogWritten && report.Contains("System.NotSupportedException", StringComparison.Ordinal) &&
                report.Contains("System.PlatformNotSupportedException", StringComparison.Ordinal), "Aggregate sibling or nested error missing");
            RequireNoSecrets(report);
            ++checks;

            Exception deep = error;
            for (int index = 0; index < 40; ++index) deep = new InvalidOperationException(Secret, deep);
            var bounded = SetupDiagnostics.Record(deep, SetupStage.Activate, directory);
            report = File.ReadAllText(file);
            Require(bounded.LogWritten && report.Contains("exception-limit-reached", StringComparison.Ordinal), "Deep chain was not bounded");
            Require(report.Length < 32768, "Diagnostic grew beyond the bounded metadata budget");
            RequireNoSecrets(report);
            ++checks;

            string[] required = ["read-login", "create-steam-client", "connect", "qr-auth", "poll", "download", "prepare", "activate"];
            string[] identifiers = Enum.GetValues<SetupStage>().Select(SetupDiagnostics.StageIdentifier).ToArray();
            Require(required.All(identifiers.Contains), "A required fixed stage is missing");
            Require(SetupDiagnostics.StageIdentifier((SetupStage)int.MaxValue) == "unknown", "Unknown stage was not safely normalized");
            ++checks;

            Console.WriteLine($"Setup diagnostics checks passed: {checks} groups (safe nested stacks, no secrets, write failure and bounds).");
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
