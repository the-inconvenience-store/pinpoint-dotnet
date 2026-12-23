namespace Pinpoint.Runtime;

/// <summary>A call that is written in full.</summary>
sealed class Node(Site fn)
{
    public readonly Site Fn = fn;
    public double T;
    public double Dur;
    public bool Async;
    public bool Threw;
    public bool Open;
    public bool Late;
    public string Args = "";
    public string Out = "";
    public string? FullArgs;
    public string? FullOut;
    public List<Edge>? Edges;
    public int HiddenCalls;
    public readonly List<Node> Children = [];
    public List<Hidden>? HiddenGroups;
    public List<(Site Fn, int Calls)>? HiddenInside;
}
