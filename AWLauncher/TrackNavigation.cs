// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AWLauncherWpf
{
    // Where the file shown in a tool window stands in the launcher's track list.
    internal struct TrackNavigationState
    {
        public bool Visible;      // the list holds more than one track
        public bool CanPrevious;
        public bool CanNext;
        public string Counter;    // "3 / 12"; a dash for a file that is not in the list
    }

    // The "< 3 / 12 >" toolbar group shared by Real-Time Preview and Frequency analysis.
    internal sealed class TrackNavigationBar
    {
        private readonly StackPanel _panel;
        private readonly Button _previous;
        private readonly Button _next;
        private readonly TextBlock _counter;
        private TrackNavigationState _state;
        private bool _blocked;

        public event Action<int> Requested;

        public FrameworkElement Element { get { return _panel; } }
        public bool IsAvailable { get { return _state.Visible; } }

        public TrackNavigationBar(string previousTooltip, string nextTooltip,
            string fontFamily, double fontSize, bool fontBold)
        {
            _panel = new StackPanel { Orientation = Orientation.Horizontal, Visibility = Visibility.Collapsed };
            _previous = CreateArrow("\uE76B", previousTooltip, fontFamily, fontSize, fontBold);
            _previous.Click += (s, e) => Request(-1);
            _next = CreateArrow("\uE76C", nextTooltip, fontFamily, fontSize, fontBold);
            _next.Click += (s, e) => Request(1);
            _counter = new TextBlock
            {
                Foreground = Theme.Brush("TextDim"),
                VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0)
            };
            _panel.Children.Add(_previous);
            _panel.Children.Add(_counter);
            _panel.Children.Add(_next);
            ApplyFontSettings(fontFamily, fontSize, fontBold);
        }

        private static Button CreateArrow(string glyph, string tooltip,
            string fontFamily, double fontSize, bool fontBold)
        {
            Button button = PreviewWindowToolbar.CreateButton(glyph, tooltip, 36, fontFamily, fontSize, fontBold);
            button.FontFamily = new FontFamily("Segoe MDL2 Assets");
            button.Focusable = false; // Enter and Space never page by accident
            button.IsEnabled = false;
            return button;
        }

        // direction: -1 previous, 1 next, int.MinValue first, int.MaxValue last. Does nothing where the matching button is disabled.
        public void Request(int direction)
        {
            Button button = direction < 0 ? _previous : _next;
            if (_state.Visible && button.IsEnabled) Requested?.Invoke(direction);
        }

        public void SetState(TrackNavigationState state)
        {
            _state = state;
            _counter.Text = state.Counter ?? string.Empty;
            _panel.Visibility = state.Visible ? Visibility.Visible : Visibility.Collapsed;
            UpdateEnabled();
        }

        // The window blocks paging while it is saving a PNG or resolving a drop.
        public void SetBlocked(bool blocked)
        {
            _blocked = blocked;
            UpdateEnabled();
        }

        private void UpdateEnabled()
        {
            _previous.IsEnabled = !_blocked && _state.CanPrevious;
            _next.IsEnabled = !_blocked && _state.CanNext;
        }

        public void ApplyTheme()
        {
            PreviewWindowToolbar.ApplyButtonTheme(_previous);
            PreviewWindowToolbar.ApplyButtonTheme(_next);
            _counter.Foreground = Theme.Brush("TextDim");
        }

        public void ApplyFontSettings(string fontFamily, double fontSize, bool fontBold)
        {
            double height = Math.Max(32.0, Math.Ceiling(fontSize * 1.75));
            foreach (Button button in new[] { _previous, _next })
            {
                button.FontSize = fontSize;
                button.Height = height;
            }
            _counter.FontFamily = new FontFamily(string.IsNullOrWhiteSpace(fontFamily) ? "Segoe UI" : fontFamily);
            _counter.FontSize = fontSize;
            _counter.FontWeight = fontBold ? FontWeights.SemiBold : FontWeights.Normal;
            _counter.MinWidth = Math.Round(fontSize * 4.5);
        }
    }

    // A finished spectrogram: the picture and what is needed to show it again without AW.exe.
    internal sealed class SpectrogramSnapshot
    {
        public int Width, Height;
        public byte[] CompressedPixels;
        public int SampleRate;
        public string CodecName, BitrateBasis;
        public double? StreamBitrateKbps, FileBitrateKbps;
        public int PlotX, PlotY, PlotWidth, PlotHeight;
        public double GuideX, GuideY, GuideWidth, GuideHeight;
        public bool FullResolutionZoom;
        public bool Average;

        public byte[] DecompressPixels()
        {
            var pixels = new byte[checked(Width * Height * 4)];
            using (var deflate = new DeflateStream(new MemoryStream(CompressedPixels), CompressionMode.Decompress))
            {
                int read = 0;
                while (read < pixels.Length)
                {
                    int count = deflate.Read(pixels, read, pixels.Length - read);
                    if (count <= 0) throw new InvalidDataException("Cached spectrogram is incomplete.");
                    read += count;
                }
            }
            return pixels;
        }

        public static byte[] Compress(byte[] pixels)
        {
            using (var buffer = new MemoryStream())
            {
                using (var deflate = new DeflateStream(buffer, CompressionLevel.Fastest, true))
                    deflate.Write(pixels, 0, pixels.Length);
                return buffer.ToArray();
            }
        }
    }

    // Lives as long as the launcher's track list (not the preview window). Compressed pictures
    // only, with a hard size limit; the least recently shown ones are dropped first.
    internal static class SpectrogramSnapshotCache
    {
        private const long ByteLimit = 512L * 1024L * 1024L;

        private sealed class Entry
        {
            public SpectrogramSnapshot Snapshot;
            public long Used;
        }

        private static readonly Dictionary<string, Entry> Entries =
            new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        private static readonly object Sync = new object();
        private static long _bytes;
        private static long _clock;
        private static int _generation;

        // Changes on every removal, so a picture still being compressed cannot bring an entry back.
        public static int Generation { get { return Volatile.Read(ref _generation); } }

        // Path + size + modification time: a changed file never matches an old picture.
        public static string FileStamp(string path)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path)) return null;
                string full = Path.GetFullPath(path);
                var info = new FileInfo(full);
                if (!info.Exists) return null;
                return full + "|" + info.Length.ToString(CultureInfo.InvariantCulture)
                    + "|" + info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture);
            }
            catch { return null; }
        }

        private static string Key(string stamp, bool average)
        {
            return stamp + (average ? "|average" : "|normal");
        }

        public static SpectrogramSnapshot TryGet(string stamp, bool average)
        {
            if (stamp == null) return null;
            lock (Sync)
            {
                Entry entry;
                if (!Entries.TryGetValue(Key(stamp, average), out entry)) return null;
                entry.Used = ++_clock;
                return entry.Snapshot;
            }
        }

        public static void Store(string stamp, SpectrogramSnapshot snapshot, int generation)
        {
            if (stamp == null || snapshot == null || snapshot.CompressedPixels.LongLength > ByteLimit) return;
            lock (Sync)
            {
                if (generation != _generation) return;
                string key = Key(stamp, snapshot.Average);
                Remove(key);
                Entries[key] = new Entry { Snapshot = snapshot, Used = ++_clock };
                _bytes += snapshot.CompressedPixels.LongLength;
                while (_bytes > ByteLimit)
                {
                    string oldest = null;
                    long used = long.MaxValue;
                    foreach (var pair in Entries)
                    {
                        if (pair.Value.Used >= used) continue;
                        used = pair.Value.Used;
                        oldest = pair.Key;
                    }
                    if (oldest == null) break;
                    Remove(oldest);
                }
            }
        }

        private static void Remove(string key)
        {
            Entry entry;
            if (!Entries.TryGetValue(key, out entry)) return;
            _bytes -= entry.Snapshot.CompressedPixels.LongLength;
            Entries.Remove(key);
        }

        public static void RemovePath(string path)
        {
            string prefix;
            try { prefix = Path.GetFullPath(path) + "|"; }
            catch { return; }
            lock (Sync)
            {
                _generation++;
                var doomed = new List<string>();
                foreach (string key in Entries.Keys)
                    if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) doomed.Add(key);
                foreach (string key in doomed) Remove(key);
            }
        }

        public static void Clear()
        {
            lock (Sync)
            {
                _generation++;
                Entries.Clear();
                _bytes = 0;
            }
        }
    }
}
