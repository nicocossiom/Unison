using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Forms;
using Unison.Machine;
using Unison.Protocol;

namespace Unison.Host;

/// <summary>What the host is doing, as its icon in the notification area shows it.</summary>
internal enum HostLook
{
    /// <summary>Nobody connected.</summary>
    Idle,

    /// <summary>Drivers, viewers or relays connected.</summary>
    InUse,

    /// <summary>Someone controls the desktop's mouse and keyboard.</summary>
    Controlled,

    /// <summary>Paused: no new drivers or launches.</summary>
    Paused,
}

/// <summary>
/// The host in the notification area: an icon that shows what it is doing; a click opens its flyout (state, address,
/// who is connected, pausing, restarting, starting at sign-in, its settings, its log and files), a right click Windows'
/// own menu with the same.
/// </summary>
internal sealed class HostTray : IDisposable
{
    private readonly HostServer _server;
    private readonly HostSettings _settings;
    private readonly string _address;
    private readonly IReadOnlyList<string> _others;
    private readonly string _version;
    private readonly NotifyIcon _tray = new();
    private readonly TrayMenu _menu = new();
    private readonly Control _ui = new();
    private readonly Timer _refresh = new() { Interval = 1000 };
    private TrayFlyout? _flyout;
    private int _flyoutLeftAt;
    private HostLook? _shown;
    private string _shownText = "";
    private Icon? _icon;

