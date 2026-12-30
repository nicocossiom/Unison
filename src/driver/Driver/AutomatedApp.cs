using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Unison.Machine;
using Unison.Protocol;
using StreamJsonRpc;

namespace Unison.Driver;

/// <summary>
/// An app the session drives, on this computer or another: its window through <see cref="Ui"/>, its own services
/// through <see cref="Service{T}"/>, what happens in it through <see cref="Happened"/>.
/// </summary>
public sealed class AutomatedApp : IAsyncDisposable
{
    private readonly AutomationSession _session;
    private readonly IDisposable _connection;
    private readonly JsonRpc _rpc;
    private int _disposed;
    private readonly object _gate = new();
    private List<AppEvent>? _early = [];
    private List<AppEvent> _replayed = [];

    private AutomatedApp(
        AutomationSession session,
        Computer computer,
        IDisposable connection,
        JsonRpc rpc,
        int port,
        Process? process,
        bool launched,
        string? name
    )
    {
        _session = session;
        Computer = computer;
        _connection = connection;
        _rpc = rpc;
        Port = port;
        Process = process;
        _launchedId = process?.Id ?? 0;
        Launched = launched;
        Name = name ?? "";
        Raw = Rpc.Proxy<IUiAutomation>(rpc, Proxy(ProtocolInfo.UiService));
        Ui = new AppUi(this, Raw);
        rpc.AddLocalRpcMethod(ProtocolInfo.EventMethod, new Action<AppEvent>(OnEvent));
    }

    /// <summary>Its name in the session (the app's own, numbered when several of the same run), as the timeline shows it.</summary>
    public string Name { get; private set; }

    /// <summary>The computer it runs on.</summary>
    public Computer Computer { get; }

    /// <summary>Its process's id, on its computer.</summary>
    public int ProcessId => Info?.ProcessId ?? _launchedId;

    private readonly int _launchedId;

    /// <summary>Its endpoint's port on its computer.</summary>
    public int Port { get; }

    /// <summary>Its process, when the session launched it on this computer; null once it is disposed.</summary>
    public Process? Process { get; private set; }

    /// <summary>Whether the session launched it (and so closes it); false when it attached to it.</summary>
    public bool Launched { get; }

    /// <summary>What the endpoint said about itself and its app when connecting.</summary>
    public EndpointInfo Info { get; private set; } = null!;

    /// <summary>Its windows and controls, with waiting and expectations.</summary>
    public AppUi Ui { get; }

    /// <summary>The endpoint's own interface, as the protocol has it, for what <see cref="Ui"/> does not wrap.</summary>
    public IUiAutomation Raw { get; }

    internal AutomationSession Session => _session;

    /// <summary>Something happened in the app (a window opened, an error, an event of its own), as it happens.</summary>
    public event Action<AutomatedApp, AppEvent>? Happened;

    private void OnEvent(AppEvent happened)
    {
        lock (_gate)
        {
            // While connecting, live events wait for the ones the endpoint kept: some are in both.
            if (_early is { } waiting)
            {
                waiting.Add(happened);
                return;
            }
            // Its notice can come after the kept ones were read, for an event that was among them.
            DateTimeOffset recent = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(10);
            _replayed.RemoveAll(each => each.Time - Computer.ClockOffset < recent);
            if (_replayed.Remove(happened))
                return;
        }
        Raise(happened);
    }

    private void Raise(AppEvent happened)
    {
        if (happened.Kind == "error" && happened.Text.StartsWith("[unhandled]", StringComparison.Ordinal))
            _unhandled = happened.Text;
        Record(happened, DateTimeOffset.Now);
        Happened?.Invoke(this, happened);
    }

    private void Record(AppEvent happened, DateTimeOffset time) =>
        _session.Record(
            this,
            time,
            TimelineKind.Event,
            $"{happened.Kind}: {happened.Text}",
            null,
            happened.Kind == "error" ? happened.Text : null
        );

    /// <summary>
    /// A service the app added to its endpoint under <paramref name="prefix"/>, through a proxy of
    /// <typeparamref name="T"/>; its calls go into the timeline unless <paramref name="traced"/> is false (for calls
    /// made too often to read, such as polling).
    /// </summary>
    public T Service<T>(string prefix, bool traced = true)
        where T : class
    {
        T proxy = _rpc.Attach<T>(Proxy(prefix));
        return traced ? TracedService<T>.Wrap(proxy, this, prefix) : proxy;
    }

