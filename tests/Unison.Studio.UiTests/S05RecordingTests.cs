using Unison.Driver;
using Unison.Driver.Controls;
using Unison.Protocol;

namespace Unison.Studio.UiTests;

/// <summary>The Inspector: the apps with an endpoint on the server's computer, and recording what is done in one as a test.</summary>
[Actor("tester", Apps = ["studio", "sample"])]
public static class RecordingTests
{
    private static AutomatedApp _studio = null!;
    private static StudioHome _home = null!;
    private static AutomatedApp _sample = null!;

    [UnisonBeforeAll]
    public static async Task StartAsync(UnisonTestContext test)
    {
        Computer computer = await test.ComputerAsync("tester");
        _home = StudioHome.Create("recording");
        _studio = await _home.LaunchStudioAsync(computer);
        _sample = await computer.LaunchAsync("sample");
        await _studio.Ui.Expect("ConnectionState").ToSayAsync("Connected", within: TimeSpan.FromSeconds(60));
    }

    [UnisonTest(
        "S05.01 Lists the apps running with an endpoint",
        Description = "The Inspector lists the sample, running on the server's computer, by its process and port.",
        Scenario = "Recording"
    )]
    public static async Task ListsTheAppsAsync(UnisonTestContext test)
    {
        await test.StepAsync("Open the Inspector");
        await _studio.Ui.ClickAsync("@Inspector");
        await _studio.Ui.Expect<ComboBox>("AppComputer").ToHaveSelectedItemAsync(Environment.MachineName);

        await test.StepAsync("Choose the sample");
        await _studio.Ui.Expect<ComboBox>("AppChoice").ToHaveItemAsync($"process {_sample.ProcessId}");
        await _studio.Ui.SelectAsync("AppChoice", $"process {_sample.ProcessId}");
        await _studio.Ui.Expect("ControlTree").ToShowAsync("#sampleWindow");
    }

