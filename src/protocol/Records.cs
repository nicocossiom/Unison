using System;
using System.Collections.Generic;

namespace Unison.Protocol;

/// <summary>Names and numbers both ends agree on.</summary>
public static class ProtocolInfo
{
    /// <summary>
    /// What an app's endpoint and its driver say: the endpoint gives its numbers in <see cref="EndpointInfo"/> and the
    /// driver checks them against its own.
    /// </summary>
    public static readonly ProtocolRange Range = new(2, 1);

    /// <summary>Endpoint revisions supporting shared application video surfaces.</summary>
    public static readonly ProtocolRange CaptureSurfaceRange = new(Range.Current, 2);

    /// <summary>The prefix of <see cref="IUiAutomation"/>'s methods on the connection.</summary>
    public const string UiService = "ui";

    /// <summary>The command-line option that switches the endpoint on, with its port (0: any free one).</summary>
    public const string PortOption = "--automation-port";

    /// <summary>
    /// The environment variable that switches the endpoint on, on any free port, when set to anything but empty, 0 or
    /// false. Processes the app starts inherit it, so they have an endpoint too.
    /// </summary>
    public const string EnabledVariable = "UNISON";

    /// <summary>The environment variable with what <see cref="WindowsOption"/> says, for apps started without it.</summary>
    public const string WindowsVariable = "UNISON_WINDOWS";

    /// <summary>Whether a value of <see cref="EnabledVariable"/> switches the endpoint on.</summary>
    public static bool Enables(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && value!.Trim() != "0"
        && !string.Equals(value.Trim(), "false", StringComparison.OrdinalIgnoreCase);

    /// <summary>The command-line option naming a file the endpoint writes its port to once it listens.</summary>
    public const string PortFileOption = "--automation-port-file";

    /// <summary>The command-line option with the speed to start at (<see cref="RunSpeed"/>): full, watchable or slow.</summary>
    public const string SpeedOption = "--automation-speed";

    /// <summary>
    /// The command-line option saying how the app was launched (<see cref="AppWindows"/>): in the background, its endpoint
    /// puts the main window behind the window in front before it first shows.
    /// </summary>
    public const string WindowsOption = "--automation-windows";

    /// <summary>The command-line option with the input mode to start in: direct, messages or real.</summary>
    public const string InputOption = "--automation-input";

    /// <summary>The command-line option that makes the app wait, before its first window, until a debugger attaches.</summary>
    public const string WaitForDebuggerOption = "--wait-for-debugger";

    /// <summary>
    /// A call a connection makes to say it only looks at the app (a live picture, an inspector): the app shows no frame
    /// for it, as it is not being driven.
    /// </summary>
    public const string ObserveMethod = "ui.observe";

    /// <summary>The notification an endpoint sends its drivers for each <see cref="AppEvent"/>.</summary>
    public const string EventMethod = "ui.event";

    /// <summary>The method-name prefix for a service: its prefix and a dot.</summary>
    public static string Prefix(string service) => service + ".";
}

/// <summary>An endpoint and its app.</summary>
public sealed record EndpointInfo(
    ProtocolRange Protocol,
    string App,
    string Version,
    int ProcessId,
    string ProcessPath,
    string Framework,
    bool Is64Bit,
    IReadOnlyList<string> Services
);

/// <summary>A control (or tool strip item) and its state.</summary>
/// <param name="Path">
/// A target that finds it. Described or picked, the most stable target that finds it and only it; in a tree, its names
/// from its form down.
/// </param>
/// <param name="Name">Its name; empty when it has none.</param>
/// <param name="Type">Its type's name.</param>
/// <param name="Text">The text it shows, without access keys' '&amp;'.</param>
/// <param name="Enabled">Whether it is enabled.</param>
/// <param name="Visible">Whether it is shown: it and its parents visible.</param>
/// <param name="Focused">Whether it (or a control in it) has the focus.</param>
/// <param name="Value">Its value as text, for controls with one (numbers and dates in the invariant culture).</param>
/// <param name="Checked">Whether it is checked, for controls that can be; null when neither or not checkable.</param>
/// <param name="Bounds">Within its parent, in pixels: x,y,width,height.</param>
/// <param name="Screen">On the screen, in physical pixels: x,y,width,height; null before it has a window.</param>
/// <param name="Capabilities">What it can do: invoke, toggle, value, range, items, activate, actions, check, grid, tree, expand, dock, dialog.</param>
/// <param name="Properties">Anything else it says about itself, by name.</param>
/// <param name="Targets">
/// Described or picked: every target that finds it, the most stable first, those that find only it before those that
/// find others too. Null in a tree.
/// </param>
public sealed record ControlInfo(
    string Path,
    string Name,
    string Type,
    string Text,
    bool Enabled,
    bool Visible,
    bool Focused,
    string Bounds,
    string? Screen,
    IReadOnlyList<string> Capabilities,
    string? Value,
    bool? Checked,
    IReadOnlyDictionary<string, string> Properties,
    IReadOnlyList<TargetChoice>? Targets = null
);

/// <summary>A target that finds a control, and how long it keeps finding it.</summary>
/// <param name="Target">The target.</param>
/// <param name="Stability">What change makes it stop finding the control.</param>
/// <param name="Unique">Whether it finds that control only; else it finds it first, before others.</param>
public sealed record TargetChoice(string Target, TargetStability Stability, bool Unique);

/// <summary>What change makes a target stop finding its control.</summary>
public enum TargetStability
{
    /// <summary>None of the screen's: it uses names given in the code (a name, an automation name).</summary>
    Stable,

