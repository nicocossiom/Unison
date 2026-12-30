<#
.SYNOPSIS
    Packs every package of the repository as an unreleased build into artifacts/local-feed (the unison-local source).

.DESCRIPTION
    Each package gets the patch after its own version, with a -dev suffix (0.1.1-dev after 0.1.0), the same each time,
    so apps that test unreleased changes keep one version in their references. Each run removes those versions from the
    NuGet cache, so the next restore takes the new build.

    Releases are packed and published by release.ps1.

    The unison-local source is added to the user's NuGet configuration the first time.
#>
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$feed = Join-Path $root 'artifacts\local-feed'

$ci = Get-Content (Join-Path $root 'ci\gitlab\automation-repo.yml') -Raw
$projects = [regex]::Matches($ci, '(?m)^\s+(\S+\.csproj)\s*$') | ForEach-Object { $_.Groups[1].Value }
if (-not $projects) {
    throw 'No projects found under PACKAGES in ci/gitlab/automation-repo.yml.'
}

New-Item -ItemType Directory -Force $feed | Out-Null
$cache = (dotnet nuget locals global-packages --list) -replace '^global-packages:\s*', ''
foreach ($project in $projects) {
    $path = Join-Path $root $project
    $id = (dotnet msbuild $path -getProperty:PackageId).Trim()
    $version = (dotnet msbuild $path -getProperty:PackageVersion -p:DevBuild=true).Trim()
    dotnet pack $path -c Release -o $feed -p:DevBuild=true --nologo -v q
    if ($LASTEXITCODE -ne 0) {
        throw "Packing $project failed."
    }
    $cached = Join-Path $cache "$($id.ToLowerInvariant())\$version"
    if (Test-Path $cached) {
        Remove-Item -Recurse -Force $cached
    }
    "Packed $id $version"
}

if (-not (dotnet nuget list source | Select-String -SimpleMatch 'unison-local')) {
    dotnet nuget add source $feed --name unison-local | Out-Null
}
