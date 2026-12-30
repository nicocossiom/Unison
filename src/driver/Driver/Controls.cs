namespace Unison.Driver.Controls;

// What a control is to a test, for AppUi.Expect<T>: each kind offers the checks that suit it, and a check on a control
// that is not of its kind fails at once, saying what the control is. A kind is what a control can do, not its class: a
// check box, a radio button, a toggle switch and a custom control whose adapter says it toggles are all CheckBox.

/// <summary>Any control: the checks every control has (exists, visible, enabled, its text). An adapter's package may add kinds of its own.</summary>
public class Control
{
    /// <summary>The capability a control of this kind has, as <see cref="Protocol.ControlInfo.Capabilities"/> lists it; none when null.</summary>
    protected internal virtual string? Capability => null;
}

/// <summary>A control with a value that can be written as text.</summary>
public interface IHasValue;

/// <summary>A control that is on or off.</summary>
public interface IHasToggle;

/// <summary>A control showing items.</summary>
public interface IHasItems;

/// <summary>A control showing rows and columns of cells.</summary>
public interface IHasCells;

/// <summary>A control showing a tree of nodes.</summary>
public interface IHasNodes;

/// <summary>A control holding a number within a range.</summary>
public interface IHasRange;

/// <summary>Anything clicked to do something: a button, a link, a tool bar item.</summary>
public sealed class Button : Control
{
    protected internal override string Capability => "invoke";
}

/// <summary>Anything on or off: a check box, a radio button, a toggle button or switch.</summary>
public sealed class CheckBox : Control, IHasToggle
{
    protected internal override string Capability => "toggle";
}

/// <summary>Anything holding text a user writes: a text box, a masked or rich text box, an auto-complete box.</summary>
public sealed class TextBox : Control, IHasValue
{
    protected internal override string Capability => "value";
}

/// <summary>Anything holding a number a user writes: a numeric box or up-down.</summary>
public sealed class NumberBox : Control, IHasValue
{
    protected internal override string Capability => "value";
}

/// <summary>Anything holding a date or a time: a date picker, a time picker, a calendar.</summary>
public sealed class DatePicker : Control, IHasValue
{
    protected internal override string Capability => "value";
}

/// <summary>A drop-down list: its items and the value it shows.</summary>
public sealed class ComboBox : Control, IHasItems, IHasValue
{
    protected internal override string Capability => "items";
}

/// <summary>Anything showing items: a list, a list view, tabs, cards, chips.</summary>
public sealed class ListBox : Control, IHasItems
{
    protected internal override string Capability => "items";
}

/// <summary>Anything showing rows and columns: a data grid, a list view in details.</summary>
public sealed class DataGrid : Control, IHasCells
{
    protected internal override string Capability => "grid";
}

/// <summary>Anything showing a tree: a tree view.</summary>
public sealed class TreeView : Control, IHasNodes
{
    protected internal override string Capability => "tree";
}

/// <summary>Anything holding a number within a range: a slider, a track bar, a progress bar.</summary>
public sealed class Slider : Control, IHasRange
{
    protected internal override string Capability => "range";
}
