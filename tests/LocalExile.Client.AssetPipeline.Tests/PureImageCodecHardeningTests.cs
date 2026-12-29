using System.Buffers.Binary;
using LocalExile.Client.AssetPipeline.Dds;
using Xunit;

namespace LocalExile.Client.AssetPipeline.Tests;

public sealed class PureImageCodecHardeningTests
{
    [Fact]
    public void DecodeBmp_ZeroBppHugeDimensions_ThrowsWithoutLargeAllocation()
    {
        byte[] bmp = new byte[54];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(10, 4), 54); // pixelOffset
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(14, 4), 40); // BITMAPINFOHEADER
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18, 4), 20000); // width
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22, 4), 20000); // height
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(28, 2), 0); // bpp = 0

        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<NotSupportedException>(() => PureImageCodec.DecodeBmp(bmp));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < 1024 * 1024, $"Expected tiny allocation, got {allocated} bytes.");
    }

    [Fact]
    public void DecodeBmp_IntMinValueHeight_ThrowsInvalidDataExceptionNotOverflow()
    {
        byte[] bmp = new byte[54];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(10, 4), 54);
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(14, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18, 4), 4);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22, 4), int.MinValue);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(28, 2), 32);

        Assert.Throws<InvalidDataException>(() => PureImageCodec.DecodeBmp(bmp));
    }

    [Fact]
    public void DecodeTga_TruncatedHugeDimensions_ThrowsBeforeAllocatingOutput()
    {
        byte[] tga = new byte[18];
        tga[2] = 2; // uncompressed true-color
        BinaryPrimitives.WriteUInt16LittleEndian(tga.AsSpan(12, 2), 23170);
        BinaryPrimitives.WriteUInt16LittleEndian(tga.AsSpan(14, 2), 23170);
        tga[16] = 32; // bpp

        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<InvalidDataException>(() => PureImageCodec.DecodeTga(tga));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < 1024 * 1024, $"Expected tiny allocation, got {allocated} bytes.");
    }

    [Fact]
    public void DecodeTga_BottomLeftAndRightOriginRle_InPlaceFlipMatchesExpectedPixels()
    {
        // 2x2 RLE true-color 32-bit TGA with bottom-left origin (descriptor = 0x00).
        // Bottom row (y=1 in output): Red, Green. Top row (y=0 in output): Blue, White.
        byte[] tga =
        [
            0, 0, 10, // idLen=0, colorMapType=0, imageType=10 (RLE true-color)
            0, 0, 0, 0, 0, // color map spec
            0, 0, 0, 0, // origin
            2, 0, // width = 2
            2, 0, // height = 2
            32, // bpp
            0x00, // bottom-left origin
            // Raw packet of 4 BGRA pixels
            0x03,
            0, 0, 255, 255,     // bottom-left: Red (RGBA 255,0,0,255)
            0, 255, 0, 255,     // bottom-right: Green (RGBA 0,255,0,255)
            255, 0, 0, 255,     // top-left: Blue (RGBA 0,0,255,255)
            255, 255, 255, 255, // top-right: White (RGBA 255,255,255,255)
        ];

        RgbaImage img = PureImageCodec.DecodeTga(tga);
        Assert.Equal(2, img.Width);
        Assert.Equal(2, img.Height);
        // Top-left (0,0) = Blue
        Assert.Equal([0, 0, 255, 255], img.Pixels[0..4]);
        // Top-right (1,0) = White
        Assert.Equal([255, 255, 255, 255], img.Pixels[4..8]);
        // Bottom-left (0,1) = Red
        Assert.Equal([255, 0, 0, 255], img.Pixels[8..12]);
        // Bottom-right (1,1) = Green
        Assert.Equal([0, 255, 0, 255], img.Pixels[12..16]);

        // Flip descriptor to bottom-right origin (0x10) and verify horizontal + vertical in-place flip.
        tga[17] = 0x10;
        RgbaImage flipped = PureImageCodec.DecodeTga(tga);
        Assert.Equal([255, 255, 255, 255], flipped.Pixels[0..4]); // top-left = White
        Assert.Equal([0, 0, 255, 255], flipped.Pixels[4..8]);     // top-right = Blue
        Assert.Equal([0, 255, 0, 255], flipped.Pixels[8..12]);    // bottom-left = Green
        Assert.Equal([255, 0, 0, 255], flipped.Pixels[12..16]);   // bottom-right = Red
    }

    [Fact]
    public void DecodeDds_OversizedOrTruncatedMipOffset_ThrowsInvalidDataException()
    {
        byte[] dds = new byte[128];
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(0, 4), 0x20534444u); // "DDS "
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(4, 4), 124u); // header size
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(12, 4), 16384u); // height
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(16, 4), 16384u); // width
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(28, 4), 2u); // mipCount
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(88, 4), 32u); // rgbBitCount

        // 16384 * 16384 > 64M pixel cap => rejected immediately.
        Assert.Throws<InvalidDataException>(() => PureImageCodec.DecodeDds(dds, mipIndex: 0));

        // 4096 * 4096 = 16M pixels (within cap), but file has no mip payload => rejected cleanly.
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(12, 4), 4096u);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(16, 4), 4096u);
        Assert.Throws<InvalidDataException>(() => PureImageCodec.DecodeDds(dds, mipIndex: 1));
    }

    [Fact]
    public void DecodeBmp_HighBitColorsUsed_ClampsCleanlyWithoutOverflow()
    {
        // 1x1 32-bit BMP with biClrUsed = 0xFFFFFFFFu must not throw OverflowException.
        byte[] bmp = new byte[54 + 4];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(10, 4), 54u);
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(14, 4), 40u);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22, 4), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(28, 2), 32);
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(46, 4), 0xFFFFFFFFu);
        bmp[54] = 10;
        bmp[55] = 20;
        bmp[56] = 30;
        bmp[57] = 255;

        RgbaImage img = PureImageCodec.DecodeBmp(bmp);
        Assert.Equal(1, img.Width);
        Assert.Equal(1, img.Height);
        Assert.Equal([30, 20, 10, 255], img.Pixels);
    }

    [Fact]
    public void DecodeTga_ZeroBitColorMapEntry_ThrowsInvalidDataException()
    {
        // Indexed 1x1 TGA with colorMapType=1, colorMapLength=1, colorMapEntryBits=0.
        byte[] tga = new byte[19];
        tga[1] = 1; // colorMapType = 1
        tga[2] = 1; // uncompressed color-mapped
        BinaryPrimitives.WriteUInt16LittleEndian(tga.AsSpan(5, 2), 1); // colorMapLength = 1
        tga[7] = 0; // colorMapEntryBits = 0 (invalid)
        BinaryPrimitives.WriteUInt16LittleEndian(tga.AsSpan(12, 2), 1); // width = 1
        BinaryPrimitives.WriteUInt16LittleEndian(tga.AsSpan(14, 2), 1); // height = 1
        tga[16] = 8; // bpp = 8
        tga[18] = 0; // pixel index 0

        Assert.Throws<InvalidDataException>(() => PureImageCodec.DecodeTga(tga));
    }
}
