// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AWLauncherWpf
{
    // MainWindow (partial): the FLAC integrity check offered after a decoding error.
    // AW.exe holds back the affected reports and waits on stdin for one status per
    // offered track. The check itself runs in separate "AW.exe --verify-flac-md5" processes.
    public partial class MainWindow
    {
        private sealed class IntegrityItem
        {
            public int Index;
            public string Path;
            public string Status = "skipped";
            public TextBlock StatusText;
        }

        private sealed class IntegritySession
        {
            public readonly object Gate = new object();
            public Process Analyzer;
            public Process Verifier;
            public bool Started;
            public bool Cancelled;
            public bool Answered;
            public Window Dialog;
            public List<IntegrityItem> Items;
        }

        private readonly List<IntegrityItem> integrityOffers = new List<IntegrityItem>();
        private IntegritySession integritySession;
        // True from @MD5_WAIT until AW.exe exits: it is waiting for the answer or writing reports.
        private bool integrityWaiting;

        private void CollectIntegrityOffer(string payload)
        {
            int bar = payload.IndexOf('|');
            if (bar <= 0 || !int.TryParse(payload.Substring(0, bar), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out int index))
                return;
            lock (integrityOffers)
                integrityOffers.Add(new IntegrityItem { Index = index, Path = payload.Substring(bar + 1) });
        }

        private void RemoveDecodeWarning(TrackViewModel vm)
        {
            if (vm == null) return;
            string decodeText = GetTrackWarningText("DECODE");
            var lines = new List<string>((vm.TrackWarningToolTip ?? "").Split(
                new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries));
            lines.RemoveAll(line => line == decodeText);
            vm.TrackWarningToolTip = string.Join(Environment.NewLine, lines);
            vm.HasTrackWarning = lines.Count > 0;
        }

        // Writes the answer AW.exe is waiting for. Items without a result count as skipped.
        private void SendIntegrityResults(IntegritySession session, List<IntegrityItem> items)
        {
            if (session.Answered) return;
            session.Answered = true;
            var reply = new StringBuilder();
            foreach (var item in items)
                reply.Append("MD5RESULT|").Append(item.Index.ToString(CultureInfo.InvariantCulture))
                     .Append('|').Append(item.Status).Append('\n');
            reply.Append("MD5DONE\n");
            try
            {
                byte[] bytes = Encoding.ASCII.GetBytes(reply.ToString());
                Stream input = session.Analyzer.StandardInput.BaseStream;
                input.Write(bytes, 0, bytes.Length);
                input.Flush();
            }
            catch (Exception ex) { Debug.WriteLine("Integrity reply failed: " + ex.Message); }
        }

        // Cancels the running check. The returned task ends when its process tree is gone.
        private Task CancelIntegrityCheck(IntegritySession session)
        {
            if (session == null) return Task.FromResult(true);
            Process verifier;
            lock (session.Gate)
            {
                session.Cancelled = true;
                verifier = session.Verifier;
            }
            if (verifier == null) return Task.FromResult(true);
            string tempDirectory = GetEffectiveTempDirectory();
            return Task.Run(() => StopProcess(verifier, 3000, tempDirectory));
        }

        // Stop, or AW.exe gone before the answer: the window has nothing left to do.
        // After the answer AW.exe exits at once; the window then stays open with the results.
        private Task CloseIntegrityCheck()
        {
            var session = integritySession;
            if (session == null || session.Answered) return Task.FromResult(true);
            integritySession = null;
            session.Answered = true;
            Task stopped = CancelIntegrityCheck(session);
            try { session.Dialog?.Close(); } catch { }
            return stopped;
        }

        // A normal close while AW.exe waits counts as Skip (checks already finished keep their
        // result). AW.exe then writes the reports and exits, and the launcher closes after it.
        private bool CloseAfterIntegrityAnswer()
        {
            if (!integrityWaiting || !isRunning || stopRequested || currentProcess == null) return false;
            closeAfterStop = true;
            CaptureWindowPosition();
            SaveSettings();

            var session = integritySession;
            if (session == null)
            {
                // The window has not been shown yet.
                session = new IntegritySession { Analyzer = currentProcess };
                lock (integrityOffers)
                {
                    session.Items = new List<IntegrityItem>(integrityOffers);
                    integrityOffers.Clear();
                }
                integritySession = session;
            }
            if (!session.Answered)
            {
                stopTask = CancelIntegrityCheck(session);
                if (session.Started)
                    foreach (var item in session.Items)
                        if (item.Status == "skipped") item.Status = "cancelled";
                SendIntegrityResults(session, session.Items);
            }
            try { session.Dialog?.Close(); } catch { }
            return true;
        }

        private string IntegrityStatusText(string status)
        {
            switch (status)
            {
                case "match": return L("Matches");
                case "mismatch": return L("Does not match");
                case "incomplete": return L("Incomplete data");
                case "decode_error": return L("Decoding error");
                case "unsupported": return L("Cannot be verified");
                case "cancelled": return L("Cancelled");
                default: return L("Check failed");
            }
        }

        // Returns the status reported by one verification process. Runs on a worker thread.
        private string RunIntegrityProcess(IntegritySession session, string exePath, string path,
            string tempOverride, Action<int> progress)
        {
            using (var process = new Process())
            {
                process.StartInfo.FileName = exePath;
                process.StartInfo.Arguments = "--verify-flac-md5 " + QuoteArg(path);
                process.StartInfo.UseShellExecute = false;
                process.StartInfo.CreateNoWindow = true;
                process.StartInfo.RedirectStandardOutput = true;
                process.StartInfo.RedirectStandardError = true;
                process.StartInfo.StandardOutputEncoding = Encoding.UTF8;
                process.StartInfo.StandardErrorEncoding = Encoding.UTF8;
                ApplyTempDirectoryEnvironment(process.StartInfo, tempOverride);
                process.ErrorDataReceived += (s, a) => { if (a.Data != null) Debug.WriteLine("[md5] " + a.Data); };

                lock (session.Gate)
                {
                    if (session.Cancelled) return "cancelled";
                    process.Start();
                    session.Verifier = process;
                }
                string status = "error";
                try
                {
                    process.BeginErrorReadLine();
                    string line;
                    while ((line = process.StandardOutput.ReadLine()) != null)
                    {
                        if (line.StartsWith("@MD5_RESULT|", StringComparison.Ordinal))
                            status = line.Substring("@MD5_RESULT|".Length).Trim();
                        else if (line.StartsWith("@MD5_PROGRESS|", StringComparison.Ordinal) &&
                                 int.TryParse(line.Substring("@MD5_PROGRESS|".Length), out int percent))
                            progress(Math.Max(0, Math.Min(100, percent)));
                    }
                    process.WaitForExit();
                    if (process.ExitCode != 0) status = "error";
                }
                finally
                {
                    lock (session.Gate) session.Verifier = null;
                }
                return session.Cancelled && status != "match" ? "cancelled" : status;
            }
        }

        private void ShowIntegrityDialog(Process analyzer)
        {
            List<IntegrityItem> items;
            lock (integrityOffers)
            {
                items = new List<IntegrityItem>(integrityOffers);
                integrityOffers.Clear();
            }
            if (analyzer == null || !ReferenceEquals(analyzer, currentProcess) || stopRequested) return;

            // Already answered by a close request.
            if (integritySession != null && integritySession.Analyzer == analyzer && integritySession.Answered) return;

            var session = new IntegritySession { Analyzer = analyzer, Items = items };
            integritySession = session;
            // Time spent choosing is not analysis time.
            runWatch.Stop();
            UpdateTimeText();
            try
            {
                BuildIntegrityDialog(session, items).ShowDialog();
            }
            catch (Exception ex)
            {
                // AW.exe must never be left waiting because the window could not be shown.
                Debug.WriteLine("Integrity dialog failed: " + ex);
                try { CancelIntegrityCheck(session).GetAwaiter().GetResult(); } catch { }
                foreach (var item in items)
                    if (item.Status == "skipped") item.Status = "error";
                SendIntegrityResults(session, items);
            }
            // Closed without starting: Skip. While a check runs, its completion sends the answer.
            if (!session.Started && !session.Answered)
            {
                runWatch.Start();
                SendIntegrityResults(session, items);
            }
        }

        private Window BuildIntegrityDialog(IntegritySession session, List<IntegrityItem> items)
        {
            var dlg = new Window
            {
                Title = L("Integrity check"),
                ResizeMode = ResizeMode.NoResize,
                Width = Math.Round(560.0 * uiFontSize / 13.0),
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
            if (IsVisible && WindowState != WindowState.Minimized)
            {
                dlg.Owner = this;
                dlg.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }
            else dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            session.Dialog = dlg;

            var root = new StackPanel { Margin = new Thickness(10, 8, 10, 8) };
            var headline = new TextBlock
            {
                Text = L("Some FLAC files reported a decoding error."),
                FontSize = uiFontSize + 1.0,
                FontWeight = FontWeights.Bold,
                TextWrapping = TextWrapping.Wrap
            };
            var explanation = new TextBlock
            {
                Text = L("The integrity check decodes each file again and compares the audio with the MD5 stored in the file. This takes additional time. The report is created after you choose."),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 8)
            };
            root.Children.Add(headline);
            root.Children.Add(explanation);

            var rows = new StackPanel { Margin = new Thickness(12, 8, 12, 8) };
            foreach (var item in items)
            {
                var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
                item.StatusText = new TextBlock
                {
                    Foreground = Theme.Brush("TextDim"),
                    Margin = new Thickness(12, 0, 0, 0)
                };
                DockPanel.SetDock(item.StatusText, Dock.Right);
                row.Children.Add(item.StatusText);
                row.Children.Add(new TextBlock
                {
                    Text = Path.GetFileName(item.Path),
                    ToolTip = item.Path,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                rows.Children.Add(row);
            }
            var scroll = new ScrollViewer
            {
                Content = rows,
                MaxHeight = Math.Round(260.0 * uiFontSize / 13.0),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            Theme.ApplyScrollBars(scroll);
            root.Children.Add(new Border
            {
                Background = Theme.BrushOr("PreviewSurface", "Surface"),
                BorderBrush = Theme.BrushOr("PreviewLine", "Line"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Child = scroll
            });

            var progressBar = new ProgressBar
            {
                Minimum = 0,
                Maximum = 100,
                Height = 4,
                Margin = new Thickness(0, 10, 0, 0),
                Background = Theme.Brush("Line"),
                Foreground = Theme.Brush("Progress"),
                BorderThickness = new Thickness(0),
                Visibility = Visibility.Collapsed
            };
            root.Children.Add(progressBar);

            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 10, 0, 0)
            };
            Func<string, Style, Button> makeButton = (text, style) => new Button
            {
                Content = text,
                Style = style,
                MinWidth = 80,
                Height = ScaledControlHeight(32),
                Padding = new Thickness(12, 0, 12, 0),
                Margin = new Thickness(8, 0, 0, 0)
            };
            var check = makeButton(L("Check integrity"), dialogPrimaryButtonStyle);
            var skip = makeButton(L("Skip"), dialogButtonStyle);
            skip.IsCancel = true;
            skip.IsDefault = true;
            buttons.Children.Add(check);
            buttons.Children.Add(skip);
            root.Children.Add(buttons);

            bool running = false;
            // "skip" doubles as Skip, Cancel and OK, so Esc always means the safe action.
            skip.Click += (s, e) =>
            {
                if (!running) { dlg.Close(); return; }
                skip.IsEnabled = false;
                headline.Text = L("Cancelling…");
                CancelIntegrityCheck(session);
            };
            dlg.Closing += (s, e) => { if (running) CancelIntegrityCheck(session); };

            check.Click += async (s, e) =>
            {
                session.Started = running = true;
                runWatch.Start(); // the check itself counts
                check.Visibility = Visibility.Collapsed;
                skip.IsDefault = false;
                skip.Content = L("Cancel");
                headline.Text = L("Checking integrity…");
                progressBar.Visibility = Visibility.Visible;
                foreach (var item in items) item.StatusText.Text = L("Queued");

                string exePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "AW.exe");
                string tempOverride = string.IsNullOrWhiteSpace(tempDirectoryOverride) ? "" : GetEffectiveTempDirectory();
                for (int i = 0; i < items.Count; i++)
                {
                    var item = items[i];
                    int done = i;
                    item.StatusText.Text = "0%";
                    Action<int> progress = percent => Dispatcher.BeginInvoke(new Action(() =>
                    {
                        item.StatusText.Text = percent.ToString(CultureInfo.InvariantCulture) + "%";
                        progressBar.Value = (done * 100.0 + percent) / items.Count;
                    }));
                    try
                    {
                        item.Status = await Task.Run(() =>
                            RunIntegrityProcess(session, exePath, item.Path, tempOverride, progress));
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine("Integrity check failed: " + ex);
                        item.Status = session.Cancelled ? "cancelled" : "error";
                    }
                    // Background priority: after any progress callbacks still queued.
                    await Dispatcher.InvokeAsync(() =>
                    {
                        item.StatusText.Text = IntegrityStatusText(item.Status);
                        item.StatusText.Foreground = Theme.Brush(item.Status == "match" ? "Accent" : "Warn");
                        progressBar.Value = (done + 1) * 100.0 / items.Count;
                    }, System.Windows.Threading.DispatcherPriority.Background);
                }

                running = false;
                SendIntegrityResults(session, items);
                headline.Text = L("Check finished.");
                explanation.Visibility = Visibility.Collapsed;
                skip.Content = L("OK");
                skip.IsEnabled = true;
                skip.IsDefault = true;
            };

            dlg.SourceInitialized += (s, e) => ApplyWindowFrame(dlg, true);
            dlg.Loaded += (s, e) => skip.Focus();
            // The caption divider sits outside the padded panel, so it spans the full client width.
            var shell = new Grid();
            shell.Children.Add(root);
            shell.Children.Add(new Border
            {
                Height = 1,
                Background = Theme.BrushOr("PreviewDivider", "LineStrong"),
                VerticalAlignment = VerticalAlignment.Top,
                IsHitTestVisible = false,
                SnapsToDevicePixels = true
            });
            dlg.Content = shell;
            return dlg;
        }
    }
}