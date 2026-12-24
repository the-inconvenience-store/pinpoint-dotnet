using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;

namespace Pinpoint.Runtime;

/// <summary>
/// Describes values without running app code: fields are read, never properties, and only the
/// framework's own collections are enumerated. An entity whose getter would load from a database
/// shows what it holds now.
/// </summary>
sealed class Preview
{
    const int ShortDepth = 2, FullDepth = 8, FullChars = 20_000;
    const string LongLived = " [long-lived]";

    /// <summary>
    /// The trace each object was first shown in. One met again in a later trace (a client, a cache, a
    /// configuration) says nothing about that trace, so it is shown closed and marked.
    /// </summary>
    static readonly ConditionalWeakTable<object, object> FirstShown = [];

    /// <summary>Used for one preview after another.</summary>
    [ThreadStatic] static StringBuilder? spare;

    readonly StringBuilder text;
    readonly bool full;
    readonly long trace;
    /// <summary>What a full preview has shown already, once it has shown anything that could come again.</summary>
    HashSet<object>? seen;
    int left;
    /// <summary>How many instances with private state the value being described is inside.</summary>
    int within;

    int MaxString => full ? 4000 : 80;
    int MaxItems => full ? 100 : 4;
    int MaxFields => full ? 100 : 6;

    Preview(StringBuilder text, bool full, long trace)
    {
        this.text = text;
        this.full = full;
        this.trace = trace;
        left = full ? FullChars : int.MaxValue;
    }

    public static string Short(object? value) => Of(value, full: false, 0);

    /// <summary><paramref name="trace"/> is the trace being written, or 0 to open long-lived objects too.</summary>
    public static string Full(object? value, long trace) => Of(value, full: true, trace);

    static string Of(object? value, bool full, long trace)
    {
        // What calls without arguments and without a result have.
        if (value is null) return "null";
        if (value is object[] { Length: 0 }) return "[]";
        if (value is Undefined) return "undefined";
        var to = (spare ??= new StringBuilder()).Clear();
        new Preview(to, full, trace).Render(value, full ? FullDepth : ShortDepth);
        return to.ToString();
    }

    void Render(object? value, int depth)
    {
        if (left <= 0)
        {
            text.Append('…');
            return;
        }
        var start = text.Length;
        try
        {
            Describe(value, depth);
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or IndexOutOfRangeException or NullReferenceException or NotSupportedException)
        {
            // Another thread is changing it.
            text.Length = start;
            text.Append(TypeName(value!.GetType())).Append("{…}");
        }
        left -= text.Length - start;
    }

    void Describe(object? value, int depth)
    {
        if (value is null) text.Append("null");
        else if (value is string s) Quote(s);
        else if (value is Undefined) text.Append("undefined");
        else if (value is RefStruct unboxable) text.Append(unboxable.Text);
        else if (!Scalar(value)) Compound(value, depth);
    }

    void Compound(object value, int depth)
    {
        if (value is Delegate function) text.Append("ƒ ").Append(MethodName(function.Method.Name));
        else if (value is Exception error) Error(error);
        else if (value is Type described) text.Append("Type(").Append(TypeName(described)).Append(')');
        else if (value is Task task) Finished(task, depth);
        else if (value is byte[] bytes) text.Append("Uint8Array(").Append(bytes.Length).Append(')');
        else if (depth == 0) Closed(value, value.GetType());
        else Open(value, value.GetType(), depth);
    }

    void Open(object value, Type type, int depth)
    {
        if (!type.IsValueType)
        {
            if (trace != 0 && IsLongLived(value))
            {
                new Preview(text, full: false, 0).Render(value, ShortDepth);
                text.Append(LongLived);
                return;
            }
            if (full && !(seen ??= new HashSet<object>(ReferenceEqualityComparer.Instance)).Add(value))
            {
                Closed(value, type);
                return;
            }
        }
        if (value is Array array)
        {
            List(array, array.Length, depth);
            return;
        }
        var shape = Shape.Of(type);
        if (shape.IsCollection)
        {
            if (!Collection(value, shape, depth)) text.Append(shape.Name).Append("{…}");
        }
        else if (!shape.IsData && !full) text.Append(shape.Name).Append("{…}");
        else Fields(value, shape, depth);
    }

    /// <summary>A value at the depth limit: its type, and its size when it is a collection.</summary>
    void Closed(object value, Type type)
    {
        if (value is Array array) text.Append("Array(").Append(array.Length).Append(')');
        else if (value is IDictionary map && IsFrameworkCollection(type)) text.Append("Map(").Append(map.Count).Append(')');
        else if (value is ICollection list && IsFrameworkCollection(type)) text.Append("Array(").Append(list.Count).Append(')');
        else text.Append(TypeName(type)).Append("{…}");
    }

    bool IsLongLived(object value)
    {
        if (FirstShown.TryGetValue(value, out var first)) return (long)first != trace;
        FirstShown.AddOrUpdate(value, trace);
        return false;
    }

    bool Scalar(object value)
    {
        if (value is bool b) text.Append(b ? "true" : "false");
        else if (value is char c) Quote(new ReadOnlySpan<char>(in c));
        else if (value is Enum) text.Append(value);
        else if (value is DateTime or DateTimeOffset or DateOnly or TimeOnly) Quote(((IFormattable)value).ToString("O", CultureInfo.InvariantCulture));
        else if (value is TimeSpan or Guid or Version) Quote(value.ToString());
        else if (value is Uri uri) Quote(uri.OriginalString);
        else if (value is decimal or nint or nuint or Half or Int128 or UInt128 or System.Numerics.BigInteger || value.GetType().IsPrimitive) text.Append(CultureInfo.InvariantCulture, $"{value}");
        else return false;
        return true;
    }

