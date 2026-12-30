# Packages and versions

How Unison is split into packages, how they are versioned, and how its programs stay compatible.

## Libraries

Eight libraries are published to the NuGet feed. The four apps (Studio, CLI, Server, Host) are built from these
sources in this repository and use no package from the feed.

| Library | Holds | Studio | CLI | Server | Host | App being tested | Its test project | Published |
|---|---|:-:|:-:|:-:|:-:|:-:|:-:|:-:|
| Abstractions | interfaces a control implements (`IValue`, `IRange`, `IDockable`…) | ● | | | | ● | | yes |
| Protocol | messages ①: app being tested ↔ whatever drives it; the endpoints running on a computer | ● | ● | ● | ● | ● | ● | yes |
| Endpoint.WinForms | makes a WinForms app drivable; its adapter registry | | | | | ● | | yes |
| Loader | loads the [optional runtime](loader.md) beside the executable | | | | | ● | | yes |
| Runtime.WinForms | endpoint and its dependencies, including FormsEx on net48 | | | | | ● | | ZIP |
| Endpoint.Avalonia | makes an Avalonia app drivable; its adapter registry | ● | | | | ● | | yes |
| Adapters.FormsEx | FormsEx controls (opt-in, .NET Framework) | | | | | ● if it uses FormsEx | | yes |
| Driver | drives an app: find controls, act, expect | ● | ● | ● | | | ● inside Testing | no |
| Testing | `[UnisonTest]`, running tests under the test platform; ships the Driver and Machine inside | | | | | | ● | yes |
| Templates | `dotnet new unison-uitest` | | | | | | | yes |
| Machine | messages ②: Driver ↔ Host; starting programs, network faults, screen sharing, the machine's load | ● | ● | ● | ● | | ● inside Testing | no |
| Client | messages ③: Studio/CLI ↔ Server | ● | ● | ● | | | | no |

- A team can reference Loader alone or reference one endpoint directly (plus Adapters.FormsEx if needed) and Testing in its test project.
  Protocol and Abstractions come along; the Driver is inside Testing.
- Anything that drives apps outside this repository is a test project. A program that would drive apps as part of a
  product (a lab app, say) gives them a control channel of its own instead.
- Studio has Endpoint.Avalonia because Studio itself can be driven by tests.
- Protocol is published so NuGet keeps one copy when a project gets both an endpoint and the Driver (for example a test
  project that references its app). Nobody references it by hand.
- The Driver and Machine are not packages: their assemblies are packed into Testing's, with the test manifest's
  generator and the build files. A project in this repository that references Testing's project references the
  Driver's too.
- Custom adapters are written against the endpoint's `AdapterRegistry` and Abstractions: there is no separate adapters
  package.
- The command line is not a package: it comes with its installer (for now, the Studio's).

## Versions

The replacement release uses 0.1 throughout (NuGet normalizes it to 0.1.0). Install
`Unison.Templates@0.1.0` and restore with a fresh `NUGET_PACKAGES` directory and
`--force --no-http-cache` to avoid reusing earlier packages with the same version. Studio uses
`studio/win`. Reinstall Studio and Host explicitly when changing from an earlier build of the same
version or a higher version. Historical tags remain. The replacement source is tagged `reset/0.1.0`.
Host protocol 5 adds resumable binary application recording. Update the Host and driver together. Both require version 5.

- Every published package has its own `<Version>` in its project, raised and published only when that package
  changes. A package's references to the others become "at least the version it was built with" when it is packed.
- Every app has its own `<Version>` in its project and its own installer, released when it changes. Until the command
  line and the server have installers of their own, the Studio's carries them: a new version of either needs a new
  Studio version too.
- Version numbers never have to line up. Which programs work together is decided by protocol numbers.
- Each release of a package or app is a tag `<name>/v<version>`: `testing/v0.6.0`, `endpoint-winforms/v0.5.2`,
  `studio/v0.8.0`. Everything started again at 0.1.0 on 2026-12-18, with every protocol number at 1.
- `deploy/release.ps1` lists every package and app with its version, whether that version is released, and whether its
  sources (its folder and the projects it references) changed since its last release. To release: raise the version of
  what changed, commit, push, then `deploy/release.ps1 -Publish`, which publishes only the versions not released yet
  and tags them.
- `deploy/pack-local.ps1` packs every package as the patch after its version with `-dev` (`0.1.1-dev` after `0.1.0`),
  for trying changes in an app before they are released.

## Protocol numbers

Each of the three conversations has its own numbers, `Current` and `Minimum`, a constant beside its messages:

| | Between | Numbers | Checked by |
|---|---|---|---|
| ① | app being tested ↔ whatever drives it | `ProtocolInfo.Range` (Protocol) | the driver, from the endpoint's `EndpointInfo` |
| ② | Driver ↔ Host | `HostProtocol.Range` (Machine) | the driver, from the host's greeting |
| ③ | Studio/CLI ↔ Server | `ServerProtocol.Range` (Client) | the client, from the server's `ProtocolAsync`, before signing in |

| Change | Numbers | Who updates |
|---|---|---|
| Something added | `Current` goes up | only the side that uses it |
| Something renamed or removed | `Current` and `Minimum` go up | both sides; an old side gets "update X" |

Two sides talk when each one's `Current` is at least the other's `Minimum`. Otherwise the connection is refused with a
message that names what to update: the app's endpoint package, the host, the server, or the program that drives.

Breaking changes are allowed; they cost an update on both sides.

Only ① reaches the app being tested, so only a change to ① can ask a team to update its app.

## Migrating to Server application video

Upgrade Studio and Server together (Server protocol 6), and update Hosts and the Testing package together (Host protocol 5).
Rebuild test suites against the updated Testing package. The endpoint still accepts protocol 1 for ordinary automation.
For live application video or recording, update the application to a WinForms or Avalonia endpoint that advertises protocol 2.
Custom implementations of `IUiAutomation` must implement `CaptureSurfaceAsync`.

- Replace the `native` application video profile with `detailed`. Application recording targets are capped at 1920 × 1080 and fitted to the captured windows. Desktop resolution selection is separate.
- Replace `VideoSettings.Estimate` and `SampleKilobytes` with `EstimateMp4(source)` for encoded bandwidth and storage. Use `SurfaceMegabytesPerSecond(source)` for the local capture budget.
- `PixelBytes` and `PixelMbps` measure uncompressed capture data. They replace JPEG counters and cannot be compared directly with historical JPEG rates. The `SharedFrames` counter and the old `VideoFeedback` controller have been removed.
- The four direct application preview RPCs on `IAutomationHost` have been removed. Managed application streams use `StartAppStreamAsync` and the Server distributes the encoded stream. Interactive desktop control still uses WebRTC.

### Windows packaging

Run `dotnet run --project build/Package -c Release` for Studio and the WinForms Host. Studio includes the CLI, Server and separate deployable WinForms and Avalonia Hosts.
Build the standalone [Avalonia Host](../src/apps/Host/README.md#windows-x64-installers) separately with `--avalonia-host`. Its installer has a different product ID and the release script currently publishes only the WinForms Host installer.
The [optional transcoding worker](host-video.md#optional-reduced-previews) is a separate Server deployment. Original-quality streaming works without it.

Use distinct development versions when testing against a NuGet cache that contains earlier releases.
Before publishing, check `deploy/release.ps1` without `-Publish` and raise the versions of changed packages and applications. Repacking an already released version can silently resolve an older assembly from the cache.
