// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace AWLauncherWpf
{
    // MainWindow (partial): launcher-styled message and confirmation windows.
    // They replace the standard Windows message box so every launcher window shares the same
    // frame, caption colours and insets as the Info and report-selection windows.
    public partial class MainWindow
    {
        // Drop-in replacement for MessageBox.Show(text, caption, buttons, icon), owned by the launcher.
        internal MessageBoxResult LauncherMessageBox(string text, string caption,
            MessageBoxButton buttons, MessageBoxImage icon)
        {
            return LauncherMessageBox(this, text, caption, buttons, icon, MessageBoxResult.None);
        }

        // Drop-in replacement for MessageBox.Show(owner, text, caption, buttons, icon, defaultResult).
        internal MessageBoxResult LauncherMessageBox(Window owner, string text, string caption,
            MessageBoxButton buttons, MessageBoxImage icon, MessageBoxResult defaultResult = MessageBoxResult.None,
            string buttonLanguage = null)
        {
            if (!Dispatcher.CheckAccess())
            {
                MessageBoxResult marshalled = MessageBoxResult.None;
                Dispatcher.Invoke(new Action(() =>
                    marshalled = LauncherMessageBox(owner, text, caption, buttons, icon, defaultResult, buttonLanguage)));
                return marshalled;
            }

            // Button captions normally follow the running UI language. A caller that already localizes
            // the text itself (the "restart to change language" prompt) passes the language it used,
            // so the buttons do not stay in the previous language.
            Func<string, string> B = key => buttonLanguage == null ? L(key) : LForLanguage(key, buttonLanguage);

            string[] labels;
            MessageBoxResult[] results;
            int cancelIndex;
            switch (buttons)
            {
                case MessageBoxButton.OKCancel:
                    labels = new[] { B("OK"), B("Cancel") };
                    results = new[] { MessageBoxResult.OK, MessageBoxResult.Cancel };
                    cancelIndex = 1;
                    break;
                case MessageBoxButton.YesNoCancel:
                    labels = new[] { B("Yes"), B("No"), B("Cancel") };
                    results = new[] { MessageBoxResult.Yes, MessageBoxResult.No, MessageBoxResult.Cancel };
                    cancelIndex = 2;
                    break;
                case MessageBoxButton.YesNo:
                    labels = new[] { B("Yes"), B("No") };
                    results = new[] { MessageBoxResult.Yes, MessageBoxResult.No };
                    cancelIndex = 1;
                    break;
                default:
                    labels = new[] { B("OK") };
                    results = new[] { MessageBoxResult.OK };
                    cancelIndex = 0;
                    break;
            }

            int defaultIndex = Array.IndexOf(results, defaultResult);
            if (defaultIndex < 0) defaultIndex = 0;

            string glyph;
            string brush;
            switch (icon)
            {
                case MessageBoxImage.Error:
                    glyph = "\uEA39"; brush = "Error"; break;
                case MessageBoxImage.Warning:
                    glyph = "\uE7BA"; brush = "Warn"; break;
                case MessageBoxImage.Question:
                    glyph = "\uE9CE"; brush = "Accent"; break;
                case MessageBoxImage.Information:
                    glyph = "\uE946"; brush = "Accent"; break;
                default:
                    glyph = null; brush = "Accent"; break;
            }

            // The first line becomes the bold heading and the rest goes into the framed body.
            // A very long single paragraph is shown as the body under the window title instead.
            string headline = caption;
            string body = null;
            string full = (text ?? string.Empty).Trim();
            int lineEnd = full.IndexOf('\n');
            string first = (lineEnd < 0 ? full : full.Substring(0, lineEnd)).Trim();
            if (first.Length > 0 && first.Length <= 110)
            {
                headline = first;
                body = lineEnd < 0 ? null : full.Substring(lineEnd + 1).Trim();
                if (string.IsNullOrEmpty(body)) body = null;
            }
            else if (full.Length > 0)
            {
                body = full;
            }

            int picked = ShowLauncherDialog(owner, caption, headline, body, glyph, brush,
                labels, defaultIndex, defaultIndex, cancelIndex, false);
            return results[picked];
        }

        // Builds one launcher dialog and returns the index of the pressed button
        // (cancelIndex when the window is closed with Esc or the caption Close button).
        // raiseAboveOthers keeps the window above other applications only until it is first activated,
        // so a question raised while Explorer is in front cannot hide behind it.
        private int ShowLauncherDialog(Window owner, string title, string headline, string body,
            string glyph, string glyphBrushKey, string[] buttonTexts,
            int primaryIndex, int defaultIndex, int cancelIndex, bool raiseAboveOthers)
        {
            bool ownerUsable = owner != null && owner.IsVisible;
            if (ownerUsable && owner.WindowState == WindowState.Minimized) ownerUsable = false;

            var dlg = new Window
            {
                Title = string.IsNullOrWhiteSpace(title) ? AppTitle : title,
                ResizeMode = ResizeMode.NoResize,
                Width = Math.Round(500.0 * uiFontSize / 13.0),
                SizeToContent = SizeToContent.Height,
                ShowInTaskbar = false,
                Background = Theme.BrushOr("PreviewBg", "Bg"),
                Foreground = Theme.Brush("Text"),
                FontFamily = new FontFamily(uiFontFamily),
                FontSize = uiFontSize,
                FontWeight = uiFontBold ? FontWeights.SemiBold : FontWeights.Normal,
                UseLayoutRounding = true,
                SnapsToDevicePixels = true
            };
            if (ownerUsable)
            {
                dlg.Owner = owner;
                dlg.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }
            else
            {
                dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            }

            if (raiseAboveOthers)
            {
                dlg.Topmost = true;
                EventHandler dropTopmost = null;
                dropTopmost = (s, e) =>
                {
                    dlg.Activated -= dropTopmost;
                    dlg.Topmost = false;
                };
                dlg.Activated += dropTopmost;
            }

            var root = new Grid { Background = Theme.BrushOr("PreviewBg", "Bg") };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // heading
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // body
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // actions

            var heading = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(10, 6, 10, 8),
                VerticalAlignment = VerticalAlignment.Center
            };
            if (!string.IsNullOrEmpty(glyph))
            {
                heading.Children.Add(new TextBlock
                {
                    Text = glyph,
                    FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                    FontSize = ScaledFontSize(22),
                    FontWeight = FontWeights.Normal,
                    Foreground = Theme.Brush(glyphBrushKey),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 10, 0)
                });
            }
            heading.Children.Add(new TextBlock
            {
                Text = headline ?? string.Empty,
                FontSize = uiFontSize + 1.0,
                FontWeight = FontWeights.Bold,
                Foreground = Theme.Brush("Text"),
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = Math.Round(430.0 * uiFontSize / 13.0),
                VerticalAlignment = VerticalAlignment.Center
            });
            Grid.SetRow(heading, 0);
            root.Children.Add(heading);

            if (!string.IsNullOrEmpty(body))
            {
                var bodyScroll = new ScrollViewer
                {
                    Content = new TextBlock
                    {
                        Text = body,
                        TextWrapping = TextWrapping.Wrap,
                        Foreground = Theme.Brush("Text"),
                        FontSize = ScaledFontSize(12),
                        LineHeight = ScaledFontSize(18)
                    },
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    MaxHeight = Math.Round(300.0 * uiFontSize / 13.0),
                    Padding = new Thickness(14, 12, 14, 12),
                    Background = Brushes.Transparent
                };
                Theme.ApplyScrollBars(bodyScroll);
                var frame = new Border
                {
                    Background = Theme.BrushOr("PreviewSurface", "Surface"),
                    BorderBrush = Theme.BrushOr("PreviewLine", "Line"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Margin = new Thickness(10, 0, 10, 0),
                    Child = bodyScroll
                };
                Grid.SetRow(frame, 1);
                root.Children.Add(frame);
            }

            int result = cancelIndex;
            var buttonGroup = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            Button defaultButton = null;
            for (int i = 0; i < buttonTexts.Length; i++)
            {
                int index = i;
                var button = new Button
                {
                    Content = buttonTexts[i],
                    MinWidth = 80,
                    Padding = new Thickness(12, 0, 12, 0),
                    Height = ScaledControlHeight(32),
                    Margin = new Thickness(0, 0, i == buttonTexts.Length - 1 ? 0 : 8, 0),
                    Style = i == primaryIndex ? dialogPrimaryButtonStyle : dialogButtonStyle,
                    IsDefault = i == defaultIndex,
                    IsCancel = i == cancelIndex
                };
                button.Click += (s, e) => { result = index; dlg.Close(); };
                if (i == defaultIndex) defaultButton = button;
                buttonGroup.Children.Add(button);
            }

            var buttons = new Grid
            {
                Margin = new Thickness(16, 8, 10, 8),
                Height = ScaledControlHeight(32),
                ClipToBounds = true
            };
            buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(buttonGroup, 1);
            buttons.Children.Add(buttonGroup);
            Grid.SetRow(buttons, 2);
            root.Children.Add(buttons);

            // The caption divider overlays the root instead of consuming a layout row.
            var titleSeparator = new Border
            {
                Height = 1,
                Background = Theme.BrushOr("PreviewDivider", "LineStrong"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Top,
                IsHitTestVisible = false,
                SnapsToDevicePixels = true
            };
            Panel.SetZIndex(titleSeparator, 1000);
            root.Children.Add(titleSeparator);

            // Ctrl+C copies the whole message (title, heading and body), like the system message box did.
            dlg.PreviewKeyDown += (s0, e0) =>
            {
                if (e0.Key != Key.C || (Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
                var copy = new System.Text.StringBuilder();
                if (!string.IsNullOrWhiteSpace(title) && !string.Equals(title, headline, StringComparison.Ordinal))
                    copy.Append(title).Append("\n\n");
                copy.Append(headline ?? string.Empty);
                if (!string.IsNullOrEmpty(body)) copy.Append("\n\n").Append(body);
                try { Clipboard.SetDataObject(copy.ToString().Replace("\r\n", "\n").Replace("\n", "\r\n"), true); }
                catch { /* clipboard busy: nothing to report, the message stays on screen */ }
                e0.Handled = true;
            };
            dlg.SourceInitialized += (s0, e0) => ApplyWindowFrame(dlg, true);
            dlg.Loaded += (s0, e0) => { if (defaultButton != null) defaultButton.Focus(); };
            dlg.Content = root;
            dlg.ShowDialog();
            return result;
        }
    }
}
