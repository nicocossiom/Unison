# Phase 4 video distribution lab

Run `pwsh -File tests/VideoLab/Benchmark-Distribution.ps1` on Windows with uv, Python 3.13 and FFmpeg on PATH. It stages the tools under `artifacts/distribution`, verifies the MediaMTX archive and creates a short-lived loopback certificate. The ports are TCP 18889 and 18891 and UDP 18189. No service is installed. The Python dependencies and router are lab-only.

The source is 120 pre-encoded H.264 frames at 1280 × 720 and 15 fps. Each run warms the connections with 15 frames. The harness changes the order of the three routes on the second pass.

- Direct uses one aiortc WebRTC connection per viewer.
- Router uses one WebRTC publisher via WHIP into MediaMTX 1.23.0, with a separate WebRTC subscription via WHEP for each viewer. This measures single-stream forwarding without transcoding. It does not evaluate LiveKit, simulcast or layer selection.
- WSS sends one binary WebSocket message per frame over TLS to a separate Python relay with a bounded queue per viewer. A production relay could reuse the Phase 3 feed instead of uploading again.

Latency runs from frame submission to receipt of the complete coded picture, before jitter buffering and decoding. The receiver verifies the H.264 slice payloads against the source. It excludes connection setup, rendering and encoding. The CPU metric for clients combines publisher and subscribers in one process. CPU percentages use one logical core as 100%. Memory is end-of-run working set. Host payload is source bytes multiplied by outgoing copies, excluding headers, control traffic, retransmissions and any separate recording upload.

After the main benchmark, run the following in `artifacts/distribution` with the same source file.

```powershell
env/Scripts/python.exe ../../tests/VideoLab/distribution.py limited
```

This second experiment schedules each outgoing copy through a simulated FIFO at 3 Mbps. It preserves all frames and includes the resulting wait in latency. It does not model loss, retransmissions, adaptive bitrate or frame dropping. It demonstrates the bandwidth needed to sustain the same quality. The real Host can lower quality instead of accumulating delay.

## Windows loopback results

Every viewer received 120 matching pictures in every measured pass. Values separated by a slash show the forward and reverse passes. Mbps uses the eight-second source duration.

| Route | Viewers | Median ms | p95 ms | Host Mbps | Peers CPU % | Relay CPU % | Relay MiB |
|---|---:|---:|---:|---:|---:|---:|---:|
| Direct | 1 | 1.19 / 1.25 | 3.02 / 2.93 | 1.42 | 2.5 / 2.7 | — | — |
| WSS | 1 | 0.96 / 0.92 | 1.51 / 1.35 | 1.42 | 0.6 / 1.0 | 1.0 / 0.6 | 43.5 / 43.4 |
| MediaMTX | 1 | 1.43 / 1.47 | 2.97 / 2.73 | 1.42 | 1.5 / 2.3 | 1.3 / 2.5 | 48.8 / 48.7 |
| Direct | 4 | 3.72 / 3.22 | 10.05 / 8.47 | 5.70 | 6.5 / 7.4 | — | — |
| WSS | 4 | 1.29 / 1.22 | 1.88 / 2.08 | 1.42 | 0.6 / 2.1 | 1.3 / 1.9 | 44.9 / 45.1 |
| MediaMTX | 4 | 2.04 / 2.45 | 4.75 / 9.07 | 1.42 | 4.8 / 5.2 | 3.6 / 4.4 | 58.2 / 58.6 |

In the four-viewer FIFO experiment the 95th percentile reached 6949 ms direct, 88.55 ms over WSS and 92.51 ms via MediaMTX. The direct feed exceeded the simulated upload budget. This is a fixed-rate capacity result. Production adaptive WebRTC could reduce bitrate, resolution or frame rate.

MediaMTX added a 56.4 MiB Windows executable in the lab. Direct streaming already ships. A WebSocket relay could use the Server's .NET stack. Its incremental deployment size and resource use require a production prototype. The Python process measurements cannot predict libdatachannel or .NET performance.

## Production path check

For a remote Host, set `VIDEO_DISTRIBUTION=1`, `VIDEO_ADDRESS` to the Host address and port, `VIDEO_KEY` to its connection key and `VIDEO_PIN` to its certificate fingerprint. Configure the Host with a `sample` application. The lab uses the running Host and leaves it running. Set `VIDEO_SAVE` to a fresh directory to keep the MP4 segments after the test. The lab decodes the final picture of each retained segment. Repeat with `VIDEO_PREVIEW_ONLY=1` to check live viewing without retention.

Run the Release VideoLab on Windows x64 with `VIDEO_HOST` set to the built Avalonia Host executable and `VIDEO_DISTRIBUTION=1`. Build the sample, native payloads and lab as described in [Host video](host-video.md). The lab seeds the scheduler reservation, then uses a real headless application, Host, recording transfer, Server, two separate authenticated clients and Studio hardware decoders.

On this laptop the first viewer decoded 23 batches while the file grew to 26 pictures. The second viewer joined late, withheld acknowledgment during 16 edits, resumed decoding and disconnected. The first viewer and recording continued. Wrong-process selection and replaying a spent ticket were rejected.

Median local picture age after decoding was 55 ms and p95 was 103 ms after replacing the Host's 100 ms empty-queue delay with a frame signal. The preceding run measured 101 ms and 143 ms respectively. These short samples exclude the first batch and use recording timestamps on the same machine. They include transfer, MP4 writing, reading, WebSocket delivery and hardware decoding. They do not measure display presentation. They are separate from the transport-only experiment above.

The distribution lab also changes the original quality during the stall and checks the resulting segments. Set `VIDEO_PREVIEW_ONLY=1` for an in-memory preview with no recording or `VIDEO_ON_FAILURE=1` to verify removal of both segments after success. Leave both unset for Always. Real WAN loss and cross-platform clients remain unverified.

## Original quality changes and transcoding trial

In the Windows x64 headless two-viewer test the first decoded image was 928 pixels wide. Requesting `8,320,65` produced a 244-pixel-wide picture after fitting the app to the height limit. The first viewer saw the new size after 1.78 seconds with Always, 1.66 seconds with Never and 4.04 seconds with OnFailure. These are individual runs during a build, including encoder startup. The second viewer withheld acknowledgements across the change. Both resumed without reconnecting. Always kept two MP4s, Never created none, and OnFailure removed both on success.

An offline smoke test used an existing 800 × 608 VideoLab recording of a changing application. Five passes produced 150 pictures with each encoder. The FFmpeg processes used software decoding and scaling for the lower resolution, followed by hardware encoding. The baseline copied the compressed stream.

| Mode | Output | H.264 payload (KiB) | Peak commit (KiB) |
| --- | --- | ---: | ---: |
| Copy | 800 × 608 | 2293 | 29676 |
| Intel Quick Sync | 512 × 390 | 533 | 248336 |
| NVIDIA NVENC | 512 × 390 | 545 | 267424 |

Reproduce with a local FFmpeg installation and a test recording. Substitute `h264_nvenc` for `h264_qsv` for NVIDIA, or replace the filter and encoder options with `-c:v copy` for the baseline.

