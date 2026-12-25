using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DeskShelf;

/// <summary>
/// Icons as Explorer draws them, or recoloured to white-on-black. Recolouring happens in memory,
/// so a newly installed app gets the same look without anything on disk being changed.
/// A hand-made glyphs\&lt;name&gt;.png beside the app overrides the automatic one.
/// </summary>
internal static class Icons
{
    private static readonly Dictionary<(string, bool, int, Color), ImageSource> Cache = new();
    // The costly part, reading and tracing an icon, happens once; a new theme only recolours it.
    private static readonly Dictionary<(string, bool), (byte[] Pixels, int Size)> Sources = new();

    public static void Forget()
    {
        lock (Cache) { Cache.Clear(); Sources.Clear(); }
    }

    public static readonly double Scale = GetDpiForSystem() / 96.0;

    /// <summary>An icon exactly <paramref name="want"/> pixels wide, so nothing is stretched on screen.
    /// Safe to call from a background thread; <paramref name="keep"/> off does not hold the large original.</summary>
    public static ImageSource Get(string path, bool mono, int want, bool keep = true)
    {
        var ink = mono ? Look.InkColor : default;
        var key = (path, mono, want, ink);
        (byte[] Pixels, int Size) source;
        lock (Cache)
        {
            if (Cache.TryGetValue(key, out var hit)) return hit;
            Sources.TryGetValue((path, mono), out source);
        }

        var custom = Path.Combine(Paths.Data, "glyphs", Board.Stem(path) + ".png");
        ImageSource result;
        if (mono && File.Exists(custom)) result = new BitmapImage(new Uri(custom));
        else
        {
            if (source.Pixels is null)
            {
                // Work large and shrink at the end: that is what gives smooth edges after recolouring.
                try
                {
                    var (pixels, size) = ReadLargest(path);
                    source = mono ? Fit(Mono(pixels, size, Colors.White), size) : (pixels, size);
                }
                catch (Exception e)
                {
                    Log.Write($"icon: {Board.Stem(path)}: {e.GetType().Name} {e.HResult:X8}");
                    return Unknown(want, mono ? Look.InkColor : Colors.Gray); // not cached: the app may come back
                }
                if (keep) lock (Cache) Sources[(path, mono)] = source;
            }
            var small = Resample(source.Pixels, source.Size, want);
            if (mono)
                for (var i = 0; i < small.Length; i += 4)
                    (small[i], small[i + 1], small[i + 2]) = ((byte)(ink.B * small[i + 3] / 255), (byte)(ink.G * small[i + 3] / 255), (byte)(ink.R * small[i + 3] / 255));
            result = BitmapSource.Create(want, want, 96 * Scale, 96 * Scale, PixelFormats.Pbgra32, null, small, want * 4);
        }
        result.Freeze();
        lock (Cache)
        {
            if (Cache.Count >= 600) Cache.Clear(); // every colour tried adds a set: not for ever
            return Cache[key] = result;
        }
    }

    // A plain ring, for an app whose icon cannot be read.
    private static ImageSource Unknown(int want, Color ink)
    {
        var pixels = new byte[want * want * 4];
        for (var y = 0; y < want; y++)
        for (var x = 0; x < want; x++)
        {
            var r = Math.Sqrt(Sq(x + 0.5 - want / 2.0) + Sq(y + 0.5 - want / 2.0)) / want;
            if (r is < 0.30 or > 0.38) continue;
            var p = (y * want + x) * 4;
            (pixels[p], pixels[p + 1], pixels[p + 2], pixels[p + 3]) = (ink.B, ink.G, ink.R, 255);
        }
        var ring = BitmapSource.Create(want, want, 96 * Scale, 96 * Scale, PixelFormats.Pbgra32, null, pixels, want * 4);
        ring.Freeze();
        return ring;
    }

    // Once the plate is gone a symbol can be left tiny in the middle; crop to it so icons match in size.
    internal static (byte[] Pixels, int Size) Fit(byte[] src, int size)
    {
        int minX = size, maxX = -1, minY = size, maxY = -1;
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
        {
            if (src[(y * size + x) * 4 + 3] < 48) continue;
            minX = Math.Min(minX, x); maxX = Math.Max(maxX, x); minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
        }
        var longest = Math.Max(maxX - minX, maxY - minY) + 1;
        if (maxX < 0 || longest >= size * 0.78 || longest < 8) return (src, size);
        var side = (int)Math.Round(longest / 0.84);
        var (left, top) = ((minX + maxX + 1 - side) / 2, (minY + maxY + 1 - side) / 2);
        var result = new byte[side * side * 4];
        for (var y = 0; y < side; y++)
        {
            var from = y + top;
            if (from < 0 || from >= size) continue;
            var x0 = Math.Max(0, -left);
            var count = Math.Min(side, size - left) - x0;
            if (count > 0) Buffer.BlockCopy(src, (from * size + left + x0) * 4, result, (y * side + x0) * 4, count * 4);
        }
        return (result, side);
    }

