<#
.SYNOPSIS
Shows which packages and apps changed since their last release, and publishes those whose version was raised.

.DESCRIPTION
Each package and app has its own version, in its project (docs/packages-and-versions.md), and each release of it a
tag: <name>/v<version>, such as testing/v0.6.0 or studio/v0.8.0.

Without -Publish it lists each one: its version, whether that version is released, and whether its sources (its folder
and the projects it references) changed since its last release. To release, raise the version of what changed, commit,
push, then run it with -Publish.

With -Publish it publishes every one whose version has no tag yet:
  packages   packed and pushed to this project's GitLab package registry, dependencies first.
  studio     its installer and update files; installed Studios look for updates in studio/win
  host       its installer
then tags each one on the commit checked out, which must be on origin. A package is refused when one of the packages
it depends on is at a version neither released nor released with it. The Studio installer carries the command line
and the server, so a new version of either needs a new Studio version too.

-Only packages, -Only runtimes or -Only apps publishes just those, as when an app's installer needs a tool that needs the packages
first.

Publishing needs a GitLab token with the api scope, as gitlab-token.ps1 describes.
#>
param(
    [switch]$Publish,
    [ValidateSet('packages', 'apps', 'runtimes')]
    [string]$Only,
    [string]$Project = $env:CI_PROJECT_ID,
    [string]$GitLab = $env:CI_SERVER_URL
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent

function Get-ProjectXml([string]$Path) { [xml](Get-Content $Path -Raw) }

function Get-Version([string]$Path) {
    $version = (Get-ProjectXml $Path).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
    if (-not $version) { throw "$Path sets no <Version>." }
    "$version".Trim()
}

# The project's folder and those of every project it references, directly or not.
function Get-Sources([string]$Path, [hashtable]$Seen = @{}) {
    $full = [IO.Path]::GetFullPath($Path)
    if ($Seen.ContainsKey($full)) { return }
    $Seen[$full] = $true
    Split-Path $full -Parent
    foreach ($reference in (Get-ProjectXml $full).Project.ItemGroup.ProjectReference) {
        if ($reference -and $reference.Include) {
            Get-Sources (Join-Path (Split-Path $full -Parent) $reference.Include) $Seen
        }
    }
}

$ci = Get-Content (Join-Path $root 'ci\gitlab\automation-repo.yml') -Raw
$components = @(
    [pscustomobject]@{
        Name = 'Runtime.WinForms'; Tag = 'runtime-winforms'; Kind = 'runtime'
        Path = Join-Path $root 'src/endpoint/Runtime.WinForms/Unison.Runtime.WinForms.csproj'
    }
    foreach ($path in [regex]::Matches($ci, '(?m)^\s+(\S+\.csproj)\s*$') | ForEach-Object { $_.Groups[1].Value }) {
        $name = [IO.Path]::GetFileNameWithoutExtension($path) -replace '^Unison\.', ''
        [pscustomobject]@{ Name = $name; Tag = ($name -replace '\.', '-').ToLowerInvariant(); Kind = 'package'; Path = Join-Path $root $path }
    }
    foreach ($app in @(
            @{ Name = 'Studio'; Path = 'src\apps\Studio\Desktop\Unison.Studio.Desktop.csproj' },
            @{ Name = 'Cli'; Path = 'src\apps\Cli\Unison.Cli.csproj' },
            @{ Name = 'Server'; Path = 'src\apps\Server\Unison.Server.csproj' },
            @{ Name = 'Host'; Path = 'src\apps\Host\Unison.Host.csproj' }
        )) {
        [pscustomobject]@{ Name = $app.Name; Tag = $app.Name.ToLowerInvariant(); Kind = 'app'; Path = Join-Path $root $app.Path }
    }
)

git -C $root fetch -q --tags origin
$tags = @(git -C $root tag --list)
foreach ($component in $components) {
    $component | Add-Member Version (Get-Version $component.Path)
    $released = @($tags | Where-Object { $_ -like "$($component.Tag)/v*" } | ForEach-Object { $_.Substring($component.Tag.Length + 2) })
    $component | Add-Member Released ($released -contains $component.Version)
    $previous = @($released | Where-Object { [version]$_ -le [version]$component.Version })
    $last = if ($previous) {
        "$($component.Tag)/v$($previous | Sort-Object { [version]$_ } | Select-Object -Last 1)"
    }
    # Keep historical tags in Git. For the republished 0.1 baseline compare against its actual source.
    if ($last -like '*/v0.1.0' -and $tags -contains 'reset/0.1.0') { $last = 'reset/0.1.0' }
    $component | Add-Member LastRelease $last
    $sources = @(Get-Sources $component.Path | ForEach-Object { [IO.Path]::GetRelativePath($root, $_) })
    $changed = if ($last) {
        git -C $root diff --quiet $last HEAD -- @sources
        $LASTEXITCODE -ne 0
    } else { $true }
    $component | Add-Member Changed $changed
}

if (-not $Publish) {
    $components | ForEach-Object {
        [pscustomobject]@{
            Name = $_.Name
            Version = $_.Version
            Released = if ($_.Released) { 'yes' } else { 'no: publishes' }
            'Changed since' = if (-not $_.LastRelease) { 'never released' } elseif ($_.Changed) { "$($_.LastRelease): yes" } else { "$($_.LastRelease): no" }
        }
    } | Format-Table -AutoSize
    $stale = @($components | Where-Object { $_.Released -and $_.Changed })
    if ($stale) { "Changed but at a released version: $($stale.Name -join ', '). Raise their versions to release them." }
    return
}

$pending = @($components | Where-Object { -not $_.Released -and (-not $Only -or $_.Kind -eq $Only.TrimEnd('s')) })
if (-not $pending) { 'Every version is released.'; return }

$commit = (git -C $root rev-parse HEAD).Trim()
if (git -C $root status --porcelain --untracked-files=no) { throw 'There are uncommitted changes; commit and push them first.' }
if (-not (git -C $root branch -r --contains $commit)) { throw "Commit $commit is not on origin; push it first." }
$byName = @{}
foreach ($component in $components) { $byName[$component.Name] = $component }
$studioCarries = @($pending | Where-Object { $_.Name -in 'Cli', 'Server' })
if ($studioCarries -and $byName['Studio'].Released) {
    throw "The Studio installer carries $($studioCarries.Name -join ' and '): raise the Studio's version too."
}

. (Join-Path $PSScriptRoot 'gitlab-token.ps1')
if (!$Project -or !$GitLab) { throw 'Set -Project and -GitLab before publishing.' }
$token = Get-GitLabToken
$headers = @{ 'PRIVATE-TOKEN' = $token }
$api = "$GitLab/api/v4/projects/$Project"
$generic = "$api/packages/generic"

# ---- Packages ---------------------------------------------------------------------------------------------------------
$packages = @($pending | Where-Object Kind -eq 'package')
$runtime = $pending | Where-Object Kind -eq 'runtime'
$output = Join-Path $root "artifacts/releases/$commit/$([guid]::NewGuid())"
if ($runtime) {
    $archives = @(& "$PSScriptRoot/pack-runtime.ps1" -Output $output)
    if ($archives.Count -ne 2) { throw 'Expected two WinForms archives.' }
}
if ($packages) {
    foreach ($package in $packages) {
        dotnet pack $package.Path -c Release -o $output --nologo -v q
        if ($LASTEXITCODE -ne 0) { throw "Packing $($package.Name) failed." }
    }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    foreach ($package in $packages) {
        $file = Join-Path $output "Unison.$($package.Name).$($package.Version).nupkg"
        $zip = [IO.Compression.ZipFile]::OpenRead($file)
        try {
            $entry = $zip.Entries | Where-Object { $_.FullName -like '*.nuspec' } | Select-Object -First 1
            [xml]$nuspec = (New-Object IO.StreamReader($entry.Open())).ReadToEnd()
        } finally { $zip.Dispose() }
        foreach ($dependency in $nuspec.GetElementsByTagName('dependency') | Where-Object { $_.id -like 'Unison.*' }) {
            $needed = $byName[$dependency.id.Substring('Unison.'.Length)]
            $version = $dependency.version.Trim('[', ']', '(', ')').Split(',')[0]
            if (-not $needed -or ($needed.Version -ne $version) -or -not ($needed.Released -or $packages -contains $needed)) {
                throw "$($package.Name) $($package.Version) needs $($dependency.id) $version, which is not released."
            }
        }
    }
}
if ($runtime -and $byName['Loader'] -in $packages) {
    & "$PSScriptRoot/test-loader.ps1" -Artifacts $output -Version $byName['Loader'].Version -RuntimeVersion $runtime.Version
}
if ($packages) {
    $feed = "$api/packages/nuget/index.json"
    foreach ($package in $packages) {
        $file = Join-Path $output "Unison.$($package.Name).$($package.Version).nupkg"
        $result = dotnet nuget push $file --source $feed --api-key $token --skip-duplicate 2>&1
        if ($LASTEXITCODE -ne 0) { throw "Unison.$($package.Name) $($package.Version): $($result -join "`n")" }
        "Pushed Unison.$($package.Name) $($package.Version)"
    }
}

# ---- Apps -------------------------------------------------------------------------------------------------------------
function Send-File([string]$Path, [string]$Package, [string]$PackageVersion) {
    $name = Split-Path $Path -Leaf
    # A name uploaded again is kept as a second file; the old one goes, so that only the new one is served.
    # In parentheses, so that the JSON array's items go down the pipeline one by one.
    $existing = (Invoke-RestMethod "$api/packages?package_type=generic&package_name=$Package&package_version=$PackageVersion" -Headers $headers) |
        Where-Object { $_.name -eq $Package -and $_.version -eq $PackageVersion }
    foreach ($stored in $existing) {
        foreach ($file in ((Invoke-RestMethod "$api/packages/$($stored.id)/package_files?per_page=100" -Headers $headers) | Where-Object file_name -eq $name)) {
            Invoke-RestMethod "$api/packages/$($stored.id)/package_files/$($file.id)" -Method Delete -Headers $headers | Out-Null
        }
    }
    Invoke-RestMethod "$generic/$Package/$PackageVersion/$name" -Method Put -Headers $headers -InFile $Path -TimeoutSec 1800 | Out-Null
    Write-Host "Uploaded $Package/$PackageVersion/$name"
    "$generic/$Package/$PackageVersion/$name"
}

function New-Release([pscustomobject]$App, [string]$Title, [string]$Notes, [object[]]$Links) {
    $tag = "$($App.Tag)/v$($App.Version)"
    $range = if ($App.LastRelease) { "$($App.LastRelease)..$commit" } else { "$commit~1..$commit" }
    $sources = @(Get-Sources $App.Path | ForEach-Object { [IO.Path]::GetRelativePath($root, $_) })
    $changes = git -C $root log --first-parent --format='- %s' $range -- @sources
    $body = @{
        tag_name = $tag
        ref = $commit
        name = "$Title $($App.Version)"
        description = "$Notes`n`n$($changes -join "`n")"
        assets = @{ links = @($Links) }
    } | ConvertTo-Json -Depth 5
    Invoke-RestMethod "$api/releases" -Method Post -Headers $headers -ContentType 'application/json' -Body $body | Out-Null
    "Released ${tag}: $api/releases/$([uri]::EscapeDataString($tag))"
}

if ($runtime) {
    $links = foreach ($archive in $archives) {
        $url = "$generic/runtime-winforms/$($runtime.Version)/$($archive.Name)"
        Invoke-RestMethod $url -Method Put -Headers $headers -InFile $archive.FullName | Out-Null
        @{ name = $archive.Name; url = $url; link_type = 'package' }
    }
    $hashes = $archives | ForEach-Object { "- $($_.Name) SHA256 $((Get-FileHash $_.FullName).Hash)" }
    $notes = "Extract the matching Automation folder beside the executable. The net48 archive includes FormsEx adapters.`n`n$($hashes -join "`n")"
    New-Release $runtime 'Unison WinForms runtime' $notes $links
}

$studio = $pending | Where-Object Name -eq 'Studio'
$hostApp = $pending | Where-Object Name -eq 'Host'
if ($studio -or $hostApp) {
    $studioRelease = Join-Path $root 'artifacts\studio\release'
    if (Test-Path $studioRelease) { Remove-Item $studioRelease -Recurse -Force }
    # The host has no update feed: each release starts from no earlier one.
    $hostRelease = Join-Path $root 'artifacts\host\release'
    if ($hostApp -and (Test-Path $hostRelease)) { Remove-Item $hostRelease -Recurse -Force }
    dotnet tool restore | Out-Null
    if ($studio) {
        # Studio's previous release, so that the new one is added to its list of versions with a delta from it.
        dotnet vpk download http --url "$generic/studio/win" --outputDir $studioRelease --allowEmptyChannel
        if ($LASTEXITCODE -ne 0) { throw 'Could not download the previous Studio release.' }
    }
    # Compiling ahead of time finds the linker through vswhere, which is not always on the PATH.
    $installer = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer'
    if (-not (Get-Command vswhere -ErrorAction SilentlyContinue) -and (Test-Path $installer)) { $env:PATH = "$installer;$env:PATH" }
    $installers = if (-not $hostApp) { @('--studio-only') } elseif (-not $studio) { @('--host-only') } else { @() }
    dotnet run --project (Join-Path $root 'build\Package') -c Release -- @installers
    if ($LASTEXITCODE -ne 0) { throw 'The installers did not build.' }

    if ($studio) {
        $updateFiles = @(Get-ChildItem $studioRelease -Filter "*-$($studio.Version)-*.nupkg") + (Get-Item (Join-Path $studioRelease 'releases.win.json'))
        if ($updateFiles.Count -lt 2) { throw "No Studio $($studio.Version) package in $studioRelease." }
        # The packages first: an installed Studio that reads the new list finds every file it names.
        foreach ($file in $updateFiles) { Send-File $file.FullName 'studio' 'win' | Out-Null }
        $url = Send-File (Join-Path $root 'artifacts\studio\Unison.Studio-Setup.exe') 'studio-installer' $studio.Version
        $carried = @($byName['Cli'], $byName['Server'] | ForEach-Object { "$($_.Name) $($_.Version)" }) -join ' and '
        New-Release $studio 'Unison Studio' "Studio updates itself from this release. It carries the command line and the server: $carried." @(
            @{ name = 'Unison Studio (Windows installer)'; url = $url; link_type = 'package' }
        )
    }
    if ($hostApp) {
        $url = Send-File (Join-Path $root 'artifacts\host\Unison.Host-Setup.exe') 'host-installer' $hostApp.Version
        New-Release $hostApp 'Unison Host' 'For lab computers that keep a host installed.' @(
            @{ name = 'Unison Host (Windows installer)'; url = $url; link_type = 'package' }
        )
    }
}

# ---- Tags -------------------------------------------------------------------------------------------------------------
# Studio's and the host's tags come with their GitLab releases; the others are pushed here.
git -C $root fetch -q --tags origin
foreach ($component in $pending | Where-Object { $_.Name -notin 'Studio', 'Host', 'Runtime.WinForms' }) {
    $tag = "$($component.Tag)/v$($component.Version)"
    git -C $root tag -a $tag $commit -m "$($component.Name) $($component.Version)"
    git -C $root push -q origin $tag
    "Tagged $tag"
}
