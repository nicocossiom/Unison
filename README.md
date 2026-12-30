# Unison

For WinForms applications that ship without an endpoint, see the [optional Loader and runtime ZIPs](docs/loader.md).
Installing the runtime enables automation on every launch. The request-based startup below applies to directly referenced endpoints.

UI testing for Windows Forms and Avalonia apps. Tests drive an app's windows and controls as a user would, read what
they show and wait for what they should show, on one computer or on many. The app carries a small endpoint that stays
off unless it is started with `--automation-port` or the `UNISON` environment variable; tests use a driver that launches the app, calls it and writes a
timeline and a report of what happened. Studio records, runs and reviews tests against an automation server.

For PNG previews of compiled WinForms forms and user controls from the command line, see [winforms render](docs/render-form.md).

## Parts

| Part | What it does |
|---|---|
| Endpoint (`Endpoint.WinForms`, `Endpoint.Avalonia`) | Inside the app under test: a JSON-RPC server on 127.0.0.1 that finds controls, acts on them, reads them, waits for them and takes pictures of them |
| Abstractions | Interfaces a control implements to say what it can do (`IValue`, `IItems`, `IGrid`, `ITree`...), with no dependencies |
| Driver | For tests: launches or attaches to apps, waits for expectations, keeps the timeline and writes `report.html` |
| Host | Runs on each computer that takes part: launches apps, relays drivers to their endpoints, moves files |
| Server and `unison` | Keeps suites, computers (lab computers, virtual machine pools) and results; runs suites; calls an app by hand |
| Studio | Avalonia client of servers, on Windows, Linux, macOS, Android, iOS and in a browser: run, review, inspect and record |

The full project list is at the end of this file.

## Getting it

**Packages.** Build the endpoints, libraries, test framework and project template locally.
Use a project reference or a NuGet source containing the Unison packages you built.
Each package and app has its own version, raised only
when it changes; which ones work together is decided by protocol numbers, not by versions
([docs/packages-and-versions.md](docs/packages-and-versions.md)).

To try changes that are not released yet, `deploy/pack-local.ps1` packs every package into `artifacts/local-feed` as the
patch after its version with `-dev` (`0.1.1-dev` after `0.1.0`) and adds that folder as the source `unison-local`. The
version stays the same until the next release, so an app references it once and takes each new build on its next
restore. `deploy/release.ps1` lists what changed since its last release; with `-Publish` it publishes every package and
app whose version was raised (a token with the `api` scope; see its help).

An app can also reference the endpoint's
project directly (`<ProjectReference Include="...\src\endpoint\WinForms\...csproj" />`), and
`dotnet new unison-uitest --driver <path to Unison.Driver.csproj>` makes a test project that builds against
the Driver's and Testing's projects.

**Studio, host and command line.** Configure an update folder or URL in Studio settings or with
`UNISON_UPDATES`. Updates stay off until a source is configured. Set `UNISON_RELEASES_PAGE` to show
your installer location in diagnostics.

Build Studio with `dotnet build src/apps/Studio/Desktop` and Host with `dotnet build src/apps/Host`.
Run `dotnet run --project build/Package` to build both Windows installers with Velopack.
The outputs are
`artifacts/studio/Unison.Studio-Setup.exe` (Studio with its host and `unison` on the PATH) and
`artifacts/host/Unison.Host-Setup.exe` (the host alone, for lab computers). `--host-only` or `--studio-only`
builds one of them; `--fast` leaves out compiling ahead of time, for trying a build here, never for a release.
`unison doctor` checks a computer once installed. Shared servers and containers: [docs/servers.md](docs/servers.md).

## In the app

```csharp
[STAThread]
static void Main()
{
    AutomationEndpoint.Start();   // first; null unless --automation-port or UNISON asks for it
    Application.EnableVisualStyles();
    Application.Run(new MainForm());
}
```

The endpoint reads the command line and environment itself, finds the main window after any startup dialogs and lasts
as long as the process. Apps the app starts inherit `UNISON`, and tests reach them with
`app.WaitForStartedAppAsync()`. Give controls a `Name`: targets are names. Avalonia apps call
`AvaloniaAutomationEndpoint.Start()` first in `OnFrameworkInitializationCompleted`. The app's own services, error reporting, busy work, adapters for third-party
controls and the standard controls supported: [docs/app-endpoint.md](docs/app-endpoint.md).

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

Every call waits for its target, and `Expect(...)` waits until the condition holds, so tests never sleep. Actions raise
the events a user's input raises, without the real mouse or keyboard, with the app in the background. Each test gets a
folder with a screenshot of every app at each step, its control tree, and on failure why, the dialogs open and the
threads' stacks.

A suite of declared tests (`dotnet new unison-uitest`) carries the apps it tests. It runs on this computer with
`dotnet run`, its exe or F5 in an IDE, with no server or host: every actor goes on this computer and the apps run in
the background. A server runs it on its own desktop, on virtual machines or on lab computers. `samples/SampleUiTests`
does this for the Avalonia sample:

```
dotnet run --project samples/SampleUiTests
unison test samples/SampleUiTests/SampleUiTests.csproj --this
```

