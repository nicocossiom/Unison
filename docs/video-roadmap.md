# Video roadmap

Decisions and validation plan for managed runs, starting from develop 86a6720. Keep manual remote desktop separate from application capture. Never capture the monitor as a substitute for application windows.

1. Measure capture cost. Compare external Windows Graphics Capture, external PrintWindow and endpoint composition through shared memory. Test hidden desktops, background windows, dialogs, popups, overlays, resize and unrelated windows. Remove intermediate JPEG from managed video. Retain small report screenshots.
2. Keep H.264 hardware encoding on the Host. Compare automatic and explicit GPU selection, including cross-adapter copies. The RTX 500 Ada lab probe needed the Optimus executable export. Evaluate an isolated native worker before changing process-wide GPU preferences.
3. Store recordings centrally on the Server. Send encoded frames and timestamps reliably, write fragmented MP4 progressively, bound temporary Host buffering and resume after interruptions. Retain per-launch Never, OnFailure and Always policies.
4. Keep WebRTC with optional TURN for interactive desktop use. Route all live application video through the Server over binary WebSockets. Evaluate optional shared transcoding for slow connections. Slow viewers must never stall recording.
5. Add native receivers for Linux, macOS, browser and mobile Studio clients.
6. Investigate Windows 7 capture, runtime dependencies and hardware encoding for the WinForms Host. Defer Linux and macOS hardware validation until machines are available.
7. Repeat responsiveness, CPU, GPU, memory, bandwidth, multi-viewer, outage, long-run and installation tests. Review independently before release.

Keep platform-specific capture behind interfaces. Separate capture, encoding, transport, recording and playback by responsibility. Introduce new projects or a worker only when measurements justify the boundary.

See [Host video](host-video.md) for the original Windows benchmark. Compare the same application and recording profile with video disabled, live only, recording only and recording with two viewers. Check actual changed frames, visual correctness and tail latency alongside medians.

## Phase 1 findings

Managed recording and live viewing now use per-observer shared memory on Windows. JPEG remains available for explicit single-frame requests and reports. The Host compares full-resolution pixels and owns scaling, NV12 conversion and hardware encoding. A changed image still costs a full-size memory copy and managed allocation. The sample app still paints on its UI thread.

The NativeAOT lab used the same updated sample endpoint with the previous JPEG Host and the shared-memory Host. Each measured 30 typing actions per mode. The comparison was repeated in reverse order. Background load varied, particularly in the first baseline.

| Median typing time (ms) | JPEG first | Shared second | Shared first | JPEG second |
|---|---:|---:|---:|---:|
| Video off | 48.1 | 17.7 | 20.1 | 22.7 |
| One viewer | 62.7 | 62.6 | 52.4 | 45.9 |
| Two viewers and recording | 82.0 | 68.2 | 71.9 | 52.9 |
| Recording alone | 85.7 | 68.9 | 79.8 | 70.1 |

No consistent latency improvement was established. Both pipelines passed live playback, resizing, replay and viewer disconnect checks. The external PrintWindow trial produced a correct sample image on the interactive desktop but required endpoint capture for hidden windows. The GPU probe verified changing background textures only. Neither external method is ready as the default. Next investigate reducing UI-thread repaint work, full-frame copies and allocation pressure before increasing frame rates.

### Hidden desktop follow-up

