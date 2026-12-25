using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using static DeskShelf.Native;

namespace DeskShelf;

/// <summary>What has been changed in Windows to match the theme, and what it was before.</summary>
public sealed class MatchState
{
    public bool Wallpaper { get; set; } = true;
    public bool HideIcons { get; set; } = true;
    public bool Colors { get; set; } = true;
    public bool TaskbarIcons { get; set; } = true;
    public bool TaskbarColor { get; set; } = true;
    public Dictionary<string, string> OldAccent { get; set; } = new();
    public bool Startup { get; set; } = true;
    public bool Applied { get; set; }
    public bool Resume { get; set; } // taken off by an uninstall, to be put back by the next install
    public bool Offered { get; set; } // the themes sheet has been shown once

    public string OldWallpaper { get; set; } = "";
    public Dictionary<string, int> OldColors { get; set; } = new();
    public bool IconsHidden { get; set; }
}

/// <summary>Which of the matching switches are on, taken at one moment.</summary>
internal sealed record Choices(bool Wallpaper, bool HideIcons, bool Colors, bool TaskbarIcons, bool TaskbarColor, bool Startup)
{
    public static Choices Of(MatchState m) => new(m.Wallpaper, m.HideIcons, m.Colors, m.TaskbarIcons, m.TaskbarColor, m.Startup);
}

/// <summary>
/// Ordinary user settings only: wallpaper, desktop icon visibility, light or dark mode, the icons of
/// taskbar shortcuts. Each is recorded first so "Restore" puts it back.
/// </summary>
internal static class Match
{
    private const string Personalize = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private static readonly string[] ColorValues = { "AppsUseLightTheme", "SystemUsesLightTheme", "EnableTransparency" };

    internal static string TaskbarFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");

    private const string NoPicture = "(none)"; // the desktop was a plain colour

    /// <summary>Notes how Windows looks before anything is changed. Saved to disk ahead of <see cref="Apply"/>,
    /// so a crash in the middle still leaves the way back.</summary>
    public static Choices Remember(Board board, string data)
    {
        var m = board.Match;
        if (m.Wallpaper) Try("remember wallpaper", () => RememberWallpaper(m, data));
        if (m.Colors || m.TaskbarColor) Try("remember colors", () => RememberColors(m));
        if (m.TaskbarColor) Try("remember taskbar color", () => RememberAccent(m));
        if (m.HideIcons) Try("remember desktop icons", () => { if (IconsShown()) m.IconsHidden = true; });
        return Choices.Of(m);
    }

    public static void Apply(Board board, string data, Choices? choices = null)
    {
        var m = board.Match;
        var on = choices ?? Choices.Of(m);
        Try("wallpaper", () => { if (on.Wallpaper) SetWallpaper(board, data); else RestoreWallpaper(m); });
        Try("desktop icons", () => ShowDesktopIcons(m, !on.HideIcons));
        Try("colors", () => { if (on.Colors) SetColors(m, board.Theme.IsLight, on.TaskbarColor); else RestoreColors(m); });
        Try("taskbar", () => { if (on.TaskbarIcons) ThemeTaskbar(board, data); else RestoreTaskbar(data); });
        Try("taskbar color", () => { if (on.TaskbarColor) ColorTaskbar(m, board.Theme); else RestoreAccent(m); });
        Try("start menu", Pins.AddHome);
        Try("own pins", () => { if (on.TaskbarIcons) ThemeOwnPins(board, data, Pins.StartFolder); });
        Try("startup", () => Pins.SetStartup(on.Startup));
        m.Resume = false;
        m.Applied = true;
    }

    public static void Restore(Board board, string data)
    {
        var m = board.Match;
        Try("wallpaper", () => RestoreWallpaper(m));
        Try("desktop icons", () => ShowDesktopIcons(m, true));
        Try("colors", () => RestoreColors(m));
        Try("taskbar", () => RestoreTaskbar(data));
        Try("taskbar color", () => RestoreAccent(m));
        m.Applied = false;
    }

    private static void Try(string what, Action run)
    {
        try { run(); }
        catch (Exception e) { Log.Write($"match {what} failed: {e.GetType().Name} {e.HResult:X8}"); }
    }

    // ---- wallpaper ----

    private static void RememberWallpaper(MatchState m, string data)
    {
        var current = DeskShelf.Wallpaper.Current();
        var ours = current.StartsWith(Path.Combine(data, "wallpapers"), StringComparison.OrdinalIgnoreCase);
        if (m.OldWallpaper.Length > 0 || ours) return;
        if (current.Length == 0) { m.OldWallpaper = NoPicture; return; }
        KeepWallpaper(m, data, current);
    }

