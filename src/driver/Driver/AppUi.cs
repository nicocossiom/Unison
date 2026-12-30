using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Unison.Driver.Controls;
using Unison.Protocol;
using StreamJsonRpc;

namespace Unison.Driver;

/// <summary>
/// An app's windows and controls, as a test uses them. Targets and items are written as <see cref="IUiAutomation"/>
/// describes: <c>videoPlayer/qualityCombo</c>, <c>text=OK</c>, <c>type=Button#2</c>; items by text, <c>key:…</c> or
/// <c>#n</c>. Every call waits for its target; a call that cannot be done throws <see cref="AutomationFailedException"/>
/// with what the app shows instead. Every call is kept in the session's timeline.
/// </summary>
public sealed class AppUi
{
    private readonly AutomatedApp _app;
    private readonly IUiAutomation _raw;
    private long _errorsBefore;
    private bool _tested;

    internal AppUi(AutomatedApp app, IUiAutomation raw)
    {
        _app = app;
        _raw = raw;
    }

    /// <summary>
    /// A wait as the endpoint takes it: the time given, or the session's default (zero: the endpoint's own). A time of
    /// zero given is a check made once, now: the smallest wait the endpoint knows, 1 ms.
    /// </summary>
    private int Wait(TimeSpan? timeout) => Milliseconds(timeout, _app.Session.Options.DefaultTimeout);

    private static int Milliseconds(TimeSpan? given, TimeSpan fallback) =>
        given is { } time
            ? (time >= TimeSpan.Zero && time < TimeSpan.FromMilliseconds(1) ? 1 : (int)time.TotalMilliseconds)
            : (int)fallback.TotalMilliseconds;

    /// <summary>An action, kept in the timeline as one.</summary>
    internal Task<T> ActAsync<T>(string what, Func<Task<T>> call, CancellationToken cancellation = default) =>
        CallAsync(TimelineKind.Action, what, call, cancellation);

    /// <summary>A read or a wait, kept in the timeline as one.</summary>
    internal Task<T> ReadAsync<T>(string what, Func<Task<T>> call, CancellationToken cancellation = default) =>
        CallAsync(TimelineKind.Read, what, call, cancellation);

    internal Task ReadAsync(string what, Func<Task> call, CancellationToken cancellation = default) =>
        CallAsync(
            TimelineKind.Read,
            what,
            async () =>
            {
                await call().ConfigureAwait(false);
                return 0;
            },
            cancellation
        );

    private async Task<T> CallAsync<T>(TimelineKind kind, string what, Func<Task<T>> call, CancellationToken cancellation)
    {
        // Nothing is sent while a person has control of one of the session's computers.
        await _app.Session.WaitWhileControlledAsync(cancellation).ConfigureAwait(false);
        if (kind == TimelineKind.Action)
            await _app.Session.BeforeActionAsync().ConfigureAwait(false);
        long pauses = _app.Session.Pauses;
        Stopwatch clock = Stopwatch.StartNew();
        DateTimeOffset start = DateTimeOffset.Now;
        try
        {
            T result = await call().ConfigureAwait(false);
            string outcome = result is ActionResult { Completed: false, Dialog: { } dialog } ? $" → dialog \"{dialog}\"" : "";
            _app.Session.Record(_app, start, kind, what + outcome, clock.Elapsed, null);
            // People watching see what it did before the next.
            if (kind == TimelineKind.Action)
                await _app.Session.AfterActionAsync(cancellation).ConfigureAwait(false);
            return result;
        }
        catch (RemoteInvocationException exception)
            when (exception.ErrorCode is ErrorCodes.Timeout or ErrorCodes.NotFound or ErrorCodes.NotReady && _app.Session.Pauses != pauses)
        {
            // Its time ran out while a person had control: that time does not count, so it starts again.
            return await CallAsync(kind, what, call, cancellation).ConfigureAwait(false);
        }
        catch (RemoteInvocationException exception)
        {
            _app.Session.Record(_app, start, kind, what, clock.Elapsed, exception.Message);
            throw new AutomationFailedException(exception.ErrorCode, exception.Message, exception);
        }
        catch (Exception exception) when (exception is ConnectionLostException or ObjectDisposedException)
        {
            AutomatedApp.Departure gone = await _app.GoneAsync().ConfigureAwait(false);
            // An action whose effect is to close the app (the last window's button, the answer that ends it) has
            // done what it was for when the app then ends cleanly; the endpoint goes with it before it can reply.
            if (kind == TimelineKind.Action && gone.Clean && typeof(T) == typeof(ActionResult))
            {
                _app.Session.Record(_app, start, kind, $"{what} → {gone.Says.TrimEnd('.')}", clock.Elapsed, null);
                return (T)(object)new ActionResult(true, null);
            }
            _app.Session.Record(_app, start, kind, what, clock.Elapsed, gone.Says);
            throw new AutomationFailedException(ErrorCodes.AppError, gone.Says, exception);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _app.Session.Record(_app, start, kind, what, clock.Elapsed, exception.Message);
            throw;
        }
    }

    private static string Q(string? text) =>
        text is null ? "" : "\"" + (text.Length > 80 ? text.Substring(0, 80) + "…" : text).Replace("\n", "⏎") + "\"";

    // ---- Reading ----------------------------------------------------------------------------------------------------

    /// <summary>The open forms, newest first.</summary>
    public Task<IReadOnlyList<ControlInfo>> FormsAsync(CancellationToken cancellation = default) =>
        ReadAsync("Forms", () => _raw.FormsAsync(cancellation), cancellation);

    /// <summary>The controls under a target (every open window when null), to <paramref name="depth"/> levels (0: all).</summary>
    public Task<IReadOnlyList<ControlNode>> TreeAsync(string? target = null, int depth = 0, CancellationToken cancellation = default) =>
        ReadAsync($"Tree {target}", () => _raw.TreeAsync(target, depth, cancellation), cancellation);