    /// <summary>Whether its connection is still open.</summary>
    public bool Connected => !_rpc.IsDisposed && !_rpc.Completion.IsCompleted;

    /// <summary>
    /// Whether the session still drives it: connected, and not closed or let go of (as the apps a test started are when
    /// it ends), on whichever computer it runs.
    /// </summary>
    public bool IsOpen => Connected && _session.Apps.Contains(this);

    /// <summary>
    /// A call by its written name (<see cref="Commands"/>: <c>describe</c>, <c>sample.Video</c>) with named parameters as
    /// JSON, its answer as JSON (<c>null</c> when it has none): for tools that carry JSON as it is, such as a server acting
    /// on an app for a client, with no type of the app's. Kept in the timeline like any other.
    /// </summary>
    public Task<System.Text.Json.JsonElement> CallJsonAsync(
        string call,
        System.Collections.Generic.IReadOnlyDictionary<string, System.Text.Json.JsonElement> parameters,
        CancellationToken cancellation = default
    ) =>
        Ui.ActAsync(
            $"{call} {string.Join(" ", parameters.Select(each => $"{each.Key}={each.Value.GetRawText()}"))}",
            () =>
                _rpc.InvokeWithParameterObjectAsync<System.Text.Json.JsonElement>(
                    Commands.Method(call),
                    parameters.ToDictionary(each => each.Key, each => each.Value),
                    cancellation
                )
        );

    /// <summary>
    /// A call by its written name (<see cref="Commands"/>: <c>describe</c>, <c>sample.Video</c>) with named parameters, for
    /// tools; its answer as JSON. Kept in the timeline like any other.
    /// </summary>
    public Task<System.Text.Json.JsonElement> CallAsync(Command command, CancellationToken cancellation = default) =>
        Ui.ActAsync(
            $"{command.Call} {string.Join(" ", command.Parameters.Select(each => $"{each.Key}={each.Value}"))}",
            async () =>
            {
                object? answer = await _rpc.InvokeWithParameterObjectAsync<object?>(
                        Commands.Method(command.Call),
                        command.Parameters,
                        cancellation
                    )
                    .ConfigureAwait(false);
                return answer is System.Text.Json.JsonElement json ? json : System.Text.Json.JsonSerializer.SerializeToElement(answer);
            }
        );

    private static JsonRpcProxyOptions Proxy(string prefix) =>
        new() { MethodNameTransform = CommonMethodNameTransforms.Prepend(ProtocolInfo.Prefix(prefix)) };

    /// <summary>Changes how its endpoint acts and shows its actions (null fields stay); what they all are now.</summary>
    public Task<AutomationSettings> ConfigureAsync(AutomationSettings change, CancellationToken cancellation = default) =>
        Ui.ActAsync($"Settings {change}", () => Raw.SettingsAsync(change, cancellation));

    /// <summary>The stacks of every thread of its process, managed frames by name, as text.</summary>
    public Task<string> StacksAsync(CancellationToken cancellation = default) =>
        Computer.Host is { } host
            ? host.StacksAsync(ProcessId, cancellation)
            : Task.Run(() => ProcessDiagnostics.Stacks(ProcessId), cancellation);

    /// <summary>
    /// Writes a full dump of its process to a file of its computer (for a debugger); why not, when it could not. On
    /// another computer a relative path is under its host's folder for files.
    /// </summary>
    public Task<string?> DumpAsync(string path, CancellationToken cancellation = default) =>
        Computer.Host is { } host
            ? host.DumpAsync(ProcessId, path, cancellation)
            : Task.Run(() => ProcessDiagnostics.Dump(ProcessId, path), cancellation);

