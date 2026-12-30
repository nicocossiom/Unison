using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Unison.Endpoint.Avalonia;

namespace AutomationSampleAvalonia;

/// <summary>A row of the sample's grid.</summary>
public sealed class PlanRow : INotifyPropertyChanged
{
    private string _name = "";
    private int _quantity;
    private bool _active;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Name
    {
        get => _name;
        set => Change(ref _name, value);
    }

    public int Quantity
    {
        get => _quantity;
        set => Change(ref _quantity, value);
    }

    public bool Active
    {
        get => _active;
        set => Change(ref _active, value);
    }

    private void Change<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

/// <summary>
/// One of every standard control, named, each writing what happens to it to the event log at the bottom: the target of
/// the library's own tests and a place to try the endpoint by hand.
/// </summary>
internal sealed class SampleWindow : Window
{
    private readonly bool _quiet;
    private readonly ObservableCollection<string> _events = [];
    private readonly ListBox _log;
    private readonly TextBlock _result = new() { Name = "resultLabel", Text = "Nobody greeted yet" };
    private readonly TextBox _name = new() { Name = "nameBox", Width = 160 };

    /// <param name="quiet">Whether it and its dialogs open without taking the keyboard.</param>
    public SampleWindow(bool quiet)
    {
        _quiet = quiet;
        Name = "sampleWindow";
        Title = "Automation sample";
        Width = 1000;
        Height = 720;
        ShowActivated = !quiet;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        _log = new ListBox
        {
            Name = "eventLog",
            ItemsSource = _events,
            Height = 120,
        };

        TabControl tabs = new()
        {
            Name = "tabs",
            ItemsSource = new[]
            {
                Tab("Basics", "basicsPage", Basics()),
                Tab("Lists", "listsPage", Lists()),
                Tab("Grid", "gridPage", Grid()),
                Tab("Dialogs", "dialogsPage", Dialogs()),
                Tab("Layout", "layoutPage", LayoutPage()),
                Tab("Input", "inputPage", InputPage()),
            },
        };
        tabs.SelectionChanged += (_, _) =>
        {
            if (tabs.SelectedItem is TabItem { Header: string header })
                Log($"tabs: {header}");
        };

        DockPanel root = new() { Name = "root" };
        Menu menu = BuildMenu();
        DockPanel.SetDock(menu, Dock.Top);
        DockPanel.SetDock(_log, Dock.Bottom);
        root.Children.Add(menu);
        root.Children.Add(_log);
        root.Children.Add(tabs);
        Content = root;

        KeyBindings.Add(
            new KeyBinding { Gesture = new KeyGesture(Key.K, KeyModifiers.Control), Command = new Command(() => Log("shortcut: Ctrl+K")) }
        );
    }

    /// <summary>The endpoint, when the sample was started with one.</summary>
    public AvaloniaAutomationEndpoint? Endpoint { get; set; }

    public int EventCount => _events.Count;

    public string LastEvent => _events.Count > 0 ? _events[^1] : "";

    private void Log(string what)
    {
        _events.Add(what);
        // Later: an event may come in the middle of a layout pass, which scrolling would start again.
        Dispatcher.UIThread.Post(() => _log.ScrollIntoView(_events.Count - 1), DispatcherPriority.Background);
        Endpoint?.Publish("log", what);
    }

    private static TabItem Tab(string header, string name, Control content) =>
        new()
        {
            Header = header,
            Name = name + "Tab",
            Content = new ScrollViewer { Name = name, Content = content },
        };

    private static WrapPanel Flow(string name, params Control[] children)
    {
        WrapPanel panel = new() { Name = name, Orientation = Orientation.Horizontal };
        foreach (Control child in children)
        {
            child.Margin = new Thickness(4);
            child.VerticalAlignment = VerticalAlignment.Center;
            panel.Children.Add(child);
        }
        return panel;
    }

    private sealed class Command(Action action) : System.Windows.Input.ICommand
    {
        public event EventHandler? CanExecuteChanged
        {
            add { }
            remove { }
        }

        public bool CanExecute(object? parameter) => true;

        public void Execute(object? parameter) => action();
    }

    // ---- Menus ------------------------------------------------------------------------------------------------------

