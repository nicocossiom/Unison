using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Unison.Client;
using Unison.Studio.Localization;

namespace Unison.Studio.ViewModels;

/// <summary>Which runs the Studio tells about in the system's notifications.</summary>
public static class NotifyRuns
{
    /// <summary>The runs the person started.</summary>
    public const string Mine = PushRuns.Mine;

    /// <summary>Every run of the server.</summary>
    public const string All = PushRuns.All;

    /// <summary>None.</summary>
    public const string None = "none";
}

/// <summary>The system's notifications: when runs end, while the Studio is not in front or not running.</summary>
public sealed partial class MainViewModel
{
    private const string NotifyKey = "notify-runs";
    private const string DeviceKey = "push-device";
    private readonly HashSet<string> _toldEnded = [];

    /// <summary>Which runs the Studio tells about: one of <see cref="NotifyRuns"/>.</summary>
    public string NotifyAbout
    {
        get => Store.Get(NotifyKey) is NotifyRuns.All or NotifyRuns.None ? Store.Get(NotifyKey)! : NotifyRuns.Mine;
        set
        {
            if (value == NotifyAbout)
                return;
            Store.Set(NotifyKey, value);
            OnPropertyChanged();
            if (Client is { } client)
                _ = RegisterPushAsync(client);
        }
    }

    /// <summary>Whether the Studio can show the system's notifications here.</summary>
    public bool CanNotify => _platform.Notifier is not null;

    /// <summary>Whether the person has allowed the system's notifications, or none needs allowing.</summary>
    public bool NotificationsAllowed => _platform.Notifier?.Allowed == true;

    /// <summary>Whether the Studio is in front: notifications are shown only while it is not, or not running.</summary>
    public bool InFront { get; set; } = true;

    /// <summary>Whether the server tells this device when runs end while the Studio is not running.</summary>
    [ObservableProperty]
    public partial bool Pushed { get; private set; }

    /// <summary>How the Studio tells about runs here, in a few words.</summary>
    public string NotifyText =>
        !CanNotify ? UiText.NotificationsAreNotShownHere
        : !NotificationsAllowed ? UiText.AllowNotificationsToBeToldWhenRuns
        : Pushed ? UiText.Spanish ? "También recibirás notificaciones con Studio cerrado." : "Also while the Studio is closed."
        : UiText.WhileTheStudioRuns;

    /// <summary>What names this device to servers, made once.</summary>
    private string Device
    {
        get
        {
            if (Store.Get(DeviceKey) is { Length: > 0 } kept)
                return kept;
            string made = Guid.NewGuid().ToString("N");
            Store.Set(DeviceKey, made);
            return made;
        }
    }

    /// <summary>Asks the person to allow notifications; then registers this device with the server.</summary>
    /// <returns>A task that completes after the notification permission request.</returns>
    [RelayCommand]
    public async Task AllowNotificationsAsync()
    {
        if (_platform.Notifier is not { } notifier)
            return;
        if (!await notifier.AllowAsync())
            Say(UiText.NotificationsAreOffForTheStudioIn);
        OnPropertyChanged(nameof(NotificationsAllowed));
        if (Client is { } client)
            await RegisterPushAsync(client);
        OnPropertyChanged(nameof(NotifyText));
    }

    /// <summary>Listens to a server that was just connected to, and registers this device with it.</summary>
    private void Listen(ServerClient client)
    {
        client.RunChanged += run => Dispatcher.UIThread.Post(() => RunChanged(client, run));
        _ = RegisterPushAsync(client);
    }

    /// <summary>A run of the server shown changed: refresh immediately so Studio reacts in real time, and notify when ended.</summary>
    private void RunChanged(ServerClient client, ServerRun run)
    {
        if (client != Client)
            return;
        _ = RefreshAsync();
        if (!run.Finished || !_toldEnded.Add(run.Id))
            return;
        bool followed = NotifyAbout switch
        {
            NotifyRuns.All => true,
            NotifyRuns.Mine => string.Equals(run.User, Info?.User, StringComparison.OrdinalIgnoreCase),
            _ => false,
        };
        if (followed && !InFront && _platform.Notifier is { Allowed: true } notifier)
            notifier.Show(PushNotice.Ended(run));
    }

    /// <summary>Registers this device for the runs chosen, where the platform and the server can push; unregisters it otherwise.</summary>
    private async Task RegisterPushAsync(ServerClient client)
    {
        bool pushed = false;
        try
        {
            if (Info is not { Local: false, User: not "guest" } || _platform.Notifier is not { } notifier)
                return;
            if (NotifyAbout == NotifyRuns.None || !notifier.Allowed)
            {
                await client.Server.UnregisterPushAsync(Device);
                return;
            }
            PushSetup setup = await client.Server.PushSetupAsync();
            if (await notifier.PushAsync(setup, Device) is not { } registration)
                return;
            await client.Server.RegisterPushAsync(registration with { Runs = NotifyAbout });
            pushed = true;
        }
#pragma warning disable CA1031 // A device not told while the Studio is closed is still told while it runs.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            System.Diagnostics.Trace.WriteLine((UiText.Spanish ? $"No llegan notificaciones a este dispositivo: {exception.Message}" : $"Notifications are not pushed to this device: {exception.Message}"));
        }
        finally
        {
            if (client == Client)
            {
                Pushed = pushed;
                OnPropertyChanged(nameof(NotifyText));
            }
        }
    }

    /// <summary>Opens what a notification opened shows: a run's result.</summary>
    /// <param name="open">Navigation target carried by the notification.</param>
    public void OpenNotification(string open)
    {
        if (open.StartsWith("run/", StringComparison.Ordinal) && open.Length > 4)
            Results.Show(open[4..]);
    }
}
