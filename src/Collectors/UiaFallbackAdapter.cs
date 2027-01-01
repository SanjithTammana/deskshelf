using System.Collections.Concurrent;

namespace DeskShelf.Collectors;

/// <summary>
/// Guarded optional fallback stub strictly for NON-Electron native Win32 windows.
/// Enforces the hard zero-UIA deny-list and per-PID timeout circuit breaker before any
/// future IUIAutomation6 call may execute. Never runs on the WPF STA UI thread.
/// </summary>
internal sealed class UiaFallbackAdapter
{
    public const int CircuitBreakerCooldownSec = 300;
    private readonly ConcurrentDictionary<uint, long> _quarantinedPids = new();

    public bool IsAllowedForWindow(IntPtr hwnd, uint pid, string className, string exeName, long nowUnixSec)
    {
        if (hwnd == IntPtr.Zero || pid == 0) return false;
        // Hard deny-list: NEVER send WM_GETOBJECT to Chromium/Electron windows.
        if (WinEventCollector.IsElectronOrChromiumWindow(hwnd, className, exeName))
            return false;

        if (_quarantinedPids.TryGetValue(pid, out var untilTs))
        {
            if (nowUnixSec < untilTs) return false;
            _quarantinedPids.TryRemove(pid, out _);
        }
        return true;
    }

    public void TripBreaker(uint pid, long nowUnixSec) =>
        _quarantinedPids[pid] = nowUnixSec + CircuitBreakerCooldownSec;

    public void Reset() => _quarantinedPids.Clear();
}
