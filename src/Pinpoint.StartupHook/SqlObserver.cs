using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Pinpoint.Runtime;

namespace Pinpoint.StartupHook;

/// <summary>
/// Microsoft.Data.SqlClient and System.Data.SqlClient: every command is an edge, in the fields the
/// trace format has: method <c>SQL</c>, the server and database as the URL, the statement as the
/// request body and what was executed (<c>ExecuteReader</c>) as the rpc name.
/// </summary>
sealed class SqlObserver : EventObserver
{
    const int MaxStatement = 64 * 1024;
    const int MaxParameter = 200;

    readonly ConditionalWeakTable<DbCommand, Edge> running = [];

    // "Microsoft.Data.SqlClient.WriteCommandBefore", or the same after "System.Data.SqlClient.".
    public override bool IsEnabled(string name) => name.Contains(".WriteCommand", StringComparison.Ordinal);

    protected override void On(string name, object payload)
    {
        if (Get<DbCommand>(payload, "Command") is not { } command) return;
        if (name.EndsWith("Before", StringComparison.Ordinal))
        {
            var connection = command.Connection;
            var edge = new Edge("http", "SQL", $"mssql://{connection?.DataSource}/{connection?.Database}") { Rpc = Get<string>(payload, "Operation"), ReqBody = Statement(command) };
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

    static string Statement(DbCommand command)
    {
        var text = new StringBuilder(command.CommandType == CommandType.StoredProcedure ? "EXEC " : "").Append(command.CommandText);
        foreach (DbParameter parameter in command.Parameters)
        {
            if (text.Length > MaxStatement) break;
            var value = Convert.ToString(parameter.Value is DBNull or null ? "NULL" : parameter.Value, CultureInfo.InvariantCulture) ?? "";
            text.Append(CultureInfo.InvariantCulture, $"\n-- {parameter.ParameterName} = {(value.Length > MaxParameter ? $"{value.AsSpan(0, MaxParameter)}…" : value)}");
        }
        return text.Length > MaxStatement ? $"{text.ToString(0, MaxStatement)}…" : text.ToString();
    }
}
