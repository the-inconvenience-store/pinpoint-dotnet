using System.Text;
using System.Text.RegularExpressions;

namespace Pinpoint.Runtime;

/// <summary>
/// The secrets this process was given: values of environment variables and settings whose names say so.
/// They are masked wherever they turn up in a trace, whatever is around them. An app that logs its
/// settings to a server sends them all as text no pattern would recognise.
/// </summary>
public static partial class KnownSecrets
{
    /// <summary>Shorter values are as likely to be found in text that has nothing to do with them.</summary>
    const int MinLength = 8;
    /// <summary>A word this long is taken for a passphrase; a shorter one could be anything.</summary>
    const int MinWord = 16;
    const int TimeoutMs = 1000;

    [GeneratedRegex("pass_?(word|phrase|wd)?$|pwd$|secret|token$|credentials?$|(key|certificate)(_?base64)?$|(password|secret|token|key)_?value$", RegexOptions.ExplicitCapture | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeoutMs)]
    private static partial Regex Telling();

    /// <summary>Settings about a secret: where it comes from, how long it lasts.</summary>
    [GeneratedRegex("(ur[il]|name|id|path|file|type|issuer|audience|endpoint|header|prefix|minutes|seconds|hours|days|lifetime|expiry|enabled|length|publickey|public_key)$", RegexOptions.ExplicitCapture | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeoutMs)]
    private static partial Regex About();

    /// <summary>What a connection string or URL has as its password.</summary>
    [GeneratedRegex(@"(password|pwd|account_?key|shared_?access_?key)\s*=\s*(?<value>'[^']+'|""[^""]+""|[^;]+)|://[^/@\s:]*:(?<value>[^/@\s]+)@", RegexOptions.ExplicitCapture | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeoutMs)]
    private static partial Regex Inside();

    /// <summary>What to look for, longest first. Replaced, never changed.</summary>
    static volatile byte[][] values = [];

    internal static byte[][] Values => values;

    /// <summary>Adds those of <paramref name="settings"/> that are secrets.</summary>
    public static void Add(IEnumerable<KeyValuePair<string, string?>> settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        values = [.. values.Concat(In(settings)).DistinctBy(Encoding.UTF8.GetString, StringComparer.Ordinal).OrderByDescending(v => v.Length)];
    }

    internal static byte[][] In(IEnumerable<KeyValuePair<string, string?>> settings)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, value) in settings)
        {
            if (value is null || value.Length < MinLength) continue;
            if (Telling().IsMatch(name) && !About().IsMatch(name)) Take(value, found);
            foreach (Match match in Inside().Matches(value)) Take(match.Groups["value"].Value.Trim('\'', '"'), found);
        }
        return [.. found.OrderByDescending(v => v.Length).Select(Encoding.UTF8.GetBytes)];
    }

    /// <summary>
    /// A value as it is and as it is written in a JSON string, once and twice over. Encoders differ in how
    /// they write anything but letters and digits, so its longer runs of those are looked for as well.
    /// </summary>
    static void Take(string value, HashSet<string> found)
    {
        if (value.Contains("://", StringComparison.Ordinal)) return;
        Span<string> forms = [value, Escaped(value), Escaped(Escaped(value))];
        foreach (var form in forms) if (IsDistinct(form)) found.Add(form);
        foreach (var run in value.Split(value.Where(c => !char.IsAsciiLetterOrDigit(c)).Distinct().ToArray())) if (IsDistinct(run)) found.Add(run);
    }

    static string Escaped(string value) => Json.Quote(new StringBuilder(), value).ToString()[1..^1];

    /// <summary>Whether finding this in a trace can only mean the secret is there, and not a number or a name that is part of the format.</summary>
    static bool IsDistinct(string value) => value.Length >= MinLength && !value.All(char.IsAsciiDigit) && !value.Contains('\n', StringComparison.Ordinal) && (value.Length >= MinWord || !value.All(char.IsAsciiLetter));
}
