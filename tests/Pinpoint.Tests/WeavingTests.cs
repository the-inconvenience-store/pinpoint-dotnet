using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Xunit;
using static Pinpoint.Tests.WovenFixtures;

namespace Pinpoint.Tests;

[Collection(SharedRecorder.Name)]
public sealed class WeavingTests(WovenFixtures fixtures)
{
    [Fact]
    public void EveryWovenMethodCompiles()
    {
        foreach (var type in fixtures.Woven.GetTypes().Where(t => !t.ContainsGenericParameters))
            foreach (var method in type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                if (!method.IsAbstract && !method.ContainsGenericParameters) Assert.Null(Record.Exception(() => RuntimeHelpers.PrepareMethod(method.MethodHandle)));
    }

    [Fact]
    public async Task SyncMethodsDoWhatTheyDid()
    {
        var expected = Call(fixtures.Plain, "Syntax", "Run");
        Assert.Equal(expected, Call(fixtures.Woven, "Syntax", "Run"));

        var root = await fixtures.Trace("Syntax.Run");
        Assert.Equal("[Span{…}]", Args(root, "Syntax.Tail"));
        Assert.Equal("[5, <out>, 3]", Args(root, "Syntax.ReadIn"));
        Assert.Equal("[Pointer{…}]", Args(root, "Syntax.First"));
        Assert.Equal("[T{…}]", Args(root, "Syntax.LengthOf"));
        Assert.Equal("InvalidOperationException: failed a", Calls(root, "Syntax.Fail").First().GetProperty("err").GetString());
        Assert.Equal(5, Calls(root, "Syntax.Factorial").Count());
        Assert.Equal("120", Calls(root, "Syntax.Factorial").First().GetProperty("ret").GetString());
        Assert.Equal("\"explicit x\"", Assert.Single(Calls(root, "Explicit.Name")).GetProperty("ret").GetString());
        Assert.Equal(3, Calls(root, "Select→").Count());
        Assert.Equal(3, Calls(root, "Local").Count());
        Assert.Equal(3, Calls(root, "scale").Count());
    }

    [Fact]
    public async Task AsyncMethodsDoWhatTheyDid()
    {
        var expected = await (Task<string>)Call(fixtures.Plain, "Flow", "Run")!;
        Assert.Equal(expected, await (Task<string>)Call(fixtures.Woven, "Flow", "Run")!);

        var root = await fixtures.Trace("Flow.Run");
        Assert.All(Calls(root), call => Assert.False(call.TryGetProperty("open", out _)));
        // Four levels, each inside the one before it although they run on whatever thread is free.
        var nested = Calls(root, "Flow.Nested").First();
        foreach (var depth in Enumerable.Range(0, 4))
        {
            Assert.Equal($"[{3 - depth}]", nested.GetProperty("args").GetString());
            Assert.Equal($"{3 - depth}", nested.GetProperty("ret").GetString());
            if (depth < 3) nested = Assert.Single(nested.GetProperty("children").EnumerateArray());
        }
        Assert.Equal("InvalidOperationException: later", Assert.Single(Calls(root, "Flow.FailsLater")).GetProperty("err").GetString());
        Assert.Equal("\"hello you\"", Assert.Single(Calls(root, "greet")).GetProperty("ret").GetString());
        Assert.All(Calls(root, "Flow.Branch"), branch => Assert.Equal(branch.GetProperty("args").GetString(), Assert.Single(Calls(branch, "Flow.Leaf")).GetProperty("args").GetString()));
        Assert.Equal(8, Calls(root, "Flow.Branch").Count());
        Assert.Single(Calls(Assert.Single(Calls(root, "Flow.OnThreads")), "Flow.OnPool"));
        Assert.Equal(4, Calls(Assert.Single(Calls(root, "Flow.Hops")), "Flow.OnWorker").Count());
    }

    [Fact]
    public async Task ConstructorsAccessorsAndIteratorsDoWhatTheyDid()
    {
        Assert.Equal(Call(fixtures.Plain, "Members", "Run"), Call(fixtures.Woven, "Members", "Run"));

        var root = await fixtures.Trace("Members.Run");
        Assert.All(Calls(root), call => Assert.False(call.TryGetProperty("open", out _)));
        Assert.Equal(["[\"Ada\", 3]", "[\"Bob\", 5]", "[\"\", 1]"], Calls(root, "new Account").Select(c => c.GetProperty("args").GetString()), StringComparer.Ordinal);
        Assert.StartsWith("ArgumentException", Calls(root, "new Account").Last().GetProperty("err").GetString(), StringComparison.Ordinal);
        Assert.Equal("\"Ada/1\"", Assert.Single(Calls(root, "Account.Label")).GetProperty("ret").GetString());
        Assert.Equal("[12]", Calls(root, "Account.Limit=").ElementAt(1).GetProperty("args").GetString());
        // The getter that only returns a field, and a record's constructor, are not worth a call.
        Assert.Empty(Calls(root, "Account.Limit").Concat(Calls(root, "new Point")));
        Assert.Equal(["[3] 3 items 3", "[2] 2 items 2", "[2] 2 items 2", "[100] 1 item 1"], Calls(root, "Account.Entries").Select(c => $"{c.GetProperty("args").GetString()} {c.GetProperty("ret").GetString()} {Calls(c, "Account.Entry").Count()}"), StringComparer.Ordinal);
        Assert.Equal("InvalidOperationException: broken", Assert.Single(Calls(root, "Account.Broken")).GetProperty("err").GetString());
    }

    [Fact]
    public async Task AsyncIteratorsDoWhatTheyDid()
    {
        Assert.Equal(await (Task<string>)Call(fixtures.Plain, "Members", "RunLater")!, await (Task<string>)Call(fixtures.Woven, "Members", "RunLater")!);

        var root = await fixtures.Trace("Members.RunLater");
        Assert.All(Calls(root), call => Assert.False(call.TryGetProperty("open", out _)));
        var passes = Calls(root, "Members.Pages").ToList();
        Assert.Equal(["3 items", "1 item"], passes.Take(2).Select(c => c.GetProperty("ret").GetString()), StringComparer.Ordinal);
        Assert.Equal(["\"page 0\"", "\"page 1\"", "\"page 2\""], Calls(passes[0], "Members.Page").Select(c => c.GetProperty("ret").GetString()), StringComparer.Ordinal);
        Assert.Equal("InvalidOperationException: no pages", passes[2].GetProperty("err").GetString());
    }

    [Fact]
    public async Task ValuesNamedLikeSecretsAreNotRecorded()
    {
        Call(fixtures.Woven, "Members", "Run");
        await (Task<string>)Call(fixtures.Woven, "Members", "RunLater")!;
        var root = await fixtures.Trace("Members.Run");
        Assert.Equal("[\"Ada\", <masked>]", Args(root, "Members.SignIn"));
        Assert.Equal("<masked>", Calls(root, "Members.GetToken").First().GetProperty("ret").GetString());
        var later = await fixtures.Trace("Members.RunLater");
        Assert.Equal("<masked>", Assert.Single(Calls(later, "Members.GetTokenAsync")).GetProperty("ret").GetString());
    }

    [Fact]
    public async Task ExceptionsKeepTheirStackTrace()
    {
        var error = Assert.Throws<InvalidOperationException>(() => Call(fixtures.Woven, "Syntax", "Throw"));
        var frames = new StackTrace(error, fNeedFileInfo: true).GetFrames().Take(2).ToArray();
        Assert.Equal(["Deeper", "Throw"], frames.Select(f => f.GetMethod()!.Name), StringComparer.Ordinal);
        var root = await fixtures.Trace("Syntax.Throw");
        Assert.Equal(frames[1].GetFileLineNumber(), root.GetProperty("fn").GetProperty("line").GetInt32());
        Assert.EndsWith("Syntax.cs", frames[0].GetFileName(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PreviewsNeverRunGetters()
    {
        Call(fixtures.Woven, "Flow", "Preview");
        var call = Assert.Single(Calls(await fixtures.Trace("Flow.Preview"), "Flow.Inspect"));
        Assert.Equal("[LazyEntity{…}, Map(1)]", call.GetProperty("args").GetString());
        Assert.Equal("[LazyEntity{name:\"Ada\", …+1}, Map(1){\"mug\" => 2.50}]", call.GetProperty("full").GetProperty("args").GetString());
        // The count includes the describing just done.
        Assert.Equal(0, Call(fixtures.Woven, "Flow", "Preview"));
    }

    [Fact]
    public async Task ALoopIsCutIntoTraces()
    {
        using var stop = new CancellationTokenSource();
        var loop = (Task)Call(fixtures.Woven, "Flow", "Loop", stop.Token)!;
        Assert.True((await fixtures.Trace("Flow.Loop")).GetProperty("open").GetBoolean());
        // Rounds after the cut are new work.
        Assert.Equal(JsonValueKind.Object, (await fixtures.Trace("Flow.Round")).ValueKind);
        await stop.CancelAsync();
        await loop;
    }

    static string? Args(JsonElement root, string name) => Calls(root, name).First().GetProperty("args").GetString();
}
