using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Unison.Client;
using Unison.Driver;
using Unison.Machine;
using Unison.Protocol;
using Unison.Server;
using Xunit;
using Xunit.Abstractions;

namespace Unison.Tests;

/// <summary>A host on the local computer, reached as another computer's would be: through its port, with its key.</summary>
public sealed class HostFixture : IAsyncLifetime
{
    public const string Key = "the computers' shared key";

    private Process? _host;

    public int Port { get; private set; }

    public string Files { get; } = Path.Combine(Path.GetTempPath(), "unison-host-" + Guid.NewGuid().ToString("N"));

    private static string Built(string project, string framework, string executable)
    {
        // tests/Unison.Tests/bin/<configuration>/<framework>/
        DirectoryInfo output = new(AppContext.BaseDirectory);
        string configuration = output.Parent!.Name;
        DirectoryInfo root = output.Parent!.Parent!.Parent!.Parent!.Parent!;
        return Path.Combine(root.FullName, project, "bin", configuration, framework, executable);
    }

    public static string Sample => Built(Path.Combine("samples", "AutomationSample"), "net48", "AutomationSample.exe");

    internal static string HostExecutable =>
        Environment.GetEnvironmentVariable("UNISON_TEST_HOST") is "native" or "avalonia"
            ? AvaloniaHost
            : Built(Path.Combine("src", "apps", "Host"), "net48", "Unison.Host.exe");

    public Task InitializeAsync() => StartAsync(HostExecutable);

    internal static string AvaloniaHost =>
        Environment.GetEnvironmentVariable("UNISON_TEST_HOST") == "native"
            ? Environment.GetEnvironmentVariable("UNISON_TEST_NATIVE_HOST") ?? Path.GetFullPath(
                "../../../../../artifacts/host-avalonia/native/staging/Unison.Host.Avalonia.exe",
                AppContext.BaseDirectory
            )
            : Built("src/apps/Host/Avalonia", "net10.0-windows", "Unison.Host.Avalonia.exe");

    internal async Task StartAsync(string host)
    {
        TcpListener free = new(IPAddress.Loopback, 0);
        free.Start();
        Port = ((IPEndPoint)free.LocalEndpoint).Port;
        free.Stop();
        _host = Process.Start(
            new ProcessStartInfo(host, $"--console --port {Port} --key \"{Key}\" --files \"{Files}\" --app sample=\"{Sample}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            }
        );
        Stopwatch clock = Stopwatch.StartNew();
        while (!File.Exists(HostProtocol.FingerprintFile(Port)))
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), "The fixture host did not write its fingerprint.");
            if (_host is { HasExited: true })
                throw new InvalidOperationException($"The fixture host exited with code {_host.ExitCode}.");
            await Task.Delay(50);
        }
    }

    public async Task<Computer> ConnectAsync(AutomationSession session, string? key = Key)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return await session.ConnectAsync($"127.0.0.1:{Port}", key);
            }
            catch (SocketException) when (attempt < 50)
            {
                await Task.Delay(100);
            }
        }
    }

    public Task DisposeAsync()
    {
        if (_host is { HasExited: false })
        {
            _host.Kill();
            _host.WaitForExit(10000);
        }
        _host?.Dispose();
        try
        {
            if (File.Exists(HostProtocol.FingerprintFile(Port)))
                File.Delete(HostProtocol.FingerprintFile(Port));
            if (Directory.Exists(Files))
                Directory.Delete(Files, true);
        }
        catch (IOException)
        {
            // Left in the temporary folder.
        }
        return Task.CompletedTask;
    }
}

[CollectionDefinition(Name)]
public sealed class HostCollection : ICollectionFixture<HostFixture>
{
    public const string Name = "Host";
}

[Collection(HostCollection.Name)]
public sealed class HostTests(HostFixture host, ITestOutputHelper output)
{
    [Fact]
    public async Task Avalonia_host_runs_the_same_protocol_and_relays_a_WinForms_app()
    {
        HostFixture modern = new();
        try
        {
            await modern.StartAsync(HostFixture.AvaloniaHost);
            await using AutomationSession session = new();
            Computer computer = await modern.ConnectAsync(session);
            Assert.True(computer.Info!.SupportsDesktopControl);
            Assert.NotEmpty(computer.Info.Screens);
            AutomatedApp app = await computer.LaunchAsync("sample", new LaunchOptions { Name = "Modern Host" });
            Assert.True(app.Launched);
            Assert.Same(computer, app.Computer);
        }
        finally
        {
            await modern.DisposeAsync();
        }
    }

