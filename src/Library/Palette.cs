using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DeskShelf;

/// <summary>A theme taken from a picture's own colours, on this computer.</summary>
internal static class Palette
{
    /// <summary>Null when the file is not a picture that can be read. Safe to call off the screen's thread.</summary>
    public static Theme? FromFile(string path)
    {
        try
        {
            if (new FileInfo(path).Length > 60_000_000) return null;
            using var file = File.OpenRead(path);
            // Only the header is read first, so a picture claiming to be enormous is turned away unopened.
            var frame = BitmapDecoder.Create(file, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None).Frames[0];
            if ((long)frame.PixelWidth * frame.PixelHeight > 120_000_000) return null;
            // Before decoding: a sliver a pixel wide scaled up to 64 would be billions of pixels.
            if (frame.PixelWidth > frame.PixelHeight * 40L || frame.PixelHeight > frame.PixelWidth * 40L) return null;
            file.Position = 0;
            var small = new BitmapImage();
            small.BeginInit();
            small.CacheOption = BitmapCacheOption.OnLoad;
            small.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            small.DecodePixelWidth = 64;
            small.StreamSource = file;
            small.EndInit();
            var rgb = new FormatConvertedBitmap(small, PixelFormats.Bgra32, null, 0);
            if (rgb.PixelWidth is 0 || (long)rgb.PixelWidth * rgb.PixelHeight > 100_000) return null; // a sliver scaled to 64 wide can be very tall
            var bytes = new byte[rgb.PixelWidth * rgb.PixelHeight * 4];
            rgb.CopyPixels(bytes, rgb.PixelWidth * 4, 0);
            var pixels = new List<Color>();
            for (var i = 0; i < bytes.Length; i += 4)
                if (bytes[i + 3] > 128) pixels.Add(Color.FromRgb(bytes[i + 2], bytes[i + 1], bytes[i]));
            return From(pixels) is { } theme ? theme with { Pattern = "Photo", Photo = path } : null;
        }
        catch (Exception e)
        {
            Log.Write($"picture: {e.GetType().Name} {e.HResult:X8}");
            return null;
        }
    }

    public static Theme? From(IReadOnlyList<Color> pixels)
    {
        if (pixels.Count == 0) return null;
        static string Hex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        static Color Mix(Color a, Color b, double t) =>
            Color.FromRgb((byte)Math.Round(a.R + (b.R - a.R) * t), (byte)Math.Round(a.G + (b.G - a.G) * t), (byte)Math.Round(a.B + (b.B - a.B) * t));
        static double Vivid(Color c)
        {
            var (most, least) = (Math.Max(c.R, Math.Max(c.G, c.B)), Math.Min(c.R, Math.Min(c.G, c.B)));
            return (most - least) / 255.0;
        }
        var groups = pixels.GroupBy(c => (c.R >> 5, c.G >> 5, c.B >> 5))
            .Select(g => (Colour: Color.FromRgb((byte)g.Average(c => c.R), (byte)g.Average(c => c.G), (byte)g.Average(c => c.B)), Share: g.Count() / (double)pixels.Count))
            .OrderByDescending(g => g.Share).ToList();
        var main = groups[0].Colour;
        var light = pixels.Average(c => Theme.Luminance(c)) > 0.62;
        var (black, white) = (Color.FromRgb(8, 8, 9), Color.FromRgb(250, 250, 249));
        var tile = light ? Mix(main, white, 0.9) : Mix(main, black, 0.86);
        var away = light ? black : white;

        // Moves a colour towards black or white until it can be read on the tiles.
        Color Readable(Color c, double needed)
        {
            for (var step = 0; step <= 20; step++)
            {
                var tried = Mix(c, away, step / 20.0);
                if (Library.Contrast(Hex(tried), Hex(tile)) >= needed) return tried;
            }
            return away;
        }
        var accent = groups.Where(g => g.Share >= 0.01).OrderByDescending(g => Vivid(g.Colour) * Math.Sqrt(g.Share)).Select(g => g.Colour).FirstOrDefault(main);
        var ink = Readable(Mix(away, accent, 0.12), 7);
        var second = groups.Skip(1).Where(g => g.Share >= 0.05).Select(g => g.Colour).FirstOrDefault(Mix(main, black, 0.45));
        return new Theme
        {
            Name = "From a picture", Custom = true, Tile = Hex(tile), Ink = Hex(ink), Accent = Hex(Readable(accent, 3)),
            Back1 = Hex(main), Back2 = Hex(second), Pattern = "Glow", Glass = 0.34
        };
    }
}
