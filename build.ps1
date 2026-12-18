<#
.SYNOPSIS
    Builds Easel and its installer.

.DESCRIPTION
    1. runs the engine self-tests
    2. publishes the app (self-contained, x64, ReadyToRun) to dist\app
    3. builds Uninstall.exe into that folder
    4. packs the folder into dist\Easel-Setup-<version>.exe

    Needs the .NET 10 SDK: either on PATH, or unpacked in .tools\dotnet.

.EXAMPLE
    .\build.ps1
    .\build.ps1 -Version 2.1.0 -SkipTests
#>
param(
    [string]$Version = '2.0.0',
    [switch]$SkipTests
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

$dotnet = Join-Path $root '.tools\dotnet\dotnet.exe'
if (-not (Test-Path $dotnet)) {
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if (-not $cmd) { throw 'The .NET 10 SDK was not found. Install it (winget install Microsoft.DotNet.SDK.10) and run this again.' }
    $dotnet = $cmd.Source
}

function Invoke-Dotnet {
    & $dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($args[0]) failed (exit code $LASTEXITCODE)." }
}

$dist = Join-Path $root 'dist'
$app = Join-Path $dist 'app'
$stage = Join-Path $dist 'stage'
$zip = Join-Path $stage 'payload.zip'

if (-not $SkipTests) {
    Write-Host '== Self-tests' -ForegroundColor Cyan
    Invoke-Dotnet build (Join-Path $root 'tests\Easel.SelfTest\Easel.SelfTest.csproj') -c Release -v q
    $test = Join-Path $root 'tests\Easel.SelfTest\bin\Release\net10.0-windows\win-x64\Easel.SelfTest.exe'
    $env:DOTNET_ROOT = Split-Path $dotnet
    & $test | Select-Object -Last 2
    if ($LASTEXITCODE -ne 0) { throw 'Self-tests failed.' }
}

Write-Host '== Publishing the app' -ForegroundColor Cyan
if (Test-Path $app) { Remove-Item -LiteralPath $app -Recurse -Force }
if (Test-Path $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
New-Item -ItemType Directory -Force $stage | Out-Null
Invoke-Dotnet publish (Join-Path $root 'src\Easel\Easel.csproj') -c Release -r win-x64 --self-contained true `
    "-p:PublishReadyToRun=true" "-p:DebugType=none" "-p:Version=$Version" -o $app -v q

Write-Host '== Building the uninstaller' -ForegroundColor Cyan
$setupProj = Join-Path $root 'installer\Setup.csproj'
Invoke-Dotnet build $setupProj -c Release --no-incremental "-p:Version=$Version" -o (Join-Path $stage 'uninstaller') -v q
Copy-Item (Join-Path $stage 'uninstaller\Uninstall.exe') $app

Write-Host '== Packing' -ForegroundColor Cyan
$packProj = Join-Path $stage 'pack.proj'
@'
<Project>
  <Target Name="Pack">
    <ZipDirectory SourceDirectory="$(SrcDir)" DestinationFile="$(DstZip)" Overwrite="true" />
  </Target>
</Project>
'@ | Set-Content -LiteralPath $packProj -Encoding UTF8
Invoke-Dotnet msbuild $packProj "-t:Pack" "-p:SrcDir=$app" "-p:DstZip=$zip" "-v:q"
Remove-Item -LiteralPath $packProj -Force

Write-Host '== Building the installer' -ForegroundColor Cyan
Invoke-Dotnet build $setupProj -c Release --no-incremental "-p:Version=$Version" "-p:PayloadZip=$zip" -o (Join-Path $stage 'setup') -v q
$setup = Join-Path $dist "Easel-Setup-$Version.exe"
Copy-Item (Join-Path $stage 'setup\Easel-Setup.exe') $setup -Force
Remove-Item -LiteralPath $stage -Recurse -Force

$appSize = (Get-ChildItem $app -Recurse -File | Measure-Object Length -Sum).Sum
Write-Host ''
Write-Host ("Installer: {0}  ({1:N1} MB)" -f $setup, ((Get-Item $setup).Length / 1MB)) -ForegroundColor Green
Write-Host ("App folder: {0}  ({1:N1} MB, runs without installing: Easel.exe)" -f $app, ($appSize / 1MB))
