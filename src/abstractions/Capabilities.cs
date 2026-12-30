using System.Collections.Generic;
using System.Drawing;
using System.Threading.Tasks;

namespace Unison;

// What a control can do, said by the control itself. The automation endpoint looks for these interfaces on a control
// before using its own adapters, so a control that implements them is driven exactly as it means to be. Every member
// is called on the control's UI thread. Actions run as the user's would: they raise the control's own events, and they
// may open a modal dialog (the endpoint expects that and does not wait for the dialog to close).

/// <summary>A control that does something when clicked, as a button or a link.</summary>
public interface IInvokable
{
    /// <summary>Does what a click does.</summary>
    void Invoke();
}

/// <summary>A control that is on or off, as a check box.</summary>
public interface IToggle
{
    /// <summary>Whether it is on; null when it is neither (an indeterminate check box).</summary>
    bool? IsChecked { get; }

    /// <summary>Turns it on or off, as the user would.</summary>
    void SetChecked(bool value);
}

/// <summary>A control holding a value that can be written as text: a text box, a date, a number.</summary>
public interface IValue
{
    /// <summary>The value as text, numbers and dates in the invariant culture.</summary>
    string Value { get; }

    /// <summary>Whether the user cannot change it.</summary>
    bool IsReadOnly { get; }

    /// <summary>Sets the value from text, numbers and dates in the invariant culture, as if the user had entered it.</summary>
    void SetValue(string value);
}

/// <summary>A control holding a number within a range: a slider, a numeric box, a progress bar.</summary>
public interface IRange
{
    /// <summary>The smallest value.</summary>
    double Minimum { get; }

    /// <summary>The largest value.</summary>
    double Maximum { get; }

    /// <summary>The value now.</summary>
    double Value { get; }

    /// <summary>Whether the user cannot change it (a progress bar).</summary>
    bool IsReadOnly { get; }

    /// <summary>Moves it to this value, brought within the range, as the user would.</summary>
    void SetValue(double value);
}

/// <summary>A control showing items of which one or more can be selected: a list, a combo box, cards, chips, tabs.</summary>
public interface IItems
{
    /// <summary>Its items, in the order shown.</summary>
    IReadOnlyList<AutomationItem> Items { get; }

    /// <summary>Selects the item with this key, as a click on it does.</summary>
    void Select(string key);
}

/// <summary>Items that can be opened, as a double click or Enter does.</summary>
public interface IActivatableItems : IItems
{
    /// <summary>Opens the item with this key; done when the task ends.</summary>
    Task ActivateAsync(string key);
}

/// <summary>Items with buttons of their own (<see cref="AutomationItem.Actions"/>).</summary>
public interface IItemActions : IItems
{
    /// <summary>Clicks this button of the item with this key.</summary>
    void Act(string key, string action);
}

/// <summary>Items with check boxes.</summary>
public interface ICheckableItems : IItems
{
    /// <summary>Checks or unchecks the item with this key.</summary>
    void SetChecked(string key, bool value);
}

/// <summary>
/// Where a control's parts are, so that an action on one is shown on it, not on the whole control: rectangles in the
/// control's own (client) coordinates; null for a part not shown now.
/// </summary>
public interface IPartBounds
{
    /// <summary>An item's, by its key; a tree's node, by its path.</summary>
    Rectangle? ItemBounds(string key);

    /// <summary>A grid's cell; its row with column -1, its column's header with row -1.</summary>
    Rectangle? CellBounds(int row, int column);
}

/// <summary>Items with a context menu of their own.</summary>
public interface IItemMenus : IItems
{
    /// <summary>Opens the item's context menu, as a right click on it does; the endpoint then finds its items.</summary>
    void ShowMenu(string key);
}

/// <summary>A control showing rows and columns of cells.</summary>
public interface IGrid
{
    /// <summary>The columns' headers, in the order shown.</summary>
    IReadOnlyList<string> Columns { get; }

    /// <summary>How many rows it has.</summary>
    int RowCount { get; }

    /// <summary>The text a cell shows, or null when it is empty.</summary>
    string? Cell(int row, int column);

    /// <summary>Writes a cell's value from text, as if the user had edited it.</summary>
    void SetCell(int row, int column, string value);

    /// <summary>The rows selected, by index.</summary>
    IReadOnlyList<int> SelectedRows { get; }

