using System.Collections;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using SteamKit2;
using STS2MobileIos.Steam.Downloads.Connection;
using STS2MobileIos.Steam.Downloads.Depot;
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

            string[] required = ["read-login", "create-steam-client", "server-directory", "connect", "qr-auth", "poll", "download", "prepare", "activate"];
            string[] identifiers = Enum.GetValues<SetupStage>().Select(SetupDiagnostics.StageIdentifier).ToArray();
            Require(required.All(identifiers.Contains), "A required fixed stage is missing");
            Require(SetupDiagnostics.StageIdentifier((SetupStage)int.MaxValue) == "unknown", "Unknown stage was not safely normalized");
            ++checks;

            var socket = new SocketException((int)SocketError.ConnectionRefused);
            socket.Data[Secret] = SignedUrl;
            var http = new HttpRequestException(HttpRequestError.ConnectionError, SignedUrl, socket, HttpStatusCode.BadGateway);
            http.Data[SourcePath] = Secret;
            var webSocket = new WebSocketException(WebSocketError.ConnectionClosedPrematurely, SignedUrl);
            var finalHttp = new HttpRequestException(HttpRequestError.NameResolutionError, Secret);
            var attempts = new SteamConnectionException("Fixed connection failure.",
                new AggregateException(Secret, http, webSocket, finalHttp));
            var network = SetupDiagnostics.Record(attempts, SetupStage.ServerDirectory, directory);
            report = File.ReadAllText(file);
            Require(network.LogWritten && report.Contains("stage=server-directory", StringComparison.Ordinal), "Server-directory diagnostics missing");
            Require(report.Contains("HttpRequestError=ConnectionError(", StringComparison.Ordinal) &&
                report.Contains("HttpRequestError=NameResolutionError(", StringComparison.Ordinal), "Aggregated HTTP attempt codes lost");
            Require(report.Contains("HttpStatusCode=BadGateway(502)", StringComparison.Ordinal), "Safe HTTP status code missing");
            Require(report.Contains("SocketErrorCode=ConnectionRefused(", StringComparison.Ordinal), "Safe socket code missing");
            Require(report.Contains("WebSocketErrorCode=ConnectionClosedPrematurely(", StringComparison.Ordinal), "Safe WebSocket code missing");
            Require(network.UserDetails.Contains("Network:", StringComparison.Ordinal) &&
                network.UserDetails.Contains("SocketErrorCode=", StringComparison.Ordinal), "UI omitted available network codes");
            Require(network.UserDetails.Length < 1000, "Network UI became an excessive exception dump");
            RequireNoSecrets(report);
            RequireNoSecrets(network.UserDetails);
            ++checks;

            // Use the production retry hierarchy, including the per-attempt
            // connection wrapper. A small breadth-first exception limit used
            // to omit all three innermost socket causes from this shape.
            SocketError[] socketCodes = [SocketError.HostNotFound, SocketError.ConnectionRefused, SocketError.TimedOut];
            var fullAttempts = new SteamConnectionException("Fixed final connection error.",
                new AggregateException("Fixed attempts.", socketCodes.Select(code =>
                    new SteamConnectionException("Fixed attempt.",
                        new HttpRequestException(HttpRequestError.ConnectionError, Secret, new SocketException((int)code))))));
            SetupDiagnostics.Record(fullAttempts, SetupStage.Connect, directory);
            report = File.ReadAllText(file);
            foreach (SocketError code in socketCodes)
                Require(report.Contains("SocketErrorCode=" + code + "(", StringComparison.Ordinal),
                    "A real inner socket cause was truncated by the retry wrappers.");
            RequireNoSecrets(report);
            ++checks;

            var unknownCode = new HttpRequestException((HttpRequestError)987654, SignedUrl, null, (HttpStatusCode)799);
            var numeric = SetupDiagnostics.Record(unknownCode, SetupStage.Connect, directory);
            report = File.ReadAllText(file);
            Require(numeric.LogWritten && report.Contains("HttpRequestError=987654\n", StringComparison.Ordinal) &&
                report.Contains("HttpStatusCode=799\n", StringComparison.Ordinal), "Unknown enum codes were not recorded numerically");
            RequireNoSecrets(report);
            ++checks;

            var networkUnsaved = SetupDiagnostics.Record(attempts, SetupStage.Connect, blocker);
            Require(!networkUnsaved.LogWritten && networkUnsaved.UserDetails.Contains("Network:", StringComparison.Ordinal),
                "A log write failure hid safe network codes");
            Require(networkUnsaved.UserDetails.Contains("SteamConnectionException", StringComparison.Ordinal) &&
                !networkUnsaved.UserDetails.Contains("Details saved", StringComparison.Ordinal), "Network write failure replaced the original or claimed success");
            RequireNoSecrets(networkUnsaved.UserDetails);
            ++checks;

            checks += CheckFailureDescriptions(attempts, http, webSocket, socket);

            var sessionSelection = new SteamContentServerSelection([], 5, 3, 2, 0);
            var sessionFailure = new SteamContentServerException(SteamContentDirectoryRoute.SteamSession,
                SteamContentServerFailure.NoEligibleServers, EResult.OK, sessionSelection);
            sessionFailure.Data[SignedUrl] = Secret;
            var globalFailure = new SteamContentServerException(SteamContentDirectoryRoute.GlobalHttps,
                SteamContentServerFailure.DirectoryRejected, EResult.AccessDenied,
                new SteamContentServerSelection([], 0, 0, 0, 0));
            var contentFailure = new SteamContentServerException(globalFailure.Route, globalFailure.Failure,
                globalFailure.Result, new SteamContentServerSelection([], 0, 0, 0, 0),
                new AggregateException(SignedUrl, sessionFailure, globalFailure));
            var contentDetails = SetupDiagnostics.Record(contentFailure, SetupStage.Download, directory);
            report = File.ReadAllText(file);
            Require(contentDetails.LogWritten && report.StartsWith("setup-diagnostics-v3\n", StringComparison.Ordinal),
                "Content directory diagnostics did not use the new format");
            Require(report.Contains("route=SteamSession(", StringComparison.Ordinal) &&
                report.Contains("route=GlobalHttps(", StringComparison.Ordinal), "One directory route was lost");
            Require(report.Contains("failure=NoEligibleServers(", StringComparison.Ordinal) &&
                report.Contains("failure=DirectoryRejected(", StringComparison.Ordinal), "Directory failure categories were lost");
            Require(report.Contains("result=AccessDenied(15)", StringComparison.Ordinal) &&
                report.Contains("received=5 https=3 allowed-hosts=2 eligible=0", StringComparison.Ordinal),
                "Safe content-server result/counts missing");
            Require(contentDetails.UserDetails.Contains("Content directory: GlobalHttps(", StringComparison.Ordinal) &&
                !contentDetails.UserDetails.Contains("Content directory: SteamSession(", StringComparison.Ordinal),
                "UI replaced the final route with an earlier directory failure");
            Require(contentDetails.UserDetails.Length < 1000, "Directory diagnostics overflowed the compact UI");
            RequireNoSecrets(report);
            RequireNoSecrets(contentDetails.UserDetails);
            Require(SetupFailureDescription.Describe(contentFailure, SetupStage.Download) ==
                "Steam rejected the content-server directory request.", "Directory rejection lost its specific description");
            Require(SetupFailureDescription.Describe(sessionFailure, SetupStage.Download).Contains("permitted HTTPS", StringComparison.Ordinal),
                "An entirely filtered server list was described as a generic setup failure");
            var emptyDirectory = new SteamContentServerException(SteamContentDirectoryRoute.GlobalHttps,
                SteamContentServerFailure.NoEligibleServers, EResult.OK, new SteamContentServerSelection([], 0, 0, 0, 0));
            Require(SetupFailureDescription.Describe(emptyDirectory, SetupStage.Download).Contains("did not provide any", StringComparison.Ordinal),
                "Empty and entirely filtered directory results were conflated");
            ++checks;

            var finalTransport = new SteamConnectionException("Fixed final network error.",
                new AggregateException(Secret, sessionFailure, http));
            var transportDetails = SetupDiagnostics.Record(finalTransport, SetupStage.Download, directory);
            report = File.ReadAllText(file);
            Require(report.Contains("content-directory route=SteamSession(", StringComparison.Ordinal) &&
                report.Contains("HttpRequestError=ConnectionError(", StringComparison.Ordinal), "Mixed directory/transport causes were not retained");
            Require(!transportDetails.UserDetails.Contains("Content directory:", StringComparison.Ordinal) &&
                transportDetails.UserDetails.Contains("Network:", StringComparison.Ordinal), "Earlier directory failure displaced the final network cause");
            Require(SetupFailureDescription.Describe(finalTransport, SetupStage.Download).Contains("connection failed", StringComparison.Ordinal),
                "The final network failure was incorrectly classified as a directory rejection");
            RequireNoSecrets(report);
            RequireNoSecrets(transportDetails.UserDetails);
            ++checks;

            var contentUnsaved = SetupDiagnostics.Record(contentFailure, SetupStage.Download, blocker);
            Require(!contentUnsaved.LogWritten && contentUnsaved.UserDetails.Contains("Content directory:", StringComparison.Ordinal) &&
                !contentUnsaved.UserDetails.Contains("Details saved", StringComparison.Ordinal), "Write failure hid or misreported directory diagnostics");
            RequireNoSecrets(contentUnsaved.UserDetails);
            ++checks;

            Console.WriteLine($"Setup diagnostics checks passed: {checks} groups (safe stacks/network codes, classification, no secrets, write failure and bounds).");
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static int CheckFailureDescriptions(params Exception[] networkErrors)
    {
        foreach (SetupStage stage in new[] { SetupStage.Connect, SetupStage.ServerDirectory, SetupStage.QrAuth, SetupStage.Poll })
        {
            string description = SetupFailureDescription.Describe(new IOException(SignedUrl), stage);
            Require(description.Contains("Steam", StringComparison.Ordinal) &&
                !description.Contains("Storage", StringComparison.Ordinal), "Connection-stage I/O was misclassified as storage");
            RequireNoSecrets(description);
        }
        foreach (Exception error in networkErrors)
        {
            string description = SetupFailureDescription.Describe(error, SetupStage.Activate);
            Require(description.Contains("Steam", StringComparison.Ordinal) &&
                !description.Contains("Storage", StringComparison.Ordinal), "A typed network failure was misclassified by stage");
            RequireNoSecrets(description);
        }
        var wrapped = new HostileException(new AggregateException(Secret,
            new InvalidOperationException(Secret), new HttpRequestException(SignedUrl)));
        string nested = SetupFailureDescription.Describe(wrapped, SetupStage.ReadLogin);
        Require(nested.Contains("Steam connection", StringComparison.Ordinal), "A wrapped aggregate network failure was lost");
        Require(wrapped.TextReads == 0, "Classification read exception text or Data");
        RequireNoSecrets(nested);

        string download = SetupFailureDescription.Describe(new IOException(Secret), SetupStage.Download);
        Require(download.Contains("transfer", StringComparison.Ordinal) && download.Contains("file", StringComparison.Ordinal),
            "Download I/O was attributed only to local storage");
        RequireNoSecrets(download);

        Require(SetupFailureDescription.Describe(new UnauthorizedAccessException(Secret), SetupStage.Connect) ==
            "Steam did not confirm that this account owns the game.", "Ownership failure classification changed");
        Require(SetupFailureDescription.Describe(new SteamLoginFailedException(EResult.AccessDenied), SetupStage.Poll) ==
            "Steam sign-in failed.", "Login failure classification changed");
        Require(SetupFailureDescription.Describe(new InvalidDataException(Secret), SetupStage.Download) ==
            "The downloaded game files could not be prepared for this launcher version.", "Invalid game data classification changed");
        Require(SetupFailureDescription.Describe(new IOException(Secret), SetupStage.Activate) ==
            "Storage or file access failed. Check free space before retrying.", "Local activation I/O classification changed");
        Require(SetupFailureDescription.Describe(new TimeoutException(Secret), SetupStage.Connect) ==
            "Steam did not respond.", "Timeout classification changed");
        Require(SetupFailureDescription.Describe(new TimeoutException(Secret, new HttpRequestException(SignedUrl)), SetupStage.Connect) ==
            "Steam did not respond.", "An explicit timeout was replaced by its inner transport category");
        Require(SetupFailureDescription.Describe(new PlatformNotSupportedException(Secret), SetupStage.CreateSteamClient) ==
            "Game setup stopped.", "Unknown failure was assigned an unsupported cause");
        return 4;
    }
}
