using LocalExile.Client.AssetPipeline.Dds;

namespace LocalExile.Client.AssetPipeline.Mesh;

/// <summary>Result of <see cref="GlbTextureWriter.WriteMaterialTextures"/>.</summary>
/// <param name="Written">Virtual paths of the <c>.dds</c> files written (each with its <c>.dds.header</c>).</param>
/// <param name="Missing">Virtual paths a <c>.mat</c> names but the GLB has no embedded image for (not written).</param>
public sealed record GlbTextureWriteResult(IReadOnlyList<string> Written, IReadOnlyList<string> Missing);

/// <summary>
/// Writes the textures that the <c>.mat</c> files of a <see cref="GlbToFmtConverter"/> / <see cref="GlbToSmdConverter"/>
/// bundle name, from the GLB's embedded images: albedo (BC1, or RGBA8 for <c>_rgba</c> alpha materials), the packed
/// <c>NormalGlossAO_TEX</c> (normal + roughness + occlusion via <see cref="RgbaImage.PackNormalRoughnessAo"/>, or the
/// shared flat normal), metallic-roughness (RGBA8), occlusion (BC4) and emissive (BC1). Formats match the ones the
/// <c>.mat</c> declares (<see cref="PoePbrMaterialSpec"/> defaults).
/// </summary>
public static class GlbTextureWriter
{
    /// <param name="outDir">Output root; virtual paths are written below it.</param>
    /// <param name="scene">The parsed GLB the bundle was converted from.</param>
    /// <param name="bindings">The bundle's <c>MaterialBindings</c>.</param>
    /// <param name="flatNormalPath">The bundle's <c>FlatNormalTexturePath</c>; written only when a material uses it.</param>
    public static GlbTextureWriteResult WriteMaterialTextures(
        string outDir,
        GlbScene scene,
        IReadOnlyList<PoeMaterialTextureBinding> bindings,
        string flatNormalPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(outDir);
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(bindings);
        ArgumentException.ThrowIfNullOrEmpty(flatNormalPath);

        var written = new List<string>();
        var missing = new List<string>();
        var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Write(string path, Func<RgbaImage?> build, PoeDdsFormat format)
        {
            if (!done.Add(path))
            {
                return;
            }

            RgbaImage? image = build();
            if (image is null)
            {
                missing.Add(path);
                return;
            }

            DdsTextureConverter.WritePair(Resolve(outDir, path), DdsTextureConverter.ConvertFromRgba(image, format));
            written.Add(path);
        }

        foreach (PoeMaterialTextureBinding b in bindings)
        {
            bool alpha = b.AlbedoPath.EndsWith("_rgba.dds", StringComparison.OrdinalIgnoreCase);
            Write(b.AlbedoPath, () => Decode(scene, b.BaseColorImageIndex), alpha ? PoeDdsFormat.Rgba8 : PoeDdsFormat.Bc1);

            if (string.Equals(b.NormalPath, flatNormalPath, StringComparison.OrdinalIgnoreCase))
            {
                Write(b.NormalPath, () => RgbaImage.CreateFlatNormalGlossAo(64, 64), PoeDdsFormat.Rgba8);
            }
            else
            {
                Write(b.NormalPath, () =>
                {
                    RgbaImage? n = Decode(scene, b.NormalImageIndex);
                    RgbaImage? mr = Decode(scene, b.MetallicRoughnessImageIndex);
                    RgbaImage? ao = Decode(scene, b.OcclusionImageIndex);
                    return n is null && mr is null && ao is null
                        ? null
                        : RgbaImage.PackNormalRoughnessAo(n, mr, ao, b.RoughnessFactor, b.NormalScale, b.OcclusionStrength);
                }, PoeDdsFormat.Rgba8);
            }

            if (b.MetallicRoughnessPath is { } mrPath)
            {
                Write(mrPath, () => Decode(scene, b.MetallicRoughnessImageIndex), PoeDdsFormat.Rgba8);
            }

            if (b.OcclusionPath is { } occPath)
            {
                Write(occPath, () => Decode(scene, b.OcclusionImageIndex), PoeDdsFormat.Bc4);
            }

            if (b.EmissivePath is { } emPath)
            {
                Write(emPath, () => Decode(scene, b.EmissiveImageIndex), PoeDdsFormat.Bc1);
            }
        }

        return new GlbTextureWriteResult(written, missing);
    }

    private static RgbaImage? Decode(GlbScene scene, int? imageIndex)
    {
        if (imageIndex is not int idx || (uint)idx >= (uint)scene.Images.Count || scene.Images[idx].Data.Length == 0)
        {
            return null;
        }

        GlbImage img = scene.Images[idx];
        string ext = img.MimeType.ToLowerInvariant() switch
        {
            "image/jpeg" or "image/jpg" => ".jpeg",
            "image/webp" => ".webp",
            _ => ".png",
        };
        try
        {
            return RgbaImage.DecodeBytes(img.Data, ext);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new InvalidDataException($"GLB image #{idx} ({img.MimeType}) could not be decoded: {ex.Message}", ex);
        }
    }

    private static string Resolve(string rootDir, string virtualPath) =>
        Path.Combine(rootDir, virtualPath.Replace('/', Path.DirectorySeparatorChar));
}
