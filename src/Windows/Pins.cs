using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using static DeskShelf.Native;

namespace DeskShelf;

/// <summary>
/// A group on the taskbar is an ordinary shortcut to this app with its own icon and identity.
/// Windows only lets the person pin it, so we make the shortcut and they choose "Pin to taskbar".
/// </summary>
public sealed record PinTarget(string Key, string Name, List<string> Apps, string Arguments)
{
    public static PinTarget Group(Tile t) => new(t.Id,
        t.Name.Length == 0 ? "Apps group" : t.Name.EndsWith("group", StringComparison.OrdinalIgnoreCase) ? t.Name : t.Name + " group",
        t.Apps, $"--group {t.Id}");
    public static PinTarget App(string path) => new("a" + Match.Hash(path.ToLowerInvariant()),
        (Board.Stem(path) is { Length: > 0 } stem ? stem : path) + " (DeskSpace)", new List<string> { path }, "--open " + Pins.Quote(path));
}

internal static class Pins
{
    private static string Exe => Environment.ProcessPath!;

    // The identities our shortcuts carry; by them DeskSpace knows which ones it made (including legacy DeskShelf pins).
    public const string HomeId = "DeskSpace.Home", GroupIdPrefix = "DeskSpace.Group.";
    public const string LegacyHomeId = "DeskShelf.Home", LegacyGroupIdPrefix = "DeskShelf.Group.";

    // Quoted the way Windows splits a command line: backslashes before the closing quote are doubled.
    internal static string Quote(string path) => "\"" + path + new string('\\', path.Length - path.TrimEnd('\\').Length) + "\"";

    internal static string Unquote(string argument)
    {
        var inner = argument.Trim('"');
        return inner[..^((inner.Length - inner.TrimEnd('\\').Length) / 2)];
    }

    // Takes a pinned button off the taskbar (and Start) the way an uninstaller is meant to. Deleting the
    // shortcut file alone leaves the button behind. Call it while the file still exists.
    public static void Unpin(string link)
    {
        try
        {
            var iid = new Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"); // IShellItem
            SHCreateItemFromParsingName(Path.GetFullPath(link), IntPtr.Zero, ref iid, out var item);
            try
            {
                var list = (IStartMenuPinnedList)new StartMenuPin();
                list.RemoveFromList(item);
                Marshal.ReleaseComObject(list);
            }
            finally { Marshal.Release(item); }
        }
        catch (Exception e) { Log.Write($"unpin failed: {e.GetType().Name} {e.HResult:X8}"); }
    }

    /// <summary>Unpins and deletes, and tells Windows the file has gone.</summary>
    public static void Remove(string link)
    {
        Unpin(link);
        try { File.Delete(link); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Write($"remove shortcut: {e.GetType().Name}"); }
        SHChangeNotify(0x4 /* deleted */, 0x5 /* a path */, link, IntPtr.Zero);
    }

    [ComImport, Guid("a2a9545d-a0c2-42b4-9708-a0b2badd77c8")] private class StartMenuPin { }

    [ComImport, Guid("4CD19ADA-25A5-4A32-B3B7-347BEE5BE36B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IStartMenuPinnedList { [PreserveSig] int RemoveFromList(IntPtr item); }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(string path, IntPtr context, ref Guid iid, out IntPtr item);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(int what, int flags, string path, IntPtr other);

    // Windows only treats a shortcut as a pinnable app once it is in the Start menu.
    public static string StartFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "DeskSpace");

    public static string LegacyStartFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "DeskShelf");

    // So the person can find DeskSpace again: opening it from Start goes into edit mode.
    public static void AddHome()
    {
        if (!Installer.IsThisTheCopyToKeep) return;
        Directory.CreateDirectory(StartFolder);
        // A copy that was never installed must not ask to be, each time it is opened from Start.
        WriteLink(Path.Combine(StartFolder, "DeskSpace.lnk"), Exe, Installer.IsInstalledCopy ? "" : "--portable", null, HomeId);
    }

    public static string AumId(string key) => GroupIdPrefix + key;

