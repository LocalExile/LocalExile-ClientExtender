using System.Buffers.Binary;
using System.Text;
using LocalExile.Client.AssetPipeline.Dat64;
using Xunit;

namespace LocalExile.Client.AssetPipeline.Tests;

public sealed class Bundles2ReaderSecurityTests
{
    [Fact]
    public void OpenFromLoader_RejectsDirectoryCountInt32OverflowWithoutOom()
    {
        // dirCount = 107_374_183 => unchecked (dirCount * 20) wraps to -2_147_483_636.
        byte[] indexContent = new byte[12];
        BinaryPrimitives.WriteInt32LittleEndian(indexContent.AsSpan(0, 4), 0); // bundleCount
        BinaryPrimitives.WriteInt32LittleEndian(indexContent.AsSpan(4, 4), 0); // fileCount
        BinaryPrimitives.WriteInt32LittleEndian(indexContent.AsSpan(8, 4), 107_374_183); // dirCount

        byte[] bundle = WrapUncompressedBundle(indexContent);
        Assert.Throws<InvalidDataException>(() => Bundles2Reader.OpenFromLoader(bundle, _ => null));
    }

    [Fact]
    public void OpenFromLoader_RejectsHugeBundleCountAndFileCountWithoutOom()
    {
        byte[] hugeBundles = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(hugeBundles.AsSpan(0, 4), int.MaxValue);
        Assert.Throws<InvalidDataException>(
            () => Bundles2Reader.OpenFromLoader(WrapUncompressedBundle(hugeBundles), _ => null));

        byte[] hugeFiles = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(hugeFiles.AsSpan(0, 4), 0);
        BinaryPrimitives.WriteInt32LittleEndian(hugeFiles.AsSpan(4, 4), int.MaxValue);
        Assert.Throws<InvalidDataException>(
            () => Bundles2Reader.OpenFromLoader(WrapUncompressedBundle(hugeFiles), _ => null));
    }

    [Theory]
    [InlineData("../../outside")]
    [InlineData("sub/../../outside")]
    [InlineData("/abs/bundle")]
    [InlineData("\\abs\\bundle")]
    [InlineData("C:evil")]
    [InlineData("bad\0name")]
    public void OpenFromLoader_RejectsPathTraversalAndInvalidBundleNames(string maliciousName)
    {
        byte[] nameBytes = Encoding.UTF8.GetBytes(maliciousName);
        byte[] indexContent = new byte[4 + 4 + nameBytes.Length + 4 + 4];
        int off = 0;
        BinaryPrimitives.WriteInt32LittleEndian(indexContent.AsSpan(off, 4), 1); // bundleCount
        off += 4;
        BinaryPrimitives.WriteInt32LittleEndian(indexContent.AsSpan(off, 4), nameBytes.Length);
        off += 4;
        nameBytes.CopyTo(indexContent, off);
        off += nameBytes.Length;
        BinaryPrimitives.WriteInt32LittleEndian(indexContent.AsSpan(off, 4), 16); // uncompressedSize
        off += 4;
        BinaryPrimitives.WriteInt32LittleEndian(indexContent.AsSpan(off, 4), 0); // fileCount

        byte[] bundle = WrapUncompressedBundle(indexContent);
        Assert.Throws<InvalidDataException>(() => Bundles2Reader.OpenFromLoader(bundle, _ => null));
    }

