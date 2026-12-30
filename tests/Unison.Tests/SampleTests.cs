using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AutomationSample;
using Unison.Driver;
using Unison.Driver.Controls;
using Unison.Protocol;
using Xunit;

namespace Unison.Tests;

/// <summary>
/// Every kind of standard control in the sample, driven through its endpoint as a test of an app would: the UI tests
/// run against the sample built for .NET Framework and for .NET; session-level driver tests run once on .NET.
/// </summary>
public abstract class SampleTests(SampleFixture sample)
{
    protected SampleFixture Sample => sample;

    protected AppUi Ui => sample.App.Ui;

    /// <summary>Closes what an earlier test may have left open and brings a tab of the sample to the front.</summary>
    protected async Task OnPageAsync(string tab)
    {
        await Ui.DismissAsync();
        await Ui.ExpectNoDialogAsync();
        await Ui.SelectAsync("tabs", tab);
    }

    protected Task ExpectEventAsync(string text) => Ui.Expect("eventLog").ToShowAsync(text);

    [Fact]
    public async Task App_identity_discovery_services_window_placement_and_diagnostics()
    {
        EndpointInfo info = sample.App.Info;
        Assert.Equal("AutomationSample", info.App);
        Assert.Contains("sample", info.Services);
        Assert.Equal(sample.Framework == "net48", info.Framework.StartsWith(".NET Framework", StringComparison.Ordinal));

        await OnPageAsync("Basics");
        await Ui.ClickAsync("runButton");
        ISampleService service = sample.App.Service<ISampleService>("sample");
        Assert.True(await service.EventCountAsync() > 0);
        Assert.Equal("Run", await service.LastEventAsync());

        ControlInfo greet = await Ui.DescribeAsync("greetButton");
        Assert.Equal("Button", greet.Type);
        Assert.Equal("Greet", greet.Text);
        Assert.Contains("invoke", greet.Capabilities);
        Assert.Contains("grid", (await Ui.DescribeAsync("planGrid")).Capabilities);
        Assert.Contains("tree", (await Ui.DescribeAsync("unitTree")).Capabilities);
        Assert.Contains("greetButton", (await Ui.TreeAsync("basicsFlow")).Single().Children.Select(child => child.Control.Name));

        Assert.Equal("greetButton", (await Ui.DescribeAsync("basicsFlow/text=Greet")).Name);
        Assert.Equal("greetButton", (await Ui.DescribeAsync("basicsPage/type=Button#1")).Name);
        Assert.Equal("helpLink", (await Ui.DescribeAsync("text*=the help")).Name);
        Assert.False(await Ui.ExistsAsync("noSuchControl"));

        byte[] window = await Ui.ScreenshotAsync();
        byte[] button = await Ui.ScreenshotAsync("greetButton");
        Assert.Equal(0x89, window[0]);
        Assert.Equal((byte)'P', window[1]);
        Assert.True(button.Length < window.Length);

        WindowInfo before = await Ui.PlaceAsync(0, 0, 0.5, 1);
        WindowInfo half = await Ui.PlaceAsync(0.5, 0, 0.5, 1);
        Assert.Equal(WindowState.Normal, half.State);
        Assert.InRange(half.Width, before.Width - 2, before.Width + 2);
        WindowInfo quarter = await Ui.PlaceAsync(0, 0, 0.25, 0.5);
        Assert.InRange(quarter.Width, half.Width / 2 - 20, half.Width / 2 + 20);
        Picture picture = await sample.App.Raw.PictureAsync(smallWidth: 200);
        Assert.True(picture.Png.Length > picture.Small.Length);
        Assert.Equal(0xFF, picture.Small[0]);
        Assert.Equal(0xD8, picture.Small[1]);
        await Ui.SetWindowAsync(900, 650);

        IReadOnlyList<ProcessInfo> processes = await sample.App.Raw.ProcessesAsync(collect: true, largeFrom: 1 << 20);
        ProcessInfo own = processes[0];
        Assert.Equal(sample.App.ProcessId, own.Id);
        Assert.Equal("AutomationSample", own.Name);
        Assert.True(own.Private > 0 && own.WorkingSet > 0);
        Assert.True(own.PrivateWorkingSet > 0);
        Assert.True(own.Threads > 1 && own.Handles > 0 && own.UserObjects > 0 && own.GdiObjects > 0);
        Assert.True(own.Managed > 0);
        Assert.All(own.Large, each => Assert.True(each.Committed >= 1 << 20 && each.Resident <= each.Committed));
    }

