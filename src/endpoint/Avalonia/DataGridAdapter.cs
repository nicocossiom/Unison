using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.VisualTree;

namespace Unison.Endpoint.Avalonia;

/// <summary>
/// Avalonia's DataGrid, for apps that reference its package: reached by reflection, so that the endpoint does not need
/// the package. Cells are edited through the grid's own editing (begin, the editor's value, commit).
/// </summary>
[UnconditionalSuppressMessage(
    "Trimming",
    "IL2075",
    Justification = "The grid is reached by its members' names; an app compiled ahead of time keeps them by rooting its DataGrid assembly."
)]
internal sealed class DataGridAdapter(Control grid) : IGrid, IPartControls
{
    private const BindingFlags Public = BindingFlags.Instance | BindingFlags.Public;
    private static readonly ConcurrentDictionary<(Type, string), PropertyInfo?> Properties = new();
    private static readonly ConcurrentDictionary<Type, MethodInfo?> GetCellContentMethods = new();

    private static PropertyInfo? PropertyOf(Type type, string name) =>
        Properties.GetOrAdd((type, name), static key => key.Item1.GetProperty(key.Item2, Public));

    private static object? Read(object? owner, string name) => owner is null ? null : PropertyOf(owner.GetType(), name)?.GetValue(owner);

    private static void Write(object owner, string name, object? value) => PropertyOf(owner.GetType(), name)?.SetValue(owner, value);

    private static object? Call(object owner, string name, params object?[] arguments)
    {
        MethodInfo method =
            owner.GetType().GetMethods(Public).FirstOrDefault(each => each.Name == name && each.GetParameters().Length == arguments.Length)
            ?? throw AutomationException.NotSupported($"{owner.GetType().Name} has no {name} here.");
        try
        {
            return method.Invoke(owner, arguments);
        }
        catch (TargetInvocationException exception) when (exception.InnerException is { } inner)
        {
            throw inner;
        }
    }

    /// <summary>What a column shows for a row: its overload by the row's item.</summary>
    private static object? CellContent(object column, object item) =>
        GetCellContentMethods
            .GetOrAdd(column.GetType(), static type => type.GetMethod("GetCellContent", Public, [typeof(object)]))
            ?.Invoke(column, [item]);

    private List<object> ColumnObjects =>
        [
            .. ((IEnumerable)Read(grid, "Columns")!)
                .Cast<object>()
                .Where(column => Read(column, "IsVisible") is not false)
                .OrderBy(column => (int)Read(column, "DisplayIndex")!),
        ];

    /// <summary>The rows in the order shown: through the grid's sorted view when it has one.</summary>
    private List<object> RowItems =>
        (Read(grid, "CollectionView") ?? Read(grid, "ItemsSource")) is IEnumerable rows ? [.. rows.Cast<object>()] : [];

    public IReadOnlyList<string> Columns => [.. ColumnObjects.Select(column => Elements.TextOfValue(Read(column, "Header")))];

    public int RowCount => RowItems.Count;

    public IReadOnlyList<int> SelectedRows
    {
        get
        {
            List<object> rows = RowItems;
            return Read(grid, "SelectedItems") is IEnumerable selected
                ? [.. selected.Cast<object>().Select(item => rows.IndexOf(item)).Where(index => index >= 0).Order()]
                : [];
        }
    }

    /// <summary>The path a column shows of its row, from its binding or its sort path.</summary>
    private static string? PathOf(object column) =>
        Read(Read(column, "Binding"), "Path") as string is { Length: > 0 } path ? path : Read(column, "SortMemberPath") as string;

    private static object? ValueAt(object? row, string path)
    {
        object? value = row;
        foreach (string name in path.Split('.'))
            value = Read(value, name);
        return value;
    }

    public string? Cell(int row, int column)
    {
        (object item, object at) = Both(row, column);
        if (PathOf(at) is { Length: > 0 } path)
            return ValueAt(item, path) switch
            {
                null => null,
                IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
                { } value => value.ToString(),
            };
        return CellContent(at, item) is Control content ? Elements.Text(content) : null;
    }

