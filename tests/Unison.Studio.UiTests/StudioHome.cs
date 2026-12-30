using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Unison.Driver;

namespace Unison.Studio.UiTests;

/// <summary>
/// A Studio's data folder of its own: its settings, the servers it knows and its local server's suites and runs. A new one
/// is a Studio started for the first time; its local server starts with no virtual machines.
/// </summary>
internal sealed class StudioHome
{
    /// <summary>The variable that gives the Studio, its local server and the command line their folder.</summary>
    public const string Variable = "UNISON_HOME";

    private static readonly ConcurrentBag<StudioHome> Made = [];

    private StudioHome(string folder) => Folder = folder;

    public string Folder { get; }

    /// <summary>The local server's folder.</summary>
    public string ServerFolder => Path.Combine(Folder, "local-server");

    private string SettingsFile => Path.Combine(Folder, "studio.json");

    /// <summary>A new folder, as for a Studio never started; <paramref name="name"/> says what for.</summary>
    public static StudioHome Create(string name)
    {
        string folder = Path.Combine(Path.GetTempPath(), "unison-studio-uitests", $"{name}-{Guid.NewGuid():N}"[..(name.Length + 9)]);
        StudioHome home = new(folder);
        Directory.CreateDirectory(home.ServerFolder);
        File.WriteAllText(Path.Combine(home.ServerFolder, "server.json"), """{ "port": 0, "local": true, "computers": [] }""");
        Made.Add(home);
        return home;
    }

    /// <summary>Starts a Studio on this folder, in the background.</summary>
    public Task<AutomatedApp> LaunchStudioAsync(Computer computer) =>
        computer.LaunchAsync(
            "studio",
            new LaunchOptions
            {
                Environment = new Dictionary<string, string> { [Variable] = Folder },
                Name = "studio",
            }
        );

    /// <summary>Writes a server into the Studio's settings as the one it shows first, as if it had been added before.</summary>
    public void RememberServer(string name, string address, string fingerprint)
    {
        JsonArray servers =
        [
            new JsonObject
            {
                ["Name"] = name,
                ["Address"] = address,
                ["Fingerprint"] = fingerprint,
            },
        ];
        JsonObject settings = new() { ["servers"] = servers.ToJsonString(), ["last-server"] = name };
        File.WriteAllText(SettingsFile, settings.ToJsonString());
    }

    /// <summary>A setting the Studio wrote; null when it wrote none.</summary>
    public string? Setting(string key)
    {
        if (!File.Exists(SettingsFile))
            return null;
        Dictionary<string, string>? settings = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(SettingsFile));
        return settings?.GetValueOrDefault(key);
    }

    /// <summary>The address and fingerprint the local server wrote once it listens; null before.</summary>
    public ServerAddress? LocalServer => ServerAddress.Read(ServerFolder);

    /// <summary>The fingerprints of the servers the Studio trusts, by <c>host:port</c>.</summary>
    public IReadOnlyDictionary<string, string> KnownServers
    {
        get
        {
            string file = Path.Combine(Folder, "known-servers.json");
            return File.Exists(file) ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(file)) ?? [] : [];
        }
    }

    /// <summary>Ends the local servers the Studios started and removes the folders made so far.</summary>
    public static void CleanUp()
    {
        Programs.StopLocalServers();
        while (Made.TryTake(out StudioHome? home))
        {
            try
            {
                Directory.Delete(home.Folder, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Left in the temporary folder.
            }
        }
    }
}

/// <summary>Where a server listens and its certificate's fingerprint, as it writes them in its folder's <c>server.address</c>.</summary>
internal sealed record ServerAddress(string Address, string Fingerprint)
{
    public static ServerAddress? Read(string serverFolder)
    {
        try
        {
            string[] parts = File.ReadAllText(Path.Combine(serverFolder, "server.address"))
                .Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return parts.Length == 2 ? new ServerAddress(parts[0], parts[1]) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
