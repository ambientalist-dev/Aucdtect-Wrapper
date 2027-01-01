# Shared release helpers
# SPDX-License-Identifier: GPL-3.0-or-later

function Assert-ReleaseMaterials {
    param([string]$RepoRoot, [string]$ToolsDir, [string]$ToolManifestPath)

    $ffmpegMetaDir = Join-Path $ToolsDir 'ffmpeg-build'
    $buildInfoPath = Join-Path $ffmpegMetaDir 'AW_FFmpeg_BUILD_INFO.txt'
    $binaryManifestPath = Join-Path $ffmpegMetaDir 'DISTRIBUTED_BINARY_SHA256.txt'
    $archiveChecksumPath = Join-Path $ffmpegMetaDir 'Aucdtect-Wrapper-FFmpeg-n9.1-LGPL-materials.tar.zst.sha256'
    $archiveName = 'Aucdtect-Wrapper-FFmpeg-n9.1-LGPL-materials.tar.zst'
    $archiveDir = Join-Path $RepoRoot 'release-assets'
    $archivePath = Join-Path $archiveDir $archiveName

    foreach ($path in @($buildInfoPath, $binaryManifestPath, $archiveChecksumPath)) {
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
            throw "Missing pinned FFmpeg release metadata: $path"
        }
    }

    $manifestLines = Get-Content -LiteralPath $ToolManifestPath
    $buildInfo = Get-Content -LiteralPath $buildInfoPath -Raw -Encoding UTF8
    $binaryManifest = Get-Content -LiteralPath $binaryManifestPath -Raw -Encoding ASCII
    $hashes = @{}

    foreach ($tool in @('ffmpeg.exe', 'ffprobe.exe')) {
        $escapedTool = [regex]::Escape($tool)
        $manifestLine = $manifestLines | Where-Object {
            $_ -match "^\s*[0-9a-fA-F]{64}\s+$escapedTool\s+\("
        } | Select-Object -First 1
        if (-not $manifestLine) { throw "Missing SHA-256 entry for $tool in tools\TOOLS_SHA256.txt." }

        $hashes[$tool] = (($manifestLine -split '\s+', 2)[0]).ToLowerInvariant()
        $actualHash = (Get-FileHash -LiteralPath (Join-Path $ToolsDir $tool) -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actualHash -ne $hashes[$tool]) {
            throw "SHA-256 mismatch for $tool. The executable does not match tools\TOOLS_SHA256.txt."
        }

        $hashPattern = "(?im)^\s*$($hashes[$tool])\s+\*?$escapedTool\s*$"
        if (-not [regex]::IsMatch($buildInfo, $hashPattern)) {
            throw "AW_FFmpeg_BUILD_INFO.txt does not describe the pinned $tool."
        }
        if (-not [regex]::IsMatch($binaryManifest, $hashPattern)) {
            throw "The LGPL archive binary manifest does not match the pinned $tool."
        }
    }

    if ($buildInfo -notmatch '(?s)--enable-encoder=[^\r\n]*pcm_s32le') {
        throw 'The pinned FFmpeg build record does not show the pcm_s32le encoder.'
    }
    if ($buildInfo -notmatch '(?s)--enable-muxer=[^\r\n]*pcm_s32le') {
        throw 'The pinned FFmpeg build record does not show the pcm_s32le muxer.'
    }

    $checksumText = Get-Content -LiteralPath $archiveChecksumPath -Raw -Encoding ASCII
    $archivePattern = "(?im)^\s*([0-9a-f]{64})\s+$([regex]::Escape($archiveName))\s*$"
    $checksumMatch = [regex]::Match($checksumText, $archivePattern)
    if (-not $checksumMatch.Success) {
        throw 'The pinned LGPL archive checksum file has an invalid format.'
    }
    $archiveHash = $checksumMatch.Groups[1].Value.ToLowerInvariant()

    $downloadedArchive = $false
    if (-not (Test-Path -LiteralPath $archivePath -PathType Leaf)) {
        New-Item -ItemType Directory -Force -Path $archiveDir | Out-Null
        $downloadUrl = 'https://github.com/ambientalist-dev/Aucdtect-Wrapper/releases/latest/download/Aucdtect-Wrapper-FFmpeg-n9.1-LGPL-materials.tar.zst'
        try {
            Invoke-WebRequest -Uri $downloadUrl -OutFile $archivePath -UseBasicParsing -ErrorAction Stop
            $downloadedArchive = $true
        }
        catch {
            if (Test-Path -LiteralPath $archivePath -PathType Leaf) {
                Remove-Item -LiteralPath $archivePath -Force -ErrorAction SilentlyContinue
            }
            throw "The matching FFmpeg LGPL archive is not in release-assets and could not be downloaded. Place $archiveName in $archiveDir. Download URL: $downloadUrl. Details: $($_.Exception.Message)"
        }
    }

    $actualArchiveHash = (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actualArchiveHash -ne $archiveHash) {
        if ($downloadedArchive -and (Test-Path -LiteralPath $archivePath -PathType Leaf)) {
            Remove-Item -LiteralPath $archivePath -Force -ErrorAction SilentlyContinue
        }
        throw "The local LGPL archive hash does not match the pinned build. Expected $archiveHash; actual $actualArchiveHash. Replace $archivePath with the matching archive linked in docs/FFMPEG_LGPL_MATERIALS_RU.md. Do not rebuild FFmpeg."
    }

    return [pscustomobject]@{
        ArchiveName = $archiveName
        ArchivePath = $archivePath
        ArchiveHash = $archiveHash
        BuildInfoPath = $buildInfoPath
        FfmpegHash = $hashes['ffmpeg.exe']
        FfprobeHash = $hashes['ffprobe.exe']
    }
}

