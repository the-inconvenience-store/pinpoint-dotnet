using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Pinpoint.Weaver;

/// <summary>Turns values of any type into the objects Pinpoint.Runtime takes.</summary>
sealed class Boxing(RuntimeApi api)
{
    public List<Instruction> Describe(string text) => [Instruction.Create(OpCodes.Ldstr, text), Instruction.Create(OpCodes.Call, api.Unboxable)];

    /// <summary>Loads a value as an object, or a description of it when it cannot be one.</summary>
    public List<Instruction> Load(Instruction load, TypeReference type)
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
    public static TypeReference Plain(TypeReference type)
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
}
