using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using AvaloniaCalendar = Avalonia.Controls.Calendar;

namespace Unison.Endpoint.Avalonia;

/// <summary>Paths of a tree's nodes: texts joined by '/', with '\/' and '\\' inside a text.</summary>
internal static class Paths
{
    public static List<string> Split(string path)
    {
        List<string> parts = [];
        StringBuilder part = new();
        for (int i = 0; i < path.Length; i++)
        {
            if (path[i] == '\\' && i + 1 < path.Length)
            {
                part.Append(path[++i]);
            }
            else if (path[i] == '/')
            {
                parts.Add(part.ToString());
                part.Clear();
            }
            else
            {
                part.Append(path[i]);
            }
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

/// <summary>What Avalonia's standard controls can do, for controls that say nothing themselves.</summary>
internal static class BuiltIn
{
    /// <summary>The input built-in actions use where only a real gesture does it (a double click on an item).</summary>
    public static RawInput Raw { get; } = new();

    public static IEnumerable<object> Adapt(Control control)
    {
        switch (control)
        {
            case MenuItem item:
                yield return new MenuItemAdapter(item);
                break;
            case ToggleButton toggle:
                yield return new ToggleAdapter(toggle);
                break;
            case Button button:
                yield return new ClickAdapter(button);
                break;
            case SplitButton split:
                yield return new SplitButtonAdapter(split);
                break;
            case TextBox box:
                yield return new TextAdapter(box);
                break;
            case NumericUpDown number:
                yield return new NumberAdapter(number);
                break;
            case RangeBase range:
                yield return new RangeAdapter(range);
                break;
            case ComboBox combo:
                yield return new SelectingAdapter(combo);
                yield return new ExpandAdapter(() => combo.IsDropDownOpen, value => combo.IsDropDownOpen = value);
                break;
            case AutoCompleteBox complete:
                yield return new AutoCompleteAdapter(complete);
                yield return new ExpandAdapter(() => complete.IsDropDownOpen, value => complete.IsDropDownOpen = value);
                break;
            case TabControl tabs:
                yield return new SelectingAdapter(tabs);
                break;
            case TreeView tree:
                yield return new TreeAdapter(tree);
                break;
            case ListBox list:
                yield return ListBoxAdapter.For(list);
                break;
            case Expander expander:
                yield return new ExpandAdapter(() => expander.IsExpanded, value => expander.IsExpanded = value);
                break;
            case CalendarDatePicker picker:
                yield return new DateAdapter(
                    () => picker.SelectedDate,
                    value => picker.SelectedDate = value,
                    () => picker.IsEnabled == false
                );
                yield return new ExpandAdapter(() => picker.IsDropDownOpen, value => picker.IsDropDownOpen = value);
                break;
            case DatePicker picker:
                yield return new DateAdapter(
                    () => picker.SelectedDate?.DateTime,
                    value => picker.SelectedDate = value is { } date ? new DateTimeOffset(date) : null,
                    () => false
                );
                break;
            case AvaloniaCalendar calendar:
                yield return new DateAdapter(
                    () => calendar.SelectedDate,
                    value =>
                    {
                        calendar.SelectedDate = value;
                        if (value is { } date)
                            calendar.DisplayDate = date;
                    },
                    () => false
                );
                break;
            case TimePicker picker:
                yield return new TimeAdapter(picker);
                break;
            case SplitView split:
                yield return new ExpandAdapter(() => split.IsPaneOpen, value => split.IsPaneOpen = value);
                break;
            case ScrollViewer scroll:
                yield return new ScrollAdapter(scroll);
                break;
            default:
                if (Elements.IsOfType(control, "DataGrid"))
                    yield return new DataGridAdapter(control);
                else if (control is ItemsControl and not MenuBase)
                    yield return new ItemsAdapter((ItemsControl)control);
                break;
        }
    }

    /// <summary>What a click on the control does, through its automation peer.</summary>
    public static void Click(Control control)
    {
        if (ControlAutomationPeer.CreatePeerForElement(control).GetProvider<IInvokeProvider>() is { } invoke)
            invoke.Invoke();
        else
            throw AutomationException.NotSupported($"{Elements.PathOf(control)} cannot be clicked.");
    }

    /// <summary>
    /// What a click on a menu item does, as Avalonia's menu handling does it: its check mark changes, then its click
    /// event runs, and with it its command.
    /// </summary>
    public static void ClickMenuItem(MenuItem item)
    {
        if (item.ToggleType == MenuItemToggleType.CheckBox)
            item.SetCurrentValue(MenuItem.IsCheckedProperty, !item.IsChecked);
        else if (item.ToggleType == MenuItemToggleType.Radio)
            item.SetCurrentValue(MenuItem.IsCheckedProperty, true);
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
    }

    /// <summary>Closes the menu an item is in, from the top, as a click on an item does.</summary>
    public static void CloseMenus(MenuItem item)
    {
        Control? top = item;
        for (Control? at = item; at is not null; at = at.Parent as Control)
        {
            if (at is MenuBase)
            {
                top = at;
                break;
            }
        }
        switch (top)
        {
            case ContextMenu { IsOpen: true } context:
                context.Close();
                break;
            case MenuBase menu:
                menu.Close();
                break;
        }
    }

    public static string Invariant(double value) => value.ToString(CultureInfo.InvariantCulture);

    public static double Number(string value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number)
            ? number
            : throw AutomationException.BadArgument($"\"{value}\" is not a number (invariant culture).");

    public static DateTime Date(string value) =>
        DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime date)
            ? date
            : throw AutomationException.BadArgument($"\"{value}\" is not a date (invariant culture).");

    private sealed class ClickAdapter(Button button) : IInvokable
    {
        public void Invoke() => Click(button);
    }

    private sealed class SplitButtonAdapter(SplitButton button) : IInvokable
    {
        public void Invoke()
        {
            button.RaiseEvent(new RoutedEventArgs(SplitButton.ClickEvent));
            if (button.Command is { } command && command.CanExecute(button.CommandParameter))
                command.Execute(button.CommandParameter);
        }
    }

    private sealed class MenuItemAdapter(MenuItem item) : IInvokable, IToggle
    {
        public bool? IsChecked => item.ToggleType == MenuItemToggleType.None ? null : item.IsChecked;

        /// <summary>A click on the item: an item with no items of its own closes its menu, as a click on it does.</summary>
        public void Invoke()
        {
            ClickMenuItem(item);
            if (item.ItemCount == 0)
                CloseMenus(item);
        }

        public void SetChecked(bool value)
        {
            if (item.ToggleType == MenuItemToggleType.None)
                throw AutomationException.NotSupported($"{Elements.PathOf(item)} cannot be checked.");
            if (item.IsChecked != value)
                Invoke();
        }
    }

    private sealed class ToggleAdapter(ToggleButton toggle) : IInvokable, IToggle
    {
        public bool? IsChecked => toggle.IsChecked;

        /// <summary>
        /// A click on it, as its automation peer does one: invoked, or else toggled, which clicks a radio button or a
        /// toggle switch too (checked, its click event and its command).
        /// </summary>
        public void Invoke()
        {
            AutomationPeer peer = ControlAutomationPeer.CreatePeerForElement(toggle);
            if (peer.GetProvider<IInvokeProvider>() is { } invoke)
                invoke.Invoke();
            else if (peer.GetProvider<IToggleProvider>() is { } provider)
                provider.Toggle();
            else
                throw AutomationException.NotSupported($"{Elements.PathOf(toggle)} cannot be clicked.");
        }

        public void SetChecked(bool value)
        {
            IToggleProvider? provider = ControlAutomationPeer.CreatePeerForElement(toggle).GetProvider<IToggleProvider>();
            // Three states at most: on, off, neither.
            for (int i = 0; i < 3 && toggle.IsChecked != value && provider is not null; i++)
                provider.Toggle();
            if (toggle.IsChecked != value)
                toggle.SetCurrentValue(ToggleButton.IsCheckedProperty, value);
        }
    }

    private sealed class TextAdapter(TextBox box) : IValue
    {
        public string Value => box.Text ?? "";

        public bool IsReadOnly => box.IsReadOnly;

        public void SetValue(string value) => box.SetCurrentValue(TextBox.TextProperty, value);
    }

    private sealed class NumberAdapter(NumericUpDown number) : IValue, IRange
    {
        public string Value => number.Value?.ToString(CultureInfo.InvariantCulture) ?? "";

        public bool IsReadOnly => number.IsReadOnly;

        public double Minimum => (double)number.Minimum;

        public double Maximum => (double)number.Maximum;

        double IRange.Value => (double)(number.Value ?? 0);

        public void SetValue(string value)
        {
            if (!decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal parsed))
                throw AutomationException.BadArgument($"\"{value}\" is not a number (invariant culture).");
            number.SetCurrentValue(NumericUpDown.ValueProperty, Math.Clamp(parsed, number.Minimum, number.Maximum));
        }

        public void SetValue(double value) => SetValue(value.ToString(CultureInfo.InvariantCulture));
    }

    private sealed class RangeAdapter(RangeBase range) : IRange
    {
        public double Minimum => range.Minimum;

        public double Maximum => range.Maximum;

        public double Value => range.Value;

        public bool IsReadOnly => range is ProgressBar;

        public void SetValue(double value) =>
            range.SetCurrentValue(RangeBase.ValueProperty, Math.Clamp(value, range.Minimum, range.Maximum));
    }

    private sealed class ExpandAdapter(Func<bool> get, Action<bool> set) : IExpand
    {
        public bool IsExpanded => get();

        public void SetExpanded(bool expanded) => set(expanded);
    }

    private sealed class DateAdapter(Func<DateTime?> get, Action<DateTime?> set, Func<bool> readOnly) : IValue
    {
        public string Value => get()?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "";

        public bool IsReadOnly => readOnly();

        public void SetValue(string value) => set(value.Length == 0 ? null : Date(value).Date);
    }

    private sealed class TimeAdapter(TimePicker picker) : IValue
    {
        public string Value => picker.SelectedTime?.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture) ?? "";

        public bool IsReadOnly => false;

        public void SetValue(string value)
        {
            if (value.Length == 0)
                picker.SelectedTime = null;
            else if (TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out TimeSpan time))
                picker.SelectedTime = time;
            else
                picker.SelectedTime = Date(value).TimeOfDay;
        }
    }

    private sealed class ScrollAdapter(ScrollViewer scroll) : IValue, IRange
    {
        public string Value => $"{Invariant(scroll.Offset.X)},{Invariant(scroll.Offset.Y)}";

        public bool IsReadOnly => false;

        public double Minimum => 0;

        public double Maximum => Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height);

        double IRange.Value => scroll.Offset.Y;

        /// <summary>Takes <c>x,y</c>, or the vertical offset alone.</summary>
        public void SetValue(string value)
        {
            string[] parts = value.Split(',');
            scroll.Offset =
                parts.Length == 2 ? new Vector(Number(parts[0]), Number(parts[1])) : new Vector(scroll.Offset.X, Number(parts[0]));
        }

        public void SetValue(double value) => scroll.Offset = new Vector(scroll.Offset.X, Math.Clamp(value, 0, Maximum));
    }

    private sealed class AutoCompleteAdapter(AutoCompleteBox box) : IValue, IItems
    {
        public string Value => box.Text ?? "";

        public bool IsReadOnly => false;

        public void SetValue(string value) => box.SetCurrentValue(AutoCompleteBox.TextProperty, value);

        private List<object?> Source => box.ItemsSource?.Cast<object?>().ToList() ?? [];

        public IReadOnlyList<AutomationItem> Items =>
            [
                .. Source.Select(
                    (item, index) =>
                        new AutomationItem(
                            index.ToString(CultureInfo.InvariantCulture),
                            Elements.TextOfValue(item),
                            ReferenceEquals(item, box.SelectedItem)
                        )
                ),
            ];

        public void Select(string key) => box.SelectedItem = Source[int.Parse(key, CultureInfo.InvariantCulture)];
    }

    /// <summary>The items of any items control, read; selecting needs a control that selects.</summary>
    private class ItemsAdapter(ItemsControl items) : IItems, IPartControls
    {
        protected ItemsControl Control => items;

        public virtual IReadOnlyList<AutomationItem> Items =>
            [
                .. Enumerable
                    .Range(0, items.ItemCount)
                    .Select(i => new AutomationItem(i.ToString(CultureInfo.InvariantCulture), TextAt(i), IsSelected(i), IsCheckedAt(i))),
            ];

        protected virtual bool IsSelected(int index) => false;

        protected virtual bool? IsCheckedAt(int index) => null;

        protected string TextAt(int index) =>
            items.ContainerFromIndex(index) is { } container && Elements.ItemText(container) is { Length: > 0 } shown
                ? shown
                : Elements.TextOfValue(items.ItemsView[index]);

        public virtual void Select(string key) =>
            throw AutomationException.NotSupported($"{Elements.PathOf(items)} ({Elements.TypeName(items)}) does not select items.");

        public Control? ItemControl(string key)
        {
            int index = int.Parse(key, CultureInfo.InvariantCulture);
            if (index < 0 || index >= items.ItemCount)
                return null;
            if (items.ContainerFromIndex(index) is null && items is SelectingItemsControl)
            {
                items.ScrollIntoView(index);
                items.UpdateLayout();
            }
            return items.ContainerFromIndex(index);
        }

        public Control? CellControl(int row, int column) => null;
    }

    private class SelectingAdapter(SelectingItemsControl selecting) : ItemsAdapter(selecting)
    {
        protected override bool IsSelected(int index) =>
            selecting is ListBox { SelectedItems: { } many } ? many.Contains(selecting.ItemsView[index]) : selecting.SelectedIndex == index;

        public override void Select(string key)
        {
            int index = int.Parse(key, CultureInfo.InvariantCulture);
            selecting.SelectedIndex = index;
            if (selecting is not ComboBox { IsDropDownOpen: false })
                selecting.ScrollIntoView(index);
        }
    }

    private class ListBoxAdapter(ListBox list) : SelectingAdapter(list), IActivatableItems, IItemMenus
    {
        public static ListBoxAdapter For(ListBox list) =>
            list.GetRealizedContainers().Any(container => CheckOf(container) is not null)
                ? new CheckableListAdapter(list)
                : new ListBoxAdapter(list);

        protected static ToggleButton? CheckOf(Control container) =>
            container.GetVisualDescendants().OfType<ToggleButton>().FirstOrDefault();

        protected Control Shown(string key) =>
            ItemControl(key) ?? throw AutomationException.NotReady($"The item {key} of {Elements.PathOf(list)} is not shown.");

        public async Task ActivateAsync(string key)
        {
            Select(key);
            // A long jump in a virtualised list can take more than one layout to bring the item inside the list.
            for (int tries = 0; tries < 5; tries++)
            {
                list.UpdateLayout();
                if (
                    ItemControl(key) is { } item
                    && item.TranslatePoint(new Point(item.Bounds.Width / 2, item.Bounds.Height / 2), list) is { } middle
                    && new Rect(list.Bounds.Size).Contains(middle)
                )
                    break;
                list.ScrollIntoView(list.SelectedIndex);
            }
            if (Elements.SpotOf(Shown(key)) is not { } spot)
                throw AutomationException.NotReady($"The item {key} of {Elements.PathOf(list)} is not shown.");
            await RawInput.RenderedAsync(spot.Top).ConfigureAwait(true);
            Raw.Mouse(spot.Top, spot.Rect.Center, Protocol.MouseButton.Left, Protocol.MouseAction.DoubleClick);
            Raw.Leave(spot.Top);
        }

        public void ShowMenu(string key)
        {
            Select(key);
            list.UpdateLayout();
            Control item = Shown(key);
            if (item.ContextMenu is { } own)
                own.Open(item);
            else if (item.ContextFlyout is { } flyout)
                flyout.ShowAt(item);
            else if (list.ContextMenu is { } menu)
            {
                menu.PlacementTarget = item;
                menu.Open(list);
            }
            else if (list.ContextFlyout is { } listFlyout)
                listFlyout.ShowAt(item);
            else
                throw AutomationException.NotSupported($"{Elements.PathOf(list)} has no context menu.");
        }
    }

    private sealed class CheckableListAdapter(ListBox list) : ListBoxAdapter(list), ICheckableItems
    {
        protected override bool? IsCheckedAt(int index) =>
            Control.ContainerFromIndex(index) is { } container ? CheckOf(container)?.IsChecked : null;

        public void SetChecked(string key, bool value)
        {
            ToggleButton check =
                CheckOf(Shown(key))
                ?? throw AutomationException.NotSupported($"The item {key} of {Elements.PathOf(Control)} has no check box.");
            new ToggleAdapter(check).SetChecked(value);
        }
    }

    private sealed class TreeAdapter(TreeView tree) : ITree, IPartControls
    {
        public IReadOnlyList<AutomationNode> Nodes => NodesOf(tree);

        private List<AutomationNode> NodesOf(ItemsControl parent)
        {
            List<AutomationNode> nodes = [];
            for (int i = 0; i < parent.ItemCount; i++)
            {
                object? item = parent.ItemsView[i];
                TreeViewItem? container = parent.ContainerFromIndex(i) as TreeViewItem ?? item as TreeViewItem;
                nodes.Add(
                    new AutomationNode(
                        container is not null ? Elements.Text(container) : Elements.TextOfValue(item),
                        container?.IsExpanded == true,
                        container?.IsSelected == true || ReferenceEquals(tree.SelectedItem, item),
                        container is not null ? NodesOf(container) : []
                    )
                );
            }
            return nodes;
        }

        public string? SelectedPath => tree.SelectedItem is { } selected ? PathTo(tree, selected, "") : null;

        private static string? PathTo(ItemsControl parent, object selected, string path)
        {
            for (int i = 0; i < parent.ItemCount; i++)
            {
                object? item = parent.ItemsView[i];
                TreeViewItem? container = parent.ContainerFromIndex(i) as TreeViewItem ?? item as TreeViewItem;
                string here = Paths.Join(path, container is not null ? Elements.Text(container) : Elements.TextOfValue(item));
                if (ReferenceEquals(item, selected))
                    return here;
                if (container is not null && PathTo(container, selected, here) is { } below)
                    return below;
            }
            return null;
        }

        /// <summary>The node at a path, its parents expanded so that it is realized.</summary>
        private (TreeViewItem Node, object? Item) Find(string path)
        {
            ItemsControl at = tree;
            TreeViewItem? node = null;
            object? data = null;
            foreach (string part in Paths.Split(path))
            {
                if (node is { IsExpanded: false })
                {
                    node.IsExpanded = true;
                    tree.UpdateLayout();
                }
                int found = -1;
                for (int i = 0; i < at.ItemCount && found < 0; i++)
                {
                    object? item = at.ItemsView[i];
                    TreeViewItem? container = at.ContainerFromIndex(i) as TreeViewItem ?? item as TreeViewItem;
                    if ((container is not null ? Elements.Text(container) : Elements.TextOfValue(item)) == part)
                        found = i;
                }
                if (found < 0)
                    throw AutomationException.NotFound($"{Elements.PathOf(tree)} has no node \"{path}\" (at \"{part}\").");
                data = at.ItemsView[found];
                at.ScrollIntoView(found);
                tree.UpdateLayout();
                node =
                    at.ContainerFromIndex(found) as TreeViewItem
                    ?? data as TreeViewItem
                    ?? throw AutomationException.NotReady($"The node \"{part}\" of {Elements.PathOf(tree)} is not shown.");
                at = node;
            }
            return (node!, data);
        }

        public void Select(string path) => tree.SelectedItem = Find(path).Item;

        public void SetExpanded(string path, bool expanded)
        {
            Find(path).Node.IsExpanded = expanded;
            tree.UpdateLayout();
        }

        public Control? ItemControl(string key) => Find(key).Node;

        public Control? CellControl(int row, int column) => null;
    }
}
