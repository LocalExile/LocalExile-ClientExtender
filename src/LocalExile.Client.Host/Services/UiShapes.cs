using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Client.Host.Services;

/// <summary>Rasterized straight-alpha RGBA8 image produced from a <see cref="UiShape"/>.</summary>
internal sealed record ShapeImage(int Width, int Height, byte[] Pixels);

/// <summary>Self-contained Path of Exile 3.29.3d DX10 <c>.dds</c> + <c>.dds.header</c> byte pair.</summary>
internal sealed record GeneratedDdsPair(byte[] DdsBytes, byte[] HeaderBytes);

/// <summary>
/// Software rasterizer for <see cref="UiShape"/> descriptions. Produces straight-alpha RGBA8 pixels with
/// analytic anti-aliased rounded-rectangle edges, 4x4 supersampled diamonds, linear gradients, faded lines,
/// and distance-falloff rounded shadows.
/// </summary>
internal static class UiShapeRasterizer
{
    internal const int MaxDimension = 2048;
    internal const string RendererVersion = "lece-shape-raster-v1";

    private readonly record struct ShapeColor(float R, float G, float B, float A);

    internal static int ComputeShadowPadding(float shadowBlur)
    {
        if (!float.IsFinite(shadowBlur) || shadowBlur <= 0f)
        {
            return 0;
        }

        float padded = MathF.Ceiling(shadowBlur * 0.5f) + 1f;
        return padded >= MaxDimension ? MaxDimension : (int)padded;
    }

    internal static void ValidateShape(UiShape shape)
    {
        ArgumentNullException.ThrowIfNull(shape);
        if (shape.Width < 1 || shape.Width > MaxDimension)
        {
            throw new ArgumentOutOfRangeException(nameof(shape), shape.Width, $"Shape width must be between 1 and {MaxDimension} pixels.");
        }

        if (shape.Height < 1 || shape.Height > MaxDimension)
        {
            throw new ArgumentOutOfRangeException(nameof(shape), shape.Height, $"Shape height must be between 1 and {MaxDimension} pixels.");
        }

        ValidateFiniteNonNegative(shape.BorderWidth, nameof(shape.BorderWidth));
        ValidateFiniteNonNegative(shape.CornerRadius, nameof(shape.CornerRadius));
        ValidateFiniteNonNegative(shape.ShadowBlur, nameof(shape.ShadowBlur));
        if (!float.IsFinite(shape.ShadowOffsetX))
        {
            throw new ArgumentOutOfRangeException(nameof(shape), shape.ShadowOffsetX, "ShadowOffsetX must be finite.");
        }

        if (!float.IsFinite(shape.ShadowOffsetY))
        {
            throw new ArgumentOutOfRangeException(nameof(shape), shape.ShadowOffsetY, "ShadowOffsetY must be finite.");
        }
    }

    private static void ValidateFiniteNonNegative(float value, string name)
    {
        if (!float.IsFinite(value) || value < 0f)
        {
            throw new ArgumentOutOfRangeException(name, value, $"{name} must be finite and non-negative.");
        }
    }

    internal static ShapeImage Render(UiShape shape)
    {
        ValidateShape(shape);
        int width = shape.Width;
        int height = shape.Height;
        byte[] pixels = new byte[checked(width * height * 4)];

        switch (shape.Kind)
        {
            case UiShapeKind.Shadow:
                RenderShadow(shape, pixels);
                break;
            case UiShapeKind.LineHorizontal:
                RenderLine(shape, pixels, horizontal: true);
                break;
            case UiShapeKind.LineVertical:
                RenderLine(shape, pixels, horizontal: false);
                break;
            case UiShapeKind.Diamond:
                RenderDiamond(shape, pixels);
                break;
            case UiShapeKind.Solid:
            case UiShapeKind.RoundedRect:
            case UiShapeKind.GradientLinear:
                RenderBox(shape, pixels);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(shape), shape.Kind, $"Unsupported shape kind '{shape.Kind}'.");
        }

