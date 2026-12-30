using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Unison.Protocol;
using StreamJsonRpc;

namespace Unison.Endpoint.WinForms;

/// <summary>How an endpoint behaves.</summary>
public sealed class EndpointOptions
{
    /// <summary>The app's name in <see cref="EndpointInfo.App"/>; the product name when null.</summary>
    public string? AppName { get; set; }

    /// <summary>How long calls wait for their target when they do not say; 5 s by default.</summary>
    public TimeSpan DefaultTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>A log file the app writes its errors to: what it gets after the endpoint starts is in <c>ErrorsAsync</c>.</summary>
    public string? ErrorLog { get; set; }
}

/// <summary>
/// Where a Windows Forms app can be reached for automation: a JSON-RPC server on the loopback address only, serving
/// <see cref="IUiAutomation"/> (any app's windows and controls) and the services the app adds with
/// <see cref="AddService{T}"/>. Off unless the process asks for it; the app starts it with <see cref="Start"/>, and it
/// lasts as long as the process.
/// </summary>
public sealed class AutomationEndpoint
{
    private const uint ObjectCreate = 0x8000;
    private const uint ObjectDestroy = 0x8001;
    private const uint ObjectHide = 0x8003;

    private readonly AutomationRequest _request;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<(string Prefix, Type Contract, object Implementation)> _services = [];
    private readonly List<ErrorInfo> _errors = [];
    private long _errorLogRead;
    private long _errorNumber;
    private readonly Dictionary<int, string> _busy = [];
    private readonly List<JsonRpc> _connections = [];
    private readonly HashSet<JsonRpc> _observers = [];
    private readonly List<AppEvent> _events = [];
    private readonly WinEventProc _windowEvents;
    private AutomationSettings _settings = new(InputMode.Direct, 0, true);
    private UiThread _ui = null!;
    private UiAutomationService _service = null!;
    private Frame _frame = null!;
    private IntPtr _hook;
    private IntPtr _firstWindowHook;
    private bool _ready;
    private volatile bool _starting;
    private bool _watching;
    private bool _watchedBefore;
    private int _watchQueued;
    private Form? _main;
    private IDisposable? _startLock;
    private IDisposable? _shown;
    private System.Threading.Timer? _startCap;
    private int _uiThread;
    private int _nextBusy;

