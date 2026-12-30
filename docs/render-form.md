# Render a WinForms preview

Use a Windows x64 desktop session and **trusted compiled code**. Previews run in worker processes with your permissions. Compatible previews may share a process. Constructors, static initializers and load handlers can access files, contact services or open dialogs. The worker does not call the application's entry point.

```powershell
unison winforms render .\bin\Debug\net10.0-windows\AutomationSample.dll `
  --form AutomationSample.SampleForm --output .\main.png --culture en-US `
  --form 'AutomationSample.SampleForm+DetailsForm' --output .\details.png `
  --width 750 --height 420 --dpi 144 --theme dark --culture fr-FR
```

Supply one managed assembly per invocation. Use the managed EXE or DLL for .NET Framework 4.8 and the DLL beside the app launcher for modern .NET. The CLI selects the .NET Framework 4.8 or .NET 10 Windows Desktop worker from assembly references. Install the matching runtime. Keep dependencies, satellite assemblies and any .deps.json alongside the build output. FormsEx controls use the application's own assemblies. Modern targets must be compatible with the .NET 10 worker.

## Discover controls and generate previews

For a fast edit cycle, give the CLI a C# source file. This **runs incremental MSBuild** with `-nr:false` (no lingering build nodes), restoring all target frameworks only when project/package/import inputs or `project.assets.json` require it. In persistent sessions (`--watch`, `--stdin` and MCP `render_form`), unchanged inputs skip MSBuild completely (`build.mode: "up-to-date"`), and edits to `.cs`, `.Designer.cs` or `.resx` skip restore and unchanged `<ProjectReference>` builds (`build.mode: "incremental"`). Check `build.mode`, `build.ms`, `build.restoreSkipped` and `build.projectRefsSkipped` in the JSON output. A build failure clears cached build state and leaves any prior PNG untouched. Check the destination first. The nearest directory containing a single C# project wins. The CLI matches the file stem before the first dot to one concrete type. Supply `--control Namespace.Type` if ambiguous.

```powershell
unison winforms render .\ContactDialog.Designer.cs --mode surface --inspect --annotate bounds,names,issues --output before.png
unison winforms render .\ContactDialog.cs --mode surface --inspect --output after.png --baseline before.png --diff changed.png
```

Append `--watch` to a source command to repeat after edits to .cs, .resx, .csproj, .props or .targets under the project directory. Stop with Ctrl+C. For a persistent session, `unison winforms render --stdin` takes one JSON array of tokens per line starting with the input path. Read one JSON result per line. Watch mode coalesces saves and skips repeated notifications with identical content for the most recently edited file. Project builds still run through MSBuild for real edits.

The local MCP tool `render_form` accepts `{"input":"C:/work/App/Dialog.cs","options":["--mode","surface","--inspect","--output","C:/work/preview.png"],"image":"preview"}`. Use the same CLI tokens except watch and stdin. The answer includes JSON and the first successful PNG. Select `overlay`, `diff` or `none` for another image or text only. See the [agent workflow](../plugin/unison-ui-automation/skills/unison-preview-winforms/SKILL.md).

Pass a built assembly or a trusted C# project. For a project, the CLI asks `dotnet msbuild` for the configured TargetPath without rebuilding. Place `--configuration Release` or `--framework net48` immediately after the project path. Choose a framework for multi-target projects. Check the returned `assembly` path to avoid previewing stale output. Pass the DLL directly if the project uses a custom build location.

```powershell
unison winforms list .\Chat.csproj
unison winforms describe .\Chat.dll Chat.UnreadBadge
unison winforms render .\Chat.dll --all --output-dir .\previews
```

- `--list` reports concrete controls in `discovery.controls`, including internal types, constructor signatures and whether they declare InitializeComponent. The latter is a hint, not a guarantee of designer compatibility.
- `--describe` adds writable properties with string converters and enum choices. These queries do not instantiate the target controls. Project evaluation, module initialization and custom type descriptors can still run code. Check `discovery.loaderErrors` for incomplete results.
- `--all` attempts each discovered control in layout mode with no supplied arguments. It executes constructors and writes one PNG per CLR type name. Failures are reported individually. Retry targets needing arguments or designer mode explicitly.

Each `--form` or `--control` starts a fresh group. Both accept concrete WinForms controls. Use a fully qualified CLR type name, including `+` for nested types. Render the owning control for components without their own Control surface, such as timers and menu items.

```powershell
unison winforms render .\Chat.dll `
  --control Chat.UnreadBadge --set Count=42 --output badge.png `
  --control Chat.UnreadBadge --set Count=140 --set Muted=true --output muted.png `
  --form Chat.ContactForm --mode layout --set nameBox.Text=Ana --output contact.png
```

