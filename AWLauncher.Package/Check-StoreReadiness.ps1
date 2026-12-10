# SPDX-License-Identifier: GPL-3.0-or-later
<#
.SYNOPSIS
  Final gate for a Store package. Used by Build-Msix.ps1 and, for Release builds, by
  AWLauncher.Package.wapproj, so the Visual Studio route cannot skip the checks.

.DESCRIPTION
  Fails (exit code 1) when the staged package would not be fit for Partner Center:
    - the stage folder lacks AW.exe, LICENSE, runtime\ or the required tools;
    - stage\ThirdPartyNotices.txt is missing or still has TODO/DRAFT/REPLACE/FIXME placeholders;
    - Package.appxmanifest still uses the repository's local test-signing identity rather than
      the exact Product identity assigned by Partner Center;
    - a Takc.exe is anywhere in the stage folder (it is not part of Aucdtect Wrapper; there is no switch
      to include it).
  This script checks package structure and notices formatting only; it does not replace a review of
  each component's own license and attribution requirements.
  -RelaxManifest / -RelaxNotices turn the manifest and notices findings into warnings. They exist
  for local test packages only (Build-Msix.ps1 allows them solely together with -TestSign).
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$StageDir,
    [Parameter(Mandatory)][string]$Manifest,
    [switch]$RelaxManifest,
    [switch]$RelaxNotices
)
$ErrorActionPreference = 'Stop'
$problems = New-Object System.Collections.Generic.List[string]

function Report([string]$message, [bool]$relaxed) {
    if ($relaxed) { Write-Warning $message } else { $problems.Add($message) }
}

# Stage content
foreach ($r in 'AW.exe', 'LICENSE', 'runtime', 'tools\ffmpeg.exe', 'tools\ffprobe.exe', 'tools\auCDtect.exe') {
    if (-not (Test-Path (Join-Path $StageDir $r))) {
        $problems.Add("Stage is incomplete: '$r' is missing in $StageDir. Run Prepare-Stage.ps1 first.")
    }
}

# Third-party notices
$notices = Join-Path $StageDir 'ThirdPartyNotices.txt'
if (-not (Test-Path $notices)) {
    Report "ThirdPartyNotices.txt is missing in the stage folder." $RelaxNotices.IsPresent
} else {
    $left = Select-String -Path $notices -Pattern '(?i)\b(?:TODO|DRAFT|REPLACE|FIXME)\b'
    if ($left) {
        Report ("ThirdPartyNotices.txt still has unresolved placeholders (first: line {0}: {1})." -f $left[0].LineNumber, $left[0].Line.Trim()) $RelaxNotices.IsPresent
    }
}

# Manifest identity
[xml]$m = Get-Content -Raw -Path $Manifest
$names = @()
if ($m.Package.Identity.Name -like 'REPLACE*') { $names += 'Identity Name' }
if ($m.Package.Identity.Publisher -eq 'CN=00000000-0000-0000-0000-000000000000') { $names += 'Identity Publisher' }
if ($m.Package.Properties.PublisherDisplayName -like 'REPLACE*') { $names += 'PublisherDisplayName' }
if ($names.Count -gt 0) {
    Report ("Package.appxmanifest has incomplete identity fields: {0}." -f ($names -join ', ')) $RelaxManifest.IsPresent
}
$usesLocalIdentity = ($m.Package.Identity.Name -eq 'AucdtectWrapper' -and
                      $m.Package.Identity.Publisher -eq 'CN=Aucdtect Wrapper')
if ($usesLocalIdentity) {
    Report 'The manifest uses the repository identity for local test signing. Before Store submission, replace Identity Name, Publisher and PublisherDisplayName with the exact Partner Center Product identity.' $RelaxManifest.IsPresent
}

# Takc.exe must never be in the package, in any folder.
$takcFiles = @(Get-ChildItem -Path $StageDir -Recurse -File -ErrorAction SilentlyContinue |
               Where-Object { $_.Name -ieq 'Takc.exe' })
if ($takcFiles.Count -gt 0) {
    $problems.Add("Takc.exe must not be part of the package, but the stage contains: " + (($takcFiles | ForEach-Object { $_.FullName }) -join ', ') + ". Remove it; users choose their own copy in the launcher settings.")
}

if ($problems.Count -gt 0) {
    foreach ($p in $problems) { [Console]::Error.WriteLine("error: $p") }
    exit 1
}
Write-Host 'Store readiness check passed.'
