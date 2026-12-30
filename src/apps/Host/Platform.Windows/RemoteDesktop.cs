using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Unison.Machine;
using Unison.Protocol;

namespace Unison.Host;

/// <summary>Who is watching and who is controlling this computer, kept visible on its desktop.</summary>
internal static class HostPresence
{
    private static readonly object Lock = new();
    private static PresenceTag? _tag;
    private static int _viewers;
    private static string? _holder;

    public static void ViewerJoined() => Change(() => _viewers++);

    public static void ViewerLeft() => Change(() => _viewers--);

    public static void Controlled(string? holder) => Change(() => _holder = holder);

    private static void Change(Action change)
    {
        string text;
        lock (Lock)
        {
            change();
            text =
                _holder is not null ? $"Being controlled by {_holder}"
                : _viewers > 0 ? "Being viewed"
                : "";
            if (_tag is null && text.Length > 0)
                _tag = PresenceTag.Start();
        }
        _tag?.Show(text);
    }

    /// <summary>A small tag at the top of the primary monitor that clicks and focus pass through.</summary>
    private sealed class PresenceTag : Form
    {
        private const int Topmost = 0x8;
        private const int Transparent = 0x20;
        private const int ToolWindow = 0x80;
        private const int Layered = 0x80000;
        private const int NoActivate = 0x8000000;
        private readonly ManualResetEventSlim _ready = new();
        private readonly Label _label = new()
        {
            Dock = DockStyle.Fill,
            ForeColor = Color.White,
            BackColor = Color.FromArgb(0xDF, 0x00, 0x24),
            TextAlign = ContentAlignment.MiddleCenter,
            Font = new Font("Segoe UI", 10f, FontStyle.Bold),
        };

        private PresenceTag()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            Opacity = 0.92;
            Controls.Add(_label);
            HandleCreated += (_, _) => _ready.Set();
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams parameters = base.CreateParams;
                parameters.ExStyle |= Topmost | Transparent | ToolWindow | Layered | NoActivate;
                return parameters;
            }
        }

        public static PresenceTag Start()
        {
            PresenceTag? tag = null;
            ManualResetEventSlim made = new();
            Thread thread = new(() =>
            {
                tag = new PresenceTag();
                _ = tag.Handle;
                made.Set();
                Application.Run();
            })
            {
                IsBackground = true,
                Name = "Presence tag",
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            made.Wait();
            tag!._ready.Wait();
            return tag;
        }

        public void Show(string text)
        {
            try
            {
                BeginInvoke(
                    new Action(() =>
                    {
                        if (text.Length == 0)
                        {
                            Hide();
                            return;
                        }
                        _label.Text = text;
                        Rectangle screen = (Screen.PrimaryScreen ?? Screen.AllScreens[0]).Bounds;
                        int width = TextRenderer.MeasureText(text, _label.Font).Width + 32;
                        int height = _label.Font.Height + 12;
                        SetBounds(screen.Left + ((screen.Width - width) / 2), screen.Top, width, height);
                        if (!Visible)
                            base.Show();
                    })
                );
            }
            catch (InvalidOperationException)
            {
                // Closing with the host.
            }
        }
    }
}

/// <summary>The one viewer that may send input to this computer, and what it holds pressed.</summary>
internal static class HostControl
{
    private static readonly object Lock = new();
    private static readonly HashSet<int> Buttons = [];
    private static readonly HashSet<(int Scan, bool Extended)> Keys = [];
    private static object? _owner;
    private static int _onlyProcess;

    public static event Action? Changed;

    public static string? Holder { get; private set; }

    public static bool IsOwner(object connection)
    {
        lock (Lock)
            return ReferenceEquals(_owner, connection);
    }

    /// <summary>Takes control for a connection; who has it when another does.</summary>
    public static string? Take(object connection, string name, int onlyProcess)
    {
        lock (Lock)
        {
            if (_owner is not null && !ReferenceEquals(_owner, connection))
                return Holder;
            _owner = connection;
            Holder = name;
            _onlyProcess = onlyProcess;
        }
        if (onlyProcess != 0)
            Native.Raise(onlyProcess);
        HostLog.Write($"{name} took control" + (onlyProcess != 0 ? $" of process {onlyProcess}" : ""));
        HostPresence.Controlled(name);
        Changed?.Invoke();
        return null;
    }

