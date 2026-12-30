using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Unison.Endpoint.Recording;
using Unison.Protocol;

namespace Unison.Endpoint.Avalonia;

/// <summary>
/// Watches the input of every top level before its controls get it, the system's and raw alike: to let a person pick a
/// control, whose input it then keeps from the app, and to record what a person does, whose input it only looks at.
/// </summary>
internal sealed class InputWatch : IRecordingSite, IDisposable
{
    private readonly AvaloniaAutomationEndpoint _endpoint;
    private readonly UiThread _ui;
    private readonly Func<Control, Capabilities> _capabilities;
    private readonly Func<Control, ControlInfo> _describe;
    private readonly List<IDisposable> _handlers = [];

    private TaskCompletionSource<Control?>? _pick;
    private Control? _hovered;
    private Control? _pickPressed;
    private bool _swallowEscape;
    private DispatcherTimer? _escapeWatch;

    private Recorder? _recorder;
    private Control? _pressed;

    public InputWatch(
        AvaloniaAutomationEndpoint endpoint,
        UiThread ui,
        Func<Control, Capabilities> capabilities,
        Func<Control, ControlInfo> describe
    )
    {
        _endpoint = endpoint;
        _ui = ui;
        _capabilities = capabilities;
        _describe = describe;
        _endpoint.NoDriver += EndRecording;
    }

    // ---- Picking ----------------------------------------------------------------------------------------------------

    public async Task<ControlInfo?> PickAsync(int timeoutMs, CancellationToken cancellation)
    {
        TaskCompletionSource<Control?> chosen = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await _ui.InvokeAsync(
                () =>
                {
                    if (_pick is not null)
                        throw AutomationException.NotReady("A pick is going on.");
                    _pick = chosen;
                    _hovered = null;
                    _pickPressed = null;
                    Listen();
                    if (OperatingSystem.IsWindows())
                    {
                        // The app may not be in front while a person points at it, and then Esc does not come to it.
                        _escapeWatch = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
                        _escapeWatch.Tick += (_, _) =>
                        {
                            if ((GetAsyncKeyState(0x1B) & 0x8000) != 0)
                            {
                                _swallowEscape = true;
                                FinishPick(null);
                            }
                        };
                        _escapeWatch.Start();
                    }
                },
                cancellation
            )
            .ConfigureAwait(false);
        _endpoint.Publish("picking", "started");
        using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        if (timeoutMs > 0)
            limit.CancelAfter(timeoutMs);
        using CancellationTokenRegistration registration = limit.Token.Register(() => _ui.Post(() => FinishPick(null)));
        Control? element = await chosen.Task.ConfigureAwait(false);
        if (element is null)
            return null;
        return await _ui.InvokeAsync(() => _describe(element), cancellation).ConfigureAwait(false);
    }

    private void FinishPick(Control? element)
    {
        if (_pick is not { } chosen)
            return;
        _pick = null;
        _hovered = null;
        _pickPressed = null;
        _escapeWatch?.Stop();
        _escapeWatch = null;
        _endpoint.Visuals.Unmark();
        if (_swallowEscape)
            DispatcherTimer.RunOnce(
                () =>
                {
                    _swallowEscape = false;
                    StopListeningIfIdle();
                },
                TimeSpan.FromMilliseconds(500)
            );
        else
            StopListeningIfIdle();
        chosen.TrySetResult(element);
    }

    private void Hover(Control? element)
    {
        element = Pickable(element);
        if (ReferenceEquals(element, _hovered))
            return;
        _hovered = element;
        if (element is null || Elements.SpotOf(element) is not { } spot)
        {
            _endpoint.Visuals.Unmark();
            return;
        }
        string target = Target(element);
        _endpoint.Visuals.Mark(spot, target);
        _endpoint.Publish("picking", target);
    }

