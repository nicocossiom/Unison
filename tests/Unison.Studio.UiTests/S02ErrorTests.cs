using System.Net;
using System.Net.Sockets;
using Unison.Driver;

namespace Unison.Studio.UiTests;

/// <summary>What the Studio says when a server cannot be used: not reached, no address, a certificate that changed.</summary>
[Actor("tester", Apps = ["studio"])]
public static class ErrorTests
{
    private static StudioHome _home = null!;
    private static AutomatedApp _studio = null!;

    [UnisonBeforeAll]
    public static async Task StartAsync(UnisonTestContext test)
    {
        _home = StudioHome.Create("errors");
        _studio = await _home.LaunchStudioAsync(await test.ComputerAsync("tester"));
        await _studio.Ui.Expect("ConnectionState").ToSayAsync("Connected", within: TimeSpan.FromSeconds(60));
    }

    [UnisonTest(
        "S02.01 Asks for an address",
        Description = "Connecting with no address says what an address is, and the dialog stays open.",
        Scenario = "Error states"
    )]
    public static async Task AsksForAnAddressAsync(UnisonTestContext test)
    {
        await test.StepAsync("Connect with no address");
        await OpenAddServerAsync();
        await _studio.Ui.ClickAsync("SubmitForm");

        await test.StepAsync("Read why not");
        await _studio.Ui.Expect("FormError").ToSayAsync("An address is needed: a name or IP, and :port when it is not 47950.");
        await _studio.Ui.Expect("SignInCard").ToBeVisibleAsync();
        await _studio.Ui.ClickAsync("CancelForm");
        await _studio.Ui.Expect("SignInCard").ToBeGoneAsync();
    }

    [UnisonTest(
        "S02.02 Says a server is not reached",
        Description = "A server that does not answer at its address is reported as not reached.",
        Scenario = "Error states"
    )]
    public static async Task SaysNotReachedAsync(UnisonTestContext test)
    {
        await test.StepAsync("Connect to a port nothing listens on");
        await OpenAddServerAsync();
        await _studio.Ui.SetAsync("FormAddressBox", $"127.0.0.1:{UnusedPort()}");
        await _studio.Ui.ClickAsync("SubmitForm");

        await test.StepAsync("Read why not");
        await _studio.Ui.Expect("FormError").ToSayAsync("Not reached. Check the address, and that the server runs.");
        await _studio.Ui.Expect("ServerFingerprint").ToStayGoneAsync(TimeSpan.FromSeconds(1));
        await _studio.Ui.ClickAsync("CancelForm");
    }

    [UnisonTest(
        "S02.03 Does not trust a server it was not told to",
        Description = "Closing the dialog when a new server shows its fingerprint leaves it untrusted.",
        Scenario = "Error states"
    )]
    public static async Task DoesNotTrustAsync(UnisonTestContext test)
    {
        await using TestServer server = await TestServer.StartAsync(test, "Unknown");
        await test.StepAsync("Connect to a server never seen");
        await OpenAddServerAsync();
        await _studio.Ui.SetAsync("FormAddressBox", server.Address);
        await _studio.Ui.ClickAsync("SubmitForm");
        await _studio.Ui.Expect("SubmitForm").ToShowAsync("Trust and connect");

        await test.StepAsync("Cancel instead of trusting it");
        await _studio.Ui.ClickAsync("CancelForm");
        await _studio.Ui.Expect("SignInCard").ToBeGoneAsync();
        Check.False(_home.KnownServers.ContainsKey(server.Address));
        Check.DoesNotContain(server.Address, _home.Setting("servers"));
    }

    [UnisonTest(
        "S02.04 Refuses a server whose certificate changed",
        Description = "A server known by another fingerprint is not connected to, and the Studio says what it shows instead.",
        Scenario = "Error states"
    )]
    public static async Task RefusesAChangedCertificateAsync(UnisonTestContext test)
    {
        await using TestServer server = await TestServer.StartAsync(test, "Lab");
        StudioHome home = StudioHome.Create("changed-certificate");
        home.RememberServer("Lab", server.Address, new string('0', 64));

        await test.StepAsync("Start a Studio that knows the server by another fingerprint");
        AutomatedApp studio = await home.LaunchStudioAsync(await test.ComputerAsync("tester"));

        await test.StepAsync("See it refuse the server");
        await studio.Ui.Expect("Notices").ToShowAsync($"Lab: {server.Address} does not have the certificate expected.");
        await studio.Ui.Expect("Notices").ToShowAsync(server.Fingerprint.ToLowerInvariant());
        await studio.Ui.Expect("ConnectionState").ToSayAsync("Not connected");
        await test.StaysTrueAsync(
            async () => await studio.Ui.TextAsync("ConnectionState") == "Not connected",
            "the Studio stays disconnected",
            TimeSpan.FromSeconds(3)
        );
    }

    [UnisonAfterAll]
    public static void CleanUp() => StudioHome.CleanUp();

    private static async Task OpenAddServerAsync()
    {
        await _studio.Ui.ClickAsync("TitleServer");
        await _studio.Ui.ClickAsync("AddServerItem");
        await _studio.Ui.Expect("SignInCard").ToBeVisibleAsync();
    }

    private static int UnusedPort()
    {
        using TcpListener probe = new(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }
}
