# Opt-in Windows integration test. Starts a dedicated Visual Studio instance.
$ErrorActionPreference = 'Stop'
Push-Location (Join-Path $PSScriptRoot '../..')
try {
    $folder = "artifacts/designer-reference/$([guid]::NewGuid().ToString('N'))"
    New-Item -ItemType Directory -Path $folder | Out-Null
    Copy-Item "$PSScriptRoot/*.cs", "$PSScriptRoot/*.csproj" $folder
    foreach ($project in 'src/apps/Cli', $folder) {
        dotnet build $project -v:q
        if ($LASTEXITCODE) { throw "Build failed for $project" }
    }
    $cli = 'src/apps/Cli/bin/Debug/net10.0/unison.exe'
    $png = "$folder/reference.png"
    $json = & $cli winforms reference "$folder/ReferencePanel.Designer.cs" --output $png
    $report = $json | ConvertFrom-Json
    if ($LASTEXITCODE -or !$report.success -or $report.results[0].render.mode -ne 'vs') { throw "$json" }
    Add-Type -AssemblyName System.Drawing
    $image = [System.Drawing.Bitmap]::new((Resolve-Path $png).Path)
    try {
        if ($image.Width -ne 370 -or $image.Height -ne 171) { throw "Unexpected designer size. $json" }
        $blue = [System.Drawing.Color]::LightSteelBlue.ToArgb()
        $ink = 0
        foreach ($y in 34..62) {
            foreach ($x in 32..180) {
                if ($image.GetPixel($x,$y).GetBrightness() -lt 0.4) { $ink++ }
            }
        }
        if ($image.GetPixel(300,120).ToArgb() -ne $blue -or $ink -lt 50) {
            throw "Expected a blue panel with a button. $json"
        }
    } finally { $image.Dispose() }
    $json = & $cli winforms render "$folder/ReferencePanel.cs" --mode surface --no-build --font 'Microsoft Sans Serif, 8pt' --output "$folder/preview.png" --baseline $png --diff "$folder/diff.png"
    $preview = ($json | ConvertFrom-Json).results[0].render
    if ($LASTEXITCODE -or !$preview.defaultFont -or !(Test-Path "$folder/diff.png") -or $preview.capture -ne 'PrintWindow' -or
        $preview.width -ne 370 -or $preview.height -ne 171 -or $preview.comparison.fraction -gt 0.02) { throw "$json" }
    $json
} finally { Pop-Location }