    /// <summary>A control: what it is, its state, what it can do.</summary>
    public Task<ControlInfo> DescribeAsync(string target, TimeSpan? timeout = null, CancellationToken cancellation = default) =>
        ReadAsync($"Describe {target}", () => _raw.DescribeAsync(target, Wait(timeout), cancellation), cancellation);

    /// <summary>Whether the target exists now, without waiting.</summary>
    public Task<bool> ExistsAsync(string target, CancellationToken cancellation = default) =>
        ReadAsync($"Exists {target}", () => _raw.ExistsAsync(target, cancellation), cancellation);

    /// <summary>The text a control shows.</summary>
    public Task<string> TextAsync(string target, TimeSpan? timeout = null, CancellationToken cancellation = default) =>
        ReadAsync($"Text of {target}", () => _raw.TextAsync(target, Wait(timeout), cancellation), cancellation);

    /// <summary>A control's value (text box, number, date, slider…) as text.</summary>
    public Task<string?> ValueAsync(string target, TimeSpan? timeout = null, CancellationToken cancellation = default) =>
        ReadAsync($"Value of {target}", () => _raw.ValueAsync(target, Wait(timeout), cancellation), cancellation);

    /// <summary>A property of a control by its path (<c>SelectedItem.Text</c>), as text.</summary>
    public Task<string?> GetAsync(string target, string property, TimeSpan? timeout = null, CancellationToken cancellation = default) =>
        ReadAsync($"Get {target}.{property}", () => _raw.GetAsync(target, property, Wait(timeout), cancellation), cancellation);

    /// <summary>The items of a list, combo box, tab control…</summary>
    public Task<IReadOnlyList<ItemInfo>> ItemsAsync(string target, TimeSpan? timeout = null, CancellationToken cancellation = default) =>
        ReadAsync($"Items of {target}", () => _raw.ItemsAsync(target, Wait(timeout), cancellation), cancellation);

    /// <summary>A grid's columns and cells.</summary>
    public Task<GridData> GridAsync(string target, TimeSpan? timeout = null, CancellationToken cancellation = default) =>
        ReadAsync($"Grid {target}", () => _raw.GridAsync(target, Wait(timeout), cancellation), cancellation);

    /// <summary>A tree's nodes.</summary>
    public Task<IReadOnlyList<NodeInfo>> NodesAsync(string target, TimeSpan? timeout = null, CancellationToken cancellation = default) =>
        ReadAsync($"Nodes of {target}", () => _raw.NodesAsync(target, Wait(timeout), cancellation), cancellation);

    /// <summary>The panels and documents of the app's docking layouts: of one window (a target), of every window when null.</summary>
    public Task<IReadOnlyList<PanelInfo>> PanelsAsync(string? window = null, CancellationToken cancellation = default) =>
        ReadAsync("Panels", () => _raw.PanelsAsync(window, cancellation), cancellation);

    /// <summary>The dialogs open now.</summary>
    public Task<IReadOnlyList<DialogInfo>> DialogsAsync(CancellationToken cancellation = default) =>
        ReadAsync("Dialogs", () => _raw.DialogsAsync(cancellation), cancellation);

    /// <summary>
    /// What the app reported as errors since its endpoint started; only those numbered after <paramref name="after"/>
    /// when it is not 0.
    /// </summary>
    public Task<IReadOnlyList<ErrorInfo>> ErrorsAsync(long after = 0, CancellationToken cancellation = default) =>
        ReadAsync("Errors", () => _raw.ErrorsAsync(after, cancellation), cancellation);

    /// <summary>The errors up to this number are not the running test's: <see cref="ExpectNoErrorsAsync"/> looks past them.</summary>
    internal long ErrorsBefore => _errorsBefore;

    /// <summary>
    /// A test begins. The first test an app sees takes the errors since the app started (those of its startup too); a
    /// later one only those reported after it began.
    /// </summary>
    internal async Task MarkErrorsAsync(CancellationToken cancellation)
    {
        if (!_tested)
        {
            _errorsBefore = 0;
            return;
        }
        IReadOnlyList<ErrorInfo> errors = await _raw.ErrorsAsync(0, cancellation).ConfigureAwait(false);
        _errorsBefore = errors.Count > 0 ? errors[errors.Count - 1].Number : 0;
    }

    /// <summary>A test ended: outside one, all the errors since the app started count again.</summary>
    internal void EndErrors()
    {
        _tested = true;
        _errorsBefore = 0;
    }

    /// <summary>The control with the keyboard's focus (a target that finds it), or null.</summary>
    public Task<string?> FocusedAsync(CancellationToken cancellation = default) =>
        ReadAsync("Focused", () => _raw.FocusedAsync(cancellation), cancellation);

    /// <summary>The clipboard's text.</summary>
    public Task<string?> ClipboardAsync(CancellationToken cancellation = default) =>
        ReadAsync("Clipboard", () => _raw.ClipboardAsync(null, cancellation), cancellation);

    /// <summary>Writes text to the clipboard.</summary>
    public Task SetClipboardAsync(string text, CancellationToken cancellation = default) =>
        ActAsync($"Clipboard ← {Q(text)}", () => _raw.ClipboardAsync(text, cancellation), cancellation);

    // ---- Acting -----------------------------------------------------------------------------------------------------

    /// <summary>Clicks a button, link, check box, menu or tool bar item.</summary>
    public Task<ActionResult> ClickAsync(string target, TimeSpan? timeout = null, CancellationToken cancellation = default) =>
        ActAsync($"Click {target}", () => _raw.InvokeAsync(target, Wait(timeout), cancellation), cancellation);

