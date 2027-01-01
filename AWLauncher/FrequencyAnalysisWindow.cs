// SPDX-License-Identifier: GPL-3.0-or-later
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
    internal sealed class FrequencyAnalysisWindow : Window
    {
        private readonly MainWindow _owner;
        private readonly string _exePath;
        private readonly string _tempDirectoryOverride;
        private readonly string _windowTitle;
        private readonly string _fftLabel;
        private readonly string _scaleLabel;
        private readonly string _logLabel;
        private readonly string _linearLabel;
        private readonly string _channelLabel;
        private readonly string _combinedLabel;
        private readonly string _leftLabel;
        private readonly string _rightLabel;
        private readonly string _analyzingText;
        private readonly string _readyText;
        private readonly string _failedText;
        private readonly string _frequencyLabel;
        private readonly string _levelLabel;
        private readonly string _peakLabel;
        private readonly string _descriptionText;
        private readonly string _windowsFormat;
        private readonly string _savePngText;
        private readonly string _pngImageText;
        private readonly string _savePngFailedText;
        private readonly string _savingPngFormat;
        private readonly string _savedPngFormat;
        private readonly string _clearedText;
        private readonly Button _exportButton;
        private readonly Button _csvButton;
        private readonly string _exportCsvText;
        private readonly string _csvFileText;
        private readonly string _saveCsvFailedText;
        private readonly string _savedCsvFormat;
        private Button _addButton;
        private Button _clearButton;
        private TrackNavigationBar _navigation;
        private Button _zoomOutButton;
        private Button _zoomInButton;
        private Button _fitButton;
        private FrameworkElement _bottomBarPanel;
        private Slider _levelSlider;
        private Button _levelZoomInButton;
        private Button _levelZoomOutButton;
        private TextBlock _zoomLabel;
        private bool _updatingZoomSlider;
        private readonly string _fitText;
        private PreviewAudioDropTarget _dropTarget;
        private bool _exportInProgress;
        private bool _analysisInProgress;
        private bool _dropResolutionInProgress;
        private string _fontFamily;
        private double _fontSize;
        private bool _fontBold;
        private string _sourcePath;
        private readonly ComboBox _fftCombo;
        private readonly ComboBox _scaleCombo;
        private readonly ComboBox _channelCombo;
        private readonly FrequencySpectrumPlot _plot;
        private readonly ProgressBar _progress;
        private readonly TextBlock _status;
        private readonly TextBlock _cursorReadout;
        private readonly TextBlock _peakReadout;
        private readonly List<TextBlock> _toolbarLabels = new List<TextBlock>();
        private readonly Grid _root;
        private readonly Border _plotBorder;
        private readonly Border _footerBorder;
        private readonly Border _titleDivider;
        private readonly FrameworkElement _toolbarPanel;
        private PreviewWindowChrome _windowChrome;
        private readonly System.Windows.Threading.DispatcherTimer _fftReloadTimer;
        private readonly object _processLock = new object();
        private Process _process;
        private Task _pendingStopTask = Task.CompletedTask;
        private const int FftSelectionDebounceMilliseconds = 450;

        // Completed spectra, keyed by path + size + mtime + FFT size. Returning to
        // an already analysed size must not decode the file again. Static so the
        // cache survives closing and reopening the window; the launcher removes entries
        // when tracks leave its list. Bounded by memory use (least recently shown first).
        private sealed class FrequencyCacheEntry
        {
            public FrequencySpectrumData Data;
            public long Stamp;
        }
        private static readonly Dictionary<string, FrequencyCacheEntry> FrequencyCache =
            new Dictionary<string, FrequencyCacheEntry>(StringComparer.OrdinalIgnoreCase);
        private static readonly object FrequencyCacheLock = new object();
        private const long FrequencyCacheByteLimit = 128L * 1024L * 1024L;
        private static long _frequencyCacheBytes;
        private static long _frequencyCacheStamp;
        private static int _frequencyCacheGeneration;

        private static string BuildFrequencyCacheKey(string path, int fftSize)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path)) return null;
                string normalized = Path.GetFullPath(path);
                var info = new FileInfo(normalized);
                if (!info.Exists) return null;
                return normalized
                    + "|" + info.Length.ToString(CultureInfo.InvariantCulture)
                    + "|" + info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture)
                    + "|" + fftSize.ToString(CultureInfo.InvariantCulture);
            }
            catch { return null; } // long/odd paths: cache disabled, normal load
        }

        private static FrequencySpectrumData TryGetCachedSpectrum(string key)
        {
            if (string.IsNullOrEmpty(key)) return null;
            lock (FrequencyCacheLock)
            {
                FrequencyCacheEntry entry;
                if (!FrequencyCache.TryGetValue(key, out entry)) return null;
                entry.Stamp = ++_frequencyCacheStamp;
                return entry.Data;
            }
        }

        private static long SpectrumBytes(FrequencySpectrumData data)
        {
            return ((long)data.LeftDb.Length + data.RightDb.Length) * sizeof(float);
        }

        private static void RemoveCacheEntry(string key)
        {
            FrequencyCacheEntry entry;
            if (!FrequencyCache.TryGetValue(key, out entry)) return;
            _frequencyCacheBytes -= SpectrumBytes(entry.Data);
            FrequencyCache.Remove(key);
        }

        internal static void ClearCache()
        {
            lock (FrequencyCacheLock)
            {
                _frequencyCacheGeneration++;
                FrequencyCache.Clear();
                _frequencyCacheBytes = 0;
            }
        }

        internal static void RemoveCachedPath(string path)
        {
            string prefix;
            try { prefix = Path.GetFullPath(path) + "|"; }
            catch { return; }
            lock (FrequencyCacheLock)
            {
                _frequencyCacheGeneration++;
                foreach (string key in FrequencyCache.Keys
                    .Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
                    RemoveCacheEntry(key);
            }
        }

        private static void StoreCachedSpectrum(string key, FrequencySpectrumData data, int generation)
        {
            if (string.IsNullOrEmpty(key) || data == null) return;
            lock (FrequencyCacheLock)
            {
                // A list clear/removal during a running decode must not repopulate a stale entry.
                if (generation != _frequencyCacheGeneration) return;
                RemoveCacheEntry(key);
                _frequencyCacheBytes += SpectrumBytes(data);
                FrequencyCache[key] = new FrequencyCacheEntry
                {
                    Data = data,
                    Stamp = ++_frequencyCacheStamp
                };
                while (_frequencyCacheBytes > FrequencyCacheByteLimit)
                {
                    string oldest = null;
                    long oldestStamp = long.MaxValue;
                    foreach (var pair in FrequencyCache)
                    {
                        if (pair.Value.Stamp < oldestStamp)
                        {
                            oldestStamp = pair.Value.Stamp;
                            oldest = pair.Key;
                        }
                    }
                    if (oldest == null) break;
                    RemoveCacheEntry(oldest);
                }
            }
        }
        private int _sessionGeneration;
        private bool _closing;
        private bool _initializing;

        public string SourcePath { get { return _sourcePath; } }
        internal Window DialogOwner { get { return _windowChrome == null ? this : _windowChrome.DialogOwner; } }
        internal bool IsFullScreen { get { return _windowChrome != null && _windowChrome.IsFullScreen; } }
        public bool CanAddSource { get { return !_closing && !_analysisInProgress && !_dropResolutionInProgress && !_exportInProgress; } }
        public bool CanClearSource { get { return CanAddSource && !string.IsNullOrWhiteSpace(_sourcePath); } }
        public event Action AddRequested;
        public event Action ClearRequested;
        public event Action<string[]> FilesDropped;
        public event Action<int> NavigateRequested;

        public bool BeginDropResolution()
        {
            if (_closing || !IsVisible || _dropResolutionInProgress ||
                _analysisInProgress || _exportInProgress) return false;
            _dropResolutionInProgress = true;
            UpdateFrequencyToolbarStates();
            return true;
        }

        public void EndDropResolution()
        {
            if (!_dropResolutionInProgress) return;
            _dropResolutionInProgress = false;
            if (!_closing && IsVisible) UpdateFrequencyToolbarStates();
        }

        public FrequencyAnalysisWindow(MainWindow owner, string sourcePath, string exePath,
            string tempDirectoryOverride, string windowTitle, string addText, string clearText, string clearedText,
            string dropFilesHint, string fftLabel,
            string scaleLabel, string logLabel, string linearLabel, string channelLabel,
            string combinedLabel, string leftLabel, string rightLabel,
            string analyzingText, string readyText, string failedText,
            string frequencyLabel, string levelLabel, string peakLabel, string descriptionText,
            string windowsFormat, string savePngText, string pngImageText, string savePngFailedText,
            string savingPngFormat, string savedPngFormat, string fullScreenText, string exitFullScreenText,
            string fitText, string zoomOutTooltip, string zoomInTooltip,
            string exportCsvText, string csvFileText, string saveCsvFailedText, string savedCsvFormat,
            string fontFamily, double fontSize, bool fontBold)
        {
            // Keep the launcher reference for theme/resources, but do not set Window.Owner.
            // Real-Time Preview is an independent modeless window and may sit behind the launcher.
            _owner = owner;
            _sourcePath = sourcePath ?? "";
            _exePath = exePath ?? "";
            _tempDirectoryOverride = tempDirectoryOverride ?? "";
            _windowTitle = windowTitle ?? "Frequency analysis";
            _fftLabel = fftLabel;
            _scaleLabel = scaleLabel;
            _logLabel = logLabel;
            _linearLabel = linearLabel;
            _channelLabel = channelLabel;
            _combinedLabel = combinedLabel;
            _leftLabel = leftLabel;
            _rightLabel = rightLabel;
            _analyzingText = analyzingText;
            _readyText = readyText;
            _failedText = failedText;
            _frequencyLabel = frequencyLabel;
            _levelLabel = levelLabel;
            _peakLabel = peakLabel;
            _descriptionText = descriptionText;
            _windowsFormat = windowsFormat;
            _savePngText = savePngText ?? "Export…";
            _pngImageText = pngImageText ?? "PNG image";
            _savePngFailedText = savePngFailedText ?? "Unable to save PNG:";
            _savingPngFormat = savingPngFormat ?? "Saving PNG: {0}…";
            _savedPngFormat = savedPngFormat ?? "Saved PNG: {0}";
            _clearedText = clearedText ?? "Cleared";
            _exportCsvText = exportCsvText ?? "Export CSV…";
            _csvFileText = csvFileText ?? "CSV file";
            _saveCsvFailedText = saveCsvFailedText ?? "Unable to save CSV:";
            _savedCsvFormat = savedCsvFormat ?? "Saved CSV: {0}";
            _fitText = string.IsNullOrWhiteSpace(fitText) ? "Fit" : fitText;
            _fontFamily = string.IsNullOrWhiteSpace(fontFamily) ? "Segoe UI" : fontFamily;
            _fontSize = fontSize;
            _fontBold = fontBold;
            _initializing = true;

            Title = string.IsNullOrWhiteSpace(_sourcePath)
                ? _windowTitle
                : _windowTitle + " - " + Path.GetFileName(_sourcePath);
            // Match Real-Time Preview's initial client window dimensions.
            Width = 1340;
            Height = 850;
            MinWidth = 900;
            MinHeight = 560;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = Theme.BrushOr("PreviewBg", "Bg");
            Foreground = Theme.Brush("Text");
            FontFamily = new FontFamily(_fontFamily);
            FontSize = _fontSize;
            FontWeight = _fontBold ? FontWeights.SemiBold : FontWeights.Normal;
            UseLayoutRounding = true;
            SnapsToDevicePixels = true;

            _root = new Grid { Background = Theme.BrushOr("PreviewBg", "Bg") };
            _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            // Top toolbar: the same buttons, order and metrics as Real-Time Preview
            // (without Average, which has no meaning here). FFT size / Scale / Channel
            // live in the bottom bar below the chart.
            var toolbar = new DockPanel
            {
                LastChildFill = false,
                Margin = new Thickness(10, 8, 10, 7),
                VerticalAlignment = VerticalAlignment.Center
            };
            _toolbarPanel = toolbar;
            var controls = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };
            _addButton = PreviewWindowToolbar.CreateButton("+ " + (addText ?? "Add"),
                (addText ?? "Add") + " (Ctrl+O)", 82, _fontFamily, _fontSize, _fontBold);
            _addButton.Click += (s, e) =>
            {
                if (CanAddSource) AddRequested?.Invoke();
            };
            controls.Children.Add(_addButton);
            _clearButton = PreviewWindowToolbar.CreateButton(clearText ?? "Clear", clearText ?? "Clear", 68,
                _fontFamily, _fontSize, _fontBold);
            _clearButton.IsEnabled = false;
            _clearButton.Click += (s, e) =>
            {
                if (CanClearSource) ClearRequested?.Invoke();
            };
            controls.Children.Add(_clearButton);
            _navigation = new TrackNavigationBar(
                _owner != null ? _owner.Localize("Previous track (←)") : "Previous track (←)",
                _owner != null ? _owner.Localize("Next track (→)") : "Next track (→)",
                _fontFamily, _fontSize, _fontBold);
            _navigation.Requested += direction => NavigateRequested?.Invoke(direction);
            controls.Children.Add(_navigation.Element);
            _zoomOutButton = PreviewWindowToolbar.CreateButton("\u2212",
                zoomOutTooltip ?? "Zoom out", 36, _fontFamily, _fontSize, _fontBold);
            _zoomOutButton.IsEnabled = false;
            _zoomOutButton.Click += (s, e) => { if (_plot != null) _plot.SetZoom(_plot.ZoomFactor / 1.4142, 0.5); };
            controls.Children.Add(_zoomOutButton);
            _zoomInButton = PreviewWindowToolbar.CreateButton("+",
                zoomInTooltip ?? "Zoom in", 36, _fontFamily, _fontSize, _fontBold);
            _zoomInButton.IsEnabled = false;
            _zoomInButton.Click += (s, e) => { if (_plot != null) _plot.SetZoom(_plot.ZoomFactor * 1.4142, 0.5); };
            controls.Children.Add(_zoomInButton);
            _fitButton = PreviewWindowToolbar.CreateButton(_fitText, _fitText + " (0)", 58,
                _fontFamily, _fontSize, _fontBold);
            _fitButton.IsEnabled = false;
            _fitButton.Click += (s, e) => { if (_plot != null) _plot.ResetZoom(); };
            controls.Children.Add(_fitButton);
            _exportButton = PreviewWindowToolbar.CreateButton(_savePngText, _savePngText, 96,
                _fontFamily, _fontSize, _fontBold);
            _exportButton.IsEnabled = false;
            _exportButton.Click += (s, e) => ExportCurrentViewPng();
            controls.Children.Add(_exportButton);
            _csvButton = PreviewWindowToolbar.CreateButton("CSV…", _exportCsvText, 68,
                _fontFamily, _fontSize, _fontBold);
            _csvButton.IsEnabled = false;
            _csvButton.Click += (s, e) => ExportSpectrumCsv();
            controls.Children.Add(_csvButton);
            toolbar.Children.Add(controls);

            Grid.SetRow(toolbar, 0);
            _root.Children.Add(toolbar);

            // Bottom bar: FFT size, Scale, Channel.
            var bottomBar = new WrapPanel
            {
                Margin = new Thickness(12, 8, 12, 8),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center
            };
            _bottomBarPanel = bottomBar;
            bottomBar.Children.Add(MakeLabel(_fftLabel));
            _fftCombo = MakeCombo(Math.Max(112.0, _fontSize * 4.0 + 36.0));
            foreach (int size in new[] { 1024, 2048, 4096, 8192, 16384, 32768, 65536 })
                _fftCombo.Items.Add(size.ToString("N0", CultureInfo.InvariantCulture));
            _fftCombo.SelectedItem = "16,384";
            bottomBar.Children.Add(_fftCombo);
            bottomBar.Children.Add(MakeSpacer(18));
            bottomBar.Children.Add(MakeLabel(_scaleLabel));
            _scaleCombo = MakeCombo(ComboWidthFor(132, _logLabel, _linearLabel));
            _scaleCombo.Items.Add(_logLabel);
            _scaleCombo.Items.Add(_linearLabel);
            _scaleCombo.SelectedIndex = 0;
            bottomBar.Children.Add(_scaleCombo);
            bottomBar.Children.Add(MakeSpacer(18));
            bottomBar.Children.Add(MakeLabel(_channelLabel));
            _channelCombo = MakeCombo(ComboWidthFor(132, _combinedLabel, _leftLabel, _rightLabel));
            _channelCombo.Items.Add(_combinedLabel);
            _channelCombo.Items.Add(_leftLabel);
            _channelCombo.Items.Add(_rightLabel);
            _channelCombo.SelectedIndex = 0;
            bottomBar.Children.Add(_channelCombo);

            _plot = new FrequencySpectrumPlot
            {
                Margin = new Thickness(12, 8, 12, 8),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch
            };
            _plot.SetAxisLabels(_frequencyLabel, _levelLabel);
            _plot.ApplyFontSettings(_fontFamily, _fontSize, _fontBold);
            _plot.ZoomChanged += UpdateZoomUi;
            _plot.CursorChanged += readout =>
            {
                if (_analysisInProgress) return; // the progress bar owns the footer line
                _cursorReadout.Visibility = Visibility.Visible;
                _cursorReadout.Text = _frequencyLabel + ": " + FormatFrequency(readout.CursorFrequency) + FormatNote(readout.CursorFrequency) +
                    "   " + _levelLabel + ": " + readout.CursorLevel.ToString("0.0", CultureInfo.InvariantCulture) + " dBFS";
                _peakReadout.Text = readout.HasPeak
                    ? _peakLabel + ": " + FormatFrequency(readout.PeakFrequency) + FormatNote(readout.PeakFrequency) +
                      "   " + _levelLabel + ": " + readout.PeakLevel.ToString("0.0", CultureInfo.InvariantCulture) + " dBFS"
                    : string.Empty;
                _peakReadout.Visibility = readout.HasPeak ? Visibility.Visible : Visibility.Collapsed;
            };
            _plot.CursorLeft += () =>
            {
                _cursorReadout.Text = string.Empty;
                _cursorReadout.Visibility = Visibility.Collapsed;
                _peakReadout.Text = string.Empty;
                _peakReadout.Visibility = Visibility.Collapsed;
            };
            _plotBorder = new Border
            {
                Background = Theme.BrushOr("PreviewSurface", "Surface"),
                BorderBrush = Theme.BrushOr("PreviewLine", "Line"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(3),
                Margin = new Thickness(0),
                Child = _plot
            };

            // Vertical dB zoom (Audacity style): magnifier +, slider, magnifier -.
            // The top edge stays fixed; dragging inside the graph moves the window.
            _levelZoomInButton = PreviewWindowToolbar.CreateButton("\uE8A3", null, 30, _fontFamily, _fontSize, _fontBold);
            _levelZoomInButton.FontFamily = new FontFamily("Segoe MDL2 Assets");
            _levelZoomInButton.Margin = new Thickness(0);
            _levelZoomInButton.IsEnabled = false;
            _levelZoomInButton.Click += (s, e) => { if (_plot != null) _plot.SetLevelZoom(_plot.LevelZoomFactor * 1.4142); };
            _levelZoomOutButton = PreviewWindowToolbar.CreateButton("\uE71F", null, 30, _fontFamily, _fontSize, _fontBold);
            _levelZoomOutButton.FontFamily = new FontFamily("Segoe MDL2 Assets");
            _levelZoomOutButton.Margin = new Thickness(0);
            _levelZoomOutButton.IsEnabled = false;
            _levelZoomOutButton.Click += (s, e) => { if (_plot != null) _plot.SetLevelZoom(_plot.LevelZoomFactor / 1.4142); };
            _levelSlider = new Slider
            {
                Orientation = Orientation.Vertical,
                Minimum = 0.0,
                Maximum = Math.Log(FrequencySpectrumPlot.MaxLevelZoom, 2.0),
                Value = 0.0,
                SmallChange = 0.25,
                LargeChange = 0.5,
                Width = 24,
                IsMoveToPointEnabled = true,
                IsEnabled = false,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 6, 0, 6),
                Focusable = false
            };
            ApplyZoomSliderTheme();
            _levelSlider.ValueChanged += (s, e) =>
            {
                if (_updatingZoomSlider || _plot == null) return;
                double zoom = Math.Pow(2.0, _levelSlider.Value);
                _plot.SetLevelZoom(zoom < 1.03 ? 1.0 : zoom);
            };
            var levelStrip = new Grid { Margin = new Thickness(8, 0, 0, 0) };
            levelStrip.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            levelStrip.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            levelStrip.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(_levelZoomInButton, 0);
            Grid.SetRow(_levelSlider, 1);
            Grid.SetRow(_levelZoomOutButton, 2);
            levelStrip.Children.Add(_levelZoomInButton);
            levelStrip.Children.Add(_levelSlider);
            levelStrip.Children.Add(_levelZoomOutButton);

            var plotArea = new Grid { Margin = new Thickness(12, 0, 12, 0) };
            plotArea.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            plotArea.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(_plotBorder, 0);
            Grid.SetColumn(levelStrip, 1);
            plotArea.Children.Add(_plotBorder);
            plotArea.Children.Add(levelStrip);
            Grid.SetRow(plotArea, 1);
            _root.Children.Add(plotArea);
            Grid.SetRow(bottomBar, 2);
            _root.Children.Add(bottomBar);
            _dropTarget = new PreviewAudioDropTarget(this, _root, 1,
                dropFilesHint ?? "Drop an audio file here", _fontFamily, _fontSize, _fontBold);
            _dropTarget.SetEmptyStateVisible(string.IsNullOrWhiteSpace(_sourcePath));
            _dropTarget.FilesDropped += paths => FilesDropped?.Invoke(paths);

            // Footer identical in structure to Real-Time Preview: a Surface strip with a
            // one-pixel theme line and ONE fixed-height slot (same padding and slot height),
            // so the plot area is exactly as tall as there. Everything lives on that line:
            // status | cursor | peak | zoom. The status text is the part that gives way
            // (ellipsis); the progress bar spans the whole slot while an analysis runs.
            var statusSlot = new Grid
            {
                Height = PreviewWindowToolbar.FooterSlotHeight(new FontFamily(_fontFamily), _fontSize)
            };
            statusSlot.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            statusSlot.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            statusSlot.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            statusSlot.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _status = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(_sourcePath) ? string.Empty : _analyzingText,
                Foreground = Theme.Brush("TextDim"),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                FontFamily = new FontFamily(_fontFamily),
                FontSize = _fontSize,
                FontWeight = _fontBold ? FontWeights.SemiBold : FontWeights.Normal
            };
            Grid.SetColumn(_status, 0);
            statusSlot.Children.Add(_status);

            _cursorReadout = new TextBlock
            {
                Text = "",
                Foreground = Theme.Brush("Text"),
                FontFamily = new FontFamily("Consolas"),
                FontSize = Math.Max(10.0, _fontSize - 1.0),
                FontWeight = _fontBold ? FontWeights.SemiBold : FontWeights.Normal,
                VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Left,
                Margin = new Thickness(14, 0, 0, 0),
                Visibility = Visibility.Collapsed
            };
            Grid.SetColumn(_cursorReadout, 1);
            statusSlot.Children.Add(_cursorReadout);
            _peakReadout = new TextBlock
            {
                Text = "",
                Foreground = Theme.Brush("Text"),
                FontFamily = new FontFamily("Consolas"),
                FontSize = Math.Max(10.0, _fontSize - 1.0),
                FontWeight = _fontBold ? FontWeights.SemiBold : FontWeights.Normal,
                VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Right,
                Margin = new Thickness(14, 0, 0, 0),
                Visibility = Visibility.Collapsed
            };
            Grid.SetColumn(_peakReadout, 2);
            statusSlot.Children.Add(_peakReadout);

            _zoomLabel = PreviewWindowToolbar.CreateZoomLabel(_fontFamily, _fontSize, _fontBold);
            _zoomLabel.Visibility = Visibility.Collapsed;
            Grid.SetColumn(_zoomLabel, 3);
            statusSlot.Children.Add(_zoomLabel);

            _progress = new ProgressBar
            {
                Minimum = 0,
                Maximum = 100,
                Value = 0,
                Height = 4,
                Margin = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center,
                IsIndeterminate = true,
                Visibility = Visibility.Collapsed,
                Background = Theme.Brush("Line"),
                Foreground = Theme.Brush("Progress"),
                BorderThickness = new Thickness(0),
                SnapsToDevicePixels = true
            };
            Grid.SetColumn(_progress, 0);
            Grid.SetColumnSpan(_progress, 4);
            statusSlot.Children.Add(_progress);

            _footerBorder = new Border
            {
                Margin = new Thickness(0),
                Background = Theme.BrushOr("PreviewSurface", "Surface"),
                BorderBrush = Theme.BrushOr("PreviewLine", "Line"),
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(12, 7, 12, 7),
                Child = statusSlot
            };
            Grid.SetRow(_footerBorder, 3);
            _root.Children.Add(_footerBorder);

            // Same one-pixel divider used immediately below the main launcher's
            // native caption. PreviewDivider tunes its contrast without changing the main window.
            _titleDivider = new Border
            {
                Height = 1,
                Background = Theme.BrushOr("PreviewDivider", "LineStrong"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Top,
                IsHitTestVisible = false,
                SnapsToDevicePixels = true
            };
            Panel.SetZIndex(_titleDivider, 1000);
            _root.Children.Add(_titleDivider);

            Content = _root;
            _windowChrome = PreviewWindowChrome.Attach(this, fullScreenText, exitFullScreenText,
                _fontFamily, _fontSize, _fontBold, _root, toolbar, _plotBorder, _footerBorder);
            Loaded += (s, e) =>
            {
                UpdateMinWidthForBars();
            };
            SourceInitialized += (s, e) =>
            {
                if (_owner != null) _owner.ApplyWindowFrame(this, true);
            };
            _fftReloadTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(FftSelectionDebounceMilliseconds)
            };
            _fftReloadTimer.Tick += OnFftReloadTimerTick;
            PreviewKeyDown += FrequencyAnalysisWindow_PreviewKeyDown;
            _windowChrome.UseHostWindow(FrequencyAnalysisWindow_PreviewKeyDown);
            _fftCombo.SelectionChanged += (s, e) =>
            {
                if (!_initializing && IsVisible) ScheduleSpectrumReload();
            };
            _scaleCombo.SelectionChanged += (s, e) => UpdatePlotView();
            _channelCombo.SelectionChanged += (s, e) => UpdatePlotView();
            _initializing = false;
            Closed += (s, e) =>
            {
                _closing = true;
                _fftReloadTimer.Stop();
                Interlocked.Increment(ref _sessionGeneration);
                QueueCurrentProcessStop();
            };
        }

        private TextBlock MakeLabel(string text)
        {
            var label = new TextBlock
            {
                Text = text,
                Foreground = Theme.Brush("TextDim"),
                FontFamily = new FontFamily(_fontFamily),
                FontSize = _fontSize,
                FontWeight = _fontBold ? FontWeights.SemiBold : FontWeights.Normal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 7, 0)
            };
            _toolbarLabels.Add(label);
            return label;
        }

        // Wide enough for the longest item in the current language and font.
        private double ComboWidthFor(double minWidth, params string[] items)
        {
            double widest = 0.0;
            var face = new Typeface(new FontFamily(_fontFamily), FontStyles.Normal,
                _fontBold ? FontWeights.SemiBold : FontWeights.Normal, FontStretches.Normal);
            foreach (string item in items)
            {
                if (string.IsNullOrEmpty(item)) continue;
                var text = new FormattedText(item, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                    face, _fontSize, Brushes.Black, 1.0);
                widest = Math.Max(widest, text.Width);
            }
            return Math.Max(minWidth, Math.Ceiling(widest + 56.0));
        }

        private static Border MakeSpacer(double width)
        {
            return new Border { Width = width, Height = 1 };
        }

        private double ButtonWidthFor(double minWidth, params string[] items)
        {
            double widest = 0.0;
            var face = new Typeface(new FontFamily(_fontFamily), FontStyles.Normal,
                _fontBold ? FontWeights.SemiBold : FontWeights.Normal, FontStretches.Normal);
            foreach (string item in items)
            {
                if (string.IsNullOrEmpty(item)) continue;
                var text = new FormattedText(item, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                    face, _fontSize, Brushes.Black, 1.0);
                widest = Math.Max(widest, text.Width);
            }
            return Math.Max(minWidth, Math.Ceiling(widest + 28.0));
        }

        private ComboBox MakeCombo(double width)
        {
            var combo = new ComboBox
            {
                Width = width,
                Height = 30,
                VerticalAlignment = VerticalAlignment.Center,
                Background = Theme.Brush("Raised"),
                Foreground = Theme.Brush("Text"),
                BorderBrush = Theme.Brush("LineStrong"),
                Padding = new Thickness(7, 2, 7, 2),
                FontFamily = new FontFamily(_fontFamily),
                FontSize = _fontSize,
                FontWeight = _fontBold ? FontWeights.SemiBold : FontWeights.Normal
            };
            ApplyComboTheme(combo);
            return combo;
        }

        // Use the exact ComboBox template and item style already used by the main launcher.
        // This keeps the dropdown popup, hover and selected colours in sync with all 11 themes.
        private void ApplyComboTheme(ComboBox combo)
        {
            if (_owner != null) _owner.ApplyUpwardComboTheme(combo);
        }

        // Slim themed vertical slider (dB zoom): Line track, Accent filled part, rounded thumb.
        private void ApplyZoomSliderTheme()
        {
            if (_levelSlider == null) return;
            _levelSlider.Template = (ControlTemplate)XamlReader.Parse(Theme.Xaml(@"
                <ControlTemplate TargetType='Slider'
                                 xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                                 xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
                    <Grid Background='Transparent' SnapsToDevicePixels='True' MinWidth='20'>
                        <Border Width='4' CornerRadius='2' Background='$LineStrong$' HorizontalAlignment='Center'/>
                        <Track x:Name='PART_Track'
                               IsDirectionReversed='{TemplateBinding IsDirectionReversed}'
                               Orientation='{TemplateBinding Orientation}'
                               Minimum='{TemplateBinding Minimum}'
                               Maximum='{TemplateBinding Maximum}'
                               Value='{TemplateBinding Value}'
                               IsEnabled='{TemplateBinding IsEnabled}'>
                            <Track.DecreaseRepeatButton>
                                <RepeatButton Command='Slider.DecreaseLarge' Focusable='False' IsTabStop='False'>
                                    <RepeatButton.Template>
                                        <ControlTemplate TargetType='RepeatButton'>
                                            <Border Background='Transparent' Width='20'>
                                                <Border Width='4' CornerRadius='2' Background='$Accent$' HorizontalAlignment='Center'/>
                                            </Border>
                                        </ControlTemplate>
                                    </RepeatButton.Template>
                                </RepeatButton>
                            </Track.DecreaseRepeatButton>
                            <Track.IncreaseRepeatButton>
                                <RepeatButton Command='Slider.IncreaseLarge' Focusable='False' IsTabStop='False'>
                                    <RepeatButton.Template>
                                        <ControlTemplate TargetType='RepeatButton'>
                                            <Border Background='Transparent' Width='20'/>
                                        </ControlTemplate>
                                    </RepeatButton.Template>
                                </RepeatButton>
                            </Track.IncreaseRepeatButton>
                            <Track.Thumb>
                                <Thumb Width='18' Height='12' Focusable='False'>
                                    <Thumb.Template>
                                        <ControlTemplate TargetType='Thumb'>
                                            <Border x:Name='ThumbBorder' CornerRadius='3' Background='$Raised$'
                                                    BorderBrush='$Accent$' BorderThickness='1'/>
                                            <ControlTemplate.Triggers>
                                                <Trigger Property='IsMouseOver' Value='True'>
                                                    <Setter TargetName='ThumbBorder' Property='Background' Value='$RaisedHover$'/>
                                                </Trigger>
                                                <Trigger Property='IsDragging' Value='True'>
                                                    <Setter TargetName='ThumbBorder' Property='Background' Value='$RaisedPressed$'/>
                                                </Trigger>
                                            </ControlTemplate.Triggers>
                                        </ControlTemplate>
                                    </Thumb.Template>
                                </Thumb>
                            </Track.Thumb>
                        </Track>
                    </Grid>
                </ControlTemplate>"));
            _levelSlider.Opacity = _levelSlider.IsEnabled ? 1.0 : 0.42;
        }

        // Keeps the slider, the - / + / Fit buttons and the footer readout in step with the plot.
        private void UpdateZoomUi()
        {
            if (_plot == null || _levelSlider == null) return;
            double zoom = _plot.ZoomFactor;
            double levelZoom = _plot.LevelZoomFactor;
            bool active = _plot.HasSpectrum && !_analysisInProgress && !_closing;
            _updatingZoomSlider = true;
            try { _levelSlider.Value = Math.Log(Math.Max(1.0, levelZoom), 2.0); }
            finally { _updatingZoomSlider = false; }
            _levelSlider.IsEnabled = active;
            _levelSlider.Opacity = active ? 1.0 : 0.42;
            if (_levelZoomInButton != null)
                _levelZoomInButton.IsEnabled = active && levelZoom < FrequencySpectrumPlot.MaxLevelZoom - 0.001;
            if (_levelZoomOutButton != null) _levelZoomOutButton.IsEnabled = active && levelZoom > 1.0001;
            if (_zoomOutButton != null) _zoomOutButton.IsEnabled = active && zoom > 1.0001;
            if (_zoomInButton != null) _zoomInButton.IsEnabled = active && zoom < FrequencySpectrumPlot.MaxZoom - 0.001;
            if (_fitButton != null) _fitButton.IsEnabled = active && (zoom > 1.0001 || levelZoom > 1.0001);
            if (_zoomLabel != null)
            {
                _zoomLabel.Text = PreviewWindowToolbar.FormatZoomLabel(_fitText, zoom <= 1.0001, zoom) +
                    "   " + _plot.LevelRangeText;
                _zoomLabel.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        public void ApplyTheme()
        {
            Background = Theme.BrushOr("PreviewBg", "Bg");
            Foreground = Theme.Brush("Text");
            _root.Background = Theme.BrushOr("PreviewBg", "Bg");
            _plotBorder.Background = Theme.BrushOr("PreviewSurface", "Surface");
            _plotBorder.BorderBrush = Theme.BrushOr("PreviewLine", "Line");
            _footerBorder.Background = Theme.BrushOr("PreviewSurface", "Surface");
            _footerBorder.BorderBrush = Theme.BrushOr("PreviewLine", "Line");
            _titleDivider.Background = Theme.BrushOr("PreviewDivider", "LineStrong");
            _status.Foreground = Theme.Brush("TextDim");
            _cursorReadout.Foreground = Theme.Brush("Text");
            _peakReadout.Foreground = Theme.Brush("Text");
            foreach (TextBlock label in _toolbarLabels)
                label.Foreground = Theme.Brush("TextDim");
            _progress.Background = Theme.Brush("Line");
            _progress.Foreground = Theme.Brush("Progress");
            ApplyComboTheme(_fftCombo);
            ApplyComboTheme(_scaleCombo);
            ApplyComboTheme(_channelCombo);
            PreviewWindowToolbar.ApplyButtonTheme(_addButton);
            PreviewWindowToolbar.ApplyButtonTheme(_clearButton);
            if (_navigation != null) _navigation.ApplyTheme();
            PreviewWindowToolbar.ApplyButtonTheme(_exportButton);
            PreviewWindowToolbar.ApplyButtonTheme(_csvButton);
            PreviewWindowToolbar.ApplyButtonTheme(_zoomOutButton);
            PreviewWindowToolbar.ApplyButtonTheme(_zoomInButton);
            PreviewWindowToolbar.ApplyButtonTheme(_fitButton);
            PreviewWindowToolbar.ApplyButtonTheme(_levelZoomInButton);
            PreviewWindowToolbar.ApplyButtonTheme(_levelZoomOutButton);
            ApplyZoomSliderTheme();
            if (_zoomLabel != null) _zoomLabel.Foreground = Theme.Brush("TextDim");
            if (_dropTarget != null) _dropTarget.ApplyTheme();
            _plot.InvalidateTheme();
            if (_owner != null && IsInitialized) _owner.ApplyWindowFrame(this, true);
        }

        private async void ExportCurrentViewPng()
        {
            if (_exportInProgress || _closing || _plot == null || !_plot.HasSpectrum) return;
            var dialog = new SaveFileDialog
            {
                Title = _savePngText,
                Filter = _pngImageText + " (*.png)|*.png",
                DefaultExt = ".png",
                AddExtension = true,
                OverwritePrompt = true,
                FileName = Path.GetFileNameWithoutExtension(_sourcePath) + "_Frequency_Analysis.png"
            };
            if (dialog.ShowDialog(DialogOwner) != true) return;

            BitmapSource exportBitmap;
            byte[] pixels;
            const int targetWidth = 1740;
            const int targetHeight = 980;
            try
            {
                UpdateLayout();
                // Same canonical raster as the Real-Time Preview export (1740x980), but the
                // chart is laid out for exactly that size and drawn 1:1: there is no
                // window-to-PNG scale factor, so nothing is resampled. Integer geometry,
                // pixel-centred one-pixel lines, hinted text and grayscale anti-aliasing
                // keep the picture sharp. The export shows the current view (zoom included).
                const double sideMargin = 16.0;
                const double headerHeight = 38.0;
                const double settingsHeight = 28.0;
                const double plotTopGap = 8.0;
                const double footerHeight = 30.0;
                const double footerGap = 8.0;
                double plotWidth = targetWidth - sideMargin * 2.0;
                double plotTop = headerHeight + settingsHeight + plotTopGap;
                double footerTop = targetHeight - footerHeight;
                double plotHeight = footerTop - footerGap - plotTop;

                FormattedText Crisp(string text, string family, Brush brush, double size, FontWeight weight)
                {
                    var face = new Typeface(new FontFamily(family), FontStyles.Normal, weight, FontStretches.Normal);
                    return new FormattedText(text ?? string.Empty, CultureInfo.CurrentUICulture,
                        FlowDirection.LeftToRight, face, size, brush, null, TextFormattingMode.Display, 1.0);
                }

                var visual = new DrawingVisual();
                TextOptions.SetTextFormattingMode(visual, TextFormattingMode.Display);
                TextOptions.SetTextRenderingMode(visual, TextRenderingMode.Grayscale);
                using (DrawingContext dc = visual.RenderOpen())
                {
                    dc.DrawRectangle(Theme.BrushOr("PreviewBg", "Bg"), null,
                        new Rect(0, 0, targetWidth, targetHeight));

                    FontWeight weight = _fontBold ? FontWeights.SemiBold : FontWeights.Normal;
                    FormattedText header = Crisp(_windowTitle + " - " + Path.GetFileName(_sourcePath),
                        _fontFamily, Theme.Brush("Text"), Math.Max(10.0, _fontSize), weight);
                    dc.DrawText(header, new Point(sideMargin,
                        Math.Round(Math.Max(3.0, (headerHeight - header.Height) / 2.0))));
                    dc.DrawRectangle(Theme.Brush("Line"), null, new Rect(0, headerHeight - 1.0, targetWidth, 1.0));

                    string fftText = _fftCombo.SelectedItem as string ?? "";
                    string scaleText = _scaleCombo.SelectedItem as string ?? "";
                    string channelText = _channelCombo.SelectedItem as string ?? "";
                    string settings = _fftLabel + ": " + fftText + "    " +
                        _scaleLabel + ": " + scaleText + "    " +
                        _channelLabel + ": " + channelText;
                    if (_plot.ZoomFactor > 1.0001)
                        settings += "    " + PreviewWindowToolbar.FormatZoomLabel(null, false, _plot.ZoomFactor);
                    if (_plot.LevelZoomFactor > 1.0001)
                        settings += "    " + _plot.LevelRangeText;
                    dc.DrawText(Crisp(settings, _fontFamily, Theme.Brush("TextDim"),
                        Math.Max(9.0, _fontSize - 1.0), weight), new Point(sideMargin, headerHeight + 6.0));

                    dc.PushTransform(new TranslateTransform(sideMargin, plotTop));
                    _plot.DrawForExport(dc, 1.0, new Size(plotWidth, plotHeight));
                    dc.Pop();

                    dc.DrawRectangle(Theme.Brush("Line"), null, new Rect(0, footerTop, targetWidth, 1.0));
                    double readoutSize = Math.Max(9.0, _fontSize - 1.0);
                    if (!string.IsNullOrWhiteSpace(_cursorReadout.Text))
                        dc.DrawText(Crisp(_cursorReadout.Text, "Consolas", Theme.Brush("Text"), readoutSize, FontWeights.Normal),
                            new Point(sideMargin, footerTop + 7.0));
                    if (!string.IsNullOrWhiteSpace(_peakReadout.Text))
                    {
                        FormattedText peak = Crisp(_peakReadout.Text, "Consolas", Theme.Brush("Text"), readoutSize, FontWeights.Normal);
                        dc.DrawText(peak, new Point(
                            Math.Round(Math.Max(sideMargin, targetWidth - sideMargin - peak.Width)), footerTop + 7.0));
                    }
                }

                var bitmap = new RenderTargetBitmap(targetWidth, targetHeight,
                    96, 96, PixelFormats.Pbgra32);
                bitmap.Render(visual);
                bitmap.Freeze();
                BitmapSource bgra = bitmap.Format == PixelFormats.Bgra32
                    ? bitmap
                    : (BitmapSource)new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
                pixels = new byte[checked(targetWidth * targetHeight * 4)];
                bgra.CopyPixels(pixels, targetWidth * 4, 0);
                exportBitmap = bitmap;
            }
            catch (Exception ex)
            {
                if (_owner != null)
                    _owner.LauncherMessageBox(DialogOwner, _savePngFailedText + "\n\n" + ex.Message,
                        Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            _exportInProgress = true;
            UpdateFrequencyToolbarStates();
            _status.Text = string.Format(CultureInfo.CurrentCulture, _savingPngFormat,
                Path.GetFileName(dialog.FileName));
            _status.ToolTip = null;
            _progress.Visibility = Visibility.Collapsed;
            _status.Visibility = Visibility.Visible;
            string destination = dialog.FileName;
            try
            {
                string encodeError = null;
                bool encoded = await Task.Run(() =>
                    _owner.TryEncodeFrequencyAnalysisPng(pixels, targetWidth, targetHeight,
                        destination, _exePath, _tempDirectoryOverride, out encodeError));
                if (!encoded)
                {
                    // Keep the same lossless WPF fallback as Real-Time Preview if AW.exe
                    // is unavailable or its shared PNG encoder fails.
                    using (var file = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        var encoder = new PngBitmapEncoder();
                        encoder.Frames.Add(BitmapFrame.Create(exportBitmap));
                        encoder.Save(file);
                    }
                }
                _status.Text = string.Format(CultureInfo.CurrentCulture, _savedPngFormat,
                    Path.GetFileName(destination));
                _status.ToolTip = destination;
            }
            catch (Exception ex)
            {
                if (_owner != null)
                    _owner.LauncherMessageBox(DialogOwner, _savePngFailedText + "\n\n" + ex.Message,
                        Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                _status.Text = _readyText;
            }
            finally
            {
                _exportInProgress = false;
                UpdateFrequencyToolbarStates();
            }
        }

        private async void ExportSpectrumCsv()
        {
            if (_exportInProgress || _analysisInProgress || _closing || _plot == null) return;
            // Taken before the dialog: the file name and the data belong to the same track.
            Action<TextWriter> write = _plot.CreateCsvWriter();
            if (write == null) return;
            var dialog = new SaveFileDialog
            {
                Title = _exportCsvText,
                Filter = _csvFileText + " (*.csv)|*.csv",
                DefaultExt = ".csv",
                AddExtension = true,
                OverwritePrompt = true,
                FileName = Path.GetFileNameWithoutExtension(_sourcePath) + "_Frequency_Analysis.csv"
            };
            if (dialog.ShowDialog(DialogOwner) != true) return;

            string destination = dialog.FileName;
            _exportInProgress = true;
            UpdateFrequencyToolbarStates();
            try
            {
                await Task.Run(() =>
                {
                    using (var writer = new StreamWriter(destination, false, new UTF8Encoding(false)))
                        write(writer);
                });
                if (!_analysisInProgress)
                {
                    _status.Text = string.Format(CultureInfo.CurrentCulture, _savedCsvFormat,
                        Path.GetFileName(destination));
                    _status.ToolTip = destination;
                    _status.Visibility = Visibility.Visible;
                }
            }
            catch (Exception ex)
            {
                if (_owner != null)
                    _owner.LauncherMessageBox(DialogOwner, _saveCsvFailedText + "\n\n" + ex.Message,
                        Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                _exportInProgress = false;
                UpdateFrequencyToolbarStates();
            }
        }

        // Equal-tempered note name, A4 = 440 Hz, e.g. " (E10)".
        private static string FormatNote(double frequency)
        {
            if (frequency <= 0.0 || double.IsNaN(frequency) || double.IsInfinity(frequency)) return string.Empty;
            int midi = (int)Math.Round(69.0 + 12.0 * Math.Log(frequency / 440.0, 2.0));
            string[] names = { "C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B" };
            int index = ((midi % 12) + 12) % 12;
            int octave = (int)Math.Floor(midi / 12.0) - 1;
            return " (" + names[index] + octave.ToString(CultureInfo.InvariantCulture) + ")";
        }

        private static string FormatFrequency(double frequency)
        {
            if (frequency >= 1000.0)
                return (frequency / 1000.0).ToString(frequency >= 10000 ? "0.00" : "0.000", CultureInfo.InvariantCulture) + " kHz";
            return frequency.ToString("0.0", CultureInfo.InvariantCulture) + " Hz";
        }

        public void ApplyFontSettings(string family, double size, bool bold)
        {
            _fontFamily = string.IsNullOrWhiteSpace(family) ? "Segoe UI" : family;
            _fontSize = Math.Max(9.0, Math.Min(24.0, size));
            _fontBold = bold;
            FontFamily = new FontFamily(_fontFamily);
            FontSize = _fontSize;
            FontWeight = _fontBold ? FontWeights.SemiBold : FontWeights.Normal;
            if (_plot != null) _plot.ApplyFontSettings(_fontFamily, _fontSize, _fontBold);
            foreach (TextBlock label in _toolbarLabels)
            {
                label.FontFamily = FontFamily;
                label.FontSize = _fontSize;
                label.FontWeight = FontWeight;
            }
            if (_addButton != null)
            {
                _addButton.FontFamily = FontFamily;
                _addButton.FontSize = _fontSize;
                _addButton.FontWeight = FontWeight;
                _addButton.Height = Math.Max(32.0, Math.Ceiling(_fontSize * 1.75));
            }
            if (_clearButton != null)
            {
                _clearButton.FontFamily = FontFamily;
                _clearButton.FontSize = _fontSize;
                _clearButton.FontWeight = FontWeight;
                _clearButton.Height = Math.Max(32.0, Math.Ceiling(_fontSize * 1.75));
            }
            if (_navigation != null) _navigation.ApplyFontSettings(_fontFamily, _fontSize, _fontBold);
            if (_dropTarget != null) _dropTarget.ApplyFontSettings(_fontFamily, _fontSize, _fontBold);
            if (_exportButton != null)
            {
                _exportButton.FontFamily = FontFamily;
                _exportButton.FontSize = _fontSize;
                _exportButton.FontWeight = FontWeight;
                _exportButton.Height = Math.Max(32.0, Math.Ceiling(_fontSize * 1.75));
            }
            if (_csvButton != null)
            {
                _csvButton.FontFamily = FontFamily;
                _csvButton.FontSize = _fontSize;
                _csvButton.FontWeight = FontWeight;
                _csvButton.Height = Math.Max(32.0, Math.Ceiling(_fontSize * 1.75));
            }
            foreach (Button iconButton in new[] { _levelZoomInButton, _levelZoomOutButton })
            {
                if (iconButton == null) continue;
                iconButton.FontSize = _fontSize;
                iconButton.Height = Math.Max(32.0, Math.Ceiling(_fontSize * 1.75));
            }
            foreach (Button zoomButton in new[] { _zoomOutButton, _zoomInButton, _fitButton })
            {
                if (zoomButton == null) continue;
                zoomButton.FontFamily = FontFamily;
                zoomButton.FontSize = _fontSize;
                zoomButton.FontWeight = FontWeight;
                zoomButton.Height = Math.Max(32.0, Math.Ceiling(_fontSize * 1.75));
            }
            if (_status != null)
            {
                _status.FontFamily = FontFamily;
                _status.FontSize = _fontSize;
                _status.FontWeight = FontWeight;
            }
            if (_zoomLabel != null)
            {
                _zoomLabel.FontFamily = FontFamily;
                _zoomLabel.FontSize = _fontSize;
                _zoomLabel.FontWeight = FontWeight;
            }
            foreach (ComboBox combo in new[] { _fftCombo, _scaleCombo, _channelCombo })
            {
                if (combo == null) continue;
                combo.FontFamily = FontFamily;
                combo.FontSize = _fontSize;
                combo.FontWeight = FontWeight;
            }
            if (_fftCombo != null)
                _fftCombo.Width = Math.Max(112.0, _fontSize * 4.0 + 36.0);
            if (_scaleCombo != null)
                _scaleCombo.Width = ComboWidthFor(132, _logLabel, _linearLabel);
            if (_channelCombo != null)
                _channelCombo.Width = ComboWidthFor(132, _combinedLabel, _leftLabel, _rightLabel);
            if (_cursorReadout != null)
            {
                _cursorReadout.FontSize = Math.Max(10.0, _fontSize - 1.0);
                _cursorReadout.FontWeight = _fontBold ? FontWeights.SemiBold : FontWeights.Normal;
                _peakReadout.FontSize = Math.Max(10.0, _fontSize - 1.0);
                _peakReadout.FontWeight = _fontBold ? FontWeights.SemiBold : FontWeights.Normal;
            }
            if (_status != null)
                PreviewWindowToolbar.UpdateFooterSlotHeight(_status);
            if (_windowChrome != null)
                _windowChrome.ApplyFontSettings(_fontFamily, _fontSize, _fontBold);
            UpdateMinWidthForBars();
        }

        private void UpdateMinWidthForBars()
        {
            double min = MinWidth;
            if (_toolbarPanel != null) min = PreviewWindowToolbar.RequiredWindowWidth(_toolbarPanel, min);
            if (_bottomBarPanel != null) min = PreviewWindowToolbar.RequiredWindowWidth(_bottomBarPanel, min);
            MinWidth = min;
            // In full screen the normal window is behind the host and keeps its size.
            if (!IsFullScreen && WindowState == WindowState.Normal && Width < MinWidth) Width = MinWidth;
        }

        public void StartSession(string sourcePath)
        {
            if (_closing || string.IsNullOrWhiteSpace(sourcePath)) return;
            _sourcePath = sourcePath;
            Title = _windowTitle + " - " + Path.GetFileName(_sourcePath);
            if (_dropTarget != null) _dropTarget.SetEmptyStateVisible(false);
            _plot.ResetZoom();
            _plot.SetSpectrum(null);
            _status.ToolTip = null;
            _cursorReadout.Text = string.Empty;
            _cursorReadout.Visibility = Visibility.Collapsed;
            _peakReadout.Text = string.Empty;
            _peakReadout.Visibility = Visibility.Collapsed;
            UpdateFrequencyToolbarStates();
            if (IsVisible) StartSpectrumLoadImmediately();
        }

        // Clear in place like Real-Time Preview: invalidate the current session,
        // stop AW.exe asynchronously, remove the spectrum, and keep the window open.
        public void ResetToEmpty()
        {
            if (_closing || !IsVisible || _exportInProgress || _dropResolutionInProgress ||
                string.IsNullOrWhiteSpace(_sourcePath)) return;

            Interlocked.Increment(ref _sessionGeneration);
            _fftReloadTimer.Stop();
            QueueCurrentProcessStop();

            _sourcePath = string.Empty;
            Title = _windowTitle;
            _analysisInProgress = false;
            _plot.ResetZoom();
            _plot.SetSpectrum(null);
            _cursorReadout.Text = string.Empty;
            _cursorReadout.Visibility = Visibility.Collapsed;
            _peakReadout.Text = string.Empty;
            _peakReadout.Visibility = Visibility.Collapsed;
            _progress.IsIndeterminate = false;
            _progress.Visibility = Visibility.Collapsed;
            _status.Text = _clearedText;
            _status.ToolTip = null;
            _status.Visibility = string.IsNullOrWhiteSpace(_clearedText)
                ? Visibility.Collapsed : Visibility.Visible;
            if (_dropTarget != null) _dropTarget.SetEmptyStateVisible(true);
            UpdateFrequencyToolbarStates();
        }

        private void UpdatePlotView()
        {
            if (_plot == null) return;
            _plot.SetView(_scaleCombo.SelectedIndex == 1, Math.Max(0, _channelCombo.SelectedIndex));
            if (_cursorReadout != null) _cursorReadout.Text = string.Empty;
            if (_peakReadout != null)
            {
                _peakReadout.Text = string.Empty;
                _peakReadout.Visibility = Visibility.Collapsed;
            }
        }

        private Task StopCurrentProcessAsync()
        {
            Process process = null;
            lock (_processLock)
            {
                process = _process;
                _process = null;
            }
            if (process == null) return Task.CompletedTask;

            // Process-tree termination can take seconds on Windows. Keep it off the
            // Dispatcher thread so changing FFT size or closing the window stays responsive.
            return Task.Run(() =>
            {
                try { MainWindow.StopPreviewProcess(process); }
                catch
                {
                    try { if (!process.HasExited) process.Kill(); } catch { }
                }
            });
        }

        private void QueueCurrentProcessStop()
        {
            Task next = StopCurrentProcessAsync();
            Task previous = _pendingStopTask;
            _pendingStopTask = previous == null || previous.IsCompleted
                ? next : Task.WhenAll(previous, next);
        }

        private void UpdateFrequencyToolbarStates()
        {
            if (_addButton != null)
                _addButton.IsEnabled = CanAddSource;
            if (_clearButton != null)
                _clearButton.IsEnabled = CanClearSource;
            // Not blocked during an analysis: a slow track can be skipped.
            if (_navigation != null) _navigation.SetBlocked(_exportInProgress || _dropResolutionInProgress);
            if (_exportButton != null)
                _exportButton.IsEnabled = _plot != null && _plot.HasSpectrum && !_analysisInProgress && !_exportInProgress;
            if (_csvButton != null)
                _csvButton.IsEnabled = _plot != null && _plot.HasSpectrum && !_analysisInProgress && !_exportInProgress;
            UpdateZoomUi();
        }

        internal void SetNavigation(TrackNavigationState state)
        {
            if (_closing || _navigation == null) return;
            bool appeared = state.Visible && !_navigation.IsAvailable;
            _navigation.SetState(state);
            UpdateFrequencyToolbarStates();
            if (appeared) UpdateMinWidthForBars();
        }

        private void FrequencyAnalysisWindow_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (_closing) return;
            // Left / Right page through the launcher's list, unless a drop-down list is open.
            if ((e.Key == Key.Left || e.Key == Key.Right) && Keyboard.Modifiers == ModifierKeys.None &&
                _navigation != null && _navigation.IsAvailable &&
                !_fftCombo.IsDropDownOpen && !_scaleCombo.IsDropDownOpen && !_channelCombo.IsDropDownOpen)
            {
                if (!e.IsRepeat) _navigation.Request(e.Key == Key.Left ? -1 : 1);
                e.Handled = true;
                return;
            }
            // Home / End jump to the first / last track of the list.
            if ((e.Key == Key.Home || e.Key == Key.End) && Keyboard.Modifiers == ModifierKeys.None &&
                _navigation != null && _navigation.IsAvailable &&
                !_fftCombo.IsDropDownOpen && !_scaleCombo.IsDropDownOpen && !_channelCombo.IsDropDownOpen)
            {
                if (!e.IsRepeat) _navigation.Request(e.Key == Key.Home ? int.MinValue : int.MaxValue);
                e.Handled = true;
                return;
            }
            if (e.Key == Key.O && Keyboard.Modifiers == ModifierKeys.Control && !e.IsRepeat)
            {
                if (CanAddSource)
                {
                    AddRequested?.Invoke();
                    e.Handled = true;
                }
            }
            else if ((e.Key == Key.D0 || e.Key == Key.NumPad0) && Keyboard.Modifiers == ModifierKeys.None &&
                     _plot != null && _plot.HasSpectrum && !(Keyboard.FocusedElement is ComboBox))
            {
                _plot.ResetZoom();
                e.Handled = true;
            }
        }

        private void ShowAnalysisPending()
        {
            _analysisInProgress = true;
            _status.ToolTip = null;
            _status.Visibility = Visibility.Collapsed;
            // The progress bar spans the whole footer slot: no cursor/peak text may stay under it.
            _cursorReadout.Text = string.Empty;
            _cursorReadout.Visibility = Visibility.Collapsed;
            _peakReadout.Text = string.Empty;
            _peakReadout.Visibility = Visibility.Collapsed;
            _progress.Visibility = Visibility.Visible;
            _progress.IsIndeterminate = true;
            UpdateFrequencyToolbarStates();
        }

        private void ShowAnalysisResult(string text, string tooltip)
        {
            _progress.Visibility = Visibility.Collapsed;
            _status.Text = text ?? string.Empty;
            _status.ToolTip = string.IsNullOrWhiteSpace(tooltip) ? null : tooltip;
            _status.Visibility = Visibility.Visible;
        }

        private void ScheduleSpectrumReload()
        {
            if (_closing || string.IsNullOrWhiteSpace(_sourcePath)) return;
            Interlocked.Increment(ref _sessionGeneration); // discard any in-flight result immediately
            _fftReloadTimer.Stop();
            QueueCurrentProcessStop();
            ShowAnalysisPending();
            _fftReloadTimer.Start();
        }

        private void StartSpectrumLoadImmediately()
        {
            if (_closing || string.IsNullOrWhiteSpace(_sourcePath)) return;
            _fftReloadTimer.Stop();
            int generation = Interlocked.Increment(ref _sessionGeneration);
            QueueCurrentProcessStop();
            ShowAnalysisPending();
            Task stopTask = _pendingStopTask ?? Task.CompletedTask;
            // Intentional fire-and-forget: keep the UI responsive while the spectrum is loaded.
            _ = LoadSpectrumAsync(generation, stopTask);
        }

        private async void OnFftReloadTimerTick(object sender, EventArgs e)
        {
            _fftReloadTimer.Stop();
            int generation = Volatile.Read(ref _sessionGeneration);
            Task stopTask = _pendingStopTask ?? Task.CompletedTask;
            await LoadSpectrumAsync(generation, stopTask);
        }

        private async Task LoadSpectrumAsync(int generation, Task stopTask)
        {
            if (_closing || string.IsNullOrWhiteSpace(_sourcePath)) return;
            int cacheGeneration = Volatile.Read(ref _frequencyCacheGeneration);

            bool warmStarted = false;

            try
            {
                try { await stopTask; } catch { }
                if (_closing || generation != Volatile.Read(ref _sessionGeneration))
                {
                    return;
                }

                _plot.SetSpectrum(null);
                _cursorReadout.Text = "";
                _cursorReadout.Visibility = Visibility.Collapsed;
                _peakReadout.Text = string.Empty;
                _peakReadout.Visibility = Visibility.Collapsed;
                int fftSize = 16384;
                int.TryParse((_fftCombo.SelectedItem as string ?? "16384").Replace(",", ""),
                    NumberStyles.Integer, CultureInfo.InvariantCulture, out fftSize);
                string cacheKey = BuildFrequencyCacheKey(_sourcePath, fftSize);
                FrequencySpectrumData cached = TryGetCachedSpectrum(cacheKey);
                if (cached != null)
                {
                    _plot.SetSpectrum(cached);
                    UpdatePlotView();
                    ShowAnalysisResult(_readyText + ", " +
                        string.Format(CultureInfo.CurrentCulture, _windowsFormat, cached.WindowCount), _descriptionText);
                    _analysisInProgress = false;
                    UpdateFrequencyToolbarStates();
                    return;
                }

                // Each attempt may offer the Takc.exe prompt once.
                if (_owner != null) _owner.ResetTakcRequiredNotice();

                var psi = new ProcessStartInfo
                {
                    FileName = _exePath,
                    Arguments = "--frequency-analysis " + MainWindow.QuoteArgument(_sourcePath) + " " +
                        fftSize.ToString(CultureInfo.InvariantCulture),
                    WorkingDirectory = Path.GetDirectoryName(_exePath),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardErrorEncoding = Encoding.UTF8
                };
                MainWindow.ApplyTempDirectoryEnvironment(psi, _tempDirectoryOverride);

                Process warmProcess;
                warmStarted = AwWarmPool.TryStartSession(AwWarmKind.Light, _exePath,
                    _tempDirectoryOverride, psi.Arguments, out warmProcess);
                Process process = warmStarted ? warmProcess : new Process { StartInfo = psi };
                try
                {
                    if (!warmStarted && !process.Start())
                        throw new InvalidOperationException("Process.Start returned false.");
                    lock (_processLock) _process = process;

                    Task<string> stderrTask = process.StandardError.ReadToEndAsync();
                    Task<FrequencySpectrumData> readTask = Task.Run(() => ReadSpectrum(process.StandardOutput.BaseStream));
                    Task waitTask = Task.Run(() => process.WaitForExit());

                    FrequencySpectrumData data = null;
                    Exception readError = null;
                    try { data = await readTask; }
                    catch (Exception ex)
                    {
                        readError = ex;
                        try { await Task.Run(() => MainWindow.StopPreviewProcess(process)); }
                        catch { try { if (!process.HasExited) process.Kill(); } catch { } }
                    }
                    if (readError != null)
                        await Task.WhenAny(waitTask, Task.Delay(5000));
                    else
                        await waitTask;

                    string stderr = "";
                    try
                    {
                        Task finishedFirst = await Task.WhenAny(stderrTask,
                            Task.Delay(readError != null ? 3000 : Timeout.Infinite));
                        if (ReferenceEquals(finishedFirst, stderrTask)) stderr = await stderrTask;
                    }
                    catch { }

                    if (_closing || generation != Volatile.Read(ref _sessionGeneration))
                    {
                        return;
                    }

                    // AW.exe tells the launcher on stderr when FFmpeg rejected a TAK stream type and no
                    // Takc.exe is available (the same marker Real-Time Preview handles). Offer the file
                    // picker through the launcher's existing prompt and keep the marker out of the error text.
                    const string takRequiredMarker = "AW_TAK_REQUIRED|";
                    if (!string.IsNullOrEmpty(stderr) && stderr.IndexOf(takRequiredMarker, StringComparison.Ordinal) >= 0)
                    {
                        var keptLines = new System.Collections.Generic.List<string>();
                        string takSource = null;
                        foreach (string stderrLine in stderr.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
                        {
                            if (stderrLine.StartsWith(takRequiredMarker, StringComparison.Ordinal))
                            {
                                if (takSource == null) takSource = stderrLine.Substring(takRequiredMarker.Length).Trim();
                            }
                            else
                            {
                                keptLines.Add(stderrLine);
                            }
                        }
                        stderr = string.Join(Environment.NewLine, keptLines);
                        if (takSource != null && _owner != null) _owner.ShowTakcRequiredWarning(takSource);
                    }

                    if (readError != null || process.ExitCode != 0)
                    {
                        string detail = !string.IsNullOrWhiteSpace(stderr) ? stderr.Trim() :
                            (readError == null ? "AW.exe exited with code " + process.ExitCode + "." : readError.Message);
                        ShowAnalysisResult(_failedText + " " + detail, detail);
                        return;
                    }

                    StoreCachedSpectrum(cacheKey, data, cacheGeneration);
                    _plot.SetSpectrum(data);
                    UpdatePlotView();
                    _exportButton.IsEnabled = true;
                    ShowAnalysisResult(_readyText + ", " +
                        string.Format(CultureInfo.CurrentCulture, _windowsFormat, data.WindowCount), _descriptionText);
                }
                finally
                {
                    lock (_processLock)
                    {
                        if (ReferenceEquals(_process, process)) _process = null;
                    }
                    try { process.Dispose(); } catch { }
                    if (!_closing && generation == Volatile.Read(ref _sessionGeneration))
                    {
                        _analysisInProgress = false;
                        UpdateFrequencyToolbarStates();
                    }
                }
            }
            catch (Exception ex)
            {
                if (!_closing && generation == Volatile.Read(ref _sessionGeneration))
                {
                    ShowAnalysisResult(_failedText + " " + ex.Message, ex.ToString());
                    _analysisInProgress = false;
                    UpdateFrequencyToolbarStates();
                }
            }
        }

        private static FrequencySpectrumData ReadSpectrum(Stream stream)
        {
            using (var reader = new BinaryReader(stream, Encoding.UTF8, true))
            {
                byte[] magic = reader.ReadBytes(4);
                if (magic.Length != 4 || magic[0] != (byte)'A' || magic[1] != (byte)'W' ||
                    magic[2] != (byte)'F' || magic[3] != (byte)'A')
                    throw new InvalidDataException("Invalid frequency-analysis protocol magic.");
                ushort version = reader.ReadUInt16();
                int sampleRate = reader.ReadInt32();
                int fftSize = reader.ReadInt32();
                int channels = reader.ReadInt32();
                int bins = reader.ReadInt32();
                int windows = reader.ReadInt32();
                if (version != 1 || sampleRate <= 0 || channels != 2 ||
                    (fftSize != 1024 && fftSize != 2048 && fftSize != 4096 && fftSize != 8192 && fftSize != 16384 && fftSize != 32768 && fftSize != 65536) ||
                    bins != fftSize / 2 + 1 || windows <= 0)
                    throw new InvalidDataException("Invalid frequency-analysis protocol header.");

                var left = new float[bins];
                var right = new float[bins];
                for (int i = 0; i < bins; i++)
                {
                    left[i] = reader.ReadSingle();
                    if (float.IsNaN(left[i]) || float.IsInfinity(left[i]))
                        throw new InvalidDataException("Frequency-analysis data contains an invalid left-channel value.");
                }
                for (int i = 0; i < bins; i++)
                {
                    right[i] = reader.ReadSingle();
                    if (float.IsNaN(right[i]) || float.IsInfinity(right[i]))
                        throw new InvalidDataException("Frequency-analysis data contains an invalid right-channel value.");
                }
                return new FrequencySpectrumData
                {
                    SampleRate = sampleRate,
                    FftSize = fftSize,
                    WindowCount = windows,
                    LeftDb = left,
                    RightDb = right
                };
            }
        }
    }
}
