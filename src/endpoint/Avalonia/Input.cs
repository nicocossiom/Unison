using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Platform;
using Avalonia.Rendering.Composition;
using InputPointer = Avalonia.Input.Pointer;

namespace Unison.Endpoint.Avalonia;

/// <summary>A key with the modifiers held for it: <c>Ctrl+S</c>, <c>Shift+Tab</c>, <c>Enter</c>, <c>F5</c>.</summary>
internal readonly record struct Chord(Key Key, bool Shift, bool Control, bool Alt)
{
    /// <summary>
    /// Chords separated by spaces (<c>Tab Tab Enter</c>, <c>Ctrl+Shift+Z</c>); a key by its <see cref="Key"/> name or a
    /// common one (Ctrl, Esc, Del, PgUp, Return, a letter, a digit, Plus, Minus).
    /// </summary>
    public static List<Chord> Parse(string keys)
    {
        List<Chord> chords = [];
        foreach (string chord in keys.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            bool shift = false,
                control = false,
                alt = false;
            Key? key = null;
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
                alt ? Key.LeftAlt
                : control ? Key.LeftCtrl
                : shift ? Key.LeftShift
                : throw AutomationException.BadArgument($"\"{chord}\" names no key.");
            chords.Add(new Chord(key.Value, shift && key != Key.LeftShift, control && key != Key.LeftCtrl, alt && key != Key.LeftAlt));
        }
        if (chords.Count == 0)
            throw AutomationException.BadArgument("No keys.");
        return chords;
    }

    /// <summary>Its keys as a person reads them on key caps: <c>Ctrl</c> <c>S</c>, <c>Shift</c> <c>Tab</c>, <c>Esc</c>.</summary>
    public IReadOnlyList<string> Caps()
    {
        List<string> caps = [];
        if (Control)
            caps.Add("Ctrl");
        if (Shift)
            caps.Add("Shift");
        if (Alt)
            caps.Add("Alt");
        caps.Add(
            Key switch
            {
                >= Key.A and <= Key.Z => ((char)('A' + (Key - Key.A))).ToString(),
                >= Key.D0 and <= Key.D9 => ((char)('0' + (Key - Key.D0))).ToString(),
                Key.Escape => "Esc",
                Key.Enter => "Enter",
                Key.Back => "Backspace",
                Key.Delete => "Del",
                Key.Insert => "Ins",
                Key.PageUp => "PgUp",
                Key.PageDown => "PgDn",
                Key.Left => "←",
                Key.Up => "↑",
                Key.Right => "→",
                Key.Down => "↓",
                Key.LeftCtrl or Key.RightCtrl => "Ctrl",
                Key.LeftShift or Key.RightShift => "Shift",
                Key.LeftAlt or Key.RightAlt => "Alt",
                Key.LWin or Key.RWin => "Win",
                Key.OemPlus => "+",
                Key.OemMinus => "-",
                Key.OemComma => ",",
                Key.OemPeriod => ".",
                _ => Key.ToString(),
            }
        );
        return caps;
    }

    private static Key KeyOf(string name)
    {
        string lower = name.ToLowerInvariant();
        Key? common = lower switch
        {
            "esc" => Key.Escape,
            "del" => Key.Delete,
            "ins" => Key.Insert,
            "pgup" => Key.PageUp,
            "pgdn" or "pgdown" => Key.PageDown,
            "return" or "enter" => Key.Enter,
            "backspace" or "bksp" => Key.Back,
            "plus" => Key.OemPlus,
            "minus" => Key.OemMinus,
            "win" => Key.LWin,
            "menu" or "apps" => Key.Apps,
            "comma" => Key.OemComma,
            "period" or "dot" => Key.OemPeriod,
            _ => null,
        };
        if (common is { } known)
            return known;
        if (name.Length == 1 && char.IsAsciiLetter(name[0]))
            return Key.A + (char.ToUpperInvariant(name[0]) - 'A');
        if (name.Length == 1 && char.IsAsciiDigit(name[0]))
            return Key.D0 + (name[0] - '0');
        if (Enum.TryParse(name, true, out Key key) && key != Key.None)
            return key;
        throw AutomationException.BadArgument($"\"{name}\" is not a key.");
    }
}

