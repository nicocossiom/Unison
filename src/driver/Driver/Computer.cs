using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Unison.Machine;
using Unison.Protocol;
using StreamJsonRpc;

namespace Unison.Driver;

/// <summary>
/// A computer whose apps a session drives: this one (<see cref="AutomationSession.ThisComputer"/>), reached directly,
/// or another, reached through its host (<see cref="AutomationSession.ConnectAsync"/>): the same calls on both.
/// </summary>
public sealed class Computer : IAsyncDisposable
{
    internal HiddenDesktop HeadlessDesktop { get; } = new();
    private readonly AutomationSession _session;
    private readonly string? _address;
    private readonly int _port;
    private readonly string? _key;
    private string? _fingerprint;
    private readonly Func<CancellationToken, Task<(Stream Stream, IDisposable Connection)>>? _open;
    private IDisposable? _client;
    private JsonRpc? _rpc;

    internal Computer(AutomationSession session)
    {
        _session = session;
        Name = Environment.MachineName;
        AppWindows = session.Options.AppWindowsOf(null);
    }

    private Computer(
        AutomationSession session,
        string address,
        int port,
        string? key,
        string? fingerprint,
        Func<CancellationToken, Task<(Stream Stream, IDisposable Connection)>>? open
    )
    {
        _open = open;
        _session = session;
        _address = address;
        _port = port;
        _key = key;
        _fingerprint = fingerprint;
        Name = address;
    }

    /// <summary>Its name (its host's answer for another computer).</summary>
    public string Name { get; private set; }

    /// <summary>
    /// How the apps launched on it from now on are shown: behind the window in front without taking the keyboard
    /// (<see cref="AppWindows.Background"/>, unless <see cref="SessionOptions.AppWindows"/> says otherwise), or as Windows
    /// starts any app.
    /// </summary>
    public AppWindows AppWindows { get; set; }

    /// <summary>Whether it is the computer the session runs on, reached without a host.</summary>
    public bool IsThisComputer => _address is null;

    /// <summary>
    /// The fingerprint of its host's certificate: the one given to connect, or else the one its first connection showed,
    /// which its later connections must show too. Null for this computer.
    /// </summary>
    public string? Fingerprint => _fingerprint;

    /// <summary>What its host says about it; null for this computer.</summary>
    public HostInfo? Info { get; private set; }

    /// <summary>How far its clock is ahead of this one's (half the call's round trip taken as the way there).</summary>
    public TimeSpan ClockOffset { get; private set; }

    /// <summary>Its host's service, for another computer.</summary>
    internal IAutomationHost? Host { get; private set; }