Launching the GPU probe on the same desktop verified the sample HWND and process ID in both modes. On this machine Windows Graphics Capture failed at CreateCaptureSession on the hidden desktop even with corrected frame dimensions. See [the reproduction steps](host-video.md#application-capture).

The single-window WinForms experiment painted directly into shared memory. This removed one endpoint bitmap and a full-frame copy per capture. The Host still copies changed frames so a later capture cannot overwrite an image in use. Multiple windows continue through the compositor. The application still handles PrintWindow on its UI thread.

These historical results used the retired direct application viewer. Use the [distribution lab](video-distribution.md#production-path-check) for the current Server path.

Headless WinForms sample, 30 typing actions per mode, same NativeAOT Host. Columns follow execution order.

| Median typing time (ms) | Bitmap | Direct DIB | Direct DIB | Bitmap |
|---|---:|---:|---:|---:|
| Video off | 45.3 | 36.9 | 33.1 | 28.1 |
| One viewer | 62.8 | 58.1 | 49.2 | 46.0 |
| Two viewers and recording | 58.4 | 89.0 | 66.0 | 66.9 |
| Recording alone | 71.9 | 80.1 | 63.8 | 78.0 |

The first decoded frames of the first bitmap and direct recordings matched pixel for pixel. Recording-only app CPU time per action including delay was 109.4, 101.0, 101.0 and 91.7 ms respectively. The results show no consistent latency or CPU improvement. We removed the direct DIB optimization because the extra native code did not deliver a measurable benefit.

A separate helper launched on the hidden desktop verified the sample window owner and received changing images with both PrintWindow and GetWindowDC plus BitBlt. The latter included unrelated desktop content around the window. Reject that approach even when the window appears unobstructed. External PrintWindow still asks the application to repaint.

Keep endpoint composition and shared memory for managed video. Require application-only pixels, correct dialogs and overlapping windows, and a repeatable reduction in application overhead before replacing it.

## Phase 2 findings

The Windows x64 Host now supports [explicit GPU selection](host-video.md#hardware-encoder-selection). On the hybrid laptop the Intel Arc Pro 140T and NVIDIA RTX 500 Ada both produced live video and playable recordings. The NVIDIA worker adds 123,392 bytes to this Host build and no new runtime package. Its working memory is additional to the Host's memory. Keep automatic selection as the default.

The current capture path produces CPU-resident NV12. There is no direct cross-adapter texture copy. Revisit that cost if capture ever produces GPU textures. The worker adds a shared-memory copy in each direction. Run VideoLab with `--encoder` to time the synchronous encode call including these copies, with ten warm-up frames and 120 measured synthetic 720p frames. This test excludes UI capture and does not predict application responsiveness.

Measured in forward and reverse order without a concurrent build on the hybrid laptop. Times include Media Foundation event polling and scheduling, so these are call durations rather than pure hardware timings.

| Host selection | Median ms, runs 1 / 2 | p95 ms, runs 1 / 2 | Open ms, runs 1 / 2 |
|---|---:|---:|---:|
| Auto | 15.48 / 15.49 | 16.05 / 16.10 | 1639 / 1527 |
| Intel | 15.47 / 15.46 | 16.06 / 16.06 | 1928 / 1337 |
| NVIDIA worker | 15.40 / 15.55 | 16.12 / 16.11 | 1685 / 1338 |

All three settings passed the headless VideoLab two-viewer, resize, disconnect and replay scenario with both Release and NativeAOT Hosts. Selecting the absent 10de:ffff returned DXGI_ERROR_NOT_FOUND. These results establish that the isolated worker enables this NVIDIA adapter. They do not establish that moving encoding off the application's GPU speeds up tests.

## Phase 3 findings

The runner that the Server starts writes fragmented MP4 into the run folder as frames arrive. This keeps encoding on the Host and reuses the Server's existing replay, access checks and download paths. A dedicated binary TLS connection carries the frames independently of JSON-RPC and WebRTC. The results folder is the default destination. Explicit persistent Host retention remains available.

The interruption test breaks the stream inside the second frame of a batch. Reconnecting with the next frame number produces the same MP4 bytes as an uninterrupted recording. Recovery covers media connection loss while the control session survives. Process restarts and outages beyond the bounded backlog require separate work. See [recording behavior](host-video.md#recording).

## Phase 4 findings

See the [distribution lab](video-distribution.md) for measurements and reproduction steps. Both relays kept Host payload constant with four viewers. Studio uses binary WebSockets via the Server for all managed application viewing. Interactive desktop control keeps WebRTC. See [routing and flow control](host-video.md#watching-a-run-in-studio).

### Shared application streams and live quality

A managed run has one operator-controlled quality setting for application video. Recording and on-demand preview use the same hardware encoder settings. Changing the original starts a new independently playable segment and leaves viewers connected.

The [Windows worker](host-video.md#optional-reduced-previews) supports shared 480p and 720p streams, per-viewer Auto selection, and hardware encoding through NVIDIA NVENC or Media Foundation. See the [distribution lab](video-distribution.md) for measurements and test procedures.

Remaining validation includes AMD hardware, longer runs, congested WANs and multiple independent applications. Linux Server transcoding remains separate work. The original video route needs no transcoder.

## Phase 5 — Studio receivers

Live application viewing and timeline replay share an asynchronous decoder interface. Windows x64 Studio presents live application video, replay and interactive remote desktop through shared D3D11 textures on compatible compositors. The browser WebCodecs prototype passed a loopback test with the Server. See [receiver checks](video-distribution.md#studio-receiver-checks). Studio now includes [application video receivers](video-distribution.md#platform-receivers) for Linux, macOS, Android and iOS. Device playback and deployed browser validation remain open. Interactive remote desktop still requires Windows x64 Studio.

## Phase 6 findings

The [Framework Host](host-video.md#winforms-host-on-net-framework-48) now shares application capture, NV12 conversion, hardware encoding, the recording queue and fragmented MP4 writing. Its encoder uses [MFTEnumEx](https://learn.microsoft.com/en-us/windows/win32/api/mfapi/nf-mfapi-mftenumex) with the hardware flag and the standard callback queue. The x64 Release DLL with software fallback measured 139,776 bytes with MSVC 14.44. The PE operating system and subsystem versions were 6.01. Import inspection found only MFPlat, ole32 and kernel32, with no MFTEnum2 import.

On Windows 11 Enterprise the Framework probe rejected a missing DLL and accepted the local hardware encoder. FFprobe read 32 of 32 synthetic 640 × 480 H.264 frames over 2.133 seconds. The focused run passed 58 tests, including headless Framework and modern WinForms samples, live frames without a file, streamed and retained MP4, two-app isolation, reconnect and timeline tests. Live testing covered the Host to RecordingReceiver path used by the Server. It did not exercise a Studio viewer.

To repeat on a development machine, set `UNISON_TEST_HOST=framework-video` so missing video support fails the stream tests. Build the Release tests and Framework Host with video enabled, then run

```powershell
dotnet test tests/Unison.Tests -c Release --no-build --filter "FullyQualifiedName~Live_only_stream|FullyQualifiedName~Failure_keeps_two_separate_headless|FullyQualifiedName~Standalone_recording|FullyQualifiedName~Headless_apps_on_host|FullyQualifiedName~Persistent_host_can_replay|FullyQualifiedName~VideoEngineTests|FullyQualifiedName~TimelineTests"
```

### Windows 7 SP1 x64 Hyper-V check

The isolated guest ran build 7601 and .NET Framework 4.8 (release 528049). The hardware probe returned MF_E_TOPO_CODEC_NOT_FOUND. The built-in Microsoft software H.264 encoder accepted NV12 but returned E_NOTIMPL on the forced-keyframe request. Restarting that encoder at the keyframe boundary passed the probe. A synthetic 640 × 480 run produced both a local MP4 and queued application video. FFmpeg decoded all 32 frames of the guest MP4 without errors. FFprobe reported 2.133 seconds at 15 fps with keyframes at 0, 1 and 2 seconds. This test covered encoder output and queue writes. On the Windows 11 laptop both probes succeeded and automatic selection chose hardware.

A subsequent [distribution lab](video-distribution.md) run launched the headless net48 sample on that Windows 7 VM over an isolated Hyper-V internal switch. The guest Host logged software H.264. The Windows 11 machine ran the Server and two authenticated WebSocket viewers using Studio’s decoder. The test seeded the run reservation and exercised decoding without the Studio UI. Late join, a blocked viewer, disconnect and a quality change passed. A live-only run decoded 30 batches and retained no files. The first recording run retained 928 × 688 and 244 × 180 segments. FFmpeg decoded all 33 and 9 frames with source timestamps preserved. A repeat decoded 33 live batches and Studio’s replay decoder read the final picture in each of the two finalized segments (28 and 8 frames). Physical GPU encoding under Windows 7 remains unverified.

On a physical Windows 7 SP1 x64 machine deploy only the Framework Host and net48 sample. Use a separate supported machine for the Server, driver and Studio. Check installation and authenticated connection, driver enumeration, first and forced keyframes, resizing and sustained encoding. Compare hidden and obscured windows, menus and dialogs against application screenshots. Verify unrelated windows never appear. Exercise live-only, recording-only and two viewers during recording, disconnect and replay, and confirm missing hardware selects software and missing media components leave automation usable. Record GPU and driver versions, CPU, memory, frame latency and failures before marking Windows 7 supported.
