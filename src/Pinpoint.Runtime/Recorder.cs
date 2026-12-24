using System.Collections.Concurrent;
using static Pinpoint.Runtime.SlotFlags;

namespace Pinpoint.Runtime;

/// <summary>
/// Records calls in the trace they belong to and hands finished traces to a writer thread. Values are
/// kept by reference and described when their trace is written, so entering a call costs a slot and
/// the argument array.
/// </summary>
sealed partial class Recorder
{
    /// <summary>Startup ends when nothing new has started for this long, or when the first request arrives.</summary>
    const double StartupQuietMs = 1000;
    /// <summary>Startup also ends this long after the recorder loaded, however busy the process still is.</summary>
    const double StartupMaxMs = 5000;
    /// <summary>A response still open after this long (a stream) no longer holds its trace back.</summary>
    const double HoldMs = 10_000;
    /// <summary>
    /// A background trace this old, in which nothing has started or finished for <see cref="IdleMs"/>, is
    /// written as it is. Otherwise a loop that waits between rounds would keep one trace open for good.
    /// The rounds after that are traces of their own.
    /// </summary>
    const double TraceMaxMs = 5000;
    const double IdleMs = 1000;
    /// <summary>
    /// The same wait while a call is on a thread's stack: it is more likely to be held up by something
    /// slow (a connection, a query) than to be waiting for work.
    /// </summary>
    const double BlockedMs = 5000;
    /// <summary>
    /// The same for a request or a test, which end by themselves and are worth waiting for, and for a
    /// loop that never waits as long as <see cref="IdleMs"/>.
    /// </summary>
    const double TraceLimitMs = 60_000;

    /// <summary>How many calls a trace can have before it is written as it stands.</summary>
    const int MaxCalls = 786_432;
    /// <summary>
    /// How many calls can wait to be written. Above that, threads that go on calling are held up while the
    /// writer catches up, which keeps memory bounded without losing any.
    /// </summary>
    const long MaxWaiting = 1 << 20;

    [ThreadStatic] static ThreadState? threadState;
    static readonly AsyncLocal<Scope?> Context = new();

    sealed class ThreadState
    {
        /// <summary>The trace of the innermost woven call on this thread's stack, and that call.</summary>
        public Trace? Trace;
        public int Call;
        /// <summary>That call is an async method that has completed, though its body has not returned yet.</summary>
        public bool Ended;
        /// <summary>
        /// The async context that call runs in. When the context is another one now, a library has
        /// switched to other work on this stack (an inlined continuation, say) and the context decides.
        /// </summary>
        public Scope? Scope;
    }

    static ThreadState CurrentThread => threadState ??= new ThreadState();

    readonly Config config;
    readonly List<Site> sites;
    readonly TraceStats stats;
    readonly SlotPool pool = new();
    readonly long loaded = Clock.Now;
    readonly ConcurrentDictionary<long, Trace> open = new();
    readonly object startupLock = new();
    long traces;
    volatile bool startupOpen = true;
    Trace? startup;

    /// <summary>Whether what is sent and received is kept.</summary>
    public bool Bodies => config.Bodies;

    public Recorder(Config config, List<Site> sites, TraceStats stats)
    {
        this.config = config;
        this.sites = sites;
        this.stats = stats;
        rules = new RuleSource(config.Out, config.App);
        StartWriter();
    }

    public void Enter(int site, object?[] args, int flags, ref Frame frame)
    {
        var thread = CurrentThread;
        var scope = Context.Value;
        var trace = Find(thread, scope, flags, outlives: false, out var parent, out var joined);
        if (trace is null) return;
        var call = Fill(trace, parent, site, args, Undefined.Value, Entered);
        frame.Trace = trace;
        frame.Call = call;
        frame.Joined = joined;
        frame.PrevTrace = thread.Trace;
        frame.PrevCall = thread.Call;
        frame.PrevScope = thread.Scope;
        frame.PrevEnded = thread.Ended;
        if (parent < 0 || (flags & Tracer.FlagScope) != 0)
        {
            frame.SetScope = true;
            frame.SavedScope = scope;
            Context.Value = scope = new Scope(call, trace, scope?.Request);
        }
        thread.Trace = trace;
        thread.Call = call;
        thread.Scope = scope;
        thread.Ended = false;
    }

    public void Exit(ref Frame frame)
    {
        Restore(ref frame);
        if (frame.SetScope) Context.Value = frame.SavedScope;
        Finish(frame.Trace!, frame.Call, frame.Joined);
    }