```sh
ffmpeg -benchmark -stream_loop 4 -i sample.mp4 -an -fps_mode passthrough -vf scale=512:-2,format=nv12 -c:v h264_qsv -bf 0 -g 12 -b:v 350k -maxrate 450k -bufsize 350k -f h264 trial.h264
ffprobe -v error -count_frames -show_entries stream=codec_name,width,height,nb_read_frames -of compact trial.h264
```

This sparse source averaged 2.41 frames per second. Payload size depends on content and motion. The process memory includes FFmpeg and device initialization. These measurements do not establish live latency, quality, or incremental cost per additional stream. FFmpeg was installed separately for this experiment. No transcoder ships with the Server.

## Paced transcoding trial

Run `python tests/VideoLab/transcoding.py sample.mp4` with a completed 800 × 608 VideoLab recording and FFmpeg on PATH. Use `--modes nvidia --parallel 3` for concurrent workers. Use `--help` for the additional experimental paths. The test target is fixed at 512 × 390 for this sample. Production should fit the source without upscaling.

The lab sends a fragmented MP4 over stdin, holds the first and last frames for one second each and feeds intermediate changes about 83 ms apart. FFmpeg framecrc reports encoded packet sizes and delivery times. The measurements include pipe and process overhead. They exclude viewer delivery and decoding. Input timestamps remain those of the original sparse clip. The bytes are useful for comparing this clip, not for estimating a sustained live bitrate. Preview-only runs currently deliver Annex B and would need a packet-aware input adapter. This lab uses MP4 fragments to provide explicit frame boundaries.

Windows x64, FFmpeg 9.1 shared build, 30 pictures. Representative single trials after exercising the GPU paths. First output includes startup. Median excludes the first picture.

| Path | First output (ms) | Median (ms) | Bytes | Peak commit MiB | Pictures held until EOF |
|---|---:|---:|---:|---:|---:|
| FFmpeg copy | 78 | 0.2 | 469338 | 26.9 | 0 |
| CPU decode and scale, Intel QSV encode | 1848 | 4.0 | 115479 | 215.1 | 0 |
| CPU decode and scale, NVIDIA NVENC | 266 | 2.3 | 115019 | 227.9 | 0 |
| CUDA decode and scale, NVENC | 349 | 2.0 | 109356 | 254.1 | 0 |
| CPU decode and scale, Media Foundation | 1448 | 257.7 | 147509 | 118.3 | 3 |
| CUVID decoder resize, NVENC | 1520 | 336.8 | 110715 | 248.1 | 4 |

The first CUDA scaling trial took 11.6 seconds to deliver a picture and peaked at 426.5 MiB. Subsequent runs were faster. Three concurrent NVENC processes using CPU scaling each peaked at 226–229 MiB and delivered the first packet in 649–651 ms. The Windows FFmpeg benchmark reports peak committed bytes under the label maxrss. This differs from resident RAM and excludes dedicated GPU memory. The Intel GPU decode path failed MFX session creation. Direct3D scaling and QSV upload failed texture allocation on this setup. These results concern specific FFmpeg settings. The existing Host encoder uses a different implementation. Linux VA-API is included as an untested lab profile.

Keep Server passthrough as the default. Prototype an optional worker with a configured FFmpeg executable. Start with one shared reduced stream per application and source generation, joining on a keyframe. Start only under sustained viewer pressure or an explicit viewer request. Bound concurrent workers and queue size. Retire unused workers after a short grace period. A slow or failed worker must never delay the original stream or the recording. Restart at a new keyframe after an operator changes the original. Verify text legibility, time to first picture, idle delivery, actual wire bytes, and source switching through Studio before enabling automatic selection.

## Minimal Windows worker comparison

Build from the checkout root with the Studio FFmpeg source archive in `artifacts`, a Linux MinGW x64 cross compiler, make, NASM, pkgconf and curl. Use a fresh build directory. The script verifies the two input archives. These are local research binaries.

```sh
bash tests/VideoLab/build-transcoder.sh "$(mktemp -d)"
```

On Windows with ffprobe on PATH, run `python -B tests/VideoLab/compare_workers.py sample.mp4`. Use the 800 × 608, 12 fps Unison clip with 30 changed pictures. The sample-specific aspect ratio, nominal rate and target size are fixed in the lab. Hardware is the laptop RTX 500 Ada. Both paths use FFmpeg 8.0.1, CPU H.264 decoding and scaling to 512 × 390 NV12, and low-delay NVENC at a target of 350 kbps. The library takes framed Annex B packets. The CLI demuxes MP4. No Server or network is involved.

Windows reports the peak working set (resident pages, including shared pages) separately from peak private commit (memory Windows has promised the process). Neither measures dedicated GPU memory. The three-process figures sum separate peaks and approximate capacity, not simultaneous physical RAM. Single-process measurements below are actual process peaks.

| Three independent codec sessions | Peak work set MiB | Peak commit MiB |
|---|---:|---:|
| Three CLI processes, default | 470.0 | 674.7 |
| Three CLI processes, explicit NVIDIA D3D11 | 269.8 | 375.1 |
| One fixed CLI group, default | 390.6 | 611.3 |
| One fixed CLI group, shared CUDA | 216.7 | 304.2 |
| One fixed CLI group, shared D3D11 | 150.3 | 198.5 |
| Same D3D11 group, one filter and encoder thread per stream | 132.3 | 180.4 |
| Library worker, separate contexts | 349.8 | 567.3 |
| Library worker, shared CUDA | 174.2 | 263.1 |
| Library worker, shared D3D11 | 101.4 | 150.9 |

The library worker's shared D3D11 case used 117.4 MiB commit and 77.9 MiB working set with one session. Adding two sessions cost about 17 MiB commit each on this clip. The corresponding CUDA figures were 220.2 and 149.3 MiB for one. The separate-process CLI trials ran concurrently. The fixed groups read three copies of the clip from disk without pacing. They checked each of 90 packet checksums against the library output. These file-fed groups measure memory only. They assume all inputs are known at startup.

The paced worker repeats each input across independent decoders, scalers and encoders sequentially. The first stream was decoded by ffprobe and matched byte for byte across worker modes. All produced 114281 bytes per stream. No final pictures waited for EOF. Three-session median time per batch was 6.9 ms on D3D11 and 7.2 ms on CUDA. First output took 1.55 s and 0.43 s respectively in that trial. An isolated D3D11 worker with only the measured files peaked at 150.2 MiB commit and took 4.85 s to start. Startup varies enough to warrant measuring warm reuse before deployment.

CLI and versioned DLLs totaled 3619163 bytes, 1446370 zipped. The worker, avcodec, avutil, swscale and winpthread totaled 2593385 bytes, 965344 zipped. These exclude installers, notices, source distribution and GPU drivers. The CLI build only includes the benchmark muxer. A real streaming executable would need an appropriate output format.

Prefer an optional worker per active GPU with shared devices and independently managed codec sessions for dynamic application lifetimes. Start only on demand and test a short warm idle timeout. A single fixed CLI group is a useful baseline but cannot add arbitrary new inputs to this running command. Test larger sources, session churn, concurrent independent clocks, GPU memory, failure containment and Linux hardware before product integration.

## Integrated Windows prototype

