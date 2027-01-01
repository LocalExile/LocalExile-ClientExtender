using System.Buffers.Binary;
using System.Collections.Concurrent;

namespace LocalExile.Client.ServerBridge;

/// <summary>
/// Decoded single <c>NMCK</c> binary chunk frame used to transparently transport <c>NMOD</c> envelopes
/// larger than the 3.29 client's 65,535-byte ruleset packet ceiling (or chat fallback line limits).
/// </summary>
/// <param name="Version">Chunk wire format version (currently <c>1</c>).</param>
/// <param name="TransferId">Sender-assigned non-zero transfer identifier grouping all chunks of one envelope.</param>
/// <param name="ChunkIndex">Zero-based index of this chunk (<c>0 &lt;= ChunkIndex &lt; TotalChunks</c>).</param>
/// <param name="TotalChunks">Total number of chunks in the transfer (<c>&gt;= 1</c>).</param>
/// <param name="TotalBytes">Exact total byte length of the reassembled <c>NMOD</c> envelope.</param>
/// <param name="Data">Payload slice carried by this chunk.</param>
public readonly record struct ServerBridgeChunkFrame(
    ushort Version,
    uint TransferId,
    ushort ChunkIndex,
    ushort TotalChunks,
    uint TotalBytes,
    ReadOnlyMemory<byte> Data);

/// <summary>
/// Binary and chat-fallback codec for <c>NMCK</c> multi-frame envelope chunking (LECE 1.6.0).
/// Wire layout (22-byte big-endian header + payload):
/// <c>[u32 magic="NMCK"][u16 version=1][u32 transferId][u16 chunkIndex][u16 totalChunks][u32 totalBytes][u32 chunkLen][byte[chunkLen]]</c>.
/// </summary>
public static class ServerBridgeChunkCodec
{
    /// <summary>4-byte ASCII magic header (<c>NMCK</c>) identifying a chunked envelope frame.</summary>
    public const uint ChunkMagic = 0x4E4D434Bu;

    /// <summary>Current <c>NMCK</c> wire version.</summary>
    public const ushort ChunkVersion = 1;

    /// <summary>Fixed byte size of the <c>NMCK</c> binary header preceding chunk payload bytes.</summary>
    public const int HeaderBytes = 22;

    /// <summary>Default maximum payload bytes carried per <c>HostRuleset</c> (<c>0x02C9</c>/<c>0x02CA</c>) chunk frame.</summary>
    public const int DefaultHostRulesetChunkPayloadBytes = 60_000;

    /// <summary>Default maximum raw payload bytes carried per <c>ChatFallback</c> chunk frame (fits under 2,048-char chat cap after Base64).</summary>
    public const int DefaultChatFallbackChunkPayloadBytes = 1_200;

    /// <summary>Maximum allowed payload bytes inside a single ruleset chunk frame (<c>65535 - 22 = 65513</c>).</summary>
    public const int MaxRulesetChunkPayloadBytes = Sdk.Protocol.MessageCodec.MaxRulesetPayloadBytes - HeaderBytes;

    /// <summary>Default maximum total reassembled envelope size (16 MiB) guarding against memory exhaustion.</summary>
    public const int DefaultMaxReassembledBytes = 16 * 1024 * 1024;

    /// <summary>Server-to-client chat prefix carrying a Base64-encoded <c>NMCK</c> chunk frame.</summary>
    public const string ServerChatChunkPrefix = "##NM chk ";

    /// <summary>Client-to-server chat command prefix carrying a Base64-encoded <c>NMCK</c> chunk frame.</summary>
    public const string ClientChatChunkPrefix = "/nm chk ";

    /// <summary>Returns <c>true</c> if <paramref name="frame"/> starts with the 4-byte <c>NMCK</c> magic header.</summary>
    public static bool IsChunkFrame(ReadOnlySpan<byte> frame) =>
        frame.Length >= 4 && BinaryPrimitives.ReadUInt32BigEndian(frame[..4]) == ChunkMagic;

    /// <summary>
    /// Splits a raw encoded <c>NMOD</c> envelope byte buffer into one or more <c>NMCK</c> binary chunk frames,
    /// each carrying at most <paramref name="maxChunkPayloadBytes"/> payload bytes.
    /// </summary>
    public static byte[][] SplitEnvelopeBytes(
        ReadOnlySpan<byte> encodedEnvelope,
        uint transferId,
        int maxChunkPayloadBytes = DefaultHostRulesetChunkPayloadBytes)
    {
        if (encodedEnvelope.IsEmpty)
        {
            throw new ArgumentException("Encoded envelope must not be empty.", nameof(encodedEnvelope));
        }

        if (transferId == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(transferId), "TransferId must be non-zero.");
        }

