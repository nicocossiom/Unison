# Preparing applications and computers

Compile the test program first. F5, Test Explorer and `dotnet run` use the same runner. The CLI and Studio
ask the program to prepare a bundle on the build computer. Studio keeps its local server. Discovery reads
the test manifest without building apps or calling hooks. To inspect preparation alone, choose a new or empty folder.

```
dotnet run --project Example.UiTests -- --prepare "C:\Temp\prepared suite"
```

The optional last argument is a target RID such as `win-x64` for self-contained SDK app publishes.
The output contains `unison-prepared.json`, `apps/<name>/` and any `dependencies/`. Paths in the manifest
are relative. A failed operation may leave partial files without a manifest. Use a fresh folder to retry.
A server runs the test program against the unpacked suite. Keep the CLI, server, host and Testing package
on matching builds. Hosts must implement the instance and setup RPCs.

## Applications

Inside an ItemGroup in the test project, use one declaration per name.

```xml
<UnisonApp Include="editor" Project="../Editor/Editor.csproj" Framework="net10.0" />
<UnisonApp Include="viewer" SourceDirectory="../Installed Files" Executable="bin/Viewer.exe" WorkingDirectory="." />
```

MSBuild reserves `Directory`, hence `SourceDirectory`. The package uses the SDK's generated assembly attributes.
Keep `GenerateAssemblyInfo` enabled. For composition, omit the XML for this app. Use the Driver namespace.

```csharp
[UnisonPrepareApp("desk")]
public static async Task PrepareDesk(UnisonAppContext app)
{
    app.CopyDirectory("../Installed Files");
    app.PackagesDirectory = "../packages";
    await app.BuildAsync("../Reports/Reports.csproj", "Tools", platform: "x86");
    await app.BuildAsync("../Console/Console.csproj", "Tools", configuration: "Release");
    app.CopyFile("defaults/settings.xml", "Tools/settings.xml");
    app.Executable = "Tools/Console.exe";
    app.WorkingDirectory = "Tools";
}
```

Source paths resolve from the test project. Destinations default to the staging root, except
`CopyFile` which defaults to the source file name there. Every build or publish copies its own
fresh output. Later calls overwrite files with the same relative path. The returned UnisonBuildInfo
includes the staged target and executable when available. Specify Executable explicitly for multiple
entry points. Use `app.Log` and pass `app.Cancellation` to custom work.

SDK projects use dotnet MSBuild. Classic projects need Visual Studio MSBuild 17.8 or later on the
build computer, located by vswhere or `UNISON_MSBUILD`. Set PackagesDirectory to the solution's packages
directory for packages.config restores. Classic PublishAsync stages a normal build, without ClickOnce.
Projects must respect MSBuild OutDir or PublishDir. Custom post-build work that writes elsewhere needs
an explicit copy. Keep build dependencies in project references or supply them as resources.

For a WinForms application using [Loader](loader.md), finish staging all projects, then select the entry point.

```csharp
app.Executable = "Tools/Console.exe";
app.WorkingDirectory = "Tools";
await app.IncludeAutomationDependenciesAsync();
```

The helper uses the selected executable's BuildAsync or PublishAsync framework, even when several projects
share a folder. For a copied executable, set `app.Framework` explicitly. The helper installs `Automation/`
beside the executable regardless of WorkingDirectory. Keep Loader in the application and the runtime in
test bundles only. WinForms 0.1.0 supports net48 (including classic v4.8 and FormsEx) and net10.0-windows.

The driver checks the ZIP against its pinned SHA-256 on every use. It first tries the cache under
`%LOCALAPPDATA%/Unison/Automation/runtime/<SHA256>/`. On a miss it uses `UNISON_RUNTIME_SOURCE` (ZIP file,
directory, or HTTPS URL). Set this to a trusted [runtime build](loader.md). Subsequent runs can use the verified cache offline.
For a separately trusted archive, use the lower-level
`await app.InstallRuntimeAsync("net48", trustedSha256, "Tools", source: "../offline/runtime.zip");`.

## Actors and setup

```csharp
[Actor("operator", Apps = ["desk"])]
[UnisonTest("Starts")]
public static async Task Starts(UnisonTestContext test)
{
    var actor = await test.ActorAsync("operator");
    string root = await actor.DirectoryAsync("desk");
    await actor.Computer.WriteFileAsync(root + "/Tools/state.txt", new MemoryStream(), test.Cancellation);
    var app = await actor.LaunchAsync("desk");
    await app.Ui.Expect("title").ToExistAsync();
}
```

Actors follow the normal placement rules. The same actor name and index reuse files within a test attempt.
Another actor or retry gets a fresh copy. Close the app before using `reset: true` for a new copy.
Copies are cleaned up at session or host connection disposal. Files held by surviving processes may remain.
Direct Computer launches are the lower-level API and do not request actor isolation.

Setup hooks execute once per assigned computer per run in the test process. Use Computer calls to work
on the target. Plain System.IO calls address the test process machine. Declare files relative to the test
project and give them unique file names. The host checks and caches uploads by SHA-256 under its files folder.

```csharp
[UnisonPrepareComputer("setup/seed.txt")]
public static async Task Initialize(UnisonComputerContext node)
{
    using var data = new MemoryStream();
    await node.Computer.ReadFileAsync(node.Dependency("seed.txt"), data, node.Cancellation);
    node.Log($"Read {data.Length} bytes");
}
```

For trusted suites only, set `UNISON_ALLOW_COMPUTER_SETUP=1` in the host process environment before starting
it, or in the test process for direct runs. This authorizes hooks for that process. Setup adds no elevation.
Use `Computer.StartProgramAsync` for authorized helper programs and check their completion.
The opt-in is a guard for these hooks. Test assemblies already run arbitrary code, so review them before execution.

## Harmless verification

`tests/PreparationFixture` reads a small text dependency and exercises composition and writable copies.
Set the setup opt-in for the test process and the isolated local server, then run
`dotnet run --project tests/PreparationFixture` and
`unison test tests/PreparationFixture/PreparationFixture.csproj --this --recordings Never`.
Set `FIXTURE_LEGACY=1` on a Visual Studio build computer to include the classic project.
Set `FIXTURE_NO_BUILD=1` during discovery to make unexpected preparation fail.
