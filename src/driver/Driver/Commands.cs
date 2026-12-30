using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using Unison.Protocol;

namespace Unison.Driver;

/// <summary>A call written as text: its name and named parameters.</summary>
/// <param name="Call">An <see cref="IUiAutomation"/> method without its "Async" (<c>describe</c>), or <c>prefix.Method</c>.</param>
/// <param name="Parameters">Its parameters by name: JSON values, or text.</param>
public sealed record Command(string Call, IReadOnlyDictionary<string, object?> Parameters);

/// <summary>
/// Calls written by hand, as tools take them: <c>describe target=saveButton + invoke target=saveButton</c>. A value is
/// JSON when it parses as JSON (numbers, true, false, objects), text otherwise, except that a text parameter of a UI call
/// takes text (<c>value=9002</c>); a value with spaces is written in double quotes. Calls are separated by "+" (or ",").
/// </summary>
public static class Commands
{
    /// <summary>The calls on a line.</summary>
    public static List<Command> Parse(string line) => Parse(Split(line));

    /// <summary>The calls in a command line's arguments (already split).</summary>
    public static List<Command> Parse(IEnumerable<string> arguments)
    {
        List<Command> commands = [];
        List<string> call = [];
        void Flush()
        {
            if (call.Count == 0)
                return;
            Dictionary<string, object?> parameters = [];
            MethodInfo? method = UiMethod(call[0]);
            foreach (string pair in call.Skip(1))
            {
                int equals = pair.IndexOf('=');
                if (equals <= 0)
                {
                    parameters[pair] = true;
                    continue;
                }
                string name = pair.Substring(0, equals);
                string text = pair.Substring(equals + 1);
                parameters[name] = IsText(method, name) ? Text(text) : Value(text);
            }
            commands.Add(new Command(call[0], parameters));
            call = [];
        }
        foreach (string argument in arguments)
        {
            if (argument is "+" or ",")
                Flush();
            else
                call.Add(argument);
        }
        Flush();
        return commands;
    }

    /// <summary>Words separated by spaces, a double-quoted part kept whole (its quotes taken off).</summary>
    public static List<string> Split(string line)
    {
        List<string> words = [];
        StringBuilder word = new();
        bool quoted = false;
        int depth = 0;
        foreach (char each in line)
        {
            if (each == '"' && depth == 0)
            {
                quoted = !quoted;
                continue;
            }
            if (!quoted && each is '{' or '[')
                depth++;
            if (!quoted && each is '}' or ']')
                depth = Math.Max(0, depth - 1);
            if (char.IsWhiteSpace(each) && !quoted && depth == 0)
            {
                if (word.Length > 0)
                    words.Add(word.ToString());
                word.Clear();
            }
            else
            {
                word.Append(each);
            }
        }
        if (word.Length > 0)
            words.Add(word.ToString());
        return words;
    }

    /// <summary>The <see cref="IUiAutomation"/> method of a call, null for an app's own (<c>sample.Video</c>) or none.</summary>
    private static MethodInfo? UiMethod(string call) =>
        call.IndexOf('.') >= 0
            ? null
            : typeof(IUiAutomation)
                .GetMethods()
                .FirstOrDefault(method => method.Name.Equals(call + "Async", StringComparison.OrdinalIgnoreCase));

    private static bool IsText(MethodInfo? method, string name) =>
        method?.GetParameters().FirstOrDefault(each => string.Equals(each.Name, name, StringComparison.OrdinalIgnoreCase))?.ParameterType
        == typeof(string);

    /// <summary>
    /// A value for a text parameter: a JSON string as it reads (<c>"a b"</c>), null as null, anything else as written
    /// (<c>9002</c> is the text "9002", not a number the app could not take as text).
    /// </summary>
    private static string? Text(string text) =>
        Value(text) switch
        {
            JsonElement { ValueKind: JsonValueKind.String } json => json.GetString(),
            JsonElement { ValueKind: JsonValueKind.Null } => null,
            _ => text,
        };

    private static object? Value(string text)
    {
        try
        {
            using JsonDocument parsed = JsonDocument.Parse(text);
            return parsed.RootElement.Clone();
        }
        catch (JsonException)
        {
            return text;
        }
    }

    /// <summary>The JSON-RPC method of a call: <c>describe</c> → <c>ui.DescribeAsync</c>; <c>sample.Video</c> → <c>sample.VideoAsync</c>.</summary>
    public static string Method(string call)
    {
        static string AsyncName(string name) => name.EndsWith("Async", StringComparison.Ordinal) ? name : name + "Async";
        return call.IndexOf('.') >= 0
            ? AsyncName(call)
            : ProtocolInfo.Prefix(ProtocolInfo.UiService) + AsyncName(char.ToUpperInvariant(call[0]) + call.Substring(1));
    }

    /// <summary>The UI calls with their parameters (optional ones marked "?"), as a list for people.</summary>
    public static IEnumerable<string> List() =>
        typeof(IUiAutomation)
            .GetMethods()
            .OrderBy(method => method.Name)
            .Select(method =>
            {
                string name = char.ToLowerInvariant(method.Name[0]) + method.Name.Substring(1, method.Name.Length - 6);
                IEnumerable<string> parameters = method
                    .GetParameters()
                    .Where(parameter => parameter.ParameterType != typeof(CancellationToken))
                    .Select(parameter => parameter.Name + (parameter.HasDefaultValue ? "?" : ""));
                return $"{name} {string.Join(" ", parameters)}".TrimEnd();
            });
}
