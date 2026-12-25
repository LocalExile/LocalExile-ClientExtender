using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LocalExile.Client.AssetPipeline.Mesh;

public sealed record PoeFmtMeshOptions
{
    public string ArtBasePath { get; init; } = "Art/Models/Mods/Custom";
    public string MetadataBasePath { get; init; } = "Metadata/Props/Mods/Custom";
    public string ModelBaseName { get; init; } = "model";
    public string ObjectBaseName { get; init; } = "CustomProp";
    /// <summary>
    /// Optional target longest horizontal span in PoE world units. When <see langword="null"/>, preserves glTF units.
    /// </summary>
    public float? TargetLongestHorizontalSpan { get; init; }
    /// <summary>
    /// Centers the mesh horizontally at X/Y=0 with its base at Z=0 when true (default true when scaling, false otherwise unless set).
    /// </summary>
    public bool CenterBase { get; init; }
    public bool EmitAoWrapper { get; init; } = true;
    public bool DoubleSidedAlphaBackFaces { get; init; } = true;

    /// <summary>
    /// Declares BC7 instead of uncompressed RGBA8 for the normal, metallic-roughness and MASK/BLEND albedo textures
    /// (a quarter of the size, slightly lossy). The <c>.mat</c> files and material bindings carry it, so
    /// <see cref="GlbTextureWriter"/> writes the matching data; hand-made textures must be BC7 too.
    /// </summary>
    public bool Bc7Textures { get; init; }
}

public sealed record PoeMaterialTextureBinding(
    string MaterialPath,
    string AlbedoPath,
    string NormalPath,
    string? MetallicRoughnessPath,
    string? OcclusionPath,
    string? EmissivePath,
    int? BaseColorImageIndex,
    int? NormalImageIndex,
    int? MetallicRoughnessImageIndex,
    int? OcclusionImageIndex,
    int? EmissiveImageIndex,
    string AlphaMode,
    float AlphaCutoff,
    float NormalScale,
    float MetallicFactor,
    float RoughnessFactor,
    float OcclusionStrength,
    Vector3 EmissiveFactor)
{
    /// <summary>The <c>.mat</c> declares BC7 for this material's normal, metallic-roughness and MASK/BLEND albedo textures.</summary>
    public bool UseBc7 { get; init; }
}

public sealed record PoePbrMaterialSpec(
    string AlbedoPath,
    string NormalPath,
    string AlbedoFormat = "DXT1",
    string NormalFormat = "Uncompressed",
    string AlphaMode = "OPAQUE",
    float AlphaCutoff = 0.5f,
    float NormalScale = 1f,
    string? MetallicRoughnessPath = null,
    string MetallicRoughnessFormat = "Uncompressed",
    float MetallicFactor = 1f,
    float RoughnessFactor = 1f,
    string? OcclusionPath = null,
    string OcclusionFormat = "BC4",
    float OcclusionStrength = 1f,
    string? EmissivePath = null,
    string EmissiveFormat = "DXT1",
    Vector3 EmissiveFactor = default)
{
    /// <summary>Creates a <see cref="PoePbrMaterialSpec"/> from a parsed <see cref="GlbMaterial"/> and resolved virtual texture paths.</summary>
    public static PoePbrMaterialSpec FromGlbMaterial(
        GlbMaterial mat,
        string albedoPath,
        string normalPath,
        string albedoFormat,
        string? metallicRoughnessPath = null,
        string? occlusionPath = null,
        string? emissivePath = null,
        string normalFormat = "Uncompressed")
    {
        ArgumentNullException.ThrowIfNull(mat);
        return new PoePbrMaterialSpec(
            AlbedoPath: albedoPath,
            NormalPath: normalPath,
            AlbedoFormat: albedoFormat,
            NormalFormat: normalFormat,
            AlphaMode: mat.AlphaMode,
            AlphaCutoff: mat.AlphaCutoff,
            NormalScale: mat.NormalScale,
            MetallicRoughnessPath: metallicRoughnessPath,
            MetallicFactor: mat.MetallicFactor,
            RoughnessFactor: mat.RoughnessFactor,
            OcclusionPath: occlusionPath,
            OcclusionStrength: mat.OcclusionStrength,
            EmissivePath: emissivePath,
            EmissiveFactor: mat.EmissiveFactor);
    }
}

