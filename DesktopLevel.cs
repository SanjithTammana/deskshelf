using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Threading;

namespace DeskShelf;

/// <summary>
/// Keeps one of our own windows just above the desktop. It never re-parents into, injects into,
/// or sends messages to Explorer: it only reads the window order and moves our own window.
/// The one soft dependency is the desktop's window class names; if a Windows update renames
/// them, the panel stops surviving Win+D and nothing else happens.
/// </summary>
internal sealed class DesktopLevel
{
    private readonly IntPtr _hwnd;
    private readonly SubclassProc _proc;
    private DispatcherTimer? _timer;
    private bool _raised;
    private bool _moving;

    public DesktopLevel(IntPtr hwnd)
    {
        _hwnd = hwnd;
        _proc = WndProc;
    }

    public void Start(Dispatcher dispatcher)
    {
        SetWindowSubclass(_hwnd, _proc, 1, IntPtr.Zero);
        Move(HWND_BOTTOM);
        Log.Write($"start: desktopAbove={DesktopIsAbove()}");
        _timer = new DispatcherTimer(DispatcherPriority.Normal, dispatcher);
        _timer.Interval = TimeSpan.FromMilliseconds(150);
        _timer.Tick += (_, _) => Check();
        _timer.Start();
    }

    private long _quietUntil;

    /// <summary>Drop behind everything now, and stay there long enough for a launched app to appear.</summary>
    public void Lower()
    {
        _quietUntil = Environment.TickCount64 + 8000;
        if (!_raised) return;
        _raised = false;
        Move(HWND_NOTOPMOST);
        Move(HWND_BOTTOM);
    }

    private void Check()
    {
        var foreground = GetForegroundWindow();
        if (!_raised && Environment.TickCount64 > _quietUntil && DesktopIsAbove())
        {
            _raised = true;
            Move(HWND_TOPMOST);
            Log.Write($"raise (show desktop): foreground={ClassOf(foreground)} visible={IsWindowVisible(_hwnd)}");
        }
        else if (_raised && foreground != IntPtr.Zero && !IsOurs(foreground) && !IsShellWindow(foreground))
        {
            _raised = false;
            Move(HWND_NOTOPMOST);
            Move(HWND_BOTTOM);
            Log.Write($"drop: foreground={ClassOf(foreground)} desktopAbove={DesktopIsAbove()}");
        }
    }

    public void Stop()
    {
        _timer?.Stop();
        RemoveWindowSubclass(_hwnd, _proc, 1);
    }

    // Other tiles and our own menus must not count as "another app came forward".
    private static bool IsOurs(IntPtr h)
    {
        GetWindowThreadProcessId(h, out var process);
        return process == Environment.ProcessId;
    }

    private void Move(IntPtr after)
    {
        _moving = true;
        SetWindowPos(_hwnd, after, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        _moving = false;
    }

    // A click would normally lift the panel over other apps, so pin it to the bottom.
    private IntPtr WndProc(IntPtr h, uint msg, IntPtr w, IntPtr l, IntPtr id, IntPtr data)
    {
        if (msg == WM_WINDOWPOSCHANGING && !_moving && !_raised)
        {
            var pos = Marshal.PtrToStructure<WINDOWPOS>(l);
            if ((pos.flags & SWP_NOZORDER) == 0)
            {
                pos.hwndInsertAfter = HWND_BOTTOM;
                Marshal.StructureToPtr(pos, l, false);
            }
        }
        return DefSubclassProc(h, msg, w, l);
    }

    // We sit at the bottom, so the desktop is normally one of the few windows below us. Looking there
    // first avoids walking every open window several times a second.
    private bool DesktopIsAbove()
    {
        var below = GetWindow(_hwnd, 2 /* next, downward */);
        for (var i = 0; below != IntPtr.Zero && i < 2000; i++, below = GetWindow(below, 2))
            if (FindWindowEx(below, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero) return false;

        var result = false;
        EnumWindows((h, _) =>
        {
            if (h == _hwnd) return false;
            if (FindWindowEx(h, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero)
            {
                result = true;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return result;
    }

    private static bool IsShellWindow(IntPtr h) =>
        ClassOf(h) is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";

    private static string ClassOf(IntPtr h)
    {
        var name = new StringBuilder(128);
        GetClassName(h, name, name.Capacity);
        return name.ToString();
    }

    private static readonly IntPtr HWND_BOTTOM = 1;
    private static readonly IntPtr HWND_TOPMOST = -1;
    private static readonly IntPtr HWND_NOTOPMOST = -2;
    private const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10;
    private const uint WM_WINDOWPOSCHANGING = 0x46;

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPOS
    {
        public IntPtr hwnd, hwndInsertAfter;
        public int x, y, cx, cy;
        public uint flags;
    }

    private delegate IntPtr SubclassProc(IntPtr h, uint msg, IntPtr w, IntPtr l, IntPtr id, IntPtr data);
    private delegate bool EnumProc(IntPtr h, IntPtr l);

    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(IntPtr h, SubclassProc p, IntPtr id, IntPtr data);
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(IntPtr h, SubclassProc p, IntPtr id);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out int process);
    [DllImport("comctl32.dll")] private static extern IntPtr DefSubclassProc(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc p, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string? title);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr h, StringBuilder name, int max);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr h, uint relation);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
}
