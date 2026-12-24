namespace Pinpoint.Runtime;

/// <summary>A call that is written in full.</summary>
sealed class Node(int call, Site fn)
{
    public readonly int Call = call;
    public readonly Site Fn = fn;
    public double T;
    public double Dur;
    public bool Async;
    public bool Threw;
    public bool Open;
    public bool Late;
    /// <summary>Longer previews, held from when the call is begun to be written until it is finished.</summary>
    public string? FullArgs;
    public string? FullOut;
    public List<Edge>? Edges;
    public int HiddenCalls;
    public readonly List<Node> Children = [];
    public List<Hidden>? HiddenGroups;
    public List<(Site Fn, int Calls)>? HiddenInside;
}
