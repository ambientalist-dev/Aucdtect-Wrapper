// SPDX-License-Identifier: GPL-3.0-or-later
// Core members for the MainWindow partial class.
// Keeping these members in a separate partial file organizes the 0.7.4 UI,
// localization, settings and process-management files remain unchanged.
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Microsoft.Win32;

namespace AWLauncherWpf
{
    public partial class MainWindow
    {
        private void MainWindow_DragEnter(object sender, DragEventArgs e)
        {
            if (reportDropSurface != null && reportDropSurface.IsMouseOver)
            {
                e.Handled = true;
                return;
            }
            if (isRunning || preparingInputs || !e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                e.Effects = DragDropEffects.None;
                return;
            }
            e.Effects = DragDropEffects.Copy;
            dropOverlay.Visibility = Visibility.Visible;
        }

        private void MainWindow_DragLeave(object sender, DragEventArgs e)
        {
            dropOverlay.Visibility = Visibility.Collapsed;
        }

        private void MainWindow_Drop(object sender, DragEventArgs e)
        {
            dropOverlay.Visibility = Visibility.Collapsed;
            if (reportDropSurface != null && reportDropSurface.IsMouseOver)
            {
                e.Handled = true;
                return;
            }
            if (isRunning || preparingInputs) return;

            if (!(e.Data.GetData(DataFormats.FileDrop) is string[] dropped) || dropped.Length == 0)
                return;

            // Folders as-is; files only if AW.py can analyze them.
            var accepted = dropped
                .Where(p => DirectoryExistsForLauncher(p) ||
                            (FileExistsForLauncher(p) && SupportedExt.Contains(Path.GetExtension(p))))
                .Select(NormalizeShellPath)
                .ToList();

            if (accepted.Count == 0) return;

            BeginAnalysis(accepted, true);
        }

        private void AddFolder()
        {
            if (isRunning || preparingInputs) return;

            // Open in the parent of the last picked folder with that folder pre-selected,
            // so the next album sits right beside it; never in a random Windows-remembered place.
            string anchor = AddDialogHistoryAnchor();
            string startFolder = anchor ?? AddDialogFallbackFolder(), selectName = null;
            if (anchor != null)
            {
                string trimmed = anchor.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string parent = null;
                try { parent = Path.GetDirectoryName(trimmed); } catch { }
                if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
                {
                    startFolder = parent;
                    selectName = Path.GetFileName(trimmed);
                }
            }
            string selected = NativeFolderBrowserDialog.Show(this, L("Select folder"), startFolder, selectName);
            if (selected != null)
            {
                RememberAddPath(selected);
                BeginAnalysis(new List<string> { selected });
            }
        }

        private List<string> SelectAudioFiles(Window owner, bool multiselect)
        {
            string exts = string.Join(";", SupportedExt.OrderBy(x => x).Select(x => "*" + x));
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = L("Select audio files"),
                Multiselect = multiselect,
                CheckFileExists = true,
                Filter = L("Audio files") + " (" + exts + ")|" + exts + "|" + L("All files") + " (*.*)|*.*"
            };
            string start = AddDialogAnchor();
            if (!string.IsNullOrWhiteSpace(start) && Directory.Exists(start))
                dlg.InitialDirectory = start;
            if (dlg.ShowDialog(owner) != true || dlg.FileNames == null || dlg.FileNames.Length == 0)
                return new List<string>();

            RememberAddPath(Path.GetDirectoryName(dlg.FileNames[0]));
            return dlg.FileNames
                .Where(f => !string.IsNullOrWhiteSpace(f) && SupportedExt.Contains(Path.GetExtension(f)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private void AddFiles()
        {
            if (isRunning || preparingInputs) return;

            string exts = string.Join(";", SupportedExt.OrderBy(x => x).Select(x => "*" + x));
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = L("Select audio files"),
                Multiselect = true,
                CheckFileExists = true,
                Filter = L("Audio files") + " (" + exts + ")|" + exts + "|" + L("All files") + " (*.*)|*.*"
            };
            string filesStart = AddDialogAnchor();
            if (filesStart != null)
                dlg.InitialDirectory = filesStart;

            if (dlg.ShowDialog(this) != true) return;

            if (dlg.FileNames.Length > 0)
                RememberAddPath(Path.GetDirectoryName(dlg.FileNames[0]));

            var accepted = dlg.FileNames
                .Where(f => SupportedExt.Contains(Path.GetExtension(f)))
                .ToList();
            if (accepted.Count == 0) return;

            if (autoStart)
            {
                SetInputs(accepted);
                StartProcess();
            }
            else
            {
                HoldInputs(accepted);
            }
        }

        private void UpdateToolbarState()
        {
            if (addBtn == null) return;
            addBtn.IsEnabled = !isRunning;
            // Start analysis and Stop share one button.
            UpdateRunButton();
            modeCombo.IsEnabled = !isRunning;
            bool hasResults = !isRunning && tracks.Count > 0;
            bool canSaveLog = hasResults && tracks.Any(t => t.IsDone);
            clearIconBtn.IsEnabled = hasResults;
            saveIconBtn.IsEnabled = canSaveLog;
            UpdateTrackNavigation();
        }

        // Removes both keyboard and logical focus; the next Tab starts from the first control.
        private bool ResetWindowFocus()
        {
            IInputElement focused = Keyboard.FocusedElement;
            if (focused == null || ReferenceEquals(focused, this)) return false;
            // Logical focus goes first, otherwise focusing the window jumps back to the same control.
            FocusManager.SetFocusedElement(this, null);
            Keyboard.Focus(this);
            return true;
        }

        private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Tab) keyboardFocusShown = true;
            if (e.Handled || e.IsRepeat) return;
            if ((modeCombo != null && modeCombo.IsDropDownOpen) ||
                (addMenuPopup != null && addMenuPopup.IsOpen) ||
                (spectroPopup != null && spectroPopup.IsOpen) ||
                (trackContextMenu != null && trackContextMenu.IsOpen))
                return;

            ModifierKeys modifiers = Keyboard.Modifiers;

            if (e.Key == Key.Escape && modifiers == ModifierKeys.None)
            {
                bool frameShown = keyboardFocusShown;
                keyboardFocusShown = false;
                if (ResetWindowFocus())
                {
                    e.Handled = true;
                    // While running, the Esc that removes a Tab focus frame must not also stop the run.
                    if (frameShown && isRunning) return;
                }
            }

            if (e.OriginalSource is TextBoxBase) return;

