using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LocalExile.Client.AssetPipeline.Mesh;

/// <summary>A shape (index range) of a PoE mesh with the material it is drawn with.</summary>
public sealed record PoeGlbShape(string Name, string? MaterialPath, uint FirstIndex, uint IndexCount);

/// <summary>
/// A PoE mesh in PoE axes, ready for glTF export. <see cref="Bones"/>/<see cref="Weights"/> hold four
/// PoE bone indices and byte weights per vertex (null for static meshes).
/// </summary>
public sealed record PoeGlbMeshInput(
    IReadOnlyList<Vector3> Positions,
    IReadOnlyList<Vector3> Normals,
    IReadOnlyList<Vector2> Uvs,
    IReadOnlyList<uint> Indices,
    IReadOnlyList<PoeGlbShape> Shapes,
    IReadOnlyList<(byte B0, byte B1, byte B2, byte B3)>? Bones = null,
    IReadOnlyList<(byte W0, byte W1, byte W2, byte W3)>? Weights = null)
{
    public static PoeGlbMeshInput FromSmd(PoeSmdMesh smd, IReadOnlyList<string?> shapeMaterialPaths) => new(
        smd.Vertices.Select(v => v.Position).ToArray(),
        smd.Vertices.Select(v => v.Normal).ToArray(),
        smd.Vertices.Select(v => v.Uv).ToArray(),
        smd.Indices,
        smd.Shapes.Select((s, i) => new PoeGlbShape(s.Name, i < shapeMaterialPaths.Count ? shapeMaterialPaths[i] : null, s.FirstIndex, s.IndexCount)).ToArray(),
        smd.Vertices.Select(v => (v.Bone0, v.Bone1, v.Bone2, v.Bone3)).ToArray(),
        smd.Vertices.Select(v => (v.Weight0, v.Weight1, v.Weight2, v.Weight3)).ToArray());

    public static PoeGlbMeshInput FromFmt(PoeFmtMesh fmt) => new(
        fmt.Vertices.Select(v => v.Position).ToArray(),
        fmt.Vertices.Select(v => v.Normal).ToArray(),
        fmt.Vertices.Select(v => v.Uv).ToArray(),
        fmt.Indices,
        fmt.Shapes.Select(s => new PoeGlbShape(s.Name, s.MaterialPath, s.FirstIndex, s.IndexCount)).ToArray())
    {
        Attachments = fmt.Attachments,
    };

    /// <summary>
    /// Named attachment points of a static <c>.fmt</c> (in PoE axes), exported as empty nodes named
    /// <c>attach:&lt;name&gt;:&lt;point&gt;</c>; see <see cref="GlbToFmtConverter.AttachmentNodePrefix"/>.
    /// </summary>
    public IReadOnlyList<PoeFmtAttachment> Attachments { get; init; } = [];
}

public sealed record PoeGlbExportResult(byte[] Glb, IReadOnlyList<string> Notices);

