using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;

namespace Pinpoint.Runtime;

/// <summary>What one woven call needs to undo when it leaves its thread. Lives on the stack.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
[SuppressMessage("Performance", "CA1815:Override equals and operator equals on value types", Justification = "Never compared: woven code only passes it by reference.")]
public struct Frame
{
    /// <summary>The trace the call is in; null when it is not recorded.</summary>
    internal Trace? Trace;
    internal Trace? PrevTrace;
    internal Scope? PrevScope;
    /// <summary>For a call that set the async context, what it was before; for an async method's body, its own.</summary>
    internal Scope? SavedScope;
    internal int Call;
    internal int PrevCall;
    internal bool PrevEnded;
    internal bool SetScope;
    /// <summary>Whether the call counts as running in its trace, rather than being covered by the one it is inside.</summary>
    internal bool Joined;
}
