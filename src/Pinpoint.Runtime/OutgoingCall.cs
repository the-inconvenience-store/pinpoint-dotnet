using System.Data.Common;

namespace Pinpoint.Runtime;

/// <summary>Calls to libraries that do not say what they send, reported by the code the weaver puts around them.</summary>
static class OutgoingCall
{
    public static Edge? Begin(Recorder recorder, object target, string method, object?[] args)
    {
        var edge = target switch
        {
            DbCommand command => CommandEdge.Begin(command, method),
            _ when method.StartsWith("Produce", StringComparison.Ordinal) => KafkaEdge.Begin(recorder, target, method, args),
            _ => RedisEdge.Begin(recorder, target, method, args),
        };
        if (edge is null || !recorder.AddEdge(edge)) return null;
        edge.KeepsResponse = recorder.Bodies;
        return edge;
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
            if (edge.KeepsResponse && result is not DbDataReader) edge.ResBody = RedisEdge.Response(result);
        }
        finally
        {
            // Last: the trace may be written as soon as it is set.
            edge.Succeeded = true;
            edge.End = now;
        }
    }
}
