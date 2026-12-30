using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Unison.Cli;

/// <summary>
/// <c>unison mcp</c>: a Model Context Protocol server over standard input and output, so that a coding assistant
/// (Claude Code, Codex, or any MCP client) runs tests and looks at apps through the automation server, with the same
/// access as the command line: this computer's own server, or <c>--server</c>, <c>--user</c>, <c>--fingerprint</c> and
/// the password in <c>UNISON_PASSWORD</c>. Messages are JSON-RPC 2.0, one per line. Everything else the program
/// writes goes to standard error, so the protocol's channel carries only messages.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal static class McpServer
{
    private static readonly string[] Versions = ["2025-06-18", "2025-03-26", "2024-11-05"];

    public static async Task<int> RunAsync(string[] args)
    {
        Stream output = Console.OpenStandardOutput();
        // Whatever the rest of the program writes to the console goes to standard error from now on.
        Console.SetOut(Console.Error);
        using McpTools tools = new(args);
        SemaphoreSlim writing = new(1, 1);
        List<Task> pending = [];
        var active = new System.Collections.Concurrent.ConcurrentDictionary<string, CancellationTokenSource>();
        using StreamReader input = new(Console.OpenStandardInput(), new UTF8Encoding(false));
        while (await input.ReadLineAsync() is { } line)
        {
            if (line.Trim().Length == 0)
                continue;
            JsonDocument message;
            try
            {
                message = JsonDocument.Parse(line);
            }
            catch (JsonException exception)
            {
                await SendAsync(output, writing, Error(null, -32700, $"Not JSON: {exception.Message}"));
                continue;
            }
            // Each request is answered on its own, so a long run does not hold up the others.
            var root = message.RootElement;
            if (
                root.TryGetProperty("method", out var method)
                && method.ValueKind == JsonValueKind.String
                && method.GetString() == "notifications/cancelled"
                && root.TryGetProperty("params", out var argsNode)
                && argsNode.ValueKind == JsonValueKind.Object
                && argsNode.TryGetProperty("requestId", out var cancelled)
            )
            {
                if (active.TryGetValue(cancelled.GetRawText(), out var source))
                {
                    try
                    {
                        source.Cancel();
                    }
                    catch (ObjectDisposedException) { }
                }
                message.Dispose();
                continue;
            }
            string? key = root.TryGetProperty("id", out var requestId) ? requestId.GetRawText() : null;
            var stop = new CancellationTokenSource();
            bool tracked = key != null && active.TryAdd(key, stop);
            pending.Add(
                Task.Run(async () =>
                {
                    try
                    {
                        RenderForm.Cancellation.Value = stop.Token;
                        await AnswerAsync(message, tools, output, writing);
                    }
                    finally
                    {
                        if (tracked)
                            active.TryRemove(key!, out _);
                        stop.Dispose();
                    }
                })
            );
            pending.RemoveAll(task => task.IsCompleted);
        }
        await Task.WhenAll(pending);
        RenderForm.ClearSession();
        return 0;
    }

    private static async Task AnswerAsync(JsonDocument message, McpTools tools, Stream output, SemaphoreSlim writing)
    {
        using (message)
        {
            JsonElement root = message.RootElement;
            JsonElement? id = root.TryGetProperty("id", out JsonElement given) ? given.Clone() : null;
            string method = root.TryGetProperty("method", out JsonElement name) ? name.GetString() ?? "" : "";
            JsonElement parameters = root.TryGetProperty("params", out JsonElement found) ? found : default;
            if (id is null)
                return; // A notification: initialized, cancelled; nothing to answer.
            ReadOnlyMemory<byte> answer;
            try
            {
                answer = method switch
                {
                    "initialize" => Result(id, writer => Initialize(writer, parameters)),
                    "ping" => Result(id, _ => { }),
                    "tools/list" => Result(id, tools.List),
                    "tools/call" => Result(id, await tools.CallAsync(parameters)),
                    _ => Error(id, -32601, $"No method {method}."),
                };
            }
            catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                answer = Error(id, -32602, exception.Message);
            }
#pragma warning disable CA1031 // Every request is answered: a client waits for its answer forever otherwise.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                answer = Error(id, -32603, $"{exception.GetType().Name}: {exception.Message}");
            }
            await SendAsync(output, writing, answer);
        }
    }

    private static void Initialize(Utf8JsonWriter writer, JsonElement parameters)
    {
        string asked =
            parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty("protocolVersion", out JsonElement version)
                ? version.GetString() ?? ""
                : "";
        writer.WriteString("protocolVersion", Array.IndexOf(Versions, asked) >= 0 ? asked : Versions[0]);
        writer.WriteStartObject("capabilities");
        writer.WriteStartObject("tools");
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteStartObject("serverInfo");
        writer.WriteString("name", "unison");
        writer.WriteString("version", typeof(McpServer).Assembly.GetName().Version?.ToString(3) ?? "");
        writer.WriteEndObject();
        writer.WriteString(
            "instructions",
            "Unison UI automation: run UI test suites on this computer's own server or a shared one, follow runs and read their results, "
                + "and look at running Windows Forms or Avalonia apps that have the automation endpoint. Use render_form for trusted local WinForms previews without a server. For server workflows start with server_info and list_computers."
        );
    }

    private static async Task SendAsync(Stream output, SemaphoreSlim writing, ReadOnlyMemory<byte> bytes)
    {
        await writing.WaitAsync();
        try
        {
            await output.WriteAsync(bytes);
            await output.FlushAsync();
        }
        finally
        {
            writing.Release();
        }
    }

    private static ReadOnlyMemory<byte> Result(JsonElement? id, Action<Utf8JsonWriter> result) =>
        Message(
            id,
            writer =>
            {
                writer.WriteStartObject("result");
                result(writer);
                writer.WriteEndObject();
            }
        );

    private static ReadOnlyMemory<byte> Error(JsonElement? id, int code, string text) =>
        Message(
            id,
            writer =>
            {
                writer.WriteStartObject("error");
                writer.WriteNumber("code", code);
                writer.WriteString("message", text);
                writer.WriteEndObject();
            }
        );

    private static ReadOnlyMemory<byte> Message(JsonElement? id, Action<Utf8JsonWriter> body)
    {
        using MemoryStream buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WritePropertyName("id");
            if (id is { } value)
                value.WriteTo(writer);
            else
                writer.WriteNullValue();
            body(writer);
            writer.WriteEndObject();
        }
        buffer.WriteByte((byte)'\n');
        return buffer.GetBuffer().AsMemory(0, checked((int)buffer.Length));
    }
}
