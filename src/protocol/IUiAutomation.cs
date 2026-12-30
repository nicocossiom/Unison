using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using PolyType;
using StreamJsonRpc;

namespace Unison.Protocol;

/// <summary>
/// What an app's automation endpoint does with the app's windows and controls: any WinForms app, without knowing it.
/// Served over JSON-RPC under the <see cref="ProtocolInfo.UiService"/> prefix; an app adds interfaces of its own under
/// prefixes of their own on the same connection.
/// </summary>
/// <remarks>
/// <para>
/// <b>Targets.</b> A target names a control (or a tool strip item) by a path of segments joined by '/', each matched
/// below the one before it at any depth: a control's <c>Name</c>; <c>text=…</c> (its text); <c>type=…</c> (its type's
/// name, or a base type's); <c>@…</c> (its accessible name). A segment may end with <c>#n</c>: the n-th match, from 1.
/// Open forms are searched newest first. Example: <c>videoPlayer/qualityCombo</c>, <c>type=Form#2/text=OK</c>.
/// </para>
/// <para>
/// <b>Items.</b> An item of a list, combo box, tab control, card list… is named by its text (whole, or else part of it),
/// by <c>key:…</c>, or by <c>#n</c> (from 1).
/// </para>
/// <para>
/// <b>Waiting.</b> Every call on a target waits for it, up to <c>timeoutMs</c> (0 for the endpoint's default, 5 s), until
/// it exists, is visible and, for actions, enabled. Actions run as the user's would, so they may open a modal dialog:
/// their <see cref="ActionResult"/> says whether the action finished or left a dialog open.
/// </para>
/// </remarks>
[JsonRpcContract]
[GenerateShape(IncludeMethods = MethodShapeFlags.PublicInstance)]
public partial interface IUiAutomation
{
    // ---- The app ----------------------------------------------------------------------------------------------------

    /// <summary>The endpoint and its app: protocol version, process, framework.</summary>
    Task<EndpointInfo> HelloAsync(CancellationToken cancellation = default);

    /// <summary>The open forms, newest first.</summary>
    Task<IReadOnlyList<ControlInfo>> FormsAsync(CancellationToken cancellation = default);

    /// <summary>The controls under a target (every open form when null), down to <paramref name="depth"/> levels (0: all).</summary>
    Task<IReadOnlyList<ControlNode>> TreeAsync(string? target = null, int depth = 0, CancellationToken cancellation = default);

    /// <summary>
    /// One control: what it is, its state, what it can do, and every target that finds it (<see cref="ControlInfo.Targets"/>),
    /// its <see cref="ControlInfo.Path"/> the most stable that finds it only.
    /// </summary>
    Task<ControlInfo> DescribeAsync(string target, int timeoutMs = 0, CancellationToken cancellation = default);

    /// <summary>Whether the target exists now, without waiting.</summary>
    Task<bool> ExistsAsync(string target, CancellationToken cancellation = default);

    /// <summary>The text a control shows, as <see cref="ControlInfo.Text"/>, without describing the control.</summary>
    Task<string> TextAsync(string target, int timeoutMs = 0, CancellationToken cancellation = default);

    /// <summary>A control's value as text, as <see cref="ControlInfo.Value"/>, without describing the control.</summary>
    Task<string?> ValueAsync(string target, int timeoutMs = 0, CancellationToken cancellation = default);

    /// <summary>A property of the target by its path (<c>SelectedItem.Text</c>), as text; null when it is null.</summary>
    Task<string?> GetAsync(string target, string property, int timeoutMs = 0, CancellationToken cancellation = default);

    /// <summary>Closes the main window as its close button does, and the app with it.</summary>
    Task CloseAsync(CancellationToken cancellation = default);

    /// <summary>Changes how the endpoint acts and shows its actions (null fields stay); what they all are now.</summary>
    Task<AutomationSettings> SettingsAsync(AutomationSettings change, CancellationToken cancellation = default);

    /// <summary>
    /// A caption for what the actions from now on are doing (a test's step, in words), shown beside the endpoint's
    /// cursor when it is shown; null clears it.
    /// </summary>
    Task CaptionAsync(string? text, CancellationToken cancellation = default);

    // ---- Acting -----------------------------------------------------------------------------------------------------

    /// <summary>Clicks a button, link, menu or tool bar item.</summary>
    Task<ActionResult> InvokeAsync(string target, int timeoutMs = 0, CancellationToken cancellation = default);