    /// <summary>A change of the control's text, or a translation.</summary>
    Text,

    /// <summary>A change of the layout or of the order of the controls.</summary>
    Layout,
}

/// <summary>A control with the controls under it.</summary>
public sealed record ControlNode(ControlInfo Control, IReadOnlyList<ControlNode> Children);

/// <summary>What an action did.</summary>
/// <param name="Completed">Whether the action returned; false when it opened a modal dialog that is still open.</param>
/// <param name="Dialog">The title of the modal dialog it left open, if any.</param>
public sealed record ActionResult(bool Completed, string? Dialog);

/// <summary>An item of a list, combo box, tab control, card list…</summary>
public sealed record ItemInfo(int Index, string Key, string Text, bool Selected, bool? Checked, IReadOnlyList<string> Actions);

/// <summary>A grid's columns and the text of its cells, row by row (null for an empty cell).</summary>
public sealed record GridData(IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyList<string?>> Rows, IReadOnlyList<int> SelectedRows);

/// <summary>A node of a tree, with its path and children.</summary>
public sealed record NodeInfo(string Text, string Path, bool Expanded, bool Selected, IReadOnlyList<NodeInfo> Children);

/// <summary>A panel or document of a docking layout.</summary>
/// <param name="Title">The title on its tab.</param>
/// <param name="Key">A stable key for it, when it has one besides its title.</param>
/// <param name="State">Where it is: Docked, Document, Floating, AutoHidden or Hidden.</param>
/// <param name="Path">Its path in the app's tree.</param>
/// <param name="Shown">
/// Whether it is on the screen now: false behind another tab, folded at its window's edge or hidden.
/// </param>
public sealed record PanelInfo(string Title, string? Key, string State, string Path, bool Shown = true);

/// <summary>A dialog open now.</summary>
/// <param name="Title">Its title.</param>
/// <param name="Text">What it says.</param>
/// <param name="Buttons">Its buttons' texts.</param>
/// <param name="Kind">dialog (it says it is one), form (a modal form) or native (one of Windows').</param>
/// <param name="Roles">
/// The standard roles of its buttons (OK, Cancel, Yes, No…) in English whatever their language, which answer it as their
/// texts do.
/// </param>
public sealed record DialogInfo(string Title, string Text, IReadOnlyList<string> Buttons, string Kind, IReadOnlyList<string>? Roles = null);

/// <summary>What to wait for.</summary>
/// <param name="Target">The control it is about; not needed for <see cref="WaitState.Dialog"/>.</param>
/// <param name="State">What it should come to be.</param>
/// <param name="Text">The text for the states about text and values.</param>
/// <param name="TimeoutMs">How long to wait; 0 for the endpoint's default.</param>
/// <param name="Negated">
/// Wait until the state does not hold instead. The control must exist, but for <see cref="WaitState.Exists"/> and
/// <see cref="WaitState.Gone"/> and the states about dialogs.
/// </param>
/// <param name="OrGone">With <paramref name="Negated"/>: a control that does not exist or is hidden meets it too.</param>
public sealed record WaitCondition(
    string? Target,
    WaitState State,
    string? Text = null,
    int TimeoutMs = 0,
    bool Negated = false,
    bool OrGone = false
);

/// <summary>A state to wait for.</summary>
public enum WaitState
{
    /// <summary>The target exists.</summary>
    Exists,

