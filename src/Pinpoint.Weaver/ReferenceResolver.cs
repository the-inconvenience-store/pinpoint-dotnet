using Mono.Cecil;

namespace Pinpoint.Weaver;

/// <summary>Finds assemblies among the paths the compiler was given, and nowhere else.</summary>
sealed class ReferenceResolver : BaseAssemblyResolver
{
    readonly Dictionary<string, string> paths = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, AssemblyDefinition?> loaded = new(StringComparer.OrdinalIgnoreCase);

    public ReferenceResolver(IEnumerable<string> references)
    {
        foreach (var path in references) paths.TryAdd(Path.GetFileNameWithoutExtension(path), path);
    }

    /// <summary>The names of all assemblies there are.</summary>
    public IReadOnlySet<string> Names => paths.Keys.ToHashSet(StringComparer.Ordinal);

    public override AssemblyDefinition Resolve(AssemblyNameReference name)
    {
        if (!loaded.TryGetValue(name.Name, out var assembly))
        {
            assembly = paths.TryGetValue(name.Name, out var path) ? AssemblyDefinition.ReadAssembly(path, new ReaderParameters { AssemblyResolver = this }) : null;
            loaded[name.Name] = assembly;
        }
        return assembly ?? throw new AssemblyResolutionException(name);
    }

    /// <summary>The definition of a type, or null when it is in an assembly that is not among the references.</summary>
    public static TypeDefinition? Find(TypeReference type)
    {
        try
        {
            return type.Resolve();
        }
        catch (AssemblyResolutionException)
        {
            return null;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) foreach (var assembly in loaded.Values) assembly?.Dispose();
        base.Dispose(disposing);
    }
}
