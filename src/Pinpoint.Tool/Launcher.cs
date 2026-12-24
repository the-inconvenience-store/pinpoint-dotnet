using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Pinpoint.Tool;

/// <summary>Runs a command with recording on. All that takes is setting these variables.</summary>
static partial class Launcher
{
    const int NotFound = 127;

    public static Dictionary<string, string> Variables(string files, string directory, Func<string, string?> current)
    {
        var hook = Path.Combine(files, "Pinpoint.StartupHook.dll");
        var variables = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["CustomAfterMicrosoftCommonTargets"] = Path.Combine(files, "Pinpoint.targets"),
            ["DOTNET_STARTUP_HOOKS"] = current("DOTNET_STARTUP_HOOKS") is { Length: > 0 } others ? $"{hook}{Path.PathSeparator}{others}" : hook,
        };
        // A test host works in its output directory, so without a pinpoint.json to say otherwise the traces go here.
        if (string.IsNullOrEmpty(current("PINPOINT_OUT")) && string.IsNullOrEmpty(current("PINPOINT_CONFIG")) && !IsConfigured(directory)) variables["PINPOINT_OUT"] = Path.Combine(directory, "traces.jsonl");
        return variables;
    }

    static bool IsConfigured(string? directory)
    {
        for (; directory is not null; directory = Path.GetDirectoryName(directory)) if (File.Exists(Path.Combine(directory, "pinpoint.json"))) return true;
        return false;
    }

    public static int Run(string[] command, Dictionary<string, string> variables)
    {
        // Becoming the command leaves nothing in between: it gets signals and the terminal as it would have.
        if (!OperatingSystem.IsWindows()) Become(command, variables);
        return Start(command, variables);
    }

    /// <summary>Returns only if the command cannot be run.</summary>
    static void Become(string[] command, Dictionary<string, string> variables)
    {
        var environment = Environment.GetEnvironmentVariables().Cast<DictionaryEntry>().ToDictionary(e => (string)e.Key, e => (string?)e.Value, StringComparer.Ordinal);
        foreach (var (name, value) in variables) environment[name] = value;
        var program = Find(command[0], Environment.GetEnvironmentVariable("PATH") ?? "");
        _ = Execute(program, [.. command, null], [.. environment.Select(e => $"{e.Key}={e.Value}"), null]);
    }

    static string Find(string program, string path)
    {
        if (program.Contains('/', StringComparison.Ordinal)) return program;
        return path.Split(':', StringSplitOptions.RemoveEmptyEntries).Select(directory => Path.Combine(directory, program)).FirstOrDefault(File.Exists) ?? program;
    }

    /// <summary>Runs the command as a child process and returns its exit code.</summary>
    public static int Start(string[] command, Dictionary<string, string> variables)
    {
        var start = new ProcessStartInfo(command[0], command.Skip(1)) { UseShellExecute = false };
        foreach (var (name, value) in variables) start.Environment[name] = value;
        // Ctrl+C reaches the command too, which decides what to do about it.
        Console.CancelKeyPress += static (_, pressed) => pressed.Cancel = true;
        try
        {
            using var process = Process.Start(start)!;
            process.WaitForExit();
            return process.ExitCode;
        }
        catch (Win32Exception error)
        {
            Console.Error.WriteLine($"pinpoint-dotnet: cannot run {command[0]}: {error.Message}");
            return NotFound;
        }
    }

    [LibraryImport("libc", EntryPoint = "execve", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int Execute(string path, string?[] arguments, string?[] environment);
}
