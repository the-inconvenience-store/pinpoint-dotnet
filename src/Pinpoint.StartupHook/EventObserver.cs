using System.Collections.Concurrent;
using System.Reflection;
using Pinpoint.Runtime;

namespace Pinpoint.StartupHook;

/// <summary>Receives the events of one diagnostic source. Whatever goes wrong here must not reach the app.</summary>
abstract class EventObserver : IObserver<KeyValuePair<string, object?>>
{
    static readonly ConcurrentDictionary<(Type, string), PropertyInfo?> Properties = new();

    /// <summary>Whether the app should raise an event. Sources skip the work of the ones nobody wants.</summary>
    public abstract bool IsEnabled(string name);

    protected abstract void On(string name, object payload);

    public void OnNext(KeyValuePair<string, object?> value)
    {
        if (value.Value is null) return;
        Output.Try(() => On(value.Key, value.Value));
    }

    public void OnCompleted() { }

    public void OnError(Exception error) { }

    /// <summary>A property of an event's payload, whose type is private to the library that raised it.</summary>
    protected static T? Get<T>(object payload, string name) where T : class =>
        Properties.GetOrAdd((payload.GetType(), name), static key => key.Item1.GetProperty(key.Item2))?.GetValue(payload) as T;
}
