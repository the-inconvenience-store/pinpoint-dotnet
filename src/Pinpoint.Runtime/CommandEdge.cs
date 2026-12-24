using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text;

namespace Pinpoint.Runtime;

/// <summary>
/// Database commands, in the fields the trace format has: method <c>SQL</c>, the server and database as
/// the URL, the statement and its parameters as the request body and what was executed as the rpc name.
/// </summary>
static class CommandEdge
{
    const int MaxStatement = 64 * 1024;
    const int MaxParameter = 200;

    /// <summary>
    /// The providers whose commands are recorded where they are called, by assembly. The others say
    /// themselves what they do, and would be recorded twice.
    /// </summary>
    static readonly Dictionary<string, string> Silent = new(StringComparer.Ordinal)
    {
        ["Microsoft.Data.Sqlite"] = "sqlite",
        ["System.Data.SQLite"] = "sqlite",
        ["DuckDB.NET.Data"] = "duckdb",
        ["FirebirdSql.Data.FirebirdClient"] = "firebird",
        ["System.Data.Odbc"] = "odbc",
        ["System.Data.OleDb"] = "oledb",
    };

    public static Edge? Begin(DbCommand command, string method) =>
        command.GetType().Assembly.GetName().Name is { } provider && Silent.TryGetValue(provider, out var scheme) ? Of(command, scheme, method) : null;

    public static Edge Of(DbCommand command, string scheme, string? method)
    {
        var connection = command.Connection;
        // SQLite has one database, the file, and no name for one that is only in memory.
        var place = connection?.DataSource is { Length: > 0 } source ? source : ":memory:";
        var url = scheme is "sqlite" ? $"sqlite://{place}" : $"{scheme}://{connection?.DataSource}/{connection?.Database}";
        return new Edge("http", "SQL", url) { Rpc = method, ReqBody = Statement(command) };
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
