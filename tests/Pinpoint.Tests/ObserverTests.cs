using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Xunit;
using static Pinpoint.Tests.WovenFixtures;

namespace Pinpoint.Tests;

[Collection(SharedRecorder.Name)]
public sealed class ObserverTests(WovenFixtures fixtures)
{
    [Fact]
    public async Task ARequestIsATraceWithTheRequestsItSends()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        using var client = new HttpClient();
        app.MapPost("/outer/{id}", async (string id) => Results.Text(await ((Task<string>)Call(fixtures.Woven, "Remote", "Ask", client, "/inner")!).ConfigureAwait(false), statusCode: 202));
        app.MapPost("/inner", async (HttpRequest request) =>
        {
            using var reader = new StreamReader(request.Body);
            return Results.Text($"{{\"length\":{(await reader.ReadToEndAsync().ConfigureAwait(false)).Length},\"access_token\":\"opaque\"}}", "application/json", statusCode: 418);
        });
        await app.StartAsync();
        client.BaseAddress = new Uri(app.Urls.First());

        using var sent = new StringContent("");
        using var response = await client.PostAsync(new Uri("/outer/7?token=abc&page=2", UriKind.Relative), sent);
        Assert.Equal("418 {\"length\":39,\"access_token\":\"opaque\"}", await response.Content.ReadAsStringAsync());

        var trace = await fixtures.Find(t => t.TryGetProperty("inbound", out var inbound) && inbound.GetProperty("url").GetString()!.StartsWith("/outer/7", StringComparison.Ordinal));
        Assert.Equal("/outer/7?token=<masked>&page=2", trace.GetProperty("inbound").GetProperty("url").GetString());
        Assert.Equal(202, trace.GetProperty("status").GetInt32());
        var edge = Assert.Single(Edges(trace.GetProperty("tree")));
        Assert.Equal("Remote.Ask", Assert.Single(Calls(trace.GetProperty("tree")), c => c.TryGetProperty("edges", out _)).GetProperty("fn").GetProperty("name").GetString());
        Assert.Equal(("POST", $"{client.BaseAddress}inner", 418), (Text(edge, "method"), Text(edge, "url"), edge.GetProperty("status").GetInt32()));
        Assert.Equal("{\"question\":\"why\",\"password\":\"<masked>\"}", Text(edge, "reqBody"));
        Assert.Equal("{\"length\":39,\"access_token\":\"<masked>\"}", Text(edge, "resBody"));
    }

    [Fact]
    public async Task ARequestThatCannotBeSentHasItsError()
    {
        using var client = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:1") };
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => (Task<string>)Call(fixtures.Woven, "Remote", "Ask", client, "/nobody")!);
        var root = await fixtures.Trace("Remote.Ask");
        Assert.Equal(error.Message, Text(Assert.Single(Edges(root)), "error"));
        Assert.StartsWith("HttpRequestException", root.GetProperty("err").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SqlClientCommandsAreEdges()
    {
        using var source = new DiagnosticListener("SqlClientDiagnosticListener");
        await using var connection = new SqliteConnection("Data Source=server");
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM users WHERE id = @id";
        command.Parameters.AddWithValue("@id", 7);
        Call(fixtures.Woven, "Remote", "Run", () =>
        {
            source.Write("Microsoft.Data.SqlClient.WriteCommandBefore", new { Command = command, Operation = "ExecuteReader" });
            source.Write("Microsoft.Data.SqlClient.WriteCommandAfter", new { Command = command, Operation = "ExecuteReader" });
            source.Write("Microsoft.Data.SqlClient.WriteCommandBefore", new { Command = command, Operation = "ExecuteScalar" });
            source.Write("Microsoft.Data.SqlClient.WriteCommandError", new { Command = command, Exception = new InvalidOperationException("no such table") });
        });
        var edges = Edges(await fixtures.Trace("Remote.Run"));
        Assert.Equal(["ExecuteReader ok ", "ExecuteScalar  no such table"], edges.Select(e => $"{Text(e, "rpc")} {Text(e, "status")} {Text(e, "error")}"), StringComparer.Ordinal);
        Assert.All(edges, e => Assert.Equal(("SQL", "mssql://server/main", "SELECT name FROM users WHERE id = @id\n-- @id = 7"), (Text(e, "method"), Text(e, "url"), Text(e, "reqBody"))));
    }

    [Fact]
    public async Task SqliteCommandsAreRecordedWhereTheyAreCalled()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var expected = await (Task<string>)Call(fixtures.Plain, "Remote", "Query", connection)!;
        Assert.Equal(expected, await (Task<string>)Call(fixtures.Woven, "Remote", "Query", connection)!);
        var edges = Edges(await fixtures.Trace("Remote.Query"));
        Assert.Equal(("sqlite://:memory:", "SELECT @a + 1\n-- @a = 41", "42", "ok"), (Text(edges[0], "url"), Text(edges[0], "reqBody"), Text(edges[0], "resBody"), Text(edges[0], "status")));
        Assert.Contains("nothing", Text(edges[1], "error"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ClientsThatPublishActivitiesAreEdges()
    {
        using var source = new ActivitySource("Npgsql");
        Call(fixtures.Woven, "Remote", "Run", () =>
        {
            var query = source.StartActivity("query", ActivityKind.Client);
            query!.SetTag("db.system.name", "postgresql").SetTag("server.address", "db").SetTag("server.port", 5432).SetTag("db.namespace", "shop").SetTag("db.query.text", "SELECT 1").Dispose();
            using var failed = source.StartActivity("query", ActivityKind.Client);
            failed!.SetTag("db.system", "postgresql").SetTag("db.statement", "SELEC").SetStatus(ActivityStatusCode.Error, "syntax error");
        });
        var edges = Edges(await fixtures.Trace("Remote.Run"));
        Assert.Equal(("SQL", "postgresql://db:5432/shop", "SELECT 1", "ok"), (Text(edges[0], "method"), Text(edges[0], "url"), Text(edges[0], "reqBody"), Text(edges[0], "status")));
        Assert.Equal(("SQL", "SELEC", "syntax error"), (Text(edges[1], "method"), Text(edges[1], "reqBody"), Text(edges[1], "error")));
    }

    [Fact]
    public async Task AReceivedMessageStartsATrace()
    {
        using var source = new ActivitySource("RabbitMQ.Client.Subscriber");
        using (source.StartActivity("deliver", ActivityKind.Consumer, default(ActivityContext), [new("messaging.system", "rabbitmq"), new("messaging.destination.name", "orders")])) Call(fixtures.Woven, "Remote", "Run", () => { });
        var trace = await fixtures.Find(t => t.TryGetProperty("inbound", out var inbound) && inbound.GetProperty("method").ValueEquals("RABBITMQ"));
        Assert.Equal(("/orders", 200), (trace.GetProperty("inbound").GetProperty("url").GetString(), trace.GetProperty("status").GetInt32()));
        Assert.Single(Calls(trace.GetProperty("tree"), "Remote.Run"));
    }
}