    public static string Make(PinTarget pin, bool mono, string folder, string linkFolder)
    {
        Directory.CreateDirectory(folder);
        Directory.CreateDirectory(linkFolder);
        var apps = pin.Apps.Where(Board.Exists).ToList();
        var name = string.Concat(pin.Name.Split(Path.GetInvalidFileNameChars()));

        var icon = IconFor(pin.Key, apps, mono, folder);
        WriteIcon(icon, apps, mono);
        // One entry for each pin: two groups may share a name, and a renamed group leaves its old one behind.
        var mine = Directory.GetFiles(linkFolder, "*.lnk").Where(f => LinkAppId(f) == AumId(pin.Key)).ToList();
        var link = Path.Combine(linkFolder, name + ".lnk");
        for (var n = 2; File.Exists(link) && !mine.Contains(link, StringComparer.OrdinalIgnoreCase); n++) link = Path.Combine(linkFolder, $"{name} {n}.lnk");
        foreach (var old in mine.Where(f => !f.Equals(link, StringComparison.OrdinalIgnoreCase))) File.Delete(old);
        WriteLink(link, Exe, pin.Arguments, icon, AumId(pin.Key));
        return link;
    }

    // A new file name each time the contents or colours change, so Windows does not show a cached icon.
    public static string IconFor(string key, List<string> apps, bool mono, string folder) =>
        Path.Combine(folder, $"{key}-{Match.Hash("v2" + string.Join("|", apps) + Look.Theme.Tile + Look.Theme.Ink + mono)}.ico");

    public static void WriteIcon(string file, List<string> apps, bool mono)
    {
        var sizes = new[] { 32, 48, 64, 128, 256 };
        var images = sizes.Select(size =>
        {
            var visual = new DrawingVisual();
            RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
            using (var dc = visual.RenderOpen())
            {
                dc.DrawRoundedRectangle(Look.Surface, null, new Rect(0, 0, size, size), size * 0.22, size * 0.22);
                if (apps.Count == 1) dc.DrawImage(Icons.Get(apps[0], mono, size), new Rect(size * 0.16, size * 0.16, size * 0.68, size * 0.68));
                else
                    for (var i = 0; i < Math.Min(4, apps.Count); i++)
                        dc.DrawImage(Icons.Get(apps[i], mono, size / 2), new Rect(size * (0.13 + 0.40 * (i % 2)), size * (apps.Count == 2 ? 0.33 : 0.13 + 0.40 * (i / 2)), size * 0.34, size * 0.34));
            }
            var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = new MemoryStream();
            encoder.Save(stream);
            return stream.ToArray();
        }).ToList();

        using var writer = new BinaryWriter(File.Create(file));
        writer.Write((short)0); writer.Write((short)1); writer.Write((short)sizes.Length);
        var offset = 6 + 16 * sizes.Length;
        for (var i = 0; i < sizes.Length; i++)
        {
            writer.Write((byte)(sizes[i] % 256)); writer.Write((byte)(sizes[i] % 256)); writer.Write((byte)0); writer.Write((byte)0);
            writer.Write((short)1); writer.Write((short)32);
            writer.Write(images[i].Length); writer.Write(offset);
            offset += images[i].Length;
        }
        foreach (var image in images) writer.Write(image);
    }

    private static string StartupLink =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "DeskSpace.lnk");

    internal static string LegacyStartupLink =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "DeskShelf.lnk");

    /// <summary>Start with Windows. Once DeskSpace is installed, only the installed copy may claim this.</summary>
    public static void SetStartup(bool on)
    {
        if (!on)
        {
            if (File.Exists(StartupLink)) File.Delete(StartupLink);
            if (File.Exists(LegacyStartupLink)) File.Delete(LegacyStartupLink);
        }
        else if (Installer.IsThisTheCopyToKeep) WriteStartup(Exe);
    }

    public static void WriteStartup(string program)
    {
        if (File.Exists(LegacyStartupLink))
        {
            try { File.Delete(LegacyStartupLink); } catch { }
        }
        WriteLink(StartupLink, program, "--startup", null, HomeId);
    }

    /// <summary>The program this account starts with, wherever an earlier version was run from.</summary>
    public static string? StartupTarget() =>
        File.Exists(StartupLink) ? ReadLink(StartupLink).Target
        : File.Exists(LegacyStartupLink) ? ReadLink(LegacyStartupLink).Target
        : null;
}
