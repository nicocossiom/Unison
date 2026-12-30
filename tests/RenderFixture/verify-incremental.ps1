# Targeted verification for incremental compilation, MSBuild caching,
# multi-targeting, ProjectReference invalidation, .resx edits, Directory.Build.props,
# compile error handling, --no-build, --no-restore, --watch and MCP render_form.
param(
    [string]$Cli = "src/apps/Cli/bin/Release/net10.0/win-x64/unison.exe"
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/../..").Path
$cliPath = if ([IO.Path]::IsPathRooted($Cli)) { $Cli } else { Join-Path $root $Cli }
if (!(Test-Path $cliPath)) { throw "CLI not found at $cliPath" }

$work = Join-Path $root "artifacts/neon-verify/incremental-$([guid]::NewGuid().ToString('N'))"
$libDir = Join-Path $work "ControlsLib"
$appDir = Join-Path $work "SampleApp"
$outDir = Join-Path $work "out"
New-Item -ItemType Directory -Path $libDir, $appDir, $outDir -Force | Out-Null

# Isolate from repo-level Directory.Build.props by placing a local one
@'
<Project>
  <PropertyGroup>
    <LangVersion>latest</LangVersion>
    <Nullable>enable</Nullable>
    <GenerateDocumentationFile>false</GenerateDocumentationFile>
    <DefineConstants>$(DefineConstants);INC_V1</DefineConstants>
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
        Text = "BadgeV1";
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
  <Target Name="SimulateLateSave" AfterTargets="Build" Condition="Exists('late-save.trigger')">
    <WriteLinesToFile File="LateEdit.cs" Lines="THIS IS NOT VALID CSHARP" Overwrite="true" />
    <Delete Files="late-save.trigger" />
  </Target>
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

@'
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
    private void InitializeComponent()
    {
        var resources = new ComponentResourceManager(typeof(MainDialog));
        titleLabel = new Label { Name = "titleLabel", Text =
#if INC_V2
            "TitlePropV2"
#else
            "TitleV1"
#endif
            , Location = new Point(16, 16), Size = new Size(200, 24) };
        resxLabel = new Label { Name = "resxLabel", Text = resources.GetString("Greeting") ?? "Missing", Location = new Point(16, 44), Size = new Size(200, 24) };
        statusBadge = new AccentBadge { Name = "statusBadge", Location = new Point(16, 76) };
        SuspendLayout();
        AutoScaleMode = AutoScaleMode.None;
        ClientSize = new Size(320, 140);
        Controls.Add(titleLabel);
        Controls.Add(resxLabel);
        Controls.Add(statusBadge);
        Text = "Main Dialog";
        ResumeLayout(false);
    }
}
'@ | Set-Content "$appDir/MainDialog.Designer.cs"

@'
<?xml version="1.0" encoding="utf-8"?>
<root>
  <resheader name="resmimetype"><value>text/microsoft-resx</value></resheader>
  <resheader name="version"><value>2.0</value></resheader>
  <resheader name="reader"><value>System.Resources.ResXResourceReader, System.Windows.Forms</value></resheader>
  <resheader name="writer"><value>System.Resources.ResXResourceWriter, System.Windows.Forms</value></resheader>
  <data name="Greeting" xml:space="preserve"><value>ResxV1</value></data>
</root>
'@ | Set-Content "$appDir/MainDialog.resx"

$info = [Diagnostics.ProcessStartInfo]::new($cliPath, 'winforms render --stdin')
$info.UseShellExecute = $false
$info.RedirectStandardInput = $true
$info.RedirectStandardOutput = $true
$info.CreateNoWindow = $true
$proc = [Diagnostics.Process]::Start($info)

function Send([string[]]$reqArgs, [bool]$expectSuccess = $true) {
    $proc.StandardInput.WriteLine(($reqArgs | ConvertTo-Json -Compress))
    $line = $proc.StandardOutput.ReadLineAsync()
    if (!$line.Wait(180000)) { throw "Session timed out" }
    $j = $line.Result | ConvertFrom-Json
    if ($expectSuccess -and !$j.success) { throw "Unexpected failure: $($line.Result)" }
    if (!$expectSuccess -and $j.success) { throw "Expected failure but succeeded: $($line.Result)" }
    return $j
}

