using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Unison.Client;
using Unison.Driver;
using Unison.Server;
using Unison.Studio.Desktop;

internal static class IntegratedBench
{
    private sealed class Viewer(int height)
    {
        public readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly List<double> Ages = [];
        public readonly List<long> Ticks = [];
        public readonly MemoryStream Payload = new();
        public volatile bool Measure;
        public string Size = "";
        public long Startup;

        public async Task Watch(Func<Task<ServerClient>> connect, Func<ServerClient, int, Task<string>> ticket, CancellationToken stop)
        {
            using var client = await connect();
            using var decoder = new FfmpegDecoder(replay: true);
            var clock = Stopwatch.StartNew();
            await client.WatchRecordingAsync(await ticket(client, height), moment =>
            {
                foreach (var frame in moment.Frames)
                {
                    Payload.Write(frame.AnnexB);
                    Ticks.Add(frame.UtcTicks);
                }
                using var picture = decoder.Decode(moment);
                if (Size == "")
                {
                    Size = picture.PixelSize.ToString();
                    Startup = clock.ElapsedMilliseconds;
                    Ready.SetResult();
                }
                if (Measure)
                    Ages.Add(TimeSpan.FromTicks(DateTime.UtcNow.Ticks - moment.LastTicks).TotalMilliseconds);
                return Task.CompletedTask;
            }, stop);
        }
    }

    public static async Task RunAsync(string label, AutomatedApp app, AutomationServer server,
        Func<Task<ServerClient>> connect, Func<ServerClient, int, Task<string>> ticket, CancellationTokenSource limit)
    {
        var token = limit.Token;
        using var control = await connect();
        await app.Ui.SetWindowAsync(1600, 900);
        await control.Server.SetRunVideoQualityAsync("run", "12,1920,90", token);
        await Task.Delay(1800, token);
        if (label == "browser")
        {
            Console.WriteLine($"Browser probe ?port={server.Port}&pid={app.ProcessId}&endpoint={app.Port}");
            for (int i = 0; i < 400; i++)
            {
                await app.Ui.SetAsync("nameBox", $"Browser {i:D4}", cancellation: token);
                await Task.Delay(150, token);
            }
            return;
        }
        if (label is "soak" or "adaptive")
        {
            await SoakAsync(app, server, connect, ticket, limit, label == "adaptive");
            return;
        }
        if (label is "startup" or "prewarm")
        {
            await MeasureStartupAsync(server, connect, ticket, token, label == "prewarm");
            return;
        }
        Viewer[] views = [new(0), new(720), new(480), new(480)];
        List<Task> jobs = [];
        foreach (var view in views)
        {
            Task job = Task.Run(() => view.Watch(connect, ticket, token), token);
            jobs.Add(job);
            await Task.WhenAny(job, view.Ready.Task).Unwrap().WaitAsync(token);
            if (!view.Ready.Task.IsCompleted)
                throw new EndOfStreamException("Preview ended before the first decoded picture.");
            Console.WriteLine($"Ready {view.Size} in {view.Startup}ms");
        }
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var worker = typeof(AutomationServer).GetField("_worker", flags)!.GetValue(server)!;
        using var child = Process.GetProcessById(((Process)worker.GetType().GetField("_process", flags)!.GetValue(worker)!).Id);
        long[] start = views.Select(v => v.Payload.Length).ToArray();
        foreach (var v in views) v.Measure = true;
        var cpu = child.TotalProcessorTime;
        var clock = Stopwatch.StartNew();
        for (int i = 0; i < 420; i++)
        {
            await app.Ui.SetAsync("nameBox", $"Test {i:D4} - {i * 73:D5}", cancellation: token);
            if (i % 70 == 35)
            {
                await app.Ui.SelectAsync("tabs", "Dialogs");
                await Task.Delay(300, token);
                await app.Ui.SelectAsync("tabs", "Basics");
            }
            if (i % 100 == 0)
            {
                child.Refresh();
                Console.WriteLine($"edit={i} worker private={child.PrivateMemorySize64/1048576.0:F1} MiB handles={child.HandleCount}");
            }
            await Task.Delay(100, token);
        }
        await Task.Delay(800, token);
        var seconds = clock.Elapsed.TotalSeconds;
        child.Refresh();
        Console.WriteLine($"seconds={seconds:F2} worker cores={(child.TotalProcessorTime-cpu).TotalSeconds/seconds:F3} peakWS={child.PeakWorkingSet64/1048576.0:F1}");
        bool disconnected = jobs.Any(job => job.IsCompleted);
        limit.Cancel();
        try { await Task.WhenAll(jobs); } catch (OperationCanceledException) { }
        if (jobs.Any(t => t.IsFaulted)) throw jobs.First(t => t.IsFaulted).Exception!;
        if (disconnected) throw new EndOfStreamException("Viewer exited during measurement.");
        for (int i = 0; i < views.Length; i++)
        {
            var v = views[i];
            if (v.Ages.Count == 0)
                throw new InvalidDataException($"No measured pictures for viewer {i}.");
            v.Ages.Sort();
            string stem = Path.Combine("artifacts", $"bench-{Path.GetFileName(label)}-{i}");
            using (var output = File.Create(stem + ".h264"))
                v.Payload.WriteTo(output);
            File.WriteAllLines(stem + ".ticks", v.Ticks.Select(t => t.ToString()));
            Console.WriteLine($"{v.Size} batches={v.Ages.Count} kbps={(v.Payload.Length-start[i])*8/seconds/1000:F1} median={v.Ages[v.Ages.Count/2]:F1} p95={v.Ages[(int)(v.Ages.Count*.95)]:F1}");
        }
    }

