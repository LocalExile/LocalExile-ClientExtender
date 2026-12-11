using System.Buffers.Binary;
using LocalExile.Client.AssetPipeline.Dds;

namespace LocalExile.Client.AssetPipeline.Mesh;

/// <summary>Result of <see cref="GlbTextureWriter.BuildMaterialTextures"/>.</summary>
/// <param name="Files">Virtual path of each <c>.dds</c> to write, with its converted data (write the <c>.dds.header</c> too).</param>
/// <param name="Missing">Virtual paths a <c>.mat</c> names but the GLB has no embedded image for (nothing built).</param>
public sealed record GlbTextureSet(IReadOnlyList<KeyValuePair<string, DdsOutput>> Files, IReadOnlyList<string> Missing);

/// <summary>
/// Builds, in memory, the textures that the <c>.mat</c> files of a <see cref="GlbToFmtConverter"/> /
/// <see cref="GlbToSmdConverter"/> bundle name, from the GLB's embedded images: albedo (BC1, or RGBA8 for MASK/BLEND
/// materials), the packed <c>NormalGlossAO_TEX</c> (normal + roughness + occlusion via
/// <see cref="RgbaImage.PackNormalRoughnessAo"/>, or the shared flat normal), metallic-roughness (RGBA8), occlusion (BC4)
/// and emissive (BC1). Formats match the ones the <c>.mat</c> declares (<see cref="PoePbrMaterialSpec"/> defaults).
/// Nothing is written to disk, so a caller can convert everything before writing anything.
/// Only PNG, JPEG and WebP images are accepted; the bytes must match the declared MIME type, and the size is read
/// from the image header before anything is decoded.
/// </summary>
public static class GlbTextureWriter
{
    /// <summary>Largest width or height accepted for an embedded image.</summary>
    public const int MaxImageDimension = 8192;

    /// <summary>Default budget for <see cref="BuildMaterialTextures"/>: decoded and packed pixels of one call together.</summary>
    public const long DefaultMaxTotalPixels = 4L * MaxImageDimension * MaxImageDimension;

    /// <param name="scene">The parsed GLB the bundle was converted from.</param>
    /// <param name="bindings">The bundle's <c>MaterialBindings</c>.</param>
    /// <param name="flatNormalPath">The bundle's <c>FlatNormalTexturePath</c>; built only when a material uses it.</param>
    /// <param name="maxTotalPixels">Most pixels (decoded images plus packed normals) one call may hold.</param>
    /// <exception cref="InvalidDataException">An image has an unsupported type, does not match its MIME type, cannot be
    /// decoded, is larger than <see cref="MaxImageDimension"/>, or the call would exceed <paramref name="maxTotalPixels"/>.</exception>
    public static GlbTextureSet BuildMaterialTextures(
        GlbScene scene,
        IReadOnlyList<PoeMaterialTextureBinding> bindings,
        string flatNormalPath,
        long maxTotalPixels = DefaultMaxTotalPixels)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(bindings);
        ArgumentException.ThrowIfNullOrEmpty(flatNormalPath);

        var files = new List<KeyValuePair<string, DdsOutput>>();
        var missing = new List<string>();
        var donePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var doneMats = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var decoded = new Dictionary<int, RgbaImage?>();
        long pixels = 0;

        void Spend(long count, string what)
        {
            pixels += count;
            if (pixels > maxTotalPixels)
            {
                throw new InvalidDataException(
                    $"{what} takes the textures of this GLB past {maxTotalPixels} pixels in total; use smaller or fewer images.");
            }
        }

        RgbaImage? Image(int? index) =>
            index is not int idx ? null
            : decoded.TryGetValue(idx, out RgbaImage? hit) ? hit
            : decoded[idx] = Decode(scene, idx, Spend);

        void Add(string path, Func<RgbaImage?> build, PoeDdsFormat format)
        {
            if (!donePaths.Add(path))
            {
                return;
            }

            RgbaImage? image = build();
            if (image is null)
            {
                missing.Add(path);
                return;
            }

            files.Add(new(path, DdsTextureConverter.ConvertFromRgba(image, format)));
        }

