using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Unison.Studio.ViewModels;

namespace Unison.Studio.Views;

/// <summary>
/// Edits JSON with colours, line numbers, lines with problems marked, choices from a schema (Ctrl+Space, or as a key is
/// typed) and the description of the key under the pointer. A text box with clear text types over the coloured text, in
/// the same monospaced font and line height, so both scroll together.
/// </summary>
public partial class JsonEditor : UserControl
{
    /// <summary>The text.</summary>
    public static readonly StyledProperty<string> TextProperty = AvaloniaProperty.Register<JsonEditor, string>(
        nameof(Text),
        "",
        defaultBindingMode: Avalonia.Data.BindingMode.TwoWay
    );

    /// <summary>The schema the text follows.</summary>
    public static readonly StyledProperty<SchemaNode?> SchemaProperty = AvaloniaProperty.Register<JsonEditor, SchemaNode?>(nameof(Schema));

    /// <summary>Whether it is a local server's configuration, whose shared-only options are not offered.</summary>
    public static readonly StyledProperty<bool> LocalProperty = AvaloniaProperty.Register<JsonEditor, bool>(nameof(Local));

    /// <summary>What is wrong with the text, by line.</summary>
    public static readonly StyledProperty<IReadOnlyList<JsonProblem>?> ProblemsProperty = AvaloniaProperty.Register<
        JsonEditor,
        IReadOnlyList<JsonProblem>?
    >(nameof(Problems));

    private const double Size = 13;
    private const double Line = 20;
    private const int Indent = 2;
    private double _charWidth;

    /// <summary>Makes it.</summary>
    public JsonEditor()
    {
        InitializeComponent();
        foreach (TextBlock block in new[] { Coloured, Gutter })
        {
            block.FontSize = Size;
            block.LineHeight = Line;
        }
        Box.FontSize = Size;
        Box.LineHeight = Line;
        ChoiceList.Focusable = false;
        Box.TextChanged += (_, _) => Typed();
        Box.AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        // Enter and Tab are handled as keys (indenting, accepting a choice): their characters are not typed as well.
        Box.AddHandler(TextInputEvent, (_, e) => e.Handled |= e.Text is "\r" or "\n" or "\r\n" or "\t", RoutingStrategies.Tunnel);
        Box.AddHandler(TextInputEvent, OnTextInput, RoutingStrategies.Bubble, handledEventsToo: true);
        _hintTimer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _hintTimer.Tick += (_, _) => ShowHint();
        Box.PointerMoved += OnPointerMoved;
        Box.PointerExited += (_, _) => HideHint();
        Box.AddHandler(KeyDownEvent, (_, _) => HideHint(), RoutingStrategies.Tunnel, handledEventsToo: true);
        Scroller.ScrollChanged += (_, _) =>
        {
            ((TranslateTransform)Gutter.RenderTransform!).Y = -Scroller.Offset.Y;
            HideHint();
        };
        ChoiceList.Tapped += (_, _) => Accept();
    }

    private readonly Avalonia.Threading.DispatcherTimer _hintTimer;

    /// <summary>The text.</summary>
    public string Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    /// <summary>The schema the text follows.</summary>
    public SchemaNode? Schema
    {
        get => GetValue(SchemaProperty);
        set => SetValue(SchemaProperty, value);
    }

    /// <summary>Whether it is a local server's configuration.</summary>
    public bool Local
    {
        get => GetValue(LocalProperty);
        set => SetValue(LocalProperty, value);
    }

    /// <summary>What is wrong with the text, by line.</summary>
    public IReadOnlyList<JsonProblem>? Problems
    {
        get => GetValue(ProblemsProperty);
        set => SetValue(ProblemsProperty, value);
    }

    /// <summary>Puts the caret at the start of a line and shows it.</summary>
    public void GoTo(int line)
    {
        string text = Box.Text ?? "";
        int at = 0;
        for (int i = 1; i < line && at >= 0; i++)
            at = text.IndexOf('\n', at) is var next and >= 0 ? next + 1 : -1;
        Box.Focus();
        Box.CaretIndex = Math.Max(0, at);
    }