    /// <summary>
    /// Waits until an app this one starts (a program of its own with the automation endpoint, started by its process)
    /// is running, and connects to it; disposing it only disconnects. The app's environment switches endpoints on
    /// (<see cref="ProtocolInfo.EnabledVariable"/>) when the session launched it, and the programs it starts inherit
    /// it. An app the session already drives is not waited for again.
    /// </summary>
    /// <param name="name">Only an app of this name (its endpoint's, or its executable's without the extension); any when null.</param>
    /// <param name="timeout">How long to wait; the session's launch timeout when null.</param>
    /// <param name="cancellation">Stops waiting.</param>
    public async Task<AutomatedApp> WaitForStartedAppAsync(
        string? name = null,
        TimeSpan? timeout = null,
        CancellationToken cancellation = default
    )
    {
        TimeSpan limit = timeout ?? _session.Options.LaunchTimeout;
        string what = name is null ? "an app" : name;
        return await Ui.ReadAsync(
                $"Wait for {what} started by {Name}",
                async () =>
                {
                    Stopwatch clock = Stopwatch.StartNew();
                    Exception? notReached = null;
                    while (true)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        IReadOnlyList<RunningApp> running = await Computer.AppsAsync(null, cancellation).ConfigureAwait(false);
                        if (running.FirstOrDefault(StartedHere) is { } found)
                        {
                            try
                            {
                                return await Computer.AttachAsync(found, null, cancellation).ConfigureAwait(false);
                            }
                            catch (Exception exception)
                                when (exception is SocketException or IOException or ConnectionLostException or ObjectDisposedException)
                            {
                                // Its endpoint is not listening yet, or its entry is of a process that just ended: look again.
                                notReached = exception;
                            }
                        }
                        if (clock.Elapsed > limit)
                        {
                            string apps =
                                running.Count == 0
                                    ? "none"
                                    : string.Join(
                                        "; ",
                                        running.Select(app =>
                                            $"{app.App} (process {app.ProcessId}, started by {(app.ParentProcessId is { } parent ? $"process {parent}" : "an unknown process")})"
                                        )
                                    );
                            throw new AutomationFailedException(
                                ErrorCodes.Timeout,
                                $"No app{(name is null ? "" : $" named {name}")} started by {Name} (process {ProcessId}) on {Computer.Name} within {limit.TotalSeconds:0} s"
                                    + (notReached is null ? "" : $", the last one not reached: {notReached.Message}")
                                    + $". Apps running with an endpoint: {apps}.",
                                notReached
                            );
                        }
                        await Task.Delay(200, cancellation).ConfigureAwait(false);
                    }
                }
            )
            .ConfigureAwait(false);