    // An icon with no large version comes back small in the middle of a big canvas; ask lower then.
    private static (byte[], int) ReadLargest(string path)
    {
        foreach (var want in new[] { 256, 96 })
        {
            var (pixels, size) = Read(path, want);
            // Measure what is drawn, skipping the outer edge: the shell may draw a faint frame there.
            var edge = size / 32;
            int minX = size, maxX = 0, minY = size, maxY = 0;
            for (var y = edge; y < size - edge; y++)
            for (var x = edge; x < size - edge; x++)
            {
                if (pixels[(y * size + x) * 4 + 3] < 64) continue;
                minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
            }
            if (Math.Max(maxX - minX, maxY - minY) > size * 0.55) return (pixels, size);
        }
        return Read(path, 48);
    }

    // Straight BGRA in, premultiplied BGRA out. Each output pixel averages the area it covers,
    // one direction at a time.
    private static byte[] Resample(byte[] src, int from, int to)
    {
        var scale = (double)from / to;
        var spans = new (int Start, float[] Weights)[to];
        for (var i = 0; i < to; i++)
        {
            double low = i * scale, high = (i + 1) * scale;
            var start = (int)low;
            var weights = new float[Math.Min(from, (int)Math.Ceiling(high)) - start];
            for (var k = 0; k < weights.Length; k++) weights[k] = (float)((Math.Min(high, start + k + 1) - Math.Max(low, start + k)) / scale);
            spans[i] = (start, weights);
        }

        var rows = new float[from * to * 4];
        for (var y = 0; y < from; y++)
        for (var x = 0; x < to; x++)
        {
            var (start, weights) = spans[x];
            int target = (y * to + x) * 4;
            for (var k = 0; k < weights.Length; k++)
            {
                var p = (y * from + start + k) * 4;
                var alpha = src[p + 3] * weights[k];
                rows[target] += src[p] * alpha / 255f;
                rows[target + 1] += src[p + 1] * alpha / 255f;
                rows[target + 2] += src[p + 2] * alpha / 255f;
                rows[target + 3] += alpha;
            }
        }

        var result = new byte[to * to * 4];
        for (var y = 0; y < to; y++)
        {
            var (start, weights) = spans[y];
            for (var x = 0; x < to; x++)
            for (var c = 0; c < 4; c++)
            {
                var sum = 0f;
                for (var k = 0; k < weights.Length; k++) sum += rows[((start + k) * to + x) * 4 + c] * weights[k];
                result[(y * to + x) * 4 + c] = (byte)Math.Clamp(sum + 0.5f, 0, 255);
            }
        }
        return result;
    }

    // Straight (not premultiplied) BGRA, square.
    private static (byte[], int) Read(string path, int want)
    {
        var id = typeof(IShellItemImageFactory).GUID;
        SHCreateItemFromParsingName(path, IntPtr.Zero, ref id, out var factory);
        factory.GetImage(new SIZE { cx = want, cy = want }, 0x4 /* icon only */, out var handle);
        try
        {
            GetObject(handle, Marshal.SizeOf<BITMAP>(), out var info);
            var header = new BITMAPINFOHEADER { biSize = 40, biWidth = info.bmWidth, biHeight = -info.bmHeight, biPlanes = 1, biBitCount = 32 };
            var pixels = new byte[info.bmWidth * info.bmHeight * 4];
            var screen = GetDC(IntPtr.Zero);
            GetDIBits(screen, handle, 0, (uint)info.bmHeight, pixels, ref header, 0);
            ReleaseDC(IntPtr.Zero, screen);

            bool anyAlpha = false, straight = false;
            for (var i = 0; i < pixels.Length; i += 4)
            {
                var a = pixels[i + 3];
                anyAlpha |= a != 0;
                straight |= pixels[i] > a || pixels[i + 1] > a || pixels[i + 2] > a;
            }
            for (var i = 0; i < pixels.Length; i += 4)
            {
                if (!anyAlpha) pixels[i + 3] = 255;
                else if (!straight && pixels[i + 3] > 0)
                    for (var c = 0; c < 3; c++) pixels[i + c] = (byte)Math.Min(255, pixels[i + c] * 255 / pixels[i + 3]);
            }
            return (pixels, info.bmWidth);
        }
        finally
        {
            DeleteObject(handle);
        }
    }

