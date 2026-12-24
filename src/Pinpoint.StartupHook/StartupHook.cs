using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Pinpoint.StartupHook;

/// <summary>
/// The runtime looks for exactly this: a type named StartupHook in no namespace, with a static
/// Initialize that takes nothing. It runs before Main in every process that inherits DOTNET_STARTUP_HOOKS.
/// </summary>
[SuppressMessage("Design", "MA0047:Declare types in namespaces", Justification = "The runtime finds a startup hook by this exact name.")]
[SuppressMessage("Major Bug", "S3903:Types should be defined in named namespaces", Justification = "The runtime finds a startup hook by this exact name.")]
static class StartupHook
{
    public static void Initialize()
    {
        var dir = Path.GetDirectoryName(typeof(StartupHook).Assembly.Location)!;
        // Woven assemblies refer to Pinpoint.Runtime, which an app's own dependency list may not have.
        AssemblyLoadContext.Default.Resolving += (context, name) =>
        {
            var file = Path.Combine(dir, $"{name.Name}.dll");
            return name.Name is "Pinpoint.Runtime" && File.Exists(file) ? context.LoadFromAssemblyPath(file) : null;
        };
        Start();
    }

    /// <summary>Apart from Initialize because compiling it already needs Pinpoint.Runtime.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Start() => Observers.Start();
}