    private Menu BuildMenu()
    {
        MenuItem newItem = new() { Name = "newItem", Header = "_New" };
        newItem.Click += (_, _) => Log("File/New");
        MenuItem dark = new()
        {
            Name = "darkItem",
            Header = "_Dark",
            ToggleType = MenuItemToggleType.CheckBox,
        };
        dark.PropertyChanged += (_, e) =>
        {
            if (e.Property == MenuItem.IsCheckedProperty)
                Log($"Dark: {dark.IsChecked}");
        };
        MenuItem options = new() { Name = "optionsMenu", Header = "_Options" };
        options.Items.Add(dark);
        MenuItem exit = new() { Name = "exitItem", Header = "E_xit" };
        exit.Click += (_, _) => Close();
        MenuItem file = new() { Name = "fileMenu", Header = "_File" };
        file.Items.Add(newItem);
        file.Items.Add(options);
        file.Items.Add(new Separator());
        file.Items.Add(exit);

        // Filled as it opens, as many apps' menus are.
        MenuItem recent = new() { Name = "recentMenu", Header = "_Recent" };
        recent.Items.Add(new MenuItem { Header = "(empty)" });
        recent.SubmenuOpened += (_, _) =>
        {
            if (recent.Items.OfType<MenuItem>().Any(item => item.Name == "recentPlan"))
                return;
            recent.Items.Clear();
            MenuItem plan = new() { Name = "recentPlan", Header = "Plan 7" };
            plan.Click += (_, _) => Log("Recent/Plan 7");
            recent.Items.Add(plan);
        };

        Menu menu = new() { Name = "menu" };
        menu.Items.Add(file);
        menu.Items.Add(recent);
        return menu;
    }

    // ---- Basics -----------------------------------------------------------------------------------------------------

    private Control Basics()
    {
        Button greet = new() { Name = "greetButton", Content = "Greet" };
        greet.Click += (_, _) =>
        {
            _result.Text = $"Hello, {_name.Text}";
            Log($"name: {_name.Text}");
        };
        ToolTip.SetTip(greet, "Says hello");
        AutomationNamed(greet, "Greet the person");
        Button disabled = new()
        {
            Name = "disabledButton",
            Content = "Disabled",
            IsEnabled = false,
        };
        Button hidden = new()
        {
            Name = "hiddenButton",
            Content = "Hidden",
            IsVisible = false,
        };
        Button later = new()
        {
            Name = "laterButton",
            Content = "Later",
            IsVisible = false,
        };
        later.Click += (_, _) => Log("later");
        Button showLater = new() { Name = "showLaterButton", Content = "Show later" };
        showLater.Click += async (_, _) =>
        {
            await Task.Delay(400);
            later.IsVisible = true;
        };
        RepeatButton repeat = new() { Name = "repeatButton", Content = "Repeat" };
        repeat.Click += (_, _) => Log("repeat");
        HyperlinkButton link = new() { Name = "helpLink", Content = "Open the help" };
        link.Click += (_, _) => Log("help link");
        SplitButton split = new() { Name = "splitButton", Content = "Split" };
        split.Click += (_, _) => Log("split");
        DropDownButton drop = new() { Name = "dropButton", Content = "Drop" };
        drop.Click += (_, _) => Log("drop");

        CheckBox agree = new() { Name = "agreeCheck", Content = "Agree" };
        agree.IsCheckedChanged += (_, _) => Log($"agree: {agree.IsChecked}");
        RadioButton small = new()
        {
            Name = "smallRadio",
            Content = "Small",
            GroupName = "size",
            IsChecked = true,
        };
        RadioButton large = new()
        {
            Name = "largeRadio",
            Content = "Large",
            GroupName = "size",
        };
        large.IsCheckedChanged += (_, _) => Log($"large: {large.IsChecked}");
        ToggleButton toggle = new() { Name = "toggleButton", Content = "Toggle" };
        toggle.IsCheckedChanged += (_, _) => Log($"toggle: {toggle.IsChecked}");
        ToggleSwitch swtch = new() { Name = "toggleSwitch" };
        swtch.IsCheckedChanged += (_, _) => Log($"switch: {swtch.IsChecked}");

        NumericUpDown number = new()
        {
            Name = "numberBox",
            Minimum = 0,
            Maximum = 100,
            Increment = 0.5m,
            Value = 1,
            Width = 140,
            FormatString = "0.##",
        };
        number.ValueChanged += (_, e) => Log($"number: {e.NewValue?.ToString(CultureInfo.InvariantCulture)}");
        Slider slider = new()
        {
            Name = "slider",
            Minimum = 0,
            Maximum = 10,
            Width = 160,
        };
        slider.ValueChanged += (_, e) => Log($"slider: {e.NewValue.ToString(CultureInfo.InvariantCulture)}");
        ProgressBar progress = new()
        {
            Name = "progress",
            Minimum = 0,
            Maximum = 100,
            Value = 40,
            Width = 120,
        };
        DatePicker date = new() { Name = "datePicker" };
        date.SelectedDateChanged += (_, e) => Log($"date: {e.NewDate:yyyy-MM-dd}");
        CalendarDatePicker calendarDate = new() { Name = "calendarPicker", Width = 160 };
        calendarDate.SelectedDateChanged += (_, _) => Log($"calendar: {calendarDate.SelectedDate:yyyy-MM-dd}");
        TimePicker time = new() { Name = "timePicker" };
        time.SelectedTimeChanged += (_, e) => Log($"time: {e.NewTime}");
        AutoCompleteBox complete = new()
        {
            Name = "autoComplete",
            Width = 160,
            ItemsSource = new[] { "Alpha", "Bravo", "Charlie", "Delta" },
        };
        complete.TextChanged += (_, _) => Log($"complete: {complete.Text}");

        return new StackPanel
        {
            Name = "basicsFlow",
            Children =
            {
                Flow("textRow", new TextBlock { Text = "Name" }, _name, greet, _result),
                Flow(
                    "fixedRow",
                    new TextBox
                    {
                        Name = "readOnlyBox",
                        Width = 100,
                        Text = "fixed",
                        IsReadOnly = true,
                    },
                    new TextBox
                    {
                        Name = "disabledBox",
                        Width = 100,
                        Text = "off",
                        IsEnabled = false,
                    }
                ),
                Flow("buttonRow", disabled, hidden, showLater, later, repeat, link, split, drop),
                Flow("checkRow", agree, small, large, toggle, swtch),
                Flow("numberRow", number, slider, progress),
                Flow("dateRow", date, calendarDate, time),
                Flow(
                    "completeRow",
                    complete,
                    new TextBox
                    {
                        Name = "passwordBox",
                        Width = 120,
                        PasswordChar = '*',
                    }
                ),
                Unnamed(),
            },
        };
    }

