# Use a clean consumer outside the checkout with no project references or inherited build targets.
param(
    [string]$Artifacts = "$PSScriptRoot/../artifacts/runtime",
    [string]$Source = $Artifacts,
    [string]$Version = '0.1.0',
    [string]$RuntimeVersion = $Version
)
$ErrorActionPreference = 'Stop'
$work = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid()))
Copy-Item "$PSScriptRoot/../tests/Loader/Program.cs" $work
@"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFrameworks>net48;net10.0-windows</TargetFrameworks>
    <OutputType>Exe</OutputType>
    <DisableWinExeOutputInference>true</DisableWinExeOutputInference>
    <UseWindowsForms>true</UseWindowsForms>
    <LangVersion>latest</LangVersion>
    <AutomaticallyUseReferenceAssemblyPackages>false</AutomaticallyUseReferenceAssemblyPackages>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Unison.Loader" Version="[$Version]" />
  </ItemGroup>
</Project>
"@ | Set-Content "$work/Probe.csproj"
@"
<configuration><packageSources><clear/><add key="Unison" value="$Source"/></packageSources></configuration>
"@ | Set-Content "$work/NuGet.Config"
dotnet restore "$work/Probe.csproj" --no-http-cache --packages "$work/packages" -p:NuGetAudit=false
if ($LASTEXITCODE) { throw 'Restore failed' }
Get-FileHash "$work/packages/unison.loader/$Version/unison.loader.$Version.nupkg" | Format-List
dotnet build "$work/Probe.csproj" --no-restore -c Release
if ($LASTEXITCODE) { throw 'Consumer build failed' }
foreach ($framework in 'net48', 'net10.0-windows') {
    $bin = "$work/bin/Release/$framework"
    $app = "$bin/Probe.exe"
    if ((Get-ChildItem "$bin/*.dll" -Exclude Probe.dll,Unison.Loader.dll)) { throw "Unexpected runtime dependencies" }
    & $app absent
    if ($LASTEXITCODE) { throw 'Started without runtime' }
    New-Item -ItemType Directory "$bin/Automation" | Out-Null
    & $app broken
    if ($LASTEXITCODE) { throw 'Expected a diagnostic for incomplete installation' }
    Expand-Archive "$Artifacts/Unison.Runtime.WinForms.$RuntimeVersion.$framework.zip" $bin -Force
    & $app ordinary
    if ($LASTEXITCODE) { throw "Ordinary startup failed on $framework" }
    & $app requested --automation-port 0 --automation-port-file "$bin/port" --automation-input messages --automation-speed slow
    if ($LASTEXITCODE) { throw "Requested startup failed on $framework" }
    Expand-Archive "$Artifacts/Unison.Runtime.WinForms.$RuntimeVersion.$framework.zip" "$bin/Custom"
    Set-Content "$bin/Custom/Automation/UnrelatedHostDependency.dll" 'invalid assembly'
    $hash = (Get-FileHash "$bin/Custom/Automation/UnrelatedHostDependency.dll").Hash
    Add-Content "$bin/Custom/Automation/runtime.sha256" "$hash  UnrelatedHostDependency.dll"
    Add-Content "$bin/Automation/runtime.sha256" "$hash  MissingDependency.dll"
    & $app broken
    if ($LASTEXITCODE) { throw "Missing dependency went undetected on $framework" }
    & $app custom
    if ($LASTEXITCODE) { throw "Custom startup failed on $framework" }
    "Passed $framework"
}