    void Quote(ReadOnlySpan<char> value)
    {
        if (value.Length <= MaxString)
        {
            Json.Quote(text, value);
            return;
        }
        Json.Quote(text, value[..MaxString]);
        text.Insert(text.Length - 1, '…');
    }

    /// <summary>A task with its result, when it has one. Reading that of an unfinished task would wait for it.</summary>
    void Finished(Task task, int depth)
    {
        if (depth == 0 || !task.IsCompletedSuccessfully || ResultOf(task) is var result && result is Undefined)
        {
            text.Append("Task{…}");
            return;
        }
        text.Append("Task{Result:");
        Render(result, depth - 1);
        text.Append('}');
    }

    /// <summary>What a task that has succeeded holds; <see cref="Undefined"/> for one that holds nothing.</summary>
    public static object? ResultOf(Task task)
    {
        for (var type = task.GetType(); type is not null; type = type.BaseType)
        {
            if (!type.IsGenericType || type.GetGenericTypeDefinition() != typeof(Task<>)) continue;
            var result = type.GetProperty(nameof(Task<>.Result))!.GetValue(task);
            // What a plain Task is underneath.
            return result?.GetType().FullName is "System.Threading.Tasks.VoidTaskResult" ? Undefined.Value : result;
        }
        return Undefined.Value;
    }

    void Error(Exception error)
    {
        var start = text.Length;
        text.Append(TypeName(error.GetType())).Append(": ").Append(Message(error));
        if (!full) return;
        for (var inner = error.InnerException; inner is not null && text.Length - start < MaxString; inner = inner.InnerException) text.Append(" ← ").Append(TypeName(inner.GetType())).Append(": ").Append(Message(inner));
    }

    /// <summary>The message as given to the constructor: an app's exception may compute the property.</summary>
    static string Message(Exception error) =>
        IsFramework(error.GetType()) ? error.Message : Shape.MessageField.GetValue(error) as string ?? "";

    void List(IEnumerable items, int count, int depth)
    {
        text.Append('[');
        var shown = 0;
        if (count > 0)
        {
            foreach (var item in items)
            {
                if (shown == MaxItems || left <= 0) break;
                if (shown++ > 0) text.Append(", ");
                Render(item, depth - 1);
            }
        }
        End(shown, count, ']');
    }

    /// <summary>How many more there are than were shown, and the closing bracket.</summary>
    void End(int shown, int count, char bracket)
    {
        if (count > shown) text.Append(shown > 0 ? ", …+" : "…+").Append(count - shown);
        text.Append(bracket);
    }

    /// <summary>One of the framework's collections. False for a type that only wraps something unknown.</summary>
    bool Collection(object value, Shape shape, int depth)
    {
        // These hand out another collection's items, which may be the app's own type.
        if (shape.Wrapped is { } wrapped) Render(wrapped.GetValue(value), depth);
        else if (value is IDictionary map) Map(map, depth);
        else if (value is IEnumerable items && shape.Count is { } count) List(items, (int)count.GetValue(value)!, depth);
        else return false;
        return true;
    }

    void Map(IDictionary map, int depth)
    {
        text.Append("Map(").Append(map.Count).Append(')');
        if (!full) return;
        text.Append('{');
        var shown = 0;
        foreach (DictionaryEntry entry in map)
        {
            if (shown == MaxItems || left <= 0) break;
            if (shown++ > 0) text.Append(", ");
            Render(entry.Key, depth - 1);
            text.Append(" => ");
            Render(entry.Value, depth - 1);
        }
        End(shown, map.Count, '}');
    }

    void Fields(object value, Shape shape, int depth)
    {
        // The instance asked about is shown whole. One held inside it shows its fields and one level
        // into them; one inside that, its plain fields only. Data types are shown however deep they are.
        var outer = within;
        if (!shape.IsData)
        {
            within++;
            if (outer > 0) depth = Math.Min(depth, outer == 1 ? 2 : 1);
        }
        text.Append(shape.Name).Append('{');
        var shown = 0;
        foreach (var (name, field) in shape.Fields)
        {
            if (shown == MaxFields || left <= 0) break;
            var held = field.GetValue(value);
            if (held is Delegate) continue;
            if (shown++ > 0) text.Append(", ");
            text.Append(name).Append(':');
            Render(held, depth - 1);
        }
        within = outer;
        if (shown == 0 && shape.Total > 0) text.Append("…}");
        else End(shown, shape.Total, '}');
    }

    static bool IsFramework(Type type) => Shape.Of(type).IsFramework;

    /// <summary>System.Linq is left out on purpose: enumerating a query runs the app's lambdas.</summary>
    static bool IsFrameworkCollection(Type type) => Shape.Of(type).IsCollection;

    public static string TypeName(Type type)
    {
        var name = type.Name;
        if (name.StartsWith("<>f__AnonymousType", StringComparison.Ordinal)) return "";
        var arity = name.IndexOf('`', StringComparison.Ordinal);
        return arity > 0 ? name[..arity] : name;
    }

    /// <summary><c>Total</c> for a local function's <c>&lt;Outer&gt;g__Total|0_0</c>; <c>anon</c> for a lambda.</summary>
    static string MethodName(string name)
    {
        if (!name.StartsWith('<')) return name;
        var local = name.IndexOf(">g__", StringComparison.Ordinal);
        return local < 0 ? "anon" : name[(local + 4)..].Split('|')[0];
    }
}
