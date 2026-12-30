using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using Unison.Protocol;

namespace Unison.Endpoint.WinForms;

/// <summary>
/// The keyboard and the mouse as the user's input reaches a control: messages posted to the control's window, which may
/// be covered or in the background.
/// </summary>
/// <remarks>
/// Posted messages go through the UI thread's message loop as typed and clicked ones do: message filters, the controls'
/// key processing (shortcuts, mnemonics, dialog keys), then the system's translation into characters. The keyboard state
/// each message is read with (Shift, Ctrl, Alt, a mouse button held) is set, by a message filter, just before that
/// message is handled, so <c>Control.ModifierKeys</c>, <c>Control.MouseButtons</c>, shortcuts and translation see what a
/// user's keyboard and mouse would have held; for a mouse message the cursor is at its point too
/// (<see cref="VirtualMouse"/>).
/// </remarks>
internal sealed class Input : IMessageFilter
{
    private const uint WmKeyDown = 0x0100;
    private const uint WmKeyUp = 0x0101;
    private const uint WmChar = 0x0102;
    private const uint WmSysKeyDown = 0x0104;
    private const uint WmSysKeyUp = 0x0105;

    private static readonly uint DoneMessage = RegisterWindowMessage("Unison.InputDone");

    private readonly Queue<Step> _steps = new();

    // Set while a drag the app started has the rest of the input's mouse.
    private bool _mouseTaken;

    // Per window, how many characters the system will translate from key downs of typed text and post after the steps:
    // the steps carry those characters themselves, in their place, so the translated ones are dropped.
    private readonly Dictionary<IntPtr, int> _translated = [];

    // Where the end of each input is posted: a window of its own, which no input closes (a key may close its window).
    private readonly NativeWindow _ends = new();

    private bool _enabled;

    /// <summary>Created on the UI thread.</summary>
    public Input() => _ends.CreateHandle(new CreateParams { Parent = new IntPtr(-3) });

