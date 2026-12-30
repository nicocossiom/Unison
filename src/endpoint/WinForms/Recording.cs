using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Unison.Protocol;

namespace Unison.Endpoint.Recording;

/// <summary>What the recorder needs from an endpoint about its controls. Called on the UI thread.</summary>
internal interface IRecordingSite
{
    /// <summary>A capability of an element, when it has it.</summary>
    T? Get<T>(object element)
        where T : class;

    /// <summary>The most stable target that finds the element.</summary>
    string Target(object element);

    /// <summary>Whether what it holds must not be recorded.</summary>
    bool IsPassword(object element);

    /// <summary>
    /// Whether checking it unchecks the others of its group, as a radio button: its losing the check is not a step of
    /// its own, but what checking another did.
    /// </summary>
    bool IsExclusive(object element);

    /// <summary>Whether a grid-like element is a list, whose rows are selected by their text.</summary>
    bool IsList(object element);

    /// <summary>Whether an edit is open in it: what it shows is not its value until the edit ends.</summary>
    bool IsEditing(object element);

    /// <summary>The title of the dialog whose answer a click on this element is; null when it is not one.</summary>
    string? DialogOf(object element);

    /// <summary>The button's text when <see cref="DialogOf"/> says it answers a dialog.</summary>
    string TextOf(object element);

    /// <summary>Tells the watchers about an action, as it happens.</summary>
    void Publish(string code);
}

/// <summary>
/// Turns what a person's input changed into actions: the state of the control the input went to is read before and after
/// it, so nothing is subscribed to in the app and only what the input did is recorded. Typing and slider moves are merged
/// into one value, written once the focus leaves, another action comes or the recording stops. On the UI thread.
/// </summary>
internal sealed class Recorder(IRecordingSite site)
{
    /// <summary>What is recorded for a password.</summary>
    public const string PasswordPlaceholder = "<password>";

    // Larger grids are not read cell by cell on each input.
    private const int MostCells = 5000;

    private readonly List<RecordedAction> _actions = [];
    private readonly Dictionary<object, State> _known = [];
    private readonly HashSet<object> _changed = [];
    private (object? Element, string Target, string? Dialog, string Text) _click;
    private object? _typing;
    private string _typingTarget = "";
    private string _typingValue = "";

    /// <summary>How many comparisons are posted and not yet run: while any is, what was read before them still holds.</summary>
    public int Scheduled { get; set; }

    /// <summary>Reads an element before input reaches it.</summary>
    public void Begin(object? element)
    {
        if (element is null || (_known.ContainsKey(element) && (Scheduled != 0 || site.IsEditing(element))))
            return;
        _known[element] = Read(element);
        _changed.Remove(element);
    }

    /// <summary>
    /// Notes what a click on an element would be, before the app handles it: the click may close the window it is in.
    /// </summary>
    public void BeforeClick(object? element)
    {
        if (element is not null)
            _click = (element, site.Target(element), site.DialogOf(element), site.TextOf(element));
    }

    /// <summary>Records what changed in an element since it was read; a click on it, when nothing did and it can be clicked.</summary>
    public void Compare(object? element, bool clicked)
    {
        if (element is null || !_known.TryGetValue(element, out State? before) || site.IsEditing(element))
            return;
        State after = Read(element);
        _known[element] = after;
        if (Changes(element, before, after))
            _changed.Add(element);
        if (!clicked)
            return;
        // The press and the release of one click are compared in turn: what the press changed is that click.
        if (_changed.Remove(element) || site.Get<IInvokable>(element) is null)
            return;
        (object? noted, string target, string? dialog, string text) = _click;
        if (!ReferenceEquals(noted, element))
            (target, dialog, text) = (site.Target(element), site.DialogOf(element), site.TextOf(element));
        if (dialog is not null)
            Answer(text, dialog);
        else
            Add("click", target, null, $"ClickAsync({Literal(target)})");
    }

    /// <summary>Writes the value being typed once the focus is somewhere else.</summary>
    public void FocusAt(object? focused)
    {
        if (_typing is not null && !ReferenceEquals(_typing, focused))
            Commit();
    }

    /// <summary>Keys pressed on an element (the focused one when null).</summary>
    public void Keys(object? element, string keys)
    {
        if (element is null)
        {
            Add("keys", "", keys, $"KeysAsync({Literal(keys)})");
            return;
        }
        string target = site.Target(element);
        Add("keys", target, keys, $"KeysAsync({Literal(target)}, {Literal(keys)})");
    }

    /// <summary>A menu item clicked, by its path.</summary>
    public void Menu(string path) => Add("menu", path, null, $"MenuAsync({Literal(path)})");

    /// <summary>The context menu of an element opened.</summary>
    public void OpenMenu(object element)
    {
        string target = site.Target(element);
        Add("contextmenu", target, null, $"OpenMenuAsync({Literal(target)})");
    }

