using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Pinpoint.Weaver;

/// <summary>
/// The two halves of an async method: the one the app calls, which creates a state machine and starts
/// it, and the state machine's MoveNext, which holds the code.
/// </summary>
sealed record AsyncMethod(MethodDefinition Called, MethodDefinition Body, Instruction Start, TypeReference Machine, FieldDefinition Builder)
{
    /// <summary>Null when the halves do not have the shape the C# compiler gives them.</summary>
    public static AsyncMethod? Find(MethodDefinition called, MethodDefinition body)
    {
        // builder.Start<TMachine>(ref machine)
        var start = called.Body.Instructions.FirstOrDefault(i => i.Operand is GenericInstanceMethod { Name: "Start", GenericArguments.Count: 1 } m && m.GenericArguments[0].Resolve() == body.DeclaringType);
        var builder = body.DeclaringType.Fields.FirstOrDefault(f => string.Equals(f.Name, "<>t__builder", StringComparison.Ordinal));
        return start is null || builder is null ? null : new AsyncMethod(called, body, start, ((GenericInstanceMethod)start.Operand).GenericArguments[0], builder);
    }
}
