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

    readonly bool full;
    readonly long trace;
    readonly HashSet<object>? seen;
    int left;
    /// <summary>How many instances with private state the value being described is inside.</summary>
    int within;

    int MaxString => full ? 4000 : 80;
    int MaxItems => full ? 100 : 4;
    int MaxFields => full ? 100 : 6;

    Preview(bool full, long trace)
    {
        this.full = full;
        this.trace = trace;
        left = full ? FullChars : int.MaxValue;
        if (full) seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
    }

    public static string Short(object? value) => new Preview(full: false, 0).Render(value, ShortDepth);

    /// <summary><paramref name="trace"/> is the trace being written, or 0 to open long-lived objects too.</summary>
    public static string Full(object? value, long trace) => new Preview(full: true, trace).Render(value, FullDepth);

    string Render(object? value, int depth)
    {
        if (left <= 0) return "…";
        string text;
        try
        {
            text = Describe(value, depth);
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or IndexOutOfRangeException or NullReferenceException or NotSupportedException)
        {
            // Another thread is changing it.
            text = $"{TypeName(value!.GetType())}{{…}}";
        }
        left -= text.Length;
        return text;
    }

    string Describe(object? value, int depth)
    {
        if (value is null) return "null";
        if (value is string s) return Quote(s);
        if (value is Undefined) return "undefined";
        if (value is RefStruct unboxable) return unboxable.Text;
        if (Scalar(value) is { } scalar) return scalar;
        var type = value.GetType();
        if (value is Delegate function) return $"ƒ {MethodName(function.Method.Name)}";
        if (value is Exception error) return Error(error);
        if (value is Type described) return $"Type({TypeName(described)})";
        if (value is Task task) return Finished(task, depth);
        if (value is byte[] bytes) return $"Uint8Array({bytes.Length})";
        if (depth == 0) return Closed(value, type);
        if (!type.IsValueType)
        {
            if (trace != 0 && IsLongLived(value)) return Short(value) + LongLived;
            if (seen?.Add(value) == false) return Closed(value, type);
        }
        if (value is Array array) return List(array, array.Length, depth);
        if (IsFrameworkCollection(type)) return Collection(value, type, depth) ?? $"{TypeName(type)}{{…}}";
        var shape = Shape.Of(type);
        if (!shape.IsData && !full) return $"{shape.Name}{{…}}";
        return Fields(value, shape, depth);
    }

    /// <summary>A value at the depth limit: its type, and its size when it is a collection.</summary>
    static string Closed(object value, Type type) => value switch
    {
        Array array => $"Array({array.Length})",
        IDictionary map when IsFrameworkCollection(type) => $"Map({map.Count})",
        ICollection list when IsFrameworkCollection(type) => $"Array({list.Count})",
        _ => $"{TypeName(type)}{{…}}",
    };

    bool IsLongLived(object value)
    {
        if (FirstShown.TryGetValue(value, out var first)) return (long)first != trace;
        FirstShown.AddOrUpdate(value, trace);
        return false;
    }

    string? Scalar(object value) => value switch
    {
        bool b => b ? "true" : "false",
        char c => Quote(c.ToString()),
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        float f => f.ToString("R", CultureInfo.InvariantCulture),
        Enum e => e.ToString(),
        DateTime or DateTimeOffset or DateOnly or TimeOnly => Quote(((IFormattable)value).ToString("O", CultureInfo.InvariantCulture)),
        TimeSpan or Guid or Version => Quote(value.ToString()!),
        Uri uri => Quote(uri.OriginalString),
        nint or nuint or Half or Int128 or UInt128 or System.Numerics.BigInteger => ((IFormattable)value).ToString(null, CultureInfo.InvariantCulture),
        IConvertible number when value.GetType().IsPrimitive || value is decimal => number.ToString(CultureInfo.InvariantCulture),
        _ => null,
    };

    string Quote(string text) => Json.Quote(new StringBuilder(), text.Length > MaxString ? string.Concat(text.AsSpan(0, MaxString), "…") : text).ToString();

    /// <summary>A task with its result, when it has one. Reading that of an unfinished task would wait for it.</summary>
    string Finished(Task task, int depth)
    {
        if (depth == 0 || !task.IsCompletedSuccessfully) return "Task{…}";
        var result = ResultOf(task);
        return result is Undefined ? "Task{…}" : $"Task{{Result:{Render(result, depth - 1)}}}";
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

    string Error(Exception error)
    {
        var text = $"{TypeName(error.GetType())}: {Message(error)}";
        if (!full) return text;
        var chain = new StringBuilder(text);
        for (var inner = error.InnerException; inner is not null && chain.Length < MaxString; inner = inner.InnerException) chain.Append(CultureInfo.InvariantCulture, $" ← {TypeName(inner.GetType())}: {Message(inner)}");
        return chain.ToString();
    }

    /// <summary>The message as given to the constructor: an app's exception may compute the property.</summary>
    static string Message(Exception error) =>
        IsFramework(error.GetType()) ? error.Message : Shape.MessageField.GetValue(error) as string ?? "";

    string List(IEnumerable items, int count, int depth)
    {
        var text = new StringBuilder("[");
        var shown = 0;
        if (count > 0)
        {
            foreach (var item in items)
            {
                if (shown == MaxItems || left <= 0) break;
                if (shown++ > 0) text.Append(", ");
                text.Append(Render(item, depth - 1));
            }
        }
        if (count > shown) text.Append(shown > 0 ? ", " : "").Append("…+").Append(count - shown);
        return text.Append(']').ToString();
    }

    /// <summary>One of the framework's collections, or null for a type that only wraps something unknown.</summary>
    string? Collection(object value, Type type, int depth)
    {
        // These hand out another collection's items, which may be the app's own type.
        if (Shape.Of(type).Wrapped is { } wrapped) return Render(wrapped.GetValue(value), depth);
        if (value is IDictionary map)
        {
            if (!full) return $"Map({map.Count})";
            var text = new StringBuilder($"Map({map.Count}){{");
            var shown = 0;
            foreach (DictionaryEntry entry in map)
            {
                if (shown == MaxItems || left <= 0) break;
                if (shown++ > 0) text.Append(", ");
                text.Append(Render(entry.Key, depth - 1)).Append(" => ").Append(Render(entry.Value, depth - 1));
            }
            if (map.Count > shown) text.Append(shown > 0 ? ", " : "").Append("…+").Append(map.Count - shown);
            return text.Append('}').ToString();
        }
        if (value is not IEnumerable items || Shape.Of(type).Count is not { } count) return null;
        return List(items, (int)count.GetValue(value)!, depth);
    }

    string Fields(object value, Shape shape, int depth)
    {
        // The instance asked about is shown whole. One held inside it shows its fields and one level
        // into them; one inside that, its plain fields only. Data types are shown however deep they are.
        var outer = within;
        if (!shape.IsData)
        {
            within++;
            if (outer > 0) depth = Math.Min(depth, outer == 1 ? 2 : 1);
        }
        var text = new StringBuilder(shape.Name).Append('{');
        var shown = 0;
        foreach (var (name, field) in shape.Fields)
        {
            if (shown == MaxFields || left <= 0) break;
            var held = field.GetValue(value);
            if (held is Delegate) continue;
            if (shown++ > 0) text.Append(", ");
            text.Append(name).Append(':').Append(Render(held, depth - 1));
        }
        within = outer;
        if (shown == 0 && shape.Total > 0) return $"{shape.Name}{{…}}";
        if (shape.Total > shown) text.Append(shown > 0 ? ", " : "").Append("…+").Append(shape.Total - shown);
        return text.Append('}').ToString();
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
