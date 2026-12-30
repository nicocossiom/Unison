using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Unison.Driver;
using Unison.Machine;
using Unison.Protocol;
using Xunit;

namespace Unison.Tests;

/// <summary>
/// How the sample's endpoint starts: from its environment as well as its command line, finding the main window by itself
/// after a startup dialog, keeping the foreground while it starts in the background, and in a program the sample starts.
/// </summary>
public abstract class EndpointStartTests(string framework)
{
    protected string Executable => SampleFixture.ExecutableFor(framework);

    [Fact]
    public async Task Headless_native_dialogs_can_be_recorded_and_answered()
    {
        await using AutomationSession session = new(new SessionOptions { AppWindows = AppWindows.Headless });
        AutomatedApp app = await session.ThisComputer.LaunchAsync(Executable);
        await app.Ui.SelectAsync("tabs", "Dialogs");
        await app.Ui.ClickAsync("askButton");
        await app.Ui.ExpectDialogAsync("Sample");
        Assert.NotEmpty((await app.Raw.VideoFrameAsync()).Jpeg);
        await app.Ui.AnswerDialogAsync("Sample", "No");
        await app.Ui.ExpectNoDialogAsync();
        string file = Path.GetTempFileName();
        try
        {
            await app.Ui.ClickAsync("openFileButton");
            await app.Ui.ExpectDialogAsync("Open a plan");
            Assert.NotEmpty((await app.Raw.VideoFrameAsync()).Jpeg);
            await app.Ui.ChooseFileAsync(file, "Open a plan");
            await app.Ui.ExpectNoDialogAsync();
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task Headless_apps_share_a_private_desktop_and_accept_input()
    {
        await using AutomationSession session = new();
        session.ThisComputer.AppWindows = AppWindows.Headless;
        AutomatedApp app = await session.ThisComputer.LaunchAsync(Executable, new LaunchOptions { Arguments = ["--startup-dialog"] });
        await app.Ui.ClickAsync("startupForm/continueButton");
        await app.Ui.TypeAsync("nameBox", "Nic");
        await app.Ui.MouseAsync("greetButton", 12, 10);
        await app.Ui.Expect("resultLabel").ToSayAsync("Hello, Nic");
        Assert.NotEmpty(await app.Raw.ScreenshotAsync());
        VideoFrame frame = await app.Raw.VideoFrameAsync();
        Assert.NotEmpty(frame.Jpeg);
        Assert.InRange(frame.Width, 1, 1280);
        AutomatedApp second = await session.ThisComputer.LaunchAsync(Executable);
        await second.Ui.Expect("greetButton").ToBeVisibleAsync();

        await using AutomationSession other = new();
        other.ThisComputer.AppWindows = AppWindows.Headless;
        AutomatedApp third = await other.ThisComputer.LaunchAsync(Executable);
        await third.Ui.Expect("greetButton").ToBeVisibleAsync();
        Assert.True(HasWindow(session.ThisComputer, app));
        Assert.True(HasWindow(session.ThisComputer, second));
        Assert.False(HasWindow(session.ThisComputer, third));
        Assert.True(HasWindow(other.ThisComputer, third));
    }

    private static bool HasWindow(Computer computer, AutomatedApp app)
    {
        using Process process = Process.GetProcessById(app.ProcessId);
        Assert.Equal(IntPtr.Zero, process.MainWindowHandle);
        bool found = false;
        Assert.True(EnumDesktopWindows(computer.HeadlessDesktop.Handle, (window, _) =>
        {
            GetWindowThreadProcessId(window, out uint pid);
            found |= pid == app.ProcessId;
            return true;
        }, IntPtr.Zero));
        return found;
    }

    private delegate bool VisitWindow(IntPtr window, IntPtr state);

    [DllImport("user32.dll")]
    private static extern bool EnumDesktopWindows(SafeHandle desktop, VisitWindow visit, IntPtr state);

    [Fact]
    public async Task Starts_in_background_through_startup_dialog_records_events_once_and_keeps_main_window()
    {
        await using AutomationSession session = new();
        session.ThisComputer.AppWindows = AppWindows.Background;
        AutomatedApp app = await session.ThisComputer.LaunchAsync(Executable, new LaunchOptions { Arguments = ["--startup-dialog"] });
        using Process process = Process.GetProcessById(app.ProcessId);
        await app.Ui.Expect("startupForm/continueButton").ToBeVisibleAsync();
        await NeverInFrontAsync(app.ProcessId, TimeSpan.FromSeconds(1));
        await app.Ui.ClickAsync("startupForm/continueButton");
        await app.Ui.Expect("greetButton").ToBeVisibleAsync();
        Assert.False(await app.Ui.ExistsAsync("startupForm"));
        await NeverInFrontAsync(app.ProcessId, TimeSpan.FromSeconds(3));

        // The startup dialog opened before the driver connected, and is in the timeline once, ahead of the connection.
        TimelineEntry[] events = [.. session.Timeline.Where(entry => entry.Kind == TimelineKind.Event)];
        TimelineEntry dialog = Assert.Single(events, entry => entry.Text.StartsWith("dialog:", StringComparison.Ordinal));
        TimelineEntry connected = Assert.Single(
            session.Timeline,
            entry => entry.Kind == TimelineKind.Note && entry.Text.StartsWith("Connected:", StringComparison.Ordinal)
        );
        Assert.True(dialog.Time < connected.Time);
        Assert.Equal(events.Length, events.Select(entry => (entry.Time, entry.Text)).Distinct().Count());

        await app.Ui.SelectAsync("tabs", "Dialogs");
        await app.Ui.ClickAsync("toolWindowButton");
        await app.Ui.Expect("toolWindow").ToBeVisibleAsync();

        // The newest window is the tool window; the main window is the sample's form all the same.
        WindowInfo placed = await app.Ui.SetWindowAsync(700, 500);
        Assert.Equal(placed.Width, Size(await app.Ui.DescribeAsync("sampleForm")).Width);
        Assert.NotEqual(placed.Width, Size(await app.Ui.DescribeAsync("toolWindow")).Width);

        // Closing the app closes its main window, which ends it.
        await app.Raw.CloseAsync();
        Assert.True(process.WaitForExit(15000));
    }

    [Fact]
    public async Task Starts_from_the_environment_and_stays_off_when_disabled()
    {
        await using AutomationSession session = new();
        using Process enabled = Programs.Launch(
            Executable,
            "",
            Path.GetDirectoryName(Executable)!,
            new Dictionary<string, string> { [ProtocolInfo.EnabledVariable] = "1", [ProtocolInfo.WindowsVariable] = "background" },
            AppWindows.Background,
            null
        );
        using Process disabled = Programs.Launch(
            Executable,
            "",
            Path.GetDirectoryName(Executable)!,
            new Dictionary<string, string> { [ProtocolInfo.EnabledVariable] = "0" },
            AppWindows.Background,
            null,
            minimized: true
        );
        Stopwatch idle = new();
        try
        {
            disabled.WaitForInputIdle(5000);
            idle.Start();
            RunningApp running = await RegisteredAsync(session, enabled.Id, TimeSpan.FromSeconds(30));
            Assert.True(running.Port > 0);
            Assert.Equal(Environment.ProcessId, running.ParentProcessId);
            AutomatedApp app = await session.ThisComputer.AttachAsync(running);
            Assert.Equal("AutomationSample", app.Info.App);
            await app.Ui.Expect("greetButton").ToBeVisibleAsync();

            TimeSpan stillOff = TimeSpan.FromSeconds(3) - idle.Elapsed;
            if (stillOff > TimeSpan.Zero)
                await Task.Delay(stillOff);
            Assert.False(disabled.HasExited);
            Assert.DoesNotContain(await session.ThisComputer.AppsAsync(), each => each.ProcessId == disabled.Id);
        }
        finally
        {
            KillProcess(enabled);
            KillProcess(disabled);
        }
    }

    protected static async Task<RunningApp> RegisteredAsync(AutomationSession session, int processId, TimeSpan timeout)
    {
        Stopwatch clock = Stopwatch.StartNew();
        while (true)
        {
            if ((await session.ThisComputer.AppsAsync()).FirstOrDefault(app => app.ProcessId == processId) is { } running)
                return running;
            Assert.True(clock.Elapsed < timeout, $"Process {processId} did not register its endpoint.");
            await Task.Delay(100);
        }
    }

    /// <summary>Watches the window in front for a while: it never is one of the process's.</summary>
    private static async Task NeverInFrontAsync(int processId, TimeSpan during)
    {
        Stopwatch clock = Stopwatch.StartNew();
        while (clock.Elapsed < during)
        {
            GetWindowThreadProcessId(GetForegroundWindow(), out uint front);
            Assert.NotEqual((uint)processId, front);
            await Task.Delay(50);
        }
    }

    private static (int Width, int Height) Size(ControlInfo control)
    {
        int[] bounds = control.Bounds.Split(',').Select(int.Parse).ToArray();
        return (bounds[2], bounds[3]);
    }

    protected static void KillProcess(Process? process)
    {
        if (process is { HasExited: false })
        {
            try
            {
                process.Kill();
                process.WaitForExit(10000);
            }
            catch (InvalidOperationException)
            {
                // Already exited.
            }
        }
        process?.Dispose();
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
}

[CollectionDefinition(Name)]
public sealed class EndpointStartCollection
{
    public const string Name = "EndpointStart";
}

[Collection(EndpointStartCollection.Name)]
public sealed class EndpointStartOnNetFramework() : EndpointStartTests("net48");

[Collection(EndpointStartCollection.Name)]
public sealed class EndpointStartOnNet() : EndpointStartTests("net10.0-windows")
{
    [Fact]
    public async Task Closing_the_app_during_startup_removes_its_endpoint()
    {
        await using AutomationSession session = new();
        await using AutomatedApp app = await session.ThisComputer.LaunchAsync(
            Executable,
            new LaunchOptions { Arguments = ["--startup-dialog"] }
        );
        await app.Ui.Expect("cancelStartupButton").ToBeVisibleAsync();
        using Process process = Process.GetProcessById(app.ProcessId);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        try
        {
            await app.Raw.CloseAsync(timeout.Token);
        }
        catch (StreamJsonRpc.ConnectionLostException)
        {
            // The startup dialog may close and dispose the endpoint before its reply is sent.
        }
        await process.WaitForExitAsync(timeout.Token);
        Assert.DoesNotContain(await session.ThisComputer.AppsAsync(), running => running.ProcessId == app.ProcessId);
    }

    [Fact]
    public async Task Propagates_command_line_endpoint_to_started_apps_and_waits_through_unreachable_entries()
    {
        await using AutomationSession session = new();
        // As an app started as administrator is: no variables from its launcher, only the options.
        using Process process = Programs.Launch(
            Executable,
            $"{ProtocolInfo.PortOption} 0 {ProtocolInfo.WindowsOption} background",
            Path.GetDirectoryName(Executable)!,
            new Dictionary<string, string> { [ProtocolInfo.EnabledVariable] = "", [ProtocolInfo.WindowsVariable] = "" },
            AppWindows.Background,
            null
        );
        Process? started = null;
        string? unreachableEntry = null;
        try
        {
            RunningApp running = await RegisteredAsync(session, process.Id, TimeSpan.FromSeconds(30));
            AutomatedApp app = await session.ThisComputer.AttachAsync(running);

            // An entry of a program whose endpoint does not listen: no one has the port.
            TcpListener unused = new(IPAddress.Loopback, 0);
            unused.Start();
            int unusedPort = ((IPEndPoint)unused.LocalEndpoint).Port;
            unused.Stop();
            unreachableEntry = EndpointRegistry.Register(
                new RunningApp("NotListening", Environment.ProcessId, unusedPort, "NotListening.exe", false, null, app.ProcessId)
            );
            AutomationFailedException unreachable = await Assert.ThrowsAsync<AutomationFailedException>(() =>
                app.WaitForStartedAppAsync("NotListening", TimeSpan.FromMilliseconds(800))
            );
            Assert.Equal(ErrorCodes.Timeout, unreachable.Code);
            Assert.Contains("not reached", unreachable.Message);
            File.Delete(unreachableEntry);
            unreachableEntry = null;

            await app.Ui.SelectAsync("tabs", "Dialogs");
            await app.Ui.ClickAsync("startChildButton");
            AutomatedApp child = await app.WaitForStartedAppAsync("AutomationSample");
            started = Process.GetProcessById(child.ProcessId);
            Assert.NotEqual(app.ProcessId, child.ProcessId);
            Assert.False(child.Launched);
            RunningApp childRunning = Assert.Single(await session.ThisComputer.AppsAsync(), each => each.ProcessId == child.ProcessId);
            Assert.Equal(app.ProcessId, childRunning.ParentProcessId);
            await child.Ui.Expect("greetButton").ToBeVisibleAsync();
            Assert.Contains(
                session.Timeline,
                entry => entry.Text.StartsWith("Wait for AutomationSample started by", StringComparison.Ordinal)
            );

            // The one it started is driven already: nothing else is waited for.
            AutomationFailedException none = await Assert.ThrowsAsync<AutomationFailedException>(() =>
                app.WaitForStartedAppAsync(timeout: TimeSpan.FromMilliseconds(600))
            );
            Assert.Equal(ErrorCodes.Timeout, none.Code);
            Assert.Contains($"AutomationSample (process {child.ProcessId}, started by process {app.ProcessId})", none.Message);
            await child.DisposeAsync();
        }
        finally
        {
            if (unreachableEntry is not null && File.Exists(unreachableEntry))
                File.Delete(unreachableEntry);
            KillProcess(started);
            KillProcess(process);
        }
    }
}
