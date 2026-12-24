using System.Collections.Concurrent;
using static Pinpoint.Runtime.SlotFlags;

namespace Pinpoint.Runtime;

/// <summary>
/// Records calls into a fixed ring of slots and hands finished traces to a writer thread. Values are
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

    [ThreadStatic] static ThreadState? threadState;
    static readonly AsyncLocal<Scope?> Context = new();

    sealed class ThreadState
    {
        /// <summary>The innermost woven call on this thread's stack.</summary>
        public long Call;
        public Trace? Trace;
        /// <summary>
        /// The async context that call runs in. When the context is another one now, a library has
        /// switched to other work on this stack (an inlined continuation, say) and the context decides.
        /// </summary>
        public Scope? Scope;
    }

    readonly Config config;
    readonly List<Site> sites;
    readonly TraceStats stats;
    readonly long capacity;
    readonly long mask;
    /// <summary>How many calls after its root a trace is written early, to leave the writer time before its slots are reused.</summary>
    readonly long limit;
    readonly Slot[] slots;
    readonly long loaded = Clock.Now;
    readonly ConcurrentDictionary<long, Trace> open = new();
    readonly object startupLock = new();
    long seq;
    volatile bool startupOpen = true;
    Trace? startup;

    /// <summary>Whether what is sent and received is kept.</summary>
    public bool Bodies => config.Bodies;

    public Recorder(Config config, List<Site> sites, TraceStats stats)
    {
        this.config = config;
        this.sites = sites;
        this.stats = stats;
        capacity = 1L << config.CapBits;
        mask = capacity - 1;
        limit = capacity / 4 * 3;
        slots = new Slot[capacity];
        rules = new RuleSource(config.Out, config.App);
        StartWriter();
    }

    public void Enter(int site, object?[] args, int flags, ref Frame frame)
    {
        var thread = threadState ??= new ThreadState();
        var scope = Context.Value;
        var id = Open(site, args, 0, flags, thread, scope, out var trace, out var isRoot);
        if (id == 0) return;
        frame.Id = id;
        frame.Trace = trace;
        frame.PrevCall = thread.Call;
        frame.PrevTrace = thread.Trace;
        frame.PrevScope = thread.Scope;
        if (isRoot || (flags & Tracer.FlagScope) != 0)
        {
            frame.SetScope = true;
            frame.SavedScope = scope;
            Context.Value = scope = new Scope(id, trace, scope?.Request);
        }
        thread.Call = id;
        thread.Trace = trace;
        thread.Scope = scope;
    }

    public void Exit(ref Frame frame)
    {
        var thread = threadState ??= new ThreadState();
        thread.Call = frame.PrevCall;
        thread.Trace = frame.PrevTrace;
        thread.Scope = frame.PrevScope;
        if (frame.SetScope) Context.Value = frame.SavedScope;
        Finish(frame.Id, frame.Trace!);
    }

    public Scope? EnterAsync(int site, object?[] args, int flags)
    {
        var scope = Context.Value;
        var id = Open(site, args, Async, flags, threadState ??= new ThreadState(), scope, out var trace, out _);
        return id == 0 ? null : new Scope(id, trace, scope?.Request);
    }

    public void Resume(Scope call, ref Frame frame)
    {
        var thread = threadState ??= new ThreadState();
        frame.Id = call.Call;
        frame.Trace = call.Trace;
        frame.PrevCall = thread.Call;
        frame.PrevTrace = thread.Trace;
        frame.PrevScope = thread.Scope;
        // Only the first time: the runtime carries it over every await, and puts the caller's back.
        if (!ReferenceEquals(Context.Value, call)) Context.Value = call;
        thread.Call = call.Call;
        thread.Trace = call.Trace;
        thread.Scope = call;
        ref var slot = ref slots[call.Call & mask];
        if (slot.Id == call.Call) Interlocked.Increment(ref slot.Running);
        call.Trace!.LastActivity = Clock.Now;
    }

    public void Suspend(ref Frame frame)
    {
        var thread = threadState ??= new ThreadState();
        thread.Call = frame.PrevCall;
        thread.Trace = frame.PrevTrace;
        thread.Scope = frame.PrevScope;
        ref var slot = ref slots[frame.Id & mask];
        if (slot.Id == frame.Id) Interlocked.Decrement(ref slot.Running);
        frame.Trace!.LastActivity = Clock.Now;
    }

    public void AsyncDone(Scope call, object? value, bool threw)
    {
        if (threw) SetError(call.Call, value);
        else SetValue(call.Call, value);
        Finish(call.Call, call.Trace!);
    }

    public void SetValue(long id, object? value)
    {
        ref var slot = ref slots[id & mask];
        if (slot.Id == id) slot.Value = value;
    }

    public void SetError(long id, object? error)
    {
        ref var slot = ref slots[id & mask];
        if (slot.Id != id) return;
        slot.Value = error;
        slot.Flags |= Threw;
    }

    void Finish(long id, Trace trace)
    {
        var now = Clock.Now;
        ref var slot = ref slots[id & mask];
        if (slot.Id == id)
        {
            slot.End = now;
            slot.Flags |= Done;
        }
        trace.LastActivity = now;
        if (trace.Leave()) Enqueue(trace);
    }

    /// <summary>
    /// Records a new call under whatever called it, or as the root of a new trace. Returns 0 when it is
    /// not to be recorded.
    /// </summary>
    long Open(int site, object?[] args, int slotFlags, int flags, ThreadState thread, Scope? scope, out Trace? trace, out bool isRoot)
    {
        long parent = 0;
        Trace? joined = null;
        if (thread.Call != 0 && ReferenceEquals(thread.Scope, scope))
        {
            parent = thread.Call;
            joined = thread.Trace;
        }
        else if (scope is not null)
        {
            parent = scope.Call;
            joined = scope.Trace;
        }
        if (joined is not null && !Join(joined))
        {
            if (joined.Outgrown && ReferenceEquals(joined, thread.Trace))
            {
                trace = null;
                isRoot = false;
                return 0;
            }
            // Work that outlives the trace it was set up in (a timer, a queue consumer) is new work.
            joined = null;
            Interlocked.Increment(ref stats.Late);
        }
        if (joined is null && scope?.Request is { } request) joined = JoinRequest(request, out parent);
        if (joined is null && startupOpen)
        {
            if ((flags & Tracer.FlagTest) != 0) CloseStartup();
            else joined = JoinStartup(out parent);
        }
        isRoot = joined is null;
        var id = Interlocked.Increment(ref seq);
        if (joined is null)
        {
            parent = 0;
            joined = OpenTrace(id, null);
            joined.IsTest = (flags & Tracer.FlagTest) != 0;
        }
        trace = joined;
        Fill(id, parent, site, args, slotFlags, trace);
        return id;
    }

    bool Join(Trace trace)
    {
        if (Volatile.Read(ref seq) - trace.Root >= limit) Outgrow(trace);
        return trace.TryJoin();
    }

    /// <summary>A new trace with one running call: its root.</summary>
    Trace OpenTrace(long root, Inbound? inbound)
    {
        var trace = new Trace(root, inbound);
        trace.TryJoin();
        Interlocked.Increment(ref stats.Roots);
        open[root] = trace;
        return trace;
    }

    void Fill(long id, long parent, int site, object?[] args, int flags, Trace trace)
    {
        ref var slot = ref slots[id & mask];
        if (slot.Id != 0 && (slot.Flags & (Done | Written)) == 0) Interlocked.Increment(ref stats.Overwritten);
        slot.Id = id;
        slot.Parent = parent;
        slot.Args = args;
        slot.Value = Undefined.Value;
        slot.Site = site;
        slot.Flags = flags;
        slot.Running = 0;
        slot.Hidden = 0;
        slot.End = 0;
        slot.Start = trace.LastActivity = Clock.Now;
        slot.PrevInTrace = -1;
        trace.Count++;
        // A parent is linked before its children can be, so walking back from the tail meets every
        // call after all the calls under it.
        Volatile.Write(ref slot.PrevInTrace, Interlocked.Exchange(ref trace.Tail, id));
    }

    Trace? JoinRequest(Request request, out long parent)
    {
        lock (request)
        {
            parent = 0;
            if (request.Done && request.Trace is null) return null;
            if (request.Trace is null)
            {
                var id = Interlocked.Increment(ref seq);
                request.Trace = OpenTrace(id, request.Info);
                request.Held = true;
                Fill(id, 0, Site.Request, [], 0, request.Trace);
                slots[id & mask].Start = request.Start;
                lock (held) held.Add(request);
            }
            if (request.Done || !request.Trace.TryJoin()) return null;
            parent = request.Trace.Root;
            return request.Trace;
        }
    }

    Trace? JoinStartup(out long parent)
    {
        lock (startupLock)
        {
            parent = 0;
            if (!startupOpen) return null;
            if (startup is null)
            {
                var id = Interlocked.Increment(ref seq);
                startup = OpenTrace(id, null);
                startup.Startup = true;
                Fill(id, 0, Site.Startup, [], 0, startup);
            }
            if (!startup.TryJoin()) return null;
            parent = startup.Root;
            return startup;
        }
    }

    void CloseStartup()
    {
        lock (startupLock)
        {
            if (!startupOpen) return;
            startupOpen = false;
            if (startup is not null) Finish(startup.Root, startup);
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
            Finish(request.Trace!.Root, request.Trace);
        }
    }

    /// <summary>Attaches an outgoing request to the call that is making it.</summary>
    public bool AddEdge(Edge edge)
    {
        var scope = Context.Value;
        var thread = threadState;
        var (call, trace) = thread is { Call: not 0 } && ReferenceEquals(thread.Scope, scope) ? (thread.Call, thread.Trace) : (scope?.Call ?? 0, scope?.Trace);
        if (trace is null || trace.IsClosed)
        {
            Interlocked.Increment(ref stats.OrphanEdges);
            return false;
        }
        trace.AddEdge(call, edge);
        return true;
    }
}