    [Fact]
    public async Task Basics_controls_values_waits_tooltips_and_negated_expectations()
    {
        await OnPageAsync("Basics");

        // Tooltips and error provider text.
        Assert.Equal("Says hello to the name written", (await Ui.DescribeAsync("greetButton")).Properties["tooltip"]);
        await Ui.SetAsync("nameBox", "");
        await Ui.ClickAsync("greetButton");
        Assert.Equal("Write a name first.", (await Ui.DescribeAsync("nameBox")).Properties["error"]);

        // Text and click.
        await Ui.SetAsync("nameBox", "Ana");
        await Ui.ClickAsync("greetButton");
        await Ui.Expect("resultLabel").ToSayAsync("Hello, Ana");
        await ExpectEventAsync("name: Ana");
        Assert.False((await Ui.DescribeAsync("nameBox")).Properties.ContainsKey("error"));

        // Check boxes and radio buttons.
        await Ui.CheckAsync("agreeCheck");
        Assert.True((await Ui.DescribeAsync("agreeCheck")).Checked);
        await ExpectEventAsync("agree clicked");
        await Ui.CheckAsync("largeRadio");
        await ExpectEventAsync("large: True");
        await Ui.UncheckAsync("agreeCheck");
        await Ui.Expect<CheckBox>("agreeCheck").ToBeUncheckedAsync();

        // Numbers, dates, ranges, masked box, progress and link.
        await Ui.SetAsync("numberBox", 42.5);
        await Ui.Expect<NumberBox>("numberBox").ToHaveValueAsync("42.5");
        await Ui.SetAsync("numberBox", 1000);
        await Ui.Expect<NumberBox>("numberBox").ToHaveValueAsync("100");
        Assert.Equal("100", await Ui.GetAsync("numberBox", "Value"));
        await Ui.SetAsync("datePicker", new DateTime(2026, 3, 14));
        await ExpectEventAsync("date: 2026-03-14");
        await Ui.SetAsync("calendar", "2026-05-01");
        await ExpectEventAsync("calendar: 2026-05-01");
        await Ui.SetAsync("slider", 7);
        await ExpectEventAsync("slider: 7");
        await Ui.SetAsync("hscroll", 30);
        await ExpectEventAsync("scroll: 30");
        await Ui.SetAsync("maskedBox", "14032026");
        Assert.Equal("40", await Ui.ValueAsync("progress"));
        await Ui.ClickAsync("helpLink");
        await ExpectEventAsync("help link");

        // Delayed controls, idle waits and refusals.
        await Ui.ClickAsync("showLaterButton");
        await Ui.ClickAsync("laterButton", TimeSpan.FromSeconds(5));
        await ExpectEventAsync("later");

        AutomationFailedException disabled = await Assert.ThrowsAsync<AutomationFailedException>(() =>
            Ui.ClickAsync("disabledButton", TimeSpan.FromMilliseconds(200))
        );
        Assert.Equal(ErrorCodes.NotReady, disabled.Code);
        Assert.Contains("disabled", disabled.Message);
        AutomationFailedException missing = await Assert.ThrowsAsync<AutomationFailedException>(() =>
            Ui.ClickAsync("noSuchButton", TimeSpan.FromMilliseconds(200))
        );
        Assert.Equal(ErrorCodes.NotFound, missing.Code);
        AutomationFailedException readOnly = await Assert.ThrowsAsync<AutomationFailedException>(() =>
            Ui.SetAsync("readOnlyBox", "changed", TimeSpan.FromMilliseconds(200))
        );
        Assert.Equal(ErrorCodes.NotSupported, readOnly.Code);
        Assert.Contains("\"readOnlyBox\" is read-only", readOnly.Message);
        Assert.Equal("fixed", await Ui.TextAsync("readOnlyBox"));
        AutomationFailedException disabledBox = await Assert.ThrowsAsync<AutomationFailedException>(() =>
            Ui.SetAsync("disabledBox", "on", TimeSpan.FromMilliseconds(200))
        );
        Assert.Contains("\"disabledBox\" is disabled", disabledBox.Message);
        Assert.Equal("off", await Ui.TextAsync("disabledBox"));

        await Ui.ClickAsync("busyButton");
        await Ui.WaitIdleAsync();
        await Ui.Expect("eventLog").ToShowAsync("busy done", TimeSpan.FromMilliseconds(1));

        // Negated expectations and check-state waits.
        await Ui.SetAsync("nameBox", "Ada");
        await Ui.Expect("nameBox").ToNotSayAsync("Bob");
        await Ui.Expect<TextBox>("nameBox").ToNotHaveValueAsync("Bob");
        await Ui.Expect("nameBox").ToNotShowAsync("Bob");
        AutomationFailedException held = await Assert.ThrowsAsync<AutomationFailedException>(() =>
            Ui.Expect<TextBox>("nameBox").ToNotHaveValueAsync("Ada", TimeSpan.FromMilliseconds(200))
        );
        Assert.Contains("not to be \"Ada\"", held.Message);
        AutomationFailedException missingNegated = await Assert.ThrowsAsync<AutomationFailedException>(() =>
            Ui.Expect("noSuchControl").ToNotShowAsync("x", TimeSpan.FromMilliseconds(200))
        );
        Assert.Contains("does not exist", missingNegated.Message);
        await Ui.Expect("noSuchControl").ToNotShowAsync("x", TimeSpan.FromMilliseconds(200), orGone: true);
        await Ui.Expect("nameBox").ToNotSayAsync("Bob", orGone: true);
        await Ui.Expect("noSuchControl").ToStayGoneAsync(TimeSpan.FromMilliseconds(300));
        AutomationFailedException shown = await Assert.ThrowsAsync<AutomationFailedException>(() =>
            Ui.Expect("nameBox").ToStayGoneAsync(TimeSpan.FromMilliseconds(300))
        );
        // The first remote Describe call may take more than 50 ms under load.
        Assert.Matches(@"to stay gone for 0\.3 s; it showed after \d+(?:\.\d)? s", shown.Message);

        // Focus by name and layout.
        await Ui.FocusAsync("nameBox");
        await Ui.ExpectFocusOnAsync("nameBox");
        AutomationFailedException elsewhere = await Assert.ThrowsAsync<AutomationFailedException>(() =>
            Ui.ExpectFocusOnAsync("agreeCheck", TimeSpan.FromMilliseconds(200))
        );
        Assert.Contains("Expected the focus to be on \"agreeCheck\"", elsewhere.Message);
        Assert.Contains("nameBox", elsewhere.Message);
        await Ui.Expect("nameBox").ToBeInsideAsync("basicsPage");
        await Ui.Expect("nameBox").ToNotOverlapAsync("agreeCheck");
        AutomationFailedException overlaps = await Assert.ThrowsAsync<AutomationFailedException>(() =>
            Ui.Expect("nameBox").ToNotOverlapAsync("basicsPage", TimeSpan.FromMilliseconds(200))
        );
        Assert.Contains("not to overlap basicsPage", overlaps.Message);
        await Assert.ThrowsAsync<AutomationFailedException>(() =>
            Ui.Expect("basicsPage").ToBeInsideAsync("nameBox", TimeSpan.FromMilliseconds(200))
        );
        await Ui.CheckAsync("agreeCheck");
        await Ui.Expect<CheckBox>("agreeCheck").ToBeCheckedAsync();
        await Assert.ThrowsAsync<AutomationFailedException>(() =>
            Ui.Expect<CheckBox>("agreeCheck").ToBeUncheckedAsync(TimeSpan.FromMilliseconds(200))
        );
        await Ui.UncheckAsync("agreeCheck");
        await Ui.Expect<CheckBox>("agreeCheck").ToBeUncheckedAsync();
    }

