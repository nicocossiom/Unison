using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Unison.Driver;
using Unison.Machine;
using Unison.Protocol;
using Xunit;

namespace Unison.Tests;

public sealed class FeatureSamples
{
    public static int Calls { get; set; }

    [UnisonTest("Skipped by mark", Tags = ["features"], Skip = "Not ready.")]
    public static Task SkippedAsync() => throw new InvalidOperationException("Never runs.");

    [UnisonTest("Only when named", Tags = ["features"], Explicit = true)]
    public static Task OnlyWhenNamedAsync() => Task.CompletedTask;

    [UnisonTest("Passes the second time", Tags = ["features"], Retries = 1)]
    public static Task PassesTheSecondTimeAsync() =>
        ++Calls % 2 == 1 ? throw new InvalidOperationException("First time.") : Task.CompletedTask;

    [UnisonTest("Takes too long", Tags = ["features", "slow"], TimeoutSeconds = 1)]
    public static Task TakesTooLongAsync(UnisonTestContext test) => Task.Delay(TimeSpan.FromSeconds(30), test.Cancellation);

    [UnisonTest("Adds", Tags = ["features"], Scenario = "Cases")]
    [UnisonCase("a", 1)]
    [UnisonCase("b\"q", 2, Name = "Adds the second")]
    public static Task AddsAsync(UnisonTestContext test, string word, long count)
    {
        test.Note($"{word} {count}");
        return Task.CompletedTask;
    }
}

public sealed class SetUpSamples
{
    public static List<string> Done { get; } = [];

    [UnisonBeforeAll]
    public static Task BeforeAsync(AutomationSession session)
    {
        Assert.NotNull(session);
        Done.Add("before");
        return Task.CompletedTask;
    }

    [UnisonAfterAll]
    public static Task AfterAsync()
    {
        Done.Add("after");
        return Task.CompletedTask;
    }

    [UnisonTest("First of a class", Tags = ["setup"])]
    public static Task FirstAsync()
    {
        Done.Add("first");
        return Task.CompletedTask;
    }

    [UnisonTest("Second of a class", Tags = ["setup"])]
    public static Task SecondAsync()
    {
        Done.Add("second");
        return Task.CompletedTask;
    }
}

public sealed class FailingSetUpSamples
{
    [UnisonBeforeAll]
    public static Task BeforeAsync() => throw new InvalidOperationException("No database.");

    [UnisonTest("After a failed set-up", Tags = ["setup"])]
    public static Task AfterFailedSetUpAsync() => Task.CompletedTask;
}

[Actor("user")]
public sealed class SharedSamples
{
    public static List<string> Done { get; } = [];

    private static Computer? _computer;

    [UnisonBeforeAll]
    public static async Task BeforeAsync(UnisonTestContext test)
    {
        _computer = await test.ComputerAsync("user");
        Done.Add("before " + test.AddressesOf("user")[0]);
    }

    [UnisonAfterAll]
    public static Task AfterAsync(UnisonTestContext test)
    {
        Done.Add("after " + test.AddressesOf("user")[0]);
        return Task.CompletedTask;
    }

    [UnisonTest("Shares the class's computer", Tags = ["shared"])]
    public static async Task SharesAsync(UnisonTestContext test)
    {
        Check.True(ReferenceEquals(_computer, await test.ComputerAsync("user")));
        Done.Add("test " + test.AddressesOf("user")[0]);
    }

    [UnisonTest("Waits until a check holds", Tags = ["shared"])]
    public static async Task WaitsAsync(UnisonTestContext test)
    {
        int reads = 0;
        int read = await test.WaitForAsync(() => Task.FromResult(++reads), value => value >= 3, "three reads");
        Check.Equal(3, read);
        await test.WaitUntilAsync(
            () =>
            {
                Check.True(++reads > 5);
                return Task.CompletedTask;
            },
            "more reads"
        );
        Check.Equal([1, 2], new List<int> { 1, 2 });
    }

    [UnisonTest("Fails a check", Tags = ["shared"])]
    public static Task FailsAsync()
    {
        int answer = 41;
        Check.Equal(42, answer);
        return Task.CompletedTask;
    }

