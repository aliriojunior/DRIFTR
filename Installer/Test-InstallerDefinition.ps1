[CmdletBinding()]
param([switch]$OwnerPreview, [switch]$ReleaseCandidate)

$ErrorActionPreference = 'Stop'
if ($OwnerPreview -and $ReleaseCandidate) { throw 'Choose one installer target.' }
$projectRoot = Split-Path -Parent $PSScriptRoot
$preview = 'DRIFTR-OwnerPreview'
$name = if ($OwnerPreview) { $preview } else { 'DRIFTR' }
$versionExpected = if ($OwnerPreview) { '2.0.0-owner-preview.2' } elseif ($ReleaseCandidate) { '2.0.0-rc.1' } else { '1.1.0' }
$fileVersion = if ($OwnerPreview -or $ReleaseCandidate) { '2.0.0.0' } else { '1.1.0.0' }
$payloadName = "DRIFTR-$versionExpected-win-x64"
$profileName = if ($ReleaseCandidate) { "DRIFTR-2.0-rc.1-win-x64" } else { "$name-win-x64" }
$scriptPath = Join-Path $PSScriptRoot "$name.iss"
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
Assert-True ($profile -notmatch '(?i)DriftrExperimentalCapacity|DRIFTR_EXPERIMENTAL_CAPACITY') `
    'Final publish profile must not enable the development-only experimental capacity build.'
Assert-True ($profile.Contains('<PublishDir>$(MSBuildProjectDirectory)\artifacts\' + $payloadName + '\</PublishDir>')) `
    'Final publish profile has an unexpected output directory.'

$definition = Get-Content -LiteralPath $scriptPath -Raw
Assert-True ($definition.Contains('#define MyAppVersion "' + $versionExpected + '"')) 'Installer version does not match.'
Assert-True ($definition.Contains('#define MyPayloadDir "..\artifacts\' + $payloadName + '"')) 'Installer payload path does not match.'
if ($OwnerPreview) {
    Assert-True ($profile.Contains('<DriftrOwnerPreview>true</DriftrOwnerPreview>')) 'Owner preview build marker is missing.'
    Assert-True ($definition.Contains('AppId={{EBC6477D-D55E-4DA6-863C-C826BBDAF0F7}')) 'Preview must keep its distinct AppId.'
    Assert-True ($definition.Contains('OutputBaseFilename=DRIFTR-OwnerPreview-Setup-2.0.0-preview.2')) 'Preview output filename is incorrect.'
    Assert-True ($definition.Contains('DefaultDirName={localappdata}\Programs\DRIFTR-OwnerPreview') -and
        $definition.Contains("CompareText(Target, ExpandConstant('{localappdata}\Programs\DRIFTR-OwnerPreview'))")) 'Preview installation directory is not enforced.'
    Assert-True ($definition.Contains('DestName: "{#MyAppExeName}"') -and
        $definition.Contains('#define MyAppExeName "DRIFTR-OwnerPreview.exe"')) 'Preview binary identity is missing.'
    Assert-True ($definition -notmatch '(?im)^\s*\[Run\]') 'Preview must never start automatically after installation.'
    Assert-True ($definition.Contains('InfoBeforeFile=OwnerPreview-ReleaseNotes.txt') -and
        (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'OwnerPreview-ReleaseNotes.txt') -PathType Leaf)) 'Private release notes are required.'
} else {
    Assert-True ($definition.Contains('AppId={{7B167009-F34A-4CAD-829E-47310861AA48}')) 'Stable AppId is missing or changed.'
    Assert-True ($definition.Contains('OutputBaseFilename=DRIFTR-Setup-{#MyAppVersion}')) 'Installer output filename is incorrect.'
    if ($ReleaseCandidate) {
        Assert-True ($profile.Contains('<DriftrReleaseCandidate>true</DriftrReleaseCandidate>') -and $profile -notmatch 'DriftrOwnerPreview') 'The release candidate must use the public build.'
        Assert-True ($definition.Contains('UsePreviousAppDir=yes') -and $definition.Contains('RestartApplications=no') -and
            $definition.Contains('function PrepareToInstall') -and $definition.Contains('IsDirectInstallPath(Target)') -and
            $definition.Contains('Entry.Attributes and $400') -and $definition.Contains("DRIFTR-OwnerPreview.exe")) 'RC upgrade and preview isolation guards are missing.'
    }
    Assert-True ($definition -match '(?m)^DefaultDirName=\{localappdata\}\\Programs\\DRIFTR\r?$') 'Default directory is incorrect.'
}
Assert-True ($definition -match '(?m)^PrivilegesRequired=lowest\r?$') 'Installer is not configured per-user.'
Assert-True ($definition -notmatch '(?im)^\s*\[(UninstallDelete|InstallDelete|Dirs)\]') 'Installer cannot manage user data.'
Assert-True ($definition -notmatch '(?i)\\DRIFTR\\Profiles|\\RyVex') 'Installer cannot reference browser or legacy data paths.'
Assert-True ($definition -match '(?m)^CloseApplicationsFilter=\{#MyAppExeName\}\r?$') 'Application-only restart handling is missing.'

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

if ($OwnerPreview -or $ReleaseCandidate) {
    $bytes = [System.IO.File]::ReadAllBytes((Join-Path $payloadRoot 'DRIFTR.dll'))
    $binary = [Text.Encoding]::Unicode.GetString($bytes) + [Text.Encoding]::Unicode.GetString($bytes, 1, $bytes.Length - 1)
    if ($OwnerPreview) {
        Assert-True ($binary.Contains('DRIFTR-OwnerPreview')) 'Preview data identity is missing from the payload.'
        Assert-True ($binary.Contains('license/owner-preview-memory')) 'The official private lease request is missing from the preview.'
    } else {
        foreach ($marker in 'license/owner-preview-memory', 'ExperimentalWriteMemoryTarget', 'ExperimentalCapacityFixture') {
            Assert-True (-not $binary.Contains($marker)) "Private or development entry point appears in the RC payload: $marker"
        }
        $metadata = [Text.Encoding]::ASCII.GetString($bytes)
        Assert-True ($metadata -notmatch 'ExperimentalWriteMemoryTarget|ExperimentalCapacityFixture') 'The RC payload contains private writer or synthetic capacity metadata.'
    }
    foreach ($marker in 'DRIFTR_EXPERIMENTAL_CAPACITY', 'DRIFTR_EXPERIMENTAL_MEMORY_TARGETS', 'EXPERIMENTAL ·') {
        Assert-True (-not $binary.Contains($marker)) "Synthetic entry point appears in the preview payload: $marker"
    }
}
Write-Host "PASS: $profileName is Release, self-contained, win-x64, and uses the correct output directory."
Write-Host "PASS: Payload contains $($payloadFiles.Count) files, including DRIFTR, .NET runtime and WebView2 components."
Write-Host "PASS: DRIFTR product/file versions are $versionExpected/$fileVersion and no PDB is present."
Write-Host 'PASS: Payload contains no profile, session or diagnostic data.'
Write-Host 'PASS: Installer versions, identity, per-user scope and data-preservation rules are valid.'
