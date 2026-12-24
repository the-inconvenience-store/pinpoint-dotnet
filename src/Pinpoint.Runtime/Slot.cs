namespace Pinpoint.Runtime;

/// <summary>One recorded call. Its place in its trace is the order it was entered in, so a parent comes before its children.</summary>
struct Slot
{
    public object?[]? Args;
    /// <summary>The returned or thrown value. While an async method runs, its <see cref="Scope"/>.</summary>
    public object? Value;
    public long Start;
    public long End;
    public int Parent;
    public int Site;
    /// <summary>Set by the app's threads; 0 until the rest of the slot has been filled in.</summary>
    public int Flags;

    // The rest belongs to the thread that writes the trace.
    public int Marks;
    /// <summary>Calls under this one that are not kept.</summary>
    public int Hidden;
    /// <summary>For a kept call, its place among the kept calls.</summary>
    public int Node;
}