public sealed record PoeFmtAssetBundle(
    IReadOnlyDictionary<string, byte[]> Files,
    PoeBounds Bounds,
    int VertexCount,
    int TriangleCount,
    IReadOnlyList<PoeFmtShape> Shapes,
    IReadOnlyList<string> MaterialPaths,
    IReadOnlyList<string> TextureAlbedoPaths,
    string FlatNormalTexturePath,
    IReadOnlyList<int?> TextureBaseColorImageIndices,
    IReadOnlyList<bool> TextureIsAlphaBlend,
    string FmtVirtualPath,
    string? AoVirtualPath,
    IReadOnlyList<PoeMaterialTextureBinding>? MaterialBindings = null)
{
    /// <summary>Attachment points written to the .fmt (from <c>attach:&lt;name&gt;:&lt;point&gt;</c> glTF nodes).</summary>
    public IReadOnlyList<PoeFmtAttachment> Attachments { get; init; } = [];
}

/// <summary>
/// Converts a parsed glTF 2.0 <c>.glb</c> static mesh scene into a native Path of Exile 3.29.3d static mesh asset set:
/// <c>.fmt</c> (v9 <c>DOLm</c> lver=4) + <c>.fmt.header</c>, BOM-less UTF-16LE CRLF <c>.mat</c> (v4 JSON) per shape/material,
/// and an optional BOM UTF-16LE CRLF <c>.ao</c> wrapper extending <c>Metadata/FmtParent</c>.
/// </summary>
public static class GlbToFmtConverter
{
    public static PoeFmtAssetBundle Convert(GlbScene scene, PoeFmtMeshOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(scene);
        options ??= new PoeFmtMeshOptions();

        if (scene.Primitives.Count == 0)
        {
            throw new InvalidDataException("GLB scene contains no primitives.");
        }

        string artBase = options.ArtBasePath.TrimEnd('/');
        string metaBase = options.MetadataBasePath.TrimEnd('/');
        // '-' never survives SanitizeIdentifier, so no material's own "{name}_normal.dds" can equal this path.
        string flatNormalPath = $"{artBase}/textures/{options.ModelBaseName}_flat-normal.dds";

        (Vector3 gltfCenter, float scale) = ComputeTransform(scene.Primitives, options.TargetLongestHorizontalSpan, options.CenterBase);

        var allVertices = new List<PoeFmtVertex>();
        var allIndices = new List<uint>();
        var shapes = new List<PoeFmtShape>();
        var materialPaths = new List<string>();
        var albedoPaths = new List<string>();
        var baseColorImageIndices = new List<int?>();
        var isAlphaBlends = new List<bool>();
        var materialBindings = new List<PoeMaterialTextureBinding>();
        var usedShapeNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

        var materialOwners = new Dictionary<string, GlbMaterial>(StringComparer.OrdinalIgnoreCase);
        for (int pIdx = 0; pIdx < scene.Primitives.Count; pIdx++)
        {
            GlbPrimitive prim = scene.Primitives[pIdx];
            GlbMaterial mat = (uint)prim.MaterialIndex < (uint)scene.Materials.Count
                ? scene.Materials[prim.MaterialIndex]
                : new GlbMaterial($"mat_{pIdx}", "OPAQUE", false, null);

            bool isAlphaBlend = string.Equals(mat.AlphaMode, "BLEND", StringComparison.OrdinalIgnoreCase);
            uint baseVertex = (uint)allVertices.Count;
            uint firstIndex = (uint)allIndices.Count;

            Vector3[] poePositions = new Vector3[prim.Positions.Length];
            Vector3[] poeNormals = new Vector3[prim.Normals.Length];
            for (int i = 0; i < prim.Positions.Length; i++)
            {
                Vector3 shifted = (prim.Positions[i] - gltfCenter) * scale;
                if (!float.IsFinite(shifted.X) || !float.IsFinite(shifted.Y) || !float.IsFinite(shifted.Z))
                {
                    throw new InvalidDataException($"Non-finite transformed vertex {i} of primitive {pIdx}.");
                }
                poePositions[i] = GlbToPoeMeshConverter.GltfToPoeAxes(shifted);
                Vector3 n = GlbToPoeMeshConverter.GltfToPoeAxes(prim.Normals[i]);
                poeNormals[i] = n.LengthSquared() > 1e-12f ? Vector3.Normalize(n) : new Vector3(0f, 0f, -1f);
            }

            (Vector3[] tangents, float[] handedness) = PoeMeshHelpers.ComputeTangents(poePositions, poeNormals, prim.Uvs, prim.Indices);

            for (int i = 0; i < poePositions.Length; i++)
            {
                allVertices.Add(new PoeFmtVertex(
                    poePositions[i],
                    poeNormals[i],
                    tangents[i],
                    handedness[i],
                    prim.Uvs[i]));
            }

            foreach (uint localIdx in prim.Indices)
            {
                allIndices.Add(baseVertex + localIdx);
            }

            if (options.DoubleSidedAlphaBackFaces && mat.DoubleSided && isAlphaBlend)
            {
                uint backBaseVertex = (uint)allVertices.Count;
                for (int i = 0; i < poePositions.Length; i++)
                {
                    allVertices.Add(new PoeFmtVertex(
                        poePositions[i],
                        -poeNormals[i],
                        tangents[i],
                        -handedness[i],
                        prim.Uvs[i]));
                }

                for (int i = 0; i + 2 < prim.Indices.Length; i += 3)
                {
                    allIndices.Add(backBaseVertex + prim.Indices[i]);
                    allIndices.Add(backBaseVertex + prim.Indices[i + 2]);
                    allIndices.Add(backBaseVertex + prim.Indices[i + 1]);
                }
            }

            string cleanName = PoeMeshHelpers.SanitizeIdentifier(mat.Name, $"shape{pIdx}");
            string shapeName = PoeMeshHelpers.MakeUniqueShapeName($"{cleanName}Shape", usedShapeNames);
            bool isAlphaMask = string.Equals(mat.AlphaMode, "MASK", StringComparison.OrdinalIgnoreCase);
            bool needsAlphaChannel = isAlphaBlend || isAlphaMask;
            string texSuffix = needsAlphaChannel ? "rgba" : "dxt1";
            string rgbaFormat = options.Bc7Textures ? "BC7" : "Uncompressed";
            string formatLabel = needsAlphaChannel ? rgbaFormat : "DXT1";
            string albedoPath = $"{artBase}/textures/{options.ModelBaseName}_{cleanName}_{texSuffix}.dds";
            string matPath = $"{artBase}/textures/{options.ModelBaseName}_{cleanName}.mat";
            if (!materialOwners.TryAdd(matPath, mat) && materialOwners[matPath] != mat)
            {
                throw new InvalidDataException($"Different materials resolve to '{matPath}'; give them distinct names.");
            }

            string normalPath = (mat.NormalImageIndex.HasValue || mat.MetallicRoughnessImageIndex.HasValue || mat.OcclusionImageIndex.HasValue)
                ? $"{artBase}/textures/{options.ModelBaseName}_{cleanName}_normal.dds"
                : flatNormalPath;
            string? mrPath = mat.MetallicRoughnessImageIndex.HasValue
                ? $"{artBase}/textures/{options.ModelBaseName}_{cleanName}_mr.dds"
                : null;
            string? occPath = mat.OcclusionImageIndex.HasValue
                ? $"{artBase}/textures/{options.ModelBaseName}_{cleanName}_ao.dds"
                : null;
            string? emissivePath = mat.EmissiveImageIndex.HasValue
                ? $"{artBase}/textures/{options.ModelBaseName}_{cleanName}_emissive.dds"
                : null;

            uint emittedIndices = (uint)allIndices.Count - firstIndex;
            shapes.Add(new PoeFmtShape(shapeName, matPath, firstIndex, emittedIndices));

            if (!files.ContainsKey(matPath))
            {
                PoePbrMaterialSpec matSpec = PoePbrMaterialSpec.FromGlbMaterial(
                    mat,
                    albedoPath,
                    normalPath,
                    formatLabel,
                    metallicRoughnessPath: mrPath,
                    occlusionPath: occPath,
                    emissivePath: emissivePath,
                    normalFormat: rgbaFormat);
                files[matPath] = PoeMeshHelpers.BuildMatJson(matSpec with { MetallicRoughnessFormat = rgbaFormat });
            }

            albedoPaths.Add(albedoPath);
            materialPaths.Add(matPath);
            baseColorImageIndices.Add(mat.BaseColorImageIndex);
            isAlphaBlends.Add(isAlphaBlend);
            materialBindings.Add(new PoeMaterialTextureBinding(
                matPath,
                albedoPath,
                normalPath,
                mrPath,
                occPath,
                emissivePath,
                mat.BaseColorImageIndex,
                mat.NormalImageIndex,
                mat.MetallicRoughnessImageIndex,
                mat.OcclusionImageIndex,
                mat.EmissiveImageIndex,
                mat.AlphaMode,
                mat.AlphaCutoff,
                mat.NormalScale,
                mat.MetallicFactor,
                mat.RoughnessFactor,
                mat.OcclusionStrength,
                mat.EmissiveFactor)
            { UseBc7 = options.Bc7Textures });
        }

        IReadOnlyList<PoeFmtAttachment> attachments = ReadAttachments(scene, gltfCenter, scale);
        PoeBounds bounds = PoeFmtWriter.ComputeBounds([.. allVertices]);
        (byte[] fmtBytes, byte[] fmtHeaderBytes) = PoeFmtWriter.Write(allVertices, allIndices, shapes, bounds, attachments);
        PoeFmtWriter.Validate(fmtBytes, fmtHeaderBytes);

        string fmtPath = $"{artBase}/{options.ModelBaseName}.fmt";
        files[fmtPath] = fmtBytes;
        files[fmtPath + ".header"] = fmtHeaderBytes;

        string? aoPath = null;
        if (options.EmitAoWrapper)
        {
            aoPath = $"{metaBase}/{options.ObjectBaseName}.ao";
            files[aoPath] = BuildFixedMeshAo(fmtPath);
        }

        return new PoeFmtAssetBundle(
            files,
            bounds,
            allVertices.Count,
            allIndices.Count / 3,
            shapes,
            materialPaths,
            albedoPaths,
            flatNormalPath,
            baseColorImageIndices,
            isAlphaBlends,
            fmtPath,
            aoPath,
            materialBindings)
        {
            Attachments = attachments,
        };
    }