    /// <inheritdoc/>
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TextProperty && Box.Text != Text)
            Box.Text = Text;
        else if (change.Property == ProblemsProperty)
            Number();
    }

    private void Typed()
    {
        string text = Box.Text ?? "";
        if (Text != text)
            Text = text;
        Colour(text);
        Number();
        if (Choices.IsOpen)
            Offer(false);
    }

    private void Colour(string text)
    {
        Coloured.Inlines ??= [];
        Coloured.Inlines.Clear();
        int at = 0;
        foreach (JsonToken token in JsonText.Tokens(text))
        {
            if (token.Start > at)
                Coloured.Inlines.Add(new Run(text[at..token.Start]));
            Run run = new(text.Substring(token.Start, token.Length));
            string? resource = token.Kind switch
            {
                "key" => "Accent",
                "string" => "Pass",
                "number" or "word" => "Busy",
                _ => null,
            };
            if (resource is not null)
                run.Bind(TextElement.ForegroundProperty, this.GetResourceObservable(resource));
            Coloured.Inlines.Add(run);
            at = token.End;
        }
        if (at < text.Length)
            Coloured.Inlines.Add(new Run(text[at..]));
        // An empty last line still has its height, as in the text box.
        if (text.EndsWith('\n'))
            Coloured.Inlines.Add(new Run(" "));
    }

    private void Number()
    {
        int lines = (Box.Text ?? "").Count(c => c == '\n') + 1;
        HashSet<int> wrong = [.. (Problems ?? []).Select(problem => problem.Line)];
        Gutter.Inlines ??= [];
        Gutter.Inlines.Clear();
        for (int line = 1; line <= lines; line++)
        {
            Run run = new(line.ToString(CultureInfo.InvariantCulture) + (line < lines ? "\n" : ""));
            if (wrong.Contains(line))
            {
                run.Bind(TextElement.ForegroundProperty, this.GetResourceObservable("Fail"));
                run.FontWeight = FontWeight.Bold;
            }
            Gutter.Inlines.Add(run);
        }
    }

    private double CharWidth
    {
        get
        {
            if (_charWidth <= 0)
                _charWidth = new FormattedText(
                    "0000000000",
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    new Typeface(Box.FontFamily),
                    Size,
                    null
                ).WidthIncludingTrailingWhitespace / 10;
            return _charWidth;
        }
    }

    private (int Line, int Column) Where(int offset)
    {
        string text = Box.Text ?? "";
        offset = Math.Clamp(offset, 0, text.Length);
        int lineStart = text.LastIndexOf('\n', Math.Max(0, offset - 1)) is var at && at >= 0 && at < offset ? at + 1 : 0;
        return (text[..offset].Count(c => c == '\n'), offset - lineStart);
    }

    private int OffsetAt(Point point)
    {
        string text = Box.Text ?? "";
        int line = Math.Max(0, (int)(point.Y / Line));
        int start = 0;
        for (int i = 0; i < line; i++)
        {
            int next = text.IndexOf('\n', start);
            if (next < 0)
                return text.Length;
            start = next + 1;
        }
        int end = text.IndexOf('\n', start) is var lineEnd and >= 0 ? lineEnd : text.Length;
        return Math.Min(end, start + (int)(point.X / CharWidth));
    }

    private JsonToken? _pointedKey;

    /// <summary>The key under the pointer is described once the pointer rests on it.</summary>
    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (Schema is null)
            return;
        JsonToken? key = JsonText.KeyAt(Box.Text ?? "", OffsetAt(e.GetPosition(Box)));
        if (key == _pointedKey)
            return;
        _pointedKey = key;
        Hint.IsOpen = false;
        _hintTimer.Stop();
        if (key is not null)
            _hintTimer.Start();
    }

    private void ShowHint()
    {
        _hintTimer.Stop();
        if (_pointedKey is not { } key || Schema is null || Choices.IsOpen)
            return;
        string? description = JsonText.Describe(Box.Text ?? "", key.Start, Schema);
        if (description is null)
            return;
        string[] parts = description.Split('\n', 2);
        HintTitle.Text = parts[0];
        HintText.Text = parts.Length > 1 ? parts[1] : "";
        (int line, int column) = Where(key.Start);
        Hint.HorizontalOffset = column * CharWidth;
        Hint.VerticalOffset = (line + 1) * Line + 2;
        Hint.IsOpen = true;
    }

    private void HideHint()
    {
        _hintTimer.Stop();
        _pointedKey = null;
        Hint.IsOpen = false;
    }

    private void OnTextInput(object? sender, TextInputEventArgs e)
    {
        if (e.Text is { Length: 1 } typed && (typed[0] == '"' || char.IsLetter(typed[0])) && !Choices.IsOpen)
            Offer(true);
    }

    /// <summary>Shows the choices at the caret, or updates them; closes them when there are none.</summary>
    private void Offer(bool open)
    {
        if (Schema is null)
            return;
        IReadOnlyList<JsonCompletion> choices = JsonText.Complete(Box.Text ?? "", Box.CaretIndex, Schema, Local);
        if (choices.Count == 0)
        {
            Choices.IsOpen = false;
            return;
        }
        if (!open && !Choices.IsOpen)
            return;
        ChoiceList.ItemsSource = choices;
        ChoiceList.SelectedIndex = 0;
        JsonCaret at = JsonText.At(Box.Text ?? "", Box.CaretIndex);
        (int line, int column) = Where(at.Start);
        Choices.HorizontalOffset = column * CharWidth;
        Choices.VerticalOffset = (line + 1) * Line;
        Choices.IsOpen = true;
    }

    private void Accept()
    {
        if (ChoiceList.SelectedItem is not JsonCompletion choice)
            return;
        string text = Box.Text ?? "";
        JsonCaret at = JsonText.At(text, Box.CaretIndex);
        Choices.IsOpen = false;
        Replace(at.Start, at.Length, choice.Insert, choice.Caret);
    }

    private void Replace(int start, int length, string insert, int caret)
    {
        string text = Box.Text ?? "";
        start = Math.Clamp(start, 0, text.Length);
        length = Math.Clamp(length, 0, text.Length - start);
        Box.Text = text[..start] + insert + text[(start + length)..];
        Box.ClearSelection();
        Box.CaretIndex = start + caret;
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        bool command = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        if (command && e.Key == Key.Space)
        {
            Offer(true);
            e.Handled = true;
            return;
        }
        if (Choices.IsOpen)
        {
            switch (e.Key)
            {
                case Key.Down:
                    ChoiceList.SelectedIndex = Math.Min(ChoiceList.ItemCount - 1, ChoiceList.SelectedIndex + 1);
                    ChoiceList.ScrollIntoView(ChoiceList.SelectedIndex);
                    e.Handled = true;
                    return;
                case Key.Up:
                    ChoiceList.SelectedIndex = Math.Max(0, ChoiceList.SelectedIndex - 1);
                    ChoiceList.ScrollIntoView(ChoiceList.SelectedIndex);
                    e.Handled = true;
                    return;
                case Key.Enter or Key.Tab:
                    Accept();
                    e.Handled = true;
                    return;
                case Key.Escape:
                    Choices.IsOpen = false;
                    e.Handled = true;
                    return;
                case Key.Left or Key.Right or Key.Home or Key.End:
                    Choices.IsOpen = false;
                    return;
            }
        }
        if (e.Key == Key.Tab && e.KeyModifiers == KeyModifiers.None)
        {
            Replace(Box.SelectionStart, Box.SelectionEnd - Box.SelectionStart, new string(' ', Indent), Indent);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None)
        {
            NewLine();
            e.Handled = true;
        }
    }

    /// <summary>A new line indented as the one before it, one step more after an opening bracket.</summary>
    private void NewLine()
    {
        string text = Box.Text ?? "";
        int start = Math.Min(Box.SelectionStart, Box.SelectionEnd);
        int end = Math.Max(Box.SelectionStart, Box.SelectionEnd);
        int lineStart = start == 0 ? 0 : text.LastIndexOf('\n', start - 1) + 1;
        string indent = new([.. text[lineStart..start].TakeWhile(c => c == ' ')]);
        char before = text[..start].TrimEnd() is { Length: > 0 } head ? head[^1] : ' ';
        char after = text[end..].TrimStart(' ') is { Length: > 0 } tail ? tail[0] : ' ';
        if (before is '{' or '[')
        {
            string inner = indent + new string(' ', Indent);
            string insert = after is '}' or ']' ? $"\n{inner}\n{indent}" : $"\n{inner}";
            Replace(start, end - start, insert, 1 + inner.Length);
        }
        else
        {
            Replace(start, end - start, "\n" + indent, 1 + indent.Length);
        }
    }
}
