using System.Diagnostics.CodeAnalysis;
using Microsoft.Build.Framework;

namespace Pinpoint.Weaver;

/// <summary>
/// The MSBuild side of the weaver. It never warns: a project that treats warnings as errors must build
/// as it does without it. What it leaves alone is said in a message.
/// </summary>
public sealed class WeaveTask : Microsoft.Build.Utilities.Task
{
    /// <summary>The compiled assembly in the intermediate directory, rewritten in place with its symbols.</summary>
    [Required]
    public string Assembly { get; set; } = "";

    /// <summary>What the assembly was compiled against, to tell which types can be boxed.</summary>
    [SuppressMessage("Performance", "CA1819:Properties should not return arrays", Justification = "MSBuild passes a list of items to a task only as an array.")]
    public ITaskItem[] References { get; set; } = [];

    /// <summary>Where the search for <c>pinpoint.json</c> starts.</summary>
    [Required]
    public string ProjectDirectory { get; set; } = "";

    /// <summary>A <c>pinpoint.json</c> to use instead of the nearest.</summary>
    public string? ConfigFile { get; set; }

    /// <summary>Source files not to record: patterns separated by semicolons, relative to the root.</summary>
    public string? Exclude { get; set; }

    /// <inheritdoc />
    public override bool Execute()
    {
        var name = Path.GetFileNameWithoutExtension(Assembly);
        try
        {
            var scope = SourceScope.Read(ProjectDirectory, ConfigFile, Exclude);
            var result = AssemblyWeaver.Weave(Assembly, References.Select(r => r.ItemSpec), scope);
            Log.LogMessage(MessageImportance.Normal, "Pinpoint: {0}: {1}", name, result);
        }
#pragma warning disable CA1031 // Whatever the weaver cannot handle, the project must still build. The assembly is only replaced on success.
        catch (Exception error)
#pragma warning restore CA1031
        {
            Log.LogMessage(MessageImportance.High, "Pinpoint: {0} is not recorded: {1}", name, error);
        }
        return true;
    }
}
