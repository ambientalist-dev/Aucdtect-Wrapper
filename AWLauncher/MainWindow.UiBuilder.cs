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
    // MainWindow (partial): window layout, track list, Track information window and typography.
    public partial class MainWindow
    {
        private void BuildUi()
        {
            rootGrid = new Grid();
            rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            // Keyboard focus ring. WPF draws a FocusVisualStyle only for keyboard focus,
            // so mouse clicks stay clean while Tab navigation is clearly visible.
            var focusStyle = (Style)XamlReader.Parse(Theme.Xaml(@"
                <Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'>
                    <Setter Property='Control.Template'>
                        <Setter.Value>
                            <ControlTemplate>
                                <Rectangle Margin='-3' Stroke='$Accent$' StrokeThickness='2'
                                           RadiusX='5' RadiusY='5' SnapsToDevicePixels='True'
                                           IsHitTestVisible='False'/>
                            </ControlTemplate>
                        </Setter.Value>
                    </Setter>
                </Style>"));

            // Icon-toolbar keyboard focus uses the exact same 35-DIP translucent circle
            // as the pointer-hover state, rather than the rectangular focus adorner.
            var iconFocusStyle = (Style)XamlReader.Parse(Theme.Xaml(@"
                <Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'>
                    <Setter Property='Control.Template'>
                        <Setter.Value>
                            <ControlTemplate>
                                <Grid Background='Transparent' IsHitTestVisible='False'>
                                    <Ellipse Width='35' Height='35' Fill='$Text$' Opacity='0.065'
                                             HorizontalAlignment='Center' VerticalAlignment='Center'/>
                                </Grid>
                            </ControlTemplate>
                        </Setter.Value>
                    </Setter>
                </Style>"));

            // Shared button look: secondary (flat, hairline border) and primary (accent fill).
            // States: default, hover, pressed, keyboard focus, disabled.
            const string buttonXaml = @"
                <Style TargetType='Button' xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                       xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
                    <Setter Property='Background' Value='%bg%'/>
                    <Setter Property='Foreground' Value='%fg%'/>
                    <Setter Property='BorderBrush' Value='%border%'/>
                    <Setter Property='FontWeight' Value='%weight%'/>
                    <Setter Property='Template'>
                        <Setter.Value>
                            <ControlTemplate TargetType='Button'>
                                <Border x:Name='Bd' Background='{TemplateBinding Background}'
                                        BorderBrush='{TemplateBinding BorderBrush}'
                                        BorderThickness='1' CornerRadius='4' SnapsToDevicePixels='True'>
                                    <Grid ClipToBounds='True'>
                                        <Border x:Name='HoverOverlay' Background='%hover%' CornerRadius='3'
                                                Opacity='0' IsHitTestVisible='False'/>
                                        <Border x:Name='PressedOverlay' Background='%pressed%' CornerRadius='3'
                                                Opacity='0' IsHitTestVisible='False'/>
                                        <ContentPresenter Margin='{TemplateBinding Padding}'
                                                          HorizontalAlignment='Center' VerticalAlignment='Center'/>
                                    </Grid>
                                </Border>
                                <ControlTemplate.Triggers>
                                    <Trigger Property='IsMouseOver' Value='True'>
                                        <Trigger.EnterActions>
                                            <BeginStoryboard>
                                                <Storyboard>
                                                    <DoubleAnimation Storyboard.TargetName='HoverOverlay' Storyboard.TargetProperty='Opacity'
                                                                     To='1' Duration='0:0:0.13'>
                                                        <DoubleAnimation.EasingFunction><CubicEase EasingMode='EaseOut'/></DoubleAnimation.EasingFunction>
                                                    </DoubleAnimation>
                                                </Storyboard>
                                            </BeginStoryboard>
                                        </Trigger.EnterActions>
                                        <Trigger.ExitActions>
                                            <BeginStoryboard>
                                                <Storyboard>
                                                    <DoubleAnimation Storyboard.TargetName='HoverOverlay' Storyboard.TargetProperty='Opacity'
                                                                     To='0' Duration='0:0:0.13'>
                                                        <DoubleAnimation.EasingFunction><CubicEase EasingMode='EaseOut'/></DoubleAnimation.EasingFunction>
                                                    </DoubleAnimation>
                                                </Storyboard>
                                            </BeginStoryboard>
                                        </Trigger.ExitActions>
                                    </Trigger>
                                    <Trigger Property='IsPressed' Value='True'>
                                        <Trigger.EnterActions>
                                            <BeginStoryboard>
                                                <Storyboard>
                                                    <DoubleAnimation Storyboard.TargetName='PressedOverlay' Storyboard.TargetProperty='Opacity'
                                                                     To='1' Duration='0:0:0.13'>
                                                        <DoubleAnimation.EasingFunction><CubicEase EasingMode='EaseOut'/></DoubleAnimation.EasingFunction>
                                                    </DoubleAnimation>
                                                </Storyboard>
                                            </BeginStoryboard>
                                        </Trigger.EnterActions>
                                        <Trigger.ExitActions>
                                            <BeginStoryboard>
                                                <Storyboard>
                                                    <DoubleAnimation Storyboard.TargetName='PressedOverlay' Storyboard.TargetProperty='Opacity'
                                                                     To='0' Duration='0:0:0.13'>
                                                        <DoubleAnimation.EasingFunction><CubicEase EasingMode='EaseOut'/></DoubleAnimation.EasingFunction>
                                                    </DoubleAnimation>
                                                </Storyboard>
                                            </BeginStoryboard>
                                        </Trigger.ExitActions>
                                    </Trigger>
                                    <Trigger Property='IsEnabled' Value='False'>
                                        <Setter TargetName='Bd' Property='Opacity' Value='0.4'/>
                                    </Trigger>
                                </ControlTemplate.Triggers>
                            </ControlTemplate>
                        </Setter.Value>
                    </Setter>
                </Style>";

            Func<bool, Style> makeButtonStyle = primary =>
            {
                string xaml = buttonXaml
                    .Replace("%bg%",      primary ? "$Accent$"        : "$Raised$")
                    .Replace("%hover%",   primary ? "$AccentHover$"   : "$RaisedHover$")
                    .Replace("%pressed%", primary ? "$AccentPressed$" : "$RaisedPressed$")
                    .Replace("%border%",  primary ? "$Accent$"        : "$LineStrong$")
                    .Replace("%fg%",      primary ? "$AccentInk$"     : "$Text$")
                    .Replace("%weight%",  (primary || uiFontBold) ? "SemiBold" : "Normal");
                var style = (Style)XamlReader.Parse(Theme.Xaml(xaml));
                style.Setters.Add(new Setter(FrameworkElement.FocusVisualStyleProperty, focusStyle));
                return style;
            };
            var toolButtonStyle = makeButtonStyle(false);
            var primaryButtonStyle = makeButtonStyle(true);

            Func<string, double, Action, Style, Button> makeToolButton = (text, width, onClick, style) =>
            {
                var btn = new Button
                {
                    Content = text,
                    MinWidth = Math.Round(width * uiFontSize / 13.0), // grows with the font and the label
                    Padding = new Thickness(12, 0, 12, 0),
                    Height = ScaledControlHeight(32),
                    Margin = new Thickness(0, 0, 8, 0),
                    Style = style
                };
                btn.Click += (s2, e2) => onClick();
                return btn;
            };

            // Top bar: actions on the left, with one unified right-side group.
            // The 5.5 DIP right inset places the trailing More button below the native caption Close button.
            var topBar = new DockPanel { Margin = new Thickness(10, 10, 5.5, 10) };
            topBarPanel = topBar;

            // Run mode selector is the leftmost item in the unified right-side toolbar group.
            var modePanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                // Leave a small, deliberate gap before Clear. This moves the Mode block
                // slightly left while the three icon buttons remain anchored under the
                // native caption controls on the right.
                Margin = new Thickness(2, 0, 5.5, 0)
            };
            modeCombo = new ComboBox
            {
                Width = 200,
                Height = ScaledControlHeight(28),
                VerticalAlignment = VerticalAlignment.Center,
                Background = Theme.Brush("Raised"),
                Foreground = Theme.Brush("Text"),
                BorderBrush = Theme.Brush("LineStrong"),
                FocusVisualStyle = focusStyle,
                ToolTip = L("Normal: spectrograms for suspect tracks") + "\n" +
                          L("Spectrograms for all tracks: also for tracks that passed") + "\n" +
                          L("Spectrograms only: no auCDtect, no report") + "\n" +
                          L("Don't save files: results in this window only, no report") + "\n" +
                          L("auCDtect only: no spectrograms")
            };

            // Full ComboBox template: styling only the items left the dropdown popup light.
            var comboTemplate = (ControlTemplate)XamlReader.Parse(Theme.Xaml(@"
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
                                        <Grid ClipToBounds='True'>
                                            <Border x:Name='HoverSurface' Background='$RaisedHover$' CornerRadius='3'
                                                    Opacity='0' IsHitTestVisible='False'/>
                                            <Grid>
                                                <Grid.ColumnDefinitions>
                                                    <ColumnDefinition/>
                                                    <ColumnDefinition Width='22'/>
                                                </Grid.ColumnDefinitions>
                                                <TextBlock Grid.Column='1' Text='&#xE70D;' FontFamily='Segoe Fluent Icons, Segoe MDL2 Assets' FontSize='$ModeArrowFontSize$' FontWeight='Normal'
                                                           Foreground='$TextDim$'
                                                           HorizontalAlignment='Center' VerticalAlignment='Center'/>
                                            </Grid>
                                        </Grid>
                                    </Border>
                                    <ControlTemplate.Triggers>
                                        <Trigger Property='IsMouseOver' Value='True'>
                                            <Trigger.EnterActions><BeginStoryboard><Storyboard>
                                                <DoubleAnimation Storyboard.TargetName='HoverSurface' Storyboard.TargetProperty='Opacity'
                                                                 To='1' Duration='0:0:0.13'>
                                                    <DoubleAnimation.EasingFunction><CubicEase EasingMode='EaseOut'/></DoubleAnimation.EasingFunction>
                                                </DoubleAnimation>
                                            </Storyboard></BeginStoryboard></Trigger.EnterActions>
                                            <Trigger.ExitActions><BeginStoryboard><Storyboard>
                                                <DoubleAnimation Storyboard.TargetName='HoverSurface' Storyboard.TargetProperty='Opacity'
                                                                 To='0' Duration='0:0:0.13'>
                                                    <DoubleAnimation.EasingFunction><CubicEase EasingMode='EaseOut'/></DoubleAnimation.EasingFunction>
                                                </DoubleAnimation>
                                            </Storyboard></BeginStoryboard></Trigger.ExitActions>
                                        </Trigger>
                                        <Trigger Property='IsChecked' Value='True'>
                                            <Setter TargetName='Bd' Property='BorderBrush' Value='$Accent$'/>
                                        </Trigger>
                                    </ControlTemplate.Triggers>
                                </ControlTemplate>
                            </ToggleButton.Template>
                        </ToggleButton>
                        <ContentPresenter IsHitTestVisible='False'
                                          Content='{TemplateBinding SelectionBoxItem}'
                                          Margin='10,0,24,0'
                                          HorizontalAlignment='Left' VerticalAlignment='Center'/>
                        <Popup x:Name='Popup' Placement='Bottom' AllowsTransparency='True'
                               Focusable='False' PopupAnimation='None'
                               IsOpen='{TemplateBinding IsDropDownOpen}'>
                            <Border x:Name='PopupBox' RenderTransformOrigin='0.5,0'
                                    Background='$Surface$' BorderBrush='$LineStrong$' BorderThickness='1'
                                    CornerRadius='4' Padding='3' Margin='0,4,0,0'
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
                    ScaledFontSize(9).ToString(CultureInfo.InvariantCulture))); // same scaling as the Add arrow

            modeCombo.Template = comboTemplate;

            // ComboBoxItem template: no Foreground inversion on selection.
            var comboItemTemplate = (ControlTemplate)XamlReader.Parse(Theme.Xaml(@"
                <ControlTemplate TargetType='ComboBoxItem' xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                                  xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
                    <Border x:Name='ItemBorder' Background='Transparent' CornerRadius='3'>
                        <Grid>
                            <Border x:Name='HoverSurface' Background='$RaisedHover$' CornerRadius='3'
                                    Opacity='0' IsHitTestVisible='False'/>
                            <Border x:Name='SelectedSurface' Background='$AccentTint$' CornerRadius='3'
                                    Opacity='0' IsHitTestVisible='False'/>
                            <ContentPresenter Margin='8,5'/>
                        </Grid>
                    </Border>
                    <ControlTemplate.Triggers>
                        <Trigger Property='IsMouseOver' Value='True'>
                            <Trigger.EnterActions><BeginStoryboard><Storyboard>
                                <DoubleAnimation Storyboard.TargetName='HoverSurface' Storyboard.TargetProperty='Opacity'
                                                 To='1' Duration='0:0:0.13'>
                                    <DoubleAnimation.EasingFunction><CubicEase EasingMode='EaseOut'/></DoubleAnimation.EasingFunction>
                                </DoubleAnimation>
                            </Storyboard></BeginStoryboard></Trigger.EnterActions>
                            <Trigger.ExitActions><BeginStoryboard><Storyboard>
                                <DoubleAnimation Storyboard.TargetName='HoverSurface' Storyboard.TargetProperty='Opacity'
                                                 To='0' Duration='0:0:0.13'>
                                    <DoubleAnimation.EasingFunction><CubicEase EasingMode='EaseOut'/></DoubleAnimation.EasingFunction>
                                </DoubleAnimation>
                            </Storyboard></BeginStoryboard></Trigger.ExitActions>
                        </Trigger>
                        <Trigger Property='IsSelected' Value='True'>
                            <Trigger.EnterActions><BeginStoryboard><Storyboard>
                                <DoubleAnimation Storyboard.TargetName='SelectedSurface' Storyboard.TargetProperty='Opacity'
                                                 To='1' Duration='0:0:0.13'>
                                    <DoubleAnimation.EasingFunction><CubicEase EasingMode='EaseOut'/></DoubleAnimation.EasingFunction>
                                </DoubleAnimation>
                            </Storyboard></BeginStoryboard></Trigger.EnterActions>
                            <Trigger.ExitActions><BeginStoryboard><Storyboard>
                                <DoubleAnimation Storyboard.TargetName='SelectedSurface' Storyboard.TargetProperty='Opacity'
                                                 To='0' Duration='0:0:0.13'>
                                    <DoubleAnimation.EasingFunction><CubicEase EasingMode='EaseOut'/></DoubleAnimation.EasingFunction>
                                </DoubleAnimation>
                            </Storyboard></BeginStoryboard></Trigger.ExitActions>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>"));

            var comboBoxStyle = new Style(typeof(ComboBoxItem));
            comboBoxStyle.Setters.Add(new Setter(ComboBoxItem.TemplateProperty, comboItemTemplate));
            comboBoxStyle.Setters.Add(new Setter(ComboBoxItem.ForegroundProperty, Theme.Brush("Text")));

            modeCombo.ItemContainerStyle = comboBoxStyle;

            modeCombo.Items.Add(L("Normal"));
            modeCombo.Items.Add(L("Spectrograms for all tracks"));
            modeCombo.Items.Add(L("Spectrograms only (no report)"));
            modeCombo.Items.Add(L("Don't save files (no report)"));
            modeCombo.Items.Add(L("auCDtect only"));
            modeCombo.Width = ComboWidthFor(modeCombo.Items.Cast<string>(), 200);
            modeCombo.SelectedIndex = 0;
            modeCombo.SelectionChanged += ModeCombo_SelectionChanged;
            modePanel.Children.Add(modeCombo);

            // Top-bar utility glyphs: no border; the same subtle circular background is used
            // for pointer hover and keyboard focus. Glyph colour changes on hover/press.
            Func<string, string, double, string, Style> makeGlyphStyle = (glyph, glyphFontFamily, glyphSize, glyphWeight) =>
            {
                var glyphStyle = (Style)XamlReader.Parse(Theme.Xaml(@"
                    <Style TargetType='Button' xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                           xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
                        <Setter Property='Foreground' Value='$TextDim$'/>
                        <Setter Property='Template'>
                            <Setter.Value>
                                <ControlTemplate TargetType='Button'>
                                    <Grid Background='Transparent'>
                                        <Ellipse x:Name='HoverCircle' Width='35' Height='35'
                                                 Fill='$Text$' Opacity='0'
                                                 HorizontalAlignment='Center' VerticalAlignment='Center'
                                                 IsHitTestVisible='False'/>
                                        <Ellipse x:Name='PressCircle' Width='35' Height='35'
                                                 Fill='$Text$' Opacity='0'
                                                 HorizontalAlignment='Center' VerticalAlignment='Center'
                                                 IsHitTestVisible='False'/>
                                        <TextBlock x:Name='Glyph' Text='&#xE713;' FontSize='$GlyphSize$'
                                                   FontFamily='Segoe Fluent Icons, Segoe MDL2 Assets' FontWeight='$GlyphWeight$'
                                                   HorizontalAlignment='Center' VerticalAlignment='Center'
                                                   Foreground='$TextDim$' IsHitTestVisible='False'/>
                                        <TextBlock x:Name='HoverGlyph' Text='&#xE713;' FontSize='$GlyphSize$'
                                                   FontFamily='Segoe Fluent Icons, Segoe MDL2 Assets' FontWeight='$GlyphWeight$'
                                                   HorizontalAlignment='Center' VerticalAlignment='Center'
                                                   Foreground='$Text$' Opacity='0' IsHitTestVisible='False'/>
                                        <TextBlock x:Name='PressGlyph' Text='&#xE713;' FontSize='$GlyphSize$'
                                                   FontFamily='Segoe Fluent Icons, Segoe MDL2 Assets' FontWeight='$GlyphWeight$'
                                                   HorizontalAlignment='Center' VerticalAlignment='Center'
                                                   Foreground='$Accent$' Opacity='0' IsHitTestVisible='False'/>
                                    </Grid>
                                    <ControlTemplate.Triggers>
                                        <Trigger Property='IsMouseOver' Value='True'>
                                            <Trigger.EnterActions><BeginStoryboard><Storyboard>
                                                <DoubleAnimation Storyboard.TargetName='HoverCircle' Storyboard.TargetProperty='Opacity'
                                                                 To='0.065' Duration='0:0:0.13'>
                                                    <DoubleAnimation.EasingFunction><CubicEase EasingMode='EaseOut'/></DoubleAnimation.EasingFunction>
                                                </DoubleAnimation>
                                                <DoubleAnimation Storyboard.TargetName='HoverGlyph' Storyboard.TargetProperty='Opacity'
                                                                 To='1' Duration='0:0:0.13'>
                                                    <DoubleAnimation.EasingFunction><CubicEase EasingMode='EaseOut'/></DoubleAnimation.EasingFunction>
                                                </DoubleAnimation>
                                            </Storyboard></BeginStoryboard></Trigger.EnterActions>
                                            <Trigger.ExitActions><BeginStoryboard><Storyboard>
                                                <DoubleAnimation Storyboard.TargetName='HoverCircle' Storyboard.TargetProperty='Opacity'
                                                                 To='0' Duration='0:0:0.13'>
                                                    <DoubleAnimation.EasingFunction><CubicEase EasingMode='EaseOut'/></DoubleAnimation.EasingFunction>
                                                </DoubleAnimation>
                                                <DoubleAnimation Storyboard.TargetName='HoverGlyph' Storyboard.TargetProperty='Opacity'
                                                                 To='0' Duration='0:0:0.13'>
                                                    <DoubleAnimation.EasingFunction><CubicEase EasingMode='EaseOut'/></DoubleAnimation.EasingFunction>
                                                </DoubleAnimation>
                                            </Storyboard></BeginStoryboard></Trigger.ExitActions>
                                        </Trigger>
                                        <Trigger Property='IsPressed' Value='True'>
                                            <Trigger.EnterActions><BeginStoryboard><Storyboard>
                                                <DoubleAnimation Storyboard.TargetName='PressCircle' Storyboard.TargetProperty='Opacity'
                                                                 To='0.11' Duration='0:0:0.13'>
                                                    <DoubleAnimation.EasingFunction><CubicEase EasingMode='EaseOut'/></DoubleAnimation.EasingFunction>
                                                </DoubleAnimation>
                                                <DoubleAnimation Storyboard.TargetName='PressGlyph' Storyboard.TargetProperty='Opacity'
                                                                 To='1' Duration='0:0:0.13'>
                                                    <DoubleAnimation.EasingFunction><CubicEase EasingMode='EaseOut'/></DoubleAnimation.EasingFunction>
                                                </DoubleAnimation>
                                            </Storyboard></BeginStoryboard></Trigger.EnterActions>
                                            <Trigger.ExitActions><BeginStoryboard><Storyboard>
                                                <DoubleAnimation Storyboard.TargetName='PressCircle' Storyboard.TargetProperty='Opacity'
                                                                 To='0' Duration='0:0:0.13'>
                                                    <DoubleAnimation.EasingFunction><CubicEase EasingMode='EaseOut'/></DoubleAnimation.EasingFunction>
                                                </DoubleAnimation>
                                                <DoubleAnimation Storyboard.TargetName='PressGlyph' Storyboard.TargetProperty='Opacity'
                                                                 To='0' Duration='0:0:0.13'>
                                                    <DoubleAnimation.EasingFunction><CubicEase EasingMode='EaseOut'/></DoubleAnimation.EasingFunction>
                                                </DoubleAnimation>
                                            </Storyboard></BeginStoryboard></Trigger.ExitActions>
                                        </Trigger>
                                        <Trigger Property='IsEnabled' Value='False'>
                                            <Setter TargetName='Glyph' Property='Opacity' Value='0.4'/>
                                        </Trigger>
                                    </ControlTemplate.Triggers>
                                </ControlTemplate>
                            </Setter.Value>
                        </Setter>
                    </Style>").Replace("&#xE713;", glyph)
                      .Replace("Segoe Fluent Icons, Segoe MDL2 Assets", glyphFontFamily)
                      .Replace("$GlyphSize$", glyphSize.ToString(CultureInfo.InvariantCulture))
                      .Replace("$GlyphWeight$", glyphWeight));
                // Tab focus shows the same circular surface as IsMouseOver.
                glyphStyle.Setters.Add(new Setter(FrameworkElement.FocusVisualStyleProperty, iconFocusStyle));
                return glyphStyle;
            };
            // Dedicated vector ellipsis: three true circles stay round at every DPI/font setting.
            // Hover and dot colour transitions use the shared 130 ms interface motion.
            // Each button and its circular hover surface are exactly 35 DIP in both dimensions.
            Func<Style> makeEllipsisStyle = () =>
            {
                var style = (Style)XamlReader.Parse(Theme.Xaml(@"
                    <Style TargetType='Button' xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                           xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
                        <Setter Property='Foreground' Value='$TextDim$'/>
                        <Setter Property='Template'>
                            <Setter.Value>
                                <ControlTemplate TargetType='Button'>
                                    <Grid Background='Transparent'>
                                        <Grid.Resources>
                                            <SolidColorBrush x:Key='DotBrush' x:Name='DotBrushAnim' Color='$TextDim$'/>
                                        </Grid.Resources>
                                        <Ellipse x:Name='HoverCircle' Width='35' Height='35'
                                                 Fill='$Text$' Opacity='0'
                                                 HorizontalAlignment='Center' VerticalAlignment='Center'
                                                 IsHitTestVisible='False'/>
                                        <Ellipse x:Name='PressCircle' Width='35' Height='35'
                                                 Fill='$Text$' Opacity='0'
                                                 HorizontalAlignment='Center' VerticalAlignment='Center'
                                                 IsHitTestVisible='False'/>
                                        <StackPanel HorizontalAlignment='Center' VerticalAlignment='Center'>
                                            <Ellipse x:Name='DotTop' Width='2.8' Height='2.8'
                                                     Fill='{StaticResource DotBrush}' Margin='0,0,0,3.2'
                                                     IsHitTestVisible='False'/>
                                            <Ellipse x:Name='DotMiddle' Width='2.8' Height='2.8'
                                                     Fill='{StaticResource DotBrush}' Margin='0,0,0,3.2'
                                                     IsHitTestVisible='False'/>
                                            <Ellipse x:Name='DotBottom' Width='2.8' Height='2.8'
                                                     Fill='{StaticResource DotBrush}'
                                                     IsHitTestVisible='False'/>
                                        </StackPanel>
                                    </Grid>
                                    <ControlTemplate.Triggers>
                                        <Trigger Property='IsMouseOver' Value='True'>
                                            <Trigger.EnterActions>
                                                <BeginStoryboard>
                                                    <Storyboard>
                                                        <DoubleAnimation Storyboard.TargetName='HoverCircle' Storyboard.TargetProperty='Opacity'
                                                                         To='0.065' Duration='0:0:0.13'>
                                                            <DoubleAnimation.EasingFunction>
                                                                <CubicEase EasingMode='EaseOut'/>
                                                            </DoubleAnimation.EasingFunction>
                                                        </DoubleAnimation>
                                                        <ColorAnimation Storyboard.TargetName='DotBrushAnim' Storyboard.TargetProperty='Color'
                                                                        To='$Text$' Duration='0:0:0.13'>
                                                            <ColorAnimation.EasingFunction>
                                                                <CubicEase EasingMode='EaseOut'/>
                                                            </ColorAnimation.EasingFunction>
                                                        </ColorAnimation>
                                                    </Storyboard>
                                                </BeginStoryboard>
                                            </Trigger.EnterActions>
                                            <Trigger.ExitActions>
                                                <BeginStoryboard>
                                                    <Storyboard>
                                                        <DoubleAnimation Storyboard.TargetName='HoverCircle' Storyboard.TargetProperty='Opacity'
                                                                         To='0' Duration='0:0:0.13'>
                                                            <DoubleAnimation.EasingFunction>
                                                                <CubicEase EasingMode='EaseOut'/>
                                                            </DoubleAnimation.EasingFunction>
                                                        </DoubleAnimation>
                                                        <ColorAnimation Storyboard.TargetName='DotBrushAnim' Storyboard.TargetProperty='Color'
                                                                        To='$TextDim$' Duration='0:0:0.13'>
                                                            <ColorAnimation.EasingFunction>
                                                                <CubicEase EasingMode='EaseOut'/>
                                                            </ColorAnimation.EasingFunction>
                                                        </ColorAnimation>
                                                    </Storyboard>
                                                </BeginStoryboard>
                                            </Trigger.ExitActions>
                                        </Trigger>
                                        <!-- A second translucent layer brings the combined hover/press surface to about 0.11. -->
                                        <Trigger Property='IsPressed' Value='True'>
                                            <Setter TargetName='PressCircle' Property='Opacity' Value='0.048'/>
                                            <Setter TargetName='DotTop' Property='Fill' Value='$Accent$'/>
                                            <Setter TargetName='DotMiddle' Property='Fill' Value='$Accent$'/>
                                            <Setter TargetName='DotBottom' Property='Fill' Value='$Accent$'/>
                                        </Trigger>
                                        <Trigger Property='IsEnabled' Value='False'>
                                            <Setter TargetName='DotTop' Property='Opacity' Value='0.4'/>
                                            <Setter TargetName='DotMiddle' Property='Opacity' Value='0.4'/>
                                            <Setter TargetName='DotBottom' Property='Opacity' Value='0.4'/>
                                        </Trigger>
                                    </ControlTemplate.Triggers>
                                </ControlTemplate>
                            </Setter.Value>
                        </Setter>
                    </Style>"));
                // Tab focus shows the same circular surface as IsMouseOver.
                style.Setters.Add(new Setter(FrameworkElement.FocusVisualStyleProperty, iconFocusStyle));
                return style;
            };

            // The former Settings gear now opens the compact tools menu. Settings
            // remains the final row in that menu; its icon is shown there.
            var moreBtn = new Button
            {
                Width = ToolbarIconButtonWidth,
                Height = ScaledControlHeight(35),
                Margin = new Thickness(0),
                Style = makeEllipsisStyle(),
                FocusVisualStyle = iconFocusStyle,
                ToolTip = L("More options")
            };
            System.Windows.Automation.AutomationProperties.SetName(moreBtn, L("More options"));

            // Add popup menu: flat rows on the same surface as the mode dropdown.
            var iconFont = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
            var menuItemStyle = (Style)XamlReader.Parse(Theme.Xaml(@"
                <Style TargetType='Button' xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                       xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
                    <Setter Property='Foreground' Value='$Text$'/>
                    <Setter Property='Template'>
                        <Setter.Value>
                            <ControlTemplate TargetType='Button'>
                                <Border x:Name='Bd' Background='Transparent' CornerRadius='3'
                                        SnapsToDevicePixels='True'>
                                    <Grid>
                                        <Border x:Name='HoverSurface' Background='$RaisedHover$' CornerRadius='3'
                                                Opacity='0' IsHitTestVisible='False'/>
                                        <ContentPresenter Margin='10,6' HorizontalAlignment='Left' VerticalAlignment='Center'/>
                                    </Grid>
                                </Border>
                                <ControlTemplate.Triggers>
                                    <Trigger Property='IsMouseOver' Value='True'>
                                        <Trigger.EnterActions><BeginStoryboard><Storyboard>
                                            <DoubleAnimation Storyboard.TargetName='HoverSurface' Storyboard.TargetProperty='Opacity'
                                                             To='1' Duration='0:0:0.13'>
                                                <DoubleAnimation.EasingFunction><CubicEase EasingMode='EaseOut'/></DoubleAnimation.EasingFunction>
                                            </DoubleAnimation>
                                        </Storyboard></BeginStoryboard></Trigger.EnterActions>
                                        <Trigger.ExitActions><BeginStoryboard><Storyboard>
                                            <DoubleAnimation Storyboard.TargetName='HoverSurface' Storyboard.TargetProperty='Opacity'
                                                             To='0' Duration='0:0:0.13'>
                                                <DoubleAnimation.EasingFunction><CubicEase EasingMode='EaseOut'/></DoubleAnimation.EasingFunction>
                                            </DoubleAnimation>
                                        </Storyboard></BeginStoryboard></Trigger.ExitActions>
                                    </Trigger>
                                    <Trigger Property='IsEnabled' Value='False'>
                                        <Setter TargetName='Bd' Property='Opacity' Value='0.4'/>
                                    </Trigger>
                                </ControlTemplate.Triggers>
                            </ControlTemplate>
                        </Setter.Value>
                    </Setter>
                </Style>"));
            menuItemStyle.Setters.Add(new Setter(FrameworkElement.FocusVisualStyleProperty, focusStyle));

            Func<UIElement, StackPanel, Popup> makeMenu = (target, rows) =>
            {
                var popup = new Popup
                {
                    PlacementTarget = target,
                    Placement = PlacementMode.Bottom,
                    StaysOpen = false,
                    AllowsTransparency = true,
                    PopupAnimation = PopupAnimation.None
                };
                var box = new Border
                {
                    Background = Theme.Brush("Surface"),
                    BorderBrush = Theme.Brush("LineStrong"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(3),
                    Margin = new Thickness(0, 4, 0, 0),
                    MinWidth = Math.Round(150 * uiFontSize / 13.0),
                    // Popup content lives in a separate WPF visual tree. Set inherited
                    // typography locally so its first measure is identical to later opens.
                    Child = rows
                };
                TextElement.SetFontFamily(box, new FontFamily(uiFontFamily));
                TextElement.SetFontSize(box, uiFontSize);
                TextElement.SetFontWeight(box, uiFontBold ? FontWeights.SemiBold : FontWeights.Normal);
                TextElement.SetFontFamily(rows, new FontFamily(uiFontFamily));
                TextElement.SetFontSize(rows, uiFontSize);
                TextElement.SetFontWeight(rows, uiFontBold ? FontWeights.SemiBold : FontWeights.Normal);
                box.PreviewKeyDown += (s2, e2) =>
                {
                    if (e2.Key == Key.Escape) { popup.IsOpen = false; e2.Handled = true; }
                };
                popup.Child = box;
                // Short fade-in on open (same as the ComboBox lists). Opacity only: no scaling,
                // so the text never gets resampled/blurred while the menu appears.
                popup.Opened += (s2, e2) =>
                {
                    box.BeginAnimation(UIElement.OpacityProperty,
                        new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(UiMotion.Ms))
                        {
                            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                            FillBehavior = FillBehavior.HoldEnd
                        });
                };
                // Restore the base value after closing; toggleMenu sets it to zero before
                // the next open, so the Popup is never displayed for a frame at full opacity.
                popup.Closed += (s2, e2) =>
                {
                    box.BeginAnimation(UIElement.OpacityProperty, null);
                    box.Opacity = 1.0;
                    popup.Tag = Environment.TickCount;
                };
                return popup;
            };

            Action<Popup, FrameworkElement, bool> toggleMenu = (popup, target, alignRight) =>
            {
                if (popup.IsOpen) { popup.IsOpen = false; return; }
                if (popup.Tag is int closedAt && unchecked(Environment.TickCount - closedAt) < 300) return;
                var box = (FrameworkElement)popup.Child;
                // Measure with the final, explicit menu typography before opening the
                // Popup. Lock the measured width so PopupRoot cannot resize it on the
                // first attachment and invalidate the right-alignment offset.
                box.Width = double.NaN;
                box.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                double stableWidth = Math.Ceiling(box.DesiredSize.Width);
                box.Width = stableWidth;
                box.Measure(new Size(stableWidth, double.PositiveInfinity));
                popup.HorizontalOffset = alignRight ? target.ActualWidth - stableWidth : 0;
                // Start transparent before PopupRoot is shown. Setting Opacity only in Opened
                // can allow a fully opaque first frame before the fade is attached.
                box.BeginAnimation(UIElement.OpacityProperty, null);
                box.Opacity = 0.0;
                popup.IsOpen = true;
            };

            Func<Popup, string, string, Action, Button> makeMenuItem = (popup, glyph, text, onClick) =>
            {
                var content = new StackPanel
                {
                    Orientation = Orientation.Horizontal
                };
                TextElement.SetFontFamily(content, new FontFamily(uiFontFamily));
                TextElement.SetFontSize(content, uiFontSize);
                TextElement.SetFontWeight(content, uiFontBold ? FontWeights.SemiBold : FontWeights.Normal);
                content.Children.Add(new TextBlock
                {
                    Text = glyph,
                    FontFamily = iconFont,
                    FontWeight = FontWeights.Normal,
                    FontSize = ScaledFontSize(14),
                    Width = 20,
                    VerticalAlignment = VerticalAlignment.Center
                });
                content.Children.Add(new TextBlock
                {
                    Text = text,
                    FontFamily = new FontFamily(uiFontFamily),
                    FontSize = uiFontSize,
                    FontWeight = uiFontBold ? FontWeights.SemiBold : FontWeights.Normal,
                    Margin = new Thickness(8, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center
                });
                var item = new Button
                {
                    Content = content,
                    Style = menuItemStyle,
                    FontFamily = new FontFamily(uiFontFamily),
                    FontSize = uiFontSize,
                    FontWeight = uiFontBold ? FontWeights.SemiBold : FontWeights.Normal,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch
                };
                item.Click += (s2, e2) =>
                {
                    popup.IsOpen = false;
                    onClick();
                };
                return item;
            };

            var moreRows = new StackPanel();
            var moreMenuPopup = makeMenu(moreBtn, moreRows);
            // Keep the Real-Time Preview action first, followed by Frequency Analysis.
            Button moreSpectrogramItem = makeMenuItem(moreMenuPopup, "\uE8B9", L("View spectrogram"),
                () => OpenSpectrogramMode());
            Button moreFrequencyItem = makeMenuItem(moreMenuPopup, "\uE9D2", L("Frequency analysis"),
                () => OpenFrequencyAnalysis((string)null));
            moreRows.Children.Add(moreSpectrogramItem);
            moreRows.Children.Add(moreFrequencyItem);
            moreRows.Children.Add(new Border
            {
                Height = 1,
                Background = Theme.Brush("Line"),
                Margin = new Thickness(7, 4, 7, 4)
            });
            moreRows.Children.Add(makeMenuItem(moreMenuPopup, "\uE713", L("Settings"),
                () => ShowSettingsDialog()));
            moreRows.Children.Add(new Border
            {
                Height = 1,
                Background = Theme.Brush("Line"),
                Margin = new Thickness(7, 4, 7, 4)
            });
            moreRows.Children.Add(makeMenuItem(moreMenuPopup, "\uE946", L("Info"),
                () => ShowLicenseNotice()));
            moreBtn.Click += (s2, e2) =>
            {
                // Same rule as the track context menu: both tools are greyed out while an analysis runs.
                bool toolsAvailable = !isRunning && !preparingInputs;
                moreSpectrogramItem.IsEnabled = toolsAvailable;
                moreFrequencyItem.IsEnabled = toolsAvailable;
                toggleMenu(moreMenuPopup, moreBtn, true);
            };

            // Clear list and Save log remain available as icons beside the More menu.
            clearIconBtn = new Button
            {
                Width = ToolbarIconButtonWidth,
                Height = ScaledControlHeight(35),
                // The 35 DIP hit target matches the 35 DIP circular hover surface exactly.
                // Adjacent toolbar buttons therefore have a 35 DIP centre pitch.
                Margin = new Thickness(0),
                Style = makeGlyphStyle("&#xE74D;", "Segoe Fluent Icons, Segoe MDL2 Assets", 17, "Normal"),
                FocusVisualStyle = iconFocusStyle,
                ToolTip = L("Clear list") + " (Del)"
            };
            System.Windows.Automation.AutomationProperties.SetName(clearIconBtn, L("Clear list"));
            clearIconBtn.Click += (s2, e2) => ClearResults();
            saveIconBtn = new Button
            {
                Width = ToolbarIconButtonWidth,
                Height = ScaledControlHeight(35),
                Margin = new Thickness(0),
                Style = makeGlyphStyle("&#xE74E;", "Segoe Fluent Icons, Segoe MDL2 Assets", 17, "Normal"),
                FocusVisualStyle = iconFocusStyle,
                ToolTip = L("Save log") + " (Ctrl+S)"
            };
            System.Windows.Automation.AutomationProperties.SetName(saveIconBtn, L("Save log"));
            saveIconBtn.Click += (s2, e2) => SaveLog();
            // One measured group fixes the order and spacing in a single place:
            // Mode | Clear | Save | More. More is the trailing control, directly below
            // the native title-bar Close button. Each icon has a 35 DIP circular hit area.
            toolbarRightGroup = new StackPanel { Orientation = Orientation.Horizontal };
            toolbarRightGroup.Children.Add(modePanel);
            toolbarRightGroup.Children.Add(clearIconBtn);
            toolbarRightGroup.Children.Add(saveIconBtn);
            toolbarRightGroup.Children.Add(moreBtn);
            DockPanel.SetDock(toolbarRightGroup, Dock.Right);
            topBar.Children.Add(toolbarRightGroup);

            var actionsPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };
            // Button with an icon glyph in front of the label (and an optional chevron after it).
            Func<string, string, bool, double, Button> makeIconButton = (glyph, text, chevron, width) =>
            {
                var content = new StackPanel { Orientation = Orientation.Horizontal };
                content.Children.Add(new TextBlock
                {
                    Text = glyph,
                    FontFamily = iconFont,
                    FontWeight = FontWeights.Normal,
                    FontSize = ScaledFontSize(13),
                    Margin = new Thickness(0, 0, 8, 0),
                    VerticalAlignment = VerticalAlignment.Center
                });
                content.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
                if (chevron)
                    content.Children.Add(new TextBlock
                    {
                        Text = "\uE70D",
                        FontFamily = iconFont,
                        FontWeight = FontWeights.Normal,
                        FontSize = ScaledFontSize(9),
                        Margin = new Thickness(8, 1, 0, 0),
                        VerticalAlignment = VerticalAlignment.Center
                    });
                return new Button
                {
                    Content = content,
                    MinWidth = Math.Round(width * uiFontSize / 13.0),
                    Padding = new Thickness(12, 0, 12, 0),
                    Height = ScaledControlHeight(32),
                    Margin = new Thickness(0, 0, 8, 0),
                    Style = toolButtonStyle
                };
            };

            addBtn = makeIconButton("\uE710", L("Add"), true, 80);
            var addRows = new StackPanel();
            addMenuPopup = makeMenu(addBtn, addRows);
            addRows.Children.Add(makeMenuItem(addMenuPopup, "\uE8B7", L("Folder..."), () => AddFolder()));
            addRows.Children.Add(makeMenuItem(addMenuPopup, "\uE8C8", L("Files..."), () => AddFiles()));
            addBtn.ToolTip = L("Add") + " (Ctrl+O: files, Ctrl+Shift+O: folder)";
            addBtn.Click += (s2, e2) => toggleMenu(addMenuPopup, addBtn, false);

            // One button for both actions. Idle: wide button, play glyph + "Start analysis". Running: the play glyph
            // turns into the stop glyph (rotate + scale + fade) while the button shrinks into a square (label wipes
            // away, corners stay 4); the border and the glyph turn red. Tooltip carries the text.
            var runTemplate = (ControlTemplate)XamlReader.Parse(Theme.Xaml(@"
                <ControlTemplate TargetType='Button'
                                 xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                                 xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
                    <Grid SnapsToDevicePixels='True'>
                        <Border x:Name='Bd' Background='{TemplateBinding Background}'
                                BorderBrush='{TemplateBinding BorderBrush}'
                                BorderThickness='1' CornerRadius='4'/>
                        <Border x:Name='Ov' Background='$Text$' CornerRadius='4' Opacity='0' IsHitTestVisible='False'/>
                        <Border x:Name='PressOv' Background='$Text$' CornerRadius='4' Opacity='0' IsHitTestVisible='False'/>
                        <ContentPresenter x:Name='Cp' Margin='{TemplateBinding Padding}'
                                          HorizontalAlignment='Center' VerticalAlignment='Center'/>
                    </Grid>
                    <ControlTemplate.Triggers>
                        <Trigger Property='IsMouseOver' Value='True'>
                            <Trigger.EnterActions><BeginStoryboard><Storyboard>
                                <DoubleAnimation Storyboard.TargetName='Ov' Storyboard.TargetProperty='Opacity'
                                                 To='0.08' Duration='0:0:0.13'>
                                    <DoubleAnimation.EasingFunction><CubicEase EasingMode='EaseOut'/></DoubleAnimation.EasingFunction>
                                </DoubleAnimation>
                            </Storyboard></BeginStoryboard></Trigger.EnterActions>
                            <Trigger.ExitActions><BeginStoryboard><Storyboard>
                                <DoubleAnimation Storyboard.TargetName='Ov' Storyboard.TargetProperty='Opacity'
                                                 To='0' Duration='0:0:0.13'>
                                    <DoubleAnimation.EasingFunction><CubicEase EasingMode='EaseOut'/></DoubleAnimation.EasingFunction>
                                </DoubleAnimation>
                            </Storyboard></BeginStoryboard></Trigger.ExitActions>
                        </Trigger>
                        <Trigger Property='IsPressed' Value='True'>
                            <Trigger.EnterActions><BeginStoryboard><Storyboard>
                                <DoubleAnimation Storyboard.TargetName='PressOv' Storyboard.TargetProperty='Opacity'
                                                 To='0.16' Duration='0:0:0.13'>
                                    <DoubleAnimation.EasingFunction><CubicEase EasingMode='EaseOut'/></DoubleAnimation.EasingFunction>
                                </DoubleAnimation>
                            </Storyboard></BeginStoryboard></Trigger.EnterActions>
                            <Trigger.ExitActions><BeginStoryboard><Storyboard>
                                <DoubleAnimation Storyboard.TargetName='PressOv' Storyboard.TargetProperty='Opacity'
                                                 To='0' Duration='0:0:0.13'>
                                    <DoubleAnimation.EasingFunction><CubicEase EasingMode='EaseOut'/></DoubleAnimation.EasingFunction>
                                </DoubleAnimation>
                            </Storyboard></BeginStoryboard></Trigger.ExitActions>
                        </Trigger>
                        <Trigger Property='IsEnabled' Value='False'>
                            <Setter TargetName='Bd' Property='Opacity' Value='0.4'/>
                            <Setter TargetName='Cp' Property='Opacity' Value='0.4'/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>"));

            // Both symbols are drawn as filled shapes instead of font glyphs: glyph side bearings and line height
            // put them a pixel or two off-center in the button, and the outline glyphs looked thin next to the label.
            // Even sizes keep them on whole pixels. The fill follows the button's foreground colour (see runFgBrush).
            double runScale = uiFontSize / 13.0;
            double playWidth = 2 * Math.Round(4 * runScale); // 8 px at the default size
            var playGroup = new TransformGroup();
            playGroup.Children.Add(new ScaleTransform(1, 1));
            playGroup.Children.Add(new RotateTransform(0));
            runPlayIcon = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse("M0,0 L1,0.5 L0,1 Z"),
                Stretch = Stretch.Fill,
                Width = playWidth,
                Height = 2 * Math.Round(5 * runScale),
                StrokeThickness = 1.5, // with round joins: softens the corners to match the stop square
                StrokeLineJoin = PenLineJoin.Round,
                HorizontalAlignment = HorizontalAlignment.Left, // flush with the box's left edge (see iconBoxWidth)
                VerticalAlignment = VerticalAlignment.Center,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = playGroup,
                Opacity = 1
            };
            double stopSide = 2 * Math.Round(5 * runScale); // 10 px at the default size
            // The icon box is as wide as the stop square (a child wider than its box would be clipped), and the play
            // triangle sits at its left edge. The box's right margin is reduced by the width difference, so the idle
            // button's left padding, the icon-to-label gap (8 px) and the right padding come out even, like on Open report.
            double iconBoxWidth = stopSide;
            runIconGap = 8 - (iconBoxWidth - playWidth);
            var stopGroup = new TransformGroup();
            stopGroup.Children.Add(new ScaleTransform(0.3, 0.3));
            stopGroup.Children.Add(new RotateTransform(-90));
            runStopIcon = new Border
            {
                Width = stopSide,
                Height = stopSide,
                CornerRadius = new CornerRadius(1.5),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = stopGroup,
                Opacity = 0,
                SnapsToDevicePixels = true
            };
            runStartLabel = new TextBlock { Text = L("Start analysis"), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left };

            runIconBox = new Grid
            {
                Width = iconBoxWidth,
                Height = stopSide,
                Margin = new Thickness(0, 0, runIconGap, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            runIconBox.Children.Add(runPlayIcon);
            runIconBox.Children.Add(runStopIcon);
            // Clipped so the label is wiped away (not just faded) while the button shrinks.
            runLabelBox = new Grid { VerticalAlignment = VerticalAlignment.Center, ClipToBounds = true };
            runLabelBox.Children.Add(runStartLabel);
            var runContent = new StackPanel { Orientation = Orientation.Horizontal };
            runContent.Children.Add(runIconBox);
            runContent.Children.Add(runLabelBox);

            runBgBrush = new SolidColorBrush(Theme.Brush("Raised").Color);
            runBorderBrush = new SolidColorBrush(Theme.Brush("LineStrong").Color);
            runFgBrush = new SolidColorBrush(Theme.Brush("Text").Color);
            runStopIcon.Background = runFgBrush; // the stop square fill follows the button's foreground colour
            runPlayIcon.Fill = runFgBrush;
            runPlayIcon.Stroke = runFgBrush;
            runLook = RunLook.Unset;
            runShowsStop = false;
            runStoppingShown = false;
            runIdleWidth = 0;
            runLabelWidth = 0;

            // Unlike Open report, Start analysis contains both an icon and a longer label.
            // A fixed 130 px minimum can be narrower than that content, so it eats into
            // the nominal 12 px side padding and makes the right inset look smaller.
            // Measure the actual label in the button's SemiBold typeface and leave the
            // same 12 px padding on both sides, regardless of language or font size.
            var runLabelTypeface = new Typeface(new FontFamily(uiFontFamily), FontStyles.Normal,
                                                FontWeights.SemiBold, FontStretches.Normal);
            double runDpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            var runLabelMeasure = new FormattedText(L("Start analysis"), CultureInfo.CurrentUICulture,
                                                    FlowDirection.LeftToRight, runLabelTypeface,
                                                    uiFontSize, Brushes.Black, runDpi);
            double runContentWidth = iconBoxWidth + runIconGap + runLabelMeasure.WidthIncludingTrailingWhitespace;
            runIdleMinWidth = Math.Max(
                Math.Round(130 * uiFontSize / 13.0),
                Math.Ceiling(runContentWidth + 24 + 2)); // content + 12 px on each side + 1 px borders

            startBtn = new Button
            {
                Content = runContent,
                Template = runTemplate,
                Background = runBgBrush,
                BorderBrush = runBorderBrush,
                Foreground = runFgBrush,
                FontWeight = FontWeights.SemiBold,
                FocusVisualStyle = focusStyle,
                MinWidth = runIdleMinWidth,
                Padding = new Thickness(12, 0, 12, 0),
                Height = ScaledControlHeight(32),
                Margin = new Thickness(0, 0, 8, 0)
            };
            startBtn.Click += (s2, e2) =>
            {
                if (isRunning) StopRun();
                else StartAnalysisClick();
            };

            actionsPanel.Children.Add(addBtn);
            actionsPanel.Children.Add(startBtn);
            topBar.Children.Add(actionsPanel);

            // Check box look for the settings dialog.
            var checkBoxStyle = (Style)XamlReader.Parse(Theme.Xaml(@"
                <Style TargetType='CheckBox' xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                       xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
                    <Setter Property='Foreground' Value='$Text$'/>
                    <Setter Property='Template'>
                        <Setter.Value>
                            <ControlTemplate TargetType='CheckBox'>
                                <StackPanel Orientation='Horizontal' Background='Transparent'>
                                    <Border x:Name='Box' Width='16' Height='16' CornerRadius='3'
                                            Background='$Bg$' BorderBrush='$LineStrong$' BorderThickness='1'
                                            VerticalAlignment='Center' SnapsToDevicePixels='True'>
                                        <Path x:Name='Tick' Data='M3.5,8 L6.5,11 L12,4.5'
                                              Stroke='$AccentInk$' StrokeThickness='1.8'
                                              StrokeStartLineCap='Round' StrokeEndLineCap='Round'
                                              StrokeLineJoin='Round' Visibility='Collapsed'/>
                                    </Border>
                                    <ContentPresenter Margin='8,0,0,0' VerticalAlignment='Center'/>
                                </StackPanel>
                                <ControlTemplate.Triggers>
                                    <Trigger Property='IsMouseOver' Value='True'>
                                        <Setter TargetName='Box' Property='BorderBrush' Value='$TextFaint$'/>
                                    </Trigger>
                                    <Trigger Property='IsChecked' Value='True'>
                                        <Setter TargetName='Box' Property='Background' Value='$Accent$'/>
                                        <Setter TargetName='Box' Property='BorderBrush' Value='$Accent$'/>
                                        <Setter TargetName='Tick' Property='Visibility' Value='Visible'/>
                                    </Trigger>
                                    <Trigger Property='IsEnabled' Value='False'>
                                        <Setter Property='Opacity' Value='0.4'/>
                                    </Trigger>
                                </ControlTemplate.Triggers>
                            </ControlTemplate>
                        </Setter.Value>
                    </Setter>
                </Style>"));
            checkBoxStyle.Setters.Add(new Setter(FrameworkElement.FocusVisualStyleProperty, focusStyle));

            dialogCheckBoxStyle = checkBoxStyle;
            dialogButtonStyle = toolButtonStyle;
            dialogPrimaryButtonStyle = primaryButtonStyle;
            dialogFocusStyle = focusStyle;

            Grid.SetRow(topBar, 0);
            rootGrid.Children.Add(topBar);

            var topDivider = new Border
            {
                Height = 1,
                Background = Theme.Brush("Line"),
                VerticalAlignment = VerticalAlignment.Bottom
            };
            Grid.SetRow(topDivider, 0);
            rootGrid.Children.Add(topDivider);

            // ListView
            listView = BuildTrackListView();
            listView.Margin = new Thickness(10, 10, 10, 0);
            Grid.SetRow(listView, 1);
            rootGrid.Children.Add(listView);

            // Drop hint
            dropHint = new TextBlock
            {
                Text = L("Drop a folder or audio files here"),
                FontSize = ScaledFontSize(18),
                Foreground = Theme.Brush("TextDim"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false
            };
            Grid.SetRow(dropHint, 1);
            rootGrid.Children.Add(dropHint);

            // Plain ring: a faint full circle with a brighter arc running around it (animated while visible).
            busySpinnerRotate = new RotateTransform(0);
            busySpinner = new Grid
            {
                Width = 18,
                Height = 18,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
                // The window snaps everything to whole pixels, which makes thin curves jagged; the ring opts out.
                UseLayoutRounding = false,
                SnapsToDevicePixels = false,
                Visibility = Visibility.Collapsed
            };
            busySpinner.Children.Add(new System.Windows.Shapes.Ellipse
            {
                Stroke = Theme.Brush("Line"),
                StrokeThickness = 2
            });
            busySpinner.Children.Add(new System.Windows.Shapes.Ellipse
            {
                Stroke = Theme.Brush("Highlight"),
                StrokeThickness = 2,
                StrokeDashCap = PenLineCap.Round,
                // Dash lengths are in stroke widths: the circle's length is pi * (18 - 2) / 2 = about 25, the arc is about 3/4 of it.
                StrokeDashArray = new DoubleCollection { 18, 100 },
                RenderTransform = busySpinnerRotate,
                RenderTransformOrigin = new Point(0.5, 0.5)
            });
            Grid.SetRow(busySpinner, 1);
            rootGrid.Children.Add(busySpinner);

            // Drop overlay
            dropOverlay = new Border
            {
                Background = Theme.Brush("HighlightTint"),
                BorderBrush = Theme.Brush("Highlight"),
                BorderThickness = new Thickness(2),
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false
            };
            Grid.SetRow(dropOverlay, 1);
            rootGrid.Children.Add(dropOverlay);

            // Bottom bar with stats, spectrogram count, and Open report button
            var bottomBar = new Grid
            {
                Margin = new Thickness(16, 8, 10, 8),
                Height = ScaledControlHeight(32)
            };
            bottomBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });                       // time (leftmost)
            bottomBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });                       // stats: always its full width, never clipped
            bottomBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // PNG count: takes what is left, right-aligned
            bottomBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });                       // Open report

            // Stats text (left)
            statsText = new TextBlock
            {
                FontFamily = new FontFamily("Consolas"),
                Foreground = Theme.Brush("Text"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0),
                Visibility = Visibility.Collapsed
            };
            Grid.SetColumn(statsText, 1);
            bottomBar.Children.Add(statsText);

            // Time block: a small rounded plate with three independent parts - clock icon,
            // thin vertical divider and digital timer. The plate is a Grid with fixed columns:
            //   [ icon section: TimeIconSectionWidth | divider | timer section: TimeValueSectionWidth ]
            // The divider therefore sits at a fixed x from the plate's inner left edge whatever the
            // font size, the icon size or the timer text are. The icon is centred in its section and
            // the timer is right-aligned in its section; ApplyTimeGeometry() derives the timer's
            // right inset from the icon's actual visible left inset.
            timeIcon = new System.Windows.Shapes.Path
            {
                Stretch = Stretch.None,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(timeIcon, 0);

            timeDivider = new Border
            {
                // Same family as the icon's idle colour, dimmed: clearly readable on every theme
                // (the plate border colour was almost the plate background) but still unobtrusive.
                Background = Theme.Brush("TextFaint"),
                Opacity = 0.4,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                SnapsToDevicePixels = true
            };
            Grid.SetColumn(timeDivider, 1);

            timeValue = new TextBlock
            {
                FontFamily = new FontFamily("Consolas"),
                FontSize = ScaledFontSize(13),
                FontWeight = FontWeights.SemiBold,
                TextAlignment = TextAlignment.Right,
                TextWrapping = TextWrapping.NoWrap,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            timeValue.Inlines.Add(timeRun);
            Grid.SetColumn(timeValue, 2);

            timeDividerColumn = new ColumnDefinition { Width = new GridLength(1) };
            var timeGrid = new Grid { UseLayoutRounding = true, SnapsToDevicePixels = true };
            timeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(TimeIconSectionWidth) });
            timeGrid.ColumnDefinitions.Add(timeDividerColumn);
            timeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(TimeValueSectionWidth) });
            timeGrid.Children.Add(timeIcon);
            timeGrid.Children.Add(timeDivider);
            timeGrid.Children.Add(timeValue);
            timeBox = new Border
            {
                Background = Theme.Brush("Raised"),
                BorderBrush = Theme.Brush("Line"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Height = ScaledControlHeight(26),
                Margin = new Thickness(0, 0, 16, 0),
                VerticalAlignment = VerticalAlignment.Center,
                UseLayoutRounding = true,
                SnapsToDevicePixels = true,
                Child = timeGrid,
                Visibility = Visibility.Collapsed
            };
            ApplyTimeGeometry();
            // Before the window is shown WPF may report the system DPI instead of the monitor's: recompute once loaded.
            timeBox.Loaded += (s2, e2) => ApplyTimeGeometry();
            Grid.SetColumn(timeBox, 0);
            bottomBar.Children.Add(timeBox);
            UpdateTimeText();

            // Spectrogram counter: preserve the original compact "● PNG N" status segment.
            // The transparent Border adds a click target and a subtle hover highlight without
            // changing the counter's normal appearance.
            spectroCountText = new TextBlock
            {
                FontFamily = new FontFamily("Consolas"),
                Foreground = Theme.Brush("TextDim"),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(11, 0, 5, 0) // preserves the original text inset without moving the text
            };
            spectroAppearScale = new ScaleTransform(1.0, 1.0);
            spectroHighlightScale = new ScaleTransform(1.0, 1.0);
            spectroPressOffset = new TranslateTransform();
            spectroBackgroundBrush = new SolidColorBrush(Colors.Transparent);

            // The highlight is scaled from its left edge: the left inset never changes,
            // while only its right edge follows the number of digits.
            var highlightTransform = new TransformGroup();
            highlightTransform.Children.Add(spectroHighlightScale);
            highlightTransform.Children.Add(spectroPressOffset);
            spectroHighlight = new Border
            {
                Background = spectroBackgroundBrush,
                BorderBrush = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(5),
                RenderTransform = highlightTransform,
                RenderTransformOrigin = new Point(0.0, 0.5),
                IsHitTestVisible = false
            };
            spectroVisual = new Grid();
            spectroVisual.Children.Add(spectroHighlight);
            spectroVisual.Children.Add(spectroCountText);
            spectroVisual.SizeChanged += (s2, e2) => UpdateSpectroHighlightExtent();

            // The outer hit target reserves 11 px on the right for the largest highlight.
            // Its left edge and the text remain in exactly the same place as before.
            spectroBox = new Border
            {
                Background = Brushes.Transparent,
                BorderBrush = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(0, 0, 11, 0),
                Height = ScaledControlHeight(26),
                Margin = new Thickness(11, 0, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Cursor = Cursors.Hand,
                Child = spectroVisual,
                RenderTransform = spectroAppearScale,
                RenderTransformOrigin = new Point(1.0, 0.5),
                ToolTip = L("Show spectrograms"),
                Visibility = Visibility.Collapsed
            };
            System.Windows.Automation.AutomationProperties.SetName(spectroBox, L("Show spectrograms"));
            spectroBox.MouseEnter += (s2, e2) =>
            {
                spectroPointerOver = true;
                UpdateSpectroCounterHighlight(false);
            };
            spectroBox.MouseLeave += (s2, e2) =>
            {
                spectroPointerOver = false;
                if (!spectroPointerPressed) UpdateSpectroCounterHighlight(false);
            };
            spectroBox.MouseLeftButtonDown += (s2, e2) =>
            {
                if (spectroBox.Visibility != Visibility.Visible) return;
                spectroPointerPressed = true;
                spectroBox.CaptureMouse();
                UpdateSpectroCounterHighlight(true);
                SetSpectroPressFeedback(true, true);
                e2.Handled = true;
            };
            spectroBox.MouseLeftButtonUp += (s2, e2) =>
            {
                if (!spectroPointerPressed) return;
                bool activate = spectroBox.IsMouseOver;
                spectroPointerPressed = false;
                if (spectroBox.IsMouseCaptured) spectroBox.ReleaseMouseCapture();
                spectroPointerOver = spectroBox.IsMouseOver;
                UpdateSpectroCounterHighlight(true);
                SetSpectroPressFeedback(false, true);
                e2.Handled = true;
                if (activate) ShowSpectrograms();
            };
            spectroBox.LostMouseCapture += (s2, e2) =>
            {
                if (!spectroPointerPressed) return;
                spectroPointerPressed = false;
                spectroPointerOver = spectroBox.IsMouseOver;
                UpdateSpectroCounterHighlight(true);
                SetSpectroPressFeedback(false, true);
            };
            spectroRows = new StackPanel();
            spectroPopup = makeMenu(spectroBox, spectroRows);
            addSpectroItem = (glyph, text, onClick) => spectroRows.Children.Add(makeMenuItem(spectroPopup, glyph, text, onClick));
            toggleSpectroMenu = () => toggleMenu(spectroPopup, spectroBox, true);
            Grid.SetColumn(spectroBox, 2);
            bottomBar.Children.Add(spectroBox);

            // Open report button (right)
            var openReportContent = new StackPanel { Orientation = Orientation.Horizontal };
            openReportContent.Children.Add(new TextBlock
            {
                Text = "\uE8A5",
                FontFamily = iconFont,
                FontWeight = FontWeights.Normal,
                FontSize = ScaledFontSize(13),
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            openReportContent.Children.Add(new TextBlock { Text = L("Open report"), VerticalAlignment = VerticalAlignment.Center });
            openReportBtn = new Button
            {
                Content = openReportContent,
                Style = toolButtonStyle,
                Height = ScaledControlHeight(32),
                MinWidth = Math.Round(130 * uiFontSize / 13.0),
                Padding = new Thickness(12, 0, 12, 0),
                IsEnabled = false,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            openReportBtn.Click += OpenReport_Click;
            Grid.SetColumn(openReportBtn, 3);
            bottomBar.Children.Add(openReportBtn);

            // Status strip: Surface plate with a single hairline on top, so the results read as part of the list's
            // material rather than floating controls. No boxes around counters; the verdict dot carries the color.
            // The entire lower status strip is a silent report drop surface.
            // It has no hover highlight, only a short tooltip; the clock keeps its original visibility.
            // The tooltip sits on a layer behind the controls: set on the surface itself it would be
            // inherited by every child, including the Open report button.
            var bottomLayers = new Grid();
            bottomLayers.Children.Add(new Border
            {
                Background = Brushes.Transparent,
                ToolTip = L("Drop an HTML or TXT Aucdtect Wrapper report here to verify its SHA-256.")
            });
            bottomLayers.Children.Add(bottomBar);
            reportDropSurface = new Border
            {
                Background = Theme.Fill("Surface"),
                BorderBrush = Theme.Brush("Line"),
                BorderThickness = new Thickness(0, 1, 0, 0),
                Child = bottomLayers,
                AllowDrop = true
            };
            reportDropSurface.DragEnter += ReportDropSurface_DragEnter;
            reportDropSurface.DragOver += ReportDropSurface_DragOver;
            reportDropSurface.DragLeave += ReportDropSurface_DragLeave;
            reportDropSurface.Drop += ReportDropSurface_Drop;
            Grid.SetRow(reportDropSurface, 2);
            rootGrid.Children.Add(reportDropSurface);

            // One-pixel divider directly below the native window caption.
            // It uses the same per-theme Line colour as the existing UI separators.
            // Added last so it stays visible above the top edge of the toolbar without changing layout.
            rootGrid.Children.Add(new Border
            {
                Height = 1,
                Background = Theme.Brush("Line"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Top,
                IsHitTestVisible = false,
                SnapsToDevicePixels = true
            });

            Content = rootGrid;

            UpdateDropHintVisibility();
            UpdateToolbarState();
            UpdateMinWidthForToolbar();
            // Measure again once real fonts/templates are applied (first layout pass).
            Dispatcher.BeginInvoke(new Action(UpdateMinWidthForToolbar),
                System.Windows.Threading.DispatcherPriority.Loaded);
        }

        // Full ListViewItem template: the stock one swaps colors on Selected/MouseOver.
        // With separators off the divider is gone and the padding shrinks a little, so rows sit closer together (3 px less).
        private Style BuildItemContainerStyle()
        {
            var itemTemplate = (ControlTemplate)XamlReader.Parse(Theme.Xaml(@"
                <ControlTemplate TargetType='ListViewItem' xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'>
                    <Border x:Name='RowBorder' Background='Transparent'
                            BorderBrush='$Line$' BorderThickness='%rowborder%'
                            UseLayoutRounding='True' SnapsToDevicePixels='True'
                            xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
                        <Grid>
                            <Border x:Name='HoverSurface' Background='$RowHover$' Opacity='0' IsHitTestVisible='False'/>
                            <Border x:Name='SelectedSurface' Background='$AccentTint$' Opacity='0' IsHitTestVisible='False'/>
                            <GridViewRowPresenter Margin='%rowpad%' Content='{TemplateBinding Content}'
                                                  Columns='{TemplateBinding GridView.ColumnCollection}'/>
                        </Grid>
                    </Border>
                    <ControlTemplate.Triggers>
                        <Trigger Property='IsMouseOver' Value='True'>
                            <Trigger.EnterActions><BeginStoryboard><Storyboard>
                                <DoubleAnimation Storyboard.TargetName='HoverSurface' Storyboard.TargetProperty='Opacity'
                                                 To='1' Duration='0:0:0.13'>
                                    <DoubleAnimation.EasingFunction><CubicEase EasingMode='EaseOut'/></DoubleAnimation.EasingFunction>
                                </DoubleAnimation>
                            </Storyboard></BeginStoryboard></Trigger.EnterActions>
                            <Trigger.ExitActions><BeginStoryboard><Storyboard>
                                <DoubleAnimation Storyboard.TargetName='HoverSurface' Storyboard.TargetProperty='Opacity'
                                                 To='0' Duration='0:0:0.13'>
                                    <DoubleAnimation.EasingFunction><CubicEase EasingMode='EaseOut'/></DoubleAnimation.EasingFunction>
                                </DoubleAnimation>
                            </Storyboard></BeginStoryboard></Trigger.ExitActions>
                        </Trigger>
                        <Trigger Property='IsSelected' Value='True'>
                            <Trigger.EnterActions><BeginStoryboard><Storyboard>
                                <DoubleAnimation Storyboard.TargetName='SelectedSurface' Storyboard.TargetProperty='Opacity'
                                                 To='1' Duration='0:0:0.13'>
                                    <DoubleAnimation.EasingFunction><CubicEase EasingMode='EaseOut'/></DoubleAnimation.EasingFunction>
                                </DoubleAnimation>
                            </Storyboard></BeginStoryboard></Trigger.EnterActions>
                            <Trigger.ExitActions><BeginStoryboard><Storyboard>
                                <DoubleAnimation Storyboard.TargetName='SelectedSurface' Storyboard.TargetProperty='Opacity'
                                                 To='0' Duration='0:0:0.13'>
                                    <DoubleAnimation.EasingFunction><CubicEase EasingMode='EaseOut'/></DoubleAnimation.EasingFunction>
                                </DoubleAnimation>
                            </Storyboard></BeginStoryboard></Trigger.ExitActions>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>".Replace("%rowpad%", showRowSeparators ? "0,5" : "0,4")
                 .Replace("%rowborder%", showRowSeparators ? "0,0,0,1" : "0")));

            var itemContainerStyle = new Style(typeof(ListViewItem));
            itemContainerStyle.Setters.Add(new Setter(ListViewItem.FocusVisualStyleProperty, null));
            itemContainerStyle.Setters.Add(new Setter(ListViewItem.TemplateProperty, itemTemplate));
            itemContainerStyle.Setters.Add(new Setter(ListViewItem.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
            itemContainerStyle.Setters.Add(new Setter(ListViewItem.CursorProperty, Cursors.Hand));
            itemContainerStyle.Setters.Add(new Setter(ListViewItem.ForegroundProperty, Theme.Brush("Text")));
            return itemContainerStyle;
        }

        private void ApplyRowSeparators()
        {
            if (listView != null)
                listView.ItemContainerStyle = BuildItemContainerStyle();
        }

        private ListView BuildTrackListView()
                {
            var lv = new ListView
            {
                ItemsSource = tracks,
                SelectionMode = System.Windows.Controls.SelectionMode.Extended,
                Background = Theme.Fill("Surface"),
                Foreground = Theme.Brush("Text"),
                BorderBrush = Theme.Brush("Line"),
                BorderThickness = new Thickness(1)
            };

            lv.ItemContainerStyle = BuildItemContainerStyle();
            trackContextMenu = BuildTrackContextMenu();
            lv.ContextMenu = trackContextMenu;
            lv.PreviewMouseRightButtonDown += ListView_PreviewMouseRightButtonDown;
            lv.ContextMenuOpening += (s, e) =>
            {
                trackContextMenu.BeginAnimation(UIElement.OpacityProperty, null);
                trackContextMenu.Opacity = 0.0;
                UpdateTrackContextMenu();
                if (listView == null || listView.SelectedItems.Count == 0)
                    e.Handled = true;
                else
                    PrefetchTrackInformationForSelection();
            };

            // Dark column headers.
            var headerTemplate = (ControlTemplate)XamlReader.Parse(@"
                <ControlTemplate TargetType='GridViewColumnHeader' xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                                  xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
                    <Grid>
                        <Border Background='{TemplateBinding Background}'
                                BorderBrush='{TemplateBinding BorderBrush}'
                                BorderThickness='0,0,1,1'
                                Padding='{TemplateBinding Padding}'>
                            <ContentPresenter HorizontalAlignment='Left' VerticalAlignment='Center'/>
                        </Border>
                        <!-- Invisible grip on the column's right edge: GridViewColumnHeader
                             looks it up by this exact name and wires up drag-to-resize. -->
                        <Thumb x:Name='PART_HeaderGripper' HorizontalAlignment='Right' Width='8'
                               Margin='0,0,-4,0' Cursor='SizeWE' Background='Transparent'>
                            <Thumb.Template>
                                <ControlTemplate TargetType='Thumb'>
                                    <Border Background='Transparent'/>
                                </ControlTemplate>
                            </Thumb.Template>
                        </Thumb>
                    </Grid>
                </ControlTemplate>");

            // Header without a gripper for the last column.
            var headerTemplateNoGrip = (ControlTemplate)XamlReader.Parse(@"
                <ControlTemplate TargetType='GridViewColumnHeader' xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                                  xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
                    <Grid>
                        <Border Background='{TemplateBinding Background}'
                                BorderBrush='{TemplateBinding BorderBrush}'
                                BorderThickness='0,0,1,1'
                                Padding='{TemplateBinding Padding}'>
                            <ContentPresenter HorizontalAlignment='Left' VerticalAlignment='Center'/>
                        </Border>
                    </Grid>
                </ControlTemplate>");

            var headerStyle = new Style(typeof(GridViewColumnHeader));
            headerStyle.Setters.Add(new Setter(GridViewColumnHeader.TemplateProperty, headerTemplate));
            headerStyle.Setters.Add(new Setter(GridViewColumnHeader.BackgroundProperty, Theme.Fill("Header", "Raised")));
            headerStyle.Setters.Add(new Setter(GridViewColumnHeader.ForegroundProperty, Theme.BrushOr("HeaderText", "TextDim")));
            headerStyle.Setters.Add(new Setter(GridViewColumnHeader.BorderBrushProperty, Theme.Brush("Line")));
            headerStyle.Setters.Add(new Setter(GridViewColumnHeader.PaddingProperty, new Thickness(8, 6, 8, 6)));
            headerStyle.Setters.Add(new Setter(GridViewColumnHeader.FontWeightProperty, FontWeights.SemiBold));
            headerStyle.Setters.Add(new Setter(GridViewColumnHeader.FontSizeProperty,
                new DynamicResourceExtension(HeaderFontSizeResourceKey)));

            var headerStyleNoGrip = new Style(typeof(GridViewColumnHeader), headerStyle);
            headerStyleNoGrip.Setters.Add(new Setter(GridViewColumnHeader.TemplateProperty, headerTemplateNoGrip));

            // Header drags resize columns; they must not also reorder them.
            var gridView = new GridView { AllowsColumnReorder = false };

            // Column 1: Index - fixed width, quiet (it is reference, not content)
            var indexTemplate = (DataTemplate)XamlReader.Parse(Theme.Xaml(@"
                <DataTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                              xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
                    <TextBlock Text='{Binding Index}' Foreground='$TextFaint$'
                               FontFamily='$Mono$' VerticalAlignment='Center'/>
                </DataTemplate>"));

            indexColumn = new GridViewColumn
            {
                Header = "#",
                Width = 40,
                HeaderContainerStyle = headerStyle,
                CellTemplate = indexTemplate
            };
            gridView.Columns.Add(indexColumn);

            // Column 2: FileName - sized to the remaining width (see SizeChanged); Auto would leave an unstyled strip.
            var fileNameTemplate = (DataTemplate)XamlReader.Parse(Theme.Xaml(@"
                <DataTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                              xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
                    <TextBlock Text='{Binding FileName}'
                               TextTrimming='CharacterEllipsis'
                               VerticalAlignment='Center'/>
                </DataTemplate>"));

            fileNameColumn = new GridViewColumn
            {
                Header = L("File"),
                Width = 300,
                HeaderContainerStyle = headerStyle,
                CellTemplate = fileNameTemplate
            };
            gridView.Columns.Add(fileNameColumn);

            // Column 3: Result - a thin progress bar while the track is analysed; the verdict replaces it
            // in the same place when the track is done (confidence and label together, ERROR included).
            var resultTemplate = (DataTemplate)XamlReader.Parse(Theme.Xaml(@"
                <DataTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                              xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
                    <Grid>
                        <!-- Right margin keeps the bar clear of the overlay scrollbar. -->
                        <ProgressBar x:Name='ResultBar' Minimum='0' Maximum='100'
                                     Value='{Binding Progress}'
                                     Height='4' Margin='0,0,16,0' VerticalAlignment='Center'
                                     Background='$Line$' Foreground='$Progress$' BorderThickness='0'/>
                        <TextBlock x:Name='ResultText' Text='{Binding ResultDisplayText}'
                                   Foreground='{Binding ResultBrush}'
                                   FontWeight='Bold'
                                   FontFamily='$Mono$'
                                   VerticalAlignment='Center'
                                   Visibility='Collapsed'/>
                        <!-- Non-fatal per-track warning; the slot stays clear of the overlay scrollbar. -->
                        <TextBlock x:Name='TrackWarningIcon' Text='&#xE7BA;'
                                   FontFamily='Segoe Fluent Icons, Segoe MDL2 Assets'
                                   FontSize='14'
                                   Foreground='$Warn$'
                                   HorizontalAlignment='Right' VerticalAlignment='Center'
                                   Margin='0,0,17,0' Width='14' TextAlignment='Center'
                                   Visibility='Collapsed'>
                            <!-- The icon centres its glyph with TextAlignment, and a plain-string tooltip inherits
                                 that value. An explicit tooltip pins its text to the left like every other tooltip. -->
                            <TextBlock.ToolTip>
                                <ToolTip>
                                    <TextBlock Text='{Binding TrackWarningToolTip}' TextAlignment='Left'/>
                                </ToolTip>
                            </TextBlock.ToolTip>
                        </TextBlock>
                        <TextBlock x:Name='QueuedText' Text='%queued%'
                                   Foreground='$TextFaint$'
                                   FontFamily='$Mono$'
                                   VerticalAlignment='Center'
                                   Visibility='Collapsed'/>
                    </Grid>
                    <DataTemplate.Triggers>
                        <!-- At 99% the track waits for its spectrogram: the bar pulses so it does not look frozen. -->
                        <DataTrigger Binding='{Binding Progress}' Value='99'>
                            <DataTrigger.EnterActions>
                                <BeginStoryboard x:Name='ResultPulse'>
                                    <Storyboard>
                                        <DoubleAnimation Storyboard.TargetName='ResultBar' Storyboard.TargetProperty='Opacity'
                                                         From='1' To='0.3' Duration='0:0:0.7'
                                                         AutoReverse='True' RepeatBehavior='Forever'/>
                                    </Storyboard>
                                </BeginStoryboard>
                            </DataTrigger.EnterActions>
                            <DataTrigger.ExitActions>
                                <StopStoryboard BeginStoryboardName='ResultPulse'/>
                            </DataTrigger.ExitActions>
                        </DataTrigger>
                        <!-- Analysis started, the track has no progress bar yet: the Queued text pulses like the bar does. -->
                        <DataTrigger Binding='{Binding IsQueuedBlinking}' Value='True'>
                            <DataTrigger.EnterActions>
                                <BeginStoryboard x:Name='QueuedPulse'>
                                    <Storyboard>
                                        <DoubleAnimation Storyboard.TargetName='QueuedText' Storyboard.TargetProperty='Opacity'
                                                         From='1' To='0.2' Duration='0:0:0.7'
                                                         AutoReverse='True' RepeatBehavior='Forever'/>
                                    </Storyboard>
                                </BeginStoryboard>
                            </DataTrigger.EnterActions>
                            <DataTrigger.ExitActions>
                                <StopStoryboard BeginStoryboardName='QueuedPulse'/>
                            </DataTrigger.ExitActions>
                        </DataTrigger>
                        <DataTrigger Binding='{Binding IsWaitingForStart}' Value='True'>
                            <Setter TargetName='ResultBar' Property='Visibility' Value='Collapsed'/>
                            <Setter TargetName='QueuedText' Property='Visibility' Value='Visible'/>
                        </DataTrigger>
                        <DataTrigger Binding='{Binding IsDone}' Value='True'>
                            <Setter TargetName='ResultBar' Property='Visibility' Value='Collapsed'/>
                            <Setter TargetName='QueuedText' Property='Visibility' Value='Collapsed'/>
                            <Setter TargetName='ResultText' Property='Visibility' Value='Visible'/>
                        </DataTrigger>
                        <MultiDataTrigger>
                            <MultiDataTrigger.Conditions>
                                <Condition Binding='{Binding IsDone}' Value='True'/>
                                <Condition Binding='{Binding HasTrackWarning}' Value='True'/>
                            </MultiDataTrigger.Conditions>
                            <Setter TargetName='TrackWarningIcon' Property='Visibility' Value='Visible'/>
                            <Setter TargetName='ResultText' Property='Margin' Value='0,0,35,0'/>
                        </MultiDataTrigger>
                    </DataTemplate.Triggers>
                </DataTemplate>").Replace("%queued%", System.Security.SecurityElement.Escape(L("Queued"))));

            resultColumn = new GridViewColumn
            {
                Header = L("Result"),
                Width = 141, // default: starts at the left edge of the Open report button (140 + 1 px list border); can be dragged right down to ResultColumnMinWidth
                CellTemplate = resultTemplate,
                HeaderContainerStyle = headerStyleNoGrip
            };
            gridView.Columns.Add(resultColumn);

            lv.View = gridView;
            lv.MouseDoubleClick += ListView_MouseDoubleClick;
            lv.SizeChanged += (s, e) => ResizeFileNameColumn(lv);
            lv.Loaded += (s, e) =>
            {
                RemoveHeaderGap(lv);
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    RemoveHeaderGap(lv);
                    ResizeFileNameColumn(lv);
                }), System.Windows.Threading.DispatcherPriority.Loaded);
            };

            // Keep all columns above their minimum widths.
            EnforceMinWidth(indexColumn, () => IndexColumnMinWidth);
            EnforceMinWidth(resultColumn, () => ResultColumnMinWidth);
            EnforceMinWidth(fileNameColumn, () => FileNameColumnMinWidth);

            // A divider drag moves the boundary between two neighbours; the right one compensates.
            SetupColumnResize(indexColumn, fileNameColumn, () => IndexColumnMinWidth, () => FileNameColumnMinWidth);
            SetupColumnResize(fileNameColumn, resultColumn, () => FileNameColumnMinWidth, () => ResultColumnMinWidth);

            // Persist widths once a divider drag is finished (not on every pixel).
            lv.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((s, e) =>
            {
                if (!loadingSettings) SaveSettings();
            }));

            lv.Items.SortDescriptions.Add(new SortDescription(nameof(TrackViewModel.Index), ListSortDirection.Ascending));

            // Slim dark scrollbar, shown only when the list needs scrolling.
            var scrollBarStyle = Theme.ScrollBarStyle(ScrollbarWidth);
            themedScrollBarStyle = scrollBarStyle;
            lv.Resources.Add(typeof(ScrollBar), scrollBarStyle);

            // Stock GridView template runs the vertical scrollbar along the whole control, header row included.
            // This one keeps the header row on top and lays the scrollbar over the right edge of the rows only:
            // it starts below the header and takes no width, so the columns are not pushed aside.
            var scrollViewerTemplate = (ControlTemplate)XamlReader.Parse(Theme.Xaml(@"
                <ControlTemplate TargetType='ScrollViewer' xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                                  xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
                    <Grid Background='{TemplateBinding Background}' SnapsToDevicePixels='True'>
                        <Grid.RowDefinitions>
                            <RowDefinition Height='Auto'/>
                            <RowDefinition Height='*'/>
                        </Grid.RowDefinitions>
                        <ScrollViewer Grid.Row='0' Focusable='False'
                                      HorizontalScrollBarVisibility='Hidden' VerticalScrollBarVisibility='Hidden'>
                            <GridViewHeaderRowPresenter Margin='0'
                                Columns='{Binding Path=TemplatedParent.View.Columns, RelativeSource={RelativeSource TemplatedParent}}'
                                ColumnHeaderContainerStyle='{Binding Path=TemplatedParent.View.ColumnHeaderContainerStyle, RelativeSource={RelativeSource TemplatedParent}}'
                                ColumnHeaderTemplate='{Binding Path=TemplatedParent.View.ColumnHeaderTemplate, RelativeSource={RelativeSource TemplatedParent}}'
                                ColumnHeaderTemplateSelector='{Binding Path=TemplatedParent.View.ColumnHeaderTemplateSelector, RelativeSource={RelativeSource TemplatedParent}}'
                                AllowsColumnReorder='{Binding Path=TemplatedParent.View.AllowsColumnReorder, RelativeSource={RelativeSource TemplatedParent}}'
                                ColumnHeaderContextMenu='{Binding Path=TemplatedParent.View.ColumnHeaderContextMenu, RelativeSource={RelativeSource TemplatedParent}}'
                                ColumnHeaderToolTip='{Binding Path=TemplatedParent.View.ColumnHeaderToolTip, RelativeSource={RelativeSource TemplatedParent}}'
                                SnapsToDevicePixels='{TemplateBinding SnapsToDevicePixels}'/>
                        </ScrollViewer>
                        <ScrollContentPresenter x:Name='PART_ScrollContentPresenter' Grid.Row='1'
                                                KeyboardNavigation.DirectionalNavigation='Local'
                                                CanContentScroll='{TemplateBinding CanContentScroll}'
                                                CanHorizontallyScroll='False' CanVerticallyScroll='False'
                                                Content='{TemplateBinding Content}'
                                                ContentTemplate='{TemplateBinding ContentTemplate}'/>
                        <ScrollBar x:Name='PART_VerticalScrollBar' Grid.Row='1' Cursor='Arrow'
                                   HorizontalAlignment='Right'
                                   Minimum='0' Maximum='{TemplateBinding ScrollableHeight}'
                                   ViewportSize='{TemplateBinding ViewportHeight}'
                                   Value='{Binding Path=VerticalOffset, Mode=OneWay, RelativeSource={RelativeSource TemplatedParent}}'
                                   Visibility='{TemplateBinding ComputedVerticalScrollBarVisibility}'/>
                    </Grid>
                </ControlTemplate>"));
            var scrollViewerStyle = new Style(typeof(ScrollViewer));
            scrollViewerStyle.Setters.Add(new Setter(Control.TemplateProperty, scrollViewerTemplate));
            lv.Resources.Add(GridView.GridViewScrollViewerStyleKey, scrollViewerStyle);

            ScrollViewer.SetVerticalScrollBarVisibility(lv, ScrollBarVisibility.Auto);
            ScrollViewer.SetHorizontalScrollBarVisibility(lv, ScrollBarVisibility.Disabled);

            return lv;
        }

        // Snaps a column back up when dragged below the floor (GridViewColumn has no MinWidth).
        private void EnforceMinWidth(GridViewColumn column, Func<double> minWidth)
        {
            var descriptor = DependencyPropertyDescriptor.FromProperty(
                GridViewColumn.WidthProperty, typeof(GridViewColumn));
            if (descriptor == null) return;

            descriptor.AddValueChanged(column, (s, e) =>
            {
                double min = minWidth();
                if (column.Width < min)
                    column.Width = min;
            });
        }

        // Drag-to-resize for one column; the right-hand neighbour absorbs the difference.
        private void SetupColumnResize(GridViewColumn column, GridViewColumn neighbor,
                                       Func<double> columnMinFn, Func<double> neighborMinFn)
        {
            var descriptor = DependencyPropertyDescriptor.FromProperty(
                GridViewColumn.WidthProperty, typeof(GridViewColumn));
            if (descriptor == null) return;

            lastColumnWidth[column] = column.Width;

            descriptor.AddValueChanged(column, (s, e) =>
            {
                // Changes from code only refresh the remembered width.
                if (adjustingColumns)
                {
                    if (!double.IsNaN(column.Width)) lastColumnWidth[column] = column.Width;
                    return;
                }

                double columnMin = columnMinFn();
                double neighborMin = neighborMinFn();
                double last = lastColumnWidth[column];
                // Double-click auto-size (NaN) is not supported; keep the current width.
                double requested = double.IsNaN(column.Width) ? last : column.Width;
                double neighborSpare = Math.Max(0, neighbor.Width - neighborMin);
                double target = Math.Max(columnMin, Math.Min(requested, last + neighborSpare));
                double delta = target - last;

                adjustingColumns = true;
                try
                {
                    column.Width = target;
                    neighbor.Width = neighbor.Width - delta;
                    lastColumnWidth[column] = target;
                }
                finally { adjustingColumns = false; }
            });
        }

        // The stock GridView template puts a 2 px margin on the left and right of the header row,
        // so the "#" header started indented. Rows use Padding 0 to stay aligned with it.
        private static void RemoveHeaderGap(ListView lv)
        {
            var header = FindVisualChild<GridViewHeaderRowPresenter>(lv);
            if (header != null && header.Margin != new Thickness(0))
                header.Margin = new Thickness(0);
        }

        private void ResizeFileNameColumn(ListView lv)
        {
            if (fileNameColumn == null) return;

            adjustingColumns = true;
            try
            {
                double otherColumnsWidth = indexColumn.Width + resultColumn.Width; // #, Result

                // The scrollbar overlays the rows and takes no width, so the columns always use the full list width.
                double availableWidth = lv.ActualWidth;

                // If the other columns leave less than the File minimum, take the difference back from them.
                if (lv.ActualWidth > 0)
                {
                    double deficit = otherColumnsWidth + FileNameColumnMinWidth - availableWidth;
                    if (deficit > 0)
                    {
                        foreach (var pair in new[]
                        {
                            Tuple.Create(resultColumn, ResultColumnMinWidth),
                            Tuple.Create(indexColumn, IndexColumnMinWidth)
                        })
                        {
                            if (deficit <= 0) break;
                            double take = Math.Min(deficit, Math.Max(0, pair.Item1.Width - pair.Item2));
                            pair.Item1.Width -= take;
                            deficit -= take;
                        }
                        otherColumnsWidth = indexColumn.Width + resultColumn.Width;
                    }
                }

                double remaining = availableWidth - otherColumnsWidth;
                fileNameColumn.Width = Math.Max(FileNameColumnMinWidth, remaining);
            }
            finally { adjustingColumns = false; }
        }

        private static T FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
        {
            if (parent == null) return null;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is T match) return match;
                var nested = FindVisualChild<T>(child);
                if (nested != null) return nested;
            }
            return null;
        }

        private void ListView_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left) return;
            ListViewItem item = FindListViewItem(e.OriginalSource as DependencyObject);
            if (item != null && item.Content is TrackViewModel vm)
            {
                if (listView.SelectedItems.Count != 1 || !item.IsSelected)
                {
                    listView.SelectedItems.Clear();
                    item.IsSelected = true;
                }
                RunDoubleClickAction(vm);
            }
        }

        private void OpenTrackFile(TrackViewModel vm)
        {
            if (rootFolders.Count == 0) return;

            // The exact file when the launcher knows which folder it came from; otherwise search the folders.
            string fullPath = FindTrackFullPath(vm);
            if (fullPath == null)
            {
                LauncherMessageBox(L("File not found:") + "\n" + Path.Combine(rootFolders[0], vm.FileName), AppTitle,
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = fullPath,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                LauncherMessageBox(L("Unable to open file:") + "\n\n" + ex.Message, AppTitle,
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private async void HandleSpectrogramFilesDropped(SpectrogramPreviewWindow preview, string[] droppedPaths)
        {
            if (preview == null || !preview.IsVisible || !ReferenceEquals(activeSpectrogramPreview, preview) ||
                isRunning || preparingInputs || !preview.BeginDropResolution()) return;
            try
            {
                List<string> paths = await Task.Run(() => ResolveDroppedAudioFiles(droppedPaths));
                if (!preview.IsVisible || !ReferenceEquals(activeSpectrogramPreview, preview) ||
                    isRunning || preparingInputs)
                {
                    preview.EndDropResolution();
                    return;
                }
                if (paths.Count != 1)
                {
                    preview.EndDropResolution();
                    if (paths.Count > 1)
                        LauncherMessageBox(preview.DialogOwner, L("Drop one audio file at a time."), AppTitle,
                            MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
                preview.EndDropResolution();
                RememberDroppedPath(droppedPaths, paths);
                OpenSpectrogramMode(paths[0]);
            }
            catch (Exception ex)
            {
                preview.EndDropResolution();
                if (preview.IsVisible)
                    LauncherMessageBox(preview.DialogOwner, L("Preview failed:") + "\n\n" + ex.Message,
                        AppTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        // Resolve Explorer drops with the same extension set, nested-folder expansion,
        // per-folder ordering and duplicate handling as the main launcher/AW.py input path.
        private static List<string> ResolveDroppedAudioFiles(IEnumerable<string> droppedPaths)
        {
            var accepted = new List<string>();
            if (droppedPaths == null) return accepted;

            foreach (string raw in droppedPaths)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string path = NormalizeShellPath(raw);
                if (DirectoryExistsForLauncher(path) ||
                    (FileExistsForLauncher(path) && SupportedExt.Contains(Path.GetExtension(path))))
                    accepted.Add(path);
            }
            if (accepted.Count == 0) return accepted;

            ExpandResult expanded = ExpandContainerFolders(accepted);
            return PlanRuns(expanded.Inputs)
                .SelectMany(run => run.Files)
                .Select(NormalizeShellPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private void OpenSpectrogramPreview(TrackViewModel vm)
        {
            if (vm == null || isRunning) return;
            string fullPath = FindTrackFullPath(vm);
            if (fullPath == null)
            {
                LauncherMessageBox(this, L("File not found:") + "\n" + vm.FileName, AppTitle,
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            OpenSpectrogramMode(fullPath);
        }

        private void OpenFrequencyAnalysisFromPicker()
        {
            if (isRunning || preparingInputs) return;
            List<string> selected = SelectAudioFiles(this, false);
            if (selected != null && selected.Count > 0)
                OpenFrequencyAnalysis(selected[0]);
        }

        private void OpenFrequencyAnalysis(TrackViewModel vm)
        {
            string fullPath = FindTrackFullPath(vm);
            if (string.IsNullOrWhiteSpace(fullPath))
            {
                LauncherMessageBox(this, L("File not found:") + "\n" + (vm == null ? "" : vm.FileName),
                    AppTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            OpenFrequencyAnalysis(fullPath);
        }

        private void OpenFrequencyAnalysis(string fullPath)
        {
            if (isRunning || preparingInputs) return;
            var viewer = activeFrequencyAnalysisWindow;
            Window errorOwner = viewer != null && viewer.IsVisible && (viewer.IsFullScreen || viewer.DialogOwner.IsActive)
                ? viewer.DialogOwner : this;
            bool emptyWindow = string.IsNullOrWhiteSpace(fullPath);
            if (!emptyWindow)
            {
                fullPath = NormalizeShellPath(fullPath);
                if (!FileExistsForLauncher(fullPath))
                {
                    LauncherMessageBox(errorOwner, L("File not found:") + "\n" + fullPath,
                        AppTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
            }
            else
            {
                fullPath = "";
            }

            string exePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "AW.exe");
            if (!File.Exists(exePath))
            {
                LauncherMessageBox(errorOwner, L("AW.exe not found"), AppTitle,
                    MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            if (!TryResolveTempDirectory(out string tempDirectory, out string tempOverride, out string tempError))
            {
                LauncherMessageBox(errorOwner,
                    L("The selected temporary folder cannot be used. Choose a writable folder with an ASCII path or an ASCII 8.3 short path.") +
                    "\n\n" + tempError,
                    AppTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (activeFrequencyAnalysisWindow != null && activeFrequencyAnalysisWindow.IsVisible)
            {
                if (emptyWindow ||
                    string.Equals(activeFrequencyAnalysisWindow.SourcePath, fullPath, StringComparison.OrdinalIgnoreCase))
                {
                    if (activeFrequencyAnalysisWindow.WindowState == WindowState.Minimized)
                        activeFrequencyAnalysisWindow.WindowState = WindowState.Normal;
                    activeFrequencyAnalysisWindow.Activate();
                    return;
                }
                activeFrequencyAnalysisWindow.StartSession(fullPath);
                UpdateTrackNavigation();
                if (activeFrequencyAnalysisWindow.WindowState == WindowState.Minimized)
                    activeFrequencyAnalysisWindow.WindowState = WindowState.Normal;
                activeFrequencyAnalysisWindow.Activate();
                return;
            }

            var window = new FrequencyAnalysisWindow(
                this, fullPath, exePath, tempOverride,
                L("Frequency analysis"), L("Add"), L("Clear"), L("Cleared"),
                L("Drop an audio file here"), L("FFT size"), L("Frequency scale"),
                L("Logarithmic"), L("Linear"), L("Channel"),
                L("Combined"), L("Left"), L("Right"),
                L("Analyzing spectrum…"), L("Ready"), L("Analysis failed:"),
                L("Frequency"), L("Level"), L("Peak"),
                L("Average spectrum of FFT windows sampled uniformly across the track (long files use a window-count limit). This is a visual tool, not a lossless verdict."),
                L("{0} FFT windows"), L("Export…"), L("PNG image"), L("Unable to save PNG:"),
                L("Saving PNG: {0}…"), L("Saved PNG: {0}"),
                L("Full screen"), L("Exit full screen"),
                L("Fit"), L("Zoom out (Ctrl + mouse wheel also works)."), L("Zoom in (Ctrl + mouse wheel also works)."),
                L("Export CSV…"), L("CSV file"), L("Unable to save CSV:"), L("Saved CSV: {0}"),
                uiFontFamily, uiFontSize, uiFontBold);
            activeFrequencyAnalysisWindow = window;
            window.AddRequested += () =>
            {
                if (isRunning || preparingInputs || !window.IsVisible || !window.CanAddSource) return;
                List<string> selected = SelectAudioFiles(window.DialogOwner, false);
                if (selected != null && selected.Count > 0)
                    OpenFrequencyAnalysis(selected[0]);
            };
            window.ClearRequested += () => ClearFrequencyAnalysisWindow(window);
            window.NavigateRequested += direction => NavigateFrequencyAnalysis(window, direction);
            window.FilesDropped += paths => HandleFrequencyAnalysisFilesDropped(window, paths);
            window.Closed += (s, e) =>
            {
                if (ReferenceEquals(activeFrequencyAnalysisWindow, window))
                    activeFrequencyAnalysisWindow = null;
            };
            UpdateTrackNavigation();
            if (emptyWindow)
            {
                FadeInWindow(window, window.Content as UIElement);
                window.Show();
            }
            else ShowThenRunAfterFirstFrame(window, () => window.StartSession(fullPath));
        }

        private void ClearFrequencyAnalysisWindow(FrequencyAnalysisWindow window)
        {
            if (window == null || !window.IsVisible ||
                !ReferenceEquals(activeFrequencyAnalysisWindow, window) ||
                string.IsNullOrWhiteSpace(window.SourcePath))
                return;

            // Clear in place, retaining window position, size, full-screen state and
            // analysis controls so the user can immediately Add or drop another file.
            window.ResetToEmpty();
            UpdateTrackNavigation();
        }

        private async void HandleFrequencyAnalysisFilesDropped(FrequencyAnalysisWindow window, string[] droppedPaths)
        {
            if (window == null || !window.IsVisible ||
                !ReferenceEquals(activeFrequencyAnalysisWindow, window) ||
                isRunning || preparingInputs || !window.BeginDropResolution()) return;

            try
            {
                List<string> paths = await Task.Run(() => ResolveDroppedAudioFiles(droppedPaths));
                if (!window.IsVisible || !ReferenceEquals(activeFrequencyAnalysisWindow, window) ||
                    isRunning || preparingInputs)
                {
                    window.EndDropResolution();
                    return;
                }

                if (paths.Count != 1)
                {
                    window.EndDropResolution();
                    if (paths.Count > 1)
                        LauncherMessageBox(window.DialogOwner, L("Drop one audio file at a time."), AppTitle,
                            MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                window.EndDropResolution();
                RememberDroppedPath(droppedPaths, paths);
                OpenFrequencyAnalysis(paths[0]);
            }
            catch (Exception ex)
            {
                window.EndDropResolution();
                if (window.IsVisible)
                    LauncherMessageBox(window.DialogOwner, L("Analysis failed:") + "\n\n" + ex.Message,
                        AppTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void CloseActiveFrequencyAnalysisWindow()
        {
            var window = activeFrequencyAnalysisWindow;
            activeFrequencyAnalysisWindow = null;
            if (window != null)
            {
                try { window.Close(); }
                catch { }
            }
        }

        // Shared mode entry point. A null path opens the same one-file viewer in
        // an empty Add-ready state; context-menu and Add calls pass a file path.
        private void OpenSpectrogramMode(string fullPath = null)
        {
            if (isRunning || preparingInputs) return;
            var viewer = activeSpectrogramPreview;
            Window errorOwner = viewer != null && viewer.IsVisible && (viewer.IsFullScreen || viewer.DialogOwner.IsActive)
                ? viewer.DialogOwner : this;

            bool hasSource = !string.IsNullOrWhiteSpace(fullPath);
            if (!hasSource)
            {
                if (activeSpectrogramPreview != null && activeSpectrogramPreview.IsVisible)
                {
                    if (activeSpectrogramPreview.WindowState == WindowState.Minimized)
                        activeSpectrogramPreview.WindowState = WindowState.Normal;
                    activeSpectrogramPreview.Activate();
                    return;
                }

                var emptyPreview = CreateSpectrogramPreviewWindow(null);
                activeSpectrogramPreview = emptyPreview;
                UpdateTrackNavigation();
                FadeInWindow(emptyPreview, emptyPreview.Content as UIElement);
                emptyPreview.Show();
                return;
            }

            fullPath = NormalizeShellPath(fullPath);
            if (!FileExistsForLauncher(fullPath))
            {
                LauncherMessageBox(errorOwner, L("File not found:") + "\n" + fullPath, AppTitle,
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            string exePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "AW.exe");
            if (!File.Exists(exePath))
            {
                LauncherMessageBox(errorOwner, L("AW.exe not found"), AppTitle,
                    MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            if (!TryResolveTempDirectory(out string previewTempDirectory, out string previewTempOverride, out string previewTempError))
            {
                LauncherMessageBox(errorOwner, L("The selected temporary folder cannot be used. Choose a writable folder with an ASCII path or an ASCII 8.3 short path.") +
                    "\n\n" + previewTempError, AppTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            string previewArgs = "--spectro-preview " + QuoteArg(fullPath);
            if (activeSpectrogramPreview != null && activeSpectrogramPreview.IsVisible)
            {
                if (string.Equals(activeSpectrogramPreview.SourcePath, fullPath, StringComparison.OrdinalIgnoreCase))
                {
                    if (activeSpectrogramPreview.WindowState == WindowState.Minimized)
                        activeSpectrogramPreview.WindowState = WindowState.Normal;
                    activeSpectrogramPreview.Activate();
                    return;
                }

                // Replace the one-file session in-place. The same WPF window remains
                // visible and keeps its position/size; only the AW process and image
                // state are replaced.
                var existingPreview = activeSpectrogramPreview;
                System.Threading.Interlocked.Exchange(ref takcRequiredWarningShown, 0);
                existingPreview.StartSession(fullPath, exePath, previewArgs, previewTempOverride);
                UpdateTrackNavigation();
                // Preserve a maximized/normal window as-is. Restore only if it was
                // explicitly minimized before the shared entry point was invoked.
                if (existingPreview.WindowState == WindowState.Minimized)
                    existingPreview.WindowState = WindowState.Normal;
                existingPreview.Activate();
                return;
            }

            System.Threading.Interlocked.Exchange(ref takcRequiredWarningShown, 0);
            var preview = CreateSpectrogramPreviewWindow(fullPath, previewTempOverride);
            activeSpectrogramPreview = preview;
            UpdateTrackNavigation();
            ShowThenRunAfterFirstFrame(preview, () => preview.Start(exePath, previewArgs));
        }

        private SpectrogramPreviewWindow CreateSpectrogramPreviewWindow(string sourcePath, string tempDirectoryOverride = "")
        {
            var preview = new SpectrogramPreviewWindow(
                sourcePath,
                L("View spectrogram"),
                L("Finished"),
                L("Preview failed:"),
                L("Add"),
                L("Clear"),
                L("Cleared"),
                L("Export…"),
                L("PNG image"),
                L("Unable to save PNG:"),
                L("Fit"),
                L("Scale the spectrogram to fit entirely inside the window while preserving its aspect ratio."),
                L("Zoom out (Ctrl + mouse wheel also works)."),
                L("Zoom in (Ctrl + mouse wheel also works)."),
                L("Show the image at its native pixel size."),
                L("Full-resolution zoom unavailable; preview scaling will be used."),
                L("Show frequency guide lines"),
                L("Frequency guides"),
                L("Visual guides only, not an automatic cutoff verdict. Lines: 16 and 20 kHz; Hi-Res also adds 22.05, 24 and 48 kHz below Nyquist."),
                L("Average"),
                L("Average FFT dB levels over each time column, similar to Spek. Real transients are softened too; this is an alternative view, not a cleanup filter."),
                tempDirectoryOverride ?? "",
                L("Full screen"),
                L("Exit full screen"),
                uiFontFamily,
                uiFontSize,
                uiFontBold,
                L("Drop an audio file here"),
                L,
                ShowTakcRequiredWarning,
                spectroRemember, spectroGuides, spectroAverage);
            preview.RememberedOptionsChanged += (remember, guides, average) =>
            {
                spectroRemember = remember;
                spectroGuides = remember && guides;
                spectroAverage = remember && average;
                SaveSettings();
            };

            preview.AddRequested += () =>
            {
                if (isRunning || preparingInputs) return;
                List<string> selected = SelectAudioFiles(preview.DialogOwner, false);
                if (selected.Count > 0) OpenSpectrogramMode(selected[0]);
            };
            preview.ClearRequested += () => ClearSpectrogramPreview(preview);
            preview.NavigateRequested += direction => NavigateSpectrogram(preview, direction);
            preview.FilesDropped += paths => HandleSpectrogramFilesDropped(preview, paths);
            preview.Closed += (s, e) =>
            {
                if (ReferenceEquals(activeSpectrogramPreview, preview))
                    activeSpectrogramPreview = null;
            };
            preview.PngOptimizationEnabled = () => optimizePng;
            preview.ShowWarning = (owner, text, caption) =>
                LauncherMessageBox(owner, text, caption, MessageBoxButton.OK, MessageBoxImage.Warning);
            preview.SourceInitialized += (s, e) => ApplyWindowFrame(preview, true);
            return preview;
        }

        private void ClearSpectrogramPreview(SpectrogramPreviewWindow preview)
        {
            if (preview == null || !preview.IsVisible ||
                !ReferenceEquals(activeSpectrogramPreview, preview) ||
                string.IsNullOrWhiteSpace(preview.SourcePath))
                return;

            // Stops AW.exe and releases the bitmap/cache, but keeps this very window
            // (position, size, state) as the empty shell so Add remains available.
            preview.ResetToEmpty();
            UpdateTrackNavigation();
        }

        private void CloseActiveSpectrogramPreview()
        {
            var preview = activeSpectrogramPreview;
            activeSpectrogramPreview = null;
            if (preview != null)
            {
                try { preview.Close(); }
                catch { }
            }
        }

        private string FindTrackFullPath(TrackViewModel vm)
        {
            if (vm == null) return null;
            string fullPath = !string.IsNullOrEmpty(vm.FullPath) && File.Exists(vm.FullPath) ? vm.FullPath : null;
            foreach (string root in rootFolders)
            {
                if (fullPath != null) break;
                string candidate = Path.Combine(root, vm.FileName);
                if (File.Exists(candidate)) { fullPath = candidate; break; }
            }
            return fullPath;
        }

        private string GetTrackPathForCopy(TrackViewModel vm)
        {
            if (vm == null) return "";
            if (!string.IsNullOrWhiteSpace(vm.FullPath)) return vm.FullPath;
            string existing = FindTrackFullPath(vm);
            if (existing != null) return existing;
            return rootFolders.Count > 0 ? Path.Combine(rootFolders[0], vm.FileName) : vm.FileName;
        }

        private List<TrackViewModel> GetSelectedTracks()
        {
            if (listView == null) return new List<TrackViewModel>();
            return listView.SelectedItems.Cast<object>()
                .OfType<TrackViewModel>()
                .OrderBy(t => t.Index)
                .ToList();
        }

        private static ListViewItem FindListViewItem(DependencyObject dep)
        {
            // VisualTreeHelper.GetParent throws for non-visual elements (e.g. a Run inside a TextBlock),
            // so step through the logical tree for those.
            while (dep != null && !(dep is ListViewItem))
            {
                DependencyObject next = null;
                if (dep is Visual || dep is System.Windows.Media.Media3D.Visual3D)
                    next = VisualTreeHelper.GetParent(dep);
                else if (dep is FrameworkContentElement fce)
                    next = fce.Parent ?? fce.TemplatedParent;
                else
                    next = LogicalTreeHelper.GetParent(dep);
                dep = next;
            }
            return dep as ListViewItem;
        }

        private void ListView_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            ListViewItem item = FindListViewItem(e.OriginalSource as DependencyObject);
            if (item == null)
            {
                // No context menu on the empty area, column headers or scrollbar.
                e.Handled = true;
                return;
            }

            // Explorer-style behaviour: right-clicking inside a multi-selection keeps it;
            // right-clicking another row replaces the old selection with that row.
            if (!item.IsSelected)
            {
                listView.SelectedItems.Clear();
                item.IsSelected = true;
            }
            item.Focus();
        }

        private ContextMenu BuildTrackContextMenu()
        {
            var menu = new ContextMenu
            {
                Background = Theme.Brush("Surface"),
                Foreground = Theme.Brush("Text"),
                BorderBrush = Theme.Brush("LineStrong"),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(3),
                FontFamily = new FontFamily(uiFontFamily),
                FontSize = uiFontSize,
                FontWeight = uiFontBold ? FontWeights.SemiBold : FontWeights.Normal,
                HasDropShadow = true,
                StaysOpen = false
            };
            menu.Opened += (s, e) =>
            {
                menu.BeginAnimation(UIElement.OpacityProperty, null);
                menu.BeginAnimation(UIElement.OpacityProperty,
                    new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(UiMotion.Ms))
                    {
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                        FillBehavior = FillBehavior.HoldEnd
                    }, HandoffBehavior.SnapshotAndReplace);
            };
            menu.Closed += (s, e) =>
            {
                menu.BeginAnimation(UIElement.OpacityProperty, null);
                menu.Opacity = 1.0;
            };

            var itemStyle = (Style)XamlReader.Parse(Theme.Xaml(@"
                <Style TargetType='MenuItem'
                       xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                       xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
                    <Setter Property='Foreground' Value='$Text$'/>
                    <Setter Property='Background' Value='Transparent'/>
                    <Setter Property='Padding' Value='10,6,12,6'/>
                    <Setter Property='Template'>
                        <Setter.Value>
                            <ControlTemplate TargetType='MenuItem'>
                                <Border x:Name='ItemBorder' Background='Transparent' CornerRadius='3'>
                                    <Grid>
                                        <Border x:Name='HighlightSurface' Background='$RaisedHover$' CornerRadius='3'
                                                Opacity='0' IsHitTestVisible='False'/>
                                        <Grid Margin='{TemplateBinding Padding}'>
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
                                    </Grid>
                                </Border>
                                <ControlTemplate.Triggers>
                                    <Trigger Property='IsHighlighted' Value='True'>
                                        <Trigger.EnterActions><BeginStoryboard><Storyboard>
                                            <DoubleAnimation Storyboard.TargetName='HighlightSurface' Storyboard.TargetProperty='Opacity'
                                                             To='1' Duration='0:0:0.13'>
                                                <DoubleAnimation.EasingFunction><CubicEase EasingMode='EaseOut'/></DoubleAnimation.EasingFunction>
                                            </DoubleAnimation>
                                        </Storyboard></BeginStoryboard></Trigger.EnterActions>
                                        <Trigger.ExitActions><BeginStoryboard><Storyboard>
                                            <DoubleAnimation Storyboard.TargetName='HighlightSurface' Storyboard.TargetProperty='Opacity'
                                                             To='0' Duration='0:0:0.13'>
                                                <DoubleAnimation.EasingFunction><CubicEase EasingMode='EaseOut'/></DoubleAnimation.EasingFunction>
                                            </DoubleAnimation>
                                        </Storyboard></BeginStoryboard></Trigger.ExitActions>
                                    </Trigger>
                                    <Trigger Property='IsEnabled' Value='False'>
                                        <Setter TargetName='ItemBorder' Property='Opacity' Value='0.4'/>
                                    </Trigger>
                                </ControlTemplate.Triggers>
                            </ControlTemplate>
                        </Setter.Value>
                    </Setter>
                </Style>"));
            // The stock ContextMenu template draws a light icon gutter on the left; replace it with a plain themed surface.
            menu.Template = (ControlTemplate)XamlReader.Parse(Theme.Xaml(@"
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

            // No menu.ItemContainerStyle here: a Style with TargetType=MenuItem cannot be applied to a Separator
            // and throws when the menu opens (this was the crash). Every MenuItem gets itemStyle explicitly below.

            // Thin line instead of the stock Separator look; its own template keeps it independent of system styles.
            var separatorStyle = (Style)XamlReader.Parse(Theme.Xaml(@"
                <Style TargetType='Separator'
                       xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'>
                    <Setter Property='Margin' Value='5,3,5,3'/>
                    <Setter Property='Focusable' Value='False'/>
                    <Setter Property='Template'>
                        <Setter.Value>
                            <ControlTemplate TargetType='Separator'>
                                <Border Height='1' Background='$Line$' SnapsToDevicePixels='True'/>
                            </ControlTemplate>
                        </Setter.Value>
                    </Setter>
                </Style>"));

            trackOpenMenuItem = new MenuItem { Header = L("Open file"), Style = itemStyle };
            trackOpenMenuItem.Click += (s, e) =>
            {
                var selected = GetSelectedTracks();
                if (selected.Count == 1) OpenTrackFile(selected[0]);
            };

            trackInfoMenuItem = new MenuItem { Header = L("Track information"), Style = itemStyle };
            trackInfoMenuItem.Click += async (s, e) =>
            {
                var selected = GetSelectedTracks();
                if (selected.Count == 1) await ShowTrackInformationAsync(selected[0]);
            };

            trackFrequencyAnalysisMenuItem = new MenuItem { Header = L("Frequency analysis"), Style = itemStyle };
            trackFrequencyAnalysisMenuItem.Click += (s, e) =>
            {
                var selected = GetSelectedTracks();
                if (selected.Count == 1) OpenFrequencyAnalysis(selected[0]);
            };

            trackPreviewSpectrogramMenuItem = new MenuItem { Header = L("View spectrogram"), Style = itemStyle };
            trackPreviewSpectrogramMenuItem.Click += (s, e) =>
            {
                var selected = GetSelectedTracks();
                if (selected.Count == 1) OpenSpectrogramPreview(selected[0]);
            };

            trackShowFolderMenuItem = new MenuItem { Header = L("Show in folder"), Style = itemStyle };
            trackShowFolderMenuItem.Click += (s, e) =>
            {
                var selected = GetSelectedTracks();
                if (selected.Count == 1) ShowTrackInFolder(selected[0]);
            };

            trackContextFirstSeparator = new Separator { Style = separatorStyle };

            trackCopyNamesMenuItem = new MenuItem { Header = L("Copy filenames"), InputGestureText = "Ctrl+C", Style = itemStyle };
            trackCopyNamesMenuItem.Click += (s, e) => CopySelectedTrackNames();

            trackCopyPathsMenuItem = new MenuItem { Header = L("Copy full paths"), InputGestureText = "Ctrl+Shift+C", Style = itemStyle };
            trackCopyPathsMenuItem.Click += (s, e) => CopySelectedTrackPaths();

            trackContextSecondSeparator = new Separator { Style = separatorStyle };

            trackRemoveMenuItem = new MenuItem { Header = L("Remove from list"), Style = itemStyle };
            trackRemoveMenuItem.Click += (s, e) => RemoveSelectedFromQueue();

            menu.Items.Add(trackOpenMenuItem);
            menu.Items.Add(trackInfoMenuItem);
            // Keep Real-Time Preview before Frequency Analysis, matching the More menu.
            menu.Items.Add(trackPreviewSpectrogramMenuItem);
            menu.Items.Add(trackFrequencyAnalysisMenuItem);
            menu.Items.Add(trackShowFolderMenuItem);
            menu.Items.Add(trackContextFirstSeparator);
            menu.Items.Add(trackCopyNamesMenuItem);
            menu.Items.Add(trackCopyPathsMenuItem);
            menu.Items.Add(trackContextSecondSeparator);
            menu.Items.Add(trackRemoveMenuItem);
            ApplyTrackContextMenuFont(menu);
            return menu;
        }

        // The menu lives in its own popup tree, so inherited typography is not reliable:
        // set family, size and weight explicitly on the menu and on every item.
        private void ApplyTrackContextMenuFont(ContextMenu menu)
        {
            if (menu == null) return;
            var family = new FontFamily(uiFontFamily);
            FontWeight weight = uiFontBold ? FontWeights.SemiBold : FontWeights.Normal;
            menu.FontFamily = family;
            menu.FontSize = uiFontSize;
            menu.FontWeight = weight;
            foreach (object entry in menu.Items)
            {
                var item = entry as MenuItem;
                if (item == null) continue;
                item.FontFamily = family;
                item.FontSize = uiFontSize;
                item.FontWeight = weight;
            }
        }

        private bool CanRemoveSelectedFromQueue(List<TrackViewModel> selected)
        {
            return selected != null && selected.Count > 0 &&
                   !isRunning && !preparingInputs &&
                   tracks.Count > 0 &&
                   tracks.All(t => t.IsWaitingForStart && !t.IsDone && t.Progress == 0 && !string.IsNullOrWhiteSpace(t.FullPath)) &&
                   selected.All(t => t.IsWaitingForStart);
        }

        private void UpdateTrackContextMenu()
        {
            List<TrackViewModel> selected = GetSelectedTracks();
            bool oneSelected = selected.Count == 1;
            trackOpenMenuItem.Visibility = oneSelected ? Visibility.Visible : Visibility.Collapsed;
            trackInfoMenuItem.Visibility = oneSelected ? Visibility.Visible : Visibility.Collapsed;
            trackFrequencyAnalysisMenuItem.Visibility = oneSelected ? Visibility.Visible : Visibility.Collapsed;
            trackPreviewSpectrogramMenuItem.Visibility = oneSelected ? Visibility.Visible : Visibility.Collapsed;
            trackShowFolderMenuItem.Visibility = oneSelected ? Visibility.Visible : Visibility.Collapsed;
            string previewPath = oneSelected ? FindTrackFullPath(selected[0]) : null;
            bool awAvailable = File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "AW.exe"));
            bool ffprobeAvailable = FindExternalTool("ffprobe.exe") != null;
            bool onePathAvailable = !string.IsNullOrWhiteSpace(previewPath) && File.Exists(previewPath);
            trackInfoMenuItem.IsEnabled = onePathAvailable && ffprobeAvailable;
            // Explain why the item is greyed out when the helper is missing.
            ToolTipService.SetShowOnDisabled(trackInfoMenuItem, true);
            trackInfoMenuItem.ToolTip = ffprobeAvailable ? null : L("ffprobe.exe was not found in the tools folder or next to the program.");
            trackFrequencyAnalysisMenuItem.IsEnabled = !isRunning && !preparingInputs && onePathAvailable && awAvailable;
            trackPreviewSpectrogramMenuItem.IsEnabled = !isRunning && onePathAvailable && awAvailable;
            trackContextFirstSeparator.Visibility = selected.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            trackContextSecondSeparator.Visibility = CanRemoveSelectedFromQueue(selected)
                ? Visibility.Visible : Visibility.Collapsed;
            trackRemoveMenuItem.Visibility = CanRemoveSelectedFromQueue(selected)
                ? Visibility.Visible : Visibility.Collapsed;
            trackCopyNamesMenuItem.Header = L(selected.Count == 1 ? "Copy filename" : "Copy filenames");
            trackCopyPathsMenuItem.Header = L(selected.Count == 1 ? "Copy full path" : "Copy full paths");
            // Enter does the same as a double-click: show it next to that command.
            foreach (string[] action in DoubleClickActions)
            {
                MenuItem actionItem = MenuItemForAction(action[0]);
                actionItem.InputGestureText = action[0] == doubleClickAction ? "Enter" : "";
            }
            trackCopyNamesMenuItem.IsEnabled = selected.Count > 0;
            trackCopyPathsMenuItem.IsEnabled = selected.Count > 0;
        }

        private void ShowTrackInFolder(TrackViewModel vm)
        {
            string fullPath = FindTrackFullPath(vm);
            if (fullPath == null)
            {
                string missing = !string.IsNullOrWhiteSpace(vm.FullPath)
                    ? vm.FullPath
                    : (rootFolders.Count > 0 ? Path.Combine(rootFolders[0], vm.FileName) : vm.FileName);
                LauncherMessageBox(L("File not found:") + "\n" + missing, AppTitle,
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = "/select," + QuoteArg(fullPath),
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                LauncherMessageBox(L("Unable to open file:") + "\n\n" + ex.Message, AppTitle,
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private sealed class QueueRemovalUndoSnapshot
        {
            public List<string> OriginalInputPaths { get; set; }
            public List<string> ExpectedInputPaths { get; set; }
            public List<string> RemovedTrackPaths { get; set; }
        }

        private sealed class TrackInfoDocument
        {
            public string FileName { get; set; }
            public string FullPath { get; set; }
            public List<TrackInfoSection> Sections { get; } = new List<TrackInfoSection>();
        }

        private sealed class TrackInfoSection
        {
            public string Key { get; set; }
            public string Title { get; set; }
            public List<TrackInfoField> Fields { get; } = new List<TrackInfoField>();
        }

        private sealed class TrackInfoField
        {
            public string Key { get; set; }
            public string Label { get; set; }
            public string Value { get; set; }
        }

        // True while ffprobe is still reading the file, so a second click cannot open a second window.
        private bool trackInfoOpening;

        // Track information is prepared in the background (prefetch on context-menu open) and kept per file,
        // so the window can open without waiting for ffprobe. An entry is valid only while the file's size and
        // modification time are unchanged; the key also carries the UI language because labels are localized.
        private sealed class TrackInfoCacheEntry
        {
            public long Length;
            public long WriteTicks;
            public Task<TrackInfoDocument> Work;
        }
        private readonly Dictionary<string, TrackInfoCacheEntry> trackInfoCache =
            new Dictionary<string, TrackInfoCacheEntry>(StringComparer.OrdinalIgnoreCase);
        private readonly object trackInfoCacheLock = new object();
        private const int TrackInfoCacheLimit = 64;
        private bool trackInfoProbeWarmed;

        // Hidden ini key "TrackInfoLog=1": writes per-stage timings to AWLauncher_trackinfo.log. Off by default.
        private volatile bool trackInfoLog;
        private static readonly object TrackInfoLogLock = new object();
        private void TrackInfoLogLine(string message)
        {
            if (!trackInfoLog) return;
            try
            {
                string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "AWLauncher_trackinfo.log");
                string line = DateTime.Now.ToString("O", CultureInfo.InvariantCulture) + " " + message + Environment.NewLine;
                lock (TrackInfoLogLock)
                {
                    if (File.Exists(path) && new FileInfo(path).Length > 256L * 1024L) File.Delete(path);
                    File.AppendAllText(path, line, new UTF8Encoding(false));
                }
            }
            catch { }
        }

        private Task<TrackInfoDocument> GetTrackInfoDocumentTask(string probePath, string fullPath, string reason)
        {
            long length = 0, writeTicks = 0;
            try
            {
                var info = new FileInfo(fullPath);
                length = info.Length;
                writeTicks = info.LastWriteTimeUtc.Ticks;
            }
            catch { }
            string key = (uiLanguage ?? "") + "|" + fullPath;
            lock (trackInfoCacheLock)
            {
                if (trackInfoCache.TryGetValue(key, out TrackInfoCacheEntry entry) &&
                    entry.Length == length && entry.WriteTicks == writeTicks &&
                    !entry.Work.IsFaulted && !entry.Work.IsCanceled)
                {
                    TrackInfoLogLine("[" + reason + "] cache hit (" + (entry.Work.IsCompleted ? "ready" : "in progress") + ") " + fullPath);
                    return entry.Work;
                }
                if (trackInfoCache.Count >= TrackInfoCacheLimit) trackInfoCache.Clear();
                Task<TrackInfoDocument> task = Task.Run(() =>
                {
                    var watch = Stopwatch.StartNew();
                    TrackInfoDocument built = BuildTrackInfoDocument(probePath, fullPath);
                    TrackInfoLogLine("[" + reason + "] document built in " + watch.ElapsedMilliseconds + " ms: " + fullPath);
                    return built;
                });
                trackInfoCache[key] = new TrackInfoCacheEntry { Length = length, WriteTicks = writeTicks, Work = task };
                return task;
            }
        }

        // Starts preparing Track information for the single selected file while the context menu is open.
        private void PrefetchTrackInformationForSelection()
        {
            try
            {
                if (listView == null || listView.SelectedItems.Count != 1) return;
                List<TrackViewModel> selected = GetSelectedTracks();
                if (selected.Count != 1) return;
                string fullPath = FindTrackFullPath(selected[0]);
                if (string.IsNullOrWhiteSpace(fullPath)) return;
                string probePath = FindExternalTool("ffprobe.exe");
                if (probePath == null) return;
                GetTrackInfoDocumentTask(probePath, fullPath, "prefetch");
            }
            catch { }
        }

        // One throw-away ffprobe run shortly after start: loads ffprobe.exe into the OS file cache and lets
        // antivirus scan it once, so the first real Track information request does not pay that cost.
        private void WarmTrackInfoProbe()
        {
            if (trackInfoProbeWarmed) return;
            trackInfoProbeWarmed = true;
            Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(1500).ConfigureAwait(false);
                    string probePath = FindExternalTool("ffprobe.exe");
                    if (probePath == null) return;
                    var watch = Stopwatch.StartNew();
                    var psi = new ProcessStartInfo
                    {
                        FileName = probePath,
                        Arguments = "-version",
                        WorkingDirectory = Path.GetDirectoryName(probePath),
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    };
                    using (var process = Process.Start(psi))
                    {
                        if (process == null) return;
                        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
                        Task<string> stderr = process.StandardError.ReadToEndAsync();
                        if (!process.WaitForExit(10000))
                        {
                            try { process.Kill(); } catch { }
                            return;
                        }
                        Task.WaitAll(new Task[] { stdout, stderr }, 2000);
                    }
                    TrackInfoLogLine("ffprobe warm-up finished in " + watch.ElapsedMilliseconds + " ms");
                }
                catch { }
            });
        }

        // External helper lookup, same priority as AW.py: the tools folder first, then next to AW.exe
        // (the old layout). Returns null when the file is in neither place.
        private static string FindExternalTool(string fileName)
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string inTools = Path.Combine(baseDir, "tools", fileName);
            if (File.Exists(inTools)) return inTools;
            string besideExe = Path.Combine(baseDir, fileName);
            return File.Exists(besideExe) ? besideExe : null;
        }

        private async Task ShowTrackInformationAsync(TrackViewModel vm)
        {
            if (vm == null || trackInfoOpening) return;
            string fullPath = FindTrackFullPath(vm);
            if (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath))
            {
                LauncherMessageBox(this, L("File not found:") + "\n" + (fullPath ?? vm.FileName), AppTitle,
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            string probePath = FindExternalTool("ffprobe.exe");
            if (probePath == null)
            {
                LauncherMessageBox(this, L("ffprobe.exe was not found in the tools folder or next to the program."), L("Track information"),
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            trackInfoOpening = true;
            try
            {
                var clickWatch = Stopwatch.StartNew();
                // Usually already prepared by the prefetch that started when the context menu opened.
                Task<TrackInfoDocument> documentTask = GetTrackInfoDocumentTask(probePath, fullPath, "click");
                bool wasReady = documentTask.IsCompleted;
                // The wait cursor appears only if the data is genuinely not ready yet.
                if (!wasReady) Mouse.OverrideCursor = Cursors.Wait;
                TrackInfoDocument document = await documentTask;
                long waitedMs = clickWatch.ElapsedMilliseconds;
                // Restore the cursor before the window appears; the finally block is then a no-op for it.
                Mouse.OverrideCursor = null;
                ShowTrackInformationWindow(fullPath, document);
                TrackInfoLogLine("click: data " + (wasReady ? "was ready" : "awaited " + waitedMs + " ms") +
                    ", window shown after " + clickWatch.ElapsedMilliseconds + " ms total");
            }
            catch (Exception ex)
            {
                Mouse.OverrideCursor = null;
                LauncherMessageBox(this, L("Unable to open file:") + "\n\n" + ex.Message, L("Track information"),
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                Mouse.OverrideCursor = null;
                trackInfoOpening = false;
            }
        }

        private TrackInfoDocument BuildTrackInfoDocument(string probePath, string fullPath)
        {
            // The extra ffprobe passes (full packet scan for Vorbis / Musepack SV8, stream-tag lookup for Opus)
            // used to start only after the main probe finished. When the file type already tells that they are
            // likely needed, they now run in parallel with the main probe, so the waits overlap instead of adding up.
            string fileExt = "";
            try { fileExt = (Path.GetExtension(fullPath) ?? "").ToLowerInvariant(); } catch { }
            var extraProbeCts = new CancellationTokenSource();
            Task<PacketScanResult> earlyPacketScan = null;
            Task<string> earlyOpusAlbum = null;
            if (fileExt == ".ogg" || fileExt == ".oga" ||
                (fileExt == ".mpc" && ReadMusepackSv8Duration(fullPath, "").HasValue))
            {
                CancellationToken scanToken = extraProbeCts.Token;
                earlyPacketScan = Task.Run(() => ScanTrackPackets(probePath, fullPath, scanToken));
            }
            if (fileExt == ".opus")
                earlyOpusAlbum = Task.Run(() => { try { return ReadOpusStreamAlbum(probePath, fullPath); } catch { return ""; } });

            string output;
            var probeWatch = Stopwatch.StartNew();
            try { output = RunTrackInfoProbe(probePath, fullPath); }
            catch { extraProbeCts.Cancel(); throw; }
            TrackInfoLogLine("main ffprobe finished in " + probeWatch.ElapsedMilliseconds + " ms: " + fullPath);
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var formatTagList = new List<KeyValuePair<string, string>>();
            var streamTagList = new List<KeyValuePair<string, string>>();
            var sectionStack = new Stack<string>();
            string section = "";
            foreach (string rawLine in (output ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = rawLine.Trim();
                if (line.Length == 0) continue;
                if (line[0] == '[' && line[line.Length - 1] == ']')
                {
                    string name = line.Substring(1, line.Length - 2);
                    if (name.StartsWith("/", StringComparison.Ordinal))
                    {
                        if (sectionStack.Count > 0) sectionStack.Pop();
                        section = sectionStack.Count > 0 ? sectionStack.Peek() : "";
                    }
                    else
                    {
                        section = name.ToLowerInvariant();
                        sectionStack.Push(section);
                    }
                    continue;
                }
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line.Substring(0, eq).Trim();
                string value = line.Substring(eq + 1).Trim();
                if (key.StartsWith("TAG:", StringComparison.OrdinalIgnoreCase))
                {
                    string tagName = key.Substring(4).Trim();
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        if (section == "format") formatTagList.Add(new KeyValuePair<string, string>(tagName, value));
                        else if (section == "stream") streamTagList.Add(new KeyValuePair<string, string>(tagName, value));
                    }
                    key = "tag_" + tagName;
                }
                if (key.StartsWith("DISPOSITION:", StringComparison.OrdinalIgnoreCase)) continue;
                string fullKey = (string.IsNullOrEmpty(section) ? "root" : section) + "." + key;
                if (!string.IsNullOrWhiteSpace(value)) values[fullKey] = value;
            }

            string Get(string key) => values.TryGetValue(key, out string value) ? value : "";
            string GetUseful(string key)
            {
                string value = Get(key);
                if (string.IsNullOrWhiteSpace(value) ||
                    string.Equals(value, "N/A", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(value, "unknown", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(value, "unspecified", StringComparison.OrdinalIgnoreCase))
                    return "";
                return value.Trim();
            }
            string FormatDuration(string raw)
            {
                if (!decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal seconds) || seconds <= 0m)
                    return "";
                decimal ticksValue;
                try { ticksValue = decimal.Round(seconds * TimeSpan.TicksPerSecond, 0, MidpointRounding.AwayFromZero); }
                catch { return ""; }
                if (ticksValue <= 0m || ticksValue > TimeSpan.MaxValue.Ticks) return "";
                TimeSpan span;
                try { span = TimeSpan.FromTicks(decimal.ToInt64(ticksValue)); }
                catch { return ""; }
                long hours = span.Ticks / TimeSpan.TicksPerHour;
                return hours.ToString("00", CultureInfo.InvariantCulture) + ":" +
                    span.Minutes.ToString("00", CultureInfo.InvariantCulture) + ":" +
                    span.Seconds.ToString("00", CultureInfo.InvariantCulture) + "." +
                    span.Milliseconds.ToString("000", CultureInfo.InvariantCulture);
            }
            string ResolveStreamDuration()
            {
                string direct = GetUseful("stream.duration");
                if (decimal.TryParse(direct, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal directSeconds) &&
                    directSeconds > 0m && directSeconds * TimeSpan.TicksPerSecond <= TimeSpan.MaxValue.Ticks)
                    return directSeconds.ToString("0.#########", CultureInfo.InvariantCulture);

                string durationTsText = GetUseful("stream.duration_ts");
                string timeBase = GetUseful("stream.time_base");
                if (!long.TryParse(durationTsText, NumberStyles.Integer, CultureInfo.InvariantCulture, out long durationTs) || durationTs <= 0)
                    return "";
                Match ratio = Regex.Match(timeBase ?? "", @"^\s*(?<num>\d+)\s*/\s*(?<den>\d+)\s*$");
                if (!ratio.Success ||
                    !decimal.TryParse(ratio.Groups["num"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out decimal numerator) ||
                    !decimal.TryParse(ratio.Groups["den"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out decimal denominator) ||
                    numerator <= 0m || denominator <= 0m)
                    return "";
                try
                {
                    decimal computed = (decimal)durationTs * numerator / denominator;
                    if (computed <= 0m || computed * TimeSpan.TicksPerSecond > TimeSpan.MaxValue.Ticks) return "";
                    return computed.ToString("0.#########", CultureInfo.InvariantCulture);
                }
                catch { return ""; }
            }
            string FormatSampleRate(string raw)
            {
                if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int hz) || hz <= 0) return "";
                return hz >= 1000
                    ? (hz / 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + " kHz"
                    : hz.ToString(CultureInfo.InvariantCulture) + " Hz";
            }
            string FormatBitrate(string raw)
            {
                if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double rate) ||
                    double.IsNaN(rate) || double.IsInfinity(rate) || rate <= 0.0) return "";
                return (rate / 1000.0).ToString("0.#", CultureInfo.InvariantCulture) + " kbps";
            }
            string FormatFileSize(string raw)
            {
                if (!long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long bytes) || bytes < 0) return "";
                string[] units = { "B", "KiB", "MiB", "GiB", "TiB" };
                double size = bytes;
                int unit = 0;
                while (size >= 1024.0 && unit < units.Length - 1) { size /= 1024.0; unit++; }
                return size.ToString(unit == 0 ? "0" : "0.##", CultureInfo.InvariantCulture) + " " + units[unit] +
                    " (" + bytes.ToString("N0", CultureInfo.InvariantCulture) + " bytes)";
            }

            string formatName = FriendlyContainerName(GetUseful("format.format_name"), fullPath);
            string formatDuration = GetUseful("format.duration");
            string streamDuration = ResolveStreamDuration();
            // Musepack SV8: replace FFprobe's block-truncated duration with the exact sample count from the SH packet.
            double? sv8Seconds = ReadMusepackSv8Duration(fullPath, GetUseful("stream.sample_rate"));
            if (sv8Seconds.HasValue)
            {
                string exact = sv8Seconds.Value.ToString("R", CultureInfo.InvariantCulture);
                formatDuration = exact;
                streamDuration = exact;
            }

            string durationForPacketRate = !string.IsNullOrWhiteSpace(streamDuration) ? streamDuration : formatDuration;
            string streamCodecName = GetUseful("stream.codec_name");
            bool isVorbis = string.Equals(streamCodecName, "vorbis", StringComparison.OrdinalIgnoreCase);
            string streamBitrate = FormatBitrate(GetUseful("stream.bit_rate"));
            // Vorbis may report a nominal header bitrate. Prefer measured packet bitrate when available.
            if (sv8Seconds.HasValue || isVorbis || string.IsNullOrWhiteSpace(streamBitrate))
            {
                double durationSeconds;
                if (!double.TryParse(durationForPacketRate, NumberStyles.Float, CultureInfo.InvariantCulture, out durationSeconds) || durationSeconds <= 0.0)
                    durationSeconds = 0.0;
                var packetWatch = Stopwatch.StartNew();
                double? packetRate;
                if (earlyPacketScan != null)
                {
                    // Already running (or finished) next to the main probe.
                    PacketScanResult scan = null;
                    try { scan = earlyPacketScan.Result; } catch { }
                    packetRate = ComputePacketAverageBitrate(scan, durationSeconds, sv8Seconds.HasValue);
                }
                else
                    packetRate = RunTrackPacketAverageBitrate(probePath, fullPath, durationSeconds, sv8Seconds.HasValue);
                TrackInfoLogLine("packet bitrate stage waited " + packetWatch.ElapsedMilliseconds + " ms (" +
                    (earlyPacketScan != null ? "parallel" : "sequential") + ")");
                if (packetRate.HasValue)
                    streamBitrate = packetRate.Value.ToString("0.#", CultureInfo.InvariantCulture) + " kbps (from audio packets)";
                else if (isVorbis && !string.IsNullOrWhiteSpace(streamBitrate))
                    streamBitrate += " (nominal)";
            }
            else
            {
                // The speculative packet scan is not needed for this file.
                extraProbeCts.Cancel();
            }

            long fileSizeBytes = 0;
            long.TryParse(GetUseful("format.size"), NumberStyles.Integer, CultureInfo.InvariantCulture, out fileSizeBytes);
            if (fileSizeBytes <= 0)
            {
                try { fileSizeBytes = new FileInfo(fullPath).Length; }
                catch { fileSizeBytes = 0; }
            }
            string fileSize = fileSizeBytes > 0
                ? FormatFileSize(fileSizeBytes.ToString(CultureInfo.InvariantCulture))
                : FormatFileSize(GetUseful("format.size"));
            string overallBitrate = sv8Seconds.HasValue ? "" : FormatBitrate(GetUseful("format.bit_rate"));
            if (string.IsNullOrWhiteSpace(overallBitrate))
            {
                double seconds;
                bool hasDuration = double.TryParse(formatDuration, NumberStyles.Float, CultureInfo.InvariantCulture, out seconds) && seconds > 0.0;
                if (!hasDuration)
                    hasDuration = double.TryParse(streamDuration, NumberStyles.Float, CultureInfo.InvariantCulture, out seconds) && seconds > 0.0;
                if (hasDuration && fileSizeBytes > 0)
                    overallBitrate = FormatBitrate((fileSizeBytes * 8.0 / seconds).ToString(CultureInfo.InvariantCulture));
            }

            var document = new TrackInfoDocument
            {
                FileName = Path.GetFileName(fullPath),
                FullPath = fullPath
            };
            void AddField(TrackInfoSection target, string key, string label, string value)
            {
                string clean = (value ?? "").Trim();
                if (string.IsNullOrWhiteSpace(clean) ||
                    string.Equals(clean, "N/A", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(clean, "unknown", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(clean, "unspecified", StringComparison.OrdinalIgnoreCase)) return;
                target.Fields.Add(new TrackInfoField { Key = key, Label = label, Value = clean });
            }

            var general = new TrackInfoSection { Key = "General", Title = L("General") };
            AddField(general, "container_format", L("Container format"), formatName);
            AddField(general, "file_size", L("File size"), fileSize);
            string sampleCount = "";
            if (GetTrackEncodingKind(GetUseful("stream.codec_name")) == "lossless" &&
                long.TryParse(GetUseful("stream.duration_ts"), NumberStyles.Integer, CultureInfo.InvariantCulture, out long sampleDurationTs) && sampleDurationTs > 0 &&
                int.TryParse(GetUseful("stream.sample_rate"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int exactSampleRate) && exactSampleRate > 0)
            {
                Match sampleTimeBase = Regex.Match(GetUseful("stream.time_base"), @"^\s*(?<num>\d+)\s*/\s*(?<den>\d+)\s*$");
                if (sampleTimeBase.Success && sampleTimeBase.Groups["num"].Value == "1" &&
                    long.TryParse(sampleTimeBase.Groups["den"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long sampleTimeBaseDenominator) &&
                    sampleTimeBaseDenominator == exactSampleRate)
                    sampleCount = sampleDurationTs.ToString("N0", CultureInfo.InvariantCulture);
            }
            // Like foobar2000: one line, "00:04:33.093 (13,108,472 samples)".
            string durationText = FormatDuration(formatDuration);
            if (string.IsNullOrEmpty(durationText)) durationText = FormatDuration(streamDuration);
            if (!string.IsNullOrEmpty(durationText) && !string.IsNullOrEmpty(sampleCount))
                durationText += " (" + sampleCount + " " + L("samples") + ")";
            AddField(general, "duration", L("Duration"), durationText);
            AddField(general, "overall_bit_rate", L("Overall bitrate"), overallBitrate);

            // Metadata: container tags take priority; stream tags fill missing fields or add distinct values.
            var metadataTags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            void AddMetadataTags(IEnumerable<KeyValuePair<string, string>> tags)
            {
                foreach (var tag in tags)
                {
                    string key = NormalizeTrackInfoTagKey(tag.Key);
                    string value = TrackInfoTagText(tag.Value).Trim();
                    if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(value) ||
                        string.Equals(value, "N/A", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(value, "unknown", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(value, "unspecified", StringComparison.OrdinalIgnoreCase) ||
                        (key == "language" && string.Equals(value, "und", StringComparison.OrdinalIgnoreCase)) ||
                        key == "handler_name" || key == "vendor_id" || key == "major_brand" ||
                        key == "minor_version" || key == "compatible_brands") continue;

                    if (!metadataTags.TryGetValue(key, out string existing))
                    {
                        metadataTags[key] = value;
                        continue;
                    }
                    bool alreadyPresent = existing.Split(new[] { " / " }, StringSplitOptions.RemoveEmptyEntries)
                        .Any(part => string.Equals(part.Trim(), value, StringComparison.OrdinalIgnoreCase));
                    if (!alreadyPresent && existing.Length < 600)
                        metadataTags[key] = TrackInfoTagText(existing + " / " + value);
                }
            }
            AddMetadataTags(formatTagList);
            AddMetadataTags(streamTagList);

            void SplitIndexTotal(string indexKey, string totalKey)
            {
                if (!metadataTags.TryGetValue(indexKey, out string indexValue)) return;
                Match match = Regex.Match(indexValue ?? "", @"^\s*(\d+)\s*/\s*(\d+)\s*$");
                if (!match.Success) return;
                metadataTags[indexKey] = match.Groups[1].Value;
                if (!metadataTags.ContainsKey(totalKey)) metadataTags[totalKey] = match.Groups[2].Value;
            }
            SplitIndexTotal("track", "track_total");
            SplitIndexTotal("disc", "disc_total");

            // Derive Year only when the dedicated tag is absent and Date is an exact supported format.
            if (!metadataTags.ContainsKey("year") && metadataTags.TryGetValue("date", out string dateValue))
            {
                string year = "";
                if (Regex.IsMatch(dateValue ?? "", @"^\d{4}$"))
                    year = dateValue;
                else if (DateTime.TryParseExact(dateValue, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out DateTime parsedDate))
                    year = parsedDate.Year.ToString("0000", CultureInfo.InvariantCulture);
                if (!string.IsNullOrEmpty(year)) metadataTags["year"] = year;
            }

            // Only explicit format-specific subsong metadata is accepted. Stream index and
            // ordinary track number are not substitutes for a subsong index.
            string explicitSubsong = "";
            foreach (string subsongKey in new[] { "subsong_index", "subsongindex" })
            {
                if (metadataTags.TryGetValue(subsongKey, out string subsongValue) &&
                    Regex.IsMatch(subsongValue ?? "", @"^\s*\d+\s*$"))
                {
                    explicitSubsong = subsongValue.Trim();
                    metadataTags.Remove(subsongKey);
                    break;
                }
            }
            AddField(general, "subsong_index", L("Subsong index"), explicitSubsong);

            bool isOpusFile = fileExt == ".opus";
            if (!metadataTags.ContainsKey("album") && isOpusFile)
            {
                try
                {
                    string opusAlbum = earlyOpusAlbum != null ? earlyOpusAlbum.Result : ReadOpusStreamAlbum(probePath, fullPath);
                    if (!string.IsNullOrWhiteSpace(opusAlbum)) metadataTags["album"] = opusAlbum;
                }
                catch { }
            }

            string MetadataLabel(string key)
            {
                switch (key)
                {
                    case "title": return L("Track title");
                    case "artist": return L("Artist");
                    case "album_artist": return L("Album artist");
                    case "album": return L("Album title");
                    case "date": return L("Date");
                    case "year": return L("Year");
                    case "original_date": return L("Original date");
                    case "genre": return L("Genre");
                    case "track": return L("Track number");
                    case "track_total": return L("Total tracks");
                    case "disc": return L("Disc number");
                    case "disc_total": return L("Total discs");
                    case "composer": return L("Composer");
                    case "comment": return L("Comment");
                    case "description": return L("Description");
                    case "remixer": return L("Remixer");
                    case "initial_key": return L("Initial key");
                    case "sort_title": return L("Sort title");
                    case "sort_artist": return L("Sort artist");
                    case "sort_album_artist": return L("Sort album artist");
                    case "barcode": return L("Barcode");
                    case "explicit": return L("Explicit");
                    case "compilation": return L("Compilation");
                    case "language": return L("Language");
                    case "encoder": return L("Encoder");
                    case "publisher": return L("Publisher");
                    case "label": return L("Label");
                    case "copyright": return L("Copyright");
                    case "bpm": return L("BPM");
                    case "isrc": return L("ISRC");
                    case "catalog_number": return L("Catalog number");
                    case "grouping": return L("Grouping");
                    case "lyrics": return L("Lyrics");
                    case "conductor": return L("Conductor");
                    case "lyricist": return L("Lyricist");
                    case "performer": return L("Performer");
                    case "producer": return L("Producer");
                    case "engineer": return L("Engineer");
                    case "encoded_by": return L("Encoded by");
                    case "website": return L("Website");
                    case "mood": return L("Mood");
                    case "replaygain_track_gain": return L("ReplayGain track gain");
                    case "replaygain_album_gain": return L("ReplayGain album gain");
                    default:
                        string[] words = key.Split(new[] { '_' }, StringSplitOptions.RemoveEmptyEntries);
                        return string.Join(" ", words.Select(word =>
                        {
                            if (string.Equals(word, "bpm", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(word, "isrc", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(word, "url", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(word, "upc", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(word, "ean", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(word, "id", StringComparison.OrdinalIgnoreCase)) return word.ToUpperInvariant();
                            if (string.Equals(word, "musicbrainz", StringComparison.OrdinalIgnoreCase)) return "MusicBrainz";
                            return word.Length == 0 ? word : char.ToUpperInvariant(word[0]) + word.Substring(1);
                        }));
                }
            }

            string[] metadataOrder =
            {
                "artist", "title", "album", "date", "year", "original_date", "genre", "composer",
                "conductor", "performer", "lyricist", "album_artist", "track", "track_total", "disc", "disc_total",
                "comment", "description", "grouping", "copyright", "encoder", "encoded_by", "publisher", "label",
                "catalog_number", "barcode", "isrc", "explicit", "compilation", "language", "remixer", "bpm",
                "initial_key", "producer", "engineer", "lyrics", "website", "mood", "sort_title", "sort_artist",
                "sort_album_artist", "replaygain_track_gain", "replaygain_album_gain"
            };
            var metadataSection = new TrackInfoSection { Key = "Metadata", Title = L("Metadata") };
            var emitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string key in metadataOrder)
            {
                if (metadataTags.TryGetValue(key, out string value))
                    AddField(metadataSection, key, MetadataLabel(key), value);
                emitted.Add(key);
            }
            foreach (var pair in metadataTags.Where(pair => !emitted.Contains(pair.Key))
                .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
                AddField(metadataSection, pair.Key, MetadataLabel(pair.Key), pair.Value);

            // Audio section: merge a layout into Channels only when it is a known standard layout
            // whose channel count exactly matches FFprobe's channel count.
            string codecName = GetUseful("stream.codec_name");
            bool isDsd = IsDsdCodec(codecName);
            string rawChannels = GetUseful("stream.channels");
            string rawLayout = GetUseful("stream.channel_layout");
            string channelsText = rawChannels;
            string separateLayout = rawLayout;
            if (int.TryParse(rawChannels, NumberStyles.Integer, CultureInfo.InvariantCulture, out int channelCount) && channelCount > 0)
            {
                string normalizedLayout = (rawLayout ?? "").Trim().ToLowerInvariant().Replace(" ", "");
                int expectedChannels = 0;
                string canonicalLayout = "";
                switch (normalizedLayout)
                {
                    case "mono": expectedChannels = 1; canonicalLayout = "mono"; break;
                    case "stereo": expectedChannels = 2; canonicalLayout = "stereo"; break;
                    case "2.1": expectedChannels = 3; canonicalLayout = "2.1"; break;
                    case "3.0": expectedChannels = 3; canonicalLayout = "3.0"; break;
                    case "quad": expectedChannels = 4; canonicalLayout = "quad"; break;
                    case "4.0": expectedChannels = 4; canonicalLayout = "4.0"; break;
                    case "5.0": expectedChannels = 5; canonicalLayout = "5.0"; break;
                    case "5.0(side)": expectedChannels = 5; canonicalLayout = "5.0(side)"; break;
                    case "5.1": expectedChannels = 6; canonicalLayout = "5.1"; break;
                    case "5.1(side)": expectedChannels = 6; canonicalLayout = "5.1(side)"; break;
                    case "6.0": expectedChannels = 6; canonicalLayout = "6.0"; break;
                    case "6.1": expectedChannels = 7; canonicalLayout = "6.1"; break;
                    case "7.0": expectedChannels = 7; canonicalLayout = "7.0"; break;
                    case "7.1": expectedChannels = 8; canonicalLayout = "7.1"; break;
                    case "7.1(wide)": expectedChannels = 8; canonicalLayout = "7.1(wide)"; break;
                    case "7.1(wide-side)": expectedChannels = 8; canonicalLayout = "7.1(wide-side)"; break;
                }
                if (expectedChannels == channelCount && canonicalLayout.Length > 0)
                {
                    channelsText = channelCount.ToString(CultureInfo.InvariantCulture) + " (" + canonicalLayout + ")";
                    separateLayout = "";
                }
            }

            var audio = new TrackInfoSection { Key = "Audio", Title = L("Audio") };
            AddField(audio, "codec", L("Codec"), FormatTrackInfoCodecName(codecName));
            string encodingKind = GetTrackEncodingKind(codecName);
            AddField(audio, "encoding", L("Encoding"), encodingKind == "lossless" ? L("Lossless") :
                encodingKind == "lossy" ? L("Lossy") : "");
            AddField(audio, "profile", L("Profile"), GetUseful("stream.profile"));
            AddField(audio, "bitrate", L("Bitrate"), streamBitrate);
            AddField(audio, "sample_rate", L("Sample rate"), isDsd ? FormatDsdSampleRate(GetUseful("stream.sample_rate")) : FormatSampleRate(GetUseful("stream.sample_rate")));
            AddField(audio, "channels", L("Channels"), channelsText);
            AddField(audio, "channel_layout", L("Channel layout"), separateLayout);
            AddField(audio, "bit_depth", L("Bit depth"), FormatBitDepth(codecName, GetUseful("stream.profile"), GetUseful("stream.bits_per_raw_sample"),
                GetUseful("stream.bits_per_sample"), GetUseful("stream.bits_per_coded_sample"), GetUseful("stream.sample_fmt")));
            // The audio stream's own length is listed only when it really differs from the container duration.
            string streamDurationText = FormatDuration(streamDuration);
            if (!string.Equals(streamDurationText, FormatDuration(formatDuration), StringComparison.Ordinal))
                AddField(audio, "stream_duration", L("Stream duration"), streamDurationText);

            if (general.Fields.Count > 0) document.Sections.Add(general);
            if (audio.Fields.Count > 0) document.Sections.Add(audio);
            if (metadataSection.Fields.Count > 0) document.Sections.Add(metadataSection);
            return document;
        }

        // Accepts FFprobe codec_name values and the lowercased labels sent by AW.py to the Preview window.
        internal static string FormatTrackInfoCodecName(string codecName)
        {
            if (string.IsNullOrWhiteSpace(codecName)) return "";
            string codec = codecName.Trim().ToLowerInvariant();

            // Byte order and sample layout are of no interest here; depth is shown separately.
            if (codec == "pcm_alaw") return "A-law";
            if (codec == "pcm_mulaw") return "\u03bc-law";
            if (codec.StartsWith("pcm_", StringComparison.Ordinal)) return "PCM";
            if (codec == "dsd" || codec.StartsWith("dsd_", StringComparison.Ordinal)) return "DSD";
            if (codec == "adpcm_g722") return "G.722";
            if (codec == "adpcm_g726" || codec == "adpcm_g726le") return "G.726";
            if (codec.StartsWith("adpcm_", StringComparison.Ordinal)) return "ADPCM";
            if (codec.EndsWith("_dpcm", StringComparison.Ordinal)) return "DPCM";

            switch (codec)
            {
                case "flac": return "FLAC";
                case "alac": return "ALAC";
                case "ape": return "APE";
                case "tta": return "TTA";
                case "tak": return "TAK";
                case "wavpack": return "WavPack";
                case "wv": return "WavPack";
                case "shorten": return "Shorten";
                case "mlp": return "MLP";
                case "truehd": return "TrueHD";
                case "mp4als": return "MPEG-4 ALS";
                case "ralf": return "RealAudio Lossless";
                case "dst": return "DST";
                case "s302m": return "SMPTE 302M";
                case "mp1": return "MP1";
                case "mp2": return "MP2";
                case "mp3": return "MP3";
                case "mp3adu": return "MP3";
                case "mp3on4": return "MP3";
                case "aac": return "AAC";
                case "aac_latm": return "AAC";
                case "vorbis": return "Vorbis";
                case "opus": return "Opus";
                case "ac3": return "AC-3";
                case "eac3": return "E-AC-3";
                case "ac4": return "AC-4";
                case "dts": return "DTS";
                case "dts-hd ma": return "DTS-HD MA";
                case "dts-hd hra": return "DTS-HD HRA";
                case "musepack7": return "Musepack SV7";
                case "musepack8": return "Musepack SV8";
                case "mpc": return "Musepack";
                case "wma": return "WMA";
                case "wmav1": return "WMA v1";
                case "wmav2": return "WMA v2";
                case "wmapro": return "WMA Pro";
                case "wmalossless": return "WMA Lossless";
                case "wmavoice": return "WMA Voice";
                case "atrac1": return "ATRAC1";
                case "atrac3": return "ATRAC3";
                case "atrac3p": return "ATRAC3+";
                case "atrac3al": return "ATRAC3 AL";
                case "atrac3pal": return "ATRAC3+ AL";
                case "atrac9": return "ATRAC9";
                case "amr_nb": return "AMR-NB";
                case "amr_wb": return "AMR-WB";
                case "speex": return "Speex";
                case "gsm": return "GSM";
                case "gsm_ms": return "GSM";
                case "cook": return "Cook";
                case "sipr": return "SIPR";
                case "ra_144": return "RealAudio 1.0";
                case "ra_288": return "RealAudio 2.0";
                case "nellymoser": return "Nellymoser";
                case "dvaudio": return "DV Audio";
                case "mace3": return "MACE 3:1";
                case "mace6": return "MACE 6:1";
                default: return codec.ToUpperInvariant();
            }
        }

        private string BuildTrackInfoClipboardText(TrackInfoDocument document)
        {
            if (document == null) return "";
            var builder = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(document.FileName)) builder.AppendLine(document.FileName);
            if (!string.IsNullOrWhiteSpace(document.FullPath))
                builder.AppendLine(L("File") + TrackInfoColumnMarker + document.FullPath);

            foreach (TrackInfoSection section in document.Sections)
            {
                if (section == null || section.Fields == null || section.Fields.Count == 0) continue;
                if (builder.Length > 0) builder.AppendLine().AppendLine();
                builder.AppendLine(section.Title);
                builder.AppendLine(new string('-', 48));
                foreach (TrackInfoField field in section.Fields)
                {
                    if (field == null || string.IsNullOrWhiteSpace(field.Value)) continue;
                    builder.AppendLine(field.Label + TrackInfoColumnMarker + field.Value);
                }
            }
            return AlignTrackInformation(builder.ToString().TrimEnd());
        }

        // Port of _musepack_sv8_stream_info() from AW.py: exact duration of a Musepack SV8 file from the SH packet.
        // Returns null for anything that is not a readable SV8 header (the FFprobe duration is then kept).
        private static double? ReadMusepackSv8Duration(string fullPath, string ffprobeSampleRate)
        {
            try
            {
                if (!string.Equals(Path.GetExtension(fullPath), ".mpc", StringComparison.OrdinalIgnoreCase)) return null;
                int[] rates = { 44100, 48000, 37800, 32000 };
                using (var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    byte[] head = new byte[10];
                    int got = 0;
                    while (got < 10)
                    {
                        int n = fs.Read(head, got, 10 - got);
                        if (n <= 0) break;
                        got += n;
                    }
                    long skip = 0;
                    if (got == 10 && head[0] == 'I' && head[1] == 'D' && head[2] == '3')
                    {
                        skip = 10 + (((head[6] & 0x7F) << 21) | ((head[7] & 0x7F) << 14) |
                                     ((head[8] & 0x7F) << 7) | (head[9] & 0x7F));
                        if ((head[5] & 0x10) != 0) skip += 10;
                    }
                    fs.Seek(skip, SeekOrigin.Begin);
                    byte[] magic = new byte[4];
                    if (fs.Read(magic, 0, 4) != 4 || magic[0] != 'M' || magic[1] != 'P' || magic[2] != 'C' || magic[3] != 'K')
                        return null;
                    for (int i = 0; i < 8; i++)
                    {
                        int k0 = fs.ReadByte();
                        int k1 = fs.ReadByte();
                        if (k0 < 0 || k1 < 0) return null;
                        long start = fs.Position;
                        long size = 0;
                        bool done = false;
                        for (int j = 0; j < 9 && !done; j++)
                        {
                            int b = fs.ReadByte();
                            if (b < 0) return null;
                            size = (size << 7) | (long)(b & 0x7F);
                            if ((b & 0x80) == 0) done = true;
                        }
                        if (!done) return null;
                        long sizeLen = fs.Position - start;
                        long payloadLen = size - 2 - sizeLen;
                        if (payloadLen < 0 || payloadLen > 1024) return null;
                        bool isSh = k0 == 'S' && k1 == 'H';
                        if (!isSh)
                        {
                            if ((k0 == 'A' && k1 == 'P') || (k0 == 'S' && k1 == 'E')) return null;
                            fs.Seek(payloadLen, SeekOrigin.Current);
                            continue;
                        }
                        byte[] payload = new byte[payloadLen];
                        int read = 0;
                        while (read < payloadLen)
                        {
                            int n = fs.Read(payload, read, (int)payloadLen - read);
                            if (n <= 0) break;
                            read += n;
                        }
                        if (read != payloadLen || payloadLen < 9) return null;
                        if (payload[4] != 8) return null;
                        int pos = 5;
                        Func<long> takeVarint = () =>
                        {
                            long value = 0;
                            for (int j = 0; j < 9; j++)
                            {
                                byte b = payload[pos++];
                                value = (value << 7) | (long)(b & 0x7F);
                                if ((b & 0x80) == 0) return value;
                            }
                            throw new InvalidDataException("varint too long");
                        };
                        long samples = takeVarint();
                        takeVarint(); // silence samples at the beginning
                        int rateIndex = payload[pos] >> 5;
                        if (rateIndex >= rates.Length || samples <= 0) return null;
                        int rate = rates[rateIndex];
                        // Same guard as the AW.py analysis: ignore the header if FFprobe reports another rate.
                        if (int.TryParse(ffprobeSampleRate, NumberStyles.Integer, CultureInfo.InvariantCulture, out int probeRate) &&
                            probeRate > 0 && probeRate != rate)
                            return null;
                        return samples / (double)rate;
                    }
                }
            }
            catch { }
            return null;
        }

        private const string TrackInfoColumnMarker = "\u0001";
        private const int TrackInfoMinLabelWidth = 22;
        private const int TrackInfoMaxLabelWidth = 40;

        // Width in monospace cells: CJK and full-width characters take two.
        private static int TrackInfoDisplayWidth(string text)
        {
            int width = 0;
            foreach (char c in text ?? "")
            {
                bool wide = (c >= 0x1100 && c <= 0x115F) || (c >= 0x2E80 && c <= 0xA4CF) ||
                            (c >= 0xAC00 && c <= 0xD7A3) || (c >= 0xF900 && c <= 0xFAFF) ||
                            (c >= 0xFE30 && c <= 0xFE6F) || (c >= 0xFF00 && c <= 0xFF60) ||
                            (c >= 0xFFE0 && c <= 0xFFE6);
                width += wide ? 2 : 1;
            }
            return width;
        }

        // Pads every "label<marker>value" line to the widest label (any language), so the colons line up.
        private static string AlignTrackInformation(string text)
        {
            string[] lines = text.Split(new[] { Environment.NewLine }, StringSplitOptions.None);
            int labelWidth = TrackInfoMinLabelWidth;
            foreach (string line in lines)
            {
                int marker = line.IndexOf(TrackInfoColumnMarker, StringComparison.Ordinal);
                if (marker < 0) continue;
                int width = TrackInfoDisplayWidth(line.Substring(0, marker));
                if (width <= TrackInfoMaxLabelWidth && width > labelWidth) labelWidth = width;
            }
            var result = new StringBuilder(text.Length + lines.Length * 4);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                int marker = line.IndexOf(TrackInfoColumnMarker, StringComparison.Ordinal);
                if (marker >= 0)
                {
                    string label = line.Substring(0, marker);
                    int pad = Math.Max(0, labelWidth - TrackInfoDisplayWidth(label));
                    line = label + new string(' ', pad) + ": " + line.Substring(marker + TrackInfoColumnMarker.Length);
                }
                if (i > 0) result.Append(Environment.NewLine);
                result.Append(line);
            }
            return result.ToString();
        }

        private static string NormalizeTrackInfoTagKey(string tagName)
        {
            string raw = (tagName ?? "").Trim();
            if (raw.Length == 0) return "";
            int colon = raw.IndexOf(':');
            if (colon >= 0 && colon + 1 < raw.Length &&
                (raw.Substring(0, colon).Equals("TXXX", StringComparison.OrdinalIgnoreCase) ||
                 raw.Substring(0, colon).Equals("WXXX", StringComparison.OrdinalIgnoreCase)))
                raw = raw.Substring(colon + 1).Trim();
            if (raw.StartsWith("WM/", StringComparison.OrdinalIgnoreCase))
                raw = raw.Substring(3);

            string compact = new string(raw.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
            switch (compact)
            {
                case "tit2": return "title";
                case "tpe1": return "artist";
                case "tpe2": return "album_artist";
                case "talb": return "album";
                case "tyer": return "year";
                case "tdrc": return "date";
                case "tdor": return "original_date";
                case "tcon": return "genre";
                case "trck": return "track";
                case "tpos": return "disc";
                case "tcom": return "composer";
                case "text": return "lyricist";
                case "tpe3": return "conductor";
                case "tpe4": return "remixer";
                case "comm": return "comment";
                case "tenc": return "encoded_by";
                case "tpub": return "publisher";
                case "tcop": return "copyright";
                case "tkey": return "initial_key";
                case "tsot": return "sort_title";
                case "tsop": return "sort_artist";
                case "tsoa": return "sort_album_artist";
                case "tbpm": return "bpm";
                // Common MP4/iTunes atom names as surfaced by FFprobe.
                case "nam": return "title";
                case "art": return "artist";
                case "aart": return "album_artist";
                case "alb": return "album";
                case "day": return "date";
                case "gen": return "genre";
                case "cmt": return "comment";
                case "wrt": return "composer";
                case "too": return "encoder";
                case "trkn":
                case "tracknumber":
                case "tracknum":
                case "trackno": return "track";
                case "disk":
                case "discnumber":
                case "disknumber":
                case "discno":
                case "diskno": return "disc";
                case "artistname":
                case "author": return "artist";
                case "tracktitle": return "title";
                case "albumtitle": return "album";
                case "description":
                case "desc": return "description";
                case "remixer": return "remixer";
                case "initialkey":
                case "key": return "initial_key";
                case "sorttitle":
                case "titlesort":
                case "sortname": return "sort_title";
                case "sortartist":
                case "artistsort": return "sort_artist";
                case "sortalbumartist":
                case "albumartistsort": return "sort_album_artist";
                case "itunextc":
                case "itunesadvisory": return "explicit";
                case "compilation": return "compilation";
                case "language": return "language";
                case "barcode":
                case "upc":
                case "ean":
                case "upcean": return "barcode";
                case "url":
                case "website": return "website";
                case "albumartist": return "album_artist";
                case "tracktotal":
                case "totaltracks": return "track_total";
                case "disctotal":
                case "disktotal":
                case "totaldiscs": return "disc_total";
                case "originaldate":
                case "originalyear": return "original_date";
                case "encodedby": return "encoded_by";
                case "catalognumber":
                case "catalognumberid":
                case "catalog": return "catalog_number";
                case "tempo": return "bpm";
                case "replaygaintrackgain": return "replaygain_track_gain";
                case "replaygainalbumgain": return "replaygain_album_gain";
            }

            return Regex.Replace(raw.ToLowerInvariant(), "[^a-z0-9]+", "_").Trim('_');
        }

        // Preserve complete metadata values (including long comments/lyrics); flatten line breaks
        // so a multi-line tag cannot disturb the aligned property-list layout.
        private static string TrackInfoTagText(string value)
        {
            string normalized = (value ?? "").Replace("\r\n", " / ").Replace('\n', ' ').Replace('\r', ' ')
                .Replace('\t', ' ').Replace("\u0001", " ").Trim();
            // Metadata fields may contain semicolon-separated values (e.g. Genre).
            // Always keep one space after the delimiter without changing the values themselves.
            return Regex.Replace(normalized, @"\s*;\s*", "; ");
        }
        // ffprobe names the demuxer ("mov,mp4,m4a,3gp,3g2,mj2", "matroska,webm"); show the container the way
        // MediaInfo names it. Unknown demuxers fall back to the first ffprobe name.
        private static string FriendlyContainerName(string ffprobeName, string fullPath)
        {
            if (string.IsNullOrWhiteSpace(ffprobeName)) return "";
            string ext = "";
            try { ext = (Path.GetExtension(fullPath) ?? "").ToLowerInvariant(); } catch { }
            string first = ffprobeName.Split(',')[0].Trim().ToLowerInvariant();
            switch (first)
            {
                case "flac": return "FLAC";
                case "mp3": return "MPEG Audio";
                case "ogg": return "Ogg";
                case "wav": return "Wave";
                case "w64": return "Wave64";
                case "aiff": return "AIFF";
                case "caf": return "CAF";
                case "au": return "AU";
                case "ape": return "Monkey's Audio";
                case "wv": return "WavPack";
                case "tak": return "TAK";
                case "tta": return "TTA";
                case "dsf": return "DSF";
                case "dsdiff": return "DSDIFF";
                case "asf": return "Windows Media (ASF)";
                case "aac": return "ADTS (AAC)";
                case "ac3": return "AC-3";
                case "eac3": return "E-AC-3";
                case "dts": return "DTS";
                case "mpc": return "Musepack SV7";
                case "mpc8": return "Musepack SV8";
                case "amr": return "AMR";
                case "mov":
                    return "MPEG-4";
                case "matroska":
                    return ext == ".webm" ? "WebM" : "Matroska";
                default:
                    return ffprobeName;
            }
        }

        private static bool IsDsdCodec(string codecName)
        {
            string codec = (codecName ?? "").Trim().ToLowerInvariant();
            return codec.StartsWith("dsd_", StringComparison.Ordinal) || codec == "dst";
        }

        // ffprobe reports the DSD sample rate divided by 8 (DSF/DSDIFF demuxers), e.g. 352800 for DSD64.
        private static string FormatDsdSampleRate(string raw)
        {
            if (!long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long hz) || hz <= 0) return "";
            return (hz * 8 / 1000000.0).ToString("0.####", CultureInfo.InvariantCulture) + " MHz";
        }

        private static int ParseBitCount(string raw)
        {
            return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int bits) && bits > 0 ? bits : 0;
        }

        // Mirrors AW.py _is_dts_hd_ma_profile(): ffprobe builds spell the
        // DTS-HD Master Audio profile differently.
        private static bool IsDtsHdMaProfile(string profile)
        {
            string value = (profile ?? "").Trim().ToUpperInvariant().Replace('_', ' ');
            return value.Contains("DTS-HD MA") || value.Contains("MASTER AUDIO") || value.Contains("XLL");
        }

        // Shows only a trustworthy source bit depth. bits_per_coded_sample is a fallback for known
        // lossless/PCM codecs only; lossy and unknown codecs show nothing rather than an invented value.
        private static string FormatBitDepth(string codecName, string profile, string rawBits, string sampleBits, string codedBits, string sampleFmt)
        {
            string codec = (codecName ?? "").Trim().ToLowerInvariant();
            int raw = ParseBitCount(rawBits);
            int sample = ParseBitCount(sampleBits);
            int coded = ParseBitCount(codedBits);

            if (IsDsdCodec(codec)) return "DSD";

            if (codec.StartsWith("pcm_", StringComparison.Ordinal))
            {
                // Companded PCM (A-law, mu-law, VIDC) has no linear bit depth.
                if (codec == "pcm_alaw" || codec == "pcm_mulaw" || codec == "pcm_vidc") return "";
                // pcm_<s|u|f><bits><endianness>: floating point is taken from the codec name.
                int nameBits = 0;
                bool isFloat = false;
                if (codec.Length > 5 && (codec[4] == 's' || codec[4] == 'u' || codec[4] == 'f'))
                {
                    int end = 5;
                    while (end < codec.Length && char.IsDigit(codec[end])) end++;
                    if (end > 5) nameBits = ParseBitCount(codec.Substring(5, end - 5));
                    isFloat = codec[4] == 'f' && nameBits > 0;
                }
                if (isFloat) return nameBits.ToString(CultureInfo.InvariantCulture) + " bits (float)";
                int pcmBits = raw > 0 ? raw : sample > 0 ? sample : nameBits > 0 ? nameBits : coded;
                return pcmBits > 0 ? pcmBits.ToString(CultureInfo.InvariantCulture) + " bits" : "";
            }

            switch (codec)
            {
                case "flac":
                case "alac":
                case "ape":
                case "tak":
                case "wavpack":
                case "tta":
                case "shorten":
                case "mlp":
                case "truehd":
                case "wmalossless":
                {
                    int bits = raw > 0 ? raw : sample > 0 ? sample : coded;
                    bool floatWavPack = codec == "wavpack" && bits == 32 &&
                        (string.Equals(sampleFmt, "flt", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(sampleFmt, "fltp", StringComparison.OrdinalIgnoreCase));
                    return bits > 0 ? bits.ToString(CultureInfo.InvariantCulture) + (floatWavPack ? " bits (float)" : " bits") : "";
                }
                case "dts":
                {
                    // Only DTS-HD MA is lossless; Core, HRA, ES and 96/24 show no bit depth.
                    // No fallback: the depth must come from bits_per_raw_sample.
                    return IsDtsHdMaProfile(profile) && raw > 0
                        ? raw.ToString(CultureInfo.InvariantCulture) + " bits"
                        : "";
                }
                default:
                    return "";
            }
        }

        // Raw totals of an ffprobe packet scan of the first audio stream.
        private sealed class PacketScanResult
        {
            public long TotalBytes;
            public double? FirstPts;
            public double? LastPacketEnd;
        }

        // Reads ffprobe's packet list as a stream (line by line, no whole-output string, no per-line dictionary).
        // Returns null when ffprobe fails, times out (120 s) or is cancelled through the token.
        private static PacketScanResult ScanTrackPackets(string probePath, string fullPath, CancellationToken token)
        {
            if (token.IsCancellationRequested) return null;
            var psi = new ProcessStartInfo
            {
                FileName = probePath,
                Arguments = "-v error -select_streams a:0 -show_packets -show_entries " +
                    "packet=size,pts_time,duration_time -of compact=p=0:nk=0 " + QuoteArg(fullPath),
                WorkingDirectory = Path.GetDirectoryName(probePath),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            using (var process = Process.Start(psi))
            {
                if (process == null) return null;
                Task<string> stderr = process.StandardError.ReadToEndAsync();
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    timeout.CancelAfter(120000);
                    using (timeout.Token.Register(() => { try { if (!process.HasExited) process.Kill(); } catch { } }))
                    {
                        var result = new PacketScanResult();
                        bool any = false;
                        string line;
                        while ((line = process.StandardOutput.ReadLine()) != null)
                        {
                            if (line.Length == 0) continue;
                            any = true;
                            string sizeText = null, ptsText = null, durationText = null;
                            foreach (string part in line.Split('|'))
                            {
                                int eq = part.IndexOf('=');
                                if (eq <= 0) continue;
                                string name = part.Substring(0, eq).Trim();
                                if (string.Equals(name, "size", StringComparison.OrdinalIgnoreCase)) sizeText = part.Substring(eq + 1).Trim();
                                else if (string.Equals(name, "pts_time", StringComparison.OrdinalIgnoreCase)) ptsText = part.Substring(eq + 1).Trim();
                                else if (string.Equals(name, "duration_time", StringComparison.OrdinalIgnoreCase)) durationText = part.Substring(eq + 1).Trim();
                            }
                            if (sizeText == null ||
                                !long.TryParse(sizeText, NumberStyles.Integer, CultureInfo.InvariantCulture, out long size) || size < 0)
                                continue;
                            result.TotalBytes += size;
                            if (ptsText != null && durationText != null &&
                                double.TryParse(ptsText, NumberStyles.Float, CultureInfo.InvariantCulture, out double pts) &&
                                double.TryParse(durationText, NumberStyles.Float, CultureInfo.InvariantCulture, out double packetDuration) &&
                                !double.IsNaN(pts) && !double.IsInfinity(pts) &&
                                !double.IsNaN(packetDuration) && !double.IsInfinity(packetDuration) && packetDuration >= 0.0)
                            {
                                result.FirstPts = result.FirstPts.HasValue ? Math.Min(result.FirstPts.Value, pts) : pts;
                                double end = pts + packetDuration;
                                result.LastPacketEnd = result.LastPacketEnd.HasValue ? Math.Max(result.LastPacketEnd.Value, end) : end;
                            }
                        }
                        if (!process.WaitForExit(5000))
                        {
                            try { process.Kill(); } catch { }
                            return null;
                        }
                        if (timeout.IsCancellationRequested) return null;
                        try { stderr.Wait(2000); } catch { }
                        if (process.ExitCode != 0 || !any) return null;
                        return result;
                    }
                }
            }
        }

        private static double? ComputePacketAverageBitrate(PacketScanResult scan, double fallbackDurationSec, bool useExactDuration)
        {
            if (scan == null || scan.TotalBytes <= 0) return null;
            double duration = fallbackDurationSec;
            // Musepack SV8: packet timestamps are tied to whole audio blocks, so the exact duration
            // from the SH header is used as the denominator instead of the PTS interval.
            if (!(useExactDuration && fallbackDurationSec > 0.0) &&
                scan.FirstPts.HasValue && scan.LastPacketEnd.HasValue && scan.LastPacketEnd.Value > scan.FirstPts.Value)
                duration = scan.LastPacketEnd.Value - scan.FirstPts.Value;
            if (double.IsNaN(duration) || double.IsInfinity(duration) || duration <= 0.0) return null;
            double result = scan.TotalBytes * 8.0 / duration / 1000.0;
            return double.IsNaN(result) || double.IsInfinity(result) || result <= 0.0 ? (double?)null : result;
        }

        private static double? RunTrackPacketAverageBitrate(string probePath, string fullPath, double fallbackDurationSec, bool useExactDuration = false)
        {
            return ComputePacketAverageBitrate(ScanTrackPackets(probePath, fullPath, CancellationToken.None),
                fallbackDurationSec, useExactDuration);
        }

        private void ShowTrackInformationWindow(string fullPath, TrackInfoDocument document)
        {
            if (document == null) return;
            string fileName = string.IsNullOrWhiteSpace(document.FileName) ? Path.GetFileName(fullPath) : document.FileName;
            var dialog = new Window
            {
                Title = L("Track information"),
                Owner = this,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Width = 820,
                Height = 640,
                MinWidth = 620,
                MinHeight = 420,
                // Resizable frame, but Minimize/Maximize are removed in SourceInitialized,
                // so the caption has only the standard Close button.
                ResizeMode = ResizeMode.CanResize,
                ShowInTaskbar = false,
                Background = Theme.BrushOr("PreviewBg", "Bg"),
                Foreground = Theme.Brush("Text"),
                FontFamily = new FontFamily(uiFontFamily),
                FontSize = uiFontSize,
                FontWeight = uiFontBold ? FontWeights.SemiBold : FontWeights.Normal,
                UseLayoutRounding = true,
                SnapsToDevicePixels = true
            };
            // Always opens centred on the launcher at the default size; size and position are not remembered.

            // Keep the original two-column visual layout: separate selectable text boxes
            // preserve the proven wrapping and alignment of long metadata values.
            var selectableTextBoxes = new List<TextBox>();
            // Boxes on the same visual line (label + value, or a lone header/title) share a line number;
            // it drives triple-click and the separators in text copied from a selection.
            var lineOfBox = new Dictionary<TextBox, int>();
            int currentLine = 0;

            void RegisterTrackInfoTextBox(TextBox textBox)
            {
                textBox.Cursor = Cursors.Arrow;
                textBox.CaretBrush = Brushes.Transparent;
                textBox.IsReadOnlyCaretVisible = false;
                textBox.ContextMenu = null;
                textBox.ContextMenuOpening += (sender, args) => args.Handled = true;
                selectableTextBoxes.Add(textBox);
                lineOfBox[textBox] = currentLine;
            }

            TextBox MakeSelectableText(string text, Brush brush, double size, FontWeight weight, TextWrapping wrap)
            {
                var textBox = new TextBox
                {
                    Text = text ?? string.Empty,
                    IsReadOnly = true,
                    IsReadOnlyCaretVisible = false,
                    Focusable = false,
                    IsTabStop = false,
                    BorderThickness = new Thickness(0),
                    Padding = new Thickness(0),
                    Background = Brushes.Transparent,
                    SelectionBrush = Theme.Brush("Accent"),
                    SelectionOpacity = 0.35,
                    FontFamily = dialog.FontFamily,
                    FontSize = size,
                    FontWeight = weight,
                    Foreground = brush,
                    TextWrapping = wrap,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
                };
                RegisterTrackInfoTextBox(textBox);
                return textBox;
            }

            dialog.PreviewMouseRightButtonDown += (sender, args) => args.Handled = true;
            dialog.ContextMenuOpening += (sender, args) => args.Handled = true;

            var root = new Grid { Background = Theme.BrushOr("PreviewBg", "Bg") };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // file header
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // footer actions

            // Same 10 DIP side inset as the content frame below, so the header lines up with its edges.
            var header = new Grid { Margin = new Thickness(10, 6, 10, 8) };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            header.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            currentLine++;
            var fileNameText = MakeSelectableText(fileName, Theme.Brush("Text"), uiFontSize + 1.0,
                FontWeights.Bold, TextWrapping.Wrap);
            fileNameText.Margin = new Thickness(0, 0, 10, 2);
            Grid.SetRow(fileNameText, 0);
            Grid.SetColumn(fileNameText, 0);
            header.Children.Add(fileNameText);

            currentLine++;
            var pathText = MakeSelectableText(fullPath ?? string.Empty, Theme.Brush("TextDim"),
                Math.Max(9.0, uiFontSize - 1.0), FontWeights.Normal, TextWrapping.NoWrap);
            pathText.ToolTip = fullPath ?? string.Empty;
            Grid.SetRow(pathText, 1);
            Grid.SetColumn(pathText, 0);
            Grid.SetColumnSpan(pathText, 2);
            header.Children.Add(pathText);

            void UpdateDisplayedPath()
            {
                pathText.Text = FitTrackInfoMiddleEllipsis(fullPath ?? string.Empty, Math.Max(0.0, pathText.ActualWidth),
                    new Typeface(dialog.FontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
                    pathText.FontSize, VisualTreeHelper.GetDpi(dialog).PixelsPerDip);
            }
            pathText.SizeChanged += (sender, args) => UpdateDisplayedPath();
            pathText.Loaded += (sender, args) => UpdateDisplayedPath();
            Grid.SetRow(header, 0);
            root.Children.Add(header);

            var sectionPanel = new StackPanel { Orientation = Orientation.Vertical };
            // The sections hold hundreds of TextBoxes. Building and laying them out before the window is shown
            // delays its first frame, and DWM's open animation then fades in the still-blank window surface (a
            // white flash). The window therefore opens as a light shell (header, empty frame, footer) and the
            // sections are built right after its first frame, see BuildSections call below.
            void BuildSections()
            {
                IEnumerable<string> labels = document.Sections.SelectMany(section => section.Fields).Select(field => field.Label ?? string.Empty);
                double labelColumnWidth = Math.Min(260.0, Math.Max(142.0, MeasureTextWidth(labels) + 16.0));

                for (int sectionIndex = 0; sectionIndex < document.Sections.Count; sectionIndex++)
                {
                    TrackInfoSection section = document.Sections[sectionIndex];
                    if (section == null || section.Fields.Count == 0) continue;

                    var sectionBlock = new StackPanel { Orientation = Orientation.Vertical };
                    currentLine++;
                    var title = MakeSelectableText(section.Title, Theme.Brush("Text"), uiFontSize + 1.0,
                        FontWeights.Bold, TextWrapping.NoWrap);
                    title.Margin = new Thickness(0, 0, 0, 6);
                    sectionBlock.Children.Add(title);

                    foreach (TrackInfoField field in section.Fields)
                    {
                        if (field == null) continue;
                        currentLine++;
                        var row = new Grid
                        {
                            Background = Brushes.Transparent,
                            Margin = new Thickness(0, 0, 0, 3)
                        };
                        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(labelColumnWidth) });
                        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                        var label = MakeSelectableText(field.Label + ":", Theme.Brush("TextDim"),
                            uiFontSize, dialog.FontWeight, TextWrapping.Wrap);
                        label.Margin = new Thickness(0, 0, 10, 0);
                        label.VerticalAlignment = VerticalAlignment.Top;

                        var value = MakeSelectableText(field.Value, Theme.Brush("Text"),
                            uiFontSize, dialog.FontWeight, TextWrapping.Wrap);
                        value.VerticalAlignment = VerticalAlignment.Top;

                        Grid.SetColumn(label, 0);
                        Grid.SetColumn(value, 1);
                        row.Children.Add(label);
                        row.Children.Add(value);
                        sectionBlock.Children.Add(row);
                    }
                    sectionPanel.Children.Add(sectionBlock);

                    if (sectionIndex < document.Sections.Count - 1)
                    {
                        sectionPanel.Children.Add(new Border
                        {
                            Height = 1,
                            Background = Theme.BrushOr("PreviewLine", "Line"),
                            Margin = new Thickness(0, 10, 0, 10),
                            SnapsToDevicePixels = true
                        });
                    }
                }
            }

            var scrollViewer = new ScrollViewer
            {
                Content = sectionPanel,
                Padding = new Thickness(12),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Top,
                CanContentScroll = false,
                ClipToBounds = true,
                Background = Theme.BrushOr("PreviewSurface", "Surface")
            };
            Theme.ApplyScrollBars(scrollViewer);

            var contentBorder = new Border
            {
                Background = Theme.BrushOr("PreviewSurface", "Surface"),
                BorderBrush = Theme.BrushOr("PreviewLine", "Line"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(0),
                // Same 10 DIP inset on both sides; the right edge lines up with the Close button.
                Margin = new Thickness(10, 0, 10, 0),
                Child = scrollViewer
            };
            Grid.SetRow(contentBorder, 1);
            root.Children.Add(contentBorder);

            // Match the main launcher bottom bar: 16-DIP left and 10-DIP right insets.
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

            var copyButton = new Button
            {
                Content = L("Copy"),
                MinWidth = 80,
                Padding = new Thickness(12, 0, 12, 0),
                Height = ScaledControlHeight(32),
                Margin = new Thickness(0, 0, 8, 0),
                Style = dialogButtonStyle
            };

            var closeButton = new Button
            {
                Content = L("Close"),
                MinWidth = 80,
                Padding = new Thickness(12, 0, 12, 0),
                Height = ScaledControlHeight(32),
                Style = dialogButtonStyle,
                IsCancel = true
            };
            closeButton.Click += (sender, args) => dialog.Close();

            buttonGroup.Children.Add(copyButton);
            buttonGroup.Children.Add(closeButton);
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

            // ---- Whole-window mouse selection ----
            // The text lives in many small read-only boxes, and a native TextBox selection can never span
            // several of them (an unfocused box also hides its selection). The selection is therefore kept
            // here as an (anchor, caret) pair of (box index, character index) positions in reading order,
            // painted on an overlay, and dragging anywhere in the window extends it across all boxes.
            var selectionOverlay = new Canvas { IsHitTestVisible = false, SnapsToDevicePixels = true };
            Grid.SetRowSpan(selectionOverlay, 3);
            Panel.SetZIndex(selectionOverlay, 900);
            root.Children.Add(selectionOverlay);

            int anchorBox = -1, anchorChar = 0, caretBox = -1, caretChar = 0;
            bool selecting = false;
            bool refreshPending = false;
            var autoScrollTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };

            bool TryGetBoxBounds(TextBox box, out Rect bounds)
            {
                bounds = Rect.Empty;
                try
                {
                    if (!box.IsVisible || box.ActualWidth <= 0.0 || box.ActualHeight <= 0.0) return false;
                    bounds = box.TransformToAncestor(root).TransformBounds(new Rect(0.0, 0.0, box.ActualWidth, box.ActualHeight));
                    return true;
                }
                catch (InvalidOperationException) { return false; }
            }

            Rect GetViewportBounds()
            {
                try
                {
                    return scrollViewer.TransformToAncestor(root).TransformBounds(
                        new Rect(0.0, 0.0, scrollViewer.ActualWidth, scrollViewer.ActualHeight));
                }
                catch (InvalidOperationException) { return Rect.Empty; }
            }

            // Caret-style character index: the half of a glyph the point is in decides before/after it.
            int CharIndexAt(TextBox box, Point inBox)
            {
                string text = box.Text ?? string.Empty;
                if (text.Length == 0) return 0;
                int index = box.GetCharacterIndexFromPoint(inBox, true);
                if (index < 0) return inBox.X <= 0.0 ? 0 : text.Length;
                if (index >= text.Length) return text.Length;
                Rect rect = box.GetRectFromCharacterIndex(index);
                if (!rect.IsEmpty && inBox.X > rect.Left + rect.Width / 2.0) index++;
                return Math.Min(index, text.Length);
            }

            bool TryGetPositionAt(Point p, bool clampToViewport, out int boxIndex, out int charIndex)
            {
                boxIndex = -1;
                charIndex = 0;
                int count = selectableTextBoxes.Count;
                if (count == 0) return false;

                Rect viewport = GetViewportBounds();
                // While the list can still scroll, a pointer above/below it counts as its first/last visible line.
                if (clampToViewport && !viewport.IsEmpty)
                {
                    if (p.Y < viewport.Top && scrollViewer.VerticalOffset > 0.5) p.Y = viewport.Top + 1.0;
                    else if (p.Y > viewport.Bottom && scrollViewer.VerticalOffset < scrollViewer.ScrollableHeight - 0.5)
                        p.Y = viewport.Bottom - 1.0;
                }

                int bandBox = -1;
                double bandDistance = double.MaxValue;
                int nextBox = -1;
                for (int i = 0; i < count; i++)
                {
                    TextBox candidate = selectableTextBoxes[i];
                    Rect full;
                    if (!TryGetBoxBounds(candidate, out full)) continue;
                    Rect visible = full;
                    if (scrollViewer.IsAncestorOf(candidate))
                    {
                        if (viewport.IsEmpty) continue;
                        visible.Intersect(viewport);
                    }
                    if (nextBox < 0 && full.Top > p.Y) nextBox = i;
                    if (visible.IsEmpty) continue;
                    if (p.Y >= visible.Top && p.Y < visible.Bottom)
                    {
                        double distance = p.X < visible.Left ? visible.Left - p.X
                            : (p.X > visible.Right ? p.X - visible.Right : 0.0);
                        if (distance < bandDistance) { bandDistance = distance; bandBox = i; }
                    }
                }

                if (bandBox >= 0)
                {
                    TextBox hit = selectableTextBoxes[bandBox];
                    Rect hitBounds;
                    if (!TryGetBoxBounds(hit, out hitBounds)) return false;
                    double px = Math.Max(hitBounds.Left, Math.Min(p.X, hitBounds.Right - 0.5)) - hitBounds.Left;
                    double py = Math.Max(hitBounds.Top, Math.Min(p.Y, hitBounds.Bottom - 0.5)) - hitBounds.Top;
                    boxIndex = bandBox;
                    charIndex = CharIndexAt(hit, new Point(px, py));
                    return true;
                }
                if (nextBox >= 0)
                {
                    boxIndex = nextBox;
                    charIndex = 0;
                    return true;
                }
                boxIndex = count - 1;
                charIndex = (selectableTextBoxes[boxIndex].Text ?? string.Empty).Length;
                return true;
            }

            bool GetOrderedSelection(out int firstBox, out int firstChar, out int lastBox, out int lastChar)
            {
                firstBox = anchorBox; firstChar = anchorChar; lastBox = caretBox; lastChar = caretChar;
                if (anchorBox < 0 || caretBox < 0) return false;
                if (anchorBox > caretBox || (anchorBox == caretBox && anchorChar > caretChar))
                {
                    firstBox = caretBox; firstChar = caretChar; lastBox = anchorBox; lastChar = anchorChar;
                }
                return true;
            }

            bool TryGetSelectedRange(int boxIndex, out int start, out int end)
            {
                start = 0;
                end = 0;
                int firstBox, firstChar, lastBox, lastChar;
                if (!GetOrderedSelection(out firstBox, out firstChar, out lastBox, out lastChar)) return false;
                if (boxIndex < firstBox || boxIndex > lastBox) return false;
                int length = (selectableTextBoxes[boxIndex].Text ?? string.Empty).Length;
                start = boxIndex == firstBox ? firstChar : 0;
                end = boxIndex == lastBox ? lastChar : length;
                start = Math.Max(0, Math.Min(start, length));
                end = Math.Max(0, Math.Min(end, length));
                return end > start;
            }

            bool HasSelection()
            {
                for (int i = 0; i < selectableTextBoxes.Count; i++)
                {
                    int s0, e0;
                    if (TryGetSelectedRange(i, out s0, out e0)) return true;
                }
                return false;
            }

            bool IsEverythingSelected()
            {
                int firstBox, firstChar, lastBox, lastChar;
                int count = selectableTextBoxes.Count;
                if (count == 0 || !GetOrderedSelection(out firstBox, out firstChar, out lastBox, out lastChar)) return false;
                return firstBox == 0 && firstChar == 0 && lastBox == count - 1 &&
                       lastChar >= (selectableTextBoxes[count - 1].Text ?? string.Empty).Length;
            }

            string BuildSelectedText()
            {
                var builder = new StringBuilder();
                int previousLine = int.MinValue;
                for (int i = 0; i < selectableTextBoxes.Count; i++)
                {
                    int start, end;
                    if (!TryGetSelectedRange(i, out start, out end)) continue;
                    TextBox box = selectableTextBoxes[i];
                    string text = box.Text ?? string.Empty;
                    // The path box shows a shortened path; a fully selected path copies the real one.
                    string piece = ReferenceEquals(box, pathText) && start == 0 && end == text.Length
                        ? (fullPath ?? text)
                        : text.Substring(start, end - start);
                    int line = lineOfBox[box];
                    if (builder.Length > 0) builder.Append(line == previousLine ? " " : Environment.NewLine);
                    builder.Append(piece);
                    previousLine = line;
                }
                return builder.ToString();
            }

            void RefreshSelectionVisuals()
            {
                refreshPending = false;
                selectionOverlay.Children.Clear();
                if (anchorBox < 0 || caretBox < 0) return;
                Rect viewport = GetViewportBounds();
                Brush highlight = Theme.Brush("Accent");
                for (int i = 0; i < selectableTextBoxes.Count; i++)
                {
                    int start, end;
                    if (!TryGetSelectedRange(i, out start, out end)) continue;
                    TextBox box = selectableTextBoxes[i];
                    bool inScroll = scrollViewer.IsAncestorOf(box);
                    if (inScroll && viewport.IsEmpty) continue;
                    GeneralTransform toRoot;
                    try { toRoot = box.TransformToAncestor(root); }
                    catch (InvalidOperationException) { continue; }

                    int firstLine = box.GetLineIndexFromCharacterIndex(start);
                    int lastLine = box.GetLineIndexFromCharacterIndex(end - 1);
                    if (firstLine < 0 || lastLine < firstLine) continue;

                    // Long values: only lines near the visible part are measured and painted.
                    int totalLines = box.LineCount;
                    Rect boxRect;
                    if (inScroll && totalLines > 12 && TryGetBoxBounds(box, out boxRect))
                    {
                        double lineHeight = boxRect.Height / totalLines;
                        if (lineHeight > 0.0)
                        {
                            // Generous margin: lines with fallback fonts may be a little taller than average.
                            int slack = Math.Max(4, totalLines / 20);
                            int visibleFirst = (int)Math.Floor((viewport.Top - boxRect.Top) / lineHeight) - slack;
                            int visibleLast = (int)Math.Ceiling((viewport.Bottom - boxRect.Top) / lineHeight) + slack;
                            firstLine = Math.Max(firstLine, visibleFirst);
                            lastLine = Math.Min(lastLine, visibleLast);
                            if (lastLine < firstLine) continue;
                        }
                    }
                    for (int line = firstLine; line <= lastLine; line++)
                    {
                        int lineStart = box.GetCharacterIndexFromLineIndex(line);
                        int lineEnd = lineStart + box.GetLineLength(line);
                        int from = Math.Max(start, lineStart);
                        int to = Math.Min(end, lineEnd);
                        if (to <= from) continue;
                        Rect leftEdge = box.GetRectFromCharacterIndex(from);
                        Rect rightEdge = box.GetRectFromCharacterIndex(to - 1, true);
                        if (leftEdge.IsEmpty || rightEdge.IsEmpty) continue;
                        double rightX = Math.Max(rightEdge.Left, rightEdge.Right);
                        Rect segment = toRoot.TransformBounds(new Rect(leftEdge.Left, leftEdge.Top,
                            Math.Max(1.0, rightX - leftEdge.Left), leftEdge.Height));
                        if (inScroll) segment.Intersect(viewport);
                        if (segment.IsEmpty || segment.Width <= 0.0 || segment.Height <= 0.0) continue;
                        var mark = new Border
                        {
                            Width = segment.Width,
                            Height = segment.Height,
                            Background = highlight,
                            Opacity = 0.35,
                            IsHitTestVisible = false
                        };
                        Canvas.SetLeft(mark, segment.Left);
                        Canvas.SetTop(mark, segment.Top);
                        selectionOverlay.Children.Add(mark);
                    }
                }
            }

            void ScheduleSelectionRefresh()
            {
                if (refreshPending || anchorBox < 0) return;
                refreshPending = true;
                dialog.Dispatcher.BeginInvoke(new Action(RefreshSelectionVisuals),
                    System.Windows.Threading.DispatcherPriority.Background);
            }

            void SelectEverything()
            {
                int count = selectableTextBoxes.Count;
                if (count == 0) return;
                anchorBox = 0;
                anchorChar = 0;
                caretBox = count - 1;
                caretChar = (selectableTextBoxes[caretBox].Text ?? string.Empty).Length;
                RefreshSelectionVisuals();
            }

            bool IsWordChar(char c) { return char.IsLetterOrDigit(c) || c == '_'; }

            void SelectWordOrLine(int boxIndex, int charIndex, int clickCount)
            {
                TextBox box = selectableTextBoxes[boxIndex];
                if (clickCount >= 3)
                {
                    int line = lineOfBox[box];
                    int first = boxIndex, last = boxIndex;
                    while (first > 0 && lineOfBox[selectableTextBoxes[first - 1]] == line) first--;
                    while (last < selectableTextBoxes.Count - 1 && lineOfBox[selectableTextBoxes[last + 1]] == line) last++;
                    anchorBox = first;
                    anchorChar = 0;
                    caretBox = last;
                    caretChar = (selectableTextBoxes[last].Text ?? string.Empty).Length;
                    RefreshSelectionVisuals();
                    return;
                }

                string text = box.Text ?? string.Empty;
                anchorBox = caretBox = boxIndex;
                anchorChar = caretChar = Math.Min(charIndex, text.Length);
                if (text.Length > 0)
                {
                    int i = Math.Min(charIndex, text.Length - 1);
                    if (!IsWordChar(text[i]) && i > 0 && IsWordChar(text[i - 1])) i--;
                    if (IsWordChar(text[i]))
                    {
                        int wordStart = i, wordEnd = i + 1;
                        while (wordStart > 0 && IsWordChar(text[wordStart - 1])) wordStart--;
                        while (wordEnd < text.Length && IsWordChar(text[wordEnd])) wordEnd++;
                        anchorChar = wordStart;
                        caretChar = wordEnd;
                    }
                }
                RefreshSelectionVisuals();
            }

            bool IsInteractiveSource(DependencyObject source)
            {
                for (DependencyObject current = source; current != null;
                     current = current is Visual ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current))
                {
                    if (current is Button || current is ScrollBar) return true;
                }
                return false;
            }

            void EndSelecting()
            {
                if (!selecting) return;
                selecting = false;
                autoScrollTimer.Stop();
                if (root.IsMouseCaptured) root.ReleaseMouseCapture();
            }

            void ExtendSelectionToMouse()
            {
                if (!selecting) return;
                Point point = Mouse.GetPosition(root);
                Rect viewport = GetViewportBounds();
                if (!viewport.IsEmpty)
                {
                    double step = 0.0;
                    if (point.Y < viewport.Top && scrollViewer.VerticalOffset > 0.0)
                        step = -Math.Min(48.0, 4.0 + (viewport.Top - point.Y) / 2.0);
                    else if (point.Y > viewport.Bottom && scrollViewer.VerticalOffset < scrollViewer.ScrollableHeight)
                        step = Math.Min(48.0, 4.0 + (point.Y - viewport.Bottom) / 2.0);
                    if (step != 0.0)
                    {
                        scrollViewer.ScrollToVerticalOffset(scrollViewer.VerticalOffset + step);
                        scrollViewer.UpdateLayout();
                    }
                }
                int box, character;
                if (!TryGetPositionAt(point, true, out box, out character)) return;
                bool moved = box != caretBox || character != caretChar;
                caretBox = box;
                caretChar = character;
                // Repaint only when the caret actually moved, and coalesce repaints instead of redoing
                // the whole highlight on every mouse event (matters for very long values).
                if (moved) ScheduleSelectionRefresh();
            }

            dialog.PreviewMouseLeftButtonDown += (sender, args) =>
            {
                DependencyObject source = args.OriginalSource as DependencyObject;
                if (source != null && IsInteractiveSource(source)) return;
                int box, character;
                if (!TryGetPositionAt(args.GetPosition(root), false, out box, out character)) return;
                args.Handled = true;
                if (args.ClickCount >= 2)
                {
                    EndSelecting();
                    SelectWordOrLine(box, character, args.ClickCount);
                    return;
                }
                anchorBox = caretBox = box;
                anchorChar = caretChar = character;
                selecting = true;
                root.CaptureMouse();
                autoScrollTimer.Start();
                RefreshSelectionVisuals();
            };
            root.MouseMove += (sender, args) => { if (selecting) ExtendSelectionToMouse(); };
            root.MouseLeftButtonUp += (sender, args) => EndSelecting();
            root.LostMouseCapture += (sender, args) => EndSelecting();
            // While the left button is held the mouse is captured by root, so the wheel never reaches
            // the ScrollViewer on its own: scroll it here and keep extending the selection.
            root.PreviewMouseWheel += (sender, args) =>
            {
                if (!selecting) return;
                scrollViewer.ScrollToVerticalOffset(scrollViewer.VerticalOffset - args.Delta / 120.0 * 48.0);
                scrollViewer.UpdateLayout();
                ExtendSelectionToMouse();
                args.Handled = true;
            };
            autoScrollTimer.Tick += (sender, args) =>
            {
                if (!selecting) { autoScrollTimer.Stop(); return; }
                if (Mouse.LeftButton != MouseButtonState.Pressed) { EndSelecting(); return; }
                ExtendSelectionToMouse();
            };
            scrollViewer.ScrollChanged += (sender, args) => ScheduleSelectionRefresh();
            dialog.SizeChanged += (sender, args) => ScheduleSelectionRefresh();
            pathText.SizeChanged += (sender, args) => ScheduleSelectionRefresh();
            dialog.Closed += (sender, args) => autoScrollTimer.Stop();

            // A partial selection is copied as selected; with no selection (or everything selected) the whole,
            // aligned document is copied.
            void CopySelectionOrAll()
            {
                CopyTextToClipboard(HasSelection() && !IsEverythingSelected()
                    ? BuildSelectedText()
                    : BuildTrackInfoClipboardText(document));
            }
            copyButton.Click += (sender, args) => CopySelectionOrAll();

            void ScrollInfoTo(double offset)
            {
                scrollViewer.ScrollToVerticalOffset(Math.Max(0.0, Math.Min(offset, scrollViewer.ScrollableHeight)));
            }

            dialog.PreviewKeyDown += (sender, args) =>
            {
                ModifierKeys modifiers = Keyboard.Modifiers;
                if ((modifiers & ModifierKeys.Alt) != 0) return;
                if ((modifiers & ModifierKeys.Control) == ModifierKeys.Control)
                {
                    if (args.Key == Key.A)
                    {
                        SelectEverything();
                        args.Handled = true;
                    }
                    else if ((args.Key == Key.C || args.Key == Key.Insert) && HasSelection())
                    {
                        CopySelectionOrAll();
                        args.Handled = true;
                    }
                    else if (args.Key == Key.Home) { ScrollInfoTo(0.0); args.Handled = true; }
                    else if (args.Key == Key.End) { ScrollInfoTo(scrollViewer.ScrollableHeight); args.Handled = true; }
                    return;
                }
                if ((modifiers & ModifierKeys.Shift) != 0) return;

                // Keyboard scrolling: the text blocks cannot take focus, so the window handles these keys.
                double page = Math.Max(48.0, scrollViewer.ViewportHeight * 0.9);
                switch (args.Key)
                {
                    case Key.Up: ScrollInfoTo(scrollViewer.VerticalOffset - 24.0); break;
                    case Key.Down: ScrollInfoTo(scrollViewer.VerticalOffset + 24.0); break;
                    case Key.PageUp: ScrollInfoTo(scrollViewer.VerticalOffset - page); break;
                    case Key.PageDown: ScrollInfoTo(scrollViewer.VerticalOffset + page); break;
                    case Key.Home: ScrollInfoTo(0.0); break;
                    case Key.End: ScrollInfoTo(scrollViewer.ScrollableHeight); break;
                    default: return;
                }
                args.Handled = true;
            };

            dialog.Content = root;
            dialog.SourceInitialized += (sender, args) =>
            {
                ApplyWindowFrame(dialog, true);
                HideMinimizeMaximizeButtons(dialog);
            };
            FadeInWindow(dialog, root);

            // Build the sections right after the first frame of the shell, then fade them in.
            sectionPanel.Opacity = 0.0;
            EventHandler shellRendered = null;
            shellRendered = (sender, args) =>
            {
                dialog.ContentRendered -= shellRendered;
                dialog.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!dialog.IsVisible) return;
                    BuildSections();
                    sectionPanel.UpdateLayout(); // the fade starts after the heavy layout, so it stays visible
                    var fade = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(UiMotion.Ms))
                    {
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                    };
                    fade.Completed += (s2, e2) =>
                    {
                        sectionPanel.Opacity = 1.0;
                        sectionPanel.BeginAnimation(UIElement.OpacityProperty, null);
                    };
                    sectionPanel.BeginAnimation(UIElement.OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
                }), System.Windows.Threading.DispatcherPriority.Input);
            };
            dialog.ContentRendered += shellRendered;
            dialog.ShowDialog();
        }

        private static string GetTrackEncodingKind(string codecName)
        {
            string codec = (codecName ?? "").Trim().ToLowerInvariant();
            // Companded PCM, VIDC PCM and ADPCM/DPCM are lossy; check these before the PCM prefix.
            if (codec == "pcm_alaw" || codec == "pcm_mulaw" || codec == "pcm_vidc" ||
                codec.StartsWith("adpcm_", StringComparison.Ordinal) || codec.EndsWith("_dpcm", StringComparison.Ordinal)) return "lossy";
            if (codec.StartsWith("pcm_", StringComparison.Ordinal) || codec.StartsWith("pcm-", StringComparison.Ordinal) ||
                codec.StartsWith("dsd_", StringComparison.Ordinal)) return "lossless";
            switch (codec)
            {
                case "flac": case "alac": case "ape": case "tak": case "tta":
                case "shorten": case "mlp": case "truehd": case "wmalossless": case "mp4als":
                case "ralf": case "atrac3al": case "atrac3pal": case "dst": case "dsf":
                case "dff": case "s302m":
                    return "lossless";
                case "mp1": case "mp2": case "mp3": case "mp3adu": case "mp3on4":
                case "aac": case "aac_latm": case "vorbis": case "opus": case "ac3":
                case "eac3": case "ac4": case "musepack7": case "musepack8": case "wmav1":
                case "wmav2": case "wmapro": case "wmavoice": case "atrac1": case "atrac3":
                case "atrac3p": case "atrac9": case "amr_nb": case "amr_wb": case "speex":
                case "gsm": case "gsm_ms": case "cook": case "sipr": case "ra_144":
                case "ra_288": case "nellymoser": case "dvaudio": case "mace3": case "mace6":
                case "qdm2": case "qdmc": case "qcelp": case "evrc": case "ilbc":
                case "g723_1": case "g729": case "truespeech": case "twinvq": case "sbc":
                case "aptx": case "aptx_hd": case "mpegh_3d_audio":
                    return "lossy";
                // WavPack, DTS and WMA variants are intentionally left unclassified because their
                // lossless modes depend on profile, correction files or stream variants.
                default:
                    return "";
            }
        }

        private static string FitTrackInfoMiddleEllipsis(string value, double availableWidth,
            Typeface typeface, double fontSize, double pixelsPerDip)
        {
            if (string.IsNullOrEmpty(value) || availableWidth <= 0.0) return value ?? "";
            Func<string, double> measure = candidate => new FormattedText(candidate,
                CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, typeface, fontSize,
                Brushes.Transparent, Math.Max(1.0, pixelsPerDip)).WidthIncludingTrailingWhitespace;
            if (measure(value) <= availableWidth) return value;

            int[] starts = StringInfo.ParseCombiningCharacters(value);
            if (starts.Length <= 2) return "...";
            for (int keep = starts.Length - 1; keep >= 2; keep--)
            {
                int left = Math.Max(1, (int)Math.Ceiling(keep * 0.40));
                int right = Math.Max(1, keep - left);
                if (left + right > starts.Length) right = starts.Length - left;
                int leftEnd = left >= starts.Length ? value.Length : starts[left];
                int rightIndex = starts.Length - right;
                int rightStart = rightIndex >= starts.Length ? value.Length : starts[rightIndex];
                string candidate = value.Substring(0, leftEnd) + "..." + value.Substring(rightStart);
                if (measure(candidate) <= availableWidth) return candidate;
            }
            return "...";
        }

        // Opus: the album may sit in the tags of any stream, not only the first audio stream.
        private static string ReadOpusStreamAlbum(string probePath, string fullPath)
        {
            var psi = new ProcessStartInfo
            {
                FileName = probePath,
                Arguments = "-v error -show_entries stream_tags -of default=noprint_wrappers=0:nokey=0 " + QuoteArg(fullPath),
                WorkingDirectory = Path.GetDirectoryName(probePath),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            using (var process = Process.Start(psi))
            {
                if (process == null) return "";
                Task<string> stdout = process.StandardOutput.ReadToEndAsync();
                Task<string> stderr = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(15000))
                {
                    try { process.Kill(); } catch { }
                    return "";
                }
                Task.WaitAll(stdout, stderr);
                if (process.ExitCode != 0) return "";
                foreach (string line in stdout.Result.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!line.StartsWith("TAG:", StringComparison.OrdinalIgnoreCase)) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 4) continue;
                    if (!string.Equals(line.Substring(4, eq - 4).Trim(), "album", StringComparison.OrdinalIgnoreCase)) continue;
                    string value = line.Substring(eq + 1).Trim();
                    if (!string.IsNullOrWhiteSpace(value)) return TrackInfoTagText(value).Trim();
                }
            }
            return "";
        }

        private static string RunTrackInfoProbe(string probePath, string fullPath)
        {
            var psi = new ProcessStartInfo
            {
                FileName = probePath,
                Arguments = "-v error -select_streams a:0 -show_streams -show_format -show_entries " +
                    "stream=index,codec_type,codec_name,codec_long_name,profile,codec_tag_string,sample_fmt,sample_rate,channels,channel_layout,bits_per_sample,bits_per_raw_sample,bits_per_coded_sample,bit_rate,duration,duration_ts,time_base,nb_frames,frame_size,initial_padding,trailing_padding,extradata_size:stream_tags:" +
                    "format=filename,format_name,format_long_name,start_time,duration,size,bit_rate,probe_score:format_tags " +
                    "-of default=noprint_wrappers=0:nokey=0 " + QuoteArg(fullPath),
                WorkingDirectory = Path.GetDirectoryName(probePath),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            using (var process = Process.Start(psi))
            {
                if (process == null) throw new InvalidOperationException("ffprobe did not start.");
                Task<string> stdout = process.StandardOutput.ReadToEndAsync();
                Task<string> stderr = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(15000))
                {
                    try { process.Kill(); } catch { }
                    throw new TimeoutException("ffprobe timed out after 15 seconds.");
                }
                Task.WaitAll(stdout, stderr);
                if (process.ExitCode != 0)
                    throw new InvalidOperationException(string.IsNullOrWhiteSpace(stderr.Result)
                        ? "ffprobe exited with code " + process.ExitCode + "." : stderr.Result.Trim());
                return stdout.Result;
            }
        }

        private void CopySelectedTrackNames()
        {
            List<TrackViewModel> selected = GetSelectedTracks();
            if (selected.Count == 0) return;
            CopyTextToClipboard(string.Join(Environment.NewLine, selected.Select(t => t.FileName)));
        }

        private void CopySelectedTrackPaths()
        {
            List<TrackViewModel> selected = GetSelectedTracks();
            if (selected.Count == 0) return;
            CopyTextToClipboard(string.Join(Environment.NewLine, selected.Select(GetTrackPathForCopy)));
        }

        private void CopyTextToClipboard(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            try
            {
                Clipboard.SetText(text, TextDataFormat.UnicodeText);
            }
            catch (Exception ex)
            {
                LauncherMessageBox(L("Unable to copy to clipboard:") + "\n\n" + ex.Message, AppTitle,
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        // Full clear needs a confirmation as soon as the list holds anything but untouched, waiting tracks.
        private bool ConfirmClearAllResults()
        {
            if (tracks.All(t => t.IsWaitingForStart && !t.IsDone && t.Progress == 0)) return true;
            return LauncherMessageBox(this,
                L("Clear the whole list? All results of the current session, reports and counters will be removed from the launcher. Files already saved to disk are not deleted."),
                AppTitle, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
        }

        private void RemoveSelectedFromQueue()
        {
            List<TrackViewModel> selected = GetSelectedTracks();
            if (!CanRemoveSelectedFromQueue(selected)) return;

            var remove = new HashSet<TrackViewModel>(selected);
            var undo = new QueueRemovalUndoSnapshot
            {
                OriginalInputPaths = new List<string>(inputPaths),
                RemovedTrackPaths = selected.OrderBy(t => t.Index)
                    .Select(t => FindTrackFullPath(t))
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList()
            };

            List<string> remainingPaths = tracks
                .Where(t => !remove.Contains(t))
                .OrderBy(t => t.Index)
                .Select(t => t.FullPath)
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .ToList();

            if (remainingPaths.Count == 0)
            {
                ClearResults();
            }
            else
            {
                // Rebuild the queue from the remaining exact file paths, preserving order.
                SetInputs(remainingPaths);
                BuildQueuePreview();
                UpdateWindowTitle();
                UpdateDropHintVisibility();
                UpdateToolbarState();
            }

            undo.ExpectedInputPaths = new List<string>(inputPaths);
            lastQueueRemovalUndo = undo;
        }

        private static bool SamePathSequence(IList<string> left, IList<string> right)
        {
            if (left == null || right == null || left.Count != right.Count) return false;
            for (int i = 0; i < left.Count; i++)
                if (!string.Equals(left[i], right[i], StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }

        private void UndoLastQueueRemoval()
        {
            QueueRemovalUndoSnapshot undo = lastQueueRemovalUndo;
            if (undo == null || isRunning || preparingInputs) return;
            if (!SamePathSequence(inputPaths, undo.ExpectedInputPaths))
            {
                lastQueueRemovalUndo = null;
                return;
            }

            lastQueueRemovalUndo = null;
            SetInputs(new List<string>(undo.OriginalInputPaths ?? new List<string>()));
            BuildQueuePreview();
            UpdateWindowTitle();
            UpdateDropHintVisibility();
            UpdateToolbarState();

            if (listView != null && undo.RemovedTrackPaths != null && undo.RemovedTrackPaths.Count > 0)
            {
                var removed = new HashSet<string>(undo.RemovedTrackPaths, StringComparer.OrdinalIgnoreCase);
                listView.SelectedItems.Clear();
                TrackViewModel firstRestored = null;
                foreach (TrackViewModel track in tracks)
                {
                    if (track == null || string.IsNullOrWhiteSpace(track.FullPath) || !removed.Contains(track.FullPath)) continue;
                    listView.SelectedItems.Add(track);
                    if (firstRestored == null) firstRestored = track;
                }
                if (firstRestored != null)
                {
                    listView.Focus();
                    listView.ScrollIntoView(firstRestored);
                }
            }
        }

        private void UpdateDropHintVisibility()
        {
            bool preparing = tracks.Count == 0 && isRunning;

            if (tracks.Count == 0 && !isRunning)
            {
                dropHint.Text = inputPaths.Count > 0
                    ? L("Press Start analysis to begin")
                    : L("Drop a folder or audio files here");
                dropHint.Visibility = Visibility.Visible;
            }
            else
            {
                dropHint.Visibility = Visibility.Collapsed;
            }

            // The ring replaces the old "Preparing analysis..." text; the animation runs only while it is shown.
            if (busySpinner != null)
            {
                busySpinner.Visibility = preparing ? Visibility.Visible : Visibility.Collapsed;
                if (preparing)
                {
                    busySpinnerRotate.BeginAnimation(RotateTransform.AngleProperty,
                        new System.Windows.Media.Animation.DoubleAnimation(0, 360, new Duration(TimeSpan.FromSeconds(0.8)))
                        {
                            RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever
                        });
                }
                else
                {
                    busySpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, null);
                }
            }
        }

        // Read the selected palette before BuildUi creates controls from theme tokens.
        private string ReadSavedTheme()
        {
            try
            {
                if (File.Exists(settingsFile))
                {
                    foreach (string line in File.ReadAllLines(settingsFile))
                    {
                        int eqPos = line.IndexOf('=');
                        if (eqPos <= 0) continue;
                        string key = line.Substring(0, eqPos).Trim();
                        if (!string.Equals(key, "Theme", StringComparison.OrdinalIgnoreCase)) continue;

                        string value = line.Substring(eqPos + 1).Trim();
                        return Theme.Normalize(value);
                    }
                }
            }
            catch { }
            return "Dark";
        }

        // Launcher typography settings.
        private void ReadSavedFontSettings()
        {
            try
            {
                if (!File.Exists(settingsFile)) return;
                foreach (string line in File.ReadAllLines(settingsFile))
                {
                    int eqPos = line.IndexOf('=');
                    if (eqPos <= 0) continue;
                    string key = line.Substring(0, eqPos).Trim();
                    string value = line.Substring(eqPos + 1).Trim();

                    if (string.Equals(key, "FontFamily", StringComparison.OrdinalIgnoreCase))
                        uiFontFamily = NormalizeFontFamily(value);
                    else if (string.Equals(key, "FontBold", StringComparison.OrdinalIgnoreCase))
                        uiFontBold = value == "1";
                    else if (string.Equals(key, "FontSize", StringComparison.OrdinalIgnoreCase) &&
                             double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double size))
                        uiFontSize = NormalizeFontSize(size);
                }
            }
            catch { }
        }

        private static string NormalizeFontFamily(string value)
        {
            foreach (string name in UiFontFamilies)
                if (string.Equals(name, (value ?? "").Trim(), StringComparison.OrdinalIgnoreCase))
                    return name;
            return "Segoe UI";
        }

        private static double NormalizeFontSize(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) return 13;
            return Math.Max(11, Math.Min(18, Math.Round(value * 2, MidpointRounding.AwayFromZero) / 2));
        }

        // Width of a ComboBox that fits its widest item in the current font
        // (10 px left margin + 24 px arrow area come from the combo template).
        private double ComboWidthFor(IEnumerable<string> items, double minWidth)
        {
            double widest = 0;
            var face = new Typeface(new FontFamily(uiFontFamily), FontStyles.Normal,
                                    uiFontBold ? FontWeights.SemiBold : FontWeights.Normal, FontStretches.Normal);
            double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            foreach (string item in items)
            {
                var text = new FormattedText(item, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                                             face, uiFontSize, Brushes.Black, dpi);
                widest = Math.Max(widest, text.WidthIncludingTrailingWhitespace);
            }
            return Math.Max(minWidth, Math.Ceiling(widest) + 10 + 24 + 4);
        }

        private double ScaledFontSize(double referenceSize)
        {
            return referenceSize * uiFontSize / 13.0;
        }

        // ---- TIME block geometry ----
        // All sizes are in DIPs and independent of the font size and of the timer text:
        // the divider always sits TimeIconSectionWidth from the plate's inner left edge.
        private const double TimeIconSectionWidth = 36.0;   // left section = x of the divider
        private const double TimeValueSectionWidth = 92.0;  // right section; fits 10:00:00 at the largest font
        private const double TimeIconBaseSize = 14.0;       // icon box at font size 13
        private const double TimeIconBaseStroke = 1.4;

        // Clock icon drawn in a 14 x 14 box, scaled by k (the shape is the original circle + hands).
        private static Geometry BuildTimeIconGeometry(double k)
        {
            var hands = new StreamGeometry();
            using (StreamGeometryContext c = hands.Open())
            {
                c.BeginFigure(new Point(7.0 * k, 3.8 * k), false, false);
                c.LineTo(new Point(7.0 * k, 7.2 * k), true, true);
                c.LineTo(new Point(9.4 * k, 8.6 * k), true, true);
            }
            var group = new GeometryGroup();
            group.Children.Add(new EllipseGeometry(new Point(7.0 * k, 7.0 * k), 5.8 * k, 5.8 * k));
            group.Children.Add(hands);
            group.Freeze();
            return group;
        }

        private double CurrentDpiScale()
        {
            try { return Math.Max(0.5, VisualTreeHelper.GetDpi(this).DpiScaleX); }
            catch { return 1.0; }
        }

        private double SnapToDevicePixel(double dips)
        {
            double dpi = CurrentDpiScale();
            return Math.Round(dips * dpi, MidpointRounding.AwayFromZero) / dpi;
        }

        // Lays out the three parts of the TIME plate for the current font size / DPI.
        //  * divider: fixed column, 1 device pixel wide - never moves;
        //  * icon: scaled with the font, centred in the left section (both axes) - its centre never moves;
        //  * timer: right-aligned, its right inset = the icon's visible left inset (RightPadding = LeftPaddingToIcon),
        //    so a smaller icon means a larger inset on both sides; only the digits' font size may shrink to fit.
        private void ApplyTimeGeometry()
        {
            if (timeIcon == null || timeValue == null || timeDividerColumn == null || timeDivider == null || timeBox == null) return;

            double dpi = CurrentDpiScale();
            timeDividerColumn.Width = new GridLength(1.0 / dpi); // exactly one device pixel

            // Divider length follows the plate height (25% inset top and bottom), so its proportions
            // stay the same at every font size.
            double inset = SnapToDevicePixel(0.25 * (ScaledControlHeight(26) - 2));
            timeDivider.Margin = new Thickness(0, inset, 0, inset);

            double k = uiFontSize / 13.0;
            double box = TimeIconBaseSize * k;
            double stroke = TimeIconBaseStroke * k;
            Geometry geometry = BuildTimeIconGeometry(k);
            timeIcon.Width = box;
            timeIcon.Height = box;
            timeIcon.StrokeThickness = stroke;
            timeIcon.Data = geometry;

            // Visible left edge of the icon (stroke included) measured from the plate's inner left edge.
            var pen = new Pen(Brushes.Black, stroke)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round
            };
            Rect visible = geometry.GetRenderBounds(pen);
            double leftPaddingToIcon = (TimeIconSectionWidth - box) / 2.0 + visible.Left;
            double rightPadding = SnapToDevicePixel(leftPaddingToIcon);

            timeValue.Margin = new Thickness(0, 0, rightPadding, 0);

            // Visual rhythm of the bottom bar, measured text-to-text (round dots ignored):
            //   last digit of the timer -> "CDDA"  must equal  "0" of "CDDA 0" -> "MPEG".
            // The second distance is 6 Consolas characters (count padding + StatGap + "● ") at the launcher
            // font size. The first one is: timer right padding + plate border + plate margin + "● " (2 characters),
            // so the plate margin is the remaining 4 characters minus the padding and the border. It follows the
            // font size, unlike the old fixed 16 DIP.
            int gapChars = StatGap.Length + StatCountWidth - 1;
            double plateMargin = gapChars * MeasureTimeDigits("0", uiFontSize) - rightPadding - 1.0;
            timeBox.Margin = new Thickness(0, 0, SnapToDevicePixel(Math.Max(0.0, plateMargin)), 0);

            // Only the digits may shrink, and only when the widest format (10:00:00) no longer fits.
            double size = ScaledFontSize(13);
            double available = Math.Max(1.0, TimeValueSectionWidth - rightPadding);
            double widest = MeasureTimeDigits("10:00:00", size);
            if (widest > available)
                size = Math.Max(6.0, Math.Floor(size * available / widest * 4.0) / 4.0);
            timeValue.FontSize = size;
        }

        private double MeasureTimeDigits(string text, double fontSize)
        {
            try
            {
                var face = new Typeface(new FontFamily("Consolas"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
                var formatted = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                                                  face, fontSize, Brushes.Black, VisualTreeHelper.GetDpi(this).PixelsPerDip);
                return formatted.WidthIncludingTrailingWhitespace;
            }
            catch
            {
                return text.Length * fontSize * 0.55; // Consolas advance is 0.55 em
            }
        }

        protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
        {
            base.OnDpiChanged(oldDpi, newDpi);
            ApplyTimeGeometry();
        }

        // Fixed control heights stay as designed up to 16 pt and grow only above that,
        // so 17-18 pt text is not squeezed into 28/32 px controls.
        private double ScaledControlHeight(double baseHeight)
        {
            return Math.Max(baseHeight, Math.Ceiling(baseHeight * uiFontSize / 16.0));
        }

        // Widest of the given texts in the current launcher font (no padding added).
        private double MeasureTextWidth(IEnumerable<string> items)
        {
            double widest = 0;
            var face = new Typeface(new FontFamily(uiFontFamily), FontStyles.Normal,
                                    uiFontBold ? FontWeights.SemiBold : FontWeights.Normal, FontStretches.Normal);
            double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            foreach (string item in items)
            {
                var text = new FormattedText(item ?? "", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                                             face, uiFontSize, Brushes.Black, dpi);
                widest = Math.Max(widest, text.WidthIncludingTrailingWhitespace);
            }
            return Math.Ceiling(widest);
        }

        // The window may never be narrower than its top bar needs in the current language and
        // font size (Add, Start analysis, mode selector, icons), so nothing is clipped.
        private void UpdateMinWidthForToolbar()
        {
            double needed = Math.Max(780, Math.Round(780.0 * uiFontSize / 13.0));
            if (topBarPanel != null)
            {
                topBarPanel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                needed = Math.Max(needed, Math.Ceiling(topBarPanel.DesiredSize.Width) + 24);
            }
            MinWidth = Math.Min(needed, SystemParameters.WorkArea.Width);
        }

        // Check box label that wraps instead of widening the whole dialog.
        private TextBlock WrapCheckContent(string text)
        {
            return new TextBlock
            {
                Text = text,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = Math.Min(SystemParameters.WorkArea.Width * 0.5, 480.0 * uiFontSize / 13.0)
            };
        }

        // "+ Add" pickers start where the user last picked from, else in the current list's folder.
        private string AddDialogHistoryAnchor()
        {
            try
            {
                if (!string.IsNullOrEmpty(lastAddPath) && Directory.Exists(lastAddPath)) return lastAddPath;
                if (rootFolders.Count > 0 && Directory.Exists(rootFolders[0])) return rootFolders[0];
            }
            catch { }
            return null;
        }

        // First run (nothing remembered, empty list): Music, else Documents.
        private static string AddDialogFallbackFolder()
        {
            try
            {
                string music = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);
                if (!string.IsNullOrEmpty(music) && Directory.Exists(music)) return music;
                string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                if (!string.IsNullOrEmpty(docs) && Directory.Exists(docs)) return docs;
            }
            catch { }
            return null;
        }

        private string AddDialogAnchor()
        {
            return AddDialogHistoryAnchor() ?? AddDialogFallbackFolder();
        }

        // Preview windows: the dropped item is remembered only if it actually produced tracks.
        // A folder qualifies when a resolved audio file lies under it, a file when it is among them.
        private void RememberDroppedPath(IEnumerable<string> dropped, IList<string> resolvedFiles)
        {
            try
            {
                if (dropped == null || resolvedFiles == null || resolvedFiles.Count == 0) return;
                var files = new HashSet<string>(resolvedFiles.Select(NormalizeShellPath), StringComparer.OrdinalIgnoreCase);
                var productive = new List<string>();
                foreach (string raw in dropped)
                {
                    if (string.IsNullOrWhiteSpace(raw)) continue;
                    string p = NormalizeShellPath(raw);
                    if (string.IsNullOrWhiteSpace(p)) continue;
                    if (DirectoryExistsForLauncher(p))
                    {
                        string prefix = p.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
                                        Path.DirectorySeparatorChar;
                        if (files.Any(f => f.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                            productive.Add(p);
                    }
                    else if (files.Contains(p))
                        productive.Add(p);
                }
                RememberDroppedPath(productive);
            }
            catch { }
        }

        // Drag & drop counts as a pick: a dropped folder is remembered itself,
        // a dropped file by the folder that contains it. First usable item wins.
        private void RememberDroppedPath(IEnumerable<string> dropped)
        {
            try
            {
                if (dropped == null) return;
                foreach (string raw in dropped)
                {
                    if (string.IsNullOrWhiteSpace(raw)) continue;
                    string p = NormalizeShellPath(raw);
                    if (string.IsNullOrWhiteSpace(p)) continue;
                    if (DirectoryExistsForLauncher(p)) { RememberAddPath(p); return; }
                    if (FileExistsForLauncher(p) && SupportedExt.Contains(Path.GetExtension(p)))
                    {
                        RememberAddPath(Path.GetDirectoryName(p));
                        return;
                    }
                }
            }
            catch { }
        }

        private void RememberAddPath(string path)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path)) return;
                string full = Path.GetFullPath(path);
                if (!Directory.Exists(full)) return;
                if (string.Equals(full, lastAddPath, StringComparison.OrdinalIgnoreCase)) return;
                lastAddPath = full;
                SaveSettings();
            }
            catch { }
        }

        private void ApplyFontSettings()
        {
            uiFontFamily = NormalizeFontFamily(uiFontFamily);
            uiFontSize = NormalizeFontSize(uiFontSize);

            FontFamily = new FontFamily(uiFontFamily);
            FontSize = uiFontSize;
            FontWeight = uiFontBold ? FontWeights.SemiBold : FontWeights.Normal;

            // The mode selector is as wide as its widest item in the current font and weight.
            if (modeCombo != null && modeCombo.Items.Count > 0)
                modeCombo.Width = ComboWidthFor(modeCombo.Items.Cast<string>(), 200);

            // The five toolbar buttons and the mode selector grow with the font.
            MinWidth = Math.Max(780, Math.Round(780.0 * uiFontSize / 13.0));

            // The column header size is consumed through DynamicResource by the header style;
            // updating the resource refreshes already-created headers.
            Resources[HeaderFontSizeResourceKey] = ScaledFontSize(12);

            // These controls have explicit FontSize values, so they do not inherit Window.FontSize.
            // Refresh them here whenever the user changes the launcher typography.
            // The context menu lives in its own popup tree and does not inherit from the window: update it directly.
            ApplyTrackContextMenuFont(trackContextMenu);
            if (dropHint != null) dropHint.FontSize = ScaledFontSize(18);
            ApplyTimeGeometry();

            // The Result column's minimum width depends on the current UI font size.
            // Keep enough room for the verdict and its optional track-warning glyph.
            if (resultColumn != null && resultColumn.Width < ResultColumnMinWidth)
            {
                bool wasAdjustingColumns = adjustingColumns;
                adjustingColumns = true;
                try { resultColumn.Width = ResultColumnMinWidth; }
                finally { adjustingColumns = wasAdjustingColumns; }
            }
            if (listView != null && fileNameColumn != null)
                ResizeFileNameColumn(listView);

            // The preview tools use the same launcher typography preferences.
            // Keep already-open windows in sync when Settings changes, too.
            if (activeSpectrogramPreview != null)
                activeSpectrogramPreview.ApplyFontSettings(uiFontFamily, uiFontSize, uiFontBold);
            if (activeFrequencyAnalysisWindow != null)
                activeFrequencyAnalysisWindow.ApplyFontSettings(uiFontFamily, uiFontSize, uiFontBold);
        }
    }
}
