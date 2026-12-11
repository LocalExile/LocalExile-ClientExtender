using LocalExile.Client.AssetPipeline.Dds;

namespace LocalExile.Client.AssetPipeline.Mesh;

/// <summary>Result of <see cref="GlbTextureWriter.BuildMaterialTextures"/>.</summary>
/// <param name="Files">Virtual path of each <c>.dds</c> to write, with its converted data (write the <c>.dds.header</c> too).</param>
/// <param name="Missing">Virtual paths a <c>.mat</c> names but the GLB has no embedded image for (nothing built).</param>
public sealed record GlbTextureSet(IReadOnlyList<KeyValuePair<string, DdsOutput>> Files, IReadOnlyList<string> Missing);

/// <summary>
/// Builds, in memory, the textures that the <c>.mat</c> files of a <see cref="GlbToFmtConverter"/> /
/// <see cref="GlbToSmdConverter"/> bundle name, from the GLB's embedded images: albedo (BC1, or RGBA8 for <c>_rgba</c>
/// alpha materials), the packed <c>NormalGlossAO_TEX</c> (normal + roughness + occlusion via
/// <see cref="RgbaImage.PackNormalRoughnessAo"/>, or the shared flat normal), metallic-roughness (RGBA8), occlusion (BC4)
/// and emissive (BC1). Formats match the ones the <c>.mat</c> declares (<see cref="PoePbrMaterialSpec"/> defaults).
/// Nothing is written to disk, so a caller can convert everything before writing anything.
/// </summary>
public static class GlbTextureWriter
{
    /// <summary>Largest width or height accepted for an embedded image.</summary>
    public const int MaxImageDimension = 8192;

    /// <param name="scene">The parsed GLB the bundle was converted from.</param>
    /// <param name="bindings">The bundle's <c>MaterialBindings</c>.</param>
    /// <param name="flatNormalPath">The bundle's <c>FlatNormalTexturePath</c>; built only when a material uses it.</param>
    /// <exception cref="InvalidDataException">An image cannot be decoded, is larger than
    /// <see cref="MaxImageDimension"/>, or the textures of one material cannot be packed together.</exception>
    public static GlbTextureSet BuildMaterialTextures(
        GlbScene scene,
        IReadOnlyList<PoeMaterialTextureBinding> bindings,
        string flatNormalPath)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(bindings);
        ArgumentException.ThrowIfNullOrEmpty(flatNormalPath);

        var files = new List<KeyValuePair<string, DdsOutput>>();
        var missing = new List<string>();
        var donePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var doneMats = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var decoded = new Dictionary<int, RgbaImage?>();

        RgbaImage? Image(int? index) =>
            index is not int idx ? null
            : decoded.TryGetValue(idx, out RgbaImage? hit) ? hit
            : decoded[idx] = Decode(scene, idx);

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

            bool alpha = b.AlbedoPath.EndsWith("_rgba.dds", StringComparison.OrdinalIgnoreCase);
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
                Add(b.NormalPath, () => Pack(b, Image(b.NormalImageIndex), Image(b.MetallicRoughnessImageIndex), Image(b.OcclusionImageIndex)), PoeDdsFormat.Rgba8);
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

    private static RgbaImage? Pack(PoeMaterialTextureBinding b, RgbaImage? n, RgbaImage? mr, RgbaImage? ao)
    {
        if (n is null && mr is null && ao is null)
        {
            return null;
        }

        // PackNormalRoughnessAo resizes every map to max width x max height; refuse maps that would blow that up.
        int w = Math.Max(n?.Width ?? 0, Math.Max(mr?.Width ?? 0, ao?.Width ?? 0));
        int h = Math.Max(n?.Height ?? 0, Math.Max(mr?.Height ?? 0, ao?.Height ?? 0));
        if ((long)w * h > (long)MaxImageDimension * MaxImageDimension / 4 && !SameSize(n, mr, ao))
        {
            throw new InvalidDataException(
                $"Material '{b.MaterialPath}': normal/roughness/occlusion images have different sizes and would pack to {w}x{h}; resize them to one size.");
        }

        return RgbaImage.PackNormalRoughnessAo(n, mr, ao, b.RoughnessFactor, b.NormalScale, b.OcclusionStrength);
    }

    private static bool SameSize(params RgbaImage?[] images)
    {
        RgbaImage? first = images.FirstOrDefault(i => i is not null);
        return images.All(i => i is null || (i.Width == first!.Width && i.Height == first.Height));
    }

    private static RgbaImage? Decode(GlbScene scene, int idx)
    {
        if ((uint)idx >= (uint)scene.Images.Count || scene.Images[idx].Data.Length == 0)
        {
            return null;
        }

        GlbImage img = scene.Images[idx];
        RgbaImage image;
        try
        {
            image = RgbaImage.DecodeBytes(img.Data, GlbImageExtension(img.MimeType, ".png"));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new InvalidDataException($"GLB image #{idx} ({img.MimeType}) could not be decoded: {ex.Message}", ex);
        }

        if (image.Width > MaxImageDimension || image.Height > MaxImageDimension)
        {
            throw new InvalidDataException(
                $"GLB image #{idx} is {image.Width}x{image.Height}, too large (max {MaxImageDimension}x{MaxImageDimension}).");
        }

        return image;
    }

    /// <summary>File extension the image decoder expects for a GLB image MIME type (<paramref name="fallback"/> when unknown).</summary>
    public static string GlbImageExtension(string mimeType, string fallback) => mimeType.ToLowerInvariant() switch
    {
        "image/png" => ".png",
        "image/jpeg" or "image/jpg" => ".jpeg",
        "image/webp" => ".webp",
        _ => fallback,
    };
}
