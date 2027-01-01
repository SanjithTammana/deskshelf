using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DeskShelf.Bridge;

/// <summary>
/// Hardened Win32 Named Pipe server:
/// - Instance #1 created with FILE_FLAG_FIRST_PIPE_INSTANCE (aborts on ERROR_ACCESS_DENIED pipe-squat).
/// - PIPE_REJECT_REMOTE_CLIENTS blocks SMB/network clients.
/// - nMaxInstances = 16, 30 s idle read timeout, 256 KiB app frame cap.
/// - Explicit DACL granting CurrentUser.User SID ONLY (never .Owner, never AllApplicationPackagesSid,
///   never PipeOptions.CurrentUserOnly combined with PipeSecurity).
/// - MIC S:(ML;;NRNW;;;ME) blocks Low-Integrity processes from BOTH reading and writing (F-S104).
/// - Held-handle client verification checks TokenIntegrityLevel &gt;= Medium AND canonical full exe path.
/// </summary>
internal sealed class PipeServer : IDisposable
{
    public const int MaxInstances = 16;
    public const uint IdleReadTimeoutMs = 30_000;

    private const uint PipeAccessDuplex = 0x00000003;
    private const uint FileFlagOverlapped = 0x40000000;
    private const uint FileFlagFirstPipeInstance = 0x00080000;
    private const uint PipeTypeByte = 0x00000000;
    private const uint PipeReadmodeByte = 0x00000000;
    private const uint PipeWait = 0x00000000;
    private const uint PipeRejectRemoteClients = 0x00000008;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenQuery = 0x0008;
    private const int TokenIntegrityLevelClass = 25;
    private const uint SecurityMandatoryMediumRid = 0x00002000;
    private const int ErrorAccessDenied = 5;

    private readonly string _pipeShortName;
    private readonly string _fullPipePath;
    private readonly string _sddl;
    private readonly HashSet<string> _allowedClientPaths;
    private readonly Func<byte[], CancellationToken, Task<byte[]>> _handler;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<Task> _workers = new();
    private readonly List<Task> _clients = new();
    private readonly object _clientsGate = new();
    private int _started;

    public string PipeShortName => _pipeShortName;
    public string Sddl => _sddl;

    public static string DefaultPipeName()
    {
        var userSid = WindowsIdentity.GetCurrent().User?.Value
            ?? throw new InvalidOperationException("Cannot resolve current Windows user SID.");
        return $"DeskSpace.IPC.{userSid}.v1";
    }

    public static string BuildStrictSddl(string userSid) =>
        // Owner/Group = user; DACL = Allow full control strictly to user SID (no Everyone/Users/AppContainer);
        // SACL MIC = No-Read-Up + No-Write-Up at Medium Mandatory Level (blocks Low-IL read AND write).
        $"D:P(A;;GA;;;{userSid})S:(ML;;NRNW;;;ME)";

    public PipeServer(
        string? pipeShortName,
        IEnumerable<string> allowedClientExePaths,
        Func<byte[], CancellationToken, Task<byte[]>> handler)
    {
        var userSid = WindowsIdentity.GetCurrent().User?.Value
            ?? throw new InvalidOperationException("Cannot resolve current Windows user SID.");
        _pipeShortName = pipeShortName ?? DefaultPipeName();
        _fullPipePath = @"\\.\pipe\" + _pipeShortName;
        _sddl = BuildStrictSddl(userSid);
        _allowedClientPaths = allowedClientExePaths
            .Select(p => Path.GetFullPath(p))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        _handler = handler;
    }

    /// <summary>Creates instance #1 synchronously to guarantee anti-squat protection before accepting.</summary>
    public NamedPipeServerStream CreateInstance(bool isFirstInstance)
    {
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(_sddl, 1, out var sdPtr, out _))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to build pipe security descriptor.");

