using System.Globalization;
using System.Text;
using System.Text.Json;
using LocalExile.Client.AssetPipeline.Dds;

namespace LocalExile.Client.AssetPipeline.Mesh;

public sealed record PoeGlbSource(
    PoeGlbMeshInput Mesh,
    AstSkeleton? Skeleton,
    IReadOnlyDictionary<string, byte[]> BaseColorPngByMaterial,
    int LodCount,
    int Lod,
    IReadOnlyList<string> Notices,
    IReadOnlySet<string>? AlphaMaskMaterials = null);

/// <summary>
/// Loads a stock or LECE-built PoE mesh (<c>.fmt</c>, <c>.smd</c>, or the <c>.sm</c> that names an <c>.smd</c>),
/// its optional <c>.ast</c> skeleton, and the colour texture of each material, for <see cref="PoeToGlbExporter"/>.
/// Virtual paths (<c>Art/...</c>) are resolved against <paramref name="root"/>, the folder that contains <c>Art</c>.
/// </summary>
public static class PoeGlbSourceLoader
{
    private static readonly string[] ColourParameterNames = ["base_color_texture", "AlbedoTransparency_TEX"];
    private static readonly JsonDocumentOptions MatJsonOptions = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    public static PoeGlbSource Load(
        string inputPath,
        string? astPath = null,
        string? smPath = null,
        string? root = null,
        int lod = 0,
        Func<ReadOnlyMemory<byte>, int, byte[]>? oodleDecompressor = null)
    {
        var notices = new List<string>();
        root ??= GuessRoot(inputPath);
        string ext = Path.GetExtension(inputPath).ToLowerInvariant();
        PoeGlbMeshInput mesh;
        int lodCount;

        if (ext == ".sm")
        {
            if (smPath is not null && !string.Equals(Path.GetFullPath(smPath), Path.GetFullPath(inputPath), StringComparison.OrdinalIgnoreCase))
            {
                notices.Add($"--sm '{smPath}' ignored: --in is already an .sm, so its own materials are used.");
            }

            smPath = inputPath;
            SmInfo sm = ReadSm(File.ReadAllBytes(inputPath));
            if (sm.SmdPath is null)
            {
                throw new InvalidDataException($"'{inputPath}' does not name a SkinnedMeshData .smd.");
            }

            inputPath = ResolveVirtual(root, sm.SmdPath, inputPath);
            ext = ".smd";
        }

        switch (ext)
        {
            case ".smd":
                {
                    PoeSmdMesh smd = PoeSmdWriter.Read(File.ReadAllBytes(inputPath), lod);
                    lodCount = smd.LodCount;
                    IReadOnlyList<string?> materials = [];
                    smPath ??= FindSiblingSm(inputPath, root, notices);
                    if (smPath is not null)
                    {
                        SmInfo smInfo = ReadSm(File.ReadAllBytes(smPath));
                        if (smInfo.SmdPath is not null && !string.Equals(VirtualFileName(smInfo.SmdPath), Path.GetFileName(inputPath), StringComparison.OrdinalIgnoreCase))
                        {
                            // Materials are assigned by shape index, so another mesh's .sm would texture the wrong shapes.
                            throw new InvalidDataException($"'{smPath}' belongs to '{smInfo.SmdPath}', not '{Path.GetFileName(inputPath)}'. Pass the .sm as --in to load its own .smd.");
                        }

                        materials = AssignMaterials(smInfo, smd.Shapes.Count, notices);
                    }
                    mesh = PoeGlbMeshInput.FromSmd(smd, materials);
                    break;
                }

            case ".fmt":
                {
                    PoeFmtMesh fmt = PoeFmtWriter.Read(File.ReadAllBytes(inputPath), lod);
                    lodCount = fmt.LodCount;
                    if (fmt.LightCount > 0)
                    {
                        notices.Add($"Source has {fmt.LightCount} light(s); lights are not exported.");
                    }

                    mesh = PoeGlbMeshInput.FromFmt(fmt);
                    break;
                }

            default:
                throw new ArgumentException($"Unsupported mesh extension '{ext}' (expected .fmt, .smd, or .sm).");
        }

        if (lodCount > 1)
        {
            notices.Add($"Source has {lodCount} LOD levels; exported LOD {lod} (choose another with --lod).");
        }

        AstSkeleton? skeleton = null;
        if (astPath is not null)
        {
            skeleton = PoeAstWriter.Read(File.ReadAllBytes(astPath), oodleDecompressor);
        }

        var pngs = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var alphaMask = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string matPath in mesh.Shapes.Select(s => s.MaterialPath).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            (byte[] Png, bool HasAlpha)? texture = TryLoadColourPng(root, matPath, inputPath, notices);
            if (texture is { } t)
            {
                pngs[matPath] = t.Png;
                if (t.HasAlpha)
                {
                    alphaMask.Add(matPath);
                }
            }
        }

