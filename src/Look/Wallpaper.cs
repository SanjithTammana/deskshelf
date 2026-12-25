using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DeskShelf;

/// <summary>Draws theme wallpapers, and reads or sets the Windows one.</summary>
internal static class Wallpaper
{
    // From the monitor itself: the scale in force at sign-in may not be the main screen's any more.
    public static (int W, int H) Screen => Display.Connected().FirstOrDefault(d => d.Primary) is { } main
        ? ((int)main.Bounds.Width, (int)main.Bounds.Height)
        : ((int)Math.Round(SystemParameters.PrimaryScreenWidth * Icons.Scale), (int)Math.Round(SystemParameters.PrimaryScreenHeight * Icons.Scale));

    public static BitmapSource Render(Theme t, int width, int height)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var all = new Rect(0, 0, width, height);
            Color a = Theme.Parse(t.Back1), b = Theme.Parse(t.Back2);
            dc.DrawRectangle(t.Pattern == "Plain" ? Look.Solid(a) : new LinearGradientBrush(a, b, new Point(0, 0), new Point(0.6, 1)), null, all);
            var unit = height / 1000.0;
            if (t.Pattern == "Photo" && File.Exists(t.Photo) && TryLoad(t.Photo) is { } photo)
            {
                var fill = Math.Max((double)width / photo.PixelWidth, (double)height / photo.PixelHeight);
                var (w, h) = (photo.PixelWidth * fill, photo.PixelHeight * fill);
                dc.PushClip(new RectangleGeometry(all));
                dc.DrawImage(photo, new Rect((width - w) / 2, (height - h) / 2, w, h));
                dc.Pop();
            }
            if (t.Pattern == "Glow")
            {
                // Soft pools of light give the glass something to show.
                foreach (var (x, y, r, colour, alpha) in new[] { (0.18, 0.22, 0.42, t.Accent, 0.22), (0.78, 0.30, 0.50, t.Ink, 0.14), (0.52, 0.92, 0.55, t.Accent, 0.16), (0.95, 0.85, 0.35, t.Ink, 0.12) })
                {
                    var c = Theme.Parse(colour);
                    var glow = new RadialGradientBrush(Color.FromArgb((byte)(alpha * 255), c.R, c.G, c.B), Color.FromArgb(0, c.R, c.G, c.B));
                    dc.DrawEllipse(glow, null, new Point(width * x, height * y), width * r / 2, width * r / 2);
                }
            }
            if (t.Pattern == "Dots")
            {
                var ink = Theme.Luminance(a) > 0.5 ? Colors.Black : Colors.White;
                var dot = Look.Solid(ink, 0.13);
                for (var y = 14 * unit; y < height; y += 28 * unit)
                for (var x = 14 * unit; x < width; x += 28 * unit)
                    dc.DrawEllipse(dot, null, new Point(x, y), 1.7 * unit, 1.7 * unit);
                var c = Theme.Parse(t.Accent);
                var glow = new RadialGradientBrush(Color.FromArgb(84, c.R, c.G, c.B), Color.FromArgb(0, c.R, c.G, c.B));
                dc.DrawEllipse(glow, null, new Point(width * 0.82, height * 0.18), width * 0.22, width * 0.22);
                var glow2 = new RadialGradientBrush(Color.FromArgb(62, ink.R, ink.G, ink.B), Color.FromArgb(0, ink.R, ink.G, ink.B));
                dc.DrawEllipse(glow2, null, new Point(width * 0.2, height * 0.8), width * 0.3, width * 0.3);
            }
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    // A picture Windows cannot decode leaves the plain gradient, not a DeskShelf that will not start.
    private static BitmapImage? TryLoad(string file)
    {
        try { return Load(file); }
        catch (Exception e)
        {
            Log.Write($"photo: {e.GetType().Name} {e.HResult:X8}");
            return null;
        }
    }

    private static BitmapImage Load(string file)
    {
        var (wide, tall) = (0, 0);
        using (var header = File.OpenRead(file))
        {
            var frame = BitmapDecoder.Create(header, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None).Frames[0];
            (wide, tall) = (frame.PixelWidth, frame.PixelHeight);
        }
        var image = new BitmapImage();
        image.BeginInit();
        // A huge picture would take a great deal of memory at every start. It is made smaller only as far as
        // it still covers a large screen, so a panorama stays sharp, and never past forty million pixels.
        var scale = Math.Min(1, Math.Max(5120.0 / wide, 2880.0 / tall));
        var pixels = (double)wide * tall;
        if (pixels * scale * scale > 40_000_000) scale = Math.Sqrt(40_000_000 / pixels);
        if (scale < 1) image.DecodePixelWidth = Math.Max(1, (int)(wide * scale));
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
        image.UriSource = new Uri(file);
        image.EndInit();
        image.Freeze();
        return image;
    }

    /// <summary>A small, heavily blurred copy; stretched back up it reads as frosted glass.</summary>
    public static BitmapSource? Frost(BitmapSource source)
    {
        try
        {
            var (sw, sh) = Screen;
            int w = Math.Max(1, sw / 8), h = Math.Max(1, sh / 8);
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
                dc.DrawImage(source, new Rect(0, 0, w, h));
            var small = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            small.Render(visual);
            var pixels = new byte[w * h * 4];
            small.CopyPixels(pixels, w * 4, 0);
            var other = new byte[pixels.Length];
            for (var pass = 0; pass < 3; pass++)
            {
                Blur(pixels, other, w, h, 4, 1, 0);
                Blur(other, pixels, w, h, 4, 0, 1);
            }
            var result = BitmapSource.Create(w, h, 96, 96, PixelFormats.Pbgra32, null, pixels, w * 4);
            result.Freeze();
            return result;
        }
        catch (Exception e)
        {
            Log.Write($"glass: {e.GetType().Name} {e.HResult:X8}");
            return null;
        }
    }

    private static void Blur(byte[] from, byte[] to, int w, int h, int r, int dx, int dy)
    {
        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        for (var c = 0; c < 4; c++)
        {
            var sum = 0;
            for (var k = -r; k <= r; k++)
                sum += from[(Math.Clamp(y + k * dy, 0, h - 1) * w + Math.Clamp(x + k * dx, 0, w - 1)) * 4 + c];
            to[(y * w + x) * 4 + c] = (byte)(sum / (2 * r + 1));
        }
    }

    public static void SavePng(BitmapSource image, string file)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = File.Create(file);
        encoder.Save(stream);
    }

    public static string Current()
    {
        var path = new System.Text.StringBuilder(520);
        return SystemParametersInfo(0x73 /* get wallpaper */, path.Capacity, path, 0) ? path.ToString() : "";
    }

    public static bool Set(string file) => SystemParametersInfo(0x14 /* set wallpaper */, 0, new System.Text.StringBuilder(file), 3);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SystemParametersInfo(int action, int size, System.Text.StringBuilder value, int flags);
}
