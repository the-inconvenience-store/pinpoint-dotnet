using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Http;
using Pinpoint.Runtime;

namespace Pinpoint.StartupHook;

/// <summary>ASP.NET Core: every incoming request starts a trace.</summary>
sealed class InboundObserver : EventObserver
{
    const string Activity = "Microsoft.AspNetCore.Hosting.HttpRequestIn";
    const string Start = $"{Activity}.Start", Stop = $"{Activity}.Stop";

    readonly ConditionalWeakTable<HttpContext, Request> requests = [];

    public override bool IsEnabled(string name) => name is Activity or Start or Stop;

    protected override void On(string name, object payload)
    {
        if (payload is not HttpContext context || Tracer.Active is not { } recorder) return;
        if (name is Start)
        {
            var request = context.Request;
            requests.AddOrUpdate(context, recorder.BeginInbound(request.Method, $"{request.PathBase.ToUriComponent()}{request.Path.ToUriComponent()}{request.QueryString.ToUriComponent()}"));
        }
        else if (name is Stop && requests.TryGetValue(context, out var request))
        {
            // Servers reuse the context for the connection's next request.
            requests.Remove(context);
            recorder.EndInbound(request, context.Response.StatusCode);
        }
    }
}
