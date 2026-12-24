using System.Diagnostics.CodeAnalysis;
using Microsoft.Build.Framework;
using Mono.Cecil;

namespace Pinpoint.Weaver;

/// <summary>Finds the libraries an app comes with that <see cref="LibraryWeaver"/> has something to do in.</summary>
public sealed class WeaveLibrariesTask : Microsoft.Build.Utilities.Task
{
    /// <summary>The files copied to the output.</summary>
    [Required]
    [SuppressMessage("Performance", "CA1819:Properties should not return arrays", Justification = "MSBuild passes a list of items to a task only as an array.")]
    public ITaskItem[] Files { get; set; } = [];

    /// <summary>What the app was compiled against.</summary>
    [Required]
    [SuppressMessage("Performance", "CA1819:Properties should not return arrays", Justification = "MSBuild passes a list of items to a task only as an array.")]
    public ITaskItem[] References { get; set; } = [];

    /// <summary>Where the copies go.</summary>
    [Required]
    public string Directory { get; set; } = "";

    /// <inheritdoc />
    public override bool Execute()
    {
        var target = System.IO.Directory.CreateDirectory(Directory);
        foreach (var old in target.EnumerateFiles("*.dll")) old.Delete();
        var libraries = Files.Select(f => f.ItemSpec).Where(f => f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)).ToList();
        using var resolver = new ReferenceResolver(References.Select(r => r.ItemSpec).Concat(libraries));
        if (!OutgoingCalls.Concern(resolver.Names)) return true;
        foreach (var library in libraries)
        {
            var copy = Path.Combine(target.FullName, Path.GetFileName(library));
            try
            {
                if (LibraryWeaver.Weave(library, copy, resolver)) Log.LogMessage(MessageImportance.Normal, "Pinpoint: {0}: what it sends is recorded", Path.GetFileName(library));
            }
#pragma warning disable CA1031 // Whatever the weaver cannot handle, the app must still build: it gets the library as it is.
            catch (Exception error)
#pragma warning restore CA1031
            {
                File.Delete(copy);
                if (error is not BadImageFormatException) Log.LogMessage(MessageImportance.Normal, "Pinpoint: {0} is left as it is: {1}", Path.GetFileName(library), error.Message);
            }
        }
        return true;
    }
}
