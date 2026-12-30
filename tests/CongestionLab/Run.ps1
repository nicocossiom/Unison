$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
$originalPath = $env:PATH
try {
    $target = Join-Path $PSScriptRoot '../../artifacts/gcc-target'
    cargo build --locked --release --target-dir $target
    if ($LASTEXITCODE) { throw 'Rust bridge build failed' }
    $env:PATH = "$target/release;$originalPath"
    dotnet run --project CongestionLab.csproj -c Release
    if ($LASTEXITCODE) { throw 'Simulation failed' }
}
finally {
    $env:PATH = $originalPath
    Pop-Location
}