    /// <summary>Checks or unchecks a check box, radio button or checkable item.</summary>
    Task<ActionResult> SetCheckedAsync(string target, bool value, int timeoutMs = 0, CancellationToken cancellation = default);

    /// <summary>Writes a value as text (numbers and dates in the invariant culture): text boxes, numbers, dates, sliders.</summary>
    Task<ActionResult> SetValueAsync(string target, string value, int timeoutMs = 0, CancellationToken cancellation = default);

    /// <summary>The items of a list, combo box, tab control and the like.</summary>
    Task<IReadOnlyList<ItemInfo>> ItemsAsync(string target, int timeoutMs = 0, CancellationToken cancellation = default);

    /// <summary>Selects an item.</summary>
    Task<ActionResult> SelectAsync(string target, string item, int timeoutMs = 0, CancellationToken cancellation = default);

    /// <summary>Opens an item, as a double click or Enter does.</summary>
    Task<ActionResult> ActivateAsync(string target, string item, int timeoutMs = 0, CancellationToken cancellation = default);

    /// <summary>Clicks one of an item's own buttons.</summary>
    Task<ActionResult> ActAsync(string target, string item, string action, int timeoutMs = 0, CancellationToken cancellation = default);

    /// <summary>Checks or unchecks an item.</summary>
    Task<ActionResult> CheckItemAsync(string target, string item, bool value, int timeoutMs = 0, CancellationToken cancellation = default);

    /// <summary>A grid's columns and the text of every cell.</summary>
    Task<GridData> GridAsync(string target, int timeoutMs = 0, CancellationToken cancellation = default);

    /// <summary>Writes a cell; the column by its header or <c>#n</c>, rows from 0.</summary>
    Task<ActionResult> SetCellAsync(
        string target,
        int row,
        string column,
        string value,
        int timeoutMs = 0,
        CancellationToken cancellation = default
    );

    /// <summary>Selects a row alone, rows from 0.</summary>
    Task<ActionResult> SelectRowAsync(string target, int row, int timeoutMs = 0, CancellationToken cancellation = default);

    /// <summary>Sorts by a column, by its header or <c>#n</c>.</summary>
    Task<ActionResult> SortAsync(
        string target,
        string column,
        bool descending,
        int timeoutMs = 0,
        CancellationToken cancellation = default
    );

    /// <summary>A tree's nodes.</summary>
    Task<IReadOnlyList<NodeInfo>> NodesAsync(string target, int timeoutMs = 0, CancellationToken cancellation = default);

    /// <summary>Selects a tree's node by its path of texts joined by '/'.</summary>
    Task<ActionResult> SelectNodeAsync(string target, string path, int timeoutMs = 0, CancellationToken cancellation = default);

    /// <summary>Expands or collapses a tree's node (<paramref name="path"/>), or the target itself when null (a drop-down).</summary>
    Task<ActionResult> ExpandAsync(string target, string? path, bool expanded, int timeoutMs = 0, CancellationToken cancellation = default);

    /// <summary>
    /// Opens the context menu of an item of the target (or of the target itself when <paramref name="item"/> is null), as
    /// a right click does; <see cref="MenuAsync"/> then clicks one of its items by its text.
    /// </summary>
    Task<ActionResult> OpenMenuAsync(string target, string? item = null, int timeoutMs = 0, CancellationToken cancellation = default);

    /// <summary>
    /// Clicks a menu item of any open window by its path of names or texts: <c>File/New plan</c>; an open context menu's
    /// items by their text alone.
    /// </summary>
    Task<ActionResult> MenuAsync(string path, int timeoutMs = 0, CancellationToken cancellation = default);

    /// <summary>Mouse messages at a point of a control, in its pixels, sent to the control under that point.</summary>
    Task<ActionResult> MouseAsync(
        string target,
        int x,
        int y,
        MouseAction action = MouseAction.Click,
        MouseButton button = MouseButton.Left,
        int timeoutMs = 0,
        CancellationToken cancellation = default
    );

    /// <summary>
    /// A drag with the mouse from one point of a control to another, in its pixels, or to a point of another control
    /// (<paramref name="toTarget"/>), in the same window or another of the app: sliders, splitters, a map's panning,
    /// reordering. A drag the control starts as a drag and drop (<c>DoDragDrop</c>) is dropped on the control at its end,
    /// as <see cref="DropAsync"/> does.
    /// </summary>
    Task<ActionResult> DragAsync(
        string target,
        int fromX,
        int fromY,
        int toX,
        int toY,
        string? toTarget = null,
        MouseButton button = MouseButton.Left,
        int timeoutMs = 0,
        CancellationToken cancellation = default
    );

