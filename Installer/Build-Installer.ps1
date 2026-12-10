[CmdletBinding()]
param([switch]$OwnerPreview, [switch]$ReleaseCandidate)

$ErrorActionPreference = 'Stop'
if ($OwnerPreview -and $ReleaseCandidate) { throw 'Choose one installer target.' }
$projectRoot = Split-Path -Parent $PSScriptRoot
$definitionName = if ($OwnerPreview) { 'DRIFTR-OwnerPreview.iss' } else { 'DRIFTR.iss' }
$outputName = if ($OwnerPreview) { 'DRIFTR-OwnerPreview-Setup-2.0.0-preview.2.exe' } elseif ($ReleaseCandidate) { 'DRIFTR-Setup-2.0.0-rc.1.exe' } else { 'DRIFTR-Setup-1.1.0.exe' }
$definition = Join-Path $PSScriptRoot $definitionName
$output = Join-Path $projectRoot ('artifacts\installer\' + $outputName)

& (Join-Path $PSScriptRoot 'Test-InstallerDefinition.ps1') -OwnerPreview:$OwnerPreview -ReleaseCandidate:$ReleaseCandidate

$command = Get-Command 'ISCC.exe' -ErrorAction SilentlyContinue
$candidates = @(
    if ($command) { $command.Source }
    'C:\Program Files (x86)\Inno Setup 6\ISCC.exe'
    'C:\Program Files\Inno Setup 6\ISCC.exe'
    (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe')
) | Where-Object { $_ -and (Test-Path -LiteralPath $_) }

$compiler = $candidates | Select-Object -First 1
if (-not $compiler) {
    throw 'Inno Setup 6 is required. Install it from https://jrsoftware.org/isdl.php and rerun this script.'
}

if (Test-Path -LiteralPath $output) {
    throw "Refusing to overwrite existing installer artifact: $output"
}

$compilerOptions = @()
if ($ReleaseCandidate) { $compilerOptions += '/DReleaseCandidate' }
& $compiler @compilerOptions $definition
if ($LASTEXITCODE -ne 0) {
    throw "Inno Setup compilation failed with exit code $LASTEXITCODE."
}

if (-not (Test-Path -LiteralPath $output -PathType Leaf)) {
    throw "Inno Setup reported success but did not create: $output"
}

$hash = Get-FileHash -Algorithm SHA256 -LiteralPath $output
Write-Host "Installer: $output"
Write-Host "SHA-256:  $($hash.Hash)"
