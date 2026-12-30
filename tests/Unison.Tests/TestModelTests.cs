using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Unison.Client;
using Unison.Driver;
using Unison.Machine;
using Unison.Protocol;
using Unison.Server;
using Xunit;

namespace Unison.Tests;

/// <summary>Declared tests of this assembly, which the tests below list and run; their bodies need no computer.</summary>
[Actor("observer", Placement = ActorPlacement.Together, Count = 3)]
public sealed class DeclaredSamples
{
    [UnisonTest("Needs nothing", Description = "Passes alone.", Tags = ["smoke"])]
    public static Task NeedsNothingAsync() => Task.CompletedTask;

    [UnisonTest("Operator and supervisor", Scenario = "Two positions")]
    [Actor("operator", Count = 2)]
    [Actor("supervisor")]
    public static Task TwoPositionsAsync(UnisonTestContext test)
    {
        Assert.Equal(2, test.AddressesOf("operator").Distinct().Count());
        Assert.Single(test.AddressesOf("supervisor"));
        Assert.Equal(3, test.AddressesOf("observer").Count);
        return Task.CompletedTask;
    }

    [UnisonTest("Shares the computer")]
    [Actor("operator", Count = 2)]
    [Actor("supervisor")]
    public static async Task SharesTheComputerAsync(UnisonTestContext test)
    {
        Assert.Single(test.AddressesOf("operator").Concat(test.AddressesOf("supervisor")).Distinct());
        Assert.Same(test.Session.ThisComputer, await test.ComputerAsync("operator", 1));
        Assert.Same(test.Session.ThisComputer, await test.ComputerAsync("supervisor"));
    }

    [UnisonTest("Needs a computer to itself")]
    [Actor("server", OwnComputer = true)]
    public static Task NeedsAComputerToItselfAsync() => Task.CompletedTask;

    [UnisonTest("Fails", Tags = ["broken"])]
    public static Task FailsAsync() => throw new InvalidOperationException("On purpose.");

    [UnisonTest("Faults the network")]
    [Actor("node", Elevated = true)]
    public static Task FaultsTheNetworkAsync() => Task.CompletedTask;

    /// <summary>The parameters the last run of "Takes parameters" read.</summary>
    public static string Read { get; private set; } = "";

    [UnisonTest("Takes parameters")]
    [UnisonParameter("mode", "fast", Choices = ["fast", "slow"], Description = "How it goes.")]
    [UnisonParameter("count", "3")]
    public static Task TakesParametersAsync(UnisonTestContext test)
    {
        Read = $"{test.Parameter("mode")} {test.NumberParameter("count")}";
        Assert.Throws<ArgumentException>(() => test.Parameter("other"));
        return Task.CompletedTask;
    }
}

public sealed class TestModelTests
{
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void Named_roles_share_one_or_use_separate_computers(int count)
    {
        TestActor[] roles =
        [
            .. Enumerable.Range(1, count).Select(i => new TestActor($"node{i}", Placement: ActorPlacement.Spread, Apps: ["tool"])),
        ];
        TestInfo test = new("test", "test", Actors: roles);
        Assert.Equal(1, test.ComputersNeeded);
        Assert.Equal(count, test.ComputersUsable);
        Assert.StartsWith($"1 to {count} computers:", ActorPlan.Describe(roles));
        var pins = roles.ToDictionary(role => role.Name, _ => (IReadOnlyList<string>)new[] { "this" });
        Assert.All(ActorPlan.Assign(roles, ["this"], pins).Placed!.Values, addresses => Assert.Equal("this", Assert.Single(addresses)));
        string[] slots = [.. roles.Select(role => role.Name + "-pc")];
        Assert.Equal(slots, ActorPlan.Assign(roles, slots).Placed!.Values.SelectMany(x => x));
        Assert.NotNull(ActorPlan.Assign(roles, ["this"], fits: (_, _) => false).Problem);
    }

