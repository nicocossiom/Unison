using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Unison.Driver;
using Unison.Protocol;
using StreamJsonRpc;

namespace Unison.Cli;

/// <summary>
/// <c>unison app --port N call [name=value…] [+ call …]</c>: calls an app's automation endpoint by hand and
/// prints each answer as JSON. A call is a method of <see cref="IUiAutomation"/> without its "Async"
/// (<c>describe target=saveButton</c>), or any method an app serves under its own prefix (<c>sample.Video</c>).
/// <c>unison app list</c> lists the UI methods and their parameters. Values are JSON when they parse as JSON
/// (numbers, true, false, objects), text otherwise; a text parameter of a UI call takes text (<c>value=9002</c>). Calls are separated by "+" (or "," outside PowerShell, which
/// swallows a bare comma).
/// </summary>
/// <remarks>
/// <c>unison app --port N --stdin</c> is for scripts: one call per line of its input, as JSON
/// (<c>{"call":"invoke","params":{"target":"saveButton"}}</c>), one answer per line of its output
/// (<c>{"ok":true,"result":…}</c> or <c>{"ok":false,"error":"…","code":-32001}</c>), so no value goes through a command
/// line's quoting. Every value is carried as JSON as it is, so the program needs no type of the app's.
/// </remarks>
internal static class AppCalls
{
    private const string Dropped = "The app closed the connection.";

    public static async Task<int> RunAsync(string[] args)
    {
        List<string> rest = [.. args.Skip(1)];
        if (rest is ["list"])
        {
            foreach (string call in Commands.List())
                Console.WriteLine(call);
            return 0;
        }
        int at = rest.IndexOf("--port");
        if (at < 0 || at + 1 >= rest.Count || !int.TryParse(rest[at + 1], NumberStyles.None, CultureInfo.InvariantCulture, out int port))
            throw new ArgumentException(
                "unison app --port N call [name=value...] [+ call ...]   or   app list   or   app --port N --stdin"
            );
        rest.RemoveRange(at, 2);

        using TcpClient client = new();
        try
        {
            await client.ConnectAsync("127.0.0.1", port);
        }
        catch (SocketException)
        {
            throw new InvalidOperationException(
                $"No app listens on port {port}: it is not running, is still starting, or has no endpoint (started without --automation-port or UNISON)."
            );
        }
        NetworkStream stream = client.GetStream();
        using JsonRpc rpc = new(new HeaderDelimitedMessageHandler(stream, stream, Rpc.Formatter(AppCallsJson.Default)));
        rpc.StartListening();
        return rest is ["--stdin"] ? await FromInputAsync(rpc) : await FromArgumentsAsync(rpc, rest, port);
    }

    private static async Task<int> FromInputAsync(JsonRpc rpc)
    {
        while (Console.In.ReadLine() is { } line)
        {
            if (line.Trim().Length == 0)
                continue;
            string answer;
            try
            {
                using JsonDocument request = JsonDocument.Parse(line);
                string call = request.RootElement.GetProperty("call").GetString() ?? "";
                Dictionary<string, JsonElement> parameters = request.RootElement.TryGetProperty("params", out JsonElement given)
                    ? given.EnumerateObject().ToDictionary(property => property.Name, property => property.Value.Clone())
                    : [];
                JsonElement? result = await InvokeAsync(rpc, call, parameters);
                answer = Answer(writer =>
                {
                    writer.WriteBoolean("ok", true);
                    writer.WritePropertyName("result");
                    if (result is { } value)
                        value.WriteTo(writer);
                    else
                        writer.WriteNullValue();
                });
            }
            catch (RemoteInvocationException exception)
            {
                answer = Failed(exception.Message, exception.ErrorCode);
            }
            catch (Exception exception) when (exception is RemoteMethodNotFoundException or JsonException or KeyNotFoundException)
            {
                answer = Failed(exception.Message, 0);
            }
            catch (Exception exception) when (IsDropped(exception))
            {
                // Nothing more can be asked of it: the script is told, and ends.
                Console.WriteLine(Failed(Dropped, 0));
                Console.Error.WriteLine(Dropped);
                return 1;
            }
            Console.WriteLine(answer);
        }
        return 0;
    }