        return new ShapeImage(width, height, pixels);
    }

    private static void RenderBox(UiShape shape, byte[] pixels)
    {
        int width = shape.Width;
        int height = shape.Height;
        float fw = width;
        float fh = height;
        float radius = shape.Kind == UiShapeKind.Solid
            ? 0f
            : Math.Clamp(shape.CornerRadius, 0f, MathF.Min(fw, fh) * 0.5f);
        float borderWidth = shape.BorderWidth;
        ShapeColor fill = Unpack(shape.FillRgba);
        ShapeColor border = Unpack(shape.BorderRgba);
        ShapeColor gradientStart = Unpack(shape.GradientStartRgba);
        ShapeColor gradientEnd = Unpack(shape.GradientEndRgba);
        bool isGradient = shape.Kind == UiShapeKind.GradientLinear;
        bool drawFill = isGradient || fill.A > 0f;
        bool drawBorder = borderWidth > 0f && border.A > 0f;

        for (int y = 0; y < height; y++)
        {
            float py = y + 0.5f;
            for (int x = 0; x < width; x++)
            {
                float px = x + 0.5f;
                float distance = SdRoundedRect(px, py, 0f, 0f, fw, fh, radius);
                float outerCoverage = CoverageFromSdf(distance);
                if (outerCoverage <= 0f)
                {
                    continue;
                }

                float premulR = 0f;
                float premulG = 0f;
                float premulB = 0f;
                float alpha = 0f;

                if (drawFill)
                {
                    ShapeColor color = isGradient
                        ? Lerp(
                            gradientStart,
                            gradientEnd,
                            shape.GradientHorizontal ? ((x + 0.5f) / fw) : ((y + 0.5f) / fh))
                        : fill;
                    float sourceAlpha = color.A * outerCoverage;
                    if (sourceAlpha > 0f)
                    {
                        premulR = color.R * sourceAlpha;
                        premulG = color.G * sourceAlpha;
                        premulB = color.B * sourceAlpha;
                        alpha = sourceAlpha;
                    }
                }

                if (drawBorder)
                {
                    float innerCoverage = CoverageFromSdf(distance + borderWidth);
                    float borderCoverage = MathF.Max(0f, outerCoverage - innerCoverage);
                    float sourceAlpha = border.A * borderCoverage;
                    if (sourceAlpha > 0f)
                    {
                        float inv = 1f - sourceAlpha;
                        premulR = (border.R * sourceAlpha) + (premulR * inv);
                        premulG = (border.G * sourceAlpha) + (premulG * inv);
                        premulB = (border.B * sourceAlpha) + (premulB * inv);
                        alpha = sourceAlpha + (alpha * inv);
                    }
                }

                WritePremultiplied(pixels, ((y * width) + x) * 4, premulR, premulG, premulB, alpha);
            }
        }
    }

    private static void RenderDiamond(UiShape shape, byte[] pixels)
    {
        const int Samples = 4;
        const int TotalSamples = Samples * Samples;
        int width = shape.Width;
        int height = shape.Height;
        float halfW = width * 0.5f;
        float halfH = height * 0.5f;
        float centerX = halfW;
        float centerY = halfH;
        float gradientMagnitude = MathF.Sqrt((1f / (halfW * halfW)) + (1f / (halfH * halfH)));
        float borderThreshold = -shape.BorderWidth * gradientMagnitude;
        ShapeColor fill = Unpack(shape.FillRgba);
        ShapeColor border = Unpack(shape.BorderRgba);
        bool drawFill = fill.A > 0f;
        bool drawBorder = shape.BorderWidth > 0f && border.A > 0f;

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int outerHits = 0;
                int innerHits = 0;
                for (int sy = 0; sy < Samples; sy++)
                {
                    float py = y + ((sy + 0.5f) / Samples);
                    float ny = MathF.Abs(py - centerY) / halfH;
                    for (int sx = 0; sx < Samples; sx++)
                    {
                        float px = x + ((sx + 0.5f) / Samples);
                        float nx = MathF.Abs(px - centerX) / halfW;
                        float value = (nx + ny) - 1f;
                        if (value <= 0f)
                        {
                            outerHits++;
                            if (drawBorder && value <= borderThreshold)
                            {
                                innerHits++;
                            }
                        }
                    }
                }

                float outerCoverage = (float)outerHits / TotalSamples;
                if (outerCoverage <= 0f)
                {
                    continue;
                }

                float premulR = 0f;
                float premulG = 0f;
                float premulB = 0f;
                float alpha = 0f;

                if (drawFill)
                {
                    float sourceAlpha = fill.A * outerCoverage;
                    if (sourceAlpha > 0f)
                    {
                        premulR = fill.R * sourceAlpha;
                        premulG = fill.G * sourceAlpha;
                        premulB = fill.B * sourceAlpha;
                        alpha = sourceAlpha;
                    }
                }

                if (drawBorder)
                {
                    float innerCoverage = (float)innerHits / TotalSamples;
                    float borderCoverage = MathF.Max(0f, outerCoverage - innerCoverage);
                    float sourceAlpha = border.A * borderCoverage;
                    if (sourceAlpha > 0f)
                    {
                        float inv = 1f - sourceAlpha;
                        premulR = (border.R * sourceAlpha) + (premulR * inv);
                        premulG = (border.G * sourceAlpha) + (premulG * inv);
                        premulB = (border.B * sourceAlpha) + (premulB * inv);
                        alpha = sourceAlpha + (alpha * inv);
                    }
                }

                WritePremultiplied(pixels, ((y * width) + x) * 4, premulR, premulG, premulB, alpha);
            }
        }
    }

    private static void RenderLine(UiShape shape, byte[] pixels, bool horizontal)
    {
        int width = shape.Width;
        int height = shape.Height;
        bool useGradient = shape.GradientStartRgba != 0u || shape.GradientEndRgba != 0u;
        ShapeColor solid = Unpack(shape.FillRgba);
        ShapeColor start = Unpack(shape.GradientStartRgba);
        ShapeColor end = Unpack(shape.GradientEndRgba);

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                float t = horizontal ? ((x + 0.5f) / width) : ((y + 0.5f) / height);
                ShapeColor color = useGradient ? Lerp(start, end, t) : solid;
                int index = ((y * width) + x) * 4;
                pixels[index] = ToByte(color.R);
                pixels[index + 1] = ToByte(color.G);
                pixels[index + 2] = ToByte(color.B);
                pixels[index + 3] = ToByte(color.A);
            }
        }
    }

    private static void RenderShadow(UiShape shape, byte[] pixels)
    {
        int width = shape.Width;
        int height = shape.Height;
        float blur = shape.ShadowBlur;
        int padding = ComputeShadowPadding(blur);
        float coreX = padding + shape.ShadowOffsetX;
        float coreY = padding + shape.ShadowOffsetY;
        float coreWidth = width - (padding * 2);
        float coreHeight = height - (padding * 2);
        ShapeColor shadow = Unpack(shape.ShadowRgba);
        if (coreWidth <= 0f || coreHeight <= 0f || shadow.A <= 0f)
        {
            return;
        }

        float radius = Math.Clamp(shape.CornerRadius, 0f, MathF.Min(coreWidth, coreHeight) * 0.5f);
        byte red = ToByte(shadow.R);
        byte green = ToByte(shadow.G);
        byte blue = ToByte(shadow.B);

        for (int y = 0; y < height; y++)
        {
            float py = y + 0.5f;
            for (int x = 0; x < width; x++)
            {
                float px = x + 0.5f;
                float distance = SdRoundedRect(px, py, coreX, coreY, coreWidth, coreHeight, radius);
                float coverage;
                if (blur <= 0f)
                {
                    coverage = CoverageFromSdf(distance);
                }
                else
                {
                    float t = Clamp01(0.5f - (distance / blur));
                    coverage = t * t * (3f - (2f * t));
                }

                float alpha = shadow.A * coverage;
                if (alpha <= 0f)
                {
                    continue;
                }

                byte alphaByte = ToByte(alpha);
                if (alphaByte == 0)
                {
                    continue;
                }

                int index = ((y * width) + x) * 4;
                pixels[index] = red;
                pixels[index + 1] = green;
                pixels[index + 2] = blue;
                pixels[index + 3] = alphaByte;
            }
        }
    }

    private static float SdRoundedRect(float px, float py, float x, float y, float width, float height, float radius)
    {
        float centerX = x + (width * 0.5f);
        float centerY = y + (height * 0.5f);
        float halfW = width * 0.5f;
        float halfH = height * 0.5f;
        float qx = MathF.Abs(px - centerX) - (halfW - radius);
        float qy = MathF.Abs(py - centerY) - (halfH - radius);
        float outsideX = MathF.Max(qx, 0f);
        float outsideY = MathF.Max(qy, 0f);
        float outside = MathF.Sqrt((outsideX * outsideX) + (outsideY * outsideY));
        float inside = MathF.Min(MathF.Max(qx, qy), 0f);
        return outside + inside - radius;
    }

    private static float CoverageFromSdf(float distance) => Clamp01(0.5f - distance);

    private static float Clamp01(float value) => value <= 0f ? 0f : value >= 1f ? 1f : value;

    private static ShapeColor Unpack(uint rgba) => new(
        ((rgba >> 24) & 0xFFu) / 255f,
        ((rgba >> 16) & 0xFFu) / 255f,
        ((rgba >> 8) & 0xFFu) / 255f,
        (rgba & 0xFFu) / 255f);

    private static ShapeColor Lerp(ShapeColor start, ShapeColor end, float t) => new(
        start.R + ((end.R - start.R) * t),
        start.G + ((end.G - start.G) * t),
        start.B + ((end.B - start.B) * t),
        start.A + ((end.A - start.A) * t));

    private static byte ToByte(float value)
    {
        int rounded = (int)MathF.Round(Math.Clamp(value, 0f, 1f) * 255f);
        return (byte)Math.Clamp(rounded, 0, 255);
    }

    private static void WritePremultiplied(byte[] pixels, int index, float premulR, float premulG, float premulB, float alpha)
    {
        if (alpha <= 0f)
        {
            return;
        }

        byte alphaByte = ToByte(alpha);
        if (alphaByte == 0)
        {
            return;
        }

        float inv = 1f / alpha;
        pixels[index] = ToByte(premulR * inv);
        pixels[index + 1] = ToByte(premulG * inv);
        pixels[index + 2] = ToByte(premulB * inv);
        pixels[index + 3] = alphaByte;
    }
}

