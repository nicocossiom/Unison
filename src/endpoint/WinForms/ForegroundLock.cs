using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace Unison.Endpoint;

/// <summary>
/// Keeps an app launched in the background from taking the foreground while the endpoint acts on it, and while it starts.
/// </summary>
/// <remarks>
/// A program started by the one in front (a test run from a terminal), or any program after the person has left the
/// computer alone a while, may take the foreground: then a control taking the focus, a dialog opening or a window
/// maximized makes the app the window in front, and the person's typing goes to it. Windows lets such a program lock the
/// foreground (<c>LockSetForegroundWindow</c>): while it holds the lock, activating its windows activates them for the app
/// only, and the window in front stays. The lock is held only while an action runs (or the app starts) and only when it
/// could be taken, which is exactly when the app could have taken the foreground; the person's own clicks and Alt still
/// change the foreground meanwhile, as Windows always lets them. After a while without input Windows lets any program take
/// the foreground, lock or not, and a window the app activates after an action (an owner when its dialog closes) is not
/// held either: whenever the app takes the foreground by itself, rather than a person bringing it up, it is handed straight
/// back to the window that had it.
/// </remarks>
internal static class ForegroundLock
{
    private const uint Lock = 1;
    private const uint Unlock = 2;

    private const uint ForegroundChanged = 3;

    private static readonly uint Self = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
    private static readonly WinEventProc Changed = OnForeground;
    private static readonly object StateLock = new();

    // The state below is read and written under StateLock only: actions, the hook's callbacks and the timer all change it.
    private static int _held;
    private static bool _locked;
    private static IntPtr _watch;
    private static IntPtr _before;
    private static Timer? _check;

    private const string MarkerPrefix = @"Local\Unison.Background.";
    private static EventWaitHandle? _marker;
    private static bool _enabled;

    /// <summary>Whether the app was launched in the background, where actions hold the lock.</summary>
    public static bool Enabled
    {
        get => _enabled;
        set
        {
            _enabled = value;
            // Other apps launched in the background find this one by the marker: it is not a window to hand the foreground to.
            if (value && _marker is null && RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                _marker = new EventWaitHandle(false, EventResetMode.ManualReset, MarkerPrefix + Self);
        }
    }

    /// <summary>
    /// Watches the foreground until <see cref="Unwatch"/>: when the app takes it without a person's input, it goes back to
    /// the window that had it. On the UI thread, which is told from its message loop.
    /// </summary>
    public static void Watch()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return;
        lock (StateLock)
        {
            if (_watch != IntPtr.Zero)
                return;
            IntPtr front = GetForegroundWindow();
            GetWindowThreadProcessId(front, out uint frontProcess);
            if (!IsBackgroundApp(frontProcess))
                _before = front;
            _watch = SetWinEventHook(ForegroundChanged, ForegroundChanged, IntPtr.Zero, Changed, 0, 0, 0);
            // Not every activation is told (an owner activated as its dialog closes): looked at ten times a second too.
            _check = new Timer(_ => CheckForeground(), null, 100, 100);
        }
    }

    /// <summary>Stops watching the foreground. On the UI thread that watched it.</summary>
    public static void Unwatch()
    {
        lock (StateLock)
        {
            if (_watch == IntPtr.Zero)
                return;
            UnhookWinEvent(_watch);
            _watch = IntPtr.Zero;
            _check?.Dispose();
            _check = null;
        }
    }

    private static void OnForeground(IntPtr hook, uint kind, IntPtr window, int objectId, int childId, uint thread, uint time)
    {
        if (window == IntPtr.Zero)
            return;
        GetWindowThreadProcessId(window, out uint process);
        if (process != Self)
        {
            if (!IsBackgroundApp(process))
                lock (StateLock)
                    _before = window;
            return;
        }
        if (!Enabled || ByPerson())
            return;
        HandBack();
    }

    /// <summary>
    /// Whether a process is another app launched in the background. Its windows are never the ones that "had" the
    /// foreground: two such apps taking it in turn would otherwise hand it back to each other without end, each
    /// deactivating the other's window and closing its pop-ups.
    /// </summary>
    private static bool IsBackgroundApp(uint process)
    {
        if (process == 0 || process == Self)
            return false;
#pragma warning disable CA1416 // Only called once the foreground is watched, which happens on Windows alone.
        if (!EventWaitHandle.TryOpenExisting(MarkerPrefix + process, out EventWaitHandle? other))
            return false;
#pragma warning restore CA1416
        other.Dispose();
        return true;
    }

