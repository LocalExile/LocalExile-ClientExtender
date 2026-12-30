using System.Buffers.Binary;

namespace LocalExile.Client.AssetPipeline.Dds;

/// <summary>
/// Supported DDS pixel formats for Path of Exile 3.29.3d textures (verified against stock <c>Bundles2</c> textures).
/// </summary>
public enum PoeDdsFormat
{
    /// <summary>DXGI_FORMAT_R8G8B8A8_UNORM (28), PoE header enum 21 (0x15). Used by stock 2D item/pet icons and lossless alpha textures.</summary>
    Rgba8 = 0,
    /// <summary>DXGI_FORMAT_BC1_UNORM (71), PoE header enum 205 (0xCD). Used by stock opaque colour textures (DXT1).</summary>
    Bc1 = 1,
    /// <summary>DXGI_FORMAT_BC3_UNORM (77), PoE header enum 207 (0xCF). Block-compressed RGBA (DXT5).</summary>
    Bc3 = 2,
    /// <summary>DXGI_FORMAT_BC4_UNORM (80), PoE header enum 208 (0xD0). Single-channel block compression (masks, height, AO).</summary>
    Bc4 = 3,
    /// <summary>DXGI_FORMAT_BC5_UNORM (83), PoE header enum 210 (0xD2). Dual-channel block compression (tangent-space normal maps).</summary>
    Bc5 = 4,
    /// <summary>DXGI_FORMAT_BC7_UNORM (98), PoE header enum 213 (0xD5). High-quality RGBA block compression (UI atlases, modern PBR).</summary>
    Bc7 = 5,
    /// <summary>DXGI_FORMAT_R8G8B8A8_UNORM_SRGB (29), PoE header enum 21 (0x15). sRGB uncompressed RGBA8.</summary>
    Rgba8Srgb = 6,
    /// <summary>DXGI_FORMAT_BC1_UNORM_SRGB (72), PoE header enum 205 (0xCD). sRGB opaque DXT1 albedo.</summary>
    Bc1Srgb = 7,
    /// <summary>DXGI_FORMAT_BC3_UNORM_SRGB (78), PoE header enum 207 (0xCF). sRGB alpha DXT5 albedo.</summary>
    Bc3Srgb = 8,
    /// <summary>DXGI_FORMAT_BC7_UNORM_SRGB (99), PoE header enum 213 (0xD5). sRGB BC7 albedo/UI atlas.</summary>
    Bc7Srgb = 9,
}

public sealed record DdsOutput(
    byte[] DdsBytes,
    byte[] HeaderBytes,
    int Width,
    int Height,
    int MipCount,
    PoeDdsFormat Format);

public sealed record DdsValidationInfo(
    int Width,
    int Height,
    int MipCount,
    uint DxgiFormat,
    uint PoeHeaderFormat,
    int EmbeddedWidth,
    int EmbeddedHeight,
    int EmbeddedMipCount);

/// <summary>
/// Pure-C# Path of Exile 3.29.3d <c>.dds</c> (DX10) + <c>.dds.header</c> encoder and verifier.
/// Matches stock 3.29.3d streaming texture layout:
/// <list type="bullet">
///   <item><c>.dds</c>: 148-byte DX10 DDS header + complete mipmap chain down to 1x1.</item>
///   <item><c>.dds.header</c>: 28-byte PoE header (<c>[version=3, w, h, mips, poeFormat, embeddedLen, fullLen]</c>) + embedded small RGBA8 DDS mip-tail (&lt;= 19px).</item>
/// </list>
/// </summary>
public static partial class DdsTextureConverter
{
    private const uint DdsMagic = 0x20534444u; // "DDS "
    private const uint Dx10FourCc = 0x30315844u; // "DX10"
    private const int LegacyHeaderSize = 128;
    private const int Dx10HeaderSize = 148;
    private const int PoeHeaderPrefixSize = 28;
    private const uint PoeHeaderVersion = 3;

    public static DdsOutput ConvertFromRgba(RgbaImage image, PoeDdsFormat format, bool generateMipmaps = true) =>
        ConvertFromRgba(image, format, generateMipmaps, weightByAlpha: true);

    /// <param name="bc7Mode5">
    /// BC7 only: also try mode 5 per block, for data maps whose channels vary independently (normals, roughness).
    /// </param>
    internal static DdsOutput ConvertFromRgba(
        RgbaImage image, PoeDdsFormat format, bool generateMipmaps, bool weightByAlpha, bool bc7Mode5 = false)
    {
        ArgumentNullException.ThrowIfNull(image);

        IReadOnlyList<RgbaImage> mips = generateMipmaps ? image.GenerateMipChain(weightByAlpha) : [image];
        byte[] ddsBytes = BuildDx10Dds(mips, format, bc7Mode5);
        byte[] headerBytes = BuildPoeDdsHeader(mips, format, ddsBytes.Length);
        return new DdsOutput(ddsBytes, headerBytes, image.Width, image.Height, mips.Count, format);
    }

    public static DdsOutput ConvertImageFile(string inputPath, PoeDdsFormat format, int? resizeWidth = null, int? resizeHeight = null)
    {
        RgbaImage img = RgbaImage.DecodeFile(inputPath, resizeWidth, resizeHeight);
        return ConvertFromRgba(img, format, generateMipmaps: true);
    }

