using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace OpsDashboard.Plugins.Redis.Tests;

/// <summary>Just enough of a Redis server, on a local port, to connect to and answer with canned replies.</summary>
internal sealed class FakeRedis : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();

    /// <summary>Replies by command, or by "COMMAND SUBCOMMAND". The array is the whole command as sent.</summary>
    public ConcurrentDictionary<string, Func<string[], string>> Replies { get; } = new(StringComparer.OrdinalIgnoreCase);

    public ConcurrentQueue<string[]> Received { get; } = [];

    public RedisTarget Target { get; }

    public FakeRedis()
    {
        _listener.Start();
        Target = new RedisTarget("fake", "fake", "127.0.0.1", ((IPEndPoint)_listener.LocalEndpoint).Port, false, "test");
        Replies["PING"] = _ => "+PONG\r\n";
        Replies["ECHO"] = c => Bulk(c[1]);
        Replies["AUTH"] = _ => Ok;
        Replies["CLIENT SETNAME"] = _ => Ok;
        Replies["INFO"] = _ => Bulk("# Server\r\nredis_version:7.2.4\r\nredis_mode:standalone\r\nrole:master\r\nused_memory:950\r\nmaxmemory:1000\r\n");
        _ = AcceptAsync();
    }

    /// <summary>One character per byte: the client checks a connection by having random bytes echoed.</summary>
    private static readonly Encoding Bytes = Encoding.Latin1;

    public const string Ok = "+OK\r\n";

    public static string Bulk(string text) => $"${text.Length}\r\n{text}\r\n";

    public static string Number(long n) => $":{n}\r\n";

    public static string Array(params string[] items) => $"*{items.Length}\r\n{string.Concat(items)}";

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
                _ = ServeAsync(await _listener.AcceptTcpClientAsync(_stop.Token));
        }
        catch (Exception) when (_stop.IsCancellationRequested) { }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var _ = client;
        try
        {
            var stream = client.GetStream();
            using var reader = new StreamReader(stream, Bytes, detectEncodingFromByteOrderMarks: false);
            var signedIn = false;
            while (await reader.ReadLineAsync(_stop.Token) is { } header)
            {
                var command = new string[int.Parse(header[1..])];
                for (var i = 0; i < command.Length; i++)
                {
                    var argument = new char[int.Parse((await reader.ReadLineAsync(_stop.Token))![1..]) + 2]; // and its line end
                    await reader.ReadBlockAsync(argument, _stop.Token);
                    command[i] = new string(argument, 0, argument.Length - 2);
                }
                Received.Enqueue(command);
                var reply = signedIn || command[0] == "AUTH" ? Reply(command) : "-NOAUTH Authentication required.\r\n";
                signedIn |= command[0] == "AUTH" && reply == Ok;
                await stream.WriteAsync(Bytes.GetBytes(reply), _stop.Token);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
    }

    private string Reply(string[] command) =>
        (command.Length > 1 && Replies.TryGetValue($"{command[0]} {command[1]}", out var reply)) || Replies.TryGetValue(command[0], out reply)
            ? reply(command)
            : $"-ERR unknown command '{command[0]}'\r\n";

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
    }
}
