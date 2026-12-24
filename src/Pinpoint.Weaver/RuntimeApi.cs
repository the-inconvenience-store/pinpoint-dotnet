using Mono.Cecil;

namespace Pinpoint.Weaver;

/// <summary>
/// References to Pinpoint.Runtime, built by hand: importing them would also bring in references to the
/// framework version the runtime was compiled against, which an older target does not have.
/// </summary>
sealed class RuntimeApi
{
    public const string AssemblyName = "Pinpoint.Runtime";

    readonly ModuleDefinition module;
    readonly TypeReference tracer;

    public TypeReference Frame { get; }
    public MethodReference Register { get; }
    public MethodReference Enter { get; }
    public MethodReference Return { get; }
    public MethodReference Threw { get; }
    public MethodReference Exit { get; }
    public MethodReference EnterAsync { get; }
    public MethodReference Resume { get; }
    public MethodReference Suspend { get; }
    public MethodReference AsyncReturn { get; }
    public MethodReference AsyncDone { get; }
    public MethodReference AsyncThrew { get; }
    public MethodReference Unboxable { get; }
    public FieldReference On { get; }
    public FieldReference NoArguments { get; }
    public MethodReference Iterator { get; }
    public MethodReference Afresh { get; }
    public MethodReference Again { get; }
    public MethodReference Step { get; }
    public MethodReference Stepped { get; }
    public MethodReference StepThrew { get; }
    public MethodReference Abandon { get; }
    public MethodReference Calling { get; }
    public MethodReference Called { get; }
    public MethodReference CallThrew { get; }

    public RuntimeApi(ModuleDefinition module)
    {
        this.module = module;
        var assembly = module.AssemblyReferences.FirstOrDefault(a => string.Equals(a.Name, AssemblyName, StringComparison.Ordinal));
        if (assembly is null)
        {
            assembly = new AssemblyNameReference(AssemblyName, new Version(1, 0, 0, 0));
            module.AssemblyReferences.Add(assembly);
        }
        tracer = new TypeReference(AssemblyName, "Tracer", module, assembly);
        Frame = new TypeReference(AssemblyName, "Frame", module, assembly, valueType: true);

        var types = module.TypeSystem;
        var frame = new ByReferenceType(Frame);
        var values = new ArrayType(types.Object);
        Register = Method("Register", types.Int32, types.String);
        Enter = Method("Enter", types.Void, types.Int32, values, types.Int32, frame);
        Return = Method("Return", types.Void, types.Object, frame);
        Threw = Method("Threw", types.Int32, types.Object, frame);
        Exit = Method("Exit", types.Void, frame);
        EnterAsync = Method("EnterAsync", types.Object, types.Int32, values, types.Int32);
        Resume = Method("Resume", types.Void, types.Object, frame);
        Suspend = Method("Suspend", types.Void, frame);
        AsyncReturn = Method("AsyncReturn", types.Void, types.Object, types.Object);
        AsyncDone = Method("AsyncDone", types.Void, types.Object);
        AsyncThrew = Method("AsyncThrew", types.Void, types.Object, types.Object);
        Unboxable = Method("Unboxable", types.Object, types.String);
        On = new FieldReference("On", types.Boolean, tracer);
        NoArguments = new FieldReference("NoArguments", values, tracer);
        Iterator = Method("Iterator", types.Object, types.Int32, values);
        Afresh = Method("Afresh", types.Object, types.Object);
        Again = Method("Again", types.Object, types.Object);
        Step = Method("Step", types.Void, types.Object, frame);
        Stepped = Method("Stepped", types.Void, types.Boolean, types.Object);
        StepThrew = Method("StepThrew", types.Int32, types.Object, types.Object);
        Abandon = Method("Abandon", types.Void, types.Object);
        Calling = Method("Calling", types.Object, types.Object, types.String, values);
        Called = Method("Called", types.Void, types.Object, types.Object);
        CallThrew = Method("CallThrew", types.Int32, types.Object, types.Object);
    }

    MethodReference Method(string name, TypeReference returns, params ReadOnlySpan<TypeReference> parameters)
    {
        var method = new MethodReference(name, returns, tracer) { HasThis = false };
        foreach (var type in parameters) method.Parameters.Add(new ParameterDefinition(module.ImportReference(type)));
        return method;
    }
}