        foreach (PoeMaterialTextureBinding b in bindings)
        {
            // The converter writes one .mat per path (first material wins); only that material's textures are named.
            if (!doneMats.Add(b.MaterialPath))
            {
                continue;
            }

            bool alpha = b.AlphaMode.Equals("MASK", StringComparison.OrdinalIgnoreCase)
                || b.AlphaMode.Equals("BLEND", StringComparison.OrdinalIgnoreCase);
            Add(b.AlbedoPath, () => Image(b.BaseColorImageIndex), alpha ? PoeDdsFormat.Rgba8 : PoeDdsFormat.Bc1);

            bool hasNormalInputs = b.NormalImageIndex.HasValue || b.MetallicRoughnessImageIndex.HasValue || b.OcclusionImageIndex.HasValue;
            bool isFlat = string.Equals(b.NormalPath, flatNormalPath, StringComparison.OrdinalIgnoreCase);
            if (isFlat && hasNormalInputs)
            {
                throw new InvalidDataException(
                    $"Material '{b.MaterialPath}' has normal/roughness/occlusion images but names the shared flat normal '{flatNormalPath}'.");
            }

            if (isFlat)
            {
                Add(b.NormalPath, () => RgbaImage.CreateFlatNormalGlossAo(64, 64), PoeDdsFormat.Rgba8);
            }
            else
            {
                Add(b.NormalPath, () => Pack(b, Image(b.NormalImageIndex), Image(b.MetallicRoughnessImageIndex), Image(b.OcclusionImageIndex), Spend), PoeDdsFormat.Rgba8);
            }

            if (b.MetallicRoughnessPath is { } mrPath)
            {
                Add(mrPath, () => Image(b.MetallicRoughnessImageIndex), PoeDdsFormat.Rgba8);
            }

            if (b.OcclusionPath is { } occPath)
            {
                Add(occPath, () => Image(b.OcclusionImageIndex), PoeDdsFormat.Bc4);
            }

            if (b.EmissivePath is { } emPath)
            {
                Add(emPath, () => Image(b.EmissiveImageIndex), PoeDdsFormat.Bc1);
            }
        }

