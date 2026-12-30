using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Unison.Protocol;
using PolyType.Abstractions;
using StreamJsonRpc;

namespace Unison.Endpoint.Avalonia;

/// <summary>How an endpoint behaves.</summary>
public sealed class EndpointOptions
{
    /// <summary>The app's name in <see cref="EndpointInfo.App"/>; the entry assembly's when null.</summary>
    public string? AppName { get; set; }

    /// <summary>How long calls wait for their target when they do not say; 5 s by default.</summary>
    public TimeSpan DefaultTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>A log file the app writes its errors to: what it gets after the endpoint starts is in <c>ErrorsAsync</c>.</summary>
    public string? ErrorLog { get; set; }
}

/// <summary>
/// Where an Avalonia app can be reached for automation: a JSON-RPC server on the loopback address only, serving
/// <see cref="IUiAutomation"/> (any app's windows and controls) and the services the app adds with
/// <see cref="AddService{T}"/>. Off unless the process asks for it; the app starts it with <see cref="Start"/>, and it
/// lasts as long as the process.
/// </summary>
public sealed class AvaloniaAutomationEndpoint
{
    /// <summary>The endpoint's own calls as a JSON-RPC target, from their shape generated at build time.</summary>
    private static readonly RpcTargetMetadata UiTarget = RpcTargetMetadata.FromShape(
        TypeShapeResolver.ResolveDynamicOrThrow<IUiAutomation>()
    );

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly UiThread _ui = new();
    private readonly List<(string Prefix, RpcTargetMetadata Contract, object Implementation)> _services = [];
    private readonly List<ErrorInfo> _errors = [];
    private long _errorLogRead;
    private long _errorNumber;
    private readonly Dictionary<int, string> _busy = [];
    private readonly List<JsonRpc> _connections = [];
    private readonly HashSet<JsonRpc> _observers = [];
    private readonly List<AppEvent> _events = [];
    private readonly UiAutomationService _service;
    private string? _registration;
    private AutomationSettings _settings = new(InputMode.Direct, 0, true);
    private Dictionary<Window, string> _titles = [];
    private readonly List<Window> _opened = [];
    private Window? _main;
    private IDisposable? _startLock;
    private IDisposable? _shown;
    private int _nextBusy;
    private volatile bool _starting = true;
    private bool _watching;
    private bool _watchedBefore;
    private int _watchQueued;

    /// <summary>How long the endpoint watches the app as it starts when no driver is connected and no main window shows.</summary>
    private static readonly TimeSpan StartingAtMost = TimeSpan.FromSeconds(60);

    private AvaloniaAutomationEndpoint(int port, EndpointOptions options)
    {
        Options = options;
        Visuals = new AutomationVisuals(_ui);
        _ui.LateFailure += exception => ReportError("action", $"{exception.GetType().Name}: {exception.Message}");
        _errorLogRead = options.ErrorLog is { } log && File.Exists(log) ? new FileInfo(log).Length : 0;
        AppDomain.CurrentDomain.UnhandledException += OnUnhandled;
        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
        Dispatcher.UIThread.UnhandledException += OnDispatcherUnhandled;
        _service = new UiAutomationService(this, _ui);
        _services.Add((ProtocolInfo.UiService, UiTarget, _service));
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
    }

    private void Listen()
    {
        UpdateWatching();
        DispatcherTimer.RunOnce(Started, StartingAtMost);
        _ = Task.Run(AcceptAsync);
        // Written down for the computer's host and drivers, which find apps started by hand or by other apps this way.
        try
        {
            using Process self = Process.GetCurrentProcess();
            _registration = EndpointRegistry.Register(
                new RunningApp(AppName, self.Id, Port, self.MainModule?.FileName ?? "", false, null, EndpointRegistry.ParentProcessId())
            );
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _registration = null;
        }
    }

