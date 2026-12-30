using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Unison.Protocol;

namespace Unison.Endpoint.WinForms;

internal sealed partial class UiAutomationService
{
    private InputMode Mode => _endpoint.Settings.Input ?? InputMode.Direct;

    /// <summary>How slowly actions go now, for people watching.</summary>
    private Pace Pace => _endpoint.Pace;

    /// <summary>The control a target's input goes to: a control itself, a tool strip host's control.</summary>
    private static Control? InputControl(object element) =>
        element switch
        {
            Control control => control,
            ToolStripControlHost { Control: { } hosted } => hosted,
            _ => null,
        };

    /// <summary>Where a click on an element lands: the control the messages go to and the element's middle in its pixels.</summary>
    private static (Control Control, Point At)? ClickPoint(object element)
    {
        switch (element)
        {
            case ToolStripControlHost { Control: { } hosted }:
                return (hosted, new Point(hosted.Width / 2, hosted.Height / 2));
            case ToolStripItem { Owner: { } owner } item:
                return (owner, new Point(item.Bounds.Left + (item.Bounds.Width / 2), item.Bounds.Top + (item.Bounds.Height / 2)));
            case Control control:
                return (control, new Point(control.Width / 2, control.Height / 2));
            default:
                return null;
        }
    }

    /// <summary>
    /// Mouse input as posted messages, done when the UI thread has handled it.
    /// </summary>
    private Func<Task?> Click(Control control, Point at, MouseButton button, MouseAction action) =>
        () => _input.PostMouse(control, at, button, action);

    /// <summary>Runs an action of the input's kind on a target: its cursor shown first, when shown.</summary>
    /// <remarks>
    /// <paramref name="point"/>, when given, is the point of the target's control the action is at (a click at x, y): the
    /// cursor goes there rather than to the control's middle.
    /// </remarks>
    private Task<ActionResult> InputOnTargetAsync(
        string target,
        int timeoutMs,
        Func<Capabilities, Func<Task?>> prepare,
        CancellationToken cancellation,
        Point? point = null
    ) =>
        ActOnTargetAsync(
            target,
            timeoutMs,
            capabilities =>
                (
                    prepare(capabilities),
                    () =>
                        point is { } inside && InputControl(capabilities.Element) is { } control
                            ? new Rectangle(control.PointToScreen(inside), new Size(1, 1))
                            : Elements.Screen(capabilities.Element)
                ),
            _ => null,
            cancellation
        );

    /// <summary>
    /// Shows the cursor on the target, when shown, holding there <paramref name="holdMs"/> (else the pace's hold), then
    /// runs the action as <see cref="UiThread.RunAsync"/> does.
    /// </summary>
    private async Task<ActionResult> PerformAsync(Func<Task?> action, Rectangle? at, CancellationToken cancellation, int? holdMs = null)
    {
        if (at is { } where)
            await _endpoint.Pointer.PointAtAsync(where, cancellation, holdMs).ConfigureAwait(false);
        try
        {
            return await _ui.RunAsync(
                    () =>
                    {
                        WatchMenus();
                        return action;
                    },
                    DialogHandles,
                    Native.TextOf,
                    cancellation
                )
                .ConfigureAwait(false);
        }
        finally
        {
            _endpoint.Pointer.Done();
        }
    }

    // ---- Mouse ------------------------------------------------------------------------------------------------------

    public Task<ActionResult> MouseAsync(
        string target,
        int x,
        int y,
        MouseAction action = MouseAction.Click,
        MouseButton button = MouseButton.Left,
        int timeoutMs = 0,
        CancellationToken cancellation = default
    ) =>
        InputOnTargetAsync(
            target,
            timeoutMs,
            capabilities =>
            {
                Control control =
                    InputControl(capabilities.Element) ?? throw AutomationException.NotSupported("The mouse acts on controls only.");
                return Click(control, new Point(x, y), button, action);
            },
            cancellation,
            new Point(x, y)
        );

