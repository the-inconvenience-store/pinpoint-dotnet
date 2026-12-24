using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Unicode;

namespace Pinpoint.Runtime;

/// <summary>Text built as the UTF-8 it is written as, in memory that is used again.</summary>
sealed class Utf8Text
{
    const int MostBytesPerChar = 3;
    /// <summary>So many bytes of a value in a row are that value, even when the rest was cut off.</summary>
    const int EnoughToTell = 12;
    /// <summary>What an unusually large trace needed is not kept for the next one.</summary>
    const int MaxKept = 4 << 20;
    static readonly SearchValues<char> Escaped = SearchValues.Create([.. Enumerable.Range(0, ' ').Select(i => (char)i), '"', '\\']);

    byte[] buffer = new byte[4096];

    public int Length { get; private set; }
    public ReadOnlySpan<byte> Written => buffer.AsSpan(0, Length);

    Span<byte> Room(int bytes)
    {
        if (buffer.Length - Length < bytes) Array.Resize(ref buffer, (int)Math.Min(Array.MaxLength, Math.Max(buffer.Length * 2L, (long)Length + bytes)));
        return buffer.AsSpan(Length);
    }

    /// <summary>Takes back what was written after <paramref name="length"/>.</summary>
    public void Cut(int length)
    {
        Length = length;
        if (length == 0 && buffer.Length > MaxKept) buffer = new byte[4096];
    }

    public Utf8Text Append(char ascii)
    {
        Room(1)[0] = (byte)ascii;
        Length++;
        return this;
    }

    public Utf8Text Append(ReadOnlySpan<byte> utf8)
    {
        utf8.CopyTo(Room(utf8.Length));
        Length += utf8.Length;
        return this;
    }

    public Utf8Text Append(long number)
    {
        number.TryFormat(Room(20), out var wrote, provider: CultureInfo.InvariantCulture);
        Length += wrote;
        return this;
    }

    public Utf8Text Append(DateTime utc)
    {
        utc.TryFormat(Room(32), out var wrote, "yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        Length += wrote;
        return this;
    }

    /// <summary>A time in milliseconds, which is rounded to hundredths already.</summary>
    public Utf8Text AppendMs(double ms)
    {
        var hundredths = (long)Math.Round(ms * 100);
        if (hundredths < 0)
        {
            Append('-');
            hundredths = -hundredths;
        }
        Append(hundredths / 100);
        var (tenth, hundredth) = Math.DivRem(hundredths % 100, 10);
        if (tenth + hundredth > 0) Append('.').Append(tenth);
        return hundredth > 0 ? Append(hundredth) : this;
    }

    /// <summary>A JSON string, with only what must be escaped escaped.</summary>
    public Utf8Text Quote(ReadOnlySpan<char> text)
    {
        Append('"');
        while (text.Length > 0)
        {
            var plain = text.IndexOfAny(Escaped);
            var run = plain < 0 ? text : text[..plain];
            while (run.Length > 0)
            {
                var status = Utf8.FromUtf16(run, Room(run.Length * MostBytesPerChar), out var read, out var wrote, replaceInvalidSequences: false);
                Length += wrote;
                run = run[read..];
                if (status == OperationStatus.Done) break;
                // Half of a surrogate pair, where a string was cut in the middle of one.
                Escape(run[0]);
                run = run[1..];
            }
            if (plain < 0) break;
            Escape(text[plain]);
            text = text[(plain + 1)..];
        }
        return Append('"');
    }

    /// <summary>
    /// Replaces <paramref name="values"/> in what was written after <paramref name="from"/>, also where one
    /// was cut short. An escape is replaced whole or not at all, or the line would no longer be JSON.
    /// </summary>
    public Utf8Text Mask(int from, byte[][] values)
    {
        foreach (var value in values)
        {
            var start = value.AsSpan(0, Math.Min(EnoughToTell, value.Length));
            for (var at = from; Written[at..].IndexOf(start) is >= 0 and var found;)
            {
                at += found;
                var length = Written[at..].CommonPrefixLength(value);
                if (EndsInEscape(Written[from..at]) || (length < value.Length && value.AsSpan().Contains((byte)'\\'))) at++;
                else
                {
                    Replace(at, length, "<masked>"u8);
                    at += Secrets.Masked.Length;
                }
            }
        }
        return this;
    }

    static bool EndsInEscape(ReadOnlySpan<byte> text) => (text.Length - 1 - text.LastIndexOfAnyExcept((byte)'\\')) % 2 == 1;

    void Replace(int at, int length, ReadOnlySpan<byte> with)
    {
        var rest = Length - at - length;
        if (with.Length > length) Room(with.Length - length);
        buffer.AsSpan(at + length, rest).CopyTo(buffer.AsSpan(at + with.Length));
        with.CopyTo(buffer.AsSpan(at));
        Length = at + with.Length + rest;
    }

    void Escape(char ch) => Length += Encoding.ASCII.GetBytes(Json.Escape(ch)!, Room(6));
}
