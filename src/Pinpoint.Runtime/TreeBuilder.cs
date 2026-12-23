using System.Runtime.InteropServices;
using static Pinpoint.Runtime.SlotFlags;

namespace Pinpoint.Runtime;

/// <summary>
/// Turns a closed trace's calls into the tree that is written. A call is kept when it, or a call under
/// it, sent a request, threw, took at least <paramref name="keepMs"/> or had not finished. The rest are
/// counted on the nearest kept call above them.
/// </summary>
sealed class TreeBuilder(Slot[] slots, long mask, Site[] table, Trace trace, double keepMs, bool openAll)
{
    /// <summary>How many methods are named for the calls inside a kept call's quick calls.</summary>
    const int InsideMax = 5;

    /// <summary>
    /// Characters of full previews one trace holds; the calls visited after that keep only their short
    /// ones. A trace of tens of thousands of kept calls would otherwise take seconds to write, in
    /// which a busy app overwrites the traces waiting behind it.
    /// </summary>
    const int MaxFullChars = 8_000_000;

    /// <summary>Consecutive hidden calls with the same parent and method, from its newest to its oldest.</summary>
    [StructLayout(LayoutKind.Auto)]
    readonly record struct Run(long Parent, int Site, int Calls, long Ticks, long Oldest, long Newest);

    readonly Dictionary<long, Node> nodes = [];
    /// <summary>Kept calls, newest first.</summary>
    readonly List<long> order = [];
    readonly List<Run> runs = [];
    readonly Dictionary<long, List<Edge>> edges = trace.Edges();
    readonly long now = Clock.Now;
    Run run;
    int fullChars;

    public Node Root => nodes[trace.Root];
    public int Kept => nodes.Count;
    /// <summary>Milliseconds from the root's start to the end of the last kept call or request.</summary>
    public double Last { get; private set; }
    public int CutBodies { get; private set; }

    static InvalidDataException Overwritten() => new("the trace's calls were overwritten while it was being written");

    /// <summary>A call of this trace. The app goes on calling, and may reuse its slot while the trace is written.</summary>
    ref Slot At(long id)
    {
        ref var slot = ref slots[id & mask];
        if (id == 0 || slot.Id != id) throw Overwritten();
        return ref slot;
    }

    /// <summary>
    /// One walk over the calls, newest to oldest. When a call is visited everything under it has been,
    /// so whether anything below it is kept is on its flags and its hidden calls are counted.
    /// Throws InvalidDataException when the ring has wrapped into the trace.
    /// </summary>
    public void Build(List<long> ids)
    {
        trace.StartTicks = At(trace.Root).Start;
        foreach (var call in edges.Keys) At(call).Flags |= HasEdge;
        foreach (var id in ids)
        {
            // The open run is this call's own children: count them on it before its flags are read.
            if (id == run.Parent) CloseRun();
            ref var slot = ref At(id);
            if (id != trace.Root && (slot.Flags & (Keep | Threw | HasEdge | Done | Force)) == Done && Clock.Ms(slot.End - slot.Start) < keepMs) Hide(id, ref slot);
            else
            {
                CloseRun();
                KeepCall(id, ref slot);
            }
        }
        // Newest first, so linking them in reverse puts children in call order.
        for (var i = order.Count - 1; i >= 0; i--) if (order[i] != trace.Root) (nodes.GetValueOrDefault(At(order[i]).Parent) ?? throw Overwritten()).Children.Add(nodes[order[i]]);
        AttachRuns();
        Measure();
    }

    void Hide(long id, ref Slot slot)
    {
        // Calls hidden under it are counted on its parent instead.
        At(slot.Parent).Hidden += slot.Hidden;
        if (slot.Parent != run.Parent || slot.Site != run.Site)
        {
            CloseRun();
            run = new Run(slot.Parent, slot.Site, 0, 0, id, id);
        }
        run = run with { Calls = run.Calls + 1, Ticks = run.Ticks + slot.End - slot.Start, Oldest = id };
    }

    void CloseRun()
    {
        if (run.Calls == 0) return;
        At(run.Parent).Hidden += run.Calls;
        runs.Add(run);
        run = default;
    }