    /// <summary>Selects this row alone, as a click on it does.</summary>
    void SelectRow(int row);

    /// <summary>Sorts by this column, as a click on its header does.</summary>
    void Sort(int column, bool descending);
}

/// <summary>A control showing nodes in a tree. Paths are the nodes' texts from a root, joined by '/' ('\/' in a text).</summary>
public interface ITree
{
    /// <summary>The roots, each with its children.</summary>
    IReadOnlyList<AutomationNode> Nodes { get; }

    /// <summary>The selected node's path, or null when none is.</summary>
    string? SelectedPath { get; }

    /// <summary>Selects the node at this path, as a click on it does.</summary>
    void Select(string path);

    /// <summary>Expands or collapses the node at this path.</summary>
    void SetExpanded(string path, bool expanded);
}

/// <summary>A control that opens and closes, as a drop-down list or an expander.</summary>
public interface IExpand
{
    /// <summary>Whether it is open.</summary>
    bool IsExpanded { get; }

    /// <summary>Opens or closes it.</summary>
    void SetExpanded(bool expanded);
}

/// <summary>A panel or document of a docking layout.</summary>
public interface IDockable
{
    /// <summary>The title on its tab.</summary>
    string Title { get; }

    /// <summary>A stable key for it, when it has one besides its title.</summary>
    string? Key { get; }

    /// <summary>Where it is: Docked, Document, Floating, AutoHidden or Hidden.</summary>
    string State { get; }

    /// <summary>Brings it to the front, as a click on its tab does.</summary>
    void Show();

    /// <summary>Closes it, as its close button does.</summary>
    void Close();

    /// <summary>Takes it out of the layout into a window of its own.</summary>
    void Float();

    /// <summary>Collapses it to its window edge.</summary>
    void AutoHide();

    /// <summary>Docks it at an edge or among the documents: Left, Right, Top, Bottom or Document.</summary>
    void DockTo(string area);
}

/// <summary>A window asking the user something, as a message box: the endpoint lists and answers these.</summary>
public interface IDialog
{
    /// <summary>Its title.</summary>
    string Title { get; }

    /// <summary>What it says.</summary>
    string Text { get; }

    /// <summary>Its buttons' texts.</summary>
    IReadOnlyList<string> Buttons { get; }

    /// <summary>Clicks the button with this text.</summary>
    void Answer(string button);
}

/// <summary>A control that says more about itself than its kind's usual properties.</summary>
public interface IDescribe
{
    /// <summary>Adds what it wants to say, as names and texts.</summary>
    void Describe(IDictionary<string, string> properties);
}

/// <summary>An item of an <see cref="IItems"/> control.</summary>
public sealed class AutomationItem
{
    /// <summary>An item.</summary>
    public AutomationItem(string key, string text, bool isSelected = false, bool? isChecked = null, IReadOnlyList<string>? actions = null)
    {
        Key = key;
        Text = text;
        IsSelected = isSelected;
        IsChecked = isChecked;
        Actions = actions ?? [];
    }

    /// <summary>What identifies it in the control, unique among its items.</summary>
    public string Key { get; }

    /// <summary>Everything it shows as text, joined by spaces.</summary>
    public string Text { get; }

    /// <summary>Whether it is selected.</summary>
    public bool IsSelected { get; }

    /// <summary>Whether it is checked; null when it has no check box.</summary>
    public bool? IsChecked { get; }

    /// <summary>The ids of its own buttons.</summary>
    public IReadOnlyList<string> Actions { get; }
}

/// <summary>A node of an <see cref="ITree"/> control.</summary>
public sealed class AutomationNode
{
    /// <summary>A node.</summary>
    public AutomationNode(string text, bool isExpanded, bool isSelected, IReadOnlyList<AutomationNode>? children = null)
    {
        Text = text;
        IsExpanded = isExpanded;
        IsSelected = isSelected;
        Children = children ?? [];
    }

    /// <summary>Its text.</summary>
    public string Text { get; }

    /// <summary>Whether its children are shown.</summary>
    public bool IsExpanded { get; }

    /// <summary>Whether it is selected.</summary>
    public bool IsSelected { get; }

    /// <summary>Its children.</summary>
    public IReadOnlyList<AutomationNode> Children { get; }
}