/// <summary>
/// The keyboard and the mouse as Avalonia's raw input: events given to a top level's input root, so its real
/// hit-testing, pointer capture, focus, shortcuts and access keys run, with the window covered or in the background.
/// A pointer of its own, so that the person's real mouse neither disturbs it nor is disturbed. On the UI thread.
/// </summary>
internal sealed class RawInput
{
    private static readonly PropertyInfo InputRootProperty =
        typeof(TopLevel).GetProperty("InputRoot", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
        ?? throw new MissingMemberException(nameof(TopLevel), "InputRoot");

    private static readonly PropertyInfo KeyboardProperty =
        typeof(KeyboardDevice).GetProperty("Instance", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
        ?? throw new MissingMemberException(nameof(KeyboardDevice), "Instance");

    // Avalonia keeps raw input out of its reference assemblies: its events and the platform's entry are reached by reflection.
    private static readonly PropertyInfo InputProperty =
        typeof(ITopLevelImpl).GetProperty("Input") ?? throw new MissingMemberException(nameof(ITopLevelImpl), "Input");

    private static T Create<
        [DynamicallyAccessedMembers(
            DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.NonPublicConstructors
        )]
            T
    >(params object?[] arguments)
        where T : RawInputEventArgs
    {
        foreach (
            ConstructorInfo constructor in typeof(T).GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
        )
        {
            ParameterInfo[] parameters = constructor.GetParameters();
            if (
                parameters.Length == arguments.Length
                && parameters
                    .Zip(arguments)
                    .All(pair =>
                        pair.Second is null ? !pair.First.ParameterType.IsValueType : pair.First.ParameterType.IsInstanceOfType(pair.Second)
                    )
            )
                return (T)constructor.Invoke(arguments);
        }
        throw new MissingMethodException(typeof(T).Name, ".ctor");
    }

    private readonly MouseDevice _mouse = (MouseDevice)
        typeof(MouseDevice)
            .GetConstructor([typeof(InputPointer)])!
            .Invoke([new InputPointer(InputPointer.GetNextFreeId(), PointerType.Mouse, true)]);
    private ulong _time = (ulong)Environment.TickCount64;

    /// <summary>
    /// Once a frame of a top level is drawn: Avalonia finds the control under raw pointer input in what the render thread
    /// last drew, which takes in a change of the layout only once a frame with it is drawn. A point taken from the layout
    /// just after it changed (a page shown, a window opened) would otherwise land on what was drawn there before. On the UI
    /// thread.
    /// </summary>
    public static Task RenderedAsync(TopLevel top) =>
        ElementComposition.GetElementVisual(top)?.Compositor.RequestCompositionBatchCommitAsync().Rendered ?? Task.CompletedTask;

    private static IInputRoot Root(TopLevel top) => (IInputRoot)InputRootProperty.GetValue(top)!;

    private static IKeyboardDevice Keyboard =>
        (IKeyboardDevice?)KeyboardProperty.GetValue(null) ?? throw AutomationException.NotSupported("The app has no keyboard device.");

    private static void Send(TopLevel top, RawInputEventArgs args)
    {
        // A window the input closed (Esc on a dialog) takes the rest of it no more, as with a keyboard.
        if (top.PlatformImpl is not { } platform)
            return;
        ((Action<RawInputEventArgs>?)InputProperty.GetValue(platform) ?? throw AutomationException.NotReady("The window is closed."))(args);
    }

    // Far enough apart that separate clicks are never taken for a double click.
    private ulong Later(int milliseconds = 1000) => _time = Math.Max(_time + (ulong)milliseconds, (ulong)Environment.TickCount64);

    private static (RawPointerEventType Down, RawPointerEventType Up, RawInputModifiers Held) Buttons(Protocol.MouseButton button) =>
        button switch
        {
            Protocol.MouseButton.Right => (
                RawPointerEventType.RightButtonDown,
                RawPointerEventType.RightButtonUp,
                RawInputModifiers.RightMouseButton
            ),
            Protocol.MouseButton.Middle => (
                RawPointerEventType.MiddleButtonDown,
                RawPointerEventType.MiddleButtonUp,
                RawInputModifiers.MiddleMouseButton
            ),
            _ => (RawPointerEventType.LeftButtonDown, RawPointerEventType.LeftButtonUp, RawInputModifiers.LeftMouseButton),
        };

    private void Pointer_(TopLevel top, RawPointerEventType type, Point at, RawInputModifiers modifiers, ulong time) =>
        Send(top, Create<RawPointerEventArgs>(_mouse, time, Root(top), type, at, modifiers));

    /// <summary>A move, click, double click or wheel notch at a point of a top level.</summary>
    public void Mouse(TopLevel top, Point at, Protocol.MouseButton button, Protocol.MouseAction action)
    {
        using IDisposable inApp = InAppDrags.Take();
        (RawPointerEventType down, RawPointerEventType up, RawInputModifiers held) = Buttons(button);
        ulong time = Later();
        Pointer_(top, RawPointerEventType.Move, at, RawInputModifiers.None, time);
        switch (action)
        {
            case Protocol.MouseAction.Click:
                Pointer_(top, down, at, held, Later(10));
                Pointer_(top, up, at, RawInputModifiers.None, Later(10));
                break;
            case Protocol.MouseAction.DoubleClick:
                // After the first press the times only step on: a busy computer must not pull the two clicks apart.
                Pointer_(top, down, at, held, Later(10));
                Pointer_(top, up, at, RawInputModifiers.None, _time += 10);
                Pointer_(top, down, at, held, _time += 10);
                Pointer_(top, up, at, RawInputModifiers.None, _time += 10);
                break;
            case Protocol.MouseAction.WheelUp:
            case Protocol.MouseAction.WheelDown:
                Send(
                    top,
                    Create<RawMouseWheelEventArgs>(
                        _mouse,
                        Later(10),
                        Root(top),
                        at,
                        new Vector(0, action == Protocol.MouseAction.WheelUp ? 1 : -1),
                        RawInputModifiers.None
                    )
                );
                break;
        }
    }

    /// <summary>
    /// A drag between two points of a top level: pressed at the first, moved on the way, released at the last. Points over
    /// <paramref name="over"/>, another top level of the app, go to it, as a drag between windows does. Its moves spread
    /// over <paramref name="durationMs"/> for people watching (each told to <paramref name="moved"/>), else at once. A drag
    /// and drop the app starts meanwhile follows this pointer (<see cref="InAppDrags"/>).
    /// </summary>
    public async Task DragAsync(
        TopLevel top,
        Point from,
        Point to,
        Protocol.MouseButton button,
        TopLevel? over = null,
        int durationMs = 0,
        Action<Point>? moved = null
    )
    {
        (RawPointerEventType down, RawPointerEventType up, RawInputModifiers held) = Buttons(button);
        int steps = durationMs > 0 ? Math.Max(12, durationMs / 15) : 12;
        using IDisposable inApp = InAppDrags.Take();
        Pointer_(top, RawPointerEventType.Move, from, RawInputModifiers.None, Later());
        Pointer_(top, down, from, held, Later(10));
        moved?.Invoke(from);
        for (int i = 1; i <= steps; i++)
        {
            if (durationMs > 0)
                await Task.Delay(durationMs / steps).ConfigureAwait(true);
            Point at = new(from.X + ((to.X - from.X) * i / steps), from.Y + ((to.Y - from.Y) * i / steps));
            (TopLevel where, Point local) = Over(top, over, at);
            Pointer_(where, RawPointerEventType.Move, local, held, Later(10));
            moved?.Invoke(at);
        }
        (TopLevel last, Point end) = Over(top, over, to);
        Pointer_(last, up, end, RawInputModifiers.None, Later(10));
    }

    /// <summary>The top level a point of <paramref name="top"/> is over, and the point there: <paramref name="over"/> when it holds it.</summary>
    private static (TopLevel Top, Point At) Over(TopLevel top, TopLevel? over, Point at)
    {
        if (over is null || ReferenceEquals(over, top))
            return (top, at);
        Point there = over.PointToClient(top.PointToScreen(at));
        return new Rect(over.ClientSize).Contains(there) ? (over, there) : (top, at);
    }

    /// <summary>
    /// One step of a drop from another program at a point of a top level, as Windows' drag and drop hands it to Avalonia:
    /// the effect the app chose.
    /// </summary>
    public DragDropEffects DragStep(TopLevel top, DropStep step, Point at, IDataTransfer data, DragDropEffects allowed)
    {
        RawInputEventArgs args = InAppDrags.DragEvent(step, Root(top), at, data, allowed, RawInputModifiers.LeftMouseButton);
        Send(top, args);
        return InAppDrags.EffectsOf(args);
    }

    /// <summary>The pointer leaves the window, so that nothing stays highlighted under it.</summary>
    public void Leave(TopLevel top)
    {
        if (top.PlatformImpl is not null)
            Pointer_(top, RawPointerEventType.LeaveWindow, default, RawInputModifiers.None, Later(10));
    }

    private void Key_(TopLevel top, RawKeyEventType type, Key key, RawInputModifiers modifiers, string? symbol = null) =>
        Send(
            top,
            Create<RawKeyEventArgs>(Keyboard, Later(5), Root(top), type, key, modifiers, PhysicalKey.None, symbol, KeyDeviceType.Keyboard)
        );

    /// <summary>The chords pressed, each with its modifiers held for it.</summary>
    public void Press(TopLevel top, IReadOnlyList<Chord> chords)
    {
        foreach (Chord chord in chords)
        {
            RawInputModifiers held = RawInputModifiers.None;
            List<(Key Key, RawInputModifiers Flag)> modifiers = [];
            if (chord.Control)
                modifiers.Add((Key.LeftCtrl, RawInputModifiers.Control));
            if (chord.Shift)
                modifiers.Add((Key.LeftShift, RawInputModifiers.Shift));
            if (chord.Alt)
                modifiers.Add((Key.LeftAlt, RawInputModifiers.Alt));
            foreach ((Key key, RawInputModifiers flag) in modifiers)
            {
                held |= flag;
                Key_(top, RawKeyEventType.KeyDown, key, held);
            }
            Key_(top, RawKeyEventType.KeyDown, chord.Key, held);
            Key_(top, RawKeyEventType.KeyUp, chord.Key, held);
            foreach ((Key key, RawInputModifiers flag) in Enumerable.Reverse(modifiers))
            {
                held &= ~flag;
                Key_(top, RawKeyEventType.KeyUp, key, held);
            }
        }
    }

    /// <summary>Text typed: each character as its key down, the character, its key up. Line breaks are Enter, tabs Tab.</summary>
    public void Type(TopLevel top, string text)
    {
        foreach (char each in text.Replace("\r\n", "\n"))
        {
            if (each is '\n' or '\r' or '\t')
            {
                Press(top, [new Chord(each == '\t' ? Key.Tab : Key.Enter, false, false, false)]);
                continue;
            }
            Key key =
                char.IsAsciiLetter(each) ? Key.A + (char.ToUpperInvariant(each) - 'A')
                : char.IsAsciiDigit(each) ? Key.D0 + (each - '0')
                : each == ' ' ? Key.Space
                : Key.None;
            RawInputModifiers shift = char.IsAsciiLetterUpper(each) ? RawInputModifiers.Shift : RawInputModifiers.None;
            string symbol = each.ToString();
            Key_(top, RawKeyEventType.KeyDown, key, shift, symbol);
            Send(top, Create<RawTextInputEventArgs>(Keyboard, Later(5), Root(top), symbol));
            Key_(top, RawKeyEventType.KeyUp, key, shift, symbol);
        }
    }
}