            if (e.Key == Key.Z && modifiers == ModifierKeys.Control)
            {
                if (!isRunning && !preparingInputs && lastQueueRemovalUndo != null)
                {
                    UndoLastQueueRemoval();
                    e.Handled = true;
                }
            }
            else if (e.Key == Key.A && modifiers == ModifierKeys.Control)
            {
                if (listView != null && listView.IsKeyboardFocusWithin && listView.Items.Count > 0)
                {
                    listView.SelectAll();
                    e.Handled = true;
                }
            }
            else if (e.Key == Key.C && modifiers == ModifierKeys.Control)
            {
                if (listView != null && listView.IsKeyboardFocusWithin && listView.SelectedItems.Count > 0)
                {
                    CopySelectedTrackNames();
                    e.Handled = true;
                }
            }
            else if (e.Key == Key.C && modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
            {
                if (listView != null && listView.IsKeyboardFocusWithin && listView.SelectedItems.Count > 0)
                {
                    CopySelectedTrackPaths();
                    e.Handled = true;
                }
            }
            else if (e.Key == Key.O && modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
            {
                if (!isRunning && !preparingInputs)
                {
                    AddFolder();
                    e.Handled = true;
                }
            }
            else if (e.Key == Key.O && modifiers == ModifierKeys.Control)
            {
                if (!isRunning && !preparingInputs)
                {
                    AddFiles();
                    e.Handled = true;
                }
            }
            else if (e.Key == Key.Enter && modifiers == ModifierKeys.Control)
            {
                if (!isRunning && !preparingInputs && inputPaths.Count > 0)
                {
                    StartAnalysisClick();
                    e.Handled = true;
                }
            }
            else if (e.Key == Key.Escape && modifiers == ModifierKeys.None)
            {
                if (isRunning)
                {
                    if (!stopRequested) StopRun();
                    e.Handled = true;
                }
                else if (listView != null && listView.SelectedItems.Count > 0)
                {
                    listView.UnselectAll();
                    e.Handled = true;
                }
            }
            else if (e.Key == Key.Enter && modifiers == ModifierKeys.None)
            {
                if (listView != null && listView.IsKeyboardFocusWithin && listView.SelectedItems.Count == 1)
                {
                    var selected = listView.SelectedItem as TrackViewModel;
                    if (selected != null)
                    {
                        RunDoubleClickAction(selected);
                        e.Handled = true;
                    }
                }
            }
            else if (e.Key == Key.Delete && modifiers == ModifierKeys.None)
            {
                if (!isRunning && !preparingInputs && tracks.Count > 0)
                {
                    List<TrackViewModel> toRemove = GetSelectedTracks();
                    if (toRemove.Count > 0)
                    {
                        // Selected rows go through the same rules as "Remove from list"; where that command
                        // is unavailable (e.g. results already exist) Delete does nothing instead of clearing all.
                        if (CanRemoveSelectedFromQueue(toRemove)) RemoveSelectedFromQueue();
                        e.Handled = true;
                    }
                    else
                    {
                        if (ConfirmClearAllResults()) ClearResults();
                        e.Handled = true;
                    }
                }
            }
            else if (e.Key == Key.S && modifiers == ModifierKeys.Control)
            {
                if (!isRunning && !preparingInputs && tracks.Any(t => t.IsDone))
                {
                    SaveLog();
                    e.Handled = true;
                }
            }
        }

        private bool RunButtonAnimates => IsLoaded && SystemParameters.ClientAreaAnimation;

        private static void SetBrushColor(SolidColorBrush brush, Color to, bool animate)
        {
            if (animate)
                brush.BeginAnimation(SolidColorBrush.ColorProperty,
                    new ColorAnimation(to, TimeSpan.FromMilliseconds(UiMotion.Ms))
                    { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            else
            {
                brush.BeginAnimation(SolidColorBrush.ColorProperty, null);
                brush.Color = to;
            }
        }

        private static void SetOpacity(UIElement element, double to, bool animate, int ms)
        {
            if (animate)
                element.BeginAnimation(UIElement.OpacityProperty,
                    new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms))
                    { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            else
            {
                element.BeginAnimation(UIElement.OpacityProperty, null);
                element.Opacity = to;
            }
        }

        private static void SetRunGlyph(FrameworkElement glyph, bool visible, double hiddenAngle, bool animate)
        {
            var group = (TransformGroup)glyph.RenderTransform;
            var scale = (ScaleTransform)group.Children[0];
            var rotate = (RotateTransform)group.Children[1];
            double toScale = visible ? 1.0 : 0.3;
            double toAngle = visible ? 0.0 : hiddenAngle;
            if (animate)
            {
                // The incoming glyph overshoots slightly; the outgoing one just eases away.
                IEasingFunction ease = visible
                    ? (IEasingFunction)new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.4 }
                    : new CubicEase { EasingMode = EasingMode.EaseOut };
                var span = TimeSpan.FromMilliseconds(UiMotion.MediumMs);
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(toScale, span) { EasingFunction = ease });
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(toScale, span) { EasingFunction = ease });
                rotate.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(toAngle, span) { EasingFunction = ease });
            }
            else
            {
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                rotate.BeginAnimation(RotateTransform.AngleProperty, null);
                scale.ScaleX = toScale;
                scale.ScaleY = toScale;
                rotate.Angle = toAngle;
            }
            SetOpacity(glyph, visible ? 1.0 : 0.0, animate, UiMotion.Ms);
        }

        private void RestoreRunIdleLayout()
        {
            startBtn.BeginAnimation(FrameworkElement.WidthProperty, null);
            startBtn.BeginAnimation(Control.PaddingProperty, null);
            startBtn.BeginAnimation(RunCornerProperty, null);
            runIconBox.BeginAnimation(FrameworkElement.MarginProperty, null);
            runLabelBox.BeginAnimation(FrameworkElement.WidthProperty, null);
            startBtn.ClearValue(FrameworkElement.WidthProperty);
            runLabelBox.ClearValue(FrameworkElement.WidthProperty);
            startBtn.MinWidth = runIdleMinWidth;
            startBtn.Padding = new Thickness(12, 0, 12, 0);
            runIconBox.Margin = new Thickness(0, 0, runIconGap, 0);
            startBtn.SetValue(RunCornerProperty, 4.0);
        }

        private void SetRunCircle(bool circle, bool animate)
        {
            // Equals the button height, which grows with the UI font size (ScaledControlHeight):
            // a fixed 32 would make the running button a tall, narrow rectangle at large sizes.
            double Diameter = startBtn.Height > 0 ? startBtn.Height : ScaledControlHeight(32);
            var none = new Thickness(0);
            var idlePadding = new Thickness(12, 0, 12, 0);
            var idleIconMargin = new Thickness(0, 0, runIconGap, 0);

            // Remember the idle size once (before the first shrink); that is what the button grows back to.
            if (circle && runIdleWidth <= 0 && startBtn.ActualWidth > Diameter + 1)
            {
                runIdleWidth = startBtn.ActualWidth;
                runLabelWidth = runLabelBox.ActualWidth;
            }
            if (animate && (runIdleWidth <= 0 || runLabelWidth <= 0))
                animate = false;

            if (!animate)
            {
                if (circle)
                {
                    startBtn.BeginAnimation(FrameworkElement.WidthProperty, null);
                    startBtn.BeginAnimation(Control.PaddingProperty, null);
                    startBtn.BeginAnimation(RunCornerProperty, null);
                    runIconBox.BeginAnimation(FrameworkElement.MarginProperty, null);
                    runLabelBox.BeginAnimation(FrameworkElement.WidthProperty, null);
                    startBtn.MinWidth = 0;
                    startBtn.Width = Diameter;
                    startBtn.Padding = none;
                    runIconBox.Margin = none;
                    runLabelBox.Width = 0;
                    startBtn.SetValue(RunCornerProperty, 4.0);
                }
                else
                {
                    RestoreRunIdleLayout();
                }
                return;
            }

            var span = TimeSpan.FromMilliseconds(UiMotion.MediumMs);
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

            // MinWidth would stop the shrink at the idle width; it is restored once the button is wide again.
            startBtn.MinWidth = 0;

            var widthAnim = new DoubleAnimation(startBtn.ActualWidth, circle ? Diameter : runIdleWidth, span) { EasingFunction = ease };
            if (!circle)
                widthAnim.Completed += (s, e) => { if (!runShowsStop) RestoreRunIdleLayout(); };
            startBtn.BeginAnimation(FrameworkElement.WidthProperty, widthAnim);

            runLabelBox.BeginAnimation(FrameworkElement.WidthProperty,
                new DoubleAnimation(runLabelBox.ActualWidth, circle ? 0 : runLabelWidth, span) { EasingFunction = ease });
            startBtn.BeginAnimation(Control.PaddingProperty,
                new ThicknessAnimation(startBtn.Padding, circle ? none : idlePadding, span) { EasingFunction = ease });
            runIconBox.BeginAnimation(FrameworkElement.MarginProperty,
                new ThicknessAnimation(runIconBox.Margin, circle ? none : idleIconMargin, span) { EasingFunction = ease });
            startBtn.BeginAnimation(RunCornerProperty,
                new DoubleAnimation((double)startBtn.GetValue(RunCornerProperty), 4.0, span) { EasingFunction = ease });
        }

        private void UpdateRunButton()
        {
            if (startBtn == null) return;

            bool stopping = isRunning && stopRequested;
            bool canStart = !isRunning && !preparingInputs && inputPaths.Count > 0;
            RunLook look = isRunning ? RunLook.Danger : canStart ? RunLook.Primary : RunLook.Neutral;
            bool animate = RunButtonAnimates && runLook != RunLook.Unset;

            // Stop stays clickable until it is pressed; "Stopping..." only ignores the mouse.
            startBtn.IsEnabled = isRunning || canStart;
            startBtn.IsHitTestVisible = !stopping;

            // The circle has no text, so the tooltip (and the accessible name) says what it does.
            string tip = isRunning ? (stopping ? L("Stopping…") : L("Stop") + " (Esc)") : L("Start analysis") + " (Ctrl+Enter)";
            startBtn.ToolTip = tip;
            System.Windows.Automation.AutomationProperties.SetName(startBtn, isRunning ? (stopping ? L("Stopping…") : L("Stop")) : L("Start analysis"));

            if (look != runLook)
            {
                runLook = look;
                Color bg, border, fg;
                switch (look)
                {
                    case RunLook.Primary:
                        bg = Theme.Brush("Accent").Color;
                        border = Theme.Brush("Accent").Color;
                        fg = Theme.Brush("AccentInk").Color;
                        break;
                    case RunLook.Danger:
                        bg = Theme.Brush("Raised").Color;
                        border = Theme.Brush("Bad").Color;
                        fg = Theme.Brush("Text").Color; // only the border is red; the stop icon keeps the normal text colour
                        break;
                    default:
                        bg = Theme.Brush("Raised").Color;
                        border = Theme.Brush("LineStrong").Color;
                        fg = Theme.Brush("Text").Color;
                        break;
                }
                SetBrushColor(runBgBrush, bg, animate);
                SetBrushColor(runBorderBrush, border, animate);
                SetBrushColor(runFgBrush, fg, animate);
            }

            if (isRunning != runShowsStop)
            {
                runShowsStop = isRunning;
                SetRunGlyph(runPlayIcon, !isRunning, 90, animate);
                SetRunGlyph(runStopIcon, isRunning, -90, animate);
                SetOpacity(runStartLabel, isRunning ? 0.0 : 1.0, animate, UiMotion.Ms);
                SetRunCircle(isRunning, animate);
            }

            if (stopping != runStoppingShown)
            {
                runStoppingShown = stopping;
                SetOpacity(startBtn, stopping ? 0.6 : 1.0, animate, UiMotion.Ms);
            }
        }

