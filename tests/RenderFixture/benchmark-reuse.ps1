# Compare the same sequence in isolated processes and one short-lived worker.
# Pass trusted local assembly paths only. Run after building the Release CLI.
param(
    [Parameter(Mandatory)][string]$Assembly,
    [Parameter(Mandatory)][string]$Control,
    [string]$Font,
    [int]$Width = 320,
    [int]$Height = 140,
    [ValidateRange(2,8)][int]$Count = 4
)
$ErrorActionPreference = 'Stop'
$inputPath = (Resolve-Path $Assembly).Path
$root = (Resolve-Path "$PSScriptRoot/../..").Path
$folder = Join-Path $root "artifacts/reuse/$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $folder | Out-Null
$sizes = foreach ($i in 0..($Count-1)) { ,@(($Width + 40*($i%2)), ($Height + 20*($i%2))) }
@{sizes=$sizes} | ConvertTo-Json -Depth 4 | Set-Content "$folder/matrix.json"
foreach ($mode in 'isolated','reuse') {
    $info = [Diagnostics.ProcessStartInfo]::new("$root/src/apps/Cli/bin/Release/net10.0/win-x64/unison.exe")
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    foreach ($arg in @('winforms','render',$inputPath,'--control',$Control,'--mode','surface','--native-dpi',
        '--matrix',"$folder/matrix.json",'--output',"$folder/$mode.png")) { $info.ArgumentList.Add($arg) }
    if ($mode -eq 'isolated') { $info.ArgumentList.Add('--isolate') }
    if ($Font) { $info.ArgumentList.Add('--font'); $info.ArgumentList.Add($Font) }
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $process = [Diagnostics.Process]::Start($info)
    try {
        $output = $process.StandardOutput.ReadToEndAsync()
        $peak = 0
        $workerPeak = 0L
        $workerPrivate = 0L
        $cpu = @{}
        while (!$process.WaitForExit(50)) {
            $process.Refresh()
            $bytes = $process.WorkingSet64
            foreach ($child in (Get-Process -Name NativeRenderer,FormRenderer -ErrorAction SilentlyContinue)) {
                try {
                    if ($child.Parent.Id -eq $process.Id) {
                        $workerPeak = [Math]::Max($workerPeak, $child.PeakWorkingSet64)
                        $workerPrivate = [Math]::Max($workerPrivate, $child.PrivateMemorySize64)
                        $bytes += $child.WorkingSet64
                        $cpu[$child.Id] = $child.TotalProcessorTime.TotalMilliseconds
                    }
                } catch [InvalidOperationException] { } finally { $child.Dispose() }
            }
            $peak = [Math]::Max([long]$peak,[long]$bytes)
        }
        $timer.Stop()
        $output.Result | Set-Content "$folder/$mode.json"
        $report = $output.Result | ConvertFrom-Json
        if ($process.ExitCode -or !$report.success -or $report.results.Count -ne $Count -or
            ($report.sharedWorker -ne ($mode -eq 'reuse'))) { throw $output.Result }
        $hashes = @($report.results | ForEach-Object { (Get-FileHash $_.output).Hash })
        if ($mode -eq 'isolated') { $reference = $hashes }
        $mismatches = @(0..($Count-1) | Where-Object { $hashes[$_] -ne $reference[$_] })
        [pscustomobject]@{
            Mode=$mode; Images=$Count; Milliseconds=$timer.ElapsedMilliseconds
            SampledMiB=[Math]::Round($peak/1MB)
            WorkerPeakMiB=[Math]::Round($workerPeak/1MB)
            WorkerSampledPrivateMiB=[Math]::Round($workerPrivate/1MB)
            SampledCpuMs=[Math]::Round($process.TotalProcessorTime.TotalMilliseconds+($cpu.Values | Measure-Object -Sum).Sum)
            DifferentImages=$mismatches.Count; Folder=$folder
        }
        if ($mismatches.Count) { throw "PNG differences at indexes $mismatches in $folder" }
    } finally { $process.Dispose() }
}
