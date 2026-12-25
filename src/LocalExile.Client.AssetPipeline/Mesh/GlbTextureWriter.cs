using System.Buffers.Binary;
using LocalExile.Client.AssetPipeline.Dds;

namespace LocalExile.Client.AssetPipeline.Mesh;

/// <summary>Result of <see cref="GlbTextureWriter.BuildMaterialTextures"/>.</summary>
/// <param name="Files">Virtual path of each <c>.dds</c> to write, with its converted data (write the <c>.dds.header</c> too).</param>
/// <param name="Missing">Virtual paths a <c>.mat</c> names but the GLB has no usable embedded image for (nothing built).</param>
/// <param name="Warnings">Skipped or partial images (for example JPEG/WebP or missing pack channels) and unapplied material mappings or factors (<c>TEXCOORD_1+</c>, <c>KHR_texture_transform</c>, non-default <c>baseColorFactor</c>).</param>
public sealed record GlbTextureSet(IReadOnlyList<KeyValuePair<string, DdsOutput>> Files, IReadOnlyList<string> Missing, IReadOnlyList<string> Warnings);

/// <summary>
/// Builds, in memory, the textures that the <c>.mat</c> files of a <see cref="GlbToFmtConverter"/> /
/// <see cref="GlbToSmdConverter"/> bundle name, from the GLB's embedded images: albedo (BC1, or RGBA8 for MASK/BLEND
/// materials), the packed <c>NormalGlossAO_TEX</c> (normal + roughness + occlusion via
/// <see cref="RgbaImage.PackNormalRoughnessAo"/>, or the shared flat normal), metallic-roughness (RGBA8), occlusion (BC4)
/// and emissive (BC1). A binding with <see cref="PoeMaterialTextureBinding.UseBc7"/> gets BC7 where this list says RGBA8.
/// Formats match the ones the <c>.mat</c> declares.
/// Nothing is written to disk, so a caller can convert everything before writing anything.
/// The GLB parser supplies PNG images from BIN buffer views, not file or data URIs. Decoding runs in process
/// after checking the PNG header. See <see cref="GlbTextureSet.Warnings"/> for skipped images, including
/// partial packs that use default channels, and for materials whose texture mapping (another UV set,
/// <c>KHR_texture_transform</c>) or <c>baseColorFactor</c> is not applied. Only unwritten paths appear in <see cref="GlbTextureSet.Missing"/>.
/// </summary>
public static class GlbTextureWriter
{
    /// <summary>Largest width or height accepted for an embedded image.</summary>
    public static readonly int MaxImageDimension = 8192;

    /// <summary>Default budget for <see cref="BuildMaterialTextures"/>: the pixels of every decoded image, resized and
    /// packed map and converted texture of one call together (about 4 bytes of memory each; a converted texture is
    /// charged for its mip chain, compression scratch space and encoded output).</summary>
    public static readonly long DefaultMaxTotalPixels = 5L * 8192 * 8192;

    /// <param name="scene">The parsed GLB the bundle was converted from.</param>
    /// <param name="bindings">The bundle's <c>MaterialBindings</c>.</param>
    /// <param name="flatNormalPath">The bundle's <c>FlatNormalTexturePath</c>; built only when a material uses it.</param>
    /// <param name="maxTotalPixels">Most pixels (decoded images, resized and packed maps, converted textures) one call may hold;
    /// 0 means <see cref="DefaultMaxTotalPixels"/>. While a PNG decodes, the decoder's buffers count too (its inflated rows,
    /// briefly twice while that buffer grows, and the output); afterwards the image counts one per pixel.</param>
    /// <exception cref="InvalidDataException">A PNG image is not a PNG, cannot be decoded, is larger than
    /// <see cref="MaxImageDimension"/>, or the call would exceed <paramref name="maxTotalPixels"/>.</exception>
    public static GlbTextureSet BuildMaterialTextures(
        GlbScene scene,
        IReadOnlyList<PoeMaterialTextureBinding> bindings,
        string flatNormalPath,
        long maxTotalPixels = 0) =>
        BuildMaterialTextures(scene, bindings, flatNormalPath, maxTotalPixels, maxTextureSize: 0);

