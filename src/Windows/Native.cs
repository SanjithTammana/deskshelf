using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace DeskShelf;

/// <summary>The window functions and shortcut interfaces more than one part of DeskShelf needs.</summary>
internal static class Native
{
    public delegate bool EnumProc(IntPtr window, IntPtr parameter);

    public const uint GwOwner = 4, GwNext = 2;

    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc proc, IntPtr parameter);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string className, string? title);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder name, int max);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr window, uint relation);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] public static extern bool IsZoomed(IntPtr window);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll")] public static extern bool AllowSetForegroundWindow(int process);

    public static string ClassOf(IntPtr window)
    {
        var name = new StringBuilder(128);
        GetClassName(window, name, name.Capacity);
        return name.ToString();
    }

    // ---- shortcuts ----

    public static (string Target, string Arguments, string Icon) ReadLink(string file)
    {
        var link = Load(file, 0);
        StringBuilder target = new(520), arguments = new(1024), icon = new(520);
        link.GetPath(target, target.Capacity, IntPtr.Zero, 4);
        link.GetArguments(arguments, arguments.Capacity);
        link.GetIconLocation(icon, icon.Capacity, out _);
        return (target.ToString(), arguments.ToString(), icon.ToString());
    }

    /// <summary>A shortcut's icon file and which of the icons in it.</summary>
    public static (string File, int Index) IconOf(string file)
    {
        var icon = new StringBuilder(520);
        Load(file, 0).GetIconLocation(icon, icon.Capacity, out var index);
        return (icon.ToString(), index);
    }

    /// <summary>Changes one thing about a shortcut; everything else, its app identity included, is kept.</summary>
    public static void EditLink(string file, string? icon = null, string? target = null, int iconIndex = 0)
    {
        var link = Load(file, 2);
        if (icon is not null) link.SetIconLocation(icon, iconIndex);
        if (target is not null)
        {
            link.SetPath(target);
            link.SetWorkingDirectory(Path.GetDirectoryName(target)!);
        }
        ((IPersistFile)link).Save(file, true);
    }

    public static void WriteLink(string file, string target, string arguments, string? icon, string appId)
    {
        var link = (IShellLinkW)new ShellLink();
        link.SetPath(target);
        link.SetArguments(arguments);
        link.SetWorkingDirectory(Path.GetDirectoryName(target)!);
        if (icon is not null) link.SetIconLocation(icon, 0);
        // Without its own identity every pinned group would collapse into one taskbar button.
        Set((IPropertyStore)link, AppModelId, appId);
        ((IPersistFile)link).Save(file, true);
    }

    private static IShellLinkW Load(string file, int mode)
    {
        var link = (IShellLinkW)new ShellLink();
        ((IPersistFile)link).Load(file, mode);
        return link;
    }

    // ---- a window's or shortcut's taskbar identity (System.AppUserModel.*) ----

    public const int RelaunchCommand = 2, RelaunchIcon = 3, RelaunchName = 4, AppModelId = 5;

    public static string? WindowProperty(IntPtr window, int which)
    {
        var iid = typeof(IPropertyStore).GUID;
        Marshal.ThrowExceptionForHR(SHGetPropertyStoreForWindow(window, ref iid, out var store));
        return Get(store, which);
    }

    public static void SetWindowProperty(IntPtr window, int which, string? text)
    {
        var iid = typeof(IPropertyStore).GUID;
        Marshal.ThrowExceptionForHR(SHGetPropertyStoreForWindow(window, ref iid, out var store));
        Set(store, which, text);
        Marshal.ReleaseComObject(store);
    }

    public static string? LinkAppId(string file)
    {
        var iid = typeof(IPropertyStore).GUID;
        return SHGetPropertyStoreFromParsingName(file, IntPtr.Zero, 0, ref iid, out var store) == 0 ? Get(store, AppModelId) : null;
    }

    private static PropertyKey Key(int which) => new() { Format = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), Id = which };

    private static string? Get(IPropertyStore store, int which)
    {
        var key = Key(which);
        store.GetValue(ref key, out var value);
        var text = value.Type == 31 ? Marshal.PtrToStringUni(value.Pointer) : null;
        PropVariantClear(ref value);
        Marshal.ReleaseComObject(store);
        return text;
    }

    private static void Set(IPropertyStore store, int which, string? text)
    {
        var key = Key(which);
        var value = new PropVariant();
        if (text is not null) (value.Type, value.Pointer) = (31, Marshal.StringToCoTaskMemUni(text));
        store.SetValue(ref key, ref value);
        store.Commit();
        PropVariantClear(ref value);
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")] private class ShellLink { }

    // Methods must stay in the interface's own order; those never called have no parameters declared.
    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int max, IntPtr data, int flags);
        void GetIDList(); void SetIDList(); void GetDescription(); void SetDescription(); void GetWorkingDirectory();
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string directory);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder arguments, int max);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string arguments);
        void GetHotkey(); void SetHotkey(); void GetShowCmd(); void SetShowCmd();
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int max, out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
        void SetRelativePath(); void Resolve();
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string path);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        void GetCount(); void GetAt();
        void GetValue(ref PropertyKey key, out PropVariant value);
        void SetValue(ref PropertyKey key, ref PropVariant value);
        void Commit();
    }

    [StructLayout(LayoutKind.Sequential)] private struct PropertyKey { public Guid Format; public int Id; }
    [StructLayout(LayoutKind.Sequential)] private struct PropVariant { public ushort Type, R1, R2, R3; public IntPtr Pointer, Extra; }

    [DllImport("shell32.dll")] private static extern int SHGetPropertyStoreForWindow(IntPtr window, ref Guid iid, out IPropertyStore store);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SHGetPropertyStoreFromParsingName(string path, IntPtr context, int flags, ref Guid iid, out IPropertyStore store);
    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PropVariant value);
}
