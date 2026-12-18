// SPDX-License-Identifier: MPL-2.0
extern alias classicPresentation;
extern alias classicWpf;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PCL;
using PCLLF.Wpf.Glass;
using ClassicFrost = classicPresentation::PCLLF.Presentation.Controls.ClassicFrost;

namespace PCLLF.Native.Facade.Tests;

// Opt-in, isolated WPF replay. Times are synchronous work on this dispatcher, not GPU frame times.
internal static class RenderingMapChecks {
    internal static void Run(string mode) {
        bool baseline = mode == "A";
        AppContext.SetSwitch("PCLLF.Rendering.FullSizeSnapshot", baseline);
        AppContext.SetSwitch("PCLLF.Rendering.SmallSnapshot", mode == "small");
        AppContext.SetSwitch("PCLLF.Rendering.LegacyCardFrost", baseline);
        AppContext.SetSwitch("PCLLF.Rendering.DisablePaletteCache", baseline);
        AppContext.SetSwitch("PCLLF.Rendering.FailSharedFrost", mode == "fallback");
        var root = new Grid { Width = 1200, Height = 720, Background = Brushes.Black };
        var window = new Window { WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
            ShowActivated = false, ShowInTaskbar = false, Left = -30000, Top = -30000,
            Width = 1200, Height = 720, Content = root };
        var pixels = new byte[1200 * 720 * 4];
        for (int i = 0; i < pixels.Length; i += 4) {
            int x = i / 4 % 1200, y = i / 4800;
            pixels[i + (x < 600 ? 2 : 0)] = 255;
            pixels[i + 1] = (byte)(y / 48 % 2 * 160);
            pixels[i + 3] = 255;
        }
        var picture = BitmapSource.Create(1200, 720, 96, 96, PixelFormats.Bgra32, null, pixels, 4800);
        picture.Freeze();
        try {
            window.Show();
            VisualAssetChecks.Drain();
            Console.WriteLine($"Rendering {mode}, {VisualTreeHelper.GetDpi(root).PixelsPerInchX} DPI");
            Measure("palette", () => GlassSidebarPalette.Sample(picture));
            ClassicCards(root, picture, !baseline && mode != "fallback");
            root.Children.Clear();
            ClassicFrost.SetBackdrop(root, null);
            Modal(root, picture);
        } finally { window.Close(); VisualAssetChecks.Drain(); }
    }

