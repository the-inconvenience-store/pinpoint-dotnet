using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using static Pinpoint.Runtime.SlotFlags;

namespace Pinpoint.Runtime;

/// <summary>The writer thread: waits for traces to go quiet, turns them into nodes and appends them.</summary>
sealed partial class Recorder
{
    const double MetaDelayMs = 500;
    const double SweepMs = 250;
    /// <summary>Traces finishing together are appended together, up to about this many bytes.</summary>
    const int MaxPending = 1 << 20;
    /// <summary>
    /// A trace of this many calls gets a thread of its own. It can take seconds, for which the traces
    /// behind it need not wait.
    /// </summary>
    const int LargeTrace = 20_000;
    const int MaxHoldUpMs = 100;
    /// <summary>Creating an object that takes this long is worth a trace of its own.</summary>
    const double CreationMs = 5;

    readonly RuleSource rules;
    readonly Queue<Trace> quiet = new();
    /// <summary>Closed traces that grew too large. Written before anything else, for the memory they hold; guarded by <see cref="quiet"/>.</summary>
    readonly Queue<Trace> outgrown = new();
    readonly List<Request> held = [];
    /// <summary>
    /// Held while a trace is written: by the writer thread, or by the thread the process exits on. The
    /// threads that write large traces take it only to hand in the finished line.
    /// </summary>
    readonly object writing = new();
    readonly object asideLock = new();
    /// <summary>How many large traces are being written on threads of their own. Guarded by <see cref="asideLock"/>.</summary>
    int aside;
    /// <summary>The site table as of the last trace written. Copied again only when an assembly has added to it.</summary>
    Site[] table = [];
    /// <summary>How many calls the traces written so far had.</summary>
    long written;
    long metaDue;
    int metaSites = -1;
    long metaWritten;
    /// <summary>Kept because a registration that is collected is undone.</summary>
    readonly List<PosixSignalRegistration> signals = [];
    /// <summary>Lines not appended to the file yet. Guarded by <see cref="writing"/>.</summary>
    readonly Utf8Text lines = new();

    void StartWriter()
    {
        new Thread(Loop) { IsBackground = true, Name = "pinpoint writer" }.Start();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => FlushAll();
        AppDomain.CurrentDomain.UnhandledException += (_, _) => FlushAll();
        // These end the process without ProcessExit. Handlers run newest first, so by the time this
        // one does, the app's own have said whether it carries on.
        signals.AddRange(new[] { PosixSignal.SIGINT, PosixSignal.SIGHUP, PosixSignal.SIGQUIT }
            .Select(signal => PosixSignalRegistration.Create(signal, context => { if (!context.Cancel) FlushAll(); })));
    }

    void Enqueue(Trace trace)
    {
        if (Interlocked.Exchange(ref trace.Queued, 1) != 0) return;
        lock (quiet)
        {
            quiet.Enqueue(trace);
            Monitor.Pulse(quiet);
        }
    }

    void Outgrow(Trace trace)
    {
        trace.Outgrown = true;
        if (!trace.Close()) return;
        lock (quiet)
        {
            outgrown.Enqueue(trace);
            Monitor.Pulse(quiet);
        }
    }

    bool IsIdle()
    {
        lock (quiet) return quiet.Count + outgrown.Count == 0;
    }

    void AppendNow()
    {
        lock (writing) Append();
    }

    void WriteOutgrown()
    {
        while (NextOutgrown() is { } trace) lock (writing) Write(trace);
    }

    Trace? NextOutgrown()
    {
        lock (quiet) return outgrown.TryDequeue(out var trace) ? trace : null;
    }

    [SuppressMessage("Blocker Bug", "S2190:Loops and recursions should not be infinite", Justification = "A background thread's: it ends with the process.")]
    void Loop()
    {
        long nextSweep = 0;
        var wait = (int)SweepMs;
        while (true)
        {
            Trace? trace;
            if (IsIdle()) Output.Try(AppendNow);
            lock (quiet)
            {
                if (quiet.Count + outgrown.Count == 0) Monitor.Wait(quiet, wait);
                quiet.TryDequeue(out trace);
            }
            Output.Try(() =>
            {
                WriteOutgrown();
                if (trace is not null) Settle(trace);
            });
            if (Clock.Now < nextSweep) continue;
            Output.Try(Sweep);
            nextSweep = Clock.Now + Clock.Ticks(SweepMs);
        }
    }