    private static void CheckForeground()
    {
        // A tick that was already running when the watch ended does nothing.
        lock (StateLock)
        {
            if (_watch == IntPtr.Zero)
                return;
        }
        IntPtr now = GetForegroundWindow();
        GetWindowThreadProcessId(now, out uint process);
        if (Enabled && process == Self && !ByPerson())
            HandBack();
    }

    /// <summary>The foreground back to the window that had it.</summary>
    private static void HandBack()
    {
        IntPtr before;
        lock (StateLock)
            before = _before;
        if (before == IntPtr.Zero || !IsWindow(before))
            return;
        // The app's own lock would keep the foreground where it is now: let go of it for the hand back.
        bool unlocked;
        lock (StateLock)
        {
            unlocked = _locked;
            if (unlocked)
                LockSetForegroundWindow(Unlock);
        }
        SetForegroundWindow(before);
        if (!unlocked)
            return;
        lock (StateLock)
        {
            // Only while an action still holds it: one that ended meanwhile has let go for good.
            _locked = _held > 0 && LockSetForegroundWindow(Lock);
        }
    }

    /// <summary>
    /// Whether a person brought the app to the front: from the taskbar or the task switcher, with Alt held, or by a click
    /// on one of its windows (a mouse button held over it). Anything else is the app doing it by itself.
    /// </summary>
    private static bool ByPerson()
    {
        IntPtr before;
        lock (StateLock)
            before = _before;
        if (before != IntPtr.Zero && Array.IndexOf(ShellClasses, ClassOf(before)) >= 0)
            return true;
        if ((GetAsyncKeyState(0x12) & 0x8000) != 0)
            return true;
        // A click: a button still held as Windows tells of the change.
        if ((GetAsyncKeyState(0x01) & 0x8000) == 0 && (GetAsyncKeyState(0x02) & 0x8000) == 0 && (GetAsyncKeyState(0x04) & 0x8000) == 0)
            return false;
        // The cursor as Windows has it, not as the app's posted input answers it (VirtualMouse).
        CursorInfo cursor = new() { Size = (uint)Marshal.SizeOf<CursorInfo>() };
        if (!GetCursorInfo(ref cursor))
            return false;
        GetWindowThreadProcessId(WindowFromPhysicalPoint(cursor.At), out uint under);
        return under == Self;
    }

    private static readonly string[] ShellClasses =
    [
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "XamlExplorerHostIslandWindow",
        "MultitaskingViewFrame",
        "TaskSwitcherWnd",
        "ForegroundStaging",
    ];

    private static string ClassOf(IntPtr window)
    {
        System.Text.StringBuilder name = new(256);
        GetClassName(window, name, name.Capacity);
        return name.ToString();
    }

    /// <summary>Holds the lock until disposed; nesting holds it once.</summary>
    public static IDisposable Hold()
    {
        if (!Enabled || !RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return Held.None;
        lock (StateLock)
        {
            if (++_held == 1)
                _locked = LockSetForegroundWindow(Lock);
        }
        return new Held();
    }

    private sealed class Held : IDisposable
    {
        public static readonly IDisposable None = new Nothing();
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
                return;
            lock (StateLock)
            {
                if (--_held == 0 && _locked)
                {
                    _locked = false;
                    LockSetForegroundWindow(Unlock);
                }
            }
        }

        private sealed class Nothing : IDisposable
        {
            public void Dispose() { }
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LockSetForegroundWindow(uint code);

    private delegate void WinEventProc(IntPtr hook, uint kind, IntPtr window, int objectId, int childId, uint thread, uint time);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWinEvent(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(
        uint first,
        uint last,
        IntPtr module,
        WinEventProc proc,
        uint process,
        uint thread,
        uint flags
    );

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, System.Text.StringBuilder name, int capacity);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorInfo
    {
        public uint Size;
        public uint Flags;
        public IntPtr Cursor;
        public Point At;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorInfo(ref CursorInfo info);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPhysicalPoint(Point point);
}