    static void Restore(ref Frame frame)
    {
        var thread = CurrentThread;
        thread.Trace = frame.PrevTrace;
        thread.Call = frame.PrevCall;
        thread.Scope = frame.PrevScope;
        thread.Ended = frame.PrevEnded;
    }

    public Scope? EnterAsync(int site, object?[] args, int flags)
    {
        var scope = Context.Value;
        var trace = Find(CurrentThread, scope, flags, outlives: true, out var parent, out _);
        if (trace is null) return null;
        var call = trace.Add();
        var own = new Scope(call, trace, scope?.Request);
        Fill(trace, call, parent, site, args, own, Entered | Async);
        return own;
    }

    public static void Resume(Scope call, ref Frame frame)
    {
        var thread = CurrentThread;
        frame.Trace = call.Trace;
        frame.Call = call.Call;
        frame.SavedScope = call;
        frame.PrevTrace = thread.Trace;
        frame.PrevCall = thread.Call;
        frame.PrevScope = thread.Scope;
        frame.PrevEnded = thread.Ended;
        // Only the first time: the runtime carries it over every await, and puts the caller's back.
        if (!ReferenceEquals(Context.Value, call)) Context.Value = call;
        thread.Trace = call.Trace;
        thread.Call = call.Call;
        thread.Scope = call;
        thread.Ended = false;
        Interlocked.Increment(ref call.Running);
        call.Trace!.LastActivity = Clock.Now;
    }

    public static void Suspend(ref Frame frame)
    {
        Restore(ref frame);
        Interlocked.Decrement(ref frame.SavedScope!.Running);
        frame.Trace!.LastActivity = Clock.Now;
    }

    public void AsyncDone(Scope call, object? value, bool threw)
    {
        var thread = CurrentThread;
        if (ReferenceEquals(thread.Scope, call)) thread.Ended = true;
        ref var slot = ref call.Trace![call.Call];
        slot.Value = value;
        if (threw) slot.Flags |= Threw;
        Finish(call.Trace, call.Call, joined: true);
    }

    /// <summary>
    /// As <see cref="Resume"/>, but the async context stays the caller's: the body of an iterator runs
    /// inside whatever asks it for an item, and gives nothing back to the runtime to restore.
    /// </summary>
    public void Step(Iteration pass, ref Frame frame)
    {
        var scope = Context.Value;
        var thread = CurrentThread;
        if (!pass.Started)
        {
            pass.Started = true;
            pass.Call = EnterAsync(pass.Site, pass.Args, 0);
        }
        if (pass.Call is not { } call || pass.Over) return;
        frame.Trace = call.Trace;
        frame.Call = call.Call;
        frame.SavedScope = call;
        frame.PrevTrace = thread.Trace;
        frame.PrevCall = thread.Call;
        frame.PrevScope = thread.Scope;
        frame.PrevEnded = thread.Ended;
        thread.Trace = call.Trace;
        thread.Call = call.Call;
        thread.Scope = scope;
        thread.Ended = false;
        Interlocked.Increment(ref call.Running);
    }

    public void End(Iteration pass, object? value, bool threw)
    {
        pass.Over = true;
        var call = pass.Call!;
        var thread = CurrentThread;
        if (ReferenceEquals(thread.Trace, call.Trace) && thread.Call == call.Call) thread.Ended = true;
        AsyncDone(call, value, threw);
    }

    public static void SetValue(ref Frame frame, object? value) => frame.Trace![frame.Call].Value = value;

    public static void SetError(ref Frame frame, object? error)
    {
        ref var slot = ref frame.Trace![frame.Call];
        slot.Value = error;
        slot.Flags |= Threw;
    }

    void Finish(Trace trace, int call, bool joined)
    {
        var now = Clock.Now;
        ref var slot = ref trace[call];
        slot.End = now;
        Volatile.Write(ref slot.Flags, slot.Flags | Done);
        trace.LastActivity = now;
        if (joined && trace.Leave()) Enqueue(trace);
    }

    /// <summary>
    /// The trace a new call belongs to and the call it is under, which is -1 for the root of a new trace.
    /// Null when it is not to be recorded. A call that ends before the one it is inside does not have to
    /// be counted as running (<paramref name="joined"/>): that one already is.
    /// </summary>
    Trace? Find(ThreadState thread, Scope? scope, int flags, bool outlives, out int parent, out bool joined)
    {
        parent = -1;
        joined = true;
        Trace? trace;
        if (thread.Trace is { } current && ReferenceEquals(thread.Scope, scope))
        {
            trace = current;
            parent = thread.Call;
            if (trace.Count >= MaxCalls) Outgrow(trace);
            if (!outlives && !thread.Ended && !trace.IsClosed)
            {
                joined = false;
                return trace;
            }
        }
        else
        {
            trace = scope?.Trace;
            if (trace is not null)
            {
                parent = scope!.Call;
                if (trace.Count >= MaxCalls) Outgrow(trace);
            }
        }
        if (trace is not null)
        {
            if (trace.TryJoin()) return trace;
            if (trace.Outgrown && ReferenceEquals(trace, thread.Trace)) return null;
            // Work that outlives the trace it was set up in (a timer, a queue consumer) is new work.
            Interlocked.Increment(ref stats.Late);
        }
        return Elsewhere(scope, flags, out parent);
    }

