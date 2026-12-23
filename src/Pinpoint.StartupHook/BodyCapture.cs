using System.Buffers;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text;

namespace Pinpoint.StartupHook;

/// <summary>The first 64 KB of a body, copied as it passes by. The app's stream is never read ahead of the app.</summary>
sealed class BodyCapture(HttpContentHeaders headers)
{
    const int Limit = 64 * 1024;

    readonly string encoding = string.Join(',', headers.ContentEncoding);
    readonly object gate = new();
    readonly string? type = headers.ContentType?.MediaType;
    readonly ArrayBufferWriter<byte> kept = new();
    long total;

    public void Add(ReadOnlySpan<byte> bytes)
    {
        lock (gate)
        {
            total += bytes.Length;
            kept.Write(bytes[..Math.Min(bytes.Length, Limit - kept.WrittenCount)]);
        }
    }

    public string? Text()
    {
        lock (gate)
        {
            if (total == 0) return null;
            if (IsBinary(type)) return $"({total} bytes, {type})";
            using var source = Decoder(new MemoryStream(kept.WrittenSpan.ToArray(), writable: false));
            if (source is null) return $"({total} bytes, {encoding})";
            var bytes = new byte[Limit + 1];
            int count;
            try
            {
                count = Decode(source, bytes);
            }
            catch (InvalidDataException)
            {
                return $"({total} bytes, {encoding}, could not be read)";
            }
            var cut = count > Limit || total > kept.WrittenCount;
            // Decoder, not Encoding: it leaves out a character the limit cut in half.
            var chars = new char[Limit + 1];
            var length = Encoding.UTF8.GetDecoder().GetChars(bytes, 0, Math.Min(count, Limit), chars, 0, flush: !cut);
            return cut ? $"{chars.AsSpan(0, length)}…" : new string(chars, 0, length);
        }
    }

    /// <summary>A stream that undoes the body's encoding, or null for one there is no decoder for.</summary>
    Stream? Decoder(Stream from) => encoding.ToUpperInvariant() switch
    {
        "" or "IDENTITY" => from,
        "GZIP" or "X-GZIP" => new GZipStream(from, CompressionMode.Decompress),
        "DEFLATE" => new ZLibStream(from, CompressionMode.Decompress),
        "BR" => new BrotliStream(from, CompressionMode.Decompress),
        _ => null,
    };

    int Decode(Stream source, byte[] into)
    {
        var count = 0;
        try
        {
            while (count < into.Length && source.Read(into, count, into.Length - count) is > 0 and var read) count += read;
        }
        catch (Exception error) when (count > 0 && total > kept.WrittenCount && error is InvalidDataException or InvalidOperationException)
        {
            // Compressed data that was cut at the limit: what came out before the cut is good.
        }
        return count;
    }

    static bool IsBinary(string? type) =>
        type is not null && (type.StartsWith("image/", StringComparison.OrdinalIgnoreCase) && !type.EndsWith("+xml", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("video/", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("font/", StringComparison.OrdinalIgnoreCase)
            || type is "application/octet-stream" or "application/pdf" or "application/zip" or "application/gzip" or "application/grpc" or "application/x-protobuf");
}