    [Fact]
    public async Task Host_connects_checks_key_and_certificate_moves_files_and_relays_an_app()
    {
        await using AutomationSession session = new();

        // Refuses a wrong key.
        AutomationFailedException refused = await Assert.ThrowsAsync<AutomationFailedException>(() =>
            host.ConnectAsync(session, "not the key")
        );
        Assert.Contains("not this host's", refused.Message);

        // Connects, reports computer info, clock offset, catalogue and certificate fingerprint.
        Computer computer = await host.ConnectAsync(session);
        Assert.False(computer.IsThisComputer);
        Assert.Equal(Environment.MachineName, computer.Name);
        Assert.NotEmpty(computer.Info!.Screens);
        Assert.True(Math.Abs(computer.ClockOffset.TotalSeconds) < 2);
        Assert.Contains(await computer.CatalogueAsync(), app => app.Name == "sample");
        string writtenFingerprint = File.ReadAllText(HostProtocol.FingerprintFile(host.Port)).Trim();
        Assert.Equal(writtenFingerprint, computer.Fingerprint);

        // Takes part in a run as installed when it answers with the lab key.
        ComputerSetup setup = new("lab-computer") { HostAddress = $"127.0.0.1:{host.Port}" };
        PreparedComputer ready = await setup.PrepareAsync(
            "no host to copy",
            [],
            host.Port,
            sharedKey: HostFixture.Key,
            preferInstalled: true
        );
        Assert.Null(ready.Problem);
        Assert.True(ready.Installed);
        Assert.Equal(writtenFingerprint, ready.Fingerprint);
        await setup.CleanAsync();

        // Moves files both ways.
        using (MemoryStream sent = new(Encoding.UTF8.GetBytes("Exercise 1")))
            await computer.WriteFileAsync("inputs/plan.txt", sent);
        using MemoryStream received = new();
        await computer.ReadFileAsync("inputs/plan.txt", received);
        Assert.Equal("Exercise 1", Encoding.UTF8.GetString(received.ToArray()));
        HostFile file = Assert.Single(await computer.FilesAsync("inputs", "*.txt"));
        Assert.Equal(10, file.Length);
        Assert.True(File.Exists(Path.Combine(host.Files, "inputs", "plan.txt")));

        // Launches an app and relays its endpoint, checking the same certificate.
        AutomatedApp app = await computer.LaunchAsync("sample", new LaunchOptions { Name = "Sample there" });
        Assert.True(app.Launched);
        Assert.Same(computer, app.Computer);
        await app.Ui.SelectAsync("tabs", "Basics");
        await app.Ui.SetAsync("nameBox", "Remote");
        await app.Ui.ClickAsync("greetButton");
        await app.Ui.Expect("resultLabel").ToSayAsync("Hello, Remote");
        Assert.Contains(await computer.AppsAsync(), running => running.ProcessId == app.ProcessId && running.Launched);
        Assert.Contains("Thread", await app.StacksAsync());
        int process = app.ProcessId;
        await app.DisposeAsync();
        Assert.DoesNotContain(await computer.AppsAsync(), running => running.ProcessId == process);
    }

    [Fact]
    public async Task Headless_apps_on_host_keep_app_pictures_without_recording_the_visible_screen()
    {
        await using AutomationSession session = new(
            new SessionOptions
            {
                AppWindows = AppWindows.Headless,
                Recordings = ScreenRecordings.Always,
            }
        );
        Computer computer = await host.ConnectAsync(session);
        AutomatedApp app = await computer.LaunchAsync(SampleFixture.ExecutableFor("net10.0-windows"));
        await app.Ui.Expect("greetButton").ToBeVisibleAsync();
        using Process process = Process.GetProcessById(app.ProcessId);
        Assert.Equal(IntPtr.Zero, process.MainWindowHandle);
        Assert.NotEmpty(await app.Raw.ScreenshotAsync());
        await app.Ui.TypeAsync("nameBox", "recorded");
        await Task.Delay(750);
        if (computer.Info!.SupportsAppVideo == false)
        {
            Assert.False(Directory.Exists(Path.Combine(session.ResultsFolder, "recordings")));
            return;
        }
        RecordingEntry entry = Entry(session.ResultsFolder);
        Assert.NotNull(entry.LocalFile);
        Assert.Empty(entry.RemotePath);
        Assert.Empty(Directory.GetFiles(host.Files, "*.mp4", SearchOption.AllDirectories));
        var path = Path.Combine(session.ResultsFolder, "recordings", entry.LocalFile);
        Assert.EndsWith(".mp4", path);
        await using var recordings = new Unison.Server.RunRecordings();
        string manifest = Path.ChangeExtension(path, ".json");
        Task<ScreenMoment> Replay() => recordings.MomentAsync(manifest, "active", _ => [], 0, long.MaxValue, default);
        ScreenMoment moment = await Replay();
        for (int attempt = 0; moment.Frames.Count == 0 && attempt < 50; attempt++)
        {
            await Task.Delay(100);
            moment = await Replay();
        }
        Assert.NotEmpty(moment.Frames);
        Assert.Equal(new byte[] { 0, 0, 0, 1 }, moment.Frames.First().AnnexB[..4]);
    }