    /// <summary>
    /// Decodes an image file and optionally resizes it using <paramref name="fit"/> before encoding to PoE 3.29.3d
    /// <c>.dds</c> + <c>.dds.header</c>.
    /// </summary>
    public static DdsOutput ConvertImageFile(
        string inputPath,
        PoeDdsFormat format,
        int? resizeWidth,
        int? resizeHeight,
        ImageFitMode fit)
    {
        RgbaImage img = RgbaImage.DecodeFile(inputPath);
        if (resizeWidth.HasValue || resizeHeight.HasValue)
        {
            int targetW = resizeWidth ?? img.Width;
            int targetH = resizeHeight ?? img.Height;
            img = img.ResizeWithFit(targetW, targetH, fit);
        }

        return ConvertFromRgba(img, format, generateMipmaps: true);
    }

    /// <summary>
    /// Converts a square source image (e.g. 512x512 black-background Nano Banana currency art) into a PoE 3.29.3d
    /// 1x1 currency icon <c>.dds</c> + <c>.dds.header</c> pair using exterior flood-fill alpha cutout,
    /// smooth silhouette edge feathering, and premultiplied-alpha area-averaged downsampling.
    /// Defaults to <c>78x78</c> <see cref="PoeDdsFormat.Rgba8"/> (matching stock 3.29.3d DXGI 28 / PoE format 21 currency icons).
    /// </summary>
    public static DdsOutput ConvertCurrencyIcon(
        RgbaImage source,
        int targetWidth = 78,
        int targetHeight = 78,
        PoeDdsFormat format = PoeDdsFormat.Rgba8,
        bool removeBlackBackground = true,
        byte hardThreshold = 18,
        byte softThreshold = 52,
        int featherRadius = 2)
    {
        ArgumentNullException.ThrowIfNull(source);
        RgbaImage processed = removeBlackBackground
            ? source.CutoutBlackBackgroundFloodFill(hardThreshold, softThreshold, featherRadius)
            : source;
        RgbaImage resized = processed.ResizePremultipliedArea(targetWidth, targetHeight);
        return ConvertFromRgba(resized, format, generateMipmaps: true);
    }

    /// <summary>
    /// Decodes an image file (natively in pure C# for PNG/BMP/TGA/DDS) and converts it to a PoE 3.29.3d 1x1 currency icon <c>.dds</c> + <c>.dds.header</c>.
    /// </summary>
    public static DdsOutput ConvertCurrencyIconFile(
        string inputPath,
        int targetWidth = 78,
        int targetHeight = 78,
        PoeDdsFormat format = PoeDdsFormat.Rgba8,
        bool removeBlackBackground = true,
        byte hardThreshold = 18,
        byte softThreshold = 52,
        int featherRadius = 2)
    {
        RgbaImage decoded = RgbaImage.DecodeFile(inputPath);
        return ConvertCurrencyIcon(
            decoded,
            targetWidth,
            targetHeight,
            format,
            removeBlackBackground,
            hardThreshold,
            softThreshold,
            featherRadius);
    }

    public static void WritePair(string ddsPath, DdsOutput output)
    {
        ArgumentException.ThrowIfNullOrEmpty(ddsPath);
        ArgumentNullException.ThrowIfNull(output);

        string? dir = Path.GetDirectoryName(ddsPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        File.WriteAllBytes(ddsPath, output.DdsBytes);
        File.WriteAllBytes(ddsPath + ".header", output.HeaderBytes);
    }

    /// <summary>
    /// Validates a <c>.dds</c> + <c>.dds.header</c> pair against PoE 3.29.3d invariants.
    /// </summary>
    public static DdsValidationInfo Validate(ReadOnlySpan<byte> ddsBytes, ReadOnlySpan<byte> headerBytes)
    {
        if (ddsBytes.Length < Dx10HeaderSize)
        {
            throw new InvalidDataException($"DDS file too short ({ddsBytes.Length} bytes).");
        }

        if (BinaryPrimitives.ReadUInt32LittleEndian(ddsBytes[..4]) != DdsMagic)
        {
            throw new InvalidDataException("Invalid DDS magic.");
        }

        if (BinaryPrimitives.ReadUInt32LittleEndian(ddsBytes.Slice(4, 4)) != 124)
        {
            throw new InvalidDataException("Invalid DDS_HEADER dwSize (expected 124).");
        }

        int height = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(ddsBytes.Slice(12, 4)));
        int width = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(ddsBytes.Slice(16, 4)));
        int mips = Math.Max(1, checked((int)BinaryPrimitives.ReadUInt32LittleEndian(ddsBytes.Slice(28, 4))));
        uint fourCc = BinaryPrimitives.ReadUInt32LittleEndian(ddsBytes.Slice(84, 4));
        if (fourCc != Dx10FourCc)
        {
            throw new InvalidDataException($"Expected DX10 FourCC in PoE 3.29 DDS, got 0x{fourCc:X8}.");
        }

        uint dxgi = BinaryPrimitives.ReadUInt32LittleEndian(ddsBytes.Slice(128, 4));
        int expectedPayload = ComputeExpectedPayloadBytes(width, height, mips, dxgi);
        if (ddsBytes.Length != Dx10HeaderSize + expectedPayload)
        {
            throw new InvalidDataException(
                $"DDS payload size mismatch: expected {Dx10HeaderSize + expectedPayload} bytes for {width}x{height} ({mips} mips, DXGI {dxgi}), got {ddsBytes.Length}.");
        }

        if (headerBytes.Length < PoeHeaderPrefixSize + LegacyHeaderSize)
        {
            throw new InvalidDataException($".dds.header too short ({headerBytes.Length} bytes).");
        }

