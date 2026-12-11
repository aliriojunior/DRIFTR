[CmdletBinding()]
param()

# Validates the public DRIFTR 2.2.0 payload and installer definition before compilation.
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$versionExpected = '2.2.0'
$fileVersion = '2.2.0.0'
$payloadName = "DRIFTR-$versionExpected-win-x64"
$profileName = 'DRIFTR-2.0-win-x64'
$scriptPath = Join-Path $PSScriptRoot 'DRIFTR.iss'
$publishProfilePath = Join-Path $projectRoot "Properties\PublishProfiles\$profileName.pubxml"
$payloadRoot = Join-Path $projectRoot "artifacts\$payloadName"

function Assert-True([bool]$Condition, [string]$Message) {
    if (-not $Condition) {
        throw $Message
    }
}

Assert-True (Test-Path -LiteralPath $scriptPath -PathType Leaf) 'Installer definition is missing.'
Assert-True (Test-Path -LiteralPath $publishProfilePath -PathType Leaf) 'Final publish profile is missing.'
Assert-True (Test-Path -LiteralPath $payloadRoot -PathType Container) `
    "Payload is missing. Publish with $profileName before running this validator."

$profile = Get-Content -LiteralPath $publishProfilePath -Raw
Assert-True ($profile -match '<Configuration>Release</Configuration>') 'Final publish profile must use Release.'
Assert-True ($profile -match '<RuntimeIdentifier>win-x64</RuntimeIdentifier>') 'Final publish profile must target win-x64.'
Assert-True ($profile -match '<SelfContained>true</SelfContained>') 'Final publish profile must be self-contained.'
Assert-True ($profile -notmatch '(?i)DriftrExperimentalCapacity|DRIFTR_EXPERIMENTAL_CAPACITY|DriftrOwnerPreview') `
    'Final publish profile must not enable the experimental capacity or owner preview builds.'