    [UnisonTest("Gives up waiting", Tags = ["shared"])]
    public static Task GivesUpAsync(UnisonTestContext test) =>
        test.WaitUntilAsync(() => Task.FromResult(false), "something that never happens", TimeSpan.FromMilliseconds(300));

    [UnisonTest("Waits through errors of the app's own", Tags = ["shared"])]
    public static async Task WaitsThroughErrorsAsync(UnisonTestContext test)
    {
        int reads = 0;
        int read = await test.WaitForAsync(
            () => ++reads < 3 ? throw new InvalidOperationException("not started") : Task.FromResult(reads),
            value => value == 3,
            "the service"
        );
        Check.Equal(3, read);
    }

    [UnisonTest("Shows the list it waited for", Tags = ["shared"])]
    public static Task ShowsListAsync(UnisonTestContext test) =>
        test.WaitForAsync(
            () => Task.FromResult<IReadOnlyList<string>>(["Ana", "Bob"]),
            names => names.Count == 3,
            "three names",
            TimeSpan.FromMilliseconds(200)
        );

    [UnisonTest("Stops waiting at once", Tags = ["shared"])]
    public static Task StopsWaitingAsync(UnisonTestContext test) =>
        test.WaitUntilAsync(
            () =>
            {
                Check.FailNow("The app crashed.");
                return Task.CompletedTask;
            },
            "a service that never comes",
            TimeSpan.FromSeconds(30)
        );

    [UnisonTest("Stays true", Tags = ["shared"])]
    public static async Task StaysAsync(UnisonTestContext test)
    {
        int reads = 0;
        await test.StaysTrueAsync(() => Task.FromResult(++reads > 0), "reads to count", TimeSpan.FromMilliseconds(300));
        Check.InRange(reads, 2, 10);
    }

    [UnisonTest("Stops staying true", Tags = ["shared"])]
    public static Task StopsAsync(UnisonTestContext test)
    {
        int reads = 0;
        return test.StaysTrueAsync(
            () =>
            {
                Check.True(++reads < 3);
                return Task.CompletedTask;
            },
            "few reads",
            TimeSpan.FromSeconds(5)
        );
    }
}

[Actor("user")]
public sealed class KeptSamples
{
    public static List<string> Done { get; } = [];

    public static AutomatedApp? App { get; private set; }

    [UnisonAfterAll]
    public static Task AfterAsync()
    {
        Done.Add("after: open " + App!.IsOpen);
        return Task.CompletedTask;
    }

    [UnisonTest("Starts an app for the class", Tags = ["kept"])]
    public static async Task StartsAsync(UnisonTestContext test)
    {
        App = await (await test.ComputerAsync("user")).LaunchAsync(SampleFixture.ExecutableFor("net10.0-windows"));
        test.KeepForClass(App);
    }

    [UnisonTest("Finds it still open", Tags = ["kept"])]
    public static Task FindsAsync()
    {
        Done.Add("test: open " + App!.IsOpen);
        return Task.CompletedTask;
    }
}

/// <summary>Skip and explicit marks, filters, retries, timeouts, fail-fast, class set-up and cases of declared tests.</summary>
public sealed class TestFeaturesTests
{
    private static readonly Assembly Suite = typeof(FeatureSamples).Assembly;

    [Fact]
    [Trait("Speed", "Fast")]
    public void The_manifest_written_at_build_time_lists_what_the_tests_declare()
    {
        string json = Suite.GetCustomAttributes<AssemblyMetadataAttribute>().Single(each => each.Key == "Unison.Tests").Value!;
        TestInfo[] built = JsonSerializer
            .Deserialize<TestManifest>(
                json,
                new JsonSerializerOptions(JsonSerializerDefaults.Web)
                {
                    Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
                }
            )!
            .Tests.ToArray();
        TestInfo[] found = [.. UnisonTests.Discover(Suite)];
        string[] featureIds =
        [
            .. found.Where(test => test.Id.StartsWith(typeof(FeatureSamples).FullName!, StringComparison.Ordinal)).Select(test => test.Id),
        ];
        Assert.Equal(6, featureIds.Length);
        foreach (string id in featureIds)
        {
            TestInfo fromBuild = Assert.Single(built, test => test.Id == id);
            TestInfo fromCode = Assert.Single(found, test => test.Id == id);
            Assert.Equal(fromCode.Name, fromBuild.Name);
            Assert.Equal(fromCode.Skip, fromBuild.Skip);
            Assert.Equal(fromCode.Explicit, fromBuild.Explicit);
            Assert.Equal(fromCode.Retries, fromBuild.Retries);
            Assert.Equal(fromCode.TimeoutSeconds, fromBuild.TimeoutSeconds);
            Assert.Equal(fromCode.Case, fromBuild.Case);
        }
        string adds = typeof(FeatureSamples).FullName + ".AddsAsync";
        Assert.Contains(built, test => test.Id == adds + "(\"a\", 1)" && test.Name == "Adds (\"a\", 1)");
        Assert.Contains(built, test => test.Id == adds + "(\"b\\\"q\", 2)" && test.Name == "Adds the second");
    }

