# Writing and running tests

## In a test

```csharp
await using var session = new AutomationSession();
var app = await session.ThisComputer.LaunchAsync(@"..\MyApp\bin\Debug\net48\MyApp.exe");

await session.TestAsync("Saves a new plan", async () =>
{
    await session.StepAsync("Write the plan");
    await app.Ui.MenuAsync("File/New plan");
    await app.Ui.SetAsync("planName", "Exercise 1");
    await app.Ui.KeysAsync("planName", "Ctrl+S");

    await session.StepAsync("See it in the list");
    await app.Ui.Expect("plansGrid").ToShowAsync("Exercise 1");
    await app.Ui.ExpectNoErrorsAsync();
});
```

**Targets** are names joined by `/`, each found below the one before at any depth: `videoPlayer/qualityCombo`. A part
can also be `text=OK`, `text*=part of it`, `type=Button` (a type or base type) or `@accessible name`, and end with `#n`
(the n-th match): `detailsForm/type=Button#2`. Without `#n` a target finds the first match that is shown (a name
repeated in every item of a list finds the shown one). In Avalonia apps `item=…` is an item of a list whose shown texts
contain it, to reach a control inside it: `contacts/item=Ana/deleteButton`. Open forms are searched newest first. An
action on a control in a docking panel that is behind another tab or folded at a window's edge shows the panel first.
**Items** (of lists, combo boxes, tabs, grids' rows, cards) are named by their text (whole, or else part of it; in
Avalonia, all the texts an item shows), `key:…` or `#n`.

**Waiting is built in.** Every call waits for its target to exist and, for actions, to be visible and enabled (5 s by
default; a `timeout` of `TimeSpan.Zero` is not the default but a check made once, now: `ExistsAsync` says as much
without failing). Expectations wait until they hold (10 s by default) and fail with what is there instead.
`Expect(target)` has the checks of any control: `ToShowAsync / ToSayAsync / ToExistAsync / ToBeVisibleAsync /
ToBeEnabledAsync / ToBeDisabledAsync / ToBeFocusedAsync / ToBeGoneAsync`, and `ToNotShowAsync / ToNotSayAsync`, which wait
until a control that exists no longer does (a missing control fails them, unless `orGone: true`). `ToStayGoneAsync(during)`
fails as soon as the control shows (a notification that should not appear); `ToBeInsideAsync(other)` and
`ToNotOverlapAsync(other)` check where it is on the screen; `app.Ui.ExpectFocusOnAsync(name)` waits until the control
with the focus has that name, wherever it is. `Expect<Kind>(target)` adds the checks of a
kind of control (`using Unison.Driver.Controls;`), and the editor offers only those:

| Kind | Is any control that | Its checks |
|---|---|---|
| `CheckBox` | is on or off: check box, radio button, toggle | `ToBeCheckedAsync`, `ToBeUncheckedAsync` |
| `TextBox`, `NumberBox`, `DatePicker` | holds a value: text, number, date or time | `ToHaveValueAsync(text)`, `ToNotHaveValueAsync(text)` |
| `ComboBox` | is a drop-down list | the value's and the items' |
| `ListBox` | shows items: list, list view, tabs, cards | `ToHaveItemAsync(text)`, `ToNotHaveItemAsync(text)`, `ToHaveItemCountAsync(n)`, `ToHaveSelectedItemAsync(text)` |
| `DataGrid` | shows rows and columns | `ToHaveRowCountAsync(n)`, `ToHaveCellAsync(row, column, text)`, `ToHaveRowAsync(text)` |
| `TreeView` | shows a tree | `ToHaveNodeAsync(path)`, `ToHaveSelectedNodeAsync(path)` |
| `Slider` | holds a number in a range: slider, progress bar | `ToHaveValueAsync(number)` |
| `Button` | is clicked to do something | those of any control |

A kind is what a control can do, as its adapter says (its `Capabilities`), not its class: a custom switch whose adapter
toggles is a `CheckBox`. A control that is not of the kind fails the check at once: "planGrid is not a CheckBox: it is a
DataGridView, and it can: grid, items…". Items and rows show a text when all they show, or part of it, is that text.

```csharp
await app.Ui.Expect<CheckBox>("agreeBox").ToBeCheckedAsync();
await app.Ui.Expect<ListBox>("messages").ToHaveItemAsync("Hello");
await app.Ui.Expect<DataGrid>("plansGrid").ToHaveCellAsync(0, "Name", "Exercise 1");
```

