# SPDX-License-Identifier: GPL-3.0-or-later
<#
.SYNOPSIS
  Builds the MSIX without Visual Studio (Windows SDK MakeAppx), for a quick local test or CI.

.DESCRIPTION
  Visual Studio users can build AWLauncher.Package.wapproj instead; both produce the same layout.
  -TestSign creates a self-signed certificate whose subject equals the manifest Publisher and
  signs the package so it can be sideloaded for testing. A package for the Store is uploaded
  UNSIGNED-by-you: Microsoft signs it after certification.
#>
[CmdletBinding()]
param(
    [string]$AppRoot = (Split-Path -Parent $PSScriptRoot),
    [string]$OutDir = (Join-Path $PSScriptRoot 'out'),
    [switch]$AllowMissingNotices,
    [switch]$TestSign
)
$ErrorActionPreference = 'Stop'

if ($AllowMissingNotices -and -not $TestSign) {
    throw '-AllowMissingNotices is permitted only together with -TestSign (a Store package must ship its notices).'
}

function Find-SdkTool([string]$name) {
    $roots = @("${env:ProgramFiles(x86)}\Windows Kits\10\bin", "$env:ProgramFiles\Windows Kits\10\bin")
    foreach ($root in $roots) {
        if (Test-Path $root) {
            $hit = Get-ChildItem $root -Recurse -Filter $name -ErrorAction SilentlyContinue |
                   Where-Object { $_.FullName -match '\\x64\\' } |
                   Sort-Object FullName -Descending | Select-Object -First 1
            if ($hit) { return $hit.FullName }
        }
    }
    throw "$name not found. Install the Windows 10/11 SDK."
}

$makeappx = Find-SdkTool 'makeappx.exe'

& (Join-Path $PSScriptRoot 'Prepare-Stage.ps1') -AppRoot $AppRoot -AllowMissingNotices:$AllowMissingNotices

# Pack from a copy so the stage folder stays what the .wapproj expects.
$work = Join-Path $env:TEMP ('AWMsix_' + [guid]::NewGuid().ToString('N'))
Copy-Item (Join-Path $PSScriptRoot 'stage') $work -Recurse
Copy-Item (Join-Path $PSScriptRoot 'Package.appxmanifest') (Join-Path $work 'AppxManifest.xml')
Copy-Item (Join-Path $PSScriptRoot 'Images') (Join-Path $work 'Images') -Recurse

[xml]$manifest = Get-Content (Join-Path $work 'AppxManifest.xml')
$identity = $manifest.Package.Identity

# One shared gate (also run by the .wapproj for Release builds). Relaxations are for -TestSign only.
& (Join-Path $PSScriptRoot 'Check-StoreReadiness.ps1') `
    -StageDir (Join-Path $PSScriptRoot 'stage') `
    -Manifest (Join-Path $PSScriptRoot 'Package.appxmanifest') `
    -RelaxManifest:$TestSign -RelaxNotices:$AllowMissingNotices
if ($LASTEXITCODE -ne 0) { throw 'Store readiness check failed (see the errors above).' }

New-Item -ItemType Directory -Force $OutDir | Out-Null
$msix = Join-Path $OutDir ("AucdtectWrapper_{0}_x64.msix" -f $identity.Version)
if (Test-Path $msix) { Remove-Item $msix -Force }
& $makeappx pack /d $work /p $msix /o
if ($LASTEXITCODE -ne 0) { throw "makeappx failed with exit code $LASTEXITCODE" }

if ($TestSign) {
    $signtool = Find-SdkTool 'signtool.exe'
    $cert = New-SelfSignedCertificate -Type Custom -Subject $identity.Publisher `
        -KeyUsage DigitalSignature -FriendlyName 'Aucdtect Wrapper test' `
        -CertStoreLocation 'Cert:\CurrentUser\My' `
        -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3', '2.5.29.19={text}')
    $pwd = ConvertTo-SecureString -String 'test' -Force -AsPlainText
    $pfx = Join-Path $OutDir 'AWTest.pfx'
    $cer = Join-Path $OutDir 'AWTest.cer'
    Export-PfxCertificate -Cert $cert -FilePath $pfx -Password $pwd | Out-Null
    Export-Certificate -Cert $cert -FilePath $cer | Out-Null
    & $signtool sign /fd SHA256 /a /f $pfx /p test $msix
    if ($LASTEXITCODE -ne 0) { throw "signtool failed with exit code $LASTEXITCODE" }
    Write-Host ''
    Write-Host 'Install for testing (elevated PowerShell):'
    Write-Host "  Import-Certificate -FilePath '$cer' -CertStoreLocation Cert:\LocalMachine\TrustedPeople"
    Write-Host "  Add-AppxPackage '$msix'"
}

Remove-Item $work -Recurse -Force
Write-Host "Package: $msix"
