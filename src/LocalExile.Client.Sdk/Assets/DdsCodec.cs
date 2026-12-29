using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;

namespace LocalExile.Client.Sdk.Assets;

/// <summary>
/// Pure-managed DDS texture codec supporting RGBA8, BGRA8, BGRX8, R8, A8, bitmask,
/// BC1 (DXT1), BC2 (DXT2/3), BC3 (DXT4/5), BC4, BC5, and BC7 (Modes 0..7) decoding,
/// plus Path of Exile 3.29 DX10 RGBA8 <c>.dds</c> + <c>.dds.header</c> encoding.
/// </summary>
public static class DdsCodec
{
    /// <summary>Maximum allowed texture width or height (in pixels) for decoding and encoding.</summary>
    public const int MaxTextureDimension = 8192;

    private const uint MagicDds = 0x20534444u; // "DDS "
    private const uint FourCcDx10 = 0x30315844u; // "DX10"
    private const uint FourCcDxt1 = 0x31545844u;
    private const uint FourCcDxt2 = 0x32545844u;
    private const uint FourCcDxt3 = 0x33545844u;
    private const uint FourCcDxt4 = 0x34545844u;
    private const uint FourCcDxt5 = 0x35545844u;
    private const uint FourCcAti1 = 0x31495441u;
    private const uint FourCcBc4U = 0x55344342u;
    private const uint FourCcBc4S = 0x53344342u;
    private const uint FourCcAti2 = 0x32495441u;
    private const uint FourCcBc5U = 0x55354342u;
    private const uint FourCcBc5S = 0x53354342u;

    private const uint DdpfAlphaPixels = 0x1u;
    private const uint DdpfAlpha = 0x2u;
    private const uint DdpfFourCc = 0x4u;
    private const uint DdpfRgb = 0x40u;
    private const uint DdpfLuminance = 0x20000u;

    private const int LegacyHeaderSize = 128;
    private const int Dx10HeaderSize = 148;
    private const int PoeHeaderPrefixSize = 28;
    private const uint PoeHeaderVersion = 3u;
    private const uint PoeHeaderFormatRgba8 = 21u;
    private const uint DxgiFormatRgba8Unorm = 28u;
    private const uint DxgiFormatRgba8UnormSrgb = 29u;

    private enum DdsFormat
    {
        Unknown,
        Rgba8,
        Bgra8,
        Bgrx8,
        R8,
        A8,
        Bitmask,
        Bc1,
        Bc2,
        Bc3,
        Bc4Unorm,
        Bc4Snorm,
        Bc5Unorm,
        Bc5Snorm,
        Bc7,
    }

