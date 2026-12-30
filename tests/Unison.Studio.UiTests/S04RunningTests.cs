using Unison.Driver;
using Unison.Driver.Controls;

namespace Unison.Studio.UiTests;

/// <summary>
/// Running the sample suite on this computer from the Studio: one test, the whole suite, and the failed ones again; then
/// the runs' results in History. Each test goes on from the runs the ones before made.
/// </summary>
[Actor("tester", Apps = ["studio"])]
public static class RunningTests
{
    private static readonly TimeSpan RunTime = TimeSpan.FromMinutes(3);

    private static StudioHome _home = null!;
    private static AutomatedApp _studio = null!;

    [UnisonBeforeAll]
    public static async Task StartAsync(UnisonTestContext test)
    {
        _home = StudioHome.Create("running");
        _studio = await _home.LaunchStudioAsync(await test.ComputerAsync("tester"));
        await _studio.Ui.Expect("ConnectionState").ToSayAsync("Connected", within: TimeSpan.FromSeconds(60));
        await Programs.AddSampleSuiteAsync(_home);
    }

    [UnisonTest(
        "S04.01 Runs one test",
        Description = "A test chosen in its suite runs on this computer and passes.",
        Scenario = "Running",
        Tags = ["smoke"]
    )]
    public static async Task RunsOneTestAsync(UnisonTestContext test)
    {
        await test.StepAsync("Choose the test");
        await _studio.Ui.ClickAsync("@Suites");
        await _studio.Ui.SelectAsync("SuiteList", SampleSuite.Name);
        await _studio.Ui.SelectNodeAsync("TestTree", $"GreetingTests/{SampleSuite.GreetsByName}");
        await _studio.Ui.ClickAsync("RunTest");

        await test.StepAsync("Run it on this computer");
        await _studio.Ui.Expect("PickedTests").ToSayAsync("1 of 3 tests");
        await _studio.Ui.CheckAsync("UseThisComputer");
        await _studio.Ui.Expect<CheckBox>("UseThisComputer").ToBeCheckedAsync();
        await _studio.Ui.Expect("RunPlan").ToShowAsync("1 test");
        await _studio.Ui.Expect("ReviewTargets").ToShowAsync("This computer");
        await _studio.Ui.Expect("RunWindows").ToBeVisibleAsync();
        await _studio.Ui.Expect("RunRecordings").ToBeVisibleAsync();
        await _studio.Ui.ClickAsync("StartRun");

        await test.StepAsync("Monitor execution");
        await _studio.Ui.Expect("MonitorElapsed").ToBeVisibleAsync();
        await _studio.Ui.Expect("RunProgress").ToBeVisibleAsync();
        await _studio.Ui.Expect("MonitorOverview").ToBeVisibleAsync();

        await test.StepAsync("See it pass");
        await _studio.Ui.Expect("RunSummary").ToSayAsync("Passed", within: RunTime);
        await _studio.Ui.Expect("RunSummaryDetail").ToShowAsync("1 test");
        await _studio.Ui.Expect("WatchedTests").ToShowAsync(SampleSuite.GreetsByName);
        await test.StepAsync("Inspect diagnostics without losing the run");
        await _studio.Ui.ClickAsync("MonitorSteps");
        await _studio.Ui.Expect("ShowPicture").ToBeVisibleAsync();
        await _studio.Ui.ClickAsync("MonitorOutput");
        await _studio.Ui.Expect("MonitorLog").ToBeVisibleAsync();
        await _studio.Ui.ClickAsync("MonitorOverview");
        await _studio.Ui.Expect("RunSummary").ToSayAsync("Passed");

        await test.StepAsync("Review another run without losing the completed run");
        await _studio.Ui.ClickAsync("ReviewNext");
        await _studio.Ui.Expect("StartRun").ToBeEnabledAsync();
        await _studio.Ui.ClickAsync("ShowMonitor");
        await _studio.Ui.Expect("RunSummary").ToSayAsync("Passed");
        await _studio.Ui.ExpectNoErrorsAsync();
    }

    [UnisonTest(
        "S04.02 Runs a suite",
        Description = "Every test of the suite runs; the one that fails on purpose fails the run.",
        Scenario = "Running"
    )]
    public static async Task RunsASuiteAsync(UnisonTestContext test)
    {
        await test.StepAsync("Choose the suite");
        await _studio.Ui.ClickAsync("@Suites");
        await _studio.Ui.SelectAsync("SuiteList", SampleSuite.Name);
        await _studio.Ui.ClickAsync("RunSuite");

        await test.StepAsync("Run all its tests");
        await _studio.Ui.Expect("PickedTests").ToSayAsync("All 3 tests");
        await _studio.Ui.ClickAsync("RunTags/type=ToggleButton");
        await _studio.Ui.Expect("PickedTests").ToSayAsync("2 of 3 tests");
        await _studio.Ui.ClickAsync("PickAllTests");
        await _studio.Ui.Expect("PickedTests").ToSayAsync("All 3 tests");
        await _studio.Ui.CheckAsync("UseThisComputer");
        await _studio.Ui.Expect("RunProblem").ToStayGoneAsync(TimeSpan.Zero);
        await _studio.Ui.ClickAsync("StartRun");

        await test.StepAsync("See one of three fail");
        await _studio.Ui.Expect("RunSummary").ToSayAsync("Failed: 1 of 3", within: RunTime);
        await _studio.Ui.Expect("RunSummaryDetail").ToShowAsync("3 tests: 2 passed, 1 failed");
        foreach (string name in new[] { SampleSuite.GreetsByName, SampleSuite.StartsUngreeted, SampleSuite.SaysGoodbye })
            await _studio.Ui.Expect("WatchedTests").ToShowAsync(name);
    }