Assert-True ($profile.Contains('<DriftrPublicRelease>true</DriftrPublicRelease>')) 'Final publish profile must mark the public release build.'
Assert-True ($profile.Contains('<PublishDir>$(MSBuildProjectDirectory)\artifacts\' + $payloadName + '\</PublishDir>')) `
    'Final publish profile has an unexpected output directory.'

$definition = Get-Content -LiteralPath $scriptPath -Raw
Assert-True ($definition.Contains('#define MyAppVersion "' + $versionExpected + '"')) 'Installer version does not match.'
Assert-True ($definition.Contains('#define MyFileVersion "' + $fileVersion + '"')) 'Installer file version does not match.'
Assert-True ($definition.Contains('#define MyPayloadDir "..\artifacts\' + $payloadName + '"')) 'Installer payload path does not match.'
Assert-True ($definition.Contains('AppId={{7B167009-F34A-4CAD-829E-47310861AA48}')) 'Stable AppId is missing or changed.'
Assert-True ($definition.Contains('OutputBaseFilename=DRIFTR-Setup-{#MyAppVersion}')) 'Installer output filename is incorrect.'
Assert-True ($definition.Contains('UsePreviousAppDir=yes') -and $definition.Contains('RestartApplications=no') -and
    $definition.Contains('function PrepareToInstall') -and $definition.Contains('IsDirectInstallPath(Target)') -and
    $definition.Contains('Entry.Attributes and $400') -and $definition.Contains('DRIFTR-OwnerPreview.exe')) 'Upgrade and installation-folder guards are missing.'
Assert-True ($definition -notmatch '(?m)^#if') 'The installer definition must not contain build-variant conditionals.'
Assert-True ($definition -match '(?m)^DefaultDirName=\{localappdata\}\\Programs\\DRIFTR\r?$') 'Default directory is incorrect.'
Assert-True ($definition -match '(?m)^PrivilegesRequired=lowest\r?$') 'Installer is not configured per-user.'
Assert-True ($definition -notmatch '(?im)^\s*\[(UninstallDelete|InstallDelete|Dirs)\]') 'Installer cannot manage user data.'
Assert-True ($definition -notmatch '(?i)\\DRIFTR\\Profiles|\\RyVex') 'Installer cannot reference browser or legacy data paths.'
Assert-True ($definition -match '(?m)^CloseApplicationsFilter=\{#MyAppExeName\}\r?$') 'Application-only restart handling is missing.'
# DRIFTR 2.2.0 in-app update: one [Run] entry, used only by a silent install that DRIFTR started with /DRIFTRRELAUNCH=1.
$runEntries = @([regex]::Matches($definition, '(?m)^Filename: .*$'))
Assert-True ($runEntries.Count -eq 1 -and
    $runEntries[0].Value.Contains('Flags: nowait postinstall skipifnotsilent; Check: RelaunchRequested') -and
    $runEntries[0].Value.Contains('"{app}\{#MyAppExeName}"') -and
    $definition.Contains("ExpandConstant('{param:DRIFTRRELAUNCH|0}') = '1'")) `
    'The in-app update relaunch entry is missing or not limited to /DRIFTRRELAUNCH=1 silent installs.'

$payloadFiles = @(Get-ChildItem -LiteralPath $payloadRoot -File -Recurse)
Assert-True ($payloadFiles.Count -gt 0) 'Final payload is empty.'

$requiredFiles = @(
    'DRIFTR.exe',
    'DRIFTR.dll',
    'DRIFTR.deps.json',
    'DRIFTR.runtimeconfig.json',
    'coreclr.dll',
    'hostfxr.dll',
    'hostpolicy.dll',
    'Microsoft.Web.WebView2.Core.dll',
    'Microsoft.Web.WebView2.Wpf.dll',
    'runtimes\win-x64\native\WebView2Loader.dll'
)
foreach ($relativePath in $requiredFiles) {
    Assert-True (Test-Path -LiteralPath (Join-Path $payloadRoot $relativePath) -PathType Leaf) `
        "Required payload file is missing: $relativePath"
}

$pdbFiles = @($payloadFiles | Where-Object Extension -eq '.pdb')
Assert-True ($pdbFiles.Count -eq 0) "Payload contains PDB files: $($pdbFiles.Name -join ', ')"

$unexpectedData = @($payloadFiles | Where-Object {
    $relative = $_.FullName.Substring($payloadRoot.Length + 1).Replace('\', '/')
    $relative -match '(?i)(^|/)(Profiles?|Diagnostics?|Sessions?)(/|$)' -or
    $_.Name -match '(?i)^(\.env(?:\..*)?|settings\.json|session\.dat|device\.json|memory-.*\.(csv|jsonl|log)|DRIFTR\.(Tests|LiveProbe|MemoryRuntimeProbe)\..*)$'
})
Assert-True ($unexpectedData.Count -eq 0) `
    "Payload contains profile, session, or diagnostic data: $($unexpectedData.Name -join ', ')"

$exePath = Join-Path $payloadRoot 'DRIFTR.exe'
$version = [Diagnostics.FileVersionInfo]::GetVersionInfo($exePath)
$productVersion = ($version.ProductVersion -split '\+')[0]
Assert-True ($productVersion -eq $versionExpected) "Unexpected DRIFTR product version: $($version.ProductVersion)"
Assert-True ($version.FileVersion -eq $fileVersion) "Unexpected DRIFTR file version: $($version.FileVersion)"
Assert-True ((Get-Item -LiteralPath $exePath).Length -gt 0) 'DRIFTR.exe is empty.'

$bytes = [System.IO.File]::ReadAllBytes((Join-Path $payloadRoot 'DRIFTR.dll'))
$binary = [Text.Encoding]::Unicode.GetString($bytes) + [Text.Encoding]::Unicode.GetString($bytes, 1, $bytes.Length - 1)
foreach ($marker in 'license/owner-preview-memory', 'ExperimentalCapacityFixture') {
    Assert-True (-not $binary.Contains($marker)) "Private or development entry point appears in the payload: $marker"
}
$metadata = [Text.Encoding]::ASCII.GetString($bytes)
# DRIFTR 2.1: the public memory-target writer and its profile-tree authorization ship; the owner preview's lease-based
# authorization, the synthetic probe authorization and the probe arming entry point never do.
Assert-True ($metadata -notmatch 'ExperimentalWriteMemoryTarget|ExperimentalCapacityFixture|OwnerPreviewMemoryAuthorization|OwnerPreviewLease|ArmOwnerPreviewAdapter|ExperimentalMemoryTargets|ArmExperimentalMemoryTargetsForProbe') `
    'The payload contains private authorization, private writer or synthetic capacity metadata.'
Assert-True ($metadata.Contains('ProfileTreeMemoryAuthorization') -and $metadata.Contains('ArmMemoryOptimization') -and $metadata.Contains('WriteMemoryTarget')) `
    'The payload lacks the public memory optimization (profile-tree authorization, arming or writer).'
foreach ($marker in 'DRIFTR_EXPERIMENTAL_CAPACITY', 'DRIFTR_EXPERIMENTAL_MEMORY_TARGETS', 'synthetic-adapter-v1', 'EXPERIMENTAL ·') {
    Assert-True (-not $binary.Contains($marker)) "Synthetic entry point appears in the payload: $marker"
}
# Only builds without DRIFTR_PUBLIC_RELEASE read these development overrides; their absence proves the public build.
foreach ($marker in 'DRIFTR_DATA_ROOT', 'DRIFTR_PROBE_URL', 'DRIFTR_UPDATE_TEST_FEED_PORT', 'DRIFTR_UPDATE_TEST_PUBLIC_KEY',
    'DRIFTR_UPDATE_TEST_UNINSTALL_KEY', 'DRIFTR_UPDATE_E2E_RESULT') {
    Assert-True (-not $binary.Contains($marker)) "The payload was not built as the public release (found $marker)."
}
Write-Host "PASS: $profileName is Release, self-contained, win-x64, public-release, and uses the correct output directory."
Write-Host "PASS: Payload contains $($payloadFiles.Count) files, including DRIFTR, .NET runtime and WebView2 components."
Write-Host "PASS: DRIFTR product/file versions are $versionExpected/$fileVersion and no PDB is present."
Write-Host 'PASS: Payload contains no profile, session or diagnostic data, private entry point or development override.'
Write-Host 'PASS: Payload contains the public memory optimization and no private or synthetic authorization.'
Write-Host 'PASS: Installer versions, identity, per-user scope and data-preservation rules are valid.'
