using System.Text;

namespace Pinpoint.Runtime;

/// <summary>
/// The secrets this process was given: values of environment variables and settings whose names say so.
/// They are masked wherever they turn up in a trace, whatever is around them. An app that logs its
/// settings to a server sends them all as text no pattern would recognise.
/// </summary>
public static class KnownSecrets
{
    /// <summary>Shorter values are as likely to be found in text that has nothing to do with them.</summary>
    const int MinLength = 8;
    /// <summary>A word this long is taken for a passphrase; a shorter one could be anything.</summary>
    const int MinWord = 16;

    /// <summary>How the name of a secret ends, once underscores and dashes are left out of it.</summary>
    static readonly string[] Endings = ["password", "passphrase", "passwd", "pwd", "secret", "token", "credential", "credentials", "key", "keybase64", "certificate", "certificatebase64", "secretvalue", "keyvalue", "tokenvalue"];

    /// <summary>What to look for, longest first. Replaced, never changed.</summary>
    static volatile byte[][] values = [];

    internal static byte[][] Values => values;

    /// <summary>Adds those of <paramref name="settings"/> that are secrets.</summary>
    public static void Add(IEnumerable<KeyValuePair<string, string?>> settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var known in values) found.Add(Encoding.UTF8.GetString(known));
        foreach (var (name, value) in settings) Look(name, value, found);
        if (found.Count > values.Length) values = Ordered(found);
    }

    internal static byte[][] In(IEnumerable<KeyValuePair<string, string?>> settings)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, value) in settings) Look(name, value, found);
        return Ordered(found);
    }

    static byte[][] Ordered(HashSet<string> found)
    {
        var ordered = new byte[found.Count][];
        var i = 0;
        foreach (var value in found) ordered[i++] = Encoding.UTF8.GetBytes(value);
        Array.Sort(ordered, static (a, b) => b.Length - a.Length);
        return ordered;
    }

    /// <summary>
    /// Runs as every process starts, whether it has secrets or not, so without regular expressions:
    /// loading those takes longer than everything else the recorder does before the app begins.
    /// </summary>
    static void Look(string name, string? value, HashSet<string> found)
    {
        if (value is null || value.Length < MinLength) return;
        if (IsTelling(name)) Take(value, found);
        // A connection string's own settings, and the password in a URL.
        if (value.Contains('=', StringComparison.Ordinal))
        {
            foreach (var setting in value.Split(value.Contains(';', StringComparison.Ordinal) ? ';' : ','))
            {
                var equals = setting.IndexOf('=', StringComparison.Ordinal);
                if (equals > 0 && IsTelling(setting[..equals].TrimEnd())) Take(setting[(equals + 1)..].Trim().Trim('\'', '"'), found);
            }
        }
        var scheme = value.IndexOf("://", StringComparison.Ordinal);
        if (scheme < 0) return;
        var user = value.AsSpan(scheme + "://".Length);
        user = user[..Math.Max(0, user.IndexOf('@'))];
        if (!user.Contains('/') && user.IndexOf(':') is >= 0 and var colon) Take(user[(colon + 1)..].ToString(), found);
    }

    static bool IsTelling(string name)
    {
        name = name.Replace("_", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal);
        if (name.EndsWith("publickey", StringComparison.OrdinalIgnoreCase)) return false;
        foreach (var ending in Endings) if (name.EndsWith(ending, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>
    /// A value as it is and as it is written in a JSON string, once and twice over. Encoders differ in how
    /// they write anything but letters and digits, so its longer runs of those are looked for as well.
    /// </summary>
    static void Take(string value, HashSet<string> found)
    {
        if (value.Contains("://", StringComparison.Ordinal)) return;
        var escaped = Escaped(value);
        Keep(value, found);
        Keep(escaped, found);
        Keep(Escaped(escaped), found);
        for (var from = 0; from < value.Length; from++)
        {
            var to = from;
            while (to < value.Length && char.IsAsciiLetterOrDigit(value[to])) to++;
            Keep(value[from..to], found);
            from = to;
        }
    }

    static void Keep(string value, HashSet<string> found)
    {
        if (IsDistinct(value)) found.Add(value);
    }

    static string Escaped(string value) => Json.Quote(new StringBuilder(), value).ToString()[1..^1];

    /// <summary>Whether finding this in a trace can only mean the secret is there, and not a number or a name that is part of the format.</summary>
    static bool IsDistinct(string value)
    {
        if (value.Length < MinLength || value.Contains('\n', StringComparison.Ordinal)) return false;
        var span = value.AsSpan();
        return span.ContainsAnyExceptInRange('0', '9') && (value.Length >= MinWord || !IsWord(span));
    }

    static bool IsWord(ReadOnlySpan<char> value)
    {
        foreach (var ch in value) if (!char.IsAsciiLetter(ch)) return false;
        return true;
    }
}
