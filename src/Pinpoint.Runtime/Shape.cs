using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;

namespace Pinpoint.Runtime;

/// <summary>What a preview needs to know about a type, worked out once.</summary>
sealed class Shape
{
    static readonly ConcurrentDictionary<Type, Shape> Known = new();
    public static readonly FieldInfo MessageField = typeof(Exception).GetField("_message", BindingFlags.Instance | BindingFlags.NonPublic)!;

    public string Name { get; }
    public bool IsFramework { get; }
    public bool IsCollection { get; }
    /// <summary>Every field is a public field or the storage of an auto property: a record, a DTO, a tuple.</summary>
    public bool IsData { get; }
    /// <summary>The fields worth showing, under the names the source gives them.</summary>
    public IReadOnlyList<(string Name, FieldInfo Field)> Fields { get; }
    /// <summary>How many fields there are, shown or not.</summary>
    public int Total { get; }
    /// <summary>For Collection&lt;T&gt; and the read-only wrappers: the field that holds the real collection.</summary>
    public FieldInfo? Wrapped { get; }
    public PropertyInfo? Count { get; }

    public static Shape Of(Type type) => Known.GetOrAdd(type, static t => new Shape(t));

    Shape(Type type)
    {
        Name = Preview.TypeName(type);
        var assembly = type.Assembly.GetName().Name ?? "";
        IsFramework = assembly is "mscorlib" || assembly.StartsWith("System.", StringComparison.Ordinal) || assembly.StartsWith("Microsoft.", StringComparison.Ordinal);
        IsCollection = typeof(IEnumerable).IsAssignableFrom(type) && (assembly is "System.Private.CoreLib" || assembly.StartsWith("System.Collections", StringComparison.Ordinal));
        if (IsCollection)
        {
            Count = type.GetProperty("Count", typeof(int)) ?? type.GetProperty("Length", typeof(int));
            if (type.Namespace is "System.Collections.ObjectModel") Wrapped = Field(type, "items") ?? Field(type, "list") ?? Field(type, "m_dictionary") ?? Field(type, "_set");
        }

        var all = new List<FieldInfo>();
        for (var at = type; at is not null && at != typeof(object) && at != typeof(ValueType); at = at.BaseType)
            all.InsertRange(0, at.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly).Where(f => !f.FieldType.IsPointer && !f.FieldType.IsFunctionPointer));
        Total = all.Count;
        var open = all.Where(f => f.IsPublic || f.Name.StartsWith('<')).ToList();
        IsData = open.Count == all.Count && all.Count > 0;
        // Of the private ones only plain values: the rest is plumbing (services, locks, caches).
        Fields = [.. open.Concat(all.Where(f => !open.Contains(f) && IsPlain(f.FieldType))).Select(f => (SourceName(f.Name), f))];
    }

    static FieldInfo? Field(Type type, string name)
    {
        for (var at = type; at is not null; at = at.BaseType)
            if (at.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly) is { } field) return field;
        return null;
    }

    static bool IsPlain(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        return type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(decimal) || type == typeof(Guid)
            || type == typeof(DateTime) || type == typeof(DateTimeOffset) || type == typeof(DateOnly) || type == typeof(TimeOnly) || type == typeof(TimeSpan);
    }

    /// <summary><c>Total</c> for the auto property field <c>&lt;Total&gt;k__BackingField</c>.</summary>
    static string SourceName(string name) => name.StartsWith('<') && name.IndexOf('>', StringComparison.Ordinal) is > 1 and var end ? name[1..end] : name;
}
