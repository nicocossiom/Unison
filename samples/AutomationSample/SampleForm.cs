using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using Unison;
using Unison.Endpoint.WinForms;

namespace AutomationSample;

/// <summary>
/// One of every standard control, named, each writing what happens to it to the event log at the bottom: the target of
/// the library's own tests and a place to try the endpoint by hand.
/// </summary>
internal sealed class SampleForm : Form
{
    private readonly ListBox _log = new()
    {
        Name = "eventLog",
        Dock = DockStyle.Fill,
        IntegralHeight = false,
    };
    private readonly Label _result = new()
    {
        Name = "resultLabel",
        AutoSize = true,
        Text = "Nobody greeted yet",
    };
    private readonly TextBox _name = new() { Name = "nameBox", Width = 160 };
    private readonly ToolTip _tips = new();
    private readonly ErrorProvider _errors = new();

    public SampleForm()
    {
        Name = "sampleForm";
        Text = "Automation sample";
        ClientSize = new Size(900, 640);
        StartPosition = FormStartPosition.CenterScreen;

        TabControl tabs = new() { Name = "tabs", Dock = DockStyle.Fill };
        tabs.TabPages.Add(Basics());
        tabs.TabPages.Add(Lists());
        tabs.TabPages.Add(Grid());
        tabs.TabPages.Add(Dialogs());
        tabs.TabPages.Add(Properties());
        tabs.SelectedIndexChanged += (_, _) => Log($"tabs: {tabs.SelectedTab?.Text}");

        Panel logPanel = new()
        {
            Name = "logPanel",
            Dock = DockStyle.Bottom,
            Height = 140,
        };
        logPanel.Controls.Add(_log);

        Controls.Add(tabs);
        Controls.Add(logPanel);
        Controls.Add(Tools());
        Controls.Add(Status());
        Controls.Add(BuildMenu());
    }

    /// <summary>The endpoint, when the sample was started with one.</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public AutomationEndpoint? Endpoint { get; set; }

    public int EventCount => _log.Items.Count;

    public string LastEvent => _log.Items.Count > 0 ? (string)_log.Items[_log.Items.Count - 1] : "";

    private void Log(string what)
    {
        _log.Items.Add(what);
        _log.TopIndex = Math.Max(0, _log.Items.Count - 1);
    }

    // ---- Menus, tool bar, status ------------------------------------------------------------------------------------

    private MenuStrip BuildMenu()
    {
        MenuStrip menu = new() { Name = "menu" };
        ToolStripMenuItem file = new("&File") { Name = "fileMenu" };
        ToolStripMenuItem newItem = new("&New") { Name = "newItem", ShortcutKeys = Keys.Control | Keys.N };
        newItem.Click += (_, _) => Log("File/New");
        ToolStripMenuItem options = new("&Options") { Name = "optionsMenu" };
        ToolStripMenuItem dark = new("&Dark") { Name = "darkItem", CheckOnClick = true };
        dark.CheckedChanged += (_, _) => Log($"Dark: {dark.Checked}");
        options.DropDownItems.Add(dark);
        ToolStripMenuItem exit = new("E&xit") { Name = "exitItem" };
        exit.Click += (_, _) => Close();
        file.DropDownItems.AddRange([newItem, options, new ToolStripSeparator(), exit]);

        // Filled as it opens, as many apps' menus are.
        ToolStripMenuItem dynamic = new("&Recent") { Name = "recentMenu" };
        dynamic.DropDownItems.Add("(empty)");
        dynamic.DropDownOpening += (_, _) =>
        {
            dynamic.DropDownItems.Clear();
            ToolStripMenuItem recent = new("Plan 7") { Name = "recentPlan" };
            recent.Click += (_, _) => Log("Recent/Plan 7");
            dynamic.DropDownItems.Add(recent);
        };
        menu.Items.AddRange([file, dynamic]);
        MainMenuStrip = menu;
        return menu;
    }

