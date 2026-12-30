using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Unison.Client;
using Unison.Driver;
using Unison.Machine;
using Unison.Protocol;

namespace Unison.Server;

/// <summary>
/// The host on the server's own desktop, for setups that hold "this computer": started from the server's host folder
/// with a key for the run, the apps run from where the server keeps them, and stopped when the run ends.
/// </summary>
public sealed class LocalHost : IAsyncDisposable
{
    private readonly Process _process;
    private readonly string _settings;
    private readonly string _fingerprintFile;

    private readonly LocalInstances _instances;

    private LocalHost(Process process, string settings, string fingerprintFile, LocalInstances instances, PreparedComputer ready)
    {
        _process = process;
        _settings = settings;
        _fingerprintFile = fingerprintFile;
        _instances = instances;
        Ready = ready;
    }

    /// <summary>How to connect to it.</summary>
    public PreparedComputer Ready { get; }

    /// <summary>Starts the host on an unused port and waits until it says its certificate.</summary>
    public static async Task<LocalHost> StartAsync(
        string hostFolder,
        IReadOnlyList<AppDeployment> apps,
        string key,
        string runFolder,
        CancellationToken cancellation
    )
    {
        string extension = OperatingSystem.IsWindows() ? ".exe" : "";
        if (OperatingSystem.IsWindows() && Environment.Is64BitOperatingSystem)
            hostFolder = ComputerSetup.PreferredHostFolder(hostFolder);
        string executable = Path.Combine(hostFolder, "Unison.Host.Avalonia" + extension);
        if (!File.Exists(executable))
            executable = Path.Combine(hostFolder, "Unison.Host" + extension);
        if (!File.Exists(executable))
            throw new FileNotFoundException("The server has no host to run on its own desktop.", executable);
        int port;
        using (System.Net.Sockets.TcpListener probe = new(System.Net.IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
        }
        string files = Path.Combine(runFolder, "this-files");
        LocalInstances instances = new(files);
        string settings = Path.Combine(runFolder, "this-host.json");
        File.WriteAllText(
            settings,
            JsonSerializer.Serialize(
                new HostStart(
                    key,
                    port,
                    files,
                    [
                        .. apps.Select(app => new CatalogueApp(
                            app.Name,
                            Path.GetFullPath(Path.Combine(app.Folder, app.Executable)),
                            app.Arguments
                        )),
                    ]
                ),
                ServerJson.Default.HostStart
            )
        );
        string fingerprintFile = HostProtocol.FingerprintFile(port);
        File.Delete(fingerprintFile);
        ProcessStartInfo start = new(executable) { WorkingDirectory = hostFolder, UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(executable).EndsWith(".Avalonia", StringComparison.Ordinal) || !OperatingSystem.IsWindows())
            start.ArgumentList.Add("--console");
        start.ArgumentList.Add("--settings");
        start.ArgumentList.Add(settings);
        Process? process = null;
        try
        {
            process = Process.Start(start) ?? throw new InvalidOperationException("The host did not start.");
            for (int waited = 0; !File.Exists(fingerprintFile); waited += 50)
            {
                if (process.HasExited)
                    throw new InvalidOperationException(
                        $"The host on the server's desktop stopped at once (exit code {process.ExitCode})."
                    );
                if (waited > 60_000)
                    throw new TimeoutException("The host on the server's desktop did not start within 60 s.");
                await Task.Delay(50, cancellation).ConfigureAwait(false);
            }
            string fingerprint = "";
            for (int tries = 0; fingerprint.Length == 0 && tries < 20; tries++)
            {
                try
                {
                    fingerprint = File.ReadAllText(fingerprintFile).Trim();
                }
                catch (IOException)
                {
                    await Task.Delay(50, cancellation).ConfigureAwait(false);
                }
            }
            return new LocalHost(
                process,
                settings,
                fingerprintFile,
                instances,
                new PreparedComputer(ServerSetup.This, $"127.0.0.1:{port}", key, fingerprint, true, null)
            );
        }
        catch
        {
            if (process is { HasExited: false })
            {
                process.Kill(true);
                await process.WaitForExitAsync().ConfigureAwait(false);
            }
            process?.Dispose();
            File.Delete(settings);
            File.Delete(fingerprintFile);
            throw;
        }
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(true);
                await _process.WaitForExitAsync().ConfigureAwait(false);
            }
        }
        catch (InvalidOperationException)
        {
            // It ended already.
        }
        _process.Dispose();
        try
        {
            // The driver can exit while the host is still deleting copies on RPC disconnect.
            // After killing the host tree we own the remainder, including partially copied trees.
            await _instances.CleanAsync().ConfigureAwait(false);
        }
        finally
        {
            File.Delete(_settings);
            File.Delete(_fingerprintFile);
        }
    }

    private sealed class LocalInstances(string files)
    {
        private readonly HashSet<string> _prior = new(Folders(files), StringComparer.OrdinalIgnoreCase);

        private static IEnumerable<string> Folders(string files)
        {
            string root = Path.Combine(files, "instances");
            foreach (string parent in new[] { files, root })
            {
                if (!Directory.Exists(parent))
                    yield break;
                if (File.GetAttributes(parent).HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException($"Refusing to follow an instance directory link: {parent}");
            }
            foreach (string folder in Directory.EnumerateDirectories(root))
                if (Guid.TryParseExact(Path.GetFileName(folder), "N", out _))
                    yield return folder;
        }

        public async Task CleanAsync()
        {
            // Child handles can outlive the host briefly. Retry only after a failed deletion,
            // sharing a single retry budget across all actors and never waiting on a clean run.
            List<string> pending = [.. Folders(files).Where(folder => !_prior.Contains(folder))];
            for (int attempt = 0; pending.Count > 0; attempt++)
            {
                IOException? failure = null;
                foreach (string folder in pending.ToArray())
                {
                    try
                    {
                        if (File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint))
                            throw new IOException($"Refusing to follow an actor directory link: {folder}");
                        Directory.Delete(folder, recursive: true);
                    }
                    catch (FileNotFoundException) { }
                    catch (DirectoryNotFoundException) { }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        failure = new IOException($"Could not remove actor instance {folder}: {e.Message}", e);
                        continue;
                    }
                    pending.Remove(folder);
                }
                if (failure is null)
                    return;
                if (attempt == 6)
                    throw failure;
                await Task.Delay(50 << attempt).ConfigureAwait(false);
            }
        }
    }
}

