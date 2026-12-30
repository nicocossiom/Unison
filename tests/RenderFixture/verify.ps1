# Run on Windows with a desktop session.
$ErrorActionPreference = 'Stop'
Push-Location (Join-Path $PSScriptRoot '../..')
try {
    foreach ($project in 'src/apps/Cli', 'samples/AutomationSample', 'tests/RenderFixture') {
        dotnet build $project -v:q
        if ($LASTEXITCODE) { throw "Build failed for $project" }
    }
    $cli = 'src/apps/Cli/bin/Debug/net10.0/unison.exe'
    Add-Type -AssemblyName System.Drawing
    $inventory = & $cli winforms displays | ConvertFrom-Json
    $primary = $inventory.displays | Where-Object primary
    if ($LASTEXITCODE -or !$primary.name -or !$primary.dpi) { throw 'No primary display detected' }
    foreach ($tfm in 'net48', 'net10.0-windows') {
        $folder = "artifacts/render-tests/$tfm"
        $extension = if ($tfm -eq 'net48') { 'exe' } else { 'dll' }
        $sample = "samples/AutomationSample/bin/Debug/$tfm/AutomationSample.$extension"
        $json = & $cli winforms render $sample --jobs 2 --form AutomationSample.SampleForm --output "$folder/main.png" `
            --form 'AutomationSample.SampleForm+DetailsForm' --dpi 144 --width 750 --height 420 --output "$folder/detail.png"
        $report = $json | ConvertFrom-Json
        if ($LASTEXITCODE -or !$report.success -or $report.results.Count -ne 2 -or
            $report.results[0].render.richTextPainted -ne 0) { throw $json }
        $json = & $cli winforms render $sample --jobs 2 --form AutomationSample.SampleForm --native-dpi `
            --set 'richBox.Rtf={\rtf1\ansi{\colortbl;\red255\green0\blue0;}\cf1\b Hello preview}' --output "$folder/rich.png" --inspect `
            --form AutomationSample.SampleForm --native-dpi --dpi 1 --output "$folder/mismatch.png"
        $results = ($json | ConvertFrom-Json).results
        $render = $results[0].render
        if ($LASTEXITCODE -ne 1 -or $render.richTextPainted -ne 1 -or $render.simulatedDpi -or
            $render.dpi -ne $render.deviceDpi -or $results[1].error -notmatch 'No scaling applied') { throw $json }
        $rect = ($render.controls | Where-Object name -eq 'richBox').bounds
        $rich = [System.Drawing.Bitmap]::new((Resolve-Path "$folder/rich.png").Path)
        try {
            $red = 0
            for ($x=$rect[0]; $x -lt $rect[0]+$rect[2]; $x++) {
                for ($y=$rect[1]; $y -lt $rect[1]+$rect[3]; $y++) {
                    $pixel=$rich.GetPixel($x,$y)
                    if ($pixel.R -gt 190 -and $pixel.G -lt 60 -and $pixel.B -lt 60) { $red++ }
                }
            }
            if ($red -lt 10) { throw "Rich text missing on $tfm" }
        } finally { $rich.Dispose() }
        $image = [System.Drawing.Bitmap]::new((Resolve-Path "$folder/detail.png").Path)
        try {
            if ($image.Width -ne 750 -or $image.Height -ne 420 -or [Math]::Abs($image.HorizontalResolution - 144) -gt 1) {
                throw "Incorrect PNG dimensions or resolution for $tfm"
            }
        } finally { $image.Dispose() }

        $fixture = "tests/RenderFixture/bin/Debug/$tfm/RenderFixture.dll"
        $paint = & $cli winforms render $fixture --control RenderFixture.PaintPanel --mode surface --native-dpi --output "$folder/paint.png" | ConvertFrom-Json
        $button = [System.Drawing.Bitmap]::new((Resolve-Path "$folder/paint.png").Path)
        try {
            $colors = @(for ($x=8; $x -lt 120; $x++) { $button.GetPixel($x,22).ToArgb() })
            if (!$paint.success -or ($colors | Sort-Object -Unique).Count -lt 2) { throw "Missing button text on $tfm" }
        } finally { $button.Dispose() }
        $batch = Join-Path $folder ([guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $batch | Out-Null
        & "$PSScriptRoot/verify-session.ps1" -Cli $cli -Fixture $fixture -Folder $batch
        '{"states":[{"action.Text":"First"},{"action.Text":"Second"},{"action.Text":"First"}]}' | Set-Content "$batch/states.json"
        $common = @('winforms','render',$fixture,'--control','RenderFixture.DesignerPanel','--mode','surface','--native-dpi','--inspect')
        # A large bitmap may be encoded while the STA releases the design surface.
        # Inspection and annotation must wait for the original PNG to be complete.
        '{"sizes":[[1024,640],[1051,657]]}' | Set-Content "$batch/large.json"
        $large = & $cli @common --matrix "$batch/large.json" --annotate bounds --output "$batch/large.png" | ConvertFrom-Json
        if (!$large.success -or !$large.sharedWorker -or $large.results.Count -ne 2) { throw 'Large surface render failed' }
        foreach ($item in $large.results) {
            $layout = Get-Content $item.render.layout -Raw | ConvertFrom-Json
            $hash = [Security.Cryptography.SHA256]::Create()
            try { $id = [Convert]::ToBase64String($hash.ComputeHash([IO.File]::ReadAllBytes($item.output))) }
            finally { $hash.Dispose() }
            if ($layout.imageId -cne $id -or (Get-FileHash $item.output).Hash -eq (Get-FileHash $item.render.overlay).Hash) {
                throw "Incorrect PNG or annotation on $tfm"
            }
        }
        $cold = & $cli @common --isolate --matrix "$batch/states.json" --output "$batch/cold.png" | ConvertFrom-Json
        $warm = & $cli @common --matrix "$batch/states.json" --output "$batch/warm.png" | ConvertFrom-Json
        if (!$cold.success -or $cold.sharedWorker -or !$warm.success -or !$warm.sharedWorker -or $warm.results.Count -ne 3) { throw ($warm | ConvertTo-Json -Depth 6) }
        foreach ($i in 0..2) {
            $item = $warm.results[$i]
            if ((Get-FileHash $item.output).Hash -ne (Get-FileHash $cold.results[$i].output).Hash -or
                $item.render.controls[1].text -ne @('First','Second','First')[$i] -or !(Test-Path $item.render.layout)) {
                throw "Reused frame $i diverged on $tfm"
            }
        }
        '{"states":[{},{"unknown.Text":"fail"}]}' | Set-Content "$batch/fail.json"
        $failed = & $cli @common --reuse --matrix "$batch/fail.json" --output "$batch/fail.png" | ConvertFrom-Json
        if ($LASTEXITCODE -ne 1 -or $failed.results[0].error -notmatch 'image 2' -or (Test-Path "$batch/fail-001.png")) {
            throw 'A failed reuse batch must not publish the first frame'
        }
        '{"cultures":["en-US","fr-FR"]}' | Set-Content "$batch/mixed.json"
        $auto = & $cli @common --matrix "$batch/mixed.json" --output "$batch/auto.png" | ConvertFrom-Json
        if (!$auto.success -or $auto.sharedWorker -or $auto.results.Count -ne 2) { throw 'Mixed cultures must automatically use separate workers' }
        $conflict = & $cli @common --reuse --isolate --matrix "$batch/states.json" --output "$batch/conflict.png" | ConvertFrom-Json
        if ($LASTEXITCODE -ne 1 -or $conflict.error -notmatch 'Cannot combine') { throw 'Conflicting worker options accepted' }
        $mixed = & $cli @common --reuse --matrix "$batch/mixed.json" --output "$batch/mixed.png" | ConvertFrom-Json
        if ($LASTEXITCODE -ne 1 -or $mixed.error -notmatch 'identical options') { throw 'Mixed cultures shared a worker' }
        $json = & $cli winforms render $fixture --control RenderFixture.DesignerPanel --mode surface `
            --font 'Microsoft Sans Serif, 8pt' --inspect --output "$folder/panel.png"
        $panel = ($json | ConvertFrom-Json).results[0].render
        if ($LASTEXITCODE -or !$panel.nativeDpi -or $panel.dpi -ne $primary.dpi -or
            $panel.width -ne 320 -or $panel.height -ne 140 -or $panel.capture -ne 'PrintWindow' -or
            $panel.controls[1].name -ne 'action' -or $panel.controls[1].font -ne 'Microsoft Sans Serif 8pt') { throw $json }
        $json = & $cli winforms render $fixture --control RenderFixture.DesignerPanel --mode surface --font 'Microsoft Sans Serif, 8pt' `
            --baseline "$folder/panel.png" --diff "$folder/font-diff.png" --inspect --annotate bounds --output "$folder/font.png"
        $view = ($json | ConvertFrom-Json).results[0].render
        if ($LASTEXITCODE -or $view.comparison.changedPixels -ne 0 -or !$view.rootFont -or
            !(Test-Path $view.diff) -or
            !(Test-Path $view.layout) -or !(Test-Path $view.overlay) -or
            (Get-FileHash "$folder/font.png").Hash -ne (Get-FileHash "$folder/panel.png").Hash) { throw $json }
        # Exercise the in-place diff path with both changed and unchanged rows.
        $edited = [System.Drawing.Bitmap]::new((Resolve-Path "$folder/panel.png").Path)
        try {
            $edited.SetPixel(301, 117, [System.Drawing.Color]::Magenta)
            $edited.Save("$batch/edited.png", [System.Drawing.Imaging.ImageFormat]::Png)
        } finally { $edited.Dispose() }
        $originalHash = (Get-FileHash "$batch/edited.png").Hash
        $result = & $cli @common --font 'Microsoft Sans Serif, 8pt' --baseline "$batch/edited.png" --diff "$batch/delta.png" --output "$batch/current.png" | ConvertFrom-Json
        $comparison = $result.results[0].render.comparison
        if (!$result.success -or $comparison.changedPixels -ne 1 -or ($comparison.bounds -join ',') -ne '301,117,1,1' -or
            (Get-FileHash "$batch/edited.png").Hash -ne $originalHash) { throw "Incorrect single-pixel comparison on $tfm" }
        $delta = [System.Drawing.Bitmap]::new((Resolve-Path "$batch/delta.png").Path)
        try {
            if ($delta.GetPixel(301,117).ToArgb() -ne [System.Drawing.Color]::DeepPink.ToArgb() -or
                $delta.GetPixel(300,116).A -ne 64) { throw "Incorrect diff colors on $tfm" }
        } finally { $delta.Dispose() }
        $json = & $cli winforms render $fixture --control RenderFixture.DesignerPanel --mode surface --font auto --output "$folder/font.png"
        if ($LASTEXITCODE -ne 1 -or ($json | ConvertFrom-Json).error -notmatch 'font trials') { throw $json }
        $json = & $cli winforms render $fixture --control RenderFixture.Localized --display $primary.name --dpi $primary.dpi `
            --expect root.visible=true --expect root.width=1 --output "$folder/display.png"
        $result = ($json | ConvertFrom-Json).results[0]
        if ($LASTEXITCODE -ne 1 -or !$result.success -or $result.expectationsMet -or
            !$result.render.checks[0].passed -or $result.render.checks[1].passed -or
            $result.render.display.name -ne $primary.name -or $result.render.simulatedDpi) { throw $json }
        $json = & $cli render-form $fixture --control RenderFixture.Localized --display INVALID --output "$folder/bad.png"
        if ($LASTEXITCODE -ne 1 -or ($json | ConvertFrom-Json).results[0].error -notmatch 'No matching display') { throw $json }
        $json = & $cli winforms render $fixture --form RenderFixture.Parameterized --mode surface --scale fixed `
            --inspect --annotate bounds,names,issues --output "$folder/surface.png"
        $view = ($json | ConvertFrom-Json).results[0].render
        if ($LASTEXITCODE -or !$view.site -or $view.controls.Count -lt 2 -or
            !(Test-Path $view.overlay) -or !(Test-Path $view.layout)) { throw $json }
        $json = & $cli winforms render $fixture --form RenderFixture.Parameterized --mode surface --scale fixed `
            --width 460 --height 280 --inspect --baseline "$folder/surface.png" --diff "$folder/diff.png" --max-changed-pixels 0 --output "$folder/after.png"
        $view = ($json | ConvertFrom-Json).results[0].render
        if ($LASTEXITCODE -ne 1 -or ($json | ConvertFrom-Json).results[0].withinTolerance -ne $false -or
            !$view.comparison.changedPixels -or !$view.layoutChanges.Count -or !(Test-Path $view.diff)) { throw $json }

        '{"colorCombo.Items":["Uno","Dos","Tres"],"colorCombo.SelectedIndex":1}' | Set-Content "$folder/state.json" -Encoding utf8
        $json = & $cli winforms render $sample --form AutomationSample.SampleForm --set tabs.SelectedIndex=1 `
            --state "$folder/state.json" --open colorCombo --output "$folder/popup.png" --inspect `
            --expect colorCombo.inside=root --expect colorCombo.leftOf=cityCombo
        if ($LASTEXITCODE -or 'Dos' -notin ($json | ConvertFrom-Json).results[0].render.controls.text) { throw $json }
        $hash = (Get-FileHash $fixture).Hash
        $json = & $cli winforms list tests/RenderFixture/RenderFixture.csproj --framework $tfm
        $catalog = ($json | ConvertFrom-Json).discovery.controls
        if ($LASTEXITCODE -or 'RenderFixture.Parameterized' -notin $catalog.type -or
            'RenderFixture.NonVisual' -in $catalog.type -or 'RenderFixture.SessionForm' -notin $catalog.type) { throw $json }
        $json = & $cli winforms describe $fixture RenderFixture.Badge
        if ($LASTEXITCODE -or 'Count' -notin ($json | ConvertFrom-Json).discovery.controls[0].properties.name) { throw $json }
        $json = & $cli winforms render $fixture --form RenderFixture.Parameterized --arg count=7 --arg caption=Test --output "$folder/args.png" `
            --form RenderFixture.SessionForm --mode designer --output "$folder/designer.png" `
            --form RenderFixture.Parameterized --mode designer --output "$folder/noargs.png" `
            --form RenderFixture.Parameterized --arg missing=test --output "$folder/missing.png" `
            --form RenderFixture.Badge --mode designer --output "$folder/nodesigner.png"
        $results = ($json | ConvertFrom-Json).results
        if ($LASTEXITCODE -ne 1 -or $results[0].render.title -ne 'Test/7/True' -or
            $results[1].render.title -ne 'Session preview' -or
            -not ($results[1].render.warnings -match 'Fixture cleanup failure') -or
            $results[2].render.title -ne 'Designer only' -or $results[3].error -notmatch 'unique constructor' -or
            $results[4].error -notmatch 'InitializeComponent' -or (Get-FileHash $fixture).Hash -ne $hash) { throw $json }
        $previousPassword = $env:UNISON_PASSWORD
        try {
            $env:UNISON_PASSWORD = 'render-fixture-sentinel'
            $json = & $cli winforms render $fixture --control RenderFixture.WorkerProbe --output "$folder/probe.png"
            if ($LASTEXITCODE -or ($json | ConvertFrom-Json).results[0].render.title -ne 'isolated') { throw $json }
        } finally { $env:UNISON_PASSWORD = $previousPassword }
        # A previous layout file next to a different PNG must never drive a comparison.
        Copy-Item "$folder/panel.png.layout.json" "$folder/probe.png.layout.json"
        $json = & $cli winforms render $fixture --control RenderFixture.Parameterized --mode surface --inspect `
            --baseline "$folder/probe.png" --diff "$folder/stale-diff.png" --output "$folder/stale.png"
        if ($LASTEXITCODE -or $null -ne ($json | ConvertFrom-Json).results[0].render.layoutChanges) { throw $json }
        $theme = if ($tfm -eq 'net48') { 'classic' } else { 'dark' }
        $json = & $cli winforms render $fixture --form RenderFixture.Broken --output "$folder/broken.png" `
            --form RenderFixture.Localized --culture fr-FR --theme $theme --output "$folder/fr.png" `
            --form RenderFixture.Localized --culture en-US --output "$folder/en.png"
        $report = $json | ConvertFrom-Json
        if ($LASTEXITCODE -ne 1 -or $report.success -or $report.results[0].error -notmatch 'Fixture initialization failed' -or
            $report.results[1].render.title -ne 'Bonjour' -or $report.results[2].render.title -ne 'Hello' -or
            !(Test-Path "$folder/fr.png") -or (Test-Path "$folder/broken.png")) { throw $json }

        $json = & $cli winforms render $fixture --form RenderFixture.Localized --output "$folder/en.png" `
            --form RenderFixture.Localized --output "$folder/./EN.png"
        if ($LASTEXITCODE -ne 1 -or ($json | ConvertFrom-Json).error -notmatch 'distinct') { throw $json }

        $json = & $cli winforms render $fixture --control RenderFixture.Badge --set Count=42 --width 60 --height 24 --output "$folder/badge.png" `
            --form RenderFixture.NeedsSession --mode layout --set action.Text=Preview --output "$folder/layout.png" `
            --control RenderFixture.NonVisual --output "$folder/nonvisual.png" `
            --control RenderFixture.Badge --set Unknown=42 --output "$folder/unknown.png" `
            --form RenderFixture.NeedsSession --output "$folder/runtime.png"
        $results = ($json | ConvertFrom-Json).results
        if ($LASTEXITCODE -ne 1 -or $results[0].render.title -ne '42' -or $results[0].render.kind -ne 'control' -or
            $results[0].render.warnings.Count -or $results[1].render.mode -ne 'layout' -or
            $results[1].render.warnings.Count -ne 1 -or $results[2].error -notmatch 'no WinForms Control surface' -or
            $results[3].error -notmatch 'Unknown' -or $results[4].error -notmatch 'Missing session') { throw $json }
    }
    '{"dpi":[96,144],"cultures":["en-US","fr-FR"],"sizes":[[400,160]],"states":[{"Enabled":false}]}' | Set-Content "$folder/matrix.json" -Encoding utf8
    $json = & $cli winforms render tests/RenderFixture/Localized.cs --framework net10.0-windows --matrix "$folder/matrix.json" --output "$folder/variants.png"
    $variants = ($json | ConvertFrom-Json).results
    if ($LASTEXITCODE -or $variants.Count -ne 4 -or $variants[3].render.title -ne 'Bonjour' -or
        $variants[3].render.dpi -ne 144) { throw $json }
    $request = @{jsonrpc='2.0';id=1;method='tools/call';params=@{name='render_form';arguments=@{
        input=$fixture;options=@('--control','RenderFixture.Localized','--inspect','--output',"$folder/mcp.png")
    }}} | ConvertTo-Json -Depth 6 -Compress
    $response = $request | & $cli mcp | ConvertFrom-Json
    if ($response.result.isError -or $response.result.content[1].type -ne 'image' -or
        !$response.result.content[1].data.StartsWith('iVBOR')) { throw ($response | ConvertTo-Json -Depth 6) }
} finally { Pop-Location }
