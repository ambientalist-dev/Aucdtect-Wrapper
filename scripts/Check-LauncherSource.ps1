$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$launcherDir = Join-Path $repoRoot 'AWLauncher'

$requiredFiles = @(
    'AWLauncher.csproj',
    'AwWarmPool.cs',
    'SpectrumCsv.cs',
    'FrequencyAnalysisWindow.cs',
    'LauncherShared.cs',
    'MainWindow.Core.cs',
    'MainWindow.Dialogs.cs',
    'MainWindow.IntegrityCheck.cs',
    'MainWindow.Localization.cs',
    'MainWindow.Navigation.cs',
    'MainWindow.ProcessManagement.cs',
    'MainWindow.Settings.cs',
    'MainWindow.UiBuilder.cs',
    'MainWindow.cs',
    'NativeFolderBrowserDialog.cs',
    'SpectrogramPreviewWindow.cs',
    'SpectrumDisplay.cs',
    'TrackNavigation.cs',
    'Launcher.ico'
)

$missingFiles = @()
foreach ($name in $requiredFiles) {
    if (-not (Test-Path -LiteralPath (Join-Path $launcherDir $name) -PathType Leaf)) {
        $missingFiles += $name
    }
}

if ($missingFiles.Count -gt 0) {
    throw ("Launcher source is incomplete. Missing files: " + ($missingFiles -join ', '))
}

$sharedPath = Join-Path $launcherDir 'LauncherShared.cs'
$sharedText = Get-Content -LiteralPath $sharedPath -Raw
$requiredTypes = @(
    'UiMotion',
    'Theme',
    'TrackViewModel',
    'ReportEntry',
    'PreviewZoom',
    'PreviewWindowToolbar',
    'PngEncodingBackend',
    'PreviewAudioDropTarget',
    'PreviewWindowChrome',
    'FrequencyGuideRules',
    'FrequencySpectrumData',
    'FrequencyCursorReadout',
    'FrequencySpectrumPlot',
    'App'
)

$missingTypes = @()
foreach ($name in $requiredTypes) {
    $escaped = [regex]::Escape($name)
    $pattern = "(?m)^\s*(?:(?:public|internal|private|protected)\s+)?(?:(?:static|sealed|abstract|partial)\s+)*class\s+$escaped\b"
    if (-not [regex]::IsMatch($sharedText, $pattern)) {
        $missingTypes += $name
    }
}

if ($missingTypes.Count -gt 0) {
    throw ("LauncherShared.cs is incomplete. Missing declarations: " + ($missingTypes -join ', '))
}

$corePath = Join-Path $launcherDir 'MainWindow.Core.cs'
$coreText = Get-Content -LiteralPath $corePath -Raw
$requiredCoreMethods = @(
    'MainWindow_DragEnter', 'MainWindow_DragLeave', 'MainWindow_Drop',
    'AddFolder', 'SelectAudioFiles', 'AddFiles', 'UpdateToolbarState',
    'MainWindow_PreviewKeyDown', 'SetBrushColor', 'SetOpacity', 'SetRunGlyph',
    'RestoreRunIdleLayout', 'SetRunCircle', 'UpdateRunButton',
    'StartAnalysisClick', 'HoldInputs', 'BuildQueuePreview',
    'CreateToolhelp32Snapshot', 'Process32FirstW', 'Process32NextW', 'CloseHandle',
    'FindSameExeChildren', 'TaskKillTree', 'KillProcessTree', 'StopPreviewProcess',
    'GetShortPathNameW', 'GetLongPathNameW', 'ToLongPathIfPossible', 'IsAsciiPath',
    'ToExtendedWindowsPath', 'HasAsciiShortPath', 'TryNormalizeAndValidateTempDirectory',
    'TryResolveTempDirectory', 'GetEffectiveTempDirectory', 'TryEncodeFrequencyAnalysisPng',
    'ApplyTempDirectoryEnvironment', 'StopProcess', 'DeleteTempWavs', 'DeleteStaleTempWavs',
    'StopRun', 'ClearResults', 'SaveLog', 'SetInputs', 'FolderDisplayName', 'UpdateWindowTitle',
    'ScheduleWarmHelpers', 'EnsureWarmHelpers', 'MainWindow_Closing', 'ScheduleCloseAfterStop',
    'HandleProtocolLine', 'BuildResultDisplayText', 'FindTrack', 'StatSegment', 'AddStatRuns',
    'UpdateStats', 'HandleReportLine', 'RegisterReport', 'UpdateSpectroHighlightExtent',
    'UpdateSpectroCounterHighlight', 'SetSpectroPressFeedback', 'SetChinVisibility',
    'SetSpectroCounterVisibility', 'UpdateSpectroCountDisplay', 'FindSpectroFolders',
    'OpenFolder', 'ShowSpectrograms', 'GetRecentStderr', 'TryFinish', 'FinishProcess',
    'OpenReport_Click', 'UpdateEntryFromRun', 'SyncReportEntries', 'ChooseReport', 'OpenReportFile'
)
$missingCoreMethods = @()
foreach ($name in $requiredCoreMethods) {
    $escaped = [regex]::Escape($name)
    if (-not [regex]::IsMatch($coreText, "(?m)^\s*(?:(?:private|internal|public|protected)\s+)[^;{}]*\b$escaped\s*\(")) {
        $missingCoreMethods += $name
    }
}
if ($missingCoreMethods.Count -gt 0) {
    throw ("MainWindow.Core.cs is incomplete. Missing methods: " + ($missingCoreMethods -join ', '))
}