/// <summary>
/// Self-contained PoE 3.29.3d RGBA8 DX10 DDS + <c>.dds.header</c> encoder matching
/// <c>DdsTextureConverter.WritePair</c> output layout (148-byte DX10 header, full mip chain down to 1x1,
/// 28-byte PoE header with embedded legacy RGBA8 tail DDS starting at the first mip &lt;= 20px).
/// </summary>
internal static class UiDdsEncoder
{
    private const uint DdsMagic = 0x20534444u; // "DDS "
    private const uint Dx10FourCc = 0x30315844u; // "DX10"
    private const uint DxgiFormatRgba8Unorm = 28u;
    private const uint PoeHeaderFormatRgba8 = 21u;
    private const int LegacyHeaderSize = 128;
    private const int Dx10HeaderSize = 148;
    private const int PoeHeaderPrefixSize = 28;
    private const uint PoeHeaderVersion = 3;

    private sealed record MipLevel(int Width, int Height, byte[] Pixels);

    internal static GeneratedDdsPair Encode(byte[] pixels, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        if (pixels.Length != checked(width * height * 4))
        {
            throw new ArgumentException($"Expected {width * height * 4} RGBA bytes, got {pixels.Length}.", nameof(pixels));
        }

        List<MipLevel> mips = GenerateMipChain(pixels, width, height);
        byte[] ddsBytes = BuildDx10Dds(mips);
        byte[] headerBytes = BuildPoeDdsHeader(mips, ddsBytes.Length);
        return new GeneratedDdsPair(ddsBytes, headerBytes);
    }

