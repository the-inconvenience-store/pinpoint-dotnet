using System.Collections;
using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;

namespace Pinpoint.Runtime;

/// <summary>
/// StackExchange.Redis: every command is an edge, in the fields the trace format has: method
/// <c>REDIS</c>, the server and database as the URL, the method called (<c>StringGetAsync</c>) as the rpc
/// name, its arguments as the request body and what it returned as the response body. The library is
/// only known by name here, since the app decides which version is loaded.
/// </summary>
static class RedisEdge
{
    const string Library = "StackExchange.Redis";
    const int MaxBody = 64 * 1024;

    static readonly ConcurrentDictionary<Type, bool> ConnectionTypes = new();
    static readonly ConditionalWeakTable<object, string> Urls = [];

    /// <summary>Null when nothing is sent: the target is a test's stand-in, or no trace is open.</summary>
    public static Edge? Begin(Recorder recorder, object target, string method, object?[] args)
    {
        // A script is given the database it is to run on.
        var connection = IsConnection(target) ? target : Array.Find(args, IsConnection);
        if (connection is null) return null;
        var body = recorder.Bodies ? Request(target, connection, args) : null;
        var edge = new Edge("http", "REDIS", Urls.GetValue(connection, Url)) { Rpc = method, ReqBody = body, KeepsResponse = recorder.Bodies };
        return recorder.AddEdge(edge) ? edge : null;
    }