    /// <summary>
    /// Empty glTF nodes named <c>attach:&lt;name&gt;:&lt;point&gt;</c> become the .fmt's named attachment points
    /// (what an <c>.ao</c> binds effects to, e.g. <c>continuous_effect = "fire1 Metadata/Effects/....pet"</c>).
    /// Points of one name are ordered by <c>&lt;point&gt;</c>, which must run 0, 1, 2, ...
    /// </summary>
    public const string AttachmentNodePrefix = "attach:";

    /// <summary>Flags written for every attachment; all 4029 attachments in the stock 3.29.3d .fmt files use 1.</summary>
    public const byte AttachmentFlags = 1;

    private static readonly Regex AttachmentNodeName = new(@"^attach:([A-Za-z0-9_]+):(0|[1-9][0-9]{0,2})\z", RegexOptions.CultureInvariant);

    /// <summary>Attachment names the glTF node convention can carry: letters, digits and <c>_</c> (all stock names are).</summary>
    public static bool IsValidAttachmentName(string name) =>
        name.Length > 0 && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    internal static IReadOnlyList<PoeFmtAttachment> ReadAttachments(GlbScene scene, Vector3 gltfCenter, float scale)
    {
        if (scene.Nodes is null)
        {
            return [];
        }

        var pointsByName = new Dictionary<string, SortedDictionary<int, Vector3>>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (GlbNode node in scene.Nodes)
        {
            if (!node.Name.StartsWith(AttachmentNodePrefix, StringComparison.Ordinal))
            {
                continue;
            }

            Match m = AttachmentNodeName.Match(node.Name);
            if (!m.Success)
            {
                throw new InvalidDataException(
                    $"Node '{node.Name}' must be named attach:<name>:<point> (name: letters, digits, _; point: 0, 1, 2, ...). " +
                    "Blender adds .001 to copied objects: rename them.");
            }

            if (node.MeshIndex is not null)
            {
                throw new InvalidDataException($"Attachment node '{node.Name}' has a mesh; attachment points must be empties.");
            }

            string name = m.Groups[1].Value;
            int point = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            if (!pointsByName.TryGetValue(name, out SortedDictionary<int, Vector3>? points))
            {
                points = [];
                pointsByName[name] = points;
                order.Add(name);
            }

            // Node translation in world space; WorldMatrix is column-major, so M41..M43 hold it.
            var world = new Vector3(node.WorldMatrix.M41, node.WorldMatrix.M42, node.WorldMatrix.M43);
            Vector3 position = GlbToPoeMeshConverter.GltfToPoeAxes((world - gltfCenter) * scale);
            if (!float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(position.Z))
            {
                throw new InvalidDataException($"Attachment node '{node.Name}' has a non-finite transformed position.");
            }

            if (!points.TryAdd(point, position))
            {
                throw new InvalidDataException($"Attachment '{name}' has point {point} twice.");
            }
        }

        var result = new List<PoeFmtAttachment>(order.Count);
        foreach (string name in order)
        {
            SortedDictionary<int, Vector3> points = pointsByName[name];
            int expected = 0;
            foreach (int key in points.Keys)
            {
                if (key != expected++)
                {
                    throw new InvalidDataException($"Attachment '{name}' points must be numbered 0..{points.Count - 1} without gaps (found {string.Join(", ", points.Keys)}).");
                }
            }

            result.Add(new PoeFmtAttachment(AttachmentFlags, name, [.. points.Values]));
        }

        return result;
    }

