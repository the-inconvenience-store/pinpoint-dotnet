using System.Text.Json;
using System.Text.RegularExpressions;

namespace Pinpoint.StartupHook;

static partial class JsonRpc
{
    const int MaxMethods = 4;

    [GeneratedRegex("\"method\"\\s*:\\s*\"(?<name>[^\"]+)\"", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex MethodText();

    /// <summary>The method a JSON-RPC request body names, or the methods of a batch.</summary>
    public static string? Method(string? body)
    {
        if (body is not ['{' or '[', ..] || !body.Contains("\"jsonrpc\"", StringComparison.Ordinal)) return null;
        try
        {
            using var json = JsonDocument.Parse(body);
            JsonElement[] calls = json.RootElement.ValueKind == JsonValueKind.Array ? [.. json.RootElement.EnumerateArray()] : [json.RootElement];
            var methods = calls.Select(c => c.ValueKind == JsonValueKind.Object && c.TryGetProperty("method", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null).ToList();
            if (methods.Count == 0 || methods.Exists(m => m is null)) return null;
            var unique = methods.Distinct(StringComparer.Ordinal).ToList();
            return string.Join(',', unique.Take(MaxMethods)) + (unique.Count > MaxMethods ? ",…" : "");
        }
        catch (JsonException)
        {
            // A body that was cut is not valid JSON; the method is near its start.
            return MethodText().Match(body) is { Success: true } found ? found.Groups["name"].Value : null;
        }
    }
}