    /// <summary>
    /// Decodes the top mip level of a DDS image into tightly packed 32-bit RGBA pixels
    /// (<c>width * height * 4</c> bytes, R, G, B, A byte order).
    /// </summary>
    /// <param name="ddsBytes">Raw DDS file bytes (legacy or DX10 header).</param>
    /// <param name="width">Decoded image width in pixels.</param>
    /// <param name="height">Decoded image height in pixels.</param>
    /// <param name="rgba32">Decoded tightly packed RGBA8 pixel buffer when the method returns <c>true</c>.</param>
    /// <param name="maxDimension">
    /// Optional maximum dimension cap (defaults to <see cref="MaxTextureDimension"/>).
    /// </param>
    /// <returns><c>true</c> if the DDS header and payload were valid and decoded; otherwise <c>false</c>.</returns>
    public static bool TryDecodeRgba32(
        ReadOnlySpan<byte> ddsBytes,
        out int width,
        out int height,
        [NotNullWhen(true)] out byte[]? rgba32,
        int maxDimension = MaxTextureDimension)
    {
        width = 0;
        height = 0;
        rgba32 = null;

        int cap = maxDimension > 0 && maxDimension <= MaxTextureDimension
            ? maxDimension
            : MaxTextureDimension;

        if (ddsBytes.Length < LegacyHeaderSize)
        {
            return false;
        }

        if (BinaryPrimitives.ReadUInt32LittleEndian(ddsBytes.Slice(0, 4)) != MagicDds)
        {
            return false;
        }

        uint headerSize = BinaryPrimitives.ReadUInt32LittleEndian(ddsBytes.Slice(4, 4));
        uint h = BinaryPrimitives.ReadUInt32LittleEndian(ddsBytes.Slice(12, 4));
        uint w = BinaryPrimitives.ReadUInt32LittleEndian(ddsBytes.Slice(16, 4));
        uint pfSize = BinaryPrimitives.ReadUInt32LittleEndian(ddsBytes.Slice(76, 4));
        uint pfFlags = BinaryPrimitives.ReadUInt32LittleEndian(ddsBytes.Slice(80, 4));
        uint fourCc = BinaryPrimitives.ReadUInt32LittleEndian(ddsBytes.Slice(84, 4));
        uint rgbBitCount = BinaryPrimitives.ReadUInt32LittleEndian(ddsBytes.Slice(88, 4));
        uint rMask = BinaryPrimitives.ReadUInt32LittleEndian(ddsBytes.Slice(92, 4));
        uint gMask = BinaryPrimitives.ReadUInt32LittleEndian(ddsBytes.Slice(96, 4));
        uint bMask = BinaryPrimitives.ReadUInt32LittleEndian(ddsBytes.Slice(100, 4));
        uint aMask = BinaryPrimitives.ReadUInt32LittleEndian(ddsBytes.Slice(104, 4));

        if (headerSize != 124u || pfSize != 32u || w == 0u || h == 0u || w > (uint)cap || h > (uint)cap)
        {
            return false;
        }

        int dataOffset = LegacyHeaderSize;
        DdsFormat format = DdsFormat.Unknown;

        if ((pfFlags & DdpfFourCc) != 0u)
        {
            if (fourCc == FourCcDx10)
            {
                if (ddsBytes.Length < Dx10HeaderSize)
                {
                    return false;
                }

                uint dxgi = BinaryPrimitives.ReadUInt32LittleEndian(ddsBytes.Slice(128, 4));
                dataOffset = Dx10HeaderSize;
                format = dxgi switch
                {
                    28u or 29u => DdsFormat.Rgba8,
                    87u or 91u => DdsFormat.Bgra8,
                    88u or 93u => DdsFormat.Bgrx8,
                    61u => DdsFormat.R8,
                    65u => DdsFormat.A8,
                    71u or 72u => DdsFormat.Bc1,
                    74u or 75u => DdsFormat.Bc2,
                    77u or 78u => DdsFormat.Bc3,
                    80u => DdsFormat.Bc4Unorm,
                    81u => DdsFormat.Bc4Snorm,
                    83u => DdsFormat.Bc5Unorm,
                    84u => DdsFormat.Bc5Snorm,
                    98u or 99u => DdsFormat.Bc7,
                    _ => DdsFormat.Unknown,
                };
            }
            else
            {
                format = fourCc switch
                {
                    FourCcDxt1 => DdsFormat.Bc1,
                    FourCcDxt2 or FourCcDxt3 => DdsFormat.Bc2,
                    FourCcDxt4 or FourCcDxt5 => DdsFormat.Bc3,
                    FourCcAti1 or FourCcBc4U => DdsFormat.Bc4Unorm,
                    FourCcBc4S => DdsFormat.Bc4Snorm,
                    FourCcAti2 or FourCcBc5U => DdsFormat.Bc5Unorm,
                    FourCcBc5S => DdsFormat.Bc5Snorm,
                    _ => DdsFormat.Unknown,
                };
            }
        }
        else if ((pfFlags & (DdpfRgb | DdpfLuminance | DdpfAlpha)) != 0u)
        {
            if (rgbBitCount == 32u && rMask == 0x000000FFu && gMask == 0x0000FF00u
                && bMask == 0x00FF0000u && aMask == 0xFF000000u)
            {
                format = DdsFormat.Rgba8;
            }
            else if (rgbBitCount == 32u && rMask == 0x00FF0000u && gMask == 0x0000FF00u
                && bMask == 0x000000FFu && aMask == 0xFF000000u)
            {
                format = DdsFormat.Bgra8;
            }
            else if (rgbBitCount == 32u && rMask == 0x00FF0000u && gMask == 0x0000FF00u
                && bMask == 0x000000FFu && aMask == 0u)
            {
                format = DdsFormat.Bgrx8;
            }
            else if (rgbBitCount == 8u && (pfFlags & DdpfAlpha) != 0u
                && (pfFlags & (DdpfRgb | DdpfLuminance)) == 0u)
            {
                format = DdsFormat.A8;
            }
            else if (rgbBitCount is 8u or 16u or 24u or 32u)
            {
                format = DdsFormat.Bitmask;
            }
        }

        if (format == DdsFormat.Unknown)
        {
            return false;
        }

        ReadOnlySpan<byte> payload = ddsBytes.Slice(dataOffset);
        int iw = (int)w;
        int ih = (int)h;
        long requiredPayload = ComputeRequiredPayloadBytes(format, iw, ih, (int)(rgbBitCount / 8u));
        if (requiredPayload <= 0L || payload.Length < requiredPayload)
        {
            return false;
        }

        byte[] outRgba = new byte[checked(iw * ih * 4)];
        bool hasAlpha = (pfFlags & DdpfAlphaPixels) != 0u || (pfFlags & DdpfAlpha) != 0u;
        bool isLum = (pfFlags & DdpfLuminance) != 0u;

        bool ok = format switch
        {
            DdsFormat.Rgba8 => DecodeRgba8(payload, iw, ih, outRgba),
            DdsFormat.Bgra8 => DecodeBgra8(payload, iw, ih, outRgba, opaqueAlpha: false),
            DdsFormat.Bgrx8 => DecodeBgra8(payload, iw, ih, outRgba, opaqueAlpha: true),
            DdsFormat.R8 => DecodeR8(payload, iw, ih, outRgba),
            DdsFormat.A8 => DecodeA8(payload, iw, ih, outRgba),
            DdsFormat.Bitmask => DecodeBitmask(
                payload, iw, ih, (int)(rgbBitCount / 8u), rMask, gMask, bMask, aMask, isLum, hasAlpha, outRgba),
            DdsFormat.Bc1 => DecodeBc1(payload, iw, ih, outRgba),
            DdsFormat.Bc2 => DecodeBc2(payload, iw, ih, outRgba),
            DdsFormat.Bc3 => DecodeBc3(payload, iw, ih, outRgba),
            DdsFormat.Bc4Unorm => DecodeBc4(payload, iw, ih, signed: false, outRgba),
            DdsFormat.Bc4Snorm => DecodeBc4(payload, iw, ih, signed: true, outRgba),
            DdsFormat.Bc5Unorm => DecodeBc5(payload, iw, ih, signed: false, outRgba),
            DdsFormat.Bc5Snorm => DecodeBc5(payload, iw, ih, signed: true, outRgba),
            DdsFormat.Bc7 => DecodeBc7(payload, iw, ih, outRgba),
            _ => false,
        };

        if (!ok)
        {
            return false;
        }

        width = iw;
        height = ih;
        rgba32 = outRgba;
        return true;
    }