    /// <summary>
    /// Builds a BOM UTF-16LE CRLF <c>.ao</c> wrapper referencing a static <c>.fmt</c> mesh,
    /// matching stock 3.29.3d <c>Metadata/FmtParent</c> doodads.
    /// </summary>
    public static byte[] BuildFixedMeshAo(string fmtVirtualPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(fmtVirtualPath);
        string text =
            "version 3\r\n" +
            "extends \"Metadata/FmtParent\"\r\n\r\n" +
            "client\r\n{\r\n" +
            "\tFixedMesh\r\n\t{\r\n" +
            $"\t\tfixed_mesh = \"{fmtVirtualPath}\"\r\n" +
            "\t}\r\n" +
            "}\r\n";
        return PoeMeshHelpers.WriteUtf16LeWithBom(text);
    }

    internal static (Vector3 Center, float Scale) ComputeTransform(
        IReadOnlyList<GlbPrimitive> primitives,
        float? targetLongestHorizontalSpan,
        bool centerBase)
    {
        if (!targetLongestHorizontalSpan.HasValue && !centerBase)
        {
            return (Vector3.Zero, 1f);
        }

        Vector3 min = new(float.PositiveInfinity);
        Vector3 max = new(float.NegativeInfinity);
        foreach (GlbPrimitive prim in primitives)
        {
            foreach (Vector3 p in prim.Positions)
            {
                min = Vector3.Min(min, p);
                max = Vector3.Max(max, p);
            }
        }

        if (targetLongestHorizontalSpan.HasValue && (!float.IsFinite(targetLongestHorizontalSpan.Value) || targetLongestHorizontalSpan.Value <= 0f))
        {
            throw new InvalidDataException("TargetLongestHorizontalSpan must be a positive finite number.");
        }

        if (!float.IsFinite(min.X))
        {
            return (Vector3.Zero, 1f);
        }

        Vector3 center = centerBase || targetLongestHorizontalSpan.HasValue
            ? new Vector3((min.X + max.X) * 0.5f, min.Y, (min.Z + max.Z) * 0.5f)
            : Vector3.Zero;

        float scale = 1f;
        if (targetLongestHorizontalSpan.HasValue)
        {
            float maxHoriz = MathF.Max(max.X - min.X, max.Z - min.Z);
            if (maxHoriz > 1e-5f)
            {
                scale = targetLongestHorizontalSpan.Value / maxHoriz;
            }
        }

        if (!float.IsFinite(scale) || scale <= 0 || !float.IsFinite(center.X) || !float.IsFinite(center.Y) || !float.IsFinite(center.Z))
        {
            throw new InvalidDataException("Invalid GLB scale or center.");
        }

        return (center, scale);
    }
}

