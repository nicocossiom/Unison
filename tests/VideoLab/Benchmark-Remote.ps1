# Run against the installed VideoLab target in the interactive user's session.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[a-zA-Z0-9][a-zA-Z0-9_.-]*$')][string]$Computer,
    [Parameter(Mandatory)][ipaddress]$LocalIP,
    [Parameter(Mandatory)][ipaddress]$RemoteIP,
    [switch]$Offscreen,
    [ValidateSet('500','1500','restore','direct')][string[]]$Profile = @('500','1500','restore')
)
$ErrorActionPreference = 'Stop'
$viewer = Join-Path $PSScriptRoot 'bin/Release/net10.0-windows/VideoLab.exe'
if (!(Test-Path $viewer)) { throw 'Build VideoLab in Release first.' }
$forward = Start-Process ssh -ArgumentList "-N -o BatchMode=yes -o ExitOnForwardFailure=yes -L 127.0.0.1:54896:127.0.0.1:54893 $Computer" -WindowStyle Hidden -PassThru
$started = $false
try {
    $mode = if ($Offscreen) { "offscreen" } else { "desktop" }
    $start = '$ErrorActionPreference="Stop"; $d="$env:LOCALAPPDATA\Unison\Automation\VideoBenchmark"; if ((Get-ScheduledTask UnisonVideoBenchmark).State -ne "Ready" -or (Get-NetTCPConnection -LocalPort 54893 -State Listen -ErrorAction SilentlyContinue)) {throw "Benchmark busy"}; if (Test-Path "$d\stop.txt") {Remove-Item -LiteralPath "$d\stop.txt"}; if (Test-Path "$d\motion-host.txt") {Remove-Item -LiteralPath "$d\motion-host.txt"}; Set-Content "$d\source.txt" MODE; Start-ScheduledTask UnisonVideoBenchmark'
    ssh -o BatchMode=yes $Computer ($start.Replace("MODE",$mode))
    if ($LASTEXITCODE) { throw 'Could not start the installed benchmark.' }
    $started = $true
    Start-Sleep 5
    $data = ssh -o BatchMode=yes $Computer '$d="$env:LOCALAPPDATA\Unison\Automation\VideoBenchmark"; Get-Content "$d\target.txt","$d\session.key","$env:LOCALAPPDATA\Unison\Automation\host-54893.fingerprint"'
    if ($LASTEXITCODE -or $data.Count -ne 3 -or $forward.HasExited) { throw 'Target or SSH tunnel unavailable.' }
    function Assert-MotionSource([switch]$AfterTrial) {
        $status = ssh -o BatchMode=yes $Computer '$d="$env:LOCALAPPDATA\Unison\Automation\VideoBenchmark"; Get-Content "$d/input-status.txt"; if (Test-Path "$d/motion-host.txt") { Get-Content "$d/motion-host.txt" }'
        if ($LASTEXITCODE -or !$status) { throw 'Cannot verify motion target.' }
        $line = @($status)[0]
        if ($Offscreen -and $line -match 'offscreen host=(\d+)') {
            if ($AfterTrial -and @($status)[1] -ne $Matches[1]) { throw 'No offscreen frames from this Host. Check the VideoLabMotion build.' }
            'Source: synthetic motion (desktop capture excluded)'
        } elseif (!$Offscreen -and $line -match 'minimum=[789]/9 draws=[1-9]') {
            "Source: desktop $line"
        } else {
            throw "Invalid desktop motion target. Check for an obstructed or idle window. $line"
        }
    }
    Assert-MotionSource
    foreach ($case in $Profile) {
        $info = [Diagnostics.ProcessStartInfo]::new($viewer)
        $info.UseShellExecute = $false
        $info.CreateNoWindow = $true
        $e = $info.Environment
        $e['VIDEO_TARGET'] = $data[0]
        $e['VIDEO_KEY'] = $data[1]
        $e['VIDEO_PIN'] = $data[2]
        $e['VIDEO_ADDRESS'] = '127.0.0.1:54896'
        $e['VIDEO_BENCH'] = 'latency-remote'
        $e['VIDEO_AUTO'] = '1'
        $e['VIDEO_FPS'] = '30'
        $e['VIDEO_LOCAL_IP'] = $LocalIP.ToString()
        $e['VIDEO_REMOTE_IP'] = $RemoteIP.ToString()
        $e['VIDEO_KEEP_DELAY'] = '1'
        $e['VIDEO_MOTION'] = if ($case -eq 'restore') { '0' } else { '1' }
        $e['VIDEO_RECOVERY'] = if ($case -eq 'restore') { '1' } else { '0' }
        $e['VIDEO_LINK'] = if ($case -eq 'direct') { 'direct' } elseif ($case -eq '1500') { '35,20,1500' } else { '35,20,500' }
        $info.RedirectStandardOutput = $true
        $child = [Diagnostics.Process]::Start($info)
        try {
            while ($null -ne ($line = $child.StandardOutput.ReadLine())) { $line }
            $child.WaitForExit()
            if ($child.ExitCode) { throw "Trial $case failed." }
            Assert-MotionSource -AfterTrial
        } finally { $child.Dispose() }
    }
} finally {
    if (!$forward.HasExited) { $forward.Kill() }
    $forward.Dispose()
    if ($started) {
        ssh -o BatchMode=yes $Computer 'Set-Content "$env:LOCALAPPDATA\Unison\Automation\VideoBenchmark\stop.txt" stop; Start-Sleep 3; if ((Get-ScheduledTask UnisonVideoBenchmark).State -ne "Ready") {throw "Target still running"}'
        if ($LASTEXITCODE) { Write-Warning 'Check the target. It normally exits within five minutes.' }
    }
}