    public HostTray(HostServer server, HostSettings settings, IReadOnlyList<string> addresses)
    {
        _server = server;
        _settings = settings;
        _address = $"{Environment.MachineName}:{settings.Port}";
        _others = [.. addresses.Select(each => $"{each}:{settings.Port}")];
        _version = typeof(HostTray).Assembly.GetName().Version?.ToString(3) ?? "";
        _ui.CreateControl();
        _server.ApproveConnection = ApproveConnectionAsync;

        _tray.MouseUp += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
                ToggleFlyout();
            else if (e.Button == MouseButtons.Right)
                ShowMenu();
        };
        _refresh.Tick += (_, _) => ShowLook();
        ShowLook();
        _tray.Visible = true;
        _refresh.Start();
    }

    public void Dispose()
    {
        _server.ApproveConnection = null;
        _refresh.Dispose();
        _flyout?.Dispose();
        _tray.Visible = false;
        _tray.Dispose();
        _menu.Dispose();
        _ui.Dispose();
        _icon?.Dispose();
    }

    /// <summary>The look for now, and the words for it.</summary>
    private (HostLook Look, string Text) Now()
    {
        if (HostState.Paused)
            return (HostLook.Paused, HostText.PausedLabel);
        if (HostControl.Holder is { } holder)
            return (HostLook.Controlled, (HostText.Spanish ? $"controlado por {holder}" : $"controlled by {holder}"));
        return _server.HasConnections ? (HostLook.InUse, HostText.InUseLabel) : (HostLook.Idle, HostText.Idle);
    }

    private void ShowLook()
    {
        (HostLook look, string text) = Now();
        if (look != _shown)
        {
            Icon next = TrayIcons.Draw(look, SystemInformation.SmallIconSize.Width);
            _tray.Icon = next;
            _icon?.Dispose();
            _icon = next;
            _shown = look;
        }
        if (text != _shownText)
        {
            string tip = $"Unison Host: {text}";
            // Windows keeps 63 characters of a notification icon's tip.
            _tray.Text = tip.Length > 63 ? tip.Substring(0, 62) + "…" : tip;
            _shownText = text;
        }
    }

    /// <summary>The host as the flyout and the menu show it now.</summary>
    private TrayView View()
    {
        (HostLook look, _) = Now();
        string state = look switch
        {
            HostLook.Paused => HostText.PausedNoNewDriversOrLaunches,
            HostLook.Controlled => (HostText.Spanish ? $"Controlado por {HostControl.Holder}" : $"Controlled by {HostControl.Holder}"),
            HostLook.InUse => HostText.InUse,
            _ => HostText.ReadyForDrivers,
        };
        List<string> lines = [];
        IReadOnlyList<HostConnection> open = _server.Connections;
        foreach (HostConnection connection in open.Where(each => each.Kind is "Driver" or "Viewer"))
            lines.Add(
                HostText.Spanish
                    ? $"{HostText.ConnectionType(connection.Kind)}: {Shown(connection.From)}  ·  desde {connection.Since:HH:mm}"
                    : $"{(connection.Kind == "Driver" ? "Driver" : "Viewing")}: {Shown(connection.From)}  ·  since {connection.Since:HH:mm}"
            );
        int relays = open.Count(each => each.Kind == "Relay");
        if (relays > 0)
            lines.Add(relays == 1 ? HostText.Label1ConnectionToAnApp : (HostText.Spanish ? $"{relays} conexiones a aplicaciones" : $"{relays} connections to apps"));
        int apps = EndpointRegistry.Running().Count;
        if (apps > 0)
            lines.Add(apps == 1 ? HostText.Label1AppWithAnEndpoint : (HostText.Spanish ? $"{apps} aplicaciones con endpoint" : $"{apps} apps with an endpoint"));
        bool? signIn;
        try
        {
            signIn = Installed.StartsAtSignIn;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            signIn = null;
        }
        return new TrayView(
            look,
            state,
            _version,
            _address,
            _others,
            lines,
            string.IsNullOrEmpty(_settings.Key) ? HostText.NoKeyDriversOfThisComputerOnly : null,
            Elevation.IsElevated,
            // A host a server started for a run has its settings from the server, and goes when the run ends.
            CanChange: !_settings.FileGiven,
            signIn,
            _settings.RequireApproval,
            open.Count > 0
        );
    }

    /// <summary>Does what the flyout or the menu asks.</summary>
    private void Run(TrayCommand command)
    {
        switch (command)
        {
            case TrayCommand.Pause:
                HostState.Paused = !HostState.Paused;
                ShowLook();
                break;
            case TrayCommand.Restart:
                Restart(elevated: false);
                break;
            case TrayCommand.RestartAsAdministrator:
                Restart(elevated: true);
                break;
            case TrayCommand.StartAtSignIn:
                ToggleSignIn();
                break;
            case TrayCommand.ToggleApproval:
                ToggleApproval();
                break;
            case TrayCommand.DisconnectAll:
                _server.DisconnectAll();
                ShowLook();
                break;
            case TrayCommand.CopyConnectionInfo:
                Copy(ConnectionInfoJson(indented: false));
                break;
            case TrayCommand.ExportConnectionFile:
                ExportConnectionFile();
                break;
            case TrayCommand.Settings:
                ShowSettings();
                break;
            case TrayCommand.OpenLog:
                Open(Path.Combine(HostSettings.Folder, "host.log"));
                break;
            case TrayCommand.OpenFiles:
                Open(_settings.Files);
                break;
            case TrayCommand.Quit:
                Application.Exit();
                break;
        }
    }

    /// <summary>
    /// Opens the flyout, or closes it when open. A click on the icon while the flyout is open first takes the focus
    /// from it, which closes it; that click then only closes it.
    /// </summary>
    private void ToggleFlyout()
    {
        if (_flyout is not null)
        {
            _flyout.Close();
            return;
        }
        if (unchecked(Environment.TickCount - _flyoutLeftAt) < 300)
            return;
        Rectangle icon = IconRectangle();
        Point centre = new(icon.X + (icon.Width / 2), icon.Y + (icon.Height / 2));
        TrayFlyout flyout = new(View, Run, icon, TrayTheme.Mode(), TrayTheme.DpiAt(centre));
        flyout.FormClosed += (_, _) =>
        {
            if (flyout.ClosedByLeaving)
                _flyoutLeftAt = Environment.TickCount;
            if (_flyout == flyout)
                _flyout = null;
            flyout.Dispose();
        };
        _flyout = flyout;
        flyout.Open();
    }

    private void ShowMenu()
    {
        _flyout?.Close();
        TrayView view = View();
        List<TrayMenuItem> items =
        [
            new($"Unison Host {view.Version}"),
            new(view.State),
            .. view.Connected.Select(line => new TrayMenuItem(line)),
        ];
        if (view.Note is not null)
            items.Add(new TrayMenuItem(view.Note));
        if (view.HasConnections)
            items.Add(new TrayMenuItem(HostText.DisconnectAll, () => Run(TrayCommand.DisconnectAll)));
        items.Add(TrayMenuItem.Separator);
        items.Add(new TrayMenuItem(view.Paused ? HostText.Resume : HostText.Pause, () => Run(TrayCommand.Pause)));
        items.Add(new TrayMenuItem(HostText.Restart, () => Run(TrayCommand.Restart)));
        items.Add(
            view.Elevated
                ? new TrayMenuItem(HostText.RunningAsAdministrator, Checked: true)
                : new TrayMenuItem(HostText.RestartAsAdministrator, () => Run(TrayCommand.RestartAsAdministrator))
        );
        items.Add(TrayMenuItem.Separator);
        if (view.CanChange)
        {
            items.Add(
                view.StartsAtSignIn is { } signIn
                    ? new TrayMenuItem(HostText.StartAtSignIn, () => Run(TrayCommand.StartAtSignIn), Checked: signIn)
                    : new TrayMenuItem(HostText.StartAtSignIn)
            );
            items.Add(
                new TrayMenuItem(HostText.RequireApprovalToConnect, () => Run(TrayCommand.ToggleApproval), Checked: view.RequireApproval)
            );
            items.Add(new TrayMenuItem(HostText.SettingsPrompt, () => Run(TrayCommand.Settings)));
            items.Add(TrayMenuItem.Separator);
        }
        items.Add(new TrayMenuItem(HostText.OpenTheLog, () => Run(TrayCommand.OpenLog)));
        items.Add(new TrayMenuItem(HostText.OpenTheFilesFolder, () => Run(TrayCommand.OpenFiles)));
        items.Add(new TrayMenuItem(HostText.CopyConnectionInfo, () => Run(TrayCommand.CopyConnectionInfo)));
        items.Add(new TrayMenuItem(HostText.ExportConnectionFilePrompt, () => Run(TrayCommand.ExportConnectionFile)));
        items.Add(
            new TrayMenuItem(
                HostText.CopyAnAddress,
                Items: [.. new[] { view.Address }.Concat(view.Others).Select(address => new TrayMenuItem(address, () => Copy(address)))]
            )
        );
        items.Add(TrayMenuItem.Separator);
        items.Add(new TrayMenuItem(HostText.Quit, () => Run(TrayCommand.Quit)));
        _menu.Show(items, Cursor.Position, IconRectangle());
    }

    /// <summary>The icon's rectangle on the screen; the pointer's position where Windows does not say.</summary>
    private Rectangle IconRectangle()
    {
        try
        {
            const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
            if (
                typeof(NotifyIcon).GetField("window", Private)?.GetValue(_tray) is NativeWindow window
                && typeof(NotifyIcon).GetField("id", Private)?.GetValue(_tray) is int id
            )
            {
                NotifyIconIdentifier identifier = new()
                {
                    Size = Marshal.SizeOf<NotifyIconIdentifier>(),
                    Window = window.Handle,
                    Id = id,
                };
                if (Shell_NotifyIconGetRect(ref identifier, out IconRect found) == 0 && found.Right > found.Left)
                    return Rectangle.FromLTRB(found.Left, found.Top, found.Right, found.Bottom);
            }
        }
        catch (Exception exception) when (exception is EntryPointNotFoundException or DllNotFoundException or FieldAccessException)
        {
            // Older Windows: the pointer below.
        }
        Point at = Cursor.Position;
        return new Rectangle(at.X, at.Y, 1, 1);
    }

    private static void Copy(string text)
    {
        try
        {
            Clipboard.SetText(text);
        }
        catch (ExternalException)
        {
            // The clipboard is held by another program.
        }
    }

    /// <summary>An address and port as a person reads it: the loopback address as this computer.</summary>
    private static string Shown(string from)
    {
        int colon = from.LastIndexOf(':');
        string address = colon > 0 ? from.Substring(0, colon) : from;
        return address is "127.0.0.1" or "[::1]" ? HostText.ThisComputer : address;
    }

    private static void ToggleSignIn()
    {
        try
        {
            Installed.StartsAtSignIn = !Installed.StartsAtSignIn;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            MessageBox.Show(exception.Message, "Unison Host", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void ToggleApproval()
    {
        try
        {
            _settings.RequireApproval = !_settings.RequireApproval;
            HostSettings saved = HostSettings.Saved(_settings.File);
            saved.RequireApproval = _settings.RequireApproval;
            saved.Save();
            HostLog.Write(_settings.RequireApproval ? HostText.RequireApprovalToConnectOn : HostText.RequireApprovalToConnectOff);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            MessageBox.Show(exception.Message, "Unison Host", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private string ConnectionInfoJson(bool indented) => HostConnectionInfo.Export(_settings, _server, indented);

    private void ExportConnectionFile()
    {
        using SaveFileDialog dialog = new()
        {
            Title = HostText.ExportConnectionFile,
            FileName = $"{Environment.MachineName}.unisonhost.json",
            Filter = HostText.Spanish ? "Conexión de Unison Host (*.unisonhost.json)|*.unisonhost.json|Todos los archivos (*.*)|*.*" : "Unison Host connection (*.unisonhost.json)|*.unisonhost.json|All files (*.*)|*.*",
            DefaultExt = "unisonhost.json",
            OverwritePrompt = true,
        };
        if (dialog.ShowDialog() != DialogResult.OK)
            return;
        try
        {
            File.WriteAllText(dialog.FileName, ConnectionInfoJson(indented: true));
            HostLog.Write((HostText.Spanish ? $"Archivo de conexión exportado a {dialog.FileName}" : $"Exported connection file to {dialog.FileName}"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(exception.Message, "Unison Host", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private Task<bool> ApproveConnectionAsync(string remoteIp, string kind)
    {
        TaskCompletionSource<bool> decision = new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_ui.IsDisposed || !_ui.IsHandleCreated)
        {
            decision.TrySetResult(false);
            return decision.Task;
        }
        try
        {
            _ui.BeginInvoke(
                (Action)(
                    () =>
                    {
                        ApprovalDialog dialog = new(remoteIp, kind);
                        dialog.FormClosed += (_, _) =>
                        {
                            decision.TrySetResult(dialog.Allowed);
                            dialog.Dispose();
                        };
                        dialog.Show();
                        dialog.Activate();
                    }
                )
            );
        }
        catch (InvalidOperationException)
        {
            decision.TrySetResult(false);
        }
        return decision.Task;
    }

    private sealed class ApprovalDialog : Form
    {
        private readonly Timer _countdown = new() { Interval = 1000 };
        private readonly Button _deny;
        private int _secondsLeft = 60;

        public bool Allowed { get; private set; }

        public ApprovalDialog(string remoteIp, string kind)
        {
            Text = "Unison Host";
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            Font = SystemFonts.MessageBoxFont;
            AutoScaleMode = AutoScaleMode.Font;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            BackColor = Color.White;
            ShowInTaskbar = true;
            TopMost = true;

            Label message = new()
            {
                Text = (HostText.Spanish ? $"¿Permites que {remoteIp} se conecte a este equipo ({kind})?" : $"{remoteIp} wants to connect to this computer ({kind}). Allow?"),
                AutoSize = true,
                MaximumSize = new Size(380, 0),
                Padding = new Padding(16, 16, 16, 12),
                Margin = Padding.Empty,
            };
            Button allow = new() { Text = HostText.Allow, AutoSize = true };
            _deny = new Button { Text = (HostText.Spanish ? $"Denegar ({_secondsLeft} s)" : $"Deny ({_secondsLeft}s)"), AutoSize = true };
            allow.Click += (_, _) =>
            {
                Allowed = true;
                Close();
            };
            _deny.Click += (_, _) =>
            {
                Allowed = false;
                Close();
            };

            FlowLayoutPanel buttons = new()
            {
                FlowDirection = FlowDirection.RightToLeft,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Anchor = AnchorStyles.Left | AnchorStyles.Right,
                Margin = Padding.Empty,
                Padding = new Padding(16, 8, 16, 16),
                BackColor = Color.FromArgb(0xF3, 0xF3, 0xF3),
            };
            buttons.Controls.Add(_deny);
            buttons.Controls.Add(allow);

            TableLayoutPanel layout = new()
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1,
                RowCount = 2,
                Margin = Padding.Empty,
            };
            layout.Controls.Add(message, 0, 0);
            layout.Controls.Add(buttons, 0, 1);
            Controls.Add(layout);
            AcceptButton = allow;
            CancelButton = _deny;

            _countdown.Tick += (_, _) =>
            {
                _secondsLeft--;
                if (_secondsLeft <= 0)
                {
                    _countdown.Stop();
                    Allowed = false;
                    Close();
                }
                else
                {
                    _deny.Text = (HostText.Spanish ? $"Denegar ({_secondsLeft} s)" : $"Deny ({_secondsLeft}s)");
                }
            };
            Shown += (_, _) =>
            {
                Activate();
                _countdown.Start();
            };
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _countdown.Dispose();
            base.Dispose(disposing);
        }
    }

    private void ShowSettings()
    {
        using SettingsForm form = new(_settings.File, HostText.SaveAndRestart);
        if (form.ShowDialog() == DialogResult.OK)
            Restart(elevated: false);
    }

    /// <summary>Starts the host again and ends this one; the new one takes the port once this one lets it go.</summary>
    private static void Restart(bool elevated)
    {
        if (Installed.StartAgain(elevated))
            Application.Exit();
    }

    private static void Open(string path) => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    private struct NotifyIconIdentifier
    {
        public int Size;
        public IntPtr Window;
        public int Id;
        public Guid Item;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("shell32.dll")]
    private static extern int Shell_NotifyIconGetRect(ref NotifyIconIdentifier identifier, out IconRect location);
}

/// <summary>
/// The host's icons, drawn: Unison's essential form (a square with two opposite corners rounded) in red, with a state dot
/// at its bottom right, green when ready and amber in use; a pointer's dot inside when someone controls the desktop.
/// Paused, the form is grey with two bars and no dot.
/// </summary>
internal static class TrayIcons
{
    internal static readonly Color Red = Color.FromArgb(0xDF, 0x00, 0x24);
    internal static readonly Color Grey = Color.FromArgb(0x7F, 0x7F, 0x7F);
    internal static readonly Color Ready = Color.FromArgb(0x22, 0xC5, 0x5E);
    internal static readonly Color Busy = Color.FromArgb(0xF5, 0xA5, 0x24);

    public static Icon Draw(HostLook look, int size)
    {
        using Bitmap bitmap = new(size, size);
        using (Graphics graphics = Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.Clear(Color.Transparent);
            float inset = Math.Max(1f, size / 16f);
            RectangleF box = new(inset, inset, size - (2 * inset), size - (2 * inset));
            using GraphicsPath form = EssentialForm(box, box.Width * 0.42f);
            using (SolidBrush fill = new(look == HostLook.Paused ? Grey : Red))
                graphics.FillPath(fill, form);
            using SolidBrush white = new(Color.White);
            float unit = box.Width / 8f;
            if (look == HostLook.Paused)
            {
                graphics.FillRectangle(white, box.X + (2.4f * unit), box.Y + (2.2f * unit), 1.2f * unit, 3.6f * unit);
                graphics.FillRectangle(white, box.X + (4.4f * unit), box.Y + (2.2f * unit), 1.2f * unit, 3.6f * unit);
                return ToIcon(bitmap);
            }
            if (look == HostLook.Controlled)
                graphics.FillEllipse(white, box.X + (1.6f * unit), box.Y + (1.6f * unit), 2.6f * unit, 2.6f * unit);

            // The state dot, cut out of the form by a clear ring so it reads on any taskbar.
            float dot = size * 0.5f;
            RectangleF ring = new(size - dot, size - dot, dot, dot);
            float gap = Math.Max(1f, size / 16f);
            graphics.CompositingMode = CompositingMode.SourceCopy;
            using (SolidBrush clear = new(Color.Transparent))
                graphics.FillEllipse(clear, ring);
            graphics.CompositingMode = CompositingMode.SourceOver;
            using SolidBrush state = new(look == HostLook.Idle ? Ready : Busy);
            graphics.FillEllipse(state, ring.X + gap, ring.Y + gap, ring.Width - (2 * gap), ring.Height - (2 * gap));
        }
        return ToIcon(bitmap);
    }

    private static Icon ToIcon(Bitmap bitmap)
    {
        IntPtr handle = bitmap.GetHicon();
        try
        {
            using Icon drawn = Icon.FromHandle(handle);
            return (Icon)drawn.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    /// <summary>A rectangle with its top-left and bottom-right corners rounded, the others square.</summary>
    private static GraphicsPath EssentialForm(RectangleF box, float radius)
    {
        float diameter = radius * 2;
        GraphicsPath path = new();
        path.AddArc(box.X, box.Y, diameter, diameter, 180, 90);
        path.AddLine(box.X + radius, box.Y, box.Right, box.Y);
        path.AddLine(box.Right, box.Y, box.Right, box.Bottom - radius);
        path.AddArc(box.Right - diameter, box.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddLine(box.Right - radius, box.Bottom, box.X, box.Bottom);
        path.CloseFigure();
        return path;
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);
}