/// <summary>
/// Shared encoding, tangent-space, and PoE 3.29 <c>.mat</c> v4 PBR material JSON builder helpers.
/// </summary>
public static class PoeMeshHelpers
{
    private static readonly Encoding Utf16LeWithBom = new UnicodeEncoding(bigEndian: false, byteOrderMark: true);
    private static readonly Encoding Utf16LeNoBom = new UnicodeEncoding(bigEndian: false, byteOrderMark: false);

    /// <summary>Encodes text as UTF-16LE with BOM (<c>FF FE</c>).</summary>
    public static byte[] WriteUtf16LeWithBom(string text)
    {
        byte[] preamble = Utf16LeWithBom.GetPreamble();
        byte[] body = Utf16LeWithBom.GetBytes(text);
        byte[] output = new byte[preamble.Length + body.Length];
        Buffer.BlockCopy(preamble, 0, output, 0, preamble.Length);
        Buffer.BlockCopy(body, 0, output, preamble.Length, body.Length);
        return output;
    }

    /// <summary>Encodes text as BOM-less UTF-16LE (required for <c>.sm</c>, <c>.mat</c>, and <c>.amd</c>).</summary>
    public static byte[] WriteUtf16LeNoBom(string text) => Utf16LeNoBom.GetBytes(text);