    /// <summary>
    /// Glyph in the theme colour, transparent elsewhere (the tile supplies the background). Two cases:
    /// a plate icon (one dominant background colour) keeps only what stands out from the plate;
    /// any other icon keeps its shape, dropping dark areas and cutting a seam between colours.
    /// </summary>
    internal static byte[] Mono(byte[] src, int size, Color ink)
    {
        var n = size * size;
        var bins = new int[4096];
        int opaque = 0, minX = size, minY = size, maxX = 0, maxY = 0;
        for (var p = 0; p < n; p++)
        {
            if (src[p * 4 + 3] < 128) continue;
            opaque++;
            int x = p % size, y = p / size;
            minX = Math.Min(minX, x); maxX = Math.Max(maxX, x); minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
        }
        if (opaque == 0) return src;

        // Sample just inside the outline, scanning from all four sides.
        var ring = new List<int>();
        var inset = Math.Max(2, size / 24);
        for (var i = 0; i < size; i++)
            foreach (var (start, step) in new[] { (i * size, 1), (i * size + size - 1, -1), (i, size), (size * (size - 1) + i, -size) })
                for (var k = 0; k + inset < size; k++)
                {
                    if (src[(start + step * k) * 4 + 3] < 128) continue;
                    var q = start + step * (k + inset);
                    if (src[q * 4 + 3] >= 128) ring.Add(q);
                    break;
                }
        foreach (var q in ring) bins[(src[q * 4 + 2] >> 4 << 8) | (src[q * 4 + 1] >> 4 << 4) | (src[q * 4] >> 4)] += 1;
        var top = Array.IndexOf(bins, bins.Max());
        double br = (top >> 8) * 16 + 8, bg = (top >> 4 & 15) * 16 + 8, bb = (top & 15) * 16 + 8;
        double Far(int p) => Math.Sqrt(Sq(src[p * 4 + 2] - br) + Sq(src[p * 4 + 1] - bg) + Sq(src[p * 4] - bb));
        double Lum(int p) => 0.2126 * src[p * 4 + 2] + 0.7152 * src[p * 4 + 1] + 0.0722 * src[p * 4];
        int Spread(int p) => Math.Max(src[p * 4], Math.Max(src[p * 4 + 1], src[p * 4 + 2])) - Math.Min(src[p * 4], Math.Min(src[p * 4 + 1], src[p * 4 + 2]));

        int dark = 0, white = 0, coloured = 0;
        for (var p = 0; p < n; p++)
        {
            if (src[p * 4 + 3] < 128) continue;
            if (Lum(p) < 45) dark++;
            if (Lum(p) > 215 && Spread(p) < 50) white++;
            if (Spread(p) > 90) coloured++;
        }

        // A plate is a round or square tile. Documents and folders are wider or taller than that, and
        // gears and the like have notches; for all of those the outline is what identifies them.
        double width = maxX - minX + 1, height = maxY - minY + 1;
        var plateLum = 0.2126 * br + 0.7152 * bg + 0.0722 * bb;
        var plate = opaque / (width * height) > 0.6 && width / height is > 0.9 and < 1.1 &&
                    ring.Count > 0 && ring.Count(q => Far(q) < 90) > ring.Count * 0.75 && plateLum > 60 // black plates: the shape path drops dark pixels
                    && opaque > OutlineArea(src, size) * 0.94;
        // A light symbol inside a coloured shape is cut out of it, so it stays readable.
        var cutWhite = dark < opaque * 0.05 && coloured > opaque * 0.4 && white > opaque * 0.02 && white < opaque * 0.35;

        var mask = new double[n];
        if (plate)
        {
            // Prefer the light symbol on the plate; fall back to the dark one (white plates).
            double light = 0;
            for (var p = 0; p < n; p++)
            {
                mask[p] = src[p * 4 + 3] / 255.0 * Ramp(Far(p), 90, 160) * Ramp(Lum(p) - plateLum, 8, 40);
                light += mask[p];
            }
            if (light < opaque * 0.04)
                for (var p = 0; p < n; p++) mask[p] = src[p * 4 + 3] / 255.0 * Ramp(Far(p), 60, 130);
            // Nothing stood out: better a solid shape than an empty tile.
            if (mask.Sum() < opaque * 0.04)
                for (var p = 0; p < n; p++) mask[p] = src[p * 4 + 3] / 255.0;
        }
        else
        {
            for (var p = 0; p < n; p++)
            {
                var a = src[p * 4 + 3] / 255.0;
                if (a == 0) continue;
                var colourful = Math.Max(src[p * 4], Math.Max(src[p * 4 + 1], src[p * 4 + 2])) / 255.0;
                mask[p] = a * Math.Max(Ramp(Lum(p), 30, 75), Ramp(colourful, 0.45, 0.75));
                if (cutWhite) mask[p] *= 1 - Ramp(Lum(p), 190, 235) * (1 - Ramp(Spread(p), 40, 90));
                else mask[p] *= 1 - 0.85 * Seam(src, size, p);
            }
        }

        var result = new byte[n * 4];
        for (var p = 0; p < n; p++)
        {
            (result[p * 4], result[p * 4 + 1], result[p * 4 + 2]) = (ink.B, ink.G, ink.R);
            result[p * 4 + 3] = (byte)Math.Round(mask[p] * 255);
        }
        return result;
    }

