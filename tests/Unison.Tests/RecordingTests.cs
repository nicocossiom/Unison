using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Unison.Driver;
using Unison.Driver.Controls;
using Unison.Protocol;
using Xunit;

namespace Unison.Tests;

/// <summary>
/// Picking and recording, on input that goes through the app's message queue as a person's does: posted messages.
/// </summary>
public abstract class RecordingTests(SampleFixture sample)
{
    protected SampleFixture Sample => sample;

    protected AppUi Ui => sample.App.Ui;

    protected async Task OnPageAsync(string tab)
    {
        await sample.App.ConfigureAsync(new AutomationSettings(InputMode.Direct));
        await Ui.DismissAsync();
        await Ui.ExpectNoDialogAsync();
        await Ui.SelectAsync("tabs", tab);
        await Ui.WaitIdleAsync();
    }

    private async Task InMessagesAsync(Func<Task> body)
    {
        await sample.App.ConfigureAsync(new AutomationSettings(InputMode.Messages));
        try
        {
            await body();
        }
        finally
        {
            await sample.App.ConfigureAsync(new AutomationSettings(InputMode.Direct));
        }
    }

    protected async Task<IReadOnlyList<RecordedAction>> RecordAsync(Func<Task> body)
    {
        await Ui.WaitIdleAsync();
        await Ui.StartRecordingAsync();
        try
        {
            await InMessagesAsync(body);
            await Ui.WaitIdleAsync();
        }
        catch
        {
            await Ui.StopRecordingAsync();
            throw;
        }
        return await Ui.StopRecordingAsync();
    }

    private static string Lines(IEnumerable<RecordedAction> actions) => string.Join("\n", actions.Select(action => action.Code));

    private async Task WaitForPickingAsync(string text, int from)
    {
        for (int i = 0; i < 200; i++)
        {
            if ((await sample.App.Raw.EventsAsync()).Skip(from).Any(each => each.Kind == "picking" && each.Text == text))
                return;
            await Task.Delay(25);
        }
        Assert.Fail($"No picking event \"{text}\".");
    }

