using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LocalExile.Client.AssetPipeline.Dds;

namespace LocalExile.Client.AssetPipeline.UI;

/// <summary>
/// One <c>nativeClient.spritePatches</c> entry serialized for a mod's <c>mod.json</c>:
/// <c>"&lt;name&gt;" "&lt;texture&gt;" &lt;x1&gt; &lt;y1&gt; &lt;x2&gt; &lt;y2&gt;</c>.
/// </summary>
/// <param name="Name">Sprite name referenced by <c>.ui</c> properties such as <c>background</c>, <c>source</c>, or <c>normal_image</c>.</param>
/// <param name="Texture">Virtual path of the <c>.dds</c> texture shipped in the mod payload.</param>
/// <param name="X1">Left pixel coordinate in <paramref name="Texture"/>.</param>
/// <param name="Y1">Top pixel coordinate in <paramref name="Texture"/>.</param>
/// <param name="X2">Right pixel coordinate (exclusive) in <paramref name="Texture"/>.</param>
/// <param name="Y2">Bottom pixel coordinate (exclusive) in <paramref name="Texture"/>.</param>
public sealed record UiSpritePatchEntry(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("texture")] string Texture,
    [property: JsonPropertyName("x1")] int X1,
    [property: JsonPropertyName("y1")] int Y1,
    [property: JsonPropertyName("x2")] int X2,
    [property: JsonPropertyName("y2")] int Y2);

/// <summary>Result of converting one UI image into a PoE 3.29 <c>.dds</c> + <c>.dds.header</c> pair and sprite entry.</summary>
/// <param name="Patch">Sprite-sheet entry covering the full image.</param>
/// <param name="Dds">Encoded DDS pair (already validated with <see cref="DdsTextureConverter.Validate"/>).</param>
/// <param name="VirtualTexturePath">Normalized virtual texture path used in <paramref name="Patch"/>.</param>
public sealed record UiSpriteBuildResult(
    UiSpritePatchEntry Patch,
    DdsOutput Dds,
    string VirtualTexturePath);

/// <summary>Result of building an eight-sprite 9-slice border atlas for PoE 3.29 UI <c>border = normal, ...;</c>.</summary>
/// <param name="Dds">Encoded DDS pair for the 3x3 atlas.</param>
/// <param name="VirtualTexturePath">Normalized virtual texture path used by all eight sprite entries.</param>
/// <param name="Patches">Eight sprite entries in border order (TopLeft, Top, TopRight, Left, Right, BottomLeft, Bottom, BottomRight).</param>
/// <param name="BorderSnippet">Ready-to-paste multipart <c>border = normal, ...;</c> `.ui` property fragment.</param>
public sealed record UiBorderBuildResult(
    DdsOutput Dds,
    string VirtualTexturePath,
    IReadOnlyList<UiSpritePatchEntry> Patches,
    string BorderSnippet);

/// <summary>
/// Pure-C# builder for Path of Exile 3.29 UI sprite textures and <c>nativeClient.spritePatches</c> entries.
/// Converts PNG/BMP/TGA/DDS input (through <see cref="RgbaImage.DecodeFile"/>) into the DX10 <c>.dds</c> +
/// <c>.dds.header</c> pair PoE streams, and emits JSON/`.ui` border snippets for mod manifests.
/// </summary>
/// <remarks>
/// UI textures require alpha. The default format is <see cref="PoeDdsFormat.Rgba8"/> (lossless DXGI 28 / PoE
/// header format 21) for crisp small UI art; pass <see cref="PoeDdsFormat.Bc3"/> (DXT5, DXGI 77) or
/// <see cref="PoeDdsFormat.Bc7"/> (DXGI 98) for compact or higher-quality compressed atlases. BC1/BC4/BC5 are
/// rejected because they cannot preserve UI alpha cleanly.
/// </remarks>
public static class UiSpriteBuilder
{
    /// <summary>Default UI sprite pixel format (lossless RGBA8 with alpha).</summary>
    public const PoeDdsFormat DefaultFormat = PoeDdsFormat.Rgba8;

    /// <summary>Nine-slice border slot suffixes in PoE <c>border</c> property order.</summary>
    public static readonly IReadOnlyList<string> BorderSlotNames =
    [
        "TopLeft", "Top", "TopRight", "Left", "Right", "BottomLeft", "Bottom", "BottomRight"
    ];