    [Fact]
    public async Task Lists_trees_grids_and_property_grids()
    {
        await OnPageAsync("Lists");
        await Ui.SelectAsync("colorCombo", "Green");
        await ExpectEventAsync("color chosen: Green");
        await Ui.Expect<ComboBox>("colorCombo").ToHaveSelectedItemAsync("Green");
        await Ui.Expect<ListBox>("fruitList").ToHaveItemAsync("Banana");
        await Ui.Expect<ListBox>("fruitList").ToNotHaveItemAsync("Durian");
        await Ui.Expect<ListBox>("fruitList").ToHaveItemCountAsync((await Ui.ItemsAsync("fruitList")).Count);
        AutomationFailedException missing = await Assert.ThrowsAsync<AutomationFailedException>(() =>
            Ui.Expect<ListBox>("fruitList").ToHaveItemAsync("Durian", TimeSpan.FromMilliseconds(300))
        );
        Assert.Contains("its items are", missing.Message);
        AutomationFailedException wrongKind = await Assert.ThrowsAsync<AutomationFailedException>(() =>
            Ui.Expect<CheckBox>("fruitList").ToBeCheckedAsync(TimeSpan.FromMilliseconds(300))
        );
        Assert.StartsWith("fruitList is not a CheckBox: it is a ListBox", wrongKind.Message);
        await Ui.SetAsync("cityCombo", "Lisbon");
        await Ui.Expect<ComboBox>("cityCombo").ToHaveValueAsync("Lisbon");
        await Ui.OpenAsync("fruitList", "Banana");
        await ExpectEventAsync("fruit opened: Banana");
        await Ui.CheckItemAsync("toppingList", "Olives");
        await ExpectEventAsync("topping Olives: Checked");
        Assert.True((await Ui.ItemsAsync("toppingList")).Single(item => item.Text == "Olives").Checked);

        // ListView.
        await Ui.OpenAsync("peopleView", "Luis");
        await ExpectEventAsync("person opened: Luis");
        await Ui.CheckItemAsync("peopleView", "key:marta");
        Assert.True((await Ui.ItemsAsync("peopleView")).Single(item => item.Key == "marta").Checked);
        GridData people = await Ui.GridAsync("peopleView");
        Assert.Equal(["Name", "Age"], people.Columns);
        Assert.Equal("45", people.Rows[1][1]);
        await Ui.SortAsync("peopleView", "Age");
        await ExpectEventAsync("people sorted by Age");
        await Ui.OpenMenuAsync("peopleView", "Ana");
        await Ui.MenuAsync("Remove");
        await ExpectEventAsync("removed: Ana");

        // TreeView.
        await Ui.SelectNodeAsync("unitTree", "Army/Brigade 1/Battalion B");
        await ExpectEventAsync(@"unit: Army\Brigade 1\Battalion B");
        await Ui.Expect<TreeView>("unitTree").ToHaveSelectedNodeAsync("Army/Brigade 1/Battalion B");
        await Ui.Expect<TreeView>("unitTree").ToHaveNodeAsync("Army/Brigade 1");
        NodeInfo army = (await Ui.NodesAsync("unitTree")).First();
        Assert.True(army.Expanded);
        Assert.Equal("Army/Brigade 1", army.Children[0].Path);
        await Ui.CollapseAsync("unitTree", "Army");
        Assert.False((await Ui.NodesAsync("unitTree")).First().Expanded);

        // DataGridView and SplitContainer.
        await OnPageAsync("Grid");
        GridData grid = await Ui.GridAsync("planGrid");
        Assert.Equal(["Name", "Done", "Priority", "Hours"], grid.Columns);
        Assert.Equal(3, grid.Rows.Count);
        await Ui.Expect<DataGrid>("planGrid").ToHaveRowCountAsync(3);
        await Ui.SetCellAsync("planGrid", 0, "Name", "Recon");
        await ExpectEventAsync("cell 0,Name: Recon");
        await Ui.Expect<DataGrid>("planGrid").ToHaveCellAsync(0, "Name", "Recon");
        await Ui.Expect<DataGrid>("planGrid").ToHaveRowAsync("Recon");
        await Ui.SetCellAsync("planGrid", 0, "Hours", "12");
        await ExpectEventAsync("cell 0,Hours: 12");
        await Ui.SetCellAsync("planGrid", 0, "Priority", "High");
        await ExpectEventAsync("cell 0,Priority: High");
        await Ui.SetCellAsync("planGrid", 2, "Done", "true");
        await ExpectEventAsync("cell 2,Done: True");
        await Ui.SelectAsync("planGrid", "Supply");
        Assert.Equal([1], (await Ui.GridAsync("planGrid")).SelectedRows);
        await Ui.OpenAsync("planGrid", "Patrol");
        await ExpectEventAsync("row opened: Patrol");
        await Ui.Expect("planGrid").ToShowAsync("Recon");
        await Ui.SetAsync("split", 300);
        Assert.Equal("300", await Ui.ValueAsync("split"));

        // PropertyGrid.
        await OnPageAsync("Properties");
        GridData properties = await Ui.GridAsync("settingsGrid");
        Assert.Equal(["Property", "Value", "Category"], properties.Columns);
        int units = properties.Rows.Select((row, index) => (row, index)).Single(each => each.row[0] == "Units").index;
        Assert.Equal("3", properties.Rows[units][1]);
        await Ui.SetCellAsync("settingsGrid", units, "Value", "7");
        await ExpectEventAsync("property Units: 7");
        await Ui.Expect("settingsGrid").ToShowAsync("Units 7");
    }

