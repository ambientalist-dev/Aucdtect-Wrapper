[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidateNotNullOrEmpty()]
    [string]$FfmpegPath
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path -LiteralPath $FfmpegPath -PathType Leaf)) {
    throw "FFmpeg executable not found: $FfmpegPath"
}

function Get-FfmpegListing {
    param(
        [Parameter(Mandatory = $true)]
        [string[]]$Arguments,

        [Parameter(Mandatory = $true)]
        [string]$Description
    )

    $previousErrorActionPreference = $ErrorActionPreference
    $exitCode = $null
    try {
        # Windows PowerShell 5.1 may promote native stderr to a terminating error under Stop.
        $ErrorActionPreference = 'Continue'
        $output = & $FfmpegPath @Arguments 2>&1 | Out-String
        $exitCode = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $previousErrorActionPreference
    }

    if ($null -eq $exitCode -or $exitCode -ne 0) {
        throw ("{0} failed with exit code {1}: {2}" -f $Description, $exitCode, $FfmpegPath)
    }

    return $output
}

$encoders = Get-FfmpegListing -Arguments @('-hide_banner', '-encoders') -Description 'FFmpeg encoder listing'
if ($encoders -notmatch '(?m)^\s*A[A-Z.]*\s+pcm_s32le\s') {
    throw 'The pinned FFmpeg build is missing the pcm_s32le encoder required for FLAC STREAMINFO MD5 verification above 24 bits.'
}

$muxers = Get-FfmpegListing -Arguments @('-hide_banner', '-muxers') -Description 'FFmpeg muxer listing'
if ($muxers -notmatch '(?m)^\s*E\s+s32le(?:\s|$)') {
    throw 'The pinned FFmpeg build is missing the s32le muxer required for FLAC STREAMINFO MD5 verification above 24 bits.'
}

Write-Host 'FFmpeg MD5 capability OK: pcm_s32le encoder and s32le muxer are present.' -ForegroundColor Green
