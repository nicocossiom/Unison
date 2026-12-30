using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Unison.Studio.Localization;

namespace Unison.Studio.ViewModels;

/// <summary>
/// A part of a JSON Schema, as the settings forms and the JSON editor read it: its type, title, description and default,
/// and the <c>x-</c> marks a server adds (group, shared only, restart, warning, local default, path, hidden).
/// </summary>
public sealed class SchemaNode
{
    private readonly JsonObject _node;

    /// <summary>Reads a schema.</summary>
    public SchemaNode(JsonObject node)
    {
        _node = node;
        List<string> types = node["type"] switch
        {
            JsonArray many => [.. many.Select(each => (string?)each).OfType<string>()],
            JsonValue one => [(string)one!],
            _ => [],
        };
        Nullable = types.Contains("null");
        Type = types.FirstOrDefault(each => each != "null") ?? "object";
        Properties = node["properties"] is JsonObject properties
            ? [.. properties.Select(each => (each.Key, new SchemaNode(each.Value!.AsObject())))]
            : [];
        Items = node["items"] is JsonObject items ? new SchemaNode(items) : null;
        Required = node["required"] is JsonArray required ? [.. required.Select(each => (string)each!)] : [];
        Enum = node["enum"] is JsonArray values ? [.. values.Select(each => (string)each!)] : [];
    }

    /// <summary>Reads a schema from its JSON.</summary>
    public static SchemaNode Parse(string json) => new(JsonNode.Parse(json)!.AsObject());

    /// <summary>Its type other than null: object, array, string, integer, number or boolean.</summary>
    public string Type { get; }

    /// <summary>Whether it may be null, that is left out.</summary>
    public bool Nullable { get; }

    /// <summary>Its name, as people read it.</summary>
    public string Title => UiText.Schema((string?)_node["title"]) ?? "";

    /// <summary>What it is for.</summary>
    public string Description => UiText.Schema((string?)_node["description"]) ?? "";

    /// <summary>The group it is shown in.</summary>
    public string? Category => UiText.Schema((string?)_node["x-category"]);

    /// <summary>Whether it applies to a shared server only.</summary>
    public bool Shared => (bool?)_node["x-shared"] == true;

    /// <summary>Whether it applies after the server restarts.</summary>
    public bool Restart => (bool?)_node["x-restart"] == true;

    /// <summary>Whether it is not changed: it is left out of the forms.</summary>
    public bool Hidden => (bool?)_node["x-hidden"] == true || (bool?)_node["readOnly"] == true;

    /// <summary>Whether it is a file or folder on the server's computer.</summary>
    public bool IsPath => (bool?)_node["x-path"] == true;

    /// <summary>What a value weakens, when it does.</summary>
    public string? Warning => UiText.Schema((string?)_node["x-warning"]);

    /// <summary>The value the warning is about.</summary>
    public JsonNode? WarnWhen => _node["x-warnWhen"];

    /// <summary>Its value when left out.</summary>
    public JsonNode? Default => _node["default"];

    /// <summary>Its value when left out, on a local server or a shared one.</summary>
    public JsonNode? DefaultFor(bool local) => local && _node["x-localDefault"] is { } localDefault ? localDefault : Default;

    /// <summary>The least it may be.</summary>
    public decimal? Minimum => (decimal?)_node["minimum"];

    /// <summary>The most it may be.</summary>
    public decimal? Maximum => (decimal?)_node["maximum"];

    /// <summary>The values it may take, when only some.</summary>
    public IReadOnlyList<string> Enum { get; }

    /// <summary>The options of an object, in order.</summary>
    public IReadOnlyList<(string Key, SchemaNode Schema)> Properties { get; }

    /// <summary>The options it must have.</summary>
    public IReadOnlyList<string> Required { get; }

    /// <summary>What an array holds.</summary>
    public SchemaNode? Items { get; }

    /// <summary>Whether an object may hold only the options listed.</summary>
    public bool Closed => (bool?)_node["additionalProperties"] == false;

    /// <summary>An option of an object.</summary>
    public SchemaNode? Property(string key) => Properties.FirstOrDefault(each => each.Key == key).Schema;

    /// <summary>The part of the schema at a path of keys and positions.</summary>
    public SchemaNode? At(IEnumerable<object> path)
    {
        SchemaNode? at = this;
        foreach (object step in path)
            at = step is string key ? at?.Property(key) : at?.Items;
        return at;
    }