    [Fact]
    public async Task Menus_mouse_keyboard_focus_and_messages_mode()
    {
        await OnPageAsync("Basics");
        await Ui.MenuAsync("File/New");
        await ExpectEventAsync("File/New");
        await Ui.MenuAsync("File/Options/Dark");
        await ExpectEventAsync("Dark: True");
        await Ui.MenuAsync("Recent/Plan 7");
        await ExpectEventAsync("Recent/Plan 7");
        await Ui.MenuAsync("More/About");
        await ExpectEventAsync("About");
        await Ui.CheckAsync("pinButton");
        await ExpectEventAsync("Pin: True");
        await Ui.SelectAsync("zoomCombo", "200%");
        await ExpectEventAsync("Zoom: 200%");
        Assert.Empty((await Ui.FormsAsync()).Skip(1));

        // Keyboard, shortcuts and focus.
        await Ui.SetAsync("nameBox", "");
        await Ui.TypeAsync("nameBox", "Añá B");
        Assert.Equal("Añá B", await Ui.ValueAsync("nameBox"));
        await ExpectEventAsync("name: Añ");
        await ExpectEventAsync("name: Añá B");

        await Ui.KeysAsync("nameBox", "Ctrl+B");
        await ExpectEventAsync("name key: B, Control");
        await Ui.KeysAsync("nameBox", "Ctrl+N");
        await ExpectEventAsync("File/New");

        await Ui.UncheckAsync("agreeCheck");
        await Ui.FocusAsync("agreeCheck");
        Assert.EndsWith("agreeCheck", await Ui.FocusedAsync());
        await Ui.KeysAsync("Space");
        await Ui.Expect<CheckBox>("agreeCheck").ToBeCheckedAsync();
        await Ui.FocusAsync("nameBox");
        await Ui.SetAsync("nameBox", "");
        await Ui.TypeAsync("Focused");
        Assert.Equal("Focused", await Ui.ValueAsync("nameBox"));

        // Messages input mode.
        await sample.App.ConfigureAsync(new AutomationSettings(InputMode.Messages));
        try
        {
            await Ui.SetAsync("nameBox", "Eva");
            await ExpectEventAsync("name: Ev");
            await Ui.ClickAsync("greetButton");
            await Ui.Expect("resultLabel").ToSayAsync("Hello, Eva");
            await Ui.MenuAsync("More/About");
            await ExpectEventAsync("About");
        }
        finally
        {
            await sample.App.ConfigureAsync(new AutomationSettings(InputMode.Direct));
        }

        // Context menu and mouse coordinates.
        await OnPageAsync("Dialogs");
        await Ui.MenuAsync("areaMenu/Copy");
        await ExpectEventAsync("area menu opening");
        await ExpectEventAsync("Copy");
        await Ui.MouseAsync("menuArea", 10, 20);
        await ExpectEventAsync("area clicked at 10,20 Left");
        await Ui.ClickAsync("moreButton");
        await Ui.MenuAsync("Export");
        await ExpectEventAsync("Export");
    }

    [Fact]
    public async Task Drag_and_drop_within_and_between_windows()
    {
        await OnPageAsync("Dialogs");
        await Ui.DragAsync("menuArea", 10, 10, 120, 40);
        await ExpectEventAsync("area dragged from 10,10 to 120,40");

        await Ui.DropAsync("dropBox", new DropData(Files: [@"C:\plans\one.plan", @"C:\plans\two.plan"]));
        await ExpectEventAsync("dropped files: one.plan, two.plan");
        await Ui.DropAsync("dropBox", new DropData(Text: "Exercise 3"));
        await ExpectEventAsync("dropped text: Exercise 3");
        AutomationFailedException refused = await Assert.ThrowsAsync<AutomationFailedException>(() =>
            Ui.DropAsync("dropBox", new DropData(Formats: new Dictionary<string, string> { ["Other.Format"] = "x" }))
        );
        Assert.Contains("does not take this drop", refused.Message);
        await Assert.ThrowsAsync<AutomationFailedException>(() => Ui.DropAsync("menuArea", new DropData(Text: "nowhere")));

        await Ui.DragAsync("unitList", 20, 6, 20, 20, toTarget: "dropBox");
        await ExpectEventAsync("dropped unit: Alpha");
        await ExpectEventAsync("dragged Alpha: Move");
        await Ui.ClickAsync("sideButton");
        try
        {
            await Ui.DragAsync("unitList", 20, 6, 30, 30, toTarget: "sideDropBox");
            await ExpectEventAsync("side got Alpha");
        }
        finally
        {
            await Ui.KeysAsync("sideDropBox", "Esc");
        }
        await Ui.DragAsync("unitList", 20, 6, 10, 10, toTarget: "menuArea");
        await ExpectEventAsync("dragged Alpha: None");
    }