    private static List<MipLevel> GenerateMipChain(byte[] pixels, int width, int height)
    {
        var mips = new List<MipLevel> { new(width, height, pixels) };
        MipLevel current = mips[0];
        while (current.Width > 1 || current.Height > 1)
        {
            current = DownsampleHalf(current);
            mips.Add(current);
        }

        return mips;
    }

    private static MipLevel DownsampleHalf(MipLevel source)
    {
        int width = source.Width;
        int height = source.Height;
        int nextW = Math.Max(1, width >> 1);
        int nextH = Math.Max(1, height >> 1);
        byte[] sourcePixels = source.Pixels;
        byte[] dst = new byte[nextW * nextH * 4];

        for (int y = 0; y < nextH; y++)
        {
            int sy0 = Math.Min(y * 2, height - 1);
            int syEnd = y == nextH - 1 ? height : sy0 + 2;
            for (int x = 0; x < nextW; x++)
            {
                int sx0 = Math.Min(x * 2, width - 1);
                int sxEnd = x == nextW - 1 ? width : sx0 + 2;
                int count = (syEnd - sy0) * (sxEnd - sx0);
                int sumA = 0;
                int sumR = 0;
                int sumG = 0;
                int sumB = 0;
                for (int sy = sy0; sy < syEnd; sy++)
                {
                    for (int sx = sx0; sx < sxEnd; sx++)
                    {
                        int p = ((sy * width) + sx) * 4;
                        int alpha = sourcePixels[p + 3];
                        sumA += alpha;
                        sumR += sourcePixels[p] * alpha;
                        sumG += sourcePixels[p + 1] * alpha;
                        sumB += sourcePixels[p + 2] * alpha;
                    }
                }

                int di = ((y * nextW) + x) * 4;
                int divisor = Math.Max(1, sumA);
                dst[di] = (byte)((sumR + (divisor / 2)) / divisor);
                dst[di + 1] = (byte)((sumG + (divisor / 2)) / divisor);
                dst[di + 2] = (byte)((sumB + (divisor / 2)) / divisor);
                dst[di + 3] = (byte)((sumA + (count / 2)) / count);
            }
        }

        return new MipLevel(nextW, nextH, dst);
    }

