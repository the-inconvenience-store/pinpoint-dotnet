using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

namespace Pinpoint.Weaver;

/// <summary>Weaves one method.</summary>
sealed class MethodWeaver(RuntimeApi api, FieldReference firstSite, Instruction site, int flags)
{
    // Tracer.FlagScope and Tracer.FlagTest.
    public const int FlagScope = 1, FlagTest = 2;
    const string CallField = "<>pinpoint";

    /// <summary>
    /// <code>
    /// Enter(site, args, flags, out frame);
    /// try {
    ///     try { …; Return(value, ref frame); }
    ///     filter (Threw(exception, ref frame) != 0) { }   // always declines
    /// } finally { Exit(ref frame); }
    /// </code>
    /// A filter rather than a catch: it sees the exception where it was thrown and changes nothing about
    /// how it travels, so stack traces, debuggers and the app's own filters work as before.
    /// </summary>
    public void WeaveSync(MethodDefinition method)
    {
        var body = method.Body;
        body.SimplifyMacros();
        var il = body.GetILProcessor();
        var frame = Local(body, api.Frame);
        var returns = method.ReturnType.MetadataType == MetadataType.Void ? null : Local(body, method.ReturnType);
        var first = body.Instructions[0];
        InsertBefore(il, first, [.. EnterArguments(method), Instruction.Create(OpCodes.Ldloca, frame), Instruction.Create(OpCodes.Call, api.Enter)]);

        // A tail call would leave the try block; the jit takes the prefix as a hint only.
        foreach (var tail in body.Instructions.Where(i => i.OpCode.Code == Code.Tail).ToList()) Become(tail, OpCodes.Nop);

        var end = returns is null ? Instruction.Create(OpCodes.Ret) : Instruction.Create(OpCodes.Ldloc, returns);
        List<Instruction> done = returns is null
            ? [Instruction.Create(OpCodes.Leave, end)]
            : [.. LoadBoxed(Instruction.Create(OpCodes.Ldloc, returns), method.ReturnType), Instruction.Create(OpCodes.Ldloca, frame), Instruction.Create(OpCodes.Call, api.Return), Instruction.Create(OpCodes.Leave, end)];
        foreach (var ret in body.Instructions.Where(i => i.OpCode.Code == Code.Ret).ToList())
        {
            if (returns is null) Become(ret, OpCodes.Br, done[0]);
            else
            {
                // Changed in place, since other code may branch to it.
                Become(ret, OpCodes.Stloc, returns);
                il.InsertAfter(ret, Instruction.Create(OpCodes.Br, done[0]));
            }
        }

        var filter = Instruction.Create(OpCodes.Ldloca, frame);
        var handler = Instruction.Create(OpCodes.Pop);
        var leaving = Instruction.Create(OpCodes.Ldloca, frame);
        foreach (var open in body.ExceptionHandlers.Where(h => h.HandlerEnd is null)) open.HandlerEnd = done[0];
        Append(il, [
            .. done,
            filter, Instruction.Create(OpCodes.Call, api.Threw), Instruction.Create(OpCodes.Endfilter),
            handler, Instruction.Create(OpCodes.Rethrow),
            leaving, Instruction.Create(OpCodes.Call, api.Exit), Instruction.Create(OpCodes.Endfinally),
            end,
        ]);
        if (returns is not null) il.Append(Instruction.Create(OpCodes.Ret));
        // Inner blocks come first.
        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Filter) { TryStart = first, TryEnd = filter, FilterStart = filter, HandlerStart = handler, HandlerEnd = leaving });
        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally) { TryStart = first, TryEnd = leaving, HandlerStart = leaving, HandlerEnd = end });
        body.OptimizeMacros();
    }

    /// <summary>
    /// The call is opened where the method is called and kept in a field added to its state machine.
    /// MoveNext makes it current for as long as it runs on a thread, and reports the value or exception
    /// it completes its builder with. The task the app gets is not touched, so it makes no difference
    /// what kind it is or whether anyone awaits it.
    /// </summary>
    public void WeaveAsync(AsyncMethod method)
    {
        var field = new FieldDefinition(CallField, FieldAttributes.Public, api.EnterAsync.ReturnType);
        method.Body.DeclaringType.Fields.Add(field);
        WeaveStart(method, field);
        WeaveBody(method, field);
    }

    void WeaveStart(AsyncMethod method, FieldDefinition field)
    {
        var body = method.Called.Body;
        body.SimplifyMacros();
        var il = body.GetILProcessor();
        var call = Local(body, field.FieldType);
        InsertBefore(il, body.Instructions[0], [.. EnterArguments(method.Called), Instruction.Create(OpCodes.Call, api.EnterAsync), Instruction.Create(OpCodes.Stloc, call)]);
        // On the stack: the builder and a reference to the state machine, which is a class in debug builds.
        List<Instruction> store = [Instruction.Create(OpCodes.Dup)];
        if (!method.Body.DeclaringType.IsValueType) store.Add(Instruction.Create(OpCodes.Ldind_Ref));
        store.Add(Instruction.Create(OpCodes.Ldloc, call));
        store.Add(Instruction.Create(OpCodes.Stfld, new FieldReference(field.Name, field.FieldType, method.Machine)));
        InsertBefore(il, method.Start, store);
        body.OptimizeMacros();
    }

    void WeaveBody(AsyncMethod method, FieldDefinition field)
    {
        var body = method.Body.Body;
        body.SimplifyMacros();
        var il = body.GetILProcessor();
        var frame = Local(body, api.Frame);
        var type = method.Body.DeclaringType;
        TypeReference self = type;
        if (type.HasGenericParameters)
        {
            var instance = new GenericInstanceType(type);
            foreach (var parameter in type.GenericParameters) instance.GenericArguments.Add(parameter);
            self = instance;
        }
        var own = new FieldReference(field.Name, field.FieldType, self);
        List<Instruction> LoadCall() => [il.Create(OpCodes.Ldarg, body.ThisParameter), Instruction.Create(OpCodes.Ldfld, own)];

        foreach (var at in body.Instructions.Where(i => i.Operand is MethodReference { Name: "SetResult" or "SetException" } m && Same(m.DeclaringType, method.Builder.FieldType)).ToList())
        {
            var called = (MethodReference)at.Operand;
            if (called.Parameters.Count == 0) InsertBefore(il, at, [.. LoadCall(), Instruction.Create(OpCodes.Call, api.AsyncDone)]);
            else if (string.Equals(called.Name, "SetException", StringComparison.Ordinal)) InsertBefore(il, at, [Instruction.Create(OpCodes.Dup), .. LoadCall(), Instruction.Create(OpCodes.Call, api.AsyncThrew)]);
            else InsertBefore(il, at, [.. LoadBoxed(Instruction.Create(OpCodes.Dup), ArgumentType(called)), .. LoadCall(), Instruction.Create(OpCodes.Call, api.AsyncReturn)]);
        }
        foreach (var ret in body.Instructions.Where(i => i.OpCode.Code == Code.Ret).ToList())
        {
            Become(ret, OpCodes.Ldloca, frame);
            var suspend = Instruction.Create(OpCodes.Call, api.Suspend);
            il.InsertAfter(ret, suspend);
            il.InsertAfter(suspend, Instruction.Create(OpCodes.Ret));
        }
        InsertBefore(il, body.Instructions[0], [.. LoadCall(), Instruction.Create(OpCodes.Ldloca, frame), Instruction.Create(OpCodes.Call, api.Resume)]);
        body.OptimizeMacros();
    }

    static bool Same(TypeReference a, TypeReference b) => string.Equals(a.FullName, b.FullName, StringComparison.Ordinal);

    /// <summary>The type of a method's only parameter, with the builder's type argument in place of its <c>T</c>.</summary>
    static TypeReference ArgumentType(MethodReference method) =>
        method.Parameters[0].ParameterType is GenericParameter { Type: GenericParameterType.Type } parameter && method.DeclaringType is GenericInstanceType instance
            ? instance.GenericArguments[parameter.Position]
            : method.Parameters[0].ParameterType;

    /// <summary>The site, an array of the arguments, and the flags.</summary>
    List<Instruction> EnterArguments(MethodDefinition method)
    {
        List<Instruction> load =
        [
            Instruction.Create(OpCodes.Ldsfld, firstSite), site, Instruction.Create(OpCodes.Add),
            Instruction.Create(OpCodes.Ldc_I4, method.Parameters.Count), Instruction.Create(OpCodes.Newarr, api.EnterAsync.ReturnType),
        ];
        foreach (var parameter in method.Parameters)
        {
            load.Add(Instruction.Create(OpCodes.Dup));
            load.Add(Instruction.Create(OpCodes.Ldc_I4, parameter.Index));
            // An out parameter has no value yet, whatever its storage happens to hold.
            if (parameter.IsOut && !parameter.IsIn && Plain(parameter.ParameterType).IsByReference) load.AddRange(Describe("<out>"));
            else load.AddRange(LoadBoxed(Instruction.Create(OpCodes.Ldarg, parameter), parameter.ParameterType));
            load.Add(Instruction.Create(OpCodes.Stelem_Ref));
        }
        load.Add(Instruction.Create(OpCodes.Ldc_I4, flags));
        return load;
    }

    List<Instruction> Describe(string text) => [Instruction.Create(OpCodes.Ldstr, text), Instruction.Create(OpCodes.Call, api.Unboxable)];

    /// <summary>Loads a value as an object, or a description of it when it cannot be one.</summary>
    List<Instruction> LoadBoxed(Instruction load, TypeReference type)
    {
        var plain = Plain(type);
        if (plain is ByReferenceType reference)
        {
            var target = Plain(reference.ElementType);
            return CanBox(target) ? [load, Instruction.Create(OpCodes.Ldobj, target), .. Box(target)] : Describe(Text(target));
        }
        return CanBox(plain) ? [load, .. Box(plain)] : Describe(Text(plain));
    }

    static IEnumerable<Instruction> Box(TypeReference type) => type.IsValueType || type.IsGenericParameter ? [Instruction.Create(OpCodes.Box, type)] : [];

    /// <summary>A type without its modifiers (<c>modreq</c> on an <c>in</c> parameter, for one).</summary>
    static TypeReference Plain(TypeReference type)
    {
        while (type is IModifierType modified) type = modified.ElementType;
        return type;
    }

    static bool CanBox(TypeReference type)
    {
        const GenericParameterAttributes allowsRefStruct = (GenericParameterAttributes)0x20;
        if (type.IsPointer || type.IsFunctionPointer || type.MetadataType == MetadataType.TypedByReference) return false;
        if (type is GenericParameter parameter) return !parameter.Attributes.HasFlag(allowsRefStruct);
        if (!type.IsValueType || type.IsPrimitive) return true;
        // Not found is taken as cannot: boxing a ref struct makes the whole method invalid.
        return ReferenceResolver.Find(type) is { } found && !found.CustomAttributes.Any(a => string.Equals(a.AttributeType.FullName, "System.Runtime.CompilerServices.IsByRefLikeAttribute", StringComparison.Ordinal));
    }

    static string Text(TypeReference type) => type.IsPointer ? "Pointer{…}" : $"{type.Name.Split('`')[0]}{{…}}";

    static VariableDefinition Local(MethodBody body, TypeReference type)
    {
        var local = new VariableDefinition(type);
        body.Variables.Add(local);
        // The frame is an out argument, but a new local that holds references should start out empty.
        body.InitLocals = true;
        return local;
    }

    static void Become(Instruction at, OpCode code, object? operand = null)
    {
        at.OpCode = code;
        at.Operand = operand;
    }

    static void InsertBefore(ILProcessor il, Instruction at, List<Instruction> added)
    {
        foreach (var instruction in added) il.InsertBefore(at, instruction);
    }

    static void Append(ILProcessor il, List<Instruction> added)
    {
        foreach (var instruction in added) il.Append(instruction);
    }
}
