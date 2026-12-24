namespace Pinpoint.Runtime;

/// <summary>
/// One pass over an iterator (<c>yield</c>), kept in its state machine. The call starts when the first
/// item is asked for and ends with the last, or when the pass is given up.
/// </summary>
sealed class Iteration(int site, object?[] args)
{
    public readonly int Site = site;
    public readonly object?[] Args = args;
    /// <summary>Null until the first item is asked for, and when the call is not recorded.</summary>
    public Scope? Call;
    public bool Started;
    public bool Over;
    public int Items;
}