    /// <summary>The endpoint of the process; null until <see cref="Start"/> starts one.</summary>
    public static AvaloniaAutomationEndpoint? Current { get; private set; }

    /// <summary>
    /// Whether the process asks for an endpoint: its command line has <c>--automation-port N</c> or its environment
    /// <see cref="ProtocolInfo.EnabledVariable"/>. Can be asked before Avalonia starts.
    /// </summary>
    public static bool Requested => AutomationRequest.Read() is not null;

    /// <summary>
    /// Starts the endpoint when the process asks for one (<see cref="Requested"/>), from its own command line and
    /// environment. Call it on the UI thread once Avalonia is set up and before the first window shows, as the first
    /// line of <c>OnFrameworkInitializationCompleted</c>: it also waits for a debugger with <c>--wait-for-debugger</c>.
    /// The endpoint finds the app's main window by itself and stops when the process exits. Calling it again returns the
    /// same endpoint.
    /// </summary>
    /// <param name="options">How it behaves.</param>
    /// <param name="configure">
    /// Called before it takes calls, to add the app's services and adapters (<see cref="AddService{T}"/>,
    /// <see cref="Adapters"/>).
    /// </param>
    /// <returns>The endpoint, or null when the process does not ask for one.</returns>
    public static AvaloniaAutomationEndpoint? Start(EndpointOptions? options = null, Action<AvaloniaAutomationEndpoint>? configure = null)
    {
        if (Current is { } started)
            return started;
        AutomationRequest.WaitForDebugger();
        if (AutomationRequest.Read() is not { } request)
            return null;
        request.PassToChildren();
        AvaloniaAutomationEndpoint endpoint = new(request.Port, options ?? new EndpointOptions());
        try
        {
            endpoint.Configure(new AutomationSettings(request.Input, request.Speed is { } speed ? Pace.Of(speed).Factor : null));
            endpoint.Windows = request.Windows;
            if (request.Windows == AppWindows.Background)
            {
                ForegroundLock.Enabled = true;
                endpoint.KeepBehind(true);
                // Startup dialogs and the main window do not take the foreground either.
                endpoint._startLock = ForegroundLock.Hold();
            }
            // Before any window shows, so that the first is seen.
            Window.WindowOpenedEvent.AddClassHandler<Window>((window, _) => endpoint.Opened(window), handledEventsToo: true);
            Visual.IsVisibleProperty.Changed.AddClassHandler<Window>(
                (window, _) =>
                {
                    endpoint.Showing(window);
                    endpoint.FindMainWindow();
                    endpoint.WindowsChanged();
                }
            );
            if (Application.Current?.ApplicationLifetime is IControlledApplicationLifetime lifetime)
                lifetime.Exit += (_, _) => endpoint.Stop();
            configure?.Invoke(endpoint);
            if (request.PortFile is { } file)
                File.WriteAllText(file, endpoint.Port.ToString(CultureInfo.InvariantCulture), Encoding.ASCII);
            endpoint.Listen();
        }
        catch
        {
            endpoint.Stop();
            throw;
        }
        Current = endpoint;
        return endpoint;
    }

    /// <summary>
    /// The app's main window, found by the endpoint: the desktop lifetime's main window when the app set one, otherwise
    /// the first window opened that is not a dialog and has no owner (after any startup dialogs); once it closes, the
    /// next such window. Null until one opens. On the UI thread.
    /// </summary>
    public Window? MainWindow => _main;

    /// <summary>The main window when shown, otherwise the newest window shown. On the UI thread.</summary>
    internal Window? CurrentWindow =>
        _main is { IsVisible: true } main ? main : Elements.Windows().FirstOrDefault(window => window.IsVisible);

    /// <summary>How the app was launched (<see cref="ProtocolInfo.WindowsOption"/>).</summary>
    internal AppWindows Windows { get; private set; } = AppWindows.Front;

