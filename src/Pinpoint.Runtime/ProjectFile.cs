namespace Pinpoint.Runtime;

/// <summary>Finds <c>pinpoint.json</c>. Compiled into the weaver as well, so both read the same one.</summary>
static class ProjectFile
{
    public const string Name = "pinpoint.json";

    /// <summary>The file <paramref name="named"/> (from <c>PINPOINT_CONFIG</c>), else the nearest at or above <paramref name="from"/>.</summary>
    public static string? Find(string from, string? named)
    {
        if (!string.IsNullOrEmpty(named)) return Path.GetFullPath(named, from);
        for (var dir = from; dir is not null; dir = Path.GetDirectoryName(dir))
        {
            var file = Path.Combine(dir, Name);
            if (File.Exists(file)) return file;
        }
        return null;
    }
}