    // A copy, because Windows may overwrite the file it was showing. The picture on show can already be
    // that copy (it was put back by an uninstall), and copying a file onto itself fails.
    internal static void KeepWallpaper(MatchState m, string data, string current)
    {
        if (!File.Exists(current)) return;
        Directory.CreateDirectory(data);
        var copy = Path.GetFullPath(Path.Combine(data, "old-wallpaper" + (Path.GetExtension(current) is { Length: > 0 } e ? e : ".jpg")));
        if (!copy.Equals(Path.GetFullPath(current), StringComparison.OrdinalIgnoreCase)) File.Copy(current, copy, true);
        m.OldWallpaper = copy;
    }

    private static void SetWallpaper(Board board, string data)
    {
        var folder = Path.Combine(data, "wallpapers");
        Directory.CreateDirectory(folder);
        RememberWallpaper(board.Match, data);
        var current = DeskShelf.Wallpaper.Current();
        var (w, h) = DeskShelf.Wallpaper.Screen;
        var t = board.Theme;
        var key = Hash($"v2{t.Back1}{t.Back2}{t.Accent}{t.Ink}{t.Pattern}{t.Photo}{w}x{h}");
        var file = Path.Combine(folder, key + ".png");
        if (!File.Exists(file)) DeskShelf.Wallpaper.SavePng(DeskShelf.Wallpaper.Render(t, w, h), file);
        if (!current.Equals(file, StringComparison.OrdinalIgnoreCase)) DeskShelf.Wallpaper.Set(file);
    }

    private static void RestoreWallpaper(MatchState m)
    {
        // If Windows refuses, the record stays so it can be tried again.
        var picture = m.OldWallpaper == NoPicture ? "" : File.Exists(m.OldWallpaper) ? m.OldWallpaper : null;
        if (m.OldWallpaper.Length > 0 && picture is not null && !DeskShelf.Wallpaper.Set(picture))
        {
            Log.Write("match: Windows would not take the old wallpaper back");
            return;
        }
        m.OldWallpaper = "";
    }

