using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;
using Unison;

namespace Unison.Endpoint.WinForms;

/// <summary>
/// A property grid as a grid of its properties: columns Property (a nested one as <c>Parent.Child</c>), Value and
/// Category, a row per property shown. A value is written through the property's own converter, from text in the
/// invariant culture, and the grid raises PropertyValueChanged as when the user edits it.
/// </summary>
internal sealed class PropertyGridAdapter(PropertyGrid grid) : IGrid, IItems
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    private List<(GridItem Item, string Path)> Rows()
    {
        List<(GridItem, string)> rows = [];
        GridItem? root = grid.SelectedGridItem;
        while (root?.Parent is { } parent)
            root = parent;
        void Walk(GridItem item, string parent)
        {
            foreach (GridItem child in item.GridItems)
            {
                if (child.GridItemType == GridItemType.Property)
                {
                    string path = parent.Length > 0 ? parent + "." + child.Label : child.Label ?? "";
                    rows.Add((child, path));
                    if (child.Expandable && child.Expanded)
                        Walk(child, path);
                }
                else
                {
                    Walk(child, parent);
                }
            }
        }
        if (root is not null)
            Walk(root, "");
        return rows;
    }

    public IReadOnlyList<string> Columns => ["Property", "Value", "Category"];

    public int RowCount => Rows().Count;

    public string? Cell(int row, int column)
    {
        (GridItem item, string path) = Rows()[row];
        return column switch
        {
            0 => path,
            1 => Text(item),
            _ => item.PropertyDescriptor?.Category,
        };
    }

    private static string Text(GridItem item) =>
        item.Value is null ? ""
        : item.PropertyDescriptor?.Converter is { } converter && converter.CanConvertTo(typeof(string))
            ? converter.ConvertToString(null, Invariant, item.Value) ?? ""
        : item.Value.ToString() ?? "";

    public void SetCell(int row, int column, string value)
    {
        if (column != 1)
            throw AutomationException.BadArgument("Only a property's Value can be written.");
        (GridItem item, string path) = Rows()[row];
        PropertyDescriptor descriptor = item.PropertyDescriptor ?? throw AutomationException.NotSupported($"\"{path}\" is not a property.");
        if (descriptor.IsReadOnly)
            throw AutomationException.NotReady($"\"{path}\" is read-only.");
        object? owner = Owner(item);
        object? old = item.Value;
        object? converted = descriptor.Converter.CanConvertFrom(typeof(string))
            ? descriptor.Converter.ConvertFromString(null, Invariant, value)
            : throw AutomationException.BadArgument($"\"{path}\" cannot be written from text.");
        item.Select();
        descriptor.SetValue(owner, converted);
        grid.Refresh();
        BuiltIn.Raise(grid, "OnPropertyValueChanged", new PropertyValueChangedEventArgs(item, old));
    }

    /// <summary>The object a property belongs to: the parent property's value, or the grid's object.</summary>
    private object? Owner(GridItem item) =>
        item.Parent is { GridItemType: GridItemType.Property } parent ? parent.Value : grid.SelectedObject;

    public IReadOnlyList<int> SelectedRows =>
        Rows()
            .Select((row, index) => (row, index))
            .Where(each => each.row.Item == grid.SelectedGridItem)
            .Select(each => each.index)
            .ToList();

    public void SelectRow(int row) => Rows()[row].Item.Select();

    public void Sort(int column, bool descending) =>
        grid.PropertySort = column == 2 ? PropertySort.CategorizedAlphabetical : PropertySort.Alphabetical;

    // As items: the properties, by their path, to select one.
    public IReadOnlyList<AutomationItem> Items =>
        [.. Rows().Select(row => new AutomationItem(row.Path, $"{row.Path} {Text(row.Item)}", row.Item == grid.SelectedGridItem))];

    public void Select(string key) =>
        (Rows().FirstOrDefault(row => row.Path == key).Item ?? throw AutomationException.BadArgument($"No property \"{key}\".")).Select();
}
