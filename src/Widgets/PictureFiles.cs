using System.Diagnostics;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DeskShelf;

internal sealed record PhotoScan(string? Problem, IReadOnlyList<string> Pictures, int Online);

/// <summary>Finds and reads pictures, small and away from the screen's thread. Only ever reads.</summary>
internal static class PictureFiles
{
    private static readonly HashSet<string> Kinds = new(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".tif", ".tiff", ".heic", ".webp" };

    public static bool Is(string path) => Kinds.Contains(Path.GetExtension(path));

    // Offline, and the two marks OneDrive puts on a file that is not on this computer: reading it would fetch it.
    public static bool Online(FileAttributes attributes) => (attributes & (FileAttributes)(0x1000 | 0x40000 | 0x400000)) != 0;

    public static Func<string, PhotoScan> Scan = ScanReal;

    private static PhotoScan ScanReal(string folder)
    {
        const int most = 20_000;
        var found = new List<string>();
        var (online, seen) = (0, 0);
        var clock = Stopwatch.StartNew();
        var waiting = new Queue<(DirectoryInfo Folder, int Depth)>();
        PhotoScan Failed(string why) => new(why, Array.Empty<string>(), 0);
        try
        {
            var top = new DirectoryInfo(folder);
            if (!top.Exists) return Failed("Folder not found");
            waiting.Enqueue((top, 0));
        }
        catch (Exception e) when (e is IOException or ArgumentException or System.Security.SecurityException) { return Failed("Can't read folder"); }

        var how = new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System };
        while (waiting.Count > 0 && found.Count < most && seen < 200_000 && clock.Elapsed.TotalSeconds < 10)
        {
            var (here, depth) = waiting.Dequeue();
            try
            {
                foreach (var entry in here.EnumerateFileSystemInfos("*", how))
                {
                    if (++seen >= 200_000 || found.Count >= most) break;
                    if (entry is DirectoryInfo inner)
                    {
                        // A link can point back at its own parent.
                        if (depth < 4 && ((inner.Attributes & FileAttributes.ReparsePoint) == 0 || inner.LinkTarget is null)) waiting.Enqueue((inner, depth + 1));
                    }
                    else if (!Is(entry.Name)) continue;
                    else if (Online(entry.Attributes)) online++;
                    else found.Add(entry.FullName);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                if (depth == 0) return Failed("Can't read folder");
            }
        }
        return new PhotoScan(null, found, online);
    }

    /// <summary>The picture, just big enough to cover the size asked for. Null when it cannot or should not be read.</summary>
    public static BitmapSource? Load(string path, int width, int height)
    {
        try
        {
            if (Online(File.GetAttributes(path))) return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length is 0 or > 200_000_000) return null;
            var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None).Frames[0];
            var (w, h) = ((double)frame.PixelWidth, (double)frame.PixelHeight);
            // A sliver or a wall of pixels would take gigabytes however small it is shown.
            if (w < 1 || h < 1 || w * h > 500_000_000 || Math.Max(w, h) / Math.Min(w, h) > 40) return null;
            var turn = Turn(frame);
            if (turn is 90 or 270) (width, height) = (height, width);
            var scale = Math.Min(Math.Min(1, Math.Max(width / w, height / h)), Math.Sqrt(4_000_000 / (w * h)));
            stream.Position = 0;
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            image.DecodePixelWidth = Math.Max(1, (int)Math.Ceiling(w * scale));
            image.StreamSource = stream;
            image.EndInit();
            BitmapSource result = turn == 0 ? image : new CachedBitmap(new TransformedBitmap(image, new RotateTransform(turn)), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            result.Freeze();
            return result;
        }
        catch (Exception e)
        {
            // Not the picture's name: the log holds nothing personal.
            Log.Write($"picture: {e.GetType().Name} {e.HResult:X8}");
            return null;
        }
    }

    // Phones store a picture sideways and say which way up it goes.
    private static int Turn(BitmapFrame frame)
    {
        const string tag = "/app1/ifd/{ushort=274}";
        try
        {
            return frame.Metadata is BitmapMetadata data && data.ContainsQuery(tag) && data.GetQuery(tag) is ushort way
                ? way switch { 3 => 180, 6 => 90, 8 => 270, _ => 0 } : 0;
        }
        catch (Exception e) when (e is NotSupportedException or ArgumentException or System.Runtime.InteropServices.COMException) { return 0; }
    }

    private static readonly SemaphoreSlim Turns = new(2);
    private static readonly Dictionary<(string, long, long), BitmapSource?> Small = new();

    /// <summary>A small picture for a file on a widget. Only for files on this computer's own disks.</summary>
    public static async Task<BitmapSource?> Thumb(string path, Func<bool> wanted)
    {
        if (!Is(path) || path.StartsWith(@"\\", StringComparison.Ordinal)) return null;
        await Turns.WaitAsync();
        try
        {
            return !wanted() ? null : await Task.Run(() =>
            {
                try
                {
                    var file = new FileInfo(path);
                    if (new DriveInfo(path[..1]).DriveType == DriveType.Network || !file.Exists || Online(file.Attributes)) return null;
                    var key = (path, file.LastWriteTimeUtc.Ticks, file.Length);
                    lock (Small) if (Small.TryGetValue(key, out var had)) return had;
                    var made = Load(path, 72, 72);
                    if (made is not null)
                        lock (Small)
                        {
                            if (Small.Count >= 600) Small.Clear();
                            Small[key] = made;
                        }
                    return made;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
            });
        }
        finally { Turns.Release(); }
    }
}
