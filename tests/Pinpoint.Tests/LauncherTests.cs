using Pinpoint.Runtime;
using Pinpoint.Tool;
using Xunit;

namespace Pinpoint.Tests;

public sealed class LauncherTests : IDisposable
{
    readonly string directory = Directory.CreateTempSubdirectory("pinpoint-launcher").FullName;

    [Fact]
    public void HooksThatAreSetAlreadyAreKept()
    {
        var variables = Launcher.Variables("/files", directory, name => name is "DOTNET_STARTUP_HOOKS" ? "/other.dll" : null);
        Assert.Equal($"{Path.Combine("/files", "Pinpoint.StartupHook.dll")}{Path.PathSeparator}/other.dll", variables["DOTNET_STARTUP_HOOKS"]);
        Assert.Equal(Path.Combine("/files", "Pinpoint.targets"), variables["CustomAfterMicrosoftCommonTargets"]);
    }

    [Fact]
    public void TracesGoWhereTheCommandIsRunUnlessSomethingSaysOtherwise()
    {
        var below = Directory.CreateDirectory(Path.Combine(directory, "a", "b")).FullName;
        Assert.Equal(Path.Combine(below, "traces.jsonl"), Launcher.Variables("/files", below, _ => null)["PINPOINT_OUT"]);
        Assert.DoesNotContain("PINPOINT_OUT", Launcher.Variables("/files", below, name => name is "PINPOINT_CONFIG" ? "x" : null).Keys, StringComparer.Ordinal);
        File.WriteAllText(Path.Combine(directory, "pinpoint.json"), "{}");
        Assert.DoesNotContain("PINPOINT_OUT", Launcher.Variables("/files", below, _ => null).Keys, StringComparer.Ordinal);
    }

    [Theory]
    [InlineData("--version", 0)]
    [InlineData("no-such-command-here", 1)]
    public void AChildProcessGivesItsExitCode(string argument, int expected) =>
        Assert.Equal(expected, Launcher.Start(["dotnet", argument], []));

    [Fact]
    public void AProgramThatDoesNotExistIsReported() => Assert.Equal(127, Launcher.Start([Path.Combine(directory, "missing")], []));

    /// <summary>As on Windows, except that there the default sharing already keeps other writers out.</summary>
    [Fact]
    public async Task LinesAppendedTogetherStayWhole()
    {
        var file = Path.Combine(directory, "deep", "traces.jsonl");
        await Task.WhenAll(Enumerable.Range(0, 8).Select(writer => Task.Run(() =>
        {
            for (var i = 0; i < 50; i++) Output.AppendShared(file, [.. Enumerable.Repeat((byte)('a' + writer), 2000), (byte)'\n'], FileShare.None);
        })));
        var lines = await File.ReadAllLinesAsync(file);
        Assert.Equal(400, lines.Length);
        Assert.All(lines, line => Assert.True(line.Length == 2000 && line.Distinct().Count() == 1));
    }

    public void Dispose() => Directory.Delete(directory, recursive: true);
}
