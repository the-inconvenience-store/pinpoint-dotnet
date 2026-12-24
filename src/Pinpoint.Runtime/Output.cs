using System.Runtime.InteropServices;
using System.Text;

namespace Pinpoint.Runtime;

/// <summary>Writes files that other processes, and other containers, read and append to at the same time.</summary>
static partial class Output
{
    const int WriteOnly = 1, LockExclusive = 2;
    static readonly int AppendFlag = OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD() ? 0x8 : 0x400;
    static bool complained;

    /// <summary>
    /// Appends whole lines. FileMode.Append writes at the length the file had when it was opened, so two
    /// processes would overwrite each other's lines; O_APPEND writes at the end as it is.
    /// The file is opened each time because <c>pinpoint clear</c> replaces it.
    /// </summary>
    public static void Append(string path, string lines)
    {
        var bytes = Encoding.UTF8.GetBytes(lines);
        if (OperatingSystem.IsWindows()) AppendShared(path, bytes);
        else AppendUnix(path, bytes);
    }

    /// <summary>For Windows, where a file opened for appending is not written to at its end by several processes.</summary>
    internal static void AppendShared(string path, byte[] bytes, FileShare share = FileShare.Read | FileShare.Delete)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var attempt = 0;
        while (true)
        {
            try
            {
                // Windows lets no other writer open it meanwhile: the next one waits its turn below.
                using var file = new FileStream(path, FileMode.Append, FileAccess.Write, share, 1);
                file.Write(bytes);
                return;
            }
            catch (IOException) when (attempt++ < 400)
            {
                Thread.Sleep(5);
            }
        }
    }

    static void AppendUnix(string path, byte[] bytes)
    {
        var fd = Open(path, WriteOnly | AppendFlag);
        if (fd < 0)
        {
            // Created here rather than with O_CREAT: open takes the mode as a variadic argument, which cannot be passed portably.
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete).Dispose();
            fd = Open(path, WriteOnly | AppendFlag);
            if (fd < 0) throw new IOException($"cannot open {path} (errno {Marshal.GetLastPInvokeError()})");
        }
        try
        {
            // A long line can take more than one write; the lock keeps them together. Released on close.
            _ = Flock(fd, LockExclusive);
            for (var at = 0; at < bytes.Length;)
            {
                var wrote = Write(fd, bytes.AsSpan(at), bytes.Length - at);
                if (wrote <= 0) throw new IOException($"cannot write {path} (errno {Marshal.GetLastPInvokeError()})");
                at += (int)wrote;
            }
        }
        finally
        {
            _ = Close(fd);
        }
    }

    /// <summary>Writes a whole file in one step, so no reader sees half of it.</summary>
    public static void Replace(string path, string text)
    {
        var temp = $"{path}.{Environment.ProcessId}.tmp";
        File.WriteAllText(temp, text);
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>Runs part of the recorder where an exception would end up in the app. One trace is lost, not the app.</summary>
    public static void Try(Action action)
    {
        try
        {
            action();
        }
#pragma warning disable CA1031 // The app must not fail because recording it did, whatever the reason.
        catch (Exception error)
#pragma warning restore CA1031
        {
            Complain(error);
        }
    }

    /// <summary>Says once that recording failed. </summary>
    static void Complain(Exception error)
    {
        if (complained) return;
        complained = true;
        Console.Error.WriteLine($"pinpoint: a trace could not be written: {error}");
    }

    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int Open(string path, int flags);

    [LibraryImport("libc", EntryPoint = "write", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial nint Write(int fd, ReadOnlySpan<byte> bytes, nint count);

    [LibraryImport("libc", EntryPoint = "flock", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int Flock(int fd, int operation);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int Close(int fd);
}