/// <summary>
/// Writes a PoE mesh (+ optional <c>.ast</c> skeleton and clips) as a glTF 2.0 binary. This is the inverse of
/// <see cref="GlbToSmdConverter"/>/<see cref="GlbToFmtConverter"/>/<see cref="GlbToAstConverter"/>: positions use
/// glTF = (poe.Y, -poe.Z, -poe.X), glTF node i is PoE bone i (so <c>JOINTS_0</c> equals the PoE bone index), and
/// one primitive + material is emitted per shape, named after the shape without its <c>Shape</c> suffix so that
/// re-importing reproduces the shape names.
/// </summary>
public static class PoeToGlbExporter
{
    /// <summary>Exports an armature without a dummy mesh, optionally with reference animations.</summary>
    public static byte[] ExportRig(AstSkeleton skeleton)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        var bin = new BinBuilder();
        JsonArray accessors = [], views = [], nodes = [], roots = [], skins = [], animations = [];
        BuildSkeleton(skeleton, bin, accessors, views, nodes, roots, skins);
        BuildAnimations(skeleton, bin, accessors, views, animations, []);
        var root = new JsonObject
        {
            ["asset"] = new JsonObject { ["version"] = "2.0" },
            ["scene"] = 0,
            ["scenes"] = new JsonArray(new JsonObject { ["nodes"] = roots }),
            ["nodes"] = nodes, ["skins"] = skins, ["accessors"] = accessors, ["bufferViews"] = views,
            ["buffers"] = new JsonArray(new JsonObject { ["byteLength"] = bin.Length }),
        };
        if (animations.Count > 0) root["animations"] = animations;
        return WriteGlb(root, bin.ToArray());
    }

    public static Vector3 PoeToGltfAxes(Vector3 p) => new(p.Y, -p.Z, -p.X);

    public static Matrix4x4 ConvertMatrixPoeToGltf(Matrix4x4 poe) =>
        GlbToAstConverter.GltfToPoeBasis * poe * GlbToAstConverter.PoeToGltfBasis;

    public static Quaternion ConvertQuaternionPoeToGltf(Quaternion q)
    {
        if (!IsFinite(q) || q.LengthSquared() <= 1e-12f)
        {
            return Quaternion.Identity;
        }

        Quaternion n = Quaternion.Normalize(q);
        Vector3 axis = PoeToGltfAxes(new Vector3(n.X, n.Y, n.Z));
        return Quaternion.Normalize(new Quaternion(axis.X, axis.Y, axis.Z, n.W));
    }

    public static Vector3 ConvertScalePoeToGltf(Vector3 s) => new(s.Y, s.Z, s.X);

    /// <param name="mesh">Mesh in PoE axes.</param>
    /// <param name="skeleton">Optional skeleton; when null the mesh is exported unskinned.</param>
    /// <param name="baseColorPngByMaterial">Optional PNG bytes per PoE material path.</param>
    /// <param name="alphaMaskMaterials">PoE material paths whose colour texture has transparency (alphaMode MASK).</param>
    public static PoeGlbExportResult Export(
        PoeGlbMeshInput mesh,
        AstSkeleton? skeleton = null,
        IReadOnlyDictionary<string, byte[]>? baseColorPngByMaterial = null,
        IReadOnlySet<string>? alphaMaskMaterials = null)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        var notices = new List<string>();
        var bin = new BinBuilder();
        var accessors = new JsonArray();
        var bufferViews = new JsonArray();
        var nodes = new JsonArray();
        var materials = new JsonArray();
        var textures = new JsonArray();
        var images = new JsonArray();
        var primitives = new JsonArray();

        int vertexCount = mesh.Positions.Count;
        if (mesh.Normals.Count != vertexCount || mesh.Uvs.Count != vertexCount)
        {
            throw new InvalidDataException("Mesh positions, normals and UVs must have the same count.");
        }

        if ((mesh.Bones is null) != (mesh.Weights is null))
        {
            throw new InvalidDataException("Mesh Bones and Weights must either both be provided or both be null.");
        }

        if (mesh.Bones is not null && (mesh.Bones.Count != vertexCount || mesh.Weights!.Count != vertexCount))
        {
            throw new InvalidDataException(
                $"Mesh skin data count mismatch: Positions={vertexCount}, Bones={mesh.Bones.Count}, Weights={mesh.Weights!.Count}.");
        }

        bool skinned = skeleton is not null && mesh.Bones is not null && mesh.Weights is not null;
        if (skeleton is null && mesh.Bones is not null)
        {
            notices.Add("No skeleton (--ast) given: exporting without skin weights, bones or animations.");
        }
        else if (skeleton is not null && mesh.Bones is null)
        {
            notices.Add("The mesh has no skin weights (static .fmt): the skeleton and animations from --ast are not exported.");
        }

        int boneCount = skeleton?.Bones.Count ?? 0;
        if (skinned)
        {
            if (boneCount == 0)
            {
                throw new InvalidDataException("Skeleton has no bones.");
            }

            for (int i = 0; i < vertexCount; i++)
            {
                var b = mesh.Bones![i];
                var w = mesh.Weights![i];
                if ((w.W0 > 0 && b.B0 >= boneCount) || (w.W1 > 0 && b.B1 >= boneCount) ||
                    (w.W2 > 0 && b.B2 >= boneCount) || (w.W3 > 0 && b.B3 >= boneCount))
                {
                    throw new InvalidDataException($"Vertex {i} references a bone index beyond the skeleton's {boneCount} bones; is this the right .ast?");
                }
            }
        }

        // Nodes 0..boneCount-1 are the bones; the mesh node comes last.
        int meshNodeIndex = skinned ? boneCount : 0;
        int? skinIndex = null;
        var skins = new JsonArray();
        var animations = new JsonArray();
        var sceneRoots = new JsonArray();
        if (skinned)
        {
            BuildSkeleton(skeleton!, bin, accessors, bufferViews, nodes, sceneRoots, skins);
            skinIndex = 0;
            BuildAnimations(skeleton!, bin, accessors, bufferViews, animations, notices);
        }

        var materialIndexByPath = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var textureIndexByMaterialPath = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int fixedWeights = 0;
        for (int s = 0; s < mesh.Shapes.Count; s++)
        {
            PoeGlbShape shape = mesh.Shapes[s];
            if (shape.IndexCount == 0)
            {
                notices.Add($"Shape '{shape.Name}' has no triangles; skipped.");
                continue;
            }

            if ((ulong)shape.FirstIndex + shape.IndexCount > (ulong)mesh.Indices.Count || shape.IndexCount % 3 != 0)
            {
                throw new InvalidDataException($"Shape '{shape.Name}' index range [{shape.FirstIndex}, +{shape.IndexCount}) is invalid for {mesh.Indices.Count} indices.");
            }

            // Compact the vertices this shape uses (first-use order keeps re-import deterministic).
            var remap = new Dictionary<uint, int>();
            var used = new List<int>();
            uint[] local = new uint[shape.IndexCount];
            for (int k = 0; k < shape.IndexCount; k++)
            {
                uint src = mesh.Indices[(int)shape.FirstIndex + k];
                if (src >= vertexCount)
                {
                    throw new InvalidDataException($"Shape '{shape.Name}' references vertex {src} beyond {vertexCount} vertices.");
                }

                if (!remap.TryGetValue(src, out int dst))
                {
                    dst = used.Count;
                    remap[src] = dst;
                    used.Add((int)src);
                }

                local[k] = (uint)dst;
            }

            var pos = new Vector3[used.Count];
            var nrm = new Vector3[used.Count];
            var uv = new Vector2[used.Count];
            for (int i = 0; i < used.Count; i++)
            {
                Vector3 p = PoeToGltfAxes(mesh.Positions[used[i]]);
                if (!IsFinite(p))
                {
                    throw new InvalidDataException($"Vertex {used[i]} in shape '{shape.Name}' has a non-finite position.");
                }

                Vector2 t = mesh.Uvs[used[i]];
                if (!IsFinite(t))
                {
                    throw new InvalidDataException($"Vertex {used[i]} in shape '{shape.Name}' has a non-finite UV.");
                }

                pos[i] = p;
                Vector3 n = PoeToGltfAxes(mesh.Normals[used[i]]);
                nrm[i] = IsFinite(n) && n.LengthSquared() > 1e-12f ? Vector3.Normalize(n) : Vector3.UnitY;
                uv[i] = t;
            }

            var attributes = new JsonObject
            {
                ["POSITION"] = AddVec3(bin, accessors, bufferViews, pos, withBounds: true, vertexData: true),
                ["NORMAL"] = AddVec3(bin, accessors, bufferViews, nrm, withBounds: false, vertexData: true),
                ["TEXCOORD_0"] = AddVec2(bin, accessors, bufferViews, uv),
            };

            if (skinned)
            {
                byte[] joints = new byte[used.Count * 4];
                byte[] weights = new byte[used.Count * 4];
                for (int i = 0; i < used.Count; i++)
                {
                    if (WriteInfluence(mesh.Bones![used[i]], mesh.Weights![used[i]], joints.AsSpan(i * 4, 4), weights.AsSpan(i * 4, 4)))
                    {
                        fixedWeights++;
                    }
                }

                attributes["JOINTS_0"] = AddBytes(bin, accessors, bufferViews, joints, used.Count, normalized: false);
                attributes["WEIGHTS_0"] = AddBytes(bin, accessors, bufferViews, weights, used.Count, normalized: true);
            }

            string matKey = shape.MaterialPath ?? $"<shape {s}>";
            string matName = shape.Name.EndsWith("Shape", StringComparison.OrdinalIgnoreCase) && shape.Name.Length > 5
                ? shape.Name[..^5]
                : shape.Name;
            if (!materialIndexByPath.TryGetValue(matKey + "|" + matName, out int matIndex))
            {
                var pbr = new JsonObject { ["metallicFactor"] = 0f, ["roughnessFactor"] = 1f };
                if (shape.MaterialPath is not null && baseColorPngByMaterial is not null
                    && baseColorPngByMaterial.TryGetValue(shape.MaterialPath, out byte[]? png))
                {
                    if (!textureIndexByMaterialPath.TryGetValue(shape.MaterialPath, out int texIndex))
                    {
                        int view = bin.AddView(bufferViews, png, target: null);
                        images.Add(new JsonObject { ["bufferView"] = view, ["mimeType"] = "image/png" });
                        textures.Add(new JsonObject { ["sampler"] = 0, ["source"] = images.Count - 1 });
                        texIndex = textures.Count - 1;
                        textureIndexByMaterialPath[shape.MaterialPath] = texIndex;
                    }

                    pbr["baseColorTexture"] = new JsonObject { ["index"] = texIndex };
                }

                var mat = new JsonObject { ["name"] = matName, ["pbrMetallicRoughness"] = pbr };
                if (pbr.ContainsKey("baseColorTexture") && alphaMaskMaterials?.Contains(shape.MaterialPath!) == true)
                {
                    mat["alphaMode"] = "MASK";
                }
                if (shape.MaterialPath is not null)
                {
                    mat["extras"] = new JsonObject { ["poe_material"] = shape.MaterialPath };
                }

                materials.Add(mat);
                matIndex = materials.Count - 1;
                materialIndexByPath[matKey + "|" + matName] = matIndex;
            }

            primitives.Add(new JsonObject
            {
                ["attributes"] = attributes,
                ["indices"] = AddIndices(bin, accessors, bufferViews, local, used.Count),
                ["material"] = matIndex,
                ["mode"] = 4,
            });
        }

        if (primitives.Count == 0)
        {
            throw new InvalidDataException("Mesh has no non-empty shapes to export.");
        }

        if (fixedWeights > 0)
        {
            notices.Add($"{fixedWeights} vertex weight set(s) did not sum to 255 and were renormalized.");
        }

        var meshNode = new JsonObject { ["name"] = "mesh", ["mesh"] = 0 };
        if (skinIndex is int si)
        {
            meshNode["skin"] = si;
        }

        nodes.Add(meshNode);
        sceneRoots.Add((JsonNode)meshNodeIndex);
        AddAttachmentNodes(mesh.Attachments, nodes, sceneRoots, notices);

        var root = new JsonObject
        {
            ["asset"] = new JsonObject { ["version"] = "2.0", ["generator"] = "LocalExile.Client.AssetPipeline export-glb" },
            ["scene"] = 0,
            ["scenes"] = new JsonArray(new JsonObject { ["nodes"] = sceneRoots }),
            ["nodes"] = nodes,
            ["meshes"] = new JsonArray(new JsonObject { ["name"] = "mesh", ["primitives"] = primitives }),
            ["materials"] = materials,
            ["accessors"] = accessors,
            ["bufferViews"] = bufferViews,
            ["buffers"] = new JsonArray(new JsonObject { ["byteLength"] = bin.Length }),
        };

        if (images.Count > 0)
        {
            root["images"] = images;
            root["textures"] = textures;
            root["samplers"] = new JsonArray(new JsonObject { ["magFilter"] = 9729, ["minFilter"] = 9987, ["wrapS"] = 10497, ["wrapT"] = 10497 });
        }

        if (skins.Count > 0)
        {
            root["skins"] = skins;
        }

        if (animations.Count > 0)
        {
            root["animations"] = animations;
        }

        return new PoeGlbExportResult(WriteGlb(root, bin.ToArray()), notices);
    }

    /// <summary>
    /// One empty scene-root node per attachment point, named <c>attach:&lt;name&gt;:&lt;point&gt;</c>, at the point.
    /// A name that repeats in the same mesh (10 stock .fmt files) cannot be told apart in glTF, so only its first
    /// attachment is exported.
    /// </summary>
    private static void AddAttachmentNodes(IReadOnlyList<PoeFmtAttachment> attachments, JsonArray nodes, JsonArray sceneRoots, List<string> notices)
    {
        var exported = new HashSet<string>(StringComparer.Ordinal);
        foreach (PoeFmtAttachment att in attachments)
        {
            if (!GlbToFmtConverter.IsValidAttachmentName(att.Name))
            {
                notices.Add($"Attachment '{att.Name}' has a name glTF nodes cannot carry back (letters, digits and _ only); not exported.");
                continue;
            }

            if (!exported.Add(att.Name))
            {
                notices.Add($"Attachment '{att.Name}' appears more than once; only the first one is exported.");
                continue;
            }

            if (att.Flags != GlbToFmtConverter.AttachmentFlags)
            {
                notices.Add($"Attachment '{att.Name}' has flags {att.Flags}; re-import writes {GlbToFmtConverter.AttachmentFlags} (every stock attachment uses it).");
            }

            for (int i = 0; i < att.Points.Count; i++)
            {
                Vector3 p = PoeToGltfAxes(att.Points[i]);
                if (!IsFinite(p))
                {
                    throw new InvalidDataException($"Attachment '{att.Name}' point {i} is not finite.");
                }

                nodes.Add(new JsonObject
                {
                    ["name"] = $"{GlbToFmtConverter.AttachmentNodePrefix}{att.Name}:{i}",
                    ["translation"] = new JsonArray(p.X, p.Y, p.Z),
                });
                sceneRoots.Add((JsonNode)(nodes.Count - 1));
            }
        }
    }

    /// <summary>
    /// Writes up to four (joint, weight) pairs: zero-weight slots get joint 0, duplicate joints are merged and the
    /// weights are renormalized to sum to 255 when needed. Returns true when the weights had to be renormalized.
    /// </summary>
    private static bool WriteInfluence((byte B0, byte B1, byte B2, byte B3) b, (byte W0, byte W1, byte W2, byte W3) w, Span<byte> joints, Span<byte> weights)
    {
        Span<int> bone = [b.B0, b.B1, b.B2, b.B3];
        Span<int> weight = [w.W0, w.W1, w.W2, w.W3];
        Span<int> outBone = stackalloc int[4];
        Span<int> outWeight = stackalloc int[4];
        int n = 0;
        for (int i = 0; i < 4; i++)
        {
            if (weight[i] == 0)
            {
                continue;
            }

            int existing = outBone[..n].IndexOf(bone[i]);
            if (existing >= 0)
            {
                outWeight[existing] += weight[i];
            }
            else
            {
                outBone[n] = bone[i];
                outWeight[n] = weight[i];
                n++;
            }
        }

        joints.Clear();
        weights.Clear();
        if (n == 0)
        {
            weights[0] = 255;
            return true;
        }

        int sum = 0;
        for (int i = 0; i < n; i++)
        {
            sum += outWeight[i];
        }

        bool renormalized = sum != 255;
        if (renormalized)
        {
            var (a, c, d, e) = PoeSmdWriter.NormalizeWeights(
                outWeight[0], n > 1 ? outWeight[1] : 0, n > 2 ? outWeight[2] : 0, n > 3 ? outWeight[3] : 0);
            outWeight[0] = a;
            outWeight[1] = c;
            outWeight[2] = d;
            outWeight[3] = e;
        }

        for (int i = 0; i < n; i++)
        {
            if (outWeight[i] > 0)
            {
                joints[i] = (byte)outBone[i];
                weights[i] = (byte)outWeight[i];
            }
        }

        return renormalized;
    }

    private static void BuildSkeleton(
        AstSkeleton skeleton,
        BinBuilder bin,
        JsonArray accessors,
        JsonArray bufferViews,
        JsonArray nodes,
        JsonArray sceneRoots,
        JsonArray skins)
    {
        int count = skeleton.Bones.Count;
        Matrix4x4[] worldPoe = new Matrix4x4[count];
        int[] state = new int[count]; // 0 = todo, 1 = in progress, 2 = done
        for (int i = 0; i < count; i++)
        {
            ComputeWorld(i);
        }

        void ComputeWorld(int i)
        {
            if (state[i] == 2)
            {
                return;
            }

            if (state[i] == 1)
            {
                throw new InvalidDataException($"Skeleton bone '{skeleton.Bones[i].Name}' is part of a parent cycle.");
            }

            state[i] = 1;
            int p = skeleton.Bones[i].ParentIndex;
            if (p >= count)
            {
                throw new InvalidDataException($"Skeleton bone '{skeleton.Bones[i].Name}' has parent {p} beyond {count} bones.");
            }

            if (p >= 0)
            {
                ComputeWorld(p);
                worldPoe[i] = skeleton.Bones[i].BindPoseLocalMatrix * worldPoe[p];
            }
            else
            {
                worldPoe[i] = skeleton.Bones[i].BindPoseLocalMatrix;
            }

            state[i] = 2;
        }

        var children = new List<int>[count];
        for (int i = 0; i < count; i++)
        {
            children[i] = [];
        }

        for (int i = 0; i < count; i++)
        {
            int p = skeleton.Bones[i].ParentIndex;
            if (p >= 0)
            {
                children[p].Add(i);
            }
            else
            {
                sceneRoots.Add((JsonNode)i);
            }
        }

        var ibms = new float[count * 16];
        var joints = new JsonArray();
        for (int i = 0; i < count; i++)
        {
            Matrix4x4 local = ConvertMatrixPoeToGltf(skeleton.Bones[i].BindPoseLocalMatrix);
            if (!TryDecomposeTrsExact(local, out Vector3 s, out Quaternion r, out Vector3 t))
            {
                throw new InvalidDataException(
                    $"Bind matrix of bone '{skeleton.Bones[i].Name}' is not a valid glTF 2.0 TRS transform (contains shear, projection, or non-finite values).");
            }

            var node = new JsonObject
            {
                ["name"] = skeleton.Bones[i].Name,
                ["translation"] = Arr(t.X, t.Y, t.Z),
                ["rotation"] = Arr(r.X, r.Y, r.Z, r.W),
                ["scale"] = Arr(s.X, s.Y, s.Z),
            };

            if (children[i].Count > 0)
            {
                node["children"] = new JsonArray([.. children[i].Select(c => (JsonNode)c)]);
            }

            nodes.Add(node);
            joints.Add((JsonNode)i);

            Matrix4x4 world = ConvertMatrixPoeToGltf(worldPoe[i]);
            if (!IsFinite(world) || !Matrix4x4.Invert(world, out Matrix4x4 ibm) || !IsFinite(ibm))
            {
                throw new InvalidDataException($"Bind matrix of bone '{skeleton.Bones[i].Name}' is not invertible.");
            }

            ibm.M14 = 0f;
            ibm.M24 = 0f;
            ibm.M34 = 0f;
            ibm.M44 = 1f;
            CopyMatrix(ibm, ibms.AsSpan(i * 16, 16));
        }

        int ibmView = bin.AddView(bufferViews, FloatsToLittleEndianBytes(ibms), target: null);
        accessors.Add(new JsonObject { ["bufferView"] = ibmView, ["componentType"] = 5126, ["count"] = count, ["type"] = "MAT4" });
        var skin = new JsonObject
        {
            ["name"] = "skeleton",
            ["joints"] = joints,
            ["inverseBindMatrices"] = accessors.Count - 1,
        };
        if (sceneRoots.Count == 1)
        {
            skin["skeleton"] = (int)sceneRoots[0]!;
        }

        skins.Add(skin);
    }

    // glTF channels are absolute local transforms. A flagged identity track holds the
    // bind pose, while absent channels inherit from the nearest named base clip.
    internal static AstAnimationClip ResolveTracks(AstSkeleton skeleton, AstAnimationClip clip,
        Func<string, AstAnimationClip?> findBase)
    {
        if (clip.SecondName == null && !clip.Tracks.Any(t => t.Flags == 1)) return clip;
        var tracks = new Dictionary<int, AstBoneTrack>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (AstAnimationClip? current = clip; current != null;
            current = current.SecondName is { } name ? findBase(name) : null)
        {
            if (!seen.Add(current.Name)) throw new InvalidDataException($"Cyclic AST base clip '{current.Name}'.");
            float ratio = clip.Fps == 0 || current.Fps == 0 ? 1 : (float)clip.Fps / current.Fps;
            var bones = new HashSet<int>();
            foreach (var source in current.Tracks)
            {
                int index = source.BoneIndex;
                if (!bones.Add(index)) throw new InvalidDataException($"Duplicate bone track in '{current.Name}'.");
                var track = source;
                if (source.Flags == 1 && (uint)index < (uint)skeleton.Bones.Count)
                {
                    var bone = skeleton.Bones[index];
                    if (!Matrix4x4.Decompose(bone.BindPoseLocalMatrix, out var scale, out var rotation, out var translation))
                        throw new InvalidDataException($"Cannot decompose bind transform for '{bone.Name}'.");
                    float end = Math.Max(source.ScaleKeys.Count > 0 ? source.ScaleKeys[^1].Frame : 0,
                        Math.Max(source.RotationKeys.Count > 0 ? source.RotationKeys[^1].Frame : 0,
                            source.TranslationKeys.Count > 0 ? source.TranslationKeys[^1].Frame : 0));
                    float[] frames = end > 0 ? [0, end] : [0];
                    track = new(index, frames.Select(f => new AstVec3Keyframe(f, scale)).ToArray(),
                        frames.Select(f => new AstQuatKeyframe(f, rotation)).ToArray(),
                        frames.Select(f => new AstVec3Keyframe(f, translation)).ToArray());
                }
                if (ratio != 1)
                    track = track with
                    {
                        ScaleKeys = track.ScaleKeys.Select(k => k with { Frame = k.Frame * ratio }).ToArray(),
                        RotationKeys = track.RotationKeys.Select(k => k with { Frame = k.Frame * ratio }).ToArray(),
                        TranslationKeys = track.TranslationKeys.Select(k => k with { Frame = k.Frame * ratio }).ToArray(),
                    };
                if (tracks.TryGetValue(index, out var child))
                    track = child with
                    {
                        ScaleKeys = child.ScaleKeys.Count == 0 ? track.ScaleKeys : child.ScaleKeys,
                        RotationKeys = child.RotationKeys.Count == 0 ? track.RotationKeys : child.RotationKeys,
                        TranslationKeys = child.TranslationKeys.Count == 0 ? track.TranslationKeys : child.TranslationKeys,
                    };
                tracks[index] = track;
            }
        }
        return clip with { Tracks = tracks.Values.ToArray(), SecondName = null };
    }

    private static void BuildAnimations(
        AstSkeleton skeleton,
        BinBuilder bin,
        JsonArray accessors,
        JsonArray bufferViews,
        JsonArray animations,
        List<string> notices)
    {
        int droppedKeys = 0;
        foreach (AstAnimationClip animation in skeleton.Animations)
        {
            var clip = ResolveTracks(skeleton, animation, name => skeleton.Animations.FirstOrDefault(
                a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase)));
            float fps = clip.Fps > 0 ? clip.Fps : 30f;
            var samplers = new JsonArray();
            var channels = new JsonArray();
            var seenTargets = new HashSet<(int Node, string Path)>();
            foreach (AstBoneTrack track in clip.Tracks)
            {
                if ((uint)track.BoneIndex >= (uint)skeleton.Bones.Count)
                {
                    notices.Add($"Clip '{clip.Name}' has a track for bone {track.BoneIndex} beyond {skeleton.Bones.Count} bones; skipped.");
                    continue;
                }

                AddVec3Channel(track.TranslationKeys, "translation", PoeToGltfAxes);
                AddQuatChannel(track.RotationKeys);
                AddVec3Channel(track.ScaleKeys, "scale", ConvertScalePoeToGltf);

                void AddVec3Channel(IReadOnlyList<AstVec3Keyframe> keys, string path, Func<Vector3, Vector3> convert)
                {
                    var times = new List<float>();
                    var values = new List<Vector3>();
                    foreach (AstVec3Keyframe k in keys)
                    {
                        float time = k.Frame / fps;
                        if (!float.IsFinite(time) || time < 0f || (times.Count > 0 && time <= times[^1]))
                        {
                            droppedKeys++;
                            continue;
                        }

                        if (!IsFinite(k.Value))
                        {
                            throw new InvalidDataException(
                                $"Clip '{clip.Name}' bone {track.BoneIndex} has a non-finite '{path}' keyframe value at frame {k.Frame}.");
                        }

                        times.Add(time);
                        values.Add(convert(k.Value));
                    }

                    if (times.Count > 0)
                    {
                        if (!seenTargets.Add((track.BoneIndex, path)))
                        {
                            throw new InvalidDataException(
                                $"Clip '{clip.Name}' has duplicate '{path}' animation channels targeting bone {track.BoneIndex}.");
                        }

                        int input = AddTimes(bin, accessors, bufferViews, times);
                        int output = AddVec3(bin, accessors, bufferViews, values.ToArray(), withBounds: false, vertexData: false);
                        AddChannel(input, output, path);
                    }
                }

                void AddQuatChannel(IReadOnlyList<AstQuatKeyframe> keys)
                {
                    var times = new List<float>();
                    var values = new List<float>();
                    foreach (AstQuatKeyframe k in keys)
                    {
                        float time = k.Frame / fps;
                        if (!float.IsFinite(time) || time < 0f || (times.Count > 0 && time <= times[^1]))
                        {
                            droppedKeys++;
                            continue;
                        }

                        if (!IsFinite(k.Value))
                        {
                            throw new InvalidDataException(
                                $"Clip '{clip.Name}' bone {track.BoneIndex} has a non-finite 'rotation' keyframe value at frame {k.Frame}.");
                        }

                        Quaternion q = ConvertQuaternionPoeToGltf(k.Value);
                        times.Add(time);
                        values.AddRange([q.X, q.Y, q.Z, q.W]);
                    }

                    if (times.Count > 0)
                    {
                        if (!seenTargets.Add((track.BoneIndex, "rotation")))
                        {
                            throw new InvalidDataException(
                                $"Clip '{clip.Name}' has duplicate 'rotation' animation channels targeting bone {track.BoneIndex}.");
                        }

                        int input = AddTimes(bin, accessors, bufferViews, times);
                        int view = bin.AddView(bufferViews, FloatsToLittleEndianBytes(values.ToArray()), target: null);
                        accessors.Add(new JsonObject { ["bufferView"] = view, ["componentType"] = 5126, ["count"] = times.Count, ["type"] = "VEC4" });
                        AddChannel(input, accessors.Count - 1, "rotation");
                    }
                }

                void AddChannel(int input, int output, string path)
                {
                    samplers.Add(new JsonObject { ["input"] = input, ["output"] = output, ["interpolation"] = "LINEAR" });
                    channels.Add(new JsonObject
                    {
                        ["sampler"] = samplers.Count - 1,
                        ["target"] = new JsonObject { ["node"] = track.BoneIndex, ["path"] = path },
                    });
                }
            }

            if (channels.Count == 0)
            {
                notices.Add($"Clip '{clip.Name}' has no keyframes; skipped.");
                continue;
            }

            animations.Add(new JsonObject
            {
                ["name"] = clip.Name,
                ["samplers"] = samplers,
                ["channels"] = channels,
                ["extras"] = new JsonObject { ["poe_fps"] = clip.Fps, ["poe_playback"] = ((char)clip.Playback).ToString() },
            });
        }

        if (droppedKeys > 0)
        {
            notices.Add($"{droppedKeys} keyframe(s) with a non-increasing time were dropped.");
        }
    }

    private static int AddTimes(BinBuilder bin, JsonArray accessors, JsonArray bufferViews, List<float> times)
    {
        int view = bin.AddView(bufferViews, FloatsToLittleEndianBytes(times.ToArray()), target: null);
        accessors.Add(new JsonObject
        {
            ["bufferView"] = view,
            ["componentType"] = 5126,
            ["count"] = times.Count,
            ["type"] = "SCALAR",
            ["min"] = Arr(times[0]),
            ["max"] = Arr(times[^1]),
        });
        return accessors.Count - 1;
    }

    private static int AddVec3(BinBuilder bin, JsonArray accessors, JsonArray bufferViews, Vector3[] values, bool withBounds, bool vertexData)
    {
        float[] flat = new float[values.Length * 3];
        for (int i = 0; i < values.Length; i++)
        {
            flat[i * 3] = values[i].X;
            flat[(i * 3) + 1] = values[i].Y;
            flat[(i * 3) + 2] = values[i].Z;
        }

        int view = bin.AddView(bufferViews, FloatsToLittleEndianBytes(flat), target: vertexData ? 34962 : null);
        var acc = new JsonObject { ["bufferView"] = view, ["componentType"] = 5126, ["count"] = values.Length, ["type"] = "VEC3" };
        if (withBounds)
        {
            Vector3 min = new(float.MaxValue), max = new(float.MinValue);
            foreach (Vector3 v in values)
            {
                min = Vector3.Min(min, v);
                max = Vector3.Max(max, v);
            }

            acc["min"] = Arr(min.X, min.Y, min.Z);
            acc["max"] = Arr(max.X, max.Y, max.Z);
        }

        accessors.Add(acc);
        return accessors.Count - 1;
    }

    private static int AddVec2(BinBuilder bin, JsonArray accessors, JsonArray bufferViews, Vector2[] values)
    {
        float[] flat = new float[values.Length * 2];
        for (int i = 0; i < values.Length; i++)
        {
            flat[i * 2] = values[i].X;
            flat[(i * 2) + 1] = values[i].Y;
        }

        int view = bin.AddView(bufferViews, FloatsToLittleEndianBytes(flat), target: 34962);
        accessors.Add(new JsonObject { ["bufferView"] = view, ["componentType"] = 5126, ["count"] = values.Length, ["type"] = "VEC2" });
        return accessors.Count - 1;
    }

    private static int AddBytes(BinBuilder bin, JsonArray accessors, JsonArray bufferViews, byte[] data, int count, bool normalized)
    {
        int view = bin.AddView(bufferViews, data, target: 34962);
        var acc = new JsonObject { ["bufferView"] = view, ["componentType"] = 5121, ["count"] = count, ["type"] = "VEC4" };
        if (normalized)
        {
            acc["normalized"] = true;
        }

        accessors.Add(acc);
        return accessors.Count - 1;
    }

    private static int AddIndices(BinBuilder bin, JsonArray accessors, JsonArray bufferViews, uint[] indices, int vertexCount)
    {
        byte[] data;
        int componentType;
        if (vertexCount <= ushort.MaxValue)
        {
            data = new byte[indices.Length * 2];
            for (int i = 0; i < indices.Length; i++)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(i * 2), (ushort)indices[i]);
            }

            componentType = 5123;
        }
        else
        {
            data = new byte[indices.Length * 4];
            for (int i = 0; i < indices.Length; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(i * 4), indices[i]);
            }

            componentType = 5125;
        }

        int view = bin.AddView(bufferViews, data, target: 34963);
        accessors.Add(new JsonObject { ["bufferView"] = view, ["componentType"] = componentType, ["count"] = indices.Length, ["type"] = "SCALAR" });
        return accessors.Count - 1;
    }

    private static JsonArray Arr(params float[] values) => new([.. values.Select(v => (JsonNode)v)]);

    private static bool IsFinite(Vector2 v) => float.IsFinite(v.X) && float.IsFinite(v.Y);

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static bool IsFinite(Quaternion q) =>
        float.IsFinite(q.X) && float.IsFinite(q.Y) && float.IsFinite(q.Z) && float.IsFinite(q.W);

    private static bool IsFinite(Matrix4x4 m) =>
        float.IsFinite(m.M11) && float.IsFinite(m.M12) && float.IsFinite(m.M13) && float.IsFinite(m.M14) &&
        float.IsFinite(m.M21) && float.IsFinite(m.M22) && float.IsFinite(m.M23) && float.IsFinite(m.M24) &&
        float.IsFinite(m.M31) && float.IsFinite(m.M32) && float.IsFinite(m.M33) && float.IsFinite(m.M34) &&
        float.IsFinite(m.M41) && float.IsFinite(m.M42) && float.IsFinite(m.M43) && float.IsFinite(m.M44);

    private static bool TryDecomposeTrsExact(Matrix4x4 local, out Vector3 scale, out Quaternion rotation, out Vector3 translation)
    {
        scale = default;
        rotation = default;
        translation = default;

        if (!IsFinite(local))
        {
            return false;
        }

        // glTF 2.0 §3.7.3.1 requires affine TRS matrices (last column [0, 0, 0, 1]).
        if (MathF.Abs(local.M14) > 1e-4f || MathF.Abs(local.M24) > 1e-4f ||
            MathF.Abs(local.M34) > 1e-4f || MathF.Abs(local.M44 - 1f) > 1e-4f)
        {
            return false;
        }

        Matrix4x4 affine = local;
        affine.M14 = 0f;
        affine.M24 = 0f;
        affine.M34 = 0f;
        affine.M44 = 1f;

        if (!Matrix4x4.Decompose(affine, out Vector3 s, out Quaternion r, out Vector3 t) ||
            !IsFinite(s) || !IsFinite(r) || !IsFinite(t) || r.LengthSquared() <= 1e-12f)
        {
            return false;
        }

        r = Quaternion.Normalize(r);
        Matrix4x4 rebuilt = Matrix4x4.CreateScale(s) * Matrix4x4.CreateFromQuaternion(r) * Matrix4x4.CreateTranslation(t);
        Span<float> orig = stackalloc float[16];
        Span<float> check = stackalloc float[16];
        CopyMatrix(affine, orig);
        CopyMatrix(rebuilt, check);

        float maxLinear = 1f;
        for (int i = 0; i < 12; i++)
        {
            if (i % 4 != 3)
            {
                maxLinear = MathF.Max(maxLinear, MathF.Abs(orig[i]));
            }
        }

        float maxTrans = MathF.Max(1f, MathF.Max(MathF.Abs(orig[12]), MathF.Max(MathF.Abs(orig[13]), MathF.Abs(orig[14]))));
        float linearTol = 1e-3f * maxLinear;
        float transTol = 1e-3f * maxTrans;
        for (int i = 0; i < 16; i++)
        {
            float tol = i is 12 or 13 or 14 ? transTol : linearTol;
            if (!float.IsFinite(check[i]) || MathF.Abs(check[i] - orig[i]) > tol)
            {
                return false;
            }
        }

        scale = s;
        rotation = r;
        translation = t;
        return true;
    }

    private static void CopyMatrix(Matrix4x4 m, Span<float> dst)
    {
        // System.Numerics row-vector layout written row by row is glTF's column-major column-vector layout.
        dst[0] = m.M11; dst[1] = m.M12; dst[2] = m.M13; dst[3] = m.M14;
        dst[4] = m.M21; dst[5] = m.M22; dst[6] = m.M23; dst[7] = m.M24;
        dst[8] = m.M31; dst[9] = m.M32; dst[10] = m.M33; dst[11] = m.M34;
        dst[12] = m.M41; dst[13] = m.M42; dst[14] = m.M43; dst[15] = m.M44;
    }

    private static byte[] FloatsToLittleEndianBytes(float[] values)
    {
        byte[] data = new byte[values.Length * 4];
        for (int i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(i * 4), values[i]);
        }

        return data;
    }

    private static byte[] WriteGlb(JsonObject root, byte[] bin)
    {
        byte[] json = Encoding.UTF8.GetBytes(root.ToJsonString(new JsonSerializerOptions { WriteIndented = false }));
        int jsonPadded = (json.Length + 3) & ~3;
        int binPadded = (bin.Length + 3) & ~3;
        int total = 12 + 8 + jsonPadded + 8 + binPadded;
        byte[] glb = new byte[total];
        Span<byte> o = glb;
        BinaryPrimitives.WriteUInt32LittleEndian(o, 0x46546C67); // "glTF"
        BinaryPrimitives.WriteUInt32LittleEndian(o[4..], 2);
        BinaryPrimitives.WriteUInt32LittleEndian(o[8..], (uint)total);
        BinaryPrimitives.WriteUInt32LittleEndian(o[12..], (uint)jsonPadded);
        BinaryPrimitives.WriteUInt32LittleEndian(o[16..], 0x4E4F534A); // "JSON"
        json.CopyTo(o[20..]);
        o.Slice(20 + json.Length, jsonPadded - json.Length).Fill((byte)' ');
        int binStart = 20 + jsonPadded;
        BinaryPrimitives.WriteUInt32LittleEndian(o[binStart..], (uint)binPadded);
        BinaryPrimitives.WriteUInt32LittleEndian(o[(binStart + 4)..], 0x004E4942); // "BIN\0"
        bin.CopyTo(o[(binStart + 8)..]);
        return glb;
    }

    private sealed class BinBuilder
    {
        private readonly List<byte> _bytes = [];

        public int Length => (_bytes.Count + 3) & ~3;

        public int AddView(JsonArray bufferViews, byte[] data, int? target)
        {
            Pad();
            var view = new JsonObject { ["buffer"] = 0, ["byteOffset"] = _bytes.Count, ["byteLength"] = data.Length };
            if (target is int t)
            {
                view["target"] = t;
            }

            _bytes.AddRange(data);
            bufferViews.Add(view);
            return bufferViews.Count - 1;
        }

        public byte[] ToArray()
        {
            Pad();
            return [.. _bytes];
        }

        private void Pad()
        {
            while (_bytes.Count % 4 != 0)
            {
                _bytes.Add(0);
            }
        }
    }
}