    /// <summary>The target does not exist (or is not visible).</summary>
    Gone,

    /// <summary>The target is visible.</summary>
    Visible,

    /// <summary>The target is visible and enabled.</summary>
    Enabled,

    /// <summary>The target exists and is disabled.</summary>
    Disabled,

    /// <summary>The target has the focus.</summary>
    Focused,

    /// <summary>The target's text (for lists and grids: any item's or cell's) contains <see cref="WaitCondition.Text"/>.</summary>
    TextContains,

    /// <summary>The target's text is <see cref="WaitCondition.Text"/>.</summary>
    TextIs,

    /// <summary>The target's value is <see cref="WaitCondition.Text"/>.</summary>
    ValueIs,

    /// <summary>The target is a check box, toggle or the like, and it is checked.</summary>
    Checked,

    /// <summary>The target is a check box, toggle or the like, and it is not checked (not in between either).</summary>
    Unchecked,

    /// <summary>A dialog is open (with a title containing <see cref="WaitCondition.Text"/>, when given).</summary>
    Dialog,

    /// <summary>No dialog is open.</summary>
    NoDialog,
}

/// <summary>
/// What a drop onto a control carries, as a drag from another program (Explorer's files, an editor's text) brings it.
/// </summary>
/// <param name="Files">Paths of files and folders on the app's computer.</param>
/// <param name="Text">Text.</param>
/// <param name="Formats">Data of formats named by the app itself, each as text.</param>
public sealed record DropData(
    IReadOnlyList<string>? Files = null,
    string? Text = null,
    IReadOnlyDictionary<string, string>? Formats = null
);

/// <summary>A mouse button.</summary>
public enum MouseButton
{
    /// <summary>The left button.</summary>
    Left,

    /// <summary>The right button.</summary>
    Right,

    /// <summary>The middle button.</summary>
    Middle,
}

/// <summary>What the mouse does.</summary>
public enum MouseAction
{
    /// <summary>Moves there.</summary>
    Move,

    /// <summary>Clicks there.</summary>
    Click,

    /// <summary>Double-clicks there.</summary>
    DoubleClick,

    /// <summary>One wheel notch away from the user (zooms in, scrolls up).</summary>
    WheelUp,

    /// <summary>One wheel notch towards the user.</summary>
    WheelDown,
}

/// <summary>How actions reach the app.</summary>
public enum InputMode
{
    /// <summary>
    /// Through the controls themselves, raising the events the user's input raises: works with the window covered or
    /// in the background, and on controls of any size. The keyboard and the mouse, when asked for, are posted messages.
    /// </summary>
    Direct,

    /// <summary>
    /// As posted mouse and key messages: clicks at the middle of their target, values typed. The controls' own
    /// hit-testing and key handling run, with the window covered or in the background; the person's own cursor and
    /// keyboard are never used.
    /// </summary>
    Messages,
}

/// <summary>How the endpoint acts and shows its actions; a null field leaves that setting as it is.</summary>
/// <param name="Input">How actions reach the app.</param>
/// <param name="Pace">
/// How slowly it acts, for people watching (<see cref="Protocol.Pace"/>): 0 at full speed, as without anyone watching;
/// above 0 its own cursor (not the real one) glides to each target, outlines it and shows the press, the step's caption
/// beside it and the keys pressed below, and typing, choosing and dragging go at a pace a person follows.
/// </param>
/// <param name="ShowFrame">
/// Whether a red frame with a tag (the step, when the driver says it) shows around the app's main window while a driver
/// is connected, so that a person at the computer sees the app is being driven; on unless turned off.
/// </param>
public sealed record AutomationSettings(InputMode? Input = null, double? Pace = null, bool? ShowFrame = null);

/// <summary>How fast a run goes: at full speed, or slowed so that people can follow it.</summary>
public enum RunSpeed
{
    /// <summary>As fast as the apps go: no cursor of the endpoint's, nothing added.</summary>
    Full,

    /// <summary>The endpoint's cursor shown, every action at a pace a person watching follows.</summary>
    Watchable,

    /// <summary>Slower still, for explaining a test to people.</summary>
    Slow,
}

/// <summary>How the apps a test launches are shown on their computer's desktop.</summary>
public enum AppWindows
{
    /// <summary>
    /// Behind the window in front, without the keyboard focus, so a person can go on using the computer: started without
    /// activation and never raised; every input mode acts on it there.
    /// </summary>
    Background,