    private AutomationEndpoint(AutomationRequest request, EndpointOptions options)
    {
        _request = request;
        Options = options;
        Windows = request.Windows;
        _listener = new TcpListener(IPAddress.Loopback, request.Port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _errorLogRead = options.ErrorLog is { } log && File.Exists(log) ? new FileInfo(log).Length : 0;
        _windowEvents = OnWindowEvent;
        AppDomain.CurrentDomain.UnhandledException += OnUnhandled;
        // Not on Application.ApplicationExit: an app may run a message loop after another (a login form's, then its main form's).
        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
    }

    /// <summary>The endpoint of the process; null until <see cref="Start"/> starts one.</summary>
    public static AutomationEndpoint? Current { get; private set; }

    /// <summary>
    /// Whether the process asks for an endpoint: its command line has <c>--automation-port N</c> or its environment
    /// <see cref="ProtocolInfo.EnabledVariable"/>.
    /// </summary>
    public static bool Requested => AutomationRequest.Read() is not null;

    /// <summary>
    /// Starts the endpoint when the process asks for one (<see cref="Requested"/>), from its own command line and
    /// environment. Call it first thing in <c>Main</c>, on the UI thread, before any window or control is made: it also
    /// waits for a debugger with <c>--wait-for-debugger</c> and starts DPI emulation with <c>--emulate-dpi N</c>. The
    /// endpoint takes calls once the app's first window exists, finds the app's main window by itself and lasts as long
    /// as the process. Calling it again returns the same endpoint.
    /// </summary>
    /// <param name="options">How it behaves.</param>
    /// <param name="configure">
    /// Called before it takes calls, to add the app's services and adapters (<see cref="AddService{T}"/>,
    /// <see cref="Adapters"/>).
    /// </param>
    /// <returns>The endpoint, or null when the process does not ask for one.</returns>
    public static AutomationEndpoint? Start(EndpointOptions? options = null, Action<AutomationEndpoint>? configure = null)
    {
        if (Current is { } started)
            return started;
        AutomationRequest.WaitForDebugger();
        DpiEmulation.StartIfRequested(Environment.GetCommandLineArgs());
        if (AutomationRequest.Read() is not { } request)
            return null;
        request.PassToChildren();
        AutomationEndpoint endpoint = new(request, options ?? new EndpointOptions());
        try
        {
            endpoint._uiThread = Environment.CurrentManagedThreadId;
            endpoint._starting = true;
            if (request.Windows == AppWindows.Background)
            {
                ForegroundLock.Enabled = true;
                // Startup dialogs and the main window do not take the foreground either.
                endpoint.KeepBehind(true);
                endpoint._startLock = ForegroundLock.Hold();
                // Not held for longer than the app takes to start, whether or not a window ever shows.
                endpoint._startCap = new System.Threading.Timer(
                    _ => Interlocked.Exchange(ref endpoint._startLock, null)?.Dispose(),
                    null,
                    StartingAtMost,
                    Timeout.InfiniteTimeSpan
                );
            }
            endpoint._settings = new AutomationSettings(
                request.Input ?? endpoint._settings.Input,
                request.Speed is { } speed ? Pace.Of(speed).Factor : endpoint._settings.Pace,
                endpoint._settings.ShowFrame
            );
            configure?.Invoke(endpoint);
            endpoint.WhenFirstWindow();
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
    /// The endpoint's own windows (its marshalling control, cursor, keys and frame) wait for the app's first window:
    /// Windows Forms refuses some settings once any window exists (<c>SetCompatibleTextRenderingDefault</c>,
    /// <c>SetHighDpiMode</c>), and the app makes them after <see cref="Start"/>.
    /// </summary>
    private void WhenFirstWindow()
    {
        // Started late, once the app has windows: at once.
        if (Application.OpenForms.Count > 0 || Native.ProcessWindows().Count > 0)
        {
            Ready();
            return;
        }
        // Told from the UI thread's message loop, whichever runs first: a dialog's, a message box's or the application's.
        _firstWindowHook = SetWinEventHook(
            ObjectCreate,
            ObjectCreate,
            IntPtr.Zero,
            _windowEvents,
            (uint)System.Diagnostics.Process.GetCurrentProcess().Id,
            GetCurrentThreadId(),
            0
        );
    }

    /// <summary>Makes the endpoint's windows and starts taking calls. On the UI thread, once.</summary>
    private void Ready()
    {
        if (_ready || _stop.IsCancellationRequested)
            return;
        _ready = true;
        if (_firstWindowHook != IntPtr.Zero)
        {
            UnhookWinEvent(_firstWindowHook);
            _firstWindowHook = IntPtr.Zero;
        }
        _ui = new UiThread();
        Pointer = new Pointer(_ui, Owns);
        KeyCast = new KeyCast(Owns);
        _frame = new Frame(() => CurrentWindow, Owns);
        _ui.LateFailure += exception => ReportError("action", $"{exception.GetType().Name}: {exception.Message}");
        _service = new UiAutomationService(this, _ui);
        lock (_services)
            _services.Insert(0, (ProtocolInfo.UiService, typeof(IUiAutomation), _service));
        Configure(new AutomationSettings(null, null));
        UpdateWatching();
        // Watched as the app starts, for a while at most when its main window does not show.
        System.Windows.Forms.Timer started = new() { Interval = (int)StartingAtMost.TotalMilliseconds };
        started.Tick += (_, _) =>
        {
            started.Dispose();
            Started();
        };
        started.Start();
        if (_request.PortFile is { } file)
            File.WriteAllText(file, Port.ToString(CultureInfo.InvariantCulture), Encoding.ASCII);
        Listen();
    }

    private void Listen()
    {
        // Written down for the computer's host and drivers, which find apps started by hand or by other apps this way.
        try
        {
            using System.Diagnostics.Process self = System.Diagnostics.Process.GetCurrentProcess();
            _registration = EndpointRegistry.Register(
                new RunningApp(
                    Options.AppName ?? Application.ProductName,
                    self.Id,
                    Port,
                    self.MainModule?.FileName ?? "",
                    false,
                    null,
                    EndpointRegistry.ParentProcessId()
                )
            );
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _registration = null;
        }
        _ = Task.Run(AcceptAsync);
    }

    /// <summary>How long the endpoint watches the app as it starts when no driver is connected and no main window shows.</summary>
    private static readonly TimeSpan StartingAtMost = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The app's main window, found by the endpoint: the first visible top-level form that is not modal and has no owner
    /// (the one <c>Application.Run</c> shows, after any startup dialogs); once it closes, the next such form. Null until
    /// one shows. On the UI thread.
    /// </summary>
    public Form? MainWindow
    {
        get
        {
            FindMainWindow();
            return _main is { IsDisposed: false } main ? main : null;
        }
    }

    // Accessed on the UI thread. Startup dialogs can be driven before the main window shows.
    internal Form? CurrentWindow
    {
        get
        {
            FindMainWindow();
            return _main is { IsDisposed: false, Visible: true } main
                ? main
                : OwnForms().LastOrDefault(form => form.Visible && !form.IsDisposed);
        }
    }

    /// <summary>
    /// Whether anything is watched: while a driver is connected, and as the app starts. With neither, the endpoint only
    /// listens: no hooks, filters or timers of its own run in the app.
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
        _service.Input.Enabled = connected;
        if (!connected)
            NoDriver?.Invoke();
        bool wanted = WatchWanted;
        if (wanted == _watching)
            return;
        _watching = wanted;
        if (!wanted)
        {
            if (_hook != IntPtr.Zero)
                UnhookWinEvent(_hook);
            _hook = IntPtr.Zero;
            KeepBehind(false);
            return;
        }
        // Windows shown, hidden and destroyed, as it happens: a dialog may last less than any polling would see.
        _hook = SetWinEventHook(
            ObjectDestroy,
            ObjectHide,
            IntPtr.Zero,
            _windowEvents,
            (uint)System.Diagnostics.Process.GetCurrentProcess().Id,
            0,
            0
        );
        KeepBehind(true);
        if (_watchedBefore)
        {
            // What opened and closed while nobody watched is not news to the driver that connects now.
            _titles = WindowsNow();
            FindMainWindow();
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
            PopupsBehind.Install();
            ForegroundLock.Watch();
        }
        else
        {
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
        Interlocked.Exchange(ref _startLock, null)?.Dispose();
        UpdateWatching();
    }

    /// <summary>The forms of the UI thread: one made on another thread (a splash screen's) is not to be read from here.</summary>
    private static IEnumerable<Form> OwnForms() =>
        Application.OpenForms.Cast<Form>().ToArray().Where(form => form.IsHandleCreated && !form.InvokeRequired);

    /// <summary>Whether a form is one the app's main window can be.</summary>
    private bool CanBeMain(Form form) =>
        form is { IsDisposed: false, Visible: true, Modal: false, TopLevel: true, Owner: null, IsMdiChild: false } && !Owns(form.Handle);

    /// <summary>
    /// Looks for the main window when there is none, or when the one found is hidden (a splash screen or a login that
    /// was hidden, not closed) and another form shows. On the UI thread.
    /// </summary>
    private void FindMainWindow()
    {
        if (_main is { IsDisposed: false, Visible: true })
            return;
        Form? chosen = OwnForms().FirstOrDefault(CanBeMain);
        // A main window hidden for a while (to the tray) stays the main window until another one shows.
        if (chosen is null || chosen == _main)
            return;
        if (_main is { } previous)
            previous.FormClosed -= MainClosed;
        _main = chosen;
        Form main = chosen;
        main.FormClosed += MainClosed;
        IDisposable? starting = null;
        if (Windows == AppWindows.Background)
        {
            _ = new KeptBehind(main);
            // What the app does as it starts (activating its window) does not take the foreground either.
            starting = Interlocked.Exchange(ref _startLock, null) ?? ForegroundLock.Hold();
            _shown?.Dispose();
            _shown = starting;
        }
        System.Windows.Forms.Timer later = new() { Interval = 2000 };
        later.Tick += (_, _) =>
        {
            later.Dispose();
            starting?.Dispose();
            Started();
        };
        later.Start();
    }

    private void MainClosed(object? sender, FormClosedEventArgs e)
    {
        ((Form)sender!).FormClosed -= MainClosed;
        _main = null;
        _ui.Post(() =>
        {
            if (_watching)
                WatchWindows();
            else
                FindMainWindow();
        });
    }

    /// <summary>
    /// How the app was launched (<see cref="ProtocolInfo.WindowsOption"/>): in the background, its main window is kept
    /// behind the window in front, and giving a control the focus moves it inside its window without activating it.
    /// </summary>
    internal AppWindows Windows { get; }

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

    internal Pointer Pointer { get; private set; } = null!;

    /// <summary>The keys pressed and the text typed, shown beside the cursor.</summary>
    internal KeyCast KeyCast { get; private set; } = null!;

    /// <summary>How slowly it acts now, for people watching.</summary>
    internal Pace Pace => Pointer.Pace;

    /// <summary>Whether a window is one the endpoint draws in (its cursor, its keys, its frame): not the app's.</summary>
    internal bool IsFrame(IntPtr window) => _ready && _frame.Owns(window);

    internal bool Owns(IntPtr window) => _ready && (Pointer.Owns(window) || KeyCast.Owns(window) || _frame.Owns(window));

    /// <summary>The step the driver is at: beside the cursor and in the frame's tag.</summary>
    internal void Caption(string? text)
    {
        Pointer.Caption(text);
        _ui.Post(() => _frame.Step(text));
    }

    /// <summary>The frame shows while a driver is connected, unless turned off.</summary>
    private void ShowFrame()
    {
        bool shown;
        lock (_events)
            shown = _connections.Any(connection => !_observers.Contains(connection)) && _settings.ShowFrame != false;
        _ui.Post(() => _frame.Show(shown));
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
                change.Pace is { } pace ? Math.Max(0, pace) : _settings.Pace,
                change.ShowFrame ?? _settings.ShowFrame
            );
            now = _settings;
        }
        // Applied once the endpoint's windows exist.
        if (!_ready)
            return now;
        ShowFrame();
        Pace paced = new(now.Pace ?? 0);
        Pointer.SetPace(paced);
        _ui.Post(() => KeyCast.Enable(paced.Shown));
        return now;
    }

    /// <summary>
    /// Adds a service of the app's own, served under <paramref name="prefix"/> on connections made from now on: its
    /// <typeparamref name="T"/> methods, called through a proxy of <typeparamref name="T"/> by the driver.
    /// </summary>
    public void AddService<T>(string prefix, T implementation)
        where T : class
    {
        lock (_services)
            _services.Add((prefix, typeof(T), implementation));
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

    /// <summary>The app's windows now, with their titles: menus, tool tips and the endpoint's own windows left out.</summary>
    private Dictionary<IntPtr, string> WindowsNow()
    {
        // Menus, tool tips and the endpoint's own cursor come and go all the time: not events.
        Dictionary<IntPtr, string> now = [];
        foreach (IntPtr window in Native.ProcessWindows())
        {
            string type = Native.ClassOf(window);
            if (
                Owns(window)
                || Control.FromHandle(window) is ToolStripDropDown
                || type.IndexOf("tooltips", StringComparison.OrdinalIgnoreCase) >= 0
            )
                continue;
            now[window] = Native.TextOf(window) is { Length: > 0 } title ? title : type;
        }
        return now;
    }

    /// <summary>Windows opened and closed since the last look, as events. On the UI thread.</summary>
    private void WatchWindows()
    {
        Dictionary<IntPtr, string> now = WindowsNow();
        foreach (KeyValuePair<IntPtr, string> opened in now.Where(each => !_titles.ContainsKey(each.Key)))
        {
            bool dialog = Control.FromHandle(opened.Key) is Form { Modal: true } || Native.ClassOf(opened.Key) == "#32770";
            if (Control.FromHandle(opened.Key) is Form shown && ThreadExceptionText(shown) is { } thrown)
                ReportError("thread", thrown);
            Publish(dialog ? "dialog" : "opened", opened.Value);
        }
        foreach (KeyValuePair<IntPtr, string> closed in _titles.Where(each => !now.ContainsKey(each.Key)))
            Publish("closed", closed.Value);
        _titles = now;
        FindMainWindow();
    }

    /// <summary>
    /// What an unhandled exception of the UI thread says, once Windows Forms shows its own dialog for it (an app with no
    /// <c>Application.ThreadException</c> handler of its own gets that dialog): read from the dialog, which is left as it is.
    /// Null for any other form.
    /// </summary>
    private static string? ThreadExceptionText(Form form)
    {
        if (form.GetType().FullName != "System.Windows.Forms.ThreadExceptionDialog")
            return null;
        string text = form.Controls.OfType<TextBox>().Select(box => box.Text).FirstOrDefault(each => each.Length > 0) ?? form.Text;
        const string Start = "Exception Text **************";
        int from = text.IndexOf(Start, StringComparison.Ordinal);
        if (from >= 0)
            text = text.Substring(from + Start.Length);
        int to = text.IndexOf("**************", StringComparison.Ordinal);
        return (to >= 0 ? text.Substring(0, to) : text).Trim();
    }

    private Dictionary<IntPtr, string> _titles = [];
    private string? _registration;

    private delegate void WinEventProc(IntPtr hook, uint kind, IntPtr window, int objectId, int childId, uint thread, uint time);

    private void OnWindowEvent(IntPtr hook, uint kind, IntPtr window, int objectId, int childId, uint thread, uint time)
    {
        // The window itself (not a part of it), top-level, or one that was: destroyed windows have no parent to ask about.
        if (objectId != 0 || childId != 0)
            return;
        if (kind == ObjectCreate)
            DpiContext.RunLike(window, Ready);
        else if (_watching && (kind == ObjectDestroy ? _titles.ContainsKey(window) : GetAncestor(window, 2) == window))
        {
            // A burst of changes (a window and its owned windows) is looked at once.
            if (Interlocked.Exchange(ref _watchQueued, 1) == 0)
                _ui.Post(() =>
                {
                    Volatile.Write(ref _watchQueued, 0);
                    if (_watching)
                        WatchWindows();
                });
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(
        uint min,
        uint max,
        IntPtr module,
        WinEventProc callback,
        uint process,
        uint thread,
        uint flags
    );

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hook);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr window, uint flags);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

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

    private void OnProcessExit(object? sender, EventArgs e) => Stop();

    /// <summary>
    /// Stops taking calls and deletes the endpoint's entry in the registry: as the process exits, or when it failed to start.
    /// Its windows and hooks go with the process.
    /// </summary>
    private void Stop()
    {
        if (_stop.IsCancellationRequested)
            return;
        _stop.Cancel();
        // The foreground lock is not left held by an app that ends while it starts.
        _startCap?.Dispose();
        Interlocked.Exchange(ref _startLock, null)?.Dispose();
        _shown?.Dispose();
        // Hooks are the UI thread's to remove; the process takes the others with it as it ends.
        if (Environment.CurrentManagedThreadId == _uiThread)
        {
            _watching = false;
            if (_hook != IntPtr.Zero)
                UnhookWinEvent(_hook);
            _hook = IntPtr.Zero;
            if (_firstWindowHook != IntPtr.Zero)
                UnhookWinEvent(_firstWindowHook);
            _firstWindowHook = IntPtr.Zero;
            KeepBehind(false);
        }
        try
        {
            if (_registration is not null)
                File.Delete(_registration);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Its host deletes entries of processes that ended.
        }
        AppDomain.CurrentDomain.UnhandledException -= OnUnhandled;
        AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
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
                foreach ((string prefix, Type contract, object implementation) in _services)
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

    private sealed class BusyToken(AutomationEndpoint endpoint, int id) : IDisposable
    {
        public void Dispose()
        {
            lock (endpoint._busy)
                endpoint._busy.Remove(id);
        }
    }
}
