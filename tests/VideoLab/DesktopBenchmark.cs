using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Unison.Driver;
using Unison.Host;
using Unison.Machine;
using Unison.Studio.Desktop;

// Opt in explicitly. Real monitor pixels are decoded in memory and immediately discarded.
internal static class DesktopBenchmark
{
    internal static async Task ResourcesAsync()
    {
        using var process = Process.GetCurrentProcess();
        async Task Probe(string name, Action cycle)
        {
            int warmHandles = 0;
            for (int i = 1; i <= 20; i++)
            {
                cycle();
                if (i == 1 || i % 5 == 0)
                {
                    await Task.Delay(250);
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    process.Refresh();
                    // Ignore initialization. The leaking transform grew by 45
                    // handles from cycle 5 to 20 in both encoder probes.
                    if (i == 5)
                        warmHandles = process.HandleCount;
                    if (i == 20 && (name is "encoder" or "warm") && process.HandleCount - warmHandles >= 30)
                        throw new InvalidOperationException($"{name} gained {process.HandleCount - warmHandles} handles after warm-up.");
                    Console.WriteLine(
                        $"{name} {i} handles {process.HandleCount} threads {process.Threads.Count} private MiB {process.PrivateMemorySize64 / 1048576}"
                    );
                }
            }
        }
        await Probe(
            "capture",
            () =>
            {
                using var canvas = new ScreenCanvas(new ScreenRequest(0, 640, 15, 360));
                canvas.Capture(50);
            }
        );
        await Probe(
            "encoder",
            () =>
            {
                using var codec = new WindowsCodec(15, 1500000, 640, 480);
                codec.Process(new byte[640 * 480 * 3 / 2], 0, 1500000, true);
            }
        );
        using (var keepAlive = new Unison.Studio.Desktop.FfmpegDecoder())
            await Probe(
                "warm",
                () =>
                {
                    using var codec = new WindowsCodec(15, 1500000, 640, 480);
                    codec.Process(new byte[640 * 480 * 3 / 2], 0, 1500000, true);
                }
            );
        await Probe(
            "peer",
            () =>
            {
                using var peer = new VideoPeer();
                peer.Offer(desktop: true);
            }
        );
    }

    internal static async Task RunAsync(Computer computer, Process host)
    {
        using var receiver = Process.GetCurrentProcess();
        int cycles = int.TryParse(Environment.GetEnvironmentVariable("VIDEO_CYCLES"), out var countOverride) ? countOverride : 6;
        if (cycles is < 1 or > 1000)
            throw new ArgumentOutOfRangeException(nameof(cycles));
        for (int i = 0; i < cycles; i++)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            var clock = Stopwatch.StartNew();
            int count = 0;
            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int initialWidth = 0;
            bool small = i % 2 == 0;
            var low = new ScreenRequest(0, 1280, 15, 720);
            var high = new ScreenRequest(0, 3840, 15, 2160);
            await using (var watch = await computer.WatchScreenAsync(small ? low : high, _ => { }, timeout.Token))
            {
                var offer = await watch.Offer.WaitAsync(timeout.Token);
                var play = Task.Run(() =>
                    new WindowsVideoPlayer().PlayAsync(
                        offer,
                        watch.AnswerAsync,
                        picture =>
                        {
                            using (picture)
                            {
                                if (Interlocked.Increment(ref count) == 1)
                                {
                                    initialWidth = picture.PixelSize.Width;
                                    Console.WriteLine($"Cycle {i + 1} {picture.PixelSize} first {clock.ElapsedMilliseconds} ms");
                                    first.TrySetResult();
                                }
                                else if (picture.PixelSize.Width != initialWidth)
                                    changed.TrySetResult();
                            }
                            return Task.CompletedTask;
                        },
                        stop.Token
                    )
                );
                try
                {
                    await await Task.WhenAny(play, first.Task).WaitAsync(timeout.Token);
                    if (play.IsCompleted)
                        throw new Exception("Viewer exited before first frame.");
                    var sample = Stopwatch.StartNew();
                    var cpu = host.TotalProcessorTime;
                    var clientCpu = receiver.TotalProcessorTime;
                    await Task.Delay(i < 6 ? 3500 : 500, timeout.Token);
                    double seconds = sample.Elapsed.TotalSeconds;
                    Console.WriteLine(
                        FormattableString.Invariant(
                            $"Host {(host.TotalProcessorTime - cpu).TotalSeconds / seconds:F3} receiver {(receiver.TotalProcessorTime - clientCpu).TotalSeconds / seconds:F3} cores, {(Volatile.Read(ref count) - 1) / seconds:F2} changed fps"
                        )
                    );
                    var resize = Stopwatch.StartNew();
                    await watch.RequestAsync(small ? high : low);
                    await await Task.WhenAny(play, changed.Task).WaitAsync(timeout.Token);
                    if (play.IsCompleted)
                        throw new Exception("Viewer exited before resize.");
                    Console.WriteLine($"Resize {resize.ElapsedMilliseconds} ms");
                }
                finally
                {
                    stop.Cancel();
                    try
                    {
                        await play;
                    }
                    catch (OperationCanceledException) when (!timeout.IsCancellationRequested) { }
                }
            }
            await Task.Delay(500);
            host.Refresh();
            Console.WriteLine(
                $"After disconnect Host private {host.PrivateMemorySize64 / 1048576} MiB working set {host.WorkingSet64 / 1048576} MiB handles {host.HandleCount}"
            );
        }
        await Task.Delay(8000);
        host.Refresh();
        Console.WriteLine(
            $"Settled Host private {host.PrivateMemorySize64 / 1048576} MiB working set {host.WorkingSet64 / 1048576} MiB handles {host.HandleCount}"
        );
    }
}
