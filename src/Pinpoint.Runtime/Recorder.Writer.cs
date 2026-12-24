using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Text;
using static Pinpoint.Runtime.SlotFlags;

namespace Pinpoint.Runtime;

/// <summary>The writer thread: waits for traces to go quiet, turns them into nodes and appends them.</summary>
sealed partial class Recorder
{
    const double MetaDelayMs = 500;
    const double SweepMs = 250;
    /// <summary>Traces finishing together are appended together, up to about this many characters.</summary>
    const int MaxPending = 1 << 20;
    /// <summary>
    /// A trace of this many calls gets a thread of its own. It can take seconds, in which a busy
    /// process would overwrite the traces waiting behind it.
    /// </summary>
    const int LargeTrace = 20_000;

    readonly RuleSource rules;
    readonly Queue<Trace> quiet = new();
    /// <summary>Closed traces whose slots will be reused soon. Written before anything else; guarded by <see cref="quiet"/>.</summary>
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
    long metaDue;
    int metaSites = -1;
    long metaWritten;
    /// <summary>Kept because a registration that is collected is undone.</summary>
    readonly List<PosixSignalRegistration> signals = [];
    /// <summary>Lines not appended to the file yet. Guarded by <see cref="writing"/>.</summary>
    readonly StringBuilder lines = new();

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
                lock (writing) if (trace.TryCloseQuiet()) Write(trace);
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
        if (Volatile.Read(ref seq) - trace.Root >= limit) return trace.Outgrown = true;
        var age = Clock.Ms(now - slots[trace.Root & mask].Start);
        var idle = Clock.Ms(now - trace.LastActivity);
        var patience = trace.Inbound is not null || trace.IsTest ? TraceLimitMs : TraceMaxMs;
        if (trace.Startup ? startupOpen : age < patience) return false;
        if (trace.AwaitsEdge()) return false;
        // What startup leaves running (the method that runs the host) runs until the end.
        if (idle >= BlockedMs || (age >= TraceLimitMs && (idle >= IdleMs || trace.Startup))) return true;
        return (idle >= IdleMs || age >= TraceLimitMs) && IsSuspended(trace);
    }

    /// <summary>Whether every unfinished call of a trace is waiting at an await, and none is on a thread's stack.</summary>
    bool IsSuspended(Trace trace)
    {
        foreach (var id in Calls(trace))
        {
            ref var slot = ref slots[id & mask];
            if ((slot.Flags & Done) == 0 && ((slot.Flags & Async) == 0 || slot.Running > 0) && slot.Site > Site.Request) return false;
        }
        return true;
    }

    /// <summary>The trace's calls, newest first: every call after all the calls under it.</summary>
    IEnumerable<long> Calls(Trace trace)
    {
        for (var id = Volatile.Read(ref trace.Tail); id != 0;)
        {
            if (slots[id & mask].Id != id) yield break;
            yield return id;
            var previous = Volatile.Read(ref slots[id & mask].PrevInTrace);
            for (var spin = new SpinWait(); previous < 0 && spin.Count < 100; previous = Volatile.Read(ref slots[id & mask].PrevInTrace)) spin.SpinOnce();
            id = Math.Max(previous, 0);
        }
    }

    /// <summary>Writes every trace not written yet, finished or not. For process exit.</summary>
    public void FlushAll()
    {
        CloseStartup();
        lock (writing)
        {
            foreach (var trace in open.Values.OrderBy(t => t.Root))
            {
                if (trace.Close()) Output.Try(() => Write(trace));
            }
        }
        lock (asideLock) while (aside > 0) Monitor.Wait(asideLock);
        lock (writing)
        {
            Output.Try(Append);
            if (Volatile.Read(ref seq) > 0) Output.Try(WriteMeta);
        }
    }

    void WriteMeta()
    {
        metaDue = 0;
        metaWritten = Clock.Now;
        lock (sites)
        {
            metaSites = sites.Count;
            Output.Replace($"{config.Out}.meta.json", Json.Meta(stats, Volatile.Read(ref seq), sites));
        }
    }

    /// <summary>Writes a trace that has been closed.</summary>
    void Write(Trace trace)
    {
        open.TryRemove(trace.Root, out _);
        if (trace.Count < LargeTrace)
        {
            WriteNow(trace);
            return;
        }
        lock (asideLock) aside++;
        new Thread(() =>
        {
            Output.Try(() => WriteNow(trace));
            lock (asideLock)
            {
                aside--;
                Monitor.PulseAll(asideLock);
            }
        })
        { IsBackground = true, Name = "pinpoint large trace" }.Start();
    }

    void WriteNow(Trace trace)
    {
        var start = Clock.Now;
        // When the ring has wrapped, this trace's oldest slots hold other calls.
        if (IsOverwritten(trace)) Interlocked.Increment(ref stats.Overwritten);
        else if (Build(trace) is { } line)
        {
            lock (writing)
            {
                lines.Append(line).Append('\n');
                if (lines.Length >= MaxPending) Append();
                stats.FlushMsMax = Math.Max(stats.FlushMsMax, Clock.Round(Clock.Ms(Clock.Now - start)));
                if (metaDue == 0) metaDue = Clock.Now + Clock.Ticks(MetaDelayMs);
            }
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
            Output.Append(config.Out, lines.ToString());
        }
        finally
        {
            lines.Clear();
        }
    }

    bool IsOverwritten(Trace trace) => Volatile.Read(ref seq) - trace.Root >= capacity;

    string? Build(Trace trace)
    {
        var ids = Calls(trace).ToList();
        // A gap in the chain (the process is exiting mid-call) would leave the root out.
        if (ids.Count == 0 || ids[^1] != trace.Root) ids.Add(trace.Root);
        var named = Table();
        try
        {
            var (rule, paused) = rules.For(trace.Inbound, fn => Named(ids, named, fn).Count > 0);
            if (paused) return null;
            double keepMs = config.MinMs;
            if (rule is not null)
            {
                if (rule.MinMs is { } min) keepMs = min;
                if (rule.Fn is not null) ForceUnder(ids, Named(ids, named, rule.Fn));
                else if (rule.MinMs is null && rule.Full) keepMs = double.NegativeInfinity;
            }
            var tree = new TreeBuilder(slots, mask, named, trace, keepMs, openAll: rule is not null);
            tree.Build(ids);
            if (IsOverwritten(trace)) throw new InvalidDataException("overwritten");
            return Json.Record(trace, config.App, ids.Count, rule is null ? null : Detail(rule, keepMs), tree);
        }
        catch (InvalidDataException) when (IsOverwritten(trace))
        {
            Interlocked.Increment(ref stats.Overwritten);
            return null;
        }
        finally
        {
            foreach (var id in ids)
            {
                ref var slot = ref slots[id & mask];
                if (slot.Id != id) continue;
                slot.Args = null;
                slot.Value = null;
                slot.Flags |= Written;
            }
        }
    }

    static string Detail(DetailRule rule, double keepMs)
    {
        if (rule.Fn is not null) return $"full:{rule.Fn}";
        return double.IsNegativeInfinity(keepMs) ? "full" : $"min:{Json.Number(keepMs)}ms";
    }

    HashSet<long> Named(List<long> ids, Site[] sites, string fn)
    {
        var wanted = new HashSet<int>();
        for (var i = 0; i < sites.Length; i++) if (sites[i].Matches(fn)) wanted.Add(i);
        var found = new HashSet<long>();
        if (wanted.Count > 0) foreach (var id in ids) if (wanted.Contains(slots[id & mask].Site)) found.Add(id);
        return found;
    }

    void ForceUnder(List<long> ids, HashSet<long> named)
    {
        for (var i = ids.Count - 1; i >= 0; i--)
        {
            ref var slot = ref slots[ids[i] & mask];
            if (named.Contains(ids[i]) || (slot.Parent != 0 && (slots[slot.Parent & mask].Flags & Force) != 0)) slot.Flags |= Force;
        }
    }
}
