using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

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
    public static PinTarget App(string path) => new("a" + Match.Hash(path.ToLowerInvariant()), Board.Stem(path) + " (DeskShelf)", new List<string> { path }, $"--open \"{path}\"");
}

internal static class Pins
{
    private static string Exe => Environment.ProcessPath!;

    // Windows only treats a shortcut as a pinnable app once it is in the Start menu.
    public static string StartFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "DeskShelf");

    // So the person can find DeskShelf again: opening it from Start goes into edit mode.
    public static void AddHome()
    {
        Directory.CreateDirectory(StartFolder);
        WriteLink(Path.Combine(StartFolder, "DeskShelf.lnk"), Exe, "", null, "DeskShelf.Home");
    }

    public static string AumId(string key) => "DeskShelf.Group." + key;

    public static string Make(PinTarget pin, bool mono, string folder, string linkFolder)
    {
        Directory.CreateDirectory(folder);
        Directory.CreateDirectory(linkFolder);
        var apps = pin.Apps.Where(Board.Exists).ToList();
        var name = string.Concat(pin.Name.Split(Path.GetInvalidFileNameChars()));

        var icon = IconFor(pin.Key, apps, mono, folder);
        WriteIcon(icon, apps, mono);
        // One entry for each pin: two groups may share a name, and a renamed group leaves its old one behind.
        var mine = Directory.GetFiles(linkFolder, "*.lnk").Where(f => RunningIcons.LinkId(f) == AumId(pin.Key)).ToList();
        var link = Path.Combine(linkFolder, name + ".lnk");
        for (var n = 2; File.Exists(link) && !mine.Contains(link, StringComparer.OrdinalIgnoreCase); n++) link = Path.Combine(linkFolder, $"{name} {n}.lnk");
        foreach (var old in mine.Where(f => !f.Equals(link, StringComparison.OrdinalIgnoreCase))) File.Delete(old);
        WriteLink(link, Exe, pin.Arguments, icon, AumId(pin.Key));
        return link;
    }

    // A new file name each time the contents or colours change, so Windows does not show a cached icon.
    public static string IconFor(string key, List<string> apps, bool mono, string folder) =>
        Path.Combine(folder, $"{key}-{Match.Hash("v2" + string.Join("|", apps) + Look.Theme.Tile + Look.Theme.Ink + mono)}.ico");

    public static string Arguments(string file)
    {
        var link = (IShellLinkW)new ShellLink();
        ((IPersistFile)link).Load(file, 0);
        var arguments = new System.Text.StringBuilder(1024);
        link.GetArguments(arguments, arguments.Capacity);
        return arguments.ToString();
    }

    public static (string Target, string Icon) ReadLink(string file)
    {
        var link = (IShellLinkW)new ShellLink();
        ((IPersistFile)link).Load(file, 0);
        var target = new System.Text.StringBuilder(520);
        link.GetPath(target, target.Capacity, IntPtr.Zero, 4);
        var icon = new System.Text.StringBuilder(520);
        link.GetIconLocation(icon, icon.Capacity, out _);
        return (target.ToString(), icon.ToString());
    }

    // Everything else in the shortcut, its app identity included, is kept.
    public static void SetIcon(string file, string icon)
    {
        var link = (IShellLinkW)new ShellLink();
        ((IPersistFile)link).Load(file, 2);
        link.SetIconLocation(icon, 0);
        ((IPersistFile)link).Save(file, true);
    }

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
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "DeskShelf.lnk");

    public static bool StartsWithWindows => File.Exists(StartupLink);

    public static void SetStartup(bool on)
    {
        if (on) WriteLink(StartupLink, Exe, "", null, "DeskShelf.Home");
        else File.Delete(StartupLink);
    }

    internal static void WriteLink(string file, string target, string arguments, string? icon, string appId)
    {
        var link = (IShellLinkW)new ShellLink();
        link.SetPath(target);
        link.SetArguments(arguments);
        link.SetWorkingDirectory(Path.GetDirectoryName(target)!);
        if (icon is not null) link.SetIconLocation(icon, 0);

        // Without its own identity every pinned group would collapse into one taskbar button.
        var store = (IPropertyStore)link;
        var key = new PropertyKey { Format = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), Id = 5 };
        var value = new PropVariant { Type = 31, Pointer = Marshal.StringToCoTaskMemUni(appId) };
        store.SetValue(ref key, ref value);
        store.Commit();
        Marshal.FreeCoTaskMem(value.Pointer);
        ((IPersistFile)link).Save(file, true);
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")] private class ShellLink { }

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder file, int max, IntPtr data, int flags); void GetIDList(); void SetIDList(); void GetDescription(); void SetDescription(); void GetWorkingDirectory();
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string directory);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder arguments, int max);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string arguments);
        void GetHotkey(); void SetHotkey(); void GetShowCmd(); void SetShowCmd(); void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder path, int max, out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
        void SetRelativePath(); void Resolve();
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string path);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        void GetCount(); void GetAt(); void GetValue();
        void SetValue(ref PropertyKey key, ref PropVariant value);
        void Commit();
    }

    [StructLayout(LayoutKind.Sequential)] private struct PropertyKey { public Guid Format; public int Id; }
    [StructLayout(LayoutKind.Sequential)] private struct PropVariant { public ushort Type, R1, R2, R3; public IntPtr Pointer, Extra; }
}