    public static void Release(object connection)
    {
        string? was;
        lock (Lock)
        {
            if (!ReferenceEquals(_owner, connection))
                return;
            ReleaseHeldLocked();
            was = Holder;
            _owner = null;
            Holder = null;
            _onlyProcess = 0;
        }
        HostLog.Write($"{was} gave control back");
        HostPresence.Controlled(null);
        Changed?.Invoke();
    }

    /// <summary>Lets go of every key and button, when the viewer has gone silent.</summary>
    public static void ReleaseHeld(object connection)
    {
        lock (Lock)
        {
            if (ReferenceEquals(_owner, connection))
                ReleaseHeldLocked();
        }
    }

    private static void ReleaseHeldLocked()
    {
        foreach ((int scan, bool extended) in Keys.ToList())
            Native.Key(scan, extended, false);
        Keys.Clear();
        foreach (int button in Buttons.ToList())
            Native.Button(button, false);
        Buttons.Clear();
    }

    /// <summary>Applies an event of the owner, on a monitor. Dropped when it would land outside the one process allowed.</summary>
    public static void Apply(object connection, int monitor, ScreenInput input)
    {
        lock (Lock)
        {
            if (!ReferenceEquals(_owner, connection))
                return;
            Rectangle bounds = Monitor(monitor);
            Point point = new(bounds.X + Clamp(input.X, bounds.Width), bounds.Y + Clamp(input.Y, bounds.Height));
            switch (input.Kind)
            {
                case ScreenInputKind.Move:
                    if (Allowed(point))
                        Native.Move(point);
                    break;
                case ScreenInputKind.ButtonDown:
                    if (Allowed(point))
                    {
                        Native.Move(point);
                        Native.Button(input.Value, true);
                        Buttons.Add(input.Value);
                    }
                    break;
                case ScreenInputKind.ButtonUp:
                    if (Buttons.Remove(input.Value))
                        Native.Button(input.Value, false);
                    break;
                case ScreenInputKind.Wheel:
                    if (Allowed(point))
                        Native.Wheel(input.Value);
                    break;
                case ScreenInputKind.KeyDown:
                    // A click just before may still be activating the window.
                    for (int wait = 0; _onlyProcess != 0 && wait < 20 && Native.ForegroundProcess() != _onlyProcess; wait++)
                        Thread.Sleep(10);
                    if (_onlyProcess == 0 || Native.ForegroundProcess() == _onlyProcess)
                    {
                        Native.Key(input.Value, input.Extended, true);
                        Keys.Add((input.Value, input.Extended));
                    }
                    break;
                case ScreenInputKind.KeyUp:
                    if (Keys.Remove((input.Value, input.Extended)))
                        Native.Key(input.Value, input.Extended, false);
                    break;
            }
        }
    }

    private static bool Allowed(Point point) => _onlyProcess == 0 || Native.ProcessAt(point) == _onlyProcess;

    private static int Clamp(int value, int size) => Math.Max(0, Math.Min(size - 1, value));

    public static Rectangle Monitor(int monitor) => WindowsDesktop.MonitorBounds(Screen.AllScreens, monitor);

    private static class Native
    {
        private const int InputMouse = 0;
        private const int InputKeyboard = 1;
        private const uint MouseMove = 0x1;
        private const uint MouseAbsolute = 0x8000;
        private const uint MouseVirtualDesk = 0x4000;
        private const uint MouseWheel = 0x800;
        private const uint KeyExtended = 0x1;
        private const uint KeyUp = 0x2;
        private const uint KeyScanCode = 0x8;

        public static void Move(Point point)
        {
            Rectangle desktop = SystemInformation.VirtualScreen;
            int x = (int)(((point.X - desktop.X) * 65535L) / Math.Max(1, desktop.Width - 1));
            int y = (int)(((point.Y - desktop.Y) * 65535L) / Math.Max(1, desktop.Height - 1));
            Send(
                new Input
                {
                    Type = InputMouse,
                    Data = new InputData
                    {
                        Mouse = new MouseInput
                        {
                            X = x,
                            Y = y,
                            Flags = MouseMove | MouseAbsolute | MouseVirtualDesk,
                        },
                    },
                }
            );
        }

