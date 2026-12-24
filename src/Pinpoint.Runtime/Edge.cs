namespace Pinpoint.Runtime;

/// <summary>One outgoing request or query. Times are Stopwatch timestamps; 0 is not set.</summary>
sealed class Edge(string kind, string method, string url)
{
    public readonly string Kind = kind;
    /// <summary>Set once more when a client only says at the end what it did.</summary>
    public string Method = method;
    public string Url = url;
    public long Start = Clock.Now;
    public long Headers;
    public long End;
    public int? Status;
    /// <summary>It succeeded, by something other than HTTP, which has no status code to show.</summary>
    public bool Succeeded;
    public string? Error;
    public string? Rpc;
    public string? ReqBody;
    public string? ResBody;
    /// <summary>Whether what comes back is to be described.</summary>
    public bool KeepsResponse;
}
