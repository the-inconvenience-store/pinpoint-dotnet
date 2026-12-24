namespace Pinpoint.Runtime;

/// <summary>
/// The async context: the call that work started from here belongs to, on whatever thread it runs.
/// Also the token an async method's state machine holds for its own call.
/// </summary>
sealed class Scope(int call, Trace? trace, Request? request)
{
    public readonly int Call = call;
    public readonly Trace? Trace = trace;
    public readonly Request? Request = request;
    /// <summary>How many threads are inside the async method's body: 0 while it is suspended.</summary>
    public int Running;
}
