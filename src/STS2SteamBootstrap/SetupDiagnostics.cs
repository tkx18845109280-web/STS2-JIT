using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;

namespace STS2SteamBootstrap;

// Never use status text, server responses or account data as a stage identifier.
internal enum SetupStage
{
    Initialize, ReadLogin, CreateSteamClient, Connect, QrAuth, Poll,
    SaveLogin, Download, Prepare, Activate, Ready,
}

internal readonly record struct SetupDiagnosticResult(string UserDetails, bool LogWritten);

internal static class SetupDiagnostics
{
    internal const string LogFileName = "steam-setup-error.log";
    private const int MaximumExceptions = 8;
    private const int MaximumFrames = 16;
    private const int MaximumNameLength = 192;

    internal static string StageIdentifier(SetupStage stage) => stage switch
    {
        SetupStage.Initialize => "initialize",
        SetupStage.ReadLogin => "read-login",
        SetupStage.CreateSteamClient => "create-steam-client",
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
        var report = new StringBuilder("setup-diagnostics-v1\n");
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
            (written ? "Details saved to " + LogFileName + "." : "Could not save the diagnostic log.");
        return new SetupDiagnosticResult(details, written);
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
