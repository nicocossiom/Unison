using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Unison.Client;
using Unison.Machine;
using Unison.Protocol;
using Unison.Studio.Localization;

namespace Unison.Studio.ViewModels;

/// <summary>Replaces a collection's items, keeping it when nothing changed so that lists do not flicker.</summary>
internal static class Collections
{
    public static void Set<T>(this ObservableCollection<T> collection, IEnumerable<T> items)
    {
        List<T> list = [.. items];
        if (collection.SequenceEqual(list))
            return;
        collection.Clear();
        foreach (T item in list)
            collection.Add(item);
    }
}

/// <summary>A run as lists show it.</summary>
public sealed record RunRow(ServerRun Run)
{
    /// <summary>Its state as a short word.</summary>
    public string State => UiText.State(Run.State);

    /// <summary>Localized summary for standard exit messages, preserving arbitrary test diagnostics.</summary>
    public string? Message => UiText.RunMessage(Run.Message);

    /// <summary>What it runs, where, by whom.</summary>
    public string Line => $"{Run.Name} · {Where}";

    /// <summary>Where it runs and who started it, and through what when not themselves (an assistant).</summary>
    public string Where => Run.Setup is { Length: > 0 } ? $"{(Run.Setup == "this computer" ? UiText.ThisComputer : Run.Setup)} · {Who}" : Who;

    private string Who => Run.Via is { } via ? $"{Run.User} ({via})" : Run.User;

    /// <summary>When and how long.</summary>
    public string When =>
        Run.Started is { } started
            ? $"{started.LocalDateTime:dd MMM HH:mm}{(Run.Ended is { } ended ? $" · {(ended - started).TotalSeconds:0} s" : "")}"
            : (UiText.Spanish ? $"en cola desde las {Run.Submitted.LocalDateTime:HH:mm}" : $"queued {Run.Submitted.LocalDateTime:HH:mm}");

    /// <summary>Whether it passed, failed or is going on: for its colour.</summary>
    public bool Passed => Run.State == "Passed";

    /// <summary>Whether it failed or stopped.</summary>
    public bool Failed => Run.State is "Failed" or "Cancelled" or "Interrupted";

    /// <summary>The same run in the same state: lists keep their rows while nothing changed.</summary>
    /// <param name="other">Value to compare with the current row.</param>
    /// <returns>True if both rows represent the same run in the same state.</returns>
    public bool Equals(RunRow? other) =>
        other is not null
        && Run.Id == other.Run.Id
        && Run.State == other.Run.State
        && Run.Started == other.Run.Started
        && Run.Ended == other.Run.Ended
        && Run.Message == other.Run.Message;

    /// <inheritdoc/>
    public override int GetHashCode() => Run.Id.GetHashCode(StringComparison.Ordinal);
}

/// <summary>
/// A computer's desktop: streamed live from its host through the server where the platform can, with its mouse and
/// keyboard to take; elsewhere (a browser) as pictures the server takes of it.
/// </summary>
public sealed partial class ScreenViewModel(MainViewModel main, string computer) : ObservableObject
{
    /// <summary>The computer.</summary>
    public string Computer { get; } = computer;

    /// <summary>Whether it is streamed live: always, straight from its host or passed on by the server.</summary>
    public bool Live => true;

    /// <summary>Whether the person may take control: testers and admins.</summary>
    public bool CanControl { get; } = main.Info?.Tester == true;

    /// <summary>
    /// Whether it comes straight from its host, through the server's relay: where the platform has sockets, for testers
    /// and admins, who may hold a host's key. Otherwise the server passes it on.
    /// </summary>
    public bool Direct { get; } = Desktops.Supported && main.Info?.Tester == true;

    /// <summary>Whether the live desktop stream is currently being watched.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanShowControl))]
    public partial bool Watching { get; set; }

    public string[] Resolutions { get; } = ["Auto", "Native", "720p", "1080p", "1440p", "4K"];

    [ObservableProperty]
    public partial string Resolution { get; set; } = "Auto";

    /// <summary>Whether it is shown large, at more frames a second.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SizeButtonText))]
    public partial bool Large { get; set; }

    /// <summary>Whether the Take control button should be visible.</summary>
    public bool CanShowControl => CanControl && Watching;

    /// <summary>Label for the Expand / Compact toggle button.</summary>
    public string SizeButtonText => UiText.Spanish ? (Large ? "Reducir" : "Ampliar") : Large ? "Compact" : "Expand";

    partial void OnWatchingChanged(bool value)
    {
        if (!value)
        {
            WantControl = false;
            ControlText = "";
        }
    }

    /// <summary>Its desktop, last seen, where it is not streamed.</summary>
    [ObservableProperty]
    public partial Bitmap? Picture { get; private set; }

