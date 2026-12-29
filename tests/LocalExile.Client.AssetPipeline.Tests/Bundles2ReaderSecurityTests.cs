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