        private void StartAnalysisClick()
        {
            if (isRunning || preparingInputs || inputPaths.Count == 0) return;
            lastQueueRemovalUndo = null;
            StartProcess();
        }

        private void HoldInputs(List<string> newInputs)
        {
            var merged = new List<string>();
            bool keepQueue = !isRunning && inputPaths.Count > 0 && tracks.Count > 0 &&
                             tracks.All(t => t.IsWaitingForStart);
            if (keepQueue)
                merged.AddRange(inputPaths);
            foreach (string p in newInputs)
                if (!merged.Contains(p, StringComparer.OrdinalIgnoreCase))
                    merged.Add(p);

            if (!keepQueue)
                ClearResults();
            SetInputs(merged);
            BuildQueuePreview();

            UpdateWindowTitle();
            UpdateDropHintVisibility();
            UpdateToolbarState();
        }

        private void BuildQueuePreview()
        {
            tracks.Clear();
            trackLookup.Clear();
            progressSum = 0;
            folderRuns = PlanRuns(inputPaths);
            plannedFiles = folderRuns.SelectMany(r => r.Files).ToList();
            expectedTotalTracks = plannedFiles.Count;
            for (int i = 0; i < plannedFiles.Count; i++)
            {
                var vm = new TrackViewModel(i + 1, Path.GetFileName(plannedFiles[i]))
                {
                    FullPath = plannedFiles[i],
                    IsWaitingForStart = true
                };
                tracks.Add(vm);
                trackLookup[i + 1] = vm;
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct PROCESSENTRY32
        {
            public uint dwSize;
            public uint cntUsage;
            public uint th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID;
            public uint cntThreads;
            public uint th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szExeFile;
        }

        private const uint TH32CS_SNAPPROCESS = 0x00000002;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool Process32FirstW(IntPtr snapshot, ref PROCESSENTRY32 entry);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool Process32NextW(IntPtr snapshot, ref PROCESSENTRY32 entry);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        private static List<int> FindSameExeChildren(int parentPid)
        {
            var result = new List<int>();
            IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
            if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return result;
            try
            {
                var entries = new List<PROCESSENTRY32>();
                var e = new PROCESSENTRY32 { dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32)) };
                bool ok = Process32FirstW(snap, ref e);
                while (ok)
                {
                    entries.Add(e);
                    e.dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32));
                    ok = Process32NextW(snap, ref e);
                }

                string parentExe = entries
                    .Where(x => x.th32ProcessID == (uint)parentPid)
                    .Select(x => x.szExeFile)
                    .FirstOrDefault();
                if (string.IsNullOrEmpty(parentExe)) return result;