    /// <summary>
    /// <see cref="BuildMaterialTextures(GlbScene, IReadOnlyList{PoeMaterialTextureBinding}, string, long)"/> with a limit
    /// on the size of the written textures.
    /// </summary>
    /// <param name="scene">The parsed GLB the bundle was converted from.</param>
    /// <param name="bindings">The bundle's <c>MaterialBindings</c>.</param>
    /// <param name="flatNormalPath">The bundle's <c>FlatNormalTexturePath</c>.</param>
    /// <param name="maxTotalPixels">Pixel budget; 0 means <see cref="DefaultMaxTotalPixels"/>.</param>
    /// <param name="maxTextureSize">Longest side of a written texture (at least 4), or 0 to keep the source size. A larger
    /// image is area-averaged down, keeping its aspect ratio; a side that was a multiple of 4 stays one, as block
    /// compression needs.</param>
    public static GlbTextureSet BuildMaterialTextures(
        GlbScene scene,
        IReadOnlyList<PoeMaterialTextureBinding> bindings,
        string flatNormalPath,
        long maxTotalPixels,
        int maxTextureSize)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(bindings);
        ArgumentException.ThrowIfNullOrEmpty(flatNormalPath);
        flatNormalPath = VirtualPath(flatNormalPath);
        ArgumentOutOfRangeException.ThrowIfNegative(maxTotalPixels);
        ArgumentOutOfRangeException.ThrowIfNegative(maxTextureSize);
        if (maxTextureSize is > 0 and < 4)
        {
            throw new ArgumentOutOfRangeException(nameof(maxTextureSize), maxTextureSize, "Use 0 (no limit) or at least 4.");
        }

        if (maxTotalPixels == 0)
        {
            maxTotalPixels = DefaultMaxTotalPixels;
        }

        var files = new List<KeyValuePair<string, DdsOutput>>();
        var missing = new List<string>();
        var missingSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var warnings = new List<string>();
        var built = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var formats = new Dictionary<string, (PoeDdsFormat Format, bool Opacity)>(StringComparer.OrdinalIgnoreCase);
        var sources = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        var doneMats = new Dictionary<string, PoeMaterialTextureBinding>(StringComparer.OrdinalIgnoreCase);
        var decoded = new Dictionary<int, RgbaImage?>();
        var byData = new Dictionary<byte[], RgbaImage>();
        long pixels = 0;

        // The mesh keeps TEXCOORD_0 and the texture keeps the PNG's own colours; say when the GLB asked for more.
        var usedMaterials = scene.Primitives.Select(p => p.MaterialIndex).ToHashSet();
        for (int i = 0; i < scene.Materials.Count; i++)
        {
            GlbMaterial m = scene.Materials[i];
            if (!usedMaterials.Contains(i))
            {
                continue;
            }

            if (!m.EmissiveImageIndex.HasValue && m.EmissiveFactor != System.Numerics.Vector3.Zero)
            {
                warnings.Add($"GLB material #{i} has an emissiveFactor but no emissive map; it does not glow. Add an emissive image.");
            }

            if (!(m.BaseColorImageIndex.HasValue || m.HasPbrMaps))
            {
                continue;
            }

            if (m.HasUnsupportedTextureMapping)
            {
                warnings.Add($"GLB material #{i} samples a texture through TEXCOORD_1+ or KHR_texture_transform; the converted mesh keeps only TEXCOORD_0, so its textures may be misplaced. Bake the mapping into TEXCOORD_0.");
            }

            if (m.BaseColorImageIndex.HasValue && m.BaseColorFactor is { } factor && factor != System.Numerics.Vector4.One)
            {
                warnings.Add($"GLB material #{i} has a baseColorFactor other than 1; it is not applied to the albedo texture or its alpha cutoff. Bake it into the image.");
            }
        }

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
            : decoded[idx] = Decode(scene, idx, Spend, warnings, byData);

