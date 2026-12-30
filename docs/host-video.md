# Application video on the Windows x64 Host

Windows x64 releases of the Avalonia Host include Media Foundation H.264 recording and WebRTC. Host-free runs and Hosts without video support continue without recording and report the limitation when video is requested. Recording still requires a launch policy such as `Always` or `OnFailure`.

See the [video roadmap](video-roadmap.md) for phase boundaries and deferred work.

## WinForms Host on .NET Framework 4.8

The Windows 7 SP1 x64 target is **pending hardware verification**. Use an updated WinForms endpoint. The Host runs as AnyCPU and requires a 64-bit process for video. Install .NET Framework 4.8 and Media Foundation. The Host prefers a vendor driver exposing an asynchronous hardware H.264 transform with NV12 input. If that path fails the probe or cannot open a recording session, the Host tries the built-in Microsoft software H.264 encoder. Software encoding uses more CPU.

Build on Windows with PowerShell 7, Visual Studio v143 (14.4x) C++ x64 tools and the Windows SDK. Run `dotnet build src/apps/Host/Unison.Host.csproj -c Release`. Deploy the output together, including the Framework build of `UnisonVideo.dll`. The DLL links the CRT statically. Remote desktop adds libdatachannel, its notices and the v143 x64 runtime DLLs. The build downloads the same pinned archive as the Avalonia Host. Windows 7 needs the Universal CRT installed. The Framework Host does not ship the separate GPU encoder process or shader. Use `-p:HostVideo=false` for a build without video.

The first capability request tries automatic hardware selection, encodes a 640 × 480 sample at 15 fps, validates the initial IDR and parameter sets with the MP4 writer and requests another keyframe. The Host caches the result until restart. A missing DLL, incompatible process or failed probe leaves automation available with `SupportsAppVideo=false`. A successful probe cannot guarantee other dimensions, rates or simultaneous encoder sessions. Inspect the Host log and recording problem for driver failures. The Host logs software selection. It does not switch encoders midstream. On Windows 7 the Microsoft encoder can reject forced keyframes with E_NOTIMPL. In that case the Host restarts the synchronous encoder at each requested keyframe to produce a fresh IDR and parameter sets.