    [Fact]
    public void Sharing_respects_exclusivity_and_system_filters()
    {
        TestActor dedicated = new("server", OwnComputer: true);
        TestActor nodes = new("nodes", 3, ActorPlacement.Spread);
        Assert.Equal((0, 0), ActorPlan.Requirements([]));
        Assert.Equal((2, 4), ActorPlan.Requirements([dedicated, nodes]));
        Assert.Null(ActorPlan.Assign([dedicated, nodes], ["pc"]).Placed);
        Assert.Equal(["b", "b", "b"], ActorPlan.Assign([dedicated, nodes], ["a", "b"]).Placed!["nodes"]);
        TestActor other = dedicated with { Name = "other" };
        Assert.Equal((2, 2), ActorPlan.Requirements([dedicated, other]));
        Assert.Null(ActorPlan.Share([dedicated, other], "pc").Placed);
        TestActor win = new("win", Os: "Windows");
        Assert.Equal((1, 4), ActorPlan.Requirements([win, nodes with { Os = "windows 11" }]));
        Assert.Equal((2, 4), ActorPlan.Requirements([win, nodes with { Os = "Linux" }]));
        Assert.Equal(
            (1, 4),
            ActorPlan.Requirements(
                [win, nodes with { Os = "26200" }],
                actor => "Windows 11 (26200)".Contains(actor.Os!, StringComparison.Ordinal)
            )
        );
    }

    private static TestActor Actor(string name, int count = 1, ActorPlacement placement = ActorPlacement.Apart) =>
        new(name, count, placement);

    private static string Root => new DirectoryInfo(AppContext.BaseDirectory).Parent!.Parent!.Parent!.Parent!.Parent!.FullName;

    private static string Configuration => new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;

    [Fact]
    [Trait("Speed", "Fast")]
    public void Actors_are_assigned_by_system_explicit_slots_placement_and_sharing()
    {
        // System matching.
        Dictionary<string, string> systems = new() { ["a"] = "Windows 10 (10.0.19045)", ["b"] = "Windows 11 (10.0.26200)" };
        bool Fits(TestActor actor, string computer) => actor.Os is null || systems[computer].Contains(actor.Os, StringComparison.Ordinal);
        (IReadOnlyDictionary<string, IReadOnlyList<string>>? placed, string? problem) = ActorPlan.Assign(
            [Actor("operator"), new TestActor("supervisor", Os: "Windows 11")],
            ["b", "a"],
            fits: Fits
        );
        Assert.Null(problem);
        Assert.Equal(["b"], placed!["supervisor"]);
        Assert.Equal(["a"], placed["operator"]);
        (_, problem) = ActorPlan.Assign([new TestActor("supervisor", 2, Os: "Windows 11")], ["a", "b"], fits: Fits);
        Assert.Equal("supervisor needs 2 computers with Windows 11; 1 of the 2 given has it.", problem);
        Assert.StartsWith("Windows", MachineMonitor.System(), StringComparison.Ordinal);

        // Explicit assignments, then free computers; unused explicit slots used last.
        Dictionary<string, IReadOnlyList<string>> assigned = new() { ["supervisor"] = ["c3"] };
        (placed, problem) = ActorPlan.Assign([Actor("operator", 2), Actor("supervisor")], ["c1", "c2", "c3"], assigned);
        Assert.Null(problem);
        Assert.Equal(["c1", "c2"], placed!["operator"]);
        Assert.Equal(["c3"], placed["supervisor"]);

        Dictionary<string, IReadOnlyList<string>> extraAssigned = new() { ["supervisor"] = ["c1"] };
        (placed, _) = ActorPlan.Assign([Actor("operator", 2)], ["c1", "c2"], extraAssigned);
        Assert.Equal(["c2", "c1"], placed!["operator"]);
        Assert.Equal("a=x,y;b=z", ActorPlan.Format(ActorPlan.Parse("a=x,y;b=z")));

        // Together placement and refusal when too few computers.
        (placed, _) = ActorPlan.Assign([Actor("crowd", 4, ActorPlacement.Together)], ["c1"]);
        Assert.Equal(["c1", "c1", "c1", "c1"], placed!["crowd"]);
        (placed, problem) = ActorPlan.Assign([Actor("operator", 2), Actor("supervisor")], ["c1", "c2"]);
        Assert.Null(placed);
        Assert.Contains("3 computers: operator ×2, supervisor", problem);

        // Spread placement.
        TestActor nodes = Actor("node", 3, ActorPlacement.Spread);
        Assert.Equal(["c1", "c2", "c3"], ActorPlan.Assign([nodes], ["c1", "c2", "c3", "c4"]).Placed!["node"]);
        Assert.Equal(["c1", "c2", "c1"], ActorPlan.Assign([nodes], ["c1", "c2"]).Placed!["node"]);
        Assert.Equal(["c1", "c1", "c1"], ActorPlan.Assign([nodes], ["c1"]).Placed!["node"]);
        (placed, problem) = ActorPlan.Assign([nodes, Actor("operator", 2)], ["c1", "c2", "c3", "c4"]);
        Assert.Null(problem);
        Assert.Equal(["c2", "c3"], placed!["operator"]);
        Assert.Equal(["c1", "c4", "c1"], placed["node"]);
        Assert.Equal("1 to 5 computers: node ×3 spread, operator ×2", ActorPlan.Describe([nodes, Actor("operator", 2)]));
        Assert.Equal("1 to 3 computers: node ×3 spread", ActorPlan.Describe([nodes]));
        TestInfo test = new("Spread", "Spread", Actors: [nodes]);
        Assert.Equal(1, test.ComputersNeeded);
        Assert.Equal(3, test.ComputersUsable);

        // Sharing one computer unless an actor requires OwnComputer.
        (placed, problem) = ActorPlan.Share([Actor("operator", 2), Actor("supervisor")], "pc");
        Assert.Null(problem);
        Assert.Equal(["pc", "pc"], placed!["operator"]);
        Assert.Equal(["pc"], placed["supervisor"]);
        (placed, problem) = ActorPlan.Assign([Actor("operator", 2), Actor("supervisor")], ["pc"]);
        Assert.Null(problem);
        Assert.Equal(["pc"], placed!.Values.SelectMany(each => each).Distinct());
        (placed, problem) = ActorPlan.Share([new TestActor("server", OwnComputer: true)], "pc");
        Assert.Equal(["pc"], placed!["server"]);
        (placed, problem) = ActorPlan.Share([new TestActor("server", OwnComputer: true), Actor("client")], "pc");
        Assert.Null(placed);
        Assert.Equal("server needs a computer to itself, and the test has 2 instances on one computer.", problem);
        Assert.Equal(2, new TestActor("server", 2, ActorPlacement.Together, OwnComputer: true).FewestComputers);
    }

