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

    readonly Boxing boxing = new(api);

    /// <summary>
    /// <code>
    /// if (Tracer.On) Enter(site, args, flags, out frame);
    /// try {
    ///     try { …; if (Tracer.On) Return(value, ref frame); }
    ///     filter (Threw(exception, ref frame) != 0) { }   // always declines
    /// } finally { Exit(ref frame); }
    /// </code>
    /// A filter rather than a catch: it sees the exception where it was thrown and changes nothing about
    /// how it travels, so stack traces, debuggers and the app's own filters work as before.
    /// </summary>
    public void WeaveSync(MethodDefinition method)
    {
        method.Body.SimplifyMacros();
        var frame = Local(method.Body, api.Frame);
        var first = Start(method);
        var result = SecretNames.Returns(method) ? boxing.Describe(SecretNames.Masked) : null;
        Wrap(method, new Report(
            first,
            [Instruction.Create(OpCodes.Ldsfld, api.On), Instruction.Create(OpCodes.Brfalse, first), .. EnterArguments(method), Instruction.Create(OpCodes.Ldc_I4, flags), Instruction.Create(OpCodes.Ldloca, frame), Instruction.Create(OpCodes.Call, api.Enter)],
            returned => [.. result ?? boxing.Load(returned, method.ReturnType), Instruction.Create(OpCodes.Ldloca, frame), Instruction.Create(OpCodes.Call, api.Return)],
            [Instruction.Create(OpCodes.Ldloca, frame), Instruction.Create(OpCodes.Call, api.Threw)],
            [Instruction.Create(OpCodes.Ldloca, frame), Instruction.Create(OpCodes.Call, api.Exit)]));
    }

    /// <summary>
    /// Where the code of a method starts. For a constructor that is after it has called another: before
    /// that there is no object yet, and nothing may protect the call.
    /// </summary>
    static Instruction Start(MethodDefinition method)
    {
        var body = method.Body;
        if (!method.IsConstructor || method.IsStatic) return body.Instructions[0];
        var type = method.DeclaringType;
        var chained = body.Instructions.FirstOrDefault(i => i.OpCode.Code == Code.Call && i.Operand is MethodReference { Name: ".ctor" } called && (Same(called.DeclaringType.GetElementType(), type) || (type.BaseType is { } parent && Same(called.DeclaringType.GetElementType(), parent.GetElementType()))));
        return chained?.Next ?? body.Instructions[0];
    }

    /// <summary>What to run around a method's body, and the instruction the body starts at.</summary>
    sealed record Report(Instruction First, List<Instruction> Enter, Func<Instruction, List<Instruction>> Return, List<Instruction> Threw, List<Instruction> Exit);

    void Wrap(MethodDefinition method, Report report)
    {
        var body = method.Body;
        var il = body.GetILProcessor();
        var returns = method.ReturnType.MetadataType == MetadataType.Void ? null : Local(body, method.ReturnType);
        InsertBefore(il, report.First, report.Enter);

        // A tail call would leave the try block; the jit takes the prefix as a hint only.
        foreach (var tail in body.Instructions.Where(i => i.OpCode.Code == Code.Tail).ToList()) Become(tail, OpCodes.Nop);

        var end = returns is null ? Instruction.Create(OpCodes.Ret) : Instruction.Create(OpCodes.Ldloc, returns);
        var leave = Instruction.Create(OpCodes.Leave, end);
        List<Instruction> done = returns is null ? [leave] : [Instruction.Create(OpCodes.Ldsfld, api.On), Instruction.Create(OpCodes.Brfalse, leave), .. report.Return(Instruction.Create(OpCodes.Ldloc, returns)), leave];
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

        var filter = report.Threw[0];
        var handler = Instruction.Create(OpCodes.Pop);
        var leaving = report.Exit[0];
        foreach (var open in body.ExceptionHandlers.Where(h => h.HandlerEnd is null)) open.HandlerEnd = done[0];
        Append(il, [
            .. done,
            .. report.Threw, Instruction.Create(OpCodes.Endfilter),
            handler, Instruction.Create(OpCodes.Rethrow),
            .. report.Exit, Instruction.Create(OpCodes.Endfinally),
            end,
        ]);
        if (returns is not null) il.Append(Instruction.Create(OpCodes.Ret));
        // Inner blocks come first.
        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Filter) { TryStart = report.First, TryEnd = filter, FilterStart = filter, HandlerStart = handler, HandlerEnd = leaving });
        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally) { TryStart = report.First, TryEnd = leaving, HandlerStart = leaving, HandlerEnd = end });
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
        var field = AddField(method.Body.DeclaringType);
        WeaveStart(method, field);
        WeaveBody(method, field);
    }

    FieldDefinition AddField(TypeDefinition machine)
    {
        var field = new FieldDefinition(CallField, FieldAttributes.Public, api.EnterAsync.ReturnType);
        machine.Fields.Add(field);
        return field;
    }

    void WeaveStart(AsyncMethod method, FieldDefinition field)
    {
        var body = method.Called.Body;
        body.SimplifyMacros();
        var il = body.GetILProcessor();
        var call = Local(body, field.FieldType);
        var first = body.Instructions[0];
        InsertBefore(il, first, [Instruction.Create(OpCodes.Ldsfld, api.On), Instruction.Create(OpCodes.Brfalse, first), .. EnterArguments(method.Called), Instruction.Create(OpCodes.Ldc_I4, flags), Instruction.Create(OpCodes.Call, api.EnterAsync), Instruction.Create(OpCodes.Stloc, call)]);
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
        List<Instruction> LoadCall() => LoadOwn(body, field);

        var masked = SecretNames.Returns(method.Called);
        foreach (var at in body.Instructions.Where(i => i.Operand is MethodReference { Name: "SetResult" or "SetException" } m && Same(m.DeclaringType, method.Builder.FieldType)).ToList())
        {
            var called = (MethodReference)at.Operand;
            if (called.Parameters.Count == 0) InsertBefore(il, at, [.. LoadCall(), Instruction.Create(OpCodes.Call, api.AsyncDone)]);
            else if (string.Equals(called.Name, "SetException", StringComparison.Ordinal)) InsertBefore(il, at, [Instruction.Create(OpCodes.Dup), .. LoadCall(), Instruction.Create(OpCodes.Call, api.AsyncThrew)]);
            // Boxing the value costs something, so not when there is no call to report it to.
            else InsertBefore(il, at, [.. LoadCall(), Instruction.Create(OpCodes.Brfalse, at), .. masked ? boxing.Describe(SecretNames.Masked) : boxing.Load(Instruction.Create(OpCodes.Dup), ArgumentType(called)), .. LoadCall(), Instruction.Create(OpCodes.Call, api.AsyncReturn)]);
        }
        BeforeReturns(il, () => [Instruction.Create(OpCodes.Ldloca, frame), Instruction.Create(OpCodes.Call, api.Suspend)]);
        InsertBefore(il, body.Instructions[0], [.. LoadCall(), Instruction.Create(OpCodes.Ldloca, frame), Instruction.Create(OpCodes.Call, api.Resume)]);
        body.OptimizeMacros();
    }

    /// <summary>
    /// An iterator does nothing until it is asked for an item, by which time the method that was called has
    /// long returned. So the arguments are kept in its state machine, which reports the call from MoveNext.
    /// </summary>
    public void WeaveIterator(MethodDefinition method, TypeDefinition machine)
    {
        var field = AddField(machine);
        AfterCreated(method, machine, () => [.. EnterArguments(method), Instruction.Create(OpCodes.Call, api.Iterator)], field, whenOn: true);
        // A pass while another is under way is by a copy, which starts without a call of its own. One after that is by the same object.
        foreach (var again in machine.Methods.Where(m => m.HasBody && m.Name.EndsWith("Enumerator", StringComparison.Ordinal)).ToList())
        {
            AfterCreated(again, machine, () => [.. LoadOwn(again.Body, field), Instruction.Create(OpCodes.Call, api.Again)], field, whenOn: false);
            again.Body.SimplifyMacros();
            var own = LoadOwn(again.Body, field);
            InsertBefore(again.Body.GetILProcessor(), again.Body.Instructions[0], [Instruction.Create(OpCodes.Ldarg, again.Body.ThisParameter), .. own, Instruction.Create(OpCodes.Call, api.Afresh), Instruction.Create(OpCodes.Stfld, (FieldReference)own[^1].Operand)]);
            again.Body.OptimizeMacros();
        }

        var next = machine.Methods.First(m => string.Equals(m.Name, "MoveNext", StringComparison.Ordinal));
        next.Body.SimplifyMacros();
        var frame = Local(next.Body, api.Frame);
        List<Instruction> enter = [.. LoadOwn(next.Body, field), Instruction.Create(OpCodes.Ldloca, frame), Instruction.Create(OpCodes.Call, api.Step)];
        if (next.ReturnType.MetadataType == MetadataType.Boolean)
        {
            Wrap(next, new Report(
                next.Body.Instructions[0],
                enter,
                returned => [returned, .. LoadOwn(next.Body, field), Instruction.Create(OpCodes.Call, api.Stepped)],
                [.. LoadOwn(next.Body, field), Instruction.Create(OpCodes.Call, api.StepThrew)],
                [Instruction.Create(OpCodes.Ldloca, frame), Instruction.Create(OpCodes.Call, api.Suspend)]));
            WeaveDispose(machine, field);
        }
        else WeaveAsyncIterator(next.Body, field, frame, enter);
    }

    void WeaveDispose(TypeDefinition machine, FieldDefinition field)
    {
        if (machine.Methods.FirstOrDefault(m => m.HasBody && m.Name.EndsWith("Dispose", StringComparison.Ordinal)) is not { } dispose) return;
        dispose.Body.SimplifyMacros();
        BeforeReturns(dispose.Body.GetILProcessor(), () => [.. LoadOwn(dispose.Body, field), Instruction.Create(OpCodes.Call, api.Abandon)]);
        dispose.Body.OptimizeMacros();
    }

    /// <summary>One that awaits as well: it answers through a promise, with whether there is an item.</summary>
    void WeaveAsyncIterator(MethodBody body, FieldDefinition field, VariableDefinition frame, List<Instruction> enter)
    {
        var il = body.GetILProcessor();
        foreach (var at in body.Instructions.Where(i => i.Operand is MethodReference { Name: "SetResult" or "SetException", Parameters.Count: 1 } m && m.DeclaringType.Name.StartsWith("ManualResetValueTaskSourceCore", StringComparison.Ordinal)).ToList())
        {
            var threw = string.Equals(((MethodReference)at.Operand).Name, "SetException", StringComparison.Ordinal);
            InsertBefore(il, at, [Instruction.Create(OpCodes.Dup), .. LoadOwn(body, field), Instruction.Create(OpCodes.Call, threw ? api.StepThrew : api.Stepped), .. threw ? [Instruction.Create(OpCodes.Pop)] : Array.Empty<Instruction>()]);
        }
        BeforeReturns(il, () => [Instruction.Create(OpCodes.Ldloca, frame), Instruction.Create(OpCodes.Call, api.Suspend)]);
        InsertBefore(il, body.Instructions[0], enter);
        body.OptimizeMacros();
    }

    /// <summary>Sets the added field of each state machine <paramref name="method"/> creates, right after it is created.</summary>
    void AfterCreated(MethodDefinition method, TypeDefinition machine, Func<List<Instruction>> value, FieldDefinition field, bool whenOn)
    {
        var body = method.Body;
        body.SimplifyMacros();
        var il = body.GetILProcessor();
        foreach (var created in body.Instructions.Where(i => i.OpCode.Code == Code.Newobj && i.Operand is MethodReference m && m.DeclaringType.Resolve() == machine).ToList())
        {
            var after = created.Next;
            var type = ((MethodReference)created.Operand).DeclaringType;
            if (whenOn) InsertBefore(il, after, [Instruction.Create(OpCodes.Ldsfld, api.On), Instruction.Create(OpCodes.Brfalse, after)]);
            InsertBefore(il, after, [Instruction.Create(OpCodes.Dup), .. value(), Instruction.Create(OpCodes.Stfld, new FieldReference(field.Name, field.FieldType, type))]);
        }
        body.OptimizeMacros();
    }

    /// <summary>The added field, from inside a method of the state machine.</summary>
    static List<Instruction> LoadOwn(MethodBody body, FieldDefinition field)
    {
        var type = field.DeclaringType;
        TypeReference self = type;
        if (type.HasGenericParameters)
        {
            var instance = new GenericInstanceType(type);
            foreach (var parameter in type.GenericParameters) instance.GenericArguments.Add(parameter);
            self = instance;
        }
        return [Instruction.Create(OpCodes.Ldarg, body.ThisParameter), Instruction.Create(OpCodes.Ldfld, new FieldReference(field.Name, field.FieldType, self))];
    }

    static void BeforeReturns(ILProcessor il, Func<List<Instruction>> added)
    {
        foreach (var ret in il.Body.Instructions.Where(i => i.OpCode.Code == Code.Ret).ToList())
        {
            // The first takes the place of the return, since other code may branch to it.
            var run = added();
            Become(ret, run[0].OpCode, run[0].Operand);
            var last = ret;
            foreach (var next in run.Skip(1).Append(Instruction.Create(OpCodes.Ret)))
            {
                il.InsertAfter(last, next);
                last = next;
            }
        }
    }

    static bool Same(TypeReference a, TypeReference b) => string.Equals(a.FullName, b.FullName, StringComparison.Ordinal);

    /// <summary>The type of a method's only parameter, with the builder's type argument in place of its <c>T</c>.</summary>
    static TypeReference ArgumentType(MethodReference method) =>
        method.Parameters[0].ParameterType is GenericParameter { Type: GenericParameterType.Type } parameter && method.DeclaringType is GenericInstanceType instance
            ? instance.GenericArguments[parameter.Position]
            : method.Parameters[0].ParameterType;

    /// <summary>The site and an array of the arguments.</summary>
    List<Instruction> EnterArguments(MethodDefinition method)
    {
        // The site is completed when all are known, so there is one instruction for it and it is used once.
        List<Instruction> load = [Instruction.Create(OpCodes.Ldsfld, firstSite), site, Instruction.Create(OpCodes.Add)];
        if (method.Parameters.Count == 0) return [.. load, Instruction.Create(OpCodes.Ldsfld, api.NoArguments)];
        load.Add(Instruction.Create(OpCodes.Ldc_I4, method.Parameters.Count));
        load.Add(Instruction.Create(OpCodes.Newarr, api.EnterAsync.ReturnType));
        foreach (var parameter in method.Parameters)
        {
            load.Add(Instruction.Create(OpCodes.Dup));
            load.Add(Instruction.Create(OpCodes.Ldc_I4, parameter.Index));
            // An out parameter has no value yet, whatever its storage happens to hold.
            if (parameter.IsOut && !parameter.IsIn && Boxing.Plain(parameter.ParameterType).IsByReference) load.AddRange(boxing.Describe("<out>"));
            else if (SecretNames.Has(parameter)) load.AddRange(boxing.Describe(SecretNames.Masked));
            else load.AddRange(boxing.Load(Instruction.Create(OpCodes.Ldarg, parameter), parameter.ParameterType));
            load.Add(Instruction.Create(OpCodes.Stelem_Ref));
        }
        return load;
    }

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
