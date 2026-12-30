# The Framework Host uses the x64 Media Foundation encoders. Link the CRT statically.
param([Parameter(Mandatory)][string] $OutputDirectory)
$ErrorActionPreference = 'Stop'
$installer = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer'
$vs = & "$installer/vswhere.exe" -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vs) { throw 'Install Visual Studio with v143 x64 tools and the Windows SDK.' }
$src = Join-Path (Split-Path $PSScriptRoot) 'src/apps/Host/Platform.Windows/Video/Native/Codec.cpp'
New-Item -ItemType Directory -Force $OutputDirectory | Out-Null
Push-Location $OutputDirectory
try {
    @"
@echo off
set "PATH=$installer;%PATH%"
call "$vs\Common7\Tools\VsDevCmd.bat" -arch=x64 -vcvars_ver=14.4 -no_logo || exit /b 1
cl /nologo /std:c++17 /EHsc /O2 /MT /LD /guard:cf /DUNISON_WIN7 /D_WIN32_WINNT=0x0601 "$src" /link /OUT:UnisonVideo.dll /SUBSYSTEM:WINDOWS,6.01 /guard:cf mfplat.lib mfuuid.lib wmcodecdspuuid.lib ole32.lib oleaut32.lib
"@ | Set-Content -Encoding Default build.cmd
    & ./build.cmd
    if ($LASTEXITCODE) { throw 'Framework H.264 encoder build failed.' }
} finally { Pop-Location }
