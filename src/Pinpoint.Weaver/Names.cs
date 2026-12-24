using System.Text.Json;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Pinpoint.Weaver;

/// <summary>
/// What traces call a method: <c>Type.Method</c>, a local function by its own name, and a lambda by what
/// it is given to, in Pinpoint's notation: <c>Select→</c>, <c>MapGet("/orders")→</c>, the variable or
/// field it is assigned to, or <c>Build()→</c> when Build returns it.
/// </summary>
sealed class Names
{
    const int LiteralDistance = 8;
    const int MaxLiteral = 60;

    readonly Dictionary<MethodDefinition, (MethodDefinition In, Instruction At)> delegates = [];

    public Names(IEnumerable<TypeDefinition> types)
    {
        foreach (var method in types.SelectMany(t => t.Methods).Where(m => m.HasBody))
            foreach (var at in method.Body.Instructions)
                if (at.OpCode.Code == Code.Ldftn && at.Operand is MethodReference target && target.Name.StartsWith('<') && ReferenceResolver.Find(target.DeclaringType) is { } type && type.Module == method.Module && target.Resolve() is { } lambda)
                    delegates.TryAdd(lambda, (method, at));
    }

    public string Of(MethodDefinition method)
    {
        var name = method.Name;
        if (name.StartsWith('<'))
        {
            var end = name.IndexOf(">g__", StringComparison.Ordinal);
            if (end > 0) return name[(end + 4)..].Split('|')[0];
            return Lambda(method) ?? $"{Outer(name)}()→";
        }
        // An explicit implementation is named after its interface: "App.IStore<System.Int32>.Get".
        var dot = name.LastIndexOf('.');
        if (dot >= 0) name = name[(dot + 1)..];
        var type = TypeName(method.DeclaringType);
        if (method.IsConstructor) return method.IsStatic ? $"static {type}" : $"new {type}";
        if (method.IsGetter) return $"{type}.{name["get_".Length..]}";
        return method.IsSetter ? $"{type}.{name["set_".Length..]}=" : $"{type}.{name}";
    }

    /// <summary><c>Build</c> for <c>&lt;Build&gt;b__0_0</c>, <c>Main</c> for a lambda in top-level statements.</summary>
    static string Outer(string name)
    {
        var end = name.LastIndexOf('>');
        return end < 1 ? "" : name[1..end].TrimStart('<').Split('>')[0].TrimEnd('$');
    }

    static string TypeName(TypeDefinition type)
    {
        while (type.Name.StartsWith('<') && type.DeclaringType is { } outer) type = outer;
        var arity = type.Name.IndexOf('`', StringComparison.Ordinal);
        return arity > 0 ? type.Name[..arity] : type.Name;
    }

    string? Lambda(MethodDefinition lambda)
    {
        if (!delegates.TryGetValue(lambda, out var use) || use.At.Next is not { OpCode.Code: Code.Newobj } created) return null;
        var taker = Il.Consumer(created);
        if (taker?.Operand is MethodReference called)
        {
            var callee = taker.OpCode.Code == Code.Newobj ? called.DeclaringType.Name : called.Name;
            // Called on the spot: what it is given to is itself.
            if (callee is "Invoke" && called.DeclaringType.FullName.Equals(((MethodReference)created.Operand).DeclaringType.FullName, StringComparison.Ordinal)) return null;
            // A property that is set is what the lambda is assigned to.
            if (callee.StartsWith("set_", StringComparison.Ordinal)) return callee[4..];
            if (callee.StartsWith('<')) callee = callee.Split('>')[0].TrimStart('<');
            return $"{callee.Split('`')[0]}{Literal(use.At)}→";
        }
        if (taker?.Operand is FieldReference field)
        {
            if (!field.Name.StartsWith('<')) return field.Name;
            // A local kept over an await: "<greet>5__1".
            if (field.Name.IndexOf(">5__", StringComparison.Ordinal) is > 1 and var end) return field.Name[1..end];
        }
        if (taker is not null && Il.Variable(taker, use.In.Body) is { } variable && use.In.DebugInformation.TryGetName(variable, out var name)) return name;
        return null;
    }

    /// <summary>The string argument just before the lambda, as in <c>MapGet("/orders", () => …)</c>.</summary>
    static string Literal(Instruction at)
    {
        at = at.Previous;
        for (var i = 0; at is not null && i < LiteralDistance; i++, at = at.Previous)
        {
            if (at.OpCode.Code == Code.Ldstr) return (string)at.Operand is { Length: <= MaxLiteral } text ? $"(\"{JsonEncodedText.Encode(text, System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping)}\")" : "";
            // Loading the closure or the compiler's cached copy of the delegate; anything else is another argument.
            if (at.OpCode.Code is not (Code.Dup or Code.Pop or Code.Brtrue or Code.Brtrue_S or Code.Ldsfld or Code.Ldarg_0 or Code.Ldloc_0 or Code.Ldloc_1 or Code.Ldloc_2 or Code.Ldloc_3 or Code.Ldloc_S or Code.Ldloc)) return "";
        }
        return "";
    }
}
