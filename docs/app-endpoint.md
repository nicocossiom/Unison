# The endpoint in an app

## In the app

```csharp
[STAThread]
static void Main()
{
    AutomationEndpoint? endpoint = AutomationEndpoint.Start();   // first, before any window; null unless asked for
    Application.EnableVisualStyles();
    Application.SetCompatibleTextRenderingDefault(false);
    // Startup dialogs may open here.
    Application.Run(new MainForm());
}
```

- **Off by default.** It switches on when the command line has `--automation-port N` or the environment has
  `UNISON` set (to anything but empty, `0` or `false`); otherwise nothing listens and `Start` returns null. It
  listens on 127.0.0.1 only: on port N (`0` takes any free port; `--automation-port-file path` writes the port there),
  or on any free port when the environment switched it on. Programs the app starts inherit the variable and get an
  endpoint too, which is how tests reach an app started by another one ([Apps an app starts](writing-tests.md#apps-an-app-starts)).
  An app switched on by its command line alone (started as administrator, where Windows passes no environment) sets
  `UNISON` and `UNISON_WINDOWS` itself, unless they are already set, so its children inherit them too.
  An app started as administrator by another account writes the entry that lists it (`%LocalAppData%\Unison\Automation\endpoints`)
  under that account's folder, not the signed-in account's: the host and the drivers of the signed-in account do not list
  it, and attach to it by its port (`--automation-port N`, or `--automation-port-file`) instead.
- **Quiet until used.** While no driver is connected the endpoint only listens: it runs no timer, hooks no window
  events and keeps no events. Watching the app's windows, keeping its pop-ups behind and the background foreground
  lock begin when the first driver connects and end with the last. An app started in the background keeps the
  foreground lock from `Start` until its main window has been shown for a moment (60 s at most), driver or not.
- **How it starts.** `--automation-speed watchable` shows its cursor and keys from the start
  ([Watching a run](writing-tests.md#watching-a-run)), `--automation-input direct|messages` sets how it acts,
  `--automation-windows background|front|headless` (or `UNISON_WINDOWS`) how its windows show. Only the launcher can place an app on a separate desktop. `Start` reads them from
  the process itself, so `Main` needs no arguments, and it also waits for a debugger with `--wait-for-debugger` and
  starts DPI emulation with `--emulate-dpi N`.
- **One call, no plumbing.** Call `Start` first thing in `Main`, on the UI thread: it makes no window then, so the
  app's `SetCompatibleTextRenderingDefault`, `SetHighDpiMode` or `ApplicationConfiguration.Initialize()` still work, and
  it takes calls once the app's first window exists. Its own windows are made then, in the DPI awareness of that first
  window, so what a call makes (a panel put in the main window) matches the app's whether the DPI mode is set before
  `Start` or after it. It finds the main window by itself: the first visible form that
  is not modal and has no owner (the one `Application.Run` shows, after any startup dialogs), and when that one closes,
  the next. Calls that act on "the window" (keys without a target, `SetWindowAsync`, `PlaceAsync`, closing the app) go
  to it, or to the newest window while it is not shown. A main window that is hidden, not closed (a splash screen or a
  login), stops being the main window when another form shows. Forms made on other threads are left out. Launched in the background, startup dialogs and the main window
  do not take the foreground either. The endpoint lasts as long as the process: nothing to dispose. Elsewhere in the app,
  `AutomationEndpoint.Current` is the endpoint (null when off).
- **The app's own services**: any interface, served on the same connection under a prefix, called by the driver through
  a proxy of the same interface. Register services and adapters in `Start`'s `configure` callback, so that they are
  there before the endpoint takes calls.
- **Errors and events**: `endpoint.ReportError(source, message)`, `EndpointOptions.ErrorLog` (a log file), exceptions
  nothing caught (each is numbered, and the times of errors and events are UTC; a Windows Forms app without an
  `Application.ThreadException` handler of its own gets Windows Forms' dialog for an exception of its UI thread, which
  the endpoint reads and leaves as it is, while a driver is connected); `endpoint.Publish(kind, text)` for anything else worth a line in the tests' timeline. Windows opening
  and closing are published by the endpoint itself.
- **Busy**: `using (endpoint.Busy("loading"))` makes `WaitIdleAsync` wait for the app's background work too.
- **Controls**: give them `Name`s – targets are names. A control of the app's own can implement the capability
  interfaces; one of a library that cannot is taught with `endpoint.Adapters.Add<TheirGrid>(grid => new TheirGridAdapter(grid))`.

```csharp
AutomationEndpoint.Start(
    new EndpointOptions { AppName = "MyApp", ErrorLog = "myapp.log" },
    configure: endpoint =>
    {
        endpoint.AddService<IMyAppService>("myapp", new MyAppService());
        FormsExAdapters.Register(endpoint.Adapters);
    }
);
```

For .NET Framework applications, `Unison.Adapters.FormsEx` recognizes extended controls by their class
names and public properties. The application supplies the controls. Register the adapters in the
`configure` callback as shown above.

| Library controls | How to drive them |
|---|---|
| FormsEx buttons, check boxes and switches, radio buttons, text and rich text boxes, combo boxes, lists, trees, tabs, grids, progress bars and tool strips | Use the standard WinForms capabilities inherited from their base controls. |
| `NumericUpDownEx` and `TrackBarEx` | Read or set their decimal values and ranges through the FormsEx adapters. |
| `DateTimePickerEx` | Read or set the date and check its optional checkbox through the FormsEx adapter. Use the controls inside the popup to test the picker UI itself. |
| `DirectoryPathLabel` | Read the displayed directory as a value through the FormsEx adapter. |
| FormsEx forms, layout panels, group boxes and labels | Find them in the control tree, read their properties and target their child controls. |
| `OpenFileDialogEx` and `SaveFileDialogEx` | Drive the visible dialog's named file list, file name field and buttons. The component that opens the dialog has no control in the tree. |

Panel calls look in one window: the one the `window` argument names (a target, such as `secondWindow`), else the app's
active window, the main window while the app is not active. The windows it owns (where panels float) are part of it,
so two windows may have panels of the same title without a call finding the other's.

## Standard controls

Built in: buttons, check boxes, radio buttons, links; text boxes, masked and rich text; numeric and domain up-downs,
date pickers, calendars, track bars, scroll bars, progress bars; combo boxes, list boxes, checked list boxes, list
views (items, checks, columns as a grid, sorting); tree views; data grid views (every column type, edited through
their editors); property grids; tab controls; split containers; menus, context menus, tool bars and every tool strip
item; picture boxes; tool tips and error providers; message boxes, Open, Save and folder dialogs and other Windows
dialogs; modal forms.

## Avalonia apps

```csharp
public override void OnFrameworkInitializationCompleted()
{
    AvaloniaAutomationEndpoint? endpoint = AvaloniaAutomationEndpoint.Start(   // null unless asked for
        configure: started => started.AddService<IMyAppService>("myapp", new MyAppService())
    );
    ((IClassicDesktopStyleApplicationLifetime)ApplicationLifetime!).MainWindow = new MainWindow();
    base.OnFrameworkInitializationCompleted();
}
```

`Start` is called once Avalonia is set up and before the first window shows, first in
`OnFrameworkInitializationCompleted`. It switches on as the Windows Forms endpoint does, and finds the main window by
itself: the lifetime's `MainWindow`, else the first window that is not a dialog and has no owner.
`AvaloniaAutomationEndpoint.Requested` says whether it will, for code that runs before Avalonia starts.
The options, the driver and the calls are the same. What differs:

- **Targets** search the logical tree, then the visual tree for a part found nowhere in it; `@…` is
  `AutomationProperties.Name`. `TreeAsync("visual:name")` gives a control's visual tree.
- **Built in**: Button and its kinds, ToggleButton, CheckBox, RadioButton, ToggleSwitch, TextBox, NumericUpDown, Slider,
  ProgressBar, ScrollBar, ComboBox, ListBox, TabControl, TreeView, Menu, MenuItem, ContextMenu, Expander, DatePicker,
  CalendarDatePicker, Calendar, TimePicker, AutoCompleteBox, SplitView, ScrollViewer, and DataGrid when the app
  references its package (found by reflection, the endpoint does not need it).
- **Input**: `Direct` goes through the controls; `Messages` is Avalonia's raw input at the top level, with its real
  hit-testing, on a pointer of its own, so the window may be covered and the person's mouse is left alone. The mouse and
  the keys are raw input in `Direct` too, and a drag and drop the app starts follows that pointer (Avalonia's in-process
  drag) across its windows.
- **The cursor and the frame** are drawn in each window's overlay layer: they follow the window, cannot show over
  another app, and are left out of pictures. Pictures show the window's client area with its open pop-ups.
- **Not there**: `EmulateDpiAsync`, and docking unless a control of the app is `IDockable`, answer NotSupported;
  `UiLoadAsync` measures the waits but not message counts (-1). `ChooseFileAsync` answers the system's dialogs on Windows.
