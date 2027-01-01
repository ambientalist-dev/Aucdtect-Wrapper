[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

. (Join-Path $PSScriptRoot 'Release-Common.ps1')

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$toolsDir = Join-Path $repoRoot 'tools'
$pythonExe = Join-Path $repoRoot '.venv_final\Scripts\python.exe'
$launcherProject = Join-Path $repoRoot 'AWLauncher\AWLauncher.csproj'
$launcherAssets = Join-Path $repoRoot 'AWLauncher\obj\project.assets.json'
$launcherExe = Join-Path $repoRoot 'AWLauncher\bin\Release\net472\AWLauncher.exe'
$distRoot = Join-Path $repoRoot 'dist_onedir'
$buildRoot = Join-Path $repoRoot 'build_onedir'
$specRoot = Join-Path $repoRoot 'spec_onedir'
$versionMatch = Select-String -LiteralPath (Join-Path $repoRoot 'aw_version.py') -Pattern '^VERSION = "(\d+\.\d+\.\d+)"'
if (-not $versionMatch) { throw 'VERSION not found in aw_version.py' }
$appVersion = $versionMatch.Matches[0].Groups[1].Value
$versionParts = @($appVersion.Split('.')) + @('0')
$fileVersionTuple = $versionParts -join ', '
$releaseRoot = Join-Path $repoRoot "release\Aucdtect-Wrapper-$appVersion"
$logRoot = Join-Path $repoRoot 'build-logs'
$timestamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$logFile = Join-Path $logRoot "Build-Quick-Release-$timestamp.log"
$transcriptStarted = $false
$locationPushed = $false
$originalPath = $env:PATH
$startedAt = Get-Date

function Write-Step {
    param([Parameter(Mandatory)][string]$Message)
    Write-Host "`n============================================================" -ForegroundColor DarkGray
    Write-Host $Message -ForegroundColor Cyan
    Write-Host "============================================================" -ForegroundColor DarkGray
}

function Assert-File {
    param([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)][string]$Description)
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw "Не найден ${Description}: $Path"
    }
}

function Assert-Directory {
    param([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)][string]$Description)
    if (-not (Test-Path -LiteralPath $Path -PathType Container)) {
        throw "Не найдена ${Description}: $Path"
    }
}

function Invoke-Checked {
    param(
        [Parameter(Mandatory)][string]$FilePath,
        [Parameter(Mandatory)][string[]]$Arguments,
        [Parameter(Mandatory)][string]$Step
    )

    Write-Host "> $FilePath $($Arguments -join ' ')" -ForegroundColor DarkGray
    $previousErrorActionPreference = $ErrorActionPreference
    $code = $null
    try {
        # Windows PowerShell 5.1 may promote native stderr to a terminating error under Stop.
        $ErrorActionPreference = 'Continue'
        & $FilePath @Arguments 2>&1 | ForEach-Object { Write-Host $_ }
        $code = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $previousErrorActionPreference
    }
    if ($null -eq $code -or $code -ne 0) {
        throw "${Step}: команда завершилась с кодом $code. См. журнал: $logFile"
    }
}

