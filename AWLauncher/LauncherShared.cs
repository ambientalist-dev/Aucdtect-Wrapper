// SPDX-License-Identifier: GPL-3.0-or-later
// Shared types used by the launcher windows and services.
// This file is compiled together with the split MainWindow partials and preview windows.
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

// Shared launcher implementation: UiMotion
internal static class UiMotion
    {
        public const int Ms = 130;
        public const int MediumMs = 200;
    }

// Shared launcher implementation: Theme
internal static class Theme
    {
        private static readonly Dictionary<string, string> DarkTokens = new Dictionary<string, string>
        {
            // Surfaces
            { "Bg",            "#14161A" }, // window
            { "PreviewBg",     "#14161A" }, // preview-window surround
            { "PreviewSurface","#1B1E23" }, // preview status surface
            { "PreviewDivider","#3D4450" }, // caption divider in preview/tool windows
            { "Surface",       "#1B1E23" }, // list, popups
            { "Raised",        "#242830" }, // buttons, combo, column headers
            { "RaisedHover",   "#2D323B" },
            { "RaisedPressed", "#363C47" },
            { "RowHover",      "#14FFFFFF" },

            // Lines
            { "Line",          "#2B3038" }, // hairlines, row dividers
            { "LineStrong",    "#3D4450" }, // control borders

            // Text
            { "Text",          "#E6E9ED" },
            { "TextDim",       "#A3ABB6" },
            { "TextFaint",     "#838C98" },

            // Accent (focus ring, primary button, progress, checked state)
            { "Accent",        "#62A8D9" },
            { "AccentHover",   "#78B6E2" },
            { "AccentPressed", "#4E94C4" },
            { "AccentInk",     "#0E1A24" }, // text on an accent fill
            { "AccentTint",    "#3362A8D9" }, // ARGB: selected item, drop overlay

            // Verdict colors (Result column)
            { "Good",          "#55C47E" }, // CDDA
            { "Bad",           "#E5676B" }, // MPEG
            { "Warn",          "#E8A23B" }, // UNKNOWN
            { "Info",          "#62A8D9" }, // SPECTRUM (no verdict)
            { "Progress",      "#62A8D9" }, // Result column progress bar (same as the accent, as before)
            { "Highlight",     "#62A8D9" }, // drop-zone border and busy ring (blue in every theme; Dark/Light/Biscuit use their accent)
            { "HighlightTint", "#3362A8D9" }, // drop-zone fill
            { "Error",         "#D85C72" },

            // Fonts (XAML only)
            { "Mono",          "Consolas" }
        };

        private static readonly Dictionary<string, string> LightTokens = new Dictionary<string, string>
        {
            // Soft, paper-like light palette inspired by Hallmark Studio/Vellum:
            // warm grey-green surfaces instead of pure white, with restrained blue accents.
            { "Bg",            "#E8EAE5" }, // window: soft mineral grey
            { "PreviewBg",     "#D3D7D0" }, // subdued preview-window surround
            { "PreviewSurface","#DEE2DB" }, // subdued preview status surface
            { "PreviewDivider","#9DAAA0" }, // caption divider in preview/tool windows
            { "PreviewLine",   "#C4CBC2" }, // soft inner borders in preview/tool windows
            { "Surface",       "#F2F3EE" }, // list and popups: warm off-white, not white
            { "Raised",        "#E0E4DE" }, // buttons, combo, column headers
            { "RaisedHover",   "#D5DDD5" },
            { "RaisedPressed", "#C8D2C9" },
            { "RowHover",      "#160F1A15" },

            // Lines
            { "Line",          "#D0D7CF" }, // hairlines, row dividers
            { "LineStrong",    "#AAB6AC" }, // control borders

            // Text
            { "Text",          "#202A26" },
            { "TextDim",       "#52605A" },
            { "TextFaint",     "#5C685F" },

            // Restrained steel-blue accent
            { "Accent",        "#356F91" },
            { "AccentHover",   "#2B607E" },
            { "AccentPressed", "#234E68" },
            { "AccentInk",     "#F5F6F1" },
            { "AccentTint",    "#29356F91" },

            // Verdict colors, darkened for readability on pale surfaces
            { "Good",          "#247447" },
            { "Bad",           "#B13D47" },
            { "Warn",          "#94600F" },
            { "Info",          "#356F91" },
            { "Progress",      "#356F91" }, // Result column progress bar (same as the accent, as before)
            { "Highlight",     "#356F91" }, // drop-zone border and busy ring (blue in every theme; Dark/Light/Biscuit use their accent)
            { "HighlightTint", "#29356F91" }, // drop-zone fill
            { "Error",         "#8A2D3F" },

            { "Mono",          "Consolas" }
        };

        private static readonly Dictionary<string, string> BiscuitTokens = new Dictionary<string, string>
        {
            // Built on the bisque / burlywood / tan family from colors.txt
            // (main_background_light #FFE4C4, background_material #DEB887, mtrl_btn_transparent_bg #D2B48C,
            //  accent_color #53627C), with ink from the same file (#202020 / #323232).
            { "Bg",            "#DEB887" }, // window: burlywood
            { "PreviewBg",     "#C9A575" }, // subdued preview-window surround
            { "PreviewSurface","#E9CFAD" }, // subdued preview status surface
            { "PreviewDivider","#9B7849" }, // caption divider in preview/tool windows
            { "Surface",       "#FFE4C4" }, // list and popups: bisque
            { "Raised",        "#EBD0A8" }, // buttons, combo, column headers
            { "RaisedHover",   "#F2DCBB" },
            { "RaisedPressed", "#D2B48C" }, // tan
            { "RowHover",      "#1ACD853F" }, // peru, translucent

            // Lines
            { "Line",          "#C9A674" },
            { "LineStrong",    "#A98456" },

            // Text
            { "Text",          "#202020" },
            { "TextDim",       "#323232" },
            { "TextFaint",     "#4A4A4A" },

            // Slate accent from the file
            { "Accent",        "#53627C" },
            { "AccentHover",   "#465469" },
            { "AccentPressed", "#3A4658" },
            { "AccentInk",     "#FFE4C4" },
            { "AccentTint",    "#2953627C" },

            // Verdict colors: shape_spreadsheet green, red, amber, box_logo blue, shape_image purple
            { "Good",          "#207245" },
            { "Bad",           "#CC0000" },
            { "Warn",          "#8A5A0A" },
            { "Info",          "#195EAE" },
            { "Progress",      "#53627C" }, // Result column progress bar (same as the accent, as before)
            { "Highlight",     "#53627C" }, // drop-zone border and busy ring (blue in every theme; Dark/Light/Biscuit use their accent)
            { "HighlightTint", "#2953627C" }, // drop-zone fill
            { "Error",         "#7A1F33" },

            { "Mono",          "Consolas" }
        };

        private static readonly Dictionary<string, string> GreenYogurtTokens = new Dictionary<string, string>
        {
            // Soft pistachio-yogurt palette: pale sage surfaces with a gentle diagonal gradient,
            // a green gradient on the column headers, deep leaf-green accent and progress bars.
            // Keys ending in GradA/GradB (Bg, Surface, Header) make Theme.Fill() return a gradient;
            // the plain Bg/Surface/Raised values stay as the solid fallback used by XAML snippets.
            { "Bg",            "#CBE3BC" }, // window (solid fallback)
            { "PreviewBg",     "#B3CCA2" }, // subdued preview-window surround
            { "PreviewSurface","#D7E6C8" }, // subdued preview status surface
            { "PreviewDivider","#5E9468" }, // caption divider in preview/tool windows
            { "BgGradA",       "#D8EBC9" }, // window gradient: light yogurt green (top-left)
            { "BgGradB",       "#BEDBAE" }, // ... into a slightly deeper sage (bottom-right)
            { "Surface",       "#EBF5DF" }, // list and popups (solid fallback)
            { "SurfaceGradA",  "#F3F9E9" }, // list gradient: creamy white-green
            { "SurfaceGradB",  "#E0EFD2" }, // ... into a soft pistachio tint
            { "Raised",        "#C3DDB1" }, // buttons, combo
            { "RaisedHover",   "#B4D3A0" },
            { "RaisedPressed", "#A5C78F" },
            { "RowHover",      "#202F7059" },

            // Column headers: green gradient with dark text
            { "HeaderGradA",   "#A6D092" },
            { "HeaderGradB",   "#78B069" },
            { "HeaderText",    "#10281A" },

            // Lines
            { "Line",          "#9DBF8B" },
            { "LineStrong",    "#5E9468" }, // control borders, scrollbar thumb

            // Text
            { "Text",          "#13261A" },
            { "TextDim",       "#33503C" },
            { "TextFaint",     "#46604D" },

            // Leaf-green accent (slightly teal so it stays distinct from the CDDA "Good" green)
            { "Accent",        "#2F7059" },
            { "AccentHover",   "#285F4B" },
            { "AccentPressed", "#204D3C" },
            { "AccentInk",     "#F2F8F3" },
            { "AccentTint",    "#292F7059" },

            // Verdict colors, tuned for pale green surfaces
            { "Good",          "#17621F" },
            { "Bad",           "#C0252D" },
            { "Warn",          "#9A6A00" },
            { "Info",          "#1F6CAA" },
            { "Progress",      "#2E6B45" }, // Result column progress bar: dark green on a light track
            { "Frame",         "#2E6B45" }, // window border (Windows 11), same green as the progress fill
            { "Highlight",     "#2E6B45" }, // drop-zone border and busy ring: green, like the progress bar
            { "HighlightTint", "#292E6B45" }, // drop-zone fill
            { "Error",         "#8A2D3F" },

            { "Mono",          "Consolas" }
        };

        private static readonly Dictionary<string, string> LemonEmeraldTokens = new Dictionary<string, string>
        {
            // Natural palette: clean light lemon melting into pistachio, with emerald as a full accent.
            // Keys ending in GradA/GradB (Bg, Surface, Header) make Theme.Fill() return a diagonal gradient;
            // the plain Bg/Surface/Raised values stay as the solid fallback used by XAML snippets.
            { "Bg",            "#DDEDA6" }, // window (solid fallback)
            { "PreviewBg",     "#C6D58F" }, // subdued preview-window surround
            { "PreviewSurface","#DFE8B9" }, // subdued preview status surface
            { "PreviewDivider","#4E9F68" }, // caption divider in preview/tool windows
            { "BgGradA",       "#F7F4B4" }, // window gradient: clean light lemon (top-left)
            { "BgGradB",       "#B9E29B" }, // ... into pistachio (bottom-right)
            { "Surface",       "#F3F7D2" }, // list and popups (solid fallback)
            { "SurfaceGradA",  "#FCFBDF" }, // list gradient: pale lemon cream
            { "SurfaceGradB",  "#E6F3C3" }, // ... into a light pistachio tint
            { "Raised",        "#CFE8A2" }, // buttons, combo
            { "RaisedHover",   "#BFDD8D" },
            { "RaisedPressed", "#AED47B" },
            { "RowHover",      "#26048A5A" },

            // Column headers: saturated green gradient
            { "HeaderGradA",   "#8FD065" },
            { "HeaderGradB",   "#56A946" },
            { "HeaderText",    "#0B2616" },

            // Lines: more saturated greens
            { "Line",          "#9CC873" },
            { "LineStrong",    "#4E9F68" }, // control borders, scrollbar thumb

            // Text: dark emerald-tinted neutrals
            { "Text",          "#0E2A1C" },
            { "TextDim",       "#24503A" },
            { "TextFaint",     "#3D6650" },

            // Emerald accent
            { "Accent",        "#048A5A" },
            { "AccentHover",   "#037651" },
            { "AccentPressed", "#025F42" },
            { "AccentInk",     "#F7FFE9" },
            { "AccentTint",    "#33048A5A" },

            // Verdict colors: CDDA dark green, MPEG red
            { "Good",          "#14663A" },
            { "Bad",           "#C4222B" },
            { "Warn",          "#9A5A00" },
            { "Info",          "#1B66AB" },
            { "Progress",      "#2E8F52" }, // Result column progress bar: natural leaf green
            { "Frame",         "#2E8F52" }, // window border (Windows 11), same green as the progress fill
            { "Highlight",     "#2E8F52" }, // drop-zone border and busy ring: green, like the progress bar
            { "HighlightTint", "#292E8F52" }, // drop-zone fill
            { "Error",         "#8A2D3F" },

            { "Mono",          "Consolas" }
        };

        // Theme registry: display name (also the value stored in AWLauncher.ini) -> palette.
        private static readonly Dictionary<string, Dictionary<string, string>> Palettes =
            new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase)
            {
                { "Dark",         DarkTokens },
                { "Light",        LightTokens },
                { "Biscuit",      BiscuitTokens },
                { "Green Yogurt", GreenYogurtTokens },
                { "Lemon Emerald", LemonEmeraldTokens }
            };

        public static readonly string[] Names = { "Dark", "Light", "Biscuit", "Green Yogurt", "Lemon Emerald" };

        // Maps any input (ini value, combo item) to a canonical theme name; unknown values fall back to Dark.
        public static string Normalize(string themeName)
        {
            string wanted = (themeName ?? "").Trim();
            // Old name of "Lemon Emerald": keeps the choice saved in an existing AWLauncher.ini.
            if (string.Equals(wanted, "Lemon/emerald", StringComparison.OrdinalIgnoreCase))
                return "Lemon Emerald";
            foreach (string name in Names)
                if (string.Equals(name, wanted, StringComparison.OrdinalIgnoreCase))
                    return name;
            return "Dark";
        }

        private static readonly Dictionary<string, string> Tokens =
            new Dictionary<string, string>(DarkTokens);

        private static readonly Dictionary<string, SolidColorBrush> Cache =
            new Dictionary<string, SolidColorBrush>();

        public static void SetTheme(string themeName)
        {
            Dictionary<string, string> source = Palettes[Normalize(themeName)];

            lock (Cache)
            {
                Tokens.Clear();
                foreach (var token in source)
                    Tokens[token.Key] = token.Value;
                Cache.Clear();
                FillCache.Clear();
            }
        }

        public static SolidColorBrush Brush(string token)
        {
            lock (Cache)
            {
                SolidColorBrush b;
                if (!Cache.TryGetValue(token, out b))
                {
                    b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(Tokens[token]));
                    b.Freeze();
                    Cache[token] = b;
                }
                return b;
            }
        }

        private static readonly Dictionary<string, System.Windows.Media.Brush> FillCache = new Dictionary<string, System.Windows.Media.Brush>();

        // Brush for a surface: a diagonal gradient when the palette defines <token>GradA / <token>GradB,
        // otherwise the plain solid token (or the fallback token when the palette lacks <token> altogether).
        public static System.Windows.Media.Brush Fill(string token, string fallback = null)
        {
            lock (Cache)
            {
                if (Tokens.ContainsKey(token + "GradA") && Tokens.ContainsKey(token + "GradB"))
                {
                    System.Windows.Media.Brush cached;
                    if (FillCache.TryGetValue(token, out cached)) return cached;
                    var g = new LinearGradientBrush(
                        (Color)ColorConverter.ConvertFromString(Tokens[token + "GradA"]),
                        (Color)ColorConverter.ConvertFromString(Tokens[token + "GradB"]),
                        new Point(0, 0), new Point(1, 1));
                    g.Freeze();
                    FillCache[token] = g;
                    return g;
                }
            }
            return Brush(Tokens.ContainsKey(token) ? token : (fallback ?? token));
        }

        // Solid brush for token, or the fallback token when this palette does not define it.
        public static SolidColorBrush BrushOr(string token, string fallback)
        {
            bool has;
            lock (Cache) { has = Tokens.ContainsKey(token); }
            return Brush(has ? token : fallback);
        }

        // Colour of a token if this palette defines it (used for the optional window border colour).
        public static bool TryGetColor(string token, out Color color)
        {
            string hex;
            lock (Cache)
            {
                if (!Tokens.TryGetValue(token, out hex)) { color = default(Color); return false; }
            }
            color = (Color)ColorConverter.ConvertFromString(hex);
            return true;
        }

        // Expands $Token$ placeholders inside a XAML string.
        public static string Xaml(string xaml)
        {
            foreach (var kv in Tokens)
                xaml = xaml.Replace("$" + kv.Key + "$", kv.Value);
            return xaml;
        }

        // Slim themed scrollbar (vertical and horizontal) shared by the launcher
        // list and both preview windows: track = Surface, thumb = LineStrong,
        // hover = TextFaint, drag = TextDim.
        // WPF's Track already keeps the thumb above a system minimum, but a small one (half of the
        // system scrollbar button size). With very long lists that is a tiny, hard-to-grab thumb.
        // Track takes its minimum thumb length as half of VerticalScrollBarButtonHeightKey /
        // HorizontalScrollBarButtonWidthKey, which may be overridden in Track.Resources (Thumb.MinHeight
        // is not used for this), so those values are 2 x the wanted minimum, in device-independent units.
        private const int ScrollThumbMinLength = 28;

        public static Style ScrollBarStyle(double thickness)
        {
            const string template = @"
                <ControlTemplate TargetType='ScrollBar' xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                                  xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'
                                  xmlns:sys='clr-namespace:System;assembly=mscorlib'>
                    <Grid Background='$Surface$'>
                        <Track x:Name='PART_Track' IsDirectionReversed='@REVERSED@'>
                            <Track.Resources>
                                <sys:Double x:Key='{x:Static SystemParameters.VerticalScrollBarButtonHeightKey}'>@THUMB_MIN2@</sys:Double>
                                <sys:Double x:Key='{x:Static SystemParameters.HorizontalScrollBarButtonWidthKey}'>@THUMB_MIN2@</sys:Double>
                            </Track.Resources>
                            <Track.DecreaseRepeatButton>
                                <RepeatButton Command='ScrollBar.@PAGE_DEC@' Opacity='0'/>
                            </Track.DecreaseRepeatButton>
                            <Track.IncreaseRepeatButton>
                                <RepeatButton Command='ScrollBar.@PAGE_INC@' Opacity='0'/>
                            </Track.IncreaseRepeatButton>
                            <Track.Thumb>
                                <Thumb>
                                    <Thumb.Template>
                                        <ControlTemplate TargetType='Thumb'>
                                            <Border x:Name='ThumbBorder' Background='$LineStrong$' CornerRadius='3'
                                                    Margin='@MARGIN@' SnapsToDevicePixels='True'/>
                                            <ControlTemplate.Triggers>
                                                <Trigger Property='IsMouseOver' Value='True'>
                                                    <Setter TargetName='ThumbBorder' Property='Background' Value='$TextFaint$'/>
                                                </Trigger>
                                                <Trigger Property='IsDragging' Value='True'>
                                                    <Setter TargetName='ThumbBorder' Property='Background' Value='$TextDim$'/>
                                                </Trigger>
                                            </ControlTemplate.Triggers>
                                        </ControlTemplate>
                                    </Thumb.Template>
                                </Thumb>
                            </Track.Thumb>
                        </Track>
                    </Grid>
                </ControlTemplate>";
            var vertical = (ControlTemplate)XamlReader.Parse(Xaml(template
                .Replace("@REVERSED@", "True").Replace("@PAGE_DEC@", "PageUpCommand")
                .Replace("@PAGE_INC@", "PageDownCommand").Replace("@MARGIN@", "1,0,1,0")
                .Replace("@THUMB_MIN2@", (ScrollThumbMinLength * 2).ToString(CultureInfo.InvariantCulture))));
            var horizontal = (ControlTemplate)XamlReader.Parse(Xaml(template
                .Replace("@REVERSED@", "False").Replace("@PAGE_DEC@", "PageLeftCommand")
                .Replace("@PAGE_INC@", "PageRightCommand").Replace("@MARGIN@", "0,1,0,1")
                .Replace("@THUMB_MIN2@", (ScrollThumbMinLength * 2).ToString(CultureInfo.InvariantCulture))));

            var style = new Style(typeof(ScrollBar));
            style.Setters.Add(new Setter(FrameworkElement.WidthProperty, thickness));
            style.Setters.Add(new Setter(Control.TemplateProperty, vertical));
            var horizontalTrigger = new Trigger { Property = ScrollBar.OrientationProperty, Value = Orientation.Horizontal };
            horizontalTrigger.Setters.Add(new Setter(FrameworkElement.WidthProperty, double.NaN));
            horizontalTrigger.Setters.Add(new Setter(FrameworkElement.HeightProperty, thickness));
            horizontalTrigger.Setters.Add(new Setter(Control.TemplateProperty, horizontal));
            style.Triggers.Add(horizontalTrigger);
            return style;
        }

        // Themes every ScrollBar below owner and the light-grey square the stock
        // ScrollViewer draws where the two bars meet.
        public static void ApplyScrollBars(FrameworkElement owner, double thickness = 10)
        {
            owner.Resources[typeof(ScrollBar)] = ScrollBarStyle(thickness);
            owner.Resources[SystemColors.ControlBrushKey] = Brush("Surface");
        }
    }