    public async Task<ActionResult> DragAsync(
        string target,
        int fromX,
        int fromY,
        int toX,
        int toY,
        string? toTarget = null,
        MouseButton button = MouseButton.Left,
        int timeoutMs = 0,
        CancellationToken cancellation = default
    )
    {
        (Control Control, Point At)? end = null;
        if (toTarget is not null)
            end = await OnTargetAsync(
                    toTarget,
                    timeoutMs,
                    false,
                    capabilities =>
                        InputControl(capabilities.Element) is { } control
                            ? (control, new Point(toX, toY))
                            : throw AutomationException.NotSupported("A drag ends on a control."),
                    cancellation
                )
                .ConfigureAwait(false);
        return await InputOnTargetAsync(
                target,
                timeoutMs,
                capabilities =>
                {
                    Control control =
                        InputControl(capabilities.Element) ?? throw AutomationException.NotSupported("A drag starts on a control.");
                    Point from = new(fromX, fromY);
                    Point to = end is { } other ? control.PointToClient(other.Control.PointToScreen(other.At)) : new Point(toX, toY);
                    Pace pace = Pace;
                    if (pace.Shown)
                        return () => _input.PostDragAsync(control, from, to, button, end, pace.DragMs, _endpoint.Pointer.Follow);
                    return () => _input.PostDragAsync(control, from, to, button, end);
                },
                cancellation,
                new Point(fromX, fromY)
            )
            .ConfigureAwait(false);
    }

    public Task<ActionResult> DropAsync(
        string target,
        DropData data,
        int x = -1,
        int y = -1,
        int timeoutMs = 0,
        CancellationToken cancellation = default
    ) =>
        InputOnTargetAsync(
            target,
            timeoutMs,
            capabilities =>
            {
                Control control =
                    InputControl(capabilities.Element) ?? throw AutomationException.NotSupported("Drops go to controls only.");
                Point at = new(x < 0 ? control.Width / 2 : x, y < 0 ? control.Height / 2 : y);
                return () =>
                {
                    Dropping.DropFromOutside(control, at, data);
                    return null;
                };
            },
            cancellation,
            x < 0 || y < 0 ? null : new Point(x, y)
        );

    // ---- Keyboard ---------------------------------------------------------------------------------------------------

    public Task<ActionResult> FocusAsync(string target, int timeoutMs = 0, CancellationToken cancellation = default) =>
        InputOnTargetAsync(
            target,
            timeoutMs,
            capabilities =>
            {
                if (capabilities.Element is ToolStripItem { } item and not ToolStripControlHost)
                    return () =>
                    {
                        item.Select();
                        return null;
                    };
                Control control =
                    InputControl(capabilities.Element) ?? throw AutomationException.NotSupported("Only controls take the focus.");
                if (!control.CanFocus && !control.CanSelect)
                    throw AutomationException.NotSupported($"{Elements.PathOf(control)} cannot take the focus.");
                return () =>
                {
                    FocusOn(control);
                    return null;
                };
            },
            cancellation
        );

    public Task<string?> FocusedAsync(CancellationToken cancellation = default) =>
        _ui.InvokeAsync(() => Elements.Focused() is { } focused ? Elements.PathOf(focused) : null, cancellation);

