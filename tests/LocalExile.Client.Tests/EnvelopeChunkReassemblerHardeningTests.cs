using System.Buffers.Binary;
using LocalExile.Client.Sdk.Protocol;
using Xunit;

namespace LocalExile.Client.Tests;

public sealed class EnvelopeChunkReassemblerHardeningTests
{
    [Fact]
    public void TryProcessFrame_ZeroLenMaxTotalChunksAmplification_RejectedWithTinyAllocation()
    {
        var reassembler = new EnvelopeChunkReassembler(maxConcurrentTransfers: 64);
        byte[] header = new byte[MessageCodec.ChunkHeaderBytes];
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(0, 4), MessageCodec.ChunkMagic);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(4, 2), MessageCodec.ChunkFormatVersion);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(10, 2), 0); // chunkIndex
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(12, 2), ushort.MaxValue); // totalChunks = 65535
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(14, 4), MessageCodec.MaxChunkedPayloadBytes);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(18, 4), 0); // chunkLen = 0

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (uint id = 1; id <= 64; id++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(6, 4), id);
            bool completed = reassembler.TryProcessFrame(header, out ModEnvelope? env);
            Assert.False(completed);
            Assert.Null(env);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, reassembler.PendingTransferCount);
        Assert.True(allocated < 64 * 1024, $"Expected < 64 KiB allocation, got {allocated} bytes.");
    }

    [Fact]
    public void TryProcessFrame_TotalChunksExceedingTotalBytes_IsRejected()
    {
        var reassembler = new EnvelopeChunkReassembler();
        byte[] frame = new byte[MessageCodec.ChunkHeaderBytes + 1];
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(0, 4), MessageCodec.ChunkMagic);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4, 2), MessageCodec.ChunkFormatVersion);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(6, 4), 99);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(10, 2), 0);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(12, 2), 10); // totalChunks = 10
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(14, 4), 5); // totalBytes = 5
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(18, 4), 1); // chunkLen = 1

        Assert.False(reassembler.TryProcessFrame(frame, out _));
        Assert.Equal(0, reassembler.PendingTransferCount);
    }

    [Fact]
    public void TryProcessFrame_AggregateByteBudget_EvictsOldTransfersAndReassemblesValidFrames()
    {
        var reassembler = new EnvelopeChunkReassembler(
            maxConcurrentTransfers: 64,
            staleTransferTimeout: TimeSpan.FromSeconds(30),
            maxTotalBufferedBytes: 512);

        // Buffer 300 bytes in transfer 1 (incomplete, within 512-byte budget).
        byte[] staleChunk = BuildRawChunk(
            transferId: 1, chunkIndex: 0, totalChunks: 2, totalBytes: 400, payloadLen: 300);
        Assert.False(reassembler.TryProcessFrame(staleChunk, out _));
        Assert.Equal(1, reassembler.PendingTransferCount);

        // Send a valid multi-chunk envelope exceeding remaining 212 bytes, evicting transfer 1.
        var original = new ModEnvelope("test-mod", "ping", new string('a', 300));
        IReadOnlyList<byte[]> chunks = MessageCodec.EncodeChunkedFrames(
            original,
            maxSingleFrameBytes: 120,
            maxChunkSliceBytes: 120,
            transferId: 2);
        Assert.True(chunks.Count >= 3);

        ModEnvelope? reassembled = null;
        for (int i = 0; i < chunks.Count; i++)
        {
            bool done = reassembler.TryProcessFrame(chunks[i], out ModEnvelope? env);
            if (i < chunks.Count - 1)
            {
                Assert.False(done);
            }
            else
            {
                Assert.True(done);
                reassembled = env;
            }
        }

        Assert.NotNull(reassembled);
        Assert.Equal(original.Channel, reassembled!.Channel);
        Assert.Equal(original.MessageType, reassembled.MessageType);
        Assert.Equal(original.PayloadJson, reassembled.PayloadJson);
        Assert.Equal(0, reassembler.PendingTransferCount);
    }

    [Fact]
    public void TryProcessFrame_TotalBytesExceedingMaxTotalBufferedBytes_RejectedImmediately()
    {
        var reassembler = new EnvelopeChunkReassembler(
            maxConcurrentTransfers: 64,
            staleTransferTimeout: TimeSpan.FromSeconds(30),
            maxTotalBufferedBytes: 512);

        byte[] chunk = BuildRawChunk(
            transferId: 7, chunkIndex: 0, totalChunks: 6, totalBytes: 600, payloadLen: 100);
        Assert.False(reassembler.TryProcessFrame(chunk, out ModEnvelope? env));
        Assert.Null(env);
        Assert.Equal(0, reassembler.PendingTransferCount);
    }

    [Fact]
    public void TryProcessFrame_MaxTotalBufferedBytesLongMax_DoesNotOverflow()
    {
        var reassembler = new EnvelopeChunkReassembler(
            maxConcurrentTransfers: 64,
            staleTransferTimeout: TimeSpan.FromSeconds(30),
            maxTotalBufferedBytes: long.MaxValue);

        var original = new ModEnvelope("overflow-mod", "ping", new string('z', 256));
        IReadOnlyList<byte[]> chunks = MessageCodec.EncodeChunkedFrames(
            original,
            maxSingleFrameBytes: 120,
            maxChunkSliceBytes: 120,
            transferId: 11);

        ModEnvelope? reassembled = null;
        foreach (byte[] chunk in chunks)
        {
            if (reassembler.TryProcessFrame(chunk, out ModEnvelope? env))
            {
                reassembled = env;
            }
        }

        Assert.NotNull(reassembled);
        Assert.Equal(original.PayloadJson, reassembled!.PayloadJson);
        Assert.Equal(0, reassembler.PendingTransferCount);
    }

    [Fact]
    public void TryProcessFrame_MalformedTransferExceedingDeclaredTotalBytes_DoesNotEvictValidConcurrentTransfer()
    {
        var reassembler = new EnvelopeChunkReassembler(
            maxConcurrentTransfers: 64,
            staleTransferTimeout: TimeSpan.FromSeconds(30),
            maxTotalBufferedBytes: 512);

        // Start a valid multi-chunk transfer and buffer its first chunk (~120 bytes).
        var original = new ModEnvelope("valid-mod", "ping", new string('v', 180));
        IReadOnlyList<byte[]> validChunks = MessageCodec.EncodeChunkedFrames(
            original,
            maxSingleFrameBytes: 120,
            maxChunkSliceBytes: 120,
            transferId: 1);
        Assert.True(validChunks.Count >= 2);
        Assert.False(reassembler.TryProcessFrame(validChunks[0], out _));
        Assert.Equal(1, reassembler.PendingTransferCount);

        // Buffer chunk 0 of a malformed transfer (declares totalBytes=250, sends 200 bytes first).
        byte[] badChunk0 = BuildRawChunk(
            transferId: 2, chunkIndex: 0, totalChunks: 2, totalBytes: 250, payloadLen: 200);
        Assert.False(reassembler.TryProcessFrame(badChunk0, out _));
        Assert.Equal(2, reassembler.PendingTransferCount);

        // Chunk 1 sends 200 bytes (exceeds remaining declared totalBytes=50 AND exceeds remaining 512-byte global budget).
        // Must be rejected and removed BEFORE the eviction loop so transfer 1 is preserved.
        byte[] badChunk1 = BuildRawChunk(
            transferId: 2, chunkIndex: 1, totalChunks: 2, totalBytes: 250, payloadLen: 200);
        Assert.False(reassembler.TryProcessFrame(badChunk1, out ModEnvelope? badEnv));
        Assert.Null(badEnv);
        Assert.Equal(1, reassembler.PendingTransferCount);

        // Complete the valid concurrent transfer and verify it was never evicted.
        ModEnvelope? reassembled = null;
        for (int i = 1; i < validChunks.Count; i++)
        {
            if (reassembler.TryProcessFrame(validChunks[i], out ModEnvelope? env))
            {
                reassembled = env;
            }
        }

        Assert.NotNull(reassembled);
        Assert.Equal(original.Channel, reassembled!.Channel);
        Assert.Equal(original.MessageType, reassembled.MessageType);
        Assert.Equal(original.PayloadJson, reassembled.PayloadJson);
        Assert.Equal(0, reassembler.PendingTransferCount);
    }

    private static byte[] BuildRawChunk(
        uint transferId,
        ushort chunkIndex,
        ushort totalChunks,
        uint totalBytes,
        int payloadLen)
    {
        byte[] frame = new byte[MessageCodec.ChunkHeaderBytes + payloadLen];
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(0, 4), MessageCodec.ChunkMagic);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4, 2), MessageCodec.ChunkFormatVersion);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(6, 4), transferId);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(10, 2), chunkIndex);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(12, 2), totalChunks);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(14, 4), totalBytes);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(18, 4), (uint)payloadLen);
        return frame;
    }
}
