using Unison.Driver;

namespace ROOT_NAMESPACE;

/// <summary>APP_NAME's own tests.</summary>
public static class AppTests
{
    [UnisonTest("APP_NAME opens", Description = "APP_NAME starts and shows CONTROL_NAME.", Scenario = "Start-up", Tags = ["smoke"])]
    [Actor("operator", Apps = ["APP_NAME"])]
    public static async Task OpensAsync(UnisonTestContext test)
    {
        UnisonActor actor = await test.ActorAsync("operator");
        await test.StepAsync("Launch APP_NAME");
        AutomatedApp app = await actor.LaunchAsync("APP_NAME");
        await test.StepAsync("Read CONTROL_NAME");
        string text = await app.Ui.TextAsync("CONTROL_NAME");
        test.Note($"{actor.Computer.Name}: \"{text}\"");
    }

    [UnisonTest("APP_NAME shows its controls", Description = "One test for each case: the control is there.", Scenario = "Start-up")]
    [UnisonCase("CONTROL_NAME")]
    [Actor("operator", Apps = ["APP_NAME"])]
    public static async Task ShowsAsync(UnisonTestContext test, string control)
    {
        UnisonActor actor = await test.ActorAsync("operator");
        await test.StepAsync("Launch APP_NAME");
        AutomatedApp app = await actor.LaunchAsync("APP_NAME");
        await test.StepAsync($"Read {control}");
        await app.Ui.Expect(control).ToExistAsync();
    }

    [UnisonTest(
        "Operator and supervisor see the same",
        Description = "Two actors: side by side on one computer, or on two computers of a server run.",
        Scenario = "Two positions"
    )]
    [Actor("operator", Apps = ["APP_NAME"])]
    [Actor("supervisor", Apps = ["APP_NAME"])]
    public static async Task BothSeeTheSameAsync(UnisonTestContext test)
    {
        await test.StepAsync("Launch APP_NAME on both");
        AutomatedApp operatorApp = await (await test.ActorAsync("operator")).LaunchAsync("APP_NAME");
        AutomatedApp supervisorApp = await (await test.ActorAsync("supervisor")).LaunchAsync("APP_NAME");
        await test.StepAsync("Compare CONTROL_NAME");
        string seen = await operatorApp.Ui.TextAsync("CONTROL_NAME");
        string also = await supervisorApp.Ui.TextAsync("CONTROL_NAME");
        if (seen != also)
            throw new InvalidOperationException($"The operator sees \"{seen}\", the supervisor \"{also}\".");
    }
}