    private async Task<Task<ControlInfo?>> StartPickAsync(TimeSpan? timeout = null)
    {
        int from = (await sample.App.Raw.EventsAsync()).Count;
        Task<ControlInfo?> pick = Ui.PickAsync(timeout ?? TimeSpan.FromSeconds(8));
        await WaitForPickingAsync("started", from);
        return pick;
    }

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
    public async Task Picks_controls_tool_strip_items_disabled_controls_and_cancels()
    {
        await OnPageAsync("Basics");
        await Ui.SetAsync("nameBox", "Picked");
        string before = await Ui.TextAsync("resultLabel");

        // Picks the control under the mouse and keeps the click from the app.
        int from = (await sample.App.Raw.EventsAsync()).Count;
        Task<ControlInfo?> pick = await StartPickAsync();
        await Ui.MouseAsync("greetButton", 5, 5, MouseAction.Move);
        await WaitForPickingAsync("greetButton", from);
        await Ui.MouseAsync("greetButton", 5, 5);
        ControlInfo? chosen = await pick.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotNull(chosen);
        Assert.Equal("greetButton", chosen!.Name);
        Assert.Equal("greetButton", chosen.Path);
        await Ui.WaitIdleAsync();
        Assert.Equal(before, await Ui.TextAsync("resultLabel"));

        // Picks a tool strip item and a disabled control.
        pick = await StartPickAsync();
        await Ui.MouseAsync("tools", 12, 10);
        Assert.Equal("runButton", (await pick.WaitAsync(TimeSpan.FromSeconds(10)))?.Name);

        pick = await StartPickAsync();
        ControlInfo disabled = await Ui.DescribeAsync("disabledButton");
        string[] bounds = disabled.Bounds.Split(',');
        await Ui.MouseAsync("basicsFlow", int.Parse(bounds[0]) + 4, int.Parse(bounds[1]) + 4);
        Assert.Equal("disabledButton", (await pick.WaitAsync(TimeSpan.FromSeconds(10)))?.Name);

        // Concurrent pick refused; Esc and timeout cancel a pick.
        pick = await StartPickAsync();
        await Assert.ThrowsAsync<AutomationFailedException>(() => Ui.PickAsync(TimeSpan.FromSeconds(1)));
        await Ui.KeysAsync("nameBox", "Esc");
        Assert.Null(await pick.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Null(await Ui.PickAsync(TimeSpan.FromMilliseconds(150)));
        await Ui.ClickAsync("runButton");
        await Ui.Expect("eventLog").ToShowAsync("Run");
    }

    [Fact]
    public async Task Describes_and_records_controls_without_names_uniquely()
    {
        await OnPageAsync("Basics");
        ControlInfo greet = await Ui.DescribeAsync("text=Greet");
        Assert.Equal("greetButton", greet.Path);
        Assert.Equal(new TargetChoice("greetButton", TargetStability.Stable, true), greet.Targets![0]);
        Assert.Contains(greet.Targets, choice => choice.Stability == TargetStability.Text);
        foreach (TargetChoice choice in greet.Targets.Where(each => each.Unique))
            Assert.Equal(greet.Screen, (await Ui.DescribeAsync(choice.Target)).Screen);

        Assert.Equal("@Undo the last step", (await Ui.DescribeAsync("unnamedRow/type=Button#3")).Path);

        // No name and a text another control has too: its position, and its text as finding others too.
        ControlInfo second = await Ui.DescribeAsync("unnamedRow/type=Button#2");
        Assert.Equal(TargetStability.Layout, second.Targets![0].Stability);
        Assert.StartsWith("unnamedRow/", second.Path, StringComparison.Ordinal);
        await ExpectUniqueAsync(second.Path, second);
        ControlInfo first = await Ui.DescribeAsync("unnamedRow/type=Button#1");
        Assert.NotEqual(first.Path, second.Path);
        await ExpectUniqueAsync(first.Path, first);
        Assert.Contains(first.Targets!, choice => choice is { Stability: TargetStability.Text, Unique: false });

        // No name and a text of its own: its text.
        ControlInfo label = await Ui.DescribeAsync("text=Name:");
        Assert.Equal(new TargetChoice(label.Path, TargetStability.Text, true), label.Targets![0]);
        await ExpectUniqueAsync(label.Path, label);

        // Recording unnamed controls uses unique targets that replay cleanly.
        IReadOnlyList<RecordedAction> actions = await RecordAsync(async () =>
        {
            for (int i = 1; i <= 3; i++)
            {
                await Ui.ClickAsync($"unnamedRow/type=Button#{i}");
                await Ui.WaitIdleAsync();
            }
        });
        Assert.Equal(3, actions.Count);
        Assert.Equal("await app.Ui.ClickAsync(\"@Undo the last step\");", actions[2].Code);
        Assert.NotEqual(actions[0].Target, actions[1].Target);
        for (int i = 0; i < actions.Count; i++)
            await ExpectUniqueAsync(actions[i].Target, await Ui.DescribeAsync($"unnamedRow/type=Button#{i + 1}"));

        await RecordedTest.RunAsync(Ui, actions);
        await Ui.Expect("eventLog").ToShowAsync("apply 2");
    }

    [Fact]
    public async Task Records_inputs_passwords_lists_trees_sliders_menus_dialogs_and_grid_edits()
    {
        // Refuses a second recording and a stop without one.
        await Assert.ThrowsAsync<AutomationFailedException>(() => Ui.StopRecordingAsync());
        await Ui.StartRecordingAsync();
        await Assert.ThrowsAsync<AutomationFailedException>(() => Ui.StartRecordingAsync());
        Assert.Empty(await Ui.StopRecordingAsync());

        // Typing as one value, clicks, checks, shortcuts and published recorded events.
        await OnPageAsync("Basics");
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
        IReadOnlyList<RecordedAction> basicActions;
        try
        {
            basicActions = await RecordAsync(async () =>
            {
                await Ui.SetAsync("nameBox", "Ana");
                await Ui.WaitIdleAsync();
                await Ui.ClickAsync("greetButton");
                await Ui.WaitIdleAsync();
                await Ui.ClickAsync("agreeCheck");
                await Ui.WaitIdleAsync();
                await Ui.KeysAsync("nameBox", "Ctrl+N");
                await Ui.WaitIdleAsync();
            });
            for (int i = 0; i < 100 && heard.Count < basicActions.Count; i++)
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
                "await app.Ui.KeysAsync(\"nameBox\", \"Ctrl+N\");",
            ],
            basicActions.Select(action => action.Code)
        );
        lock (heard)
            Assert.Equal(basicActions.Select(action => action.Code), heard.Select(each => each.Text));

        // Passwords are never recorded in plain text.
        IReadOnlyList<RecordedAction> passwordActions = await RecordAsync(async () =>
        {
            await Ui.SetAsync("passwordBox", "s3cret");
            await Ui.WaitIdleAsync();
            await Ui.ClickAsync("greetButton");
            await Ui.WaitIdleAsync();
        });
        Assert.DoesNotContain("s3cret", Lines(passwordActions));
        Assert.Contains("await app.Ui.SetAsync(\"passwordBox\", \"<password>\");", passwordActions.Select(action => action.Code));

        // Numbers and sliders coalesce into their last value.
        await Ui.SetAsync("numberBox", 1);
        await Ui.SetAsync("slider", 2);
        IReadOnlyList<RecordedAction> valueActions = await RecordAsync(async () =>
        {
            await Ui.KeysAsync("numberBox", "Up Up");
            await Ui.WaitIdleAsync();
            await Ui.KeysAsync("slider", "Right Right");
            await Ui.WaitIdleAsync();
            await Ui.FocusAsync("nameBox");
            await Ui.WaitIdleAsync();
        });
        Assert.Equal(
            ["await app.Ui.SetAsync(\"numberBox\", \"3\");", "await app.Ui.SetAsync(\"slider\", \"4\");"],
            valueActions.Select(action => action.Code)
        );

        // Lists by items and trees by nodes.
        await OnPageAsync("Lists");
        await Ui.SelectAsync("colorCombo", "Red");
        await Ui.SelectAsync("fruitList", "Apple");
        await Ui.SelectNodeAsync("unitTree", "Army");
        IReadOnlyList<RecordedAction> listActions = await RecordAsync(async () =>
        {
            await Ui.KeysAsync("colorCombo", "Down");
            await Ui.WaitIdleAsync();
            await Ui.KeysAsync("fruitList", "Down");
            await Ui.WaitIdleAsync();
            await Ui.KeysAsync("unitTree", "Down");
            await Ui.WaitIdleAsync();
        });
        Assert.Equal(
            [
                "await app.Ui.SelectAsync(\"colorCombo\", \"Green\");",
                "await app.Ui.SelectAsync(\"fruitList\", \"Banana\");",
                "await app.Ui.SelectNodeAsync(\"unitTree\", \"Navy\");",
            ],
            listActions.Select(action => action.Code)
        );

        // Menus and context menus.
        await OnPageAsync("Dialogs");
        IReadOnlyList<RecordedAction> menuActions = await RecordAsync(async () =>
        {
            await Ui.ClickAsync("fileMenu");
            await Ui.WaitIdleAsync();
            await Ui.ClickAsync("newItem");
            await Ui.Expect("eventLog").ToShowAsync("File/New");
            await Ui.WaitIdleAsync();
            await Ui.MouseAsync("menuArea", 10, 10, MouseAction.Click, MouseButton.Right);
            await Ui.Expect("copyItem").ToBeVisibleAsync();
            await Ui.WaitIdleAsync();
            await Ui.ClickAsync("copyItem");
            await Ui.Expect("eventLog").ToShowAsync("Copy");
            await Ui.WaitIdleAsync();
        });
        Assert.Equal(
            ["await app.Ui.MenuAsync(\"File/New\");", "await app.Ui.OpenMenuAsync(\"menuArea\");", "await app.Ui.MenuAsync(\"Copy\");"],
            menuActions.Select(action => action.Code)
        );

        // Dialog answers.
        IReadOnlyList<RecordedAction> dialogActions = await RecordAsync(async () =>
        {
            await Ui.ClickAsync("askButton");
            await Ui.ExpectDialogAsync("Sample");
            await Ui.WaitIdleAsync();
            await Ui.AnswerAsync("No");
            await Ui.ExpectNoDialogAsync();
            await Ui.WaitIdleAsync();
            await Ui.ClickAsync("detailsButton");
            await Ui.ExpectDialogAsync("Details");
            await Ui.WaitIdleAsync();
            await Ui.SetAsync("valueBox", "typed");
            await Ui.WaitIdleAsync();
            await Ui.ClickAsync("okButton");
            await Ui.ExpectNoDialogAsync();
            await Ui.WaitIdleAsync();
        });
        Assert.Equal(
            [
                "await app.Ui.ClickAsync(\"askButton\");",
                "await app.Ui.AnswerAsync(\"No\", \"Sample\");",
                "await app.Ui.ClickAsync(\"detailsButton\");",
                "await app.Ui.SetAsync(\"valueBox\", \"typed\");",
                "await app.Ui.AnswerAsync(\"OK\", \"Details\");",
            ],
            dialogActions.Select(action => action.Code)
        );

        // Grid cell edits.
        await OnPageAsync("Grid");
        await Ui.SetCellAsync("planGrid", 0, "Name", "Survey");
        await Ui.SelectRowAsync("planGrid", 0);
        await Ui.FocusAsync("planGrid");
        IReadOnlyList<RecordedAction> gridActions = await RecordAsync(async () =>
        {
            await Ui.KeysAsync(null, "F2");
            await Ui.WaitIdleAsync();
            await Ui.KeysAsync(null, "Ctrl+A");
            await Ui.TypeAsync(null, "Renamed");
            await Ui.KeysAsync(null, "Tab");
            await Ui.WaitIdleAsync();
        });
        Assert.Single(gridActions);
        Assert.True(
            gridActions.Any(action => action.Code == "await app.Ui.SetCellAsync(\"planGrid\", 0, \"Name\", \"Renamed\");"),
            Lines(gridActions)
        );
        await Ui.SetCellAsync("planGrid", 0, "Name", "Survey");
    }
}

