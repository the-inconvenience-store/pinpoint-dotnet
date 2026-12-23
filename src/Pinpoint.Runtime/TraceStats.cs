namespace Pinpoint.Runtime;

/// <summary>What the recorder counts, for <c>.meta.json</c>.</summary>
sealed class TraceStats
{
    public int Files;
    public int Wrapped;
    public int Unmapped;
    public readonly SortedDictionary<string, int> Skipped = new(StringComparer.Ordinal);
    public int Roots;
    public int Late;
    public int OrphanEdges;
    public int Overwritten;
    public double FlushMsMax;
}
