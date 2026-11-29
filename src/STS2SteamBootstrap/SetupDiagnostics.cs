using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using STS2MobileIos.Steam.Downloads.Depot;

namespace STS2SteamBootstrap;

// Never use status text, server responses or account data as a stage identifier.
internal enum SetupStage
{
    Initialize, ReadLogin, CreateSteamClient, ServerDirectory, Connect, QrAuth, Poll,
    SaveLogin, Download, Prepare, Activate, Ready,
}

internal readonly record struct SetupDiagnosticResult(string UserDetails, bool LogWritten);

internal static class SetupDiagnostics
{
    internal const string LogFileName = "steam-setup-error.log";
    // Three connection attempts each carry a wrapper plus HTTP/TLS/socket
    // inner exceptions. Keep their actual causes within the bounded report.
    private const int MaximumExceptions = 16;
    private const int MaximumFrames = 16;
    private const int MaximumNameLength = 192;

    internal static string StageIdentifier(SetupStage stage) => stage switch
    {
        SetupStage.Initialize => "initialize",
        SetupStage.ReadLogin => "read-login",
        SetupStage.CreateSteamClient => "create-steam-client",
        SetupStage.ServerDirectory => "server-directory",
        SetupStage.Connect => "connect",
        SetupStage.QrAuth => "qr-auth",
        SetupStage.Poll => "poll",
        SetupStage.SaveLogin => "save-login",
        SetupStage.Download => "download",
        SetupStage.Prepare => "prepare",
        SetupStage.Activate => "activate",
        SetupStage.Ready => "ready",
        _ => "unknown",
    };

    // A diagnostic failure must not replace the original setup error. In
    // particular, do not inspect Message/Data, call Exception.ToString(), or
    // copy Exception.StackTrace (which can contain source paths or overrides).
    internal static SetupDiagnosticResult Record(Exception error, SetupStage stage, string? documents)
    {
        string identifier = StageIdentifier(stage);
        string type = MetadataName(error.GetType().FullName);
        string? relevantMethod = null;
        var networkCodes = new Dictionary<string, string>(StringComparer.Ordinal);
        var report = new StringBuilder("setup-diagnostics-v3\n");
        report.Append("stage=").Append(identifier).Append('\n');
        report.Append("original-type=").Append(type).Append('\n');

        try
        {
            var pending = new Queue<(Exception Error, int Depth)>();
            var seen = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
            pending.Enqueue((error, 0));
            int count = 0;
            int relevantDepth = -1;
            while (pending.Count > 0 && count < MaximumExceptions)
            {
                var current = pending.Dequeue();
                if (!seen.Add(current.Error)) continue;
                report.AppendFormat(CultureInfo.InvariantCulture,
                    "exception[{0}] depth={1} type={2} hresult=0x{3:X8}\n",
                    count++, current.Depth, MetadataName(current.Error.GetType().FullName), current.Error.HResult);
                foreach (var code in SafeNetworkCodes(current.Error))
                {
                    report.Append("  network ").Append(code.Key).Append('=').Append(code.Value).Append('\n');
                    // At most four fixed keys are possible. Keep the later
                    // inner/attempt code for the short UI; the log has all.
                    networkCodes[code.Key] = code.Value;
                }
                if (current.Error is SteamContentServerException directoryFailure)
                    report.AppendFormat(CultureInfo.InvariantCulture,
                        "  content-directory route={0} failure={1} result={2} received={3} https={4} allowed-hosts={5} eligible={6}\n",
                        EnumCode(directoryFailure.Route), EnumCode(directoryFailure.Failure), EnumCode(directoryFailure.Result),
                        directoryFailure.Received, directoryFailure.Https, directoryFailure.AllowedHosts, directoryFailure.Eligible);
                var methods = SafeMethods(current.Error);
                foreach (string method in methods) report.Append("  at ").Append(method).Append('\n');
                if (methods.Count == 0) report.Append("  method-unavailable\n");
                // Prefer the originating inner exception over an await/rethrow
                // wrapper. Framework methods are useful evidence and retained.
                if (methods.Count > 0 && current.Depth > relevantDepth)
                {
                    relevantMethod = methods.FirstOrDefault(method => !IsPropagationFrame(method)) ?? methods[0];
                    relevantDepth = current.Depth;
                }
                if (current.Error is AggregateException aggregate)
                {
                    foreach (Exception inner in aggregate.InnerExceptions.Take(MaximumExceptions))
                        pending.Enqueue((inner, current.Depth + 1));
                }
                else if (current.Error.InnerException is { } inner)
                    pending.Enqueue((inner, current.Depth + 1));
            }
            if (pending.Count > 0) report.Append("exception-limit-reached\n");
        }
        catch (Exception)
        {
            // Some runtime reflection/stack APIs can themselves be unsupported.
            // The original type and fixed stage above remain useful evidence.
            report.Append("method-diagnostics-unavailable\n");
        }

        bool written = false;
        try
        {
            if (!string.IsNullOrWhiteSpace(documents))
            {
                File.WriteAllText(Path.Combine(documents, LogFileName), report.ToString(), new UTF8Encoding(false));
                written = true;
            }
        }
        catch (Exception) { } // Preserve the original exception, not the log I/O error.

        string details = $"Stage: {identifier}\nException: {type}\n" +
            (relevantMethod is null ? "Method: unavailable" : "Method: " + relevantMethod) + "\n" +
            (networkCodes.Count == 0 ? "" : "Network: " +
                string.Join("; ", networkCodes.Select(code => code.Key + "=" + code.Value)) + "\n") +
            (error is SteamContentServerException primaryDirectory ? string.Format(CultureInfo.InvariantCulture,
                "Content directory: {0}; {1}; result={2}; received={3}, eligible={4}\n",
                EnumCode(primaryDirectory.Route), EnumCode(primaryDirectory.Failure), EnumCode(primaryDirectory.Result), primaryDirectory.Received, primaryDirectory.Eligible) : "") +
            (written ? "Details saved to " + LogFileName + "." : "Could not save the diagnostic log.");
        return new SetupDiagnosticResult(details, written);
    }

