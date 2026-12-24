using System.Diagnostics;
using System.Globalization;
using Pinpoint.Runtime;

namespace Pinpoint.StartupHook;

/// <summary>
/// Clients that describe what they do as activities with OpenTelemetry's tags: databases and message
/// brokers. What they send is an edge, and a message or hub call they receive starts a trace.
/// </summary>
static class ActivityObserver
{
    const string Ours = "pinpoint", Server = "pinpoint.server";

    /// <summary>
    /// Only these: listening makes a source create its activities, and an app's own are its business.
    /// Names that end in a dot stand for all that start with them.
    /// </summary>
    static readonly string[] Sources =
    [
        "Npgsql", "MySqlConnector", "connector-net", "ClickHouse.Driver", "MongoDB.Driver", "Oracle.ManagedDataAccess.Core",
        "RabbitMQ.Client.Publisher", "RabbitMQ.Client.Subscriber", "Azure.Messaging.", "Microsoft.AspNetCore.SignalR.Server",
    ];

    static readonly ActivityListener Listener = new()
    {
        ShouldListenTo = static source => Array.Exists(Sources, name => name.EndsWith('.') ? source.Name.StartsWith(name, StringComparison.Ordinal) : source.Name.Equals(name, StringComparison.Ordinal)),
        Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
        ActivityStarted = static activity => Output.Try(() => Started(activity)),
        ActivityStopped = static activity => Output.Try(() => Stopped(activity)),
    };

    public static void Listen() => ActivitySource.AddActivityListener(Listener);

    /// <summary>The edge that what an activity does is already part of: a query, for the request that carries it.</summary>
    public static Edge? Covering(Activity? activity, out Activity? owner)
    {
        for (owner = activity; owner is not null; owner = owner.Parent) if (owner.GetCustomProperty(Ours) is Edge edge) return edge;
        return null;
    }

    /// <summary>Notes which server an operation went to. Some clients only say so of the commands it consists of.</summary>
    public static void WentTo(Activity owner, string server) => owner.SetCustomProperty(Server, server);

    static void Started(Activity activity)
    {
        if (Tracer.Active is not { } recorder) return;
        if (activity.Kind is ActivityKind.Server or ActivityKind.Consumer)
        {
            var name = Tag(activity, "messaging.destination.name", "rpc.method") ?? activity.DisplayName;
            var service = Tag(activity, "rpc.service") is { } of ? $"/{of}" : "";
            activity.SetCustomProperty(Ours, recorder.BeginInbound(System(activity), $"{service}/{name}"));
        }
        else if (activity.Kind is ActivityKind.Client or ActivityKind.Producer && Covering(activity.Parent, out _) is null)
        {
            var edge = new Edge("http", System(activity), activity.Source.Name);
            if (recorder.AddEdge(edge)) activity.SetCustomProperty(Ours, edge);
        }
    }

    static void Stopped(Activity activity)
    {
        var error = activity.Status == ActivityStatusCode.Error ? Problem(activity) : null;
        var server = Tag(activity, "server.address", "net.peer.name");
        if (server is not null && Tag(activity, "server.port", "net.peer.port") is { } port) server = $"{server}:{port}";
        if (activity.GetCustomProperty(Ours) is Request request) Tracer.Active?.EndInbound(request, error is null ? 200 : 500);
        else if (activity.GetCustomProperty(Ours) is Edge edge)
        {
            var system = Tag(activity, "db.system.name", "db.system", "messaging.system") ?? activity.Source.Name;
            var operation = Tag(activity, "db.operation.name", "db.operation", "messaging.operation.name", "messaging.operation") ?? activity.DisplayName;
            edge.Method = System(activity);
            edge.Url = $"{system}://{server ?? activity.GetCustomProperty(Server)}/{Tag(activity, "db.namespace", "db.name", "messaging.destination.name")}";
            edge.Rpc = operation.Equals(system, StringComparison.Ordinal) ? null : operation;
            edge.ReqBody = Tag(activity, "db.query.text", "db.statement") ?? edge.ReqBody ?? Tag(activity, "db.collection.name", "messaging.rabbitmq.destination.routing_key");
            if (Tag(activity, "db.response.returned_rows", "db.npgsql.rows", "db.clickhouse.result_rows") is { } rows) edge.ResBody = $"{rows} rows";
            edge.Error = error;
            edge.Succeeded = error is null;
            edge.End = Clock.Now;
        }
        else if (server is not null && Covering(activity.Parent, out var owner) is not null) WentTo(owner!, server);
    }

    static string Problem(Activity activity)
    {
        foreach (var occurrence in activity.Events)
            foreach (var (name, value) in occurrence.Tags)
                if (name is "exception.message" && value is string message) return message;
        return activity.StatusDescription ?? Tag(activity, "error.type") ?? "failed";
    }

    /// <summary>What stands where a request has its method: SQL, or the name of a system that has no such language.</summary>
    static string System(Activity activity) => Tag(activity, "db.system.name", "db.system", "messaging.system", "rpc.system")?.ToUpperInvariant() switch
    {
        null => activity.Source.Name.Split('.')[0].ToUpperInvariant(),
        "MONGODB" => "MONGO",
        { } system when Tag(activity, "db.system.name", "db.system") is null => system,
        _ => "SQL",
    };

    /// <summary>The first of these tags that is set. Their names have changed over time, and clients differ.</summary>
    static string? Tag(Activity activity, params ReadOnlySpan<string> names)
    {
        foreach (var name in names) if (Convert.ToString(activity.GetTagItem(name), CultureInfo.InvariantCulture) is { Length: > 0 } value) return value;
        return null;
    }
}