        try
        {
            var sa = new SecurityAttributes
            {
                nLength = Marshal.SizeOf<SecurityAttributes>(),
                lpSecurityDescriptor = sdPtr,
                bInheritHandle = false
            };

            var openMode = PipeAccessDuplex | FileFlagOverlapped | (isFirstInstance ? FileFlagFirstPipeInstance : 0);
            var pipeMode = PipeTypeByte | PipeReadmodeByte | PipeWait | PipeRejectRemoteClients;
            var handle = CreateNamedPipeW(
                _fullPipePath, openMode, pipeMode,
                MaxInstances, 65536, 65536, IdleReadTimeoutMs, ref sa);

            if (handle.IsInvalid)
            {
                var err = Marshal.GetLastWin32Error();
                handle.Dispose();
                if (isFirstInstance && err == ErrorAccessDenied)
                    throw new UnauthorizedAccessException($"Named pipe '{_pipeShortName}' is already squatted or denied (ERROR_ACCESS_DENIED).");
                throw new Win32Exception(err, $"CreateNamedPipeW failed for '{_pipeShortName}'.");
            }

            return new NamedPipeServerStream(PipeDirection.InOut, isAsync: true, isConnected: false, handle);
        }
        finally
        {
            if (sdPtr != IntPtr.Zero) LocalFree(sdPtr);
        }
    }

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        // Reserve instance #1 immediately on the caller thread so pipe squatting fails loudly at startup.
        var first = CreateInstance(isFirstInstance: true);
        _workers.Add(Task.Run(() => AcceptLoopAsync(first, _cts.Token)));
    }

    private async Task AcceptLoopAsync(NamedPipeServerStream? pendingFirst, CancellationToken ct)
    {
        var current = pendingFirst;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    current ??= CreateInstance(isFirstInstance: false);
                    await current.WaitForConnectionAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    current?.Dispose();
                    break;
                }
                catch
                {
                    // Handles ERROR_PIPE_BUSY (231) cleanly without killing AcceptLoopAsync (F-C05).
                    current?.Dispose();
                    current = null;
                    await Task.Delay(150, ct).ConfigureAwait(false);
                    continue;
                }

                var connected = current;
                current = null;
                var clientTask = Task.Run(() => HandleClientAsync(connected, ct), ct);
                lock (_clientsGate)
                {
                    _clients.RemoveAll(t => t.IsCompleted);
                    _clients.Add(clientTask);
                }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            current?.Dispose();
        }
    }

    private async Task HandleClientAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        using (pipe)
        {
            try
            {
                if (!VerifyPeerClient(pipe.SafePipeHandle, _allowedClientPaths))
                    return;

                while (pipe.IsConnected && !ct.IsCancellationRequested)
                {
                    using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    readTimeout.CancelAfter(TimeSpan.FromMilliseconds(IdleReadTimeoutMs));
                    byte[]? req;
                    try
                    {
                        req = await BridgeProtocol.ReadFrameAsync(pipe, BridgeProtocol.MaxAppFrameBytes, readTimeout.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { break; }
                    if (req is null) break;

                    var resp = await _handler(req, ct).ConfigureAwait(false);
                    await BridgeProtocol.WriteFrameAsync(pipe, resp, BridgeProtocol.MaxHostToBrowserBytes, ct).ConfigureAwait(false);
                }
            }
            catch { /* Disconnect malformed or unauthorized client cleanly. */ }
        }
    }

    /// <summary>
    /// TOCTOU-safe verification: holds the opened process handle while checking BOTH
    /// TokenIntegrityLevel &gt;= Medium AND canonical full exe path (F-S104).
    /// </summary>
    internal static bool VerifyPeerClient(SafePipeHandle pipeHandle, HashSet<string> allowedExePaths)
    {
        if (!GetNamedPipeClientProcessId(pipeHandle, out var pid) || pid == 0)
            return false;
        return VerifyProcessHandle(pid, allowedExePaths, requireMediumIntegrity: true);
    }

    internal static bool VerifyProcessHandle(uint pid, HashSet<string> allowedExePaths, bool requireMediumIntegrity)
    {
        var proc = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (proc == IntPtr.Zero) return false;
        try
        {
            if (requireMediumIntegrity && !HasAtLeastMediumIntegrity(proc))
                return false;

            var cap = 1024;
            while (cap <= 32768)
            {
                var sb = new StringBuilder(cap);
                var size = sb.Capacity;
                if (QueryFullProcessImageNameW(proc, 0, sb, ref size))
                {
                    var canonical = Path.GetFullPath(sb.ToString(0, size));
                    // Fail closed on empty allowlist (F-C06).
                    return allowedExePaths.Count > 0 && allowedExePaths.Contains(canonical);
                }
                if (Marshal.GetLastWin32Error() != 122) // ERROR_INSUFFICIENT_BUFFER
                    return false;
                cap *= 2;
            }
            return false;
        }
        finally
        {
            CloseHandle(proc);
        }
    }

    private static bool HasAtLeastMediumIntegrity(IntPtr processHandle)
    {
        if (!OpenProcessToken(processHandle, TokenQuery, out var token))
            return false;
        try
        {
            GetTokenInformation(token, TokenIntegrityLevelClass, IntPtr.Zero, 0, out var needed);
            if (needed == 0 || needed > 4096) return false;
            var buf = Marshal.AllocHGlobal((int)needed);
            try
            {
                if (!GetTokenInformation(token, TokenIntegrityLevelClass, buf, needed, out _))
                    return false;
                var sidPtr = Marshal.ReadIntPtr(buf);
                var subAuthCount = Marshal.ReadByte(GetSidSubAuthorityCount(sidPtr));
                if (subAuthCount == 0) return false;
                var rid = (uint)Marshal.ReadInt32(GetSidSubAuthority(sidPtr, (uint)(subAuthCount - 1)));
                return rid >= SecurityMandatoryMediumRid;
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }
        finally
        {
            CloseHandle(token);
        }
    }

    public static bool IsRejectRemoteClientsEnabled(SafePipeHandle handle) =>
        GetNamedPipeInfo(handle, out var flags, out _, out _, out _) && (flags & PipeRejectRemoteClients) != 0;

    public void Dispose()
    {
        _cts.Cancel();
        Task[] activeClients;
        lock (_clientsGate) activeClients = _clients.ToArray();
        try { Task.WaitAll(_workers.Concat(activeClients).ToArray(), TimeSpan.FromSeconds(2)); } catch { }
        _cts.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)] public bool bInheritHandle;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafePipeHandle CreateNamedPipeW(
        string lpName, uint dwOpenMode, uint dwPipeMode,
        uint nMaxInstances, uint nOutBufferSize, uint nInBufferSize,
        uint nDefaultTimeOut, ref SecurityAttributes lpSecurityAttributes);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string stringSecurityDescriptor, uint stringSdRevision,
        out IntPtr securityDescriptor, out uint securityDescriptorSize);

    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr hMem);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetNamedPipeInfo(SafePipeHandle pipe, out uint flags, out uint outBuf, out uint inBuf, out uint maxInst);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, int dwFlags, StringBuilder lpExeName, ref int lpdwSize);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr hObject);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool GetTokenInformation(IntPtr tokenHandle, int infoClass, IntPtr info, uint length, out uint returnLength);
    [DllImport("advapi32.dll")] private static extern IntPtr GetSidSubAuthorityCount(IntPtr pSid);
    [DllImport("advapi32.dll")] private static extern IntPtr GetSidSubAuthority(IntPtr pSid, uint nSubAuthority);
}