        uint ver = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes[..4]);
        uint hw = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes.Slice(4, 4));
        uint hh = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes.Slice(8, 4));
        uint hmips = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes.Slice(12, 4));
        uint poeFmt = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes.Slice(16, 4));
        uint embLen = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes.Slice(20, 4));
        uint fullLen = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes.Slice(24, 4));

        if (ver != PoeHeaderVersion)
        {
            throw new InvalidDataException($"Unexpected .dds.header version {ver} (expected {PoeHeaderVersion}).");
        }

        if (hw != (uint)width || hh != (uint)height || hmips != (uint)mips)
        {
            throw new InvalidDataException(
                $".dds.header dimensions ({hw}x{hh}, {hmips} mips) disagree with .dds ({width}x{height}, {mips} mips).");
        }

        if (fullLen != (uint)ddsBytes.Length)
        {
            throw new InvalidDataException($".dds.header fullLen ({fullLen}) disagrees with .dds byte length ({ddsBytes.Length}).");
        }

        if (headerBytes.Length != PoeHeaderPrefixSize + (int)embLen)
        {
            throw new InvalidDataException($".dds.header embedded length ({embLen}) disagrees with file size ({headerBytes.Length}).");
        }

        ReadOnlySpan<byte> embedded = headerBytes[PoeHeaderPrefixSize..];
        if (BinaryPrimitives.ReadUInt32LittleEndian(embedded[..4]) != DdsMagic)
        {
            throw new InvalidDataException("Embedded DDS in .dds.header missing 'DDS ' magic.");
        }

        int embH = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(embedded.Slice(12, 4)));
        int embW = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(embedded.Slice(16, 4)));
        uint embDepth = BinaryPrimitives.ReadUInt32LittleEndian(embedded.Slice(24, 4));
        int embMips = Math.Max(1, checked((int)BinaryPrimitives.ReadUInt32LittleEndian(embedded.Slice(28, 4))));
        if (embDepth != 1u)
        {
            throw new InvalidDataException($"Embedded DDS dwDepth mismatch: expected 1 (stock 3.29.3d), got {embDepth}.");
        }

        int expectedEmbPayload = ComputeExpectedPayloadBytes(embW, embH, embMips, dxgiFormat: 28);
        if (embedded.Length != LegacyHeaderSize + expectedEmbPayload)
        {
            throw new InvalidDataException(
                $"Embedded DDS payload mismatch: expected {LegacyHeaderSize + expectedEmbPayload} bytes, got {embedded.Length}.");
        }

        return new DdsValidationInfo(width, height, mips, dxgi, poeFmt, embW, embH, embMips);
    }

    /// <summary>Returns <see langword="true"/> when <paramref name="format"/> emits an sRGB DXGI format.</summary>
    public static bool IsSrgb(PoeDdsFormat format) => format is
        PoeDdsFormat.Rgba8Srgb or PoeDdsFormat.Bc1Srgb or PoeDdsFormat.Bc3Srgb or PoeDdsFormat.Bc7Srgb;

    /// <summary>Returns the PoE 3.29 <c>.mat</c> JSON texture <c>format</c> label corresponding to <paramref name="format"/>.</summary>
    public static string ToMatFormatLabel(PoeDdsFormat format) => format switch
    {
        PoeDdsFormat.Rgba8 or PoeDdsFormat.Rgba8Srgb => "Uncompressed",
        PoeDdsFormat.Bc1 or PoeDdsFormat.Bc1Srgb => "DXT1",
        PoeDdsFormat.Bc3 or PoeDdsFormat.Bc3Srgb => "DXT5",
        PoeDdsFormat.Bc4 => "BC4",
        PoeDdsFormat.Bc5 => "BC5",
        PoeDdsFormat.Bc7 or PoeDdsFormat.Bc7Srgb => "BC7",
        _ => throw new ArgumentOutOfRangeException(nameof(format)),
    };

    public static uint ToDxgiFormat(PoeDdsFormat format) => format switch
    {
        PoeDdsFormat.Rgba8 => 28u,     // DXGI_FORMAT_R8G8B8A8_UNORM
        PoeDdsFormat.Rgba8Srgb => 29u, // DXGI_FORMAT_R8G8B8A8_UNORM_SRGB
        PoeDdsFormat.Bc1 => 71u,       // DXGI_FORMAT_BC1_UNORM
        PoeDdsFormat.Bc1Srgb => 72u,   // DXGI_FORMAT_BC1_UNORM_SRGB
        PoeDdsFormat.Bc3 => 77u,       // DXGI_FORMAT_BC3_UNORM
        PoeDdsFormat.Bc3Srgb => 78u,   // DXGI_FORMAT_BC3_UNORM_SRGB
        PoeDdsFormat.Bc4 => 80u,       // DXGI_FORMAT_BC4_UNORM
        PoeDdsFormat.Bc5 => 83u,       // DXGI_FORMAT_BC5_UNORM
        PoeDdsFormat.Bc7 => 98u,       // DXGI_FORMAT_BC7_UNORM
        PoeDdsFormat.Bc7Srgb => 99u,   // DXGI_FORMAT_BC7_UNORM_SRGB
        _ => throw new ArgumentOutOfRangeException(nameof(format)),
    };

    public static uint ToPoeHeaderFormat(PoeDdsFormat format) => format switch
    {
        PoeDdsFormat.Rgba8 or PoeDdsFormat.Rgba8Srgb => 21u, // 0x15 (verified on AfterlifeCatPet.dds.header & Kiwi1.dds.header)
        PoeDdsFormat.Bc1 or PoeDdsFormat.Bc1Srgb => 205u,    // 0xCD (verified on AfterLifeCat_colour_DXT1.dds.header)
        PoeDdsFormat.Bc3 or PoeDdsFormat.Bc3Srgb => 207u,    // 0xCF
        PoeDdsFormat.Bc4 => 208u,                            // 0xD0
        PoeDdsFormat.Bc5 => 210u,                            // 0xD2
        PoeDdsFormat.Bc7 or PoeDdsFormat.Bc7Srgb => 213u,    // 0xD5 (verified on UIImages/Common/1.dds.header)
        _ => throw new ArgumentOutOfRangeException(nameof(format)),
    };

    internal static int EncodedBytes(int width, int height, PoeDdsFormat format) => checked(format switch
    {
        PoeDdsFormat.Rgba8 or PoeDdsFormat.Rgba8Srgb => width * height * 4,
        _ => ((width + 3) / 4) * ((height + 3) / 4) *
            (format is PoeDdsFormat.Bc1 or PoeDdsFormat.Bc1Srgb or PoeDdsFormat.Bc4 ? 8 : 16),
    });

    private static byte[] BuildDx10Dds(IReadOnlyList<RgbaImage> mips, PoeDdsFormat format, bool bc7Mode5)
    {
        RgbaImage mip0 = mips[0];
        int size = checked(Dx10HeaderSize + mips.Sum(m => EncodedBytes(m.Width, m.Height, format)));
        using var ms = new MemoryStream(size);

        byte[] header = new byte[Dx10HeaderSize];
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0, 4), DdsMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4, 4), 124u); // DDS_HEADER size
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8, 4), 0x00021007u); // CAPS|HEIGHT|WIDTH|PIXELFORMAT|MIPMAPCOUNT
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12, 4), (uint)mip0.Height);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16, 4), (uint)mip0.Width);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(20, 4), 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(24, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(28, 4), (uint)mips.Count);
        // DDS_PIXELFORMAT at offset 76
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(76, 4), 32u);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(80, 4), 0x4u); // DDPF_FOURCC
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(84, 4), Dx10FourCc);
        // dwCaps at offset 108: COMPLEX | TEXTURE | MIPMAP
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(108, 4), mips.Count > 1 ? 0x00401008u : 0x00001000u);
        // DDS_HEADER_DXT10 at offset 128
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(128, 4), ToDxgiFormat(format));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(132, 4), 3u); // D3D10_RESOURCE_DIMENSION_TEXTURE2D
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(136, 4), 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(140, 4), 1u); // arraySize
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(144, 4), 0u);

        ms.Write(header);

        foreach (RgbaImage mip in mips)
        {
            byte[] encoded = format switch
            {
                PoeDdsFormat.Rgba8 or PoeDdsFormat.Rgba8Srgb => mip.Pixels,
                PoeDdsFormat.Bc1 or PoeDdsFormat.Bc1Srgb => CompressBc1(mip),
                PoeDdsFormat.Bc3 or PoeDdsFormat.Bc3Srgb => CompressBc3(mip),
                PoeDdsFormat.Bc4 => CompressBc4(mip),
                PoeDdsFormat.Bc5 => CompressBc5(mip),
                PoeDdsFormat.Bc7 or PoeDdsFormat.Bc7Srgb => CompressBc7(mip, bc7Mode5),
                _ => throw new ArgumentOutOfRangeException(nameof(format)),
            };
            ms.Write(encoded);
        }

        return ms.GetBuffer();
    }

    private static byte[] BuildPoeDdsHeader(IReadOnlyList<RgbaImage> mips, PoeDdsFormat format, int fullDdsLength)
    {
        // Stock 3.29.3d embeds the mip-tail starting at the largest mip with max(w, h) <= 20
        // (e.g. 16x16 for 64x64, 19x19 for 78x78 & 156x156, 20x20 for stock 80x80 currency icons).
        int startMip = 0;
        for (int i = 0; i < mips.Count; i++)
        {
            if (Math.Max(mips[i].Width, mips[i].Height) <= 20)
            {
                startMip = i;
                break;
            }

            startMip = i;
        }

        var tailMips = new List<RgbaImage>(mips.Count - startMip);
        for (int i = startMip; i < mips.Count; i++)
        {
            tailMips.Add(mips[i]);
        }

        byte[] embeddedDds = BuildLegacyRgba8Dds(tailMips);
        byte[] output = new byte[PoeHeaderPrefixSize + embeddedDds.Length];

        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(0, 4), PoeHeaderVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(4, 4), (uint)mips[0].Width);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(8, 4), (uint)mips[0].Height);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(12, 4), (uint)mips.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(16, 4), ToPoeHeaderFormat(format));
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(20, 4), (uint)embeddedDds.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(24, 4), (uint)fullDdsLength);
        Buffer.BlockCopy(embeddedDds, 0, output, PoeHeaderPrefixSize, embeddedDds.Length);

        return output;
    }

    private static byte[] BuildLegacyRgba8Dds(List<RgbaImage> mips)
    {
        RgbaImage top = mips[0];
        using var ms = new MemoryStream();
        byte[] header = new byte[LegacyHeaderSize];
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0, 4), DdsMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4, 4), 124u);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8, 4), 0x0002100Fu); // CAPS|HEIGHT|WIDTH|PITCH|PIXELFORMAT|MIPMAPCOUNT
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12, 4), (uint)top.Height);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16, 4), (uint)top.Width);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(20, 4), (uint)(top.Width * 4));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(24, 4), 1u); // dwDepth = 1 (matches stock 3.29.3d embedded DDS)
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(28, 4), (uint)mips.Count);
        // DDS_PIXELFORMAT: RGBA8 masks matching stock 3.29.3d embedded DDS headers
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(76, 4), 32u);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(80, 4), 0x41u); // DDPF_RGB | DDPF_ALPHAPIXELS
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(88, 4), 32u);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(92, 4), 0x000000FFu); // R
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(96, 4), 0x0000FF00u); // G
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(100, 4), 0x00FF0000u); // B
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(104, 4), 0xFF000000u); // A
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(108, 4), mips.Count > 1 ? 0x00401008u : 0x00001000u);

        ms.Write(header);
        foreach (RgbaImage m in mips)
        {
            ms.Write(m.Pixels);
        }

        return ms.ToArray();
    }

    private static int ComputeExpectedPayloadBytes(int width, int height, int mips, uint dxgiFormat)
    {
        if (width <= 0 || height <= 0 || mips <= 0)
        {
            throw new InvalidDataException(
                $"Invalid DDS dimensions/mips ({width}x{height}, {mips} mips); all must be positive.");
        }

        int maxValidMips = 1;
        int dim = Math.Max(width, height);
        while (dim > 1)
        {
            dim >>= 1;
            maxValidMips++;
        }

        if (mips > maxValidMips)
        {
            throw new InvalidDataException(
                $"DDS mip count {mips} exceeds maximum {maxValidMips} for {width}x{height}.");
        }

        try
        {
            long total = 0;
            for (int i = 0; i < mips; i++)
            {
                long mw = Math.Max(1, width >> i);
                long mh = Math.Max(1, height >> i);
                long levelBytes = dxgiFormat switch
                {
                    28u or 29u => checked(mw * mh * 4L),
                    71u or 72u or 80u or 81u => checked(((mw + 3L) / 4L) * ((mh + 3L) / 4L) * 8L),
                    74u or 75u or 77u or 78u or 83u or 84u or 98u or 99u =>
                        checked(((mw + 3L) / 4L) * ((mh + 3L) / 4L) * 16L),
                    _ => throw new InvalidDataException($"Unsupported DXGI format {dxgiFormat}."),
                };
                total = checked(total + levelBytes);
            }

            return checked((int)total);
        }
        catch (OverflowException ex)
        {
            throw new InvalidDataException(
                $"DDS payload size overflows 32-bit length for {width}x{height} ({mips} mips).", ex);
        }
    }

    private static byte[] CompressBc1(RgbaImage image)
    {
        int blocksX = (image.Width + 3) / 4;
        int blocksY = (image.Height + 3) / 4;
        byte[] output = new byte[blocksX * blocksY * 8];
        Span<byte> blockRgba = stackalloc byte[64];

        int outOffset = 0;
        for (int by = 0; by < blocksY; by++)
        {
            for (int bx = 0; bx < blocksX; bx++)
            {
                ExtractBlock(image, bx * 4, by * 4, blockRgba);
                CompressBc1ColorBlock(blockRgba, output.AsSpan(outOffset, 8));
                outOffset += 8;
            }
        }

        return output;
    }

    private static byte[] CompressBc3(RgbaImage image)
    {
        int blocksX = (image.Width + 3) / 4;
        int blocksY = (image.Height + 3) / 4;
        byte[] output = new byte[blocksX * blocksY * 16];
        Span<byte> blockRgba = stackalloc byte[64];

        int outOffset = 0;
        for (int by = 0; by < blocksY; by++)
        {
            for (int bx = 0; bx < blocksX; bx++)
            {
                ExtractBlock(image, bx * 4, by * 4, blockRgba);
                CompressBc3AlphaBlock(blockRgba, output.AsSpan(outOffset, 8));
                CompressBc1ColorBlock(blockRgba, output.AsSpan(outOffset + 8, 8));
                outOffset += 16;
            }
        }

        return output;
    }

    private static byte[] CompressBc4(RgbaImage image)
    {
        int blocksX = (image.Width + 3) / 4;
        int blocksY = (image.Height + 3) / 4;
        byte[] output = new byte[blocksX * blocksY * 8];
        Span<byte> blockRgba = stackalloc byte[64];

        int outOffset = 0;
        for (int by = 0; by < blocksY; by++)
        {
            for (int bx = 0; bx < blocksX; bx++)
            {
                ExtractBlock(image, bx * 4, by * 4, blockRgba);
                CompressSingleChannelBlock(blockRgba, channelOffset: 0, output.AsSpan(outOffset, 8));
                outOffset += 8;
            }
        }

        return output;
    }

    private static byte[] CompressBc5(RgbaImage image)
    {
        int blocksX = (image.Width + 3) / 4;
        int blocksY = (image.Height + 3) / 4;
        byte[] output = new byte[blocksX * blocksY * 16];
        Span<byte> blockRgba = stackalloc byte[64];

        int outOffset = 0;
        for (int by = 0; by < blocksY; by++)
        {
            for (int bx = 0; bx < blocksX; bx++)
            {
                ExtractBlock(image, bx * 4, by * 4, blockRgba);
                CompressSingleChannelBlock(blockRgba, channelOffset: 0, output.AsSpan(outOffset, 8));
                CompressSingleChannelBlock(blockRgba, channelOffset: 1, output.AsSpan(outOffset + 8, 8));
                outOffset += 16;
            }
        }

        return output;
    }

    private static readonly int[] Bc7Mode6Weights = [0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64];

    private static byte[] CompressBc7(RgbaImage image, bool tryMode5)
    {
        int blocksX = (image.Width + 3) / 4;
        int blocksY = (image.Height + 3) / 4;
        byte[] output = new byte[blocksX * blocksY * 16];
        Span<byte> blockRgba = stackalloc byte[64];

        int outOffset = 0;
        for (int by = 0; by < blocksY; by++)
        {
            for (int bx = 0; bx < blocksX; bx++)
            {
                ExtractBlock(image, bx * 4, by * 4, blockRgba);
                long error = CompressBc7Mode6Block(blockRgba, output.AsSpan(outOffset, 16));
                if (tryMode5 && error > 0)
                {
                    TryCompressBc7Mode5Block(blockRgba, error, output.AsSpan(outOffset, 16));
                }

                outOffset += 16;
            }
        }

        return output;
    }

    private static long CompressBc7Mode6Block(ReadOnlySpan<byte> rgba64, Span<byte> dst16)
    {
        // Compute RGBA bounding box and select endpoints along the dominant axis in 4D RGBA space.
        int minR = 255, minG = 255, minB = 255, minA = 255;
        int maxR = 0, maxG = 0, maxB = 0, maxA = 0;
        float meanR = 0, meanG = 0, meanB = 0, meanA = 0;

        for (int p = 0; p < 16; p++)
        {
            int o = p * 4;
            int r = rgba64[o], g = rgba64[o + 1], b = rgba64[o + 2], a = rgba64[o + 3];
            if (r < minR) minR = r;
            if (g < minG) minG = g;
            if (b < minB) minB = b;
            if (a < minA) minA = a;
            if (r > maxR) maxR = r;
            if (g > maxG) maxG = g;
            if (b > maxB) maxB = b;
            if (a > maxA) maxA = a;
            meanR += r;
            meanG += g;
            meanB += b;
            meanA += a;
        }

        meanR *= 1f / 16f;
        meanG *= 1f / 16f;
        meanB *= 1f / 16f;
        meanA *= 1f / 16f;

        float e0r = minR, e0g = minG, e0b = minB, e0a = minA;
        float e1r = maxR, e1g = maxG, e1b = maxB, e1a = maxA;

        // Pick farthest-apart endpoints projected onto the principal diagonal vector (handles anti-correlated channels like R up, B down).
        float axisR = maxR - minR;
        float axisG = maxG - minG;
        float axisB = maxB - minB;
        float axisA = maxA - minA;
        if (axisR + axisG + axisB + axisA > 0f)
        {
            // Power iteration (3 steps) on 4x4 covariance matrix to find the true principal RGBA axis.
            float dirR = axisR, dirG = axisG, dirB = axisB, dirA = axisA;
            for (int iter = 0; iter < 3; iter++)
            {
                float nr = 0, ng = 0, nb = 0, na = 0;
                for (int p = 0; p < 16; p++)
                {
                    int o = p * 4;
                    float dr = rgba64[o] - meanR;
                    float dg = rgba64[o + 1] - meanG;
                    float db = rgba64[o + 2] - meanB;
                    float da = rgba64[o + 3] - meanA;
                    float dot = (dr * dirR) + (dg * dirG) + (db * dirB) + (da * dirA);
                    nr += dr * dot;
                    ng += dg * dot;
                    nb += db * dot;
                    na += da * dot;
                }

                float len = MathF.Sqrt((nr * nr) + (ng * ng) + (nb * nb) + (na * na));
                if (len < 1e-5f) break;
                dirR = nr / len;
                dirG = ng / len;
                dirB = nb / len;
                dirA = na / len;
            }

            float minProj = float.PositiveInfinity;
            float maxProj = float.NegativeInfinity;
            int minIdx = 0;
            int maxIdx = 0;
            for (int p = 0; p < 16; p++)
            {
                int o = p * 4;
                float proj = ((rgba64[o] - meanR) * dirR)
                    + ((rgba64[o + 1] - meanG) * dirG)
                    + ((rgba64[o + 2] - meanB) * dirB)
                    + ((rgba64[o + 3] - meanA) * dirA);
                if (proj < minProj) { minProj = proj; minIdx = p; }
                if (proj > maxProj) { maxProj = proj; maxIdx = p; }
            }

            e0r = rgba64[minIdx * 4];
            e0g = rgba64[(minIdx * 4) + 1];
            e0b = rgba64[(minIdx * 4) + 2];
            e0a = rgba64[(minIdx * 4) + 3];
            e1r = rgba64[maxIdx * 4];
            e1g = rgba64[(maxIdx * 4) + 1];
            e1b = rgba64[(maxIdx * 4) + 2];
            e1a = rgba64[(maxIdx * 4) + 3];
        }

        // Evaluate all 4 unique p-bit combinations (p0, p1) in {0,1}x{0,1} and keep lowest squared RGBA error.
        long bestTotalErr = long.MaxValue;
        int bestR0 = 0, bestG0 = 0, bestB0 = 0, bestA0 = 0, bestP0 = 0;
        int bestR1 = 0, bestG1 = 0, bestB1 = 0, bestA1 = 0, bestP1 = 0;
        Span<int> bestIndices = stackalloc int[16];
        Span<int> trialIndices = stackalloc int[16];
        Span<int> palR = stackalloc int[16];
        Span<int> palG = stackalloc int[16];
        Span<int> palB = stackalloc int[16];
        Span<int> palA = stackalloc int[16];

        for (int p0 = 0; p0 <= 1; p0++)
        {
            int qR0 = QuantizeBc7Channel7(e0r, p0);
            int qG0 = QuantizeBc7Channel7(e0g, p0);
            int qB0 = QuantizeBc7Channel7(e0b, p0);
            int qA0 = QuantizeBc7Channel7(e0a, p0);
            int r0Full = (qR0 << 1) | p0;
            int g0Full = (qG0 << 1) | p0;
            int b0Full = (qB0 << 1) | p0;
            int a0Full = (qA0 << 1) | p0;

            for (int p1 = 0; p1 <= 1; p1++)
            {
                int qR1 = QuantizeBc7Channel7(e1r, p1);
                int qG1 = QuantizeBc7Channel7(e1g, p1);
                int qB1 = QuantizeBc7Channel7(e1b, p1);
                int qA1 = QuantizeBc7Channel7(e1a, p1);
                int r1Full = (qR1 << 1) | p1;
                int g1Full = (qG1 << 1) | p1;
                int b1Full = (qB1 << 1) | p1;
                int a1Full = (qA1 << 1) | p1;

                for (int k = 0; k < 16; k++)
                {
                    int w = Bc7Mode6Weights[k];
                    palR[k] = ((r0Full * (64 - w)) + (r1Full * w) + 32) >> 6;
                    palG[k] = ((g0Full * (64 - w)) + (g1Full * w) + 32) >> 6;
                    palB[k] = ((b0Full * (64 - w)) + (b1Full * w) + 32) >> 6;
                    palA[k] = ((a0Full * (64 - w)) + (a1Full * w) + 32) >> 6;
                }

                long totalErr = 0;
                for (int p = 0; p < 16; p++)
                {
                    int o = p * 4;
                    int r = rgba64[o], g = rgba64[o + 1], b = rgba64[o + 2], a = rgba64[o + 3];
                    int bestK = 0;
                    int bestPxErr = int.MaxValue;
                    for (int k = 0; k < 16; k++)
                    {
                        int dr = r - palR[k];
                        int dg = g - palG[k];
                        int db = b - palB[k];
                        int da = a - palA[k];
                        int err = (dr * dr) + (dg * dg) + (db * db) + (da * da);
                        if (err < bestPxErr)
                        {
                            bestPxErr = err;
                            bestK = k;
                            if (err == 0) break;
                        }
                    }

                    trialIndices[p] = bestK;
                    totalErr += bestPxErr;
                    if (totalErr >= bestTotalErr) break;
                }

                if (totalErr < bestTotalErr)
                {
                    bestTotalErr = totalErr;
                    bestR0 = qR0; bestG0 = qG0; bestB0 = qB0; bestA0 = qA0; bestP0 = p0;
                    bestR1 = qR1; bestG1 = qG1; bestB1 = qB1; bestA1 = qA1; bestP1 = p1;
                    trialIndices.CopyTo(bestIndices);
                }
            }
        }

        // Enforce BC7 Mode 6 anchor constraint: texel 0 index must have MSB == 0 (value 0..7).
        if ((bestIndices[0] & 8) != 0)
        {
            (bestR0, bestR1) = (bestR1, bestR0);
            (bestG0, bestG1) = (bestG1, bestG0);
            (bestB0, bestB1) = (bestB1, bestB0);
            (bestA0, bestA1) = (bestA1, bestA0);
            (bestP0, bestP1) = (bestP1, bestP0);
            for (int p = 0; p < 16; p++)
            {
                bestIndices[p] = 15 - bestIndices[p];
            }
        }

        // Pack 128-bit BC7 Mode 6 block:
        // [0..6] mode=0x40 (7b), [7..62] R0,R1,G0,G1,B0,B1,A0,A1 (8x7b), [63] p0, [64] p1, [65..67] idx0 (3b), [68..127] idx1..15 (15x4b)
        ulong lo = 0;
        ulong hi = 0;
        int bitPos = 0;

        static void WriteBits(ref ulong loWord, ref ulong hiWord, ref int pos, int value, int bits)
        {
            ulong masked = (ulong)value & ((1UL << bits) - 1UL);
            if (pos < 64)
            {
                loWord |= masked << pos;
                if (pos + bits > 64)
                {
                    hiWord |= masked >> (64 - pos);
                }
            }
            else
            {
                hiWord |= masked << (pos - 64);
            }

            pos += bits;
        }

        WriteBits(ref lo, ref hi, ref bitPos, 0x40, 7);
        WriteBits(ref lo, ref hi, ref bitPos, bestR0, 7);
        WriteBits(ref lo, ref hi, ref bitPos, bestR1, 7);
        WriteBits(ref lo, ref hi, ref bitPos, bestG0, 7);
        WriteBits(ref lo, ref hi, ref bitPos, bestG1, 7);
        WriteBits(ref lo, ref hi, ref bitPos, bestB0, 7);
        WriteBits(ref lo, ref hi, ref bitPos, bestB1, 7);
        WriteBits(ref lo, ref hi, ref bitPos, bestA0, 7);
        WriteBits(ref lo, ref hi, ref bitPos, bestA1, 7);
        WriteBits(ref lo, ref hi, ref bitPos, bestP0, 1);
        WriteBits(ref lo, ref hi, ref bitPos, bestP1, 1);
        WriteBits(ref lo, ref hi, ref bitPos, bestIndices[0], 3);
        for (int p = 1; p < 16; p++)
        {
            WriteBits(ref lo, ref hi, ref bitPos, bestIndices[p], 4);
        }

        BinaryPrimitives.WriteUInt64LittleEndian(dst16[..8], lo);
        BinaryPrimitives.WriteUInt64LittleEndian(dst16.Slice(8, 8), hi);
        return bestTotalErr;
    }

    private static int QuantizeBc7Channel7(float val, int pBit)
    {
        // Choose 7-bit q in [0..127] minimizing |(q*2 + pBit) - val|.
        int q = (int)MathF.Round((val - pBit) * 0.5f);
        return Math.Clamp(q, 0, 127);
    }

    private static void ExtractBlock(RgbaImage image, int startX, int startY, Span<byte> dst64)
    {
        for (int py = 0; py < 4; py++)
        {
            int sy = Math.Min(startY + py, image.Height - 1);
            for (int px = 0; px < 4; px++)
            {
                int sx = Math.Min(startX + px, image.Width - 1);
                int srcIdx = ((sy * image.Width) + sx) * 4;
                int dstIdx = ((py * 4) + px) * 4;
                dst64[dstIdx] = image.Pixels[srcIdx];
                dst64[dstIdx + 1] = image.Pixels[srcIdx + 1];
                dst64[dstIdx + 2] = image.Pixels[srcIdx + 2];
                dst64[dstIdx + 3] = image.Pixels[srcIdx + 3];
            }
        }
    }

    private static void CompressBc1ColorBlock(ReadOnlySpan<byte> rgba64, Span<byte> dst8)
    {
        // Select endpoints via bounding-box inset in RGB space.
        int minR = 255, minG = 255, minB = 255;
        int maxR = 0, maxG = 0, maxB = 0;
        for (int i = 0; i < 64; i += 4)
        {
            int r = rgba64[i];
            int g = rgba64[i + 1];
            int b = rgba64[i + 2];
            if (r < minR) minR = r;
            if (g < minG) minG = g;
            if (b < minB) minB = b;
            if (r > maxR) maxR = r;
            if (g > maxG) maxG = g;
            if (b > maxB) maxB = b;
        }

        int insetR = (maxR - minR) >> 4;
        int insetG = (maxG - minG) >> 4;
        int insetB = (maxB - minB) >> 4;
        minR = Math.Min(255, minR + insetR);
        minG = Math.Min(255, minG + insetG);
        minB = Math.Min(255, minB + insetB);
        maxR = Math.Max(0, maxR - insetR);
        maxG = Math.Max(0, maxG - insetG);
        maxB = Math.Max(0, maxB - insetB);

        ushort c0 = PackRgb565(maxR, maxG, maxB);
        ushort c1 = PackRgb565(minR, minG, minB);

        // Ensure 4-color opaque mode (c0 > c1).
        if (c0 < c1)
        {
            (c0, c1) = (c1, c0);
        }

        if (c0 == c1)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(dst8[..2], c0);
            BinaryPrimitives.WriteUInt16LittleEndian(dst8.Slice(2, 2), c1);
            BinaryPrimitives.WriteUInt32LittleEndian(dst8.Slice(4, 4), 0u);
            return;
        }

        Span<int> palR = stackalloc int[4];
        Span<int> palG = stackalloc int[4];
        Span<int> palB = stackalloc int[4];
        UnpackRgb565(c0, out palR[0], out palG[0], out palB[0]);
        UnpackRgb565(c1, out palR[1], out palG[1], out palB[1]);
        palR[2] = ((2 * palR[0]) + palR[1]) / 3;
        palG[2] = ((2 * palG[0]) + palG[1]) / 3;
        palB[2] = ((2 * palB[0]) + palB[1]) / 3;
        palR[3] = (palR[0] + (2 * palR[1])) / 3;
        palG[3] = (palG[0] + (2 * palG[1])) / 3;
        palB[3] = (palB[0] + (2 * palB[1])) / 3;

        uint indices = 0;
        for (int p = 0; p < 16; p++)
        {
            int r = rgba64[p * 4];
            int g = rgba64[(p * 4) + 1];
            int b = rgba64[(p * 4) + 2];

            int bestIdx = 0;
            int bestErr = int.MaxValue;
            for (int k = 0; k < 4; k++)
            {
                int dr = r - palR[k];
                int dg = g - palG[k];
                int db = b - palB[k];
                int err = (dr * dr) + (dg * dg) + (db * db);
                if (err < bestErr)
                {
                    bestErr = err;
                    bestIdx = k;
                }
            }

            indices |= (uint)bestIdx << (p * 2);
        }

        BinaryPrimitives.WriteUInt16LittleEndian(dst8[..2], c0);
        BinaryPrimitives.WriteUInt16LittleEndian(dst8.Slice(2, 2), c1);
        BinaryPrimitives.WriteUInt32LittleEndian(dst8.Slice(4, 4), indices);
    }

    private static void CompressBc3AlphaBlock(ReadOnlySpan<byte> rgba64, Span<byte> dst8) =>
        CompressSingleChannelBlock(rgba64, channelOffset: 3, dst8);

    private static void CompressSingleChannelBlock(ReadOnlySpan<byte> rgba64, int channelOffset, Span<byte> dst8)
    {
        byte minV = 255;
        byte maxV = 0;
        for (int i = 0; i < 64; i += 4)
        {
            byte v = rgba64[i + channelOffset];
            if (v < minV) minV = v;
            if (v > maxV) maxV = v;
        }

        dst8[0] = maxV;
        dst8[1] = minV;

        if (maxV == minV)
        {
            dst8[2..8].Clear();
            return;
        }

        Span<int> pal = stackalloc int[8];
        pal[0] = maxV;
        pal[1] = minV;
        for (int k = 1; k <= 6; k++)
        {
            pal[k + 1] = (((7 - k) * maxV) + (k * minV) + 3) / 7;
        }

        ulong bits = 0;
        for (int p = 0; p < 16; p++)
        {
            int v = rgba64[(p * 4) + channelOffset];
            int bestIdx = 0;
            int bestErr = int.MaxValue;
            for (int k = 0; k < 8; k++)
            {
                int err = Math.Abs(v - pal[k]);
                if (err < bestErr)
                {
                    bestErr = err;
                    bestIdx = k;
                }
            }

            bits |= (ulong)bestIdx << (p * 3);
        }

        for (int i = 0; i < 6; i++)
        {
            dst8[2 + i] = (byte)((bits >> (i * 8)) & 0xFF);
        }
    }

    private static ushort PackRgb565(int r, int g, int b) =>
        (ushort)(((r & 0xF8) << 8) | ((g & 0xFC) << 3) | (b >> 3));

    private static void UnpackRgb565(ushort c, out int r, out int g, out int b)
    {
        int r5 = (c >> 11) & 0x1F;
        int g6 = (c >> 5) & 0x3F;
        int b5 = c & 0x1F;
        r = (r5 << 3) | (r5 >> 2);
        g = (g6 << 2) | (g6 >> 4);
        b = (b5 << 3) | (b5 >> 2);
    }
}