    [Fact]
    [Trait("Speed", "Fast")]
    public void The_build_writes_the_same_manifest_the_runner_finds()
    {
        TestManifest built =
            SuiteBundle.ReadAssembly(typeof(DeclaredSamples).Assembly.Location)
            ?? throw new InvalidOperationException("No manifest was written.");
        Assert.Equal(SuiteKinds.Declared, built.Kind);
        IReadOnlyList<TestInfo> found = UnisonTests.Discover(typeof(DeclaredSamples).Assembly);
        Assert.Equal(
            JsonSerializer.Serialize(found.OrderBy(test => test.Id, StringComparer.Ordinal), Rpc.JsonOptions()),
            JsonSerializer.Serialize(built.Tests.Select(test => test with { Code = null, File = null, Line = null }), Rpc.JsonOptions())
        );
        TestInfo two = built.Tests.Single(test => test.Name == "Operator and supervisor");
        Assert.Equal($"{typeof(DeclaredSamples).FullName}.{nameof(DeclaredSamples.TwoPositionsAsync)}", two.Id);
        Assert.Equal("TestModelTests.cs", two.File);
        Assert.Equal(23, two.Line);
        Assert.StartsWith(
            "[UnisonTest(\"Operator and supervisor\", Scenario = \"Two positions\")]\n[Actor(\"operator\", Count = 2)]",
            two.Code
        );
        Assert.Contains("\n{\n    Assert.Equal(2,", two.Code, StringComparison.Ordinal);
        Assert.EndsWith("\n}", two.Code, StringComparison.Ordinal);
        Assert.Equal("Two positions", two.Scenario);
        Assert.Equal(1, two.ComputersNeeded);
        Assert.Equal(4, two.ComputersUsable);
        Assert.Equal(["smoke"], built.Tests.Single(test => test.Name == "Needs nothing").Tags);
        Assert.True(built.Tests.Single(test => test.Name == "Faults the network").Actors!.Single(actor => actor.Name == "node").Elevated);
    }

