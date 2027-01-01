// SPDX-License-Identifier: GPL-3.0-or-later
// Aucdtect Wrapper launcher

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace AWLauncherWpf
{
    public partial class MainWindow : Window
    {
        // Warm Pool lifecycle log: keep a small rolling log instead of an unbounded timing-named file.
        private static readonly object WarmPoolLogLock = new object();
        private const long WarmPoolLogMaxBytes = 512L * 1024L;
        // Hidden ini key "WarmPoolLog=1" turns the Warm Pool lifecycle log on. Off by default: with the key
        // missing or 0, AWLauncher_warm.log is not created, opened or updated.
        private volatile bool warmPoolLog;

        // UI elements
        private ListView listView;
        private ContextMenu trackContextMenu;
        private MenuItem trackOpenMenuItem;
        private MenuItem trackInfoMenuItem;
        private MenuItem trackFrequencyAnalysisMenuItem;
        private MenuItem trackShowFolderMenuItem;
        private MenuItem trackPreviewSpectrogramMenuItem;
        private MenuItem trackCopyNamesMenuItem;
        private MenuItem trackCopyPathsMenuItem;
        private MenuItem trackRemoveMenuItem;
        private Separator trackContextFirstSeparator;
        private Separator trackContextSecondSeparator;
        private GridViewColumn indexColumn;
        private GridViewColumn fileNameColumn;
        private GridViewColumn resultColumn;

        // GridViewColumn has no MinWidth; enforced in EnforceMinWidth below.
        private const double IndexColumnMinWidth = 34;
        // The Result column can be dragged right until the widest verdict still clears the overlay scrollbar.
        private const double ResultCellLeftInset = 8;  // cell content starts a little right of the column edge
        private const double ResultScrollbarGap = 6;   // breathing room between the verdict text and the scrollbar
        private const double ResultWarningSlotWidth = 14;
        private const double ResultWarningSlotGap = 4;
        private static readonly string[] ResultSampleTexts = { "100% CDDA", "100% MPEG", "100% UNKNOWN", "UNKNOWN", "ERROR" };
        private double resultMinWidthCache;
        private double resultMinWidthCacheFontSize = -1;
        private string resultMinWidthCacheLanguage;

        private double ResultColumnMinWidth
        {
            get
            {
                if (resultMinWidthCache > 0 && resultMinWidthCacheFontSize == uiFontSize &&
                    resultMinWidthCacheLanguage == uiLanguage)
                    return resultMinWidthCache;

                var face = new Typeface(new FontFamily("Consolas"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
                double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
                double widest = 0;
                // The localized "Queued" text lives in the same cell (e.g. "In Warteschlange"),
                // so it must fit too; measure it with the widest weight like the verdicts.
                var samples = new List<string>(ResultSampleTexts);
                samples.Add(L("Queued"));
                foreach (string sample in samples)
                {
                    var text = new FormattedText(sample, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                                                 face, uiFontSize, Brushes.Black, dpi);
                    widest = Math.Max(widest, text.WidthIncludingTrailingWhitespace);
                }

                // left inset + verdict text + warning slot/gap + scrollbar clearance + 1 px border
                resultMinWidthCache = Math.Ceiling(ResultCellLeftInset + widest + ResultWarningSlotWidth + ResultWarningSlotGap
                    + ResultScrollbarGap + ScrollbarWidth + 1);
                resultMinWidthCacheFontSize = uiFontSize;
                resultMinWidthCacheLanguage = uiLanguage;
                return resultMinWidthCache;
            }
        }
        private const double FileNameColumnMinWidth = 150;

        // Width of the custom scrollbar (used by its style only).
        private const double ScrollbarWidth = 10;
        private ObservableCollection<TrackViewModel> tracks = new ObservableCollection<TrackViewModel>();
        private QueueRemovalUndoSnapshot lastQueueRemovalUndo;

        private Button addBtn;          // "Add" drop-down: Folder... / Files...
        private Button startBtn;        // one button: "Start analysis" while idle, "Stop" while AW.exe runs (see UpdateRunButton)
        private Button clearIconBtn;    // bare icon buttons next to the More menu (clear list, save log)
        private Button saveIconBtn;
        private StackPanel toolbarRightGroup;
        private const double ToolbarIconButtonWidth = 35;
        // Start the analysis as soon as a folder or files are added (settings dialog, ini key "AutoStart");
        // when off, the added inputs wait for the Start analysis button.
        private bool autoStart = false;
        // Extra lossless PNG optimization with oxipng (settings dialog, ini key "OptimizePng"). Off by default:
        // AW.exe then writes PNGs with Pillow only. On: AW.exe is started with --optimize-png (also for Save PNG).
        private bool optimizePng = false;
        // The Warm Pool (AwWarmPool) is always on: it keeps one idle, pre-imported AW.exe per window type so the
        // Real-Time and Frequency windows and Save PNG start sooner. It has no setting; it manages its own memory
        // use and switches itself off for the session if its workers repeatedly fail to start.
        private bool warmStartupReady;
        private Button openReportBtn;
        private ComboBox modeCombo;
        // Checkbox style shared by the remaining launcher settings.
        private Style dialogCheckBoxStyle;
        // Start / Stop button parts. The brushes are private, unfrozen SolidColorBrush instances so their
        // colour can be animated. While AW.exe runs the wide button shrinks into a circle that holds only
        // the stop glyph, with a red border and a red glyph.
        private enum RunLook { Unset, Neutral, Primary, Danger }
        private RunLook runLook = RunLook.Unset;
        private bool runShowsStop;
        private bool runStoppingShown;
        private SolidColorBrush runBgBrush, runBorderBrush, runFgBrush;
        private System.Windows.Shapes.Path runPlayIcon;
        private TextBlock runStartLabel;
        private Border runStopIcon;
        private Grid runIconBox, runLabelBox;
        private double runIconGap = 8; // idle gap between the play/stop icon box and the label
        private double runIdleMinWidth;          // MinWidth of the wide (idle) button
        private double runIdleWidth, runLabelWidth; // measured once, before the first shrink

        // Corner radius of the Start/Stop button (4 = normal, kept at 4 for the square Stop button). A real property so a DoubleAnimation
        // can drive it; the callback pushes the value into the template's borders.
        private static readonly DependencyProperty RunCornerProperty = DependencyProperty.RegisterAttached(
            "RunCorner", typeof(double), typeof(MainWindow), new PropertyMetadata(4.0, OnRunCornerChanged));

        private static void OnRunCornerChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            var button = d as Button;
            if (button == null || button.Template == null) return;
            var radius = new CornerRadius((double)e.NewValue);
            foreach (string name in new[] { "Bd", "Ov", "PressOv" })
            {
                var border = button.Template.FindName(name, button) as Border;
                if (border != null) border.CornerRadius = radius;
            }
        }
        private Style dialogButtonStyle;
        private Style dialogPrimaryButtonStyle;
        private Style dialogFocusStyle;
        private Run timeRun = new Run("00:00");
        private Border timeBox;
        private Border reportDropSurface;
        // True after Tab navigation until the next mouse click: a focus frame may be on screen.
        private bool keyboardFocusShown;
        private System.Windows.Shapes.Path timeIcon;
        private Border timeDivider;
        private ColumnDefinition timeDividerColumn;
        private TextBlock timeValue;
        private bool reportVerificationInProgress;
        // Counters only (no elapsed time): this is what "Save log" writes to the .txt file.
        private string statsPlain = "";
        private bool showTime = false;
        private readonly Stopwatch runWatch = new Stopwatch();
        private System.Windows.Threading.DispatcherTimer runTimer;

        // Run mode passed to AW.exe (--spectro-all / --spectro-only / --aucdtect-only / --no-files); exactly one is active.
        private enum RunMode { Normal = 0, SpectroAll = 1, SpectroOnly = 2, NoFiles = 3, AuCDtectOnly = 4 }

        // Mode of the run in progress or just finished (the selector can change afterwards).
        private RunMode lastRunMode = RunMode.Normal;

        private RunMode CurrentMode =>
            modeCombo != null && modeCombo.SelectedIndex >= 0
                ? (RunMode)modeCombo.SelectedIndex
                : RunMode.Normal;

        // Set when Stop was pressed, so the killed AW.exe's exit code isn't reported as an error.
        private bool stopRequested = false;
        private TextBlock dropHint;
        // Ring spinner shown in the empty list while AW.exe is still starting (instead of a text hint).
        private Grid busySpinner;
        private RotateTransform busySpinnerRotate;
        private TextBlock statsText;
        private TextBlock spectroCountText;   // original compact "● PNG N" status segment
        private Border spectroBox;            // fixed clickable area; its highlight moves independently
        private Border spectroHighlight;      // visual selection surface only (never moves the text)
        private ScaleTransform spectroAppearScale;
        private ScaleTransform spectroHighlightScale;
        private TranslateTransform spectroPressOffset;
        private Grid spectroVisual;
        private int spectroDisplayedCount;
        private SolidColorBrush spectroBackgroundBrush;
        private bool spectroPointerOver;
        private bool spectroPointerPressed;
        private Popup addMenuPopup;              // Add menu; also used to avoid intercepting shortcuts while it is open
        private Popup spectroPopup;             // folder chooser when the spectrograms went to several folders
        private StackPanel spectroRows;
        private Action<string, string, Action> addSpectroItem;
        private Action toggleSpectroMenu;
        private DateTime runStartedAt = DateTime.MinValue; // only PNGs written since then count as "this run"
        private Grid rootGrid;
        private Border dropOverlay;

        // Selected launcher language (en, de, es, fr, it, pl, pt, ru, uk, ja, zh); persisted in AWLauncher.ini.
        private string uiLanguage = "en";
        // Language chosen in Settings but not applied yet: written to the ini, used only after a restart.
        private string pendingUiLanguage = null;

        // Title for the window caption and message boxes (the caption also gets the album folder).
        private const string AppTitle = "Aucdtect Wrapper";

        // Same list as SUPPORTED_EXT in AW.py.
        private static readonly HashSet<string> SupportedExt = new HashSet<string>(
            new[] { ".flac", ".wav", ".wave", ".m4a", ".mp3", ".aac", ".ogg", ".opus", ".alac",
                    ".ape", ".aiff", ".aif", ".wv", ".tta", ".tak", ".mp4", ".mpg", ".wma", ".dsf", ".dff",
                    ".mka", ".mkv", ".ac3", ".eac3", ".ec3", ".dts", ".dtshd", ".thd", ".truehd", ".mlp",
                    ".shn", ".mpc", ".mp1", ".mp2", ".w64", ".caf", ".avi", ".latm", ".loas",
                    ".vob", ".m2ts", ".mts", ".ts" },
            StringComparer.OrdinalIgnoreCase);

        // State
        private List<string> inputPaths = new List<string>();
        // Folders that hold the tracks (reports are looked up here).
        private List<string> rootFolders = new List<string>();

        private double? savedLeft;
        private double? savedTop;
        private double? savedWidth;
        private double? savedHeight;
        // Column widths restored from / saved to the ini (the File column takes the rest).
        private double? savedIndexColWidth;
        private double? savedResultColWidth;
        // True while widths change from code, so drag-resize does not react to itself.
        private bool adjustingColumns;
        private readonly Dictionary<GridViewColumn, double> lastColumnWidth =
            new Dictionary<GridViewColumn, double>();
        private const double MinVisibleMargin = 80;
        // Reports written during the run: one per analyzed folder, in the order AW.exe finished them.
        private readonly List<string> reportPaths = new List<string>();
        // "Exported: N" read from each report (only where that line was found).
        private readonly Dictionary<string, int> reportSpectroCounts =
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        // True once AW.exe sends @TRACK_REPORT lines (full paths); the older "saved to: name" line is then ignored.
        private volatile bool reportProtocolSeen = false;
        // Separator lines between track rows (settings dialog, ini key "RowSeparators").
        private bool showRowSeparators = true;
        // Hover hints on/off (settings dialog, ini key "ShowTooltips").
        private bool showTooltips = true;
        // Spectrogram window "Remember" toggle and the choices it keeps (ini keys "SpectroRemember",
        // "SpectroGuides", "SpectroAverage").
        private bool spectroRemember;
        private bool spectroGuides;
        private bool spectroAverage;
        // True while a dropped folder is scanned or its warning is shown, so a second drop is ignored.
        private bool preparingInputs = false;
        // Slim scrollbar style, shared with the report chooser dialog.
        private Style themedScrollBarStyle;
        private readonly Dictionary<int, TrackViewModel> trackLookup = new Dictionary<int, TrackViewModel>();
        // Taskbar progress: sum of every track's percent over expectedTotalTracks * 100.
        private int progressSum = 0;
        private int expectedTotalTracks = 0;
        private int lastTaskbarPermille = -1;
        // Every file AW.exe is going to analyze, in its index order (index N is plannedFiles[N - 1]).
        private List<string> plannedFiles = new List<string>();
        private List<FolderRun> folderRuns = new List<FolderRun>();
        private string pathsFileTemp = null;
        // The command line is limited to about 32,000 characters; longer folder lists go through a text file.
        private const int MaxInputArgsLength = 24000;
        // Search limits when a dropped folder holds only other folders.
        private const int ScanMaxDepth = 8;
        private const int ScanMaxFolders = 5000;
        private int spectroSavedCount = 0;
        private int spectroLiveCount = 0;            // PNGs written so far, from the @TRACK_SPECTRO lines
        private bool spectroCountFromReport = false; // true once the report's "Exported: N" replaces the live count
        private bool isRunning = false;
        // At most one TAK decoder notice per batch run or Preview file session.
        private int takcRequiredWarningShown;
        // Optional cap on worker threads from "MaxJobs=" in the ini (0 = not set); no UI for it.
        private int maxJobsOverride = 0;
        // User-selectable launcher typography. WPF sizes are device-independent pixels (1/96 inch):
        // the default 13 is about 9.75 pt, i.e. the original appearance.
        private string uiFontFamily = "Segoe UI";
        private double uiFontSize = 13;
        // Semi-bold launcher text (settings dialog, ini key "FontBold"). Buttons and column headers keep their own weights.
        private bool uiFontBold = false;
        private const string HeaderFontSizeResourceKey = "LauncherHeaderFontSize";
        // Only fonts that are really installed are offered.
        private static readonly string[] UiFontFamilies = BuildUiFontFamilies();

        private static string[] BuildUiFontFamilies()
        {
            string[] wanted = { "Segoe UI", "Calibri", "Arial", "Comic Sans MS", "Tahoma", "Verdana" };
            var installed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (FontFamily family in Fonts.SystemFontFamilies)
                    installed.Add(family.Source);
            }
            catch { }
            return wanted.Where(n => n == "Segoe UI" || installed.Contains(n)).ToArray();
        }
        private string currentTheme = "Dark";
        // Colour theme of the HTML report written by AW.exe: "Dark" (default) or "Light"; ini key "ReportTheme".
        private string reportTheme = "Dark";
        private bool loadingSettings = false;
        // Report format written by AW.exe: "Html" (default) or "Txt" (ini key "LogFormat").
        private string logFormat = "Html";
        // Where the "+ Add" pickers last picked from (ini key "LastAddPath").
        private string lastAddPath = "";
        private DockPanel topBarPanel;
        private Process currentProcess = null;
        private SpectrogramPreviewWindow activeSpectrogramPreview;
        private FrequencyAnalysisWindow activeFrequencyAnalysisWindow;

        private bool stdoutClosed;
        private bool stderrClosed;
        private bool processExited;
        private bool finishHandled;
        private int pendingExitCode;
        private readonly object finishLock = new object();

        // Prefer the portable INI. AppData is used only when the executable directory is not writable.
        private readonly string portableSettingsFile =
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "AWLauncher.ini");
        private readonly string appDataSettingsDirectory =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Aucdtect Wrapper");
        private readonly string appDataSettingsFile =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Aucdtect Wrapper", "AWLauncher.ini");
        private readonly string appDataSettingsMarker =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Aucdtect Wrapper", "UseAppData");
        private string settingsFile;
        private bool settingsSaveWarningShown;
        // Empty means the Windows default TEMP/TMP. A custom path is applied only
        // to AW.exe and its child processes, not to the launcher process itself.
        private string tempDirectoryOverride = "";

        // Shutdown is deferred until AW.exe and its output streams have fully finished.
        private bool closePromptOpen;
        private bool closeAfterStop;
        private bool allowClose;
        private Task stopTask;

        // Keep only the latest stderr lines; the stream callback runs on a background thread.
        private readonly object stderrBufferLock = new object();
        private readonly Queue<string> stderrBuffer = new Queue<string>();
        private const int MaxStderrLines = 20;
        private const int MaxStderrLineLength = 1200;
        private const int MaxStderrDisplayChars = 6000;

        private static readonly Regex ProtocolRe = new Regex(
            @"^@TRACK_(START|PROGRESS|DONE|SPECTRO|REPORT|WARN|VERIFIED)\|(.+)$",
            RegexOptions.Compiled);

        private static readonly Regex TxtReportHashRe = new Regex(
            @"(?m)^— / ([0-9A-F]{64})\r?$", RegexOptions.Compiled);
        private static readonly Regex HtmlReportCanonicalRe = new Regex(
            @"----- BEGIN CANONICAL LOG \(BASE64\) -----\s*(.*?)\s*----- END CANONICAL LOG \(BASE64\) -----",
            RegexOptions.Singleline | RegexOptions.Compiled);
        // The HTML hash footer is validated as a complete block, not as a 64-character prefix.
        // This rejects any text appended to the hash line or to the footer inside the report container.
        private static readonly Regex HtmlReportHashBlockRe = new Regex(
            @"<pre class=""log-hash"">(?<content>[^<]*)</pre>(?<trailing>[^<]*)</div>",
            RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex HtmlReportHashLineRe = new Regex(
            @"^— / (?<hash>[0-9A-F]{64})$", RegexOptions.Compiled);
        private static readonly Regex HtmlReportTrackTableRe = new Regex(
            @"<table\b[^>]*class=['""]track-table['""][^>]*>(.*?)</table>",
            RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex HtmlReportTitleRe = new Regex(
            @"<title>(?<content>.*?)</title>", RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex HtmlReportIntroRe = new Regex(
            @"<pre class=""log-intro"">(?<content>.*?)</pre>", RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex HtmlReportMetaTableRe = new Regex(
            @"<table class=""meta"">(?<content>.*?)</table>", RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex HtmlReportMetaRowRe = new Regex(
            @"<tr>\s*<td class='meta-key'>(?<key>.*?)</td>\s*<td class='meta-colon'>:</td>\s*<td class='meta-value'>(?<value>.*?)</td>\s*</tr>",
            RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex HtmlReportSectionHeaderRe = new Regex(
            @"<pre class=""log-section-header"">(?<content>.*?)</pre>", RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex HtmlReportAnalyzerFooterRe = new Regex(
            @"<pre class=""log-footer"">(?<content>.*?)</pre>", RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex HtmlReportLogBlockOpenRe = new Regex(
            @"<div class=""log-block"">", RegexOptions.Compiled);
        private static readonly Regex HtmlReportDocumentRe = new Regex(
            @"^\s*<!doctype html>\s*<html lang=""en"">\s*<head>(?<head>.*?)</head>\s*<body>(?<content>.*?)</body>\s*</html>\s*$",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex HtmlReportBodyRe = new Regex(
            @"<body>(?<content>.*?)</body>", RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex HtmlReportScriptRe = new Regex(
            @"<\s*script\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex HtmlReportCommentRe = new Regex(
            @"<!--.*?-->", RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex HtmlReportSummaryTableElementRe = new Regex(
            @"<table class=""summary"">.*?</table>", RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex HtmlReportTableRowElementRe = new Regex(
            @"<tr\b.*?</tr>", RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex HtmlReportTrackMainRowStrictRe = new Regex(
            @"^<tr>\s*<td class='track-left'>(?<left>.*?)</td>\s*<td class='track-dash'>(?<dash>.*?)</td>\s*<td class='track-right'>(?<right>.*?)</td>\s*<td class='track-kbps'>(?<kbps>.*?)</td>\s*</tr>$",
            RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex HtmlReportTrackWarningRowStrictRe = new Regex(
            @"^<tr>\s*<td class='track-warning' colspan='4'><div class='track-warning-text'>(?<warning>.*?)</div></td>\s*</tr>$",
            RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex HtmlReportTrackInfoRowStrictRe = new Regex(
            @"^<tr>\s*<td class='track-info' colspan='4'><div class='track-info-text'>(?<info>.*?)</div></td>\s*</tr>$",
            RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex CanonicalTrackLineStrictRe = new Regex(
            @"^File (?<number>\d+)\. (?<title>.*) - (?<result>\s*(?:\d{1,3}%\s+(?:CDDA|MPEG)|UNKNOWN|error)) \[(?<duration>[^\]]+)\] (?<kbps>\s*\d+\s+kbps)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex HtmlBreakStrictRe = new Regex(
            @"<br\s*/?>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex HtmlReportSummaryHeaderRe = new Regex(
            @"<pre class=""log-section-header"">(?<content>[^<]*)</pre>\s*<table class=""summary"">",
            RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex HtmlReportSummaryTableRe = new Regex(
            @"<table class=""summary"">(?<content>.*?)</table>(?<trailing>.*?)<pre class=""log-footer"">",
            RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex HtmlReportSummaryRowRe = new Regex(
            @"<tr>\s*<td class='summary-key'>(?<key>.*?)</td>\s*<td class='summary-colon'>:</td>\s*<td class='summary-value'>(?<value>.*?)</td>\s*</tr>",
            RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex CanonicalSummarySectionRe = new Regex(
            @"^TRACK SUMMARY\r?\n(?<separator>—+)\r?\n(?<body>.*?)^ANALYZER\r?\n",
            RegexOptions.Singleline | RegexOptions.Multiline | RegexOptions.Compiled);
        private static readonly Regex CanonicalSummaryRowRe = new Regex(
            @"^[ \t]*(?<key>CDDA|MPEG|UNKNOWN|ERROR)[ \t]*:[ \t]*(?<value>\d+)[ \t]*$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex HtmlReportTrackRowRe = new Regex(
            @"<tr>\s*<td class='track-left'>File\s+(?<index>\d+)\.\s*.*?</td>\s*<td class='track-dash'>-</td>\s*<td class='track-right'>(?<right>.*?)</td>\s*<td class='track-kbps'>.*?</td>\s*</tr>",
            RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex CanonicalTrackVerdictRe = new Regex(
            @"(?m)^File\s+(?<index>\d+)\.\s+.*-\s+(?<verdict>(?:\d{1,3}%\s+(?:CDDA|MPEG)|UNKNOWN|error))\s+\[",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex HtmlTrackVerdictRe = new Regex(
            @"^\s*(?<verdict>(?:\d{1,3}%\s+(?:CDDA|MPEG)|UNKNOWN|error))\s+\[",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex ReportWhitespaceRe = new Regex(@"\s+", RegexOptions.Compiled);
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        private sealed class ReportVerificationResult
        {
            public bool IsAucdtectReport;
            public bool IsValid;
            public string StoredHash;
            public string CalculatedHash;
            public int HtmlTrackCount;
            public string Error;
        }

        private enum ReportMessageKind
        {
            Warning,
            Info,
        }

        private sealed class CanonicalReportMessage
        {
            public ReportMessageKind Kind;
            // Visible text including the type label: "! ..." for Warning, "INFO: ..." for Info.
            public string Text;
        }

        private sealed class CanonicalReportTrack
        {
            public string Number;
            public string Title;
            public string Right;
            public string Kbps;
            // Warnings and information are compared as one ordered sequence so type changes,
            // missing rows, extra rows and reordering are all rejected.
            public readonly List<CanonicalReportMessage> Messages = new List<CanonicalReportMessage>();
        }

        [System.Diagnostics.Conditional("DEBUG")]
        private static void ValidateTranslationTables()
        {
            foreach (var entry in TranslationTable)
            {
                if (entry.Value == null || entry.Value.Length != TranslationKeys.Length)
                    throw new InvalidOperationException(
                        "Translation table '" + entry.Key + "' has " +
                        (entry.Value == null ? "null" : entry.Value.Length.ToString(CultureInfo.InvariantCulture)) +
                        " elements; expected " + TranslationKeys.Length.ToString(CultureInfo.InvariantCulture) + ".");
            }
        }

        public MainWindow()
        {
            ValidateTranslationTables();
            Title = AppTitle;
            // Whole-pixel layout: with fractional DPI (125%, 150%) or fractional text heights the 1 px row
            // dividers otherwise land between pixels and render 1 px or 2 px thick depending on the row.
            UseLayoutRounding = true;
            SnapsToDevicePixels = true;
            TaskbarItemInfo = new System.Windows.Shell.TaskbarItemInfo(); // progress bar under the taskbar icon
            Width = 900;
            Height = 600;
            MinWidth = 780; // fits Add, Start analysis, the mode selector and the settings/more buttons; the status strip shrinks only its spectrogram count
            MinHeight = 400;

            InitializeSettingsPath();
            uiLanguage = ReadSavedLanguage();
            currentTheme = ReadSavedTheme();
            ReadSavedFontSettings();
            Theme.SetTheme(currentTheme);
            Background = Theme.Fill("Bg");
            Foreground = Theme.Brush("Text");
            ApplyFontSettings();

            TooltipPolicy.EnsureRegistered();
            BuildUi();
            LoadSettings();
            TooltipPolicy.Enabled = showTooltips;
            tracks.CollectionChanged += (s, e) => ScheduleTrackListSync();

            AllowDrop = true;
            DragEnter += MainWindow_DragEnter;
            DragLeave += MainWindow_DragLeave;
            Drop += MainWindow_Drop;
            Closing += MainWindow_Closing;
            SourceInitialized += (s0, e0) => ApplyWindowFrame(this);
            AwWarmPool.ApplyTemp = ApplyTempDirectoryEnvironment;
            AwWarmPool.KillTree = StopPreviewProcess;
            AwWarmPool.Log = msg =>
            {
                if (!warmPoolLog) return;
                try
                {
                    string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "AWLauncher_warm.log");
                    string line = DateTime.Now.ToString("O", CultureInfo.InvariantCulture) + " " + msg + Environment.NewLine;
                    lock (WarmPoolLogLock)
                    {
                        long lineBytes = Encoding.UTF8.GetByteCount(line);
                        if (File.Exists(path) && new FileInfo(path).Length + lineBytes > WarmPoolLogMaxBytes)
                        {
                            string backup = path + ".1";
                            if (File.Exists(backup)) File.Delete(backup);
                            File.Move(path, backup);
                        }
                        File.AppendAllText(path, line, new UTF8Encoding(false));
                    }
                }
                catch { }
            };
            Loaded += (s0, e0) => { ScheduleWarmHelpers(); WarmTrackInfoProbe(); SweepStaleInputListFiles(); };
            Activated += (s0, e0) => EnsureWarmHelpers();
            PreviewKeyDown += MainWindow_PreviewKeyDown;
            PreviewMouseDown += (sender, args) => keyboardFocusShown = false;
        }
        // GPLv3 defines an appropriate legal notice for interactive interfaces.
        // Keep this notice reachable from the main More menu and provide the full LICENSE file on request.
        private void ShowLicenseNotice()
        {
            string licensePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "LICENSE");

            string notice = LicenseNoticeForLanguage(uiLanguage);

            var dlg = new Window
            {
                Title = L("Info"),
                Owner = this,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                // Resizable frame without Minimize/Maximize (removed in SourceInitialized), like Track information.
                ResizeMode = ResizeMode.CanResize,
                Width = Math.Round(540.0 * uiFontSize / 13.0),
                Height = Math.Round(390.0 * uiFontSize / 13.0),
                MinWidth = Math.Round(540.0 * uiFontSize / 13.0),
                MinHeight = Math.Round(300.0 * uiFontSize / 13.0),
                ShowInTaskbar = false,
                Background = Theme.BrushOr("PreviewBg", "Bg"),
                Foreground = Theme.Brush("Text"),
                FontFamily = new FontFamily(uiFontFamily),
                FontSize = uiFontSize,
                FontWeight = uiFontBold ? FontWeights.SemiBold : FontWeights.Normal,
                UseLayoutRounding = true,
                SnapsToDevicePixels = true
            };

            var root = new Grid { Background = Theme.BrushOr("PreviewBg", "Bg") };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // heading
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // notice
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // inline status
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // actions

            var heading = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                // Same caption insets as the report picker window.
                Margin = new Thickness(10, 6, 10, 8),
                VerticalAlignment = VerticalAlignment.Center
            };
            heading.Children.Add(new TextBlock
            {
                Text = "\uE946",
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = ScaledFontSize(22),
                Foreground = Theme.Brush("Accent"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0)
            });
            heading.Children.Add(new TextBlock
            {
                Text = "Aucdtect Wrapper " + AppVersion,
                FontSize = uiFontSize + 1.0,
                FontWeight = FontWeights.Bold,
                Foreground = Theme.Brush("Accent"),
                VerticalAlignment = VerticalAlignment.Center
            });
            Grid.SetRow(heading, 0);
            root.Children.Add(heading);

            var noticeText = new TextBlock
            {
                Text = notice,
                TextWrapping = TextWrapping.Wrap,
                Foreground = Theme.Brush("Text"),
                FontSize = ScaledFontSize(12),
                LineHeight = ScaledFontSize(18)
            };
            var noticeScroll = new ScrollViewer
            {
                Content = noticeText,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Padding = new Thickness(14, 12, 14, 12),
                Background = Brushes.Transparent
            };
            Theme.ApplyScrollBars(noticeScroll);

            var noticeFrame = new Border
            {
                Background = Theme.BrushOr("PreviewSurface", "Surface"),
                // Frame identical to the report picker: surface, 1 DIP line, 4 DIP corners, 10 DIP side insets.
                BorderBrush = Theme.BrushOr("PreviewLine", "Line"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(0),
                Margin = new Thickness(10, 0, 10, 0),
                Child = noticeScroll
            };
            Grid.SetRow(noticeFrame, 1);
            root.Children.Add(noticeFrame);

            var statusText = new TextBlock
            {
                Foreground = Theme.Brush("Error"),
                FontSize = ScaledFontSize(10),
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(10, 6, 10, 0),
                Visibility = File.Exists(licensePath) ? Visibility.Collapsed : Visibility.Visible,
                Text = LicenseMissingFileTextForLanguage(uiLanguage)
            };
            Grid.SetRow(statusText, 2);
            root.Children.Add(statusText);

            var footer = new Grid
            {
                Margin = new Thickness(16, 8, 10, 8),
                Height = ScaledControlHeight(32),
                ClipToBounds = true
            };
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var buttonGroup = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            var openLicenseBtn = new Button
            {
                Content = L("Open") + " LICENSE",
                MinWidth = 112,
                Padding = new Thickness(12, 0, 12, 0),
                Height = ScaledControlHeight(32),
                Margin = new Thickness(0, 0, 8, 0),
                Style = dialogPrimaryButtonStyle,
                IsEnabled = File.Exists(licensePath)
            };
            openLicenseBtn.Click += (s, e) =>
            {
                if (!File.Exists(licensePath))
                {
                    statusText.Visibility = Visibility.Visible;
                    openLicenseBtn.IsEnabled = false;
                    return;
                }

                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "notepad.exe",
                        Arguments = "\"" + licensePath + "\"",
                        UseShellExecute = false
                    });
                }
                catch (Exception ex)
                {
                    statusText.Text = L("Unable to open file:") + " " + ex.Message;
                    statusText.Visibility = Visibility.Visible;
                }
            };

            var closeBtn = new Button
            {
                Content = L("Close"),
                MinWidth = 80,
                Padding = new Thickness(12, 0, 12, 0),
                Height = ScaledControlHeight(32),
                Style = dialogButtonStyle,
                IsCancel = true
            };
            closeBtn.Click += (s, e) => dlg.Close();
            buttonGroup.Children.Add(openLicenseBtn);
            buttonGroup.Children.Add(closeBtn);
            Grid.SetColumn(buttonGroup, 1);
            footer.Children.Add(buttonGroup);

            Grid.SetRow(footer, 3);
            root.Children.Add(footer);

            var separator = new Border
            {
                Height = 1,
                Background = Theme.BrushOr("PreviewDivider", "LineStrong"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Top,
                IsHitTestVisible = false,
                SnapsToDevicePixels = true
            };
            Panel.SetZIndex(separator, 1000);
            root.Children.Add(separator);

            // Same native caption colours as the spectrogram and frequency windows.
            dlg.SourceInitialized += (s0, e0) =>
            {
                ApplyWindowFrame(dlg, true);
                HideMinimizeMaximizeButtons(dlg);
            };

            dlg.Content = root;
            dlg.ShowDialog();
        }

    }
}
