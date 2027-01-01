using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using DeskShelf.Context;

namespace DeskShelf.Collectors;

internal sealed record WindowEventInfo(
    uint EventType,
    IntPtr Hwnd,
    long TsUnixSec,
    string Title,
    string ExePath,
    string ExeName,
    string ClassName,
    bool IsElectronOrChromium);

/// <summary>
/// Event-driven Win32 foreground/title collector (0% idle polling, GC-pinned delegate,
/// dedicated message-pump thread with PeekMessage ready gate, GA_ROOT filter,
/// broadened Electron/Chromium zero-UIA deny-list, zero PROCESS_VM_READ).
/// </summary>
internal sealed class WinEventCollector : IDisposable
{
    private const uint EventSystemForeground = 0x0003;
    private const uint EventObjectNameChange = 0x800C;
    private const uint WineventOutOfContext = 0x0000;
    private const uint WineventSkipOwnProcess = 0x0002;
    private const int ObjIdWindow = 0;
    private const int ChildIdSelf = 0;
    private const uint GaRoot = 2;
    private const uint WmQuit = 0x0012;
    private const uint PmNoRemove = 0x0000;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint SmtoAbortIfHung = 0x0002;
    private const uint WmGetText = 0x000D;

    private static readonly HashSet<string> DenyListedExes = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome.exe", "msedge.exe", "brave.exe", "vivaldi.exe", "opera.exe", "opera_gx.exe",
        "code.exe", "code - insiders.exe", "cursor.exe", "windsurf.exe",
        "electron.exe", "slack.exe", "discord.exe", "discordptb.exe", "discordcanary.exe",
        "teams.exe", "ms-teams.exe", "notion.exe", "obsidian.exe", "spotify.exe",
        "postman.exe", "figma.exe", "whatsapp.exe", "githubdesktop.exe", "claude.exe"
    };

    private delegate void WinEventProc(
        IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
        int idObject, int idChild, uint idEventThread, uint dwmsEventTime);

    private readonly WinEventProc _callback; // GC-pinned until after UnhookWinEvent returns.
    private readonly Channel<(uint EventType, IntPtr Hwnd, long Ts)> _rawChannel;
    private readonly ManualResetEventSlim _queueReady = new(false);
    private readonly object _cacheGate = new();
    private readonly Dictionary<IntPtr, string> _lastTitleByHwnd = new();
    private readonly int _ownPid = Environment.ProcessId;

    private Thread? _pumpThread;
    private uint _pumpThreadId;
    private Task? _workerTask;
    private CancellationTokenSource? _workerCts;
    private IntPtr _hookFg;
    private IntPtr _hookName;
    private int _running;

    public event Action<WindowEventInfo>? OnWindowChanged;
    public long DroppedRawEvents { get; private set; }

    public WinEventCollector()
    {
        _callback = OnWinEvent;
        _rawChannel = Channel.CreateBounded<(uint, IntPtr, long)>(new BoundedChannelOptions(512)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
    }

    public void Start()
    {
        if (Interlocked.Exchange(ref _running, 1) != 0) return;
        _queueReady.Reset();
        _workerCts = new CancellationTokenSource();
        _workerTask = Task.Run(() => WorkerLoopAsync(_workerCts.Token));
        _pumpThread = new Thread(PumpLoop) { IsBackground = true, Name = "DeskSpace.WinEventPump" };
        _pumpThread.Start();
        _queueReady.Wait(TimeSpan.FromSeconds(5));
    }

    public void Reset()
    {
        lock (_cacheGate) _lastTitleByHwnd.Clear();
    }

    private void PumpLoop()
    {
        _pumpThreadId = GetCurrentThreadId();
        // Force Win32 message queue creation BEFORE signaling ready gate (prevents PostThreadMessage drop, F-S109).
        PeekMessageW(out _, IntPtr.Zero, 0, 0, PmNoRemove);

        _hookFg = SetWinEventHook(EventSystemForeground, EventSystemForeground, IntPtr.Zero, _callback, 0, 0, WineventOutOfContext | WineventSkipOwnProcess);
        _hookName = SetWinEventHook(EventObjectNameChange, EventObjectNameChange, IntPtr.Zero, _callback, 0, 0, WineventOutOfContext | WineventSkipOwnProcess);
        _queueReady.Set();

        try
        {
            while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }
        }
        finally
        {
            // Unhook on the exact same thread that registered the hooks.
            if (_hookFg != IntPtr.Zero) { UnhookWinEvent(_hookFg); _hookFg = IntPtr.Zero; }
            if (_hookName != IntPtr.Zero) { UnhookWinEvent(_hookName); _hookName = IntPtr.Zero; }
        }
    }

    // Ultra-fast hook callback: NO OpenProcess, NO disk I/O, NO escaping exceptions.
    private void OnWinEvent(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint threadId, uint timeMs)
    {
        try
        {
            if (hwnd == IntPtr.Zero || idObject != ObjIdWindow || idChild != ChildIdSelf) return;
            if (eventType == EventObjectNameChange && GetAncestor(hwnd, GaRoot) != hwnd) return;
            var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (!_rawChannel.Writer.TryWrite((eventType, hwnd, ts)))
                DroppedRawEvents++;
        }
        catch { /* Escaping exceptions from WinEventProc crash the process. */ }
    }

    private async Task WorkerLoopAsync(CancellationToken ct)
    {
        var reader = _rawChannel.Reader;
        try
        {
            while (await reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (reader.TryRead(out var item))
                {
                    if (ct.IsCancellationRequested) return;
                    try
                    {
                        var info = InspectWindow(item.EventType, item.Hwnd, item.Ts);
                        if (info is null) continue;
                        OnWindowChanged?.Invoke(info);
                    }
                    catch { /* Isolate bad/closed HWND errors. */ }
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private WindowEventInfo? InspectWindow(uint eventType, IntPtr hwnd, long ts)
    {
        if (!IsWindow(hwnd)) return null;
        _ = GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0 || pid == (uint)_ownPid) return null;

        var title = ReadTitleSafe(hwnd, pid);
        if (eventType == EventObjectNameChange)
        {
            lock (_cacheGate)
            {
                if (_lastTitleByHwnd.TryGetValue(hwnd, out var prev) && string.Equals(prev, title, StringComparison.Ordinal))
                    return null;
                _lastTitleByHwnd[hwnd] = title;
                if (_lastTitleByHwnd.Count > 256) _lastTitleByHwnd.Clear();
            }
        }
        else
        {
            lock (_cacheGate) _lastTitleByHwnd[hwnd] = title;
        }

        var className = ReadClassName(hwnd);
        var exePath = QueryProcessPathSafe(pid);
        var exeName = exePath.Length > 0 ? Path.GetFileName(exePath) : "";
        var isElec = IsElectronOrChromiumWindow(hwnd, className, exeName);
        return new WindowEventInfo(eventType, hwnd, ts, title, exePath, exeName, className, isElec);
    }

    /// <summary>Hard Zero-UIA deny-list check covering Chromium/Electron classes, child HWNDs, and exe names.</summary>
    public static bool IsElectronOrChromiumWindow(IntPtr hwnd, string className, string exeName)
    {
        if (className.StartsWith("Chrome_WidgetWin_", StringComparison.OrdinalIgnoreCase) ||
            className.Equals("CefBrowserWindow", StringComparison.OrdinalIgnoreCase) ||
            className.Equals("Chrome_RenderWidgetHostHWND", StringComparison.OrdinalIgnoreCase))
            return true;

        if (exeName.Length > 0 && DenyListedExes.Contains(exeName))
            return true;

        if (hwnd != IntPtr.Zero && HasChromiumRenderChild(hwnd, maxVisits: 64))
            return true;

        return false;
    }

    private static bool HasChromiumRenderChild(IntPtr rootHwnd, int maxVisits)
    {
        var visited = 0;
        var found = false;
        EnumChildWindows(rootHwnd, (child, _) =>
        {
            visited++;
            var cls = ReadClassName(child);
            if (cls.Equals("Chrome_RenderWidgetHostHWND", StringComparison.OrdinalIgnoreCase))
            {
                found = true;
                return false;
            }
            return visited < maxVisits;
        }, IntPtr.Zero);
        return found;
    }

    public static string ReadTitleSafe(IntPtr hwnd, uint ownerPid)
    {
        if (ownerPid == (uint)Environment.ProcessId)
        {
            var sb = new StringBuilder(512);
            if (SendMessageTimeoutW(hwnd, WmGetText, sb.Capacity, sb, SmtoAbortIfHung, 150, out _) != IntPtr.Zero)
                return sb.ToString();
            return "";
        }
        var buf = new StringBuilder(512);
        var len = GetWindowTextW(hwnd, buf, buf.Capacity);
        return len > 0 ? buf.ToString(0, len) : "";
    }

    public static string QueryProcessPathSafe(uint pid)
    {
        // Strictly PROCESS_QUERY_LIMITED_INFORMATION (0x1000) — NEVER PROCESS_VM_READ.
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero) return "";
        try
        {
            var sb = new StringBuilder(1024);
            var size = sb.Capacity;
            return QueryFullProcessImageNameW(handle, 0, sb, ref size) ? sb.ToString(0, size) : "";
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static string ReadClassName(IntPtr hwnd)
    {
        var sb = new StringBuilder(128);
        var len = GetClassNameW(hwnd, sb, sb.Capacity);
        return len > 0 ? sb.ToString(0, len) : "";
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _running, 0) == 0) return;
        if (_pumpThreadId != 0)
        {
            _ = PostThreadMessageW(_pumpThreadId, WmQuit, IntPtr.Zero, IntPtr.Zero);
        }
        try { _pumpThread?.Join(2000); } catch { }
        _workerCts?.Cancel();
        try { _workerTask?.Wait(1500); } catch { }
        _workerCts?.Dispose();
        _queueReady.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMessage
    {
        public IntPtr Hwnd;
        public uint Message;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public int PtX;
        public int PtY;
    }

    private delegate bool EnumChildProc(IntPtr hwnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr hWndParent, EnumChildProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc, WinEventProc lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hWinEventHook);
    [DllImport("user32.dll")] private static extern int GetMessageW(out NativeMessage lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);
    [DllImport("user32.dll")] private static extern bool PeekMessageW(out NativeMessage lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref NativeMessage lpMsg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessageW(ref NativeMessage lpMsg);
    [DllImport("user32.dll")] private static extern bool PostThreadMessageW(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(IntPtr hwnd, StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(IntPtr hwnd, StringBuilder lpClassName, int nMaxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SendMessageTimeoutW(IntPtr hWnd, uint msg, int wParam, StringBuilder lParam, uint fuFlags, uint uTimeout, out IntPtr lpdwResult);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, int dwFlags, StringBuilder lpExeName, ref int lpdwSize);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr hObject);
}
