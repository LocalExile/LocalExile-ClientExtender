using System.Buffers.Binary;
using System.IO.Compression;

namespace LocalExile.Client.AssetPipeline.Dds;

/// <summary>
/// Supported image container formats decoded natively by <see cref="PureImageCodec"/> without external CLI dependencies.
/// </summary>
public enum ImageContainerFormat
{
    Unknown = 0,
    Png = 1,
    Bmp = 2,
    Tga = 3,
    Dds = 4,
}

/// <summary>
/// Pure-C# image decoder and PNG encoder supporting PNG (RFC 2083 incl. Adam7 &amp; all color/bit-depth modes),
/// BMP (8/16/24/32-bit, BI_RGB &amp; BI_BITFIELDS), TGA (uncompressed &amp; RLE, 8/15/16/24/32-bit),
/// and DDS (legacy &amp; DX10: RGBA8, BGRA8, BC1/DXT1, BC2/DXT3, BC3/DXT5, BC4, BC5, and full 8-mode BC7).
/// </summary>
public static class PureImageCodec
{
    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private const uint DdsMagic = 0x20534444u; // "DDS "
    private const uint FourCcDx10 = 0x30315844u; // "DX10"
    private const uint FourCcDxt1 = 0x31545844u; // "DXT1"
    private const uint FourCcDxt3 = 0x33545844u; // "DXT3"
    private const uint FourCcDxt5 = 0x35545844u; // "DXT5"
    private const uint FourCcAti1 = 0x31495441u; // "ATI1"
    private const uint FourCcBc4U = 0x55344342u; // "BC4U"
    private const uint FourCcBc4S = 0x53344342u; // "BC4S"
    private const uint FourCcAti2 = 0x32495441u; // "ATI2"
    private const uint FourCcBc5U = 0x55354342u; // "BC5U"
    private const uint FourCcBc5S = 0x53354342u; // "BC5S"

    private static readonly uint[] Crc32Table = BuildCrc32Table();

    /// <summary>
    /// Detects the image container format from leading magic bytes (with optional file extension hint for TGA).
    /// </summary>
    public static ImageContainerFormat DetectFormat(ReadOnlySpan<byte> data, string? fileExtension = null)
    {
        if (data.Length >= 8 && data[..8].SequenceEqual(PngSignature))
        {
            return ImageContainerFormat.Png;
        }

        if (data.Length >= 4 && BinaryPrimitives.ReadUInt32LittleEndian(data[..4]) == DdsMagic)
        {
            return ImageContainerFormat.Dds;
        }

        if (data.Length >= 14 && data[0] == (byte)'B' && data[1] == (byte)'M')
        {
            return ImageContainerFormat.Bmp;
        }

        if (string.Equals(fileExtension, ".tga", StringComparison.OrdinalIgnoreCase))
        {
            return ImageContainerFormat.Tga;
        }

        if (LooksLikeTga(data))
        {
            return ImageContainerFormat.Tga;
        }

        return ImageContainerFormat.Unknown;
    }

    /// <summary>
    /// Decodes a PNG, BMP, TGA, or DDS file directly into an <see cref="RgbaImage"/> using pure C#.
    /// </summary>
    public static RgbaImage DecodeFile(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Source image not found: '{path}'.", path);
        }