    private static async Task SoakAsync(AutomatedApp app, AutomationServer server, Func<Task<ServerClient>> connect,
        Func<ServerClient, int, Task<string>> ticket, CancellationTokenSource limit, bool singleSlot)
    {
        int[] heights = singleSlot ? [0, -1] : [0, 720, 480, -1];
        int[] counts = new int[heights.Length];
        var clock = Stopwatch.StartNew();
        var changes = new List<int>();
        var token = limit.Token;
        using var client = await connect();
        async Task Watch(int index)
        {
            using var decoder = new FfmpegDecoder(replay: true);
            int height = heights[index];
            await client.WatchRecordingAsync(await ticket(client, height), moment =>
            {
                using var picture = decoder.Decode(moment);
                int actual = picture.PixelSize.Height;
                Interlocked.Increment(ref counts[index]);
                if (height >= 0 && actual != (height == 0 ? 900 : height))
                    throw new InvalidDataException($"Fixed viewer {index} changed to {actual}p.");
                if (height != -1) return Task.CompletedTask;
                if (changes.LastOrDefault() != actual)
                {
                    changes.Add(actual);
                    Console.WriteLine($"t={clock.Elapsed.TotalSeconds:F1} Auto={actual}p");
                }
                // Delay only this viewer's acknowledgement for part of each minute.
                return clock.Elapsed.TotalSeconds % 60 is >= 8 and < 18 ? Task.Delay(300, token) : Task.CompletedTask;
            }, token);
        }

        Task[] jobs = Enumerable.Range(0, heights.Length).Select(Watch).ToArray();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var worker = typeof(AutomationServer).GetField("_worker", flags)!.GetValue(server)!;
        using var lab = Process.GetCurrentProcess();
        int edit = 0, report = 10;
        int[] last = new int[counts.Length];
        try
        {
            while (clock.Elapsed.TotalMinutes < (singleSlot ? 1 : 5))
            {
                foreach (var job in jobs)
                    if (job.IsCompleted)
                    {
                        await job;
                        throw new EndOfStreamException("Viewer exited early.");
                    }
                await app.Ui.SetAsync("nameBox", $"Test {edit++:D6}", cancellation: token);
                if (!singleSlot && clock.Elapsed.TotalSeconds >= report)
                {
                    var child = (Process)worker.GetType().GetField("_process", flags)!.GetValue(worker)!;
                    child.Refresh();
                    lab.Refresh();
                    Console.WriteLine($"t={report} batches={string.Join(",", counts)} worker={child.Id} privateMiB={child.PrivateMemorySize64/1048576d:F1} handles={child.HandleCount} cpuSeconds={child.TotalProcessorTime.TotalSeconds:F2} labMiB={lab.PrivateMemorySize64/1048576d:F1} labHandles={lab.HandleCount}");
                    for (int i = 0; i < last.Length; i++)
                    {
                        if (counts[i] == last[i]) throw new IOException($"Viewer {i} stalled.");
                        last[i] = counts[i];
                    }
                    report += 30;
                }
                await Task.Delay(100, token);
            }
        }
        finally
        {
            limit.Cancel();
            await Task.WhenAll(jobs).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        foreach (var job in jobs)
            if (job.IsFaulted) await job;
        if (!changes.Contains(480) || !changes.Contains(720) || changes.Last() != 900 || counts.Any(n => n == 0))
            throw new InvalidDataException("Adaptive viewer did not reduce and recover.");
        Console.WriteLine($"Completed {edit} edits, batches={string.Join(",", counts)}, Auto changes={changes.Count-1}");
    }

    // VideoLab uses a two-second worker idle timeout. Verify reuse by PID.
    private static async Task MeasureStartupAsync(AutomationServer server, Func<Task<ServerClient>> connect,
        Func<ServerClient, int, Task<string>> ticket, CancellationToken token, bool prewarm)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var worker = typeof(AutomationServer).GetField("_worker", flags)!.GetValue(server)!;
        var process = worker.GetType().GetField("_process", flags)!;
        var slots = (bool[])worker.GetType().GetField("_slots", flags)!.GetValue(worker)!;
        const int height = 720;
        int previous = 0;
        // Rotate the order so every strategy occupies each position once.
        int[] leads = prewarm ? [-1, 0, 500, 1500, 3000] : [-1, -1];
        for (int i = 0; i < (prewarm ? leads.Length : 6); i++)
        {
            for (int j = 0; j < leads.Length; j++)
            {
                bool warm = !prewarm && j == 1;
                int lead = leads[(i + j) % leads.Length];
                using var client = await connect();
                using var initialDecoder = prewarm ? null : new FfmpegDecoder(replay: true);
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
                if (lead > 0)
                {
                    var ahead = Stopwatch.StartNew();
                    await client.Server.PrewarmPreviewAsync("run", token);
                    await Task.Delay(Math.Max(0, lead - (int)ahead.ElapsedMilliseconds), token);
                }
                var clock = Stopwatch.StartNew();
                string key = await ticket(client, height);
                long issued = clock.ElapsedMilliseconds;
                if (lead == 0)
                    await client.Server.PrewarmPreviewAsync("run", token);
                using var studioDecoder = prewarm ? new FfmpegDecoder(replay: true) : null;
                var decoder = initialDecoder ?? studioDecoder!;
                bool decoded = false;
                try
                {
                    await client.WatchRecordingAsync(key, moment =>
                    {
                        long received = clock.ElapsedMilliseconds;
                        using var picture = decoder.Decode(moment);
                        long done = clock.ElapsedMilliseconds;
                        int pid = ((Process)process.GetValue(worker)!).Id;
                        if ((pid == previous) != warm || picture.PixelSize.Height != height)
                            throw new InvalidDataException("Unexpected worker reuse or preview resolution.");
                        previous = pid;
                        Console.WriteLine($"round={i+1} warm={warm} lead={lead} pid={pid} ticket={issued} delivery={received-issued} decode={done-received} total={done}");
                        decoded = true;
                        stop.Cancel();
                        return Task.CompletedTask;
                    }, stop.Token);
                }
                catch (OperationCanceledException) when (decoded) { }
                if (!decoded) throw new EndOfStreamException("No preview received.");
                // Require a new encoder session even on the warm connection.
                while (Array.Exists(slots, used => used))
                    await Task.Delay(25, token);
                if (prewarm || warm)
                    while (process.GetValue(worker) != null)
                        await Task.Delay(100, token);
            }
        }
    }
}