    /// <summary>
    /// Drops data on a point of a control, in its pixels (its middle when -1), as a drag from another program would:
    /// the control (or the nearest around it that takes drops) sees the drag enter, move over it and drop, and chooses
    /// what it does with it. Fails when no control there takes drops or the control refuses this data.
    /// </summary>
    Task<ActionResult> DropAsync(
        string target,
        DropData data,
        int x = -1,
        int y = -1,
        int timeoutMs = 0,
        CancellationToken cancellation = default
    );

    // ---- Keyboard ---------------------------------------------------------------------------------------------------

    /// <summary>Gives the target the keyboard's focus.</summary>
    Task<ActionResult> FocusAsync(string target, int timeoutMs = 0, CancellationToken cancellation = default);

    /// <summary>The control with the keyboard's focus (a target that finds it), or null when no window of the app has it.</summary>
    Task<string?> FocusedAsync(CancellationToken cancellation = default);

    /// <summary>
    /// Types text into the target (the control with the focus when null), each character as its key on the keyboard
    /// would: key down, the character, key up. Line breaks are Enter, tabs Tab.
    /// </summary>
    Task<ActionResult> TypeAsync(string? target, string text, int timeoutMs = 0, CancellationToken cancellation = default);

    /// <summary>
    /// Presses keys on the target (the control with the focus when null): chords separated by spaces, such as
    /// <c>Ctrl+S</c>, <c>Tab Tab Enter</c>, <c>Alt+F4</c>, <c>Ctrl+Shift+Z</c>. Shortcuts and access keys work as typed.
    /// </summary>
    Task<ActionResult> KeysAsync(string? target, string keys, int timeoutMs = 0, CancellationToken cancellation = default);

    /// <summary>The clipboard's text, after writing <paramref name="text"/> to it when given.</summary>
    Task<string?> ClipboardAsync(string? text = null, CancellationToken cancellation = default);

    // ---- Docking ----------------------------------------------------------------------------------------------------

    /// <summary>
    /// The panels and documents of the app's docking layouts: those of the window a target names (and the windows it
    /// owns, where panels float), of every window when null.
    /// </summary>
    Task<IReadOnlyList<PanelInfo>> PanelsAsync(string? window = null, CancellationToken cancellation = default);

    /// <summary>
    /// Shows, closes, floats, auto-hides or docks a panel, by its title (or part of it) or key, among those of one window
    /// and the windows it owns, where panels float: the window a target names (<paramref name="window"/>), else the
    /// app's active window, the main window when the app is not active. Two windows may have panels of the same title.
    /// </summary>
    Task<ActionResult> PanelAsync(
        string panel,
        PanelAction action,
        string? area = null,
        int timeoutMs = 0,
        string? window = null,
        CancellationToken cancellation = default
    );

    // ---- Dialogs ----------------------------------------------------------------------------------------------------

    /// <summary>The message boxes and other dialogs open now.</summary>
    Task<IReadOnlyList<DialogInfo>> DialogsAsync(CancellationToken cancellation = default);

    /// <summary>
    /// Clicks the button with this text in a dialog (<paramref name="dialog"/>: its title or part of it; the newest when
    /// null), waiting for one to be open.
    /// </summary>
    Task<ActionResult> AnswerAsync(string button, string? dialog = null, int timeoutMs = 0, CancellationToken cancellation = default);

    /// <summary>
    /// Answers Windows' Open, Save or folder dialog (<paramref name="dialog"/>: its title or part of it; the newest when
    /// null) with a path, as typed into its file name box and confirmed with its Open or Save button, waiting for one to
    /// be open.
    /// </summary>
    Task<ActionResult> ChooseFileAsync(string path, string? dialog = null, int timeoutMs = 0, CancellationToken cancellation = default);

    /// <summary>Closes every dialog open now, as its close button does; how many.</summary>
    Task<int> DismissAsync(CancellationToken cancellation = default);

    // ---- Waiting ----------------------------------------------------------------------------------------------------

    /// <summary>Waits until the condition holds; fails when it does not within its time.</summary>
    Task WaitAsync(WaitCondition condition, CancellationToken cancellation = default);

    /// <summary>Waits until the UI thread has nothing left to do and the app says it is not busy.</summary>
    Task WaitIdleAsync(int timeoutMs = 0, CancellationToken cancellation = default);

