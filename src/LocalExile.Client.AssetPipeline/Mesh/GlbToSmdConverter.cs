using System.Globalization;
using System.Numerics;
using System.Text;

namespace LocalExile.Client.AssetPipeline.Mesh;

public sealed record PoeSmdMeshOptions
{
    public string ArtBasePath { get; init; } = "Art/Models/Mods/Custom";
    public string MetadataBasePath { get; init; } = "Metadata/Models/Mods/Custom";
    public string ModelBaseName { get; init; } = "rig";
    public string ObjectBaseName { get; init; } = "CustomRig";
    public int SkinIndex { get; init; }
    public byte AnimationFps { get; init; } = 30;
    public byte DefaultPlayback { get; init; } = (byte)'l';

    /// <summary>Per-clip playback and <c>.amd</c> events; see <see cref="GlbToAstOptions.ClipSettings"/>.</summary>
    public IReadOnlyDictionary<string, GlbClipSettings> ClipSettings { get; init; } = new Dictionary<string, GlbClipSettings>();

    /// <summary>
    /// Optional target longest horizontal span in PoE world units. When <see langword="null"/>, preserves glTF units.
    /// </summary>
    public float? TargetLongestHorizontalSpan { get; init; }
    public bool CenterBase { get; init; }
    public bool EmitAoWrapper { get; init; } = true;
    public bool DoubleSidedAlphaBackFaces { get; init; } = true;

    /// <summary>
    /// Declares BC7 instead of uncompressed RGBA8 for the normal, metallic-roughness and MASK/BLEND albedo textures
    /// (a quarter of the size, slightly lossy). The <c>.mat</c> files and material bindings carry it, so
    /// <see cref="GlbTextureWriter"/> writes the matching data; hand-made textures must be BC7 too.
    /// </summary>
    public bool Bc7Textures { get; init; }

    /// <summary>
    /// A stock skeleton to bind the mesh to (for example a stock <c>.ast</c> read with
    /// <see cref="PoeAstWriter.Read"/> and <c>skipTracks: true</c>), so an edited stock mesh keeps the stock animations.
    /// When set, each glTF joint is matched to the stock bone of the same name, which must have the same parent and the
    /// same bind pose (within <see cref="PoeGlbRoundTrip.BindTolerance"/>); no <c>.ast</c>/<c>.amd</c> is written and the
    /// <c>.ao</c> points at <see cref="BindAstPath"/> and <see cref="BindAmdPath"/>. Cannot be combined with
    /// <see cref="TargetLongestHorizontalSpan"/> or <see cref="CenterBase"/>, which would move the mesh off the skeleton.
    /// The GLB's own animations are ignored: the monster keeps the stock clips.
    /// </summary>
    public AstSkeleton? BindSkeleton { get; init; }

    /// <summary>Game path of the stock <c>.ast</c> given in <see cref="BindSkeleton"/> (required with it; relative, ending in <c>.ast</c>).</summary>
    public string? BindAstPath { get; init; }

    /// <summary>Game path of the stock <c>.amd</c> that goes with <see cref="BindAstPath"/> (required with it; relative, ending in <c>.amd</c>).</summary>
    public string? BindAmdPath { get; init; }
}

public sealed record PoeSmdAssetBundle(
    IReadOnlyDictionary<string, byte[]> Files,
    PoeBounds Bounds,
    int VertexCount,
    int TriangleCount,
    int BoneCount,
    IReadOnlyList<string> ShapeNames,
    IReadOnlyList<string> AnimationNames,
    IReadOnlyList<string> MaterialPaths,
    IReadOnlyList<string> TextureAlbedoPaths,
    string FlatNormalTexturePath,
    IReadOnlyList<int?> TextureBaseColorImageIndices,
    IReadOnlyList<bool> TextureIsAlphaBlend,
    string SmdVirtualPath,
    string SmVirtualPath,
    string AstVirtualPath,
    string AmdVirtualPath,
    string? AoVirtualPath,
    IReadOnlyList<PoeMaterialTextureBinding>? MaterialBindings = null);

