using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Unison.Machine;
using Unison.Protocol;

namespace Unison.Host;

/// <summary>
/// How the host runs: its port, the computers' shared key, its folder for files, its catalogue of apps. Read from
/// <c>%LocalAppData%\Unison\Automation\host.json</c>, then the command line: <c>--port N</c>, <c>--key secret</c>,
/// <c>--app name=path</c> (repeatable), <c>--windivert folder</c>, <c>--console</c>.
/// </summary>
internal sealed class HostSettings
{
    public static string Folder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "Unison", "Automation");

    public int Port { get; set; } = HostProtocol.DefaultPort;

    /// <summary>
    /// The key drivers prove they know, those of this computer too; without one only drivers of this computer are taken,
    /// with no proof.
    /// </summary>
    public string? Key { get; set; }

    public string? VideoGpu { get; set; }

    /// <summary>Whether remote computers must be approved on this computer before connecting.</summary>
    public bool RequireApproval { get; set; }

    /// <summary>Where files sent without a full path go.</summary>
    public string Files { get; set; } = Path.Combine(Folder, "files");

    public List<CatalogueApp> Catalogue { get; set; } = [];

    /// <summary>The folder with WinDivert's files, for faults on the network; the host's own folder when null.</summary>
    public string? WinDivert { get; set; }

    /// <summary>Whether it runs in a console window instead of the notification area.</summary>
    [JsonIgnore]
    public bool Console { get; set; }

    /// <summary>The file the settings were read from, and are saved to.</summary>
    [JsonIgnore]
    public string File { get; private set; } = Path.Combine(Folder, "host.json");

    /// <summary>Whether the file was given (<c>--settings</c>), as a server does for the host it starts for a run.</summary>
    [JsonIgnore]
    public bool FileGiven { get; private set; }

    [JsonIgnore]
    private DateTime _lastLoadedUtc;

    /// <summary>Reloads <see cref="Catalogue"/> and <see cref="Files"/> when a warm <c>--settings</c> host's file is updated for a new run.</summary>
    public void ReloadIfChanged()
    {
        if (!FileGiven)
            return;
        try
        {
            string path = HostPath.ForIO(File);
            if (!System.IO.File.Exists(path))
                return;
            DateTime written = System.IO.File.GetLastWriteTimeUtc(path);
            if (written <= _lastLoadedUtc)
                return;
            HostSettings? updated = JsonSerializer.Deserialize(
                System.IO.File.ReadAllText(path),
                HostJson.Default.HostSettings
            );
            if (updated is null)
                return;
            if (!string.IsNullOrWhiteSpace(updated.Files))
                Files = updated.Files;
            if (updated.Catalogue is not null)
                Catalogue = updated.Catalogue;
            _lastLoadedUtc = written;
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            HostLog.Write($"The host settings could not be reloaded: {exception.Message}");
        }
    }

    /// <summary>
    /// The apps a server copied for a run to a host it did not start (<c>deployed\apps.json</c>), gone with the copy
    /// when the run ends.
    /// </summary>
    public static string RunAppsFile => Path.Combine(Folder, "deployed", "apps.json");

    /// <summary>The catalogue and the apps a server copied for a run, those first where names repeat.</summary>
    public IReadOnlyList<CatalogueApp> Apps()
    {
        ReloadIfChanged();
        List<CatalogueApp> apps = [];
        try
        {
            if (System.IO.File.Exists(HostPath.ForIO(RunAppsFile)))
            {
                // Their executables are relative to the file.
                string folder = Path.GetDirectoryName(RunAppsFile)!;
                apps.AddRange(
                    (
                        JsonSerializer.Deserialize(
                            System.IO.File.ReadAllText(HostPath.ForIO(RunAppsFile)),
                            HostJson.Default.ListCatalogueApp
                        ) ?? []
                    ).Select(app => app with { Executable = Path.Combine(folder, app.Executable) })
                );
            }
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            HostLog.Write($"The apps copied for a run could not be read: {exception.Message}");
        }
        apps.AddRange(Catalogue.Where(app => !apps.Any(run => string.Equals(run.Name, app.Name, StringComparison.OrdinalIgnoreCase))));
        return apps;
    }

    /// <summary>Reads the settings file, then the command line.</summary>
    public static HostSettings Load(string[] args)
    {
        HostSettings settings = new();
        int given = Array.IndexOf(args, "--settings");
        string file = given >= 0 && given + 1 < args.Length ? Path.GetFullPath(args[given + 1]) : Path.Combine(Folder, "host.json");
        if (System.IO.File.Exists(HostPath.ForIO(file)))
        {
            settings =
                JsonSerializer.Deserialize(
                    System.IO.File.ReadAllText(HostPath.ForIO(file)),
                    HostJson.Default.HostSettings
                ) ?? settings;
            settings._lastLoadedUtc = System.IO.File.GetLastWriteTimeUtc(HostPath.ForIO(file));
        }
        settings.File = file;
        settings.FileGiven = given >= 0;
        for (int i = 0; i < args.Length; i++)
        {
            string? next = i + 1 < args.Length ? args[i + 1] : null;
            switch (args[i])
            {
                case "--settings" when next is not null:
                    i++;
                    break;
                case "--port" when next is not null:
                    settings.Port = int.Parse(next, NumberStyles.None, CultureInfo.InvariantCulture);
                    i++;
                    break;
                case "--key" when next is not null:
                    settings.Key = next;
                    i++;
                    break;
                case "--files" when next is not null:
                    settings.Files = Path.GetFullPath(next);
                    i++;
                    break;
                case "--app" when next is not null && next.IndexOf('=') > 0:
                    string name = next.Substring(0, next.IndexOf('='));
                    settings.Catalogue.RemoveAll(app => app.Name == name);
                    settings.Catalogue.Add(new CatalogueApp(name, Path.GetFullPath(next.Substring(name.Length + 1)), []));
                    i++;
                    break;
                case "--windivert" when next is not null:
                    settings.WinDivert = Path.GetFullPath(next);
                    i++;
                    break;
                case "--console":
                    settings.Console = true;
                    break;
                default:
                    throw new ArgumentException(
                        $"Unknown option \"{args[i]}\". Options: --settings file, --port N, --key secret, --files folder, --app name=path, --windivert folder, --console."
                    );
            }
        }
        Directory.CreateDirectory(HostPath.ForIO(settings.Files));
        return settings;
    }

    /// <summary>Reads the settings file alone, without the command line: what <see cref="Save"/> starts from.</summary>
    public static HostSettings Saved(string file)
    {
        HostSettings settings = System.IO.File.Exists(HostPath.ForIO(file))
            ? JsonSerializer.Deserialize(
                System.IO.File.ReadAllText(HostPath.ForIO(file)),
                HostJson.Default.HostSettings
            ) ?? new HostSettings()
            : new HostSettings();
        settings.File = file;
        return settings;
    }

    /// <summary>Writes the settings to their file.</summary>
    public void Save()
    {
        string path = HostPath.ForIO(File);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllText(path, JsonSerializer.Serialize(this, HostJson.Default.HostSettings));
    }
}

/// <summary>The host's log: <c>%LocalAppData%\Unison\Automation\host.log</c>, and the console when it has one.</summary>
internal static class HostLog
{
    private static readonly object Lock = new();

    public static event Action<string>? Written;

    public static void Write(string line)
    {
        string stamped = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}";
        lock (Lock)
        {
            try
            {
                Directory.CreateDirectory(HostSettings.Folder);
                File.AppendAllText(Path.Combine(HostSettings.Folder, "host.log"), stamped + Environment.NewLine);
            }
            catch (IOException)
            {
                // Another host writes it.
            }
        }
        Written?.Invoke(stamped);
    }
}