    private static byte[] BuildDx10Dds(List<MipLevel> mips)
    {
        MipLevel mip0 = mips[0];
        int totalLength = Dx10HeaderSize;
        foreach (MipLevel mip in mips)
        {
            totalLength = checked(totalLength + (mip.Width * mip.Height * 4));
        }

        byte[] output = new byte[totalLength];
        Span<byte> header = output.AsSpan(0, Dx10HeaderSize);
        WriteUInt32(header, 0, DdsMagic);
        WriteUInt32(header, 4, 124u);
        WriteUInt32(header, 8, 0x00021007u); // CAPS | HEIGHT | WIDTH | PIXELFORMAT | MIPMAPCOUNT
        WriteUInt32(header, 12, (uint)mip0.Height);
        WriteUInt32(header, 16, (uint)mip0.Width);
        WriteUInt32(header, 20, 0u);
        WriteUInt32(header, 24, 1u);
        WriteUInt32(header, 28, (uint)mips.Count);
        WriteUInt32(header, 76, 32u);
        WriteUInt32(header, 80, 0x4u); // DDPF_FOURCC
        WriteUInt32(header, 84, Dx10FourCc);
        WriteUInt32(header, 108, mips.Count > 1 ? 0x00401008u : 0x00001000u);
        WriteUInt32(header, 128, DxgiFormatRgba8Unorm);
        WriteUInt32(header, 132, 3u); // D3D10_RESOURCE_DIMENSION_TEXTURE2D
        WriteUInt32(header, 136, 0u);
        WriteUInt32(header, 140, 1u);
        WriteUInt32(header, 144, 0u);

        int offset = Dx10HeaderSize;
        foreach (MipLevel mip in mips)
        {
            Buffer.BlockCopy(mip.Pixels, 0, output, offset, mip.Pixels.Length);
            offset += mip.Pixels.Length;
        }

        return output;
    }

    private static byte[] BuildPoeDdsHeader(List<MipLevel> mips, int fullDdsLength)
    {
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

        var tailMips = new List<MipLevel>(mips.Count - startMip);
        for (int i = startMip; i < mips.Count; i++)
        {
            tailMips.Add(mips[i]);
        }

        byte[] embeddedDds = BuildLegacyRgba8Dds(tailMips);
        byte[] output = new byte[PoeHeaderPrefixSize + embeddedDds.Length];
        Span<byte> prefix = output.AsSpan(0, PoeHeaderPrefixSize);
        WriteUInt32(prefix, 0, PoeHeaderVersion);
        WriteUInt32(prefix, 4, (uint)mips[0].Width);
        WriteUInt32(prefix, 8, (uint)mips[0].Height);
        WriteUInt32(prefix, 12, (uint)mips.Count);
        WriteUInt32(prefix, 16, PoeHeaderFormatRgba8);
        WriteUInt32(prefix, 20, (uint)embeddedDds.Length);
        WriteUInt32(prefix, 24, (uint)fullDdsLength);
        Buffer.BlockCopy(embeddedDds, 0, output, PoeHeaderPrefixSize, embeddedDds.Length);
        return output;
    }

    private static byte[] BuildLegacyRgba8Dds(List<MipLevel> mips)
    {
        MipLevel top = mips[0];
        int payloadLength = 0;
        foreach (MipLevel mip in mips)
        {
            payloadLength = checked(payloadLength + (mip.Width * mip.Height * 4));
        }

        byte[] output = new byte[LegacyHeaderSize + payloadLength];
        Span<byte> header = output.AsSpan(0, LegacyHeaderSize);
        WriteUInt32(header, 0, DdsMagic);
        WriteUInt32(header, 4, 124u);
        WriteUInt32(header, 8, 0x0002100Fu); // CAPS | HEIGHT | WIDTH | PITCH | PIXELFORMAT | MIPMAPCOUNT
        WriteUInt32(header, 12, (uint)top.Height);
        WriteUInt32(header, 16, (uint)top.Width);
        WriteUInt32(header, 20, (uint)(top.Width * 4));
        WriteUInt32(header, 24, 1u);
        WriteUInt32(header, 28, (uint)mips.Count);
        WriteUInt32(header, 76, 32u);
        WriteUInt32(header, 80, 0x41u); // DDPF_RGB | DDPF_ALPHAPIXELS
        WriteUInt32(header, 88, 32u);
        WriteUInt32(header, 92, 0x000000FFu);
        WriteUInt32(header, 96, 0x0000FF00u);
        WriteUInt32(header, 100, 0x00FF0000u);
        WriteUInt32(header, 104, 0xFF000000u);
        WriteUInt32(header, 108, mips.Count > 1 ? 0x00401008u : 0x00001000u);

        int offset = LegacyHeaderSize;
        foreach (MipLevel mip in mips)
        {
            Buffer.BlockCopy(mip.Pixels, 0, output, offset, mip.Pixels.Length);
            offset += mip.Pixels.Length;
        }

        return output;
    }

