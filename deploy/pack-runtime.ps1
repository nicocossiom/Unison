# Build each archive in a fresh directory so removed dependencies cannot linger.
param([string]$Output = "$PSScriptRoot/../artifacts/runtime")
$ErrorActionPreference = 'Stop'
$project = "$PSScriptRoot/../src/endpoint/Runtime.WinForms/Unison.Runtime.WinForms.csproj"
$version = ([xml](Get-Content $project -Raw)).Project.PropertyGroup.Version
foreach ($framework in 'net48', 'net10.0-windows') {
    $stage = Join-Path $Output ([guid]::NewGuid().ToString())
    $folder = Join-Path $stage Automation
    dotnet publish $project -c Release -f $framework -o $folder --no-self-contained -v quiet | Out-Host
    if ($LASTEXITCODE) { throw "Publish failed for $framework" }
    Get-ChildItem -LiteralPath $folder -File -Filter '*.dll' | Sort-Object Name | ForEach-Object {
        "$((Get-FileHash -LiteralPath $_.FullName).Hash)  $($_.Name)"
    } | Set-Content -LiteralPath "$folder/runtime.sha256" -Encoding ascii
    $archive = Join-Path $Output "Unison.Runtime.WinForms.$version.$framework.zip"
    # Stable paths, ordering and timestamps keep the driver's pinned hashes reproducible.
    $stream = [IO.File]::Create($archive)
    try {
        $zip = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Create)
        try {
            $paths = [IO.Directory]::GetFiles($folder, '*', [IO.SearchOption]::AllDirectories)
            [Array]::Sort($paths, [StringComparer]::Ordinal)
            foreach ($path in $paths) {
                $name = [IO.Path]::GetRelativePath($stage, $path).Replace('\', '/')
                $entry = $zip.CreateEntry($name)
                $entry.LastWriteTime = [DateTimeOffset]::new(2000, 1, 1, 0, 0, 0, [TimeSpan]::Zero)
                $inputFile = [IO.File]::OpenRead($path)
                try {
                    $outputFile = $entry.Open()
                    try { $inputFile.CopyTo($outputFile) } finally { $outputFile.Dispose() }
                } finally { $inputFile.Dispose() }
            }
        } finally { $zip.Dispose() }
    } finally { $stream.Dispose() }
    Get-Item -LiteralPath $archive
}
