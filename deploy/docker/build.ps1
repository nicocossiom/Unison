# Publishes the web Studio and the server, builds their images and saves them to artifacts/docker/*.tar; with -Push,
# also pushes them to the GitLab project's container registry (a token with the api scope, as ../gitlab-token.ps1
# describes; the engine is logged in only for the push).
#   pwsh deploy/docker/build.ps1 [-Engine podman] [-Push]
# Each image has its app's version (the web Studio the Studio's, the server the server's) and is also tagged latest.
param(
    [string]$Engine = 'podman',
    [string]$Registry = 'localhost/unison',
    [switch]$Push
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = Resolve-Path (Join-Path $PSScriptRoot '../..')
$here = $PSScriptRoot
$publish = Join-Path $root 'artifacts/docker/publish'
$out = Join-Path $root 'artifacts/docker'

Remove-Item -Recurse -Force $publish -ErrorAction SilentlyContinue
dotnet publish (Join-Path $root 'src/apps/Studio/Browser') -c Release -o (Join-Path $publish 'studio-web')
# Portable, so that it runs on Linux; the host it copies to lab computers comes with it.
dotnet publish (Join-Path $root 'src/apps/Server') -c Release -o (Join-Path $publish 'server')

$versions = @{
    'studio-web' = (Select-Xml -Path (Join-Path $root 'src/apps/Studio/Desktop/Unison.Studio.Desktop.csproj') -XPath '//Version').Node.InnerText
    'server' = (Select-Xml -Path (Join-Path $root 'src/apps/Server/Unison.Server.csproj') -XPath '//Version').Node.InnerText
}
foreach ($image in 'studio-web', 'server') {
    $Version = $versions[$image]
    $name = "$Registry/${image}:$Version"
    # Podman keeps a health check only in Docker's image format.
    $format = $Engine -eq 'podman' ? @('--format', 'docker') : @()
    & $Engine build @format --build-context "publish=$(Join-Path $publish $image)" -t $name -t "$Registry/${image}:latest" (Join-Path $here $image)
    $tar = Join-Path $out "unison-$image-$Version.tar"
    Remove-Item $tar -ErrorAction SilentlyContinue
    & $Engine save -o $tar $name
    Write-Host "$name -> $tar"
}

if ($Push) {
    if ($Registry -eq 'localhost/unison') { throw 'Specify -Registry when pushing.' }
    . (Join-Path $PSScriptRoot '../gitlab-token.ps1')
    $server = ($Registry -split '/')[0]
    # The engine keeps a login in a file that is not encrypted, so it lasts only as long as the push.
    Get-GitLabToken | & $Engine login --username gitlab --password-stdin $server
    try {
        foreach ($image in 'studio-web', 'server') {
            foreach ($tag in $versions[$image], 'latest') {
                & $Engine push "$Registry/${image}:$tag"
            }
        }
    } finally {
        & $Engine logout $server
    }
}
