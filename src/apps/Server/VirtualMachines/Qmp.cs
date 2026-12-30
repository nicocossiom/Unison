using System;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Unison.Server.VirtualMachines;

/// <summary>A connection to a QEMU machine's monitor protocol (QMP), listening on a loopback port.</summary>
internal sealed class Qmp : IDisposable
{
    private readonly TcpClient _client;
    private readonly StreamReader _reader;
    private readonly Stream _stream;

    private Qmp(TcpClient client)
    {
        _client = client;
        _stream = client.GetStream();
        _reader = new StreamReader(_stream, new UTF8Encoding(false));
    }

    /// <summary>Connects, retrying while the machine starts, and enters command mode.</summary>
    public static async Task<Qmp> ConnectAsync(int port, TimeSpan wait, CancellationToken cancellation)
    {
        DateTime until = DateTime.UtcNow + wait;
        while (true)
        {
            TcpClient client = new() { NoDelay = true };
            try
            {
                await client.ConnectAsync("127.0.0.1", port, cancellation).ConfigureAwait(false);
                Qmp qmp = new(client);
                await qmp.ReadAsync(cancellation).ConfigureAwait(false); // The greeting.
                await qmp.ExecuteAsync("qmp_capabilities", null, cancellation).ConfigureAwait(false);
                return qmp;
            }
            catch (SocketException) when (DateTime.UtcNow < until)
            {
                client.Dispose();
                await Task.Delay(250, cancellation).ConfigureAwait(false);
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }
    }

    /// <summary>Why the machine last stopped ("guest-reset", "guest-shutdown", ...), as told by QEMU's SHUTDOWN event.</summary>
    public string? ShutdownReason { get; private set; }

    /// <summary>Runs a command; its answer, or why it failed.</summary>
    public async Task<JsonNode?> ExecuteAsync(string command, JsonObject? arguments, CancellationToken cancellation)
    {
        JsonObject message = new() { ["execute"] = command };
        if (arguments is not null)
            message["arguments"] = arguments;
        byte[] line = Encoding.UTF8.GetBytes(message.ToJsonString() + "\n");
        await _stream.WriteAsync(line, cancellation).ConfigureAwait(false);
        while (true)
        {
            JsonNode answer = await ReadAsync(cancellation).ConfigureAwait(false);
            if (answer["event"] is { } name)
            {
                if (name.GetValue<string>() == "SHUTDOWN")
                    ShutdownReason = answer["data"]?["reason"]?.GetValue<string>();
                continue;
            }
            if (answer["error"] is { } error)
                throw new InvalidOperationException($"QEMU refused {command}: {error["desc"]}");
            return answer["return"];
        }
    }

    private async Task<JsonNode> ReadAsync(CancellationToken cancellation)
    {
        string line = await _reader.ReadLineAsync(cancellation).ConfigureAwait(false) ?? throw new IOException("QEMU closed its monitor.");
        return JsonNode.Parse(line) ?? throw new JsonException("QEMU sent an empty message.");
    }

    public void Dispose()
    {
        _reader.Dispose();
        _client.Dispose();
    }
}
