using System.Text.Encodings.Web;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Pinpoint.Runtime;

/// <summary>
/// The control file next to the trace file: detail rules and paused apps. Asked once per trace about to
/// be written, and only read when it has changed.
/// </summary>
sealed class RuleSource(string output, string? app)
{
    static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    readonly object gate = new();
    readonly string path = $"{output}.control.json";
    DateTime seen;
    JsonArray rules = [];
    HashSet<string> paused = [];

    /// <summary>The first rule that matches, which is counted as used, or whether this app is paused.</summary>
    public (DetailRule? Rule, bool Paused) For(Inbound? inbound, Func<string, bool> calls)
    {
        lock (gate) return Next(inbound, calls);
    }

    (DetailRule? Rule, bool Paused) Next(Inbound? inbound, Func<string, bool> calls)
    {
        // A file that does not exist has a fixed time in 1601.
        var written = File.GetLastWriteTimeUtc(path);
        if (written != seen)
        {
            seen = written;
            (rules, paused) = Read();
        }
        // A paused app uses no rule up: the rule waits for a trace that is written.
        if (app is not null && paused.Contains(app)) return (null, true);
        foreach (var rule in rules.OfType<JsonObject>())
        {
            var remaining = Value<int>(rule, "remaining");
            if (remaining <= 0) continue;
            if (Value<string>(rule, "app") is { } forApp && !forApp.Equals(app, StringComparison.Ordinal)) continue;
            if (Value<string>(rule, "url") is { } url && inbound?.Url.Contains(url, StringComparison.Ordinal) != true) continue;
            var fn = Value<string>(rule, "fn");
            if (fn is not null && !calls(fn)) continue;
            var found = new DetailRule(fn, Value<string>(rule, "detail") is not "spine", Value<double?>(rule, "minMs"));
            rule["remaining"] = remaining - 1;
            if (remaining == 1) rules.Remove(rule);
            Save();
            return (found, false);
        }
        return (null, false);
    }

    static T? Value<T>(JsonObject rule, string key) => rule[key] is JsonValue value && value.TryGetValue<T>(out var found) ? found : default;

    (JsonArray Rules, HashSet<string> Paused) Read()
    {
        try
        {
            var stored = JsonNode.Parse(File.ReadAllBytes(path)) as JsonObject;
            var names = (stored?["paused"] as JsonArray)?.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var name) ? name : null).OfType<string>();
            return (stored?["rules"]?.DeepClone() as JsonArray ?? [], [.. names ?? []]);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return ([], []);
        }
    }

    void Save()
    {
        try
        {
            // Read again first: another process may have paused an app since.
            paused = Read().Paused;
            if (rules.Count == 0 && paused.Count == 0) File.Delete(path);
            else
            {
                var control = new JsonObject { ["rules"] = rules.DeepClone() };
                if (paused.Count > 0) control["paused"] = new JsonArray([.. paused.Select(name => JsonValue.Create(name))]);
                Output.Replace(path, Encoding.UTF8.GetBytes(control.ToJsonString(Indented) + "\n"));
            }
            seen = File.GetLastWriteTimeUtc(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A rule that cannot be counted down still applies to this trace.
        }
    }
}
