using System.Reflection;
using System.Text.Json;

namespace Pinpoint.Runtime;

/// <summary>
/// Settings for this process: the nearest <c>pinpoint.json</c> at or above the working directory, or
/// the one <c>PINPOINT_CONFIG</c> names. <c>PINPOINT_OUT</c> and <c>PINPOINT_APP</c> override it, for
/// containers and for repositories that should not hold the file.
/// </summary>
sealed record Config(bool Enabled, string? App, string Out)
{
    public double QuietMs { get; init; } = 30;
    public double MinMs { get; init; } = 5;
    /// <summary>2^20 calls, as in the Node recorder. The memory is only touched as calls are made.</summary>
    public int CapBits { get; init; } = 20;
    /// <summary>Whether the bodies of outgoing requests are kept. Off with <c>PINPOINT_BODIES=0</c>.</summary>
    public bool Bodies { get; init; } = true;

    public static Config Read()
    {
        var cwd = Environment.CurrentDirectory;
        var app = Setting("PINPOINT_APP");
        var output = Setting("PINPOINT_OUT");
        var enabled = true;
        if (ProjectFile.Find(cwd, Setting("PINPOINT_CONFIG")) is { } file)
        {
            var dir = Path.GetDirectoryName(file)!;
            using var json = JsonDocument.Parse(File.ReadAllBytes(file));
            if (output is null && json.RootElement.TryGetProperty("out", out var path) && path.GetString() is { } value) output = Path.Combine(dir, value);
            if (app is null && json.RootElement.TryGetProperty("apps", out var apps))
            {
                app = RegisteredApp(apps, dir, cwd);
                enabled = app is not null;
            }
        }
        return new Config(enabled, app ?? ProcessName(), Path.GetFullPath(output ?? "traces.jsonl", cwd)) { Bodies = Setting("PINPOINT_BODIES") is not "0" };
    }

    static string? Setting(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;

    /// <summary>
    /// The registered app this process is: one named after its assembly, else the one whose project
    /// (the nearest directory with a project file, from its first directory up) holds the working directory.
    /// </summary>
    static string? RegisteredApp(JsonElement apps, string dir, string cwd)
    {
        var process = ProcessName();
        string? best = null;
        var depth = -1;
        foreach (var app in apps.EnumerateObject())
        {
            if (app.NameEquals(process)) return process;
            var dirs = app.Value.ValueKind == JsonValueKind.Object && app.Value.TryGetProperty("dirs", out var listed) ? listed : app.Value;
            var first = dirs.ValueKind == JsonValueKind.Array && dirs.GetArrayLength() > 0 ? dirs[0] : dirs;
            if (first.ValueKind != JsonValueKind.String) continue;
            var home = Home(Path.GetFullPath(first.GetString()!, dir), dir);
            if (home.Length <= depth || !(cwd.Equals(home, StringComparison.Ordinal) || cwd.StartsWith(home + Path.DirectorySeparatorChar, StringComparison.Ordinal))) continue;
            best = app.Name;
            depth = home.Length;
        }
        return best;
    }

    static string Home(string from, string stop)
    {
        for (var dir = from; dir is not null && dir.StartsWith(stop, StringComparison.Ordinal); dir = Path.GetDirectoryName(dir))
            if (Directory.Exists(dir) && Directory.EnumerateFiles(dir, "*.*proj").Any()) return dir;
        return from;
    }

    /// <summary>The program's assembly name. A test host is named after the test project it was started for.</summary>
    static string? ProcessName()
    {
        var name = Assembly.GetEntryAssembly()?.GetName().Name;
        if (name is not null && !name.StartsWith("testhost", StringComparison.OrdinalIgnoreCase)) return name;
        var deps = (AppContext.GetData("APP_CONTEXT_DEPS_FILES") as string)?.Split(';')[0];
        return deps is { Length: > 0 } ? Path.GetFileName(deps).Replace(".deps.json", "", StringComparison.Ordinal) : name;
    }
}