    /// <summary>A trace for a call that nothing recorded is calling: the request's, startup's or its own.</summary>
    Trace Elsewhere(Scope? scope, int flags, out int parent)
    {
        parent = 0;
        if (scope?.Request is { } request && JoinRequest(request) is { } handling) return handling;
        if (startupOpen)
        {
            if ((flags & Tracer.FlagTest) != 0) CloseStartup();
            else if (JoinStartup() is { } starting) return starting;
        }
        parent = -1;
        var trace = OpenTrace(null);
        trace.IsTest = (flags & Tracer.FlagTest) != 0;
        return trace;
    }

    /// <summary>A new trace with one running call: its root, which the caller fills in.</summary>
    Trace OpenTrace(Inbound? inbound)
    {
        if (pool.Rented >= MaxWaiting) AwaitWriter();
        var trace = new Trace(Interlocked.Increment(ref traces), inbound, pool);
        trace.TryJoin();
        Interlocked.Increment(ref stats.Roots);
        open[trace.Number] = trace;
        return trace;
    }

    int Fill(Trace trace, int parent, int site, object?[] args, object? value, int flags)
    {
        var call = trace.Add();
        Fill(trace, call, parent, site, args, value, flags);
        return call;
    }

    void Fill(Trace trace, int call, int parent, int site, object?[] args, object? value, int flags)
    {
        if (call % SlotPool.ChunkSize == SlotPool.FirstSize && pool.Rented >= MaxWaiting) AwaitWriter();
        ref var slot = ref trace[call];
        slot.Args = args;
        slot.Value = value;
        slot.Parent = parent;
        slot.Site = site;
        slot.Start = trace.LastActivity = Clock.Now;
        Volatile.Write(ref slot.Flags, flags);
    }

    Trace? JoinRequest(Request request)
    {
        lock (request)
        {
            if (request.Done && request.Trace is null) return null;
            if (request.Trace is null)
            {
                request.Trace = OpenTrace(request.Info);
                request.Held = true;
                Fill(request.Trace, -1, Site.Request, [], Undefined.Value, Entered);
                request.Trace[0].Start = request.Start;
                lock (held) held.Add(request);
            }
            return !request.Done && request.Trace.TryJoin() ? request.Trace : null;
        }
    }

    Trace? JoinStartup()
    {
        lock (startupLock)
        {
            if (!startupOpen) return null;
            if (startup is null)
            {
                startup = OpenTrace(null);
                startup.Startup = true;
                Fill(startup, -1, Site.Startup, [], Undefined.Value, Entered);
            }
            return startup.TryJoin() ? startup : null;
        }
    }

    void CloseStartup()
    {
        lock (startupLock)
        {
            if (!startupOpen) return;
            startupOpen = false;
            if (startup is not null) Finish(startup, 0, joined: true);
        }
    }

    public Request BeginInbound(string method, string url)
    {
        CloseStartup();
        var request = new Request(new Inbound(method, url));
        Context.Value = new Scope(0, null, request);
        return request;
    }

    public void EndInbound(Request request, int? status)
    {
        lock (request)
        {
            if (request.Done) return;
            request.Done = true;
            if (request.Trace is { } trace) trace.Status = status;
            LetGo(request);
        }
    }

    /// <summary>Stops the request holding its trace back.</summary>
    void LetGo(Request request)
    {
        lock (request)
        {
            if (!request.Held) return;
            request.Held = false;
            Finish(request.Trace!, 0, joined: true);
        }
    }

    /// <summary>Attaches an outgoing request to the call that is making it.</summary>
    public bool AddEdge(Edge edge)
    {
        var scope = Context.Value;
        var thread = threadState;
        var (call, trace) = thread is { Trace: not null } && ReferenceEquals(thread.Scope, scope) ? (thread.Call, thread.Trace) : (scope?.Call ?? 0, scope?.Trace);
        if (trace is null || trace.IsClosed)
        {
            Interlocked.Increment(ref stats.OrphanEdges);
            return false;
        }
        trace.AddEdge(call, edge);
        return true;
    }
}