    /// <summary>
    /// Buttons without an x:Name, as many apps have: two with the same text, one with only an automation id, one with only
    /// an automation name.
    /// </summary>
    private WrapPanel Unnamed()
    {
        List<Control> buttons = [];
        for (int i = 1; i <= 2; i++)
        {
            int which = i;
            Button apply = new() { Content = "Apply" };
            apply.Click += (_, _) => Log($"apply {which}");
            buttons.Add(apply);
        }
        Button reset = new() { Content = "Reset" };
        Avalonia.Automation.AutomationProperties.SetAutomationId(reset, "resetId");
        reset.Click += (_, _) => Log("reset");
        buttons.Add(reset);
        Button undo = new() { Content = "Undo" };
        AutomationNamed(undo, "Undo the last step");
        undo.Click += (_, _) => Log("undo");
        buttons.Add(undo);
        return Flow("unnamedRow", [.. buttons]);
    }

    private static void AutomationNamed(Control control, string name) => Avalonia.Automation.AutomationProperties.SetName(control, name);

    // ---- Lists ------------------------------------------------------------------------------------------------------

    private Control Lists()
    {
        ComboBox combo = new()
        {
            Name = "comboBox",
            Width = 160,
            ItemsSource = new[] { "Red", "Green", "Blue" },
        };
        combo.SelectionChanged += (_, _) => Log($"combo: {combo.SelectedItem}");

        ListBox list = new()
        {
            Name = "listBox",
            Height = 120,
            Width = 180,
            ItemsSource = Enumerable.Range(1, 30).Select(i => $"Item {i}").ToList(),
        };
        list.SelectionChanged += (_, _) => Log($"list: {list.SelectedItem}");
        list.DoubleTapped += (_, _) => Log($"opened: {list.SelectedItem}");
        MenuItem listCopy = new() { Name = "listCopy", Header = "Copy item" };
        listCopy.Click += (_, _) => Log($"copied: {list.SelectedItem}");
        ContextMenu listMenu = new() { Name = "listMenu" };
        listMenu.Items.Add(listCopy);
        list.ContextMenu = listMenu;

        ListBox checks = new() { Name = "checkList", Width = 160 };
        foreach (string text in new[] { "One", "Two", "Three" })
        {
            CheckBox check = new() { Content = text };
            check.IsCheckedChanged += (_, _) => Log($"check {text}: {check.IsChecked}");
            checks.Items.Add(check);
        }

        TreeView tree = new()
        {
            Name = "unitTree",
            Width = 200,
            Height = 180,
        };
        TreeViewItem alpha = new() { Header = "Alpha", Name = "alphaNode" };
        TreeViewItem one = new() { Header = "Alpha one" };
        TreeViewItem two = new() { Header = "Alpha two" };
        two.Items.Add(new TreeViewItem { Header = "Deep" });
        alpha.Items.Add(one);
        alpha.Items.Add(two);
        tree.Items.Add(alpha);
        tree.Items.Add(new TreeViewItem { Header = "Bravo" });
        tree.SelectionChanged += (_, _) =>
        {
            if (tree.SelectedItem is TreeViewItem { Header: string header })
                Log($"tree: {header}");
        };

        Border context = new()
        {
            Name = "contextArea",
            Width = 160,
            Height = 60,
            Background = Brushes.LightSteelBlue,
            Child = new TextBlock { Text = "Right click here" },
        };
        MenuItem paste = new() { Name = "pasteItem", Header = "Paste" };
        paste.Click += (_, _) => Log("context: Paste");
        ContextMenu contextMenu = new() { Name = "contextMenu" };
        contextMenu.Items.Add(paste);
        context.ContextMenu = contextMenu;

        return Flow("listsFlow", combo, list, checks, tree, context);
    }