    /// <summary>Checks a check box, radio button or checkable menu item.</summary>
    public Task<ActionResult> CheckAsync(string target, TimeSpan? timeout = null, CancellationToken cancellation = default) =>
        ActAsync($"Check {target}", () => _raw.SetCheckedAsync(target, true, Wait(timeout), cancellation), cancellation);

    /// <summary>Unchecks a check box or checkable menu item.</summary>
    public Task<ActionResult> UncheckAsync(string target, TimeSpan? timeout = null, CancellationToken cancellation = default) =>
        ActAsync($"Uncheck {target}", () => _raw.SetCheckedAsync(target, false, Wait(timeout), cancellation), cancellation);

    /// <summary>
    /// Writes a value: text, or a number or date in the invariant culture. In <see cref="InputMode.Direct"/> it is set
    /// through the control; in the other modes text boxes and number boxes are typed into.
    /// </summary>
    public Task<ActionResult> SetAsync(string target, string value, TimeSpan? timeout = null, CancellationToken cancellation = default) =>
        ActAsync($"Set {target} to {Q(value)}", () => _raw.SetValueAsync(target, value, Wait(timeout), cancellation), cancellation);

    /// <summary>Writes a number.</summary>
    public Task<ActionResult> SetAsync(string target, double value, TimeSpan? timeout = null, CancellationToken cancellation = default) =>
        SetAsync(target, value.ToString("R", CultureInfo.InvariantCulture), timeout, cancellation);