        void Add(string path, object? source, Func<RgbaImage?> build, PoeDdsFormat format, bool weightByAlpha = false, Func<bool>? hasInput = null)
        {
            path = VirtualPath(path);
            if (!formats.TryAdd(path, (format, weightByAlpha)) && formats[path] != (format, weightByAlpha))
            {
                throw new InvalidDataException($"Conflicting texture formats for '{path}'.");
            }

            if (built.Contains(path) && source is not null && !sources[path].Equals(source) && (hasInput?.Invoke() ?? build() is not null))
            {
                throw new InvalidDataException($"Conflicting texture sources for '{path}'.");
            }

            if (built.Contains(path))
            {
                return;
            }

            // A path missing for one material is still built when a later material has an image for it.
            RgbaImage? image = build();
            if (image is null)
            {
                if (missingSet.Add(path))
                {
                    missing.Add(path);
                }

                return;
            }

            (int limitW, int limitH) = LimitSize(image.Width, image.Height, maxTextureSize);
            if (limitW != image.Width || limitH != image.Height)
            {
                Spend((long)limitW * limitH, $"Downscaling '{path}' ({image.Width}x{image.Height})");
                // Same rule as the mips: alpha weighs the colours only where it is opacity.
                image = image.ResizeArea(limitW, limitH, weightByAlpha);
            }

            // Count thin chains and partial blocks too. RGBA writes the mip itself; BC encodes a block buffer.
            long cost = 2048; // DDS headers and the embedded <=20px RGBA tail.
            int w = image.Width, h = image.Height;
            while (true)
            {
                int encoded = DdsTextureConverter.EncodedBytes(w, h, format);
                cost += (long)w * h + (format == PoeDdsFormat.Rgba8 ? encoded / 4 : encoded / 2);
                if (w == 1 && h == 1) break;
                w = Math.Max(1, w >> 1);
                h = Math.Max(1, h >> 1);
            }

            Spend(cost, $"Converting '{path}' ({image.Width}x{image.Height})");
            // Only MASK/BLEND albedo uses alpha as opacity. Packed normals store roughness there.
            files.Add(new(path, DdsTextureConverter.ConvertFromRgba(image, format, generateMipmaps: true, weightByAlpha, bc7Mode5: !weightByAlpha)));
            sources.Add(path, source!);
            built.Add(path);
        }