    // ---- Grid -------------------------------------------------------------------------------------------------------

    private Control Grid()
    {
        ObservableCollection<PlanRow> rows =
        [
            new PlanRow
            {
                Name = "Bravo",
                Quantity = 2,
                Active = true,
            },
            new PlanRow { Name = "Alpha", Quantity = 3 },
            new PlanRow { Name = "Charlie", Quantity = 1 },
        ];
        DataGrid grid = new()
        {
            Name = "planGrid",
            ItemsSource = rows,
            AutoGenerateColumns = false,
            CanUserSortColumns = true,
            Height = 220,
            GridLinesVisibility = DataGridGridLinesVisibility.All,
        };
        grid.Columns.Add(new DataGridTextColumn { Header = "Name", Binding = new Binding(nameof(PlanRow.Name)) });
        grid.Columns.Add(new DataGridTextColumn { Header = "Quantity", Binding = new Binding(nameof(PlanRow.Quantity)) });
        grid.Columns.Add(new DataGridCheckBoxColumn { Header = "Active", Binding = new Binding(nameof(PlanRow.Active)) });
        grid.CellEditEnded += (_, e) => Log($"cell: {e.Column.Header}");
        grid.SelectionChanged += (_, _) => Log($"row: {(grid.SelectedItem as PlanRow)?.Name}");
        return grid;
    }

    // ---- Dialogs ----------------------------------------------------------------------------------------------------

    private Control Dialogs()
    {
        Button message = new() { Name = "messageButton", Content = "Ask" };
        message.Click += async (_, _) => Log($"answer: {await AskAsync("Confirm", "Delete the plan?", "Yes", "No")}");
        Button form = new() { Name = "formButton", Content = "Form" };
        form.Click += async (_, _) => await FormAsync();
        Button open = new() { Name = "openFileButton", Content = "Open file" };
        open.Click += async (_, _) =>
        {
            IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(
                new FilePickerOpenOptions { Title = "Pick a file" }
            );
            Log($"file: {(files.Count > 0 ? files[0].Name : "none")}");
        };
        Button tool = new() { Name = "toolWindowButton", Content = "Tool window" };
        tool.Click += (_, _) =>
        {
            Window window = new()
            {
                Name = "toolWindow",
                Title = "Tool",
                Width = 240,
                Height = 120,
                ShowActivated = !_quiet,
            };
            Button close = new() { Name = "toolCloseButton", Content = "Close" };
            close.Click += (_, _) => window.Close();
            window.Content = new StackPanel
            {
                Children =
                {
                    new TextBlock { Name = "toolText", Text = "A window of its own" },
                    close,
                },
            };
            window.Show(this);
        };
        return Flow("dialogsFlow", message, form, open, tool);
    }

