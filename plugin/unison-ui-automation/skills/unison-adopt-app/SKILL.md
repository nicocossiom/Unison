---
name: unison-adopt-app
description: Add Unison's endpoint to a Windows Forms or Avalonia app so that UI tests can drive it - the package, the lines in Main, naming controls, the app's own automation services, errors and busy work, and adapters for custom or third-party controls. Use when asked to make an app testable with Unison automation, or when a test cannot find, read or act on a control.
---

# Adding Unison automation to an app

The app gets an endpoint: a small JSON-RPC server inside it that tests talk to. It is off unless the app starts with
`--automation-port N` or with the environment variable `UNISON=1` (any free port then), and then listens on
127.0.0.1 only. Nothing changes for users.

Work in this order and check each step before the next.

## 1. Reference the endpoint

- Windows Forms (net48, net10.0-windows): `Unison.Endpoint.WinForms`.
- Avalonia (net10.0): `Unison.Endpoint.Avalonia`.

If the package is not on a feed the project can reach, the `unison-get-started` skill's `references/sources.md` says how
to reference the project instead.

## 2. Start it in `Main`

Windows Forms: one line, the first in `Main`, before anything makes a window or a control:

```csharp
using Unison.Endpoint.WinForms;

[STAThread]
static void Main()
{
    AutomationEndpoint? endpoint = AutomationEndpoint.Start(new EndpointOptions { AppName = "MyApp" });
    Application.EnableVisualStyles();
    Application.SetCompatibleTextRenderingDefault(false);
    // Startup dialogs, a login form... then the main form, as before.
    Application.Run(new MainForm { Endpoint = endpoint });   // Endpoint: so the form can report errors and busy work (section 4)
}
```

`Start` makes no window, so `ApplicationConfiguration.Initialize()` or `SetHighDpiMode` may come before it or after it: the
endpoint's own windows are made in the DPI awareness of the app's first window. `Start` reads the process's command line and environment itself, so `Main` needs no `args`. It returns null when
nothing asks for automation; keep every use of the endpoint behind `?.` (or use `AutomationEndpoint.Current` from
anywhere). It also waits for a debugger with `--wait-for-debugger` and starts DPI emulation with `--emulate-dpi N`.
Nothing to dispose: it lasts as long as the process. It finds the main window by itself (the first visible form that
is not modal and has no owner, the next one when it closes), so startup dialogs before it are driven too, and in the
background they do not take the foreground either. Pass `configure:` to add the app's services and adapters before it
takes calls (sections 5 and 6).

Avalonia (`using Unison.Endpoint.Avalonia;`), first thing in the `Application`'s
`OnFrameworkInitializationCompleted`, before any window shows:

```csharp
public override void OnFrameworkInitializationCompleted()
{
    AvaloniaAutomationEndpoint? endpoint = AvaloniaAutomationEndpoint.Start(new EndpointOptions { AppName = "MyApp" });
    if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        desktop.MainWindow = new MainWindow { Endpoint = endpoint };
    base.OnFrameworkInitializationCompleted();
}
```

The same rules: no `args`, null when not asked for, the main window found by itself (the lifetime's `MainWindow`, else
the first window that is not a dialog). `AvaloniaAutomationEndpoint.Requested` says whether it will start, for code that
runs before Avalonia does.

`Endpoint` is a property the app adds to its window, so the code that reports errors and busy work can reach it. On a
Windows Forms form, hide it from the designer, or .NET 10 fails the build with WFO1000:

```csharp
[DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
public AutomationEndpoint? Endpoint { get; set; }
```

**Apps started by another app**: an app the tested app starts (with `Process.Start`, no arguments) has an endpoint too
when it calls `Start`: it inherits `UNISON` from the app the driver launched. Tests reach it with
`app.WaitForStartedAppAsync("OtherApp")` (skill `unison-write-tests`).