    /// <summary>Started as Windows starts any app, which usually brings it to the front: for computers left to the tests.</summary>
    Front,

    /// <summary>On a private Windows desktop shared by this run's apps on the computer.</summary>
    Headless,
}

/// <summary>
/// How slowly a run acts, as one factor of the times a person needs to follow it: 0 at full speed (nothing added, no
/// cursor), 1 watchable, 2.5 slow. Every pause the endpoint and the driver add is its base time times the factor.
/// </summary>
/// <param name="Factor">The factor; 0 or less is full speed.</param>
public readonly record struct Pace(double Factor)
{
    /// <summary>Full speed.</summary>
    public static readonly Pace Full = new(0);

    /// <summary>The pace of a speed.</summary>
    public static Pace Of(RunSpeed speed) =>
        new(
            speed switch
            {
                RunSpeed.Watchable => 1,
                RunSpeed.Slow => 2.5,
                _ => 0,
            }
        );

    /// <summary>A speed by its name, in any case (<c>full</c>, <c>watchable</c>, <c>slow</c>); null when it names none.</summary>
    public static RunSpeed? Parse(string? name) =>
        Enum.TryParse(name?.Trim(), true, out RunSpeed speed) && Enum.IsDefined(typeof(RunSpeed), speed) ? speed : null;

    /// <summary>Whether it is slower than full speed: the endpoint's cursor and keys show.</summary>
    public bool Shown => Factor > 0;

    /// <summary>How long the cursor glides to a target (the longest, across a screen).</summary>
    public int GlideMs => Ms(450);

    /// <summary>How long the cursor holds on its target, outlined, before it presses.</summary>
    public int HoldMs => Ms(250);

    /// <summary>How long each of the press's six frames shows.</summary>
    public int PressFrameMs => Ms(25);

    /// <summary>The time between two characters typed.</summary>
    public int KeyMs => Ms(80);

    /// <summary>How long a shortcut's keys show before they are pressed, and after.</summary>
    public int ChordMs => Ms(220);

    /// <summary>How long an opened list or menu, or an item about to be chosen, shows before the next part of the action.</summary>
    public int ItemMs => Ms(400);

    /// <summary>How long a drag takes from where it starts to where it ends.</summary>
    public int DragMs => Ms(700);

    /// <summary>The driver's pause after each action.</summary>
    public int AfterActionMs => Ms(300);

    /// <summary>The driver's pause on each step's caption, before the step's first action.</summary>
    public int StepMs => Ms(1200);

    private int Ms(double baseMs) => Factor > 0 ? (int)Math.Round(baseMs * Factor) : 0;
}

/// <summary>What to do with a panel.</summary>
public enum PanelAction
{
    /// <summary>Bring it to the front.</summary>
    Show,

    /// <summary>Close it.</summary>
    Close,

    /// <summary>Float it in a window of its own.</summary>
    Float,

    /// <summary>Collapse it to its window edge.</summary>
    AutoHide,

    /// <summary>Dock it at an area: Left, Right, Top, Bottom or Document.</summary>
    Dock,
}

/// <summary>A window's state.</summary>
public enum WindowState
{
    /// <summary>Restored, at the size given.</summary>
    Normal,

    /// <summary>Maximized.</summary>
    Maximized,

