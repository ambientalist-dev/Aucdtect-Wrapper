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
    // MainWindow (partial): launcher settings (.ini) and the settings dialog.
    public partial class MainWindow
    {
        private void LoadSettings()
        {
            loadingSettings = true;
            bool iniSpectroAll = false, iniSpectroOnly = false, iniNoFiles = false, iniAuCDtectOnly = false;
            maxJobsOverride = 0;
            autoStart = false;
            optimizePng = false;
            warmPoolLog = false;
            trackInfoLog = false;
            tempDirectoryOverride = "";
            takcPath = "";
            showRowSeparators = true;
            reportTheme = "Dark";
            logFormat = "Html";
            lastAddPath = "";
            try
            {
                if (File.Exists(settingsFile))
                {
                    foreach (string line in File.ReadAllLines(settingsFile))
                    {
                        int eqPos = line.IndexOf('=');
                        if (eqPos <= 0) continue;
                        string key = line.Substring(0, eqPos).Trim();
                        string value = line.Substring(eqPos + 1).Trim();
                        if (string.Equals(key, "Language", StringComparison.OrdinalIgnoreCase))
                            uiLanguage = LanguageCodes.Contains(value.ToLowerInvariant()) ? value.ToLowerInvariant() : "en";
                        else if (string.Equals(key, "SpectroAll", StringComparison.OrdinalIgnoreCase))
                            iniSpectroAll = value == "1";
                        else if (string.Equals(key, "SpectroOnly", StringComparison.OrdinalIgnoreCase))
                            iniSpectroOnly = value == "1";
                        else if (string.Equals(key, "NoFiles", StringComparison.OrdinalIgnoreCase))
                            iniNoFiles = value == "1";
                        else if (string.Equals(key, "AuCDtectOnly", StringComparison.OrdinalIgnoreCase))
                            iniAuCDtectOnly = value == "1";
                        else if (string.Equals(key, "WindowLeft", StringComparison.OrdinalIgnoreCase))
                        {
                            if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double l))
                                savedLeft = l;
                        }
                        else if (string.Equals(key, "WindowTop", StringComparison.OrdinalIgnoreCase))
                        {
                            if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double t))
                                savedTop = t;
                        }
                        else if (string.Equals(key, "WindowWidth", StringComparison.OrdinalIgnoreCase))
                        {
                            if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double w))
                                savedWidth = w;
                        }
                        else if (string.Equals(key, "WindowHeight", StringComparison.OrdinalIgnoreCase))
                        {
                            if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double h))
                                savedHeight = h;
                        }
                        else if (string.Equals(key, "ColIndexWidth", StringComparison.OrdinalIgnoreCase))
                        {
                            if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double cw))
                                savedIndexColWidth = cw;
                        }
                        else if (string.Equals(key, "ColResultWidth", StringComparison.OrdinalIgnoreCase))
                        {
                            if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double cw))
                                savedResultColWidth = cw;
                        }
                        else if (string.Equals(key, "RowSeparators", StringComparison.OrdinalIgnoreCase))
                        {
                            showRowSeparators = value != "0";
                        }
                        else if (string.Equals(key, "AutoStart", StringComparison.OrdinalIgnoreCase))
                        {
                            autoStart = value != "0";
                        }
                        else if (string.Equals(key, "OptimizePng", StringComparison.OrdinalIgnoreCase))
                        {
                            optimizePng = value == "1";
                        }
                        else if (string.Equals(key, "WarmPoolLog", StringComparison.OrdinalIgnoreCase))
                        {
                            warmPoolLog = value == "1";
                        }
                        else if (string.Equals(key, "TrackInfoLog", StringComparison.OrdinalIgnoreCase))
                        {
                            trackInfoLog = value == "1";
                        }
                        else if (string.Equals(key, "TempDirectory", StringComparison.OrdinalIgnoreCase))
                        {
                            tempDirectoryOverride = value;
                        }
                        else if (string.Equals(key, "TakcPath", StringComparison.OrdinalIgnoreCase))
                        {
                            takcPath = value;
                        }
                        else if (string.Equals(key, "FontFamily", StringComparison.OrdinalIgnoreCase))
                        {
                            uiFontFamily = NormalizeFontFamily(value);
                        }
                        else if (string.Equals(key, "FontBold", StringComparison.OrdinalIgnoreCase))
                        {
                            uiFontBold = value == "1";
                        }
                        else if (string.Equals(key, "FontSize", StringComparison.OrdinalIgnoreCase))
                        {
                            if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double fs))
                                uiFontSize = NormalizeFontSize(fs);
                        }
                        else if (string.Equals(key, "LogFormat", StringComparison.OrdinalIgnoreCase))
                        {
                            logFormat = string.Equals(value, "Txt", StringComparison.OrdinalIgnoreCase) ? "Txt" : "Html";
                        }
                        else if (string.Equals(key, "LastAddPath", StringComparison.OrdinalIgnoreCase))
                        {
                            lastAddPath = value;
                        }
                        else if (string.Equals(key, "ReportTheme", StringComparison.OrdinalIgnoreCase))
                        {
                            reportTheme = string.Equals(value, "Light", StringComparison.OrdinalIgnoreCase) ? "Light" : "Dark";
                        }
                        else if (string.Equals(key, "MaxJobs", StringComparison.OrdinalIgnoreCase))
                        {
                            // Hidden manual cap; the old "Jobs=" key is ignored.
                            if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int mj) && mj > 0)
                                maxJobsOverride = mj;
                        }
                    }
                }
            }
            catch { }
            finally { loadingSettings = false; }

            // The four flags in the ini are read as one mode. If a hand-edited ini
            // sets several, the most restrictive wins: NoFiles > SpectroOnly > AuCDtectOnly > SpectroAll.
            RunMode mode = iniNoFiles ? RunMode.NoFiles
                         : iniSpectroOnly ? RunMode.SpectroOnly
                         : iniAuCDtectOnly ? RunMode.AuCDtectOnly
                         : iniSpectroAll ? RunMode.SpectroAll
                         : RunMode.Normal;
            loadingSettings = true;
            try
            {
                modeCombo.SelectedIndex = (int)mode;
            }
            finally { loadingSettings = false; }

            RestoreColumnWidths();
            RestoreWindowPosition();
            ApplyRowSeparators();
        }

        // Upper bound for a restored column width (guards against a hand-edited ini).
        private const double MaxRestoredColumnWidth = 2000;

        private static bool IsUsableWidth(double? w)
        {
            return w != null && !double.IsNaN(w.Value) && !double.IsInfinity(w.Value);
        }

        private void RestoreColumnWidths()
        {
            adjustingColumns = true;
            try
            {
                if (IsUsableWidth(savedIndexColWidth))
                    indexColumn.Width = Math.Min(MaxRestoredColumnWidth, Math.Max(IndexColumnMinWidth, savedIndexColWidth.Value));
                if (IsUsableWidth(savedResultColWidth))
                    resultColumn.Width = Math.Min(MaxRestoredColumnWidth, Math.Max(ResultColumnMinWidth, savedResultColWidth.Value));
                else
                    resultColumn.Width = Math.Max(resultColumn.Width, ResultColumnMinWidth);
            }
            finally { adjustingColumns = false; }

            // The File column takes the remainder (re-run once the list is laid out).
            ResizeFileNameColumn(listView);
        }

        // Window position and size
        private void RestoreWindowPosition()
        {
            double vl = SystemParameters.VirtualScreenLeft;
            double vt = SystemParameters.VirtualScreenTop;
            double vw = SystemParameters.VirtualScreenWidth;
            double vh = SystemParameters.VirtualScreenHeight;
            double vr = vl + vw;
            double vb = vt + vh;

            // Size first (the visibility check depends on it); clamp to the window minimum and the virtual screen.
            if (IsUsableWidth(savedWidth) && IsUsableWidth(savedHeight))
            {
                Width = Math.Max(MinWidth, Math.Min(savedWidth.Value, Math.Max(vw, MinWidth)));
                Height = Math.Max(MinHeight, Math.Min(savedHeight.Value, Math.Max(vh, MinHeight)));
            }

            if (!IsUsableWidth(savedLeft) || !IsUsableWidth(savedTop))
            {
                // First launch (nothing saved yet): center on the primary screen.
                WindowStartupLocation = WindowStartupLocation.CenterScreen;
                return;
            }

            double left = savedLeft.Value, top = savedTop.Value;

            // Keep the title bar reachable: if no corner is on the virtual screen, center on the primary one.
            bool visible =
                left + Width > vl + MinVisibleMargin &&
                left < vr - MinVisibleMargin &&
                top >= vt - 1 &&
                top < vb - MinVisibleMargin;

            if (!visible)
            {
                WindowStartupLocation = WindowStartupLocation.CenterScreen;
                return;
            }

            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = left;
            Top = top;
        }

        // Normal: current bounds. Maximized/minimized: RestoreBounds.
        private void CaptureWindowPosition()
        {
            Rect b = WindowState == WindowState.Normal
                ? new Rect(Left, Top, Width, Height)
                : RestoreBounds;
            if (b.IsEmpty ||
                double.IsNaN(b.Left) || double.IsNaN(b.Top) ||
                double.IsInfinity(b.Left) || double.IsInfinity(b.Top) ||
                double.IsNaN(b.Width) || double.IsNaN(b.Height) ||
                b.Width <= 0 || b.Height <= 0) return;
            savedLeft = b.Left;
            savedTop = b.Top;
            savedWidth = b.Width;
            savedHeight = b.Height;
        }

        private static bool TryWriteSettingsFile(string targetPath, List<string> lines, out Exception error)
        {
            error = null;
            string tempPath = null;
            try
            {
                string directory = Path.GetDirectoryName(targetPath);
                if (string.IsNullOrEmpty(directory))
                    throw new IOException("The settings directory is unavailable.");

                Directory.CreateDirectory(directory);
                tempPath = targetPath + ".tmp." + Guid.NewGuid().ToString("N");
                File.WriteAllLines(tempPath, lines, new UTF8Encoding(true));

                if (File.Exists(targetPath))
                    File.Replace(tempPath, targetPath, null);
                else
                    File.Move(tempPath, targetPath);

                return true;
            }
            catch (Exception ex)
            {
                error = ex;
                if (tempPath != null)
                {
                    try { if (File.Exists(tempPath)) File.Delete(tempPath); }
                    catch { }
                }
                return false;
            }
        }

        private void SaveSettings()
        {
            try
            {
                // Keep the window bounds current when settings are written (only once shown; before that Left/Top are NaN).
                if (IsLoaded) CaptureWindowPosition();

                var lines = new List<string>
                {
                    "SpectroAll=" + (CurrentMode == RunMode.SpectroAll ? "1" : "0"),
                    "SpectroOnly=" + (CurrentMode == RunMode.SpectroOnly ? "1" : "0"),
                    "NoFiles=" + (CurrentMode == RunMode.NoFiles ? "1" : "0"),
                    "AuCDtectOnly=" + (CurrentMode == RunMode.AuCDtectOnly ? "1" : "0"),
                    "Theme=" + currentTheme,
                    "Language=" + (pendingUiLanguage ?? uiLanguage),
                    "ReportTheme=" + reportTheme,
                    "LogFormat=" + logFormat,
                    "RowSeparators=" + (showRowSeparators ? "1" : "0"),
                    "AutoStart=" + (autoStart ? "1" : "0"),
                    "OptimizePng=" + (optimizePng ? "1" : "0"),
                    "TempDirectory=" + (tempDirectoryOverride ?? ""),
                    "TakcPath=" + (takcPath ?? ""),
                    "FontFamily=" + NormalizeFontFamily(uiFontFamily),
                    "FontSize=" + NormalizeFontSize(uiFontSize).ToString("0.0", CultureInfo.InvariantCulture),
                    "FontBold=" + (uiFontBold ? "1" : "0")
                };
                if (!string.IsNullOrEmpty(lastAddPath))
                    lines.Add("LastAddPath=" + lastAddPath);
                // Written back only if the user put it in the ini by hand.
                if (maxJobsOverride > 0)
                    lines.Add("MaxJobs=" + maxJobsOverride.ToString(CultureInfo.InvariantCulture));
                // Hidden diagnostic key: written back only while it is on (missing and 0 both mean off).
                if (warmPoolLog)
                    lines.Add("WarmPoolLog=1");
                if (trackInfoLog)
                    lines.Add("TrackInfoLog=1");
                if (savedLeft != null && savedTop != null)
                {
                    lines.Add("WindowLeft=" + savedLeft.Value.ToString("R", CultureInfo.InvariantCulture));
                    lines.Add("WindowTop=" + savedTop.Value.ToString("R", CultureInfo.InvariantCulture));
                }
                if (savedWidth != null && savedHeight != null)
                {
                    lines.Add("WindowWidth=" + savedWidth.Value.ToString("R", CultureInfo.InvariantCulture));
                    lines.Add("WindowHeight=" + savedHeight.Value.ToString("R", CultureInfo.InvariantCulture));
                }
                if (indexColumn != null && !double.IsNaN(indexColumn.Width))
                    lines.Add("ColIndexWidth=" + indexColumn.Width.ToString("R", CultureInfo.InvariantCulture));
                if (resultColumn != null && !double.IsNaN(resultColumn.Width))
                    lines.Add("ColResultWidth=" + resultColumn.Width.ToString("R", CultureInfo.InvariantCulture));

                Exception firstError;
                Exception secondError;
                string preferredPath = string.IsNullOrEmpty(settingsFile) ? portableSettingsFile : settingsFile;

                if (string.Equals(preferredPath, appDataSettingsFile, StringComparison.OrdinalIgnoreCase))
                {
                    if (TryWriteSettingsFile(appDataSettingsFile, lines, out firstError))
                    {
                        settingsFile = appDataSettingsFile;
                        return;
                    }
                    if (TryWriteSettingsFile(portableSettingsFile, lines, out secondError))
                    {
                        settingsFile = portableSettingsFile;
                        try { if (File.Exists(appDataSettingsMarker)) File.Delete(appDataSettingsMarker); } catch { }
                        return;
                    }
                }
                else
                {
                    if (TryWriteSettingsFile(portableSettingsFile, lines, out firstError))
                    {
                        settingsFile = portableSettingsFile;
                        return;
                    }
                    if (TryWriteSettingsFile(appDataSettingsFile, lines, out secondError))
                    {
                        settingsFile = appDataSettingsFile;
                        try
                        {
                            Directory.CreateDirectory(appDataSettingsDirectory);
                            File.WriteAllText(appDataSettingsMarker, "AppData", new UTF8Encoding(false));
                        }
                        catch { } // Last-write time and the existing INI remain a recovery fallback.
                        return;
                    }
                }

                if (!settingsSaveWarningShown)
                {
                    settingsSaveWarningShown = true;
                    string message = L("Unable to save launcher settings:");
                    var errors = new List<string>();
                    if (firstError != null) errors.Add(firstError.Message);
                    if (secondError != null) errors.Add(secondError.Message);
                    if (errors.Count > 0) message += "\n\n" + string.Join(Environment.NewLine, errors);
                    LauncherMessageBox(this, message, AppTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
            catch (Exception ex)
            {
                if (!settingsSaveWarningShown)
                {
                    settingsSaveWarningShown = true;
                    LauncherMessageBox(this, L("Unable to save launcher settings:") + "\n\n" + ex.Message,
                        AppTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
        }

        // Settings dialog (gear button in the top bar).
        private void ShowSettingsDialog()
        {
            double labelColWidth = Math.Max(Math.Round(86.0 * uiFontSize / 13.0),
                MeasureTextWidth(new[] { L("Font"), L("Language"), L("Theme"), L("HTML log"), L("Report format"), L("Temp folder"), L("TAK decoder") }) + 16);
            Func<string, double, TextBlock> sectionHeader = (text, top) => new TextBlock
            {
                Text = text,
                FontWeight = FontWeights.SemiBold,
                Foreground = Theme.Brush("Text"),
                Margin = new Thickness(0, top, 0, 10)
            };

            var fontRow = new Grid { Margin = new Thickness(0, 0, 0, 10) };
            fontRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(labelColWidth) });
            fontRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var fontLabel = new TextBlock
            {
                Text = L("Font"),
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = Theme.Brush("TextDim")
            };
            Grid.SetColumn(fontLabel, 0);
            fontRow.Children.Add(fontLabel);

            var fontControls = new StackPanel { Orientation = Orientation.Horizontal };
            var fontCombo = new ComboBox
            {
                Width = 170,
                Height = ScaledControlHeight(28),
                VerticalAlignment = VerticalAlignment.Center,
                Background = Theme.Brush("Raised"),
                Foreground = Theme.Brush("Text"),
                BorderBrush = Theme.Brush("LineStrong"),
                FocusVisualStyle = modeCombo.FocusVisualStyle,
                Template = modeCombo.Template,
                ItemContainerStyle = modeCombo.ItemContainerStyle,
                ToolTip = L("Font of the launcher and tool windows")
            };
            foreach (string fontName in UiFontFamilies)
                fontCombo.Items.Add(fontName);
            fontCombo.Width = ComboWidthFor(UiFontFamilies, 170);
            fontCombo.SelectedItem = uiFontFamily;
            fontControls.Children.Add(fontCombo);

            var fontSizeCombo = new ComboBox
            {
                Width = 68,
                Height = ScaledControlHeight(28),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Background = Theme.Brush("Raised"),
                Foreground = Theme.Brush("Text"),
                BorderBrush = Theme.Brush("LineStrong"),
                FocusVisualStyle = modeCombo.FocusVisualStyle,
                Template = modeCombo.Template,
                ItemContainerStyle = modeCombo.ItemContainerStyle,
                ToolTip = L("Font size of the launcher and tool windows")
            };
            for (int halfPoint = 22; halfPoint <= 36; halfPoint++)
                fontSizeCombo.Items.Add((halfPoint / 2.0).ToString("0.#", CultureInfo.InvariantCulture));
            fontSizeCombo.SelectedItem = uiFontSize.ToString("0.#", CultureInfo.InvariantCulture);
            fontControls.Children.Add(fontSizeCombo);
            Grid.SetColumn(fontControls, 1);
            fontRow.Children.Add(fontControls);

            var languageRow = new Grid { Margin = new Thickness(0, 0, 0, 10) };
            languageRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(labelColWidth) });
            languageRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var languageLabel = new TextBlock
            {
                Text = L("Language"),
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = Theme.Brush("TextDim")
            };
            Grid.SetColumn(languageLabel, 0);
            languageRow.Children.Add(languageLabel);
            var languageCombo = new ComboBox
            {
                Width = 170, Height = ScaledControlHeight(28), VerticalAlignment = VerticalAlignment.Center,
                Background = Theme.Brush("Raised"), Foreground = Theme.Brush("Text"),
                BorderBrush = Theme.Brush("LineStrong"), FocusVisualStyle = modeCombo.FocusVisualStyle,
                Template = modeCombo.Template, ItemContainerStyle = modeCombo.ItemContainerStyle,
                ToolTip = L("Language")
            };
            foreach (string code in LanguageCodes) languageCombo.Items.Add(LanguageNames[code]);
            languageCombo.Width = ComboWidthFor(LanguageNames.Values, 170);
            languageCombo.SelectedItem = LanguageNames[pendingUiLanguage ?? uiLanguage];
            Grid.SetColumn(languageCombo, 1);
            languageRow.Children.Add(languageCombo);

            var themeRow = new Grid { Margin = new Thickness(0) };
            themeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(labelColWidth) });
            themeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var themeLabel = new TextBlock
            {
                Text = L("Theme"),
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = Theme.Brush("TextDim")
            };
            Grid.SetColumn(themeLabel, 0);
            themeRow.Children.Add(themeLabel);

            var themeCombo = new ComboBox
            {
                Width = 150,
                Height = ScaledControlHeight(28),
                VerticalAlignment = VerticalAlignment.Center,
                Background = Theme.Brush("Raised"),
                Foreground = Theme.Brush("Text"),
                BorderBrush = Theme.Brush("LineStrong"),
                FocusVisualStyle = modeCombo.FocusVisualStyle,
                Template = modeCombo.Template,
                ItemContainerStyle = modeCombo.ItemContainerStyle,
                ToolTip = L("Colour theme of the launcher window")
            };
            foreach (string themeName in Theme.Names)
                themeCombo.Items.Add(themeName);
            themeCombo.Width = ComboWidthFor(Theme.Names, 150);
            themeCombo.SelectedItem = currentTheme;
            Grid.SetColumn(themeCombo, 1);
            themeRow.Children.Add(themeCombo);

            var formatRow = new Grid { Margin = new Thickness(0, 0, 0, 10) };
            formatRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(labelColWidth) });
            formatRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var formatLabel = new TextBlock
            {
                Text = L("Report format"),
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = Theme.Brush("TextDim")
            };
            Grid.SetColumn(formatLabel, 0);
            formatRow.Children.Add(formatLabel);
            var formatCombo = new ComboBox
            {
                Width = 150,
                Height = ScaledControlHeight(28),
                VerticalAlignment = VerticalAlignment.Center,
                Background = Theme.Brush("Raised"),
                Foreground = Theme.Brush("Text"),
                BorderBrush = Theme.Brush("LineStrong"),
                FocusVisualStyle = modeCombo.FocusVisualStyle,
                Template = modeCombo.Template,
                ItemContainerStyle = modeCombo.ItemContainerStyle,
                IsEnabled = !isRunning,
                ToolTip = L("HTML report with colour theme, or a plain .txt canonical log with its SHA-256 line. One file per folder.")
            };
            formatCombo.Items.Add("HTML");
            formatCombo.Items.Add("TXT");
            formatCombo.SelectedItem = logFormat == "Txt" ? "TXT" : "HTML";
            Grid.SetColumn(formatCombo, 1);
            formatRow.Children.Add(formatCombo);

            var reportRow = new Grid { Margin = new Thickness(0) };
            reportRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(labelColWidth) });
            reportRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var reportLabel = new TextBlock
            {
                Text = L("HTML log"),
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = Theme.Brush("TextDim")
            };
            Grid.SetColumn(reportLabel, 0);
            reportRow.Children.Add(reportLabel);

            var reportCombo = new ComboBox
            {
                Width = 150,
                Height = ScaledControlHeight(28),
                VerticalAlignment = VerticalAlignment.Center,
                Background = Theme.Brush("Raised"),
                Foreground = Theme.Brush("Text"),
                BorderBrush = Theme.Brush("LineStrong"),
                FocusVisualStyle = modeCombo.FocusVisualStyle,
                Template = modeCombo.Template,
                ItemContainerStyle = modeCombo.ItemContainerStyle,
                IsEnabled = !isRunning,
                ToolTip = L("Colour theme of the HTML report written next to the audio files")
            };
            reportCombo.Items.Add("Dark");
            reportCombo.Items.Add("Light");
            reportCombo.SelectedItem = reportTheme;
            Grid.SetColumn(reportCombo, 1);
            reportRow.Children.Add(reportCombo);

            var rowSepCheck = new CheckBox
            {
                Style = dialogCheckBoxStyle,
                Content = WrapCheckContent(L("Separator lines between tracks")),
                IsChecked = showRowSeparators,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 12, 0, 0)
            };

            var boldCheck = new CheckBox
            {
                Style = dialogCheckBoxStyle,
                Content = L("Bold font"),
                IsChecked = uiFontBold,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 12, 0, 0)
            };

            var autoStartCheck = new CheckBox
            {
                Style = dialogCheckBoxStyle,
                Content = WrapCheckContent(L("Start analysis right after adding a folder or files")),
                IsChecked = autoStart,
                IsEnabled = !isRunning,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 12, 0, 0),
                ToolTip = L("Off: added folders and files wait for the Start analysis button")
            };

            var optimizePngCheck = new CheckBox
            {
                Style = dialogCheckBoxStyle,
                Content = WrapCheckContent(L("PNG optimization via oxipng (no quality loss)")),
                IsChecked = optimizePng,
                IsEnabled = !isRunning,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 12, 0, 0),
                ToolTip = L("Reduces PNG file size but slows export. Recommended for archiving.")
            };

            // Keep the report note bounded so long translations wrap without widening the dialog.
            Func<string, double, TextBlock> hint = (text, top) =>
            {
                var tb = new TextBlock
                {
                    Text = text,
                    Foreground = Theme.Brush("TextDim"),
                    FontSize = ScaledFontSize(12),
                    TextWrapping = TextWrapping.Wrap,
                    Width = Math.Round(390.0 * Math.Max(1.0, uiFontSize / 13.0)),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Margin = new Thickness(0, top, 0, 0)
                };
                return tb;
            };
            var reportHint = hint(L("Colours of the next HTML report."), 6);
            // The colour theme only applies to the HTML report.
            Action syncReportControls = () =>
            {
                bool html = (formatCombo.SelectedItem as string) != "TXT";
                reportCombo.IsEnabled = html && !isRunning;
                reportHint.Opacity = html ? 1.0 : 0.5;
            };
            formatCombo.SelectionChanged += (s0, e0) => syncReportControls();
            syncReportControls();

            // The folder/tool paths are intentionally presented as compact status rows.
            // Users change a path through a picker; a per-row Reset clears only that override.
            string originalTempDirectory = tempDirectoryOverride ?? "";
            string originalTakcPath = takcPath ?? "";
            string pendingTempDirectory = originalTempDirectory;
            string pendingTakcPath = originalTakcPath;

            var foldersToolsHeader = new TextBlock
            {
                Foreground = Theme.Brush("Text"),
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 20, 0, 10),
                VerticalAlignment = VerticalAlignment.Center
            };
            foldersToolsHeader.Inlines.Add(new Run(L("Folders and tools"))
            {
                FontWeight = FontWeights.SemiBold
            });
            foldersToolsHeader.Inlines.Add(new Run("  " + L("optional, defaults are fine"))
            {
                FontWeight = FontWeights.Normal,
                FontSize = ScaledFontSize(11),
                Foreground = Theme.Brush("TextDim")
            });

            Func<TextBlock, Border> makePathStatus = statusText => new Border
            {
                Width = Math.Round(190.0 * uiFontSize / 13.0),
                Height = ScaledControlHeight(28),
                Padding = new Thickness(10, 0, 10, 0),
                Background = Theme.Brush("Raised"),
                BorderBrush = Theme.Brush("LineStrong"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                VerticalAlignment = VerticalAlignment.Center,
                ClipToBounds = true,
                Child = statusText
            };

            Func<string, Button> makePathButton = text => new Button
            {
                Content = text,
                MinWidth = text == L("Reset") ? 58 : 82,
                Padding = new Thickness(10, 0, 10, 0),
                Height = ScaledControlHeight(28),
                Margin = new Thickness(8, 0, 0, 0),
                Style = dialogButtonStyle,
                IsEnabled = !isRunning
            };

            var tempDirectoryLabel = new TextBlock
            {
                Text = L("Temp folder"),
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = Theme.Brush("TextDim")
            };
            var tempDirectoryStatusText = new TextBlock
            {
                Text = L("Windows default"),
                Foreground = Theme.Brush("TextDim"),
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var tempDirectoryStatus = makePathStatus(tempDirectoryStatusText);
            var tempDirectoryChangeButton = makePathButton(L("Change…"));
            var tempDirectoryResetButton = makePathButton(L("Reset"));
            tempDirectoryResetButton.Visibility = Visibility.Collapsed;
            var tempDirectoryControls = new Grid();
            tempDirectoryControls.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            tempDirectoryControls.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            tempDirectoryControls.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(tempDirectoryStatus, 0);
            Grid.SetColumn(tempDirectoryChangeButton, 1);
            Grid.SetColumn(tempDirectoryResetButton, 2);
            tempDirectoryControls.Children.Add(tempDirectoryStatus);
            tempDirectoryControls.Children.Add(tempDirectoryChangeButton);
            tempDirectoryControls.Children.Add(tempDirectoryResetButton);

            var tempDirectoryRow = new Grid { Margin = new Thickness(0, 0, 0, 8) };
            tempDirectoryRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(labelColWidth) });
            tempDirectoryRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(tempDirectoryLabel, 0);
            Grid.SetColumn(tempDirectoryControls, 1);
            tempDirectoryRow.Children.Add(tempDirectoryLabel);
            tempDirectoryRow.Children.Add(tempDirectoryControls);

            var takcLabel = new TextBlock
            {
                Text = L("TAK decoder"),
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = Theme.Brush("TextDim")
            };
            var takcStatusText = new TextBlock
            {
                Foreground = Theme.Brush("TextDim"),
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var takcStatus = makePathStatus(takcStatusText);
            var takcChangeButton = makePathButton(L("Change…"));
            var takcResetButton = makePathButton(L("Reset"));
            takcResetButton.Visibility = Visibility.Collapsed;
            string takcDescription = L("Optional. Choose your own Takc.exe from the original TAK 2.3.3 download (Applications\\Takc.exe). It is used before tools\\Takc.exe, is run from where it is and is never copied. Takc.exe is not part of Aucdtect Wrapper.");

            var takcControls = new Grid();
            takcControls.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            takcControls.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            takcControls.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(takcStatus, 0);
            Grid.SetColumn(takcChangeButton, 1);
            Grid.SetColumn(takcResetButton, 2);
            takcControls.Children.Add(takcStatus);
            takcControls.Children.Add(takcChangeButton);
            takcControls.Children.Add(takcResetButton);

            var takcRow = new Grid { Margin = new Thickness(0, 0, 0, 4) };
            takcRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(labelColWidth) });
            takcRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(takcLabel, 0);
            Grid.SetColumn(takcControls, 1);
            takcRow.Children.Add(takcLabel);
            takcRow.Children.Add(takcControls);

            Func<string, string> takcStatusValue = storedPath =>
            {
                if (!string.IsNullOrWhiteSpace(storedPath))
                {
                    string resolved = TakcLocator.ResolveStoredPath(storedPath);
                    return string.IsNullOrWhiteSpace(resolved) ? storedPath : resolved;
                }

                string appDirectory = AppDomain.CurrentDomain.BaseDirectory;
                string toolsPath = Path.Combine(appDirectory, "tools", "Takc.exe");
                if (File.Exists(toolsPath)) return L("Built-in") + " · tools\\Takc.exe";
                string rootPath = Path.Combine(appDirectory, "Takc.exe");
                if (File.Exists(rootPath)) return L("Built-in") + " · Takc.exe";
                return L("Not configured");
            };

            Action refreshPathRows = () =>
            {
                bool customTemp = !string.IsNullOrWhiteSpace(pendingTempDirectory);
                tempDirectoryStatusText.Text = customTemp ? pendingTempDirectory.Trim() : L("Windows default");
                tempDirectoryStatus.ToolTip = customTemp
                    ? pendingTempDirectory.Trim()
                    : L("Leave empty to use the Windows default temporary folder. Choose a location outside the default TEMP/TMP folders to keep AW temporary files separate.");
                tempDirectoryResetButton.Visibility = customTemp ? Visibility.Visible : Visibility.Collapsed;

                bool customTakc = !string.IsNullOrWhiteSpace(pendingTakcPath);
                takcStatusText.Text = takcStatusValue(pendingTakcPath);
                takcStatus.ToolTip = customTakc
                    ? TakcLocator.ResolveStoredPath(pendingTakcPath)
                    : takcDescription;
                takcResetButton.Visibility = customTakc ? Visibility.Visible : Visibility.Collapsed;
            };
            refreshPathRows();

            var lockedHint = hint(L("These options and the reset button are locked while an analysis is running."), 10);
            lockedHint.Visibility = isRunning ? Visibility.Visible : Visibility.Collapsed;

            var dlg = new Window
            {
                Title = L("Launcher settings"),
                Owner = this,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ResizeMode = ResizeMode.NoResize,
                SizeToContent = SizeToContent.WidthAndHeight,
                ShowInTaskbar = false,
                Background = Theme.Fill("Bg"),
                Foreground = Theme.Brush("Text"),
                FontFamily = new FontFamily(uiFontFamily),
                FontSize = uiFontSize,
                FontWeight = uiFontBold ? FontWeights.SemiBold : FontWeights.Normal
            };

            string requestedTheme = currentTheme;
            bool boldChanged = false;
            string originalLanguage = pendingUiLanguage ?? uiLanguage;
            string requestedLanguage = originalLanguage;
            var okBtn = new Button
            {
                Content = L("OK"),
                MinWidth = 80,
                Padding = new Thickness(12, 0, 12, 0),
                Height = ScaledControlHeight(32),
                Margin = new Thickness(0, 0, 8, 0),
                Style = dialogPrimaryButtonStyle,
                IsDefault = true
            };
            okBtn.Click += (s2, e2) =>
            {
                string normalizedTempDirectoryValue = tempDirectoryOverride ?? "";
                string selectedTempDirectory = pendingTempDirectory ?? "";
                if (!string.Equals(selectedTempDirectory.Trim(), tempDirectoryOverride ?? "", StringComparison.OrdinalIgnoreCase))
                {
                    string normalizedTempDirectory, tempDirectoryError;
                    if (!TryNormalizeAndValidateTempDirectory(selectedTempDirectory, out normalizedTempDirectory, out tempDirectoryError))
                    {
                        LauncherMessageBox(dlg, L("The selected temporary folder cannot be used. Choose a writable folder with an ASCII path or an ASCII 8.3 short path.") +
                            "\n\n" + tempDirectoryError, AppTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
                        tempDirectoryChangeButton.Focus();
                        return;
                    }
                    normalizedTempDirectoryValue = normalizedTempDirectory;
                }

                string normalizedTakcValue = takcPath ?? "";
                string selectedTakc = pendingTakcPath ?? "";
                if (!string.Equals(selectedTakc.Trim(), takcPath ?? "", StringComparison.OrdinalIgnoreCase))
                {
                    string normalizedTakc;
                    if (!TakcLocator.TryNormalize(selectedTakc, out normalizedTakc))
                    {
                        LauncherMessageBox(dlg, L("The selected file must exist and be named Takc.exe."),
                            AppTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
                        takcChangeButton.Focus();
                        return;
                    }
                    if (normalizedTakc.Length > 0 &&
                        !TakcLocator.MatchesKnownOriginal(TakcLocator.ResolveStoredPath(normalizedTakc)))
                    {
                        LauncherMessageBox(dlg, L("This file differs from the original Takc.exe of TAK 2.3.3 (its SHA-256 is different). It will be used anyway."),
                            AppTitle, MessageBoxButton.OK, MessageBoxImage.Information);
                    }
                    normalizedTakcValue = normalizedTakc;
                }

                bool tempDirectoryChanged = !string.Equals(normalizedTempDirectoryValue, originalTempDirectory, StringComparison.OrdinalIgnoreCase);
                bool takcChanged = !string.Equals(normalizedTakcValue, originalTakcPath, StringComparison.OrdinalIgnoreCase);
                tempDirectoryOverride = normalizedTempDirectoryValue;
                takcPath = normalizedTakcValue;
                bool settingsChanged = takcChanged || tempDirectoryChanged;
                bool autoStartValue = autoStartCheck.IsChecked == true;
                if (autoStartValue != autoStart)
                {
                    autoStart = autoStartValue;
                    settingsChanged = true;
                }
                bool optimizePngValue = optimizePngCheck.IsChecked == true;
                if (optimizePngValue != optimizePng)
                {
                    optimizePng = optimizePngValue;
                    settingsChanged = true;
                }
                string selectedFont = fontCombo.SelectedItem as string ?? uiFontFamily;
                double selectedSize;
                if (!double.TryParse(fontSizeCombo.SelectedItem as string, NumberStyles.Float,
                                     CultureInfo.InvariantCulture, out selectedSize))
                    selectedSize = uiFontSize;
                selectedFont = NormalizeFontFamily(selectedFont);
                selectedSize = NormalizeFontSize(selectedSize);
                bool selectedBold = boldCheck.IsChecked == true;
                if (!string.Equals(selectedFont, uiFontFamily, StringComparison.Ordinal) ||
                    Math.Abs(selectedSize - uiFontSize) > 0.001 ||
                    selectedBold != uiFontBold)
                {
                    // Family or size changes rebuild the window as well: fixed heights and minimum
                    // widths are computed from the font when the controls are created.
                    bool fontLayoutChanged = !string.Equals(selectedFont, uiFontFamily, StringComparison.Ordinal) ||
                                             Math.Abs(selectedSize - uiFontSize) > 0.001;
                    uiFontFamily = selectedFont;
                    uiFontSize = selectedSize;
                    boldChanged = selectedBold != uiFontBold || fontLayoutChanged;
                    uiFontBold = selectedBold;
                    ApplyFontSettings();
                    settingsChanged = true;
                }
                string formatValue = (formatCombo.SelectedItem as string) == "TXT" ? "Txt" : "Html";
                if (formatValue != logFormat)
                {
                    logFormat = formatValue;
                    settingsChanged = true;
                }
                string reportValue = reportCombo.SelectedItem as string ?? reportTheme;
                if (reportValue != reportTheme)
                {
                    reportTheme = reportValue;
                    settingsChanged = true;
                }
                bool sepValue = rowSepCheck.IsChecked == true;
                if (sepValue != showRowSeparators)
                {
                    showRowSeparators = sepValue;
                    ApplyRowSeparators();
                    settingsChanged = true;
                }
                if (takcChanged)
                {
                    TakcLocator.Apply(takcPath);   // AW.exe processes started from now on inherit it
                    EnsureWarmHelpers();           // idle warm workers started with the old value are replaced
                }
                if (settingsChanged)
                    SaveSettings();
                requestedTheme = themeCombo.SelectedItem as string ?? currentTheme;
                string selectedLanguageName = languageCombo.SelectedItem as string;
                requestedLanguage = LanguageCodes.FirstOrDefault(code => LanguageNames[code] == selectedLanguageName) ?? originalLanguage;
                dlg.DialogResult = true;
            };

            var cancelBtn = new Button
            {
                Content = L("Cancel"),
                MinWidth = 80,
                Padding = new Thickness(12, 0, 12, 0),
                Height = ScaledControlHeight(32),
                Style = dialogButtonStyle,
                IsCancel = true
            };

            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right
            };
            buttons.Children.Add(okBtn);
            buttons.Children.Add(cancelBtn);

            bool resetRequested = false;
            var resetBtn = new Button
            {
                Content = L("Reset settings"),
                Padding = new Thickness(12, 0, 12, 0),
                Height = ScaledControlHeight(32),
                HorizontalAlignment = HorizontalAlignment.Left,
                Style = dialogButtonStyle,
                IsEnabled = !isRunning,
                ToolTip = L("Restore every launcher setting to its default")
            };
            resetBtn.Click += (s2, e2) =>
            {
                var answer = LauncherMessageBox(dlg,
                    L("Reset all launcher settings to their defaults?") + "\n\n" +
                    L("Theme, font, mode, window position and size, column widths and the other options return to how they are on a first launch."),
                    L("Reset settings"), MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
                if (answer != MessageBoxResult.Yes) return;
                resetRequested = true;
                dlg.DialogResult = true;
            };

            var bottomRow = new Grid { Margin = new Thickness(0, 18, 0, 0) };
            bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(buttons, 1);
            bottomRow.Children.Add(resetBtn);
            bottomRow.Children.Add(buttons);

            var panel = new StackPanel { Margin = new Thickness(20) };
            panel.Children.Add(sectionHeader(L("Launcher"), 0));
            panel.Children.Add(fontRow);
            panel.Children.Add(languageRow);
            panel.Children.Add(themeRow);
            panel.Children.Add(boldCheck);
            panel.Children.Add(rowSepCheck);
            panel.Children.Add(sectionHeader(L("Analysis and report"), 20));
            panel.Children.Add(formatRow);
            panel.Children.Add(reportRow);
            panel.Children.Add(reportHint);
            panel.Children.Add(autoStartCheck);
            panel.Children.Add(optimizePngCheck);
            panel.Children.Add(foldersToolsHeader);
            panel.Children.Add(tempDirectoryRow);
            panel.Children.Add(takcRow);
            panel.Children.Add(lockedHint);
            panel.Children.Add(bottomRow);
            // One-pixel divider directly below the native caption, as in the main window.
            var dlgRoot = new Grid();
            // Large fonts / long translations: the dialog scrolls instead of leaving the screen.
            var panelScroll = new ScrollViewer
            {
                Content = panel,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            Theme.ApplyScrollBars(panelScroll);
            dlg.MaxHeight = Math.Max(300, SystemParameters.WorkArea.Height - 40);
            dlg.MaxWidth = Math.Max(400, SystemParameters.WorkArea.Width - 40);
            dlgRoot.Children.Add(panelScroll);
            dlgRoot.Children.Add(new Border
            {
                Height = 1,
                Background = Theme.Brush("Line"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Top,
                IsHitTestVisible = false,
                SnapsToDevicePixels = true
            });
            dlg.Content = dlgRoot;
            dlg.SourceInitialized += (s0, e0) => ApplyWindowFrame(dlg);
            FadeInWindow(dlg, dlgRoot);
            takcChangeButton.Click += (s0, e0) =>
            {
                string chosen = PickTakcFile(dlg, pendingTakcPath);
                if (chosen != null)
                {
                    pendingTakcPath = chosen;
                    refreshPathRows();
                }
            };
            takcResetButton.Click += (s0, e0) =>
            {
                pendingTakcPath = "";
                refreshPathRows();
            };
            tempDirectoryChangeButton.Click += (s0, e0) =>
            {
                string selected = NativeFolderBrowserDialog.Show(dlg, L("Select folder"), pendingTempDirectory);
                if (selected != null)
                {
                    pendingTempDirectory = selected;
                    refreshPathRows();
                }
            };
            tempDirectoryResetButton.Click += (s0, e0) =>
            {
                pendingTempDirectory = "";
                refreshPathRows();
            };

            bool accepted = dlg.ShowDialog() == true;
            if (resetRequested)
            {
                ResetAllSettings();
                return;
            }
            if (accepted &&
                (boldChanged || !string.Equals(requestedTheme, currentTheme, StringComparison.OrdinalIgnoreCase)))
            {
                // A weight change rebuilds the window too: button styles carry their own FontWeight.
                ApplyTheme(requestedTheme, boldChanged);
            }
            if (accepted && requestedLanguage != originalLanguage)
            {
                // The running UI keeps the current language; only the ini gets the new one.
                pendingUiLanguage = requestedLanguage != uiLanguage ? requestedLanguage : null;
                SaveSettings();
                var restart = pendingUiLanguage == null ? MessageBoxResult.No : LauncherMessageBox(this,
                    LForLanguage("Language changes will take effect after restarting the launcher. Restart now?", requestedLanguage),
                    LForLanguage("Restart required", requestedLanguage),
                    MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
                if (restart == MessageBoxResult.Yes)
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo
                        {
                            FileName = Process.GetCurrentProcess().MainModule.FileName,
                            UseShellExecute = true,
                            WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory
                        });
                        Close();
                    }
                    catch { }
                }
            }
        }

        // Same result as deleting AWLauncher.ini: every setting goes back to its first-launch default.
        // Opens the file picker for Takc.exe; returns the stored form of the choice, or null when
        // the dialog was cancelled or the file is not a usable Takc.exe (the user is told why).
        private string PickTakcFile(Window owner, string currentText)
        {
            var dialog = new OpenFileDialog
            {
                Title = L("Select Takc.exe"),
                Filter = "Takc.exe|Takc.exe|*.exe|*.exe",
                CheckFileExists = true,
                Multiselect = false
            };
            try
            {
                string current = TakcLocator.ResolveStoredPath(currentText);
                string folder = string.IsNullOrEmpty(current) ? null : Path.GetDirectoryName(current);
                if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder)) dialog.InitialDirectory = folder;
            }
            catch { }
            if (dialog.ShowDialog(owner) != true) return null;
            if (!TakcLocator.IsUsableFile(dialog.FileName))
            {
                LauncherMessageBox(owner, L("The selected file must exist and be named Takc.exe."),
                    AppTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
                return null;
            }
            return TakcLocator.ToStoredPath(dialog.FileName);
        }

        // Offered when FFmpeg rejected a TAK stream type and no Takc.exe is available. The choice is
        // saved and published, but a running AW.exe keeps what it read at start-up: the new file is used
        // by the next analysis or preview, and the message says so.
        private void ChooseTakcFromPrompt()
        {
            string stored = PickTakcFile(this, takcPath);
            if (stored == null) return;
            if (!TakcLocator.MatchesKnownOriginal(TakcLocator.ResolveStoredPath(stored)))
            {
                LauncherMessageBox(this, L("This file differs from the original Takc.exe of TAK 2.3.3 (its SHA-256 is different). It will be used anyway."),
                    AppTitle, MessageBoxButton.OK, MessageBoxImage.Information);
            }
            takcPath = stored;
            TakcLocator.Apply(takcPath);
            EnsureWarmHelpers();
            SaveSettings();
            LauncherMessageBox(this, L("Takc.exe is set. It will be used the next time you start the analysis or the preview."),
                AppTitle, MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void ResetAllSettings()
        {
            savedLeft = null;
            savedTop = null;
            savedWidth = null;
            savedHeight = null;
            savedIndexColWidth = null;
            savedResultColWidth = null;
            maxJobsOverride = 0;
            autoStart = false;
            optimizePng = false;
            warmPoolLog = false;
            trackInfoLog = false;
            tempDirectoryOverride = "";
            takcPath = "";
            showRowSeparators = true;
            reportTheme = "Dark";
            logFormat = "Html";
            lastAddPath = "";
            uiLanguage = "en";
            pendingUiLanguage = null;
            uiFontFamily = "Segoe UI";
            uiFontSize = 13;
            uiFontBold = false;

            loadingSettings = true;
            try
            {
                if (modeCombo != null) modeCombo.SelectedIndex = (int)RunMode.Normal;
            }
            finally { loadingSettings = false; }

            // Rebuilds the UI with the default palette, font, separators and column widths.
            ApplyTheme("Dark", true, false);

            // Default window size, centered on the primary screen.
            WindowState = WindowState.Normal;
            Width = 900;
            Height = 600;
            var area = SystemParameters.WorkArea;
            Left = area.Left + Math.Max(0, (area.Width - Width) / 2);
            Top = area.Top + Math.Max(0, (area.Height - Height) / 2);

            TakcLocator.Apply(takcPath);
            DeleteSettingsFiles();
            _warmTempSource = null;
            _warmTempOverride = null;
            EnsureWarmHelpers();
        }

        // force: rebuild even when the theme is unchanged (settings reset).
        // keepColumns: carry the current column widths over to the rebuilt list (false on a settings reset).
        private void ApplyTheme(string themeName, bool force = false, bool keepColumns = true)
        {
            string nextTheme = Theme.Normalize(themeName);
            if (!force && string.Equals(nextTheme, currentTheme, StringComparison.OrdinalIgnoreCase))
                return;

            int selectedMode = modeCombo != null ? modeCombo.SelectedIndex : 0;
            bool statsWereVisible = statsText != null && statsText.Visibility == Visibility.Visible;
            bool reportWasEnabled = openReportBtn != null && openReportBtn.IsEnabled;
            string timeText = timeRun.Text;

            // Retain user-adjusted column widths while rebuilding controls with the new palette.
            if (keepColumns)
            {
                if (indexColumn != null) savedIndexColWidth = indexColumn.Width;
                if (resultColumn != null) savedResultColWidth = resultColumn.Width;
            }

            currentTheme = nextTheme;
            Theme.SetTheme(currentTheme);
            Background = Theme.Fill("Bg");
            Foreground = Theme.Brush("Text");
            ApplyWindowFrame(this);
            ApplyFontSettings();
            timeRun = new Run(timeText);
            lastColumnWidth.Clear();

            loadingSettings = true;
            try
            {
                BuildUi();
                modeCombo.SelectedIndex = Math.Max(0, Math.Min(selectedMode, modeCombo.Items.Count - 1));
            }
            finally
            {
                loadingSettings = false;
            }

            RestoreColumnWidths();
            UpdateToolbarState();
            UpdateDropHintVisibility();

            if (statsWereVisible || showTime || tracks.Any(t => t.IsDone))
            {
                chinAnimationSuppressed = true;
                try { UpdateStats(); }
                finally { chinAnimationSuppressed = false; }
            }
            UpdateSpectroCountDisplay();
            openReportBtn.IsEnabled = reportWasEnabled;
            if (activeFrequencyAnalysisWindow != null && activeFrequencyAnalysisWindow.IsVisible)
                activeFrequencyAnalysisWindow.ApplyTheme();
            if (activeSpectrogramPreview != null && activeSpectrogramPreview.IsVisible)
            {
                activeSpectrogramPreview.ApplyTheme();
                ApplyWindowFrame(activeSpectrogramPreview, true);
            }
            SaveSettings();
        }

        private void ModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!loadingSettings) SaveSettings();
        }

        // Fade in a dialog after WPF has rendered its content. This keeps the animation
        // independent from native HWND initialization and does not alter the window background.
        // fadeTarget: fade this element instead of the whole window. The window's own Background is part of
        // its visual tree, so Window.Opacity = 0 hides it too and the bare (white) HWND surface shows until
        // the first frame; with a heavy dialog that gap is a visible white flash. Fading only the content
        // keeps the themed window background visible from the first frame.
        private static void FadeInWindow(Window window, UIElement fadeTarget = null)
        {
            if (window == null) return;
            UIElement target = fadeTarget ?? window;
            target.Opacity = 0.0;

            EventHandler rendered = null;
            rendered = (sender, args) =>
            {
                window.ContentRendered -= rendered;
                target.Opacity = 1.0;
                var animation = new DoubleAnimation(0.0, 1.0,
                    TimeSpan.FromMilliseconds(UiMotion.Ms))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                    FillBehavior = FillBehavior.Stop
                };
                target.BeginAnimation(UIElement.OpacityProperty, animation,
                    HandoffBehavior.SnapshotAndReplace);
            };
            window.ContentRendered += rendered;
        }

        // Shows a window and runs the work that goes with it (starting AW.exe, loading the spectrum) only after the
        // window's first frame has been rendered. Starting a process on the UI thread straight after Show() delays
        // that first frame, and the longer the delay (slow disk, antivirus, weak CPU) the longer DWM's open
        // animation fades in a blank surface. The work starts one dispatcher turn later, imperceptibly.
        private static void ShowThenRunAfterFirstFrame(Window window, Action afterFirstFrame)
        {
            // Fade only the WPF content after its first frame. The native window background
            // remains visible, so the open animation cannot reveal an unpainted white HWND.
            FadeInWindow(window, window.Content as UIElement);
            bool done = false;
            Action run = () =>
            {
                if (done) return;
                done = true;
                if (window.IsVisible) afterFirstFrame();
            };

            EventHandler rendered = null;
            rendered = (sender, args) =>
            {
                window.ContentRendered -= rendered;
                window.Dispatcher.BeginInvoke(run, System.Windows.Threading.DispatcherPriority.Input);
            };
            window.ContentRendered += rendered;

            // Safety net: the work must start even if ContentRendered never arrives.
            var guard = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            guard.Tick += (sender, args) => { guard.Stop(); run(); };
            window.Closed += (sender, args) => guard.Stop();
            guard.Start();

            window.Show();
        }

        // ---- Folders that only contain other folders ----
        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
        private static extern int NativeGetWindowLong(IntPtr hwnd, int index);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
        private static extern int NativeSetWindowLong(IntPtr hwnd, int index, int value);

        // Removing both boxes leaves only the standard native Close button in the caption.
        private static void HideMinimizeMaximizeButtons(Window window)
        {
            try
            {
                IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(window).Handle;
                if (hwnd == IntPtr.Zero) return;
                const int GWL_STYLE = -16;
                const int WS_MAXIMIZEBOX = 0x00010000;
                const int WS_MINIMIZEBOX = 0x00020000;
                int style = NativeGetWindowLong(hwnd, GWL_STYLE);
                NativeSetWindowLong(hwnd, GWL_STYLE, style & ~(WS_MINIMIZEBOX | WS_MAXIMIZEBOX));
            }
            catch { }
        }

        // Native title-bar colours (Windows 11): Dark uses immersive dark mode; the light themes
        // use their palette background and text colours. For normal windows, gradient themes use
        // BgGradA; Track information can opt into the subdued PreviewBg used by Real-Time Preview.
        // Older Windows versions ignore unsupported attributes; Frame still controls the border.
        internal void ApplyWindowFrame(Window window, bool usePreviewPalette = false)
        {
            try
            {
                IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(window).Handle;
                if (hwnd == IntPtr.Zero) return;

                const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
                const int DWMWA_BORDER_COLOR = 34;
                const int DWMWA_CAPTION_COLOR = 35;
                const int DWMWA_TEXT_COLOR = 36;

                // Enable native dark title-bar controls only for the Dark palette.
                int darkMode = string.Equals(currentTheme, "Dark", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
                DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));

                Color c;
                bool hasCaptionColor = usePreviewPalette
                    ? Theme.TryGetColor("PreviewBg", out c)
                    : (Theme.TryGetColor("BgGradA", out c) || Theme.TryGetColor("Bg", out c));
                if (hasCaptionColor)
                {
                    int captionColor = c.R | (c.G << 8) | (c.B << 16); // COLORREF 0x00BBGGRR
                    DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref captionColor, sizeof(int));
                }

                if (Theme.TryGetColor("Text", out c))
                {
                    int textColor = c.R | (c.G << 8) | (c.B << 16); // COLORREF 0x00BBGGRR
                    DwmSetWindowAttribute(hwnd, DWMWA_TEXT_COLOR, ref textColor, sizeof(int));
                }

                // Keep the existing optional Windows 11 border colour behaviour.
                int borderColor = unchecked((int)0xFFFFFFFF); // DWMWA_COLOR_DEFAULT
                if (Theme.TryGetColor("Frame", out c))
                    borderColor = c.R | (c.G << 8) | (c.B << 16);
                DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));
            }
            catch { }
        }

        // Reuse the exact ComboBox templates from the main launcher so pop-up lists,
        // hover/selection accents and text colours follow every application theme.
        internal void ApplyLauncherComboTheme(ComboBox combo)
        {
            if (combo == null) return;
            combo.Background = Theme.Brush("Raised");
            combo.Foreground = Theme.Brush("Text");
            combo.BorderBrush = Theme.Brush("LineStrong");
            if (modeCombo != null)
            {
                combo.Template = modeCombo.Template;
                combo.ItemContainerStyle = modeCombo.ItemContainerStyle;
                combo.FocusVisualStyle = modeCombo.FocusVisualStyle;
            }
        }

        // Same look as the launcher ComboBox (colours, items, focus), but for combos that sit at
        // the bottom of a window: the list always opens UPWARD and the chevron points up while
        // closed, then flips down with a short rotation when opened (like the Windows taskbar's
        // "Show hidden icons" arrow). Used by the Frequency analysis bottom bar.
        internal void ApplyUpwardComboTheme(ComboBox combo)
        {
            if (combo == null) return;
            ApplyLauncherComboTheme(combo);
            combo.Template = (ControlTemplate)XamlReader.Parse(Theme.Xaml(@"
                <ControlTemplate TargetType='ComboBox' xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                                  xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
                    <Grid>
                        <ToggleButton x:Name='ToggleBtn' Focusable='False' ClickMode='Press'
                                      Background='{TemplateBinding Background}'
                                      BorderBrush='{TemplateBinding BorderBrush}'
                                      IsChecked='{Binding IsDropDownOpen, Mode=TwoWay, RelativeSource={RelativeSource TemplatedParent}}'>
                            <ToggleButton.Template>
                                <ControlTemplate TargetType='ToggleButton'>
                                    <Border x:Name='Bd' Background='{TemplateBinding Background}'
                                            BorderBrush='{TemplateBinding BorderBrush}'
                                            BorderThickness='1' CornerRadius='4'>
                                        <Grid>
                                            <Grid.ColumnDefinitions>
                                                <ColumnDefinition/>
                                                <ColumnDefinition Width='22'/>
                                            </Grid.ColumnDefinitions>
                                            <TextBlock Grid.Column='1' Text='&#xE70D;' FontFamily='Segoe Fluent Icons, Segoe MDL2 Assets' FontSize='$ModeArrowFontSize$' FontWeight='Normal'
                                                       Foreground='$TextDim$'
                                                       HorizontalAlignment='Center' VerticalAlignment='Center'
                                                       RenderTransformOrigin='0.5,0.5'>
                                                <TextBlock.RenderTransform>
                                                    <RotateTransform x:Name='ArrowRotation' Angle='180'/>
                                                </TextBlock.RenderTransform>
                                            </TextBlock>
                                        </Grid>
                                    </Border>
                                    <ControlTemplate.Triggers>
                                        <Trigger Property='IsMouseOver' Value='True'>
                                            <Setter TargetName='Bd' Property='Background' Value='$RaisedHover$'/>
                                        </Trigger>
                                        <Trigger Property='IsChecked' Value='True'>
                                            <Setter TargetName='Bd' Property='BorderBrush' Value='$Accent$'/>
                                            <Trigger.EnterActions>
                                                <BeginStoryboard>
                                                    <Storyboard>
                                                        <DoubleAnimation Storyboard.TargetName='ArrowRotation' Storyboard.TargetProperty='Angle'
                                                                         To='0' Duration='0:0:0.13'>
                                                            <DoubleAnimation.EasingFunction>
                                                                <CubicEase EasingMode='EaseOut'/>
                                                            </DoubleAnimation.EasingFunction>
                                                        </DoubleAnimation>
                                                    </Storyboard>
                                                </BeginStoryboard>
                                            </Trigger.EnterActions>
                                            <Trigger.ExitActions>
                                                <BeginStoryboard>
                                                    <Storyboard>
                                                        <DoubleAnimation Storyboard.TargetName='ArrowRotation' Storyboard.TargetProperty='Angle'
                                                                         To='180' Duration='0:0:0.13'>
                                                            <DoubleAnimation.EasingFunction>
                                                                <CubicEase EasingMode='EaseOut'/>
                                                            </DoubleAnimation.EasingFunction>
                                                        </DoubleAnimation>
                                                    </Storyboard>
                                                </BeginStoryboard>
                                            </Trigger.ExitActions>
                                        </Trigger>
                                    </ControlTemplate.Triggers>
                                </ControlTemplate>
                            </ToggleButton.Template>
                        </ToggleButton>
                        <ContentPresenter IsHitTestVisible='False'
                                          Content='{TemplateBinding SelectionBoxItem}'
                                          Margin='10,0,24,0'
                                          HorizontalAlignment='Left' VerticalAlignment='Center'/>
                        <Popup x:Name='Popup' Placement='Top' AllowsTransparency='True'
                               Focusable='False' PopupAnimation='None'
                               IsOpen='{TemplateBinding IsDropDownOpen}'>
                            <Border x:Name='PopupBox' RenderTransformOrigin='0.5,1'
                                    Background='$Surface$' BorderBrush='$LineStrong$' BorderThickness='1'
                                    CornerRadius='4' Padding='3' Margin='0,0,0,4'
                                    MinWidth='{Binding ActualWidth, RelativeSource={RelativeSource TemplatedParent}}'
                                    SnapsToDevicePixels='True'>
                                <ItemsPresenter/>
                            </Border>
                        </Popup>
                    </Grid>
                    <ControlTemplate.Triggers>
                        <Trigger Property='IsDropDownOpen' Value='True'>
                            <Trigger.EnterActions>
                                <BeginStoryboard>
                                    <Storyboard>
                                        <DoubleAnimation Storyboard.TargetName='PopupBox' Storyboard.TargetProperty='Opacity'
                                                         From='0' To='1' Duration='0:0:0.13'>
                                            <DoubleAnimation.EasingFunction>
                                                <CubicEase EasingMode='EaseOut'/>
                                            </DoubleAnimation.EasingFunction>
                                        </DoubleAnimation>
                                    </Storyboard>
                                </BeginStoryboard>
                            </Trigger.EnterActions>
                        </Trigger>
                        <Trigger Property='IsEnabled' Value='False'>
                            <Setter Property='Opacity' Value='0.4'/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>").Replace("$ModeArrowFontSize$",
                    ScaledFontSize(9).ToString(CultureInfo.InvariantCulture)));
        }

        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
        private static extern int StrCmpLogicalW(string a, string b);

        private sealed class ExpandResult
        {
            public readonly List<string> Inputs = new List<string>();
            public int FolderCount;   // music folders found inside dropped folders that hold no tracks themselves
            public int TrackCount;
            public bool Truncated;
            public readonly List<string> Sources = new List<string>(); // dropped items that really yielded music
        }

        // Explorer normally supplies ordinary absolute paths. Strip an extended prefix
        // if a shell source supplied one, but keep long paths ordinary when passing them
        // to AW.py: its own retry layer selects extended-length or 8.3 paths for FFmpeg.
        private static string NormalizeShellPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return path;
            string normalized = path.Trim();
            if (normalized.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                normalized = @"\\" + normalized.Substring(8);
            else if (normalized.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
                normalized = normalized.Substring(4);
            try
            {
                if (!Path.IsPathRooted(normalized)) normalized = Path.GetFullPath(normalized);
            }
            catch { }
            return normalized;
        }

        private static string FileSystemPathForLauncher(string path)
        {
            string normalized = NormalizeShellPath(path);
            if (string.IsNullOrWhiteSpace(normalized) || normalized.StartsWith(@"\\?\", StringComparison.Ordinal))
                return normalized;
            return normalized.Length >= 240 ? ToExtendedWindowsPath(normalized) : normalized;
        }

        private static bool FileExistsForLauncher(string path)
        {
            try
            {
                string normalized = NormalizeShellPath(path);
                return File.Exists(normalized) || File.Exists(FileSystemPathForLauncher(normalized));
            }
            catch { return false; }
        }

        private static bool DirectoryExistsForLauncher(string path)
        {
            try
            {
                string normalized = NormalizeShellPath(path);
                return Directory.Exists(normalized) || Directory.Exists(FileSystemPathForLauncher(normalized));
            }
            catch { return false; }
        }

        private static int CountAudioFiles(string dir)
        {
            try
            {
                int n = 0;
                foreach (string file in Directory.EnumerateFiles(FileSystemPathForLauncher(dir)))
                    if (SupportedExt.Contains(Path.GetExtension(file))) n++;
                return n;
            }
            catch { return 0; }
        }

        private static bool HasAudioFiles(string dir)
        {
            try
            {
                foreach (string file in Directory.EnumerateFiles(FileSystemPathForLauncher(dir)))
                    if (SupportedExt.Contains(Path.GetExtension(file))) return true;
            }
            catch { }
            return false;
        }

        // Music folders below root (root itself holds no tracks): depth-first, junctions skipped, bounded.
        private static List<string> FindAudioFolders(string root, out int trackCount, out bool truncated)
        {
            var found = new List<string>();
            trackCount = 0;
            truncated = false;
            int visited = 0;
            var stack = new Stack<KeyValuePair<string, int>>();
            stack.Push(new KeyValuePair<string, int>(root, 0));
            while (stack.Count > 0)
            {
                var item = stack.Pop();
                if (++visited > ScanMaxFolders) { truncated = true; break; }

                if (item.Value > 0)
                {
                    int n = CountAudioFiles(item.Key);
                    if (n > 0) { found.Add(item.Key); trackCount += n; }
                }
                if (item.Value >= ScanMaxDepth) continue;

                try
                {
                    foreach (DirectoryInfo sub in new DirectoryInfo(FileSystemPathForLauncher(item.Key)).EnumerateDirectories())
                    {
                        if ((sub.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        stack.Push(new KeyValuePair<string, int>(NormalizeShellPath(sub.FullName), item.Value + 1));
                    }
                }
                catch { }
            }
            found.Sort(StrCmpLogicalW);
            return found;
        }

        // A dropped folder with tracks of its own is analyzed as before. One with none is replaced by the
        // music folders found below it (AW.exe scans a folder non-recursively).
        private static ExpandResult ExpandContainerFolders(List<string> accepted)
        {
            var result = new ExpandResult();
            foreach (string rawPath in accepted)
            {
                string path = NormalizeShellPath(rawPath);
                if (!DirectoryExistsForLauncher(path) || HasAudioFiles(path))
                {
                    result.Inputs.Add(path);
                    result.Sources.Add(path);
                    continue;
                }

                int tracks;
                bool truncated;
                List<string> folders = FindAudioFolders(path, out tracks, out truncated);
                if (folders.Count == 0)
                {
                    result.Inputs.Add(path); // nothing below either: AW.exe reports "no supported audio files"
                    continue;
                }
                result.Inputs.AddRange(folders);
                result.Sources.Add(path);
                result.FolderCount += folders.Count;
                result.TrackCount += tracks;
                if (truncated) result.Truncated = true;
            }
            return result;
        }

        private bool ConfirmContainerRun(ExpandResult r)
        {
            string tracks = r.TrackCount.ToString(CultureInfo.InvariantCulture) + " " + L(r.TrackCount == 1 ? "track" : "tracks");
            string headline = L("Found") + " " + r.FolderCount.ToString(CultureInfo.InvariantCulture) + " " + L("folders with music") + " (" + tracks + ").";
            var sb = new StringBuilder();
            sb.AppendLine(L("Each folder will get its own report; this may take a while."));
            if (r.Truncated)
                sb.AppendLine(L("The search stopped at") + " " + ScanMaxFolders.ToString(CultureInfo.InvariantCulture) + " " + L("folders, some may be missing."));
            sb.AppendLine();
            sb.Append(L(autoStart ? "Add folders and start the analysis?" : "Add these folders to the list?"));

            // The folder usually comes from an Explorer window that is still in front: bring the launcher forward
            // and keep the question above other windows until it is first shown, so it can never stay hidden.
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
            return ShowLauncherDialog(this, AppTitle, headline, sb.ToString().Trim(), "\u26A0", "Warn",
                new[] { L(autoStart ? "Start analysis" : "Add"), L("Cancel") }, 0, 1, 1, true) == 0;
        }

        // Entry point for dropped / selected folders: look for nested music folders first, ask if there are several.
        private async void BeginAnalysis(List<string> accepted, bool rememberDropped = false)
        {
            if (isRunning || preparingInputs) return;
            preparingInputs = true;
            try
            {
                ExpandResult expanded;
                Mouse.OverrideCursor = Cursors.Wait;
                try
                {
                    expanded = await Task.Run(() => ExpandContainerFolders(accepted));
                }
                catch
                {
                    expanded = new ExpandResult();
                    expanded.Inputs.AddRange(accepted);
                }
                finally
                {
                    Mouse.OverrideCursor = null;
                }

                if (expanded.FolderCount > 1 && !ConfirmContainerRun(expanded)) return;

                if (rememberDropped) RememberDroppedPath(expanded.Sources);

                if (autoStart)
                {
                    SetInputs(expanded.Inputs);
                    StartProcess();
                }
                else
                {
                    HoldInputs(expanded.Inputs);
                }
            }
            catch (Exception ex)
            {
                // async void: an unhandled exception here would close the launcher.
                Mouse.OverrideCursor = null;
                LauncherMessageBox(this, L("Unable to start the analysis:") + "\n\n" + ex.Message, AppTitle,
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                preparingInputs = false;
                UpdateToolbarState();
            }
        }

        // One folder of the run, in the order AW.exe processes them.
        private sealed class FolderRun
        {
            public string Path;                       // folder as it was given
            public string Key;                        // normalized, to match a report to its folder
            public readonly List<string> Files = new List<string>();
            public int StartIndex;                    // index of its first track (AW.exe numbers tracks from 1 across folders)
            public int Count;
            public int Started, Done;
            public string ReportPath;
        }

        private static string NormalizeDirKey(string dir)
        {
            return NormalizeShellPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        // Mirrors how AW.exe groups its inputs (process_inputs in AW.py): one batch per folder, batches in order of
        // first appearance, tracks sorted by lower-case name; indices run on across batches.
        private static List<FolderRun> PlanRuns(List<string> inputs)
        {
            var runs = new List<FolderRun>();
            var byKey = new Dictionary<string, FolderRun>(StringComparer.OrdinalIgnoreCase);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string rawPath in inputs)
            {
                string raw = NormalizeShellPath(rawPath);
                string shown, key;
                List<string> found;
                try
                {
                    if (DirectoryExistsForLauncher(raw))
                    {
                        shown = raw;
                        found = Directory.EnumerateFiles(FileSystemPathForLauncher(raw))
                            .Where(x => SupportedExt.Contains(Path.GetExtension(x)))
                            .Select(NormalizeShellPath).ToList();
                    }
                    else if (FileExistsForLauncher(raw))
                    {
                        if (!SupportedExt.Contains(Path.GetExtension(raw))) continue;
                        shown = Path.GetDirectoryName(raw);
                        found = new List<string> { raw };
                    }
                    else continue;
                    key = NormalizeDirKey(shown);
                }
                catch { continue; }

                FolderRun run;
                if (!byKey.TryGetValue(key, out run))
                {
                    run = new FolderRun { Path = shown, Key = key };
                    byKey[key] = run;
                    runs.Add(run);
                }
                foreach (string file in found)
                {
                    string fileKey;
                    try { fileKey = NormalizeShellPath(file); }
                    catch { continue; }
                    if (seen.Add(fileKey)) run.Files.Add(file);
                }
            }

            runs.RemoveAll(r => r.Files.Count == 0); // AW.exe drops folders without supported tracks
            int next = 1;
            foreach (FolderRun run in runs)
            {
                run.Files.Sort((a, b) => string.CompareOrdinal(
                    Path.GetFileName(a).ToLowerInvariant(), Path.GetFileName(b).ToLowerInvariant()));
                run.StartIndex = next;
                run.Count = run.Files.Count;
                next += run.Count;
            }
            return runs;
        }

        private FolderRun FindRunByIndex(int idx)
        {
            int lo = 0, hi = folderRuns.Count - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                FolderRun r = folderRuns[mid];
                if (idx < r.StartIndex) hi = mid - 1;
                else if (idx >= r.StartIndex + r.Count) lo = mid + 1;
                else return r;
            }
            return null;
        }
    }
}
