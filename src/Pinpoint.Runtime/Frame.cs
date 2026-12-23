using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;

namespace Pinpoint.Runtime;

/// <summary>What one woven call needs to undo when it leaves its thread. Lives on the stack.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
[SuppressMessage("Performance", "CA1815:Override equals and operator equals on value types", Justification = "Never compared: woven code only passes it by reference.")]
public struct Frame
{
    internal long Id;
    internal Trace? Trace;
    internal long PrevCall;
    internal Trace? PrevTrace;
    internal Scope? PrevScope;
    internal Scope? SavedScope;
    internal bool SetScope;
}
