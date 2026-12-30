# Windows loopback benchmark. Keep all tools, certificates and media in ignored artifacts.
param([int]$Repeats = 2)
$ErrorActionPreference = 'Stop'
$root = Join-Path $PSScriptRoot '../../artifacts/distribution'
New-Item -ItemType Directory -Force $root | Out-Null
Push-Location $root
try {
    if (!(Test-Path server.zip)) {
        Invoke-WebRequest 'https://github.com/bluenviron/mediamtx/releases/download/v1.23.0/mediamtx_v1.23.0_windows_amd64.zip' -OutFile server.zip
    }
    if ((Get-FileHash server.zip).Hash -ne '4BD2A2D5347C9644FAA1479AACFB6BD7D376870F4B27A60DE829AC8D3C5A1534') {
        throw 'Unexpected MediaMTX archive'
    }
    Expand-Archive server.zip -DestinationPath . -Force
    if (!(Test-Path env/Scripts/python.exe)) { uv venv --python 3.13 env }
    uv pip install --python env/Scripts/python.exe aiortc==1.18.0 websockets==17.4 psutil==7.2.2 aiohttp==3.14.5
    if ($LASTEXITCODE) { throw 'Dependency installation failed' }
    ffmpeg -y -v error -f lavfi -i testsrc2=size=1280x720:rate=15 -frames:v 120 -c:v libx264 -preset veryfast -profile:v baseline -b:v 1500k -maxrate 1500k -bufsize 1500k -g 15 -bf 0 -f h264 source.h264
    if ($LASTEXITCODE) { throw 'Source generation failed' }
    Copy-Item "$PSScriptRoot/distribution.yml" bench.yml -Force
    env/Scripts/python.exe "$PSScriptRoot/distribution.py" $Repeats
    if ($LASTEXITCODE) { throw 'Transport benchmark failed' }
} finally { Pop-Location }
