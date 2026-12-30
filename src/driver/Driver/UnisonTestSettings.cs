using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Unison.Driver;

/// <summary>
/// A test project's settings: <c>unisontest.json</c> beside the program, then <c>unisontest.user.json</c> (one person's, which
/// a local build copies and a suite never carries), then the profile chosen in them. Each option is the environment
/// variable it stands for, set when the environment does not set it already: a server's run settings and the program's
/// own options come first.
/// </summary>
public static class UnisonTestSettings
{
    /// <summary>The settings shared by everyone who runs the project.</summary>
    public const string File = "unisontest.json";

    /// <summary>One person's settings over the shared ones, kept out of source control.</summary>
    public const string UserFile = "unisontest.user.json";

    /// <summary>The variable that chooses a profile, instead of the files' <c>profile</c>.</summary>
    public const string ProfileVariable = "UNISON_PROFILE";

    /// <summary>The options a file may set, with the variable each stands for and the values it takes.</summary>
    private static readonly Dictionary<string, (string Variable, string[]? Choices)> Options = new(StringComparer.Ordinal)
    {
        ["speed"] = (SessionOptions.SpeedVariable, ["full", "watchable", "slow"]),
        ["apps"] = (SessionOptions.AppWindowsVariable, ["background", "front", "headless"]),
        ["input"] = ("UNISON_INPUT", ["Direct", "Messages"]),
        ["video"] = (SessionOptions.VideoVariable, null),
        ["recordings"] = (SessionOptions.RecordingsVariable, ["Never", "OnFailure", "Always"]),
        ["screenshots"] = ("UNISON_SCREENSHOTS", null),
        ["trees"] = ("UNISON_TREES", null),
        ["results"] = ("UNISON_RESULTS", null),
        ["retries"] = ("UNISON_RETRIES", null),
        ["testTimeout"] = ("UNISON_TEST_TIMEOUT", null),
        ["failFast"] = ("UNISON_FAIL_FAST", null),
        ["parameters"] = (RunParameters.Variable, null),
    };

    /// <summary>
    /// Reads the settings beside the program and sets the environment variables they stand for that are not set yet;
    /// what is wrong with them otherwise, naming the file.
    /// </summary>
    /// <param name="args">The program's arguments, for <c>--profile</c>.</param>
    /// <param name="folder">Where the files are; the program's folder by default.</param>
    public static string? Apply(string[] args, string? folder = null)
    {
        folder ??= AppContext.BaseDirectory;
        Dictionary<string, (JsonElement Value, string File)> chosen = new(StringComparer.Ordinal);
        Dictionary<string, (JsonElement Options, string File)> profiles = new(StringComparer.OrdinalIgnoreCase);
        string? profile = null;
        List<JsonDocument> documents = [];
        try
        {
            foreach (string name in new[] { File, UserFile })
            {
                string path = Path.Combine(folder, name);
                if (!System.IO.File.Exists(path))
                    continue;
                JsonDocument document;
                try
                {
                    document = JsonDocument.Parse(
                        System.IO.File.ReadAllText(path),
                        new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }
                    );
                }
                catch (JsonException exception)
                {
                    return $"{name} is not valid JSON: {exception.Message}";
                }
                documents.Add(document);
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    return $"{name} holds an object of options.";
                foreach (JsonProperty property in document.RootElement.EnumerateObject())
                {
                    if (property.Name == "$schema")
                        continue;
                    if (property.Name == "profile")
                    {
                        if (property.Value.ValueKind != JsonValueKind.String)
                            return $"profile in {name} is the name of a profile.";
                        profile = property.Value.GetString();
                    }
                    else if (property.Name == "profiles")
                    {
                        if (property.Value.ValueKind != JsonValueKind.Object)
                            return $"profiles in {name} holds an object of profiles, each an object of options.";
                        foreach (JsonProperty each in property.Value.EnumerateObject())
                            profiles[each.Name] = (each.Value, name);
                    }
                    else if (Check(property, name) is { } problem)
                        return problem;
                    else
                        chosen[property.Name] = (property.Value, name);
                }
            }
            profile = UnisonTests.Values(args, "--profile").LastOrDefault() ?? Environment.GetEnvironmentVariable(ProfileVariable) ?? profile;
            if (!string.IsNullOrEmpty(profile))
            {
                if (!profiles.TryGetValue(profile!, out (JsonElement Options, string File) found))
                    return profiles.Count == 0
                        ? $"There is no profile {profile}: {File} has none."
                        : $"There is no profile {profile}; there are: {string.Join(", ", profiles.Keys)}.";
                if (found.Options.ValueKind != JsonValueKind.Object)
                    return $"The profile {profile} in {found.File} is an object of options.";
                foreach (JsonProperty property in found.Options.EnumerateObject())
                {
                    if (Check(property, $"the profile {profile} in {found.File}") is { } problem)
                        return problem;
                    chosen[property.Name] = (property.Value, found.File);
                }
            }
            foreach (KeyValuePair<string, (JsonElement Value, string File)> each in chosen)
            {
                string variable = Options[each.Key].Variable;
                if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(variable)))
                    Environment.SetEnvironmentVariable(variable, Value(each.Value.Value));
            }
            return null;
        }
        finally
        {
            foreach (JsonDocument document in documents)
                document.Dispose();
        }
    }

    /// <summary>What is wrong with an option, naming where it is; null when nothing is.</summary>
    private static string? Check(JsonProperty property, string where)
    {
        if (!Options.TryGetValue(property.Name, out (string Variable, string[]? Choices) option))
            return $"{where} has {property.Name}, which is not an option: {string.Join(", ", Options.Keys)}, profile, profiles.";
        JsonValueKind kind = property.Value.ValueKind;
        bool fits = property.Name switch
        {
            "screenshots" or "trees" or "failFast" => kind is JsonValueKind.True or JsonValueKind.False,
            "retries" or "testTimeout" => kind == JsonValueKind.Number && property.Value.TryGetInt32(out int number) && number >= 0,
            "parameters" => kind == JsonValueKind.Object
                && property.Value.EnumerateObject().All(each => each.Value.ValueKind == JsonValueKind.String),
            _ => kind == JsonValueKind.String,
        };
        if (!fits)
            return property.Name switch
            {
                "screenshots" or "trees" or "failFast" => $"{property.Name} in {where} is true or false.",
                "retries" or "testTimeout" => $"{property.Name} in {where} is a whole number.",
                "parameters" => $"parameters in {where} is an object of names and text values.",
                _ => $"{property.Name} in {where} is text.",
            };
        if (property.Name == "video")
        {
            try
            {
                Protocol.VideoSettings.Parse(property.Value.GetString());
            }
            catch (ArgumentException exception)
            {
                return $"video in {where}: {exception.Message}";
            }
        }
        if (option.Choices is { } choices && !choices.Contains(property.Value.GetString(), StringComparer.OrdinalIgnoreCase))
            return $"{property.Name} in {where} is one of {string.Join(", ", choices)}; not {property.Value.GetString()}.";
        return null;
    }

    /// <summary>An option's value as its variable takes it.</summary>
    private static string Value(JsonElement value) =>
        value.ValueKind switch
        {
            JsonValueKind.True => "1",
            JsonValueKind.False => "0",
            JsonValueKind.Number => value.GetInt32().ToString(System.Globalization.CultureInfo.InvariantCulture),
            JsonValueKind.Object => value.GetRawText(),
            _ => value.GetString() ?? "",
        };
}