    private static readonly (int Col, int Row)[] BorderGridPositions =
    [
        (0, 0), (1, 0), (2, 0),
        (0, 1), (2, 1),
        (0, 2), (1, 2), (2, 2)
    ];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    /// <summary>Returns <see langword="true"/> for pixel formats that preserve UI alpha (RGBA8, BC3, BC7 and sRGB variants).</summary>
    public static bool IsSupportedUiFormat(PoeDdsFormat format) => format is
        PoeDdsFormat.Rgba8 or PoeDdsFormat.Rgba8Srgb or
        PoeDdsFormat.Bc3 or PoeDdsFormat.Bc3Srgb or
        PoeDdsFormat.Bc7 or PoeDdsFormat.Bc7Srgb;

    /// <summary>Throws <see cref="ArgumentException"/> unless <paramref name="format"/> is a supported UI alpha format.</summary>
    public static void ValidateUiFormat(PoeDdsFormat format)
    {
        if (!IsSupportedUiFormat(format))
        {
            throw new ArgumentException(
                $"DDS format '{format}' cannot be used for UI sprites; use Rgba8 (default), Bc3, or Bc7 (or their sRGB variants).",
                nameof(format));
        }
    }

    /// <summary>Normalizes a virtual texture path to forward slashes and rejects traversal or rooted paths.</summary>
    public static string NormalizeVirtualPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string normalized = path.Replace('\\', '/').Trim().TrimStart('/');
        if (normalized.Length == 0 ||
            normalized.Any(char.IsControl) ||
            normalized.Contains(':') ||
            normalized.Split('/').Any(segment => segment is "" or "." or ".."))
        {
            throw new ArgumentException($"Invalid virtual UI texture path '{path}'.", nameof(path));
        }