try {
    New-Item -ItemType Directory -Force -Path $logRoot | Out-Null
    Start-Transcript -LiteralPath $logFile -Force | Out-Null
    $transcriptStarted = $true
    Push-Location $repoRoot
    $locationPushed = $true

    Write-Host "Aucdtect Wrapper $appVersion — быстрая пересборка portable-релиза" -ForegroundColor Green
    Write-Host "Исходная папка: $repoRoot"
    Write-Host "Папка результата: $releaseRoot"
    Write-Host 'Режим: пересборка AW.exe и AWLauncher.exe без установки зависимостей и регрессионных тестов.'

    if ($env:OS -ne 'Windows_NT') {
        throw 'Этот сценарий предназначен для Windows.'
    }

    # Minimal prerequisite checks only. No package installation, dependency validation,
    # source audit, runtime probes or regression tests are performed in this fast path.
    Write-Step 'Подготовка — проверка наличия уже установленных инструментов'
    Assert-File -Path $pythonExe -Description 'Python из существующего .venv_final'
    Assert-File -Path (Join-Path $repoRoot 'AW.py') -Description 'AW.py'
    Assert-File -Path $launcherProject -Description 'AWLauncher.csproj'
    Assert-File -Path $launcherAssets -Description 'AWLauncher\obj\project.assets.json (нужен результат предыдущей полной сборки/restore)'
    Assert-File -Path (Join-Path $repoRoot 'LICENSE') -Description 'LICENSE'
    Assert-File -Path (Join-Path $repoRoot 'README_RU.md') -Description 'README_RU.md'
    Assert-File -Path (Join-Path $repoRoot 'README.md') -Description 'README.md'

    $toolManifest = Join-Path $toolsDir 'TOOLS_SHA256.txt'
    Assert-File -Path $toolManifest -Description 'tools\TOOLS_SHA256.txt'
    $toolManifestLines = Get-Content -LiteralPath $toolManifest
    foreach ($tool in @('ffmpeg.exe', 'ffprobe.exe', 'auCDtect.exe', 'Takc.exe')) {
        $toolPath = Join-Path $toolsDir $tool
        Assert-File -Path $toolPath -Description "tools\$tool"
        $manifestLine = $toolManifestLines | Where-Object { $_ -match "^[0-9a-fA-F]{64}\s+$tool\s+\(" } | Select-Object -First 1
        if (-not $manifestLine) { throw "В tools\TOOLS_SHA256.txt нет записи SHA-256 для $tool." }
        $expectedHash = ($manifestLine -split '\s+', 2)[0].ToLowerInvariant()
        $actualHash = (Get-FileHash -LiteralPath $toolPath -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actualHash -ne $expectedHash) {
            throw "SHA-256 не совпадает для $tool. Ожидалось $expectedHash, получено $actualHash."
        }
        Write-Host "SHA-256 OK: $tool ($actualHash)" -ForegroundColor Green
    }

    $dotnet = Get-Command 'dotnet.exe' -ErrorAction SilentlyContinue
    if (-not $dotnet) { $dotnet = Get-Command 'dotnet' -ErrorAction SilentlyContinue }
    if (-not $dotnet) {
        throw 'Не найден dotnet.exe. Установи .NET SDK / Visual Studio Build Tools.'
    }

    $targetingPack = 'C:\Program Files (x86)\Reference Assemblies\Microsoft\Framework\.NETFramework\v4.7.2'
    if (-not (Test-Path -LiteralPath $targetingPack -PathType Container)) {
        throw 'Не найден .NET Framework 4.7.2 Targeting Pack.'
    }

    $env:PATH = "$toolsDir;$env:PATH"
    $releaseMaterials = Assert-ReleaseMaterials -RepoRoot $repoRoot -ToolsDir $toolsDir -ToolManifestPath $toolManifest

    Write-Step 'Проверка FFmpeg для расширенной MD5-проверки FLAC'
    & (Join-Path $PSScriptRoot 'Check-FfmpegMd5Support.ps1') -FfmpegPath (Join-Path $toolsDir 'ffmpeg.exe')

    Write-Step '1/3 — Пересборка AWLauncher.exe'
    Push-Location (Join-Path $repoRoot 'AWLauncher')
    try {
        Invoke-Checked -FilePath $dotnet.Source -Arguments @('build', 'AWLauncher.csproj', '-c', 'Release', '-t:Rebuild', '--no-restore', '--nologo') -Step 'Сборка AWLauncher.exe'
    }
    finally {
        Pop-Location
    }
    Assert-File -Path $launcherExe -Description 'собранный AWLauncher.exe'

    Write-Step '2/3 — Пересборка AW.exe через PyInstaller onedir'
    foreach ($path in @($buildRoot, $distRoot, $specRoot)) {
        if (Test-Path -LiteralPath $path) {
            Remove-Item -LiteralPath $path -Recurse -Force
        }
    }

    $buildMeta = Join-Path $repoRoot '.build-meta'
    New-Item -ItemType Directory -Force -Path $buildMeta | Out-Null
    $versionFile = Join-Path $buildMeta 'version_file.txt'
    $versionInfo = @(
        'VSVersionInfo(',
        '  ffi=FixedFileInfo(',
        "    filevers=($fileVersionTuple),",
        "    prodvers=($fileVersionTuple),",
        '    mask=0x3f,',
        '    flags=0x0,',
        '    OS=0x40004,',
        '    fileType=0x1,',
        '    subtype=0x0,',
        '    date=(0, 0)',
        '  ),',
        '  kids=[',
        '    StringFileInfo([',
        '      StringTable(',
        "        '040904B0',",
        "        [StringStruct('CompanyName', 'Aucdtect Wrapper'),",
        "         StringStruct('FileDescription', 'Aucdtect Wrapper'),",
        "         StringStruct('FileVersion', '$appVersion.0'),",
        "         StringStruct('InternalName', 'AW'),",
        "         StringStruct('OriginalFilename', 'AW.exe'),",
        "         StringStruct('ProductName', 'Aucdtect Wrapper'),",
        "         StringStruct('ProductVersion', '$appVersion.0')])",
        '    ]),',
        "    VarFileInfo([VarStruct('Translation', [1033, 1200])])",
        '  ]',
        ')'
    )
    Set-Content -LiteralPath $versionFile -Value $versionInfo -Encoding ASCII

    $pyInstallerArgs = @(
        '-m', 'PyInstaller',
        '--clean', '--noconfirm', '--noupx', '--onedir', '--console',
        '--name', 'AW',
        '--distpath', $distRoot,
        '--workpath', $buildRoot,
        '--specpath', $specRoot,
        '--contents-directory', 'runtime',
        '--version-file', $versionFile,
        '--hidden-import=mpl_toolkits.axes_grid1',
        '--collect-all', 'oxipng',
        '--collect-all', 'wcwidth',
        'AW.py'
    )
    Invoke-Checked -FilePath $pythonExe -Arguments $pyInstallerArgs -Step 'Сборка AW.exe через PyInstaller'

    $builtAw = Join-Path $distRoot 'AW\AW.exe'
    $builtRuntime = Join-Path $distRoot 'AW\runtime'
    Assert-File -Path $builtAw -Description 'dist_onedir\AW\AW.exe'
    Assert-Directory -Path $builtRuntime -Description 'dist_onedir\AW\runtime'

    Write-Step '3/3 — Формирование portable-папки и SHA-256'
    if (Test-Path -LiteralPath $releaseRoot) {
        Remove-Item -LiteralPath $releaseRoot -Recurse -Force
    }
    New-Item -ItemType Directory -Force -Path $releaseRoot | Out-Null
    New-Item -ItemType Directory -Force -Path (Join-Path $releaseRoot 'tools') | Out-Null
    New-Item -ItemType Directory -Force -Path (Join-Path $releaseRoot 'licenses') | Out-Null

    Copy-Item -LiteralPath $builtAw -Destination (Join-Path $releaseRoot 'AW.exe') -Force
    Copy-Item -LiteralPath $builtRuntime -Destination (Join-Path $releaseRoot 'runtime') -Recurse -Force
    Copy-Item -LiteralPath $launcherExe -Destination (Join-Path $releaseRoot 'AWLauncher.exe') -Force
    Copy-Item -LiteralPath (Join-Path $repoRoot 'LICENSE') -Destination (Join-Path $releaseRoot 'LICENSE') -Force
    Copy-Item -LiteralPath (Join-Path $repoRoot 'README.md') -Destination (Join-Path $releaseRoot 'README.md') -Force
    Copy-Item -LiteralPath (Join-Path $repoRoot 'README_RU.md') -Destination (Join-Path $releaseRoot 'README_RU.md') -Force
    New-ReleaseThirdPartyNotices -PythonExe $pythonExe -TemplatePath (Join-Path $repoRoot 'docs\THIRD_PARTY_NOTICES.txt') -OutputPath (Join-Path $releaseRoot 'ThirdPartyNotices.txt') -Version $appVersion -ArchiveHash $releaseMaterials.ArchiveHash -FfmpegHash $releaseMaterials.FfmpegHash -FfprobeHash $releaseMaterials.FfprobeHash
    Copy-Item -LiteralPath (Join-Path $toolsDir 'ffmpeg-build\licenses\FFmpeg-COPYING.LGPLv2.1.txt') -Destination (Join-Path $releaseRoot 'licenses\FFmpeg-COPYING.LGPLv2.1.txt') -Force
    Copy-Item -LiteralPath (Join-Path $toolsDir 'ffmpeg-build\licenses\zlib-LICENSE.txt') -Destination (Join-Path $releaseRoot 'licenses\zlib-LICENSE.txt') -Force

    foreach ($tool in @('ffmpeg.exe', 'ffprobe.exe', 'auCDtect.exe', 'Takc.exe')) {
        Copy-Item -LiteralPath (Join-Path $toolsDir $tool) -Destination (Join-Path $releaseRoot "tools\$tool") -Force
    }
    Copy-Item -LiteralPath $releaseMaterials.BuildInfoPath -Destination (Join-Path $releaseRoot 'tools\AW_FFmpeg_BUILD_INFO.txt') -Force

    $optionalFont = Join-Path $repoRoot 'unifont.otf'
    if (Test-Path -LiteralPath $optionalFont -PathType Leaf) {
        Copy-Item -LiteralPath $optionalFont -Destination (Join-Path $releaseRoot 'unifont.otf') -Force
    }

    $buildInfo = @(
        "Aucdtect Wrapper $appVersion",
        "Build date: $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss zzz')",
        'Build type: quick rebuild',
        'AW package: rebuilt with the existing .venv_final and installed PyInstaller; onedir with runtime folder',
        'Launcher: rebuilt with .NET Framework 4.7.2 / WPF using existing restored project assets',
        'Python dependencies were not installed or upgraded.',
        'Regression tests, dependency checks and runtime probes were skipped.',
        '',
        'External tools copied from the local tools\ directory:',
        'ffmpeg.exe, ffprobe.exe, auCDtect.exe',
        'Takc.exe (original TAK 2.3.3) is included unchanged under tools\; see ThirdPartyNotices.txt.',
        '',
        'auCDtect.exe is included unchanged as a separate freeware component; see ThirdPartyNotices.txt and the authors'' official page.',
        'Official auCDtect page: https://aucdtect.narod.ru/index-en.html',
        'FFmpeg LGPL and zlib license texts are included in the licenses directory.',
        'The matching FFmpeg build record is included as tools\AW_FFmpeg_BUILD_INFO.txt.',
        "ffmpeg.exe SHA-256: $($releaseMaterials.FfmpegHash)",
        "ffprobe.exe SHA-256: $($releaseMaterials.FfprobeHash)",
        "Matching source/relink archive: $($releaseMaterials.ArchiveName)",
        "Matching archive SHA-256: $($releaseMaterials.ArchiveHash)",
        'The archive is a separate GitHub Release asset:',
        'https://github.com/ambientalist-dev/Aucdtect-Wrapper/releases/latest/download/Aucdtect-Wrapper-FFmpeg-n9.1-LGPL-materials.tar.zst'
    )
    Set-Content -LiteralPath (Join-Path $releaseRoot 'BUILD-INFO.txt') -Value $buildInfo -Encoding UTF8

    $hashLines = New-Object System.Collections.Generic.List[string]
    $hashTargets = @(
        (Join-Path $releaseRoot 'AW.exe'),
        (Join-Path $releaseRoot 'AWLauncher.exe'),
        (Join-Path $releaseRoot 'tools\ffmpeg.exe'),
        (Join-Path $releaseRoot 'tools\ffprobe.exe'),
        (Join-Path $releaseRoot 'tools\auCDtect.exe'),
        (Join-Path $releaseRoot 'tools\Takc.exe'),
        (Join-Path $releaseRoot 'tools\AW_FFmpeg_BUILD_INFO.txt'),
        (Join-Path $releaseRoot 'licenses\FFmpeg-COPYING.LGPLv2.1.txt'),
        (Join-Path $releaseRoot 'licenses\zlib-LICENSE.txt')
    )
    foreach ($file in $hashTargets) {
        $hash = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant()
        $relative = $file.Substring($releaseRoot.Length + 1)
        $hashLines.Add("$hash  $relative")
    }
    Set-Content -LiteralPath (Join-Path $releaseRoot 'SHA256SUMS.txt') -Value $hashLines -Encoding ASCII

    $portableZip = Join-Path (Split-Path -Parent $releaseRoot) "Aucdtect-Wrapper-$appVersion-win-x64-portable.zip"
    $portableZipHash = "${portableZip}.sha256"
    if (Test-Path -LiteralPath $portableZip) { Remove-Item -LiteralPath $portableZip -Force }
    if (Test-Path -LiteralPath $portableZipHash) { Remove-Item -LiteralPath $portableZipHash -Force }
    # The ZIP holds one top folder, "Aucdtect Wrapper", so unpacking does not scatter the files.
    $zipStage = Join-Path (Split-Path -Parent $releaseRoot) '.zip-stage'
    if (Test-Path -LiteralPath $zipStage) { Remove-Item -LiteralPath $zipStage -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $zipStage | Out-Null
    $zipFolder = Join-Path $zipStage 'Aucdtect Wrapper'
    Copy-Item -LiteralPath $releaseRoot -Destination $zipFolder -Recurse
    Compress-Archive -LiteralPath $zipFolder -DestinationPath $portableZip -CompressionLevel Optimal -Force
    Remove-Item -LiteralPath $zipStage -Recurse -Force
    $archiveHash = (Get-FileHash -LiteralPath $portableZip -Algorithm SHA256).Hash.ToLowerInvariant()
    Set-Content -LiteralPath $portableZipHash -Value "$archiveHash  $(Split-Path -Leaf $portableZip)" -Encoding ASCII

    Write-Host "`nБыстрая пересборка завершена." -ForegroundColor Green
    Write-Host "Portable-папка: $releaseRoot" -ForegroundColor Green
    Write-Host "Запуск: $(Join-Path $releaseRoot 'AWLauncher.exe')"
    Write-Host "SHA-256: $(Join-Path $releaseRoot 'SHA256SUMS.txt')"
    Write-Host "GitHub Release ZIP: $portableZip" -ForegroundColor Green
    Write-Host "ZIP SHA-256: $portableZipHash"
    Write-Host "Журнал: $logFile"
    Write-Host 'AW.exe и AWLauncher.exe пересобраны; установка зависимостей и регрессионные тесты пропущены.' -ForegroundColor Yellow
    $elapsed = (Get-Date) - $startedAt
    Write-Host ("Время выполнения: {0:hh\:mm\:ss}" -f $elapsed)
}
catch {
    Write-Host "`nБЫСТРАЯ СБОРКА ОСТАНОВЛЕНА: $($_.Exception.Message)" -ForegroundColor Red
    if ($logFile) { Write-Host "Журнал: $logFile" -ForegroundColor Yellow }
    exit 1
}
finally {
    $env:PATH = $originalPath
    if ($locationPushed) { Pop-Location -ErrorAction SilentlyContinue }
    if ($transcriptStarted) { Stop-Transcript | Out-Null }
}
