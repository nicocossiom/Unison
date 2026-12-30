using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Velopack;
using Velopack.Locators;

namespace Unison.Studio.Desktop;

/// <summary>
/// Updates the installed Studio through Velopack from a folder, or a web address that serves it, holding the release
/// files the packager writes.
/// </summary>
internal sealed class VelopackUpdater : IUpdater
{
    private UpdateManager? _manager;
    private UpdateInfo? _downloaded;
    private bool _restarting;

    /// <inheritdoc/>
    public bool Installed => VelopackLocator.Current.CurrentlyInstalledVersion is not null;

    /// <inheritdoc/>
    public async Task<string?> DownloadAsync(string source, CancellationToken cancellation = default)
    {
        // Velopack takes a folder that does not exist for one without updates.
        if (!Uri.TryCreate(source, UriKind.Absolute, out Uri? address) || address.IsFile)
            if (!Directory.Exists(source))
                throw new DirectoryNotFoundException($"There is no folder {source}.");
        UpdateManager manager = new(source);
        UpdateInfo? update = await manager.CheckForUpdatesAsync().ConfigureAwait(false);
        if (update is null)
            return null;
        await manager.DownloadUpdatesAsync(update, cancelToken: cancellation).ConfigureAwait(false);
        _manager = manager;
        _downloaded = update;
        return update.TargetFullRelease.Version.ToString();
    }

    /// <summary>Closes the Studio and starts the version downloaded, with the same arguments.</summary>
    public void Restart()
    {
        if (_manager is null || _downloaded is null)
            return;
        _restarting = true;
        _manager.ApplyUpdatesAndRestart(_downloaded.TargetFullRelease, Environment.GetCommandLineArgs()[1..]);
    }

    /// <summary>
    /// When the Studio ends with a version downloaded that it was not restarted into, has it installed once it has ended.
    /// </summary>
    public void ApplyOnExit()
    {
        if (_manager is null || _downloaded is null || _restarting)
            return;
        _manager.WaitExitThenApplyUpdates(_downloaded.TargetFullRelease, silent: true, restart: false);
    }
}
