using System.Buffers;
using System.Buffers.Binary;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DeskSpaceHost;

/// <summary>
/// Standalone NativeAOT Chromium Native Messaging relay (zero WPF, zero SQLite, zero reflection).
/// Bridges binary 4-byte LE stdin/stdout &lt;-&gt; hardened per-user Named Pipe (`DeskSpace.IPC.&lt;SID&gt;.v1`).
/// Verifies server PID/canonical path via held process handle (TokenImpersonationLevel.Identification).
/// Exits cleanly in &lt; 500 ms on stdin EOF after draining any in-flight reply (&lt;= 400 ms).
/// </summary>
internal static class Program
{
    private const int MaxHostToBrowserBytes = 1024 * 1024;
    private const int MaxAppFrameBytes = 256 * 1024;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int ErrorFileNotFound = 2;
    private const int ErrorAccessDenied = 5;
    private const int ErrorInsufficientBuffer = 122;
    private const string SiblingServerName = "DeskShelf.exe";

    private static readonly byte[] ErrOffline = "{\"type\":\"error\",\"ok\":false,\"error\":\"deskspace_offline\"}"u8.ToArray();
    private static readonly byte[] ErrServerVerify = "{\"type\":\"error\",\"ok\":false,\"error\":\"server_verification_failed\"}"u8.ToArray();
    private static readonly byte[] ErrFrameTooLarge = "{\"type\":\"error\",\"ok\":false,\"error\":\"frame_too_large\"}"u8.ToArray();

    private static int Main()
    {
        var selfPath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(selfPath))
        {
            WriteErrorSync(ErrServerVerify);
            return 1;
        }

        var appDir = Path.GetDirectoryName(Path.GetFullPath(selfPath));
        if (string.IsNullOrEmpty(appDir))
        {
            WriteErrorSync(ErrServerVerify);
            return 1;
        }

        var expectedServerPath = Path.GetFullPath(Path.Combine(appDir, SiblingServerName));
        using var identity = WindowsIdentity.GetCurrent();
        var userSid = identity.User?.Value;
        if (string.IsNullOrEmpty(userSid))
        {
            WriteErrorSync(ErrOffline);
            return 0;
        }

