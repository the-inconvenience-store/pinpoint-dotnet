using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Pinpoint.Weaver;

/// <summary>
/// StackExchange.Redis raises no diagnostic events, so its commands are recorded where woven code calls
/// them. Each such call goes to a method added to the assembly instead, which takes the same values off
/// the stack, makes the call and reports it:
/// <code>
/// static RedisValue StringGet(IDatabase target, RedisKey key, CommandFlags flags)
/// {
///     var call = Tracer.Calling(target, "StringGet", [key, flags]);
///     RedisValue result;
///     try { result = target.StringGet(key, flags); }
///     filter (Tracer.CallThrew(exception, call) != 0) { }   // always declines
///     Tracer.Called(result, call);
///     return result;
/// }
/// </code>
/// </summary>
sealed class RedisCalls(ModuleDefinition module, RuntimeApi api)
{
    static readonly HashSet<string> Connections = new(StringComparer.Ordinal) { "IDatabase", "IDatabaseAsync", "IServer", "ISubscriber", "ITransaction", "IRedis", "IRedisAsync" };
    static readonly HashSet<string> Scripts = new(StringComparer.Ordinal) { "LuaScript", "LoadedLuaScript" };
    static readonly HashSet<string> NotCommands = new(StringComparer.Ordinal) { "IsConnected", "CreateBatch", "CreateTransaction", "AddCondition", "SubscribedEndpoint", "SimulateConnectionFailure", "Wait", "WaitAll", "TryWait" };

    readonly Boxing boxing = new(api);
    readonly Dictionary<string, MethodDefinition> helpers = new(StringComparer.Ordinal);
    TypeDefinition? holder;

    public void Redirect(MethodDefinition method)
    {
        foreach (var at in method.Body.Instructions)
        {
            if (at.OpCode.Code is not (Code.Call or Code.Callvirt) || at.Operand is not MethodReference called || !IsCommand(called)) continue;
            // A prefix belongs to the instruction it was written for.
            if (at.Previous?.OpCode.OpCodeType == OpCodeType.Prefix) continue;
            // Changed in place, since other code may branch to it.
            at.Operand = Helper(called, at.OpCode);
            at.OpCode = OpCodes.Call;
        }
    }

    static bool IsCommand(MethodReference called)
    {
        var type = called.DeclaringType;
        if (!called.HasThis || called is GenericInstanceMethod || type.Namespace is not "StackExchange.Redis") return false;
        if (Scripts.Contains(type.Name)) return called.Name.StartsWith("Evaluate", StringComparison.Ordinal) || called.Name.StartsWith("Load", StringComparison.Ordinal);
        return Connections.Contains(type.Name) && !NotCommands.Contains(called.Name) && !called.Name.Contains('_', StringComparison.Ordinal)
            // A scan sends its commands while it is enumerated, not where it is called.
            && called.ReturnType.Name is not ("IEnumerable`1" or "IAsyncEnumerable`1");
    }

    MethodDefinition Helper(MethodReference called, OpCode call)
    {
        if (helpers.TryGetValue(called.FullName, out var helper)) return helper;
        helper = new MethodDefinition(called.Name, MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig, called.ReturnType);
        helper.Parameters.Add(new ParameterDefinition("target", ParameterAttributes.None, called.DeclaringType));
        foreach (var parameter in called.Parameters) helper.Parameters.Add(new ParameterDefinition(parameter.ParameterType));
        HideFromStackTraces(helper);
        Write(helper, called, call);
        Holder().Methods.Add(helper);
        return helpers[called.FullName] = helper;
    }

    void Write(MethodDefinition helper, MethodReference called, OpCode call)
    {
        var body = helper.Body;
        body.InitLocals = true;
        var record = new VariableDefinition(module.TypeSystem.Object);
        body.Variables.Add(record);
        var result = called.ReturnType.MetadataType == MetadataType.Void ? null : new VariableDefinition(called.ReturnType);
        if (result is not null) body.Variables.Add(result);
        var target = helper.Parameters[0];
        var il = body.GetILProcessor();

        LoadDescription(il, helper);
        il.Emit(OpCodes.Call, api.Calling);
        il.Emit(OpCodes.Stloc, record);

        var start = Instruction.Create(OpCodes.Ldarg, target);
        var filter = Instruction.Create(OpCodes.Ldloc, record);
        var handler = Instruction.Create(OpCodes.Pop);
        List<Instruction> after = result is null ? boxing.Describe("undefined") : boxing.Load(Instruction.Create(OpCodes.Ldloc, result), called.ReturnType);
        il.Append(start);
        foreach (var parameter in helper.Parameters.Skip(1)) il.Emit(OpCodes.Ldarg, parameter);
        il.Emit(call, called);
        if (result is not null) il.Emit(OpCodes.Stloc, result);
        il.Emit(OpCodes.Leave, after[0]);
        il.Append(filter);
        il.Emit(OpCodes.Call, api.CallThrew);
        il.Emit(OpCodes.Endfilter);
        il.Append(handler);
        il.Emit(OpCodes.Rethrow);
        foreach (var load in after) il.Append(load);
        il.Emit(OpCodes.Ldloc, record);
        il.Emit(OpCodes.Call, api.Called);
        if (result is not null) il.Emit(OpCodes.Ldloc, result);
        il.Emit(OpCodes.Ret);
        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Filter) { TryStart = start, TryEnd = filter, FilterStart = filter, HandlerStart = handler, HandlerEnd = after[0] });
    }

    /// <summary>The target, the method's name and an array of the arguments.</summary>
    void LoadDescription(ILProcessor il, MethodDefinition helper)
    {
        il.Emit(OpCodes.Ldarg, helper.Parameters[0]);
        il.Emit(OpCodes.Ldstr, helper.Name);
        il.Emit(OpCodes.Ldc_I4, helper.Parameters.Count - 1);
        il.Emit(OpCodes.Newarr, module.TypeSystem.Object);
        foreach (var parameter in helper.Parameters.Skip(1))
        {
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4, parameter.Index - 1);
            foreach (var load in boxing.Load(Instruction.Create(OpCodes.Ldarg, parameter), parameter.ParameterType)) il.Append(load);
            il.Emit(OpCodes.Stelem_Ref);
        }
    }

    TypeDefinition Holder()
    {
        if (holder is not null) return holder;
        holder = new TypeDefinition("", "<Pinpoint>Calls", TypeAttributes.NotPublic | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit, module.TypeSystem.Object);
        module.Types.Add(holder);
        return holder;
    }

    /// <summary>The app's stack traces should read as they did. Not every target framework has the attribute.</summary>
    void HideFromStackTraces(MethodDefinition helper)
    {
        var type = new TypeReference("System.Diagnostics", "StackTraceHiddenAttribute", module, module.TypeSystem.CoreLibrary);
        if (ReferenceResolver.Find(type) is not null) helper.CustomAttributes.Add(new CustomAttribute(new MethodReference(".ctor", module.TypeSystem.Void, type) { HasThis = true }));
    }
}
