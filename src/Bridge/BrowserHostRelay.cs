using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace DeskShelf.Bridge;

/// <summary>
/// Stateless Native Messaging relay (`DeskSpace.exe --browser-host`):
/// raw binary 4-byte LE stdin/stdout &lt;-&gt; hardened Named Pipe, TokenImpersonationLevel.Identification,
/// held-handle server exe path verification, exits cleanly in &lt; 500 ms on EOF.
/// </summary>
internal static class BrowserHostRelay
{
    public static int Run(string[] args, string? overridePipeName = null, HashSet<string>? allowedServerPaths = null)
    {
        using var stdin = Console.OpenStandardInput();
        using var stdout = Console.OpenStandardOutput();
        var pipeName = overridePipeName ?? PipeServer.DefaultPipeName();
        var allowed = allowedServerPaths ?? (Environment.ProcessPath is { Length: > 0 } self
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(self) }
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        return RunStreamsAsync(stdin, stdout, pipeName, allowed, CancellationToken.None).GetAwaiter().GetResult();
    }

    internal static async Task<int> RunStreamsAsync(
        Stream stdin,
        Stream stdout,
        string pipeName,
        HashSet<string> allowedServerPaths,
        CancellationToken ct)
    {
        using var writeLock = new SemaphoreSlim(1, 1);
        using var client = new NamedPipeClientStream(
            ".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
            TokenImpersonationLevel.Identification);

        try
        {
            await client.ConnectAsync(1500, ct).ConfigureAwait(false);
        }
        catch
        {
            await WriteErrorAsync(stdout, writeLock, "deskspace_offline", ct).ConfigureAwait(false);
            return 0;
        }

        if (!GetNamedPipeServerProcessId(client.SafePipeHandle, out var serverPid) ||
            !PipeServer.VerifyProcessHandle(serverPid, allowedServerPaths, requireMediumIntegrity: false))
        {
            await WriteErrorAsync(stdout, writeLock, "server_verification_failed", ct).ConfigureAwait(false);
            return 1;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var inFlight = 0;
        using var allDrained = new ManualResetEventSlim(false);
        var pumpIn = Task.Run(async () =>
        {
            try
            {
                while (!linked.IsCancellationRequested)
                {
                    // Enforce MaxAppFrameBytes BEFORE allocating so oversized frames cannot spike 64 MiB (F-C10).
                    byte[]? frame;
                    try
                    {
                        frame = await BridgeProtocol.ReadFrameAsync(stdin, BridgeProtocol.MaxAppFrameBytes, linked.Token).ConfigureAwait(false);
                    }
                    catch (InvalidDataException)
                    {
                        await WriteErrorAsync(stdout, writeLock, "frame_too_large", linked.Token).ConfigureAwait(false);
                        break;
                    }
                    if (frame is null) break;
                    Interlocked.Increment(ref inFlight);
                    allDrained.Reset();
                    try
                    {
                        await BridgeProtocol.WriteFrameAsync(client, frame, BridgeProtocol.MaxAppFrameBytes, linked.Token).ConfigureAwait(false);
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
                // Allow any in-flight reply to return before tearing down on clean stdin EOF (1500 ms cap for cold 2-vCPU CI runners; wakes immediately on reply).
                if (Volatile.Read(ref inFlight) > 0)
                    allDrained.Wait(TimeSpan.FromMilliseconds(1500), ct);
                linked.Cancel();
            }
        }, linked.Token);

        var pumpOut = Task.Run(async () =>
        {
            try
            {
                while (!linked.IsCancellationRequested)
                {
                    var resp = await BridgeProtocol.ReadFrameAsync(client, BridgeProtocol.MaxHostToBrowserBytes, linked.Token).ConfigureAwait(false);
                    if (resp is null) break;
                    await writeLock.WaitAsync(linked.Token).ConfigureAwait(false);
                    try
                    {
                        await BridgeProtocol.WriteFrameAsync(stdout, resp, BridgeProtocol.MaxHostToBrowserBytes, linked.Token).ConfigureAwait(false);
                    }
                    finally { writeLock.Release(); }
                    if (Interlocked.Decrement(ref inFlight) <= 0) allDrained.Set();
                }
            }
            catch { }
            finally { linked.Cancel(); }
        }, linked.Token);

        await Task.WhenAny(pumpIn, pumpOut).ConfigureAwait(false);
        linked.Cancel();
        try { await Task.WhenAll(pumpIn, pumpOut).WaitAsync(TimeSpan.FromMilliseconds(400)).ConfigureAwait(false); } catch { }
        return 0;
    }

    private static async Task WriteErrorAsync(Stream stdout, SemaphoreSlim writeLock, string code, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new BridgeMessage("error", Ok: false, Error: code), BridgeProtocol.JsonOptions);
        try
        {
            await writeLock.WaitAsync(ct).ConfigureAwait(false);
            try { await BridgeProtocol.WriteFrameAsync(stdout, bytes, BridgeProtocol.MaxHostToBrowserBytes, ct).ConfigureAwait(false); }
            finally { writeLock.Release(); }
        }
        catch { }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
}
