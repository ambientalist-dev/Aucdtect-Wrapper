[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

. (Join-Path $PSScriptRoot 'Release-Common.ps1')

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$toolsDir = Join-Path $repoRoot 'tools'
$venvDir = Join-Path $repoRoot '.venv_final'
$pythonExe = Join-Path $venvDir 'Scripts\python.exe'
$launcherProject = Join-Path $repoRoot 'AWLauncher\AWLauncher.csproj'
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
$logFile = Join-Path $logRoot "Build-Release-$timestamp.log"
$transcriptStarted = $false
$originalPath = $env:PATH
$locationPushed = $false
$startedAt = Get-Date

function Write-Step {
    param([Parameter(Mandatory)][string]$Message)
    Write-Host "`n============================================================" -ForegroundColor DarkGray
    Write-Host $Message -ForegroundColor Cyan
    Write-Host "============================================================" -ForegroundColor DarkGray
}

function Invoke-Checked {
    param(
        [Parameter(Mandatory)][string]$FilePath,
        [Parameter(Mandatory)][string[]]$Arguments,
        [Parameter(Mandatory)][string]$Step
    )

    Write-Host "> $FilePath $($Arguments -join ' ')" -ForegroundColor DarkGray
    # Windows PowerShell 5.1 can turn native stderr into terminating errors
    # when ErrorActionPreference=Stop. Keep stderr visible and check the exit code.
    $previousErrorActionPreference = $ErrorActionPreference
    try {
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

function Invoke-PythonCode {
    param(
        [Parameter(Mandatory)][AllowEmptyString()][string[]]$Lines,
        [Parameter(Mandatory)][string]$Step
    )

    # Avoid passing embedded Python source through native argument parsing.
    # The source contains ASCII only, so write it without a BOM for Python.
    $checkDir = Join-Path $repoRoot '.build-meta'
    New-Item -ItemType Directory -Force -Path $checkDir | Out-Null
    $checkScript = Join-Path $checkDir 'build_check.py'
    try {
        Set-Content -LiteralPath $checkScript -Value $Lines -Encoding ASCII
        Invoke-Checked -FilePath $pythonExe -Arguments @($checkScript) -Step $Step
    }
    finally {
        if (Test-Path -LiteralPath $checkScript -PathType Leaf) {
            Remove-Item -LiteralPath $checkScript -Force
        }
    }
}

function Assert-File {
    param([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)][string]$Description)
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw "Не найден ${Description}: $Path"
    }
}

try {
    New-Item -ItemType Directory -Force -Path $logRoot | Out-Null
    Start-Transcript -LiteralPath $logFile -Force | Out-Null
    $transcriptStarted = $true

    Push-Location $repoRoot
    $locationPushed = $true

    Write-Host "Aucdtect Wrapper $appVersion — автоматическая сборка portable-релиза" -ForegroundColor Green
    Write-Host "Исходная папка: $repoRoot"
    Write-Host "Папка результата: $releaseRoot"
    Write-Host 'Bootloader: штатный предварительно собранный Bootloader из официального PyInstaller wheel.'

    if ($env:OS -ne 'Windows_NT') {
        throw 'Этот сценарий предназначен для Windows.'
    }

    Write-Step '1/8 — Проверка внешних программ'
    $toolManifest = Join-Path $toolsDir 'TOOLS_SHA256.txt'
    Assert-File -Path $toolManifest -Description 'tools\TOOLS_SHA256.txt'
    $toolManifestLines = Get-Content -LiteralPath $toolManifest
    foreach ($tool in @('ffmpeg.exe', 'ffprobe.exe', 'auCDtect.exe', 'Takc.exe')) {
        $toolPath = Join-Path $toolsDir $tool
        Assert-File -Path $toolPath -Description $tool
        $manifestLine = $toolManifestLines | Where-Object { $_ -match "^[0-9a-fA-F]{64}\s+$tool\s+\(" } | Select-Object -First 1
        if (-not $manifestLine) {
            throw "В tools\TOOLS_SHA256.txt нет записи SHA-256 для $tool."
        }
        $expectedHash = ($manifestLine -split '\s+', 2)[0].ToLowerInvariant()
        $actualHash = (Get-FileHash -LiteralPath $toolPath -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actualHash -ne $expectedHash) {
            throw "SHA-256 не совпадает для $tool. Ожидалось $expectedHash, получено $actualHash. Файл повреждён или заменён."
        }
        Write-Host "SHA-256 OK: $tool ($actualHash)" -ForegroundColor Green
    }
    $env:PATH = "$toolsDir;$env:PATH"
    Write-Host 'Внешние программы найдены и прошли проверку SHA-256.'
    $releaseMaterials = Assert-ReleaseMaterials -RepoRoot $repoRoot -ToolsDir $toolsDir -ToolManifestPath $toolManifest
    Write-Step 'Дополнительная проверка FFmpeg для расширенной MD5-проверки FLAC'
    & (Join-Path $PSScriptRoot 'Check-FfmpegMd5Support.ps1') -FfmpegPath (Join-Path $toolsDir 'ffmpeg.exe')

    Write-Step '2/8 — Проверка Python 3.13 x64 и создание окружения'
    $pyLauncher = Get-Command 'py.exe' -ErrorAction SilentlyContinue
    if (-not $pyLauncher) {
        throw 'Не найден Python Launcher (py.exe). Установи Python 3.13 x64 с включённым Python Launcher.'
    }
    if (-not (Test-Path -LiteralPath $pythonExe -PathType Leaf)) {
        Invoke-Checked -FilePath $pyLauncher.Source -Arguments @('-3.13', '-m', 'venv', '.venv_final') -Step 'Создание Python venv'
    }
    Assert-File -Path $pythonExe -Description 'Python из .venv_final'
    $pythonArchitectureCheck = @(
        'import struct',
        'import sys',
        'print(sys.version)',
        'print("Architecture:", struct.calcsize("P") * 8, "bit")',
        'assert sys.version_info[:2] == (3, 13), "Python 3.13 is required"',
        'assert struct.calcsize("P") == 8, "64-bit Python is required"'
    )
    Invoke-PythonCode -Lines $pythonArchitectureCheck -Step 'Проверка Python 3.13 x64'

    Write-Step '3/8 — Установка зависимостей'
    Invoke-Checked -FilePath $pythonExe -Arguments @('-m', 'pip', 'install', '--upgrade', 'pip', 'setuptools', 'wheel') -Step 'Обновление pip'
    Invoke-Checked -FilePath $pythonExe -Arguments @('-m', 'pip', 'uninstall', '-y', 'pyinstaller') -Step 'Удаление возможного пользовательского PyInstaller Bootloader'
    Invoke-Checked -FilePath $pythonExe -Arguments @('-m', 'pip', 'install', '--only-binary=:all:', '-r', 'requirements-build.txt') -Step 'Установка Python-зависимостей и официального PyInstaller wheel'
    Invoke-Checked -FilePath $pythonExe -Arguments @('-m', 'pip', 'check') -Step 'Проверка Python-зависимостей'
    $pythonDependencyCheck = @(
        'import numpy',
        'import soundfile',
        'import matplotlib',
        'import wcwidth',
        'import PyInstaller',
        'from PIL import Image',
        'import oxipng',
        'from pathlib import Path',
        'bootloader = Path(PyInstaller.__file__).parent / "bootloader" / "Windows-64bit-intel" / "run.exe"',
        'print("PyInstaller", PyInstaller.__version__)',
        'print("Standard bootloader:", bootloader)',
        'assert bootloader.is_file(), "The standard x64 PyInstaller bootloader is missing"',
        'print("Dependencies OK; wcwidth", wcwidth.__version__)'
    )
    Invoke-PythonCode -Lines $pythonDependencyCheck -Step 'Проверка библиотек и стандартного Bootloader'
    Invoke-Checked -FilePath $pythonExe -Arguments @('AW.py', '--png-encoder-info') -Step 'Проверка PNG encoder'
    Invoke-Checked -FilePath $pythonExe -Arguments @('AW.py', '--text-width-info') -Step 'Проверка Unicode width'

    Write-Step '4/8 — Проверка исходников и сборка WPF-лаунчера'
    & (Join-Path $repoRoot 'scripts\Check-LauncherSource.ps1')

    $dotnet = Get-Command 'dotnet.exe' -ErrorAction SilentlyContinue
    if (-not $dotnet) { $dotnet = Get-Command 'dotnet' -ErrorAction SilentlyContinue }
    if (-not $dotnet) {
        throw 'Не найден .NET SDK (dotnet.exe). В Visual Studio Installer установи .NET desktop build tools и .NET Framework 4.7.2 Targeting Pack.'
    }
    $targetingPack = 'C:\Program Files (x86)\Reference Assemblies\Microsoft\Framework\.NETFramework\v4.7.2'
    if (-not (Test-Path -LiteralPath $targetingPack -PathType Container)) {
        throw 'Не найден .NET Framework 4.7.2 Targeting Pack. Добавь его через Visual Studio Installer → Individual components.'
    }
    Push-Location (Join-Path $repoRoot 'AWLauncher')
    try {
        Invoke-Checked -FilePath $dotnet.Source -Arguments @('build', 'AWLauncher.csproj', '-c', 'Release', '-t:Rebuild', '--nologo') -Step 'Сборка AWLauncher.exe'
    }
    finally {
        Pop-Location
    }
    Assert-File -Path $launcherExe -Description 'собранный AWLauncher.exe'

    Write-Step '5/8 — Регрессионные тесты Python'
    $compilePython = "import pathlib, py_compile; [py_compile.compile(str(p), doraise=True) for p in [pathlib.Path('AW.py'), *pathlib.Path('.').glob('aw_*.py'), *pathlib.Path('tests').glob('*.py')]]"
    Invoke-Checked -FilePath $pythonExe -Arguments @('-c', $compilePython) -Step 'Синтаксическая проверка Python-модулей и тестов'
    $tests = @(Get-ChildItem -LiteralPath (Join-Path $repoRoot 'tests') -Filter 'test_*.py' -File | Sort-Object Name)
    if ($tests.Count -eq 0) {
        throw 'Не найдены тесты tests\test_*.py.'
    }
    foreach ($test in $tests) {
        $relative = "tests\$($test.Name)"
        Invoke-Checked -FilePath $pythonExe -Arguments @($relative) -Step "Тест $relative"
    }

    Write-Step '6/8 — Сборка AW.exe через PyInstaller onedir'
    foreach ($path in @($buildRoot, $distRoot, $specRoot)) {
        if (Test-Path -LiteralPath $path) {
            Remove-Item -LiteralPath $path -Recurse -Force
        }
    }

    $buildMeta = Join-Path $repoRoot '.build-meta'
    New-Item -ItemType Directory -Force -Path $buildMeta | Out-Null
    $versionFile = Join-Path $buildMeta 'version_file.txt'
    $versionInfo = @(
        "VSVersionInfo(",
        "  ffi=FixedFileInfo(",
        "    filevers=($fileVersionTuple),",
        "    prodvers=($fileVersionTuple),",
        "    mask=0x3f,",
        "    flags=0x0,",
        "    OS=0x40004,",
        "    fileType=0x1,",
        "    subtype=0x0,",
        "    date=(0, 0)",
        "  ),",
        "  kids=[",
        "    StringFileInfo([",
        "      StringTable(",
        "        '040904B0',",
        "        [StringStruct('CompanyName', 'Aucdtect Wrapper'),",
        "         StringStruct('FileDescription', 'Aucdtect Wrapper'),",
        "         StringStruct('FileVersion', '$appVersion.0'),",
        "         StringStruct('InternalName', 'AW'),",
        "         StringStruct('OriginalFilename', 'AW.exe'),",
        "         StringStruct('ProductName', 'Aucdtect Wrapper'),",
        "         StringStruct('ProductVersion', '$appVersion.0')])",
        "    ]),",
        "    VarFileInfo([VarStruct('Translation', [1033, 1200])])",
        "  ]",
        ")"
    )
    Set-Content -LiteralPath $versionFile -Value $versionInfo -Encoding ascii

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
    Invoke-Checked -FilePath $pythonExe -Arguments $pyInstallerArgs -Step 'Сборка AW.exe'

    $builtAw = Join-Path $distRoot 'AW\AW.exe'
    $builtRuntime = Join-Path $distRoot 'AW\runtime'
    Assert-File -Path $builtAw -Description 'dist_onedir\AW\AW.exe'
    if (-not (Test-Path -LiteralPath $builtRuntime -PathType Container)) {
        throw "PyInstaller не создал папку runtime: $builtRuntime"
    }
    if (Test-Path -LiteralPath (Join-Path $distRoot 'AW\_internal')) {
        throw 'Обнаружена папка _internal вместо ожидаемой runtime. Проверь версию PyInstaller.'
    }
    Invoke-Checked -FilePath $builtAw -Arguments @('--png-encoder-info') -Step 'Проверка PNG encoder внутри AW.exe'
    Invoke-Checked -FilePath $builtAw -Arguments @('--text-width-info') -Step 'Проверка Unicode width внутри AW.exe'

    Write-Step '7/8 — Формирование portable-папки'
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

    $version = (& $pythonExe -c 'import sys; print(sys.version.split()[0])').Trim()
    $pyInstallerVersion = (& $pythonExe -c 'import PyInstaller; print(PyInstaller.__version__)').Trim()
    $dotnetSdks = (& $dotnet.Source --list-sdks 2>&1 | Out-String).Trim()
    $buildInfo = @(
        "Aucdtect Wrapper $appVersion",
        "Build date: $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss zzz')",
        "Python: $version (x64)",
        "PyInstaller: $pyInstallerVersion (official wheel; standard prebuilt bootloader)",
        'AW package: PyInstaller onedir; runtime folder',
        'Launcher: .NET Framework 4.7.2 / WPF',
        "dotnet SDKs: $($dotnetSdks -replace "`r?`n", '; ')",
        '',
        'External tools were supplied locally and copied from tools\:',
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

    Write-Step '8/8 — Итог'
    Write-Host 'Сборка завершена.' -ForegroundColor Green
    Write-Host "Portable-папка: $releaseRoot" -ForegroundColor Green
    Write-Host "Запуск: $(Join-Path $releaseRoot 'AWLauncher.exe')"
    Write-Host "SHA-256: $(Join-Path $releaseRoot 'SHA256SUMS.txt')"
    Write-Host "GitHub Release ZIP: $portableZip" -ForegroundColor Green
    Write-Host "ZIP SHA-256: $portableZipHash"
    Write-Host "Журнал: $logFile"
    $elapsed = (Get-Date) - $startedAt
    Write-Host ("Время выполнения: {0:hh\:mm\:ss}" -f $elapsed)
}
catch {
    Write-Host "`nСБОРКА ОСТАНОВЛЕНА: $($_.Exception.Message)" -ForegroundColor Red
    if ($logFile) { Write-Host "Журнал: $logFile" -ForegroundColor Yellow }
    exit 1
}
finally {
    $env:PATH = $originalPath
    if ($locationPushed) { Pop-Location -ErrorAction SilentlyContinue }
    if ($transcriptStarted) {
        Stop-Transcript | Out-Null
    }
}
