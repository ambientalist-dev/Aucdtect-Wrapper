// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace AWLauncherWpf
{
    // MainWindow (partial): double-click action on a track, paging through the list from the
    // tool windows, and keeping the spectrum caches in step with the list.
    public partial class MainWindow
    {
        // ---- Double-click action (settings dialog, ini key "DoubleClickAction"; Enter does the same) ----

        private const string DefaultDoubleClickAction = "Open";
        private string doubleClickAction = DefaultDoubleClickAction;

        // Ini value and menu caption (localization key), in the order of the settings list.
        private static readonly string[][] DoubleClickActions =
        {
            new[] { "Open", "Open file" },
            new[] { "Info", "Track information" },
            new[] { "Spectrogram", "View spectrogram" },
            new[] { "Frequency", "Frequency analysis" },
            new[] { "Folder", "Show in folder" }
        };

        private static string NormalizeDoubleClickAction(string value)
        {
            foreach (string[] action in DoubleClickActions)
                if (string.Equals(action[0], value, StringComparison.OrdinalIgnoreCase)) return action[0];
            return DefaultDoubleClickAction;
        }

        private MenuItem MenuItemForAction(string action)
        {
            switch (action)
            {
                case "Info": return trackInfoMenuItem;
                case "Spectrogram": return trackPreviewSpectrogramMenuItem;
                case "Frequency": return trackFrequencyAnalysisMenuItem;
                case "Folder": return trackShowFolderMenuItem;
                default: return trackOpenMenuItem;
            }
        }

        // The track must be the only selected one. An action that is unavailable right now
        // (for example a spectrogram during analysis) shows the menu, where it is greyed out.
        private void RunDoubleClickAction(TrackViewModel vm)
        {
            if (doubleClickAction == DefaultDoubleClickAction)
            {
                OpenTrackFile(vm);
                return;
            }
            UpdateTrackContextMenu();
            MenuItem item = MenuItemForAction(doubleClickAction);
            if (item.IsEnabled)
            {
                item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                return;
            }
            trackContextMenu.PlacementTarget = listView;
            trackContextMenu.IsOpen = true;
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
            if (direction == int.MinValue || direction == int.MaxValue)
            {
                int step = direction < 0 ? 1 : -1;
                for (int i = direction < 0 ? 0 : paths.Count - 1; i >= 0 && i < paths.Count; i += step)
                    if (FileExistsForLauncher(paths[i])) return i == index ? null : paths[i];
                return null;
            }
            if (index < 0) index = direction > 0 ? -1 : paths.Count;
            for (int i = index + direction; i >= 0 && i < paths.Count; i += direction)
                if (FileExistsForLauncher(paths[i])) return paths[i];
            return null;
        }

        private void NavigateSpectrogram(SpectrogramPreviewWindow preview, int direction)
        {
            if (isRunning || preparingInputs || !ReferenceEquals(activeSpectrogramPreview, preview)) return;
            string next = FindAdjacentTrack(preview.SourcePath, direction);
            if (next != null) OpenSpectrogramMode(next);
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