    public static string Hash(string text) => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(text)))[..12].ToLowerInvariant();

    // ---- desktop icons: the same switch as right-click, View, Show desktop icons ----

    internal static IntPtr DesktopView()
    {
        var view = IntPtr.Zero;
        EnumWindows((window, _) =>
        {
            var child = FindWindowEx(window, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (child != IntPtr.Zero) view = child;
            return view == IntPtr.Zero;
        }, IntPtr.Zero);
        return view;
    }

    private static bool IconsShown()
    {
        var view = DesktopView();
        var list = view == IntPtr.Zero ? IntPtr.Zero : FindWindowEx(view, IntPtr.Zero, "SysListView32", null);
        return list != IntPtr.Zero && IsWindowVisible(list);
    }

    public static void ShowDesktopIcons(MatchState m, bool show)
    {
        var view = DesktopView();
        if (view == IntPtr.Zero) return;
        var shown = IconsShown();
        // The record only changes if Explorer took the request.
        if (show)
        {
            if (!shown && m.IconsHidden && !ToggleIcons(view)) return;
            m.IconsHidden = false;
        }
        else if (shown && ToggleIcons(view)) m.IconsHidden = true;
    }

    // With a time limit: a hung Explorer must not take DeskShelf with it.
    private static bool ToggleIcons(IntPtr view) => SendMessageTimeout(view, 0x111 /* command */, 0x7402, IntPtr.Zero, 2 /* give up if hung */, 3000, out _) != IntPtr.Zero;

    // ---- light or dark ----

    private static void RememberColors(MatchState m)
    {
        using var key = Registry.CurrentUser.OpenSubKey(Personalize);
        foreach (var name in ColorValues)
            m.OldColors.TryAdd(name, key?.GetValue(name) is int v ? v : 1);
    }

    private static void SetColors(MatchState m, bool light, bool colouredTaskbar)
    {
        RememberColors(m);
        using var key = Registry.CurrentUser.CreateSubKey(Personalize);
        key.SetValue("AppsUseLightTheme", light ? 1 : 0);
        key.SetValue("SystemUsesLightTheme", light && !colouredTaskbar ? 1 : 0);
        key.SetValue("EnableTransparency", 1);
        Announce();
    }

    private static void RestoreColors(MatchState m)
    {
        if (m.OldColors.Count == 0) return;
        using var key = Registry.CurrentUser.CreateSubKey(Personalize);
        foreach (var (name, value) in m.OldColors) key.SetValue(name, value);
        m.OldColors.Clear();
        Announce();
    }

    private static void Announce() => SendMessageTimeout((IntPtr)0xFFFF, 0x1A, IntPtr.Zero, "ImmersiveColorSet", 2, 1000, out _);

    // ---- taskbar colour: Windows' own "accent colour on Start and taskbar" setting ----

    private const string Accent = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent";
    private const string Dwm = @"Software\Microsoft\Windows\DWM";

    private static readonly (string Key, string Name)[] AccentValues =
    {
        (Accent, "AccentPalette"), (Accent, "AccentColorMenu"), (Accent, "StartColorMenu"),
        (Dwm, "AccentColor"), (Dwm, "ColorizationColor"), (Dwm, "ColorizationAfterglow"), (Personalize, "ColorPrevalence")
    };

    private static void RememberAccent(MatchState m)
    {
        if (m.OldAccent.Count > 0) return;
        foreach (var (path, name) in AccentValues)
        {
            using var read = Registry.CurrentUser.OpenSubKey(path);
            m.OldAccent[path + "|" + name] = read?.GetValue(name) switch
            {
                byte[] bytes => "b:" + Convert.ToBase64String(bytes),
                int number => "d:" + number,
                _ => ""
            };
        }
    }

    private static void ColorTaskbar(MatchState m, Theme theme)
    {
        RememberAccent(m);

        var bar = theme.BarColor;
        var ink = DeskShelf.Theme.Parse(theme.Ink);
        // Eight shades. The darker ones paint the taskbar and Start; the lighter ones are what
        // switches and highlights use.
        var shades = new[] { ink, ink, ink, ink, bar, bar, bar, ink };
        var palette = shades.SelectMany(c => new byte[] { c.R, c.G, c.B, 0 }).ToArray();
        var main = bar;
        var abgr = unchecked((int)(0xFF000000u | (uint)main.B << 16 | (uint)main.G << 8 | main.R));
        var argb = unchecked((int)(0xC4000000u | (uint)main.R << 16 | (uint)main.G << 8 | main.B));

        using var accent = Registry.CurrentUser.CreateSubKey(Accent);
        accent.SetValue("AccentPalette", palette, RegistryValueKind.Binary);
        accent.SetValue("AccentColorMenu", abgr, RegistryValueKind.DWord);
        accent.SetValue("StartColorMenu", abgr, RegistryValueKind.DWord);
        using var dwm = Registry.CurrentUser.CreateSubKey(Dwm);
        dwm.SetValue("AccentColor", abgr, RegistryValueKind.DWord);
        dwm.SetValue("ColorizationColor", argb, RegistryValueKind.DWord);
        dwm.SetValue("ColorizationAfterglow", argb, RegistryValueKind.DWord);
        RememberColors(m);
        using var personal = Registry.CurrentUser.CreateSubKey(Personalize);
        personal.SetValue("SystemUsesLightTheme", 0, RegistryValueKind.DWord);
        // Off and on again, or the taskbar can keep the previous colour.
        personal.SetValue("ColorPrevalence", 0, RegistryValueKind.DWord);
        Announce();
        Thread.Sleep(150);
        personal.SetValue("ColorPrevalence", 1, RegistryValueKind.DWord);
        Announce();
    }

    private static void RestoreAccent(MatchState m)
    {
        if (m.OldAccent.Count == 0) return;
        foreach (var (id, value) in m.OldAccent)
        {
            var parts = id.Split('|');
            using var key = Registry.CurrentUser.CreateSubKey(parts[0]);
            if (value.StartsWith("b:")) key.SetValue(parts[1], Convert.FromBase64String(value[2..]), RegistryValueKind.Binary);
            else if (value.StartsWith("d:")) key.SetValue(parts[1], int.Parse(value[2..]), RegistryValueKind.DWord);
            else key.DeleteValue(parts[1], false);
        }
        m.OldAccent.Clear();
        Announce();
    }

    // ---- taskbar pins ----

    internal static void ThemeTaskbar(Board board, string data)
    {
        var backup = Path.Combine(data, "taskbar-original");
        var icons = Path.Combine(data, "taskbar-icons");
        Directory.CreateDirectory(backup);
        Directory.CreateDirectory(icons);
        var t = board.Theme;
        foreach (var link in Directory.EnumerateFiles(TaskbarFolder, "*.lnk"))
        {
            var (target, _, icon) = ReadLink(link);
            // Our own pins are redrawn below. File Explorer's has no file target but takes an icon like any other.
            if (target.Equals(Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)) continue;
            var saved = Path.Combine(backup, Path.GetFileName(link));
            // Ours if it points into a taskbar-icons folder we hold the original for, even an earlier version's.
            var ours = File.Exists(saved) && IsThemed(icon);
            if (!ours) File.Copy(link, saved, true); // new, or rewritten by an update
            if (!File.Exists(saved)) continue;
            var stem = Hash($"{Path.GetFileName(link)}{t.Tile}{t.Ink}{t.Recolor}{File.GetLastWriteTimeUtc(saved).Ticks}") + "-";
            if (ours && File.Exists(icon) && string.Equals(Path.GetDirectoryName(icon), icons, StringComparison.OrdinalIgnoreCase)
                && Path.GetFileName(icon).StartsWith(stem, StringComparison.OrdinalIgnoreCase)) continue;
            // Explorer can go on showing the old picture for a file name it has seen, so each redraw gets a new one.
            var themed = Path.Combine(icons, $"{stem}{DateTime.UtcNow.Ticks:x}.ico");
            Pins.WriteIcon(themed, new List<string> { saved }, t.Recolor);
            EditLink(link, icon: themed);
            Refresh(link);
        }
        ThemeOwnPins(board, data, TaskbarFolder);
    }

    // Pinned groups and apps are drawn from what they open, in the current theme.
    internal static void ThemeOwnPins(Board board, string data, string folder)
    {
        if (!Directory.Exists(folder)) return;
        var icons = Path.Combine(data, "pins");
        Directory.CreateDirectory(icons);
        foreach (var link in Directory.EnumerateFiles(folder, "*.lnk"))
        {
            var (target, arguments, icon) = ReadLink(link);
            if (!target.Equals(Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)) continue;
            var (key, apps) = arguments.StartsWith("--group ") && board.AllTiles.FirstOrDefault(x => x.Id == arguments[8..]) is { } tile
                ? (tile.Id, tile.Apps.Where(Board.Exists).ToList())
                : arguments.StartsWith("--open ") && Pins.Unquote(arguments[7..]) is var path && Board.Exists(path)
                    ? ("a" + Hash(path.ToLowerInvariant()), new List<string> { path })
                    : ("", new List<string>());
            if (apps.Count == 0) continue;
            var themed = Pins.IconFor(key, apps, board.Theme.Recolor, icons);
            if (icon.Equals(themed, StringComparison.OrdinalIgnoreCase)) continue;
            if (!File.Exists(themed)) Pins.WriteIcon(themed, apps, board.Theme.Recolor);
            EditLink(link, icon: themed);
            Refresh(link);
        }
    }

    // A shortcut's icon file, without its index: commas are ordinary characters in a path.
    private static bool IsThemed(string icon) => Path.GetFileName(Path.GetDirectoryName(icon)) == "taskbar-icons";

    // Only the icon is ours, so only the icon goes back: an app's update may have changed the rest since.
    internal static void RestoreTaskbar(string data)
    {
        var backup = Path.Combine(data, "taskbar-original");
        if (!Directory.Exists(backup)) return;
        foreach (var saved in Directory.EnumerateFiles(backup, "*.lnk"))
        {
            var link = Path.Combine(TaskbarFolder, Path.GetFileName(saved));
            try
            {
                if (File.Exists(link) && IsThemed(ReadLink(link).Icon))
                {
                    var (icon, index) = IconOf(saved);
                    EditLink(link, icon: icon, iconIndex: index);
                    Refresh(link);
                }
                File.Delete(saved);
            }
            // One locked or broken pin must not leave the rest themed. Its original is kept for another try.
            catch (Exception e) { Log.Write($"restore pin: {e.GetType().Name} {e.HResult:X8}"); }
        }
    }

    private static void Refresh(string path)
    {
        var text = Marshal.StringToHGlobalUni(path);
        SHChangeNotify(0x2000 /* item updated */, 0x0005 /* path */, text, IntPtr.Zero);
        Marshal.FreeHGlobal(text);
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")] private static extern IntPtr SendMessageTimeout(IntPtr window, int message, IntPtr w, IntPtr l, int flags, int timeout, out IntPtr result);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SendMessageTimeout(IntPtr window, int message, IntPtr w, string l, int flags, int timeout, out IntPtr result);
    [DllImport("shell32.dll")] private static extern void SHChangeNotify(int e, int flags, IntPtr item1, IntPtr item2);
}
