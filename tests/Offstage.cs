using System.Runtime.InteropServices;

namespace DeskShelf;

/// <summary>
/// The self test and the demo pictures run on someone's desktop while they work. Their windows are made
/// but never seen: hidden from the screen as they are created, and refused the focus.
/// </summary>
internal static class Offstage
{
    private delegate IntPtr HookProc(int code, IntPtr wide, IntPtr detail);

    private const int CbtHook = 5, Activating = 5, AfterMessageHook = 12, WmCreate = 1;
    private static HookProc? _activation, _creation;

    // Windows' CWPRETSTRUCT: what a window answered to a message.
    [StructLayout(LayoutKind.Sequential)]
    private struct Answered { public IntPtr Result, L, W; public uint Message; public IntPtr Window; }

    public static void Enter()
    {
        _activation = (code, wide, detail) => code == Activating ? 1 : CallNextHookEx(IntPtr.Zero, code, wide, detail);
        _creation = (code, wide, detail) =>
        {
            if (code >= 0 && Marshal.PtrToStructure<Answered>(detail) is { Message: WmCreate } made)
            {
                var cloak = 1;
                DwmSetWindowAttribute(made.Window, 13, ref cloak, sizeof(int));
            }
            return CallNextHookEx(IntPtr.Zero, code, wide, detail);
        };
        SetWindowsHookEx(CbtHook, _activation, IntPtr.Zero, GetCurrentThreadId());
        SetWindowsHookEx(AfterMessageHook, _creation, IntPtr.Zero, GetCurrentThreadId());
    }

    public static bool Unseen(IntPtr window) => DwmGetWindowAttribute(window, 14, out var cloaked, sizeof(int)) == 0 && cloaked != 0;

    [DllImport("user32.dll")] private static extern IntPtr SetWindowsHookEx(int kind, HookProc proc, IntPtr module, uint thread);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr window, IntPtr detail);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);
}