    /// <summary>A value to start with, as JSON text: the default, or an empty one of its type.</summary>
    /// <param name="local">True when editing a local server configuration.</param>
    /// <returns>JSON text suitable as an initial value for this option.</returns>
    public string Sample(bool local) =>
        DefaultFor(local)?.ToJsonString()
        ?? (Enum.Count > 0 ? JsonValue.Create(Enum[0]).ToJsonString() : null)
        ?? Type switch
        {
            "string" => "\"\"",
            "integer" or "number" => (Minimum ?? 0).ToString(CultureInfo.InvariantCulture),
            "boolean" => "false",
            "array" => "[]",
            _ => "{}",
        };

    /// <summary>A new value of it, made of its required options.</summary>
    public JsonNode New(bool local)
    {
        if (Type != "object")
            return JsonNode.Parse(Sample(local))!;
        JsonObject made = [];
        foreach (string key in Required)
            if (Property(key) is { } option)
                made[key] = option.New(local);
        return made;
    }
}

/// <summary>Something wrong in a configuration: where, and what.</summary>
/// <param name="Line">Its line, from 1; 0 for the whole text.</param>
/// <param name="Message">What is wrong.</param>
public sealed record JsonProblem(int Line, string Message)
{
    /// <summary>As people read it.</summary>
    public override string ToString() => Line > 0 ? (UiText.Spanish ? $"Línea {Line}: {Message}" : $"Line {Line}: {Message}") : Message;
}

/// <summary>A piece of JSON text: a key, a string, a number, a word (true, false, null) or a mark.</summary>
/// <param name="Kind">key, string, number, word or mark.</param>
/// <param name="Start">Where it starts.</param>
/// <param name="Length">How long it is.</param>
/// <param name="Path">For a key, the path of what it names; for a value, the path of the value.</param>
public sealed record JsonToken(string Kind, int Start, int Length, IReadOnlyList<object> Path)
{
    /// <summary>Where it ends.</summary>
    public int End => Start + Length;
}

/// <summary>What is wanted where the caret is: a key of an object, a value, or nothing known.</summary>
/// <param name="Path">The path of the object or array the caret is in, or of the value.</param>
/// <param name="Wants">key, value or nothing.</param>
/// <param name="Start">Where the text to replace starts.</param>
/// <param name="Length">How long the text to replace is.</param>
/// <param name="Typed">What is typed of it so far, without quotes.</param>
/// <param name="Keys">The keys the object has, before and after the caret.</param>
/// <param name="Editing">The key under the caret, when an existing key is being changed.</param>
public sealed record JsonCaret(
    IReadOnlyList<object> Path,
    string Wants,
    int Start,
    int Length,
    string Typed,
    IReadOnlySet<string> Keys,
    string? Editing = null
);

/// <summary>A choice the editor offers.</summary>
/// <param name="Label">What it shows.</param>
/// <param name="Detail">What it is for.</param>
/// <param name="Insert">The text it puts in.</param>
/// <param name="Caret">Where the caret goes, from the start of what it puts in.</param>
/// <param name="Description">What the option does, at more length.</param>
public sealed record JsonCompletion(string Label, string Detail, string Insert, int Caret, string Description = "")
{
    /// <inheritdoc/>
    public override string ToString() => Label;
}

/// <summary>
/// Reads JSON text that may be half written: its pieces with their paths (for colours, descriptions and where a problem
/// is), what is wanted at a place (for completion), and checks it against a schema.
/// </summary>
public static class JsonText
{
    private sealed class Frame(bool isObject, IReadOnlyList<object> path)
    {
        public bool IsObject { get; } = isObject;
        public IReadOnlyList<object> Path { get; } = path;
        public string? Key { get; set; }
        public bool AfterColon { get; set; }
        public int Index { get; set; }
        public HashSet<string> Keys { get; } = [];
    }

    /// <summary>The pieces of the text, in order; text that is not JSON is skipped.</summary>
    public static List<JsonToken> Tokens(string text) => Scan(text, int.MaxValue, out _);

    /// <summary>What is wanted at a place in the text.</summary>
    public static JsonCaret At(string text, int caret)
    {
        Scan(text, caret, out JsonCaret? found);
        return found ?? new JsonCaret([], "nothing", caret, 0, "", new HashSet<string>());
    }

