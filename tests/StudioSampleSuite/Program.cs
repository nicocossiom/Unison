using System.Threading.Tasks;
using Unison.Driver;

return await UnisonTests.RunAsync(args);

/// <summary>The sample's greeting, as the Studio's tests run it: two tests pass, one fails on purpose.</summary>
public static class GreetingTests
{
    [UnisonTest("Greets by name", Description = "The sample greets whoever is written in its name box.", Tags = ["smoke"])]
    [Actor("user", Apps = ["sample"])]
    [UnisonParameter("name", "Ada", Description = "Who is greeted.")]
    public static async Task GreetsByNameAsync(UnisonTestContext test)
    {
        string name = test.Parameter("name");
        AutomatedApp sample = await (await test.ComputerAsync("user")).LaunchAsync("sample");
        await test.StepAsync("Greet");
        await sample.Ui.SetAsync("nameBox", name);
        await sample.Ui.ClickAsync("greetButton");
        await sample.Ui.Expect("resultLabel").ToSayAsync($"Hello, {name}");
    }

    [UnisonTest("Starts ungreeted", Description = "Nobody has been greeted when the sample starts.", Tags = ["smoke"])]
    [Actor("user", Apps = ["sample"])]
    public static async Task StartsUngreetedAsync(UnisonTestContext test)
    {
        AutomatedApp sample = await (await test.ComputerAsync("user")).LaunchAsync("sample");
        await test.StepAsync("Read the greeting");
        await sample.Ui.Expect("resultLabel").ToSayAsync("Nobody greeted yet");
    }

    [UnisonTest("Says goodbye", Description = "Fails on purpose: the sample greets, it never says goodbye.")]
    [Actor("user", Apps = ["sample"])]
    public static async Task SaysGoodbyeAsync(UnisonTestContext test)
    {
        AutomatedApp sample = await (await test.ComputerAsync("user")).LaunchAsync("sample");
        await test.StepAsync("Greet");
        await sample.Ui.SetAsync("nameBox", "Ada");
        await sample.Ui.ClickAsync("greetButton");
        await test.StepAsync("Verify the farewell");
        await sample.Ui.Expect("resultLabel").ToSayAsync("Goodbye, Ada", within: System.TimeSpan.FromSeconds(2));
    }
}
