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

    public static StringBuilder Quote(StringBuilder to, ReadOnlySpan<char> text)
    {
        to.Append('"');
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            switch (ch)
            {
                case '"': to.Append("\\\""); break;
                case '\\': to.Append("\\\\"); break;
                case '\n': to.Append("\\n"); break;
                case '\r': to.Append("\\r"); break;
                case '\t': to.Append("\\t"); break;
                case '\b': to.Append("\\b"); break;
                case '\f': to.Append("\\f"); break;
                default:
                    if (char.IsHighSurrogate(ch) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])) to.Append(ch).Append(text[++i]);
                    else if (ch < ' ' || char.IsSurrogate(ch)) to.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                    else to.Append(ch);
                    break;
            }
        }
        return to.Append('"');
    }

    public static string Record(Trace trace, string? app, int calls, string? detail, TreeBuilder tree)
    {
        var to = new StringBuilder(1024);
        to.Append("{\"wall\":\"").Append(trace.Wall.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture)).Append('"');
        if (app is not null) Text(to, ",\"app\":", app);
        if (trace.Startup) to.Append(",\"startup\":true");
        if (trace.Inbound is { } inbound)
        {
            Text(to, ",\"inbound\":{\"method\":", inbound.Method);
            Data(to, ",\"url\":", inbound.Url).Append('}');
        }
        if (trace.Status is { } status) to.Append(",\"status\":").Append(status);
        to.Append(",\"calls\":").Append(calls).Append(",\"kept\":").Append(tree.Kept);
        if (detail is not null) Text(to, ",\"detail\":", detail);
        to.Append(",\"ms\":").Append(Number(tree.Last));
        if (tree.CutBodies > 0) to.Append(",\"cut\":").Append(tree.CutBodies);
        Text(to, ",\"name\":", tree.Name);
        to.Append(",\"tree\":");
        Tree(to, tree.Root, trace);
        return to.Append('}').ToString();
    }

    static StringBuilder Text(StringBuilder to, string key, string value) => Quote(to.Append(key), value);

    /// <summary>Text that comes from the app's data, without the credentials in it.</summary>
    static StringBuilder Data(StringBuilder to, string key, string value) => Text(to, key, Secrets.Hide(value));

    static StringBuilder Fn(StringBuilder to, Site site)
    {
        Text(to, "\"fn\":{\"file\":", site.File).Append(",\"line\":").Append(site.Line);
        return Text(to, ",\"name\":", site.Name).Append('}');
    }

    /// <summary>Iterative, so that deep recursion in the app cannot overflow the writer's stack.</summary>
    static void Tree(StringBuilder to, Node root, Trace trace)
    {
        var stack = new Stack<(Node Node, int Next)>();
        Head(to, root);
        stack.Push((root, 0));
        while (stack.TryPop(out var at))
        {
            if (at.Next < at.Node.Children.Count)
            {
                if (at.Next > 0) to.Append(',');
                stack.Push((at.Node, at.Next + 1));
                Head(to, at.Node.Children[at.Next]);
                stack.Push((at.Node.Children[at.Next], 0));
            }
            else Tail(to, at.Node, trace);
        }
    }

    static void Head(StringBuilder to, Node node)
    {
        Fn(to.Append('{'), node.Fn);
        to.Append(",\"t\":").Append(Number(node.T)).Append(",\"dur\":").Append(Number(node.Dur));
        if (node.Async) to.Append(",\"async\":true");
        Data(to, ",\"args\":", node.Args);
        Data(to, node.Threw ? ",\"err\":" : ",\"ret\":", node.Out);
        if (node.Open) to.Append(",\"open\":true");
        to.Append(",\"children\":[");
    }

    static void Tail(StringBuilder to, Node node, Trace trace)
    {
        to.Append(']');
        if (node.Edges is { Count: > 0 } edges)
        {
            to.Append(",\"edges\":[");
            for (var i = 0; i < edges.Count; i++) Edge(i > 0 ? to.Append(',') : to, edges[i], trace[0].Start);
            to.Append(']');
        }
        if (node.HiddenCalls > 0) to.Append(",\"hiddenCalls\":").Append(node.HiddenCalls);
        if (node.FullArgs is not null || node.FullOut is not null)
        {
            to.Append(",\"full\":{");
            if (node.FullArgs is not null) Data(to, "\"args\":", node.FullArgs);
            if (node.FullOut is not null) Data(to, node.FullArgs is null ? "\"out\":" : ",\"out\":", node.FullOut);
            to.Append('}');
        }
        if (node.Late) to.Append(",\"late\":true");
        if (node.HiddenGroups is { } groups)
        {
            to.Append(",\"hidden\":[");
            for (var i = 0; i < groups.Count; i++)
            {
                var group = groups[i];
                Fn(to.Append(i > 0 ? ",{" : "{"), group.Fn).Append(",\"calls\":").Append(group.Calls).Append(",\"ms\":").Append(Number(group.Ms));
                Sample(to, ",\"first\":", group.First);
                if (group.Last is { } last) Sample(to, ",\"last\":", last);
                to.Append('}');
            }
            to.Append(']');
        }
        if (node.HiddenInside is { } inside)
        {
            to.Append(",\"hiddenInside\":[");
            for (var i = 0; i < inside.Count; i++) Fn(to.Append(i > 0 ? ",{" : "{"), inside[i].Fn).Append(",\"calls\":").Append(inside[i].Calls).Append('}');
            to.Append(']');
        }
        to.Append('}');
    }

    static void Sample(StringBuilder to, string key, (string Args, string Ret) sample)
    {
        Data(to.Append(key), "{\"args\":", sample.Args);
        Data(to, ",\"ret\":", sample.Ret).Append('}');
    }

    static void Edge(StringBuilder to, Edge edge, long start)
    {
        string At(long ticks) => Number(Clock.Round(Clock.Ms(ticks - start)));
        Text(to, "{\"kind\":", edge.Kind);
        Text(to, ",\"method\":", edge.Method);
        Data(to, ",\"url\":", edge.Url).Append(",\"t0\":").Append(At(edge.Start));
        if (edge.Headers != 0) to.Append(",\"tHeaders\":").Append(At(edge.Headers));
        if (edge.End != 0) to.Append(",\"tEnd\":").Append(At(edge.End));
        if (edge.Status is { } status) to.Append(",\"status\":").Append(status);
        else if (edge.Succeeded) to.Append(",\"status\":\"ok\"");
        if (edge.Error is not null) Data(to, ",\"error\":", edge.Error);
        if (edge.Rpc is not null) Text(to, ",\"rpc\":", edge.Rpc);
        if (edge.ReqBody is not null) Data(to, ",\"reqBody\":", edge.ReqBody);
        if (edge.ResBody is not null) Data(to, ",\"resBody\":", edge.ResBody);
        to.Append('}');
    }

    public static string Meta(TraceStats stats, long calls, List<Site> sites)
    {
        var to = new StringBuilder(256 + sites.Count * 80);
        to.Append("{\n \"stats\": {\n  \"files\": ").Append(stats.Files)
            .Append(",\n  \"wrapped\": ").Append(stats.Wrapped)
            .Append(",\n  \"cacheHits\": 0,\n  \"skipped\": {");
        var separator = "";
        foreach (var (kind, count) in stats.Skipped)
        {
            Quote(to.Append(separator).Append("\n   "), kind).Append(": ").Append(count);
            separator = ",";
        }
        to.Append(stats.Skipped.Count > 0 ? "\n  }" : "}")
            .Append(",\n  \"unmapped\": ").Append(stats.Unmapped)
            .Append(",\n  \"transformMs\": 0,\n  \"roots\": ").Append(stats.Roots)
            .Append(",\n  \"late\": ").Append(stats.Late)
            .Append(",\n  \"orphanEdges\": ").Append(stats.OrphanEdges)
            .Append(",\n  \"overwritten\": 0")
            .Append(",\n  \"flushMsMax\": ").Append(Number(stats.FlushMsMax))
            .Append(",\n  \"calls\": ").Append(calls)
            .Append("\n },\n \"sites\": [");
        for (var i = 0; i < sites.Count; i++)
        {
            Quote(to.Append(i > 0 ? "," : "").Append("\n  {\n   \"file\": "), sites[i].File).Append(",\n   \"line\": ").Append(sites[i].Line);
            Quote(to.Append(",\n   \"name\": "), sites[i].Name).Append("\n  }");
        }
        return to.Append("\n ]\n}").ToString();
    }
}
