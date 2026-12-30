# Driver calls

On `app.Ui` (an `AppUi`) unless noted. Every call takes a target first (see `targets.md`), and optional `timeout` and
`cancellation` last. Actions return an `ActionResult`; one that opened a modal dialog has `Completed: false` and the
dialog's title.

| Area | Calls |
|---|---|
| Reading | `FormsAsync`, `TreeAsync`, `DescribeAsync` (state, capabilities, tool tip, error text), `TextAsync`, `ValueAsync`, `GetAsync` (any property path), `ItemsAsync`, `GridAsync`, `NodesAsync`, `PanelsAsync`, `DialogsAsync`, `ErrorsAsync`, `FocusedAsync`, `ClipboardAsync` |
| Acting | `ClickAsync`, `CheckAsync`, `UncheckAsync`, `SetAsync` (text, number, date), `SelectAsync`, `OpenAsync`, `ActAsync`, `CheckItemAsync`, `SetCellAsync`, `SelectRowAsync`, `SortAsync`, `SelectNodeAsync`, `ExpandAsync`, `CollapseAsync`, `OpenMenuAsync` (an item's context menu), `MenuAsync` (menu path, context menus too), `PanelAsync`, `SetWindowAsync` |

`PanelAsync` and `PanelsAsync` take `window:`, a target naming a window: panels are looked for in that window and the
windows it owns. Without it, `PanelAsync` looks in the active window, the main window while the app is not active;
`PanelsAsync` lists every window's, each with `Shown` (false behind another tab, folded or hidden). A call on an app
that exits meanwhile fails with "<app> exited with code n." (`ErrorCodes.AppError`). An action whose effect is to end the app
succeeds when it exits with code 0 and no unhandled exception (timeline: "→ <app> exited with code 0"); follow it
with `ExpectExitAsync()`. `SetAsync` on a read-only control fails (`NotSupported`, "\"x\" is read-only.").
| Keyboard | `FocusAsync`, `TypeAsync` (key by key, any character), `KeysAsync` (`Ctrl+S`, `Tab Tab Enter`, `Alt+F4`; shortcuts and access keys work as typed) |
| Mouse | `MouseAsync` (move, click, double click, wheel at a point of a control), `DragAsync` (within a control or onto another, in another window of the app too), `DropAsync` (files, text or data dropped from outside the app) |
| Dialogs | `AnswerAsync(button, dialog?)`, `AnswerDialogAsync(title?, button?)` (waits; caption in any case or role in English: OK, Cancel, Yes, No…; returns the dialog), `ChooseFileAsync(path, dialog?)`, `DismissAsync` (closes all), `DismissDialogsAsync(during)` (sends away those that open for a while; returns them), `ExpectDialogAsync(title?)` (title contains, any case; returns the dialog), `ExpectNoDialogAsync` |
| Waiting | `Expect(target)...`, `Expect<Kind>(target)...` (kinds in `Unison.Driver.Controls`), `ExpectFocusOnAsync(name)`, `ExpectNoErrorsAsync`, `WaitIdleAsync`; on the context `WaitUntilAsync`, `WaitForAsync`, `StaysTrueAsync` (`Check.FailNow` ends a wait at once) |
| Checking values | `Check.Equal`, `True`, `False`, `NotEqual`, `Null`, `NotNull`, `InRange`, `Contains`, `DoesNotContain`, `StartsWith`, `EndsWith`, `Matches`, `Empty`, `NotEmpty`, `Single`, `All` |
| Seeing | `ScreenBoundsAsync(target)` (where it is on the screen; null when hidden), `ScreenshotAsync`, `SaveScreenshotAsync` (window with its pop-ups, or one control, even when covered), `PictureAsync`, `PlaceAsync`; `session.TileAsync()` puts every app side by side |

On `AutomatedApp`: `Happened` (its events as they come), `ConfigureAsync` (input mode, cursor), `Service<T>(prefix)`,
`StacksAsync`, `DumpAsync`, `KillAsync` (as a crash), `DetachAsync` (left running), `Port`, `IsOpen`,
`ExpectExitAsync(within?)` / `HasExitedAsync()` (an app that should close itself),
`WaitForStartedAppAsync(name?, timeout?)` (an app this one starts, once its endpoint runs; attached, so disposing it
only disconnects).

On the context: `KeepForClass(app)` (an app the test started stays for the class's later tests).

Prefer `await (await test.ActorAsync(name)).LaunchAsync(app)` for a private writable instance. Available on `Computer` are `AppExecutable(name)` (static: a `UnisonApp`'s executable), `LaunchAsync(nameOrPath, LaunchOptions?)` (`Arguments`, `WorkingDirectory`, `Environment`, `Name`, `Elevated`),
`AttachAsync(port)`, `AppsAsync`, `WriteFileAsync(path, stream)`, `ReadFileAsync(path, stream)`, `FilesAsync`,
`ScreenshotAsync` (the desktop, other computers), `StartProgramAsync` (a program without an endpoint, stopped when
disposed), `ApplyNetworkFaultAsync` / `CutNetworkAsync` / `HealNetworkAsync` (need an elevated host).

On the session (`test.Session` in declared tests): `StepAsync`, `Note`, `Attach(name, content, text)` (a file in the
test's results), `PathFor`, `AttachFile`, `Chart(name, title, columns, rows)`, `Skip(reason)`, `SetSpeedAsync`.

## Input modes

`Direct` (the default) acts through the controls with the events a user's input raises. `Messages` posts mouse messages
at the target's middle and types values key by key: use it when an app reacts only to real mouse messages. Neither uses
the person's cursor or keyboard; the app may be covered or in the background. Set with `app.ConfigureAsync` or the app's
`--automation-input messages`.

## Grids and property grids

Grids are addressed by row index and column name: `SetCellAsync("plansGrid", 0, "Name", "x")`,
`GridAsync("plansGrid")` for all cells. A property grid is a grid of its properties (`Property`, `Value`, `Category`):
`SetCellAsync("settings", row, "Value", "7")`.
