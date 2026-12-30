# Optional WinForms automation

Install `Unison.Loader` 0.1.0 from your configured package source.
It ships only the loader for net48 and net8.0 or later. The runtime must match the app's framework.

In each participating executable, call this first in the STA UI
thread's Main, before creating any windows or controls.

```csharp
using Unison.Loader;

AutomationLoader.TryStart("Administración Example");
```

Use the same app name as the existing tests. `TryStart()` defaults to the product name. For diagnostics use

```csharp
AutomationLoader.TryStart(new AutomationLoaderOptions
{
    AppName = "Administración Example",
    RuntimeDirectory = "Automation",
    OnError = error => System.Diagnostics.Trace.WriteLine(error)
});
```

A missing directory returns false silently. A broken installation or synchronous startup failure returns false
and calls OnError if supplied. Even a failing callback is contained. Success returns true, including subsequent
calls with different options. Restart after changing runtime files. Readiness and port publication wait for the
first window. The application should continue normal startup regardless of the return value.

## Test installation

Extract one authenticated download into the directory containing the executable, preserving the top-level
`Automation/` folder and its manifest. Relative paths resolve from AppContext.BaseDirectory. An absolute
RuntimeDirectory can point to another trusted location.

Choose `Unison.Runtime.WinForms.0.1.0.net48.zip` or `Unison.Runtime.WinForms.0.1.0.net10.0-windows.zip`
from the build described below.

**Presence enables local control on every launch.** Keep this folder out of normal distributions. Protect it
with the same permissions as the executable. Verify the archive against the published SHA-256 before extraction.
The internal checks detect damage. Anyone who can replace the runtime and manifest can execute code as the app.

An ordinary launch listens on a free loopback port and registers for discovery. The usual automation arguments
(port, port file, windows, speed, input, DPI and debugger) still apply. The normal environment passes to child
processes, respecting an existing explicit opt-out for inheritance. Loader-enabled children need their own
accessible runtime and start when it is present even with that opt-out. No app.config switch is needed.
Direct endpoint startup is unchanged. The loader calls the public static
`bool Unison.Runtime.WinForms.Bootstrap.Start(string appName)` with a possibly null name.

## Build and verify on Windows

Use PowerShell 7 with the .NET 10 SDK and the .NET Framework 4.8 targeting pack.

```powershell
dotnet pack src/endpoint/Loader -c Release -o artifacts/runtime
./deploy/pack-runtime.ps1
./deploy/test-loader.ps1
```

The test builds a temporary consumer with an isolated package cache and exercises both archives using hidden
windows and loopback hello calls. Pass an absolute -Artifacts directory and -Source feed URL to verify downloads.
The release script tracks loader/v and runtime-winforms/v tags independently. With both pending, it runs this
test before uploading. Use -Only runtimes for a runtime-only release after testing with the released loader.
