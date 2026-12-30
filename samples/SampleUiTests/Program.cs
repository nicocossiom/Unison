using Unison.Driver;
using Unison.Machine;
using Unison.Protocol;
using Unison.Testing;

// The suite carries the sample app (see the project's UnisonApp), so these run on any computer, a virtual machine or a
// connected computer alike. The first line runs them where the program runs, every actor on that computer, with no
// server; the second runs them on Microsoft.Testing.Platform, as Visual Studio's and VS Code's test explorers do:
//
//   dotnet run --project samples/SampleUiTests
//   dotnet run --project samples/SampleUiTests -- --filter-uid SampleTests.StartsUngreetedAsync --report-trx
//   unison test samples/SampleUiTests/SampleUiTests.csproj --list
//   unison test samples/SampleUiTests/SampleUiTests.csproj --server <server> --this
//   unison test samples/SampleUiTests/SampleUiTests.csproj --server <server> --this --param name=Grace
return await UnisonTestApp.RunAsync(args);

/// <summary>The Avalonia sample's tests.</summary>
public static class SampleTests
{
    [UnisonTest(
        "Greets by name",
        Description = "The sample greets whoever is written in its name box.",
        Scenario = "A user types their name and presses Greet.",
        Tags = ["smoke"]
    )]
    [Actor("user", Apps = ["sample"])]
    [UnisonParameter("name", "Ada", Description = "Who is greeted.")]
    public static async Task GreetsAsync(UnisonTestContext test)
    {
        string name = test.Parameter("name");
        UnisonActor user = await test.ActorAsync("user");
        await test.StepAsync("Start the sample");
        AutomatedApp app = await user.LaunchAsync("sample");
        await test.StepAsync("Write a name");
        await app.Ui.SetAsync("nameBox", name);
        await test.StepAsync("Greet");
        await app.Ui.ClickAsync("greetButton");
        await app.Ui.Expect("resultLabel").ToSayAsync($"Hello, {name}");
        await app.Ui.ExpectNoErrorsAsync();
    }

    [UnisonTest("Starts ungreeted", Description = "Nobody has been greeted when the sample starts.", Scenario = "Start-up", Tags = ["smoke"])]
    [Actor("user", Apps = ["sample"])]
    public static async Task StartsUngreetedAsync(UnisonTestContext test)
    {
        UnisonActor user = await test.ActorAsync("user");
        await test.StepAsync("Start the sample");
        AutomatedApp app = await user.LaunchAsync("sample");
        await test.StepAsync("Read the greeting");
        await app.Ui.Expect("resultLabel").ToSayAsync("Nobody greeted yet");
    }

    [UnisonTest(
        "Greets on each computer",
        Description = "Two samples greet different names, each on a computer of its own when the run has two, else side by side.",
        Scenario = "Two users at once."
    )]
    [Actor("user", Count = 2, Placement = ActorPlacement.Spread, Apps = ["sample"])]
    public static async Task GreetsOnEachComputerAsync(UnisonTestContext test)
    {
        string[] names = ["Ada", "Grace"];
        List<AutomatedApp> apps = [];
        await test.StepAsync("Start a sample per user");
        for (int i = 0; i < names.Length; i++)
            apps.Add(await (await test.ActorAsync("user", i)).LaunchAsync("sample"));
        test.Note($"Users on {string.Join(", ", test.AddressesOf("user").Distinct())}.");
        await test.StepAsync("Greet");
        for (int i = 0; i < names.Length; i++)
        {
            await apps[i].Ui.SetAsync("nameBox", names[i]);
            await apps[i].Ui.ClickAsync("greetButton");
        }
        for (int i = 0; i < names.Length; i++)
            await apps[i].Ui.Expect("resultLabel").ToSayAsync($"Hello, {names[i]}");
    }

    [UnisonTest(
        "Greets on a slow link",
        Description = "The sample still greets when every packet to and from it is 300 ms late and one in ten is lost.",
        Scenario = "A poor network between the driver and the app."
    )]
    [Actor("user", Apps = ["sample"], Elevated = true)]
    public static async Task GreetsOnASlowLinkAsync(UnisonTestContext test)
    {
        UnisonActor user = await test.ActorAsync("user");
        await test.StepAsync("Start the sample");
        AutomatedApp app = await user.LaunchAsync("sample");
        await test.StepAsync("Slow its link");
        // The driver reaches the app through its endpoint's port, on the computer's loopback. WinDivert comes from the
        // host's --windivert folder; a suite may carry it as an app (Clumsy's folder) and name it in WinDivert.
        try
        {
            await user.Computer.ApplyNetworkFaultAsync(
                new NetworkFault("slow", Ports: [app.Port], Loopback: true, LossPercent: 10, LatencyMs: 300)
            );
        }
        catch (Exception missing) when (missing.Message.Contains("WinDivert.dll", StringComparison.Ordinal))
        {
            test.Session.Skip("The computer has no WinDivert.");
        }
        try
        {
            await test.StepAsync("Greet");
            await app.Ui.SetAsync("nameBox", "Ada");
            await app.Ui.ClickAsync("greetButton");
            await app.Ui.Expect("resultLabel").ToSayAsync("Hello, Ada", within: TimeSpan.FromSeconds(30));
        }
        finally
        {
            await user.Computer.HealNetworkAsync("slow");
        }
    }
}