| Option | Meaning |
| --- | --- |
| `--output` | Required distinct PNG path. A successful render replaces the file. |
| `--width`, `--height` | Final pixels, each 1–16384. Omitted axes use the scaled control size. Limit 32 million pixels. Forms exclude window chrome. |
| `--dpi` | Defaults to the primary display DPI for single surface previews and 96 for other standalone previews. Explicit DPI without `--native-dpi` allows simulated layout and font scaling. |
| `--culture` | Sets managed formatting and UI culture before construction. Defaults to the caller's UI culture. Normal satellite resource fallback applies. |
| `--theme` | `system` by default, or `classic` without visual styles. Modern .NET also accepts `light` and `dark` through WinForms color mode. |
| `--arg` | Repeat `name=value` for constructor parameters. Names are case insensitive. The shortest matching signature wins, including nonpublic constructors. Ties fail. Omitted optional parameters use their defaults. Use sample values only. |
| `--set` | Repeat `Property=value` or `childName.Property=value`. The worker finds a unique descendant by Control.Name and uses the property's invariant type converter. Values apply in order after construction, before hosting. Load handlers may override them. Use sample values only, as command lines and output can expose them. |
| `--mode` | `runtime` shows the target offscreen. `layout` creates child handles and performs layout without showing the target. Both execute the constructor. `designer` skips the original target constructor and uses layout capture. |

```powershell
unison winforms render .\Chat.dll --form Chat.MemberDialog --arg name=Ana --arg present=true --output member.png
unison winforms render .\Chat.dll --form Chat.MemberDialog --mode designer --output design.png
```

Constructor values use invariant conversion for strings, booleans, numbers, enums, dates, time spans, GUIDs and colors. The CLI does not synthesize application services. Check each parameter's `supported` flag. Use `--set` after construction for display state.

