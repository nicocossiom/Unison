using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;

namespace Unison.Host;

internal sealed class HostApp(HostSettings settings, HostServer server) : Application
{
    private const string Title = "Unison Host";
    private Window? _status;

    public override void Initialize() => Styles.Add(new FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        var lifetime = (IClassicDesktopStyleApplicationLifetime)ApplicationLifetime!;
        var pause = new NativeMenuItem(HostText.Pause);
        pause.Click += (_, _) =>
        {
            HostState.Paused = !HostState.Paused;
            pause.Header = HostState.Paused ? HostText.Resume : HostText.Pause;
        };
        var show = new NativeMenuItem(HostText.StatusAndSettings);
        show.Click += (_, _) => ShowStatus(lifetime);
        var disconnect = new NativeMenuItem(HostText.DisconnectAll);
        disconnect.Click += (_, _) => server.DisconnectAll();
        var quit = new NativeMenuItem(HostText.Exit);
        quit.Click += (_, _) => lifetime.Shutdown();
        using var icon = typeof(HostApp).Assembly.GetManifestResourceStream("host.ico")!;
        var tray = new TrayIcon
        {
            Icon = new WindowIcon(icon),
            ToolTipText = (HostText.Spanish ? $"{Title} en el puerto {settings.Port}" : $"{Title} on port {settings.Port}"),
            Menu = new NativeMenu { Items = { show, pause, disconnect, new NativeMenuItemSeparator(), quit } },
            IsVisible = true,
        };
        tray.Clicked += (_, _) => ShowStatus(lifetime);
        TrayIcon.SetIcons(this, new TrayIcons { tray });
        lifetime.Exit += (_, _) => tray.Dispose();
        server.ApproveConnection = ApproveAsync;
        // Linux desktops can lack a notification area, particularly under WSLg.
        if (OperatingSystem.IsLinux())
        {
            lifetime.ShutdownMode = ShutdownMode.OnMainWindowClose;
            ShowStatus(lifetime);
            lifetime.MainWindow = _status;
        }
#if WINDOWS
        if (!settings.FileGiven && Installed.ByInstaller && !System.IO.File.Exists(settings.File))
            ShowStatus(lifetime, firstRun: true);
#endif
        var refresh = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        refresh.Tick += (_, _) =>
        {
            string activity =
                HostState.Paused ? HostText.Paused
                : server.HasConnections ? HostText.InUse
                : HostText.Ready;
#if WINDOWS
            if (HostControl.Holder is { } holder)
                activity = (HostText.Spanish ? $"Controlado por {holder}" : $"Controlled by {holder}");
#endif
            string tip = (HostText.Spanish ? $"{Title} en el puerto {settings.Port} - {activity}" : $"{Title} on port {settings.Port} - {activity}");
            if (tip.Length > 63)
                tip = tip.Substring(0, 60) + "...";
            if (tray.ToolTipText != tip)
                tray.ToolTipText = tip;
            pause.Header = HostState.Paused ? HostText.Resume : HostText.Pause;
        };
        lifetime.Exit += (_, _) => refresh.Stop();
        refresh.Start();
        base.OnFrameworkInitializationCompleted();
    }

    private void ShowStatus(IClassicDesktopStyleApplicationLifetime lifetime, bool firstRun = false)
    {
        if (_status is null)
        {
            try
            {
                _status = new StatusWindow(settings, server, () => lifetime.Shutdown(), firstRun);
            }
            catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                HostLog.Write(e.Message);
                new Window
                {
                    Title = Title,
                    Width = 480,
                    Height = 180,
                    Content = new TextBlock
                    {
                        Text = e.Message,
                        Margin = new Thickness(18),
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                    },
                }.Show();
                return;
            }
            _status.Closed += (_, _) => _status = null;
        }
        _status.Show();
        _status.WindowState = WindowState.Normal;
        _status.Activate();
    }

    private static Task<bool> ApproveAsync(string address, string kind)
    {
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(() =>
        {
            var allow = new Button { Content = HostText.Allow };
            var deny = new Button { Content = HostText.Deny, IsDefault = true };
            var prompt = new Window
            {
                Title = Title,
                SizeToContent = SizeToContent.WidthAndHeight,
                Content = new StackPanel
                {
                    Margin = new Thickness(20),
                    Spacing = 12,
                    Children =
                    {
                        new TextBlock { Text = (HostText.Spanish ? $"¿Permites que {address} se conecte durante esta sesión del Host ({kind})?" : $"Allow {address} ({kind}) for this Host session?") },
                        new StackPanel
                        {
                            Orientation = Avalonia.Layout.Orientation.Horizontal,
                            Spacing = 8,
                            Children = { deny, allow },
                        },
                    },
                },
            };
            int seconds = 60;
            var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            timeout.Tick += (_, _) =>
            {
                if (--seconds == 0)
                    prompt.Close();
                else
                    deny.Content = (HostText.Spanish ? $"Denegar ({seconds} s)" : $"Deny ({seconds}s)");
            };
            prompt.Closed += (_, _) =>
            {
                timeout.Stop();
                decision.TrySetResult(false);
            };
            allow.Click += (_, _) =>
            {
                decision.TrySetResult(true);
                prompt.Close();
            };
            deny.Click += (_, _) => prompt.Close();
            timeout.Start();
            prompt.Show();
        });
        return decision.Task;
    }
}
