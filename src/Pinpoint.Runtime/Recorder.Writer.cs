using System.Runtime.InteropServices;
using static Pinpoint.Runtime.SlotFlags;

namespace Pinpoint.Runtime;

/// <summary>The writer thread: waits for traces to go quiet, turns them into nodes and appends them.</summary>
sealed partial class Recorder
{
    const double MetaDelayMs = 500;
    const double SweepMs = 250;

    readonly RuleSource rules;
    readonly Queue<Trace> quiet = new();
    readonly List<Request> held = [];
    /// <summary>Held while a trace is built and written: by the writer thread, or by the thread the process exits on.</summary>
    readonly object writing = new();
    long metaDue;
    int metaSites = -1;
    long metaWritten;
    PosixSignalRegistration[] signals = [];

    void StartWriter()
    {
        new Thread(Loop) { IsBackground = true, Name = "pinpoint writer" }.Start();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => FlushAll();
        AppDomain.CurrentDomain.UnhandledException += (_, _) => FlushAll();
        // These end the process without ProcessExit. Handlers run newest first, so by the time this
        // one does, the app's own have said whether it carries on.
        signals = new[] { PosixSignal.SIGINT, PosixSignal.SIGHUP, PosixSignal.SIGQUIT }
            .Select(signal => PosixSignalRegistration.Create(signal, context => { if (!context.Cancel) FlushAll(); }))
            .ToArray();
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

    void Loop()
    {
        long nextSweep = 0;
        var wait = (int)SweepMs;
        while (true)
        {
            Trace? trace = null;
            lock (quiet)
            {
                if (quiet.Count == 0) Monitor.Wait(quiet, wait);
                quiet.TryDequeue(out trace);
            }
            if (trace is not null) Output.Try(() => Settle(trace));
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
            Thread.Sleep((int)Math.Ceiling(left));
        }
        Volatile.Write(ref trace.Queued, 0);
        // It may have gone quiet again before it could be queued again.
        if (trace.IsQuiet) Enqueue(trace);
    }

    /// <summary>What happens because time passes: startup ends, streams stop holding traces, loops are cut.</summary>
    void Sweep()
    {
        var now = Clock.Now;
        if (startupOpen && (Clock.Ms(now - loaded) >= StartupMaxMs || (startup is { } s && Clock.Ms(now - s.LastActivity) >= StartupQuietMs))) CloseStartup();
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

    /// <summary>Whether every unfinished call of a trace has long been suspended at an await.</summary>
    bool IsStuck(Trace trace, long now)
    {
        var root = slots[trace.Root & mask];
        if (root.Id != trace.Root) return true;
        var age = Clock.Ms(now - root.Start);
        if (age < (trace.Inbound is null ? TraceMaxMs : TraceLimitMs)) return false;
        if (age < TraceLimitMs && Clock.Ms(now - trace.LastActivity) < IdleMs) return false;
        if (trace.AwaitsEdge()) return false;
        foreach (var id in Calls(trace))
        {
            ref var slot = ref slots[id & mask];
            if ((slot.Flags & Done) == 0 && ((slot.Flags & Async) == 0 || slot.Running > 0)) return false;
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
        var start = Clock.Now;
        open.TryRemove(trace.Root, out _);
        if (Volatile.Read(ref seq) - trace.Root >= capacity)
        {
            // The ring wrapped: this trace's oldest slots now hold other calls.
            Interlocked.Increment(ref stats.Overwritten);
            return;
        }
        var line = Build(trace);
        if (line is null) return;
        Output.Append(config.Out, line);
        stats.FlushMsMax = Math.Max(stats.FlushMsMax, Clock.Round(Clock.Ms(Clock.Now - start)));
        if (metaDue == 0) metaDue = Clock.Now + Clock.Ticks(MetaDelayMs);
    }

    string? Build(Trace trace)
    {
        var ids = Calls(trace).ToList();
        // A gap in the chain (the process is exiting mid-call) would leave the root out.
        if (ids.Count == 0 || ids[^1] != trace.Root) ids.Add(trace.Root);
        Site[] table;
        lock (sites) table = [.. sites];
        try
        {
            var (rule, paused) = rules.For(trace.Inbound, fn => Named(ids, table, fn).Count > 0);
            if (paused) return null;
            double keepMs = config.MinMs;
            if (rule is not null)
            {
                if (rule.MinMs is { } min) keepMs = min;
                if (rule.Fn is not null) ForceUnder(ids, Named(ids, table, rule.Fn));
                else if (rule.MinMs is null && rule.Full) keepMs = double.NegativeInfinity;
            }
            foreach (var (call, _) in trace.Edges()) if (slots[call & mask].Id == call) slots[call & mask].Flags |= HasEdge;
            var tree = new TreeBuilder(slots, mask, table, trace, keepMs, openAll: rule is not null);
            tree.Build(ids);
            if (Volatile.Read(ref seq) - trace.Root >= capacity)
            {
                Interlocked.Increment(ref stats.Overwritten);
                return null;
            }
            var detail = rule is null ? null : rule.Fn is not null ? $"full:{rule.Fn}" : double.IsNegativeInfinity(keepMs) ? "full" : $"min:{Json.Number(keepMs)}ms";
            return Json.Record(trace, config.App, ids.Count, detail, tree);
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

    HashSet<long> Named(List<long> ids, Site[] table, string fn)
    {
        var wanted = new HashSet<int>();
        for (var i = 0; i < table.Length; i++) if (table[i].Matches(fn)) wanted.Add(i);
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
