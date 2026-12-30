using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using Unison.Client;
using Unison.Driver;
using Unison.Machine;
using Unison.Protocol;
using Unison.Server;
using Unison.Studio.Desktop;

internal static class StudioVideo
{
    // Dispose this scope before the decoders, even when a sibling viewer fails.
    private sealed class ViewerGroup(CancellationTokenSource limit) : IAsyncDisposable
    {
        private readonly List<Task> tasks = [];

        public Task Watch(ServerClient client, string ticket, Func<ScreenMoment, Task> display, CancellationToken stop)
        {
            var task = client.WatchRecordingAsync(ticket, display, stop);
            tasks.Add(task);
            return task;
        }

        public ValueTask DisposeAsync() => DrainAsync();

        public async ValueTask DrainAsync()
        {
            if (tasks.Count == 0) return;
            limit.Cancel();
            // The test observes viewer failures directly. Preserve the original exception on unwind.
            await Task.WhenAll(tasks).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            tasks.Clear();
        }
    }

    private static void RegisterRun(AutomationServer server, ScreenRecordings policy)
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var orders = (Dictionary<string, RunOrder>)typeof(AutomationServer).GetField("_orders", flags)!.GetValue(server)!;
        orders.Add("run", new("lab", "1", "test", new(), [], new("lab"), ["lab"], [], 1, policy));
        var runs = (List<ServerRun>)typeof(AutomationServer).GetField("_runs", flags)!.GetValue(server)!;
        runs.Add(new("run", "lab", "lab", "tester", "Running", DateTimeOffset.UtcNow));
    }

    internal static async Task DistributionAsync(string address, string key)
    {
        var folder = Directory.CreateTempSubdirectory("video-distribution-");
        try
        {
            var bench = Environment.GetEnvironmentVariable("VIDEO_BENCH");
            bool reduced = bench != null || Environment.GetEnvironmentVariable("VIDEO_TRANSCODE") == "1";
            AutomationServer.WriteConfig(folder.FullName, new ServerConfig(0, null, [], Local: true,
                VideoAdapter: Environment.GetEnvironmentVariable("VIDEO_ADAPTER"),
                VideoSessions: bench == "adaptive" ? 1 : bench != null ? 2 : reduced ? 1 : 0, VideoIdleSeconds: bench switch { "prewarm" => 5, "abandon" => 30, _ => 2 }));
            using var server = new AutomationServer(folder.FullName);
            var control = Path.Combine(folder.FullName, "runs", "run", "video.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(control)!);
            bool liveOnly = Environment.GetEnvironmentVariable("VIDEO_PREVIEW_ONLY") == "1";
            bool onFailure = Environment.GetEnvironmentVariable("VIDEO_ON_FAILURE") == "1";
            string results;
            await using (var session = new AutomationSession(new SessionOptions
            {
                AppWindows = AppWindows.Headless,
                ShowFrame = false,
                Recordings = liveOnly ? ScreenRecordings.Never : onFailure ? ScreenRecordings.OnFailure : ScreenRecordings.Always,
                VideoFile = control,
                ResultsFolder = Path.Combine(folder.FullName, "runs", "run", "results"),
            }))
            {
                RegisterRun(server, session.Options.Recordings);
                results = session.ResultsFolder;
                var computer = await session.ConnectAsync(address, key, fingerprint: Environment.GetEnvironmentVariable("VIDEO_PIN"));
                Console.WriteLine($"Application video supported: {computer.Info?.SupportsAppVideo}");
                var app = await computer.LaunchAsync("sample");
                var live = (Dictionary<string, (string, PreparedComputer)>)
                    typeof(AutomationServer).GetField("_live", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(server)!;
                live.Add("lab", ("run", new PreparedComputer("lab", address, key, computer.Fingerprint!, true, null)));
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(bench == "soak" ? 600 : bench != null ? 300 : 65));
                var token = limit.Token;
                Task<ServerClient> Connect() => ServerClient.ConnectAsync($"127.0.0.1:{server.Port}", fingerprint: server.Fingerprint);
                using var fast = await Connect();
                using var slow = await Connect();
                if ((await fast.Server.InfoAsync(token)).ReducedVideo != reduced)
                    throw new Exception("Unexpected preview capabilities.");
                if (await fast.Server.OpenRecordedVideoAsync("run", "lab", app.ProcessId + 1, app.Port, token) != null)
                    throw new Exception("Wrong application accepted.");
                async Task<string> Ticket(ServerClient client, int height = 0)
                {
                    while (true)
                    {
                        if (await client.Server.OpenPreviewAsync("run", "lab", app.ProcessId, app.Port, height, token) is string ticket)
                            return ticket;
                        await Task.Delay(100, token);
                    }
                }
                if (!liveOnly)
                    while (!Directory.Exists(Path.Combine(session.ResultsFolder, "recordings")) ||
                        Directory.GetFiles(session.ResultsFolder, "*.json", SearchOption.AllDirectories).Length == 0)
                        await Task.Delay(50, token);
                if (bench == "abandon")
                {
                    const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
                    var service = typeof(AutomationServer).GetField("_worker", fields)!.GetValue(server)!;
                    Process? Child() => (Process?)service.GetType().GetField("_process", fields)!.GetValue(service);
                    await fast.Server.PrewarmPreviewAsync("missing", token);
                    _ = await Ticket(fast);
                    if (Child() != null) throw new Exception("Inactive run or original ticket started a worker.");
                    await Task.WhenAll(fast.Server.PrewarmPreviewAsync("run", token), slow.Server.PrewarmPreviewAsync("run", token));
                    using var abandoned = Process.GetProcessById(Child()!.Id);
                    var idle = Stopwatch.StartNew();
                    await Task.Delay(5000, token);
                    await fast.Server.PrewarmPreviewAsync("run", token);
                    if (Child()?.Id != abandoned.Id) throw new Exception("Duplicate worker.");
                    await abandoned.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(8), token);
                    if (idle.Elapsed.TotalSeconds < 9 || Child() != null) throw new Exception("Unexpected speculative shutdown.");
                    Console.WriteLine($"Abandoned worker exited after {idle.Elapsed.TotalSeconds:F2}s despite repeated hints.");
                    return;
                }
                if (bench != null)
                {
                    await IntegratedBench.RunAsync(bench, app, server, Connect, Ticket, limit);
                    return;
                }
                int tier = reduced ? 480 : 0;
                if (reduced)
                    await fast.Server.PrewarmPreviewAsync("run", token);
                var first = await Ticket(fast, tier);
                var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var caughtUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var decoder = new FfmpegDecoder(replay: true);
                using var other = new FfmpegDecoder(replay: true);
                using var leave = CancellationTokenSource.CreateLinkedTokenSource(token);
                using var originalDecoder = new FfmpegDecoder(replay: true);
                await using var viewers = new ViewerGroup(limit);
                bool timeoutRace = reduced && Environment.GetEnvironmentVariable("VIDEO_TIMEOUT_RACE") == "1";
                var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                bool switching = false;
                int count = 0;
                int lastWidth = 0;
                var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var ages = new List<double>();
                var watching = viewers.Watch(fast, first, moment =>
                {
                    using var picture = decoder.Decode(moment);
                    if (reduced && picture.PixelSize.Height > 480)
                        throw new Exception("Reduced preview exceeded its limit.");
                    if (lastWidth != picture.PixelSize.Width)
                        Console.WriteLine($"Decoded width {lastWidth = picture.PixelSize.Width}, frame {moment.Frames[0].Id}");
                    if (picture.PixelSize.Width <= 320)
                        changed.TrySetResult();
                    if (count > 0)
                        ages.Add(TimeSpan.FromTicks(DateTime.UtcNow.Ticks - moment.LastTicks).TotalMilliseconds);
                    Interlocked.Increment(ref count);
                    started.TrySetResult();
                    return Task.CompletedTask;
                }, token);
                await Task.WhenAny(watching, started.Task).Unwrap().WaitAsync(token);
                if (reduced)
                {
                    // Let the speculative deadline pass with a connected viewer.
                    await Task.Delay(2200, token);
                    await app.Ui.TypeAsync("nameBox", "still watching");
                }
                try
                {
                    await fast.WatchRecordingAsync(first, _ => throw new Exception("Ticket reused"), token);
                    throw new Exception("Spent ticket accepted.");
                }
                catch (System.Net.WebSockets.WebSocketException) { }
                var stalled = viewers.Watch(slow, await Ticket(slow, tier), async moment =>
                {
                    using var picture = other.Decode(moment);
                    if (blocked.TrySetResult())
                        await release.Task.WaitAsync(token);
                    else
                        caughtUp.TrySetResult();
                }, leave.Token);
                await Task.WhenAny(stalled, blocked.Task).Unwrap().WaitAsync(token);
                int originals = 0;
                var original = reduced ? viewers.Watch(fast, await Ticket(fast), async moment =>
                {
                    if (Volatile.Read(ref switching))
                    {
                        // Hold a real callback until cleanup begins, then finish the decode.
                        pending.TrySetResult();
                        await Task.Delay(Timeout.Infinite, token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    }
                    using var picture = originalDecoder.Decode(moment);
                    if (originals == 0 && picture.PixelSize.Height <= 480)
                        throw new Exception("Original quality changed for another viewer.");
                    Interlocked.Increment(ref originals);
                }, token) : Task.CompletedTask;
                int before = count;
                for (int i = 0; i < 16; i++)
                {
                    await app.Ui.TypeAsync("nameBox", $"slow{i}");
                    await Task.Delay(125, token);
                }
                if (count < before + 3)
                    throw new Exception("A slow viewer stalled the other viewer.");
                if (timeoutRace)
                {
                    // Exceed the Server's ten-second acknowledgement deadline.
                    await Task.Delay(11000, token);
                    Volatile.Write(ref switching, true);
                }
                var switchTime = Stopwatch.StartNew();
                await fast.Server.SetRunVideoQualityAsync("run", "8,320,65", token);
                await Task.WhenAny(watching, changed.Task).Unwrap().WaitAsync(token);
                Console.WriteLine($"New 320px limit visible after {switchTime.ElapsedMilliseconds} ms.");
                if (timeoutRace)
                    await Task.WhenAny(original, pending.Task).Unwrap().WaitAsync(token);
                release.SetResult();
                try
                {
                    await Task.WhenAny(stalled, caughtUp.Task).Unwrap().WaitAsync(token);
                    if (timeoutRace) throw new Exception("Stalled viewer did not time out.");
                }
                catch (System.Net.WebSockets.WebSocketException) when (timeoutRace && !token.IsCancellationRequested)
                {
                    int prior = Volatile.Read(ref originals);
                    await viewers.DrainAsync();
                    if (original.IsFaulted) await original;
                    if (originals <= prior) throw new Exception("Original decode did not finish during cleanup.");
                    Console.WriteLine("Viewer timed out during resize. In-flight original decode drained before disposal.");
                    return;
                }
                leave.Cancel();
                try { await stalled; } catch (OperationCanceledException) { }
                if (reduced)
                {
                    const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                    object worker = typeof(AutomationServer).GetField("_worker", flags)!.GetValue(server)!;
                    using var process = Process.GetProcessById(((Process)worker.GetType().GetField("_process", flags)!.GetValue(worker)!).Id);
                    process.Kill();
                    await process.WaitForExitAsync(token);
                    await app.Ui.TypeAsync("nameBox", "worker exited");
                    try
                    {
                        await watching.WaitAsync(token);
                        throw new Exception("Worker failure was not reported.");
                    }
                    catch (System.IO.IOException) { }
                    Console.WriteLine("Shared 480p session failed independently of original.");
                    // Open a new tier on the replacement worker, then release it
                    // while the original is still playing.
                    using var retry = CancellationTokenSource.CreateLinkedTokenSource(token);
                    using var retryDecoder = new FfmpegDecoder(replay: true);
                    Process? replacement = null;
                    try
                    {
                        await fast.WatchRecordingAsync(await Ticket(fast, 720), moment =>
                        {
                            using var picture = retryDecoder.Decode(moment);
                            if (picture.PixelSize.Width > 320)
                                throw new Exception("Recovery upscaled a small source.");
                            var child = (Process)worker.GetType().GetField("_process", flags)!.GetValue(worker)!;
                            replacement = Process.GetProcessById(child.Id);
                            retry.Cancel();
                            return Task.CompletedTask;
                        }, retry.Token);
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                    if (replacement == null)
                        throw new Exception("Failed to start replacement worker.");
                    using (replacement)
                        await replacement.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(10), token);
                    Console.WriteLine("Worker restarted and exited after idle timeout.");
                }
                before = reduced ? originals : count;
                for (int i = 0; i < 5; i++)
                {
                    await app.Ui.TypeAsync("nameBox", $"after{i}");
                    await Task.Delay(160, token);
                }
                var files = Directory.GetFiles(session.ResultsFolder, "*.mp4", SearchOption.AllDirectories);
                if ((reduced ? originals : count) <= before || files.Length != (liveOnly ? 0 : 2))
                    throw new Exception($"Unexpected segments ({files.Length}) or preview stalled on disconnect.");
                foreach (var file in files)
                {
                    using var recording = new ScreenRecording(file);
                    if (recording.Count < 2)
                        throw new Exception("Missing recorded frames.");
                }
                Console.WriteLine($"Decoded {count} batches, {files.Length} segments. Late join, stalled viewer and disconnect passed.");
                limit.Cancel();
                try { await (reduced ? original : watching); } catch (OperationCanceledException) { }
                ages.Sort();
                Console.WriteLine($"Local frame age after decoding, excluding startup: median {ages[ages.Count/2]:F1} ms, p95 {ages[(int)(ages.Count*.95)]:F1} ms.");
            }
            var segments = Directory.GetFiles(results, "*.mp4", SearchOption.AllDirectories);
            foreach (string segment in segments)
            {
                using var recording = new ScreenRecording(segment);
                using var replay = new FfmpegDecoder(replay: true);
                using var end = replay.Decode(recording.Since(0, recording.LastTicks));
                Console.WriteLine($"Replayed final picture {end.PixelSize.Width}x{end.PixelSize.Height} from {recording.Count} frames.");
            }
            if (Environment.GetEnvironmentVariable("VIDEO_SAVE") is { Length: > 0 } output)
            {
                Directory.CreateDirectory(output);
                foreach (string segment in segments)
                    File.Copy(segment, Path.Combine(output, Path.GetFileName(segment)));
            }
            int kept = segments.Length;
            if (kept != (onFailure || liveOnly ? 0 : 2))
                throw new Exception($"Wrong number of retained segments: {kept}");
            Console.WriteLine($"Retained {kept} segments after session cleanup.");
        }
        finally
        {
            folder.Delete(true);
        }
    }

    internal static async Task CheckAsync(Image image, AutomatedApp app, IAutomationHost host, Process hostProcess, int port, string key, string fingerprint)
    {
        var folder = Directory.CreateTempSubdirectory("video-server-");
        try
        {
            AutomationServer.WriteConfig(folder.FullName, new ServerConfig(0, null, [], Local: true));
            using var server = new AutomationServer(folder.FullName);
            // Supply just the scheduler's reservation. Discovery, authorization and negotiation use real RPC connections.
            var live =
                (Dictionary<string, (string, PreparedComputer)>)
                    typeof(AutomationServer).GetField("_live", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(server)!;
            live.Add("lab", ("run", new PreparedComputer("lab", $"127.0.0.1:{port}", key, fingerprint, true, null)));
            Task<ServerClient> Connect() => ServerClient.ConnectAsync($"127.0.0.1:{server.Port}", fingerprint: server.Fingerprint);
            using var first = await Connect();
            using var second = await Connect();
            RegisterRun(server, ScreenRecordings.Never);
            var found = (await first.Server.ComputerAppsAsync("lab")).Single(a => a.ProcessId == app.ProcessId && a.Launched);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            async Task ExpectRejected(Func<Task> call)
            {
                try
                {
                    await call();
                }
                catch (StreamJsonRpc.RemoteInvocationException)
                {
                    return;
                }
                throw new Exception("Invalid video request accepted.");
            }
            if (Environment.GetEnvironmentVariable("VIDEO_DESKTOP") == "1")
            {
                string view = await first.Server.OpenScreenAsync("lab", new ScreenRequest(0, 640, 15, 360), limit.Token);
                try
                {
                    await ExpectRejected(() => second.Server.DesktopOfferAsync(view));
                    await ExpectRejected(() => second.Server.AnswerDesktopAsync(view, "invalid"));
                    string offer = await first.Server.DesktopOfferAsync(view, limit.Token);
                    using var stop = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
                    int width = 0;
                    try
                    {
                        await new WindowsVideoPlayer().PlayAsync(
                            offer,
                            answer => first.Server.AnswerDesktopAsync(view, answer, stop.Token),
                            async picture =>
                            {
                                using (picture)
                                {
                                    Console.WriteLine($"Desktop decoded {picture.PixelSize}");
                                    if (width == 0)
                                    {
                                        width = picture.PixelSize.Width;
                                        await first.Server.ChangeScreenAsync(view, new ScreenRequest(0, 1920, 15, 1080), stop.Token);
                                    }
                                    else if (picture.PixelSize.Width > width)
                                        stop.Cancel();
                                }
                            },
                            stop.Token
                        );
                    }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested && !limit.IsCancellationRequested) { }
                    if (!stop.IsCancellationRequested || limit.IsCancellationRequested)
                        throw new Exception("Desktop resize failed.");
                    Console.WriteLine("Desktop negotiated, rejected foreign viewer and resized.");
                }
                finally
                {
                    await first.Server.CloseScreenAsync(view);
                }
                return;
            }
            await ExpectRejected(() =>
                first.Server.OpenRecordedVideoAsync("wrong", "lab", found.ProcessId, found.Port));
            var ticket = await first.Server.OpenRecordedVideoAsync("run", "lab", found.ProcessId, found.Port)
                ?? throw new Exception("No live preview.");
            using var decoder = new FfmpegDecoder(replay: true);
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
            try
            {
                await first.WatchRecordingAsync(ticket, moment =>
                {
                    using var picture = decoder.Decode(moment);
                    Console.WriteLine($"Server preview decoded {picture.PixelSize}");
                    cancel.Cancel();
                    return Task.CompletedTask;
                }, cancel.Token);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested && !limit.IsCancellationRequested) { }
            if (!cancel.IsCancellationRequested || limit.IsCancellationRequested)
                throw new Exception("No live picture.");
        }
        finally
        {
            folder.Delete(true);
        }
    }
}