$requiredCoreMembers = @(
    'PROCESSENTRY32', 'RunButtonAnimates', 'TH32CS_SNAPPROCESS',
    '_warmTempSource', '_warmTempOverride', 'ResultFieldWidth', 'StatGap',
    'StatCountWidth', 'chinAnimationSuppressed', 'SpectroFolderName'
)
$missingCoreMembers = @()
foreach ($name in $requiredCoreMembers) {
    $escaped = [regex]::Escape($name)
    if (-not [regex]::IsMatch($coreText, "\b$escaped\b")) { $missingCoreMembers += $name }
}
if ($missingCoreMembers.Count -gt 0) {
    throw ("MainWindow.Core.cs is incomplete. Missing members: " + ($missingCoreMembers -join ', '))
}

# These declarations were missing from an earlier split-source patch even though
# their identifiers appeared in method bodies. Check the declarations themselves.
$requiredCoreDeclarations = [ordered]@{
    'StatSeg nested structure' = '(?m)^\s*private\s+struct\s+StatSeg\b'
    'SpectroExportedRe field' = '(?m)^\s*private\s+static\s+readonly\s+Regex\s+SpectroExportedRe\b'
}
$missingCoreDeclarations = @()
foreach ($entry in $requiredCoreDeclarations.GetEnumerator()) {
    if (-not [regex]::IsMatch($coreText, $entry.Value)) {
        $missingCoreDeclarations += $entry.Key
    }
}
if ($missingCoreDeclarations.Count -gt 0) {
    throw ("MainWindow.Core.cs is missing declarations: " + ($missingCoreDeclarations -join ', '))
}

$requiredCoreUsings = @(
    'using System.Text.RegularExpressions;',
    'using System.Windows.Markup;'
)
$missingCoreUsings = @()
foreach ($name in $requiredCoreUsings) {
    if ($coreText -notmatch [regex]::Escape($name)) {
        $missingCoreUsings += $name
    }
}
if ($missingCoreUsings.Count -gt 0) {
    throw ("MainWindow.Core.cs is missing using directives: " + ($missingCoreUsings -join ', '))
}

$projectText = Get-Content -LiteralPath (Join-Path $launcherDir 'AWLauncher.csproj') -Raw
if ($projectText -notmatch '<TargetFramework>net472</TargetFramework>') {
    throw 'AWLauncher.csproj does not target .NET Framework 4.7.2 (net472).'
}
if ($projectText -notmatch '<UseWPF>true</UseWPF>') {
    throw 'AWLauncher.csproj does not enable WPF.'
}

# Keep the preview command and its window title on the same singular localized key.
$localizationText = Get-Content -LiteralPath (Join-Path $launcherDir 'MainWindow.Localization.cs') -Raw
$uiText = Get-Content -LiteralPath (Join-Path $launcherDir 'MainWindow.UiBuilder.cs') -Raw
$mainWindowText = Get-Content -LiteralPath (Join-Path $launcherDir 'MainWindow.cs') -Raw
$previewText = Get-Content -LiteralPath (Join-Path $launcherDir 'SpectrogramPreviewWindow.cs') -Raw
if ($localizationText -notmatch '(?m)^\s*"View spectrogram"\s*,') {
    throw 'The singular View spectrogram localization key is missing.'
}
if ($localizationText -match '(?m)^\s*"View spectrograms"\s*,') {
    throw 'The obsolete plural View spectrograms localization key remains.'
}
if ($uiText -match 'L\("View spectrograms"\)' -or $previewText -match 'windowTitle \?\? "View spectrograms"') {
    throw 'The preview command/window title still uses the plural label.'
}
if ($uiText -notmatch 'L\("View spectrogram"\)' -or $previewText -notmatch 'windowTitle \?\? "View spectrogram"') {
    throw 'The singular View spectrogram key is not used by both command and window.'
}