    [Fact]
    [Trait("Speed", "Fast")]
    public void A_bundle_of_the_library_kind_is_refused()
    {
        string bundle = Path.Combine(Path.GetTempPath(), $"unison-old-{Guid.NewGuid():N}.zip");
        try
        {
            using (
                System.IO.Compression.ZipArchive zip = System.IO.Compression.ZipFile.Open(
                    bundle,
                    System.IO.Compression.ZipArchiveMode.Create
                )
            )
            {
                using (StreamWriter run = new(zip.CreateEntry("run.json").Open()))
                    run.Write("{\"name\":\"Old\",\"program\":\"Old.dll\",\"arguments\":[],\"timeoutMinutes\":10,\"kind\":\"library\"}");
                using StreamWriter tests = new(zip.CreateEntry("tests.json").Open());
                tests.Write("{\"kind\":\"library\",\"tests\":[]}");
            }
            InvalidDataException refused = Assert.Throws<InvalidDataException>(() => SuiteBundle.Read(bundle));
            Assert.Contains("not supported", refused.Message, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(bundle);
        }
    }

    [Fact]
    [Trait("Speed", "Fast")]
    public void Parameters_of_several_tests_merge_and_values_are_checked()
    {
        TestInfo one = new("A", "A", Parameters: [new TestParameter("transport", "tcp", ["tcp", "udp", "tls"])]);
        TestInfo two = new(
            "B",
            "B",
            Parameters: [new TestParameter("transport", "udp", ["udp", "tls"]), new TestParameter("minutes", "3")]
        );
        IReadOnlyList<TestParameter> merged = RunParameters.Of([one, two]);
        Assert.Equal(["transport", "minutes"], merged.Select(each => each.Name));
        Assert.Equal(["udp", "tls"], merged[0].Choices!);
        Assert.Equal("", merged[0].Default);
        Assert.Equal("transport: each test's default", RunParameters.Describe(merged[0], null));
        Assert.Equal("transport=tls", RunParameters.Describe(merged[0], RunParameters.Parse(["TRANSPORT=tls"])));
        Assert.Equal("minutes=3", RunParameters.Describe(merged[1], null));
        Assert.Null(RunParameters.Problem(merged, RunParameters.Parse(["transport=TLS", "minutes=30"])));
        Assert.Equal("transport takes udp, tls; not tcp.", RunParameters.Problem(merged, RunParameters.Parse(["transport=tcp"])));
        Assert.Contains("they take: transport, minutes", RunParameters.Problem(merged, RunParameters.Parse(["size=1"])));
        Assert.Throws<ArgumentException>(() => RunParameters.Parse(["transport"]));
    }

    [Fact]
    [Trait("Speed", "Fast")]
    public async Task Declared_tests_run_filtered_share_local_computer_record_unrun_and_read_parameters()
    {
        string root = Directory.CreateTempSubdirectory("unison-declared-").FullName;
        try
        {
            SessionOptions Options(string sub)
            {
                string dir = Path.Combine(root, sub);
                Directory.CreateDirectory(dir);
                return new SessionOptions
                {
                    ResultsFolder = dir,
                    Recordings = ScreenRecordings.Never,
                    ScreenshotSteps = false,
                    Speed = RunSpeed.Full,
                };
            }

            // Filtered run with enough computers.
            SessionOptions passOptions = Options("pass");
            int exit = await UnisonTests.RunAsync(
                typeof(DeclaredSamples).Assembly,
                [
                    "--tag",
                    "smoke",
                    "--test",
                    "Operator and supervisor",
                    "--computer",
                    "a",
                    "--computer",
                    "b",
                    "--computer",
                    "c",
                    "--computer",
                    "d",
                ],
                passOptions
            );
            Assert.Equal(0, exit);
            Assert.Equal(
                ["Passed", "Passed"],
                Results(passOptions.ResultsFolder!).GetProperty("tests").EnumerateArray().Select(t => t.GetProperty("outcome").GetString())
            );

            // Too few computers records NotRun alongside Failed and fails even alone.
            SessionOptions mixedOptions = Options("mixed");
            exit = await UnisonTests.RunAsync(
                typeof(DeclaredSamples).Assembly,
                ["--test", "Operator and supervisor", "--test", "Fails", "--computer", "a", "--computer", "b"],
                mixedOptions
            );
            Assert.Equal(1, exit);
            JsonElement[] mixedTests = [.. Results(mixedOptions.ResultsFolder!).GetProperty("tests").EnumerateArray()];
            Assert.Equal("NotRun", mixedTests[0].GetProperty("outcome").GetString());
            Assert.Contains("4 computers", mixedTests[0].GetProperty("error").GetString());
            Assert.Equal("Failed", mixedTests[1].GetProperty("outcome").GetString());

            SessionOptions notRunOnly = Options("notrun");
            exit = await UnisonTests.RunAsync(
                typeof(DeclaredSamples).Assembly,
                ["--test", "Operator and supervisor", "--computer", "a", "--computer", "b"],
                notRunOnly
            );
            Assert.Equal(1, exit);
            Assert.Equal("NotRun", Results(notRunOnly.ResultsFolder!).GetProperty("tests")[0].GetProperty("outcome").GetString());

            // No computer given puts every actor on the local one and skips tests that cannot share it.
            SessionOptions localOptions = Options("local");
            exit = await UnisonTests.RunAsync(
                typeof(DeclaredSamples).Assembly,
                ["--test", "Shares the computer", "--test", "Needs a computer to itself", "--test", "Faults the network"],
                localOptions
            );
            Assert.Equal(0, exit);
            JsonElement[] localTests = [.. Results(localOptions.ResultsFolder!).GetProperty("tests").EnumerateArray()];
            Assert.Equal("Passed", localTests[0].GetProperty("outcome").GetString());
            Assert.Equal("Skipped", localTests[1].GetProperty("outcome").GetString());
            Assert.Contains("server needs a computer to itself", localTests[1].GetProperty("error").GetString());
            bool elevated = new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent()).IsInRole(
                System.Security.Principal.WindowsBuiltInRole.Administrator
            );
            Assert.Equal(elevated ? "Passed" : "Skipped", localTests[2].GetProperty("outcome").GetString());

            // Parameters: defaults, overrides and invalid arguments.
            SessionOptions paramOptions = Options("params");
            Assert.Equal(
                0,
                await UnisonTests.RunAsync(typeof(DeclaredSamples).Assembly, ["--test", "Takes parameters", "--computer", "a"], paramOptions)
            );
            Assert.Equal("fast 3", DeclaredSamples.Read);
            Assert.Equal(
                0,
                await UnisonTests.RunAsync(
                    typeof(DeclaredSamples).Assembly,
                    ["--test", "Takes parameters", "--computer", "a", "--param", "mode=SLOW", "--param", "count=7"],
                    paramOptions
                )
            );
            Assert.Equal("SLOW 7", DeclaredSamples.Read);
            Assert.Equal(
                2,
                await UnisonTests.RunAsync(
                    typeof(DeclaredSamples).Assembly,
                    ["--test", "Takes parameters", "--param", "mode=odd"],
                    paramOptions
                )
            );
            Assert.Equal(
                2,
                await UnisonTests.RunAsync(typeof(DeclaredSamples).Assembly, ["--test", "Takes parameters", "--param", "size=9"], paramOptions)
            );
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static JsonElement Results(string folder)
    {
        string file = Directory.GetFiles(folder, "results.json", SearchOption.AllDirectories).Single();
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(file));
        return document.RootElement.Clone();
    }
}

/// <summary>Server suite, setup, computer, upload and monitoring APIs.</summary>
[Collection(HostCollection.Name)]
public sealed class ServerModelTests
{
    [Fact]
    public async Task The_server_manages_lab_computers_uploads_suites_setups_apps_and_run_plans()
    {
        string folder = Directory.CreateTempSubdirectory("unison-server-").FullName;
        string files = Directory.CreateTempSubdirectory("unison-suite-").FullName;
        string app = Directory.CreateTempSubdirectory("unison-app-").FullName;
        try
        {
            File.WriteAllText(
                Path.Combine(folder, "server.json"),
                JsonSerializer.Serialize(new ServerConfig(0, null, Local: true, Name: "Kept", ThisComputer: true), Rpc.JsonOptions())
            );
            using AutomationServer server = new(folder);
            using ServerClient client = await ServerClient.ConnectAsync($"127.0.0.1:{server.Port}", null, null, server.Fingerprint);

            // Lab computer CRUD and validation.
            await client.Server.SetLabComputerAsync(null, new LabComputer(" lab-1 ", "10.0.0.5", "tester", 2222, ""));
            Assert.Equal(new LabComputer("lab-1", "10.0.0.5", "tester", 2222), Assert.Single(await client.Server.LabComputersAsync()));
            Assert.Equal(["lab-1"], (await client.Server.InfoAsync()).Computers);
            Assert.Contains(await client.Server.ComputersAsync(), each => each is { Name: "lab-1", Kind: "lab" });

            await client.Server.SetLabComputerAsync("lab-1", new LabComputer("lab-2"));
            Assert.Equal(new LabComputer("lab-2"), Assert.Single(await client.Server.LabComputersAsync()));
            string saved = File.ReadAllText(Path.Combine(folder, "server.json"));
            Assert.Contains("\"Kept\"", saved, StringComparison.Ordinal);
            Assert.DoesNotContain("lab-1", saved, StringComparison.Ordinal);

            await Assert.ThrowsAnyAsync<Exception>(() => client.Server.SetLabComputerAsync(null, new LabComputer("LAB-2")));
            await Assert.ThrowsAnyAsync<Exception>(() => client.Server.SetLabComputerAsync(null, new LabComputer("win11:1")));
            await Assert.ThrowsAnyAsync<Exception>(() => client.Server.SetLabComputerAsync(null, new LabComputer("lab-3", Port: 0)));

            LabComputerCheck check = await client.Server.CheckLabComputerAsync(new LabComputer("nowhere", "127.0.0.1", Port: 1));
            Assert.NotNull(check.Problem);

            await client.Server.SetLabComputerAsync("lab-2", new LabComputer("lab-1"));

            // Chunked upload succeeds even while another process holds a shared read handle on the file.
            using (MemoryStream scannedBundle = new())
            {
                SuiteBundle.Write(
                    files,
                    new BundleManifest("Scanned", "cmd.exe", ["/c", "exit", "0"], Kind: SuiteKinds.Declared),
                    new TestManifest(SuiteKinds.Declared, []),
                    scannedBundle
                );
                byte[] bytes = scannedBundle.ToArray();
                string upload = await client.Server.BeginUploadAsync(bytes.Length);
                using (
                    new FileStream(
                        Path.Combine(folder, "uploads", upload + ".zip"),
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete
                    )
                )
                {
                    for (int at = 0; at < bytes.Length; at += 1024)
                        await client.Server.UploadPartAsync(upload, at, bytes[at..Math.Min(at + 1024, bytes.Length)]);
                    string sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
                    Assert.Equal("Scanned", (await client.Server.AddSuiteAsync(upload, sha256)).Name);
                }
            }
            await client.Server.DeleteSuiteAsync("Scanned");

            // Suites, setups, planning, parameters, OS matching and spread actors.
            TestManifest manifest = new(SuiteKinds.Declared, UnisonTests.Discover(typeof(DeclaredSamples).Assembly));
            using (MemoryStream bundle = new())
            {
                SuiteBundle.Write(
                    files,
                    new BundleManifest("Samples", "cmd.exe", ["/c", "exit", "0"], Kind: SuiteKinds.Declared),
                    manifest,
                    bundle
                );
                bundle.Position = 0;
                ServerSuite suite = await client.AddSuiteAsync(bundle);
                Assert.Equal("Samples", suite.Name);
                Assert.Equal("1", suite.Latest!.Version);
                Assert.Equal(2, suite.Latest.ComputersNeeded);
                Assert.Equal(4, suite.Latest.ComputersUsable);
                bundle.Position = 0;
                Assert.Single((await client.AddSuiteAsync(bundle)).Versions);
                Assert.Equal(UnisonTests.Discover(typeof(DeclaredSamples).Assembly).Count, (await client.Server.TestsAsync("Samples")).Count);
            }

            ServerSetup savedSetup = await client.Server.SaveSetupAsync(
                new ServerSetup("pair", ThisComputer: true, Computers: ["lab-1"], Actors: [new ActorAssignment("supervisor", ["this"])])
            );
            Assert.Equal(Environment.UserName, savedSetup.Owner);
            Assert.Equal(["this", "lab-1"], (await client.Server.SetupsAsync()).Single().Slots());
            Assert.Equal(["pair"], (await client.Server.InfoAsync()).Setups);

            RunPlan small = await client.Server.PlanAsync(
                new RunRequest("Samples", Filter: new TestFilter(Tags: ["smoke"]), Setup: "pair")
            );
            Assert.Null(small.Problem);
            Assert.Equal(1, small.ComputersNeeded);
            Assert.Equal(["this"], small.Computers);

            RunRequest takes = new(
                "Samples",
                Filter: new TestFilter(["Takes parameters"]),
                Setup: "pair",
                Parameters: new Dictionary<string, string> { ["mode"] = "slow" }
            );
            RunPlan withParameters = await client.Server.PlanAsync(takes);
            Assert.Null(withParameters.Problem);
            Assert.Equal(["mode", "count"], withParameters.Parameters!.Select(each => each.Name));
            Assert.Equal(
                "mode takes fast, slow; not odd.",
                (await client.Server.PlanAsync(takes with { Parameters = new Dictionary<string, string> { ["mode"] = "odd" } })).Problem
            );
            Assert.Contains(
                "No test chosen takes the parameter mode",
                (await client.Server.PlanAsync(takes with { Filter = new TestFilter(Tags: ["smoke"]) })).Problem
            );

            RunPlan big = await client.Server.PlanAsync(new RunRequest("Samples", Setup: "pair"));
            Assert.Contains("needs 4 computers", big.Problem);
            Assert.Contains("has 2 (this computer, lab-1)", big.Problem);
            Assert.Equal(
                "The server has no run nowhere.",
                (await client.Server.PlanAsync(new RunRequest("", RerunFailed: "nowhere"))).Problem
            );
            StreamJsonRpc.RemoteInvocationException refused = await Assert.ThrowsAsync<StreamJsonRpc.RemoteInvocationException>(() =>
                client.Server.StartRunAsync(new RunRequest("Samples", Setup: "pair"))
            );
            Assert.Contains("needs 4 computers", refused.Message);

            RunPlan adHoc = await client.Server.PlanAsync(
                new RunRequest(
                    "Samples",
                    Filter: new TestFilter(["Needs nothing"]),
                    Computers: new ServerSetup("", Vms: [new SetupVms("nowhere", 1)])
                )
            );
            Assert.Contains("no virtual machine pool \"nowhere\"", adHoc.Problem);

            // OS check.
            using (MemoryStream old = new())
            {
                SuiteBundle.Write(
                    files,
                    new BundleManifest("Old", "cmd.exe", ["/c", "exit", "0"], Kind: SuiteKinds.Declared),
                    new TestManifest(
                        SuiteKinds.Declared,
                        [new TestInfo("Old.Test", "Old system", Actors: [new TestActor("operator", Os: "Windows 3.1")])]
                    ),
                    old
                );
                old.Position = 0;
                await client.AddSuiteAsync(old);
            }
            RunPlan wrongSystem = await client.Server.PlanAsync(new RunRequest("Old", Computers: new ServerSetup("", ThisComputer: true)));
            Assert.Contains("operator needs a computer with Windows 3.1; 0 of the 1 given have it.", wrongSystem.Problem);
            await Assert.ThrowsAsync<StreamJsonRpc.RemoteInvocationException>(() =>
                client.Server.StartRunAsync(new RunRequest("Old", Computers: new ServerSetup("", ThisComputer: true)))
            );
            Assert.Null(
                (await client.Server.PlanAsync(new RunRequest("Old", Computers: new ServerSetup("", Computers: ["lab-1"])))).Problem
            );
            await client.Server.DeleteSuiteAsync("Old");

            using (MemoryStream roles = new())
            {
                TestActor[] actors = [new("nodeA", Placement: ActorPlacement.Spread), new("nodeB", Placement: ActorPlacement.Spread)];
                SuiteBundle.Write(
                    files,
                    new BundleManifest("Roles", "cmd.exe", [], Kind: SuiteKinds.Declared),
                    new TestManifest(SuiteKinds.Declared, [new TestInfo("Roles.Test", "Nodes", Actors: actors)]),
                    roles
                );
                roles.Position = 0;
                await client.AddSuiteAsync(roles);
                RunPlan shared = await client.Server.PlanAsync(
                    new RunRequest(
                        "Roles",
                        Computers: new ServerSetup(
                            "",
                            ThisComputer: true,
                            Actors: [new ActorAssignment("nodeA", ["this"]), new ActorAssignment("nodeB", ["this"])]
                        )
                    )
                );
                Assert.Null(shared.Problem);
                Assert.Equal(1, shared.ComputersNeeded);
                Assert.Equal(["this"], shared.Computers);
                RunPlan pinned = await client.Server.PlanAsync(
                    new RunRequest(
                        "Roles",
                        Computers: new ServerSetup(
                            "",
                            ThisComputer: true,
                            Computers: ["lab-1"],
                            Actors: [new ActorAssignment("nodeA", ["this"]), new ActorAssignment("nodeB", ["this"])]
                        )
                    )
                );
                Assert.Null(pinned.Problem);
                Assert.Equal(["this"], pinned.Computers);
                RunPlan separate = await client.Server.PlanAsync(new RunRequest("Roles", Setup: "pair"));
                Assert.Null(separate.Problem);
                Assert.Equal(1, separate.ComputersNeeded);
                Assert.Equal(["this", "lab-1"], separate.Computers);
                await client.Server.DeleteSuiteAsync("Roles");
            }

            // Spread actor planning.
            using (MemoryStream spread = new())
            {
                SuiteBundle.Write(
                    files,
                    new BundleManifest("Spread", "cmd.exe", ["/c", "exit", "0"], Kind: SuiteKinds.Declared),
                    new TestManifest(
                        SuiteKinds.Declared,
                        [new TestInfo("Spread.Test", "Nodes", Actors: [new TestActor("node", 3, ActorPlacement.Spread)])]
                    ),
                    spread
                );
                spread.Position = 0;
                await client.AddSuiteAsync(spread);
            }
            RunPlan wide = await client.Server.PlanAsync(
                new RunRequest("Spread", Computers: new ServerSetup("", ThisComputer: true, Computers: ["lab-1"]))
            );
            Assert.Null(wide.Problem);
            Assert.Equal(1, wide.ComputersNeeded);
            Assert.Equal(["this", "lab-1"], wide.Computers);
            RunPlan narrow = await client.Server.PlanAsync(new RunRequest("Spread", Computers: new ServerSetup("", ThisComputer: true)));
            Assert.Null(narrow.Problem);
            Assert.Equal(["this"], narrow.Computers);
            await client.Server.DeleteSuiteAsync("Spread");

            // Carried apps in a suite bundle.
            File.WriteAllText(Path.Combine(app, "tool.exe"), "");
            File.WriteAllText(Path.Combine(app, "tool.dll"), "");
            TestManifest toolManifest = new(
                SuiteKinds.Declared,
                [new TestInfo("Uses.Tool", "Uses the tool", Actors: [new TestActor("user", Apps: ["tool"])])]
            );
            RunRequest here = new("Tools", Computers: new ServerSetup("", ThisComputer: true));
            async Task<RunPlan> PlanWith(IReadOnlyList<BundleApp>? apps)
            {
                using MemoryStream bundle = new();
                SuiteBundle.Write(
                    files,
                    new BundleManifest("Tools", "cmd.exe", ["/c", "exit", "0"], Kind: SuiteKinds.Declared, Apps: apps),
                    toolManifest,
                    bundle,
                    new Dictionary<string, string> { ["tool"] = app }
                );
                if (apps is not null)
                {
                    bundle.Position = 0;
                    using System.IO.Compression.ZipArchive zip = new(bundle, System.IO.Compression.ZipArchiveMode.Read, true);
                    Assert.NotNull(zip.GetEntry("apps/tool/tool.exe"));
                    Assert.NotNull(zip.GetEntry("apps/tool/tool.dll"));
                }
                bundle.Position = 0;
                await client.AddSuiteAsync(bundle);
                return await client.Server.PlanAsync(here);
            }

            Assert.Contains("needs the app tool for user: the suite does not carry it", (await PlanWith(null)).Problem);
            RunPlan carried = await PlanWith([new BundleApp("tool", "tool.exe")]);
            Assert.Null(carried.Problem);
            Assert.Equal(["this"], carried.Computers);
            await client.Server.DeleteSuiteAsync("Tools");

            // Clean up setup, suite and lab computer.
            await client.Server.DeleteSetupAsync("pair");
            Assert.Empty(await client.Server.SetupsAsync());
            await client.Server.DeleteSuiteAsync("Samples");
            Assert.Empty(await client.Server.SuitesAsync());
            await client.Server.RemoveLabComputerAsync("lab-1");
            Assert.Empty(await client.Server.LabComputersAsync());
        }
        finally
        {
            Directory.Delete(folder, true);
            Directory.Delete(files, true);
            Directory.Delete(app, true);
        }
    }
}

/// <summary>Machine monitoring samples the server computer over time.</summary>
[Collection(HostCollection.Name)]
public sealed class ServerMonitoringTests
{
    [Fact]
    public async Task The_server_samples_its_computer_and_sends_only_new_samples()
    {
        string folder = Directory.CreateTempSubdirectory("unison-server-").FullName;
        try
        {
            File.WriteAllText(
                Path.Combine(folder, "server.json"),
                JsonSerializer.Serialize(new ServerConfig(0, null, Local: true), Rpc.JsonOptions())
            );
            using AutomationServer server = new(folder);
            using ServerClient client = await ServerClient.ConnectAsync($"127.0.0.1:{server.Port}", null, null, server.Fingerprint);
            IReadOnlyList<MachineSample> first = [];
            for (int tries = 0; first.Count == 0 && tries < 50; tries++)
            {
                first = await client.Server.SamplesAsync(null, 0, 10);
                if (first.Count == 0)
                    await Task.Delay(100);
            }
            MachineSample sample = Assert.Single(first);
            Assert.InRange(sample.Cpu, 0, 100);
            Assert.True(sample.MemoryTotalMB > 0 && sample.MemoryUsedMB > 0 && sample.MemoryUsedMB <= sample.MemoryTotalMB);
            Assert.NotEmpty(sample.Disks);
            Assert.True(sample.Processes > 0);
            Assert.Empty(await client.Server.SamplesAsync(null, sample.UtcTicks, 10));
            await Task.Delay(MachineWatch.Every + TimeSpan.FromMilliseconds(500));
            MachineSample next = Assert.Single(await client.Server.SamplesAsync(null, sample.UtcTicks, 10));
            Assert.True(next.UtcTicks > sample.UtcTicks);
            await Assert.ThrowsAnyAsync<Exception>(() => client.Server.SamplesAsync("no-such-computer", 0, 10));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }
}