    [UnisonTest(
        "S05.02 Records actions as a test",
        Description = "What is done in the sample while recording becomes the steps and the code of a [UnisonTest].",
        Scenario = "Recording"
    )]
    public static async Task RecordsATestAsync(UnisonTestContext test)
    {
        await _studio.Ui.ClickAsync("@Inspector");
        await _studio.Ui.SelectAsync("AppChoice", $"process {_sample.ProcessId}");

        await test.StepAsync("Start recording");
        await _studio.Ui.ClickAsync("AppsRecord");
        await _studio.Ui.SetAsync("RecordName", "Greets Ada");
        await _studio.Ui.ClickAsync("StartRecording");
        await _studio.Ui.Expect("StopRecording").ToBeVisibleAsync();

        await test.StepAsync("Greet Ada in the sample");
        await _sample.ConfigureAsync(new AutomationSettings(Input: InputMode.Messages));
        await _sample.Ui.SetAsync("nameBox", "Ada");
        await _sample.Ui.ClickAsync("greetButton");
        await _sample.Ui.Expect("resultLabel").ToSayAsync("Hello, Ada");
        await _studio.Ui.Expect("RecordedSteps").ToShowAsync("greetButton");

        await test.StepAsync("Make the test");
        await _studio.Ui.ClickAsync("StopRecording");
        await _studio.Ui.Expect("Notices").ToShowAsync("Recorded 2 steps.");
        string code = await test.WaitForAsync(
            async () => await _studio.Ui.GetAsync("RecordedCode", "Code") ?? "",
            made => made.Length > 0,
            "the recorded test's code"
        );
        Check.Contains("[UnisonTest(\"Greets Ada\")]", code);
        Check.Contains("\"nameBox\", \"Ada\"", code);
        Check.Contains("\"greetButton\"", code);

        await test.StepAsync("Continue the draft after a pause");
        await _studio.Ui.ClickAsync("StartRecording");
        await _studio.Ui.Expect("StopRecording").ToBeVisibleAsync();
        await _sample.Ui.SetAsync("nameBox", "Grace");
        // Pausing must flush the last edit even if the user never leaves the field.
        await _studio.Ui.ClickAsync("StopRecording");
        string combined = await test.WaitForAsync(
            async () => await _studio.Ui.GetAsync("RecordedCode", "Code") ?? "",
            made => made.Contains("Grace"),
            "both segments in the same draft"
        );
        Check.Contains("\"nameBox\", \"Ada\"", combined);
        Check.Contains("\"greetButton\"", combined);

        await test.StepAsync("Edit the last value and save the draft");
        await _studio.Ui.Expect("MoveStepUp").ToBeEnabledAsync();
        await _studio.Ui.Expect("MoveStepDown").ToBeDisabledAsync();
        await _studio.Ui.SetAsync("ProjectApp", "");
        await _studio.Ui.Expect("ExportDraft").ToBeDisabledAsync();
        await _studio.Ui.SetAsync("ProjectApp", "sample");
        await _studio.Ui.Expect("ExportDraft").ToBeEnabledAsync();
        await _studio.Ui.SetAsync("StepValue", "Katherine");
        await _studio.Ui.ClickAsync("UpdateStep");
        await _studio.Ui.ClickAsync("SaveDraft");
        await _studio.Ui.Expect("Notices").ToShowAsync("Saved Greets Ada");
        await _studio.Ui.ClickAsync("DuplicateStep");
        await _studio.Ui.ClickAsync("LoadDraft");
        await _studio.Ui.Expect("Notices").ToShowAsync("discard unsaved changes");
        await _studio.Ui.ClickAsync("LoadDraft");
        await _studio.Ui.Expect("DuplicateStep").ToBeDisabledAsync();
        await _studio.Ui.Expect("DraftSteps").ToShowAsync("Katherine");

        await test.StepAsync("Write a separate test file without changing the project");
        string project = Path.Combine(_home.Folder, "Sample.csproj");
        File.WriteAllText(project, "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        await _studio.Ui.ClickAsync("ExportDraft");
        await _studio.Ui.ExpectDialogAsync("Choose a trusted test project");
        await _studio.Ui.ChooseFileAsync(project);
        await _studio.Ui.Expect("Notices").ToShowAsync("Saved Recorded_Greets_Ada.cs");
        string generated = File.ReadAllText(Path.Combine(_home.Folder, "Recorded_Greets_Ada.cs"));
        Check.Contains("LaunchAsync(\"sample\")", generated);
        Check.Contains("Katherine", generated);
        Check.Equal(2, generated.Split("Katherine").Length);

        await test.StepAsync("Resume from local settings in a fresh Studio process");
        StudioHome reopened = StudioHome.Create("reopen-recording");
        File.Copy(Path.Combine(_home.Folder, "studio.json"), Path.Combine(reopened.Folder, "studio.json"));
        AutomatedApp fresh = await reopened.LaunchStudioAsync(await test.ComputerAsync("tester"));
        await fresh.Ui.Expect("ConnectionState").ToSayAsync("Connected", within: TimeSpan.FromSeconds(60));
        await fresh.Ui.ClickAsync("@Inspector");
        await fresh.Ui.Expect<ComboBox>("AppChoice").ToHaveItemAsync($"process {_sample.ProcessId}");
        await fresh.Ui.SelectAsync("AppChoice", $"process {_sample.ProcessId}");
        await fresh.Ui.ClickAsync("AppsRecord");
        await fresh.Ui.SelectAsync("SavedDrafts", "Greets Ada");
        await fresh.Ui.ClickAsync("LoadDraft");
        await fresh.Ui.Expect("DraftSteps").ToShowAsync("Katherine");
        await fresh.Ui.Expect("ProjectApp").ToSayAsync("sample");

        await test.StepAsync("Delete the saved copy while keeping the open draft");
        await fresh.Ui.ClickAsync("DeleteDraft");
        await fresh.Ui.Expect("Notices").ToShowAsync("remove the saved copy");
        await fresh.Ui.ClickAsync("DeleteDraft");
        await fresh.Ui.Expect("Notices").ToShowAsync("Saved draft deleted");
        await fresh.Ui.Expect("DraftSteps").ToShowAsync("Katherine");
        Check.Equal(false, File.ReadAllText(Path.Combine(reopened.Folder, "studio.json")).Contains("Katherine"));
    }

    [UnisonAfterAll]
    public static void CleanUp() => StudioHome.CleanUp();
}