    /// <summary>
    /// Encodes tightly packed RGBA8 pixel data into a Path of Exile 3.29 DX10 RGBA8
    /// <c>.dds</c> + <c>.dds.header</c> streaming pair (including mipmap chain and embedded mip tail).
    /// </summary>
    /// <param name="rgba32">Tightly packed RGBA8 pixel buffer (<c>width * height * 4</c> bytes).</param>
    /// <param name="width">Image width in pixels (1..<see cref="MaxTextureDimension"/>).</param>
    /// <param name="height">Image height in pixels (1..<see cref="MaxTextureDimension"/>).</param>
    /// <param name="ddsBytes">Encoded DX10 <c>.dds</c> bytes.</param>
    /// <param name="ddsHeaderBytes">Encoded PoE 3.29 <c>.dds.header</c> bytes.</param>
    /// <param name="srgb">When <c>true</c>, emits DXGI_FORMAT_R8G8B8A8_UNORM_SRGB (29); otherwise UNORM (28).</param>
    /// <param name="generateMipmaps">When <c>true</c>, generates a box-filtered mip chain down to 1x1.</param>
    public static void EncodePoeRgba8Dds(
        ReadOnlySpan<byte> rgba32,
        int width,
        int height,
        out byte[] ddsBytes,
        out byte[] ddsHeaderBytes,
        bool srgb = false,
        bool generateMipmaps = true)
    {
        if (width <= 0 || width > MaxTextureDimension)
        {
            throw new ArgumentOutOfRangeException(
                nameof(width), $"Width must be in 1..{MaxTextureDimension}.");
        }

        if (height <= 0 || height > MaxTextureDimension)
        {
            throw new ArgumentOutOfRangeException(
                nameof(height), $"Height must be in 1..{MaxTextureDimension}.");
        }

        int expectedBytes = checked(width * height * 4);
        if (rgba32.Length != expectedBytes)
        {
            throw new ArgumentException(
                $"Expected {expectedBytes} RGBA bytes for {width}x{height}, got {rgba32.Length}.",
                nameof(rgba32));
        }

        var mips = new List<(int Width, int Height, byte[] Pixels)> { (width, height, rgba32.ToArray()) };
        if (generateMipmaps)
        {
            int cw = width;
            int ch = height;
            byte[] cur = mips[0].Pixels;
            while (cw > 1 || ch > 1)
            {
                int nw = Math.Max(1, cw >> 1);
                int nh = Math.Max(1, ch >> 1);
                byte[] next = DownsampleBox2x2(cur, cw, ch, nw, nh);
                mips.Add((nw, nh, next));
                cw = nw;
                ch = nh;
                cur = next;
            }
        }

        int payloadBytes = 0;
        for (int i = 0; i < mips.Count; i++)
        {
            payloadBytes = checked(payloadBytes + mips[i].Pixels.Length);
        }

        ddsBytes = new byte[checked(Dx10HeaderSize + payloadBytes)];
        Span<byte> hdr = ddsBytes.AsSpan(0, Dx10HeaderSize);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(0, 4), MagicDds);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(4, 4), 124u);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(8, 4), 0x00021007u);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(12, 4), (uint)height);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(16, 4), (uint)width);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(20, 4), 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(24, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(28, 4), (uint)mips.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(76, 4), 32u);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(80, 4), DdpfFourCc);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(84, 4), FourCcDx10);
        BinaryPrimitives.WriteUInt32LittleEndian(
            hdr.Slice(108, 4), mips.Count > 1 ? 0x00401008u : 0x00001000u);
        BinaryPrimitives.WriteUInt32LittleEndian(
            hdr.Slice(128, 4), srgb ? DxgiFormatRgba8UnormSrgb : DxgiFormatRgba8Unorm);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(132, 4), 3u);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(136, 4), 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(140, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(144, 4), 0u);

        int offset = Dx10HeaderSize;
        for (int i = 0; i < mips.Count; i++)
        {
            byte[] px = mips[i].Pixels;
            Buffer.BlockCopy(px, 0, ddsBytes, offset, px.Length);
            offset += px.Length;
        }

        int tailStart = 0;
        for (int i = 0; i < mips.Count; i++)
        {
            tailStart = i;
            if (Math.Max(mips[i].Width, mips[i].Height) <= 20)
            {
                break;
            }
        }

        int tailMipCount = mips.Count - tailStart;
        int tailPayloadBytes = 0;
        for (int i = tailStart; i < mips.Count; i++)
        {
            tailPayloadBytes = checked(tailPayloadBytes + mips[i].Pixels.Length);
        }

        int embeddedLen = checked(LegacyHeaderSize + tailPayloadBytes);
        ddsHeaderBytes = new byte[checked(PoeHeaderPrefixSize + embeddedLen)];

        Span<byte> prefix = ddsHeaderBytes.AsSpan(0, PoeHeaderPrefixSize);
        BinaryPrimitives.WriteUInt32LittleEndian(prefix.Slice(0, 4), PoeHeaderVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(prefix.Slice(4, 4), (uint)width);
        BinaryPrimitives.WriteUInt32LittleEndian(prefix.Slice(8, 4), (uint)height);
        BinaryPrimitives.WriteUInt32LittleEndian(prefix.Slice(12, 4), (uint)mips.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(prefix.Slice(16, 4), PoeHeaderFormatRgba8);
        BinaryPrimitives.WriteUInt32LittleEndian(prefix.Slice(20, 4), (uint)embeddedLen);
        BinaryPrimitives.WriteUInt32LittleEndian(prefix.Slice(24, 4), (uint)ddsBytes.Length);

        var topTail = mips[tailStart];
        Span<byte> embHdr = ddsHeaderBytes.AsSpan(PoeHeaderPrefixSize, LegacyHeaderSize);
        BinaryPrimitives.WriteUInt32LittleEndian(embHdr.Slice(0, 4), MagicDds);
        BinaryPrimitives.WriteUInt32LittleEndian(embHdr.Slice(4, 4), 124u);
        BinaryPrimitives.WriteUInt32LittleEndian(embHdr.Slice(8, 4), 0x0002100Fu);
        BinaryPrimitives.WriteUInt32LittleEndian(embHdr.Slice(12, 4), (uint)topTail.Height);
        BinaryPrimitives.WriteUInt32LittleEndian(embHdr.Slice(16, 4), (uint)topTail.Width);
        BinaryPrimitives.WriteUInt32LittleEndian(embHdr.Slice(20, 4), (uint)(topTail.Width * 4));
        BinaryPrimitives.WriteUInt32LittleEndian(embHdr.Slice(24, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(embHdr.Slice(28, 4), (uint)tailMipCount);
        BinaryPrimitives.WriteUInt32LittleEndian(embHdr.Slice(76, 4), 32u);
        BinaryPrimitives.WriteUInt32LittleEndian(embHdr.Slice(80, 4), DdpfRgb | DdpfAlphaPixels);
        BinaryPrimitives.WriteUInt32LittleEndian(embHdr.Slice(88, 4), 32u);
        BinaryPrimitives.WriteUInt32LittleEndian(embHdr.Slice(92, 4), 0x000000FFu);
        BinaryPrimitives.WriteUInt32LittleEndian(embHdr.Slice(96, 4), 0x0000FF00u);
        BinaryPrimitives.WriteUInt32LittleEndian(embHdr.Slice(100, 4), 0x00FF0000u);
        BinaryPrimitives.WriteUInt32LittleEndian(embHdr.Slice(104, 4), 0xFF000000u);
        BinaryPrimitives.WriteUInt32LittleEndian(
            embHdr.Slice(108, 4), tailMipCount > 1 ? 0x00401008u : 0x00001000u);

        int embOffset = PoeHeaderPrefixSize + LegacyHeaderSize;
        for (int i = tailStart; i < mips.Count; i++)
        {
            byte[] px = mips[i].Pixels;
            Buffer.BlockCopy(px, 0, ddsHeaderBytes, embOffset, px.Length);
            embOffset += px.Length;
        }
    }

    private static byte[] DownsampleBox2x2(byte[] src, int sw, int sh, int dw, int dh)
    {
        byte[] dst = new byte[checked(dw * dh * 4)];
        for (int y = 0; y < dh; y++)
        {
            int sy0 = Math.Min(sh - 1, y * 2);
            int sy1 = Math.Min(sh - 1, sy0 + 1);
            for (int x = 0; x < dw; x++)
            {
                int sx0 = Math.Min(sw - 1, x * 2);
                int sx1 = Math.Min(sw - 1, sx0 + 1);

                int o00 = (sy0 * sw + sx0) * 4;
                int o10 = (sy0 * sw + sx1) * 4;
                int o01 = (sy1 * sw + sx0) * 4;
                int o11 = (sy1 * sw + sx1) * 4;

                int d = (y * dw + x) * 4;
                dst[d] = (byte)((src[o00] + src[o10] + src[o01] + src[o11] + 2) >> 2);
                dst[d + 1] = (byte)((src[o00 + 1] + src[o10 + 1] + src[o01 + 1] + src[o11 + 1] + 2) >> 2);
                dst[d + 2] = (byte)((src[o00 + 2] + src[o10 + 2] + src[o01 + 2] + src[o11 + 2] + 2) >> 2);
                dst[d + 3] = (byte)((src[o00 + 3] + src[o10 + 3] + src[o01 + 3] + src[o11 + 3] + 2) >> 2);
            }
        }

        return dst;
    }

    private static long ComputeRequiredPayloadBytes(DdsFormat format, int w, int h, int bpp)
    {
        long bw = (w + 3L) / 4L;
        long bh = (h + 3L) / 4L;
        return format switch
        {
            DdsFormat.Rgba8 or DdsFormat.Bgra8 or DdsFormat.Bgrx8 => (long)w * h * 4L,
            DdsFormat.R8 or DdsFormat.A8 => (long)w * h,
            DdsFormat.Bitmask => (long)w * h * bpp,
            DdsFormat.Bc1 or DdsFormat.Bc4Unorm or DdsFormat.Bc4Snorm => bw * bh * 8L,
            DdsFormat.Bc2 or DdsFormat.Bc3 or DdsFormat.Bc5Unorm
                or DdsFormat.Bc5Snorm or DdsFormat.Bc7 => bw * bh * 16L,
            _ => -1L,
        };
    }

    private static bool DecodeRgba8(ReadOnlySpan<byte> src, int w, int h, byte[] dst)
    {
        int needed = checked(w * h * 4);
        if (src.Length < needed) return false;
        src.Slice(0, needed).CopyTo(dst);
        return true;
    }

    private static bool DecodeBgra8(ReadOnlySpan<byte> src, int w, int h, byte[] dst, bool opaqueAlpha)
    {
        int needed = checked(w * h * 4);
        if (src.Length < needed) return false;
        for (int i = 0; i < needed; i += 4)
        {
            dst[i] = src[i + 2];
            dst[i + 1] = src[i + 1];
            dst[i + 2] = src[i];
            dst[i + 3] = opaqueAlpha ? (byte)255 : src[i + 3];
        }

        return true;
    }

    private static bool DecodeR8(ReadOnlySpan<byte> src, int w, int h, byte[] dst)
    {
        int pixels = checked(w * h);
        if (src.Length < pixels) return false;
        for (int i = 0; i < pixels; i++)
        {
            byte v = src[i];
            int o = i * 4;
            dst[o] = v;
            dst[o + 1] = v;
            dst[o + 2] = v;
            dst[o + 3] = 255;
        }

        return true;
    }

    private static bool DecodeA8(ReadOnlySpan<byte> src, int w, int h, byte[] dst)
    {
        int pixels = checked(w * h);
        if (src.Length < pixels) return false;
        for (int i = 0; i < pixels; i++)
        {
            int o = i * 4;
            dst[o] = 255;
            dst[o + 1] = 255;
            dst[o + 2] = 255;
            dst[o + 3] = src[i];
        }

        return true;
    }

    private static bool DecodeBitmask(
        ReadOnlySpan<byte> src, int w, int h, int bpp,
        uint rMask, uint gMask, uint bMask, uint aMask,
        bool isLum, bool hasAlpha, byte[] dst)
    {
        int pixels = checked(w * h);
        long needed = (long)pixels * bpp;
        if (src.Length < needed) return false;

        static byte ExtractChannel(uint px, uint mask)
        {
            if (mask == 0u) return 0;
            int shift = BitOperations.TrailingZeroCount(mask);
            uint max = mask >> shift;
            uint val = (px & mask) >> shift;
            return max == 255u
                ? (byte)val
                : (byte)(((ulong)val * 255ul + ((ulong)max >> 1)) / (ulong)max);
        }

        for (int i = 0; i < pixels; i++)
        {
            int s = i * bpp;
            uint px = bpp switch
            {
                1 => src[s],
                2 => BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(s, 2)),
                3 => (uint)(src[s] | (src[s + 1] << 8) | (src[s + 2] << 16)),
                _ => BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(s, 4)),
            };
            int o = i * 4;
            if (isLum)
            {
                byte l = ExtractChannel(px, rMask != 0u ? rMask : 0xFFu);
                dst[o] = l;
                dst[o + 1] = l;
                dst[o + 2] = l;
                dst[o + 3] = hasAlpha && aMask != 0u ? ExtractChannel(px, aMask) : (byte)255;
            }
            else
            {
                dst[o] = ExtractChannel(px, rMask);
                dst[o + 1] = ExtractChannel(px, gMask);
                dst[o + 2] = ExtractChannel(px, bMask);
                dst[o + 3] = hasAlpha && aMask != 0u ? ExtractChannel(px, aMask) : (byte)255;
            }
        }

        return true;
    }

    private static void UnpackRgb565(ushort c, out byte r, out byte g, out byte b)
    {
        int r5 = (c >> 11) & 0x1F;
        int g6 = (c >> 5) & 0x3F;
        int b5 = c & 0x1F;
        r = (byte)((r5 << 3) | (r5 >> 2));
        g = (byte)((g6 << 2) | (g6 >> 4));
        b = (byte)((b5 << 3) | (b5 >> 2));
    }

    private static void DecodeBc1ColorBlock(ReadOnlySpan<byte> blk, bool allowTransparent, Span<byte> rgba16)
    {
        ushort c0 = BinaryPrimitives.ReadUInt16LittleEndian(blk.Slice(0, 2));
        ushort c1 = BinaryPrimitives.ReadUInt16LittleEndian(blk.Slice(2, 2));
        uint bits = BinaryPrimitives.ReadUInt32LittleEndian(blk.Slice(4, 4));

        Span<byte> pal = stackalloc byte[16];
        UnpackRgb565(c0, out pal[0], out pal[1], out pal[2]);
        pal[3] = 255;
        UnpackRgb565(c1, out pal[4], out pal[5], out pal[6]);
        pal[7] = 255;

        if (!allowTransparent || c0 > c1)
        {
            pal[8] = (byte)((2 * pal[0] + pal[4] + 1) / 3);
            pal[9] = (byte)((2 * pal[1] + pal[5] + 1) / 3);
            pal[10] = (byte)((2 * pal[2] + pal[6] + 1) / 3);
            pal[11] = 255;
            pal[12] = (byte)((pal[0] + 2 * pal[4] + 1) / 3);
            pal[13] = (byte)((pal[1] + 2 * pal[5] + 1) / 3);
            pal[14] = (byte)((pal[2] + 2 * pal[6] + 1) / 3);
            pal[15] = 255;
        }
        else
        {
            pal[8] = (byte)((pal[0] + pal[4]) >> 1);
            pal[9] = (byte)((pal[1] + pal[5]) >> 1);
            pal[10] = (byte)((pal[2] + pal[6]) >> 1);
            pal[11] = 255;
            pal[12] = 0;
            pal[13] = 0;
            pal[14] = 0;
            pal[15] = 0;
        }

        for (int i = 0; i < 16; i++)
        {
            int idx = (int)((bits >> (2 * i)) & 3u) * 4;
            int o = i * 4;
            rgba16[o] = pal[idx];
            rgba16[o + 1] = pal[idx + 1];
            rgba16[o + 2] = pal[idx + 2];
            rgba16[o + 3] = pal[idx + 3];
        }
    }

    private static void DecodeBc4ChannelBlock(ReadOnlySpan<byte> blk, bool signed, Span<byte> ch16)
    {
        Span<byte> lut = stackalloc byte[8];
        if (!signed)
        {
            byte a0 = blk[0];
            byte a1 = blk[1];
            lut[0] = a0;
            lut[1] = a1;
            if (a0 > a1)
            {
                for (int i = 1; i <= 6; i++)
                {
                    lut[i + 1] = (byte)(((7 - i) * a0 + i * a1 + 3) / 7);
                }
            }
            else
            {
                for (int i = 1; i <= 4; i++)
                {
                    lut[i + 1] = (byte)(((5 - i) * a0 + i * a1 + 2) / 5);
                }

                lut[6] = 0;
                lut[7] = 255;
            }
        }
        else
        {
            sbyte s0 = unchecked((sbyte)blk[0]);
            sbyte s1 = unchecked((sbyte)blk[1]);
            static byte SnormToByte(int sv) =>
                (byte)Math.Clamp((int)MathF.Round((Math.Clamp(sv / 127f, -1f, 1f) * 0.5f + 0.5f) * 255f), 0, 255);
            lut[0] = SnormToByte(s0);
            lut[1] = SnormToByte(s1);
            if (s0 > s1)
            {
                for (int i = 1; i <= 6; i++)
                {
                    lut[i + 1] = SnormToByte(((7 - i) * s0 + i * s1) / 7);
                }
            }
            else
            {
                for (int i = 1; i <= 4; i++)
                {
                    lut[i + 1] = SnormToByte(((5 - i) * s0 + i * s1) / 5);
                }

                lut[6] = 0;
                lut[7] = 255;
            }
        }

        ulong bits = (ulong)blk[2]
            | ((ulong)blk[3] << 8)
            | ((ulong)blk[4] << 16)
            | ((ulong)blk[5] << 24)
            | ((ulong)blk[6] << 32)
            | ((ulong)blk[7] << 40);
        for (int i = 0; i < 16; i++)
        {
            ch16[i] = lut[(int)((bits >> (3 * i)) & 7ul)];
        }
    }

    private static void BlitBlock4x4(ReadOnlySpan<byte> blkRgba, int bx, int by, int w, int h, byte[] dst)
    {
        int px = bx * 4;
        int py = by * 4;
        int maxY = Math.Min(4, h - py);
        int maxX = Math.Min(4, w - px);
        for (int y = 0; y < maxY; y++)
        {
            int dstRow = ((py + y) * w + px) * 4;
            blkRgba.Slice(y * 16, maxX * 4).CopyTo(dst.AsSpan(dstRow));
        }
    }

    private static bool DecodeBc1(ReadOnlySpan<byte> src, int w, int h, byte[] dst)
    {
        int bw = (w + 3) / 4;
        int bh = (h + 3) / 4;
        if (src.Length < (long)bw * bh * 8L) return false;
        Span<byte> blkRgba = stackalloc byte[64];
        int off = 0;
        for (int by = 0; by < bh; by++)
        {
            for (int bx = 0; bx < bw; bx++)
            {
                DecodeBc1ColorBlock(src.Slice(off, 8), allowTransparent: true, blkRgba);
                BlitBlock4x4(blkRgba, bx, by, w, h, dst);
                off += 8;
            }
        }

        return true;
    }

    private static bool DecodeBc2(ReadOnlySpan<byte> src, int w, int h, byte[] dst)
    {
        int bw = (w + 3) / 4;
        int bh = (h + 3) / 4;
        if (src.Length < (long)bw * bh * 16L) return false;
        Span<byte> blkRgba = stackalloc byte[64];
        int off = 0;
        for (int by = 0; by < bh; by++)
        {
            for (int bx = 0; bx < bw; bx++)
            {
                ulong alphaBits = BinaryPrimitives.ReadUInt64LittleEndian(src.Slice(off, 8));
                DecodeBc1ColorBlock(src.Slice(off + 8, 8), allowTransparent: false, blkRgba);
                for (int i = 0; i < 16; i++)
                {
                    blkRgba[i * 4 + 3] = (byte)(((alphaBits >> (4 * i)) & 0xFul) * 17ul);
                }

                BlitBlock4x4(blkRgba, bx, by, w, h, dst);
                off += 16;
            }
        }

        return true;
    }

    private static bool DecodeBc3(ReadOnlySpan<byte> src, int w, int h, byte[] dst)
    {
        int bw = (w + 3) / 4;
        int bh = (h + 3) / 4;
        if (src.Length < (long)bw * bh * 16L) return false;
        Span<byte> blkRgba = stackalloc byte[64];
        Span<byte> alphas = stackalloc byte[16];
        int off = 0;
        for (int by = 0; by < bh; by++)
        {
            for (int bx = 0; bx < bw; bx++)
            {
                DecodeBc4ChannelBlock(src.Slice(off, 8), signed: false, alphas);
                DecodeBc1ColorBlock(src.Slice(off + 8, 8), allowTransparent: false, blkRgba);
                for (int i = 0; i < 16; i++)
                {
                    blkRgba[i * 4 + 3] = alphas[i];
                }

                BlitBlock4x4(blkRgba, bx, by, w, h, dst);
                off += 16;
            }
        }

        return true;
    }

    private static bool DecodeBc4(ReadOnlySpan<byte> src, int w, int h, bool signed, byte[] dst)
    {
        int bw = (w + 3) / 4;
        int bh = (h + 3) / 4;
        if (src.Length < (long)bw * bh * 8L) return false;
        Span<byte> blkRgba = stackalloc byte[64];
        Span<byte> red = stackalloc byte[16];
        int off = 0;
        for (int by = 0; by < bh; by++)
        {
            for (int bx = 0; bx < bw; bx++)
            {
                DecodeBc4ChannelBlock(src.Slice(off, 8), signed, red);
                for (int i = 0; i < 16; i++)
                {
                    byte v = red[i];
                    int o = i * 4;
                    blkRgba[o] = v;
                    blkRgba[o + 1] = v;
                    blkRgba[o + 2] = v;
                    blkRgba[o + 3] = 255;
                }

                BlitBlock4x4(blkRgba, bx, by, w, h, dst);
                off += 8;
            }
        }

        return true;
    }

    private static bool DecodeBc5(ReadOnlySpan<byte> src, int w, int h, bool signed, byte[] dst)
    {
        int bw = (w + 3) / 4;
        int bh = (h + 3) / 4;
        if (src.Length < (long)bw * bh * 16L) return false;
        Span<byte> blkRgba = stackalloc byte[64];
        Span<byte> red = stackalloc byte[16];
        Span<byte> green = stackalloc byte[16];
        int off = 0;
        for (int by = 0; by < bh; by++)
        {
            for (int bx = 0; bx < bw; bx++)
            {
                DecodeBc4ChannelBlock(src.Slice(off, 8), signed, red);
                DecodeBc4ChannelBlock(src.Slice(off + 8, 8), signed, green);
                for (int i = 0; i < 16; i++)
                {
                    int o = i * 4;
                    blkRgba[o] = red[i];
                    blkRgba[o + 1] = green[i];
                    blkRgba[o + 2] = 0;
                    blkRgba[o + 3] = 255;
                }

                BlitBlock4x4(blkRgba, bx, by, w, h, dst);
                off += 16;
            }
        }

        return true;
    }

    // Spec-exact BC7 (BPTC) Modes 0..7 Decoder

    private readonly record struct Bc7ModeInfo(
        byte Subsets, byte PartBits, byte RotBits, byte IdxSelBits,
        byte ColorBits, byte AlphaBits, byte EndpointPBits, byte SharedPBits,
        byte IndexBits, byte AlphaIndexBits);

    private static readonly Bc7ModeInfo[] Bc7Modes =
    [
        new(3, 4, 0, 0, 4, 0, 1, 0, 3, 0), // Mode 0
        new(2, 6, 0, 0, 6, 0, 0, 1, 3, 0), // Mode 1
        new(3, 6, 0, 0, 5, 0, 0, 0, 2, 0), // Mode 2
        new(2, 6, 0, 0, 7, 0, 1, 0, 2, 0), // Mode 3
        new(1, 0, 2, 1, 5, 6, 0, 0, 2, 3), // Mode 4
        new(1, 0, 2, 0, 7, 8, 0, 0, 2, 2), // Mode 5
        new(1, 0, 0, 0, 7, 7, 1, 0, 4, 0), // Mode 6
        new(2, 6, 0, 0, 5, 5, 1, 0, 2, 0), // Mode 7
    ];

    private static readonly byte[] Bc7Weights2 = [0, 21, 43, 64];
    private static readonly byte[] Bc7Weights3 = [0, 9, 18, 27, 37, 46, 55, 64];
    private static readonly byte[] Bc7Weights4 = [0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64];

    private static readonly ushort[] Bc7Part2 =
    [
        0xCCCC, 0x8888, 0xEEEE, 0xECC8, 0xC880, 0xFEEC, 0xFEC8, 0xEC80,
        0xC800, 0xFFEC, 0xFE80, 0xE800, 0xFFE8, 0xFF00, 0xFFF0, 0xF000,
        0xF710, 0x008E, 0x7100, 0x08CE, 0x008C, 0x7310, 0x3100, 0x8CCE,
        0x088C, 0x3110, 0x6666, 0x366C, 0x17E8, 0x0FF0, 0x718E, 0x399C,
        0xAAAA, 0xF0F0, 0x5A5A, 0x33CC, 0x3C3C, 0x55AA, 0x9696, 0xA55A,
        0x73CE, 0x13C8, 0x324C, 0x3BDC, 0x6996, 0xC33C, 0x9966, 0x0660,
        0x0272, 0x04E4, 0x4E40, 0x2720, 0xC936, 0x936C, 0x39C6, 0x639C,
        0x9336, 0x9CC6, 0x817E, 0xE718, 0xCCF0, 0x0FCC, 0x7744, 0xEE22,
    ];

    private static readonly uint[] Bc7Part3 =
    [
        0xAA685050u, 0x6A5A5040u, 0x5A5A4200u, 0x5450A0A8u,
        0xA5A50000u, 0xA0A05050u, 0x5555A0A0u, 0x5A5A5050u,
        0xAA550000u, 0xAA555500u, 0xAAAA5500u, 0x90909090u,
        0x94949494u, 0xA4A4A4A4u, 0xA9A59450u, 0x2A0A4250u,
        0xA5945040u, 0x0A425054u, 0xA5A5A500u, 0x55A0A0A0u,
        0xA8A85454u, 0x6A6A4040u, 0xA4A45000u, 0x1A1A0500u,
        0x0050A4A4u, 0xAAA59090u, 0x14696914u, 0x69691400u,
        0xA08585A0u, 0xAA821414u, 0x50A4A450u, 0x6A5A0200u,
        0xA9A58000u, 0x5090A0A8u, 0xA8A09050u, 0x24242424u,
        0x00AA5500u, 0x24924924u, 0x24499224u, 0x50A50A50u,
        0x500AA550u, 0xAAAA4444u, 0x66660000u, 0xA5A0A5A0u,
        0x50A050A0u, 0x69286928u, 0x44AAAA44u, 0x66666600u,
        0xAA444444u, 0x54A854A8u, 0x95809580u, 0x96969600u,
        0xA85454A8u, 0x80959580u, 0xAA141414u, 0x96960000u,
        0xAAAA1414u, 0xA05050A0u, 0xA0A5A5A0u, 0x96000000u,
        0x40804080u, 0xA9A8A9A8u, 0xAAAAAA44u, 0x2A4A5254u,
    ];

    private static readonly byte[] Bc7Anchor2 =
    [
        15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15,
        15,  2,  8,  2,  2,  8,  8, 15,  2,  8,  2,  2,  8,  8,  2,  2,
        15, 15,  6,  8,  2,  8, 15, 15,  2,  8,  2,  2,  2, 15, 15,  6,
         6,  2,  6,  8, 15, 15,  2,  2, 15, 15, 15, 15, 15,  2,  2, 15,
    ];

    private static readonly byte[] Bc7Anchor3Subset2 =
    [
         3,  3, 15, 15,  8,  3, 15, 15,  8,  8,  6,  6,  6,  5,  3,  3,
         3,  3,  8, 15,  3,  3,  6, 10,  5,  8,  8,  6,  8,  5, 15, 15,
         8, 15,  3,  5,  6, 10,  8, 15, 15,  3, 15,  5, 15, 15, 15, 15,
         3, 15,  5,  5,  5,  8,  5, 10,  5, 10,  8, 13, 15, 12,  3,  3,
    ];

    private static readonly byte[] Bc7Anchor3Subset3 =
    [
        15,  8,  8,  3, 15, 15,  3,  8, 15, 15, 15, 15, 15, 15, 15,  8,
        15,  8, 15,  3, 15,  8, 15,  8,  3, 15,  6, 10, 15, 15, 10,  8,
        15,  3, 15, 10, 10,  8,  9, 10,  6, 15,  8, 15,  3,  6,  6,  8,
        15,  3, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15,  3, 15, 15,  8,
    ];

    private ref struct BitReader128
    {
        private readonly ulong _lo;
        private readonly ulong _hi;
        private int _bitPos;

        public BitReader128(ReadOnlySpan<byte> blk16)
        {
            _lo = BinaryPrimitives.ReadUInt64LittleEndian(blk16.Slice(0, 8));
            _hi = BinaryPrimitives.ReadUInt64LittleEndian(blk16.Slice(8, 8));
            _bitPos = 0;
        }

        public int Read(int count)
        {
            if (count <= 0) return 0;
            ulong val;
            if (_bitPos + count <= 64)
            {
                val = (_lo >> _bitPos) & ((1ul << count) - 1ul);
            }
            else if (_bitPos >= 64)
            {
                val = (_hi >> (_bitPos - 64)) & ((1ul << count) - 1ul);
            }
            else
            {
                int loBits = 64 - _bitPos;
                int hiBits = count - loBits;
                val = (_lo >> _bitPos) | ((_hi & ((1ul << hiBits) - 1ul)) << loBits);
            }

            _bitPos += count;
            return (int)val;
        }
    }

    private static byte ExpandBits(int value, int bits) =>
        (byte)((value << (8 - bits)) | (value >> (2 * bits - 8)));

    private static byte InterpolateBc7(byte e0, byte e1, int idx, int idxBits)
    {
        int w = idxBits switch
        {
            2 => Bc7Weights2[idx],
            3 => Bc7Weights3[idx],
            _ => Bc7Weights4[idx],
        };
        return (byte)(((64 - w) * e0 + w * e1 + 32) >> 6);
    }

    private static bool DecodeBc7(ReadOnlySpan<byte> src, int w, int h, byte[] dst)
    {
        int bw = (w + 3) / 4;
        int bh = (h + 3) / 4;
        if (src.Length < (long)bw * bh * 16L) return false;
        Span<byte> blkRgba = stackalloc byte[64];
        int off = 0;
        for (int by = 0; by < bh; by++)
        {
            for (int bx = 0; bx < bw; bx++)
            {
                DecodeBc7Block(src.Slice(off, 16), blkRgba);
                BlitBlock4x4(blkRgba, bx, by, w, h, dst);
                off += 16;
            }
        }

        return true;
    }

    private static void DecodeBc7Block(ReadOnlySpan<byte> blk, Span<byte> rgba16)
    {
        byte first = blk[0];
        if (first == 0)
        {
            rgba16.Clear();
            return;
        }

        int mode = BitOperations.TrailingZeroCount((uint)first);
        if (mode > 7)
        {
            rgba16.Clear();
            return;
        }

        Bc7ModeInfo mi = Bc7Modes[mode];
        var br = new BitReader128(blk);
        _ = br.Read(mode + 1);

        int part = br.Read(mi.PartBits);
        int rot = br.Read(mi.RotBits);
        int idxSel = br.Read(mi.IdxSelBits);

        int epCount = mi.Subsets * 2;
        Span<int> epR = stackalloc int[6];
        Span<int> epG = stackalloc int[6];
        Span<int> epB = stackalloc int[6];
        Span<int> epA = stackalloc int[6];

        for (int i = 0; i < epCount; i++) epR[i] = br.Read(mi.ColorBits);
        for (int i = 0; i < epCount; i++) epG[i] = br.Read(mi.ColorBits);
        for (int i = 0; i < epCount; i++) epB[i] = br.Read(mi.ColorBits);
        if (mi.AlphaBits > 0)
        {
            for (int i = 0; i < epCount; i++) epA[i] = br.Read(mi.AlphaBits);
        }
        else
        {
            for (int i = 0; i < epCount; i++) epA[i] = 255;
        }

        int colorTotalBits = mi.ColorBits;
        int alphaTotalBits = mi.AlphaBits;
        if (mi.EndpointPBits != 0)
        {
            for (int i = 0; i < epCount; i++)
            {
                int p = br.Read(1);
                epR[i] = (epR[i] << 1) | p;
                epG[i] = (epG[i] << 1) | p;
                epB[i] = (epB[i] << 1) | p;
                if (mi.AlphaBits > 0) epA[i] = (epA[i] << 1) | p;
            }

            colorTotalBits++;
            if (mi.AlphaBits > 0) alphaTotalBits++;
        }
        else if (mi.SharedPBits != 0)
        {
            for (int s = 0; s < mi.Subsets; s++)
            {
                int p = br.Read(1);
                int e0 = s * 2;
                int e1 = e0 + 1;
                epR[e0] = (epR[e0] << 1) | p;
                epR[e1] = (epR[e1] << 1) | p;
                epG[e0] = (epG[e0] << 1) | p;
                epG[e1] = (epG[e1] << 1) | p;
                epB[e0] = (epB[e0] << 1) | p;
                epB[e1] = (epB[e1] << 1) | p;
            }

            colorTotalBits++;
        }

        Span<byte> r8 = stackalloc byte[6];
        Span<byte> g8 = stackalloc byte[6];
        Span<byte> b8 = stackalloc byte[6];
        Span<byte> a8 = stackalloc byte[6];
        for (int i = 0; i < epCount; i++)
        {
            r8[i] = ExpandBits(epR[i], colorTotalBits);
            g8[i] = ExpandBits(epG[i], colorTotalBits);
            b8[i] = ExpandBits(epB[i], colorTotalBits);
            a8[i] = alphaTotalBits > 0 ? ExpandBits(epA[i], alphaTotalBits) : (byte)255;
        }

        int anchor1 = mi.Subsets == 2
            ? Bc7Anchor2[part]
            : (mi.Subsets == 3 ? Bc7Anchor3Subset2[part] : -1);
        int anchor2 = mi.Subsets == 3 ? Bc7Anchor3Subset3[part] : -1;

        Span<byte> idx1 = stackalloc byte[16];
        Span<byte> idx2 = stackalloc byte[16];
        for (int i = 0; i < 16; i++)
        {
            bool isAnchor = i == 0 || i == anchor1 || i == anchor2;
            idx1[i] = (byte)br.Read(isAnchor ? mi.IndexBits - 1 : mi.IndexBits);
        }

        if (mi.AlphaIndexBits > 0)
        {
            for (int i = 0; i < 16; i++)
            {
                idx2[i] = (byte)br.Read(i == 0 ? mi.AlphaIndexBits - 1 : mi.AlphaIndexBits);
            }
        }

        for (int i = 0; i < 16; i++)
        {
            int sub = mi.Subsets switch
            {
                2 => (Bc7Part2[part] >> i) & 1,
                3 => (int)((Bc7Part3[part] >> (2 * i)) & 3u),
                _ => 0,
            };
            int e0 = sub * 2;
            int e1 = e0 + 1;

            int cIdx;
            int cBits;
            int aIdx;
            int aBits;
            if (mi.AlphaIndexBits == 0)
            {
                cIdx = idx1[i];
                cBits = mi.IndexBits;
                aIdx = idx1[i];
                aBits = mi.IndexBits;
            }
            else if (idxSel == 0)
            {
                cIdx = idx1[i];
                cBits = mi.IndexBits;
                aIdx = idx2[i];
                aBits = mi.AlphaIndexBits;
            }
            else
            {
                cIdx = idx2[i];
                cBits = mi.AlphaIndexBits;
                aIdx = idx1[i];
                aBits = mi.IndexBits;
            }

            byte r = InterpolateBc7(r8[e0], r8[e1], cIdx, cBits);
            byte g = InterpolateBc7(g8[e0], g8[e1], cIdx, cBits);
            byte b = InterpolateBc7(b8[e0], b8[e1], cIdx, cBits);
            byte a = mi.AlphaBits > 0 ? InterpolateBc7(a8[e0], a8[e1], aIdx, aBits) : (byte)255;

            switch (rot)
            {
                case 1: (r, a) = (a, r); break;
                case 2: (g, a) = (a, g); break;
                case 3: (b, a) = (a, b); break;
            }

            int o = i * 4;
            rgba16[o] = r;
            rgba16[o + 1] = g;
            rgba16[o + 2] = b;
            rgba16[o + 3] = a;
        }
    }
}
