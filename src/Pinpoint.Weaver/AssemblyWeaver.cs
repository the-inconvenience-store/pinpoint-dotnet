using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

namespace Pinpoint.Weaver;

/// <summary>Rewrites one compiled assembly so that its methods report to Pinpoint.Runtime.</summary>
sealed class AssemblyWeaver
{
    const string AsyncAttribute = "System.Runtime.CompilerServices.AsyncStateMachineAttribute";

    static readonly HashSet<string> IteratorAttributes = new(StringComparer.Ordinal)
    {
        "System.Runtime.CompilerServices.IteratorStateMachineAttribute",
        "System.Runtime.CompilerServices.AsyncIteratorStateMachineAttribute",
    };

    /// <summary>What the common test frameworks mark a test with. Attributes derived from these count too.</summary>
    static readonly HashSet<string> TestAttributes = new(StringComparer.Ordinal)
    {
        "Xunit.FactAttribute", "NUnit.Framework.TestAttribute", "NUnit.Framework.TestCaseAttribute", "NUnit.Framework.TestCaseSourceAttribute",
        "Microsoft.VisualStudio.TestTools.UnitTesting.TestMethodAttribute", "TUnit.Core.TestAttribute",
    };

    readonly ModuleDefinition module;
    readonly SourceScope scope;
    readonly IReadOnlySet<string> references;
    readonly SiteTable sites;
    readonly RuntimeApi api;
    readonly Names names;
    readonly Declarations declarations = new();
    readonly HashSet<MethodDefinition> entryPoints;
    readonly List<TypeDefinition> types;

    AssemblyWeaver(ModuleDefinition module, SourceScope scope, IReadOnlySet<string> references)
    {
        this.references = references;
        this.module = module;
        this.scope = scope;
        types = [.. module.GetAllTypes()];
        names = new Names(types);
        sites = new SiteTable(module);
        api = new RuntimeApi(module);
        entryPoints = EntryPoints(module);
    }

