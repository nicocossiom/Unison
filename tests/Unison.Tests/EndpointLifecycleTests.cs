using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Unison.Driver;
using Unison.Protocol;
using Xunit;

namespace Unison.Tests;

/// <summary>
/// What the sample's endpoint does over an app's life: which window it takes for the main one, what it leaves on when a
/// driver goes away, unhandled UI exceptions and the error log it reads.
/// </summary>
[Collection(EndpointStartCollection.Name)]
public sealed class EndpointLifecycleTests
{
    [Theory]
    [InlineData("net48", "--splash")]
    [InlineData("net48", "--splash-thread")]
    [InlineData("net10.0-windows", "--splash-thread")]
    public async Task Keeps_the_main_window_when_a_splash_screen_stays_or_is_hidden(string framework, string splash)
    {
        await using AutomationSession session = new();
        AutomatedApp app = await session.ThisComputer.LaunchAsync(
            SampleFixture.ExecutableFor(framework),
            new LaunchOptions { Arguments = [splash] }
        );
        using Process process = Process.GetProcessById(app.ProcessId);
        await app.Ui.Expect("greetButton").ToBeVisibleAsync();
        await app.Ui.SelectAsync("tabs", "Dialogs");
        await app.Ui.ClickAsync("toolWindowButton");
        await app.Ui.Expect("toolWindow").ToBeVisibleAsync();

        // The newest window is the tool window; the main window is the sample's form all the same.
        WindowInfo placed = await app.Ui.SetWindowAsync(700, 500);
        Assert.Equal(placed.Width, Size(await app.Ui.DescribeAsync("sampleForm")).Width);
        Assert.NotEqual(placed.Width, Size(await app.Ui.DescribeAsync("toolWindow")).Width);

        await app.Raw.CloseAsync();
        Assert.True(process.WaitForExit(15000));
    }

    [Fact]
    public async Task A_wait_on_an_app_that_exits_says_it_exited()
    {
        await using AutomationSession session = new();
        AutomatedApp app = await session.ThisComputer.LaunchAsync(SampleFixture.ExecutableFor("net10.0-windows"));
        await app.Ui.Expect("greetButton").ToBeVisibleAsync();
        Task<DialogInfo> waiting = app.Ui.ExpectDialogAsync("Never", TimeSpan.FromSeconds(30));
        await Task.Delay(300);
        app.Process!.Kill();
        AutomationFailedException gone = await Assert.ThrowsAsync<AutomationFailedException>(() => waiting);
        Assert.Equal(ErrorCodes.AppError, gone.Code);
        Assert.StartsWith(app.Name + " exited", gone.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("net48")]
    [InlineData("net10.0-windows")]
    public async Task Reads_replaced_error_log_reports_ui_thread_exceptions_and_ends_abandoned_recording(string framework)
    {
        string log = Path.Combine(Path.GetTempPath(), "unison-error-log-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            await using AutomationSession session = new();
            AutomatedApp first = await session.ThisComputer.LaunchAsync(
                SampleFixture.ExecutableFor(framework),
                new LaunchOptions { Arguments = ["--error-log", log] }
            );
            using Process process = Process.GetProcessById(first.ProcessId);

            // Error log read, then truncated/replaced with a shorter log.
            await File.WriteAllTextAsync(log, "The first failure, with a few words to make the log long.");
            ErrorInfo firstError = Assert.Single(await first.Ui.ErrorsAsync());
            Assert.Contains("The first failure", firstError.Message);
            await File.WriteAllTextAsync(log, "Second.");
            ErrorInfo secondError = Assert.Single(await first.Ui.ErrorsAsync(firstError.Number));
            Assert.Equal("Second.", secondError.Message);

            // Unhandled exception on the UI thread message loop leaves the app's dialog open and reports the error.
            await first.ConfigureAsync(new AutomationSettings(InputMode.Messages));
            await first.Ui.SelectAsync("tabs", "Dialogs");
            await first.Ui.ClickAsync("failButton");
            ErrorInfo threadError = Assert.Single(await Eventually(() => first.Ui.ErrorsAsync(secondError.Number)));
            Assert.Contains("The fail button failed.", threadError.Message);
            Assert.Equal("thread", threadError.Source);
            await first.Ui.ExpectDialogAsync();
            await first.Ui.DismissAsync();
            await first.ConfigureAsync(new AutomationSettings(InputMode.Direct));

            // Leaving a recording active when detaching lets the next driver record once the old connection drops.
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
        }
    }

    private static async Task<IReadOnlyList<ErrorInfo>> Eventually(Func<Task<IReadOnlyList<ErrorInfo>>> read)
    {
        Stopwatch clock = Stopwatch.StartNew();
        IReadOnlyList<ErrorInfo> value = await read();
        while (value.Count == 0 && clock.Elapsed < TimeSpan.FromSeconds(10))
        {
            await Task.Delay(100);
            value = await read();
        }
        return value;
    }

    private static (int Width, int Height) Size(ControlInfo control)
    {
        int[] bounds = control.Bounds.Split(',').Select(int.Parse).ToArray();
        return (bounds[2], bounds[3]);
    }
}