    private static List<JsonToken> Scan(string text, int caret, out JsonCaret? found)
    {
        found = null;
        List<JsonToken> tokens = [];
        Stack<Frame> frames = new();
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }
            if (found is null && caret <= i)
                found = Wanted(frames, caret, 0, "");
            Frame? frame = frames.Count > 0 ? frames.Peek() : null;
            if (c == '"')
            {
                int start = i++;
                while (i < text.Length && text[i] != '"' && text[i] != '\n')
                    i += text[i] == '\\' ? 2 : 1;
                bool closed = i < text.Length && text[i] == '"';
                if (closed)
                    i++;
                int length = Math.Min(i, text.Length) - start;
                string inside = text.Substring(start + 1, Math.Max(0, length - (closed ? 2 : 1)));
                bool isKey = frame is { IsObject: true, AfterColon: false };
                if (found is null && caret > start && (caret < start + length || !closed && caret <= start + length))
                    found = Wanted(frames, start, length, inside[..Math.Min(inside.Length, caret - start - 1)], Unescape(inside));
                if (isKey)
                {
                    frame!.Key = Unescape(inside);
                    frame.Keys.Add(frame.Key);
                    tokens.Add(new JsonToken("key", start, length, [.. frame.Path, frame.Key]));
                }
                else
                {
                    tokens.Add(new JsonToken("string", start, length, ValuePath(frame)));
                }
                continue;
            }
            if (c is '{' or '[')
            {
                tokens.Add(new JsonToken("mark", i, 1, ValuePath(frame)));
                frames.Push(new Frame(c == '{', ValuePath(frame)));
                i++;
                continue;
            }
            if (c is '}' or ']')
            {
                tokens.Add(new JsonToken("mark", i, 1, frame?.Path ?? []));
                if (frames.Count > 0)
                    frames.Pop();
                i++;
                continue;
            }
            if (c == ':')
            {
                if (frame is not null)
                    frame.AfterColon = true;
                tokens.Add(new JsonToken("mark", i, 1, frame?.Path ?? []));
                i++;
                continue;
            }
            if (c == ',')
            {
                if (frame is not null)
                {
                    frame.AfterColon = false;
                    frame.Key = null;
                    frame.Index++;
                }
                tokens.Add(new JsonToken("mark", i, 1, frame?.Path ?? []));
                i++;
                continue;
            }
            int wordStart = i;
            while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] is not (',' or ':' or '{' or '}' or '[' or ']' or '"'))
                i++;
            string word = text[wordStart..i];
            if (found is null && caret > wordStart && caret <= i)
                found = Wanted(frames, wordStart, i - wordStart, word[..(caret - wordStart)]);
            tokens.Add(new JsonToken(word is "true" or "false" or "null" ? "word" : "number", wordStart, i - wordStart, ValuePath(frame)));
        }
        if (found is null && caret <= text.Length)
            found = Wanted(frames, caret, 0, "");
        return tokens;
    }

    private static IReadOnlyList<object> ValuePath(Frame? frame) =>
        frame is null ? []
        : frame.IsObject
            ? frame.Key is { } key ? [.. frame.Path, key]
                : frame.Path
        : [.. frame.Path, frame.Index];

    // The object's keys are read as the scan goes on, so the ones after the caret count too.
    private static JsonCaret? Wanted(Stack<Frame> frames, int start, int length, string typed, string? editing = null)
    {
        if (frames.Count == 0)
            return null;
        Frame frame = frames.Peek();
        if (frame.IsObject && !frame.AfterColon)
            return new JsonCaret(frame.Path, "key", start, length, typed, frame.Keys, editing);
        return new JsonCaret(ValuePath(frame), "value", start, length, typed, frame.Keys);
    }

    private static string Unescape(string inside)
    {
        try
        {
            using JsonDocument text = JsonDocument.Parse($"\"{inside}\"");
            return text.RootElement.GetString() ?? inside;
        }
        catch (JsonException)
        {
            return inside;
        }
    }

    /// <summary>The choices at a place in the text, filtered by what is typed.</summary>
    /// <param name="text">JSON text in the editor.</param>
    /// <param name="caret">Zero-based insertion point in the editor text.</param>
    /// <param name="schema">Schema describing the available server options.</param>
    /// <param name="local">True when editing a local server configuration.</param>
    /// <returns>Completion candidates at the insertion point.</returns>
    public static IReadOnlyList<JsonCompletion> Complete(string text, int caret, SchemaNode schema, bool local)
    {
        JsonCaret at = At(text, caret);
        List<JsonCompletion> choices = [];
        if (at.Wants == "key" && schema.At(at.Path) is { Type: "object" } container)
        {
            // Renaming a key that has its value already puts in the key alone.
            bool hasValue = text[Math.Min(text.Length, at.Start + at.Length)..].TrimStart().StartsWith(':');
            foreach ((string key, SchemaNode option) in container.Properties)
            {
                if (option.Hidden || (at.Keys.Contains(key) && key != at.Editing) || (local && option.Shared))
                    continue;
                string sample = option.Sample(local);
                string insert = hasValue ? $"\"{key}\"" : $"\"{key}\": {sample}";
                int inside = !hasValue && sample is "\"\"" or "[]" or "{}" ? insert.Length - 1 : insert.Length;
                choices.Add(new JsonCompletion(key, option.Title, insert, inside, Described(option)));
            }
        }
        else if (at.Wants == "value" && schema.At(at.Path) is { } value)
        {
            IEnumerable<string> words =
                value.Enum.Count > 0 ? value.Enum.Select(each => JsonValue.Create(each).ToJsonString())
                : value.Type == "boolean" ? ["true", "false"]
                : [value.Sample(local)];
            foreach (string word in words.Distinct())
                choices.Add(
                    new JsonCompletion(word, value.Title, word, word is "\"\"" or "[]" or "{}" ? 1 : word.Length, Described(value))
                );
            if (value.Nullable)
                choices.Add(new JsonCompletion("null", UiText.LeftOut, "null", 4, UiText.LeftOutTheOptionTakesItsDefault));
        }
        string typed = at.Typed.Trim('"');
        return [.. choices.Where(choice => choice.Label.Trim('"').StartsWith(typed, StringComparison.OrdinalIgnoreCase))];
    }

    /// <summary>What the key under a place in the text is for, or null.</summary>
    public static string? Describe(string text, int offset, SchemaNode schema) =>
        KeyAt(text, offset) is { } token && schema.At(token.Path) is { } option
            ? $"{option.Title}{(option.Restart ? " · after a restart" : "")}\n{Described(option)}"
            : null;

    /// <summary>The key under a place in the text, or null.</summary>
    public static JsonToken? KeyAt(string text, int offset) =>
        Tokens(text).FirstOrDefault(each => each.Kind == "key" && offset >= each.Start && offset < each.End);

    /// <summary>An option's description, with its default when it has one.</summary>
    private static string Described(SchemaNode option) =>
        option.Default is { } value && option.Type != "array"
            ? $"{option.Description} Default: {value.ToJsonString()}."
            : option.Description;

    /// <summary>What is wrong with the text: not JSON, or not what the schema allows. Empty when nothing is.</summary>
    /// <param name="text">JSON text in the editor.</param>
    /// <param name="schema">Schema describing the available server options.</param>
    /// <param name="local">True when editing a local server configuration.</param>
    /// <param name="value">Receives the parsed settings object when parsing succeeds.</param>
    /// <returns>Validation problems, or an empty list for valid input.</returns>
    public static IReadOnlyList<JsonProblem> Check(string text, SchemaNode schema, bool local, out JsonObject? value)
    {
        value = null;
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { AllowTrailingCommas = false });
        }
        catch (JsonException wrong)
        {
            string message = wrong.Message;
            int cut = message.IndexOf(" Path:", StringComparison.Ordinal) is var at and > 0
                ? at
                : message.IndexOf(" LineNumber:", StringComparison.Ordinal);
            if (cut > 0)
                message = message[..cut];
            return [new JsonProblem((int)(wrong.LineNumber ?? -1) + 1, message.TrimEnd('.'))];
        }
        if (node is not JsonObject root)
            return [new JsonProblem(1, UiText.Spanish ? "La configuración debe ser un objeto JSON: { … }." : "The configuration is an object: { … }.")];
        value = root;
        List<(IReadOnlyList<object> Path, string Message)> found = [];
        Check(root, schema, [], local, found);
        if (found.Count == 0)
            return [];
        Dictionary<string, int> lines = Lines(text);
        return
        [
            .. found.Select(problem =>
            {
                for (int length = problem.Path.Count; length >= 0; length--)
                    if (lines.TryGetValue(Key(problem.Path.Take(length)), out int line))
                        return new JsonProblem(line, problem.Message);
                return new JsonProblem(0, problem.Message);
            }),
        ];
    }

    private static void Check(
        JsonNode? node,
        SchemaNode schema,
        IReadOnlyList<object> path,
        bool local,
        List<(IReadOnlyList<object>, string)> found
    )
    {
        string name =
            path.Count > 0 && path[^1] is string key ? key
            : schema.Title is { Length: > 0 } title ? title
            : UiText.Spanish ? "El valor" : "it";
        if (node is null)
        {
            if (!schema.Nullable)
                found.Add((path, (UiText.Spanish ? $"{name} no puede ser nulo." : $"{name} cannot be null.")));
            return;
        }
        switch (schema.Type)
        {
            case "object" when node is JsonObject value:
                foreach (string required in schema.Required.Where(required => !value.ContainsKey(required)))
                    found.Add((path, UiText.Spanish
                        ? $"Falta el campo obligatorio «{required}» en {(path.Count > 0 ? name : "la configuración")}."
                        : $"{(path.Count > 0 ? name : "The configuration")} needs \"{required}\"."));
                foreach ((string option, JsonNode? inner) in value)
                {
                    if (schema.Property(option) is { } known)
                    {
                        if (local && known.Shared && inner is not null)
                            found.Add(([.. path, option], (UiText.Spanish ? $"\"{option}\" solo se aplica a servidores compartidos." : $"\"{option}\" applies to a shared server only.")));
                        Check(inner, known, [.. path, option], local, found);
                    }
                    else if (schema.Closed)
                    {
                        string? like = schema
                            .Properties.Select(each => each.Key)
                            .FirstOrDefault(each => string.Equals(each, option, StringComparison.OrdinalIgnoreCase) || Close(each, option));
                        found.Add(([.. path, option], UiText.Spanish
                            ? $"No se reconoce la opción «{option}».{(like is not null ? $" ¿Querías decir «{like}»?" : "")}"
                            : $"\"{option}\" is not an option{(like is not null ? $": \"{like}\"?" : ".")}"));
                    }
                }
                break;
            case "array" when node is JsonArray list:
                for (int at = 0; at < list.Count; at++)
                    if (schema.Items is { } items)
                        Check(list[at], items, [.. path, at], local, found);
                break;
            case "string" when node is JsonValue text && text.TryGetValue(out string? value):
                if (schema.Enum.Count > 0 && !schema.Enum.Contains(value))
                    found.Add((path, UiText.Spanish ? $"Valores admitidos para «{name}»: {string.Join(", ", schema.Enum)}." : $"{name} is one of: {string.Join(", ", schema.Enum)}."));
                break;
            case "integer" or "number" when node is JsonValue number && number.TryGetValue(out decimal value):
                if (schema.Type == "integer" && value != decimal.Truncate(value))
                    found.Add((path, UiText.Spanish ? $"«{name}» debe ser un número entero." : $"{name} is a whole number."));
                else if (value < schema.Minimum || value > schema.Maximum)
                    found.Add((path, UiText.Spanish
                        ? (schema.Minimum, schema.Maximum) switch
                        {
                            (null, var max) => $"«{name}» debe ser menor o igual que {max}.",
                            (var min, null) => $"«{name}» debe ser mayor o igual que {min}.",
                            _ => $"«{name}» debe estar entre {schema.Minimum} y {schema.Maximum}.",
                        }
                        : $"{name} is from {schema.Minimum} to {schema.Maximum}."));
                break;
            case "boolean" when node is JsonValue flag && flag.TryGetValue(out bool _):
                break;
            default:
                found.Add((path, UiText.Spanish ? $"«{name}» debe ser {Article(schema.Type)}." : $"{name} is {Article(schema.Type)}."));
                break;
        }
    }

    private static string Article(string type) =>
        type switch
        {
            "object" => UiText.AnObject,
            "array" => UiText.AList,
            "string" => UiText.TextInQuotes,
            "integer" => UiText.AWholeNumber,
            "number" => UiText.ANumber,
            "boolean" => UiText.TrueOrFalse,
            _ => type,
        };

    private static bool Close(string a, string b) =>
        a.Length > 3 && b.Length > 3 && Distance(a.ToLowerInvariant(), b.ToLowerInvariant()) <= 2;

    private static int Distance(string a, string b)
    {
        int[] row = [.. Enumerable.Range(0, b.Length + 1)];
        for (int i = 1; i <= a.Length; i++)
        {
            int previous = row[0];
            row[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int was = row[j];
                row[j] = Math.Min(Math.Min(row[j] + 1, row[j - 1] + 1), previous + (a[i - 1] == b[j - 1] ? 0 : 1));
                previous = was;
            }
        }
        return row[b.Length];
    }

    private static string Key(IEnumerable<object> path) =>
        string.Join("/", path.Select(step => Convert.ToString(step, CultureInfo.InvariantCulture)));

    /// <summary>The line, from 1, of each key and array item, by path.</summary>
    private static Dictionary<string, int> Lines(string text)
    {
        int[] starts = [0, .. text.Select((c, at) => (c, at)).Where(each => each.c == '\n').Select(each => each.at + 1)];
        int LineOf(int offset)
        {
            int at = Array.BinarySearch(starts, offset);
            return at >= 0 ? at + 1 : ~at;
        }
        Dictionary<string, int> lines = new() { [""] = 1 };
        foreach (JsonToken token in Tokens(text))
            lines.TryAdd(Key(token.Path), LineOf(token.Start));
        return lines;
    }
}
