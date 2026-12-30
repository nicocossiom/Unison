using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Rendering.Composition;
using Avalonia.Media.Imaging;
using Unison.Machine;
using Unison.Studio.Desktop;
using Unison.Studio.ViewModels;
using Unison.Studio.Views;

internal static class PresentationBench
{
    private static ScreenMoment[] Load(int profile)
    {
        string path = $"artifacts/bench-before-{profile}.h264";
        using var probe = Process.Start(new ProcessStartInfo("ffprobe",
            $"-v error -f h264 -show_packets -show_entries packet=size -of csv=p=0 {path}")
            { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true })!;
        string sizes = probe.StandardOutput.ReadToEnd();
        probe.WaitForExit();
        using var stream = File.OpenRead(path);
        return sizes.Split('\n', StringSplitOptions.RemoveEmptyEntries).Take(128).Select((s, i) =>
        {
            byte[] data = new byte[int.Parse(s)];
            stream.ReadExactly(data);
            return new ScreenMoment(null, [new ScreenFrame(i, i, data)], 0, 0);
        }).ToArray();
    }

    private static void Compare(byte[] reference, byte[] actual)
    {
        if (reference.Length != actual.Length) throw new Exception("Snapshot dimensions differ.");
        long difference = 0;
        int dark = 0, light = 0;
        for (int i = 0; i < actual.Length; i++)
        {
            if (i % 4 == 3) continue;
            difference += Math.Abs(reference[i] - actual[i]);
            if (actual[i] < 100) dark++;
            if (actual[i] > 200) light++;
        }
        double mean = difference / (actual.Length * 0.75);
        Console.WriteLine($"Mean absolute channel difference {mean:F2}");
        if (dark < 100 || light < 100 || mean > 5)
            throw new Exception("Blank or mismatched presentation.");
    }

    private sealed class MonitorView : DesktopSurface
    {
        private readonly ScreenFormat format = new(0, 1600, 900, 1600, 900, 1);
        internal void Display(VideoPicture? picture, int sequence)
        {
            ShowPicture(picture);
            ShowOverlay(format, new ScreenCursor(200 + sequence * 11 % 1200, 450, true), true, "");
        }

        internal async Task CheckOverlay()
        {
            var visual = ElementComposition.GetElementVisual(this)!;
            async Task<byte[]> Snapshot(ScreenCursor? pointer, bool control)
            {
                ShowOverlay(format, pointer, control, "");
                await Task.Delay(100);
                using var snapshot = await visual.Compositor.CreateCompositionVisualSnapshot(visual, 1);
                using var stream = new MemoryStream();
                snapshot.Save(stream, new PngBitmapEncoderOptions());
                using var decoded = SkiaSharp.SKBitmap.Decode(stream.ToArray());
                return decoded.Bytes;
            }

            var plain = await Snapshot(null, false);
            var border = await Snapshot(null, true);
            var cursor = await Snapshot(new ScreenCursor(800, 450, true), true);
            int changed = 0, outline = 0;
            for (int i = 0; i < plain.Length; i += 4)
            {
                if (plain[i] != border[i]) outline++;
                if (border[i] != cursor[i]) changed++;
            }
            var center = ToMonitor(new(Bounds.Width / 2, Bounds.Height / 2));
            if (outline < 500 || changed < 40 || center is not { X: >= 799 and <= 800, Y: >= 449 and <= 450 }
                || ToMonitor(new(0, 0)) != null)
                throw new Exception($"Overlay failure: border {outline}, cursor {changed}, center {center}");
            Console.WriteLine($"Overlay OK: border {outline}, cursor {changed}, center {center}");
        }
    }

    internal static async Task Run(Window window, bool desktop)
    {
        var view = new VideoView();
        var monitor = desktop ? new MonitorView() : null;
        Control target = desktop ? monitor! : view;
        window.Content = target;
        if (desktop) window.Height = 500;
        int fps = desktop ? 15 : 30;
        var frames = Load(0);
        if (frames.Length != 128) throw new InvalidDataException("Need 128 original video frames.");
        var resize = new[] { Load(1)[0], Load(2)[0], frames[0] };
        await Task.Delay(250);
        var visual = ElementComposition.GetElementVisual(target)!;
        var gpu = await visual.Compositor.TryGetCompositionGpuInterop();
        Console.WriteLine("Interop: " + (gpu == null ? "none" : string.Join(", ", gpu.SupportedImageHandleTypes)));
        var reference = new byte[4][];
        using var process = Process.GetCurrentProcess();
        foreach (bool shared in new[] { false, true, true, false, false, true })
        {
            using IReplayDecoder decoder = shared ? new CompositionDecoder() : new FfmpegDecoder(replay: true);
            int sequence = 0;
            async Task Show(ScreenMoment moment)
            {
                var picture = await Task.Run(async () =>
                {
                    if (desktop && decoder is CompositionDecoder gpuDecoder)
                        return await gpuDecoder.DecodeDesktopAsync(moment.Frames[0].AnnexB) ?? throw new Exception("Missing frame");
                    await decoder.DecodeAsync(moment);
                    return decoder.Render();
                });
                if (monitor != null)
                    monitor.Display(picture, sequence++);
                else
                {
                    var old = view.Picture;
                    view.Picture = picture;
                    old?.Dispose();
                }
                if (shared && picture.Surface == null) throw new Exception("No GPU surface");
            }
            // Exercise the JIT, driver and compositor before each sample.
            foreach (var frame in frames.Take(32)) await Show(frame);
            foreach (var frame in frames.Take(8)) await Show(frame);
            await Task.Delay(150);
            var cpu = process.TotalProcessorTime;
            long allocated = GC.GetTotalAllocatedBytes();
            var clock = Stopwatch.StartNew();
            double[] times = new double[120];
            for (int i = 0; i < times.Length; i++)
            {
                double start = clock.Elapsed.TotalMilliseconds;
                await Show(frames[i+8]);
                times[i] = clock.Elapsed.TotalMilliseconds - start;
                int delay = (int)((i+1) * 1000.0 / fps - clock.Elapsed.TotalMilliseconds);
                if (delay > 0) await Task.Delay(delay);
            }
            var elapsed = clock.Elapsed.TotalMilliseconds;
            var used = process.TotalProcessorTime - cpu;
            long bytes = GC.GetTotalAllocatedBytes() - allocated;
            Array.Sort(times);
            Console.WriteLine($"shared={shared} elapsed={elapsed:F0} ms CPU={used.TotalMilliseconds:F0} ms allocated={bytes} B median={times[60]:F2} ms p95={times[113]:F2} ms");
            if (monitor != null)
            {
                await monitor.CheckOverlay();
                if (decoder is CompositionDecoder current) current.Reset();
            }
            int index = 0;
            foreach (var frame in resize.Prepend(frames[0]))
            {
                await Show(frame);
                await Task.Delay(100);
                using var snapshot = await visual.Compositor.CreateCompositionVisualSnapshot(visual, 1);
                string path = $"artifacts/{(desktop ? "desktop" : "present")}-{shared}-{index}.png";
                snapshot.Save(path, new PngBitmapEncoderOptions());
                using var decoded = SkiaSharp.SKBitmap.Decode(path);
                var pixels = decoded.Bytes;
                if (shared) Compare(reference[index], pixels);
                else reference[index] = pixels;
                index++;
            }
            monitor?.Display(null, 0);
            view.Picture?.Dispose();
            view.Picture = null;
            await Task.Delay(100);
        }
    }
}