    /// <summary>A window about to show while the app starts in the background: shown without taking the keyboard.</summary>
    private void Showing(Window window)
    {
        if (window.IsVisible && _startLock is not null && !window.IsActive)
        {
            window.ShowActivated = false;
            Behind.PutBehindForeground(window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero);
        }
    }

    private void Opened(Window window)
    {
        if (!_opened.Contains(window))
        {
            _opened.Add(window);
            window.Closed += (_, _) => Closed(window);
        }
        FindMainWindow();
        WindowsChanged();
    }

    private void Closed(Window window)
    {
        WindowsChanged();
        _opened.Remove(window);
        if (ReferenceEquals(_main, window))
        {
            _main = null;
            Elements.Main = null;
            FindMainWindow();
        }
    }

    /// <summary>
    /// Looks for the main window when there is none, or when the one found is hidden (a splash screen that was hidden,
    /// not closed) and another window shows, or when the app's own main window shows after another was found. On the UI
    /// thread.
    /// </summary>
    private void FindMainWindow()
    {
        Window? given =
            Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: { IsVisible: true } set }
            && _opened.Contains(set)
                ? set
                : null;
        if (_main is { IsVisible: true } && (given is null || given == _main))
            return;
        Window? chosen = given ?? _opened.FirstOrDefault(window => window.IsVisible && window.Owner is null && !window.IsDialog);
        // A main window hidden for a while (to the tray) stays the main window until another one shows.
        if (chosen is null || chosen == _main)
            return;
        _main = chosen;
        Elements.Main = chosen;
        IDisposable? starting = _startLock;
        if (starting is not null)
        {
            // What the app does as it starts (activating its window) does not take the foreground either.
            _startLock = null;
            _shown = starting;
        }
        DispatcherTimer.RunOnce(
            () =>
            {
                starting?.Dispose();
                Started();
            },
            TimeSpan.FromSeconds(2)
        );
    }

    /// <summary>
    /// Whether anything is watched: while a driver is connected, and as the app starts. With neither, the endpoint only
    /// listens: no hooks or timers of its own run in the app.
    /// </summary>
    private bool WatchWanted
    {
        get
        {
            if (_starting)
                return true;
            lock (_events)
                return _connections.Count > 0;
        }
    }

    /// <summary>Raised on the UI thread when no driver is connected: what a driver left on (a recording) is ended.</summary>
    internal event Action? NoDriver;

    /// <summary>Starts or stops watching the app as <see cref="WatchWanted"/> says. On the UI thread.</summary>
    private void UpdateWatching()
    {
        if (_stop.IsCancellationRequested)
            return;
        bool connected;
        lock (_events)
            connected = _connections.Count > 0;
        if (!connected)
            NoDriver?.Invoke();
        bool wanted = WatchWanted;
        if (wanted == _watching)
            return;
        _watching = wanted;
        KeepBehind(wanted);
        if (!wanted)
            return;
        if (_watchedBefore)
        {
            // What opened and closed while nobody watched is not news to the driver that connects now.
            _titles = WindowsNow();
            Visuals.FollowWindows();
        }
        else
            WatchWindows();
        _watchedBefore = true;
    }

    /// <summary>Keeps an app launched in the background behind the window in front, or stops. On the UI thread.</summary>
    private void KeepBehind(bool kept)
    {
        if (Windows != AppWindows.Background)
            return;
        if (kept)
        {
            if (OperatingSystem.IsWindows())
                PopupsBehind.Install();
            ForegroundLock.Watch();
        }
        else
        {
            if (OperatingSystem.IsWindows())
                PopupsBehind.Uninstall();
            ForegroundLock.Unwatch();
        }
    }

    /// <summary>The app has started: from now on it is watched only while a driver is connected. On the UI thread.</summary>
    private void Started()
    {
        if (!_starting)
            return;
        _starting = false;
        // An app that keeps a startup dialog open, or shows no main window, does not keep the foreground locked.
        _startLock?.Dispose();
        _startLock = null;
        UpdateWatching();
    }

    /// <summary>A window opened, closed, showed or hid: looked at once the burst of changes is over, when watched.</summary>
    private void WindowsChanged()
    {
        if (!_watching || Interlocked.Exchange(ref _watchQueued, 1) != 0)
            return;
        Dispatcher.UIThread.Post(
            () =>
            {
                Volatile.Write(ref _watchQueued, 0);
                if (_watching)
                    WatchWindows();
            },
            DispatcherPriority.Background
        );
    }

    /// <summary>How it behaves.</summary>
    public EndpointOptions Options { get; }

    /// <summary>The port it listens on, on 127.0.0.1.</summary>
    public int Port { get; }

    /// <summary>The app's own adapters, for controls that do not say what they can do; they come first.</summary>
    public AdapterRegistry Adapters { get; } = new();

    /// <summary>How it acts and shows its actions now.</summary>
    public AutomationSettings Settings
    {
        get
        {
            lock (_events)
                return _settings;
        }
    }

    internal AutomationVisuals Visuals { get; }

    internal string AppName => Options.AppName ?? Assembly.GetEntryAssembly()?.GetName().Name ?? "app";

    /// <summary>The step the driver is at: beside the cursor and in the frame's tag.</summary>
    internal void Caption(string? text) => _ui.Post(() => Visuals.Step(text));

    /// <summary>The frame shows while a driver that acts is connected, unless turned off.</summary>
    private void ShowFrame()
    {
        bool shown;
        lock (_events)
            shown = _connections.Any(connection => !_observers.Contains(connection)) && _settings.ShowFrame != false;
        _ui.Post(() => Visuals.ShowFrame(shown));
    }

    /// <summary>How long a new connection may take to say it only observes, before the frame shows for it.</summary>
    private static readonly TimeSpan ObserveWithin = TimeSpan.FromMilliseconds(300);

    private async Task ShowFrameAfterObserveAsync()
    {
        try
        {
            await Task.Delay(ObserveWithin, _stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        ShowFrame();
    }

    /// <summary>A driver connected or went away: watching follows.</summary>
    private void ConnectionsChanged()
    {
        ShowFrame();
        _ui.Post(UpdateWatching);
    }

    /// <summary>Changes how it acts and shows its actions (null fields stay as they are); all of them now.</summary>
    public AutomationSettings Configure(AutomationSettings change)
    {
        AutomationSettings now;
        lock (_events)
        {
            _settings = new AutomationSettings(
                change.Input ?? _settings.Input,
                Math.Max(0, change.Pace ?? _settings.Pace ?? 0),
                change.ShowFrame ?? _settings.ShowFrame
            );
            now = _settings;
        }
        ShowFrame();
        Visuals.SetPace(new Pace(now.Pace ?? 0));
        return now;
    }

    /// <summary>
    /// Adds a service of the app's own, served under <paramref name="prefix"/> on connections made from now on: its
    /// <typeparamref name="T"/> methods, called through a proxy of <typeparamref name="T"/> by the driver.
    /// </summary>
    [RequiresDynamicCode("The service's calls are found by reflection.")]
    public void AddService<T>(string prefix, T implementation)
        where T : class
    {
        RpcTargetMetadata contract = RpcTargetMetadata.FromInterface(typeof(T));
        lock (_services)
            _services.Add((prefix, contract, implementation));
    }

    internal IReadOnlyList<string> ServiceNames()
    {
        lock (_services)
            return [.. _services.Select(service => service.Prefix)];
    }

    /// <summary>Records an error of the app's, for tests to find; drivers get it as an event at once.</summary>
    public void ReportError(string source, string message)
    {
        lock (_errors)
        {
            _errors.Add(new ErrorInfo(++_errorNumber, DateTimeOffset.UtcNow, source, message));
            if (_errors.Count > ErrorsKept)
                _errors.RemoveRange(0, _errors.Count - ErrorsKept);
        }
        Publish("error", $"[{source}] {message}");
    }

    /// <summary>How many of the app's errors are kept, the newest.</summary>
    private const int ErrorsKept = 1000;

    /// <summary>
    /// Tells the drivers that something happened, as it happens (<see cref="AppEvent"/>): a kind of the app's own
    /// (<c>loaded</c>, <c>connected</c>, <c>log</c>…) and what, in words. Drivers keep them in their run's timeline.
    /// </summary>
    public void Publish(string kind, string text)
    {
        AppEvent happened = new(DateTimeOffset.UtcNow, kind, text);
        List<JsonRpc> connections;
        lock (_events)
        {
            // Kept for drivers: as the app starts, for the driver that launched it, and while one is connected.
            if (_connections.Count == 0 && !_starting)
                return;
            _events.Add(happened);
            if (_events.Count > 10000)
                _events.RemoveRange(0, 1000);
            connections = [.. _connections];
        }
        foreach (JsonRpc connection in connections)
            _ = NotifyAsync(connection, happened);
    }

    private static async Task NotifyAsync(JsonRpc connection, AppEvent happened)
    {
        try
        {
            await connection.NotifyAsync(ProtocolInfo.EventMethod, happened).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is ObjectDisposedException or ConnectionLostException or IOException)
        {
            // That driver went away.
        }
    }

    internal IReadOnlyList<AppEvent> Events(int last)
    {
        lock (_events)
            return last > 0 && last < _events.Count ? _events.GetRange(_events.Count - last, last) : [.. _events];
    }

    /// <summary>The windows shown now, with their titles.</summary>
    private static Dictionary<Window, string> WindowsNow()
    {
        Dictionary<Window, string> now = [];
        foreach (Window window in Elements.Windows().Where(window => window.IsVisible))
            now[window] = window.Title is { Length: > 0 } title ? title : window.GetType().Name;
        return now;
    }

    /// <summary>Windows opened and closed since the last look, as events; the frame on each. On the UI thread.</summary>
    private void WatchWindows()
    {
        Dictionary<Window, string> now = WindowsNow();
        foreach (KeyValuePair<Window, string> opened in now.Where(each => !_titles.ContainsKey(each.Key)))
            Publish(opened.Key.IsDialog ? "dialog" : "opened", opened.Value);
        foreach (KeyValuePair<Window, string> closed in _titles.Where(each => !now.ContainsKey(each.Key)))
            Publish("closed", closed.Value);
        _titles = now;
        // Windows opened before the endpoint started, the oldest first.
        foreach (Window window in now.Keys.Reverse().Where(window => !_opened.Contains(window)))
            Opened(window);
        Visuals.FollowWindows();
    }

    /// <summary>
    /// Says the app is busy with something (loading, saving, a search) until the result is disposed: waiting for the app
    /// to be idle waits for it too.
    /// </summary>
    public IDisposable Busy(string what)
    {
        int id;
        lock (_busy)
        {
            id = ++_nextBusy;
            _busy[id] = what;
        }
        return new BusyToken(this, id);
    }

    internal bool IsBusy
    {
        get
        {
            lock (_busy)
                return _busy.Count > 0;
        }
    }

    internal string BusyWith
    {
        get
        {
            lock (_busy)
                return string.Join(", ", _busy.Values);
        }
    }

    internal IReadOnlyList<ErrorInfo> Errors(long after)
    {
        lock (_errors)
        {
            ReadErrorLog();
            return [.. _errors.Where(error => error.Number > after)];
        }
    }

    /// <summary>What the error log gained since it was last read, as one error.</summary>
    private void ReadErrorLog()
    {
        if (Options.ErrorLog is not { } log || !File.Exists(log))
            return;
        using FileStream file = new(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long end = file.Length;
        // A log that was emptied or rotated starts again.
        if (end < _errorLogRead)
            _errorLogRead = 0;
        if (end == _errorLogRead)
            return;
        file.Seek(_errorLogRead, SeekOrigin.Begin);
        using StreamReader reader = new(file);
        string text = reader.ReadToEnd().Trim();
        _errorLogRead = end;
        if (text.Length == 0)
            return;
        _errors.Add(new ErrorInfo(++_errorNumber, DateTimeOffset.UtcNow, Path.GetFileName(log), text));
        if (_errors.Count > ErrorsKept)
            _errors.RemoveRange(0, _errors.Count - ErrorsKept);
    }

    private void OnUnhandled(object sender, UnhandledExceptionEventArgs e) =>
        ReportError("unhandled", e.ExceptionObject is Exception exception ? $"{exception.GetType().Name}: {exception.Message}" : "unknown");

    private void OnDispatcherUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e) =>
        ReportError("unhandled", $"{e.Exception.GetType().Name}: {e.Exception.Message}");

    private void OnProcessExit(object? sender, EventArgs e) => Stop();

    /// <summary>
    /// Stops taking calls and deletes the endpoint's entry in the registry: as the app exits, or when it failed to start.
    /// </summary>
    private void Stop()
    {
        if (_stop.IsCancellationRequested)
            return;
        _stop.Cancel();
        // The foreground lock is not left held by an app that ends while it starts.
        _startLock?.Dispose();
        _shown?.Dispose();
        try
        {
            if (_registration is not null)
                File.Delete(_registration);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Its host deletes entries of processes that ended.
        }
        if (Dispatcher.UIThread.CheckAccess())
        {
            _watching = false;
            KeepBehind(false);
            _service.Dispose();
            Visuals.Dispose();
        }
        AppDomain.CurrentDomain.UnhandledException -= OnUnhandled;
        AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
        Dispatcher.UIThread.UnhandledException -= OnDispatcherUnhandled;
        _listener.Stop();
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is ObjectDisposedException or SocketException or InvalidOperationException)
            {
                return;
            }
            _ = Task.Run(() => ServeAsync(client));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            client.NoDelay = true;
            NetworkStream stream = client.GetStream();
            SystemTextJsonFormatter formatter = Rpc.Formatter();
            using JsonRpc rpc = new(new HeaderDelimitedMessageHandler(stream, stream, formatter));
            lock (_services)
            {
                foreach ((string prefix, RpcTargetMetadata contract, object implementation) in _services)
                {
                    rpc.AddLocalRpcTarget(
                        contract,
                        implementation,
                        new JsonRpcTargetOptions { MethodNameTransform = CommonMethodNameTransforms.Prepend(ProtocolInfo.Prefix(prefix)) }
                    );
                }
            }
            rpc.AddLocalRpcMethod(
                ProtocolInfo.ObserveMethod,
                new Action(() =>
                {
                    lock (_events)
                        _observers.Add(rpc);
                    ShowFrame();
                })
            );
            // Watching starts before the driver's first call is taken.
            lock (_events)
                _connections.Add(rpc);
            _ui.Post(UpdateWatching);
            // The frame waits for the one that only looks to say so: it is not drawn for it.
            _ = ShowFrameAfterObserveAsync();
            rpc.StartListening();
            using (_stop.Token.Register(rpc.Dispose))
            {
                try
                {
                    await rpc.Completion.ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException)
                {
                    // The driver went away, or the endpoint stopped.
                }
                finally
                {
                    lock (_events)
                    {
                        _connections.Remove(rpc);
                        _observers.Remove(rpc);
                    }
                    if (!_stop.IsCancellationRequested)
                        ConnectionsChanged();
                }
            }
        }
    }

    private sealed class BusyToken(AvaloniaAutomationEndpoint endpoint, int id) : IDisposable
    {
        public void Dispose()
        {
            lock (endpoint._busy)
                endpoint._busy.Remove(id);
        }
    }
}