    private async Task<string> AskAsync(string title, string text, params string[] answers)
    {
        Window dialog = new()
        {
            Name = "askDialog",
            Title = title,
            Width = 300,
            Height = 140,
            ShowActivated = !_quiet,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        StackPanel buttons = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (string answer in answers)
        {
            Button button = new() { Content = answer, Name = "answer" + answer };
            button.Click += (_, _) => dialog.Close(answer);
            buttons.Children.Add(button);
        }
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(12),
            Spacing = 12,
            Children =
            {
                new TextBlock { Text = text },
                buttons,
            },
        };
        return await dialog.ShowDialog<string?>(this) ?? "closed";
    }

    private async Task FormAsync()
    {
        Window dialog = new()
        {
            Name = "formDialog",
            Title = "Details",
            Width = 320,
            Height = 160,
            ShowActivated = !_quiet,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        TextBox box = new() { Name = "detailBox" };
        Button ok = new() { Name = "detailOk", Content = "OK" };
        ok.Click += (_, _) => dialog.Close(box.Text);
        Button cancel = new() { Name = "detailCancel", Content = "Cancel" };
        cancel.Click += (_, _) => dialog.Close(null);
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(12),
            Spacing = 8,
            Children =
            {
                box,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    Children = { ok, cancel },
                },
            },
        };
        Log($"details: {await dialog.ShowDialog<string?>(this) ?? "cancelled"}");
    }

    // ---- Layout -----------------------------------------------------------------------------------------------------

    private Control LayoutPage()
    {
        Expander expander = new()
        {
            Name = "expander",
            Header = "More",
            Content = new TextBlock { Name = "expanderText", Text = "Inside the expander" },
        };
        expander.Expanded += (_, _) => Log("expanded");
        expander.Collapsed += (_, _) => Log("collapsed");

        SplitView split = new()
        {
            Name = "splitView",
            Height = 120,
            Width = 360,
            OpenPaneLength = 120,
            CompactPaneLength = 0,
            DisplayMode = SplitViewDisplayMode.Inline,
            Pane = new TextBlock { Name = "paneText", Text = "The pane" },
            Content = new TextBlock { Text = "The content" },
        };
        split.PaneOpened += (_, _) => Log("pane opened");
        split.PaneClosed += (_, _) => Log("pane closed");

        StackPanel lines = new() { Name = "longLines" };
        for (int i = 1; i <= 40; i++)
            lines.Children.Add(new TextBlock { Text = $"Line {i}", Name = $"line{i}" });
        ScrollViewer scroll = new()
        {
            Name = "scroller",
            Height = 120,
            Width = 200,
            Content = lines,
        };
        scroll.ScrollChanged += (_, e) =>
        {
            if (e.OffsetDelta.Y != 0)
                Log($"scroll: {scroll.Offset.Y.ToString("0", CultureInfo.InvariantCulture)}");
        };

        return Flow("layoutFlow", expander, split, scroll);
    }

    // ---- Keyboard and mouse -----------------------------------------------------------------------------------------

    private Control InputPage()
    {
        TextBox keys = new()
        {
            Name = "keyBox",
            Width = 200,
            AcceptsReturn = true,
            Height = 60,
        };
        keys.KeyDown += (_, e) => Log($"key: {e.KeyModifiers}+{e.Key}");

        TextBlock mouseText = new() { Text = "Mouse here" };
        Border mouse = new()
        {
            Name = "mouseArea",
            Width = 200,
            Height = 120,
            Background = Brushes.LightYellow,
            Child = mouseText,
        };
        mouse.PointerPressed += (_, e) =>
        {
            PointerPoint point = e.GetCurrentPoint(mouse);
            Log($"press: {point.Properties.PointerUpdateKind} x{e.ClickCount} at {(int)point.Position.X},{(int)point.Position.Y}");
        };
        mouse.PointerWheelChanged += (_, e) => Log($"wheel: {e.Delta.Y.ToString(CultureInfo.InvariantCulture)}");

        Border drag = new()
        {
            Name = "dragArea",
            Width = 240,
            Height = 120,
            Background = Brushes.LightGreen,
            Child = new TextBlock { Text = "Drag here" },
        };
        Point? start = null;
        drag.PointerPressed += (_, e) =>
        {
            start = e.GetPosition(drag);
            e.Pointer.Capture(drag);
        };
        drag.PointerReleased += (_, e) =>
        {
            if (start is not { } from)
                return;
            Point to = e.GetPosition(drag);
            start = null;
            e.Pointer.Capture(null);
            Log($"drag: {(int)Math.Round(to.X - from.X)},{(int)Math.Round(to.Y - from.Y)}");
        };

        return Flow("inputFlow", [keys, mouse, drag, .. DragAndDrop()]);
    }

