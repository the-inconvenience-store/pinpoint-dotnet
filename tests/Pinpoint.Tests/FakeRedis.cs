using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Pinpoint.Tests;

/// <summary>As much of a Redis server as the client library needs to connect, and the commands the fixtures send.</summary>
sealed class FakeRedis : IDisposable
{
    const string Nil = "$-1\r\n";

    readonly TcpListener listener = new(IPAddress.Loopback, 0);
    readonly ConcurrentDictionary<string, string> values = new(StringComparer.Ordinal) { ["binary"] = "\u00ff\u00fe\u0000\u0001" };

    public int Port { get; }

    public FakeRedis()
    {
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _ = Accept();
    }

    async Task Accept()
    {
        try
        {
            while (true) _ = Serve(await listener.AcceptTcpClientAsync().ConfigureAwait(false));
        }
        catch (Exception error) when (error is SocketException or ObjectDisposedException)
        {
            // Stopped.
        }
    }

    async Task Serve(TcpClient client)
    {
        using var connection = client;
        // One character for each byte.
        using var reader = new StreamReader(connection.GetStream(), Encoding.Latin1);
        try
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } header)
            {
                var command = new string[int.Parse(header.AsSpan(1), CultureInfo.InvariantCulture)];
                for (var i = 0; i < command.Length; i++)
                {
                    var length = int.Parse((await reader.ReadLineAsync().ConfigureAwait(false)).AsSpan(1), CultureInfo.InvariantCulture);
                    var text = new char[length + 2];
                    await reader.ReadBlockAsync(text).ConfigureAwait(false);
                    command[i] = new string(text, 0, length);
                }
                await connection.GetStream().WriteAsync(Encoding.Latin1.GetBytes(Reply(command))).ConfigureAwait(false);
            }
        }
        catch (IOException)
        {
            // The client is gone.
        }
    }

    string Reply(string[] command)
    {
        switch (command[0].ToUpperInvariant())
        {
            case "PING": return "+PONG\r\n";
            case "ECHO": return Bulk(command[1]);
            case "SET":
                values[command[1]] = command[2];
                return "+OK\r\n";
            case "SETEX":
                values[command[1]] = command[3];
                return "+OK\r\n";
            case "GET": return Get(command[1]);
            case "MGET": return $"*{command.Length - 1}\r\n{string.Concat(command.Skip(1).Select(Get))}";
            case "SCRIPT": return Bulk(new string('a', 40));
            case "EVAL" or "EVALSHA": return Get(command[3]);
            case "HGET": return "-WRONGTYPE Operation against a key holding the wrong kind of value\r\n";
            default: return $"-ERR unknown command '{command[0]}'\r\n";
        }
    }

    string Get(string key) => values.TryGetValue(key, out var value) ? Bulk(value) : Nil;

    static string Bulk(string value) => $"${value.Length}\r\n{value}\r\n";

    public void Dispose() => listener.Dispose();
}
