using Mono.Cecil;

namespace Pinpoint.Weaver;

/// <summary>
/// Libraries that send something through another library (a cache kept in Redis, an ORM) are not built
/// here, so the app gets a copy in which those calls, and nothing else, are redirected.
/// </summary>
static class LibraryWeaver
{
    /// <summary>Writes a redirected copy of <paramref name="path"/> to <paramref name="copy"/>, if it has calls to redirect.</summary>
    public static bool Weave(string path, string copy, ReferenceResolver resolver)
    {
        using var module = ModuleDefinition.ReadModule(path, new ReaderParameters { AssemblyResolver = resolver });
        if (module.Assembly is null || OutgoingCalls.IsTarget(module.Assembly.Name.Name) || module.AssemblyReferences.Any(a => string.Equals(a.Name, RuntimeApi.AssemblyName, StringComparison.Ordinal))) return false;
        var api = new RuntimeApi(module);
        var calls = new OutgoingCalls(module, api, resolver.Names);
        if (!calls.Any()) return false;
        foreach (var method in module.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody).ToList()) calls.Redirect(method);
        // It keeps its identity, public key included; .NET does not check the signature, which no longer fits.
        module.Attributes &= ~ModuleAttributes.StrongNameSigned;
        module.Write(copy);
        return true;
    }
}