    private static void WriteUInt32(Span<byte> buffer, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.Slice(offset, 4), value);
}

/// <summary>
/// Host implementation of <see cref="IUiShapeService"/>. Rasterizes shapes, encodes PoE DX10 DDS pairs,
/// registers them as virtual files, caches them with an LRU bound, and binds native <c>Picture</c> controls.
/// </summary>
internal sealed class UiShapeService : IUiShapeService
{
    internal const int MaxCacheEntries = 2048;
    private const string TextureDirectory = "Art/2DArt/UIImages/Mods/LECE/Generated/";

    private sealed class CacheEntry(
        UiShape shape,
        string path,
        LinkedListNode<UiShape> node,
        IDisposable ddsRegistration,
        IDisposable headerRegistration,
        bool isEphemeral)
    {
        public UiShape Shape { get; } = shape;
        public string Path { get; } = path;
        public LinkedListNode<UiShape> Node { get; } = node;
        public IDisposable DdsRegistration { get; } = ddsRegistration;
        public IDisposable HeaderRegistration { get; } = headerRegistration;
        public bool IsEphemeral { get; set; } = isEphemeral;
        public bool IsDisposed { get; set; }
        public int RefCount { get; set; }
    }

    private sealed class PictureBinding(IPicture picture, CacheEntry entry)
    {
        public WeakReference<IPicture> PictureRef { get; } = new(picture);
        public CacheEntry Entry { get; set; } = entry;
    }

    private readonly UiService _ui;
    private readonly IFileOverlayService _files;
    private readonly Dictionary<UiShape, CacheEntry> _cache = new();
    private readonly LinkedList<UiShape> _lru = new();
    private readonly HashSet<PictureBinding> _activeBindings = [];
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<IPicture, PictureBinding>
        _pictureBindings = new();
    private readonly Lock _gate = new();

    internal int CachedEntryCount
    {
        get
        {
            lock (_gate)
            {
                return _cache.Count;
            }
        }
    }

    internal UiShapeService(UiService ui, IFileOverlayService files)
    {
        _ui = ui;
        _files = files;
    }

    /// <inheritdoc/>
    public string GetOrCreateTexture(UiShape shape) =>
        AcquireTextureCore(shape, ephemeral: false, pinRef: false).Path;

    private (string Path, CacheEntry Entry) AcquireTextureCore(UiShape shape, bool ephemeral, bool pinRef)
    {
        UiShapeRasterizer.ValidateShape(shape);
        lock (_gate)
        {
            if (_cache.TryGetValue(shape, out CacheEntry? existing))
            {
                if (!ephemeral)
                {
                    existing.IsEphemeral = false;
                }

                if (pinRef)
                {
                    existing.RefCount++;
                }

                _lru.Remove(existing.Node);
                _lru.AddFirst(existing.Node);
                return (existing.Path, existing);
            }
        }

        string path = BuildTexturePath(shape);
        ShapeImage image = UiShapeRasterizer.Render(shape);
        GeneratedDdsPair encoded = UiDdsEncoder.Encode(image.Pixels, image.Width, image.Height);
        IDisposable ddsRegistration = _files.RegisterVirtualFile(path, encoded.DdsBytes);
        IDisposable headerRegistration;
        try
        {
            headerRegistration = _files.RegisterVirtualFile(path + ".header", encoded.HeaderBytes);
        }
        catch
        {
            ddsRegistration.Dispose();
            throw;
        }

        List<CacheEntry>? toDispose = null;
        CacheEntry? resultEntry = null;
        string resultPath;
        bool disposeNewRegistrations = false;
        lock (_gate)
        {
            if (_cache.TryGetValue(shape, out CacheEntry? raced))
            {
                if (!ephemeral)
                {
                    raced.IsEphemeral = false;
                }

                if (pinRef)
                {
                    raced.RefCount++;
                }

                _lru.Remove(raced.Node);
                _lru.AddFirst(raced.Node);
                resultEntry = raced;
                resultPath = raced.Path;
                disposeNewRegistrations = true;
            }
            else
            {
                if (_cache.Count >= MaxCacheEntries)
                {
                    SweepDeadBindingsLocked(ref toDispose);
                    while (_cache.Count >= MaxCacheEntries && TryEvictOldestLocked(ref toDispose))
                    {
                    }
                }

                LinkedListNode<UiShape> node = _lru.AddFirst(shape);
                resultEntry = new CacheEntry(shape, path, node, ddsRegistration, headerRegistration, ephemeral)
                {
                    RefCount = pinRef ? 1 : 0,
                };
                _cache[shape] = resultEntry;
                resultPath = path;
            }
        }

        if (disposeNewRegistrations)
        {
            try { headerRegistration.Dispose(); }
            catch { }
            try { ddsRegistration.Dispose(); }
            catch { }
        }

        DisposeEntries(toDispose);
        return (resultPath, resultEntry);
    }

