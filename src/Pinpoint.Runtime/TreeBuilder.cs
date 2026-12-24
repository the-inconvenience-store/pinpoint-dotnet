using System.Runtime.InteropServices;
using static Pinpoint.Runtime.SlotFlags;

namespace Pinpoint.Runtime;

/// <summary>
/// Turns a closed trace's calls into the tree that is written. A call is kept when it, or a call under
/// it, sent a request, threw, took at least <paramref name="keepMs"/> or had not finished. The rest are
/// counted on the nearest kept call above them.
/// </summary>
sealed class TreeBuilder(Site[] table, Trace trace, double keepMs, bool openAll)
{
    /// <summary>How many methods are named for the calls inside a kept call's quick calls.</summary>
    const int InsideMax = 5;

    /// <summary>
    /// Characters of full previews in one trace; the calls written after that have only their short ones.
    /// A trace of tens of thousands of kept calls would otherwise take seconds to write.
    /// </summary>
    const int MaxFullChars = 8_000_000;

    /// <summary>Consecutive hidden calls with the same parent and method, from its newest to its oldest.</summary>
    [StructLayout(LayoutKind.Auto)]
    readonly record struct Run(int Parent, int Site, int Calls, long Ticks, int Oldest, int Newest);

    /// <summary>Kept calls, newest first.</summary>
    readonly List<(int Call, Node Node)> nodes = [];
    readonly List<Run> runs = [];
    readonly Dictionary<int, List<Edge>> edges = trace.Edges();
    readonly long now = Clock.Now;
    readonly long start = trace[0].Start;
    Run run;
    int fullChars;

    public Node Root => nodes[^1].Node;
    public int Kept => nodes.Count;
    /// <summary>Milliseconds from the root's start to the end of the last kept call or request.</summary>
    public double Last { get; private set; }
    public int CutBodies { get; private set; }

    /// <summary>
    /// One walk over the calls, newest to oldest. When a call is visited everything under it has been,
    /// so whether anything below it is kept is on its marks and its hidden calls are counted.
    /// </summary>
    public void Build(int count)
    {
        foreach (var call in edges.Keys) trace[call].Marks |= HasEdge;
        for (var call = count - 1; call >= 0; call--)
        {
            // The open run is this call's own children: count them on it before its marks are read.
            if (call == run.Parent) CloseRun();
            ref var slot = ref trace[call];
            var flags = Volatile.Read(ref slot.Flags);
            // Not filled in yet: a thread was entering it as the trace was closed.
            if (flags == 0) continue;
            if (call != 0 && slot.Marks == 0 && (flags & (Threw | Done)) == Done && Clock.Ms(slot.End - slot.Start) < keepMs) Hide(call, ref slot);
            else
            {
                CloseRun();
                KeepCall(call, ref slot, flags);
            }
        }
        // Newest first, so linking them in reverse puts children in call order.
        for (var i = nodes.Count - 2; i >= 0; i--) At(trace[nodes[i].Call].Parent)!.Children.Add(nodes[i].Node);
        AttachRuns();
        Measure();
    }

    /// <summary>The node of a call that is kept, or null.</summary>
    Node? At(int call) => trace[call].Node is > 0 and var node ? nodes[node - 1].Node : null;

    void Hide(int call, ref Slot slot)
    {
        // Calls hidden under it are counted on its parent instead.
        trace[slot.Parent].Hidden += slot.Hidden;
        if (run.Calls == 0 || slot.Parent != run.Parent || slot.Site != run.Site)
        {
            CloseRun();
            run = new Run(slot.Parent, slot.Site, 0, 0, call, call);
        }
        run = run with { Calls = run.Calls + 1, Ticks = run.Ticks + slot.End - slot.Start, Oldest = call };
    }

    void CloseRun()
    {
        if (run.Calls == 0) return;
        trace[run.Parent].Hidden += run.Calls;
        runs.Add(run);
        run = default;
    }

    void KeepCall(int call, ref Slot slot, int flags)
    {
        var done = (flags & Done) != 0;
        var node = new Node(call, table[slot.Site])
        {
            T = Milliseconds(slot.Start),
            Dur = Clock.Round(Clock.Ms((done ? slot.End : now) - slot.Start)),
            Async = (flags & Async) != 0,
            Threw = (flags & Threw) != 0,
            Open = !done,
            HiddenCalls = slot.Hidden,
            Edges = edges.GetValueOrDefault(call),
        };
        if (call != 0)
        {
            ref var parent = ref trace[slot.Parent];
            // Startup and a request are not calls that returned, so nothing under them is late.
            node.Late = parent.Site > Site.Request && (parent.Flags & Done) != 0 && slot.Start >= parent.End;
            parent.Marks |= Keep;
        }
        nodes.Add((call, node));
        slot.Node = nodes.Count;
    }

    /// <summary>The short previews of a call that is about to be written. The full ones, when they say more, are left on the node.</summary>
    public (string Args, string Out) Describe(Node node)
    {
        ref var slot = ref trace[node.Call];
        var value = node.Open && slot.Value is Scope ? Undefined.Value : slot.Value;
        var (args, result) = (Preview.Short(slot.Args), Preview.Short(value));
        if (openAll || fullChars < MaxFullChars)
        {
            node.FullArgs = Fuller(slot.Args, args);
            node.FullOut = Fuller(value, result);
        }
        return (args, result);
    }

    /// <summary>The full preview of a value, when it says more than the short one.</summary>
    string? Fuller(object? value, string brief)
    {
        // Under a detail rule everything is opened, long-lived objects included.
        var text = Preview.Full(value, openAll ? 0 : trace.Number);
        fullChars += text.Length;
        return text.Equals(brief, StringComparison.Ordinal) ? null : text;
    }

    /// <summary>Puts runs of hidden calls on the kept call they were made from, merged by method.</summary>
    void AttachRuns()
    {
        var groups = new Dictionary<(Node, int), Hidden>();
        var inside = new Dictionary<Node, Dictionary<int, int>>();
        for (var i = runs.Count - 1; i >= 0; i--)
        {
            var (parent, site, calls, ticks, first, last) = runs[i];
            var node = At(parent);
            if (node is null)
            {
                // Its parent was hidden too: counted by method on the nearest kept call above.
                for (; node is null; node = At(parent)) parent = trace[parent].Parent;
                if (!inside.TryGetValue(node, out var tally)) inside[node] = tally = [];
                tally[site] = tally.GetValueOrDefault(site) + calls;
                continue;
            }
            if (!groups.TryGetValue((node, site), out var group))
            {
                groups[(node, site)] = group = new Hidden(table[site]) { First = first };
                (node.HiddenGroups ??= []).Add(group);
            }
            group.Calls += calls;
            group.Ms += Clock.Ms(ticks);
            group.Last = last;
        }
        foreach (var group in groups.Values) group.Ms = Clock.Round(group.Ms);
        foreach (var (node, tally) in inside) node.HiddenInside = [.. tally.OrderByDescending(t => t.Value).Take(InsideMax).Select(t => (table[t.Key], t.Value))];
    }

    public (string Args, string Ret) Sample(int call) => (Preview.Short(trace[call].Args), Preview.Short(trace[call].Value));

    double Milliseconds(long ticks) => Clock.Round(Clock.Ms(ticks - start));

    void Measure()
    {
        foreach (var (_, node) in nodes)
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
