using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using Mono.Cecil;
using Mono.Cecil.Cil;

// No Connect, authentication, or Steam service requests are made. NuGet restore
// supplies the official DLL and dependencies before this executable runs.
if (args.Length > 1)
    throw new ArgumentException("Usage: JitAdapterTests [adapted-SteamKit2.dll]");

string originalPath = Path.Combine(AppContext.BaseDirectory, "SteamKit2.dll");
string originalHash = Hash(originalPath);
Require(originalHash.Equals(SteamKitIosAdapter.OriginalSha256, StringComparison.OrdinalIgnoreCase),
    "The test must use the reviewed official SteamKit2 3.4.0 lib/net8.0 runtime asset.");

string temporary = Path.Combine(Path.GetTempPath(), "sts2-jit-adapter-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(temporary);
int cases = 0;
try
{
    string adaptedPath = Path.Combine(temporary, "SteamKit2.dll");
    using (var assembly = AssemblyDefinition.ReadAssembly(originalPath))
    {
        SteamKitIosAdapter.Apply(assembly);
        assembly.Write(adaptedPath);
    }

    Check("written adapter preserves identity, constructor cleanup and job protocol", () =>
        ValidateTransformation(originalPath, adaptedPath));
    Check("adapted clients share a stable local time seed and generate sequential jobs offline", () =>
        ExerciseClients(adaptedPath));
    Check("repeated adaptation is rejected", () =>
    {
        using var assembly = AssemblyDefinition.ReadAssembly(adaptedPath);
        ExpectRejected(() => SteamKitIosAdapter.Apply(assembly));
    });
    Check("an unexpected assembly version is rejected before adding the clock", () =>
    {
        using var assembly = AssemblyDefinition.ReadAssembly(originalPath);
        assembly.Name.Version = new Version(3, 4, 1, 0);
        ExpectRejected(() => SteamKitIosAdapter.Apply(assembly));
        Require(assembly.MainModule.GetType(SteamKitIosAdapter.ClockTypeName) == null,
            "Rejecting an unexpected version must not partly adapt it.");
    });
    Check("an unexpected getter call shape is rejected before adding the clock", () =>
    {
        using var assembly = AssemblyDefinition.ReadAssembly(originalPath);
        StartTimeCall(Constructor(assembly)).OpCode = OpCodes.Call;
        ExpectRejected(() => SteamKitIosAdapter.Apply(assembly));
        Require(assembly.MainModule.GetType(SteamKitIosAdapter.ClockTypeName) == null,
            "Rejecting changed IL must not partly adapt it.");
    });
    Check("a missing unsupported getter is rejected", () =>
    {
        using var assembly = AssemblyDefinition.ReadAssembly(originalPath);
        var call = StartTimeCall(Constructor(assembly));
        call.OpCode = OpCodes.Nop;
        call.Operand = null;
        ExpectRejected(() => SteamKitIosAdapter.Apply(assembly));
        Require(assembly.MainModule.GetType(SteamKitIosAdapter.ClockTypeName) == null,
            "Rejecting a missing getter must not partly adapt it.");
    });
    Check("the official input DLL remains unchanged", () =>
        Require(Hash(originalPath) == originalHash, "The original NuGet assembly was modified."));

    if (args.Length == 1)
    {
        string packaged = Path.GetFullPath(args[0]);
        Check("supplied packaged DLL preserves the reviewed transformation", () =>
            ValidateTransformation(originalPath, packaged));
        Check("supplied packaged DLL creates clients and jobs offline", () =>
            ExerciseClients(packaged));
        Console.WriteLine($"Verified supplied SteamKit2 SHA-256: {Hash(packaged)}");
    }

    Console.WriteLine($"SteamKit iOS adapter: {cases} offline regression checks passed.");
}
finally
{
    Directory.Delete(temporary, recursive: true);
}

void Check(string name, Action action)
{
    try { action(); }
    catch (Exception error) { throw new InvalidOperationException($"FAILED: {name}", error); }
    ++cases;
    Console.WriteLine($"PASS: {name}");
}

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

static void ExpectRejected(Action operation)
{
    try { operation(); }
    catch (NotSupportedException) { return; }
    // A missing or ambiguous reviewed method/call also fails closed in Cecil's
    // exact-match selection. It must never produce a partially patched DLL.
    catch (InvalidOperationException) { return; }
    throw new InvalidOperationException("An unsupported input was silently accepted.");
}

static MethodDefinition Constructor(AssemblyDefinition assembly) =>
    assembly.MainModule.GetType("SteamKit2.SteamClient").Methods.Single(method =>
        method.IsConstructor && !method.IsStatic && method.Parameters.Count == 2 &&
        method.Parameters[0].ParameterType.FullName == "SteamKit2.SteamConfiguration" &&
        method.Parameters[1].ParameterType.FullName == "System.String");

static Instruction StartTimeCall(MethodDefinition constructor) =>
    constructor.Body.Instructions.Single(instruction => instruction.Operand is MethodReference method &&
        method.DeclaringType.FullName == "System.Diagnostics.Process" && method.Name == "get_StartTime");

static IEnumerable<TypeDefinition> AllTypes(IEnumerable<TypeDefinition> types)
{
    foreach (var type in types)
    {
        yield return type;
        foreach (var nested in AllTypes(type.NestedTypes)) yield return nested;
    }
}

static string Operand(object? operand, MethodDefinition method) => operand switch
{
    null => "",
    Instruction target => "instruction:" + method.Body.Instructions.IndexOf(target),
    Instruction[] targets => "instructions:" + string.Join(",", targets.Select(target => method.Body.Instructions.IndexOf(target))),
    VariableDefinition variable => $"local:{variable.Index}:{variable.VariableType.FullName}",
    ParameterDefinition parameter => $"argument:{parameter.Index}:{parameter.ParameterType.FullName}",
    MethodReference called => called.FullName + "@" + called.DeclaringType.Scope,
    FieldReference field => field.FullName + "@" + field.DeclaringType.Scope,
    TypeReference type => type.FullName + "@" + type.Scope,
    IFormattable value => value.ToString(null, CultureInfo.InvariantCulture),
    _ => operand.ToString() ?? "",
};

static string[] Instructions(MethodDefinition method) => method.Body.Instructions.Select(instruction =>
    instruction.OpCode.Code + " " + Operand(instruction.Operand, method)).ToArray();

static string[] ExceptionRegions(MethodDefinition method)
{
    int Index(Instruction? instruction) => instruction == null ? -1 : method.Body.Instructions.IndexOf(instruction);
    return method.Body.ExceptionHandlers.Select(handler =>
        $"{handler.HandlerType}:{Index(handler.TryStart)}:{Index(handler.TryEnd)}:" +
        $"{Index(handler.HandlerStart)}:{Index(handler.HandlerEnd)}:{Index(handler.FilterStart)}:{handler.CatchType?.FullName}")
        .ToArray();
}

static void ValidateTransformation(string originalPath, string adaptedPath)
{
    using var original = AssemblyDefinition.ReadAssembly(originalPath);
    using var adapted = AssemblyDefinition.ReadAssembly(adaptedPath);
    Require(original.Name.FullName == "SteamKit2, Version=3.4.0.0, Culture=neutral, PublicKeyToken=ed3ce47ed5aad940",
        "The official input identity differs from the reviewed assembly.");
    Require(adapted.Name.FullName == original.Name.FullName, "Assembly binding identity changed.");
    Require(adapted.Name.PublicKey.SequenceEqual(original.Name.PublicKey), "The public key identity changed.");
    Require(adapted.MainModule.AssemblyReferences.Select(reference => reference.FullName).SequenceEqual(
        original.MainModule.AssemblyReferences.Select(reference => reference.FullName)),
        "The adapter changed dependencies or imported the host's CoreLib.");

    var before = Constructor(original);
    var after = Constructor(adapted);
    var originalInstructions = Instructions(before);
    var adaptedInstructions = Instructions(after);
    int replacementIndex = before.Body.Instructions.IndexOf(StartTimeCall(before));
    Require(originalInstructions.Length == adaptedInstructions.Length, "The constructor's instruction count changed.");
    for (int index = 0; index < originalInstructions.Length; ++index)
        if (index != replacementIndex)
            Require(originalInstructions[index] == adaptedInstructions[index],
                $"An unrelated constructor instruction changed at index {index}.");
    var replacement = after.Body.Instructions[replacementIndex];
    Require(replacement.OpCode == OpCodes.Call && replacement.Operand is MethodReference bridge &&
        !bridge.HasThis && bridge.Parameters.Count == 1 &&
        bridge.Parameters[0].ParameterType.FullName == "System.Diagnostics.Process" &&
        bridge.ReturnType.FullName == "System.DateTime" &&
        bridge.DeclaringType.FullName == SteamKitIosAdapter.ClockTypeName,
        "The replacement does not preserve the original call's stack contract.");
    Require(ExceptionRegions(before).SequenceEqual(ExceptionRegions(after)), "The original using/finally regions changed.");
    Require(before.Body.InitLocals == after.Body.InitLocals && before.Body.Variables.Select(variable => variable.VariableType.FullName)
        .SequenceEqual(after.Body.Variables.Select(variable => variable.VariableType.FullName)),
        "The constructor's local state changed.");
    Require(after.Body.Instructions.Count(instruction => instruction.Operand is MethodReference called &&
        called.DeclaringType.FullName == "System.Diagnostics.Process" && called.Name == "GetCurrentProcess") == 1,
        "The original process acquisition changed.");
    Require(after.Body.Instructions.Count(instruction => instruction.Operand is MethodReference called &&
        called.DeclaringType.FullName == "System.IDisposable" && called.Name == "Dispose") == 1,
        "The original process Dispose changed.");
    Require(!AllTypes(adapted.MainModule.Types).SelectMany(type => type.Methods).Where(method => method.HasBody)
        .SelectMany(method => method.Body.Instructions).Any(instruction => instruction.Operand is MethodReference called &&
            called.DeclaringType.FullName == "System.Diagnostics.Process" && called.Name == "get_StartTime"),
        "An unsupported Process.StartTime call remains in the runtime assembly.");

    // The compatibility fix must not alter job numbering or timestamp encoding.
    foreach (var (type, name) in new[] {
        ("SteamKit2.SteamClient", "GetNextJobID"), ("SteamKit2.GlobalID", "set_StartTime") })
    {
        var left = original.MainModule.GetType(type).Methods.Single(method => method.Name == name);
        var right = adapted.MainModule.GetType(type).Methods.Single(method => method.Name == name);
        Require(Instructions(left).SequenceEqual(Instructions(right)) && ExceptionRegions(left).SequenceEqual(ExceptionRegions(right)),
            $"Unrelated job protocol logic changed: {type}.{name}.");
    }
}

static void ExerciseClients(string path)
{
    var context = new SteamKitContext();
    try
    {
        var assembly = context.LoadFromAssemblyPath(Path.GetFullPath(path));
        Require(AssemblyLoadContext.GetLoadContext(assembly) == context, "The test loaded an unrelated default-context SteamKit.");
        var clientType = assembly.GetType("SteamKit2.SteamClient", throwOnError: true)!;
        var seedField = clientType.GetField("processStartTime", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var nextJob = clientType.GetMethod("GetNextJobID", Type.EmptyTypes)!;
        var connected = clientType.GetProperty("IsConnected")!;
        DateTime before = DateTime.Now;
        object first = Activator.CreateInstance(clientType)!;
        DateTime after = DateTime.Now;
        object? second = null;
        try
        {
            DateTime seed = (DateTime)seedField.GetValue(first)!;
            Require(seed.Kind == DateTimeKind.Local && seed >= before && seed <= after,
                "The job seed must capture local time on the first client creation.");
            Thread.Sleep(25);
            second = Activator.CreateInstance(clientType)!;
            Require((DateTime)seedField.GetValue(second)! == seed, "Each client captured a different job-time seed.");
            Require(!(bool)connected.GetValue(first)! && !(bool)connected.GetValue(second)!,
                "Client construction unexpectedly opened a Steam connection.");

            object Job(object client) => nextJob.Invoke(client, null)!;
            static uint Sequence(object job) => (uint)job.GetType().GetProperty("SequentialCount")!.GetValue(job)!;
            static ulong Value(object job) => (ulong)job.GetType().GetProperty("Value")!.GetValue(job)!;
            static DateTime Time(object job) => (DateTime)job.GetType().GetProperty("StartTime")!.GetValue(job)!;
            object firstJob = Job(first), secondJob = Job(first), otherClientJob = Job(second);
            Require(Sequence(firstJob) == 1 && Sequence(secondJob) == 2 && Sequence(otherClientJob) == 1,
                "Per-client job numbering no longer starts at one and increments.");
            Require(Time(firstJob) == Time(secondJob) && Time(firstJob) == Time(otherClientJob) &&
                Math.Abs((Time(firstJob) - seed).TotalSeconds) < 1,
                "Job timestamp encoding no longer uses the stable client seed.");
            Require(Value(firstJob) != Value(secondJob), "Successive jobs received the same ID.");

            var concurrent = new ConcurrentBag<object>();
            Parallel.For(0, 32, _ => concurrent.Add(Job(first)));
            Require(concurrent.Select(Sequence).Order().SequenceEqual(Enumerable.Range(3, 32).Select(value => (uint)value)) &&
                concurrent.Select(Value).Distinct().Count() == 32 && concurrent.All(job => Time(job) == Time(firstJob)),
                "Concurrent job IDs lost their original atomic sequence or stable timestamp.");
            Require((DateTime)seedField.GetValue(first)! == seed && (DateTime)seedField.GetValue(second)! == seed,
                "Generating jobs changed the client's captured time.");
        }
        finally
        {
            (first as IDisposable)?.Dispose();
            (second as IDisposable)?.Dispose();
        }
    }
    finally { context.Unload(); }
}

sealed class SteamKitContext : AssemblyLoadContext
{
    public SteamKitContext() : base("SteamKit iOS adapter regression", isCollectible: true) { }

    protected override Assembly? Load(AssemblyName name)
    {
        // The adapted root is explicitly loaded above. Resolve its NuGet
        // dependencies from the test output; shared framework types fall back
        // to the host runtime. Never silently substitute the original root.
        if (name.Name == "SteamKit2")
            throw new InvalidOperationException("The adapted SteamKit2 must be loaded explicitly.");
        string dependency = Path.Combine(AppContext.BaseDirectory, name.Name + ".dll");
        return File.Exists(dependency) ? LoadFromAssemblyPath(dependency) : null;
    }
}
