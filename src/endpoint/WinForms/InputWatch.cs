using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Unison.Endpoint.Recording;
using Unison.Protocol;

namespace Unison.Endpoint.WinForms;

/// <summary>
/// Watches the input the UI thread takes from its queue, the system's and posted alike, in every message loop (native
/// dialogs' too): to let a person pick a control, whose input it then keeps from the app, and to record what a person
/// does, whose input it only looks at.
/// </summary>
internal sealed class InputWatch : IRecordingSite, IDisposable
{
    private const uint WmNcMouseMove = 0x00A0;
    private const uint WmNcLButtonDown = 0x00A1;
    private const uint WmNcLButtonUp = 0x00A2;
    private const uint WmNcXButtonDblClk = 0x00AD;
    private const uint WmKeyDown = 0x0100;
    private const uint WmKeyUp = 0x0101;
    private const uint WmChar = 0x0102;
    private const uint WmSysKeyDown = 0x0104;
    private const uint WmSysKeyUp = 0x0105;
    private const uint WmMouseMove = 0x0200;
    private const uint WmLButtonDown = 0x0201;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmLButtonDblClk = 0x0203;
    private const uint WmRButtonDown = 0x0204;
    private const uint WmRButtonUp = 0x0205;
    private const uint WmMouseLast = 0x020E;
    private const uint BmClick = 0x00F5;

    private readonly AutomationEndpoint _endpoint;
    private readonly UiThread _ui;
    private readonly Input _input;
    private readonly Func<object, Capabilities> _capabilities;
    private readonly Func<object, ControlInfo> _describe;
    private readonly HookProc _proc;
    private IntPtr _hook;

    private TaskCompletionSource<object?>? _pick;
    private object? _hovered;
    private object? _pickPressed;
    private bool _escapeUp;
    private System.Windows.Forms.Timer? _escapeWatch;

    private Recorder? _recorder;
    private object? _pressed;
    private bool _control;
    private bool _shift;

    public InputWatch(
        AutomationEndpoint endpoint,
        UiThread ui,
        Input input,
        Func<object, Capabilities> capabilities,
        Func<object, ControlInfo> describe
    )
    {
        _endpoint = endpoint;
        _ui = ui;
        _input = input;
        _capabilities = capabilities;
        _describe = describe;
        _proc = OnGetMessage;
        _endpoint.NoDriver += EndRecording;
        _input.Consume = (message, key) =>
        {
            if (!_escapeUp || (int)key != (int)Keys.Escape || message is not (WmKeyDown or WmKeyUp))
                return false;
            if (message == WmKeyUp)
                EscapeReleased();
            return true;
        };
    }

    // ---- Picking ----------------------------------------------------------------------------------------------------