    private ToolStrip Tools()
    {
        ToolStrip tools = new() { Name = "tools" };
        ToolStripButton run = new("Run") { Name = "runButton" };
        run.Click += (_, _) => Log("Run");
        ToolStripButton pin = new("Pin") { Name = "pinButton", CheckOnClick = true };
        pin.CheckedChanged += (_, _) => Log($"Pin: {pin.Checked}");
        ToolStripComboBox zoom = new() { Name = "zoomCombo", DropDownStyle = ComboBoxStyle.DropDownList };
        zoom.Items.AddRange(["50%", "100%", "200%"]);
        zoom.SelectedIndexChanged += (_, _) => Log($"Zoom: {zoom.SelectedItem}");
        ToolStripDropDownButton more = new("More") { Name = "moreButton" };
        ToolStripMenuItem about = new("About") { Name = "aboutItem" };
        about.Click += (_, _) => Log("About");
        more.DropDownItems.Add(about);
        tools.Items.AddRange([run, pin, zoom, more]);
        return tools;
    }

    private static StatusStrip Status()
    {
        StatusStrip status = new() { Name = "status" };
        status.Items.Add(new ToolStripStatusLabel("Ready") { Name = "statusLabel" });
        return status;
    }

    // ---- Pages ------------------------------------------------------------------------------------------------------

    private static FlowLayoutPanel Flow(string name) =>
        new()
        {
            Name = name,
            Dock = DockStyle.Fill,
            AutoScroll = true,
            FlowDirection = FlowDirection.LeftToRight,
            Padding = new Padding(8),
        };

    private TabPage Basics()
    {
        TabPage page = new("Basics") { Name = "basicsPage" };
        FlowLayoutPanel flow = Flow("basicsFlow");

        Button greet = new()
        {
            Name = "greetButton",
            Text = "&Greet",
            AutoSize = true,
        };
        greet.Click += (_, _) =>
        {
            _result.Text = "Hello, " + _name.Text;
            Console.WriteLine("Greeted " + _name.Text);
            _errors.SetError(_name, _name.Text.Length == 0 ? "Write a name first." : "");
            Log("Greet");
        };
        _tips.SetToolTip(greet, "Says hello to the name written");
        _name.TextChanged += (_, _) => Log($"name: {_name.Text}");
        _name.KeyDown += (_, e) =>
        {
            if (e.Control && e.KeyCode != Keys.ControlKey)
                Log($"name key: {e.KeyData}");
        };

        CheckBox agree = new()
        {
            Name = "agreeCheck",
            Text = "I agree",
            AutoSize = true,
        };
        agree.Click += (_, _) => Log("agree clicked");
        agree.CheckedChanged += (_, _) => Log($"agree: {agree.Checked}");
        RadioButton small = new()
        {
            Name = "smallRadio",
            Text = "Small",
            AutoSize = true,
            Checked = true,
        };
        RadioButton large = new()
        {
            Name = "largeRadio",
            Text = "Large",
            AutoSize = true,
        };
        large.CheckedChanged += (_, _) => Log($"large: {large.Checked}");

        MaskedTextBox date = new()
        {
            Name = "maskedBox",
            Mask = "00/00/0000",
            Width = 100,
        };
        RichTextBox rich = new()
        {
            Name = "richBox",
            Width = 200,
            Height = 50,
        };
        LinkLabel link = new()
        {
            Name = "helpLink",
            Text = "Open the help",
            AutoSize = true,
        };
        link.LinkClicked += (_, _) => Log("help link");

        NumericUpDown number = new()
        {
            Name = "numberBox",
            Minimum = 0,
            Maximum = 100,
            DecimalPlaces = 1,
        };
        number.ValueChanged += (_, _) => Log($"number: {number.Value}");
        DomainUpDown domain = new() { Name = "domainBox", Width = 100 };
        domain.Items.AddRange(new object[] { "North", "South", "East", "West" });
        DateTimePicker picker = new() { Name = "datePicker", Width = 200 };
        picker.ValueChanged += (_, _) => Log($"date: {picker.Value:yyyy-MM-dd}");
        MonthCalendar calendar = new() { Name = "calendar", MaxSelectionCount = 1 };
        calendar.DateSelected += (_, e) => Log($"calendar: {e.Start:yyyy-MM-dd}");

        TrackBar slider = new()
        {
            Name = "slider",
            Minimum = 0,
            Maximum = 10,
            Width = 200,
        };
        slider.Scroll += (_, _) => Log($"slider: {slider.Value}");
        ProgressBar progress = new()
        {
            Name = "progress",
            Value = 40,
            Width = 150,
        };
        HScrollBar scroll = new()
        {
            Name = "hscroll",
            Width = 150,
            Maximum = 100,
        };
        scroll.Scroll += (_, e) =>
        {
            if (e.Type == ScrollEventType.EndScroll)
                Log($"scroll: {e.NewValue}");
        };

        Button disabled = new()
        {
            Name = "disabledButton",
            Text = "Disabled",
            Enabled = false,
            AutoSize = true,
        };
        Button hidden = new()
        {
            Name = "hiddenButton",
            Text = "Hidden",
            Visible = false,
            AutoSize = true,
        };
        Button later = new()
        {
            Name = "laterButton",
            Text = "Later",
            Visible = false,
            AutoSize = true,
        };
        later.Click += (_, _) => Log("later");
        Button showLater = new()
        {
            Name = "showLaterButton",
            Text = "Show later",
            AutoSize = true,
        };
        showLater.Click += (_, _) =>
        {
            Timer timer = new() { Interval = 1200 };
            timer.Tick += (_, _) =>
            {
                timer.Dispose();
                later.Visible = true;
            };
            timer.Start();
        };
        Button busy = new()
        {
            Name = "busyButton",
            Text = "Busy",
            AutoSize = true,
        };
        busy.Click += (_, _) =>
        {
            IDisposable? token = Endpoint?.Busy("the busy button");
            Timer timer = new() { Interval = 800 };
            timer.Tick += (_, _) =>
            {
                timer.Dispose();
                token?.Dispose();
                Log("busy done");
            };
            timer.Start();
        };

        flow.Controls.AddRange([
            new Label { Text = "Name:", AutoSize = true },
            _name,
            greet,
            _result,
            agree,
            small,
            large,
            date,
            rich,
            link,
            number,
            domain,
            picker,
            calendar,
            slider,
            progress,
            scroll,
            disabled,
            hidden,
            showLater,
            later,
            busy,
            new TextBox
            {
                Name = "passwordBox",
                Width = 100,
                UseSystemPasswordChar = true,
            },
            new TextBox
            {
                Name = "readOnlyBox",
                Width = 100,
                Text = "fixed",
                ReadOnly = true,
            },
            new TextBox
            {
                Name = "disabledBox",
                Width = 100,
                Text = "off",
                Enabled = false,
            },
            Unnamed(),
        ]);
        page.Controls.Add(flow);
        return page;
    }