    // The area a rubber band stretched around the drawing would enclose.
    private static double OutlineArea(byte[] src, int size)
    {
        var points = new List<(int X, int Y)>();
        for (var y = 0; y < size; y++)
        {
            int left = -1, right = -1;
            for (var x = 0; x < size; x++)
                if (src[(y * size + x) * 4 + 3] >= 128) { if (left < 0) left = x; right = x; }
            if (left < 0) continue;
            points.Add((left, y)); points.Add((left, y + 1)); points.Add((right + 1, y)); points.Add((right + 1, y + 1));
        }
        if (points.Count < 3) return 0;
        points.Sort();
        static long Turn((int X, int Y) o, (int X, int Y) a, (int X, int Y) b) => (long)(a.X - o.X) * (b.Y - o.Y) - (long)(a.Y - o.Y) * (b.X - o.X);
        var hull = new List<(int X, int Y)>();
        foreach (var pass in new[] { points, Enumerable.Reverse(points).ToList() })
        {
            var start = hull.Count;
            foreach (var p in pass)
            {
                while (hull.Count >= start + 2 && Turn(hull[^2], hull[^1], p) <= 0) hull.RemoveAt(hull.Count - 1);
                hull.Add(p);
            }
            hull.RemoveAt(hull.Count - 1);
        }
        long twice = 0;
        for (var i = 0; i < hull.Count; i++)
        {
            var (a, b) = (hull[i], hull[(i + 1) % hull.Count]);
            twice += (long)a.X * b.Y - (long)b.X * a.Y;
        }
        return Math.Abs(twice) / 2.0;
    }

    // 1 where two clearly different colours meet, so neighbouring shapes stay readable.
    private static double Seam(byte[] src, int size, int p)
    {
        int x = p % size, y = p / size, r = Math.Max(1, size / 64);
        double worst = 0;
        foreach (var (dx, dy) in new[] { (r, 0), (-r, 0), (0, r), (0, -r) })
        {
            int nx = x + dx, ny = y + dy;
            if (nx < 0 || ny < 0 || nx >= size || ny >= size) continue;
            var q = ny * size + nx;
            if (src[q * 4 + 3] < 128) continue;
            worst = Math.Max(worst, Math.Sqrt(Sq(src[p * 4] - src[q * 4]) + Sq(src[p * 4 + 1] - src[q * 4 + 1]) + Sq(src[p * 4 + 2] - src[q * 4 + 2])));
        }
        return Ramp(worst, 50, 100);
    }

    private static double Sq(double v) => v * v;
    private static double Ramp(double v, double from, double to) => Math.Clamp((v - from) / (to - from), 0, 1);

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory { void GetImage(SIZE size, int flags, out IntPtr bitmap); }

    [StructLayout(LayoutKind.Sequential)] private struct SIZE { public int cx, cy; }
    [StructLayout(LayoutKind.Sequential)] private struct BITMAP { public int bmType, bmWidth, bmHeight, bmWidthBytes; public ushort bmPlanes, bmBitsPixel; public IntPtr bmBits; }
    [StructLayout(LayoutKind.Sequential)] private struct BITMAPINFOHEADER { public int biSize, biWidth, biHeight; public ushort biPlanes, biBitCount; public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(string path, IntPtr context, ref Guid id, out IShellItemImageFactory item);
    [DllImport("user32.dll")] private static extern uint GetDpiForSystem();
    [DllImport("gdi32.dll")] private static extern int GetObject(IntPtr h, int size, out BITMAP info);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(IntPtr dc, IntPtr bitmap, uint start, uint lines, byte[] bits, ref BITMAPINFOHEADER header, uint usage);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr h, IntPtr dc);
}