    /// <summary>Minimized.</summary>
    Minimized,
}

/// <summary>The main window's size, in physical pixels, and its DPI.</summary>
public sealed record WindowInfo(int Width, int Height, int Dpi, WindowState State);

/// <summary>A picture of a window or control: the PNG as taken, and a small JPEG of it.</summary>
public sealed record Picture(byte[] Png, byte[] Small);

/// <summary>Dimensions of a local BGRA surface. A nonzero handle requests external window capture.</summary>
public sealed record VideoSurface(int Width, int Height, long Window = 0);

/// <summary>One JPEG of the app's visible windows, with its encoded pixel dimensions.</summary>
public sealed record VideoFrame(int Width, int Height, byte[] Jpeg, long Id = 0);

/// <summary>
/// Something that happened in the app, sent to every connected driver as it happens (a JSON-RPC notification named
/// <see cref="ProtocolInfo.EventMethod"/>).
/// </summary>
/// <param name="Time">When, by the app's clock, in UTC.</param>
/// <param name="Kind">
/// <c>opened</c> and <c>closed</c> (a window: <paramref name="Text"/> is its title), <c>dialog</c> (one opened), <c>error</c>
/// (the app reported one, or an exception nothing caught), <c>picking</c> (a pick started, or the control now under the
/// mouse), <c>recorded</c> (an action recorded: <paramref name="Text"/> is its line of code), or a kind of the app's own.
/// </param>
/// <param name="Text">What, in words.</param>
public sealed record AppEvent(DateTimeOffset Time, string Kind, string Text);

/// <summary>Something a person did in the app, as recorded.</summary>
/// <param name="Time">When, by the app's clock, in UTC.</param>
/// <param name="Kind">
/// <c>click</c>, <c>check</c>, <c>uncheck</c>, <c>set</c>, <c>select</c>, <c>node</c>, <c>cell</c>, <c>row</c>,
/// <c>checkitem</c>, <c>open</c>, <c>menu</c>, <c>contextmenu</c>, <c>keys</c>, <c>answer</c> or <c>file</c>.
/// </param>
/// <param name="Target">The target it acted on; for a menu its path, for a dialog's answer the dialog's title.</param>
/// <param name="Value">What it wrote or chose, if anything; a placeholder for a password.</param>
/// <param name="Code">One line of driver C# that repeats it, on an <c>app</c> variable.</param>
public sealed record RecordedAction(DateTimeOffset Time, string Kind, string Target, string? Value, string Code);

/// <summary>An error the app reported, or an exception nothing caught.</summary>
/// <param name="Number">
/// Its place among the app's errors since its endpoint started: 1 for the first, each next one higher. What the app's
/// error log gained between two calls is one error.
/// </param>
/// <param name="Time">When, by the app's clock, in UTC.</param>
/// <param name="Source">Where it came from: what the app named, <c>unhandled</c>, or the error log's file name.</param>
/// <param name="Message">What it said.</param>
public sealed record ErrorInfo(long Number, DateTimeOffset Time, string Source, string Message);

/// <summary>How busy the UI thread was.</summary>
public sealed record UiLoad(
    int Samples,
    double WaitP50Ms,
    double WaitP95Ms,
    double WaitP99Ms,
    double WaitMaxMs,
    double PaintsPerSecond,
    double TimersPerSecond,
    double OthersPerSecond
);

/// <summary>A process of the app (its own, or one it started), measured; sizes in bytes.</summary>
/// <param name="Id">Its id.</param>
/// <param name="ParentId">The process that started it.</param>
/// <param name="Name">Its executable's name, without the extension.</param>
/// <param name="WorkingSet">Its memory in RAM, shared pages included.</param>
/// <param name="PrivateWorkingSet">Its own memory in RAM (what Task Manager shows as memory); null when Windows does not say.</param>
/// <param name="Private">Its committed memory of its own (private bytes).</param>
/// <param name="Threads">Its threads.</param>
/// <param name="Handles">Its kernel handles.</param>
/// <param name="GdiObjects">Its GDI objects.</param>
/// <param name="UserObjects">Its USER objects (windows, menus).</param>
/// <param name="CpuSeconds">The processor time it used so far.</param>
/// <param name="Managed">The managed heap in use, for the app's own process.</param>
/// <param name="ManagedCommitted">What the garbage collector committed, for the app's own process on .NET.</param>
/// <param name="Large">
/// Its committed private allocations of at least the size asked for, each with how much of it is in RAM; empty when
/// none was asked for.
/// </param>
public sealed record ProcessInfo(
    int Id,
    int ParentId,
    string Name,
    long WorkingSet,
    long? PrivateWorkingSet,
    long Private,
    int Threads,
    int Handles,
    int GdiObjects,
    int UserObjects,
    double CpuSeconds,
    long? Managed,
    long? ManagedCommitted,
    IReadOnlyList<Allocation> Large
);

/// <summary>A private allocation of a process: what is committed, and how much of that is in RAM; in bytes.</summary>
public sealed record Allocation(long Committed, long Resident);

/// <summary>Error codes of failed calls, in JSON-RPC's range for servers.</summary>
public static class ErrorCodes
{
    /// <summary>No control matches the target.</summary>
    public const int NotFound = -32051;

    /// <summary>The target exists but is hidden or disabled.</summary>
    public const int NotReady = -32052;

    /// <summary>The target cannot do that.</summary>
    public const int NotSupported = -32053;

    /// <summary>A wait ran out of time.</summary>
    public const int Timeout = -32054;

    /// <summary>The arguments were wrong (no such item, a value that does not parse).</summary>
    public const int BadArgument = -32055;

    /// <summary>The app threw while doing it.</summary>
    public const int AppError = -32056;
}
