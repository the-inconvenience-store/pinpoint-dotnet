using System.Data.Common;
using System.Runtime.CompilerServices;
using Pinpoint.Runtime;

namespace Pinpoint.StartupHook;

/// <summary>Microsoft.Data.SqlClient and System.Data.SqlClient: every command is an edge.</summary>
sealed class SqlObserver : EventObserver
{
    readonly ConditionalWeakTable<DbCommand, Edge> running = [];

    // "Microsoft.Data.SqlClient.WriteCommandBefore", or the same after "System.Data.SqlClient.".
    public override bool IsEnabled(string name) => name.Contains(".WriteCommand", StringComparison.Ordinal);

    protected override void On(string name, object payload)
    {
        if (Get<DbCommand>(payload, "Command") is not { } command) return;
        if (name.EndsWith("Before", StringComparison.Ordinal))
        {
            var edge = CommandEdge.Of(command, "mssql", Get<string>(payload, "Operation"));
            if (Tracer.Active?.AddEdge(edge) == true) running.AddOrUpdate(command, edge);
        }
        else if (running.TryGetValue(command, out var edge))
        {
            running.Remove(command);
            edge.Error = Get<Exception>(payload, "Exception")?.Message;
            edge.Succeeded = edge.Error is null;
            edge.End = Clock.Now;
        }
    }
}
