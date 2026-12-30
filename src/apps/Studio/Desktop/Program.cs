using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Unison.Client;
using Unison.Endpoint.Avalonia;
using Unison.Protocol;

namespace Unison.Studio.Desktop;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // First of all: when the installer starts the app for one of its steps, it does that step and exits.
        Velopack.VelopackApp builder = Velopack.VelopackApp.Build();
        if (OperatingSystem.IsWindows())
            builder = builder
                .OnAfterInstallFastCallback(_ => CommandLinePath.Add())
                .OnBeforeUninstallFastCallback(_ => CommandLinePath.Remove());
        builder.Run();
        DesktopPlatform platform = new(args);
        // Started to open a notification while a Studio runs: that Studio opens it.
        if (platform.Passed)
            return 0;
        App.Platform = platform;
        if (OperatingSystem.IsWindows() && System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.X64
            && File.Exists(Path.Combine(AppContext.BaseDirectory, "UnisonDecoder.dll")))
        {
            if (File.Exists(Path.Combine(AppContext.BaseDirectory, "datachannel.dll")))
                ViewModels.RunViewModel.DesktopPlayer = new WindowsVideoPlayer();
            ViewModels.ScreenReplay.CreateDecoder = () => new CompositionDecoder();
            if (DesktopPlatform.Settings.Get(IStudioPlatform.DrawingKey) != "cpu")
                ViewModels.ScreenReplay.PrewarmDecoder = CompositionDecoder.Prewarm;
        }
        else if (OperatingSystem.IsLinux() && File.Exists(Path.Combine(AppContext.BaseDirectory, "libUnisonDecoder.so")))
        {
            ViewModels.ScreenReplay.CreateDecoder = () => new FfmpegDecoder(replay: true);
        }
        else if (OperatingSystem.IsMacOS())
        {
            ViewModels.ScreenReplay.CreateDecoder = () => new AppleDecoder();
        }
        try
        {
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            CompositionDecoder.ReleaseIdle();
            (App.Platform as DesktopPlatform)?.Updater.ApplyOnExit();
        }
    }

    /// <summary>The app, as its designer also builds it.</summary>
    /// <remarks>
    /// Windows uses ANGLE on Direct3D for shared video textures unless CPU drawing is selected
    /// or the platform only supports software rendering.
    /// </remarks>
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder
            .Configure<App>()
            .UsePlatformDetect()
            .With(
                new Win32PlatformOptions
                {
                    RenderingMode =
                        DesktopPlatform.Settings.Get(IStudioPlatform.DrawingKey) == "cpu"
                            ? [Win32RenderingMode.Software]
                            : [Win32RenderingMode.AngleEgl, Win32RenderingMode.Software],
                }
            )
            .WithInterFont()
            .LogToTrace();
}

/// <summary>
/// The desktop: settings in the user's folder, a local server and, when the process asks for one, an endpoint tests drive
/// the Studio through.
/// </summary>
internal sealed class DesktopPlatform(string[] args) : IStudioPlatform
{
    public bool Automated { get; } = AvaloniaAutomationEndpoint.Requested;

    /// <summary>The test endpoint, when asked for.</summary>
    public AvaloniaAutomationEndpoint? Endpoint { get; private set; }

    public void WindowMade(Avalonia.Controls.Window window)
    {
        Endpoint = AvaloniaAutomationEndpoint.Start(new EndpointOptions { AppName = "Unison Studio" });
#if WINDOWS10_0_17763_0_OR_GREATER
        (Notifier as WindowsNotifier)?.Use(window);
#endif
    }

    private readonly (INotifier? Notifier, bool Passed) _notifications = Notifications(args);

    /// <summary>Windows' notifications; none while tests drive the Studio, nor elsewhere yet.</summary>
    public INotifier? Notifier => _notifications.Notifier;

    /// <summary>Whether the Studio was started to open a notification and gave it to the Studio running.</summary>
    public bool Passed => _notifications.Passed;

    private static (INotifier? Notifier, bool Passed) Notifications(string[] args)
    {
#if WINDOWS10_0_17763_0_OR_GREATER
        if (!AvaloniaAutomationEndpoint.Requested && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763))
        {
            WindowsNotifier? notifier = WindowsNotifier.Start(args);
            return (notifier, notifier is null);
        }
#endif
        return (null, false);
    }

    public static string Folder => AutomationHome.Folder;

    /// <summary>The Studio's settings, read before its window is made too.</summary>
    public static FileSettings Settings { get; } = new(Path.Combine(Folder, "studio.json"));

    ISettings IStudioPlatform.Settings => Settings;

    public bool ChoosesDrawing => OperatingSystem.IsWindows();

    /// <summary>Updates the Studio from a release folder; it applies a version downloaded when the Studio ends.</summary>
    public VelopackUpdater Updater { get; } = new();

    IUpdater? IStudioPlatform.Updater => Updater;

    public ILocalServer? LocalServer { get; } = new OwnServer();

    public ISuiteBuilder? SuiteBuilder { get; } = new DesktopSuiteBuilder();
}

/// <summary>
/// This computer's own server: the server program beside the Studio, the one running or one started now. It outlives the
/// Studio while runs go on and ends by itself once idle.
/// </summary>
internal sealed class OwnServer : ILocalServer
{
    public Task<(string Address, string Fingerprint)> StartAsync(CancellationToken cancellation = default) =>
        LocalServer.EnsureAsync(cancellation: cancellation);

    public async Task<IReadOnlyList<ReadinessCheck>> CheckAsync()
    {
        if (!OperatingSystem.IsWindows())
            return [];
        string program = Path.Combine(AppContext.BaseDirectory, "unison.exe");
        Version version = typeof(OwnServer).Assembly.GetName().Version ?? new Version(0, 0);
        return await ComputerReadiness.CheckAsync(
            program,
            version,
            async () =>
            {
                (string address, string fingerprint) = await StartAsync();
                return await ServerClient.ConnectAsync(address, null, null, fingerprint);
            }
        );
    }
}