[Collection(Net48SampleCollection.Name)]
public sealed class RecordingOnNetFramework(Net48Sample sample) : RecordingTests(sample);

[Collection(NetSampleCollection.Name)]
public sealed class RecordingOnNet(NetSample sample) : RecordingTests(sample)
{
    [Fact]
    public async Task A_recording_makes_a_test_and_runs_again_on_a_fresh_app()
    {
        await OnPageAsync("Basics");
        await Ui.SetAsync("nameBox", "");
        await Ui.UncheckAsync("agreeCheck");
        await Ui.SetAsync("numberBox", 0);
        IReadOnlyList<RecordedAction> actions = await RecordAsync(async () =>
        {
            await Ui.SetAsync("nameBox", "Replayed");
            await Ui.WaitIdleAsync();
            await Ui.ClickAsync("greetButton");
            await Ui.WaitIdleAsync();
            await Ui.ClickAsync("agreeCheck");
            await Ui.WaitIdleAsync();
            await Ui.KeysAsync("numberBox", "Up");
            await Ui.WaitIdleAsync();
            await Ui.FocusAsync("nameBox");
            await Ui.WaitIdleAsync();
        });

        string code = RecordedTest.ToCode("Greets 2 people", actions);
        Assert.Contains("[UnisonTest(\"Greets 2 people\")]", code);
        Assert.Contains("public static async Task Greets_2_peopleAsync(UnisonTestContext test)", code);
        Assert.Contains("AutomatedApp app = await computer.LaunchAsync(", code);
        foreach (RecordedAction action in actions)
            Assert.Contains(action.Code, code);

        AutomatedApp fresh = await Sample.Session.ThisComputer.LaunchAsync(Sample.Executable);
        try
        {
            await RecordedTest.RunAsync(fresh.Ui, actions);
            await fresh.Ui.Expect("resultLabel").ToSayAsync("Hello, Replayed");
            Assert.True((await fresh.Ui.DescribeAsync("agreeCheck")).Checked);
            await fresh.Ui.Expect<NumberBox>("numberBox").ToHaveValueAsync("1");
        }
        finally
        {
            await fresh.KillAsync();
        }
        // Killed, it is told as gone: its process is no longer kept.
        Assert.Null(fresh.Process);
        Assert.True(await fresh.HasExitedAsync());
        await fresh.ExpectExitAsync(TimeSpan.FromSeconds(1));
    }
}