    /// <inheritdoc/>
    public IPicture CreatePicture(IUiControl parent, UiShape shape, string? id = null)
    {
        ArgumentNullException.ThrowIfNull(parent);
        (string path, CacheEntry pinned) = AcquireTextureCore(shape, ephemeral: false, pinRef: true);
        IPicture? picture = null;
        try
        {
            picture = _ui.CreatePicture(parent, null, id);
            picture.SetTexture(path, resizeToImage: true);
            picture.SetSize(shape.Width, shape.Height);
            List<CacheEntry>? toDispose = null;
            lock (_gate)
            {
                BindPictureLocked(picture, pinned, ref toDispose);
            }

            DisposeEntries(toDispose);
            return picture;
        }
        catch
        {
            List<CacheEntry>? toDispose = null;
            lock (_gate)
            {
                DecrementEntryRefLocked(pinned, ref toDispose);
            }

            DisposeEntries(toDispose);
            picture?.Destroy();
            throw;
        }
    }

    /// <inheritdoc/>
    public void ApplyShape(IPicture picture, UiShape shape, bool resize = true) =>
        ApplyShape(picture, shape, resize, ephemeral: false);

    internal void ApplyShape(IPicture picture, UiShape shape, bool resize, bool ephemeral)
    {
        ArgumentNullException.ThrowIfNull(picture);
        (string path, CacheEntry pinned) = AcquireTextureCore(shape, ephemeral, pinRef: true);
        try
        {
            picture.SetTexture(path, resizeToImage: resize);
            if (resize)
            {
                picture.SetSize(shape.Width, shape.Height);
            }

            List<CacheEntry>? toDispose = null;
            lock (_gate)
            {
                BindPictureLocked(picture, pinned, ref toDispose);
            }

            DisposeEntries(toDispose);
        }
        catch
        {
            List<CacheEntry>? toDispose = null;
            lock (_gate)
            {
                DecrementEntryRefLocked(pinned, ref toDispose);
            }

            DisposeEntries(toDispose);
            throw;
        }
    }

    internal void ReleasePicture(IPicture picture)
    {
        ArgumentNullException.ThrowIfNull(picture);
        List<CacheEntry>? toDispose = null;
        lock (_gate)
        {
            UnbindPictureLocked(picture, ref toDispose);
        }

        DisposeEntries(toDispose);
    }

    private void BindPictureLocked(IPicture picture, CacheEntry pinned, ref List<CacheEntry>? toDispose)
    {
        if (pinned.IsDisposed)
        {
            DecrementEntryRefLocked(pinned, ref toDispose);
            return;
        }

        if (_pictureBindings.TryGetValue(picture, out PictureBinding? prev))
        {
            if (ReferenceEquals(prev.Entry, pinned))
            {
                // Transfer of temporary pin is redundant when already bound to the exact same entry.
                DecrementEntryRefLocked(pinned, ref toDispose);
                return;
            }

            CacheEntry oldEntry = prev.Entry;
            prev.Entry = pinned;
            if (picture is UiPictureNode reboundNode)
            {
                reboundNode.SetShapeReleaseCallback(ReleasePicture);
            }

            DecrementEntryRefLocked(oldEntry, ref toDispose);
        }
        else
        {
            if (_activeBindings.Count >= MaxCacheEntries)
            {
                SweepDeadBindingsLocked(ref toDispose);
            }

            var binding = new PictureBinding(picture, pinned);
            _pictureBindings.Add(picture, binding);
            _activeBindings.Add(binding);
            if (picture is UiPictureNode node)
            {
                node.SetShapeReleaseCallback(ReleasePicture);
            }
        }
    }

    private void UnbindPictureLocked(IPicture picture, ref List<CacheEntry>? toDispose)
    {
        if (picture is UiPictureNode node)
        {
            node.SetShapeReleaseCallback(null);
        }

        if (_pictureBindings.TryGetValue(picture, out PictureBinding? prev))
        {
            _pictureBindings.Remove(picture);
            _activeBindings.Remove(prev);
            DecrementEntryRefLocked(prev.Entry, ref toDispose);
        }
    }

