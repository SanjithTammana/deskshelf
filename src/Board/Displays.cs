using System.Runtime.InteropServices;
using System.Windows;

namespace DeskShelf;

/// <summary>One monitor. Bounds and Work are in screen pixels; Id stays the same across restarts and reconnects.</summary>
internal sealed record Display(string Id, string Model, Rect Bounds, Rect Work, double Scale, bool Primary)
{
    public static IReadOnlyList<Display> Connected()
    {
        var found = new List<Display>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr monitor, IntPtr _, IntPtr _, IntPtr _) =>
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfo(monitor, ref info)) return true;
            var device = new DisplayDevice { Size = Marshal.SizeOf<DisplayDevice>() };
            // The monitor's own interface path: its make and model, and where it is plugged in.
            var path = EnumDisplayDevices(info.Device, 0, ref device, 1) && device.Id.Length > 0 ? device.Id : info.Device;
            var scale = GetDpiForMonitor(monitor, 0, out var dpi, out _) == 0 ? dpi / 96.0 : 1;
            found.Add(new Display(path.ToUpperInvariant(), ModelOf(path), ToRect(info.Monitor), ToRect(info.Work), scale, (info.Flags & 1) != 0));
            return true;
        }, IntPtr.Zero);
        return found.OrderByDescending(d => d.Primary).ThenBy(d => d.Bounds.X).ThenBy(d => d.Bounds.Y).ToList();
    }

    /// <summary>Moves a shown window to the monitor a point is on. <paramref name="where"/> is given that monitor's
    /// work area, the window's size there and the scale, and says where the window goes; all in pixels.</summary>
    public static void Place(Window window, Point pixel, Func<Rect, Size, double, Point> where)
    {
        var all = Connected();
        if (Under(all, pixel) is not { } on) return;
        var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
        // There first: a monitor with another scale changes the window's size.
        SetWindowPos(handle, IntPtr.Zero, (int)on.Work.X, (int)on.Work.Y, 0, 0, 0x1 | 0x4 | 0x10);
        window.UpdateLayout();
        if (!GetWindowRect(handle, out var box)) return;
        var at = where(on.Work, new Size(box.Right - box.Left, box.Bottom - box.Top), on.Scale);
        SetWindowPos(handle, IntPtr.Zero, (int)at.X, (int)at.Y, 0, 0, 0x1 | 0x4 | 0x10);
    }

    // A screen's right and bottom edges belong to its neighbour, which Rect.Contains does not know.
    internal static Display? Under(IReadOnlyList<Display> all, Point pixel) =>
        all.FirstOrDefault(d => pixel.X >= d.Bounds.Left && pixel.X < d.Bounds.Right && pixel.Y >= d.Bounds.Top && pixel.Y < d.Bounds.Bottom)
        ?? all.FirstOrDefault();

    public static Point Pointer => GetCursorPos(out var p) ? new Point(p.X, p.Y) : default;

    // "\\?\DISPLAY#DEL40F4#5&2a9b&0&UID4352#{...}": the second part names the make and model.
    internal static string ModelOf(string path) => path.Split('#') is { Length: > 2 } parts ? parts[1].ToUpperInvariant() : path.ToUpperInvariant();

    private static Rect ToRect(Box b) => new(b.Left, b.Top, Math.Max(0, b.Right - b.Left), Math.Max(0, b.Bottom - b.Top));

    [StructLayout(LayoutKind.Sequential)] private struct Box { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public int Size;
        public Box Monitor, Work;
        public int Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Text;
        public int State;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Key;
    }

    private delegate bool Each(IntPtr monitor, IntPtr dc, IntPtr box, IntPtr data);

    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, Each each, IntPtr data);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll", EntryPoint = "EnumDisplayDevicesW", CharSet = CharSet.Unicode)] private static extern bool EnumDisplayDevices(string device, int number, ref DisplayDevice info, int flags);
    [StructLayout(LayoutKind.Sequential)] private struct Spot { public int X, Y; }
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Spot p);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out Box box);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr monitor, int kind, out int x, out int y);
}
