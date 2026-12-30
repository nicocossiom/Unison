using Unison.Driver;
using Unison.Driver.Controls;

namespace Unison.Studio.UiTests;

/// <summary>The lists a tester browses: the server's suites, a suite's tests, and its computers.</summary>
[Actor("tester", Apps = ["studio"])]
public static class ListTests
{
    private static StudioHome _home = null!;
    private static AutomatedApp _studio = null!;

    [UnisonBeforeAll]
    public static async Task StartAsync(UnisonTestContext test)
    {
        _home = StudioHome.Create("lists");
        _studio = await _home.LaunchStudioAsync(await test.ComputerAsync("tester"));
        await _studio.Ui.Expect("ConnectionState").ToSayAsync("Connected", within: TimeSpan.FromSeconds(60));
        await Programs.AddSampleSuiteAsync(_home);
    }

    [UnisonTest(
        "S03.01 Lists the suites",
        Description = "The Suites page lists the suites the server keeps, with their version and number of tests.",
        Scenario = "Lists",
        Tags = ["smoke"]
    )]
    public static async Task ListsTheSuitesAsync(UnisonTestContext test)
    {
        await test.StepAsync("Open the suites");
        await _studio.Ui.ClickAsync("@Suites");
        await _studio.Ui.Expect<ListBox>("SuiteList").ToHaveItemCountAsync(1);
        await _studio.Ui.Expect<ListBox>("SuiteList").ToHaveItemAsync(SampleSuite.Name);
    }

    [UnisonTest("S03.02 Shows a suite's tests", Description = "Choosing a suite shows its tests.", Scenario = "Lists")]
    public static async Task ShowsTheTestsAsync(UnisonTestContext test)
    {
        await test.StepAsync("Choose the suite");
        await _studio.Ui.ClickAsync("@Suites");
        await _studio.Ui.SelectAsync("SuiteList", SampleSuite.Name);
        await _studio.Ui.Expect("SuiteTitle").ToSayAsync(SampleSuite.Name);

        await test.StepAsync("Read its tests");
        await _studio.Ui.Expect("TestCount").ToSayAsync("3 tests");
        foreach (string name in new[] { SampleSuite.GreetsByName, SampleSuite.StartsUngreeted, SampleSuite.SaysGoodbye })
            await _studio.Ui.Expect("TestTree").ToShowAsync(name);
    }

    [UnisonTest("S03.03 Finds tests by a tag", Description = "Searching a tag leaves the tests that have it.", Scenario = "Lists")]
    public static async Task FindsTestsByATagAsync(UnisonTestContext test)
    {
        await _studio.Ui.ClickAsync("@Suites");
        await _studio.Ui.SelectAsync("SuiteList", SampleSuite.Name);

        await test.StepAsync("Search the smoke tests");
        await _studio.Ui.SetAsync("TestSearch", "smoke");
        await _studio.Ui.Expect("TestTree").ToShowAsync(SampleSuite.GreetsByName);
        await _studio.Ui.Expect("TestTree").ToNotShowAsync(SampleSuite.SaysGoodbye);
        await _studio.Ui.Expect<TextBox>("TestSearch").ToHaveValueAsync("smoke");

        await test.StepAsync("Clear the search");
        await _studio.Ui.SetAsync("TestSearch", "");
        await _studio.Ui.Expect("TestTree").ToShowAsync(SampleSuite.SaysGoodbye);
    }

    [UnisonTest(
        "S03.04 Lists the computers",
        Description = "The Computers page shows the server's own desktop, available.",
        Scenario = "Lists"
    )]
    public static async Task ListsTheComputersAsync(UnisonTestContext test)
    {
        await test.StepAsync("Open the computers");
        await _studio.Ui.ClickAsync("@Computers");

        await test.StepAsync("See the server's own desktop");
        await _studio.Ui.Expect($"ServerComputer/@{Environment.MachineName}/text=The server's own desktop").ToBeVisibleAsync();
        await _studio.Ui.Expect("ComputersSummary").ToShowAsync("1 available");
        await _studio.Ui.Expect("LabComputerList").ToStayGoneAsync(TimeSpan.Zero);

        await test.StepAsync("Check which computer actions are available");
        await _studio.Ui.ClickAsync("AddComputer");
        await _studio.Ui.Expect("LabSave").ToBeDisabledAsync();
        await _studio.Ui.Expect("LabCheck").ToBeDisabledAsync();
        await _studio.Ui.SetAsync("LabAddress", "localhost");
        await _studio.Ui.Expect("LabCheck").ToBeEnabledAsync();
        await _studio.Ui.Expect("LabSave").ToBeDisabledAsync();
        await _studio.Ui.SetAsync("LabName", "Demo");
        await _studio.Ui.Expect("LabSave").ToBeEnabledAsync();
        await _studio.Ui.ClickAsync("LabCancel");
    }

    [UnisonTest(
        "S03.05 Adds a suite from a file",
        Description = "A suite built elsewhere (.zip), picked in the file dialog, is sent to the server and listed.",
        Scenario = "Lists"
    )]
    public static async Task AddsASuiteAsync(UnisonTestContext test)
    {
        StudioHome home = StudioHome.Create("add-suite");
        string bundle = await Programs.SampleSuiteAsync(home);
        AutomatedApp studio = await home.LaunchStudioAsync(await test.ComputerAsync("tester"));
        await studio.Ui.Expect("ConnectionState").ToSayAsync("Connected", within: TimeSpan.FromSeconds(60));
        await studio.Ui.ClickAsync("@Suites");

        await test.StepAsync("Pick the suite's file");
        await studio.Ui.ClickAsync("AddFirstSuite");
        await studio.Ui.ExpectDialogAsync("Test suite");
        await studio.Ui.ChooseFileAsync(bundle);
        await studio.Ui.ExpectNoDialogAsync();

        await test.StepAsync("See it listed with its tests");
        await studio.Ui.Expect("Notices").ToShowAsync($"{SampleSuite.Name} v1 added.", within: TimeSpan.FromMinutes(1));
        await studio.Ui.Expect<ListBox>("SuiteList").ToHaveSelectedItemAsync(SampleSuite.Name);
        await studio.Ui.Expect("TestCount").ToSayAsync("3 tests");
        await studio.Ui.ExpectNoErrorsAsync();
    }

    [UnisonAfterAll]
    public static void CleanUp() => StudioHome.CleanUp();
}