        return normalized;
    }

    /// <summary>Validates and normalizes a sprite name declared in <c>nativeClient.spritePatches</c>.</summary>
    public static string NormalizeSpriteName(string spriteName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(spriteName);
        string normalized = spriteName.Trim().Replace('\\', '/');
        if (normalized.IndexOfAny(['"', '\r', '\n']) >= 0)
        {
            throw new ArgumentException($"Sprite name '{spriteName}' cannot contain quotes or newlines.", nameof(spriteName));
        }

        return normalized;
    }

    /// <summary>Creates a validated <see cref="UiSpritePatchEntry"/> for a rectangle inside a virtual texture.</summary>
    public static UiSpritePatchEntry CreatePatchEntry(
        string spriteName,
        string virtualTexturePath,
        int x1,
        int y1,
        int x2,
        int y2)
    {
        string name = NormalizeSpriteName(spriteName);
        string texture = NormalizeVirtualPath(virtualTexturePath);
        if (x1 < 0 || y1 < 0 || x2 <= x1 || y2 <= y1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(x1),
                $"Invalid sprite rectangle ({x1}, {y1}, {x2}, {y2}) for '{name}': expected 0 <= x1 < x2 and 0 <= y1 < y2.");
        }

        return new UiSpritePatchEntry(name, texture, x1, y1, x2, y2);
    }

    /// <summary>
    /// Converts an in-memory <see cref="RgbaImage"/> to a PoE 3.29 <c>.dds</c> + <c>.dds.header</c> pair and a
    /// <c>nativeClient.spritePatches</c> entry covering the whole image.
    /// </summary>
    public static UiSpriteBuildResult BuildSprite(
        RgbaImage image,
        string virtualTexturePath,
        string spriteName,
        PoeDdsFormat format = DefaultFormat)
    {
        ArgumentNullException.ThrowIfNull(image);
        ValidateUiFormat(format);
        UiSpritePatchEntry patch = CreatePatchEntry(spriteName, virtualTexturePath, 0, 0, image.Width, image.Height);
        DdsOutput dds = DdsTextureConverter.ConvertFromRgba(image, format, generateMipmaps: true);
        DdsTextureConverter.Validate(dds.DdsBytes, dds.HeaderBytes);
        return new UiSpriteBuildResult(patch, dds, patch.Texture);
    }

    /// <summary>
    /// Decodes a PNG/BMP/TGA/DDS image file natively in pure C# (with the existing ImageMagick fallback for
    /// other formats) and builds its PoE 3.29 UI <c>.dds</c> + <c>.dds.header</c> pair and sprite entry.
    /// </summary>
    public static UiSpriteBuildResult BuildSpriteFile(
        string inputPath,
        string virtualTexturePath,
        string spriteName,
        PoeDdsFormat format = DefaultFormat)
    {
        ArgumentException.ThrowIfNullOrEmpty(inputPath);
        RgbaImage image = RgbaImage.DecodeFile(inputPath);
        return BuildSprite(image, virtualTexturePath, spriteName, format);
    }

    /// <summary>
    /// Creates eight 3x3-atlas sprite entries for a 9-slice border without decoding an image.
    /// The center cell is intentionally omitted because `border` takes only the eight edge/corner sprites.
    /// </summary>
    public static IReadOnlyList<UiSpritePatchEntry> CreateBorderPatchesFromAtlas(
        string spriteNamePrefix,
        string virtualTexturePath,
        int atlasWidth,
        int atlasHeight)
    {
        string prefix = NormalizeSpriteName(spriteNamePrefix);
        string texture = NormalizeVirtualPath(virtualTexturePath);
        if (atlasWidth < 3 || atlasHeight < 3)
        {
            throw new ArgumentOutOfRangeException(
                nameof(atlasWidth),
                $"Atlas dimensions ({atlasWidth}x{atlasHeight}) must be at least 3x3 for a 3x3 border grid.");
        }

        var patches = new List<UiSpritePatchEntry>(8);
        for (int i = 0; i < BorderGridPositions.Length; i++)
        {
            (int col, int row) = BorderGridPositions[i];
            int x1 = col * atlasWidth / 3;
            int x2 = (col + 1) * atlasWidth / 3;
            int y1 = row * atlasHeight / 3;
            int y2 = (row + 1) * atlasHeight / 3;
            patches.Add(CreatePatchEntry(prefix + BorderSlotNames[i], texture, x1, y1, x2, y2));
        }

        return patches;
    }

    /// <summary>Builds a 9-slice border atlas from a 3x3 grid image (center cell unused by the border).</summary>
    public static UiBorderBuildResult BuildBorderFromGridImage(
        RgbaImage gridImage,
        string virtualTexturePath,
        string spriteNamePrefix,
        PoeDdsFormat format = DefaultFormat)
    {
        ArgumentNullException.ThrowIfNull(gridImage);
        ValidateUiFormat(format);
        IReadOnlyList<UiSpritePatchEntry> patches =
            CreateBorderPatchesFromAtlas(spriteNamePrefix, virtualTexturePath, gridImage.Width, gridImage.Height);
        DdsOutput dds = DdsTextureConverter.ConvertFromRgba(gridImage, format, generateMipmaps: true);
        DdsTextureConverter.Validate(dds.DdsBytes, dds.HeaderBytes);
        return new UiBorderBuildResult(dds, patches[0].Texture, patches, FormatBorderSnippet(patches));
    }

    /// <summary>Decodes a 3x3 grid image file and builds the 9-slice border atlas and sprite entries.</summary>
    public static UiBorderBuildResult BuildBorderFromGridFile(
        string inputPath,
        string virtualTexturePath,
        string spriteNamePrefix,
        PoeDdsFormat format = DefaultFormat)
    {
        ArgumentException.ThrowIfNullOrEmpty(inputPath);
        RgbaImage image = RgbaImage.DecodeFile(inputPath);
        return BuildBorderFromGridImage(image, virtualTexturePath, spriteNamePrefix, format);
    }

    /// <summary>
    /// Composes eight separate UI images (in border order: TopLeft, Top, TopRight, Left, Right, BottomLeft,
    /// Bottom, BottomRight) into one transparent 3x3 atlas and builds the 9-slice result.
    /// </summary>
    public static UiBorderBuildResult BuildBorderFromImages(
        IReadOnlyList<RgbaImage> images,
        string virtualTexturePath,
        string spriteNamePrefix,
        PoeDdsFormat format = DefaultFormat)
    {
        ArgumentNullException.ThrowIfNull(images);
        if (images.Count != 8)
        {
            throw new ArgumentException($"Expected 8 border slot images (TopLeft, Top, TopRight, Left, Right, BottomLeft, Bottom, BottomRight), got {images.Count}.", nameof(images));
        }

        ValidateUiFormat(format);
        string prefix = NormalizeSpriteName(spriteNamePrefix);
        string texture = NormalizeVirtualPath(virtualTexturePath);

        int cellWidth = 0;
        int cellHeight = 0;
        foreach (RgbaImage image in images)
        {
            ArgumentNullException.ThrowIfNull(image);
            cellWidth = Math.Max(cellWidth, image.Width);
            cellHeight = Math.Max(cellHeight, image.Height);
        }

        int atlasWidth = checked(cellWidth * 3);
        int atlasHeight = checked(cellHeight * 3);
        byte[] pixels = new byte[checked(atlasWidth * atlasHeight * 4)];
        var patches = new List<UiSpritePatchEntry>(8);

        for (int i = 0; i < 8; i++)
        {
            RgbaImage image = images[i];
            (int col, int row) = BorderGridPositions[i];
            int cellX = col * cellWidth;
            int cellY = row * cellHeight;
            int rowBytes = image.Width * 4;
            for (int y = 0; y < image.Height; y++)
            {
                int src = y * rowBytes;
                int dst = ((cellY + y) * atlasWidth + cellX) * 4;
                Buffer.BlockCopy(image.Pixels, src, pixels, dst, rowBytes);
            }

            patches.Add(CreatePatchEntry(prefix + BorderSlotNames[i], texture, cellX, cellY, cellX + image.Width, cellY + image.Height));
        }

        var atlas = new RgbaImage(atlasWidth, atlasHeight, pixels);
        DdsOutput dds = DdsTextureConverter.ConvertFromRgba(atlas, format, generateMipmaps: true);
        DdsTextureConverter.Validate(dds.DdsBytes, dds.HeaderBytes);
        return new UiBorderBuildResult(dds, texture, patches, FormatBorderSnippet(patches));
    }

    /// <summary>Decodes eight separate border slot image files into one atlas and 9-slice result.</summary>
    public static UiBorderBuildResult BuildBorderFromFiles(
        IReadOnlyList<string> inputPaths,
        string virtualTexturePath,
        string spriteNamePrefix,
        PoeDdsFormat format = DefaultFormat)
    {
        ArgumentNullException.ThrowIfNull(inputPaths);
        if (inputPaths.Count != 8)
        {
            throw new ArgumentException($"Expected 8 border slot image paths, got {inputPaths.Count}.", nameof(inputPaths));
        }

        var images = new List<RgbaImage>(8);
        foreach (string inputPath in inputPaths)
        {
            ArgumentException.ThrowIfNullOrEmpty(inputPath);
            images.Add(RgbaImage.DecodeFile(inputPath));
        }

        return BuildBorderFromImages(images, virtualTexturePath, spriteNamePrefix, format);
    }

    /// <summary>
    /// Formats the eight border sprite names into a ready-to-paste multiline
    /// <c>border = normal, "TL", "T", "TR", "L", "R", "BL", "B", "BR";</c> `.ui` property snippet.
    /// </summary>
    public static string FormatBorderSnippet(IEnumerable<UiSpritePatchEntry> borderPatches)
    {
        ArgumentNullException.ThrowIfNull(borderPatches);
        List<UiSpritePatchEntry> entries = borderPatches.ToList();
        if (entries.Count != 8)
        {
            throw new ArgumentException($"Expected 8 border sprite entries, got {entries.Count}.", nameof(borderPatches));
        }

        foreach (UiSpritePatchEntry entry in entries)
        {
            ArgumentNullException.ThrowIfNull(entry);
            _ = NormalizeSpriteName(entry.Name);
        }

        var sb = new StringBuilder();
        sb.Append("border = normal,\n");
        sb.Append("    \"").Append(entries[0].Name).Append("\", \"").Append(entries[1].Name).Append("\", \"").Append(entries[2].Name).Append("\",\n");
        sb.Append("    \"").Append(entries[3].Name).Append("\", \"").Append(entries[4].Name).Append("\",\n");
        sb.Append("    \"").Append(entries[5].Name).Append("\", \"").Append(entries[6].Name).Append("\", \"").Append(entries[7].Name).Append("\";");
        return sb.ToString();
    }

    /// <summary>Serializes one <c>nativeClient.spritePatches</c> entry as indented JSON.</summary>
    public static string SerializePatchEntry(UiSpritePatchEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return JsonSerializer.Serialize(entry, JsonOptions);
    }

    /// <summary>Serializes multiple <c>nativeClient.spritePatches</c> entries as an indented JSON array.</summary>
    public static string SerializePatches(IEnumerable<UiSpritePatchEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        return JsonSerializer.Serialize(entries.ToList(), JsonOptions);
    }
}
