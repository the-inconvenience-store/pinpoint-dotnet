namespace Pinpoint.Runtime;

/// <summary>Everything that runs under one root call, while it is being recorded.</summary>
sealed class Trace(long number, Inbound? inbound, SlotPool pool)
{
    /// <summary>Added to <see cref="pending"/> to close the trace; far below anything joins can bring back to 0.</summary>
    const long Closed = long.MinValue / 2;

    /// <summary>Counts up from 1 in the order traces started.</summary>
    public readonly long Number = number;
    public readonly DateTime Wall = DateTime.UtcNow;
    public readonly Inbound? Inbound = inbound;
    public int? Status;
    public bool Startup;
    public bool IsTest;
    /// <summary>When something last started or finished here. Only read to tell how long nothing has.</summary>
    public long LastActivity;
    /// <summary>When the last running call finished.</summary>
    public long QuietAt;
    /// <summary>
    /// The trace was written early because it had grown too large. What its calls still on a stack go on
    /// to call is not recorded; it is not new work and there is nothing to attach it to.
    /// </summary>
    public volatile bool Outgrown;
    /// <summary>1 while the writer has this trace in its queue.</summary>
    public int Queued;
    long pending;
    int count;
    Slot[] first = pool.Rent(SlotPool.FirstSize);
    volatile Slot[]?[] more = [];
    readonly object growing = new();
    Dictionary<int, List<Edge>>? edges;

    /// <summary>How many calls it has. The newest may not have been filled in yet.</summary>
    public int Count => Volatile.Read(ref count);

    public ref Slot this[int call]
    {
        get
        {
            if (call < SlotPool.FirstSize) return ref first[call];
            call -= SlotPool.FirstSize;
            return ref more[call / SlotPool.ChunkSize]![call % SlotPool.ChunkSize];
        }
    }

    /// <summary>Makes room for one more call and returns its place.</summary>
    public int Add()
    {
        var call = Interlocked.Increment(ref count) - 1;
        if (call >= SlotPool.FirstSize)
        {
            var chunk = (call - SlotPool.FirstSize) / SlotPool.ChunkSize;
            var chunks = more;
            if (chunk >= chunks.Length || chunks[chunk] is null) Grow(chunk);
        }
        return call;
    }

    void Grow(int chunk)
    {
        lock (growing)
        {
            var chunks = more;
            if (chunk >= chunks.Length) Array.Resize(ref chunks, Math.Max(chunk + 1, chunks.Length * 2));
            chunks[chunk] ??= pool.Rent(SlotPool.ChunkSize);
            more = chunks;
        }
    }

    /// <summary>
    /// Gives the calls' storage back once the trace is written. When it was closed with calls still
    /// running, those may yet report how they ended, so their storage must not become another trace's.
    /// </summary>
    public void Release(bool reuse)
    {
        var used = Count;
        Release(first, used, reuse);
        for (var i = 0; i < more.Length; i++) if (more[i] is { } chunk) Release(chunk, used - SlotPool.FirstSize - i * SlotPool.ChunkSize, reuse);
        if (!reuse) return;
        first = [];
        more = [];
    }

    void Release(Slot[] slots, int used, bool reuse)
    {
        used = Math.Min(used, slots.Length);
        if (reuse) pool.Return(slots, used);
        else
        {
            foreach (ref var slot in slots.AsSpan(0, used)) slot.Args = null;
            pool.Forget(slots.Length);
        }
    }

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

    public void AddEdge(int call, Edge edge)
    {
        lock (growing)
        {
            edges ??= [];
            if (!edges.TryGetValue(call, out var list)) edges[call] = list = [];
            list.Add(edge);
        }
    }

    /// <summary>A copy of the outgoing requests, by the call that sent them.</summary>
    public Dictionary<int, List<Edge>> Edges()
    {
        lock (growing) return edges is null ? [] : edges.ToDictionary(e => e.Key, e => e.Value.ToList());
    }

    public bool AwaitsEdge()
    {
        lock (growing) return edges is not null && edges.Values.Any(list => list.Any(e => e.End == 0 && e.Headers == 0));
    }
}