        foreach (PoeMaterialTextureBinding b in bindings)
        {
            ArgumentNullException.ThrowIfNull(b, nameof(bindings));
            ArgumentException.ThrowIfNullOrEmpty(b.MaterialPath, nameof(bindings));
            ArgumentException.ThrowIfNullOrEmpty(b.AlbedoPath, nameof(bindings));
            ArgumentException.ThrowIfNullOrEmpty(b.NormalPath, nameof(bindings));
            PoeDdsFormat rgba = b.UseBc7 ? PoeDdsFormat.Bc7 : PoeDdsFormat.Rgba8;
            string mat = VirtualPath(b.MaterialPath);
            if (!doneMats.TryAdd(mat, b))
            {
                if (!SameBinding(doneMats[mat], b))
                {
                    throw new InvalidDataException($"Conflicting material bindings for '{mat}'.");
                }

                continue;
            }

            bool alpha = string.Equals(b.AlphaMode, "MASK", StringComparison.OrdinalIgnoreCase)
                || string.Equals(b.AlphaMode, "BLEND", StringComparison.OrdinalIgnoreCase);
            Add(b.AlbedoPath, b.BaseColorImageIndex, () => Image(b.BaseColorImageIndex), alpha ? rgba : PoeDdsFormat.Bc1, alpha);

            bool hasNormalInputs = b.NormalImageIndex.HasValue || b.MetallicRoughnessImageIndex.HasValue || b.OcclusionImageIndex.HasValue;
            bool isFlat = string.Equals(VirtualPath(b.NormalPath), flatNormalPath, StringComparison.OrdinalIgnoreCase);
            if (isFlat && hasNormalInputs)
            {
                throw new InvalidDataException(
                    $"Material '{b.MaterialPath}' has normal/roughness/occlusion images but names the shared flat normal '{flatNormalPath}'.");
            }

            if (isFlat)
            {
                Add(b.NormalPath, "flat", () => RgbaImage.CreateFlatNormalGlossAo(64, 64), rgba, hasInput: () => true);
            }
            else
            {
                Add(
                    b.NormalPath,
                    (b.NormalImageIndex, b.MetallicRoughnessImageIndex, b.OcclusionImageIndex,
                        b.NormalScale, b.RoughnessFactor, b.OcclusionStrength),
                    () => Pack(b, Image(b.NormalImageIndex), Image(b.MetallicRoughnessImageIndex), Image(b.OcclusionImageIndex), Spend),
                    rgba,
                    hasInput: () => Image(b.NormalImageIndex) is not null || Image(b.MetallicRoughnessImageIndex) is not null || Image(b.OcclusionImageIndex) is not null);
            }

            if (b.MetallicRoughnessPath is { } mrPath)
            {
                Add(mrPath, b.MetallicRoughnessImageIndex, () => Image(b.MetallicRoughnessImageIndex), rgba);
            }

            if (b.OcclusionPath is { } occPath)
            {
                Add(occPath, b.OcclusionImageIndex, () => Image(b.OcclusionImageIndex), PoeDdsFormat.Bc4);
            }

            if (b.EmissivePath is { } emPath && string.Equals(b.AlphaMode, "BLEND", StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add($"The emissive map '{emPath}' is not used: a BLEND material gets no glow. Use OPAQUE or MASK for the glowing part.");
            }
            else if (b.EmissivePath is not null)
            {
                Add(b.EmissivePath, b.EmissiveImageIndex, () => Image(b.EmissiveImageIndex), PoeDdsFormat.Bc1);
            }
        }

        // Filtered once here (a per-path RemoveAll would be quadratic in the number of materials).
        missing.RemoveAll(built.Contains);
        return new GlbTextureSet(files, missing, warnings);
    }

    internal static string VirtualPath(string path)
    {
        if (path.Any(char.IsControl) || path != path.Trim())
        {
            throw new InvalidDataException("Invalid whitespace or control characters in GLB output path.");
        }

        string normalized = Text.TextAssetPatcher.ValidateAndNormalizeSafeVirtualPath(path);
        foreach (string segment in normalized.Split('/'))
        {
            ValidatePortableSegment(segment, $"GLB output path '{path}'");
        }

        return normalized;
    }

    private static bool SameOptionalPath(string? a, string? b) =>
        a is null && b is null
        || (a is not null && b is not null && string.Equals(VirtualPath(a), VirtualPath(b), StringComparison.OrdinalIgnoreCase));

    private static bool SameBinding(PoeMaterialTextureBinding a, PoeMaterialTextureBinding b) =>
        SameOptionalPath(a.MaterialPath, b.MaterialPath)
        && SameOptionalPath(a.AlbedoPath, b.AlbedoPath)
        && SameOptionalPath(a.NormalPath, b.NormalPath)
        && SameOptionalPath(a.MetallicRoughnessPath, b.MetallicRoughnessPath)
        && SameOptionalPath(a.OcclusionPath, b.OcclusionPath)
        && SameOptionalPath(a.EmissivePath, b.EmissivePath)
        && string.Equals(a.AlphaMode, b.AlphaMode, StringComparison.OrdinalIgnoreCase)
        && a.UseBc7 == b.UseBc7
        && a.BaseColorImageIndex == b.BaseColorImageIndex
        && a.NormalImageIndex == b.NormalImageIndex
        && a.MetallicRoughnessImageIndex == b.MetallicRoughnessImageIndex
        && a.OcclusionImageIndex == b.OcclusionImageIndex
        && a.EmissiveImageIndex == b.EmissiveImageIndex
        && EqualityComparer<float>.Default.Equals(a.AlphaCutoff, b.AlphaCutoff)
        && EqualityComparer<float>.Default.Equals(a.NormalScale, b.NormalScale)
        && EqualityComparer<float>.Default.Equals(a.MetallicFactor, b.MetallicFactor)
        && EqualityComparer<float>.Default.Equals(a.RoughnessFactor, b.RoughnessFactor)
        && EqualityComparer<float>.Default.Equals(a.OcclusionStrength, b.OcclusionStrength)
        && EqualityComparer<float>.Default.Equals(a.EmissiveFactor.X, b.EmissiveFactor.X)
        && EqualityComparer<float>.Default.Equals(a.EmissiveFactor.Y, b.EmissiveFactor.Y)
        && EqualityComparer<float>.Default.Equals(a.EmissiveFactor.Z, b.EmissiveFactor.Z);

