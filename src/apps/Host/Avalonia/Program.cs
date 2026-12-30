using System;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using Avalonia;
using Avalonia.Controls;

namespace Unison.Host;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
#if WINDOWS
            if (Installed.AnswerInstaller(args))
                return 0;
#endif
            HostSettings settings = HostSettings.Load(args);
#if WINDOWS
            using Mutex only = new(false, $@"Local\Unison.Host.{settings.Port}");
            if (!Installed.Take(only, TimeSpan.FromSeconds(20)))
                throw new IOException((HostText.Spanish ? $"El Host ya se está ejecutando en el puerto {settings.Port}." : $"The Host is already running on port {settings.Port}."));
            if (settings.Console)
                System.Windows.Forms.Application.SetHighDpiMode(System.Windows.Forms.HighDpiMode.PerMonitorV2);
            WindowsCodec.Adapter = settings.VideoGpu;
            IDesktop desktop = new WindowsDesktop();
#else
            IDesktop? desktop = null;
#endif
            using HostServer server = Listen(settings, desktop);
            if (settings.Console)
                HostLog.Written += Console.WriteLine;
            HostLog.Write((HostText.Spanish ? $"Unison Host en {Environment.MachineName}, puerto {settings.Port}" : $"Automation Host on {Environment.MachineName}, port {settings.Port}"));
            if (!settings.Console)
                return AppBuilder
                    .Configure(() => new HostApp(settings, server))
#if WINDOWS
                    // Only the tray and dialogs use this renderer. Capture has its own Direct3D device.
                    .UseWin32()
                    .With(new Win32PlatformOptions { RenderingMode = [Win32RenderingMode.Software] })
                    .UseSkia()
                    .UseHarfBuzz()
#elif LINUX_HOST
                    .UseX11()
                    .UseSkia()
                    .UseHarfBuzz()
#else
                    .UsePlatformDetect()
#endif
                    .StartWithClassicDesktopLifetime(args, ShutdownMode.OnExplicitShutdown);

            using ManualResetEventSlim stop = new();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                stop.Set();
            };
            stop.Wait();
            return 0;
        }
        catch (Exception error) when (error is ArgumentException or IOException or SocketException or System.Text.Json.JsonException)
        {
            HostLog.Write(error.Message);
#if WINDOWS
            if (Array.IndexOf(args, "--console") < 0)
                System.Windows.Forms.MessageBox.Show(error.Message, "Unison Host");
            else
#endif
            Console.Error.WriteLine(error.Message);
            return 2;
        }
    }

    private static HostServer Listen(HostSettings settings, IDesktop? desktop)
    {
        // A replacement process may start before its predecessor releases the port.
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return new HostServer(settings, desktop);
            }
            catch (SocketException e)
                when (e.SocketErrorCode == SocketError.AddressAlreadyInUse
                    && !settings.Console
                    && elapsed.Elapsed < TimeSpan.FromSeconds(20)
                )
            {
                Thread.Sleep(500);
            }
        }
    }
}
