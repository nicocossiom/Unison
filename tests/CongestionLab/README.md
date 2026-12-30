# Desktop congestion lab

The relay and Rust comparison are isolated from the product. Studio now runs its own packet observer and includes a copy of the .NET SCReAM sources. Run `./tests/CongestionLab/Run.ps1` on Windows x64 with .NET 10 and Rust (edition 2024). The Rust bridge builds a test DLL with goog_cc 0.1.4. No package or bridge is added to Studio or Host.

## .NET 10 source dependency

The 0.1.6-alpha NuGet binaries require .NET 11. The four files under [Agash](../../src/apps/Studio/Desktop/Congestion/Agash) are unchanged from [StreamTransport commit 920e5a2](https://github.com/Agash/StreamTransport/tree/920e5a2f5531c4381fc57b43ec3ce243981b8d93/src), under the included [MIT license](../../src/apps/Studio/Desktop/Congestion/Agash/LICENSE). NetworkControl.cs comes from Agash.StreamTransport.WebRtc.Abstractions. The three other files come from Agash.StreamTransport.WebRtc.CongestionControl. Update them together. Both the simulation and live experiment compile these sources directly. Only the GCC simulation needs Rust.

## Simulation

Each algorithm sees the same link schedules with 100 jitter seeds each. Start at 1.5 Mbps with bounds of 250 kbps and 4 Mbps. Every 33 ms a synthetic frame is split into 1150-byte payloads with 40 bytes overhead each. The model adds 35 ± 12 ms downstream jittered delay, preserves order and returns feedback after another 20 ms. The queue drops new packets above 250 ms of queued serialization time (1000 ms for deep). It does not retransmit. This is intentionally a stress test. The step goes from 10 Mbps to 500 kbps at 4 s and back at 12 s. Other cases restore gradually, add 1% random loss, idle before recovery, repeat the drop, or stay unconstrained.

Current denotes the previous frame-based controller throughout these benchmarks. Fast is a lab-only C# experiment with earlier backoff and multiplicative increases. Both only see intact frames. If even one frame exceeds the queue budget, they may stop getting useful feedback. SCReAM and GCC receive individual packet reports including loss, batched every 25 ms. We use target bitrate only, without their full sender pacing or congestion window machinery. GCC probe requests are modeled as 20 ms bursts. Hold all-loss reports until a received packet can accompany them because this Rust version panicked on an empty received set in the initial run. Results characterize these adapters, not browser WebRTC.

For the step, count recovery only if the controller requested at most 600 kbps during the last five seconds of the bottleneck and then sustained at least 1.35 Mbps for one second. Time refers to the start of that second. A median excludes failures. Loss covers the whole run. Switches are hypothetical resolution threshold crossings. Wall time includes the simulator, JIT and interop and is not controller CPU cost.

## Live trial

Run `./tests/CongestionLab/Build-Live.ps1` after building the normal VideoLab native dependencies. This generates an instrumented copy in artifacts/cc-relay-net10. Follow the two-machine motion setup in [video distribution](../../docs/video-distribution.md), using the generated viewer with `CC_TEST=Current`, `SCReAM` or `Guarded`, `VIDEO_LINK=35,20,500`, Auto, 30 fps. Use one process per recovery test. Restore bandwidth alone, preserving delay and jitter. Measure from restoration to the first 1280 × 720 viewer callback, not the format announcement or physical display.

The SCReAM adapter observes encrypted downstream datagrams entering and leaving the local test relay. That gives it visibility into the artificial bottleneck without requiring a production packet feedback protocol. It cannot observe upstream loss or the original sender timestamps. Rate requests still use REMB and the real Host encoder. The real network path used Tailscale on the same LAN. This does not establish WAN performance.

## Original Windows x64 comparison (.NET 11)

The [simulation output](results.txt) covers the original 2,800 runs. For sudden restoration with the 250 ms queue, only SCReAM hit the two-second target in any run (100/100). The current implementation slowed sufficiently in 13/100 and GCC in 100/100. GCC only completed recovery in 10/100. Fast reached 4 Mbps before the drop, at which point a whole frame no longer fit in the queue. It received no complete frames and failed to slow down. With a 1 s queue Fast recovered within two seconds in 93/100. Packet visibility and queue size matter more here than tuning the speed of increases. The synthetic results do not rank full implementations of GCC or SCReAM.

| Live test | Current | SCReAM |
| --- | ---: | ---: |
| 720p recovery 1 | >30 s (360p at end) | 1.769 s |
| 720p recovery 2 | >30 s (540p at end) | 1.722 s |
| Input median at 500 kbps | 161.5 ms | 195.3 ms |
| Input p95 | 285.4 ms | 625.1 ms |
| Worst input | 285.8 ms | 701.2 ms |

Recovery order was current, SCReAM, SCReAM, current. Latency order was SCReAM then current, 30 measured keys each across two sessions. SCReAM requested nine format changes before restoration in each recovery run. Hold resolution upgrades until sustained capacity is confirmed, independently of encoder bitrate, before considering production use. Also validate real sender feedback, Intel bitrate changes, resize gaps, unexplained input timeouts, shared device loss and WAN behavior. No production changes.

## Previous .NET 10 optimization trial

The unmodified source matched the previous package results in every SCReAM simulation metric except execution time. The [new simulation output](results-net10.txt) includes 3,500 runs across five candidates. In the sudden recovery case Guarded reduced average tier changes from 10.2 to 3.0 and took 875 ms median to restore the requested rate. All 100 recovered within two seconds. Under steady traffic the ramp limited throughput to 3.91 Mbps versus 4.00 Mbps.

Guarded applies a ceiling to the rate sent via REMB. It lowers that ceiling on congestion and requires two consecutive delivery windows of at least 125 ms above 540 kbps before a large upgrade. A strong recovery can skip the intermediate encoder size. After upgrading, the ceiling rises in 20% steps only when delivery catches up. The Host still selects resolution from bitrate. The two are not fully independent.

Live runs used the home PC Host and the .NET 10 viewer in the same shaped LAN setup. Each latency run measured 30 inputs over two fresh connections. Time to recovery means the first decoded 720p viewer callback after lifting the 500 kbps limit. The current controller's recovery was not remeasured here.

| Variant | Recovery (s) | Median input at 500 kbps (ms) | p95 input at 500 kbps (ms) | p95 input at 1500 kbps (ms) |
| --- | --- | --- | --- | --- |
| Current | — | 154.3 | 232.8 | — |
| Unmodified SCReAM | 1.866 | 167.9 | 479.8 | — |
| Two-stage guard | 2.545 / 2.229 | 171.3 / 152.9 | 524.4 / 519.4 | — |
| Direct upgrade | 1.199 / 0.767 | 170.4 / 169.4 | 355.6 / 499.1 | 684.3 |
| Direct upgrade with ramp | 1.079 / 1.560 | 190.3 / 171.7 | 311.4 / 334.3 | 400.1 / 464.8 |
| Ramp with failed-upgrade cooldown | 1.557 / 1.024 | 190.5 / 163.6 | 536.9 / 498.5 | 523.4 / 477.8 |

The earlier lab used direct upgrades with a ramp. At 500 kbps all four latency connections dropped once to 360p and stayed there. At 1500 kbps there were 13 and 12 changes across the two connections in each run. A four-second cooldown reduced full-size retries but increased total changes to 15 and 14 and worsened p95. The ramp still trails the production controller for constrained input latency. Do not infer a production speedup from the relay. The following experiment separates sizing. Packet feedback is still provided by the lab.

## Separate bitrate and resolution

The Host updates bitrate per frame. Auto sizing samples peer requests after sending a frame and waits for sustained pressure before rebuilding the encoder. Fixed sizes ignore the policy. For a 720p ceiling the three sizes are 720p, 540p and 360p. The simulation links the Host policy. Only the lab uses Guarded SCReAM, which needs packet timing from the relay.

[Live measurements](live-sizing.csv) cover 960 timed inputs and ten recovery trials over five iterations. The same LAN setup used the RTX 3070 Host and laptop viewer. Each latency row combines two connections of 15 inputs each after warmup. Resizes exclude each connection's initial format. Recovery measures the first decoded 720p callback after removing the 500 kbps limit while retaining 35 ± 20 ms delay. It excludes physical display latency.

- size1 smoothed the rate. One recovery took 2.77 seconds.
- size2 used separate timers and bounded probes. Frequent upgrades still caused 14 changes across four 1500 kbps connections.
- size3 lengthened the hold before downshifting and allowed direct recovery. The intermediate resize on slow startup hurt 500 kbps p95 (501 and 517 ms).
- size4 allowed slow starts to skip 540p. Guarded probes at up to 600 kbps for 300 ms every 800 ms, limiting the rest to 250 kbps until delivery across two windows reaches 560 kbps and the estimate reaches 800 kbps.
- size5 keeps that probe and requires four seconds of low estimates on established streams before dropping to 360p. This is the selected policy.

With size5, Guarded settled at 540p once per 1500 kbps connection (4 changes versus 25 before tuning). Its input p95 was 280 and 391 ms. Both recovery trials went from 360p straight to 720p in 1.453 and 1.477 seconds. At 500 kbps p95 varied from 313 to 456 ms. Both sizing and rate probing changed from the baseline, so the improvement cannot be attributed to sizing alone.

The previous frame controller with size5 stayed at 720p unshaped (110 ms median, 130 ms p95), but reached 360p even at 1500 kbps. Its 500 kbps p95 was 424 ms. Recovery with packet feedback is measured separately below. The [3,500 simulations](results-sizing.txt) measure rate recovery, not decoded frames. Validate sustained slow links, sparse motion and WAN performance before adopting the experimental controller.

## Studio receiver packet feedback

Run the standard VideoLab latency-remote test with VIDEO_AUTO=1, VIDEO_FPS=30, VIDEO_LINK=35,20,500 and VIDEO_KEEP_DELAY=1. Use VIDEO_RECOVERY=1 to restore bandwidth after eight seconds of motion. The relay only shapes traffic. The viewer samples actual incoming RTP and sends REMB. Use VIDEO_LINK=direct for unrestricted viewing.

[Results](live-packets.csv) include invalid attempts. Packet2 was the initial 60 ms delay target with no periodic repeat. It recovered in 1.410 seconds but dropped back to 540p later. Packet3 uses a 70 ms delay target, clock drift allowance and periodic REMB repeats during activity. Packet4 reran the failed latency attempts and repeated recovery after synchronizing the rate and packet-count snapshot. Two attempts lost the patch and one supplied an invalid empty link profile. Exclude these from latency statistics.

- Four tuned trials decoded 720p after 1.408, 0.769, 0.719 and 1.499 seconds and held it through the 30-second cutoff. The previous frame observer (Current, retained pre-change executable) announced 720p after 29.920 seconds but produced no 720p viewer callback before cutoff in one trial.
- At 500 kbps the two valid runs had input p95 of 307 and 375 ms. At 1500 kbps they measured 254 and 342 ms. Each valid shaped connection resized once. The direct run stayed at 720p with 113 ms median and 161 ms p95. Each run measured 30 inputs.
- The small sample supports faster recovery on this shaped LAN. It does not establish a general latency improvement. Test loss, long idle periods and real WAN paths separately.

The comparison build now samples the frame baseline on receipt and sends requests from the reporting task. It does not reproduce the original decoder-loop scheduling exactly. The lab retains its original SCReAM source snapshot separately from Studio.

## Burst and stall investigation

Run `dotnet run --project tests/CongestionLab -c Release -- --bursts` without a viewer or remote target. The [paired simulations](results-bursts.txt) compare the previous rate guard and Studio guard under the same synthetic packet delivery with a 70 ms delay target. Every 60th frame gets six times its normal budget, with the remaining frames discounted to compensate. Queue p95 is the mean of 100 per-run packet percentiles after five seconds. The slow and medium profiles hold capacity fixed at 500 and 1500 kbps, so ignore recovery columns on those rows. This models feedback using known send times, not the complete receiver or physical input latency.

Studio probes at up to 680 kbps and requires delivery of 620 kbps over adjacent windows with estimated queue growth below 50 ms before raising the cap. The 500 kbps queue p95 fell from 257 to 177 ms with fewer false upgrades. Delivered payload fell from 360 to 347 kbps. At 1500 kbps queue p95 rose from 177 to 181 ms. Step recovery met two seconds in 96 of 100 runs versus 98 before. Verify on live hardware before assuming better input latency.

A follow-up rate-guard pass (`DesktopRate`) replaced fixed 300 ms / 800 ms probes and raw `estimate < 500 kbps` slow-mode entry with a 50 ms sliding 200 ms delivery window, instantaneous per-packet queue tracking (`ReceiveTimeMicros - SendTimeMicros` above a drifting floor), bottleneck-capacity classification during full-pipe congestion, queue-aborted short probes (`260 ms` at `730 kbps`, `650 ms` → `1150 ms` cooldown, `610 kbps` confirmation), a medium-link ceiling (`72%` of measured bottleneck delivery in `[820, 1250]` kbps with brief periodic probes), and an unconstrained post-burst dip guard. Studio's packet feedback batch grew from 128 to 256 packets; on the Host side, `DesktopResolution` lengthens the 540p→720p hold to 4 s after a failed upgrade within 8 s, and `DesktopDelivery` tightens burst pacing (`max(6000 bytes, 140 ms of target traffic)`) below 1.8 Mbps without throttling direct streams.

In the updated offline `--bursts` [paired simulations](results-bursts.txt) (100 seeds per profile, simulated send-time feedback, not live hardware):

- `slow` (500 kbps): queue p95 dropped from 257 ms (`Before`) / 177 ms (prior Studio guard) to 165 ms; loss fell from 9.66% / 5.12% to 4.52%; delivered payload traded down from 360 / 347 to 317 kbps; switches stayed at 1.0.
- `medium` (1500 kbps): false slow-mode drops fell from 100/100 to 0/100; queue p95 fell from 177 / 181 ms to 119 ms; loss fell from 0.74% to 0.00%; delivered payload rose from 852 / 844 to 1064 kbps; switches fell from 3.0 to 1.0.
- `steady` (10 Mbps): preserved 52 ms queue p95, 0.00% loss, 0.0 switches, and rose from 3914 to 3963 kbps.
- Recovery: `step` met 2 s in 100/100 runs (700 ms median, 2.0 switches vs 96/100 and 3.0 before); `repeat` met 2 s in 100/100 runs (1100 ms median, 4.0 switches vs 1200 ms and 6.0); `loss` (1% random loss) met 2 s in 98/100 runs (700 ms median, 2.1 switches vs 91/100 and 1400 ms).

The live encoder experiment used an 8 KiB buffer and eight-second GOP. One 1500 kbps run had a 1.86 second presentation gap. Those native changes were discarded. For future measurements, VIDEO_MOTION=1 on the remote viewer collects 15 seconds of presentation gaps after warmup without sending keys. The video windows no longer request activation or always-on-top positioning. For physical input timing the operator must keep the patch visible and focus the target. Dismiss network permission prompts before collecting samples.

## Reusing an installed Windows benchmark

The [remote runner](../VideoLab/Benchmark-Remote.ps1) uses an existing per-user, on-demand scheduled task named UnisonVideoBenchmark. It has no triggers. It runs lab\VideoLab.exe --latency-target with the working directory %LOCALAPPDATA%\Unison\Automation\VideoBenchmark. The host and lab subdirectories contain Release Windows x64 builds, and motion.txt enables the animated workload. Keep the executable paths stable during updates and stop the task before replacing files.

From PowerShell 7, build tests/VideoLab in Release. Pass an SSH alias with noninteractive authentication and the two IPv4 addresses used for WebRTC. The remote SSH shell must be PowerShell with the same user signed in to the desktop.

```powershell
./tests/VideoLab/Benchmark-Remote.ps1 -Computer $alias -LocalIP $viewerAddress -RemoteIP $hostAddress -Profile 500,1500,restore
```

The runner forwards control through local TCP port 54896 to remote port 54893. Media uses WebRTC. Both motion and recovery avoid requesting keyboard or mouse control. A fresh key is generated on each launch. The runner signals stop on exit and the target has a five-minute limit. A new run clears the prior stop marker. Windows may prompt when an executable is first launched. These tests require no broad inbound firewall exception. Motion results measure presentation gaps and relay queueing, not input-to-display latency.

### Earlier receiver-only validation against installed target

The updated Studio receiver (`DesktopRate` and 256-packet `DesktopPacketFeedback` batch) was validated live via `Benchmark-Remote.ps1` against the existing on-demand remote Windows Host installation (left unmodified and idle afterward; Host-side `DesktopResolution` and `DesktopDelivery` changes were validated via unit tests and offline simulations only). All shaped runs use `35 ± 20 ms` downstream delay (`VIDEO_KEEP_DELAY=1` on recovery) and animated motion without input.

| Live profile | Run | Formats | Steady queue p95 (ms) | Steady queue max (ms) | Steady kbps | Gap p95 / max (ms) | 720p decoded recovery |
| --- | --- | --- | ---: | ---: | ---: | ---: | --- |
| `500` | Baseline (9cf0d30) | `720 → 360` | 254.1 | 353.5 | 279 | 102.6 / 202.3 | — |
| `500` | Optimized (final) | `720 → 360` | 205.2 | 414.2 | 276 | 115.4 / 337.0 | — |
| `1500` | Baseline (9cf0d30) | `720 → 540` | 129.9 | 256.5 | 775 | 85.1 / 207.1 | — |
| `1500` | Optimized (final) | `720 → 540` | 127.4 | 208.6 | 797 | 83.9 / 633.7 | — |
| `restore` | Baseline (9cf0d30) | `720 → 360 → 720` | 21.3 | 470.8 | 2573 | — | 1.894 s (held 720p) |
| `restore` | Optimized (final 1) | `720 → 360 → 720` | 22.4 | 336.0 | 2778 | — | 1.982 s (held 720p, 0 dips) |
| `restore` | Optimized (final 2) | `720 → 360 → 720` | 22.3 | 377.3 | 2863 | — | 0.984 s (held 720p, 0 dips) |
| `direct` | Optimized (final) | `720` | — | — | — | 82.3 / 643.8 | — |

Across earlier intermediate live checks with the same medium-ceiling and short-probe architecture (`500` queue p95: 191.7 / 213.6 / 196.5 / 180.4 ms; `1500` queue p95: 107.6 / 109.4 / 135.3 / 120.8 ms with zero `540 → 720 → 540` oscillations across all five live `1500` runs; `direct` with zero stalls at `gap95=75.0 / gapMax=103.8 ms`), the bottleneck-aware rate guard eliminated recurring `540 → 720 → 540` oscillation and reduced 500 kbps queue p95 from ~254–257 ms to ~180–214 ms.

**Tradeoffs and remaining gaps:**
- On sustained 500 kbps, tighter probe duty cycles reduce queue p95 and packet loss in exchange for modestly lower simulated delivered payload (347 → 317 kbps; live steady payload stayed near baseline at 276 vs 279 kbps).
- Isolated non-resize presentation gaps (`gapMax` up to ~634–644 ms on one `1500` and one `direct` run) still occur occasionally on the shaped Tailscale LAN path when a single packet loss or transport stall triggers a keyframe request; these are transport/decoder stalls rather than resolution oscillations.
- This first series excluded the Host changes. The integrated trial below includes them. Physical input-to-display latency, Intel/AMD remote Hosts, and real WAN loss/reordering remain to be measured separately.

### Integrated home PC validation at 124a712

The merged viewer ran against the installed Windows benchmark Host with the merged Machine DLL, then with the previous DLL as a control. The merged DLL was restored and hash-checked afterward. The tests used the same Tailscale path, 30 fps request, no keyboard or mouse control and the shaping settings above. Each motion sample covers 15 seconds after warmup.

| Host | Link (kbps) | Presented frames | Gap p95 (ms) | Queue p95 (ms) | Payload (kbps) |
| --- | --- | ---: | ---: | ---: | ---: |
| Merged | 500 | 107 | 197.1 | 62.8 | 84 |
| Merged | 1500 | 107 | 183.6 | 29.9 | 110 |
| Merged | Direct | 102 | 167.1 | — | — |
| Merged | 500 | 107 | 184.5 | 59.0 | 87 |
| Merged | 1500 | 105 | 186.3 | 20.1 | 92 |
| Previous | Direct | 101 | 182.7 | — | — |

| Host | First decoded 720p after lifting 500 kbps limit | Final format at 30 s |
| --- | ---: | --- |
| Merged 1 | 26.299 s | 720p |
| Merged 2 | 8.423 s | 540p |
| Previous | 1.013 s | 540p |

Neither merged trial met the two-second recovery target. The previous Host also failed to sustain 720p. Both direct runs presented fewer than seven frames per second. The reduced traffic makes the smaller queues incomparable with earlier higher-motion tests. The viewer was held constant, so these runs cannot isolate a viewer regression. Check target visibility, render and capture cadence, and delivered bytes per probe before tuning thresholds. A low-motion desktop may supply too few bytes to demonstrate increased link capacity.

### Diagnosing desktop motion and isolating the video pipeline

The follow-up on the same home PC reproduced 99 presented frames in 15 s (6.6 fps) on the direct connection. The target rendered 1,535 times in 64.6 s, but none of nine sampled points belonged to it. The center belonged to a Windows Shell_SystemDialog. The Host skips identical desktop frames. Drawing behind a dialog does not supply the intended changing pixels. The class alone does not identify which Windows prompt was present.

The default Benchmark-Remote.ps1 run now checks the target before viewing and after each trial. The target samples nine points every two seconds, counts draws and retains the lowest visibility. A sample with fewer than seven visible points invalidates the run. Sampling cannot rule out brief occlusion between checks.

For repeatable encoding and network tests, build a **benchmark-only** platform DLL from the repository root.

~~~powershell
dotnet build src/apps/Host/Platform.Windows -c Release -f net10.0-windows -p:VideoLabMotion=true -o artifacts/motion-host
dotnet build tests/VideoLab -c Release
~~~

Install only Unison.Host.Platform.Windows.dll from that output into the benchmark host folder and update VideoLab.dll in the lab folder. Add -Offscreen to the existing Benchmark-Remote.ps1 command. The target hides its window and requests synthetic motion only for that session. The runner checks the generating Host PID after each trial. Normal builds omit the generator. The lab draws a scrolling table and moving progress panel directly into a bitmap at the negotiated size before NV12 conversion. This exercises the hardware encoder, pacing, WebRTC and Studio viewer. It excludes desktop acquisition, GPU scaling and physical input. Its workload differs from the desktop animation.

| Synthetic source | Presented in 15 s | fps | Gap p95 | Output |
| --- | ---: | ---: | ---: | --- |
| Direct | 437 | 29.1 | 58.3 ms | 720p |
| 500 kbps | 379 | 25.3 | 83.7 ms | 360p |
| 1500 kbps | 388 | 25.9 | 75.9 ms | 540p |

The first offscreen recovery took 3.063 s. Two repeats first decoded 720p after 1.314 and 1.774 s. The former dipped to 540p and returned to 720p at 8.849 s. All ended at 720p. Stable recovery under two seconds remains unproven.

### Remote desktop recovery validation

The recovery trial starts at 500 kbps with 35 ± 20 ms downstream delay. After eight seconds it removes the bandwidth limit and retains the delay. The viewer must be below 720p before restoration, show a decoded 720p frame in strictly less than 2,000 ms and stay there through the 30-second observation period. The automatic score also checks that the Host reports 720p and the viewer is still presenting frames during the final second. These are offscreen motion tests over Tailscale. They exclude monitor acquisition and physical input.

A 730 kbps probe could repeatedly reset the Host timer for sustained rates below 700 kbps. A stream left at 540p had a 1.75 s upgrade hold before encoder startup and decoding. The 680 kbps probes let the Host finish its normal step down to 360p. A second issue was transient congestion locking the stream at a lower rate even after the queue drained. The receiver now requires persistent congestion before reapplying a ceiling after high delivery. It can still cut bitrate immediately.

The burst simulation (dotnet run --project tests/CongestionLab -c Release -- --bursts) measured 100/100 single drops, 98/100 repeated drops and 98/100 random-loss trials recovering within two seconds. These simulations score a sustained bitrate estimate, not the viewer. At a constant 500 kbps the simulated queue p95 was 123 ms and packet loss was 3.39%. Constant 500 and 1500 kbps simulations averaged one resolution change each.

The first stability pass reached and held 720p in 1.557, 0.920, 1.245 and 1.314 s. After refreshing the ceiling decision on the confirming feedback batch, the final automatically scored runs took 1.704, 1.427 and 1.386 s with zero subsequent dips and active playback at the end. The intervening 500 and 1500 kbps controls held 360p and 540p after one downgrade each. Direct held 720p with 412 frames over 15 seconds and one 630 ms presentation gap. Resolution recovery does not guarantee uninterrupted frame delivery.
