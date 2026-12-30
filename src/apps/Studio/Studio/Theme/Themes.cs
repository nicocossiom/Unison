using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;

namespace Unison.Studio.Theme;

/// <summary>
/// A colour theme: the surfaces, text, accent and state colours every view takes by name through dynamic resources.
/// </summary>
/// <param name="Id">Its key in settings.</param>
/// <param name="Name">What people see.</param>
/// <param name="Dark">Whether it is dark, for the controls' own light or dark look.</param>
/// <param name="Canvas">Behind everything.</param>
/// <param name="Panel">Cards and bars.</param>
/// <param name="Raised">Hovered, pressed and nested surfaces.</param>
/// <param name="Line">Borders and dividers.</param>
/// <param name="Ink">Text.</param>
/// <param name="Muted">Secondary text and icons.</param>
/// <param name="Accent">The one accent: primary actions, the selected area.</param>
/// <param name="OnAccent">Text and icons on the accent.</param>
/// <param name="Pass">Passed, ready, connected.</param>
/// <param name="Fail">Failed, stopped, refused.</param>
/// <param name="Busy">Running, waiting, warnings.</param>
public sealed record Palette(
    string Id,
    string Name,
    bool Dark,
    string Canvas,
    string Panel,
    string Raised,
    string Line,
    string Ink,
    string Muted,
    string Accent,
    string OnAccent,
    string Pass,
    string Fail,
    string Busy
);

/// <summary>The themes, and applying one to the running app.</summary>
public static class Themes
{
    /// <summary>Follows the system's light or dark setting.</summary>
    public const string System = "system";

    /// <summary>Every theme, in the order they are offered.</summary>
    public static IReadOnlyList<Palette> All { get; } =
    [
        new(
            "light",
            "Light",
            false,
            "#FAFAFA",
            "#FFFFFF",
            "#F2F3F5",
            "#E4E4E7",
            "#111113",
            "#71717A",
            "#18181B",
            "#FFFFFF",
            "#16A34A",
            "#DC2626",
            "#D97706"
        ),
        new(
            "dark",
            "Dark",
            true,
            "#0B0C0E",
            "#121316",
            "#1B1D22",
            "#272A30",
            "#EDEDEF",
            "#8A8F98",
            "#F4F4F5",
            "#0B0C0E",
            "#22C55E",
            "#EF4444",
            "#F59E0B"
        ),
        new(
            "black",
            "Black",
            true,
            "#000000",
            "#080808",
            "#121212",
            "#222222",
            "#FFFFFF",
            "#8E8E93",
            "#FFFFFF",
            "#000000",
            "#22C55E",
            "#F87171",
            "#FBBF24"
        ),
        new(
            "solarized-light",
            "Solarized Light",
            false,
            "#FDF6E3",
            "#FFFBEF",
            "#EEE8D5",
            "#E2DBC6",
            "#073642",
            "#657B83",
            "#268BD2",
            "#FDF6E3",
            "#859900",
            "#DC322F",
            "#B58900"
        ),
        new(
            "solarized-dark",
            "Solarized Dark",
            true,
            "#002B36",
            "#073642",
            "#0B4150",
            "#124B5A",
            "#EEE8D5",
            "#93A1A1",
            "#268BD2",
            "#FDF6E3",
            "#859900",
            "#DC322F",
            "#B58900"
        ),
        new(
            "dracula",
            "Dracula",
            true,
            "#282A36",
            "#21222C",
            "#343746",
            "#44475A",
            "#F8F8F2",
            "#A4A9CC",
            "#BD93F9",
            "#21222C",
            "#50FA7B",
            "#FF5555",
            "#F1FA8C"
        ),
        new(
            "tokyo-night",
            "Tokyo Night",
            true,
            "#1A1B26",
            "#16161E",
            "#24283B",
            "#292E42",
            "#C0CAF5",
            "#7A82AB",
            "#7AA2F7",
            "#16161E",
            "#9ECE6A",
            "#F7768E",
            "#E0AF68"
        ),
        new(
            "monokai",
            "Monokai",
            true,
            "#272822",
            "#1E1F1C",
            "#3E3D32",
            "#49483E",
            "#F8F8F2",
            "#A59F85",
            "#66D9EF",
            "#1E1F1C",
            "#A6E22E",
            "#F92672",
            "#E6DB74"
        ),
    ];

    /// <summary>The theme for an id; for <see cref="System"/>, light or dark as the system is.</summary>
    public static Palette Resolve(string? id)
    {
        if (id is null or System)
            return All.First(each => each.Id == (SystemIsDark() ? "dark" : "light"));
        return All.FirstOrDefault(each => each.Id == id) ?? All.First(each => each.Id == "dark");
    }