    [Fact]
    public async Task An_action_that_ends_an_app_on_a_host_succeeds_and_one_that_fails_it_does_not()
    {
        await using AutomationSession session = new();
        Computer computer = await host.ConnectAsync(session);

        // The .NET build: on .NET Framework a process that ends inside a window's message can end with 0xC000041D.
        string sample = SampleFixture.ExecutableFor("net10.0-windows");
        AutomatedApp quits = await computer.LaunchAsync(sample);
        await quits.Ui.SelectAsync("tabs", "Dialogs");
        Assert.True((await quits.Ui.ClickAsync("quitButton")).Completed);
        await quits.ExpectExitAsync();
        Assert.Contains(
            session.Timeline,
            entry =>
                entry.Kind == TimelineKind.Action
                && entry.Error is null
                && entry.Text == $"Click quitButton → {quits.Name} exited with code 0"
        );

        AutomatedApp fails = await computer.LaunchAsync(sample);
        await fails.Ui.SelectAsync("tabs", "Dialogs");
        AutomationFailedException failed = await Assert.ThrowsAsync<AutomationFailedException>(() => fails.Ui.ClickAsync("exitCodeButton"));
        Assert.Equal(ErrorCodes.AppError, failed.Code);
        Assert.Equal($"{fails.Name} exited with code 3.", failed.Message);
    }

    /// <summary>Runs a passing test with the host's computer connected, recording as chosen; the session's results folder.</summary>
    private async Task<string> RunAsync(string folder, ScreenRecordings recordings)
    {
        await using AutomationSession session = new(
            new SessionOptions
            {
                ResultsFolder = folder,
                Recordings = recordings,
                PauseWhenControlled = false,
            }
        );
        Computer computer = await host.ConnectAsync(session);
        await session.TestAsync(
            "Waits",
            async () =>
            {
                AutomatedApp app = await computer.LaunchAsync(SampleFixture.ExecutableFor("net10.0-windows"));
                await app.Ui.Expect("greetButton").ToBeVisibleAsync();
                await Task.Delay(500);
                await app.Ui.TypeAsync("nameBox", "second frame");
                await Task.Delay(500);
            }
        );
        return session.ResultsFolder;
    }

    private static RecordingEntry Entry(string results) =>
        JsonSerializer.Deserialize<RecordingEntry>(
            File.ReadAllText(Assert.Single(Directory.GetFiles(Path.Combine(results, "recordings"), "*.json"))),
            Rpc.JsonOptions()
        )!;

    [Theory]
    [InlineData("net48")]
    [InlineData("net10.0-windows")]
    public async Task Shared_surface_grows_and_preserves_outstanding_frames(string framework)
    {
        await using AutomationSession session = new(
            new SessionOptions { AppWindows = AppWindows.Headless, Recordings = ScreenRecordings.Never, ShowFrame = false }
        );
        AutomatedApp app = await session.ThisComputer.LaunchAsync(SampleFixture.ExecutableFor(framework));
        await app.Ui.Expect("greetButton").ToBeVisibleAsync();
        using var capture = new Unison.Host.WindowsAppCapture(app.ProcessId);
        await app.Raw.SetWindowAsync(800, 600, WindowState.Normal);
        var first = await capture.ReadAsync(app.Raw, 0, default);
        Assert.Equal(first.Width * first.Height * 4, first.Pixels.Length);
        Assert.True(first.Pixels.AsSpan().IndexOfAnyExcept((byte)0, (byte)255) >= 0);
        // A mapping too small for even one row must never be opened or written.
        var required = await app.Raw.CaptureSurfaceAsync(Guid.NewGuid(), 1, false);
        Assert.Equal((first.Width, first.Height), (required.Width, required.Height));
        await app.Ui.TypeAsync("nameBox", "Changed pixels");
        var edited = await capture.ReadAsync(app.Raw, first.Id, default);
        Assert.True(edited.Id > first.Id);
        Assert.Equal(first.Pixels.Length, edited.Pixels.Length);
        Assert.False(first.Pixels.AsSpan().SequenceEqual(edited.Pixels));

        byte[] copy = first.Pixels.ToArray();
        await app.Raw.SetWindowAsync(2100, 1100, WindowState.Normal);
        var next = await capture.ReadAsync(app.Raw, first.Id, default);
        Assert.True(next.Width > first.Width);
        Assert.Equal(next.Width * next.Height * 4, next.Pixels.Length);
        Assert.True(first.Pixels.AsSpan().SequenceEqual(copy));
        Assert.True(next.Id > first.Id);
    }