    /// <summary>Writes a trace once nothing has run in it for the quiet wait.</summary>
    void Settle(Trace trace)
    {
        // Traces come in the order they went quiet, so waiting for this one holds up no earlier one.
        while (trace.IsQuiet)
        {
            var left = config.QuietMs - Clock.Ms(Clock.Now - trace.QuietAt);
            if (left <= 0)
            {
                lock (writing) if (trace.TryCloseQuiet()) Write(trace, reuse: true);
                break;
            }
            // Nothing more is due now, so what has been written so far goes out.
            AppendNow();
            Thread.Sleep((int)Math.Ceiling(left));
            WriteOutgrown();
        }
        Volatile.Write(ref trace.Queued, 0);
        // It may have gone quiet again before it could be queued again.
        if (trace.IsQuiet) Enqueue(trace);
    }

    /// <summary>What happens because time passes: startup ends, streams stop holding traces, loops are cut.</summary>
    void Sweep()
    {
        var now = Clock.Now;
        if (startupOpen && (Clock.Ms(now - loaded) >= StartupMaxMs || (startup is { } s && Clock.Ms(now - s.LastActivity) >= StartupQuietMs && IsSuspended(s)))) CloseStartup();
        Request[] requests;
        lock (held)
        {
            held.RemoveAll(r => !r.Held);
            requests = held.Where(r => Clock.Ms(now - r.Start) >= HoldMs).ToArray();
        }
        foreach (var request in requests) LetGo(request);
        foreach (var trace in open.Values)
        {
            if (trace.IsQuiet || !IsStuck(trace, now)) continue;
            lock (writing) if (trace.Close()) Write(trace);
        }
        if (metaDue != 0 && now >= metaDue)
        {
            int count;
            lock (sites) count = sites.Count;
            // The table is most of the file and rarely changes; a busy process need not rewrite it twice a second.
            if (count != metaSites || Clock.Ms(now - metaWritten) >= 5000) lock (writing) WriteMeta();
        }
    }

    /// <summary>Whether waiting longer for a trace's unfinished calls would mean never writing it.</summary>
    bool IsStuck(Trace trace, long now)
    {
        var age = Clock.Ms(now - trace[0].Start);
        var idle = Clock.Ms(now - trace.LastActivity);
        var patience = trace.Inbound is not null || trace.IsTest ? TraceLimitMs : TraceMaxMs;
        if (trace.Startup ? startupOpen : age < patience) return false;
        if (trace.AwaitsEdge()) return false;
        // What startup leaves running (the method that runs the host) runs until the end.
        if (idle >= BlockedMs || (age >= TraceLimitMs && (idle >= IdleMs || trace.Startup))) return true;
        return (idle >= IdleMs || age >= TraceLimitMs) && IsSuspended(trace);
    }

    /// <summary>Whether every unfinished call of a trace is waiting at an await, and none is on a thread's stack.</summary>
    static bool IsSuspended(Trace trace)
    {
        for (var call = trace.Count - 1; call >= 0; call--)
        {
            ref var slot = ref trace[call];
            if ((Volatile.Read(ref slot.Flags) & Done) != 0 || slot.Site <= Site.Request) continue;
            if (slot.Value is not Scope { Running: 0 }) return false;
        }
        return true;
    }

    /// <summary>
    /// Holds up a thread of the app while more calls wait to be written than should be kept in memory.
    /// Not for long, and only while the writer has something it can write.
    /// </summary>
    void AwaitWriter()
    {
        for (var waited = 0; waited < MaxHoldUpMs && pool.Rented >= MaxWaiting; waited++)
        {
            if (IsIdle() && Volatile.Read(ref aside) == 0) return;
            Thread.Sleep(1);
        }
    }

    /// <summary>Writes every trace not written yet, finished or not. For process exit.</summary>
    public void FlushAll()
    {
        CloseStartup();
        lock (writing)
        {
            foreach (var trace in open.Values.OrderBy(t => t.Number))
            {
                if (trace.Close()) Output.Try(() => Write(trace));
            }
        }
        lock (asideLock) while (aside > 0) Monitor.Wait(asideLock);
        lock (writing)
        {
            Output.Try(Append);
            if (Volatile.Read(ref traces) > 0) Output.Try(WriteMeta);
        }
    }

    void WriteMeta()
    {
        metaDue = 0;
        metaWritten = Clock.Now;
        lock (sites)
        {
            metaSites = sites.Count;
            Output.Replace($"{config.Out}.meta.json", Json.Meta(stats, written + open.Values.Sum(t => (long)t.Count), sites).Written);
        }
    }

