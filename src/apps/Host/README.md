# Unison Host

Both desktop apps run as the signed-in user and serve the same driver protocol. Run one Host per port.

- **WinForms** targets .NET Framework 4.8 for Windows 7 compatibility. Its project stays at the root of this folder so existing installers, server bundles and test scripts keep their paths.
- **Avalonia** targets .NET 10. Windows uses the tray and the shared Windows desktop implementation. Linux also opens a status window because some desktops, including WSLg, lack a tray. Closing that window exits the Linux Host. The portable target can be published for macOS but has not been tested there.
- **Core** builds for both runtimes. It owns settings, authentication, run ownership, process launch, endpoint relay and file operations. It has no reference to either UI toolkit.
- **Platform.Windows** implements desktop control, screenshots, screen streaming, recording and remote debugging. The driver skips control monitoring when the Host reports no desktop control. Hidden desktop launches, elevation and network fault injection also require Windows.

## Run from the repository root

```sh
dotnet run --project src/apps/Host/Avalonia
dotnet run --project src/apps/Host/Avalonia -- --console --port 47795
```

The second command skips the UI. A graphical application under test still needs a desktop session. With no shared key, the Host accepts only local clients. Both apps use the same per-user settings by default. Use `--settings <file>` for independent configurations. Command-line values override the file.

## Publish

```sh
dotnet publish src/apps/Host/Avalonia -c Release -r win-x64 --self-contained false -o artifacts/host-win
dotnet publish src/apps/Host/Avalonia -c Release -r linux-x64 --self-contained false -o artifacts/host-linux
dotnet publish src/apps/Host -c Release -f net48 -o artifacts/host-framework
```

The framework-dependent Avalonia builds need the .NET 10 Desktop Runtime on Windows or .NET 10 Runtime on Linux. For a temporary local Host, point the server's `hostFolder` at the matching publish directory. The server prefers the original executable if both are present. Keep the existing Windows package for automated provisioning of Windows lab machines. Each Windows installer registers its own sign-in entry. When changing editions, disable the old entry in Settings and exit that Host before starting the new one. The server recognizes both installations and prefers Avalonia unless only WinForms is running.

Open **Status and settings** from the tray to inspect connections, pause, restart, elevate, open the log or browse received files. **Connect** lists addresses and exports the same connection file as WinForms. The export contains the key. **Settings** manages the shared key, port, files, approval and Windows sign-in. Approval changes apply immediately on save. Use Save and restart for other changes. Hosts started with an explicit settings file hide these controls.

## Windows x64 installers

Run `dotnet run --project build/Package -- --avalonia-host` from the repository root with Visual Studio C++ tools and the Windows SDK installed. The packager locates `vswhere.exe` in the standard Visual Studio Installer directory. This builds the self-contained NativeAOT Velopack installer under `artifacts/host-avalonia/native`. The native compiler excludes unused WPF references because DirectWriteForwarder fails during startup under NativeAOT. Windows Forms dependencies still report AOT and trimming warnings.

For the managed fallback packages use `--avalonia-host-managed`. The online installer requests the .NET 10 Desktop Runtime from Velopack. The offline installer includes the runtime. All three builds install the same Avalonia product. Rebuild the self-contained installers for runtime security updates.

To test a packaged build, set `UNISON_TEST_HOST=native` and run `dotnet test tests/Unison.Tests --filter "FullyQualifiedName~HostTests"`. Use `avalonia` for the managed build or leave the variable unset for the WinForms baseline.

The original WinForms installer and Studio's provisioning package remain separate. Velopack packaging is Windows-only. For Linux, use the publish command above or pass `--self-contained true` to include the runtime.

Windows and Linux builds reference only their own Avalonia backend. Windows renders the tray UI and dialogs in software, so the Release publish omits the ANGLE library. Desktop capture still uses Direct3D where available. Release publish excludes debug symbols and XML documentation. Keep the matching build symbols separately when diagnosing a release.

For a size comparison use fresh Release output directories, exclude PDB and XML documentation files, and count uncompressed bytes. For idle memory start both tray apps on separate ports, leave settings closed and sample private bytes and working set after ten seconds. Working set includes shared pages.

## Choosing a Host

Windows x64 Server publishes include the Avalonia Host in `host-avalonia` alongside the WinForms Host in `host`. Local Windows x64 runs and SSH provisioning to Windows 10+ x64 prefer the Avalonia payload. Older Windows machines use WinForms. Installed Hosts remain explicitly selected. Both Windows x64 Hosts support [WebRTC remote desktop](../../../docs/remote-desktop.md). The x64 WinForms Host supports [application recording and live viewing](../../../docs/host-video.md#winforms-host-on-net-framework-48) with its Framework build of `UnisonVideo.dll` and a compatible Media Foundation encoder.

Deploy the matching CLI, Studio, Server and Hosts together. The changed RPC contracts require Host protocol 5 and Server protocol 6.