        return new PoeGlbSource(mesh, skeleton, pngs, lodCount, lod, notices, alphaMask);
    }

    /// <summary>The folder containing the <c>Art</c> folder of <paramref name="path"/>, or its own folder.</summary>
    public static string GuessRoot(string path)
    {
        string full = Path.GetFullPath(path);
        DirectoryInfo? dir = new FileInfo(full).Directory;
        while (dir is not null)
        {
            if (string.Equals(dir.Name, "art", StringComparison.OrdinalIgnoreCase) && dir.Parent is not null)
            {
                return dir.Parent.FullName;
            }

            dir = dir.Parent;
        }

        return Path.GetDirectoryName(full) ?? ".";
    }

    // Stock .smd files sit next to the .sm that names them and lists their materials; without it the export has no textures.
    private static string? FindSiblingSm(string smdPath, string root, List<string> notices)
    {
        string smdFull = Path.GetFullPath(smdPath);
        string smdName = Path.GetFileName(smdFull);
        var owners = new List<string>();
        foreach (string f in Directory.EnumerateFiles(Path.GetDirectoryName(smdFull)!, "*.sm", new EnumerationOptions { MatchCasing = MatchCasing.CaseInsensitive, AttributesToSkip = 0 }).Order(StringComparer.OrdinalIgnoreCase))
        {
            if (!string.Equals(Path.GetExtension(f), ".sm", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string? named;
            try
            {
                named = ReadSm(File.ReadAllBytes(f)).SmdPath;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                // A broken .sm that is not this mesh's must not stop the export.
                notices.Add($"Skipped '{Path.GetFileName(f)}' while looking for the .smd's .sm: {ex.Message}");
                continue;
            }

            if (named is null || !string.Equals(VirtualFileName(named), smdName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Same file name is not enough when the virtual path resolves (generic names like rig.smd repeat across folders).
            string? resolved;
            try
            {
                resolved = Path.GetFullPath(ResolveVirtual(root, named, f));
            }
            catch (FileNotFoundException)
            {
                resolved = null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                notices.Add($"Skipped '{Path.GetFileName(f)}' while looking for the .smd's .sm: {ex.Message}");
                continue;
            }

            if (resolved is null || string.Equals(resolved, smdFull, StringComparison.OrdinalIgnoreCase))
            {
                owners.Add(f);
            }
        }

        if (owners.Count == 1)
        {
            notices.Add($"Using materials from '{Path.GetFileName(owners[0])}' next to the .smd (override with --sm).");
            return owners[0];
        }

        notices.Add(owners.Count == 0
            ? "No .sm given (--sm) and none next to the .smd names it: materials have no PoE path and no texture."
            : $"No .sm given (--sm) and {owners.Count} next to the .smd name it ({string.Join(", ", owners.Select(Path.GetFileName))}): pick one with --sm or pass it as --in; materials have no texture.");
        return null;
    }

    public sealed record SmInfo(string? SmdPath, IReadOnlyList<(string Path, int ShapeCount)> Materials);

    public static SmInfo ReadSm(byte[] data)
    {
        string? smd = null;
        var materials = new List<(string, int)>();
        string[] lines = DecodeText(data).Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].Trim();
            if (line.StartsWith("SkinnedMeshData", StringComparison.Ordinal))
            {
                smd = Unquote(line["SkinnedMeshData".Length..].Trim());
            }
            else if (line.StartsWith("Materials", StringComparison.Ordinal)
                && int.TryParse(line["Materials".Length..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int n))
            {
                for (int k = 0; k < n; k++)
                {
                    if (i + 1 >= lines.Length)
                    {
                        throw new InvalidDataException($"Truncated .sm Materials block: expected {n} material line(s), found {k}.");
                    }

                    string m = lines[++i].Trim();
                    int close = m.LastIndexOf('"');
                    if (!m.StartsWith('"') || close <= 0)
                    {
                        throw new InvalidDataException($"Malformed .sm material line: '{m}'.");
                    }

                    string countText = m[(close + 1)..].Trim();
                    int count;
                    if (countText.Length == 0)
                    {
                        count = 1;
                    }
                    else if (!int.TryParse(countText, NumberStyles.None, CultureInfo.InvariantCulture, out count) || count <= 0)
                    {
                        throw new InvalidDataException($"Invalid .sm material shape count in line: '{m}'.");
                    }

                    materials.Add((m[1..close], count));
                }
            }
        }

        return new SmInfo(smd, materials);
    }

    /// <summary>Assigns materials to shapes in order, each material covering its declared shape count.</summary>
    private static List<string?> AssignMaterials(SmInfo sm, int shapeCount, List<string> notices)
    {
        var result = new List<string?>(shapeCount);
        foreach ((string path, int count) in sm.Materials)
        {
            for (int k = 0; k < count && result.Count < shapeCount; k++)
            {
                result.Add(path);
            }
        }

        int declared = sm.Materials.Sum(m => m.ShapeCount);
        if (declared != shapeCount)
        {
            notices.Add($".sm materials cover {declared} shape(s) but the mesh has {shapeCount}; unmatched shapes have no material.");
        }

        return result;
    }

    private static (byte[] Png, bool HasAlpha)? TryLoadColourPng(string root, string matPath, string inputPath, List<string> notices)
    {
        try
        {
            string file = ResolveVirtual(root, matPath, inputPath);
            using JsonDocument doc = JsonDocument.Parse(DecodeText(File.ReadAllBytes(file)), MatJsonOptions);
            string? ddsPath = FindColourTexture(doc.RootElement);
            if (ddsPath is null)
            {
                notices.Add($"Material '{matPath}' has no colour texture parameter; exported untextured.");
                return null;
            }

            RgbaImage image = PureImageCodec.DecodeDds(File.ReadAllBytes(ResolveVirtual(root, ddsPath, inputPath)));

            // Stock colour textures often carry other data in alpha (DXT5 with values near 255 on opaque materials),
            // so only cut out texels when the material is not declared Opaque and some texel is below the 0.5 cutoff.
            bool hasAlpha = false;
            bool opaque = IsDeclaredOpaque(doc.RootElement);
            for (int i = 3; i < image.Pixels.Length && !hasAlpha && !opaque; i += 4)
            {
                hasAlpha = image.Pixels[i] < 128;
            }

            return (PureImageCodec.EncodePng(image), hasAlpha);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or NotSupportedException or ArgumentException)
        {
            notices.Add($"Material '{matPath}': colour texture not exported ({ex.Message}).");
            return null;
        }
    }

    /// <summary>True when the .mat says <c>defaultgraph.overriden_blend_mode = "Opaque"</c>.</summary>
    private static bool IsDeclaredOpaque(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty("defaultgraph", out JsonElement graph)
        && graph.ValueKind == JsonValueKind.Object
        && graph.TryGetProperty("overriden_blend_mode", out JsonElement mode)
        && mode.ValueKind == JsonValueKind.String
        && string.Equals(mode.GetString(), "Opaque", StringComparison.OrdinalIgnoreCase);

    private static string? FindColourTexture(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("graphinstances", out JsonElement graphs) || graphs.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (JsonElement graph in graphs.EnumerateArray())
        {
            if (graph.ValueKind != JsonValueKind.Object
                || !graph.TryGetProperty("custom_parameters", out JsonElement parameters) || parameters.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (JsonElement p in parameters.EnumerateArray())
            {
                if (p.ValueKind == JsonValueKind.Object
                    && p.TryGetProperty("name", out JsonElement name)
                    && name.ValueKind == JsonValueKind.String
                    && ColourParameterNames.Contains(name.GetString(), StringComparer.Ordinal)
                    && p.TryGetProperty("parameters", out JsonElement values)
                    && values.ValueKind == JsonValueKind.Array
                    && values.GetArrayLength() > 0
                    && values[0].ValueKind == JsonValueKind.Object
                    && values[0].TryGetProperty("path", out JsonElement path)
                    && path.ValueKind == JsonValueKind.String
                    && !string.IsNullOrEmpty(path.GetString()))
                {
                    return path.GetString();
                }
            }
        }

        return null;
    }

    private static string VirtualFileName(string virtualPath) =>
        Path.GetFileName(virtualPath.Replace('\\', '/'));

    private static string ResolveVirtual(string root, string virtualPath, string inputPath)
    {
        string normalized = virtualPath.Replace('\\', '/').TrimStart('/');
        string candidate = Path.Combine(root, normalized);
        if (File.Exists(candidate))
        {
            return candidate;
        }

        if (TryResolveCaseInsensitive(root, normalized) is { } matched)
        {
            return matched;
        }

        // Loose files next to the input (e.g. a folder copied out of the game without its Art tree).
        string inputDir = Path.GetDirectoryName(Path.GetFullPath(inputPath)) ?? ".";
        string fileName = VirtualFileName(virtualPath);
        string sibling = Path.Combine(inputDir, fileName);
        if (File.Exists(sibling))
        {
            return sibling;
        }

        if (TryResolveCaseInsensitive(inputDir, fileName) is { } matchedSibling)
        {
            return matchedSibling;
        }

        throw new FileNotFoundException($"'{virtualPath}' not found under '{root}' (set --root to the folder containing Art).", candidate);
    }

    private static string? TryResolveCaseInsensitive(string baseDir, string relativePath)
    {
        if (!Directory.Exists(baseDir) || string.IsNullOrEmpty(relativePath))
        {
            return null;
        }

        string[] segments = relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return null;
        }

        string current = baseDir;
        for (int i = 0; i < segments.Length; i++)
        {
            string seg = segments[i];
            if (seg is "." or "..")
            {
                return null;
            }

            string direct = Path.Combine(current, seg);
            bool isLast = i == segments.Length - 1;
            if (isLast ? File.Exists(direct) : Directory.Exists(direct))
            {
                current = direct;
                continue;
            }

            IEnumerable<string> entries = isLast
                ? Directory.EnumerateFiles(current)
                : Directory.EnumerateDirectories(current);
            string? found = entries.FirstOrDefault(e =>
                string.Equals(Path.GetFileName(e), seg, StringComparison.OrdinalIgnoreCase));
            if (found is null)
            {
                return null;
            }

            current = found;
        }

        return File.Exists(current) ? current : null;
    }

    /// <summary>Decodes PoE text files: UTF-16LE (with or without BOM) or UTF-8.</summary>
    private static string DecodeText(byte[] data)
    {
        if (data.Length >= 2 && data[0] == 0xFF && data[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(data, 2, data.Length - 2);
        }

        if (data.Length >= 2 && data[1] == 0)
        {
            return Encoding.Unicode.GetString(data);
        }

        return new UTF8Encoding(false).GetString(data).TrimStart('\uFEFF');
    }

    private static string Unquote(string s) => s.Length >= 2 && s[0] == '"' && s[^1] == '"' ? s[1..^1] : s;
}
