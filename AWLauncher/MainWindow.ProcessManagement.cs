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
    // MainWindow (partial): AW.exe process start/stop and warm-pool wiring.
    public partial class MainWindow
    {
        internal static string QuoteArgument(string value)
        {
            if (string.IsNullOrEmpty(value)) return "\"\"";
            int trailingBackslashes = 0;
            for (int i = value.Length - 1; i >= 0 && value[i] == '\\'; i--)
                trailingBackslashes++;
            string escaped = value + new string('\\', trailingBackslashes);
            return "\"" + escaped.Replace("\"", "\\\"") + "\"";
        }

        private static string QuoteArg(string value) { return QuoteArgument(value); }

        private void ResetInterface()
        {
            isRunning = false;
            foreach (var t in tracks) t.RunActive = false; // "Queued" stops blinking (stop / error / end of run)
            StopRunTimer();
            UpdateToolbarState();
            UpdateDropHintVisibility();
            UpdateTaskbarProgress();
            CleanupPathsFile();
        }

        private void ResetReports()
        {
            reportPaths.Clear();
            reportSpectroCounts.Clear();
            reportProtocolSeen = false;
        }

        // A hard crash or kill of the launcher skips CleanupPathsFile and leaves AWLauncher_inputs_<guid>.txt
        // behind. Shortly after start, such leftovers are removed from the system temp folder and from the
        // configured temp folder. AW.exe reads the list once while parsing its arguments (seconds after start),
        // so only files older than StaleInputListAge are deleted: a run that another launcher instance has
        // just started keeps its list. Files that are locked or cannot be deleted are skipped silently.
        private static readonly TimeSpan StaleInputListAge = TimeSpan.FromMinutes(10);

        private void SweepStaleInputListFiles()
        {
            string currentFile = pathsFileTemp;
            string customDirectory = GetEffectiveTempDirectory();
            Task.Run(() =>
            {
                try
                {
                    var directories = new List<string>();
                    foreach (string dir in new[] { Path.GetTempPath(), customDirectory })
                    {
                        if (string.IsNullOrWhiteSpace(dir)) continue;
                        string full;
                        try { full = Path.GetFullPath(dir); } catch { continue; }
                        if (!directories.Any(d => string.Equals(d.TrimEnd('\\'), full.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)))
                            directories.Add(full);
                    }
                    DateTime cutoff = DateTime.UtcNow - StaleInputListAge;
                    foreach (string dir in directories)
                    {
                        if (!Directory.Exists(dir)) continue;
                        IEnumerable<string> files;
                        try { files = Directory.EnumerateFiles(dir, "AWLauncher_inputs_*.txt", SearchOption.TopDirectoryOnly).ToList(); }
                        catch { continue; }
                        foreach (string file in files)
                        {
                            try
                            {
                                if (currentFile != null && string.Equals(file, currentFile, StringComparison.OrdinalIgnoreCase)) continue;
                                if (File.GetLastWriteTimeUtc(file) > cutoff) continue;
                                File.Delete(file);
                            }
                            catch { }
                        }
                    }
                }
                catch { }
            });
        }

        private void CleanupPathsFile()
        {
            string file = pathsFileTemp;
            pathsFileTemp = null;
            if (file == null) return;
            try { File.Delete(file); } catch { }
        }

        // Progress bar under the taskbar icon: indeterminate while AW.exe starts, then the share of work done.
        private void UpdateTaskbarProgress()
        {
            if (TaskbarItemInfo == null) return;
            var info = TaskbarItemInfo;

            if (!isRunning)
            {
                info.ProgressState = System.Windows.Shell.TaskbarItemProgressState.None;
                info.ProgressValue = 0;
                lastTaskbarPermille = -1;
                return;
            }
            if (tracks.Count == 0 || (progressSum == 0 && tracks.All(t => t.IsWaitingForStart)))
            {
                info.ProgressState = System.Windows.Shell.TaskbarItemProgressState.Indeterminate;
                lastTaskbarPermille = -1;
                return;
            }

            int total = Math.Max(expectedTotalTracks, tracks.Count);
            double value = Math.Max(0.0, Math.Min(1.0, progressSum / (total * 100.0)));
            int permille = (int)Math.Round(value * 1000);
            if (permille == lastTaskbarPermille &&
                info.ProgressState == System.Windows.Shell.TaskbarItemProgressState.Normal) return;

            lastTaskbarPermille = permille;
            info.ProgressState = System.Windows.Shell.TaskbarItemProgressState.Normal;
            info.ProgressValue = value;
        }

        private void SetTrackProgress(TrackViewModel vm, int pct)
        {
            pct = Math.Max(0, Math.Min(100, pct));
            if (pct > 0) vm.IsWaitingForStart = false;
            progressSum += pct - vm.Progress;
            vm.Progress = pct;
        }

        // Value for AW.exe's --jobs. 0 means "one worker per track", so the whole
        // folder is processed at once (AW.py caps that by CPU cores). MaxJobs in the ini
        // replaces it with a fixed number to throttle a slow disk or machine.
        private string GetJobsArg()
        {
            return maxJobsOverride > 0
                ? maxJobsOverride.ToString(CultureInfo.InvariantCulture)
                : "0";
        }

        private static string FormatElapsed(TimeSpan t)
        {
            return t.TotalHours >= 1
                ? string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}:{2:00}", (int)t.TotalHours, t.Minutes, t.Seconds)
                : string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}", t.Minutes, t.Seconds);
        }

        private void UpdateTimeText()
        {
            timeRun.Text = FormatElapsed(runWatch.Elapsed);
            if (timeIcon == null) return;
            bool live = runWatch.IsRunning;
            timeIcon.Stroke = Theme.Brush(live ? "Accent" : "TextFaint");
            timeValue.Foreground = Theme.Brush(live ? "Text" : "TextDim");
        }

        // Only one .txt or .html report may be dropped on the lower status strip.
        private static bool TryGetSingleReportDrop(DragEventArgs e, out string reportPath)
        {
            reportPath = null;
            if (e == null || e.Data == null || !e.Data.GetDataPresent(DataFormats.FileDrop)) return false;
            string[] paths = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (paths == null || paths.Length != 1 || string.IsNullOrWhiteSpace(paths[0])) return false;
            string extension;
            try { extension = Path.GetExtension(paths[0]); }
            catch { return false; }
            if (!string.Equals(extension, ".txt", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(extension, ".html", StringComparison.OrdinalIgnoreCase)) return false;
            reportPath = paths[0];
            return true;
        }

        private void ReportDropSurface_DragEnter(object sender, DragEventArgs e)
        {
            bool accepted = !isRunning && !preparingInputs && !reportVerificationInProgress &&
                            TryGetSingleReportDrop(e, out _);
            e.Effects = accepted ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true; // Keep report drops out of the main audio-file drop handler.
        }

        private void ReportDropSurface_DragOver(object sender, DragEventArgs e)
        {
            bool accepted = !isRunning && !preparingInputs && !reportVerificationInProgress &&
                            TryGetSingleReportDrop(e, out _);
            e.Effects = accepted ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }

        private void ReportDropSurface_DragLeave(object sender, DragEventArgs e)
        {
            e.Handled = true;
        }

        private async void ReportDropSurface_Drop(object sender, DragEventArgs e)
        {
            e.Handled = true;
            if (isRunning || preparingInputs || reportVerificationInProgress) return;
            if (!TryGetSingleReportDrop(e, out string reportPath)) return;
            if (!File.Exists(reportPath)) return;

            reportVerificationInProgress = true;
            Cursor previousCursor = Mouse.OverrideCursor;
            bool cursorRestored = false;
            Action restoreCursor = () =>
            {
                if (cursorRestored) return;
                cursorRestored = true;
                Mouse.OverrideCursor = previousCursor;
            };
            Mouse.OverrideCursor = Cursors.Wait;
            try
            {
                ReportVerificationResult result = await Task.Run(() => VerifyAucdtectReport(reportPath));
                // The wait cursor must end with the check itself: the result dialogs below are modal,
                // and keeping the override would leave the spinner running over them.
                restoreCursor();
                if (!result.IsAucdtectReport) return; // Ordinary TXT/HTML files are silently ignored.

                string fileLine = L("File:") + " " + Path.GetFileName(reportPath);
                if (result.IsValid)
                {
                    string body = fileLine + "\n\n" + L("SHA-256:") + "\n" + result.CalculatedHash;
                    if (result.HtmlTrackCount > 0)
                        body += "\n\n" + L("HTML report data verified:") + " " +
                                result.HtmlTrackCount.ToString(CultureInfo.InvariantCulture);
                    LauncherMessageBox(this, body, L("Report integrity verified"),
                        MessageBoxButton.OK, MessageBoxImage.Information);
                }
                else
                {
                    string body = fileLine;
                    if (!string.IsNullOrEmpty(result.Error))
                        body += "\n\n" + L(result.Error);
                    if (!string.IsNullOrEmpty(result.StoredHash))
                        body += "\n\n" + L("Stored SHA-256:") + "\n" + result.StoredHash;
                    if (!string.IsNullOrEmpty(result.CalculatedHash))
                        body += "\n\n" + L("Calculated SHA-256:") + "\n" + result.CalculatedHash;
                    LauncherMessageBox(this, body, L("Report verification failed"),
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
            catch (Exception ex)
            {
                restoreCursor();
                LauncherMessageBox(this, L("Unable to read report:") + "\n\n" + ex.Message,
                    L("Report verification failed"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                restoreCursor();
                reportVerificationInProgress = false;
            }
        }

        private static ReportVerificationResult VerifyAucdtectReport(string path)
        {
            var result = new ReportVerificationResult();
            string extension = Path.GetExtension(path);
            byte[] fileBytes = File.ReadAllBytes(path);
            string text;
            try
            {
                text = StrictUtf8.GetString(fileBytes);
            }
            catch (DecoderFallbackException)
            {
                // Identify a damaged AW report from its ASCII signature even if its UTF-8 body is broken.
                string probe = Encoding.UTF8.GetString(fileBytes);
                bool looksLikeTxt = string.Equals(extension, ".txt", StringComparison.OrdinalIgnoreCase) &&
                                    probe.TrimStart('\uFEFF').StartsWith("Aucdtect Wrapper ", StringComparison.Ordinal);
                bool looksLikeHtml = string.Equals(extension, ".html", StringComparison.OrdinalIgnoreCase) &&
                                     probe.IndexOf("BEGIN CANONICAL LOG (BASE64)", StringComparison.Ordinal) >= 0;
                if (!looksLikeTxt && !looksLikeHtml) return result;
                result.IsAucdtectReport = true;
                result.Error = "The report is not valid UTF-8.";
                return result;
            }

            if (string.Equals(extension, ".txt", StringComparison.OrdinalIgnoreCase))
            {
                if (!text.TrimStart('\uFEFF').StartsWith("Aucdtect Wrapper ", StringComparison.Ordinal))
                    return result;
                result.IsAucdtectReport = true;

                if (text.IndexOf("TRACK LIST", StringComparison.Ordinal) < 0 ||
                    text.IndexOf("ANALYZER", StringComparison.Ordinal) < 0)
                {
                    result.Error = "The report is missing a valid canonical log or SHA-256 footer.";
                    return result;
                }

                MatchCollection hashes = TxtReportHashRe.Matches(text);
                if (hashes.Count != 1)
                {
                    result.Error = "The report is missing a valid canonical log or SHA-256 footer.";
                    return result;
                }

                Match footer = hashes[0];
                result.StoredHash = footer.Groups[1].Value;
                byte[] canonicalBytes = StrictUtf8.GetBytes(text.Substring(0, footer.Index));
                string canonicalText = StrictUtf8.GetString(canonicalBytes);
                if (!canonicalText.StartsWith("Aucdtect Wrapper ", StringComparison.Ordinal) ||
                    canonicalText.IndexOf("TRACK LIST", StringComparison.Ordinal) < 0 ||
                    canonicalText.IndexOf("ANALYZER", StringComparison.Ordinal) < 0)
                {
                    result.Error = "The report is missing a valid canonical log or SHA-256 footer.";
                    return result;
                }

                result.CalculatedHash = ComputeSha256(canonicalBytes);
                result.IsValid = string.Equals(result.StoredHash, result.CalculatedHash, StringComparison.Ordinal);
                if (!result.IsValid) result.Error = "The stored SHA-256 does not match the canonical log.";
                return result;
            }

            if (string.Equals(extension, ".html", StringComparison.OrdinalIgnoreCase))
            {
                bool hasAwSignature = text.IndexOf("BEGIN CANONICAL LOG (BASE64)", StringComparison.Ordinal) >= 0 ||
                                      (text.IndexOf("Aucdtect Wrapper", StringComparison.Ordinal) >= 0 &&
                                       text.IndexOf("class=\"log-hash\"", StringComparison.Ordinal) >= 0);
                if (!hasAwSignature) return result;
                result.IsAucdtectReport = true;

                MatchCollection canonicalBlocks = HtmlReportCanonicalRe.Matches(text);
                MatchCollection hashBlocks = HtmlReportHashBlockRe.Matches(text);
                int hashOpeningCount = Regex.Matches(text, @"<pre class=""log-hash"">").Count;
                if (canonicalBlocks.Count != 1 || hashBlocks.Count != 1 || hashOpeningCount != 1)
                {
                    result.Error = "The report is missing a valid canonical log or SHA-256 footer.";
                    return result;
                }

                // Match the complete generated footer. A valid 64-character prefix is not enough:
                // extra characters on the hash line or elsewhere inside the footer are corruption.
                string hashBlockContent = NormalizeReportLineEndings(hashBlocks[0].Groups["content"].Value);
                string[] hashLines = hashBlockContent.Split('\n');
                Match hashLine = hashLines.Length == 2 ? HtmlReportHashLineRe.Match(hashLines[0]) : Match.Empty;
                if (hashLine.Success)
                    result.StoredHash = hashLine.Groups["hash"].Value;

                string expectedHashSeparator = new string('\u2014', 72);
                if (!hashLine.Success || !string.Equals(hashLines[1], expectedHashSeparator, StringComparison.Ordinal) ||
                    !string.IsNullOrWhiteSpace(hashBlocks[0].Groups["trailing"].Value))
                {
                    result.Error = "The report is missing a valid canonical log or SHA-256 footer.";
                    return result;
                }

                // The hash footer must appear before the embedded canonical-log comment.
                if (hashBlocks[0].Index >= canonicalBlocks[0].Index)
                {
                    result.Error = "The report is missing a valid canonical log or SHA-256 footer.";
                    return result;
                }

                byte[] canonicalBytes;
                try
                {
                    string encodedCanonical = Regex.Replace(canonicalBlocks[0].Groups[1].Value, @"\s+", string.Empty);
                    canonicalBytes = Convert.FromBase64String(encodedCanonical);
                    if (!string.Equals(Convert.ToBase64String(canonicalBytes), encodedCanonical, StringComparison.Ordinal))
                    {
                        result.Error = "The canonical log is invalid or cannot be decoded.";
                        return result;
                    }
                }
                catch (FormatException)
                {
                    result.Error = "The canonical log is invalid or cannot be decoded.";
                    return result;
                }

                string canonicalText;
                try { canonicalText = StrictUtf8.GetString(canonicalBytes); }
                catch (DecoderFallbackException)
                {
                    result.Error = "The report is not valid UTF-8.";
                    return result;
                }

                if (!canonicalText.StartsWith("Aucdtect Wrapper ", StringComparison.Ordinal) ||
                    canonicalText.IndexOf("TRACK LIST", StringComparison.Ordinal) < 0 ||
                    canonicalText.IndexOf("ANALYZER", StringComparison.Ordinal) < 0)
                {
                    result.Error = "The report is missing a valid canonical log or SHA-256 footer.";
                    return result;
                }

                result.CalculatedHash = ComputeSha256(canonicalBytes);
                if (!string.Equals(result.StoredHash, result.CalculatedHash, StringComparison.Ordinal))
                {
                    result.Error = "The stored SHA-256 does not match the canonical log.";
                    return result;
                }

                if (!TryValidateHtmlReportBlockLayout(text) ||
                    !TryCompareHtmlReportMetadata(text, canonicalText) ||
                    !TryCompareHtmlTrackResults(text, canonicalText, out int trackCount, out Dictionary<string, int> trackCounts) ||
                    !TryCompareHtmlTrackSummary(text, canonicalText, trackCounts) ||
                    !TryCompareHtmlAnalyzerFooter(text, canonicalText))
                {
                    result.Error = "The visible HTML report does not match the canonical log.";
                    return result;
                }

                result.HtmlTrackCount = trackCount;
                result.IsValid = true;
                return result;
            }

            return result;
        }

        private static bool TryCompareHtmlReportMetadata(string htmlText, string canonicalText)
        {
            string[] lines = NormalizeReportLineEndings(canonicalText).Split('\n');
            if (lines.Length < 12 || !lines[0].StartsWith("Aucdtect Wrapper ", StringComparison.Ordinal))
                return false;

            // Page title and visible intro are both report data, not decoration.
            if (!lines[2].StartsWith("— / ", StringComparison.Ordinal)) return false;
            string albumName = lines[2].Substring(4);
            MatchCollection titles = HtmlReportTitleRe.Matches(htmlText);
            MatchCollection intros = HtmlReportIntroRe.Matches(htmlText);
            if (titles.Count != 1 || intros.Count != 1 ||
                !string.Equals(NormalizeHtmlVisibleWhitespace(System.Net.WebUtility.HtmlDecode(titles[0].Groups["content"].Value)),
                               NormalizeHtmlVisibleWhitespace(albumName), StringComparison.Ordinal) ||
                !string.Equals(NormalizeReportLineEndings(System.Net.WebUtility.HtmlDecode(intros[0].Groups["content"].Value)),
                               string.Join("\n", lines.Take(3)), StringComparison.Ordinal))
                return false;

            string[] keys = { "Folder", "Source", "Generated", "Conversion", "Bitrate" };
            var expected = new Dictionary<string, string>(StringComparer.Ordinal);
            int position = 3;
            if (lines[position] != string.Empty) return false;
            position++;
            const int fieldLabelWidth = 17;
            int continuationWidth = fieldLabelWidth + 2;

            foreach (string key in keys)
            {
                string prefix = key.PadRight(fieldLabelWidth) + ": ";
                if (position >= lines.Length || !lines[position].StartsWith(prefix, StringComparison.Ordinal))
                    return false;

                var value = new StringBuilder(lines[position].Substring(prefix.Length));
                position++;
                if (key == "Folder" || key == "Source")
                {
                    while (position < lines.Length &&
                           lines[position].StartsWith(new string(' ', continuationWidth), StringComparison.Ordinal))
                    {
                        value.Append('\n');
                        value.Append(lines[position].Substring(continuationWidth));
                        position++;
                    }
                }
                expected.Add(key, value.ToString());
            }

            if (position >= lines.Length || lines[position] != string.Empty) return false;
            position++;
            if (position + 2 >= lines.Length || lines[position] != "TRACK LIST" ||
                lines[position + 1].Length == 0 || lines[position + 2] != string.Empty)
                return false;
            string expectedTrackHeader = lines[position] + "\n" + lines[position + 1];

            MatchCollection tables = HtmlReportMetaTableRe.Matches(htmlText);
            if (tables.Count != 1) return false;
            string tableBody = tables[0].Groups["content"].Value;
            MatchCollection rows = HtmlReportMetaRowRe.Matches(tableBody);
            int allRows = Regex.Matches(tableBody, @"<tr\b", RegexOptions.IgnoreCase).Count;
            if (allRows != rows.Count || rows.Count != keys.Length ||
                !string.IsNullOrWhiteSpace(HtmlReportMetaRowRe.Replace(tableBody, string.Empty)))
                return false;

            for (int i = 0; i < keys.Length; i++)
            {
                string visibleKey = System.Net.WebUtility.HtmlDecode(rows[i].Groups["key"].Value);
                string rawValue = HtmlBreakStrictRe.Replace(rows[i].Groups["value"].Value, "\n");
                string visibleValue = NormalizeHtmlVisibleWhitespace(System.Net.WebUtility.HtmlDecode(rawValue));
                string expectedValue = NormalizeHtmlVisibleWhitespace(expected[keys[i]]);
                if (!string.Equals(visibleKey, keys[i], StringComparison.Ordinal) ||
                    !string.Equals(visibleValue, expectedValue, StringComparison.Ordinal))
                    return false;
            }

            MatchCollection sectionHeaders = HtmlReportSectionHeaderRe.Matches(htmlText);
            if (sectionHeaders.Count != 2 ||
                !string.Equals(NormalizeReportLineEndings(System.Net.WebUtility.HtmlDecode(sectionHeaders[0].Groups["content"].Value)),
                               expectedTrackHeader, StringComparison.Ordinal))
                return false;

            return true;
        }

        private static bool TryCompareHtmlTrackResults(
            string htmlText,
            string canonicalText,
            out int trackCount,
            out Dictionary<string, int> trackCounts)
        {
            trackCount = 0;
            trackCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            {
                { "CDDA", 0 },
                { "MPEG", 0 },
                { "UNKNOWN", 0 },
                { "ERROR", 0 }
            };

            string[] lines = NormalizeReportLineEndings(canonicalText).Split('\n');
            int listIndex = Array.IndexOf(lines, "TRACK LIST");
            int summaryIndex = Array.IndexOf(lines, "TRACK SUMMARY");
            if (listIndex < 0 || summaryIndex <= listIndex + 2 ||
                listIndex + 2 >= lines.Length || lines[listIndex + 2] != string.Empty ||
                summaryIndex - 1 < 0 || lines[summaryIndex - 1] != string.Empty)
                return false;

            var expectedTracks = new List<CanonicalReportTrack>();
            CanonicalReportTrack currentTrack = null;
            for (int i = listIndex + 3; i < summaryIndex - 1; i++)
            {
                string line = lines[i];
                Match main = CanonicalTrackLineStrictRe.Match(line);
                if (main.Success)
                {
                    string canonicalTitle = main.Groups["title"].Value;
                    // v14 adds LRI/PDI around the complete padded title for RTL safety.
                    // Remove only that outer wrapper; literal bidi controls inside a filename are data.
                    if (canonicalTitle.StartsWith("\u2066", StringComparison.Ordinal) &&
                        canonicalTitle.EndsWith("\u2069", StringComparison.Ordinal))
                    {
                        canonicalTitle = canonicalTitle.Substring(1, canonicalTitle.Length - 2);
                    }
                    canonicalTitle = canonicalTitle.TrimEnd(' ');
                    currentTrack = new CanonicalReportTrack
                    {
                        Number = main.Groups["number"].Value,
                        Title = canonicalTitle,
                        Right = main.Groups["result"].Value,
                        Kbps = main.Groups["kbps"].Value,
                    };
                    if (string.Equals(currentTrack.Right.Trim(), "UNKNOWN", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(currentTrack.Right.Trim(), "error", StringComparison.OrdinalIgnoreCase))
                        currentTrack.Right = currentTrack.Right.Trim();
                    currentTrack.Right += " [" + main.Groups["duration"].Value + "]";
                    expectedTracks.Add(currentTrack);

                    string normalizedResult = main.Groups["result"].Value.Trim();
                    if (string.Equals(normalizedResult, "UNKNOWN", StringComparison.OrdinalIgnoreCase))
                        trackCounts["UNKNOWN"]++;
                    else if (string.Equals(normalizedResult, "error", StringComparison.OrdinalIgnoreCase))
                        trackCounts["ERROR"]++;
                    else if (normalizedResult.EndsWith(" CDDA", StringComparison.OrdinalIgnoreCase))
                        trackCounts["CDDA"]++;
                    else if (normalizedResult.EndsWith(" MPEG", StringComparison.OrdinalIgnoreCase))
                        trackCounts["MPEG"]++;
                    else
                        return false;
                    continue;
                }

                if (line.StartsWith("    ! ", StringComparison.Ordinal))
                {
                    if (currentTrack == null) return false;
                    currentTrack.Messages.Add(new CanonicalReportMessage
                    {
                        Kind = ReportMessageKind.Warning,
                        Text = "! " + line.Substring(6),
                    });
                    continue;
                }
                if (line.StartsWith("    INFO: ", StringComparison.Ordinal))
                {
                    if (currentTrack == null) return false;
                    currentTrack.Messages.Add(new CanonicalReportMessage
                    {
                        Kind = ReportMessageKind.Info,
                        Text = "INFO: " + line.Substring(10),
                    });
                    continue;
                }
                if (line.StartsWith("      ", StringComparison.Ordinal))
                {
                    if (currentTrack == null || currentTrack.Messages.Count == 0) return false;
                    int last = currentTrack.Messages.Count - 1;
                    currentTrack.Messages[last].Text += " " + line.Substring(6);
                    continue;
                }

                return false;
            }

            if (expectedTracks.Count == 0) return false;
            MatchCollection tables = HtmlReportTrackTableRe.Matches(htmlText);
            if (tables.Count != 1) return false;
            string tableBody = tables[0].Groups[1].Value;
            MatchCollection rows = HtmlReportTableRowElementRe.Matches(tableBody);
            int allRows = Regex.Matches(tableBody, @"<tr\b", RegexOptions.IgnoreCase).Count;
            if (rows.Count != allRows ||
                !string.IsNullOrWhiteSpace(HtmlReportTableRowElementRe.Replace(tableBody, string.Empty)))
                return false;

            int expectedIndex = 0;
            CanonicalReportTrack activeTrack = null;
            int messageIndex = 0;
            foreach (Match row in rows)
            {
                Match main = HtmlReportTrackMainRowStrictRe.Match(row.Value);
                if (main.Success)
                {
                    if (activeTrack != null && messageIndex != activeTrack.Messages.Count) return false;
                    if (expectedIndex >= expectedTracks.Count) return false;

                    CanonicalReportTrack expectedTrack = expectedTracks[expectedIndex++];
                    string left = NormalizeHtmlVisibleWhitespace(System.Net.WebUtility.HtmlDecode(main.Groups["left"].Value));
                    string dash = System.Net.WebUtility.HtmlDecode(main.Groups["dash"].Value);
                    string right = NormalizeHtmlVisibleWhitespace(System.Net.WebUtility.HtmlDecode(main.Groups["right"].Value));
                    string kbps = NormalizeHtmlVisibleWhitespace(System.Net.WebUtility.HtmlDecode(main.Groups["kbps"].Value));
                    string expectedLeft = NormalizeHtmlVisibleWhitespace("File " + expectedTrack.Number + ". " + expectedTrack.Title);
                    if (!string.Equals(left, expectedLeft, StringComparison.Ordinal) ||
                        !string.Equals(dash, "-", StringComparison.Ordinal) ||
                        !string.Equals(right, NormalizeHtmlVisibleWhitespace(expectedTrack.Right), StringComparison.Ordinal) ||
                        !string.Equals(kbps, NormalizeHtmlVisibleWhitespace(expectedTrack.Kbps), StringComparison.Ordinal))
                        return false;

                    activeTrack = expectedTrack;
                    messageIndex = 0;
                    continue;
                }

                Match warning = HtmlReportTrackWarningRowStrictRe.Match(row.Value);
                Match info = warning.Success ? null : HtmlReportTrackInfoRowStrictRe.Match(row.Value);
                if ((!warning.Success && (info == null || !info.Success)) || activeTrack == null ||
                    messageIndex >= activeTrack.Messages.Count)
                    return false;

                CanonicalReportMessage expectedMessage = activeTrack.Messages[messageIndex];
                ReportMessageKind actualKind = warning.Success ? ReportMessageKind.Warning : ReportMessageKind.Info;
                if (actualKind != expectedMessage.Kind) return false;

                string visibleMessage = System.Net.WebUtility.HtmlDecode(
                    warning.Success ? warning.Groups["warning"].Value : info.Groups["info"].Value);
                if (!string.Equals(ReportWhitespaceRe.Replace(visibleMessage, " ").Trim(),
                                   ReportWhitespaceRe.Replace(expectedMessage.Text, " ").Trim(),
                                   StringComparison.Ordinal))
                    return false;
                messageIndex++;
            }

            if (activeTrack != null && messageIndex != activeTrack.Messages.Count) return false;
            if (expectedIndex != expectedTracks.Count) return false;
            trackCount = expectedTracks.Count;
            return true;
        }

        private static bool TryCompareHtmlAnalyzerFooter(string htmlText, string canonicalText)
        {
            string[] lines = NormalizeReportLineEndings(canonicalText).Split('\n');
            int analyzerIndex = Array.IndexOf(lines, "ANALYZER");
            if (analyzerIndex < 0 || lines.Length < analyzerIndex + 3 ||
                lines[lines.Length - 1] != string.Empty || lines[lines.Length - 2] != string.Empty)
                return false;

            string expected = string.Join("\n", lines.Skip(analyzerIndex).Take(lines.Length - analyzerIndex - 2));
            MatchCollection footers = HtmlReportAnalyzerFooterRe.Matches(htmlText);
            if (footers.Count != 1) return false;
            string visible = NormalizeReportLineEndings(System.Net.WebUtility.HtmlDecode(footers[0].Groups["content"].Value));
            return string.Equals(visible, expected, StringComparison.Ordinal);
        }

        private static bool TryValidateHtmlReportBlockLayout(string htmlText)
        {
            MatchCollection logBlocks = HtmlReportLogBlockOpenRe.Matches(htmlText);
            MatchCollection intros = HtmlReportIntroRe.Matches(htmlText);
            MatchCollection metaTables = HtmlReportMetaTableRe.Matches(htmlText);
            MatchCollection sectionHeaders = HtmlReportSectionHeaderRe.Matches(htmlText);
            MatchCollection trackTables = HtmlReportTrackTableRe.Matches(htmlText);
            MatchCollection summaryTables = HtmlReportSummaryTableElementRe.Matches(htmlText);
            MatchCollection analyzerFooters = HtmlReportAnalyzerFooterRe.Matches(htmlText);
            MatchCollection hashBlocks = HtmlReportHashBlockRe.Matches(htmlText);

            MatchCollection documents = HtmlReportDocumentRe.Matches(htmlText);
            MatchCollection bodies = HtmlReportBodyRe.Matches(htmlText);
            MatchCollection canonicalBlocks = HtmlReportCanonicalRe.Matches(htmlText);
            if (HtmlReportScriptRe.IsMatch(htmlText) || documents.Count != 1 ||
                logBlocks.Count != 1 || intros.Count != 1 || metaTables.Count != 1 ||
                sectionHeaders.Count != 2 || trackTables.Count != 1 || summaryTables.Count != 1 ||
                analyzerFooters.Count != 1 || hashBlocks.Count != 1 || bodies.Count != 1 || canonicalBlocks.Count != 1)
                return false;

            Match[] ordered =
            {
                intros[0], metaTables[0], sectionHeaders[0], trackTables[0],
                sectionHeaders[1], summaryTables[0], analyzerFooters[0], hashBlocks[0]
            };

            int cursor = logBlocks[0].Index + logBlocks[0].Length;
            foreach (Match element in ordered)
            {
                if (element.Index < cursor ||
                    !string.IsNullOrWhiteSpace(htmlText.Substring(cursor, element.Index - cursor)))
                    return false;
                cursor = element.Index + element.Length;
            }

            // The Base64 canonical payload is hidden in a comment. Outside the verified
            // report container, the HTML body must contain no additional visible content.
            Match body = bodies[0];
            int bodyStart = body.Groups["content"].Index;
            int bodyEnd = bodyStart + body.Groups["content"].Length;
            int logStart = logBlocks[0].Index;
            Match hashBlock = hashBlocks[0];
            int logEnd = hashBlock.Index + hashBlock.Length; // Includes the closing .log-block div.
            int canonicalStart = canonicalBlocks[0].Index;
            int canonicalEnd = canonicalStart + canonicalBlocks[0].Length;
            if (logStart < bodyStart || logEnd > bodyEnd || canonicalStart < logEnd || canonicalEnd > bodyEnd)
                return false;

            bool canonicalIsCommented = false;
            foreach (Match comment in HtmlReportCommentRe.Matches(htmlText))
            {
                if (canonicalStart >= comment.Index && canonicalEnd <= comment.Index + comment.Length)
                {
                    canonicalIsCommented = true;
                    break;
                }
            }
            if (!canonicalIsCommented) return false;

            string outsideLogBlock = htmlText.Substring(bodyStart, logStart - bodyStart) +
                                     htmlText.Substring(logEnd, bodyEnd - logEnd);
            outsideLogBlock = HtmlReportCommentRe.Replace(outsideLogBlock, string.Empty);
            return string.IsNullOrWhiteSpace(outsideLogBlock);
        }

        private static bool TryCompareHtmlTrackSummary(
            string htmlText,
            string canonicalText,
            Dictionary<string, int> trackCounts)
        {
            MatchCollection canonicalSections = CanonicalSummarySectionRe.Matches(canonicalText);
            if (canonicalSections.Count != 1) return false;

            Match canonicalSection = canonicalSections[0];
            string expectedHeader = "TRACK SUMMARY\n" + canonicalSection.Groups["separator"].Value;

            MatchCollection htmlHeaders = HtmlReportSummaryHeaderRe.Matches(htmlText);
            if (htmlHeaders.Count != 1) return false;
            string visibleHeader = NormalizeReportLineEndings(
                System.Net.WebUtility.HtmlDecode(htmlHeaders[0].Groups["content"].Value));
            if (!string.Equals(visibleHeader, expectedHeader, StringComparison.Ordinal)) return false;

            var canonicalSummary = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var canonicalOrder = new List<string>();
            string summaryBody = NormalizeReportLineEndings(canonicalSection.Groups["body"].Value);
            foreach (string rawLine in summaryBody.Split('\n'))
            {
                if (string.IsNullOrWhiteSpace(rawLine)) continue;
                Match row = CanonicalSummaryRowRe.Match(rawLine);
                if (!row.Success) return false;

                string key = row.Groups["key"].Value.ToUpperInvariant();
                if (canonicalSummary.ContainsKey(key) ||
                    !int.TryParse(row.Groups["value"].Value, NumberStyles.None,
                                  CultureInfo.InvariantCulture, out int value))
                    return false;

                canonicalSummary.Add(key, value);
                canonicalOrder.Add(key);
            }

            // AW always writes CDDA, MPEG and UNKNOWN in that order; ERROR appears only when non-zero.
            if (canonicalOrder.Count < 3 || canonicalOrder.Count > 4 ||
                canonicalOrder[0] != "CDDA" || canonicalOrder[1] != "MPEG" || canonicalOrder[2] != "UNKNOWN")
                return false;
            if (canonicalOrder.Count == 4 && canonicalOrder[3] != "ERROR") return false;
            if (canonicalSummary.ContainsKey("ERROR") && canonicalSummary["ERROR"] <= 0) return false;

            foreach (string key in new[] { "CDDA", "MPEG", "UNKNOWN", "ERROR" })
            {
                int canonicalValue;
                int tracksValue;
                bool hasCanonical = canonicalSummary.TryGetValue(key, out canonicalValue);
                bool hasTracks = trackCounts.TryGetValue(key, out tracksValue);
                if (!hasTracks || (hasCanonical ? canonicalValue != tracksValue : tracksValue != 0))
                    return false;
            }

            MatchCollection summaryTables = HtmlReportSummaryTableRe.Matches(htmlText);
            if (summaryTables.Count != 1 ||
                !string.IsNullOrWhiteSpace(summaryTables[0].Groups["trailing"].Value))
                return false;

            string summaryTableBody = summaryTables[0].Groups["content"].Value;
            MatchCollection htmlRows = HtmlReportSummaryRowRe.Matches(summaryTableBody);
            int allTableRows = Regex.Matches(summaryTableBody, @"<tr\b", RegexOptions.IgnoreCase).Count;
            if (allTableRows != htmlRows.Count || htmlRows.Count != canonicalOrder.Count)
                return false;

            // Do not silently ignore malformed rows or arbitrary text inserted into the summary table.
            string unparsedTableContent = HtmlReportSummaryRowRe.Replace(summaryTableBody, string.Empty);
            if (!string.IsNullOrWhiteSpace(unparsedTableContent)) return false;

            for (int i = 0; i < htmlRows.Count; i++)
            {
                string htmlKey = System.Net.WebUtility.HtmlDecode(htmlRows[i].Groups["key"].Value);
                string htmlValue = System.Net.WebUtility.HtmlDecode(htmlRows[i].Groups["value"].Value);
                string expectedKey = canonicalOrder[i];
                string expectedValue = canonicalSummary[expectedKey].ToString(CultureInfo.InvariantCulture);
                if (!string.Equals(htmlKey, expectedKey, StringComparison.Ordinal) ||
                    !string.Equals(htmlValue, expectedValue, StringComparison.Ordinal))
                    return false;
            }

            return true;
        }

        private static string NormalizeReportLineEndings(string value)
        {
            return (value ?? string.Empty).Replace("\r\n", "\n").Replace("\r", "\n");
        }

        // HTML table cells and metadata use normal white-space collapsing in the browser.
        // Normalize horizontal HTML whitespace per explicit line so <br> boundaries remain significant.
        private static string NormalizeHtmlVisibleWhitespace(string value)
        {
            string[] lines = NormalizeReportLineEndings(value).Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                lines[i] = Regex.Replace(lines[i], @"[ \t\f]+", " ").Trim(' ');
            }
            return string.Join("\n", lines);
        }

        private static string NormalizeReportVerdict(string verdict)
        {
            return ReportWhitespaceRe.Replace(verdict ?? string.Empty, " ").Trim();
        }

        private static string ComputeSha256(byte[] data)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] digest = sha.ComputeHash(data);
                var builder = new StringBuilder(digest.Length * 2);
                foreach (byte value in digest)
                    builder.Append(value.ToString("X2", CultureInfo.InvariantCulture));
                return builder.ToString();
            }
        }

        private void StartRunTimer()
        {
            runWatch.Restart();
            runStartedAt = DateTime.Now;
            if (runTimer == null)
            {
                runTimer = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(250)
                };
                runTimer.Tick += (s2, e2) => UpdateTimeText();
            }
            UpdateTimeText();
            showTime = true;
            UpdateStats(); // shows the stats line (zeros) with the time right away
            runTimer.Start();
        }

        private void StopRunTimer()
        {
            runWatch.Stop();
            if (runTimer != null) runTimer.Stop();
            if (showTime) UpdateTimeText();
        }

        private void StartProcess()
        {
            // Checked first: if AW.exe is missing, leave the interface (and any previous list) untouched.
            string exePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "AW.exe");
            if (!File.Exists(exePath))
            {
                LauncherMessageBox(L("AW.exe not found"), AppTitle, MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            if (!TryResolveTempDirectory(out string runTempDirectory, out string processTempOverride, out string tempDirectoryError))
            {
                LauncherMessageBox(L("The selected temporary folder cannot be used. Choose a writable folder with an ASCII path or an ASCII 8.3 short path.") +
                    "\n\n" + tempDirectoryError, AppTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            CloseActiveSpectrogramPreview();
            System.Threading.Interlocked.Exchange(ref takcRequiredWarningShown, 0);
            isRunning = true;
            stopRequested = false;
            stopTask = null;
            openReportBtn.IsEnabled = false;
            SetChinVisibility(statsText, false);
            SetSpectroCounterVisibility(false);
            SetChinVisibility(timeBox, false);
            showTime = false;
            ResetReports();
            spectroSavedCount = 0;
            spectroLiveCount = 0;
            spectroCountFromReport = false;

            // Every track goes back to "Queued" (this also covers running the same list a second time).
            BuildQueuePreview();
            foreach (var t in tracks) t.RunActive = true; // "Queued" starts blinking
            UpdateTaskbarProgress();
            UpdateWindowTitle();
            UpdateDropHintVisibility();
            UpdateToolbarState();

            stdoutClosed = false;
            stderrClosed = false;
            processExited = false;
            pendingExitCode = -1;
            finishHandled = false;

            string jobsValue = GetJobsArg();

            // Every input (folder or file) is its own argument; a very long list goes through a text file instead
            // (the command line is limited to about 32,000 characters).
            string inputArgs = string.Join(" ", inputPaths.Select(QuoteArg));
            if (inputArgs.Length > MaxInputArgsLength)
            {
                try
                {
                    string listFile = Path.Combine(runTempDirectory,
                        "AWLauncher_inputs_" + Guid.NewGuid().ToString("N") + ".txt");
                    File.WriteAllLines(listFile, inputPaths, new UTF8Encoding(true));
                    pathsFileTemp = listFile;
                    inputArgs = "--paths-file " + QuoteArg(listFile);
                }
                catch (Exception ex)
                {
                    LauncherMessageBox(L("Unable to prepare the folder list:") + "\n\n" + ex.Message, AppTitle,
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    ResetInterface();
                    return;
                }
            }
            string args = inputArgs + " --protocol --md5-offer --jobs " + jobsValue;
            args += " --report-theme " + (reportTheme == "Light" ? "light" : "dark");
            if (logFormat == "Txt") args += " --log-format txt";
            if (optimizePng) args += " --optimize-png";
            lastRunMode = CurrentMode;
            switch (CurrentMode)
            {
                case RunMode.NoFiles: args += " --no-files"; break;
                case RunMode.SpectroOnly: args += " --spectro-only"; break;
                case RunMode.AuCDtectOnly: args += " --aucdtect-only"; break;
                case RunMode.SpectroAll: args += " --spectro-all"; break;
            }

            var process = new Process();
            process.StartInfo.FileName = exePath;
            process.StartInfo.Arguments = args;
            process.StartInfo.UseShellExecute = false;
            ApplyTempDirectoryEnvironment(process.StartInfo, processTempOverride);
            process.StartInfo.CreateNoWindow = true;
            process.StartInfo.RedirectStandardOutput = true;
            process.StartInfo.RedirectStandardError = true;
            process.StartInfo.RedirectStandardInput = true; // answer to @MD5_WAIT
            process.StartInfo.StandardOutputEncoding = Encoding.UTF8;
            process.StartInfo.StandardErrorEncoding = Encoding.UTF8;
            process.EnableRaisingEvents = true;

            currentProcess = process;
            lock (integrityOffers) integrityOffers.Clear();
            integritySession = null;
            integrityWaiting = false;
            lock (stderrBufferLock) stderrBuffer.Clear();

            process.OutputDataReceived += (s, a) =>
            {
                if (a.Data == null)
                {
                    lock (finishLock) { stdoutClosed = true; }
                    TryFinish(process);
                    return;
                }
                if (string.IsNullOrEmpty(a.Data)) return;

                HandleProtocolLine(a.Data);
            };

            process.ErrorDataReceived += (s, a) =>
            {
                if (a.Data == null)
                {
                    lock (finishLock) { stderrClosed = true; }
                    TryFinish(process);
                    return;
                }
                if (string.IsNullOrEmpty(a.Data)) return;

                string captured = a.Data.Length > MaxStderrLineLength
                    ? a.Data.Substring(0, MaxStderrLineLength) + "…"
                    : a.Data;
                lock (stderrBufferLock)
                {
                    if (stderrBuffer.Count >= MaxStderrLines)
                        stderrBuffer.Dequeue();
                    stderrBuffer.Enqueue(captured);
                }
                Debug.WriteLine("[stderr] " + a.Data);
            };

            process.Exited += (s, e) =>
            {
                int exitCode = -1;
                try { exitCode = process.ExitCode; } catch { }
                lock (finishLock)
                {
                    processExited = true;
                    pendingExitCode = exitCode;
                }
                TryFinish(process);
            };

            try
            {
                process.Start();
                StartRunTimer();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
            }
            catch (Exception ex)
            {
                LauncherMessageBox(L("Failed to start AW.exe:") + "\n\n" + ex.Message, AppTitle,
                    MessageBoxButton.OK, MessageBoxImage.Error);
                currentProcess = null;
                process.Dispose();
                ResetInterface();
            }
        }

        // Localized text for per-track warnings and fatal ERROR details sent by AW.py.
        // One shared icon is used; its tooltip lists every applicable reason.
        private string GetTrackWarningText(string code)
        {
            string key = (code ?? "").Trim().ToUpperInvariant();
            if (key == "DECODE")
                return L("The source FLAC may not have decoded completely. The auCDtect result may be unreliable.");

            switch (uiLanguage)
            {
                case "de":
                    switch (key)
                    {
                        case "SOURCE_INFO": return "Die Quellmetadaten der FLAC-Datei konnten nicht gelesen werden.";
                        case "DURATION": return "Die Dauer der Quelldatei konnte nicht ermittelt werden.";
                        case "SPECTROGRAM": return "Das Spektrogramm konnte nicht erstellt werden.";
                        case "HASH": return "Der SHA-256-Hash konnte nicht berechnet werden; ein Platzhalter wurde verwendet.";
                        case "CONVERSION_FAILED": return "Die Audiokonvertierung ist fehlgeschlagen; auCDtect wurde nicht ausgeführt.";
                        case "DISK_FULL": return "Der temporäre Speicherplatz ist erschöpft; die Audiokonvertierung wurde nicht abgeschlossen.";
                        case "ANALYSIS_FAILED": return "auCDtect konnte die Analyse nicht abschließen oder kein gültiges Ergebnis liefern.";
                        case "PROCESSING_FAILED": return "Die Trackverarbeitung wurde wegen eines unerwarteten internen Fehlers abgebrochen.";
                    }
                    break;
                case "es":
                    switch (key)
                    {
                        case "SOURCE_INFO": return "No se pudieron leer los metadatos de origen del archivo FLAC.";
                        case "DURATION": return "No se pudo determinar la duración del archivo de origen.";
                        case "SPECTROGRAM": return "No se pudo crear el espectrograma.";
                        case "HASH": return "No se pudo calcular el hash SHA-256; se utilizó un valor provisional.";
                        case "CONVERSION_FAILED": return "Falló la conversión de audio; no se ejecutó auCDtect.";
                        case "DISK_FULL": return "No queda espacio temporal disponible; no se completó la conversión de audio.";
                        case "ANALYSIS_FAILED": return "auCDtect no pudo completar el análisis o devolver un resultado válido.";
                        case "PROCESSING_FAILED": return "El procesamiento de la pista se interrumpió por un error interno inesperado.";
                    }
                    break;
                case "fr":
                    switch (key)
                    {
                        case "SOURCE_INFO": return "Impossible de lire les métadonnées source du fichier FLAC.";
                        case "DURATION": return "Impossible de déterminer la durée du fichier source.";
                        case "SPECTROGRAM": return "Impossible de créer le spectrogramme.";
                        case "HASH": return "Impossible de calculer le hachage SHA-256 ; une valeur de remplacement a été utilisée.";
                        case "CONVERSION_FAILED": return "La conversion audio a échoué ; auCDtect n’a pas été exécuté.";
                        case "DISK_FULL": return "L’espace temporaire est insuffisant ; la conversion audio n’a pas été terminée.";
                        case "ANALYSIS_FAILED": return "auCDtect n’a pas pu terminer l’analyse ou fournir un résultat valide.";
                        case "PROCESSING_FAILED": return "Le traitement de cette piste a été interrompu par une erreur interne inattendue.";
                    }
                    break;
                case "it":
                    switch (key)
                    {
                        case "SOURCE_INFO": return "Impossibile leggere i metadati sorgente del file FLAC.";
                        case "DURATION": return "Impossibile determinare la durata del file sorgente.";
                        case "SPECTROGRAM": return "Impossibile creare lo spettrogramma.";
                        case "HASH": return "Impossibile calcolare l'hash SHA-256; è stato utilizzato un valore segnaposto.";
                        case "CONVERSION_FAILED": return "Conversione audio non riuscita; auCDtect non è stato avviato.";
                        case "DISK_FULL": return "Spazio temporaneo esaurito; la conversione audio non è stata completata.";
                        case "ANALYSIS_FAILED": return "auCDtect non è riuscito a completare l'analisi o a restituire un risultato valido.";
                        case "PROCESSING_FAILED": return "L'elaborazione della traccia è stata interrotta da un errore interno imprevisto.";
                    }
                    break;
                case "pl":
                    switch (key)
                    {
                        case "SOURCE_INFO": return "Nie udało się odczytać metadanych źródłowych pliku FLAC.";
                        case "DURATION": return "Nie udało się ustalić czasu trwania pliku źródłowego.";
                        case "SPECTROGRAM": return "Nie udało się utworzyć spektrogramu.";
                        case "HASH": return "Nie udało się obliczyć skrótu SHA-256; użyto wartości zastępczej.";
                        case "CONVERSION_FAILED": return "Konwersja audio nie powiodła się; auCDtect nie został uruchomiony.";
                        case "DISK_FULL": return "Brak wolnego miejsca tymczasowego; konwersja audio nie została ukończona.";
                        case "ANALYSIS_FAILED": return "auCDtect nie zdołał ukończyć analizy lub zwrócić prawidłowego wyniku.";
                        case "PROCESSING_FAILED": return "Przetwarzanie utworu zostało przerwane z powodu nieoczekiwanego błędu wewnętrznego.";
                    }
                    break;
                case "pt":
                    switch (key)
                    {
                        case "SOURCE_INFO": return "Não foi possível ler os metadados de origem do ficheiro FLAC.";
                        case "DURATION": return "Não foi possível determinar a duração do ficheiro de origem.";
                        case "SPECTROGRAM": return "Não foi possível criar o espetrograma.";
                        case "HASH": return "Não foi possível calcular o hash SHA-256; foi utilizado um valor provisório.";
                        case "CONVERSION_FAILED": return "A conversão de áudio falhou; o auCDtect não foi executado.";
                        case "DISK_FULL": return "Não há espaço temporário disponível; a conversão de áudio não foi concluída.";
                        case "ANALYSIS_FAILED": return "O auCDtect não conseguiu concluir a análise ou devolver um resultado válido.";
                        case "PROCESSING_FAILED": return "O processamento da faixa foi interrompido por um erro interno inesperado.";
                    }
                    break;
                case "ru":
                    switch (key)
                    {
                        case "SOURCE_INFO": return "Не удалось прочитать исходные метаданные FLAC-файла.";
                        case "DURATION": return "Не удалось определить длительность исходного файла.";
                        case "SPECTROGRAM": return "Не удалось создать спектрограмму.";
                        case "HASH": return "Не удалось вычислить SHA-256; использована заглушка вместо хеша.";
                        case "CONVERSION_FAILED": return "Не удалось преобразовать аудио; auCDtect не запускался.";
                        case "DISK_FULL": return "Недостаточно места на временном диске; преобразование аудио не завершено.";
                        case "ANALYSIS_FAILED": return "auCDtect не смог завершить анализ или вернуть корректный результат.";
                        case "PROCESSING_FAILED": return "Обработка трека прервана из-за непредвиденной внутренней ошибки.";
                    }
                    break;
                case "uk":
                    switch (key)
                    {
                        case "SOURCE_INFO": return "Не вдалося прочитати вихідні метадані FLAC-файлу.";
                        case "DURATION": return "Не вдалося визначити тривалість вихідного файлу.";
                        case "SPECTROGRAM": return "Не вдалося створити спектрограму.";
                        case "HASH": return "Не вдалося обчислити SHA-256; використано замінник хешу.";
                        case "CONVERSION_FAILED": return "Не вдалося перетворити аудіо; auCDtect не запускався.";
                        case "DISK_FULL": return "Недостатньо місця на тимчасовому диску; перетворення аудіо не завершено.";
                        case "ANALYSIS_FAILED": return "auCDtect не зміг завершити аналіз або повернути коректний результат.";
                        case "PROCESSING_FAILED": return "Обробку треку перервано через неочікувану внутрішню помилку.";
                    }
                    break;
                case "ja":
                    switch (key)
                    {
                        case "SOURCE_INFO": return "FLAC のソースメタデータを読み取れませんでした。";
                        case "DURATION": return "ソースファイルの再生時間を特定できませんでした。";
                        case "SPECTROGRAM": return "スペクトログラムを作成できませんでした。";
                        case "HASH": return "SHA-256 を計算できませんでした。代替値を使用しました。";
                        case "CONVERSION_FAILED": return "音声の変換に失敗したため、auCDtect は実行されませんでした。";
                        case "DISK_FULL": return "一時領域の空き容量が不足しているため、音声の変換を完了できませんでした。";
                        case "ANALYSIS_FAILED": return "auCDtect が解析を完了できなかったか、有効な結果を返しませんでした。";
                        case "PROCESSING_FAILED": return "予期しない内部エラーにより、トラックの処理が中断されました。";
                    }
                    break;
                case "zh":
                    switch (key)
                    {
                        case "SOURCE_INFO": return "无法读取 FLAC 源文件元数据。";
                        case "DURATION": return "无法确定源文件的时长。";
                        case "SPECTROGRAM": return "无法创建频谱图。";
                        case "HASH": return "无法计算 SHA-256；已使用占位值。";
                        case "CONVERSION_FAILED": return "音频转换失败；未运行 auCDtect。";
                        case "DISK_FULL": return "临时存储空间不足；音频转换未能完成。";
                        case "ANALYSIS_FAILED": return "auCDtect 无法完成分析或未返回有效结果。";
                        case "PROCESSING_FAILED": return "发生意外内部错误，音轨处理已中断。";
                    }
                    break;
            }

            switch (key)
            {
                case "SOURCE_INFO": return "Could not read the FLAC source metadata.";
                case "DURATION": return "The source duration could not be determined.";
                case "SPECTROGRAM": return "The spectrogram could not be created.";
                case "HASH": return "The SHA-256 hash could not be calculated; a placeholder was used.";
                case "CONVERSION_FAILED": return "Audio conversion failed; auCDtect analysis was not run.";
                case "DISK_FULL": return "Temporary storage ran out of space; audio conversion was not completed.";
                case "ANALYSIS_FAILED": return "auCDtect could not complete the analysis or return a valid result.";
                case "PROCESSING_FAILED": return "Track processing stopped because of an unexpected internal error.";
                default: return null;
            }
        }

        private void AddTrackWarning(TrackViewModel vm, string warningText)
        {
            if (vm == null || string.IsNullOrWhiteSpace(warningText)) return;

            string current = vm.TrackWarningToolTip ?? "";
            string[] existingLines = current.Split(
                new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
            if (Array.IndexOf(existingLines, warningText) >= 0) return;

            vm.TrackWarningToolTip = string.IsNullOrEmpty(current)
                ? warningText
                : current + Environment.NewLine + warningText;
            vm.HasTrackWarning = true;
        }

        // Lets one analysis attempt (or window session) show the missing-bundled-Takc warning once again.
        internal void ResetTakcRequiredNotice()
        {
            System.Threading.Interlocked.Exchange(ref takcRequiredWarningShown, 0);
        }

        internal void ShowTakcRequiredWarning(string sourcePath)
        {
            ShowTakcRequiredWarning(this, sourcePath);
        }

        internal void ShowTakcRequiredWarning(Window dialogOwner, string sourcePath)
        {
            if (System.Threading.Interlocked.Exchange(ref takcRequiredWarningShown, 1) != 0)
                return;

            string file = "";
            if (!string.IsNullOrWhiteSpace(sourcePath))
            {
                try { file = Path.GetFileName(sourcePath.Trim()); }
                catch { file = sourcePath.Trim(); }
            }
            Action show = () =>
            {
                if (!IsLoaded || Dispatcher.HasShutdownStarted) return;
                string message = L("The bundled FFmpeg cannot decode this TAK stream type.") +
                    "\n\n" + L("The bundled Takc.exe is missing from the tools folder. Restore it and restart Aucdtect Wrapper.");
                if (!string.IsNullOrWhiteSpace(file))
                    message += "\n\n" + L("File:") + "\n" + file;
                Window owner = dialogOwner != null && dialogOwner.IsLoaded ? dialogOwner : this;
                LauncherMessageBox(owner, message, L("Additional TAK decoder required"),
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            };

            if (Dispatcher.CheckAccess())
                show();
            else if (!Dispatcher.HasShutdownStarted)
                Dispatcher.BeginInvoke(show);
        }
    }
}