    void KeepCall(long id, ref Slot slot)
    {
        var done = (slot.Flags & Done) != 0;
        var node = new Node(table[slot.Site])
        {
            T = Milliseconds(slot.Start),
            Dur = Clock.Round(Clock.Ms((done ? slot.End : now) - slot.Start)),
            Async = (slot.Flags & Async) != 0,
            Threw = (slot.Flags & Threw) != 0,
            Open = !done,
            Args = Preview.Short(slot.Args),
            Out = Preview.Short(slot.Value),
            HiddenCalls = slot.Hidden,
            Edges = edges.GetValueOrDefault(id),
        };
        if (openAll || fullChars < MaxFullChars)
        {
            node.FullArgs = Fuller(slot.Args, node.Args);
            node.FullOut = Fuller(slot.Value, node.Out);
        }
        if (id != trace.Root)
        {
            ref var parent = ref At(slot.Parent);
            // Startup and a request are not calls that returned, so nothing under them is late.
            node.Late = parent.Site > Site.Request && (parent.Flags & Done) != 0 && slot.Start >= parent.End;
            parent.Flags |= Keep;
        }
        nodes[id] = node;
        order.Add(id);
    }

    /// <summary>The full preview of a value, when it says more than the short one.</summary>
    string? Fuller(object? value, string brief)
    {
        // Under a detail rule everything is opened, long-lived objects included.
        var text = Preview.Full(value, openAll ? 0 : trace.Root);
        fullChars += text.Length;
        return text.Equals(brief, StringComparison.Ordinal) ? null : text;
    }

    /// <summary>Puts runs of hidden calls on the kept call they were made from, merged by method.</summary>
    void AttachRuns()
    {
        var groups = new Dictionary<(Node, int), Hidden>();
        var newest = new Dictionary<Hidden, long>();
        var inside = new Dictionary<Node, Dictionary<int, int>>();
        for (var i = runs.Count - 1; i >= 0; i--)
        {
            var (parent, site, calls, ticks, first, last) = runs[i];
            if (!nodes.TryGetValue(parent, out var node))
            {
                // Its parent was hidden too: counted by method on the nearest kept call above.
                while (!nodes.TryGetValue(parent, out node)) parent = At(parent).Parent;
                if (!inside.TryGetValue(node, out var tally)) inside[node] = tally = [];
                tally[site] = tally.GetValueOrDefault(site) + calls;
                continue;
            }
            if (!groups.TryGetValue((node, site), out var group))
            {
                groups[(node, site)] = group = new Hidden(table[site]) { First = Sample(first) };
                (node.HiddenGroups ??= []).Add(group);
            }
            group.Calls += calls;
            group.Ms += Clock.Ms(ticks);
            newest[group] = last;
        }
        foreach (var (group, id) in newest)
        {
            group.Ms = Clock.Round(group.Ms);
            if (group.Calls > 1) group.Last = Sample(id);
        }
        foreach (var (node, tally) in inside) node.HiddenInside = [.. tally.OrderByDescending(t => t.Value).Take(InsideMax).Select(t => (table[t.Key], t.Value))];
    }

    (string Args, string Ret) Sample(long id) => (Preview.Short(At(id).Args), Preview.Short(At(id).Value));

    double Milliseconds(long ticks) => Clock.Round(Clock.Ms(ticks - trace.StartTicks));

    void Measure()
    {
        foreach (var node in nodes.Values)
        {
            Last = Math.Max(Last, Clock.Round(node.T + node.Dur));
            foreach (var edge in node.Edges ?? [])
            {
                Last = Math.Max(Last, Milliseconds(Math.Max(edge.Start, Math.Max(edge.Headers, edge.End))));
                CutBodies += (edge.ReqBody?.EndsWith('…') == true ? 1 : 0) + (edge.ResBody?.EndsWith('…') == true ? 1 : 0);
            }
        }
    }

    /// <summary>
    /// What to call the trace: its first method, or when that is an unnamed callback (<c>Run→</c>) that
    /// only calls one thing, the first named method under it.
    /// </summary>
    public string Name
    {
        get
        {
            var node = Root;
            while (node.Fn.Name.EndsWith('→'))
            {
                var groups = node.HiddenGroups?.Count ?? 0;
                if (node.Children.Count == 1 && groups == 0) node = node.Children[0];
                else if (node.Children.Count == 0 && groups == 1) return node.HiddenGroups![0].Fn.Name;
                else break;
            }
            return node.Fn.Name.EndsWith('→') ? Root.Fn.Name : node.Fn.Name;
        }
    }
}