/// <summary>How each test of a run went, from the results its program or session left.</summary>
public static class RunResults
{
    /// <summary>
    /// The tests chosen, in order, each with how it went: its results if it left any, else Pending while the run goes
    /// on and NotRun once it ended. A plain program's one test takes the run's own outcome when it left no results.
    /// </summary>
    /// <param name="runFolder">The run's folder.</param>
    /// <param name="order">What the run runs.</param>
    /// <param name="state">The run's state.</param>
    public static IReadOnlyList<RunTest> Read(string runFolder, RunOrder order, string state)
    {
        bool finished = state is "Passed" or "Failed" or "Cancelled" or "Interrupted";
        Dictionary<string, string> names = Names(runFolder);
        List<RunTest> found = [];
        // A test that ran again is listed once per attempt in its session's results: the last attempt stands.
        Dictionary<(string Session, string Id), int> attempts = [];
        string results = Path.Combine(runFolder, "results");
        if (Directory.Exists(results))
        {
            foreach (string file in Directory.GetFiles(results, "results.json", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                try
                {
                    using JsonDocument document = JsonDocument.Parse(File.ReadAllText(file));
                    JsonElement root = document.RootElement;
                    string session = Path.GetRelativePath(runFolder, Path.GetDirectoryName(file)!).Replace('\\', '/');
                    foreach (JsonElement test in root.GetProperty("tests").EnumerateArray())
                    {
                        string name = Text(test, "name") ?? "";
                        string? folder = Text(test, "folder");
                        List<ActorAssignment>? actors = null;
                        if (test.TryGetProperty("actors", out JsonElement placed) && placed.ValueKind == JsonValueKind.Object)
                        {
                            actors =
                            [
                                .. placed
                                    .EnumerateObject()
                                    .Select(actor => new ActorAssignment(
                                        actor.Name,
                                        [
                                            .. actor
                                                .Value.EnumerateArray()
                                                .Select(address => address.GetString() ?? "")
                                                .Select(address => names.GetValueOrDefault(address, address))
                                                .Distinct(),
                                        ]
                                    )),
                            ];
                        }
                        string id = Text(test, "id") ?? name;
                        RunTest attempt = new(
                            id,
                            name,
                            Text(test, "outcome") ?? "Failed",
                            test.TryGetProperty("durationMs", out JsonElement ms) && ms.ValueKind == JsonValueKind.Number
                                ? ms.GetDouble()
                                : 0,
                            Text(test, "error"),
                            folder is null ? null : $"{session}/{folder}",
                            actors,
                            test.TryGetProperty("intervened", out JsonElement taken) && taken.ValueKind == JsonValueKind.True,
                            test.TryGetProperty("attempt", out JsonElement number) && number.TryGetInt32(out int count) ? count : 1
                        );
                        if (attempts.TryGetValue((session, id), out int index))
                            found[index] = attempt;
                        else
                        {
                            attempts[(session, id)] = found.Count;
                            found.Add(attempt);
                        }
                    }
                }
                catch (Exception exception)
                    when (exception is JsonException or IOException or KeyNotFoundException or InvalidOperationException)
                {
                    // A report being written, or cut short: its tests show as pending until it is whole.
                }
            }
        }

        if (order.Kind == SuiteKinds.Program)
        {
            if (found.Count > 0)
                return found;
            TestInfo program = order.Tests.FirstOrDefault() ?? new TestInfo(order.Suite, order.Suite);
            string outcome = state switch
            {
                "Passed" => "Passed",
                "Failed" or "Interrupted" => "Failed",
                "Cancelled" => "NotRun",
                "Running" => "Running",
                _ => "Pending",
            };
            return [new RunTest(program.Id, program.Name, outcome)];
        }

        List<RunTest> tests = [];
        foreach (TestInfo chosen in order.Tests)
        {
            List<RunTest> mine = [.. found.Where(each => string.Equals(each.Id, chosen.Id, StringComparison.Ordinal))];
            if (mine.Count == 0)
                mine = [.. found.Where(each => each.Id == each.Name && string.Equals(each.Name, chosen.Name, StringComparison.Ordinal))];
            if (mine.Count > 0)
                tests.AddRange(mine);
            else
                tests.Add(
                    new RunTest(
                        chosen.Id,
                        chosen.Name,
                        finished ? "NotRun" : "Pending",
                        Error: finished ? "The run ended before it ran." : null
                    )
                );
        }
        return tests;
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>The computers' names by their hosts' addresses: <c>computers.json</c> of the run.</summary>
    private static Dictionary<string, string> Names(string runFolder)
    {
        string file = Path.Combine(runFolder, "computers.json");
        try
        {
            return File.Exists(file)
                ? JsonSerializer.Deserialize(File.ReadAllText(file), ServerJson.Default.DictionaryStringString) ?? []
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