    /// <summary>Writes a trace that has been closed; <paramref name="reuse"/> when nothing in it is still running.</summary>
    void Write(Trace trace, bool reuse = false)
    {
        open.TryRemove(trace.Number, out _);
        written += trace.Count;
        if (trace.Count < LargeTrace)
        {
            WriteNow(trace, reuse, large: false);
            return;
        }
        lock (asideLock) aside++;
        var thread = new Thread(() =>
        {
            Output.Try(() => WriteNow(trace, reuse, large: true));
            lock (asideLock)
            {
                aside--;
                Monitor.PulseAll(asideLock);
            }
        })
        { IsBackground = true, Name = "pinpoint large trace" };
        thread.Start();
    }

    /// <summary>Small traces are added to <see cref="lines"/>, with <see cref="writing"/> held; large ones, on their own threads, are written by themselves.</summary>
    void WriteNow(Trace trace, bool reuse, bool large)
    {
        var start = Clock.Now;
        var to = large ? new Utf8Text() : lines;
        var length = to.Length;
        var built = false;
        try
        {
            built = Build(to, trace);
            to.Mask(length, KnownSecrets.Values);
        }
        finally
        {
            trace.Release(reuse);
            if (!built) to.Cut(length);
        }
        if (!built) return;
        lock (writing)
        {
            if (large)
            {
                Append();
                Output.Append(config.Out, to.Written);
            }
            else if (lines.Length >= MaxPending) Append();
            stats.FlushMsMax = Math.Max(stats.FlushMsMax, Clock.Round(Clock.Ms(Clock.Now - start)));
            if (metaDue == 0) metaDue = Clock.Now + Clock.Ticks(MetaDelayMs);
        }
    }

    Site[] Table()
    {
        lock (sites)
        {
            if (table.Length != sites.Count) table = [.. sites];
            return table;
        }
    }

    void Append()
    {
        if (lines.Length == 0) return;
        try
        {
            Output.Append(config.Out, lines.Written);
        }
        finally
        {
            lines.Cut(0);
        }
    }

    /// <summary>Writes a trace as a line, unless recording it is paused.</summary>
    bool Build(Utf8Text to, Trace trace)
    {
        var count = trace.Count;
        var named = Table();
        var (rule, paused) = rules.For(trace.Inbound, fn => Named(trace, count, named, fn).Count > 0);
        if (paused) return false;
        double keepMs = config.MinMs;
        if (rule is not null)
        {
            if (rule.MinMs is { } min) keepMs = min;
            if (rule.Fn is not null) ForceUnder(trace, count, Named(trace, count, named, rule.Fn));
            else if (rule.MinMs is null && rule.Full) keepMs = double.NegativeInfinity;
        }
        var tree = new TreeBuilder(named, trace, keepMs, openAll: rule is not null);
        tree.Build(count);
        if (rule is null && IsOnlyCreation(trace, tree)) return false;
        Json.Record(to, trace, config.App, count, rule is null ? null : Detail(rule, keepMs), tree);
        return true;
    }

    /// <summary>
    /// Whether all that happened is that an object was created, outside everything else that is
    /// recorded, and nothing under that is worth keeping. A serializer on a thread of its own does so all day.
    /// </summary>
    static bool IsOnlyCreation(Trace trace, TreeBuilder tree) =>
        trace.Inbound is null && !trace.Startup && !trace.IsTest && tree is { Kept: 1, Root: { Threw: false, Open: false, Edges: null, Dur: < CreationMs } root } && root.Fn.IsCreation;

    static string Detail(DetailRule rule, double keepMs)
    {
        if (rule.Fn is not null) return $"full:{rule.Fn}";
        return double.IsNegativeInfinity(keepMs) ? "full" : $"min:{Json.Number(keepMs)}ms";
    }

    static HashSet<int> Named(Trace trace, int count, Site[] sites, string fn)
    {
        var wanted = new HashSet<int>();
        for (var i = 0; i < sites.Length; i++) if (sites[i].Matches(fn)) wanted.Add(i);
        var found = new HashSet<int>();
        if (wanted.Count > 0) for (var call = 0; call < count; call++) if (wanted.Contains(trace[call].Site)) found.Add(call);
        return found;
    }

    static void ForceUnder(Trace trace, int count, HashSet<int> named)
    {
        for (var call = 0; call < count; call++)
        {
            ref var slot = ref trace[call];
            if (named.Contains(call) || (slot.Parent >= 0 && (trace[slot.Parent].Marks & Force) != 0)) slot.Marks |= Force;
        }
    }
}
