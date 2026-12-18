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
    // Binary AWSP receiver and live WPF surface. This runs in a separate AW.exe process;
    // it never touches the normal @TRACK_* text stream or writes preview images to disk.
    internal sealed class SpectrogramPreviewWindow : Window
    {
        // Launcher-styled warning window supplied by MainWindow (window, text, caption).
        internal Action<Window, string, string> ShowWarning;
        private const int ProtocolHeaderSize = 12;
        private const int MaxPayloadBytes = 256 * 1024 * 1024;

        private string _sourcePath;
        private readonly Func<string, string> _localize;
        private readonly Action<string> _takcRequiredCallback;
        private string T(string key) { return _localize == null ? key : _localize(key); }
        private readonly string _windowTitle;
        private readonly string _previewClearedText;
        private readonly string _finishedText;
        private readonly string _failedText;
        private readonly Image _image;
        private readonly ScrollViewer _imageScroll;
        private Grid _root;
        private Border _statusBorder;
        private Border _titleDivider;
        private readonly ScaleTransform _imageScale;
        private readonly TextBlock _status;
        private TextBlock _zoomLabel;
        private TextBlock _bitrateStatusText;
        private string _fitText = "Fit";
        private Button _addButton;
        private Button _clearButton;
        private Button _zoomOutButton;
        private Button _zoomInButton;
        private Button _fitButton;
        private Button _nativeSizeButton;
        private readonly List<Button> _toolbarButtons = new List<Button>();
        // Shared Fit / 100% / zoom-step rules. Manual zoom-out stops at 100%; Fit alone may go lower.
        private const double MinZoomFactor = PreviewZoom.Min;
        private const double NativeZoomFactor = 1.0;
        private const double MaxZoomFactor = PreviewZoom.Max;
        private const double ZoomFactorEpsilon = PreviewZoom.Epsilon;
        private bool _fitToWindow = true;
        private double _zoomFactor = 1.0;
        private double _fitZoomFactor = 1.0;
        private double _renderedZoomFactor = 1.0;
        private bool _fullResolutionZoomSupported;
        private int _nextViewRequestId;
        private volatile int _latestViewRequestId = -1;
        private readonly object _processLock = new object();
        private int _sessionGeneration;

        private Process _process;
        private volatile bool _closing;
        private bool _dropResolutionInProgress;
        private volatile bool _pngSaveInProgress;
        private volatile bool _gotDone;
        private volatile bool _gotError;
        private string _lastStderr = "";
        private string _exePath;
        private string _baseArguments;
        private string _tempDirectoryOverride;
        // Current "PNG optimization via oxipng" launcher setting; read when Save PNG runs, so a change in
        // Settings applies without reopening the preview.
        public Func<bool> PngOptimizationEnabled;
        private PreviewWindowChrome _windowChrome;
        private PreviewAudioDropTarget _dropTarget;
        private DockPanel _toolbarPanel;
        private string _fontFamily = "Segoe UI";
        private double _fontSize = 13.0;
        private bool _fontBold;
        private readonly string _savePngText;
        private readonly string _pngImageText;
        private readonly string _savePngFailedText;
        private readonly string _zoomUnavailableText;
        private readonly string _showFrequencyGuidesText;
        private readonly string _frequencyGuidesButtonText;
        private readonly string _averageModeText;
        private readonly string _averageModeTooltip;
        private readonly ProgressBar _preparationProgress;
        private Button _savePngButton;
        private Button _guideLinesButton;
        private Button _averageModeButton;
        private bool _averageModeEnabled;
        private bool _averageUpdatePending;

        // "Remember" toolbar toggle: while on, the Frequency guides / Average choices are kept in the
        // launcher settings and applied to every spectrogram opened afterwards (also after a restart).
        private Button _rememberButton;
        private bool _rememberOptions;
        private bool _rememberedGuides;
        private bool _rememberedAverage;
        // Reduction the running AW process was started with; it cannot change without the raw cache.
        private bool _sessionStartedAverage;
        // (remember, guides, average) after any change the launcher should persist.
        public event Action<bool, bool, bool> RememberedOptionsChanged;
        private bool StartAverage { get { return _rememberOptions && _rememberedAverage; } }
        private bool StartGuides { get { return _rememberOptions && _rememberedGuides; } }
        private readonly Grid _imageHost;
        private readonly Canvas _guideOverlay;
        // Mouse panning for the live spectrogram surface. Cursor/input are handled
        // at the ScrollViewer level because the Image is the hit-test target while
        // the guide overlay is intentionally non-hit-testable.
        private bool _isPanningImage;
        private bool _panCursorRefreshPending;
        private Point _panOrigin;
        private double _panStartHorizontalOffset;
        private double _panStartVerticalOffset;
        private QueryCursorEventHandler _imageQueryCursorHandler;
        private int _sampleRate;
        private bool _guideLinesVisible;
        private string _codecName = "";
        private double? _streamBitrateKbps;
        private double? _fileBitrateKbps;
        private string _bitrateBasis = "file";
        private int _protocolVersion = 2;
        private bool _fullResolutionViewPending;
        private bool _zoomUnavailable;
        private volatile int _lastAnalysisProgress;

        private bool _headerRead;
        private int _backgroundWidth;
        private int _backgroundHeight;
        private int _plotX;
        private int _plotY;
        private int _plotWidth;
        private int _plotHeight;
        // Exact subpixel Matplotlib axes bounds for frequency-guide placement.
        // The integer _plot* fields above remain the raster-write rectangle.
        private double _guidePlotX;
        private double _guidePlotY;
        private double _guidePlotWidth;
        private double _guidePlotHeight;
        private double _baseGuidePlotX;
        private double _baseGuidePlotY;
        private double _baseGuidePlotWidth;
        private double _baseGuidePlotHeight;
        private byte[] _palette;
        private WriteableBitmap _bitmap;
        private int _lastFrameSequence = -1;
        private int _finalFrameSequence = -1;
        private bool _finalFrameReceived;
        private bool _edgeReceived;

        public string SourcePath { get { return _sourcePath; } }
        public event Action AddRequested;
        public event Action ClearRequested;
        public event Action<string[]> FilesDropped;

        public bool BeginDropResolution()
        {
            if (_closing || !IsVisible || _dropResolutionInProgress ||
                (!_gotDone && !_gotError && !string.IsNullOrWhiteSpace(_sourcePath)) ||
                _fullResolutionViewPending || _averageUpdatePending) return false;
            _dropResolutionInProgress = true;
            UpdatePreviewToolbarStates();
            return true;
        }

        public void EndDropResolution()
        {
            if (!_dropResolutionInProgress) return;
            _dropResolutionInProgress = false;
            if (!_closing && IsVisible) UpdatePreviewToolbarStates();
        }

        public SpectrogramPreviewWindow(string sourcePath, string windowTitle,
                                         string finishedText, string failedText,
                                         string addText, string clearText, string clearedText,
                                         string savePngText, string pngImageText, string savePngFailedText,
                                         string fitText, string fitTooltip,
                                         string zoomOutTooltip, string zoomInTooltip, string nativeSizeTooltip,
                                         string zoomUnavailableText, string showFrequencyGuidesText,
                                         string frequencyGuidesButtonText, string frequencyGuidesTooltip,
                                         string averageModeText,
                                         string averageModeTooltip,
                                         string tempDirectoryOverride,
                                         string fullScreenText, string exitFullScreenText,
                                         string fontFamily, double fontSize, bool fontBold,
                                         string dropFilesHint, Func<string, string> localize,
                                         Action<string> takcRequiredCallback,
                                         bool rememberOptions = false, bool rememberedGuides = false,
                                         bool rememberedAverage = false)
        {
            _localize = localize;
            _rememberOptions = rememberOptions;
            _rememberedGuides = rememberedGuides;
            _rememberedAverage = rememberedAverage;
            _takcRequiredCallback = takcRequiredCallback;
            _sourcePath = sourcePath;
            _fontFamily = string.IsNullOrWhiteSpace(fontFamily) ? "Segoe UI" : fontFamily;
            _fontSize = fontSize;
            _fontBold = fontBold;
            _windowTitle = windowTitle ?? "View spectrogram";
            _previewClearedText = clearedText;
            _finishedText = finishedText;
            _failedText = failedText;
            _savePngText = savePngText;
            _pngImageText = pngImageText;
            _savePngFailedText = savePngFailedText;
            _fitText = fitText;
            _zoomUnavailableText = zoomUnavailableText;
            _showFrequencyGuidesText = showFrequencyGuidesText;
            _frequencyGuidesButtonText = frequencyGuidesButtonText;
            _averageModeText = averageModeText;
            _averageModeTooltip = averageModeTooltip;
            _tempDirectoryOverride = tempDirectoryOverride ?? "";

            Title = string.IsNullOrWhiteSpace(sourcePath)
                ? _windowTitle
                : _windowTitle + " - " + Path.GetFileName(sourcePath);
            // Stable default size for the Real-Time preview window.
            Width = 1340;
            Height = 850;
            MinWidth = 900;
            MinHeight = 560;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = Theme.BrushOr("PreviewBg", "Bg");
            Foreground = Theme.Brush("Text");
            UseLayoutRounding = true;
            SnapsToDevicePixels = true;

            _root = new Grid { Background = Theme.BrushOr("PreviewBg", "Bg") };
            var root = _root;
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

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

            Button MakeZoomButton(string label, string tooltip, double minWidth)
            {
                var button = PreviewWindowToolbar.CreateButton(label, tooltip, minWidth,
                    fontFamily, fontSize, fontBold);
                controls.Children.Add(button);
                _toolbarButtons.Add(button);
                button.IsEnabled = false;
                return button;
            }

            _addButton = MakeZoomButton("+ " + addText, addText + " (Ctrl+O)", 82);
            _addButton.Click += (s, e) => AddRequested?.Invoke();
            _clearButton = MakeZoomButton(clearText, clearText, 68);
            _clearButton.Click += (s, e) => ClearRequested?.Invoke();
            _zoomOutButton = MakeZoomButton("−", zoomOutTooltip, 36);
            _zoomOutButton.Click += (s, e) => ChangeZoom(1.0 / 1.15);
            _zoomInButton = MakeZoomButton("+", zoomInTooltip, 36);
            _zoomInButton.Click += (s, e) => ChangeZoom(1.15);
            UpdateZoomButtonStates();
            _fitButton = MakeZoomButton(fitText, fitTooltip + " (0)", 58);
            _fitButton.Click += (s, e) => FitImageToWindow();
            _nativeSizeButton = MakeZoomButton("100%", nativeSizeTooltip, 58);
            _nativeSizeButton.Click += (s, e) => SetZoom(1.0, false);

            _guideLinesButton = MakeZoomButton(_frequencyGuidesButtonText + " (G)",
                _showFrequencyGuidesText + " (G)", 104);
            _guideLinesButton.Click += (s, e) => ToggleGuidesByUser();
            SetFrequencyGuideLinesVisible(StartGuides);

            _averageModeButton = MakeZoomButton(_averageModeText + " (A)",
                _averageModeTooltip + " (A)", 96);
            _averageModeButton.Click += (s, e) => ToggleAverageByUser();
            _averageModeEnabled = StartAverage;
            UpdateAverageModeControls();

            string rememberLabel = _localize != null ? _localize("Remember") : "Remember";
            string rememberTip = _localize != null
                ? _localize("Keep the Frequency guides and Average choices for the next spectrograms and launches.")
                : "Keep the Frequency guides and Average choices for the next spectrograms and launches.";
            _rememberButton = MakeZoomButton(rememberLabel, rememberTip, 96);
            _rememberButton.Click += (s, e) => SetRememberOptions(!_rememberOptions);
            UpdateRememberButton();

            _savePngButton = MakeZoomButton(_savePngText, _savePngText + " (Ctrl+S)", 96);
            _savePngButton.Click += (s, e) => SaveCurrentImageAsPng();
            UpdatePreviewToolbarStates();

            toolbar.Children.Add(controls);
            _bitrateStatusText = new TextBlock
            {
                Text = "",
                Foreground = Theme.Brush("TextDim"),
                FontFamily = new FontFamily(fontFamily),
                FontSize = Math.Max(10.0, fontSize - 1.0),
                FontWeight = fontBold ? FontWeights.SemiBold : FontWeights.Normal,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextAlignment = TextAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right,
                Width = 440,
                Margin = new Thickness(12, 0, 2, 0)
            };
            DockPanel.SetDock(_bitrateStatusText, Dock.Right);
            toolbar.Children.Add(_bitrateStatusText);
            UpdateBitrateStatus();
            Grid.SetRow(toolbar, 0);
            root.Children.Add(toolbar);

            _imageScale = new ScaleTransform(1.0, 1.0);
            _image = new Image
            {
                Stretch = Stretch.None,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                SnapsToDevicePixels = true
            };
            RenderOptions.SetBitmapScalingMode(_image, BitmapScalingMode.HighQuality);

            // The overlay shares the image's coordinate space and transform, but is
            // not part of the BitmapSource. Guide lines therefore follow zoom/pan
            // and are deliberately excluded from Save PNG.
            _guideOverlay = new Canvas
            {
                IsHitTestVisible = false,
                SnapsToDevicePixels = true
            };
            _imageHost = new Grid
            {
                LayoutTransform = _imageScale,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            _imageHost.Children.Add(_image);
            _imageHost.Children.Add(_guideOverlay);

            _imageScroll = new ScrollViewer
            {
                Content = _imageHost,
                Padding = new Thickness(12),
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                CanContentScroll = false,
                Background = Theme.BrushOr("PreviewBg", "Bg")
            };
            Theme.ApplyScrollBars(_imageScroll);

            // Mouse panning is routed through the ScrollViewer, not the Image:
            // QueryCursor with handledEventsToo overrides child cursor choices,
            // while Preview events continue to work after the ScrollViewer captures
            // the mouse during a drag.
            _imageQueryCursorHandler = new QueryCursorEventHandler(ImageScroll_QueryCursor);
            _imageScroll.AddHandler(Mouse.QueryCursorEvent, _imageQueryCursorHandler, true);
            _imageScroll.PreviewMouseLeftButtonDown += ImageScroll_PreviewMouseLeftButtonDown;
            _imageScroll.PreviewMouseMove += ImageScroll_PreviewMouseMove;
            _imageScroll.PreviewMouseLeftButtonUp += ImageScroll_PreviewMouseLeftButtonUp;
            _imageScroll.LostMouseCapture += ImageScroll_LostMouseCapture;
            _imageScroll.ScrollChanged += ImageScroll_ScrollChanged;

            // Toolbar actions become available when the current spectrogram is complete.
            // A shared right-click menu is available on the image surface and toolbar.

            _imageScroll.PreviewMouseWheel += (s, e) =>
            {
                if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
                {
                    if (CanInteractWithZoom())
                        ChangeZoom(e.Delta > 0 ? 1.15 : 1.0 / 1.15);
                    e.Handled = true;
                }
            };
            _imageScroll.SizeChanged += (s, e) =>
            {
                if (_fitToWindow && !_closing)
                    Dispatcher.BeginInvoke(new Action(FitImageToWindow));
                UpdateImagePanCursor();
            };
            Grid.SetRow(_imageScroll, 1);
            root.Children.Add(_imageScroll);

            _statusBorder = new Border
            {
                Margin = new Thickness(0),
                Background = Theme.BrushOr("PreviewSurface", "Surface"),
                BorderBrush = Theme.BrushOr("PreviewLine", "Line"),
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(12, 7, 12, 7)
            };
            _status = new TextBlock
            {
                Text = string.Empty,
                Visibility = Visibility.Collapsed,
                Foreground = Theme.Brush("TextDim"),
                FontFamily = new FontFamily(fontFamily),
                FontSize = fontSize,
                FontWeight = fontBold ? FontWeights.SemiBold : FontWeights.Normal,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            _preparationProgress = new ProgressBar
            {
                Minimum = 0,
                Maximum = 100,
                Value = 0,
                Height = 4,
                VerticalAlignment = VerticalAlignment.Center,
                IsIndeterminate = true,
                Visibility = Visibility.Visible,
                Background = Theme.Brush("Line"),
                Foreground = Theme.Brush("Progress"),
                BorderThickness = new Thickness(0),
                SnapsToDevicePixels = true
            };
            // The footer keeps one fixed-height content slot. Progress and status
            // text occupy the same slot, so hiding the bar after completion cannot
            // change the ScrollViewer viewport or make the spectrogram jump in size.
            _zoomLabel = PreviewWindowToolbar.CreateZoomLabel(fontFamily, fontSize, fontBold);
            _zoomLabel.Visibility = Visibility.Collapsed;
            _statusBorder.Child = PreviewWindowToolbar.CreateFooterSlot(_status, _preparationProgress, _zoomLabel);
            Grid.SetRow(_statusBorder, 2);
            root.Children.Add(_statusBorder);
            _dropTarget = new PreviewAudioDropTarget(this, root, 1, dropFilesHint, fontFamily, fontSize, fontBold);
            _dropTarget.SetEmptyStateVisible(string.IsNullOrWhiteSpace(_sourcePath));
            _dropTarget.FilesDropped += paths => FilesDropped?.Invoke(paths);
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
            root.Children.Add(_titleDivider);
            Content = root;
            _windowChrome = PreviewWindowChrome.Attach(this, fullScreenText, exitFullScreenText,
                fontFamily, fontSize, fontBold, root, toolbar, _imageScroll, _imageHost, _image, _guideOverlay);
            MinWidth = PreviewWindowToolbar.RequiredWindowWidth(toolbar, MinWidth);

            Loaded += (s, e) =>
            {
                FitImageToWindow();
                UpdateImagePanCursor();
            };
            PreviewKeyDown += SpectrogramPreviewWindow_PreviewKeyDown;
            Closing += PreviewWindow_Closing;
            if (string.IsNullOrWhiteSpace(_sourcePath))
            {
                _preparationProgress.IsIndeterminate = false;
                _preparationProgress.Visibility = Visibility.Collapsed;
                _status.Text = clearedText ?? string.Empty;
                _status.Visibility = string.IsNullOrWhiteSpace(clearedText) ? Visibility.Collapsed : Visibility.Visible;
                _addButton.IsEnabled = true;
                _clearButton.IsEnabled = false;
            }
        }

        public void ApplyTheme()
        {
            Background = Theme.BrushOr("PreviewBg", "Bg");
            Foreground = Theme.Brush("Text");
            if (_root != null) _root.Background = Theme.BrushOr("PreviewBg", "Bg");
            if (_imageScroll != null) _imageScroll.Background = Theme.BrushOr("PreviewBg", "Bg");
            if (_statusBorder != null)
            {
                _statusBorder.Background = Theme.BrushOr("PreviewSurface", "Surface");
                _statusBorder.BorderBrush = Theme.BrushOr("PreviewLine", "Line");
            }
            if (_titleDivider != null) _titleDivider.Background = Theme.BrushOr("PreviewDivider", "LineStrong");
            if (_status != null) _status.Foreground = Theme.Brush("TextDim");
            if (_zoomLabel != null) _zoomLabel.Foreground = Theme.Brush("TextDim");
            if (_bitrateStatusText != null) _bitrateStatusText.Foreground = Theme.Brush("TextDim");
            if (_preparationProgress != null)
            {
                _preparationProgress.Background = Theme.Brush("Line");
                _preparationProgress.Foreground = Theme.Brush("Progress");
            }
            foreach (Button button in _toolbarButtons)
                PreviewWindowToolbar.ApplyButtonTheme(button);
            // ApplyButtonTheme resets the fill: restore the pressed look of the active toggles.
            ApplyToggleLook(_guideLinesButton, _guideLinesVisible);
            ApplyToggleLook(_averageModeButton, _averageModeEnabled);
            ApplyToggleLook(_rememberButton, _rememberOptions);
            if (_dropTarget != null) _dropTarget.ApplyTheme();
            Theme.ApplyScrollBars(_imageScroll);
        }

        public void ApplyFontSettings(string fontFamily, double fontSize, bool fontBold)
        {
            _fontFamily = string.IsNullOrWhiteSpace(fontFamily) ? "Segoe UI" : fontFamily;
            _fontSize = double.IsNaN(fontSize) || double.IsInfinity(fontSize) ? 13.0 : fontSize;
            _fontBold = fontBold;
            FontFamily = new FontFamily(_fontFamily);
            FontSize = _fontSize;
            FontWeight = _fontBold ? FontWeights.SemiBold : FontWeights.Normal;

            foreach (Button button in _toolbarButtons)
            {
                button.FontFamily = FontFamily;
                button.FontSize = _fontSize;
                button.FontWeight = FontWeight;
                button.Height = Math.Max(32.0, Math.Ceiling(_fontSize * 1.75));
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
            PreviewWindowToolbar.UpdateFooterSlotHeight(_status);
            if (_dropTarget != null)
                _dropTarget.ApplyFontSettings(_fontFamily, _fontSize, _fontBold);
            if (_windowChrome != null)
                _windowChrome.ApplyFontSettings(_fontFamily, _fontSize, _fontBold);
            if (_toolbarPanel != null)
                MinWidth = PreviewWindowToolbar.RequiredWindowWidth(_toolbarPanel, MinWidth);
        }

        private void ShowPreviewProgress(bool indeterminate, double value)
        {
            if (_closing) return;
            _status.Visibility = Visibility.Collapsed;
            _zoomLabel.Visibility = Visibility.Collapsed;
            _preparationProgress.IsIndeterminate = indeterminate;
            if (!indeterminate)
                _preparationProgress.Value = Math.Max(0.0, Math.Min(100.0, value));
            _preparationProgress.Visibility = Visibility.Visible;
        }

        private void ShowPreviewStatus(string text)
        {
            if (_closing) return;
            if (_dropTarget != null)
                _dropTarget.SetEmptyStateVisible(_image == null || _image.Source == null);
            _preparationProgress.IsIndeterminate = false;
            _preparationProgress.Visibility = Visibility.Collapsed;
            _zoomLabel.Visibility = Visibility.Visible;
            _status.Text = text ?? string.Empty;
            _status.Visibility = Visibility.Visible;
        }

        private bool IsSpectrogramAnalysisBusy()
        {
            bool initialAnalysis = !string.IsNullOrWhiteSpace(_sourcePath) && !_gotDone && !_gotError;
            return !_closing && (initialAnalysis || _dropResolutionInProgress ||
                _fullResolutionViewPending || _averageUpdatePending);
        }

        private bool CanInteractWithSpectrogram()
        {
            return !_closing && !IsSpectrogramAnalysisBusy() && _headerRead &&
                _image != null && _image.Source is BitmapSource;
        }

        // Zoom can be changed again while the previous full-resolution VIEW is
        // rendering. Each new request gets a newer id; stale responses are ignored.
        private bool CanInteractWithZoom()
        {
            bool initialAnalysis = !string.IsNullOrWhiteSpace(_sourcePath) && !_gotDone && !_gotError;
            return !_closing && !initialAnalysis && !_dropResolutionInProgress &&
                !_averageUpdatePending && _headerRead && _image != null &&
                _image.Source is BitmapSource;
        }

        private void UpdatePreviewToolbarStates()
        {
            bool busy = IsSpectrogramAnalysisBusy();
            bool viewReady = CanInteractWithSpectrogram();
            foreach (Button button in _toolbarButtons)
                if (button != null) button.IsEnabled = viewReady;

            // Source management is available in the empty window and after the
            // current render completes, but cannot replace a file mid-analysis.
            if (_addButton != null) _addButton.IsEnabled = !_closing && !busy;
            if (_clearButton != null)
                _clearButton.IsEnabled = !_closing && !busy && !string.IsNullOrWhiteSpace(_sourcePath);

            if (_savePngButton != null)
                _savePngButton.IsEnabled = viewReady && !_pngSaveInProgress;
            if (_guideLinesButton != null) _guideLinesButton.IsEnabled = viewReady;

            bool canAverage = viewReady && _fullResolutionZoomSupported;
            if (_averageModeButton != null) _averageModeButton.IsEnabled = canAverage;
            if (_fitButton != null) _fitButton.IsEnabled = viewReady;
            if (_nativeSizeButton != null) _nativeSizeButton.IsEnabled = viewReady;
            UpdateRememberButtonEnabled();
            UpdateZoomButtonStates();
        }

        private void SpectrogramPreviewWindow_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (_closing) return;
            ModifierKeys mods = Keyboard.Modifiers;

            // Ctrl+O = "+ Add"; available exactly when that button is (also with no image loaded yet).
            if (e.Key == Key.O && mods == ModifierKeys.Control)
            {
                if (!e.IsRepeat && _addButton != null && _addButton.IsEnabled)
                {
                    AddRequested?.Invoke();
                    e.Handled = true;
                }
                return;
            }

            // + and - remain responsive while a full-resolution render is pending.
            // A later click supersedes the earlier VIEW request via its request id.
            bool zoomMods = (mods & (ModifierKeys.Control | ModifierKeys.Alt)) == 0;
            if (zoomMods && (e.Key == Key.Add || e.Key == Key.OemPlus))
            {
                if (CanInteractWithZoom())
                {
                    ChangeZoom(PreviewZoom.Step); // repeat on hold is intended
                    e.Handled = true;
                }
                return;
            }
            if (zoomMods && (e.Key == Key.Subtract || e.Key == Key.OemMinus))
            {
                if (CanInteractWithZoom())
                {
                    ChangeZoom(1.0 / PreviewZoom.Step);
                    e.Handled = true;
                }
                return;
            }

            if (!CanInteractWithSpectrogram()) return;

            if (e.Key == Key.S && mods == ModifierKeys.Control)
            {
                if (!e.IsRepeat && _savePngButton != null && _savePngButton.IsEnabled)
                {
                    SaveCurrentImageAsPng();
                    e.Handled = true;
                }
                return;
            }

            // 0: Shift allowed (needed for "0" on some layouts), Ctrl and Alt are not.
            if (zoomMods && (e.Key == Key.D0 || e.Key == Key.NumPad0))
            {
                if (!e.IsRepeat && _fitButton != null && _fitButton.IsEnabled)
                    FitImageToWindow();
                e.Handled = true;
                return;
            }

            if (mods != ModifierKeys.None) return;
            if (e.Key == Key.G || e.Key == Key.A)
            {
                // Toggles: a held key must not flip the state repeatedly.
                if (!e.IsRepeat)
                {
                    if (e.Key == Key.G) ToggleGuidesByUser();
                    else ToggleAverageByUser();
                }
                e.Handled = true;
            }
        }

        // Toggle buttons (Frequency guides / Average / Remember) show "on" as a softly pressed look:
        // fill and border shift a little toward the theme's pressed colours. The button keeps its size
        // and the caption stays centred; off is the plain look of the neighbouring buttons.
        private static void SetToggleState(Button button, string label, bool on)
        {
            if (button == null) return;
            button.Content = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
            ApplyToggleLook(button, on);
        }

        private static void ApplyToggleLook(Button button, bool on)
        {
            if (button == null) return;

            Color raised, line, text;
            if (!Theme.TryGetColor("Raised", out raised) ||
                !Theme.TryGetColor("LineStrong", out line) ||
                !Theme.TryGetColor("Text", out text))
            {
                // All built-in palettes define these tokens; retain a safe normal-button fallback
                // for a future incomplete custom palette.
                button.Tag = "Off";
                button.Background = Theme.Fill("Raised");
                button.BorderBrush = Theme.Brush("LineStrong");
                return;
            }

            // Move the active fill and border slightly toward the theme's text colour.
            // This darkens the fill on light themes and lightens it on dark themes, keeping
            // the same restrained contrast in every palette without using the accent colour.
            Color activeFill = BlendColor(raised, text, 0.08);
            Color activeHoverFill = BlendColor(raised, text, 0.13);
            Color activePressedFill = BlendColor(raised, text, 0.17);
            Color activeBorder = BlendColor(line, text, 0.20);
            Color activeHoverBorder = BlendColor(line, text, 0.29);
            Color activePressedBorder = BlendColor(line, text, 0.36);

            button.Tag = on ? "On" : "Off";
            button.Background = on ? new SolidColorBrush(activeFill) : Theme.Fill("Raised");
            button.BorderBrush = on ? new SolidColorBrush(activeBorder) : Theme.Brush("LineStrong");
            button.Template = CreateToggleButtonTemplate(
                activeHoverFill, activePressedFill,
                activeHoverBorder, activePressedBorder);
        }

        // This template is assigned only to Frequency guides, Average and Remember.
        // Unlike the shared toolbar template, its hover/pressed triggers preserve the active state.
        private static ControlTemplate CreateToggleButtonTemplate(
            Color activeHoverFill, Color activePressedFill,
            Color activeHoverBorder, Color activePressedBorder)
        {
            string xaml = Theme.Xaml(@"
                <ControlTemplate TargetType='Button'
                                 xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                                 xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
                    <Border x:Name='ButtonBorder'
                            Background='{TemplateBinding Background}'
                            BorderBrush='{TemplateBinding BorderBrush}'
                            BorderThickness='{TemplateBinding BorderThickness}'
                            CornerRadius='3' SnapsToDevicePixels='True'>
                        <ContentPresenter ContentSource='Content' RecognizesAccessKey='True'
                                          HorizontalAlignment='Center' VerticalAlignment='Center'
                                          Margin='{TemplateBinding Padding}'/>
                    </Border>
                    <ControlTemplate.Triggers>
                        <Trigger Property='IsMouseOver' Value='True'>
                            <Setter TargetName='ButtonBorder' Property='Background' Value='$RaisedHover

        private void ToggleGuidesByUser()
        {
            SetFrequencyGuideLinesVisible(!_guideLinesVisible);
            if (!_rememberOptions) return;
            _rememberedGuides = _guideLinesVisible;
            DisableRememberIfNothingToKeep();
            NotifyRememberedOptions();
        }

        private void ToggleAverageByUser()
        {
            bool before = _averageModeEnabled;
            SetAverageMode(!before);
            // An unsupported file forces the mode off without the user choosing it: do not store that.
            if (!_rememberOptions || _averageModeEnabled == before) return;
            _rememberedAverage = _averageModeEnabled;
            DisableRememberIfNothingToKeep();
            NotifyRememberedOptions();
        }

        // "Remember" only makes sense while at least one of Frequency guides / Average is on.
        private bool HasOptionsToRemember { get { return _guideLinesVisible || _averageModeEnabled; } }

        // The user switched both options off: there is nothing left to keep, so Remember turns itself off.
        private void DisableRememberIfNothingToKeep()
        {
            if (_rememberedGuides || _rememberedAverage) return;
            _rememberOptions = false;
            UpdateRememberButton();
        }

        private void SetRememberOptions(bool remember)
        {
            if (remember && !HasOptionsToRemember) return;
            _rememberOptions = remember;
            // Turning it on stores what is on screen now; turning it off forgets the stored choices.
            _rememberedGuides = remember && _guideLinesVisible;
            _rememberedAverage = remember && _averageModeEnabled;
            UpdateRememberButton();
            NotifyRememberedOptions();
        }

        private void UpdateRememberButton()
        {
            if (_rememberButton == null) return;
            string label = _localize != null ? _localize("Remember") : "Remember";
            SetToggleState(_rememberButton, label, _rememberOptions);
            UpdateRememberButtonEnabled();
        }

        // Enabled only when the view is interactive AND guides or Average are on
        // (an already active Remember stays clickable so it can always be switched off).
        private void UpdateRememberButtonEnabled()
        {
            if (_rememberButton == null) return;
            _rememberButton.IsEnabled = CanInteractWithSpectrogram() &&
                (HasOptionsToRemember || _rememberOptions);
        }

        private void NotifyRememberedOptions()
        {
            Action<bool, bool, bool> handler = RememberedOptionsChanged;
            if (handler != null) handler(_rememberOptions, _rememberedGuides, _rememberedAverage);
        }

        // AW.exe is started in Average mode from the first frame when the choice is remembered.
        private string BuildStartArguments()
        {
            const string normal = "--spectro-preview";
            string args = _baseArguments ?? "";
            if (StartAverage && args.StartsWith(normal + " ", StringComparison.Ordinal))
                return normal + "-average" + args.Substring(normal.Length);
            return args;
        }

        private void SetAverageMode(bool enabled)
        {
            if (!_fullResolutionZoomSupported || _closing)
            {
                _averageModeEnabled = false;
                UpdateAverageModeControls();
                return;
            }
            if (_averageModeEnabled == enabled) return;

            Process process;
            lock (_processLock) process = _process;
            if (process == null || process.HasExited)
            {
                _averageModeEnabled = false;
                UpdateAverageModeControls();
                ShowPreviewStatus(_finishedText);
                return;
            }

            _averageModeEnabled = enabled;
            _averageUpdatePending = true;
            UpdateAverageModeControls();
            try
            {
                byte[] command = Encoding.ASCII.GetBytes(enabled ? "AVG=1\n" : "AVG=0\n");
                Stream input = process.StandardInput.BaseStream;
                input.Write(command, 0, command.Length);
                input.Flush();
                if (_gotDone)
                    ShowPreviewProgress(true, 0);
                if (!_fitToWindow && _zoomFactor > NativeZoomFactor + ZoomFactorEpsilon &&
                    _fullResolutionZoomSupported)
                    RequestFullResolutionView();
            }
            catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is InvalidOperationException)
            {
                _averageModeEnabled = !enabled;
                _averageUpdatePending = false;
                UpdateAverageModeControls();
                if (_gotDone) ShowPreviewStatus(ex.Message);
                else SetStatus(ex.Message);
            }
        }

        private void UpdateAverageModeControls()
        {
            SetToggleState(_averageModeButton, _averageModeText + " (A)", _averageModeEnabled);
            UpdatePreviewToolbarStates();
        }

        private void SetFrequencyGuideLinesVisible(bool visible)
        {
            _guideLinesVisible = visible;
            SetToggleState(_guideLinesButton, _frequencyGuidesButtonText + " (G)", visible);
            UpdateRememberButtonEnabled();
            RefreshFrequencyGuideLines();
        }

        private void SetImageHostSize(double width, double height)
        {
            _image.Width = width;
            _image.Height = height;
            _imageHost.Width = width;
            _imageHost.Height = height;
            _guideOverlay.Width = width;
            _guideOverlay.Height = height;
            RefreshFrequencyGuideLines();
            UpdateImagePanCursor();
        }

        // ---- Real-Time image panning ----
        // Pure math is kept separate from WPF input routing so the boundary and
        // offset rules can be tested independently from live mouse interaction.
        private static class ImagePanLogic
        {
            public const double OverflowThreshold = 0.5;

            public static bool CanScrollAxis(double extent, double viewport)
            {
                if (double.IsNaN(extent) || double.IsInfinity(extent) ||
                    double.IsNaN(viewport) || double.IsInfinity(viewport)) return false;
                return extent - viewport > OverflowThreshold;
            }

            public static double ClampOffset(double offset, double extent, double viewport)
            {
                if (double.IsNaN(offset) || double.IsInfinity(offset)) return 0.0;
                double max = Math.Max(0.0, extent - viewport);
                return Math.Max(0.0, Math.Min(max, offset));
            }

            public static double PanOffset(double startOffset, double mouseDelta,
                                           double extent, double viewport)
            {
                return ClampOffset(startOffset - mouseDelta, extent, viewport);
            }
        }

        private bool CanPanImageHorizontally()
        {
            return _imageScroll.HorizontalScrollBarVisibility != ScrollBarVisibility.Disabled &&
                   ImagePanLogic.CanScrollAxis(_imageScroll.ExtentWidth, _imageScroll.ViewportWidth);
        }

        private bool CanPanImageVertically()
        {
            return _imageScroll.VerticalScrollBarVisibility != ScrollBarVisibility.Disabled &&
                   ImagePanLogic.CanScrollAxis(_imageScroll.ExtentHeight, _imageScroll.ViewportHeight);
        }

        private bool CanPanImageNow()
        {
            return CanInteractWithSpectrogram() && _imageHost != null && _imageHost.IsVisible &&
                   _imageHost.Width > 0.0 && _imageHost.Height > 0.0 &&
                   (CanPanImageHorizontally() || CanPanImageVertically());
        }

        private bool IsInsideImageHost(object source)
        {
            DependencyObject node = source as DependencyObject;
            while (node != null)
            {
                if (ReferenceEquals(node, _imageHost)) return true;
                if (ReferenceEquals(node, _imageScroll)) return false;
                node = node is Visual ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);
            }
            return false;
        }

        private void ImageScroll_QueryCursor(object sender, QueryCursorEventArgs e)
        {
            if (_closing) return;
            // The move cursor is a drag state, not a hover hint. Keep the ordinary
            // Windows arrow until an eligible left-button pan has actually begun.
            if (_isPanningImage && Mouse.LeftButton == MouseButtonState.Pressed)
            {
                e.Cursor = Cursors.ScrollAll;
                e.Handled = true;
            }
        }

        private void ImageScroll_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (_closing || _isPanningImage || !IsInsideImageHost(e.OriginalSource) || !CanPanImageNow())
                return;

            _panOrigin = e.GetPosition(_imageScroll);
            _panStartHorizontalOffset = _imageScroll.HorizontalOffset;
            _panStartVerticalOffset = _imageScroll.VerticalOffset;
            _isPanningImage = true;
            if (!_imageScroll.CaptureMouse())
            {
                _isPanningImage = false;
                return;
            }
            e.Handled = true;
            UpdateImagePanCursor();
        }

        private void ImageScroll_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (!_isPanningImage) return;
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                EndImagePan();
                return;
            }

            Point current = e.GetPosition(_imageScroll);
            double deltaX = current.X - _panOrigin.X;
            double deltaY = current.Y - _panOrigin.Y;
            if (CanPanImageHorizontally())
            {
                _imageScroll.ScrollToHorizontalOffset(ImagePanLogic.PanOffset(
                    _panStartHorizontalOffset, deltaX,
                    _imageScroll.ExtentWidth, _imageScroll.ViewportWidth));
            }
            if (CanPanImageVertically())
            {
                _imageScroll.ScrollToVerticalOffset(ImagePanLogic.PanOffset(
                    _panStartVerticalOffset, deltaY,
                    _imageScroll.ExtentHeight, _imageScroll.ViewportHeight));
            }
            e.Handled = true;
        }

        private void ImageScroll_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_isPanningImage) return;
            EndImagePan();
            e.Handled = true;
        }

        private void ImageScroll_LostMouseCapture(object sender, MouseEventArgs e)
        {
            if (_isPanningImage && !_imageScroll.IsMouseCaptured)
                EndImagePan();
        }

        private void ImageScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (e.ExtentWidthChange != 0.0 || e.ExtentHeightChange != 0.0 ||
                e.ViewportWidthChange != 0.0 || e.ViewportHeightChange != 0.0)
                UpdateImagePanCursor();
        }

        private void EndImagePan()
        {
            bool wasPanning = _isPanningImage;
            _isPanningImage = false;
            if (wasPanning && _imageScroll.IsMouseCaptured)
                _imageScroll.ReleaseMouseCapture();
            if (wasPanning) UpdateImagePanCursor();
        }

        private void UpdateImagePanCursor()
        {
            if (_closing || _panCursorRefreshPending || Dispatcher.HasShutdownStarted) return;
            _panCursorRefreshPending = true;
            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _panCursorRefreshPending = false;
                    if (!_closing) Mouse.UpdateCursor();
                }), System.Windows.Threading.DispatcherPriority.Input);
            }
            catch (InvalidOperationException)
            {
                _panCursorRefreshPending = false;
            }
        }

        private void ReleaseImagePanHandlers()
        {
            _isPanningImage = false;
            if (_imageScroll.IsMouseCaptured) _imageScroll.ReleaseMouseCapture();
            if (_imageQueryCursorHandler != null)
                _imageScroll.RemoveHandler(Mouse.QueryCursorEvent, _imageQueryCursorHandler);
            _imageScroll.PreviewMouseLeftButtonDown -= ImageScroll_PreviewMouseLeftButtonDown;
            _imageScroll.PreviewMouseMove -= ImageScroll_PreviewMouseMove;
            _imageScroll.PreviewMouseLeftButtonUp -= ImageScroll_PreviewMouseLeftButtonUp;
            _imageScroll.LostMouseCapture -= ImageScroll_LostMouseCapture;
            _imageScroll.ScrollChanged -= ImageScroll_ScrollChanged;
        }

        private void RefreshFrequencyGuideLines()
        {
            if (_guideOverlay == null) return;
            _guideOverlay.Children.Clear();
            if (!_guideLinesVisible || !_headerRead || _sampleRate <= 0 ||
                _guidePlotWidth <= 0 || _guidePlotHeight <= 0 ||
                double.IsNaN(_imageHost.Width) || double.IsNaN(_imageHost.Height) ||
                _imageHost.Width <= 0 || _imageHost.Height <= 0 ||
                !(_image.Source is BitmapSource currentBitmap))
                return;

            double nyquist = _sampleRate / 2.0;
            // Python supplies exact axes geometry for the bitmap currently displayed,
            // including each freshly rendered full-resolution zoom.
            double imageScaleX = _imageHost.Width / currentBitmap.PixelWidth;
            double imageScaleY = _imageHost.Height / currentBitmap.PixelHeight;
            double plotLeft = _guidePlotX * imageScaleX;
            double plotRight = (_guidePlotX + _guidePlotWidth) * imageScaleX;
            double plotTop = _guidePlotY * imageScaleY;
            double plotHeight = _guidePlotHeight * imageScaleY;
            double rasterScale = Math.Max(1.0, Math.Min(4.0, _renderedZoomFactor));

            foreach (double frequency in FrequencyGuideRules.GetFrequencies(nyquist))
            {
                if (frequency <= 0.0 || frequency >= nyquist) continue;
                double y = plotTop + plotHeight * (1.0 - frequency / nyquist);
                if (y <= plotTop || y >= plotTop + plotHeight) continue;
                _guideOverlay.Children.Add(new System.Windows.Shapes.Line
                {
                    X1 = plotLeft, X2 = plotRight, Y1 = y, Y2 = y,
                    Stroke = new SolidColorBrush(FrequencyGuideRules.StrokeColor),
                    StrokeThickness = FrequencyGuideRules.StrokeThickness * rasterScale,
                    StrokeDashArray = FrequencyGuideRules.CreateDashArray(FrequencyGuideRules.StrokeThickness),
                    StrokeDashCap = PenLineCap.Flat,
                    SnapsToDevicePixels = false,
                    IsHitTestVisible = false
                });
            }
        }

        // Reuse the preparation bar while Python builds a full-resolution zoom frame.
        // The main decode percentage is retained separately and restored when rendering ends.
        private void BeginFullResolutionRender(double scale)
        {
            if (_closing) return;
            ShowPreviewProgress(true, 0);
        }

        private void RestoreProgressAfterFullResolutionRender()
        {
            if (_closing) return;
            if (_gotDone)
                ShowPreviewStatus(_zoomUnavailable ? _zoomUnavailableText : _finishedText);
            else
                ShowPreviewProgress(false, _lastAnalysisProgress);
        }

        private void SetZoom(double factor, bool fitToWindow, bool animateFitTransition = false)
        {
            _imageScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            _imageScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            double previousZoomFactor = _zoomFactor;
            double clampedFactor = Math.Max(MinZoomFactor, Math.Min(MaxZoomFactor, factor));
            bool zoomChanged = Math.Abs(clampedFactor - _zoomFactor) > ZoomFactorEpsilon;
            bool fitModeChanged = _fitToWindow != fitToWindow;
            // Fit and 100% are explicit reset actions. They must restore the base
            // bitmap and normal status even when the numeric scale is unchanged.
            bool returnToBaseView = fitToWindow || clampedFactor <= NativeZoomFactor + ZoomFactorEpsilon;

            _fitToWindow = fitToWindow;
            if (!zoomChanged && !fitModeChanged && !returnToBaseView)
            {
                UpdateZoomButtonStates();
                return;
            }

            _zoomFactor = clampedFactor;
            if (fitToWindow)
                _fitZoomFactor = clampedFactor;

            if (returnToBaseView)
            {
                // Invalidate any outstanding FULL_RESOLUTION_VIEW response. This is
                // required even when Fit/100% leaves the numeric zoom unchanged.
                _latestViewRequestId = Interlocked.Increment(ref _nextViewRequestId);
                _fullResolutionViewPending = false;
                _renderedZoomFactor = 1.0;
                _imageScale.ScaleX = _zoomFactor;
                _imageScale.ScaleY = _zoomFactor;
                ShowBaseBitmap();
                if (animateFitTransition && previousZoomFactor > _zoomFactor + ZoomFactorEpsilon)
                    AnimateScaleTransform(_imageScale, previousZoomFactor, _zoomFactor);
                RestoreProgressAfterFullResolutionRender();
            }
            else if (_zoomFactor > NativeZoomFactor + ZoomFactorEpsilon &&
                     _fullResolutionZoomSupported && _headerRead)
            {
                // The transform bridges the short time while Python renders a
                // native-resolution view from the stored raw STFT history.
                double baseScale = Math.Max(1.0, _renderedZoomFactor);
                _imageScale.ScaleX = _zoomFactor / baseScale;
                _imageScale.ScaleY = _zoomFactor / baseScale;
                RequestFullResolutionView();
            }
            else
            {
                _latestViewRequestId = Interlocked.Increment(ref _nextViewRequestId);
                bool cancelledPendingRender = _fullResolutionViewPending;
                _fullResolutionViewPending = false;
                _renderedZoomFactor = 1.0;
                _imageScale.ScaleX = _zoomFactor;
                _imageScale.ScaleY = _zoomFactor;
                if (cancelledPendingRender)
                    RestoreProgressAfterFullResolutionRender();
            }
            UpdateZoomButtonStates();
            RefreshFrequencyGuideLines();
            UpdateImagePanCursor();
        }

        private static void AnimateScaleTransform(ScaleTransform transform, double from, double to)
        {
            if (transform == null || double.IsNaN(from) || double.IsInfinity(from) ||
                double.IsNaN(to) || double.IsInfinity(to)) return;
            var easeX = new CubicEase { EasingMode = EasingMode.EaseOut };
            var easeY = new CubicEase { EasingMode = EasingMode.EaseOut };
            var animationX = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(UiMotion.MediumMs))
            {
                EasingFunction = easeX,
                FillBehavior = FillBehavior.Stop
            };
            var animationY = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(UiMotion.MediumMs))
            {
                EasingFunction = easeY,
                FillBehavior = FillBehavior.Stop
            };
            transform.ScaleX = to;
            transform.ScaleY = to;
            transform.BeginAnimation(ScaleTransform.ScaleXProperty, animationX);
            transform.BeginAnimation(ScaleTransform.ScaleYProperty, animationY);
        }

        private void UpdateZoomButtonStates()
        {
            bool canZoom = CanInteractWithZoom() && _bitmap != null;
            if (_zoomOutButton != null)
            {
                _zoomOutButton.IsEnabled = canZoom &&
                    PreviewZoom.CanZoomOut(_fitToWindow, _zoomFactor, _fitZoomFactor);
            }
            if (_zoomInButton != null)
                _zoomInButton.IsEnabled = canZoom && PreviewZoom.CanZoomIn(_zoomFactor);
            if (_zoomLabel != null)
                _zoomLabel.Text = canZoom
                    ? PreviewWindowToolbar.FormatZoomLabel(_fitText, _fitToWindow, _zoomFactor)
                    : string.Empty;
        }

        private void ShowBaseBitmap()
        {
            if (_backgroundWidth <= 0 || _backgroundHeight <= 0 || _bitmap == null) return;
            _guidePlotX = _baseGuidePlotX;
            _guidePlotY = _baseGuidePlotY;
            _guidePlotWidth = _baseGuidePlotWidth;
            _guidePlotHeight = _baseGuidePlotHeight;
            _image.Source = _bitmap;
            SetImageHostSize(_backgroundWidth, _backgroundHeight);
            _imageScale.ScaleX = _zoomFactor;
            _imageScale.ScaleY = _zoomFactor;
            _renderedZoomFactor = 1.0;
            RefreshFrequencyGuideLines();
            UpdatePreviewToolbarStates();
        }

        private void RequestFullResolutionView()
        {
            if (_closing || _fitToWindow || !_fullResolutionZoomSupported || !_headerRead ||
                _zoomFactor <= NativeZoomFactor + ZoomFactorEpsilon)
                return;

            Process process;
            lock (_processLock) process = _process;
            if (process == null) return;

            int requestId = Interlocked.Increment(ref _nextViewRequestId);
            string command = string.Format(CultureInfo.InvariantCulture,
                "VIEW={0},{1:0.###}\n", requestId, _zoomFactor);
            byte[] bytes = Encoding.ASCII.GetBytes(command);
            _latestViewRequestId = requestId;
            _fullResolutionViewPending = true;
            BeginFullResolutionRender(_zoomFactor);
            UpdatePreviewToolbarStates();
            try
            {
                if (process.HasExited)
                {
                    _fullResolutionViewPending = false;
                    RestoreProgressAfterFullResolutionRender();
                    UpdatePreviewToolbarStates();
                    return;
                }
                Stream input = process.StandardInput.BaseStream;
                input.Write(bytes, 0, bytes.Length);
                input.Flush();
            }
            catch (IOException)
            {
                _fullResolutionViewPending = false;
                RestoreProgressAfterFullResolutionRender();
                UpdatePreviewToolbarStates();
            }
            catch (ObjectDisposedException)
            {
                _fullResolutionViewPending = false;
                RestoreProgressAfterFullResolutionRender();
                UpdatePreviewToolbarStates();
            }
            catch (InvalidOperationException)
            {
                _fullResolutionViewPending = false;
                RestoreProgressAfterFullResolutionRender();
                UpdatePreviewToolbarStates();
            }
        }

        private BitmapSource CreatePreviewExportBitmap(BitmapSource source)
        {
            if (source == null) throw new ArgumentNullException("source");
            int width = source.PixelWidth;
            int height = source.PixelHeight;
            var visual = new DrawingVisual();
            using (DrawingContext dc = visual.RenderOpen())
            {
                dc.DrawImage(source, new Rect(0, 0, width, height));
                if (_guideLinesVisible)
                    DrawFrequencyGuidesForExport(dc, width, height);
                if (_averageModeEnabled || _guideLinesVisible)
                    DrawPreviewExportBadges(dc, width, height, _renderedZoomFactor);
            }

            var result = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            result.Render(visual);
            result.Freeze();
            return result;
        }

        private void DrawFrequencyGuidesForExport(DrawingContext dc, int width, int height)
        {
            if (_sampleRate <= 0 || _guidePlotWidth <= 0 || _guidePlotHeight <= 0) return;
            double nyquist = _sampleRate / 2.0;
            var frequencies = FrequencyGuideRules.GetFrequencies(nyquist);

            double sx = _imageHost.Width / Math.Max(1.0, width);
            double sy = _imageHost.Height / Math.Max(1.0, height);
            double left = _guidePlotX * sx;
            double right = (_guidePlotX + _guidePlotWidth) * sx;
            double top = _guidePlotY * sy;
            double plotHeight = _guidePlotHeight * sy;
            // Keep exported guide styling proportional to the actual bitmap scale,
            // matching the Average / Frequency Guides badges in the same PNG.
            double rasterScale = Math.Max(1.0, Math.Min(4.0, _renderedZoomFactor));
            double guideThickness = FrequencyGuideRules.StrokeThickness * rasterScale;
            var guidePen = new Pen(new SolidColorBrush(FrequencyGuideRules.StrokeColor), guideThickness)
            {
                // Fixed multipliers make the dash period scale with guideThickness.
                DashStyle = new DashStyle(FrequencyGuideRules.CreateDashArray(FrequencyGuideRules.StrokeThickness), 0),
                DashCap = PenLineCap.Flat,
                StartLineCap = PenLineCap.Flat,
                EndLineCap = PenLineCap.Flat
            };
            guidePen.Freeze();

            foreach (double frequency in frequencies)
            {
                if (frequency <= 0.0 || frequency >= nyquist) continue;
                double y = top + plotHeight * (1.0 - frequency / nyquist);
                if (y <= top || y >= top + plotHeight) continue;
                // Preserve the continuous frequency-derived coordinate and single-stroke pen.
                dc.DrawLine(guidePen, new Point(left, y), new Point(right, y));
            }
        }

        private void DrawPreviewExportBadges(DrawingContext dc, int width, int height, double renderScale)
        {
            var labels = new List<string>();
            if (_averageModeEnabled)
                labels.Add("AVERAGE");
            if (_guideLinesVisible)
                labels.Add("FREQUENCY GUIDES");
            if (labels.Count == 0) return;

            var typeface = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal,
                FontWeights.Bold, FontStretches.Normal);
            // Full-resolution preview bitmaps are rendered at the requested native
            // zoom scale (up to 4x). Badge geometry must follow that same raster
            // scale, otherwise the labels become tiny relative to a 2x/4x PNG.
            double badgeScale = Math.Max(1.0, Math.Min(4.0, renderScale));
            double fontSize = 15.0 * badgeScale;
            double padX = 10.0 * badgeScale;
            double padY = 5.0 * badgeScale;
            double gap = 6.0 * badgeScale;
            double edgeMargin = 12.0 * badgeScale;
            double topMargin = 10.0 * badgeScale;
            double minimumLeft = 8.0 * badgeScale;
            double cornerRadius = 4.0 * badgeScale;
            double outlineThickness = 1.0 * badgeScale;
            var measured = new List<FormattedText>();
            var boxWidths = new List<double>();
            double totalWidth = 0.0;
            double boxHeight = 0.0;
            foreach (string label in labels)
            {
                var text = new FormattedText(label, CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight, typeface, fontSize, Brushes.White, 1.0);
                double boxWidth = text.WidthIncludingTrailingWhitespace + padX * 2.0;
                measured.Add(text);
                boxWidths.Add(boxWidth);
                totalWidth += boxWidth;
                boxHeight = Math.Max(boxHeight, text.Height + padY * 2.0);
            }
            totalWidth += gap * Math.Max(0, measured.Count - 1);
            double x = Math.Max(minimumLeft, width - totalWidth - edgeMargin);
            double y = topMargin;
            for (int i = 0; i < measured.Count; i++)
            {
                FormattedText text = measured[i];
                double boxWidth = boxWidths[i];
                var rect = new Rect(x, y, boxWidth, boxHeight);
                dc.DrawRoundedRectangle(
                    new SolidColorBrush(Color.FromArgb(224, 16, 19, 25)),
                    new Pen(new SolidColorBrush(Color.FromArgb(205, 220, 228, 238)), outlineThickness),
                    rect, cornerRadius, cornerRadius);
                dc.DrawText(text, new Point(x + padX, y + padY));
                x += boxWidth + gap;
            }
        }

        private void SaveCurrentImageAsPng()
        {
            if (_fullResolutionViewPending)
            {
                SetStatus(T("Please wait for the high-resolution render to finish before saving."));
                return;
            }

            if (_pngSaveInProgress)
            {
                SetStatus(T("A PNG is already being saved."));
                return;
            }

            var sourceBitmap = _image.Source as BitmapSource;
            if (sourceBitmap == null) return;

            var dialog = new SaveFileDialog
            {
                Title = _savePngText,
                Filter = _pngImageText + " (*.png)|*.png",
                DefaultExt = ".png",
                AddExtension = true,
                OverwritePrompt = true,
                FileName = Path.GetFileNameWithoutExtension(_sourcePath) + ".png"
            };
            if (dialog.ShowDialog(this) != true) return;

            // Encode with the same Python encoder as the normal export (AW.exe
            // --encode-png) so both give the same, much smaller PNG. WPF's own
            // PngBitmapEncoder is only a fallback: it has no compression settings
            // and writes files about twice the size.
            BitmapSource exportBitmap;
            int width;
            int height;
            byte[] pixels;
            try
            {
                // Save the visible analysis mode, not only the underlying bitmap:
                // Average and enabled frequency guides are baked into the PNG.
                exportBitmap = CreatePreviewExportBitmap(sourceBitmap);
                width = exportBitmap.PixelWidth;
                height = exportBitmap.PixelHeight;
                BitmapSource bgra = exportBitmap.Format == PixelFormats.Bgra32
                    ? exportBitmap
                    : (BitmapSource)new FormatConvertedBitmap(exportBitmap, PixelFormats.Bgra32, null, 0);
                pixels = new byte[checked(width * height * 4)];
                bgra.CopyPixels(pixels, width * 4, 0);
            }
            catch (Exception ex)
            {
                ShowWarning?.Invoke(this, _savePngFailedText + "\n\n" + ex.Message, Title);
                return;
            }

            string destination = dialog.FileName;
            string exePath = _exePath;
            bool optimizePngForSave = false;
            try { optimizePngForSave = PngOptimizationEnabled != null && PngOptimizationEnabled(); } catch { }
            _pngSaveInProgress = true;
            SetStatus(string.Format(CultureInfo.CurrentCulture, T("Saving PNG: {0}…"), Path.GetFileName(destination)));
            UpdatePreviewToolbarStates();
            int saveSessionId = Volatile.Read(ref _sessionGeneration);

            Task.Run(() =>
            {
                string error;
                bool ok = TryEncodePngWithBackend(exePath, pixels, width, height, destination, optimizePngForSave, out error);
                DispatchUi(() =>
                {
                    _pngSaveInProgress = false;
                    UpdatePreviewToolbarStates();
                    if (ok)
                    {
                        SetStatus(string.Format(CultureInfo.CurrentCulture, T("Saved PNG: {0}"), Path.GetFileName(destination)));
                        return;
                    }
                    // Fall back to the built-in WPF encoder rather than lose the save.
                    try
                    {
                        using (var file = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None))
                        {
                            var encoder = new PngBitmapEncoder();
                            encoder.Frames.Add(BitmapFrame.Create(exportBitmap));
                            encoder.Save(file);
                        }
                        SetStatus(string.Format(CultureInfo.CurrentCulture, T("Saved PNG: {0}"), Path.GetFileName(destination)));
                    }
                    catch (Exception ex)
                    {
                        ShowWarning?.Invoke(this, _savePngFailedText + "\n\n" + ex.Message
                            + (string.IsNullOrEmpty(error) ? "" : "\n\n" + error), Title);
                    }
                }, saveSessionId);
            });
        }

        private bool TryEncodePngWithBackend(string exePath, byte[] bgraPixels,
            int width, int height, string destination, bool optimizePng, out string error)
        {
            return PngEncodingBackend.TryEncode(exePath, bgraPixels, width, height,
                destination, optimizePng, _tempDirectoryOverride, out error);
        }

        private void ChangeZoom(double multiplier)
        {
            if (double.IsNaN(multiplier) || double.IsInfinity(multiplier) || multiplier <= 0)
                return;

            if (multiplier > 1.0)
            {
                if (!PreviewZoom.CanZoomIn(_zoomFactor)) return;
                SetZoom(PreviewZoom.NextZoomIn(_zoomFactor, multiplier), false);
                return;
            }

            bool toFit;
            double target;
            if (!PreviewZoom.NextZoomOut(_fitToWindow, _zoomFactor, _fitZoomFactor, multiplier,
                                         out toFit, out target))
                return;
            if (toFit) SetZoom(_fitZoomFactor, true, true);
            else SetZoom(target, false);
        }

        private void FitImageToWindow()
        {
            if (_imageScroll == null || _backgroundWidth <= 0 || _backgroundHeight <= 0) return;
            if (_imageScroll.ViewportWidth <= 0 || _imageScroll.ViewportHeight <= 0) return;
            double factor = PreviewZoom.FitFactor(_imageScroll.ViewportWidth, _imageScroll.ViewportHeight,
                                                  _backgroundWidth, _backgroundHeight);
            SetZoom(factor, true);
        }

        public void Start(string exePath, string arguments)
        {
            _exePath = exePath;
            _baseArguments = arguments;
            int sessionId = Interlocked.Increment(ref _sessionGeneration);
            StartProcess(sessionId);
        }

        // Replace the one-file preview in this same window. A generation token
        // prevents callbacks from the stopped process from touching the new session.
        public void StartSession(string sourcePath, string exePath, string arguments, string tempDirectoryOverride)
        {
            if (_closing || !IsVisible || string.IsNullOrWhiteSpace(sourcePath)) return;

            int sessionId = Interlocked.Increment(ref _sessionGeneration);
            Process previous;
            lock (_processLock)
            {
                previous = _process;
                _process = null;
            }
            if (previous != null)
            {
                try { previous.StandardInput.Close(); } catch { }
                try { previous.StandardOutput.BaseStream.Dispose(); } catch { }
                MainWindow.StopPreviewProcess(previous);
            }

            _sourcePath = sourcePath;
            Title = _windowTitle + " - " + Path.GetFileName(sourcePath);
            _exePath = exePath;
            _baseArguments = arguments;
            _tempDirectoryOverride = tempDirectoryOverride ?? "";
            ResetSessionVisuals();
            StartProcess(sessionId);
        }

        // Clear in place: stop the AW process and drop the image, but keep this same window
        // (position, size, maximized/normal state) as the empty shell.
        public void ResetToEmpty()
        {
            if (_closing || !IsVisible) return;

            Interlocked.Increment(ref _sessionGeneration);
            Process previous;
            lock (_processLock)
            {
                previous = _process;
                _process = null;
            }
            if (previous != null)
            {
                try { previous.StandardInput.Close(); } catch { }
                try { previous.StandardOutput.BaseStream.Dispose(); } catch { }
                MainWindow.StopPreviewProcess(previous);
            }

            _sourcePath = null;
            Title = _windowTitle;
            ResetSessionVisuals();
            _preparationProgress.IsIndeterminate = false;
            _preparationProgress.Visibility = Visibility.Collapsed;
            _status.Text = _previewClearedText ?? string.Empty;
            _status.Visibility = string.IsNullOrWhiteSpace(_previewClearedText) ? Visibility.Collapsed : Visibility.Visible;
            if (_dropTarget != null) _dropTarget.SetEmptyStateVisible(true);
            UpdatePreviewToolbarStates();
        }

        private void ResetSessionVisuals()
        {
            _gotDone = false;
            _gotError = false;
            _pngSaveInProgress = false;
            _lastStderr = "";
            _headerRead = false;
            _protocolVersion = 2;
            _codecName = "";
            _streamBitrateKbps = _fileBitrateKbps = null;
            _bitrateBasis = "file";
            UpdateBitrateStatus();
            _backgroundWidth = _backgroundHeight = _sampleRate = 0;
            _plotX = _plotY = _plotWidth = _plotHeight = 0;
            _guidePlotX = _guidePlotY = _guidePlotWidth = _guidePlotHeight = 0;
            _baseGuidePlotX = _baseGuidePlotY = _baseGuidePlotWidth = _baseGuidePlotHeight = 0;
            _palette = null;
            _bitmap = null;
            _image.Source = null;
            _image.Width = double.NaN;
            _image.Height = double.NaN;
            _imageHost.Width = double.NaN;
            _imageHost.Height = double.NaN;
            _guideOverlay.Width = double.NaN;
            _guideOverlay.Height = double.NaN;
            _guideOverlay.Children.Clear();
            _lastFrameSequence = -1;
            _finalFrameSequence = -1;
            _finalFrameReceived = false;
            _edgeReceived = false;
            _fullResolutionZoomSupported = false;
            _averageModeEnabled = StartAverage;
            _averageUpdatePending = false;
            _fullResolutionViewPending = false;
            _zoomUnavailable = false;
            _lastAnalysisProgress = 0;
            _renderedZoomFactor = 1.0;
            _latestViewRequestId = Interlocked.Increment(ref _nextViewRequestId);
            _fitToWindow = true;
            _zoomFactor = 1.0;
            _fitZoomFactor = 1.0;
            _imageScale.ScaleX = 1.0;
            _imageScale.ScaleY = 1.0;
            _imageScroll.ScrollToHorizontalOffset(0);
            _imageScroll.ScrollToVerticalOffset(0);
            _preparationProgress.Value = 0;
            _preparationProgress.IsIndeterminate = true;
            _preparationProgress.Visibility = Visibility.Visible;
            _status.Visibility = Visibility.Collapsed;
            _zoomLabel.Visibility = Visibility.Collapsed;
            if (_dropTarget != null) _dropTarget.SetEmptyStateVisible(false);
            SetFrequencyGuideLinesVisible(StartGuides);
            UpdateAverageModeControls();
            UpdatePreviewToolbarStates();
        }

        private void StartProcess(int sessionId)
        {
            try
            {
                _gotDone = false;
                _gotError = false;
                _headerRead = false;
                _protocolVersion = 2;
                _codecName = "";
                _streamBitrateKbps = _fileBitrateKbps = null;
                _bitrateBasis = "file";
                UpdateBitrateStatus();
                    _backgroundWidth = 0;
                _backgroundHeight = 0;
                _sampleRate = 0;
                SetFrequencyGuideLinesVisible(StartGuides);
                _guideOverlay.Children.Clear();
                _plotX = _plotY = _plotWidth = _plotHeight = 0;
                _guidePlotX = _guidePlotY = _guidePlotWidth = _guidePlotHeight = 0;
                _baseGuidePlotX = _baseGuidePlotY = _baseGuidePlotWidth = _baseGuidePlotHeight = 0;
                _palette = null;
                _bitmap = null;
                _lastFrameSequence = -1;
                _finalFrameSequence = -1;
                _finalFrameReceived = false;
                _edgeReceived = false;
                _fullResolutionZoomSupported = false;
                _sessionStartedAverage = StartAverage;
                _averageModeEnabled = _sessionStartedAverage;
                _averageUpdatePending = false;
                UpdateAverageModeControls();
                _fullResolutionViewPending = false;
                _zoomUnavailable = false;
                _lastAnalysisProgress = 0;
                _renderedZoomFactor = 1.0;
                _latestViewRequestId = -1;
                ShowPreviewProgress(true, 0);

                string startArguments = BuildStartArguments();
                var psi = new ProcessStartInfo
                {
                    FileName = _exePath,
                    Arguments = startArguments,
                    WorkingDirectory = Path.GetDirectoryName(_exePath),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardErrorEncoding = Encoding.UTF8
                };
                MainWindow.ApplyTempDirectoryEnvironment(psi, _tempDirectoryOverride);

                // An idle helper (AwWarmPool) already has Matplotlib loaded and gets the same argument
                // string a cold start would; stderr/stdout/stdin are attached below exactly as before.
                Process warmProcess;
                bool warmStarted = AwWarmPool.TryStartSession(AwWarmKind.Full, _exePath,
                    _tempDirectoryOverride, startArguments, out warmProcess);
                var process = warmStarted ? warmProcess : new Process { StartInfo = psi };
                process.ErrorDataReceived += (s, e) =>
                {
                    if (e.Data == null || string.IsNullOrWhiteSpace(e.Data)) return;
                    if (sessionId != Volatile.Read(ref _sessionGeneration)) return;
                    const string takRequiredMarker = "AW_TAK_REQUIRED|";
                    if (e.Data.StartsWith(takRequiredMarker, StringComparison.Ordinal))
                    {
                        if (_takcRequiredCallback != null)
                            _takcRequiredCallback(e.Data.Substring(takRequiredMarker.Length).Trim());
                        return;
                    }
                    lock (_processLock)
                        _lastStderr = e.Data.Length > 1500 ? e.Data.Substring(0, 1500) : e.Data;
                };

                if (!warmStarted && !process.Start())
                    throw new InvalidOperationException("Process.Start returned false.");

                lock (_processLock) _process = process;
                _lastStderr = "";
                process.BeginErrorReadLine();
                Task.Run(() => ReadProtocol(process, sessionId));
            }
            catch (Exception ex)
            {
                Process process;
                lock (_processLock)
                {
                    process = _process;
                    _process = null;
                }
                if (process != null)
                {
                    MainWindow.StopPreviewProcess(process);
                    try { process.Dispose(); } catch { }
                }
                if (sessionId == Volatile.Read(ref _sessionGeneration))
                    SetFailure(ex.Message);
            }
        }

        public void SetFailure(string message)
        {
            SetStatus(_failedText + " " + (message ?? ""));
        }

        private void PreviewWindow_Closing(object sender, CancelEventArgs e)
        {
            _closing = true;
            ReleaseImagePanHandlers();
            Process process;
            lock (_processLock) process = _process;
            if (process == null) return;

            // Closing stdin releases Python's control reader and lets it remove
            // the temporary STFT cache. Closing stdout unblocks a pending write.
            try { process.StandardInput.Close(); }
            catch { }
            try { process.StandardOutput.BaseStream.Dispose(); }
            catch { }
            MainWindow.StopPreviewProcess(process);
        }

        private void ReadProtocol(Process process, int sessionId)
        {
            try
            {
                Stream stream = process.StandardOutput.BaseStream;
                byte[] envelope = new byte[ProtocolHeaderSize];
                while (!_closing && sessionId == Volatile.Read(ref _sessionGeneration))
                {
                    if (!ReadExactly(stream, envelope, 0, envelope.Length, true)) break;
                    if (envelope[0] != (byte)'A' || envelope[1] != (byte)'W' ||
                        envelope[2] != (byte)'S' || envelope[3] != (byte)'P')
                        throw new InvalidDataException("Invalid AWSP message magic.");
                    if (envelope[4] != 2 && envelope[4] != 3 && envelope[4] != 4 && envelope[4] != 5 && envelope[4] != 6)
                        throw new InvalidDataException("Unsupported AWSP protocol version: " + envelope[4] + ".");
                    if (envelope[6] != 0 || envelope[7] != 0)
                        throw new InvalidDataException("AWSP reserved header bits must be zero.");

                    if (_headerRead && envelope[4] != _protocolVersion)
                        throw new InvalidDataException("AWSP message envelope version does not match HEADER protocol_version.");

                    byte type = envelope[5];
                    uint payloadLength = ReadUInt32(envelope, 8);
                    if (payloadLength > MaxPayloadBytes)
                        throw new InvalidDataException("AWSP message is too large.");
                    byte[] payload = new byte[(int)payloadLength];
                    if (payload.Length > 0 && !ReadExactly(stream, payload, 0, payload.Length, false))
                        throw new EndOfStreamException("AWSP message ended before its payload was complete.");

                    if (!_headerRead && type == 1)
                    {
                        int declaredVersion;
                        string headerJson = Encoding.UTF8.GetString(payload);
                        if (!TryGetJsonInt(headerJson, "protocol_version", out declaredVersion) ||
                            declaredVersion != envelope[4])
                            throw new InvalidDataException("AWSP HEADER protocol_version does not match its message envelope.");
                    }

                    if (sessionId != Volatile.Read(ref _sessionGeneration)) break;
                    ProcessMessage(type, payload, sessionId);
                    if (type == 6) break;
                }

                if (!process.WaitForExit(5000))
                    MainWindow.StopPreviewProcess(process);
                if (process.HasExited) process.WaitForExit();
                if (!_closing && sessionId == Volatile.Read(ref _sessionGeneration) && !_gotDone && !_gotError)
                {
                    string detail;
                    lock (_processLock) detail = _lastStderr;
                    if (string.IsNullOrWhiteSpace(detail))
                        detail = "The preview stream ended before DONE.";
                    SetFailure(detail, sessionId);
                }
                else if (!_closing && sessionId == Volatile.Read(ref _sessionGeneration) && !_gotError && process.HasExited && process.ExitCode != 0)
                {
                    string detail;
                    lock (_processLock) detail = _lastStderr;
                    SetFailure(string.IsNullOrWhiteSpace(detail)
                        ? "AW.exe exited with code " + process.ExitCode + "."
                        : detail, sessionId);
                }
            }
            catch (Exception ex)
            {
                if (!_closing && sessionId == Volatile.Read(ref _sessionGeneration))
                {
                    string detail;
                    lock (_processLock) detail = _lastStderr;
                    SetFailure(string.IsNullOrWhiteSpace(detail) ? ex.Message : detail, sessionId);
                    MainWindow.StopPreviewProcess(process);
                }
            }
            finally
            {
                try
                {
                    if (!process.HasExited && !process.WaitForExit(1500))
                        MainWindow.StopPreviewProcess(process);
                    if (!process.HasExited) MainWindow.StopPreviewProcess(process);
                    if (process.HasExited) process.WaitForExit();
                }
                catch { }
                lock (_processLock)
                {
                    if (ReferenceEquals(_process, process))
                        _process = null;
                }
                try { process.Dispose(); }
                catch { }
            }
        }

        private void ProcessMessage(byte type, byte[] payload, int sessionId)
        {
            if (_closing || sessionId != Volatile.Read(ref _sessionGeneration)) return;
            switch (type)
            {
                case 1:
                    ReadHeader(payload);
                    break;
                case 2:
                    if (!_headerRead)
                        throw new InvalidDataException("PALETTE arrived before HEADER.");
                    if (payload.Length != 1024)
                        throw new InvalidDataException("PALETTE must contain exactly 1024 bytes.");
                    _palette = payload;
                    break;
                case 3:
                    ReadBackground(payload, sessionId);
                    break;
                case 4:
                    ReadFrame(payload, sessionId);
                    break;
                case 5:
                    if (payload.Length != 0)
                        throw new InvalidDataException("DONE payload must be empty.");
                    if (!_finalFrameReceived || !_edgeReceived)
                        throw new InvalidDataException("DONE arrived before the final FRAME and FRAME_EDGE.");
                    _gotDone = true;
                    DispatchUi(() =>
                    {
                        RefreshFrequencyGuideLines();
                        if (_fullResolutionViewPending) return;
                        ShowPreviewStatus(_zoomUnavailable ? _zoomUnavailableText : _finishedText);
                        UpdatePreviewToolbarStates();
                    }, sessionId);
                    break;
                case 6:
                    _gotError = true;
                    SetFailure(Encoding.UTF8.GetString(payload), sessionId);
                    break;
                case 7:
                    ReadFrameEdge(payload, sessionId);
                    break;
                case 10:
                    ReadFullResolutionView(payload, sessionId);
                    break;
                case 11:
                    ReadFullResolutionViewStarted(payload, sessionId);
                    break;
                case 12:
                    ReadFullResolutionZoomUnavailable(payload, sessionId);
                    break;
                case 13:
                    ReadFrameReplacement(payload, sessionId);
                    break;
                default:
                    throw new InvalidDataException("Unknown AWSP message type: " + type + ".");
            }
        }

        private void ReadHeader(byte[] payload)
        {
            string json = Encoding.UTF8.GetString(payload);
            int protocolVersion, sampleRate, bw, bh, edgeThickness;
            string paletteFormat, frameFormat, edgeFormat;
            bool fullResolutionZoom;
            if (!TryGetJsonInt(json, "protocol_version", out protocolVersion) ||
                (protocolVersion != 2 && protocolVersion != 3 && protocolVersion != 4 && protocolVersion != 5 && protocolVersion != 6) ||
                !TryGetJsonInt(json, "sample_rate", out sampleRate) || sampleRate <= 0 ||
                !TryGetJsonString(json, "palette_format", out paletteFormat) || paletteFormat != "BGRA32" ||
                !TryGetJsonString(json, "frame_format", out frameFormat) || frameFormat != "Indexed8" ||
                !TryGetJsonString(json, "frame_edge_format", out edgeFormat) || edgeFormat != "BGRA32" ||
                !TryGetJsonInt(json, "frame_edge_thickness_px", out edgeThickness) || edgeThickness != 1 ||
                !TryGetJsonBool(json, "full_resolution_zoom", out fullResolutionZoom) ||
                !TryGetJsonInt(json, "background_width", out bw) ||
                !TryGetJsonInt(json, "background_height", out bh))
                throw new InvalidDataException("HEADER has no valid background dimensions.");

            // v6 adds measured bitrate metadata. Older previews remain valid and
            // simply leave the rate panel blank.
            string codecName = "";
            string bitrateBasis = "file";
            double streamRateRaw = -1.0;
            double fileRateRaw = -1.0;
            if (protocolVersion >= 6)
            {
                if (!TryGetJsonString(json, "codec_name", out codecName) ||
                    !TryGetJsonString(json, "bitrate_basis", out bitrateBasis) ||
                    !TryGetJsonDouble(json, "stream_bitrate_kbps", out streamRateRaw) ||
                    !TryGetJsonDouble(json, "file_bitrate_kbps", out fileRateRaw) ||
                    (bitrateBasis != "stream" && bitrateBasis != "packets" && bitrateBasis != "pcm" && bitrateBasis != "file") ||
                    streamRateRaw < -1.0 || streamRateRaw > 10000000.0 ||
                    fileRateRaw < -1.0 || fileRateRaw > 10000000.0)
                    throw new InvalidDataException("HEADER contains invalid bitrate metadata.");
            }

            Match rect = Regex.Match(json, "\\\"plot_rect\\\"\\s*:\\s*\\{([^}]*)\\}");
            if (!rect.Success ||
                !TryGetJsonInt(rect.Groups[1].Value, "x", out _plotX) ||
                !TryGetJsonInt(rect.Groups[1].Value, "y", out _plotY) ||
                !TryGetJsonInt(rect.Groups[1].Value, "width", out _plotWidth) ||
                !TryGetJsonInt(rect.Groups[1].Value, "height", out _plotHeight))
                throw new InvalidDataException("HEADER has no valid plot_rect.");

            Match guideRect = Regex.Match(json, "\\\"guide_rect\\\"\\s*:\\s*\\{([^}]*)\\}");
            if (!guideRect.Success ||
                !TryGetJsonDouble(guideRect.Groups[1].Value, "x", out _baseGuidePlotX) ||
                !TryGetJsonDouble(guideRect.Groups[1].Value, "y", out _baseGuidePlotY) ||
                !TryGetJsonDouble(guideRect.Groups[1].Value, "width", out _baseGuidePlotWidth) ||
                !TryGetJsonDouble(guideRect.Groups[1].Value, "height", out _baseGuidePlotHeight))
                throw new InvalidDataException("HEADER has no valid guide_rect.");

            if (bw <= 0 || bh <= 0 || bw > 20000 || bh > 20000 ||
                _plotX < 1 || _plotY < 1 || _plotWidth <= 0 || _plotHeight <= 0 ||
                _plotX + _plotWidth >= bw || _plotY + _plotHeight >= bh ||
                !IsValidGuideRect(_baseGuidePlotX, _baseGuidePlotY, _baseGuidePlotWidth,
                                  _baseGuidePlotHeight, bw, bh))
                throw new InvalidDataException("HEADER contains invalid bitmap or plot dimensions.");

            bool edgeRequired;
            if (!TryGetJsonBool(json, "frame_edge_required", out edgeRequired) || !edgeRequired)
                throw new InvalidDataException("This receiver requires FRAME_EDGE support.");

            _guidePlotX = _baseGuidePlotX;
            _guidePlotY = _baseGuidePlotY;
            _guidePlotWidth = _baseGuidePlotWidth;
            _guidePlotHeight = _baseGuidePlotHeight;
            _protocolVersion = protocolVersion;
            _sampleRate = sampleRate;
            _codecName = codecName;
            _bitrateBasis = bitrateBasis;
            _streamBitrateKbps = streamRateRaw > 0.0 ? (double?)streamRateRaw : null;
            _fileBitrateKbps = fileRateRaw > 0.0 ? (double?)fileRateRaw : null;
            _backgroundWidth = bw;
            _backgroundHeight = bh;
            _fullResolutionZoomSupported = fullResolutionZoom;
            _headerRead = true;
            DispatchUi(UpdateBitrateStatus, Volatile.Read(ref _sessionGeneration));
        }

        private void UpdateBitrateStatus()
        {
            if (_bitrateStatusText == null) return;
            var parts = new List<string>();
            if (_streamBitrateKbps.HasValue)
            {
                bool isPcm = _bitrateBasis == "pcm" || (_codecName ?? "").StartsWith("pcm_", StringComparison.OrdinalIgnoreCase);
                string label = isPcm ? "PCM" : "Stream avg";
                parts.Add(label + " " + _streamBitrateKbps.Value.ToString("0.#", CultureInfo.InvariantCulture) + " kbps");
            }
            else if (_fileBitrateKbps.HasValue)
            {
                parts.Add("File avg " + _fileBitrateKbps.Value.ToString("0.#", CultureInfo.InvariantCulture) + " kbps");
            }
            _bitrateStatusText.Text = string.Join("  ·  ", parts);
            string bitrateTooltip = BuildBitrateTooltip();
            // An empty tooltip string is shown by WPF as a small empty frame; disable it instead.
            _bitrateStatusText.ToolTip = string.IsNullOrWhiteSpace(bitrateTooltip) ? null : bitrateTooltip;
            _bitrateStatusText.Foreground = Theme.Brush("TextDim");
        }

        private string BuildBitrateTooltip()
        {
            var lines = new List<string>();
            if (!string.IsNullOrWhiteSpace(_codecName)) lines.Add("Codec: " + _codecName);
            if (_streamBitrateKbps.HasValue)
            {
                bool isPcm = _bitrateBasis == "pcm" || (_codecName ?? "").StartsWith("pcm_", StringComparison.OrdinalIgnoreCase);
                string rateDescription = isPcm
                    ? "Calculated PCM data rate: "
                    : (_bitrateBasis == "packets"
                        ? "Audio-stream average calculated from packet sizes: "
                        : "Measured audio-stream average: ");
                lines.Add(rateDescription + _streamBitrateKbps.Value.ToString("0.0", CultureInfo.InvariantCulture) + " kbps");
            }
            if (_fileBitrateKbps.HasValue)
                lines.Add("Whole-file average (includes container metadata): " +
                    _fileBitrateKbps.Value.ToString("0.0", CultureInfo.InvariantCulture) + " kbps");
            return string.Join(Environment.NewLine, lines);
        }

        private void ReadBackground(byte[] payload, int sessionId)
        {
            if (!_headerRead || _backgroundWidth <= 0 || _backgroundHeight <= 0 || _palette == null)
                throw new InvalidDataException("BACKGROUND arrived before HEADER or PALETTE.");
            long expected = 8L + (long)_backgroundWidth * _backgroundHeight * 4L;
            if (expected != payload.Length)
                throw new InvalidDataException("BACKGROUND size does not match its dimensions.");

            byte[] pixels = new byte[payload.Length - 8];
            Buffer.BlockCopy(payload, 8, pixels, 0, pixels.Length);
            DispatchUi(() =>
            {
                var bitmap = new WriteableBitmap(_backgroundWidth, _backgroundHeight,
                    96, 96, PixelFormats.Bgra32, null);
                bitmap.WritePixels(new Int32Rect(0, 0, _backgroundWidth, _backgroundHeight),
                    pixels, _backgroundWidth * 4, 0);
                _bitmap = bitmap;
                _image.Source = bitmap;
                if (_dropTarget != null) _dropTarget.SetEmptyStateVisible(false);
                SetImageHostSize(_backgroundWidth, _backgroundHeight);
                RefreshFrequencyGuideLines();
                UpdatePreviewToolbarStates();
                if (_fitToWindow) FitImageToWindow();
                else if (_zoomFactor > 1.001 && _fullResolutionZoomSupported)
                    RequestFullResolutionView();
            }, sessionId);
        }

        private void ReadFrame(byte[] payload, int sessionId)
        {
            if (_palette == null || _bitmap == null || _finalFrameReceived)
                throw new InvalidDataException("FRAME arrived before PALETTE/BACKGROUND or after the final FRAME.");
            if (payload.Length < 12)
                throw new InvalidDataException("FRAME payload is shorter than its prefix.");

            uint sequence = ReadUInt32(payload, 0);
            byte progress = payload[4];
            byte flags = payload[5];
            ushort reserved = ReadUInt16(payload, 6);
            uint filled = ReadUInt32(payload, 8);
            if (reserved != 0 || (flags & 0xFE) != 0 || filled == 0 || filled > _plotWidth || progress > 100)
                throw new InvalidDataException("FRAME prefix contains invalid values.");
            if ((int)sequence != _lastFrameSequence + 1)
                throw new InvalidDataException("FRAME sequence is not consecutive.");

            long expected = 12L + (long)_plotHeight * filled;
            if (expected != payload.Length)
                throw new InvalidDataException("FRAME data length does not match the plot dimensions.");

            int pixelCount = checked(_plotHeight * (int)filled);
            byte[] bgra = new byte[checked(pixelCount * 4)];
            int sourceOffset = 12;
            for (int i = 0, dst = 0; i < pixelCount; i++, dst += 4)
            {
                int paletteOffset = payload[sourceOffset + i] * 4;
                bgra[dst] = _palette[paletteOffset];
                bgra[dst + 1] = _palette[paletteOffset + 1];
                bgra[dst + 2] = _palette[paletteOffset + 2];
                bgra[dst + 3] = _palette[paletteOffset + 3];
            }

            int width = (int)filled;
            _lastAnalysisProgress = progress;
            DispatchUi(() =>
            {
                _bitmap.WritePixels(new Int32Rect(_plotX, _plotY, width, _plotHeight),
                    bgra, width * 4, 0);
                if (!_fullResolutionViewPending)
                {
                    ShowPreviewProgress(false, progress);
                }
            }, sessionId);

            _lastFrameSequence = (int)sequence;
            if ((flags & 1) != 0)
            {
                if (progress != 100 || filled != _plotWidth)
                    throw new InvalidDataException("Final FRAME must cover the complete plot at 100%.");
                _finalFrameReceived = true;
                _finalFrameSequence = (int)sequence;
            }
        }

        private void ReadFrameReplacement(byte[] payload, int sessionId)
        {
            if (!_finalFrameReceived || !_edgeReceived || _palette == null || _bitmap == null)
                throw new InvalidDataException("FRAME_REPLACEMENT arrived before the original final frame.");
            if (payload.Length < 12)
                throw new InvalidDataException("FRAME_REPLACEMENT payload is shorter than its prefix.");

            uint sequence = ReadUInt32(payload, 0);
            byte progress = payload[4];
            byte flags = payload[5];
            ushort reserved = ReadUInt16(payload, 6);
            uint filled = ReadUInt32(payload, 8);
            if (reserved != 0 || flags != 1 || progress != 100 || filled != _plotWidth ||
                (int)sequence != _lastFrameSequence + 1)
                throw new InvalidDataException("FRAME_REPLACEMENT prefix is invalid.");

            long expected = 12L + (long)_plotHeight * filled;
            if (expected != payload.Length)
                throw new InvalidDataException("FRAME_REPLACEMENT data length does not match the plot dimensions.");

            int pixelCount = checked(_plotHeight * (int)filled);
            byte[] bgra = new byte[checked(pixelCount * 4)];
            int sourceOffset = 12;
            for (int i = 0, dst = 0; i < pixelCount; i++, dst += 4)
            {
                int paletteOffset = payload[sourceOffset + i] * 4;
                bgra[dst] = _palette[paletteOffset];
                bgra[dst + 1] = _palette[paletteOffset + 1];
                bgra[dst + 2] = _palette[paletteOffset + 2];
                bgra[dst + 3] = _palette[paletteOffset + 3];
            }

            DispatchUi(() =>
            {
                _bitmap.WritePixels(new Int32Rect(_plotX, _plotY, _plotWidth, _plotHeight),
                    bgra, _plotWidth * 4, 0);
                _averageUpdatePending = false;
                if (_zoomFactor <= 1.001)
                    _image.Source = _bitmap;
                if (_gotDone)
                    ShowPreviewStatus(_zoomUnavailable ? _zoomUnavailableText : _finishedText);
                else
                    ShowPreviewProgress(false, _lastAnalysisProgress);
                UpdatePreviewToolbarStates();
            }, sessionId);
            _lastFrameSequence = (int)sequence;
        }

        private void ReadFrameEdge(byte[] payload, int sessionId)
        {
            if (!_finalFrameReceived || _edgeReceived)
                throw new InvalidDataException("FRAME_EDGE must follow the final FRAME exactly once.");
            if (payload.Length < 4)
                throw new InvalidDataException("FRAME_EDGE payload is too short.");
            uint sequence = ReadUInt32(payload, 0);
            if ((int)sequence != _finalFrameSequence)
                throw new InvalidDataException("FRAME_EDGE sequence does not match the final FRAME.");

            int edgeWidth = _plotWidth + 2;
            int edgePixels = checked(edgeWidth * 2 + _plotHeight * 2);
            int expected = checked(4 + edgePixels * 4);
            if (payload.Length != expected)
                throw new InvalidDataException("FRAME_EDGE size does not match the plot dimensions.");

            int topOffset = 4;
            int bottomOffset = topOffset + edgeWidth * 4;
            int leftOffset = bottomOffset + edgeWidth * 4;
            int rightOffset = leftOffset + _plotHeight * 4;
            DispatchUi(() =>
            {
                _bitmap.WritePixels(new Int32Rect(_plotX - 1, _plotY - 1, edgeWidth, 1),
                    payload, edgeWidth * 4, topOffset);
                _bitmap.WritePixels(new Int32Rect(_plotX - 1, _plotY + _plotHeight, edgeWidth, 1),
                    payload, edgeWidth * 4, bottomOffset);
                _bitmap.WritePixels(new Int32Rect(_plotX - 1, _plotY, 1, _plotHeight),
                    payload, 4, leftOffset);
                _bitmap.WritePixels(new Int32Rect(_plotX + _plotWidth, _plotY, 1, _plotHeight),
                    payload, 4, rightOffset);
                if (_averageUpdatePending)
                {
                    _averageUpdatePending = false;
                    UpdatePreviewToolbarStates();
                }
            }, sessionId);
            _edgeReceived = true;
        }

        private void ReadFullResolutionViewStarted(byte[] payload, int sessionId)
        {
            if (!_fullResolutionZoomSupported || payload.Length != 8)
                throw new InvalidDataException("FULL_RESOLUTION_RENDER_STARTED must contain an 8-byte request prefix.");

            uint requestId = ReadUInt32(payload, 0);
            float requestedScale = BitConverter.ToSingle(payload, 4);
            if (float.IsNaN(requestedScale) || float.IsInfinity(requestedScale) ||
                requestedScale <= 1.0f || requestedScale > 4.0f)
                throw new InvalidDataException("FULL_RESOLUTION_RENDER_STARTED contains an invalid scale.");
            if ((int)requestId != _latestViewRequestId)
                return;

            DispatchUi(() =>
            {
                if (_closing || (int)requestId != _latestViewRequestId) return;
                _fullResolutionViewPending = true;
                BeginFullResolutionRender(requestedScale);
                UpdatePreviewToolbarStates();
            }, sessionId);
        }

        private void ReadFullResolutionZoomUnavailable(byte[] payload, int sessionId)
        {
            if (payload.Length > 4096)
                throw new InvalidDataException("FULL_RESOLUTION_ZOOM_UNAVAILABLE message is too large.");

            // The optional raw STFT cache can fail to create or run out of disk
            // space after preview has started.  Keep the base preview alive and
            // fall back to normal bitmap scaling instead of treating this as a
            // fatal protocol error.
            DispatchUi(() =>
            {
                if (_closing) return;
                _fullResolutionZoomSupported = false;
                _fullResolutionViewPending = false;
                _zoomUnavailable = true;
                // AW keeps the reduction the session started with (see disable_preview_zoom).
                _averageModeEnabled = _sessionStartedAverage;
                _averageUpdatePending = false;
                UpdateAverageModeControls();
                _latestViewRequestId = Interlocked.Increment(ref _nextViewRequestId);
                ShowBaseBitmap();
                if (_gotDone)
                    ShowPreviewStatus(_zoomUnavailableText);
                else
                    ShowPreviewProgress(false, _lastAnalysisProgress);
                UpdatePreviewToolbarStates();
            }, sessionId);
        }

        private void ReadFullResolutionView(byte[] payload, int sessionId)
        {
            if (!_fullResolutionZoomSupported || payload.Length < 32)
                throw new InvalidDataException("FULL_RESOLUTION_VIEW arrived without capability or a valid header.");

            uint requestId = ReadUInt32(payload, 0);
            uint width = ReadUInt32(payload, 4);
            uint height = ReadUInt32(payload, 8);
            float renderedScale = BitConverter.ToSingle(payload, 12);
            double guideX = BitConverter.ToSingle(payload, 16);
            double guideY = BitConverter.ToSingle(payload, 20);
            double guideWidth = BitConverter.ToSingle(payload, 24);
            double guideHeight = BitConverter.ToSingle(payload, 28);
            if (width == 0 || height == 0 || width > 12000 || height > 12000 ||
                float.IsNaN(renderedScale) || float.IsInfinity(renderedScale) ||
                renderedScale <= 1.0f || renderedScale > 4.0f ||
                !IsValidGuideRect(guideX, guideY, guideWidth, guideHeight, width, height))
                throw new InvalidDataException("FULL_RESOLUTION_VIEW contains invalid dimensions, scale or guide geometry.");

            long expected = 32L + (long)width * height * 4L;
            if (expected != payload.Length)
                throw new InvalidDataException("FULL_RESOLUTION_VIEW byte count does not match its dimensions.");
            if ((int)requestId != _latestViewRequestId)
                return;

            byte[] pixels = new byte[payload.Length - 32];
            Buffer.BlockCopy(payload, 32, pixels, 0, pixels.Length);
            BitmapSource bitmap = BitmapSource.Create((int)width, (int)height,
                96, 96, PixelFormats.Bgra32, null, pixels, checked((int)width * 4));
            bitmap.Freeze();

            DispatchUi(() =>
            {
                if (_closing || (int)requestId != _latestViewRequestId) return;
                _fullResolutionViewPending = false;
                _averageUpdatePending = false;
                _renderedZoomFactor = renderedScale;
                _guidePlotX = guideX;
                _guidePlotY = guideY;
                _guidePlotWidth = guideWidth;
                _guidePlotHeight = guideHeight;
                _image.Source = bitmap;
                SetImageHostSize(width, height);
                if (_gotDone)
                    ShowPreviewStatus(_zoomUnavailable ? _zoomUnavailableText : _finishedText);
                else
                    ShowPreviewProgress(false, _lastAnalysisProgress);
                UpdatePreviewToolbarStates();
                double transform = _zoomFactor / Math.Max(1.0, _renderedZoomFactor);
                _imageScale.ScaleX = transform;
                _imageScale.ScaleY = transform;
                RefreshFrequencyGuideLines();
            }, sessionId);
        }

        private void DispatchUi(Action action, int sessionId)
        {
            if (_closing || Dispatcher.HasShutdownStarted ||
                sessionId != Volatile.Read(ref _sessionGeneration)) return;
            try
            {
                Dispatcher.Invoke(new Action(() =>
                {
                    if (!_closing && sessionId == Volatile.Read(ref _sessionGeneration))
                        action();
                }));
            }
            catch (InvalidOperationException) { if (!_closing && sessionId == Volatile.Read(ref _sessionGeneration)) throw; }
            catch (TaskCanceledException) { if (!_closing && sessionId == Volatile.Read(ref _sessionGeneration)) throw; }
        }

        private void SetFailure(string message, int sessionId)
        {
            DispatchUi(() =>
            {
                ShowPreviewStatus(_failedText + " " + (message ?? ""));
                UpdatePreviewToolbarStates();
            }, sessionId);
        }

        private void SetStatus(string value)
        {
            if (_closing || Dispatcher.HasShutdownStarted) return;
            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!_closing) ShowPreviewStatus(value ?? "");
                }));
            }
            catch { }
        }

        private static bool ReadExactly(Stream stream, byte[] buffer, int offset, int count, bool allowCleanEof)
        {
            int read = 0;
            while (read < count)
            {
                int n = stream.Read(buffer, offset + read, count - read);
                if (n <= 0)
                {
                    if (read == 0 && allowCleanEof) return false;
                    throw new EndOfStreamException("Unexpected end of AWSP stream.");
                }
                read += n;
            }
            return true;
        }

        private static uint ReadUInt32(byte[] bytes, int offset)
        {
            return (uint)(bytes[offset] |
                (bytes[offset + 1] << 8) |
                (bytes[offset + 2] << 16) |
                (bytes[offset + 3] << 24));
        }

        private static ushort ReadUInt16(byte[] bytes, int offset)
        {
            return (ushort)(bytes[offset] | (bytes[offset + 1] << 8));
        }

        private static bool TryGetJsonInt(string json, string name, out int value)
        {
            Match m = Regex.Match(json, "\\\"" + Regex.Escape(name) + "\\\"\\s*:\\s*(-?\\d+)");
            return int.TryParse(m.Success ? m.Groups[1].Value : "", NumberStyles.Integer,
                CultureInfo.InvariantCulture, out value);
        }

        private static bool TryGetJsonDouble(string json, string name, out double value)
        {
            Match m = Regex.Match(json, "\\\"" + Regex.Escape(name) + "\\\"\\s*:\\s*([+-]?(?:\\d+(?:\\.\\d*)?|\\.\\d+)(?:[eE][+-]?\\d+)?)");
            return double.TryParse(m.Success ? m.Groups[1].Value : "", NumberStyles.Float,
                CultureInfo.InvariantCulture, out value) && !double.IsNaN(value) && !double.IsInfinity(value);
        }

        private static bool IsValidGuideRect(double x, double y, double width, double height,
                                             double imageWidth, double imageHeight)
        {
            return !double.IsNaN(x) && !double.IsInfinity(x) &&
                   !double.IsNaN(y) && !double.IsInfinity(y) &&
                   !double.IsNaN(width) && !double.IsInfinity(width) &&
                   !double.IsNaN(height) && !double.IsInfinity(height) &&
                   x >= 0.0 && y >= 0.0 && width > 0.0 && height > 0.0 &&
                   x + width <= imageWidth + 1.0 && y + height <= imageHeight + 1.0;
        }

        private static bool TryGetJsonString(string json, string name, out string value)
        {
            string pattern = "\"" + Regex.Escape(name) + "\"\\s*:\\s*\"([^\"]*)\"";
            Match m = Regex.Match(json, pattern);
            value = m.Success ? m.Groups[1].Value : "";
            return m.Success;
        }

        private static bool TryGetJsonBool(string json, string name, out bool value)
        {
            Match m = Regex.Match(json, "\\\"" + Regex.Escape(name) + "\\\"\\s*:\\s*(true|false)",
                RegexOptions.IgnoreCase);
            if (!m.Success) { value = false; return false; }
            return bool.TryParse(m.Groups[1].Value, out value);
        }
    }
}
/>
                        </Trigger>
                        <Trigger Property='IsPressed' Value='True'>
                            <Setter TargetName='ButtonBorder' Property='Background' Value='$RaisedPressed

        private void ToggleGuidesByUser()
        {
            SetFrequencyGuideLinesVisible(!_guideLinesVisible);
            if (!_rememberOptions) return;
            _rememberedGuides = _guideLinesVisible;
            DisableRememberIfNothingToKeep();
            NotifyRememberedOptions();
        }

        private void ToggleAverageByUser()
        {
            bool before = _averageModeEnabled;
            SetAverageMode(!before);
            // An unsupported file forces the mode off without the user choosing it: do not store that.
            if (!_rememberOptions || _averageModeEnabled == before) return;
            _rememberedAverage = _averageModeEnabled;
            DisableRememberIfNothingToKeep();
            NotifyRememberedOptions();
        }

        // "Remember" only makes sense while at least one of Frequency guides / Average is on.
        private bool HasOptionsToRemember { get { return _guideLinesVisible || _averageModeEnabled; } }

        // The user switched both options off: there is nothing left to keep, so Remember turns itself off.
        private void DisableRememberIfNothingToKeep()
        {
            if (_rememberedGuides || _rememberedAverage) return;
            _rememberOptions = false;
            UpdateRememberButton();
        }

        private void SetRememberOptions(bool remember)
        {
            if (remember && !HasOptionsToRemember) return;
            _rememberOptions = remember;
            // Turning it on stores what is on screen now; turning it off forgets the stored choices.
            _rememberedGuides = remember && _guideLinesVisible;
            _rememberedAverage = remember && _averageModeEnabled;
            UpdateRememberButton();
            NotifyRememberedOptions();
        }

        private void UpdateRememberButton()
        {
            if (_rememberButton == null) return;
            string label = _localize != null ? _localize("Remember") : "Remember";
            SetToggleState(_rememberButton, label, _rememberOptions);
            UpdateRememberButtonEnabled();
        }

        // Enabled only when the view is interactive AND guides or Average are on
        // (an already active Remember stays clickable so it can always be switched off).
        private void UpdateRememberButtonEnabled()
        {
            if (_rememberButton == null) return;
            _rememberButton.IsEnabled = CanInteractWithSpectrogram() &&
                (HasOptionsToRemember || _rememberOptions);
        }

        private void NotifyRememberedOptions()
        {
            Action<bool, bool, bool> handler = RememberedOptionsChanged;
            if (handler != null) handler(_rememberOptions, _rememberedGuides, _rememberedAverage);
        }

        // AW.exe is started in Average mode from the first frame when the choice is remembered.
        private string BuildStartArguments()
        {
            const string normal = "--spectro-preview";
            string args = _baseArguments ?? "";
            if (StartAverage && args.StartsWith(normal + " ", StringComparison.Ordinal))
                return normal + "-average" + args.Substring(normal.Length);
            return args;
        }

        private void SetAverageMode(bool enabled)
        {
            if (!_fullResolutionZoomSupported || _closing)
            {
                _averageModeEnabled = false;
                UpdateAverageModeControls();
                return;
            }
            if (_averageModeEnabled == enabled) return;

            Process process;
            lock (_processLock) process = _process;
            if (process == null || process.HasExited)
            {
                _averageModeEnabled = false;
                UpdateAverageModeControls();
                ShowPreviewStatus(_finishedText);
                return;
            }

            _averageModeEnabled = enabled;
            _averageUpdatePending = true;
            UpdateAverageModeControls();
            try
            {
                byte[] command = Encoding.ASCII.GetBytes(enabled ? "AVG=1\n" : "AVG=0\n");
                Stream input = process.StandardInput.BaseStream;
                input.Write(command, 0, command.Length);
                input.Flush();
                if (_gotDone)
                    ShowPreviewProgress(true, 0);
                if (!_fitToWindow && _zoomFactor > NativeZoomFactor + ZoomFactorEpsilon &&
                    _fullResolutionZoomSupported)
                    RequestFullResolutionView();
            }
            catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is InvalidOperationException)
            {
                _averageModeEnabled = !enabled;
                _averageUpdatePending = false;
                UpdateAverageModeControls();
                if (_gotDone) ShowPreviewStatus(ex.Message);
                else SetStatus(ex.Message);
            }
        }

        private void UpdateAverageModeControls()
        {
            SetToggleState(_averageModeButton, _averageModeText + " (A)", _averageModeEnabled);
            UpdatePreviewToolbarStates();
        }

        private void SetFrequencyGuideLinesVisible(bool visible)
        {
            _guideLinesVisible = visible;
            SetToggleState(_guideLinesButton, _frequencyGuidesButtonText + " (G)", visible);
            UpdateRememberButtonEnabled();
            RefreshFrequencyGuideLines();
        }

        private void SetImageHostSize(double width, double height)
        {
            _image.Width = width;
            _image.Height = height;
            _imageHost.Width = width;
            _imageHost.Height = height;
            _guideOverlay.Width = width;
            _guideOverlay.Height = height;
            RefreshFrequencyGuideLines();
            UpdateImagePanCursor();
        }

        // ---- Real-Time image panning ----
        // Pure math is kept separate from WPF input routing so the boundary and
        // offset rules can be tested independently from live mouse interaction.
        private static class ImagePanLogic
        {
            public const double OverflowThreshold = 0.5;

            public static bool CanScrollAxis(double extent, double viewport)
            {
                if (double.IsNaN(extent) || double.IsInfinity(extent) ||
                    double.IsNaN(viewport) || double.IsInfinity(viewport)) return false;
                return extent - viewport > OverflowThreshold;
            }

            public static double ClampOffset(double offset, double extent, double viewport)
            {
                if (double.IsNaN(offset) || double.IsInfinity(offset)) return 0.0;
                double max = Math.Max(0.0, extent - viewport);
                return Math.Max(0.0, Math.Min(max, offset));
            }

            public static double PanOffset(double startOffset, double mouseDelta,
                                           double extent, double viewport)
            {
                return ClampOffset(startOffset - mouseDelta, extent, viewport);
            }
        }

        private bool CanPanImageHorizontally()
        {
            return _imageScroll.HorizontalScrollBarVisibility != ScrollBarVisibility.Disabled &&
                   ImagePanLogic.CanScrollAxis(_imageScroll.ExtentWidth, _imageScroll.ViewportWidth);
        }

        private bool CanPanImageVertically()
        {
            return _imageScroll.VerticalScrollBarVisibility != ScrollBarVisibility.Disabled &&
                   ImagePanLogic.CanScrollAxis(_imageScroll.ExtentHeight, _imageScroll.ViewportHeight);
        }

        private bool CanPanImageNow()
        {
            return CanInteractWithSpectrogram() && _imageHost != null && _imageHost.IsVisible &&
                   _imageHost.Width > 0.0 && _imageHost.Height > 0.0 &&
                   (CanPanImageHorizontally() || CanPanImageVertically());
        }

        private bool IsInsideImageHost(object source)
        {
            DependencyObject node = source as DependencyObject;
            while (node != null)
            {
                if (ReferenceEquals(node, _imageHost)) return true;
                if (ReferenceEquals(node, _imageScroll)) return false;
                node = node is Visual ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);
            }
            return false;
        }

        private void ImageScroll_QueryCursor(object sender, QueryCursorEventArgs e)
        {
            if (_closing) return;
            // The move cursor is a drag state, not a hover hint. Keep the ordinary
            // Windows arrow until an eligible left-button pan has actually begun.
            if (_isPanningImage && Mouse.LeftButton == MouseButtonState.Pressed)
            {
                e.Cursor = Cursors.ScrollAll;
                e.Handled = true;
            }
        }

        private void ImageScroll_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (_closing || _isPanningImage || !IsInsideImageHost(e.OriginalSource) || !CanPanImageNow())
                return;

            _panOrigin = e.GetPosition(_imageScroll);
            _panStartHorizontalOffset = _imageScroll.HorizontalOffset;
            _panStartVerticalOffset = _imageScroll.VerticalOffset;
            _isPanningImage = true;
            if (!_imageScroll.CaptureMouse())
            {
                _isPanningImage = false;
                return;
            }
            e.Handled = true;
            UpdateImagePanCursor();
        }

        private void ImageScroll_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (!_isPanningImage) return;
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                EndImagePan();
                return;
            }

            Point current = e.GetPosition(_imageScroll);
            double deltaX = current.X - _panOrigin.X;
            double deltaY = current.Y - _panOrigin.Y;
            if (CanPanImageHorizontally())
            {
                _imageScroll.ScrollToHorizontalOffset(ImagePanLogic.PanOffset(
                    _panStartHorizontalOffset, deltaX,
                    _imageScroll.ExtentWidth, _imageScroll.ViewportWidth));
            }
            if (CanPanImageVertically())
            {
                _imageScroll.ScrollToVerticalOffset(ImagePanLogic.PanOffset(
                    _panStartVerticalOffset, deltaY,
                    _imageScroll.ExtentHeight, _imageScroll.ViewportHeight));
            }
            e.Handled = true;
        }

        private void ImageScroll_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_isPanningImage) return;
            EndImagePan();
            e.Handled = true;
        }

        private void ImageScroll_LostMouseCapture(object sender, MouseEventArgs e)
        {
            if (_isPanningImage && !_imageScroll.IsMouseCaptured)
                EndImagePan();
        }

        private void ImageScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (e.ExtentWidthChange != 0.0 || e.ExtentHeightChange != 0.0 ||
                e.ViewportWidthChange != 0.0 || e.ViewportHeightChange != 0.0)
                UpdateImagePanCursor();
        }

        private void EndImagePan()
        {
            bool wasPanning = _isPanningImage;
            _isPanningImage = false;
            if (wasPanning && _imageScroll.IsMouseCaptured)
                _imageScroll.ReleaseMouseCapture();
            if (wasPanning) UpdateImagePanCursor();
        }

        private void UpdateImagePanCursor()
        {
            if (_closing || _panCursorRefreshPending || Dispatcher.HasShutdownStarted) return;
            _panCursorRefreshPending = true;
            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _panCursorRefreshPending = false;
                    if (!_closing) Mouse.UpdateCursor();
                }), System.Windows.Threading.DispatcherPriority.Input);
            }
            catch (InvalidOperationException)
            {
                _panCursorRefreshPending = false;
            }
        }

        private void ReleaseImagePanHandlers()
        {
            _isPanningImage = false;
            if (_imageScroll.IsMouseCaptured) _imageScroll.ReleaseMouseCapture();
            if (_imageQueryCursorHandler != null)
                _imageScroll.RemoveHandler(Mouse.QueryCursorEvent, _imageQueryCursorHandler);
            _imageScroll.PreviewMouseLeftButtonDown -= ImageScroll_PreviewMouseLeftButtonDown;
            _imageScroll.PreviewMouseMove -= ImageScroll_PreviewMouseMove;
            _imageScroll.PreviewMouseLeftButtonUp -= ImageScroll_PreviewMouseLeftButtonUp;
            _imageScroll.LostMouseCapture -= ImageScroll_LostMouseCapture;
            _imageScroll.ScrollChanged -= ImageScroll_ScrollChanged;
        }

        private void RefreshFrequencyGuideLines()
        {
            if (_guideOverlay == null) return;
            _guideOverlay.Children.Clear();
            if (!_guideLinesVisible || !_headerRead || _sampleRate <= 0 ||
                _guidePlotWidth <= 0 || _guidePlotHeight <= 0 ||
                double.IsNaN(_imageHost.Width) || double.IsNaN(_imageHost.Height) ||
                _imageHost.Width <= 0 || _imageHost.Height <= 0 ||
                !(_image.Source is BitmapSource currentBitmap))
                return;

            double nyquist = _sampleRate / 2.0;
            // Python supplies exact axes geometry for the bitmap currently displayed,
            // including each freshly rendered full-resolution zoom.
            double imageScaleX = _imageHost.Width / currentBitmap.PixelWidth;
            double imageScaleY = _imageHost.Height / currentBitmap.PixelHeight;
            double plotLeft = _guidePlotX * imageScaleX;
            double plotRight = (_guidePlotX + _guidePlotWidth) * imageScaleX;
            double plotTop = _guidePlotY * imageScaleY;
            double plotHeight = _guidePlotHeight * imageScaleY;
            double rasterScale = Math.Max(1.0, Math.Min(4.0, _renderedZoomFactor));

            foreach (double frequency in FrequencyGuideRules.GetFrequencies(nyquist))
            {
                if (frequency <= 0.0 || frequency >= nyquist) continue;
                double y = plotTop + plotHeight * (1.0 - frequency / nyquist);
                if (y <= plotTop || y >= plotTop + plotHeight) continue;
                _guideOverlay.Children.Add(new System.Windows.Shapes.Line
                {
                    X1 = plotLeft, X2 = plotRight, Y1 = y, Y2 = y,
                    Stroke = new SolidColorBrush(FrequencyGuideRules.StrokeColor),
                    StrokeThickness = FrequencyGuideRules.StrokeThickness * rasterScale,
                    StrokeDashArray = FrequencyGuideRules.CreateDashArray(FrequencyGuideRules.StrokeThickness),
                    StrokeDashCap = PenLineCap.Flat,
                    SnapsToDevicePixels = false,
                    IsHitTestVisible = false
                });
            }
        }

        // Reuse the preparation bar while Python builds a full-resolution zoom frame.
        // The main decode percentage is retained separately and restored when rendering ends.
        private void BeginFullResolutionRender(double scale)
        {
            if (_closing) return;
            ShowPreviewProgress(true, 0);
        }

        private void RestoreProgressAfterFullResolutionRender()
        {
            if (_closing) return;
            if (_gotDone)
                ShowPreviewStatus(_zoomUnavailable ? _zoomUnavailableText : _finishedText);
            else
                ShowPreviewProgress(false, _lastAnalysisProgress);
        }

        private void SetZoom(double factor, bool fitToWindow, bool animateFitTransition = false)
        {
            _imageScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            _imageScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            double previousZoomFactor = _zoomFactor;
            double clampedFactor = Math.Max(MinZoomFactor, Math.Min(MaxZoomFactor, factor));
            bool zoomChanged = Math.Abs(clampedFactor - _zoomFactor) > ZoomFactorEpsilon;
            bool fitModeChanged = _fitToWindow != fitToWindow;
            // Fit and 100% are explicit reset actions. They must restore the base
            // bitmap and normal status even when the numeric scale is unchanged.
            bool returnToBaseView = fitToWindow || clampedFactor <= NativeZoomFactor + ZoomFactorEpsilon;

            _fitToWindow = fitToWindow;
            if (!zoomChanged && !fitModeChanged && !returnToBaseView)
            {
                UpdateZoomButtonStates();
                return;
            }

            _zoomFactor = clampedFactor;
            if (fitToWindow)
                _fitZoomFactor = clampedFactor;

            if (returnToBaseView)
            {
                // Invalidate any outstanding FULL_RESOLUTION_VIEW response. This is
                // required even when Fit/100% leaves the numeric zoom unchanged.
                _latestViewRequestId = Interlocked.Increment(ref _nextViewRequestId);
                _fullResolutionViewPending = false;
                _renderedZoomFactor = 1.0;
                _imageScale.ScaleX = _zoomFactor;
                _imageScale.ScaleY = _zoomFactor;
                ShowBaseBitmap();
                if (animateFitTransition && previousZoomFactor > _zoomFactor + ZoomFactorEpsilon)
                    AnimateScaleTransform(_imageScale, previousZoomFactor, _zoomFactor);
                RestoreProgressAfterFullResolutionRender();
            }
            else if (_zoomFactor > NativeZoomFactor + ZoomFactorEpsilon &&
                     _fullResolutionZoomSupported && _headerRead)
            {
                // The transform bridges the short time while Python renders a
                // native-resolution view from the stored raw STFT history.
                double baseScale = Math.Max(1.0, _renderedZoomFactor);
                _imageScale.ScaleX = _zoomFactor / baseScale;
                _imageScale.ScaleY = _zoomFactor / baseScale;
                RequestFullResolutionView();
            }
            else
            {
                _latestViewRequestId = Interlocked.Increment(ref _nextViewRequestId);
                bool cancelledPendingRender = _fullResolutionViewPending;
                _fullResolutionViewPending = false;
                _renderedZoomFactor = 1.0;
                _imageScale.ScaleX = _zoomFactor;
                _imageScale.ScaleY = _zoomFactor;
                if (cancelledPendingRender)
                    RestoreProgressAfterFullResolutionRender();
            }
            UpdateZoomButtonStates();
            RefreshFrequencyGuideLines();
            UpdateImagePanCursor();
        }

        private static void AnimateScaleTransform(ScaleTransform transform, double from, double to)
        {
            if (transform == null || double.IsNaN(from) || double.IsInfinity(from) ||
                double.IsNaN(to) || double.IsInfinity(to)) return;
            var easeX = new CubicEase { EasingMode = EasingMode.EaseOut };
            var easeY = new CubicEase { EasingMode = EasingMode.EaseOut };
            var animationX = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(UiMotion.MediumMs))
            {
                EasingFunction = easeX,
                FillBehavior = FillBehavior.Stop
            };
            var animationY = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(UiMotion.MediumMs))
            {
                EasingFunction = easeY,
                FillBehavior = FillBehavior.Stop
            };
            transform.ScaleX = to;
            transform.ScaleY = to;
            transform.BeginAnimation(ScaleTransform.ScaleXProperty, animationX);
            transform.BeginAnimation(ScaleTransform.ScaleYProperty, animationY);
        }

        private void UpdateZoomButtonStates()
        {
            bool canZoom = CanInteractWithZoom() && _bitmap != null;
            if (_zoomOutButton != null)
            {
                _zoomOutButton.IsEnabled = canZoom &&
                    PreviewZoom.CanZoomOut(_fitToWindow, _zoomFactor, _fitZoomFactor);
            }
            if (_zoomInButton != null)
                _zoomInButton.IsEnabled = canZoom && PreviewZoom.CanZoomIn(_zoomFactor);
            if (_zoomLabel != null)
                _zoomLabel.Text = canZoom
                    ? PreviewWindowToolbar.FormatZoomLabel(_fitText, _fitToWindow, _zoomFactor)
                    : string.Empty;
        }

        private void ShowBaseBitmap()
        {
            if (_backgroundWidth <= 0 || _backgroundHeight <= 0 || _bitmap == null) return;
            _guidePlotX = _baseGuidePlotX;
            _guidePlotY = _baseGuidePlotY;
            _guidePlotWidth = _baseGuidePlotWidth;
            _guidePlotHeight = _baseGuidePlotHeight;
            _image.Source = _bitmap;
            SetImageHostSize(_backgroundWidth, _backgroundHeight);
            _imageScale.ScaleX = _zoomFactor;
            _imageScale.ScaleY = _zoomFactor;
            _renderedZoomFactor = 1.0;
            RefreshFrequencyGuideLines();
            UpdatePreviewToolbarStates();
        }

        private void RequestFullResolutionView()
        {
            if (_closing || _fitToWindow || !_fullResolutionZoomSupported || !_headerRead ||
                _zoomFactor <= NativeZoomFactor + ZoomFactorEpsilon)
                return;

            Process process;
            lock (_processLock) process = _process;
            if (process == null) return;

            int requestId = Interlocked.Increment(ref _nextViewRequestId);
            string command = string.Format(CultureInfo.InvariantCulture,
                "VIEW={0},{1:0.###}\n", requestId, _zoomFactor);
            byte[] bytes = Encoding.ASCII.GetBytes(command);
            _latestViewRequestId = requestId;
            _fullResolutionViewPending = true;
            BeginFullResolutionRender(_zoomFactor);
            UpdatePreviewToolbarStates();
            try
            {
                if (process.HasExited)
                {
                    _fullResolutionViewPending = false;
                    RestoreProgressAfterFullResolutionRender();
                    UpdatePreviewToolbarStates();
                    return;
                }
                Stream input = process.StandardInput.BaseStream;
                input.Write(bytes, 0, bytes.Length);
                input.Flush();
            }
            catch (IOException)
            {
                _fullResolutionViewPending = false;
                RestoreProgressAfterFullResolutionRender();
                UpdatePreviewToolbarStates();
            }
            catch (ObjectDisposedException)
            {
                _fullResolutionViewPending = false;
                RestoreProgressAfterFullResolutionRender();
                UpdatePreviewToolbarStates();
            }
            catch (InvalidOperationException)
            {
                _fullResolutionViewPending = false;
                RestoreProgressAfterFullResolutionRender();
                UpdatePreviewToolbarStates();
            }
        }

        private BitmapSource CreatePreviewExportBitmap(BitmapSource source)
        {
            if (source == null) throw new ArgumentNullException("source");
            int width = source.PixelWidth;
            int height = source.PixelHeight;
            var visual = new DrawingVisual();
            using (DrawingContext dc = visual.RenderOpen())
            {
                dc.DrawImage(source, new Rect(0, 0, width, height));
                if (_guideLinesVisible)
                    DrawFrequencyGuidesForExport(dc, width, height);
                if (_averageModeEnabled || _guideLinesVisible)
                    DrawPreviewExportBadges(dc, width, height, _renderedZoomFactor);
            }

            var result = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            result.Render(visual);
            result.Freeze();
            return result;
        }

        private void DrawFrequencyGuidesForExport(DrawingContext dc, int width, int height)
        {
            if (_sampleRate <= 0 || _guidePlotWidth <= 0 || _guidePlotHeight <= 0) return;
            double nyquist = _sampleRate / 2.0;
            var frequencies = FrequencyGuideRules.GetFrequencies(nyquist);

            double sx = _imageHost.Width / Math.Max(1.0, width);
            double sy = _imageHost.Height / Math.Max(1.0, height);
            double left = _guidePlotX * sx;
            double right = (_guidePlotX + _guidePlotWidth) * sx;
            double top = _guidePlotY * sy;
            double plotHeight = _guidePlotHeight * sy;
            // Keep exported guide styling proportional to the actual bitmap scale,
            // matching the Average / Frequency Guides badges in the same PNG.
            double rasterScale = Math.Max(1.0, Math.Min(4.0, _renderedZoomFactor));
            double guideThickness = FrequencyGuideRules.StrokeThickness * rasterScale;
            var guidePen = new Pen(new SolidColorBrush(FrequencyGuideRules.StrokeColor), guideThickness)
            {
                // Fixed multipliers make the dash period scale with guideThickness.
                DashStyle = new DashStyle(FrequencyGuideRules.CreateDashArray(FrequencyGuideRules.StrokeThickness), 0),
                DashCap = PenLineCap.Flat,
                StartLineCap = PenLineCap.Flat,
                EndLineCap = PenLineCap.Flat
            };
            guidePen.Freeze();

            foreach (double frequency in frequencies)
            {
                if (frequency <= 0.0 || frequency >= nyquist) continue;
                double y = top + plotHeight * (1.0 - frequency / nyquist);
                if (y <= top || y >= top + plotHeight) continue;
                // Preserve the continuous frequency-derived coordinate and single-stroke pen.
                dc.DrawLine(guidePen, new Point(left, y), new Point(right, y));
            }
        }

        private void DrawPreviewExportBadges(DrawingContext dc, int width, int height, double renderScale)
        {
            var labels = new List<string>();
            if (_averageModeEnabled)
                labels.Add("AVERAGE");
            if (_guideLinesVisible)
                labels.Add("FREQUENCY GUIDES");
            if (labels.Count == 0) return;

            var typeface = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal,
                FontWeights.Bold, FontStretches.Normal);
            // Full-resolution preview bitmaps are rendered at the requested native
            // zoom scale (up to 4x). Badge geometry must follow that same raster
            // scale, otherwise the labels become tiny relative to a 2x/4x PNG.
            double badgeScale = Math.Max(1.0, Math.Min(4.0, renderScale));
            double fontSize = 15.0 * badgeScale;
            double padX = 10.0 * badgeScale;
            double padY = 5.0 * badgeScale;
            double gap = 6.0 * badgeScale;
            double edgeMargin = 12.0 * badgeScale;
            double topMargin = 10.0 * badgeScale;
            double minimumLeft = 8.0 * badgeScale;
            double cornerRadius = 4.0 * badgeScale;
            double outlineThickness = 1.0 * badgeScale;
            var measured = new List<FormattedText>();
            var boxWidths = new List<double>();
            double totalWidth = 0.0;
            double boxHeight = 0.0;
            foreach (string label in labels)
            {
                var text = new FormattedText(label, CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight, typeface, fontSize, Brushes.White, 1.0);
                double boxWidth = text.WidthIncludingTrailingWhitespace + padX * 2.0;
                measured.Add(text);
                boxWidths.Add(boxWidth);
                totalWidth += boxWidth;
                boxHeight = Math.Max(boxHeight, text.Height + padY * 2.0);
            }
            totalWidth += gap * Math.Max(0, measured.Count - 1);
            double x = Math.Max(minimumLeft, width - totalWidth - edgeMargin);
            double y = topMargin;
            for (int i = 0; i < measured.Count; i++)
            {
                FormattedText text = measured[i];
                double boxWidth = boxWidths[i];
                var rect = new Rect(x, y, boxWidth, boxHeight);
                dc.DrawRoundedRectangle(
                    new SolidColorBrush(Color.FromArgb(224, 16, 19, 25)),
                    new Pen(new SolidColorBrush(Color.FromArgb(205, 220, 228, 238)), outlineThickness),
                    rect, cornerRadius, cornerRadius);
                dc.DrawText(text, new Point(x + padX, y + padY));
                x += boxWidth + gap;
            }
        }

        private void SaveCurrentImageAsPng()
        {
            if (_fullResolutionViewPending)
            {
                SetStatus(T("Please wait for the high-resolution render to finish before saving."));
                return;
            }

            if (_pngSaveInProgress)
            {
                SetStatus(T("A PNG is already being saved."));
                return;
            }

            var sourceBitmap = _image.Source as BitmapSource;
            if (sourceBitmap == null) return;

            var dialog = new SaveFileDialog
            {
                Title = _savePngText,
                Filter = _pngImageText + " (*.png)|*.png",
                DefaultExt = ".png",
                AddExtension = true,
                OverwritePrompt = true,
                FileName = Path.GetFileNameWithoutExtension(_sourcePath) + ".png"
            };
            if (dialog.ShowDialog(this) != true) return;

            // Encode with the same Python encoder as the normal export (AW.exe
            // --encode-png) so both give the same, much smaller PNG. WPF's own
            // PngBitmapEncoder is only a fallback: it has no compression settings
            // and writes files about twice the size.
            BitmapSource exportBitmap;
            int width;
            int height;
            byte[] pixels;
            try
            {
                // Save the visible analysis mode, not only the underlying bitmap:
                // Average and enabled frequency guides are baked into the PNG.
                exportBitmap = CreatePreviewExportBitmap(sourceBitmap);
                width = exportBitmap.PixelWidth;
                height = exportBitmap.PixelHeight;
                BitmapSource bgra = exportBitmap.Format == PixelFormats.Bgra32
                    ? exportBitmap
                    : (BitmapSource)new FormatConvertedBitmap(exportBitmap, PixelFormats.Bgra32, null, 0);
                pixels = new byte[checked(width * height * 4)];
                bgra.CopyPixels(pixels, width * 4, 0);
            }
            catch (Exception ex)
            {
                ShowWarning?.Invoke(this, _savePngFailedText + "\n\n" + ex.Message, Title);
                return;
            }

            string destination = dialog.FileName;
            string exePath = _exePath;
            bool optimizePngForSave = false;
            try { optimizePngForSave = PngOptimizationEnabled != null && PngOptimizationEnabled(); } catch { }
            _pngSaveInProgress = true;
            SetStatus(string.Format(CultureInfo.CurrentCulture, T("Saving PNG: {0}…"), Path.GetFileName(destination)));
            UpdatePreviewToolbarStates();
            int saveSessionId = Volatile.Read(ref _sessionGeneration);

            Task.Run(() =>
            {
                string error;
                bool ok = TryEncodePngWithBackend(exePath, pixels, width, height, destination, optimizePngForSave, out error);
                DispatchUi(() =>
                {
                    _pngSaveInProgress = false;
                    UpdatePreviewToolbarStates();
                    if (ok)
                    {
                        SetStatus(string.Format(CultureInfo.CurrentCulture, T("Saved PNG: {0}"), Path.GetFileName(destination)));
                        return;
                    }
                    // Fall back to the built-in WPF encoder rather than lose the save.
                    try
                    {
                        using (var file = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None))
                        {
                            var encoder = new PngBitmapEncoder();
                            encoder.Frames.Add(BitmapFrame.Create(exportBitmap));
                            encoder.Save(file);
                        }
                        SetStatus(string.Format(CultureInfo.CurrentCulture, T("Saved PNG: {0}"), Path.GetFileName(destination)));
                    }
                    catch (Exception ex)
                    {
                        ShowWarning?.Invoke(this, _savePngFailedText + "\n\n" + ex.Message
                            + (string.IsNullOrEmpty(error) ? "" : "\n\n" + error), Title);
                    }
                }, saveSessionId);
            });
        }

        private bool TryEncodePngWithBackend(string exePath, byte[] bgraPixels,
            int width, int height, string destination, bool optimizePng, out string error)
        {
            return PngEncodingBackend.TryEncode(exePath, bgraPixels, width, height,
                destination, optimizePng, _tempDirectoryOverride, out error);
        }

        private void ChangeZoom(double multiplier)
        {
            if (double.IsNaN(multiplier) || double.IsInfinity(multiplier) || multiplier <= 0)
                return;

            if (multiplier > 1.0)
            {
                if (!PreviewZoom.CanZoomIn(_zoomFactor)) return;
                SetZoom(PreviewZoom.NextZoomIn(_zoomFactor, multiplier), false);
                return;
            }

            bool toFit;
            double target;
            if (!PreviewZoom.NextZoomOut(_fitToWindow, _zoomFactor, _fitZoomFactor, multiplier,
                                         out toFit, out target))
                return;
            if (toFit) SetZoom(_fitZoomFactor, true, true);
            else SetZoom(target, false);
        }

        private void FitImageToWindow()
        {
            if (_imageScroll == null || _backgroundWidth <= 0 || _backgroundHeight <= 0) return;
            if (_imageScroll.ViewportWidth <= 0 || _imageScroll.ViewportHeight <= 0) return;
            double factor = PreviewZoom.FitFactor(_imageScroll.ViewportWidth, _imageScroll.ViewportHeight,
                                                  _backgroundWidth, _backgroundHeight);
            SetZoom(factor, true);
        }

        public void Start(string exePath, string arguments)
        {
            _exePath = exePath;
            _baseArguments = arguments;
            int sessionId = Interlocked.Increment(ref _sessionGeneration);
            StartProcess(sessionId);
        }

        // Replace the one-file preview in this same window. A generation token
        // prevents callbacks from the stopped process from touching the new session.
        public void StartSession(string sourcePath, string exePath, string arguments, string tempDirectoryOverride)
        {
            if (_closing || !IsVisible || string.IsNullOrWhiteSpace(sourcePath)) return;

            int sessionId = Interlocked.Increment(ref _sessionGeneration);
            Process previous;
            lock (_processLock)
            {
                previous = _process;
                _process = null;
            }
            if (previous != null)
            {
                try { previous.StandardInput.Close(); } catch { }
                try { previous.StandardOutput.BaseStream.Dispose(); } catch { }
                MainWindow.StopPreviewProcess(previous);
            }

            _sourcePath = sourcePath;
            Title = _windowTitle + " - " + Path.GetFileName(sourcePath);
            _exePath = exePath;
            _baseArguments = arguments;
            _tempDirectoryOverride = tempDirectoryOverride ?? "";
            ResetSessionVisuals();
            StartProcess(sessionId);
        }

        // Clear in place: stop the AW process and drop the image, but keep this same window
        // (position, size, maximized/normal state) as the empty shell.
        public void ResetToEmpty()
        {
            if (_closing || !IsVisible) return;

            Interlocked.Increment(ref _sessionGeneration);
            Process previous;
            lock (_processLock)
            {
                previous = _process;
                _process = null;
            }
            if (previous != null)
            {
                try { previous.StandardInput.Close(); } catch { }
                try { previous.StandardOutput.BaseStream.Dispose(); } catch { }
                MainWindow.StopPreviewProcess(previous);
            }

            _sourcePath = null;
            Title = _windowTitle;
            ResetSessionVisuals();
            _preparationProgress.IsIndeterminate = false;
            _preparationProgress.Visibility = Visibility.Collapsed;
            _status.Text = _previewClearedText ?? string.Empty;
            _status.Visibility = string.IsNullOrWhiteSpace(_previewClearedText) ? Visibility.Collapsed : Visibility.Visible;
            if (_dropTarget != null) _dropTarget.SetEmptyStateVisible(true);
            UpdatePreviewToolbarStates();
        }

        private void ResetSessionVisuals()
        {
            _gotDone = false;
            _gotError = false;
            _pngSaveInProgress = false;
            _lastStderr = "";
            _headerRead = false;
            _protocolVersion = 2;
            _codecName = "";
            _streamBitrateKbps = _fileBitrateKbps = null;
            _bitrateBasis = "file";
            UpdateBitrateStatus();
            _backgroundWidth = _backgroundHeight = _sampleRate = 0;
            _plotX = _plotY = _plotWidth = _plotHeight = 0;
            _guidePlotX = _guidePlotY = _guidePlotWidth = _guidePlotHeight = 0;
            _baseGuidePlotX = _baseGuidePlotY = _baseGuidePlotWidth = _baseGuidePlotHeight = 0;
            _palette = null;
            _bitmap = null;
            _image.Source = null;
            _image.Width = double.NaN;
            _image.Height = double.NaN;
            _imageHost.Width = double.NaN;
            _imageHost.Height = double.NaN;
            _guideOverlay.Width = double.NaN;
            _guideOverlay.Height = double.NaN;
            _guideOverlay.Children.Clear();
            _lastFrameSequence = -1;
            _finalFrameSequence = -1;
            _finalFrameReceived = false;
            _edgeReceived = false;
            _fullResolutionZoomSupported = false;
            _averageModeEnabled = StartAverage;
            _averageUpdatePending = false;
            _fullResolutionViewPending = false;
            _zoomUnavailable = false;
            _lastAnalysisProgress = 0;
            _renderedZoomFactor = 1.0;
            _latestViewRequestId = Interlocked.Increment(ref _nextViewRequestId);
            _fitToWindow = true;
            _zoomFactor = 1.0;
            _fitZoomFactor = 1.0;
            _imageScale.ScaleX = 1.0;
            _imageScale.ScaleY = 1.0;
            _imageScroll.ScrollToHorizontalOffset(0);
            _imageScroll.ScrollToVerticalOffset(0);
            _preparationProgress.Value = 0;
            _preparationProgress.IsIndeterminate = true;
            _preparationProgress.Visibility = Visibility.Visible;
            _status.Visibility = Visibility.Collapsed;
            _zoomLabel.Visibility = Visibility.Collapsed;
            if (_dropTarget != null) _dropTarget.SetEmptyStateVisible(false);
            SetFrequencyGuideLinesVisible(StartGuides);
            UpdateAverageModeControls();
            UpdatePreviewToolbarStates();
        }

        private void StartProcess(int sessionId)
        {
            try
            {
                _gotDone = false;
                _gotError = false;
                _headerRead = false;
                _protocolVersion = 2;
                _codecName = "";
                _streamBitrateKbps = _fileBitrateKbps = null;
                _bitrateBasis = "file";
                UpdateBitrateStatus();
                    _backgroundWidth = 0;
                _backgroundHeight = 0;
                _sampleRate = 0;
                SetFrequencyGuideLinesVisible(StartGuides);
                _guideOverlay.Children.Clear();
                _plotX = _plotY = _plotWidth = _plotHeight = 0;
                _guidePlotX = _guidePlotY = _guidePlotWidth = _guidePlotHeight = 0;
                _baseGuidePlotX = _baseGuidePlotY = _baseGuidePlotWidth = _baseGuidePlotHeight = 0;
                _palette = null;
                _bitmap = null;
                _lastFrameSequence = -1;
                _finalFrameSequence = -1;
                _finalFrameReceived = false;
                _edgeReceived = false;
                _fullResolutionZoomSupported = false;
                _sessionStartedAverage = StartAverage;
                _averageModeEnabled = _sessionStartedAverage;
                _averageUpdatePending = false;
                UpdateAverageModeControls();
                _fullResolutionViewPending = false;
                _zoomUnavailable = false;
                _lastAnalysisProgress = 0;
                _renderedZoomFactor = 1.0;
                _latestViewRequestId = -1;
                ShowPreviewProgress(true, 0);

                string startArguments = BuildStartArguments();
                var psi = new ProcessStartInfo
                {
                    FileName = _exePath,
                    Arguments = startArguments,
                    WorkingDirectory = Path.GetDirectoryName(_exePath),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardErrorEncoding = Encoding.UTF8
                };
                MainWindow.ApplyTempDirectoryEnvironment(psi, _tempDirectoryOverride);

                // An idle helper (AwWarmPool) already has Matplotlib loaded and gets the same argument
                // string a cold start would; stderr/stdout/stdin are attached below exactly as before.
                Process warmProcess;
                bool warmStarted = AwWarmPool.TryStartSession(AwWarmKind.Full, _exePath,
                    _tempDirectoryOverride, startArguments, out warmProcess);
                var process = warmStarted ? warmProcess : new Process { StartInfo = psi };
                process.ErrorDataReceived += (s, e) =>
                {
                    if (e.Data == null || string.IsNullOrWhiteSpace(e.Data)) return;
                    if (sessionId != Volatile.Read(ref _sessionGeneration)) return;
                    const string takRequiredMarker = "AW_TAK_REQUIRED|";
                    if (e.Data.StartsWith(takRequiredMarker, StringComparison.Ordinal))
                    {
                        if (_takcRequiredCallback != null)
                            _takcRequiredCallback(e.Data.Substring(takRequiredMarker.Length).Trim());
                        return;
                    }
                    lock (_processLock)
                        _lastStderr = e.Data.Length > 1500 ? e.Data.Substring(0, 1500) : e.Data;
                };

                if (!warmStarted && !process.Start())
                    throw new InvalidOperationException("Process.Start returned false.");

                lock (_processLock) _process = process;
                _lastStderr = "";
                process.BeginErrorReadLine();
                Task.Run(() => ReadProtocol(process, sessionId));
            }
            catch (Exception ex)
            {
                Process process;
                lock (_processLock)
                {
                    process = _process;
                    _process = null;
                }
                if (process != null)
                {
                    MainWindow.StopPreviewProcess(process);
                    try { process.Dispose(); } catch { }
                }
                if (sessionId == Volatile.Read(ref _sessionGeneration))
                    SetFailure(ex.Message);
            }
        }

        public void SetFailure(string message)
        {
            SetStatus(_failedText + " " + (message ?? ""));
        }

        private void PreviewWindow_Closing(object sender, CancelEventArgs e)
        {
            _closing = true;
            ReleaseImagePanHandlers();
            Process process;
            lock (_processLock) process = _process;
            if (process == null) return;

            // Closing stdin releases Python's control reader and lets it remove
            // the temporary STFT cache. Closing stdout unblocks a pending write.
            try { process.StandardInput.Close(); }
            catch { }
            try { process.StandardOutput.BaseStream.Dispose(); }
            catch { }
            MainWindow.StopPreviewProcess(process);
        }

        private void ReadProtocol(Process process, int sessionId)
        {
            try
            {
                Stream stream = process.StandardOutput.BaseStream;
                byte[] envelope = new byte[ProtocolHeaderSize];
                while (!_closing && sessionId == Volatile.Read(ref _sessionGeneration))
                {
                    if (!ReadExactly(stream, envelope, 0, envelope.Length, true)) break;
                    if (envelope[0] != (byte)'A' || envelope[1] != (byte)'W' ||
                        envelope[2] != (byte)'S' || envelope[3] != (byte)'P')
                        throw new InvalidDataException("Invalid AWSP message magic.");
                    if (envelope[4] != 2 && envelope[4] != 3 && envelope[4] != 4 && envelope[4] != 5 && envelope[4] != 6)
                        throw new InvalidDataException("Unsupported AWSP protocol version: " + envelope[4] + ".");
                    if (envelope[6] != 0 || envelope[7] != 0)
                        throw new InvalidDataException("AWSP reserved header bits must be zero.");

                    if (_headerRead && envelope[4] != _protocolVersion)
                        throw new InvalidDataException("AWSP message envelope version does not match HEADER protocol_version.");

                    byte type = envelope[5];
                    uint payloadLength = ReadUInt32(envelope, 8);
                    if (payloadLength > MaxPayloadBytes)
                        throw new InvalidDataException("AWSP message is too large.");
                    byte[] payload = new byte[(int)payloadLength];
                    if (payload.Length > 0 && !ReadExactly(stream, payload, 0, payload.Length, false))
                        throw new EndOfStreamException("AWSP message ended before its payload was complete.");

                    if (!_headerRead && type == 1)
                    {
                        int declaredVersion;
                        string headerJson = Encoding.UTF8.GetString(payload);
                        if (!TryGetJsonInt(headerJson, "protocol_version", out declaredVersion) ||
                            declaredVersion != envelope[4])
                            throw new InvalidDataException("AWSP HEADER protocol_version does not match its message envelope.");
                    }

                    if (sessionId != Volatile.Read(ref _sessionGeneration)) break;
                    ProcessMessage(type, payload, sessionId);
                    if (type == 6) break;
                }

                if (!process.WaitForExit(5000))
                    MainWindow.StopPreviewProcess(process);
                if (process.HasExited) process.WaitForExit();
                if (!_closing && sessionId == Volatile.Read(ref _sessionGeneration) && !_gotDone && !_gotError)
                {
                    string detail;
                    lock (_processLock) detail = _lastStderr;
                    if (string.IsNullOrWhiteSpace(detail))
                        detail = "The preview stream ended before DONE.";
                    SetFailure(detail, sessionId);
                }
                else if (!_closing && sessionId == Volatile.Read(ref _sessionGeneration) && !_gotError && process.HasExited && process.ExitCode != 0)
                {
                    string detail;
                    lock (_processLock) detail = _lastStderr;
                    SetFailure(string.IsNullOrWhiteSpace(detail)
                        ? "AW.exe exited with code " + process.ExitCode + "."
                        : detail, sessionId);
                }
            }
            catch (Exception ex)
            {
                if (!_closing && sessionId == Volatile.Read(ref _sessionGeneration))
                {
                    string detail;
                    lock (_processLock) detail = _lastStderr;
                    SetFailure(string.IsNullOrWhiteSpace(detail) ? ex.Message : detail, sessionId);
                    MainWindow.StopPreviewProcess(process);
                }
            }
            finally
            {
                try
                {
                    if (!process.HasExited && !process.WaitForExit(1500))
                        MainWindow.StopPreviewProcess(process);
                    if (!process.HasExited) MainWindow.StopPreviewProcess(process);
                    if (process.HasExited) process.WaitForExit();
                }
                catch { }
                lock (_processLock)
                {
                    if (ReferenceEquals(_process, process))
                        _process = null;
                }
                try { process.Dispose(); }
                catch { }
            }
        }

        private void ProcessMessage(byte type, byte[] payload, int sessionId)
        {
            if (_closing || sessionId != Volatile.Read(ref _sessionGeneration)) return;
            switch (type)
            {
                case 1:
                    ReadHeader(payload);
                    break;
                case 2:
                    if (!_headerRead)
                        throw new InvalidDataException("PALETTE arrived before HEADER.");
                    if (payload.Length != 1024)
                        throw new InvalidDataException("PALETTE must contain exactly 1024 bytes.");
                    _palette = payload;
                    break;
                case 3:
                    ReadBackground(payload, sessionId);
                    break;
                case 4:
                    ReadFrame(payload, sessionId);
                    break;
                case 5:
                    if (payload.Length != 0)
                        throw new InvalidDataException("DONE payload must be empty.");
                    if (!_finalFrameReceived || !_edgeReceived)
                        throw new InvalidDataException("DONE arrived before the final FRAME and FRAME_EDGE.");
                    _gotDone = true;
                    DispatchUi(() =>
                    {
                        RefreshFrequencyGuideLines();
                        if (_fullResolutionViewPending) return;
                        ShowPreviewStatus(_zoomUnavailable ? _zoomUnavailableText : _finishedText);
                        UpdatePreviewToolbarStates();
                    }, sessionId);
                    break;
                case 6:
                    _gotError = true;
                    SetFailure(Encoding.UTF8.GetString(payload), sessionId);
                    break;
                case 7:
                    ReadFrameEdge(payload, sessionId);
                    break;
                case 10:
                    ReadFullResolutionView(payload, sessionId);
                    break;
                case 11:
                    ReadFullResolutionViewStarted(payload, sessionId);
                    break;
                case 12:
                    ReadFullResolutionZoomUnavailable(payload, sessionId);
                    break;
                case 13:
                    ReadFrameReplacement(payload, sessionId);
                    break;
                default:
                    throw new InvalidDataException("Unknown AWSP message type: " + type + ".");
            }
        }

        private void ReadHeader(byte[] payload)
        {
            string json = Encoding.UTF8.GetString(payload);
            int protocolVersion, sampleRate, bw, bh, edgeThickness;
            string paletteFormat, frameFormat, edgeFormat;
            bool fullResolutionZoom;
            if (!TryGetJsonInt(json, "protocol_version", out protocolVersion) ||
                (protocolVersion != 2 && protocolVersion != 3 && protocolVersion != 4 && protocolVersion != 5 && protocolVersion != 6) ||
                !TryGetJsonInt(json, "sample_rate", out sampleRate) || sampleRate <= 0 ||
                !TryGetJsonString(json, "palette_format", out paletteFormat) || paletteFormat != "BGRA32" ||
                !TryGetJsonString(json, "frame_format", out frameFormat) || frameFormat != "Indexed8" ||
                !TryGetJsonString(json, "frame_edge_format", out edgeFormat) || edgeFormat != "BGRA32" ||
                !TryGetJsonInt(json, "frame_edge_thickness_px", out edgeThickness) || edgeThickness != 1 ||
                !TryGetJsonBool(json, "full_resolution_zoom", out fullResolutionZoom) ||
                !TryGetJsonInt(json, "background_width", out bw) ||
                !TryGetJsonInt(json, "background_height", out bh))
                throw new InvalidDataException("HEADER has no valid background dimensions.");

            // v6 adds measured bitrate metadata. Older previews remain valid and
            // simply leave the rate panel blank.
            string codecName = "";
            string bitrateBasis = "file";
            double streamRateRaw = -1.0;
            double fileRateRaw = -1.0;
            if (protocolVersion >= 6)
            {
                if (!TryGetJsonString(json, "codec_name", out codecName) ||
                    !TryGetJsonString(json, "bitrate_basis", out bitrateBasis) ||
                    !TryGetJsonDouble(json, "stream_bitrate_kbps", out streamRateRaw) ||
                    !TryGetJsonDouble(json, "file_bitrate_kbps", out fileRateRaw) ||
                    (bitrateBasis != "stream" && bitrateBasis != "packets" && bitrateBasis != "pcm" && bitrateBasis != "file") ||
                    streamRateRaw < -1.0 || streamRateRaw > 10000000.0 ||
                    fileRateRaw < -1.0 || fileRateRaw > 10000000.0)
                    throw new InvalidDataException("HEADER contains invalid bitrate metadata.");
            }

            Match rect = Regex.Match(json, "\\\"plot_rect\\\"\\s*:\\s*\\{([^}]*)\\}");
            if (!rect.Success ||
                !TryGetJsonInt(rect.Groups[1].Value, "x", out _plotX) ||
                !TryGetJsonInt(rect.Groups[1].Value, "y", out _plotY) ||
                !TryGetJsonInt(rect.Groups[1].Value, "width", out _plotWidth) ||
                !TryGetJsonInt(rect.Groups[1].Value, "height", out _plotHeight))
                throw new InvalidDataException("HEADER has no valid plot_rect.");

            Match guideRect = Regex.Match(json, "\\\"guide_rect\\\"\\s*:\\s*\\{([^}]*)\\}");
            if (!guideRect.Success ||
                !TryGetJsonDouble(guideRect.Groups[1].Value, "x", out _baseGuidePlotX) ||
                !TryGetJsonDouble(guideRect.Groups[1].Value, "y", out _baseGuidePlotY) ||
                !TryGetJsonDouble(guideRect.Groups[1].Value, "width", out _baseGuidePlotWidth) ||
                !TryGetJsonDouble(guideRect.Groups[1].Value, "height", out _baseGuidePlotHeight))
                throw new InvalidDataException("HEADER has no valid guide_rect.");

            if (bw <= 0 || bh <= 0 || bw > 20000 || bh > 20000 ||
                _plotX < 1 || _plotY < 1 || _plotWidth <= 0 || _plotHeight <= 0 ||
                _plotX + _plotWidth >= bw || _plotY + _plotHeight >= bh ||
                !IsValidGuideRect(_baseGuidePlotX, _baseGuidePlotY, _baseGuidePlotWidth,
                                  _baseGuidePlotHeight, bw, bh))
                throw new InvalidDataException("HEADER contains invalid bitmap or plot dimensions.");

            bool edgeRequired;
            if (!TryGetJsonBool(json, "frame_edge_required", out edgeRequired) || !edgeRequired)
                throw new InvalidDataException("This receiver requires FRAME_EDGE support.");

            _guidePlotX = _baseGuidePlotX;
            _guidePlotY = _baseGuidePlotY;
            _guidePlotWidth = _baseGuidePlotWidth;
            _guidePlotHeight = _baseGuidePlotHeight;
            _protocolVersion = protocolVersion;
            _sampleRate = sampleRate;
            _codecName = codecName;
            _bitrateBasis = bitrateBasis;
            _streamBitrateKbps = streamRateRaw > 0.0 ? (double?)streamRateRaw : null;
            _fileBitrateKbps = fileRateRaw > 0.0 ? (double?)fileRateRaw : null;
            _backgroundWidth = bw;
            _backgroundHeight = bh;
            _fullResolutionZoomSupported = fullResolutionZoom;
            _headerRead = true;
            DispatchUi(UpdateBitrateStatus, Volatile.Read(ref _sessionGeneration));
        }

        private void UpdateBitrateStatus()
        {
            if (_bitrateStatusText == null) return;
            var parts = new List<string>();
            if (_streamBitrateKbps.HasValue)
            {
                bool isPcm = _bitrateBasis == "pcm" || (_codecName ?? "").StartsWith("pcm_", StringComparison.OrdinalIgnoreCase);
                string label = isPcm ? "PCM" : "Stream avg";
                parts.Add(label + " " + _streamBitrateKbps.Value.ToString("0.#", CultureInfo.InvariantCulture) + " kbps");
            }
            else if (_fileBitrateKbps.HasValue)
            {
                parts.Add("File avg " + _fileBitrateKbps.Value.ToString("0.#", CultureInfo.InvariantCulture) + " kbps");
            }
            _bitrateStatusText.Text = string.Join("  ·  ", parts);
            string bitrateTooltip = BuildBitrateTooltip();
            // An empty tooltip string is shown by WPF as a small empty frame; disable it instead.
            _bitrateStatusText.ToolTip = string.IsNullOrWhiteSpace(bitrateTooltip) ? null : bitrateTooltip;
            _bitrateStatusText.Foreground = Theme.Brush("TextDim");
        }

        private string BuildBitrateTooltip()
        {
            var lines = new List<string>();
            if (!string.IsNullOrWhiteSpace(_codecName)) lines.Add("Codec: " + _codecName);
            if (_streamBitrateKbps.HasValue)
            {
                bool isPcm = _bitrateBasis == "pcm" || (_codecName ?? "").StartsWith("pcm_", StringComparison.OrdinalIgnoreCase);
                string rateDescription = isPcm
                    ? "Calculated PCM data rate: "
                    : (_bitrateBasis == "packets"
                        ? "Audio-stream average calculated from packet sizes: "
                        : "Measured audio-stream average: ");
                lines.Add(rateDescription + _streamBitrateKbps.Value.ToString("0.0", CultureInfo.InvariantCulture) + " kbps");
            }
            if (_fileBitrateKbps.HasValue)
                lines.Add("Whole-file average (includes container metadata): " +
                    _fileBitrateKbps.Value.ToString("0.0", CultureInfo.InvariantCulture) + " kbps");
            return string.Join(Environment.NewLine, lines);
        }

        private void ReadBackground(byte[] payload, int sessionId)
        {
            if (!_headerRead || _backgroundWidth <= 0 || _backgroundHeight <= 0 || _palette == null)
                throw new InvalidDataException("BACKGROUND arrived before HEADER or PALETTE.");
            long expected = 8L + (long)_backgroundWidth * _backgroundHeight * 4L;
            if (expected != payload.Length)
                throw new InvalidDataException("BACKGROUND size does not match its dimensions.");

            byte[] pixels = new byte[payload.Length - 8];
            Buffer.BlockCopy(payload, 8, pixels, 0, pixels.Length);
            DispatchUi(() =>
            {
                var bitmap = new WriteableBitmap(_backgroundWidth, _backgroundHeight,
                    96, 96, PixelFormats.Bgra32, null);
                bitmap.WritePixels(new Int32Rect(0, 0, _backgroundWidth, _backgroundHeight),
                    pixels, _backgroundWidth * 4, 0);
                _bitmap = bitmap;
                _image.Source = bitmap;
                if (_dropTarget != null) _dropTarget.SetEmptyStateVisible(false);
                SetImageHostSize(_backgroundWidth, _backgroundHeight);
                RefreshFrequencyGuideLines();
                UpdatePreviewToolbarStates();
                if (_fitToWindow) FitImageToWindow();
                else if (_zoomFactor > 1.001 && _fullResolutionZoomSupported)
                    RequestFullResolutionView();
            }, sessionId);
        }

        private void ReadFrame(byte[] payload, int sessionId)
        {
            if (_palette == null || _bitmap == null || _finalFrameReceived)
                throw new InvalidDataException("FRAME arrived before PALETTE/BACKGROUND or after the final FRAME.");
            if (payload.Length < 12)
                throw new InvalidDataException("FRAME payload is shorter than its prefix.");

            uint sequence = ReadUInt32(payload, 0);
            byte progress = payload[4];
            byte flags = payload[5];
            ushort reserved = ReadUInt16(payload, 6);
            uint filled = ReadUInt32(payload, 8);
            if (reserved != 0 || (flags & 0xFE) != 0 || filled == 0 || filled > _plotWidth || progress > 100)
                throw new InvalidDataException("FRAME prefix contains invalid values.");
            if ((int)sequence != _lastFrameSequence + 1)
                throw new InvalidDataException("FRAME sequence is not consecutive.");

            long expected = 12L + (long)_plotHeight * filled;
            if (expected != payload.Length)
                throw new InvalidDataException("FRAME data length does not match the plot dimensions.");

            int pixelCount = checked(_plotHeight * (int)filled);
            byte[] bgra = new byte[checked(pixelCount * 4)];
            int sourceOffset = 12;
            for (int i = 0, dst = 0; i < pixelCount; i++, dst += 4)
            {
                int paletteOffset = payload[sourceOffset + i] * 4;
                bgra[dst] = _palette[paletteOffset];
                bgra[dst + 1] = _palette[paletteOffset + 1];
                bgra[dst + 2] = _palette[paletteOffset + 2];
                bgra[dst + 3] = _palette[paletteOffset + 3];
            }

            int width = (int)filled;
            _lastAnalysisProgress = progress;
            DispatchUi(() =>
            {
                _bitmap.WritePixels(new Int32Rect(_plotX, _plotY, width, _plotHeight),
                    bgra, width * 4, 0);
                if (!_fullResolutionViewPending)
                {
                    ShowPreviewProgress(false, progress);
                }
            }, sessionId);

            _lastFrameSequence = (int)sequence;
            if ((flags & 1) != 0)
            {
                if (progress != 100 || filled != _plotWidth)
                    throw new InvalidDataException("Final FRAME must cover the complete plot at 100%.");
                _finalFrameReceived = true;
                _finalFrameSequence = (int)sequence;
            }
        }

        private void ReadFrameReplacement(byte[] payload, int sessionId)
        {
            if (!_finalFrameReceived || !_edgeReceived || _palette == null || _bitmap == null)
                throw new InvalidDataException("FRAME_REPLACEMENT arrived before the original final frame.");
            if (payload.Length < 12)
                throw new InvalidDataException("FRAME_REPLACEMENT payload is shorter than its prefix.");

            uint sequence = ReadUInt32(payload, 0);
            byte progress = payload[4];
            byte flags = payload[5];
            ushort reserved = ReadUInt16(payload, 6);
            uint filled = ReadUInt32(payload, 8);
            if (reserved != 0 || flags != 1 || progress != 100 || filled != _plotWidth ||
                (int)sequence != _lastFrameSequence + 1)
                throw new InvalidDataException("FRAME_REPLACEMENT prefix is invalid.");

            long expected = 12L + (long)_plotHeight * filled;
            if (expected != payload.Length)
                throw new InvalidDataException("FRAME_REPLACEMENT data length does not match the plot dimensions.");

            int pixelCount = checked(_plotHeight * (int)filled);
            byte[] bgra = new byte[checked(pixelCount * 4)];
            int sourceOffset = 12;
            for (int i = 0, dst = 0; i < pixelCount; i++, dst += 4)
            {
                int paletteOffset = payload[sourceOffset + i] * 4;
                bgra[dst] = _palette[paletteOffset];
                bgra[dst + 1] = _palette[paletteOffset + 1];
                bgra[dst + 2] = _palette[paletteOffset + 2];
                bgra[dst + 3] = _palette[paletteOffset + 3];
            }

            DispatchUi(() =>
            {
                _bitmap.WritePixels(new Int32Rect(_plotX, _plotY, _plotWidth, _plotHeight),
                    bgra, _plotWidth * 4, 0);
                _averageUpdatePending = false;
                if (_zoomFactor <= 1.001)
                    _image.Source = _bitmap;
                if (_gotDone)
                    ShowPreviewStatus(_zoomUnavailable ? _zoomUnavailableText : _finishedText);
                else
                    ShowPreviewProgress(false, _lastAnalysisProgress);
                UpdatePreviewToolbarStates();
            }, sessionId);
            _lastFrameSequence = (int)sequence;
        }

        private void ReadFrameEdge(byte[] payload, int sessionId)
        {
            if (!_finalFrameReceived || _edgeReceived)
                throw new InvalidDataException("FRAME_EDGE must follow the final FRAME exactly once.");
            if (payload.Length < 4)
                throw new InvalidDataException("FRAME_EDGE payload is too short.");
            uint sequence = ReadUInt32(payload, 0);
            if ((int)sequence != _finalFrameSequence)
                throw new InvalidDataException("FRAME_EDGE sequence does not match the final FRAME.");

            int edgeWidth = _plotWidth + 2;
            int edgePixels = checked(edgeWidth * 2 + _plotHeight * 2);
            int expected = checked(4 + edgePixels * 4);
            if (payload.Length != expected)
                throw new InvalidDataException("FRAME_EDGE size does not match the plot dimensions.");

            int topOffset = 4;
            int bottomOffset = topOffset + edgeWidth * 4;
            int leftOffset = bottomOffset + edgeWidth * 4;
            int rightOffset = leftOffset + _plotHeight * 4;
            DispatchUi(() =>
            {
                _bitmap.WritePixels(new Int32Rect(_plotX - 1, _plotY - 1, edgeWidth, 1),
                    payload, edgeWidth * 4, topOffset);
                _bitmap.WritePixels(new Int32Rect(_plotX - 1, _plotY + _plotHeight, edgeWidth, 1),
                    payload, edgeWidth * 4, bottomOffset);
                _bitmap.WritePixels(new Int32Rect(_plotX - 1, _plotY, 1, _plotHeight),
                    payload, 4, leftOffset);
                _bitmap.WritePixels(new Int32Rect(_plotX + _plotWidth, _plotY, 1, _plotHeight),
                    payload, 4, rightOffset);
                if (_averageUpdatePending)
                {
                    _averageUpdatePending = false;
                    UpdatePreviewToolbarStates();
                }
            }, sessionId);
            _edgeReceived = true;
        }

        private void ReadFullResolutionViewStarted(byte[] payload, int sessionId)
        {
            if (!_fullResolutionZoomSupported || payload.Length != 8)
                throw new InvalidDataException("FULL_RESOLUTION_RENDER_STARTED must contain an 8-byte request prefix.");

            uint requestId = ReadUInt32(payload, 0);
            float requestedScale = BitConverter.ToSingle(payload, 4);
            if (float.IsNaN(requestedScale) || float.IsInfinity(requestedScale) ||
                requestedScale <= 1.0f || requestedScale > 4.0f)
                throw new InvalidDataException("FULL_RESOLUTION_RENDER_STARTED contains an invalid scale.");
            if ((int)requestId != _latestViewRequestId)
                return;

            DispatchUi(() =>
            {
                if (_closing || (int)requestId != _latestViewRequestId) return;
                _fullResolutionViewPending = true;
                BeginFullResolutionRender(requestedScale);
                UpdatePreviewToolbarStates();
            }, sessionId);
        }

        private void ReadFullResolutionZoomUnavailable(byte[] payload, int sessionId)
        {
            if (payload.Length > 4096)
                throw new InvalidDataException("FULL_RESOLUTION_ZOOM_UNAVAILABLE message is too large.");

            // The optional raw STFT cache can fail to create or run out of disk
            // space after preview has started.  Keep the base preview alive and
            // fall back to normal bitmap scaling instead of treating this as a
            // fatal protocol error.
            DispatchUi(() =>
            {
                if (_closing) return;
                _fullResolutionZoomSupported = false;
                _fullResolutionViewPending = false;
                _zoomUnavailable = true;
                // AW keeps the reduction the session started with (see disable_preview_zoom).
                _averageModeEnabled = _sessionStartedAverage;
                _averageUpdatePending = false;
                UpdateAverageModeControls();
                _latestViewRequestId = Interlocked.Increment(ref _nextViewRequestId);
                ShowBaseBitmap();
                if (_gotDone)
                    ShowPreviewStatus(_zoomUnavailableText);
                else
                    ShowPreviewProgress(false, _lastAnalysisProgress);
                UpdatePreviewToolbarStates();
            }, sessionId);
        }

        private void ReadFullResolutionView(byte[] payload, int sessionId)
        {
            if (!_fullResolutionZoomSupported || payload.Length < 32)
                throw new InvalidDataException("FULL_RESOLUTION_VIEW arrived without capability or a valid header.");

            uint requestId = ReadUInt32(payload, 0);
            uint width = ReadUInt32(payload, 4);
            uint height = ReadUInt32(payload, 8);
            float renderedScale = BitConverter.ToSingle(payload, 12);
            double guideX = BitConverter.ToSingle(payload, 16);
            double guideY = BitConverter.ToSingle(payload, 20);
            double guideWidth = BitConverter.ToSingle(payload, 24);
            double guideHeight = BitConverter.ToSingle(payload, 28);
            if (width == 0 || height == 0 || width > 12000 || height > 12000 ||
                float.IsNaN(renderedScale) || float.IsInfinity(renderedScale) ||
                renderedScale <= 1.0f || renderedScale > 4.0f ||
                !IsValidGuideRect(guideX, guideY, guideWidth, guideHeight, width, height))
                throw new InvalidDataException("FULL_RESOLUTION_VIEW contains invalid dimensions, scale or guide geometry.");

            long expected = 32L + (long)width * height * 4L;
            if (expected != payload.Length)
                throw new InvalidDataException("FULL_RESOLUTION_VIEW byte count does not match its dimensions.");
            if ((int)requestId != _latestViewRequestId)
                return;

            byte[] pixels = new byte[payload.Length - 32];
            Buffer.BlockCopy(payload, 32, pixels, 0, pixels.Length);
            BitmapSource bitmap = BitmapSource.Create((int)width, (int)height,
                96, 96, PixelFormats.Bgra32, null, pixels, checked((int)width * 4));
            bitmap.Freeze();

            DispatchUi(() =>
            {
                if (_closing || (int)requestId != _latestViewRequestId) return;
                _fullResolutionViewPending = false;
                _averageUpdatePending = false;
                _renderedZoomFactor = renderedScale;
                _guidePlotX = guideX;
                _guidePlotY = guideY;
                _guidePlotWidth = guideWidth;
                _guidePlotHeight = guideHeight;
                _image.Source = bitmap;
                SetImageHostSize(width, height);
                if (_gotDone)
                    ShowPreviewStatus(_zoomUnavailable ? _zoomUnavailableText : _finishedText);
                else
                    ShowPreviewProgress(false, _lastAnalysisProgress);
                UpdatePreviewToolbarStates();
                double transform = _zoomFactor / Math.Max(1.0, _renderedZoomFactor);
                _imageScale.ScaleX = transform;
                _imageScale.ScaleY = transform;
                RefreshFrequencyGuideLines();
            }, sessionId);
        }

        private void DispatchUi(Action action, int sessionId)
        {
            if (_closing || Dispatcher.HasShutdownStarted ||
                sessionId != Volatile.Read(ref _sessionGeneration)) return;
            try
            {
                Dispatcher.Invoke(new Action(() =>
                {
                    if (!_closing && sessionId == Volatile.Read(ref _sessionGeneration))
                        action();
                }));
            }
            catch (InvalidOperationException) { if (!_closing && sessionId == Volatile.Read(ref _sessionGeneration)) throw; }
            catch (TaskCanceledException) { if (!_closing && sessionId == Volatile.Read(ref _sessionGeneration)) throw; }
        }

        private void SetFailure(string message, int sessionId)
        {
            DispatchUi(() =>
            {
                ShowPreviewStatus(_failedText + " " + (message ?? ""));
                UpdatePreviewToolbarStates();
            }, sessionId);
        }

        private void SetStatus(string value)
        {
            if (_closing || Dispatcher.HasShutdownStarted) return;
            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!_closing) ShowPreviewStatus(value ?? "");
                }));
            }
            catch { }
        }

        private static bool ReadExactly(Stream stream, byte[] buffer, int offset, int count, bool allowCleanEof)
        {
            int read = 0;
            while (read < count)
            {
                int n = stream.Read(buffer, offset + read, count - read);
                if (n <= 0)
                {
                    if (read == 0 && allowCleanEof) return false;
                    throw new EndOfStreamException("Unexpected end of AWSP stream.");
                }
                read += n;
            }
            return true;
        }

        private static uint ReadUInt32(byte[] bytes, int offset)
        {
            return (uint)(bytes[offset] |
                (bytes[offset + 1] << 8) |
                (bytes[offset + 2] << 16) |
                (bytes[offset + 3] << 24));
        }

        private static ushort ReadUInt16(byte[] bytes, int offset)
        {
            return (ushort)(bytes[offset] | (bytes[offset + 1] << 8));
        }

        private static bool TryGetJsonInt(string json, string name, out int value)
        {
            Match m = Regex.Match(json, "\\\"" + Regex.Escape(name) + "\\\"\\s*:\\s*(-?\\d+)");
            return int.TryParse(m.Success ? m.Groups[1].Value : "", NumberStyles.Integer,
                CultureInfo.InvariantCulture, out value);
        }

        private static bool TryGetJsonDouble(string json, string name, out double value)
        {
            Match m = Regex.Match(json, "\\\"" + Regex.Escape(name) + "\\\"\\s*:\\s*([+-]?(?:\\d+(?:\\.\\d*)?|\\.\\d+)(?:[eE][+-]?\\d+)?)");
            return double.TryParse(m.Success ? m.Groups[1].Value : "", NumberStyles.Float,
                CultureInfo.InvariantCulture, out value) && !double.IsNaN(value) && !double.IsInfinity(value);
        }

        private static bool IsValidGuideRect(double x, double y, double width, double height,
                                             double imageWidth, double imageHeight)
        {
            return !double.IsNaN(x) && !double.IsInfinity(x) &&
                   !double.IsNaN(y) && !double.IsInfinity(y) &&
                   !double.IsNaN(width) && !double.IsInfinity(width) &&
                   !double.IsNaN(height) && !double.IsInfinity(height) &&
                   x >= 0.0 && y >= 0.0 && width > 0.0 && height > 0.0 &&
                   x + width <= imageWidth + 1.0 && y + height <= imageHeight + 1.0;
        }

        private static bool TryGetJsonString(string json, string name, out string value)
        {
            string pattern = "\"" + Regex.Escape(name) + "\"\\s*:\\s*\"([^\"]*)\"";
            Match m = Regex.Match(json, pattern);
            value = m.Success ? m.Groups[1].Value : "";
            return m.Success;
        }

        private static bool TryGetJsonBool(string json, string name, out bool value)
        {
            Match m = Regex.Match(json, "\\\"" + Regex.Escape(name) + "\\\"\\s*:\\s*(true|false)",
                RegexOptions.IgnoreCase);
            if (!m.Success) { value = false; return false; }
            return bool.TryParse(m.Groups[1].Value, out value);
        }
    }
}
/>
                        </Trigger>
                        <Trigger Property='IsKeyboardFocused' Value='True'>
                            <Setter TargetName='ButtonBorder' Property='BorderBrush' Value='$Accent

        private void ToggleGuidesByUser()
        {
            SetFrequencyGuideLinesVisible(!_guideLinesVisible);
            if (!_rememberOptions) return;
            _rememberedGuides = _guideLinesVisible;
            DisableRememberIfNothingToKeep();
            NotifyRememberedOptions();
        }

        private void ToggleAverageByUser()
        {
            bool before = _averageModeEnabled;
            SetAverageMode(!before);
            // An unsupported file forces the mode off without the user choosing it: do not store that.
            if (!_rememberOptions || _averageModeEnabled == before) return;
            _rememberedAverage = _averageModeEnabled;
            DisableRememberIfNothingToKeep();
            NotifyRememberedOptions();
        }

        // "Remember" only makes sense while at least one of Frequency guides / Average is on.
        private bool HasOptionsToRemember { get { return _guideLinesVisible || _averageModeEnabled; } }

        // The user switched both options off: there is nothing left to keep, so Remember turns itself off.
        private void DisableRememberIfNothingToKeep()
        {
            if (_rememberedGuides || _rememberedAverage) return;
            _rememberOptions = false;
            UpdateRememberButton();
        }

        private void SetRememberOptions(bool remember)
        {
            if (remember && !HasOptionsToRemember) return;
            _rememberOptions = remember;
            // Turning it on stores what is on screen now; turning it off forgets the stored choices.
            _rememberedGuides = remember && _guideLinesVisible;
            _rememberedAverage = remember && _averageModeEnabled;
            UpdateRememberButton();
            NotifyRememberedOptions();
        }

        private void UpdateRememberButton()
        {
            if (_rememberButton == null) return;
            string label = _localize != null ? _localize("Remember") : "Remember";
            SetToggleState(_rememberButton, label, _rememberOptions);
            UpdateRememberButtonEnabled();
        }

        // Enabled only when the view is interactive AND guides or Average are on
        // (an already active Remember stays clickable so it can always be switched off).
        private void UpdateRememberButtonEnabled()
        {
            if (_rememberButton == null) return;
            _rememberButton.IsEnabled = CanInteractWithSpectrogram() &&
                (HasOptionsToRemember || _rememberOptions);
        }

        private void NotifyRememberedOptions()
        {
            Action<bool, bool, bool> handler = RememberedOptionsChanged;
            if (handler != null) handler(_rememberOptions, _rememberedGuides, _rememberedAverage);
        }

        // AW.exe is started in Average mode from the first frame when the choice is remembered.
        private string BuildStartArguments()
        {
            const string normal = "--spectro-preview";
            string args = _baseArguments ?? "";
            if (StartAverage && args.StartsWith(normal + " ", StringComparison.Ordinal))
                return normal + "-average" + args.Substring(normal.Length);
            return args;
        }

        private void SetAverageMode(bool enabled)
        {
            if (!_fullResolutionZoomSupported || _closing)
            {
                _averageModeEnabled = false;
                UpdateAverageModeControls();
                return;
            }
            if (_averageModeEnabled == enabled) return;

            Process process;
            lock (_processLock) process = _process;
            if (process == null || process.HasExited)
            {
                _averageModeEnabled = false;
                UpdateAverageModeControls();
                ShowPreviewStatus(_finishedText);
                return;
            }

            _averageModeEnabled = enabled;
            _averageUpdatePending = true;
            UpdateAverageModeControls();
            try
            {
                byte[] command = Encoding.ASCII.GetBytes(enabled ? "AVG=1\n" : "AVG=0\n");
                Stream input = process.StandardInput.BaseStream;
                input.Write(command, 0, command.Length);
                input.Flush();
                if (_gotDone)
                    ShowPreviewProgress(true, 0);
                if (!_fitToWindow && _zoomFactor > NativeZoomFactor + ZoomFactorEpsilon &&
                    _fullResolutionZoomSupported)
                    RequestFullResolutionView();
            }
            catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is InvalidOperationException)
            {
                _averageModeEnabled = !enabled;
                _averageUpdatePending = false;
                UpdateAverageModeControls();
                if (_gotDone) ShowPreviewStatus(ex.Message);
                else SetStatus(ex.Message);
            }
        }

        private void UpdateAverageModeControls()
        {
            SetToggleState(_averageModeButton, _averageModeText + " (A)", _averageModeEnabled);
            UpdatePreviewToolbarStates();
        }

        private void SetFrequencyGuideLinesVisible(bool visible)
        {
            _guideLinesVisible = visible;
            SetToggleState(_guideLinesButton, _frequencyGuidesButtonText + " (G)", visible);
            UpdateRememberButtonEnabled();
            RefreshFrequencyGuideLines();
        }

        private void SetImageHostSize(double width, double height)
        {
            _image.Width = width;
            _image.Height = height;
            _imageHost.Width = width;
            _imageHost.Height = height;
            _guideOverlay.Width = width;
            _guideOverlay.Height = height;
            RefreshFrequencyGuideLines();
            UpdateImagePanCursor();
        }

        // ---- Real-Time image panning ----
        // Pure math is kept separate from WPF input routing so the boundary and
        // offset rules can be tested independently from live mouse interaction.
        private static class ImagePanLogic
        {
            public const double OverflowThreshold = 0.5;

            public static bool CanScrollAxis(double extent, double viewport)
            {
                if (double.IsNaN(extent) || double.IsInfinity(extent) ||
                    double.IsNaN(viewport) || double.IsInfinity(viewport)) return false;
                return extent - viewport > OverflowThreshold;
            }

            public static double ClampOffset(double offset, double extent, double viewport)
            {
                if (double.IsNaN(offset) || double.IsInfinity(offset)) return 0.0;
                double max = Math.Max(0.0, extent - viewport);
                return Math.Max(0.0, Math.Min(max, offset));
            }

            public static double PanOffset(double startOffset, double mouseDelta,
                                           double extent, double viewport)
            {
                return ClampOffset(startOffset - mouseDelta, extent, viewport);
            }
        }

        private bool CanPanImageHorizontally()
        {
            return _imageScroll.HorizontalScrollBarVisibility != ScrollBarVisibility.Disabled &&
                   ImagePanLogic.CanScrollAxis(_imageScroll.ExtentWidth, _imageScroll.ViewportWidth);
        }

        private bool CanPanImageVertically()
        {
            return _imageScroll.VerticalScrollBarVisibility != ScrollBarVisibility.Disabled &&
                   ImagePanLogic.CanScrollAxis(_imageScroll.ExtentHeight, _imageScroll.ViewportHeight);
        }

        private bool CanPanImageNow()
        {
            return CanInteractWithSpectrogram() && _imageHost != null && _imageHost.IsVisible &&
                   _imageHost.Width > 0.0 && _imageHost.Height > 0.0 &&
                   (CanPanImageHorizontally() || CanPanImageVertically());
        }

        private bool IsInsideImageHost(object source)
        {
            DependencyObject node = source as DependencyObject;
            while (node != null)
            {
                if (ReferenceEquals(node, _imageHost)) return true;
                if (ReferenceEquals(node, _imageScroll)) return false;
                node = node is Visual ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);
            }
            return false;
        }

        private void ImageScroll_QueryCursor(object sender, QueryCursorEventArgs e)
        {
            if (_closing) return;
            // The move cursor is a drag state, not a hover hint. Keep the ordinary
            // Windows arrow until an eligible left-button pan has actually begun.
            if (_isPanningImage && Mouse.LeftButton == MouseButtonState.Pressed)
            {
                e.Cursor = Cursors.ScrollAll;
                e.Handled = true;
            }
        }

        private void ImageScroll_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (_closing || _isPanningImage || !IsInsideImageHost(e.OriginalSource) || !CanPanImageNow())
                return;

            _panOrigin = e.GetPosition(_imageScroll);
            _panStartHorizontalOffset = _imageScroll.HorizontalOffset;
            _panStartVerticalOffset = _imageScroll.VerticalOffset;
            _isPanningImage = true;
            if (!_imageScroll.CaptureMouse())
            {
                _isPanningImage = false;
                return;
            }
            e.Handled = true;
            UpdateImagePanCursor();
        }

        private void ImageScroll_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (!_isPanningImage) return;
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                EndImagePan();
                return;
            }

            Point current = e.GetPosition(_imageScroll);
            double deltaX = current.X - _panOrigin.X;
            double deltaY = current.Y - _panOrigin.Y;
            if (CanPanImageHorizontally())
            {
                _imageScroll.ScrollToHorizontalOffset(ImagePanLogic.PanOffset(
                    _panStartHorizontalOffset, deltaX,
                    _imageScroll.ExtentWidth, _imageScroll.ViewportWidth));
            }
            if (CanPanImageVertically())
            {
                _imageScroll.ScrollToVerticalOffset(ImagePanLogic.PanOffset(
                    _panStartVerticalOffset, deltaY,
                    _imageScroll.ExtentHeight, _imageScroll.ViewportHeight));
            }
            e.Handled = true;
        }

        private void ImageScroll_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_isPanningImage) return;
            EndImagePan();
            e.Handled = true;
        }

        private void ImageScroll_LostMouseCapture(object sender, MouseEventArgs e)
        {
            if (_isPanningImage && !_imageScroll.IsMouseCaptured)
                EndImagePan();
        }

        private void ImageScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (e.ExtentWidthChange != 0.0 || e.ExtentHeightChange != 0.0 ||
                e.ViewportWidthChange != 0.0 || e.ViewportHeightChange != 0.0)
                UpdateImagePanCursor();
        }

        private void EndImagePan()
        {
            bool wasPanning = _isPanningImage;
            _isPanningImage = false;
            if (wasPanning && _imageScroll.IsMouseCaptured)
                _imageScroll.ReleaseMouseCapture();
            if (wasPanning) UpdateImagePanCursor();
        }

        private void UpdateImagePanCursor()
        {
            if (_closing || _panCursorRefreshPending || Dispatcher.HasShutdownStarted) return;
            _panCursorRefreshPending = true;
            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _panCursorRefreshPending = false;
                    if (!_closing) Mouse.UpdateCursor();
                }), System.Windows.Threading.DispatcherPriority.Input);
            }
            catch (InvalidOperationException)
            {
                _panCursorRefreshPending = false;
            }
        }

        private void ReleaseImagePanHandlers()
        {
            _isPanningImage = false;
            if (_imageScroll.IsMouseCaptured) _imageScroll.ReleaseMouseCapture();
            if (_imageQueryCursorHandler != null)
                _imageScroll.RemoveHandler(Mouse.QueryCursorEvent, _imageQueryCursorHandler);
            _imageScroll.PreviewMouseLeftButtonDown -= ImageScroll_PreviewMouseLeftButtonDown;
            _imageScroll.PreviewMouseMove -= ImageScroll_PreviewMouseMove;
            _imageScroll.PreviewMouseLeftButtonUp -= ImageScroll_PreviewMouseLeftButtonUp;
            _imageScroll.LostMouseCapture -= ImageScroll_LostMouseCapture;
            _imageScroll.ScrollChanged -= ImageScroll_ScrollChanged;
        }

        private void RefreshFrequencyGuideLines()
        {
            if (_guideOverlay == null) return;
            _guideOverlay.Children.Clear();
            if (!_guideLinesVisible || !_headerRead || _sampleRate <= 0 ||
                _guidePlotWidth <= 0 || _guidePlotHeight <= 0 ||
                double.IsNaN(_imageHost.Width) || double.IsNaN(_imageHost.Height) ||
                _imageHost.Width <= 0 || _imageHost.Height <= 0 ||
                !(_image.Source is BitmapSource currentBitmap))
                return;

            double nyquist = _sampleRate / 2.0;
            // Python supplies exact axes geometry for the bitmap currently displayed,
            // including each freshly rendered full-resolution zoom.
            double imageScaleX = _imageHost.Width / currentBitmap.PixelWidth;
            double imageScaleY = _imageHost.Height / currentBitmap.PixelHeight;
            double plotLeft = _guidePlotX * imageScaleX;
            double plotRight = (_guidePlotX + _guidePlotWidth) * imageScaleX;
            double plotTop = _guidePlotY * imageScaleY;
            double plotHeight = _guidePlotHeight * imageScaleY;
            double rasterScale = Math.Max(1.0, Math.Min(4.0, _renderedZoomFactor));

            foreach (double frequency in FrequencyGuideRules.GetFrequencies(nyquist))
            {
                if (frequency <= 0.0 || frequency >= nyquist) continue;
                double y = plotTop + plotHeight * (1.0 - frequency / nyquist);
                if (y <= plotTop || y >= plotTop + plotHeight) continue;
                _guideOverlay.Children.Add(new System.Windows.Shapes.Line
                {
                    X1 = plotLeft, X2 = plotRight, Y1 = y, Y2 = y,
                    Stroke = new SolidColorBrush(FrequencyGuideRules.StrokeColor),
                    StrokeThickness = FrequencyGuideRules.StrokeThickness * rasterScale,
                    StrokeDashArray = FrequencyGuideRules.CreateDashArray(FrequencyGuideRules.StrokeThickness),
                    StrokeDashCap = PenLineCap.Flat,
                    SnapsToDevicePixels = false,
                    IsHitTestVisible = false
                });
            }
        }

        // Reuse the preparation bar while Python builds a full-resolution zoom frame.
        // The main decode percentage is retained separately and restored when rendering ends.
        private void BeginFullResolutionRender(double scale)
        {
            if (_closing) return;
            ShowPreviewProgress(true, 0);
        }

        private void RestoreProgressAfterFullResolutionRender()
        {
            if (_closing) return;
            if (_gotDone)
                ShowPreviewStatus(_zoomUnavailable ? _zoomUnavailableText : _finishedText);
            else
                ShowPreviewProgress(false, _lastAnalysisProgress);
        }

        private void SetZoom(double factor, bool fitToWindow, bool animateFitTransition = false)
        {
            _imageScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            _imageScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            double previousZoomFactor = _zoomFactor;
            double clampedFactor = Math.Max(MinZoomFactor, Math.Min(MaxZoomFactor, factor));
            bool zoomChanged = Math.Abs(clampedFactor - _zoomFactor) > ZoomFactorEpsilon;
            bool fitModeChanged = _fitToWindow != fitToWindow;
            // Fit and 100% are explicit reset actions. They must restore the base
            // bitmap and normal status even when the numeric scale is unchanged.
            bool returnToBaseView = fitToWindow || clampedFactor <= NativeZoomFactor + ZoomFactorEpsilon;

            _fitToWindow = fitToWindow;
            if (!zoomChanged && !fitModeChanged && !returnToBaseView)
            {
                UpdateZoomButtonStates();
                return;
            }

            _zoomFactor = clampedFactor;
            if (fitToWindow)
                _fitZoomFactor = clampedFactor;

            if (returnToBaseView)
            {
                // Invalidate any outstanding FULL_RESOLUTION_VIEW response. This is
                // required even when Fit/100% leaves the numeric zoom unchanged.
                _latestViewRequestId = Interlocked.Increment(ref _nextViewRequestId);
                _fullResolutionViewPending = false;
                _renderedZoomFactor = 1.0;
                _imageScale.ScaleX = _zoomFactor;
                _imageScale.ScaleY = _zoomFactor;
                ShowBaseBitmap();
                if (animateFitTransition && previousZoomFactor > _zoomFactor + ZoomFactorEpsilon)
                    AnimateScaleTransform(_imageScale, previousZoomFactor, _zoomFactor);
                RestoreProgressAfterFullResolutionRender();
            }
            else if (_zoomFactor > NativeZoomFactor + ZoomFactorEpsilon &&
                     _fullResolutionZoomSupported && _headerRead)
            {
                // The transform bridges the short time while Python renders a
                // native-resolution view from the stored raw STFT history.
                double baseScale = Math.Max(1.0, _renderedZoomFactor);
                _imageScale.ScaleX = _zoomFactor / baseScale;
                _imageScale.ScaleY = _zoomFactor / baseScale;
                RequestFullResolutionView();
            }
            else
            {
                _latestViewRequestId = Interlocked.Increment(ref _nextViewRequestId);
                bool cancelledPendingRender = _fullResolutionViewPending;
                _fullResolutionViewPending = false;
                _renderedZoomFactor = 1.0;
                _imageScale.ScaleX = _zoomFactor;
                _imageScale.ScaleY = _zoomFactor;
                if (cancelledPendingRender)
                    RestoreProgressAfterFullResolutionRender();
            }
            UpdateZoomButtonStates();
            RefreshFrequencyGuideLines();
            UpdateImagePanCursor();
        }

        private static void AnimateScaleTransform(ScaleTransform transform, double from, double to)
        {
            if (transform == null || double.IsNaN(from) || double.IsInfinity(from) ||
                double.IsNaN(to) || double.IsInfinity(to)) return;
            var easeX = new CubicEase { EasingMode = EasingMode.EaseOut };
            var easeY = new CubicEase { EasingMode = EasingMode.EaseOut };
            var animationX = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(UiMotion.MediumMs))
            {
                EasingFunction = easeX,
                FillBehavior = FillBehavior.Stop
            };
            var animationY = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(UiMotion.MediumMs))
            {
                EasingFunction = easeY,
                FillBehavior = FillBehavior.Stop
            };
            transform.ScaleX = to;
            transform.ScaleY = to;
            transform.BeginAnimation(ScaleTransform.ScaleXProperty, animationX);
            transform.BeginAnimation(ScaleTransform.ScaleYProperty, animationY);
        }

        private void UpdateZoomButtonStates()
        {
            bool canZoom = CanInteractWithZoom() && _bitmap != null;
            if (_zoomOutButton != null)
            {
                _zoomOutButton.IsEnabled = canZoom &&
                    PreviewZoom.CanZoomOut(_fitToWindow, _zoomFactor, _fitZoomFactor);
            }
            if (_zoomInButton != null)
                _zoomInButton.IsEnabled = canZoom && PreviewZoom.CanZoomIn(_zoomFactor);
            if (_zoomLabel != null)
                _zoomLabel.Text = canZoom
                    ? PreviewWindowToolbar.FormatZoomLabel(_fitText, _fitToWindow, _zoomFactor)
                    : string.Empty;
        }

        private void ShowBaseBitmap()
        {
            if (_backgroundWidth <= 0 || _backgroundHeight <= 0 || _bitmap == null) return;
            _guidePlotX = _baseGuidePlotX;
            _guidePlotY = _baseGuidePlotY;
            _guidePlotWidth = _baseGuidePlotWidth;
            _guidePlotHeight = _baseGuidePlotHeight;
            _image.Source = _bitmap;
            SetImageHostSize(_backgroundWidth, _backgroundHeight);
            _imageScale.ScaleX = _zoomFactor;
            _imageScale.ScaleY = _zoomFactor;
            _renderedZoomFactor = 1.0;
            RefreshFrequencyGuideLines();
            UpdatePreviewToolbarStates();
        }

        private void RequestFullResolutionView()
        {
            if (_closing || _fitToWindow || !_fullResolutionZoomSupported || !_headerRead ||
                _zoomFactor <= NativeZoomFactor + ZoomFactorEpsilon)
                return;

            Process process;
            lock (_processLock) process = _process;
            if (process == null) return;

            int requestId = Interlocked.Increment(ref _nextViewRequestId);
            string command = string.Format(CultureInfo.InvariantCulture,
                "VIEW={0},{1:0.###}\n", requestId, _zoomFactor);
            byte[] bytes = Encoding.ASCII.GetBytes(command);
            _latestViewRequestId = requestId;
            _fullResolutionViewPending = true;
            BeginFullResolutionRender(_zoomFactor);
            UpdatePreviewToolbarStates();
            try
            {
                if (process.HasExited)
                {
                    _fullResolutionViewPending = false;
                    RestoreProgressAfterFullResolutionRender();
                    UpdatePreviewToolbarStates();
                    return;
                }
                Stream input = process.StandardInput.BaseStream;
                input.Write(bytes, 0, bytes.Length);
                input.Flush();
            }
            catch (IOException)
            {
                _fullResolutionViewPending = false;
                RestoreProgressAfterFullResolutionRender();
                UpdatePreviewToolbarStates();
            }
            catch (ObjectDisposedException)
            {
                _fullResolutionViewPending = false;
                RestoreProgressAfterFullResolutionRender();
                UpdatePreviewToolbarStates();
            }
            catch (InvalidOperationException)
            {
                _fullResolutionViewPending = false;
                RestoreProgressAfterFullResolutionRender();
                UpdatePreviewToolbarStates();
            }
        }

        private BitmapSource CreatePreviewExportBitmap(BitmapSource source)
        {
            if (source == null) throw new ArgumentNullException("source");
            int width = source.PixelWidth;
            int height = source.PixelHeight;
            var visual = new DrawingVisual();
            using (DrawingContext dc = visual.RenderOpen())
            {
                dc.DrawImage(source, new Rect(0, 0, width, height));
                if (_guideLinesVisible)
                    DrawFrequencyGuidesForExport(dc, width, height);
                if (_averageModeEnabled || _guideLinesVisible)
                    DrawPreviewExportBadges(dc, width, height, _renderedZoomFactor);
            }

            var result = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            result.Render(visual);
            result.Freeze();
            return result;
        }

        private void DrawFrequencyGuidesForExport(DrawingContext dc, int width, int height)
        {
            if (_sampleRate <= 0 || _guidePlotWidth <= 0 || _guidePlotHeight <= 0) return;
            double nyquist = _sampleRate / 2.0;
            var frequencies = FrequencyGuideRules.GetFrequencies(nyquist);

            double sx = _imageHost.Width / Math.Max(1.0, width);
            double sy = _imageHost.Height / Math.Max(1.0, height);
            double left = _guidePlotX * sx;
            double right = (_guidePlotX + _guidePlotWidth) * sx;
            double top = _guidePlotY * sy;
            double plotHeight = _guidePlotHeight * sy;
            // Keep exported guide styling proportional to the actual bitmap scale,
            // matching the Average / Frequency Guides badges in the same PNG.
            double rasterScale = Math.Max(1.0, Math.Min(4.0, _renderedZoomFactor));
            double guideThickness = FrequencyGuideRules.StrokeThickness * rasterScale;
            var guidePen = new Pen(new SolidColorBrush(FrequencyGuideRules.StrokeColor), guideThickness)
            {
                // Fixed multipliers make the dash period scale with guideThickness.
                DashStyle = new DashStyle(FrequencyGuideRules.CreateDashArray(FrequencyGuideRules.StrokeThickness), 0),
                DashCap = PenLineCap.Flat,
                StartLineCap = PenLineCap.Flat,
                EndLineCap = PenLineCap.Flat
            };
            guidePen.Freeze();

            foreach (double frequency in frequencies)
            {
                if (frequency <= 0.0 || frequency >= nyquist) continue;
                double y = top + plotHeight * (1.0 - frequency / nyquist);
                if (y <= top || y >= top + plotHeight) continue;
                // Preserve the continuous frequency-derived coordinate and single-stroke pen.
                dc.DrawLine(guidePen, new Point(left, y), new Point(right, y));
            }
        }

        private void DrawPreviewExportBadges(DrawingContext dc, int width, int height, double renderScale)
        {
            var labels = new List<string>();
            if (_averageModeEnabled)
                labels.Add("AVERAGE");
            if (_guideLinesVisible)
                labels.Add("FREQUENCY GUIDES");
            if (labels.Count == 0) return;

            var typeface = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal,
                FontWeights.Bold, FontStretches.Normal);
            // Full-resolution preview bitmaps are rendered at the requested native
            // zoom scale (up to 4x). Badge geometry must follow that same raster
            // scale, otherwise the labels become tiny relative to a 2x/4x PNG.
            double badgeScale = Math.Max(1.0, Math.Min(4.0, renderScale));
            double fontSize = 15.0 * badgeScale;
            double padX = 10.0 * badgeScale;
            double padY = 5.0 * badgeScale;
            double gap = 6.0 * badgeScale;
            double edgeMargin = 12.0 * badgeScale;
            double topMargin = 10.0 * badgeScale;
            double minimumLeft = 8.0 * badgeScale;
            double cornerRadius = 4.0 * badgeScale;
            double outlineThickness = 1.0 * badgeScale;
            var measured = new List<FormattedText>();
            var boxWidths = new List<double>();
            double totalWidth = 0.0;
            double boxHeight = 0.0;
            foreach (string label in labels)
            {
                var text = new FormattedText(label, CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight, typeface, fontSize, Brushes.White, 1.0);
                double boxWidth = text.WidthIncludingTrailingWhitespace + padX * 2.0;
                measured.Add(text);
                boxWidths.Add(boxWidth);
                totalWidth += boxWidth;
                boxHeight = Math.Max(boxHeight, text.Height + padY * 2.0);
            }
            totalWidth += gap * Math.Max(0, measured.Count - 1);
            double x = Math.Max(minimumLeft, width - totalWidth - edgeMargin);
            double y = topMargin;
            for (int i = 0; i < measured.Count; i++)
            {
                FormattedText text = measured[i];
                double boxWidth = boxWidths[i];
                var rect = new Rect(x, y, boxWidth, boxHeight);
                dc.DrawRoundedRectangle(
                    new SolidColorBrush(Color.FromArgb(224, 16, 19, 25)),
                    new Pen(new SolidColorBrush(Color.FromArgb(205, 220, 228, 238)), outlineThickness),
                    rect, cornerRadius, cornerRadius);
                dc.DrawText(text, new Point(x + padX, y + padY));
                x += boxWidth + gap;
            }
        }

        private void SaveCurrentImageAsPng()
        {
            if (_fullResolutionViewPending)
            {
                SetStatus(T("Please wait for the high-resolution render to finish before saving."));
                return;
            }

            if (_pngSaveInProgress)
            {
                SetStatus(T("A PNG is already being saved."));
                return;
            }

            var sourceBitmap = _image.Source as BitmapSource;
            if (sourceBitmap == null) return;

            var dialog = new SaveFileDialog
            {
                Title = _savePngText,
                Filter = _pngImageText + " (*.png)|*.png",
                DefaultExt = ".png",
                AddExtension = true,
                OverwritePrompt = true,
                FileName = Path.GetFileNameWithoutExtension(_sourcePath) + ".png"
            };
            if (dialog.ShowDialog(this) != true) return;

            // Encode with the same Python encoder as the normal export (AW.exe
            // --encode-png) so both give the same, much smaller PNG. WPF's own
            // PngBitmapEncoder is only a fallback: it has no compression settings
            // and writes files about twice the size.
            BitmapSource exportBitmap;
            int width;
            int height;
            byte[] pixels;
            try
            {
                // Save the visible analysis mode, not only the underlying bitmap:
                // Average and enabled frequency guides are baked into the PNG.
                exportBitmap = CreatePreviewExportBitmap(sourceBitmap);
                width = exportBitmap.PixelWidth;
                height = exportBitmap.PixelHeight;
                BitmapSource bgra = exportBitmap.Format == PixelFormats.Bgra32
                    ? exportBitmap
                    : (BitmapSource)new FormatConvertedBitmap(exportBitmap, PixelFormats.Bgra32, null, 0);
                pixels = new byte[checked(width * height * 4)];
                bgra.CopyPixels(pixels, width * 4, 0);
            }
            catch (Exception ex)
            {
                ShowWarning?.Invoke(this, _savePngFailedText + "\n\n" + ex.Message, Title);
                return;
            }

            string destination = dialog.FileName;
            string exePath = _exePath;
            bool optimizePngForSave = false;
            try { optimizePngForSave = PngOptimizationEnabled != null && PngOptimizationEnabled(); } catch { }
            _pngSaveInProgress = true;
            SetStatus(string.Format(CultureInfo.CurrentCulture, T("Saving PNG: {0}…"), Path.GetFileName(destination)));
            UpdatePreviewToolbarStates();
            int saveSessionId = Volatile.Read(ref _sessionGeneration);

            Task.Run(() =>
            {
                string error;
                bool ok = TryEncodePngWithBackend(exePath, pixels, width, height, destination, optimizePngForSave, out error);
                DispatchUi(() =>
                {
                    _pngSaveInProgress = false;
                    UpdatePreviewToolbarStates();
                    if (ok)
                    {
                        SetStatus(string.Format(CultureInfo.CurrentCulture, T("Saved PNG: {0}"), Path.GetFileName(destination)));
                        return;
                    }
                    // Fall back to the built-in WPF encoder rather than lose the save.
                    try
                    {
                        using (var file = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None))
                        {
                            var encoder = new PngBitmapEncoder();
                            encoder.Frames.Add(BitmapFrame.Create(exportBitmap));
                            encoder.Save(file);
                        }
                        SetStatus(string.Format(CultureInfo.CurrentCulture, T("Saved PNG: {0}"), Path.GetFileName(destination)));
                    }
                    catch (Exception ex)
                    {
                        ShowWarning?.Invoke(this, _savePngFailedText + "\n\n" + ex.Message
                            + (string.IsNullOrEmpty(error) ? "" : "\n\n" + error), Title);
                    }
                }, saveSessionId);
            });
        }

        private bool TryEncodePngWithBackend(string exePath, byte[] bgraPixels,
            int width, int height, string destination, bool optimizePng, out string error)
        {
            return PngEncodingBackend.TryEncode(exePath, bgraPixels, width, height,
                destination, optimizePng, _tempDirectoryOverride, out error);
        }

        private void ChangeZoom(double multiplier)
        {
            if (double.IsNaN(multiplier) || double.IsInfinity(multiplier) || multiplier <= 0)
                return;

            if (multiplier > 1.0)
            {
                if (!PreviewZoom.CanZoomIn(_zoomFactor)) return;
                SetZoom(PreviewZoom.NextZoomIn(_zoomFactor, multiplier), false);
                return;
            }

            bool toFit;
            double target;
            if (!PreviewZoom.NextZoomOut(_fitToWindow, _zoomFactor, _fitZoomFactor, multiplier,
                                         out toFit, out target))
                return;
            if (toFit) SetZoom(_fitZoomFactor, true, true);
            else SetZoom(target, false);
        }

        private void FitImageToWindow()
        {
            if (_imageScroll == null || _backgroundWidth <= 0 || _backgroundHeight <= 0) return;
            if (_imageScroll.ViewportWidth <= 0 || _imageScroll.ViewportHeight <= 0) return;
            double factor = PreviewZoom.FitFactor(_imageScroll.ViewportWidth, _imageScroll.ViewportHeight,
                                                  _backgroundWidth, _backgroundHeight);
            SetZoom(factor, true);
        }

        public void Start(string exePath, string arguments)
        {
            _exePath = exePath;
            _baseArguments = arguments;
            int sessionId = Interlocked.Increment(ref _sessionGeneration);
            StartProcess(sessionId);
        }

        // Replace the one-file preview in this same window. A generation token
        // prevents callbacks from the stopped process from touching the new session.
        public void StartSession(string sourcePath, string exePath, string arguments, string tempDirectoryOverride)
        {
            if (_closing || !IsVisible || string.IsNullOrWhiteSpace(sourcePath)) return;

            int sessionId = Interlocked.Increment(ref _sessionGeneration);
            Process previous;
            lock (_processLock)
            {
                previous = _process;
                _process = null;
            }
            if (previous != null)
            {
                try { previous.StandardInput.Close(); } catch { }
                try { previous.StandardOutput.BaseStream.Dispose(); } catch { }
                MainWindow.StopPreviewProcess(previous);
            }

            _sourcePath = sourcePath;
            Title = _windowTitle + " - " + Path.GetFileName(sourcePath);
            _exePath = exePath;
            _baseArguments = arguments;
            _tempDirectoryOverride = tempDirectoryOverride ?? "";
            ResetSessionVisuals();
            StartProcess(sessionId);
        }

        // Clear in place: stop the AW process and drop the image, but keep this same window
        // (position, size, maximized/normal state) as the empty shell.
        public void ResetToEmpty()
        {
            if (_closing || !IsVisible) return;

            Interlocked.Increment(ref _sessionGeneration);
            Process previous;
            lock (_processLock)
            {
                previous = _process;
                _process = null;
            }
            if (previous != null)
            {
                try { previous.StandardInput.Close(); } catch { }
                try { previous.StandardOutput.BaseStream.Dispose(); } catch { }
                MainWindow.StopPreviewProcess(previous);
            }

            _sourcePath = null;
            Title = _windowTitle;
            ResetSessionVisuals();
            _preparationProgress.IsIndeterminate = false;
            _preparationProgress.Visibility = Visibility.Collapsed;
            _status.Text = _previewClearedText ?? string.Empty;
            _status.Visibility = string.IsNullOrWhiteSpace(_previewClearedText) ? Visibility.Collapsed : Visibility.Visible;
            if (_dropTarget != null) _dropTarget.SetEmptyStateVisible(true);
            UpdatePreviewToolbarStates();
        }

        private void ResetSessionVisuals()
        {
            _gotDone = false;
            _gotError = false;
            _pngSaveInProgress = false;
            _lastStderr = "";
            _headerRead = false;
            _protocolVersion = 2;
            _codecName = "";
            _streamBitrateKbps = _fileBitrateKbps = null;
            _bitrateBasis = "file";
            UpdateBitrateStatus();
            _backgroundWidth = _backgroundHeight = _sampleRate = 0;
            _plotX = _plotY = _plotWidth = _plotHeight = 0;
            _guidePlotX = _guidePlotY = _guidePlotWidth = _guidePlotHeight = 0;
            _baseGuidePlotX = _baseGuidePlotY = _baseGuidePlotWidth = _baseGuidePlotHeight = 0;
            _palette = null;
            _bitmap = null;
            _image.Source = null;
            _image.Width = double.NaN;
            _image.Height = double.NaN;
            _imageHost.Width = double.NaN;
            _imageHost.Height = double.NaN;
            _guideOverlay.Width = double.NaN;
            _guideOverlay.Height = double.NaN;
            _guideOverlay.Children.Clear();
            _lastFrameSequence = -1;
            _finalFrameSequence = -1;
            _finalFrameReceived = false;
            _edgeReceived = false;
            _fullResolutionZoomSupported = false;
            _averageModeEnabled = StartAverage;
            _averageUpdatePending = false;
            _fullResolutionViewPending = false;
            _zoomUnavailable = false;
            _lastAnalysisProgress = 0;
            _renderedZoomFactor = 1.0;
            _latestViewRequestId = Interlocked.Increment(ref _nextViewRequestId);
            _fitToWindow = true;
            _zoomFactor = 1.0;
            _fitZoomFactor = 1.0;
            _imageScale.ScaleX = 1.0;
            _imageScale.ScaleY = 1.0;
            _imageScroll.ScrollToHorizontalOffset(0);
            _imageScroll.ScrollToVerticalOffset(0);
            _preparationProgress.Value = 0;
            _preparationProgress.IsIndeterminate = true;
            _preparationProgress.Visibility = Visibility.Visible;
            _status.Visibility = Visibility.Collapsed;
            _zoomLabel.Visibility = Visibility.Collapsed;
            if (_dropTarget != null) _dropTarget.SetEmptyStateVisible(false);
            SetFrequencyGuideLinesVisible(StartGuides);
            UpdateAverageModeControls();
            UpdatePreviewToolbarStates();
        }

        private void StartProcess(int sessionId)
        {
            try
            {
                _gotDone = false;
                _gotError = false;
                _headerRead = false;
                _protocolVersion = 2;
                _codecName = "";
                _streamBitrateKbps = _fileBitrateKbps = null;
                _bitrateBasis = "file";
                UpdateBitrateStatus();
                    _backgroundWidth = 0;
                _backgroundHeight = 0;
                _sampleRate = 0;
                SetFrequencyGuideLinesVisible(StartGuides);
                _guideOverlay.Children.Clear();
                _plotX = _plotY = _plotWidth = _plotHeight = 0;
                _guidePlotX = _guidePlotY = _guidePlotWidth = _guidePlotHeight = 0;
                _baseGuidePlotX = _baseGuidePlotY = _baseGuidePlotWidth = _baseGuidePlotHeight = 0;
                _palette = null;
                _bitmap = null;
                _lastFrameSequence = -1;
                _finalFrameSequence = -1;
                _finalFrameReceived = false;
                _edgeReceived = false;
                _fullResolutionZoomSupported = false;
                _sessionStartedAverage = StartAverage;
                _averageModeEnabled = _sessionStartedAverage;
                _averageUpdatePending = false;
                UpdateAverageModeControls();
                _fullResolutionViewPending = false;
                _zoomUnavailable = false;
                _lastAnalysisProgress = 0;
                _renderedZoomFactor = 1.0;
                _latestViewRequestId = -1;
                ShowPreviewProgress(true, 0);

                string startArguments = BuildStartArguments();
                var psi = new ProcessStartInfo
                {
                    FileName = _exePath,
                    Arguments = startArguments,
                    WorkingDirectory = Path.GetDirectoryName(_exePath),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardErrorEncoding = Encoding.UTF8
                };
                MainWindow.ApplyTempDirectoryEnvironment(psi, _tempDirectoryOverride);

                // An idle helper (AwWarmPool) already has Matplotlib loaded and gets the same argument
                // string a cold start would; stderr/stdout/stdin are attached below exactly as before.
                Process warmProcess;
                bool warmStarted = AwWarmPool.TryStartSession(AwWarmKind.Full, _exePath,
                    _tempDirectoryOverride, startArguments, out warmProcess);
                var process = warmStarted ? warmProcess : new Process { StartInfo = psi };
                process.ErrorDataReceived += (s, e) =>
                {
                    if (e.Data == null || string.IsNullOrWhiteSpace(e.Data)) return;
                    if (sessionId != Volatile.Read(ref _sessionGeneration)) return;
                    const string takRequiredMarker = "AW_TAK_REQUIRED|";
                    if (e.Data.StartsWith(takRequiredMarker, StringComparison.Ordinal))
                    {
                        if (_takcRequiredCallback != null)
                            _takcRequiredCallback(e.Data.Substring(takRequiredMarker.Length).Trim());
                        return;
                    }
                    lock (_processLock)
                        _lastStderr = e.Data.Length > 1500 ? e.Data.Substring(0, 1500) : e.Data;
                };

                if (!warmStarted && !process.Start())
                    throw new InvalidOperationException("Process.Start returned false.");

                lock (_processLock) _process = process;
                _lastStderr = "";
                process.BeginErrorReadLine();
                Task.Run(() => ReadProtocol(process, sessionId));
            }
            catch (Exception ex)
            {
                Process process;
                lock (_processLock)
                {
                    process = _process;
                    _process = null;
                }
                if (process != null)
                {
                    MainWindow.StopPreviewProcess(process);
                    try { process.Dispose(); } catch { }
                }
                if (sessionId == Volatile.Read(ref _sessionGeneration))
                    SetFailure(ex.Message);
            }
        }

        public void SetFailure(string message)
        {
            SetStatus(_failedText + " " + (message ?? ""));
        }

        private void PreviewWindow_Closing(object sender, CancelEventArgs e)
        {
            _closing = true;
            ReleaseImagePanHandlers();
            Process process;
            lock (_processLock) process = _process;
            if (process == null) return;

            // Closing stdin releases Python's control reader and lets it remove
            // the temporary STFT cache. Closing stdout unblocks a pending write.
            try { process.StandardInput.Close(); }
            catch { }
            try { process.StandardOutput.BaseStream.Dispose(); }
            catch { }
            MainWindow.StopPreviewProcess(process);
        }

        private void ReadProtocol(Process process, int sessionId)
        {
            try
            {
                Stream stream = process.StandardOutput.BaseStream;
                byte[] envelope = new byte[ProtocolHeaderSize];
                while (!_closing && sessionId == Volatile.Read(ref _sessionGeneration))
                {
                    if (!ReadExactly(stream, envelope, 0, envelope.Length, true)) break;
                    if (envelope[0] != (byte)'A' || envelope[1] != (byte)'W' ||
                        envelope[2] != (byte)'S' || envelope[3] != (byte)'P')
                        throw new InvalidDataException("Invalid AWSP message magic.");
                    if (envelope[4] != 2 && envelope[4] != 3 && envelope[4] != 4 && envelope[4] != 5 && envelope[4] != 6)
                        throw new InvalidDataException("Unsupported AWSP protocol version: " + envelope[4] + ".");
                    if (envelope[6] != 0 || envelope[7] != 0)
                        throw new InvalidDataException("AWSP reserved header bits must be zero.");

                    if (_headerRead && envelope[4] != _protocolVersion)
                        throw new InvalidDataException("AWSP message envelope version does not match HEADER protocol_version.");

                    byte type = envelope[5];
                    uint payloadLength = ReadUInt32(envelope, 8);
                    if (payloadLength > MaxPayloadBytes)
                        throw new InvalidDataException("AWSP message is too large.");
                    byte[] payload = new byte[(int)payloadLength];
                    if (payload.Length > 0 && !ReadExactly(stream, payload, 0, payload.Length, false))
                        throw new EndOfStreamException("AWSP message ended before its payload was complete.");

                    if (!_headerRead && type == 1)
                    {
                        int declaredVersion;
                        string headerJson = Encoding.UTF8.GetString(payload);
                        if (!TryGetJsonInt(headerJson, "protocol_version", out declaredVersion) ||
                            declaredVersion != envelope[4])
                            throw new InvalidDataException("AWSP HEADER protocol_version does not match its message envelope.");
                    }

                    if (sessionId != Volatile.Read(ref _sessionGeneration)) break;
                    ProcessMessage(type, payload, sessionId);
                    if (type == 6) break;
                }

                if (!process.WaitForExit(5000))
                    MainWindow.StopPreviewProcess(process);
                if (process.HasExited) process.WaitForExit();
                if (!_closing && sessionId == Volatile.Read(ref _sessionGeneration) && !_gotDone && !_gotError)
                {
                    string detail;
                    lock (_processLock) detail = _lastStderr;
                    if (string.IsNullOrWhiteSpace(detail))
                        detail = "The preview stream ended before DONE.";
                    SetFailure(detail, sessionId);
                }
                else if (!_closing && sessionId == Volatile.Read(ref _sessionGeneration) && !_gotError && process.HasExited && process.ExitCode != 0)
                {
                    string detail;
                    lock (_processLock) detail = _lastStderr;
                    SetFailure(string.IsNullOrWhiteSpace(detail)
                        ? "AW.exe exited with code " + process.ExitCode + "."
                        : detail, sessionId);
                }
            }
            catch (Exception ex)
            {
                if (!_closing && sessionId == Volatile.Read(ref _sessionGeneration))
                {
                    string detail;
                    lock (_processLock) detail = _lastStderr;
                    SetFailure(string.IsNullOrWhiteSpace(detail) ? ex.Message : detail, sessionId);
                    MainWindow.StopPreviewProcess(process);
                }
            }
            finally
            {
                try
                {
                    if (!process.HasExited && !process.WaitForExit(1500))
                        MainWindow.StopPreviewProcess(process);
                    if (!process.HasExited) MainWindow.StopPreviewProcess(process);
                    if (process.HasExited) process.WaitForExit();
                }
                catch { }
                lock (_processLock)
                {
                    if (ReferenceEquals(_process, process))
                        _process = null;
                }
                try { process.Dispose(); }
                catch { }
            }
        }

        private void ProcessMessage(byte type, byte[] payload, int sessionId)
        {
            if (_closing || sessionId != Volatile.Read(ref _sessionGeneration)) return;
            switch (type)
            {
                case 1:
                    ReadHeader(payload);
                    break;
                case 2:
                    if (!_headerRead)
                        throw new InvalidDataException("PALETTE arrived before HEADER.");
                    if (payload.Length != 1024)
                        throw new InvalidDataException("PALETTE must contain exactly 1024 bytes.");
                    _palette = payload;
                    break;
                case 3:
                    ReadBackground(payload, sessionId);
                    break;
                case 4:
                    ReadFrame(payload, sessionId);
                    break;
                case 5:
                    if (payload.Length != 0)
                        throw new InvalidDataException("DONE payload must be empty.");
                    if (!_finalFrameReceived || !_edgeReceived)
                        throw new InvalidDataException("DONE arrived before the final FRAME and FRAME_EDGE.");
                    _gotDone = true;
                    DispatchUi(() =>
                    {
                        RefreshFrequencyGuideLines();
                        if (_fullResolutionViewPending) return;
                        ShowPreviewStatus(_zoomUnavailable ? _zoomUnavailableText : _finishedText);
                        UpdatePreviewToolbarStates();
                    }, sessionId);
                    break;
                case 6:
                    _gotError = true;
                    SetFailure(Encoding.UTF8.GetString(payload), sessionId);
                    break;
                case 7:
                    ReadFrameEdge(payload, sessionId);
                    break;
                case 10:
                    ReadFullResolutionView(payload, sessionId);
                    break;
                case 11:
                    ReadFullResolutionViewStarted(payload, sessionId);
                    break;
                case 12:
                    ReadFullResolutionZoomUnavailable(payload, sessionId);
                    break;
                case 13:
                    ReadFrameReplacement(payload, sessionId);
                    break;
                default:
                    throw new InvalidDataException("Unknown AWSP message type: " + type + ".");
            }
        }

        private void ReadHeader(byte[] payload)
        {
            string json = Encoding.UTF8.GetString(payload);
            int protocolVersion, sampleRate, bw, bh, edgeThickness;
            string paletteFormat, frameFormat, edgeFormat;
            bool fullResolutionZoom;
            if (!TryGetJsonInt(json, "protocol_version", out protocolVersion) ||
                (protocolVersion != 2 && protocolVersion != 3 && protocolVersion != 4 && protocolVersion != 5 && protocolVersion != 6) ||
                !TryGetJsonInt(json, "sample_rate", out sampleRate) || sampleRate <= 0 ||
                !TryGetJsonString(json, "palette_format", out paletteFormat) || paletteFormat != "BGRA32" ||
                !TryGetJsonString(json, "frame_format", out frameFormat) || frameFormat != "Indexed8" ||
                !TryGetJsonString(json, "frame_edge_format", out edgeFormat) || edgeFormat != "BGRA32" ||
                !TryGetJsonInt(json, "frame_edge_thickness_px", out edgeThickness) || edgeThickness != 1 ||
                !TryGetJsonBool(json, "full_resolution_zoom", out fullResolutionZoom) ||
                !TryGetJsonInt(json, "background_width", out bw) ||
                !TryGetJsonInt(json, "background_height", out bh))
                throw new InvalidDataException("HEADER has no valid background dimensions.");

            // v6 adds measured bitrate metadata. Older previews remain valid and
            // simply leave the rate panel blank.
            string codecName = "";
            string bitrateBasis = "file";
            double streamRateRaw = -1.0;
            double fileRateRaw = -1.0;
            if (protocolVersion >= 6)
            {
                if (!TryGetJsonString(json, "codec_name", out codecName) ||
                    !TryGetJsonString(json, "bitrate_basis", out bitrateBasis) ||
                    !TryGetJsonDouble(json, "stream_bitrate_kbps", out streamRateRaw) ||
                    !TryGetJsonDouble(json, "file_bitrate_kbps", out fileRateRaw) ||
                    (bitrateBasis != "stream" && bitrateBasis != "packets" && bitrateBasis != "pcm" && bitrateBasis != "file") ||
                    streamRateRaw < -1.0 || streamRateRaw > 10000000.0 ||
                    fileRateRaw < -1.0 || fileRateRaw > 10000000.0)
                    throw new InvalidDataException("HEADER contains invalid bitrate metadata.");
            }

            Match rect = Regex.Match(json, "\\\"plot_rect\\\"\\s*:\\s*\\{([^}]*)\\}");
            if (!rect.Success ||
                !TryGetJsonInt(rect.Groups[1].Value, "x", out _plotX) ||
                !TryGetJsonInt(rect.Groups[1].Value, "y", out _plotY) ||
                !TryGetJsonInt(rect.Groups[1].Value, "width", out _plotWidth) ||
                !TryGetJsonInt(rect.Groups[1].Value, "height", out _plotHeight))
                throw new InvalidDataException("HEADER has no valid plot_rect.");

            Match guideRect = Regex.Match(json, "\\\"guide_rect\\\"\\s*:\\s*\\{([^}]*)\\}");
            if (!guideRect.Success ||
                !TryGetJsonDouble(guideRect.Groups[1].Value, "x", out _baseGuidePlotX) ||
                !TryGetJsonDouble(guideRect.Groups[1].Value, "y", out _baseGuidePlotY) ||
                !TryGetJsonDouble(guideRect.Groups[1].Value, "width", out _baseGuidePlotWidth) ||
                !TryGetJsonDouble(guideRect.Groups[1].Value, "height", out _baseGuidePlotHeight))
                throw new InvalidDataException("HEADER has no valid guide_rect.");

            if (bw <= 0 || bh <= 0 || bw > 20000 || bh > 20000 ||
                _plotX < 1 || _plotY < 1 || _plotWidth <= 0 || _plotHeight <= 0 ||
                _plotX + _plotWidth >= bw || _plotY + _plotHeight >= bh ||
                !IsValidGuideRect(_baseGuidePlotX, _baseGuidePlotY, _baseGuidePlotWidth,
                                  _baseGuidePlotHeight, bw, bh))
                throw new InvalidDataException("HEADER contains invalid bitmap or plot dimensions.");

            bool edgeRequired;
            if (!TryGetJsonBool(json, "frame_edge_required", out edgeRequired) || !edgeRequired)
                throw new InvalidDataException("This receiver requires FRAME_EDGE support.");

            _guidePlotX = _baseGuidePlotX;
            _guidePlotY = _baseGuidePlotY;
            _guidePlotWidth = _baseGuidePlotWidth;
            _guidePlotHeight = _baseGuidePlotHeight;
            _protocolVersion = protocolVersion;
            _sampleRate = sampleRate;
            _codecName = codecName;
            _bitrateBasis = bitrateBasis;
            _streamBitrateKbps = streamRateRaw > 0.0 ? (double?)streamRateRaw : null;
            _fileBitrateKbps = fileRateRaw > 0.0 ? (double?)fileRateRaw : null;
            _backgroundWidth = bw;
            _backgroundHeight = bh;
            _fullResolutionZoomSupported = fullResolutionZoom;
            _headerRead = true;
            DispatchUi(UpdateBitrateStatus, Volatile.Read(ref _sessionGeneration));
        }

        private void UpdateBitrateStatus()
        {
            if (_bitrateStatusText == null) return;
            var parts = new List<string>();
            if (_streamBitrateKbps.HasValue)
            {
                bool isPcm = _bitrateBasis == "pcm" || (_codecName ?? "").StartsWith("pcm_", StringComparison.OrdinalIgnoreCase);
                string label = isPcm ? "PCM" : "Stream avg";
                parts.Add(label + " " + _streamBitrateKbps.Value.ToString("0.#", CultureInfo.InvariantCulture) + " kbps");
            }
            else if (_fileBitrateKbps.HasValue)
            {
                parts.Add("File avg " + _fileBitrateKbps.Value.ToString("0.#", CultureInfo.InvariantCulture) + " kbps");
            }
            _bitrateStatusText.Text = string.Join("  ·  ", parts);
            string bitrateTooltip = BuildBitrateTooltip();
            // An empty tooltip string is shown by WPF as a small empty frame; disable it instead.
            _bitrateStatusText.ToolTip = string.IsNullOrWhiteSpace(bitrateTooltip) ? null : bitrateTooltip;
            _bitrateStatusText.Foreground = Theme.Brush("TextDim");
        }

        private string BuildBitrateTooltip()
        {
            var lines = new List<string>();
            if (!string.IsNullOrWhiteSpace(_codecName)) lines.Add("Codec: " + _codecName);
            if (_streamBitrateKbps.HasValue)
            {
                bool isPcm = _bitrateBasis == "pcm" || (_codecName ?? "").StartsWith("pcm_", StringComparison.OrdinalIgnoreCase);
                string rateDescription = isPcm
                    ? "Calculated PCM data rate: "
                    : (_bitrateBasis == "packets"
                        ? "Audio-stream average calculated from packet sizes: "
                        : "Measured audio-stream average: ");
                lines.Add(rateDescription + _streamBitrateKbps.Value.ToString("0.0", CultureInfo.InvariantCulture) + " kbps");
            }
            if (_fileBitrateKbps.HasValue)
                lines.Add("Whole-file average (includes container metadata): " +
                    _fileBitrateKbps.Value.ToString("0.0", CultureInfo.InvariantCulture) + " kbps");
            return string.Join(Environment.NewLine, lines);
        }

        private void ReadBackground(byte[] payload, int sessionId)
        {
            if (!_headerRead || _backgroundWidth <= 0 || _backgroundHeight <= 0 || _palette == null)
                throw new InvalidDataException("BACKGROUND arrived before HEADER or PALETTE.");
            long expected = 8L + (long)_backgroundWidth * _backgroundHeight * 4L;
            if (expected != payload.Length)
                throw new InvalidDataException("BACKGROUND size does not match its dimensions.");

            byte[] pixels = new byte[payload.Length - 8];
            Buffer.BlockCopy(payload, 8, pixels, 0, pixels.Length);
            DispatchUi(() =>
            {
                var bitmap = new WriteableBitmap(_backgroundWidth, _backgroundHeight,
                    96, 96, PixelFormats.Bgra32, null);
                bitmap.WritePixels(new Int32Rect(0, 0, _backgroundWidth, _backgroundHeight),
                    pixels, _backgroundWidth * 4, 0);
                _bitmap = bitmap;
                _image.Source = bitmap;
                if (_dropTarget != null) _dropTarget.SetEmptyStateVisible(false);
                SetImageHostSize(_backgroundWidth, _backgroundHeight);
                RefreshFrequencyGuideLines();
                UpdatePreviewToolbarStates();
                if (_fitToWindow) FitImageToWindow();
                else if (_zoomFactor > 1.001 && _fullResolutionZoomSupported)
                    RequestFullResolutionView();
            }, sessionId);
        }

        private void ReadFrame(byte[] payload, int sessionId)
        {
            if (_palette == null || _bitmap == null || _finalFrameReceived)
                throw new InvalidDataException("FRAME arrived before PALETTE/BACKGROUND or after the final FRAME.");
            if (payload.Length < 12)
                throw new InvalidDataException("FRAME payload is shorter than its prefix.");

            uint sequence = ReadUInt32(payload, 0);
            byte progress = payload[4];
            byte flags = payload[5];
            ushort reserved = ReadUInt16(payload, 6);
            uint filled = ReadUInt32(payload, 8);
            if (reserved != 0 || (flags & 0xFE) != 0 || filled == 0 || filled > _plotWidth || progress > 100)
                throw new InvalidDataException("FRAME prefix contains invalid values.");
            if ((int)sequence != _lastFrameSequence + 1)
                throw new InvalidDataException("FRAME sequence is not consecutive.");

            long expected = 12L + (long)_plotHeight * filled;
            if (expected != payload.Length)
                throw new InvalidDataException("FRAME data length does not match the plot dimensions.");

            int pixelCount = checked(_plotHeight * (int)filled);
            byte[] bgra = new byte[checked(pixelCount * 4)];
            int sourceOffset = 12;
            for (int i = 0, dst = 0; i < pixelCount; i++, dst += 4)
            {
                int paletteOffset = payload[sourceOffset + i] * 4;
                bgra[dst] = _palette[paletteOffset];
                bgra[dst + 1] = _palette[paletteOffset + 1];
                bgra[dst + 2] = _palette[paletteOffset + 2];
                bgra[dst + 3] = _palette[paletteOffset + 3];
            }

            int width = (int)filled;
            _lastAnalysisProgress = progress;
            DispatchUi(() =>
            {
                _bitmap.WritePixels(new Int32Rect(_plotX, _plotY, width, _plotHeight),
                    bgra, width * 4, 0);
                if (!_fullResolutionViewPending)
                {
                    ShowPreviewProgress(false, progress);
                }
            }, sessionId);

            _lastFrameSequence = (int)sequence;
            if ((flags & 1) != 0)
            {
                if (progress != 100 || filled != _plotWidth)
                    throw new InvalidDataException("Final FRAME must cover the complete plot at 100%.");
                _finalFrameReceived = true;
                _finalFrameSequence = (int)sequence;
            }
        }

        private void ReadFrameReplacement(byte[] payload, int sessionId)
        {
            if (!_finalFrameReceived || !_edgeReceived || _palette == null || _bitmap == null)
                throw new InvalidDataException("FRAME_REPLACEMENT arrived before the original final frame.");
            if (payload.Length < 12)
                throw new InvalidDataException("FRAME_REPLACEMENT payload is shorter than its prefix.");

            uint sequence = ReadUInt32(payload, 0);
            byte progress = payload[4];
            byte flags = payload[5];
            ushort reserved = ReadUInt16(payload, 6);
            uint filled = ReadUInt32(payload, 8);
            if (reserved != 0 || flags != 1 || progress != 100 || filled != _plotWidth ||
                (int)sequence != _lastFrameSequence + 1)
                throw new InvalidDataException("FRAME_REPLACEMENT prefix is invalid.");

            long expected = 12L + (long)_plotHeight * filled;
            if (expected != payload.Length)
                throw new InvalidDataException("FRAME_REPLACEMENT data length does not match the plot dimensions.");

            int pixelCount = checked(_plotHeight * (int)filled);
            byte[] bgra = new byte[checked(pixelCount * 4)];
            int sourceOffset = 12;
            for (int i = 0, dst = 0; i < pixelCount; i++, dst += 4)
            {
                int paletteOffset = payload[sourceOffset + i] * 4;
                bgra[dst] = _palette[paletteOffset];
                bgra[dst + 1] = _palette[paletteOffset + 1];
                bgra[dst + 2] = _palette[paletteOffset + 2];
                bgra[dst + 3] = _palette[paletteOffset + 3];
            }

            DispatchUi(() =>
            {
                _bitmap.WritePixels(new Int32Rect(_plotX, _plotY, _plotWidth, _plotHeight),
                    bgra, _plotWidth * 4, 0);
                _averageUpdatePending = false;
                if (_zoomFactor <= 1.001)
                    _image.Source = _bitmap;
                if (_gotDone)
                    ShowPreviewStatus(_zoomUnavailable ? _zoomUnavailableText : _finishedText);
                else
                    ShowPreviewProgress(false, _lastAnalysisProgress);
                UpdatePreviewToolbarStates();
            }, sessionId);
            _lastFrameSequence = (int)sequence;
        }

        private void ReadFrameEdge(byte[] payload, int sessionId)
        {
            if (!_finalFrameReceived || _edgeReceived)
                throw new InvalidDataException("FRAME_EDGE must follow the final FRAME exactly once.");
            if (payload.Length < 4)
                throw new InvalidDataException("FRAME_EDGE payload is too short.");
            uint sequence = ReadUInt32(payload, 0);
            if ((int)sequence != _finalFrameSequence)
                throw new InvalidDataException("FRAME_EDGE sequence does not match the final FRAME.");

            int edgeWidth = _plotWidth + 2;
            int edgePixels = checked(edgeWidth * 2 + _plotHeight * 2);
            int expected = checked(4 + edgePixels * 4);
            if (payload.Length != expected)
                throw new InvalidDataException("FRAME_EDGE size does not match the plot dimensions.");

            int topOffset = 4;
            int bottomOffset = topOffset + edgeWidth * 4;
            int leftOffset = bottomOffset + edgeWidth * 4;
            int rightOffset = leftOffset + _plotHeight * 4;
            DispatchUi(() =>
            {
                _bitmap.WritePixels(new Int32Rect(_plotX - 1, _plotY - 1, edgeWidth, 1),
                    payload, edgeWidth * 4, topOffset);
                _bitmap.WritePixels(new Int32Rect(_plotX - 1, _plotY + _plotHeight, edgeWidth, 1),
                    payload, edgeWidth * 4, bottomOffset);
                _bitmap.WritePixels(new Int32Rect(_plotX - 1, _plotY, 1, _plotHeight),
                    payload, 4, leftOffset);
                _bitmap.WritePixels(new Int32Rect(_plotX + _plotWidth, _plotY, 1, _plotHeight),
                    payload, 4, rightOffset);
                if (_averageUpdatePending)
                {
                    _averageUpdatePending = false;
                    UpdatePreviewToolbarStates();
                }
            }, sessionId);
            _edgeReceived = true;
        }

        private void ReadFullResolutionViewStarted(byte[] payload, int sessionId)
        {
            if (!_fullResolutionZoomSupported || payload.Length != 8)
                throw new InvalidDataException("FULL_RESOLUTION_RENDER_STARTED must contain an 8-byte request prefix.");

            uint requestId = ReadUInt32(payload, 0);
            float requestedScale = BitConverter.ToSingle(payload, 4);
            if (float.IsNaN(requestedScale) || float.IsInfinity(requestedScale) ||
                requestedScale <= 1.0f || requestedScale > 4.0f)
                throw new InvalidDataException("FULL_RESOLUTION_RENDER_STARTED contains an invalid scale.");
            if ((int)requestId != _latestViewRequestId)
                return;

            DispatchUi(() =>
            {
                if (_closing || (int)requestId != _latestViewRequestId) return;
                _fullResolutionViewPending = true;
                BeginFullResolutionRender(requestedScale);
                UpdatePreviewToolbarStates();
            }, sessionId);
        }

        private void ReadFullResolutionZoomUnavailable(byte[] payload, int sessionId)
        {
            if (payload.Length > 4096)
                throw new InvalidDataException("FULL_RESOLUTION_ZOOM_UNAVAILABLE message is too large.");

            // The optional raw STFT cache can fail to create or run out of disk
            // space after preview has started.  Keep the base preview alive and
            // fall back to normal bitmap scaling instead of treating this as a
            // fatal protocol error.
            DispatchUi(() =>
            {
                if (_closing) return;
                _fullResolutionZoomSupported = false;
                _fullResolutionViewPending = false;
                _zoomUnavailable = true;
                // AW keeps the reduction the session started with (see disable_preview_zoom).
                _averageModeEnabled = _sessionStartedAverage;
                _averageUpdatePending = false;
                UpdateAverageModeControls();
                _latestViewRequestId = Interlocked.Increment(ref _nextViewRequestId);
                ShowBaseBitmap();
                if (_gotDone)
                    ShowPreviewStatus(_zoomUnavailableText);
                else
                    ShowPreviewProgress(false, _lastAnalysisProgress);
                UpdatePreviewToolbarStates();
            }, sessionId);
        }

        private void ReadFullResolutionView(byte[] payload, int sessionId)
        {
            if (!_fullResolutionZoomSupported || payload.Length < 32)
                throw new InvalidDataException("FULL_RESOLUTION_VIEW arrived without capability or a valid header.");

            uint requestId = ReadUInt32(payload, 0);
            uint width = ReadUInt32(payload, 4);
            uint height = ReadUInt32(payload, 8);
            float renderedScale = BitConverter.ToSingle(payload, 12);
            double guideX = BitConverter.ToSingle(payload, 16);
            double guideY = BitConverter.ToSingle(payload, 20);
            double guideWidth = BitConverter.ToSingle(payload, 24);
            double guideHeight = BitConverter.ToSingle(payload, 28);
            if (width == 0 || height == 0 || width > 12000 || height > 12000 ||
                float.IsNaN(renderedScale) || float.IsInfinity(renderedScale) ||
                renderedScale <= 1.0f || renderedScale > 4.0f ||
                !IsValidGuideRect(guideX, guideY, guideWidth, guideHeight, width, height))
                throw new InvalidDataException("FULL_RESOLUTION_VIEW contains invalid dimensions, scale or guide geometry.");

            long expected = 32L + (long)width * height * 4L;
            if (expected != payload.Length)
                throw new InvalidDataException("FULL_RESOLUTION_VIEW byte count does not match its dimensions.");
            if ((int)requestId != _latestViewRequestId)
                return;

            byte[] pixels = new byte[payload.Length - 32];
            Buffer.BlockCopy(payload, 32, pixels, 0, pixels.Length);
            BitmapSource bitmap = BitmapSource.Create((int)width, (int)height,
                96, 96, PixelFormats.Bgra32, null, pixels, checked((int)width * 4));
            bitmap.Freeze();

            DispatchUi(() =>
            {
                if (_closing || (int)requestId != _latestViewRequestId) return;
                _fullResolutionViewPending = false;
                _averageUpdatePending = false;
                _renderedZoomFactor = renderedScale;
                _guidePlotX = guideX;
                _guidePlotY = guideY;
                _guidePlotWidth = guideWidth;
                _guidePlotHeight = guideHeight;
                _image.Source = bitmap;
                SetImageHostSize(width, height);
                if (_gotDone)
                    ShowPreviewStatus(_zoomUnavailable ? _zoomUnavailableText : _finishedText);
                else
                    ShowPreviewProgress(false, _lastAnalysisProgress);
                UpdatePreviewToolbarStates();
                double transform = _zoomFactor / Math.Max(1.0, _renderedZoomFactor);
                _imageScale.ScaleX = transform;
                _imageScale.ScaleY = transform;
                RefreshFrequencyGuideLines();
            }, sessionId);
        }

        private void DispatchUi(Action action, int sessionId)
        {
            if (_closing || Dispatcher.HasShutdownStarted ||
                sessionId != Volatile.Read(ref _sessionGeneration)) return;
            try
            {
                Dispatcher.Invoke(new Action(() =>
                {
                    if (!_closing && sessionId == Volatile.Read(ref _sessionGeneration))
                        action();
                }));
            }
            catch (InvalidOperationException) { if (!_closing && sessionId == Volatile.Read(ref _sessionGeneration)) throw; }
            catch (TaskCanceledException) { if (!_closing && sessionId == Volatile.Read(ref _sessionGeneration)) throw; }
        }

        private void SetFailure(string message, int sessionId)
        {
            DispatchUi(() =>
            {
                ShowPreviewStatus(_failedText + " " + (message ?? ""));
                UpdatePreviewToolbarStates();
            }, sessionId);
        }

        private void SetStatus(string value)
        {
            if (_closing || Dispatcher.HasShutdownStarted) return;
            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!_closing) ShowPreviewStatus(value ?? "");
                }));
            }
            catch { }
        }

        private static bool ReadExactly(Stream stream, byte[] buffer, int offset, int count, bool allowCleanEof)
        {
            int read = 0;
            while (read < count)
            {
                int n = stream.Read(buffer, offset + read, count - read);
                if (n <= 0)
                {
                    if (read == 0 && allowCleanEof) return false;
                    throw new EndOfStreamException("Unexpected end of AWSP stream.");
                }
                read += n;
            }
            return true;
        }

        private static uint ReadUInt32(byte[] bytes, int offset)
        {
            return (uint)(bytes[offset] |
                (bytes[offset + 1] << 8) |
                (bytes[offset + 2] << 16) |
                (bytes[offset + 3] << 24));
        }

        private static ushort ReadUInt16(byte[] bytes, int offset)
        {
            return (ushort)(bytes[offset] | (bytes[offset + 1] << 8));
        }

        private static bool TryGetJsonInt(string json, string name, out int value)
        {
            Match m = Regex.Match(json, "\\\"" + Regex.Escape(name) + "\\\"\\s*:\\s*(-?\\d+)");
            return int.TryParse(m.Success ? m.Groups[1].Value : "", NumberStyles.Integer,
                CultureInfo.InvariantCulture, out value);
        }

        private static bool TryGetJsonDouble(string json, string name, out double value)
        {
            Match m = Regex.Match(json, "\\\"" + Regex.Escape(name) + "\\\"\\s*:\\s*([+-]?(?:\\d+(?:\\.\\d*)?|\\.\\d+)(?:[eE][+-]?\\d+)?)");
            return double.TryParse(m.Success ? m.Groups[1].Value : "", NumberStyles.Float,
                CultureInfo.InvariantCulture, out value) && !double.IsNaN(value) && !double.IsInfinity(value);
        }

        private static bool IsValidGuideRect(double x, double y, double width, double height,
                                             double imageWidth, double imageHeight)
        {
            return !double.IsNaN(x) && !double.IsInfinity(x) &&
                   !double.IsNaN(y) && !double.IsInfinity(y) &&
                   !double.IsNaN(width) && !double.IsInfinity(width) &&
                   !double.IsNaN(height) && !double.IsInfinity(height) &&
                   x >= 0.0 && y >= 0.0 && width > 0.0 && height > 0.0 &&
                   x + width <= imageWidth + 1.0 && y + height <= imageHeight + 1.0;
        }

        private static bool TryGetJsonString(string json, string name, out string value)
        {
            string pattern = "\"" + Regex.Escape(name) + "\"\\s*:\\s*\"([^\"]*)\"";
            Match m = Regex.Match(json, pattern);
            value = m.Success ? m.Groups[1].Value : "";
            return m.Success;
        }

        private static bool TryGetJsonBool(string json, string name, out bool value)
        {
            Match m = Regex.Match(json, "\\\"" + Regex.Escape(name) + "\\\"\\s*:\\s*(true|false)",
                RegexOptions.IgnoreCase);
            if (!m.Success) { value = false; return false; }
            return bool.TryParse(m.Groups[1].Value, out value);
        }
    }
}
/>
                        </Trigger>
                        <Trigger Property='IsEnabled' Value='False'>
                            <Setter TargetName='ButtonBorder' Property='Opacity' Value='0.42'/>
                        </Trigger>
                        <MultiTrigger>
                            <MultiTrigger.Conditions>
                                <Condition Property='Tag' Value='On'/>
                                <Condition Property='IsMouseOver' Value='True'/>
                            </MultiTrigger.Conditions>
                            <Setter TargetName='ButtonBorder' Property='Background' Value='__ACTIVE_HOVER_FILL__'/>
                            <Setter TargetName='ButtonBorder' Property='BorderBrush' Value='__ACTIVE_HOVER_BORDER__'/>
                        </MultiTrigger>
                        <MultiTrigger>
                            <MultiTrigger.Conditions>
                                <Condition Property='Tag' Value='On'/>
                                <Condition Property='IsPressed' Value='True'/>
                            </MultiTrigger.Conditions>
                            <Setter TargetName='ButtonBorder' Property='Background' Value='__ACTIVE_PRESSED_FILL__'/>
                            <Setter TargetName='ButtonBorder' Property='BorderBrush' Value='__ACTIVE_PRESSED_BORDER__'/>
                        </MultiTrigger>
                        <MultiTrigger>
                            <MultiTrigger.Conditions>
                                <Condition Property='Tag' Value='On'/>
                                <Condition Property='IsKeyboardFocused' Value='True'/>
                            </MultiTrigger.Conditions>
                            <Setter TargetName='ButtonBorder' Property='BorderBrush' Value='$Accent

        private void ToggleGuidesByUser()
        {
            SetFrequencyGuideLinesVisible(!_guideLinesVisible);
            if (!_rememberOptions) return;
            _rememberedGuides = _guideLinesVisible;
            DisableRememberIfNothingToKeep();
            NotifyRememberedOptions();
        }

        private void ToggleAverageByUser()
        {
            bool before = _averageModeEnabled;
            SetAverageMode(!before);
            // An unsupported file forces the mode off without the user choosing it: do not store that.
            if (!_rememberOptions || _averageModeEnabled == before) return;
            _rememberedAverage = _averageModeEnabled;
            DisableRememberIfNothingToKeep();
            NotifyRememberedOptions();
        }

        // "Remember" only makes sense while at least one of Frequency guides / Average is on.
        private bool HasOptionsToRemember { get { return _guideLinesVisible || _averageModeEnabled; } }

        // The user switched both options off: there is nothing left to keep, so Remember turns itself off.
        private void DisableRememberIfNothingToKeep()
        {
            if (_rememberedGuides || _rememberedAverage) return;
            _rememberOptions = false;
            UpdateRememberButton();
        }

        private void SetRememberOptions(bool remember)
        {
            if (remember && !HasOptionsToRemember) return;
            _rememberOptions = remember;
            // Turning it on stores what is on screen now; turning it off forgets the stored choices.
            _rememberedGuides = remember && _guideLinesVisible;
            _rememberedAverage = remember && _averageModeEnabled;
            UpdateRememberButton();
            NotifyRememberedOptions();
        }

        private void UpdateRememberButton()
        {
            if (_rememberButton == null) return;
            string label = _localize != null ? _localize("Remember") : "Remember";
            SetToggleState(_rememberButton, label, _rememberOptions);
            UpdateRememberButtonEnabled();
        }

        // Enabled only when the view is interactive AND guides or Average are on
        // (an already active Remember stays clickable so it can always be switched off).
        private void UpdateRememberButtonEnabled()
        {
            if (_rememberButton == null) return;
            _rememberButton.IsEnabled = CanInteractWithSpectrogram() &&
                (HasOptionsToRemember || _rememberOptions);
        }

        private void NotifyRememberedOptions()
        {
            Action<bool, bool, bool> handler = RememberedOptionsChanged;
            if (handler != null) handler(_rememberOptions, _rememberedGuides, _rememberedAverage);
        }

        // AW.exe is started in Average mode from the first frame when the choice is remembered.
        private string BuildStartArguments()
        {
            const string normal = "--spectro-preview";
            string args = _baseArguments ?? "";
            if (StartAverage && args.StartsWith(normal + " ", StringComparison.Ordinal))
                return normal + "-average" + args.Substring(normal.Length);
            return args;
        }

        private void SetAverageMode(bool enabled)
        {
            if (!_fullResolutionZoomSupported || _closing)
            {
                _averageModeEnabled = false;
                UpdateAverageModeControls();
                return;
            }
            if (_averageModeEnabled == enabled) return;

            Process process;
            lock (_processLock) process = _process;
            if (process == null || process.HasExited)
            {
                _averageModeEnabled = false;
                UpdateAverageModeControls();
                ShowPreviewStatus(_finishedText);
                return;
            }

            _averageModeEnabled = enabled;
            _averageUpdatePending = true;
            UpdateAverageModeControls();
            try
            {
                byte[] command = Encoding.ASCII.GetBytes(enabled ? "AVG=1\n" : "AVG=0\n");
                Stream input = process.StandardInput.BaseStream;
                input.Write(command, 0, command.Length);
                input.Flush();
                if (_gotDone)
                    ShowPreviewProgress(true, 0);
                if (!_fitToWindow && _zoomFactor > NativeZoomFactor + ZoomFactorEpsilon &&
                    _fullResolutionZoomSupported)
                    RequestFullResolutionView();
            }
            catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is InvalidOperationException)
            {
                _averageModeEnabled = !enabled;
                _averageUpdatePending = false;
                UpdateAverageModeControls();
                if (_gotDone) ShowPreviewStatus(ex.Message);
                else SetStatus(ex.Message);
            }
        }

        private void UpdateAverageModeControls()
        {
            SetToggleState(_averageModeButton, _averageModeText + " (A)", _averageModeEnabled);
            UpdatePreviewToolbarStates();
        }

        private void SetFrequencyGuideLinesVisible(bool visible)
        {
            _guideLinesVisible = visible;
            SetToggleState(_guideLinesButton, _frequencyGuidesButtonText + " (G)", visible);
            UpdateRememberButtonEnabled();
            RefreshFrequencyGuideLines();
        }

        private void SetImageHostSize(double width, double height)
        {
            _image.Width = width;
            _image.Height = height;
            _imageHost.Width = width;
            _imageHost.Height = height;
            _guideOverlay.Width = width;
            _guideOverlay.Height = height;
            RefreshFrequencyGuideLines();
            UpdateImagePanCursor();
        }

        // ---- Real-Time image panning ----
        // Pure math is kept separate from WPF input routing so the boundary and
        // offset rules can be tested independently from live mouse interaction.
        private static class ImagePanLogic
        {
            public const double OverflowThreshold = 0.5;

            public static bool CanScrollAxis(double extent, double viewport)
            {
                if (double.IsNaN(extent) || double.IsInfinity(extent) ||
                    double.IsNaN(viewport) || double.IsInfinity(viewport)) return false;
                return extent - viewport > OverflowThreshold;
            }

            public static double ClampOffset(double offset, double extent, double viewport)
            {
                if (double.IsNaN(offset) || double.IsInfinity(offset)) return 0.0;
                double max = Math.Max(0.0, extent - viewport);
                return Math.Max(0.0, Math.Min(max, offset));
            }

            public static double PanOffset(double startOffset, double mouseDelta,
                                           double extent, double viewport)
            {
                return ClampOffset(startOffset - mouseDelta, extent, viewport);
            }
        }

        private bool CanPanImageHorizontally()
        {
            return _imageScroll.HorizontalScrollBarVisibility != ScrollBarVisibility.Disabled &&
                   ImagePanLogic.CanScrollAxis(_imageScroll.ExtentWidth, _imageScroll.ViewportWidth);
        }

        private bool CanPanImageVertically()
        {
            return _imageScroll.VerticalScrollBarVisibility != ScrollBarVisibility.Disabled &&
                   ImagePanLogic.CanScrollAxis(_imageScroll.ExtentHeight, _imageScroll.ViewportHeight);
        }

        private bool CanPanImageNow()
        {
            return CanInteractWithSpectrogram() && _imageHost != null && _imageHost.IsVisible &&
                   _imageHost.Width > 0.0 && _imageHost.Height > 0.0 &&
                   (CanPanImageHorizontally() || CanPanImageVertically());
        }

        private bool IsInsideImageHost(object source)
        {
            DependencyObject node = source as DependencyObject;
            while (node != null)
            {
                if (ReferenceEquals(node, _imageHost)) return true;
                if (ReferenceEquals(node, _imageScroll)) return false;
                node = node is Visual ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);
            }
            return false;
        }

        private void ImageScroll_QueryCursor(object sender, QueryCursorEventArgs e)
        {
            if (_closing) return;
            // The move cursor is a drag state, not a hover hint. Keep the ordinary
            // Windows arrow until an eligible left-button pan has actually begun.
            if (_isPanningImage && Mouse.LeftButton == MouseButtonState.Pressed)
            {
                e.Cursor = Cursors.ScrollAll;
                e.Handled = true;
            }
        }

        private void ImageScroll_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (_closing || _isPanningImage || !IsInsideImageHost(e.OriginalSource) || !CanPanImageNow())
                return;

            _panOrigin = e.GetPosition(_imageScroll);
            _panStartHorizontalOffset = _imageScroll.HorizontalOffset;
            _panStartVerticalOffset = _imageScroll.VerticalOffset;
            _isPanningImage = true;
            if (!_imageScroll.CaptureMouse())
            {
                _isPanningImage = false;
                return;
            }
            e.Handled = true;
            UpdateImagePanCursor();
        }

        private void ImageScroll_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (!_isPanningImage) return;
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                EndImagePan();
                return;
            }

            Point current = e.GetPosition(_imageScroll);
            double deltaX = current.X - _panOrigin.X;
            double deltaY = current.Y - _panOrigin.Y;
            if (CanPanImageHorizontally())
            {
                _imageScroll.ScrollToHorizontalOffset(ImagePanLogic.PanOffset(
                    _panStartHorizontalOffset, deltaX,
                    _imageScroll.ExtentWidth, _imageScroll.ViewportWidth));
            }
            if (CanPanImageVertically())
            {
                _imageScroll.ScrollToVerticalOffset(ImagePanLogic.PanOffset(
                    _panStartVerticalOffset, deltaY,
                    _imageScroll.ExtentHeight, _imageScroll.ViewportHeight));
            }
            e.Handled = true;
        }

        private void ImageScroll_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_isPanningImage) return;
            EndImagePan();
            e.Handled = true;
        }

        private void ImageScroll_LostMouseCapture(object sender, MouseEventArgs e)
        {
            if (_isPanningImage && !_imageScroll.IsMouseCaptured)
                EndImagePan();
        }

        private void ImageScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (e.ExtentWidthChange != 0.0 || e.ExtentHeightChange != 0.0 ||
                e.ViewportWidthChange != 0.0 || e.ViewportHeightChange != 0.0)
                UpdateImagePanCursor();
        }

        private void EndImagePan()
        {
            bool wasPanning = _isPanningImage;
            _isPanningImage = false;
            if (wasPanning && _imageScroll.IsMouseCaptured)
                _imageScroll.ReleaseMouseCapture();
            if (wasPanning) UpdateImagePanCursor();
        }

        private void UpdateImagePanCursor()
        {
            if (_closing || _panCursorRefreshPending || Dispatcher.HasShutdownStarted) return;
            _panCursorRefreshPending = true;
            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _panCursorRefreshPending = false;
                    if (!_closing) Mouse.UpdateCursor();
                }), System.Windows.Threading.DispatcherPriority.Input);
            }
            catch (InvalidOperationException)
            {
                _panCursorRefreshPending = false;
            }
        }

        private void ReleaseImagePanHandlers()
        {
            _isPanningImage = false;
            if (_imageScroll.IsMouseCaptured) _imageScroll.ReleaseMouseCapture();
            if (_imageQueryCursorHandler != null)
                _imageScroll.RemoveHandler(Mouse.QueryCursorEvent, _imageQueryCursorHandler);
            _imageScroll.PreviewMouseLeftButtonDown -= ImageScroll_PreviewMouseLeftButtonDown;
            _imageScroll.PreviewMouseMove -= ImageScroll_PreviewMouseMove;
            _imageScroll.PreviewMouseLeftButtonUp -= ImageScroll_PreviewMouseLeftButtonUp;
            _imageScroll.LostMouseCapture -= ImageScroll_LostMouseCapture;
            _imageScroll.ScrollChanged -= ImageScroll_ScrollChanged;
        }

        private void RefreshFrequencyGuideLines()
        {
            if (_guideOverlay == null) return;
            _guideOverlay.Children.Clear();
            if (!_guideLinesVisible || !_headerRead || _sampleRate <= 0 ||
                _guidePlotWidth <= 0 || _guidePlotHeight <= 0 ||
                double.IsNaN(_imageHost.Width) || double.IsNaN(_imageHost.Height) ||
                _imageHost.Width <= 0 || _imageHost.Height <= 0 ||
                !(_image.Source is BitmapSource currentBitmap))
                return;

            double nyquist = _sampleRate / 2.0;
            // Python supplies exact axes geometry for the bitmap currently displayed,
            // including each freshly rendered full-resolution zoom.
            double imageScaleX = _imageHost.Width / currentBitmap.PixelWidth;
            double imageScaleY = _imageHost.Height / currentBitmap.PixelHeight;
            double plotLeft = _guidePlotX * imageScaleX;
            double plotRight = (_guidePlotX + _guidePlotWidth) * imageScaleX;
            double plotTop = _guidePlotY * imageScaleY;
            double plotHeight = _guidePlotHeight * imageScaleY;
            double rasterScale = Math.Max(1.0, Math.Min(4.0, _renderedZoomFactor));

            foreach (double frequency in FrequencyGuideRules.GetFrequencies(nyquist))
            {
                if (frequency <= 0.0 || frequency >= nyquist) continue;
                double y = plotTop + plotHeight * (1.0 - frequency / nyquist);
                if (y <= plotTop || y >= plotTop + plotHeight) continue;
                _guideOverlay.Children.Add(new System.Windows.Shapes.Line
                {
                    X1 = plotLeft, X2 = plotRight, Y1 = y, Y2 = y,
                    Stroke = new SolidColorBrush(FrequencyGuideRules.StrokeColor),
                    StrokeThickness = FrequencyGuideRules.StrokeThickness * rasterScale,
                    StrokeDashArray = FrequencyGuideRules.CreateDashArray(FrequencyGuideRules.StrokeThickness),
                    StrokeDashCap = PenLineCap.Flat,
                    SnapsToDevicePixels = false,
                    IsHitTestVisible = false
                });
            }
        }

        // Reuse the preparation bar while Python builds a full-resolution zoom frame.
        // The main decode percentage is retained separately and restored when rendering ends.
        private void BeginFullResolutionRender(double scale)
        {
            if (_closing) return;
            ShowPreviewProgress(true, 0);
        }

        private void RestoreProgressAfterFullResolutionRender()
        {
            if (_closing) return;
            if (_gotDone)
                ShowPreviewStatus(_zoomUnavailable ? _zoomUnavailableText : _finishedText);
            else
                ShowPreviewProgress(false, _lastAnalysisProgress);
        }

        private void SetZoom(double factor, bool fitToWindow, bool animateFitTransition = false)
        {
            _imageScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            _imageScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            double previousZoomFactor = _zoomFactor;
            double clampedFactor = Math.Max(MinZoomFactor, Math.Min(MaxZoomFactor, factor));
            bool zoomChanged = Math.Abs(clampedFactor - _zoomFactor) > ZoomFactorEpsilon;
            bool fitModeChanged = _fitToWindow != fitToWindow;
            // Fit and 100% are explicit reset actions. They must restore the base
            // bitmap and normal status even when the numeric scale is unchanged.
            bool returnToBaseView = fitToWindow || clampedFactor <= NativeZoomFactor + ZoomFactorEpsilon;

            _fitToWindow = fitToWindow;
            if (!zoomChanged && !fitModeChanged && !returnToBaseView)
            {
                UpdateZoomButtonStates();
                return;
            }

            _zoomFactor = clampedFactor;
            if (fitToWindow)
                _fitZoomFactor = clampedFactor;

            if (returnToBaseView)
            {
                // Invalidate any outstanding FULL_RESOLUTION_VIEW response. This is
                // required even when Fit/100% leaves the numeric zoom unchanged.
                _latestViewRequestId = Interlocked.Increment(ref _nextViewRequestId);
                _fullResolutionViewPending = false;
                _renderedZoomFactor = 1.0;
                _imageScale.ScaleX = _zoomFactor;
                _imageScale.ScaleY = _zoomFactor;
                ShowBaseBitmap();
                if (animateFitTransition && previousZoomFactor > _zoomFactor + ZoomFactorEpsilon)
                    AnimateScaleTransform(_imageScale, previousZoomFactor, _zoomFactor);
                RestoreProgressAfterFullResolutionRender();
            }
            else if (_zoomFactor > NativeZoomFactor + ZoomFactorEpsilon &&
                     _fullResolutionZoomSupported && _headerRead)
            {
                // The transform bridges the short time while Python renders a
                // native-resolution view from the stored raw STFT history.
                double baseScale = Math.Max(1.0, _renderedZoomFactor);
                _imageScale.ScaleX = _zoomFactor / baseScale;
                _imageScale.ScaleY = _zoomFactor / baseScale;
                RequestFullResolutionView();
            }
            else
            {
                _latestViewRequestId = Interlocked.Increment(ref _nextViewRequestId);
                bool cancelledPendingRender = _fullResolutionViewPending;
                _fullResolutionViewPending = false;
                _renderedZoomFactor = 1.0;
                _imageScale.ScaleX = _zoomFactor;
                _imageScale.ScaleY = _zoomFactor;
                if (cancelledPendingRender)
                    RestoreProgressAfterFullResolutionRender();
            }
            UpdateZoomButtonStates();
            RefreshFrequencyGuideLines();
            UpdateImagePanCursor();
        }

        private static void AnimateScaleTransform(ScaleTransform transform, double from, double to)
        {
            if (transform == null || double.IsNaN(from) || double.IsInfinity(from) ||
                double.IsNaN(to) || double.IsInfinity(to)) return;
            var easeX = new CubicEase { EasingMode = EasingMode.EaseOut };
            var easeY = new CubicEase { EasingMode = EasingMode.EaseOut };
            var animationX = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(UiMotion.MediumMs))
            {
                EasingFunction = easeX,
                FillBehavior = FillBehavior.Stop
            };
            var animationY = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(UiMotion.MediumMs))
            {
                EasingFunction = easeY,
                FillBehavior = FillBehavior.Stop
            };
            transform.ScaleX = to;
            transform.ScaleY = to;
            transform.BeginAnimation(ScaleTransform.ScaleXProperty, animationX);
            transform.BeginAnimation(ScaleTransform.ScaleYProperty, animationY);
        }

        private void UpdateZoomButtonStates()
        {
            bool canZoom = CanInteractWithZoom() && _bitmap != null;
            if (_zoomOutButton != null)
            {
                _zoomOutButton.IsEnabled = canZoom &&
                    PreviewZoom.CanZoomOut(_fitToWindow, _zoomFactor, _fitZoomFactor);
            }
            if (_zoomInButton != null)
                _zoomInButton.IsEnabled = canZoom && PreviewZoom.CanZoomIn(_zoomFactor);
            if (_zoomLabel != null)
                _zoomLabel.Text = canZoom
                    ? PreviewWindowToolbar.FormatZoomLabel(_fitText, _fitToWindow, _zoomFactor)
                    : string.Empty;
        }

        private void ShowBaseBitmap()
        {
            if (_backgroundWidth <= 0 || _backgroundHeight <= 0 || _bitmap == null) return;
            _guidePlotX = _baseGuidePlotX;
            _guidePlotY = _baseGuidePlotY;
            _guidePlotWidth = _baseGuidePlotWidth;
            _guidePlotHeight = _baseGuidePlotHeight;
            _image.Source = _bitmap;
            SetImageHostSize(_backgroundWidth, _backgroundHeight);
            _imageScale.ScaleX = _zoomFactor;
            _imageScale.ScaleY = _zoomFactor;
            _renderedZoomFactor = 1.0;
            RefreshFrequencyGuideLines();
            UpdatePreviewToolbarStates();
        }

        private void RequestFullResolutionView()
        {
            if (_closing || _fitToWindow || !_fullResolutionZoomSupported || !_headerRead ||
                _zoomFactor <= NativeZoomFactor + ZoomFactorEpsilon)
                return;

            Process process;
            lock (_processLock) process = _process;
            if (process == null) return;

            int requestId = Interlocked.Increment(ref _nextViewRequestId);
            string command = string.Format(CultureInfo.InvariantCulture,
                "VIEW={0},{1:0.###}\n", requestId, _zoomFactor);
            byte[] bytes = Encoding.ASCII.GetBytes(command);
            _latestViewRequestId = requestId;
            _fullResolutionViewPending = true;
            BeginFullResolutionRender(_zoomFactor);
            UpdatePreviewToolbarStates();
            try
            {
                if (process.HasExited)
                {
                    _fullResolutionViewPending = false;
                    RestoreProgressAfterFullResolutionRender();
                    UpdatePreviewToolbarStates();
                    return;
                }
                Stream input = process.StandardInput.BaseStream;
                input.Write(bytes, 0, bytes.Length);
                input.Flush();
            }
            catch (IOException)
            {
                _fullResolutionViewPending = false;
                RestoreProgressAfterFullResolutionRender();
                UpdatePreviewToolbarStates();
            }
            catch (ObjectDisposedException)
            {
                _fullResolutionViewPending = false;
                RestoreProgressAfterFullResolutionRender();
                UpdatePreviewToolbarStates();
            }
            catch (InvalidOperationException)
            {
                _fullResolutionViewPending = false;
                RestoreProgressAfterFullResolutionRender();
                UpdatePreviewToolbarStates();
            }
        }

        private BitmapSource CreatePreviewExportBitmap(BitmapSource source)
        {
            if (source == null) throw new ArgumentNullException("source");
            int width = source.PixelWidth;
            int height = source.PixelHeight;
            var visual = new DrawingVisual();
            using (DrawingContext dc = visual.RenderOpen())
            {
                dc.DrawImage(source, new Rect(0, 0, width, height));
                if (_guideLinesVisible)
                    DrawFrequencyGuidesForExport(dc, width, height);
                if (_averageModeEnabled || _guideLinesVisible)
                    DrawPreviewExportBadges(dc, width, height, _renderedZoomFactor);
            }

            var result = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            result.Render(visual);
            result.Freeze();
            return result;
        }

        private void DrawFrequencyGuidesForExport(DrawingContext dc, int width, int height)
        {
            if (_sampleRate <= 0 || _guidePlotWidth <= 0 || _guidePlotHeight <= 0) return;
            double nyquist = _sampleRate / 2.0;
            var frequencies = FrequencyGuideRules.GetFrequencies(nyquist);

            double sx = _imageHost.Width / Math.Max(1.0, width);
            double sy = _imageHost.Height / Math.Max(1.0, height);
            double left = _guidePlotX * sx;
            double right = (_guidePlotX + _guidePlotWidth) * sx;
            double top = _guidePlotY * sy;
            double plotHeight = _guidePlotHeight * sy;
            // Keep exported guide styling proportional to the actual bitmap scale,
            // matching the Average / Frequency Guides badges in the same PNG.
            double rasterScale = Math.Max(1.0, Math.Min(4.0, _renderedZoomFactor));
            double guideThickness = FrequencyGuideRules.StrokeThickness * rasterScale;
            var guidePen = new Pen(new SolidColorBrush(FrequencyGuideRules.StrokeColor), guideThickness)
            {
                // Fixed multipliers make the dash period scale with guideThickness.
                DashStyle = new DashStyle(FrequencyGuideRules.CreateDashArray(FrequencyGuideRules.StrokeThickness), 0),
                DashCap = PenLineCap.Flat,
                StartLineCap = PenLineCap.Flat,
                EndLineCap = PenLineCap.Flat
            };
            guidePen.Freeze();

            foreach (double frequency in frequencies)
            {
                if (frequency <= 0.0 || frequency >= nyquist) continue;
                double y = top + plotHeight * (1.0 - frequency / nyquist);
                if (y <= top || y >= top + plotHeight) continue;
                // Preserve the continuous frequency-derived coordinate and single-stroke pen.
                dc.DrawLine(guidePen, new Point(left, y), new Point(right, y));
            }
        }

        private void DrawPreviewExportBadges(DrawingContext dc, int width, int height, double renderScale)
        {
            var labels = new List<string>();
            if (_averageModeEnabled)
                labels.Add("AVERAGE");
            if (_guideLinesVisible)
                labels.Add("FREQUENCY GUIDES");
            if (labels.Count == 0) return;

            var typeface = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal,
                FontWeights.Bold, FontStretches.Normal);
            // Full-resolution preview bitmaps are rendered at the requested native
            // zoom scale (up to 4x). Badge geometry must follow that same raster
            // scale, otherwise the labels become tiny relative to a 2x/4x PNG.
            double badgeScale = Math.Max(1.0, Math.Min(4.0, renderScale));
            double fontSize = 15.0 * badgeScale;
            double padX = 10.0 * badgeScale;
            double padY = 5.0 * badgeScale;
            double gap = 6.0 * badgeScale;
            double edgeMargin = 12.0 * badgeScale;
            double topMargin = 10.0 * badgeScale;
            double minimumLeft = 8.0 * badgeScale;
            double cornerRadius = 4.0 * badgeScale;
            double outlineThickness = 1.0 * badgeScale;
            var measured = new List<FormattedText>();
            var boxWidths = new List<double>();
            double totalWidth = 0.0;
            double boxHeight = 0.0;
            foreach (string label in labels)
            {
                var text = new FormattedText(label, CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight, typeface, fontSize, Brushes.White, 1.0);
                double boxWidth = text.WidthIncludingTrailingWhitespace + padX * 2.0;
                measured.Add(text);
                boxWidths.Add(boxWidth);
                totalWidth += boxWidth;
                boxHeight = Math.Max(boxHeight, text.Height + padY * 2.0);
            }
            totalWidth += gap * Math.Max(0, measured.Count - 1);
            double x = Math.Max(minimumLeft, width - totalWidth - edgeMargin);
            double y = topMargin;
            for (int i = 0; i < measured.Count; i++)
            {
                FormattedText text = measured[i];
                double boxWidth = boxWidths[i];
                var rect = new Rect(x, y, boxWidth, boxHeight);
                dc.DrawRoundedRectangle(
                    new SolidColorBrush(Color.FromArgb(224, 16, 19, 25)),
                    new Pen(new SolidColorBrush(Color.FromArgb(205, 220, 228, 238)), outlineThickness),
                    rect, cornerRadius, cornerRadius);
                dc.DrawText(text, new Point(x + padX, y + padY));
                x += boxWidth + gap;
            }
        }

        private void SaveCurrentImageAsPng()
        {
            if (_fullResolutionViewPending)
            {
                SetStatus(T("Please wait for the high-resolution render to finish before saving."));
                return;
            }

            if (_pngSaveInProgress)
            {
                SetStatus(T("A PNG is already being saved."));
                return;
            }

            var sourceBitmap = _image.Source as BitmapSource;
            if (sourceBitmap == null) return;

            var dialog = new SaveFileDialog
            {
                Title = _savePngText,
                Filter = _pngImageText + " (*.png)|*.png",
                DefaultExt = ".png",
                AddExtension = true,
                OverwritePrompt = true,
                FileName = Path.GetFileNameWithoutExtension(_sourcePath) + ".png"
            };
            if (dialog.ShowDialog(this) != true) return;

            // Encode with the same Python encoder as the normal export (AW.exe
            // --encode-png) so both give the same, much smaller PNG. WPF's own
            // PngBitmapEncoder is only a fallback: it has no compression settings
            // and writes files about twice the size.
            BitmapSource exportBitmap;
            int width;
            int height;
            byte[] pixels;
            try
            {
                // Save the visible analysis mode, not only the underlying bitmap:
                // Average and enabled frequency guides are baked into the PNG.
                exportBitmap = CreatePreviewExportBitmap(sourceBitmap);
                width = exportBitmap.PixelWidth;
                height = exportBitmap.PixelHeight;
                BitmapSource bgra = exportBitmap.Format == PixelFormats.Bgra32
                    ? exportBitmap
                    : (BitmapSource)new FormatConvertedBitmap(exportBitmap, PixelFormats.Bgra32, null, 0);
                pixels = new byte[checked(width * height * 4)];
                bgra.CopyPixels(pixels, width * 4, 0);
            }
            catch (Exception ex)
            {
                ShowWarning?.Invoke(this, _savePngFailedText + "\n\n" + ex.Message, Title);
                return;
            }

            string destination = dialog.FileName;
            string exePath = _exePath;
            bool optimizePngForSave = false;
            try { optimizePngForSave = PngOptimizationEnabled != null && PngOptimizationEnabled(); } catch { }
            _pngSaveInProgress = true;
            SetStatus(string.Format(CultureInfo.CurrentCulture, T("Saving PNG: {0}…"), Path.GetFileName(destination)));
            UpdatePreviewToolbarStates();
            int saveSessionId = Volatile.Read(ref _sessionGeneration);

            Task.Run(() =>
            {
                string error;
                bool ok = TryEncodePngWithBackend(exePath, pixels, width, height, destination, optimizePngForSave, out error);
                DispatchUi(() =>
                {
                    _pngSaveInProgress = false;
                    UpdatePreviewToolbarStates();
                    if (ok)
                    {
                        SetStatus(string.Format(CultureInfo.CurrentCulture, T("Saved PNG: {0}"), Path.GetFileName(destination)));
                        return;
                    }
                    // Fall back to the built-in WPF encoder rather than lose the save.
                    try
                    {
                        using (var file = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None))
                        {
                            var encoder = new PngBitmapEncoder();
                            encoder.Frames.Add(BitmapFrame.Create(exportBitmap));
                            encoder.Save(file);
                        }
                        SetStatus(string.Format(CultureInfo.CurrentCulture, T("Saved PNG: {0}"), Path.GetFileName(destination)));
                    }
                    catch (Exception ex)
                    {
                        ShowWarning?.Invoke(this, _savePngFailedText + "\n\n" + ex.Message
                            + (string.IsNullOrEmpty(error) ? "" : "\n\n" + error), Title);
                    }
                }, saveSessionId);
            });
        }

        private bool TryEncodePngWithBackend(string exePath, byte[] bgraPixels,
            int width, int height, string destination, bool optimizePng, out string error)
        {
            return PngEncodingBackend.TryEncode(exePath, bgraPixels, width, height,
                destination, optimizePng, _tempDirectoryOverride, out error);
        }

        private void ChangeZoom(double multiplier)
        {
            if (double.IsNaN(multiplier) || double.IsInfinity(multiplier) || multiplier <= 0)
                return;

            if (multiplier > 1.0)
            {
                if (!PreviewZoom.CanZoomIn(_zoomFactor)) return;
                SetZoom(PreviewZoom.NextZoomIn(_zoomFactor, multiplier), false);
                return;
            }

            bool toFit;
            double target;
            if (!PreviewZoom.NextZoomOut(_fitToWindow, _zoomFactor, _fitZoomFactor, multiplier,
                                         out toFit, out target))
                return;
            if (toFit) SetZoom(_fitZoomFactor, true, true);
            else SetZoom(target, false);
        }

        private void FitImageToWindow()
        {
            if (_imageScroll == null || _backgroundWidth <= 0 || _backgroundHeight <= 0) return;
            if (_imageScroll.ViewportWidth <= 0 || _imageScroll.ViewportHeight <= 0) return;
            double factor = PreviewZoom.FitFactor(_imageScroll.ViewportWidth, _imageScroll.ViewportHeight,
                                                  _backgroundWidth, _backgroundHeight);
            SetZoom(factor, true);
        }

        public void Start(string exePath, string arguments)
        {
            _exePath = exePath;
            _baseArguments = arguments;
            int sessionId = Interlocked.Increment(ref _sessionGeneration);
            StartProcess(sessionId);
        }

        // Replace the one-file preview in this same window. A generation token
        // prevents callbacks from the stopped process from touching the new session.
        public void StartSession(string sourcePath, string exePath, string arguments, string tempDirectoryOverride)
        {
            if (_closing || !IsVisible || string.IsNullOrWhiteSpace(sourcePath)) return;

            int sessionId = Interlocked.Increment(ref _sessionGeneration);
            Process previous;
            lock (_processLock)
            {
                previous = _process;
                _process = null;
            }
            if (previous != null)
            {
                try { previous.StandardInput.Close(); } catch { }
                try { previous.StandardOutput.BaseStream.Dispose(); } catch { }
                MainWindow.StopPreviewProcess(previous);
            }

            _sourcePath = sourcePath;
            Title = _windowTitle + " - " + Path.GetFileName(sourcePath);
            _exePath = exePath;
            _baseArguments = arguments;
            _tempDirectoryOverride = tempDirectoryOverride ?? "";
            ResetSessionVisuals();
            StartProcess(sessionId);
        }

        // Clear in place: stop the AW process and drop the image, but keep this same window
        // (position, size, maximized/normal state) as the empty shell.
        public void ResetToEmpty()
        {
            if (_closing || !IsVisible) return;

            Interlocked.Increment(ref _sessionGeneration);
            Process previous;
            lock (_processLock)
            {
                previous = _process;
                _process = null;
            }
            if (previous != null)
            {
                try { previous.StandardInput.Close(); } catch { }
                try { previous.StandardOutput.BaseStream.Dispose(); } catch { }
                MainWindow.StopPreviewProcess(previous);
            }

            _sourcePath = null;
            Title = _windowTitle;
            ResetSessionVisuals();
            _preparationProgress.IsIndeterminate = false;
            _preparationProgress.Visibility = Visibility.Collapsed;
            _status.Text = _previewClearedText ?? string.Empty;
            _status.Visibility = string.IsNullOrWhiteSpace(_previewClearedText) ? Visibility.Collapsed : Visibility.Visible;
            if (_dropTarget != null) _dropTarget.SetEmptyStateVisible(true);
            UpdatePreviewToolbarStates();
        }

        private void ResetSessionVisuals()
        {
            _gotDone = false;
            _gotError = false;
            _pngSaveInProgress = false;
            _lastStderr = "";
            _headerRead = false;
            _protocolVersion = 2;
            _codecName = "";
            _streamBitrateKbps = _fileBitrateKbps = null;
            _bitrateBasis = "file";
            UpdateBitrateStatus();
            _backgroundWidth = _backgroundHeight = _sampleRate = 0;
            _plotX = _plotY = _plotWidth = _plotHeight = 0;
            _guidePlotX = _guidePlotY = _guidePlotWidth = _guidePlotHeight = 0;
            _baseGuidePlotX = _baseGuidePlotY = _baseGuidePlotWidth = _baseGuidePlotHeight = 0;
            _palette = null;
            _bitmap = null;
            _image.Source = null;
            _image.Width = double.NaN;
            _image.Height = double.NaN;
            _imageHost.Width = double.NaN;
            _imageHost.Height = double.NaN;
            _guideOverlay.Width = double.NaN;
            _guideOverlay.Height = double.NaN;
            _guideOverlay.Children.Clear();
            _lastFrameSequence = -1;
            _finalFrameSequence = -1;
            _finalFrameReceived = false;
            _edgeReceived = false;
            _fullResolutionZoomSupported = false;
            _averageModeEnabled = StartAverage;
            _averageUpdatePending = false;
            _fullResolutionViewPending = false;
            _zoomUnavailable = false;
            _lastAnalysisProgress = 0;
            _renderedZoomFactor = 1.0;
            _latestViewRequestId = Interlocked.Increment(ref _nextViewRequestId);
            _fitToWindow = true;
            _zoomFactor = 1.0;
            _fitZoomFactor = 1.0;
            _imageScale.ScaleX = 1.0;
            _imageScale.ScaleY = 1.0;
            _imageScroll.ScrollToHorizontalOffset(0);
            _imageScroll.ScrollToVerticalOffset(0);
            _preparationProgress.Value = 0;
            _preparationProgress.IsIndeterminate = true;
            _preparationProgress.Visibility = Visibility.Visible;
            _status.Visibility = Visibility.Collapsed;
            _zoomLabel.Visibility = Visibility.Collapsed;
            if (_dropTarget != null) _dropTarget.SetEmptyStateVisible(false);
            SetFrequencyGuideLinesVisible(StartGuides);
            UpdateAverageModeControls();
            UpdatePreviewToolbarStates();
        }

        private void StartProcess(int sessionId)
        {
            try
            {
                _gotDone = false;
                _gotError = false;
                _headerRead = false;
                _protocolVersion = 2;
                _codecName = "";
                _streamBitrateKbps = _fileBitrateKbps = null;
                _bitrateBasis = "file";
                UpdateBitrateStatus();
                    _backgroundWidth = 0;
                _backgroundHeight = 0;
                _sampleRate = 0;
                SetFrequencyGuideLinesVisible(StartGuides);
                _guideOverlay.Children.Clear();
                _plotX = _plotY = _plotWidth = _plotHeight = 0;
                _guidePlotX = _guidePlotY = _guidePlotWidth = _guidePlotHeight = 0;
                _baseGuidePlotX = _baseGuidePlotY = _baseGuidePlotWidth = _baseGuidePlotHeight = 0;
                _palette = null;
                _bitmap = null;
                _lastFrameSequence = -1;
                _finalFrameSequence = -1;
                _finalFrameReceived = false;
                _edgeReceived = false;
                _fullResolutionZoomSupported = false;
                _sessionStartedAverage = StartAverage;
                _averageModeEnabled = _sessionStartedAverage;
                _averageUpdatePending = false;
                UpdateAverageModeControls();
                _fullResolutionViewPending = false;
                _zoomUnavailable = false;
                _lastAnalysisProgress = 0;
                _renderedZoomFactor = 1.0;
                _latestViewRequestId = -1;
                ShowPreviewProgress(true, 0);

                string startArguments = BuildStartArguments();
                var psi = new ProcessStartInfo
                {
                    FileName = _exePath,
                    Arguments = startArguments,
                    WorkingDirectory = Path.GetDirectoryName(_exePath),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardErrorEncoding = Encoding.UTF8
                };
                MainWindow.ApplyTempDirectoryEnvironment(psi, _tempDirectoryOverride);

                // An idle helper (AwWarmPool) already has Matplotlib loaded and gets the same argument
                // string a cold start would; stderr/stdout/stdin are attached below exactly as before.
                Process warmProcess;
                bool warmStarted = AwWarmPool.TryStartSession(AwWarmKind.Full, _exePath,
                    _tempDirectoryOverride, startArguments, out warmProcess);
                var process = warmStarted ? warmProcess : new Process { StartInfo = psi };
                process.ErrorDataReceived += (s, e) =>
                {
                    if (e.Data == null || string.IsNullOrWhiteSpace(e.Data)) return;
                    if (sessionId != Volatile.Read(ref _sessionGeneration)) return;
                    const string takRequiredMarker = "AW_TAK_REQUIRED|";
                    if (e.Data.StartsWith(takRequiredMarker, StringComparison.Ordinal))
                    {
                        if (_takcRequiredCallback != null)
                            _takcRequiredCallback(e.Data.Substring(takRequiredMarker.Length).Trim());
                        return;
                    }
                    lock (_processLock)
                        _lastStderr = e.Data.Length > 1500 ? e.Data.Substring(0, 1500) : e.Data;
                };

                if (!warmStarted && !process.Start())
                    throw new InvalidOperationException("Process.Start returned false.");

                lock (_processLock) _process = process;
                _lastStderr = "";
                process.BeginErrorReadLine();
                Task.Run(() => ReadProtocol(process, sessionId));
            }
            catch (Exception ex)
            {
                Process process;
                lock (_processLock)
                {
                    process = _process;
                    _process = null;
                }
                if (process != null)
                {
                    MainWindow.StopPreviewProcess(process);
                    try { process.Dispose(); } catch { }
                }
                if (sessionId == Volatile.Read(ref _sessionGeneration))
                    SetFailure(ex.Message);
            }
        }

        public void SetFailure(string message)
        {
            SetStatus(_failedText + " " + (message ?? ""));
        }

        private void PreviewWindow_Closing(object sender, CancelEventArgs e)
        {
            _closing = true;
            ReleaseImagePanHandlers();
            Process process;
            lock (_processLock) process = _process;
            if (process == null) return;

            // Closing stdin releases Python's control reader and lets it remove
            // the temporary STFT cache. Closing stdout unblocks a pending write.
            try { process.StandardInput.Close(); }
            catch { }
            try { process.StandardOutput.BaseStream.Dispose(); }
            catch { }
            MainWindow.StopPreviewProcess(process);
        }

        private void ReadProtocol(Process process, int sessionId)
        {
            try
            {
                Stream stream = process.StandardOutput.BaseStream;
                byte[] envelope = new byte[ProtocolHeaderSize];
                while (!_closing && sessionId == Volatile.Read(ref _sessionGeneration))
                {
                    if (!ReadExactly(stream, envelope, 0, envelope.Length, true)) break;
                    if (envelope[0] != (byte)'A' || envelope[1] != (byte)'W' ||
                        envelope[2] != (byte)'S' || envelope[3] != (byte)'P')
                        throw new InvalidDataException("Invalid AWSP message magic.");
                    if (envelope[4] != 2 && envelope[4] != 3 && envelope[4] != 4 && envelope[4] != 5 && envelope[4] != 6)
                        throw new InvalidDataException("Unsupported AWSP protocol version: " + envelope[4] + ".");
                    if (envelope[6] != 0 || envelope[7] != 0)
                        throw new InvalidDataException("AWSP reserved header bits must be zero.");

                    if (_headerRead && envelope[4] != _protocolVersion)
                        throw new InvalidDataException("AWSP message envelope version does not match HEADER protocol_version.");

                    byte type = envelope[5];
                    uint payloadLength = ReadUInt32(envelope, 8);
                    if (payloadLength > MaxPayloadBytes)
                        throw new InvalidDataException("AWSP message is too large.");
                    byte[] payload = new byte[(int)payloadLength];
                    if (payload.Length > 0 && !ReadExactly(stream, payload, 0, payload.Length, false))
                        throw new EndOfStreamException("AWSP message ended before its payload was complete.");

                    if (!_headerRead && type == 1)
                    {
                        int declaredVersion;
                        string headerJson = Encoding.UTF8.GetString(payload);
                        if (!TryGetJsonInt(headerJson, "protocol_version", out declaredVersion) ||
                            declaredVersion != envelope[4])
                            throw new InvalidDataException("AWSP HEADER protocol_version does not match its message envelope.");
                    }

                    if (sessionId != Volatile.Read(ref _sessionGeneration)) break;
                    ProcessMessage(type, payload, sessionId);
                    if (type == 6) break;
                }

                if (!process.WaitForExit(5000))
                    MainWindow.StopPreviewProcess(process);
                if (process.HasExited) process.WaitForExit();
                if (!_closing && sessionId == Volatile.Read(ref _sessionGeneration) && !_gotDone && !_gotError)
                {
                    string detail;
                    lock (_processLock) detail = _lastStderr;
                    if (string.IsNullOrWhiteSpace(detail))
                        detail = "The preview stream ended before DONE.";
                    SetFailure(detail, sessionId);
                }
                else if (!_closing && sessionId == Volatile.Read(ref _sessionGeneration) && !_gotError && process.HasExited && process.ExitCode != 0)
                {
                    string detail;
                    lock (_processLock) detail = _lastStderr;
                    SetFailure(string.IsNullOrWhiteSpace(detail)
                        ? "AW.exe exited with code " + process.ExitCode + "."
                        : detail, sessionId);
                }
            }
            catch (Exception ex)
            {
                if (!_closing && sessionId == Volatile.Read(ref _sessionGeneration))
                {
                    string detail;
                    lock (_processLock) detail = _lastStderr;
                    SetFailure(string.IsNullOrWhiteSpace(detail) ? ex.Message : detail, sessionId);
                    MainWindow.StopPreviewProcess(process);
                }
            }
            finally
            {
                try
                {
                    if (!process.HasExited && !process.WaitForExit(1500))
                        MainWindow.StopPreviewProcess(process);
                    if (!process.HasExited) MainWindow.StopPreviewProcess(process);
                    if (process.HasExited) process.WaitForExit();
                }
                catch { }
                lock (_processLock)
                {
                    if (ReferenceEquals(_process, process))
                        _process = null;
                }
                try { process.Dispose(); }
                catch { }
            }
        }

        private void ProcessMessage(byte type, byte[] payload, int sessionId)
        {
            if (_closing || sessionId != Volatile.Read(ref _sessionGeneration)) return;
            switch (type)
            {
                case 1:
                    ReadHeader(payload);
                    break;
                case 2:
                    if (!_headerRead)
                        throw new InvalidDataException("PALETTE arrived before HEADER.");
                    if (payload.Length != 1024)
                        throw new InvalidDataException("PALETTE must contain exactly 1024 bytes.");
                    _palette = payload;
                    break;
                case 3:
                    ReadBackground(payload, sessionId);
                    break;
                case 4:
                    ReadFrame(payload, sessionId);
                    break;
                case 5:
                    if (payload.Length != 0)
                        throw new InvalidDataException("DONE payload must be empty.");
                    if (!_finalFrameReceived || !_edgeReceived)
                        throw new InvalidDataException("DONE arrived before the final FRAME and FRAME_EDGE.");
                    _gotDone = true;
                    DispatchUi(() =>
                    {
                        RefreshFrequencyGuideLines();
                        if (_fullResolutionViewPending) return;
                        ShowPreviewStatus(_zoomUnavailable ? _zoomUnavailableText : _finishedText);
                        UpdatePreviewToolbarStates();
                    }, sessionId);
                    break;
                case 6:
                    _gotError = true;
                    SetFailure(Encoding.UTF8.GetString(payload), sessionId);
                    break;
                case 7:
                    ReadFrameEdge(payload, sessionId);
                    break;
                case 10:
                    ReadFullResolutionView(payload, sessionId);
                    break;
                case 11:
                    ReadFullResolutionViewStarted(payload, sessionId);
                    break;
                case 12:
                    ReadFullResolutionZoomUnavailable(payload, sessionId);
                    break;
                case 13:
                    ReadFrameReplacement(payload, sessionId);
                    break;
                default:
                    throw new InvalidDataException("Unknown AWSP message type: " + type + ".");
            }
        }

        private void ReadHeader(byte[] payload)
        {
            string json = Encoding.UTF8.GetString(payload);
            int protocolVersion, sampleRate, bw, bh, edgeThickness;
            string paletteFormat, frameFormat, edgeFormat;
            bool fullResolutionZoom;
            if (!TryGetJsonInt(json, "protocol_version", out protocolVersion) ||
                (protocolVersion != 2 && protocolVersion != 3 && protocolVersion != 4 && protocolVersion != 5 && protocolVersion != 6) ||
                !TryGetJsonInt(json, "sample_rate", out sampleRate) || sampleRate <= 0 ||
                !TryGetJsonString(json, "palette_format", out paletteFormat) || paletteFormat != "BGRA32" ||
                !TryGetJsonString(json, "frame_format", out frameFormat) || frameFormat != "Indexed8" ||
                !TryGetJsonString(json, "frame_edge_format", out edgeFormat) || edgeFormat != "BGRA32" ||
                !TryGetJsonInt(json, "frame_edge_thickness_px", out edgeThickness) || edgeThickness != 1 ||
                !TryGetJsonBool(json, "full_resolution_zoom", out fullResolutionZoom) ||
                !TryGetJsonInt(json, "background_width", out bw) ||
                !TryGetJsonInt(json, "background_height", out bh))
                throw new InvalidDataException("HEADER has no valid background dimensions.");

            // v6 adds measured bitrate metadata. Older previews remain valid and
            // simply leave the rate panel blank.
            string codecName = "";
            string bitrateBasis = "file";
            double streamRateRaw = -1.0;
            double fileRateRaw = -1.0;
            if (protocolVersion >= 6)
            {
                if (!TryGetJsonString(json, "codec_name", out codecName) ||
                    !TryGetJsonString(json, "bitrate_basis", out bitrateBasis) ||
                    !TryGetJsonDouble(json, "stream_bitrate_kbps", out streamRateRaw) ||
                    !TryGetJsonDouble(json, "file_bitrate_kbps", out fileRateRaw) ||
                    (bitrateBasis != "stream" && bitrateBasis != "packets" && bitrateBasis != "pcm" && bitrateBasis != "file") ||
                    streamRateRaw < -1.0 || streamRateRaw > 10000000.0 ||
                    fileRateRaw < -1.0 || fileRateRaw > 10000000.0)
                    throw new InvalidDataException("HEADER contains invalid bitrate metadata.");
            }

            Match rect = Regex.Match(json, "\\\"plot_rect\\\"\\s*:\\s*\\{([^}]*)\\}");
            if (!rect.Success ||
                !TryGetJsonInt(rect.Groups[1].Value, "x", out _plotX) ||
                !TryGetJsonInt(rect.Groups[1].Value, "y", out _plotY) ||
                !TryGetJsonInt(rect.Groups[1].Value, "width", out _plotWidth) ||
                !TryGetJsonInt(rect.Groups[1].Value, "height", out _plotHeight))
                throw new InvalidDataException("HEADER has no valid plot_rect.");

            Match guideRect = Regex.Match(json, "\\\"guide_rect\\\"\\s*:\\s*\\{([^}]*)\\}");
            if (!guideRect.Success ||
                !TryGetJsonDouble(guideRect.Groups[1].Value, "x", out _baseGuidePlotX) ||
                !TryGetJsonDouble(guideRect.Groups[1].Value, "y", out _baseGuidePlotY) ||
                !TryGetJsonDouble(guideRect.Groups[1].Value, "width", out _baseGuidePlotWidth) ||
                !TryGetJsonDouble(guideRect.Groups[1].Value, "height", out _baseGuidePlotHeight))
                throw new InvalidDataException("HEADER has no valid guide_rect.");

            if (bw <= 0 || bh <= 0 || bw > 20000 || bh > 20000 ||
                _plotX < 1 || _plotY < 1 || _plotWidth <= 0 || _plotHeight <= 0 ||
                _plotX + _plotWidth >= bw || _plotY + _plotHeight >= bh ||
                !IsValidGuideRect(_baseGuidePlotX, _baseGuidePlotY, _baseGuidePlotWidth,
                                  _baseGuidePlotHeight, bw, bh))
                throw new InvalidDataException("HEADER contains invalid bitmap or plot dimensions.");

            bool edgeRequired;
            if (!TryGetJsonBool(json, "frame_edge_required", out edgeRequired) || !edgeRequired)
                throw new InvalidDataException("This receiver requires FRAME_EDGE support.");

            _guidePlotX = _baseGuidePlotX;
            _guidePlotY = _baseGuidePlotY;
            _guidePlotWidth = _baseGuidePlotWidth;
            _guidePlotHeight = _baseGuidePlotHeight;
            _protocolVersion = protocolVersion;
            _sampleRate = sampleRate;
            _codecName = codecName;
            _bitrateBasis = bitrateBasis;
            _streamBitrateKbps = streamRateRaw > 0.0 ? (double?)streamRateRaw : null;
            _fileBitrateKbps = fileRateRaw > 0.0 ? (double?)fileRateRaw : null;
            _backgroundWidth = bw;
            _backgroundHeight = bh;
            _fullResolutionZoomSupported = fullResolutionZoom;
            _headerRead = true;
            DispatchUi(UpdateBitrateStatus, Volatile.Read(ref _sessionGeneration));
        }

        private void UpdateBitrateStatus()
        {
            if (_bitrateStatusText == null) return;
            var parts = new List<string>();
            if (_streamBitrateKbps.HasValue)
            {
                bool isPcm = _bitrateBasis == "pcm" || (_codecName ?? "").StartsWith("pcm_", StringComparison.OrdinalIgnoreCase);
                string label = isPcm ? "PCM" : "Stream avg";
                parts.Add(label + " " + _streamBitrateKbps.Value.ToString("0.#", CultureInfo.InvariantCulture) + " kbps");
            }
            else if (_fileBitrateKbps.HasValue)
            {
                parts.Add("File avg " + _fileBitrateKbps.Value.ToString("0.#", CultureInfo.InvariantCulture) + " kbps");
            }
            _bitrateStatusText.Text = string.Join("  ·  ", parts);
            string bitrateTooltip = BuildBitrateTooltip();
            // An empty tooltip string is shown by WPF as a small empty frame; disable it instead.
            _bitrateStatusText.ToolTip = string.IsNullOrWhiteSpace(bitrateTooltip) ? null : bitrateTooltip;
            _bitrateStatusText.Foreground = Theme.Brush("TextDim");
        }

        private string BuildBitrateTooltip()
        {
            var lines = new List<string>();
            if (!string.IsNullOrWhiteSpace(_codecName)) lines.Add("Codec: " + _codecName);
            if (_streamBitrateKbps.HasValue)
            {
                bool isPcm = _bitrateBasis == "pcm" || (_codecName ?? "").StartsWith("pcm_", StringComparison.OrdinalIgnoreCase);
                string rateDescription = isPcm
                    ? "Calculated PCM data rate: "
                    : (_bitrateBasis == "packets"
                        ? "Audio-stream average calculated from packet sizes: "
                        : "Measured audio-stream average: ");
                lines.Add(rateDescription + _streamBitrateKbps.Value.ToString("0.0", CultureInfo.InvariantCulture) + " kbps");
            }
            if (_fileBitrateKbps.HasValue)
                lines.Add("Whole-file average (includes container metadata): " +
                    _fileBitrateKbps.Value.ToString("0.0", CultureInfo.InvariantCulture) + " kbps");
            return string.Join(Environment.NewLine, lines);
        }

        private void ReadBackground(byte[] payload, int sessionId)
        {
            if (!_headerRead || _backgroundWidth <= 0 || _backgroundHeight <= 0 || _palette == null)
                throw new InvalidDataException("BACKGROUND arrived before HEADER or PALETTE.");
            long expected = 8L + (long)_backgroundWidth * _backgroundHeight * 4L;
            if (expected != payload.Length)
                throw new InvalidDataException("BACKGROUND size does not match its dimensions.");

            byte[] pixels = new byte[payload.Length - 8];
            Buffer.BlockCopy(payload, 8, pixels, 0, pixels.Length);
            DispatchUi(() =>
            {
                var bitmap = new WriteableBitmap(_backgroundWidth, _backgroundHeight,
                    96, 96, PixelFormats.Bgra32, null);
                bitmap.WritePixels(new Int32Rect(0, 0, _backgroundWidth, _backgroundHeight),
                    pixels, _backgroundWidth * 4, 0);
                _bitmap = bitmap;
                _image.Source = bitmap;
                if (_dropTarget != null) _dropTarget.SetEmptyStateVisible(false);
                SetImageHostSize(_backgroundWidth, _backgroundHeight);
                RefreshFrequencyGuideLines();
                UpdatePreviewToolbarStates();
                if (_fitToWindow) FitImageToWindow();
                else if (_zoomFactor > 1.001 && _fullResolutionZoomSupported)
                    RequestFullResolutionView();
            }, sessionId);
        }

        private void ReadFrame(byte[] payload, int sessionId)
        {
            if (_palette == null || _bitmap == null || _finalFrameReceived)
                throw new InvalidDataException("FRAME arrived before PALETTE/BACKGROUND or after the final FRAME.");
            if (payload.Length < 12)
                throw new InvalidDataException("FRAME payload is shorter than its prefix.");

            uint sequence = ReadUInt32(payload, 0);
            byte progress = payload[4];
            byte flags = payload[5];
            ushort reserved = ReadUInt16(payload, 6);
            uint filled = ReadUInt32(payload, 8);
            if (reserved != 0 || (flags & 0xFE) != 0 || filled == 0 || filled > _plotWidth || progress > 100)
                throw new InvalidDataException("FRAME prefix contains invalid values.");
            if ((int)sequence != _lastFrameSequence + 1)
                throw new InvalidDataException("FRAME sequence is not consecutive.");

            long expected = 12L + (long)_plotHeight * filled;
            if (expected != payload.Length)
                throw new InvalidDataException("FRAME data length does not match the plot dimensions.");

            int pixelCount = checked(_plotHeight * (int)filled);
            byte[] bgra = new byte[checked(pixelCount * 4)];
            int sourceOffset = 12;
            for (int i = 0, dst = 0; i < pixelCount; i++, dst += 4)
            {
                int paletteOffset = payload[sourceOffset + i] * 4;
                bgra[dst] = _palette[paletteOffset];
                bgra[dst + 1] = _palette[paletteOffset + 1];
                bgra[dst + 2] = _palette[paletteOffset + 2];
                bgra[dst + 3] = _palette[paletteOffset + 3];
            }

            int width = (int)filled;
            _lastAnalysisProgress = progress;
            DispatchUi(() =>
            {
                _bitmap.WritePixels(new Int32Rect(_plotX, _plotY, width, _plotHeight),
                    bgra, width * 4, 0);
                if (!_fullResolutionViewPending)
                {
                    ShowPreviewProgress(false, progress);
                }
            }, sessionId);

            _lastFrameSequence = (int)sequence;
            if ((flags & 1) != 0)
            {
                if (progress != 100 || filled != _plotWidth)
                    throw new InvalidDataException("Final FRAME must cover the complete plot at 100%.");
                _finalFrameReceived = true;
                _finalFrameSequence = (int)sequence;
            }
        }

        private void ReadFrameReplacement(byte[] payload, int sessionId)
        {
            if (!_finalFrameReceived || !_edgeReceived || _palette == null || _bitmap == null)
                throw new InvalidDataException("FRAME_REPLACEMENT arrived before the original final frame.");
            if (payload.Length < 12)
                throw new InvalidDataException("FRAME_REPLACEMENT payload is shorter than its prefix.");

            uint sequence = ReadUInt32(payload, 0);
            byte progress = payload[4];
            byte flags = payload[5];
            ushort reserved = ReadUInt16(payload, 6);
            uint filled = ReadUInt32(payload, 8);
            if (reserved != 0 || flags != 1 || progress != 100 || filled != _plotWidth ||
                (int)sequence != _lastFrameSequence + 1)
                throw new InvalidDataException("FRAME_REPLACEMENT prefix is invalid.");

            long expected = 12L + (long)_plotHeight * filled;
            if (expected != payload.Length)
                throw new InvalidDataException("FRAME_REPLACEMENT data length does not match the plot dimensions.");

            int pixelCount = checked(_plotHeight * (int)filled);
            byte[] bgra = new byte[checked(pixelCount * 4)];
            int sourceOffset = 12;
            for (int i = 0, dst = 0; i < pixelCount; i++, dst += 4)
            {
                int paletteOffset = payload[sourceOffset + i] * 4;
                bgra[dst] = _palette[paletteOffset];
                bgra[dst + 1] = _palette[paletteOffset + 1];
                bgra[dst + 2] = _palette[paletteOffset + 2];
                bgra[dst + 3] = _palette[paletteOffset + 3];
            }

            DispatchUi(() =>
            {
                _bitmap.WritePixels(new Int32Rect(_plotX, _plotY, _plotWidth, _plotHeight),
                    bgra, _plotWidth * 4, 0);
                _averageUpdatePending = false;
                if (_zoomFactor <= 1.001)
                    _image.Source = _bitmap;
                if (_gotDone)
                    ShowPreviewStatus(_zoomUnavailable ? _zoomUnavailableText : _finishedText);
                else
                    ShowPreviewProgress(false, _lastAnalysisProgress);
                UpdatePreviewToolbarStates();
            }, sessionId);
            _lastFrameSequence = (int)sequence;
        }

        private void ReadFrameEdge(byte[] payload, int sessionId)
        {
            if (!_finalFrameReceived || _edgeReceived)
                throw new InvalidDataException("FRAME_EDGE must follow the final FRAME exactly once.");
            if (payload.Length < 4)
                throw new InvalidDataException("FRAME_EDGE payload is too short.");
            uint sequence = ReadUInt32(payload, 0);
            if ((int)sequence != _finalFrameSequence)
                throw new InvalidDataException("FRAME_EDGE sequence does not match the final FRAME.");

            int edgeWidth = _plotWidth + 2;
            int edgePixels = checked(edgeWidth * 2 + _plotHeight * 2);
            int expected = checked(4 + edgePixels * 4);
            if (payload.Length != expected)
                throw new InvalidDataException("FRAME_EDGE size does not match the plot dimensions.");

            int topOffset = 4;
            int bottomOffset = topOffset + edgeWidth * 4;
            int leftOffset = bottomOffset + edgeWidth * 4;
            int rightOffset = leftOffset + _plotHeight * 4;
            DispatchUi(() =>
            {
                _bitmap.WritePixels(new Int32Rect(_plotX - 1, _plotY - 1, edgeWidth, 1),
                    payload, edgeWidth * 4, topOffset);
                _bitmap.WritePixels(new Int32Rect(_plotX - 1, _plotY + _plotHeight, edgeWidth, 1),
                    payload, edgeWidth * 4, bottomOffset);
                _bitmap.WritePixels(new Int32Rect(_plotX - 1, _plotY, 1, _plotHeight),
                    payload, 4, leftOffset);
                _bitmap.WritePixels(new Int32Rect(_plotX + _plotWidth, _plotY, 1, _plotHeight),
                    payload, 4, rightOffset);
                if (_averageUpdatePending)
                {
                    _averageUpdatePending = false;
                    UpdatePreviewToolbarStates();
                }
            }, sessionId);
            _edgeReceived = true;
        }

        private void ReadFullResolutionViewStarted(byte[] payload, int sessionId)
        {
            if (!_fullResolutionZoomSupported || payload.Length != 8)
                throw new InvalidDataException("FULL_RESOLUTION_RENDER_STARTED must contain an 8-byte request prefix.");

            uint requestId = ReadUInt32(payload, 0);
            float requestedScale = BitConverter.ToSingle(payload, 4);
            if (float.IsNaN(requestedScale) || float.IsInfinity(requestedScale) ||
                requestedScale <= 1.0f || requestedScale > 4.0f)
                throw new InvalidDataException("FULL_RESOLUTION_RENDER_STARTED contains an invalid scale.");
            if ((int)requestId != _latestViewRequestId)
                return;

            DispatchUi(() =>
            {
                if (_closing || (int)requestId != _latestViewRequestId) return;
                _fullResolutionViewPending = true;
                BeginFullResolutionRender(requestedScale);
                UpdatePreviewToolbarStates();
            }, sessionId);
        }

        private void ReadFullResolutionZoomUnavailable(byte[] payload, int sessionId)
        {
            if (payload.Length > 4096)
                throw new InvalidDataException("FULL_RESOLUTION_ZOOM_UNAVAILABLE message is too large.");

            // The optional raw STFT cache can fail to create or run out of disk
            // space after preview has started.  Keep the base preview alive and
            // fall back to normal bitmap scaling instead of treating this as a
            // fatal protocol error.
            DispatchUi(() =>
            {
                if (_closing) return;
                _fullResolutionZoomSupported = false;
                _fullResolutionViewPending = false;
                _zoomUnavailable = true;
                // AW keeps the reduction the session started with (see disable_preview_zoom).
                _averageModeEnabled = _sessionStartedAverage;
                _averageUpdatePending = false;
                UpdateAverageModeControls();
                _latestViewRequestId = Interlocked.Increment(ref _nextViewRequestId);
                ShowBaseBitmap();
                if (_gotDone)
                    ShowPreviewStatus(_zoomUnavailableText);
                else
                    ShowPreviewProgress(false, _lastAnalysisProgress);
                UpdatePreviewToolbarStates();
            }, sessionId);
        }

        private void ReadFullResolutionView(byte[] payload, int sessionId)
        {
            if (!_fullResolutionZoomSupported || payload.Length < 32)
                throw new InvalidDataException("FULL_RESOLUTION_VIEW arrived without capability or a valid header.");

            uint requestId = ReadUInt32(payload, 0);
            uint width = ReadUInt32(payload, 4);
            uint height = ReadUInt32(payload, 8);
            float renderedScale = BitConverter.ToSingle(payload, 12);
            double guideX = BitConverter.ToSingle(payload, 16);
            double guideY = BitConverter.ToSingle(payload, 20);
            double guideWidth = BitConverter.ToSingle(payload, 24);
            double guideHeight = BitConverter.ToSingle(payload, 28);
            if (width == 0 || height == 0 || width > 12000 || height > 12000 ||
                float.IsNaN(renderedScale) || float.IsInfinity(renderedScale) ||
                renderedScale <= 1.0f || renderedScale > 4.0f ||
                !IsValidGuideRect(guideX, guideY, guideWidth, guideHeight, width, height))
                throw new InvalidDataException("FULL_RESOLUTION_VIEW contains invalid dimensions, scale or guide geometry.");

            long expected = 32L + (long)width * height * 4L;
            if (expected != payload.Length)
                throw new InvalidDataException("FULL_RESOLUTION_VIEW byte count does not match its dimensions.");
            if ((int)requestId != _latestViewRequestId)
                return;

            byte[] pixels = new byte[payload.Length - 32];
            Buffer.BlockCopy(payload, 32, pixels, 0, pixels.Length);
            BitmapSource bitmap = BitmapSource.Create((int)width, (int)height,
                96, 96, PixelFormats.Bgra32, null, pixels, checked((int)width * 4));
            bitmap.Freeze();

            DispatchUi(() =>
            {
                if (_closing || (int)requestId != _latestViewRequestId) return;
                _fullResolutionViewPending = false;
                _averageUpdatePending = false;
                _renderedZoomFactor = renderedScale;
                _guidePlotX = guideX;
                _guidePlotY = guideY;
                _guidePlotWidth = guideWidth;
                _guidePlotHeight = guideHeight;
                _image.Source = bitmap;
                SetImageHostSize(width, height);
                if (_gotDone)
                    ShowPreviewStatus(_zoomUnavailable ? _zoomUnavailableText : _finishedText);
                else
                    ShowPreviewProgress(false, _lastAnalysisProgress);
                UpdatePreviewToolbarStates();
                double transform = _zoomFactor / Math.Max(1.0, _renderedZoomFactor);
                _imageScale.ScaleX = transform;
                _imageScale.ScaleY = transform;
                RefreshFrequencyGuideLines();
            }, sessionId);
        }

        private void DispatchUi(Action action, int sessionId)
        {
            if (_closing || Dispatcher.HasShutdownStarted ||
                sessionId != Volatile.Read(ref _sessionGeneration)) return;
            try
            {
                Dispatcher.Invoke(new Action(() =>
                {
                    if (!_closing && sessionId == Volatile.Read(ref _sessionGeneration))
                        action();
                }));
            }
            catch (InvalidOperationException) { if (!_closing && sessionId == Volatile.Read(ref _sessionGeneration)) throw; }
            catch (TaskCanceledException) { if (!_closing && sessionId == Volatile.Read(ref _sessionGeneration)) throw; }
        }

        private void SetFailure(string message, int sessionId)
        {
            DispatchUi(() =>
            {
                ShowPreviewStatus(_failedText + " " + (message ?? ""));
                UpdatePreviewToolbarStates();
            }, sessionId);
        }

        private void SetStatus(string value)
        {
            if (_closing || Dispatcher.HasShutdownStarted) return;
            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!_closing) ShowPreviewStatus(value ?? "");
                }));
            }
            catch { }
        }

        private static bool ReadExactly(Stream stream, byte[] buffer, int offset, int count, bool allowCleanEof)
        {
            int read = 0;
            while (read < count)
            {
                int n = stream.Read(buffer, offset + read, count - read);
                if (n <= 0)
                {
                    if (read == 0 && allowCleanEof) return false;
                    throw new EndOfStreamException("Unexpected end of AWSP stream.");
                }
                read += n;
            }
            return true;
        }

        private static uint ReadUInt32(byte[] bytes, int offset)
        {
            return (uint)(bytes[offset] |
                (bytes[offset + 1] << 8) |
                (bytes[offset + 2] << 16) |
                (bytes[offset + 3] << 24));
        }

        private static ushort ReadUInt16(byte[] bytes, int offset)
        {
            return (ushort)(bytes[offset] | (bytes[offset + 1] << 8));
        }

        private static bool TryGetJsonInt(string json, string name, out int value)
        {
            Match m = Regex.Match(json, "\\\"" + Regex.Escape(name) + "\\\"\\s*:\\s*(-?\\d+)");
            return int.TryParse(m.Success ? m.Groups[1].Value : "", NumberStyles.Integer,
                CultureInfo.InvariantCulture, out value);
        }

        private static bool TryGetJsonDouble(string json, string name, out double value)
        {
            Match m = Regex.Match(json, "\\\"" + Regex.Escape(name) + "\\\"\\s*:\\s*([+-]?(?:\\d+(?:\\.\\d*)?|\\.\\d+)(?:[eE][+-]?\\d+)?)");
            return double.TryParse(m.Success ? m.Groups[1].Value : "", NumberStyles.Float,
                CultureInfo.InvariantCulture, out value) && !double.IsNaN(value) && !double.IsInfinity(value);
        }

        private static bool IsValidGuideRect(double x, double y, double width, double height,
                                             double imageWidth, double imageHeight)
        {
            return !double.IsNaN(x) && !double.IsInfinity(x) &&
                   !double.IsNaN(y) && !double.IsInfinity(y) &&
                   !double.IsNaN(width) && !double.IsInfinity(width) &&
                   !double.IsNaN(height) && !double.IsInfinity(height) &&
                   x >= 0.0 && y >= 0.0 && width > 0.0 && height > 0.0 &&
                   x + width <= imageWidth + 1.0 && y + height <= imageHeight + 1.0;
        }

        private static bool TryGetJsonString(string json, string name, out string value)
        {
            string pattern = "\"" + Regex.Escape(name) + "\"\\s*:\\s*\"([^\"]*)\"";
            Match m = Regex.Match(json, pattern);
            value = m.Success ? m.Groups[1].Value : "";
            return m.Success;
        }

        private static bool TryGetJsonBool(string json, string name, out bool value)
        {
            Match m = Regex.Match(json, "\\\"" + Regex.Escape(name) + "\\\"\\s*:\\s*(true|false)",
                RegexOptions.IgnoreCase);
            if (!m.Success) { value = false; return false; }
            return bool.TryParse(m.Groups[1].Value, out value);
        }
    }
}
/>
                        </MultiTrigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>");
            xaml = xaml
                .Replace("__ACTIVE_HOVER_FILL__", ColorToXaml(activeHoverFill))
                .Replace("__ACTIVE_PRESSED_FILL__", ColorToXaml(activePressedFill))
                .Replace("__ACTIVE_HOVER_BORDER__", ColorToXaml(activeHoverBorder))
                .Replace("__ACTIVE_PRESSED_BORDER__", ColorToXaml(activePressedBorder));
            return (ControlTemplate)XamlReader.Parse(xaml);
        }

        private static Color BlendColor(Color a, Color b, double amount)
        {
            Func<byte, byte, byte> mix = (x, y) =>
                (byte)Math.Max(0, Math.Min(255, Math.Round(x + (y - x) * amount)));
            return Color.FromRgb(mix(a.R, b.R), mix(a.G, b.G), mix(a.B, b.B));
        }

        private static string ColorToXaml(Color color)
        {
            return string.Format(CultureInfo.InvariantCulture, "#{0:X2}{1:X2}{2:X2}{3:X2}",
                color.A, color.R, color.G, color.B);
        }

        private void ToggleGuidesByUser()
        {
            SetFrequencyGuideLinesVisible(!_guideLinesVisible);
            if (!_rememberOptions) return;
            _rememberedGuides = _guideLinesVisible;
            DisableRememberIfNothingToKeep();
            NotifyRememberedOptions();
        }

        private void ToggleAverageByUser()
        {
            bool before = _averageModeEnabled;
            SetAverageMode(!before);
            // An unsupported file forces the mode off without the user choosing it: do not store that.
            if (!_rememberOptions || _averageModeEnabled == before) return;
            _rememberedAverage = _averageModeEnabled;
            DisableRememberIfNothingToKeep();
            NotifyRememberedOptions();
        }

        // "Remember" only makes sense while at least one of Frequency guides / Average is on.
        private bool HasOptionsToRemember { get { return _guideLinesVisible || _averageModeEnabled; } }

        // The user switched both options off: there is nothing left to keep, so Remember turns itself off.
        private void DisableRememberIfNothingToKeep()
        {
            if (_rememberedGuides || _rememberedAverage) return;
            _rememberOptions = false;
            UpdateRememberButton();
        }

        private void SetRememberOptions(bool remember)
        {
            if (remember && !HasOptionsToRemember) return;
            _rememberOptions = remember;
            // Turning it on stores what is on screen now; turning it off forgets the stored choices.
            _rememberedGuides = remember && _guideLinesVisible;
            _rememberedAverage = remember && _averageModeEnabled;
            UpdateRememberButton();
            NotifyRememberedOptions();
        }

        private void UpdateRememberButton()
        {
            if (_rememberButton == null) return;
            string label = _localize != null ? _localize("Remember") : "Remember";
            SetToggleState(_rememberButton, label, _rememberOptions);
            UpdateRememberButtonEnabled();
        }

        // Enabled only when the view is interactive AND guides or Average are on
        // (an already active Remember stays clickable so it can always be switched off).
        private void UpdateRememberButtonEnabled()
        {
            if (_rememberButton == null) return;
            _rememberButton.IsEnabled = CanInteractWithSpectrogram() &&
                (HasOptionsToRemember || _rememberOptions);
        }

        private void NotifyRememberedOptions()
        {
            Action<bool, bool, bool> handler = RememberedOptionsChanged;
            if (handler != null) handler(_rememberOptions, _rememberedGuides, _rememberedAverage);
        }

        // AW.exe is started in Average mode from the first frame when the choice is remembered.
        private string BuildStartArguments()
        {
            const string normal = "--spectro-preview";
            string args = _baseArguments ?? "";
            if (StartAverage && args.StartsWith(normal + " ", StringComparison.Ordinal))
                return normal + "-average" + args.Substring(normal.Length);
            return args;
        }

        private void SetAverageMode(bool enabled)
        {
            if (!_fullResolutionZoomSupported || _closing)
            {
                _averageModeEnabled = false;
                UpdateAverageModeControls();
                return;
            }
            if (_averageModeEnabled == enabled) return;

            Process process;
            lock (_processLock) process = _process;
            if (process == null || process.HasExited)
            {
                _averageModeEnabled = false;
                UpdateAverageModeControls();
                ShowPreviewStatus(_finishedText);
                return;
            }

            _averageModeEnabled = enabled;
            _averageUpdatePending = true;
            UpdateAverageModeControls();
            try
            {
                byte[] command = Encoding.ASCII.GetBytes(enabled ? "AVG=1\n" : "AVG=0\n");
                Stream input = process.StandardInput.BaseStream;
                input.Write(command, 0, command.Length);
                input.Flush();
                if (_gotDone)
                    ShowPreviewProgress(true, 0);
                if (!_fitToWindow && _zoomFactor > NativeZoomFactor + ZoomFactorEpsilon &&
                    _fullResolutionZoomSupported)
                    RequestFullResolutionView();
            }
            catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is InvalidOperationException)
            {
                _averageModeEnabled = !enabled;
                _averageUpdatePending = false;
                UpdateAverageModeControls();
                if (_gotDone) ShowPreviewStatus(ex.Message);
                else SetStatus(ex.Message);
            }
        }

        private void UpdateAverageModeControls()
        {
            SetToggleState(_averageModeButton, _averageModeText + " (A)", _averageModeEnabled);
            UpdatePreviewToolbarStates();
        }

        private void SetFrequencyGuideLinesVisible(bool visible)
        {
            _guideLinesVisible = visible;
            SetToggleState(_guideLinesButton, _frequencyGuidesButtonText + " (G)", visible);
            UpdateRememberButtonEnabled();
            RefreshFrequencyGuideLines();
        }

        private void SetImageHostSize(double width, double height)
        {
            _image.Width = width;
            _image.Height = height;
            _imageHost.Width = width;
            _imageHost.Height = height;
            _guideOverlay.Width = width;
            _guideOverlay.Height = height;
            RefreshFrequencyGuideLines();
            UpdateImagePanCursor();
        }

        // ---- Real-Time image panning ----
        // Pure math is kept separate from WPF input routing so the boundary and
        // offset rules can be tested independently from live mouse interaction.
        private static class ImagePanLogic
        {
            public const double OverflowThreshold = 0.5;

            public static bool CanScrollAxis(double extent, double viewport)
            {
                if (double.IsNaN(extent) || double.IsInfinity(extent) ||
                    double.IsNaN(viewport) || double.IsInfinity(viewport)) return false;
                return extent - viewport > OverflowThreshold;
            }

            public static double ClampOffset(double offset, double extent, double viewport)
            {
                if (double.IsNaN(offset) || double.IsInfinity(offset)) return 0.0;
                double max = Math.Max(0.0, extent - viewport);
                return Math.Max(0.0, Math.Min(max, offset));
            }

            public static double PanOffset(double startOffset, double mouseDelta,
                                           double extent, double viewport)
            {
                return ClampOffset(startOffset - mouseDelta, extent, viewport);
            }
        }

        private bool CanPanImageHorizontally()
        {
            return _imageScroll.HorizontalScrollBarVisibility != ScrollBarVisibility.Disabled &&
                   ImagePanLogic.CanScrollAxis(_imageScroll.ExtentWidth, _imageScroll.ViewportWidth);
        }

        private bool CanPanImageVertically()
        {
            return _imageScroll.VerticalScrollBarVisibility != ScrollBarVisibility.Disabled &&
                   ImagePanLogic.CanScrollAxis(_imageScroll.ExtentHeight, _imageScroll.ViewportHeight);
        }

        private bool CanPanImageNow()
        {
            return CanInteractWithSpectrogram() && _imageHost != null && _imageHost.IsVisible &&
                   _imageHost.Width > 0.0 && _imageHost.Height > 0.0 &&
                   (CanPanImageHorizontally() || CanPanImageVertically());
        }

        private bool IsInsideImageHost(object source)
        {
            DependencyObject node = source as DependencyObject;
            while (node != null)
            {
                if (ReferenceEquals(node, _imageHost)) return true;
                if (ReferenceEquals(node, _imageScroll)) return false;
                node = node is Visual ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);
            }
            return false;
        }

        private void ImageScroll_QueryCursor(object sender, QueryCursorEventArgs e)
        {
            if (_closing) return;
            // The move cursor is a drag state, not a hover hint. Keep the ordinary
            // Windows arrow until an eligible left-button pan has actually begun.
            if (_isPanningImage && Mouse.LeftButton == MouseButtonState.Pressed)
            {
                e.Cursor = Cursors.ScrollAll;
                e.Handled = true;
            }
        }

        private void ImageScroll_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (_closing || _isPanningImage || !IsInsideImageHost(e.OriginalSource) || !CanPanImageNow())
                return;

            _panOrigin = e.GetPosition(_imageScroll);
            _panStartHorizontalOffset = _imageScroll.HorizontalOffset;
            _panStartVerticalOffset = _imageScroll.VerticalOffset;
            _isPanningImage = true;
            if (!_imageScroll.CaptureMouse())
            {
                _isPanningImage = false;
                return;
            }
            e.Handled = true;
            UpdateImagePanCursor();
        }

        private void ImageScroll_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (!_isPanningImage) return;
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                EndImagePan();
                return;
            }

            Point current = e.GetPosition(_imageScroll);
            double deltaX = current.X - _panOrigin.X;
            double deltaY = current.Y - _panOrigin.Y;
            if (CanPanImageHorizontally())
            {
                _imageScroll.ScrollToHorizontalOffset(ImagePanLogic.PanOffset(
                    _panStartHorizontalOffset, deltaX,
                    _imageScroll.ExtentWidth, _imageScroll.ViewportWidth));
            }
            if (CanPanImageVertically())
            {
                _imageScroll.ScrollToVerticalOffset(ImagePanLogic.PanOffset(
                    _panStartVerticalOffset, deltaY,
                    _imageScroll.ExtentHeight, _imageScroll.ViewportHeight));
            }
            e.Handled = true;
        }

        private void ImageScroll_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_isPanningImage) return;
            EndImagePan();
            e.Handled = true;
        }

        private void ImageScroll_LostMouseCapture(object sender, MouseEventArgs e)
        {
            if (_isPanningImage && !_imageScroll.IsMouseCaptured)
                EndImagePan();
        }

        private void ImageScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (e.ExtentWidthChange != 0.0 || e.ExtentHeightChange != 0.0 ||
                e.ViewportWidthChange != 0.0 || e.ViewportHeightChange != 0.0)
                UpdateImagePanCursor();
        }

        private void EndImagePan()
        {
            bool wasPanning = _isPanningImage;
            _isPanningImage = false;
            if (wasPanning && _imageScroll.IsMouseCaptured)
                _imageScroll.ReleaseMouseCapture();
            if (wasPanning) UpdateImagePanCursor();
        }

        private void UpdateImagePanCursor()
        {
            if (_closing || _panCursorRefreshPending || Dispatcher.HasShutdownStarted) return;
            _panCursorRefreshPending = true;
            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _panCursorRefreshPending = false;
                    if (!_closing) Mouse.UpdateCursor();
                }), System.Windows.Threading.DispatcherPriority.Input);
            }
            catch (InvalidOperationException)
            {
                _panCursorRefreshPending = false;
            }
        }

        private void ReleaseImagePanHandlers()
        {
            _isPanningImage = false;
            if (_imageScroll.IsMouseCaptured) _imageScroll.ReleaseMouseCapture();
            if (_imageQueryCursorHandler != null)
                _imageScroll.RemoveHandler(Mouse.QueryCursorEvent, _imageQueryCursorHandler);
            _imageScroll.PreviewMouseLeftButtonDown -= ImageScroll_PreviewMouseLeftButtonDown;
            _imageScroll.PreviewMouseMove -= ImageScroll_PreviewMouseMove;
            _imageScroll.PreviewMouseLeftButtonUp -= ImageScroll_PreviewMouseLeftButtonUp;
            _imageScroll.LostMouseCapture -= ImageScroll_LostMouseCapture;
            _imageScroll.ScrollChanged -= ImageScroll_ScrollChanged;
        }

        private void RefreshFrequencyGuideLines()
        {
            if (_guideOverlay == null) return;
            _guideOverlay.Children.Clear();
            if (!_guideLinesVisible || !_headerRead || _sampleRate <= 0 ||
                _guidePlotWidth <= 0 || _guidePlotHeight <= 0 ||
                double.IsNaN(_imageHost.Width) || double.IsNaN(_imageHost.Height) ||
                _imageHost.Width <= 0 || _imageHost.Height <= 0 ||
                !(_image.Source is BitmapSource currentBitmap))
                return;

            double nyquist = _sampleRate / 2.0;
            // Python supplies exact axes geometry for the bitmap currently displayed,
            // including each freshly rendered full-resolution zoom.
            double imageScaleX = _imageHost.Width / currentBitmap.PixelWidth;
            double imageScaleY = _imageHost.Height / currentBitmap.PixelHeight;
            double plotLeft = _guidePlotX * imageScaleX;
            double plotRight = (_guidePlotX + _guidePlotWidth) * imageScaleX;
            double plotTop = _guidePlotY * imageScaleY;
            double plotHeight = _guidePlotHeight * imageScaleY;
            double rasterScale = Math.Max(1.0, Math.Min(4.0, _renderedZoomFactor));

            foreach (double frequency in FrequencyGuideRules.GetFrequencies(nyquist))
            {
                if (frequency <= 0.0 || frequency >= nyquist) continue;
                double y = plotTop + plotHeight * (1.0 - frequency / nyquist);
                if (y <= plotTop || y >= plotTop + plotHeight) continue;
                _guideOverlay.Children.Add(new System.Windows.Shapes.Line
                {
                    X1 = plotLeft, X2 = plotRight, Y1 = y, Y2 = y,
                    Stroke = new SolidColorBrush(FrequencyGuideRules.StrokeColor),
                    StrokeThickness = FrequencyGuideRules.StrokeThickness * rasterScale,
                    StrokeDashArray = FrequencyGuideRules.CreateDashArray(FrequencyGuideRules.StrokeThickness),
                    StrokeDashCap = PenLineCap.Flat,
                    SnapsToDevicePixels = false,
                    IsHitTestVisible = false
                });
            }
        }

        // Reuse the preparation bar while Python builds a full-resolution zoom frame.
        // The main decode percentage is retained separately and restored when rendering ends.
        private void BeginFullResolutionRender(double scale)
        {
            if (_closing) return;
            ShowPreviewProgress(true, 0);
        }

        private void RestoreProgressAfterFullResolutionRender()
        {
            if (_closing) return;
            if (_gotDone)
                ShowPreviewStatus(_zoomUnavailable ? _zoomUnavailableText : _finishedText);
            else
                ShowPreviewProgress(false, _lastAnalysisProgress);
        }

        private void SetZoom(double factor, bool fitToWindow, bool animateFitTransition = false)
        {
            _imageScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            _imageScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            double previousZoomFactor = _zoomFactor;
            double clampedFactor = Math.Max(MinZoomFactor, Math.Min(MaxZoomFactor, factor));
            bool zoomChanged = Math.Abs(clampedFactor - _zoomFactor) > ZoomFactorEpsilon;
            bool fitModeChanged = _fitToWindow != fitToWindow;
            // Fit and 100% are explicit reset actions. They must restore the base
            // bitmap and normal status even when the numeric scale is unchanged.
            bool returnToBaseView = fitToWindow || clampedFactor <= NativeZoomFactor + ZoomFactorEpsilon;

            _fitToWindow = fitToWindow;
            if (!zoomChanged && !fitModeChanged && !returnToBaseView)
            {
                UpdateZoomButtonStates();
                return;
            }

            _zoomFactor = clampedFactor;
            if (fitToWindow)
                _fitZoomFactor = clampedFactor;

            if (returnToBaseView)
            {
                // Invalidate any outstanding FULL_RESOLUTION_VIEW response. This is
                // required even when Fit/100% leaves the numeric zoom unchanged.
                _latestViewRequestId = Interlocked.Increment(ref _nextViewRequestId);
                _fullResolutionViewPending = false;
                _renderedZoomFactor = 1.0;
                _imageScale.ScaleX = _zoomFactor;
                _imageScale.ScaleY = _zoomFactor;
                ShowBaseBitmap();
                if (animateFitTransition && previousZoomFactor > _zoomFactor + ZoomFactorEpsilon)
                    AnimateScaleTransform(_imageScale, previousZoomFactor, _zoomFactor);
                RestoreProgressAfterFullResolutionRender();
            }
            else if (_zoomFactor > NativeZoomFactor + ZoomFactorEpsilon &&
                     _fullResolutionZoomSupported && _headerRead)
            {
                // The transform bridges the short time while Python renders a
                // native-resolution view from the stored raw STFT history.
                double baseScale = Math.Max(1.0, _renderedZoomFactor);
                _imageScale.ScaleX = _zoomFactor / baseScale;
                _imageScale.ScaleY = _zoomFactor / baseScale;
                RequestFullResolutionView();
            }
            else
            {
                _latestViewRequestId = Interlocked.Increment(ref _nextViewRequestId);
                bool cancelledPendingRender = _fullResolutionViewPending;
                _fullResolutionViewPending = false;
                _renderedZoomFactor = 1.0;
                _imageScale.ScaleX = _zoomFactor;
                _imageScale.ScaleY = _zoomFactor;
                if (cancelledPendingRender)
                    RestoreProgressAfterFullResolutionRender();
            }
            UpdateZoomButtonStates();
            RefreshFrequencyGuideLines();
            UpdateImagePanCursor();
        }

        private static void AnimateScaleTransform(ScaleTransform transform, double from, double to)
        {
            if (transform == null || double.IsNaN(from) || double.IsInfinity(from) ||
                double.IsNaN(to) || double.IsInfinity(to)) return;
            var easeX = new CubicEase { EasingMode = EasingMode.EaseOut };
            var easeY = new CubicEase { EasingMode = EasingMode.EaseOut };
            var animationX = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(UiMotion.MediumMs))
            {
                EasingFunction = easeX,
                FillBehavior = FillBehavior.Stop
            };
            var animationY = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(UiMotion.MediumMs))
            {
                EasingFunction = easeY,
                FillBehavior = FillBehavior.Stop
            };
            transform.ScaleX = to;
            transform.ScaleY = to;
            transform.BeginAnimation(ScaleTransform.ScaleXProperty, animationX);
            transform.BeginAnimation(ScaleTransform.ScaleYProperty, animationY);
        }

        private void UpdateZoomButtonStates()
        {
            bool canZoom = CanInteractWithZoom() && _bitmap != null;
            if (_zoomOutButton != null)
            {
                _zoomOutButton.IsEnabled = canZoom &&
                    PreviewZoom.CanZoomOut(_fitToWindow, _zoomFactor, _fitZoomFactor);
            }
            if (_zoomInButton != null)
                _zoomInButton.IsEnabled = canZoom && PreviewZoom.CanZoomIn(_zoomFactor);
            if (_zoomLabel != null)
                _zoomLabel.Text = canZoom
                    ? PreviewWindowToolbar.FormatZoomLabel(_fitText, _fitToWindow, _zoomFactor)
                    : string.Empty;
        }

        private void ShowBaseBitmap()
        {
            if (_backgroundWidth <= 0 || _backgroundHeight <= 0 || _bitmap == null) return;
            _guidePlotX = _baseGuidePlotX;
            _guidePlotY = _baseGuidePlotY;
            _guidePlotWidth = _baseGuidePlotWidth;
            _guidePlotHeight = _baseGuidePlotHeight;
            _image.Source = _bitmap;
            SetImageHostSize(_backgroundWidth, _backgroundHeight);
            _imageScale.ScaleX = _zoomFactor;
            _imageScale.ScaleY = _zoomFactor;
            _renderedZoomFactor = 1.0;
            RefreshFrequencyGuideLines();
            UpdatePreviewToolbarStates();
        }

        private void RequestFullResolutionView()
        {
            if (_closing || _fitToWindow || !_fullResolutionZoomSupported || !_headerRead ||
                _zoomFactor <= NativeZoomFactor + ZoomFactorEpsilon)
                return;

            Process process;
            lock (_processLock) process = _process;
            if (process == null) return;

            int requestId = Interlocked.Increment(ref _nextViewRequestId);
            string command = string.Format(CultureInfo.InvariantCulture,
                "VIEW={0},{1:0.###}\n", requestId, _zoomFactor);
            byte[] bytes = Encoding.ASCII.GetBytes(command);
            _latestViewRequestId = requestId;
            _fullResolutionViewPending = true;
            BeginFullResolutionRender(_zoomFactor);
            UpdatePreviewToolbarStates();
            try
            {
                if (process.HasExited)
                {
                    _fullResolutionViewPending = false;
                    RestoreProgressAfterFullResolutionRender();
                    UpdatePreviewToolbarStates();
                    return;
                }
                Stream input = process.StandardInput.BaseStream;
                input.Write(bytes, 0, bytes.Length);
                input.Flush();
            }
            catch (IOException)
            {
                _fullResolutionViewPending = false;
                RestoreProgressAfterFullResolutionRender();
                UpdatePreviewToolbarStates();
            }
            catch (ObjectDisposedException)
            {
                _fullResolutionViewPending = false;
                RestoreProgressAfterFullResolutionRender();
                UpdatePreviewToolbarStates();
            }
            catch (InvalidOperationException)
            {
                _fullResolutionViewPending = false;
                RestoreProgressAfterFullResolutionRender();
                UpdatePreviewToolbarStates();
            }
        }

        private BitmapSource CreatePreviewExportBitmap(BitmapSource source)
        {
            if (source == null) throw new ArgumentNullException("source");
            int width = source.PixelWidth;
            int height = source.PixelHeight;
            var visual = new DrawingVisual();
            using (DrawingContext dc = visual.RenderOpen())
            {
                dc.DrawImage(source, new Rect(0, 0, width, height));
                if (_guideLinesVisible)
                    DrawFrequencyGuidesForExport(dc, width, height);
                if (_averageModeEnabled || _guideLinesVisible)
                    DrawPreviewExportBadges(dc, width, height, _renderedZoomFactor);
            }

            var result = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            result.Render(visual);
            result.Freeze();
            return result;
        }

        private void DrawFrequencyGuidesForExport(DrawingContext dc, int width, int height)
        {
            if (_sampleRate <= 0 || _guidePlotWidth <= 0 || _guidePlotHeight <= 0) return;
            double nyquist = _sampleRate / 2.0;
            var frequencies = FrequencyGuideRules.GetFrequencies(nyquist);

            double sx = _imageHost.Width / Math.Max(1.0, width);
            double sy = _imageHost.Height / Math.Max(1.0, height);
            double left = _guidePlotX * sx;
            double right = (_guidePlotX + _guidePlotWidth) * sx;
            double top = _guidePlotY * sy;
            double plotHeight = _guidePlotHeight * sy;
            // Keep exported guide styling proportional to the actual bitmap scale,
            // matching the Average / Frequency Guides badges in the same PNG.
            double rasterScale = Math.Max(1.0, Math.Min(4.0, _renderedZoomFactor));
            double guideThickness = FrequencyGuideRules.StrokeThickness * rasterScale;
            var guidePen = new Pen(new SolidColorBrush(FrequencyGuideRules.StrokeColor), guideThickness)
            {
                // Fixed multipliers make the dash period scale with guideThickness.
                DashStyle = new DashStyle(FrequencyGuideRules.CreateDashArray(FrequencyGuideRules.StrokeThickness), 0),
                DashCap = PenLineCap.Flat,
                StartLineCap = PenLineCap.Flat,
                EndLineCap = PenLineCap.Flat
            };
            guidePen.Freeze();

            foreach (double frequency in frequencies)
            {
                if (frequency <= 0.0 || frequency >= nyquist) continue;
                double y = top + plotHeight * (1.0 - frequency / nyquist);
                if (y <= top || y >= top + plotHeight) continue;
                // Preserve the continuous frequency-derived coordinate and single-stroke pen.
                dc.DrawLine(guidePen, new Point(left, y), new Point(right, y));
            }
        }

        private void DrawPreviewExportBadges(DrawingContext dc, int width, int height, double renderScale)
        {
            var labels = new List<string>();
            if (_averageModeEnabled)
                labels.Add("AVERAGE");
            if (_guideLinesVisible)
                labels.Add("FREQUENCY GUIDES");
            if (labels.Count == 0) return;

            var typeface = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal,
                FontWeights.Bold, FontStretches.Normal);
            // Full-resolution preview bitmaps are rendered at the requested native
            // zoom scale (up to 4x). Badge geometry must follow that same raster
            // scale, otherwise the labels become tiny relative to a 2x/4x PNG.
            double badgeScale = Math.Max(1.0, Math.Min(4.0, renderScale));
            double fontSize = 15.0 * badgeScale;
            double padX = 10.0 * badgeScale;
            double padY = 5.0 * badgeScale;
            double gap = 6.0 * badgeScale;
            double edgeMargin = 12.0 * badgeScale;
            double topMargin = 10.0 * badgeScale;
            double minimumLeft = 8.0 * badgeScale;
            double cornerRadius = 4.0 * badgeScale;
            double outlineThickness = 1.0 * badgeScale;
            var measured = new List<FormattedText>();
            var boxWidths = new List<double>();
            double totalWidth = 0.0;
            double boxHeight = 0.0;
            foreach (string label in labels)
            {
                var text = new FormattedText(label, CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight, typeface, fontSize, Brushes.White, 1.0);
                double boxWidth = text.WidthIncludingTrailingWhitespace + padX * 2.0;
                measured.Add(text);
                boxWidths.Add(boxWidth);
                totalWidth += boxWidth;
                boxHeight = Math.Max(boxHeight, text.Height + padY * 2.0);
            }
            totalWidth += gap * Math.Max(0, measured.Count - 1);
            double x = Math.Max(minimumLeft, width - totalWidth - edgeMargin);
            double y = topMargin;
            for (int i = 0; i < measured.Count; i++)
            {
                FormattedText text = measured[i];
                double boxWidth = boxWidths[i];
                var rect = new Rect(x, y, boxWidth, boxHeight);
                dc.DrawRoundedRectangle(
                    new SolidColorBrush(Color.FromArgb(224, 16, 19, 25)),
                    new Pen(new SolidColorBrush(Color.FromArgb(205, 220, 228, 238)), outlineThickness),
                    rect, cornerRadius, cornerRadius);
                dc.DrawText(text, new Point(x + padX, y + padY));
                x += boxWidth + gap;
            }
        }

        private void SaveCurrentImageAsPng()
        {
            if (_fullResolutionViewPending)
            {
                SetStatus(T("Please wait for the high-resolution render to finish before saving."));
                return;
            }

            if (_pngSaveInProgress)
            {
                SetStatus(T("A PNG is already being saved."));
                return;
            }

            var sourceBitmap = _image.Source as BitmapSource;
            if (sourceBitmap == null) return;

            var dialog = new SaveFileDialog
            {
                Title = _savePngText,
                Filter = _pngImageText + " (*.png)|*.png",
                DefaultExt = ".png",
                AddExtension = true,
                OverwritePrompt = true,
                FileName = Path.GetFileNameWithoutExtension(_sourcePath) + ".png"
            };
            if (dialog.ShowDialog(this) != true) return;

            // Encode with the same Python encoder as the normal export (AW.exe
            // --encode-png) so both give the same, much smaller PNG. WPF's own
            // PngBitmapEncoder is only a fallback: it has no compression settings
            // and writes files about twice the size.
            BitmapSource exportBitmap;
            int width;
            int height;
            byte[] pixels;
            try
            {
                // Save the visible analysis mode, not only the underlying bitmap:
                // Average and enabled frequency guides are baked into the PNG.
                exportBitmap = CreatePreviewExportBitmap(sourceBitmap);
                width = exportBitmap.PixelWidth;
                height = exportBitmap.PixelHeight;
                BitmapSource bgra = exportBitmap.Format == PixelFormats.Bgra32
                    ? exportBitmap
                    : (BitmapSource)new FormatConvertedBitmap(exportBitmap, PixelFormats.Bgra32, null, 0);
                pixels = new byte[checked(width * height * 4)];
                bgra.CopyPixels(pixels, width * 4, 0);
            }
            catch (Exception ex)
            {
                ShowWarning?.Invoke(this, _savePngFailedText + "\n\n" + ex.Message, Title);
                return;
            }

            string destination = dialog.FileName;
            string exePath = _exePath;
            bool optimizePngForSave = false;
            try { optimizePngForSave = PngOptimizationEnabled != null && PngOptimizationEnabled(); } catch { }
            _pngSaveInProgress = true;
            SetStatus(string.Format(CultureInfo.CurrentCulture, T("Saving PNG: {0}…"), Path.GetFileName(destination)));
            UpdatePreviewToolbarStates();
            int saveSessionId = Volatile.Read(ref _sessionGeneration);

            Task.Run(() =>
            {
                string error;
                bool ok = TryEncodePngWithBackend(exePath, pixels, width, height, destination, optimizePngForSave, out error);
                DispatchUi(() =>
                {
                    _pngSaveInProgress = false;
                    UpdatePreviewToolbarStates();
                    if (ok)
                    {
                        SetStatus(string.Format(CultureInfo.CurrentCulture, T("Saved PNG: {0}"), Path.GetFileName(destination)));
                        return;
                    }
                    // Fall back to the built-in WPF encoder rather than lose the save.
                    try
                    {
                        using (var file = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None))
                        {
                            var encoder = new PngBitmapEncoder();
                            encoder.Frames.Add(BitmapFrame.Create(exportBitmap));
                            encoder.Save(file);
                        }
                        SetStatus(string.Format(CultureInfo.CurrentCulture, T("Saved PNG: {0}"), Path.GetFileName(destination)));
                    }
                    catch (Exception ex)
                    {
                        ShowWarning?.Invoke(this, _savePngFailedText + "\n\n" + ex.Message
                            + (string.IsNullOrEmpty(error) ? "" : "\n\n" + error), Title);
                    }
                }, saveSessionId);
            });
        }

        private bool TryEncodePngWithBackend(string exePath, byte[] bgraPixels,
            int width, int height, string destination, bool optimizePng, out string error)
        {
            return PngEncodingBackend.TryEncode(exePath, bgraPixels, width, height,
                destination, optimizePng, _tempDirectoryOverride, out error);
        }

        private void ChangeZoom(double multiplier)
        {
            if (double.IsNaN(multiplier) || double.IsInfinity(multiplier) || multiplier <= 0)
                return;

            if (multiplier > 1.0)
            {
                if (!PreviewZoom.CanZoomIn(_zoomFactor)) return;
                SetZoom(PreviewZoom.NextZoomIn(_zoomFactor, multiplier), false);
                return;
            }

            bool toFit;
            double target;
            if (!PreviewZoom.NextZoomOut(_fitToWindow, _zoomFactor, _fitZoomFactor, multiplier,
                                         out toFit, out target))
                return;
            if (toFit) SetZoom(_fitZoomFactor, true, true);
            else SetZoom(target, false);
        }

        private void FitImageToWindow()
        {
            if (_imageScroll == null || _backgroundWidth <= 0 || _backgroundHeight <= 0) return;
            if (_imageScroll.ViewportWidth <= 0 || _imageScroll.ViewportHeight <= 0) return;
            double factor = PreviewZoom.FitFactor(_imageScroll.ViewportWidth, _imageScroll.ViewportHeight,
                                                  _backgroundWidth, _backgroundHeight);
            SetZoom(factor, true);
        }

        public void Start(string exePath, string arguments)
        {
            _exePath = exePath;
            _baseArguments = arguments;
            int sessionId = Interlocked.Increment(ref _sessionGeneration);
            StartProcess(sessionId);
        }

        // Replace the one-file preview in this same window. A generation token
        // prevents callbacks from the stopped process from touching the new session.
        public void StartSession(string sourcePath, string exePath, string arguments, string tempDirectoryOverride)
        {
            if (_closing || !IsVisible || string.IsNullOrWhiteSpace(sourcePath)) return;

            int sessionId = Interlocked.Increment(ref _sessionGeneration);
            Process previous;
            lock (_processLock)
            {
                previous = _process;
                _process = null;
            }
            if (previous != null)
            {
                try { previous.StandardInput.Close(); } catch { }
                try { previous.StandardOutput.BaseStream.Dispose(); } catch { }
                MainWindow.StopPreviewProcess(previous);
            }

            _sourcePath = sourcePath;
            Title = _windowTitle + " - " + Path.GetFileName(sourcePath);
            _exePath = exePath;
            _baseArguments = arguments;
            _tempDirectoryOverride = tempDirectoryOverride ?? "";
            ResetSessionVisuals();
            StartProcess(sessionId);
        }

        // Clear in place: stop the AW process and drop the image, but keep this same window
        // (position, size, maximized/normal state) as the empty shell.
        public void ResetToEmpty()
        {
            if (_closing || !IsVisible) return;

            Interlocked.Increment(ref _sessionGeneration);
            Process previous;
            lock (_processLock)
            {
                previous = _process;
                _process = null;
            }
            if (previous != null)
            {
                try { previous.StandardInput.Close(); } catch { }
                try { previous.StandardOutput.BaseStream.Dispose(); } catch { }
                MainWindow.StopPreviewProcess(previous);
            }

            _sourcePath = null;
            Title = _windowTitle;
            ResetSessionVisuals();
            _preparationProgress.IsIndeterminate = false;
            _preparationProgress.Visibility = Visibility.Collapsed;
            _status.Text = _previewClearedText ?? string.Empty;
            _status.Visibility = string.IsNullOrWhiteSpace(_previewClearedText) ? Visibility.Collapsed : Visibility.Visible;
            if (_dropTarget != null) _dropTarget.SetEmptyStateVisible(true);
            UpdatePreviewToolbarStates();
        }

        private void ResetSessionVisuals()
        {
            _gotDone = false;
            _gotError = false;
            _pngSaveInProgress = false;
            _lastStderr = "";
            _headerRead = false;
            _protocolVersion = 2;
            _codecName = "";
            _streamBitrateKbps = _fileBitrateKbps = null;
            _bitrateBasis = "file";
            UpdateBitrateStatus();
            _backgroundWidth = _backgroundHeight = _sampleRate = 0;
            _plotX = _plotY = _plotWidth = _plotHeight = 0;
            _guidePlotX = _guidePlotY = _guidePlotWidth = _guidePlotHeight = 0;
            _baseGuidePlotX = _baseGuidePlotY = _baseGuidePlotWidth = _baseGuidePlotHeight = 0;
            _palette = null;
            _bitmap = null;
            _image.Source = null;
            _image.Width = double.NaN;
            _image.Height = double.NaN;
            _imageHost.Width = double.NaN;
            _imageHost.Height = double.NaN;
            _guideOverlay.Width = double.NaN;
            _guideOverlay.Height = double.NaN;
            _guideOverlay.Children.Clear();
            _lastFrameSequence = -1;
            _finalFrameSequence = -1;
            _finalFrameReceived = false;
            _edgeReceived = false;
            _fullResolutionZoomSupported = false;
            _averageModeEnabled = StartAverage;
            _averageUpdatePending = false;
            _fullResolutionViewPending = false;
            _zoomUnavailable = false;
            _lastAnalysisProgress = 0;
            _renderedZoomFactor = 1.0;
            _latestViewRequestId = Interlocked.Increment(ref _nextViewRequestId);
            _fitToWindow = true;
            _zoomFactor = 1.0;
            _fitZoomFactor = 1.0;
            _imageScale.ScaleX = 1.0;
            _imageScale.ScaleY = 1.0;
            _imageScroll.ScrollToHorizontalOffset(0);
            _imageScroll.ScrollToVerticalOffset(0);
            _preparationProgress.Value = 0;
            _preparationProgress.IsIndeterminate = true;
            _preparationProgress.Visibility = Visibility.Visible;
            _status.Visibility = Visibility.Collapsed;
            _zoomLabel.Visibility = Visibility.Collapsed;
            if (_dropTarget != null) _dropTarget.SetEmptyStateVisible(false);
            SetFrequencyGuideLinesVisible(StartGuides);
            UpdateAverageModeControls();
            UpdatePreviewToolbarStates();
        }

        private void StartProcess(int sessionId)
        {
            try
            {
                _gotDone = false;
                _gotError = false;
                _headerRead = false;
                _protocolVersion = 2;
                _codecName = "";
                _streamBitrateKbps = _fileBitrateKbps = null;
                _bitrateBasis = "file";
                UpdateBitrateStatus();
                    _backgroundWidth = 0;
                _backgroundHeight = 0;
                _sampleRate = 0;
                SetFrequencyGuideLinesVisible(StartGuides);
                _guideOverlay.Children.Clear();
                _plotX = _plotY = _plotWidth = _plotHeight = 0;
                _guidePlotX = _guidePlotY = _guidePlotWidth = _guidePlotHeight = 0;
                _baseGuidePlotX = _baseGuidePlotY = _baseGuidePlotWidth = _baseGuidePlotHeight = 0;
                _palette = null;
                _bitmap = null;
                _lastFrameSequence = -1;
                _finalFrameSequence = -1;
                _finalFrameReceived = false;
                _edgeReceived = false;
                _fullResolutionZoomSupported = false;
                _sessionStartedAverage = StartAverage;
                _averageModeEnabled = _sessionStartedAverage;
                _averageUpdatePending = false;
                UpdateAverageModeControls();
                _fullResolutionViewPending = false;
                _zoomUnavailable = false;
                _lastAnalysisProgress = 0;
                _renderedZoomFactor = 1.0;
                _latestViewRequestId = -1;
                ShowPreviewProgress(true, 0);

                string startArguments = BuildStartArguments();
                var psi = new ProcessStartInfo
                {
                    FileName = _exePath,
                    Arguments = startArguments,
                    WorkingDirectory = Path.GetDirectoryName(_exePath),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardErrorEncoding = Encoding.UTF8
                };
                MainWindow.ApplyTempDirectoryEnvironment(psi, _tempDirectoryOverride);

                // An idle helper (AwWarmPool) already has Matplotlib loaded and gets the same argument
                // string a cold start would; stderr/stdout/stdin are attached below exactly as before.
                Process warmProcess;
                bool warmStarted = AwWarmPool.TryStartSession(AwWarmKind.Full, _exePath,
                    _tempDirectoryOverride, startArguments, out warmProcess);
                var process = warmStarted ? warmProcess : new Process { StartInfo = psi };
                process.ErrorDataReceived += (s, e) =>
                {
                    if (e.Data == null || string.IsNullOrWhiteSpace(e.Data)) return;
                    if (sessionId != Volatile.Read(ref _sessionGeneration)) return;
                    const string takRequiredMarker = "AW_TAK_REQUIRED|";
                    if (e.Data.StartsWith(takRequiredMarker, StringComparison.Ordinal))
                    {
                        if (_takcRequiredCallback != null)
                            _takcRequiredCallback(e.Data.Substring(takRequiredMarker.Length).Trim());
                        return;
                    }
                    lock (_processLock)
                        _lastStderr = e.Data.Length > 1500 ? e.Data.Substring(0, 1500) : e.Data;
                };

                if (!warmStarted && !process.Start())
                    throw new InvalidOperationException("Process.Start returned false.");

                lock (_processLock) _process = process;
                _lastStderr = "";
                process.BeginErrorReadLine();
                Task.Run(() => ReadProtocol(process, sessionId));
            }
            catch (Exception ex)
            {
                Process process;
                lock (_processLock)
                {
                    process = _process;
                    _process = null;
                }
                if (process != null)
                {
                    MainWindow.StopPreviewProcess(process);
                    try { process.Dispose(); } catch { }
                }
                if (sessionId == Volatile.Read(ref _sessionGeneration))
                    SetFailure(ex.Message);
            }
        }

        public void SetFailure(string message)
        {
            SetStatus(_failedText + " " + (message ?? ""));
        }

        private void PreviewWindow_Closing(object sender, CancelEventArgs e)
        {
            _closing = true;
            ReleaseImagePanHandlers();
            Process process;
            lock (_processLock) process = _process;
            if (process == null) return;

            // Closing stdin releases Python's control reader and lets it remove
            // the temporary STFT cache. Closing stdout unblocks a pending write.
            try { process.StandardInput.Close(); }
            catch { }
            try { process.StandardOutput.BaseStream.Dispose(); }
            catch { }
            MainWindow.StopPreviewProcess(process);
        }

        private void ReadProtocol(Process process, int sessionId)
        {
            try
            {
                Stream stream = process.StandardOutput.BaseStream;
                byte[] envelope = new byte[ProtocolHeaderSize];
                while (!_closing && sessionId == Volatile.Read(ref _sessionGeneration))
                {
                    if (!ReadExactly(stream, envelope, 0, envelope.Length, true)) break;
                    if (envelope[0] != (byte)'A' || envelope[1] != (byte)'W' ||
                        envelope[2] != (byte)'S' || envelope[3] != (byte)'P')
                        throw new InvalidDataException("Invalid AWSP message magic.");
                    if (envelope[4] != 2 && envelope[4] != 3 && envelope[4] != 4 && envelope[4] != 5 && envelope[4] != 6)
                        throw new InvalidDataException("Unsupported AWSP protocol version: " + envelope[4] + ".");
                    if (envelope[6] != 0 || envelope[7] != 0)
                        throw new InvalidDataException("AWSP reserved header bits must be zero.");

                    if (_headerRead && envelope[4] != _protocolVersion)
                        throw new InvalidDataException("AWSP message envelope version does not match HEADER protocol_version.");

                    byte type = envelope[5];
                    uint payloadLength = ReadUInt32(envelope, 8);
                    if (payloadLength > MaxPayloadBytes)
                        throw new InvalidDataException("AWSP message is too large.");
                    byte[] payload = new byte[(int)payloadLength];
                    if (payload.Length > 0 && !ReadExactly(stream, payload, 0, payload.Length, false))
                        throw new EndOfStreamException("AWSP message ended before its payload was complete.");

                    if (!_headerRead && type == 1)
                    {
                        int declaredVersion;
                        string headerJson = Encoding.UTF8.GetString(payload);
                        if (!TryGetJsonInt(headerJson, "protocol_version", out declaredVersion) ||
                            declaredVersion != envelope[4])
                            throw new InvalidDataException("AWSP HEADER protocol_version does not match its message envelope.");
                    }

                    if (sessionId != Volatile.Read(ref _sessionGeneration)) break;
                    ProcessMessage(type, payload, sessionId);
                    if (type == 6) break;
                }

                if (!process.WaitForExit(5000))
                    MainWindow.StopPreviewProcess(process);
                if (process.HasExited) process.WaitForExit();
                if (!_closing && sessionId == Volatile.Read(ref _sessionGeneration) && !_gotDone && !_gotError)
                {
                    string detail;
                    lock (_processLock) detail = _lastStderr;
                    if (string.IsNullOrWhiteSpace(detail))
                        detail = "The preview stream ended before DONE.";
                    SetFailure(detail, sessionId);
                }
                else if (!_closing && sessionId == Volatile.Read(ref _sessionGeneration) && !_gotError && process.HasExited && process.ExitCode != 0)
                {
                    string detail;
                    lock (_processLock) detail = _lastStderr;
                    SetFailure(string.IsNullOrWhiteSpace(detail)
                        ? "AW.exe exited with code " + process.ExitCode + "."
                        : detail, sessionId);
                }
            }
            catch (Exception ex)
            {
                if (!_closing && sessionId == Volatile.Read(ref _sessionGeneration))
                {
                    string detail;
                    lock (_processLock) detail = _lastStderr;
                    SetFailure(string.IsNullOrWhiteSpace(detail) ? ex.Message : detail, sessionId);
                    MainWindow.StopPreviewProcess(process);
                }
            }
            finally
            {
                try
                {
                    if (!process.HasExited && !process.WaitForExit(1500))
                        MainWindow.StopPreviewProcess(process);
                    if (!process.HasExited) MainWindow.StopPreviewProcess(process);
                    if (process.HasExited) process.WaitForExit();
                }
                catch { }
                lock (_processLock)
                {
                    if (ReferenceEquals(_process, process))
                        _process = null;
                }
                try { process.Dispose(); }
                catch { }
            }
        }

        private void ProcessMessage(byte type, byte[] payload, int sessionId)
        {
            if (_closing || sessionId != Volatile.Read(ref _sessionGeneration)) return;
            switch (type)
            {
                case 1:
                    ReadHeader(payload);
                    break;
                case 2:
                    if (!_headerRead)
                        throw new InvalidDataException("PALETTE arrived before HEADER.");
                    if (payload.Length != 1024)
                        throw new InvalidDataException("PALETTE must contain exactly 1024 bytes.");
                    _palette = payload;
                    break;
                case 3:
                    ReadBackground(payload, sessionId);
                    break;
                case 4:
                    ReadFrame(payload, sessionId);
                    break;
                case 5:
                    if (payload.Length != 0)
                        throw new InvalidDataException("DONE payload must be empty.");
                    if (!_finalFrameReceived || !_edgeReceived)
                        throw new InvalidDataException("DONE arrived before the final FRAME and FRAME_EDGE.");
                    _gotDone = true;
                    DispatchUi(() =>
                    {
                        RefreshFrequencyGuideLines();
                        if (_fullResolutionViewPending) return;
                        ShowPreviewStatus(_zoomUnavailable ? _zoomUnavailableText : _finishedText);
                        UpdatePreviewToolbarStates();
                    }, sessionId);
                    break;
                case 6:
                    _gotError = true;
                    SetFailure(Encoding.UTF8.GetString(payload), sessionId);
                    break;
                case 7:
                    ReadFrameEdge(payload, sessionId);
                    break;
                case 10:
                    ReadFullResolutionView(payload, sessionId);
                    break;
                case 11:
                    ReadFullResolutionViewStarted(payload, sessionId);
                    break;
                case 12:
                    ReadFullResolutionZoomUnavailable(payload, sessionId);
                    break;
                case 13:
                    ReadFrameReplacement(payload, sessionId);
                    break;
                default:
                    throw new InvalidDataException("Unknown AWSP message type: " + type + ".");
            }
        }

        private void ReadHeader(byte[] payload)
        {
            string json = Encoding.UTF8.GetString(payload);
            int protocolVersion, sampleRate, bw, bh, edgeThickness;
            string paletteFormat, frameFormat, edgeFormat;
            bool fullResolutionZoom;
            if (!TryGetJsonInt(json, "protocol_version", out protocolVersion) ||
                (protocolVersion != 2 && protocolVersion != 3 && protocolVersion != 4 && protocolVersion != 5 && protocolVersion != 6) ||
                !TryGetJsonInt(json, "sample_rate", out sampleRate) || sampleRate <= 0 ||
                !TryGetJsonString(json, "palette_format", out paletteFormat) || paletteFormat != "BGRA32" ||
                !TryGetJsonString(json, "frame_format", out frameFormat) || frameFormat != "Indexed8" ||
                !TryGetJsonString(json, "frame_edge_format", out edgeFormat) || edgeFormat != "BGRA32" ||
                !TryGetJsonInt(json, "frame_edge_thickness_px", out edgeThickness) || edgeThickness != 1 ||
                !TryGetJsonBool(json, "full_resolution_zoom", out fullResolutionZoom) ||
                !TryGetJsonInt(json, "background_width", out bw) ||
                !TryGetJsonInt(json, "background_height", out bh))
                throw new InvalidDataException("HEADER has no valid background dimensions.");

            // v6 adds measured bitrate metadata. Older previews remain valid and
            // simply leave the rate panel blank.
            string codecName = "";
            string bitrateBasis = "file";
            double streamRateRaw = -1.0;
            double fileRateRaw = -1.0;
            if (protocolVersion >= 6)
            {
                if (!TryGetJsonString(json, "codec_name", out codecName) ||
                    !TryGetJsonString(json, "bitrate_basis", out bitrateBasis) ||
                    !TryGetJsonDouble(json, "stream_bitrate_kbps", out streamRateRaw) ||
                    !TryGetJsonDouble(json, "file_bitrate_kbps", out fileRateRaw) ||
                    (bitrateBasis != "stream" && bitrateBasis != "packets" && bitrateBasis != "pcm" && bitrateBasis != "file") ||
                    streamRateRaw < -1.0 || streamRateRaw > 10000000.0 ||
                    fileRateRaw < -1.0 || fileRateRaw > 10000000.0)
                    throw new InvalidDataException("HEADER contains invalid bitrate metadata.");
            }

            Match rect = Regex.Match(json, "\\\"plot_rect\\\"\\s*:\\s*\\{([^}]*)\\}");
            if (!rect.Success ||
                !TryGetJsonInt(rect.Groups[1].Value, "x", out _plotX) ||
                !TryGetJsonInt(rect.Groups[1].Value, "y", out _plotY) ||
                !TryGetJsonInt(rect.Groups[1].Value, "width", out _plotWidth) ||
                !TryGetJsonInt(rect.Groups[1].Value, "height", out _plotHeight))
                throw new InvalidDataException("HEADER has no valid plot_rect.");

            Match guideRect = Regex.Match(json, "\\\"guide_rect\\\"\\s*:\\s*\\{([^}]*)\\}");
            if (!guideRect.Success ||
                !TryGetJsonDouble(guideRect.Groups[1].Value, "x", out _baseGuidePlotX) ||
                !TryGetJsonDouble(guideRect.Groups[1].Value, "y", out _baseGuidePlotY) ||
                !TryGetJsonDouble(guideRect.Groups[1].Value, "width", out _baseGuidePlotWidth) ||
                !TryGetJsonDouble(guideRect.Groups[1].Value, "height", out _baseGuidePlotHeight))
                throw new InvalidDataException("HEADER has no valid guide_rect.");

            if (bw <= 0 || bh <= 0 || bw > 20000 || bh > 20000 ||
                _plotX < 1 || _plotY < 1 || _plotWidth <= 0 || _plotHeight <= 0 ||
                _plotX + _plotWidth >= bw || _plotY + _plotHeight >= bh ||
                !IsValidGuideRect(_baseGuidePlotX, _baseGuidePlotY, _baseGuidePlotWidth,
                                  _baseGuidePlotHeight, bw, bh))
                throw new InvalidDataException("HEADER contains invalid bitmap or plot dimensions.");

            bool edgeRequired;
            if (!TryGetJsonBool(json, "frame_edge_required", out edgeRequired) || !edgeRequired)
                throw new InvalidDataException("This receiver requires FRAME_EDGE support.");

            _guidePlotX = _baseGuidePlotX;
            _guidePlotY = _baseGuidePlotY;
            _guidePlotWidth = _baseGuidePlotWidth;
            _guidePlotHeight = _baseGuidePlotHeight;
            _protocolVersion = protocolVersion;
            _sampleRate = sampleRate;
            _codecName = codecName;
            _bitrateBasis = bitrateBasis;
            _streamBitrateKbps = streamRateRaw > 0.0 ? (double?)streamRateRaw : null;
            _fileBitrateKbps = fileRateRaw > 0.0 ? (double?)fileRateRaw : null;
            _backgroundWidth = bw;
            _backgroundHeight = bh;
            _fullResolutionZoomSupported = fullResolutionZoom;
            _headerRead = true;
            DispatchUi(UpdateBitrateStatus, Volatile.Read(ref _sessionGeneration));
        }

        private void UpdateBitrateStatus()
        {
            if (_bitrateStatusText == null) return;
            var parts = new List<string>();
            if (_streamBitrateKbps.HasValue)
            {
                bool isPcm = _bitrateBasis == "pcm" || (_codecName ?? "").StartsWith("pcm_", StringComparison.OrdinalIgnoreCase);
                string label = isPcm ? "PCM" : "Stream avg";
                parts.Add(label + " " + _streamBitrateKbps.Value.ToString("0.#", CultureInfo.InvariantCulture) + " kbps");
            }
            else if (_fileBitrateKbps.HasValue)
            {
                parts.Add("File avg " + _fileBitrateKbps.Value.ToString("0.#", CultureInfo.InvariantCulture) + " kbps");
            }
            _bitrateStatusText.Text = string.Join("  ·  ", parts);
            string bitrateTooltip = BuildBitrateTooltip();
            // An empty tooltip string is shown by WPF as a small empty frame; disable it instead.
            _bitrateStatusText.ToolTip = string.IsNullOrWhiteSpace(bitrateTooltip) ? null : bitrateTooltip;
            _bitrateStatusText.Foreground = Theme.Brush("TextDim");
        }

        private string BuildBitrateTooltip()
        {
            var lines = new List<string>();
            if (!string.IsNullOrWhiteSpace(_codecName)) lines.Add("Codec: " + _codecName);
            if (_streamBitrateKbps.HasValue)
            {
                bool isPcm = _bitrateBasis == "pcm" || (_codecName ?? "").StartsWith("pcm_", StringComparison.OrdinalIgnoreCase);
                string rateDescription = isPcm
                    ? "Calculated PCM data rate: "
                    : (_bitrateBasis == "packets"
                        ? "Audio-stream average calculated from packet sizes: "
                        : "Measured audio-stream average: ");
                lines.Add(rateDescription + _streamBitrateKbps.Value.ToString("0.0", CultureInfo.InvariantCulture) + " kbps");
            }
            if (_fileBitrateKbps.HasValue)
                lines.Add("Whole-file average (includes container metadata): " +
                    _fileBitrateKbps.Value.ToString("0.0", CultureInfo.InvariantCulture) + " kbps");
            return string.Join(Environment.NewLine, lines);
        }

        private void ReadBackground(byte[] payload, int sessionId)
        {
            if (!_headerRead || _backgroundWidth <= 0 || _backgroundHeight <= 0 || _palette == null)
                throw new InvalidDataException("BACKGROUND arrived before HEADER or PALETTE.");
            long expected = 8L + (long)_backgroundWidth * _backgroundHeight * 4L;
            if (expected != payload.Length)
                throw new InvalidDataException("BACKGROUND size does not match its dimensions.");

            byte[] pixels = new byte[payload.Length - 8];
            Buffer.BlockCopy(payload, 8, pixels, 0, pixels.Length);
            DispatchUi(() =>
            {
                var bitmap = new WriteableBitmap(_backgroundWidth, _backgroundHeight,
                    96, 96, PixelFormats.Bgra32, null);
                bitmap.WritePixels(new Int32Rect(0, 0, _backgroundWidth, _backgroundHeight),
                    pixels, _backgroundWidth * 4, 0);
                _bitmap = bitmap;
                _image.Source = bitmap;
                if (_dropTarget != null) _dropTarget.SetEmptyStateVisible(false);
                SetImageHostSize(_backgroundWidth, _backgroundHeight);
                RefreshFrequencyGuideLines();
                UpdatePreviewToolbarStates();
                if (_fitToWindow) FitImageToWindow();
                else if (_zoomFactor > 1.001 && _fullResolutionZoomSupported)
                    RequestFullResolutionView();
            }, sessionId);
        }

        private void ReadFrame(byte[] payload, int sessionId)
        {
            if (_palette == null || _bitmap == null || _finalFrameReceived)
                throw new InvalidDataException("FRAME arrived before PALETTE/BACKGROUND or after the final FRAME.");
            if (payload.Length < 12)
                throw new InvalidDataException("FRAME payload is shorter than its prefix.");

            uint sequence = ReadUInt32(payload, 0);
            byte progress = payload[4];
            byte flags = payload[5];
            ushort reserved = ReadUInt16(payload, 6);
            uint filled = ReadUInt32(payload, 8);
            if (reserved != 0 || (flags & 0xFE) != 0 || filled == 0 || filled > _plotWidth || progress > 100)
                throw new InvalidDataException("FRAME prefix contains invalid values.");
            if ((int)sequence != _lastFrameSequence + 1)
                throw new InvalidDataException("FRAME sequence is not consecutive.");

            long expected = 12L + (long)_plotHeight * filled;
            if (expected != payload.Length)
                throw new InvalidDataException("FRAME data length does not match the plot dimensions.");

            int pixelCount = checked(_plotHeight * (int)filled);
            byte[] bgra = new byte[checked(pixelCount * 4)];
            int sourceOffset = 12;
            for (int i = 0, dst = 0; i < pixelCount; i++, dst += 4)
            {
                int paletteOffset = payload[sourceOffset + i] * 4;
                bgra[dst] = _palette[paletteOffset];
                bgra[dst + 1] = _palette[paletteOffset + 1];
                bgra[dst + 2] = _palette[paletteOffset + 2];
                bgra[dst + 3] = _palette[paletteOffset + 3];
            }

            int width = (int)filled;
            _lastAnalysisProgress = progress;
            DispatchUi(() =>
            {
                _bitmap.WritePixels(new Int32Rect(_plotX, _plotY, width, _plotHeight),
                    bgra, width * 4, 0);
                if (!_fullResolutionViewPending)
                {
                    ShowPreviewProgress(false, progress);
                }
            }, sessionId);

            _lastFrameSequence = (int)sequence;
            if ((flags & 1) != 0)
            {
                if (progress != 100 || filled != _plotWidth)
                    throw new InvalidDataException("Final FRAME must cover the complete plot at 100%.");
                _finalFrameReceived = true;
                _finalFrameSequence = (int)sequence;
            }
        }

        private void ReadFrameReplacement(byte[] payload, int sessionId)
        {
            if (!_finalFrameReceived || !_edgeReceived || _palette == null || _bitmap == null)
                throw new InvalidDataException("FRAME_REPLACEMENT arrived before the original final frame.");
            if (payload.Length < 12)
                throw new InvalidDataException("FRAME_REPLACEMENT payload is shorter than its prefix.");

            uint sequence = ReadUInt32(payload, 0);
            byte progress = payload[4];
            byte flags = payload[5];
            ushort reserved = ReadUInt16(payload, 6);
            uint filled = ReadUInt32(payload, 8);
            if (reserved != 0 || flags != 1 || progress != 100 || filled != _plotWidth ||
                (int)sequence != _lastFrameSequence + 1)
                throw new InvalidDataException("FRAME_REPLACEMENT prefix is invalid.");

            long expected = 12L + (long)_plotHeight * filled;
            if (expected != payload.Length)
                throw new InvalidDataException("FRAME_REPLACEMENT data length does not match the plot dimensions.");

            int pixelCount = checked(_plotHeight * (int)filled);
            byte[] bgra = new byte[checked(pixelCount * 4)];
            int sourceOffset = 12;
            for (int i = 0, dst = 0; i < pixelCount; i++, dst += 4)
            {
                int paletteOffset = payload[sourceOffset + i] * 4;
                bgra[dst] = _palette[paletteOffset];
                bgra[dst + 1] = _palette[paletteOffset + 1];
                bgra[dst + 2] = _palette[paletteOffset + 2];
                bgra[dst + 3] = _palette[paletteOffset + 3];
            }

            DispatchUi(() =>
            {
                _bitmap.WritePixels(new Int32Rect(_plotX, _plotY, _plotWidth, _plotHeight),
                    bgra, _plotWidth * 4, 0);
                _averageUpdatePending = false;
                if (_zoomFactor <= 1.001)
                    _image.Source = _bitmap;
                if (_gotDone)
                    ShowPreviewStatus(_zoomUnavailable ? _zoomUnavailableText : _finishedText);
                else
                    ShowPreviewProgress(false, _lastAnalysisProgress);
                UpdatePreviewToolbarStates();
            }, sessionId);
            _lastFrameSequence = (int)sequence;
        }

        private void ReadFrameEdge(byte[] payload, int sessionId)
        {
            if (!_finalFrameReceived || _edgeReceived)
                throw new InvalidDataException("FRAME_EDGE must follow the final FRAME exactly once.");
            if (payload.Length < 4)
                throw new InvalidDataException("FRAME_EDGE payload is too short.");
            uint sequence = ReadUInt32(payload, 0);
            if ((int)sequence != _finalFrameSequence)
                throw new InvalidDataException("FRAME_EDGE sequence does not match the final FRAME.");

            int edgeWidth = _plotWidth + 2;
            int edgePixels = checked(edgeWidth * 2 + _plotHeight * 2);
            int expected = checked(4 + edgePixels * 4);
            if (payload.Length != expected)
                throw new InvalidDataException("FRAME_EDGE size does not match the plot dimensions.");

            int topOffset = 4;
            int bottomOffset = topOffset + edgeWidth * 4;
            int leftOffset = bottomOffset + edgeWidth * 4;
            int rightOffset = leftOffset + _plotHeight * 4;
            DispatchUi(() =>
            {
                _bitmap.WritePixels(new Int32Rect(_plotX - 1, _plotY - 1, edgeWidth, 1),
                    payload, edgeWidth * 4, topOffset);
                _bitmap.WritePixels(new Int32Rect(_plotX - 1, _plotY + _plotHeight, edgeWidth, 1),
                    payload, edgeWidth * 4, bottomOffset);
                _bitmap.WritePixels(new Int32Rect(_plotX - 1, _plotY, 1, _plotHeight),
                    payload, 4, leftOffset);
                _bitmap.WritePixels(new Int32Rect(_plotX + _plotWidth, _plotY, 1, _plotHeight),
                    payload, 4, rightOffset);
                if (_averageUpdatePending)
                {
                    _averageUpdatePending = false;
                    UpdatePreviewToolbarStates();
                }
            }, sessionId);
            _edgeReceived = true;
        }

        private void ReadFullResolutionViewStarted(byte[] payload, int sessionId)
        {
            if (!_fullResolutionZoomSupported || payload.Length != 8)
                throw new InvalidDataException("FULL_RESOLUTION_RENDER_STARTED must contain an 8-byte request prefix.");

            uint requestId = ReadUInt32(payload, 0);
            float requestedScale = BitConverter.ToSingle(payload, 4);
            if (float.IsNaN(requestedScale) || float.IsInfinity(requestedScale) ||
                requestedScale <= 1.0f || requestedScale > 4.0f)
                throw new InvalidDataException("FULL_RESOLUTION_RENDER_STARTED contains an invalid scale.");
            if ((int)requestId != _latestViewRequestId)
                return;

            DispatchUi(() =>
            {
                if (_closing || (int)requestId != _latestViewRequestId) return;
                _fullResolutionViewPending = true;
                BeginFullResolutionRender(requestedScale);
                UpdatePreviewToolbarStates();
            }, sessionId);
        }

        private void ReadFullResolutionZoomUnavailable(byte[] payload, int sessionId)
        {
            if (payload.Length > 4096)
                throw new InvalidDataException("FULL_RESOLUTION_ZOOM_UNAVAILABLE message is too large.");

            // The optional raw STFT cache can fail to create or run out of disk
            // space after preview has started.  Keep the base preview alive and
            // fall back to normal bitmap scaling instead of treating this as a
            // fatal protocol error.
            DispatchUi(() =>
            {
                if (_closing) return;
                _fullResolutionZoomSupported = false;
                _fullResolutionViewPending = false;
                _zoomUnavailable = true;
                // AW keeps the reduction the session started with (see disable_preview_zoom).
                _averageModeEnabled = _sessionStartedAverage;
                _averageUpdatePending = false;
                UpdateAverageModeControls();
                _latestViewRequestId = Interlocked.Increment(ref _nextViewRequestId);
                ShowBaseBitmap();
                if (_gotDone)
                    ShowPreviewStatus(_zoomUnavailableText);
                else
                    ShowPreviewProgress(false, _lastAnalysisProgress);
                UpdatePreviewToolbarStates();
            }, sessionId);
        }

        private void ReadFullResolutionView(byte[] payload, int sessionId)
        {
            if (!_fullResolutionZoomSupported || payload.Length < 32)
                throw new InvalidDataException("FULL_RESOLUTION_VIEW arrived without capability or a valid header.");

            uint requestId = ReadUInt32(payload, 0);
            uint width = ReadUInt32(payload, 4);
            uint height = ReadUInt32(payload, 8);
            float renderedScale = BitConverter.ToSingle(payload, 12);
            double guideX = BitConverter.ToSingle(payload, 16);
            double guideY = BitConverter.ToSingle(payload, 20);
            double guideWidth = BitConverter.ToSingle(payload, 24);
            double guideHeight = BitConverter.ToSingle(payload, 28);
            if (width == 0 || height == 0 || width > 12000 || height > 12000 ||
                float.IsNaN(renderedScale) || float.IsInfinity(renderedScale) ||
                renderedScale <= 1.0f || renderedScale > 4.0f ||
                !IsValidGuideRect(guideX, guideY, guideWidth, guideHeight, width, height))
                throw new InvalidDataException("FULL_RESOLUTION_VIEW contains invalid dimensions, scale or guide geometry.");

            long expected = 32L + (long)width * height * 4L;
            if (expected != payload.Length)
                throw new InvalidDataException("FULL_RESOLUTION_VIEW byte count does not match its dimensions.");
            if ((int)requestId != _latestViewRequestId)
                return;

            byte[] pixels = new byte[payload.Length - 32];
            Buffer.BlockCopy(payload, 32, pixels, 0, pixels.Length);
            BitmapSource bitmap = BitmapSource.Create((int)width, (int)height,
                96, 96, PixelFormats.Bgra32, null, pixels, checked((int)width * 4));
            bitmap.Freeze();

            DispatchUi(() =>
            {
                if (_closing || (int)requestId != _latestViewRequestId) return;
                _fullResolutionViewPending = false;
                _averageUpdatePending = false;
                _renderedZoomFactor = renderedScale;
                _guidePlotX = guideX;
                _guidePlotY = guideY;
                _guidePlotWidth = guideWidth;
                _guidePlotHeight = guideHeight;
                _image.Source = bitmap;
                SetImageHostSize(width, height);
                if (_gotDone)
                    ShowPreviewStatus(_zoomUnavailable ? _zoomUnavailableText : _finishedText);
                else
                    ShowPreviewProgress(false, _lastAnalysisProgress);
                UpdatePreviewToolbarStates();
                double transform = _zoomFactor / Math.Max(1.0, _renderedZoomFactor);
                _imageScale.ScaleX = transform;
                _imageScale.ScaleY = transform;
                RefreshFrequencyGuideLines();
            }, sessionId);
        }

        private void DispatchUi(Action action, int sessionId)
        {
            if (_closing || Dispatcher.HasShutdownStarted ||
                sessionId != Volatile.Read(ref _sessionGeneration)) return;
            try
            {
                Dispatcher.Invoke(new Action(() =>
                {
                    if (!_closing && sessionId == Volatile.Read(ref _sessionGeneration))
                        action();
                }));
            }
            catch (InvalidOperationException) { if (!_closing && sessionId == Volatile.Read(ref _sessionGeneration)) throw; }
            catch (TaskCanceledException) { if (!_closing && sessionId == Volatile.Read(ref _sessionGeneration)) throw; }
        }

        private void SetFailure(string message, int sessionId)
        {
            DispatchUi(() =>
            {
                ShowPreviewStatus(_failedText + " " + (message ?? ""));
                UpdatePreviewToolbarStates();
            }, sessionId);
        }

        private void SetStatus(string value)
        {
            if (_closing || Dispatcher.HasShutdownStarted) return;
            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!_closing) ShowPreviewStatus(value ?? "");
                }));
            }
            catch { }
        }

        private static bool ReadExactly(Stream stream, byte[] buffer, int offset, int count, bool allowCleanEof)
        {
            int read = 0;
            while (read < count)
            {
                int n = stream.Read(buffer, offset + read, count - read);
                if (n <= 0)
                {
                    if (read == 0 && allowCleanEof) return false;
                    throw new EndOfStreamException("Unexpected end of AWSP stream.");
                }
                read += n;
            }
            return true;
        }

        private static uint ReadUInt32(byte[] bytes, int offset)
        {
            return (uint)(bytes[offset] |
                (bytes[offset + 1] << 8) |
                (bytes[offset + 2] << 16) |
                (bytes[offset + 3] << 24));
        }

        private static ushort ReadUInt16(byte[] bytes, int offset)
        {
            return (ushort)(bytes[offset] | (bytes[offset + 1] << 8));
        }

        private static bool TryGetJsonInt(string json, string name, out int value)
        {
            Match m = Regex.Match(json, "\\\"" + Regex.Escape(name) + "\\\"\\s*:\\s*(-?\\d+)");
            return int.TryParse(m.Success ? m.Groups[1].Value : "", NumberStyles.Integer,
                CultureInfo.InvariantCulture, out value);
        }

        private static bool TryGetJsonDouble(string json, string name, out double value)
        {
            Match m = Regex.Match(json, "\\\"" + Regex.Escape(name) + "\\\"\\s*:\\s*([+-]?(?:\\d+(?:\\.\\d*)?|\\.\\d+)(?:[eE][+-]?\\d+)?)");
            return double.TryParse(m.Success ? m.Groups[1].Value : "", NumberStyles.Float,
                CultureInfo.InvariantCulture, out value) && !double.IsNaN(value) && !double.IsInfinity(value);
        }

        private static bool IsValidGuideRect(double x, double y, double width, double height,
                                             double imageWidth, double imageHeight)
        {
            return !double.IsNaN(x) && !double.IsInfinity(x) &&
                   !double.IsNaN(y) && !double.IsInfinity(y) &&
                   !double.IsNaN(width) && !double.IsInfinity(width) &&
                   !double.IsNaN(height) && !double.IsInfinity(height) &&
                   x >= 0.0 && y >= 0.0 && width > 0.0 && height > 0.0 &&
                   x + width <= imageWidth + 1.0 && y + height <= imageHeight + 1.0;
        }

        private static bool TryGetJsonString(string json, string name, out string value)
        {
            string pattern = "\"" + Regex.Escape(name) + "\"\\s*:\\s*\"([^\"]*)\"";
            Match m = Regex.Match(json, pattern);
            value = m.Success ? m.Groups[1].Value : "";
            return m.Success;
        }

        private static bool TryGetJsonBool(string json, string name, out bool value)
        {
            Match m = Regex.Match(json, "\\\"" + Regex.Escape(name) + "\\\"\\s*:\\s*(true|false)",
                RegexOptions.IgnoreCase);
            if (!m.Success) { value = false; return false; }
            return bool.TryParse(m.Groups[1].Value, out value);
        }
    }
}