    [Fact]
    public async Task Dialogs_events_and_errors()
    {
        await OnPageAsync("Dialogs");

        // Message box.
        ActionResult asked = await Ui.ClickAsync("askButton");
        Assert.False(asked.Completed);
        Assert.Equal("Sample", asked.Dialog);
        DialogInfo box = Assert.Single(await Ui.DialogsAsync());
        Assert.Equal("Save the changes?", box.Text);
        Assert.Contains("No", box.Buttons);
        await Ui.AnswerAsync("No");
        await ExpectEventAsync("answer: No");
        await Ui.ExpectNoDialogAsync();
        await Ui.ClickAsync("askButton");
        DialogInfo answered = await Ui.AnswerDialogAsync("sam", "no");
        Assert.Equal("Save the changes?", answered.Text);
        await Ui.ExpectNoDialogAsync();
        AutomationFailedException none = await Assert.ThrowsAsync<AutomationFailedException>(() =>
            Ui.ExpectDialogAsync("Nothing", TimeSpan.FromMilliseconds(200))
        );
        Assert.Contains("Expected a dialog \"Nothing\" within 0.2 s; no dialog is open", none.Message);
        await Ui.ClickAsync("askButton");
        AutomationFailedException noButton = await Assert.ThrowsAsync<AutomationFailedException>(() =>
            Ui.AnswerDialogAsync("Sample", "Maybe")
        );
        Assert.Contains("has no button \"Maybe\"", noButton.Message);
        await Ui.AnswerDialogAsync();
        await Ui.ExpectNoDialogAsync();
        await Ui.ClickAsync("askButton");
        DialogInfo dismissed = Assert.Single(await Ui.DismissDialogsAsync(TimeSpan.FromMilliseconds(500)));
        Assert.Equal("Sample", dismissed.Title);
        await ExpectEventAsync("answer: Cancel");
        System.Drawing.Rectangle bounds = Check.NotNull(await Ui.ScreenBoundsAsync("askButton"));
        Assert.True(bounds is { Width: > 0, Height: > 0 });
        // Modal form and app events.
        List<AppEvent> heard = [];
        void Heard(AutomatedApp app, AppEvent happened)
        {
            lock (heard)
                heard.Add(happened);
        }
        sample.App.Happened += Heard;
        try
        {
            await Ui.ClickAsync("detailsButton");
            await Ui.ExpectDialogAsync("Details");
            await Ui.SetAsync("detailsForm/valueBox", "Seven");
            await Ui.ClickAsync("okButton");
            await ExpectEventAsync("details: OK Seven");
            await Ui.ExpectNoDialogAsync();
            await ExpectHeardAsync(heard, 1);

            await Ui.ClickAsync("detailsButton");
            await Ui.ExpectDialogAsync("Details");
            // The button says Discard; its role is Cancel.
            await Ui.AnswerDialogAsync("Details", "Cancel");
            await ExpectEventAsync("details: Cancel");
            await Ui.ExpectNoDialogAsync();
            await ExpectHeardAsync(heard, 2);
            Assert.Contains(await sample.App.Raw.EventsAsync(10), happened => happened.Text == "Details");
        }
        finally
        {
            sample.App.Happened -= Heard;
        }

        // Native Windows open file dialog.
        string file = Path.GetTempFileName();
        try
        {
            ActionResult opened = await Ui.ClickAsync("openFileButton");
            Assert.False(opened.Completed);
            await Ui.ChooseFileAsync(file, "Open a plan");
            await ExpectEventAsync($"opened file: OK {file}");
            await Ui.ExpectNoDialogAsync();
        }
        finally
        {
            File.Delete(file);
        }

        // Thrown and reported errors.
        AutomationFailedException thrown = await Assert.ThrowsAsync<AutomationFailedException>(() => Ui.ClickAsync("failButton"));
        Assert.Equal(ErrorCodes.AppError, thrown.Code);
        Assert.Contains("The fail button failed.", thrown.Message);
        await Ui.ClickAsync("reportButton");
        AutomationFailedException reported = await Assert.ThrowsAsync<AutomationFailedException>(() => Ui.ExpectNoErrorsAsync());
        Assert.Contains("Something went wrong on purpose.", reported.Message);
    }

