using System.Runtime.CompilerServices;
using Pinpoint.Runtime;

namespace Pinpoint.StartupHook;

/// <summary>HttpClient: every outgoing request is an edge on the call that sent it.</summary>
sealed class HttpClientObserver(bool bodies) : EventObserver
{
    const string Activity = "System.Net.Http.HttpRequestOut";
    const string Start = $"{Activity}.Start", Stop = $"{Activity}.Stop", Failed = "System.Net.Http.Exception";

    sealed record Sent(Edge Edge, HttpContent? Content, BodyCapture? Capture, bool IsPart);

    readonly ConditionalWeakTable<HttpRequestMessage, Sent> sent = [];

    public override bool IsEnabled(string name) => name is Activity or Start or Stop or Failed;

    protected override void On(string name, object payload)
    {
        if (Get<HttpRequestMessage>(payload, "Request") is not { } request) return;
        if (name is Start) OnStart(request);
        else if (sent.TryGetValue(request, out var started))
        {
            if (name is Failed && !started.IsPart) started.Edge.Error = Get<Exception>(payload, "Exception")?.Message;
            else if (name is Stop) OnStop(request, started, Get<HttpResponseMessage>(payload, "Response"));
        }
    }

    void OnStart(HttpRequestMessage request)
    {
        // A query to a database that speaks HTTP is recorded as that; the request tells where it went and what it was.
        var edge = ActivityObserver.Covering(System.Diagnostics.Activity.Current, out var owner);
        var isPart = edge is not null;
        if (isPart) ActivityObserver.WentTo(owner!, request.RequestUri?.Authority ?? "");
        edge ??= new Edge("http", request.Method.Method, request.RequestUri?.ToString() ?? "");
        if (!isPart && Tracer.Active?.AddEdge(edge) != true) return;
        var content = request.Content;
        BodyCapture? capture = null;
        if (bodies && content is not null)
        {
            capture = new BodyCapture(content.Headers);
            request.Content = new TeeContent(content, capture, static () => { });
        }
        sent.AddOrUpdate(request, new Sent(edge, content, capture, isPart));
    }

    void OnStop(HttpRequestMessage request, Sent started, HttpResponseMessage? response)
    {
        sent.Remove(request);
        // The app gets its own content back: it may look at it, or send the request again.
        if (started.Capture is not null) request.Content = started.Content;
        var edge = started.Edge;
        // The last one counts: a client may ask the server for its version first.
        edge.ReqBody = started.Capture?.Text() ?? edge.ReqBody;
        if (started.IsPart) return;
        edge.Rpc = JsonRpc.Method(edge.ReqBody);
        if (response is null)
        {
            edge.Error ??= "canceled";
            edge.End = Clock.Now;
            return;
        }
        edge.Status = (int)response.StatusCode;
        edge.Headers = Clock.Now;
        // An upgraded connection's content is its two-way stream.
        if (!bodies || response.Content is null || edge.Status == 101 || request.Method == HttpMethod.Connect)
        {
            edge.End = edge.Headers;
            return;
        }
        var capture = new BodyCapture(response.Content.Headers);
        response.Content = new TeeContent(response.Content, capture, () =>
        {
            edge.ResBody = capture.Text();
            edge.End = Clock.Now;
        });
    }
}
