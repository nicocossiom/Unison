using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Unison.Driver.Controls;
using Unison.Protocol;

namespace Unison.Driver;

/// <summary>
/// The checks of each kind of control, on <see cref="AppUi.Expect{TKind}"/>: a check box's on <c>Expect&lt;CheckBox&gt;</c>,
/// a list's on <c>Expect&lt;ListBox&gt;</c>. Each waits until the control is so, and fails with what it is instead.
/// </summary>
public static class Expectations
{
    // ---- Values -----------------------------------------------------------------------------------------------------

    /// <summary>Its value is exactly this: numbers and dates in the invariant culture.</summary>
    public static Task ToHaveValueAsync<TKind>(
        this Expectation<TKind> expect,
        string value,
        TimeSpan? within = null,
        CancellationToken cancellation = default
    )
        where TKind : Control, IHasValue, new() => expect.Wait($"to be {Q(value)}", WaitState.ValueIs, value, within, cancellation);

    /// <summary>It exists and its value is not exactly this.</summary>
    public static Task ToNotHaveValueAsync<TKind>(
        this Expectation<TKind> expect,
        string value,
        TimeSpan? within = null,
        CancellationToken cancellation = default
    )
        where TKind : Control, IHasValue, new() =>
        expect.Wait($"not to be {Q(value)}", WaitState.ValueIs, value, within, cancellation, negated: true);

    // ---- On or off --------------------------------------------------------------------------------------------------

    /// <summary>It is checked.</summary>
    public static Task ToBeCheckedAsync<TKind>(
        this Expectation<TKind> expect,
        TimeSpan? within = null,
        CancellationToken cancellation = default
    )
        where TKind : Control, IHasToggle, new() => expect.Wait("to be checked", WaitState.Checked, null, within, cancellation);

    /// <summary>It is not checked, nor in between.</summary>
    public static Task ToBeUncheckedAsync<TKind>(
        this Expectation<TKind> expect,
        TimeSpan? within = null,
        CancellationToken cancellation = default
    )
        where TKind : Control, IHasToggle, new() => expect.Wait("to be unchecked", WaitState.Unchecked, null, within, cancellation);

    // ---- Ranges -----------------------------------------------------------------------------------------------------

    /// <summary>Its number is this.</summary>
    public static Task ToHaveValueAsync<TKind>(
        this Expectation<TKind> expect,
        double value,
        TimeSpan? within = null,
        CancellationToken cancellation = default
    )
        where TKind : Control, IHasRange, new() =>
        expect.Poll(
            FormattableString.Invariant($"to be {value}"),
            token => expect.Ui.Raw.DescribeAsync(expect.Target, 1, token),
            control => Number(control.Value) is { } number && Math.Abs(number - value) < 1e-9,
            control => $"it is {control.Value ?? "empty"}",
            within,
            cancellation
        );

    private static double? Number(string? text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) ? number : null;

    // ---- Items ------------------------------------------------------------------------------------------------------

    /// <summary>An item shows this text, in all it shows or part of it.</summary>
    public static Task ToHaveItemAsync<TKind>(
        this Expectation<TKind> expect,
        string text,
        TimeSpan? within = null,
        CancellationToken cancellation = default
    )
        where TKind : Control, IHasItems, new() =>
        expect.Poll(
            $"to have an item {Q(text)}",
            token => expect.Ui.Raw.ItemsAsync(expect.Target, 1, token),
            items => items.Any(item => Shows(item.Text, text)),
            items => $"its items are {ItemList(items)}",
            within,
            cancellation
        );

    /// <summary>No item shows this text, in all it shows or part of it.</summary>
    public static Task ToNotHaveItemAsync<TKind>(
        this Expectation<TKind> expect,
        string text,
        TimeSpan? within = null,
        CancellationToken cancellation = default
    )
        where TKind : Control, IHasItems, new() =>
        expect.Poll(
            $"to have no item {Q(text)}",
            token => expect.Ui.Raw.ItemsAsync(expect.Target, 1, token),
            items => !items.Any(item => Shows(item.Text, text)),
            items => $"its items are {ItemList(items)}",
            within,
            cancellation
        );

    /// <summary>It has this many items.</summary>
    public static Task ToHaveItemCountAsync<TKind>(
        this Expectation<TKind> expect,
        int count,
        TimeSpan? within = null,
        CancellationToken cancellation = default
    )
        where TKind : Control, IHasItems, new() =>
        expect.Poll(
            $"to have {count} items",
            token => expect.Ui.Raw.ItemsAsync(expect.Target, 1, token),
            items => items.Count == count,
            items => $"it has {items.Count}: {ItemList(items)}",
            within,
            cancellation
        );

    /// <summary>The item selected shows this text, in all it shows or part of it.</summary>
    public static Task ToHaveSelectedItemAsync<TKind>(
        this Expectation<TKind> expect,
        string text,
        TimeSpan? within = null,
        CancellationToken cancellation = default
    )
        where TKind : Control, IHasItems, new() =>
        expect.Poll(
            $"to have {Q(text)} selected",
            token => expect.Ui.Raw.ItemsAsync(expect.Target, 1, token),
            items => items.Any(item => item.Selected && Shows(item.Text, text)),
            items =>
                items.FirstOrDefault(item => item.Selected) is { } selected ? $"{Q(selected.Text)} is selected" : "no item is selected",
            within,
            cancellation
        );