See [build and configuration](host-video.md#optional-reduced-previews). The integrated lab connected two 480p viewers to a Server with one available slot and watched the original separately. The second reduced viewer stalled and resumed. The first decoded a 646-pixel-wide preview, then a 244-pixel-wide picture after the original changed to a 320-pixel limit. Forcibly ending the Server worker interrupted the reduced preview. The original continued receiving edits. A new 720p request started a replacement, which exited after the configured two-second idle period. Always kept two segments and Never produced no files. Both scenarios ran with a real headless WinForms application.

Run `python -B tests/VideoLab/worker_smoke.py sample.mp4` from the checkout root with the worker built, ffprobe installed and an 800 × 608 Unison recording. The native test interleaves three slots. With the 30-picture sample both 480p outputs decoded at 630 × 480 and were byte-identical (127313 bytes each). The 720p slot sent the 800 × 608 input unchanged (469385 bytes). These are Annex B payload sizes for this sample, excluding transport. They do not measure text legibility or network adaptation.

### Four-viewer benchmark

Build the Windows x64 Release Avalonia Host, sample and optional video worker as above. From the repository root with FFmpeg and Python on PATH, use a unique label per run.

```powershell
$env:VIDEO_HOST = (Resolve-Path src/apps/Host/Avalonia/bin/Release/net10.0-windows/Unison.Host.Avalonia.exe).Path
$env:VIDEO_DISTRIBUTION = '1'
$env:VIDEO_BENCH = 'baseline'
dotnet build tests/VideoLab -c Release -p:IncludeVideoWorker=true
dotnet tests/VideoLab/bin/Release/net10.0-windows/VideoLab.dll
python -B tests/VideoLab/preview_quality.py $env:VIDEO_BENCH
Remove-Item Env:VIDEO_BENCH
```

VideoLab registers a synthetic run with the local Server and launches the real sample on a hidden desktop. It sets the original profile to 12 fps maximum, width limit 1920 and quality 90. Four authenticated loopback connections decode the 1600 × 900 original, 720p and two copies of a shared 480p preview in memory. The app receives 420 fixed-length field replacements and six tab round trips. Unchanged pictures can be skipped.

Startup includes ticket acquisition through first decode after connecting and creating the decoder. Steady-state latency measures the age of the newest capture in each batch at decode completion, excluding rendering. Bitrates count H.264 payload only. CPU and memory figures cover the worker process alone. The quality script matches capture timestamps and compares each preview with the bicubic downscale of the decoded original. Whole-frame SSIM can hide local errors in text. The lab retains streams and timestamps under artifacts for inspection.

Baseline on Windows x64 at 599b0e8 with this harness, one 66.2 s run with recording enabled. The worker averaged 0.028 CPU cores and peaked at 120 MiB resident. Private memory sampled at edits 0 and 400 was 176.5 and 177.5 MiB. The two 480p captures were byte-identical.

| Stream | First decode ms | Batches | Median ms | p95 ms | kbit/s | Matched frames | SSIM |
|---|---:|---:|---:|---:|---:|---:|---:|
| Original | 95 | 426 | 55.2 | 67.8 | 1835.7 | — | — |
| 720p | 928 | 425 | 72.7 | 95.2 | 214.6 | 435 | 0.99924 |
| 480p A | 96 | 425 | 72.7 | 94.1 | 108.3 | 430 | 0.99908 |
| 480p B | 70 | 425 | 73.1 | 94.2 | 108.3 | 430 | 0.99908 |

The first 720p connection started the worker. The 480p connections reused it. Startup measurements include different amounts of retained video and cannot isolate the cost of a particular resolution.

A repeat with the same binaries took 71.0 s. Median latency was 55.8 ms original, 75.8 ms at 720p and 74.9–75.4 ms at 480p. The corresponding p95 figures were 73.3, 103.5 and 97.7–98.0 ms. Cold 720p startup took 1162 ms. The worker averaged 0.035 cores with the same 120 MiB peak working set. Timing varies with UI and capture scheduling, so small differences between single runs are inconclusive.

### Shared recording reader and frame notifications

One Server reader follows each watched recording. On Windows the writer signals a local named event after flushing a batch. File notifications and periodic checks also handle other writers, missed notifications and segment changes. Original viewers and the two transcoders consume the same bounded group of pictures. Each reduced stream wakes all its viewers as soon as data arrives. A slow viewer can rejoin at a keyframe without delaying the others. The worker serializes synchronous pipe transactions with a 12-second watchdog.

Two optimized runs using the same workload took 73.3 and 78.3 s. Each cell below lists the first run followed by the repeat.

| Stream | First decode ms | Batches | Median ms | p95 ms | kbit/s | Matched frames | SSIM |
|---|---:|---:|---:|---:|---:|---:|---:|
| Original | 607 / 112 | 399 / 405 | 35.1 / 34.8 | 48.0 / 57.4 | 1545.9 / 1465.4 | — | — |
| 720p | 8081 / 998 | 399 / 405 | 44.0 / 43.5 | 59.8 / 67.6 | 184.9 / 176.3 | 406 / 413 | 0.99923 / 0.99924 |
| 480p A | 221 / 79 | 399 / 405 | 40.0 / 39.2 | 55.5 / 66.3 | 93.1 / 88.6 | 403 / 410 | 0.99907 / 0.99908 |
| 480p B | 636 / 74 | 400 / 405 | 40.0 / 39.4 | 56.7 / 64.6 | 93.2 / 88.6 | 403 / 410 | 0.99907 / 0.99908 |

The worker averaged 0.034 / 0.029 CPU cores and peaked at 121.7 / 120.3 MiB resident. The 8.1 s cold start coincided with other build activity and remains unexplained. Both runs reduced steady-state latency. Edit cadence and batch counts varied, so the lower measured payload rate does not establish a compression improvement. These runs do not measure WAN latency, display time or total Server CPU.

### Cold start investigation

For the isolated probe run `python -B tests/VideoLab/worker_startup.py artifacts/bench-before-0.h264 --runs 12` with an original stream from the four-viewer test. An empty slot release measures readiness after device creation. The first 720p encode includes decoder, scaler and NVENC startup. The next request repeats the same source keyframe. Releasing the slot and sending it again measures a new codec session with the existing device.

On the RTX 500 Ada laptop, median times in ms were 10.9 to spawn, another 701.2 to readiness, 43.8 for the first picture, 5.6 for the next and 17.2 for a new session. Median total through the first picture was 759.2 ms including the extra readiness exchange. Five runs spaced ten seconds apart had a median total of 776.6 ms. In a separate diagnostic build, timing the D3D11 device creation call directly gave a median 935 ms across eight launches. Keeping another process with an open device via `--hold-device` did not eliminate that cost. Timings vary with machine load.

For the integrated test use the four-viewer launch commands with `VIDEO_BENCH=startup` and skip the quality script. Each pair opens a fresh 720p viewer, releases its encoder, then opens another 720p viewer with the same worker PID. The lab waits for idle shutdown before the next pair. From ticket request to first decoded batch, the six cold times were 1414, 1416, 2106, 2531, 2426 and 2046 ms. Warm times were 118, 126, 217, 288, 290 and 432 ms. Medians were 2076 and 252.5 ms respectively. The earlier 8081 ms outlier remains unexplained. No timing includes display or initial control login.

The production Server already keeps the device for 30 seconds after the final session. Retain that policy. If reducing first-view latency further, test starting the worker when an authorized viewer requests a reduced-quality ticket, or earlier on an explicit Studio viewing action. Measure abandoned requests and idle memory before enabling speculative startup. Original-only viewing does not require the worker.

### Prewarming the Server worker

Set `VIDEO_BENCH=prewarm` in the four-viewer instructions and skip the quality script. This benchmark launches a fresh worker for every 720p connection, verifies the decoded height and process changes, and waits for idle shutdown. Five rounds rotate the order of the strategies. The measurements below used a direct lab hint under the worker gate. The current lab sends the production prewarm RPC and uses a five-second idle timeout to accommodate the three-second lead. Neither approach allocates an encoder or sends frames in advance.

| Process launch | Median wait (ms) | Min–max (ms) |
|---|---:|---:|
| On demand at the first picture | 1643 | 1057–2678 |
| Just after getting the ticket | 1752 | 1302–2888 |
| 500 ms before the request | 1556 | 604–1836 |
| 1500 ms before the request | 919 | 234–1311 |
| 3000 ms before the request | 357 | 236–456 |

Time starts at the ticket request and ends after decoding the first batch. This mode constructs the decoder after obtaining a ticket as Studio does. It excludes control login, advance preparation and rendering. The source was a recorded 1600 × 900 app on Windows loopback. Five samples per strategy give an indication of scale only. The 3 s lead reduced median visible wait by 78%. It moves work earlier and only helps if that lead occurs naturally.

Run `python -B tests/VideoLab/worker_startup.py --idle-cost` on a Windows machine with nvidia-smi and the target NVIDIA device at index 0. The probe alternates stopped and ready workers, sending just an empty release to confirm readiness. GPU readings are for the entire device.

The ready worker occupied about 58 MiB resident and 83–85 MiB private memory, with 7 MiB more GPU memory reported. These memory metrics overlap and should not be added. In the repeat, stopped GPU medians were 2.08, 2.07 and 2.10 W. Ready medians were 6.48 and 2.11 W. Other GPU activity and device wake-up make a steady power penalty uncertain.

Studio requests prewarming on explicit 480p or 720p selection for an active run. The actual lead depends on how soon the user clicks Watch app. For the cleanup check use `VIDEO_BENCH=abandon`. With a normal 30-second idle configuration this test checks that an inactive run and an original ticket do not launch anything, concurrent requests share one worker and a repeated hint five seconds later does not postpone the ten-second speculative shutdown.

### Viewer shutdown during a resolution change

The Windows lab reported an access violation in `decoder_read` during the live-only distribution test. The failing callback decoded the original stream. A slow viewer can miss the Server acknowledgement deadline while another viewer is still decoding. Previously an exception in one task could unwind the lab and release the other decoders while their callbacks were active. A controlled delay reproduced an original callback accessing a disposed decoder. No native dump was available to prove the exact cause of the earlier access violation.

The distribution test now cancels and awaits all outstanding viewer tasks before disposing their decoders, including during exception cleanup. Studio's native decoder additionally serializes read, reset and close. Production live viewing already awaits its own receiver inside the decoder scope.

To exercise the race, set `VIDEO_DISTRIBUTION=1`, `VIDEO_TRANSCODE=1` and `VIDEO_TIMEOUT_RACE=1` with the video Host and worker configured. Leave `VIDEO_BENCH` unset. Run with `VIDEO_PREVIEW_ONLY=1` and again with `0`. The test stalls one viewer past the ten-second acknowledgement timeout and holds an original callback across the quality change until cancellation. It requires the stalled connection to fail and the pending original decode to complete successfully before disposal.

### Adaptive viewer stability

Set `VIDEO_BENCH=soak` with the integrated lab configuration. One control connection opens four video WebSockets. The fixed viewers request Original, 720p and 480p. The Auto viewer delays acknowledgement by 300 ms from second 8 through second 18 of every minute. This tests slow delivery feedback on loopback. It does not simulate packet loss, network bandwidth limits or a router queue. The five-minute test checks decoded dimensions and continued progress without accumulating video payloads in the lab.

With `VIDEO_ADAPTER=80867D51` on Intel Arc Pro 140T, 1614 UI edits completed. The viewers decoded 1457, 1459, 1459 and 1367 batches respectively. Auto switched 20 times, completing five cycles from 900p to 720p to 480p and back through 720p to 900p. The three fixed viewers retained their dimensions. The same worker served the entire test. Samples at 30-second intervals from 10 to 280 seconds showed 172.1–172.3 MiB private memory and 416–427 handles. This is a short stability check, not an overnight leak test.

Use `VIDEO_BENCH=adaptive` for one minute with one worker slot and only Original and Auto connected. This forces the Server to release and reopen a slot instead of joining existing tiers. Leave `VIDEO_ADAPTER` unset for NVENC priority. For a native turnover check run `python -B tests/VideoLab/worker_smoke.py sample.mp4 80867D51` with the 800 × 608 sample above. Omit the adapter for automatic selection or pass 00000000 for default hardware Media Foundation. Each mode decoded all 30 frames in three interleaved streams and opened the first slot another 32 times with a keyframe on each restart.
The NVIDIA single-slot check completed 320 edits in 60 seconds. Auto reached 720p at 10.7 s, 480p at 12.1 s, 720p at 27.1 s and the original 900p at 35.9 s. The fixed viewer decoded 292 batches and Auto decoded 277.

### Studio receiver checks

Generate the three H.264 inputs with the integrated `VIDEO_BENCH=before` run. Install ffprobe on PATH. From the repository root, build Browser Studio with `dotnet build src/apps/Studio/Browser -c Release -p:VideoLab=true` and run `python -B tests/VideoLab/browser_test.py`. Open the local probe URL. For live validation run the integrated lab with `VIDEO_BENCH=browser` and use the query parameters it prints while the sample runs. Rebuild without VideoLab for distribution.

The browser probe checked nonblank Avalonia bitmaps through 900p, 720p, 480p and back to 900p. On loopback it also decoded 12 live 720p batches, rendered a recorded timeline moment and received a run-change notification. This covers the receiver and Server connection. Full UI interaction, remote TLS deployment and other browsers still need validation.

On Windows x64 rebuild the native Studio decoder and run `python -B tests/VideoLab/decoder_batches.py artifacts/bench-before-0.h264`. The first eight pictures warm up the decoder. Across three trials per mode, the median time for the remaining 120 pictures at 1600 × 900 fell from 395.7 ms to 204.1 ms when reading back only the last picture in each eight-picture batch. All 16 presented NV12 buffers matched byte for byte. This measures decoding and readback only. Single-picture batches still require one readback.

### Windows GPU presentation

After building the decoder and capturing the three inputs above, set `VIDEO_BENCH=presentation`, leave `VIDEO_DISTRIBUTION` unset and run `dotnet run --project tests/VideoLab -c Release` on an interactive Windows x64 desktop. The lab uses a 720 × 408 Avalonia window and requires keyed D3D11 import. Each pass warms up with 32 pictures, restarts at the first keyframe, decodes eight more pictures and then submits 120 individual 1600 × 900 pictures at 30 fps. Snapshots are taken outside the timed interval.

| Renderer | Process CPU time in three trials (ms) | Median callback (ms) | 95th percentile callback (ms) |
| --- | --- | --- | --- |
| NV12 readback and bitmap | 2297, 1031, 1500 | 11.02 | 12.80 |
| Shared D3D11 texture | 812, 609, 766 | 11.40 | 19.40 |

The callback columns show the median of each per-trial statistic. Median process CPU time fell by 49%. All six passes submitted 120 frames in 4.00–4.02 seconds. The GPU callback waits for the compositor update. The bitmap callback returns after assigning the image on the UI thread. These timings do not measure display latency or count monitor refreshes. The 12 compositor comparisons at 900p, 720p, 480p and 900p again had mean absolute RGB channel differences of 0.03–0.69 out of 255. This is a local rendering test on one Windows machine, independent of network delivery.

### Remote desktop presentation

Use the Windows presentation setup above with `VIDEO_BENCH=desktop-presentation`. The lab replays the same 1600 × 900 sample at the expanded desktop rate of 15 fps in a 720 × 500 window. Both modes use the same overlay with a moving simulated cursor and a control outline. Each timed interval covers 120 frames. The test exercises Studio rendering independently of capture and WebRTC. No real desktop pixels are saved by this comparison.

| Renderer | Process CPU time in three trials (ms) | Median callback (ms) | 95th percentile callback (ms) |
| --- | --- | --- | --- |
| Bitmap | 2484, 1328, 922 | 11.24 | 13.92 |
| Shared D3D11 texture | 672, 828, 812 | 11.55 | 18.53 |

Median process CPU time fell by 39% on the test machine. The run-to-run spread was substantial, particularly for bitmap drawing. Both paths sustained the requested submission rate. Callback times use the same definitions as the application benchmark above. They do not measure input-to-display latency.

All six passes detected the cursor and outline independently on a stationary frame, mapped the center to monitor pixel (800, 450) and rejected the letterbox corner. Each shared pass reset the decoder before presenting a same-size keyframe, then switched to 720p, 480p and back to 900p. Across 12 snapshot comparisons, mean absolute channel differences were 0.02–0.56 out of 255.

Separately, `VIDEO_DESKTOP=benchmark` with `VIDEO_CYCLES=3` and `VIDEO_BENCH` unset completed three real WebRTC loopback connections with the Windows Host, alternating 720p and 3840 × 2160. The loopback test discards the decoded pictures and sends no remote input.

### Remote desktop input latency

On an interactive Windows desktop, set `VIDEO_DESKTOP=latency` and `VIDEO_HOST` to the Windows video Host executable. Leave `VIDEO_BENCH` and `VIDEO_DISTRIBUTION` unset. Run `dotnet run --project tests/VideoLab -c Release`. This moves the real cursor between two points in a process-restricted test window. Leave both windows unobscured on the primary display and avoid mouse input during the run. The lab restores the cursor on exit. It retains desktop pixels only in memory.

The timer starts immediately before ScreenControl.Send on the UI thread. A pointer move changes the target's color. A second DXGI desktop duplication session checks the original and returned patches and reads LastPresentTime on the same performance counter as Stopwatch. The viewer uses Studio's desktop surface and player, a direct local Host control connection and WebRTC at 1280 × 720, 15 fps. The Host, viewer, target and observer share one PC and display. The extra capture can affect performance. This excludes physical mouse latency, monitor scanout, panel response and remote network delay.

Two blocks per renderer ran in GPU, bitmap, bitmap, GPU order with two warmups and 15 measured moves per block. No detected viewer update accumulated multiple desktop presents.

| Renderer | Input received, median | Source visible, median | Viewer visible, median | Viewer p95 | Viewer maximum |
| --- | ---: | ---: | ---: | ---: | ---: |
| Shared D3D11 | 2.0 ms | 28.1 ms | 221.0 ms | 299.7 ms | 331.2 ms |
| Bitmap | 2.3 ms | 26.3 ms | 204.6 ms | 340.9 ms | 359.2 ms |

All columns measure elapsed time from send. Individual block medians were 219.4 and 244.2 ms for GPU and 192.3 and 259.6 ms for bitmap. This variation makes a renderer latency ranking unreliable. Measuring the source-to-viewer interval separately for each move gave medians of approximately 201 ms and 184 ms respectively. Further attribution needs timestamps inside the Host capture and encoding loop and at the receiver.

#### Stage attribution and latency optimizations

Tracing synchronized `Stopwatch` performance-counter timestamps across Host and viewer on the 6016 × 3384, 60 Hz test display (Intel Arc Pro 140T) attributed the ~220–252 ms baseline at 1280 × 720, 15 fps to five stages:

- Full-monitor GPU→CPU staging readback (81.4 MiB BGRA per frame: ~12–20 ms) and GDI+ CPU `HighQualityBilinear` downscaling (65–110 ms), which overran the 66.7 ms frame budget and added 50–80 ms of stale-frame wait.
- Media Foundation hardware encoding polling `GetEvent(MF_EVENT_FLAG_NO_WAIT)` with `Sleep(1)` (15.6 ms Windows timer quantization) and allocating fresh 1.38+ MiB `IMFSample` buffers per frame (~15–20 ms encode; `VideoLab --encoder` baseline median 15.51 ms, p95 16.22 ms).
- Coarse `Task.Delay` pacing that slept even after unchanged or pointer-only DXGI wake-ups.
- Avalonia `CompositionDrawingSurface.UpdateWithKeyedMutexAsync` running in `ExecuteServerJobs` after `ExecuteGlobalPasses`, deferring `CompositionSurfaceVisual` rendering by an extra 16.7 ms vsync (~45–48 ms receive-to-display on GPU vs ~35 ms on bitmap).
- Redundant overlay invalidation in `DesktopSurface.ShowOverlay` and unoptimized scalar NV12→BGRA bitmap conversion.

Implemented production changes:

- **D3D11 compute-shader GPU scaling and BGRA→NV12 (`ScaleNv12.hlsl`, `Scaler.cpp`, `MonitorDuplication.cs`, `ScreenStreamer.cs`)**: scales and converts directly on the duplication GPU texture into a compact `dstW × (dstH * 3 / 2)` `R8_UNORM` NV12 target, flushes and releases the DXGI frame before reading back only 1.32 MiB NV12 (falling back to CPU scaling/GDI if unavailable), and skips allocating full-monitor CPU bitmaps on the GPU path. Host capture + GPU scale + NV12 dropped from ~80–130 ms to ~2.4–4.5 ms.
- **Event-driven hardware MFT and sample pooling (`Codec.cpp`)**: replaced `MF_EVENT_FLAG_NO_WAIT` + `Sleep(1)` with `IMFAsyncCallback`/`BeginGetEvent` signaling a Win32 event, added `CODECAPI_AVEncCommonQualityVsSpeed = 0`, and pooled exclusive `IMFSample`/`IMFMediaBuffer` instances. `VideoLab --encoder` median fell from 15.51 ms to 3.28 ms (p95 16.22 ms to 4.86 ms).
- **High-resolution, present-aligned capture pacing and idle suppression (`MonitorDuplication.cs`, `ScreenStreamer.cs`, `VideoPeer.cs`)**: ignores pointer-only DXGI frames while waiting, uses `CREATE_WAITABLE_TIMER_HIGH_RESOLUTION` to pace only between actual sent frames (zero sleep when idle), anchors deadlines slightly past `LastPresentTime` to avoid racing ahead of vblank, and skips encoding byte-identical NV12 frames. Identical captures are still paced to avoid spinning when GDI returns immediately.
- **Same-vsync GPU presentation and faster bitmap fallback (`VideoView.cs`, `CompositionDecoder.cs`, `DesktopSurface.cs`, `WindowsVideoPlayer.cs`)**: dirties the `CompositionSurfaceVisual` in the same `DispatcherPriority.Render` commit as `UpdateWithKeyedMutexAsync` (eliminating the extra 16.7 ms vsync), skips unchanged `ShowOverlay` invalidations, and optimizes NV12→BGRA pointer conversion.

#### Before and after verification

Fresh Release Windows x64 Avalonia Host (`VIDEO_DESKTOP=latency`, 30 measured moves per renderer in GPU, bitmap, bitmap, GPU order). `VIDEO_FPS` is optional in `DesktopLatency.cs` and defaults to `15` for baseline equivalence; higher-rate runs are listed separately.

| Setting & run | Renderer | Input med (ms) | Source med (ms) | Viewer med (ms) | Viewer p95 (ms) | Viewer worst (ms) | `accumulated > 1` |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Documented baseline (720p, 15 fps) | Shared D3D11 | 2.0 | 28.1 | 221.0 | 299.7 | 331.2 | 0 |
| Documented baseline (720p, 15 fps) | Bitmap | 2.3 | 26.3 | 204.6 | 340.9 | 359.2 | 0 |
| Fresh pre-change baseline (720p, 15 fps) | Shared D3D11 | 2.3 | 30.0 | 252.4 | 459.1 | 610.1 | 1 |
| Fresh pre-change baseline (720p, 15 fps) | Bitmap | 2.2 | 28.2 | 242.8 | 337.8 | 341.1 | 0 |
| Optimized — baseline settings (720p, 15 fps, run 1) | Shared D3D11 | 2.3 | 31.1 | 96.0 | 133.9 | 135.2 | 3 |
| Optimized — baseline settings (720p, 15 fps, run 1) | Bitmap | 2.1 | 33.4 | 102.9 | 139.1 | 139.9 | 0 |
| Optimized — baseline settings (720p, 15 fps, run 2) | Shared D3D11 | 2.3 | 30.9 | 106.4 | 129.5 | 141.2 | 1 |
| Optimized — baseline settings (720p, 15 fps, run 2) | Bitmap | 1.9 | 31.1 | 96.1 | 138.9 | 139.9 | 0 |
| Optimized — higher rate (`VIDEO_FPS=30`, 720p, 30 fps) | Shared D3D11 | 2.4 | 28.0 | 82.9 | 112.5 | 124.0 | 6 |
| Optimized — higher rate (`VIDEO_FPS=30`, 720p, 30 fps) | Bitmap | 2.6 | 31.9 | 86.8 | 112.1 | 115.3 | 3 |

An earlier 720p 30 fps run measured 84.1 ms median / 107.5 ms p95 / 111.0 ms worst (`accumulated>1=0`) on GPU and 88.8 / 109.8 / 113.5 ms on bitmap. Testing 60 fps (`VIDEO_FPS=60`) regressed to 102.9 ms GPU / 100.5 ms bitmap because running capture, 6K→720p scaling, encoding, decoding, composition and the DXGI probe concurrently at 60 fps saturated the single laptop iGPU and queued frames in the receiver channel; `ScreenStreamer` retains its 30 fps upper clamp.

At 60 Hz, the measured floor from source DWM present to viewer DWM present is two vsyncs (~33.3 ms: ~10 ms Host capture/scale/encode + loopback WebRTC + 1 ms decode + 1 Avalonia render vsync + 1 DWM present vsync), plus ~28–31 ms for the target window to become visible. Under continuous 15 fps streaming (such as loopback with the viewer visible on the captured display), the 66.7 ms frame interval adds 0–66.7 ms of pacing wait (~33 ms average), placing strict 15 fps near ~96–106 ms median and 30 fps near ~83–84 ms median (~50–55 ms source-to-viewer).

Regression checks passed with the optimized binaries: 32/32 `ScreenCanvasTests` and `VideoEngineTests`, `VIDEO_DESKTOP=resources` (0 handle growth over 20 cycles: encoder flat at 620 handles, warm flat at 631), `VIDEO_DESKTOP=benchmark` (4 cycles alternating 720p and 3840 × 2160 at 0.036–0.045 Host CPU cores for 720p and 0.089–0.098 cores for 4K), `VIDEO_BENCH=desktop-presentation` (0.02–0.56/255 mean RGB difference, GPU CPU 938–1281 ms vs bitmap 1156–2500 ms), `Studio.Desktop` Release build, and `build/Build-WorkerEncoder.ps1`.

#### Independent verification after review

Studio requests 30 fps while the viewer holds control and returns to 15 fps expanded or 3 fps compact when control ends. The lab selects its request explicitly. With refreshed Release builds and `VIDEO_FPS=30`, 30 measured moves per renderer on local 720p WebRTC gave 77.4 ms median, 98.7 ms p95 and 99.9 ms maximum on GPU. Bitmap measured 86.4, 111.8 and 112.1 ms respectively. Neither set had accumulated viewer frames. These are local results with a dedicated lab target. They exclude physical display response and wide-area network delay.

#### Two-machine desktop latency

On the target Windows PC, place the Release Avalonia Host files in a private working directory's `host` subfolder and run VideoLab.exe with `--latency-target` in an interactive session from that working directory. Use an unused port 54893 and keep the window unobscured. The target starts the Host, writes its process ID and patch coordinates to `target.txt` and creates a temporary `session.key`. Treat the key as a secret. The target stops after five minutes or when `stop.txt` appears. Use a fresh directory per run.

On the viewer, set `VIDEO_BENCH=latency-remote`, `VIDEO_FPS=30`, `VIDEO_ADDRESS` to the forwarded Host endpoint, `VIDEO_KEY` to the temporary key, `VIDEO_PIN` to the Host fingerprint obtained over the trusted connection and `VIDEO_TARGET` to the target metadata. Run the Release lab. The Host limits arrow keys to the foreground target process. The viewer timestamps from sending the key to the first local DXGI desktop present with the expected color. No clocks are compared between machines. This test excludes keyboard hardware, viewer input dispatch and monitor response time.

A Windows RTX 3070 PC served its 3840 × 2160 desktop to the Windows laptop at 720p, 30 fps. SSH over Tailscale forwarded control and signaling. WebRTC negotiated the media route independently on the same LAN. A separate window owned the pointer hit tests, so these runs used arrow keys in place of the local test's pointer moves.

| Renderer | Run medians | Combined median | p95 | Worst | Under 100 ms |
| --- | --- | ---: | ---: | ---: | ---: |
| Shared D3D11 | 77.4 / 76.0 ms | 76.1 ms | 143.5 ms | 198.9 ms | 47/60 |
| Bitmap | 77.2 / 91.8 ms | 81.1 ms | 124.3 ms | 173.7 ms | 50/60 |

Combined figures use the per-trial logs rounded to 0.1 ms. The two renderer modes each had two viewer detections with multiple accumulated presents. These are LAN results with a changing color patch. They do not measure WAN conditions or sustained high-motion content.

#### Constrained WebRTC media tests

Use the two-machine setup above with GPU rendering, 720p and 30 fps. Set `VIDEO_LINK=direct` for two GPU blocks without a relay. For the test relay, set `VIDEO_LOCAL_IP` and `VIDEO_REMOTE_IP` to the respective viewer and Host IPv4 host candidates, then use `VIDEO_LINK=delay,jitter,kbps` (for example `35,20,1500`). The relay selects a single ICE candidate on each side and forwards encrypted UDP datagrams between those endpoints. The machines used their Tailscale addresses on the same LAN. Check for nonzero downstream packet counts. The target expires after five minutes. Restart it if needed.

The relay schedules Host-to-viewer packets with a serialization budget including 28 bytes of IPv4/UDP overhead. Zero kbps disables serialization delay. A seeded random delay within ±jitter milliseconds applies per burst separated by more than 5 ms, preserving packet order. Windows scheduling can add delay or group packet deliveries. Control, signaling and return traffic have no added constraints. This models downstream conditions only, without synthetic loss or sustained high-motion content.

| Downstream profile | Trials | Median ms | p95 ms | Worst ms | Under 100 ms |
| --- | ---: | ---: | ---: | ---: | ---: |
| Direct (three runs) | 90 | 70.4 | 94.4 | 122.6 | 87 |
| Relay without limits | 30 | 65.8 | 98.3 | 117.2 | 29 |
| 35 ms | 30 | 108.3 | 150.5 | 155.9 | 10 |
| 35 ± 20 ms | 30 | 115.1 | 139.4 | 156.5 | 8 |
| 500 kbps only | 30 | 137.1 | 227.0 | 296.2 | 4 |
| 35 ± 20 ms, 1500 kbps | 30 | 129.7 | 172.7 | 173.7 | 2 |
| 35 ± 20 ms, 500 kbps | 30 | 195.7 | 292.7 | 297.3 | 0 |

Each trial measures from input send to the first matching DXGI present. Use only `frames=1` for stage attribution. Other trials still count toward total latency. Arrival includes the input trip, remote application, capture, encoding, transport and reassembly. Queue measures receiver scheduling. Decode includes the compositor texture handoff. The remaining interval ends at DXGI present.

For the 79 direct single-frame trials the stage medians were 45.0, 0.1, 3.3 and 16.7 ms. Only one of the three direct responses over 100 ms had an unambiguous single frame. It reached the receiver at 81.8 ms and displayed at 107 ms. In the 500 kbps plus jitter run, one 292.7 ms response reached the receiver at 263.6 ms and waited less than 0.1 ms for decoding. The earlier 199 ms direct spike did not recur. More Host-side timing would be required to isolate its cause. Small differences between runs are within the observed variation.

### Remote desktop under continuous motion

Repeat the two-machine test with an empty `motion.txt` in the target working directory and `VIDEO_AUTO=1` on the viewer. The target scrolls a synthetic table and animates a dialog and progress bar every 33 ms. The stationary patch still changes on an arrow key. This simulates sustained motion without dragging a real window. The viewer requests 720p at 30 fps. Each row covers two GPU connections with 15 measured inputs each after two warmup inputs per connection. The shaped links add 35 ± 20 ms downstream only. Control travels separately over SSH. All times are milliseconds.

| Link | Version | Median | p95 | Worst | Peak simulated serialization queue | Multiple presents |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| Direct | Before | 103.4 | 151.2 | 158.2 | — | 1 |
| Direct | Tuned | 118.4 | 166.8 | 166.8 | — | 22 |
| 1500 kbps | Before | 195.1 | 435.3 | 958.8 | 298 | 19 |
| 1500 kbps | Tuned | 180.6 | 469.8 | 673.4 | 322 | 19 |
| 500 kbps | Before | 383.0 | 1164.0 | 8301.0 | 6888 | 24 |
| 500 kbps | Tuned | 182.6 | 765.9 | 1209.6 | 365 | 19 |
| 500 kbps | Tuned repeat | 175.5 | 288.7 | 328.0 | 298 | 25 |

The receiver estimates delivered payload rate when RTP timing shows sustained queue growth. It can advance up to three queued H.264 frames without presenting them, preserving decoder references. Earlier feedback and presentation changes alone left a 6939 ms peak startup queue at 500 kbps. Auto now limits the initial bitrate in three 700 ms steps. The tuned runs ended at 360p on 500 kbps, 540p on 1500 kbps and 720p direct. Expect less detail at startup and under congestion.

For recovery, set `VIDEO_RECOVERY=1` with `VIDEO_LINK=35,20,500`. The lab removes shaping eight seconds after synchronization. Subtract the restoration timestamp from the format event times. In one run per strategy, returning to 720p took 30.2 seconds with proportional recovery and 15.9 seconds with faster steps after clean windows. The latter reached 540p after 8.5 seconds.

Two additional shaped sessions failed with desktop duplication unavailable on the viewer. The failed 500 kbps session still logged a 5557 ms peak queue. Startup stalls remain possible. Queue peaks include setup and are independent of measured input times. Multiple accumulated presents can overstate latency, and motion prevents reliably mapping each input to one decoded frame. The 1209.6 ms trial accumulated 18 presents. Repeat with independent viewer presentation tracing before attributing the remaining spikes or the slower direct result to a specific stage. These same-LAN trials do not cover WAN loss or reordering.

### Remote desktop follow-up with pixel sampling

The previous probe read back a 6016 × 3384 desktop to check one remote pixel. The new probe reads only the patch pixel (two pixels in the local test), retries transient DXGI failures and records accumulated presents. This changes measurement overhead, so cross-version differences include the probe change. A controlled comparison would require running the old product with the new probe.

The Host now starts its Auto bitrate ramp on the first frame sent, limits encoder overshoot and preserves the capture device when changing size. Studio submits GPU updates without a second UI dispatch for an unchanged surface, advances queued reference frames with a bounded presentation skip and monitors delivery while recovering. Feedback reacts to repeated queue growth, avoiding repeated reductions for a constant timestamp offset after an isolated stall.

Use the same motion setup as above. The target writes focus and arrow counts to `input-status.txt`. Six initial runs timed out waiting for the first color change before this diagnostic was added. The cause was not established. After restarting the target, focus and key delivery were confirmed. In the first revision, four of six 1500 kbps connections ended at 360p. After removing repeated bitrate cuts for a flat queue, the final matrix gave the following results. Each row represents 30 measured inputs over two fresh connections. Times are milliseconds.

| Link | Median | p95 | Worst | Peak serialization queue | Final heights |
| --- | ---: | ---: | ---: | ---: | --- |
| Direct | 103.2 | 148.0 | 157.3 | — | 720 / 720 |
| 1500 kbps | 152.3 | 372.1 | 506.2 | 307 | 540 / 360 |
| 1500 kbps repeat | 161.6 | 293.5 | 329.8 | 267 | 540 / 540 |
| 500 kbps | 162.6 | 294.7 | 312.7 | 621 | 360 / 360 |
| 500 kbps repeat | 158.5 | 201.5 | 239.6 | 393 | 360 / 360 |

None of the 150 measured inputs had multiple accumulated presents or reported receiver queue overflow. That does not exclude packet loss or deliberate skips. The 506.2 ms trial included a 317.2 ms gap between viewer submissions, a 72.5 ms maximum receiver wait and 70.6 ms maximum decode during a format transition. These intervals can overlap. The traces do not isolate the Host's contribution. Warmup can still be slow (634 ms on the first 500 kbps run). In the separate recovery test the restored link reached 540p after 5.4 seconds and 720p after 11.3 seconds. Actual access loss with multiple viewers remains untested.

### Remote desktop congestion control investigation

Scope is interactive WebRTC desktop viewing. Leave recording and application viewing independent. The [libdatachannel 0.25.0 C API](https://github.com/paullouisageneau/libdatachannel/blob/v0.25.0/include/rtc/rtc.h) exposes bitrate requests, REMB callbacks and packet pacing. Our receiver observes completed frames. Pacing alone cannot estimate spare capacity. [Google’s probe controller](https://webrtc.googlesource.com/src/+/refs/heads/main/modules/congestion_controller/goog_cc/probe_controller.cc) is a useful reference. A [standalone Rust GCC port](https://docs.rs/goog_cc/latest/goog_cc/) would still need a native bridge and packet feedback. [GStreamer GCC](https://gstreamer.freedesktop.org/documentation/rsrtp/rtpgccbwe.html) requires transport-wide feedback and an RTP pipeline.

First experiment with the existing controller. During motion, briefly raise the rate at the current resolution, verify actual delivered bytes and queue growth, then increase resolution only on confirmed headroom. Back off promptly and space out failed attempts on a persistently slow link. A quiet desktop provides insufficient evidence. If actual encoder output cannot exercise the link, evaluate packet probes before adding another stack.

- Compare against the current controller with the same pixel probe. Test sustained limits, sudden and gradual recovery, repeated drops, jitter, loss and idle-to-motion. Restore bandwidth alone first, preserving delay and jitter. The existing relay removes all three together.
- Target 1–2 seconds to the first displayed 720p frame after bandwidth returns during motion. Measure from restoration, including probe wait. Existing format events precede display. Track queue peaks, p95 input latency, congestion detection (goal under 300 ms), quality oscillation and presentation gaps during resizing (goal under 100 ms).
- Investigate encoder reopen and decoder resize costs, Intel dynamic bitrate compliance, the unresolved initial patch timeouts and multi-viewer device loss. Validate over a real WAN as well as the shaped LAN.

### Remote desktop Auto sizing

The Windows Host now applies encoder bitrate changes independently of resolution changes. It samples the requested rate after sent frames and waits for sustained changes before resizing. A slow start can skip the intermediate size, and a failed 540p→720p upgrade that falls back within eight seconds lengthens the subsequent 540p→720p hold from 1.75 to 4 seconds to avoid oscillation on marginal links. Below 1.8 Mbps, adaptive burst pacing uses a tighter burst budget (`max(6000 bytes, 140 ms of target traffic)`, capped at 120 ms wait) so periodic keyframes do not stack behind following P-frames while direct streams remain unthrottled. Fixed resolution is unaffected. See the [sizing experiments](../tests/CongestionLab/README.md#separate-bitrate-and-resolution) for results and limitations. The original relay supplied exact packet send times in the lab. Studio now computes its own estimate as described below.

### Windows Studio packet feedback

The WebRTC desktop viewer observes decrypted H.264 RTP on its single video track before depacketization. Each connection owns a 256-entry batch and a 64-packet sequence window. Duplicates are ignored, including retransmissions of packets already seen. A missing sequence counts as lost once outside that window. Large discontinuities are bounded and two seconds without packets reanchors timing and sequence state.

Each frame carries a 90 kHz timestamp from the Host just before encoding. The receiver subtracts the minimum observed transit time, allowing slow clock drift, and adds a nominal 40 ms base to feed the SCReAM-style controller. This estimates delay growth, including encoding time and frame serialization. It does not measure true network RTT, per-packet send times or ECN. The delay target is 70 ms. A receiver task samples every 25 ms and requests a bitrate over REMB when it changes, repeating once per second during motion. Silence sends no requests. Resolution stays under Host control.

On a slow link, Studio caps short probes at 680 kbps so they cannot interrupt the Host’s low-rate timer at 700 kbps. After a probe it waits 520 ms and can defer another 250 ms for the queue to drain. The receiver checks recent delivery across both 100 ms and 200 ms windows. It requires low delay and no loss in the confirming batch. After recovery, bitrate can fall immediately under pressure. For two seconds after recovery, or 1.25 seconds after sustained high throughput, pressure must persist for 200 ms before the receiver locks in a lower ceiling. See [recovery trials](../tests/CongestionLab/README.md#remote-desktop-recovery-validation) for timing and limitations.

The pinned libdatachannel 0.25.0 C interceptor moves packets out of the input vector on a non-null return and discards the result vector. Returning null preserves the originals in this build. Recheck the callback contract before updating the DLL and run the native loopback test with datachannel.dll present. The test verifies both fragmented H.264 delivery and a REMB round trip.

Studio ships the MIT notice for the [SCReAM sources](../src/apps/Studio/Desktop/Congestion/Agash/LICENSE). The source revision and separate relay benchmark are in the [congestion lab](../tests/CongestionLab/README.md).

### Platform receivers

Live application video and recording replay share the same interface. Each receiver consumes batches of low-delay H.264 Annex B access units, keeps reference frames across batches and presents the final frame. The Host and Server protocol is unchanged. Interactive remote desktop still uses the separate Windows WebRTC player.

| Studio target | Decoder | Deployment |
| --- | --- | --- |
| Windows x64 | FFmpeg D3D11VA | Existing decoder payload and shared textures |
| Linux x64 and arm64 | FFmpeg VA-API | Build the small bridge on the target distribution. Requires matching system libavcodec and libavutil, a VA-API H.264 driver and render device access. |
| macOS and iOS | VideoToolbox | macOS requires hardware decoding. iOS uses the system decoder selection. Both copy the last BGRA image into Avalonia. |
| Android 10 and newer | MediaCodec | Requires a hardware AVC codec with flexible YUV420 output. Older Android clients can still use Studio without playback. |
| Browser | WebCodecs | Requires a secure context, AVC support and OffscreenCanvas. Requests hardware acceleration. The browser controls the final choice. |

For Linux, install the distribution's C toolchain, pkg-config, libavcodec and libavutil development packages. Run the following in the repository root before packaging. The build looks for the native library under artifacts/studio-video-linux-x64 or artifacts/studio-video-linux-arm64. Without the bridge the client builds without video. To override pkg-config, set FFMPEG_FLAGS to the include and linker flags for the installed FFmpeg ABI.

```sh
bash build/Build-LinuxStudioVideo.sh
dotnet build src/apps/Studio/Desktop -c Release
```

The mobile clients expect progressive 8-bit 4:2:0 low-delay streams with SPS and PPS on random access. Validate live joins, disconnection, quality changes, replay seeking and repeated disposal on hardware. Check 1600 × 900, 1280 × 720 and cropped 852 × 480 output, including colors and edge pixels. Verify that unsupported decoders give an actionable error. Check foreground and background transitions on mobile. No software decoder is bundled.

Run the AvcReceiverTests suite for sample headers and malformed input. Run node tests/VideoLab/browser_decoder.mjs for mocked capability and lifecycle checks. The browser smoke test above is still required for actual playback. Linux compilation and library loading were checked under WSL, where VA-API device initialization failed. Apple and Android device playback remains unverified.