    /// <summary>Builds a PoE 3.29 v4 <c>.mat</c> JSON file with albedo + normal maps and optional alpha blend.</summary>
    public static byte[] BuildMatJson(string albedoPath, string normalPath, string albedoFormat, bool alphaBlend) =>
        BuildMatJson(new PoePbrMaterialSpec(
            AlbedoPath: albedoPath,
            NormalPath: normalPath,
            AlbedoFormat: albedoFormat,
            AlphaMode: alphaBlend ? "BLEND" : "OPAQUE"));

    /// <summary>
    /// Builds a PoE 3.29 v4 <c>.mat</c> JSON file (BOM-less UTF-16LE CRLF) with full PBR channels:
    /// albedo, tangent-space normal/roughness/AO, metallic-roughness, occlusion, emissive, and <c>MASK</c> alpha cutoff.
    /// The emissive map of an <c>OPAQUE</c> or <c>MASK</c> material becomes the <c>Glow_TEX</c> of the stock
    /// <c>GlowAdd.fxgraph</c>, scaled by the strongest channel of the emissive factor (the graph takes no tint). A
    /// <c>BLEND</c> material gets no glow.
    /// </summary>
    public static byte[] BuildMatJson(PoePbrMaterialSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);

        bool isAlphaBlend = string.Equals(spec.AlphaMode, "BLEND", StringComparison.OrdinalIgnoreCase);
        bool isAlphaMask = string.Equals(spec.AlphaMode, "MASK", StringComparison.OrdinalIgnoreCase);

        var customParams = new List<object>
        {
            new
            {
                name = "AlbedoTransparency_TEX",
                parameters = new object[]
                {
                    new { path = spec.AlbedoPath, format = spec.AlbedoFormat, srgb = true },
                    new { value = "SamplerDynamicWrap" },
                },
            },
            new
            {
                name = "NormalGlossAO_TEX",
                parameters = new object[]
                {
                    new { path = spec.NormalPath, format = spec.NormalFormat, srgb = false },
                    new { value = "SamplerDynamicWrap" },
                },
            },
            new
            {
                name = "UseRoughness",
                parameters = new object[] { new { value = true } },
            },
        };

        var textures = new List<object>
        {
            new { filename = spec.NormalPath, format = spec.NormalFormat, count = 1 },
            new { filename = spec.AlbedoPath, format = spec.AlbedoFormat, count = 1 },
        };

        float normalScale = ClampFinite(spec.NormalScale, 0f, 16f, 1f);
        float metallicFactor = ClampFinite(spec.MetallicFactor, 0f, 1f, 1f);
        float roughnessFactor = ClampFinite(spec.RoughnessFactor, 0f, 1f, 1f);
        float occlusionStrength = ClampFinite(spec.OcclusionStrength, 0f, 1f, 1f);
        float alphaCutoff = ClampFinite(spec.AlphaCutoff, 0f, 1f, 0.5f);
        var emissiveFactor = new Vector3(
            ClampFinite(spec.EmissiveFactor.X, 0f, 16f, 0f),
            ClampFinite(spec.EmissiveFactor.Y, 0f, 16f, 0f),
            ClampFinite(spec.EmissiveFactor.Z, 0f, 16f, 0f));

