using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using static DeskShelf.Native;

namespace DeskShelf;

/// <summary>
/// Gives running apps' taskbar buttons the theme's icon, through the properties Windows offers for a
/// window's taskbar identity. Nothing of the app changes on disk, and closing the window forgets it all.
/// </summary>
internal sealed class RunningIcons
{
    private const string Prefix = "DeskSpace.Icon.";

    private sealed record Done(string Source, string Key, string Relaunch, string Name, string Icon);

    /// <summary>What a window said about itself before we changed it, and whose window it was.</summary>
    internal sealed record Before(uint Process, string? Id = null, string? Command = null, string? Name = null, string? Icon = null);

    private readonly Dictionary<IntPtr, Done> _done = new();
    private Dictionary<IntPtr, Before> _before = new(); // also on disk, in case DeskShelf is ended without tidying up
    private readonly HashSet<IntPtr> _refused = new();
    private readonly Dictionary<IntPtr, long> _left = new(); // pinned or unknown: when to look again
    private readonly object _gate = new();
    private readonly string _folder;
    private volatile bool _stopped;

    public RunningIcons()
    {
        _folder = Path.Combine(Paths.Data, "running-icons");
        _before = Recall(_folder);
    }

    private static string Notes(string folder) => Path.Combine(folder, "before.json");

