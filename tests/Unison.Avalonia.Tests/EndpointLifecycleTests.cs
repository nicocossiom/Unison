using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Unison.Driver;
using Unison.Protocol;
using Xunit;

namespace Unison.Avalonia.Tests;

[CollectionDefinition(Name)]
public sealed class AvaloniaLifecycleCollection
{
    public const string Name = "AvaloniaLifecycle";
}

/// <summary>Splash window test in the lifecycle collection so it runs alongside the shared sample collection.</summary>
[Collection(AvaloniaLifecycleCollection.Name)]
public sealed class EndpointSplashTests
{
    [Fact]
    public async Task Keeps_the_main_window_when_a_splash_screen_is_hidden()
    {
        string results = Path.Combine(Path.GetTempPath(), $"unison-avalonia-splash-{Guid.NewGuid():N}");
        try
        {
            await using AutomationSession session = new(new SessionOptions { ResultsFolder = results });
            AutomatedApp app = await session.ThisComputer.LaunchAsync(
                SampleFixture.ExecutableFor("net10.0"),
                new LaunchOptions { Arguments = ["--splash"] }
            );
            using Process process = Process.GetProcessById(app.ProcessId);
            await app.Ui.Expect("greetButton").ToBeVisibleAsync();
            await app.Ui.SelectAsync("tabs", "Dialogs");
            await app.Ui.ClickAsync("toolWindowButton");
            await app.Ui.Expect("toolText").ToBeVisibleAsync();

            // The newest window is the tool window; the main window is the sample's all the same.
            await app.Ui.SetWindowAsync(700, 500);
            Assert.Equal(700, Size(await app.Ui.DescribeAsync("sampleWindow")).Width);
            Assert.NotEqual(700, Size(await app.Ui.DescribeAsync("toolWindow")).Width);

            await app.Raw.CloseAsync();
            Assert.True(process.WaitForExit(15000));
        }
        finally
        {
            if (Directory.Exists(results))
                Directory.Delete(results, true);
        }
    }

    private static (int Width, int Height) Size(ControlInfo control)
    {
        int[] bounds = control.Bounds.Split(',').Select(int.Parse).ToArray();
        return (bounds[2], bounds[3]);
    }
}

/// <summary>
/// What the Avalonia sample's endpoint does over an app's life: error log replacement, abandoned recordings, and observer-only frame visibility.
/// </summary>
[Collection(AvaloniaLifecycleCollection.Name)]
public sealed class EndpointLifecycleOnNet
{
    private static string Executable => SampleFixture.ExecutableFor("net10.0");

    [Fact]
    public async Task Reads_replaced_error_log_and_ends_abandoned_recording_when_driver_detaches()
    {
        string log = Path.Combine(Path.GetTempPath(), "unison-error-log-" + Guid.NewGuid().ToString("N") + ".txt");
        string results = Path.Combine(Path.GetTempPath(), $"unison-avalonia-life-{Guid.NewGuid():N}");
        try
        {
            await using AutomationSession session = new(new SessionOptions { ResultsFolder = results });
            AutomatedApp first = await session.ThisComputer.LaunchAsync(Executable, new LaunchOptions { Arguments = ["--error-log", log] });
            using Process process = Process.GetProcessById(first.ProcessId);

            // Error log read, then truncated/replaced with a shorter log.
            await File.WriteAllTextAsync(log, "The first failure, with a few words to make the log long.");
            ErrorInfo firstError = Assert.Single(await first.Ui.ErrorsAsync());
            Assert.Contains("The first failure", firstError.Message);
            await File.WriteAllTextAsync(log, "Second.");
            ErrorInfo secondError = Assert.Single(await first.Ui.ErrorsAsync(firstError.Number));
            Assert.Equal("Second.", secondError.Message);

            // Abandoned recording ends once the detached driver's connection drops.
            await first.Ui.StartRecordingAsync();
            await first.DetachAsync();
            RunningApp running = Assert.Single(await session.ThisComputer.AppsAsync(), each => each.ProcessId == process.Id);
            AutomatedApp? recording = null;
            Stopwatch clock = Stopwatch.StartNew();
            try
            {
                while (recording is null)
                {
                    AutomatedApp next = await session.ThisComputer.AttachAsync(running);
                    try
                    {
                        await next.Ui.StartRecordingAsync();
                        recording = next;
                    }
                    catch (AutomationFailedException failed)
                        when (failed.Code == ErrorCodes.NotReady && clock.Elapsed < TimeSpan.FromSeconds(10))
                    {
                        await next.DetachAsync();
                        await Task.Delay(100);
                    }
                }
                await recording.Ui.StopRecordingAsync();
            }
            finally
            {
                if (recording is not null)
                    await recording.Raw.CloseAsync();
                if (!process.WaitForExit(10000))
                {
                    process.Kill();
                    process.WaitForExit(5000);
                }
            }
        }
        finally
        {
            if (File.Exists(log))
                File.Delete(log);
            if (Directory.Exists(results))
                Directory.Delete(results, true);
        }
    }

    [Fact]
    public async Task Shows_no_frame_for_a_connection_that_only_looks()
    {
        string results = Path.Combine(Path.GetTempPath(), $"unison-avalonia-obs-{Guid.NewGuid():N}");
        try
        {
            await using AutomationSession observer = new(new SessionOptions { ResultsFolder = results, ObserveOnly = true });
            AutomatedApp app = await observer.ThisComputer.LaunchAsync(Executable);
            await Task.Delay(400);
            Assert.DoesNotContain("frame", (await app.Ui.DescribeAsync("sampleWindow")).Properties.GetValueOrDefault("automationUi") ?? "");
            RunningApp running = (await observer.ThisComputer.AppsAsync()).Single(each => each.ProcessId == app.Info.ProcessId);
            await using (AutomationSession driver = new(new SessionOptions { ResultsFolder = results }))
            {
                await driver.ThisComputer.AttachAsync(running);
                await WaitForFrameAsync(app, true);
            }
            await WaitForFrameAsync(app, false);
        }
        finally
        {
            if (Directory.Exists(results))
                Directory.Delete(results, true);
        }
    }

    private static async Task WaitForFrameAsync(AutomatedApp app, bool shown)
    {
        bool now = !shown;
        for (int i = 0; i < 100 && now != shown; i++)
        {
            now = ((await app.Ui.DescribeAsync("sampleWindow")).Properties.GetValueOrDefault("automationUi") ?? "").Contains("frame");
            if (now != shown)
                await Task.Delay(50);
        }
        Assert.Equal(shown, now);
    }
}