// Shared launcher implementation: TrackViewModel
public class TrackViewModel : INotifyPropertyChanged
    {
        public int Index { get; }
        public string FileName { get; }
        // Full path when the launcher could work out which folder the track came from (double-click opens it).
        public string FullPath { get; set; }

        private int _progress;
        public int Progress
        {
            get => _progress;
            set
            {
                if (_progress == value) return;
                _progress = value;
                OnPropertyChanged(nameof(Progress));
            }
        }

        private string _result = ""; // empty until the verdict arrives; the progress bar in the same cell shows activity
        public string Result
        {
            get => _result;
            set
            {
                if (_result == value) return;
                _result = value;
                OnPropertyChanged(nameof(Result));
                OnPropertyChanged(nameof(ResultBrush));
            }
        }

        // Pre-padded "{conf}% {label}" text, right-justified in a monospace font.
        private string _resultDisplayText = "";
        public string ResultDisplayText
        {
            get => _resultDisplayText;
            set
            {
                if (_resultDisplayText == value) return;
                _resultDisplayText = value;
                OnPropertyChanged(nameof(ResultDisplayText));
            }
        }

        private bool _hasTrackWarning;
        public bool HasTrackWarning
        {
            get => _hasTrackWarning;
            set
            {
                if (_hasTrackWarning == value) return;
                _hasTrackWarning = value;
                OnPropertyChanged(nameof(HasTrackWarning));
            }
        }

        private string _trackWarningToolTip = "";
        public string TrackWarningToolTip
        {
            get => _trackWarningToolTip;
            set
            {
                if (_trackWarningToolTip == value) return;
                _trackWarningToolTip = value;
                OnPropertyChanged(nameof(TrackWarningToolTip));
            }
        }

        private bool _isWaitingForStart;
        public bool IsWaitingForStart
        {
            get => _isWaitingForStart;
            set
            {
                if (_isWaitingForStart == value) return;
                _isWaitingForStart = value;
                OnPropertyChanged(nameof(IsWaitingForStart));
                OnPropertyChanged(nameof(IsQueuedBlinking));
            }
        }

        // True from the moment the analysis starts until it ends or is stopped (not while the list just waits for Start analysis).
        private bool _runActive;
        public bool RunActive
        {
            get => _runActive;
            set
            {
                if (_runActive == value) return;
                _runActive = value;
                OnPropertyChanged(nameof(RunActive));
                OnPropertyChanged(nameof(IsQueuedBlinking));
            }
        }

        // "Queued" blinks while the analysis is running and this track has not got its progress bar yet.
        public bool IsQueuedBlinking => _isWaitingForStart && _runActive;

        private bool _isDone;
        public bool IsDone
        {
            get => _isDone;
            set
            {
                if (_isDone == value) return;
                _isDone = value;
                OnPropertyChanged(nameof(IsDone));
                OnPropertyChanged(nameof(ResultBrush));
            }
        }

        public Brush ResultBrush
        {
            get
            {
                if (!IsDone) return Theme.Brush("TextFaint");
                string r = (Result ?? "").ToUpperInvariant();
                if (r.StartsWith("CDDA"))
                    return Theme.Brush("Good");
                if (r.StartsWith("MPEG"))
                    return Theme.Brush("Bad");
                if (r.StartsWith("UNKNOWN"))
                    return Theme.Brush("Warn");
                // Spectro-only: no verdict, so a neutral informational color.
                if (r.StartsWith("SPECTRUM"))
                    return Theme.Brush("Info");
                return Theme.Brush("Error");
            }
        }

        public TrackViewModel(int index, string fileName)
        {
            Index = index;
            FileName = fileName;
        }

        public event PropertyChangedEventHandler PropertyChanged;
        private void OnPropertyChanged(string name) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

// Shared launcher implementation: ReportEntry
public class ReportEntry : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;

        private string _folder = "", _location = "", _status = "", _reportPath;
        private Brush _statusBrush;
        private bool _isReady;

        public string Folder { get { return _folder; } set { Set(ref _folder, value, "Folder"); } }
        public string Location { get { return _location; } set { Set(ref _location, value, "Location"); } }
        public string Status { get { return _status; } set { Set(ref _status, value, "Status"); } }
        public Brush StatusBrush { get { return _statusBrush; } set { Set(ref _statusBrush, value, "StatusBrush"); } }
        public bool IsReady { get { return _isReady; } set { Set(ref _isReady, value, "IsReady"); } }
        public string ReportPath { get { return _reportPath; } set { Set(ref _reportPath, value, "ReportPath"); } }

        private void Set<T>(ref T field, T value, string name)
        {
            if (EqualityComparer<T>.Default.Equals(field, value)) return;
            field = value;
            var handler = PropertyChanged;
            if (handler != null) handler(this, new PropertyChangedEventArgs(name));
        }
    }

// Shared launcher implementation: TooltipPolicy
// One switch for every hover hint in every launcher window (main, settings, previews, dialogs).
// ToolTipOpening is raised before a hint is shown; marking it handled keeps the hint closed.
internal static class TooltipPolicy
    {
        private static bool registered;
        public static volatile bool Enabled = true;

        public static void EnsureRegistered()
        {
            if (registered) return;
            registered = true;
            var handler = new System.Windows.Controls.ToolTipEventHandler((s, e) =>
            {
                if (!Enabled) e.Handled = true;
            });
            System.Windows.EventManager.RegisterClassHandler(typeof(System.Windows.FrameworkElement),
                System.Windows.Controls.ToolTipService.ToolTipOpeningEvent, handler);
            System.Windows.EventManager.RegisterClassHandler(typeof(System.Windows.FrameworkContentElement),
                System.Windows.Controls.ToolTipService.ToolTipOpeningEvent, handler);
        }
    }

// Shared launcher implementation: PreviewZoom
internal static class PreviewZoom
    {
        public const double Min = 0.10;
        public const double Max = 4.0;
        public const double Epsilon = 0.0001;
        public const double Step = 1.15;
        // A Fit this close above 100% is shown at exactly 100%: enlarging a raster
        // picture by a fraction of a percent only resamples and softens its pixels.
        public const double FitNativeSnapLimit = 1.02;

        public static double Clamp(double zoom)
        {
            return Math.Max(Min, Math.Min(Max, zoom));
        }

        // Fit fills the viewport: it enlarges or shrinks, never beyond Min..Max,
        // and stays at 100% when that is within FitNativeSnapLimit.
        // The 1-DIP inset keeps fractional layout edges from raising scrollbars.
        public static double FitFactor(double viewportWidth, double viewportHeight,
                                       double contentWidth, double contentHeight)
        {
            double availableWidth = Math.Max(1.0, viewportWidth - 1.0);
            double availableHeight = Math.Max(1.0, viewportHeight - 1.0);
            double factor = Math.Min(availableWidth / contentWidth, availableHeight / contentHeight);
            if (double.IsNaN(factor) || double.IsInfinity(factor) || factor <= 0) return 1.0;
            if (factor >= 1.0 && factor <= FitNativeSnapLimit) return 1.0;
            return Clamp(factor);
        }

        public static bool CanZoomIn(double zoom)
        {
            return zoom < Max - Epsilon;
        }

        public static double NextZoomIn(double zoom, double multiplier)
        {
            return Math.Min(Max, zoom * multiplier);
        }

        // Minus is unavailable in Fit and at/below min(100%, Fit).
        public static bool CanZoomOut(bool fitMode, double zoom, double fitZoom)
        {
            return !fitMode && zoom > Math.Min(1.0, fitZoom) + Epsilon;
        }

        // Manual zoom-out is clamped at 100%. When Fit is below 100%, one more
        // step from 100% returns to Fit (toFit = true). When Fit is above 100%,
        // zoom-out stops at 100%. No values between Fit and 100% are ever produced.
        public static bool NextZoomOut(bool fitMode, double zoom, double fitZoom, double multiplier,
                                       out bool toFit, out double target)
        {
            toFit = false;
            target = zoom;
            if (fitMode) return false;
            if (fitZoom < 1.0 - Epsilon && zoom <= 1.0 + Epsilon)
            {
                toFit = true;
                target = fitZoom;
                return true;
            }
            if (zoom <= Math.Min(1.0, fitZoom) + Epsilon) return false;
            target = Math.Max(1.0, zoom * multiplier);
            return true;
        }
    }

