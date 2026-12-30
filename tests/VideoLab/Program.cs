using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Unison.Driver;
using Unison.Host;
using Unison.Machine;
using Unison.Protocol;

internal sealed class Lab : Application
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--latency-target"]) Environment.SetEnvironmentVariable("VIDEO_BENCH", "latency-target");
        if (args is ["--encoder-lifecycle"])
        {
            using var process = Process.GetCurrentProcess();
            int baseline = 0;
            for (int i = 0; i < 110; i++)
            {
                if (i == 10)
                {
                    process.Refresh();
                    baseline = process.HandleCount;
                }
                int width = i % 2 == 0 ? 640 : 1280, height = width * 9 / 16;
                using var codec = new WindowsCodec(30, 2_000_000, width, height);
                var frame = new byte[width * height * 3 / 2];
                for (int j = 0; j <= i % 3; j++)
                    if (codec.Process(frame, j * 333333L, 2_000_000, j == 0) <= 0)
                        throw new IOException("Missing H.264 frame.");
            }
            process.Refresh();
            Console.WriteLine($"100 cycles after warmup, handles {baseline} to {process.HandleCount}");
            return 0;
        }
        if (args is ["--encoder"] or ["--encoder", _])
        {
            foreach (var adapter in WindowsCodec.Adapters())
                Console.WriteLine($"{adapter.Key} {adapter.Value}");
            WindowsCodec.Adapter = args.Length == 2 ? args[1] : null;
            BenchmarkEncoder();
            return 0;
        }
        return AppBuilder.Configure<Lab>().UseWin32().UseSkia().UseHarfBuzz().StartWithClassicDesktopLifetime(args);
    }

    private static void BenchmarkEncoder()
    {
        const int width = 1280, height = 720, rate = 2_000_000;
        byte[] frame = new byte[width * height * 3 / 2];
        Array.Fill(frame, (byte)128);
        var times = new double[120];
        var clock = Stopwatch.StartNew();
        using var codec = new WindowsCodec(30, rate, width, height);
        double startup = clock.Elapsed.TotalMilliseconds;
        for (int i = 0; i < times.Length + 10; i++)
        {
            frame.AsSpan(0, width * height).Fill((byte)(30 + i));
            clock.Restart();
            int size = codec.Process(frame, i * 333333L, rate, i % 30 == 0);
            double ms = clock.Elapsed.TotalMilliseconds;
            if (size <= 0)
                throw new IOException("Missing H.264 frame.");
            if (i >= 10)
                times[i - 10] = ms;
        }
        Array.Sort(times);
        Console.WriteLine($"Open {startup:F1} ms, encode median {times[60]:F2} ms, p95 {times[113]:F2} ms");
    }

    public override void OnFrameworkInitializationCompleted()
    {
        var lifetime = (IClassicDesktopStyleApplicationLifetime)ApplicationLifetime!;
        var image = new Image();
        var window = new Window
        {
            Title = "Application video loopback",
            Content = image,
            Width = 720,
            Height = 408,
            ShowActivated = false,
            ShowInTaskbar = true,
        };
        lifetime.MainWindow = window;
        window.Opened += async (_, _) =>
        {
            try
            {
                if (Environment.GetEnvironmentVariable("VIDEO_DISTRIBUTION") == "1" ||
                    Environment.GetEnvironmentVariable("VIDEO_DESKTOP") is "1" or "direct")
                    window.Hide();
                var bench = Environment.GetEnvironmentVariable("VIDEO_BENCH");
                if (bench == "latency-target")
                    await DesktopLatency.TargetAsync(window);
                else if (bench == "latency-remote")
                {
                    await using var remote = new AutomationSession(new SessionOptions { ShowFrame = false });
                    static string Required(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
                        ? value : throw new InvalidOperationException($"Missing {name}.");
                    var host = await remote.ConnectAsync(Required("VIDEO_ADDRESS"), Required("VIDEO_KEY"), fingerprint: Required("VIDEO_PIN"));
                    await DesktopLatency.RunAsync(host, window, Required("VIDEO_TARGET"));
                }
                else if (bench is "presentation" or "desktop-presentation")
                    await PresentationBench.Run(window, bench == "desktop-presentation");
                else
                    await Run(image);
                lifetime.Shutdown(0);
            }
            catch (Exception e)
            {
                Console.Error.WriteLine(e);
                lifetime.Shutdown(1);
            }
        };
        base.OnFrameworkInitializationCompleted();
    }

    // Exercise the bytes inside Velopack without replacing the developer's installed Host.
    private static string ExtractHost()
    {
        const string root = "artifacts/host-avalonia/native";
        const string exe = "Unison.Host.Avalonia.exe";
        string package = Directory.GetFiles(Path.Combine(root, "release"), "*-full.nupkg").MaxBy(File.GetLastWriteTimeUtc)!;
        var setup = File.ReadAllBytes(Path.Combine(root, "Unison.Host.Avalonia-native-Setup.exe"));
        var payload = File.ReadAllBytes(package);
        if (setup.AsSpan().IndexOf(payload) < 0)
            throw new InvalidDataException("Setup does not contain this full release package.");
        string folder = Path.GetFullPath(
            Path.Combine("artifacts", "video-package", Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(payload)))
        );
        using var archive = new ZipArchive(new MemoryStream(payload));
        foreach (var file in Directory.GetFiles(Path.Combine(root, "staging")))
        {
            string name = Path.GetFileName(file);
            var entry = archive.GetEntry("lib/app/" + name) ?? throw new InvalidDataException("Missing package file " + name);
            Directory.CreateDirectory(folder);
            string target = Path.Combine(folder, name);
            entry.ExtractToFile(target, true);
            if (!File.ReadAllBytes(target).AsSpan().SequenceEqual(File.ReadAllBytes(file)))
                throw new InvalidDataException("Unexpected package file " + name);
        }
        return Path.Combine(folder, exe);
    }

    private static async Task Run(Image image)
    {
        if (Environment.GetEnvironmentVariable("VIDEO_DISTRIBUTION") == "1"
            && Environment.GetEnvironmentVariable("VIDEO_ADDRESS") is { Length: > 0 } address)
        {
            string remoteKey = Environment.GetEnvironmentVariable("VIDEO_KEY") ?? throw new InvalidOperationException("Set VIDEO_KEY.");
            await StudioVideo.DistributionAsync(address, remoteKey);
            return;
        }
        if (Environment.GetEnvironmentVariable("VIDEO_DESKTOP") == "resources")
        {
            await DesktopBenchmark.ResourcesAsync();
            return;
        }

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        string key = Guid.NewGuid().ToString("N");
        string files = Path.GetFullPath("artifacts/video-lab");
        string sample = Path.GetFullPath(Environment.GetEnvironmentVariable("VIDEO_SAMPLE") is { Length: > 0 } samplePath
            ? samplePath : "samples/AutomationSample/bin/Debug/net10.0-windows/AutomationSample.exe");
        var options = new ProcessStartInfo(Environment.GetEnvironmentVariable("VIDEO_HOST") ?? ExtractHost())
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "--console", "--port", port.ToString(), "--key", key, "--files", files, "--app", "sample=" + sample },
        };
        using var process = Process.Start(options)!;
        Console.WriteLine("Host PID " + process.Id);
        try
        {
            for (int i = 0; i < 200 && !File.Exists(HostProtocol.FingerprintFile(port)); i++)
                await Task.Delay(50);
            if (Environment.GetEnvironmentVariable("VIDEO_DISTRIBUTION") == "1")
            {
                await StudioVideo.DistributionAsync($"127.0.0.1:{port}", key);
                return;
            }
            await using var session = new AutomationSession(new SessionOptions
            {
                AppWindows = Environment.GetEnvironmentVariable("VIDEO_BACKGROUND") == "1" ? AppWindows.Background : AppWindows.Headless,
                ShowFrame = false,
            });
            var computer = await session.ConnectAsync($"127.0.0.1:{port}", key);
            if (Environment.GetEnvironmentVariable("VIDEO_DESKTOP") == "latency")
            {
                await DesktopLatency.RunAsync(computer, (Window)TopLevel.GetTopLevel(image)!);
                return;
            }
            if (Environment.GetEnvironmentVariable("VIDEO_DESKTOP") == "benchmark")
            {
                await DesktopBenchmark.RunAsync(computer, process);
                return;
            }
            if (Environment.GetEnvironmentVariable("VIDEO_DESKTOP") == "direct")
            {
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(35));
                bool decoded = false;
                ScreenFormat? format = null;
                await using var watch = await computer.WatchScreenAsync(
                    new ScreenRequest(0, 1280, 15, 720),
                    w => w.FormatChanged += f => format = f,
                    stop.Token
                );
                try
                {
                    await new Unison.Studio.Desktop.WindowsVideoPlayer().PlayAsync(
                        await watch.Offer.WaitAsync(stop.Token),
                        watch.AnswerAsync,
                        picture =>
                        {
                            using (picture)
                            {
                                if (format == null || format.Width != picture.PixelSize.Width || format.Height != picture.PixelSize.Height)
                                    throw new Exception("Inconsistent desktop geometry.");
                                decoded = true;
                                Console.WriteLine(
                                    $"Direct desktop decoded {picture.PixelSize} from {format.SourceWidth}x{format.SourceHeight}"
                                );
                                stop.Cancel();
                            }
                            return Task.CompletedTask;
                        },
                        stop.Token
                    );
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested && decoded) { }
                if (!decoded)
                    throw new Exception("No direct desktop frame.");
                return;
            }
            var app = await computer.LaunchAsync("sample");
            if (computer.Info?.SupportsAppVideo != true)
                throw new Exception("Host is missing video support.");
            await app.Ui.SetWindowAsync(800, 600);
            var initial = await app.Raw.CaptureSurfaceAsync(Guid.Empty, 0, true);
            Console.WriteLine($"Source {initial.Width}x{initial.Height}, single window: {initial.Window != 0}");
            if (Environment.GetEnvironmentVariable("VIDEO_WGC_PROBE") is { Length: > 0 } probe)
            {
                if (initial.Window == 0)
                    throw new Exception("Expected exactly one sample window.");
                string report = Path.GetFullPath("artifacts/window-probe-" + Guid.NewGuid().ToString("N") + ".txt");
                await using var capture = await computer.StartProgramAsync(
                    Path.GetFullPath(probe), [initial.Window.ToString(), app.ProcessId.ToString(), report]);
                for (int i = 0; i < 15; i++)
                {
                    await Task.Delay(250);
                    await app.Ui.TypeAsync("nameBox", $"Test{i}");
                }
                if (!await capture.WaitForExitAsync(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException("Window probe did not exit.");
                string result = await File.ReadAllTextAsync(report);
                Console.WriteLine(result);
                if (!result.Contains("WGC success"))
                    throw new Exception("No changing WGC frames.");
                return;
            }
            await StudioVideo.CheckAsync(image, app, computer.Host!, process, port, key, computer.Fingerprint!);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill();
                await process.WaitForExitAsync();
            }
            File.Delete(HostProtocol.FingerprintFile(port));
        }
    }
}
