using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Unison.Studio.Localization;

namespace Unison.Studio.ViewModels;

/// <summary>
/// Updates of the Studio: where they come from, looking for a newer version in the background and when asked, and the
/// restart into one downloaded.
/// </summary>
public sealed partial class UpdatesViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly IUpdater? _updater;
    private readonly object _lock = new();
    private bool _checking;

    /// <summary>Makes the updates of a Studio; <paramref name="updater"/> is null where it cannot update itself.</summary>
    public UpdatesViewModel(MainViewModel main, IUpdater? updater)
    {
        _main = main;
        _updater = updater;
        Status = updater is { Installed: false } ? UiText.Spanish ? "Instala Studio para activar las actualizaciones." : "Updates are off: this Studio is not installed." : "";
    }

    /// <summary>Whether the Studio can update itself on this platform.</summary>
    public bool Available => _updater is not null;

    /// <summary>Whether it is installed, so that updates can be had.</summary>
    public bool Installed => _updater?.Installed == true;

    /// <summary>The folder or web address updates come from, as the settings hold it; empty for none.</summary>
    public string Source
    {
        get => _main.Store.Get(IStudioPlatform.UpdateSourceKey) ?? "";
        set
        {
            string trimmed = value.Trim();
            if (trimmed == Source)
                return;
            _main.Store.Set(IStudioPlatform.UpdateSourceKey, trimmed);
            OnPropertyChanged();
            OnPropertyChanged(nameof(Placeholder));
            OnPropertyChanged(nameof(CanCheck));
        }
    }

    /// <summary>The source used: the setting, or else the one the environment presets, or empty to disable updates.</summary>
    public string EffectiveSource =>
        Source.Length > 0 ? Source
        : Environment.GetEnvironmentVariable(IStudioPlatform.UpdateSourceVariable)?.Trim() is { Length: > 0 } preset ? preset
        : IStudioPlatform.DefaultUpdateSource;

    /// <summary>What the empty source box says: the source used in its place.</summary>
    public string Placeholder => EffectiveSource;

    /// <summary>Whether a check can be made now.</summary>
    public bool CanCheck => Installed && !Checking && EffectiveSource.Length > 0;

    /// <summary>Whether a check or download is going on.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCheck))]
    public partial bool Checking { get; private set; }

    /// <summary>How the last check went.</summary>
    [ObservableProperty]
    public partial string Status { get; private set; }

    /// <summary>The version downloaded and waiting for a restart; null for none.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Ready))]
    public partial string? ReadyVersion { get; private set; }

    /// <summary>Whether a version is downloaded and waiting for a restart.</summary>
    public bool Ready => ReadyVersion is not null;

    /// <summary>Looks for an update without being waited for, as the Studio starts.</summary>
    public void CheckInBackground()
    {
        if (CanCheck)
            _ = CheckAsync();
    }

    /// <summary>Looks for a newer version and downloads it.</summary>
    /// <returns>A task that completes when the update check finishes.</returns>
    [RelayCommand]
    public Task CheckNowAsync() => CheckAsync();

    private async Task CheckAsync()
    {
        if (_updater is null || !CanCheck)
            return;
        string source = EffectiveSource;
        lock (_lock)
        {
            if (_checking)
                return;
            _checking = true;
        }
        Checking = true;
        Status = UiText.LookingForUpdates;
        try
        {
            string? version = await Task.Run(() => _updater.DownloadAsync(source));
            if (version is null)
            {
                Status = UiText.Spanish ? "Ya tienes la última versión." : "This is the newest version.";
                return;
            }
            Status = UiText.Spanish ? $"La versión {version} está lista para instalarse." : $"Version {version} is ready.";
            if (ReadyVersion == version)
                return;
            ReadyVersion = version;
            _main.Notices.Insert(0, new Notice(Status, NoticeKind.Success, UiText.Restart, RestartCommand));
        }
#pragma warning disable CA1031 // An unreachable or broken source is shown in the settings; the Studio goes on.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            Status = (UiText.Spanish ? $"No se pudieron buscar actualizaciones: {exception.Message}" : $"Could not look for updates: {exception.Message}");
        }
        finally
        {
            lock (_lock)
                _checking = false;
            Checking = false;
        }
    }

    /// <summary>Closes the Studio and starts the version downloaded.</summary>
    [RelayCommand]
    public void Restart() => _updater?.Restart();
}