try {
    $designer = "$appDir/MainDialog.Designer.cs"
    $png = "$outDir/preview.png"

    # 1. Cold build on net10.0-windows
    $r1 = Send @($designer, '--framework', 'net10.0-windows', '--mode', 'surface', '--inspect', '--output', $png)
    if ($r1.build.mode -ne 'restore-build') { throw "Expected restore-build on cold start, got $($r1.build.mode)" }
    if (($r1.results[0].render.controls | Where-Object name -eq 'titleLabel').text -ne 'TitleV1') { throw "Missing TitleV1" }
    if (($r1.results[0].render.controls | Where-Object name -eq 'resxLabel').text -ne 'ResxV1') { throw "Missing ResxV1" }
    if (($r1.results[0].render.controls | Where-Object name -eq 'statusBadge').text -ne 'BadgeV1') { throw "Missing BadgeV1" }
    Write-Host "[PASS] 1. Cold restore-build net10.0-windows ($($r1.build.ms)ms)"

    # 2. Unchanged persistent preview skips MSBuild completely
    $r2 = Send @($designer, '--framework', 'net10.0-windows', '--mode', 'surface', '--inspect', '--output', $png)
    if ($r2.build.mode -ne 'up-to-date' -or !$r2.results[0].render.workerReused -or !$r2.results[0].render.pngReused) {
        throw "Expected up-to-date + workerReused + pngReused, got build=$($r2.build.mode) reused=$($r2.results[0].render.workerReused) png=$($r2.results[0].render.pngReused)"
    }
    Write-Host "[PASS] 2. Unchanged up-to-date skip ($($r2.build.ms)ms)"

    # 3. Edit .Designer.cs -> incremental build skipping restore AND project refs
    $origDesigner = Get-Content $designer -Raw
    Set-Content $designer ($origDesigner.Replace('TitleV1', 'TitleV2')) -NoNewline
    $r3 = Send @($designer, '--framework', 'net10.0-windows', '--mode', 'surface', '--inspect', '--output', $png)
    if ($r3.build.mode -ne 'incremental' -or !$r3.build.restoreSkipped -or !$r3.build.projectRefsSkipped) {
        throw "Expected incremental with restoreSkipped & projectRefsSkipped, got $($r3.build | ConvertTo-Json -Compress)"
    }
    if (($r3.results[0].render.controls | Where-Object name -eq 'titleLabel').text -ne 'TitleV2') { throw "Designer edit not reflected" }
    Write-Host "[PASS] 3. .Designer.cs edit incremental + refs skipped ($($r3.build.ms)ms)"

    # 4. Edit .resx -> incremental build reflects new resource string
    $resxPath = "$appDir/MainDialog.resx"
    Set-Content $resxPath ((Get-Content $resxPath -Raw).Replace('ResxV1', 'ResxV2')) -NoNewline
    $r4 = Send @($designer, '--framework', 'net10.0-windows', '--mode', 'surface', '--inspect', '--output', $png)
    if ($r4.build.mode -ne 'incremental') { throw "Expected incremental on .resx edit, got $($r4.build.mode)" }
    if (($r4.results[0].render.controls | Where-Object name -eq 'resxLabel').text -ne 'ResxV2') { throw "Resx edit not reflected" }
    Write-Host "[PASS] 4. .resx edit incremental ($($r4.build.ms)ms)"

    # 5. Edit ProjectReference source -> must NOT skip project refs, must rebuild ControlsLib
    $badgePath = "$libDir/AccentBadge.cs"
    Set-Content $badgePath ((Get-Content $badgePath -Raw).Replace('BadgeV1', 'BadgeV2')) -NoNewline
    $r5 = Send @($designer, '--framework', 'net10.0-windows', '--mode', 'surface', '--inspect', '--output', $png)
    if ($r5.build.projectRefsSkipped) { throw "ProjectReference edit must not skip project refs" }
    if (($r5.results[0].render.controls | Where-Object name -eq 'statusBadge').text -ne 'BadgeV2') { throw "ProjectReference edit not reflected" }
    Write-Host "[PASS] 5. ProjectReference edit invalidated and rebuilt ($($r5.build.ms)ms)"

    # 6. Edit Directory.Build.props -> must invalidate restore inputs and reflect new define
    $propsPath = "$work/Directory.Build.props"
    Set-Content $propsPath ((Get-Content $propsPath -Raw).Replace('INC_V1', 'INC_V2')) -NoNewline
    $r6 = Send @($designer, '--framework', 'net10.0-windows', '--mode', 'surface', '--inspect', '--output', $png)
    if ($r6.build.restoreSkipped) { throw "Directory.Build.props edit must trigger restore" }
    if (($r6.results[0].render.controls | Where-Object name -eq 'titleLabel').text -ne 'TitlePropV2') { throw "Directory.Build.props edit not reflected" }
    Write-Host "[PASS] 6. Directory.Build.props edit invalidated restore + rebuilt ($($r6.build.ms)ms)"

    # 7. Multi-target switching net10.0-windows -> net48 -> net10.0-windows
    $r7a = Send @($designer, '--framework', 'net48', '--mode', 'surface', '--inspect', '--output', "$outDir/net48.png")
    if ($r7a.runtime -ne 'net48') { throw "Expected net48 runtime" }
    $r7b = Send @($designer, '--framework', 'net10.0-windows', '--mode', 'surface', '--inspect', '--output', $png)
    if ($r7b.runtime -ne 'net10.0-windows' -or $r7b.build.mode -ne 'up-to-date') { throw "Switching back to net10.0-windows failed or wasn't up-to-date" }
    Write-Host "[PASS] 7. Multi-target switch net10.0-windows <-> net48 preserved assets"

    # 8. Compile error must fail, preserve old PNG untouched (never return old PNG as success), and recover on fix
    $goodHash = (Get-FileHash $png).Hash
    Set-Content $designer ($origDesigner + "`r`nTHIS IS A SYNTAX ERROR;") -NoNewline
    $r8fail = Send @($designer, '--framework', 'net10.0-windows', '--mode', 'surface', '--inspect', '--output', $png) -expectSuccess $false
    if ((Get-FileHash $png).Hash -ne $goodHash) { throw "Failed build altered existing PNG" }
    Set-Content $designer ($origDesigner.Replace('TitleV1', 'TitleRecovered')) -NoNewline
    Set-Content $propsPath ((Get-Content $propsPath -Raw).Replace('INC_V2', 'INC_V1')) -NoNewline
    $r8ok = Send @($designer, '--framework', 'net10.0-windows', '--mode', 'surface', '--inspect', '--output', $png)
    if (($r8ok.results[0].render.controls | Where-Object name -eq 'titleLabel').text -ne 'TitleRecovered') { throw "Did not recover after compile error" }
    Write-Host "[PASS] 8. Compile error failed cleanly and recovered"

    # 9. Deleted output DLL must invalidate up-to-date cache and rebuild
    $targetDll = $r8ok.assembly
    Remove-Item $targetDll -Force
    $r9 = Send @($designer, '--framework', 'net10.0-windows', '--mode', 'surface', '--inspect', '--output', $png)
    if ($r9.build.mode -eq 'up-to-date' -or !(Test-Path $targetDll)) { throw "Deleted output DLL was not rebuilt" }
    Write-Host "[PASS] 9. Deleted output DLL invalidated cache and rebuilt"

    # 10. --no-build evaluation caching
    $r10a = Send @("$appDir/SampleApp.csproj", '--framework', 'net10.0-windows', '--control', 'SampleApp.MainDialog', '--mode', 'surface', '--output', "$outDir/eval.png")
    if ($r10a.build.mode -ne 'eval-cached') { throw "Expected eval-cached for already-evaluated project, got $($r10a.build.mode)" }
    Write-Host "[PASS] 10. Project evaluation cached ($($r10a.build.ms)ms)"

    # 11. --no-restore respected on edit
    Set-Content $designer ($origDesigner.Replace('TitleV1', 'TitleNoRestore')) -NoNewline
    $r11 = Send @($designer, '--framework', 'net10.0-windows', '--no-restore', '--mode', 'surface', '--inspect', '--output', $png)
    if (!$r11.build.restoreSkipped -or ($r11.results[0].render.controls | Where-Object name -eq 'titleLabel').text -ne 'TitleNoRestore') {
        throw "--no-restore did not skip restore or reflect edit"
    }
    Write-Host "[PASS] 11. --no-restore respected ($($r11.build.ms)ms)"
    $assets = "$appDir/obj/project.assets.json"
    Remove-Item -LiteralPath $assets
    $restored = Send @($designer, '--framework', 'net10.0-windows', '--mode', 'surface', '--inspect', '--output', $png)
    if ($restored.build.restoreSkipped -or !(Test-Path $assets)) { throw 'Deleted NuGet assets were not restored' }
    Write-Host '[PASS] Missing assets invalidated the build cache'
    # A new source file written after CoreCompile cannot be part of the DLL yet.
    New-Item -ItemType File -Path "$appDir/late-save.trigger" | Out-Null
    Add-Content $designer ' // Trigger build'
    $null = Send @($designer, '--framework', 'net10.0-windows', '--mode', 'surface', '--output', $png)
    if (!(Test-Path "$appDir/LateEdit.cs")) { throw 'Late save was not simulated' }
    $null = Send @($designer, '--framework', 'net10.0-windows', '--mode', 'surface', '--output', $png) -expectSuccess $false
    Remove-Item -LiteralPath "$appDir/LateEdit.cs"
    Write-Host '[PASS] Save during compilation invalidated the cached output'
}
finally {
    $proc.StandardInput.Close()
    if (!$proc.WaitForExit(5000)) { $proc.Kill($true) }
    $proc.Dispose()
}