    /// <summary>Buttons without names, as many apps have: two with the same text, one with only an accessible name.</summary>
    private FlowLayoutPanel Unnamed()
    {
        FlowLayoutPanel row = new() { Name = "unnamedRow", AutoSize = true };
        for (int i = 1; i <= 2; i++)
        {
            int which = i;
            Button apply = new() { Text = "Apply", AutoSize = true };
            apply.Click += (_, _) => Log($"apply {which}");
            row.Controls.Add(apply);
        }
        Button undo = new()
        {
            Text = "Undo",
            AccessibleName = "Undo the last step",
            AutoSize = true,
        };
        undo.Click += (_, _) => Log("undo");
        row.Controls.Add(undo);
        return row;
    }

    private TabPage Lists()
    {
        TabPage page = new("Lists") { Name = "listsPage" };
        FlowLayoutPanel flow = Flow("listsFlow");

        ComboBox colors = new()
        {
            Name = "colorCombo",
            DropDownStyle = ComboBoxStyle.DropDownList,
            Width = 120,
        };
        colors.Items.AddRange(new object[] { "Red", "Green", "Blue" });
        colors.SelectionChangeCommitted += (_, _) => Log($"color chosen: {colors.SelectedItem}");
        ComboBox editable = new() { Name = "cityCombo", Width = 120 };
        editable.Items.AddRange(new object[] { "Madrid", "Lisbon" });

        ListBox fruits = new()
        {
            Name = "fruitList",
            Width = 120,
            Height = 80,
        };
        fruits.Items.AddRange(new object[] { "Apple", "Banana", "Cherry" });
        fruits.DoubleClick += (_, _) => Log($"fruit opened: {fruits.SelectedItem}");
        CheckedListBox toppings = new()
        {
            Name = "toppingList",
            Width = 120,
            Height = 80,
        };
        toppings.Items.AddRange(new object[] { "Cheese", "Olives", "Basil" });
        toppings.ItemCheck += (_, e) => Log($"topping {toppings.Items[e.Index]}: {e.NewValue}");

        ListView people = new()
        {
            Name = "peopleView",
            View = View.Details,
            FullRowSelect = true,
            CheckBoxes = true,
            Width = 220,
            Height = 110,
        };
        people.Columns.Add("Name", 100);
        people.Columns.Add("Age", 60);
        people.Items.Add(new ListViewItem(["Ana", "31"]) { Name = "ana" });
        people.Items.Add(new ListViewItem(["Luis", "45"]) { Name = "luis" });
        people.Items.Add(new ListViewItem(["Marta", "28"]) { Name = "marta" });
        people.ItemActivate += (_, _) => Log($"person opened: {people.SelectedItems[0].Text}");
        people.ColumnClick += (_, e) => Log($"people sorted by {people.Columns[e.Column].Text}");
        ContextMenuStrip peopleMenu = new() { Name = "peopleMenu" };
        ToolStripMenuItem remove = new("Remove") { Name = "removeItem" };
        remove.Click += (_, _) => Log($"removed: {people.SelectedItems[0].Text}");
        peopleMenu.Items.Add(remove);
        people.ContextMenuStrip = peopleMenu;

        TreeView units = new()
        {
            Name = "unitTree",
            Width = 200,
            Height = 140,
        };
        TreeNode army = units.Nodes.Add("Army");
        TreeNode first = army.Nodes.Add("Brigade 1");
        first.Nodes.Add("Battalion A");
        first.Nodes.Add("Battalion B");
        army.Nodes.Add("Brigade 2");
        units.Nodes.Add("Navy");
        units.AfterSelect += (_, e) => Log($"unit: {e.Node?.FullPath}");

        flow.Controls.AddRange([colors, editable, fruits, toppings, people, units]);
        page.Controls.Add(flow);
        return page;
    }