    internal static void ValidatePortableSegment(string segment, string label)
    {
        // Also what Windows strips or reserves, so one command line gives the same tree on every platform.
        if (string.IsNullOrWhiteSpace(segment) || segment != segment.Trim() || segment.EndsWith('.') ||
            segment.Any(c => char.IsControl(c) || c is '/' or '\\' or ':' or '"' or '*' or '?' or '<' or '>' or '|') ||
            System.Text.RegularExpressions.Regex.IsMatch(segment, @"\A(con|prn|aux|nul|com[1-9]|lpt[1-9]) *(\.|\z)", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant))
        {
            throw new InvalidDataException($"{label} must use file names without path separators, wildcards, trailing dots/spaces or Windows device names.");
        }
    }

    private static RgbaImage? Pack(PoeMaterialTextureBinding b, RgbaImage? n, RgbaImage? mr, RgbaImage? ao, Action<long, string> spend)
    {
        if (n is null && mr is null && ao is null)
        {
            return null;
        }

        // PackNormalRoughnessAo resizes every smaller map to max width x max height, then builds the packed map.
        long w = Math.Max(n?.Width ?? 0, Math.Max(mr?.Width ?? 0, ao?.Width ?? 0));
        long h = Math.Max(n?.Height ?? 0, Math.Max(mr?.Height ?? 0, ao?.Height ?? 0));
        // Maps of very different shapes (8192x1 with 1x8192) would blow a few bytes up to the max width x max height.
        long largest = new[] { n, mr, ao }.Max(m => m is null ? 0L : (long)m.Width * m.Height);
        if (w * h > 2 * largest)
        {
            throw new InvalidDataException(
                $"Packing the normal of material '{b.MaterialPath}': its normal, metallic-roughness and occlusion images differ too much in shape ({w}x{h} would be needed); give them the same aspect ratio.");
        }

        long resized = new[] { n, mr, ao }.Count(m => m is not null && (m.Width != w || m.Height != h));
        spend((resized + 1) * w * h, $"Packing the normal of material '{b.MaterialPath}' ({w}x{h})");

        // Non-finite or absurd glTF factors would give CPU-dependent bytes; keep them in a sane range.
        return RgbaImage.PackNormalRoughnessAo(n, mr, ao,
            Finite(b.RoughnessFactor, 0f, 1f, 1f), Finite(b.NormalScale, 0f, 16f, 1f), Finite(b.OcclusionStrength, 0f, 1f, 1f));
    }

    private static (int Width, int Height) LimitSize(int width, int height, int max)
    {
        int longest = Math.Max(width, height);
        if (max == 0 || longest <= max)
        {
            return (width, height);
        }

        int Side(int side)
        {
            int scaled = (int)Math.Max(1, (((long)side * max) + (longest / 2)) / longest);
            return side % 4 == 0 ? Math.Max(4, scaled / 4 * 4) : scaled;
        }

        return (Side(width), Side(height));
    }

    private static float Finite(float value, float min, float max, float fallback) =>
        float.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;