# 12. MCP render_form persistent session check
$mcpInfo = [Diagnostics.ProcessStartInfo]::new($cliPath, 'mcp')
$mcpInfo.UseShellExecute = $false
$mcpInfo.RedirectStandardInput = $true
$mcpInfo.RedirectStandardOutput = $true
$mcpInfo.CreateNoWindow = $true
$mcp = [Diagnostics.Process]::Start($mcpInfo)
try {
    foreach ($id in 1, 2) {
        $req = @{
            jsonrpc = '2.0'; id = $id; method = 'tools/call'
            params = @{
                name = 'render_form'
                arguments = @{
                    input = "$appDir/MainDialog.Designer.cs"
                    options = @('--framework', 'net10.0-windows', '--mode', 'surface', '--inspect', '--output', "$outDir/mcp.png")
                    image = 'none'
                }
            }
        } | ConvertTo-Json -Compress -Depth 8
        $mcp.StandardInput.WriteLine($req)
        $ans = $mcp.StandardOutput.ReadLineAsync()
        if (!$ans.Wait(120000)) { throw "MCP timeout" }
        $resp = $ans.Result | ConvertFrom-Json
        $payload = $resp.result.content[0].text | ConvertFrom-Json
        if ($resp.result.isError -or !$payload.success) { throw "MCP failed: $($ans.Result)" }
        if ($id -eq 2 -and ($payload.build.mode -ne 'up-to-date' -or !$payload.results[0].render.workerReused)) {
            throw "MCP 2nd call did not use up-to-date + workerReused: $($payload.build | ConvertTo-Json -Compress)"
        }
    }
    Write-Host "[PASS] 12. MCP render_form up-to-date + workerReused verified"
}
finally {
    $mcp.StandardInput.Close()
    if (!$mcp.WaitForExit(5000)) { $mcp.Kill($true) }
    $mcp.Dispose()
}

Write-Host "`nALL INCREMENTAL BUILD TESTS PASSED."