    private TabPage Grid()
    {
        TabPage page = new("Grid") { Name = "gridPage" };
        SplitContainer split = new()
        {
            Name = "split",
            Dock = DockStyle.Fill,
            SplitterDistance = 500,
        };
        DataGridView grid = new()
        {
            Name = "planGrid",
            Dock = DockStyle.Fill,
            AllowUserToAddRows = true,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        };
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "nameColumn", HeaderText = "Name" });
        grid.Columns.Add(new DataGridViewCheckBoxColumn { Name = "doneColumn", HeaderText = "Done" });
        DataGridViewComboBoxColumn priority = new() { Name = "priorityColumn", HeaderText = "Priority" };
        priority.Items.AddRange("Low", "High");
        grid.Columns.Add(priority);
        grid.Columns.Add(
            new DataGridViewTextBoxColumn
            {
                Name = "hoursColumn",
                HeaderText = "Hours",
                ValueType = typeof(int),
            }
        );
        grid.Rows.Add("Survey", false, "Low", 3);
        grid.Rows.Add("Supply", true, "High", 8);
        grid.Rows.Add("Patrol", false, "High", 5);
        grid.CellValueChanged += (_, e) =>
        {
            if (e.RowIndex >= 0)
                Log($"cell {e.RowIndex},{grid.Columns[e.ColumnIndex].HeaderText}: {grid.Rows[e.RowIndex].Cells[e.ColumnIndex].Value}");
        };
        grid.CellDoubleClick += (_, e) =>
        {
            if (e.RowIndex >= 0)
                Log($"row opened: {grid.Rows[e.RowIndex].Cells[0].Value}");
        };
        split.Panel1.Controls.Add(grid);
        split.Panel2.Controls.Add(
            new TextBox
            {
                Name = "notesBox",
                Multiline = true,
                Dock = DockStyle.Fill,
            }
        );
        page.Controls.Add(split);
        return page;
    }

    private TabPage Dialogs()
    {
        TabPage page = new("Dialogs") { Name = "dialogsPage" };
        FlowLayoutPanel flow = Flow("dialogsFlow");

        Button ask = new()
        {
            Name = "askButton",
            Text = "Ask",
            AutoSize = true,
        };
        ask.Click += (_, _) =>
        {
            DialogResult answer = MessageBox.Show(
                this,
                "Save the changes?",
                "Sample",
                MessageBoxButtons.YesNoCancel,
                MessageBoxIcon.Question
            );
            Log($"answer: {answer}");
        };

        Button details = new()
        {
            Name = "detailsButton",
            Text = "Details…",
            AutoSize = true,
        };
        details.Click += (_, _) =>
        {
            using DetailsForm form = new();
            DialogResult result = form.ShowDialog(this);
            Log($"details: {result} {form.Value}");
        };

        Panel area = new()
        {
            Name = "menuArea",
            Width = 160,
            Height = 60,
            BorderStyle = BorderStyle.FixedSingle,
        };
        ContextMenuStrip areaMenu = new() { Name = "areaMenu" };
        ToolStripMenuItem copy = new("Copy") { Name = "copyItem" };
        copy.Click += (_, _) => Log("Copy");
        areaMenu.Items.Add(copy);
        areaMenu.Opening += (_, _) => Log("area menu opening");
        area.ContextMenuStrip = areaMenu;
        area.MouseClick += (_, e) => Log($"area clicked at {e.X},{e.Y} {e.Button}");
        Point? pressed = null;
        area.MouseDown += (_, e) => pressed = e.Location;
        area.MouseUp += (_, e) =>
        {
            if (pressed is { } from && from != e.Location)
                Log($"area dragged from {from.X},{from.Y} to {e.X},{e.Y}");
            pressed = null;
        };

        // A menu the app shows itself when a button is clicked, belonging to no control.
        Button more = new()
        {
            Name = "moreButton",
            Text = "More",
            AutoSize = true,
        };
        ContextMenuStrip moreMenu = new() { Name = "moreMenu" };
        ToolStripMenuItem export = new("Export") { Name = "exportItem" };
        export.Click += (_, _) => Log("Export");
        moreMenu.Items.Add(export);
        more.Click += (_, _) => moreMenu.Show(more, new Point(0, more.Height));

        PictureBox picture = new()
        {
            Name = "picture",
            Width = 48,
            Height = 48,
            Image = new Bitmap(32, 24),
        };

        Button fail = new()
        {
            Name = "failButton",
            Text = "Fail",
            AutoSize = true,
        };
        fail.Click += (_, _) => throw new InvalidOperationException("The fail button failed.");
        Button report = new()
        {
            Name = "reportButton",
            Text = "Report an error",
            AutoSize = true,
        };
        report.Click += (_, _) => Endpoint?.ReportError("sample", "Something went wrong on purpose.");
        // End the process from the click itself, before its endpoint can reply: as it means to, and as a failure would.
        Button quit = new()
        {
            Name = "quitButton",
            Text = "Quit at once",
            AutoSize = true,
        };
        quit.Click += (_, _) => Environment.Exit(0);
        Button exitCode = new()
        {
            Name = "exitCodeButton",
            Text = "Exit with code 3",
            AutoSize = true,
        };
        exitCode.Click += (_, _) => Environment.Exit(3);

        Button open = new()
        {
            Name = "openFileButton",
            Text = "Open a file…",
            AutoSize = true,
        };
        open.Click += (_, _) =>
        {
            using OpenFileDialog dialog = new() { Title = "Open a plan", CheckFileExists = true };
            DialogResult result = dialog.ShowDialog(this);
            Log($"opened file: {result} {dialog.FileName}");
        };

        Button tool = new()
        {
            Name = "toolWindowButton",
            Text = "Tool window",
            AutoSize = true,
        };
        tool.Click += (_, _) =>
        {
            Form window = new()
            {
                Name = "toolWindow",
                Text = "Tools",
                ClientSize = new Size(240, 120),
                StartPosition = FormStartPosition.CenterScreen,
            };
            window.Show();
            Log("tool window");
        };

        // A control made during a call and put in the main window, as an app does when a mode opens a panel.
        Button addPanel = new()
        {
            Name = "addPanelButton",
            Text = "Add panel",
            AutoSize = true,
        };
        addPanel.Click += (_, _) =>
        {
            Panel added = new()
            {
                Name = "addedPanel",
                Dock = DockStyle.Bottom,
                Height = 24,
            };
            added.Controls.Add(
                new Label
                {
                    Name = "addedLabel",
                    Text = "Added",
                    AutoSize = true,
                }
            );
            // Its handle is made before it has a parent, as some controls do while they are set up.
            _ = added.Handle;
            Controls.Add(added);
            Log(
                $"panel added in the main window's DPI awareness: {Awareness(GetThreadDpiAwarenessContext()) == Awareness(GetWindowDpiAwarenessContext(Handle))}"
            );
        };

        // A panel of a docking layout, and a second window with a panel of the same title.
        Pane requests = new("Requests", Log) { Name = "requestsPane", Size = new Size(120, 24) };
        Button secondWindow = new()
        {
            Name = "secondWindowButton",
            Text = "Second window",
            AutoSize = true,
        };
        secondWindow.Click += (_, _) =>
        {
            Form second = new()
            {
                Name = "secondWindow",
                Text = "Second window",
                ClientSize = new Size(240, 120),
            };
            second.Controls.Add(new Pane("Requests", Log) { Name = "requestsPane", Dock = DockStyle.Fill });
            second.Show();
            Log("second window");
        };

        // Another copy of the sample, started as an app starts a program of its own: no arguments.
        Button child = new()
        {
            Name = "startChildButton",
            Text = "Start another",
            AutoSize = true,
        };
        child.Click += (_, _) =>
        {
            using System.Diagnostics.Process started = System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo(Application.ExecutablePath) { UseShellExecute = false }
            )!;
            Log($"started process {started.Id}");
        };

        flow.Controls.AddRange([
            ask,
            details,
            area,
            picture,
            fail,
            report,
            quit,
            exitCode,
            open,
            tool,
            addPanel,
            requests,
            secondWindow,
            child,
            .. DragAndDrop(),
            more,
        ]);
        page.Controls.Add(flow);
        return page;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetThreadDpiAwarenessContext();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetWindowDpiAwarenessContext(IntPtr window);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetAwarenessFromDpiAwarenessContext(IntPtr context);

    private static int Awareness(IntPtr context) => GetAwarenessFromDpiAwarenessContext(context);

    /// <summary>The app's own format for a unit dragged from the units list.</summary>
    private const string UnitFormat = "Unison.Sample.Unit";

    /// <summary>
    /// A list that takes files, text and units dropped on it, a list of units to drag from, and a second window that
    /// takes units too.
    /// </summary>
    private Control[] DragAndDrop()
    {
        ListBox drops = new()
        {
            Name = "dropBox",
            Width = 160,
            Height = 60,
            AllowDrop = true,
        };
        drops.DragEnter += (_, e) =>
            e.Effect =
                e.Data!.GetDataPresent(UnitFormat) ? e.AllowedEffect & DragDropEffects.Move
                : e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetDataPresent(DataFormats.UnicodeText) ? DragDropEffects.Copy
                : DragDropEffects.None;
        drops.DragDrop += (_, e) =>
        {
            if (e.Data!.GetData(UnitFormat) is string unit)
                Log($"dropped unit: {unit}");
            else if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
                Log($"dropped files: {string.Join(", ", files.Select(System.IO.Path.GetFileName))}");
            else if (e.Data.GetData(DataFormats.UnicodeText) is string text)
                Log($"dropped text: {text}");
            drops.Items.Add(e.Data.GetData(UnitFormat) ?? "item");
        };

        ListBox units = new()
        {
            Name = "unitList",
            Width = 120,
            Height = 60,
        };
        units.Items.AddRange(["Alpha", "Bravo"]);
        Point? down = null;
        units.MouseDown += (_, e) => down = e.Button == MouseButtons.Left ? e.Location : null;
        units.MouseMove += (_, e) =>
        {
            if (down is not { } from || e.Button != MouseButtons.Left)
                return;
            Size drag = SystemInformation.DragSize;
            if (Math.Abs(e.X - from.X) < drag.Width && Math.Abs(e.Y - from.Y) < drag.Height)
                return;
            down = null;
            int index = units.IndexFromPoint(from);
            if (index < 0)
                return;
            string unit = (string)units.Items[index];
            DragDropEffects effect = units.DoDragDrop(new DataObject(UnitFormat, unit), DragDropEffects.Move | DragDropEffects.Copy);
            Log($"dragged {unit}: {effect}");
        };

        Button side = new()
        {
            Name = "sideButton",
            Text = "Side window",
            AutoSize = true,
        };
        side.Click += (_, _) =>
        {
            Form window = new()
            {
                Name = "sideForm",
                Text = "Side",
                Width = 260,
                Height = 160,
                StartPosition = FormStartPosition.Manual,
                Location = new Point(Right + 8, Top),
                ShowInTaskbar = false,
                KeyPreview = true,
            };
            window.KeyDown += (_, e) =>
            {
                if (e.KeyCode == Keys.Escape)
                    window.Close();
            };
            ListBox taken = new()
            {
                Name = "sideDropBox",
                Dock = DockStyle.Fill,
                AllowDrop = true,
            };
            taken.DragEnter += (_, e) =>
                e.Effect = e.Data!.GetDataPresent(UnitFormat) ? e.AllowedEffect & DragDropEffects.Move : DragDropEffects.None;
            taken.DragDrop += (_, e) => Log($"side got {e.Data!.GetData(UnitFormat)}");
            window.Controls.Add(taken);
            window.Show(this);
        };
        return [drops, units, side];
    }

    /// <summary>What the Properties page edits.</summary>
    public sealed class PlanSettings
    {
        [System.ComponentModel.Category("Plan")]
        public string Title { get; set; } = "Exercise";

        [System.ComponentModel.Category("Plan")]
        public int Units { get; set; } = 3;

        [System.ComponentModel.Category("Display")]
        public bool ShowGrid { get; set; } = true;
    }

    private TabPage Properties()
    {
        TabPage page = new("Properties") { Name = "propertiesPage" };
        PropertyGrid grid = new()
        {
            Name = "settingsGrid",
            Dock = DockStyle.Fill,
            SelectedObject = new PlanSettings(),
        };
        grid.PropertyValueChanged += (_, e) => Log($"property {e.ChangedItem?.Label}: {e.ChangedItem?.Value}");
        page.Controls.Add(grid);
        return page;
    }

    /// <summary>A modal form of the app's own: a value and OK or Cancel.</summary>
    private sealed class DetailsForm : Form
    {
        private readonly TextBox _value = new() { Name = "valueBox", Width = 200 };

        public DetailsForm()
        {
            Name = "detailsForm";
            Text = "Details";
            ClientSize = new Size(320, 110);
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            Button ok = new()
            {
                Name = "okButton",
                Text = "OK",
                DialogResult = DialogResult.OK,
                Location = new Point(140, 60),
            };
            Button cancel = new()
            {
                Name = "cancelButton",
                Text = "Discard",
                DialogResult = DialogResult.Cancel,
                Location = new Point(225, 60),
            };
            _value.Location = new Point(12, 20);
            Controls.AddRange([
                new Label
                {
                    Text = "Value:",
                    Location = new Point(12, 4),
                    AutoSize = true,
                },
                _value,
                ok,
                cancel,
            ]);
            AcceptButton = ok;
            CancelButton = cancel;
        }

        public string Value => _value.Text;
    }

    /// <summary>A panel as a docking library's: the endpoint drives it through <see cref="IDockable"/>.</summary>
    private sealed class Pane(string title, Action<string> log) : Panel, IDockable
    {
        public string Title => title;

        public string? Key => Name;

        public string State { get; private set; } = "Docked";

        void IDockable.Show() => Say("shown");

        public void Close() => Say("closed");

        public void Float()
        {
            State = "Floating";
            Say("floated");
        }

        public void AutoHide() => Say("auto-hidden");

        public void DockTo(string area) => Say($"docked {area}");

        private void Say(string what) => log($"{title} {what} in {FindForm()?.Name}");
    }
}
