namespace Pinpoint.Runtime;

/// <summary>Quick calls to one method from the same parent: a count, with the first and last as samples.</summary>
sealed class Hidden(Site fn)
{
    public readonly Site Fn = fn;
    public int Calls;
    public double Ms;
    public (string Args, string Ret) First;
    public (string Args, string Ret)? Last;
}
