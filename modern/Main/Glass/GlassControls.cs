// SPDX-License-Identifier: MPL-2.0
#nullable enable
using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Path = System.Windows.Shapes.Path;

namespace PCL;

/// <summary>Modern workbench controls. Pages supply content, placement and behaviour.
/// Sizes and templates live in GlassPresentationResources, colours in the nearest page palette.</summary>
internal static class GlassControls
{
    internal enum Tone { Normal, Primary, Caution, Danger }
    internal enum Size { Standard, Search, Compact, Inline }

    private static ResourceDictionary Resources => GlassPageResources.GetSharedResources();
    internal static FontFamily BodyFont => (FontFamily)Resources["GlassPresentationFont"];
    internal static FontFamily DisplayFont => (FontFamily)Resources["GlassPresentationDisplayFont"];
    internal static double ControlHeight => (double)Resources["GlassControlHeight"];
    internal static double SearchHeight => (double)Resources["GlassSearchHeight"];
    internal static CornerRadius ControlRadius => (CornerRadius)Resources["GlassControlRadius"];

    // Custom templates keep the same keyboard focus and motion policy as standard commands.
    internal static void ApplyButtonFeedback(Button button)
    {
        button.FocusVisualStyle = (Style)Resources["GlassPresentationFocus"];
        PCLLF.Wpf.Motion.PressFeedback.SetIsEnabled(button, true);
    }

    internal static Button Command(string text, Action? invoke = null, Tone tone = Tone.Normal, Size size = Size.Standard)
    {
        var button = new Button { Content = text, Style = (Style)Resources[tone switch {
            Tone.Normal => "GlassCommand",
            Tone.Primary => "GlassPrimaryCommand",
            Tone.Caution => "GlassCautionCommand",
            Tone.Danger => "GlassDangerCommand",
            _ => throw new ArgumentOutOfRangeException(nameof(tone))
        }] };
        if (size != Size.Standard)
        {
            double height = size switch {
                Size.Search => SearchHeight,
                Size.Compact => (double)Resources["GlassCompactHeight"],
                Size.Inline => (double)Resources["GlassInlineHeight"],
                _ => throw new ArgumentOutOfRangeException(nameof(size))
            };
            button.Height = button.MinHeight = height;
            button.MinWidth = 0;
            if (size != Size.Search) button.Padding = (Thickness)Resources["GlassCompactPadding"];
        }
        if (invoke != null) button.Click += (_, _) => invoke();
        return button;
    }

    internal static Button Icon(UIElement glyph, string label, double size, Action? invoke = null)
    {
        var button = new Button {
            Style = (Style)Resources["GlassPresentationIconButton"], Content = glyph,
            Width = size, Height = size, ToolTip = label
        };
        AutomationProperties.SetName(button, label);
        if (invoke != null) button.Click += (_, _) => invoke();
        return button;
    }

    internal static Button Close(string label, double size, double glyphSize, Action? invoke = null)
    {
        var cross = new Path {
            Data = (Geometry)Resources["GlassCloseGlyph"], Stretch = Stretch.Uniform,
            Width = glyphSize, Height = glyphSize, StrokeThickness = 1.5,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
        };
        var button = Icon(cross, label, size, invoke);
        cross.SetBinding(Path.StrokeProperty, new System.Windows.Data.Binding(nameof(Button.Foreground)) { Source = button });
        return button;
    }
}
