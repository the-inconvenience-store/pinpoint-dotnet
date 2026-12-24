using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Pinpoint.Weaver;

/// <summary>
/// Some libraries raise no diagnostic events, so what they send is recorded where they are called. Each
/// such call goes to a method added to the assembly instead, which takes the same values off the stack,
/// makes the call and reports it:
/// <code>
/// static RedisValue StringGet(IDatabase target, RedisKey key, CommandFlags flags)
/// {
///     var call = Tracer.On ? Tracer.Calling(target, "StringGet", [key, flags]) : null;
///     RedisValue result;
///     try { result = target.StringGet(key, flags); }
///     filter (Tracer.CallThrew(exception, call) != 0) { }   // always declines
///     Tracer.Called(result, call);
///     return result;
/// }
/// </code>
/// </summary>
sealed class OutgoingCalls(ModuleDefinition module, RuntimeApi api, IReadOnlySet<string> references)
{
    const string Redis = "StackExchange.Redis", Kafka = "Confluent.Kafka";

    static readonly HashSet<string> Connections = new(StringComparer.Ordinal) { "IDatabase", "IDatabaseAsync", "IServer", "ISubscriber", "ITransaction", "IRedis", "IRedisAsync" };
    static readonly HashSet<string> Scripts = new(StringComparer.Ordinal) { "LuaScript", "LoadedLuaScript" };
    static readonly HashSet<string> NotCommands = new(StringComparer.Ordinal) { "IsConnected", "CreateBatch", "CreateTransaction", "AddCondition", "SubscribedEndpoint", "SimulateConnectionFailure", "Wait", "WaitAll", "TryWait" };
    /// <summary>Database providers that raise no events. The runtime has the same list, since a command's type may only be known there.</summary>
    static readonly HashSet<string> Providers = new(StringComparer.Ordinal) { "Microsoft.Data.Sqlite", "System.Data.SQLite", "DuckDB.NET.Data", "FirebirdSql.Data.FirebirdClient", "System.Data.Odbc", "System.Data.OleDb" };

    /// <summary>Database providers that report their commands themselves.</summary>
    static readonly HashSet<string> Speaking = new(StringComparer.Ordinal) { "Microsoft.Data.SqlClient", "System.Data.SqlClient", "Npgsql", "MySqlConnector", "MySql.Data", "ClickHouse.Driver", "Oracle.ManagedDataAccess" };

    readonly Boxing boxing = new(api);
    readonly Dictionary<string, MethodDefinition> helpers = new(StringComparer.Ordinal);
    readonly bool commands = references.Overlaps(Providers);
    TypeDefinition? holder;

    /// <summary>Whether an app that references these assemblies uses any library whose calls are redirected.</summary>
    public static bool Concern(IReadOnlySet<string> references) => references.Contains(Redis) || references.Contains(Kafka) || references.Overlaps(Providers);

    /// <summary>Whether an assembly is one of those libraries, which must go on calling itself.</summary>
    public static bool IsTarget(string assembly) => assembly is Redis or Kafka || Providers.Contains(assembly) || Speaking.Contains(assembly);

    /// <summary>Whether a module refers to any method whose calls are redirected.</summary>
    public bool Any() => module.GetMemberReferences().OfType<MethodReference>().Any(IsSending);

    public void Redirect(MethodDefinition method)
    {
        foreach (var at in method.Body.Instructions)
        {
            if (at.OpCode.Code is not (Code.Call or Code.Callvirt) || at.Operand is not MethodReference called || !IsSending(called)) continue;
            // A prefix belongs to the instruction it was written for.
            if (at.Previous?.OpCode.OpCodeType == OpCodeType.Prefix) continue;
            // Changed in place, since other code may branch to it.
            at.Operand = Helper(called, at.OpCode);
            at.OpCode = OpCodes.Call;
        }
    }

    bool IsSending(MethodReference called)
    {
        // A type with parameters of the method it is used in cannot be named outside it.
        if (!called.HasThis || called is GenericInstanceMethod || called.DeclaringType.ContainsGenericParameter) return false;
        return called.DeclaringType.Namespace switch
        {
            Redis => IsRedisCommand(called),
            Kafka => called.DeclaringType.Name is "IProducer`2" && called.Name is "Produce" or "ProduceAsync",
            _ => commands && called.Name.StartsWith("Execute", StringComparison.Ordinal) && IsDatabaseCommand(called.DeclaringType),
        };
    }

    static bool IsRedisCommand(MethodReference called)
    {
        var type = called.DeclaringType.Name;
        if (Scripts.Contains(type)) return called.Name.StartsWith("Evaluate", StringComparison.Ordinal) || called.Name.StartsWith("Load", StringComparison.Ordinal);
        return Connections.Contains(type) && !NotCommands.Contains(called.Name) && !called.Name.Contains('_', StringComparison.Ordinal);
    }

    static bool IsDatabaseCommand(TypeReference type) => type.FullName is "System.Data.Common.DbCommand" or "System.Data.IDbCommand" || type.Name.EndsWith("Command", StringComparison.Ordinal) && Providers.Contains(type.Scope.Name);

    /// <summary>The type a member of <c>IProducer&lt;string, Order&gt;</c> has where its definition says <c>TKey</c>.</summary>
    static TypeReference Closed(TypeReference type, MethodReference called)
    {
        if (called.DeclaringType is not GenericInstanceType owner || !type.ContainsGenericParameter) return type;
        if (type is GenericParameter parameter) return owner.GenericArguments[parameter.Position];
        if (type is not GenericInstanceType generic) return type;
        var closed = new GenericInstanceType(generic.ElementType);
        foreach (var argument in generic.GenericArguments) closed.GenericArguments.Add(Closed(argument, called));
        return closed;
    }

    MethodDefinition Helper(MethodReference called, OpCode call)
    {
        if (helpers.TryGetValue(called.FullName, out var helper)) return helper;
        helper = new MethodDefinition(called.Name, MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig, Closed(called.ReturnType, called));
        helper.Parameters.Add(new ParameterDefinition("target", ParameterAttributes.None, called.DeclaringType));
        foreach (var parameter in called.Parameters) helper.Parameters.Add(new ParameterDefinition(Closed(parameter.ParameterType, called)));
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
        var result = called.ReturnType.MetadataType == MetadataType.Void ? null : new VariableDefinition(helper.ReturnType);
        if (result is not null) body.Variables.Add(result);
        var target = helper.Parameters[0];
        var il = body.GetILProcessor();

        var start = Instruction.Create(OpCodes.Ldarg, target);
        il.Emit(OpCodes.Ldsfld, api.On);
        il.Emit(OpCodes.Brfalse, start);
        LoadDescription(il, helper);
        il.Emit(OpCodes.Call, api.Calling);
        il.Emit(OpCodes.Stloc, record);

        var filter = Instruction.Create(OpCodes.Ldloc, record);
        var handler = Instruction.Create(OpCodes.Pop);
        List<Instruction> after = result is null ? boxing.Describe("undefined") : boxing.Load(Instruction.Create(OpCodes.Ldloc, result), helper.ReturnType);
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