    /// <summary>Whether the person wants control of its mouse and keyboard; the view takes or gives it back.</summary>
    [ObservableProperty]
    public partial bool WantControl { get; set; }

    /// <summary>Whether the view holds control.</summary>
    [ObservableProperty]
    public partial bool InControl { get; set; }

    /// <summary>Who has control, or why it was refused, in words; empty when nobody has it.</summary>
    [ObservableProperty]
    public partial string ControlText { get; set; } = "";

    /// <summary>The name control is taken under: the person signed in.</summary>
    public string Person => main.Info?.User is { Length: > 0 } user ? user : Environment.UserName;

    /// <summary>Opens the live view: straight from the host where it can, else passed on by the server.</summary>
    /// <param name="request">Monitor, resolution and frame rate requested by the viewer.</param>
    /// <param name="cancellation">Token that cancels the connection attempt.</param>
    /// <returns>The negotiated connection to the remote desktop.</returns>
    public async Task<IDesktopLink> OpenLinkAsync(
        Unison.Machine.ScreenRequest request,
        System.Threading.CancellationToken cancellation
    )
    {
        ServerClient client = main.Client ?? throw new InvalidOperationException(UiText.NotConnectedLabel);
        if (Direct)
            return await OpenDirectAsync(request, cancellation);
        return await ServerLink.OpenAsync(client, Computer, request, cancellation);
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("browser")]
    private async Task<IDesktopLink> OpenDirectAsync(
        Unison.Machine.ScreenRequest request,
        System.Threading.CancellationToken cancellation
    ) => await RelayLink.OpenAsync(await main.Desktops.ConnectAsync(Computer, cancellation), request, cancellation);

    /// <summary>Forgets its connection, so that the next one is made anew.</summary>
    /// <returns>A task that completes after releasing the desktop connection.</returns>
    public Task ForgetAsync() => main.Desktops.ForgetAsync(Computer);

    /// <summary>Takes control, or gives it back.</summary>
    [RelayCommand]
    public void ToggleControl() => WantControl = !WantControl;

    /// <summary>Starts or stops watching the live desktop.</summary>
    [RelayCommand]
    public void ToggleWatching() => Watching = !Watching;

    /// <summary>Switches between compact preview and expanded live desktop.</summary>
    [RelayCommand]
    public void ToggleLarge() => Large = !Large;

    /// <summary>Takes a new picture, where the desktop is not streamed.</summary>
    /// <param name="client">Authenticated client for the selected server.</param>
    /// <returns>A task that completes once the page has been refreshed.</returns>
    public async Task RefreshAsync(ServerClient client)
    {
        if (Live)
            return;
        Bitmap? picture = await Pictures.DecodeAsync(await client.Server.ScreenshotAsync(Computer));
        Bitmap? old = Picture;
        Picture = picture;
        old?.Dispose();
    }
}

/// <summary>A bar of the recent runs chart: one run, its height its duration.</summary>
/// <param name="Height">Its height in pixels.</param>
/// <param name="Passed">Whether the run passed.</param>
/// <param name="Tip">What it was, for its tooltip.</param>
public sealed record RunBar(double Height, bool Passed, string Tip)
{
    /// <summary>Whether it failed.</summary>
    public bool Failed => !Passed;
}

/// <summary>Home: the server at a glance: what runs now, how runs went lately, and its computers.</summary>
public sealed partial class HomeViewModel(MainViewModel main) : PageViewModel(main)
{
    /// <summary>Runs queued or going on.</summary>
    public ObservableCollection<RunRow> Running { get; } = [];

    /// <summary>The last runs that ended.</summary>
    public ObservableCollection<RunRow> Recent { get; } = [];

    /// <summary>The last runs as bars, oldest first.</summary>
    public ObservableCollection<RunBar> Bars { get; } = [];

    /// <summary>How many runs are going on or waiting.</summary>
    [ObservableProperty]
    public partial int RunningCount { get; private set; }

    /// <summary>The share of the last runs that passed.</summary>
    [ObservableProperty]
    public partial string PassRate { get; private set; } = "–";

    /// <summary>How many of the last runs there are, for the pass rate's label.</summary>
    [ObservableProperty]
    public partial string PassRateOf { get; private set; } = "";

    /// <summary>Computers available to use.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AvailableLabel))]
    public partial int Available { get; private set; }

    /// <summary>Availability label agreeing with the displayed computer count.</summary>
    public string AvailableLabel => UiText.Spanish && Available == 1 ? "disponible" : UiText.Available;

    /// <summary>Computers in use.</summary>
    [ObservableProperty]
    public partial int Busy { get; private set; }

    /// <summary>Virtual machines running.</summary>
    [ObservableProperty]
    public partial int VirtualRunning { get; private set; }