function New-ReleaseThirdPartyNotices {
    param([string]$PythonExe, [string]$TemplatePath, [string]$OutputPath, [string]$Version, [string]$ArchiveHash, [string]$FfmpegHash, [string]$FfprobeHash)

    $metadataCode = @'
import importlib.metadata as m
import json
import sys
import soundfile as sf

print(json.dumps({
    "PYTHON_VERSION": sys.version.split()[0],
    "NUMPY_VERSION": m.version("numpy"),
    "SOUNDFILE_VERSION": m.version("soundfile"),
    "LIBSNDFILE_VERSION": str(sf.__libsndfile_version__),
    "MATPLOTLIB_VERSION": m.version("matplotlib"),
    "PILLOW_VERSION": m.version("Pillow"),
    "WCWIDTH_VERSION": m.version("wcwidth"),
    "PYOXIPNG_VERSION": m.version("pyoxipng"),
    "PYINSTALLER_VERSION": m.version("PyInstaller")
}))
'@

    $metadataScriptPath = Join-Path $env:TEMP ('aw-release-metadata-' + [Guid]::NewGuid().ToString('N') + '.py')
    try {
        Set-Content -LiteralPath $metadataScriptPath -Value $metadataCode -Encoding ASCII
        $metadataOutput = & $PythonExe $metadataScriptPath 2>&1
        if ($LASTEXITCODE -ne 0) { throw "Cannot read package versions: $($metadataOutput -join ' ')" }
        $versions = ($metadataOutput -join [Environment]::NewLine) | ConvertFrom-Json
    }
    finally {
        if (Test-Path -LiteralPath $metadataScriptPath -PathType Leaf) {
            Remove-Item -LiteralPath $metadataScriptPath -Force -ErrorAction SilentlyContinue
        }
    }

    $notices = Get-Content -LiteralPath $TemplatePath -Raw -Encoding UTF8
    $notices = $notices.Replace('{VERSION}', $Version)
    $notices = $notices.Replace('{FFMPEG_LGPL_ARCHIVE_SHA256}', $ArchiveHash)
    $notices = $notices.Replace('{FFMPEG_SHA256}', $FfmpegHash)
    $notices = $notices.Replace('{FFPROBE_SHA256}', $FfprobeHash)
    $notices = $notices.Replace('{PYTHON_VERSION}', [string]$versions.PYTHON_VERSION)
    $notices = $notices.Replace('{NUMPY_VERSION}', [string]$versions.NUMPY_VERSION)
    $notices = $notices.Replace('{SOUNDFILE_VERSION}', [string]$versions.SOUNDFILE_VERSION)
    $notices = $notices.Replace('{LIBSNDFILE_VERSION}', [string]$versions.LIBSNDFILE_VERSION)
    $notices = $notices.Replace('{MATPLOTLIB_VERSION}', [string]$versions.MATPLOTLIB_VERSION)
    $notices = $notices.Replace('{PILLOW_VERSION}', [string]$versions.PILLOW_VERSION)
    $notices = $notices.Replace('{WCWIDTH_VERSION}', [string]$versions.WCWIDTH_VERSION)
    $notices = $notices.Replace('{PYOXIPNG_VERSION}', [string]$versions.PYOXIPNG_VERSION)
    $notices = $notices.Replace('{PYINSTALLER_VERSION}', [string]$versions.PYINSTALLER_VERSION)

    if ($notices -match '\{[A-Z][A-Z0-9_]*\}') {
        throw "Unresolved third-party notice placeholder: $($Matches[0])"
    }
    Set-Content -LiteralPath $OutputPath -Value $notices -Encoding UTF8 -NoNewline
}
