using System.Globalization;
using System.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Pinpoint.Weaver;

/// <summary>
/// The methods woven in one assembly, and the class added to it that registers them: a static field
/// holding the index the runtime gave the first, set when the first woven method runs.
/// </summary>
sealed class SiteTable
{
    readonly SortedDictionary<string, List<(int Line, string Name)>> files = new(StringComparer.Ordinal);
    readonly SortedDictionary<string, int> skipped = new(StringComparer.Ordinal);
    readonly Dictionary<Instruction, (string File, int Index)> pending = [];
    int unmapped;

    public FieldDefinition First { get; }
    public int Count { get; private set; }

    public SiteTable(ModuleDefinition module)
    {
        var type = new TypeDefinition("", "<Pinpoint>Sites", TypeAttributes.NotPublic | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit, module.TypeSystem.Object);
        First = new FieldDefinition("First", FieldAttributes.Assembly | FieldAttributes.Static | FieldAttributes.InitOnly, module.TypeSystem.Int32);
        type.Fields.Add(First);
        module.Types.Add(type);
    }

    public void Skip(string kind) => skipped[kind] = skipped.GetValueOrDefault(kind) + 1;

    public void Unmapped() => unmapped++;

    /// <summary>Adds a method and returns the instruction that loads its place in this table, completed by <see cref="Emit"/>.</summary>
    public Instruction Add(string file, int line, string name)
    {
        if (!files.TryGetValue(file, out var sites)) files[file] = sites = [];
        var load = Instruction.Create(OpCodes.Ldc_I4, 0);
        pending[load] = (file, sites.Count);
        sites.Add((line, name));
        Count++;
        return load;
    }

    public void Emit(RuntimeApi api)
    {
        var text = new StringBuilder();
        foreach (var (kind, count) in skipped) text.Append(CultureInfo.InvariantCulture, $"S {kind} {count}\n");
        text.Append(CultureInfo.InvariantCulture, $"U {unmapped}\n");
        var starts = new Dictionary<string, int>(StringComparer.Ordinal);
        var next = 0;
        foreach (var (file, sites) in files)
        {
            starts[file] = next;
            next += sites.Count;
            text.Append(CultureInfo.InvariantCulture, $"F {file}\n");
            foreach (var (line, name) in sites) text.Append(CultureInfo.InvariantCulture, $"{line} {name}\n");
        }
        foreach (var (load, (file, index)) in pending)
        {
            // The opcode as well: optimizing the method has turned "load 0" into its short form.
            load.OpCode = OpCodes.Ldc_I4;
            load.Operand = starts[file] + index;
        }

        var module = First.Module;
        var initializer = new MethodDefinition(".cctor", MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName, module.TypeSystem.Void);
        var il = initializer.Body.GetILProcessor();
        il.Emit(OpCodes.Ldstr, text.ToString());
        il.Emit(OpCodes.Call, api.Register);
        il.Emit(OpCodes.Stsfld, First);
        il.Emit(OpCodes.Ret);
        First.DeclaringType.Methods.Add(initializer);
    }
}