    private static string ItemList(IReadOnlyList<ItemInfo> items) =>
        items.Count == 0 ? "none" : string.Join(", ", items.Take(10).Select(item => Q(item.Text))) + (items.Count > 10 ? ", …" : "");

    // ---- Grids ------------------------------------------------------------------------------------------------------

    /// <summary>It has this many rows.</summary>
    public static Task ToHaveRowCountAsync<TKind>(
        this Expectation<TKind> expect,
        int count,
        TimeSpan? within = null,
        CancellationToken cancellation = default
    )
        where TKind : Control, IHasCells, new() =>
        expect.Poll(
            $"to have {count} rows",
            token => expect.Ui.Raw.GridAsync(expect.Target, 1, token),
            grid => grid.Rows.Count == count,
            grid => $"it has {grid.Rows.Count}",
            within,
            cancellation
        );

    /// <summary>A cell says exactly this: the row from 0, the column by its header or <c>#n</c> from 0.</summary>
    public static Task ToHaveCellAsync<TKind>(
        this Expectation<TKind> expect,
        int row,
        string column,
        string text,
        TimeSpan? within = null,
        CancellationToken cancellation = default
    )
        where TKind : Control, IHasCells, new() =>
        expect.Poll(
            $"to have {Q(text)} at row {row}, {column}",
            token => expect.Ui.Raw.GridAsync(expect.Target, 1, token),
            grid => Cell(grid, row, column) is { } cell && cell == text,
            grid =>
                ColumnOf(grid, column) < 0 ? $"it has no column {column}; its columns are {string.Join(", ", grid.Columns)}"
                : row >= grid.Rows.Count ? $"it has {grid.Rows.Count} rows"
                : $"that cell says {Q(Cell(grid, row, column) ?? "")}",
            within,
            cancellation
        );

    /// <summary>A row has a cell showing this text, in all it says or part of it.</summary>
    public static Task ToHaveRowAsync<TKind>(
        this Expectation<TKind> expect,
        string text,
        TimeSpan? within = null,
        CancellationToken cancellation = default
    )
        where TKind : Control, IHasCells, new() =>
        expect.Poll(
            $"to have a row {Q(text)}",
            token => expect.Ui.Raw.GridAsync(expect.Target, 1, token),
            grid => grid.Rows.Any(cells => cells.Any(cell => cell is not null && Shows(cell, text))),
            grid => $"none of its {grid.Rows.Count} rows does",
            within,
            cancellation
        );

    private static int ColumnOf(GridData grid, string column)
    {
        if (column.StartsWith("#", StringComparison.Ordinal))
            return
                int.TryParse(column.Substring(1), NumberStyles.None, CultureInfo.InvariantCulture, out int index)
                && index < grid.Columns.Count
                ? index
                : -1;
        for (int i = 0; i < grid.Columns.Count; i++)
        {
            if (string.Equals(grid.Columns[i], column, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    private static string? Cell(GridData grid, int row, string column)
    {
        int index = ColumnOf(grid, column);
        return index >= 0 && row >= 0 && row < grid.Rows.Count && index < grid.Rows[row].Count ? grid.Rows[row][index] : null;
    }

    // ---- Trees ------------------------------------------------------------------------------------------------------

    /// <summary>It has a node at this path of texts: <c>Root/Units/Alpha</c>.</summary>
    public static Task ToHaveNodeAsync<TKind>(
        this Expectation<TKind> expect,
        string path,
        TimeSpan? within = null,
        CancellationToken cancellation = default
    )
        where TKind : Control, IHasNodes, new() =>
        expect.Poll(
            $"to have the node {Q(path)}",
            token => expect.Ui.Raw.NodesAsync(expect.Target, 1, token),
            nodes => All(nodes).Any(node => node.Path == path),
            nodes => $"its roots are {string.Join(", ", nodes.Select(node => Q(node.Text)))}",
            within,
            cancellation
        );

    /// <summary>The node selected is the one at this path of texts.</summary>
    public static Task ToHaveSelectedNodeAsync<TKind>(
        this Expectation<TKind> expect,
        string path,
        TimeSpan? within = null,
        CancellationToken cancellation = default
    )
        where TKind : Control, IHasNodes, new() =>
        expect.Poll(
            $"to have {Q(path)} selected",
            token => expect.Ui.Raw.NodesAsync(expect.Target, 1, token),
            nodes => All(nodes).Any(node => node.Selected && node.Path == path),
            nodes =>
                All(nodes).FirstOrDefault(node => node.Selected) is { } selected
                    ? $"{Q(selected.Path)} is selected"
                    : "no node is selected",
            within,
            cancellation
        );

    private static IEnumerable<NodeInfo> All(IEnumerable<NodeInfo> nodes) =>
        nodes.SelectMany(node => new[] { node }.Concat(All(node.Children)));

    private static string Q(string text) => "\"" + (text.Length > 80 ? text.Substring(0, 80) + "…" : text) + "\"";

    private static bool Shows(string shown, string text) => shown.IndexOf(text, StringComparison.Ordinal) >= 0;
}