        if (MathF.Abs(normalScale - 1f) > 1e-4f)
        {
            customParams.Add(new
            {
                name = "NormalScale",
                parameters = new object[] { new { value = normalScale } },
            });
        }

        if (!string.IsNullOrWhiteSpace(spec.MetallicRoughnessPath))
        {
            textures.Add(new { filename = spec.MetallicRoughnessPath, format = spec.MetallicRoughnessFormat, count = 1 });
            customParams.Add(new
            {
                name = "MetallicRoughness_TEX",
                parameters = new object[]
                {
                    new { path = spec.MetallicRoughnessPath, format = spec.MetallicRoughnessFormat, srgb = false },
                    new { value = "SamplerDynamicWrap" },
                },
            });
        }

        if (!string.IsNullOrWhiteSpace(spec.MetallicRoughnessPath) || MathF.Abs(metallicFactor - 1f) > 1e-4f)
        {
            customParams.Add(new
            {
                name = "MetallicFactor",
                parameters = new object[] { new { value = metallicFactor } },
            });
        }

        if (!string.IsNullOrWhiteSpace(spec.MetallicRoughnessPath) || MathF.Abs(roughnessFactor - 1f) > 1e-4f)
        {
            customParams.Add(new
            {
                name = "RoughnessFactor",
                parameters = new object[] { new { value = roughnessFactor } },
            });
        }

        if (!string.IsNullOrWhiteSpace(spec.OcclusionPath))
        {
            textures.Add(new { filename = spec.OcclusionPath, format = spec.OcclusionFormat, count = 1 });
            customParams.Add(new
            {
                name = "Occlusion_TEX",
                parameters = new object[]
                {
                    new { path = spec.OcclusionPath, format = spec.OcclusionFormat, srgb = false },
                    new { value = "SamplerDynamicWrap" },
                },
            });
        }

        if (!string.IsNullOrWhiteSpace(spec.OcclusionPath) || MathF.Abs(occlusionStrength - 1f) > 1e-4f)
        {
            customParams.Add(new
            {
                name = "OcclusionStrength",
                parameters = new object[] { new { value = occlusionStrength } },
            });
        }

        // DielectricSpecGloss has no emissive input, so a parameter there is ignored; the stock glow is a graph of its own.
        bool hasGlow = !isAlphaBlend && !string.IsNullOrWhiteSpace(spec.EmissivePath);
        if (hasGlow)
        {
            textures.Add(new { filename = spec.EmissivePath, format = spec.EmissiveFormat, count = 1 });
        }

        if (isAlphaMask)
        {
            customParams.Add(new
            {
                name = "AlphaCutoff",
                parameters = new object[] { new { value = alphaCutoff } },
            });
        }

        object dielectricGraph = new
        {
            parent = "Metadata/Materials/DielectricSpecGloss.fxgraph",
            custom_parameters = customParams,
        };

        var graphs = new List<object>();
        if (isAlphaBlend)
        {
            graphs.Add(new { parent = "Metadata/Effects/Graphs/General/ForceAlpha.fxgraph" });
        }
        else if (isAlphaMask)
        {
            graphs.Add(new { parent = "Metadata/Effects/Graphs/General/ForceAlphaTestWithShadow.fxgraph" });
        }

        graphs.Add(dielectricGraph);
        if (hasGlow)
        {
            graphs.Add(new
            {
                parent = "Metadata/Materials/GlowAdd.fxgraph",
                custom_parameters = new object[]
                {
                    new
                    {
                        name = "Glow_MULT1",
                        parameters = new object[]
                        {
                            new { value = MathF.Max(emissiveFactor.X, MathF.Max(emissiveFactor.Y, emissiveFactor.Z)) },
                        },
                    },
                    new
                    {
                        name = "Glow_TEX",
                        parameters = new object[]
                        {
                            new { path = spec.EmissivePath, format = spec.EmissiveFormat, srgb = true },
                            new { value = "SamplerDynamicWrap" },
                        },
                    },
                },
            });
        }