Designer mode prepares an in-memory copy of the assembly by patching the target constructor and metadata directly (falling back to [Mono.Cecil](https://github.com/jbevain/cecil) under the [MIT license](../src/apps/FormRenderer/Mono.Cecil.LICENSE.txt) when synthesizing a missing parameterless constructor or handling non-standard layouts). It requires an unsigned IL-only assembly, a direct call to a parameterless base constructor and a parameterless InitializeComponent declared on the target. It rejects `--arg`. The original target constructor and instance field initializers are skipped. The base constructor, InitializeComponent, child constructors, static initialization and event handlers can all run. This mode provides no sandbox. Missing state can cause errors, placeholder text or clipping. It never silently replaces a failed runtime capture.

Read one JSON object from stdout. Exit code 0 means every render succeeded. Exit code 1 means a batch error (`error`) or one or more failed entries. Check `results[]` in request order for `form`, `output`, `success` and either `error` or `render`. Successful entries include dimensions, DPI, culture, theme, title and warnings under `render`. Failed images leave any prior output untouched. Each worker has 30 seconds. A failed worker does not cancel later entries.

## Surface, scaling and themes

`--mode surface` uses the in-memory initialization described above with WinForms DesignSurface and IDesignerHost. The worker sites an empty root before calling InitializeComponent so children do not get inherited-control glyphs. Root OnLayout, OnLoad, OnVisibleChanged, OnGotFocus and Dispose overrides are detached. Named children are sited after initialization, excluding internals of nested user controls. Captures can include design-time borders and icons. Site-dependent constructors, custom services and inherited controls can differ from Visual Studio. The worker sets design-time license context in both designer modes.

`--scale fixed` in surface or designer mode suppresses the standard generated root AutoScaleMode assignment. Child layout, custom scaling and any requested DPI transformation still run. Check reported dimensions. Use `--font "Segoe UI, 9pt"` to set the default before constructing controls. Framework supports this only in designer and surface modes through the private WinForms default font field in the isolated worker. An incompatible Framework implementation fails explicitly. Setting Font with --set happens after construction and can trigger a second layout pass. Supply a local Unison .theme file with `--unison-theme path` when Unison.Theme.dll is alongside the target.

For the closest standalone preview, start with `--mode surface` and leave autoscaling enabled. Single surface renders default to native DPI on the primary display when DPI is omitted. Matrix runs retain their existing defaults. Check `render.defaultFont`, `render.deviceDpi`, `render.capture` and the resulting dimensions. The transparent, nonactivating host loads the actual design view so custom child paint and load handlers can run. PrintWindow captures the root client. A failed or uniform capture falls back to DrawToBitmap with a warning.

### Reproducible fonts and builds

The worker uses the WinForms default unless the project or an explicit font overrides it. Check `render.defaultFont`, `render.rootFont` and `render.scaling` for the effective settings after layout. Set `--font "Microsoft Sans Serif, 8pt"` when a project needs that ambient font. Reference PNGs are for comparison only. Pixel-based font search has been removed.

Use an assembly path for the lowest overhead. For .cs input, `--no-restore` still builds but skips NuGet restore. Use it after restoring the project and dependencies. `--no-build` evaluates the project and uses existing outputs, which can be stale. Omit both flags to restore and build normally.

The legacy `render-form` command remains an alias with the original option syntax. The MCP tools retain their names and input formats. A process runs at most two workers or builds concurrently and one VS capture at a time. Batches are limited to 256 previews. MCP omits inline PNGs larger than 8 MiB and reports the file path.

## Diagnostics and states

`--inspect` returns the control hierarchy as paths with root-relative bounds [x,y,width,height], preferred sizes, font, docking, anchors and text. For hidden capture modes the tree uses child window visibility flags relative to the preview root. Hidden controls are excluded from layout checks. Treat text, PNGs and diagnostics as sensitive. Layout issues are heuristics for small, overlapping, misaligned, unevenly spaced, clipped or empty controls. Review findings visually. Hidden pages, scrollable panels, multiline text and custom painting can mislead these checks. `--annotate bounds,names,issues` accepts any subset and creates a separate .annotated.png.

Inspected images get a .png.layout.json file with an image fingerprint and a controls bounds map. Stale or legacy snapshots are ignored. Keep it with a baseline for path-based layout changes. `--baseline before.png --diff delta.png` highlights exact pixel differences in pink and reports changed pixel counts, bounds and 64-pixel regions. Resizing counts added or removed pixels. Use matching modes and environments. Add --max-changed-pixels 0 for an exact match or specify a pixel budget. An exceeded budget sets withinTolerance to false, fails the overall command and preserves the successful capture and diff. Use a cropped Visual Studio designer reference PNG at the same DPI, dimensions and theme to measure parity. Comparing two renderer outputs only checks reproducibility.

`--state file.json` applies a property map after explicit settings. Use `{"tabs.SelectedIndex":1,"cities.Items":["Madrid","Berlin"],"cities.SelectedIndex":1}` to choose a tab and populate a combo or list. Set `split.Panel1Collapsed` to false for an expanded panel. `--open cities` opens a visible runtime ComboBox, captures its native list and composites it within the output. The list needs room above or below the control.

`--matrix file.json` expands a Cartesian product in the following axis order. Omit unused axes. Themes may also be Unison .theme paths relative to the matrix file. Each case produces a numbered PNG, starting at -001. The limit is 256 per group. Compare cases individually.

```json
{"dpi":[96,144],"themes":["system","classic"],"cultures":["en-US","es-ES"],"sizes":[[640,480],[900,600]],"states":[{"Enabled":true},{"Enabled":false}]}
```

## Native DPI and concurrent captures

Use `unison winforms displays` or MCP `render_displays` to enumerate active Windows displays, physical bounds and effective DPI. No application input is required. The worker measures each screen using a hidden window. It does not change resolution, scale or the primary display.

- `--native-dpi --dpi 144` chooses an attached display already at 144 DPI, preferring the primary on ties. Without a DPI it uses the primary.
- `--display DISPLAY2` selects that display and implies native mode. Add `--dpi` to require a specific value. The worker verifies the target's actual monitor and both Windows and WinForms DPI after layout. Missing displays, oversized windows landing on another screen and DPI mismatches fail explicitly.
- `--dpi 144` alone keeps simulated scaling available when a native display is unavailable. Check `render.simulatedDpi`. Native mode uses a transparent nonactivating host on the selected screen. Application code and popup controls can still open windows.

## Layout assertions

Use repeatable `--expect` flags for required invariants. Each selector is a unique control name, a path from inspection or `root`. For example:

```powershell
unison winforms render App.dll --form App.Dialog --output result.png `
  --expect okButton.inside=root --expect okButton.disjoint=cancelButton `
  --expect okButton.alignedTop=cancelButton --expect root.width=640
```

Relations `inside`, `disjoint`, `leftOf`, `above` and `alignedTop` require visible controls and compare root-relative rectangles. Exact checks include `bounds=x,y,width,height`, `width`, `height`, `visible=true|false` and `enabled=true|false`. Missing or ambiguous selectors fail. Failed checks preserve PNGs and set `expectationsMet` and overall success to false. Review `render.checks` for measured values. Heuristic issues remain advisory.

## Iteration speed

Put `--jobs 2` after the input and project options to run up to two captures concurrently. The default is one. Values up to eight are accepted for compatibility, subject to the two-worker process limit. Results stay in request order. Only run concurrent previews when constructors and initialization can safely overlap.

### List view border checks

Surface previews check for a blank strip beside a visible details-list header. The renderer measures the header and border at the current DPI. If the strip is uniform but the frame changes immediately below it, the renderer asks Windows to repaint the frame and retries capture up to twice. Check `render.warnings` if the border still looks incomplete. The check skips obstructed strips and lists with a vertical scrollbar.

### Incremental build safeguards

The host retains up to eight build entries keyed by project, framework and configuration. It checks tracked file paths, sizes and modification times, including NuGet assets and referenced project directories. A save detected during compilation prevents the host from caching that build for the next preview. Before a real build, the host releases the idle preview worker so MSBuild can replace loaded dependencies.

For projects with custom build targets, inputs outside the tracked trees or tools that preserve timestamps, use a fresh CLI process to force MSBuild evaluation. A project containing linked directories also falls back to MSBuild. Check the build result before using an existing PNG.

### Worker reuse

MCP, `--stdin` and `--watch` keep at most one idle worker per host for compatible single-image surface or designer requests. The worker exits after 10 idle seconds or eight frames. The host checks private memory after each frame and retires a worker at 96 MiB. This is a retention threshold, so a busy render can exceed it. Separate CLI invocations do not share processes.

The worker retains the transformed assembly and creates a fresh control tree for each request. Changing the assembly content or timestamp, type, process options (`--font`, `--scale`, `--culture`, `--theme`, `--dpi`, `--display`) or runtime starts a fresh worker. Per-frame options (`--inspect`, `--annotate`, `--baseline`, `--diff`, `--expect`, `--width`, `--height`, `--set`) reuse the idle worker. Changes to DLLs, executables, configuration, dependency manifests or runtime configs in the output tree invalidate the idle worker. External Unison theme files and runtime constructors use separate processes. Assembly metadata is cached while the input file and watched output tree are unchanged.

Inspect `render.workerReused` and `render.pngReused` on persistent single previews. A worker can reuse a previous PNG up to 64 KiB after painting and matching the dimensions, resolution and SHA-256 digest of every pixel. Only the compressed PNG and a small scratch buffer survive between frames. Use `--isolate` when static state, custom resources or processes outside the build output could affect the result.

Compatible serial batches share a worker automatically. For example, render several sizes or states of the same trusted control.

```powershell
'{"sizes":[[640,480],[900,600],[640,480]]}' | Set-Content sizes.json
unison winforms render .\Chat.dll --control Chat.ContactPanel --mode surface --native-dpi --matrix sizes.json --output preview.png
```

The default shares one worker and one assembly load for 2–8 compatible images. Other batches, including runtime and layout modes, use separate processes per image. Add `--reuse` to require sharing and fail on incompatible requests. Add `--isolate` to force a fresh process for every image. Sharing requires a single control type, surface or designer mode, one job and identical options except size, state and output. Each frame constructs and disposes a new control. The worker exits after the batch. JSON includes `sharedWorker: true`. The 30-second worker timeout applies to the whole batch. A rendering or cleanup error stops the batch before publishing its images. A file move failure during publication may leave partial output.

Static events, timers and application caches can survive between frames and increase memory use. Use `--isolate` for unfamiliar controls, regression baselines and low-memory environments. The PowerShell 7 benchmark in `tests/RenderFixture/benchmark-reuse.ps1` runs both paths against a built DLL using the win-x64 Release CLI. It samples working set and CPU, checks PNG hashes and saves the results under artifacts/reuse.

For large surface previews on multicore machines, the worker encodes the PNG while the UI thread inspects and disposes the controls. Both steps finish before the worker writes the layout snapshot, draws annotations or starts another frame. The encoder uses the captured bitmap directly.

Source previews resolve unique top-level type names directly from assembly metadata. Ambiguous names use a separate discovery worker. This keeps application static state, module initializers and crash handling isolated between batches.

## Optional Visual Studio reference

On Windows with a signed-in, initialized Visual Studio installation and the .NET desktop development workload, use the actual designer to check a trusted C# form or user control. Restore and build dependencies first. Use one source file in a directory tree with one containing project. A .Designer.cs input resolves to its .cs sibling.

```powershell
unison winforms reference .\Views\Chat.cs --output reference.png
unison winforms render .\Views\Chat.cs --mode surface --output preview.png --baseline reference.png --diff changed.png
```

Only the first command starts Visual Studio. It launches a dedicated IDE and automation worker on a private Windows desktop without switching desktops or changing display settings. It connects through the process-specific DTE registration, opens the designer view, checks the active document, and requests the root client area using PrintWindow. It never copies screen pixels. Visual Studio can execute project code, restore packages and write IDE state including .vs files. This is not a security sandbox. Use a disposable checkout if necessary.

The reference uses the IDE configuration and environment. Only output, baseline, diff and pixel budget options are supported with this mode. Run one capture at a time for a project. Allow up to 150 seconds. Trust or sign-in dialogs, missing dependencies, IDE restarts, unsupported designer versions and ambiguous or uniform surfaces can prevent capture. Check the JSON success flag before using a PNG. A failed retry leaves any previous file in place.

The window lookup targets the classic WinForms designer. Out-of-process designers may have different window hierarchies. Designer adornments can appear around the edges. Form title bars, the component tray and IDE chrome are excluded. Reported DPI is the designer window DPI, which can differ from design-time scaling. Inspect the reference and match client dimensions before interpreting a diff. The separate opt-in smoke test is `tests/DesignerReference/verify.ps1`.

## Fidelity limits

The JSON `render.kind` distinguishes `form`, `userControl` and `control`. Check `render.mode` and `render.warnings` before comparing images. A uniform image produces a warning. A nonuniform image can still lack content. Standalone auto-sized controls use a fixed root size to replace their usual parent layout. Specify width and height if the default size is empty or unsuitable.

Runtime, layout and designer modes use DrawToBitmap after initial layout. Async data may still be loading. Application startup configuration, proprietary theme bootstrapping and top-level window behavior can differ. A true `simulatedDpi` means DeviceDpi still differs from the requested value. Native metrics, images and DPI-specific code may differ from a physical display. Native date controls can retain the Windows locale. Custom painting can ignore WinForms color mode.

Visible ActiveX and WebBrowser controls fail the render. Nonempty RichTextBox controls use native EM_FORMATRANGE in a clipped layer. Check richTextPainted and warnings for partial content. Scrolling, selection and embedded objects can differ from the live control. Other native or GPU surfaces can paint incompletely without raising an error. Inspect warnings and images before using them as visual baselines.

## Implementation and verification

Run `./tests/RenderFixture/verify.ps1` from PowerShell on Windows to build and exercise the sample forms and localized fixture on both runtimes, `./tests/RenderFixture/verify-incremental.ps1` for incremental MSBuild and invalidation checks, and `./tests/RenderFixture/benchmark-regression.ps1` (with optional `-OutputPath` and `-CompareBaseline`) for automated compile and renderer performance regression benchmarks.

The implementation is original. Design references included [Passenger](https://github.com/Zaneris/passenger/tree/HEAD/src/Passenger.WinFormsDesigner) (MIT, design-time resources and type resolution) and [winforms-mcp](https://github.com/fnrhombus/winforms-mcp) (MIT, separate renderer hosts). Loading compiled types lets WinForms run the actual initialization and resource lookups. The optional VS mode also draws on [WinFormDiscoverSkill](https://github.com/ScottHolden/WinFormDiscoverSkill) (MIT) for the idea of opening the designer through DTE and using PrintWindow. No third-party renderer code was copied.
