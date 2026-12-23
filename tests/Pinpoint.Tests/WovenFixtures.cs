using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;
using Pinpoint.Runtime;
using Pinpoint.Weaver;

namespace Pinpoint.Tests;

/// <summary>The fixtures as compiled and a woven copy of them, with a recorder writing to a file of its own.</summary>
public sealed class WovenFixtures : IDisposable
{
    readonly string directory = Directory.CreateTempSubdirectory("pinpoint-tests").FullName;
    readonly string output;
    readonly Recorder recorder;

    internal Assembly Plain { get; }
    internal Assembly Woven { get; }

    public WovenFixtures()
    {
        var source = Path.Combine(AppContext.BaseDirectory, "Pinpoint.Fixtures.dll");
        Plain = Assembly.LoadFrom(source);
        var copy = Path.Combine(directory, "Pinpoint.Fixtures.dll");
        File.Copy(source, copy);
        File.Copy(Path.ChangeExtension(source, ".pdb"), Path.ChangeExtension(copy, ".pdb"));
        var platform = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
        var root = Path.GetFullPath("../..", Path.GetDirectoryName(ThisFile())!);
        AssemblyWeaver.Weave(copy, platform, new SourceScope(root, [root], exclude: null));
        Woven = new AssemblyLoadContext("woven").LoadFromAssemblyPath(copy);

        output = Path.Combine(directory, "traces.jsonl");
        Tracer.Start(new Config(Enabled: true, "tests", output) { MinMs = double.NegativeInfinity });
        recorder = Tracer.Active!;
        recorder.FlushAll();
    }

    static string ThisFile([CallerFilePath] string path = "") => path;

    internal static object? Call(Assembly assembly, string type, string method, params object?[] args) =>
        assembly.GetType($"Pinpoint.Fixtures.{type}")!.GetMethod(method, BindingFlags.Static | BindingFlags.Public)!.Invoke(null, BindingFlags.DoNotWrapExceptions, null, args, null);

    /// <summary>The root of the newest trace whose root method has this name, once it is written.</summary>
    internal async Task<JsonElement> Trace(string name)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            await Task.Delay(50).ConfigureAwait(false);
            if (Traces().LastOrDefault(t => t.GetProperty("name").ValueEquals(name)) is { ValueKind: JsonValueKind.Object } found) return found.GetProperty("tree");
        }
        throw new TimeoutException($"no trace named {name}");
    }

    internal IReadOnlyList<JsonElement> Traces() =>
        File.Exists(output) ? [.. File.ReadAllLines(output).Select(line => JsonSerializer.Deserialize<JsonElement>(line))] : [];

    internal static IEnumerable<JsonElement> Calls(JsonElement node, string? name = null) =>
        node.GetProperty("children").EnumerateArray().SelectMany(child => Calls(child)).Prepend(node).Where(n => name is null || n.GetProperty("fn").GetProperty("name").ValueEquals(name));

    public void Dispose()
    {
        recorder.FlushAll();
        Directory.Delete(directory, recursive: true);
    }
}