    [Fact]
    [Trait("Speed", "Fast")]
    public void Filters_choose_by_pattern_scenario_and_excluded_tags_and_explicit_tests_only_by_name()
    {
        TestInfo plain = new("A.B.Saves", "Saves a plan", Scenario: "Plans", Tags: ["smoke", "slow"]);
        TestInfo marked = new("A.B.Hidden", "Hidden", Tags: ["smoke"], Explicit: true);
        Assert.True(new TestFilter().Selects(plain));
        Assert.False(new TestFilter().Selects(marked));
        Assert.False(new TestFilter(Tags: ["smoke"]).Selects(marked));
        Assert.True(new TestFilter(["hidden"]).Selects(marked));
        Assert.True(new TestFilter(["*plan"]).Selects(plain));
        Assert.True(new TestFilter(["A.?.Sav*"]).Selects(plain));
        Assert.False(new TestFilter(["*plans"]).Selects(plain));
        Assert.True(new TestFilter(Scenarios: ["plans"]).Selects(plain));
        TestFilter excluding = new(ExcludeTags: ["slow"]);
        Assert.False(excluding.All);
        Assert.False(excluding.Selects(plain));
        Assert.False(new TestFilter(Tags: ["smoke"], ExcludeTags: ["slow"]).Selects(plain));
        Assert.True(new TestFilter(["Saves a plan"], ExcludeTags: ["slow"]).Selects(plain));
    }