    public static void End(Edge edge, object? result)
    {
        if (result is not Task task) Finish(edge, result);
        else if (task.IsCompleted) Finish(edge, task);
        else _ = task.ContinueWith(static (done, state) => Output.Try(() => Finish((Edge)state!, done)), edge, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    public static void Fail(Edge edge, Exception? error)
    {
        edge.Error = error?.Message ?? "failed";
        edge.End = Clock.Now;
    }

    static void Finish(Edge edge, Task task)
    {
        if (task.IsFaulted) Fail(edge, task.Exception.InnerException);
        else if (task.IsCanceled) Fail(edge, new OperationCanceledException("canceled"));
        else Finish(edge, Preview.ResultOf(task));
    }

    static void Finish(Edge edge, object? result)
    {
        var now = Clock.Now;
        try
        {
            if (edge.KeepsResponse) edge.ResBody = Response(result);
        }
        finally
        {
            // Last: the trace may be written as soon as it is set.
            edge.Succeeded = true;
            edge.End = now;
        }
    }

    static bool IsLibrary(Type type) => string.Equals(type.Assembly.GetName().Name, Library, StringComparison.Ordinal);

    static bool IsConnection(object? value) =>
        value is not null && ConnectionTypes.GetOrAdd(value.GetType(), static type => IsLibrary(type) && type.GetInterface($"{Library}.IRedisAsync") is not null);

    static string Url(object connection)
    {
        // Through the interfaces: the classes implement some of these explicitly.
        object? Read(string of, string property) => connection.GetType().GetInterface($"{Library}.{of}")?.GetProperty(property)?.GetValue(connection);
        if (Read("IServer", "EndPoint") is EndPoint server) return $"redis://{Address(server)}";
        var multiplexer = Read("IRedisAsync", "Multiplexer");
        var endpoints = multiplexer?.GetType().GetInterface($"{Library}.IConnectionMultiplexer")?.GetMethod("GetEndPoints", [typeof(bool)])?.Invoke(multiplexer, [true]) as EndPoint[] ?? [];
        var servers = string.Join(',', endpoints.Select(Address));
        return Read("IDatabase", "Database") is int database ? $"redis://{servers}/{database}" : $"redis://{servers}";
    }

    static string Address(EndPoint endpoint) => endpoint is DnsEndPoint dns ? $"{dns.Host}:{dns.Port}" : endpoint.ToString() ?? "";

    static string Request(object target, object connection, object?[] args)
    {
        var text = new StringBuilder();
        var given = Array.FindAll(args, a => !ReferenceEquals(a, connection));
        // Optional arguments left at their default say nothing.
        var count = given.Length;
        while (count > 0 && IsDefault(given[count - 1])) count--;
        if (!ReferenceEquals(target, connection)) text.Append(Property(target, "OriginalScript")).Append(count > 0 ? "\n-- " : "");
        Items(text, given.Take(count));
        return Cut(text);
    }

    /// <summary>Null, or a default flag or option. A trailing 0 or false is a value the app chose.</summary>
    static bool IsDefault(object? value) =>
        value is null || value.GetType() is { IsValueType: true } type && (type.IsEnum || IsLibrary(type)) && value.Equals(Activator.CreateInstance(type));

    static string? Response(object? result)
    {
        if (result is Undefined or RefStruct) return null;
        if (result is null || IsNull(result)) return "(nil)";
        if (IsScalar(result)) return Cut(new StringBuilder(Content(result, quoted: false)));
        var text = new StringBuilder();
        Append(text, result);
        return Cut(text);
    }

    static void Items(StringBuilder to, IEnumerable items)
    {
        var separator = "";
        foreach (var item in items)
        {
            if (to.Length > MaxBody) return;
            to.Append(separator);
            Append(to, item);
            separator = ", ";
        }
    }

    static void Append(StringBuilder to, object? value)
    {
        if (value is null || IsNull(value)) to.Append("null");
        else if (value is string text) Json.Quote(to, text.AsSpan(0, Math.Min(text.Length, MaxBody)));
        else if (value is byte[] bytes) to.Append('(').Append(bytes.Length).Append(" bytes)");
        else if (value is Array || value is IList && value.GetType().Namespace is "System.Collections.Generic") List(to, (IEnumerable)value);
        // The parameters of a script. The compiler wrote its getters, so reading them runs no app code.
        else if (value.GetType().Name.StartsWith("<>f__AnonymousType", StringComparison.Ordinal)) Members(to, value);
        else if (value is Enum || !IsLibrary(value.GetType())) to.Append(Preview.Full(value, 0));
        else if (IsScalar(value)) to.Append(Content(value, quoted: true));
        else if (Results(value) is { } results) List(to, results);
        // HashEntry, SortedSetEntry, a subscription: the library's own description.
        else if (value.GetType().GetMethod(nameof(ToString), Type.EmptyTypes)!.DeclaringType!.Assembly == value.GetType().Assembly) Json.Quote(to, value.ToString());
        else if (value.GetType().IsValueType) Members(to, value);
        else to.Append(Preview.TypeName(value.GetType())).Append("{…}");
    }

    static void List(StringBuilder to, IEnumerable items)
    {
        to.Append('[');
        Items(to, items);
        to.Append(']');
    }

    static void Members(StringBuilder to, object value)
    {
        to.Append('{');
        var separator = "";
        foreach (var property in value.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.GetIndexParameters().Length > 0 || property.PropertyType.IsByRefLike) continue;
            to.Append(separator).Append(property.Name).Append(':');
            Append(to, property.GetValue(value));
            separator = ", ";
        }
        to.Append('}');
    }

    /// <summary>One string or number, as opposed to several.</summary>
    static bool IsScalar(object value)
    {
        var type = value.GetType();
        if (!IsLibrary(type)) return value is string;
        return type.Name is "RedisKey" or "RedisValue" or "RedisChannel" || IsResult(type) && Results(value) is null;
    }

    static bool IsResult(Type type)
    {
        for (var at = type; at is not null; at = at.BaseType) if (at.FullName is $"{Library}.RedisResult") return true;
        return false;
    }

    /// <summary>The items of a RedisResult that is a list, or null for anything else.</summary>
    static IEnumerable<object?>? Results(object value)
    {
        var type = value.GetType();
        if (!IsResult(type) || Property(value, "Length") is not (int and >= 0 and var count) || type.GetProperty("Item", [typeof(int)]) is not { } item) return null;
        return Enumerable.Range(0, count).Select(i => item.GetValue(value, [i]));
    }

    static bool IsNull(object value) => IsLibrary(value.GetType()) && Property(value, "IsNull") is true;

    static object? Property(object value, string name) => value.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance)?.GetValue(value);

    static string Content(object value, bool quoted)
    {
        var text = value.ToString() ?? "";
        // Serialized or compressed data, which is not text in any encoding.
        if (text.AsSpan().IndexOf('\uFFFD') >= 0 || text.Any(ch => char.IsControl(ch) && ch is not ('\t' or '\r' or '\n')))
            return value.GetType().GetMethod("Length", Type.EmptyTypes)?.Invoke(value, null) is long length ? $"({length} bytes)" : "(binary)";
        return quoted ? Json.Quote(new StringBuilder(), text.AsSpan(0, Math.Min(text.Length, MaxBody))).ToString() : text;
    }

    static string Cut(StringBuilder text) => text.Length > MaxBody ? $"{text.ToString(0, MaxBody)}…" : text.ToString();
}