    /// <summary>Writes a date (and time).</summary>
    public Task<ActionResult> SetAsync(string target, DateTime value, TimeSpan? timeout = null, CancellationToken cancellation = default) =>
        SetAsync(target, value.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture), timeout, cancellation);

    /// <summary>Selects an item of a list, combo box, tab control, grid (a row by its text), card list…</summary>
    public Task<ActionResult> SelectAsync(string target, string item, TimeSpan? timeout = null, CancellationToken cancellation = default) =>
        ActAsync($"Select {Q(item)} in {target}", () => _raw.SelectAsync(target, item, Wait(timeout), cancellation), cancellation);

    /// <summary>Opens an item, as a double click does.</summary>
    public Task<ActionResult> OpenAsync(string target, string item, TimeSpan? timeout = null, CancellationToken cancellation = default) =>
        ActAsync($"Open {Q(item)} in {target}", () => _raw.ActivateAsync(target, item, Wait(timeout), cancellation), cancellation);

    /// <summary>Clicks one of an item's own buttons.</summary>
    public Task<ActionResult> ActAsync(
        string target,
        string item,
        string action,
        TimeSpan? timeout = null,
        CancellationToken cancellation = default
    ) =>
        ActAsync(
            $"{action} on {Q(item)} in {target}",
            () => _raw.ActAsync(target, item, action, Wait(timeout), cancellation),
            cancellation
        );

    /// <summary>Checks or unchecks an item.</summary>
    public Task<ActionResult> CheckItemAsync(
        string target,
        string item,
        bool value = true,
        TimeSpan? timeout = null,
        CancellationToken cancellation = default
    ) =>
        ActAsync(
            $"{(value ? "Check" : "Uncheck")} {Q(item)} in {target}",
            () => _raw.CheckItemAsync(target, item, value, Wait(timeout), cancellation),
            cancellation
        );

    /// <summary>Writes a grid's cell; the column by its header or <c>#n</c>, rows from 0.</summary>
    public Task<ActionResult> SetCellAsync(
        string target,
        int row,
        string column,
        string value,
        TimeSpan? timeout = null,
        CancellationToken cancellation = default
    ) =>
        ActAsync(
            $"Set {target}[{row}, {column}] to {Q(value)}",
            () => _raw.SetCellAsync(target, row, column, value, Wait(timeout), cancellation),
            cancellation
        );

    /// <summary>Selects a grid's row alone, rows from 0.</summary>
    public Task<ActionResult> SelectRowAsync(string target, int row, TimeSpan? timeout = null, CancellationToken cancellation = default) =>
        ActAsync($"Select row {row} of {target}", () => _raw.SelectRowAsync(target, row, Wait(timeout), cancellation), cancellation);

    /// <summary>Sorts a grid by a column, as a click on its header does.</summary>
    public Task<ActionResult> SortAsync(
        string target,
        string column,
        bool descending = false,
        TimeSpan? timeout = null,
        CancellationToken cancellation = default
    ) =>
        ActAsync(
            $"Sort {target} by {Q(column)}{(descending ? " descending" : "")}",
            () => _raw.SortAsync(target, column, descending, Wait(timeout), cancellation),
            cancellation
        );

    /// <summary>Selects a tree's node by its path of texts: <c>Root/Units/Alpha</c>.</summary>
    public Task<ActionResult> SelectNodeAsync(
        string target,
        string path,
        TimeSpan? timeout = null,
        CancellationToken cancellation = default
    ) => ActAsync($"Select {Q(path)} in {target}", () => _raw.SelectNodeAsync(target, path, Wait(timeout), cancellation), cancellation);

    /// <summary>Expands a tree's node, or opens a drop-down when <paramref name="path"/> is null.</summary>
    public Task<ActionResult> ExpandAsync(
        string target,
        string? path = null,
        TimeSpan? timeout = null,
        CancellationToken cancellation = default
    ) => ActAsync($"Expand {target} {Q(path)}", () => _raw.ExpandAsync(target, path, true, Wait(timeout), cancellation), cancellation);

    /// <summary>Collapses a tree's node, or closes a drop-down when <paramref name="path"/> is null.</summary>
    public Task<ActionResult> CollapseAsync(
        string target,
        string? path = null,
        TimeSpan? timeout = null,
        CancellationToken cancellation = default
    ) => ActAsync($"Collapse {target} {Q(path)}", () => _raw.ExpandAsync(target, path, false, Wait(timeout), cancellation), cancellation);

    /// <summary>
    /// Opens the context menu of an item (or of the control itself when <paramref name="item"/> is null), as a right
    /// click does; then <see cref="MenuAsync"/> clicks one of its items by its text.
    /// </summary>
    public Task<ActionResult> OpenMenuAsync(
        string target,
        string? item = null,
        TimeSpan? timeout = null,
        CancellationToken cancellation = default
    ) =>
        ActAsync($"Open the menu of {target} {Q(item)}", () => _raw.OpenMenuAsync(target, item, Wait(timeout), cancellation), cancellation);

    /// <summary>
    /// Clicks a menu item by its path of texts or names: <c>File/New plan</c>, a context menu's name first, or an open
    /// context menu's item by its text.
    /// </summary>
    public Task<ActionResult> MenuAsync(string path, TimeSpan? timeout = null, CancellationToken cancellation = default) =>
        ActAsync($"Menu {Q(path)}", () => _raw.MenuAsync(path, Wait(timeout), cancellation), cancellation);

    /// <summary>
    /// Shows, closes, floats, auto-hides or docks a panel by its title or key, among the panels of one window: the one
    /// <paramref name="window"/> (a target) names, else the app's active window.
    /// </summary>
    public Task<ActionResult> PanelAsync(
        string panel,
        PanelAction action,
        string? area = null,
        TimeSpan? timeout = null,
        string? window = null,
        CancellationToken cancellation = default
    ) =>
        ActAsync(
            $"{action} panel {Q(panel)} {area}",
            () => _raw.PanelAsync(panel, action, area, Wait(timeout), window, cancellation),
            cancellation
        );

    /// <summary>Clicks a dialog's button, waiting for the dialog (by title, or the newest when null) to open.</summary>
    public Task<ActionResult> AnswerAsync(
        string button,
        string? dialog = null,
        TimeSpan? timeout = null,
        CancellationToken cancellation = default
    ) => ActAsync($"Answer {Q(button)} {Q(dialog)}", () => _raw.AnswerAsync(button, dialog, Wait(timeout), cancellation), cancellation);

    /// <summary>
    /// Answers Windows' Open, Save or folder dialog (by title, or the newest when null) with a path, as typed into its
    /// file name box and confirmed, waiting for the dialog to open.
    /// </summary>
    public Task<ActionResult> ChooseFileAsync(
        string path,
        string? dialog = null,
        TimeSpan? timeout = null,
        CancellationToken cancellation = default
    ) =>
        ActAsync(
            $"Choose the file {Q(path)} {Q(dialog)}",
            () => _raw.ChooseFileAsync(path, dialog, Wait(timeout), cancellation),
            cancellation
        );

    /// <summary>Closes every dialog open now; how many.</summary>
    public Task<int> DismissAsync(CancellationToken cancellation = default) =>
        ActAsync("Dismiss the dialogs", () => _raw.DismissAsync(cancellation), cancellation);

    /// <summary>
    /// For <paramref name="during"/>, sends away every dialog that opens (a warning the app may or may not show): with its
    /// Cancel, Close, No or OK button, the first it has, else by closing it. The dialogs sent away, in order.
    /// </summary>
    public Task<IReadOnlyList<DialogInfo>> DismissDialogsAsync(TimeSpan during, CancellationToken cancellation = default) =>
        ActAsync(
            FormattableString.Invariant($"Dismiss the dialogs for {during.TotalSeconds:0.#} s"),
            async () =>
            {
                List<DialogInfo> dismissed = [];
                Stopwatch clock = Stopwatch.StartNew();
                while (true)
                {
                    foreach (DialogInfo dialog in await _raw.DialogsAsync(cancellation).ConfigureAwait(false))
                    {
                        try
                        {
                            if (DismissingButton(dialog) is { } button)
                                await _raw.AnswerAsync(button, dialog.Title, 200, cancellation).ConfigureAwait(false);
                            else
                                await _raw.DismissAsync(cancellation).ConfigureAwait(false);
                            dismissed.Add(dialog);
                        }
                        catch (RemoteInvocationException gone) when (gone.ErrorCode is ErrorCodes.NotFound or ErrorCodes.Timeout)
                        {
                            // Closed by the app meanwhile.
                        }
                    }
                    if (clock.Elapsed >= during)
                        return (IReadOnlyList<DialogInfo>)dismissed;
                    await Task.Delay(100, cancellation).ConfigureAwait(false);
                }
            },
            cancellation
        );

    private static string? DismissingButton(DialogInfo dialog) =>
        new[] { "Cancel", "Close", "No", "OK" }.FirstOrDefault(role =>
            dialog
                .Buttons.Concat(dialog.Roles ?? [])
                .Any(each => string.Equals(each.Replace("&", ""), role, StringComparison.OrdinalIgnoreCase))
        );

    /// <summary>Where a control is on the screen, in pixels; null when it is hidden. Fails when there is no such control.</summary>
    public Task<System.Drawing.Rectangle?> ScreenBoundsAsync(string target, CancellationToken cancellation = default) =>
        ReadAsync(
            $"Where {target} is",
            async () => ScreenArea(await _raw.DescribeAsync(target, 1, cancellation).ConfigureAwait(false)),
            cancellation
        );

    /// <summary>A control's place on the screen, from its description; null when it is hidden.</summary>
    internal static System.Drawing.Rectangle? ScreenArea(ControlInfo control)
    {
        if (control.Screen is null || !control.Visible)
            return null;
        int[] parts = control.Screen.Split(',').Select(part => int.Parse(part.Trim(), CultureInfo.InvariantCulture)).ToArray();
        return parts.Length == 4 ? new System.Drawing.Rectangle(parts[0], parts[1], parts[2], parts[3]) : null;
    }

    /// <summary>Sets the main window's size (at 96 DPI) and state.</summary>
    public Task<WindowInfo> SetWindowAsync(
        int width,
        int height,
        WindowState state = WindowState.Normal,
        CancellationToken cancellation = default
    ) => ActAsync($"Window {width}×{height} {state}", () => _raw.SetWindowAsync(width, height, state, cancellation), cancellation);

    /// <summary>
    /// Places the main window, restored, on a share of a screen's working area: fractions from its top left (0.5, 0,
    /// 0.5, 1 is its right half); the primary screen unless <paramref name="screen"/> says.
    /// </summary>
    public Task<WindowInfo> PlaceAsync(
        double left,
        double top,
        double width,
        double height,
        int screen = -1,
        CancellationToken cancellation = default
    ) =>
        ActAsync(
            FormattableString.Invariant($"Window at {left:0.##},{top:0.##} of the screen, {width:0.##}×{height:0.##} of it"),
            () => _raw.PlaceAsync(left, top, width, height, screen, cancellation),
            cancellation
        );

    // ---- Keyboard and mouse -----------------------------------------------------------------------------------------

    /// <summary>Gives a control the keyboard's focus.</summary>
    public Task<ActionResult> FocusAsync(string target, TimeSpan? timeout = null, CancellationToken cancellation = default) =>
        ActAsync($"Focus {target}", () => _raw.FocusAsync(target, Wait(timeout), cancellation), cancellation);

    /// <summary>Types text into a control (the focused one when null), key by key; line breaks are Enter.</summary>
    public Task<ActionResult> TypeAsync(string? target, string text, TimeSpan? timeout = null, CancellationToken cancellation = default) =>
        ActAsync(
            $"Type {Q(text)} {(target is null ? "" : "into " + target)}",
            () => _raw.TypeAsync(target, text, Wait(timeout), cancellation),
            cancellation
        );

    /// <summary>Types text into the focused control.</summary>
    public Task<ActionResult> TypeAsync(string text, CancellationToken cancellation = default) => TypeAsync(null, text, null, cancellation);

    /// <summary>
    /// Presses keys on a control (the focused one when null): chords separated by spaces, <c>Ctrl+S</c>,
    /// <c>Tab Tab Enter</c>, <c>Alt+F4</c>. Shortcuts and access keys work as typed.
    /// </summary>
    public Task<ActionResult> KeysAsync(string? target, string keys, TimeSpan? timeout = null, CancellationToken cancellation = default) =>
        ActAsync(
            $"Press {keys} {(target is null ? "" : "on " + target)}",
            () => _raw.KeysAsync(target, keys, Wait(timeout), cancellation),
            cancellation
        );

    /// <summary>Presses keys on the focused control.</summary>
    public Task<ActionResult> KeysAsync(string keys, CancellationToken cancellation = default) => KeysAsync(null, keys, null, cancellation);

    /// <summary>The mouse at a point of a control, in its pixels.</summary>
    public Task<ActionResult> MouseAsync(
        string target,
        int x,
        int y,
        MouseAction action = MouseAction.Click,
        MouseButton button = MouseButton.Left,
        TimeSpan? timeout = null,
        CancellationToken cancellation = default
    ) =>
        ActAsync(
            $"Mouse {action} {button} at {target} ({x}, {y})",
            () => _raw.MouseAsync(target, x, y, action, button, Wait(timeout), cancellation),
            cancellation
        );

    /// <summary>
    /// Drags with the mouse from one point of a control to another, in its pixels, or to a point of another control
    /// (<paramref name="toTarget"/>).
    /// </summary>
    public Task<ActionResult> DragAsync(
        string target,
        int fromX,
        int fromY,
        int toX,
        int toY,
        string? toTarget = null,
        MouseButton button = MouseButton.Left,
        TimeSpan? timeout = null,
        CancellationToken cancellation = default
    ) =>
        ActAsync(
            $"Drag {target} ({fromX}, {fromY}) to {toTarget ?? target} ({toX}, {toY})",
            () => _raw.DragAsync(target, fromX, fromY, toX, toY, toTarget, button, Wait(timeout), cancellation),
            cancellation
        );

    /// <summary>
    /// Drops files, text or data of the app's own formats on a control (at a point of it, in its pixels; its middle when
    /// -1), as a drag from another program would, without the mouse. Fails when nothing there takes the drop.
    /// </summary>
    public Task<ActionResult> DropAsync(
        string target,
        DropData data,
        int x = -1,
        int y = -1,
        TimeSpan? timeout = null,
        CancellationToken cancellation = default
    ) => ActAsync($"Drop on {target}", () => _raw.DropAsync(target, data, x, y, Wait(timeout), cancellation), cancellation);

    // ---- Picking and recording --------------------------------------------------------------------------------------

    /// <summary>
    /// Lets a person choose a control with the real mouse: the control under it is outlined with its name, a click chooses
    /// it and does not reach the app. Null on Esc or when <paramref name="timeout"/> runs out (no limit when null).
    /// </summary>
    public Task<ControlInfo?> PickAsync(TimeSpan? timeout = null, CancellationToken cancellation = default) =>
        ReadAsync(
            "Pick a control",
            () => _raw.PickAsync(timeout is { } limit ? (int)limit.TotalMilliseconds : 0, cancellation),
            cancellation
        );

    /// <summary>Starts recording what a person does in the app; each action also comes as an event of kind <c>recorded</c>.</summary>
    public Task StartRecordingAsync(CancellationToken cancellation = default) =>
        ReadAsync("Start recording", () => _raw.StartRecordingAsync(cancellation), cancellation);

    /// <summary>Stops recording; the actions recorded, in order. <see cref="RecordedTest"/> makes a test of them.</summary>
    public Task<IReadOnlyList<RecordedAction>> StopRecordingAsync(CancellationToken cancellation = default) =>
        ReadAsync("Stop recording", () => _raw.StopRecordingAsync(cancellation), cancellation);

    // ---- Waiting ----------------------------------------------------------------------------------------------------

    /// <summary>What any control should come to show or be; each expectation waits for it.</summary>
    public Expectation<Control> Expect(string target) => new(this, target);

    /// <summary>
    /// What a control of a kind (<see cref="CheckBox"/>, <see cref="ListBox"/>, <see cref="DataGrid"/>…) should come to show
    /// or be: the kind's own checks besides those of any control. Each fails at once when the control is not of the kind.
    /// </summary>
    public Expectation<TKind> Expect<TKind>(string target)
        where TKind : Control, new() => new(this, target);

    /// <summary>
    /// Runs an expectation's wait, first making sure the control is of the kind it is expected as: when it exists and is
    /// not, or the wait fails and it is not, the failure says what the control is.
    /// </summary>
    internal Task ExpectAsync<TKind>(string target, string what, Func<CancellationToken, Task> wait, CancellationToken cancellation)
        where TKind : Control, new() =>
        ReadAsync(
            $"Expect {target} {what}",
            async () =>
            {
                string? capability = new TKind().Capability;
                if (
                    capability is not null
                    && await KindProblemAsync(target, typeof(TKind).Name, capability, cancellation).ConfigureAwait(false) is { } wrong
                )
                    throw new AutomationFailedException(ErrorCodes.NotSupported, wrong);
                try
                {
                    await wait(cancellation).ConfigureAwait(false);
                }
                catch (Exception failed) when (capability is not null && failed is RemoteInvocationException or AutomationFailedException)
                {
                    if (
                        await KindProblemAsync(target, typeof(TKind).Name, capability, cancellation).ConfigureAwait(false) is { } wrongAfter
                    )
                        throw new AutomationFailedException(ErrorCodes.NotSupported, wrongAfter, failed);
                    throw;
                }
            },
            cancellation
        );

    /// <summary>Why the control is not of a kind, or null when it is or does not exist now.</summary>
    private async Task<string?> KindProblemAsync(string target, string kind, string capability, CancellationToken cancellation)
    {
        ControlInfo control;
        try
        {
            control = await _raw.DescribeAsync(target, 1, cancellation).ConfigureAwait(false);
        }
        catch (RemoteInvocationException)
        {
            return null;
        }
        if (control.Capabilities.Contains(capability, StringComparer.OrdinalIgnoreCase))
            return null;
        string can = control.Capabilities.Count > 0 ? "it can: " + string.Join(", ", control.Capabilities) : "it has nothing a test drives";
        return $"{target} is not a {kind}: it is a {control.Type}, and {can}.";
    }

    /// <summary>
    /// Reads a control until what is read meets the expectation, or fails when the time runs out with what it was last.
    /// A control that does not exist yet, or is hidden, is waited for.
    /// </summary>
    internal async Task PollAsync<T>(
        string target,
        string expected,
        Func<CancellationToken, Task<T>> read,
        Func<T, bool> met,
        Func<T, string> state,
        TimeSpan? within,
        CancellationToken cancellation
    )
    {
        int limit = ExpectMs(within);
        Stopwatch clock = Stopwatch.StartNew();
        string last = "it does not exist";
        while (true)
        {
            try
            {
                T value = await read(cancellation).ConfigureAwait(false);
                if (met(value))
                    return;
                last = state(value);
            }
            catch (RemoteInvocationException missing) when (missing.ErrorCode is ErrorCodes.NotFound or ErrorCodes.NotReady)
            {
                last = missing.Message;
            }
            if (clock.ElapsedMilliseconds >= limit)
                throw new AutomationFailedException(
                    ErrorCodes.Timeout,
                    FormattableString.Invariant($"Expected {target} {expected} within {limit / 1000.0:0.#} s; {last}")
                );
            await Task.Delay(100, cancellation).ConfigureAwait(false);
        }
    }

    /// <summary>The raw calls an expectation reads with, each checked once, now.</summary>
    internal IUiAutomation Raw => _raw;

    /// <summary>
    /// Waits for a dialog to open, whose title contains <paramref name="title"/> (any case) or any dialog when null; the
    /// dialog, with its text and buttons.
    /// </summary>
    public Task<DialogInfo> ExpectDialogAsync(string? title = null, TimeSpan? within = null, CancellationToken cancellation = default) =>
        ReadAsync($"Expect a dialog {Q(title)}", () => FindDialogAsync(title, within, cancellation), cancellation);

    /// <summary>
    /// Waits for a dialog whose title contains <paramref name="title"/> (any case, any dialog when null) and clicks its
    /// button <paramref name="button"/> (by its text, any case, without '&amp;', or by its standard role in English: OK,
    /// Cancel, Yes, No…, whatever the language of its text), or its first button when null; the dialog.
    /// </summary>
    public async Task<DialogInfo> AnswerDialogAsync(
        string? title = null,
        string? button = null,
        TimeSpan? within = null,
        CancellationToken cancellation = default
    )
    {
        DialogInfo dialog = await ExpectDialogAsync(title, within, cancellation).ConfigureAwait(false);
        string? choice = button is null
            ? dialog.Buttons.FirstOrDefault()
            : dialog
                .Buttons.Concat(dialog.Roles ?? [])
                .FirstOrDefault(each => string.Equals(each.Replace("&", ""), button, StringComparison.OrdinalIgnoreCase));
        if (choice is null)
            throw new AutomationFailedException(
                ErrorCodes.NotFound,
                $"Dialog {Q(dialog.Title)} has no button {Q(button)}; its buttons are: {string.Join(", ", dialog.Buttons)}."
            );
        await AnswerAsync(choice, dialog.Title, cancellation: cancellation).ConfigureAwait(false);
        return dialog;
    }

    private async Task<DialogInfo> FindDialogAsync(string? title, TimeSpan? within, CancellationToken cancellation)
    {
        int limit = ExpectMs(within);
        Stopwatch clock = Stopwatch.StartNew();
        while (true)
        {
            IReadOnlyList<DialogInfo> dialogs = await _raw.DialogsAsync(cancellation).ConfigureAwait(false);
            DialogInfo? found = dialogs.FirstOrDefault(dialog =>
                title is null || dialog.Title.IndexOf(title, StringComparison.OrdinalIgnoreCase) >= 0
            );
            if (found is not null)
                return found;
            if (clock.ElapsedMilliseconds >= limit)
            {
                string open =
                    dialogs.Count == 0 ? "no dialog is open" : "open: " + string.Join(", ", dialogs.Select(dialog => Q(dialog.Title)));
                throw new AutomationFailedException(
                    ErrorCodes.Timeout,
                    FormattableString.Invariant($"Expected a dialog {Q(title)} within {limit / 1000.0:0.#} s; {open}")
                );
            }
            await Task.Delay(100, cancellation).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Waits until the control with the keyboard's focus is named <paramref name="name"/>, wherever it is: for a control
    /// whose full target is long or not known, such as one of several open conversations' text box.
    /// </summary>
    public Task ExpectFocusOnAsync(string name, TimeSpan? within = null, CancellationToken cancellation = default) =>
        ReadAsync(
            $"Expect the focus on {Q(name)}",
            () =>
                PollAsync(
                    "the focus",
                    $"to be on {Q(name)}",
                    async token =>
                    {
                        string? focused = await _raw.FocusedAsync(token).ConfigureAwait(false);
                        return focused is null ? null : await _raw.DescribeAsync(focused, 1, token).ConfigureAwait(false);
                    },
                    control => control is not null && string.Equals(control.Name, name, StringComparison.Ordinal),
                    control => control is null ? "no window of the app has it" : $"it is on {Q(control.Path)}",
                    within,
                    cancellation
                ),
            cancellation
        );

    /// <summary>Waits until no dialog is open.</summary>
    public Task ExpectNoDialogAsync(TimeSpan? within = null, CancellationToken cancellation = default) =>
        WaitAsync("Expect no dialog", new WaitCondition(null, WaitState.NoDialog, null, ExpectMs(within)), cancellation);

    /// <summary>
    /// Fails when the app reported errors since the test began, listing them. For the first test an app sees, and for an
    /// app started in the test, that is every error since the app started, its startup's too; outside a test, too.
    /// </summary>
    public async Task ExpectNoErrorsAsync(CancellationToken cancellation = default)
    {
        IReadOnlyList<ErrorInfo> errors = await ErrorsAsync(_errorsBefore, cancellation).ConfigureAwait(false);
        if (errors.Count > 0)
            throw new AutomationFailedException(
                ErrorCodes.AppError,
                "The app reported errors:\n"
                    + string.Join(
                        "\n",
                        errors.Select(error =>
                            $"{error.Time.ToLocalTime().ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)} [{error.Source}] {error.Message}"
                        )
                    )
            );
    }

    /// <summary>Waits until the UI thread has nothing left to do and the app says it is not busy.</summary>
    public Task WaitIdleAsync(TimeSpan? timeout = null, CancellationToken cancellation = default) =>
        ReadAsync("Wait until idle", () => _raw.WaitIdleAsync(ExpectMs(timeout), cancellation), cancellation);

    internal Task WaitAsync(string what, WaitCondition condition, CancellationToken cancellation) =>
        ReadAsync(what, () => _raw.WaitAsync(condition, cancellation), cancellation);

    internal int ExpectMs(TimeSpan? within) => Milliseconds(within, _app.Session.Options.ExpectTimeout);

    // ---- Seeing -----------------------------------------------------------------------------------------------------

    /// <summary>A PNG of the main window (or of a control) with the app's pop-ups over it.</summary>
    public Task<byte[]> ScreenshotAsync(string? target = null, CancellationToken cancellation = default) =>
        ReadAsync($"Screenshot {target}", () => _raw.ScreenshotAsync(target, 0, cancellation), cancellation);

    /// <summary>Saves a PNG of the main window (or of a control) to a file; its path.</summary>
    public async Task<string> SaveScreenshotAsync(string path, string? target = null, CancellationToken cancellation = default)
    {
        byte[] png = await ScreenshotAsync(target, cancellation).ConfigureAwait(false);
        string full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, png);
        return full;
    }
}

