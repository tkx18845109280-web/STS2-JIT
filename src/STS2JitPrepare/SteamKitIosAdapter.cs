using Mono.Cecil;
using Mono.Cecil.Cil;

/// <summary>
/// SteamKit's job IDs need a stable time seed, not OS process inspection.
/// Process.StartTime throws unconditionally in the pinned .NET iOS runtime.
/// Keep the original protocol code and replace only that unsupported read.
/// </summary>
public static class SteamKitIosAdapter
{
    public const string OriginalSha256 = "70bfc2635b0082c63605d7980aad758992a75cc3f14d6b4a0375e339acd9a4a1";
    public const string ClockTypeName = "SteamKit2.Internal.IosJobClock";

    public static void Apply(AssemblyDefinition assembly)
    {
        if (assembly.Name.Name != "SteamKit2" || assembly.Name.Version != new Version(3, 4, 0, 0))
            throw new NotSupportedException("The iOS Steam adapter targets SteamKit2 3.4.0.0.");
        var module = assembly.MainModule;
        if (module.GetType(ClockTypeName) != null)
            throw new NotSupportedException("SteamKit2 has already been adapted for iOS.");
        var client = module.GetType("SteamKit2.SteamClient")
            ?? throw new NotSupportedException("SteamKit2 has no expected SteamClient type.");
        var constructor = client.Methods.Single(m => m.IsConstructor && !m.IsStatic &&
            m.Parameters.Count == 2 && m.Parameters[0].ParameterType.FullName == "SteamKit2.SteamConfiguration" &&
            m.Parameters[1].ParameterType.FullName == "System.String");
        var call = constructor.Body.Instructions.Single(i => i.Operand is MethodReference method &&
            method.DeclaringType.FullName == "System.Diagnostics.Process" && method.Name == "get_StartTime");
        var original = (MethodReference)call.Operand;
        if (call.OpCode != OpCodes.Callvirt || !original.HasThis || original.Parameters.Count != 0 ||
            original.ReturnType.FullName != "System.DateTime" ||
            call.Next?.OpCode != OpCodes.Stfld || call.Next.Operand is not FieldReference field ||
            field.Name != "processStartTime" || field.DeclaringType.FullName != client.FullName ||
            field.FieldType.FullName != "System.DateTime")
            throw new NotSupportedException("SteamKit2 process-time initialization differs from the reviewed IL.");

        // Use the input assembly's System.Runtime / System.Diagnostics.Process
        // scopes. Importing typeof(DateTime) from this build tool would introduce
        // a host CoreLib reference into SteamKit's net8 dependency closure.
        var dateTime = original.ReturnType;
        var clock = new TypeDefinition("SteamKit2.Internal", "IosJobClock",
            TypeAttributes.NotPublic | TypeAttributes.Abstract | TypeAttributes.Sealed,
            module.TypeSystem.Object);
        var seed = new FieldDefinition("StartTime", FieldAttributes.Private | FieldAttributes.Static |
            FieldAttributes.InitOnly, dateTime);
        clock.Fields.Add(seed);

        // No BeforeFieldInit: capture once on the first SteamClient creation,
        // shared across QR and depot clients. Now retains the original local
        // DateTime convention used by GlobalID.StartTime. Job sequence handling
        // and timeouts are untouched.
        var initialize = new MethodDefinition(".cctor", MethodAttributes.Private | MethodAttributes.Static |
            MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
            module.TypeSystem.Void);
        var now = new MethodReference("get_Now", dateTime, dateTime) { HasThis = false };
        var il = initialize.Body.GetILProcessor();
        il.Emit(OpCodes.Call, now);
        il.Emit(OpCodes.Stsfld, seed);
        il.Emit(OpCodes.Ret);
        clock.Methods.Add(initialize);

        var read = new MethodDefinition("Read", MethodAttributes.Assembly | MethodAttributes.Static |
            MethodAttributes.HideBySig, dateTime);
        // Consume the same receiver already on the stack; retain the original
        // GetCurrentProcess, using/finally and Dispose exactly as emitted.
        read.Parameters.Add(new ParameterDefinition("process", ParameterAttributes.None, original.DeclaringType));
        il = read.Body.GetILProcessor();
        il.Emit(OpCodes.Ldsfld, seed);
        il.Emit(OpCodes.Ret);
        clock.Methods.Add(read);
        module.Types.Add(clock);
        call.OpCode = OpCodes.Call;
        call.Operand = read;
    }
}