# The final-frame overlay must begin fading immediately after FRAME, not after FRAME_EDGE.
if ($previewText -notmatch 'private const int FinalCrossfadeMs = 180;' -or
    $previewText -notmatch 'new QuadraticEase\s*\{\s*EasingMode = EasingMode\.EaseOut\s*\}') {
    throw 'The final-frame crossfade duration or easing is not configured as expected.'
}
$holdFinalIndex = $previewText.IndexOf('HoldFinalCrossfade(previousLive);', [StringComparison]::Ordinal)
$startFinalIndex = $previewText.IndexOf('StartFinalCrossfade();', [StringComparison]::Ordinal)
$frameEdgeIndex = $previewText.IndexOf('private void ReadFrameEdge(', [StringComparison]::Ordinal)
if ($holdFinalIndex -lt 0 -or $startFinalIndex -le $holdFinalIndex -or
    $frameEdgeIndex -le $startFinalIndex) {
    throw 'The final-frame crossfade is not started immediately after the final FRAME.'
}
$nextMethodIndex = $previewText.IndexOf('private void ', $frameEdgeIndex + 1, [StringComparison]::Ordinal)
if ($nextMethodIndex -lt 0) { $nextMethodIndex = $previewText.Length }
$frameEdgeMethod = $previewText.Substring($frameEdgeIndex, $nextMethodIndex - $frameEdgeIndex)
if ($frameEdgeMethod -match 'StartFinalCrossfade\(\);') {
    throw 'FRAME_EDGE must not be responsible for starting the final-frame crossfade.'
}
if ($localizationText -notmatch '(?m)^\s*"Info"\s*,' -or $uiText -match 'L\("Open-source license"\)' -or $mainWindowText -match 'L\("Open-source license"\)') {
    throw 'The More-menu Info label is missing or the obsolete Open-source license label is still referenced.'
}

$requiredSettingsKeys = @(
    'Temp folder', 'Windows default', 'Change…', 'Reset'
)
foreach ($key in $requiredSettingsKeys) {
    $escaped = [regex]::Escape('"' + $key + '"')
    if (-not [regex]::IsMatch($localizationText, $escaped)) {
        throw ("Settings localization key is missing: " + $key)
    }
}
$settingsText = Get-Content -LiteralPath (Join-Path $launcherDir 'MainWindow.Settings.cs') -Raw
if ($settingsText -match 'tempDirectoryTextBox|takcTextBox|tempDirectoryBrowseButton|takcBrowseButton') {
    throw 'The settings dialog still contains the old editable path text boxes.'
}
if ($settingsText -match 'TakcLocator|takcPath|PickTakcFile|ChooseTakcFromPrompt|takcRow|takcChangeButton|takcResetButton|reportHint|foldersToolsHeader') {
    throw 'The settings dialog still contains a removed Takc selector.'
}
$analysisReportHeaderIndex = $settingsText.IndexOf('sectionHeader(L("Analysis and report"), 20)', [StringComparison]::Ordinal)
$tempDirectoryRowIndex = $settingsText.IndexOf('panel.Children.Add(tempDirectoryRow)', [StringComparison]::Ordinal)
if ($settingsText -match 'sectionHeader\(L\("Folders"\), 20\)' -or
    $analysisReportHeaderIndex -lt 0 -or $tempDirectoryRowIndex -le $analysisReportHeaderIndex) {
    throw 'The temporary-folder row must stay inside the Analysis and report section without a separate Folders heading.'
}
if ($localizationText -match '"Colours of the next HTML report\."|"optional, defaults are fine"|"Folders and tools"|"Not configured"|"Built-in"') {
    throw 'Obsolete settings hints or the old Folders and tools heading remain in the localization table.'
}
if ($settingsText -notmatch 'tempDirectoryResetButton\.Click' -or
    $settingsText -notmatch 'tempDirectoryChangeButton\.Click') {
    throw 'The temporary-folder row is missing its Change or Reset action.'
}
$warmPoolText = Get-Content -LiteralPath (Join-Path $launcherDir 'AwWarmPool.cs') -Raw
if ($warmPoolText -match 'TakcLocator|AW_TAKC_PATH|takcAtSpawn') {
    throw 'The warm pool still tracks the removed custom Takc path.'
}
$processText = Get-Content -LiteralPath (Join-Path $launcherDir 'MainWindow.ProcessManagement.cs') -Raw
if ($processText -match 'ChooseTakcFromPrompt') {
    throw 'The missing-Takc warning still offers a custom file picker.'
}

Write-Host ("Launcher source check passed: {0} required files, {1} shared types, {2} MainWindow core methods, {3} core declarations, {4} required imports, unified preview/Info labels and {5} settings keys found." -f $requiredFiles.Count, $requiredTypes.Count, $requiredCoreMethods.Count, $requiredCoreDeclarations.Count, $requiredCoreUsings.Count, $requiredSettingsKeys.Count) -ForegroundColor Green
