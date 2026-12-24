using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace DeskShelf;

/// <summary>
/// Gives running apps' taskbar buttons the theme's icon, through the properties Windows offers for a
/// window's taskbar identity. Nothing of the app changes on disk, and closing the window forgets it all.
/// </summary>
internal sealed class RunningIcons
{
    private const string Prefix = "DeskShelf.Icon.";
    private const int Command = 2, IconResource = 3, DisplayName = 4, Id = 5;

    private sealed record Done(string? Original, string Source, string Key, string Relaunch, string Name, string Icon);

    private readonly Dictionary<IntPtr, Done> _done = new();
    private readonly HashSet<IntPtr> _refused = new();
    private readonly Dictionary<IntPtr, long> _left = new(); // pinned or unknown: when to look again
    private readonly object _gate = new();
    private readonly string _folder;
    private volatile bool _stopped;

    public RunningIcons(string data) => _folder = Path.Combine(data, "running-icons");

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
                if (_done.Count > 0) Clear();
                return;
            }

            var theme = board.Theme;
            var look = Hash(theme.Tile + theme.Ink + theme.Recolor);
            (HashSet<string> Files, bool Explorer, string Text, List<string> Ours)? pins = null;
            foreach (var h in AppWindows())
            {
                if (_refused.Contains(h) || (_left.TryGetValue(h, out var again) && Environment.TickCount64 < again)) continue;
                try
                {
                    var current = Get(h, Id);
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
                    var icon = Path.Combine(_folder, $"{Hash(key!)}-{look}.ico");
                    if (!File.Exists(icon)) Pins.WriteIcon(icon, new List<string> { source }, theme.Recolor);
                    var original = done is not null ? done.Original : ours ? null : current;
                    Apply(h, ButtonId(key!, look, (pins ??= Pinned()).Ours), relaunch!, name!, icon);
                    _done[h] = new Done(original, source, key!, relaunch!, name!, icon);
                }
                catch (Exception e)
                {
                    _refused.Add(h); // elevated apps, for one, do not allow it
                    Log.Write($"running icons: {ClassOf(h)}: {e.GetType().Name} {e.HResult:X8}");
                }
            }
            foreach (var gone in _done.Keys.Where(h => !IsWindow(h)).ToList()) _done.Remove(gone);
        }
    }

    // Windows remembers a button's icon by its identity, so each look needs an identity of its own.
    // A button pinned from a themed one keeps the pin's identity, so the two stay together.
    internal static string ButtonId(string key, string look, List<string> pinned)
    {
        var app = Prefix + Hash(key);
        return pinned.FirstOrDefault(id => id.StartsWith(app, StringComparison.Ordinal)) ?? $"{app}.{look}";
    }

    internal static void Apply(IntPtr window, string id, string relaunch, string name, string icon)
    {
        Set(window, Id, null); // setting it again makes the taskbar read the new icon
        Set(window, Command, relaunch);
        Set(window, DisplayName, name);
        Set(window, IconResource, icon + ",0");
        Set(window, Id, id);
    }

    internal static void Release(IntPtr window, string? original)
    {
        Set(window, Id, string.IsNullOrEmpty(original) ? null : original);
        Set(window, IconResource, null);
        Set(window, Command, null);
        Set(window, DisplayName, null);
    }

    internal static string? Identity(IntPtr window) => Get(window, Id);

    private void Clear()
    {
        // Includes windows themed by an earlier run that ended without tidying up.
        foreach (var h in AppWindows())
        {
            try
            {
                if (Get(h, Id)?.StartsWith(Prefix, StringComparison.Ordinal) == true) Release(h, _done.GetValueOrDefault(h)?.Original);
            }
            catch (Exception e) { Log.Write($"running icons: restore: {e.GetType().Name} {e.HResult:X8}"); }
        }
        _done.Clear();
        _refused.Clear();
        _left.Clear();
    }

    // The windows that get a taskbar button.
    private static List<IntPtr> AppWindows()
    {
        var found = new List<IntPtr>();
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h) || GetWindowTextLength(h) == 0) return true;
            var style = (long)GetWindowLongPtr(h, -20);
            var forced = (style & 0x40000) != 0; // WS_EX_APPWINDOW
            if (!forced && (GetWindow(h, 4) != IntPtr.Zero || (style & 0x80) != 0)) return true; // owned, or a tool window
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
                if (LinkId(link) is { } id && id.StartsWith(Prefix, StringComparison.Ordinal)) { ours.Add(id); continue; } // pinned from a themed button: join it
                var (target, _) = Pins.ReadLink(link);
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

    private static string? ImagePath(uint process)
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

    private static string? PackagedId(uint process)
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

    private static string ClassOf(IntPtr h)
    {
        var name = new StringBuilder(128);
        GetClassName(h, name, name.Capacity);
        return name.ToString();
    }

    private static string Hash(string text) => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(text)))[..12].ToLowerInvariant();

    // ---- window and shortcut properties ----

    private static PropertyKey AppModel(int which) => new() { Format = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), Id = which };

    private static string? Get(IntPtr window, int which)
    {
        var iid = typeof(IPropertyStore).GUID;
        Marshal.ThrowExceptionForHR(SHGetPropertyStoreForWindow(window, ref iid, out var store));
        return Read(store, which);
    }

    internal static string? LinkId(string file)
    {
        var iid = typeof(IPropertyStore).GUID;
        return SHGetPropertyStoreFromParsingName(file, IntPtr.Zero, 0, ref iid, out var store) == 0 ? Read(store, Id) : null;
    }

    private static string? Read(IPropertyStore store, int which)
    {
        var key = AppModel(which);
        store.GetValue(ref key, out var value);
        var text = value.Type == 31 ? Marshal.PtrToStringUni(value.Pointer) : null;
        PropVariantClear(ref value);
        Marshal.ReleaseComObject(store);
        return text;
    }

    private static void Set(IntPtr window, int which, string? text)
    {
        var iid = typeof(IPropertyStore).GUID;
        Marshal.ThrowExceptionForHR(SHGetPropertyStoreForWindow(window, ref iid, out var store));
        var key = AppModel(which);
        var value = new PropVariant();
        if (text is not null) (value.Type, value.Pointer) = (31, Marshal.StringToCoTaskMemUni(text));
        store.SetValue(ref key, ref value);
        store.Commit();
        PropVariantClear(ref value);
        Marshal.ReleaseComObject(store);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        void GetCount(out uint count);
        void GetAt(uint index, out PropertyKey key);
        void GetValue(ref PropertyKey key, out PropVariant value);
        void SetValue(ref PropertyKey key, ref PropVariant value);
        void Commit();
    }

    [StructLayout(LayoutKind.Sequential)] private struct PropertyKey { public Guid Format; public int Id; }
    [StructLayout(LayoutKind.Sequential)] private struct PropVariant { public ushort Type, R1, R2, R3; public IntPtr Pointer, Extra; }

    private delegate bool EnumProc(IntPtr window, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc proc, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextLength(IntPtr window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder name, int max);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint relation);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);
    [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, uint process);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder name, ref int length);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern int GetApplicationUserModelId(IntPtr process, ref int length, StringBuilder id);
    [DllImport("shell32.dll")] private static extern int SHGetPropertyStoreForWindow(IntPtr window, ref Guid iid, out IPropertyStore store);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SHGetPropertyStoreFromParsingName(string path, IntPtr context, int flags, ref Guid iid, out IPropertyStore store);
    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PropVariant value);
}