    /// <summary>The selected item of an element opened, as a double click does.</summary>
    public void Activate(object element)
    {
        if (site.Get<IActivatableItems>(element) is not { } items)
            return;
        IReadOnlyList<AutomationItem> all = items.Items;
        if (all.FirstOrDefault(item => item.IsSelected) is not { } selected)
            return;
        string target = site.Target(element);
        string reference = Reference(all, selected);
        Add("open", target, reference, $"OpenAsync({Literal(target)}, {Literal(reference)})");
    }

    /// <summary>A dialog answered with one of its buttons.</summary>
    public void Answer(string button, string? dialog) =>
        Add(
            "answer",
            dialog ?? "",
            button,
            dialog is null ? $"AnswerAsync({Literal(button)})" : $"AnswerAsync({Literal(button)}, {Literal(dialog)})"
        );

    /// <summary>A file chosen in a file dialog.</summary>
    public void File(string path, string? dialog) =>
        Add(
            "file",
            dialog ?? "",
            path,
            dialog is null ? $"ChooseFileAsync({Literal(path)})" : $"ChooseFileAsync({Literal(path)}, {Literal(dialog)})"
        );

    /// <summary>Ends the recording: what is being typed is written; everything recorded.</summary>
    public IReadOnlyList<RecordedAction> Stop()
    {
        Commit();
        _known.Clear();
        return [.. _actions];
    }

    private bool Changes(object element, State before, State after)
    {
        string Target() => site.Target(element);

        if (after.Checked != before.Checked && after.Checked is { } on && (on || !site.IsExclusive(element)))
        {
            string target = Target();
            Add(on ? "check" : "uncheck", target, null, $"{(on ? "CheckAsync" : "UncheckAsync")}({Literal(target)})");
            return true;
        }
        if (after.Node != before.Node && after.Node is { } node)
        {
            string target = Target();
            Add("node", target, node, $"SelectNodeAsync({Literal(target)}, {Literal(node)})");
            return true;
        }
        if (CellChanges(element, before, after) || RowChange(element, before, after) || ItemChanges(element, before, after))
            return true;
        if (after.Value is { } value && after.Value != before.Value)
        {
            if (!ReferenceEquals(_typing, element))
            {
                Commit();
                _typing = element;
                _typingTarget = Target();
            }
            _typingValue = site.IsPassword(element) ? PasswordPlaceholder : after.Shown ?? value;
            return true;
        }
        return false;
    }

    private bool CellChanges(object element, State before, State after)
    {
        if (before.Cells is not { } old || after.Cells is not { } now || site.Get<IGrid>(element) is not { } grid)
            return false;
        bool any = false;
        IReadOnlyList<string> columns = grid.Columns;
        for (int row = 0; row < Math.Min(old.Length, now.Length); row++)
        {
            for (int column = 0; column < Math.Min(old[row].Length, now[row].Length); column++)
            {
                if (old[row][column] == now[row][column])
                    continue;
                string target = site.Target(element);
                string reference = ColumnReference(columns, column);
                string value = now[row][column] ?? "";
                string rowText = row.ToString(CultureInfo.InvariantCulture);
                Add("cell", target, value, $"SetCellAsync({Literal(target)}, {rowText}, {Literal(reference)}, {Literal(value)})");
                any = true;
            }
        }
        return any;
    }

    private bool RowChange(object element, State before, State after)
    {
        if (after.Rows is not { Length: > 0 } rows || before.Rows is null || rows.SequenceEqual(before.Rows))
            return false;
        int row = rows.Except(before.Rows).DefaultIfEmpty(rows[0]).First();
        string target = site.Target(element);
        string text = row.ToString(CultureInfo.InvariantCulture);
        Add("row", target, text, $"SelectRowAsync({Literal(target)}, {text})");
        return true;
    }

    private bool ItemChanges(object element, State before, State after)
    {
        if (after.Items is not { } now || before.Items is not { } old || site.Get<IItems>(element) is not { } items)
            return false;
        IReadOnlyList<AutomationItem> all = items.Items;
        bool any = false;
        string[] selected = [.. now.Where(each => each.Selected).Select(each => each.Key)];
        if (selected.Length > 0 && !selected.SequenceEqual(old.Where(each => each.Selected).Select(each => each.Key)))
        {
            string[] earlier = [.. old.Where(each => each.Selected).Select(each => each.Key)];
            string key = selected.Except(earlier).DefaultIfEmpty(selected[0]).First();
            if (all.FirstOrDefault(item => item.Key == key) is { } item)
            {
                string target = site.Target(element);
                string reference = Reference(all, item);
                Add("select", target, reference, $"SelectAsync({Literal(target)}, {Literal(reference)})");
                any = true;
            }
        }
        foreach ((string Key, bool Selected, bool? Checked) each in now)
        {
            (string Key, bool Selected, bool? Checked) was = old.FirstOrDefault(other => other.Key == each.Key);
            if (was.Key is null || was.Checked == each.Checked || each.Checked is not { } on)
                continue;
            if (all.FirstOrDefault(item => item.Key == each.Key) is not { } item)
                continue;
            string target = site.Target(element);
            string reference = Reference(all, item);
            string value = on ? "true" : "false";
            Add("checkitem", target, reference, $"CheckItemAsync({Literal(target)}, {Literal(reference)}, {value})");
            any = true;
        }
        return any;
    }

