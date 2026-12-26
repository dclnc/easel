<#
.SYNOPSIS
    Builds Easel, runs the engine tests and the window self-check, and joins the screenshots into a few sheets.
.DESCRIPTION
    Exits with 0 only if everything passed. Easel's window opens on screen for about half a minute.
    Everything is written to one new temporary folder, and nothing is installed.
#>
param([string]$Out = (Join-Path $env:TEMP ('easel-verify-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))))

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..\..')).Path
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$dotnet = Join-Path $root '.tools\dotnet\dotnet.exe'
if (Test-Path $dotnet) { $env:DOTNET_ROOT = Split-Path $dotnet }
else { $dotnet = (Get-Command dotnet).Source }
if ((Test-Path $Out) -and (Get-ChildItem $Out -Force)) { throw "$Out is not empty." }
New-Item -ItemType Directory -Force $Out | Out-Null

foreach ($project in 'src\Easel\Easel.csproj', 'tests\Easel.SelfTest\Easel.SelfTest.csproj') {
    & $dotnet build (Join-Path $root $project) -c Release -v q
    if ($LASTEXITCODE) { throw "$project did not build." }
}

$bad = 0
$bin = 'bin\Release\net10.0-windows\win-x64'
& (Join-Path $root "tests\Easel.SelfTest\$bin\Easel.SelfTest.exe") > "$Out\engine.txt"
if ($LASTEXITCODE) { $bad++ }
"Engine: $(Get-Content "$Out\engine.txt" -Tail 1)"
Select-String -Path "$Out\engine.txt" -Pattern 'FAIL' -CaseSensitive | ForEach-Object { "  $($_.Line)" }

$app = Start-Process (Join-Path $root "src\Easel\$bin\Easel.exe") '--selfcheck', "`"$Out`"" -PassThru
$null = $app.Handle   # without this, ExitCode is empty
if (-not $app.WaitForExit(120000)) { $app.Kill(); throw 'The window check did not finish in two minutes.' }
$report = "$Out\report.txt"
if ($app.ExitCode -or -not (Test-Path $report)) { $bad++ }
if (Test-Path $report) {
    "Window: $(Get-Content $report -Tail 1)"
    Select-String -Path $report -Pattern '^FAIL' -CaseSensitive | ForEach-Object { "  $($_.Line)" }
} else { "Window: no report, exit code $($app.ExitCode)" }

# Sheets: dialogs and menus at full size, because cut-off text is easy to miss when shrunk
Add-Type -AssemblyName System.Drawing
function New-Sheet($files, [int]$cols, [double]$maxWidth, $path) {
    $font = New-Object Drawing.Font 'Segoe UI', 9
    $images = @($files | ForEach-Object {
        $image = [Drawing.Image]::FromFile($_.FullName)
        $scale = [math]::Min(1.0, $maxWidth / $image.Width)
        [pscustomobject]@{ Name = $_.BaseName; Image = $image; W = [int]($image.Width * $scale); H = [int]($image.Height * $scale) }
    })
    if (-not $images) { return }
    $cell = ($images | Measure-Object W -Maximum).Maximum + 12
    $heights = @(for ($i = 0; $i -lt $images.Count; $i += $cols) {
        ($images[$i..([math]::Min($i + $cols, $images.Count) - 1)] | Measure-Object H -Maximum).Maximum + 28
    })
    $sheet = New-Object Drawing.Bitmap ([int]($cell * $cols)), ([int]($heights | Measure-Object -Sum).Sum)
    $g = [Drawing.Graphics]::FromImage($sheet)
    $g.InterpolationMode = 'HighQualityBicubic'
    $g.Clear([Drawing.Color]::DimGray)
    $y = 0
    for ($i = 0; $i -lt $images.Count; $i++) {
        if ($i -and $i % $cols -eq 0) { $y += $heights[$i / $cols - 1] }
        $x = ($i % $cols) * $cell
        $g.DrawString($images[$i].Name, $font, [Drawing.Brushes]::White, $x, $y)
        $g.DrawImage($images[$i].Image, [int]$x, [int]($y + 20), $images[$i].W, $images[$i].H)
        $images[$i].Image.Dispose()
    }
    $g.Dispose()
    $sheet.Save($path)
    $sheet.Dispose()
}
$shots = @(Get-ChildItem $Out -Filter '??-*.png' | Sort-Object Name)
New-Sheet @($shots | Where-Object Name -match '-filter-.*-dialog') 4 480 "$Out\sheet-1-filters.png"
New-Sheet @($shots | Where-Object { $_.Name -match '-dialog' -and $_.Name -notmatch '-filter-|-refusing-' }) 3 700 "$Out\sheet-2-dialogs.png"
New-Sheet @($shots | Where-Object Name -match '-menu-') 4 480 "$Out\sheet-3-menus.png"
New-Sheet @($shots | Where-Object Name -notmatch '-dialog|-menu-|-window') 3 640 "$Out\sheet-4-windows.png"

"Screenshots: $($shots.Count)"
Get-ChildItem $Out -Filter 'sheet-*.png' | ForEach-Object { $_.FullName }
if ($bad) { 'RESULT: FAILED'; exit 1 }
'RESULT: checks passed. Now look at the sheets.'
