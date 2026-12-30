using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Unison.Driver;
using Unison.Host;
using Unison.Machine;
using Unison.Studio.Desktop;
using Unison.Studio.ViewModels;
using Unison.Studio.Views;

// Opt-in local or two-machine test. Keep desktop pixels in memory and report only timings.
internal static class DesktopLatency
{
    [DllImport("user32")] private static extern bool GetCursorPos(out System.Drawing.Point point);
    [DllImport("user32")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32")] private static extern IntPtr WindowFromPoint(System.Drawing.Point point);
    [DllImport("user32")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, System.Text.StringBuilder name, int capacity);

    private sealed class Viewer : DesktopSurface
    {
        internal void Display(VideoPicture? frame, ScreenFormat? format)
        {
            ShowPicture(frame);
            ShowOverlay(format, null, true, "");
        }

        internal PixelPoint Sample(PixelPoint source, ScreenFormat format)
        {
            var area = Children[0].Bounds;
            return this.PointToScreen(new Point(area.X + source.X * area.Width / format.SourceWidth,
                area.Y + source.Y * area.Height / format.SourceHeight));
        }
    }

    private sealed class Probe(ScreenFormat format) : IDisposable
    {
        private readonly int width = format.SourceWidth;
        private readonly int height = format.SourceHeight;
        private readonly MonitorDuplication monitor = MonitorDuplication.For(new(0, 0, format.SourceWidth, format.SourceHeight));
        private readonly uint[] sampled = new uint[2];
        private bool hasSample;
        private long seen;

        public void Dispose() => monitor.Release();

        private bool Read(ReadOnlySpan<System.Drawing.Point> points, bool acceptInitial, ref double maxReadbackMs, ref int recoveries)
        {
            const int maxTransientRetries = 5;
            int failures = 0;
            int lastHr = 0;
            while (true)
            {
                DuplicationResult result = monitor.SamplePixels(points, sampled, ref seen, 100, acceptInitial);
                if (result == DuplicationResult.Updated)
                {
                    hasSample = true;
                    double readMs = monitor.LastReadbackTicks * 1000.0 / Stopwatch.Frequency;
                    if (readMs > maxReadbackMs) maxReadbackMs = readMs;
                    if (failures > 0)
                    {
                        recoveries += failures;
                        Console.WriteLine($"DXGI probe recovered after {failures} transient failure(s) (hr=0x{lastHr:X8})");
                    }
                    return true;
                }
                if (result == DuplicationResult.Same)
                {
                    if (failures > 0)
                    {
                        recoveries += failures;
                        Console.WriteLine($"DXGI probe recovered after {failures} transient failure(s) (hr=0x{lastHr:X8})");
                    }
                    return false;
                }
                lastHr = monitor.LastError;
                if (++failures > maxTransientRetries)
                    throw new Exception($"Desktop duplication unavailable (0x{lastHr:X8}).");
                Thread.Sleep(50);
            }
        }

        private void CheckBounds(PixelPoint p)
        {
            if (p.X < 0 || p.X >= width || p.Y < 0 || p.Y >= height)
                throw new Exception("Latency windows must fit on the primary monitor.");
        }

        private static bool Matches(uint bgra, bool green)
        {
            int g = (int)((bgra >> 8) & 0xFF);
            int r = (int)((bgra >> 16) & 0xFF);
            // Tone mapping can darken saturated patches on the remote display.
            return green ? g - r > 95 : r - g > 95;
        }

        private static string FormatBgr(uint bgra) =>
            $"{bgra & 0xFF:X2}-{(bgra >> 8) & 0xFF:X2}-{(bgra >> 16) & 0xFF:X2}";

        internal (double Source, double Total, uint Accumulated, double ProbeReadMaxMs, int Recoveries) Measure(
            PixelPoint? source, PixelPoint viewer, bool green, Func<long> send)
        {
            CheckBounds(viewer);
            if (source.HasValue) CheckBounds(source.Value);
            Span<System.Drawing.Point> points = source.HasValue
                ? [new(source.Value.X, source.Value.Y), new(viewer.X, viewer.Y)]
                : [new(viewer.X, viewer.Y)];
            int viewerIndex = source.HasValue ? 1 : 0;
            double maxReadbackMs = 0;
            int recoveries = 0;
            long warmup = Stopwatch.GetTimestamp();
            do
            {
                Read(points, acceptInitial: true, ref maxReadbackMs, ref recoveries);
            }
            while ((!hasSample || !Matches(sampled[viewerIndex], !green)) && Stopwatch.GetElapsedTime(warmup).TotalSeconds < 12);
            if (!hasSample || (source.HasValue && !Matches(sampled[0], !green)) || !Matches(sampled[viewerIndex], !green))
                throw new Exception($"Source or viewer test patch obscured or out of sync. BGR: {FormatBgr(sampled[viewerIndex])}");
            long start = Dispatcher.UIThread.Invoke(send);
            maxReadbackMs = 0;
            double first = 0;
            while (Stopwatch.GetElapsedTime(start).TotalSeconds < 10)
            {
                if (!Read(points, acceptInitial: false, ref maxReadbackMs, ref recoveries) || monitor.LastPresentTime <= start)
                    continue;
                double elapsed = Stopwatch.GetElapsedTime(start, monitor.LastPresentTime).TotalMilliseconds;
                if (source.HasValue && first == 0 && Matches(sampled[0], green)) first = elapsed;
                if ((!source.HasValue || first > 0) && Matches(sampled[viewerIndex], green))
                    return (first, elapsed, monitor.AccumulatedFrames, maxReadbackMs, recoveries);
            }
            throw new TimeoutException($"Patch did not change. BGR: {FormatBgr(sampled[viewerIndex])}");
        }
    }

    // Scroll a fixed table beneath a moving dialog, leaving the timing patch stationary.
    private sealed class Motion : Control
    {
        private readonly FormattedText[] lines = Enumerable.Range(1, 50).Select(i =>
            new FormattedText($"Order {i:000}          Warehouse {i%7}          Dispatch {i%24:00}:30          Qty {i*73}          Ready for review",
                System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Typeface.Default, 16, Brushes.Black)).ToArray();
        internal readonly Stopwatch Clock = new();
        internal int Draws;

        public override void Render(DrawingContext context)
        {
            Draws++;
            double t = Clock.Elapsed.TotalSeconds;
            context.FillRectangle(Brushes.White, new Rect(Bounds.Size));
            for (int i = 0; i < lines.Length; i++)
            {
                double y = (i * 32 - t * 280 + 1600 * (1 + Math.Floor(t * 280 / 1600))) % 1600 - 32;
                if (y > Bounds.Height) continue;
                if (i % 2 == 0) context.FillRectangle(Brushes.LightBlue, new Rect(0, y, Bounds.Width, 32));
                context.DrawText(lines[i], new Point(12, y + 5));
            }
            double x = 340 + 250 * Math.Sin(t * 2);
            context.FillRectangle(Brushes.SlateGray, new Rect(x, 120, 310, 160));
            context.FillRectangle(Brushes.WhiteSmoke, new Rect(x + 2, 148, 306, 130));
            context.DrawText(lines[0], new Point(x + 10, 160));
            context.FillRectangle(Brushes.Green, new Rect(x + 12, 218, 140 + 120 * Math.Sin(t * 4), 16));
        }
    }

    internal static async Task TargetAsync(Window window)
    {
        var target = new Border { Background = Brushes.Red };
        var key = Guid.NewGuid().ToString("N");
        string folder = Environment.CurrentDirectory;
        string config = System.IO.Path.Combine(folder, "settings.json");
        bool offscreen = System.IO.File.Exists("source.txt") && System.IO.File.ReadAllText("source.txt").Trim() == "offscreen";
        if (offscreen) System.IO.File.Delete("source.txt");
        using var host = Process.Start(new ProcessStartInfo(System.IO.Path.Combine(folder, "host", "Unison.Host.Avalonia.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true,
            Environment = { ["VIDEO_LAB_MOTION"] = offscreen ? "1" : "0" },
            ArgumentList = { "--console", "--port", "54893", "--key", key, "--files", System.IO.Path.Combine(folder, "files"), "--settings", config }
        })!;
        window.Content = target;
        window.Width = 180;
        window.Height = 120;

        window.Position = new PixelPoint(900, 600);
        var motion = new Motion();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        if (offscreen) window.Hide();
        else if (System.IO.File.Exists("motion.txt"))
        {
            window.Width = 1080;
            window.Height = 650;
            window.Position = new PixelPoint(100, 100);
            window.Content = null;
            target.Width = 180;
            target.Height = 120;
            target.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
            target.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top;
            window.Content = new Grid { Children = { motion, target } };
            timer.Tick += (_, _) => motion.InvalidateVisual();
            motion.Clock.Start();
            timer.Start();
        }
        window.Title = "Latency target";
        window.ShowInTaskbar = true;

        target.Focusable = true;

        int left = 0, right = 0;
        window.KeyDown += (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Left) { left++; target.Background = Brushes.Red; }
            if (e.Key == Avalonia.Input.Key.Right) { right++; target.Background = Brushes.Lime; }
        };
        try
        {
            await Task.Delay(500);
            var p = offscreen ? default : target.PointToScreen(new Point(90, 30));
            int minimumVisible = 9;
            System.IO.File.WriteAllText("session.key", key);
            System.IO.File.WriteAllText("target.txt", $"{Environment.ProcessId},{p.X},{p.Y}");
            for (int i = 0; i < 1200 && !System.IO.File.Exists("stop.txt"); i++)
            {
                if (i % 8 == 0)
                {
                    int visible = 0;
                    var owner = new System.Text.StringBuilder(100);
                    for (int x = 1; !offscreen && x <= 3; x++)
                    for (int y = 1; y <= 3; y++)
                    {
                        var sample = window.PointToScreen(new Point(x * window.Bounds.Width / 4, y * window.Bounds.Height / 4));
                        var root = GetAncestor(WindowFromPoint(new System.Drawing.Point(sample.X, sample.Y)), 2);
                        if (root == window.TryGetPlatformHandle()?.Handle)
                            visible++;
                        else if (x == 2 && y == 2)
                            GetClassName(root, owner, owner.Capacity);
                    }
                    minimumVisible = Math.Min(visible, minimumVisible);
                    string status = offscreen
                        ? $"offscreen host={host.Id}"
                        : $"visible={visible}/9 minimum={minimumVisible}/9 draws={motion.Draws} elapsedMs={motion.Clock.ElapsedMilliseconds} centerClass={owner}";
                    System.IO.File.WriteAllText("input-status.txt", $"active={window.IsActive} left={left} right={right} {status}");
                }
                await Task.Delay(250);
            }
        }
        finally
        {
            timer.Stop();
            if (!host.HasExited) { host.Kill(); await host.WaitForExitAsync(); }
            System.IO.File.Delete("target.txt");
            System.IO.File.Delete("session.key");
        }
    }

    internal static async Task RunAsync(Computer computer, Window window, string? coordinates = null)
    {
        int[]? remote = coordinates?.Split(',').Select(int.Parse).ToArray();
        if (remote != null && (remote.Length != 3 || remote[0] <= 0))
            throw new Exception("Invalid remote target.");
        if (!GetCursorPos(out var saved)) throw new Exception("Cannot save cursor position.");
        var target = new Border { Background = Brushes.Red };
        var source = new Window
        {
            Title = "Latency target", Width = 180, Height = 120, Content = target,
            ShowActivated = false, Position = new PixelPoint(40, 60)
        };
        var viewer = new Viewer();
        window.Content = viewer;

        window.Position = new PixelPoint((int)(270 * window.RenderScaling), 60);
        bool green = false;
        long received = 0;
        target.PointerMoved += (_, e) =>
        {
            bool right = e.GetPosition(target).X >= 90;
            if (right == green) return;
            received = Stopwatch.GetTimestamp();
            green = right;
            target.Background = right ? Brushes.Lime : Brushes.Red;
        };
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = limit.Token;
        var samples = new List<(bool Shared, double Input, double Source, double Total, uint Accumulated, double ProbeMaxMs, int Drops)>();
        try
        {
            if (remote == null) source.Show();
            await Task.Delay(350, token);
            bool motionOnly = Environment.GetEnvironmentVariable("VIDEO_MOTION") == "1";
            bool recovery = Environment.GetEnvironmentVariable("VIDEO_RECOVERY") == "1";
            await using var control = motionOnly || recovery ? null : await computer.OpenControlAsync(0, _ => { }, token);
            if (control != null)
            {
                await control.TakeAsync("VideoLab", remote?[0] ?? Environment.ProcessId);
                while (!control.State.Mine)
                {
                    if (control.State.Refused is { } why) throw new Exception(why);
                    await Task.Delay(20, token);
                }
            }
            int fps = int.TryParse(Environment.GetEnvironmentVariable("VIDEO_FPS"), out int fOverride) ? Math.Clamp(fOverride, 1, 60) : 15;
            void SendKey(bool right)
            {
                int scan = right ? 0x4D : 0x4B;
                control!.Send(new ScreenInput(ScreenInputKind.KeyDown, Value: scan, Extended: true));
                control!.Send(new ScreenInput(ScreenInputKind.KeyUp, Value: scan, Extended: true));
            }
            var random = new Random(46);
            bool adaptive = Environment.GetEnvironmentVariable("VIDEO_AUTO") == "1";
            string? profile = Environment.GetEnvironmentVariable("VIDEO_LINK");
            if (profile != null && remote == null)
                throw new InvalidOperationException("VIDEO_LINK requires the remote latency target.");

            var elapsed = Stopwatch.StartNew();
            Console.WriteLine($"Video link: {profile ?? "default"}");
            foreach (bool shared in profile == null ? new[] { true, false, false, true } : new[] { true, true })
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
                ScreenFormat? format = null;
                await using var watch = await computer.WatchScreenAsync(new ScreenRequest(0, 1280, fps, 720, adaptive),
                    w => w.FormatChanged += f => { Volatile.Write(ref format, f); Console.WriteLine($"Format {f.Width}x{f.Height} at {elapsed.ElapsedMilliseconds} ms"); }, token);
                string offer = await watch.Offer.WaitAsync(token);
                using var link = profile == null || profile == "direct" ? null : new MediaLink(profile);
                if (link != null) offer = link.Rewrite(offer, true);
                var timing = new System.Collections.Concurrent.ConcurrentQueue<(long Received, long Begin, long Done)>();
                var traces = new System.Collections.Concurrent.ConcurrentQueue<DesktopFrameTrace>();
                var player = new WindowsVideoPlayer(shared)
                {
                    FrameTiming = remote == null ? null : (r, b, d) => timing.Enqueue((r, b, d)),
                    FrameTracing = t => traces.Enqueue(t),
                };
                var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Avalonia.Rendering.Composition.CompositionDrawingSurface? shownSurface = null;
                PixelSize shownSize = default;
                ScreenFormat? shownFormat = null;
                long restoredAt = -1, firstFull = -1;
                int dips = 0;
                var play = Task.Run(() => player.PlayAsync(offer, answer => watch.AnswerAsync(link?.Rewrite(answer, false) ?? answer),
                    async frame =>
                    {
                        if ((frame.Surface != null) != shared) throw new Exception("Unexpected renderer.");
                        var currentFormat = Volatile.Read(ref format);
                        if (frame.Surface != null
                            && ReferenceEquals(frame.Surface, shownSurface)
                            && frame.PixelSize == shownSize
                            && Equals(currentFormat, shownFormat))
                            return;
                        await Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            viewer.Display(frame, currentFormat);
                            if (recovery)
                            {
                                long now = elapsed.ElapsedMilliseconds;
                                if (restoredAt >= 0)
                                {
                                    if (frame.PixelSize.Height == 720 && firstFull < 0) firstFull = now - restoredAt;
                                    if (frame.PixelSize.Height < 720 && shownSize.Height == 720 && firstFull >= 0) dips++;
                                }
                                Console.WriteLine($"Viewer {frame.PixelSize} at {now} ms");
                            }
                            shownSurface = frame.Surface;
                            shownSize = frame.PixelSize;
                            shownFormat = currentFormat;
                            ready.TrySetResult();
                        }, DispatcherPriority.Render);
                    }, stop.Token));
                try
                {
                    await await Task.WhenAny(play, ready.Task).WaitAsync(token);
                    await Task.Delay(350, token);
                    if (recovery)
                    {
                        if (link == null || !adaptive) throw new Exception("Recovery requires a shaped Auto link.");
                        await Task.Delay(8000, token);
                        bool reduced = shownSize.Height is > 0 and < 720;
                        restoredAt = elapsed.ElapsedMilliseconds;
                        Console.WriteLine($"Restoring link at {restoredAt} ms");
                        link.Restore();
                        await Task.Delay(30000, token);
                        if (play.IsCompleted) await play;
                        Console.WriteLine($"Final format {format?.Width}x{format?.Height}");
                        long end = Stopwatch.GetTimestamp();
                        bool playing = traces.Any(t => t.Kind == DesktopFrameKind.Presented &&
                            Stopwatch.GetElapsedTime(t.Done, end).TotalSeconds < 1);
                        bool held = reduced && firstFull is >= 0 and < 2000 && dips == 0 &&
                            shownSize.Height == 720 && format?.Height == 720 && playing;
                        Console.WriteLine($"Recovery reduced={reduced} first720ms={firstFull} dips={dips} playing={playing} heldUnder2s={held}");
                        return;
                    }
                    if (motionOnly)
                    {
                        await Task.Delay(5000, token);
                        traces.Clear();
                        await Task.Delay(15000, token);
                        if (play.IsCompleted) await play;
                        var times = traces.Where(x => x.Kind == DesktopFrameKind.Presented).Select(x => x.Done).ToArray();
                        if (times.Length < 2) throw new Exception("No live video.");
                        var gaps = times.Zip(times.Skip(1), (a,b) => Stopwatch.GetElapsedTime(a,b).TotalMilliseconds).Order().ToArray();
                        Console.WriteLine(FormattableString.Invariant($"Motion frames={times.Length} gap95={gaps[(int)(gaps.Length * .95)]:F1} gapMax={gaps[^1]:F1} stalls={gaps.Count(x => x > 150)}"));
                        return;
                    }
                    var f = format ?? throw new Exception("Missing monitor dimensions.");
                    var original = remote == null ? target.PointToScreen(new Point(90, 30)) : new PixelPoint(remote[1], remote[2]);
                    var patch = viewer.Sample(original, f);
                    var bounds = window.Screens.Primary!.Bounds;
                    using var probe = new Probe(f with { SourceWidth = bounds.Width, SourceHeight = bounds.Height });
                    if (remote != null)
                    {
                        SendKey(true);
                        await Task.Delay(350, token);
                        SendKey(false);
                        green = false;
                        await Task.Delay(750, token);
                    }
                    Console.WriteLine($"shared={shared} {f.Width}x{f.Height} patch origin {original} viewer {window.Position} sample {patch}");
                    long lastPresentedTick = 0;
                    for (int i = -2; i < 15; i++)
                    {
                        await Task.Delay(random.Next(90, 245), token);
                        if (play.IsCompleted) await play;
                        while (traces.TryDequeue(out var prior))
                        {
                            if (prior.Kind == DesktopFrameKind.Presented)
                                lastPresentedTick = prior.Done;
                        }
                        timing.Clear();
                        bool expected = !green;
                        var destination = remote == null ? target.PointToScreen(new Point(expected ? 145 : 35, 90))
                            : default;
                        long start = 0;
                        received = 0;
                        var result = await Task.Run(() => probe.Measure(remote == null ? original : null, patch, expected, () =>
                        {
                            start = Stopwatch.GetTimestamp();
                            if (remote != null) SendKey(expected);
                            else control!.Send(new ScreenInput(ScreenInputKind.Move, destination.X, destination.Y));
                            return start;
                        }));
                        long trialEnd = start + (long)(result.Total * Stopwatch.Frequency / 1000.0);
                        int pres = 0, adv = 0, drops = 0;
                        double qMax = 0, decMax = 0, compMax = 0, showMax = 0, gapMax = 0;
                        long prevPres = lastPresentedTick;
                        while (traces.TryDequeue(out var tr))
                        {
                            if (tr.Done < start)
                            {
                                if (tr.Kind == DesktopFrameKind.Presented)
                                    prevPres = lastPresentedTick = tr.Done;
                                continue;
                            }
                            if (tr.Received > trialEnd)
                            {
                                if (tr.Kind == DesktopFrameKind.Presented)
                                    lastPresentedTick = tr.Done;
                                continue;
                            }
                            if (tr.Kind == DesktopFrameKind.Dropped)
                            {
                                drops++;
                                continue;
                            }
                            if (tr.Kind is DesktopFrameKind.Presented or DesktopFrameKind.Advanced)
                            {
                                double qMs = Stopwatch.GetElapsedTime(tr.Received, tr.Begin).TotalMilliseconds;
                                double dMs = tr.NativeDecodeTicks * 1000.0 / Stopwatch.Frequency;
                                if (qMs > qMax) qMax = qMs;
                                if (dMs > decMax) decMax = dMs;
                            }
                            if (tr.Kind == DesktopFrameKind.Advanced) adv++;
                            else if (tr.Kind == DesktopFrameKind.Presented)
                            {
                                pres++;
                                double cMs = tr.CompositorTicks * 1000.0 / Stopwatch.Frequency;
                                double sMs = tr.ShowTicks * 1000.0 / Stopwatch.Frequency;
                                if (cMs > compMax) compMax = cMs;
                                if (sMs > showMax) showMax = sMs;
                                if (prevPres > 0)
                                {
                                    double gap = Stopwatch.GetElapsedTime(prevPres, tr.Done).TotalMilliseconds;
                                    if (gap > gapMax) gapMax = gap;
                                }
                                prevPres = lastPresentedTick = tr.Done;
                            }
                        }
                        if (remote != null)
                        {
                            green = expected;
                            var frames = timing.Where(x => x.Received >= start &&
                                Stopwatch.GetElapsedTime(start, x.Received).TotalMilliseconds <= result.Total).ToArray();
                            timing.Clear();
                            // Only attribute a stage time if exactly one complete frame arrived.
                            var frame = frames.Length == 1 ? frames[0] : default;
                            double Ms(long a, long b) => frames.Length != 1 ? double.NaN : Stopwatch.GetElapsedTime(a, b).TotalMilliseconds;
                            Console.WriteLine(FormattableString.Invariant($"trial={i} total={result.Total:F1} accumulated={result.Accumulated} frames={frames.Length} arrival={Ms(start,frame.Received):F1} queue={Ms(frame.Received,frame.Begin):F1} decode={Ms(frame.Begin,frame.Done):F1} pres={pres} adv={adv} drop={drops} qMax={qMax:F1} decMax={decMax:F1} compMax={compMax:F1} showMax={showMax:F1} gapMax={gapMax:F1} probeMs={result.ProbeReadMaxMs:F2}"));

                            if (i >= 0) samples.Add((shared, double.NaN, double.NaN, result.Total, result.Accumulated, result.ProbeReadMaxMs, drops));
                            continue;
                        }
                        if (received <= start || green != expected) throw new Exception("Unexpected local pointer movement.");
                        double input = Stopwatch.GetElapsedTime(start, received).TotalMilliseconds;
                        Console.WriteLine(FormattableString.Invariant($"trial={i} input={input:F1} source={result.Source:F1} total={result.Total:F1} accumulated={result.Accumulated} pres={pres} adv={adv} drop={drops} qMax={qMax:F1} decMax={decMax:F1} compMax={compMax:F1} showMax={showMax:F1} probeMs={result.ProbeReadMaxMs:F2}"));
                        if (i >= 0) samples.Add((shared, input, result.Source, result.Total, result.Accumulated, result.ProbeReadMaxMs, drops));
                    }
                }
                finally
                {
                    stop.Cancel();
                    try { await play; } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                    viewer.Display(null, null);
                }
            }
            if (control != null) await control.ReleaseAsync();
        }
        finally
        {
            if (remote == null)
            {
                source.Close();
                SetCursorPos(saved.X, saved.Y);
            }
        }
        foreach (var group in samples.GroupBy(x => x.Shared))
        {
            double[] times = group.Select(x => x.Total).Order().ToArray();
            double Median(IEnumerable<double> values) => values.Order().Skip((times.Length - 1) / 2).Take(2).Average();
            string local = remote == null
                ? $" input median={Median(group.Select(x => x.Input)):F1} source median={Median(group.Select(x => x.Source)):F1}"
                : "";
            Console.WriteLine($"shared={group.Key} n={times.Length}{local} total median={Median(times):F1} " +
                $"p95={times[(int)Math.Ceiling(times.Length * 0.95) - 1]:F1} worst={times[^1]:F1} ms " +
                $"accumulated>1={group.Count(x => x.Accumulated > 1)} drops={group.Sum(x => x.Drops)} probeMax={group.Max(x => x.ProbeMaxMs):F2} ms");
        }
    }
}