    /// <summary>An item by its text when that finds it, else by its position.</summary>
    private static string Reference(IReadOnlyList<AutomationItem> all, AutomationItem item)
    {
        bool byText =
            item.Text.Length > 0
            && !item.Text.StartsWith("#", StringComparison.Ordinal)
            && !item.Text.StartsWith("key:", StringComparison.Ordinal)
            && ReferenceEquals(all.First(each => each.Text == item.Text), item);
        if (byText)
            return item.Text;
        for (int i = 0; i < all.Count; i++)
        {
            if (ReferenceEquals(all[i], item))
                return "#" + (i + 1).ToString(CultureInfo.InvariantCulture);
        }
        return item.Text;
    }

    private static string ColumnReference(IReadOnlyList<string> columns, int column) =>
        columns[column].Length > 0 && columns.IndexOf(columns[column]) == column
            ? columns[column]
            : "#" + (column + 1).ToString(CultureInfo.InvariantCulture);

    private void Commit()
    {
        if (_typing is null)
            return;
        _typing = null;
        Append("set", _typingTarget, _typingValue, $"SetAsync({Literal(_typingTarget)}, {Literal(_typingValue)})");
    }

    private void Add(string kind, string target, string? value, string call)
    {
        Commit();
        Append(kind, target, value, call);
    }

    private void Append(string kind, string target, string? value, string call)
    {
        string code = $"await app.Ui.{call};";
        _actions.Add(new RecordedAction(DateTimeOffset.UtcNow, kind, target, value, code));
        site.Publish(code);
    }

    /// <summary>Text as a C# string literal.</summary>
    public static string Literal(string text)
    {
        StringBuilder literal = new("\"");
        foreach (char c in text)
        {
            switch (c)
            {
                case '"':
                    literal.Append("\\\"");
                    break;
                case '\\':
                    literal.Append("\\\\");
                    break;
                case '\n':
                    literal.Append("\\n");
                    break;
                case '\r':
                    literal.Append("\\r");
                    break;
                case '\t':
                    literal.Append("\\t");
                    break;
                default:
                    if (char.IsControl(c))
                        literal.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else
                        literal.Append(c);
                    break;
            }
        }
        return literal.Append('"').ToString();
    }

    private State Read(object element)
    {
        State state = new();
        Safely(() => state.Checked = site.Get<IToggle>(element)?.IsChecked);
        Safely(() => state.Node = site.Get<ITree>(element)?.SelectedPath);
        IGrid? grid = null;
        Safely(() => grid = site.IsList(element) ? null : site.Get<IGrid>(element));
        if (grid is not null)
        {
            Safely(() => state.Rows = [.. grid.SelectedRows]);
            Safely(() => state.Cells = CellsOf(grid));
        }
        else if (site.Get<ITree>(element) is null)
        {
            Safely(() =>
                state.Items = site.Get<IItems>(element)?.Items.Select(item => (item.Key, item.IsSelected, item.IsChecked)).ToList()
            );
        }
        Safely(() =>
        {
            string? value =
                site.Get<IValue>(element) is { IsReadOnly: false } text ? text.Value
                : site.Get<IRange>(element) is { IsReadOnly: false } range ? range.Value.ToString("R", CultureInfo.InvariantCulture)
                : null;
            state.Shown = value;
            // A password is compared, never kept.
            state.Value = value is not null && site.IsPassword(element) ? Fingerprint(value) : value;
            if (site.IsPassword(element))
                state.Shown = null;
        });
        return state;
    }

    private static string Fingerprint(string value)
    {
        unchecked
        {
            int hash = 17 + value.Length;
            foreach (char c in value)
                hash = (hash * 31) + c;
            return hash.ToString(CultureInfo.InvariantCulture);
        }
    }

    private static string?[][]? CellsOf(IGrid grid)
    {
        int rows = grid.RowCount;
        int columns = grid.Columns.Count;
        if (rows * columns > MostCells)
            return null;
        string?[][] cells = new string?[rows][];
        for (int row = 0; row < rows; row++)
        {
            cells[row] = new string?[columns];
            for (int column = 0; column < columns; column++)
                cells[row][column] = grid.Cell(row, column);
        }
        return cells;
    }

    private static void Safely(Action read)
    {
        try
        {
            read();
        }
#pragma warning disable CA1031 // A control that cannot say now shows no change; recording must not disturb the app.
        catch (Exception)
#pragma warning restore CA1031
        { }
    }

    private sealed class State
    {
        public bool? Checked;
        public string? Node;
        public string? Value;
        public string? Shown;
        public int[]? Rows;
        public string?[][]? Cells;
        public List<(string Key, bool Selected, bool? Checked)>? Items;
    }
}

internal static class ListExtensions
{
    public static int IndexOf(this IReadOnlyList<string> list, string value)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i] == value)
                return i;
        }
        return -1;
    }
}