    /// <summary>Weaves the assembly at <paramref name="path"/> in place. Returns what was done, for the build log.</summary>
    public static string Weave(string path, IEnumerable<string> references, SourceScope scope)
    {
        var symbols = Path.ChangeExtension(path, ".pdb");
        // Under its own name in another directory: the assembly records what its symbols file is called.
        var directory = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(path)!, "pinpoint")).FullName;
        var woven = Path.Combine(directory, Path.GetFileName(path));
        var wovenSymbols = Path.ChangeExtension(woven, ".pdb");
        string result;
        bool separate;
        using (var resolver = new ReferenceResolver(references))
        using (var target = Open(path, resolver))
        {
            if (string.Equals(target.Assembly.Name.Name, RuntimeApi.AssemblyName, StringComparison.Ordinal)) return "left alone";
            if (target.Types.Any(t => string.Equals(t.Name, "<Pinpoint>Sites", StringComparison.Ordinal))) return "already woven";
            if (!target.HasSymbols) return "left alone: it has no portable symbols";
            separate = target.SymbolReader is PortablePdbReader && File.Exists(symbols) && !HasEmbeddedSymbols(target);
            var weaver = new AssemblyWeaver(target, scope, resolver.Names);
            weaver.WeaveAll();
            if (weaver.sites.Count == 0) return "left alone: none of its code is under the root";
            weaver.sites.Emit(weaver.api);
            target.Write(woven, new WriterParameters { WriteSymbols = true, SymbolWriterProvider = separate ? new PortablePdbWriterProvider() : new EmbeddedPortablePdbWriterProvider() });
            result = $"{weaver.sites.Count} methods recorded";
        }
        // Symbols first: if the build stops in between, the assembly is still the unwoven one and is woven again.
        if (separate) File.Move(wovenSymbols, symbols, overwrite: true);
        File.Move(woven, path, overwrite: true);
        return result;
    }

    static ModuleDefinition Open(string path, IAssemblyResolver resolver)
    {
        try
        {
            return ModuleDefinition.ReadModule(path, new ReaderParameters { AssemblyResolver = resolver, InMemory = true, ReadSymbols = true, SymbolReaderProvider = new DefaultSymbolReaderProvider(throwIfNoSymbol: false) });
        }
        catch (Exception error) when (error is SymbolsNotFoundException or SymbolsNotMatchingException or NotSupportedException or FileNotFoundException)
        {
            return ModuleDefinition.ReadModule(path, new ReaderParameters { AssemblyResolver = resolver, InMemory = true });
        }
    }

    static bool HasEmbeddedSymbols(ModuleDefinition module) =>
        module.HasDebugHeader && module.GetDebugHeader().Entries.Any(e => e.Directory.Type == ImageDebugType.EmbeddedPortablePdb);

    void WeaveAll()
    {
        // The list is made first: weaving adds fields and types, and an async method is two methods.
        var methods = types.SelectMany(t => t.Methods).Where(m => m.HasBody).ToList();
        var calls = new OutgoingCalls(module, api, references);
        if (OutgoingCalls.Concern(references)) foreach (var method in methods) calls.Redirect(method);
        foreach (var method in methods)
        {
            if (!method.HasCustomAttributes && method.DeclaringType.Name.StartsWith('<') && method.Name is "MoveNext") continue;
            Weave(method);
        }
    }

    void Weave(MethodDefinition method)
    {
        var machine = Machine(method);
        var coded = machine is null ? method : machine.Methods.FirstOrDefault(m => string.Equals(m.Name, "MoveNext", StringComparison.Ordinal));
        // What the compiler wrote itself (a record's members, a state machine's plumbing) has no source.
        if (coded is null || FirstLine(coded) is not { } point) return;
        if (scope.Relative(point.Document.Url) is not { } file)
        {
            sites.Unmapped();
            return;
        }
        if (LeftOut(method) is { } kind)
        {
            if (kind.Length > 0) sites.Skip(kind);
            return;
        }
        var iterates = IsIterator(method);
        var halves = machine is null || iterates ? null : AsyncMethod.Find(method, coded);
        if (machine is not null && !iterates && halves is null)
        {
            sites.Skip("async");
            return;
        }
        var flags = (IsTest(method) ? MethodWeaver.FlagTest : 0) | (CreatesDelegates(method) ? MethodWeaver.FlagScope : 0);
        var site = sites.Add(file, declarations.LineOf(point.Document.Url, method, point.StartLine), names.Of(method));
        var weaver = new MethodWeaver(api, sites.First, site, flags);
        if (iterates) weaver.WeaveIterator(method, machine!);
        else if (halves is null) weaver.WeaveSync(method);
        else weaver.WeaveAsync(halves);
    }

    static bool IsIterator(MethodDefinition method) => method.CustomAttributes.Any(a => IteratorAttributes.Contains(a.AttributeType.FullName));

    static SequencePoint? FirstLine(MethodDefinition method) =>
        method.DebugInformation.HasSequencePoints ? method.DebugInformation.SequencePoints.FirstOrDefault(p => !p.IsHidden) : null;

    static TypeDefinition? Machine(MethodDefinition method) =>
        method.CustomAttributes.FirstOrDefault(a => string.Equals(a.AttributeType.FullName, AsyncAttribute, StringComparison.Ordinal) || IteratorAttributes.Contains(a.AttributeType.FullName))?.ConstructorArguments[0].Value is TypeReference type ? type.Resolve() : null;

    /// <summary>The kind of method that is not recorded, as the trace statistics name it; empty for one not worth counting.</summary>
    string? LeftOut(MethodDefinition method)
    {
        if (method.IsConstructor && IsPlain(method)) return "constructor";
        if ((method.IsGetter || method.IsSetter || method.IsAddOn || method.IsRemoveOn) && !IsIterator(method) && IsPlain(method)) return "accessor";
        if (IsUnder(method, "System.CodeDom.Compiler.GeneratedCodeAttribute")) return "generated";
        // Its caller is native code, which passes no exceptions on.
        if (method.CustomAttributes.Any(a => string.Equals(a.AttributeType.Name, "UnmanagedCallersOnlyAttribute", StringComparison.Ordinal))) return "native";
        if (string.Equals(method.Name, "Finalize", StringComparison.Ordinal) && method.IsVirtual) return "";
        // These run as long as the process does. Recorded, everything it ever did would be one trace under
        // them; left out, what they call are traces of their own, as with top-level code in Node.
        if (entryPoints.Contains(method) || IsBackgroundLoop(method)) return "main";
        if (method.Body.Instructions.Any(i => i.OpCode.Code == Code.Jmp)) return "jump";
        return null;
    }

    /// <summary>
    /// Whether a constructor or accessor only moves values around. Every object an app makes would
    /// otherwise be a call in its traces, saying nothing its arguments do not.
    /// </summary>
    static bool IsPlain(MethodDefinition method) =>
        !method.Body.Instructions.Any(i => i.OpCode.Code is Code.Call or Code.Callvirt && i.Operand is MethodReference called && called.Name is not ".ctor" && !called.Name.StartsWith("get_", StringComparison.Ordinal) && !called.Name.StartsWith("set_", StringComparison.Ordinal));

    static bool IsUnder(MethodDefinition method, string attribute)
    {
        bool Has(ICustomAttributeProvider at) => at.HasCustomAttributes && at.CustomAttributes.Any(a => string.Equals(a.AttributeType.FullName, attribute, StringComparison.Ordinal));
        if (Has(method)) return true;
        for (var type = method.DeclaringType; type is not null; type = type.DeclaringType) if (Has(type)) return true;
        return false;
    }

    static HashSet<MethodDefinition> EntryPoints(ModuleDefinition module)
    {
        var found = new HashSet<MethodDefinition>();
        if (module.EntryPoint is not { } entry) return found;
        found.Add(entry);
        // For an async Main the real entry point is a method the compiler adds, which calls it.
        if (entry.HasBody && entry.Name.StartsWith('<'))
            foreach (var called in entry.Body.Instructions.Select(i => i.Operand).OfType<MethodDefinition>())
                if (called.DeclaringType == entry.DeclaringType) found.Add(called);
        return found;
    }

    static bool IsBackgroundLoop(MethodDefinition method) =>
        string.Equals(method.Name, "ExecuteAsync", StringComparison.Ordinal) && method.IsVirtual && Derives(method.DeclaringType, name => string.Equals(name, "Microsoft.Extensions.Hosting.BackgroundService", StringComparison.Ordinal));

    static bool IsTest(MethodDefinition method) =>
        method.CustomAttributes.Any(a => TestAttributes.Contains(a.AttributeType.FullName) || (ReferenceResolver.Find(a.AttributeType) is { } type && Derives(type, TestAttributes.Contains)));

    static bool Derives(TypeDefinition type, Func<string, bool> from)
    {
        for (var at = type.BaseType; at is not null; at = ReferenceResolver.Find(at)?.BaseType) if (from(at.GetElementType().FullName)) return true;
        return false;
    }

    static bool CreatesDelegates(MethodDefinition method) => method.Body.Instructions.Any(i => i.OpCode.Code is Code.Ldftn or Code.Ldvirtftn);
}