    [Fact]
    public async Task Runs_skip_explicit_retry_time_out_fail_fast_set_up_and_cases()
    {
        string root = Directory.CreateTempSubdirectory("unison-features-").FullName;
        try
        {
            SessionOptions Options(string sub) =>
                new()
                {
                    ResultsFolder = Path.Combine(root, sub),
                    Recordings = ScreenRecordings.Never,
                    ScreenshotSteps = false,
                    Speed = RunSpeed.Full,
                };
            (string Name, string Outcome, int Attempt, string? Error)[] Outcomes(SessionOptions options)
            {
                string folder = Directory.GetDirectories(options.ResultsFolder!).Single();
                using JsonDocument results = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "results.json")));
                return
                [
                    .. results
                        .RootElement.GetProperty("tests")
                        .EnumerateArray()
                        .Select(test =>
                            (
                                test.GetProperty("name").GetString()!,
                                test.GetProperty("outcome").GetString()!,
                                test.TryGetProperty("attempt", out JsonElement attempt) ? attempt.GetInt32() : 1,
                                test.TryGetProperty("error", out JsonElement error) ? error.GetString() : null
                            )
                        ),
                ];
            }

            FeatureSamples.Calls = 0;
            SessionOptions all = Options("all");
            Assert.Equal(1, await UnisonTests.RunAsync(Suite, ["--tag", "features"], all));
            (string Name, string Outcome, int Attempt, string? Error)[] ran = Outcomes(all);
            Assert.DoesNotContain(ran, test => test.Name == "Only when named");
            Assert.Contains(ran, test => test.Name == "Skipped by mark" && test.Outcome == "Skipped" && test.Error == "Not ready.");
            Assert.Equal(["Failed", "Passed"], ran.Where(test => test.Name == "Passes the second time").Select(test => test.Outcome));
            Assert.Contains(
                ran,
                test => test.Name == "Takes too long" && test.Outcome == "Failed" && test.Error!.Contains("longer than 1 s")
            );
            Assert.Contains(ran, test => test.Name == "Adds (\"a\", 1)" && test.Outcome == "Passed");
            Assert.Contains(ran, test => test.Name == "Adds the second" && test.Outcome == "Passed");

            SessionOptions named = Options("named");
            Assert.Equal(
                0,
                await UnisonTests.RunAsync(Suite, ["--test", "Only when named", "--test", "Adds*", "--exclude-tag", "slow"], named)
            );
            Assert.Equal(["Adds (\"a\", 1)", "Adds the second", "Only when named"], Outcomes(named).Select(test => test.Name).Order());

            FeatureSamples.Calls = 0;
            SessionOptions fast = Options("fast");
            Assert.Equal(1, await UnisonTests.RunAsync(Suite, ["--tag", "features", "--retries", "0", "--fail-fast"], fast));
            (string Name, string Outcome, int Attempt, string? Error)[] stopped = Outcomes(fast);
            Assert.Equal("Failed", stopped[^1].Outcome);
            Assert.Equal("Passes the second time", stopped[^1].Name);
            Assert.DoesNotContain(stopped, test => test.Name == "Takes too long");

            SetUpSamples.Done.Clear();
            SessionOptions setUp = Options("setup");
            Assert.Equal(1, await UnisonTests.RunAsync(Suite, ["--tag", "setup"], setUp));
            Assert.Equal(["before", "first", "second", "after"], SetUpSamples.Done);
            Assert.Contains(
                Outcomes(setUp),
                test =>
                    test.Name == "After a failed set-up"
                    && test.Outcome == "Failed"
                    && test.Error!.Contains("set-up of FailingSetUpSamples (BeforeAsync) failed", StringComparison.Ordinal)
            );

            SharedSamples.Done.Clear();
            SessionOptions shared = Options("shared");
            Assert.Equal(1, await UnisonTests.RunAsync(Suite, ["--tag", "shared"], shared));
            Assert.Equal(["before this computer", "test this computer", "after this computer"], SharedSamples.Done);
            (string Name, string Outcome, int Attempt, string? Error)[] checks = Outcomes(shared);
            Assert.Contains(checks, test => test.Name == "Waits until a check holds" && test.Outcome == "Passed");
            Assert.Contains(checks, test => test.Name == "Stays true" && test.Outcome == "Passed");
            Assert.Contains(
                checks,
                test => test.Name == "Stops waiting at once" && test.Outcome == "Failed" && test.Error == "The app crashed."
            );
            Assert.Contains(checks, test => test.Name == "Waits through errors of the app's own" && test.Outcome == "Passed");
            Assert.Contains(
                checks,
                test =>
                    test.Name == "Shows the list it waited for"
                    && test.Outcome == "Failed"
                    && test.Error == "Waited 0.2 s for three names; it was [\"Ana\", \"Bob\"]"
            );
            Assert.Contains(
                checks,
                test =>
                    test.Name == "Stops staying true"
                    && test.Outcome == "Failed"
                    && test.Error!.StartsWith("Expected few reads for 5 s; after ", StringComparison.Ordinal)
                    && test.Error.Contains("Expected ++reads < 3 to be true.", StringComparison.Ordinal)
            );
            Assert.Contains(
                checks,
                test => test.Name == "Fails a check" && test.Outcome == "Failed" && test.Error == "Expected answer to be 42; it is 41."
            );
            Assert.Contains(
                checks,
                test =>
                    test.Name == "Gives up waiting"
                    && test.Outcome == "Failed"
                    && test.Error!.StartsWith("Waited 0.3 s for something that never happens", StringComparison.Ordinal)
            );

            KeptSamples.Done.Clear();
            SessionOptions kept = Options("kept");
            Assert.Equal(0, await UnisonTests.RunAsync(Suite, ["--tag", "kept"], kept));
            Assert.Equal(["test: open True", "after: open True"], KeptSamples.Done);
            Assert.False(KeptSamples.App!.IsOpen);
            Assert.DoesNotContain(System.Diagnostics.Process.GetProcesses(), each => each.Id == KeptSamples.App.ProcessId);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