    public async Task<ControlInfo?> PickAsync(int timeoutMs, CancellationToken cancellation)
    {
        TaskCompletionSource<object?> chosen = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await _ui.InvokeAsync(
                () =>
                {
                    if (_pick is not null)
                        throw AutomationException.NotReady("A pick is going on.");
                    _pick = chosen;
                    _hovered = null;
                    _pickPressed = null;
                    Listen();
                    _escapeWatch = new System.Windows.Forms.Timer { Interval = 60 };
                    // The app may not be in front while a person points at it, and then Esc does not come to it.
                    _escapeWatch.Tick += (_, _) =>
                    {
                        if ((GetAsyncKeyState((int)Keys.Escape) & 0x8000) != 0)
                            FinishPick(null, true);
                    };
                    _escapeWatch.Start();
                },
                cancellation
            )
            .ConfigureAwait(false);
        _endpoint.Publish("picking", "started");
        using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        if (timeoutMs > 0)
            limit.CancelAfter(timeoutMs);
        using CancellationTokenRegistration registration = limit.Token.Register(() =>
        {
            try
            {
                _ui.Post(() => FinishPick(null, false));
            }
            catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException)
            {
                chosen.TrySetResult(null);
            }
        });
        object? element = await chosen.Task.ConfigureAwait(false);
        if (element is null)
            return null;
        return await _ui.InvokeAsync(() => _describe(element), cancellation).ConfigureAwait(false);
    }

    private void FinishPick(object? element, bool byEscape)
    {
        if (_pick is not { } chosen)
            return;
        _pick = null;
        _hovered = null;
        _pickPressed = null;
        _escapeWatch?.Dispose();
        _escapeWatch = null;
        _endpoint.Pointer.Unmark();
        if (byEscape)
        {
            // Its key up is still to come: it is kept from the app too, for a moment.
            _escapeUp = true;
            System.Windows.Forms.Timer wait = new() { Interval = 500 };
            wait.Tick += (_, _) =>
            {
                wait.Dispose();
                EscapeReleased();
            };
            wait.Start();
        }
        else
        {
            StopListeningIfIdle();
        }
        chosen.TrySetResult(element);
    }

    private void EscapeReleased()
    {
        _escapeUp = false;
        StopListeningIfIdle();
    }

    /// <summary>What the pick does with a message; true when the app must not get it.</summary>
    private bool Pick(in Msg m)
    {
        switch (m.Message)
        {
            case WmMouseMove:
                Hover(ElementAt(m.Window, m.LParam, false));
                return true;
            case WmNcMouseMove:
                Hover(ElementAt(m.Window, m.LParam, true));
                return true;
            case WmLButtonDown:
            case WmLButtonDblClk:
                _pickPressed = Pickable(ElementAt(m.Window, m.LParam, false));
                return true;
            case WmNcLButtonDown:
                _pickPressed = Pickable(ElementAt(m.Window, m.LParam, true));
                return true;
            case WmLButtonUp:
                FinishPick(Pickable(ElementAt(m.Window, m.LParam, false)) ?? _pickPressed, false);
                return true;
            case WmNcLButtonUp:
                FinishPick(Pickable(ElementAt(m.Window, m.LParam, true)) ?? _pickPressed, false);
                return true;
            case WmKeyDown when (int)m.WParam == (int)Keys.Escape:
                bool step = _input.IsNextStep(m.Window, m.Message, m.WParam);
                FinishPick(null, true);
                return !step;
        }
        return m.Message is (> WmMouseMove and <= WmMouseLast) or (> WmNcMouseMove and <= WmNcXButtonDblClk);
    }

    private void Hover(object? element)
    {
        element = Pickable(element);
        if (ReferenceEquals(element, _hovered))
            return;
        _hovered = element;
        if (element is null || Elements.Screen(element) is not { } screen)
        {
            _ui.Post(_endpoint.Pointer.Unmark);
            return;
        }
        string target = Target(element);
        // Drawn from the queue: the hook runs inside the app's message loop.
        _ui.Post(() =>
        {
            if (ReferenceEquals(_hovered, element))
                _endpoint.Pointer.Mark(screen, target);
        });
        _endpoint.Publish("picking", target);
    }

    /// <summary>What a person pointing at an element means: it, or the nearest control around it with a name or that can do something.</summary>
    private object? Pickable(object? element)
    {
        for (object? at = Owner(element); at is not null; at = Elements.Parent(at))
        {
            if (Elements.Name(at).Length > 0 || _capabilities(at).Names().Count > 0)
                return at;
        }
        return Owner(element);
    }

    // ---- Recording --------------------------------------------------------------------------------------------------

    public Task StartRecordingAsync(CancellationToken cancellation) =>
        _ui.InvokeAsync(
            () =>
            {
                if (_recorder is not null)
                    throw AutomationException.NotReady("A recording is going on.");
                _recorder = new Recorder(this);
                _pressed = null;
                _control = false;
                _shift = false;
                Listen();
            },
            cancellation
        );

    public Task<IReadOnlyList<RecordedAction>> StopRecordingAsync(CancellationToken cancellation) =>
        _ui.InvokeAsync(
            () =>
            {
                if (_recorder is not { } recorder)
                    throw AutomationException.NotReady("No recording is going on.");
                IReadOnlyList<RecordedAction> actions = recorder.Stop();
                _recorder = null;
                StopListeningIfIdle();
                return actions;
            },
            cancellation
        );

    /// <summary>A recording the driver that started it left on ends with it: the next driver can record.</summary>
    private void EndRecording()
    {
        if (_recorder is null)
            return;
        _recorder = null;
        StopListeningIfIdle();
    }

    private void Observe(Recorder recorder, in Msg m)
    {
        switch (m.Message)
        {
            case WmLButtonDown:
            case WmLButtonDblClk:
            case WmRButtonDown:
                OnPress(recorder, m);
                break;
            case WmLButtonUp:
                OnLeftRelease(recorder, m);
                break;
            case WmRButtonUp:
                OnRightRelease(recorder, m);
                break;
            case BmClick:
                NativeAnswer(recorder, m.Window);
                break;
            case WmKeyDown:
            case WmSysKeyDown:
                OnKeyDown(recorder, m);
                break;
            case WmKeyUp:
            case WmSysKeyUp:
                OnKeyUp(recorder, m);
                break;
            case WmChar:
                After(recorder, FocusedOwner(), false);
                break;
        }
    }

    private void OnPress(Recorder recorder, in Msg m)
    {
        object? at = RecordTarget(ElementAt(m.Window, m.LParam, false));
        object? focused = FocusedOwner();
        _pressed = at;
        recorder.Begin(at);
        recorder.Begin(focused);
        bool twice = m.Message == WmLButtonDblClk;
        Later(
            recorder,
            () =>
            {
                recorder.Compare(at, false);
                if (!ReferenceEquals(at, focused))
                    recorder.Compare(focused, false);
                recorder.FocusAt(FocusedOwner());
                if (twice && at is not null)
                    recorder.Activate(at);
            }
        );
    }

    private void OnLeftRelease(Recorder recorder, in Msg m)
    {
        if (NativeAnswer(recorder, m.Window))
            return;
        object? at = RecordTarget(ElementAt(m.Window, m.LParam, false));
        bool same = at is not null && ReferenceEquals(at, _pressed);
        _pressed = null;
        if (same && at is ToolStripItem item && IsMenuItem(item))
        {
            if (item is not ToolStripDropDownItem { HasDropDownItems: true })
                recorder.Menu(MenuPath(item));
            return;
        }
        if (same)
            recorder.BeforeClick(at);
        object? focused = FocusedOwner();
        Later(
            recorder,
            () =>
            {
                recorder.Compare(at, same);
                if (!ReferenceEquals(at, focused))
                    recorder.Compare(focused, false);
                recorder.FocusAt(FocusedOwner());
            }
        );
    }

    private void OnRightRelease(Recorder recorder, in Msg m)
    {
        object? at = RecordTarget(ElementAt(m.Window, m.LParam, false));
        object? owner = Owner(ElementAt(m.Window, m.LParam, false));
        _pressed = null;
        Later(
            recorder,
            () =>
            {
                recorder.Compare(at, false);
                // The nearest control around the click with its context menu open.
                for (object? each = owner; each is not null; each = Elements.Parent(each))
                {
                    if (each is Control { ContextMenuStrip: { Visible: true } })
                    {
                        recorder.OpenMenu(each);
                        break;
                    }
                }
            }
        );
    }

    private void OnKeyDown(Recorder recorder, in Msg m)
    {
        Keys key = (Keys)(int)m.WParam & Keys.KeyCode;
        if (key is Keys.ControlKey or Keys.LControlKey or Keys.RControlKey)
            _control = true;
        else if (key is Keys.ShiftKey or Keys.LShiftKey or Keys.RShiftKey)
            _shift = true;
        if (
            key is Keys.ControlKey or Keys.LControlKey or Keys.RControlKey or Keys.ShiftKey or Keys.LShiftKey or Keys.RShiftKey or Keys.Menu
        )
            return;

        IntPtr window = FocusWindow();
        if (key is Keys.Enter or Keys.Space && Control.FromChildHandle(window) is null && NativeAnswer(recorder, window))
            return;
        object? focused = FocusedOwner();
        recorder.Begin(focused);
        bool alt = ((long)m.LParam & (1L << 29)) != 0;
        string? chord = Shortcut(key, focused, Control.FromChildHandle(window), alt);
        Later(
            recorder,
            () =>
            {
                recorder.Compare(focused, false);
                recorder.FocusAt(FocusedOwner());
                if (chord is not null)
                    recorder.Keys(focused, chord);
            }
        );
    }

    private void OnKeyUp(Recorder recorder, in Msg m)
    {
        Keys key = (Keys)(int)m.WParam & Keys.KeyCode;
        if (key is Keys.ControlKey or Keys.LControlKey or Keys.RControlKey)
            _control = false;
        else if (key is Keys.ShiftKey or Keys.LShiftKey or Keys.RShiftKey)
            _shift = false;
        object? focused = FocusedOwner();
        // A button or check box acts when the space bar comes back up.
        bool space = key == Keys.Space && focused is not null && !IsTextInput(focused, Control.FromChildHandle(FocusWindow()));
        After(recorder, focused, space);
    }

    private void After(Recorder recorder, object? element, bool clicked) =>
        Later(
            recorder,
            () =>
            {
                recorder.Compare(element, clicked);
                recorder.FocusAt(FocusedOwner());
            }
        );

    /// <summary>Runs once the message being taken from the queue has been handled.</summary>
    private void Later(Recorder recorder, Action compare)
    {
        recorder.Scheduled++;
        _ui.Post(() =>
        {
            recorder.Scheduled--;
            if (ReferenceEquals(_recorder, recorder))
                compare();
        });
    }

    private string? Shortcut(Keys key, object? focused, Control? raw, bool alt)
    {
        // F2 on a grid opens the cell's edit, which is recorded when it ends.
        if (key == Keys.F2 && focused is DataGridView)
            return null;
        bool function = key is >= Keys.F1 and <= Keys.F24;
        bool text = focused is not null && IsTextInput(focused, raw);
        if (!_control && !alt && !function)
        {
            bool plain =
                (
                    key == Keys.Enter
                    && raw is not IDataGridViewEditingControl
                    && raw is not (TextBox { Multiline: true, AcceptsReturn: true } or RichTextBox)
                )
                || (key == Keys.Escape && raw is not IDataGridViewEditingControl)
                || (key == Keys.Delete && !text);
            if (!plain)
                return null;
        }
        if (
            _control
            && !alt
            && text
            && key
                is Keys.A
                    or Keys.C
                    or Keys.V
                    or Keys.X
                    or Keys.Z
                    or Keys.Y
                    or Keys.Left
                    or Keys.Right
                    or Keys.Home
                    or Keys.End
                    or Keys.Back
                    or Keys.Delete
        )
            return null;
        List<string> parts = [];
        if (_control)
            parts.Add("Ctrl");
        if (_shift)
            parts.Add("Shift");
        if (alt)
            parts.Add("Alt");
        parts.Add(KeyName(key));
        return string.Join("+", parts);
    }

    private static string KeyName(Keys key) =>
        key switch
        {
            >= Keys.D0 and <= Keys.D9 => ((char)key).ToString(),
            >= Keys.A and <= Keys.Z => ((char)key).ToString(),
            Keys.Enter => "Enter",
            Keys.Escape => "Esc",
            _ => key.ToString(),
        };

    private static bool IsTextInput(object element, Control? raw) =>
        raw is IDataGridViewEditingControl
        || element is TextBoxBase or MaskedTextBox or UpDownBase or ComboBox { DropDownStyle: not ComboBoxStyle.DropDownList };

    private static bool IsMenuItem(ToolStripItem item) => item.Owner is MenuStrip or ToolStripDropDown || item is ToolStripDropDownItem;

    /// <summary>A menu item's path of texts, as <c>MenuAsync</c> finds it.</summary>
    private static string MenuPath(ToolStripItem item)
    {
        List<string> parts = [];
        for (ToolStripItem? at = item; at is not null; at = at.OwnerItem)
            parts.Add(Elements.StripAccessKey(at.Text ?? "").Replace("\\", "\\\\").Replace("/", "\\/"));
        parts.Reverse();
        return string.Join("/", parts);
    }

    /// <summary>A button of a native dialog pressed: its answer, or the file chosen when it is the OK of a file dialog.</summary>
    private static bool NativeAnswer(Recorder recorder, IntPtr button)
    {
        if (button == IntPtr.Zero || Control.FromChildHandle(button) is not null || !Native.IsButton(Native.ClassOf(button)))
            return false;
        IntPtr dialog = GetAncestor(button, 2);
        if (dialog == IntPtr.Zero || Native.ClassOf(dialog) != "#32770")
            return false;
        string title = Native.TextOf(dialog);
        if (GetDlgCtrlID(button) == 1 && Native.FileNameBox(dialog) is { } box)
            recorder.File(Native.TextOf(box), title);
        else
            recorder.Answer(Elements.StripAccessKey(Native.TextOf(button)), title);
        return true;
    }

    // ---- What is where ----------------------------------------------------------------------------------------------

    /// <summary>The element under a mouse message's point: a control (a disabled one too), or a tool strip's item.</summary>
    private static object? ElementAt(IntPtr window, IntPtr lParam, bool nonClient)
    {
        if (Control.FromChildHandle(window) is not { } control)
            return null;
        if (nonClient)
            return control;
        int value = unchecked((int)(long)lParam);
        Point point = new(unchecked((short)(value & 0xFFFF)), unchecked((short)((value >> 16) & 0xFFFF)));
        (Control under, Point at) = Input.Under(control, point);
        return under is ToolStrip strip && strip.GetItemAt(at) is { } item ? item : under;
    }

    /// <summary>The control a part belongs to: a grid's editor or scroll bar, a number box's edit box, a property grid's parts.</summary>
    private static object? Owner(object? element)
    {
        if (element is not Control control)
            return element;
        if (control is IDataGridViewEditingControl { EditingControlDataGridView: { } grid })
            return grid;
        for (Control? at = control; at is not null; at = at.Parent)
        {
            if (at is PropertyGrid)
                return at;
        }
        return control.Parent is UpDownBase or DataGridView ? control.Parent : control;
    }

    private object? RecordTarget(object? element)
    {
        for (object? at = Owner(element); at is not null; at = Elements.Parent(at))
        {
            if (at is not SplitContainer && _capabilities(at).Names().Count > 0)
                return at;
        }
        return null;
    }

    private static object? FocusedOwner() => Owner(Control.FromChildHandle(FocusWindow()));

    /// <summary>The window keys go to: the UI thread's focus, else the active control of a window in the background.</summary>
    private static IntPtr FocusWindow() =>
        GetFocus() is { } focus && focus != IntPtr.Zero ? focus
        : Elements.Focused() is { IsHandleCreated: true } active ? active.Handle
        : IntPtr.Zero;

    // ---- The recorder's questions -----------------------------------------------------------------------------------

    public T? Get<T>(object element)
        where T : class => _capabilities(element).Get<T>();

    public string Target(object element) => Elements.TargetOf(element);

    public bool IsExclusive(object element) => element is RadioButton;

    public bool IsPassword(object element) =>
        element is TextBox { UseSystemPasswordChar: true }
        || element is TextBox { PasswordChar: not '\0' }
        || element is MaskedTextBox { UseSystemPasswordChar: true }
        || element is MaskedTextBox { PasswordChar: not '\0' };

    public bool IsList(object element) => element is ListView;

    public bool IsEditing(object element) => element is DataGridView { EditingControl: not null };

    public string? DialogOf(object element) =>
        element is Button && Elements.FormOf(element) is { Modal: true } form && Elements.Text(element).Length > 0 ? form.Text : null;

    public string TextOf(object element) => Elements.Text(element);

    public void Publish(string code) => _endpoint.Publish("recorded", code);

    // ---- The hook ---------------------------------------------------------------------------------------------------

    private void Listen()
    {
        if (_hook == IntPtr.Zero)
            _hook = SetWindowsHookEx(3, _proc, IntPtr.Zero, GetCurrentThreadId());
    }

    private void StopListeningIfIdle()
    {
        if (_pick is null && _recorder is null && !_escapeUp && _hook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        }
    }

    private IntPtr OnGetMessage(int code, IntPtr wParam, IntPtr lParam)
    {
        // Only a message being taken from the queue, not one looked at.
        if (code >= 0 && wParam == (IntPtr)1)
        {
            try
            {
                Msg m = Marshal.PtrToStructure<Msg>(lParam);
                if (Handle(m))
                {
                    _input.Swallowed(m.Window, m.Message, m.WParam);
                    Marshal.WriteInt32(lParam, IntPtr.Size, 0);
                }
            }
#pragma warning disable CA1031 // An exception must not cross into the system's message loop.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                _endpoint.ReportError("recorder", $"{exception.GetType().Name}: {exception.Message}");
            }
        }
        return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }

    private bool Handle(in Msg m)
    {
        if (_pick is not null)
            return Pick(m);
        if (_escapeUp && m.Message == WmKeyUp && (int)m.WParam == (int)Keys.Escape)
        {
            if (_input.IsNextStep(m.Window, m.Message, m.WParam))
                return false;
            EscapeReleased();
            return true;
        }
        if (_recorder is { } recorder)
            Observe(recorder, m);
        return false;
    }

    public void Dispose()
    {
        _endpoint.NoDriver -= EndRecording;
        _pick?.TrySetResult(null);
        _pick = null;
        _recorder = null;
        _escapeUp = false;
        _escapeWatch?.Dispose();
        _escapeWatch = null;
        StopListeningIfIdle();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public IntPtr Window;
        public uint Message;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public int X;
        public int Y;
    }

    private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int kind, HookProc proc, IntPtr module, uint thread);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll")]
    private static extern IntPtr GetFocus();

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr window, uint flags);

    [DllImport("user32.dll")]
    private static extern int GetDlgCtrlID(IntPtr window);
}