        byte[] bytes = File.ReadAllBytes(path);
        return Decode(bytes, Path.GetExtension(path));
    }

    /// <summary>
    /// Decodes PNG, BMP, TGA, or DDS bytes into an <see cref="RgbaImage"/>.
    /// </summary>
    public static RgbaImage Decode(ReadOnlySpan<byte> data, string? fileExtension = null)
    {
        if (!TryDecode(data, fileExtension, out RgbaImage? image))
        {
            throw new NotSupportedException(
                $"Unsupported image format (ext='{fileExtension ?? ""}', length={data.Length}). Supported built-in formats: PNG, BMP, TGA, DDS.");
        }

        return image!;
    }

    /// <summary>
    /// Attempts to decode PNG, BMP, TGA, or DDS bytes natively in pure C#. Returns <see langword="false"/> for other formats (e.g. JPEG/WebP).
    /// </summary>
    public static bool TryDecode(ReadOnlySpan<byte> data, string? fileExtension, out RgbaImage? image)
    {
        ImageContainerFormat format = DetectFormat(data, fileExtension);
        switch (format)
        {
            case ImageContainerFormat.Png:
                image = DecodePng(data);
                return true;
            case ImageContainerFormat.Bmp:
                image = DecodeBmp(data);
                return true;
            case ImageContainerFormat.Tga:
                image = DecodeTga(data);
                return true;
            case ImageContainerFormat.Dds:
                image = DecodeDds(data);
                return true;
            default:
                image = null;
                return false;
        }
    }

    #region PNG Codec

    /// <summary>
    /// Encodes an <see cref="RgbaImage"/> into a standard 8-bit RGBA PNG byte array (filter 0, zlib deflate).
    /// </summary>
    public static byte[] EncodePng(RgbaImage image)
    {
        ArgumentNullException.ThrowIfNull(image);

        using var ms = new MemoryStream();
        ms.Write(PngSignature);

        byte[] ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), image.Width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), image.Height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 6; // RGBA
        ihdr[10] = 0; // compression
        ihdr[11] = 0; // filter
        ihdr[12] = 0; // non-interlaced
        WritePngChunk(ms, "IHDR"u8, ihdr);

        byte[] idatPayload;
        using (var zlibOut = new MemoryStream())
        {
            using (var zlib = new ZLibStream(zlibOut, CompressionLevel.Fastest, leaveOpen: true))
            {
                int rowBytes = image.Width * 4;
                for (int y = 0; y < image.Height; y++)
                {
                    zlib.WriteByte(0); // filter None
                    zlib.Write(image.Pixels, y * rowBytes, rowBytes);
                }
            }

            idatPayload = zlibOut.ToArray();
        }

        WritePngChunk(ms, "IDAT"u8, idatPayload);
        WritePngChunk(ms, "IEND"u8, ReadOnlySpan<byte>.Empty);
        return ms.ToArray();
    }

    /// <summary>
    /// Decodes an RFC 2083 PNG byte stream into an <see cref="RgbaImage"/>.
    /// </summary>
    public static RgbaImage DecodePng(ReadOnlySpan<byte> data)
    {
        if (data.Length < 33 || !data[..8].SequenceEqual(PngSignature))
        {
            throw new InvalidDataException("Invalid PNG signature.");
        }

        int width = 0;
        int height = 0;
        int bitDepth = 0;
        int colorType = 0;
        int interlace = 0;
        bool hasIhdr = false;
        byte[]? palette = null;
        byte[]? trns = null;
        using var idatStream = new MemoryStream();

        int pos = 8;
        bool ended = false;
        while (data.Length - pos >= 12)
        {
            uint declaredLen = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
            ReadOnlySpan<byte> chunkType = data.Slice(pos + 4, 4);
            pos += 8;

            // Compared unsigned against what is left, so a length near 2^32 can neither overflow nor wrap the bound.
            if (declaredLen > (uint)(data.Length - pos - 4))
            {
                throw new InvalidDataException($"Truncated PNG chunk at offset {pos - 8}.");
            }

            int chunkLen = (int)declaredLen;

            ReadOnlySpan<byte> payload = data.Slice(pos, chunkLen);
            pos += chunkLen + 4;
            uint crc = ~UpdateCrc32(UpdateCrc32(uint.MaxValue, chunkType), payload);
            if (BinaryPrimitives.ReadUInt32BigEndian(data[(pos - 4)..]) != crc)
            {
                // Like libpng: a damaged chunk this decoder does not read (tEXt, gAMA, ...) is skipped.
                if (hasIhdr && !chunkType.SequenceEqual("IHDR"u8) && !chunkType.SequenceEqual("PLTE"u8) && !chunkType.SequenceEqual("tRNS"u8) &&
                    !chunkType.SequenceEqual("IDAT"u8) && !chunkType.SequenceEqual("IEND"u8))
                {
                    continue;
                }

                string chunkName = new([.. chunkType.ToArray().Select(b => b is >= 0x20 and <= 0x7E ? (char)b : '?')]);
                throw new InvalidDataException($"PNG {chunkName} CRC mismatch.");
            }

            if (chunkType.SequenceEqual("IHDR"u8))
            {
                // The spec allows exactly one IHDR, as the first chunk; a later one would change the size after it was checked.
                if (hasIhdr || pos - chunkLen - 12 != 8)
                {
                    throw new InvalidDataException("PNG IHDR must be the first and only header chunk.");
                }

                if (chunkLen != 13)
                {
                    throw new InvalidDataException($"Invalid PNG IHDR length {chunkLen}.");
                }

                width = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(0, 4));
                height = BinaryPrimitives.ReadInt32BigEndian(payload.Slice(4, 4));
                bitDepth = payload[8];
                colorType = payload[9];
                byte comp = payload[10];
                byte filt = payload[11];
                interlace = payload[12];
                if (width <= 0 || height <= 0 || comp != 0 || filt != 0 || (interlace != 0 && interlace != 1))
                {
                    throw new InvalidDataException($"Unsupported PNG IHDR parameters ({width}x{height}, comp={comp}, filt={filt}, interlace={interlace}).");
                }

                hasIhdr = true;
            }
            else if (!hasIhdr)
            {
                throw new InvalidDataException("PNG IHDR must be the first and only header chunk.");
            }
            else if (chunkType.SequenceEqual("PLTE"u8))
            {
                if (palette is not null || chunkLen is 0 or > 768 || chunkLen % 3 != 0)
                {
                    throw new InvalidDataException("Invalid or duplicate PNG PLTE chunk.");
                }

                palette = payload.ToArray();
            }
            else if (chunkType.SequenceEqual("tRNS"u8))
            {
                if (trns is not null || chunkLen > 256)
                {
                    throw new InvalidDataException("Invalid or duplicate PNG tRNS chunk.");
                }

                trns = payload.ToArray();
            }
            else if (chunkType.SequenceEqual("IDAT"u8))
            {
                idatStream.Write(payload);
            }
            else if (chunkType.SequenceEqual("IEND"u8))
            {
                // Bytes after IEND (a trailing newline) are ignored, as other PNG readers do.
                ended = chunkLen == 0;
                break;
            }
        }

        if (!hasIhdr)
        {
            throw new InvalidDataException("PNG missing required IHDR chunk.");
        }

        int channels = colorType switch
        {
            0 => 1, // Grayscale
            2 => 3, // RGB
            3 => 1, // Indexed
            4 => 2, // Grayscale + Alpha
            6 => 4, // RGBA
            _ => throw new InvalidDataException($"Unsupported PNG color type {colorType}."),
        };

        // Only the pairs the PNG spec allows; others would make the scanline shorter than the pixel reads.
        if (!PngDepthAllowed(colorType, bitDepth))
        {
            throw new InvalidDataException($"Unsupported PNG bit depth {bitDepth} for color type {colorType}.");
        }

        if (colorType == 3 && palette is null)
        {
            throw new InvalidDataException("Indexed PNG (color type 3) missing PLTE chunk.");
        }

        // Bound the inflate by what the IHDR can need (interlaced passes add at most one filter byte per row per pass),
        // so a small zlib bomb cannot grow the buffer toward 2 GB.
        // The RGBA output must fit an array; check it before inflating anything.
        // A row's bit count must fit an int too (the pass decoder sizes its scanline buffers from it).
        if ((long)width * height * 4 > Array.MaxLength || (long)width * channels * bitDepth > int.MaxValue)
        {
            throw new InvalidDataException($"PNG image {width}x{height} is too large to decode.");
        }

        long inflateLimit = PngInflateLimit(width, height, channels, bitDepth);
        if (inflateLimit > Array.MaxLength)
        {
            throw new InvalidDataException($"PNG image {width}x{height} is too large to decode.");
        }

        // Grow the buffer only as data actually arrives (no 2x MemoryStream growth, no copy), so a header that
        // promises a huge image costs nothing until its data is there.
        byte[] rawInflated = [];
        int inflated = 0;
        idatStream.Position = 0;
        using (var zlib = new ZLibStream(idatStream, CompressionMode.Decompress))
        {
            while (true)
            {
                if (inflated == rawInflated.Length)
                {
                    if (inflated == inflateLimit)
                    {
                        if (zlib.ReadByte() >= 0)
                        {
                            throw new InvalidDataException($"PNG image data inflates past the {inflateLimit} bytes a {width}x{height} image needs.");
                        }

                        break;
                    }

                    Array.Resize(ref rawInflated, (int)Math.Min(inflateLimit, Math.Max(65536L, (long)rawInflated.Length * 2)));
                }

                int read = zlib.Read(rawInflated, inflated, rawInflated.Length - inflated);
                if (read == 0)
                {
                    break;
                }

                inflated += read;
            }
        }

        // Every row needs its filter byte and its pixels; anything shorter is truncated data.
        ReadOnlySpan<(int X, int Y, int Dx, int Dy)> passes = interlace == 0
            ? [(0, 0, 1, 1)]
            : [(0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4), (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2)];
        long rowsNeeded = 0;
        foreach (var (x, y, dx, dy) in passes)
        {
            int passW = (width - x + dx - 1) / dx;
            int passH = (height - y + dy - 1) / dy;
            if (passW > 0 && passH > 0)
            {
                rowsNeeded += passH * (1 + ((long)passW * channels * bitDepth + 7) / 8);
            }
        }

        if (inflated < rowsNeeded)
        {
            throw new InvalidDataException($"PNG image data is truncated ({inflated} of {rowsNeeded} bytes for {width}x{height}).");
        }

        // Read in place (no trimmed copy), so the inflated rows and the RGBA output are the only big buffers.
        ReadOnlySpan<byte> raw = rawInflated.AsSpan(0, inflated);
        if (!ended || inflated != rowsNeeded)
        {
            throw new InvalidDataException("PNG has no terminal IEND or has extra image data.");
        }

        byte[] rgba = new byte[width * height * 4];

        int bytesPerPixel = Math.Max(1, (channels * bitDepth + 7) / 8);

        int rawOffset = 0;
        foreach (var (x, y, dx, dy) in passes)
        {
            int passW = (width - x + dx - 1) / dx;
            int passH = (height - y + dy - 1) / dy;
            if (passW > 0 && passH > 0)
            {
                rawOffset = DecodePngPass(raw, rawOffset, passW, passH, x, y, dx, dy, width,
                    colorType, bitDepth, channels, bytesPerPixel, palette, trns, rgba);
            }
        }

        return new RgbaImage(width, height, rgba);
    }

    /// <summary>Most bytes a PNG of this header can inflate to: every row's filter byte and pixels, plus what Adam7
    /// passes add (at most one filter byte and one rounded byte per row per pass).</summary>
    internal static long PngInflateLimit(int width, int height, int channels, int bitDepth) =>
        checked(((long)height * ((((long)width * channels * bitDepth) + 7) / 8 + 1)) + (7L * ((long)height + 7)) + 64);

    /// <summary>Whether the PNG spec allows this colour type and bit depth together (unknown colour types: false).</summary>
    internal static bool PngDepthAllowed(int colorType, int bitDepth) => colorType switch
    {
        0 => bitDepth is 1 or 2 or 4 or 8 or 16,
        3 => bitDepth is 1 or 2 or 4 or 8,
        2 or 4 or 6 => bitDepth is 8 or 16,
        _ => false,
    };

    private static int DecodePngPass(
        ReadOnlySpan<byte> raw,
        int offset,
        int passW,
        int passH,
        int startX,
        int startY,
        int stepX,
        int stepY,
        int fullWidth,
        int colorType,
        int bitDepth,
        int channels,
        int bpp,
        byte[]? palette,
        byte[]? trns,
        byte[] rgba)
    {
        int stride = (int)(((long)passW * channels * bitDepth + 7) / 8);
        byte[] prev = new byte[stride];
        byte[] curr = new byte[stride];

        for (int y = 0; y < passH; y++)
        {
            if (stride >= raw.Length - offset)
            {
                throw new InvalidDataException($"Truncated PNG scanline data at row {y}.");
            }

            byte filter = raw[offset++];
            raw.Slice(offset, stride).CopyTo(curr);
            offset += stride;

            UnfilterPngScanline(filter, curr, prev, bpp);

            int dstY = startY + (y * stepY);
            for (int x = 0; x < passW; x++)
            {
                int dstX = startX + (x * stepX);
                int di = ((dstY * fullWidth) + dstX) * 4;
                DecodePngPixel(curr, x, colorType, bitDepth, palette, trns, rgba.AsSpan(di, 4));
            }

            (prev, curr) = (curr, prev);
        }

        return offset;
    }

    private static void UnfilterPngScanline(byte filter, byte[] curr, byte[] prev, int bpp)
    {
        switch (filter)
        {
            case 0: // None
                break;
            case 1: // Sub
                for (int i = bpp; i < curr.Length; i++)
                {
                    curr[i] = (byte)(curr[i] + curr[i - bpp]);
                }

                break;
            case 2: // Up
                for (int i = 0; i < curr.Length; i++)
                {
                    curr[i] = (byte)(curr[i] + prev[i]);
                }

                break;
            case 3: // Average
                for (int i = 0; i < curr.Length; i++)
                {
                    int left = i >= bpp ? curr[i - bpp] : 0;
                    int up = prev[i];
                    curr[i] = (byte)(curr[i] + ((left + up) >> 1));
                }

                break;
            case 4: // Paeth
                for (int i = 0; i < curr.Length; i++)
                {
                    int a = i >= bpp ? curr[i - bpp] : 0;
                    int b = prev[i];
                    int c = i >= bpp ? prev[i - bpp] : 0;
                    curr[i] = (byte)(curr[i] + PaethPredictor(a, b, c));
                }

                break;
            default:
                throw new InvalidDataException($"Unknown PNG scanline filter type {filter}.");
        }
    }

    private static int PaethPredictor(int a, int b, int c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a);
        int pb = Math.Abs(p - b);
        int pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc) return a;
        return pb <= pc ? b : c;
    }

    private static void DecodePngPixel(
        byte[] scanline,
        int x,
        int colorType,
        int bitDepth,
        byte[]? palette,
        byte[]? trns,
        Span<byte> dst)
    {
        switch (colorType)
        {
            case 0: // Grayscale
                {
                    int rawVal = ReadPngSample(scanline, x, bitDepth);
                    byte gray = ScalePngSample(rawVal, bitDepth);
                    byte alpha = 255;
                    if (trns is { Length: >= 2 } && rawVal == BinaryPrimitives.ReadUInt16BigEndian(trns.AsSpan(0, 2)))
                    {
                        alpha = 0;
                    }

                    dst[0] = gray;
                    dst[1] = gray;
                    dst[2] = gray;
                    dst[3] = alpha;
                    break;
                }

            case 2: // RGB
                {
                    int rRaw, gRaw, bRaw;
                    if (bitDepth == 16)
                    {
                        int o = x * 6;
                        rRaw = BinaryPrimitives.ReadUInt16BigEndian(scanline.AsSpan(o, 2));
                        gRaw = BinaryPrimitives.ReadUInt16BigEndian(scanline.AsSpan(o + 2, 2));
                        bRaw = BinaryPrimitives.ReadUInt16BigEndian(scanline.AsSpan(o + 4, 2));
                    }
                    else
                    {
                        int o = x * 3;
                        rRaw = scanline[o];
                        gRaw = scanline[o + 1];
                        bRaw = scanline[o + 2];
                    }

                    byte alpha = 255;
                    if (trns is { Length: >= 6 } &&
                        rRaw == BinaryPrimitives.ReadUInt16BigEndian(trns.AsSpan(0, 2)) &&
                        gRaw == BinaryPrimitives.ReadUInt16BigEndian(trns.AsSpan(2, 2)) &&
                        bRaw == BinaryPrimitives.ReadUInt16BigEndian(trns.AsSpan(4, 2)))
                    {
                        alpha = 0;
                    }

                    dst[0] = bitDepth == 16 ? (byte)(rRaw >> 8) : (byte)rRaw;
                    dst[1] = bitDepth == 16 ? (byte)(gRaw >> 8) : (byte)gRaw;
                    dst[2] = bitDepth == 16 ? (byte)(bRaw >> 8) : (byte)bRaw;
                    dst[3] = alpha;
                    break;
                }

            case 3: // Indexed
                {
                    int idx = ReadPngSample(scanline, x, bitDepth);
                    int pOff = idx * 3;
                    if (palette is not null && pOff + 2 < palette.Length)
                    {
                        dst[0] = palette[pOff];
                        dst[1] = palette[pOff + 1];
                        dst[2] = palette[pOff + 2];
                    }
                    else
                    {
                        throw new InvalidDataException($"PNG palette index {idx} is out of range.");
                    }

                    dst[3] = trns is not null && idx < trns.Length ? trns[idx] : (byte)255;
                    break;
                }

            case 4: // Grayscale + Alpha
                {
                    if (bitDepth == 16)
                    {
                        int o = x * 4;
                        byte g = scanline[o];
                        dst[0] = g;
                        dst[1] = g;
                        dst[2] = g;
                        dst[3] = scanline[o + 2];
                    }
                    else
                    {
                        int o = x * 2;
                        byte g = scanline[o];
                        dst[0] = g;
                        dst[1] = g;
                        dst[2] = g;
                        dst[3] = scanline[o + 1];
                    }

                    break;
                }

            case 6: // RGBA
                {
                    if (bitDepth == 16)
                    {
                        int o = x * 8;
                        dst[0] = scanline[o];
                        dst[1] = scanline[o + 2];
                        dst[2] = scanline[o + 4];
                        dst[3] = scanline[o + 6];
                    }
                    else
                    {
                        int o = x * 4;
                        dst[0] = scanline[o];
                        dst[1] = scanline[o + 1];
                        dst[2] = scanline[o + 2];
                        dst[3] = scanline[o + 3];
                    }

                    break;
                }
        }
    }

    private static int ReadPngSample(byte[] scanline, int index, int bitDepth) => bitDepth switch
    {
        8 => scanline[index],
        16 => BinaryPrimitives.ReadUInt16BigEndian(scanline.AsSpan(index * 2, 2)),
        4 => (scanline[index >> 1] >> (4 - ((index & 1) * 4))) & 0x0F,
        2 => (scanline[index >> 2] >> (6 - ((index & 3) * 2))) & 0x03,
        1 => (scanline[index >> 3] >> (7 - (index & 7))) & 0x01,
        _ => 0,
    };

    private static byte ScalePngSample(int value, int bitDepth) => bitDepth switch
    {
        16 => (byte)(value >> 8),
        8 => (byte)value,
        4 => (byte)(value * 17),
        2 => (byte)(value * 85),
        1 => (byte)(value * 255),
        _ => 0,
    };

    internal static void WritePngChunk(Stream output, ReadOnlySpan<byte> type4, ReadOnlySpan<byte> data)
    {
        Span<byte> lenBuf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lenBuf, data.Length);
        output.Write(lenBuf);
        output.Write(type4);
        output.Write(data);

        uint crc = 0xFFFFFFFFu;
        crc = UpdateCrc32(crc, type4);
        crc = UpdateCrc32(crc, data);
        crc ^= 0xFFFFFFFFu;

        Span<byte> crcBuf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBuf, crc);
        output.Write(crcBuf);
    }

    private static uint[] BuildCrc32Table()
    {
        uint[] table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
            }

            table[n] = c;
        }

        return table;
    }

    private static uint UpdateCrc32(uint crc, ReadOnlySpan<byte> data)
    {
        for (int i = 0; i < data.Length; i++)
        {
            crc = Crc32Table[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
        }

        return crc;
    }

    #endregion

    #region BMP Decoder

    private const int MaxImageDimension = 16384;
    private const long MaxDecodedPixels = 256L * 1024 * 1024;

    /// <summary>
    /// Decodes a Windows BMP file (8-bit paletted, 16-bit, 24-bit BGR, 32-bit BGRA / BI_BITFIELDS; top-down or bottom-up).
    /// </summary>
    public static RgbaImage DecodeBmp(ReadOnlySpan<byte> data)
    {
        if (data.Length < 26 || data[0] != (byte)'B' || data[1] != (byte)'M')
        {
            throw new InvalidDataException("Invalid BMP header.");
        }

        uint pixelOffsetU32 = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(10, 4));
        uint dibSizeU32 = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(14, 4));
        if (pixelOffsetU32 > (uint)data.Length || dibSizeU32 > (uint)data.Length ||
            14L + dibSizeU32 > data.Length)
        {
            throw new InvalidDataException("Truncated BMP DIB header or pixel offset out of range.");
        }

        int pixelOffset = (int)pixelOffsetU32;
        int dibSize = (int)dibSizeU32;

        int width;
        int rawHeight;
        int bpp;
        uint compression = 0;
        uint colorsUsed = 0;
        uint rMask = 0, gMask = 0, bMask = 0, aMask = 0;

        if (dibSize == 12)
        {
            width = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(18, 2));
            rawHeight = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(20, 2));
            bpp = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(24, 2));
        }
        else if (dibSize >= 40)
        {
            width = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(18, 4));
            rawHeight = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(22, 4));
            bpp = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(28, 2));
            compression = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(30, 4));
            colorsUsed = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(46, 4));

            if (compression is 3 or 6) // BI_BITFIELDS / BI_ALPHABITFIELDS
            {
                int maskOff = dibSize >= 52 ? 54 : 14 + dibSize;
                if (maskOff + 12 <= data.Length)
                {
                    rMask = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(maskOff, 4));
                    gMask = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(maskOff + 4, 4));
                    bMask = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(maskOff + 8, 4));
                }

                if ((dibSize >= 56 || compression == 6) && maskOff + 16 <= data.Length)
                {
                    aMask = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(maskOff + 12, 4));
                }
            }
            else if (dibSize >= 56)
            {
                aMask = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(66, 4));
            }
        }
        else
        {
            throw new InvalidDataException($"Unsupported BMP DIB header size {dibSize}.");
        }

        if (width <= 0 || rawHeight == 0 || rawHeight == int.MinValue)
        {
            throw new InvalidDataException($"Invalid BMP dimensions {width}x{rawHeight}.");
        }

        if (compression is not (0 or 3 or 6))
        {
            throw new NotSupportedException(
                $"Unsupported BMP compression mode {compression} (only BI_RGB and BI_BITFIELDS are supported).");
        }

        if (bpp is not (8 or 16 or 24 or 32))
        {
            throw new NotSupportedException($"Unsupported BMP bit depth {bpp}.");
        }

        bool topDown = rawHeight < 0;
        int height = Math.Abs(rawHeight);
        if (width > MaxImageDimension || height > MaxImageDimension ||
            (long)width * height > MaxDecodedPixels)
        {
            throw new InvalidDataException($"BMP dimensions {width}x{height} exceed supported limits.");
        }

        long rowStrideLong = (((long)width * bpp + 31L) / 32L) * 4L;
        if (rowStrideLong <= 0 || rowStrideLong > int.MaxValue ||
            pixelOffset + (rowStrideLong * height) > data.Length)
        {
            throw new InvalidDataException("Truncated BMP pixel data.");
        }

        int rowStride = (int)rowStrideLong;

        byte[]? palette = null;
        int paletteEntrySize = dibSize == 12 ? 3 : 4;
        if (bpp == 8)
        {
            int palOffset = 14 + dibSize;
            int palEntries = colorsUsed is > 0u and <= 256u ? (int)colorsUsed : 256;
            long palBytes = (long)palEntries * paletteEntrySize;
            if (palOffset + palBytes <= data.Length)
            {
                palette = data.Slice(palOffset, (int)palBytes).ToArray();
            }
        }

        byte[] rgba = new byte[checked(width * height * 4)];
        bool anyNonZeroAlpha = false;

        for (int y = 0; y < height; y++)
        {
            int srcRow = topDown ? y : (height - 1 - y);
            int rowStart = pixelOffset + (srcRow * rowStride);

            for (int x = 0; x < width; x++)
            {
                int di = ((y * width) + x) * 4;
                switch (bpp)
                {
                    case 8:
                        {
                            int idx = data[rowStart + x];
                            if (palette is not null && (idx * paletteEntrySize) + 2 < palette.Length)
                            {
                                int po = idx * paletteEntrySize;
                                rgba[di] = palette[po + 2];
                                rgba[di + 1] = palette[po + 1];
                                rgba[di + 2] = palette[po];
                            }
                            else
                            {
                                rgba[di] = rgba[di + 1] = rgba[di + 2] = (byte)idx;
                            }

                            rgba[di + 3] = 255;
                            break;
                        }

                    case 16:
                        {
                            uint val = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(rowStart + (x * 2), 2));
                            if (compression is 3 or 6 && (rMask | gMask | bMask) != 0)
                            {
                                rgba[di] = ExtractMaskedByte(val, rMask);
                                rgba[di + 1] = ExtractMaskedByte(val, gMask);
                                rgba[di + 2] = ExtractMaskedByte(val, bMask);
                                rgba[di + 3] = aMask != 0 ? ExtractMaskedByte(val, aMask) : (byte)255;
                            }
                            else
                            {
                                // X1R5G5B5
                                int r5 = (int)((val >> 10) & 0x1F);
                                int g5 = (int)((val >> 5) & 0x1F);
                                int b5 = (int)(val & 0x1F);
                                rgba[di] = (byte)((r5 << 3) | (r5 >> 2));
                                rgba[di + 1] = (byte)((g5 << 3) | (g5 >> 2));
                                rgba[di + 2] = (byte)((b5 << 3) | (b5 >> 2));
                                rgba[di + 3] = 255;
                            }

                            break;
                        }

                    case 24:
                        {
                            int so = rowStart + (x * 3);
                            rgba[di] = data[so + 2];
                            rgba[di + 1] = data[so + 1];
                            rgba[di + 2] = data[so];
                            rgba[di + 3] = 255;
                            break;
                        }

                    case 32:
                        {
                            int so = rowStart + (x * 4);
                            if (compression is 3 or 6 && (rMask | gMask | bMask) != 0)
                            {
                                uint val = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(so, 4));
                                rgba[di] = ExtractMaskedByte(val, rMask);
                                rgba[di + 1] = ExtractMaskedByte(val, gMask);
                                rgba[di + 2] = ExtractMaskedByte(val, bMask);
                                byte a = aMask != 0 ? ExtractMaskedByte(val, aMask) : (byte)255;
                                rgba[di + 3] = a;
                                if (a != 0) anyNonZeroAlpha = true;
                            }
                            else
                            {
                                rgba[di] = data[so + 2];
                                rgba[di + 1] = data[so + 1];
                                rgba[di + 2] = data[so];
                                byte a = data[so + 3];
                                rgba[di + 3] = a;
                                if (a != 0) anyNonZeroAlpha = true;
                            }

                            break;
                        }

                    default:
                        throw new NotSupportedException($"Unsupported BMP bit depth {bpp}.");
                }
            }
        }

        // Standard 32-bit BI_RGB BMPs with all-zero alpha channel represent BGRX (fully opaque).
        if (bpp == 32 && !anyNonZeroAlpha && aMask == 0)
        {
            for (int i = 3; i < rgba.Length; i += 4)
            {
                rgba[i] = 255;
            }
        }

        return new RgbaImage(width, height, rgba);
    }

    #endregion

    #region TGA Decoder

    private static bool LooksLikeTga(ReadOnlySpan<byte> data)
    {
        if (data.Length < 18)
        {
            return false;
        }

        // Check TGA v2 footer first if available.
        if (data.Length >= 44 && data[^18..].SequenceEqual("TRUEVISION-XFILE.\0"u8))
        {
            return true;
        }

        byte colorMapType = data[1];
        byte imageType = data[2];
        ushort width = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(12, 2));
        ushort height = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(14, 2));
        byte bpp = data[16];
        return colorMapType <= 1
            && imageType is 1 or 2 or 3 or 9 or 10 or 11
            && width > 0 && height > 0
            && bpp is 8 or 15 or 16 or 24 or 32;
    }

    /// <summary>
    /// Decodes a Truevision TGA image (uncompressed or RLE, true-color, color-mapped, or grayscale; 8/15/16/24/32-bit).
    /// </summary>
    public static RgbaImage DecodeTga(ReadOnlySpan<byte> data)
    {
        if (data.Length < 18)
        {
            throw new InvalidDataException("TGA file too short (< 18 bytes).");
        }

        int idLength = data[0];
        int colorMapType = data[1];
        int imageType = data[2];
        int colorMapFirst = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(3, 2));
        int colorMapLength = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(5, 2));
        int colorMapEntryBits = data[7];
        int width = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(12, 2));
        int height = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(14, 2));
        int bpp = data[16];
        byte descriptor = data[17];
        bool topOrigin = (descriptor & 0x20) != 0;
        bool rightOrigin = (descriptor & 0x10) != 0;

        if (width <= 0 || height <= 0 || width > MaxImageDimension || height > MaxImageDimension ||
            (long)width * height > MaxDecodedPixels)
        {
            throw new InvalidDataException($"Invalid TGA dimensions {width}x{height}.");
        }

        if (imageType is not (1 or 2 or 3 or 9 or 10 or 11))
        {
            throw new NotSupportedException($"Unsupported TGA image type {imageType}.");
        }

        bool isRle = imageType >= 9;
        int baseType = isRle ? imageType - 8 : imageType; // 1=indexed, 2=truecolor, 3=grayscale
        int bytesPerPixel = (bpp + 7) / 8;
        if (bytesPerPixel is < 1 or > 4)
        {
            throw new NotSupportedException($"Unsupported TGA pixel depth {bpp}.");
        }

        int pos = 18 + idLength;
        if (pos > data.Length)
        {
            throw new InvalidDataException("Truncated TGA image ID.");
        }

        byte[]? colorMap = null;
        int colorMapEntryBytes = (colorMapEntryBits + 7) / 8;
        if (colorMapType == 1 && colorMapLength > 0)
        {
            if (colorMapEntryBytes is < 1 or > 4)
            {
                throw new InvalidDataException($"Unsupported TGA color map entry size {colorMapEntryBits} bits.");
            }

            long cmBytesLong = (long)colorMapLength * colorMapEntryBytes;
            if (cmBytesLong > data.Length - pos)
            {
                throw new InvalidDataException("Truncated TGA color map.");
            }

            colorMap = data.Slice(pos, (int)cmBytesLong).ToArray();
            pos += (int)cmBytesLong;
        }

        int totalPixels = checked(width * height);
        if (!isRle)
        {
            long requiredBytes = (long)totalPixels * bytesPerPixel;
            if (requiredBytes > data.Length - pos)
            {
                throw new InvalidDataException("Truncated uncompressed TGA pixel data.");
            }
        }
        else if (pos >= data.Length)
        {
            throw new InvalidDataException("Truncated RLE TGA packet.");
        }

        byte[] decodedLinear = new byte[checked(totalPixels * 4)];
        int pixelIdx = 0;
        Span<byte> tmpPixel = stackalloc byte[4];

        if (!isRle)
        {
            for (int i = 0; i < totalPixels; i++)
            {
                DecodeTgaPixel(data.Slice(pos, bytesPerPixel), baseType, bpp, colorMap, colorMapFirst, colorMapEntryBits, colorMapEntryBytes, decodedLinear.AsSpan(i * 4, 4));
                pos += bytesPerPixel;
            }
        }
        else
        {
            while (pixelIdx < totalPixels)
            {
                if (pos >= data.Length)
                {
                    throw new InvalidDataException("Truncated RLE TGA packet.");
                }

                byte header = data[pos++];
                int count = (header & 0x7F) + 1;
                if (pixelIdx + count > totalPixels)
                {
                    throw new InvalidDataException("TGA RLE packet overflows image pixel count.");
                }

                if ((header & 0x80) != 0)
                {
                    if (pos + bytesPerPixel > data.Length)
                    {
                        throw new InvalidDataException("Truncated TGA RLE run pixel.");
                    }

                    DecodeTgaPixel(data.Slice(pos, bytesPerPixel), baseType, bpp, colorMap, colorMapFirst, colorMapEntryBits, colorMapEntryBytes, tmpPixel);
                    pos += bytesPerPixel;
                    for (int k = 0; k < count; k++)
                    {
                        tmpPixel.CopyTo(decodedLinear.AsSpan((pixelIdx + k) * 4, 4));
                    }
                }
                else
                {
                    if (pos + (count * bytesPerPixel) > data.Length)
                    {
                        throw new InvalidDataException("Truncated TGA RLE raw packet.");
                    }

                    for (int k = 0; k < count; k++)
                    {
                        DecodeTgaPixel(data.Slice(pos, bytesPerPixel), baseType, bpp, colorMap, colorMapFirst, colorMapEntryBits, colorMapEntryBytes, decodedLinear.AsSpan((pixelIdx + k) * 4, 4));
                        pos += bytesPerPixel;
                    }
                }

                pixelIdx += count;
            }
        }

        if (!topOrigin)
        {
            int rowBytes = width * 4;
            byte[] rowBuf = new byte[rowBytes];
            for (int y = 0; y < height / 2; y++)
            {
                int topOff = y * rowBytes;
                int botOff = (height - 1 - y) * rowBytes;
                Buffer.BlockCopy(decodedLinear, topOff, rowBuf, 0, rowBytes);
                Buffer.BlockCopy(decodedLinear, botOff, decodedLinear, topOff, rowBytes);
                Buffer.BlockCopy(rowBuf, 0, decodedLinear, botOff, rowBytes);
            }
        }

        if (rightOrigin)
        {
            int rowBytes = width * 4;
            Span<byte> pxBuf = stackalloc byte[4];
            for (int y = 0; y < height; y++)
            {
                int rowStart = y * rowBytes;
                for (int x = 0; x < width / 2; x++)
                {
                    int leftOff = rowStart + (x * 4);
                    int rightOff = rowStart + ((width - 1 - x) * 4);
                    decodedLinear.AsSpan(leftOff, 4).CopyTo(pxBuf);
                    decodedLinear.AsSpan(rightOff, 4).CopyTo(decodedLinear.AsSpan(leftOff, 4));
                    pxBuf.CopyTo(decodedLinear.AsSpan(rightOff, 4));
                }
            }
        }

        return new RgbaImage(width, height, decodedLinear);
    }

    private static void DecodeTgaPixel(
        ReadOnlySpan<byte> src,
        int baseType,
        int bpp,
        byte[]? colorMap,
        int colorMapFirst,
        int colorMapEntryBits,
        int colorMapEntryBytes,
        Span<byte> dst)
    {
        if (baseType == 3) // Grayscale
        {
            byte g = src[0];
            dst[0] = g;
            dst[1] = g;
            dst[2] = g;
            dst[3] = src.Length >= 2 ? src[1] : (byte)255;
            return;
        }

        if (baseType == 1) // Indexed
        {
            int idx = (src.Length >= 2 ? BinaryPrimitives.ReadUInt16LittleEndian(src[..2]) : src[0]) - colorMapFirst;
            if (colorMap is not null &&
                colorMapEntryBytes > 0 &&
                idx >= 0 &&
                (idx + 1) * colorMapEntryBytes <= colorMap.Length)
            {
                DecodeTgaTrueColor(
                    colorMap.AsSpan(idx * colorMapEntryBytes, colorMapEntryBytes),
                    colorMapEntryBits,
                    dst);
            }
            else
            {
                dst[0] = dst[1] = dst[2] = 0;
                dst[3] = 255;
            }

            return;
        }

        DecodeTgaTrueColor(src, bpp, dst);
    }

    private static void DecodeTgaTrueColor(ReadOnlySpan<byte> src, int bpp, Span<byte> dst)
    {
        if (bpp is 15 or 16)
        {
            ushort v = BinaryPrimitives.ReadUInt16LittleEndian(src[..2]);
            int r5 = (v >> 10) & 0x1F;
            int g5 = (v >> 5) & 0x1F;
            int b5 = v & 0x1F;
            dst[0] = (byte)((r5 << 3) | (r5 >> 2));
            dst[1] = (byte)((g5 << 3) | (g5 >> 2));
            dst[2] = (byte)((b5 << 3) | (b5 >> 2));
            dst[3] = bpp == 16 && (v & 0x8000) == 0 ? (byte)0 : (byte)255;
        }
        else if (bpp == 24)
        {
            dst[0] = src[2];
            dst[1] = src[1];
            dst[2] = src[0];
            dst[3] = 255;
        }
        else if (bpp == 32)
        {
            dst[0] = src[2];
            dst[1] = src[1];
            dst[2] = src[0];
            dst[3] = src[3];
        }
        else
        {
            byte g = src[0];
            dst[0] = dst[1] = dst[2] = g;
            dst[3] = 255;
        }
    }

    #endregion

    #region DDS Decoder (Rgba8, BGRA8, BC1, BC2, BC3, BC4, BC5, Full 8-Mode BC7)

    private enum DdsDecodedKind
    {
        LegacyMasked,
        Rgba8,
        Bgra8,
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
    /// Decodes a legacy or DX10 DDS texture (mip 0 by default) into an <see cref="RgbaImage"/>.
    /// Supports RGBA8, BGRA8, BC1 (DXT1), BC2 (DXT3), BC3 (DXT5), BC4, BC5, and full 8-mode BC7.
    /// </summary>
    public static RgbaImage DecodeDds(ReadOnlySpan<byte> data, int mipIndex = 0)
    {
        if (data.Length < 128 || BinaryPrimitives.ReadUInt32LittleEndian(data[..4]) != DdsMagic)
        {
            throw new InvalidDataException("Invalid DDS magic or truncated header.");
        }

        if (BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4, 4)) != 124)
        {
            throw new InvalidDataException("Invalid DDS_HEADER size (expected 124).");
        }

        uint heightU32 = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(12, 4));
        uint widthU32 = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(16, 4));
        uint mipCountU32 = Math.Max(1u, BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(28, 4)));
        if (widthU32 == 0 || heightU32 == 0 ||
            widthU32 > MaxImageDimension || heightU32 > MaxImageDimension ||
            (long)widthU32 * heightU32 > MaxDecodedPixels)
        {
            throw new InvalidDataException($"Invalid DDS dimensions {widthU32}x{heightU32}.");
        }

        int width = (int)widthU32;
        int height = (int)heightU32;
        int mipCount = (int)Math.Min(mipCountU32, 32u);

        if ((uint)mipIndex >= (uint)mipCount)
        {
            throw new ArgumentOutOfRangeException(nameof(mipIndex), $"Requested mip {mipIndex}, but DDS has {mipCount} mip(s).");
        }

        uint pfFlags = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(80, 4));
        uint fourCc = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(84, 4));
        uint rgbBitCount = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(88, 4));
        uint rMask = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(92, 4));
        uint gMask = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(96, 4));
        uint bMask = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(100, 4));
        uint aMask = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(104, 4));

        int payloadOffset = 128;
        DdsDecodedKind kind;
        int bytesPerBlockOrPixel;
        bool isBlockCompressed;

        if ((pfFlags & 0x4u) != 0) // DDPF_FOURCC
        {
            if (fourCc == FourCcDx10)
            {
                if (data.Length < 148)
                {
                    throw new InvalidDataException("Truncated DX10 DDS header.");
                }

                payloadOffset = 148;
                uint dxgi = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(128, 4));
                (kind, bytesPerBlockOrPixel, isBlockCompressed) = dxgi switch
                {
                    28u or 29u => (DdsDecodedKind.Rgba8, 4, false),
                    87u or 91u => (DdsDecodedKind.Bgra8, 4, false),
                    71u or 72u => (DdsDecodedKind.Bc1, 8, true),
                    74u or 75u => (DdsDecodedKind.Bc2, 16, true),
                    77u or 78u => (DdsDecodedKind.Bc3, 16, true),
                    80u => (DdsDecodedKind.Bc4Unorm, 8, true),
                    81u => (DdsDecodedKind.Bc4Snorm, 8, true),
                    83u => (DdsDecodedKind.Bc5Unorm, 16, true),
                    84u => (DdsDecodedKind.Bc5Snorm, 16, true),
                    98u or 99u => (DdsDecodedKind.Bc7, 16, true),
                    _ => throw new NotSupportedException($"Unsupported DXGI format {dxgi} in DDS decoder."),
                };
            }
            else
            {
                (kind, bytesPerBlockOrPixel, isBlockCompressed) = fourCc switch
                {
                    FourCcDxt1 => (DdsDecodedKind.Bc1, 8, true),
                    FourCcDxt3 => (DdsDecodedKind.Bc2, 16, true),
                    FourCcDxt5 => (DdsDecodedKind.Bc3, 16, true),
                    FourCcAti1 or FourCcBc4U => (DdsDecodedKind.Bc4Unorm, 8, true),
                    FourCcBc4S => (DdsDecodedKind.Bc4Snorm, 8, true),
                    FourCcAti2 or FourCcBc5U => (DdsDecodedKind.Bc5Unorm, 16, true),
                    FourCcBc5S => (DdsDecodedKind.Bc5Snorm, 16, true),
                    _ => throw new NotSupportedException($"Unsupported legacy DDS FourCC 0x{fourCc:X8}."),
                };
            }
        }
        else
        {
            isBlockCompressed = false;
            bytesPerBlockOrPixel = checked((int)(rgbBitCount / 8));
            if (bytesPerBlockOrPixel is < 1 or > 4)
            {
                throw new NotSupportedException($"Unsupported uncompressed DDS bit count {rgbBitCount}.");
            }

            kind = (rgbBitCount == 32 && rMask == 0x000000FFu && gMask == 0x0000FF00u && bMask == 0x00FF0000u && aMask == 0xFF000000u)
                ? DdsDecodedKind.Rgba8
                : (rgbBitCount == 32 && bMask == 0x000000FFu && gMask == 0x0000FF00u && rMask == 0x00FF0000u && aMask == 0xFF000000u)
                    ? DdsDecodedKind.Bgra8
                    : DdsDecodedKind.LegacyMasked;
        }

        // Advance to requested mip level
        long mipOffset = payloadOffset;
        int mw = width;
        int mh = height;
        for (int m = 0; m < mipIndex; m++)
        {
            mipOffset += ComputeDdsLevelBytes(mw, mh, bytesPerBlockOrPixel, isBlockCompressed);
            if (mipOffset > data.Length)
            {
                throw new InvalidDataException(
                    $"Truncated DDS mip {mipIndex}: offset {mipOffset} exceeds file length {data.Length}.");
            }

            mw = Math.Max(1, mw >> 1);
            mh = Math.Max(1, mh >> 1);
        }

        long levelBytesLong = ComputeDdsLevelBytes(mw, mh, bytesPerBlockOrPixel, isBlockCompressed);
        if (levelBytesLong <= 0 || levelBytesLong > data.Length - mipOffset)
        {
            throw new InvalidDataException(
                $"Truncated DDS mip {mipIndex}: expected {levelBytesLong} bytes "
                + $"at offset {mipOffset}, file length is {data.Length}.");
        }

        ReadOnlySpan<byte> levelData = data.Slice((int)mipOffset, (int)levelBytesLong);
        byte[] rgba = new byte[checked(mw * mh * 4)];

        switch (kind)
        {
            case DdsDecodedKind.Rgba8:
                levelData.CopyTo(rgba);
                break;

            case DdsDecodedKind.Bgra8:
                for (int i = 0; i < rgba.Length; i += 4)
                {
                    rgba[i] = levelData[i + 2];
                    rgba[i + 1] = levelData[i + 1];
                    rgba[i + 2] = levelData[i];
                    rgba[i + 3] = levelData[i + 3];
                }

                break;

            case DdsDecodedKind.LegacyMasked:
                DecodeLegacyMaskedDds(levelData, mw, mh, bytesPerBlockOrPixel, rMask, gMask, bMask, aMask, (pfFlags & 0x20000u) != 0, rgba);
                break;

            case DdsDecodedKind.Bc1:
                DecodeBlockCompressed(levelData, mw, mh, 8, rgba, DecodeBc1Block);
                break;

            case DdsDecodedKind.Bc2:
                DecodeBlockCompressed(levelData, mw, mh, 16, rgba, DecodeBc2Block);
                break;

            case DdsDecodedKind.Bc3:
                DecodeBlockCompressed(levelData, mw, mh, 16, rgba, DecodeBc3Block);
                break;

            case DdsDecodedKind.Bc4Unorm:
                DecodeBlockCompressed(levelData, mw, mh, 8, rgba, DecodeBc4UnormBlock);
                break;

            case DdsDecodedKind.Bc4Snorm:
                DecodeBlockCompressed(levelData, mw, mh, 8, rgba, DecodeBc4SnormBlock);
                break;

            case DdsDecodedKind.Bc5Unorm:
                DecodeBlockCompressed(levelData, mw, mh, 16, rgba, DecodeBc5UnormBlock);
                break;

            case DdsDecodedKind.Bc5Snorm:
                DecodeBlockCompressed(levelData, mw, mh, 16, rgba, DecodeBc5SnormBlock);
                break;

            case DdsDecodedKind.Bc7:
                DecodeBlockCompressed(levelData, mw, mh, 16, rgba, DecodeBc7Block);
                break;
        }

        return new RgbaImage(mw, mh, rgba);
    }

    private delegate void BlockDecoder(ReadOnlySpan<byte> block, Span<byte> rgba64);

    private static long ComputeDdsLevelBytes(int width, int height, int bytesPerUnit, bool isBlockCompressed) =>
        isBlockCompressed
            ? (((long)width + 3L) / 4L) * (((long)height + 3L) / 4L) * bytesPerUnit
            : (long)width * height * bytesPerUnit;

    private static void DecodeLegacyMaskedDds(
        ReadOnlySpan<byte> src,
        int width,
        int height,
        int bppBytes,
        uint rMask,
        uint gMask,
        uint bMask,
        uint aMask,
        bool isLuminance,
        byte[] dst)
    {
        int pixels = width * height;
        for (int i = 0; i < pixels; i++)
        {
            uint v = bppBytes switch
            {
                1 => src[i],
                2 => BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(i * 2, 2)),
                3 => (uint)(src[i * 3] | (src[(i * 3) + 1] << 8) | (src[(i * 3) + 2] << 16)),
                4 => BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(i * 4, 4)),
                _ => 0u,
            };
            int di = i * 4;
            if (isLuminance && gMask == 0 && bMask == 0)
            {
                byte lum = ExtractMaskedByte(v, rMask != 0 ? rMask : 0xFFu);
                dst[di] = dst[di + 1] = dst[di + 2] = lum;
                dst[di + 3] = aMask != 0 ? ExtractMaskedByte(v, aMask) : (byte)255;
            }
            else
            {
                dst[di] = ExtractMaskedByte(v, rMask);
                dst[di + 1] = ExtractMaskedByte(v, gMask);
                dst[di + 2] = ExtractMaskedByte(v, bMask);
                dst[di + 3] = aMask != 0 ? ExtractMaskedByte(v, aMask) : (byte)255;
            }
        }
    }

    private static void DecodeBlockCompressed(
        ReadOnlySpan<byte> src,
        int width,
        int height,
        int blockBytes,
        byte[] dst,
        BlockDecoder decoder)
    {
        int blocksX = (width + 3) / 4;
        int blocksY = (height + 3) / 4;
        Span<byte> blockRgba = stackalloc byte[64];

        int srcOff = 0;
        for (int by = 0; by < blocksY; by++)
        {
            for (int bx = 0; bx < blocksX; bx++)
            {
                decoder(src.Slice(srcOff, blockBytes), blockRgba);
                srcOff += blockBytes;

                for (int py = 0; py < 4; py++)
                {
                    int y = (by * 4) + py;
                    if (y >= height) continue;
                    for (int px = 0; px < 4; px++)
                    {
                        int x = (bx * 4) + px;
                        if (x >= width) continue;
                        int si = ((py * 4) + px) * 4;
                        int di = ((y * width) + x) * 4;
                        dst[di] = blockRgba[si];
                        dst[di + 1] = blockRgba[si + 1];
                        dst[di + 2] = blockRgba[si + 2];
                        dst[di + 3] = blockRgba[si + 3];
                    }
                }
            }
        }
    }

    private static void DecodeBc1Block(ReadOnlySpan<byte> block, Span<byte> dst64)
    {
        ushort c0 = BinaryPrimitives.ReadUInt16LittleEndian(block[..2]);
        ushort c1 = BinaryPrimitives.ReadUInt16LittleEndian(block.Slice(2, 2));
        uint bits = BinaryPrimitives.ReadUInt32LittleEndian(block.Slice(4, 4));

        Span<byte> pal = stackalloc byte[16];
        UnpackRgb565(c0, out pal[0], out pal[1], out pal[2]);
        pal[3] = 255;
        UnpackRgb565(c1, out pal[4], out pal[5], out pal[6]);
        pal[7] = 255;

        if (c0 > c1)
        {
            pal[8] = (byte)(((2 * pal[0]) + pal[4] + 1) / 3);
            pal[9] = (byte)(((2 * pal[1]) + pal[5] + 1) / 3);
            pal[10] = (byte)(((2 * pal[2]) + pal[6] + 1) / 3);
            pal[11] = 255;
            pal[12] = (byte)((pal[0] + (2 * pal[4]) + 1) / 3);
            pal[13] = (byte)((pal[1] + (2 * pal[5]) + 1) / 3);
            pal[14] = (byte)((pal[2] + (2 * pal[6]) + 1) / 3);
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

        for (int p = 0; p < 16; p++)
        {
            int idx = (int)((bits >> (p * 2)) & 0x3u) * 4;
            int di = p * 4;
            dst64[di] = pal[idx];
            dst64[di + 1] = pal[idx + 1];
            dst64[di + 2] = pal[idx + 2];
            dst64[di + 3] = pal[idx + 3];
        }
    }

    private static void DecodeBc2Block(ReadOnlySpan<byte> block, Span<byte> dst64)
    {
        DecodeBc1OpaqueColor(block.Slice(8, 8), dst64);
        ulong alphaBits = BinaryPrimitives.ReadUInt64LittleEndian(block[..8]);
        for (int p = 0; p < 16; p++)
        {
            int a4 = (int)((alphaBits >> (p * 4)) & 0xFu);
            dst64[(p * 4) + 3] = (byte)((a4 << 4) | a4);
        }
    }

    private static void DecodeBc3Block(ReadOnlySpan<byte> block, Span<byte> dst64)
    {
        DecodeBc1OpaqueColor(block.Slice(8, 8), dst64);
        Span<byte> alphas = stackalloc byte[16];
        DecodeBc4UnormChannel(block[..8], alphas);
        for (int p = 0; p < 16; p++)
        {
            dst64[(p * 4) + 3] = alphas[p];
        }
    }

    private static void DecodeBc1OpaqueColor(ReadOnlySpan<byte> block, Span<byte> dst64)
    {
        ushort c0 = BinaryPrimitives.ReadUInt16LittleEndian(block[..2]);
        ushort c1 = BinaryPrimitives.ReadUInt16LittleEndian(block.Slice(2, 2));
        uint bits = BinaryPrimitives.ReadUInt32LittleEndian(block.Slice(4, 4));

        Span<byte> pal = stackalloc byte[12];
        UnpackRgb565(c0, out pal[0], out pal[1], out pal[2]);
        UnpackRgb565(c1, out pal[3], out pal[4], out pal[5]);
        pal[6] = (byte)(((2 * pal[0]) + pal[3] + 1) / 3);
        pal[7] = (byte)(((2 * pal[1]) + pal[4] + 1) / 3);
        pal[8] = (byte)(((2 * pal[2]) + pal[5] + 1) / 3);
        pal[9] = (byte)((pal[0] + (2 * pal[3]) + 1) / 3);
        pal[10] = (byte)((pal[1] + (2 * pal[4]) + 1) / 3);
        pal[11] = (byte)((pal[2] + (2 * pal[5]) + 1) / 3);

        for (int p = 0; p < 16; p++)
        {
            int idx = (int)((bits >> (p * 2)) & 0x3u) * 3;
            int di = p * 4;
            dst64[di] = pal[idx];
            dst64[di + 1] = pal[idx + 1];
            dst64[di + 2] = pal[idx + 2];
            dst64[di + 3] = 255;
        }
    }

    private static void DecodeBc4UnormBlock(ReadOnlySpan<byte> block, Span<byte> dst64)
    {
        Span<byte> ch = stackalloc byte[16];
        DecodeBc4UnormChannel(block, ch);
        for (int p = 0; p < 16; p++)
        {
            int di = p * 4;
            byte v = ch[p];
            dst64[di] = v;
            dst64[di + 1] = v;
            dst64[di + 2] = v;
            dst64[di + 3] = 255;
        }
    }

    private static void DecodeBc4SnormBlock(ReadOnlySpan<byte> block, Span<byte> dst64)
    {
        Span<byte> ch = stackalloc byte[16];
        DecodeBc4SnormChannel(block, ch);
        for (int p = 0; p < 16; p++)
        {
            int di = p * 4;
            byte v = ch[p];
            dst64[di] = v;
            dst64[di + 1] = v;
            dst64[di + 2] = v;
            dst64[di + 3] = 255;
        }
    }

    private static void DecodeBc5UnormBlock(ReadOnlySpan<byte> block, Span<byte> dst64)
    {
        Span<byte> chR = stackalloc byte[16];
        Span<byte> chG = stackalloc byte[16];
        DecodeBc4UnormChannel(block[..8], chR);
        DecodeBc4UnormChannel(block.Slice(8, 8), chG);
        for (int p = 0; p < 16; p++)
        {
            int di = p * 4;
            byte r = chR[p];
            byte g = chG[p];
            dst64[di] = r;
            dst64[di + 1] = g;
            dst64[di + 2] = ReconstructNormalZ(r, g);
            dst64[di + 3] = 255;
        }
    }

    private static void DecodeBc5SnormBlock(ReadOnlySpan<byte> block, Span<byte> dst64)
    {
        Span<byte> chR = stackalloc byte[16];
        Span<byte> chG = stackalloc byte[16];
        DecodeBc4SnormChannel(block[..8], chR);
        DecodeBc4SnormChannel(block.Slice(8, 8), chG);
        for (int p = 0; p < 16; p++)
        {
            int di = p * 4;
            byte r = chR[p];
            byte g = chG[p];
            dst64[di] = r;
            dst64[di + 1] = g;
            dst64[di + 2] = ReconstructNormalZ(r, g);
            dst64[di + 3] = 255;
        }
    }

    private static byte ReconstructNormalZ(byte r, byte g)
    {
        float nx = (r / 127.5f) - 1f;
        float ny = (g / 127.5f) - 1f;
        float nz = MathF.Sqrt(MathF.Max(0f, 1f - (nx * nx) - (ny * ny)));
        return (byte)Math.Clamp((int)MathF.Round(((nz * 0.5f) + 0.5f) * 255f), 0, 255);
    }

    private static void DecodeBc4UnormChannel(ReadOnlySpan<byte> block8, Span<byte> dst16)
    {
        int e0 = block8[0];
        int e1 = block8[1];
        Span<byte> pal = stackalloc byte[8];
        pal[0] = (byte)e0;
        pal[1] = (byte)e1;

        if (e0 > e1)
        {
            pal[2] = (byte)(((6 * e0) + (1 * e1) + 3) / 7);
            pal[3] = (byte)(((5 * e0) + (2 * e1) + 3) / 7);
            pal[4] = (byte)(((4 * e0) + (3 * e1) + 3) / 7);
            pal[5] = (byte)(((3 * e0) + (4 * e1) + 3) / 7);
            pal[6] = (byte)(((2 * e0) + (5 * e1) + 3) / 7);
            pal[7] = (byte)(((1 * e0) + (6 * e1) + 3) / 7);
        }
        else
        {
            pal[2] = (byte)(((4 * e0) + (1 * e1) + 2) / 5);
            pal[3] = (byte)(((3 * e0) + (2 * e1) + 2) / 5);
            pal[4] = (byte)(((2 * e0) + (3 * e1) + 2) / 5);
            pal[5] = (byte)(((1 * e0) + (4 * e1) + 2) / 5);
            pal[6] = 0;
            pal[7] = 255;
        }

        ulong bits = (ulong)block8[2]
            | ((ulong)block8[3] << 8)
            | ((ulong)block8[4] << 16)
            | ((ulong)block8[5] << 24)
            | ((ulong)block8[6] << 32)
            | ((ulong)block8[7] << 40);

        for (int p = 0; p < 16; p++)
        {
            dst16[p] = pal[(int)((bits >> (p * 3)) & 0x7u)];
        }
    }

    private static void DecodeBc4SnormChannel(ReadOnlySpan<byte> block8, Span<byte> dst16)
    {
        int e0 = (sbyte)block8[0];
        int e1 = (sbyte)block8[1];
        if (e0 == -128) e0 = -127;
        if (e1 == -128) e1 = -127;

        Span<int> pal = stackalloc int[8];
        pal[0] = e0;
        pal[1] = e1;
        if (e0 > e1)
        {
            pal[2] = ((6 * e0) + (1 * e1)) / 7;
            pal[3] = ((5 * e0) + (2 * e1)) / 7;
            pal[4] = ((4 * e0) + (3 * e1)) / 7;
            pal[5] = ((3 * e0) + (4 * e1)) / 7;
            pal[6] = ((2 * e0) + (5 * e1)) / 7;
            pal[7] = ((1 * e0) + (6 * e1)) / 7;
        }
        else
        {
            pal[2] = ((4 * e0) + (1 * e1)) / 5;
            pal[3] = ((3 * e0) + (2 * e1)) / 5;
            pal[4] = ((2 * e0) + (3 * e1)) / 5;
            pal[5] = ((1 * e0) + (4 * e1)) / 5;
            pal[6] = -127;
            pal[7] = 127;
        }

        ulong bits = (ulong)block8[2]
            | ((ulong)block8[3] << 8)
            | ((ulong)block8[4] << 16)
            | ((ulong)block8[5] << 24)
            | ((ulong)block8[6] << 32)
            | ((ulong)block8[7] << 40);

        for (int p = 0; p < 16; p++)
        {
            int s = pal[(int)((bits >> (p * 3)) & 0x7u)];
            dst16[p] = (byte)Math.Clamp((int)MathF.Round(((s / 127f) * 0.5f + 0.5f) * 255f), 0, 255);
        }
    }

    // =========================================================================
    // Complete Microsoft Direct3D 11 / Khronos BC7 8-mode block decoder
    // =========================================================================

    private static readonly ushort[] Bc7Partitions2 =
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

    private static readonly uint[] Bc7Partitions3 =
    [
        0xAA685050u, 0x6A5A5040u, 0x5A5A4200u, 0x5450A0A8u, 0xA5A50000u, 0xA0A05050u, 0x5555A0A0u, 0x5A5A5050u,
        0xAA550000u, 0xAA555500u, 0xAAAA5500u, 0x90909090u, 0x94949494u, 0xA4A4A4A4u, 0xA9A59450u, 0x2A0A4250u,
        0xA5945040u, 0x0A425054u, 0xA5A5A500u, 0x55A0A0A0u, 0xA8A85454u, 0x6A6A4040u, 0xA4A45000u, 0x1A1A0500u,
        0x0050A4A4u, 0xAAA59090u, 0x14696914u, 0x69691400u, 0xA08585A0u, 0xAA821414u, 0x50A4A450u, 0x6A5A0200u,
        0xA9A58000u, 0x5090A0A8u, 0xA8A09050u, 0x24242424u, 0x00AA5500u, 0x24924924u, 0x24499224u, 0x50A50A50u,
        0x500AA550u, 0xAAAA4444u, 0x66660000u, 0xA5A0A5A0u, 0x50A050A0u, 0x69286928u, 0x44AAAA44u, 0x66666600u,
        0xAA444444u, 0x54A854A8u, 0x95809580u, 0x96969600u, 0xA85454A8u, 0x80959580u, 0xAA141414u, 0x96960000u,
        0xAAAA1414u, 0xA05050A0u, 0xA0A5A5A0u, 0x96000000u, 0x40804080u, 0xA9A8A9A8u, 0xAAAAAA44u, 0x2A4A5254u,
    ];

    private static readonly byte[] Bc7Anchor2Subset1 =
    [
        15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15,
        15,  2,  8,  2,  2,  8,  8, 15,  2,  8,  2,  2,  8,  8,  2,  2,
        15, 15,  6,  8,  2,  8, 15, 15,  2,  8,  2,  2,  2, 15, 15,  6,
         6,  2,  6,  8, 15, 15,  2,  2, 15, 15, 15, 15, 15,  2,  2, 15,
    ];

    private static readonly byte[] Bc7Anchor3Subset1 =
    [
         3,  3, 15, 15,  8,  3, 15, 15,  8,  8,  6,  6,  6,  5,  3,  3,
         3,  3,  8, 15,  3,  3,  6, 10,  5,  8,  8,  6,  8,  5, 15, 15,
         8, 15,  3,  5,  6, 10,  8, 15, 15,  3, 15,  5, 15, 15, 15, 15,
         3, 15,  5,  5,  5,  8,  5, 10,  5, 10,  8, 13, 15, 12,  3,  3,
    ];

    private static readonly byte[] Bc7Anchor3Subset2 =
    [
        15,  8,  8,  3, 15, 15,  3,  8, 15, 15, 15, 15, 15, 15, 15,  8,
        15,  8, 15,  3, 15,  8, 15,  8,  3, 15,  6, 10, 15, 15, 10,  8,
        15,  3, 15, 10, 10,  8,  9, 10,  6, 15,  8, 15,  3,  6,  6,  8,
        15,  3, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15,  3, 15, 15,  8,
    ];

    private static readonly int[] Bc7Weights2 = [0, 21, 43, 64];
    private static readonly int[] Bc7Weights3 = [0, 9, 18, 27, 37, 46, 55, 64];
    private static readonly int[] Bc7Weights4 = [0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64];

    private readonly record struct Bc7ModeDesc(
        int Subsets,
        int PartitionBits,
        int RotationBits,
        int IndexSelectionBits,
        int ColorBits,
        int AlphaBits,
        int EndpointPBits,
        int SharedPBits,
        int IndexBits,
        int IndexBits2);

    private static readonly Bc7ModeDesc[] Bc7Modes =
    [
        new(3, 4, 0, 0, 4, 0, 6, 0, 3, 0), // Mode 0
        new(2, 6, 0, 0, 6, 0, 0, 2, 3, 0), // Mode 1
        new(3, 6, 0, 0, 5, 0, 0, 0, 2, 0), // Mode 2
        new(2, 6, 0, 0, 7, 0, 4, 0, 2, 0), // Mode 3
        new(1, 0, 2, 1, 5, 6, 0, 0, 2, 3), // Mode 4
        new(1, 0, 2, 0, 7, 8, 0, 0, 2, 2), // Mode 5
        new(1, 0, 0, 0, 7, 7, 2, 0, 4, 0), // Mode 6
        new(2, 6, 0, 0, 5, 5, 4, 0, 2, 0), // Mode 7
    ];

    private ref struct BitReader128(ulong lo, ulong hi)
    {
        private readonly ulong _lo = lo;
        private readonly ulong _hi = hi;
        private int _pos = 0;

        public int Read(int bits)
        {
            if (bits == 0) return 0;
            int val;
            if (_pos < 64)
            {
                if (_pos + bits <= 64)
                {
                    val = (int)((_lo >> _pos) & ((1UL << bits) - 1UL));
                }
                else
                {
                    int loBits = 64 - _pos;
                    int hiBits = bits - loBits;
                    ulong loPart = _lo >> _pos;
                    ulong hiPart = _hi & ((1UL << hiBits) - 1UL);
                    val = (int)(loPart | (hiPart << loBits));
                }
            }
            else
            {
                int shift = _pos - 64;
                val = (int)((_hi >> shift) & ((1UL << bits) - 1UL));
            }

            _pos += bits;
            return val;
        }
    }

    private static void DecodeBc7Block(ReadOnlySpan<byte> block, Span<byte> dst64)
    {
        byte modeByte = block[0];
        if (modeByte == 0)
        {
            dst64.Clear();
            return;
        }

        int mode = 0;
        while (((modeByte >> mode) & 1) == 0)
        {
            mode++;
        }

        Bc7ModeDesc desc = Bc7Modes[mode];
        ulong lo = BinaryPrimitives.ReadUInt64LittleEndian(block[..8]);
        ulong hi = BinaryPrimitives.ReadUInt64LittleEndian(block.Slice(8, 8));
        var reader = new BitReader128(lo, hi);
        _ = reader.Read(mode + 1); // consume mode prefix

        int partition = reader.Read(desc.PartitionBits);
        int rotation = reader.Read(desc.RotationBits);
        int indexSelection = reader.Read(desc.IndexSelectionBits);

        int numEndpoints = desc.Subsets * 2;
        Span<int> r = stackalloc int[6];
        Span<int> g = stackalloc int[6];
        Span<int> b = stackalloc int[6];
        Span<int> a = stackalloc int[6];

        for (int i = 0; i < numEndpoints; i++) r[i] = reader.Read(desc.ColorBits);
        for (int i = 0; i < numEndpoints; i++) g[i] = reader.Read(desc.ColorBits);
        for (int i = 0; i < numEndpoints; i++) b[i] = reader.Read(desc.ColorBits);
        if (desc.AlphaBits > 0)
        {
            for (int i = 0; i < numEndpoints; i++) a[i] = reader.Read(desc.AlphaBits);
        }
        else
        {
            for (int i = 0; i < numEndpoints; i++) a[i] = 255;
        }

        int colorPrec = desc.ColorBits;
        int alphaPrec = desc.AlphaBits;
        if (desc.EndpointPBits > 0)
        {
            colorPrec++;
            if (desc.AlphaBits > 0) alphaPrec++;
            for (int i = 0; i < numEndpoints; i++)
            {
                int pBit = reader.Read(1);
                r[i] = (r[i] << 1) | pBit;
                g[i] = (g[i] << 1) | pBit;
                b[i] = (b[i] << 1) | pBit;
                if (desc.AlphaBits > 0) a[i] = (a[i] << 1) | pBit;
            }
        }
        else if (desc.SharedPBits > 0)
        {
            colorPrec++;
            for (int s = 0; s < desc.Subsets; s++)
            {
                int pBit = reader.Read(1);
                int e0 = s * 2;
                int e1 = e0 + 1;
                r[e0] = (r[e0] << 1) | pBit;
                g[e0] = (g[e0] << 1) | pBit;
                b[e0] = (b[e0] << 1) | pBit;
                r[e1] = (r[e1] << 1) | pBit;
                g[e1] = (g[e1] << 1) | pBit;
                b[e1] = (b[e1] << 1) | pBit;
            }
        }

        for (int i = 0; i < numEndpoints; i++)
        {
            r[i] = UnquantizeBc7(r[i], colorPrec);
            g[i] = UnquantizeBc7(g[i], colorPrec);
            b[i] = UnquantizeBc7(b[i], colorPrec);
            if (desc.AlphaBits > 0)
            {
                a[i] = UnquantizeBc7(a[i], alphaPrec);
            }
        }

        Span<int> idx1 = stackalloc int[16];
        Span<int> idx2 = stackalloc int[16];

        int anchor1 = desc.Subsets == 2 ? Bc7Anchor2Subset1[partition]
            : desc.Subsets == 3 ? Bc7Anchor3Subset1[partition] : -1;
        int anchor2 = desc.Subsets == 3 ? Bc7Anchor3Subset2[partition] : -1;

        for (int p = 0; p < 16; p++)
        {
            bool isAnchor = p == 0 || p == anchor1 || p == anchor2;
            idx1[p] = reader.Read(isAnchor ? desc.IndexBits - 1 : desc.IndexBits);
        }

        if (desc.IndexBits2 > 0)
        {
            for (int p = 0; p < 16; p++)
            {
                idx2[p] = reader.Read(p == 0 ? desc.IndexBits2 - 1 : desc.IndexBits2);
            }
        }

        int[] weights1 = GetBc7Weights(desc.IndexBits);
        int[] weights2 = desc.IndexBits2 > 0 ? GetBc7Weights(desc.IndexBits2) : weights1;

        for (int p = 0; p < 16; p++)
        {
            int subset = desc.Subsets switch
            {
                1 => 0,
                2 => (Bc7Partitions2[partition] >> p) & 1,
                3 => (int)((Bc7Partitions3[partition] >> (p * 2)) & 3u),
                _ => 0,
            };

            int e0 = subset * 2;
            int e1 = e0 + 1;

            int colorWeight;
            int alphaWeight;
            if (desc.IndexBits2 == 0)
            {
                colorWeight = weights1[idx1[p]];
                alphaWeight = colorWeight;
            }
            else if (indexSelection == 0)
            {
                colorWeight = weights1[idx1[p]];
                alphaWeight = weights2[idx2[p]];
            }
            else
            {
                colorWeight = weights2[idx2[p]];
                alphaWeight = weights1[idx1[p]];
            }

            byte outR = InterpolateBc7(r[e0], r[e1], colorWeight);
            byte outG = InterpolateBc7(g[e0], g[e1], colorWeight);
            byte outB = InterpolateBc7(b[e0], b[e1], colorWeight);
            byte outA = desc.AlphaBits > 0 ? InterpolateBc7(a[e0], a[e1], alphaWeight) : (byte)255;

            switch (rotation)
            {
                case 1:
                    (outR, outA) = (outA, outR);
                    break;
                case 2:
                    (outG, outA) = (outA, outG);
                    break;
                case 3:
                    (outB, outA) = (outA, outB);
                    break;
            }

            int di = p * 4;
            dst64[di] = outR;
            dst64[di + 1] = outG;
            dst64[di + 2] = outB;
            dst64[di + 3] = outA;
        }
    }

    private static int UnquantizeBc7(int val, int prec) =>
        prec >= 8 ? val : ((val << (8 - prec)) | (val >> ((2 * prec) - 8)));

    private static int[] GetBc7Weights(int indexBits) => indexBits switch
    {
        2 => Bc7Weights2,
        3 => Bc7Weights3,
        4 => Bc7Weights4,
        _ => Bc7Weights2,
    };

    private static byte InterpolateBc7(int e0, int e1, int weight) =>
        (byte)(((e0 * (64 - weight)) + (e1 * weight) + 32) >> 6);

    #endregion

    #region Shared Bit Helpers

    private static byte ExtractMaskedByte(uint value, uint mask)
    {
        if (mask == 0)
        {
            return 0;
        }

        int shift = System.Numerics.BitOperations.TrailingZeroCount(mask);
        uint shifted = (value & mask) >> shift;
        uint max = mask >> shift;
        if (max == 0) return 0;
        if (max == 255) return (byte)shifted;
        return (byte)Math.Clamp((int)((shifted * 255u + (max >> 1)) / max), 0, 255);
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

    #endregion
}
