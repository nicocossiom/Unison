using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Unison.Driver;
using Xunit;

namespace Unison.Tests;

/// <summary>Each step's duration and the long waits, in the timeline, results.json and report.html.</summary>
[Trait("Speed", "Fast")]
public sealed class StepDurationTests
{
    [Fact]
    public async Task Each_step_lasts_until_the_next_or_the_end_of_its_test_and_long_waits_stand_out()
    {
        string root = Directory.CreateTempSubdirectory("unison-steps-").FullName;
        try
        {
            string folder;
            TestResult result;
            await using (AutomationSession session = new(new SessionOptions { ResultsFolder = root }))
            {
                folder = session.ResultsFolder;
                await session.TestAsync(
                    "Three steps",
                    async () =>
                    {
                        await session.StepAsync("Short");
                        await Task.Delay(50);
                        await session.StepAsync("Waits for the app");
                        DateTime until = DateTime.UtcNow.AddMilliseconds(2200);
                        await session.WaitUntilAsync(() => Task.FromResult(DateTime.UtcNow >= until), "the database is made");
                        await session.StepAsync("Last");
                        Assert.Null(session.Tests[0].Entries.Last(entry => entry.Kind == TimelineKind.Step).DurationMs);
                        await Task.Delay(300);
                    }
                );
                result = session.Tests[0];
            }

            TimelineEntry[] steps = [.. result.Entries.Where(entry => entry.Kind == TimelineKind.Step)];
            Assert.Equal(["Short", "Waits for the app", "Last"], steps.Select(step => step.Text));
            Assert.All(steps, step => Assert.NotNull(step.DurationMs));
            Assert.InRange(steps[0].DurationMs!.Value, 40, 2000);
            Assert.True(steps[1].DurationMs >= 2100, $"The waiting step took {steps[1].DurationMs} ms.");
            Assert.InRange(steps[2].DurationMs!.Value, 250, 5000);
            // From one step's start to the next's, and the last to the test's end.
            Assert.Equal((steps[1].Time - steps[0].Time).TotalMilliseconds, steps[0].DurationMs!.Value, 3);
            Assert.Equal((result.Started + result.Duration - steps[2].Time).TotalMilliseconds, steps[2].DurationMs!.Value, 3);

            using JsonDocument json = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "results.json")));
            JsonElement[] written =
            [
                .. json
                    .RootElement.GetProperty("tests")[0]
                    .GetProperty("timeline")
                    .EnumerateArray()
                    .Where(entry => entry.GetProperty("kind").GetString() == "Step"),
            ];
            Assert.Equal(steps.Select(step => step.DurationMs!.Value), written.Select(step => step.GetProperty("durationMs").GetDouble()));

            string report = File.ReadAllText(Path.Combine(folder, "report.html"));
            Assert.Contains("Steps, longest first", report, StringComparison.Ordinal);
            Assert.Contains("Reads and waits of 2.0 s or more", report, StringComparison.Ordinal);
            Assert.Contains("<tr class=\"read long\">", report, StringComparison.Ordinal);
            Assert.Contains("Waits for the app<span class=\"took\">", report, StringComparison.Ordinal);
            // The longest step heads the summary.
            int summary = report.IndexOf("Steps, longest first", StringComparison.Ordinal);
            Assert.True(
                report.IndexOf("2. Waits for the app", summary, StringComparison.Ordinal)
                    < report.IndexOf("3. Last", summary, StringComparison.Ordinal)
            );
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task The_step_a_test_fails_in_lasts_until_it_fails()
    {
        string root = Directory.CreateTempSubdirectory("unison-steps-").FullName;
        try
        {
            TestResult result;
            await using (AutomationSession session = new(new SessionOptions { ResultsFolder = root }))
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    session.TestAsync(
                        "Fails",
                        async () =>
                        {
                            await session.StepAsync("Fails after a while");
                            await Task.Delay(100);
                            throw new InvalidOperationException("No.");
                        }
                    )
                );
                result = session.Tests[0];
            }
            TimelineEntry step = Assert.Single(result.Entries, entry => entry.Kind == TimelineKind.Step);
            Assert.Equal((result.Started + result.Duration - step.Time).TotalMilliseconds, step.DurationMs!.Value, 3);
            Assert.True(step.DurationMs >= 90);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