    /// <summary>What a person pointing at a control means: the nearest control around it, not a template's part, with a name or that can do something.</summary>
    private Control? Pickable(Control? element)
    {
        for (Control? at = element; at is not null; at = Elements.Parent(at))
        {
            if (at.TemplatedParent is not null || at is TopLevel and not Window)
                continue;
            if (Elements.Name(at).Length > 0 || _capabilities(at).Names().Count > 0)
                return at;
        }
        return element;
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
                Listen();
            },
            cancellation
        );

    public async Task<IReadOnlyList<RecordedAction>> StopRecordingAsync(CancellationToken cancellation)
    {
        if (!await _ui.InvokeAsync(() => _recorder is not null, cancellation).ConfigureAwait(false))
            throw AutomationException.NotReady("No recording is going on.");
        // What the last input left to compare runs first.
        await _ui.SettleAsync(cancellation).ConfigureAwait(false);
        return await _ui.InvokeAsync(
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
            )
            .ConfigureAwait(false);
    }

    /// <summary>A recording the driver that started it left on ends with it: the next driver can record.</summary>
    private void EndRecording()
    {
        if (_recorder is null)
            return;
        _recorder = null;
        StopListeningIfIdle();
    }

    private void Later(Recorder recorder, Action compare)
    {
        recorder.Scheduled++;
        Dispatcher.UIThread.Post(
            () =>
            {
                recorder.Scheduled--;
                if (ReferenceEquals(_recorder, recorder))
                    compare();
            },
            DispatcherPriority.Background
        );
    }

    private void OnPressedRecord(Recorder recorder, TopLevel top, PointerPressedEventArgs e)
    {
        Control? source = e.Source as Control;
        Control? at = RecordTarget(source);
        Control? focused = Focused(top);
        _pressed = at;
        recorder.Begin(at);
        recorder.Begin(focused);
        bool twice = e.ClickCount == 2 && e.GetCurrentPoint(top).Properties.IsLeftButtonPressed;
        Later(
            recorder,
            () =>
            {
                recorder.Compare(at, false);
                if (!ReferenceEquals(at, focused))
                    recorder.Compare(focused, false);
                recorder.FocusAt(Focused(top));
                if (twice && at is not null)
                    recorder.Activate(at);
            }
        );
    }

    private void OnReleasedRecord(Recorder recorder, TopLevel top, PointerReleasedEventArgs e)
    {
        Control? source = e.Source as Control;
        Control? at = RecordTarget(source);
        Control? pressed = _pressed;
        _pressed = null;
        bool left = e.InitialPressMouseButton == global::Avalonia.Input.MouseButton.Left;
        bool right = e.InitialPressMouseButton == global::Avalonia.Input.MouseButton.Right;
        // Captured by what was pressed, the release's source may be a part of it.
        bool same = at is not null && ReferenceEquals(at, pressed);
        if (left && same && at is MenuItem item)
        {
            if (item.ItemCount == 0)
                recorder.Menu(MenuPath(item));
            return;
        }
        if (left && same)
            recorder.BeforeClick(at);
        Control? focused = Focused(top);
        Later(
            recorder,
            () =>
            {
                recorder.Compare(at, left && same);
                if (!ReferenceEquals(at, focused))
                    recorder.Compare(focused, false);
                recorder.FocusAt(Focused(top));
                if (!right)
                    return;
                for (Control? each = source; each is not null; each = Elements.Parent(each))
                {
                    if (each.ContextMenu is { IsOpen: true })
                    {
                        recorder.OpenMenu(each);
                        break;
                    }
                }
            }
        );
    }

    private void OnKeyDownRecord(Recorder recorder, TopLevel top, KeyEventArgs e)
    {
        if (
            e.Key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin
        )
            return;
        Control? focused = Focused(top);
        recorder.Begin(focused);
        string? chord = Shortcut(e, focused, top);
        Later(
            recorder,
            () =>
            {
                recorder.Compare(focused, false);
                recorder.FocusAt(Focused(top));
                if (chord is not null)
                    recorder.Keys(focused, chord);
            }
        );
    }

    private void OnKeyUpRecord(Recorder recorder, TopLevel top, KeyEventArgs e)
    {
        Control? focused = Focused(top);
        // A button or check box acts when the space bar comes back up.
        bool space = e.Key == Key.Space && focused is not null && !IsTextInput(focused, top);
        Later(
            recorder,
            () =>
            {
                recorder.Compare(focused, space);
                recorder.FocusAt(Focused(top));
            }
        );
    }

    private void OnTextRecord(Recorder recorder, TopLevel top)
    {
        Control? focused = Focused(top);
        recorder.Begin(focused);
        Later(
            recorder,
            () =>
            {
                recorder.Compare(focused, false);
                recorder.FocusAt(Focused(top));
            }
        );
    }

    private string? Shortcut(KeyEventArgs e, Control? focused, TopLevel top)
    {
        bool control = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        bool alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        bool function = e.Key is >= Key.F1 and <= Key.F24;
        bool text = focused is not null && IsTextInput(focused, top);
        bool inGrid = RawFocused(top) is { } raw && InGrid(raw);
        // F2 on a grid opens the cell's edit, which is recorded when it ends.
        if (e.Key == Key.F2 && inGrid)
            return null;
        if (!control && !alt && !function)
        {
            bool multiline = RawFocused(top) is TextBox { AcceptsReturn: true };
            bool plain =
                (e.Key == Key.Enter && !multiline && !inGrid) || (e.Key == Key.Escape && !inGrid) || (e.Key == Key.Delete && !text);
            if (!plain)
                return null;
        }
        if (
            control
            && !alt
            && text
            && e.Key
                is Key.A
                    or Key.C
                    or Key.V
                    or Key.X
                    or Key.Z
                    or Key.Y
                    or Key.Left
                    or Key.Right
                    or Key.Home
                    or Key.End
                    or Key.Back
                    or Key.Delete
        )
            return null;
        List<string> parts = [];
        if (control)
            parts.Add("Ctrl");
        if (shift)
            parts.Add("Shift");
        if (alt)
            parts.Add("Alt");
        parts.Add(KeyName(e.Key));
        return string.Join("+", parts);
    }

    private static string KeyName(Key key) =>
        key switch
        {
            >= Key.D0 and <= Key.D9 => ((char)('0' + (key - Key.D0))).ToString(),
            Key.Enter => "Enter",
            Key.Escape => "Esc",
            _ => key.ToString(),
        };

    private static bool IsTextInput(Control focused, TopLevel top) =>
        focused is TextBox or NumericUpDown or AutoCompleteBox or CalendarDatePicker || RawFocused(top) is TextBox;

    private static bool InGrid(Control control)
    {
        for (Control? at = control; at is not null; at = at.GetVisualParent() as Control)
        {
            if (Elements.IsOfType(at, "DataGrid"))
                return true;
        }
        return false;
    }

    /// <summary>A menu item's path of texts, as <c>MenuAsync</c> finds it.</summary>
    private static string MenuPath(MenuItem item)
    {
        List<string> parts = [];
        for (Control? at = item; at is MenuItem each; at = each.Parent as Control)
            parts.Add(Elements.OwnText(each).Replace("\\", "\\\\").Replace("/", "\\/"));
        parts.Reverse();
        return string.Join("/", parts);
    }

    // ---- What is where ----------------------------------------------------------------------------------------------

    private static Control? RawFocused(TopLevel top) => top.FocusManager?.GetFocusedElement() as Control;

    private Control? Focused(TopLevel top) => RecordTarget(RawFocused(top));

    /// <summary>
    /// The control an input on this one means: not a template's part or an item's container, but the control that holds
    /// them and can do something. A check box in a list is the list's, a cell's editor the grid's.
    /// </summary>
    private Control? RecordTarget(Control? element)
    {
        if (element is null)
            return null;
        for (Control? at = element; at is not null; at = at.GetVisualParent() as Control)
        {
            if (Elements.IsOfType(at, "DataGrid"))
                return at;
        }
        for (Control? at = element; at is not null; at = Elements.Parent(at))
        {
            if (at is ToggleButton && OwnerList(at) is { } list)
                return list;
            if (at.TemplatedParent is not null || at is TreeViewItem or ScrollViewer or ScrollBar or TopLevel)
                continue;
            if (at is MenuItem)
                return at;
            if (_capabilities(at).Names().Count > 0)
                return at;
        }
        return null;
    }

    private ListBox? OwnerList(Control toggle)
    {
        for (Control? at = Elements.Parent(toggle); at is not null; at = Elements.Parent(at))
        {
            if (at is ListBox list)
                return _capabilities(list).Get<ICheckableItems>() is not null ? list : null;
            if (at is not ListBoxItem and not ContentPresenter && at.TemplatedParent is null)
                return null;
        }
        return null;
    }

    // ---- The recorder's questions -----------------------------------------------------------------------------------

    public T? Get<T>(object element)
        where T : class => _capabilities((Control)element).Get<T>();

    public string Target(object element) => Elements.TargetOf((Control)element);

    public bool IsPassword(object element) => element is TextBox { PasswordChar: not '\0' };

    public bool IsExclusive(object element) => element is RadioButton;

    public bool IsList(object element) => false;

    public bool IsEditing(object element) => false;

    public string? DialogOf(object element) =>
        element is Button button && Elements.WindowOf(button) is { IsDialog: true } window && Elements.Text(button).Length > 0
            ? window.Title ?? ""
            : null;

    public string TextOf(object element) => Elements.Text((Control)element);

    public void Publish(string code) => _endpoint.Publish("recorded", code);

    // ---- Listening --------------------------------------------------------------------------------------------------

    private void Listen()
    {
        if (_handlers.Count > 0)
            return;
        const RoutingStrategies Tunnel = RoutingStrategies.Tunnel;
        _handlers.Add(InputElement.PointerMovedEvent.AddClassHandler<TopLevel>(OnMoved, Tunnel, true));
        _handlers.Add(InputElement.PointerPressedEvent.AddClassHandler<TopLevel>(OnPressed, Tunnel, true));
        _handlers.Add(InputElement.PointerReleasedEvent.AddClassHandler<TopLevel>(OnReleased, Tunnel, true));
        _handlers.Add(InputElement.KeyDownEvent.AddClassHandler<TopLevel>(OnKeyDown, Tunnel, true));
        _handlers.Add(InputElement.KeyUpEvent.AddClassHandler<TopLevel>(OnKeyUp, Tunnel, true));
        _handlers.Add(InputElement.TextInputEvent.AddClassHandler<TopLevel>(OnTextInput, Tunnel, true));
    }

    private void StopListeningIfIdle()
    {
        if (_pick is not null || _recorder is not null || _swallowEscape)
            return;
        foreach (IDisposable handler in _handlers)
            handler.Dispose();
        _handlers.Clear();
    }

    private void OnMoved(TopLevel top, PointerEventArgs e)
    {
        if (_pick is null)
            return;
        Hover(top.InputHitTest(e.GetPosition(top), false) as Control ?? e.Source as Control);
        e.Handled = true;
    }

    private void OnPressed(TopLevel top, PointerPressedEventArgs e)
    {
        if (_pick is not null)
        {
            if (e.GetCurrentPoint(top).Properties.IsLeftButtonPressed)
                _pickPressed = Pickable(top.InputHitTest(e.GetPosition(top), false) as Control ?? e.Source as Control);
            e.Handled = true;
        }
        else if (_recorder is { } recorder)
        {
            OnPressedRecord(recorder, top, e);
        }
    }

    private void OnReleased(TopLevel top, PointerReleasedEventArgs e)
    {
        if (_pick is not null)
        {
            e.Handled = true;
            if (e.InitialPressMouseButton == global::Avalonia.Input.MouseButton.Left)
                FinishPick(Pickable(top.InputHitTest(e.GetPosition(top), false) as Control ?? e.Source as Control) ?? _pickPressed);
        }
        else if (_recorder is { } recorder)
        {
            OnReleasedRecord(recorder, top, e);
        }
    }

    private void OnKeyDown(TopLevel top, KeyEventArgs e)
    {
        if (_pick is not null)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                _swallowEscape = true;
                FinishPick(null);
            }
        }
        else if (_recorder is { } recorder)
        {
            OnKeyDownRecord(recorder, top, e);
        }
    }

    private void OnKeyUp(TopLevel top, KeyEventArgs e)
    {
        if (_swallowEscape && e.Key == Key.Escape)
        {
            e.Handled = true;
            _swallowEscape = false;
            StopListeningIfIdle();
        }
        else if (_pick is null && _recorder is { } recorder)
        {
            OnKeyUpRecord(recorder, top, e);
        }
    }

    private void OnTextInput(TopLevel top, TextInputEventArgs e)
    {
        if (_pick is null && _recorder is { } recorder)
            OnTextRecord(recorder, top);
    }

    public void Dispose()
    {
        _endpoint.NoDriver -= EndRecording;
        _pick?.TrySetResult(null);
        _pick = null;
        _recorder = null;
        _swallowEscape = false;
        _escapeWatch?.Stop();
        _escapeWatch = null;
        foreach (IDisposable handler in _handlers)
            handler.Dispose();
        _handlers.Clear();
    }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);
}
