using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Unison.Endpoint.WinForms;

/// <summary>
/// The built-in adapters: what every standard Windows Forms control can do, done as the user's input would do it, with
/// the events the user's input raises (a combo box's SelectionChangeCommitted, a slider's Scroll, a list view's
/// ItemActivate…). Called on the UI thread only.
/// </summary>
internal static class BuiltIn
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public static object? Adapt(object element) =>
        element switch
        {
            // Tool strip items first: a host's control is adapted as itself.
            ToolStripControlHost host => host.Control is { } hosted ? Adapt(hosted) : null,
            ToolStripSplitButton split => new SplitButtonAdapter(split),
            ToolStripDropDownItem drop => new DropDownItemAdapter(drop),
            ToolStripButton button => new ToolButtonAdapter(button),
            ToolStripItem item => new ToolItemAdapter(item),

            Button button => new ButtonAdapter(button),
            CheckBox check => new CheckBoxAdapter(check),
            RadioButton radio => new RadioAdapter(radio),
            LinkLabel link => new LinkAdapter(link),
            MaskedTextBox or TextBoxBase => new TextAdapter((Control)element),
            NumericUpDown number => new NumberAdapter(number),
            DomainUpDown domain => new DomainAdapter(domain),
            DateTimePicker picker => new DatePickerAdapter(picker),
            MonthCalendar calendar => new CalendarAdapter(calendar),
            TrackBar bar => new TrackBarAdapter(bar),
            ScrollBar bar => new ScrollBarAdapter(bar),
            ProgressBar bar => new ProgressAdapter(bar),
            ComboBox combo => new ComboAdapter(combo),
            CheckedListBox list => new CheckedListAdapter(list),
            ListBox list => new ListAdapter(list),
            ListView view => new ListViewAdapter(view),
            TreeView tree => new TreeAdapter(tree),
            DataGridView grid => new GridAdapter(grid),
            TabControl tabs => new TabsAdapter(tabs),
            SplitContainer split => new SplitAdapter(split),
            PictureBox picture => new PictureAdapter(picture),
            PropertyGrid properties => new PropertyGridAdapter(properties),
            _ => null,
        };

    // ---- Helpers ----------------------------------------------------------------------------------------------------

    /// <summary>Calls a method of the element's type, protected ones included (OnClick, OnScroll…), as the control would.</summary>
    internal static void Raise(object target, string method, params object[] arguments)
    {
        MethodInfo found =
            target
                .GetType()
                .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .FirstOrDefault(each => each.Name == method && each.GetParameters().Length == arguments.Length)
            ?? throw new MissingMethodException(target.GetType().Name, method);
        try
        {
            found.Invoke(target, arguments);
        }
        catch (TargetInvocationException exception) when (exception.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
        }
    }

    private static int Index(string key, int count)
    {
        if (!int.TryParse(key, NumberStyles.Integer, Invariant, out int index) || index < 0 || index >= count)
            throw AutomationException.BadArgument($"No item \"{key}\".");
        return index;
    }

    private static int FindIndex(int count, Func<int, bool> matches)
    {
        for (int i = 0; i < count; i++)
        {
            if (matches(i))
                return i;
        }
        return -1;
    }

    /// <summary>A control's context menu shown at a point of it, as a right click there shows it.</summary>
    private static void ShowMenuAt(Control control, Point at)
    {
        ContextMenuStrip menu = control.ContextMenuStrip ?? throw AutomationException.NotSupported($"{control.Name} has no context menu.");
        menu.Show(control, at);
    }

    /// <summary>A part's rectangle if any of it shows in the control; null otherwise.</summary>
    private static Rectangle? Shown(Control control, Rectangle part)
    {
        Rectangle visible = Rectangle.Intersect(part, control.ClientRectangle);
        return visible.Width > 0 && visible.Height > 0 ? visible : null;
    }

    private static Point Middle(Rectangle bounds) => new(bounds.Left + (bounds.Width / 2), bounds.Top + (bounds.Height / 2));

    private static double Clamp(double value, double minimum, double maximum) => Math.Max(minimum, Math.Min(maximum, value));

    private static double ParseNumber(string value) =>
        double.TryParse(value, NumberStyles.Float, Invariant, out double number)
            ? number
            : throw AutomationException.BadArgument($"\"{value}\" is not a number (invariant culture).");

    private static DateTime ParseDate(string value) =>
        DateTime.TryParse(value, Invariant, DateTimeStyles.AllowWhiteSpaces, out DateTime date)
            ? date
            : throw AutomationException.BadArgument($"\"{value}\" is not a date (yyyy-MM-dd or yyyy-MM-ddTHH:mm:ss).");

    private static bool ParseBool(string value) =>
        value.Trim().ToLowerInvariant() switch
        {
            "true" or "1" or "yes" or "on" or "checked" => true,
            "false" or "0" or "no" or "off" or "unchecked" or "" => false,
            _ => throw AutomationException.BadArgument($"\"{value}\" is not true or false."),
        };

    /// <summary>A value from text, converted to a type as the type's converter does it.</summary>
    private static object? Convert(string value, Type? type)
    {
        if (type is null || type == typeof(string) || type == typeof(object))
            return value;
        Type plain = Nullable.GetUnderlyingType(type) ?? type;
        if (value.Length == 0 && plain != type)
            return null;
        if (plain == typeof(bool))
            return ParseBool(value);
        TypeConverter converter = TypeDescriptor.GetConverter(plain);
        return converter.CanConvertFrom(typeof(string))
            ? converter.ConvertFromString(null, Invariant, value)
            : throw AutomationException.BadArgument($"Cannot write a {plain.Name} from text.");
    }

    private static string Text(object? value) =>
        value switch
        {
            null => "",
            IFormattable formattable => formattable.ToString(null, Invariant),
            _ => value.ToString() ?? "",
        };

    // ---- Buttons and links ------------------------------------------------------------------------------------------

    private sealed class ButtonAdapter(Button button) : IInvokable
    {
        // OnClick, not PerformClick: the click and the form's DialogResult as the user's, even when the button cannot
        // take the focus.
        public void Invoke() => Raise(button, "OnClick", EventArgs.Empty);
    }

    private sealed class CheckBoxAdapter(CheckBox check) : IInvokable, IToggle
    {
        public void Invoke() => Raise(check, "OnClick", EventArgs.Empty);

        public bool? IsChecked =>
            check.CheckState switch
            {
                CheckState.Checked => true,
                CheckState.Unchecked => false,
                _ => null,
            };

        public void SetChecked(bool value)
        {
            if (check.Checked == value && check.CheckState != CheckState.Indeterminate)
                return;
            if (check.AutoCheck && !check.ThreeState)
                Raise(check, "OnClick", EventArgs.Empty);
            else
                check.CheckState = value ? CheckState.Checked : CheckState.Unchecked;
        }
    }

    private sealed class RadioAdapter(RadioButton radio) : IInvokable, IToggle
    {
        public void Invoke() => Raise(radio, "OnClick", EventArgs.Empty);

        public bool? IsChecked => radio.Checked;

        public void SetChecked(bool value)
        {
            if (value && !radio.Checked && radio.AutoCheck)
                Raise(radio, "OnClick", EventArgs.Empty);
            else
                radio.Checked = value;
        }
    }

    private sealed class LinkAdapter(LinkLabel link) : IInvokable
    {
        public void Invoke()
        {
            LinkLabel.Link first =
                link.Links.Cast<LinkLabel.Link>().FirstOrDefault(each => each.Enabled)
                ?? throw AutomationException.NotSupported($"{link.Name} has no enabled link.");
            Raise(link, "OnLinkClicked", new LinkLabelLinkClickedEventArgs(first, MouseButtons.Left));
        }
    }

    // ---- Text, numbers, dates ---------------------------------------------------------------------------------------

    private sealed class TextAdapter(Control box) : IValue
    {
        public string Value => box.Text;

        public bool IsReadOnly => box is TextBoxBase { ReadOnly: true } || box is MaskedTextBox { ReadOnly: true };

        public void SetValue(string value)
        {
            if (IsReadOnly)
                throw AutomationException.NotSupported($"{box.Name} is read-only.");
            box.Text = value;
            if (box is TextBoxBase text)
                text.Modified = true;
        }
    }

    private sealed class NumberAdapter(NumericUpDown number) : IRange, IValue
    {
        public double Minimum => (double)number.Minimum;

        public double Maximum => (double)number.Maximum;

        double IRange.Value => (double)number.Value;

        public string Value => number.Value.ToString(Invariant);

        public bool IsReadOnly => number.ReadOnly && !number.InterceptArrowKeys;

        public void SetValue(double value) => number.Value = (decimal)Clamp(value, Minimum, Maximum);

        public void SetValue(string value) => SetValue(ParseNumber(value));
    }

    private sealed class DomainAdapter(DomainUpDown domain) : IItems, IValue
    {
        public IReadOnlyList<AutomationItem> Items =>
            [
                .. domain
                    .Items.Cast<object>()
                    .Select((item, i) => new AutomationItem(i.ToString(Invariant), Text(item), i == domain.SelectedIndex)),
            ];

        public void Select(string key) => domain.SelectedIndex = Index(key, domain.Items.Count);

        public string Value => domain.Text;

        public bool IsReadOnly => domain.ReadOnly;

        public void SetValue(string value) => domain.Text = value;
    }

    private sealed class DatePickerAdapter(DateTimePicker picker) : IValue, IToggle
    {
        public string Value => picker.Value.ToString("yyyy-MM-ddTHH:mm:ss", Invariant);

        public bool IsReadOnly => false;

        public void SetValue(string value) => picker.Value = ParseDate(value);

        public bool? IsChecked => picker.ShowCheckBox ? picker.Checked : null;

        public void SetChecked(bool value) => picker.Checked = value;
    }

    private sealed class CalendarAdapter(MonthCalendar calendar) : IValue
    {
        public string Value => calendar.SelectionStart.ToString("yyyy-MM-dd", Invariant);

        public bool IsReadOnly => false;

        public void SetValue(string value)
        {
            DateTime date = ParseDate(value).Date;
            calendar.SetDate(date);
            // What a click on a day raises besides DateChanged.
            Raise(calendar, "OnDateSelected", new DateRangeEventArgs(date, date));
        }
    }

    private sealed class TrackBarAdapter(TrackBar bar) : IRange
    {
        public double Minimum => bar.Minimum;

        public double Maximum => bar.Maximum;

        public double Value => bar.Value;

        public bool IsReadOnly => false;

        public void SetValue(double value)
        {
            bar.Value = (int)Math.Round(Clamp(value, Minimum, Maximum));
            Raise(bar, "OnScroll", EventArgs.Empty);
        }
    }

    private sealed class ScrollBarAdapter(ScrollBar bar) : IRange
    {
        public double Minimum => bar.Minimum;

        // The value a user can reach: the thumb's size taken off.
        public double Maximum => bar.Maximum - bar.LargeChange + 1;

        public double Value => bar.Value;

        public bool IsReadOnly => false;

        public void SetValue(double value)
        {
            int at = (int)Math.Round(Clamp(value, Minimum, Math.Max(Minimum, Maximum)));
            Raise(bar, "OnScroll", new ScrollEventArgs(ScrollEventType.ThumbTrack, bar.Value, at));
            bar.Value = at;
            Raise(bar, "OnScroll", new ScrollEventArgs(ScrollEventType.EndScroll, at));
        }
    }

    private sealed class ProgressAdapter(ProgressBar bar) : IRange
    {
        public double Minimum => bar.Minimum;

        public double Maximum => bar.Maximum;

        public double Value => bar.Value;

        public bool IsReadOnly => true;

        public void SetValue(double value) => throw AutomationException.NotSupported($"{bar.Name} is a progress bar.");
    }

    private sealed class SplitAdapter(SplitContainer split) : IRange
    {
        public double Minimum => split.Panel1MinSize;

        public double Maximum =>
            (split.Orientation == Orientation.Vertical ? split.Width : split.Height) - split.Panel2MinSize - split.SplitterWidth;

        public double Value => split.SplitterDistance;

        public bool IsReadOnly => split.IsSplitterFixed;

        public void SetValue(double value) => split.SplitterDistance = (int)Math.Round(Clamp(value, Minimum, Maximum));
    }

    private sealed class PictureAdapter(PictureBox picture) : IDescribe
    {
        public void Describe(IDictionary<string, string> properties) =>
            properties["picture"] = picture.Image is null ? "none" : $"{picture.Image.Width}x{picture.Image.Height}";
    }

    // ---- Lists ------------------------------------------------------------------------------------------------------

    private sealed class ComboAdapter(ComboBox combo) : IItems, IValue, IExpand, IDescribe
    {
        public IReadOnlyList<AutomationItem> Items =>
            [
                .. Enumerable
                    .Range(0, combo.Items.Count)
                    .Select(i => new AutomationItem(i.ToString(Invariant), combo.GetItemText(combo.Items[i]), i == combo.SelectedIndex)),
            ];

        public void Select(string key)
        {
            combo.SelectedIndex = Index(key, combo.Items.Count);
            // Raised only for the user's choices.
            Raise(combo, "OnSelectionChangeCommitted", EventArgs.Empty);
        }

        public string Value => combo.Text;

        public bool IsReadOnly => false;

        public void SetValue(string value)
        {
            int match = FindIndex(combo.Items.Count, i => combo.GetItemText(combo.Items[i]) == value);
            if (combo.DropDownStyle == ComboBoxStyle.DropDownList)
            {
                if (match < 0)
                    throw AutomationException.BadArgument(
                        $"{combo.Name} has no item \"{value}\"; it has: {string.Join(" | ", Items.Select(item => item.Text))}."
                    );
                Select(match.ToString(Invariant));
            }
            else if (match >= 0)
            {
                Select(match.ToString(Invariant));
            }
            else
            {
                combo.Text = value;
            }
        }

        public bool IsExpanded => combo.DroppedDown;

        public void SetExpanded(bool expanded) => combo.DroppedDown = expanded;

        public void Describe(IDictionary<string, string> properties) => properties["items"] = combo.Items.Count.ToString(Invariant);
    }

    private class ListAdapter(ListBox list) : IActivatableItems, IItemMenus, IPartBounds
    {
        public virtual IReadOnlyList<AutomationItem> Items =>
            [
                .. Enumerable
                    .Range(0, list.Items.Count)
                    .Select(i => new AutomationItem(i.ToString(Invariant), list.GetItemText(list.Items[i]), list.GetSelected(i))),
            ];

        public void Select(string key)
        {
            int index = Index(key, list.Items.Count);
            if (list.SelectionMode is SelectionMode.MultiSimple or SelectionMode.MultiExtended)
                list.ClearSelected();
            list.SelectedIndex = index;
            Raise(list, "OnClick", EventArgs.Empty);
        }

        public Task ActivateAsync(string key)
        {
            Select(key);
            Raise(list, "OnDoubleClick", EventArgs.Empty);
            return Task.CompletedTask;
        }

        public void ShowMenu(string key)
        {
            int index = Index(key, list.Items.Count);
            list.SelectedIndex = index;
            ShowMenuAt(list, Middle(list.GetItemRectangle(index)));
        }

        public Rectangle? ItemBounds(string key) => Shown(list, list.GetItemRectangle(Index(key, list.Items.Count)));

        public Rectangle? CellBounds(int row, int column) => null;
    }

    private sealed class CheckedListAdapter(CheckedListBox list) : ListAdapter(list), ICheckableItems
    {
        public override IReadOnlyList<AutomationItem> Items =>
            [
                .. Enumerable
                    .Range(0, list.Items.Count)
                    .Select(i => new AutomationItem(
                        i.ToString(Invariant),
                        list.GetItemText(list.Items[i]),
                        list.GetSelected(i),
                        list.GetItemChecked(i)
                    )),
            ];

        public void SetChecked(string key, bool value) => list.SetItemChecked(Index(key, list.Items.Count), value);
    }

    private sealed class ListViewAdapter(ListView view) : IActivatableItems, ICheckableItems, IItemMenus, IGrid, IDescribe, IPartBounds
    {
        private int Count => view.VirtualMode ? view.VirtualListSize : view.Items.Count;

        private static string ItemText(ListViewItem item) =>
            string.Join(" ", item.SubItems.Cast<ListViewItem.ListViewSubItem>().Select(sub => sub.Text).Where(text => text.Length > 0));

        private string KeyOf(int index) =>
            view.VirtualMode || view.Items[index].Name.Length == 0 ? index.ToString(Invariant) : view.Items[index].Name;

        private int IndexOfKey(string key)
        {
            if (!view.VirtualMode && view.Items.ContainsKey(key))
                return view.Items.IndexOfKey(key);
            return Index(key, Count);
        }

        public IReadOnlyList<AutomationItem> Items =>
            [
                .. Enumerable
                    .Range(0, Count)
                    .Select(i =>
                    {
                        ListViewItem item = view.Items[i];
                        return new AutomationItem(KeyOf(i), ItemText(item), item.Selected, view.CheckBoxes ? item.Checked : null);
                    }),
            ];

        public void Select(string key) => SelectRow(IndexOfKey(key));

        public Rectangle? ItemBounds(string key) => Shown(view, view.Items[IndexOfKey(key)].Bounds);

        public Rectangle? CellBounds(int row, int column) =>
            row < 0 || row >= Count ? null
            : column < 0 || view.View != View.Details || column >= view.Items[row].SubItems.Count ? Shown(view, view.Items[row].Bounds)
            : Shown(view, view.Items[row].SubItems[column].Bounds);

        public Task ActivateAsync(string key)
        {
            Select(key);
            Raise(view, "OnItemActivate", EventArgs.Empty);
            return Task.CompletedTask;
        }

        public void SetChecked(string key, bool value) => view.Items[IndexOfKey(key)].Checked = value;

        public void ShowMenu(string key)
        {
            int index = IndexOfKey(key);
            SelectRow(index);
            ShowMenuAt(view, Middle(view.Items[index].Bounds));
        }

        public IReadOnlyList<string> Columns =>
            [.. view.Columns.Cast<ColumnHeader>().OrderBy(column => column.DisplayIndex).Select(column => column.Text)];

        public int RowCount => Count;

        private int SubItemOf(int column) =>
            view.Columns.Count == 0 ? 0 : view.Columns.Cast<ColumnHeader>().OrderBy(each => each.DisplayIndex).ElementAt(column).Index;

        public string? Cell(int row, int column)
        {
            ListViewItem item = view.Items[row];
            int sub = SubItemOf(column);
            return sub < item.SubItems.Count && item.SubItems[sub].Text.Length > 0 ? item.SubItems[sub].Text : null;
        }

        public void SetCell(int row, int column, string value)
        {
            ListViewItem item = view.Items[row];
            int sub = SubItemOf(column);
            while (item.SubItems.Count <= sub)
                item.SubItems.Add("");
            item.SubItems[sub].Text = value;
        }

        public IReadOnlyList<int> SelectedRows => [.. view.SelectedIndices.Cast<int>()];

        public void SelectRow(int row)
        {
            if (row < 0 || row >= Count)
                throw AutomationException.BadArgument($"{view.Name} has no row {row}.");
            view.SelectedIndices.Clear();
            ListViewItem item = view.Items[row];
            item.Selected = true;
            item.Focused = true;
            item.EnsureVisible();
        }

        public void Sort(int column, bool descending) => Raise(view, "OnColumnClick", new ColumnClickEventArgs(SubItemOf(column)));

        public void Describe(IDictionary<string, string> properties)
        {
            properties["view"] = view.View.ToString();
            if (view.View == View.Details)
                properties["columns"] =
                    $"{string.Join("+", view.Columns.Cast<ColumnHeader>().Select(column => column.Width))} in {view.ClientSize.Width}";
        }
    }

    private sealed class TreeAdapter(TreeView tree) : ITree, IItemMenus, IPartBounds
    {
        public IReadOnlyList<AutomationNode> Nodes => [.. tree.Nodes.Cast<TreeNode>().Select(Node)];

        private AutomationNode Node(TreeNode node) =>
            new(node.Text, node.IsExpanded, node == tree.SelectedNode, [.. node.Nodes.Cast<TreeNode>().Select(Node)]);

        public string? SelectedPath => tree.SelectedNode is { } node ? PathOf(node) : null;

        private static string PathOf(TreeNode node)
        {
            List<string> parts = [];
            for (TreeNode? at = node; at is not null; at = at.Parent)
                parts.Add(at.Text.Replace("\\", "\\\\").Replace("/", "\\/"));
            parts.Reverse();
            return string.Join("/", parts);
        }

        private TreeNode Find(string path)
        {
            TreeNodeCollection level = tree.Nodes;
            TreeNode? found = null;
            foreach (string part in Paths.Split(path))
            {
                found =
                    level.Cast<TreeNode>().FirstOrDefault(node => node.Text == part)
                    ?? level.Cast<TreeNode>().FirstOrDefault(node => node.Text.IndexOf(part, StringComparison.Ordinal) >= 0)
                    ?? throw AutomationException.BadArgument(
                        $"{tree.Name} has no node \"{part}\" in \"{path}\"; there: {string.Join(" | ", level.Cast<TreeNode>().Select(node => node.Text))}."
                    );
                level = found.Nodes;
            }
            return found ?? throw AutomationException.BadArgument("The path is empty.");
        }

        public void Select(string path)
        {
            TreeNode node = Find(path);
            node.EnsureVisible();
            tree.SelectedNode = node;
        }

        // The tree's items are its nodes by path, for opening their menus.
        public IReadOnlyList<AutomationItem> Items =>
            [.. All(tree.Nodes).Select(node => new AutomationItem(PathOf(node), node.Text, node == tree.SelectedNode))];

        private static IEnumerable<TreeNode> All(TreeNodeCollection nodes) =>
            nodes.Cast<TreeNode>().SelectMany(node => new[] { node }.Concat(All(node.Nodes)));

        void IItems.Select(string key) => Select(key);

        public void ShowMenu(string key)
        {
            Select(key);
            TreeNode node = Find(key);
            if (node.ContextMenuStrip is { } own)
                own.Show(tree, Middle(node.Bounds));
            else
                ShowMenuAt(tree, Middle(node.Bounds));
        }

        public Rectangle? ItemBounds(string key) => Shown(tree, Find(key).Bounds);

        public Rectangle? CellBounds(int row, int column) => null;

        public void SetExpanded(string path, bool expanded)
        {
            TreeNode node = Find(path);
            if (expanded)
                node.Expand();
            else
                node.Collapse();
        }
    }

    private sealed class GridAdapter(DataGridView grid) : IGrid, IActivatableItems, IItemMenus, IDescribe, IPartBounds
    {
        private List<DataGridViewColumn> Shown =>
            [.. grid.Columns.Cast<DataGridViewColumn>().Where(column => column.Visible).OrderBy(column => column.DisplayIndex)];

        public IReadOnlyList<string> Columns => [.. Shown.Select(column => column.HeaderText)];

        public int RowCount =>
            grid.Rows.Count - (grid.AllowUserToAddRows && grid.Rows.Count > 0 && grid.Rows[grid.Rows.Count - 1].IsNewRow ? 1 : 0);

        private DataGridViewColumn Column(int column) =>
            column >= 0 && column < Shown.Count
                ? Shown[column]
                : throw AutomationException.BadArgument($"{grid.Name} has no column {column}.");

        private void CheckRow(int row)
        {
            if (row < 0 || row >= RowCount)
                throw AutomationException.BadArgument($"{grid.Name} has no row {row} (it has {RowCount}).");
        }

        public string? Cell(int row, int column)
        {
            object? value = grid.Rows[row].Cells[Column(column).Index].FormattedValue;
            string text = Text(value);
            return text.Length == 0 ? null : text;
        }

        public void SetCell(int row, int column, string value)
        {
            CheckRow(row);
            DataGridViewCell cell = grid.Rows[row].Cells[Column(column).Index];
            if (cell.ReadOnly)
                throw AutomationException.NotSupported($"{grid.Name}: the cell at row {row}, column {column} is read-only.");
            grid.CurrentCell = cell;
            if (cell is DataGridViewCheckBoxCell)
            {
                cell.Value = ParseBool(value);
                grid.NotifyCurrentCellDirty(true);
            }
            else if (grid.BeginEdit(true) && grid.EditingControl is { } editor)
            {
                // Typed into the editor, as the user would: the grid parses and validates it when the edit ends.
                if (editor is ComboBox combo)
                {
                    int match = FindIndex(combo.Items.Count, i => combo.GetItemText(combo.Items[i]) == value);
                    if (match < 0)
                        throw AutomationException.BadArgument($"{grid.Name}: the cell's list has no \"{value}\".");
                    combo.SelectedIndex = match;
                }
                else
                {
                    editor.Text = value;
                }
                grid.NotifyCurrentCellDirty(true);
            }
            else
            {
                cell.Value = Convert(value, cell.ValueType);
            }
            if (!grid.EndEdit())
                throw AutomationException.BadArgument($"{grid.Name} did not take \"{value}\" at row {row}, column {column}.");
        }

        public IReadOnlyList<int> SelectedRows =>
            [
                .. grid
                    .SelectedRows.Cast<DataGridViewRow>()
                    .Select(row => row.Index)
                    .Union(grid.SelectedCells.Cast<DataGridViewCell>().Select(cell => cell.RowIndex))
                    .Distinct()
                    .OrderBy(index => index),
            ];

        public Rectangle? ItemBounds(string key) =>
            int.TryParse(key, NumberStyles.Integer, Invariant, out int row) ? CellBounds(row, -1) : null;

        public Rectangle? CellBounds(int row, int column) =>
            row >= RowCount ? null
            : column < 0 ? (row < 0 ? null : Shown(grid, grid.GetRowDisplayRectangle(row, false)))
            : column < Shown.Count ? Shown(grid, grid.GetCellDisplayRectangle(Shown[column].Index, row, false))
            : null;

        public void SelectRow(int row)
        {
            CheckRow(row);
            DataGridViewColumn? first = Shown.FirstOrDefault();
            if (first is not null)
                grid.CurrentCell = grid.Rows[row].Cells[first.Index];
            grid.ClearSelection();
            grid.Rows[row].Selected = true;
        }

        public void Sort(int column, bool descending)
        {
            DataGridViewColumn sorted = Column(column);
            if (sorted.SortMode == DataGridViewColumnSortMode.Automatic && grid.DataSource is null or IBindingList)
            {
                grid.Sort(sorted, descending ? ListSortDirection.Descending : ListSortDirection.Ascending);
            }
            else
            {
                // The app sorts itself on a click on the header.
                Raise(
                    grid,
                    "OnColumnHeaderMouseClick",
                    new DataGridViewCellMouseEventArgs(sorted.Index, -1, 0, 0, new MouseEventArgs(MouseButtons.Left, 1, 0, 0, 0))
                );
            }
        }

        public IReadOnlyList<AutomationItem> Items =>
            [
                .. Enumerable
                    .Range(0, RowCount)
                    .Select(row => new AutomationItem(
                        row.ToString(Invariant),
                        string.Join(
                            " ",
                            Enumerable.Range(0, Shown.Count).Select(column => Cell(row, column)).Where(text => text is not null)
                        ),
                        grid.Rows[row].Selected || grid.CurrentCell?.RowIndex == row
                    )),
            ];

        public void Select(string key) => SelectRow(Index(key, RowCount));

        public Task ActivateAsync(string key)
        {
            int row = Index(key, RowCount);
            SelectRow(row);
            int column = Shown.FirstOrDefault()?.Index ?? 0;
            Raise(grid, "OnCellDoubleClick", new DataGridViewCellEventArgs(column, row));
            return Task.CompletedTask;
        }

        public void ShowMenu(string key)
        {
            int row = Index(key, RowCount);
            SelectRow(row);
            DataGridViewColumn column = Shown.FirstOrDefault() ?? throw AutomationException.NotSupported($"{grid.Name} has no columns.");
            Point at = Middle(grid.GetCellDisplayRectangle(column.Index, row, false));
            // A row's or cell's own menu first, as the grid itself looks for it.
            if ((grid.Rows[row].Cells[column.Index].ContextMenuStrip ?? grid.Rows[row].ContextMenuStrip) is { } own)
                own.Show(grid, at);
            else
                ShowMenuAt(grid, at);
        }

        public void Describe(IDictionary<string, string> properties)
        {
            properties["rows"] = RowCount.ToString(Invariant);
            properties["columns"] = Shown.Count.ToString(Invariant);
        }
    }

    private sealed class TabsAdapter(TabControl tabs) : IItems, IPartBounds
    {
        public IReadOnlyList<AutomationItem> Items =>
            [
                .. tabs
                    .TabPages.Cast<TabPage>()
                    .Select(
                        (page, i) =>
                            new AutomationItem(page.Name.Length > 0 ? page.Name : i.ToString(Invariant), page.Text, i == tabs.SelectedIndex)
                    ),
            ];

        public void Select(string key)
        {
            TabPage? page = tabs.TabPages.Cast<TabPage>().FirstOrDefault(each => each.Name == key);
            tabs.SelectedIndex = page is not null ? tabs.TabPages.IndexOf(page) : Index(key, tabs.TabPages.Count);
        }

        public Rectangle? ItemBounds(string key)
        {
            TabPage? page = tabs.TabPages.Cast<TabPage>().FirstOrDefault(each => each.Name == key);
            return Shown(tabs, tabs.GetTabRect(page is not null ? tabs.TabPages.IndexOf(page) : Index(key, tabs.TabPages.Count)));
        }

        public Rectangle? CellBounds(int row, int column) => null;
    }

    // ---- Tool strip items -------------------------------------------------------------------------------------------

    private class ToolItemAdapter(ToolStripItem item) : IInvokable
    {
        public virtual void Invoke() => item.PerformClick();
    }

    private sealed class ToolButtonAdapter(ToolStripButton button) : ToolItemAdapter(button), IToggle
    {
        public bool? IsChecked => button.CheckOnClick || button.Checked ? button.Checked : null;

        public void SetChecked(bool value)
        {
            if (button.Checked == value)
                return;
            if (button.CheckOnClick)
                button.PerformClick();
            else
                button.Checked = value;
        }
    }

    private class DropDownItemAdapter(ToolStripDropDownItem drop) : IInvokable, IExpand, IToggle
    {
        public virtual void Invoke()
        {
            // A menu item with a submenu, or a drop-down button, opens; any other menu item does what it does.
            if (drop.HasDropDownItems || drop is not ToolStripMenuItem)
                drop.ShowDropDown();
            else
                drop.PerformClick();
        }

        public bool IsExpanded => drop.DropDown.Visible;

        public void SetExpanded(bool expanded)
        {
            if (expanded)
                drop.ShowDropDown();
            else
                drop.HideDropDown();
        }

        public bool? IsChecked =>
            drop is ToolStripMenuItem { CheckOnClick: true } or ToolStripMenuItem { Checked: true }
                ? ((ToolStripMenuItem)drop).Checked
                : null;

        public void SetChecked(bool value)
        {
            if (drop is not ToolStripMenuItem menu)
                throw AutomationException.NotSupported($"{drop.Name} cannot be checked.");
            if (menu.Checked == value)
                return;
            if (menu.CheckOnClick)
                menu.PerformClick();
            else
                menu.Checked = value;
        }
    }

    private sealed class SplitButtonAdapter(ToolStripSplitButton split) : DropDownItemAdapter(split)
    {
        public override void Invoke() => split.PerformButtonClick();
    }
}

/// <summary>Paths of texts joined by '/', with '\' escaping '/' and '\'.</summary>
internal static class Paths
{
    public static List<string> Split(string path)
    {
        List<string> parts = [];
        System.Text.StringBuilder part = new();
        for (int i = 0; i < path.Length; i++)
        {
            if (path[i] == '\\' && i + 1 < path.Length)
                part.Append(path[++i]);
            else if (path[i] == '/')
            {
                parts.Add(part.ToString());
                part.Clear();
            }
            else
                part.Append(path[i]);
        }
        parts.Add(part.ToString());
        return parts;
    }

    public static string Join(string parent, string text)
    {
        string escaped = text.Replace("\\", "\\\\").Replace("/", "\\/");
        return parent.Length > 0 ? parent + "/" + escaped : escaped;
    }
}
