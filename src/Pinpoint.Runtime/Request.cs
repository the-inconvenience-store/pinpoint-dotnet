namespace Pinpoint.Runtime;

/// <summary>An incoming request. Its trace is opened by the first woven call made while handling it.</summary>
sealed class Request(Inbound info)
{
    public readonly Inbound Info = info;
    public readonly long Start = Clock.Now;
    public Trace? Trace;
    public bool Done;
    /// <summary>The request itself counts as running in its trace until this is cleared.</summary>
    public bool Held;
}
