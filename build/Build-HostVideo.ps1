# Build the Windows x64 video components. The Framework Host builds its own codec.
[CmdletBinding()]
param([string] $Archive, [string] $Sources, [string] $Payload, [switch] $RtcOnly)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$work = Join-Path $root 'artifacts/video-build'
$output = if ($RtcOnly) { Join-Path $root 'artifacts/video-framework-rtc' } else { Join-Path $root 'artifacts/video-native' }
New-Item -ItemType Directory -Force $work, $output | Out-Null
function Build-NativeVideo {
    if (!$Archive) {
        $Archive = Join-Path $work 'libdatachannel-v0.25.0-windows-x64.zip'
        if (!(Test-Path -LiteralPath $Archive)) {
            Invoke-WebRequest 'https://github.com/paullouisageneau/libdatachannel/releases/download/v0.25.0/libdatachannel-v0.25.0-windows-x64.zip' -OutFile $Archive
        }
    }
    if ((Get-FileHash -LiteralPath $Archive -Algorithm SHA256).Hash -ne '9b7b0bc1446af329290adccde2bc17034991b09ec23321e64115ac8fd9330e52') {
        throw 'Unexpected libdatachannel archive hash.'
    }
    Expand-Archive -LiteralPath $Archive -DestinationPath $work -Force
    $rtc = Join-Path $work 'libdatachannel-v0.25.0-windows-x64'
    $installer = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer'
    $vs = & "$installer/vswhere.exe" -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    if (!$vs) { throw 'Install Visual Studio C++ x64 tools and Windows SDK.' }
    # Newer CRTs import GetSystemTimePreciseAsFileTime, unavailable on Windows 7.
    $runtime = if ($RtcOnly) { '14.4*/x64/Microsoft.VC143.CRT' } else { '*/x64/Microsoft.VC*.CRT' }
    $crt = Get-ChildItem "$vs/VC/Redist/MSVC/$runtime" -Directory |
        Sort-Object { [version]$_.Parent.Parent.Name } -Descending | Select-Object -First 1
    if (!$crt) { throw 'Install the Visual C++ x64 redistributable files (v143 14.4x for Framework).' }
    foreach ($dll in 'msvcp140.dll','vcruntime140.dll','vcruntime140_1.dll') {
        Copy-Item (Join-Path $crt.FullName $dll) (Join-Path $output $dll) -Force
    }
    Copy-Item "$rtc/bin/datachannel.dll" "$output/datachannel.dll" -Force
    Copy-Item "$rtc/LICENSE" "$output/libdatachannel-LICENSE" -Force
    "libdatachannel 0.25.0 source: https://github.com/paullouisageneau/libdatachannel/tree/v0.25.0" |
        Set-Content "$output/libdatachannel-SOURCE"
    if ($RtcOnly) { return }
    $srcDir = Join-Path $root 'src/apps/Host/Platform.Windows/Video/Native'
    $src = Join-Path $srcDir 'Codec.cpp'
    $scaler = Join-Path $srcDir 'Scaler.cpp'
    $shader = Join-Path $srcDir 'ScaleNv12.hlsl'
    Push-Location $work
    try {
        @"
@echo off
set "PATH=$installer;%PATH%"
call "$vs\Common7\Tools\VsDevCmd.bat" -arch=x64 -no_logo || exit /b 1
fxc /nologo /T cs_5_0 /E main /Fh ScaleNv12Cs.h /Vn g_ScaleNv12Cs "$shader" || exit /b 1
cl /nologo /std:c++17 /EHsc /O2 /LD /guard:cf /I. "$src" "$scaler" /link /OUT:UnisonVideo.dll /IMPLIB:UnisonVideo.lib /guard:cf mfplat.lib mfuuid.lib wmcodecdspuuid.lib ole32.lib oleaut32.lib dxgi.lib || exit /b 1
cl /nologo /std:c++17 /EHsc /O2 /guard:cf "$srcDir\Encoder.cpp" /link /OUT:UnisonEncoder.exe /guard:cf UnisonVideo.lib ole32.lib
"@ | Set-Content -Encoding Default build.cmd
        & ./build.cmd
        if ($LASTEXITCODE) { throw 'Media Foundation build failed.' }
        Copy-Item UnisonEncoder.exe "$output/UnisonEncoder.exe" -Force
        Copy-Item UnisonVideo.dll "$output/UnisonVideo.dll" -Force
    } finally { Pop-Location }
}

# Host and Studio can request the same native payload in parallel. Recheck
# freshness under a per-checkout lock before touching the shared build folder.
$files = @()
$lockPath = Join-Path $work 'build.lock'
$deadline = [DateTime]::UtcNow.AddMinutes(5)
while ($true) {
    try {
        $buildLock = [IO.File]::Open($lockPath, 'OpenOrCreate', 'ReadWrite', 'None')
        break
    } catch [IO.IOException] {
        if ([DateTime]::UtcNow -ge $deadline) { throw }
        Start-Sleep -Milliseconds 200
    }
}
try {
    if ($Sources -and $Payload) {
        $newest = (Get-Item -LiteralPath ($Sources.Split(';')) | Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1).LastWriteTimeUtc
        $files = $Payload.Split(';') | ForEach-Object { Join-Path $output $_ }
        if (!($files | Where-Object { [IO.File]::GetLastWriteTimeUtc($_) -lt $newest })) { return }
    }
    Build-NativeVideo
    # Copy-Item preserves the older third-party timestamps.
    foreach ($file in $files) { [IO.File]::SetLastWriteTimeUtc($file, [DateTime]::UtcNow) }
} finally {
    $buildLock.Dispose()
}