    private static IEnumerable<KeyValuePair<string, string>> SafeNetworkCodes(Exception error)
    {
        if (error is HttpRequestException http)
        {
            yield return new("HttpRequestError", EnumCode(http.HttpRequestError));
            if (http.StatusCode is { } status) yield return new("HttpStatusCode", EnumCode(status));
        }
        if (error is SocketException socket)
            yield return new("SocketErrorCode", EnumCode(socket.SocketErrorCode));
        if (error is WebSocketException webSocket)
            yield return new("WebSocketErrorCode", EnumCode(webSocket.WebSocketErrorCode));
    }

    private static string EnumCode<T>(T value) where T : struct, Enum
    {
        // Only known enum metadata and an invariant numeric code; no exception
        // text, URLs, response headers, hostnames or request bodies are read.
        string? name = Enum.GetName(value);
        long number = Convert.ToInt64(value, CultureInfo.InvariantCulture);
        return name is null
            ? string.Format(CultureInfo.InvariantCulture, "{0}", number)
            : string.Format(CultureInfo.InvariantCulture, "{0}({1})", MetadataName(name), number);
    }

    private static List<string> SafeMethods(Exception error)
    {
        var methods = new List<string>();
        try
        {
            var frames = new StackTrace(error, fNeedFileInfo: false).GetFrames();
            if (frames is null) return methods;
            foreach (StackFrame frame in frames.Take(MaximumFrames))
            {
                MethodBase? method = frame.GetMethod();
                if (method is null) continue;
                Type? owner = method.DeclaringType;
                if (owner?.IsGenericType == true) owner = owner.GetGenericTypeDefinition();
                // Only metadata names: no argument values, parameter lists,
                // file names, line numbers, messages, URLs or credentials.
                methods.Add(MetadataName((owner?.FullName ?? "<global>") + "." + method.Name));
            }
        }
        catch (Exception) { } // Keep any earlier frames and the original error.
        return methods;
    }

    private static bool IsPropagationFrame(string method) =>
        method.StartsWith("System.Runtime.ExceptionServices.ExceptionDispatchInfo.", StringComparison.Ordinal) ||
        method.StartsWith("System.Runtime.CompilerServices.TaskAwaiter", StringComparison.Ordinal) ||
        method.StartsWith("System.Runtime.CompilerServices.ConfiguredTaskAwaitable", StringComparison.Ordinal);

    private static string MetadataName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return "unknown";
        var result = new StringBuilder(Math.Min(name.Length, MaximumNameLength));
        foreach (char value in name)
        {
            if (result.Length == MaximumNameLength) break;
            result.Append(char.IsAsciiLetterOrDigit(value) || value is '.' or '_' or '+' or '`' or '<' or '>' or '[' or ']' or '|'
                ? value : '?');
        }
        return result.ToString();
    }
}