        public static void Button(int button, bool down)
        {
            uint flags = button switch
            {
                1 => down ? 0x8u : 0x10u,
                2 => down ? 0x20u : 0x40u,
                _ => down ? 0x2u : 0x4u,
            };
            Send(
                new Input
                {
                    Type = InputMouse,
                    Data = new InputData { Mouse = new MouseInput { Flags = flags } },
                }
            );
        }

        public static void Wheel(int amount) =>
            Send(
                new Input
                {
                    Type = InputMouse,
                    Data = new InputData
                    {
                        Mouse = new MouseInput { MouseData = amount, Flags = MouseWheel },
                    },
                }
            );

        public static void Key(int scan, bool extended, bool down) =>
            Send(
                new Input
                {
                    Type = InputKeyboard,
                    Data = new InputData
                    {
                        Keyboard = new KeyboardInput
                        {
                            Scan = (ushort)scan,
                            Flags = KeyScanCode | (extended ? KeyExtended : 0) | (down ? 0 : KeyUp),
                        },
                    },
                }
            );

        public static int ProcessAt(Point point) => ProcessOf(GetAncestor(WindowFromPoint(point), 2));

        public static int ForegroundProcess() => ProcessOf(GetForegroundWindow());

        /// <summary>Brings a process's main window to the front, sharing input with the foreground thread as Windows requires.</summary>
        public static void Raise(int process)
        {
            IntPtr window;
            try
            {
                using Process target = Process.GetProcessById(process);
                window = target.MainWindowHandle;
            }
            catch (ArgumentException)
            {
                return;
            }
            if (window == IntPtr.Zero)
                return;
            uint mine = GetCurrentThreadId();
            uint front = GetWindowThreadProcessId(GetForegroundWindow(), out _);
            bool attached = front != 0 && front != mine && AttachThreadInput(mine, front, true);
            try
            {
                BringWindowToTop(window);
                SetForegroundWindow(window);
            }
            finally
            {
                if (attached)
                    AttachThreadInput(mine, front, false);
            }
        }

        private static int ProcessOf(IntPtr window)
        {
            if (window == IntPtr.Zero)
                return 0;
            GetWindowThreadProcessId(window, out int process);
            return process;
        }

        private static int _lastRefusal;