/// <summary>
/// Converts a rigged glTF 2.0 <c>.glb</c> scene (<c>JOINTS_0</c>, <c>WEIGHTS_0</c>, <c>skins</c>, <c>animations</c>)
/// into a complete native Path of Exile 3.29.3d skinned asset set:
/// <c>.smd</c> + <c>.smd.header</c>, multi-bone <c>.ast</c> (v7), BOM-less UTF-16LE CRLF <c>.sm</c>/<c>.mat</c>/<c>.amd</c>,
/// and an optional BOM UTF-16LE CRLF <c>.ao</c> wrapper.
/// </summary>
public static class GlbToSmdConverter
{
    public static PoeSmdAssetBundle Convert(GlbScene scene, PoeSmdMeshOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(scene);
        options ??= new PoeSmdMeshOptions();

        if (scene.Primitives.Count == 0)
        {
            throw new InvalidDataException("GLB scene contains no primitives.");
        }

        AstSkeleton? bindTo = options.BindSkeleton;
        if (bindTo is not null)
        {
            if (options.ClipSettings is { Count: > 0 })
            {
                throw new ArgumentException("BindSkeleton uses the stock rig and cannot be combined with ClipSettings.", nameof(options));
            }

            if (string.IsNullOrWhiteSpace(options.BindAstPath) || string.IsNullOrWhiteSpace(options.BindAmdPath))
            {
                throw new ArgumentException("BindAstPath and BindAmdPath are required with BindSkeleton.", nameof(options));
            }

            if (options.TargetLongestHorizontalSpan.HasValue || options.CenterBase)
            {
                throw new ArgumentException(
                    "TargetLongestHorizontalSpan and CenterBase cannot be used with BindSkeleton: scaling or centring the mesh would move it off the stock skeleton.",
                    nameof(options));
            }

            RequireVirtualPath(options.BindAstPath, ".ast", nameof(options.BindAstPath), nameof(options));
            RequireVirtualPath(options.BindAmdPath, ".amd", nameof(options.BindAmdPath), nameof(options));
        }

        string artBase = options.ArtBasePath.TrimEnd('/');
        string metaBase = options.MetadataBasePath.TrimEnd('/');
        // '-' never survives SanitizeIdentifier, so no material's own "{name}_normal.dds" can equal this path.
        string flatNormalPath = $"{artBase}/textures/{options.ModelBaseName}_flat-normal.dds";

        (Vector3 gltfCenter, float scale) = GlbToFmtConverter.ComputeTransform(
            scene.Primitives,
            options.TargetLongestHorizontalSpan,
            options.CenterBase);

        // Bound to a stock rig, only the skin's bones are used: the GLB's own animations are not converted.
        GlbAstConversionResult astResult = GlbToAstConverter.Convert(bindTo is null ? scene : scene with { Animations = [] }, new GlbToAstOptions
        {
            SkinIndex = options.SkinIndex,
            DefaultFps = options.AnimationFps,
            DefaultPlayback = options.DefaultPlayback,
            ClipSettings = options.ClipSettings,
            Scale = scale,
            GltfCenterOffset = gltfCenter,
        });

        IReadOnlyList<int> jointMap = bindTo is null ? astResult.GltfJointToPoeBoneMap : MapJointsToStockBones(scene, options.SkinIndex, astResult, bindTo);
        int boneCount = (bindTo ?? astResult.Skeleton).Bones.Count;

        var allVertices = new List<PoeVertex>();
        var allIndices = new List<uint>();
        var shapes = new List<PoeShapeRange>();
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
                var (b0, b1, b2, b3, w0, w1, w2, w3) = ResolveVertexSkin(prim.SkinInfluences, i, jointMap, boneCount);
                allVertices.Add(new PoeVertex(
                    poePositions[i],
                    poeNormals[i],
                    tangents[i],
                    handedness[i],
                    prim.Uvs[i],
                    b0, w0, b1, w1, b2, w2, b3, w3));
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
                    var (b0, b1, b2, b3, w0, w1, w2, w3) = ResolveVertexSkin(prim.SkinInfluences, i, jointMap, boneCount);
                    allVertices.Add(new PoeVertex(
                        poePositions[i],
                        -poeNormals[i],
                        tangents[i],
                        -handedness[i],
                        prim.Uvs[i],
                        b0, w0, b1, w1, b2, w2, b3, w3));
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
            uint emittedIndices = (uint)allIndices.Count - firstIndex;
            shapes.Add(new PoeShapeRange(shapeName, firstIndex, emittedIndices));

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

        PoeBounds bounds = PoeBounds.Compute([.. allVertices]);
        (byte[] smdBytes, byte[] smdHeaderBytes) = PoeSmdWriter.Write(allVertices, allIndices, shapes, bounds);
        PoeSmdWriter.Validate(smdBytes, smdHeaderBytes);

        string smdPath = $"{artBase}/{options.ModelBaseName}.smd";
        string smPath = $"{artBase}/{options.ModelBaseName}.sm";
        string astPath = $"{artBase}/{options.ModelBaseName}.ast";
        string amdPath = $"{artBase}/{options.ModelBaseName}.amd";

        files[smdPath] = smdBytes;
        files[smdPath + ".header"] = smdHeaderBytes;
        files[smPath] = BuildSm(smdPath, materialPaths, bounds);
        if (bindTo is null)
        {
            files[astPath] = astResult.AstBytes;
            files[amdPath] = astResult.AmdBytes;
        }
        else
        {
            // The stock rig already exists in the game files: point at it instead of writing a copy.
            astPath = options.BindAstPath!;
            amdPath = options.BindAmdPath!;
        }

        string? aoPath = null;
        if (options.EmitAoWrapper)
        {
            aoPath = $"{metaBase}/{options.ObjectBaseName}.ao";
            files[aoPath] = BuildSkinnedAo(amdPath, astPath, smPath);
        }

        return new PoeSmdAssetBundle(
            files,
            bounds,
            allVertices.Count,
            allIndices.Count / 3,
            boneCount,
            [.. shapes.Select(s => s.Name)],
            [.. (bindTo ?? astResult.Skeleton).Animations.Select(a => a.Name)],
            materialPaths,
            albedoPaths,
            flatNormalPath,
            baseColorImageIndices,
            isAlphaBlends,
            smdPath,
            smPath,
            astPath,
            amdPath,
            aoPath,
            materialBindings);
    }