    [Fact]
    public async Task Panel_calls_use_the_main_or_named_window_and_list_panels()
    {
        await OnPageAsync("Dialogs");
        await Ui.ClickAsync("secondWindowButton");
        await Ui.Expect("secondWindow").ToBeVisibleAsync();
        try
        {
            ISampleService service = sample.App.Service<ISampleService>("sample");

            // Without a window, the main window is used even when another is newer.
            await Ui.PanelAsync("Requests", PanelAction.Show);
            Assert.Equal("Requests shown in sampleForm", await service.LastEventAsync());

            // With a window, that window is used.
            await Ui.PanelAsync("Requests", PanelAction.Float, window: "secondWindow");
            Assert.Equal("Requests floated in secondWindow", await service.LastEventAsync());

            // Panels lists all windows or a named window.
            Assert.Equal(2, (await Ui.PanelsAsync()).Count);
            PanelInfo only = Assert.Single(await Ui.PanelsAsync("secondWindow"));
            Assert.StartsWith("secondWindow/", only.Path);
            Assert.Equal(["sampleForm"], (await Ui.PanelsAsync("sampleForm")).Select(panel => panel.Path.Split('/')[0]));

            // A window that is not open is not found.
            AutomationFailedException failure = await Assert.ThrowsAsync<AutomationFailedException>(() =>
                Ui.PanelAsync("Requests", PanelAction.Show, window: "noSuchWindow", timeout: TimeSpan.FromMilliseconds(200))
            );
            Assert.Contains("noSuchWindow", failure.Message);
        }
        finally
        {
            await Ui.KeysAsync("secondWindow", "Alt+F4");
            await Ui.Expect("secondWindow").ToBeGoneAsync(TimeSpan.FromSeconds(5));
        }
    }

    private static Task ExpectHeardAsync(List<AppEvent> heard, int times) =>
        Eventually(
            () =>
            {
                lock (heard)
                    return heard.Count(each => each.Kind == "dialog" && each.Text == "Details") == times
                        && heard.Count(each => each.Kind == "closed" && each.Text == "Details") == times;
            },
            () =>
            {
                lock (heard)
                    return string.Join(" | ", heard.Select(each => $"{each.Kind}: {each.Text}"));
            }
        );

    private static async Task Eventually(Func<bool> holds, Func<string> instead)
    {
        for (int i = 0; i < 100 && !holds(); i++)
            await Task.Delay(50);
        Assert.True(holds(), "Heard: " + instead());
    }

    protected static IEnumerable<ControlInfo> All(IEnumerable<ControlNode> nodes) =>
        nodes.SelectMany(node => All(node.Children).Prepend(node.Control));
}

[Collection(Net48SampleCollection.Name)]
public sealed class OnNetFramework(Net48Sample sample) : SampleTests(sample);

[Collection(NetSampleCollection.Name)]
public sealed class OnNet(NetSample sample) : SampleTests(sample)
{
    /// <summary>
    /// On .NET only: on .NET Framework a process that ends inside a window's message (Environment.Exit in a click) can
    /// end with 0xC000041D whatever its code.
    /// </summary>
    [Fact]
    public async Task An_action_that_ends_the_app_succeeds_and_one_that_fails_it_does_not()
    {
        string folder = Directory.CreateTempSubdirectory("unison-exits-").FullName;
        try
        {
            await using AutomationSession session = new(
                new SessionOptions
                {
                    ResultsFolder = folder,
                    ScreenshotSteps = false,
                    TreeSteps = false,
                }
            );

            // The last window closed from its menu, and a process that ends inside the click.
            AutomatedApp closes = await session.ThisComputer.LaunchAsync(Sample.Executable);
            Assert.True((await closes.Ui.MenuAsync("File/Exit")).Completed);
            await closes.ExpectExitAsync();
            AutomatedApp quits = await session.ThisComputer.LaunchAsync(Sample.Executable);
            await quits.Ui.SelectAsync("tabs", "Dialogs");
            Assert.True((await quits.Ui.ClickAsync("quitButton")).Completed);
            await quits.ExpectExitAsync();
            Assert.Contains(
                session.Timeline,
                entry =>
                    entry.Kind == TimelineKind.Action
                    && entry.Error is null
                    && entry.Text == $"Click quitButton → {quits.Name} exited with code 0"
            );

            // An exit code that says it failed is still a failure.
            AutomatedApp fails = await session.ThisComputer.LaunchAsync(Sample.Executable);
            await fails.Ui.SelectAsync("tabs", "Dialogs");
            AutomationFailedException failed = await Assert.ThrowsAsync<AutomationFailedException>(() =>
                fails.Ui.ClickAsync("exitCodeButton")
            );
            Assert.Equal(ErrorCodes.AppError, failed.Code);
            Assert.Equal($"{fails.Name} exited with code 3.", failed.Message);
            Assert.Contains(session.Timeline, entry => entry.Text == "Click exitCodeButton" && entry.Error == failed.Message);
        }
        finally
        {
            try
            {
                Directory.Delete(folder, true);
            }
            catch (IOException)
            {
                // Left in the temporary folder.
            }
        }
    }