    private static void Measure(string name, Action sample) {
        double[] ms = new double[31];
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < ms.Length; i++) {
            long start = Stopwatch.GetTimestamp();
            sample();
            ms[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Array.Sort(ms, 1, 30);
        Console.WriteLine($"BENCH {name} cold={ms[0]:F3} median={ms[15]:F3} p95={ms[29]:F3} ms allocated={bytes}");
    }

    private static void ClassicCards(Grid root, BitmapSource picture, bool shared) {
        var cache = typeof(classicWpf::PCLLF.Wpf.Glass.GlassMaterial).Assembly
            .GetType("PCLLF.Wpf.Glass.WallpaperBlurCache", true)!;
        long Builds() => (long)Native.Property(cache, "BuildCount").GetValue(null)!;
        long start = Builds();
        var backdrop = new Canvas { Background = new ImageBrush(picture) { Stretch = Stretch.UniformToFill } };
        var stack = new StackPanel();
        for (int i = 0; i < 50; i++) stack.Children.Add(new ClassicFrost {
            Height = 64, Margin = new Thickness(20, 4, 20, 4), CornerRadius = new CornerRadius(8)
        });
        var scroll = new ScrollViewer { Content = stack, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden };
        root.Resources["ColorBrushBackground"] = Brushes.Black;
        root.Children.Add(backdrop);
        root.Children.Add(scroll);
        ClassicFrost.SetBackdrop(root, backdrop);
        root.UpdateLayout();
        VisualAssetChecks.Drain();
        long prepared = Builds();
        var raster = new RenderTargetBitmap(1200, 720, 96, 96, PixelFormats.Pbgra32);
        int offset = 0;
        Measure("scroll50", () => {
            scroll.ScrollToVerticalOffset(offset);
            offset += 36;
            root.UpdateLayout();
            raster.Render(root);
        });
        Console.WriteLine($"SHARED built={prepared - start} scrollRebuilds={Builds() - prepared}");
        Native.Check(prepared - start == (shared ? 1 : 0) && Builds() == prepared, "Unexpected card raster rebuild count.");
        var sample = new byte[4];
        raster.CopyPixels(new Int32Rect(599, 36, 1, 1), sample, 4, 0);
        Native.Check(sample[0] > 40 && sample[2] > 40, "Card did not blur the red/blue seam.");
        Console.WriteLine($"Card seam BGR={sample[0]},{sample[1]},{sample[2]}");
        var card = (ClassicFrost)stack.Children[15];
        var slice = (Border)card.Children[0];
        if (shared) {
            Native.Check(slice.Background is ImageBrush { ImageSource: BitmapSource } && slice.Effect == null,
                "Visible card still uses its own blur.");
            var first = ((ImageBrush)slice.Background).ImageSource;
            card.IsSidebar = true;
            VisualAssetChecks.Drain();
            Native.Check(Builds() == prepared + 1 && slice.Background is ImageBrush sidebar &&
                !ReferenceEquals(first, sidebar.ImageSource), "Sidebar did not use a distinct radius.");
            card.IsSidebar = false;
            backdrop.Opacity = .4;
            Native.Check(slice.Background is ImageBrush faded && ReferenceEquals(faded.ImageSource, first) &&
                Math.Abs(faded.Opacity - .4) < .001, "Opacity change rebuilt or lost the shared frame.");
            backdrop.Background = new ImageBrush(picture) { TileMode = TileMode.Tile };
            Native.Check(slice.Background is VisualBrush && slice.Effect != null, "A tiled wallpaper used the wrong sampling path.");
        }
    }

    private static void Modal(Grid root, BitmapSource picture) {
        var body = new Grid { Background = new ImageBrush(picture) };
        for (int i = 0; i < 24; i++) body.Children.Add(new TextBlock {
            Text = "Minecraft   1.21.1   Fabric   Mod   资源管理", FontSize = 18,
            VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(30, 28 * i, 0, 0)
        });
        var still = new Image { Stretch = Stretch.Fill };
        var scrim = new Border();
        var dialog = new Border { Width = 500, Height = 300, Background = Brushes.Black };
        root.Children.Add(body); root.Children.Add(still); root.Children.Add(scrim); root.Children.Add(dialog);
        root.UpdateLayout();
        using var effects = new GlassModalEffects(root, body, body, scrim, dialog, null, still) { UseWorkspaceMaterial = true };
        using var report = new GlassMessageDialog(new ModMain.MyMsgBoxConverter {
            Title = "Minecraft 出现错误", Text = "fixture", Button1 = "确定"
        }, () => { }, _ => { });
        var motion = (PCLLF.Wpf.Motion.SpringMotion)Native.Get(effects, "_motion")!;
        void Cycle(object message) {
            effects.SetMessage(message);
            Native.Check(!body.IsHitTestVisible && dialog.IsHitTestVisible && scrim.IsHitTestVisible, "Modal input was not seized.");
            motion.Snap(1);
            if (message == report && still.Source is BitmapSource frame)
                Native.Check(Math.Abs(frame.Width - root.ActualWidth) <= 1, "Modal capture changed logical width.");
            effects.SetMessage(null);
            motion.Snap(0);
            Native.Check(still.Source == null && body.IsHitTestVisible && !scrim.IsHitTestVisible, "Stale modal snapshot or input.");
        }
        Measure("workspace", () => Cycle(new object()));
        Measure("report", () => Cycle(report));
        effects.SetMessage(report);
        var snapshot = (BitmapSource)still.Source;
        effects.RefreshSnapshot();
        VisualAssetChecks.Drain();
        Native.Check(ReferenceEquals(snapshot, still.Source), "Stable modal recaptured identical content.");
        Console.WriteLine($"SNAP {snapshot.PixelWidth}x{snapshot.PixelHeight} logical={snapshot.Width:F1}x{snapshot.Height:F1}");
        effects.SetMessage(null);
        motion.Snap(0);
    }
}