// Shared launcher implementation: PreviewWindowToolbar
internal static class PreviewWindowToolbar
    {
        // Zoom readout shown at the right end of the footer line in both preview
        // windows: "Fit 0.76x" while Fit is active, otherwise just "1.5x".
        public static string FormatZoomLabel(string fitText, bool fit, double zoom)
        {
            string scale = (Math.Round(zoom, 2, MidpointRounding.AwayFromZero))
                .ToString("0.##", CultureInfo.InvariantCulture) + "x";
            return fit && !string.IsNullOrEmpty(fitText) ? fitText + " " + scale : scale;
        }

        public static TextBlock CreateZoomLabel(string fontFamily, double fontSize, bool fontBold)
        {
            return new TextBlock
            {
                Text = string.Empty,
                // Fixed minimum width: the status/progress column never resizes
                // while the percentage changes during zooming.
                MinWidth = 104,
                Margin = new Thickness(12, 0, 0, 0),
                TextAlignment = TextAlignment.Right,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = Theme.Brush("TextDim"),
                FontFamily = new FontFamily(fontFamily),
                FontSize = fontSize,
                FontWeight = fontBold ? FontWeights.SemiBold : FontWeights.Normal
            };
        }

        // Footer slot height from the actual text metrics (line height of the font in use plus a small
        // margin), never below the original 20 DIP. It depends only on font family and size, so it stays
        // the same for Ready, the zoom readout and the progress bar.
        public static double FooterSlotHeight(FontFamily family, double fontSize)
        {
            double lineHeight;
            try { lineHeight = family.LineSpacing * fontSize; }
            catch { lineHeight = 1.4 * fontSize; }
            return Math.Max(20.0, Math.Ceiling(lineHeight) + 2.0);
        }

        // Re-applies the footer height after the font family or size changed (status lives inside the slot).
        public static void UpdateFooterSlotHeight(TextBlock status)
        {
            var slot = status == null ? null : status.Parent as Grid;
            if (slot != null)
                slot.Height = FooterSlotHeight(status.FontFamily, status.FontSize);
        }

        // The footer keeps a single fixed-height slot. Status and zoom readout
        // share the completed-state line. While work is active, the progress bar
        // spans both columns and the caller hides the zoom readout, so the bar
        // uses the full available footer width without changing its height.
        public static Grid CreateFooterSlot(UIElement status, UIElement progress, UIElement zoomLabel)
        {
            var slot = new Grid { Height = 20 };
            var statusText = status as TextBlock;
            if (statusText != null)
                slot.Height = FooterSlotHeight(statusText.FontFamily, statusText.FontSize);
            slot.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            slot.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(status, 0);
            Grid.SetColumn(progress, 0);
            Grid.SetColumnSpan(progress, 2);
            Grid.SetColumn(zoomLabel, 1);
            slot.Children.Add(status);
            slot.Children.Add(progress);
            slot.Children.Add(zoomLabel);
            return slot;
        }

        // Smallest window width that shows the whole toolbar (long translations, large fonts).
        public static double RequiredWindowWidth(FrameworkElement toolbar, double currentMinWidth)
        {
            toolbar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double needed = Math.Ceiling(toolbar.DesiredSize.Width) + 24;
            return Math.Min(Math.Max(currentMinWidth, needed), SystemParameters.WorkArea.Width);
        }

        public static void ApplyButtonTheme(Button button)
        {
            if (button == null) return;
            var template = (ControlTemplate)XamlReader.Parse(Theme.Xaml(@"
                <ControlTemplate TargetType='Button'
                                 xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                                 xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
                    <Border x:Name='ButtonBorder' Background='{TemplateBinding Background}'
                            BorderBrush='{TemplateBinding BorderBrush}'
                            BorderThickness='{TemplateBinding BorderThickness}'
                            CornerRadius='3' SnapsToDevicePixels='True'>
                        <ContentPresenter ContentSource='Content' RecognizesAccessKey='True'
                                          HorizontalAlignment='Center' VerticalAlignment='Center'
                                          Margin='{TemplateBinding Padding}'/>
                    </Border>
                    <ControlTemplate.Triggers>
                        <Trigger Property='IsMouseOver' Value='True'>
                            <Setter TargetName='ButtonBorder' Property='Background' Value='$RaisedHover$'/>
                        </Trigger>
                        <Trigger Property='IsPressed' Value='True'>
                            <Setter TargetName='ButtonBorder' Property='Background' Value='$RaisedPressed$'/>
                        </Trigger>

                        <Trigger Property='IsEnabled' Value='False'>
                            <Setter TargetName='ButtonBorder' Property='Opacity' Value='0.42'/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>"));
            button.Background = Theme.Fill("Raised");
            button.Foreground = Theme.Brush("Text");
            button.BorderBrush = Theme.Brush("LineStrong");
            button.BorderThickness = new Thickness(1);
            button.Template = template;
        }

        public static Button CreateButton(string label, string tooltip, double minWidth,
                                          string fontFamily, double fontSize, bool fontBold)
        {
            var template = (ControlTemplate)XamlReader.Parse(Theme.Xaml(@"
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
                            <Setter TargetName='ButtonBorder' Property='Background' Value='$RaisedHover$'/>
                        </Trigger>
                        <Trigger Property='IsPressed' Value='True'>
                            <Setter TargetName='ButtonBorder' Property='Background' Value='$RaisedPressed$'/>
                        </Trigger>

                        <Trigger Property='IsEnabled' Value='False'>
                            <Setter TargetName='ButtonBorder' Property='Opacity' Value='0.42'/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>"));

            var style = new Style(typeof(Button));
            style.Setters.Add(new Setter(Control.BackgroundProperty, Theme.Fill("Raised")));
            style.Setters.Add(new Setter(Control.ForegroundProperty, Theme.Brush("Text")));
            style.Setters.Add(new Setter(Control.BorderBrushProperty, Theme.Brush("LineStrong")));
            style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
            style.Setters.Add(new Setter(Control.TemplateProperty, template));

            return new Button
            {
                Content = label,
                MinWidth = minWidth,
                Height = Math.Max(32.0, Math.Ceiling(fontSize * 1.75)),
                Padding = new Thickness(9, 0, 9, 0),
                Margin = new Thickness(0, 0, 6, 0),
                FontFamily = new FontFamily(fontFamily),
                FontSize = fontSize,
                FontWeight = fontBold ? FontWeights.SemiBold : FontWeights.Normal,
                ToolTip = string.IsNullOrWhiteSpace(tooltip) ? null : tooltip,
                Style = style,
                Cursor = Cursors.Hand,
                VerticalAlignment = VerticalAlignment.Center
            };
        }
    }

// Shared launcher implementation: PngEncodingBackend
internal static class PngEncodingBackend
    {
        internal static bool TryEncode(string exePath, byte[] bgraPixels, int width,
            int height, string destination, bool optimizePng, string tempDirectoryOverride,
            out string error)
        {
            error = null;
            try
            {
                if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
                {
                    error = "AW.exe was not found.";
                    return false;
                }

                var psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = "--encode-png " + width.ToString(CultureInfo.InvariantCulture)
                        + " " + height.ToString(CultureInfo.InvariantCulture)
                        + " \"" + destination + "\""
                        + (optimizePng ? " --optimize-png" : ""),
                    WorkingDirectory = Path.GetDirectoryName(exePath),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardErrorEncoding = Encoding.UTF8
                };
                MainWindow.ApplyTempDirectoryEnvironment(psi, tempDirectoryOverride);

                // An idle helper (AwWarmPool) already has Python/NumPy/Pillow loaded; with none ready
                // this is the same cold start as before.
                Process started;
                if (!AwWarmPool.TryStartSession(AwWarmKind.Light, exePath, tempDirectoryOverride, psi.Arguments, out started))
                    started = Process.Start(psi);
                using (var process = started)
                {
                    if (process == null)
                    {
                        error = "Process.Start returned null.";
                        return false;
                    }

                    // Drain both pipes so the child can never block on a full buffer.
                    Task<string> stderrTask = process.StandardError.ReadToEndAsync();
                    Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
                    try
                    {
                        using (Stream stdin = process.StandardInput.BaseStream)
                            stdin.Write(bgraPixels, 0, bgraPixels.Length);
                    }
                    catch (IOException)
                    {
                        // The child exited early; its exit code and stderr explain why.
                    }

                    if (!process.WaitForExit(120000))
                    {
                        try { process.Kill(); } catch { }
                        error = "PNG encoder timed out.";
                        return false;
                    }
                    process.WaitForExit(); // flush the async readers
                    string stderr = stderrTask.Result;
                    stdoutTask.GetAwaiter().GetResult();
                    if (process.ExitCode != 0)
                    {
                        error = string.IsNullOrWhiteSpace(stderr)
                            ? "PNG encoder exited with code " + process.ExitCode + "."
                            : stderr.Trim();
                        return false;
                    }
                    if (!File.Exists(destination))
                    {
                        error = "PNG encoder reported success but wrote no file.";
                        return false;
                    }
                    return true;
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }
    }

// Shared launcher implementation: PreviewAudioDropTarget
internal sealed class PreviewAudioDropTarget
    {
        private readonly Grid _root;
        private readonly Border _overlay;
        private readonly Border _emptyHint;
        private readonly TextBlock _emptyHintText;
        private readonly TextBlock _overlayHintText;
        private string _fontFamily;
        private double _launcherFontSize;
        private bool _fontBold;
        public event Action<string[]> FilesDropped;

        public PreviewAudioDropTarget(Window owner, Grid root, int contentRow,
                                      string hintText, string fontFamily,
                                      double fontSize, bool fontBold)
        {
            _root = root;
            _fontFamily = fontFamily ?? "Segoe UI";
            _launcherFontSize = fontSize;
            _fontBold = fontBold;
            _emptyHintText = new TextBlock
            {
                Text = hintText ?? "Drag and drop audio files or folders here",
                Foreground = Theme.Brush("TextDim"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                IsHitTestVisible = false,
                Opacity = 0.78
            };
            ApplyFontSettings(_fontFamily, _launcherFontSize, _fontBold);
            _emptyHint = new Border
            {
                Margin = new Thickness(16),
                Padding = new Thickness(20),
                Background = Brushes.Transparent,
                Visibility = Visibility.Visible,
                IsHitTestVisible = false,
                Child = _emptyHintText
            };
            Grid.SetRow(_emptyHint, contentRow);
            root.Children.Add(_emptyHint);

            _overlayHintText = new TextBlock
            {
                Text = hintText ?? "Drag and drop audio files or folders here",
                Foreground = Theme.Brush("TextDim"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                IsHitTestVisible = false
            };
            ApplyFontSettings(_fontFamily, _launcherFontSize, _fontBold);
            _overlay = new Border
            {
                Margin = new Thickness(8),
                Padding = new Thickness(20),
                Background = Theme.Brush("HighlightTint"),
                BorderBrush = Theme.Brush("Highlight"),
                BorderThickness = new Thickness(2),
                CornerRadius = new CornerRadius(5),
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false,
                Child = _overlayHintText
            };
            Grid.SetRow(_overlay, contentRow);
            root.Children.Add(_overlay);

            owner.AllowDrop = true;
            root.AllowDrop = true;
            root.DragEnter += Root_DragEnter;
            root.DragOver += Root_DragOver;
            root.DragLeave += Root_DragLeave;
            root.Drop += Root_Drop;
            owner.Closed += Owner_Closed;
        }

        public void ApplyTheme()
        {
            if (_emptyHintText != null) _emptyHintText.Foreground = Theme.Brush("TextDim");
            if (_overlayHintText != null) _overlayHintText.Foreground = Theme.Brush("TextDim");
            if (_overlay != null)
            {
                _overlay.Background = Theme.Brush("HighlightTint");
                _overlay.BorderBrush = Theme.Brush("Highlight");
            }
        }

        public void ApplyFontSettings(string fontFamily, double launcherFontSize, bool fontBold)
        {
            _fontFamily = string.IsNullOrWhiteSpace(fontFamily) ? "Segoe UI" : fontFamily;
            _launcherFontSize = double.IsNaN(launcherFontSize) || double.IsInfinity(launcherFontSize)
                ? 13.0 : launcherFontSize;
            _fontBold = fontBold;

            // Match MainWindow.dropHint exactly: ScaledFontSize(18), with the
            // same family and optional semi-bold weight inherited from the window.
            double hintFontSize = 18.0 * _launcherFontSize / 13.0;
            FontWeight weight = _fontBold ? FontWeights.SemiBold : FontWeights.Normal;
            foreach (TextBlock block in new[] { _emptyHintText, _overlayHintText })
            {
                if (block == null) continue;
                block.FontFamily = new FontFamily(_fontFamily);
                block.FontSize = hintFontSize;
                block.FontWeight = weight;
            }
        }

        public void SetEmptyStateVisible(bool visible)
        {
            if (_emptyHint != null)
                _emptyHint.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }

        private static bool HasFileDrop(DragEventArgs e)
        {
            return e != null && e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop);
        }

        private void Root_DragEnter(object sender, DragEventArgs e)
        {
            bool accepted = HasFileDrop(e);
            e.Effects = accepted ? DragDropEffects.Copy : DragDropEffects.None;
            _overlay.Visibility = accepted ? Visibility.Visible : Visibility.Collapsed;
            e.Handled = true;
        }

        private void Root_DragOver(object sender, DragEventArgs e)
        {
            bool accepted = HasFileDrop(e);
            e.Effects = accepted ? DragDropEffects.Copy : DragDropEffects.None;
            _overlay.Visibility = accepted ? Visibility.Visible : Visibility.Collapsed;
            e.Handled = true;
        }

        private void Root_DragLeave(object sender, DragEventArgs e)
        {
            _overlay.Visibility = Visibility.Collapsed;
        }

        private void Root_Drop(object sender, DragEventArgs e)
        {
            _overlay.Visibility = Visibility.Collapsed;
            if (HasFileDrop(e))
            {
                string[] paths = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (paths != null && paths.Length > 0)
                    FilesDropped?.Invoke(paths);
            }
            e.Handled = true;
        }

        private void Owner_Closed(object sender, EventArgs e)
        {
            _root.DragEnter -= Root_DragEnter;
            _root.DragOver -= Root_DragOver;
            _root.DragLeave -= Root_DragLeave;
            _root.Drop -= Root_Drop;
        }
    }

// Shared launcher implementation: PreviewWindowChrome
internal sealed class PreviewWindowChrome
    {
        private readonly Window _window;
        private readonly string _fullScreenText;
        private readonly string _exitFullScreenText;
        private readonly ContextMenu _menu;
        private readonly MenuItem _toggleItem;
        private bool _isFullScreen;
        public bool IsFullScreen { get { return _isFullScreen; } }
        private NativeRect _savedRect;
        private NativePlacement _savedPlacement;
        private bool _wasMaximized;

        // Frame-preserving full screen: styles stay, WM_NCCALCSIZE gives the client the whole window.
        private bool _nativeClientActive;
        private Action _restoreFrame;
        private System.Windows.Interop.HwndSource _nativeSource;
        private static readonly bool LogFullScreen =
            Environment.GetEnvironmentVariable("AW_FULLSCREEN_LOG") == "1";

        public void EnableNativeClientFullScreen(Action restoreFrame)
        {
            _restoreFrame = restoreFrame;
        }

        private PreviewWindowChrome(Window window, string fullScreenText, string exitFullScreenText,
                                    string fontFamily, double fontSize, bool fontBold)
        {
            _window = window;
            _fullScreenText = fullScreenText ?? "Full screen";
            _exitFullScreenText = exitFullScreenText ?? "Exit full screen";

            _menu = new ContextMenu
            {
                Background = Theme.Brush("Surface"),
                Foreground = Theme.Brush("Text"),
                BorderBrush = Theme.Brush("LineStrong"),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(3),
                FontFamily = new FontFamily(fontFamily ?? "Segoe UI"),
                FontSize = fontSize,
                FontWeight = fontBold ? FontWeights.SemiBold : FontWeights.Normal,
                HasDropShadow = true,
                StaysOpen = false
            };
            _menu.Template = (ControlTemplate)XamlReader.Parse(Theme.Xaml(@"
                <ControlTemplate TargetType='ContextMenu'
                                 xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'>
                    <Border Background='{TemplateBinding Background}'
                            BorderBrush='{TemplateBinding BorderBrush}'
                            BorderThickness='{TemplateBinding BorderThickness}'
                            CornerRadius='4' Padding='{TemplateBinding Padding}'
                            SnapsToDevicePixels='True'>
                        <ItemsPresenter KeyboardNavigation.DirectionalNavigation='Cycle'/>
                    </Border>
                </ControlTemplate>"));

            var itemStyle = (Style)XamlReader.Parse(Theme.Xaml(@"
                <Style TargetType='MenuItem'
                       xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                       xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
                    <Setter Property='Foreground' Value='$Text$'/>
                    <Setter Property='Background' Value='Transparent'/>
                    <Setter Property='Padding' Value='10,7,12,7'/>
                    <Setter Property='Template'>
                        <Setter.Value>
                            <ControlTemplate TargetType='MenuItem'>
                                <Border x:Name='ItemBorder' Background='{TemplateBinding Background}'
                                        CornerRadius='3' Padding='{TemplateBinding Padding}'>
                                    <Grid>
                                        <Grid.ColumnDefinitions>
                                            <ColumnDefinition Width='*'/>
                                            <ColumnDefinition Width='Auto'/>
                                        </Grid.ColumnDefinitions>
                                        <ContentPresenter Grid.Column='0' ContentSource='Header'
                                                          RecognizesAccessKey='True' VerticalAlignment='Center'/>
                                        <TextBlock Grid.Column='1' Text='{TemplateBinding InputGestureText}'
                                                   Foreground='$TextFaint$' FontSize='11'
                                                   Margin='24,0,0,0' VerticalAlignment='Center'/>
                                    </Grid>
                                </Border>
                                <ControlTemplate.Triggers>
                                    <Trigger Property='IsHighlighted' Value='True'>
                                        <Setter TargetName='ItemBorder' Property='Background' Value='$RaisedHover$'/>
                                    </Trigger>
                                    <Trigger Property='IsEnabled' Value='False'>
                                        <Setter TargetName='ItemBorder' Property='Opacity' Value='0.4'/>
                                    </Trigger>
                                </ControlTemplate.Triggers>
                            </ControlTemplate>
                        </Setter.Value>
                    </Setter>
                </Style>"));

            _toggleItem = new MenuItem
            {
                Header = _fullScreenText,
                InputGestureText = "F",
                Style = itemStyle,
                FontWeight = fontBold ? FontWeights.SemiBold : FontWeights.Normal
            };
            _toggleItem.Click += (s, e) => ToggleFullScreen();
            _menu.Items.Add(_toggleItem);
            _menu.Opened += (s, e) => UpdateMenuLabel();

            _window.PreviewKeyDown += Window_PreviewKeyDown;
            _window.Closing += Window_Closing;
            _window.Closed += Window_Closed;
            AttachContextMenu(_window);
        }

        public static PreviewWindowChrome Attach(Window window, string fullScreenText,
            string exitFullScreenText, string fontFamily, double fontSize, bool fontBold,
            params FrameworkElement[] surfaces)
        {
            var chrome = new PreviewWindowChrome(window, fullScreenText, exitFullScreenText,
                fontFamily, fontSize, fontBold);
            if (surfaces != null)
                foreach (FrameworkElement surface in surfaces) chrome.AttachContextMenu(surface);
            return chrome;
        }

        public void ApplyFontSettings(string fontFamily, double fontSize, bool fontBold)
        {
            _menu.FontFamily = new FontFamily(string.IsNullOrWhiteSpace(fontFamily) ? "Segoe UI" : fontFamily);
            _menu.FontSize = fontSize;
            _menu.FontWeight = fontBold ? FontWeights.SemiBold : FontWeights.Normal;
            _toggleItem.FontWeight = fontBold ? FontWeights.SemiBold : FontWeights.Normal;
        }

        public void AttachContextMenu(FrameworkElement element)
        {
            if (element == null) return;
            ContextMenuService.SetIsEnabled(element, true);
            ContextMenuService.SetContextMenu(element, _menu);
        }

        private void UpdateMenuLabel()
        {
            _toggleItem.Header = _isFullScreen ? _exitFullScreenText : _fullScreenText;
            _toggleItem.InputGestureText = _isFullScreen ? "F / Esc" : "F";
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (Keyboard.Modifiers != ModifierKeys.None) return;
            Key key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (e.IsRepeat)
            {
                // Holding F or Esc must not flip full screen back and forth.
                if (key == Key.F || (key == Key.Escape && _isFullScreen)) e.Handled = true;
                return;
            }
            if (key == Key.F)
            {
                ToggleFullScreen();
                e.Handled = true;
            }
            else if (key == Key.Escape && _isFullScreen)
            {
                ExitFullScreen();
                e.Handled = true;
            }
        }

        private void ToggleFullScreen()
        {
            if (_isFullScreen) ExitFullScreen();
            else if (_hostKeys != null) EnterHostFullScreen();
            else EnterFullScreen();
            UpdateMenuLabel();
        }

        // A separate borderless HWND hosts the existing visual tree. The normal preview
        // HWND is not moved or resized during this transition.
        private KeyEventHandler _hostKeys;
        private Window _host;
        private EventHandler _ownerActivatedHandler;
        private bool _ownerClosing;

        public void UseHostWindow(KeyEventHandler windowKeys)
        {
            _hostKeys = windowKeys;
            _ownerActivatedHandler = (s, e) =>
            {
                Window host = _host;
                if (!_ownerClosing && host != null && host.IsVisible && !host.IsActive)
                    host.Activate();
            };
            _window.Activated += _ownerActivatedHandler;
        }

        // Dialogs must be owned by the window currently showing the visual tree.
        public Window DialogOwner { get { return _host ?? _window; } }

        private void EnterHostFullScreen()
        {
            if (_isFullScreen || !_window.IsVisible) return;

            IntPtr owner = new System.Windows.Interop.WindowInteropHelper(_window).Handle;
            var monitor = new NativeMonitorInfo { Size = Marshal.SizeOf(typeof(NativeMonitorInfo)) };
            if (owner == IntPtr.Zero || IsIconic(owner) ||
                !GetMonitorInfo(MonitorFromWindow(owner, MonitorDefaultToNearest), ref monitor))
                return;

            var host = new Window
            {
                Owner = _window,
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.Manual,
                ShowInTaskbar = false,
                AllowDrop = true
            };

            // The content inherits the preview's theme and typography while hosted.
            foreach (DependencyProperty property in new[]
            {
                Window.TitleProperty, Control.BackgroundProperty, Control.ForegroundProperty,
                Control.FontFamilyProperty, Control.FontSizeProperty, Control.FontWeightProperty,
                FrameworkElement.UseLayoutRoundingProperty, UIElement.SnapsToDevicePixelsProperty
            })
                BindingOperations.SetBinding(host, property,
                    new Binding { Source = _window, Path = new PropertyPath(property) });

            bool placed = false;
            host.SourceInitialized += (s, e) =>
            {
                IntPtr handle = new System.Windows.Interop.WindowInteropHelper(host).Handle;
                var source = System.Windows.Interop.HwndSource.FromHwnd(handle);
                var background = _window.Background as SolidColorBrush;
                if (source != null && source.CompositionTarget != null && background != null)
                    source.CompositionTarget.BackgroundColor = background.Color;

                SetTransitionsDisabled(handle, true);
                SetDwmValue(handle, DwmwaCornerPreference, DwmCornerDoNotRound);
                SetDwmValue(handle, DwmwaBorderColor, DwmColorNone);

                NativeRect r = monitor.Monitor;
                placed = SetWindowPos(handle, IntPtr.Zero, r.Left, r.Top,
                    r.Right - r.Left, r.Bottom - r.Top,
                    SwpNoZOrder | SwpNoActivate | SwpNoOwnerZOrder);
                LogResult(handle, "host", placed);
            };

            new System.Windows.Interop.WindowInteropHelper(host).EnsureHandle();
            if (!placed)
            {
                host.Close();
                return;
            }

            UIElement content = _window.Content as UIElement;
            if (content == null)
            {
                host.Close();
                return;
            }

            host.PreviewKeyDown += Window_PreviewKeyDown;
            host.PreviewKeyDown += _hostKeys;
            host.Closing += Host_Closing;

            try
            {
                _window.Content = null;
                host.Content = content;
                _host = host;
                _isFullScreen = true;
                host.Show();
                host.Activate();
                host.Focus();
                MarkFullScreen(new System.Windows.Interop.WindowInteropHelper(host).Handle, true);
            }
            catch (Exception ex)
            {
                _host = null;
                _isFullScreen = false;
                if (ReferenceEquals(host.Content, content))
                    host.Content = null;
                if (_window.Content == null)
                    _window.Content = content;
                host.Closing -= Host_Closing;
                try { host.Close(); } catch { }
                Log(owner, "host failed: " + ex.GetType().Name);
            }
        }

        private void ExitHostFullScreen()
        {
            if (!_isFullScreen || _host == null) return;

            Window host = _host;
            UIElement content = host.Content as UIElement;
            host.Content = null;
            _window.Content = content;
            _host = null;
            _isFullScreen = false;
            UpdateMenuLabel();

            _window.UpdateLayout();
            _window.Activate();
            // Close the old host after the normal window has completed its layout/render work.
            host.Dispatcher.BeginInvoke(new Action(() => CloseHost(host)),
                System.Windows.Threading.DispatcherPriority.Loaded);
        }

        private void CloseHost(Window host)
        {
            if (host == null) return;
            IntPtr handle = new System.Windows.Interop.WindowInteropHelper(host).Handle;
            if (handle != IntPtr.Zero) MarkFullScreen(handle, false);
            host.Closing -= Host_Closing;
            try { host.Close(); }
            catch (InvalidOperationException) { }
        }

        private void Host_Closing(object sender, CancelEventArgs e)
        {
            // If the owner itself is closing, Window_Closed will dispose the host.
            e.Cancel = true;
            if (!_ownerClosing)
                _window.Dispatcher.BeginInvoke(new Action(_window.Close));
        }

        private void Window_Closing(object sender, CancelEventArgs e)
        {
            _ownerClosing = true;
        }

        // Full screen is one native move of the window. Switching WindowStyle and
        // WindowState instead shows several half-finished windows.
        private void EnterFullScreen()
        {
            if (_isFullScreen || !_window.IsVisible) return;
            IntPtr handle = new System.Windows.Interop.WindowInteropHelper(_window).Handle;
            var monitor = new NativeMonitorInfo { Size = Marshal.SizeOf(typeof(NativeMonitorInfo)) };
            var placement = new NativePlacement { Length = Marshal.SizeOf(typeof(NativePlacement)) };
            NativeRect current;
            if (handle == IntPtr.Zero || IsIconic(handle) || !GetWindowRect(handle, out current) ||
                !GetWindowPlacement(handle, ref placement) ||
                !GetMonitorInfo(MonitorFromWindow(handle, MonitorDefaultToNearest), ref monitor))
                return;
            _nativeSource = System.Windows.Interop.HwndSource.FromHwnd(handle);
            if (_nativeSource == null) return;

            _savedRect = current;
            _savedPlacement = placement;
            _wasMaximized = IsZoomed(handle);
            _nativeSource.AddHook(NativeClientHook);
            _nativeClientActive = true;
            Log(handle, "enter");
            SetDwmValue(handle, DwmwaCornerPreference, DwmCornerDoNotRound);
            SetDwmValue(handle, DwmwaBorderColor, DwmColorNone);
            if (!MoveToMonitor(handle, monitor))
            {
                _nativeClientActive = false;
                RestoreWindow(handle);
                RemoveNativeClient(handle);
                return;
            }
            _isFullScreen = true;
            MarkFullScreen(handle, true);
        }

        // SetWindowPos leaves a maximized window where it is. One placement call takes it
        // out of the maximized state and puts it on the monitor in the same step.
        private bool MoveToMonitor(IntPtr handle, NativeMonitorInfo monitor)
        {
            bool applied;
            if (_wasMaximized)
            {
                NativePlacement placement = _savedPlacement;
                placement.Flags = 0;
                placement.ShowCmd = SwShowNormal;
                // NormalPosition is in workspace coordinates, the monitor in screen ones.
                int dx = monitor.Monitor.Left - monitor.Work.Left;
                int dy = monitor.Monitor.Top - monitor.Work.Top;
                placement.NormalPosition = new NativeRect
                {
                    Left = monitor.Monitor.Left + dx,
                    Top = monitor.Monitor.Top + dy,
                    Right = monitor.Monitor.Right + dx,
                    Bottom = monitor.Monitor.Bottom + dy
                };
                applied = SetWindowPlacement(handle, ref placement);
            }
            else
            {
                applied = MoveWithFrameChange(handle, monitor.Monitor);
            }
            LogResult(handle, "move", applied);

            NativeRect actual;
            return applied && !IsZoomed(handle) && GetWindowRect(handle, out actual) &&
                actual.Left == monitor.Monitor.Left && actual.Top == monitor.Monitor.Top &&
                actual.Right == monitor.Monitor.Right && actual.Bottom == monitor.Monitor.Bottom;
        }

        // Call with the hook inactive, so the frame is calculated the normal way again.
        private bool RestoreWindow(IntPtr handle)
        {
            if (!_wasMaximized)
            {
                bool moved = MoveWithFrameChange(handle, _savedRect);
                LogResult(handle, "restore", moved);
                return moved;
            }
            // Brings back both the maximized state and the previous normal position.
            NativePlacement placement = _savedPlacement;
            placement.ShowCmd = SwShowMaximized;
            // Without this DWM shows the small normal window and animates it to maximized.
            // Only this window, only for this call.
            SetTransitionsDisabled(handle, true);
            bool applied;
            try
            {
                applied = SetWindowPlacement(handle, ref placement);
                LogResult(handle, "restore", applied);
            }
            finally
            {
                SetTransitionsDisabled(handle, false);
            }
            // The window may still be maximized after a failed entry: recalculate its frame.
            SetWindowPos(handle, IntPtr.Zero, 0, 0, 0, 0,
                SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpNoOwnerZOrder | SwpFrameChanged);
            return applied && IsZoomed(handle);
        }

        private void ExitFullScreen()
        {
            if (!_isFullScreen) return;
            if (_host != null)
            {
                ExitHostFullScreen();
                return;
            }
            IntPtr handle = new System.Windows.Interop.WindowInteropHelper(_window).Handle;
            if (handle == IntPtr.Zero) return;
            Log(handle, "exit");
            _nativeClientActive = false;
            // On failure stay marked as full screen, so F or Esc can try again.
            if (!RestoreWindow(handle))
            {
                _nativeClientActive = true;
                return;
            }
            RemoveNativeClient(handle);
            MarkFullScreen(handle, false);
            _isFullScreen = false;
            UpdateMenuLabel();
        }

        private void RemoveNativeClient(IntPtr handle)
        {
            _nativeClientActive = false;
            if (_nativeSource != null) _nativeSource.RemoveHook(NativeClientHook);
            _nativeSource = null;
            SetDwmValue(handle, DwmwaCornerPreference, DwmCornerDefault);
            if (_restoreFrame != null) _restoreFrame(); // theme border colour
        }

        private static bool MoveWithFrameChange(IntPtr handle, NativeRect rect)
        {
            return SetWindowPos(handle, IntPtr.Zero, rect.Left, rect.Top,
                rect.Right - rect.Left, rect.Bottom - rect.Top,
                SwpNoZOrder | SwpNoActivate | SwpNoOwnerZOrder | SwpFrameChanged);
        }

        private IntPtr NativeClientHook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            // SIZE, PAINT, WINDOWPOSCHANGING/CHANGED, STYLECHANGING/CHANGED, NCCALCSIZE, NCPAINT, NCACTIVATE
            if (LogFullScreen && (message == 0x0005 || message == 0x000F || message == 0x0046 ||
                message == 0x0047 || message == 0x007C || message == 0x007D || message == 0x0083 ||
                message == 0x0085 || message == 0x0086))
                Log(hwnd, "0x" + message.ToString("X4", CultureInfo.InvariantCulture));
            if (!_nativeClientActive || IsIconic(hwnd)) return IntPtr.Zero;
            switch (message)
            {
                case 0x0083: // WM_NCCALCSIZE: the proposed window rectangle stays as the client rectangle
                    handled = true;
                    return wParam != IntPtr.Zero ? new IntPtr(0x0300) : IntPtr.Zero; // WVR_REDRAW
                case 0x0084: // WM_NCHITTEST: no caption or resize borders
                    handled = true;
                    return new IntPtr(1); // HTCLIENT
                case 0x0086: // WM_NCACTIVATE: lParam -1 keeps the frame from being repainted
                    handled = true;
                    return DefWindowProc(hwnd, message, wParam, new IntPtr(-1));
                case 0x0112: // WM_SYSCOMMAND: no Move or Size from the system menu
                    long command = wParam.ToInt64() & 0xFFF0;
                    if (command == 0xF000 || command == 0xF010) handled = true;
                    break;
            }
            return IntPtr.Zero;
        }

        // Tells the taskbar (including an auto-hidden one) to stay behind this window.
        private static void MarkFullScreen(IntPtr handle, bool fullScreen)
        {
            try
            {
                var taskbar = (ITaskbarList2)new TaskbarListCom();
                try
                {
                    taskbar.HrInit();
                    taskbar.MarkFullscreenWindow(handle, fullScreen);
                }
                finally { Marshal.ReleaseComObject(taskbar); }
            }
            catch (COMException) { } // no shell taskbar
        }

        private static void SetDwmValue(IntPtr handle, int attribute, int value)
        {
            // Unsupported attributes return an error code on older Windows, which is fine.
            DwmSetWindowAttribute(handle, attribute, ref value, sizeof(int));
        }

        // A failure only means the system animation stays, so the transition goes on.
        private static void SetTransitionsDisabled(IntPtr handle, bool disabled)
        {
            int value = disabled ? 1 : 0;
            int result = DwmSetWindowAttribute(handle, DwmwaTransitionsForceDisabled, ref value, sizeof(int));
            if (result < 0)
                Log(handle, string.Format(CultureInfo.InvariantCulture,
                    "transitions disabled={0} hresult=0x{1:X8}", disabled, result));
        }

        private static void LogResult(IntPtr handle, string call, bool succeeded)
        {
            int error = succeeded ? 0 : Marshal.GetLastWin32Error();
            if (!LogFullScreen) return;
            Log(handle, string.Format(CultureInfo.InvariantCulture, "{0} ok={1} error={2}",
                call, succeeded, error));
        }

        private static void Log(IntPtr handle, string text)
        {
            if (!LogFullScreen) return;
            NativeRect r, client;
            GetWindowRect(handle, out r);
            GetClientRect(handle, out client);
            var p = new NativePlacement { Length = Marshal.SizeOf(typeof(NativePlacement)) };
            GetWindowPlacement(handle, ref p);
            try
            {
                File.AppendAllText(Path.Combine(Path.GetTempPath(), "AWLauncher_fullscreen.log"),
                    string.Format(CultureInfo.InvariantCulture,
                        "{0:HH:mm:ss.fff} {1} [{2},{3},{4},{5}] client={6}x{7} zoomed={8} " +
                        "showCmd={9} normal=[{10},{11},{12},{13}] style=0x{14:X8}\r\n",
                        DateTime.Now, text, r.Left, r.Top, r.Right, r.Bottom,
                        client.Right, client.Bottom, IsZoomed(handle), p.ShowCmd,
                        p.NormalPosition.Left, p.NormalPosition.Top,
                        p.NormalPosition.Right, p.NormalPosition.Bottom,
                        GetWindowLongPtr(handle, GwlStyle).ToInt64() & 0xFFFFFFFFL));
            }
            catch (IOException) { }
        }

        private const int DwmwaTransitionsForceDisabled = 3;
        private const int DwmwaCornerPreference = 33;
        private const int DwmwaBorderColor = 34;
        private const int DwmCornerDefault = 0;
        private const int DwmCornerDoNotRound = 1;
        private const int DwmColorNone = unchecked((int)0xFFFFFFFE);

        [ComImport, Guid("602D4995-B13A-429b-A66E-1935E44F4317"),
         InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ITaskbarList2
        {
            void HrInit();
            void AddTab(IntPtr hwnd);
            void DeleteTab(IntPtr hwnd);
            void ActivateTab(IntPtr hwnd);
            void SetActiveAlt(IntPtr hwnd);
            void MarkFullscreenWindow(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool fullScreen);
        }

        [ComImport, Guid("56FDF344-FD6D-11d0-958A-006097C9A090")]
        private class TaskbarListCom { }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr handle, int attribute, ref int value, int size);

        [DllImport("user32.dll", EntryPoint = "DefWindowProcW")]
        private static extern IntPtr DefWindowProc(IntPtr handle, int message, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr handle);

        private const int GwlStyle = -16;
        private const uint SwpNoSize = 0x0001;
        private const uint SwpNoMove = 0x0002;
        private const uint SwpNoZOrder = 0x0004;
        private const uint SwpNoActivate = 0x0010;
        private const uint SwpFrameChanged = 0x0020;
        private const uint SwpNoOwnerZOrder = 0x0200;
        private const uint MonitorDefaultToNearest = 2;
        private const int SwShowNormal = 1;
        private const int SwShowMaximized = 3;

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect
        {
            public int Left, Top, Right, Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint
        {
            public int X, Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePlacement
        {
            public int Length, Flags, ShowCmd;
            public NativePoint MinPosition, MaxPosition;
            public NativeRect NormalPosition;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeMonitorInfo
        {
            public int Size;
            public NativeRect Monitor;
            public NativeRect Work;
            public uint Flags;
        }

        // The launcher is built for x64 and x86; only the *Ptr names differ.
        private static IntPtr GetWindowLongPtr(IntPtr handle, int index)
        {
            return IntPtr.Size == 8 ? GetWindowLongPtr64(handle, index)
                                    : new IntPtr(GetWindowLong32(handle, index));
        }

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        private static extern IntPtr GetWindowLongPtr64(IntPtr handle, int index);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
        private static extern int GetWindowLong32(IntPtr handle, int index);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr handle, out NativeRect rect);

        [DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr handle, out NativeRect rect);

        [DllImport("user32.dll")]
        private static extern bool IsZoomed(IntPtr handle);

        [DllImport("user32.dll")]
        private static extern bool GetWindowPlacement(IntPtr handle, ref NativePlacement placement);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPlacement(IntPtr handle, ref NativePlacement placement);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr handle, IntPtr insertAfter,
            int x, int y, int width, int height, uint flags);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr handle, uint flags);

        [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
        private static extern bool GetMonitorInfo(IntPtr monitor, ref NativeMonitorInfo info);

        private void Window_Closed(object sender, EventArgs e)
        {
            _window.PreviewKeyDown -= Window_PreviewKeyDown;
            _window.Closing -= Window_Closing;
            _window.Closed -= Window_Closed;
            if (_ownerActivatedHandler != null)
                _window.Activated -= _ownerActivatedHandler;
            if (_host != null)
            {
                Window host = _host;
                _host = null;
                _isFullScreen = false;
                CloseHost(host);
            }
            if (_isFullScreen)
            {
                // The HWND is already gone here; only drop the hook reference.
                _nativeSource = null;
                _nativeClientActive = false;
            }
        }
    }

// Shared launcher implementation: FrequencyGuideRules
internal static class FrequencyGuideRules
    {
        public const double StrokeThickness = 1.15;
        public const double DashOnLength = 5.0;
        public const double DashOffLength = 3.0;
        public static readonly Color StrokeColor = Color.FromArgb(214, 224, 231, 240);

        public static List<double> GetFrequencies(double nyquist)
        {
            var frequencies = new List<double> { 16000.0, 20000.0 };
            if (nyquist > 24000.0)
            {
                frequencies.Add(22050.0);
                frequencies.Add(24000.0);
            }
            if (nyquist > 48000.0)
                frequencies.Add(48000.0);
            return frequencies;
        }

        // WPF dash values are multipliers of pen thickness. Passing the base
        // thickness gives a fixed 5:3 ratio; Real-Time reuses those multipliers
        // with a scaled pen so the full dash pattern follows the raster zoom.
        public static DoubleCollection CreateDashArray(double penThickness)
        {
            double thickness = Math.Max(0.01, penThickness);
            return new DoubleCollection { DashOnLength / thickness, DashOffLength / thickness };
        }
    }

// Shared launcher implementation: FrequencySpectrumData
internal sealed class FrequencySpectrumData
    {
        public int SampleRate;
        public int FftSize;
        public int WindowCount;
        public float[] LeftDb;
        public float[] RightDb;
    }

// Shared launcher implementation: FrequencyCursorReadout
internal sealed class FrequencyCursorReadout
    {
        public double CursorFrequency;
        public double CursorLevel;
        public bool HasPeak;
        public double PeakFrequency;
        public double PeakLevel;
    }

// Shared launcher implementation: FrequencySpectrumPlot
internal sealed class FrequencySpectrumPlot : FrameworkElement
    {
        public bool HasSpectrum { get { return _leftDb != null && _rightDb != null; } }
        private float[] _leftDb;
        private float[] _rightDb;
        private float[] _combinedDb;
        private int _sampleRate;
        private int _fftSize;
        private int _channelMode; // 0 = power-combined, 1 = left, 2 = right
        private bool _linearScale;
        private bool _cursorVisible;
        private Point _cursorPoint;
        // The spectrum is rasterized once per view and reused while the cursor moves.
        // Export uses the same sampling algorithm at its own output resolution.
        private WriteableBitmap _cachedCurveBitmap;
        private float[] _cachedBitmapValues;
        private Rect _cachedBitmapPlotRect;
        private int _cachedBitmapSampleRate;
        private int _cachedBitmapFftSize;
        private int _cachedBitmapPixelWidth;
        private int _cachedBitmapPixelHeight;
        private bool _cachedBitmapLinearScale;
        private double _cachedBitmapViewStart;
        private double _cachedBitmapViewEnd;
        private double _cachedBitmapLevelHi;
        private double _cachedBitmapLevelLo;
        private double _cachedBitmapPixelsPerDip;
        private DrawingGroup _cachedStaticDrawing;
        private double _cachedStaticWidth = -1.0;
        private double _cachedStaticHeight = -1.0;
        private double _cachedStaticPixelsPerDip = -1.0;
        private Rect _cachedStaticPlotRect;
        private int _lastCursorPixel = -1;
        private string _axisFrequencyLabel = "Frequency";
        private string _axisLevelLabel = "Level";
        private string _fontFamily = "Segoe UI";
        private double _fontSize = 12;
        private bool _fontBold;

        // Horizontal zoom: the visible part of the frequency axis, as normalised axis
        // positions (0 = left end of the full axis, 1 = right end). The level axis
        // stays fixed so different files remain comparable.
        private double _viewStart = 0.0;
        private double _viewEnd = 1.0;
        // Export only: hinted, pixel-snapped glyphs so text is not softened.
        private bool _crispText;
        private bool _panPending;
        private bool _panning;
        private Point _panOrigin;
        private double _panViewStart;
        private const double PanStartThreshold = 4.0;
        public const double MaxZoom = 64.0;

        public double ZoomFactor { get { return 1.0 / Math.Max(1e-9, _viewEnd - _viewStart); } }
        public event Action ZoomChanged;

        // Fixed level axis shared with AW.py (FREQUENCY_ANALYSIS_DB_MIN / _MAX).
        private const double LevelMinDb = -160.0;
        private const double LevelMaxDb = 6.0;

        // Vertical (dB) zoom: the visible level range. Zooming keeps the top edge where
        // it is (+6 dBFS at first) and raises the bottom edge; dragging moves the window.
        // Frequency zoom is independent of this and works as before.
        private const double MinLevelSpan = 20.0;
        public const double MaxLevelZoom = (LevelMaxDb - LevelMinDb) / MinLevelSpan;
        private double _levelHi = LevelMaxDb;
        private double _levelLo = LevelMinDb;
        private double _panLevelHi;
        private bool _showGrid = true;

        public double LevelZoomFactor
        {
            get { return (LevelMaxDb - LevelMinDb) / Math.Max(1e-9, _levelHi - _levelLo); }
        }

        public string LevelRangeText
        {
            get { return FormatLevelEdge(_levelHi) + "\u2026" + FormatLevelEdge(_levelLo) + " dB"; }
        }

        private static string FormatLevelEdge(double level)
        {
            double rounded = Math.Round(level, 0, MidpointRounding.AwayFromZero);
            if (rounded == 0.0) rounded = 0.0; // no "-0"
            return (rounded > 0.0 ? "+" : "") + rounded.ToString("0", CultureInfo.InvariantCulture);
        }

        public void SetLevelZoom(double zoom)
        {
            if (double.IsNaN(zoom) || double.IsInfinity(zoom)) return;
            zoom = Math.Max(1.0, Math.Min(MaxLevelZoom, zoom));
            double full = LevelMaxDb - LevelMinDb;
            double span = full / zoom;
            double hi = zoom <= 1.0000001 ? LevelMaxDb : _levelHi;
            double lo = hi - span;
            if (lo < LevelMinDb) { lo = LevelMinDb; hi = lo + span; }
            if (hi > LevelMaxDb) { hi = LevelMaxDb; lo = hi - span; }
            if (zoom <= 1.0000001) { hi = LevelMaxDb; lo = LevelMinDb; }
            if (Math.Abs(hi - _levelHi) < 1e-9 && Math.Abs(lo - _levelLo) < 1e-9) return;
            _levelHi = hi;
            _levelLo = lo;
            InvalidateViewCaches();
            UpdateCursorForView();
            ZoomChanged?.Invoke();
        }

        public event Action<FrequencyCursorReadout> CursorChanged;
        public event Action CursorLeft;

        public FrequencySpectrumPlot()
        {
            Focusable = false;
            ClipToBounds = true;
            SnapsToDevicePixels = true;
            MouseMove += OnPlotMouseMove;
            MouseLeave += OnPlotMouseLeave;
            MouseWheel += OnPlotMouseWheel;
            MouseLeftButtonDown += OnPlotMouseLeftButtonDown;
            MouseLeftButtonUp += OnPlotMouseLeftButtonUp;
            LostMouseCapture += OnPlotLostMouseCapture;
        }

        private void InvalidateViewCaches()
        {
            _cachedCurveBitmap = null;
            _cachedBitmapValues = null;
            _cachedStaticDrawing = null;
            _lastCursorPixel = -1;
            if (_cursorVisible)
            {
                _cursorVisible = false;
                CursorLeft?.Invoke();
            }
            InvalidateVisual();
        }

        // anchorFraction: 0..1 position inside the plot that must stay under the same frequency.
        public void SetZoom(double zoom, double anchorFraction)
        {
            if (double.IsNaN(zoom) || double.IsInfinity(zoom)) return;
            zoom = Math.Max(1.0, Math.Min(MaxZoom, zoom));
            anchorFraction = Math.Max(0.0, Math.Min(1.0, anchorFraction));
            double oldSpan = _viewEnd - _viewStart;
            double span = 1.0 / zoom;
            double anchorT = _viewStart + anchorFraction * oldSpan;
            double start = anchorT - anchorFraction * span;
            start = Math.Max(0.0, Math.Min(1.0 - span, start));
            if (zoom <= 1.0000001) { start = 0.0; span = 1.0; }
            if (Math.Abs(start - _viewStart) < 1e-12 && Math.Abs(start + span - _viewEnd) < 1e-12) return;
            _viewStart = start;
            _viewEnd = start + span;
            InvalidateViewCaches();
            UpdateCursorForView();
            ZoomChanged?.Invoke();
        }

        // Fit: back to the full frequency axis and the full +6 ... -160 dBFS range.
        public void ResetZoom()
        {
            bool levelChanged = Math.Abs(_levelHi - LevelMaxDb) > 1e-9 || Math.Abs(_levelLo - LevelMinDb) > 1e-9;
            _levelHi = LevelMaxDb;
            _levelLo = LevelMinDb;
            if (_viewStart > 0.0 || _viewEnd < 1.0)
                SetZoom(1.0, 0.0);
            else if (levelChanged)
            {
                InvalidateViewCaches();
                UpdateCursorForView();
                ZoomChanged?.Invoke();
            }
        }

        private void UpdateCursorForView()
        {
            Cursor = (ZoomFactor > 1.0001 || LevelZoomFactor > 1.0001) ? Cursors.Hand : Cursors.Arrow;
        }

        private void OnPlotMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) != ModifierKeys.Control) return;
            if (!HasSpectrum) return;
            Rect plot = GetPlotRect();
            Point point = e.GetPosition(this);
            if (point.X < plot.Left || point.X > plot.Right || point.Y < plot.Top || point.Y > plot.Bottom)
                return;
            double fraction = plot.Width > 0.0
                ? Math.Max(0.0, Math.Min(1.0, (point.X - plot.Left) / plot.Width)) : 0.5;
            SetZoom(ZoomFactor * (e.Delta > 0 ? 1.25 : 1.0 / 1.25), fraction);
            e.Handled = true;
        }

        private void OnPlotMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (!HasSpectrum) return;
            Point point = e.GetPosition(this);
            Rect plot = GetPlotRect();
            bool insidePlot = point.X >= plot.Left && point.X <= plot.Right &&
                              point.Y >= plot.Top && point.Y <= plot.Bottom;
            if (e.ClickCount == 2)
            {
                if (insidePlot)
                {
                    _panPending = false;
                    _panning = false;
                    if (IsMouseCaptured) ReleaseMouseCapture();
                    ResetZoom();
                    e.Handled = true;
                }
                return;
            }
            // Outside the graph, keep normal text/axis interaction. A click inside the
            // zoomed graph is still a cursor inspection; only a deliberate drag pans.
            if (!insidePlot || (ZoomFactor <= 1.0001 && LevelZoomFactor <= 1.0001)) return;
            _panPending = true;
            _panning = false;
            _panOrigin = point;
            _panViewStart = _viewStart;
            _panLevelHi = _levelHi;
            if (!CaptureMouse())
            {
                _panPending = false;
                return;
            }
            e.Handled = true;
        }

        private void OnPlotMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_panPending && !_panning) return;
            bool wasClick = _panPending && !_panning;
            _panPending = false;
            _panning = false;
            if (IsMouseCaptured) ReleaseMouseCapture();
            UpdateCursorForView();
            if (wasClick)
                UpdateCursorAt(e.GetPosition(this));
            e.Handled = true;
        }

        private void OnPlotLostMouseCapture(object sender, MouseEventArgs e)
        {
            _panPending = false;
            _panning = false;
            UpdateCursorForView();
        }

        public void SetSpectrum(FrequencySpectrumData data)
        {
            _sampleRate = data == null ? 0 : data.SampleRate;
            _fftSize = data == null ? 0 : data.FftSize;
            _leftDb = data == null ? null : data.LeftDb;
            _rightDb = data == null ? null : data.RightDb;
            _combinedDb = null;
            _cachedStaticDrawing = null; // sample rate changes also change the frequency-axis ticks
            _cachedCurveBitmap = null;
            _cachedBitmapValues = null;
            _lastCursorPixel = -1;
            if (_leftDb != null && _rightDb != null && _leftDb.Length == _rightDb.Length)
            {
                _combinedDb = new float[_leftDb.Length];
                for (int i = 0; i < _combinedDb.Length; i++)
                {
                    double leftPower = Math.Pow(10.0, _leftDb[i] / 10.0);
                    double rightPower = Math.Pow(10.0, _rightDb[i] / 10.0);
                    double power = Math.Max(1e-20, (leftPower + rightPower) * 0.5);
                    _combinedDb[i] = (float)Math.Max(LevelMinDb, Math.Min(LevelMaxDb, 10.0 * Math.Log10(power)));
                }
            }
            _cursorVisible = false;
            InvalidateVisual();
        }

        public void SetView(bool linearScale, int channelMode)
        {
            if (_linearScale != linearScale && (_viewStart > 0.0 || _viewEnd < 1.0))
            {
                // Normalised axis positions mean different frequencies on the other scale.
                _viewStart = 0.0;
                _viewEnd = 1.0;
                UpdateCursorForView();
                ZoomChanged?.Invoke();
            }
            _linearScale = linearScale;
            _channelMode = Math.Max(0, Math.Min(2, channelMode));
            _cachedCurveBitmap = null;
            _cachedBitmapValues = null;
            _cachedStaticDrawing = null;
            _lastCursorPixel = -1;
            _cursorVisible = false;
            InvalidateVisual();
        }

        public void SetAxisLabels(string frequencyLabel, string levelLabel)
        {
            _axisFrequencyLabel = string.IsNullOrWhiteSpace(frequencyLabel) ? "Frequency" : frequencyLabel;
            _axisLevelLabel = string.IsNullOrWhiteSpace(levelLabel) ? "Level" : levelLabel;
            _cachedStaticDrawing = null;
            InvalidateVisual();
        }

        public void ApplyFontSettings(string family, double size, bool bold)
        {
            _fontFamily = string.IsNullOrWhiteSpace(family) ? "Segoe UI" : family;
            _fontSize = Math.Max(9.0, Math.Min(24.0, size));
            _fontBold = bold;
            _cachedStaticDrawing = null;
            InvalidateVisual();
        }

        public void InvalidateTheme()
        {
            _cachedStaticDrawing = null;
            _cachedCurveBitmap = null;
            _cachedBitmapValues = null;
            InvalidateVisual();
        }

        private float[] GetSelectedSpectrum()
        {
            if (_channelMode == 1) return _leftDb;
            if (_channelMode == 2) return _rightDb;
            return _combinedDb;
        }

        private Rect GetPlotRect()
        {
            return GetPlotRect(ActualWidth, ActualHeight);
        }

        private Rect GetPlotRect(double totalWidth, double totalHeight)
        {
            double width = Math.Max(0.0, totalWidth - 1.0);
            double height = Math.Max(0.0, totalHeight - 1.0);

            // Reserve independent lanes for the rotated Y-axis title, dB tick labels,
            // frequency tick labels and the X-axis title. All margins grow with the
            // launcher font so large UI fonts never collide with the chart labels.
            double left = Math.Max(78.0, Math.Ceiling(_fontSize * 4.2 + 25.0));
            double right = Math.Max(30.0, Math.Ceiling(_fontSize * 2.1 + 7.0));
            double top = Math.Max(20.0, Math.Ceiling(_fontSize * 1.8));
            double tickHeight = Math.Ceiling(_fontSize * 1.35);
            double bottom = Math.Max(68.0, tickHeight * 2.0 + 24.0);

            // Whole-pixel plot edges keep the frame and grid lines on the pixel grid.
            return new Rect(left, top,
                Math.Max(1.0, Math.Floor(width - left - right)),
                Math.Max(1.0, Math.Floor(height - top - bottom)));
        }

        private double GetLogMinimumFrequency()
        {
            // A logarithmic axis cannot display DC. Start at the first FFT bin at
            // or above 10 Hz. This avoids a misleading empty/flat lead-in when a
            // small FFT has its first non-DC bin at 23 or 47 Hz (1024/2048 FFT).
            if (_sampleRate <= 0 || _fftSize <= 0) return 10.0;
            double binWidth = _sampleRate / (double)_fftSize;
            if (binWidth <= 0.0 || double.IsNaN(binWidth) || double.IsInfinity(binWidth))
                return 10.0;
            double firstVisibleBin = Math.Ceiling(10.0 / binWidth) * binWidth;
            double nyquist = _sampleRate * 0.5;
            return Math.Max(10.0, Math.Min(firstVisibleBin, Math.Max(10.0, nyquist * 0.5)));
        }

        // Position on the full (unzoomed) axis, 0..1. NaN when the frequency is not
        // representable (below the logarithmic axis minimum).
        private double FrequencyToAxisT(double frequency, double nyquist)
        {
            if (_linearScale) return frequency / nyquist;
            double minFrequency = GetLogMinimumFrequency();
            if (frequency < minFrequency || nyquist <= minFrequency) return double.NaN;
            return (Math.Log10(frequency) - Math.Log10(minFrequency)) /
                   (Math.Log10(nyquist) - Math.Log10(minFrequency));
        }

        // Not clamped: may lie outside the plot when the view is zoomed.
        private double FrequencyToXRaw(double frequency, Rect plot, double nyquist)
        {
            double t = FrequencyToAxisT(frequency, nyquist);
            if (double.IsNaN(t)) return double.NaN;
            double span = Math.Max(1e-9, _viewEnd - _viewStart);
            return plot.Left + (t - _viewStart) / span * plot.Width;
        }

        private double FrequencyToX(double frequency, Rect plot, double nyquist)
        {
            double x = FrequencyToXRaw(frequency, plot, nyquist);
            if (double.IsNaN(x)) return x;
            return Math.Max(plot.Left, Math.Min(plot.Right, x));
        }

        private double XToFrequency(double x, Rect plot, double nyquist)
        {
            double u = Math.Max(0.0, Math.Min(1.0, (x - plot.Left) / plot.Width));
            double t = _viewStart + u * (_viewEnd - _viewStart);
            if (_linearScale) return t * nyquist;
            double minFrequency = GetLogMinimumFrequency();
            return minFrequency * Math.Pow(nyquist / minFrequency, t);
        }

        private static double NiceStep(double rawStep)
        {
            if (rawStep <= 0.0 || double.IsNaN(rawStep) || double.IsInfinity(rawStep)) return 1.0;
            double exponent = Math.Floor(Math.Log10(rawStep));
            double scale = Math.Pow(10.0, exponent);
            double f = rawStep / scale;
            double nice = f <= 1.0 ? 1.0 : (f <= 2.0 ? 2.0 : (f <= 2.5 ? 2.5 : (f <= 5.0 ? 5.0 : 10.0)));
            return nice * scale;
        }

        // Pixel-snapped centre of a one-device-pixel line.
        private static double SnapPx(double value, double pixelsPerDip)
        {
            return (Math.Floor(value * pixelsPerDip) + 0.5) / pixelsPerDip;
        }

        private double LevelToY(double level, Rect plot)
        {
            double clamped = Math.Max(LevelMinDb, Math.Min(LevelMaxDb, level));
            double t = (clamped - _levelLo) / Math.Max(1e-9, _levelHi - _levelLo);
            return plot.Bottom - t * plot.Height;
        }

        private FormattedText MakeText(string text, Brush brush, double size, FontWeight weight,
                                       double pixelsPerDip, bool allowCrisp = true)
        {
            var face = new Typeface(new FontFamily(_fontFamily), FontStyles.Normal, weight, FontStretches.Normal);
            if (_crispText && allowCrisp)
                return new FormattedText(text ?? string.Empty, CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight, face, size, brush, null, TextFormattingMode.Display, pixelsPerDip);
            return new FormattedText(text ?? string.Empty, CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight, face, size, brush, pixelsPerDip);
        }

        private void DrawText(DrawingContext dc, string text, double x, double y,
                              Brush brush, double size, FontWeight weight,
                              double horizontalFactor, double pixelsPerDip)
        {
            var formatted = MakeText(text, brush, size, weight, pixelsPerDip);
            double px = x - formatted.Width * horizontalFactor;
            if (_crispText)
            {
                px = Math.Round(px * pixelsPerDip) / pixelsPerDip;
                y = Math.Round(y * pixelsPerDip) / pixelsPerDip;
            }
            dc.DrawText(formatted, new Point(px, y));
        }

        private static string FormatFrequency(double frequency)
        {
            if (frequency >= 10000.0) return (frequency / 1000.0).ToString("0.#", CultureInfo.InvariantCulture) + "k";
            if (frequency >= 1000.0) return (frequency / 1000.0).ToString("0.##", CultureInfo.InvariantCulture) + "k";
            return Math.Round(frequency).ToString("0", CultureInfo.InvariantCulture);
        }

        protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
        {
            _cachedCurveBitmap = null;
            _cachedBitmapValues = null;
            _cachedStaticDrawing = null;
            base.OnRenderSizeChanged(sizeInfo);
        }

        private WriteableBitmap GetCurveBitmap(float[] values, Rect plot, double nyquist,
                                                double pixelsPerDip, bool useCache)
        {
            int pixelWidth = Math.Max(1, (int)Math.Ceiling(plot.Width * pixelsPerDip));
            int pixelHeight = Math.Max(1, (int)Math.Ceiling(plot.Height * pixelsPerDip));

            if (useCache && _cachedCurveBitmap != null && ReferenceEquals(_cachedBitmapValues, values) &&
                _cachedBitmapPlotRect.Equals(plot) && _cachedBitmapSampleRate == _sampleRate &&
                _cachedBitmapFftSize == _fftSize && _cachedBitmapPixelWidth == pixelWidth &&
                _cachedBitmapPixelHeight == pixelHeight && _cachedBitmapLinearScale == _linearScale &&
                _cachedBitmapViewStart.Equals(_viewStart) && _cachedBitmapViewEnd.Equals(_viewEnd) &&
                _cachedBitmapLevelHi.Equals(_levelHi) && _cachedBitmapLevelLo.Equals(_levelLo) &&
                _cachedBitmapPixelsPerDip.Equals(pixelsPerDip))
                return _cachedCurveBitmap;

            // One output column per physical screen pixel, following Audacity's Plot
            // Spectrum approach. The source FFT array remains untouched; only the
            // displayed value is averaged/interpolated over each pixel's frequency band.
            byte[] pixels = new byte[checked(pixelWidth * pixelHeight * 4)];
            Color accent = Theme.Brush("Accent").Color;
            double fillOpacity = 0.18;
            double pixelDipHeight = plot.Height / pixelHeight;
            double strokeWidthPixels = 1.7 / pixelDipHeight;

            // Level of every column (in bitmap rows, NaN = no data), so that each column's
            // pen can span the vertical run towards its neighbours. Without it a steep
            // slope is marked by isolated one-column dots instead of a connected line.
            double[] columnY = new double[pixelWidth];
            for (int x = 0; x < pixelWidth; x++)
            {
                double level = GetSpectrumValueForColumn(values, x, pixelWidth, plot, nyquist);
                columnY[x] = (double.IsNaN(level) || double.IsInfinity(level))
                    ? double.NaN
                    : (LevelToY(level, plot) - plot.Top) / pixelDipHeight;
            }

            for (int x = 0; x < pixelWidth; x++)
            {
                double yRaw = columnY[x];
                if (double.IsNaN(yRaw))
                    continue;

                double y = yRaw < 0.0 ? 0.0 : yRaw;

                // Translucent area below the spectrum curve.
                if (y < pixelHeight)
                {
                    int firstFillRow = Math.Max(0, (int)Math.Floor(y));
                    double firstFillCoverage = 1.0 - (y - Math.Floor(y));
                    for (int row = firstFillRow; row < pixelHeight; row++)
                    {
                        double coverage = row == firstFillRow ? firstFillCoverage : 1.0;
                        if (coverage <= 0.0)
                            continue;
                        int offset = (row * pixelWidth + x) * 4;
                        BlendRasterPixel(pixels, offset, accent, fillOpacity * coverage);
                    }
                }

            }

            DrawSmoothPen(pixels, accent, columnY, pixelWidth, pixelHeight, strokeWidthPixels);

            double dpiX = 96.0 * pixelWidth / plot.Width;
            double dpiY = 96.0 * pixelHeight / plot.Height;
            var bitmap = new WriteableBitmap(pixelWidth, pixelHeight, dpiX, dpiY,
                PixelFormats.Pbgra32, null);
            bitmap.WritePixels(new Int32Rect(0, 0, pixelWidth, pixelHeight),
                pixels, checked(pixelWidth * 4), 0);

            if (useCache)
            {
                _cachedCurveBitmap = bitmap;
                _cachedBitmapValues = values;
                _cachedBitmapPlotRect = plot;
                _cachedBitmapSampleRate = _sampleRate;
                _cachedBitmapFftSize = _fftSize;
                _cachedBitmapPixelWidth = pixelWidth;
                _cachedBitmapPixelHeight = pixelHeight;
                _cachedBitmapLinearScale = _linearScale;
                _cachedBitmapViewStart = _viewStart;
                _cachedBitmapViewEnd = _viewEnd;
                _cachedBitmapLevelHi = _levelHi;
                _cachedBitmapLevelLo = _levelLo;
                _cachedBitmapPixelsPerDip = pixelsPerDip;
            }
            return bitmap;
        }

        private double GetSpectrumValueForColumn(float[] values, int column, int pixelWidth,
                                                 Rect plot, double nyquist)
        {
            double pixelDipWidth = plot.Width / pixelWidth;
            double leftX = plot.Left + column * pixelDipWidth;
            double rightX = plot.Left + (column + 1) * pixelDipWidth;
            double frequency0 = XToFrequency(leftX, plot, nyquist);
            double frequency1 = XToFrequency(rightX, plot, nyquist);
            return GetSpectrumValueForBand(values, frequency0, frequency1);
        }

        private int GetPixelColumn(double x, Rect plot, double pixelsPerDip)
        {
            int pixelWidth = Math.Max(1, (int)Math.Ceiling(plot.Width * pixelsPerDip));
            int column = (int)Math.Floor((x - plot.Left) / plot.Width * pixelWidth);
            return Math.Max(0, Math.Min(pixelWidth - 1, column));
        }

        private double GetSpectrumValueAtX(float[] values, double x, Rect plot,
                                           double nyquist, double pixelsPerDip)
        {
            int pixelWidth = Math.Max(1, (int)Math.Ceiling(plot.Width * pixelsPerDip));
            int column = GetPixelColumn(x, plot, pixelsPerDip);
            return GetSpectrumValueForColumn(values, column, pixelWidth, plot, nyquist);
        }

        // Direct C# equivalent of Audacity's SpectrumAnalyst::GetProcessedValue().
        // A band narrower than one FFT bin uses cubic interpolation at its midpoint.
        // Wider bands average the covered bins, including fractional edge-bin weights.
        private double GetSpectrumValueForBand(float[] values, double frequency0, double frequency1)
        {
            if (values == null || values.Length < 4 || _sampleRate <= 0 || _fftSize <= 0)
                return double.NaN;

            double bin0 = frequency0 * _fftSize / _sampleRate;
            double bin1 = frequency1 * _fftSize / _sampleRate;
            double binWidth = bin1 - bin0;
            double value = 0.0;

            if (binWidth < 1.0)
            {
                double binMid = (bin0 + bin1) / 2.0;
                int index = (int)binMid - 1;
                if (index < 1)
                    index = 1;
                if (index >= values.Length - 3)
                    index = Math.Max(0, values.Length - 4);

                value = CubicInterpolate(values[index], values[index + 1],
                    values[index + 2], values[index + 3], binMid - index);
            }
            else
            {
                if (bin0 < 0.0)
                    bin0 = 0.0;
                if (bin1 >= values.Length)
                    bin1 = values.Length - 1.0;

                int first = (int)bin0;
                int last = (int)bin1;
                if (last > first)
                    value += values[first] * (first + 1.0 - bin0);

                bin0 = 1.0 + (int)bin0;
                while (bin0 < (int)bin1)
                {
                    value += values[(int)bin0];
                    bin0 += 1.0;
                }

                value += values[last] * (bin1 - last);
                value /= binWidth;
            }

            return value;
        }

        private static double CubicInterpolate(double y0, double y1, double y2, double y3, double x)
        {
            double a = y0 / -6.0 + y1 / 2.0 - y2 / 2.0 + y3 / 6.0;
            double b = y0 - 5.0 * y1 / 2.0 + 2.0 * y2 - y3 / 2.0;
            double c = -11.0 * y0 / 6.0 + 3.0 * y1 - 1.5 * y2 + y3 / 3.0;
            double d = y0;
            double xx = x * x;
            double xxx = xx * x;
            return a * xxx + b * xx + c * x + d;
        }

        // The spectrum pen is always rasterized by distance to each adjacent-column segment.
        // Coverage is accumulated with max so overlapping joins never become thicker.
        // A one-byte-per-pixel scratch buffer stores maximum pixel coverage before blending.
        private static void DrawSmoothPen(byte[] pixels, Color accent, double[] columnY,
                                          int pixelWidth, int pixelHeight, double strokeWidthPixels)
        {
            if (columnY == null || columnY.Length == 0 || pixelWidth <= 0 || pixelHeight <= 0)
                return;

            byte[] coverage = new byte[checked(pixelWidth * pixelHeight)];
            var touchedPixels = new List<int>();
            double halfWidth = Math.Max(0.5, strokeWidthPixels * 0.5);

            for (int x = 0; x + 1 < pixelWidth; x++)
            {
                double y0 = columnY[x];
                double y1 = columnY[x + 1];
                if (double.IsNaN(y0) || double.IsInfinity(y0) ||
                    double.IsNaN(y1) || double.IsInfinity(y1))
                    continue;

                AccumulateSegmentCoverage(coverage, touchedPixels, pixelWidth, pixelHeight,
                    x + 0.5, y0, x + 1.5, y1, halfWidth);
            }

            // Preserve isolated samples (for example, a one-column bitmap or a gap in data).
            for (int x = 0; x < pixelWidth; x++)
            {
                double y = columnY[x];
                if (double.IsNaN(y) || double.IsInfinity(y)) continue;
                bool hasLeft = x > 0 && !double.IsNaN(columnY[x - 1]) && !double.IsInfinity(columnY[x - 1]);
                bool hasRight = x + 1 < pixelWidth && !double.IsNaN(columnY[x + 1]) && !double.IsInfinity(columnY[x + 1]);
                if (!hasLeft && !hasRight)
                    AccumulateSegmentCoverage(coverage, touchedPixels, pixelWidth, pixelHeight,
                        x + 0.5, y, x + 0.5, y, halfWidth);
            }

            // Blend only pixels reached by the stroke instead of scanning the full bitmap.
            for (int i = 0; i < touchedPixels.Count; i++)
            {
                int pixelIndex = touchedPixels[i];
                BlendRasterPixel(pixels, pixelIndex * 4, accent, coverage[pixelIndex] / 255.0);
            }
        }

        private static void AccumulateSegmentCoverage(byte[] coverage, List<int> touchedPixels,
                                                      int pixelWidth, int pixelHeight,
                                                      double x0, double y0, double x1, double y1,
                                                      double halfWidth)
        {
            // The extra half-pixel is the antialias transition outside the geometric stroke.
            double reach = halfWidth + 0.5;
            double minSegmentY = Math.Min(y0, y1);
            double maxSegmentY = Math.Max(y0, y1);
            if (maxSegmentY + reach < 0.0 || minSegmentY - reach > pixelHeight)
                return;

            int minX = Math.Max(0, (int)Math.Floor(Math.Min(x0, x1) - reach));
            int maxX = Math.Min(pixelWidth - 1, (int)Math.Ceiling(Math.Max(x0, x1) + reach));
            int minY = Math.Max(0, (int)Math.Floor(minSegmentY - reach));
            int maxY = Math.Min(pixelHeight - 1, (int)Math.Ceiling(maxSegmentY + reach));
            if (minX > maxX || minY > maxY) return;

            double dx = x1 - x0;
            double dy = y1 - y0;
            double lengthSquared = dx * dx + dy * dy;
            if (lengthSquared < 1e-12) lengthSquared = 1e-12;

            for (int y = minY; y <= maxY; y++)
            {
                double py = y + 0.5;
                for (int x = minX; x <= maxX; x++)
                {
                    double px = x + 0.5;
                    double t = ((px - x0) * dx + (py - y0) * dy) / lengthSquared;
                    if (t < 0.0) t = 0.0;
                    else if (t > 1.0) t = 1.0;
                    double nearestX = x0 + t * dx;
                    double nearestY = y0 + t * dy;
                    double distX = px - nearestX;
                    double distY = py - nearestY;
                    double distance = Math.Sqrt(distX * distX + distY * distY);
                    double pixelCoverage = halfWidth + 0.5 - distance;
                    if (pixelCoverage <= 0.0) continue;
                    if (pixelCoverage > 1.0) pixelCoverage = 1.0;
                    byte value = (byte)Math.Round(pixelCoverage * 255.0);
                    int index = y * pixelWidth + x;
                    byte previous = coverage[index];
                    if (value > previous)
                    {
                        if (previous == 0) touchedPixels.Add(index);
                        coverage[index] = value;
                    }
                }
            }
        }

        private static void BlendRasterPixel(byte[] pixels, int offset, Color color, double opacity)
        {
            if (opacity <= 0.0)
                return;
            if (opacity > 1.0)
                opacity = 1.0;
            int sourceAlpha = (int)Math.Round(color.A * opacity);
            if (sourceAlpha <= 0)
                return;

            int inverseAlpha = 255 - sourceAlpha;
            int sourceBlue = (color.B * sourceAlpha + 127) / 255;
            int sourceGreen = (color.G * sourceAlpha + 127) / 255;
            int sourceRed = (color.R * sourceAlpha + 127) / 255;
            pixels[offset] = (byte)Math.Min(255, sourceBlue + (pixels[offset] * inverseAlpha + 127) / 255);
            pixels[offset + 1] = (byte)Math.Min(255, sourceGreen + (pixels[offset + 1] * inverseAlpha + 127) / 255);
            pixels[offset + 2] = (byte)Math.Min(255, sourceRed + (pixels[offset + 2] * inverseAlpha + 127) / 255);
            pixels[offset + 3] = (byte)Math.Min(255, sourceAlpha + (pixels[offset + 3] * inverseAlpha + 127) / 255);
        }

        private DrawingGroup GetStaticDrawing(double width, double height, Rect plot, double pixelsPerDip)
        {
            if (_cachedStaticDrawing != null && _cachedStaticWidth.Equals(width) &&
                _cachedStaticHeight.Equals(height) && _cachedStaticPlotRect.Equals(plot) &&
                _cachedStaticPixelsPerDip.Equals(pixelsPerDip))
                return _cachedStaticDrawing;

            DrawingGroup group = BuildStaticDrawing(width, height, plot, pixelsPerDip);
            _cachedStaticDrawing = group;
            _cachedStaticWidth = width;
            _cachedStaticHeight = height;
            _cachedStaticPixelsPerDip = pixelsPerDip;
            _cachedStaticPlotRect = plot;
            return group;
        }

        private DrawingGroup BuildStaticDrawing(double width, double height, Rect plot, double pixelsPerDip)
        {
            var group = new DrawingGroup();
            using (DrawingContext layer = group.Open())
            {
                layer.DrawRectangle(Theme.BrushOr("PreviewBg", "Bg"), null, new Rect(0, 0, width, height));
                layer.DrawRectangle(Theme.BrushOr("PreviewSurface", "Surface"), null, plot);

                Brush textBrush = Theme.Brush("TextDim");
                // One device pixel wide, with lines centred on pixel centres below.
                double pixelThickness = 1.0 / pixelsPerDip;
                Pen gridPen = new Pen(Theme.Brush("Line"), pixelThickness);
                Pen borderPen = new Pen(Theme.Brush("LineStrong"), pixelThickness);
                if (gridPen.CanFreeze) gridPen.Freeze();
                if (borderPen.CanFreeze) borderPen.Freeze();

                // Keep dB labels far enough apart for the current UI font. Without dB zoom
                // the range is +6 ... -160 dBFS with a 20 dB step; zoomed in, the step
                // follows the visible range (10 or 5 dB).
                FontWeight axisWeight = _fontBold ? FontWeights.SemiBold : FontWeights.Normal;
                double yLabelHeight = MakeText("-160", textBrush, _fontSize - 1.0,
                    axisWeight, pixelsPerDip).Height;
                double levelSpan = Math.Max(1e-9, _levelHi - _levelLo);
                double pixelsPerDb = plot.Height / levelSpan;
                int dbStep = 80;
                foreach (int candidate in new[] { 5, 10, 20, 40, 80 })
                {
                    if (candidate < levelSpan / 10.0) continue;
                    if (pixelsPerDb * candidate >= yLabelHeight + 7.0) { dbStep = candidate; break; }
                }
                var dbTicks = new List<int>();
                for (int db = (int)Math.Floor(_levelHi / dbStep + 1e-9) * dbStep; db >= _levelLo - 1e-9; db -= dbStep)
                    dbTicks.Add(db);

                // The top edge value (+6 at full range) sits in the reserved top margin,
                // unless a tick label already stands at or right below the edge.
                double topTickY = dbTicks.Count > 0 ? LevelToY(dbTicks[0], plot) : double.PositiveInfinity;
                if (topTickY - plot.Top >= yLabelHeight * 0.5 - 2.0)
                    DrawText(layer, FormatLevelEdge(_levelHi), plot.Left - 8.0, plot.Top - yLabelHeight - 2.0,
                        textBrush, _fontSize - 1.0, axisWeight, 1.0, pixelsPerDip);

                foreach (int db in dbTicks)
                {
                    double y = LevelToY(db, plot);
                    double snappedY = SnapPx(y, pixelsPerDip);
                    if (_showGrid) layer.DrawLine(gridPen, new Point(plot.Left, snappedY), new Point(plot.Right, snappedY));
                    DrawText(layer, db.ToString(CultureInfo.InvariantCulture), plot.Left - 8.0, y - yLabelHeight * 0.5,
                        textBrush, _fontSize - 1.0, axisWeight, 1.0, pixelsPerDip);
                }

                // A vertical Y-axis title has its own lane and cannot collide with
                // the +6 / dB tick labels as the old top-left horizontal title did.
                FormattedText levelTitle = MakeText(_axisLevelLabel + " (dBFS)", textBrush,
                    _fontSize - 1.0, axisWeight, pixelsPerDip, false);
                double levelTitleCenterY = plot.Top + plot.Height * 0.5;
                layer.PushTransform(new RotateTransform(-90.0));
                layer.DrawText(levelTitle,
                    new Point(-levelTitleCenterY - levelTitle.Width * 0.5, 8.0));
                layer.Pop();

                double nyquist = _sampleRate > 0 ? _sampleRate * 0.5 : 0.0;
                if (nyquist > 0.0)
                {
                    var labelCandidates = new List<Tuple<double, string, double, bool>>();
                    if (_linearScale && ZoomFactor <= 1.0001)
                    {
                        for (int i = 0; i <= 4; i++)
                        {
                            double frequency = nyquist * i / 4.0;
                            double x = FrequencyToX(frequency, plot, nyquist);
                            double snappedX = SnapPx(x, pixelsPerDip);
                            if (_showGrid) layer.DrawLine(gridPen, new Point(snappedX, plot.Top), new Point(snappedX, plot.Bottom));
                            double anchor = i == 0 ? 0.0 : (i == 4 ? 1.0 : 0.5);
                            labelCandidates.Add(Tuple.Create(x, FormatFrequency(frequency), anchor, i == 4));
                        }
                    }
                    else if (_linearScale)
                    {
                        // Zoomed: round tick values across the visible range only.
                        double visibleLow = XToFrequency(plot.Left, plot, nyquist);
                        double visibleHigh = XToFrequency(plot.Right, plot, nyquist);
                        double step = NiceStep((visibleHigh - visibleLow) /
                            Math.Max(3.0, Math.Floor(plot.Width / 140.0)));
                        long firstTick = (long)Math.Ceiling(visibleLow / step - 1e-9);
                        long lastTick = (long)Math.Floor(visibleHigh / step + 1e-9);
                        for (long k = firstTick; k <= lastTick && k - firstTick < 400; k++)
                        {
                            double frequency = k * step;
                            double x = FrequencyToXRaw(frequency, plot, nyquist);
                            if (double.IsNaN(x) || x < plot.Left - 0.5 || x > plot.Right + 0.5) continue;
                            double snappedX = SnapPx(x, pixelsPerDip);
                            if (_showGrid) layer.DrawLine(gridPen, new Point(snappedX, plot.Top), new Point(snappedX, plot.Bottom));
                            labelCandidates.Add(Tuple.Create(x, FormatFrequency(frequency), 0.5, false));
                        }
                    }
                    else
                    {
                        double[] multipliers = ZoomFactor > 1.5
                            ? new[] { 1.0, 1.2, 1.4, 1.6, 1.8, 2.0, 2.5, 3.0, 3.5, 4.0, 4.5, 5.0, 6.0, 7.0, 8.0, 9.0 }
                            : new[] { 1.0, 1.4, 2.0, 3.0, 5.0, 7.0 };
                        var tickValues = new List<double>();
                        for (double decade = 10.0; decade <= nyquist; decade *= 10.0)
                        {
                            foreach (double multiplier in multipliers)
                            {
                                double frequency = decade * multiplier;
                                if (frequency <= nyquist) tickValues.Add(frequency);
                            }
                            if (decade > nyquist / 10.0) break;
                        }

                        double minLogFrequency = GetLogMinimumFrequency();
                        bool firstVisibleTick = true;
                        foreach (double frequency in tickValues)
                        {
                            if (frequency < minLogFrequency) continue;
                            double x = FrequencyToXRaw(frequency, plot, nyquist);
                            if (double.IsNaN(x) || x < plot.Left - 0.5 || x > plot.Right + 0.5) continue;
                            double snappedX = SnapPx(x, pixelsPerDip);
                            if (_showGrid) layer.DrawLine(gridPen, new Point(snappedX, plot.Top), new Point(snappedX, plot.Bottom));
                            // Anchor the first readable tick inward at the plot edge.
                            // This is especially important for 1024/2048 FFT, where
                            // the first usable bin is above 10 Hz.
                            labelCandidates.Add(Tuple.Create(x, FormatFrequency(frequency),
                                firstVisibleTick && _viewStart <= 0.0 ? 0.0 : 0.5, false));
                            firstVisibleTick = false;
                        }

                        if (_viewEnd >= 0.9999 && nyquist > minLogFrequency && !tickValues.Any(v => Math.Abs(v - nyquist) < 0.5))
                            labelCandidates.Add(Tuple.Create(plot.Right, FormatFrequency(nyquist), 1.0, true));
                    }

                    // Hide only colliding text labels, not their grid lines. Prefer the
                    // Nyquist endpoint label when it competes with the preceding tick.
                    // The first and last labels are anchored inward so they stay visible.
                    var acceptedLabels = new List<Tuple<double, string, double, bool, double, double>>();
                    double labelY = plot.Bottom + 7.0;
                    foreach (var candidate in labelCandidates.OrderBy(v => v.Item1))
                    {
                        FormattedText measure = MakeText(candidate.Item2, textBrush,
                            _fontSize - 1.0, axisWeight, pixelsPerDip);
                        double labelWidth = measure.Width;
                        double left = candidate.Item1 - labelWidth * candidate.Item3;
                        double right = left + labelWidth;
                        if (right > plot.Right)
                        {
                            right = plot.Right;
                            left = right - labelWidth;
                        }
                        if (left < plot.Left)
                        {
                            left = plot.Left;
                            right = left + labelWidth;
                        }

                        bool accepted = true;
                        while (acceptedLabels.Count > 0)
                        {
                            var previous = acceptedLabels[acceptedLabels.Count - 1];
                            if (left >= previous.Item6 + 7.0) break;
                            if (candidate.Item4 && !previous.Item4)
                            {
                                acceptedLabels.RemoveAt(acceptedLabels.Count - 1);
                                continue;
                            }
                            accepted = false;
                            break;
                        }
                        if (accepted)
                            acceptedLabels.Add(Tuple.Create(candidate.Item1, candidate.Item2,
                                candidate.Item3, candidate.Item4, left, right));
                    }

                    foreach (var label in acceptedLabels)
                    {
                        double anchor = label.Item3;
                        double x = label.Item1;
                        if (anchor == 0.0) x = label.Item5;
                        else if (anchor == 1.0) x = label.Item6;
                        DrawText(layer, label.Item2, x, labelY, textBrush,
                            _fontSize - 1.0, axisWeight, anchor == 0.0 ? 0.0 : (anchor == 1.0 ? 1.0 : 0.5), pixelsPerDip);
                    }
                }

                double halfPixel = 0.5 / pixelsPerDip;
                layer.DrawRectangle(null, borderPen, new Rect(plot.Left + halfPixel, plot.Top + halfPixel,
                    Math.Max(1.0, plot.Width - 2.0 * halfPixel), Math.Max(1.0, plot.Height - 2.0 * halfPixel)));
                FormattedText frequencyTitle = MakeText(_axisFrequencyLabel + " (Hz)", textBrush,
                    _fontSize - 1.0, axisWeight, pixelsPerDip);
                double frequencyTitleY = Math.Min(height - frequencyTitle.Height - 3.0,
                    plot.Bottom + 7.0 + Math.Ceiling(_fontSize * 1.35) + 7.0);
                DrawText(layer, _axisFrequencyLabel + " (Hz)", plot.Left + plot.Width * 0.5,
                    frequencyTitleY, textBrush, _fontSize - 1.0, axisWeight, 0.5, pixelsPerDip);
            }

            if (group.CanFreeze) group.Freeze();
            return group;
        }

        protected override void OnRender(DrawingContext dc)
        {
            base.OnRender(dc);
            DrawPlotContents(dc, VisualTreeHelper.GetDpi(this).PixelsPerDip, ActualWidth, ActualHeight, false);
        }

        // Export lays the chart out for the exact output size (1:1, no scaling) and
        // builds its own spectrum bitmap and axis drawing. It does not reuse the
        // window-sized bitmap. Text uses hinted glyphs; the cursor is never drawn.
        public void DrawForExport(DrawingContext dc, double pixelsPerDip, Size size)
        {
            if (dc == null) throw new ArgumentNullException("dc");
            bool previous = _crispText;
            _crispText = true;
            try { DrawPlotContents(dc, pixelsPerDip, size.Width, size.Height, true); }
            finally { _crispText = previous; }
        }

        private void DrawPlotContents(DrawingContext dc, double pixelsPerDip, double width, double height, bool export)
        {
            if (width <= 2 || height <= 2) return;

            Rect bounds = new Rect(0, 0, width, height);
            dc.PushClip(new RectangleGeometry(bounds));

            // An empty/cleared/loading view is intentionally a clean surface.
            // Do not draw axes, grid lines or an empty chart behind the drop hint.
            float[] values = GetSelectedSpectrum();
            if (values == null || values.Length <= 1 || _sampleRate <= 0 || _fftSize <= 0)
            {
                dc.Pop();
                return;
            }

            Rect plot = GetPlotRect(width, height);
            if (plot.Width <= 10 || plot.Height <= 10)
            {
                dc.Pop();
                return;
            }
            dc.DrawDrawing(export
                ? BuildStaticDrawing(width, height, plot, pixelsPerDip)
                : GetStaticDrawing(width, height, plot, pixelsPerDip));

            {
                double nyquist = _sampleRate * 0.5;
                Brush accentBrush = Theme.Brush("Accent");
                // Both the window and PNG export use the same per-pixel sampling
                // algorithm. Only the on-screen image is cached between cursor moves.
                WriteableBitmap curveBitmap = GetCurveBitmap(values, plot, nyquist,
                    pixelsPerDip, !export);
                dc.PushClip(new RectangleGeometry(plot));
                dc.DrawImage(curveBitmap, plot);
                dc.Pop();

                if (!export && !_panning && _cursorVisible && _cursorPoint.X >= plot.Left && _cursorPoint.X <= plot.Right)
                {
                    double cursorFrequency = XToFrequency(_cursorPoint.X, plot, nyquist);
                    double cursorLevel = GetSpectrumValueAtX(values, _cursorPoint.X,
                        plot, nyquist, pixelsPerDip);
                    double cursorY = LevelToY(cursorLevel, plot);
                    Pen cursorPen = new Pen(Theme.Brush("Text"), 1.0) { DashStyle = DashStyles.Dash };
                    Pen borderPen = new Pen(Theme.Brush("LineStrong"), 1.0);
                    if (cursorPen.CanFreeze) cursorPen.Freeze();
                    if (borderPen.CanFreeze) borderPen.Freeze();
                    dc.DrawLine(cursorPen, new Point(_cursorPoint.X, plot.Top), new Point(_cursorPoint.X, plot.Bottom));
                    if (cursorY >= plot.Top && cursorY <= plot.Bottom)
                    {
                        dc.DrawLine(cursorPen, new Point(plot.Left, cursorY), new Point(plot.Right, cursorY));
                        dc.DrawEllipse(accentBrush, borderPen, new Point(_cursorPoint.X, cursorY), 3.2, 3.2);
                    }
                }
            }

            dc.Pop();
        }

        private bool TryFindNearestPeak(float[] values, int centerBin,
                                        out double peakFrequency, out double peakLevel)
        {
            peakFrequency = 0.0;
            peakLevel = LevelMinDb;
            if (values == null || values.Length < 3 || centerBin <= 0) return false;

            // Search locally rather than reporting the global spectral maximum.
            // A 1/12-octave radius follows the Audacity-style "nearest peak" readout.
            int radius = Math.Max(3, (int)Math.Ceiling(centerBin * 0.0594630944));
            int first = Math.Max(1, centerBin - radius);
            int last = Math.Min(values.Length - 2, centerBin + radius);
            int best = -1;
            double bestDistance = double.PositiveInfinity;
            for (int i = first; i <= last; i++)
            {
                float current = values[i];
                if (current < values[i - 1] || current < values[i + 1] ||
                    (current == values[i - 1] && current == values[i + 1]))
                    continue;
                double distance = Math.Abs(Math.Log((double)i / centerBin));
                if (distance < bestDistance)
                {
                    best = i;
                    bestDistance = distance;
                }
            }
            if (best < 0) return false;

            // Parabolic interpolation in dB around the local maximum gives a smoother
            // readout than snapping strictly to an FFT bin. The displayed curve remains
            // the original averaged FFT data; this only refines the reported peak value.
            double left = values[best - 1];
            double center = values[best];
            double right = values[best + 1];
            double denominator = left - 2.0 * center + right;
            double offset = denominator < -1e-12
                ? 0.5 * (left - right) / denominator : 0.0;
            offset = Math.Max(-1.0, Math.Min(1.0, offset));
            peakLevel = center - 0.25 * (left - right) * offset;
            double fractionalBin = best + offset;
            peakFrequency = fractionalBin * _sampleRate / _fftSize;
            return peakFrequency > 0.0 && !double.IsNaN(peakFrequency) &&
                   !double.IsInfinity(peakFrequency) && !double.IsNaN(peakLevel) &&
                   !double.IsInfinity(peakLevel);
        }

        private void OnPlotMouseMove(object sender, MouseEventArgs e)
        {
            if (_leftDb == null || _rightDb == null || _sampleRate <= 0 || _fftSize <= 0) return;
            Point point = e.GetPosition(this);
            Rect plot = GetPlotRect();

            if (_panPending && !_panning)
            {
                double dx = point.X - _panOrigin.X;
                double dy = point.Y - _panOrigin.Y;
                bool freqZoomed = ZoomFactor > 1.0001;
                bool levelZoomed = LevelZoomFactor > 1.0001;
                bool horizontalStart = freqZoomed && Math.Abs(dx) >= PanStartThreshold &&
                                       (levelZoomed || Math.Abs(dx) >= Math.Abs(dy));
                bool verticalStart = levelZoomed && Math.Abs(dy) >= PanStartThreshold;
                if (horizontalStart || verticalStart)
                {
                    _panning = true;
                    Cursor = freqZoomed && levelZoomed ? Cursors.SizeAll
                        : (levelZoomed ? Cursors.SizeNS : Cursors.SizeWE);
                }
            }

            if (_panning)
            {
                bool viewChanged = false;
                bool levelMoved = false;
                if (ZoomFactor > 1.0001)
                {
                    double span = _viewEnd - _viewStart;
                    double start = _panViewStart - (point.X - _panOrigin.X) / Math.Max(1.0, plot.Width) * span;
                    start = Math.Max(0.0, Math.Min(1.0 - span, start));
                    if (Math.Abs(start - _viewStart) > 1e-12)
                    {
                        _viewStart = start;
                        _viewEnd = start + span;
                        viewChanged = true;
                    }
                }
                if (LevelZoomFactor > 1.0001)
                {
                    // Dragging the graph down moves the visible window up in level.
                    double levelSpan = _levelHi - _levelLo;
                    double hi = _panLevelHi + (point.Y - _panOrigin.Y) / Math.Max(1.0, plot.Height) * levelSpan;
                    hi = Math.Max(LevelMinDb + levelSpan, Math.Min(LevelMaxDb, hi));
                    if (Math.Abs(hi - _levelHi) > 1e-9)
                    {
                        _levelHi = hi;
                        _levelLo = hi - levelSpan;
                        viewChanged = true;
                        levelMoved = true;
                    }
                }
                if (viewChanged) InvalidateViewCaches();
                if (levelMoved) ZoomChanged?.Invoke();
                return;
            }

            UpdateCursorAt(point);
        }

        private void UpdateCursorAt(Point point)
        {
            if (_leftDb == null || _rightDb == null || _sampleRate <= 0 || _fftSize <= 0) return;
            Rect plot = GetPlotRect();
            if (point.X < plot.Left || point.X > plot.Right || point.Y < plot.Top || point.Y > plot.Bottom)
            {
                OnPlotMouseLeave(this, null);
                return;
            }
            double nyquist = _sampleRate * 0.5;
            double frequency = XToFrequency(point.X, plot, nyquist);
            float[] values = GetSelectedSpectrum();
            if (values == null || values.Length == 0) return;
            int bin = Math.Max(0, Math.Min(values.Length - 1,
                (int)Math.Round(frequency * _fftSize / _sampleRate)));
            double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            int pixelColumn = GetPixelColumn(point.X, plot, pixelsPerDip);
            double level = GetSpectrumValueAtX(values, point.X, plot, nyquist, pixelsPerDip);
            _cursorPoint = point;
            _cursorVisible = true;
            InvalidateVisual();
            if (pixelColumn != _lastCursorPixel)
            {
                _lastCursorPixel = pixelColumn;
                double peakFrequency, peakLevel;
                bool hasPeak = TryFindNearestPeak(values, bin, out peakFrequency, out peakLevel);
                CursorChanged?.Invoke(new FrequencyCursorReadout
                {
                    CursorFrequency = frequency,
                    CursorLevel = level,
                    HasPeak = hasPeak,
                    PeakFrequency = peakFrequency,
                    PeakLevel = peakLevel
                });
            }
        }

        private void OnPlotMouseLeave(object sender, MouseEventArgs e)
        {
            if (!_cursorVisible) return;
            _cursorVisible = false;
            _lastCursorPixel = -1;
            InvalidateVisual();
            CursorLeft?.Invoke();
        }
    }

// Shared launcher implementation: App
public class App : Application
    {
        [STAThread]
        public static void Main()
        {
            var app = new App();
            var window = new MainWindow();
            // An activated window spends its first moments on activation, and DWM can draw the
            // still empty (white) surface before WPF presents. Show first, activate after the first frame.
            window.ShowActivated = false;
            EventHandler activate = null;
            activate = (sender, args) =>
            {
                window.ContentRendered -= activate;
                window.Activate();
            };
            window.ContentRendered += activate;
            app.Run(window);
        }
    }

}