        return new GlbTextureSet(files, missing);
    }

    private static RgbaImage? Pack(PoeMaterialTextureBinding b, RgbaImage? n, RgbaImage? mr, RgbaImage? ao, Action<long, string> spend)
    {
        if (n is null && mr is null && ao is null)
        {
            return null;
        }

        // PackNormalRoughnessAo resizes every map to max width x max height.
        long w = Math.Max(n?.Width ?? 0, Math.Max(mr?.Width ?? 0, ao?.Width ?? 0));
        long h = Math.Max(n?.Height ?? 0, Math.Max(mr?.Height ?? 0, ao?.Height ?? 0));
        spend(w * h, $"Packing the normal of material '{b.MaterialPath}' ({w}x{h})");

        // Non-finite or absurd glTF factors would give CPU-dependent bytes; keep them in a sane range.
        return RgbaImage.PackNormalRoughnessAo(n, mr, ao,
            Finite(b.RoughnessFactor, 0f, 1f, 1f), Finite(b.NormalScale, 0f, 16f, 1f), Finite(b.OcclusionStrength, 0f, 1f, 1f));
    }

    private static float Finite(float value, float min, float max, float fallback) =>
        float.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;

    private static RgbaImage? Decode(GlbScene scene, int idx, Action<long, string> spend)
    {
        if ((uint)idx >= (uint)scene.Images.Count || scene.Images[idx].Data.Length == 0)
        {
            return null;
        }

        GlbImage img = scene.Images[idx];
        string mime = img.MimeType.ToLowerInvariant();
        byte[] data = img.Data;
        (string coder, bool magicOk) = mime switch
        {
            "image/png" => ("png", data.AsSpan().StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])),
            "image/jpeg" or "image/jpg" => ("jpeg", data.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF])),
            "image/webp" => ("webp", data.Length >= 12 && data.AsSpan(0, 4).SequenceEqual("RIFF"u8) && data.AsSpan(8, 4).SequenceEqual("WEBP"u8)),
            _ => throw new InvalidDataException($"GLB image #{idx} has an unsupported type '{img.MimeType}' (PNG, JPEG or WebP only)."),
        };
        if (!magicOk)
        {
            throw new InvalidDataException($"GLB image #{idx}: its bytes do not match the declared type '{img.MimeType}'.");
        }

        (int width, int height) = ReadImageSize(data, coder)
            ?? throw new InvalidDataException($"GLB image #{idx} ({img.MimeType}) could not be decoded: no readable size in its header.");
        if (width > MaxImageDimension || height > MaxImageDimension)
        {
            throw new InvalidDataException(
                $"GLB image #{idx} is {width}x{height}, too large (max {MaxImageDimension}x{MaxImageDimension}).");
        }

        spend((long)width * height, $"GLB image #{idx} ({width}x{height})");
        RgbaImage image;
        try
        {
            // PNG decodes in process; JPEG/WebP go to ImageMagick with the coder pinned, never sniffed.
            image = coder == "png"
                ? PureImageCodec.Decode(data, ".png")
                : RgbaImage.DecodeBytesWithCoder(data, coder);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new InvalidDataException($"GLB image #{idx} ({img.MimeType}) could not be decoded: {ex.Message}", ex);
        }

        if (image.Width != width || image.Height != height)
        {
            throw new InvalidDataException(
                $"GLB image #{idx} decoded to {image.Width}x{image.Height}, but its header says {width}x{height}.");
        }

        return image;
    }

    /// <summary>Width and height from a PNG (IHDR), JPEG (SOFn) or WebP (VP8/VP8L/VP8X) header, without decoding.</summary>
    internal static (int Width, int Height)? ReadImageSize(ReadOnlySpan<byte> d, string coder)
    {
        switch (coder)
        {
            case "png":
                return d.Length >= 24 && d.Slice(12, 4).SequenceEqual("IHDR"u8)
                    ? Positive(BinaryPrimitives.ReadInt32BigEndian(d.Slice(16, 4)), BinaryPrimitives.ReadInt32BigEndian(d.Slice(20, 4)))
                    : null;
            case "jpeg":
                for (int p = 2; p + 4 <= d.Length;)
                {
                    if (d[p] != 0xFF)
                    {
                        return null;
                    }

                    byte m = d[p + 1];
                    if (m == 0xFF)
                    {
                        p++; // fill byte
                        continue;
                    }

                    if (m is 0x01 or (>= 0xD0 and <= 0xD7))
                    {
                        p += 2;
                        continue;
                    }

                    int len = BinaryPrimitives.ReadUInt16BigEndian(d.Slice(p + 2, 2));
                    if (m is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
                    {
                        return p + 9 <= d.Length
                            ? Positive(BinaryPrimitives.ReadUInt16BigEndian(d.Slice(p + 7, 2)), BinaryPrimitives.ReadUInt16BigEndian(d.Slice(p + 5, 2)))
                            : null;
                    }

                    if (m is 0xD9 or 0xDA || len < 2)
                    {
                        return null;
                    }

                    p += 2 + len;
                }

                return null;
            case "webp":
                if (d.Length < 30)
                {
                    return null;
                }

                ReadOnlySpan<byte> fourcc = d.Slice(12, 4);
                if (fourcc.SequenceEqual("VP8 "u8))
                {
                    return d[23] == 0x9D && d[24] == 0x01 && d[25] == 0x2A
                        ? Positive(BinaryPrimitives.ReadUInt16LittleEndian(d.Slice(26, 2)) & 0x3FFF, BinaryPrimitives.ReadUInt16LittleEndian(d.Slice(28, 2)) & 0x3FFF)
                        : null;
                }

                if (fourcc.SequenceEqual("VP8L"u8))
                {
                    uint bits = BinaryPrimitives.ReadUInt32LittleEndian(d.Slice(21, 4));
                    return d[20] == 0x2F ? ((int)(bits & 0x3FFF) + 1, (int)((bits >> 14) & 0x3FFF) + 1) : null;
                }

                if (fourcc.SequenceEqual("VP8X"u8))
                {
                    return (1 + (d[24] | d[25] << 8 | d[26] << 16), 1 + (d[27] | d[28] << 8 | d[29] << 16));
                }

                return null;
            default:
                return null;
        }
    }

    private static (int, int)? Positive(int w, int h) => w > 0 && h > 0 ? (w, h) : null;

    /// <summary>File extension the image decoder expects for a GLB image MIME type (<paramref name="fallback"/> when unknown).</summary>
    public static string GlbImageExtension(string mimeType, string fallback) => mimeType.ToLowerInvariant() switch
    {
        "image/png" => ".png",
        "image/jpeg" or "image/jpg" => ".jpeg",
        "image/webp" => ".webp",
        _ => fallback,
    };
}