    internal static Dictionary<IntPtr, Before> Recall(string folder)
    {
        try
        {
            if (File.Exists(Notes(folder)) && JsonSerializer.Deserialize<Dictionary<long, Before>>(File.ReadAllText(Notes(folder))) is { } kept)
                return kept.ToDictionary(p => (IntPtr)p.Key, p => p.Value);
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { Log.Write($"running icons: notes: {e.GetType().Name}"); }
        return new();
    }

    internal static void Keep(string folder, Dictionary<IntPtr, Before> before)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Notes(folder), JsonSerializer.Serialize(before.ToDictionary(p => (long)p.Key, p => p.Value)));
    }

    public void Start(BoardWindow window)
    {
        var thread = new Thread(() =>
        {
            while (!_stopped)
            {
                try { Tick(window); }
                catch (Exception e) { Log.Write($"running icons: {e.GetType().Name}: {e.Message}"); }
                Thread.Sleep(700);
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    /// <summary>Hands every button back to its app.</summary>
    public void Stop()
    {
        _stopped = true;
        lock (_gate) Clear();
    }

    private void Tick(BoardWindow window)
    {
        lock (_gate)
        {
            var board = window.Board;
            if (_stopped || window.Previewing) return;
            if (!board.Match.Applied || !board.Match.TaskbarIcons)
            {
                if (_done.Count > 0 || _before.Count > 0) Clear(); // the second: themed by a run that was cut short
                return;
            }

            var theme = board.Theme;
            var look = Match.Hash(theme.Tile + theme.Ink + theme.Recolor);
            (HashSet<string> Files, bool Explorer, string Text, List<string> Ours)? pins = null;
            foreach (var h in AppWindows())
            {
                if (!IsWindow(h) || _refused.Contains(h) || (_left.TryGetValue(h, out var again) && Environment.TickCount64 < again)) continue;
                try
                {
                    var current = WindowProperty(h, AppModelId);
                    var ours = current?.StartsWith(Prefix, StringComparison.Ordinal) == true;
                    _done.TryGetValue(h, out var done);
                    if (done is not null && ours && done.Icon.EndsWith(look + ".ico", StringComparison.Ordinal)) continue;

                    GetWindowThreadProcessId(h, out var process);
                    if (ImagePath(process) is not { } exe) continue;
                    var source = done?.Source;
                    var key = done?.Key;
                    var relaunch = done?.Relaunch;
                    var name = done?.Name;
                    if (source is null)
                    {
                        var packaged = PackagedId(process);
                        // Windows hosts some apps (Settings) in its own frame and draws their logo whatever we ask.
                        var frame = ClassOf(h) == "ApplicationFrameWindow";
                        // A pinned app already has its own button; a new identity would add a second one.
                        var (pinnedFiles, explorerPinned, pinnedText, _) = pins ??= Pinned();
                        if (frame || (packaged is null
                                ? pinnedFiles.Contains(exe) || (explorerPinned && Path.GetFileName(exe).Equals("explorer.exe", StringComparison.OrdinalIgnoreCase))
                                : pinnedText.Contains(packaged.Split('!')[0], StringComparison.OrdinalIgnoreCase)))
                        {
                            _left[h] = Environment.TickCount64 + 10_000;
                            continue;
                        }
                        source = packaged is null ? exe : Board.StorePrefix + packaged;
                        key = packaged ?? exe.ToLowerInvariant();
                        relaunch = packaged is null ? $"\"{exe}\"" : $"explorer.exe {Board.StorePrefix}{packaged}";
                        var described = packaged is null ? FileVersionInfo.GetVersionInfo(exe).FileDescription : null;
                        name = string.IsNullOrWhiteSpace(described) ? Path.GetFileNameWithoutExtension(exe) : described;
                    }

                    Directory.CreateDirectory(_folder);
                    // Noted before the first change, and kept while the window is themed.
                    var known = _before.TryGetValue(h, out var was) && was.Process == process;
                    if (done is null && (!ours || !known))
                    {
                        _before[h] = ours ? new Before(process)
                            : new Before(process, current, WindowProperty(h, RelaunchCommand), WindowProperty(h, RelaunchName), WindowProperty(h, RelaunchIcon));
                        Keep(_folder, _before);
                    }
                    var icon = Path.Combine(_folder, $"{Match.Hash(key!)}-{look}.ico");
                    if (!File.Exists(icon)) Pins.WriteIcon(icon, new List<string> { source }, theme.Recolor);
                    _done[h] = new Done(source, key!, relaunch!, name!, icon);
                    Apply(h, ButtonId(key!, look, (pins ??= Pinned()).Ours), relaunch!, name!, icon);
                }
                catch (COMException e) when (e.HResult == unchecked((int)0x80070578))
                {
                    // Transient closed window (ERROR_INVALID_WINDOW_HANDLE) — ignore silently.
                }
                catch (UnauthorizedAccessException)
                {
                    _refused.Add(h); // Elevated window (e.g. Task Manager / UAC) — expected, do not spam logs.
                }
                catch (Exception e)
                {
                    _refused.Add(h);
                    Log.Write($"running icons: {ClassOf(h)}: {e.GetType().Name} {e.HResult:X8}");
                }
            }
            foreach (var gone in _done.Keys.Where(h => !IsWindow(h)).ToList()) _done.Remove(gone);
            _refused.RemoveWhere(h => !IsWindow(h)); // Windows reuses a closed window's number
            foreach (var gone in _left.Keys.Where(h => !IsWindow(h)).ToList()) _left.Remove(gone);
            var closed = _before.Keys.Where(h => !IsWindow(h)).ToList();
            foreach (var gone in closed) _before.Remove(gone);
            if (closed.Count > 0) Keep(_folder, _before);
        }
    }

    // Windows remembers a button's icon by its identity, so each look needs an identity of its own.
    // A button pinned from a themed one keeps the pin's identity, so the two stay together.
    internal static string ButtonId(string key, string look, List<string> pinned)
    {
        var app = Prefix + Match.Hash(key);
        return pinned.FirstOrDefault(id => id.StartsWith(app, StringComparison.Ordinal)) ?? $"{app}.{look}";
    }

    internal static void Apply(IntPtr window, string id, string relaunch, string name, string icon)
    {
        SetWindowProperty(window, AppModelId, null); // setting it again makes the taskbar read the new icon
        SetWindowProperty(window, RelaunchCommand, relaunch);
        SetWindowProperty(window, RelaunchName, name);
        SetWindowProperty(window, RelaunchIcon, icon + ",0");
        SetWindowProperty(window, AppModelId, id);
    }

    internal static void Release(IntPtr window, Before? was)
    {
        static string? Set(string? text) => string.IsNullOrEmpty(text) ? null : text;
        SetWindowProperty(window, AppModelId, null);
        SetWindowProperty(window, RelaunchIcon, Set(was?.Icon));
        SetWindowProperty(window, RelaunchCommand, Set(was?.Command));
        SetWindowProperty(window, RelaunchName, Set(was?.Name));
        SetWindowProperty(window, AppModelId, Set(was?.Id));
    }

    internal static string? Identity(IntPtr window) => WindowProperty(window, AppModelId);

    private void Clear()
    {
        // Includes windows themed by an earlier run that ended without tidying up, and ones since hidden.
        foreach (var h in AppWindows().Union(_before.Keys.Where(IsWindow)).ToList())
        {
            try
            {
                if (WindowProperty(h, AppModelId)?.StartsWith(Prefix, StringComparison.Ordinal) != true) continue;
                GetWindowThreadProcessId(h, out var process);
                Release(h, _before.GetValueOrDefault(h) is { } was && was.Process == process ? was : null);
            }
            catch (Exception e) { Log.Write($"running icons: restore: {e.GetType().Name} {e.HResult:X8}"); }
        }
        _before.Clear();
        if (File.Exists(Notes(_folder))) File.Delete(Notes(_folder)); // the folder is only made once something is themed
        _done.Clear();
        _refused.Clear();
        _left.Clear();
    }

    // The windows that get a taskbar button.
    internal static List<IntPtr> AppWindows()
    {
        var found = new List<IntPtr>();
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h) || GetWindowTextLength(h) == 0) return true;
            var style = (long)GetWindowLongPtr(h, -20);
            var forced = (style & 0x40000) != 0; // WS_EX_APPWINDOW
            if (!forced && (GetWindow(h, GwOwner) != IntPtr.Zero || (style & 0x80) != 0)) return true; // owned, or a tool window
            if (DwmGetWindowAttribute(h, 14, out var cloaked, sizeof(int)) == 0 && cloaked != 0) return true;
            GetWindowThreadProcessId(h, out var process);
            if (process != Environment.ProcessId) found.Add(h);
            return true;
        }, IntPtr.Zero);
        return found;
    }

    private static (HashSet<string> Files, bool Explorer, string Text, List<string> Ours) Pinned()
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var explorer = false;
        var ours = new List<string>();
        if (Directory.Exists(Match.TaskbarFolder))
            foreach (var link in Directory.EnumerateFiles(Match.TaskbarFolder, "*.lnk"))
            {
                if (LinkAppId(link) is { } id && id.StartsWith(Prefix, StringComparison.Ordinal)) { ours.Add(id); continue; } // pinned from a themed button: join it
                string target;
                try { target = Environment.ExpandEnvironmentVariables(ReadLink(link).Target); } // pins may say %windir%
                catch (Exception e) { Log.Write($"running icons: pin: {e.GetType().Name} {e.HResult:X8}"); continue; }
                if (target.Length == 0) explorer = true;
                else files.Add(target);
            }
        // Store apps are pinned without a shortcut file; Windows lists them in this value.
        var text = "";
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Taskband");
        if (key?.GetValue("Favorites") is byte[] blob && blob.Length > 2)
            text = Encoding.Unicode.GetString(blob) + Encoding.Unicode.GetString(blob, 1, blob.Length - 1);
        return (files, explorer, text, ours);
    }

    internal static string? ImagePath(uint process)
    {
        var handle = OpenProcess(0x1000, false, process);
        if (handle == IntPtr.Zero) return null;
        try
        {
            var path = new StringBuilder(1024);
            var length = path.Capacity;
            return QueryFullProcessImageName(handle, 0, path, ref length) ? path.ToString() : null;
        }
        finally { CloseHandle(handle); }
    }

    internal static string? PackagedId(uint process)
    {
        var handle = OpenProcess(0x1000, false, process);
        if (handle == IntPtr.Zero) return null;
        try
        {
            var id = new StringBuilder(512);
            var length = id.Capacity;
            return GetApplicationUserModelId(handle, ref length, id) == 0 ? id.ToString() : null;
        }
        finally { CloseHandle(handle); }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextLength(IntPtr window);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);
    [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, uint process);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder name, ref int length);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern int GetApplicationUserModelId(IntPtr process, ref int length, StringBuilder id);
}