                foreach (var x in entries)
                {
                    if (x.th32ParentProcessID == (uint)parentPid &&
                        string.Equals(x.szExeFile, parentExe, StringComparison.OrdinalIgnoreCase))
                        result.Add((int)x.th32ProcessID);
                }
            }
            catch { }
            finally { CloseHandle(snap); }
            return result;
        }

        private static void TaskKillTree(int pid)
        {
            try
            {
                var psi = new ProcessStartInfo("taskkill", "/PID " + pid + " /T /F")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using (var killer = Process.Start(psi))
                    killer?.WaitForExit(5000);
            }
            catch { }
        }

        private static void KillProcessTree(Process process)
        {
            if (process == null) return;
            try { TaskKillTree(process.Id); } catch { }
            try { if (!process.HasExited) process.Kill(); } catch { }
        }

        internal static void StopPreviewProcess(Process process)
        {
            if (process == null) return;
            int pid;
            try
            {
                if (process.HasExited) return;
                pid = process.Id;
            }
            catch { return; }

            List<int> children = FindSameExeChildren(pid);
            if (children.Count > 0)
            {
                foreach (int child in children)
                    TaskKillTree(child);
                try
                {
                    if (process.WaitForExit(3000)) return;
                }
                catch { return; }
            }

            KillProcessTree(process);
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetShortPathNameW")]
        private static extern uint GetShortPathNameW(string longPath, StringBuilder shortPath, uint bufferLength);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetLongPathNameW")]
        private static extern uint GetLongPathNameW(string shortPath, StringBuilder longPath, uint bufferLength);

        private static string ToLongPathIfPossible(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path)) return path;
                string apiPath = path.Length >= 240 ? ToExtendedWindowsPath(path) : path;
                uint required = GetLongPathNameW(apiPath, null, 0);
                if (required == 0) return path;
                var buffer = new StringBuilder((int)required + 1);
                uint written = GetLongPathNameW(apiPath, buffer, (uint)buffer.Capacity);
                if (written == 0 || written > required) return path;
                string result = buffer.ToString();
                if (result.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) return @"\\" + result.Substring(8);
                if (result.StartsWith(@"\\?\", StringComparison.Ordinal)) return result.Substring(4);
                return result;
            }
            catch { return path; }
        }

        private static bool IsAsciiPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return true;
            for (int i = 0; i < path.Length; i++)
                if (path[i] > 0x7F) return false;
            return true;
        }

        private static string ToExtendedWindowsPath(string path)
        {
            if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) return path;
            if (path.StartsWith(@"\\", StringComparison.Ordinal)) return @"\\?\UNC\" + path.Substring(2);
            return @"\\?\" + path;
        }

        private static bool HasAsciiShortPath(string path)
        {
            if (IsAsciiPath(path)) return true;
            string apiPath = path.Length >= 240 ? ToExtendedWindowsPath(path) : path;
            uint required = GetShortPathNameW(apiPath, null, 0);
            if (required == 0) return false;
            var buffer = new StringBuilder((int)required + 1);
            uint written = GetShortPathNameW(apiPath, buffer, (uint)buffer.Capacity);
            return written > 0 && IsAsciiPath(buffer.ToString());
        }

        private bool TryNormalizeAndValidateTempDirectory(string input, out string normalized, out string error)
        {
            normalized = "";
            error = "";
            if (string.IsNullOrWhiteSpace(input)) return true; // empty means Windows default TEMP/TMP

            string probe = null;
            try
            {
                string expanded = Environment.ExpandEnvironmentVariables(input.Trim());
                normalized = Path.GetFullPath(expanded);

                // A custom folder must be outside all current Windows temp locations.
                // Otherwise AW would still write under one of the inherited temp roots.
                string candidate = ToLongPathIfPossible(normalized).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var defaultTempCandidates = new[]
                {
                    Environment.GetEnvironmentVariable("TEMP"),
                    Environment.GetEnvironmentVariable("TMP"),
                    Environment.GetEnvironmentVariable("TMPDIR"),
                    Path.GetTempPath()
                };
                foreach (string defaultTempValue in defaultTempCandidates)
                {
                    if (string.IsNullOrWhiteSpace(defaultTempValue)) continue;
                    string defaultTemp = ToLongPathIfPossible(Path.GetFullPath(
                        Environment.ExpandEnvironmentVariables(defaultTempValue.Trim()))).TrimEnd(
                            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    if (string.Equals(candidate, defaultTemp, StringComparison.OrdinalIgnoreCase) ||
                        candidate.StartsWith(defaultTemp + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    {
                        normalized = "";
                        error = L("The selected folder is inside a Windows default temporary directory (TEMP/TMP). Choose a different location outside it.");
                        return false;
                    }
                }

                Directory.CreateDirectory(normalized);

                if (!HasAsciiShortPath(normalized))
                    throw new IOException("Windows did not provide an ASCII 8.3 short path for this folder.");

                probe = Path.Combine(normalized, ".aw_temp_write_test_" + Guid.NewGuid().ToString("N") + ".tmp");
                using (var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.WriteByte(0);
                    stream.Flush(true);
                }
                File.Delete(probe);
                probe = null;
                return true;
            }
            catch (Exception ex)
            {
                if (probe != null) { try { if (File.Exists(probe)) File.Delete(probe); } catch { } }
                normalized = "";
                error = ex.Message;
                return false;
            }
        }

        private bool TryResolveTempDirectory(out string effectiveDirectory, out string processOverride, out string error)
        {
            effectiveDirectory = "";
            processOverride = "";
            error = "";
            if (string.IsNullOrWhiteSpace(tempDirectoryOverride))
            {
                effectiveDirectory = Path.GetTempPath();
                return true;
            }

            if (!TryNormalizeAndValidateTempDirectory(tempDirectoryOverride, out string normalized, out error))
                return false;
            tempDirectoryOverride = normalized;
            effectiveDirectory = normalized;
            processOverride = normalized;
            return true;
        }

        private string GetEffectiveTempDirectory()
        {
            if (string.IsNullOrWhiteSpace(tempDirectoryOverride))
                return Path.GetTempPath();
            try
            {
                return Path.GetFullPath(Environment.ExpandEnvironmentVariables(tempDirectoryOverride.Trim()));
            }
            catch
            {
                return Path.GetTempPath();
            }
        }

        internal bool TryEncodeFrequencyAnalysisPng(byte[] bgraPixels, int width, int height,
            string destination, string exePath, string customTempDirectory, out string error)
        {
            return PngEncodingBackend.TryEncode(exePath, bgraPixels, width, height, destination,
                optimizePng, customTempDirectory, out error);
        }

        internal static void ApplyTempDirectoryEnvironment(ProcessStartInfo startInfo, string customDirectory)
        {
            if (startInfo == null || string.IsNullOrWhiteSpace(customDirectory)) return;
            // Set all common names before starting AW.exe so Python tempfile APIs and
            // child processes inherit the same custom temporary directory.
            startInfo.EnvironmentVariables["TEMP"] = customDirectory;
            startInfo.EnvironmentVariables["TMP"] = customDirectory;
            startInfo.EnvironmentVariables["TMPDIR"] = customDirectory;
            // AW keeps matplotlib's font cache in the real system temp folder; tell it where
            // that is, since TEMP/TMP now point at the custom folder.
            try { startInfo.EnvironmentVariables["AW_SYSTEM_TEMP"] = Path.GetTempPath(); }
            catch { }
        }

        private static void StopProcess(Process process, int waitMs, string tempDirectory)
        {
            if (process == null) return;

            int pid;
            try
            {
                if (process.HasExited) return;
                pid = process.Id;
            }
            catch { return; }

            var children = FindSameExeChildren(pid);
            var pids = new List<int>(children);
            pids.Add(pid);

            if (children.Count > 0)
            {
                foreach (int child in children)
                    TaskKillTree(child);

                try
                {
                    if (process.WaitForExit(waitMs)) { DeleteTempWavs(pids, tempDirectory); return; }
                }
                catch { DeleteTempWavs(pids, tempDirectory); return; } // already disposed: it has finished
            }

            KillProcessTree(process);
            DeleteTempWavs(pids, tempDirectory);
        }

        private static void DeleteTempWavs(List<int> pids, string dir)
        {
            try
            {
                for (int attempt = 0; attempt < 5; attempt++)
                {
                    bool left = false;
                    foreach (int p in pids)
                    {
                        try
                        {
                            foreach (string f in Directory.GetFiles(dir, "__aucdtect_" + p + "_*.wav"))
                            {
                                try { File.Delete(f); }
                                catch { left = true; }
                            }
                        }
                        catch { }
                    }
                    if (!left) return;
                    System.Threading.Thread.Sleep(200);
                }
            }
            catch { }
        }

        private static void DeleteStaleTempWavs(string dir)
        {
            try
            {
                var re = new Regex(@"^__aucdtect_(\d+)_.*\.wav$", RegexOptions.IgnoreCase);
                foreach (string f in Directory.GetFiles(dir, "__aucdtect_*.wav"))
                {
                    try
                    {
                        Match m = re.Match(Path.GetFileName(f));
                        if (!m.Success) continue;
                        int pid;
                        if (!int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out pid)) continue;
                        bool alive = false;
                        try { using (Process.GetProcessById(pid)) alive = true; }
                        catch { }
                        if (!alive) File.Delete(f);
                    }
                    catch { }
                }
            }
            catch { }
        }

        private void StopRun()
        {
            var process = currentProcess;
            if (!isRunning || process == null || stopRequested) return;
            stopRequested = true;
            UpdateRunButton();

            var completion = new TaskCompletionSource<bool>();
            stopTask = completion.Task;
            string stopTempDirectory = GetEffectiveTempDirectory();
            Task integrityStopped = CloseIntegrityCheck();
            Task.Run(() =>
            {
                try
                {
                    try { integrityStopped.Wait(); } catch { }
                    StopProcess(process, 10000, stopTempDirectory);
                }
                finally { completion.TrySetResult(true); }
            });
        }

        private void ClearResults()
        {
            if (isRunning) return;
            lastQueueRemovalUndo = null;

            tracks.Clear();
            trackLookup.Clear();
            progressSum = 0;
            expectedTotalTracks = 0;
            plannedFiles = new List<string>();
            folderRuns = new List<FolderRun>();
            inputPaths = new List<string>();
            rootFolders = new List<string>();
            ResetReports();
            spectroSavedCount = 0;
            spectroLiveCount = 0;
            spectroCountFromReport = false;
            openReportBtn.IsEnabled = false;
            SetChinVisibility(statsText, false);
            SetSpectroCounterVisibility(false);
            SetChinVisibility(timeBox, false);
            showTime = false;
            UpdateWindowTitle();
            UpdateDropHintVisibility();
            UpdateToolbarState();
            Task.Run(() => DeleteStaleTempWavs(GetEffectiveTempDirectory())); // same configured temp-folder cleanup as Stop
        }

        private void SaveLog()
        {
            if (isRunning || tracks.Count == 0) return;

            string baseName = rootFolders.Count > 0 ? FolderDisplayName(rootFolders[0]) : "AWLauncher";
            foreach (char c in Path.GetInvalidFileNameChars())
                baseName = baseName.Replace(c, '_');

            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = L("Save log"),
                Filter = L("Text file") + " (*.txt)|*.txt",
                DefaultExt = ".txt",
                FileName = baseName + ".txt",
                OverwritePrompt = true
            };
            if (rootFolders.Count > 0 && Directory.Exists(rootFolders[0]))
                dlg.InitialDirectory = rootFolders[0];

            if (dlg.ShowDialog(this) != true) return;

            try
            {
                var sb = new StringBuilder();
                sb.AppendLine(AppTitle);
                foreach (string root in rootFolders)
                    sb.AppendLine(root);
                sb.AppendLine();

                foreach (var t in tracks.OrderBy(x => x.Index))
                {
                    string result = t.IsDone ? (t.ResultDisplayText ?? "").Trim() : "...";
                    sb.AppendLine(t.Index.ToString(CultureInfo.InvariantCulture).PadLeft(3) +
                                  ". " + t.FileName + "  -  " + result);
                }

                sb.AppendLine();
                sb.AppendLine(statsPlain);
                File.WriteAllText(dlg.FileName, sb.ToString(), new UTF8Encoding(true));
            }
            catch (Exception ex)
            {
                LauncherMessageBox(L("Unable to save log:") + "\n\n" + ex.Message, AppTitle,
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void SetInputs(List<string> paths)
        {
            lastQueueRemovalUndo = null;
            inputPaths = paths;
            rootFolders = new List<string>();
            foreach (string p in paths)
            {
                string root = Directory.Exists(p) ? p : Path.GetDirectoryName(p);
                if (string.IsNullOrEmpty(root)) continue;
                if (!rootFolders.Contains(root, StringComparer.OrdinalIgnoreCase))
                    rootFolders.Add(root);
            }
        }

        private static string FolderDisplayName(string path)
        {
            string trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string name = Path.GetFileName(trimmed);
            // Drive root ("D:\") has no folder name - show the drive instead.
            return string.IsNullOrEmpty(name) ? path : name;
        }

        private void UpdateWindowTitle()
        {
            if (rootFolders.Count == 0)
            {
                Title = AppTitle;
                return;
            }
            string name = FolderDisplayName(rootFolders[0]);
            if (rootFolders.Count > 1)
                name += " (+" + (rootFolders.Count - 1) + ")";
            Title = AppTitle + " - " + name;
        }

        private void ScheduleWarmHelpers()
        {
            Task.Delay(1500).ContinueWith(_ =>
            {
                try
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        warmStartupReady = true;
                        EnsureWarmHelpers();
                    }));
                }
                catch { }
            });
        }

        private string _warmTempSource;

        private string _warmTempOverride;

        private void EnsureWarmHelpers()
        {
            try
            {
                if (!warmStartupReady) return;
                string exePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "AW.exe");
                if (!File.Exists(exePath)) return;
                string source = tempDirectoryOverride ?? "";
                bool sourceChanged = !string.Equals(source, _warmTempSource, StringComparison.OrdinalIgnoreCase);
                bool cachedFolderMissing = !string.IsNullOrWhiteSpace(_warmTempOverride) &&
                    !Directory.Exists(_warmTempOverride);
                if (sourceChanged || cachedFolderMissing)
                {
                    string effectiveDirectory, tempOverride, error;
                    if (!TryResolveTempDirectory(out effectiveDirectory, out tempOverride, out error)) return;
                    _warmTempSource = source;
                    _warmTempOverride = tempOverride ?? "";
                }
                AwWarmPool.EnsureWarm(exePath, _warmTempOverride ?? "");
            }
            catch { }
        }

        private void MainWindow_Closing(object sender, CancelEventArgs e)
        {
            CloseActiveSpectrogramPreview();
            CloseActiveFrequencyAnalysisWindow();
            if (allowClose)
            {
                AwWarmPool.Shutdown();
                CaptureWindowPosition();
                SaveSettings();
                CleanupPathsFile();
                return;
            }

            // Keep the window alive until the process tree and both redirected streams are finished.
            if (isRunning || currentProcess != null)
            {
                e.Cancel = true;
                if (closeAfterStop || closePromptOpen) return;
                if (CloseAfterIntegrityAnswer()) return;

                if (isRunning && !stopRequested)
                {
                    closePromptOpen = true;
                    MessageBoxResult answer;
                    try
                    {
                        answer = LauncherMessageBox(this,
                            L("An analysis is running. Stop it and close the launcher?"),
                            AppTitle, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
                    }
                    finally { closePromptOpen = false; }

                    if (answer != MessageBoxResult.Yes) return;
                    // AW.exe may have started waiting while the question was open.
                    if (CloseAfterIntegrityAnswer()) return;
                }

                closeAfterStop = true;
                CaptureWindowPosition();
                SaveSettings();

                if (isRunning && currentProcess == null)
                {
                    // Defensive recovery for an inconsistent run state: there is no child process left to stop.
                    ResetInterface();
                    ScheduleCloseAfterStop();
                }
                else if (isRunning && !stopRequested)
                {
                    StopRun();
                }
                else if (!isRunning)
                {
                    // The process may be in its final Exited/stdout/stderr callback sequence.
                    ScheduleCloseAfterStop();
                }
                return;
            }

            CaptureWindowPosition();
            SaveSettings();
            CleanupPathsFile();
        }

        private void ScheduleCloseAfterStop()
        {
            Action closeIfReady = () =>
            {
                if (!closeAfterStop || isRunning || currentProcess != null) return;
                allowClose = true;
                Close();
            };

            Task pendingStop = stopTask;
            if (pendingStop != null && !pendingStop.IsCompleted)
            {
                pendingStop.ContinueWith(_ =>
                    Dispatcher.BeginInvoke(closeIfReady, System.Windows.Threading.DispatcherPriority.Background));
            }
            else
            {
                Dispatcher.BeginInvoke(closeIfReady, System.Windows.Threading.DispatcherPriority.Background);
            }
        }

        private void HandleProtocolLine(string rawLine)
        {
            string line = rawLine.Trim();
            const string takRequiredPrefix = "@TAK_REQUIRED|";
            if (line.StartsWith(takRequiredPrefix, StringComparison.Ordinal))
            {
                ShowTakcRequiredWarning(line.Substring(takRequiredPrefix.Length));
                return;
            }
            if (line.StartsWith("@MD5_OFFER|", StringComparison.Ordinal))
            {
                CollectIntegrityOffer(line.Substring("@MD5_OFFER|".Length));
                return;
            }
            if (line.StartsWith("@MD5_WAIT|", StringComparison.Ordinal))
            {
                Process analyzer = currentProcess;
                integrityWaiting = true;
                // BeginInvoke: the stdout reader must not be blocked while the window is open.
                Dispatcher.BeginInvoke(new Action(() => ShowIntegrityDialog(analyzer)));
                return;
            }
            var m = ProtocolRe.Match(line);
            if (!m.Success)
            {
                if (line.StartsWith("Detailed report saved to:"))
                    HandleReportLine(line);
                return;
            }

            string kind = m.Groups[1].Value;
            string rest = m.Groups[2].Value;
            string[] parts = rest.Split('|');

            switch (kind)
            {
                case "START":
                    {
                        if (parts.Length < 2) return;
                        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx))
                            return;
                        string filename = parts[1];

                        Dispatcher.Invoke(() =>
                        {
                            TrackViewModel queued = FindTrack(idx);
                            if (queued != null)
                            {
                                if (string.Equals(queued.FileName, filename, StringComparison.OrdinalIgnoreCase))
                                {
                                    if (queued.IsWaitingForStart)
                                    {
                                        queued.IsWaitingForStart = false; // "Queued" turns into the progress bar
                                        FolderRun qRun = FindRunByIndex(idx);
                                        if (qRun != null) qRun.Started++;
                                        UpdateTaskbarProgress();
                                    }
                                    return;
                                }
                                // AW.exe's order differs from the plan: trust the protocol.
                                tracks.Remove(queued);
                                trackLookup.Remove(idx);
                            }
                            var vm = new TrackViewModel(idx, filename);
                            if (idx >= 1 && idx <= plannedFiles.Count &&
                                string.Equals(Path.GetFileName(plannedFiles[idx - 1]), filename, StringComparison.OrdinalIgnoreCase))
                                vm.FullPath = plannedFiles[idx - 1];
                            tracks.Add(vm); // SortDescriptions on the view already orders by Index
                            trackLookup[idx] = vm;
                            FolderRun startedRun = FindRunByIndex(idx);
                            if (startedRun != null) startedRun.Started++;

                            if (tracks.Count == 1)
                            {
                                dropHint.Visibility = Visibility.Collapsed;
                            }
                            UpdateDropHintVisibility();
                            UpdateTaskbarProgress();
                        });
                        break;
                    }
                case "PROGRESS":
                    {
                        if (parts.Length < 2) return;
                        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx))
                            return;
                        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int pct))
                            return;

                        Dispatcher.Invoke(() =>
                        {
                            var vm = FindTrack(idx);
                            if (vm != null)
                            {
                                SetTrackProgress(vm, pct);
                                UpdateTaskbarProgress();
                            }
                        });
                        break;
                    }
                case "WARN":
                    {
                        if (parts.Length < 2) return;
                        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx))
                            return;

                        string warningText = GetTrackWarningText(parts[1]);
                        if (string.IsNullOrWhiteSpace(warningText)) return;

                        Dispatcher.Invoke(() =>
                        {
                            AddTrackWarning(FindTrack(idx), warningText);
                        });
                        break;
                    }
                case "VERIFIED":
                    {
                        if (parts.Length < 1 || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx))
                            return;
                        Dispatcher.Invoke(() => RemoveDecodeWarning(FindTrack(idx)));
                        break;
                    }
                case "SPECTRO":
                    {
                        // One PNG has just been written for this track (sent before its DONE line).
                        if (parts.Length < 1) return;
                        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int _))
                            return;

                        Dispatcher.Invoke(() =>
                        {
                            spectroLiveCount++;
                            UpdateSpectroCountDisplay();
                        });
                        break;
                    }
                case "REPORT":
                    {
                        // Full path of a report AW.exe has just written (one per analyzed folder).
                        reportProtocolSeen = true;
                        RegisterReport(rest);
                        break;
                    }
                case "DONE":
                    {
                        if (parts.Length < 3) return;
                        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx))
                            return;
                        string label = parts[1].ToUpperInvariant();
                        string confRaw = parts[2];
                        string displayText = BuildResultDisplayText(label, confRaw);

                        Dispatcher.Invoke(() =>
                        {
                            var vm = FindTrack(idx);
                            if (vm != null)
                            {
                                SetTrackProgress(vm, 100);
                                vm.Result = label;
                                vm.ResultDisplayText = displayText;
                                if (!vm.IsDone)
                                {
                                    FolderRun doneRun = FindRunByIndex(idx);
                                    if (doneRun != null) doneRun.Done++;
                                }
                                vm.IsDone = true;
                                UpdateStats();
                                UpdateTaskbarProgress();
                            }
                        });
                        break;
                    }
            }
        }

        private const int ResultFieldWidth = 9;

        private static string BuildResultDisplayText(string label, string confRaw)
        {
            // Only CDDA and MPEG carry a percentage; UNKNOWN/ERROR are bare labels, SPECTRUM is left as-is.
            if (label == "SPECTRUM")
                return label;

            string content;
            if (label == "UNKNOWN" || label == "ERROR")
            {
                content = label;
            }
            else if (int.TryParse(confRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int conf))
            {
                content = $"{conf,3}% {label}";
            }
            else
            {
                content = label;
            }

            return content.PadLeft(ResultFieldWidth);
        }

        private TrackViewModel FindTrack(int idx)
        {
            TrackViewModel vm;
            return trackLookup.TryGetValue(idx, out vm) ? vm : null;
        }

        private static string StatSegment(string label, int count) => $"{label}: {count}";

        private const string StatGap = "  ";

        private const int StatCountWidth = 3;

        private struct StatSeg
        {
            public readonly string Label;
            public readonly int Count;
            public readonly string Token;

            public StatSeg(string label, int count, string token)
            {
                Label = label;
                Count = count;
                Token = token;
            }
        }

        private static void AddStatRuns(InlineCollection inlines, string label, int count, string token)
        {
            bool zero = count == 0;
            inlines.Add(new Run("● ")
            {
                FontWeight = FontWeights.Normal,
                Foreground = Theme.Brush(zero ? "LineStrong" : token)
            });
            inlines.Add(new Run(label + " ") { Foreground = Theme.Brush(zero ? "TextFaint" : "TextDim") });
            inlines.Add(new Run(count.ToString(CultureInfo.InvariantCulture))
            {
                FontWeight = FontWeights.SemiBold,
                Foreground = Theme.Brush(zero ? "TextFaint" : "Text")
            });
            int pad = StatCountWidth - count.ToString(CultureInfo.InvariantCulture).Length;
            if (pad > 0) inlines.Add(new Run(new string(' ', pad)));
        }

        private void UpdateStats()
        {
            int err = tracks.Count(t => t.IsDone && t.Result.StartsWith("ERROR", StringComparison.OrdinalIgnoreCase));

            var segments = new List<StatSeg>();
            string plainExtra = null;

            if (CurrentMode == RunMode.SpectroOnly)
            {
                // No auCDtect verdicts in this mode: count rendered spectrograms instead of CDDA/MPEG/UNKNOWN.
                // The compact spectrogram counter is shown beside its glyph; the saved log keeps the full word.
                int spectrum = tracks.Count(t => t.IsDone && t.Result.StartsWith("SPECTRUM", StringComparison.OrdinalIgnoreCase));
                plainExtra = StatSegment("SPECTROGRAMS", spectrum);
            }
            else
            {
                int cdda = tracks.Count(t => t.IsDone && t.Result.StartsWith("CDDA", StringComparison.OrdinalIgnoreCase));
                int mpeg = tracks.Count(t => t.IsDone && t.Result.StartsWith("MPEG", StringComparison.OrdinalIgnoreCase));
                int unknown = tracks.Count(t => t.IsDone && t.Result.StartsWith("UNKNOWN", StringComparison.OrdinalIgnoreCase));

                // CDDA/MPEG/UNKNOWN always show, even at 0; ERROR only once it happens.
                segments.Add(new StatSeg("CDDA", cdda, "Good"));
                segments.Add(new StatSeg("MPEG", mpeg, "Bad"));
                segments.Add(new StatSeg("UNKNOWN", unknown, "Warn"));
            }
            if (err > 0) segments.Add(new StatSeg("ERROR", err, "Error"));

            // Plain text (used by the saved log) keeps the old "LABEL: N  |  LABEL: N" format.
            var plainParts = new List<string>();
            if (plainExtra != null) plainParts.Add(plainExtra);
            plainParts.AddRange(segments.Select(sg => StatSegment(sg.Label, sg.Count)));
            statsPlain = string.Join("  │  ", plainParts);

            // The selected run mode belongs in the saved TXT/HTML report, not in
            // the launcher's compact status/counter line.
            statsText.Inlines.Clear();
            for (int i = 0; i < segments.Count; i++)
            {
                if (statsText.Inlines.Count > 0) statsText.Inlines.Add(new Run(StatGap));
                AddStatRuns(statsText.Inlines, segments[i].Label, segments[i].Count, segments[i].Token);
            }
            SetChinVisibility(timeBox, showTime);
            SetChinVisibility(statsText, true);
            UpdateSpectroCountDisplay();
        }

        // The report HTML has a line like "Exported: None" or "Exported: <N>".
        private static readonly Regex SpectroExportedRe = new Regex(
            @"Exported:\s*(None|\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private void HandleReportLine(string line)
        {
            if (reportProtocolSeen) return; // the full path arrives through @TRACK_REPORT

            string name = line.Replace("Detailed report saved to:", "").Trim();
            string foundPath = null;
            foreach (string root in rootFolders)
            {
                try
                {
                    foundPath = Directory.EnumerateFiles(root)
                        .FirstOrDefault(f => Path.GetFileName(f) == name);
                }
                catch { }
                if (foundPath != null) break;
            }

            if (foundPath != null)
                RegisterReport(foundPath);
        }

        private void RegisterReport(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;

            int exported = 0;
            bool hasCount = false;
            try
            {
                string html = File.ReadAllText(path, Encoding.UTF8);
                var match = SpectroExportedRe.Match(html);
                if (match.Success)
                {
                    hasCount = true;
                    int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out exported); // "None" stays 0
                }
            }
            catch { }

            string dirKey = null;
            try { dirKey = NormalizeDirKey(Path.GetDirectoryName(path)); } catch { }

            Dispatcher.Invoke(() =>
            {
                if (!reportPaths.Contains(path, StringComparer.OrdinalIgnoreCase))
                    reportPaths.Add(path);
                if (dirKey != null)
                {
                    foreach (FolderRun run in folderRuns)
                        if (string.Equals(run.Key, dirKey, StringComparison.OrdinalIgnoreCase))
                            run.ReportPath = path;
                }
                if (hasCount)
                    reportSpectroCounts[path] = exported;
                openReportBtn.IsEnabled = true;
                UpdateSpectroCountDisplay();
            });
        }

        private void UpdateSpectroHighlightExtent()
        {
            if (spectroVisual == null || spectroHighlightScale == null || spectroDisplayedCount <= 0)
                return;

            double width = spectroVisual.ActualWidth;
            if (width <= 0) return; // SizeChanged will retry after the first layout pass.

            const double step = 11.0;
            double delta = spectroDisplayedCount < 10 ? -step :
                           spectroDisplayedCount > 99 ? step : 0.0;
            spectroHighlightScale.ScaleX = Math.Max(0.1, (width + delta) / width);
        }

        private void UpdateSpectroCounterHighlight(bool animatePressTransition)
        {
            if (spectroBackgroundBrush == null) return;

            Color target = spectroPointerPressed
                ? Theme.Brush("RaisedPressed").Color
                : spectroPointerOver ? Theme.Brush("RaisedHover").Color : Colors.Transparent;

            if (animatePressTransition && RunButtonAnimates)
            {
                spectroBackgroundBrush.BeginAnimation(SolidColorBrush.ColorProperty,
                    new ColorAnimation(target, TimeSpan.FromMilliseconds(spectroPointerPressed ? 70 : 125))
                    { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            }
            else
            {
                spectroBackgroundBrush.BeginAnimation(SolidColorBrush.ColorProperty, null);
                spectroBackgroundBrush.Color = target;
            }
        }

        private void SetSpectroPressFeedback(bool pressed, bool animate)
        {
            if (spectroPressOffset == null) return;
            double target = pressed ? 1.0 : 0.0;
            if (animate && RunButtonAnimates)
            {
                spectroPressOffset.BeginAnimation(TranslateTransform.YProperty,
                    new DoubleAnimation(target, TimeSpan.FromMilliseconds(pressed ? 55 : 125))
                    { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            }
            else
            {
                spectroPressOffset.BeginAnimation(TranslateTransform.YProperty, null);
                spectroPressOffset.Y = target;
            }
        }

        private bool chinAnimationSuppressed;

        private void SetChinVisibility(FrameworkElement el, bool visible)
        {
            if (el == null) return;
            var scale = el.RenderTransform as ScaleTransform;
            if (scale == null)
            {
                scale = new ScaleTransform(1.0, 1.0);
                el.RenderTransform = scale;
                el.RenderTransformOrigin = el is TextBlock ? new Point(0.0, 0.5) : new Point(0.5, 0.5);
            }

            el.BeginAnimation(UIElement.OpacityProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);

            if (!visible)
            {
                el.Visibility = Visibility.Collapsed;
                el.Opacity = 1.0;
                scale.ScaleX = 1.0;
                scale.ScaleY = 1.0;
                return;
            }

            bool wasVisible = el.Visibility == Visibility.Visible;
            el.Visibility = Visibility.Visible;
            if (wasVisible || chinAnimationSuppressed || !RunButtonAnimates)
            {
                el.Opacity = 1.0;
                scale.ScaleX = 1.0;
                scale.ScaleY = 1.0;
                return;
            }

            const double StartScaleX = 0.78;
            const double StartScaleY = 0.86;
            var span = TimeSpan.FromMilliseconds(UiMotion.MediumMs);
            var ease = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.25 };
            el.Opacity = 0.0;
            scale.ScaleX = StartScaleX;
            scale.ScaleY = StartScaleY;
            el.BeginAnimation(UIElement.OpacityProperty,
                new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(UiMotion.MediumMs))
                { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(StartScaleX, 1.0, span) { EasingFunction = ease });
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(StartScaleY, 1.0, span) { EasingFunction = ease });
        }

        private void SetSpectroCounterVisibility(bool visible)
        {
            if (spectroBox == null || spectroAppearScale == null) return;

            if (!visible)
            {
                spectroPointerOver = false;
                spectroPointerPressed = false;
                spectroDisplayedCount = 0;
                if (spectroHighlightScale != null) spectroHighlightScale.ScaleX = 1.0;
                if (spectroBox.IsMouseCaptured) spectroBox.ReleaseMouseCapture();
                UpdateSpectroCounterHighlight(false);
                SetSpectroPressFeedback(false, false);
                spectroBox.BeginAnimation(UIElement.OpacityProperty, null);
                spectroAppearScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                spectroAppearScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                spectroBox.Visibility = Visibility.Collapsed;
                spectroBox.Opacity = 1.0;
                spectroAppearScale.ScaleX = 1.0;
                spectroAppearScale.ScaleY = 1.0;
                return;
            }

            bool wasVisible = spectroBox.Visibility == Visibility.Visible;
            spectroBox.Visibility = Visibility.Visible;
            if (wasVisible) return;

            bool animate = RunButtonAnimates;
            if (!animate)
            {
                spectroBox.BeginAnimation(UIElement.OpacityProperty, null);
                spectroAppearScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                spectroAppearScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                spectroBox.Opacity = 1.0;
                spectroAppearScale.ScaleX = 1.0;
                spectroAppearScale.ScaleY = 1.0;
                return;
            }

            const double StartScaleX = 0.78;
            const double StartScaleY = 0.86;
            var span = TimeSpan.FromMilliseconds(UiMotion.MediumMs);
            var ease = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.25 };

            spectroBox.Opacity = 0.0;
            spectroAppearScale.ScaleX = StartScaleX;
            spectroAppearScale.ScaleY = StartScaleY;
            spectroBox.BeginAnimation(UIElement.OpacityProperty,
                new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(UiMotion.MediumMs))
                { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            spectroAppearScale.BeginAnimation(ScaleTransform.ScaleXProperty,
                new DoubleAnimation(StartScaleX, 1.0, span) { EasingFunction = ease });
            spectroAppearScale.BeginAnimation(ScaleTransform.ScaleYProperty,
                new DoubleAnimation(StartScaleY, 1.0, span) { EasingFunction = ease });
        }

        private void UpdateSpectroCountDisplay()
        {
            // Show the counter only when at least one spectrogram has actually been counted.
            // No-files mode renders none, and a zero count stays hidden in every other mode too.
            if (lastRunMode == RunMode.NoFiles || lastRunMode == RunMode.AuCDtectOnly || statsText.Visibility != Visibility.Visible)
            {
                SetSpectroCounterVisibility(false);
                return;
            }

            int count = spectroCountFromReport ? spectroSavedCount : spectroLiveCount;
            if (count <= 0)
            {
                spectroCountText.Inlines.Clear();
                SetSpectroCounterVisibility(false);
                return;
            }

            spectroCountText.Inlines.Clear();
            AddStatRuns(spectroCountText.Inlines, "PNG", count, "Info");
            spectroDisplayedCount = count;
            UpdateSpectroHighlightExtent();
            SetSpectroCounterVisibility(true);
        }

        private const string SpectroFolderName = "review_spectrograms";

        private static List<string> FindSpectroFolders(List<string> runDirs, DateTime since, bool thisRunOnly)
        {
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            DateTime limit = since.AddSeconds(-2);
            foreach (string runDir in runDirs)
            {
                try
                {
                    string dir = Path.Combine(runDir, SpectroFolderName);
                    if (!Directory.Exists(dir) || !seen.Add(dir)) continue;
                    bool any = Directory.EnumerateFiles(dir, "*.png")
                        .Any(f => !thisRunOnly || File.GetLastWriteTime(f) >= limit);
                    if (any) result.Add(dir);
                }
                catch { }
            }
            return result;
        }

        private void OpenFolder(string dir)
        {
            try
            {
                Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
            }
            catch (Exception ex)
            {
                LauncherMessageBox(L("Unable to open file:") + "\n\n" + ex.Message, AppTitle,
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private async void ShowSpectrograms()
        {
            List<string> runDirs = folderRuns.Select(r => r.Path).ToList();
            DateTime since = runStartedAt;
            List<string> folders;
            try
            {
                folders = await Task.Run(() =>
                {
                    var found = FindSpectroFolders(runDirs, since, true);
                    return found.Count > 0 ? found : FindSpectroFolders(runDirs, since, false);
                });
            }
            catch { folders = new List<string>(); }

            if (folders.Count == 0) return;
            if (folders.Count == 1)
            {
                OpenFolder(folders[0]);
                return;
            }

            spectroRows.Children.Clear();
            foreach (string dir in folders)
            {
                string target = dir;
                string album = Path.GetDirectoryName(dir);
                addSpectroItem("\uE8B7", FolderDisplayName(string.IsNullOrEmpty(album) ? dir : album), () => OpenFolder(target));
            }
            toggleSpectroMenu();
        }

        private string GetRecentStderr()
        {
            string output;
            lock (stderrBufferLock)
                output = string.Join(Environment.NewLine, stderrBuffer.ToArray());

            if (output.Length > MaxStderrDisplayChars)
                output = "…" + output.Substring(output.Length - MaxStderrDisplayChars);
            return output;
        }

        private void TryFinish(Process process)
        {
            int exitCode;
            lock (finishLock)
            {
                if (!stdoutClosed || !stderrClosed || !processExited) return;
                if (finishHandled) return;
                finishHandled = true;
                exitCode = pendingExitCode;
            }

            try
            {
                Dispatcher.Invoke(() => FinishProcess(exitCode));
            }
            finally
            {
                process.Dispose();
                if (ReferenceEquals(currentProcess, process))
                    currentProcess = null;

                if (closeAfterStop)
                    ScheduleCloseAfterStop();
            }
        }

        private void FinishProcess(int exitCode)
        {
            CloseIntegrityCheck();
            if (exitCode != 0 && !stopRequested)
            {
                string message = L("AW.exe exited with error code") + " " + exitCode;
                string diagnostics = GetRecentStderr();
                if (!string.IsNullOrWhiteSpace(diagnostics))
                    message += "\n\n" + L("Last error output:") + "\n" + diagnostics;

                LauncherMessageBox(this, message, AppTitle,
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }

            // When every report states its export count, their sum replaces the live count (as it did with one report).
            if (!stopRequested && reportSpectroCounts.Count > 0 && reportSpectroCounts.Count == reportPaths.Count)
            {
                spectroSavedCount = reportSpectroCounts.Values.Sum();
                spectroCountFromReport = true;
                UpdateSpectroCountDisplay();
            }

            ResetInterface();

            if (openReportBtn.IsEnabled)
                openReportBtn.Focus();
        }

        private void OpenReport_Click(object sender, RoutedEventArgs e)
        {
            if (reportPaths.Count == 0) return;
            // One folder: open its report. Several folders: let the user pick (the list also shows what is still to come).
            string target = (folderRuns.Count > 1 || reportPaths.Count > 1) ? ChooseReport() : reportPaths[0];
            if (target == null) return;
            OpenReportFile(target);
        }

        private void UpdateEntryFromRun(ReportEntry entry, FolderRun run)
        {
            entry.Folder = FolderDisplayName(run.Path);
            if (run.ReportPath != null)
            {
                entry.Location = run.ReportPath;
                entry.ReportPath = run.ReportPath;
                entry.Status = L("Ready");
                entry.StatusBrush = Theme.Brush("Good");
                entry.IsReady = true;
                return;
            }

            entry.Location = run.Path;
            entry.ReportPath = null;
            entry.IsReady = false;
            if (!isRunning)
            {
                // Spectrograms only writes no report by design, so "No report" would read as a failure.
                bool noReportByDesign = lastRunMode == RunMode.SpectroOnly && run.Count > 0 && run.Done >= run.Count;
                entry.Status = L(noReportByDesign ? "Ready" : "No report");
                entry.StatusBrush = Theme.Brush(noReportByDesign ? "Good" : "TextDim");
            }
            else if (run.Count > 0 && run.Done >= run.Count && lastRunMode != RunMode.SpectroOnly)
            {
                entry.Status = L("Writing report");
                entry.StatusBrush = Theme.Brush("Info");
            }
            else if (run.Started > 0)
            {
                entry.Status = L("Processing") + " " + run.Done.ToString(CultureInfo.InvariantCulture) + "/" +
                               run.Count.ToString(CultureInfo.InvariantCulture);
                entry.StatusBrush = Theme.Brush("Info");
            }
            else
            {
                entry.Status = L("Waiting");
                entry.StatusBrush = Theme.Brush("TextDim");
            }
        }

        private void SyncReportEntries(ObservableCollection<ReportEntry> entries)
        {
            for (int i = 0; i < folderRuns.Count; i++)
            {
                if (i >= entries.Count) entries.Add(new ReportEntry());
                UpdateEntryFromRun(entries[i], folderRuns[i]);
            }

            var runReportPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var run in folderRuns)
                if (run.ReportPath != null) runReportPaths.Add(run.ReportPath);
            var extras = reportPaths
                .Where(rp => rp != null && !runReportPaths.Contains(rp))
                .ToList();
            for (int j = 0; j < extras.Count; j++)
            {
                int pos = folderRuns.Count + j;
                if (pos >= entries.Count) entries.Add(new ReportEntry());
                ReportEntry entry = entries[pos];
                entry.Folder = FolderDisplayName(Path.GetDirectoryName(extras[j]) ?? extras[j]);
                entry.Location = extras[j];
                entry.ReportPath = extras[j];
                entry.Status = L("Ready");
                entry.StatusBrush = Theme.Brush("Good");
                entry.IsReady = true;
            }
        }

        private string ChooseReport()
        {
            string chosen = null;
            var entries = new ObservableCollection<ReportEntry>();
            SyncReportEntries(entries);

            var itemTemplate = (DataTemplate)XamlReader.Parse(Theme.Xaml(@"
                <DataTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'>
                    <Grid>
                        <Grid.ColumnDefinitions>
                            <ColumnDefinition Width='*'/>
                            <ColumnDefinition Width='Auto'/>
                        </Grid.ColumnDefinitions>
                        <StackPanel Grid.Column='0'>
                            <TextBlock Text='{Binding Folder}' Foreground='$Text$' FontWeight='SemiBold'
                                       TextTrimming='CharacterEllipsis'/>
                            <TextBlock Text='{Binding Location}' Foreground='$TextDim$' FontSize='12'
                                       TextTrimming='CharacterEllipsis' Margin='0,2,0,0'/>
                        </StackPanel>
                        <TextBlock Grid.Column='1' Text='{Binding Status}' Foreground='{Binding StatusBrush}'
                                   FontWeight='SemiBold' VerticalAlignment='Center' Margin='14,0,0,0'/>
                    </Grid>
                </DataTemplate>"));

            var rowTemplate = (ControlTemplate)XamlReader.Parse(Theme.Xaml(@"
                <ControlTemplate TargetType='ListBoxItem' xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                                  xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
                    <Border x:Name='ItemBorder' Background='Transparent' CornerRadius='3' Padding='8,6' Margin='0,0,0,1'>
                        <ContentPresenter/>
                    </Border>
                    <ControlTemplate.Triggers>
                        <Trigger Property='IsMouseOver' Value='True'>
                            <Setter TargetName='ItemBorder' Property='Background' Value='$RaisedHover$'/>
                        </Trigger>
                        <Trigger Property='IsSelected' Value='True'>
                            <Setter TargetName='ItemBorder' Property='Background' Value='$AccentTint$'/>
                        </Trigger>
                        <Trigger Property='IsEnabled' Value='False'>
                            <Setter TargetName='ItemBorder' Property='Opacity' Value='0.55'/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>"));
            var rowStyle = new Style(typeof(ListBoxItem));
            rowStyle.Setters.Add(new Setter(Control.TemplateProperty, rowTemplate));
            rowStyle.Setters.Add(new Setter(Control.ForegroundProperty, Theme.Brush("Text")));
            rowStyle.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
            rowStyle.Setters.Add(new Setter(FrameworkElement.FocusVisualStyleProperty, null));
            // Folders that have no report yet cannot be picked.
            rowStyle.Setters.Add(new Setter(UIElement.IsEnabledProperty, new System.Windows.Data.Binding("IsReady")));

            var list = new ListBox
            {
                ItemsSource = entries,
                ItemTemplate = itemTemplate,
                ItemContainerStyle = rowStyle,
                Width = Math.Round(560.0 * uiFontSize / 13.0),
                MaxHeight = 340,
                // The frame (surface, 1 DIP border, rounded corners) is drawn by the Border around the list,
                // exactly like the content frame of the Track information window.
                Background = Brushes.Transparent,
                Foreground = Theme.Brush("Text"),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(3)
            };
            ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
            Theme.ApplyScrollBars(list);

            var dlg = new Window
            {
                Title = L("Open report"),
                Owner = this,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ResizeMode = ResizeMode.NoResize,
                SizeToContent = SizeToContent.WidthAndHeight,
                ShowInTaskbar = false,
                Background = Theme.BrushOr("PreviewBg", "Bg"),
                Foreground = Theme.Brush("Text"),
                FontFamily = new FontFamily(uiFontFamily),
                FontSize = uiFontSize,
                FontWeight = uiFontBold ? FontWeights.SemiBold : FontWeights.Normal,
                UseLayoutRounding = true,
                SnapsToDevicePixels = true
            };

            var openBtn = new Button
            {
                Content = L("Open"),
                MinWidth = 80,
                Padding = new Thickness(12, 0, 12, 0),
                Height = ScaledControlHeight(32),
                Margin = new Thickness(0, 0, 8, 0),
                Style = dialogPrimaryButtonStyle,
                IsDefault = true
            };
            openBtn.Click += (s2, e2) =>
            {
                var entry = list.SelectedItem as ReportEntry;
                if (entry == null || !entry.IsReady) return;
                chosen = entry.ReportPath;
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

            Action refreshSelection = () =>
            {
                var current = list.SelectedItem as ReportEntry;
                if (current == null || !current.IsReady)
                    list.SelectedItem = entries.FirstOrDefault(x => x.IsReady);
                var picked = list.SelectedItem as ReportEntry;
                openBtn.IsEnabled = picked != null && picked.IsReady;
            };
            list.SelectionChanged += (s2, e2) =>
            {
                var picked = list.SelectedItem as ReportEntry;
                openBtn.IsEnabled = picked != null && picked.IsReady;
            };
            list.MouseDoubleClick += (s2, e2) =>
            {
                var row = ItemsControl.ContainerFromElement(list, e2.OriginalSource as DependencyObject) as ListBoxItem;
                if (row != null) openBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            };
            refreshSelection();

            // Cheap live refresh: a handful of property updates twice a second, only while this window is open.
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            timer.Tick += (s2, e2) =>
            {
                SyncReportEntries(entries);
                refreshSelection();
            };
            timer.Start();
            dlg.Closed += (s2, e2) => timer.Stop();

            // Same structure as the Track information window: file-header-style caption row, a framed content
            // area with 10 DIP side insets, and a footer bar with 16 / 10 DIP insets and right-aligned buttons.
            var root = new Grid { Background = Theme.BrushOr("PreviewBg", "Bg") };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // caption
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // list
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // footer actions

            var heading = new TextBlock
            {
                Text = L("Choose a report to open"),
                FontSize = uiFontSize + 1.0,
                FontWeight = FontWeights.Bold,
                Foreground = Theme.Brush("Text"),
                Margin = new Thickness(10, 6, 10, 8)
            };
            Grid.SetRow(heading, 0);
            root.Children.Add(heading);

            var listFrame = new Border
            {
                Background = Theme.BrushOr("PreviewSurface", "Surface"),
                BorderBrush = Theme.BrushOr("PreviewLine", "Line"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(0),
                Margin = new Thickness(10, 0, 10, 0),
                Child = list
            };
            Grid.SetRow(listFrame, 1);
            root.Children.Add(listFrame);

            var buttons = new Grid
            {
                Margin = new Thickness(16, 8, 10, 8),
                Height = ScaledControlHeight(32),
                ClipToBounds = true
            };
            buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var buttonGroup = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            buttonGroup.Children.Add(openBtn);
            buttonGroup.Children.Add(cancelBtn);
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
                SnapsToDevicePixels = true,
                Margin = new Thickness(0)
            };
            Panel.SetZIndex(titleSeparator, 1000);
            root.Children.Add(titleSeparator);

            dlg.Content = root;
            dlg.SourceInitialized += (s0, e0) => ApplyWindowFrame(dlg, true);

            dlg.Loaded += (s2, e2) =>
            {
                if (list.SelectedItem != null)
                {
                    list.ScrollIntoView(list.SelectedItem);
                    var item = list.ItemContainerGenerator.ContainerFromItem(list.SelectedItem) as ListBoxItem;
                    if (item != null) item.Focus();
                }
            };

            return dlg.ShowDialog() == true ? chosen : null;
        }

        private void OpenReportFile(string reportPath)
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = reportPath,
                    UseShellExecute = true
                });
            }
            catch
            {
                try
                {
                    Process.Start("explorer.exe", "/select," + QuoteArg(reportPath));
                }
                catch
                {
                    LauncherMessageBox(L("Unable to open report."), AppTitle,
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
        }
    }
}
