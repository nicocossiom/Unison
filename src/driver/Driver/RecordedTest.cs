using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Unison.Protocol;

namespace Unison.Driver;

/// <summary>What a recording becomes: the text of a test, or the same actions run again.</summary>
public static class RecordedTest
{
    /// <summary>
    /// A complete declared test method repeating the actions, as <c>src/driver/Templates/unison-uitest</c> writes one: an
    /// <c>operator</c> actor whose computer launches the app as <c>app</c>. The method's name is made a valid identifier.
    /// </summary>
    /// <param name="name">The test's name.</param>
    /// <param name="actions">What was recorded.</param>
    /// <param name="appName">The name the test launches the app by, when the recording knows it.</param>
    public static string ToCode(string name, IEnumerable<RecordedAction> actions, string? appName = null)
    {
        string app = Literal(appName is { Length: > 0 } ? appName : "app");
        StringBuilder code = new();
        code.Append("[UnisonTest(").Append(Literal(name)).AppendLine(")]");
        code.Append("[Actor(\"operator\"").Append(string.IsNullOrEmpty(appName) ? "" : $", Apps = [{app}]").AppendLine(")]");
        code.Append("public static async Task ").Append(Identifier(name)).AppendLine("Async(UnisonTestContext test)");
        code.AppendLine("{");
        code.AppendLine("    Computer computer = await test.ComputerAsync(\"operator\");");
        code.Append("    AutomatedApp app = await computer.LaunchAsync(").Append(app).AppendLine(");");
        foreach (RecordedAction action in actions)
            code.Append("    ").AppendLine(action.Code);
        code.AppendLine("}");
        return code.ToString();
    }

    private static string Literal(string text) => "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    /// <summary>Runs the actions again, in order, from their lines of code.</summary>
    public static async Task RunAsync(AppUi ui, IEnumerable<RecordedAction> actions, CancellationToken cancellation = default)
    {
        foreach (RecordedAction action in actions)
        {
            (string method, List<object?> arguments) = Parse(action.Code);
            await RunAsync(ui, method, arguments, cancellation).ConfigureAwait(false);
            await ui.WaitIdleAsync(cancellation: cancellation).ConfigureAwait(false);
        }
    }

    private static Task RunAsync(AppUi ui, string method, List<object?> a, CancellationToken cancellation)
    {
        string S(int index) => (string)a[index]!;
        return method switch
        {
            "ClickAsync" => ui.ClickAsync(S(0), null, cancellation),
            "CheckAsync" => ui.CheckAsync(S(0), null, cancellation),
            "UncheckAsync" => ui.UncheckAsync(S(0), null, cancellation),
            "SetAsync" => ui.SetAsync(S(0), S(1), null, cancellation),
            "SelectAsync" => ui.SelectAsync(S(0), S(1), null, cancellation),
            "SelectNodeAsync" => ui.SelectNodeAsync(S(0), S(1), null, cancellation),
            "SetCellAsync" => ui.SetCellAsync(S(0), (int)a[1]!, S(2), S(3), null, cancellation),
            "SelectRowAsync" => ui.SelectRowAsync(S(0), (int)a[1]!, null, cancellation),
            "CheckItemAsync" => ui.CheckItemAsync(S(0), S(1), (bool)a[2]!, null, cancellation),
            "OpenAsync" => ui.OpenAsync(S(0), S(1), null, cancellation),
            "MenuAsync" => ui.MenuAsync(S(0), null, cancellation),
            "OpenMenuAsync" => ui.OpenMenuAsync(S(0), a.Count > 1 ? (string?)a[1] : null, null, cancellation),
            "KeysAsync" when a.Count == 1 => ui.KeysAsync(S(0), cancellation),
            "KeysAsync" => ui.KeysAsync(S(0), S(1), null, cancellation),
            "AnswerAsync" => ui.AnswerAsync(S(0), a.Count > 1 ? (string?)a[1] : null, null, cancellation),
            "ChooseFileAsync" => ui.ChooseFileAsync(S(0), a.Count > 1 ? (string?)a[1] : null, null, cancellation),
            _ => throw new ArgumentException($"A recorded action cannot call {method}."),
        };
    }

    /// <summary>The method and arguments of a line <c>await app.Ui.Method("text", 1, true);</c>.</summary>
    private static (string Method, List<object?> Arguments) Parse(string code)
    {
        const string Start = "await app.Ui.";
        int open = code.IndexOf('(');
        if (!code.StartsWith(Start, StringComparison.Ordinal) || open < 0 || !code.EndsWith(");", StringComparison.Ordinal))
            throw new ArgumentException($"Not a recorded line: {code}");
        string method = code.Substring(Start.Length, open - Start.Length);
        List<object?> arguments = [];
        int at = open + 1;
        int end = code.Length - 2;
        while (at < end)
        {
            if (code[at] is ' ' or ',')
            {
                at++;
            }
            else if (code[at] == '"')
            {
                arguments.Add(ParseText(code, ref at));
            }
            else
            {
                int next = code.IndexOf(',', at);
                if (next < 0 || next > end)
                    next = end;
                string word = code.Substring(at, next - at).Trim();
                arguments.Add(
                    word switch
                    {
                        "null" => null,
                        "true" => true,
                        "false" => false,
                        _ => int.Parse(word, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture),
                    }
                );
                at = next;
            }
        }
        return (method, arguments);
    }

    private static string ParseText(string code, ref int at)
    {
        StringBuilder text = new();
        for (at++; code[at] != '"'; at++)
        {
            if (code[at] != '\\')
            {
                text.Append(code[at]);
                continue;
            }
            at++;
            switch (code[at])
            {
                case 'n':
                    text.Append('\n');
                    break;
                case 'r':
                    text.Append('\r');
                    break;
                case 't':
                    text.Append('\t');
                    break;
                case 'u':
                    text.Append((char)int.Parse(code.Substring(at + 1, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                    at += 4;
                    break;
                default:
                    text.Append(code[at]);
                    break;
            }
        }
        at++;
        return text.ToString();
    }

    private static string Identifier(string name)
    {
        string cleaned = new([.. name.Select(c => char.IsLetterOrDigit(c) || c == '_' ? c : '_')]);
        return cleaned.Length == 0 ? "Recorded"
            : char.IsDigit(cleaned[0]) ? "_" + cleaned
            : cleaned;
    }
}
