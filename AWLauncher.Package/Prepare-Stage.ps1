# SPDX-License-Identifier: GPL-3.0-or-later
<#
.SYNOPSIS
  Fills .\stage with the files of the Store package (everything except the manifest and images).

.DESCRIPTION
  Expects the finished portable layout (see docs/BUILD_WINDOWS_RU.txt) in -AppRoot:
    AWLauncher.exe, AW.exe, LICENSE, runtime\, tools\ffmpeg.exe, tools\ffprobe.exe, tools\auCDtect.exe, tools\Takc.exe
  Takc.exe is copied unchanged from tools\ as the bundled TAK 2.3.3 decoder, under the author's written permission.
  ThirdPartyNotices.txt is required and must contain no TODO/DRAFT/REPLACE/FIXME placeholders;
  -AllowMissingNotices turns both checks into warnings, for local test builds only.
  This is a technical staging script. Third-party components remain separate from the Wrapper's GPL license;
  consult ThirdPartyNotices.txt and each component's own terms.
  The portable folder itself is only read, never changed.
#>
[CmdletBinding()]
param(
    [string]$AppRoot = (Split-Path -Parent $PSScriptRoot),
    [switch]$AllowMissingNotices
)
$ErrorActionPreference = 'Stop'
$stage = Join-Path $PSScriptRoot 'stage'

$required = @('AWLauncher.exe', 'AW.exe', 'LICENSE', 'runtime',
              'tools\ffmpeg.exe', 'tools\ffprobe.exe', 'tools\auCDtect.exe', 'tools\Takc.exe',
              'licenses\FFmpeg-COPYING.LGPLv2.1.txt', 'licenses\zlib-LICENSE.txt')
foreach ($r in $required) {
    if (-not (Test-Path (Join-Path $AppRoot $r))) {
        throw "Missing '$r' in $AppRoot. Build the portable layout first (docs/BUILD_WINDOWS_RU.txt)."
    }
}

# Validate everything BEFORE the previous stage is deleted, so a failed check keeps it.
if (-not (Test-Path (Join-Path $AppRoot 'ThirdPartyNotices.txt'))) {
    $msg = 'ThirdPartyNotices.txt is missing next to AW.exe. A public package must ship with completed notices prepared from docs/THIRD_PARTY_NOTICES.md.'
    if ($AllowMissingNotices) { Write-Warning $msg } else { throw "$msg Use -AllowMissingNotices only for a local test build." }
}

# A renamed template must not pass: unresolved placeholders stop the build.
$notices = Join-Path $AppRoot 'ThirdPartyNotices.txt'
if (Test-Path $notices) {
    $left = Select-String -Path $notices -Pattern '(?i)\b(?:TODO|DRAFT|REPLACE|FIXME)\b'
    if ($left) {
        $msg = "ThirdPartyNotices.txt still has unresolved placeholders (first: line $($left[0].LineNumber): $($left[0].Line.Trim()))."
        if ($AllowMissingNotices) { Write-Warning $msg } else { throw "$msg Fill them in or use -AllowMissingNotices for a local test build." }
    }
}

if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Path $stage, (Join-Path $stage 'tools'), (Join-Path $stage 'licenses') | Out-Null

Copy-Item (Join-Path $AppRoot 'AWLauncher.exe') $stage
Copy-Item (Join-Path $AppRoot 'AW.exe') $stage
Copy-Item (Join-Path $AppRoot 'LICENSE') $stage
Copy-Item (Join-Path $AppRoot 'runtime') (Join-Path $stage 'runtime') -Recurse
Copy-Item (Join-Path $AppRoot 'licenses') (Join-Path $stage 'licenses') -Recurse

foreach ($t in 'ffmpeg.exe', 'ffprobe.exe', 'auCDtect.exe', 'Takc.exe') {
    Copy-Item (Join-Path $AppRoot "tools\$t") (Join-Path $stage 'tools')
}
foreach ($opt in 'unifont.otf', 'ThirdPartyNotices.txt') {
    $p = Join-Path $AppRoot $opt
    if (Test-Path $p) { Copy-Item $p $stage } else { Write-Host "Optional file not found, skipped: $opt" }
}
Write-Host "Stage ready: $stage"
Get-ChildItem $stage | Select-Object Name
