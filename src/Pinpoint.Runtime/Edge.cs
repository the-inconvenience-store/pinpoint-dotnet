namespace Pinpoint.Runtime;

/// <summary>One outgoing request or query. Times are Stopwatch timestamps; 0 is not set.</summary>
sealed class Edge(string kind, string method, string url)
{
    public readonly string Kind = kind;
    public readonly string Method = method;
    public readonly string Url = url;
    public long Start = Clock.Now;
    public long Headers;
    public long End;
    public int? Status;
    public string? Error;
    public string? Rpc;
    public string? ReqBody;
    public string? ResBody;
    /// <summary>Whether what comes back is to be described.</summary>
    public bool KeepsResponse;
}