The test project references `Unison.Testing`, which makes the program a Microsoft.Testing.Platform
test application: the Test Explorers of Visual Studio and VS Code list its tests, run them and debug them, and
`dotnet test` runs it. See [Running from an IDE](docs/writing-tests.md#running-from-an-ide).

Targets, actions, dialogs, recording, actors, parameters and calling an app by hand:
[docs/writing-tests.md](docs/writing-tests.md).

## Studio

Studio's History keeps every run with its steps, its log and the pictures taken along the way; Replay goes through a
test step by step with the app as it was.

More: [docs/studio.md](docs/studio.md).

## Build and test

```
dotnet build Unison.slnx
dotnet test tests/Unison.Tests
dotnet test tests/Unison.Avalonia.Tests
```

The tests launch the sample apps as processes, so they need a signed-in desktop session; they do not use the real mouse
or keyboard. The browser Studio (`src/apps/Studio/Browser`) does not build without the .NET 10
wasm-tools workload and, with it, not yet (onigwrap 1.0.10 has no native library for its Emscripten version), so the solution build reports
that one error; every other project builds. Formatting is CSharpier (`dotnet tool restore`, then `dotnet csharpier format .`). How the projects are
built: [docs/building.md](docs/building.md).

## Documentation

| Page | Contents |
|---|---|
| [app-endpoint.md](docs/app-endpoint.md) | Adding the endpoint to a Windows Forms or Avalonia app; services, errors, adapters, supported controls |
| [writing-tests.md](docs/writing-tests.md) | The driver: targets, actions, input modes, apps in the background, speeds, results, recording, suites, `unison app` |
| [computers.md](docs/computers.md) | The host on other computers, trust, network faults, elevated apps |
| [studio.md](docs/studio.md) | Studio's pages, this computer's own server, roles, notifications, live desktops |
| [servers.md](docs/servers.md) | Installers, `unison doctor`, a shared server, containers |
| [virtual-machines.md](docs/virtual-machines.md) | Virtual machine pools (QEMU, Hyper-V, libvirt, Proxmox VE) and their templates |
| [remote-desktop.md](docs/remote-desktop.md) | How live desktops and remote control travel |
| [coding-assistants.md](docs/coding-assistants.md) | The `unison-ui-automation` plugin and the `unison mcp` server |
| [building.md](docs/building.md) | Build, tests, code generation, ahead-of-time compilation, packages |

## Projects

Everything shipped is in `src/`, by where it runs:

| Folder | Runs in | What |
|---|---|---|
| `src/protocol` | both ends (netstandard2.0) | The contract between an app and what drives it: `IUiAutomation` and its records, over JSON-RPC 2.0 |
| `src/abstractions` | controls (netstandard2.0) | Capability interfaces a control implements: `IInvokable`, `IToggle`, `IValue`, `IRange`, `IItems`, `IGrid`, `ITree`, `IDockable`, `IDialog`... |
| `src/endpoint/WinForms` | the app (net48, net10.0-windows) | The Windows Forms endpoint |
| `src/endpoint/Adapters.FormsEx` | the app (net48) | Adapters for extended WinForms controls, opt-in |
| `src/endpoint/Avalonia` | the app (net10.0) | The Avalonia endpoint |
| `src/driver/Driver` | tests, Studio, server, command line (net10.0) | Sessions, computers, apps, expectations, timeline, report; inside the Testing package |
| `src/driver/Machine` | the Driver and the host (netstandard2.0, net10.0) | The host's contract, starting programs, network faults, screen sharing, the machine's load; inside the Testing package |
| `src/driver/Generators` | build time | The manifest of a test project's declared tests; inside the Testing package |
| `src/driver/Testing` | test projects (net10.0) | The package a test project references: `UnisonTestApp`, for test explorers and `dotnet test` |
| `src/driver/Templates` | | `dotnet new unison-uitest`: a UI test project a server runs |
| `src/apps/Studio` | | Studio's screens (`Studio`) and its apps: `Desktop`, `Browser`, `Android`, `iOS` |
| `src/apps/Cli` | net10.0 | `unison`. Hands the server's own commands to the server program |
| `src/apps/Server` | net10.0 | The server program: runs, reservations, virtual machine pools, readying lab computers over SSH, VM templates |
| `src/apps/Host` | each computer that takes part (net48) | Serves its computer to drivers on the network |
| `src/apps/Client` | Studio, command line (net10.0) | The server's calls over a secure WebSocket; on a desktop also building suites, starting the local server, readiness checks |

Besides `src/`:

| Folder | What |
|---|---|
| `build/Package` | Builds the Studio and host installers |
| `samples/AutomationSample`, `.Avalonia` | One of every standard control, named, logging what happens to it |
| `samples/SampleUiTests` | A declared suite carrying the Avalonia sample |
| `tests/Unison.Tests`, `.Avalonia.Tests` | Every capability against the samples, on .NET Framework and .NET |
| `tests/Unison.Studio.UiTests` | The Studio's own UI tests, run against its build |
| `plugin/unison-ui-automation` | Skills and an MCP server for coding assistants |
