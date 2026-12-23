namespace Pinpoint.Runtime;

/// <summary>Everything that runs under one root call, while it is being recorded.</summary>
sealed class Trace(long root, Inbound? inbound)
{
    /// <summary>Added to <see cref="pending"/> to close the trace; far below anything joins can bring back to 0.</summary>
    const long Closed = long.MinValue / 2;

    public readonly long Root = root;
    public readonly DateTime Wall = DateTime.UtcNow;
    public readonly Inbound? Inbound = inbound;
    public int? Status;
    public bool Startup;
    public bool IsTest;
    /// <summary>When the root call started: what every time in the written trace counts from.</summary>
    public long StartTicks;
    /// <summary>When something last started or finished here. Only read to tell how long nothing has.</summary>
    public long LastActivity;
    /// <summary>The newest call. Each call links to the one entered before it in the same trace.</summary>
    public long Tail;
    /// <summary>When the last running call finished.</summary>
    public long QuietAt;
    /// <summary>
    /// The trace was written early because the ring was about to reuse its slots. What its calls still on
    /// a stack go on to call is not recorded; it is not new work and there is nothing to attach it to.
    /// </summary>
    public volatile bool Outgrown;
    /// <summary>About how many calls it has: threads may miss each other's additions. Only decides where it is written.</summary>
    public int Count;
    /// <summary>1 while the writer has this trace in its queue.</summary>
    public int Queued;
    long pending;
    readonly object edgeLock = new();
    Dictionary<long, List<Edge>>? edges;

    /// <summary>Counts one more running call, unless the trace has already been written.</summary>
    public bool TryJoin() => Interlocked.Increment(ref pending) > 0;

    /// <summary>One running call fewer. True when that was the last.</summary>
    public bool Leave()
    {
        if (Interlocked.Decrement(ref pending) != 0) return false;
        QuietAt = Clock.Now;
        return true;
    }

    public bool IsQuiet => Volatile.Read(ref pending) == 0;
    public bool IsClosed => Volatile.Read(ref pending) < 0;
    public bool TryCloseQuiet() => Interlocked.CompareExchange(ref pending, Closed, 0) == 0;

    /// <summary>Closes the trace with calls still running. False when it was closed already.</summary>
    public bool Close() => Interlocked.Exchange(ref pending, Closed) >= 0;

    public void AddEdge(long call, Edge edge)
    {
        lock (edgeLock)
        {
            edges ??= [];
            if (!edges.TryGetValue(call, out var list)) edges[call] = list = [];
            list.Add(edge);
        }
    }

    /// <summary>A copy of the outgoing requests, by the call that sent them.</summary>
    public Dictionary<long, List<Edge>> Edges()
    {
        lock (edgeLock) return edges is null ? [] : edges.ToDictionary(e => e.Key, e => e.Value.ToList());
    }

    public bool AwaitsEdge()
    {
        lock (edgeLock) return edges is not null && edges.Values.Any(list => list.Any(e => e.End == 0 && e.Headers == 0));
    }
}
