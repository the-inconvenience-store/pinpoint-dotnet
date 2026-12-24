using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Mono.Cecil;

namespace Pinpoint.Weaver;

/// <summary>
/// The line a method is declared on. Symbols only give the line its code starts on, which in a release
/// build is the first statement; the declaration is looked for in the source just above that.
/// </summary>
sealed partial class Declarations
{
    const int MaxDistance = 40;

    /// <summary>A type or modifier before the name, and no call, assignment or statement keyword.</summary>
    [GeneratedRegex(@"^\s*(?!return\b|await\b|throw\b|yield\b|else\b|new\b|in\b|case\b)[^=;/""]*[\w>\]?)*&]\s+([\w.<>,\s]+\.)?$", RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex BeforeName();

    [GeneratedRegex(@"^\s*(<[^()]*>)?\s*\(", RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex AfterName();

    readonly ConcurrentDictionary<string, string[]> files = new(StringComparer.Ordinal);

    public int LineOf(string source, MethodDefinition method, int codeLine)
    {
        var name = method.Name;
        if (name.StartsWith('<'))
        {
            var local = name.IndexOf(">g__", StringComparison.Ordinal);
            // A lambda has no declaration: its code starts where it is written.
            if (local < 0) return codeLine;
            name = name[(local + 4)..].Split('|')[0];
        }
        // An accessor is declared where its code is, as far as anyone looking for it is concerned.
        if (method.IsGetter || method.IsSetter) return codeLine;
        name = method.IsConstructor ? method.DeclaringType.Name.Split('`')[0] : name[(name.LastIndexOf('.') + 1)..];
        var lines = files.GetOrAdd(source, static path => File.Exists(path) ? File.ReadAllLines(path) : []);
        for (var line = Math.Min(codeLine, lines.Length); line > 0 && line > codeLine - MaxDistance; line--)
            if (Declares(lines[line - 1], name)) return line;
        return codeLine;
    }

    static bool Declares(ReadOnlySpan<char> line, string name)
    {
        for (var from = 0; line[from..].IndexOf(name, StringComparison.Ordinal) is >= 0 and var found; from += found + 1)
            if (AfterName().IsMatch(line[(from + found + name.Length)..]) && BeforeName().IsMatch(line[..(from + found)])) return true;
        return false;
    }
}