    private static async Task<int> FromArgumentsAsync(JsonRpc rpc, List<string> calls, int port)
    {
        int failures = 0;
        foreach (Command command in Commands.Parse(calls))
        {
            string name = command.Call;
            Dictionary<string, JsonElement> parameters = command.Parameters.ToDictionary(pair => pair.Key, pair => AsJson(pair.Value));
            try
            {
                JsonElement? answer = await InvokeAsync(rpc, name, parameters);
                Console.WriteLine(answer is { } value ? Indented(value) : "null");
            }
            catch (RemoteInvocationException exception)
            {
                Console.Error.WriteLine($"{name}: {exception.Message} (code {exception.ErrorCode})");
                failures++;
            }
            catch (RemoteMethodNotFoundException exception)
            {
                // A UI call is there: what did not fit is its arguments, which the message says.
                bool known = Commands.List().Any(each => each.Split(' ')[0].Equals(name, StringComparison.OrdinalIgnoreCase));
                Console.Error.WriteLine(
                    known ? $"{name}: {exception.Message}" : $"{name}: no such method; `unison app list` lists them."
                );
                failures++;
            }
            catch (Exception exception) when (IsDropped(exception))
            {
                Console.Error.WriteLine($"{name}: {Dropped}");
                return 1;
            }
        }
        return failures == 0 ? 0 : 1;
    }

    /// <summary>Whether the app went away or dropped the connection while a call was open.</summary>
    private static bool IsDropped(Exception exception) => exception is ConnectionLostException or ObjectDisposedException or IOException;

    /// <summary>
    /// One call to the app listening on a port of this computer, as <c>unison app</c> makes it; its answer as JSON,
    /// null when it has none.
    /// </summary>
    public static async Task<JsonElement?> CallAsync(int port, string call, Dictionary<string, JsonElement> parameters)
    {
        Check(call, parameters.Keys);
        using TcpClient client = new();
        try
        {
            await client.ConnectAsync("127.0.0.1", port);
        }
        catch (SocketException)
        {
            throw new InvalidOperationException(
                $"No app listens on port {port}: it is not running, is still starting, or has no endpoint (started without --automation-port or UNISON)."
            );
        }
        NetworkStream stream = client.GetStream();
        using JsonRpc rpc = new(new HeaderDelimitedMessageHandler(stream, stream, Rpc.Formatter(AppCallsJson.Default)));
        rpc.StartListening();
        // Calls wait for their targets by themselves (seconds); one that takes minutes has gone wrong.
        return await InvokeAsync(rpc, call, parameters).WaitAsync(TimeSpan.FromMinutes(2));
    }

    /// <summary>
    /// Refuses a UI call missing a parameter it needs, saying which and the call's parameters: an endpoint would not
    /// answer it at all. Calls of an app's own services are not checked.
    /// </summary>
    public static void Check(string call, IEnumerable<string> given)
    {
        if (
            Commands.List().FirstOrDefault(each => each.Split(' ')[0].Equals(call, StringComparison.OrdinalIgnoreCase)) is not { } signature
        )
            return;
        string[] missing =
        [
            .. signature
                .Split(' ')
                .Skip(1)
                .Where(each => !each.EndsWith('?') && !given.Any(name => name.Equals(each, StringComparison.OrdinalIgnoreCase))),
        ];
        if (missing.Length > 0)
            throw new ArgumentException($"{call} needs {string.Join(", ", missing)}: {signature}");
    }

    /// <summary>A call by its short name (<c>describe</c>) or an app's (<c>sample.Video</c>), with named parameters.</summary>
    private static async Task<JsonElement?> InvokeAsync(JsonRpc rpc, string call, Dictionary<string, JsonElement> parameters)
    {
        JsonElement result = await rpc.InvokeWithParameterObjectAsync<JsonElement>(Commands.Method(call), parameters);
        return result.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? null : result;
    }

    /// <summary>A command line's value as JSON: what parsed as JSON as it is, text as a string.</summary>
    private static JsonElement AsJson(object? value) =>
        value switch
        {
            JsonElement element => element,
            null => JsonSerializer.SerializeToElement((string?)null, AppCallsJson.Default.String),
            _ => JsonSerializer.SerializeToElement(Convert.ToString(value, CultureInfo.InvariantCulture), AppCallsJson.Default.String),
        };

    private static string Indented(JsonElement value)
    {
        using MemoryStream buffer = new();
        using (Utf8JsonWriter writer = new(buffer, new JsonWriterOptions { Indented = true }))
            value.WriteTo(writer);
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static string Answer(Action<Utf8JsonWriter> write)
    {
        using MemoryStream buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            write(writer);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static string Failed(string error, int code) =>
        Answer(writer =>
        {
            writer.WriteBoolean("ok", false);
            writer.WriteString("error", error);
            writer.WriteNumber("code", code);
        });
}

/// <summary>The only types <c>unison app</c> carries: JSON as it is.</summary>
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(Dictionary<string, JsonElement>))]
[JsonSerializable(typeof(string))]
internal sealed partial class AppCallsJson : JsonSerializerContext;
