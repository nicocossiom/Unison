using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Windows.Forms;

namespace Unison.Host;

/// <summary>
/// The host of one computer: in the notification area (or a console with <c>--console</c>), serving the computer to
/// automation drivers on the network until it is quit. It runs as the signed-in user, so the apps it launches are on
/// that user's desktop. Installed by its installer, it starts at sign-in and asks for its settings the first time.
/// </summary>
internal static class Program
{
    private const string Title = "Unison Host";

    [STAThread]
    private static int Main(string[] args)
    {
        if (Installed.AnswerInstaller(args))
            return 0;
        // Screens, captures and pointer positions in real pixels, whatever each monitor's scaling.
        try
        {
            SetProcessDpiAwarenessContext(new IntPtr(-4));
        }
        catch (EntryPointNotFoundException)
        {
            // Older Windows: its scaling is left as it is.
        }
        Application.EnableVisualStyles();
        // Windows' own text drawing (GDI, ClearType) for labels and buttons, not GDI+'s softer one.
        Application.SetCompatibleTextRenderingDefault(false);
        HostSettings settings;
        try
        {
            settings = HostSettings.Load(args);
            if (!settings.Console && !settings.FileGiven && Installed.ByInstaller && !File.Exists(settings.File))
            {
                // The first start after installing: the lab's key and the port, written down whatever is chosen.
                using (SettingsForm form = new(settings.File, HostText.Start))
                {
                    if (form.ShowDialog() != DialogResult.OK)
                        HostSettings.Saved(settings.File).Save();
                }
                settings = HostSettings.Load(args);
            }
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or System.Text.Json.JsonException)
        {
            Fail(settings: null, exception.Message);
            return 2;
        }
        // One host per port and user: a second start says so instead of fighting for the port; a restart waits for the
        // host it replaces to let the port go.
        using Mutex only = new(false, $@"Local\Unison.Host.{settings.Port}");
        if (!Installed.Take(only, TimeSpan.FromSeconds(20)))
        {
            Fail(settings, (HostText.Spanish ? $"El Host ya se está ejecutando en el puerto {settings.Port}. Busca su icono en el área de notificación." : $"The host is already running on port {settings.Port}: its icon is in the notification area."));
            return 3;
        }
        HostServer? started = Start(settings);
        if (started is null)
        {
            Fail(settings, (HostText.Spanish ? $"Otro programa usa el puerto {settings.Port}." : $"Port {settings.Port} is used by another program."));
            return 3;
        }
        using HostServer server = started;
        string[] addresses = HostConnectionInfo.Addresses();
        string summary =
            (HostText.Spanish ? $"Unison Host en {Environment.MachineName}, puerto {settings.Port}: " : $"Unison Host on {Environment.MachineName} on port {settings.Port}, ")
            + (string.IsNullOrEmpty(settings.Key) ? HostText.ForDriversOfThisComputerOnlyNo : HostText.ForDriversWithTheKey)
            + (HostText.Spanish ? "; direcciones: " : "; addresses: ") + string.Join(", ", addresses);
        HostLog.Write(summary);

        if (settings.Console)
        {
            Console.WriteLine(summary);
            Console.WriteLine(HostText.CtrlCStopsIt);
            using ManualResetEventSlim stop = new();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                stop.Set();
            };
            stop.Wait();
            return 0;
        }

        using (new HostTray(server, settings, addresses))
            Application.Run();
        return 0;
    }

    /// <summary>
    /// Starts serving on the port, waiting a while for it when another program has it: the host it replaces, when
    /// restarted, lets it go a moment later. Null when the port stays taken.
    /// </summary>
    private static HostServer? Start(HostSettings settings)
    {
        if (settings.Console)
        {
            AttachConsole(-1);
            HostLog.Written += Console.WriteLine;
        }
        Stopwatch waited = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return new HostServer(settings, new WindowsDesktop());
            }
            catch (SocketException exception) when (exception.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
                if (waited.Elapsed > TimeSpan.FromSeconds(20))
                {
                    HostLog.Write((HostText.Spanish ? $"Otro programa usa el puerto {settings.Port}." : $"Port {settings.Port} is used by another program."));
                    return null;
                }
                Thread.Sleep(500);
            }
        }
    }

    private static void Fail(HostSettings? settings, string message)
    {
        HostLog.Write(message);
        if (settings?.Console == true)
            Console.Error.WriteLine(message);
        else
            MessageBox.Show(message, Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int process);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr context);
}