        if (maxChunkPayloadBytes <= 0 || maxChunkPayloadBytes > MaxRulesetChunkPayloadBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxChunkPayloadBytes),
                $"Chunk payload size must be in range 1..{MaxRulesetChunkPayloadBytes}.");
        }

        int totalChunks = checked((int)(((long)encodedEnvelope.Length + maxChunkPayloadBytes - 1) / maxChunkPayloadBytes));
        if (totalChunks > ushort.MaxValue)
        {
            throw new ArgumentException(
                $"Envelope ({encodedEnvelope.Length} bytes) requires {totalChunks} chunks at {maxChunkPayloadBytes} B/chunk, exceeding maximum {ushort.MaxValue}.",
                nameof(encodedEnvelope));
        }

        var frames = new byte[totalChunks][];
        int offset = 0;
        for (int i = 0; i < totalChunks; i++)
        {
            int sliceLen = Math.Min(maxChunkPayloadBytes, encodedEnvelope.Length - offset);
            frames[i] = EncodeChunkFrame(
                transferId,
                (ushort)i,
                (ushort)totalChunks,
                (uint)encodedEnvelope.Length,
                encodedEnvelope.Slice(offset, sliceLen));
            offset += sliceLen;
        }

        return frames;
    }

    /// <summary>Encodes a single <c>NMCK</c> binary chunk frame.</summary>
    public static byte[] EncodeChunkFrame(
        uint transferId,
        ushort chunkIndex,
        ushort totalChunks,
        uint totalBytes,
        ReadOnlySpan<byte> chunkData)
    {
        if (transferId == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(transferId), "TransferId must be non-zero.");
        }

        if (totalChunks == 0 || chunkIndex >= totalChunks)
        {
            throw new ArgumentOutOfRangeException(nameof(chunkIndex), $"ChunkIndex {chunkIndex} out of range for TotalChunks {totalChunks}.");
        }

        byte[] buffer = new byte[HeaderBytes + chunkData.Length];
        Span<byte> span = buffer;
        BinaryPrimitives.WriteUInt32BigEndian(span.Slice(0, 4), ChunkMagic);
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(4, 2), ChunkVersion);
        BinaryPrimitives.WriteUInt32BigEndian(span.Slice(6, 4), transferId);
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(10, 2), chunkIndex);
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(12, 2), totalChunks);
        BinaryPrimitives.WriteUInt32BigEndian(span.Slice(14, 4), totalBytes);
        BinaryPrimitives.WriteUInt32BigEndian(span.Slice(18, 4), (uint)chunkData.Length);
        chunkData.CopyTo(span.Slice(HeaderBytes));
        return buffer;
    }

    /// <summary>Attempts to decode an <c>NMCK</c> binary chunk frame with strict bounds validation.</summary>
    public static bool TryDecodeChunkFrame(
        ReadOnlyMemory<byte> frame,
        out ServerBridgeChunkFrame chunk,
        int maxReassembledBytes = DefaultMaxReassembledBytes)
    {
        chunk = default;
        if (frame.Length < HeaderBytes)
        {
            return false;
        }

        ReadOnlySpan<byte> span = frame.Span;
        uint magic = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(0, 4));
        if (magic != ChunkMagic)
        {
            return false;
        }

        ushort version = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(4, 2));
        if (version != ChunkVersion)
        {
            return false;
        }

        uint transferId = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(6, 4));
        ushort chunkIndex = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(10, 2));
        ushort totalChunks = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(12, 2));
        uint totalBytes = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(14, 4));
        uint chunkLen = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(18, 4));

        if (transferId == 0 ||
            totalChunks == 0 ||
            chunkIndex >= totalChunks ||
            totalBytes == 0 ||
            totalBytes > (uint)maxReassembledBytes ||
            totalChunks > totalBytes ||
            chunkLen == 0 ||
            chunkLen > totalBytes ||
            HeaderBytes + (long)chunkLen > frame.Length)
        {
            return false;
        }

        chunk = new ServerBridgeChunkFrame(
            version,
            transferId,
            chunkIndex,
            totalChunks,
            totalBytes,
            frame.Slice(HeaderBytes, (int)chunkLen));
        return true;
    }

    /// <summary>Encodes an <c>NMCK</c> binary chunk frame into an S→C chat fallback line (<c>##NM chk &lt;base64&gt;</c>).</summary>
    public static string EncodeServerChatChunk(ReadOnlySpan<byte> chunkFrame) =>
        $"{ServerChatChunkPrefix}{Convert.ToBase64String(chunkFrame)}";

    /// <summary>Attempts to decode an S→C chat fallback chunk line (<c>##NM chk &lt;base64&gt;</c>).</summary>
    public static bool TryDecodeServerChatChunk(string chatLine, out byte[] chunkFrame)
    {
        chunkFrame = [];
        if (string.IsNullOrEmpty(chatLine) || !chatLine.StartsWith(ServerChatChunkPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        return TryDecodeBase64Chunk(chatLine[ServerChatChunkPrefix.Length..].Trim(), out chunkFrame);
    }

    /// <summary>Encodes an <c>NMCK</c> binary chunk frame into a C→S chat fallback command (<c>/nm chk &lt;base64&gt;</c>).</summary>
    public static string EncodeClientChatChunk(ReadOnlySpan<byte> chunkFrame) =>
        $"{ClientChatChunkPrefix}{Convert.ToBase64String(chunkFrame)}";

    /// <summary>Attempts to decode a C→S chat fallback chunk command (<c>/nm chk &lt;base64&gt;</c>).</summary>
    public static bool TryDecodeClientChatChunk(string commandLine, out byte[] chunkFrame)
    {
        chunkFrame = [];
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return false;
        }

        string trimmed = commandLine.Trim();
        if (!trimmed.StartsWith(ClientChatChunkPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return TryDecodeBase64Chunk(trimmed[ClientChatChunkPrefix.Length..].Trim(), out chunkFrame);
    }

    private static bool TryDecodeBase64Chunk(string base64, out byte[] chunkFrame)
    {
        chunkFrame = [];
        if (string.IsNullOrWhiteSpace(base64))
        {
            return false;
        }

        try
        {
            byte[] decoded = Convert.FromBase64String(base64);
            if (!IsChunkFrame(decoded))
            {
                return false;
            }

            chunkFrame = decoded;
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

/// <summary>
/// Thread-safe, bounded, out-of-order-tolerant reassembler for incoming <c>NMCK</c> chunk frames scoped to one session.
/// Guards against memory exhaustion via configurable max transfer size, concurrent transfer cap, and stale transfer expiration.
/// </summary>
public sealed class ServerBridgeChunkReassembler
{
    /// <summary>Default maximum number of concurrent incomplete chunked transfers tracked per session.</summary>
    public const int DefaultMaxPendingTransfers = 128;

    /// <summary>Default aggregate byte cap across all buffered incomplete transfers per session (64 MiB).</summary>
    public const long DefaultMaxTotalBufferedBytes = 64L * 1024 * 1024;

    /// <summary>Default time-to-live after which incomplete transfers are evicted.</summary>
    public static readonly TimeSpan DefaultTransferTimeout = TimeSpan.FromSeconds(30);

    private sealed class TransferState(ushort totalChunks, int totalBytes, long createdTicks)
    {
        public ushort TotalChunks { get; } = totalChunks;
        public int TotalBytes { get; } = totalBytes;
        public Dictionary<ushort, byte[]> Chunks { get; } = [];
        public int ReceivedCount;
        public long ReceivedBytes;
        public long LastUpdatedTicks = createdTicks;
    }

    private readonly ConcurrentDictionary<uint, TransferState> _transfers = [];
    private readonly int _maxReassembledBytes;
    private readonly int _maxPendingTransfers;
    private readonly long _maxTotalBufferedBytes;
    private readonly TimeSpan _transferTimeout;
    private readonly Func<long> _utcTicksProvider;
    private long _totalBufferedBytes;
    private readonly Lock _gate = new();

    /// <summary>Number of incomplete transfers currently buffered.</summary>
    public int PendingTransferCount => _transfers.Count;

    /// <summary>Creates a new <see cref="ServerBridgeChunkReassembler"/>.</summary>
    public ServerBridgeChunkReassembler(
        int maxReassembledBytes = ServerBridgeChunkCodec.DefaultMaxReassembledBytes,
        int maxPendingTransfers = DefaultMaxPendingTransfers,
        TimeSpan? transferTimeout = null,
        Func<long>? utcTicksProvider = null)
    {
        if (maxReassembledBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxReassembledBytes), "maxReassembledBytes must be positive.");
        }

        if (maxPendingTransfers <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxPendingTransfers), "maxPendingTransfers must be positive.");
        }

        if (transferTimeout.HasValue && transferTimeout.Value <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(transferTimeout), "transferTimeout must be positive.");
        }

        _maxReassembledBytes = maxReassembledBytes;
        _maxPendingTransfers = maxPendingTransfers;
        _maxTotalBufferedBytes = Math.Max(DefaultMaxTotalBufferedBytes, maxReassembledBytes);
        _transferTimeout = transferTimeout ?? DefaultTransferTimeout;
        _utcTicksProvider = utcTicksProvider ?? (() => DateTime.UtcNow.Ticks);
    }

    /// <summary>
    /// Feeds a raw <c>NMCK</c> binary frame into the reassembler.
    /// Returns <c>true</c> if the frame was a valid chunk (whether still incomplete or now complete).
    /// When the final missing chunk arrives, <paramref name="completeEnvelopeBytes"/> receives the reassembled <c>NMOD</c> bytes.
    /// </summary>
    public bool TryFeedChunk(ReadOnlyMemory<byte> rawFrame, out byte[]? completeEnvelopeBytes)
    {
        completeEnvelopeBytes = null;
        if (!ServerBridgeChunkCodec.TryDecodeChunkFrame(rawFrame, out ServerBridgeChunkFrame frame, _maxReassembledBytes))
        {
            return false;
        }

        long nowTicks = _utcTicksProvider();
        lock (_gate)
        {
            PruneExpiredLocked(nowTicks);

            bool isNew = false;
            if (!_transfers.TryGetValue(frame.TransferId, out TransferState? state))
            {
                if (_transfers.Count >= _maxPendingTransfers)
                {
                    return false;
                }

                state = new TransferState(frame.TotalChunks, (int)frame.TotalBytes, nowTicks);
                _transfers[frame.TransferId] = state;
                isNew = true;
            }
            else if (state.TotalChunks != frame.TotalChunks || state.TotalBytes != (int)frame.TotalBytes)
            {
                // Conflicting metadata for the same TransferId -> drop corrupted transfer.
                _totalBufferedBytes = Math.Max(0, _totalBufferedBytes - state.ReceivedBytes);
                _transfers.TryRemove(frame.TransferId, out _);
                return false;
            }

            if (state.Chunks.TryGetValue(frame.ChunkIndex, out byte[]? existing))
            {
                // Duplicate chunk: accept idempotently if length matches; do not extend expiry.
                return existing.Length == frame.Data.Length;
            }

            if (state.ReceivedBytes + frame.Data.Length > state.TotalBytes)
            {
                _totalBufferedBytes = Math.Max(0, _totalBufferedBytes - state.ReceivedBytes);
                _transfers.TryRemove(frame.TransferId, out _);
                return false;
            }

            if (_totalBufferedBytes + frame.Data.Length > _maxTotalBufferedBytes)
            {
                if (isNew)
                {
                    _transfers.TryRemove(frame.TransferId, out _);
                }

                return false;
            }

            state.LastUpdatedTicks = nowTicks;
            state.Chunks[frame.ChunkIndex] = frame.Data.ToArray();
            state.ReceivedCount++;
            state.ReceivedBytes += frame.Data.Length;
            _totalBufferedBytes += frame.Data.Length;

            if (state.ReceivedCount < state.TotalChunks)
            {
                return true;
            }

            _totalBufferedBytes = Math.Max(0, _totalBufferedBytes - state.ReceivedBytes);
            _transfers.TryRemove(frame.TransferId, out _);
            if (state.ReceivedBytes != state.TotalBytes)
            {
                return false;
            }

            byte[] reassembled = new byte[state.TotalBytes];
            int writeOffset = 0;
            for (ushort i = 0; i < state.TotalChunks; i++)
            {
                byte[] part = state.Chunks[i];
                Buffer.BlockCopy(part, 0, reassembled, writeOffset, part.Length);
                writeOffset += part.Length;
            }

            completeEnvelopeBytes = reassembled;
            return true;
        }
    }

    /// <summary>Evicts any incomplete transfers older than the configured timeout.</summary>
    public int PruneExpired()
    {
        lock (_gate)
        {
            return PruneExpiredLocked(_utcTicksProvider());
        }
    }

    /// <summary>Clears all buffered incomplete transfers.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _transfers.Clear();
            _totalBufferedBytes = 0;
        }
    }

    private int PruneExpiredLocked(long nowTicks)
    {
        long cutoff = nowTicks - _transferTimeout.Ticks;
        int removed = 0;
        foreach (KeyValuePair<uint, TransferState> kv in _transfers)
        {
            if (kv.Value.LastUpdatedTicks < cutoff && _transfers.TryRemove(kv.Key, out TransferState? expired))
            {
                _totalBufferedBytes = Math.Max(0, _totalBufferedBytes - expired.ReceivedBytes);
                removed++;
            }
        }

        return removed;
    }
}