        object defaultGraph = isAlphaBlend
            ? new { version = 3, shader_group = new[] { "Material" } }
            : isAlphaMask
                ? new { version = 3, overriden_blend_mode = "AlphaTest", alpha_cutoff = alphaCutoff }
                : new { version = 3, overriden_blend_mode = "Opaque" };

        var matObj = new
        {
            version = 4,
            textures,
            defaultgraph = defaultGraph,
            graphinstances = graphs,
        };

        string json = JsonSerializer.Serialize(matObj) + "\r\n";
        return WriteUtf16LeNoBom(json);
    }

    private static float ClampFinite(float value, float min, float max, float fallback) =>
        float.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;

    public static (Vector3[] Tangents, float[] Handedness) ComputeTangents(
        Vector3[] positions,
        Vector3[] normals,
        Vector2[] uvs,
        uint[] indices)
    {
        int n = positions.Length;
        Vector3[] tan1 = new Vector3[n];
        Vector3[] tan2 = new Vector3[n];

        for (int i = 0; i + 2 < indices.Length; i += 3)
        {
            uint i0 = indices[i];
            uint i1 = indices[i + 1];
            uint i2 = indices[i + 2];

            Vector3 e1 = positions[i1] - positions[i0];
            Vector3 e2 = positions[i2] - positions[i0];
            Vector2 d1 = uvs[i1] - uvs[i0];
            Vector2 d2 = uvs[i2] - uvs[i0];

            float det = (d1.X * d2.Y) - (d2.X * d1.Y);
            if (MathF.Abs(det) < 1e-8f)
            {
                continue;
            }

            float invDet = 1f / det;
            Vector3 sdir = ((e1 * d2.Y) - (e2 * d1.Y)) * invDet;
            Vector3 tdir = ((e2 * d1.X) - (e1 * d2.X)) * invDet;

            tan1[i0] += sdir;
            tan1[i1] += sdir;
            tan1[i2] += sdir;
            tan2[i0] += tdir;
            tan2[i1] += tdir;
            tan2[i2] += tdir;
        }

        Vector3[] tangents = new Vector3[n];
        float[] handedness = new float[n];
        for (int i = 0; i < n; i++)
        {
            Vector3 norm = normals[i];
            Vector3 t = tan1[i];
            Vector3 ortho = t - (norm * Vector3.Dot(norm, t));
            if (ortho.LengthSquared() > 1e-8f)
            {
                tangents[i] = Vector3.Normalize(ortho);
                handedness[i] = Vector3.Dot(Vector3.Cross(norm, tangents[i]), tan2[i]) < 0f ? -1f : 1f;
            }
            else
            {
                Vector3 up = MathF.Abs(norm.Z) < 0.9f ? Vector3.UnitZ : Vector3.UnitX;
                tangents[i] = Vector3.Normalize(Vector3.Cross(up, norm));
                handedness[i] = 1f;
            }
        }

        return (tangents, handedness);
    }

    public static string SanitizeIdentifier(string name, string fallback)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return fallback;
        }

        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
        {
            if (char.IsAsciiLetterOrDigit(c) || c == '_')
            {
                sb.Append(char.ToLowerInvariant(c));
            }
        }

        return sb.Length > 0 ? sb.ToString() : fallback;
    }

    public static string SanitizeAsciiName(string name, string fallback)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return fallback;
        }

        var sb = new StringBuilder(Math.Min(name.Length, 255));
        foreach (char c in name)
        {
            if (c is >= (char)0x21 and <= (char)0x7E)
            {
                sb.Append(c);
                if (sb.Length >= 255)
                {
                    break;
                }
            }
            else if (c is ' ' or '\t')
            {
                sb.Append('_');
                if (sb.Length >= 255)
                {
                    break;
                }
            }
        }

        return sb.Length > 0 ? sb.ToString() : fallback;
    }

    public static string MakeUniqueShapeName(string baseShapeName, HashSet<string> used)
    {
        if (used.Add(baseShapeName))
        {
            return baseShapeName;
        }

        for (int suffix = 1; ; suffix++)
        {
            string candidate = $"{baseShapeName}{suffix}";
            if (used.Add(candidate))
            {
                return candidate;
            }
        }
    }
}
