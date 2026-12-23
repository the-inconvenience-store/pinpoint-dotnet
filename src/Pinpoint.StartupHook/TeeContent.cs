using System.Net;

namespace Pinpoint.StartupHook;

/// <summary>Stands in for a request's or response's content and copies the bytes that pass through it.</summary>
sealed class TeeContent : HttpContent
{
    readonly HttpContent inner;
    readonly BodyCapture capture;
    readonly Action finished;

    public TeeContent(HttpContent inner, BodyCapture capture, Action finished)
    {
        this.inner = inner;
        this.capture = capture;
        this.finished = finished;
        foreach (var (name, values) in inner.Headers.NonValidated) Headers.TryAddWithoutValidation(name, values);
    }

    protected override bool TryComputeLength(out long length)
    {
        length = inner.Headers.ContentLength ?? 0;
        return inner.Headers.ContentLength is not null;
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        var tee = new TeeStream(stream, capture, finished);
        await using (tee.ConfigureAwait(false)) await inner.CopyToAsync(tee, context, cancellationToken).ConfigureAwait(false);
        finished();
    }

    protected override void SerializeToStream(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        using (var tee = new TeeStream(stream, capture, finished)) inner.CopyTo(tee, context, cancellationToken);
        finished();
    }

    protected override Task<Stream> CreateContentReadStreamAsync() => CreateContentReadStreamAsync(CancellationToken.None);

    protected override async Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) =>
        new TeeStream(await inner.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), capture, finished);

    protected override Stream CreateContentReadStream(CancellationToken cancellationToken) => new TeeStream(inner.ReadAsStream(cancellationToken), capture, finished);

    protected override void Dispose(bool disposing)
    {
        if (disposing) inner.Dispose();
        base.Dispose(disposing);
    }
}