    [Fact]
    public void Open_ValidSyntheticBundle_ReadsFileCleanly()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"b2-sec-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(tempRoot, "Bundles2"));
        try
        {
            byte[] payload = "hello bundles2"u8.ToArray();
            byte[] dataBundle = WrapUncompressedBundle(payload);
            File.WriteAllBytes(Path.Combine(tempRoot, "Bundles2", "test.bundle.bin"), dataBundle);

            const string vpath = "Data/Test.txt";
            ulong hash = PoeHashing.HashBundlePath(vpath);
            byte[] nameBytes = Encoding.UTF8.GetBytes("test");
            byte[] indexContent = new byte[4 + 4 + nameBytes.Length + 4 + 4 + 20];
            int off = 0;
            BinaryPrimitives.WriteInt32LittleEndian(indexContent.AsSpan(off, 4), 1);
            off += 4;
            BinaryPrimitives.WriteInt32LittleEndian(indexContent.AsSpan(off, 4), nameBytes.Length);
            off += 4;
            nameBytes.CopyTo(indexContent, off);
            off += nameBytes.Length;
            BinaryPrimitives.WriteInt32LittleEndian(indexContent.AsSpan(off, 4), payload.Length);
            off += 4;
            BinaryPrimitives.WriteInt32LittleEndian(indexContent.AsSpan(off, 4), 1); // fileCount
            off += 4;
            BinaryPrimitives.WriteUInt64LittleEndian(indexContent.AsSpan(off, 8), hash);
            BinaryPrimitives.WriteInt32LittleEndian(indexContent.AsSpan(off + 8, 4), 0); // bundleIdx
            BinaryPrimitives.WriteInt32LittleEndian(indexContent.AsSpan(off + 12, 4), 0); // fileOffset
            BinaryPrimitives.WriteInt32LittleEndian(indexContent.AsSpan(off + 16, 4), payload.Length);

            File.WriteAllBytes(
                Path.Combine(tempRoot, "Bundles2", "_.index.bin"),
                WrapUncompressedBundle(indexContent));

            using var reader = Bundles2Reader.Open(tempRoot);
            Assert.Equal(1, reader.BundleCount);
            Assert.Equal(1, reader.FileCount);
            Assert.True(reader.FileExists(vpath));
            Assert.Equal(payload, reader.ReadFile(vpath));
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void ListPaths_DirectoryStartPlusSizeInt32Overflow_SkipsEntryCleanly()
    {
        // Directory entry with start = int.MaxValue - 2 and size = 100 wraps unchecked int32 addition.
        byte[] pathTableBundle = WrapUncompressedBundle(new byte[16]);
        byte[] indexContent = new byte[12 + 20 + pathTableBundle.Length];
        BinaryPrimitives.WriteInt32LittleEndian(indexContent.AsSpan(0, 4), 0); // bundleCount
        BinaryPrimitives.WriteInt32LittleEndian(indexContent.AsSpan(4, 4), 0); // fileCount
        BinaryPrimitives.WriteInt32LittleEndian(indexContent.AsSpan(8, 4), 1); // dirCount
        BinaryPrimitives.WriteInt32LittleEndian(indexContent.AsSpan(12 + 8, 4), int.MaxValue - 2); // start
        BinaryPrimitives.WriteInt32LittleEndian(indexContent.AsSpan(12 + 12, 4), 100); // size
        pathTableBundle.CopyTo(indexContent, 32);

        using var reader = Bundles2Reader.OpenFromLoader(WrapUncompressedBundle(indexContent), _ => null);
        Assert.Empty(reader.ListPaths());
    }

    [Fact]
    public void ReadFile_BundleHeaderDecompressedSizeAboveMaxSliceBytes_ReadsValidSlice()
    {
        const int totalDecompressed = 480_000_000; // ~458 MiB, comparable to stock PoE 3.29.3 bundles
        const int granularity = 4096;
        byte[] payload = "stock-329-slice!"u8.ToArray();
        byte[] largeHeaderBundle = BuildLargeHeaderSyntheticBundle(totalDecompressed, granularity, payload);

        const string vpath = "Art/Models/Test.fmt";
        byte[] indexBundle = BuildSingleFileIndexBundle("large", totalDecompressed, vpath, 0, payload.Length);

        using var reader = Bundles2Reader.OpenFromLoader(indexBundle, _ => largeHeaderBundle);
        Assert.Equal(payload, reader.ReadFile(vpath));
    }

    [Fact]
    public void ReadFile_BundleHeaderDecompressedSizeAboveMaxBundleCap_IsRejected()
    {
        byte[] payload = "too-big"u8.ToArray();
        byte[] oversizedBundle = new byte[64 + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(oversizedBundle.AsSpan(0, 4), int.MaxValue);
        BinaryPrimitives.WriteInt32LittleEndian(oversizedBundle.AsSpan(36, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(oversizedBundle.AsSpan(40, 4), payload.Length);
        BinaryPrimitives.WriteInt32LittleEndian(oversizedBundle.AsSpan(60, 4), payload.Length);
        payload.CopyTo(oversizedBundle, 64);

        const string vpath = "Art/Models/TooBig.fmt";
        byte[] indexBundle = BuildSingleFileIndexBundle("huge", payload.Length, vpath, 0, payload.Length);

        using var reader = Bundles2Reader.OpenFromLoader(indexBundle, _ => oversizedBundle);
        Assert.Throws<InvalidDataException>(() => reader.ReadFile(vpath));
    }

    [Fact]
    public void ReadFile_SliceSizeAboveMaxSliceBytes_IsRejected()
    {
        const int totalDecompressed = 480_000_000;
        const int granularity = 4096;
        byte[] payload = "slice-cap"u8.ToArray();
        byte[] largeHeaderBundle = BuildLargeHeaderSyntheticBundle(totalDecompressed, granularity, payload);

        const string vpath = "Art/Models/OversizedSlice.fmt";
        byte[] indexBundle = BuildSingleFileIndexBundle(
            "large", totalDecompressed, vpath, 0, 300 * 1024 * 1024);

        using var reader = Bundles2Reader.OpenFromLoader(indexBundle, _ => largeHeaderBundle);
        Assert.Throws<InvalidDataException>(() => reader.ReadFile(vpath));
    }

    private static byte[] BuildLargeHeaderSyntheticBundle(int totalDecompressed, int granularity, byte[] firstChunkPrefix)
    {
        int chunkCount = (totalDecompressed + granularity - 1) / granularity;
        byte[] bundle = new byte[60 + (chunkCount * 4) + granularity];
        BinaryPrimitives.WriteInt32LittleEndian(bundle.AsSpan(0, 4), totalDecompressed);
        BinaryPrimitives.WriteInt32LittleEndian(bundle.AsSpan(36, 4), chunkCount);
        BinaryPrimitives.WriteInt32LittleEndian(bundle.AsSpan(40, 4), granularity);
        // Chunk 0 is stored uncompressed (chunkSize == granularity); remaining chunks are never read for slice [0, prefix.Length).
        BinaryPrimitives.WriteInt32LittleEndian(bundle.AsSpan(60, 4), granularity);
        firstChunkPrefix.CopyTo(bundle, 60 + (chunkCount * 4));
        return bundle;
    }

    private static byte[] BuildSingleFileIndexBundle(
        string bundleName, int bundleUncompressedSize, string vpath, int fileOffset, int fileSize)
    {
        ulong hash = PoeHashing.HashBundlePath(vpath);
        byte[] nameBytes = Encoding.UTF8.GetBytes(bundleName);
        byte[] indexContent = new byte[4 + 4 + nameBytes.Length + 4 + 4 + 20];
        int off = 0;
        BinaryPrimitives.WriteInt32LittleEndian(indexContent.AsSpan(off, 4), 1); // bundleCount
        off += 4;
        BinaryPrimitives.WriteInt32LittleEndian(indexContent.AsSpan(off, 4), nameBytes.Length);
        off += 4;
        nameBytes.CopyTo(indexContent, off);
        off += nameBytes.Length;
        BinaryPrimitives.WriteInt32LittleEndian(indexContent.AsSpan(off, 4), bundleUncompressedSize);
        off += 4;
        BinaryPrimitives.WriteInt32LittleEndian(indexContent.AsSpan(off, 4), 1); // fileCount
        off += 4;
        BinaryPrimitives.WriteUInt64LittleEndian(indexContent.AsSpan(off, 8), hash);
        BinaryPrimitives.WriteInt32LittleEndian(indexContent.AsSpan(off + 8, 4), 0); // bundleIdx
        BinaryPrimitives.WriteInt32LittleEndian(indexContent.AsSpan(off + 12, 4), fileOffset);
        BinaryPrimitives.WriteInt32LittleEndian(indexContent.AsSpan(off + 16, 4), fileSize);
        return WrapUncompressedBundle(indexContent);
    }

    private static byte[] WrapUncompressedBundle(byte[] payload)
    {
        // Minimal PoE Bundles2 header: 60 bytes + 1 chunk size (4 bytes) + raw chunk payload.
        byte[] bundle = new byte[64 + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(bundle.AsSpan(0, 4), payload.Length); // decompressedSize
        BinaryPrimitives.WriteInt32LittleEndian(bundle.AsSpan(36, 4), 1); // chunkCount
        BinaryPrimitives.WriteInt32LittleEndian(bundle.AsSpan(40, 4), Math.Max(1, payload.Length)); // granularity
        BinaryPrimitives.WriteInt32LittleEndian(bundle.AsSpan(60, 4), payload.Length); // chunk 0 size
        payload.CopyTo(bundle, 64);
        return bundle;
    }
}
