namespace Pinpoint.Runtime;

/// <summary>A method in the app's source.</summary>
sealed record Site(string File, int Line, string Name)
{
    /// <summary>The places in the table of the entries that stand for process startup and for a request.</summary>
    public const int Startup = 0, Request = 1;

    /// <summary>
    /// Whether <paramref name="wanted"/> names this method: its exact name, its <c>file:line</c>, or the
    /// name it was derived from (<c>Select</c> for <c>Select→</c>, <c>Build</c> for <c>Build()→</c>).
    /// </summary>
    public bool Matches(string wanted)
    {
        if (Name.Equals(wanted, StringComparison.Ordinal) || $"{File}:{Line}".Equals(wanted, StringComparison.Ordinal)) return true;
        if (!Name.EndsWith('→')) return false;
        var name = Name.AsSpan(0, Name.Length - 1);
        if (name[^1] == ')' && name.IndexOf('(') is > 0 and var open) name = name[..open];
        return name.SequenceEqual(wanted);
    }

    /// <summary>The method as every call to it names it in a trace: <c>"fn":{…}</c>. Made once, when first written.</summary>
    public byte[] Json => json ??= [.. new Utf8Text().Append("\"fn\":{\"file\":"u8).Quote(File).Append(",\"line\":"u8).Append(Line).Append(",\"name\":"u8).Quote(Name).Append('}').Written];

    byte[]? json;

    /// <summary>A constructor or static constructor. No other name the weaver gives has a space in it, except inside a literal.</summary>
    public bool IsCreation { get; } = Name.StartsWith("new ", StringComparison.Ordinal) || Name.StartsWith("static ", StringComparison.Ordinal);
}
