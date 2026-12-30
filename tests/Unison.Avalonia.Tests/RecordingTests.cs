using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Unison.Driver;
using Unison.Protocol;
using Xunit;

namespace Unison.Avalonia.Tests;

/// <summary>
/// Picking and recording, on Avalonia's raw input as a person's reaches the app.
/// </summary>
[Collection(NetSampleCollection.Name)]
public sealed class RecordingOnNet(NetSample sample)
{
    private AppUi Ui => sample.App.Ui;

    private IUiAutomation Raw => sample.App.Raw;

    private async Task OnPageAsync(string tab)
    {
        await Raw.SettingsAsync(new AutomationSettings(InputMode.Direct, 0));
        await Ui.DismissAsync();
        await Ui.ExpectNoDialogAsync();
        await Ui.SelectAsync("tabs", tab);
        await Ui.WaitIdleAsync();
    }

    private async Task<IReadOnlyList<RecordedAction>> RecordAsync(Func<Task> body)
    {
        await Ui.WaitIdleAsync();
        await Ui.StartRecordingAsync();
        await Raw.SettingsAsync(new AutomationSettings(InputMode.Messages));
        try
        {
            await body();
            await Ui.WaitIdleAsync();
        }
        catch
        {
            await Ui.StopRecordingAsync();
            throw;
        }
        finally
        {
            await Raw.SettingsAsync(new AutomationSettings(InputMode.Direct));
        }
        return await Ui.StopRecordingAsync();
    }

    private async Task WaitForPickingAsync(string text, int from)
    {
        for (int i = 0; i < 200; i++)
        {
            if ((await Raw.EventsAsync()).Skip(from).Any(each => each.Kind == "picking" && each.Text == text))
                return;
            await Task.Delay(25);
        }
        Assert.Fail($"No picking event \"{text}\".");
    }

    private async Task<Task<ControlInfo?>> StartPickAsync(TimeSpan? timeout = null)
    {
        int from = (await Raw.EventsAsync()).Count;
        Task<ControlInfo?> pick = Ui.PickAsync(timeout ?? TimeSpan.FromSeconds(8));
        await WaitForPickingAsync("started", from);
        return pick;
    }

    private static IEnumerable<string> Codes(IEnumerable<RecordedAction> actions) => actions.Select(action => action.Code);

    /// <summary>The control a target finds is the control described; its described target finds that control only.</summary>
    private async Task ExpectUniqueAsync(string target, ControlInfo control)
    {
        ControlInfo found = await Ui.DescribeAsync(target);
        Assert.Equal(control.Screen, found.Screen);
        Assert.Equal(control.Type, found.Type);
        Assert.Equal(target, found.Path);
        Assert.True(found.Targets![0].Unique, $"{target} finds other controls too.");
    }

