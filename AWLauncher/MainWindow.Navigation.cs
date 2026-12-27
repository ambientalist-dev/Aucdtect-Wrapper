// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace AWLauncherWpf
{
    // MainWindow (partial): right-click action on a track, paging through the list from the
    // tool windows, and keeping the spectrum caches in step with the list.
    public partial class MainWindow
    {
        // ---- Right-click action (settings dialog, ini key "RightClickAction") ----

        private const string DefaultRightClickAction = "Open";
        private string rightClickAction = DefaultRightClickAction;

        // Ini value and menu caption (localization key), in the order of the settings list.
        private static readonly string[][] RightClickActions =
        {
            new[] { "Open", "Open file" },
            new[] { "Info", "Track information" },
            new[] { "Spectrogram", "View spectrogram" },
            new[] { "Frequency", "Frequency analysis" },
            new[] { "Folder", "Show in folder" },
            new[] { "Menu", "Context menu" }
        };

        private static string NormalizeRightClickAction(string value)
        {
            foreach (string[] action in RightClickActions)
                if (string.Equals(action[0], value, StringComparison.OrdinalIgnoreCase)) return action[0];
            return DefaultRightClickAction;
        }

        // Runs the chosen action instead of opening the menu. False leaves the menu to open:
        // keyboard request, Shift, several tracks, or an action that is unavailable right now.
        private bool TryRunRightClickAction(ContextMenuEventArgs e)
        {
            if (e.CursorLeft < 0 || (Keyboard.Modifiers & ModifierKeys.Shift) != 0) return false;
            if (FindListViewItem(e.OriginalSource as DependencyObject) == null) return false;
            List<TrackViewModel> selected = GetSelectedTracks();
            if (selected.Count != 1) return false;

            MenuItem item;
            switch (rightClickAction)
            {
                case "Open": item = trackOpenMenuItem; break;
                case "Info": item = trackInfoMenuItem; break;
                case "Spectrogram": item = trackPreviewSpectrogramMenuItem; break;
                case "Frequency": item = trackFrequencyAnalysisMenuItem; break;
                case "Folder": item = trackShowFolderMenuItem; break;
                default: return false;
            }
            if (!item.IsEnabled) return false;

            // Same handler as the menu command; run it after the mouse event has finished.
            Dispatcher.BeginInvoke(new Action(() =>
                item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent))));
            return true;
        }

        // ---- Paging through the track list ----

        internal string Localize(string key) { return L(key); }

        private List<string> ListedTrackPaths()
        {
            var paths = new List<string>();
            if (listView == null) return paths;
            foreach (TrackViewModel vm in listView.Items.OfType<TrackViewModel>())
                paths.Add(NormalizeShellPath(GetTrackPathForCopy(vm)));
            return paths;
        }

        private static int IndexOfPath(List<string> paths, string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return -1;
            return paths.FindIndex(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        }

        // A file that is not in the list leads to the first track (next) or the last one (previous).
        private TrackNavigationState NavigationStateFor(List<string> paths, string currentPath)
        {
            int index = IndexOfPath(paths, currentPath);
            bool idle = !isRunning && !preparingInputs;
            return new TrackNavigationState
            {
                Visible = paths.Count > 1,
                CanPrevious = idle && (index < 0 || index > 0),
                CanNext = idle && (index < 0 || index < paths.Count - 1),
                Counter = (index < 0 ? "–" : (index + 1).ToString()) + " / " + paths.Count
            };
        }

        // No wrap-around. Tracks whose file has disappeared are skipped.
        private string FindAdjacentTrack(string currentPath, int direction)
        {
            List<string> paths = ListedTrackPaths();
            int index = IndexOfPath(paths, currentPath);
            if (index < 0) index = direction > 0 ? -1 : paths.Count;
            for (int i = index + direction; i >= 0 && i < paths.Count; i += direction)
                if (FileExistsForLauncher(paths[i])) return paths[i];
            return null;
        }

        private void NavigateSpectrogram(SpectrogramPreviewWindow preview, int direction)
        {
            if (isRunning || preparingInputs || !ReferenceEquals(activeSpectrogramPreview, preview)) return;
            string next = FindAdjacentTrack(preview.SourcePath, direction);
            if (next != null) OpenSpectrogramMode(next, true);
        }

        private void NavigateFrequencyAnalysis(FrequencyAnalysisWindow window, int direction)
        {
            if (isRunning || preparingInputs || !ReferenceEquals(activeFrequencyAnalysisWindow, window)) return;
            string next = FindAdjacentTrack(window.SourcePath, direction);
            if (next != null) OpenFrequencyAnalysis(next);
        }

        private void UpdateTrackNavigation()
        {
            if (activeSpectrogramPreview == null && activeFrequencyAnalysisWindow == null) return;
            List<string> paths = ListedTrackPaths();
            if (activeSpectrogramPreview != null)
                activeSpectrogramPreview.SetNavigation(
                    NavigationStateFor(paths, activeSpectrogramPreview.SourcePath));
            if (activeFrequencyAnalysisWindow != null)
                activeFrequencyAnalysisWindow.SetNavigation(
                    NavigationStateFor(paths, activeFrequencyAnalysisWindow.SourcePath));
        }

        // ---- Cache lifetime follows the track list ----

        private HashSet<string> cachedListPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private bool trackListSyncPending;

        // The list is often rebuilt (Clear + Add) with the same tracks, so compare the result
        // only after the whole change has been made.
        private void ScheduleTrackListSync()
        {
            if (trackListSyncPending) return;
            trackListSyncPending = true;
            Dispatcher.BeginInvoke(new Action(SyncTrackListCaches), DispatcherPriority.Background);
        }

        private void SyncTrackListCaches()
        {
            trackListSyncPending = false;
            var current = new HashSet<string>(ListedTrackPaths(), StringComparer.OrdinalIgnoreCase);
            if (cachedListPaths.Count > 0 && !cachedListPaths.Overlaps(current))
            {
                // Cleared, or replaced by a different list.
                SpectrogramSnapshotCache.Clear();
                FrequencyAnalysisWindow.ClearCache();
            }
            else
            {
                foreach (string removed in cachedListPaths.Where(p => !current.Contains(p)))
                {
                    SpectrogramSnapshotCache.RemovePath(removed);
                    FrequencyAnalysisWindow.RemoveCachedPath(removed);
                }
            }
            cachedListPaths = current;
            UpdateTrackNavigation();
        }
    }
}
