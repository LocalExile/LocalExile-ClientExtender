using System.Buffers.Binary;
using LocalExile.Client.AssetPipeline.Dds;
using LocalExile.Client.Host.Services;
using LocalExile.Client.Sdk.Assets;
using Xunit;

namespace LocalExile.Client.Tests;

public sealed class DdsCodecTests
{
    private static byte[] MakeLegacyDds(int width, int height, uint fourCc, byte[] payload)
    {
        byte[] dds = new byte[128 + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(0, 4), 0x20534444u);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(4, 4), 124u);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(8, 4), 0x1007u);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(12, 4), (uint)height);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(16, 4), (uint)width);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(76, 4), 32u);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(80, 4), 0x4u);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(84, 4), fourCc);
        Buffer.BlockCopy(payload, 0, dds, 128, payload.Length);
        return dds;
    }

    private static byte[] MakeDx10Dds(int width, int height, uint dxgiFormat, byte[] payload)
    {
        byte[] dds = new byte[148 + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(0, 4), 0x20534444u);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(4, 4), 124u);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(8, 4), 0x1007u);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(12, 4), (uint)height);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(16, 4), (uint)width);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(76, 4), 32u);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(80, 4), 0x4u);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(84, 4), 0x30315844u);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(128, 4), dxgiFormat);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(132, 4), 3u);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(140, 4), 1u);
        Buffer.BlockCopy(payload, 0, dds, 148, payload.Length);
        return dds;
    }

    [Fact]
    public void EncodePoeRgba8Dds_RoundTripsAndPassesAssetPipelineValidation()
    {
        const int w = 32;
        const int h = 24;
        byte[] src = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++)
        {
            src[i * 4] = (byte)(i % 251);
            src[i * 4 + 1] = (byte)((i * 3) % 251);
            src[i * 4 + 2] = (byte)((i * 7) % 251);
            src[i * 4 + 3] = (byte)(128 + (i % 128));
        }

        DdsCodec.EncodePoeRgba8Dds(src, w, h, out byte[] ddsBytes, out byte[] ddsHeaderBytes);

        DdsValidationInfo info = DdsTextureConverter.Validate(ddsBytes, ddsHeaderBytes);
        Assert.Equal(w, info.Width);
        Assert.Equal(h, info.Height);
        Assert.Equal(28u, info.DxgiFormat);
        Assert.Equal(21u, info.PoeHeaderFormat);

        Assert.True(DdsCodec.TryDecodeRgba32(ddsBytes, out int dw, out int dh, out byte[]? decoded));
        Assert.Equal(w, dw);
        Assert.Equal(h, dh);
        Assert.Equal(src, decoded);

        Assert.True(OverlayService.TryDecodeDdsRgba32(ddsBytes, out uint ow, out uint oh, out byte[]? ovDecoded));
        Assert.Equal((uint)w, ow);
        Assert.Equal((uint)h, oh);
        Assert.Equal(decoded, ovDecoded);
    }

    [Fact]
    public void TryDecodeRgba32_DecodesBgra8Bc1Bc3AndBc7WithOverlayServiceParity()
    {
        // BGRA8 (DXGI 87) 2x1
        byte[] bgraPayload = [10, 20, 30, 255, 40, 50, 60, 128];
        byte[] bgraDds = MakeDx10Dds(2, 1, 87u, bgraPayload);
        Assert.True(DdsCodec.TryDecodeRgba32(bgraDds, out int bw, out int bh, out byte[]? bgraOut));
        Assert.Equal(2, bw);
        Assert.Equal(1, bh);
        Assert.Equal(new byte[] { 30, 20, 10, 255, 60, 50, 40, 128 }, bgraOut);
        Assert.True(OverlayService.TryDecodeDdsRgba32(bgraDds, out _, out _, out byte[]? ovBgra));
        Assert.Equal(bgraOut, ovBgra);

        // BC1 (DXT1) solid white 4x4 block: c0=0xFFFF, c1=0x0000, bits=0 (all index 0 = c0 = white)
        byte[] bc1Payload = [0xFF, 0xFF, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];
        byte[] bc1Dds = MakeLegacyDds(4, 4, 0x31545844u, bc1Payload);
        Assert.True(DdsCodec.TryDecodeRgba32(bc1Dds, out int c1w, out int c1h, out byte[]? bc1Out));
        Assert.Equal(4, c1w);
        Assert.Equal(4, c1h);
        Assert.Equal(255, bc1Out![0]);
        Assert.Equal(255, bc1Out[1]);
        Assert.Equal(255, bc1Out[2]);
        Assert.Equal(255, bc1Out[3]);
        Assert.True(OverlayService.TryDecodeDdsRgba32(bc1Dds, out _, out _, out byte[]? ovBc1));
        Assert.Equal(bc1Out, ovBc1);

        // BC3 (DXT5) 4x4 block with alpha0=200, alpha1=100, all index 0 -> alpha 200
        byte[] bc3Payload =
        [
            200, 100, 0, 0, 0, 0, 0, 0,
            0x00, 0xF8, 0x00, 0x00, 0, 0, 0, 0, // c0 = pure red RGB565 (0xF800)
        ];
        byte[] bc3Dds = MakeLegacyDds(4, 4, 0x35545844u, bc3Payload);
        Assert.True(DdsCodec.TryDecodeRgba32(bc3Dds, out _, out _, out byte[]? bc3Out));
        Assert.Equal(255, bc3Out![0]);
        Assert.Equal(0, bc3Out[1]);
        Assert.Equal(0, bc3Out[2]);
        Assert.Equal(200, bc3Out[3]);
        Assert.True(OverlayService.TryDecodeDdsRgba32(bc3Dds, out _, out _, out byte[]? ovBc3));
        Assert.Equal(bc3Out, ovBc3);

        // BC7 (DXGI 98) compressed via AssetPipeline converter for real BC7 block parity
        var img = new RgbaImage(4, 4, new byte[4 * 4 * 4]);
        for (int i = 0; i < 16; i++)
        {
            img.Pixels[i * 4] = 64;
            img.Pixels[i * 4 + 1] = 192;
            img.Pixels[i * 4 + 2] = 128;
            img.Pixels[i * 4 + 3] = 255;
        }

        DdsOutput bc7 = DdsTextureConverter.ConvertFromRgba(img, PoeDdsFormat.Bc7, generateMipmaps: false);
        Assert.True(DdsCodec.TryDecodeRgba32(bc7.DdsBytes, out int b7w, out int b7h, out byte[]? bc7Out));
        Assert.Equal(4, b7w);
        Assert.Equal(4, b7h);
        Assert.InRange(bc7Out![0], 56, 72);
        Assert.InRange(bc7Out[1], 184, 200);
        Assert.InRange(bc7Out[2], 120, 136);
        Assert.InRange(bc7Out[3], 252, 255);
        Assert.True(OverlayService.TryDecodeDdsRgba32(bc7.DdsBytes, out _, out _, out byte[]? ovBc7));
        Assert.Equal(bc7Out, ovBc7);
    }

    [Fact]
    public void TryDecodeRgba32_RejectsMalformedTruncatedAndOversizedInputs()
    {
        Assert.False(DdsCodec.TryDecodeRgba32([], out _, out _, out _));
        Assert.False(DdsCodec.TryDecodeRgba32(new byte[128], out _, out _, out _));

        // Oversized dimensions (10000x10000) rejected before allocation
        byte[] oversized = MakeDx10Dds(10000, 10000, 28u, []);
        Assert.False(DdsCodec.TryDecodeRgba32(oversized, out _, out _, out _));

        // Truncated payload rejected cleanly
        byte[] truncated = MakeDx10Dds(8, 8, 28u, new byte[16]);
        Assert.False(DdsCodec.TryDecodeRgba32(truncated, out _, out _, out _));
    }

    [Fact]
    public void TryDecodeRgba32_BitmaskFull32BitMaskDoesNotOverflow()
    {
        byte[] dds = new byte[128 + 4];
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(0, 4), 0x20534444u);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(4, 4), 124u);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(8, 4), 0x1007u);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(12, 4), 1u); // height
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(16, 4), 1u); // width
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(76, 4), 32u); // pfSize
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(80, 4), 0x40u); // DDPF_RGB
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(88, 4), 32u); // rgbBitCount
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(92, 4), 0xFFFFFFFFu); // rMask
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(128, 4), 0xFFFFFFFFu); // pixel

        Assert.True(DdsCodec.TryDecodeRgba32(dds, out int w, out int h, out byte[]? decoded));
        Assert.Equal(1, w);
        Assert.Equal(1, h);
        Assert.NotNull(decoded);
        Assert.Equal(255, decoded[0]);
        Assert.Equal(255, decoded[3]);
    }

    [Theory]
    [InlineData(0xFFu)]
    [InlineData(0u)]
    public void TryDecodeRgba32_LegacyDdpfAlpha8BitRoutesToDecodeA8(uint aMask)
    {
        byte[] dds = new byte[128 + 2];
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(0, 4), 0x20534444u);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(4, 4), 124u);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(8, 4), 0x1007u);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(12, 4), 1u); // height
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(16, 4), 2u); // width
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(76, 4), 32u); // pfSize
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(80, 4), 0x2u); // DDPF_ALPHA
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(88, 4), 8u); // rgbBitCount
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(104, 4), aMask); // aMask
        dds[128] = 64;
        dds[129] = 200;

        Assert.True(DdsCodec.TryDecodeRgba32(dds, out int w, out int h, out byte[]? decoded));
        Assert.Equal(2, w);
        Assert.Equal(1, h);
        Assert.Equal(new byte[] { 255, 255, 255, 64, 255, 255, 255, 200 }, decoded);

        Assert.True(OverlayService.TryDecodeDdsRgba32(dds, out uint ow, out uint oh, out byte[]? ovDecoded));
        Assert.Equal(2u, ow);
        Assert.Equal(1u, oh);
        Assert.Equal(decoded, ovDecoded);
    }
}