    /// <summary>
    /// Maps each glTF joint of the converted skin to the stock bone of the same name, checking that the bone has the
    /// same parent and the same bind pose, so vertex weights index the stock skeleton.
    /// </summary>
    internal static int[] MapJointsToStockBones(GlbScene scene, int skinIndex, GlbAstConversionResult converted, AstSkeleton stock)
    {
        IReadOnlyList<GlbSkin> skins = scene.Skins ?? [];
        if ((uint)skinIndex >= (uint)skins.Count || skins[skinIndex].JointNodeIndices.Count == 0)
        {
            throw new InvalidDataException("Binding to a stock skeleton needs a skinned mesh, but the GLB has no skin with joints.");
        }

        if (stock.Bones.Count > 256)
        {
            throw new InvalidDataException($"The stock skeleton has {stock.Bones.Count} bones; vertex weights can index at most 256.");
        }

        // Joint names come from the importer (PoeMeshHelpers.SanitizeAsciiName), so stock names are cleaned the same way.
        var stockIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        string[] stockNames = new string[stock.Bones.Count];
        for (int i = 0; i < stock.Bones.Count; i++)
        {
            stockNames[i] = PoeMeshHelpers.SanitizeAsciiName(stock.Bones[i].Name, $"bone_{i}");
            if (!stockIndex.TryAdd(stockNames[i], i))
            {
                throw new InvalidDataException(
                    $"The stock skeleton has more than one bone named '{stockNames[i]}' (after the importer's name clean-up); binding needs unique bone names.");
            }
        }

        IReadOnlyList<AstBone> bones = converted.Skeleton.Bones;
        IReadOnlyList<int> jointToBone = converted.GltfJointToPoeBoneMap;
        int[] map = new int[jointToBone.Count];
        for (int j = 0; j < jointToBone.Count; j++)
        {
            AstBone bone = bones[jointToBone[j]];
            if (!stockIndex.TryGetValue(bone.Name, out int s))
            {
                throw new InvalidDataException($"Joint '{bone.Name}' has no bone of that name in the stock skeleton.");
            }

            AstBone stockBone = stock.Bones[s];
            if (stockBone.ParentIndex < -1 || stockBone.ParentIndex >= stock.Bones.Count)
            {
                throw new InvalidDataException($"Stock bone '{stockBone.Name}' has invalid parent index {stockBone.ParentIndex}.");
            }

            string? parent = bone.ParentIndex >= 0 ? bones[bone.ParentIndex].Name : null;
            string? stockParent = stockBone.ParentIndex >= 0 ? stockNames[stockBone.ParentIndex] : null;
            if (!string.Equals(parent, stockParent, StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    $"Joint '{bone.Name}' has parent '{parent ?? "(none)"}' but the stock bone has parent '{stockParent ?? "(none)"}'.");
            }

            float error = PoeGlbRoundTrip.MatrixError(bone.BindPoseLocalMatrix, stockBone.BindPoseLocalMatrix);
            if (!(error <= PoeGlbRoundTrip.BindTolerance))
            {
                throw new InvalidDataException(FormattableString.Invariant(
                    $"Joint '{bone.Name}' bind pose differs from the stock bone by {error:0.######} (tolerance {PoeGlbRoundTrip.BindTolerance}); the mesh must keep the stock rest pose."));
            }

            map[j] = s;
        }

        return map;
    }

