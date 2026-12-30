using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Unison.Machine;
using Unison.Protocol;

namespace Unison.Host;

/// <summary>
/// What the host does for its drivers (<see cref="IAutomationHost"/>), on its computer. A host's service is shared;
/// <see cref="ForConnection"/> gives each driver's connection its own view of it, which gives back what the connection
/// changed when the connection ends.
/// </summary>
internal sealed partial class HostService(HostSettings settings, IDesktop? desktop, bool forRun = false, Func<bool>? reserved = null, HostService? shared = null)
    : IAutomationHost,
        IDisposable
{
    private readonly HiddenDesktop _desktop = new();
    private readonly bool _connection = shared is not null;
    private readonly List<RunningApp> _launched = shared?._launched ?? [];

    /// <summary>The processes of the apps it launched, by id, for their exit codes; locked with <see cref="_launched"/>.</summary>
    private readonly Dictionary<int, Process> _processes = shared?._processes ?? [];
    private readonly NetworkFaults _faults = shared?._faults ?? new();
    private readonly Dictionary<string, NetworkFault> _ownFaults = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Process> _runProcesses = shared?._runProcesses ?? [];
    private volatile bool _ended;
    private readonly HostService? _owner = shared;

    /// <summary>The service of one driver's connection to this host: the same computer, its own record of the faults it puts on the network.</summary>
    public HostService ForConnection() => new(settings, desktop, forRun, reserved, this);

    /// <summary>
    /// Heals the faults this connection put on the network and which are still there (not replaced by another's of the
    /// same name): a driver that is gone cannot heal them, and a computer must not stay cut because a test failed.
    /// </summary>
    private void HealOwnFaults()
    {
        KeyValuePair<string, NetworkFault>[] mine;
        lock (_ownFaults)
        {
            mine = [.. _ownFaults];
            _ownFaults.Clear();
        }
        foreach (KeyValuePair<string, NetworkFault> own in mine)
        {
            if (_faults.Active.Any(active => ReferenceEquals(active, own.Value)) && _faults.Heal(own.Key))
                HostLog.Write($"Network fault {own.Key} healed: the connection that put it on has ended");
        }
    }

    private readonly List<string> _instances = [];

    public Task<string> CreateInstanceAsync(string app, string executable, CancellationToken cancellation = default)
    {
        CheckAvailable();
        string full = Path.GetFullPath(Known(app)!.Executable);
        string relative = executable.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        if (
            relative.Split(Path.DirectorySeparatorChar).Any(part => part is "" or "." or ".." || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            || !full.EndsWith(Path.DirectorySeparatorChar + relative, PathComparison)
        )
            throw new InvalidDataException("Invalid catalogue executable.");
        string source = full.Substring(0, full.Length - relative.Length);
        string marker = HostPath.ForIO(Path.Combine(source, ".unison-app"));
        if (!File.Exists(marker) || File.ReadAllText(marker) != executable)
            throw new InvalidDataException("The catalogue app is not a prepared application.");
        string root = Full("instances/" + Guid.NewGuid().ToString("N"));
        string sourcePath = HostPath.ForIO(source);
        string instancePath = HostPath.ForIO(root);
        if (instancePath.StartsWith(sourcePath, PathComparison))
            throw new InvalidDataException("Instance inside its source.");
        lock (_instances)
            _instances.Add(root);
        void Copy(string from, string to)
        {
            Directory.CreateDirectory(to);
            foreach (string entry in Directory.EnumerateFileSystemEntries(from))
            {
                cancellation.ThrowIfCancellationRequested();
                FileAttributes attributes = File.GetAttributes(entry);
                if (attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("Link in application.");
                string target = Path.Combine(to, Path.GetFileName(entry));
                if (attributes.HasFlag(FileAttributes.Directory))
                    Copy(entry, target);
                else
                {
                    File.Copy(entry, target);
                    File.SetAttributes(target, FileAttributes.Normal);
                }
            }
        }
        // Prefix both trees before traversal. Even a short directory may contain long children.
        Copy(sourcePath, instancePath);
        return Task.FromResult(root);
    }

    public Task<string> SetupCacheAsync(string name, string digest, string? upload, CancellationToken cancellation = default)
    {
        CheckAvailable();
        cancellation.ThrowIfCancellationRequested();
        if (Environment.GetEnvironmentVariable("UNISON_ALLOW_COMPUTER_SETUP") != "1")
            throw new UnauthorizedAccessException("Host setup requires UNISON_ALLOW_COMPUTER_SETUP=1.");
        if (name == "")
            return Task.FromResult("");
        if (
            name is "." or ".."
            || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || digest.Length != 64
            || !digest.All(Uri.IsHexDigit)
        )
            throw new InvalidDataException("Invalid setup dependency.");
        string destination = Full("setup/" + digest + "/" + name);
        string path = HostPath.ForIO(destination);
        bool Valid(string file)
        {
            if (!File.Exists(file))
                return false;
            using var hash = System.Security.Cryptography.SHA256.Create();
            using var input = File.OpenRead(file);
            return BitConverter.ToString(hash.ComputeHash(input)).Replace("-", "") == digest;
        }
        lock (_setupLock)
        {
            if (upload == null)
                return Task.FromResult(Valid(path) ? destination : "");
            string temp = HostPath.ForIO(Full("setup/" + Guid.ParseExact(upload, "N").ToString("N")));
            try
            {
                if (!Valid(temp))
                    throw new InvalidDataException("Damaged setup dependency: " + name);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (!Valid(path))
                {
                    File.Delete(path);
                    File.Move(temp, path);
                }
                return Task.FromResult(destination);
            }
            finally
            {
                File.Delete(temp);
            }
        }
    }

    private static readonly object _setupLock = new();

    /// <summary>Remove this connection's actor copies and restore its network changes.</summary>
    public void Dispose()
    {
        DisposeAppRecordings();
        _desktop.Dispose();
        lock (_instances)
        {
            foreach (string root in _instances)
            {
                try
                {
                    Directory.Delete(HostPath.ForIO(root), true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    HostLog.Write(e.Message);
                }
            }
            _instances.Clear();
        }
        if (_connection)
        {
            HealOwnFaults();
            return;
        }
        Process[] processes;
        lock (_runProcesses)
        {
            if (_ended)
                return;
            _ended = true;
            processes = [.. _runProcesses];
            _runProcesses.Clear();
        }
        foreach (Process process in processes)
        {
            using (process)
            {
                try
                {
                    if (!process.HasExited)
                        ProcessDiagnostics.KillTree(process.Id);
                }
                catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    HostLog.Write($"Could not stop a run process: {exception.Message}");
                }
            }
        }
        lock (_launched)
        {
            // After the run's own: some are the same processes.
            foreach (Process launched in _processes.Values)
                launched.Dispose();
            _processes.Clear();
        }
        _faults.Dispose();
    }

    private CatalogueApp? Known(string? name)
    {
        if (name is null)
            return null;
        IReadOnlyList<CatalogueApp> apps = AppsInCatalogue();
        return apps.FirstOrDefault(app => string.Equals(app.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException(
                $"This computer's catalogue has no app \"{name}\"; it has: {string.Join(", ", apps.Select(app => app.Name))}."
            );
    }

    private void CheckAvailable()
    {
        if (HostState.Paused)
            throw new InvalidOperationException(
                $"The host of {Environment.MachineName} is paused: it changes nothing until it is resumed."
            );
        if (_ended || _owner?._ended == true || reserved?.Invoke() == true)
            throw new InvalidOperationException("The host is reserved for an automation run or the run has ended.");
    }

    private (Process Process, string? Log) Start(
        string executable,
        IReadOnlyList<string> arguments,
        string? workingDirectory,
        IReadOnlyDictionary<string, string>? environment,
        bool elevated,
        string log,
        AppWindows windows,
        bool minimized = false
    )
    {
        lock (_runProcesses)
        {
            CheckAvailable();
            if (desktop is null && (elevated || windows == AppWindows.Headless))
                throw new PlatformNotSupportedException("This Host cannot launch elevated or hidden-desktop applications.");
            (Process process, string? output) = Programs.Start(
                executable,
                arguments,
                workingDirectory,
                environment,
                elevated,
                HostPath.ForIO(log),
                windows,
                minimized,
                _desktop
            );
            if (forRun)
                _runProcesses.Add(process);
            return (process, output is null ? null : log);
        }
    }

    public async Task<RunningProgram> StartProgramAsync(ProgramRequest request, CancellationToken cancellation = default)
    {
        CatalogueApp? known = Known(request.App);
        string executable = Path.GetFullPath(
            known?.Executable ?? request.Executable ?? throw new ArgumentException("Give an app of the catalogue or an executable.")
        );
        if (!File.Exists(HostPath.ForIO(executable)))
            throw new FileNotFoundException($"{executable} does not exist on {Environment.MachineName}.");
        string name = known?.Name ?? Path.GetFileNameWithoutExtension(executable);
        (Process process, string? log) = Start(
            executable,
            [.. known?.Arguments ?? [], .. request.Arguments ?? []],
            request.WorkingDirectory,
            request.Environment,
            request.Elevated,
            Path.Combine(settings.Files, "logs", $"{name}-{Guid.NewGuid():N}.log"),
            request.Windows,
            minimized: true
        );
        if (request.WaitForPort > 0)
        {
            try
            {
                await Programs
                    .WaitForPortAsync(
                        process,
                        executable,
                        request.WaitForPort,
                        TimeSpan.FromMilliseconds(request.TimeoutMs > 0 ? request.TimeoutMs : 60000),
                        cancellation
                    )
                    .ConfigureAwait(false);
            }
            catch
            {
                ProcessDiagnostics.KillTree(process.Id);
                throw;
            }
        }
        HostLog.Write($"Started {name} (process {process.Id}){(request.Elevated ? " as administrator" : "")}");
        return new RunningProgram(name, process.Id, executable, log);
    }

    public Task ApplyNetworkFaultAsync(NetworkFault fault, CancellationToken cancellation = default)
    {
        CheckAvailable();
        if (desktop is null)
            throw new PlatformNotSupportedException("Network faults require Windows.");
        string folder = fault.WinDivert is { Length: > 0 } given
            ? Directory.Exists(given)
                ? given
                : Path.GetDirectoryName(Known(given)!.Executable)!
            : settings.WinDivert ?? AppDomain.CurrentDomain.BaseDirectory;
        _faults.Apply(fault, folder, settings.Port);
        lock (_ownFaults)
            _ownFaults[fault.Name] = fault;
        HostLog.Write($"Network fault {fault.Name}: {fault.Effect} ({WinDivertFilter.For(fault, settings.Port)})");
        return Task.CompletedTask;
    }

    public Task HealNetworkAsync(string? name = null, CancellationToken cancellation = default)
    {
        lock (_ownFaults)
        {
            if (name is null)
                _ownFaults.Clear();
            else
                _ownFaults.Remove(name);
        }
        if (_faults.Heal(name))
            HostLog.Write(name is null ? "Network healed" : $"Network fault {name} healed");
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<NetworkFault>> NetworkFaultsAsync(CancellationToken cancellation = default) =>
        Task.FromResult(_faults.Active);

    public Task<HostInfo> HelloAsync(CancellationToken cancellation = default)
    {
        return Task.FromResult(
            new HostInfo(
                HostProtocol.Range,
                Environment.MachineName,
                Environment.UserName,
                MachineMonitor.System(),
                desktop?.Screens ?? [],
                Environment.ProcessorCount,
                MachineMonitor.TotalMemoryMB,
                DateTime.UtcNow.Ticks,
                (System.Reflection.Assembly.GetEntryAssembly() ?? typeof(HostService).Assembly).GetName().Version?.ToString() ?? "",
                settings.Files,
                Elevation.IsElevated,
                forRun ? DesktopSession : null,
                forRun ? HostExecutable : null
            )
            {
                SupportsDesktopControl = desktop is not null,
                SupportsAppVideo = desktop is IVideoPlatform { SupportsVideo: true },
            }
        );
    }

#if NETFRAMEWORK
    private static string? HostExecutable => System.Reflection.Assembly.GetEntryAssembly()?.Location;
#else
    private static string? HostExecutable => Environment.ProcessPath;
#endif

    private static int DesktopSession
    {
        get
        {
            using Process process = Process.GetCurrentProcess();
            return process.SessionId;
        }
    }

    private IReadOnlyList<CatalogueApp> AppsInCatalogue() => forRun ? settings.Catalogue : settings.Apps();

    public Task<IReadOnlyList<CatalogueApp>> CatalogueAsync(CancellationToken cancellation = default) => Task.FromResult(AppsInCatalogue());

    public async Task<RunningApp> LaunchAsync(LaunchRequest request, CancellationToken cancellation = default)
    {
        CatalogueApp? known = Known(request.App);
        string executable = Path.GetFullPath(
            known?.Executable ?? request.Executable ?? throw new ArgumentException("Give an app of the catalogue or an executable.")
        );
        if (!File.Exists(HostPath.ForIO(executable)))
            throw new FileNotFoundException($"{executable} does not exist on {Environment.MachineName}.");
        string portFile = Path.Combine(Path.GetTempPath(), $"unison-{Guid.NewGuid():N}.port");
        (Process process, string? log) = Start(
            executable,
            [
                .. known?.Arguments ?? [],
                .. request.Arguments ?? [],
                ProtocolInfo.PortOption,
                "0",
                ProtocolInfo.PortFileOption,
                portFile,
                ProtocolInfo.WindowsOption,
                request.Windows.ToString(),
            ],
            request.WorkingDirectory,
            Programs.AutomatedEnvironment(request.Environment, request.Windows, request.Elevated),
            request.Elevated,
            Path.Combine(settings.Files, "logs", $"{Path.GetFileNameWithoutExtension(executable)}-{Guid.NewGuid():N}.log"),
            request.Windows
        );
        Stopwatch clock = Stopwatch.StartNew();
        TimeSpan timeout = TimeSpan.FromMilliseconds(request.TimeoutMs > 0 ? request.TimeoutMs : 60000);
        try
        {
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                if (process.HasExited)
                    throw new InvalidOperationException(
                        $"{Path.GetFileName(executable)} exited with code {process.ExitCode} before its endpoint started."
                    );
                if (
                    File.Exists(portFile)
                    && int.TryParse(ReadText(portFile), NumberStyles.None, CultureInfo.InvariantCulture, out int port)
                    && port > 0
                )
                {
                    RunningApp running = new(
                        known?.Name ?? Path.GetFileNameWithoutExtension(executable),
                        process.Id,
                        port,
                        executable,
                        true,
                        log
                    );
                    lock (_launched)
                    {
                        _launched.Add(running);
                        _processes[process.Id] = process;
                    }
                    if (desktop is IVideoPlatform { SupportsVideo: true } video)
                        video.PrewarmVideo();
                    HostLog.Write(
                        $"Launched {running.App} (process {running.ProcessId}, port {running.Port}){(request.Elevated ? " as administrator" : "")}"
                    );
                    return running;
                }
                if (clock.Elapsed > timeout)
                {
                    throw new TimeoutException(
                        $"{Path.GetFileName(executable)} did not start its endpoint within {timeout.TotalSeconds:0} s."
                    );
                }
                await Task.Delay(100, cancellation).ConfigureAwait(false);
            }
        }
        catch
        {
            if (!process.HasExited)
                ProcessDiagnostics.KillTree(process.Id);
            throw;
        }
        finally
        {
            try
            {
                File.Delete(portFile);
            }
            catch (IOException)
            {
                // Left in the temporary folder.
            }
        }
    }

    private static string ReadText(string path)
    {
        try
        {
            return File.ReadAllText(path, Encoding.ASCII).Trim();
        }
        catch (IOException)
        {
            return "";
        }
    }

    public Task<IReadOnlyList<RunningApp>> AppsAsync(CancellationToken cancellation = default)
    {
        HashSet<int> launched;
        lock (_launched)
            launched = [.. _launched.Select(app => app.ProcessId)];
        var apps = EndpointRegistry.Running().Select(app => app with { Launched = launched.Contains(app.ProcessId) }).ToArray();
        if (apps.Any(app => app.Launched) && desktop is IVideoPlatform { SupportsVideo: true } video)
            video.PrewarmVideo();
        return Task.FromResult<IReadOnlyList<RunningApp>>(apps);
    }

    public async Task<bool> WaitForExitAsync(int processId, int timeoutMs, CancellationToken cancellation = default)
    {
        Stopwatch clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < timeoutMs)
        {
            if (!ProcessState.IsRunning(processId))
                return true;
            await Task.Delay(100, cancellation).ConfigureAwait(false);
        }
        return !ProcessState.IsRunning(processId);
    }

    public Task<int?> ExitCodeAsync(int processId, CancellationToken cancellation = default)
    {
        Process? process;
        lock (_launched)
            _processes.TryGetValue(processId, out process);
        try
        {
            return Task.FromResult<int?>(process is { HasExited: true } ? process.ExitCode : null);
        }
        catch (InvalidOperationException)
        {
            // Started in a way that keeps no handle to it.
            return Task.FromResult<int?>(null);
        }
    }

    public Task KillAsync(int processId, CancellationToken cancellation = default)
    {
        CheckAvailable();
        ProcessDiagnostics.KillTree(processId);
        HostLog.Write($"Killed process {processId} and those it started");
        return Task.CompletedTask;
    }

    private static StringComparison PathComparison =>
        Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private string Full(string path)
    {
        if (Path.IsPathRooted(path))
            return Path.GetFullPath(path);
        string root = Path.GetFullPath(settings.Files);
        string full = Path.GetFullPath(Path.Combine(root, path));
        // The folder may be given with a separator at its end, or be a drive's root.
        string folder = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (
            !full.Equals(root, PathComparison)
            && !full.Equals(folder, PathComparison)
            && !full.StartsWith(folder + Path.DirectorySeparatorChar, PathComparison)
        )
            throw new UnauthorizedAccessException($"Relative path escapes the host files folder: {path}");
        return full;
    }

    public async Task WriteFilePartAsync(string path, long offset, byte[] part, CancellationToken cancellation = default)
    {
        CheckAvailable();
        string full = HostPath.ForIO(Full(path));
        if (offset == 0)
        {
            if (Path.GetDirectoryName(full) is { } folder)
                Directory.CreateDirectory(folder);
            HostLog.Write($"Writing {full}");
        }
        using FileStream file = new(full, offset == 0 ? FileMode.Create : FileMode.Open, FileAccess.Write, FileShare.Read);
        file.Position = offset;
        await file.WriteAsync(part, 0, part.Length, cancellation).ConfigureAwait(false);
    }

    public Task CopyFileAsync(string source, string destination, bool overwrite, CancellationToken cancellation = default)
    {
        CheckAvailable();
        string from = HostPath.ForIO(Full(source));
        string to = HostPath.ForIO(Full(destination));
        HostLog.Write($"Copying {from} to {to}");
        return Task.Run(() => File.Copy(from, to, overwrite), cancellation);
    }

    public Task<IReadOnlyList<HostFile>> FilesAsync(string folder, string pattern = "*", CancellationToken cancellation = default)
    {
        string full = Full(folder);
        string directory = HostPath.ForIO(full);
        if (!Directory.Exists(directory))
            return Task.FromResult<IReadOnlyList<HostFile>>([]);
        return Task.FromResult<IReadOnlyList<HostFile>>([
            .. new DirectoryInfo(directory)
                .GetFiles(pattern)
                .Select(file => new HostFile(Path.Combine(full, file.Name), file.Length, file.LastWriteTimeUtc)),
        ]);
    }

    private readonly MachineMonitor _monitor = shared?._monitor ?? new();

    public Task<MachineSample> SampleAsync(CancellationToken cancellation = default) => Task.FromResult(_monitor.Sample());

    public Task<byte[]> ScreenshotAsync(CancellationToken cancellation = default)
    {
        return Desktop.ScreenshotAsync();
    }

    private IDesktop Desktop => desktop ?? throw new PlatformNotSupportedException("This Host does not provide desktop services.");

    /// <summary>The recordings read lately, shared by every driver's connection, closed after a minute unused.</summary>
    private static readonly Dictionary<string, (ScreenRecording Recording, DateTime Used)> OpenRecordings = new(
        StringComparer.OrdinalIgnoreCase
    );

    public Task<ScreenMoment> RecordingMomentAsync(string path, long shownTicks, long ticks, CancellationToken cancellation = default)
    {
        string full = Full(path);
        ScreenRecording recording;
        lock (OpenRecordings)
        {
            foreach (
                string unused in OpenRecordings
                    .Where(each => DateTime.UtcNow - each.Value.Used > TimeSpan.FromMinutes(1))
                    .Select(each => each.Key)
                    .ToList()
            )
            {
                OpenRecordings[unused].Recording.Dispose();
                OpenRecordings.Remove(unused);
            }
            recording = OpenRecordings.TryGetValue(full, out (ScreenRecording Recording, DateTime Used) open)
                ? open.Recording
                : new ScreenRecording(full);
            OpenRecordings[full] = (recording, DateTime.UtcNow);
            // Keep the handle alive until this read finishes, even during final transfer and cleanup.
            recording.Refresh();
            return Task.FromResult(recording.Since(shownTicks, ticks));
        }
    }

    public Task<byte[]> ReadFilePartAsync(string path, long offset, int count, CancellationToken cancellation = default)
    {
        using FileStream file = new(HostPath.ForIO(Full(path)), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        file.Position = Math.Min(offset, file.Length);
        byte[] part = new byte[Math.Min(Math.Max(0, count), 4 * 1024 * 1024)];
        int filled = 0;
        while (filled < part.Length)
        {
            int read = file.Read(part, filled, part.Length - filled);
            if (read == 0)
                break;
            filled += read;
        }
        if (filled < part.Length)
            Array.Resize(ref part, filled);
        return Task.FromResult(part);
    }

    public Task<string> StacksAsync(int processId, CancellationToken cancellation = default) =>
        Task.Run(() => ProcessDiagnostics.Stacks(processId), cancellation);

    public Task<string?> DumpAsync(int processId, string path, CancellationToken cancellation = default)
    {
        CheckAvailable();
        return Task.Run(() => ProcessDiagnostics.Dump(processId, Full(path)), cancellation);
    }

    public Task<DebuggerInfo> StartDebuggerAsync(CancellationToken cancellation = default)
    {
        CheckAvailable();
        return Task.FromResult(Desktop.StartDebugger());
    }
}