    internal static async Task<Computer> ConnectAsync(
        AutomationSession session,
        string address,
        string? key,
        string? fingerprint,
        CancellationToken cancellation,
        Func<CancellationToken, Task<(Stream Stream, IDisposable Connection)>>? open = null,
        string request = "RPC"
    )
    {
        (string name, int port) = Split(address);
        // A host with a key wants it from the drivers of its own computer too: found where the host keeps its settings.
        string? keyProblem = null;
        if (string.IsNullOrEmpty(key) && open is null && IsLoopback(name))
            key = HostProtocol.LocalKey(port, out keyProblem);
        Computer computer = new(session, name, port, key, fingerprint, open)
        {
            AppWindows = session.Options.AppWindowsOf(address),
            _keyProblem = keyProblem,
        };
        (Stream stream, IDisposable client) = await computer.HandshakeAsync(request, cancellation).ConfigureAwait(false);
        computer._client = client;
        try
        {
            SystemTextJsonFormatter formatter = Rpc.Formatter(MachineJson.Default);
            computer._rpc = new JsonRpc(new HeaderDelimitedMessageHandler(stream, stream, formatter));
            computer.Host = Rpc.Proxy<IAutomationHost>(
                computer._rpc,
                new JsonRpcProxyOptions
                {
                    MethodNameTransform = CommonMethodNameTransforms.Prepend(ProtocolInfo.Prefix(HostProtocol.Service)),
                }
            );
            computer._rpc.StartListening();
            Stopwatch trip = Stopwatch.StartNew();
            DateTime asked = DateTime.UtcNow;
            computer.Info = await computer.Host.HelloAsync(cancellation).ConfigureAwait(false);
            computer.ClockOffset =
                new DateTime(computer.Info.UtcTicks, DateTimeKind.Utc) - (asked + TimeSpan.FromTicks(trip.Elapsed.Ticks / 2));
            computer.Name = computer.Info.Computer;
            session.Record(
                null,
                DateTimeOffset.Now,
                TimelineKind.Note,
                $"Connected to {computer.Name} ({computer.Info.Os}, {computer.Info.User}, {string.Join(", ", computer.Info.Screens)}; clock {computer.ClockOffset.TotalMilliseconds:+0;-0} ms)",
                trip.Elapsed,
                null
            );
            return computer;
        }
        catch
        {
            await computer.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal ILocalHostRun LocalRun() =>
        Rpc.Proxy<ILocalHostRun>(
            _rpc ?? throw new InvalidOperationException("The host is disconnected."),
            new JsonRpcProxyOptions
            {
                MethodNameTransform = CommonMethodNameTransforms.Prepend(ProtocolInfo.Prefix(HostProtocol.LocalRunService)),
            }
        );

    private string? _keyProblem;

    private static bool IsLoopback(string name) =>
        name.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || (System.Net.IPAddress.TryParse(name, out System.Net.IPAddress? ip) && System.Net.IPAddress.IsLoopback(ip));

    private static (string Name, int Port) Split(string address)
    {
        int colon = address.LastIndexOf(':');
        return colon > 0 && int.TryParse(address.Substring(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int port)
            ? (address.Substring(0, colon), port)
            : (address, HostProtocol.DefaultPort);
    }

    /// <summary>Refuses a host whose protocol numbers do not meet this driver's, naming the side to update.</summary>
    private void CheckHostProtocol(ProtocolRange theirs)
    {
        if (
            HostProtocol.Range.Mismatch(
                theirs,
                $"The host of {_address}",
                "the Unison Host on that computer",
                "the program that drives it (its Unison.Testing package)"
            ) is
            { } mismatch
        )
            throw new AutomationFailedException(ErrorCodes.BadArgument, mismatch);
    }

    /// <summary>
    /// A new connection to the host, through its handshake: its service (<c>RPC</c>) or a relay (<c>RELAY port</c>). The
    /// connection and the handshake together take at most <see cref="SessionOptions.ConnectTimeout"/>: when it runs out
    /// (or <paramref name="cancellation"/> is cancelled) the connection is closed, which also ends reads that .NET
    /// Framework's TLS stream does not let a token end.
    /// </summary>
    internal async Task<(Stream Stream, IDisposable Client)> HandshakeAsync(string request, CancellationToken cancellation)
    {
        using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(_session.Options.ConnectTimeout);
        IDisposable? client = null;
        try
        {
            // Directly, or through whatever carries the bytes (a server's relay): the TLS below is with the host either way.
            Stream carried;
            if (_open is { } open)
                (carried, client) = await open(limit.Token).ConfigureAwait(false);
            else
            {
                TcpClient dialled = await TcpKeepAlive.ConnectAsync(_address!, _port, limit.Token).ConfigureAwait(false);
                (carried, client) = (dialled.GetStream(), dialled);
            }
            string seen = "";
            SslStream stream = new(
                carried,
                false,
                (_, certificate, _, _) =>
                {
                    if (certificate is null)
                        return false;
                    seen = HostProtocol.Fingerprint(certificate.GetRawCertData());
                    return _fingerprint is null || HostProtocol.Same(seen, _fingerprint.ToLowerInvariant());
                }
            );
            using (limit.Token.Register(client.Dispose))
            {
                try
                {
                    await stream.AuthenticateAsClientAsync(_address!, null, SslProtocols.Tls12, false).ConfigureAwait(false);
                }
                catch (AuthenticationException exception)
                {
                    throw new AutomationFailedException(
                        ErrorCodes.NotReady,
                        _fingerprint is null
                            ? $"No secure connection to {_address}: {exception.Message}"
                            : $"The host of {_address} does not have the certificate expected."
                    );
                }
                string[] greeting = (await HostProtocol.ReadLineAsync(stream, limit.Token).ConfigureAwait(false)).Split(' ');
                if (
                    greeting.Length != 3
                    || greeting[0] != HostProtocol.Greeting
                    || !int.TryParse(greeting[1], NumberStyles.None, CultureInfo.InvariantCulture, out int current)
                )
                    throw new AutomationFailedException(ErrorCodes.BadArgument, $"{_address}:{_port} is not an automation host.");
                // The greeting has the host's current protocol, its answer below the minimum it needs.
                CheckHostProtocol(new ProtocolRange(current, 0));
                await HostProtocol
                    .WriteLineAsync(stream, $"{request} {HostProtocol.Proof(_key, greeting[2], seen)}", limit.Token)
                    .ConfigureAwait(false);
                string answer = await HostProtocol.ReadLineAsync(stream, limit.Token).ConfigureAwait(false);
                string[] said = answer.Split(' ');
                if (said[0] != "OK")
                    throw new AutomationFailedException(
                        ErrorCodes.NotReady,
                        $"The host of {_address} refused: {answer.Substring(Math.Min(3, answer.Length))}."
                            + (string.IsNullOrEmpty(_key) && _keyProblem is not null ? $" Its key was looked for, but {_keyProblem}." : "")
                    );
                if (
                    !string.IsNullOrEmpty(_key)
                    && (said.Length < 2 || !HostProtocol.Same(said[1], HostProtocol.HostProof(_key, greeting[2], seen)))
                )
                    throw new AutomationFailedException(ErrorCodes.NotReady, $"The host of {_address} does not know the key.");
                // A host that says no minimum takes any driver.
                CheckHostProtocol(
                    new ProtocolRange(
                        current,
                        said.Length > 2 && int.TryParse(said[2], NumberStyles.None, CultureInfo.InvariantCulture, out int minimum)
                            ? minimum
                            : 0
                    )
                );
                _fingerprint ??= seen;
            }
            return (stream, client);
        }
        catch (Exception exception)
        {
            client?.Dispose();
            cancellation.ThrowIfCancellationRequested();
            if (limit.IsCancellationRequested && exception is not AutomationFailedException)
                throw new AutomationFailedException(
                    ErrorCodes.Timeout,
                    $"The host of {_address} did not answer within {_session.Options.ConnectTimeout.TotalSeconds:0} s.",
                    exception
                );
            throw;
        }
    }

    /// <summary>A connection to an endpoint on this computer: directly here, through the host's relay on another.</summary>
    internal async Task<(Stream Stream, IDisposable Connection)> OpenAsync(int port, CancellationToken cancellation)
    {
        if (IsThisComputer)
        {
            TcpClient client = await TcpKeepAlive.ConnectAsync("127.0.0.1", port, cancellation).ConfigureAwait(false);
            return (client.GetStream(), client);
        }
        (Stream stream, IDisposable relay) = await HandshakeAsync($"RELAY {port.ToString(CultureInfo.InvariantCulture)}", cancellation)
            .ConfigureAwait(false);
        return (stream, relay);
    }

    private IAutomationHost RequireHost(string what) =>
        Host
        ?? throw new InvalidOperationException($"{what} needs the computer's host: connect to it with AutomationSession.ConnectAsync.");

    // ---- Apps -------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Starts an app with its automation endpoint on a free port and connects to it once it answers. The app must start
    /// its endpoint with <c>AutomationEndpoint.Start</c>. Its environment switches endpoints on
    /// (<see cref="ProtocolInfo.EnabledVariable"/>), so the programs it starts have one too:
    /// <see cref="AutomatedApp.WaitForStartedAppAsync"/> finds them.
    /// </summary>
    /// <param name="executable">
    /// The app's executable (a path on that computer), or the name of an app: on a computer with a host, one of its host's
    /// catalogue; on the computer the program runs on, one the program's <c>UnisonApp</c> items name.
    /// </param>
    /// <param name="options">How to start it; none for its defaults.</param>
    /// <param name="cancellation">Stops waiting.</param>
    public async Task<AutomatedApp> LaunchAsync(string executable, LaunchOptions? options = null, CancellationToken cancellation = default)
    {
        options ??= new LaunchOptions();
        IReadOnlyList<string>? arguments = options.Arguments;
        string? workingDirectory = options.WorkingDirectory;
        IReadOnlyDictionary<string, string>? environment = options.Environment;
        string? name = options.Name;
        bool elevated = options.Elevated;
        if (Host is { } host)
        {
            bool fromCatalogue = IsAppName(executable);
            RunningApp running = await host.LaunchAsync(
                    new LaunchRequest(
                        fromCatalogue ? executable : null,
                        fromCatalogue ? null : executable,
                        arguments?.ToList(),
                        workingDirectory,
                        environment,
                        (int)_session.Options.LaunchTimeout.TotalMilliseconds,
                        elevated,
                        AppWindows
                    ),
                    cancellation
                )
                .ConfigureAwait(false);
            try
            {
                AutomatedApp remote = await AutomatedApp
                    .ConnectAsync(_session, this, running.Port, null, true, true, name, cancellation)
                    .ConfigureAwait(false);
                _session.Add(remote);
                if (running.LogFile is { } log)
                {
                    lock (_remoteLogs)
                        _remoteLogs.Add((remote.Name, running.ProcessId, log));
                }
                return remote;
            }
            catch
            {
                await host.KillAsync(running.ProcessId, CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }

        if (PreparedSuite.Current.Value is { } suite && suite.Find(executable) is { } prepared)
            workingDirectory ??= PreparedSuite.Inside(suite.Folder(prepared.Name), prepared.WorkingDirectory);
        string full = Path.GetFullPath(IsAppName(executable) ? ResolveAppName(executable) : executable);
        if (!File.Exists(full))
            throw new FileNotFoundException("The app to launch does not exist.", full);
        string portFile = Path.Combine(Path.GetTempPath(), $"unison-{Guid.NewGuid():N}.port");
        List<string> all =
        [
            .. arguments ?? [],
            ProtocolInfo.PortOption,
            "0",
            ProtocolInfo.PortFileOption,
            portFile,
            ProtocolInfo.WindowsOption,
            AppWindows.ToString(),
        ];
        IReadOnlyDictionary<string, string>? automated = Programs.AutomatedEnvironment(environment, AppWindows, elevated);
        // Windows gives an app it elevates neither an environment nor a console to read.
        AppOutput? output = _session.Options.KeepAppOutput && !(elevated && !Elevation.IsElevated) ? new AppOutput() : null;
        Process process =
            elevated && !Elevation.IsElevated
                ? Programs.Start(full, all, workingDirectory, automated, true, null, AppWindows, false, HeadlessDesktop).Process
                : Programs.Launch(
                    full,
                    Programs.CommandLine(all),
                    workingDirectory ?? Path.GetDirectoryName(full)!,
                    automated,
                    AppWindows,
                    output is null ? null : output.Write,
                    minimized: false,
                    desktop: HeadlessDesktop
                );
        if (output is not null)
            KeepOutput(process, Path.GetFileNameWithoutExtension(full), output);
        try
        {
            int port = await WaitForPortAsync(process, full, portFile, cancellation).ConfigureAwait(false);
            AutomatedApp app = await AutomatedApp
                .ConnectAsync(_session, this, port, process, true, true, name, cancellation)
                .ConfigureAwait(false);
            _session.Add(app);
            return app;
        }
        catch
        {
            if (!process.HasExited)
                ProcessDiagnostics.KillTree(process.Id);
            await CloseOutputAsync(process.Id).ConfigureAwait(false);
            process.Dispose();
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

    private static bool IsAppName(string executable) =>
        executable.IndexOfAny(['\\', '/', ':']) < 0 && !executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

    public static string AppExecutable(string name) => ResolveAppName(name);

    private static string ResolveAppName(string name)
    {
        PreparedSuite? suite = PreparedSuite.Current.Value;
        if (suite?.Find(name) is not { } app)
            throw new InvalidOperationException($"There is no prepared app named '{name}'.");
        return PreparedSuite.Inside(suite.Folder(app.Name), app.Executable);
    }

    internal List<TemporaryFolder> Instances { get; } = [];

    private readonly Dictionary<int, AppOutput> _outputs = [];

    /// <summary>What a launched app writes to its console, into the session's results folder as it comes.</summary>
    private void KeepOutput(Process process, string name, AppOutput output)
    {
        string path = Path.Combine(_session.ResultsFolder, "apps", $"{name}-{process.Id}.log");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        output.Open(new StreamWriter(path, append: true, new System.Text.UTF8Encoding(false)) { AutoFlush = true });
        lock (_outputs)
            _outputs[process.Id] = output;
    }

    /// <summary>
    /// Closes an app's console log once it has ended: when its output ends, or after a moment, since a process it started
    /// may hold its console open longer.
    /// </summary>
    internal async Task CloseOutputAsync(int processId)
    {
        AppOutput? output;
        lock (_outputs)
        {
            if (_outputs.TryGetValue(processId, out output))
                _outputs.Remove(processId);
        }
        if (output is null)
            return;
        await Task.WhenAny(output.Ended, Task.Delay(3000)).ConfigureAwait(false);
        output.Close();
    }

    /// <summary>
    /// A launched app's console log: its output and its errors, until they end or it is closed. Lines that come before
    /// its file is opened (named by the process, known once started) wait for it.
    /// </summary>
    private sealed class AppOutput
    {
        private readonly TaskCompletionSource<bool> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<string> _early = [];
        private StreamWriter? _log;
        private bool _over;
        private bool _closed;

        public Task Ended => _ended.Task;

        public void Open(StreamWriter log)
        {
            lock (this)
            {
                _log = log;
                foreach (string line in _early)
                    log.WriteLine(line);
                _early.Clear();
                if (_over)
                    Close();
            }
        }

        public void Write(string? line)
        {
            lock (this)
            {
                if (_closed)
                    return;
                if (line is null)
                {
                    _over = true;
                    if (_log is not null)
                        Close();
                    _ended.TrySetResult(true);
                }
                else if (_log is null)
                    _early.Add(line);
                else
                    _log.WriteLine(line);
            }
        }

        public void Close()
        {
            lock (this)
            {
                if (_closed)
                    return;
                _closed = true;
                _log?.Dispose();
            }
        }
    }

    /// <summary>Connects to an app already running with its endpoint on this port; disposing it only disconnects.</summary>
    public Task<AutomatedApp> AttachAsync(int port, string? name = null, CancellationToken cancellation = default) =>
        AttachAsync(port, name, false, cancellation);

    /// <summary>Connects to one of <see cref="AppsAsync"/>'s apps; disposing it only disconnects.</summary>
    public Task<AutomatedApp> AttachAsync(RunningApp app, string? name = null, CancellationToken cancellation = default) =>
        AttachAsync(
            app.Port,
            name,
            _session.Apps.Any(parent => parent.Computer == this && parent.ProcessId == app.ParentProcessId),
            cancellation
        );

    /// <summary>An app one of the session's apps started is new to the session: all it kept is recorded.</summary>
    private async Task<AutomatedApp> AttachAsync(int port, string? name, bool startedInSession, CancellationToken cancellation)
    {
        AutomatedApp app = await AutomatedApp
            .ConnectAsync(_session, this, port, null, false, startedInSession, name, cancellation)
            .ConfigureAwait(false);
        _session.Add(app);
        return app;
    }

    /// <summary>The apps running on it with an endpoint, whoever started them; only those of an app's name when given.</summary>
    public async Task<IReadOnlyList<RunningApp>> AppsAsync(string? app = null, CancellationToken cancellation = default)
    {
        IReadOnlyList<RunningApp> all = Host is { } host
            ? await host.AppsAsync(cancellation).ConfigureAwait(false)
            : EndpointRegistry.Running();
        return app is null ? all : [.. all.Where(each => string.Equals(each.App, app, StringComparison.OrdinalIgnoreCase))];
    }

    // ---- Programs without an endpoint, network faults -----------------------------------------------------------------

    /// <summary>
    /// Starts a program that has no automation endpoint, such as a proxy or a tool a test drives over its own port, and
    /// answers once it runs, or once it listens on <paramref name="waitForPort"/>. Disposing it stops it.
    /// </summary>
    /// <param name="executable">
    /// The program (a path on that computer); on another computer also the name of an app of its host's catalogue.
    /// </param>
    /// <param name="arguments">Its arguments.</param>
    /// <param name="workingDirectory">Where it runs; the executable's folder when null.</param>
    /// <param name="environment">Environment variables set for it.</param>
    /// <param name="elevated">Whether it runs as administrator, as for <see cref="LaunchAsync"/>.</param>
    /// <param name="waitForPort">A TCP port of that computer to wait for it to listen on; 0 not to wait.</param>
    /// <param name="cancellation">Stops waiting.</param>
    public async Task<HelperProgram> StartProgramAsync(
        string executable,
        IEnumerable<string>? arguments = null,
        string? workingDirectory = null,
        IReadOnlyDictionary<string, string>? environment = null,
        bool elevated = false,
        int waitForPort = 0,
        CancellationToken cancellation = default
    )
    {
        if (Host is { } host)
        {
            bool fromCatalogue =
                executable.IndexOfAny(['\\', '/', ':']) < 0 && !executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
            RunningProgram running = await host.StartProgramAsync(
                    new ProgramRequest(
                        fromCatalogue ? executable : null,
                        fromCatalogue ? null : executable,
                        arguments?.ToList(),
                        workingDirectory,
                        environment,
                        elevated,
                        waitForPort,
                        (int)_session.Options.LaunchTimeout.TotalMilliseconds,
                        AppWindows
                    ),
                    cancellation
                )
                .ConfigureAwait(false);
            _session.Note($"{Name}: started {running.Name} (process {running.ProcessId})");
            return new HelperProgram(this, running);
        }
        string full = Path.GetFullPath(executable);
        if (!File.Exists(full))
            throw new FileNotFoundException("The program to start does not exist.", full);
        string name = Path.GetFileNameWithoutExtension(full);
        string? log = _session.Options.KeepAppOutput
            ? Path.Combine(_session.ResultsFolder, "apps", $"{name}-{Guid.NewGuid():N}.log")
            : null;
        (Process process, string? kept) = Programs.Start(
            full,
            arguments ?? [],
            workingDirectory,
            environment,
            elevated,
            log,
            AppWindows,
            minimized: true,
            desktop: HeadlessDesktop
        );
        try
        {
            if (waitForPort > 0)
                await Programs
                    .WaitForPortAsync(process, full, waitForPort, _session.Options.LaunchTimeout, cancellation)
                    .ConfigureAwait(false);
        }
        catch
        {
            ProcessDiagnostics.KillTree(process.Id);
            throw;
        }
        _session.Note($"{Name}: started {name} (process {process.Id})");
        return new HelperProgram(this, new RunningProgram(name, process.Id, full, kept));
    }

    internal Task StopProgramAsync(int processId, CancellationToken cancellation) =>
        Host is { } host ? host.KillAsync(processId, cancellation) : Task.Run(() => ProcessDiagnostics.KillTree(processId), cancellation);

    internal Task<bool> WaitForProgramAsync(int processId, TimeSpan timeout, CancellationToken cancellation) =>
        Host is { } host
            ? host.WaitForExitAsync(processId, (int)timeout.TotalMilliseconds, cancellation)
            : WaitWithoutHostAsync(processId, timeout, cancellation);

    private static async Task<bool> WaitWithoutHostAsync(int processId, TimeSpan timeout, CancellationToken cancellation)
    {
        Stopwatch clock = Stopwatch.StartNew();
        while (ProcessState.IsRunning(processId))
        {
            if (clock.Elapsed > timeout)
                return false;
            await Task.Delay(100, cancellation).ConfigureAwait(false);
        }
        return true;
    }

    /// <summary>The faults put on the traffic of the computer this process runs on, when it is reached without a host.</summary>
    private static readonly NetworkFaults OwnFaults = new();

    /// <summary>The names of the faults this computer object put on this computer's own traffic: healed when the session ends.</summary>
    private readonly HashSet<string> _ownFaultNames = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Puts a fault on its network traffic, in place of one of the same name, until healed: the traffic matched (by
    /// ports, addresses, direction, transport) is cut, lost, delayed or held to a bandwidth. Needs WinDivert on that
    /// computer and its host (or, without one, this process) running as administrator; the host's own port is spared.
    /// </summary>
    public async Task ApplyNetworkFaultAsync(NetworkFault fault, CancellationToken cancellation = default)
    {
        if (Host is { } host)
            await host.ApplyNetworkFaultAsync(fault, cancellation).ConfigureAwait(false);
        else
        {
            OwnFaults.Apply(fault, fault.WinDivert ?? AppDomain.CurrentDomain.BaseDirectory, 0);
            lock (_ownFaultNames)
                _ownFaultNames.Add(fault.Name);
        }
        _session.Note($"{Name}: network fault {fault.Name}, {fault.Effect}");
    }

    /// <summary>Cuts its traffic on some ports (all of it when none are given), as a pulled cable would, until healed.</summary>
    public Task CutNetworkAsync(params int[] ports) =>
        ApplyNetworkFaultAsync(new NetworkFault("cut", Ports: ports.Length > 0 ? ports : null, Cut: true));

    /// <summary>Removes a fault from its traffic by name, or every fault when null.</summary>
    public async Task HealNetworkAsync(string? name = null, CancellationToken cancellation = default)
    {
        if (Host is { } host)
            await host.HealNetworkAsync(name, cancellation).ConfigureAwait(false);
        else
        {
            OwnFaults.Heal(name);
            lock (_ownFaultNames)
            {
                if (name is null)
                    _ownFaultNames.Clear();
                else
                    _ownFaultNames.Remove(name);
            }
        }
        _session.Note(name is null ? $"{Name}: network healed" : $"{Name}: network fault {name} healed");
    }

    /// <summary>Heals the faults the session put on this computer's own traffic (reached without a host), so that later tests of the process do not meet them.</summary>
    internal Task HealAppliedFaultsAsync()
    {
        string[] names;
        lock (_ownFaultNames)
        {
            names = [.. _ownFaultNames];
            _ownFaultNames.Clear();
        }
        foreach (string name in names)
            OwnFaults.Heal(name);
        if (names.Length > 0)
            _session.Note($"{Name}: network faults healed with the session: {string.Join(", ", names)}");
        return Task.CompletedTask;
    }

    /// <summary>The faults on its traffic now.</summary>
    public Task<IReadOnlyList<NetworkFault>> NetworkFaultsAsync(CancellationToken cancellation = default) =>
        Host is { } host ? host.NetworkFaultsAsync(cancellation) : Task.FromResult(OwnFaults.Active);

    /// <summary>Whether what it launches runs as administrator: as its host does, or as this process without a host.</summary>
    public bool Elevated => Host is not null ? Info?.Elevated == true : Elevation.IsElevated;

    /// <summary>
    /// The stacks of every thread of any process of it, managed frames by name, as text; read from a snapshot, so a
    /// process that does not answer is read too.
    /// </summary>
    public Task<string> StacksAsync(int processId, CancellationToken cancellation = default) =>
        Host is { } host ? host.StacksAsync(processId, cancellation) : Task.Run(() => ProcessDiagnostics.Stacks(processId), cancellation);

    /// <summary>
    /// Writes a full dump of any process of it to a file of it (for a debugger); why not, when it could not. On another
    /// computer a relative path is under its host's folder for files.
    /// </summary>
    public Task<string?> DumpAsync(int processId, string path, CancellationToken cancellation = default) =>
        Host is { } host
            ? host.DumpAsync(processId, path, cancellation)
            : Task.Run(() => ProcessDiagnostics.Dump(processId, path), cancellation);

    /// <summary>The apps its host can launch by name.</summary>
    public Task<IReadOnlyList<CatalogueApp>> CatalogueAsync(CancellationToken cancellation = default) =>
        RequireHost("A catalogue").CatalogueAsync(cancellation);

    internal async Task<bool> HasExitedAsync(AutomatedApp app, CancellationToken cancellation) =>
        app.Process is { } process ? process.HasExited
        : Host is { } host ? await host.WaitForExitAsync(app.ProcessId, 0, cancellation).ConfigureAwait(false)
        : !ProcessState.IsRunning(app.ProcessId);

    /// <summary>The app's exit code once it has exited, when its process or its host knows it.</summary>
    internal async Task<int?> ExitCodeAsync(AutomatedApp app, CancellationToken cancellation) =>
        app.Process is { } process ? (process.HasExited ? process.ExitCode : null)
        : Host is { } host ? await host.ExitCodeAsync(app.ProcessId, cancellation).ConfigureAwait(false)
        : null;

    internal async Task<bool> WaitForExitAsync(AutomatedApp app, TimeSpan timeout, CancellationToken cancellation)
    {
        if (Host is { } host && app.Process is null)
            return await host.WaitForExitAsync(app.ProcessId, (int)timeout.TotalMilliseconds, cancellation).ConfigureAwait(false);
        Stopwatch clock = Stopwatch.StartNew();
        while (clock.Elapsed < timeout)
        {
            if (app.Process is { HasExited: true } || (app.Process is null && !ProcessState.IsRunning(app.ProcessId)))
                return true;
            await Task.Delay(100, cancellation).ConfigureAwait(false);
        }
        return false;
    }

    internal async Task KillAsync(AutomatedApp app, CancellationToken cancellation)
    {
        if (Host is { } host && app.Process is null)
        {
            await host.KillAsync(app.ProcessId, cancellation).ConfigureAwait(false);
            return;
        }
        await Task.Run(() => ProcessDiagnostics.KillTree(app.ProcessId), cancellation).ConfigureAwait(false);
    }

    // ---- Files, screens, debugging ----------------------------------------------------------------------------------

    /// <summary>Reads a whole text file as UTF-8 unless a byte order mark specifies another encoding.</summary>
    public async Task<string> ReadAllTextAsync(string path, CancellationToken cancellation = default)
    {
        using MemoryStream data = new();
        cancellation.ThrowIfCancellationRequested();
        await ReadFileAsync(path, data, cancellation).ConfigureAwait(false);
        data.Position = 0;
        using StreamReader reader = new(data, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return await reader.ReadToEndAsync(cancellation).ConfigureAwait(false);
    }

    /// <summary>Reads a whole file into memory. For large files use <see cref="ReadFileAsync"/>.</summary>
    public async Task<byte[]> ReadAllBytesAsync(string path, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        using MemoryStream data = new();
        await ReadFileAsync(path, data, cancellation).ConfigureAwait(false);
        return data.ToArray();
    }

    /// <summary>Creates or replaces a text file using UTF-8 without a byte order mark. Null writes an empty file.</summary>
    public Task WriteAllTextAsync(string path, string? content, CancellationToken cancellation = default) =>
        cancellation.IsCancellationRequested
            ? Task.FromCanceled(cancellation)
            : WriteAllBytesAsync(path, Encoding.UTF8.GetBytes(content ?? string.Empty), cancellation);

    /// <summary>Creates or replaces a file, making folders as needed. For large files use <see cref="WriteFileAsync"/>.</summary>
    public async Task WriteAllBytesAsync(string path, byte[] content, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        using MemoryStream data = new(content, writable: false);
        await WriteFileAsync(path, data, cancellation).ConfigureAwait(false);
    }

    /// <summary>
    /// Copies between two paths on this computer. The destination folder must exist. Cancellation can prevent
    /// the copy from starting but cannot interrupt the operating system's file copy.
    /// </summary>
    public Task CopyFileAsync(string source, string destination, bool overwrite = false, CancellationToken cancellation = default)
    {
        if (cancellation.IsCancellationRequested)
            return Task.FromCanceled(cancellation);
        if (Host is not { } host)
            return Task.Run(() => File.Copy(source, destination, overwrite), cancellation);
        if (Info?.Protocol.Current < 3)
            return Task.FromException(new NotSupportedException("Update the automation host to use CopyFileAsync (host protocol 3)."));
        return host.CopyFileAsync(source, destination, overwrite, cancellation);
    }

    /// <summary>
    /// Writes a file on it from a stream (folders made as needed), a few megabytes at a time to another computer, so
    /// that files of any size go; on another computer a relative path is under its host's folder for files.
    /// </summary>
    public async Task WriteFileAsync(string path, Stream content, CancellationToken cancellation = default)
    {
        if (Host is not { } host)
        {
            string full = Path.GetFullPath(path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            using FileStream file = File.Create(full);
            await content.CopyToAsync(file, 81920, cancellation).ConfigureAwait(false);
            return;
        }
        byte[] buffer = new byte[4 * 1024 * 1024];
        long offset = 0;
        do
        {
            int read = 0;
            while (read < buffer.Length)
            {
                int more = await content.ReadAsync(buffer, read, buffer.Length - read, cancellation).ConfigureAwait(false);
                if (more == 0)
                    break;
                read += more;
            }
            if (read == 0 && offset > 0)
                break;
            await host.WriteFilePartAsync(path, offset, read == buffer.Length ? buffer : buffer.Take(read).ToArray(), cancellation)
                .ConfigureAwait(false);
            offset += read;
            if (read < buffer.Length)
                break;
        } while (true);
    }

    /// <summary>
    /// Copies a file of it into a stream, a few megabytes at a time from another computer, so that files of any size
    /// come; on another computer a relative path is under its host's folder for files.
    /// </summary>
    public async Task ReadFileAsync(string path, Stream destination, CancellationToken cancellation = default)
    {
        if (Host is not { } host)
        {
            using FileStream file = new(Path.GetFullPath(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            await file.CopyToAsync(destination, 81920, cancellation).ConfigureAwait(false);
            return;
        }
        for (long at = 0; ; )
        {
            byte[] part = await host.ReadFilePartAsync(path, at, 2 * 1024 * 1024, cancellation).ConfigureAwait(false);
            if (part.Length == 0)
                return;
            await destination.WriteAsync(part, 0, part.Length, cancellation).ConfigureAwait(false);
            at += part.Length;
        }
    }

    /// <summary>The files in one of its folders matching a pattern.</summary>
    public Task<IReadOnlyList<HostFile>> FilesAsync(string folder, string pattern = "*", CancellationToken cancellation = default) =>
        Host is { } host
            ? host.FilesAsync(folder, pattern, cancellation)
            : Task.FromResult<IReadOnlyList<HostFile>>(
                Directory.Exists(folder)
                    ?
                    [
                        .. new DirectoryInfo(folder)
                            .GetFiles(pattern)
                            .Select(file => new HostFile(file.FullName, file.Length, file.LastWriteTimeUtc)),
                    ]
                    : []
            );

    /// <summary>A PNG of its whole desktop.</summary>
    public Task<byte[]> ScreenshotAsync(CancellationToken cancellation = default) =>
        RequireHost("A picture of the desktop").ScreenshotAsync(cancellation);

    /// <summary>How busy it is now: processor, memory, disks and network.</summary>
    public Task<MachineSample> SampleAsync(CancellationToken cancellation = default) =>
        RequireHost("How busy the computer is").SampleAsync(cancellation);

    /// <summary>
    /// Opens a live view of one of its monitors through its host. Subscribe to the view's events before it starts: they
    /// are given to <paramref name="prepare"/>.
    /// </summary>
    public async Task<ScreenWatch> WatchScreenAsync(
        ScreenRequest request,
        Action<ScreenWatch> prepare,
        CancellationToken cancellation = default
    )
    {
        RequireHost("A live view of the screen");
        (Stream stream, IDisposable client) = await HandshakeAsync("SCREEN", cancellation).ConfigureAwait(false);
        ScreenWatch watch = new(stream, client);
        try
        {
            prepare(watch);
            watch.Start();
            await watch.RequestAsync(request).ConfigureAwait(false);
            return watch;
        }
        catch
        {
            await watch.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Opens the connection that follows the pointer of a monitor and can take control of the computer. Subscribe to its
    /// events in <paramref name="prepare"/>.
    /// </summary>
    public async Task<ScreenControl> OpenControlAsync(
        int monitor,
        Action<ScreenControl> prepare,
        CancellationToken cancellation = default,
        bool followPointer = true
    )
    {
        RequireHost("Control of the computer");
        (Stream stream, IDisposable client) = await HandshakeAsync("CONTROL", cancellation).ConfigureAwait(false);
        ScreenControl control = new(stream, client);
        try
        {
            prepare(control);
            control.Start();
            if (followPointer)
                await control.FollowAsync(monitor).ConfigureAwait(false);
            return control;
        }
        catch
        {
            await control.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private ScreenControl? _controlWatch;

    /// <summary>Hears who has control of it, so that a run can wait for them; a host that cannot say is not an error.</summary>
    internal async Task WatchControlAsync(Action<string?> changed, CancellationToken cancellation)
    {
        try
        {
            _controlWatch = await OpenControlAsync(
                    0,
                    control =>
                    {
                        control.StateChanged += state => changed(state.Mine ? null : state.Holder);
                        control.Ended += () => changed(null);
                    },
                    cancellation,
                    followPointer: false
                )
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or AutomationFailedException or ObjectDisposedException)
        {
            _session.Note($"A person taking control of {Name} will not pause this run: {exception.Message}");
        }
    }

    private readonly List<(string App, int Process, string Path)> _remoteLogs = [];

    /// <summary>
    /// Brings the console logs of the apps launched on it into the run's <c>apps</c> folder, their times moved to this
    /// computer's clock so that they line up with the timeline.
    /// </summary>
    internal async Task BringLogsAsync(string results, CancellationToken cancellation)
    {
        List<(string App, int Process, string Path)> logs;
        lock (_remoteLogs)
        {
            logs = [.. _remoteLogs];
            _remoteLogs.Clear();
        }
        foreach ((string app, int process, string path) in logs)
        {
            string local = Path.Combine(results, "apps", $"{Name}-{app}-{process}.log");
            try
            {
                await DownloadAsync(path, local, cancellation).ConfigureAwait(false);
                File.WriteAllLines(local, File.ReadAllLines(local).Select(ToThisClock), new UTF8Encoding(false));
            }
            catch (Exception exception)
                when (exception is RemoteInvocationException or ConnectionLostException or IOException or ObjectDisposedException)
            {
                _session.Note($"The log of {app} on {Name} was not brought: {exception.Message}");
            }
        }
    }

    private string ToThisClock(string line)
    {
        const string Stamp = "yyyy-MM-dd HH:mm:ss.fff";
        return
            line.Length >= Stamp.Length
            && DateTime.TryParseExact(
                line.Substring(0, Stamp.Length),
                Stamp,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out DateTime time
            )
            ? (time - ClockOffset).ToString(Stamp, CultureInfo.InvariantCulture) + line.Substring(Stamp.Length)
            : line;
    }

    /// <summary>Part of a file of it, for following a file that grows; empty past its end.</summary>
    public Task<byte[]> ReadFilePartAsync(string path, long offset, int count, CancellationToken cancellation = default) =>
        RequireHost("Reading part of a file").ReadFilePartAsync(path, offset, count, cancellation);

    /// <summary>
    /// What to paint to show a moment of a recording of it, after the moment shown: only that comes over, never the whole
    /// file. Times are UTC ticks of its own clock (<see cref="ClockOffset"/> ahead of this computer's).
    /// </summary>
    public Task<ScreenMoment> RecordingMomentAsync(string path, long shownTicks, long ticks, CancellationToken cancellation = default) =>
        RequireHost("Reading a recording").RecordingMomentAsync(path, shownTicks, ticks, cancellation);

    /// <summary>Brings a file of it to a file of this computer, which only appears whole.</summary>
    private async Task DownloadAsync(string path, string localPath, CancellationToken cancellation)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(localPath))!);
        string partial = localPath + ".part";
        using (FileStream file = File.Create(partial))
            await ReadFileAsync(path, file, cancellation).ConfigureAwait(false);
        if (File.Exists(localPath))
            File.Delete(localPath);
        File.Move(partial, localPath);
    }

    /// <summary>Starts Visual Studio's remote debugger on it, for a developer to attach to its apps; where to attach.</summary>
    public Task<DebuggerInfo> StartDebuggerAsync(CancellationToken cancellation = default) =>
        RequireHost("The remote debugger").StartDebuggerAsync(cancellation);

    private async Task<int> WaitForPortAsync(Process process, string executable, string portFile, CancellationToken cancellation)
    {
        Stopwatch clock = Stopwatch.StartNew();
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            if (process.HasExited)
                throw new AutomationFailedException(
                    ErrorCodes.AppError,
                    $"{Path.GetFileName(executable)} exited with code {process.ExitCode} before its automation endpoint started."
                );
            if (File.Exists(portFile))
            {
                string text;
                try
                {
                    text = File.ReadAllText(portFile, Encoding.ASCII).Trim();
                }
                catch (IOException)
                {
                    text = "";
                }
                if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int port) && port > 0)
                    return port;
            }
            if (clock.Elapsed > _session.Options.LaunchTimeout)
                throw new AutomationFailedException(
                    ErrorCodes.Timeout,
                    $"{Path.GetFileName(executable)} did not start its automation endpoint within {_session.Options.LaunchTimeout.TotalSeconds:0} s; does it call AutomationEndpoint.Start?"
                );
            await Task.Delay(100, cancellation).ConfigureAwait(false);
        }
    }

    /// <summary>Disconnects from its host.</summary>
    public async ValueTask DisposeAsync()
    {
        HeadlessDesktop.Dispose();
        foreach (TemporaryFolder instance in Instances)
            instance.Dispose();
        if (_controlWatch is { } watch)
            await watch.DisposeAsync().ConfigureAwait(false);
        _controlWatch = null;
        _rpc?.Dispose();
        _client?.Dispose();
    }
}