    private static void RequireVirtualPath(string? path, string extension, string name, string paramName)
    {
        // The path is written into the .ao as it is, so only the game's own form is accepted (the CLI turns '\' into '/').
        if (path!.Contains(':', StringComparison.Ordinal) || path.Contains('\\', StringComparison.Ordinal) || path.StartsWith('/')
            || path.Contains('"', StringComparison.Ordinal) || path.Any(char.IsControl)
            || path != path.Trim() || path.Split('/').Any(part => part is ".." or "." or "")
            || !path.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"{name} must be a game path such as Art/Models/MONSTERS/X/Rig{extension} (relative, '/' separators, no drive, no '.' or '..' parts, ending in {extension}); got '{path}'.",
                paramName);
        }
    }

    /// <summary>
    /// Builds a BOM-less UTF-16LE CRLF <c>.sm</c> version 6 skinned mesh manifest.
    /// </summary>
    public static byte[] BuildSm(string smdPath, IReadOnlyList<string> materialPaths, PoeBounds bounds)
    {
        ArgumentException.ThrowIfNullOrEmpty(smdPath);
        ArgumentNullException.ThrowIfNull(materialPaths);
        ArgumentNullException.ThrowIfNull(bounds);

        var sb = new StringBuilder();
        sb.Append("version 6\r\n");
        sb.Append("SkinnedMeshData \"").Append(smdPath).Append("\"\r\n");
        sb.Append("Materials ").Append(materialPaths.Count.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        foreach (string mat in materialPaths)
        {
            sb.Append("\t\"").Append(mat).Append("\" 1\r\n");
        }

        static float CleanZero(float v) => v == 0f ? 0f : v;
        sb.Append(FormattableString.Invariant(
            $"BoundingBox {CleanZero(bounds.MinX):0.####} {CleanZero(bounds.MinY):0.####} {CleanZero(bounds.MinZ):0.####} {CleanZero(bounds.MaxX):0.####} {CleanZero(bounds.MaxY):0.####} {CleanZero(bounds.MaxZ):0.####}\r\n"));
        sb.Append("BoneGroups 0\r\n");
        return PoeMeshHelpers.WriteUtf16LeNoBom(sb.ToString());
    }

    /// <summary>
    /// Builds a BOM UTF-16LE CRLF <c>.ao</c> wrapper referencing <c>.amd</c>, <c>.ast</c>, and <c>.sm</c>.
    /// </summary>
    public static byte[] BuildSkinnedAo(string amdPath, string astPath, string smPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(amdPath);
        ArgumentException.ThrowIfNullOrEmpty(astPath);
        ArgumentException.ThrowIfNullOrEmpty(smPath);

        string text =
            "version 3\r\n" +
            "extends \"Metadata/Parent\"\r\n\r\n" +
            $"AnimationController\r\n{{\r\n\tmetadata = \"{amdPath}\"\r\n}}\r\n\r\n" +
            "client\r\n{\r\n" +
            $"\tClientAnimationController\r\n\t{{\r\n\t\tskeleton = \"{astPath}\"\r\n\t}}\r\n\r\n" +
            $"\tSkinMesh\r\n\t{{\r\n\t\tskin = \"{smPath}\"\r\n\t}}\r\n" +
            "}\r\n";
        return PoeMeshHelpers.WriteUtf16LeWithBom(text);
    }

    private static (byte B0, byte B1, byte B2, byte B3, byte W0, byte W1, byte W2, byte W3) ResolveVertexSkin(
        GlbSkinInfluence[]? influences,
        int vertexIndex,
        IReadOnlyList<int> jointMap,
        int boneCount)
    {
        if (influences is null || (uint)vertexIndex >= (uint)influences.Length)
        {
            return (0, 0, 0, 0, 255, 0, 0, 0);
        }

        GlbSkinInfluence inf = influences[vertexIndex];
        byte b0 = MapJoint(inf.Joint0, jointMap, boneCount);
        byte b1 = MapJoint(inf.Joint1, jointMap, boneCount);
        byte b2 = MapJoint(inf.Joint2, jointMap, boneCount);
        byte b3 = MapJoint(inf.Joint3, jointMap, boneCount);

        (byte w0, byte w1, byte w2, byte w3) = PoeSmdWriter.NormalizeWeights(inf.Weight0, inf.Weight1, inf.Weight2, inf.Weight3);
        return (b0, b1, b2, b3, w0, w1, w2, w3);
    }

    private static byte MapJoint(ushort gltfJoint, IReadOnlyList<int> jointMap, int boneCount)
    {
        int mapped = gltfJoint < jointMap.Count ? jointMap[gltfJoint] : -1;
        if ((uint)mapped >= (uint)boneCount)
        {
            throw new InvalidDataException(
                $"Invalid glTF skin joint index {gltfJoint} (mapped bone {mapped}, skeleton bone count {boneCount}).");
        }

        return (byte)mapped;
    }
}
