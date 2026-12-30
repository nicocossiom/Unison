using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AutomationSampleAvalonia;
using Unison.Driver;
using Unison.Driver.Controls;
using Unison.Protocol;
using SkiaSharp;
using StreamJsonRpc;
using Xunit;

namespace Unison.Avalonia.Tests;

/// <summary>
/// Every kind of standard Avalonia control in the sample, driven through its endpoint by the real driver, against the
/// sample built for .NET 10.
/// </summary>
[Collection(NetSampleCollection.Name)]
public sealed class NetSampleTests(NetSample sample)
{
    private static bool Unattended => Environment.GetEnvironmentVariable("UNISON_UNATTENDED") == "1";

    [Fact]
    public async Task Shared_video_surface_has_visible_pixels()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var id = Guid.NewGuid();
        var size = await Raw.CaptureSurfaceAsync(id, 0, false);
        int bytes = checked(size.Width * size.Height * 4);
        using var buffer = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateNew("Unison.Video." + id.ToString("N"), bytes);
        Assert.Equal(size, await Raw.CaptureSurfaceAsync(id, bytes, false));
        using var view = buffer.CreateViewAccessor();
        byte[] pixels = new byte[bytes];
        Assert.Equal(bytes, view.ReadArray(0, pixels, 0, bytes));
        Assert.True(pixels.AsSpan().IndexOfAnyExcept((byte)0, (byte)255) >= 0);
    }

    [Fact]
    public async Task App_video_frame_decodes_at_its_advertised_size()
    {
        VideoFrame frame = await Raw.VideoFrameAsync();
        using SKBitmap picture = SKBitmap.Decode(frame.Jpeg);
        Assert.Equal(frame.Width, picture.Width);
        Assert.Equal(frame.Height, picture.Height);
        Assert.InRange(frame.Width, 1, 1280);
    }

    private AppUi Ui => sample.App.Ui;

    private IUiAutomation Raw => sample.App.Raw;

    /// <summary>Closes what an earlier test may have left open and brings a tab of the sample to the front.</summary>
    private async Task OnPageAsync(string tab)
    {
        await Raw.SettingsAsync(new AutomationSettings(InputMode.Direct, 0));
        await Ui.DismissAsync();
        await Ui.ExpectNoDialogAsync();
        await Ui.SelectAsync("tabs", tab);
        await Ui.WaitIdleAsync();
    }

    private Task ExpectEventAsync(string text) => Ui.Expect("eventLog").ToShowAsync(text);

    private async Task InModeAsync(InputMode mode, Func<Task> body)
    {
        await Raw.SettingsAsync(new AutomationSettings(mode));
        try
        {
            await body();
        }
        finally
        {
            await Raw.SettingsAsync(new AutomationSettings(InputMode.Direct));
        }
    }

    private async Task<string> UiStateAsync(string target = "sampleWindow") =>
        (await Ui.DescribeAsync(target)).Properties.TryGetValue("automationUi", out string? state) ? state : "";

    private async Task ExpectUiStateAsync(Func<string, bool> holds, string what)
    {
        string state = "";
        for (int i = 0; i < 100; i++)
        {
            state = await UiStateAsync();
            if (holds(state))
                return;
            await Task.Delay(50);
        }
        Assert.Fail($"The automation UI should be {what}; it is \"{state}\".");
    }

    private static int AccentPixels(byte[] png)
    {
        using SKBitmap bitmap = SKBitmap.Decode(png);
        int count = 0;
        for (int y = 0; y < bitmap.Height; y++)
        {
            for (int x = 0; x < bitmap.Width; x++)
            {
                SKColor color = bitmap.GetPixel(x, y);
                if (color.Red == 0xDF && color.Green == 0 && color.Blue == 0x24)
                    count++;
            }
        }
        return count;
    }

    /// <summary>Fails unless the call is refused as not supported, through the driver or the raw endpoint.</summary>
    private static async Task ExpectNotSupportedAsync(Func<Task> call)
    {
        Exception refused = await Assert.ThrowsAnyAsync<Exception>(call);
        Assert.True(
            refused
                is AutomationFailedException { Code: ErrorCodes.NotSupported }
                    or RemoteInvocationException { ErrorCode: ErrorCodes.NotSupported },
            $"Expected a refusal as not supported, got {refused.GetType().Name}: {refused.Message}"
        );
        Assert.False(string.IsNullOrWhiteSpace(refused.Message));
    }

    [Fact]
    public async Task App_identity_discovery_services_properties_diagnostics_and_unsupported_calls()
    {
        EndpointInfo info = sample.App.Info;
        Assert.Equal("AutomationSample.Avalonia", info.App);
        Assert.Contains("sample", info.Services);
        Assert.Contains(".NET 10", info.Framework);

        await OnPageAsync("Basics");
        await Ui.SetAsync("nameBox", "Service");
        await Ui.ClickAsync("greetButton");
        ISampleService service = sample.App.Service<ISampleService>("sample");
        Assert.True(await service.EventCountAsync() > 0);
        Assert.Equal("name: Service", await service.LastEventAsync());

        ControlInfo greet = await Ui.DescribeAsync("greetButton");
        Assert.Equal("Button", greet.Type);
        Assert.Equal("Greet", greet.Text);
        Assert.Contains("invoke", greet.Capabilities);
        Assert.Equal("Says hello", greet.Properties["tooltip"]);
        Assert.NotNull(greet.Screen);
        Assert.Contains("range", (await Ui.DescribeAsync("slider")).Capabilities);
        Assert.Contains("toggle", (await Ui.DescribeAsync("agreeCheck")).Capabilities);
        Assert.Contains("greetButton", (await Ui.TreeAsync("textRow")).Single().Children.Select(child => child.Control.Name));
        IReadOnlyList<ControlNode> visual = await Ui.TreeAsync("visual:greetButton");
        Assert.NotEmpty(visual.Single().Children);

        Assert.Equal("greetButton", (await Ui.DescribeAsync("textRow/text=Greet")).Name);
        Assert.Equal("greetButton", (await Ui.DescribeAsync("textRow/type=Button#1")).Name);
        Assert.Equal("greetButton", (await Ui.DescribeAsync("@Greet the person")).Name);
        Assert.Equal("helpLink", (await Ui.DescribeAsync("text*=the help")).Name);
        Assert.False(await Ui.ExistsAsync("noSuchControl"));

        Assert.Equal("Greet", await Ui.GetAsync("greetButton", "Content"));
        Assert.Equal("100", await Ui.GetAsync("numberBox", "Maximum"));
        AutomationFailedException bad = await Assert.ThrowsAsync<AutomationFailedException>(() => Ui.GetAsync("greetButton", "NoSuch"));
        Assert.Equal(ErrorCodes.BadArgument, bad.Code);

        UiLoad load = await Raw.UiLoadAsync(300);
        Assert.True(load.Samples > 0);
        IReadOnlyList<ProcessInfo> processes = await Raw.ProcessesAsync();
        Assert.Equal(sample.App.Info.ProcessId, processes[0].Id);
        Assert.True(processes[0].Managed > 0);
        await Ui.WaitIdleAsync();
        await Ui.ExpectNoErrorsAsync();

        await ExpectNotSupportedAsync(() => Ui.PanelsAsync());
        await ExpectNotSupportedAsync(() => Raw.EmulateDpiAsync(144));
    }

    [Fact]
    public async Task Basics_controls_buttons_checks_values_waits_and_expectations()
    {
        await OnPageAsync("Basics");

        // Text and click.
        await Ui.SetAsync("nameBox", "Ana");
        await Ui.ClickAsync("greetButton");
        await Ui.Expect("resultLabel").ToSayAsync("Hello, Ana");
        await ExpectEventAsync("name: Ana");

        // All button types.
        await Ui.ClickAsync("repeatButton");
        await ExpectEventAsync("repeat");
        await Ui.ClickAsync("helpLink");
        await ExpectEventAsync("help link");
        await Ui.ClickAsync("splitButton");
        await ExpectEventAsync("split");
        await Ui.ClickAsync("dropButton");
        await ExpectEventAsync("drop");

        // Check boxes, radio buttons, toggle button and toggle switch.
        await Ui.CheckAsync("agreeCheck");
        Assert.True((await Ui.DescribeAsync("agreeCheck")).Checked);
        await ExpectEventAsync("agree: True");
        await Ui.UncheckAsync("agreeCheck");
        await Ui.Expect<CheckBox>("agreeCheck").ToBeUncheckedAsync();
        await Ui.CheckAsync("largeRadio");
        await ExpectEventAsync("large: True");
        Assert.False((await Ui.DescribeAsync("smallRadio")).Checked);
        await Ui.CheckAsync("smallRadio");
        await Ui.CheckAsync("toggleButton");
        await ExpectEventAsync("toggle: True");
        await Ui.UncheckAsync("toggleButton");
        await Ui.CheckAsync("toggleSwitch");
        await ExpectEventAsync("switch: True");
        await Ui.UncheckAsync("toggleSwitch");

        // Numbers, ranges, progress, dates, time and auto-complete.
        await Ui.SetAsync("numberBox", 42.5);
        await Ui.Expect<NumberBox>("numberBox").ToHaveValueAsync("42.5");
        await Ui.SetAsync("numberBox", 1000);
        await Ui.Expect<NumberBox>("numberBox").ToHaveValueAsync("100");
        await Ui.SetAsync("slider", 7);
        await ExpectEventAsync("slider: 7");
        Assert.Equal("40", await Ui.ValueAsync("progress"));
        await ExpectNotSupportedAsync(() => Ui.SetAsync("progress", 10));
        await Ui.SetAsync("datePicker", new DateTime(2026, 3, 14));
        await ExpectEventAsync("date: 2026-03-14");
        await Ui.SetAsync("calendarPicker", "2026-05-01");
        await ExpectEventAsync("calendar: 2026-05-01");
        await Ui.SetAsync("timePicker", "13:45:00");
        await Ui.Expect<DatePicker>("timePicker").ToHaveValueAsync("13:45:00");
        await Ui.SetAsync("autoComplete", "Bravo");
        await Ui.Expect<TextBox>("autoComplete").ToHaveValueAsync("Bravo");
        Assert.Contains("Charlie", (await Ui.ItemsAsync("autoComplete")).Select(item => item.Text));
        await Ui.SelectAsync("autoComplete", "Delta");
        await Ui.Expect<TextBox>("autoComplete").ToHaveValueAsync("Delta");

        // Delayed controls and refusals.
        await Ui.ClickAsync("showLaterButton");
        await Ui.ClickAsync("laterButton", TimeSpan.FromSeconds(5));
        await ExpectEventAsync("later");

        AutomationFailedException disabled = await Assert.ThrowsAsync<AutomationFailedException>(() =>
            Ui.ClickAsync("disabledButton", TimeSpan.FromMilliseconds(200))
        );
        Assert.Equal(ErrorCodes.NotReady, disabled.Code);
        Assert.Contains("disabled", disabled.Message);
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
        AutomationFailedException hidden = await Assert.ThrowsAsync<AutomationFailedException>(() =>
            Ui.ClickAsync("hiddenButton", TimeSpan.FromMilliseconds(200))
        );
        Assert.Equal(ErrorCodes.NotReady, hidden.Code);
        AutomationFailedException missing = await Assert.ThrowsAsync<AutomationFailedException>(() =>
            Ui.ClickAsync("noSuchButton", TimeSpan.FromMilliseconds(200))
        );
        Assert.Equal(ErrorCodes.NotFound, missing.Code);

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
        await Ui.CheckAsync("agreeCheck");
        await Ui.Expect<CheckBox>("agreeCheck").ToBeCheckedAsync();
        await Assert.ThrowsAsync<AutomationFailedException>(() =>
            Ui.Expect<CheckBox>("agreeCheck").ToBeUncheckedAsync(TimeSpan.FromMilliseconds(200))
        );
        await Ui.UncheckAsync("agreeCheck");
        await Ui.Expect<CheckBox>("agreeCheck").ToBeUncheckedAsync();
    }

    [Fact]
    public async Task Lists_trees_tabs_grid_menus_and_layout()
    {
        // Menus and dynamic menus.
        await OnPageAsync("Basics");
        await Ui.MenuAsync("File/New");
        await ExpectEventAsync("File/New");
        await Ui.MenuAsync("File/Options/Dark");
        await ExpectEventAsync("Dark: True");
        await Ui.MenuAsync("Recent/Plan 7");
        await ExpectEventAsync("Recent/Plan 7");
        await Ui.WaitIdleAsync();
        Assert.False(bool.Parse(await Ui.GetAsync("fileMenu", "IsSubMenuOpen") ?? "true"));

        // ComboBox, ListBox, check list, TreeView and context menus.
        await OnPageAsync("Lists");
        Assert.Equal(["Red", "Green", "Blue"], (await Ui.ItemsAsync("comboBox")).Select(item => item.Text));
        await Ui.SelectAsync("comboBox", "Green");
        await ExpectEventAsync("combo: Green");
        await Ui.ExpandAsync("comboBox");
        Assert.Equal("true", (await Ui.DescribeAsync("comboBox")).Properties["expanded"]);
        await Ui.SelectAsync("comboBox", "#3");
        await ExpectEventAsync("combo: Blue");
        await Ui.CollapseAsync("comboBox");

        await Ui.SelectAsync("listBox", "Item 20");
        await ExpectEventAsync("list: Item 20");
        await Ui.OpenAsync("listBox", "Item 3");
        await ExpectEventAsync("opened: Item 3");
        await Ui.CheckItemAsync("checkList", "Two");
        await ExpectEventAsync("check Two: True");
        Assert.True((await Ui.ItemsAsync("checkList")).Single(item => item.Text == "Two").Checked);
        await Ui.CheckItemAsync("checkList", "Two", false);
        AutomationFailedException none = await Assert.ThrowsAsync<AutomationFailedException>(() =>
            Ui.SelectAsync("listBox", "No such item", TimeSpan.FromMilliseconds(200))
        );
        Assert.Equal(ErrorCodes.NotFound, none.Code);

        await Ui.CollapseAsync("unitTree", "Alpha");
        await Ui.SelectNodeAsync("unitTree", "Alpha/Alpha two/Deep");
        await ExpectEventAsync("tree: Deep");
        IReadOnlyList<NodeInfo> nodes = await Ui.NodesAsync("unitTree");
        NodeInfo alpha = nodes.Single(node => node.Text == "Alpha");
        Assert.True(alpha.Expanded);
        Assert.True(alpha.Children.Single(node => node.Text == "Alpha two").Children.Single().Selected);
        Assert.Equal("Alpha/Alpha two/Deep", (await Ui.DescribeAsync("unitTree")).Properties["selected"]);
        await Ui.CollapseAsync("unitTree", "Alpha");
        Assert.False((await Ui.NodesAsync("unitTree")).Single(node => node.Text == "Alpha").Expanded);

        await Ui.OpenMenuAsync("contextArea");
        await Ui.MenuAsync("Paste");
        await ExpectEventAsync("context: Paste");
        await Ui.SelectAsync("listBox", "Item 2");
        await Ui.OpenMenuAsync("listBox", "Item 2");
        await Ui.MenuAsync("Copy item");
        await ExpectEventAsync("copied: Item 2");
        await Ui.MenuAsync("contextMenu/Paste");
        Assert.Equal("context: Paste", await sample.App.Service<ISampleService>("sample").LastEventAsync());

        // Tabs and DataGrid.
        await OnPageAsync("Grid");
        await ExpectEventAsync("tabs: Grid");
        Assert.Contains("Layout", (await Ui.ItemsAsync("tabs")).Select(item => item.Text));
        GridData grid = await Ui.GridAsync("planGrid");
        Assert.Equal(["Name", "Quantity", "Active"], grid.Columns);
        Assert.Equal(3, grid.Rows.Count);
        await Ui.SetCellAsync("planGrid", 1, "Quantity", "9");
        await Ui.Expect("planGrid").ToShowAsync("9");
        await ExpectEventAsync("cell: Quantity");
        await Ui.SelectRowAsync("planGrid", 2);
        Assert.Equal([2], (await Ui.GridAsync("planGrid")).SelectedRows);
        await Ui.SortAsync("planGrid", "Name");
        Assert.Equal(["Alpha", "Bravo", "Charlie"], (await Ui.GridAsync("planGrid")).Rows.Select(row => row[0]));
        await Ui.SortAsync("planGrid", "Name", descending: true);
        Assert.Equal("Charlie", (await Ui.GridAsync("planGrid")).Rows[0][0]);

        // Layout: Expander, SplitView and ScrollViewer.
        await OnPageAsync("Layout");
        await Ui.ExpandAsync("expander");
        await ExpectEventAsync("expanded");
        await Ui.Expect("expanderText").ToBeVisibleAsync();
        await Ui.CollapseAsync("expander");
        await ExpectEventAsync("collapsed");
        await Ui.ExpandAsync("splitView");
        await ExpectEventAsync("pane opened");
        await Ui.CollapseAsync("splitView");
        await ExpectEventAsync("pane closed");
        await Ui.SetAsync("scroller", 200);
        await ExpectEventAsync("scroll: 200");
        await Ui.SetAsync("scroller", "0,0");
    }

    [Fact]
    public async Task Dialogs_and_window_events()
    {
        await OnPageAsync("Dialogs");

        // Message dialog.
        ActionResult opened = await Ui.ClickAsync("messageButton");
        Assert.False(opened.Completed);
        Assert.Equal("Confirm", opened.Dialog);
        await Ui.ExpectDialogAsync("Confirm");
        DialogInfo dialog = (await Ui.DialogsAsync()).Single();
        Assert.Contains("Delete the plan?", dialog.Text);
        Assert.Equal(["Yes", "No"], dialog.Buttons);
        await Ui.AnswerAsync("Yes", "Confirm");
        await Ui.ExpectNoDialogAsync();
        await ExpectEventAsync("answer: Yes");

        // Form dialog and dismiss.
        await Ui.ClickAsync("formButton");
        await Ui.SetAsync("detailBox", "Kept");
        await Ui.ClickAsync("detailOk");
        await Ui.ExpectNoDialogAsync();
        await ExpectEventAsync("details: Kept");
        await Ui.ClickAsync("messageButton");
        await Ui.ExpectDialogAsync();
        Assert.Equal(1, await Ui.DismissAsync());
        await Ui.ExpectNoDialogAsync();
        await ExpectEventAsync("answer: closed");

        // Tool window open/close events.
        List<AppEvent> seen = [];
        void Seen(AutomatedApp _, AppEvent happened)
        {
            lock (seen)
                seen.Add(happened);
        }
        sample.App.Happened += Seen;
        try
        {
            await Ui.ClickAsync("toolWindowButton");
            await Ui.Expect("toolText").ToBeVisibleAsync();
            Assert.Contains("toolWindow", (await Ui.FormsAsync()).Select(form => form.Name));
            for (int i = 0; i < 60 && !Has("opened", "Tool"); i++)
                await Task.Delay(50);
            Assert.True(Has("opened", "Tool"));
            await Ui.ClickAsync("toolCloseButton");
            for (int i = 0; i < 60 && !Has("closed", "Tool"); i++)
                await Task.Delay(50);
            Assert.True(Has("closed", "Tool"));
        }
        finally
        {
            sample.App.Happened -= Seen;
        }

        bool Has(string kind, string text)
        {
            lock (seen)
                return seen.Any(each => each.Kind == kind && each.Text == text);
        }
    }

    [Fact]
    public async Task Keyboard_focus_mouse_drag_drop_and_messages_mode()
    {
        await OnPageAsync("Input");

        // Keyboard and focus.
        await Ui.SetAsync("keyBox", "");
        await Ui.TypeAsync("keyBox", "Abc 1");
        await Ui.Expect<TextBox>("keyBox").ToHaveValueAsync("Abc 1");
        await ExpectEventAsync("key: Shift+A");
        await Ui.KeysAsync("keyBox", "Ctrl+A Delete");
        await Ui.Expect<TextBox>("keyBox").ToHaveValueAsync("");
        await Ui.KeysAsync("keyBox", "Ctrl+K");
        await ExpectEventAsync("shortcut: Ctrl+K");
        await Ui.FocusAsync("keyBox");
        Assert.Contains("keyBox", await Ui.FocusedAsync());
        await Raw.WaitAsync(new WaitCondition("keyBox", WaitState.Focused));

        // Mouse clicks, double click, wheel and drag.
        await Ui.MouseAsync("mouseArea", 20, 30);
        await ExpectEventAsync("press: LeftButtonPressed x1 at 20,30");
        await Ui.MouseAsync("mouseArea", 40, 50, MouseAction.Click, MouseButton.Right);
        await ExpectEventAsync("press: RightButtonPressed x1 at 40,50");
        await Ui.MouseAsync("mouseArea", 60, 70, MouseAction.DoubleClick);
        await ExpectEventAsync("press: LeftButtonPressed x2 at 60,70");
        await Ui.MouseAsync("mouseArea", 60, 70, MouseAction.WheelDown);
        await ExpectEventAsync("wheel: -1");
        await Ui.DragAsync("dragArea", 10, 10, 110, 60);
        await ExpectEventAsync("drag: 100,50");

        // External file and text drops.
        string one = Path.Combine(Path.GetTempPath(), $"unison-drop-{Guid.NewGuid():N}.plan");
        File.WriteAllText(one, "plan");
        try
        {
            await Ui.DropAsync("dropBox", new DropData(Files: [one]));
            await ExpectEventAsync("dropped files: " + Path.GetFileName(one));
        }
        finally
        {
            File.Delete(one);
        }
        await Ui.DropAsync("dropBox", new DropData(Text: "Exercise 3"));
        await ExpectEventAsync("dropped text: Exercise 3");
        AutomationFailedException refused = await Assert.ThrowsAsync<AutomationFailedException>(() =>
            Ui.DropAsync("dropBox", new DropData(Formats: new Dictionary<string, string> { ["Other.Format"] = "x" }))
        );
        Assert.Contains("does not take this drop", refused.Message);
        await Assert.ThrowsAsync<AutomationFailedException>(() => Ui.DropAsync("mouseArea", new DropData(Text: "nowhere")));

        // Drag and drop between controls and windows.
        await Ui.DragAsync("unitSource", 20, 10, 30, 30, toTarget: "dropBox");
        await ExpectEventAsync("dropped unit: Alpha");
        await ExpectEventAsync("dragged Alpha: Move");
        await Ui.ClickAsync("sideButton");
        try
        {
            await Ui.DragAsync("unitSource", 20, 10, 30, 30, toTarget: "sideDropBox");
            await ExpectEventAsync("side got Alpha");
        }
        finally
        {
            await Ui.KeysAsync("sideDropBox", "Esc");
        }
        await Ui.DragAsync("unitSource", 20, 10, 10, 10, toTarget: "mouseArea");
        await ExpectEventAsync("dragged Alpha: None");

        // Messages mode real hit-testing.
        await OnPageAsync("Basics");
        await InModeAsync(
            InputMode.Messages,
            async () =>
            {
                await Ui.SetAsync("nameBox", "Typed");
                await Ui.Expect<TextBox>("nameBox").ToHaveValueAsync("Typed");
                await Ui.ClickAsync("greetButton");
                await Ui.Expect("resultLabel").ToSayAsync("Hello, Typed");
                await Ui.SetAsync("numberBox", 12.5);
                await Ui.Expect<NumberBox>("numberBox").ToHaveValueAsync("12.5");
                await Ui.ClickAsync("toggleButton");
                await ExpectEventAsync("toggle: True");
                await Ui.ClickAsync("toggleButton");
            }
        );
    }

    [Fact]
    public async Task Messages_mode_clicks_what_a_page_just_shown_draws()
    {
        await OnPageAsync("Basics");
        await InModeAsync(
            InputMode.Messages,
            async () =>
            {
                for (int i = 1; i <= 5; i++)
                {
                    await Ui.SetAsync("nameBox", $"Shown {i}");
                    await Ui.SelectAsync("tabs", "Input");
                    await Ui.SelectAsync("tabs", "Basics");
                    await Ui.ClickAsync("greetButton");
                    await Ui.Expect("resultLabel").ToSayAsync($"Hello, Shown {i}");
                }
            }
        );
    }

    [Fact]
    public async Task Opens_an_item_of_a_list_a_page_just_shown_draws()
    {
        await OnPageAsync("Lists");
        foreach (int item in new[] { 26, 5, 29, 2, 23 })
        {
            await Ui.SelectAsync("tabs", "Basics");
            await Ui.SelectAsync("tabs", "Lists");
            await Ui.OpenAsync("listBox", $"Item {item}");
            await ExpectEventAsync($"opened: Item {item}");
        }
    }

    [Fact]
    public async Task Frame_cursor_pacing_popup_screenshots_window_and_report()
    {
        // Frame, tag and clean screenshots without automation drawing.
        await OnPageAsync("Basics");
        await ExpectUiStateAsync(state => state.Contains("frame"), "showing the frame");
        Assert.Equal(0, AccentPixels(await Ui.ScreenshotAsync()));

        await Raw.CaptionAsync("Checking the frame");
        for (int i = 0; i < 40; i++)
        {
            if (
                (await Ui.DescribeAsync("sampleWindow")).Properties.GetValueOrDefault("frameTag") == "Under automation · Checking the frame"
            )
                break;
            await Task.Delay(50);
        }
        Assert.Equal("Under automation · Checking the frame", (await Ui.DescribeAsync("sampleWindow")).Properties["frameTag"]);
        await Raw.CaptionAsync(null);
        await Raw.SettingsAsync(new AutomationSettings(ShowFrame: false));
        await ExpectUiStateAsync(state => !state.Contains("frame"), "without the frame");
        await Raw.SettingsAsync(new AutomationSettings(ShowFrame: true));
        await ExpectUiStateAsync(state => state.Contains("frame"), "showing the frame again");

        // Screenshots of window, control and thumbnail, plus open popup.
        byte[] whole = await Ui.ScreenshotAsync();
        byte[] part = await Ui.ScreenshotAsync("greetButton");
        using (SKBitmap window = SKBitmap.Decode(whole))
        using (SKBitmap button = SKBitmap.Decode(part))
        {
            Assert.True(window.Width > 400);
            Assert.True(button.Width < window.Width / 2);
        }
        Picture picture = await Raw.PictureAsync(null, 320);
        Assert.Equal(0x89, picture.Png[0]);
        Assert.Equal(0xFF, picture.Small[0]);
        Assert.Equal(0xD8, picture.Small[1]);
        using (SKBitmap small = SKBitmap.Decode(picture.Small))
            Assert.True(small.Width <= 320);

        // Window sizing and placement.
        WindowInfo sized = await Ui.SetWindowAsync(900, 640);
        Assert.Equal(WindowState.Normal, sized.State);
        Assert.True(sized.Width >= 900);
        WindowInfo placed = await Ui.PlaceAsync(0.25, 0.1, 0.5, 0.8);
        Assert.Equal(WindowState.Normal, placed.State);
        await Ui.SetWindowAsync(1000, 720);

        // Pacing and key cast vs full speed.
        await Raw.SettingsAsync(new AutomationSettings(Pace: 1));
        try
        {
            Pace pace = new(1);
            Stopwatch clock = Stopwatch.StartNew();
            Task<ActionResult> typing = Ui.SetAsync("nameBox", "Watched");
            await ExpectUiStateAsync(state => state.Contains("keys"), "showing the keys typed");
            await typing;
            Assert.True(
                clock.ElapsedMilliseconds >= pace.HoldMs + ("Watched".Length * pace.KeyMs),
                $"Typing at a watchable pace took {clock.ElapsedMilliseconds} ms."
            );
            await Ui.Expect<TextBox>("nameBox").ToHaveValueAsync("Watched");
        }
        finally
        {
            await Raw.SettingsAsync(new AutomationSettings(Pace: 0));
        }
        await ExpectUiStateAsync(state => !state.Contains("cursor") && !state.Contains("keys"), "without cursor and keys");
        Stopwatch full = Stopwatch.StartNew();
        Task<ActionResult> set = Ui.SetAsync("nameBox", "Full");
        Assert.DoesNotContain("cursor", await UiStateAsync());
        await set;
        Assert.DoesNotContain("cursor", await UiStateAsync());
        Assert.DoesNotContain("keys", await UiStateAsync());
        Assert.True(full.ElapsedMilliseconds < 1000, $"Setting a value at full speed took {full.ElapsedMilliseconds} ms.");

        // Open popup screenshot, cursor inside popup, and cursor idle hiding.
        await OnPageAsync("Lists");
        byte[] closed = await Ui.ScreenshotAsync();
        await Ui.ExpandAsync("comboBox");
        await Ui.WaitIdleAsync();
        byte[] open = await Ui.ScreenshotAsync();
        Assert.NotEqual(closed, open);
        await Ui.Expect("type=ComboBoxItem#2").ToBeVisibleAsync();

        await Raw.SettingsAsync(new AutomationSettings(Pace: 1.6));
        try
        {
            Task<ActionResult> popupActing = Ui.SelectAsync("comboBox", "#2");
            string popupState = "";
            for (int i = 0; i < 60 && !popupState.Contains("outline"); i++)
            {
                popupState = await UiStateAsync("type=ComboBoxItem#2");
                await Task.Delay(25);
            }
            Assert.Contains("cursor", popupState);
            Assert.Contains("outline", popupState);
            await popupActing;
            await Ui.CollapseAsync("comboBox");

            Task<ActionResult> acting = Ui.SelectAsync("listBox", "Item 2");
            await ExpectUiStateAsync(state => state.Contains("cursor") && state.Contains("outline"), "showing cursor and outline");
            await acting;
            await ExpectEventAsync("list: Item 2");
            await ExpectUiStateAsync(state => !state.Contains("outline"), "without the outline after the action");
            await ExpectUiStateAsync(state => !state.Contains("cursor"), "hidden when idle");
        }
        finally
        {
            await Raw.SettingsAsync(new AutomationSettings(Pace: 0));
            await Ui.CollapseAsync("comboBox");
        }

        // Session HTML report (attaches to the running sample).
        await OnPageAsync("Basics");
        string folder = Path.Combine(Path.GetTempPath(), $"unison-avalonia-report-{Guid.NewGuid():N}");
        try
        {
            await using (AutomationSession session = new(new SessionOptions { ResultsFolder = folder, Title = "Avalonia report" }))
            {
                AutomatedApp app = await session.ThisComputer.AttachAsync(sample.App.Port, "Sample");
                await session.TestAsync(
                    "Greets",
                    async () =>
                    {
                        await session.StepAsync("Write a name");
                        await app.Ui.SetAsync("nameBox", "Report");
                        await session.StepAsync("Greet");
                        await app.Ui.ClickAsync("greetButton");
                        await app.Ui.Expect("resultLabel").ToSayAsync("Hello, Report");
                    }
                );
            }
            string report = Directory.GetFiles(folder, "report.html", SearchOption.AllDirectories).Single();
            string html = File.ReadAllText(report);
            Assert.Contains("Greets", html);
            Assert.Contains("Write a name", html);
            Assert.Contains("data:image/jpeg", html);
        }
        finally
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, true);
        }
    }

    [Fact]
    public async Task Answers_the_systems_file_dialog_and_uses_the_clipboard()
    {
        // The system's file dialog and clipboard belong to the interactive desktop: only when unattended.
        if (!Unattended)
            return;
        await Ui.SetClipboardAsync("copied text");
        Assert.Equal("copied text", await Ui.ClipboardAsync());

        await OnPageAsync("Dialogs");
        string file = Path.Combine(Path.GetTempPath(), $"unison-avalonia-{Guid.NewGuid():N}.txt");
        File.WriteAllText(file, "chosen");
        try
        {
            await Ui.ClickAsync("openFileButton");
            await Ui.ChooseFileAsync(file, timeout: TimeSpan.FromSeconds(10));
            await ExpectEventAsync("file: " + Path.GetFileName(file));
        }
        finally
        {
            File.Delete(file);
        }
    }
}