        private static void Send(Input input)
        {
            if (SendInput(1, [input], Marshal.SizeOf<Input>()) != 0)
            {
                _lastRefusal = 0;
                return;
            }
            // Windows refuses input while a window of higher privilege, or a secure desktop, is in front.
            int error = Marshal.GetLastWin32Error();
            if (error != _lastRefusal)
                HostLog.Write($"Windows refused input (error {error}); the foreground process is {ForegroundProcess()}");
            _lastRefusal = error;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Input
        {
            public int Type;
            public InputData Data;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct InputData
        {
            [FieldOffset(0)]
            public MouseInput Mouse;

            [FieldOffset(0)]
            public KeyboardInput Keyboard;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MouseInput
        {
            public int X;
            public int Y;
            public int MouseData;
            public uint Flags;
            public uint Time;
            public IntPtr Extra;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KeyboardInput
        {
            public ushort Key;
            public ushort Scan;
            public uint Flags;
            public uint Time;
            public IntPtr Extra;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint count, Input[] inputs, int size);

        [DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(Point point);

        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr window, uint flags);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetForegroundWindow(IntPtr window);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool BringWindowToTop(IntPtr window);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AttachThreadInput(uint from, uint to, [MarshalAs(UnmanagedType.Bool)] bool attach);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr window, out int process);
    }
}

/// <summary>
/// One viewer's control connection: follows the pointer, whatever the pictures are doing, and carries its input while it
/// holds control.
/// </summary>
internal sealed class ControlConnection(Stream stream)
{
    private static readonly TimeSpan Silence = TimeSpan.FromSeconds(2);
    private readonly SemaphoreSlim _writing = new(1, 1);
    private readonly Stopwatch _heard = Stopwatch.StartNew();
    private int _monitor;
    private volatile bool _following;
    private readonly TaskCompletionSource<bool> _active = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task RunAsync(CancellationToken stop)
    {
        using CancellationTokenSource ended = CancellationTokenSource.CreateLinkedTokenSource(stop);
        void Tell() => _ = SendStateAsync(null, ended.Token);
        HostControl.Changed += Tell;
        try
        {
            await SendStateAsync(null, ended.Token).ConfigureAwait(false);
            Task reading = ReadAsync(ended.Token);
            Task pointing = PointerAsync(ended.Token);
            await Task.WhenAny(reading, pointing).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // The viewer left.
        }
        finally
        {
            HostControl.Changed -= Tell;
            ended.Cancel();
            HostControl.Release(this);
        }
    }

    private async Task ReadAsync(CancellationToken cancellation)
    {
        try
        {
            while (true)
            {
                (ScreenMessage kind, byte[] content) = await ScreenWire.ReadAsync(stream, cancellation).ConfigureAwait(false);
                lock (_heard)
                    _heard.Restart();
                switch (kind)
                {
                    case ScreenMessage.Follow:
                        Volatile.Write(ref _monitor, BitConverter.ToInt32(content, 0));
                        _following = true;
                        _active.TrySetResult(true);
                        break;
                    case ScreenMessage.Take:
                        (string name, int onlyProcess) = ScreenWire.DecodeTake(content);
                        _active.TrySetResult(true);
                        string? other = HostControl.Take(this, name, onlyProcess);
                        if (other is not null)
                            await SendStateAsync($"{other} has control", cancellation).ConfigureAwait(false);
                        break;
                    case ScreenMessage.Release:
                        HostControl.Release(this);
                        break;
                    case ScreenMessage.Input:
                        HostControl.Apply(this, Volatile.Read(ref _monitor), ScreenWire.DecodeInput(content));
                        break;
                }
            }
        }
        catch (Exception exception)
            when (exception is IOException or ObjectDisposedException or OperationCanceledException or EndOfStreamException)
        {
            // The viewer left.
        }
    }

    private async Task PointerAsync(CancellationToken cancellation)
    {
        // Passive driver connections only listen for ownership changes.
        using (cancellation.Register(() => _active.TrySetCanceled()))
            await _active.Task.ConfigureAwait(false);
        ScreenCursor? last = null;
        bool silent = false;
        while (!cancellation.IsCancellationRequested)
        {
            await Task.Delay(16, cancellation).ConfigureAwait(false);
            bool quiet;
            lock (_heard)
                quiet = _heard.Elapsed > Silence;
            if (quiet && !silent)
                HostControl.ReleaseHeld(this);
            silent = quiet;
            if (!_following)
                continue;
            ScreenCursor now = Read(Volatile.Read(ref _monitor));
            if (now == last)
                continue;
            last = now;
            await SendAsync(ScreenMessage.Cursor, ScreenWire.Encode(now), cancellation).ConfigureAwait(false);
        }
    }

    private static ScreenCursor Read(int monitor)
    {
        Rectangle bounds = HostControl.Monitor(monitor);
        CursorInfo info = new() { Size = Marshal.SizeOf<CursorInfo>() };
        if (!GetCursorInfo(ref info))
            return new ScreenCursor(0, 0, false);
        return new ScreenCursor(info.X - bounds.X, info.Y - bounds.Y, bounds.Contains(info.X, info.Y) && (info.Flags & 1) != 0);
    }

    private async Task SendStateAsync(string? refused, CancellationToken cancellation)
    {
        try
        {
            await SendAsync(
                    ScreenMessage.Control,
                    ScreenWire.Encode(new ScreenControlState(HostControl.IsOwner(this), HostControl.Holder, refused)),
                    cancellation
                )
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // The viewer left.
        }
    }

    private async Task SendAsync(ScreenMessage kind, byte[] content, CancellationToken cancellation)
    {
        await _writing.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            await ScreenWire.WriteAsync(stream, kind, content, cancellation).ConfigureAwait(false);
        }
        finally
        {
            _writing.Release();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorInfo
    {
        public int Size;
        public int Flags;
        public IntPtr Cursor;
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorInfo(ref CursorInfo info);
}