    [UnisonTest(
        "S04.03 Shows why a test failed",
        Description = "History opens the run with its failed test open, saying what was expected and what there was.",
        Scenario = "Running"
    )]
    public static async Task ShowsWhyATestFailedAsync(UnisonTestContext test)
    {
        await test.StepAsync("Open the run in History");
        await _studio.Ui.ClickAsync("@History");
        await _studio.Ui.Expect<ListBox>("RunList").ToHaveItemCountAsync(2);
        await _studio.Ui.SelectAsync("RunList", "#1");

        await test.StepAsync("Read the failure");
        await _studio.Ui.Expect("RunState").ToSayAsync("Failed");
        await _studio.Ui.Expect("RunCounts").ToShowAsync("2 passed · 1 failed");
        await _studio.Ui.Expect("ResultTests").ToShowAsync(SampleSuite.SaysGoodbye);
        await _studio.Ui.Expect("ResultTests/text*=Goodbye, Ada").ToBeVisibleAsync();
        string failure = await _studio.Ui.TextAsync("ResultTests/text*=Goodbye, Ada");
        Check.Contains("Hello, Ada", failure);
        Check.Contains("Expected", failure);
        Check.Contains("Actual", failure);
        await _studio.Ui.Expect("ResultTests/FailureStep#1").ToShowAsync("Verify the farewell");
        await _studio.Ui.Expect("ResultTests/FailurePicture#1").ToBeVisibleAsync();
        await test.StepAsync("Open the failure screenshot");
        await _studio.Ui.ClickAsync("ResultTests/FailurePicture#1");
        await _studio.Ui.Expect("FilePicture").ToBeVisibleAsync();
        await _studio.Ui.ClickAsync("ShowTests");

        await test.StepAsync("Replay the failed step");
        await _studio.Ui.ClickAsync("ResultTests/ReplayTest#1");
        await _studio.Ui.Expect("ReplayMomentTitle").ToSayAsync("Verify the farewell");
        await _studio.Ui.ClickAsync("ShowTests");
        await _studio.Ui.Expect("RerunFailed").ToBeEnabledAsync();
    }

    [UnisonTest(
        "S04.04 Keeps the run's report and files",
        Description = "A run's files hold its report, and its failed test's failure.txt.",
        Scenario = "Running"
    )]
    public static async Task KeepsTheReportAsync(UnisonTestContext test)
    {
        await _studio.Ui.ClickAsync("@History");
        await _studio.Ui.SelectAsync("RunList", "#1");

        await test.StepAsync("Open the run's files");
        await _studio.Ui.ClickAsync("ShowFiles");
        await _studio.Ui.Expect("RunFiles").ToShowAsync("report.html");
        await _studio.Ui.Expect("RunFiles").ToShowAsync("failure.txt");
        await _studio.Ui.Expect("OpenReport").ToBeEnabledAsync();
        await _studio.Ui.ClickAsync("ShowTests");
    }

    [UnisonTest("S04.05 Reruns the failed tests", Description = "Rerun failed runs again only the test that failed.", Scenario = "Running")]
    public static async Task RerunsTheFailedTestsAsync(UnisonTestContext test)
    {
        await _studio.Ui.ClickAsync("@History");
        await _studio.Ui.SelectAsync("RunList", "#1");
        await _studio.Ui.Expect("RunCounts").ToShowAsync("1 failed");

        await test.StepAsync("Rerun the failed tests");
        await _studio.Ui.ClickAsync("RerunFailed");

        await test.StepAsync("See only the failed test run again");
        await _studio.Ui.Expect<ListBox>("RunList").ToHaveItemCountAsync(3);
        await _studio.Ui.SelectAsync("RunList", "#1");
        await _studio.Ui.Expect("RunState").ToSayAsync("Failed", within: RunTime);
        await _studio.Ui.Expect("RunCounts").ToShowAsync("1 failed");
        await _studio.Ui.Expect("ResultTests").ToShowAsync(SampleSuite.SaysGoodbye);
        await _studio.Ui.Expect("ResultTests").ToNotShowAsync(SampleSuite.GreetsByName);
    }

    [UnisonTest(
        "S04.06 Finds runs in History",
        Description = "History's search keeps the runs whose name or state matches.",
        Scenario = "Running"
    )]
    public static async Task FindsRunsAsync(UnisonTestContext test)
    {
        await _studio.Ui.ClickAsync("@History");
        await test.StepAsync("Search the passed runs");
        await _studio.Ui.SetAsync("RunSearch", "Passed");
        await _studio.Ui.Expect<ListBox>("RunList").ToHaveItemCountAsync(1);

        await test.StepAsync("Clear the search");
        await _studio.Ui.SetAsync("RunSearch", "");
        await _studio.Ui.Expect<ListBox>("RunList").ToHaveItemCountAsync(3);
    }

    [UnisonAfterAll]
    public static void CleanUp() => StudioHome.CleanUp();
}