    private (object Item, object Column) Both(int row, int column)
    {
        List<object> rows = RowItems;
        List<object> columns = ColumnObjects;
        if (row < 0 || row >= rows.Count)
            throw AutomationException.BadArgument($"{Elements.PathOf(grid)} has no row {row} (it has {rows.Count}).");
        if (column < 0 || column >= columns.Count)
            throw AutomationException.BadArgument($"{Elements.PathOf(grid)} has no column {column} (it has {columns.Count}).");
        return (rows[row], columns[column]);
    }

    public void SetCell(int row, int column, string value)
    {
        (object item, object at) = Both(row, column);
        if (Read(at, "IsReadOnly") is true || Read(grid, "IsReadOnly") is true)
            throw AutomationException.NotSupported($"The column {column} of {Elements.PathOf(grid)} is read-only.");
        Write(grid, "SelectedItem", item);
        Write(grid, "CurrentColumn", at);
        Call(grid, "ScrollIntoView", item, at);
        grid.UpdateLayout();
        if (Call(grid, "BeginEdit") is true)
        {
            grid.UpdateLayout();
            Control? editor = CellContent(at, item) as Control;
            switch (editor)
            {
                case TextBox box:
                    box.Text = value;
                    Call(grid, "CommitEdit");
                    return;
                case CheckBox check when bool.TryParse(value, out bool on):
                    check.IsChecked = on;
                    Call(grid, "CommitEdit");
                    return;
                default:
                    Call(grid, "CancelEdit");
                    break;
            }
        }
        // A column without an editor of a known kind: its value written as the editor would.
        if (PathOf(at) is not { Length: > 0 } path)
            throw AutomationException.NotSupported($"The column {column} of {Elements.PathOf(grid)} has no editor and no path.");
        WriteValue(item, path, value);
    }

    private static void WriteValue(object row, string path, string value)
    {
        string[] names = path.Split('.');
        object? owner = row;
        foreach (string name in names.Take(names.Length - 1))
            owner = Read(owner, name);
        PropertyInfo property =
            owner?.GetType().GetProperty(names[^1], Public)
            ?? throw AutomationException.BadArgument($"The row has no property \"{path}\".");
        Type type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
        try
        {
            object converted = type.IsEnum ? Enum.Parse(type, value, true) : Convert.ChangeType(value, type, CultureInfo.InvariantCulture);
            property.SetValue(owner, converted);
        }
        catch (Exception exception) when (exception is FormatException or InvalidCastException or OverflowException or ArgumentException)
        {
            throw AutomationException.BadArgument($"\"{value}\" is not a {type.Name}.");
        }
    }

    public void SelectRow(int row)
    {
        List<object> rows = RowItems;
        if (row < 0 || row >= rows.Count)
            throw AutomationException.BadArgument($"{Elements.PathOf(grid)} has no row {row} (it has {rows.Count}).");
        Write(grid, "SelectedItem", rows[row]);
        Call(grid, "ScrollIntoView", rows[row], null);
    }

    public void Sort(int column, bool descending)
    {
        (_, object at) = (0, ColumnObjects[column]);
        MethodInfo sort =
            at.GetType().GetMethods(Public).FirstOrDefault(method => method.Name == "Sort" && method.GetParameters().Length == 1)
            ?? throw AutomationException.NotSupported("This grid's columns do not sort.");
        sort.Invoke(at, [descending ? ListSortDirection.Descending : ListSortDirection.Ascending]);
    }

    public Control? ItemControl(string key) => null;

    public Control? CellControl(int row, int column)
    {
        if (row < 0)
        {
            string header = Columns[column];
            return grid.GetVisualDescendants()
                .OfType<Control>()
                .FirstOrDefault(each => Elements.IsOfType(each, "DataGridColumnHeader") && Elements.Text(each) == header);
        }
        List<object> rows = RowItems;
        if (row >= rows.Count)
            return null;
        object item = rows[row];
        object? at = column >= 0 ? ColumnObjects[column] : ColumnObjects.FirstOrDefault();
        Call(grid, "ScrollIntoView", item, at);
        grid.UpdateLayout();
        if (at is null || CellContent(at, item) is not Control content)
            return null;
        string wanted = column >= 0 ? "DataGridCell" : "DataGridRow";
        return content.GetVisualAncestors().OfType<Control>().FirstOrDefault(each => Elements.IsOfType(each, wanted)) ?? content;
    }
}