    private static RgbaImage? Decode(GlbScene scene, int idx, Action<long, string> spend, List<string> warnings, Dictionary<byte[], RgbaImage> byData)
    {
        if ((uint)idx >= (uint)scene.Images.Count || scene.Images[idx] is not { Data.Length: > 0 })
        {
            warnings.Add($"GLB image #{idx} is unavailable; embed it as a PNG in a BIN bufferView, not a file or data URI.");
            return null;
        }

        GlbImage img = scene.Images[idx];
        byte[] data = img.Data;
        string mime = Printable(img.MimeType);
        if (!string.Equals(img.MimeType, "image/png", StringComparison.OrdinalIgnoreCase))
        {
            warnings.Add($"GLB image #{idx} is '{mime}'; --textures reads PNG only, so convert it to PNG to get its textures.");
            return null;
        }

        if (byData.TryGetValue(data, out RgbaImage? shared))
        {
            return shared;
        }

        if (!data.AsSpan().StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]))
        {
            throw new InvalidDataException($"GLB image #{idx}: its bytes do not match the declared type '{mime}'.");
        }

        (int width, int height, int bitDepth) = ReadPngSize(data)
            ?? throw new InvalidDataException($"GLB image #{idx} ({mime}) could not be decoded: no readable size in its header.");
        if (width > MaxImageDimension || height > MaxImageDimension)
        {
            throw new InvalidDataException(
                $"GLB image #{idx} is {width}x{height}, too large (max {MaxImageDimension}x{MaxImageDimension}).");
        }

        // Charge the decoder's peak before decoding: its inflate buffer (up to twice the limit while it grows), then that
        // buffer and the RGBA output together. Afterwards only the image itself (4 bytes per pixel) stays charged.
        // A garbled colour type / bit depth must get the decoder's message, not a budget error.
        if (!PureImageCodec.PngDepthAllowed(data[25], bitDepth))
        {
            throw new InvalidDataException(
                $"GLB image #{idx} ({mime}) could not be decoded: Unsupported PNG bit depth {bitDepth} for color type {data[25]}.");
        }

        int channels = data[25] switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, _ => 4 };
        long inflateLimit = PureImageCodec.PngInflateLimit(width, height, channels, bitDepth);
        long imagePixels = (long)width * height;
        // The IDAT MemoryStream can briefly hold both its old and doubled buffers during growth.
        long compressedPeak = Math.Max(256, 3L * data.Length);
        long rowBytes = ((long)width * channels * bitDepth + 7) / 8;
        long peakPixels = (compressedPeak + Math.Max(2 * inflateLimit, inflateLimit + 4 * imagePixels + 2 * rowBytes) + 3) / 4;
        spend(peakPixels, $"GLB image #{idx} ({width}x{height})");
        try
        {
            // The decoder refuses a PNG whose IHDR is not the first and only chunk of its kind, so the size checked above
            // is the size decoded.
            RgbaImage image = PureImageCodec.Decode(data, ".png");
            spend(imagePixels - peakPixels, $"GLB image #{idx} ({width}x{height})");
            return byData[data] = image;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new InvalidDataException($"GLB image #{idx} ({mime}) could not be decoded: {ex.Message}", ex);
        }
    }

    /// <summary>Width, height and bit depth from a PNG's IHDR (the first chunk), without decoding.</summary>
    /// <remarks>Needs the whole IHDR chunk with its CRC (33 bytes), the same minimum the decoder enforces.</remarks>
    internal static (int Width, int Height, int BitDepth)? ReadPngSize(ReadOnlySpan<byte> d) =>
        d.Length >= 33 && d.Slice(12, 4).SequenceEqual("IHDR"u8)
            ? Positive(BinaryPrimitives.ReadInt32BigEndian(d.Slice(16, 4)), BinaryPrimitives.ReadInt32BigEndian(d.Slice(20, 4)), d[24])
            : null;

    private static (int, int, int)? Positive(int w, int h, int depth) => w > 0 && h > 0 ? (w, h, depth) : null;

    // The MIME type comes from the GLB; keep control characters out of console lines.
    private static string Printable(string? s) =>
        new((s ?? "").Take(64).Select(c => char.IsAsciiLetterOrDigit(c) || "/+.-".Contains(c) ? c : '?').ToArray());
}
