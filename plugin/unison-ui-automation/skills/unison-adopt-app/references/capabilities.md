# Capability interfaces

From `Unison.Abstractions` (namespace `Unison`, netstandard2.0, no dependencies). The endpoint
looks for them on a control before its own adapters, so a control that implements them is driven as it means to be.
Every member is called on the control's UI thread. Actions must behave as the user's input would: raise the control's
own events. An action may open a modal dialog; the endpoint does not wait for it to close.

| Interface | For | Members |
|---|---|---|
| `IInvokable` | Something clicked: a button, a link, a tile | `void Invoke()` |
| `IToggle` | On or off | `bool? IsChecked`, `void SetChecked(bool)` |
| `IValue` | A value written as text: text, date, number | `string Value`, `bool IsReadOnly`, `void SetValue(string)` (invariant culture) |
| `IRange` | A number in a range: slider, gauge, progress | `double Minimum`, `Maximum`, `Value`, `bool IsReadOnly`, `void SetValue(double)` |
| `IItems` | Items of which some are selected: list, combo box, cards, chips, tabs | `IReadOnlyList<AutomationItem> Items`, selecting an item |
| `IActivatableItems` | Items that are opened (double click, Enter) | adds activating an item |
| `IItemActions` | Items with their own actions (buttons on a card) | adds an item's actions |
| `ICheckableItems` | Items with check boxes | adds checking an item |
| `IItemMenus` | Items with a context menu | adds opening an item's menu |
| `IGrid` | Rows and columns | `Columns`, `RowCount`, cells, `SelectedRows`, editing a cell |
| `ITree` | A tree of nodes | `Nodes`, `SelectedPath`, selecting, expanding |
| `IExpand` | Expands and collapses | `bool IsExpanded`, expanding, collapsing |
| `IDockable` | A docked panel | `Title`, `Key`, `State`, docking. Panel calls look among one window's panels (and the windows it owns), so a second window may have a panel of the same title |
| `IDialog` | A dialog drawn by the app itself | `Title`, `Text`, `Buttons`, answering |
| `IDescribe` | Anything: extra text for describe and the report | describing itself |
| `IPartBounds` | Items, nodes or cells of a custom-drawn control | `ItemBounds(key)`, `CellBounds(row, column)`: where a part is, so actions are shown on it |

`AutomationItem` has `Key`, `Text`, `IsSelected`, `IsChecked`, `Actions`; `AutomationNode` has `Text`, `IsExpanded`,
`IsSelected`, `Children`. Read the interface's XML documentation in the package for exact member signatures before
implementing it.

## Choosing

- Implement the fewest interfaces that cover what tests do with the control. A custom list that tests select from
  needs `IItems`; add `IActivatableItems` only if tests open items.
- A composite control made of standard ones (a panel with a text box and a button) needs nothing: name its parts.
- A control drawn by hand (a map, a chart, a timeline) needs interfaces for what a person does with it, and
  `IPartBounds` when tests click its parts.

## An adapter

```csharp
sealed class TheirGridAdapter(TheirGrid grid) : IGrid
{
    public IReadOnlyList<string> Columns => grid.Columns.Select(column => column.Caption).ToList();
    public int RowCount => grid.RowCount;
    // ... the rest of IGrid through the grid's own API, raising the events a user's edit raises
}

endpoint?.Adapters.Add<TheirGrid>(grid => new TheirGridAdapter(grid));
```

The adapter's function receives each control of that type (or a type derived from it) and returns an object
implementing the interfaces, or null to leave the control as it is.
