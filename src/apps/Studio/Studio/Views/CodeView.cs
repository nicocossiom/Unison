using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;

namespace Unison.Studio.Views;

/// <summary>
/// Text in colours by its language: JSON, XML or HTML, C#, and logs (errors and warnings stand out). The colours are the
/// theme's, so they follow it.
/// </summary>
public sealed partial class CodeView : SelectableTextBlock
{
    /// <summary>The text.</summary>
    public static readonly StyledProperty<string?> CodeProperty = AvaloniaProperty.Register<CodeView, string?>(nameof(Code));

    /// <summary>Its language: json, xml, csharp, log or text.</summary>
    public static readonly StyledProperty<string> LanguageProperty = AvaloniaProperty.Register<CodeView, string>(nameof(Language), "text");

    /// <summary>How much of the text is coloured; the rest is shown plain, since colours take long to lay out.</summary>
    private const int MostColoured = 48_000;

    /// <summary>The text.</summary>
    public string? Code
    {
        get => GetValue(CodeProperty);
        set => SetValue(CodeProperty, value);
    }

    /// <summary>Its language.</summary>
    public string Language
    {
        get => GetValue(LanguageProperty);
        set => SetValue(LanguageProperty, value);
    }

    /// <inheritdoc/>
    protected override Type StyleKeyOverride => typeof(SelectableTextBlock);

    /// <inheritdoc/>
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == CodeProperty || change.Property == LanguageProperty)
            Build();
    }

    private void Build()
    {
        string all = Code ?? "";
        Inlines ??= [];
        Inlines.Clear();
        // Coloured up to a line's end past the most coloured.
        int cut =
            all.Length <= MostColoured ? all.Length
            : all.IndexOf('\n', MostColoured) is >= 0 and int end ? end
            : all.Length;
        string code = all[..cut];
        string rest = all[cut..];
        Regex? pattern = Language switch
        {
            "json" => Json(),
            "xml" => Xml(),
            "log" => Log(),
            "csharp" => CSharp(),
            _ => null,
        };
        if (pattern is null)
        {
            Inlines.Add(new Run(all));
            return;
        }
        int at = 0;
        foreach (Match match in pattern.Matches(code))
        {
            if (match.Index > at)
                Inlines.Add(new Run(code[at..match.Index]));
            Inlines.Add(Coloured(match.Value, ColourOf(match)));
            at = match.Index + match.Length;
        }
        if (at < code.Length || rest.Length > 0)
            Inlines.Add(new Run(code[at..] + rest));
    }

    private static string? ColourOf(Match match)
    {
        foreach ((string group, string resource) in Colours)
            if (match.Groups[group].Success)
                return resource;
        return null;
    }

    private static readonly (string Group, string Resource)[] Colours =
    [
        ("key", "Accent"),
        ("string", "Pass"),
        ("number", "Busy"),
        ("word", "Busy"),
        ("tag", "Accent"),
        ("attribute", "Busy"),
        ("value", "Pass"),
        ("comment", "Muted"),
        ("error", "Fail"),
        ("warning", "Busy"),
        ("time", "Muted"),
        ("keyword", "Accent"),
    ];

    private Run Coloured(string text, string? resource)
    {
        Run run = new(text);
        if (resource is not null)
            run.Bind(TextElement.ForegroundProperty, this.GetResourceObservable(resource));
        return run;
    }

    [GeneratedRegex(
        """(?<key>"(?:[^"\\]|\\.)*"(?=\s*:))|(?<string>"(?:[^"\\]|\\.)*")|(?<number>-?\b\d+(?:\.\d+)?(?:[eE][+-]?\d+)?\b)|(?<word>\b(?:true|false|null)\b)"""
    )]
    private static partial Regex Json();

    [GeneratedRegex("""(?<comment><!--[\s\S]*?-->)|(?<tag></?[\w:.-]+|/?>)|(?<attribute>[\w:.-]+(?==))|(?<value>"[^"]*"|'[^']*')""")]
    private static partial Regex Xml();

    [GeneratedRegex(
        @"(?<error>^.*\b(?:error|fail(?:ed|ure)?|exception)\b.*$)|(?<warning>^.*\bwarn(?:ing)?\b.*$)|(?<time>^\[?\d{1,4}[-:/.]\d{2}[-:/.T\d ,.:]*\]?)",
        RegexOptions.Multiline | RegexOptions.IgnoreCase
    )]
    private static partial Regex Log();

    /// <summary>
    /// C#: comments; strings (raw, verbatim, interpolated) and characters; the name of an attribute that starts a line;
    /// keywords; numbers.
    /// </summary>
    [GeneratedRegex(
        """(?<comment>//[^\n]*|/\*[\s\S]*?\*/)|(?<string>\$*"{3,}[\s\S]*?"{3,}|\$?@\$?"(?:[^"]|"")*"|\$?"(?:[^"\\\n]|\\.)*"|'(?:[^'\\\n]|\\.)')|(?<attribute>(?<=^[ \t]*\[)[\w.]+)|(?<keyword>\b(?:abstract|and|as|async|await|base|bool|break|byte|case|catch|char|checked|class|const|continue|decimal|default|delegate|do|double|else|enum|event|explicit|extern|false|finally|fixed|float|for|foreach|get|global|goto|if|implicit|in|init|int|interface|internal|is|lock|long|nameof|namespace|new|not|null|object|operator|or|out|override|params|partial|private|protected|public|readonly|record|ref|required|return|sbyte|sealed|set|short|sizeof|stackalloc|static|string|struct|switch|this|throw|true|try|typeof|uint|ulong|unchecked|unsafe|ushort|using|var|virtual|void|volatile|when|where|while|with|yield)\b)|(?<number>\b0[xX][0-9a-fA-F_]+\b|\b\d[\d_]*(?:\.\d+)?(?:[eE][+-]?\d+)?[fFdDmMuUlL]*\b)""",
        RegexOptions.Multiline
    )]
    private static partial Regex CSharp();
}