    private void SweepDeadBindingsLocked(ref List<CacheEntry>? toDispose)
    {
        List<PictureBinding>? deadBindings = null;
        foreach (PictureBinding binding in _activeBindings)
        {
            if (!binding.PictureRef.TryGetTarget(out _))
            {
                deadBindings ??= [];
                deadBindings.Add(binding);
            }
        }

        if (deadBindings is null)
        {
            return;
        }

        foreach (PictureBinding binding in deadBindings)
        {
            if (_activeBindings.Remove(binding))
            {
                DecrementEntryRefLocked(binding.Entry, ref toDispose);
            }
        }
    }

    private void DecrementEntryRefLocked(CacheEntry entry, ref List<CacheEntry>? toDispose)
    {
        if (entry.RefCount > 0)
        {
            entry.RefCount--;
        }

        if (entry.RefCount == 0 && entry.IsEphemeral && !entry.IsDisposed)
        {
            if (_cache.TryGetValue(entry.Shape, out CacheEntry? cur) && ReferenceEquals(cur, entry))
            {
                _lru.Remove(entry.Node);
                _cache.Remove(entry.Shape);
                entry.IsDisposed = true;
                toDispose ??= [];
                toDispose.Add(entry);
            }
        }
    }

    private bool TryEvictOldestLocked(ref List<CacheEntry>? toDispose)
    {
        LinkedListNode<UiShape>? node = _lru.Last;
        while (node is not null)
        {
            LinkedListNode<UiShape>? prev = node.Previous;
            UiShape key = node.Value;
            if (_cache.TryGetValue(key, out CacheEntry? entry) && entry.RefCount <= 0)
            {
                _lru.Remove(node);
                _cache.Remove(key);
                entry.IsDisposed = true;
                toDispose ??= [];
                toDispose.Add(entry);
                return true;
            }

            node = prev;
        }

        return false;
    }

    private static void DisposeEntries(List<CacheEntry>? entries)
    {
        if (entries is null)
        {
            return;
        }

        foreach (CacheEntry entry in entries)
        {
            DisposeEntry(entry);
        }
    }

    private static void DisposeEntry(CacheEntry entry)
    {
        try { entry.HeaderRegistration.Dispose(); }
        catch { }
        try { entry.DdsRegistration.Dispose(); }
        catch { }
    }

    internal void ClearCache()
    {
        CacheEntry[] snapshot;
        lock (_gate)
        {
            _activeBindings.Clear();
            _pictureBindings.Clear();
            if (_cache.Count == 0)
            {
                return;
            }

            snapshot = [.. _cache.Values];
            foreach (CacheEntry entry in snapshot)
            {
                entry.IsDisposed = true;
            }

            _cache.Clear();
            _lru.Clear();
        }

        foreach (CacheEntry entry in snapshot)
        {
            DisposeEntry(entry);
        }
    }

    private static string BuildTexturePath(UiShape shape)
    {
        var builder = new StringBuilder(256);
        builder.Append(UiShapeRasterizer.RendererVersion).Append('|');
        builder.Append((int)shape.Kind).Append('|');
        builder.Append(shape.Width.ToString(CultureInfo.InvariantCulture)).Append('x').Append(shape.Height.ToString(CultureInfo.InvariantCulture)).Append('|');
        AppendColor(builder, shape.FillRgba);
        AppendColor(builder, shape.BorderRgba);
        AppendFloatBits(builder, shape.BorderWidth);
        AppendFloatBits(builder, shape.CornerRadius);
        AppendColor(builder, shape.GradientStartRgba);
        AppendColor(builder, shape.GradientEndRgba);
        builder.Append(shape.GradientHorizontal ? '1' : '0');
        AppendFloatBits(builder, shape.ShadowBlur);
        AppendFloatBits(builder, shape.ShadowOffsetX);
        AppendFloatBits(builder, shape.ShadowOffsetY);
        AppendColor(builder, shape.ShadowRgba);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
        string hex = Convert.ToHexString(hash.AsSpan(0, 16)).ToLowerInvariant();
        return TextureDirectory + hex + ".dds";
    }

    private static void AppendColor(StringBuilder builder, uint rgba)
    {
        builder.Append(rgba.ToString("X8", CultureInfo.InvariantCulture));
    }

    private static void AppendFloatBits(StringBuilder builder, float value)
    {
        float normalized = value == 0f ? 0f : value;
        builder.Append(BitConverter.SingleToInt32Bits(normalized).ToString("X8", CultureInfo.InvariantCulture));
    }
}
