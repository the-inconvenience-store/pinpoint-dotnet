namespace Pinpoint.Runtime;

/// <summary>One recorded call. Slots are reused once the ring has wrapped.</summary>
struct Slot
{
    public long Id;
    public long Parent;
    /// <summary>The call entered just before this one in the same trace; -1 while it is being linked.</summary>
    public long PrevInTrace;
    public long Start;
    public long End;
    public object?[]? Args;
    /// <summary>The returned or thrown value.</summary>
    public object? Value;
    public int Site;
    public int Flags;
    /// <summary>How many threads are inside the async method's body: 0 while it is suspended.</summary>
    public int Running;
    /// <summary>While a trace is written: calls under this one that are not kept.</summary>
    public int Hidden;
}
