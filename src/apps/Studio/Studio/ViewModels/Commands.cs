using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Avalonia.Input;

namespace Unison.Studio.ViewModels;

/// <summary>Something the Studio can do from the command palette or a shortcut.</summary>
/// <param name="Id">Its key, for shortcuts.</param>
/// <param name="Title">What it does, as the palette lists it.</param>
/// <param name="Group">The kind of thing: go to, server, theme, view.</param>
/// <param name="Icon">The icon resource key, without "Icon.".</param>
/// <param name="Run">Doing it.</param>
public sealed record AppCommand(string Id, string Title, string Group, string Icon, Action Run)
{
    /// <summary>Its shortcut as text; empty when it has none.</summary>
    public string Gesture { get; init; } = "";

    /// <summary>Whether it has a shortcut.</summary>
    public bool HasGesture => Gesture.Length > 0;
}

/// <summary>Keyboard shortcuts: the defaults, and the ones a person changed, kept in the settings.</summary>
public sealed class Shortcuts(ISettings settings)
{
    private const string SettingsKey = "shortcuts";

    /// <summary>Ctrl on Windows and Linux, Cmd on macOS.</summary>
    public static string Mod { get; } = OperatingSystem.IsMacOS() || OperatingSystem.IsIOS() ? "Meta" : "Ctrl";

    /// <summary>The shortcuts the Studio starts with, by command.</summary>
    public static IReadOnlyDictionary<string, string> Defaults { get; } =
        new Dictionary<string, string>
        {
            ["palette"] = $"{Mod}+K",
            ["go:home"] = $"{Mod}+D1",
            ["go:run"] = $"{Mod}+D2",
            ["go:tests"] = $"{Mod}+D3",
            ["go:results"] = $"{Mod}+D4",
            ["go:computers"] = $"{Mod}+D5",
            ["go:apps"] = $"{Mod}+D6",
            ["go:admin"] = $"{Mod}+D7",
            ["go:settings"] = $"{Mod}+OemComma",
            ["sidebar"] = $"{Mod}+B",
            ["help"] = "F1",
            ["refresh"] = "F5",
            ["servers"] = $"{Mod}+Shift+S",
        };

    private Dictionary<string, string>? _changed;

    private Dictionary<string, string> Changed
    {
        get
        {
            if (_changed is null)
            {
                try
                {
                    _changed =
                        JsonSerializer.Deserialize(settings.Get(SettingsKey) ?? "{}", SettingsJson.Default.DictionaryStringString) ?? [];
                }
                catch (JsonException)
                {
                    _changed = [];
                }
            }
            return _changed;
        }
    }

    /// <summary>A command's shortcut; empty when it has none.</summary>
    /// <param name="command">Identifier of the command whose shortcut is being configured.</param>
    /// <returns>The configured gesture, or the default for this command.</returns>
    public string For(string command) =>
        Changed.TryGetValue(command, out string? changed) ? changed : Defaults.GetValueOrDefault(command, "");

    /// <summary>Gives a command another shortcut, or none with an empty one; the default again with null.</summary>
    /// <param name="command">Identifier of the command whose shortcut is being configured.</param>
    /// <param name="gesture">Keyboard gesture in Studio shortcut notation.</param>
    public void Set(string command, string? gesture)
    {
        if (gesture is null)
            Changed.Remove(command);
        else
        {
            // One shortcut does one thing: another command using it loses it.
            foreach (
                string other in Defaults
                    .Keys.Concat(Changed.Keys)
                    .Distinct()
                    .Where(each => each != command && For(each) == gesture)
                    .ToList()
            )
                Changed[other] = "";
            Changed[command] = gesture;
        }
        settings.Set(SettingsKey, JsonSerializer.Serialize(Changed, SettingsJson.Default.DictionaryStringString));
    }

    /// <summary>The command a shortcut belongs to.</summary>
    public string? Match(string pressed, IEnumerable<string> commands)
    {
        string? normal = Normalize(pressed);
        return normal is null ? null : commands.FirstOrDefault(command => Normalize(For(command)) == normal);
    }

    /// <summary>A shortcut written one way, so that two spellings of it compare equal; null when it does not parse.</summary>
    public static string? Normalize(string gesture)
    {
        if (gesture.Length == 0)
            return null;
        try
        {
            return KeyGesture.Parse(gesture).ToString();
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>A shortcut as people read it: Ctrl+1 rather than Ctrl+D1.</summary>
    /// <param name="gesture">Keyboard gesture in Studio shortcut notation.</param>
    /// <returns>The gesture formatted for display.</returns>
    public static string Show(string gesture) =>
        gesture.Length == 0
            ? ""
            : string.Join(
                "+",
                gesture
                    .Split('+')
                    .Select(part =>
                        part switch
                        {
                            "Meta" => "Cmd",
                            "OemComma" => ",",
                            "OemPeriod" => ".",
                            "OemQuestion" => "/",
                            _ when part.Length == 2 && part[0] == 'D' && char.IsDigit(part[1]) => part[1..],
                            _ => part,
                        }
                    )
            );

    /// <summary>A key and its modifiers as a shortcut, or null for a modifier on its own.</summary>
    public static string? FromKey(Key key, KeyModifiers modifiers)
    {
        if (
            key
            is Key.LeftCtrl
                or Key.RightCtrl
                or Key.LeftShift
                or Key.RightShift
                or Key.LeftAlt
                or Key.RightAlt
                or Key.LWin
                or Key.RWin
                or Key.None
        )
            return null;
        return new KeyGesture(key, modifiers).ToString();
    }
}
