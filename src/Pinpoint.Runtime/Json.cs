using System.Globalization;
using System.Text;

namespace Pinpoint.Runtime;

/// <summary>
/// Writes the trace format. By hand because the readers depend on details of JSON.stringify: no spaces,
/// <c>tree</c> last (headers are read up to <c>,"tree":{</c>), and only what must be escaped escaped
/// (<c>pinpoint find</c> searches the raw line).
/// </summary>
static class Json
{
    public static string Number(double value) => value.ToString("0.################", CultureInfo.InvariantCulture);

    /// <summary>How a character is written in a JSON string when it cannot be written as it is; otherwise null.</summary>
    public static string? Escape(char ch) => ch switch
    {
        '"' => "\\\"",
        '\\' => "\\\\",
        '\n' => "\\n",
        '\r' => "\\r",
        '\t' => "\\t",
        '\b' => "\\b",
        '\f' => "\\f",
        _ when ch < ' ' || char.IsSurrogate(ch) => $"\\u{(int)ch:x4}",
        _ => null,
    };

    /// <summary>A JSON string inside described text, which is itself escaped again when it is written.</summary>
    public static StringBuilder Quote(StringBuilder to, ReadOnlySpan<char> text)
    {
        to.Append('"');
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])) to.Append(text[i]).Append(text[++i]);
            else if (Escape(text[i]) is { } escaped) to.Append(escaped);
            else to.Append(text[i]);
        }
        return to.Append('"');
    }

    public static void Record(Utf8Text to, Trace trace, string? app, int calls, string? detail, TreeBuilder tree)
    {
        to.Append("{\"wall\":\""u8).Append(trace.Wall).Append('"');
        if (app is not null) Text(to, ",\"app\":"u8, app);
        if (trace.Startup) to.Append(",\"startup\":true"u8);
        if (trace.Inbound is { } inbound)
        {
            Text(to, ",\"inbound\":{\"method\":"u8, inbound.Method);
            Data(to, ",\"url\":"u8, inbound.Url).Append('}');
        }
        if (trace.Status is { } status) to.Append(",\"status\":"u8).Append(status);
        to.Append(",\"calls\":"u8).Append(calls).Append(",\"kept\":"u8).Append(tree.Kept);
        if (detail is not null) Text(to, ",\"detail\":"u8, detail);
        to.Append(",\"ms\":"u8).AppendMs(tree.Last);
        if (tree.CutBodies > 0) to.Append(",\"cut\":"u8).Append(tree.CutBodies);
        Text(to, ",\"name\":"u8, tree.Name);
        to.Append(",\"tree\":"u8);
        Tree(to, tree, trace);
        to.Append("}\n"u8);
    }

    static Utf8Text Text(Utf8Text to, ReadOnlySpan<byte> key, string value) => to.Append(key).Quote(value);

    /// <summary>Text that comes from the app's data, without the credentials in it.</summary>
    static Utf8Text Data(Utf8Text to, ReadOnlySpan<byte> key, string value) => Text(to, key, Secrets.Hide(value));

    /// <summary>Iterative, so that deep recursion in the app cannot overflow the writer's stack.</summary>
    static void Tree(Utf8Text to, TreeBuilder tree, Trace trace)
    {
        var stack = new Stack<(Node Node, int Next)>();
        Head(to, tree.Root, tree);
        stack.Push((tree.Root, 0));
        while (stack.TryPop(out var at))
        {
            if (at.Next < at.Node.Children.Count)
            {
                if (at.Next > 0) to.Append(',');
                stack.Push((at.Node, at.Next + 1));
                Head(to, at.Node.Children[at.Next], tree);
                stack.Push((at.Node.Children[at.Next], 0));
            }
            else Tail(to, at.Node, tree, trace);
        }
    }

    static void Head(Utf8Text to, Node node, TreeBuilder tree)
    {
        var (args, result) = tree.Describe(node);
        to.Append('{').Append(node.Fn.Json);
        to.Append(",\"t\":"u8).AppendMs(node.T).Append(",\"dur\":"u8).AppendMs(node.Dur);
        if (node.Async) to.Append(",\"async\":true"u8);
        Data(to, ",\"args\":"u8, args);
        Data(to, node.Threw ? ",\"err\":"u8 : ",\"ret\":"u8, result);
        if (node.Open) to.Append(",\"open\":true"u8);
        to.Append(",\"children\":["u8);
    }

    static void Tail(Utf8Text to, Node node, TreeBuilder tree, Trace trace)
    {
        to.Append(']');
        if (node.Edges is { Count: > 0 } edges)
        {
            to.Append(",\"edges\":["u8);
            for (var i = 0; i < edges.Count; i++) Edge(i > 0 ? to.Append(',') : to, edges[i], trace[0].Start);
            to.Append(']');
        }
        if (node.HiddenCalls > 0) to.Append(",\"hiddenCalls\":"u8).Append(node.HiddenCalls);
        if (node.FullArgs is not null || node.FullOut is not null)
        {
            to.Append(",\"full\":{"u8);
            if (node.FullArgs is not null) Data(to, "\"args\":"u8, node.FullArgs);
            if (node.FullOut is not null) Data(to, node.FullArgs is null ? "\"out\":"u8 : ",\"out\":"u8, node.FullOut);
            to.Append('}');
            node.FullArgs = node.FullOut = null;
        }
        if (node.Late) to.Append(",\"late\":true"u8);
        if (node.HiddenGroups is { } groups)
        {
            to.Append(",\"hidden\":["u8);
            for (var i = 0; i < groups.Count; i++)
            {
                var group = groups[i];
                to.Append(i > 0 ? ",{"u8 : "{"u8).Append(group.Fn.Json).Append(",\"calls\":"u8).Append(group.Calls).Append(",\"ms\":"u8).AppendMs(group.Ms);
                Sample(to, ",\"first\":"u8, tree.Sample(group.First));
                if (group.Calls > 1) Sample(to, ",\"last\":"u8, tree.Sample(group.Last));
                to.Append('}');
            }
            to.Append(']');
        }
        if (node.HiddenInside is { } inside)
        {
            to.Append(",\"hiddenInside\":["u8);
            for (var i = 0; i < inside.Count; i++) to.Append(i > 0 ? ",{"u8 : "{"u8).Append(inside[i].Fn.Json).Append(",\"calls\":"u8).Append(inside[i].Calls).Append('}');
            to.Append(']');
        }
        to.Append('}');
    }

    static void Sample(Utf8Text to, ReadOnlySpan<byte> key, (string Args, string Ret) sample)
    {
        Data(to.Append(key), "{\"args\":"u8, sample.Args);
        Data(to, ",\"ret\":"u8, sample.Ret).Append('}');
    }

    static void Edge(Utf8Text to, Edge edge, long start)
    {
        double At(long ticks) => Clock.Round(Clock.Ms(ticks - start));
        Text(to, "{\"kind\":"u8, edge.Kind);
        Text(to, ",\"method\":"u8, edge.Method);
        Data(to, ",\"url\":"u8, edge.Url).Append(",\"t0\":"u8).AppendMs(At(edge.Start));
        if (edge.Headers != 0) to.Append(",\"tHeaders\":"u8).AppendMs(At(edge.Headers));
        if (edge.End != 0) to.Append(",\"tEnd\":"u8).AppendMs(At(edge.End));
        if (edge.Status is { } status) to.Append(",\"status\":"u8).Append(status);
        else if (edge.Succeeded) to.Append(",\"status\":\"ok\""u8);
        if (edge.Error is not null) Data(to, ",\"error\":"u8, edge.Error);
        if (edge.Rpc is not null) Text(to, ",\"rpc\":"u8, edge.Rpc);
        if (edge.ReqBody is not null) Data(to, ",\"reqBody\":"u8, edge.ReqBody);
        if (edge.ResBody is not null) Data(to, ",\"resBody\":"u8, edge.ResBody);
        to.Append('}');
    }

    public static Utf8Text Meta(TraceStats stats, long calls, List<Site> sites)
    {
        var to = new Utf8Text();
        to.Append("{\n \"stats\": {\n  \"files\": "u8).Append(stats.Files)
            .Append(",\n  \"wrapped\": "u8).Append(stats.Wrapped)
            .Append(",\n  \"cacheHits\": 0,\n  \"skipped\": {"u8);
        var first = true;
        foreach (var (kind, count) in stats.Skipped.OrderBy(s => s.Key, StringComparer.Ordinal))
        {
            to.Append(first ? "\n   "u8 : ",\n   "u8).Quote(kind).Append(": "u8).Append(count);
            first = false;
        }
        to.Append(first ? "}"u8 : "\n  }"u8)
            .Append(",\n  \"unmapped\": "u8).Append(stats.Unmapped)
            .Append(",\n  \"transformMs\": 0,\n  \"roots\": "u8).Append(stats.Roots)
            .Append(",\n  \"late\": "u8).Append(stats.Late)
            .Append(",\n  \"orphanEdges\": "u8).Append(stats.OrphanEdges)
            .Append(",\n  \"overwritten\": 0"u8)
            .Append(",\n  \"flushMsMax\": "u8).AppendMs(stats.FlushMsMax)
            .Append(",\n  \"calls\": "u8).Append(calls)
            .Append("\n },\n \"sites\": ["u8);
        for (var i = 0; i < sites.Count; i++)
        {
            to.Append(i > 0 ? ",\n  {\n   \"file\": "u8 : "\n  {\n   \"file\": "u8).Quote(sites[i].File).Append(",\n   \"line\": "u8).Append(sites[i].Line)
                .Append(",\n   \"name\": "u8).Quote(sites[i].Name).Append("\n  }"u8);
        }
        return to.Append("\n ]\n}"u8);
    }
}
