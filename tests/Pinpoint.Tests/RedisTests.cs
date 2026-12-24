using System.Reflection;
using System.Text.Json;
using StackExchange.Redis;
using Xunit;
using static Pinpoint.Tests.WovenFixtures;

namespace Pinpoint.Tests;

[Collection(SharedRecorder.Name)]
public sealed class RedisTests(WovenFixtures fixtures) : IDisposable
{
    readonly FakeRedis server = new();

    Task<ConnectionMultiplexer> Connect() => ConnectionMultiplexer.ConnectAsync($"127.0.0.1:{server.Port}");

    [Fact]
    public async Task CommandsAreEdgesOfTheCallThatSentThem()
    {
        await using var connection = await Connect();
        var db = connection.GetDatabase(3);
        var expected = await (Task<string>)Call(fixtures.Plain, "RedisStore", "Run", db)!;
        Assert.Equal("True hello True 2 4 hello hello", expected);
        Assert.Equal(expected, await (Task<string>)Call(fixtures.Woven, "RedisStore", "Run", db)!);

        var edges = Edges(await fixtures.Trace("RedisStore.Run"));
        Assert.All(edges, edge =>
        {
            Assert.Equal("REDIS", Text(edge, "method"));
            Assert.Equal($"redis://127.0.0.1:{server.Port}/3", Text(edge, "url"));
            Assert.True(edge.GetProperty("tEnd").GetDouble() >= edge.GetProperty("t0").GetDouble());
        });
        Assert.Equal(
            [
                ("StringSetAsync", "\"greeting\", \"hello\", \"EX 60\"", "true"),
                ("StringGet", "\"greeting\"", "hello"),
                ("StringGetAsync", "\"missing\"", "(nil)"),
                ("StringGetAsync", "[\"greeting\", \"missing\"]", "[\"hello\", null]"),
                ("StringGetAsync", "\"binary\"", "(4 bytes)"),
                ("StringGetAsync", "\"greeting\"", "hello"),
            ],
            edges.Where(e => Text(e, "rpc") is not "ScriptEvaluateAsync").Select(e => (Text(e, "rpc"), Text(e, "reqBody"), Text(e, "resBody"))));
        var script = Assert.Single(edges, e => Text(e, "rpc") is "ScriptEvaluateAsync");
        Assert.EndsWith("{key:\"greeting\"}", Text(script, "reqBody"), StringComparison.Ordinal);
        Assert.Equal("hello", Text(script, "resBody"));
    }

    [Theory]
    [InlineData("Fail")]
    [InlineData("FailLater")]
    public async Task AFailedCommandHasItsError(string method)
    {
        await using var connection = await Connect();
        var result = Call(fixtures.Woven, "RedisStore", method, connection.GetDatabase());
        var message = result is Task<string> later ? await later : (string)result!;
        Assert.StartsWith("WRONGTYPE", message, StringComparison.Ordinal);
        Assert.Equal(message, Text(Assert.Single(Edges(await fixtures.Trace($"RedisStore.{method}"))), "error"));
    }

    [Fact]
    public async Task AStandInForADatabaseIsNotRedis()
    {
        var result = Call(fixtures.Woven, "RedisStore", "Fail", DispatchProxy.Create<IDatabase, Empty>());
        Assert.Equal("", result);
        var trace = await fixtures.Trace("RedisStore.Fail");
        Assert.Empty(Edges(trace));
    }

    static List<JsonElement> Edges(JsonElement root) => [.. Calls(root).Where(c => c.TryGetProperty("edges", out _)).SelectMany(c => c.GetProperty("edges").EnumerateArray()).OrderBy(e => e.GetProperty("t0").GetDouble())];

    static string? Text(JsonElement edge, string name) => edge.TryGetProperty(name, out var value) ? value.GetString() : null;

    public void Dispose() => server.Dispose();
}
