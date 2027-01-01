using System.Buffers;
using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeskShelf.Bridge;

/// <summary>
/// Versioned JSON protocol &amp; strict binary 4-byte LE framing helpers for Chromium Native Messaging
/// and DeskSpace Named Pipe IPC (1 MiB stdout / 64 MiB stdin / 256 KiB app-level frame caps).
/// </summary>
internal static class BridgeProtocol
{
    public const string HostName = "com.deskspace.host";
    public const int ProtocolVersion = 1;
    public const int MaxHostToBrowserBytes = 1024 * 1024;          // Strict 1 MiB Chrome stdout cap
    public const int MaxBrowserToHostBytes = 64 * 1024 * 1024;     // Strict 64 MiB Chrome stdin cap
    public const int MaxAppFrameBytes = 256 * 1024;                // 256 KiB DeskSpace DoS guard (F-U06, F-S104)

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>Reads one 4-byte LE length-prefixed UTF-8 frame. Returns null on clean EOF.</summary>
    public static async Task<byte[]?> ReadFrameAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        var lenBuf = new byte[4];
        if (!await ReadExactAsync(stream, lenBuf, ct).ConfigureAwait(false))
            return null;

        var len = BinaryPrimitives.ReadUInt32LittleEndian(lenBuf);
        if (len == 0 || len > (uint)maxBytes)
            throw new InvalidDataException($"Invalid IPC frame length {len} (allowed 1..{maxBytes}).");

        var payload = new byte[(int)len];
        if (!await ReadExactAsync(stream, payload, ct).ConfigureAwait(false))
            throw new EndOfStreamException("Truncated IPC frame payload.");
        return payload;
    }

    public static async Task WriteFrameAsync(Stream stream, ReadOnlyMemory<byte> payload, int maxBytes, CancellationToken ct)
    {
        if (payload.Length == 0 || payload.Length > maxBytes)
            throw new InvalidDataException($"Outbound IPC frame length {payload.Length} exceeds cap (1..{maxBytes}).");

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

    private static async Task<bool> ReadExactAsync(Stream stream, Memory<byte> dest, CancellationToken ct)
    {
        var total = 0;
        while (total < dest.Length)
        {
            var got = await stream.ReadAsync(dest[total..], ct).ConfigureAwait(false);
            if (got == 0)
            {
                if (total == 0) return false;
                throw new EndOfStreamException("Unexpected EOF mid-frame.");
            }
            total += got;
        }
        return true;
    }
}

internal sealed record BridgeMessage(
    string Type,
    string? RequestId = null,
    int? ProtocolVersion = null,
    bool? Ok = null,
    string? Error = null,
    bool? Paused = null,
    string? Browser = null,
    string? DeskspaceVersion = null,
    JsonElement? Payload = null);