    /// <summary>How many virtual machines the server may run at once.</summary>
    [ObservableProperty]
    public partial int VirtualMost { get; private set; }

    /// <summary>Whether this computer's own server is ready; null where the Studio cannot run one.</summary>
    public ComputerReadinessViewModel? Computer { get; } = main.LocalServer is { } server ? new ComputerReadinessViewModel(server) : null;

    /// <summary>The server's platform, as it says.</summary>
    public string Platform => Main.Info?.Platform is { Length: > 0 } platform ? platform : "–";

    /// <inheritdoc/>
    public override async Task RefreshAsync(ServerClient client)
    {
        // Looked at unasked only when the server is this computer's own: it is running already.
        if (Computer is not null)
        {
            bool local = Main.Current is { IsLocal: true };
            Computer.Heading = local ? (UiText.Spanish ? "Comprobaciones" : "Checks") : UiText.ThisComputer;
            if (local)
                _ = Computer.CheckOnceAsync();
        }
        if (!ReferenceEquals(client, _monitored))
        {
            Monitor = new MonitorViewModel(null);
            _monitored = client;
        }
        // Independent: asked for together.
        Task<IReadOnlyList<ServerComputer>> asking = client.Server.ComputersAsync();
        Task monitoring = Monitor.RefreshAsync(client);
        IReadOnlyList<ServerRun> runs = await client.Server.RunsAsync();
        Running.Set(runs.Where(run => !run.Finished).Select(run => new RunRow(run)));
        RunningCount = Running.Count;
        List<ServerRun> ended = [.. runs.Where(run => run.Finished)];
        Recent.Set(ended.Take(6).Select(run => new RunRow(run)));
        List<ServerRun> lately = [.. ended.Take(30)];
        PassRate = lately.Count == 0 ? "–" : $"{100.0 * lately.Count(run => run.State == "Passed") / lately.Count:0}%";
        PassRateOf =
            lately.Count == 0 ? UiText.NoRunsYetLabel
            : lately.Count == 1 ? UiText.LastRun
            : (UiText.Spanish ? $"últimas {lately.Count} ejecuciones" : $"last {lately.Count} runs");
        double longest = lately.Count == 0 ? 1 : Math.Max(1, lately.Max(Seconds));
        Bars.Set(
            lately
                .AsEnumerable()
                .Reverse()
                .Select(run => new RunBar(
                    6 + 54 * Seconds(run) / longest,
                    run.State == "Passed",
                    $"{run.Name} · {UiText.State(run.State)} · {Seconds(run):0} s · {run.Submitted.LocalDateTime:dd MMM HH:mm}"
                ))
        );
        IReadOnlyList<ServerComputer> computers = await asking;
        Available = computers.Count(each => each.State == "available");
        Busy = computers.Count(each => each.State != "available");
        VirtualRunning = computers.Count(each => each.Kind == "vm");
        VirtualMost = Main.Info?.Pools.Sum(pool => pool.Max) ?? 0;
        OnPropertyChanged(nameof(Platform));
        OnPropertyChanged(nameof(Machine));
        await monitoring;
    }

    /// <summary>How busy the server's computer has been lately.</summary>
    [ObservableProperty]
    public partial MonitorViewModel Monitor { get; private set; } = new(null);

    /// <summary>The server's computer in words: its system, processors, memory, and how long the server has run.</summary>
    public string Machine =>
        Main.Info is { } info
            ? string.Join(
                " · ",
                new[]
                {
                    info.Os,
                    info.Cores > 0 ? (UiText.Spanish ? info.Cores == 1 ? "1 procesador lógico" : $"{info.Cores} procesadores lógicos" : $"{info.Cores} logical processors") : "",
                    info.MemoryMB > 0 ? UiText.Spanish ? $"{MonitorViewModel.Size(info.MemoryMB)} de memoria" : $"{MonitorViewModel.Size(info.MemoryMB)} of memory" : "",
                    info.Started is not null ? (UiText.Spanish ? $"activo desde hace {Uptime(info.Uptime)}" : $"up {Uptime(info.Uptime)}") : "",
                    info.Version is { Length: > 0 } version ? (UiText.Spanish ? $"servidor {version}" : $"server {version}") : "",
                }.Where(part => part.Length > 0)
            )
            : "";

    private ServerClient? _monitored;

    private static string Uptime(TimeSpan time) =>
        time.TotalDays >= 1 ? $"{(int)time.TotalDays} d {time.Hours} h"
        : time.TotalHours >= 1 ? $"{(int)time.TotalHours} h {time.Minutes} min"
        : $"{Math.Max(0, time.Minutes)} min";

    private static double Seconds(ServerRun run) => run.Started is { } started && run.Ended is { } end ? (end - started).TotalSeconds : 0;
}
