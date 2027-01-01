# Shared release helpers
# SPDX-License-Identifier: GPL-3.0-or-later

function Assert-ReleaseMaterials {
    param([string]$RepoRoot, [string]$ToolsDir, [string]$ToolManifestPath)
    $buildInfoPath = Join-Path $ToolsDir 'AW_FFmpeg_BUILD_INFO.txt'
    if (-not (Test-Path -LiteralPath $buildInfoPath -PathType Leaf)) { throw 'Missing tools\AW_FFmpeg_BUILD_INFO.txt. Run package_lgpl_materials.sh first.' }
    $manifestLines = Get-Content -LiteralPath $ToolManifestPath
    $hashes = @{}
    foreach ($tool in @('ffmpeg.exe', 'ffprobe.exe')) {
        $line = $manifestLines | Where-Object { $_ -match "^\s*[0-9a-fA-F]{64}\s+$tool\s+\(" } | Select-Object -First 1
        if (-not $line) { throw "Missing SHA-256 entry for $tool." }
        $hashes[$tool] = (($line -split '\s+', 2)[0]).ToLowerInvariant()
        $actual = (Get-FileHash -LiteralPath (Join-Path $ToolsDir $tool) -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actual -ne $hashes[$tool]) { throw "SHA-256 mismatch for $tool." }
    }
    $buildInfo = Get-Content -LiteralPath $buildInfoPath -Raw -Encoding UTF8
    foreach ($tool in @('ffmpeg.exe', 'ffprobe.exe')) {
        $pattern = "(?im)^$($hashes[$tool])\s+\*?$tool\s*$"
        if (-not [regex]::IsMatch($buildInfo, $pattern)) { throw "Build record does not match $tool." }
    }
    $archiveName = 'Aucdtect-Wrapper-FFmpeg-n9.1-LGPL-materials.tar.zst'
    $archivePath = Join-Path (Join-Path $RepoRoot 'release-assets') $archiveName
    $shaPath = "$archivePath.sha256"
    $binaryPath = "$archivePath.binary-sha256"
    foreach ($path in @($archivePath, $shaPath, $binaryPath)) {
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing release material: $path" }
    }
    $shaText = Get-Content -LiteralPath $shaPath -Raw -Encoding ASCII
    $m = [regex]::Match($shaText, "(?im)^\s*([0-9a-f]{64})\s+$archiveName\s*$")
    if (-not $m.Success) { throw 'Invalid LGPL archive SHA-256 sidecar.' }
    $archiveHash = $m.Groups[1].Value.ToLowerInvariant()
    $actualArchiveHash = (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actualArchiveHash -ne $archiveHash) { throw 'LGPL archive SHA-256 does not match its sidecar.' }
    $binaryText = Get-Content -LiteralPath $binaryPath -Raw -Encoding ASCII
    foreach ($tool in @('ffmpeg.exe', 'ffprobe.exe')) {
        if ($binaryText -notmatch "(?im)^\s*$($hashes[$tool])\s+$tool\s*$") { throw "LGPL archive is not tied to $tool." }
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
        if (Test-Path -LiteralPath $metadataScriptPath -PathType Leaf) { Remove-Item -LiteralPath $metadataScriptPath -Force -ErrorAction SilentlyContinue }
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
    if ($notices -match '\{[A-Z][A-Z0-9_]*\}') { throw "Unresolved notice placeholder: $($Matches[0])" }
    Set-Content -LiteralPath $OutputPath -Value $notices -Encoding UTF8 -NoNewline
}