        bool StartedHere(RunningApp app) =>
            app.ParentProcessId == ProcessId
            && (
                name is null
                || string.Equals(app.App, name, StringComparison.OrdinalIgnoreCase)
                || string.Equals(Path.GetFileNameWithoutExtension(app.Executable), name, StringComparison.OrdinalIgnoreCase)
            )
            && !_session.Apps.Any(other => other.Computer == Computer && other.ProcessId == app.ProcessId);
    }

    internal static async Task<AutomatedApp> ConnectAsync(
        AutomationSession session,
        Computer computer,
        int port,
        Process? process,
        bool launched,
        bool startedInSession,
        string? name,
        CancellationToken cancellation
    )
    {
        (Stream stream, IDisposable connection) = await computer.OpenAsync(port, cancellation).ConfigureAwait(false);
        JsonRpc? rpc = null;
        try
        {
            SystemTextJsonFormatter formatter = Rpc.Formatter();
            rpc = new JsonRpc(new HeaderDelimitedMessageHandler(stream, stream, formatter));
            AutomatedApp app = new(session, computer, connection, rpc, port, process, launched, name);
            rpc.StartListening();
            app.Info = await app.Raw.HelloAsync(cancellation).ConfigureAwait(false);
            app.Name = session.NameFor(name ?? (computer.IsThisComputer ? app.Info.App : $"{app.Info.App} on {computer.Name}"));
            if (
                ProtocolInfo.Range.Mismatch(
                    app.Info.Protocol,
                    $"The endpoint of {app.Info.App}",
                    "the app's Unison.Endpoint package",
                    "the Unison.Testing package that drives it"
                ) is
                { } mismatch
            )
            {
                rpc.Dispose();
                throw new AutomationFailedException(ErrorCodes.BadArgument, mismatch);
            }
            await app.ReplayAsync(session, startedInSession, cancellation).ConfigureAwait(false);
            SessionOptions options = session.Options;
            if (options.ObserveOnly)
            {
                try
                {
                    await rpc.InvokeWithCancellationAsync(ProtocolInfo.ObserveMethod, null, cancellation).ConfigureAwait(false);
                }
                catch (RemoteMethodNotFoundException)
                {
                    // An endpoint of before observers: it shows its frame.
                }
            }
            RunSpeed? speed = session.Speed;
            if (!options.ObserveOnly && (options.Input is not null || speed is not null || options.ShowFrame is not null))
                await app
                    .Raw.SettingsAsync(
                        new AutomationSettings(options.Input, speed is { } going ? Pace.Of(going).Factor : null, options.ShowFrame),
                        cancellation
                    )
                    .ConfigureAwait(false);
            session.Record(
                app,
                DateTimeOffset.Now,
                TimelineKind.Note,
                $"Connected: {app.Info.App} {app.Info.Version}, {app.Info.Framework}, process {app.Info.ProcessId} on {computer.Name}",
                null,
                null
            );
            return app;
        }
        catch
        {
            rpc?.Dispose();
            connection.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Records what the endpoint kept from before this connection, then what arrived live meanwhile and was not among it.
    /// For an app started in the session that is all it kept, its startup's too; for another, what it kept since the
    /// session began, by its computer's clock.
    /// </summary>
    private async Task ReplayAsync(AutomationSession session, bool startedInSession, CancellationToken cancellation)
    {
        IReadOnlyList<AppEvent> kept = await Raw.EventsAsync(0, cancellation).ConfigureAwait(false);
        // Their times are by the clock of the app's computer: this computer's clock is what the timeline and the session use.
        TimeSpan offset = Computer.ClockOffset;
        List<AppEvent> before = [.. kept.Where(each => startedInSession || each.Time - offset >= session.Started)];
        foreach (AppEvent each in before)
            Record(each, each.Time - offset);
        List<AppEvent> live = [];
        lock (_gate)
        {
            _replayed = before;
            foreach (AppEvent each in _early ?? [])
            {
                if (!_replayed.Remove(each))
                    live.Add(each);
            }
            _early = null;
        }
        foreach (AppEvent each in live)
            Raise(each);
    }

    /// <summary>The last unhandled exception its endpoint reported, as it said it; null when none was.</summary>
    private volatile string? _unhandled;

    /// <summary>
    /// Why a call lost the app: it exited (with its exit code when known, and an unhandled exception it reported), or
    /// its connection broke and it still runs.
    /// </summary>
    internal async Task<Departure> GoneAsync()
    {
        bool exited;
        try
        {
            exited = await Computer.WaitForExitAsync(this, TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return new Departure(false, null, null, $"The connection to {Name} was lost.");
        }
        if (!exited)
            return new Departure(false, null, null, $"The connection to {Name} was lost; it still runs.");
        int? code;
        try
        {
            code = await Computer.ExitCodeAsync(this, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Attached to, or its host keeps no handle to it: its code is not known.
            code = null;
        }
        string? unhandled = _unhandled;
        string says =
            $"{Name} exited{(code is { } known ? FormattableString.Invariant($" with code {known}") : "")}"
            + (unhandled is null ? "." : $" after {unhandled}");
        return new Departure(true, code, unhandled, says);
    }

    /// <summary>How the app went away when a call lost it.</summary>
    /// <param name="Exited">Whether its process ended.</param>
    /// <param name="ExitCode">Its exit code, when known.</param>
    /// <param name="Unhandled">The unhandled exception its endpoint reported before it ended, if any.</param>
    /// <param name="Says">What happened, for the timeline and an error.</param>
    internal sealed record Departure(bool Exited, int? ExitCode, string? Unhandled, string Says)
    {
        /// <summary>It ended as it means to: no unhandled exception, and an exit code of 0 or one not known.</summary>
        public bool Clean => Exited && Unhandled is null && ExitCode is null or 0;
    }

    /// <summary>Whether its process has ended, on whichever computer it runs.</summary>
    public Task<bool> HasExitedAsync(CancellationToken cancellation = default) => Computer.HasExitedAsync(this, cancellation);

    /// <summary>
    /// Waits for its process to end by itself (a command closed it, it crashed); fails when it still runs after
    /// <paramref name="within"/> (the session's <see cref="SessionOptions.ExpectTimeout"/> when null).
    /// </summary>
    public async Task ExpectExitAsync(TimeSpan? within = null, CancellationToken cancellation = default)
    {
        TimeSpan limit = within ?? _session.Options.ExpectTimeout;
        if (!await Computer.WaitForExitAsync(this, limit, cancellation).ConfigureAwait(false))
            throw new CheckFailedException(
                FormattableString.Invariant($"Expected {Name} to exit within {limit.TotalSeconds:0.#} s; it still runs.")
            );
    }

    /// <summary>Closes the app as its window's close button does, and waits for it to exit; kills it when it does not.</summary>
    public async Task CloseAsync(CancellationToken cancellation = default)
    {
        if (!Launched)
            throw new InvalidOperationException("The session did not launch this app; dispose it to disconnect.");
        if (await Computer.HasExitedAsync(this, cancellation).ConfigureAwait(false))
            return;
        try
        {
            await Raw.CloseAsync(cancellation).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is RemoteRpcException or ConnectionLostException or ObjectDisposedException)
        {
            // Closing already.
        }
        if (!await Computer.WaitForExitAsync(this, _session.Options.CloseTimeout, cancellation).ConfigureAwait(false))
            await Computer.KillAsync(this, cancellation).ConfigureAwait(false);
    }

    /// <summary>
    /// Ends its process at once, as a crash would, whoever started it, and disconnects; for tests of what other apps
    /// do when one dies.
    /// </summary>
    public async Task KillAsync(CancellationToken cancellation = default)
    {
        _session.Record(this, DateTimeOffset.Now, TimelineKind.Action, $"Killed: process {ProcessId} on {Computer.Name}", null, null);
        await Computer.KillAsync(this, cancellation).ConfigureAwait(false);
        await DisposeAsync(keep: true).ConfigureAwait(false);
    }

    /// <summary>
    /// Disconnects and leaves the app running, even when the session launched it: the session no longer closes it. To
    /// drive it again, attach to it.
    /// </summary>
    public async Task DetachAsync()
    {
        _session.Record(this, DateTimeOffset.Now, TimelineKind.Note, $"Left running: process {ProcessId} on {Computer.Name}", null, null);
        await DisposeAsync(keep: true).ConfigureAwait(false);
    }

    /// <summary>Closes the app when the session launched it; disconnects from it either way.</summary>
    public ValueTask DisposeAsync() => DisposeAsync(false);

    /// <summary>Disconnects, and closes the app when the session launched it and it is not to be kept.</summary>
    internal async ValueTask DisposeAsync(bool keep)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _session.Remove(this);
        try
        {
            if (Launched && !keep)
            {
                try
                {
                    await Limit
                        .RunAsync(token => CloseAsync(token), _session.Options.CloseTimeout + _session.Options.TeardownTimeout)
                        .ConfigureAwait(false);
                }
                catch (Exception exception)
                    when (exception is InvalidOperationException or ConnectionLostException or ObjectDisposedException or IOException)
                {
                    // It exited meanwhile, or its computer went away.
                }
                catch (TimeoutException)
                {
                    _session.Record(
                        this,
                        DateTimeOffset.Now,
                        TimelineKind.Note,
                        $"{Name} was not closed: {Computer.Name} did not answer in time",
                        null,
                        "Closing timed out"
                    );
                }
            }
        }
        finally
        {
            _rpc.Dispose();
            _connection.Dispose();
            try
            {
                if (Process is { HasExited: true })
                    await Computer.CloseOutputAsync(Process.Id).ConfigureAwait(false);
            }
            finally
            {
                Process?.Dispose();
                Process = null;
            }
        }
    }
}

/// <summary>A call the app's endpoint could not do: why (<see cref="Code"/>, one of <see cref="ErrorCodes"/>) and what it said.</summary>
public sealed class AutomationFailedException : Exception
{
    /// <summary>A failed call.</summary>
    public AutomationFailedException(int code, string message, Exception? inner = null)
        : base(message, inner) => Code = code;

    /// <summary>Why, as one of <see cref="ErrorCodes"/>.</summary>
    public int Code { get; }
}
