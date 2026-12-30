using Unison.Driver;

namespace Unison.Studio.UiTests;

/// <summary>Starting the Studio and connecting it to a server: its own on this computer, or one added by its address.</summary>
[Actor("tester", Apps = ["studio"])]
public static class StartingTests
{
    [UnisonTest(
        "S01.01 Starts its own server and connects",
        Description = "Started for the first time, the Studio starts a server of its own on this computer and connects to it.",
        Scenario = "Starting and connecting",
        Tags = ["smoke"]
    )]
    public static async Task StartsItsOwnServerAsync(UnisonTestContext test)
    {
        StudioHome home = StudioHome.Create("first-start");
        await test.StepAsync("Start the Studio for the first time");
        AutomatedApp studio = await home.LaunchStudioAsync(await test.ComputerAsync("tester"));

        await test.StepAsync("See it connected to this computer's server");
        await studio.Ui.Expect("ServerName").ToSayAsync("This computer");
        await studio.Ui.Expect("ConnectionState").ToSayAsync("Connected", within: TimeSpan.FromSeconds(60));
        await studio.Ui.Expect("ServerWhere").ToSayAsync("On this computer");
        ServerAddress server = Check.NotNull(home.LocalServer, "The local server wrote no server.address.");
        Check.StartsWith("127.0.0.1:", server.Address);
        await studio.Ui.ExpectNoErrorsAsync();
    }

    [UnisonTest(
        "S01.02 Trusts a server by its fingerprint and connects",
        Description = "A server added by its address shows its certificate's fingerprint, and is trusted only once the tester agrees.",
        Scenario = "Starting and connecting"
    )]
    public static async Task TrustsAServerAsync(UnisonTestContext test)
    {
        await using TestServer server = await TestServer.StartAsync(test, "Lab");
        StudioHome home = StudioHome.Create("add-server");
        AutomatedApp studio = await home.LaunchStudioAsync(await test.ComputerAsync("tester"));
        await studio.Ui.Expect("ConnectionState").ToSayAsync("Connected", within: TimeSpan.FromSeconds(60));

        await test.StepAsync("Add the server by its address");
        await studio.Ui.ClickAsync("TitleServer");
        await studio.Ui.ClickAsync("AddServerItem");
        await studio.Ui.SetAsync("FormNameBox", "Lab");
        await studio.Ui.SetAsync("FormAddressBox", server.Address);
        await studio.Ui.ClickAsync("SubmitForm");

        await test.StepAsync("Compare the fingerprint it shows");
        string shown = await test.WaitForAsync(
            () => studio.Ui.TextAsync("ServerFingerprint"),
            fingerprint => fingerprint.Length > 0,
            "the server's fingerprint"
        );
        Check.Equal(server.Fingerprint.ToLowerInvariant(), shown.ToLowerInvariant());
        await studio.Ui.Expect("SubmitForm").ToShowAsync("Trust and connect");
        await studio.Ui.Expect("SubmitForm").ToBeInsideAsync("SignInCard");
        Check.False(home.KnownServers.ContainsKey(server.Address));

        await test.StepAsync("Trust it and connect");
        await studio.Ui.ClickAsync("SubmitForm");
        await studio.Ui.Expect("SignInCard").ToBeGoneAsync();
        await studio.Ui.Expect("ServerName").ToSayAsync("Lab");
        await studio.Ui.Expect("ConnectionState").ToSayAsync("Connected");
        await studio.Ui.Expect("ServerWhere").ToSayAsync(server.Address);
        Check.Equal(server.Fingerprint.ToLowerInvariant(), home.KnownServers[server.Address].ToLowerInvariant());
        await studio.Ui.ExpectNoErrorsAsync();
    }

    [UnisonTest(
        "S01.03 Connects again to the server shown last",
        Description = "A server the Studio trusted before is connected to at start, without asking again.",
        Scenario = "Starting and connecting"
    )]
    public static async Task ConnectsAgainAsync(UnisonTestContext test)
    {
        await using TestServer server = await TestServer.StartAsync(test, "Lab");
        StudioHome home = StudioHome.Create("known-server");
        home.RememberServer("Lab", server.Address, server.Fingerprint);

        await test.StepAsync("Start the Studio");
        AutomatedApp studio = await home.LaunchStudioAsync(await test.ComputerAsync("tester"));

        await test.StepAsync("See it connected to the server it showed last");
        await studio.Ui.Expect("ServerName").ToSayAsync("Lab");
        await studio.Ui.Expect("ConnectionState").ToSayAsync("Connected", within: TimeSpan.FromSeconds(30));
        await studio.Ui.Expect("SignInCard").ToStayGoneAsync(TimeSpan.FromSeconds(2));
        await studio.Ui.ExpectNoErrorsAsync();
    }

    [UnisonAfterAll]
    public static void CleanUp() => StudioHome.CleanUp();
}