/// <summary>
/// What a control should come to be: each method waits until it is, and fails with what it is instead. The checks of any
/// control are here; those of a kind (<see cref="CheckBox"/>, <see cref="ListBox"/>…) are in <see cref="Expectations"/>.
/// </summary>
public sealed class Expectation<TKind>
    where TKind : Control, new()
{
    internal Expectation(AppUi ui, string target)
    {
        Ui = ui;
        Target = target;
    }

    internal AppUi Ui { get; }

    internal string Target { get; }

    /// <summary>Waits in the endpoint for a state of the control.</summary>
    internal Task Wait(
        string what,
        WaitState state,
        string? text,
        TimeSpan? within,
        CancellationToken cancellation,
        bool negated = false,
        bool orGone = false
    ) =>
        Ui.ExpectAsync<TKind>(
            Target,
            what,
            token => Ui.Raw.WaitAsync(new WaitCondition(Target, state, text, Ui.ExpectMs(within), negated, orGone), token),
            cancellation
        );

    /// <summary>Reads the control until what is read meets the expectation.</summary>
    internal Task Poll<T>(
        string what,
        Func<CancellationToken, Task<T>> read,
        Func<T, bool> met,
        Func<T, string> state,
        TimeSpan? within,
        CancellationToken cancellation
    ) => Ui.ExpectAsync<TKind>(Target, what, token => Ui.PollAsync(Target, what, read, met, state, within, token), cancellation);

    internal static string Q(string text) => "\"" + (text.Length > 80 ? text.Substring(0, 80) + "…" : text) + "\"";

    /// <summary>It exists.</summary>
    public Task ToExistAsync(TimeSpan? within = null, CancellationToken cancellation = default) =>
        Wait("to exist", WaitState.Exists, null, within, cancellation);

    /// <summary>It does not exist, or is hidden.</summary>
    public Task ToBeGoneAsync(TimeSpan? within = null, CancellationToken cancellation = default) =>
        Wait("to be gone", WaitState.Gone, null, within, cancellation);

    /// <summary>It is visible.</summary>
    public Task ToBeVisibleAsync(TimeSpan? within = null, CancellationToken cancellation = default) =>
        Wait("to be visible", WaitState.Visible, null, within, cancellation);

    /// <summary>It is visible and enabled.</summary>
    public Task ToBeEnabledAsync(TimeSpan? within = null, CancellationToken cancellation = default) =>
        Wait("to be enabled", WaitState.Enabled, null, within, cancellation);

    /// <summary>It is disabled.</summary>
    public Task ToBeDisabledAsync(TimeSpan? within = null, CancellationToken cancellation = default) =>
        Wait("to be disabled", WaitState.Disabled, null, within, cancellation);

    /// <summary>It has the focus.</summary>
    public Task ToBeFocusedAsync(TimeSpan? within = null, CancellationToken cancellation = default) =>
        Wait("to have the focus", WaitState.Focused, null, within, cancellation);

    /// <summary>It shows this text somewhere: its own text, value, items, cells or nodes.</summary>
    public Task ToShowAsync(string text, TimeSpan? within = null, CancellationToken cancellation = default) =>
        Wait($"to show {Q(text)}", WaitState.TextContains, text, within, cancellation);

    /// <summary>Its own text is exactly this.</summary>
    public Task ToSayAsync(string text, TimeSpan? within = null, CancellationToken cancellation = default) =>
        Wait($"to say {Q(text)}", WaitState.TextIs, text, within, cancellation);

    /// <summary>
    /// It shows this text nowhere: not in its own text, value, items, cells or nodes. It must exist, unless
    /// <paramref name="orGone"/>: then a control that does not exist or is hidden passes too.
    /// </summary>
    public Task ToNotShowAsync(string text, TimeSpan? within = null, bool orGone = false, CancellationToken cancellation = default) =>
        Wait($"not to show {Q(text)}", WaitState.TextContains, text, within, cancellation, negated: true, orGone: orGone);

    /// <summary>
    /// Its own text is not exactly this. It must exist, unless <paramref name="orGone"/>: then a control that does not
    /// exist or is hidden passes too.
    /// </summary>
    public Task ToNotSayAsync(string text, TimeSpan? within = null, bool orGone = false, CancellationToken cancellation = default) =>
        Wait($"not to say {Q(text)}", WaitState.TextIs, text, within, cancellation, negated: true, orGone: orGone);

    /// <summary>
    /// It stays gone (does not exist, or is hidden) for all of <paramref name="during"/>; fails as soon as it shows, such
    /// as a notification that should not appear.
    /// </summary>
    public Task ToStayGoneAsync(TimeSpan during, CancellationToken cancellation = default) =>
        Ui.ExpectAsync<TKind>(
            Target,
            $"to stay gone for {Seconds(during)}",
            async token =>
            {
                Stopwatch clock = Stopwatch.StartNew();
                while (clock.Elapsed < during)
                {
                    bool shown;
                    try
                    {
                        shown = (await Ui.Raw.DescribeAsync(Target, 1, token).ConfigureAwait(false)).Visible;
                    }
                    catch (RemoteInvocationException missing) when (missing.ErrorCode is ErrorCodes.NotFound or ErrorCodes.NotReady)
                    {
                        shown = false;
                    }
                    if (shown)
                        throw new AutomationFailedException(
                            ErrorCodes.Timeout,
                            $"Expected {Target} to stay gone for {Seconds(during)}; it showed after {Seconds(clock.Elapsed)}"
                        );
                    await Task.Delay(100, token).ConfigureAwait(false);
                }
            },
            cancellation
        );

    /// <summary>It lies wholly inside <paramref name="other"/> on the screen.</summary>
    public Task ToBeInsideAsync(string other, TimeSpan? within = null, CancellationToken cancellation = default) =>
        Layout($"to be inside {other}", other, (mine, theirs) => theirs.Contains(mine), within, cancellation);

    /// <summary>It does not overlap <paramref name="other"/> on the screen: they share no pixel.</summary>
    public Task ToNotOverlapAsync(string other, TimeSpan? within = null, CancellationToken cancellation = default) =>
        Layout($"not to overlap {other}", other, (mine, theirs) => !mine.IntersectsWith(theirs), within, cancellation);

    private Task Layout(
        string what,
        string other,
        Func<System.Drawing.Rectangle, System.Drawing.Rectangle, bool> holds,
        TimeSpan? within,
        CancellationToken cancellation
    ) =>
        Poll(
            what,
            async token =>
                (
                    Mine: AppUi.ScreenArea(await Ui.Raw.DescribeAsync(Target, 1, token).ConfigureAwait(false)),
                    Theirs: AppUi.ScreenArea(await Ui.Raw.DescribeAsync(other, 1, token).ConfigureAwait(false))
                ),
            both => both.Mine is { } mine && both.Theirs is { } theirs && holds(mine, theirs),
            both => $"it is at {Describe(both.Mine)} and {other} at {Describe(both.Theirs)}",
            within,
            cancellation
        );

    private static string Describe(System.Drawing.Rectangle? area) =>
        area is { } shown
            ? FormattableString.Invariant($"{shown.X},{shown.Y} {shown.Width}×{shown.Height}")
            : "no place on the screen (hidden)";

    private static string Seconds(TimeSpan time) => FormattableString.Invariant($"{time.TotalSeconds:0.#} s");
}