    [Fact]
    public async Task Video_profiles_limit_size_and_suppress_unchanged_payloads()
    {
        await using AutomationSession session = new(
            new SessionOptions { AppWindows = AppWindows.Headless, Recordings = ScreenRecordings.Never }
        );
        AutomatedApp app = await session.ThisComputer.LaunchAsync(SampleFixture.ExecutableFor("net10.0-windows"));
        await app.Ui.Expect("greetButton").ToBeVisibleAsync();
        await app.Raw.SetWindowAsync(1600, 900, WindowState.Normal);
        foreach (string profile in new[] { "compact", "balanced", "smooth" })
        {
            VideoSettings limits = VideoSettings.Parse(profile);
            VideoFrame frame = await app.Raw.VideoFrameAsync(limits.Width, limits.Quality);
            Assert.InRange(frame.Width, 1, limits.Width);
            Assert.NotEmpty(frame.Jpeg);
            Stopwatch watch = Stopwatch.StartNew();
            int repeated = 0;
            long bytes = frame.Jpeg.Length;
            for (int i = 0; i < 10; i++)
            {
                frame = await app.Raw.VideoFrameAsync(limits.Width, limits.Quality, frame.Id);
                repeated += frame.Jpeg.Length == 0 ? 1 : 0;
            }
            Assert.True(repeated > 0);
            Console.WriteLine(
                $"PROFILE {profile} {frame.Width}x{frame.Height} {bytes} bytes, {watch.Elapsed.TotalMilliseconds / 10:F1} ms, {repeated}/10 repeats"
            );
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failure_keeps_two_separate_headless_app_videos(bool hosted)
    {
        string folder = Directory.CreateTempSubdirectory("unison-local-video-").FullName;
        try
        {
            string results;
            bool supported;
            await using (
                AutomationSession session = new(
                    new SessionOptions
                    {
                        ResultsFolder = folder,
                        Recordings = ScreenRecordings.OnFailure,
                        AppWindows = AppWindows.Headless,
                        StacksOnFailure = false,
                    }
                )
            )
            {
                results = session.ResultsFolder;
                string sample = SampleFixture.ExecutableFor("net10.0-windows");
                Computer computer = hosted ? await host.ConnectAsync(session) : session.ThisComputer;
                supported = computer.Info?.SupportsAppVideo == true;
                AutomatedApp first = await computer.LaunchAsync(sample);
                AutomatedApp second = await computer.LaunchAsync(sample);
                await first.Ui.Expect("greetButton").ToBeVisibleAsync();
                await second.Ui.Expect("greetButton").ToBeVisibleAsync();
                await first.Raw.PlaceAsync(0, 0, 0.3, 0.4);
                using var firstCapture = new Unison.Host.WindowsAppCapture(first.ProcessId);
                using var secondCapture = new Unison.Host.WindowsAppCapture(second.ProcessId);
                var initial = await firstCapture.ReadAsync(first.Raw, 0, default);
                var unrelated = await secondCapture.ReadAsync(second.Raw, 0, default);
                await first.Ui.SelectAsync("tabs", "Dialogs");
                await first.Ui.ClickAsync("toolWindowButton");
                await first.Ui.Expect("toolWindow").ToBeVisibleAsync();
                var expanded = await firstCapture.ReadAsync(first.Raw, initial.Id, default);
                Assert.True(
                    expanded.Width > initial.Width || expanded.Height > initial.Height,
                    $"{initial.Width}x{initial.Height} -> {expanded.Width}x{expanded.Height}, {string.Join(", ", (await first.Raw.FormsAsync()).Select(f => f.Name + f.Bounds + f.Screen))}"
                );
                var unchanged = await secondCapture.ReadAsync(second.Raw, unrelated.Id, default);
                Assert.Equal(unrelated.Width, unchanged.Width);
                Assert.Equal(unrelated.Height, unchanged.Height);
                await Task.Delay(500);
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    session.TestAsync("Failure", () => throw new InvalidOperationException("For video retention"))
                );
            }
            if (!supported)
            {
                Assert.False(Directory.Exists(Path.Combine(results, "recordings")));
                return;
            }
            string[] videos = Directory.GetFiles(Path.Combine(results, "recordings"), "*.mp4");
            Assert.Equal(2, videos.Length);
            foreach (string path in videos)
            {
                using ScreenRecording recording = new(path);
                Assert.NotEmpty(recording.Since(0, long.MaxValue).Frames);
            }
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public async Task Live_only_stream_delivers_headless_Framework_app_changes_without_a_recording()
    {
        await using var session = new AutomationSession(new SessionOptions
        {
            AppWindows = AppWindows.Headless,
            Recordings = ScreenRecordings.Never,
        });
        var computer = await host.ConnectAsync(session);
        if (!computer.Info!.SupportsAppVideo)
        {
            Assert.NotEqual("framework-video", Environment.GetEnvironmentVariable("UNISON_TEST_HOST"));
            return;
        }
        var app = await computer.LaunchAsync(HostFixture.Sample);
        var service = computer.Host!;
        using var stop = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(20));
        string track = await service.StartAppStreamAsync(app.ProcessId, app.Port, 15, 1500000, 640, 480, stop.Token);
        var first = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var receive = new RecordingReceiver(15).RunAsync(
            token => computer.HandshakeAsync("RECORDING " + track, token), null, stop.Token,
            (_, key) =>
            {
                if (!first.TrySetResult(key))
                    next.TrySetResult();
            });
        try
        {
            Assert.True(await first.Task.WaitAsync(stop.Token));
            await app.Ui.TypeAsync("nameBox", "live");
            await next.Task.WaitAsync(stop.Token);
            Assert.Empty(Directory.GetFiles(host.Files, "*.mp4", SearchOption.AllDirectories));
        }
        finally
        {
            stop.Cancel();
            try { await receive; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            finally { await service.ReleaseAppRecordingAsync(track, false); }
        }
    }

    [Fact]
    public async Task Live_preview_through_server_reuses_connection_and_reopens_fresh_frames_quickly()
    {
        await using var session = new AutomationSession(new SessionOptions
        {
            AppWindows = AppWindows.Headless,
            Recordings = ScreenRecordings.Never,
        });
        var computer = await host.ConnectAsync(session);
        if (!computer.Info!.SupportsAppVideo)
        {
            Assert.NotEqual("framework-video", Environment.GetEnvironmentVariable("UNISON_TEST_HOST"));
            return;
        }
        var app = await computer.LaunchAsync(HostFixture.Sample);
        var folder = Directory.CreateTempSubdirectory("unison-live-preview-");
        try
        {
            AutomationServer.WriteConfig(folder.FullName, new ServerConfig(0, null, [], Local: true));
            using var server = new AutomationServer(folder.FullName);
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            var orders = (Dictionary<string, RunOrder>)typeof(AutomationServer).GetField("_orders", flags)!.GetValue(server)!;
            orders.Add("run", new("lab", "1", "test", new(), [], new("lab"), ["lab"], [], 1, ScreenRecordings.Never));
            var runs = (List<ServerRun>)typeof(AutomationServer).GetField("_runs", flags)!.GetValue(server)!;
            runs.Add(new("run", "lab", "lab", "tester", "Running", DateTimeOffset.UtcNow));
            var live = (Dictionary<string, (string, PreparedComputer)>)typeof(AutomationServer).GetField("_live", flags)!.GetValue(server)!;
            live.Add("lab", ("run", new PreparedComputer("lab", $"127.0.0.1:{host.Port}", HostFixture.Key, computer.Fingerprint!, true, null)));

            using var client = await Unison.Client.ServerClient.ConnectAsync($"127.0.0.1:{server.Port}", fingerprint: server.Fingerprint);
            using var limit = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(30));
            var found = (await client.Server.ComputerAppsAsync("lab", limit.Token)).Single(a => a.ProcessId == app.ProcessId && a.Launched);

            // Allow background prewarm from LaunchAsync/AppsAsync to finish so first watch models real Workbench usage.
            await Task.Delay(1500, limit.Token);

            async Task<(double TicketMs, double FirstBatchMs, ScreenMoment Moment)> WatchOnceAsync(string label)
            {
                var sw = Stopwatch.StartNew();
                string? ticket = await client.Server.OpenPreviewAsync("run", "lab", found.ProcessId, found.Port, 0, limit.Token);
                Assert.NotNull(ticket);
                double ticketMs = sw.Elapsed.TotalMilliseconds;
                using var stop = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
                ScreenMoment? first = null;
                double batchMs = 0;
                try
                {
                    await client.WatchRecordingAsync(ticket!, moment =>
                    {
                        first = moment;
                        batchMs = sw.Elapsed.TotalMilliseconds;
                        stop.Cancel();
                        return Task.CompletedTask;
                    }, stop.Token);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested && !limit.IsCancellationRequested) { }
                Assert.NotNull(first);
                Assert.NotEmpty(first!.Frames);
                Assert.True(FragmentedMp4.IsKey(first.Frames[0].AnnexB), $"{label}: first frame must be an IDR keyframe.");
                output.WriteLine($"{label}: ticket={ticketMs:F1}ms, firstBatch={batchMs:F1}ms, bytes={first.Frames[0].AnnexB.Length}");
                return (ticketMs, batchMs, first);
            }

            var firstWatch = await WatchOnceAsync("First watch (post-launch)");
            await Task.Delay(150, limit.Token);
            await app.Ui.TypeAsync("nameBox", "fresh-reopen");
            var warm1 = await WatchOnceAsync("Warm reopen #1");
            await Task.Delay(150, limit.Token);
            var warm2 = await WatchOnceAsync("Warm reopen #2");

            Assert.True(warm1.Moment.LastTicks > firstWatch.Moment.LastTicks, "Warm reopen must deliver fresh frames, not stale ones.");
            Assert.True(warm2.Moment.LastTicks >= warm1.Moment.LastTicks);
        }
        finally
        {
            folder.Delete(true);
        }
    }

    [Theory]
    [InlineData("net48")]
    [InlineData("net10.0-windows")]
    public async Task Standalone_recording_requires_video_support_and_finalizes_streamed_mp4(string framework)
    {
        string folder = Directory.CreateTempSubdirectory("unison-automatic-video-").FullName;
        try
        {
            string results;
            bool mp4;
            AutomationSession session = new(
                new SessionOptions
                {
                    ResultsFolder = folder,
                    Recordings = ScreenRecordings.Always,
                    AppWindows = AppWindows.Headless,
                    Video = new VideoSettings(10, 640, 80),
                }
            );
            await using (session)
            {
                results = session.ResultsFolder;
                Computer computer = await host.ConnectAsync(session);
                mp4 = computer.Info!.SupportsAppVideo;
                if (Environment.GetEnvironmentVariable("UNISON_TEST_HOST") is "native" or "framework-video")
                    Assert.True(computer.Info.SupportsAppVideo);
                var app = await computer.LaunchAsync(SampleFixture.ExecutableFor(framework));
                await app.Ui.TypeAsync("nameBox", "MP4 recording");
                await Task.Delay(750);
            }
            if (!mp4)
            {
                Assert.False(Directory.Exists(Path.Combine(results, "recordings")));
                return;
            }
            Assert.True(
                Directory.GetFiles(Path.Combine(results, "recordings"), "*.json").Length == 1,
                string.Join(Environment.NewLine, session.Timeline.Where(e => e.Kind == TimelineKind.Note))
            );
            var entry = Entry(results);
            Assert.Null(entry.Problem);
            Assert.NotNull(entry.LocalFile);
            Assert.EndsWith(".mp4", entry.LocalFile);
            var file = Path.Combine(results, "recordings", entry.LocalFile);
            Assert.Equal(entry.Bytes, new FileInfo(file).Length);
            Assert.False(File.Exists(entry.RemotePath));
            string boxes = Encoding.ASCII.GetString(File.ReadAllBytes(file));
            Assert.Contains("ftyp", boxes);
            Assert.Contains("moov", boxes);
            Assert.Contains("avc1", boxes);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public async Task Persistent_host_can_replay_a_retained_app_after_the_driver_disconnects()
    {
        string folder = Directory.CreateTempSubdirectory("unison-remote-video-").FullName;
        string? path = null;
        try
        {
            string results;
            await using (
                AutomationSession session = new(
                    new SessionOptions
                    {
                        ResultsFolder = folder,
                        Recordings = ScreenRecordings.Always,
                        KeepRecordingsOnHost = true,
                        AppWindows = AppWindows.Headless,
                        Video = new VideoSettings(5, 320, 70),
                    }
                )
            )
            {
                results = session.ResultsFolder;
                Computer computer = await host.ConnectAsync(session);
                AutomatedApp app = await computer.LaunchAsync(SampleFixture.ExecutableFor("net10.0-windows"));
                await app.Ui.Expect("greetButton").ToBeVisibleAsync();
                await Task.Delay(750);
                if (!computer.Info!.SupportsAppVideo)
                {
                    Assert.False(Directory.Exists(Path.Combine(results, "recordings")));
                    return;
                }
                path = Entry(results).RemotePath;
            }
            RecordingEntry entry = Entry(results);
            Assert.Null(entry.LocalFile);
            Assert.Equal(path, entry.RemotePath);
            Assert.True(entry.Frames > 0);
            Assert.Empty(Directory.GetFiles(Path.Combine(results, "recordings"), "*.mp4"));
            await using AutomationSession viewer = new();
            Computer reconnected = await host.ConnectAsync(viewer);
            ScreenMoment moment = await reconnected.RecordingMomentAsync(path, 0, long.MaxValue);
            Assert.NotEmpty(moment.Frames);
            Assert.InRange(moment.Format!.Width, 1, 320);

            // A fresh Server has no live reservation. Resolve the saved pin against the configured lab alias.
            Assert.Equal(reconnected.Fingerprint, entry.HostFingerprint);
            string serverFolder = Path.Combine(folder, "server");
            var lab = new Client.LabComputer(
                "desk",
                $"127.0.0.1:{host.Port}",
                DirectHost: true,
                HostKey: HostFixture.Key,
                HostFingerprint: reconnected.Fingerprint
            );
            AutomationServer.WriteConfig(serverFolder, new ServerConfig(0, null, Local: true, Computers: [lab]));
            string run = Path.Combine(serverFolder, "runs", "finished");
            Directory.CreateDirectory(Path.Combine(run, "recordings"));
            File.WriteAllText(
                Path.Combine(run, "run-state.json"),
                JsonSerializer.Serialize(
                    new Client.ServerRun("finished", "test", "", "me", "Passed", DateTimeOffset.UtcNow),
                    Rpc.JsonOptions()
                )
            );
            File.WriteAllText(
                Path.Combine(run, "recording-hosts.json"),
                JsonSerializer.Serialize(new Dictionary<string, string> { ["desk"] = reconnected.Fingerprint! }, Rpc.JsonOptions())
            );
            const string track = "recordings/app.json";
            File.WriteAllText(Path.Combine(run, track), JsonSerializer.Serialize(entry, Rpc.JsonOptions()));
            using AutomationServer server = new(serverFolder);
            using var client = await Client.ServerClient.ConnectAsync($"127.0.0.1:{server.Port}", fingerprint: server.Fingerprint);
            Assert.Null(await client.Server.LocalRecordingAsync("finished", track));
            var replay = await client.Server.RecordingMomentAsync("finished", track, 0, long.MaxValue);
            Assert.Equal(Path.GetExtension(path), Path.GetExtension(await client.RecordingNameAsync("finished", track)));
            Assert.Equal(moment.LastTicks - (long)Math.Round(entry.ClockOffsetMs * TimeSpan.TicksPerMillisecond), replay.LastTicks);
            using MemoryStream saved = new();
            await client.DownloadRecordingAsync("finished", track, saved);
            Assert.Equal(File.ReadAllBytes(path), saved.ToArray());
            Assert.Empty(Directory.GetFiles(run, "*.mp4", SearchOption.AllDirectories));
        }
        finally
        {
            if (path is not null && Path.GetDirectoryName(path) == Path.Combine(host.Files, "recordings"))
                File.Delete(path);
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public async Task Keeps_its_recording_as_the_run_chooses()
    {
        string folder = Path.Combine(Path.GetTempPath(), "unison-recordings-" + Guid.NewGuid().ToString("N"));
        try
        {
            // Always: brought into the results, even though the test passed.
            string always = await RunAsync(Path.Combine(folder, "always"), ScreenRecordings.Always);
            if (!Directory.Exists(Path.Combine(always, "recordings")))
            {
                await using AutomationSession check = new();
                Assert.False((await host.ConnectAsync(check)).Info!.SupportsAppVideo);
                return;
            }
            RecordingEntry kept = Entry(always);
            Assert.NotNull(kept.LocalFile);
            Assert.False(File.Exists(kept.RemotePath));
            Assert.Equal(kept.Bytes, new FileInfo(Path.Combine(always, "recordings", kept.LocalFile!)).Length);
            Assert.True(kept.Frames >= 2);
            Assert.True(kept.MegabytesPerMinute > 0);
            Assert.True(kept.PixelMbps > 0);
            Assert.True(kept.PixelBytes > 0);
            using (ScreenRecording recording = new(Path.Combine(always, "recordings", kept.LocalFile!)))
            {
                Assert.True(recording.Count > 0);
                Assert.NotNull(recording.Since(0, recording.LastTicks).Format);
            }

            // OnFailure discards passing sessions, including their live playback entries.
            string passed = await RunAsync(Path.Combine(folder, "passed"), ScreenRecordings.OnFailure);
            Assert.Empty(Directory.GetFiles(Path.Combine(passed, "recordings")));
            Assert.Empty(Directory.GetFiles(host.Files, "*.mp4", SearchOption.AllDirectories));

            // Never: nothing recorded.
            string never = await RunAsync(Path.Combine(folder, "never"), ScreenRecordings.Never);
            Assert.False(Directory.Exists(Path.Combine(never, "recordings")));
        }
        finally
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, true);
        }
    }

    [Fact]
    public async Task Is_heard_on_the_local_network()
    {
        IReadOnlyList<string> hosts = await AutomationSession.DiscoverAsync(TimeSpan.FromSeconds(4));
        Assert.Contains($"{Environment.MachineName}:{host.Port}", hosts, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Checks_prepares_and_exposes_a_direct_host_through_the_server()
    {
        string address = $"127.0.0.1:{host.Port}";
        Client.LabComputerCheck ok = await ComputerSetup.CheckDirectHostAsync(address, HostFixture.Key);
        Assert.Null(ok.Problem);
        Assert.Equal(Environment.MachineName, ok.Computer);
        Assert.True(ok.SignedIn);
        Assert.True(ok.HostPort);
        Assert.True(ok.Installed);

        Client.LabComputerCheck bad = await ComputerSetup.CheckDirectHostAsync(address, "wrong-key");
        Assert.NotNull(bad.Problem);
        Assert.Contains("not this host's", bad.Problem);

        string appDir = Path.Combine(Path.GetTempPath(), "unison-direct-app-" + Guid.NewGuid().ToString("N"));
        string serverFolder = Path.Combine(Path.GetTempPath(), "unison-direct-srv-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(appDir);
        try
        {
            File.WriteAllText(Path.Combine(appDir, "demo.txt"), "direct-upload");
            PreparedComputer prepared = await ComputerSetup.PrepareDirectHostAsync(
                "direct-pc",
                address,
                HostFixture.Key,
                null,
                [new AppDeployment("demo", appDir, "demo.txt", [])]
            );
            Assert.Null(prepared.Problem);
            Assert.True(prepared.Installed);
            Assert.True(prepared.PortOpen);
            string fp = File.ReadAllText(HostProtocol.FingerprintFile(host.Port)).Trim();
            Assert.Equal(fp, prepared.Fingerprint);
            Assert.Equal("direct-upload", File.ReadAllText(Path.Combine(host.Files, "deployed", "apps", "demo", "demo.txt")));
            Assert.True(File.Exists(Path.Combine(host.Files, "deployed", "apps.json")));

            AutomationServer.WriteConfig(serverFolder, new ServerConfig(0, null, [], Local: true));
            using AutomationServer server = new(serverFolder);
            using Client.ServerClient client = await Client.ServerClient.ConnectAsync(
                $"127.0.0.1:{server.Port}",
                fingerprint: server.Fingerprint
            );

            Client.LabComputer direct = new("colleague-pc", address, DirectHost: true, HostKey: HostFixture.Key, HostFingerprint: fp);
            Client.LabComputerCheck check = await client.Server.CheckLabComputerAsync(direct);
            Assert.Null(check.Problem);
            Assert.True(check.Installed);
            Assert.Equal(Environment.MachineName, check.Computer);

            await client.Server.SetLabComputerAsync(null, direct);
            IReadOnlyList<Client.ServerComputer> computers = await client.Server.ComputersAsync();
            Client.ServerComputer added = Assert.Single(computers, c => c.Name == "colleague-pc");
            Assert.True(added.Live);

            IReadOnlyList<Client.LiveComputer> live = await client.Server.LiveComputersAsync();
            Client.LiveComputer liveEntry = Assert.Single(live, c => c.Computer == "colleague-pc");
            Assert.Equal(fp, liveEntry.Fingerprint);

            await client.Server.RemoveLabComputerAsync("colleague-pc");
            Assert.DoesNotContain(await client.Server.ComputersAsync(), c => c.Name == "colleague-pc");
        }
        finally
        {
            if (Directory.Exists(appDir))
                Directory.Delete(appDir, true);
            if (Directory.Exists(serverFolder))
                Directory.Delete(serverFolder, true);
        }
    }
}
