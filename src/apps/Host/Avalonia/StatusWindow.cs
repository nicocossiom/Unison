using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Unison.Machine;
using Unison.Protocol;

namespace Unison.Host;

internal sealed class StatusWindow : Window
{
    private readonly TextBlock _feedback = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly HostSettings _settings;
    private readonly HostServer _server;
    private readonly Action _exit;

    private Button Command(string title, Func<Task> action)
    {
        var button = new Button { Content = title };
        button.Click += async (_, _) =>
        {
            _feedback.Text = "";
            try
            {
                await action();
            }
            catch (Exception error)
            {
                _feedback.Text = error.Message;
            }
        };
        return button;
    }

    private Button ButtonFor(string title, Action action) =>
        Command(
            title,
            () =>
            {
                action();
                return Task.CompletedTask;
            }
        );

    private static StackPanel Row(params Control[] controls)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var control in controls)
            row.Children.Add(control);
        return row;
    }

    public StatusWindow(HostSettings settings, HostServer server, Action exit, bool firstRun)
    {
        _settings = settings;
        _server = server;
        _exit = exit;
        Title = $"Unison Host {typeof(StatusWindow).Assembly.GetName().Version?.ToString(3)}";
        Width = 580;
        Height = 580;
        MinWidth = 520;
        var state = new TextBlock { FontSize = 17 };
        var apps = new TextBlock();
        var connections = new ListBox { Height = 110 };
        var pause = ButtonFor(HostText.Pause, () => HostState.Paused = !HostState.Paused);
        var status = new StackPanel
        {
            Spacing = 12,
            Children =
            {
                state,
                new TextBlock { Text = string.IsNullOrEmpty(settings.Key) ? HostText.LocalDriversOnlyNoSharedKey : HostText.SharedKeyRequired },
                apps,
                connections,
                Row(pause, ButtonFor(HostText.DisconnectAll, server.DisconnectAll)),
                Row(
                    ButtonFor(HostText.OpenLog, () => Open(Path.Combine(HostSettings.Folder, "host.log"))),
                    ButtonFor(HostText.OpenFilesFolder, () => Open(settings.Files))
                ),
            },
        };
#if WINDOWS
        var restart = Row(ButtonFor(HostText.Restart, () => Restart(false)));
        if (!Elevation.IsElevated)
            restart.Children.Add(ButtonFor(HostText.RestartAsAdministrator, () => Restart(true)));
        else
            restart.Children.Add(new TextBlock { Text = HostText.RunningAsAdministrator, VerticalAlignment = VerticalAlignment.Center });
        status.Children.Add(restart);
#endif
        var tabs = new TabControl
        {
            Items =
            {
                new TabItem { Header = HostText.Status, Content = status },
                new TabItem { Header = HostText.Connect, Content = ConnectionPanel() },
            },
        };
        if (!settings.FileGiven)
            tabs.Items.Add(new TabItem { Header = HostText.Settings, Content = SettingsPanel() });
        else
            status.Children.Add(new TextBlock { Text = HostText.SettingsAreManagedByTheCaller });
        tabs.SelectedIndex = firstRun && !settings.FileGiven ? 2 : 0;
        var footer = new StackPanel { Spacing = 8, Children = { _feedback, ButtonFor(HostText.ExitHost, exit) } };
        DockPanel.SetDock(footer, Dock.Bottom);
        Content = new DockPanel
        {
            Margin = new Thickness(18),
            Children =
            {
                footer,
                new ScrollViewer { Content = tabs },
            },
        };
        int? version = null;
        void Refresh()
        {
            string activity =
                HostState.Paused ? HostText.Paused
                : server.HasConnections ? HostText.InUse
                : HostText.Ready;
#if WINDOWS
            if (HostControl.Holder is { } holder)
                activity = (HostText.Spanish ? $"Controlado por {holder}" : $"Controlled by {holder}");
#endif
            state.Text = (HostText.Spanish ? $"{Environment.MachineName}   Puerto {settings.Port}   {activity}" : $"{Environment.MachineName}   Port {settings.Port}   {activity}");
            pause.Content = HostState.Paused ? HostText.Resume : HostText.Pause;
            if (tabs.SelectedIndex == 0)
                apps.Text = (HostText.Spanish ? $"Aplicaciones con endpoint: {EndpointRegistry.Running().Count}" : $"Apps with an endpoint: {EndpointRegistry.Running().Count}");
            int next = server.ConnectionVersion;
            if (version == next)
                return;
            version = next;
            connections.ItemsSource = server.Connections.Select(c => $"{c.Since:T}   {HostText.ConnectionType(c.Kind)}   {c.From}").ToArray();
        }
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += (_, _) => Refresh();
        Closed += (_, _) => timer.Stop();
        Refresh();
        timer.Start();
    }

    private static void Open(string path) => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();

    private Control ConnectionPanel()
    {
        var address = new ComboBox
        {
            ItemsSource = HostConnectionInfo
                .Addresses()
                .Prepend(Environment.MachineName)
                .Select(host => $"{host}:{_settings.Port}")
                .ToArray(),
            SelectedIndex = 0,
            MinWidth = 260,
        };
        async Task Copy(string value)
        {
            if (Clipboard is null)
                throw new InvalidOperationException(HostText.ClipboardUnavailable);
            await Clipboard.SetTextAsync(value);
            _feedback.Text = HostText.Copied;
        }
        return new StackPanel
        {
            Spacing = 12,
            Children =
            {
                Row(address, Command(HostText.CopyAddress, () => Copy((string)address.SelectedItem!))),
                new TextBlock { Text = HostText.CertificateFingerprint },
                new SelectableTextBlock { Text = _server.Fingerprint, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                new TextBlock
                {
                    Text = HostText.ConnectionInfoIncludesTheSharedKeyShare,
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                },
                Row(
                    Command(HostText.CopyConnectionInfo, () => Copy(HostConnectionInfo.Export(_settings, _server, false, address.SelectedItem as string))),
                    Command(HostText.ExportConnectionFile, () => ExportAsync(address.SelectedItem as string))
                ),
            },
        };
    }

    private async Task ExportAsync(string? address)
    {
        var file = await StorageProvider.SaveFilePickerAsync(
            new FilePickerSaveOptions
            {
                Title = HostText.ExportConnectionFile,
                SuggestedFileName = $"{Environment.MachineName}.unisonhost.json",
                DefaultExtension = "unisonhost.json",
                ShowOverwritePrompt = true,
            }
        );
        if (file is null)
            return;
        using (file)
        await using (var stream = await file.OpenWriteAsync())
        {
            stream.SetLength(0);
            await using var writer = new StreamWriter(stream);
            await writer.WriteAsync(HostConnectionInfo.Export(_settings, _server, true, address));
        }
        _feedback.Text = HostText.ConnectionFileExported;
    }

#if WINDOWS
    private void Restart(bool elevated)
    {
        if (Installed.StartAgain(elevated))
            _exit();
        else
            _feedback.Text = HostText.RestartCancelledOrUnavailable;
    }
#endif

    private Control SettingsPanel()
    {
        var saved = HostSettings.Saved(_settings.File);
        var port = new TextBox { Text = saved.Port.ToString(), Width = 120 };
        var key = new TextBox
        {
            PasswordChar = '*',
            Text = saved.Key,
            PlaceholderText = HostText.EmptyAllowsLocalConnectionsOnly,
            Width = 340,
        };
        var show = new CheckBox { Content = HostText.ShowKey };
        show.IsCheckedChanged += (_, _) => key.PasswordChar = show.IsChecked == true ? '\0' : '*';
        var folder = new TextBox { Text = saved.Files, Width = 340 };
        var browse = Command(
            HostText.Browse,
            async () =>
            {
                var selected = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = HostText.HostFilesFolder });
                if (selected.FirstOrDefault()?.TryGetLocalPath() is { } path)
                    folder.Text = path;
            }
        );
        var approval = new CheckBox { Content = HostText.RequireApprovalForRemoteConnections, IsChecked = saved.RequireApproval };
        var panel = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                Row(new TextBlock { Text = HostText.Port, VerticalAlignment = VerticalAlignment.Center }, port),
                new TextBlock { Text = HostText.SharedKey },
                Row(key, show),
                new TextBlock { Text = HostText.FilesFolder },
                Row(folder, browse),
                approval,
            },
        };
