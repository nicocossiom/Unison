# Run in a fresh Windows checkout after building the Windows decoder in Linux.
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = Split-Path $PSScriptRoot -Parent
Set-Location $root
$projects = @(
    'src/endpoint/Loader/Unison.Loader.csproj'
    'src/abstractions/Unison.Abstractions.csproj'
    'src/protocol/Unison.Protocol.csproj'
    'src/endpoint/WinForms/Unison.Endpoint.WinForms.csproj'
    'src/endpoint/Adapters.FormsEx/Unison.Adapters.FormsEx.csproj'
    'src/endpoint/Avalonia/Unison.Endpoint.Avalonia.csproj'
    'src/driver/Testing/Unison.Testing.csproj'
    'src/driver/Templates/Unison.Templates.csproj'
)
function Get-ComponentVersion([string]$Project) {
    $version = (Select-Xml -Path $Project -XPath '//Version').Node.InnerText
    if ($version -notmatch '^\d+\.\d+\.\d+$') { throw "Invalid version in $Project" }
    return $version
}
$version = Get-ComponentVersion 'src/apps/Studio/Desktop/Unison.Studio.Desktop.csproj'
if ($env:GITHUB_REF_TYPE -eq 'tag' -and $env:GITHUB_REF_NAME -cne "v$version") {
    throw "Expected tag v$version for this Studio version."
}
$runtime = Get-ComponentVersion 'src/endpoint/Runtime.WinForms/Unison.Runtime.WinForms.csproj'
$out = Join-Path $root 'artifacts/distribution'
$downloads = Join-Path $out 'downloads'
$packages = Join-Path $out 'packages'
$cli = Join-Path $root 'artifacts/standalone-cli'
if ((Test-Path $out) -or (Test-Path $cli)) { throw 'Use a fresh build directory.' }
New-Item -ItemType Directory -Path $downloads,$packages,$cli | Out-Null

# Pin the exact archives shipped with this build, including the runner's SDK-specific output.
$archives = @(& "$PSScriptRoot/pack-runtime.ps1" -Output "$root/artifacts/runtime")
$driver = Join-Path $root 'src/driver/Driver/AutomationRuntime.cs'
$original = [IO.File]::ReadAllText($driver)
if (!$original.Contains("RuntimeVersion = ""$runtime""")) { throw 'Driver runtime version mismatch.' }
$source = $original
foreach ($framework in 'net48','net10.0-windows') {
    $name = "Unison.Runtime.WinForms.$runtime.$framework.zip"
    $archive = @($archives | Where-Object Name -eq $name)
    if ($archive.Count -ne 1) { throw "Missing $name" }
    Copy-Item $archive[0].FullName $downloads
    $digest = (Get-FileHash $archive[0].FullName -Algorithm SHA256).Hash
    $pattern = '\("' + [regex]::Escape($framework) + '", "([A-F0-9]{64})", destination\)'
    if ($source -notmatch $pattern) { throw "Cannot find runtime pin for $framework" }
    $source = $source.Replace($Matches[1], $digest)
}
try {
    [IO.File]::WriteAllText($driver, $source)
    foreach ($project in $projects) {
        $id = [IO.Path]::GetFileNameWithoutExtension($project)
        $file = "$id.$(Get-ComponentVersion $project).nupkg"
        dotnet pack $project -c Release -o $packages -p:RepositoryUrl=https://github.com/nicocossiom/Unison -p:RepositoryType=git
        if (!(Test-Path "$packages/$file")) { throw "Missing $file" }
        Add-Content "$packages/order.txt" $file -Encoding ascii
    }
    & "$PSScriptRoot/test-loader.ps1" -Artifacts $downloads -Source $packages -Version (Get-ComponentVersion $projects[0]) -RuntimeVersion $runtime

    dotnet run --project build/Package -c Release
    Copy-Item 'artifacts/studio/Unison.Studio-Setup.exe','artifacts/host/Unison.Host-Setup.exe' $downloads
    # Studio merges CLI and UI files. Publish CLI separately so its ZIP contains no Studio files.
    dotnet publish src/apps/Cli -c Release -f net10.0 -r win-x64 --self-contained -p:DebugType=none -o $cli
    Copy-Item 'artifacts/studio/staging/app/server' "$cli/server" -Recurse
    foreach ($required in 'unison.exe','renderer/net48/FormRenderer.exe','renderer/net10.0-windows/FormRenderer.exe',
        'server/Unison.Server.exe','server/host/Unison.Host.exe','server/host-avalonia/Unison.Host.Avalonia.exe') {
        if (!(Test-Path "$cli/$required")) { throw "Missing $required" }
    }
    & "$cli/unison.exe" --version
    & "$cli/server/Unison.Server.exe" --version
    [IO.Compression.ZipFile]::CreateFromDirectory("$cli/server", "$downloads/Unison.Server-win-x64.zip")
    [IO.Compression.ZipFile]::CreateFromDirectory($cli, "$downloads/Unison.Cli-win-x64.zip")
    Get-ChildItem $downloads -File | Sort-Object Name | ForEach-Object {
        "$((Get-FileHash $_.FullName).Hash)  $($_.Name)"
    } | Set-Content "$downloads/SHA256SUMS" -Encoding ascii
} finally {
    [IO.File]::WriteAllText($driver, $original)
}