    /// <summary>The app's own format for a unit dragged from the unit.</summary>
    private static readonly DataFormat<string> UnitFormat = DataFormat.CreateStringApplicationFormat("Unison.Sample.Unit");

    /// <summary>A place that takes files, text and units dropped on it, a unit to drag, and a second window that takes units too.</summary>
    private Control[] DragAndDrop()
    {
        Border drops = new()
        {
            Name = "dropBox",
            Width = 200,
            Height = 60,
            Background = Brushes.LightBlue,
            Child = new TextBlock { Text = "Drop here" },
        };
        DragDrop.SetAllowDrop(drops, true);
        void Choose(object? sender, DragEventArgs e) =>
            e.DragEffects =
                e.DataTransfer.Contains(UnitFormat) ? e.DragEffects & DragDropEffects.Move
                : e.DataTransfer.Contains(DataFormat.File) || e.DataTransfer.Contains(DataFormat.Text) ? DragDropEffects.Copy
                : DragDropEffects.None;
        DragDrop.AddDragEnterHandler(drops, Choose);
        DragDrop.AddDragOverHandler(drops, Choose);
        DragDrop.AddDropHandler(
            drops,
            (_, e) =>
            {
                if (e.DataTransfer.TryGetValue(UnitFormat) is { } unit)
                    Log($"dropped unit: {unit}");
                else if (e.DataTransfer.TryGetFiles() is { Length: > 0 } files)
                    Log($"dropped files: {string.Join(", ", files.Select(file => file.Name))}");
                else if (e.DataTransfer.TryGetText() is { } text)
                    Log($"dropped text: {text}");
            }
        );

        Border source = new()
        {
            Name = "unitSource",
            Width = 120,
            Height = 40,
            Background = Brushes.Wheat,
            Child = new TextBlock { Text = "Alpha" },
        };
        source.PointerPressed += async (_, e) =>
        {
            if (!e.GetCurrentPoint(source).Properties.IsLeftButtonPressed)
                return;
            DataTransferItem item = new();
            item.Set(UnitFormat, "Alpha");
            DataTransfer data = new();
            data.Add(item);
            DragDropEffects effect = await DragDrop.DoDragDropAsync(e, data, DragDropEffects.Move | DragDropEffects.Copy);
            Log($"dragged Alpha: {effect}");
        };

        Button side = new() { Name = "sideButton", Content = "Side window" };
        side.Click += (_, _) =>
        {
            Border taken = new()
            {
                Name = "sideDropBox",
                Focusable = true,
                Background = Brushes.LightBlue,
                Child = new TextBlock { Text = "Units here" },
            };
            DragDrop.SetAllowDrop(taken, true);
            void Units(object? sender, DragEventArgs e) =>
                e.DragEffects = e.DataTransfer.Contains(UnitFormat) ? e.DragEffects & DragDropEffects.Move : DragDropEffects.None;
            DragDrop.AddDragEnterHandler(taken, Units);
            DragDrop.AddDragOverHandler(taken, Units);
            DragDrop.AddDropHandler(taken, (_, e) => Log($"side got {e.DataTransfer.TryGetValue(UnitFormat)}"));
            Window window = new()
            {
                Name = "sideWindow",
                Title = "Side",
                Width = 260,
                Height = 160,
                ShowInTaskbar = false,
                ShowActivated = false,
                Content = taken,
            };
            window.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape)
                    window.Close();
            };
            window.Show(this);
        };
        return [drops, source, side];
    }
}