        var pipeName = $"DeskSpace.IPC.{userSid}.v1";
        using var stdin = Console.OpenStandardInput();
        using var stdout = Console.OpenStandardOutput();
        return RunAsync(stdin, stdout, pipeName, expectedServerPath).GetAwaiter().GetResult();
    }

    private static async Task<int> RunAsync(Stream stdin, Stream stdout, string pipeName, string expectedServerPath)
    {
        using var writeLock = new SemaphoreSlim(1, 1);
        var fullPipePath = @"\\.\pipe\" + pipeName;
        // Fast-path: ERROR_FILE_NOT_FOUND returns in <1 ms when DeskShelf is offline,
        // while ERROR_PIPE_BUSY still gets the full 1500 ms connect window.
        if (!WaitNamedPipeW(fullPipePath, 0))
        {
            var err = Marshal.GetLastWin32Error();
            if (err == ErrorAccessDenied)
            {
                await WriteFrameSafeAsync(stdout, writeLock, ErrServerVerify, CancellationToken.None).ConfigureAwait(false);
                return 1;
            }
            if (err == ErrorFileNotFound)
            {
                await WriteFrameSafeAsync(stdout, writeLock, ErrOffline, CancellationToken.None).ConfigureAwait(false);
                return 0;
            }
        }

        using var client = new NamedPipeClientStream(
            ".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
            TokenImpersonationLevel.Identification);

        try
        {
            await client.ConnectAsync(1500).ConfigureAwait(false);
        }
        catch
        {
            await WriteFrameSafeAsync(stdout, writeLock, ErrOffline, CancellationToken.None).ConfigureAwait(false);
            return 0;
        }

        if (!GetNamedPipeServerProcessId(client.SafePipeHandle, out var serverPid) ||
            !VerifyServerProcess(serverPid, expectedServerPath))
        {
            await WriteFrameSafeAsync(stdout, writeLock, ErrServerVerify, CancellationToken.None).ConfigureAwait(false);
            return 1;
        }

        using var linked = new CancellationTokenSource();
        var inFlight = 0;
        using var allDrained = new ManualResetEventSlim(false);

        var pumpIn = Task.Run(async () =>
        {
            try
            {
                while (!linked.IsCancellationRequested)
                {
                    byte[]? frame;
                    try
                    {
                        frame = await ReadFrameAsync(stdin, MaxAppFrameBytes, linked.Token).ConfigureAwait(false);
                    }
                    catch (InvalidDataException)
                    {
                        await WriteFrameSafeAsync(stdout, writeLock, ErrFrameTooLarge, linked.Token).ConfigureAwait(false);
                        break;
                    }
                    if (frame is null) break;

                    Interlocked.Increment(ref inFlight);
                    allDrained.Reset();
                    try
                    {
                        await WriteFrameAsync(client, frame, MaxAppFrameBytes, linked.Token).ConfigureAwait(false);
                    }
                    catch
                    {
                        if (Interlocked.Decrement(ref inFlight) <= 0) allDrained.Set();
                        throw;
                    }
                }
            }
            catch { }
            finally
            {
                if (Volatile.Read(ref inFlight) > 0)
                {
                    try { allDrained.Wait(TimeSpan.FromMilliseconds(400), linked.Token); } catch (OperationCanceledException) { }
                }
                linked.Cancel();
            }
        });

        var pumpOut = Task.Run(async () =>
        {
            try
            {
                while (!linked.IsCancellationRequested)
                {
                    var resp = await ReadFrameAsync(client, MaxHostToBrowserBytes, linked.Token).ConfigureAwait(false);
                    if (resp is null) break;
                    await WriteFrameSafeAsync(stdout, writeLock, resp, linked.Token).ConfigureAwait(false);
                    if (Volatile.Read(ref inFlight) > 0 && Interlocked.Decrement(ref inFlight) <= 0)
                        allDrained.Set();
                }
            }
            catch { }
            finally
            {
                allDrained.Set();
                linked.Cancel();
            }
        });

        await Task.WhenAny(pumpIn, pumpOut).ConfigureAwait(false);
        linked.Cancel();
        try { await Task.WhenAll(pumpIn, pumpOut).WaitAsync(TimeSpan.FromMilliseconds(400)).ConfigureAwait(false); } catch { }
        return 0;
    }

    private static bool VerifyServerProcess(uint pid, string expectedServerPath)
    {
        if (pid == 0 || string.IsNullOrEmpty(expectedServerPath)) return false;
        var proc = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (proc == IntPtr.Zero) return false;
        try
        {
            var cap = 1024;
            while (cap <= 32768)
            {
                var sb = new StringBuilder(cap);
                var size = sb.Capacity;
                if (QueryFullProcessImageNameW(proc, 0, sb, ref size))
                {
                    var canonical = Path.GetFullPath(sb.ToString(0, size));
                    return string.Equals(canonical, expectedServerPath, StringComparison.OrdinalIgnoreCase);
                }
                if (Marshal.GetLastWin32Error() != ErrorInsufficientBuffer) return false;
                cap *= 2;
            }
            return false;
        }
        finally
        {
            CloseHandle(proc);
        }
    }

    private static async Task<byte[]?> ReadFrameAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        var lenBuf = new byte[4];
        if (!await ReadExactAsync(stream, lenBuf, ct).ConfigureAwait(false))
            return null;

        // Validate length strictly BEFORE allocating payload buffer (prevents 64 MiB spike).
        var len = BinaryPrimitives.ReadUInt32LittleEndian(lenBuf);
        if (len == 0 || len > (uint)maxBytes)
            throw new InvalidDataException();

        var payload = new byte[(int)len];
        if (!await ReadExactAsync(stream, payload, ct).ConfigureAwait(false))
            throw new EndOfStreamException();
        return payload;
    }

    private static async Task WriteFrameAsync(Stream stream, ReadOnlyMemory<byte> payload, int maxBytes, CancellationToken ct)
    {
        if (payload.Length == 0 || payload.Length > maxBytes)
            throw new InvalidDataException();

        var header = ArrayPool<byte>.Shared.Rent(4);
        try
        {
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0, 4), (uint)payload.Length);
            await stream.WriteAsync(header.AsMemory(0, 4), ct).ConfigureAwait(false);
            await stream.WriteAsync(payload, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(header);
        }
    }

    private static async Task WriteFrameSafeAsync(Stream stdout, SemaphoreSlim writeLock, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        try
        {
            await writeLock.WaitAsync(ct).ConfigureAwait(false);
            try { await WriteFrameAsync(stdout, payload, MaxHostToBrowserBytes, ct).ConfigureAwait(false); }
            finally { writeLock.Release(); }
        }
        catch { }
    }

    private static void WriteErrorSync(ReadOnlySpan<byte> payload)
    {
        try
        {
            using var stdout = Console.OpenStandardOutput();
            Span<byte> header = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)payload.Length);
            stdout.Write(header);
            stdout.Write(payload);
            stdout.Flush();
        }
        catch { }
    }

    private static async Task<bool> ReadExactAsync(Stream stream, Memory<byte> dest, CancellationToken ct)
    {
        var total = 0;
        while (total < dest.Length)
        {
            var got = await stream.ReadAsync(dest[total..], ct).ConfigureAwait(false);
            if (got == 0)
            {
                if (total == 0) return false;
                throw new EndOfStreamException();
            }
            total += got;
        }
        return true;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool WaitNamedPipeW(string lpNamedPipeName, uint nTimeOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, int dwFlags, StringBuilder lpExeName, ref int lpdwSize);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr hObject);
}