    /// <summary>Makes the app use a theme, at once, everywhere.</summary>
    public static void Apply(Application app, string? id)
    {
        Palette palette = Resolve(id);
        app.RequestedThemeVariant = palette.Dark ? ThemeVariant.Dark : ThemeVariant.Light;
        void Brush(string key, string colour) => app.Resources[key] = new SolidColorBrush(Color.Parse(colour));
        Brush("Canvas", palette.Canvas);
        Brush("Panel", palette.Panel);
        Brush("Raised", palette.Raised);
        Brush("Line", palette.Line);
        Brush("Ink", palette.Ink);
        Brush("Muted", palette.Muted);
        Brush("Accent", palette.Accent);
        Brush("OnAccent", palette.OnAccent);
        Brush("Pass", palette.Pass);
        Brush("Fail", palette.Fail);
        Brush("Busy", palette.Busy);
        Color accent = Color.Parse(palette.Accent);
        bool mono = Math.Max(accent.R, Math.Max(accent.G, accent.B)) - Math.Min(accent.R, Math.Min(accent.G, accent.B)) <= 8;
        int hoverDelta = mono ? (palette.Dark ? -22 : 24) : (palette.Dark ? 18 : -16);
        int pressDelta = mono ? (palette.Dark ? -42 : 44) : (palette.Dark ? -18 : -32);
        app.Resources["AccentHover"] = new SolidColorBrush(Shift(accent, hoverDelta));
        app.Resources["AccentPressed"] = new SolidColorBrush(Shift(accent, pressDelta));
        app.Resources["AccentSoft"] = new SolidColorBrush(accent, mono ? (palette.Dark ? 0.09 : 0.07) : (palette.Dark ? 0.16 : 0.11));
        app.Resources["AccentBorder"] = new SolidColorBrush(accent, mono ? 0.28 : (palette.Dark ? 0.45 : 0.35));
        // Always keep selected text clearly legible (never white-on-white on monochrome dark/black themes).
        app.Resources["SelectionFill"] = new SolidColorBrush(
            mono ? Color.Parse(palette.Dark ? "#71717A" : "#3F3F46") : accent,
            palette.Dark ? 0.42 : 0.24
        );
        SolidColorBrush onAccentBrush = new(Color.Parse(palette.OnAccent));
        app.Resources["CheckBoxCheckGlyphForegroundChecked"] = onAccentBrush;
        app.Resources["CheckBoxCheckGlyphForegroundCheckedPointerOver"] = onAccentBrush;
        app.Resources["CheckBoxCheckGlyphForegroundCheckedPressed"] = onAccentBrush;
        app.Resources["CheckBoxCheckGlyphForegroundIndeterminate"] = onAccentBrush;
        app.Resources["ToggleSwitchKnobFillOn"] = onAccentBrush;
        app.Resources["ToggleSwitchKnobFillOnPointerOver"] = onAccentBrush;
        app.Resources["ToggleSwitchKnobFillOnPressed"] = onAccentBrush;
        app.Resources["PassSoft"] = new SolidColorBrush(Color.Parse(palette.Pass), 0.15);
        app.Resources["FailSoft"] = new SolidColorBrush(Color.Parse(palette.Fail), 0.15);
        app.Resources["BusySoft"] = new SolidColorBrush(Color.Parse(palette.Busy), 0.15);
        app.Resources["Scrim"] = new SolidColorBrush(Colors.Black, palette.Dark ? 0.58 : 0.35);
        // Windows 11's caption buttons: a faint wash of the text colour on hover, fainter when pressed.
        app.Resources["CaptionHover"] = new SolidColorBrush(palette.Dark ? Colors.White : Colors.Black, palette.Dark ? 0.0605 : 0.0373);
        app.Resources["CaptionPressed"] = new SolidColorBrush(palette.Dark ? Colors.White : Colors.Black, palette.Dark ? 0.0419 : 0.0241);
        app.Resources["SystemAccentColor"] = accent;
        app.Resources["SystemAccentColorLight1"] = Shift(accent, 18);
        app.Resources["SystemAccentColorDark1"] = Shift(accent, -18);
        app.Resources["BrandLogo"] = palette.Dark ? app.Resources["BrandLogoDark"] : app.Resources["BrandLogoLight"];
        SyntaxThemes.NotifyAppThemeChanged();
    }

    private static Color Shift(Color color, int delta) =>
        Color.FromArgb(
            color.A,
            (byte)Math.Clamp(color.R + delta, 0, 255),
            (byte)Math.Clamp(color.G + delta, 0, 255),
            (byte)Math.Clamp(color.B + delta, 0, 255)
        );

    private static bool SystemIsDark() => Application.Current?.PlatformSettings?.GetColorValues().ThemeVariant == PlatformThemeVariant.Dark;
}
