using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.VisualTree;
using Unison.Protocol;

namespace Unison.Endpoint.Avalonia;

internal sealed partial class UiAutomationService
{
    private InputMode Mode => _endpoint.Settings.Input ?? InputMode.Direct;

    /// <summary>How slowly actions go now, for people watching.</summary>
    private Pace Pace => _endpoint.Visuals.Pace;

    /// <summary>A click at a point of a top level, as raw input, once what is drawn there is the layout the point is from.</summary>
    private Func<Task?> ClickAt(TopLevel top, Point at, Protocol.MouseButton button, Protocol.MouseAction action)
    {
        return async () =>
        {
            await RawInput.RenderedAsync(top).ConfigureAwait(true);
            Raw.Mouse(top, at, button, action);
            if (action != Protocol.MouseAction.Move)
                Raw.Leave(top);
        };
    }

    // ---- Mouse ------------------------------------------------------------------------------------------------------

    public Task<ActionResult> MouseAsync(
        string target,
        int x,
        int y,
        Protocol.MouseAction action = Protocol.MouseAction.Click,
        Protocol.MouseButton button = Protocol.MouseButton.Left,
        int timeoutMs = 0,
        CancellationToken cancellation = default
    ) =>
        InputOnTargetAsync(
            target,
            timeoutMs,
            capabilities =>
            {
                if (Elements.SpotOf(capabilities.Element) is not { } spot)
                    throw AutomationException.NotReady($"\"{target}\" is not shown.");
                return ClickAt(spot.Top, spot.Rect.TopLeft + new Point(x, y), button, action);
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
        Protocol.MouseButton button = Protocol.MouseButton.Left,
        int timeoutMs = 0,
        CancellationToken cancellation = default
    )
    {
        (TopLevel Top, PixelPoint Screen)? end = null;
        if (toTarget is not null)
            end = await OnTargetAsync(
                    toTarget,
                    timeoutMs,
                    false,
                    capabilities =>
                        Elements.SpotOf(capabilities.Element) is { } spot
                            ? (spot.Top, spot.Top.PointToScreen(spot.Rect.TopLeft + new Point(toX, toY)))
                            : throw AutomationException.NotReady($"\"{toTarget}\" is not shown."),
                    cancellation
                )
                .ConfigureAwait(false);
        return await InputOnTargetAsync(
                target,
                timeoutMs,
                capabilities =>
                {
                    if (Elements.SpotOf(capabilities.Element) is not { } spot)
                        throw AutomationException.NotReady($"\"{target}\" is not shown.");
                    TopLevel top = spot.Top;
                    Point from = spot.Rect.TopLeft + new Point(fromX, fromY);
                    Point to = end is { } other ? top.PointToClient(other.Screen) : spot.Rect.TopLeft + new Point(toX, toY);
                    TopLevel? over = end?.Top;
                    Pace pace = Pace;
                    return async () =>
                    {
                        await RawInput.RenderedAsync(top).ConfigureAwait(true);
                        if (pace.Shown)
                            await Raw.DragAsync(top, from, to, button, over, pace.DragMs, at => _endpoint.Visuals.Follow(top, at))
                                .ConfigureAwait(true);
                        else
                            await Raw.DragAsync(top, from, to, button, over).ConfigureAwait(true);
                        Raw.Leave(top);
                        if (over is not null && !ReferenceEquals(over, top))
                            Raw.Leave(over);
                    };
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
                if (Elements.SpotOf(capabilities.Element) is not { } spot)
                    throw AutomationException.NotReady($"\"{target}\" is not shown.");
                Point at = x < 0 || y < 0 ? spot.Rect.Center : spot.Rect.TopLeft + new Point(x, y);
                string where = Elements.PathOf(capabilities.Element);
                return async () =>
                {
                    await RawInput.RenderedAsync(spot.Top).ConfigureAwait(true);
                    await Dropping.DropAsync(Raw, spot.Top, at, data, where).ConfigureAwait(true);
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
                Control control = capabilities.Element;
                if (!control.Focusable && !control.GetVisualDescendants().OfType<InputElement>().Any(each => each.Focusable))
                    throw AutomationException.NotSupported($"{Elements.PathOf(control)} cannot take the focus.");
                return Run(() => FocusOn(control));
            },
            cancellation
        );

    /// <summary>Gives a control the focus, or the first control inside it that can take it.</summary>
    private static void FocusOn(Control control)
    {
        if (control.Focusable && control.Focus())
            return;
        control.GetVisualDescendants().OfType<InputElement>().FirstOrDefault(each => each.Focusable && each.IsEffectivelyEnabled)?.Focus();
    }

    public Task<string?> FocusedAsync(CancellationToken cancellation = default) =>
        _ui.InvokeAsync(() => FocusedControl() is { } focused ? Elements.PathOf(focused) : null, cancellation);

    /// <summary>The control with the keyboard's focus: in an open pop-up, else in the newest window that has one.</summary>
    private static Control? FocusedControl()
    {
        foreach (Window window in Elements.Windows())
        {
            foreach (Popup popup in Elements.OpenPopups(window))
            {
                if (popup.Child is { } child && TopLevel.GetTopLevel(child)?.FocusManager?.GetFocusedElement() is Control inPopup)
                    return inPopup;
            }
            if (window.FocusManager?.GetFocusedElement() is Control focused)
                return focused;
        }
        return null;
    }

    /// <summary>
    /// Keyboard input to a target (the focused control when null): it takes the focus, then the input goes to the top
    /// level that has it. At a pace slower than full speed, <paramref name="paced"/> sends it instead, with the top level
    /// and whether the focused control hides what is typed.
    /// </summary>
    private async Task<ActionResult> KeyboardAsync(
        string? target,
        int timeoutMs,
        Action<TopLevel> raw,
        Func<TopLevel, bool, Task> paced,
        CancellationToken cancellation
    )
    {
        Func<Control?, Func<Task?>> run = control =>
            () =>
            {
                if (control is not null && !control.IsKeyboardFocusWithin)
                    FocusOn(control);
                Control? focused = FocusedControl() ?? control;
                TopLevel top = (focused is null ? null : TopLevel.GetTopLevel(focused)) ?? Main;
                if (Pace.Shown)
                    return paced(top, IsMasked(focused));
                raw(top);
                return null;
            };
        if (target is null)
        {
            (Func<Task?> action, Spot? at) = await _ui.InvokeAsync(
                    () =>
                    {
                        Control? focused = FocusedControl();
                        return (run(null), focused is null ? null : Elements.SpotOf(focused));
                    },
                    cancellation
                )
                .ConfigureAwait(false);
            return await PerformAsync(action, at, cancellation).ConfigureAwait(false);
        }
        return await InputOnTargetAsync(target, timeoutMs, capabilities => run(capabilities.Element), cancellation).ConfigureAwait(false);
    }

    /// <summary>Whether a control hides what is typed in it, as a password box does.</summary>
    private static bool IsMasked(Control? control) => control is TextBox { PasswordChar: not '\0', RevealPassword: false };

    public Task<ActionResult> TypeAsync(string? target, string text, int timeoutMs = 0, CancellationToken cancellation = default) =>
        KeyboardAsync(target, timeoutMs, top => Raw.Type(top, text), (top, masked) => TypeVisiblyAsync(top, text, masked), cancellation);

    public Task<ActionResult> KeysAsync(string? target, string keys, int timeoutMs = 0, CancellationToken cancellation = default)
    {
        List<Chord> chords = Chord.Parse(keys);
        return KeyboardAsync(target, timeoutMs, top => Raw.Press(top, chords), (top, _) => PressVisiblyAsync(top, chords), cancellation);
    }

    /// <summary>
    /// Text typed for people watching: key by key at the pace's rate, each character shown in the keys pill (a dot for a
    /// masked one). On the UI thread.
    /// </summary>
    private async Task TypeVisiblyAsync(TopLevel top, string text, bool masked)
    {
        Pace pace = Pace;
        foreach (string character in AutomationVisuals.Characters(text))
        {
            Raw.Type(top, character);
            _endpoint.Visuals.Typed(top, character, masked);
            await Task.Delay(pace.KeyMs).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Chords pressed for people watching: each shown as key caps a moment before it is pressed and a moment after. On
    /// the UI thread.
    /// </summary>
    private async Task PressVisiblyAsync(TopLevel top, IReadOnlyList<Chord> chords)
    {
        Pace pace = Pace;
        foreach (Chord chord in chords)
        {
            _endpoint.Visuals.Pressed(top, chord.Caps());
            await Task.Delay(pace.ChordMs).ConfigureAwait(true);
            Raw.Press(top, [chord]);
            await Task.Delay(pace.ChordMs).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// A value written as typed, for <see cref="InputMode.Messages"/>, and in
    /// <see cref="InputMode.Direct"/> too when people watch: the control's text box takes the focus, its text is selected
    /// and typed over. Null for controls that take no typing.
    /// </summary>
    private Func<Task?>? TypeValue(Control element, string value)
    {
        if (Mode == InputMode.Direct && !Pace.Shown)
            return null;
        TextBox? box = element switch
        {
            TextBox own => own,
            NumericUpDown or AutoCompleteBox or CalendarDatePicker => element.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(),
            _ => null,
        };
        if (box is null)
            return null;
        bool commit = element is NumericUpDown or CalendarDatePicker;
        // A number is given in the invariant culture and typed as the control reads it.
        if (
            element is NumericUpDown number
            && decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal parsed)
        )
            value = parsed.ToString(number.NumberFormat ?? NumberFormatInfo.CurrentInfo);
        return () =>
        {
            box.Focus();
            box.SelectAll();
            TopLevel top = TopLevel.GetTopLevel(box) ?? Main;
            List<Chord> enter = [new Chord(Key.Enter, false, false, false)];
            List<Chord> delete = [new Chord(Key.Delete, false, false, false)];
            if (Pace.Shown)
                return TypeValueVisiblyAsync(top, value, IsMasked(box), commit ? enter : null, delete);
            if (value.Length == 0)
                Raw.Press(top, delete);
            else
                Raw.Type(top, value);
            if (commit)
                Raw.Press(top, enter);
            return null;
        };
    }

    private async Task TypeValueVisiblyAsync(TopLevel top, string value, bool masked, List<Chord>? commit, List<Chord> delete)
    {
        if (value.Length == 0)
            await PressVisiblyAsync(top, delete).ConfigureAwait(true);
        else
            await TypeVisiblyAsync(top, value, masked).ConfigureAwait(true);
        if (commit is not null)
            await PressVisiblyAsync(top, commit).ConfigureAwait(true);
    }

    public Task<string?> ClipboardAsync(string? text = null, CancellationToken cancellation = default) =>
        _ui.InvokeAsync<string?>(async () =>
        {
            IClipboard clipboard = Main.Clipboard ?? throw AutomationException.NotSupported("This platform has no clipboard.");
            if (text is not null)
            {
                if (text.Length == 0)
                    await clipboard.ClearAsync();
                else
                    await clipboard.SetTextAsync(text);
            }
            return await clipboard.TryGetTextAsync();
        });
}
