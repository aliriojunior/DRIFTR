[CmdletBinding()]
param(
    # Where payloads, installers, the isolated data root and the report go. Defaults to artifacts\updater-e2e\<timestamp>
    # (artifacts\ is ignored by Git).
    [string] $WorkRoot,
    # Keep the Internet-zone mark on the downloaded installer so SmartScreen asks a person, exactly as for customers.
    # Use it in a separate Windows account with someone at the keyboard; the default run is unattended.
    [switch] $Attended
)

# Isolated end-to-end test of the in-app updater (see README.md next to this script).
# Builds two harness versions (9.0.0 and 9.0.1, -p:DriftrUpdaterE2E=true) under a separate installer identity, then runs
# the driver: install 9.0.0, reject a tampered download, upgrade in place to 9.0.1 from a loopback feed, report an
# interrupted update, uninstall, and confirm that the real DRIFTR installation and data did not change.
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
if (-not $WorkRoot) { $WorkRoot = Join-Path $repo ("artifacts\updater-e2e\" + (Get-Date -Format 'yyyyMMdd-HHmmss')) }
$work = [System.IO.Path]::GetFullPath($WorkRoot)
if (Test-Path -LiteralPath $work) { throw "Refusing to reuse an existing work folder: $work" }
New-Item -ItemType Directory -Path $work | Out-Null

$e2eAppId = '{6E2B4C1A-91D7-4F3E-A5C8-2D7B0E9F4A13}'
$e2eInstallDir = Join-Path $env:LOCALAPPDATA 'Programs\DRIFTR-UpdaterE2E'
if ((Test-Path -LiteralPath $e2eInstallDir) -or (Test-Path -LiteralPath "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\$($e2eAppId)_is1")) {
    throw "A previous harness installation is still present ($e2eInstallDir). Uninstall it with its unins000.exe first."
}

$iscc = @(
    (Get-Command 'ISCC.exe' -ErrorAction SilentlyContinue | ForEach-Object Source)
    'C:\Program Files (x86)\Inno Setup 6\ISCC.exe'
    'C:\Program Files\Inno Setup 6\ISCC.exe'
    (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe')
) | Where-Object { $_ -and (Test-Path -LiteralPath $_) } | Select-Object -First 1
if (-not $iscc) { throw 'Inno Setup 6 is required.' }

function Set-Once([string] $text, [string] $find, [string] $replace, [int] $count = 1) {
    $found = ([regex]::Matches($text, [regex]::Escape($find))).Count
    if ($found -ne $count) { throw "Expected '$find' $count time(s) in DRIFTR.iss, found $found." }
    return $text.Replace($find, $replace)
}

$definition = Get-Content -Raw -LiteralPath (Join-Path $repo 'Installer\DRIFTR.iss')
$installers = @{}
foreach ($version in '9.0.0', '9.0.1') {
    $payload = Join-Path $work "payload-$version"
    & dotnet publish (Join-Path $repo 'PokeQuad.csproj') -c Release -r win-x64 --self-contained true -nologo -v quiet `
        -p:DriftrUpdaterE2E=true -p:Version=$version -p:FileVersion="$version.0" -p:AssemblyVersion="$version.0" `
        -p:PublishSingleFile=false -o $payload
    if ($LASTEXITCODE -ne 0) { throw "Harness build $version failed." }

    # The same installer definition, with only its identity, folders and version swapped (each exactly where expected).
    $iss = $definition
    $iss = Set-Once $iss '#define MyAppVersion "2.2.0"' "#define MyAppVersion `"$version`""
    $iss = Set-Once $iss '#define MyFileVersion "2.2.0.0"' "#define MyFileVersion `"$version.0`""
    $iss = Set-Once $iss '#define MyPayloadDir "..\artifacts\DRIFTR-2.2.0-win-x64"' "#define MyPayloadDir `"$payload`""
    $iss = Set-Once $iss 'AppId={{7B167009-F34A-4CAD-829E-47310861AA48}' "AppId={$e2eAppId"
    $iss = Set-Once $iss 'AppName={#MyAppName}' 'AppName=DRIFTR Updater E2E'
    $iss = Set-Once $iss 'DefaultDirName={localappdata}\Programs\DRIFTR' 'DefaultDirName={localappdata}\Programs\DRIFTR-UpdaterE2E'
    $iss = Set-Once $iss 'DefaultGroupName=DRIFTR' 'DefaultGroupName=DRIFTR Updater E2E'
    $iss = Set-Once $iss 'SetupMutex=DRIFTR-Installer-7B167009-F34A-4CAD-829E-47310861AA48' 'SetupMutex=DRIFTR-UpdaterE2E-Installer-6E2B4C1A'
    $iss = Set-Once $iss 'OutputDir=..\artifacts\installer' "OutputDir=$work"
    $iss = Set-Once $iss 'SetupIconFile=..\Assets\driftr.ico' "SetupIconFile=$(Join-Path $repo 'Assets\driftr.ico')"
    $iss = Set-Once $iss 'Name: "{autodesktop}\DRIFTR"' 'Name: "{autodesktop}\DRIFTR Updater E2E"'
    $iss = Set-Once $iss 'AppUserModelID: "DRIFTR.Desktop"' 'AppUserModelID: "DRIFTR.UpdaterE2E"' 2
    $issPath = Join-Path $work "DRIFTR-UpdaterE2E-$version.iss"
    Set-Content -LiteralPath $issPath -Value $iss -Encoding utf8
    & $iscc /Q $issPath
    if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed for $version." }
    $installers[$version] = Join-Path $work "DRIFTR-Setup-$version.exe"
}

& dotnet build (Join-Path $PSScriptRoot '..\UpdaterE2E\UpdaterE2E.csproj') -c Release -nologo -v quiet -o (Join-Path $work 'driver')
if ($LASTEXITCODE -ne 0) { throw 'Driver build failed.' }

$arguments = @('--work', $work, '--old', $installers['9.0.0'], '--new', $installers['9.0.1'])
if ($Attended) { $arguments += '--attended' }
& (Join-Path $work 'driver\driftr-updater-e2e.exe') @arguments
$result = $LASTEXITCODE
Write-Host "Report: $(Join-Path $work 'e2e-report.txt')"
exit $result