    /// <summary>
    /// Keyboard input to a target (the focused control when null): it takes the focus, then the input goes to the window
    /// that then has it (a control's own edit box, as in a number box). At a pace slower than full speed,
    /// <paramref name="paced"/> sends it instead, with the control it goes to, the window to post it to and whether that
    /// control hides what is typed.
    /// </summary>
    private async Task<ActionResult> KeyboardAsync(
        string? target,
        int timeoutMs,
        Func<IntPtr, Task?> posted,
        Func<Control, IntPtr, bool, Task> paced,
        CancellationToken cancellation
    )
    {
        Func<Control?, Func<Task?>> run = control =>
            () =>
            {
                if (control is not null && !control.ContainsFocus)
                    FocusOn(control);
                // The focus of another window of the UI thread is not where keys for this control go.
                Control? focused = Elements.Focused() is { } now && (control is null || IsWithin(now, control)) ? now : control;
                Control keyboardTarget =
                    focused ?? _endpoint.CurrentWindow ?? throw AutomationException.NotReady("There is no open window for keyboard input.");
                IntPtr window = Native.GetFocus();
                if (
                    window == IntPtr.Zero
                    || (control is not null && Control.FromChildHandle(window) is { } owner && !IsWithin(owner, control))
                )
                    window = focused is null ? keyboardTarget.Handle : KeysWindow(focused);
                if (Pace.Shown)
                    return paced(keyboardTarget, window, IsMasked(focused));
                return posted(window);
            };
        if (target is null)
        {
            (Func<Task?> action, Rectangle? at) = await _ui.InvokeAsync(
                    () =>
                    {
                        Control? focused = Elements.Focused();
                        return (run(null), focused is null ? null : Elements.Screen(focused));
                    },
                    cancellation
                )
                .ConfigureAwait(false);
            return await PerformAsync(action, at, cancellation).ConfigureAwait(false);
        }
        return await InputOnTargetAsync(
                target,
                timeoutMs,
                capabilities =>
                    run(InputControl(capabilities.Element) ?? throw AutomationException.NotSupported("Keys go to controls only.")),
                cancellation
            )
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Gives a control the keyboard focus. In an app launched in the background, when the control's window is not the UI
    /// thread's active one, the focus moves inside that window only: the control becomes its form's active control, keys
    /// for it are sent to it (<see cref="KeysWindow"/>), and the window is neither activated nor brought up. Otherwise as
    /// <see cref="Control.Focus"/>.
    /// </summary>
    private void FocusOn(Control control)
    {
        if (
            _endpoint.Windows == AppWindows.Background
            && control.FindForm() is { IsHandleCreated: true } form
            && Native.GetActiveWindow() != form.Handle
            && control.CanSelect
        )
        {
            form.ActiveControl = control;
            return;
        }
        control.Focus();
    }

    /// <summary>
    /// The window keys for a control are posted to: the UI thread's focus when it is inside the control (a combo box's
    /// edit box), else a number box's own edit box, else the control.
    /// </summary>
    private static IntPtr KeysWindow(Control control)
    {
        IntPtr focus = Native.GetFocus();
        if (Control.FromChildHandle(focus) is { } owner && IsWithin(owner, control))
            return focus;
        return control is UpDownBase && control.Controls.OfType<TextBox>().FirstOrDefault() is { } edit ? edit.Handle : control.Handle;
    }

    private static bool IsWithin(Control control, Control container)
    {
        for (Control? at = control; at is not null; at = at.Parent)
        {
            if (at == container)
                return true;
        }
        return false;
    }

    /// <summary>Whether a control hides what is typed in it, as a password box does.</summary>
    private static bool IsMasked(Control? control) =>
        control is TextBox { UseSystemPasswordChar: true } or TextBox { PasswordChar: not '\0' }
        || control is MaskedTextBox { UseSystemPasswordChar: true } or MaskedTextBox { PasswordChar: not '\0' };

    public Task<ActionResult> TypeAsync(string? target, string text, int timeoutMs = 0, CancellationToken cancellation = default) =>
        KeyboardAsync(
            target,
            timeoutMs,
            window => _input.PostText(window, text),
            (control, window, masked) => TypeVisiblyAsync(control, window, text, masked),
            cancellation
        );

    public Task<ActionResult> KeysAsync(string? target, string keys, int timeoutMs = 0, CancellationToken cancellation = default)
    {
        List<Input.Chord> chords = Input.ParseChords(keys);
        return KeyboardAsync(
            target,
            timeoutMs,
            window => _input.PostChords(window, chords),
            (control, window, _) => PressVisiblyAsync(control, window, chords),
            cancellation
        );
    }

    /// <summary>The characters of a text as typed one at a time: a surrogate pair together, a line break as one.</summary>
    private static IEnumerable<string> Characters(string text)
    {
        string normal = text.Replace("\r\n", "\n");
        for (int i = 0; i < normal.Length; i++)
        {
            if (char.IsHighSurrogate(normal[i]) && i + 1 < normal.Length)
            {
                yield return normal.Substring(i, 2);
                i++;
            }
            else
                yield return normal[i].ToString();
        }
    }

    /// <summary>
    /// Text typed for people watching: key by key at the pace's rate, each character shown in the keys pill (a dot for a
    /// masked one), posted to <paramref name="window"/>. On the UI thread.
    /// </summary>
    private async Task TypeVisiblyAsync(Control control, IntPtr window, string text, bool masked)
    {
        Pace pace = Pace;
        foreach (string character in Characters(text))
        {
            _endpoint.KeyCast.Typed(control, character, masked);
            await _input.PostText(window, character).ConfigureAwait(true);
            await Task.Delay(pace.KeyMs).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Chords pressed for people watching: each shown as key caps a moment before it is pressed and a moment after.
    /// Posted to <paramref name="window"/>. On the UI thread.
    /// </summary>
    private async Task PressVisiblyAsync(Control control, IntPtr window, IReadOnlyList<Input.Chord> chords)
    {
        Pace pace = Pace;
        foreach (Input.Chord chord in chords)
        {
            _endpoint.KeyCast.Pressed(control, KeyCast.Caps(chord));
            await Task.Delay(pace.ChordMs).ConfigureAwait(true);
            await _input.PostChords(window, [chord]).ConfigureAwait(true);
            await Task.Delay(pace.ChordMs).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// A value written as typed, for <see cref="InputMode.Messages"/>, and in
    /// <see cref="InputMode.Direct"/> too when people watch: the control takes the focus, its text is selected and typed
    /// over. Null for controls that take no typing (the value is then set directly).
    /// </summary>
    private Func<Task?>? TypeValue(object element, string value)
    {
        if ((Mode == InputMode.Direct && !Pace.Shown) || InputControl(element) is not { } control)
            return null;
        if (control is not (TextBoxBase or NumericUpDown or ComboBox { DropDownStyle: not ComboBoxStyle.DropDownList }))
            return null;
        // A number is given in the invariant culture; a person types it as the app's culture writes it.
        if (
            control is NumericUpDown
            && double.TryParse(
                value,
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out double number
            )
        )
            value = number.ToString(System.Globalization.CultureInfo.CurrentCulture);
        return () =>
        {
            FocusOn(control);
            switch (control)
            {
                case TextBoxBase box:
                    box.SelectAll();
                    break;
                case ComboBox combo:
                    combo.SelectAll();
                    break;
                case NumericUpDown number:
                    number.Select(0, number.Text.Length);
                    break;
            }
            IntPtr window = KeysWindow(control);
            if (Pace.Shown)
                return value.Length == 0
                    ? PressVisiblyAsync(control, window, Input.ParseChords("Delete"))
                    : TypeVisiblyAsync(control, window, value, IsMasked(control));
            return value.Length == 0 ? _input.PostChords(window, Input.ParseChords("Delete")) : _input.PostText(window, value);
        };
    }

    public Task<string?> ClipboardAsync(string? text = null, CancellationToken cancellation = default) =>
        _ui.InvokeAsync(
            () =>
            {
                if (text is not null)
                {
                    if (text.Length == 0)
                        Clipboard.Clear();
                    else
                        Clipboard.SetText(text);
                }
                return Clipboard.ContainsText() ? Clipboard.GetText() : null;
            },
            cancellation
        );

    // ---- Settings ---------------------------------------------------------------------------------------------------

    public Task<AutomationSettings> SettingsAsync(AutomationSettings change, CancellationToken cancellation = default) =>
        Task.FromResult(_endpoint.Configure(change));

    public Task CaptionAsync(string? text, CancellationToken cancellation = default)
    {
        _endpoint.Caption(text);
        return Task.CompletedTask;
    }
}