    // ---- Seeing -----------------------------------------------------------------------------------------------------

    /// <summary>A PNG of a window (with the app's pop-ups over it) or of one control, drawn even when covered.</summary>
    Task<byte[]> ScreenshotAsync(string? target = null, int timeoutMs = 0, CancellationToken cancellation = default);

    /// <summary>
    /// The window or control as <see cref="ScreenshotAsync"/> draws it, from one capture: as PNG, and as a JPEG at most
    /// <paramref name="smallWidth"/> pixels wide, for a report to hold.
    /// </summary>
    Task<Picture> PictureAsync(string? target = null, int smallWidth = 480, int timeoutMs = 0, CancellationToken cancellation = default);

    /// <summary>Publish application pixels into a Host-owned local mapping, or report the required size.</summary>
    Task<VideoSurface> CaptureSurfaceAsync(System.Guid mapping, int capacity, bool external, CancellationToken cancellation = default);

    /// <summary>A video frame of this app alone, including its other windows and popups.</summary>
    Task<VideoFrame> VideoFrameAsync(int width = 1280, int quality = 80, long previous = 0, CancellationToken cancellation = default);

    /// <summary>
    /// Places the main window, restored, on a share of a screen's working area: fractions of its width and height from
    /// its top left (0.5, 0, 0.5, 1 is its right half). The primary screen, or the one of <paramref name="screen"/>, an
    /// index of the computer's screens. What the window is then.
    /// </summary>
    Task<WindowInfo> PlaceAsync(
        double left,
        double top,
        double width,
        double height,
        int screen = -1,
        CancellationToken cancellation = default
    );

    /// <summary>The main window's size at 96 DPI, scaled to its own, and its state; what it is then.</summary>
    Task<WindowInfo> SetWindowAsync(int width, int height, WindowState state, CancellationToken cancellation = default);

    /// <summary>As if the main window moved to a display at this DPI (the app must have started DPI emulation).</summary>
    Task<WindowInfo> EmulateDpiAsync(int dpi, CancellationToken cancellation = default);

    // ---- Picking and recording --------------------------------------------------------------------------------------

    /// <summary>
    /// Lets a person choose a control with the real mouse: the control under it is outlined with its name, a click chooses
    /// it and does not reach the app. Esc or the time running out (<paramref name="timeoutMs"/>; 0: no limit) gives null.
    /// One pick at a time. The control is described as <see cref="DescribeAsync"/> describes it.
    /// </summary>
    Task<ControlInfo?> PickAsync(int timeoutMs = 0, CancellationToken cancellation = default);

    /// <summary>
    /// Starts recording what a person does in the app, at the level of intent. Each action is also published as an
    /// <see cref="AppEvent"/> of kind <c>recorded</c>, its text the line of code. One recording at a time.
    /// </summary>
    Task StartRecordingAsync(CancellationToken cancellation = default);

    /// <summary>Stops recording; the actions recorded, in order.</summary>
    Task<IReadOnlyList<RecordedAction>> StopRecordingAsync(CancellationToken cancellation = default);

    // ---- Diagnostics -----------------------------------------------------------------------------------------------

    /// <summary>
    /// What the app reported as errors, and the exceptions nothing caught, since the endpoint started; only those
    /// numbered after <paramref name="after"/> (<see cref="ErrorInfo.Number"/>) when it is not 0.
    /// </summary>
    Task<IReadOnlyList<ErrorInfo>> ErrorsAsync(long after = 0, CancellationToken cancellation = default);

    /// <summary>How busy the UI thread is over a while: how long a call posted to it waits, and its messages a second.</summary>
    Task<UiLoad> UiLoadAsync(int milliseconds = 5000, CancellationToken cancellation = default);

    /// <summary>
    /// The app's process and those it started (theirs too), measured: memory, threads, handles, processor time, and
    /// for its own the managed heap, after a full garbage collection when <paramref name="collect"/>. With
    /// <paramref name="largeFrom"/> above 0, each one's committed private allocations of at least that many bytes.
    /// </summary>
    Task<IReadOnlyList<ProcessInfo>> ProcessesAsync(bool collect = false, long largeFrom = 0, CancellationToken cancellation = default);

    /// <summary>What happened in the app so far (the newest <paramref name="last"/>, all when 0): the events it sends as they happen.</summary>
    Task<IReadOnlyList<AppEvent>> EventsAsync(int last = 0, CancellationToken cancellation = default);
}