    [Fact]
    public async Task Session_reports_evidence_step_trees_cursor_and_clipboard()
    {
        await OnPageAsync("Basics");

        // Clipboard.
        using (await UserClipboard.SaveAsync())
        {
            await Ui.SetClipboardAsync("copied text");
            Assert.Equal("copied text", await Ui.ClipboardAsync());
        }

        // Own cursor and caption excluded from screenshots.
        AutomationSettings shown = await Sample.App.ConfigureAsync(new AutomationSettings(Pace: 0.2));
        try
        {
            Assert.Equal(0.2, shown.Pace);
            await Sample.App.Raw.CaptionAsync("Greeting Ana");
            await Ui.SetAsync("nameBox", "Ana");
            await Ui.ClickAsync("greetButton");
            await Ui.Expect("resultLabel").ToSayAsync("Hello, Ana");
            byte[] window = await Ui.ScreenshotAsync();
            Assert.Equal(0x89, window[0]);
            Assert.DoesNotContain(await Sample.App.Raw.EventsAsync(), happened => happened.Kind == "opened" && happened.Text.Length == 0);
        }
        finally
        {
            await Sample.App.Raw.CaptionAsync(null);
            await Sample.App.ConfigureAsync(new AutomationSettings(Pace: 0));
        }

        // Session report, failure artifacts, evidence, charts, skipped tests, service calls and step trees.
        string reportFolder = Path.Combine(Path.GetTempPath(), "unison-report-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using (
                AutomationSession session = new(
                    new SessionOptions
                    {
                        ResultsFolder = reportFolder,
                        Title = "Sample checks",
                        Speed = RunSpeed.Full,
                    }
                )
            )
            {
                AutomatedApp app = await session.ThisComputer.AttachAsync(Sample.App.Port, "Sample");
                await session.TestAsync(
                    "Greets by name",
                    async () =>
                    {
                        await session.StepAsync("Write a name");
                        await app.Ui.SelectAsync("tabs", "Basics");
                        await app.Ui.SetAsync("nameBox", "Tree");
                        await session.StepAsync("Greet");
                        await app.Ui.ClickAsync("greetButton");
                        await app.Ui.Expect("resultLabel").ToSayAsync("Hello, Tree");
                    }
                );
                await session.TestAsync(
                    "Measures",
                    async () =>
                    {
                        await session.StepAsync("Count the events");
                        int count = await app.Service<ISampleService>("sample").EventCountAsync();
                        session.Attach(
                            "count.txt",
                            count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            "The events counted"
                        );
                        session.Chart(
                            "memory",
                            "Memory (MB)",
                            ["Sample", "Private", "Working set"],
                            [
                                [1, 40, 60],
                                [2, 42, 61],
                                [3, 41, double.NaN],
                            ]
                        );
                    }
                );
                await session.TestAsync("Needs a tool", () => Task.Run(() => session.Skip("The tool is not installed.")));
                await Assert.ThrowsAsync<AutomationFailedException>(() =>
                    session.TestAsync(
                        "Fails on a control that is not there",
                        async () =>
                        {
                            await session.StepAsync("Click nothing");
                            await app.Ui.ClickAsync("noSuchButton", TimeSpan.FromMilliseconds(200));
                        }
                    )
                );

                Assert.True(session.Tests[0].Passed);
                Assert.Contains(session.Tests[0].Entries, entry => entry.Kind == TimelineKind.Action && entry.Text == "Click greetButton");
                Assert.Contains(
                    session.Tests[1].Entries,
                    entry => entry.Kind == TimelineKind.Action && entry.Text == "sample.EventCount" && entry.DurationMs is not null
                );
                Assert.Contains(session.Tests[1].Entries, entry => entry.Kind == TimelineKind.Chart && entry.File == "memory.csv");
                Assert.True(session.Tests[2].Skipped);
                Assert.False(session.Tests[2].Failed);
                Assert.Equal("Skipped", session.Tests[2].Outcome);
                Assert.False(session.Tests[3].Passed);
                Assert.Contains("noSuchButton", session.Tests[3].Error);
            }

            string run = Assert.Single(Directory.GetDirectories(reportFolder));
            string report = File.ReadAllText(Path.Combine(run, "report.html"));
            Assert.Contains("<title>Sample checks</title>", report);
            Assert.Contains("Greets by name", report);
            Assert.Contains("Write a name", report);
            Assert.Contains("2 passed", report);
            Assert.Contains("1 failed", report);
            Assert.Contains("1 not applicable", report);
            Assert.Contains("The tool is not installed.", report);
            Assert.Contains("<polyline", report);
            Assert.Contains("count.txt", report);
            Assert.Contains("data:image/jpeg;base64,", report);
            Assert.True(File.Exists(Path.Combine(run, "results.json")));

            string greetsDir = Assert.Single(Directory.GetDirectories(run, "01-*"));
            string firstTree = Path.Combine(greetsDir, StepTrees.FileName("step-01", "sample"));
            Assert.True(File.Exists(Path.Combine(greetsDir, "step-01-sample.png")));
            Assert.True(File.Exists(Path.Combine(greetsDir, StepTrees.FileName("step-02", "sample"))));
            Assert.StartsWith(StepTrees.PrefixOf(1), Path.GetFileName(firstTree));
            Assert.Equal("sample", StepTrees.AppOf(firstTree));
            IReadOnlyList<ControlNode> windows;
            using (FileStream file = File.OpenRead(firstTree))
                windows = StepTrees.Read(file);
            ControlInfo name = Assert.Single(All(windows), control => control.Name == "nameBox");
            Assert.Equal("Tree", name.Text);
            Assert.Equal(0x1F, File.ReadAllBytes(firstTree)[0]);

            string measuredDir = Assert.Single(Directory.GetDirectories(run, "02-*"));
            Assert.True(File.Exists(Path.Combine(measuredDir, "count.txt")));
            Assert.StartsWith("Sample,Private,Working set", File.ReadAllText(Path.Combine(measuredDir, "memory.csv")));

            string failedDir = Assert.Single(Directory.GetDirectories(run, "04-*"));
            Assert.True(File.Exists(Path.Combine(failedDir, "failure-sample.png")));
            Assert.Contains("Thread", File.ReadAllText(Path.Combine(failedDir, "stacks-sample.txt")));
        }
        finally
        {
            if (Directory.Exists(reportFolder))
                Directory.Delete(reportFolder, true);
        }
    }

    [Fact]
    public async Task Goes_at_the_speed_its_file_says_from_the_next_action()
    {
        await OnPageAsync("Basics");
        string folder = Path.Combine(Path.GetTempPath(), "unison-speed-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, "speed.txt");
        File.WriteAllText(file, "full");
        Pace watchable = Pace.Of(RunSpeed.Watchable);
        try
        {
            SessionOptions options = new()
            {
                ResultsFolder = folder,
                Speed = RunSpeed.Full,
                SpeedFile = file,
                ScreenshotSteps = false,
                TreeSteps = false,
            };
            await using AutomationSession session = new(options);
            AutomatedApp app = await session.ThisComputer.AttachAsync(Sample.App.Port, "Sample");

            Stopwatch clock = Stopwatch.StartNew();
            await app.Ui.ClickAsync("greetButton");
            Assert.True(clock.ElapsedMilliseconds < watchable.HoldMs, $"At full speed a click took {clock.ElapsedMilliseconds} ms.");
            Assert.Equal(0, (await app.ConfigureAsync(new AutomationSettings())).Pace);

            File.WriteAllText(file, "watchable");
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(2));
            clock.Restart();
            await app.Ui.SetAsync("nameBox", "Ann");
            long typed = clock.ElapsedMilliseconds;
            Assert.Equal(RunSpeed.Watchable, session.Speed);
            Assert.Equal(1, (await app.ConfigureAsync(new AutomationSettings())).Pace);
            Assert.True(typed >= watchable.HoldMs + (3 * watchable.KeyMs) + watchable.AfterActionMs, $"Typing took {typed} ms.");
            Assert.Equal("Ann", await app.Ui.ValueAsync("nameBox"));

            clock.Restart();
            await app.Ui.ClickAsync("greetButton");
            Assert.True(
                clock.ElapsedMilliseconds >= (watchable.GlideMs * 0.35) + watchable.HoldMs,
                $"A click took {clock.ElapsedMilliseconds} ms."
            );
            await app.Ui.Expect("resultLabel").ToSayAsync("Hello, Ann");
            Assert.Contains(session.Timeline, entry => entry.Text == "Speed: Watchable");
        }
        finally
        {
            await Sample.App.ConfigureAsync(new AutomationSettings(Pace: 0));
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public async Task Counts_errors_per_test_detaches_and_kills_across_sessions()
    {
        string folder = Path.Combine(Path.GetTempPath(), "unison-errors-" + Guid.NewGuid().ToString("N"));
        int id = 0;
        try
        {
            await using (
                AutomationSession first = new(
                    new SessionOptions
                    {
                        ResultsFolder = folder,
                        ScreenshotSteps = false,
                        TreeSteps = false,
                    }
                )
            )
            {
                AutomatedApp app = await first.ThisComputer.LaunchAsync(Sample.Executable);
                id = app.ProcessId;
                Assert.True(File.Exists(Path.Combine(first.ResultsFolder, "apps", $"AutomationSample-{id}.log")));

                await app.Ui.SelectAsync("tabs", "Dialogs");
                await app.Ui.ClickAsync("reportButton");
                IReadOnlyList<ErrorInfo> reported = await app.Ui.ErrorsAsync();
                ErrorInfo firstError = Assert.Single(reported);
                Assert.Equal(1, firstError.Number);
                Assert.Equal(TimeSpan.Zero, firstError.Time.Offset);
                Assert.True(DateTimeOffset.UtcNow - firstError.Time < TimeSpan.FromMinutes(1));
                await app.Ui.ClickAsync("reportButton");
                Assert.Equal(2, Assert.Single(await app.Ui.ErrorsAsync(1)).Number);

                // The first test takes what happened since the app started.
                AutomationFailedException firstTest = null!;
                await first.TestAsync(
                    "First",
                    async () => firstTest = await Assert.ThrowsAsync<AutomationFailedException>(() => app.Ui.ExpectNoErrorsAsync())
                );
                Assert.Equal(2, Occurrences(firstTest));

                // Later tests inherit only what is reported after they began.
                AutomationFailedException secondTest = null!;
                await first.TestAsync(
                    "Second",
                    async () =>
                    {
                        await app.Ui.ExpectNoErrorsAsync();
                        await app.Ui.ClickAsync("reportButton");
                        secondTest = await Assert.ThrowsAsync<AutomationFailedException>(() => app.Ui.ExpectNoErrorsAsync());
                    }
                );
                Assert.Equal(1, Occurrences(secondTest));
                await first.TestAsync("Third", () => app.Ui.ExpectNoErrorsAsync());

                // Outside a test, everything since the app started.
                Assert.Equal(3, Occurrences(await Assert.ThrowsAsync<AutomationFailedException>(() => app.Ui.ExpectNoErrorsAsync())));

                // Detach leaves the app running for another session to attach and kill.
                await app.DetachAsync();
                Assert.Empty(first.Apps);
            }

            using Process process = Process.GetProcessById(id);
            Assert.False(process.HasExited);
            await using AutomationSession second = new(new SessionOptions { ResultsFolder = folder });
            RunningApp running = Assert.Single(await second.ThisComputer.AppsAsync("AutomationSample"), each => each.ProcessId == id);
            AutomatedApp again = await second.ThisComputer.AttachAsync(running);
            await again.KillAsync();
            Assert.True(process.WaitForExit(10000));
            Assert.Empty(second.Apps);
            id = 0;
        }
        finally
        {
            if (id > 0)
            {
                try
                {
                    using Process left = Process.GetProcessById(id);
                    if (!left.HasExited)
                        left.Kill();
                }
                catch (ArgumentException)
                {
                    // Gone already.
                }
            }
            if (Directory.Exists(folder))
                Directory.Delete(folder, true);
        }

        static int Occurrences(Exception reported) => reported.Message.Split("Something went wrong on purpose.").Length - 1;
    }
}