    /// <summary>Whether it filters the UI thread's messages: only while a driver is connected. On the UI thread.</summary>
    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (value == _enabled)
                return;
            _enabled = value;
            if (value)
                Application.AddMessageFilter(this);
            else
                Application.RemoveMessageFilter(this);
        }
    }

    /// <summary>A message to post to a window, with the keyboard's state to set first.</summary>
    /// <param name="Window">The window.</param>
    /// <param name="Message">The message.</param>
    /// <param name="WParam">Its first parameter.</param>
    /// <param name="LParam">Its second parameter.</param>
    /// <param name="State">The keyboard's state while it is handled; null to leave it.</param>
    /// <param name="Done">Told once it is handled.</param>
    /// <param name="Final">For the last step: false the first time it comes, when it is posted once more, so that characters
    /// the system translated from the keys (posted after the steps) are handled before the input counts as done.</param>
    /// <param name="Translates">For a key down of typed text: the system translates it into a character, to drop.</param>
    /// <param name="Cursor">For a mouse message: the cursor's point on the screen while it is handled.</param>
    private sealed record Step(
        IntPtr Window,
        uint Message,
        IntPtr WParam,
        IntPtr LParam,
        byte[]? State,
        TaskCompletionSource<bool>? Done,
        bool Final = false,
        bool Translates = false,
        Point? Cursor = null
    );

    // ---- Keys -------------------------------------------------------------------------------------------------------

    /// <summary>A key with the modifiers held for it: <c>Ctrl+S</c>, <c>Shift+Tab</c>, <c>Enter</c>, <c>F5</c>.</summary>
    public readonly record struct Chord(Keys Key, bool Shift, bool Control, bool Alt);

    /// <summary>
    /// Chords separated by spaces (<c>Tab Tab Enter</c>, <c>Ctrl+Shift+Z</c>); a key by its <see cref="Keys"/> name or
    /// a common one (Ctrl, Esc, Del, PgUp, Return, a letter, a digit, Plus, Minus).
    /// </summary>
    public static List<Chord> ParseChords(string keys)
    {
        List<Chord> chords = [];
        foreach (string chord in keys.Split([' '], StringSplitOptions.RemoveEmptyEntries))
        {
            bool shift = false,
                control = false,
                alt = false;
            Keys? key = null;
            string[] parts = chord.Split('+');
            for (int i = 0; i < parts.Length; i++)
            {
                // "Ctrl++" ends with an empty part: the plus key.
                string part = parts[i].Length == 0 && i == parts.Length - 1 ? "Plus" : parts[i];
                if (part.Length == 0)
                    continue;
                switch (part.ToLowerInvariant())
                {
                    case "shift":
                        shift = true;
                        break;
                    case "ctrl":
                    case "control":
                        control = true;
                        break;
                    case "alt":
                        alt = true;
                        break;
                    default:
                        if (key is not null)
                            throw AutomationException.BadArgument($"\"{chord}\" has two keys; separate chords with spaces.");
                        key = KeyOf(part);
                        break;
                }
            }
            // A modifier alone ("Alt", "Ctrl") is a key of its own.
            key ??=
                alt ? Keys.Menu
                : control ? Keys.ControlKey
                : shift ? Keys.ShiftKey
                : throw AutomationException.BadArgument($"\"{chord}\" names no key.");
            chords.Add(new Chord(key.Value, shift && key != Keys.ShiftKey, control && key != Keys.ControlKey, alt && key != Keys.Menu));
        }
        if (chords.Count == 0)
            throw AutomationException.BadArgument("No keys.");
        return chords;
    }

    private static Keys KeyOf(string name)
    {
        string lower = name.ToLowerInvariant();
        Keys? common = lower switch
        {
            "esc" => Keys.Escape,
            "del" => Keys.Delete,
            "ins" => Keys.Insert,
            "pgup" => Keys.PageUp,
            "pgdn" or "pgdown" => Keys.PageDown,
            "return" => Keys.Enter,
            "backspace" or "bksp" => Keys.Back,
            "plus" => Keys.Oemplus,
            "minus" => Keys.OemMinus,
            "win" => Keys.LWin,
            "menu" or "apps" => Keys.Apps,
            "comma" => Keys.Oemcomma,
            "period" or "dot" => Keys.OemPeriod,
            _ => null,
        };
        if (common is { } known)
            return known;
        if (name.Length == 1 && char.IsLetter(name[0]))
            return (Keys)char.ToUpperInvariant(name[0]);
        if (name.Length == 1 && char.IsDigit(name[0]))
            return Keys.D0 + (name[0] - '0');
        if (Enum.TryParse(name, true, out Keys key) && (key & Keys.Modifiers) == 0)
            return key;
        throw AutomationException.BadArgument($"\"{name}\" is not a key.");
    }

    /// <summary>
    /// Posts the chords to a window, as pressed by a user, and completes when the UI thread has handled them all.
    /// Called on the UI thread.
    /// </summary>
    public Task PostChords(IntPtr window, IReadOnlyList<Chord> chords)
    {
        DropUnseenEnds();
        byte[] baseState = KeyboardState();
        foreach (Chord chord in chords)
        {
            List<Keys> held = [];
            if (chord.Control)
                held.Add(Keys.ControlKey);
            if (chord.Shift)
                held.Add(Keys.ShiftKey);
            if (chord.Alt)
                held.Add(Keys.Menu);
            byte[] state = (byte[])baseState.Clone();
            bool alt = chord.Alt || chord.Key == Keys.Menu;
            foreach (Keys modifier in held)
            {
                Hold(state, modifier);
                Enqueue(window, alt ? WmSysKeyDown : WmKeyDown, modifier, alt, false, (byte[])state.Clone());
            }
            byte[] withKey = (byte[])state.Clone();
            Hold(withKey, chord.Key);
            Enqueue(window, alt ? WmSysKeyDown : WmKeyDown, chord.Key, alt, false, withKey);
            Enqueue(window, alt ? WmSysKeyUp : WmKeyUp, chord.Key, alt, true, (byte[])state.Clone());
            for (int i = held.Count - 1; i >= 0; i--)
            {
                Release(state, held[i]);
                Enqueue(window, chord.Alt ? WmSysKeyUp : WmKeyUp, held[i], chord.Alt && held[i] != Keys.Menu, true, (byte[])state.Clone());
            }
        }
        return Finish(baseState);
    }

    /// <summary>
    /// Posts text to a window as typed: each character by its key on the keyboard's layout (with Shift or AltGr held as
    /// needed), or as the character alone when no key gives it. Completes when the UI thread has handled it all.
    /// </summary>
    public Task PostText(IntPtr window, string text)
    {
        DropUnseenEnds();
        byte[] baseState = KeyboardState();
        foreach (char each in text.Replace("\r\n", "\n"))
        {
            if (each is '\n' or '\r' or '\t')
            {
                Keys key = each == '\t' ? Keys.Tab : Keys.Enter;
                Enqueue(window, WmKeyDown, key, false, false, Held(baseState, key));
                Enqueue(window, WmKeyUp, key, false, true, (byte[])baseState.Clone());
                continue;
            }
            short scan = char.IsSurrogate(each) ? (short)-1 : VkKeyScan(each);
            int vk = scan & 0xFF;
            int shifts = (scan >> 8) & 0xFF;
            // No key for it, or its key is a dead key (it would wait for the next one): the character alone.
            if (scan == -1 || vk == 0xFF || (MapVirtualKey((uint)vk, 2) & 0x80000000) != 0)
            {
                _steps.Enqueue(new Step(window, WmChar, (IntPtr)each, (IntPtr)1, null, null));
                PostMessage(window, WmChar, (IntPtr)each, (IntPtr)1);
                continue;
            }
            byte[] state = (byte[])baseState.Clone();
            if ((shifts & 1) != 0)
                Hold(state, Keys.ShiftKey);
            if ((shifts & 2) != 0)
                Hold(state, Keys.ControlKey);
            if ((shifts & 4) != 0)
                Hold(state, Keys.Menu);
            Keys typed = (Keys)vk;
            Enqueue(window, WmKeyDown, typed, false, false, Held(state, typed), translates: true);
            _steps.Enqueue(new Step(window, WmChar, (IntPtr)each, (IntPtr)1, null, null));
            PostMessage(window, WmChar, (IntPtr)each, (IntPtr)1);
            Enqueue(window, WmKeyUp, typed, false, true, state);
        }
        return Finish(baseState);
    }

    private static byte[] Held(byte[] state, Keys key)
    {
        byte[] copy = (byte[])state.Clone();
        Hold(copy, key);
        return copy;
    }

    private void Enqueue(IntPtr window, uint message, Keys key, bool alt, bool up, byte[] state, bool translates = false)
    {
        uint scan = MapVirtualKey((uint)key, 0);
        bool extended =
            key
            is Keys.Up
                or Keys.Down
                or Keys.Left
                or Keys.Right
                or Keys.Home
                or Keys.End
                or Keys.PageUp
                or Keys.PageDown
                or Keys.Insert
                or Keys.Delete
                or Keys.Divide
                or Keys.NumLock
                or Keys.RControlKey
                or Keys.RMenu
                or Keys.LWin
                or Keys.RWin
                or Keys.Apps;
        long lParam = 1 | (scan << 16) | (extended ? 1L << 24 : 0) | (alt ? 1L << 29 : 0) | (up ? (1L << 30) | (1L << 31) : 0);
        IntPtr l = (IntPtr)unchecked((int)lParam);
        _steps.Enqueue(new Step(window, message, (IntPtr)(int)key, l, state, null, Translates: translates));
        PostMessage(window, message, (IntPtr)(int)key, l);
    }

    /// <summary>
    /// Ends of earlier input still waiting first: a native dialog's message loop, which runs no filters, took their
    /// messages. They would hold up every step after them.
    /// </summary>
    private void DropUnseenEnds()
    {
        while (_steps.Count > 0 && _steps.Peek().Done is not null)
        {
            Step step = _steps.Dequeue();
            if (step.State is { } state)
                SetKeyboardState(state);
            _translated.Clear();
            VirtualMouse.Release();
            step.Done!.TrySetResult(false);
        }
    }

    private Task Finish(byte[]? baseState)
    {
        TaskCompletionSource<bool> done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _steps.Enqueue(new Step(_ends.Handle, DoneMessage, IntPtr.Zero, IntPtr.Zero, baseState, done));
        PostMessage(_ends.Handle, DoneMessage, IntPtr.Zero, IntPtr.Zero);
        return done.Task;
    }

    /// <summary>Forgets what is still queued (a window went away), with the keyboard as it was.</summary>
    public void Abandon()
    {
        while (_steps.Count > 0)
        {
            Step step = _steps.Dequeue();
            if (step.Done is { } done)
            {
                if (step.State is { } state)
                    SetKeyboardState(state);
                VirtualMouse.Release();
                done.TrySetResult(false);
            }
        }
    }

    bool IMessageFilter.PreFilterMessage(ref Message m)
    {
        // Steps for a window the input closed (Esc on a dialog) never come: they count as taken.
        while (_steps.Count > 0 && _steps.Peek().Done is null && !IsWindow(_steps.Peek().Window))
            Take();
        if (_steps.Count == 0 || m.HWnd != _steps.Peek().Window || (uint)m.Msg != _steps.Peek().Message || m.WParam != _steps.Peek().WParam)
        {
            // A character the system translated from a key down of typed text: the steps typed it already.
            if ((uint)m.Msg == WmChar && _translated.TryGetValue(m.HWnd, out int pending) && pending > 0)
            {
                _translated[m.HWnd] = pending - 1;
                return true;
            }
            return false;
        }
        Step next = Take();
        if (next.Done is { } done)
        {
            if (next.Final)
            {
                _translated.Clear();
                VirtualMouse.Release();
                done.TrySetResult(true);
            }
            else
            {
                _steps.Enqueue(next with { Final = true });
                PostMessage(next.Window, DoneMessage, IntPtr.Zero, IntPtr.Zero);
            }
            return true;
        }
        return Consume?.Invoke(next.Message, next.WParam) == true;
    }

    /// <summary>The next step, taken: the keyboard's state and the cursor set as it is handled with.</summary>
    private Step Take()
    {
        Step next = _steps.Dequeue();
        if (next.Translates)
            _translated[next.Window] = (_translated.TryGetValue(next.Window, out int count) ? count : 0) + 1;
        if (next.State is { } state)
            SetKeyboardState(state);
        if (next.Cursor is { } cursor)
            VirtualMouse.Place(cursor);
        return next;
    }

    /// <summary>
    /// A message the app is kept from before it reaches this filter (a pick takes the mouse's): when it is the next
    /// step, that step counts as taken, so that those after it go on.
    /// </summary>
    public void Swallowed(IntPtr window, uint message, IntPtr wParam)
    {
        if (IsNextStep(window, message, wParam) && _steps.Peek().Done is null)
            Take();
    }

    /// <summary>Whether a message is the next of the steps posted: it must reach this filter for them to go on.</summary>
    public bool IsNextStep(IntPtr window, uint message, IntPtr wParam) =>
        _steps.Count > 0 && _steps.Peek().Window == window && _steps.Peek().Message == message && _steps.Peek().WParam == wParam;

    /// <summary>Says whether a step, once taken, is kept from the app.</summary>
    public Func<uint, IntPtr, bool>? Consume { get; set; }

    /// <summary>
    /// The keyboard's state for the UI thread, without the keys and mouse buttons held on the real keyboard and mouse:
    /// input starts from nothing held, whatever a person at the computer holds; toggles (Caps Lock) stay.
    /// </summary>
    private static byte[] KeyboardState()
    {
        byte[] state = new byte[256];
        GetKeyboardState(state);
        foreach (
            Keys held in new[]
            {
                Keys.LButton,
                Keys.RButton,
                Keys.MButton,
                Keys.XButton1,
                Keys.XButton2,
                Keys.ShiftKey,
                Keys.LShiftKey,
                Keys.RShiftKey,
                Keys.ControlKey,
                Keys.LControlKey,
                Keys.RControlKey,
                Keys.Menu,
                Keys.LMenu,
                Keys.RMenu,
                Keys.LWin,
                Keys.RWin,
            }
        )
            state[(int)held] &= 0x7F;
        return state;
    }

    private static void Hold(byte[] state, Keys key)
    {
        state[(int)key] |= 0x80;
        switch (key)
        {
            case Keys.ShiftKey:
                state[(int)Keys.LShiftKey] |= 0x80;
                break;
            case Keys.ControlKey:
                state[(int)Keys.LControlKey] |= 0x80;
                break;
            case Keys.Menu:
                state[(int)Keys.LMenu] |= 0x80;
                break;
        }
    }

    private static void Release(byte[] state, Keys key)
    {
        state[(int)key] &= 0x7F;
        switch (key)
        {
            case Keys.ShiftKey:
                state[(int)Keys.LShiftKey] &= 0x7F;
                break;
            case Keys.ControlKey:
                state[(int)Keys.LControlKey] &= 0x7F;
                break;
            case Keys.Menu:
                state[(int)Keys.LMenu] &= 0x7F;
                break;
        }
    }

    // ---- Mouse ------------------------------------------------------------------------------------------------------

    private const uint WmMouseMove = 0x0200;
    private const uint WmMouseWheel = 0x020A;

    /// <summary>The control under a point of a control (in its pixels), and the point in that control's pixels.</summary>
    public static (Control Under, Point At) Under(Control target, Point at)
    {
        Control under = target;
        Point local = at;
        while (under.GetChildAtPoint(local, GetChildAtPointSkip.Invisible) is { } child)
        {
            local = new Point(local.X - child.Left, local.Y - child.Top);
            under = child;
        }
        return (under, local);
    }

    private static IntPtr Point(Point at) => (IntPtr)((at.Y << 16) | (at.X & 0xFFFF));

    /// <summary>A button's messages, its flag in their first parameter and its virtual key.</summary>
    private static (uint Down, uint Up, uint Twice, int Held, Keys Key) Buttons(MouseButton button) =>
        button switch
        {
            MouseButton.Right => (0x0204u, 0x0205u, 0x0206u, 2, Keys.RButton),
            MouseButton.Middle => (0x0207u, 0x0208u, 0x0209u, 16, Keys.MButton),
            _ => (0x0201u, 0x0202u, 0x0203u, 1, Keys.LButton),
        };

    /// <summary>
    /// A mouse message as a step: while it is handled, the cursor is at its point (<see cref="VirtualMouse"/>) and the
    /// keyboard's state holds the button when it is pressed, so <c>Control.MouseButtons</c> reads it.
    /// </summary>
    private void EnqueueMouse(Control under, uint message, IntPtr wParam, Point local, Keys? held, byte[] baseState)
    {
        // A drag the app started took the rest of the input's mouse, as Windows' drag and drop does.
        if (_mouseTaken)
            return;
        VirtualMouse.Install();
        byte[] state = held is { } button ? Held(baseState, button) : (byte[])baseState.Clone();
        Point screen = under.PointToScreen(local);
        IntPtr lParam = message == WmMouseWheel ? Point(screen) : Point(local);
        IntPtr handle = under.Handle;
        _steps.Enqueue(new Step(handle, message, wParam, lParam, state, null, Cursor: screen));
        PostMessage(handle, message, wParam, lParam);
    }

    /// <summary>
    /// Posts the mouse messages of a move, a click, a double click or a wheel notch at a point of a control, in its
    /// pixels, to the control under that point. Completes when the UI thread has handled them.
    /// </summary>
    public async Task PostMouse(Control target, Point at, MouseButton button, MouseAction action)
    {
        DropUnseenEnds();
        (Control under, Point local) = Under(target, at);
        (uint down, uint up, uint twice, int held, Keys key) = Buttons(button);
        byte[] baseState = KeyboardState();
        _mouseTaken = false;
        using DragTakeover? takeover = DragTakeover.Start(() => Dropping.TargetAt(target, at), held, TakeMouse);
        EnqueueMouse(under, WmMouseMove, IntPtr.Zero, local, null, baseState);
        switch (action)
        {
            case MouseAction.Move:
                break;
            case MouseAction.Click:
                EnqueueMouse(under, down, (IntPtr)held, local, key, baseState);
                EnqueueMouse(under, up, IntPtr.Zero, local, null, baseState);
                break;
            case MouseAction.DoubleClick:
                EnqueueMouse(under, down, (IntPtr)held, local, key, baseState);
                EnqueueMouse(under, up, IntPtr.Zero, local, null, baseState);
                EnqueueMouse(under, twice, (IntPtr)held, local, key, baseState);
                EnqueueMouse(under, up, IntPtr.Zero, local, null, baseState);
                break;
            case MouseAction.WheelUp:
            case MouseAction.WheelDown:
                // A notch is 120.
                int notch = action == MouseAction.WheelUp ? 120 : -120;
                EnqueueMouse(under, WmMouseWheel, (IntPtr)(notch << 16), local, null, baseState);
                break;
        }
        await Finish(baseState).ConfigureAwait(true);
        if (takeover?.Error is { } error)
            throw error;
    }

    /// <summary>
    /// Posts a drag from one point of a control to another (in its pixels): the button pressed at the first, moves on
    /// the way, released at the last; the control the drag starts on gets them all, as a captured mouse does. A drag and
    /// drop the control starts drops on <paramref name="end"/> (a control and a point of it; by default the drag's end),
    /// which may be in another window. Over <paramref name="durationMs"/> for people watching (each point on the screen
    /// told to <paramref name="moved"/>), else at once. Completes when the UI thread has handled them. On the UI thread.
    /// </summary>
    public async Task PostDragAsync(
        Control target,
        Point from,
        Point to,
        MouseButton button,
        (Control Control, Point At)? end = null,
        int durationMs = 0,
        Action<Point>? moved = null
    )
    {
        DropUnseenEnds();
        (Control under, Point start) = Under(target, from);
        Point offset = new(start.X - from.X, start.Y - from.Y);
        (uint down, uint up, _, int held, Keys key) = Buttons(button);
        byte[] baseState = KeyboardState();
        (Control Control, Point At) drop = end ?? (target, to);
        _mouseTaken = false;
        using DragTakeover? takeover = DragTakeover.Start(() => Dropping.TargetAt(drop.Control, drop.At), held, TakeMouse);
        int steps = durationMs > 0 ? Math.Max(12, durationMs / 15) : 12;
        EnqueueMouse(under, WmMouseMove, IntPtr.Zero, start, null, baseState);
        EnqueueMouse(under, down, (IntPtr)held, start, key, baseState);
        for (int i = 1; i <= steps; i++)
        {
            if (durationMs > 0)
                await Task.Delay(durationMs / steps).ConfigureAwait(true);
            if (_mouseTaken)
                break;
            Point at = new(from.X + ((to.X - from.X) * i / steps), from.Y + ((to.Y - from.Y) * i / steps));
            EnqueueMouse(under, WmMouseMove, (IntPtr)held, new Point(at.X + offset.X, at.Y + offset.Y), key, baseState);
            moved?.Invoke(target.PointToScreen(at));
        }
        EnqueueMouse(under, up, IntPtr.Zero, new Point(to.X + offset.X, to.Y + offset.Y), null, baseState);
        await Finish(baseState).ConfigureAwait(true);
        if (takeover?.Error is { } error)
            throw error;
    }

    /// <summary>
    /// A drag the app started takes the mouse until it drops, as Windows' does: the input's mouse messages still to come
    /// are taken from the queue and no more are posted.
    /// </summary>
    private void TakeMouse()
    {
        _mouseTaken = true;
        HashSet<IntPtr> windows = [];
        int count = _steps.Count;
        for (int i = 0; i < count; i++)
        {
            Step step = _steps.Dequeue();
            if (step.Cursor is null)
                _steps.Enqueue(step);
            else
                windows.Add(step.Window);
        }
        foreach (IntPtr window in windows)
        {
            while (PeekMessage(out NativeMessage _, window, WmMouseMove, 0x020E, 1)) { }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMessage
    {
        public IntPtr Window;
        public uint Message;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public Point At;
    }

    [DllImport("user32.dll")]
    private static extern bool PeekMessage(out NativeMessage message, IntPtr window, uint first, uint last, uint remove);

    /// <summary>"Ctrl+S" for a chord, as written.</summary>
    public static string Say(Chord chord) =>
        string.Concat(chord.Control ? "Ctrl+" : "", chord.Shift ? "Shift+" : "", chord.Alt ? "Alt+" : "", chord.Key.ToString());

    // ---- Win32 ------------------------------------------------------------------------------------------------------

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string name);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr handle, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool GetKeyboardState(byte[] state);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool SetKeyboardState(byte[] state);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern short VkKeyScan(char character);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint code, uint mapType);

    internal static string Invariant(int value) => value.ToString(CultureInfo.InvariantCulture);
}
