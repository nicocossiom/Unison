using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Styling;
using TextMateSharp.Grammars;

namespace Unison.Studio.Theme;

/// <summary>A VS Code TextMate syntax theme choice for <see cref="Views.CodeEditorView"/>.</summary>
public sealed record CodeThemeOption(string Id, string Name, ThemeName? Theme);

/// <summary>Selectable syntax themes for the AvaloniaEdit + TextMate code viewer.</summary>
public static class SyntaxThemes
{
    public const string SettingsKey = "code-theme";
    public const string Auto = "auto";

    public static IReadOnlyList<CodeThemeOption> All { get; } =
    [
        new(Auto, "Auto (match app)", null),
        new("dark-plus", "Dark+ (VS Code)", ThemeName.DarkPlus),
        new("light-plus", "Light+ (VS Code)", ThemeName.LightPlus),
        new("monokai", "Monokai", ThemeName.Monokai),
        new("dimmed-monokai", "Dimmed Monokai", ThemeName.DimmedMonokai),
        new("solarized-dark", "Solarized Dark", ThemeName.SolarizedDark),
        new("solarized-light", "Solarized Light", ThemeName.SolarizedLight),
        new("tomorrow-night-blue", "Tomorrow Night Blue", ThemeName.TomorrowNightBlue),
        new("quiet-light", "Quiet Light", ThemeName.QuietLight),
        new("high-contrast-dark", "High Contrast Dark", ThemeName.HighContrastDark),
    ];

    public static string CurrentId { get; private set; } = Auto;

    /// <summary>Raised whenever the code theme or app light/dark variant changes.</summary>
    public static event Action? Changed;

    public static void Apply(string? id)
    {
        CurrentId = All.Any(each => each.Id == id) ? id! : Auto;
        Changed?.Invoke();
    }

    public static void NotifyAppThemeChanged() => Changed?.Invoke();

    public static ThemeName Resolve()
    {
        CodeThemeOption? chosen = All.FirstOrDefault(each => each.Id == CurrentId);
        if (chosen?.Theme is { } explicitTheme)
            return explicitTheme;
        bool dark = Application.Current?.ActualThemeVariant != ThemeVariant.Light;
        return dark ? ThemeName.DarkPlus : ThemeName.LightPlus;
    }
}
