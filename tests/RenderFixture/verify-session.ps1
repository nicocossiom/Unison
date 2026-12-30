# Run from verify.ps1 after building the CLI and the fixture. The input copy
# lets this test simulate a rebuild without changing the project's bin folder.
param([string]$Cli, [string]$Fixture, [string]$Folder)
$ErrorActionPreference = 'Stop'
$root = (New-Item -ItemType Directory -Path "$Folder/session" -Force).FullName
$dll = "$root/RenderFixture.dll"
Copy-Item $Fixture $dll
$info = [Diagnostics.ProcessStartInfo]::new((Resolve-Path $Cli).Path, 'winforms render --stdin')
$info.UseShellExecute = $false
$info.RedirectStandardInput = $true
$info.RedirectStandardOutput = $true
$info.CreateNoWindow = $true
$process = [Diagnostics.Process]::Start($info)
function Invoke-SessionPreview([string]$caption, [string[]]$options = @()) {
    $request = @($dll, '--control','RenderFixture.DesignerPanel','--mode','surface','--inspect',
        '--native-dpi','--set',"action.Text=$caption",'--output',"$root/current.png") + $options
    $process.StandardInput.WriteLine(($request | ConvertTo-Json -Compress))
    $line = $process.StandardOutput.ReadLineAsync()
    if (!$line.Wait(45000)) { throw 'Preview session stalled' }
    $report = $line.Result | ConvertFrom-Json
    if (!$report.success) { throw $line.Result }
    $render = $report.results[0].render
    if ($render.controls[1].text -ne $caption) { throw 'Stale control state' }
    $render
}
try {
    $first = Invoke-SessionPreview 'One'
    $hash = (Get-FileHash "$root/current.png").Hash
    $second = Invoke-SessionPreview 'One'
    if ($first.workerReused -or !$second.workerReused -or !$second.pngReused -or
        (Get-FileHash "$root/current.png").Hash -ne $hash) { throw 'Identical frame was not reused' }
    $edited = Invoke-SessionPreview 'Two'
    if (!$edited.workerReused -or $edited.pngReused -or (Get-FileHash "$root/current.png").Hash -eq $hash) {
        throw 'Edited frame used stale pixels'
    }
    $isolated = Invoke-SessionPreview 'One' @('--isolate')
    if ($isolated.workerReused -or $isolated.pngReused -or (Get-FileHash "$root/current.png").Hash -ne $hash) {
        throw 'Isolation did not reproduce the first frame'
    }
    foreach ($index in 1..9) {
        $frame = Invoke-SessionPreview 'One'
        if ($frame.workerReused -ne ($index -gt 1 -and $index -lt 9)) { throw "Unexpected worker lifetime at $index" }
    }
    [IO.File]::SetLastWriteTimeUtc($dll, [datetime]::UtcNow.AddSeconds(-5))
    Start-Sleep -Milliseconds 250
    $afterTouch = Invoke-SessionPreview 'One'
    if ($afterTouch.workerReused) { throw 'Rebuilt assembly reused a worker' }
    Copy-Item "$root/current.png" "$root/base.png" -Force
    $perFrame = Invoke-SessionPreview 'Two' @('--annotate','bounds','--expect','action.inside=root','--baseline',"$root/base.png",'--diff',"$root/delta.png")
    if (!$perFrame.workerReused -or !$perFrame.checks[0].passed -or !$perFrame.comparison.changedPixels -or
        !(Test-Path $perFrame.overlay) -or !(Test-Path $perFrame.diff)) {
        throw 'Per-frame options should reuse the warm worker and apply cleanly'
    }
    $newProcess = Invoke-SessionPreview 'Two' @('--scale','fixed')
    if ($newProcess.workerReused) { throw 'Process-level --scale change must start a fresh worker' }
} finally {
    $process.StandardInput.Close()
    if (!$process.WaitForExit(5000)) { $process.Kill($true) }
    $process.Dispose()
}
