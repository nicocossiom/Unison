# Remote desktop

Use **Show remote desktops** to watch the entire monitor, including unrelated windows. Application recordings and **Watch app** stay separate. Opening a desktop never starts a recording.

## How a session works

1. Windows x64 Studio opens the authenticated Host connection through the relay or asks the Server to hold a view on its behalf. Only the connection that opened the view can retrieve its WebRTC offer or answer it.
2. Both Windows x64 Hosts capture the monitor using Desktop Duplication where available and GDI otherwise. Avalonia can scale and convert pixels to NV12 on the GPU. WinForms performs those steps on the CPU. Both send H.264 from Media Foundation.
3. WebRTC carries the encrypted video to Studio. The Server handles signaling and permissions and needs no media components. To configure STUN or TURN, set `UNISON_VIDEO_ICE_SERVER` to an ICE server URI on the Host and Studio machines before startup. If peers cannot connect, the desktop view fails.
4. Studio decodes with the hardware FFmpeg receiver. The viewer reports congestion and can request a keyframe while the screen is static.
5. The pointer, monitor geometry and control state travel separately. Viewers can watch. Testers and administrators can request exclusive control. The Host releases held input after two seconds of silence.

Compact views request 3 fps and expanded views request 15 fps. Auto follows the panel in physical pixels and lowers the resolution under bandwidth pressure. Fixed sizes and Native keep their resolution ceilings. The source monitor and the 3840 × 2160 pixel budget bound output. Input coordinates always use the original monitor dimensions.

## Verification

Run the [video lab](host-video.md) with `VIDEO_DESKTOP=direct` for direct signaling, or `VIDEO_DESKTOP=1` for Server signaling, view ownership and a live resize. These opt-in checks capture the real desktop and discard decoded images. They send no input.

## Limits

- The lock screen and UAC prompts are out of reach: they need a service running as SYSTEM.
- Elevated windows can be controlled only when the host runs elevated too.

## WinForms Host verification

On Windows x64, build the Release WinForms Host, sample and VideoLab. Run from the repository root in a fresh PowerShell session. These tests read the current desktop on this machine, discard the decoded frames and send no input.

```powershell
$env:VIDEO_HOST = (Resolve-Path src/apps/Host/bin/Release/net48/Unison.Host.exe).Path
$env:VIDEO_SAMPLE = (Resolve-Path samples/AutomationSample/bin/Release/net48/AutomationSample.exe).Path
$env:VIDEO_DESKTOP = '1'
dotnet tests/VideoLab/bin/Release/net10.0-windows/VideoLab.dll
if ($LASTEXITCODE) { throw 'Server signaling or resize failed' }

$env:VIDEO_DESKTOP = 'direct'
$env:UNISON_DESKTOP_CAPTURE = 'gdi'
dotnet tests/VideoLab/bin/Release/net10.0-windows/VideoLab.dll
if ($LASTEXITCODE) { throw 'Direct desktop capture failed' }
```

The first run checks viewer ownership and a resolution change. The second forces the capture path used on Windows 7. A modern Windows test does not verify driver, runtime or library compatibility on Windows 7 itself.
