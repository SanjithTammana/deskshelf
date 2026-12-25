using System.Text.RegularExpressions;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using static DeskShelf.Native;

namespace DeskShelf;

/// <summary>An installed program, however the board refers to it.</summary>
internal sealed record AppRef(string Path, string Name, string? AppId, string? Exe);

/// <summary>A window a program has open, or something it had open lately.</summary>
internal sealed record OpenWindow(IntPtr Handle, string Title, string? Exe, string? Package);

internal sealed record RecentItem(string Name, string Target);

/// <summary>
/// What a click on something another program listed may open. Those lists are written by other programs,
/// so nothing here may run one. Where Windows would pick what opens a file, only known kinds of document
/// are let through; where the file goes to the app that listed it, anything but a program is. Anything
/// that is not a web address or a full path (an option, another kind of address) is refused.
/// </summary>
internal static class Opening
{
    private static readonly HashSet<string> Runs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".com", ".bat", ".cmd", ".ps1", ".psm1", ".vbs", ".vbe", ".wsf", ".wsh", ".ws", ".msi", ".msp", ".scr", ".pif",
        ".cpl", ".hta", ".lnk", ".url", ".reg", ".jar", ".msc", ".inf", ".scf", ".appref-ms", ".application", ".settingcontent-ms",
        ".diagcab", ".appinstaller", ".msix", ".msixbundle", ".appx", ".appxbundle", ".library-ms", ".search-ms", ".gadget", ".sct",
        ".chm", ".pyz", ".pyzw", ".jnlp", ".xbap", ".website", ".ahk", ".au3"
    };

    // What Windows may be left to open: kinds of file that are read, not run. Code is not among them, as
    // Windows runs some of it; code opens in its editor.
    private static readonly HashSet<string> Documents = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".log", ".csv", ".tsv", ".json", ".xml", ".yaml", ".yml", ".toml", ".ini", ".htm", ".html", ".svg",
        ".pdf", ".doc", ".docx", ".odt", ".rtf", ".xls", ".xlsx", ".ods", ".ppt", ".pptx", ".odp", ".one", ".epub",
        ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".tif", ".tiff", ".heic", ".ico", ".mp3", ".wav", ".flac", ".m4a", ".ogg",
        ".mp4", ".mkv", ".mov", ".avi", ".webm", ".zip", ".7z", ".rar", ".psd", ".ai", ".xcf", ".blend", ".kra", ".fig", ".drawio", ".ipynb"
    };

    private static readonly HashSet<string> Runners = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "cmd", "powershell", "pwsh", "wt", "windowsterminal", "conhost", "python", "pythonw", "py", "wscript",
        "cscript", "mshta", "node", "bash", "wsl", "java", "javaw", "ruby", "perl", "rundll32", "regsvr32", "msiexec",
        "php", "lua", "sh", "deno", "bun", "tclsh", "wish", "rscript", "julia", "groovy", "dotnet",
        "git-bash", "zsh", "fish", "nu", "busybox", "busybox64u", "autohotkeyu", "autohotkeya", "autohotkeyux", "luajit", "ipython", "pypy", "tsx", "ts-node", "msbuild", "make", "autohotkey"
    };

    /// <summary>Whether a file can be handed to this program to be read: it is there, and does not run what it is given.</summary>
    public static bool Editor(string? program) => program is not null && File.Exists(program)
        && System.IO.Path.GetFileNameWithoutExtension(program) is var name
        && !Runners.Contains(name) && !Runners.Contains(Version.Replace(name, "")); // python3.12 is python

    private static readonly Regex Version = new(@"[-_.]?\d[\d._]*t?$");

    /// <summary>A folder is named with its slash, or Windows may run a program of the same name beside it.</summary>
    public static string AsOpened(string target) => !target.EndsWith('\\') && Directory.Exists(target) ? target + "\\" : target;

    public static bool Allowed(string target, string? with)
    {
        if (Uri.TryCreate(target, UriKind.Absolute, out var address) && (address.Scheme == Uri.UriSchemeHttp || address.Scheme == Uri.UriSchemeHttps)) return true;
        // Device forms reach a file without its name being tidied or a short name (MACROS~1.DOC) looked up.
        if (target.StartsWith(@"\\?\", StringComparison.Ordinal) || target.StartsWith(@"\\.\", StringComparison.Ordinal)
            || target.StartsWith(@"\??\", StringComparison.Ordinal)) return false;
        try
        {
            if (!System.IO.Path.IsPathFullyQualified(target)) return false;
            var full = System.IO.Path.GetFullPath(target); // drops the trailing dots and spaces Windows ignores
            // A share that does not answer would hold the click up, so those are judged by name alone.
            if (!full.StartsWith(@"\\", StringComparison.Ordinal) && Directory.Exists(full)) return true;
            var kind = System.IO.Path.GetExtension(full);
            return !Runs.Contains(kind) && (Editor(with) || Documents.Contains(kind));
        }
        catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException) { return false; }
    }
}

/// <summary>
/// What Windows itself knows about any program: its open windows, and the recent items it lists on its
/// taskbar button. Every app widget starts from this, so no app needs to be known in advance.
/// </summary>
internal static class AppProbe
{
    private const string Explorer = "Microsoft.Windows.Explorer";

    // Replaced by the tests, which have no programs of their own to look at.
    public static Func<List<OpenWindow>> Windows = OpenNow;
    public static Func<string, int, List<RecentItem>> Recent = RecentOf;

    public static AppRef Resolve(string path)
    {
        var name = Board.Stem(path);
        string? id = null, exe = null;
        try
        {
            if (path.StartsWith(Board.StorePrefix, StringComparison.OrdinalIgnoreCase))
            {
                id = path[Board.StorePrefix.Length..];
                exe = ExeOf(id) ?? TargetOf(id);
            }
            else if (path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) exe = path;
            else if (path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) && File.Exists(path))
            {
                var target = ReadLink(path).Target;
                if (target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) exe = target;
                id = LinkAppId(path);
            }
            // Windows files recent items under the identity its Start list gives the app.
            id ??= (Apps.Latest ?? new()).FirstOrDefault(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Id ?? exe;
            // File Explorer's entry names a folder of Windows' own, not the program its windows belong to.
            if (Explorer.Equals(id, StringComparison.OrdinalIgnoreCase))
                exe = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        }
        catch (Exception e) when (e is IOException or COMException or UnauthorizedAccessException) { Log.Write($"app: {e.GetType().Name}"); }
        return new AppRef(path, name, id, exe);
    }

    // Start names a desktop program by a known folder's id and the rest of its path.
    internal static string? ExeOf(string id)
    {
        if (!id.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return null;
        if (id.StartsWith('{') && id.IndexOf('}') is var end and > 0 && Guid.TryParse(id[..(end + 1)], out var folder))
            return SHGetKnownFolderPath(folder, 0, IntPtr.Zero, out var root) == 0 ? root + id[(end + 1)..] : null;
        return System.IO.Path.IsPathRooted(id) ? id : null;
    }

    // Some programs are listed under a name of their own choosing; Start still knows which file they are.
    private static string? TargetOf(string id)
    {
        if (id.Contains('!')) return null; // a Store app, known by this name everywhere
        try
        {
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!)!;
            object? folder = shell.NameSpace("shell:AppsFolder");
            if (folder is null) return null;
            object? item = ((dynamic)folder).ParseName(id);
            if (item is null) return null;
            object? target = ((dynamic)item).ExtendedProperty("System.Link.TargetParsingPath");
            using var release = new Release(item, folder, (object)shell);
            return target is string path && path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? path : null;
        }
        catch (Exception e) { Log.Write($"app: {e.GetType().Name}"); return null; }
    }

    public static bool Owns(AppRef app, OpenWindow window) =>
        window.Package is { } package ? package.Equals(app.AppId, StringComparison.OrdinalIgnoreCase)
            : window.Exe is { } exe && app.Exe is not null && exe.Equals(app.Exe, StringComparison.OrdinalIgnoreCase);

    public static void SwitchTo(IntPtr window)
    {
        if (!IsWindow(window)) return;
        if (IsIconic(window)) ShowWindow(window, 9 /* restore */);
        SetForegroundWindow(window);
    }

    private static List<OpenWindow> OpenNow() =>
        RunningIcons.AppWindows().Select(h =>
        {
            var title = new StringBuilder(256);
            GetWindowText(h, title, title.Capacity);
            GetWindowThreadProcessId(h, out var process);
            return new OpenWindow(h, title.ToString(), RunningIcons.ImagePath(process), RunningIcons.PackagedId(process));
        }).ToList();

    // ---- recent items: the list behind a taskbar button's right-click ----

    private static List<RecentItem> RecentOf(string appId, int most)
    {
        var found = new List<RecentItem>();
        try
        {
            var lists = (IApplicationDocumentLists)new ApplicationDocumentLists();
            if (lists.SetAppID(appId) != 0) return found;
            var array = typeof(IObjectArray).GUID;
            if (lists.GetList(0 /* recent */, (uint)most, ref array, out var items) != 0 || items is null) return found;
            using var release = new Release(lists, items);
            items.GetCount(out var count);
            var unknown = new Guid("00000000-0000-0000-C000-000000000046");
            for (uint i = 0; i < count && found.Count < most; i++)
            {
                if (items.GetAt(i, ref unknown, out var item) != 0 || item is null) continue;
                if (item is IShellItem file)
                {
                    var target = NameOf(file, 0x80058000 /* file path */) ?? NameOf(file, 0x80028000 /* parsing name */);
                    if (target is not null && NameOf(file, 0 /* as shown */) is { Length: > 0 } shown) found.Add(new RecentItem(shown, target));
                }
                Marshal.ReleaseComObject(item);
            }
        }
        catch (Exception e) { Log.Write($"recent items: {e.GetType().Name} {e.HResult:X8}"); }
        return found;
    }

    private static string? NameOf(IShellItem item, uint kind)
    {
        if (item.GetDisplayName(kind, out var text) != 0) return null;
        try { return Marshal.PtrToStringUni(text); }
        finally { Marshal.FreeCoTaskMem(text); }
    }

    private readonly struct Release : IDisposable
    {
        private readonly object[] _held;
        public Release(params object[] held) => _held = held;
        public void Dispose()
        {
            foreach (var item in _held)
                if (Marshal.IsComObject(item)) Marshal.ReleaseComObject(item);
        }
    }

    // ---- one thread for the shell's own objects, which want a single-threaded apartment ----

    private static readonly BlockingCollection<Action> Jobs = new();
    private static Thread? _worker;

    public static Task<T> Aside<T>(Func<T> work)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (Jobs)
            if (_worker is null)
            {
                _worker = new Thread(() => { foreach (var job in Jobs.GetConsumingEnumerable()) job(); }) { IsBackground = true, Name = "apps" };
                _worker.SetApartmentState(ApartmentState.STA);
                _worker.Start();
            }
        Jobs.Add(() =>
        {
            try { done.SetResult(work()); }
            catch (Exception e) { done.SetException(e); }
        });
        return done.Task;
    }

    [ComImport, Guid("86bec222-30f2-47e0-9f25-60d11cd75c28")] private class ApplicationDocumentLists { }

    [ComImport, Guid("3c594f9f-9f30-47a1-979a-c9e83d3d0a06"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IApplicationDocumentLists
    {
        [PreserveSig] int SetAppID([MarshalAs(UnmanagedType.LPWStr)] string id);
        [PreserveSig] int GetList(int kind, uint wanted, ref Guid iid, out IObjectArray? items);
    }

    [ComImport, Guid("92CA9DCD-5622-4bba-A805-5E9F541BD8C9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IObjectArray
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object? item);
    }

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        [PreserveSig] int BindToHandler(IntPtr context, ref Guid handler, ref Guid iid, out IntPtr result);
        [PreserveSig] int GetParent(out IntPtr parent);
        [PreserveSig] int GetDisplayName(uint kind, out IntPtr name);
    }

    [DllImport("shell32.dll")] private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid folder, int flags, IntPtr token, [MarshalAs(UnmanagedType.LPWStr)] out string path);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr window, StringBuilder text, int most);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr window, int how);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
}
