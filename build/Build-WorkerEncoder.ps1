# Compile just the hardware encoder, without the Host WebRTC dependencies.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$vswhere = "${env:ProgramFiles(x86)}/Microsoft Visual Studio/Installer/vswhere.exe"
$vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vs) { throw 'Install Visual Studio C++ x64 tools and Windows SDK.' }
$work = New-Item -ItemType Directory -Force "$root/artifacts/worker-build"
$out = New-Item -ItemType Directory -Force "$root/artifacts/video-worker"
$src = "$root/src/apps/Host/Platform.Windows/Video/Native/Codec.cpp"
Push-Location $work
try {
    @"
@echo off
set "PATH=$(Split-Path $vswhere);%PATH%"
call "$vs\Common7\Tools\VsDevCmd.bat" -arch=x64 -no_logo || exit /b 1
cl /nologo /std:c++17 /EHsc /O2 /MT /LD /guard:cf "$src" /link /OUT:UnisonVideo.dll /guard:cf mfplat.lib mfuuid.lib wmcodecdspuuid.lib ole32.lib oleaut32.lib dxgi.lib
"@ | Set-Content -Encoding Default build.cmd
    & .\build.cmd
    if ($LASTEXITCODE) { throw 'Worker encoder build failed.' }
    Copy-Item UnisonVideo.dll $out
} finally { Pop-Location }