For Windows 7 the endpoint passes zero flags to PrintWindow. Managed runs use shared application surfaces and the existing Host recording queue. The Server can consume the stream for live viewing even with recording set to Never. It handles WebSocket distribution. This Host does not offer manual adapter selection. For WebRTC desktop viewing and control see [Remote desktop](remote-desktop.md#winforms-host-verification).

## Hardware encoder selection

In the Windows x64 Avalonia Host, open **Settings → Video encoding GPU**. Choose **Automatic** or a GPU by name and select **Save and restart**. Automatic follows Media Foundation hardware encoder ordering. The list shows physical adapters. An adapter may lack a compatible encoder. Identical PCI models cannot be distinguished and are omitted. The Host saves the PCI vendor and device pair in `VideoGpu` in its settings file. Caller-managed Hosts read this same property. Missing or ambiguous explicit selections fail video initialization.

Manual selection resolves the PCI pair to a current DXGI adapter LUID and filters Media Foundation hardware transforms. Explicit NVIDIA selection launches one UnisonEncoder.exe per encoder to isolate the Optimus preference from the tray and desktop capture. Automatic and other explicit selections run in process. The worker shares one buffer with the Host, taking NV12 input and returning H.264. It exits when the Host closes the encoder or terminates. The preference affects application recording and live H.264 encoding. It does not choose the GPU for the application under test or Studio playback.

## Application capture

Use updated endpoints and Host together. Managed video asks the endpoint to publish full-size BGRA pixels to a per-observer, randomly named Windows memory mapping. Only metadata crosses JSON-RPC. A larger window triggers a size negotiation and a new mapping. The Host compares pixels before copying changed frames into immutable snapshots shared by recording and preview. Report thumbnails and explicit single-image requests still support JPEG.

The endpoint paints application windows into a bitmap and publishes the composed image through shared memory. Do not copy pixels from a window device context with BitBlt. The hidden desktop trial included unrelated pixels at the window border. The endpoint still paints on the UI thread. The Host converts pixels to NV12 on the CPU and prefers hardware H.264 encoding. For a single accessible WinForms window, set `UNISON_VIDEO_CAPTURE=print` on a lab Host to test external PrintWindow. This synchronous API can block on an unresponsive window. It is experimental. Inaccessible handles and multiple windows use endpoint composition. No application mode captures the monitor.

To probe Windows Graphics Capture, compile `tests/VideoLab/WindowProbe.cpp` as described at the top of the file. Set `VIDEO_WGC_PROBE` to the full executable path and run VideoLab. Use `VIDEO_BACKGROUND=1` for background mode or omit it for headless. The probe checks changing GPU textures, without encoding or saving images. The Host launches the probe on the sample's desktop. The probe verifies window ownership before capture. The background sample produced 63 frames with 56 changes. On the hidden desktop the capture item reported 0×0. Supplying the actual 800×600 window bounds allowed frame-pool creation, but CreateCaptureSession failed with 0x8007139F. This does not establish a general Windows limitation. Keep GPU capture experimental pending hidden desktop, DPI, composition and encoder interoperability checks.

## Recording

Host protocol 5 requires matching driver and Host packages. By default the Server-launched runner opens a separate authenticated TLS connection to the Host for each track. The Host sends encoded H.264 frames and timing data. The runner writes fragmented MP4 progressively into the run results, so the Server can replay complete fragments during capture. No codec is needed on the Server. Standalone drivers with a connected Host write to their own results folder.

The Host keeps up to 16 MiB or 4096 unacknowledged frames per application, whichever comes first. On a media connection interruption, the receiver reconnects with the next complete frame number. This requires the original control session and runner to survive. A full queue stops recording and reports a problem. The Host never waits for a viewer to catch up. Final draining is limited by the session transfer timeout. Incomplete transfers are removed.

Never disables recording. Always retains the result. OnFailure streams during the test and deletes the file after a pass. Managed runs store retained video on the Server. Standalone drivers can still request Host retention.

Hosts advertising `SupportsAppVideo` use H.264 fragmented MP4 for standalone, managed and Host-retained recordings. The driver derives the maximum dimensions from the profile. The Host fits the first application frame without enlarging it, pads for encoder alignment and keeps that canvas throughout the recording. Later changes are fitted inside it.

Each changed frame produces a fragment with a decode timestamp and a sync-sample flag. The last sample's duration extends through idle time. A skippable MP4 box stores the Host UTC origin and decoder configuration for timeline replay. The Server indexes complete fragments incrementally, seeks back to an IDR for random access and adjusts timestamps to the run clock. Forward playback requests only the additional frames. The original MP4 can be downloaded after finalization. Editing or remuxing it may remove the timeline metadata.

Windows x64 Studio decodes live application video and recorded H.264 with FFmpeg D3D11VA. Rebuild UnisonDecoder.dll with the `decoder_advance` and `decoder_present` exports before publishing. The decoder keeps reference pictures on the GPU. For the last picture in each batch, the D3D11 video processor converts the visible NV12 region to a reusable shared BGRA texture. Avalonia imports it once per size and synchronizes access with a keyed mutex. The receiver waits for the compositor update before the next write. No decoded pixels cross into CPU memory on this path.

If CPU drawing is selected or the compositor lacks keyed D3D11 texture import, Studio reads the last picture back into a bitmap. H.264 decoding still requires hardware. The separate WebRTC remote desktop viewer uses the same shared texture path. Its cursor, status text and control outline render on an independent overlay. Input and cursor placement use the arranged video bounds so letterboxing and DPI scaling are accounted for. After a decoder reset Studio reimports the texture even if the resolution stays the same.

Browser Studio uses WebCodecs for the same two paths. It requires a secure context (HTTPS or localhost), H.264 support and OffscreenCanvas. Hardware acceleration is requested and the browser chooses the implementation. Remote deployments need a browser-trusted certificate and WebSocket forwarding for both the control route and `/video`. This receiver does not implement remote desktop.

## Watching a run in Studio

In Windows x64 desktop Studio, open an active run, select **Find running apps**, pick a Host-launched application, then select **Watch app**. Refresh the list if the test launches another application. **Stop watching**, switching runs, or leaving the Run page closes the viewer. The separate **Show remote desktops** option exposes the whole desktop and is never enabled by watching an app.

The Windows Host prepares a hardware encoder in the background when it launches an app or lists launched apps, even when recording is disabled. Windows Studio can prepare its shared GPU decoder when it finds a running app. To initialize the Windows driver, Studio decodes a small synthetic black frame locally and discards it without presentation. Preparation alone captures and sends no pictures. Each process keeps at most one idle codec for 60 seconds after its last use or preparation request. Watching immediately after launch or after idle expiry can still incur driver startup time.

For live-only viewing, the Server reuses the authenticated Host connection that verified the app. It releases unused connections when the ticket expires. A new stream starts with a fresh keyframe.

Update Studio, CLI and Server together for Server protocol 6. Host protocol remains 5. Rebuild test bundles with the updated driver to pick up live quality changes.

Studio redeems a single-use ticket valid for 15 seconds over a pinned TLS WebSocket. The Server checks the run reservation and closes the stream when the connection or reservation ends. Interactive remote desktop continues to use WebRTC.

- With **Always** or **OnFailure**, viewers share the index of the growing central MP4. The Server matches the Host certificate fingerprint, process ID and endpoint port. Joining adds no encoder or Host video connection.
- With **Never**, the first viewer starts a single Host stream. The Server shares a bounded group of H.264 pictures in memory and stops capture when the final viewer disconnects. No MP4 is written.
- Each viewer acknowledges one batch at a time. A slow viewer can resume at a recent keyframe without delaying recording or other viewers. The optional Server worker can produce reduced streams.

### Optional reduced previews

The optional worker runs on Windows x64. Studio shows **My preview** when the Server advertises an installed and enabled worker. Original is the default. Choose Original, 720p, 480p or Auto before opening the app. Stop watching and reopen to change the viewer setting.

Auto starts at the original quality. The Server times each video batch until the viewer acknowledges it after decoding and display. This includes network and client delays. Three consecutive responses of at least 220 ms lower the viewer one step, first to 720p and then 480p. Recovery requires at least 24 consecutive responses within 80 ms spanning eight seconds and at least 15 seconds since the last downgrade. The first batch after a switch and empty heartbeats do not count. A change rejoins the latest keyframe group on the same socket. It can replay some frames for the decoder. If the reduced stream fails or capacity is exhausted, Auto uses Original for the rest of that connection. Auto never changes Host capture or recording quality.

Selecting 720p or 480p in Studio sends an optional prewarm request for the live run. Opening the list or choosing Original sends none. The Server can prepare a shared GPU device before Watch app without reserving a slot or sending any pictures. Studio never waits for the hint to complete. If the device is cold, playback starts the worker on demand.

An unused speculative worker shuts down after 10 seconds or the configured idle period, whichever is shorter. Setting `videoIdleSeconds` to zero disables prewarming. Repeated hints leave the deadline unchanged. Changing back to Original lets the shared worker expire normally so that other viewers can still use it.

Each application and requested height consumes one slot, shared by its viewers. Each slot has a decoder and, when scaling, a hardware encoder. The worker processes transactions serially. NVENC slots share the D3D11 device. Media Foundation slots use independent hardware transforms. The worker fits the original inside 1280 × 720 or 854 × 480 with even dimensions. Smaller pictures pass through unchanged after decoding. The 900 and 400 kbps targets assume 12 fps. Actual rates depend on the source cadence. A reduced preview can still cost more than an already efficient original.

The last viewer leaving frees that slot. The idle timeout keeps the device available between views. When all slots are occupied, GPU startup fails or a worker exits, affected viewers can choose Original or reopen a reduced view. The next request can start a replacement worker. An encoder failure can affect other reduced views in that process. The worker never writes to the original recording.

Build from the checkout root in WSL with the [transcoding lab prerequisites](video-distribution.md#minimal-windows-worker-comparison) and the source archive produced by the Studio decoder build. Use a fresh directory.

```sh
bash build/Build-VideoWorker.sh "$(mktemp -d)"
```

For Media Foundation, also run `./build/Build-WorkerEncoder.ps1` from the checkout root in Windows PowerShell with Visual Studio x64 C++ tools. This compiles the Host hardware encoder into a standalone DLL in the worker folder without bundling WebRTC. The default worker tries NVIDIA NVENC first and uses this DLL if the device or encoder cannot open. On Intel or AMD machines the DLL and a compatible hardware H.264 transform are required. No software encoder is enabled.

On Windows, build or publish the Server with `-p:IncludeVideoWorker=true`. Alternatively copy the contents of `artifacts/video-worker` into a trusted `video-worker` directory beside the running Server executable. Keep the notices and corresponding source with any distribution. Set these fields in the existing Server configuration and restart.

```json
{
  "videoSessions": 3,
  "videoIdleSeconds": 30
}
```

Leave `videoAdapter` empty for automatic selection. Set it to the string `"00000000"` to select the system hardware Media Foundation encoder, or use eight hexadecimal digits for a specific GPU. For example, `"80867D51"` combines PCI vendor 8086 with device 7D51. The selection applies to the Server worker only. These options require a Server restart.

The session count is limited to 0–8 and the idle period to 0–600 seconds. A positive session count advertises an installed executable. Hardware availability is checked at first use. Begin with a low limit and measure under load.

To exercise the worker, build VideoLab with the same MSBuild flag, set `VIDEO_HOST` to the video-enabled Host, and run the [distribution lab](video-distribution.md#production-path-check) with `VIDEO_TRANSCODE=1`. Repeat with `VIDEO_PREVIEW_ONLY=1`. The lab kills its own worker, checks that the original continues, requests a replacement and verifies idle shutdown.

### Changing the original quality

A tester can choose a profile under **Live application** and select **Apply to run**, or use `unison video-quality RUN_ID compact`. The selection affects all application streams and future launches in the run. Viewer bandwidth never changes the original automatically.

The Server atomically replaces the run's video settings file. Active captures check it every 150 ms. A change reopens the Host encoder, so there can be a short gap while it starts. Viewers keep their WebSocket. Each recorded part has an independent MP4 header, start time and recording entry. History lists these parts separately. OnFailure applies to all of them.

## Building the Studio receiver

Windows x64 Studio uses libdatachannel and a minimal dynamically linked FFmpeg H.264 decoder. The decoder requires D3D11 hardware frames. The Host still uses Media Foundation for encoding. Studio does not load the Host codec DLL.

From the checkout in Ubuntu or WSL with GCC, make, NASM, curl, xz, and the x86_64-w64-mingw32 MinGW toolchain installed, run `bash build/Build-StudioVideo.sh`. The script verifies the FFmpeg source archive, builds the Windows DLLs and stages them under `artifacts/studio-video`. Build or publish Studio on Windows afterward. Rebuild the decoder when changing its C bridge. The default script builds in a fresh directory. Set `UNISON_FFMPEG_WORK` only to reuse a trusted local build of this same configuration.

A Windows x64 video-enabled publish requires the staged files. Debug builds without them omit live viewing. The decoder uses a fixed C interface for NativeAOT and accepts one complete H.264 access unit per call. CPU-visible NV12 output goes directly into Studio's pinned frame buffer. When D3D11 cannot decode the stream, Studio reports a playback error and recording continues independently.

For distribution, keep the FFmpeg and MinGW notices in the publish directory. Make the matching `artifacts/ffmpeg-8.0.1.tar.xz` source archive and build instructions available alongside the installer. Check the FFmpeg release and redistribution requirements before distributing outside the project.

## Resolution

Application capture uses the bounds of the application and its windows. Monitor capture uses the selected monitor. Neither path enlarges source pixels for transmission or storage.

- The MP4 track keeps the first fitted size. Later changes are centered and letterboxed, including a popup that expands the captured area. H.264 requires even dimensions and a minimum canvas of 160 × 96. Extra pixels are padding.
- Application profiles top out at Detailed, with a 1920 × 1080 limit. A new profile starts a new canvas fitted to the application. This limit also applies to custom recording targets.
- Desktop Auto mode uses the visible panel in physical pixels and adjusts the ceiling using WebRTC bitrate feedback. Native and the fixed presets bypass that adaptation. The Host preserves the original monitor dimensions for input mapping.

## Build and verify

Run from the root with PowerShell 7, .NET 10, Visual Studio x64 C++ tools, a Windows SDK and the NativeAOT toolchain. The Windows build downloads the pinned Windows x64 libdatachannel 0.25.0 archive and verifies SHA-256. For offline use run `./build/Build-HostVideo.ps1 -Archive <zip>` before packaging. Use `-p:HostVideo=false` for a Windows publish without the video engine.

```powershell
dotnet run --project build/Package -c Release -- --avalonia-host
dotnet build samples/AutomationSample -c Debug -f net10.0-windows
dotnet build tests/VideoLab -c Release
dotnet tests/VideoLab/bin/Release/net10.0-windows/VideoLab.dll
```

VideoLab verifies that Velopack embeds the full release package and checks its application files against staging. It runs the extracted executable on a temporary port, launches AutomationSample on a hidden desktop, checks run authorization and decodes a live frame through the Server. For two viewers, recording and replay, run the [distribution lab](video-distribution.md#production-path-check). This check leaves the installed Host alone. It does not exercise installation, shortcuts, upgrades or uninstall on a fresh Windows system.

The package includes the x64 Visual C++ runtime DLLs, the libdatachannel license and source pointer. Windows Media Foundation must be available. Review signing and third-party notices before external distribution.

## Host contract

Use `StartAppStreamAsync` for managed application media. Each track has an authenticated binary connection and an independent control session. Call `StopAppRecordingAsync` to drain a recording and `ReleaseAppRecordingAsync` to release the track. The standalone driver can use `StartAppMp4Async` to retain a file on a Host. Studio only uses WebRTC for desktop viewing and control.

## Performance and stability checks

Use a fresh shell with the Release lab built as above. Set `VIDEO_HOST` to an absolute Windows x64 Host executable to bypass installer extraction. Run each mode separately. The desktop checks capture the real monitor locally and discard decoded images. Clear any ICE server settings for local-only tests.

| Environment | Measurement |
|---|---|
| `VIDEO_DESKTOP=benchmark`, `VIDEO_CYCLES=18` | Reconnect, wait for the first decoded frame, resize between 720p and Native, close and sample Host resources. Use a display larger than 720p. |
| `VIDEO_DESKTOP=resources` | Repeatedly create and dispose capture, hardware codec and WebRTC objects in the lab process. The warm run keeps Media Foundation active between encoder instances. The lab flags a gain of at least 30 handles from cycle 5 to 20 in either encoder check. |

### Windows x64 baseline, 26 December 2026

One local NativeAOT Host, Release lab, headless WinForms sample. Network figures below come from one run per profile with two viewers and recording. The simulated link affects one viewer. Recovery measures one explicit request per run. Receive-to-bitmap includes local queueing and decode only. CPU refers to the Host process, averaged in logical cores.

| Profile | Sender RTP Mbps | Recovery ms | Receive-to-bitmap p95 ms | Host cores | Peak working set MiB |
|---|---:|---:|---:|---:|---:|
| LAN | 0.306 | 108 | 23.8 | 0.30 | 238 |
| VPN | 0.282 | 142 | 21.8 | 0.26 | 232 |
| Poor | 0.278 | 170 | 27.0 | 0.29 | 239 |
| Limited | 0.261 | 186 | 22.4 | 0.25 | 237 |
| Congested | 0.251 | 856 | 20.9 | 0.34 | 239 |

After the WinForms message pump change, the median of six typing calls with two viewers and recording fell from 8,331 ms to 254 ms. Two further 30-call runs measured medians of 295 ms and 641 ms. The slowest action across those runs took 1,948 ms. The application still incurs capture overhead on the UI thread.

All 18 local desktop cycles completed on a 2560 × 1600 source. Median first frame took 711 ms and median resize took 609 ms. Private memory settled to 102 MiB after eight seconds. Host handles rose from 690 after the first cycle to 836 after the last. A separate native probe reproduced about three additional handles per hardware transform activation before encoding. Explicit stream shutdown did not eliminate that growth. Repeat on other GPU drivers before drawing conclusions about its cause or long-running deployments.

### Follow-up on encoder lifetime and capture cost

The test machine exposed two hardware registrations of the same Intel Quick Sync H.264 transform. Only the PCI-instance registration accumulated handles in an isolated activation loop. The Host prefers the unbound registration when the transform IDs match. Devices with a single registration keep their existing hardware selection.

Two 30-action runs on the same Windows x64 machine with two live viewers and a 12 fps recording measured median typing times of 133 ms and 170 ms after sharing the source image. The slowest calls were 307 ms and 282 ms. The two previous 30-action runs measured medians of 295 ms and 641 ms. These are local observations with variable machine load. Each follow-up run also checked an active viewer during recording shutdown, backward seeking, and MP4 finalization.

In the repeat check the isolated encoder stayed at 646 handles over 20 cycles. With Media Foundation already running the count went from 748 to 747. Over 18 desktop reconnects the Host warmed up from 692 handles to 729 at cycle 8 and ended at 729. Private memory settled to 102 MiB. Median first frame and resize measured 888 ms and 821 ms, respectively, compared with 711 ms and 609 ms in the original run. These figures do not establish a startup performance improvement.

The Host starts the first MP4 write asynchronously so it can sample another change during hardware initialization. It waits for the first write before submitting the next changed frame or finalizing. This bounds the number of outstanding writes and preserves sample order.

### Two-machine Windows checks

The WebRTC probe sent 90 synthetic 640 × 480 frames at 15 fps each way between a dual-GPU laptop and an RTX 3070 desktop. The final direct and forced TURN runs each decoded all 90 frames in both directions. The relay ran on the laptop, bound to its Tailscale address. Both machines were on the same LAN. Public internet traversal, mobile receivers and a third-party relay remain untested. The probe used the Host encoder, VideoPeer and Studio decoder bridge with SSH signaling. It did not exercise Server authorization or capture either desktop.

The laptop's Intel Arc Pro 140T Media Foundation encoder worked. The NVIDIA RTX 500 Ada encoder failed activation with 0x8000FFFF. The desktop RTX 3070 encoder worked. A separate FFmpeg D3D11VA check decoded 60 frames on each laptop GPU. Studio uses the default D3D11 adapter. The Host tries another hardware transform if activation or format negotiation fails.

### Effect on the application under test

The retired direct-viewer benchmark measured 30 typing actions per mode. CPU totals per action include the 130 ms interval between actions. The sample app still paints its windows on the UI thread. The Host now allows time between expensive captures, so actual sampling can be below the configured maximum.

A local NativeAOT run measured 20.5 ms median with video off, 49.6 ms with one viewer, 67.7 ms with two viewers and recording, and 55.3 ms recording alone. Recording alone used 100.5 ms of app CPU and 19.8 ms of Host CPU per action. The no-video baseline used 34.9 ms and 1.0 ms respectively. Timing varies with machine load. Keep recording off and close live viewers for tests that measure application responsiveness.
