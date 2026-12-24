namespace Pinpoint.Runtime;

/// <summary>Confluent.Kafka, which reports nothing itself: every message produced is an edge.</summary>
static class KafkaEdge
{
    const string Library = "Confluent.Kafka";

    /// <summary>The first argument is the topic, or the topic and partition; the second the message.</summary>
    public static Edge? Begin(Recorder recorder, object producer, string method, object?[] args)
    {
        if (args.Length < 2 || !string.Equals(producer.GetType().Assembly.GetName().Name, Library, StringComparison.Ordinal)) return null;
        var topic = args[0] is string name ? name : args[0]?.ToString();
        var body = recorder.Bodies && args[1] is { } message ? $"{Preview.Full(Read(message, "Key"), 0)}\n{Preview.Full(Read(message, "Value"), 0)}" : null;
        return new Edge("http", "KAFKA", $"kafka://{topic}") { Rpc = method, ReqBody = body };
    }

    static object? Read(object message, string property) => message.GetType().GetProperty(property)?.GetValue(message);
}
