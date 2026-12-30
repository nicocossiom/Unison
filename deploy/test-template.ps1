# Run with PowerShell 7. Keep the template installation and generated projects local to this checkout.
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$driver = (Resolve-Path "$PSScriptRoot/../src/driver/Driver/Unison.Driver.csproj").Path
$work = New-Item -ItemType Directory -Path "$PSScriptRoot/../obj/template-tests/$([guid]::NewGuid())"
dotnet new install "$PSScriptRoot/../src/driver/Templates/unison-uitest" --debug:custom-hive "$work/hive"

$examples = [ordered]@{
    'SmokeTests' = 'SmokeTests'
    'Example.UiTests' = 'Example.UiTests'
    '9-blue.class.2Fast..My App' = '_9_blue._class._2Fast._.My_App'
}
foreach ($name in $examples.Keys) {
    $namespace = $examples[$name]
    $project = "$work/$name"
    dotnet new unison-uitest -n $name -o $project --driver $driver --debug:custom-hive "$work/hive"
    $xml = [xml](Get-Content "$project/$name.csproj" -Raw)
    if ($xml.Project.PropertyGroup.RootNamespace -cne $namespace -or
        (Get-Content "$project/AppTests.cs") -cnotcontains "namespace $namespace;") {
        throw "Expected root and file-scoped namespace '$namespace' for $name"
    }

    dotnet build $project -v:q
    $manifest = dotnet "$project/bin/Debug/net10.0/$name.dll" --list | ConvertFrom-Json
    $expected = 'OpensAsync', 'ShowsAsync("MainWindow")', 'BothSeeTheSameAsync' |
        ForEach-Object { "$namespace.AppTests.$_" }
    if (Compare-Object $expected $manifest.tests.id -CaseSensitive) {
        throw "Unexpected tests for $name with IDs $($manifest.tests.id)"
    }
    Write-Host "$name discovered $($manifest.tests.Count) tests"
}