    [Fact]
    public async Task Picks_controls_disabled_template_parts_stable_targets_and_cancels()
    {
        await OnPageAsync("Basics");
        await Ui.SetAsync("nameBox", "Picked");
        string before = await Ui.TextAsync("resultLabel");

        // Picks the control under the mouse and keeps the click from the app.
        int from = (await Raw.EventsAsync()).Count;
        Task<ControlInfo?> pick = await StartPickAsync();
        await Ui.MouseAsync("greetButton", 5, 5, MouseAction.Move);
        await WaitForPickingAsync("greetButton", from);
        await Ui.MouseAsync("greetButton", 5, 5);
        ControlInfo? chosen = await pick.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("greetButton", chosen?.Name);
        Assert.Equal("greetButton", chosen?.Path);
        await Ui.WaitIdleAsync();
        Assert.Equal(before, await Ui.TextAsync("resultLabel"));

        // Picks a disabled control and a template part's owner control.
        pick = await StartPickAsync();
        string[] bounds = (await Ui.DescribeAsync("disabledButton")).Bounds.Split(',');
        await Ui.MouseAsync("buttonRow", int.Parse(bounds[0]) + 4, int.Parse(bounds[1]) + 4);
        Assert.Equal("disabledButton", (await pick.WaitAsync(TimeSpan.FromSeconds(10)))?.Name);

        pick = await StartPickAsync();
        await Ui.MouseAsync("numberBox", 8, 8);
        Assert.Equal("numberBox", (await pick.WaitAsync(TimeSpan.FromSeconds(10)))?.Name);

        // Picked control gets its most stable target.
        from = (await Raw.EventsAsync()).Count;
        pick = await StartPickAsync();
        await Ui.MouseAsync("unnamedRow/type=Button#3", 5, 5, MouseAction.Move);
        await WaitForPickingAsync("resetId", from);
        await Ui.MouseAsync("unnamedRow/type=Button#3", 5, 5);
        ControlInfo? stable = await pick.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("resetId", stable?.Path);
        Assert.Equal(TargetStability.Stable, stable?.Targets?[0].Stability);

        // Concurrent pick refused; Esc and timeout cancel a pick.
        pick = await StartPickAsync();
        await Assert.ThrowsAsync<AutomationFailedException>(() => Ui.PickAsync(TimeSpan.FromSeconds(1)));
        await Ui.KeysAsync("nameBox", "Esc");
        Assert.Null(await pick.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Null(await Ui.PickAsync(TimeSpan.FromMilliseconds(150)));
        await Ui.SetAsync("nameBox", "After");
        await Ui.ClickAsync("greetButton");
        await Ui.Expect("resultLabel").ToSayAsync("Hello, After");
    }

    [Fact]
    public async Task Describes_and_records_unnamed_targets_inputs_passwords_lists_trees_sliders_grid_menus_and_dialogs()
    {
        // Refuses second recording and stopping without one.
        await Assert.ThrowsAsync<AutomationFailedException>(() => Ui.StopRecordingAsync());
        await Ui.StartRecordingAsync();
        await Assert.ThrowsAsync<AutomationFailedException>(() => Ui.StartRecordingAsync());
        Assert.Empty(await Ui.StopRecordingAsync());

        // Describes targets most stable first.
        await OnPageAsync("Basics");
        ControlInfo greet = await Ui.DescribeAsync("textRow/type=Button");
        Assert.Equal("greetButton", greet.Path);
        Assert.Equal(new TargetChoice("greetButton", TargetStability.Stable, true), greet.Targets![0]);
        Assert.Contains(new TargetChoice("@Greet the person", TargetStability.Stable, true), greet.Targets);
        Assert.Contains(greet.Targets, choice => choice.Stability == TargetStability.Text);
        foreach (TargetChoice choice in greet.Targets.Where(each => each.Unique))
            Assert.Equal(greet.Screen, (await Ui.DescribeAsync(choice.Target)).Screen);

        Assert.Equal("resetId", (await Ui.DescribeAsync("unnamedRow/type=Button#3")).Path);
        Assert.Equal("@Undo the last step", (await Ui.DescribeAsync("unnamedRow/type=Button#4")).Path);

        ControlInfo second = await Ui.DescribeAsync("unnamedRow/type=Button#2");
        Assert.Equal(TargetStability.Layout, second.Targets![0].Stability);
        Assert.StartsWith("unnamedRow/", second.Path, StringComparison.Ordinal);
        await ExpectUniqueAsync(second.Path, second);
        ControlInfo first = await Ui.DescribeAsync("unnamedRow/type=Button#1");
        Assert.NotEqual(first.Path, second.Path);
        await ExpectUniqueAsync(first.Path, first);
        Assert.Contains(first.Targets!, choice => choice is { Stability: TargetStability.Text, Unique: false });

        ControlInfo label = await Ui.DescribeAsync("textRow/type=TextBlock");
        Assert.Equal(new TargetChoice(label.Path, TargetStability.Text, true), label.Targets![0]);
        Assert.Contains("text=Name", label.Path, StringComparison.Ordinal);
        await ExpectUniqueAsync(label.Path, label);

        // Unnamed controls recorded by unique targets and replayed.
        IReadOnlyList<RecordedAction> unnamed = await RecordAsync(async () =>
        {
            for (int i = 1; i <= 4; i++)
                await Ui.ClickAsync($"unnamedRow/type=Button#{i}");
        });
        Assert.Equal(4, unnamed.Count);
        Assert.Equal("await app.Ui.ClickAsync(\"resetId\");", unnamed[2].Code);
        Assert.Equal("await app.Ui.ClickAsync(\"@Undo the last step\");", unnamed[3].Code);
        Assert.NotEqual(unnamed[0].Target, unnamed[1].Target);
        for (int i = 0; i < unnamed.Count; i++)
            await ExpectUniqueAsync(unnamed[i].Target, await Ui.DescribeAsync($"unnamedRow/type=Button#{i + 1}"));
        await RecordedTest.RunAsync(Ui, unnamed);
        await Ui.Expect("eventLog").ToShowAsync("apply 2");

        // Typing, clicks, checks, shortcuts and published recorded events.
        await Ui.SetAsync("nameBox", "");
        await Ui.UncheckAsync("agreeCheck");
        List<AppEvent> heard = [];
        void Heard(AutomatedApp app, AppEvent happened)
        {
            if (happened.Kind == "recorded")
                lock (heard)
                    heard.Add(happened);
        }
        sample.App.Happened += Heard;
        IReadOnlyList<RecordedAction> basic;
        try
        {
            basic = await RecordAsync(async () =>
            {
                await Ui.SetAsync("nameBox", "Ana");
                await Ui.ClickAsync("greetButton");
                await Ui.ClickAsync("agreeCheck");
                await Ui.KeysAsync("nameBox", "Ctrl+K");
            });
            for (int i = 0; i < 100 && heard.Count < basic.Count; i++)
                await Task.Delay(20);
        }
        finally
        {
            sample.App.Happened -= Heard;
        }
        Assert.Equal(
            [
                "await app.Ui.SetAsync(\"nameBox\", \"Ana\");",
                "await app.Ui.ClickAsync(\"greetButton\");",
                "await app.Ui.CheckAsync(\"agreeCheck\");",
                "await app.Ui.KeysAsync(\"nameBox\", \"Ctrl+K\");",
            ],
            Codes(basic)
        );
        lock (heard)
            Assert.Equal(Codes(basic), heard.Select(each => each.Text));

        // Passwords are never recorded.
        IReadOnlyList<RecordedAction> password = await RecordAsync(async () =>
        {
            await Ui.SetAsync("passwordBox", "s3cret");
            await Ui.ClickAsync("greetButton");
        });
        Assert.DoesNotContain("s3cret", string.Join("\n", Codes(password)));
        Assert.Contains("await app.Ui.SetAsync(\"passwordBox\", \"<password>\");", Codes(password));

        // Sliders coalesce into their final value.
        await Ui.SetAsync("slider", 2);
        IReadOnlyList<RecordedAction> slider = await RecordAsync(async () =>
        {
            await Ui.FocusAsync("slider");
            await Ui.KeysAsync(null, "Right");
            await Ui.KeysAsync(null, "Right");
            await Ui.FocusAsync("nameBox");
        });
        Assert.Equal(["await app.Ui.SetAsync(\"slider\", \"4\");"], Codes(slider));

        // Lists, trees, menus and context menus.
        await OnPageAsync("Lists");
        await Ui.SelectAsync("listBox", "Item 1");
        IReadOnlyList<RecordedAction> list = await RecordAsync(async () =>
        {
            await Ui.FocusAsync("listBox");
            await Ui.KeysAsync("listBox", "Down");
        });
        Assert.Equal(["await app.Ui.SelectAsync(\"listBox\", \"Item 2\");"], Codes(list));

        await Ui.SelectNodeAsync("unitTree", "Alpha");
        await Ui.CollapseAsync("unitTree", "Alpha");
        IReadOnlyList<RecordedAction> tree = await RecordAsync(async () =>
        {
            await Ui.FocusAsync("unitTree");
            await Ui.KeysAsync(null, "Down");
        });
        Assert.Equal(["await app.Ui.SelectNodeAsync(\"unitTree\", \"Bravo\");"], Codes(tree));

        IReadOnlyList<RecordedAction> menus = await RecordAsync(async () =>
        {
            await Ui.MouseAsync("fileMenu", 5, 5);
            await Ui.WaitIdleAsync();
            await Ui.MouseAsync("newItem", 5, 5);
            await Ui.Expect("eventLog").ToShowAsync("File/New");
            await Ui.MouseAsync("contextArea", 10, 10, MouseAction.Click, MouseButton.Right);
            await Ui.WaitIdleAsync();
            await Ui.MouseAsync("pasteItem", 5, 5);
            await Ui.Expect("eventLog").ToShowAsync("context: Paste");
        });
        Assert.Equal(
            ["await app.Ui.MenuAsync(\"File/New\");", "await app.Ui.OpenMenuAsync(\"contextArea\");", "await app.Ui.MenuAsync(\"Paste\");"],
            Codes(menus)
        );

        // Grid cell edits.
        await OnPageAsync("Grid");
        string original = (await Ui.GridAsync("planGrid")).Rows[0][0]!;
        await Ui.SelectRowAsync("planGrid", 0);
        await Ui.FocusAsync("planGrid");
        IReadOnlyList<RecordedAction> grid = await RecordAsync(async () =>
        {
            await Ui.KeysAsync(null, "F2");
            await Ui.WaitIdleAsync();
            await Ui.KeysAsync(null, "Ctrl+A");
            await Ui.TypeAsync(null, "Renamed");
            await Ui.KeysAsync(null, "Enter");
            await Ui.WaitIdleAsync();
        });
        Assert.Contains("await app.Ui.SetCellAsync(\"planGrid\", 0, \"Name\", \"Renamed\");", Codes(grid));
        await Ui.SetCellAsync("planGrid", 0, "Name", original);

        // Dialog answers.
        await OnPageAsync("Dialogs");
        IReadOnlyList<RecordedAction> dialogs = await RecordAsync(async () =>
        {
            await Ui.ClickAsync("messageButton");
            await Ui.ExpectDialogAsync("Confirm");
            await Ui.WaitIdleAsync();
            await Ui.ClickAsync("answerNo");
            await Ui.ExpectNoDialogAsync();
        });
        Assert.Equal(["await app.Ui.ClickAsync(\"messageButton\");", "await app.Ui.AnswerAsync(\"No\", \"Confirm\");"], Codes(dialogs));
    }

    [Fact]
    public async Task A_recording_makes_a_test_and_runs_again_on_a_fresh_app()
    {
        await OnPageAsync("Basics");
        await Ui.SetAsync("nameBox", "");
        await Ui.UncheckAsync("agreeCheck");
        IReadOnlyList<RecordedAction> actions = await RecordAsync(async () =>
        {
            await Ui.SetAsync("nameBox", "Replayed");
            await Ui.ClickAsync("greetButton");
            await Ui.ClickAsync("agreeCheck");
        });

        string code = RecordedTest.ToCode("Greets 2 people", actions);
        Assert.Contains("[UnisonTest(\"Greets 2 people\")]", code);
        Assert.Contains("public static async Task Greets_2_peopleAsync(UnisonTestContext test)", code);
        foreach (RecordedAction action in actions)
            Assert.Contains(action.Code, code);

        AutomatedApp fresh = await sample.Session.ThisComputer.LaunchAsync(SampleFixture.ExecutableFor(sample.Framework));
        try
        {
            await RecordedTest.RunAsync(fresh.Ui, actions);
            await fresh.Ui.Expect("resultLabel").ToSayAsync("Hello, Replayed");
            Assert.True((await fresh.Ui.DescribeAsync("agreeCheck")).Checked);
        }
        finally
        {
            await fresh.KillAsync();
        }
    }
}