`Check` checks values a test read, and the test fails with what was expected and what there was: `Check.Equal(42,
answer)` fails with "Expected answer to be 42; it is 41.". It has `True`, `False`, `Equal` (collections item by item),
`NotEqual`, `Null`, `NotNull`, `InRange`, `Contains`, `DoesNotContain`, `StartsWith`, `EndsWith`, `Matches`, `Empty`,
`NotEmpty`, `Single` and `All`. For a value that changes, `test.WaitUntilAsync(condition, "what")` asks a condition
again every 100 ms, `test.WaitUntilAsync(async () => { /* checks */ }, "what")` runs checks until they all hold, and
`test.WaitForAsync(read, value => ..., "what")` reads until the value is as wanted and returns it; each waits as long as
expectations do and fails saying what it waited for and what there was last. A check that fails or an error while
reading (the app's service not there yet) counts as "not yet"; `Check.FailNow(message)` ends the wait at once instead
(an error dialog that will not go away). `test.StaysTrueAsync(condition, "what", during)` is the opposite: it fails as
soon as the condition stops holding within `during`.
`ExpectNoErrorsAsync` looks at the errors the app reported since the test began: for the first test an app sees (and for
an app started inside a test) since the app started, so the errors of its startup count; for a later test since it
began, so the earlier tests' errors do not; outside a test, everything since the app started. `WaitIdleAsync` waits until the UI thread has nothing
left to do. Tests never sleep.

**Actions run as the user's would**, raising the events the user's input raises (a combo box's
SelectionChangeCommitted, a slider's Scroll, a list view's ItemActivate, a grid's cell edited through its editor and
validated…). An action that opens a modal dialog answers at once with `Completed: false` and the dialog's title; the
test then answers it (`AnswerAsync("Yes")`, `ChooseFileAsync(path)`), fills it in (it is a form like any other) or
closes it. `ExpectDialogAsync(title)` waits for a dialog whose title contains that text (any case) and returns it, with
its `Text` and `Buttons`; `AnswerDialogAsync(title, button)` waits for one and clicks a button, by its caption in any case
or by its standard role in English (`OK`, `Cancel`, `Yes`, `No`, `Retry`…), whatever the language of Windows or the app.
`DismissDialogsAsync(during)` sends away every dialog that opens for a while (with Cancel, Close, No or OK) and returns
them, for warnings that may or may not show.

| Area | Driver calls |
|---|---|
| Reading | `FormsAsync`, `TreeAsync`, `DescribeAsync` (state, capabilities, tool tip, error text), `TextAsync`, `ValueAsync`, `GetAsync` (any property path), `ItemsAsync`, `GridAsync`, `NodesAsync`, `PanelsAsync`, `DialogsAsync`, `ErrorsAsync`, `FocusedAsync`, `ClipboardAsync` |
| Acting | `ClickAsync`, `CheckAsync`, `UncheckAsync`, `SetAsync` (text, number, date), `SelectAsync`, `OpenAsync`, `ActAsync`, `CheckItemAsync`, `SetCellAsync`, `SelectRowAsync`, `SortAsync`, `SelectNodeAsync`, `ExpandAsync`, `CollapseAsync`, `OpenMenuAsync` (an item's context menu), `MenuAsync` (menus filled on opening, context menus too), `PanelAsync`, `SetWindowAsync` |

`PanelAsync` and `PanelsAsync` take `window:`, a target naming a window (`window: "secondWindow"`): panels are looked for in
that window and the windows it owns. Without it, `PanelAsync` looks in the app's active window, the main window while
the app is not active; `PanelsAsync` lists every window's, each with `Shown` (false behind another tab, folded at an
edge or hidden). A call on an app that exits meanwhile fails saying so ("Sample exited with code 1."), with the code
`AppError`. An action that ends the app (the last window's button, the answer that closes it) succeeds when the app
then exits with code 0 and reports no unhandled exception: the timeline says "→ Sample exited with code 0" and the
test goes on with `app.ExpectExitAsync()`. `SetAsync` on a read-only control fails ("\"pathBox\" is read-only.").
| Keyboard | `FocusAsync`, `TypeAsync` (key by key, any character), `KeysAsync` (`Ctrl+S`, `Tab Tab Enter`, `Alt+F4`: shortcuts and access keys work as typed) |
| Mouse | `MouseAsync` (move, click, double click, wheel at a point of a control), `DragAsync` (within a control or onto another, in another window of the app too), `DropAsync` (files, text or the app's own data dropped from outside the app) |
| Dialogs | `AnswerAsync`, `AnswerDialogAsync`, `ChooseFileAsync` (Windows' Open, Save and folder dialogs), `DismissAsync`, `DismissDialogsAsync`, `ExpectDialogAsync`, `ExpectNoDialogAsync` |
| Waiting | `Expect(…)…`, `ExpectFocusOnAsync`, `ExpectNoErrorsAsync`, `WaitIdleAsync` |
| Seeing | `ScreenBoundsAsync` (where a control is on the screen), `ScreenshotAsync`, `SaveScreenshotAsync` (the window with its pop-ups, or one control, drawn even when covered), `PictureAsync` (PNG and a small JPEG), `PlaceAsync` (the window on a share of a screen); `session.TileAsync()` puts every app side by side |
| The app | `app.Happened` (its events as they happen), `app.ConfigureAsync` (input mode, cursor), `app.StacksAsync`, `app.DumpAsync`, `app.Service<T>(prefix)` (its calls in the timeline), `app.WaitForStartedAppAsync` (an app it starts), `app.ExpectExitAsync` / `app.HasExitedAsync` (an app that should close itself), `app.IsOpen`, `app.KillAsync` (as a crash, with the processes it started), `app.DetachAsync` (left running); `Computer.AppExecutable(name)` gives a `UnisonApp`'s executable |
| Diagnostics (`Raw`) | `UiLoadAsync` (how long calls wait for the UI thread), `ProcessesAsync` (its process and those it started: memory, threads, handles, GDI and USER objects, processor time, the managed heap, large allocations), `EmulateDpiAsync`, `EventsAsync` |

Property grids are grids of their properties (`Property`, `Value`, `Category`): `SetCellAsync("settings", row, "Value", "7")`.

### Apps an app starts

A launched app gets the environment variable `UNISON=1` (and `UNISON_WINDOWS` with how it is shown)
besides `--automation-port 0` and `--automation-port-file`, through which the driver learns its port. The programs it
starts inherit the variables, so one that calls `AutomationEndpoint.Start` has an endpoint too, on a free port, with no
arguments. Each endpoint writes down the process that started it, and
`app.WaitForStartedAppAsync(name?, timeout?)` waits until an endpoint started by the app's process runs, on this
computer or another, and attaches to it:

```csharp
await app.Ui.MenuAsync("Tools/Database");
AutomatedApp database = await app.WaitForStartedAppAsync("DatabaseTool");
await database.Ui.ClickAsync("okButton");
```

The name is the endpoint's app name or the executable's without `.exe`; without it any app the process starts will do.
Apps the session already drives are not waited for again. On timeout (the session's launch timeout unless given) it
fails listing the apps running with an endpoint and their parent processes. Only apps started by the app's own process
count, not those its children start. The app found is attached: disposing it disconnects and leaves it running. A
program whose endpoint is not listening yet is tried again until the timeout. It needs Windows, Linux or macOS (the
endpoint finds its parent process there). An app Windows elevates (`Elevated = true` without an elevated host) gets no
environment, so its endpoint switches on from `--automation-port` and sets the variables in its own process for the
programs it starts; but it writes its entry in the registry of the account it runs as, so when that is another
administrator account the driver does not find the programs it starts.

### How actions reach the app

| Input mode | What happens | Needs |
|---|---|---|
| `Direct` (default) | Through the controls themselves, with the events the user's input raises | Nothing: the window may be covered or in the background |
| `Messages` | Clicks as posted mouse messages at the middle of their target, values typed key by key | Nothing: the window may be covered or in the background |

Neither mode uses the person's cursor or keyboard, and both work with the app behind the window a person is using.
Keys and typing are posted messages in `Direct` and `Messages`, with the keyboard state each key is read with (Shift,
Ctrl, Alt) set as a keyboard would have it, so `Control.ModifierKeys`, shortcuts and access keys behave as typed. Mouse
messages (`Messages` clicks, `MouseAsync`, `DragAsync`) carry their buttons, held in the keyboard state too
(`Control.MouseButtons`), and while one is handled the app's questions about the cursor are answered from it: where it
is (`GetCursorPos`) and which window is under it (`WindowFromPoint`, which Windows Forms asks before it takes a release
of the button for a click) are the posted point and the app's own window there, whatever covers the app on the screen.

**Drag and drop** needs no mouse either. `DropAsync(target, new DropData(Files: [...], Text: ..., Formats: ...))` drops
on a control as Explorer or another program would: the control sees the drag enter, move over it and drop, and fails
the call when nothing there takes drops or it refuses the data. A drag and drop the app starts itself (`DoDragDrop`
in Windows Forms, `DragDrop.DoDragDropAsync` in Avalonia) during `DragAsync` or a posted click is dropped where that
input ends, onto another control or another window of the app (`DragAsync(source, x, y, x2, y2, toTarget:
"otherWindowsList")`), rather than following the person's cursor. Not covered: Windows' own shell windows (Explorer, the
desktop) as sources or targets, which are reached through UI Automation as the file dialogs are, and a control that
reads the hardware's input itself (raw input, DirectInput), which needs an adapter of the app's.

### Apps in the background

Apps are launched in the background by default (`AppWindows.Background`), so that the computer can be used while tests
run: Windows starts them without activation (the show-window choice `SW_SHOWNOACTIVATE` it hands a program at its
start, with no console window), and their endpoint keeps their windows, startup dialogs and the main window it finds
included, behind the window in front as they first show. Nothing raises them or makes them topmost afterwards: the main window keeps its place while another app is in
front (Windows would otherwise bring it up with a tool tip or an error icon it owns), placing (`PlaceAsync`, `TileAsync`)
and restoring do not activate, the cursor, keys, captions and frame of a slowed run are drawn in windows that never
activate, kept just above the app's own window, and screenshots draw covered windows. In `Direct` mode, giving a control
the focus (`FocusAsync`, keys and typing to a target) makes it the active control of its window and sends the keys to
it, without activating the window, and in `Messages` mode too. Posted clicks and drags (`Messages` clicks, `MouseAsync`,
`DragAsync`, the clicks of recording tests) go to the window where it is; the recorder reads posted input in the
background as it reads a person's.

`AppWindows.Front` launches apps as Windows starts any program, which usually brings them to the front: for computers
left to the tests. `SessionOptions.AppWindows` (or `UNISON_APPS=front`) sets it for the session, `Computer.AppWindows`
for one computer, and `UNISON_APPS=front,pc-lab-2=background` per computer by the address the session connects
to. A server's run shows apps in front on its virtual machines and in the background on its own desktop and its lab
computers, unless the run says otherwise: `RunRequest.AppWindows`, `--apps background|front|headless` on `run`, `test` and
`submit`, or the Workbench's choice beside the speed.

### Headless apps on Windows

Use `--apps headless`, `UNISON_APPS=headless` or `SessionOptions.AppWindows = AppWindows.Headless`.
In Studio select **Headless** beside the speed. Set the mode before connecting to the Host.
Apps launched together on a computer share a private Windows desktop for the session or Host run.
They can activate their windows there while the user's desktop stays visible. Attaching to an existing app leaves it where it is.
Use background mode to see the windows on your own desktop.

Step and failure screenshots and optional video come from the app. Studio's remote desktop still shows the user's desktop.
Desktops share the Windows session and clipboard.
Use a signed-in Windows account and an updated Host. Launching with an elevation prompt is unsupported.
If elevation is necessary, start the Host or local driver elevated before running the test.

### Foreground protection in background mode

Windows lets a program started by the one in front (a test run from a terminal) or any program after a while without
input (`ForegroundLockTimeout`, 200 s) bring its own window to the front, which a control taking the focus itself (a
grid's editor), a dialog opening or a window maximized then does. While an action runs, and for a moment as the app
starts, its endpoint holds Windows' lock on the foreground (`LockSetForegroundWindow`, taken only when the app could
have taken the foreground): its windows are then activated for the app only and the window in front stays. The person's
own clicks and Alt still change the foreground meanwhile. The lock does not hold after a while without input, nor
between actions (an owner activated as its dialog closes): an app in the background that takes the foreground by itself,
rather than by a person's click on it, Alt or the taskbar, hands it straight back to the window that had it. The app's other windows (menus, drop-downs, tool tips, dialogs, windows it opens), which Windows would put on top or
topmost, are put just under the window in front as they open, above the app's own windows. Tests can record those windows even when another program covers them.

### Application video

Use `--recordings Always` to save a separate video for each connected app, or `OnFailure` to keep the videos
only if a test in the session fails. The default is `Never`. Video requires a video-enabled Host, including for local and headless runs.
Each updated endpoint supplies only its own windows and popups. Apps without an endpoint have no video.
If capture fails, the driver reports it in the timeline and never falls back to the desktop.

Managed recordings are stored with the run results. Change the original profile during a run with `unison video-quality RUN_ID compact`. This applies to every app, including later launches. A recording starts a new MP4 part at each change. Retention applies to every part.

List recording entries with `unison recording RUN_ID`. Pass one of those paths as the next argument to retrieve a finalized track. Without `--out`, an existing local recording returns its path. Remote tracks download to the current directory. Use `--out copy.mp4` for an explicit new MP4 file. Omit the option to preserve the original extension. The command refuses to overwrite an existing file.

Choose a profile with Studio's video quality picker, `--video`, `UNISON_VIDEO` or the `video` setting.

| Profile | Maximum fps | Maximum width | H.264 bitrate quality setting |
|---|---:|---:|---:|
| Compact | 8 | 854 | 65 |
| Balanced (default) | 12 | 1280 | 80 |
| Smooth | 20 | 1280 | 85 |
| Detailed | 15 | 1920 | 90 |

For custom limits use `--video 15,1440,75` or `new SessionOptions { Video = new VideoSettings(15, 1440, 75) }`.
The three numbers are frames per second (1–30), maximum width in pixels (160–3840, capped at 1920 for application video) and H.264 bitrate quality setting (1–100).
Set retention separately to enable recording. The recorder waits for each capture before asking for another.
Rendering and transport time can reduce the actual rate.

For two simultaneous streams, run
`unison video-estimate --video 15,1440,75 --source-width 1600 --source-height 900 --streams 2`.
The local shared-memory estimate counts full-size BGRA pixels at the sampling limit. It is independent of network bandwidth.
The H.264 storage estimate assumes continuous changes. Static applications may need significantly less storage.
The Host checks for changes locally and records each application separately. Video requires a video-enabled Windows x64 Host with a compatible Media Foundation H.264 encoder. Runs without one continue without recording. See [Host video](host-video.md) for codec and viewer settings.

By default, the runner writes the recording directly into the results while the session runs. Passing
`OnFailure` runs delete the temporary video at session end. For a persistent Host, set
`SessionOptions.KeepRecordingsOnHost = true` to leave retained videos there for on-demand playback. Keep that Host
available and manage disk space there. Temporary machines and run-specific folders may be removed after the run.

Final entries report duration, changed pixel bytes, file MB/min and uncompressed pixel Mbps. Each video has a 5 GiB limit.
Recording adds work on the app's UI thread. Use `Never` for timing measurements. A brief popup between samples
may be missed. Timeline recordings support playback during a run, including failure-only recordings. MP4 downloads require finalization.
The video can contain sensitive data displayed by the app.

### Watching a run

A run's speed paces everything it does so that a person can follow it: `Full` (the default: nothing added, as fast as
the apps go), `Watchable`, or `Slow` for explaining a test to people. Slower than full speed, each app's endpoint shows a
cursor of its own: it glides to each target, outlines it, holds, shows the press, with the step's caption beside it. A
pill at the bottom of the app's window shows the keys pressed (`Ctrl` `S`, `Tab`, `Esc`) and the text as it is typed (a
dot for each character of a password), fading a second after the last key. Text is typed key by key, values that
`Direct` sets at once are typed too, a list that opens (a combo box) opens before its item is chosen, menus open item by
item, a tree's nodes open on the way to the one chosen, drags move at a visible speed. The session pauses after each
action and on each step's caption. The cursor and the keys are drawn in windows of their own: screenshots leave them
out. Application video includes the indicators.

| | Glide | Hold | Key | Shortcut | Item | Drag | After an action | Step |
|---|---|---|---|---|---|---|---|---|
| `Watchable` | 450 ms | 250 ms | 80 ms | 220 ms + 220 ms | 400 ms | 700 ms | 300 ms | 1.2 s |
| `Slow` | 1.1 s | 625 ms | 200 ms | 550 ms + 550 ms | 1 s | 1.75 s | 750 ms | 3 s |

These are one factor (`Pace`: 0, 1, 2.5) times the same base times. The endpoint's part (glide, keys, choosing, drags)
is its `AutomationSettings.Pace`, set by the driver, so every app on every computer follows; the pauses are the
driver's. `SessionOptions.Speed` (or `UNISON_SPEED=watchable`, or the app's own `--automation-speed watchable`)
chooses it; `session.SetSpeedAsync` changes it from the next action, and so does writing a speed's name into
`SessionOptions.SpeedFile` (`UNISON_SPEED_FILE`), which the session reads before each action. A run on a server
takes `RunRequest.Speed` (`--speed watchable` on `run`, `test` and `submit`, or the Workbench's speed); while it runs, the
speed beside it on the Workbench, `unison speed run slow` or `SetSpeedAsync` change it: the server writes the
run's `speed.txt`, and the run's apps go at the new speed from its next action.

### Results

Every call and every event of the session's apps goes into one timeline (`session.Timeline`). The events the app sent
before the driver connected (its startup's: windows opened, dialogs, errors) are in it too, with the time they happened,
once. Each test run through
`TestAsync` gets a folder in the session's results folder (`SessionOptions.ResultsFolder`, `UNISON_RESULTS`,
else `automation-results` in the current folder; one folder for each session, named by its start time, and numbered
when another session started in the same second), with:

- a screenshot of every app at the end of each step (`ScreenshotSteps`, on by default), and its controls as they were
  then (`TreeSteps`, `UNISON_TREES=0` turns it off): `step-NN-app.tree.json.gz`, every window's tree as
  compact JSON in gzip (`StepTrees` reads it);
- when it fails: why (`failure.txt`), a screenshot of every app, the errors they reported, the dialogs open, the stacks
  of their threads (`StacksOnFailure`), a full dump when asked (`DumpOnFailure`); `KeepOnFailure` leaves the apps
  running for a person or a debugger.

A test keeps its own evidence there too: `session.Attach(name, content, text)` writes a file into its folder and links it
from its timeline, `session.PathFor(name)` and `AttachFile` for files written otherwise, and `session.Chart(name, title,
columns, rows)` figures it measured, drawn as lines in the report beside their CSV. `session.Skip(reason)` ends a test
that does not apply where it runs (no administrator, no tool it needs): it counts as neither passed nor failed. Steps'
captions and screenshots wait `StepCallTimeout` (5 s) for each app, so one that cannot be reached does not hold a test up.
At the end of a session, closing the apps, the stacks of a failed test, bringing the logs and ending recordings wait
`TeardownTimeout` (30 s), dumps `TransferTimeout` (5 min), for a computer that does not answer; what
fails there is in the timeline and the report, which is always written.

What apps launched on this computer write to their console goes to `apps/<app>-<process>.log` there too (`KeepAppOutput`).

`report.html` (titled `SessionOptions.Title`) holds its pictures itself (small JPEGs, each linked to its PNG) and shows every test, its steps, what each did and how long it took, the apps'
events, the screenshots, the charts and the files kept; `results.json` has the same for tools.

**Where the time went.** Each step lasts from its start to the next step, or to the end of its test (when it fails,
to the failure): its Step entry in the timeline has that as `durationMs`, the report shows it beside the step, and the
test's output in a Test Explorer has it after the step's line. Each test's report opens with its steps from the longest,
with their share of the test, and its reads and waits of 2 s or more: an `Expect…` or `WaitUntilAsync` that long is the
app's own time (making a database, signing in, opening a window), and shows among the step's calls even with reads
hidden. Calls carry their own `durationMs`. Tests do not time their steps themselves.

## Picking and recording

```csharp
ControlInfo? chosen = await app.Ui.PickAsync(TimeSpan.FromSeconds(30));   // null on Esc or when the time runs out

await app.Ui.StartRecordingAsync();
// ... a person uses the app; each action also comes as an event of kind "recorded" ...
IReadOnlyList<RecordedAction> actions = await app.Ui.StopRecordingAsync();
string test = RecordedTest.ToCode("Saves_a_plan", actions);               // a [UnisonTest] method, for a class with an `app`
await RecordedTest.RunAsync(app.Ui, actions);                             // or run them again
```

- **Pick**: the control under the real mouse is outlined with its name; the click that chooses it does not reach the app.
  Parts of a custom-drawn control give the control. One pick at a time.
- **Record** reads the control a person's input went to before and after it, so nothing in the app is subscribed to or
  changed, and what the app does by itself is left out. Recorded: clicks, menus and context menus, checks, typing as one
  `SetAsync` (written when the focus leaves), numbers and sliders, selection in lists, combo boxes, tabs and trees by item
  text, grid cell edits, shortcuts, and dialog answers. Targets are the shortest name path that finds the same control,
  then `text=`, `type=…#n`. Passwords are recorded as `<password>`.
- **Not recorded**: drags, scrolling, wheel, hovering, expanding a tree's node without selecting it, keyboard navigation
  inside a menu (its keys are), Esc in a native dialog, and the system's file dialogs in Avalonia apps.

## Test suites

A suite is a built test project the server keeps, with the apps it tests: each app is in the bundle's `apps/<name>/`, so
every computer of a run (this computer, a virtual machine, a connected computer) gets it and the tests launch it by
name. The test program prepares the apps before a local run or when asked to prepare a bundle.
For simple apps, declare the logical name and the source in the test project.

```xml
<UnisonApp Include="myapp" Project="../MyApp/MyApp.csproj" />
<UnisonApp Include="viewer" SourceDirectory="../tools" Executable="Viewer/Viewer.exe" WorkingDirectory="." />
```

MSBuild reserves `Directory`, so the folder metadata is `SourceDirectory`. The executable and working
directory are relative to the app root. The default working directory is the executable's folder.
See [Preparing applications and computers](preparation.md) for composition, Loader and setup hooks.

An app built for several frameworks is launched in its newest: .NET before .NET Framework, then the highest version.
`Framework="net48"` on its item chooses another.

```
unison test MyApp.UiTests.csproj --list
unison test MyApp.UiTests.csproj --this
```

The second builds the tests and their apps, sends the suite to this computer's own server (started if it is not
running) and runs it on this computer's desktop. `samples/SampleUiTests` does that for the Avalonia sample. `tests/Unison.Studio.UiTests` is a larger example: it tests the Studio itself, each Studio in its own `UNISON_HOME`. `unison bundle` takes the apps of an
already built suite as `--app name=folder\program.exe`. On the desktop, the Studio's Add test project also takes the test
project (.csproj): it checks the .NET SDK, the project and its apps, builds them the same way and sends the suite to the
server it is connected to.

The test project is also a program: `dotnet run --project MyApp.UiTests`, its exe or F5 in an IDE runs the tests on the
computer it runs on, with no server or host. Given no computers (no `--computer`, `--actor`, `UNISON_COMPUTERS`
or `UNISON_ACTORS`), it puts every actor, all instances, on this computer; the apps start in the background,
reached through their automation endpoint, and the real mouse, keyboard and screen are not used. Local runs support app screenshots. Video requires a video-enabled Host. Use `await (await test.ActorAsync("user")).LaunchAsync("myapp")` for a writable copy.
A project that references Testing by project
instead of the package imports its `build/Unison.Testing.targets` for this. The program prints `PASSED`,
`FAILED`, `SKIPPED` or `NOT RUN` for each test, and exits 0 when none failed or was not run, 1 when some did, 2 for bad
arguments or parameters or when no test matched. `--test` (an id, a name or a pattern), `--tag`, `--exclude-tag` and `--scenario` choose tests, and `--retries`, `--test-timeout` and `--fail-fast` set how they run (see Test features).

### Organizing a generated project

`dotnet new unison-uitest -n MyApp.UiTests` keeps the top-level entry point in `Program.cs` and puts the declared
tests in `AppTests.cs` under `namespace MyApp.UiTests;`. The template keeps dots and makes each segment a valid
C# identifier. For example, `9-demo.class` becomes `_9_demo._class`. Use the generated project's `RootNamespace`
for new classes and append folder names, as in `namespace MyApp.UiTests.Dialogs;` for `Dialogs/LoginTests.cs`.

### Running from an IDE

A test project references `Unison.Testing`, which has the Driver inside, and its `Main` is `return await UnisonTestApp.RunAsync(args);` (namespace `Unison.Testing`).
`dotnet new unison-uitest` makes it so. The package targets net10.0 and depends on Microsoft.Testing.Platform 2.5.3, with
its MSBuild package and the TRX extension. A `Main` that calls `UnisonTests.RunAsync(args)` instead
runs the tests with no test explorer.

The program is then a Microsoft.Testing.Platform test application. Visual Studio's Test Explorer (2026 checked) and VS
Code's C# Dev Kit Test Explorer list the `[UnisonTest]` tests, run one, run all and debug one. Each test shows its steps and
notes as output, its skip reason, and its result files (screenshots, trees, `failure.txt`) as attachments; the run's
`report.html` is attached to the run. Rider is not checked.

A run from the IDE is a local run, like `dotnet run`: every actor on the computer the program runs on, apps in the
background, no host or server. A test that needs more computers than a local run has is Skipped with the reason.

### Settings: unisontest.json

How a project's tests run is set in `unisontest.json` beside the project, which the build copies beside the program and
publishing carries to a server. `dotnet new unison-uitest` writes it with every option commented out at its default:

| Option | Values | Stands for |
|---|---|---|
| `speed` | `full`, `watchable`, `slow` | `UNISON_SPEED` |
| `apps` | `background`, `front`, `headless` | where the apps' windows open |
| `input` | `Direct`, `Messages` | `UNISON_INPUT` |
| `recordings` | `Never`, `OnFailure`, `Always` | video of each connected app |
| `video` | `compact`, `balanced`, `smooth`, `detailed` or `fps,width,quality` | sampling and compression |
| `screenshots`, `trees` | `true`, `false` | a screenshot and the controls of every app after each step |
| `results` | a folder | where results go |
| `retries`, `testTimeout`, `failFast` | a number, seconds, `true` | as `--retries`, `--test-timeout`, `--fail-fast` |
| `parameters` | `{ "name": "value" }` | as `--param name=value` |

`profiles` holds named sets of these options, over the others when chosen: `--profile Watchable`, the variable
`UNISON_PROFILE`, or the file's own `profile`, in that order. A person's own settings go in
`unisontest.user.json`, with the same options, over `unisontest.json`; the build copies it beside the program, publishing
leaves it out, and the template's `.gitignore` keeps it out of the repository.

```json
{
  "retries": 1,
  "profiles": {
    "Watchable": { "speed": "watchable", "apps": "front" },
    "Demo": { "speed": "slow", "apps": "front", "recordings": "Always" }
  }
}
```

What a run is given wins over both files: the program's options and environment variables, so a server's run settings
and the Studio's choices stay as they are. The files are read on every start (F5, Test Explorer, `dotnet run`,
`dotnet test`, a server), with comments and trailing commas allowed; an option that is not one, or a value it does not
take, stops the program with the file and option named (exit code 2). Visual Studio has no page for these settings: a
profile is chosen in `unisontest.user.json` (`"profile": "Watchable"`), or with a `.runsettings` file chosen in Test
Explorer that sets `UNISON_PROFILE` among its `EnvironmentVariables`.

Started with no options, or only the program's own (`--list`, `--test`, `--tag`, `--exclude-tag`, `--scenario`, `--computer`, `--actor`, `--param`, `--retries`, `--test-timeout`, `--fail-fast`, `--profile`), the
program runs as before: that is how `dotnet run`, F5, servers and `unison` start it. Any other option
(`--list-tests`, `--filter-uid`, `--report-trx`, `--results-directory`, `--server`...) goes to the platform. On the
platform `--computer`, `--actor name=address` and `--param name=value` are also accepted. A test's uid is its id,
`Namespace.Type.Method`.

```powershell
dotnet run --project samples/SampleUiTests -- --filter-uid SampleTests.StartsUngreetedAsync --report-trx
```

The platform's exit codes apply there: 0 all passed, 2 a test failed, 8 no test ran, 5 bad options.

`dotnet test` runs the project through the platform. On the .NET 10 SDK the repository's `global.json` must say:

```json
{
  "test": { "runner": "Microsoft.Testing.Platform" }
}
```

The template ships no `global.json` on purpose: one in the project's folder would hide the repository's SDK pin. Put the
line in the repository's own. A solution that also has xUnit, NUnit or MSTest projects on VSTest cannot run `dotnet test`
over the whole solution ("All projects must use that test runner"); run `dotnet test --project <the UI test project>`.
`--report-trx` writes a TRX file.

A test names the roles it needs computers for with `[Actor]`, on the test or its class, and finds them with
`test.ComputerAsync("operator", instance)`. `Count` says how many instances of a role it uses, and `Placement` how they
are put on computers:

| Placement | Computers |
|---|---|
| `Apart` (the default) | one per instance when the run has several computers; a run with one computer puts all on it |
| `Together` | all instances on one, as when they talk over loopback |
| `Spread` | one per instance when the run has enough; otherwise the instances take turns on those there are, down to one |

```csharp
[UnisonTest("Nodes agree")]
[Actor("node", Count = 3, Placement = ActorPlacement.Spread)]
public static async Task NodesAgreeAsync(UnisonTestContext test) { /* test.ComputersAsync("node") */ }
```

The range shown by discovery and Studio gives the minimum and maximum. Two named roles that can
share a desktop show `1 to 2 computers`. Pinning both to `this` uses that computer even if a spare
VM is available. The range gives bounds only. For example, three separate roles can share one PC
or run on three PCs. A distributed setup with just two PCs cannot give each role a separate slot.
An exclusive role prevents sharing when there are other instances. OS requirements must all match
the shared computer.

A run given one computer (a server's `--this`, one lab computer, `--computer x`) puts every actor on it, and so does a
local run. With two or more computers each actor gets its own as above. An actor with `OwnComputer = true` needs each
instance on a computer to itself (its app runs once per computer: single instance, fixed port, shared settings):

```csharp
[Actor("operator", Apps = ["myapp"], OwnComputer = true)]
```

A test that cannot run on the computers it has (an `OwnComputer` actor that would share, an `Os` the computer lacks,
`Elevated` when the program is not run as administrator) is Skipped with the reason in a local run. With computers given
it is not run, and that fails the run.

The server plans a run on the fewest computers its tests need and uses more of the setup, up to one per instance, for
actors that spread; the Studio shows such a test as "1 to 3 computers".

A test takes values from its run with `[UnisonParameter(name, default)]`, on the test or its class, with `Choices` when
only some values make sense and a `Description`. The manifest lists them; a run gives values on the Studio's Workbench,
with `unison test|run ... --param name=value` (repeatable), or as `RunRequest.Parameters`; a test reads
`test.Parameter("name")` (or `test.NumberParameter`), its default when the run gave none. Servers and clients pass the
values through without knowing what they mean: they only refuse a value outside a parameter's choices, or a parameter
no test chosen declares.

```csharp
[UnisonTest("Greets by name")]
[UnisonParameter("name", "Ada", Description = "Who is greeted.")]
[UnisonParameter("theme", "light", Choices = ["light", "dark"])]
public static async Task GreetsAsync(UnisonTestContext test) { string name = test.Parameter("name"); /* ... */ }
```
### Test features

`[UnisonTest]` has more properties:

- `Skip = "reason"`: the test never runs and is recorded Skipped with the reason. `test.Session.Skip(reason)` is for a
  test that finds out while it runs that it does not apply.
- `Explicit = true`: it runs only when a run names it by id or name, never with all tests, a tag, a scenario or a
  pattern. In Visual Studio and VS Code, Run All names every test, so an explicit test runs there only when every test
  asked for is explicit.
- `Retries = n`: after failing it runs again, up to n more times. The apps the failed attempt started are closed first,
  so `KeepOnFailure` leaves nothing from an attempt that is followed by another. The results show the attempt.
- `TimeoutSeconds = n`: it fails after that long ("The test took longer than n s."). While a debugger is attached there
  is no timeout.

`[UnisonCase(args...)]` (repeatable, on a `[UnisonTest]` method) makes one test for each case. The method takes the context,
then the case's arguments, which are constants: text, numbers, `bool`, `char` and enum values. A case's id is
`Type.Method(args)` and its name `Name (args)`, or the case's `Name`. Parameters stay run-level values (`[UnisonParameter]`);
cases are the test's own data.

```csharp
[UnisonTest("Greets", Retries = 1)]
[UnisonCase("Ada")]
[UnisonCase("", Name = "Greets nobody")]
[Actor("operator", Apps = ["myapp"])]
public static async Task GreetsAsync(UnisonTestContext test, string name) { /* ... */ }
```

`[UnisonBeforeAll]` and `[UnisonAfterAll]` mark a static method of a test class (taking a `UnisonTestContext`, an
`AutomationSession` or nothing). The first runs once before the class's first test in a run, the second once after its
last, even when they failed. A failed set-up fails the class's tests with its error and runs none of them; a failed
tear-down goes into the session's timeline.

The apps a test starts close when it ends, so the next test starts from a clean computer (an app that runs once per
computer can start again). `KeepOnFailure` leaves a failed test's apps running instead, and `test.KeepForClass(app)`
keeps an app the test started for the class's later tests (a user signed in when first needed): it closes after the
class's tear-down.

Taking a `UnisonTestContext`, the set-up gets the actors declared on the class, placed once: the apps it starts, kept in
static fields, are shared by the class's tests, which have the same computers, and close after the tear-down. Expensive
work (starting apps, signing in) is then done once, and a long flow becomes a test for each part of it, each going on
from where the one before left the apps:

```csharp
[Actor("user", Apps = ["chat"])]
public static class MessagingTests
{
    private static AutomatedApp _chat = null!;

    [UnisonBeforeAll]
    public static async Task SignInAsync(UnisonTestContext test)
    {
        _chat = await (await test.ComputerAsync("user")).LaunchAsync("chat");
        await _chat.Ui.SetAsync("userBox", "ada");
        await _chat.Ui.ClickAsync("signInButton");
    }

    [UnisonTest("Sends a message")]
    public static async Task SendsAsync(UnisonTestContext test) { /* uses _chat */ }

    [UnisonTest("Edits the message")]
    public static async Task EditsAsync(UnisonTestContext test) { /* goes on from the message sent */ }
}
```

Choosing and running. `--test` takes ids, names or patterns with `*` (any text) and `?` (one character); `--tag`,
`--exclude-tag` and `--scenario` are repeatable. A test that is `Explicit` is chosen only by id or name. `--retries n`,
`--test-timeout seconds` and `--fail-fast` (stop at the first failed or not run test) apply to the program, to
`unison test|run` and, with `dotnet run -- ...`, to the test platform; a run's retries and timeout replace the
tests' own. A server gives them to the program as `UNISON_RETRIES`, `UNISON_TEST_TIMEOUT` and
`UNISON_FAIL_FAST`. `unison test ... --rerun-failed <run>` runs the Failed and NotRun tests of an
earlier run again.

Outcomes: Skipped is a test marked `Skip` or one that does not apply where it ran; it counts as neither passed nor
failed. NotRun is a test that could not run where it was to run on a server run; it fails the run. A retried test's
result is its last attempt (`attempt` in `results.json`; the program prints `(attempt n)`). The JUnit report counts it
once, with "Passed on attempt N." or "Failed after N attempts.".

## By hand

```
unison app list
unison app --port 47801 describe target=saveButton + invoke target=saveButton + dialogs
unison app --port 47801 keys target=nameBox keys=Ctrl+S
unison app --port 47801 waitAsync condition={"target":"resultLabel","state":"TextIs","text":"Done"}
unison app --port 47801 settings change={"pace":1}
unison app --port 47801 sample.Video
```

A call is an `IUiAutomation` method without its "Async", or `prefix.Method` for a service the app added; parameters
are `name=value` (JSON when it parses as JSON, text otherwise; a text parameter takes text, so `value=9002` is "9002"); calls are separated by `+`. `unison app --port N --stdin`
takes one call per line as JSON (`{"call":"invoke","params":{"target":"saveButton"}}`), for scripts. When the app closes
the connection during a call it prints `The app closed the connection.` (with `--stdin`, as that call's answer
`{"ok":false,…}` too) and exits with 1.
