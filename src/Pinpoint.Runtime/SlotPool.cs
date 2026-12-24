namespace Pinpoint.Runtime;

/// <summary>
/// The arrays traces keep their calls in: a small one that is enough for most traces, and larger ones
/// for those that go on. Used again once a trace is written, so a steady load allocates none.
/// </summary>
sealed class SlotPool
{
    public const int FirstSize = 32, ChunkSize = 1024;
    const int KeptFirst = 1024, KeptChunks = 64;

    readonly Stack<Slot[]> first = [];
    readonly Stack<Slot[]> chunks = [];
    long rented;

    /// <summary>How many calls there is room for in the arrays that are in use.</summary>
    public long Rented => Volatile.Read(ref rented);

    public Slot[] Rent(int size)
    {
        Interlocked.Add(ref rented, size);
        var kept = size == FirstSize ? first : chunks;
        lock (kept) if (kept.TryPop(out var slots)) return slots;
        return new Slot[size];
    }

    /// <summary>Takes back an array of which the first <paramref name="used"/> slots were filled.</summary>
    public void Return(Slot[] slots, int used)
    {
        Array.Clear(slots, 0, used);
        var (kept, most) = slots.Length == FirstSize ? (first, KeptFirst) : (chunks, KeptChunks);
        lock (kept) if (kept.Count < most) kept.Push(slots);
        Forget(slots.Length);
    }

    /// <summary>An array is left to the garbage collector, because calls that have not finished may still write to it.</summary>
    public void Forget(int size) => Interlocked.Add(ref rented, -size);
}
