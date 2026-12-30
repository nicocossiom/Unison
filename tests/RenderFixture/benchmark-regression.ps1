# Reproducible automated performance regression benchmark covering both
# compile/edit-to-preview (incremental MSBuild) and standalone renderer paths.
#
# Usage:
#   pwsh -File tests/RenderFixture/benchmark-regression.ps1
#   pwsh -File tests/RenderFixture/benchmark-regression.ps1 -OutputPath artifacts/perf-regression/base.json
#   pwsh -File tests/RenderFixture/benchmark-regression.ps1 -CompareBaseline artifacts/perf-regression/base.json
param(
    [string]$Cli = "src/apps/Cli/bin/Release/net10.0/win-x64/unison.exe",
    [string]$OutputPath,
    [string]$CompareBaseline,
    [double]$MaxRegressionPct = 30.0,
    [double]$MinRegressionMs = 100.0,
    [double]$MaxMemoryRegressionPct = 20.0,
    [double]$MinMemoryRegressionMiB = 8.0,
    [string[]]$Frameworks = @('net10.0-windows', 'net48')
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/../..").Path
$cliPath = if ([IO.Path]::IsPathRooted($Cli)) { $Cli } else { Join-Path $root $Cli }
if (!(Test-Path $cliPath)) { throw "Release CLI not found at $cliPath. Build src/apps/Cli -c Release -r win-x64 first." }

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class PerfGuiRes {
    [DllImport("user32.dll")]
    public static extern uint GetGuiResources(IntPtr hProcess, uint uiFlags);
}
'@

$runId = [guid]::NewGuid().ToString('N').Substring(0, 12)
$work = Join-Path $root "artifacts/perf-regression/$runId"
$outDir = Join-Path $work "out"
New-Item -ItemType Directory -Path $outDir -Force | Out-Null

# Prepare self-contained multi-project copy (ControlsLib + SampleApp with .Designer.cs & .resx)
$libDir = Join-Path $work "ControlsLib"
$appDir = Join-Path $work "SampleApp"
New-Item -ItemType Directory -Path $libDir, $appDir -Force | Out-Null

@'
<Project>
  <PropertyGroup>
    <LangVersion>latest</LangVersion>
    <Nullable>enable</Nullable>
    <GenerateDocumentationFile>false</GenerateDocumentationFile>
  </PropertyGroup>
</Project>
'@ | Set-Content "$work/Directory.Build.props"

@'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFrameworks>net48;net10.0-windows</TargetFrameworks>
    <UseWindowsForms>true</UseWindowsForms>
    <IsPackable>false</IsPackable>
  </PropertyGroup>
</Project>
'@ | Set-Content "$libDir/ControlsLib.csproj"

@'
using System.Drawing;
using System.Windows.Forms;
namespace ControlsLib;
public class AccentBadge : Label
{
    public AccentBadge()
    {
        AutoSize = false;
        Size = new Size(120, 28);
        BackColor = Color.SteelBlue;
        ForeColor = Color.White;
        TextAlign = ContentAlignment.MiddleCenter;
        Text = "Ready";
    }
}
'@ | Set-Content "$libDir/AccentBadge.cs"

@'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFrameworks>net48;net10.0-windows</TargetFrameworks>
    <OutputType>WinExe</OutputType>
    <UseWindowsForms>true</UseWindowsForms>
    <IsPackable>false</IsPackable>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="../ControlsLib/ControlsLib.csproj" />
  </ItemGroup>
</Project>
'@ | Set-Content "$appDir/SampleApp.csproj"

@'
using System;
using System.Windows.Forms;
namespace SampleApp;
internal static class Program
{
    [STAThread]
    static void Main() => Application.Run(new MainDialog());
}
'@ | Set-Content "$appDir/Program.cs"

@'
using System.Windows.Forms;
namespace SampleApp;
public partial class MainDialog : Form
{
    public MainDialog() => InitializeComponent();
}
'@ | Set-Content "$appDir/MainDialog.cs"

$designerTemplate = @'
using System.ComponentModel;
using System.Drawing;
using System.Windows.Forms;
using ControlsLib;
namespace SampleApp;
public partial class MainDialog
{
    private Label titleLabel = null!;
    private Label resxLabel = null!;
    private AccentBadge statusBadge = null!;
    private Button okButton = null!;
    private void InitializeComponent()
    {
        var resources = new ComponentResourceManager(typeof(MainDialog));
        titleLabel = new Label { Name = "titleLabel", Text = "__TITLE__", Location = new Point(16, 16), Size = new Size(200, 24) };
        resxLabel = new Label { Name = "resxLabel", Text = resources.GetString("Greeting") ?? "Missing", Location = new Point(16, 44), Size = new Size(200, 24) };
        statusBadge = new AccentBadge { Name = "statusBadge", Location = new Point(16, 76) };
        okButton = new Button { Name = "okButton", Text = "&OK", Location = new Point(220, 96), Size = new Size(84, 28) };
        SuspendLayout();
        AutoScaleMode = AutoScaleMode.None;
        ClientSize = new Size(340, 144);
        Controls.Add(titleLabel);
        Controls.Add(resxLabel);
        Controls.Add(statusBadge);
        Controls.Add(okButton);
        Text = "Main Dialog";
        ResumeLayout(false);
    }
}
'@
Set-Content "$appDir/MainDialog.Designer.cs" ($designerTemplate.Replace('__TITLE__', 'Title-0')) -NoNewline

$resxTemplate = @'
<?xml version="1.0" encoding="utf-8"?>
<root>
  <resheader name="resmimetype"><value>text/microsoft-resx</value></resheader>
  <resheader name="version"><value>2.0</value></resheader>
  <resheader name="reader"><value>System.Resources.ResXResourceReader, System.Windows.Forms</value></resheader>
  <resheader name="writer"><value>System.Resources.ResXResourceWriter, System.Windows.Forms</value></resheader>
  <data name="Greeting" xml:space="preserve"><value>__RESX__</value></data>
</root>
'@
Set-Content "$appDir/MainDialog.resx" ($resxTemplate.Replace('__RESX__', 'Resx-0')) -NoNewline

function Get-Stats([double[]]$Values) {
    $sorted = @($Values | Sort-Object)
    $n = $sorted.Count
    $mid = [int][Math]::Floor($n / 2)
    $median = if ($n % 2 -eq 1) { $sorted[$mid] } else { ($sorted[$mid - 1] + $sorted[$mid]) / 2.0 }
    $p95Idx = [Math]::Min($n - 1, [int][Math]::Ceiling($n * 0.95) - 1)
    [pscustomobject]@{
        count = $n
        median = [Math]::Round($median, 1)
        p95 = [Math]::Round($sorted[$p95Idx], 1)
        min = [Math]::Round($sorted[0], 1)
        max = [Math]::Round($sorted[-1], 1)
    }
}

function Sample-Worker([int]$ParentPid) {
    $priv = 0.0; $ws = 0.0; $gdi = 0; $user = 0
    foreach ($child in (Get-Process -Name FormRenderer,NativeRenderer -ErrorAction SilentlyContinue)) {
        try {
            if ($child.Parent -and $child.Parent.Id -eq $ParentPid) {
                $priv = [Math]::Max($priv, $child.PrivateMemorySize64 / 1MB)
                $ws = [Math]::Max($ws, $child.WorkingSet64 / 1MB)
                $gdi = [Math]::Max($gdi, [int][PerfGuiRes]::GetGuiResources($child.Handle, 0))
                $user = [Math]::Max($user, [int][PerfGuiRes]::GetGuiResources($child.Handle, 1))
            }
        } catch { } finally { $child.Dispose() }
    }
    [pscustomobject]@{
        workerPrivMiB = [Math]::Round($priv, 1)
        workerWsMiB = [Math]::Round($ws, 1)
        workerGdi = $gdi
        workerUser = $user
    }
}

$metrics = [System.Collections.Generic.List[object]]::new()

function Add-Metric([string]$Name, [string]$Category, [string]$Tfm, [double[]]$SamplesMs, [double]$PeakPrivMiB = 0, [double]$PeakWsMiB = 0, [int]$PeakGdi = 0, [int]$PeakUser = 0) {
    $st = Get-Stats $SamplesMs
    $entry = [pscustomobject]@{
        name = $Name
        category = $Category
        framework = $Tfm
        unit = 'ms'
        count = $st.count
        medianMs = $st.median
        p95Ms = $st.p95
        minMs = $st.min
        maxMs = $st.max
        peakWorkerPrivMiB = [Math]::Round($PeakPrivMiB, 1)
        peakWorkerWsMiB = [Math]::Round($PeakWsMiB, 1)
        peakWorkerGdi = $PeakGdi
        peakWorkerUser = $PeakUser
    }
    $metrics.Add($entry)
    Write-Host ("{0,-34} {1,-16} median={2,7:F1}ms  p95={3,7:F1}ms  priv={4,5:F1}MiB  gdi={5,3} user={6,3}" -f $Name, $Tfm, $st.median, $st.p95, $PeakPrivMiB, $PeakGdi, $PeakUser)
}

foreach ($tfm in $Frameworks) {
    $info = [Diagnostics.ProcessStartInfo]::new($cliPath, 'winforms render --stdin')
    $info.UseShellExecute = $false
    $info.RedirectStandardInput = $true
    $info.RedirectStandardOutput = $true
    $info.CreateNoWindow = $true
    $proc = [Diagnostics.Process]::Start($info)

    function Send-Timed([string[]]$reqArgs) {
        $sw = [Diagnostics.Stopwatch]::StartNew()
        $proc.StandardInput.WriteLine(($reqArgs | ConvertTo-Json -Compress))
        $line = $proc.StandardOutput.ReadLineAsync()
        if (!$line.Wait(180000)) { throw "Benchmark timed out" }
        $sw.Stop()
        $j = $line.Result | ConvertFrom-Json
        if (!$j.success) { throw "Benchmark request failed: $($line.Result)" }
        $w = Sample-Worker $proc.Id
        [pscustomobject]@{ ms = $sw.Elapsed.TotalMilliseconds; json = $j; worker = $w }
    }

    try {
        $designer = "$appDir/MainDialog.Designer.cs"
        $png = "$outDir/$tfm.png"
        $common = @($designer, '--framework', $tfm, '--mode', 'surface', '--inspect', '--output', $png)

        # 1. Cold first build + render
        $cold = Send-Timed $common
        Add-Metric "compile.cold" "compile" $tfm @($cold.ms) $cold.worker.workerPrivMiB $cold.worker.workerWsMiB $cold.worker.workerGdi $cold.worker.workerUser

        # 2. Unchanged persistent .cs preview (1 warmup + 5 measured runs)
        Send-Timed $common | Out-Null
        $unchangedMs = @(); $uPriv = 0.0; $uWs = 0.0; $uGdi = 0; $uUser = 0
        foreach ($i in 1..5) {
            $r = Send-Timed $common
            if ($r.json.build.mode -ne 'up-to-date') { throw "Expected up-to-date on unchanged run, got $($r.json.build.mode)" }
            $unchangedMs += $r.ms
            $uPriv = [Math]::Max($uPriv, $r.worker.workerPrivMiB)
            $uWs = [Math]::Max($uWs, $r.worker.workerWsMiB)
            $uGdi = [Math]::Max($uGdi, $r.worker.workerGdi)
            $uUser = [Math]::Max($uUser, $r.worker.workerUser)
        }
        Add-Metric "compile.unchanged" "compile" $tfm $unchangedMs $uPriv $uWs $uGdi $uUser

        # 3. Edited .Designer.cs incremental build + render (3 edits)
        $editCsMs = @(); $ePriv = 0.0; $eWs = 0.0; $eGdi = 0; $eUser = 0
        foreach ($i in 1..3) {
            Set-Content $designer ($designerTemplate.Replace('__TITLE__', "Title-$i")) -NoNewline
            $r = Send-Timed $common
            if ($r.json.build.mode -ne 'incremental') { throw "Expected incremental on .Designer.cs edit, got $($r.json.build.mode)" }
            $editCsMs += $r.ms
            $ePriv = [Math]::Max($ePriv, $r.worker.workerPrivMiB)
            $eWs = [Math]::Max($eWs, $r.worker.workerWsMiB)
            $eGdi = [Math]::Max($eGdi, $r.worker.workerGdi)
            $eUser = [Math]::Max($eUser, $r.worker.workerUser)
        }
        Add-Metric "compile.edit_cs" "compile" $tfm $editCsMs $ePriv $eWs $eGdi $eUser

        # 4. Edited .resx incremental build + render (3 edits)
        $editResxMs = @(); $rPriv = 0.0; $rWs = 0.0; $rGdi = 0; $rUser = 0
        foreach ($i in 1..3) {
            Set-Content "$appDir/MainDialog.resx" ($resxTemplate.Replace('__RESX__', "Resx-$i")) -NoNewline
            $r = Send-Timed $common
            if ($r.json.build.mode -ne 'incremental') { throw "Expected incremental on .resx edit, got $($r.json.build.mode)" }
            $editResxMs += $r.ms
            $rPriv = [Math]::Max($rPriv, $r.worker.workerPrivMiB)
            $rWs = [Math]::Max($rWs, $r.worker.workerWsMiB)
            $rGdi = [Math]::Max($rGdi, $r.worker.workerGdi)
            $rUser = [Math]::Max($rUser, $r.worker.workerUser)
        }
        Add-Metric "compile.edit_resx" "compile" $tfm $editResxMs $rPriv $rWs $rGdi $rUser

        # 5. Cached .csproj evaluation (3 runs)
        $evalMs = @()
        foreach ($i in 1..3) {
            $r = Send-Timed @("$appDir/SampleApp.csproj", '--framework', $tfm, '--control', 'SampleApp.MainDialog', '--mode', 'surface', '--output', $png)
            $evalMs += $r.ms
        }
        Add-Metric "compile.eval_cached" "compile" $tfm $evalMs

        # 6. Renderer-only paths using built assembly
        $builtDll = $cold.json.assembly

        # 6a. Isolated cold worker (3 runs)
        $isoMs = @()
        foreach ($i in 1..3) {
            $r = Send-Timed @($builtDll, '--control', 'SampleApp.MainDialog', '--mode', 'surface', '--inspect', '--isolate', '--output', $png)
            $isoMs += $r.ms
        }
        Add-Metric "render.isolated" "render" $tfm $isoMs

        # 6b. Warm worker with changing state/size (5 runs after 1 warmup)
        Send-Timed @($builtDll, '--control', 'SampleApp.MainDialog', '--mode', 'surface', '--inspect', '--set', 'titleLabel.Text=Warm0', '--output', $png) | Out-Null
        $warmChangedMs = @(); $wPriv = 0.0; $wWs = 0.0; $wGdi = 0; $wUser = 0
        foreach ($i in 1..5) {
            $w = 340 + ($i % 2) * 40
            $r = Send-Timed @($builtDll, '--control', 'SampleApp.MainDialog', '--mode', 'surface', '--inspect', '--width', "$w", '--set', "titleLabel.Text=Warm$i", '--output', $png)
            if (!$r.json.results[0].render.workerReused) { throw "Expected workerReused on warm changed render" }
            $warmChangedMs += $r.ms
            $wPriv = [Math]::Max($wPriv, $r.worker.workerPrivMiB)
            $wWs = [Math]::Max($wWs, $r.worker.workerWsMiB)
            $wGdi = [Math]::Max($wGdi, $r.worker.workerGdi)
            $wUser = [Math]::Max($wUser, $r.worker.workerUser)
        }
        Add-Metric "render.warm_changed" "render" $tfm $warmChangedMs $wPriv $wWs $wGdi $wUser

        # 6c. Warm worker with identical frame (PNG reuse, 5 runs on fresh worker so all 6 frames stay within 8-frame lifetime)
        Send-Timed @($builtDll, '--control', 'SampleApp.MainDialog', '--mode', 'surface', '--inspect', '--isolate', '--output', $png) | Out-Null
        Send-Timed @($builtDll, '--control', 'SampleApp.MainDialog', '--mode', 'surface', '--inspect', '--output', $png) | Out-Null
        $warmIdentMs = @()
        foreach ($i in 1..5) {
            $r = Send-Timed @($builtDll, '--control', 'SampleApp.MainDialog', '--mode', 'surface', '--inspect', '--output', $png)
            if (!$r.json.results[0].render.pngReused) { throw "Expected pngReused on identical warm render (iter $i)" }
            $warmIdentMs += $r.ms
        }
        Add-Metric "render.warm_identical" "render" $tfm $warmIdentMs
    }
    finally {
        $proc.StandardInput.Close()
        if (!$proc.WaitForExit(5000)) { $proc.Kill($true) }
        $proc.Dispose()
    }
}

$displayInfo = (& $cliPath winforms displays | ConvertFrom-Json).displays | Where-Object primary | Select-Object -First 1
$report = [pscustomobject]@{
    schemaVersion = 1
    timestampUtc = [DateTime]::UtcNow.ToString('o')
    machine = [pscustomobject]@{
        os = [Environment]::OSVersion.VersionString
        processors = [Environment]::ProcessorCount
        dotnetSdk = (& dotnet --version).Trim()
        primaryDpi = if ($displayInfo) { $displayInfo.dpi } else { 0 }
    }
    tolerances = [pscustomobject]@{
        maxRegressionPct = $MaxRegressionPct
        minRegressionMs = $MinRegressionMs
        maxMemoryRegressionPct = $MaxMemoryRegressionPct
        minMemoryRegressionMiB = $MinMemoryRegressionMiB
    }
    metrics = $metrics
}

$dest = if ($OutputPath) { $OutputPath } else { Join-Path $work "results.json" }
$destDir = Split-Path $dest -Parent
if ($destDir -and !(Test-Path $destDir)) { New-Item -ItemType Directory -Path $destDir -Force | Out-Null }
$report | ConvertTo-Json -Depth 6 | Set-Content $dest
Write-Host "`nBenchmark results written to: $dest"

if ($CompareBaseline) {
    if (!(Test-Path $CompareBaseline)) { throw "Baseline file not found: $CompareBaseline" }
    $base = Get-Content $CompareBaseline -Raw | ConvertFrom-Json
    $baseMap = @{}
    foreach ($m in $base.metrics) { $baseMap["$($m.framework)::$($m.name)"] = $m }

    $comparisons = [System.Collections.Generic.List[object]]::new()
    $regressions = 0
    Write-Host "`n--- Noise-Tolerant Comparison vs Baseline ---"
    foreach ($cur in $metrics) {
        $key = "$($cur.framework)::$($cur.name)"
        if (!$baseMap.ContainsKey($key)) { continue }
        $b = $baseMap[$key]
        $deltaMs = [Math]::Round($cur.medianMs - $b.medianMs, 1)
        $pctMs = if ($b.medianMs -gt 0) { [Math]::Round(($deltaMs / $b.medianMs) * 100.0, 1) } else { 0.0 }
        $beyondEnvelope = ($b.count -lt 3) -or ($cur.medianMs -gt ($b.maxMs * 1.05))
        $timeRegressed = ($deltaMs -gt $MinRegressionMs) -and ($pctMs -gt $MaxRegressionPct) -and $beyondEnvelope

        $deltaPriv = [Math]::Round($cur.peakWorkerPrivMiB - $b.peakWorkerPrivMiB, 1)
        $pctPriv = if ($b.peakWorkerPrivMiB -gt 0) { [Math]::Round(($deltaPriv / $b.peakWorkerPrivMiB) * 100.0, 1) } else { 0.0 }
        $memRegressed = ($b.peakWorkerPrivMiB -gt 0) -and ($deltaPriv -gt $MinMemoryRegressionMiB) -and ($pctPriv -gt $MaxMemoryRegressionPct)

        $status = if ($timeRegressed -or $memRegressed) { $regressions++; 'REGRESSED' }
                  elseif ($deltaMs -lt -$MinRegressionMs -and $pctMs -lt -$MaxRegressionPct) { 'IMPROVED' }
                  else { 'PASS' }

        $comparisons.Add([pscustomobject]@{
            key = $key; status = $status
            baselineMedianMs = $b.medianMs; currentMedianMs = $cur.medianMs; deltaMs = $deltaMs; deltaPct = $pctMs
            baselinePrivMiB = $b.peakWorkerPrivMiB; currentPrivMiB = $cur.peakWorkerPrivMiB; deltaPrivMiB = $deltaPriv
        })
        Write-Host ("{0,-10} {1,-42} base={2,7:F1}ms cur={3,7:F1}ms ({4:+0.0;-0.0;0.0}ms / {5:+0.0;-0.0;0.0}%)" -f $status, $key, $b.medianMs, $cur.medianMs, $deltaMs, $pctMs)
    }
    $compPath = Join-Path $work "comparison.json"
    $comparisons | ConvertTo-Json -Depth 4 | Set-Content $compPath
    Write-Host "Comparison written to: $compPath"
    if ($regressions -gt 0) {
        throw "Detected $regressions performance regression(s) exceeding tolerances (${MaxRegressionPct}% and ${MinRegressionMs}ms / ${MaxMemoryRegressionPct}% and ${MinMemoryRegressionMiB}MiB)."
    }
    Write-Host "NO REGRESSIONS DETECTED."
}
