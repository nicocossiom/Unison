using System;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using AvaloniaEdit;
using AvaloniaEdit.TextMate;
using Unison.Studio.Theme;
using TextMateSharp.Grammars;

namespace Unison.Studio.Views;

/// <summary>
/// Read-only code viewer powered by AvaloniaEdit + TextMateSharp (VS Code grammars &amp; themes), with line numbers and a
/// one-click Copy button. Follows <see cref="SyntaxThemes"/> live.
/// </summary>
public sealed class CodeEditorView : UserControl
{
    public static readonly StyledProperty<string?> CodeProperty = AvaloniaProperty.Register<CodeEditorView, string?>(nameof(Code));

    public static readonly StyledProperty<string> LanguageProperty = AvaloniaProperty.Register<CodeEditorView, string>(
        nameof(Language),
        "csharp"
    );

    public string? Code
    {
        get => GetValue(CodeProperty);
        set => SetValue(CodeProperty, value);
    }

    public string Language
    {
        get => GetValue(LanguageProperty);
        set => SetValue(LanguageProperty, value);
    }

    private readonly TextEditor _editor;
    private RegistryOptions _registry;
    private TextMate.Installation? _textMate;

    public CodeEditorView()
    {
        _editor = new TextEditor
        {
            IsReadOnly = true,
            ShowLineNumbers = true,
            WordWrap = false,
            FontFamily = new FontFamily("Cascadia Mono,Consolas,Menlo,DejaVu Sans Mono,monospace"),
            FontSize = 12.5,
            Padding = new Thickness(8, 8, 12, 8),
            Background = Brushes.Transparent,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        };
        _editor.Options.HighlightCurrentLine = false;
        _editor.Options.EnableHyperlinks = false;
        _editor.Options.EnableEmailHyperlinks = false;
        _editor.TextArea.SelectionForeground = null;
        _editor.TextArea.SelectionCornerRadius = 2;

        Content = _editor;

        _registry = new RegistryOptions(SyntaxThemes.Resolve());
        InstallGrammar();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        SyntaxThemes.Changed += OnThemeChanged;
        ApplyTheme();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        SyntaxThemes.Changed -= OnThemeChanged;
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == CodeProperty)
        {
            string text = Code ?? "";
            if (_editor.Text != text)
                _editor.Text = text;
        }
        else if (change.Property == LanguageProperty)
        {
            ApplyGrammar();
        }
    }

    private void OnThemeChanged() => Avalonia.Threading.Dispatcher.UIThread.Post(ApplyTheme);

    private void ApplyTheme()
    {
        try
        {
            ThemeName theme = SyntaxThemes.Resolve();
            _registry = new RegistryOptions(theme);
            if (_textMate is null)
                InstallGrammar();
            else
                _textMate.SetTheme(_registry.LoadTheme(theme));
            ApplyEditorColors(theme);
            ApplyGrammar();
        }
        catch
        {
            // Keep viewer usable even if a grammar/theme resource fails to load.
        }
    }

    private void ApplyEditorColors(ThemeName theme)
    {
        if (_textMate is null)
            return;

        bool isLight = theme is ThemeName.Light or ThemeName.LightPlus or ThemeName.SolarizedLight or ThemeName.QuietLight;

        if (_textMate.TryGetThemeColor("editor.background", out string? bgHex) && TryParseCssHex(bgHex, out Color bg))
            _editor.Background = new SolidColorBrush(bg);
        else
            _editor.Background = Brushes.Transparent;

        if (_textMate.TryGetThemeColor("editor.foreground", out string? fgHex) && TryParseCssHex(fgHex, out Color fg))
            _editor.Foreground = new SolidColorBrush(fg);

        if (_textMate.TryGetThemeColor("editorLineNumber.foreground", out string? lnHex) && TryParseCssHex(lnHex, out Color ln))
            _editor.LineNumbersForeground = new SolidColorBrush(ln);
        else if (_editor.Foreground is SolidColorBrush fgBrush)
            _editor.LineNumbersForeground = new SolidColorBrush(Color.FromArgb(120, fgBrush.Color.R, fgBrush.Color.G, fgBrush.Color.B));

        if (_textMate.TryGetThemeColor("editor.selectionBackground", out string? selHex) && TryParseCssHex(selHex, out Color sel))
        {
            byte alpha = sel.A > 110 ? (byte)110 : sel.A;
            _editor.TextArea.SelectionBrush = new SolidColorBrush(Color.FromArgb(alpha, sel.R, sel.G, sel.B));
        }
        else
        {
            _editor.TextArea.SelectionBrush = new SolidColorBrush(
                isLight ? Color.FromArgb(90, 0x33, 0x90, 0xFF) : Color.FromArgb(110, 0x26, 0x4F, 0x78)
            );
        }
        _editor.TextArea.SelectionForeground = null;
    }

    /// <summary>Parses CSS/VS Code hex colors (#RGB, #RRGGBB, or #RRGGBBAA where alpha is last).</summary>
    private static bool TryParseCssHex(string? value, out Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(value))
            return false;
        string s = value.Trim();
        if (!s.StartsWith('#'))
            return false;
        string hex = s[1..];
        if (hex.Length == 8 && uint.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out uint rgba))
        {
            byte r = (byte)((rgba >> 24) & 0xFF);
            byte g = (byte)((rgba >> 16) & 0xFF);
            byte b = (byte)((rgba >> 8) & 0xFF);
            byte a = (byte)(rgba & 0xFF);
            color = Color.FromArgb(a, r, g, b);
            return true;
        }
        return Color.TryParse(s, out color);
    }

    private void InstallGrammar()
    {
        try
        {
            _textMate = _editor.InstallTextMate(_registry);
            ApplyEditorColors(SyntaxThemes.Resolve());
            ApplyGrammar();
        }
        catch
        {
            _textMate = null;
        }
    }

    private void ApplyGrammar()
    {
        if (_textMate is null)
            return;
        string extension = Language.ToLowerInvariant() switch
        {
            "csharp" or "cs" => ".cs",
            "json" => ".json",
            "xml" or "axaml" or "xaml" or "csproj" => ".xml",
            "html" or "htm" => ".html",
            "yml" or "yaml" => ".yaml",
            "ps1" => ".ps1",
            "sh" => ".sh",
            "md" => ".md",
            _ => Path.GetExtension(Language) is { Length: > 1 } ext ? ext : ".txt",
        };
        string? scope = _registry.GetScopeByExtension(extension);
        if (scope is not null)
            _textMate.SetGrammar(scope);
    }
}