#if WINDOWS
        var gpu = new ComboBox { Width = 340 };
        try
        {
            var choices = WindowsCodec.Adapters().Where(pair => pair.Value.Length > 0).ToDictionary();
            string selected = string.IsNullOrWhiteSpace(saved.VideoGpu) ? "auto" : saved.VideoGpu.Trim().ToLowerInvariant();
            choices.TryAdd(selected, (HostText.Spanish ? $"No disponible ({selected})" : $"Unavailable ({selected})"));
            foreach (var pair in choices)
            {
                var item = new ComboBoxItem { Content = pair.Key == "auto" && HostText.Spanish ? "Automática" : pair.Value, Tag = pair.Key };
                gpu.Items.Add(item);
                if (pair.Key == selected)
                    gpu.SelectedItem = item;
            }
            panel.Children.Add(new TextBlock { Text = HostText.VideoEncodingGpu });
            panel.Children.Add(gpu);
        }
        catch (Exception error)
        {
            HostLog.Write((HostText.Spanish ? $"No se ha podido obtener la lista de adaptadores de vídeo: {error.Message}" : $"Cannot enumerate video adapters: {error.Message}"));
        }
        var signIn = new CheckBox { Content = HostText.StartAtSignIn };
        try
        {
            signIn.IsChecked = Installed.StartsAtSignIn;
        }
        catch (Exception e)
        {
            signIn.IsEnabled = false;
            _feedback.Text = e.Message;
        }
        panel.Children.Add(signIn);
#endif
        void Save()
        {
            if (!int.TryParse(port.Text, out int number) || number is < 1 or > 65535)
                throw new ArgumentException(HostText.EnterAPortBetween1And65535);
            string files = string.IsNullOrWhiteSpace(folder.Text)
                ? Path.Combine(HostSettings.Folder, "files")
                : Path.GetFullPath(folder.Text.Trim());
            Directory.CreateDirectory(files);
            saved.Files = files;
            saved.Port = number;
            saved.Key = string.IsNullOrWhiteSpace(key.Text) ? null : key.Text.Trim();
            saved.RequireApproval = approval.IsChecked == true;
#if WINDOWS
            if (gpu.SelectedItem is ComboBoxItem { Tag: string adapter })
                saved.VideoGpu = adapter;
#endif
            saved.Save();
            _settings.RequireApproval = saved.RequireApproval;
#if WINDOWS
            if (signIn.IsEnabled && Installed.StartsAtSignIn != signIn.IsChecked)
                Installed.StartsAtSignIn = signIn.IsChecked == true;
#endif
            _feedback.Text = HostText.ApprovalUpdatedRestartToApplyOtherSettings;
        }
        var buttons = Row(ButtonFor(HostText.Save, Save));
#if WINDOWS
        buttons.Children.Add(
            ButtonFor(
                HostText.SaveAndRestart,
                () =>
                {
                    Save();
                    Restart(false);
                }
            )
        );
#endif
        panel.Children.Add(buttons);
        return panel;
    }
}
