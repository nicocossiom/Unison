using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Unison.Client;
using Unison.Driver;
using Unison.Protocol;
using Unison.Server;
using Xunit;

namespace Unison.Tests;

/// <summary>What the server takes from a run request into the order, and how it reads attempts back from a run's results.</summary>
[Trait("Speed", "Fast")]
public sealed class RunOptionsTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("unison-run-options-").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    [Fact]
    public void The_planner_carries_retries_test_timeout_and_fail_fast_into_the_order()
    {
        string files = Directory.CreateDirectory(Path.Combine(_folder, "files")).FullName;
        File.WriteAllText(Path.Combine(files, "a.txt"), "a");
        string bundle = Path.Combine(_folder, "bundle.zip");
        using (FileStream into = File.Create(bundle))
        {
            SuiteBundle.Write(
                files,
                new BundleManifest("Options", "cmd.exe", ["/c", "exit", "0"], Kind: SuiteKinds.Declared),
                new TestManifest(
                    SuiteKinds.Declared,
                    [new TestInfo("Options.Plain", "Plain"), new TestInfo("Options.Manual", "Manual", Explicit: true)]
                ),
                into
            );
        }
        SuiteStore suites = new(_folder);
        suites.Add(bundle, "abc", "tester");
        SetupStore setups = new(_folder);
        ServerConfig config = new(0, null);
        ServerSetup computers = new("", ThisComputer: true);

        (RunPlan plan, RunOrder? order) = RunPlanner.Plan(
            new RunRequest("Options", Computers: computers, Retries: 2, TestTimeoutSeconds: 30, FailFast: true),
            suites,
            setups,
            config,
            true
        );
        Assert.Null(plan.Problem);
        Assert.Equal(2, order!.Retries);
        Assert.Equal(30, order.TestTimeoutSeconds);
        Assert.True(order.FailFast);
        Assert.Equal(["Options.Plain"], order.Tests.Select(test => test.Id));

        (_, RunOrder? plain) = RunPlanner.Plan(new RunRequest("Options", Computers: computers), suites, setups, config, true);
        Assert.Null(plain!.Retries);
        Assert.Null(plain.TestTimeoutSeconds);
        Assert.False(plain.FailFast);

        (_, RunOrder? named) = RunPlanner.Plan(
            new RunRequest("Options", Filter: new TestFilter(["Options.Manual"]), Computers: computers),
            suites,
            setups,
            config,
            true
        );
        Assert.Equal(["Options.Manual"], named!.Tests.Select(test => test.Id));
    }

    [Fact]
    public void A_retried_test_reads_back_as_its_last_attempt_and_the_failed_ones_name_a_rerun()
    {
        string run = Path.Combine(_folder, "run");
        Directory.CreateDirectory(Path.Combine(run, "results", "s1"));
        File.WriteAllText(
            Path.Combine(run, "results", "s1", "results.json"),
            """
            {
              "tests": [
                { "id": "T.Flaky", "name": "Flaky", "outcome": "Failed", "durationMs": 5, "error": "first", "attempt": 1 },
                { "id": "T.Solid", "name": "Solid", "outcome": "Passed", "durationMs": 5 },
                { "id": "T.Flaky", "name": "Flaky", "outcome": "Passed", "durationMs": 7, "attempt": 2 },
                { "id": "T.Broken", "name": "Broken", "outcome": "Failed", "durationMs": 5, "error": "no", "attempt": 1 },
                { "id": "T.Broken", "name": "Broken", "outcome": "Failed", "durationMs": 5, "error": "still", "attempt": 2 }
              ]
            }
            """
        );
        RunOrder order = new(
            "T",
            "1",
            SuiteKinds.Declared,
            new TestFilter(),
            [
                new TestInfo("T.Flaky", "Flaky"),
                new TestInfo("T.Solid", "Solid"),
                new TestInfo("T.Broken", "Broken"),
                new TestInfo("T.Late", "Late"),
            ],
            new ServerSetup("", ThisComputer: true),
            ["this"],
            [],
            5
        );

        IReadOnlyList<RunTest> tests = RunResults.Read(run, order, "Failed");

        Assert.Equal(["T.Flaky", "T.Solid", "T.Broken", "T.Late"], tests.Select(test => test.Id));
        Assert.Equal(("Passed", 2), (tests[0].Outcome, tests[0].Attempt));
        Assert.Equal(("Failed", 2, "still"), (tests[2].Outcome, tests[2].Attempt, tests[2].Error));
        Assert.Equal(["T.Broken", "T.Late"], tests.Where(test => test.Outcome is "Failed" or "NotRun").Select(test => test.Id));
    }
}
