// SPDX-License-Identifier: MPL-2.0
#nullable enable
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PCLLF.Wpf.Glass;

/// <summary>Only the background is downsampled. Foreground text, input and clipping stay in DIPs.</summary>
public static class GlassBackdropSampling
{
    private static bool Enabled(string key) => AppContext.TryGetSwitch(key, out bool enabled) && enabled;
    private static readonly bool FullSize = Enabled("PCLLF.Rendering.FullSizeSnapshot");
    private static readonly bool Reduced = Enabled("PCLLF.Rendering.SmallSnapshot");
    private static readonly bool LegacyCards = Enabled("PCLLF.Rendering.LegacyCardFrost");
    private static readonly bool FailShared = Enabled("PCLLF.Rendering.FailSharedFrost");

    public static BitmapSource Capture(FrameworkElement target)
    {
        var size = target.RenderSize;
        var dpi = VisualTreeHelper.GetDpi(target);
        double w = size.Width * dpi.DpiScaleX, h = size.Height * dpi.DpiScaleY;
        // Keep small dialogs at native resolution. Bound the temporary render target on large displays.
        double scale = FullSize || size.Width * size.Height <= 180_000 ? 1 : Reduced ? .35 : .5;
        scale = Math.Min(scale, Math.Min(4096 / Math.Max(w, h), Math.Sqrt(2_000_000 / (w * h))));
        int width = Math.Max(1, (int)Math.Ceiling(w * scale));
        int height = Math.Max(1, (int)Math.Ceiling(h * scale));
        var image = new RenderTargetBitmap(width, height, 96 * width / size.Width, 96 * height / size.Height, PixelFormats.Pbgra32);
        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.LowQuality);
        var bounds = new Rect(size);
        Rect viewbox = VisualTreeHelper.GetParent(target) is Visual parent
            ? target.TransformToVisual(parent).TransformBounds(bounds) : bounds;
        using (DrawingContext drawing = visual.RenderOpen())
            drawing.DrawRectangle(new VisualBrush(target) {
                Stretch = Stretch.Fill, ViewboxUnits = BrushMappingMode.Absolute, Viewbox = viewbox
            }, null, bounds);
        image.Render(visual);
        image.Freeze();
        return image;
    }

    // Only use the shared raster for an exact match to the classic ImageBrush layout.
    // Video, tiles, effects, custom placement and other visual content stay on the live path.
    public static bool TryWallpaper(Panel host, double radius, bool build, out ImageSource? image,
        out double padding, out bool pending)
    {
        image = null;
        padding = 0;
        pending = false;
        if (LegacyCards || host.Effect != null || host.OpacityMask != null || host.Clip != null ||
            host.Children.Count != 0 || host.Background is not ImageBrush {
                ImageSource: BitmapSource { IsFrozen: true } source, TileMode: TileMode.None,
                Stretch: Stretch.Fill or Stretch.UniformToFill, AlignmentX: AlignmentX.Center, AlignmentY: AlignmentY.Center,
                ViewboxUnits: BrushMappingMode.RelativeToBoundingBox, ViewportUnits: BrushMappingMode.RelativeToBoundingBox
            } brush || brush.Viewbox != new Rect(0, 0, 1, 1) || brush.Viewport != new Rect(0, 0, 1, 1) ||
            !brush.Transform.Value.IsIdentity || !brush.RelativeTransform.Value.IsIdentity) return false;
        if (!WallpaperBlurCache.TryGet(host, source, brush.Stretch, radius, out var frame)) {
            if (FailShared) return false;
            if (!build) { pending = true; return false; }
            frame = WallpaperBlurCache.GetOrCreate(host, source, brush.Stretch, radius);
        }
        if (frame.Padding <= 0) return false;
        image = frame.Source;
        padding = frame.Padding;
        return true;
    }

    public static void Release(FrameworkElement host, ImageSource source) => WallpaperBlurCache.RemoveSource(host, source);
}