**Check**: build, run `MyApp.exe --automation-port 47801`, then `unison app --port 47801 forms` prints the open windows and
`unison app --port 47801 tree` their controls (see `unison-run-and-debug` for `unison app`). The Windows Forms
endpoint listens once the app's first window exists, so a call made right after launching can be refused: retry for a
few seconds before concluding it is missing. `--automation-port 0` takes any free port; `--automation-port-file path`
writes it there once it listens. Started with `UNISON=1` instead, it takes any free port, written down in
`%LocalAppData%\Unison\Automation\endpoints\<process>-<port>.json` while it runs (Studio's Apps page lists them too).

## 3. Name the controls

Tests find controls by name, so names are the app's testing interface:

- Windows Forms: `Name`. Avalonia: `x:Name` / `Name`, or `AutomationProperties.Name` (found as `@name`).
- Name every control a test acts on or reads, and the containers that tell repeated parts apart (`detailsPanel`,
  `videoPlayer`). Targets join names with `/` and search at any depth below, so only distinguishing levels need names.
- Use names that say what the control is for (`saveButton`, `planNameBox`, `plansGrid`), stable across layout changes.
  Not `button3`.
- Controls without names can still be found by `text=OK`, `type=Button#2`, but those break when the layout changes.

The `unison-write-tests` skill's `references/targets.md` has the full target syntax.

## 4. Errors, events and busy work

So tests fail for the right reason and wait for the right time:

```csharp
endpoint?.ReportError("Import", exception.Message);   // tests see it: ExpectNoErrorsAsync fails, the report shows it
endpoint?.Publish("plan-saved", plan.Name);            // a line in the tests' timeline
using (endpoint?.Busy("loading plans")) { ... }         // WaitIdleAsync waits for this too
```

`EndpointOptions.ErrorLog` names a log file whose errors are reported the same way. Exceptions nothing caught are
reported by the endpoint itself, as are windows opening and closing.

A message box is not an error: tests see it as a dialog (`dialogs`, `ExpectDialogAsync`) and answer it. Call
`ReportError` where the app itself treats something as an error (a failed import, a lost connection), whether or not it
also shows a message box.

Add `Busy` around background work whose result the UI shows (loading, saving, network calls), so tests need no waits
of their own.

## 5. The app's own services (when tests need more than the UI)

When a test must set up state or read something the UI does not show, give the endpoint a service: any interface,
served on the same connection under a prefix.

```csharp
public interface IMyAppService
{
    Task LoadScenarioAsync(string name);
    Task<int> TrackCountAsync();
}

AutomationEndpoint? endpoint = AutomationEndpoint.Start(
    new EndpointOptions { AppName = "MyApp" },
    configure: started => started.AddService<IMyAppService>("myapp", new MyAppService())
);
```

Add services in `configure`: connections made before a service is added do not see it, and drivers connect as soon as
the endpoint listens. The service finds the windows it needs when called (`Application.OpenForms`, the lifetime's
`MainWindow`), since they do not exist yet when `Start` runs. The interface is public; its methods return `Task` or `Task<T>` of JSON-serializable types. Run UI work on the UI
thread (`form.Invoke`, `Dispatcher.UIThread.InvokeAsync`). Tests call it with `app.Service<IMyAppService>("myapp")`,
and by hand with `unison app --port N myapp.TrackCount` (the method's name without `Async`). Put the interface in a project
both the app and the tests reference.

Prefer the UI: use a service for setup and for what no person could see, not to skip what the test is about.

## 6. Controls the endpoint does not know

Standard controls are built in (WinForms: buttons, text, lists, combo boxes, list views, tree views, data grid views,
property grids, tabs, menus and tool strips, dialogs; Avalonia: the standard controls and DataGrid). For a custom
control or a third-party one, say what it can do with the capability interfaces of `Unison.Abstractions`:

- **A control of the app's own**: implement the interfaces on it (`IValue`, `IItems`, `IGrid`...).
- **A control of a library you cannot change**: register an adapter that wraps it:
  ```csharp
  configure: started => started.Adapters.Add<TheirGrid>(grid => new TheirGridAdapter(grid))
  ```
  where `TheirGridAdapter` implements the interfaces by calling the control.
- **Extended WinForms controls** (.NET Framework apps): add the package `Unison.Adapters.FormsEx` and call
  `FormsExAdapters.Register(started.Adapters)` in `configure:`, for the decimal values of `NumericUpDownEx` and
  `TrackBarEx`, `DateTimePickerEx` and `DirectoryPathLabel`.

Read `references/capabilities.md` for each interface and how to choose.

**Check**: `unison app --port N describe target=<name>` shows the capabilities the control now has.

## Done when

- `unison app --port N forms` and `unison app --port N tree` show the app's windows and named controls.
- Every control the planned tests use has a name and the capabilities they need.
- The app behaves exactly as before without `--automation-port` and without `UNISON`.
