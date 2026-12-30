using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Unison.Driver;
using Unison.Machine;
using Unison.Protocol;
using Xunit;

namespace Unison.Avalonia.Tests;

/// <summary>The Avalonia sample's endpoint started from its environment, with no arguments.</summary>
[Collection(AvaloniaLifecycleCollection.Name)]
public sealed class EndpointStartOnNet
{
    [Fact]
    public async Task Starts_from_the_environment_without_arguments()
    {
        string executable = SampleFixture.ExecutableFor("net10.0");
        string results = Path.Combine(Path.GetTempPath(), $"unison-avalonia-start-{Guid.NewGuid():N}");
        using Process process = Programs.Launch(
            executable,
            "",
            Path.GetDirectoryName(executable)!,
            new Dictionary<string, string> { [ProtocolInfo.EnabledVariable] = "1", [ProtocolInfo.WindowsVariable] = "background" },
            AppWindows.Background,
            null
        );
        try
        {
            await using AutomationSession session = new(new SessionOptions { ResultsFolder = results });
            Stopwatch clock = Stopwatch.StartNew();
            RunningApp? running = null;
            while (running is null)
            {
                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), $"Process {process.Id} did not register its endpoint.");
                await Task.Delay(100);
                running = (await session.ThisComputer.AppsAsync()).FirstOrDefault(app => app.ProcessId == process.Id);
            }
            Assert.Equal(Environment.ProcessId, running.ParentProcessId);
            AutomatedApp app = await session.ThisComputer.AttachAsync(running);
            Assert.Equal("AutomationSample.Avalonia", app.Info.App);
            await app.Ui.Expect("greetButton").ToBeVisibleAsync();
            // The main window is found by itself: the window calls act on it.
            WindowInfo placed = await app.Ui.SetWindowAsync(700, 500);
            Assert.Equal(WindowState.Normal, placed.State);
            await app.Raw.CloseAsync();
        }
        finally
        {
            if (!process.HasExited && !process.WaitForExit(5000))
            {
                process.Kill();
                process.WaitForExit(5000);
            }
            if (Directory.Exists(results))
                Directory.Delete(results, true);
        }
    }
}
