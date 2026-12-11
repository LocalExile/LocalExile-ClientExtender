using System.Numerics;
using System.Text.Json.Nodes;
using LocalExile.Client.AssetPipeline.Dds;
using LocalExile.Client.AssetPipeline.Mesh;
using Xunit;
using Xunit.Abstractions;

namespace LocalExile.Client.AssetPipeline.Tests;

public sealed class PoeToGlbExportTests(ITestOutputHelper output)
{
    private static (byte[] Smd, byte[] Ast) BuildSkinnedQuad()
    {
        PoeVertex V(float x, float y, float u, float v, byte b0, byte w0, byte b1, byte w1) =>
            new(new Vector3(x, y, 0f), new Vector3(0f, 0f, 1f), new Vector3(1f, 0f, 0f), 1f, new Vector2(u, v), b0, w0, b1, w1);
        var vertices = new[]
        {
            V(0f, 0f, 0f, 0f, 0, 255, 0, 0),
            V(10f, 0f, 1f, 0f, 0, 128, 1, 127),
            V(10f, 10f, 1f, 1f, 1, 255, 0, 0),
            V(0f, 10f, 0f, 1f, 0, 200, 1, 55),
        };
        uint[] indices = [0, 1, 2, 0, 2, 3];
        var shapes = new[] { new PoeShapeRange("bodyShape", 0, 3), new PoeShapeRange("capeShape", 3, 3) };
        byte[] smd = PoeSmdWriter.Write(vertices, indices, shapes).SmdBytes;

        var bones = new[]
        {
            new AstBone("root", -1, Matrix4x4.Identity),
            new AstBone("tip", 0, Matrix4x4.CreateFromQuaternion(Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.3f)) * Matrix4x4.CreateTranslation(10f, 0f, 2f)),
        };
        var track = new AstBoneTrack(
            1,
            [new AstVec3Keyframe(0f, Vector3.One), new AstVec3Keyframe(10f, Vector3.One)],
            [new AstQuatKeyframe(0f, Quaternion.Identity), new AstQuatKeyframe(10f, Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.5f))],
            [new AstVec3Keyframe(0f, new Vector3(10f, 0f, 2f)), new AstVec3Keyframe(10f, new Vector3(10f, 5f, 2f))]);
        byte[] ast = PoeAstWriter.WriteV7(bones, [new AstAnimationClip("wave", 30, (byte)'l', [track])]);
        return (smd, ast);
    }

    private static string WriteTemp(byte[] smd, byte[] ast)
    {
        string dir = Path.Combine(Path.GetTempPath(), "lece-export-glb-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "rig_test.smd"), smd);
        File.WriteAllBytes(Path.Combine(dir, "rig.ast"), ast);
        return dir;
    }

    [Fact]
    public void Export_SkinnedSmd_WritesSkinShapesAndClips()
    {
        (byte[] smd, byte[] ast) = BuildSkinnedQuad();
        var mesh = PoeGlbMeshInput.FromSmd(PoeSmdWriter.Read(smd), [null, null]);
        PoeGlbExportResult result = PoeToGlbExporter.Export(mesh, PoeAstWriter.Read(ast));

        GlbScene scene = GlbParser.Parse(result.Glb);
        Assert.Equal(2, scene.Primitives.Count);
        Assert.Equal(["body", "cape"], scene.Primitives.Select(p => scene.Materials[p.MaterialIndex].Name));
        Assert.All(scene.Primitives, p => Assert.Equal(3, p.Positions.Length));
        Assert.All(scene.Primitives, p => Assert.NotNull(p.SkinInfluences));
        GlbSkin skin = Assert.Single(scene.Skins!);
        Assert.Equal(2, skin.JointNodeIndices.Count);
        GlbAnimationClip clip = Assert.Single(scene.Animations!);
        Assert.Equal("wave", clip.Name);
    }

    [Fact]
    public void Export_WithoutSkeleton_SaysSo()
    {
        (byte[] smd, _) = BuildSkinnedQuad();
        var mesh = PoeGlbMeshInput.FromSmd(PoeSmdWriter.Read(smd), [null, null]);
        PoeGlbExportResult result = PoeToGlbExporter.Export(mesh);

        Assert.Contains(result.Notices, n => n.Contains("No skeleton", StringComparison.Ordinal));
        Assert.Empty(GlbParser.Parse(result.Glb).Skins ?? []);
    }

    [Fact]
    public void SmdRead_ReportsLodCountAndRejectsMissingLod()
    {
        (byte[] smd, _) = BuildSkinnedQuad();
        Assert.Equal(1, PoeSmdWriter.Read(smd).LodCount);
        ArgumentOutOfRangeException ex = Assert.Throws<ArgumentOutOfRangeException>(() => PoeSmdWriter.Read(smd, lod: 1));
        Assert.Contains("1 LOD level(s)", ex.Message, StringComparison.Ordinal);
    }

    private static JsonNode GlbJson(byte[] glb)
    {
        int length = BitConverter.ToInt32(glb, 12);
        return JsonNode.Parse(glb.AsSpan(20, length))!;
    }

    private static PoeGlbMeshInput Triangle(bool skinned) => new(
        [Vector3.Zero, new Vector3(1f, 0f, 0f), new Vector3(0f, 1f, 0f)],
        [-Vector3.UnitZ, -Vector3.UnitZ, -Vector3.UnitZ],
        [Vector2.Zero, Vector2.UnitX, Vector2.UnitY],
        [0, 2, 1],
        [new PoeGlbShape("triShape", "Art/a.mat", 0, 3)],
        skinned ? [(0, 0, 0, 0), (0, 0, 0, 0), (0, 0, 0, 0)] : null,
        skinned ? [(255, 0, 0, 0), (255, 0, 0, 0), (255, 0, 0, 0)] : null);

    [Fact]
    public void Export_MapsPoeAxesToGltfAndKeepsWindingWithNormals()
    {
        Assert.Equal(new Vector3(0f, 0f, -1f), PoeToGlbExporter.PoeToGltfAxes(Vector3.UnitX));
        Assert.Equal(new Vector3(0f, 1f, 0f), PoeToGlbExporter.PoeToGltfAxes(-Vector3.UnitZ)); // PoE up (-Z) is glTF up (+Y)

        GlbPrimitive prim = Assert.Single(GlbParser.Parse(PoeToGlbExporter.Export(Triangle(false)).Glb).Primitives);
        Assert.Equal(new Vector3(0f, 1f, 0f), prim.Normals[0]);
        Vector3 a = prim.Positions[(int)prim.Indices[0]], b = prim.Positions[(int)prim.Indices[1]], c = prim.Positions[(int)prim.Indices[2]];
        // PoE triangle (0,2,1) faces its -Z normal; the axis change is a rotation, so the glTF face still faces its normal.
        Assert.True(Vector3.Dot(Vector3.Cross(b - a, c - a), prim.Normals[0]) > 0f);
    }

    [Fact]
    public void ConvertQuaternion_RotatesTheSameWayInBothAxisSystems()
    {
        Quaternion poe = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2f);
        Quaternion gltf = PoeToGlbExporter.ConvertQuaternionPoeToGltf(poe);
        Vector3 v = new(1f, 2f, 3f);
        Vector3 expected = PoeToGlbExporter.PoeToGltfAxes(Vector3.Transform(v, poe));
        Vector3 actual = Vector3.Transform(PoeToGlbExporter.PoeToGltfAxes(v), gltf);
        Assert.True(Vector3.Distance(expected, actual) < 1e-5f, $"{expected} vs {actual}");
    }

    [Fact]
    public void Export_StaticMeshWithSkeleton_SaysSkeletonIsDropped()
    {
        var skel = new AstSkeleton(7, [new AstBone("root", -1, Matrix4x4.Identity)], [], 0, 0);
        PoeGlbExportResult result = PoeToGlbExporter.Export(Triangle(false), skel);
        Assert.Contains(result.Notices, n => n.Contains("no skin weights", StringComparison.Ordinal));
    }

    [Fact]
    public void Export_SkinSkeletonIsSetOnlyForASingleRoot()
    {
        var oneRoot = new AstSkeleton(7, [new AstBone("root", -1, Matrix4x4.Identity), new AstBone("child", 0, Matrix4x4.Identity)], [], 0, 0);
        var twoRoots = new AstSkeleton(7, [new AstBone("a", -1, Matrix4x4.Identity), new AstBone("b", -1, Matrix4x4.Identity)], [], 0, 0);

        Assert.Equal(0, (int)GlbJson(PoeToGlbExporter.Export(Triangle(true), oneRoot).Glb)["skins"]![0]!["skeleton"]!);
        Assert.Null(GlbJson(PoeToGlbExporter.Export(Triangle(true), twoRoots).Glb)["skins"]![0]!["skeleton"]);
    }

    [Fact]
    public void Export_NonTrsBoneMatrix_IsRejectedWithoutEmittingInvalidNodeMatrix()
    {
        // Both strong shear (M21 = 0.8f), moderate shear (M21 = 0.1f, which .NET Matrix4x4.Decompose silently accepts with error),
        // and projective matrices (M14 = 0.5f) violate glTF 2.0 §3.7.3.1 (NODE_MATRIX_NON_TRS) and must throw InvalidDataException.
        foreach (Matrix4x4 bad in new[]
        {
            Matrix4x4.Identity with { M21 = 0.8f },
            Matrix4x4.Identity with { M21 = 0.1f },
            Matrix4x4.Identity with { M21 = 0.1f, M41 = 200f },
            Matrix4x4.Identity with { M14 = 0.5f },
            Matrix4x4.CreateScale(1e-14f, 1e-14f, 1e-14f), // near-singular scale where Matrix4x4.Invert overflows to Infinity
        })
        {
            var skel = new AstSkeleton(7, [new AstBone("root", -1, Matrix4x4.Identity), new AstBone("flat", 0, bad)], [], 0, 0);
            InvalidDataException ex = Assert.Throws<InvalidDataException>(() => PoeToGlbExporter.Export(Triangle(true), skel));
            Assert.Contains("'flat'", ex.Message, StringComparison.Ordinal);
        }

        // Valid negative-scale reflection TRS still decomposes accurately and exports without error.
        Matrix4x4 reflected = Matrix4x4.CreateScale(-1f, 1f, 1f) * Matrix4x4.CreateTranslation(2f, 3f, 4f);
        var reflectedSkel = new AstSkeleton(7, [new AstBone("root", -1, Matrix4x4.Identity), new AstBone("mirror", 0, reflected)], [], 0, 0);
        JsonNode node = GlbJson(PoeToGlbExporter.Export(Triangle(true), reflectedSkel).Glb)["nodes"]![1]!;
        Assert.NotNull(node["translation"]);
        Assert.NotNull(node["rotation"]);
        Assert.NotNull(node["scale"]);
        Assert.Null(node["matrix"]);
    }

    [Fact]
    public void Export_GuardsZeroAndNonFiniteInputsDuplicateChannelsAndBoneWeightCounts()
    {
        // Zero and non-finite quaternions sanitize to Identity rather than NaN.
        Assert.Equal(Quaternion.Identity, PoeToGlbExporter.ConvertQuaternionPoeToGltf(default));
        Assert.Equal(Quaternion.Identity, PoeToGlbExporter.ConvertQuaternionPoeToGltf(new Quaternion(float.NaN, 0f, 0f, 1f)));

        // Non-finite positions or UVs throw InvalidDataException.
        PoeGlbMeshInput badPos = Triangle(false) with { Positions = [new Vector3(float.NaN, 0f, 0f), Vector3.UnitX, Vector3.UnitY] };
        Assert.Throws<InvalidDataException>(() => PoeToGlbExporter.Export(badPos));

        PoeGlbMeshInput badUv = Triangle(false) with { Uvs = [new Vector2(float.PositiveInfinity, 0f), Vector2.UnitX, Vector2.UnitY] };
        Assert.Throws<InvalidDataException>(() => PoeToGlbExporter.Export(badUv));

        // Mismatched Bones / Weights count throws InvalidDataException instead of IndexOutOfRangeException.
        var skel = new AstSkeleton(7, [new AstBone("root", -1, Matrix4x4.Identity)], [], 0, 0);
        PoeGlbMeshInput shortBones = Triangle(true) with { Bones = [(0, 0, 0, 0)] };
        Assert.Throws<InvalidDataException>(() => PoeToGlbExporter.Export(shortBones, skel));

        // Non-finite keyframe value throws InvalidDataException.
        var nanTrack = new AstBoneTrack(0, [], [], [new AstVec3Keyframe(0f, new Vector3(float.NaN, 0f, 0f))]);
        var nanSkel = skel with { Animations = [new AstAnimationClip("nan", 30, (byte)'l', [nanTrack])] };
        Assert.Throws<InvalidDataException>(() => PoeToGlbExporter.Export(Triangle(true), nanSkel));

        // Duplicate (node, path) animation channels throw InvalidDataException instead of producing ANIMATION_DUPLICATE_TARGETS.
        var t1 = new AstBoneTrack(0, [], [new AstQuatKeyframe(0f, Quaternion.Identity)], []);
        var t2 = new AstBoneTrack(0, [], [new AstQuatKeyframe(1f, Quaternion.Identity)], []);
        var dupSkel = skel with { Animations = [new AstAnimationClip("dup", 30, (byte)'l', [t1, t2])] };
        InvalidDataException dupEx = Assert.Throws<InvalidDataException>(() => PoeToGlbExporter.Export(Triangle(true), dupSkel));
        Assert.Contains("duplicate 'rotation'", dupEx.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Export_DeduplicatesSharedMaterialTextureAndStripsShapeSuffixCaseInsensitively()
    {
        var mesh = new PoeGlbMeshInput(
            [Vector3.Zero, Vector3.UnitX, Vector3.UnitY, new Vector3(1f, 1f, 0f)],
            [-Vector3.UnitZ, -Vector3.UnitZ, -Vector3.UnitZ, -Vector3.UnitZ],
            [Vector2.Zero, Vector2.UnitX, Vector2.UnitY, Vector2.One],
            [0, 2, 1, 1, 2, 3],
            [
                new PoeGlbShape("bodyshape", "Art/shared.mat", 0, 3),
                new PoeGlbShape("trimSHAPE", "Art/shared.mat", 3, 3),
            ]);
        var pngs = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["Art/shared.mat"] = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A],
        };

        JsonNode glb = GlbJson(PoeToGlbExporter.Export(mesh, null, pngs).Glb);
        Assert.Equal(["body", "trim"], glb["materials"]!.AsArray().Select(m => (string)m!["name"]!));
        // Two materials share the same single embedded PNG image & texture.
        Assert.Single(glb["images"]!.AsArray());
        Assert.Single(glb["textures"]!.AsArray());
        Assert.Equal(0, (int)glb["materials"]![0]!["pbrMetallicRoughness"]!["baseColorTexture"]!["index"]!);
        Assert.Equal(0, (int)glb["materials"]![1]!["pbrMetallicRoughness"]!["baseColorTexture"]!["index"]!);
    }

    [Fact]
    public void Load_HandlesBackslashPathsCaseInsensitiveVirtualTreeAndTrailingCommaMatJson()
    {
        (byte[] smd, _) = BuildSkinnedQuad();
        string root = Path.Combine(Path.GetTempPath(), "lece-export-glb-linux-" + Guid.NewGuid().ToString("N"));
        // Lowercase directory/files on disk (as extracted by Bundles2Reader) referenced with mixed-case backslash paths in .sm/.mat.
        string art = Path.Combine(root, "art", "test");
        Directory.CreateDirectory(art);
        try
        {
            byte[] pixels = [255, 0, 0, 255, 255, 0, 0, 255, 255, 0, 0, 255, 255, 0, 0, 255];
            File.WriteAllBytes(Path.Combine(art, "albedo.dds"), DdsTextureConverter.ConvertFromRgba(new RgbaImage(2, 2, pixels), PoeDdsFormat.Rgba8, generateMipmaps: false).DdsBytes);
            File.WriteAllText(Path.Combine(art, "mat.mat"), """
            {
              "version": 4,
              "graphinstances": [
                {
                  "custom_parameters": [
                    { "name": "base_color_texture", "parameters": [ { "path": "Art\\Test\\Albedo.dds", }, ], },
                  ],
                },
              ],
            }
            """);
            File.WriteAllBytes(Path.Combine(art, "rig.smd"), smd);
            File.WriteAllText(Path.Combine(art, "rig.sm"), "version 7\nSkinnedMeshData \"Art\\Test\\Rig.smd\"\nMaterials 1\n\t\"Art\\Test\\Mat.mat\" 2\n");

            PoeGlbSource viaSmd = PoeGlbSourceLoader.Load(Path.Combine(art, "rig.smd"), smPath: Path.Combine(art, "rig.sm"), root: root);
            Assert.Single(viaSmd.BaseColorPngByMaterial);

            PoeGlbSource viaSm = PoeGlbSourceLoader.Load(Path.Combine(art, "rig.sm"), root: root);
            Assert.Single(viaSm.BaseColorPngByMaterial);

            // Truncated Materials N block throws InvalidDataException instead of silently truncating.
            Assert.Throws<InvalidDataException>(() => PoeGlbSourceLoader.ReadSm("version 7\nMaterials 2\n\t\"Art/a.mat\" 1\n"u8.ToArray()));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void PoeFmtMeshAndPoeSmdMesh_PreservePositionalDeconstructArityWithLodCountProperty()
    {
        (byte[] smdBytes, _) = BuildSkinnedQuad();
        PoeSmdMesh smd = PoeSmdWriter.Read(smdBytes);
        var (sVer, sLodVer, sFlags, sBounds, sVerts, sIndices, sShapes) = smd;
        Assert.Equal(smd.Version, sVer);
        Assert.Equal(1, smd.LodCount);
        Assert.NotEmpty(sShapes);
        _ = (sLodVer, sFlags, sBounds, sVerts, sIndices);

        var fmtVerts = new[] { new PoeFmtVertex(Vector3.Zero, -Vector3.UnitZ, Vector3.UnitX, 1f, Vector2.Zero), new PoeFmtVertex(Vector3.UnitX, -Vector3.UnitZ, Vector3.UnitX, 1f, Vector2.UnitX), new PoeFmtVertex(Vector3.UnitY, -Vector3.UnitZ, Vector3.UnitX, 1f, Vector2.UnitY) };
        byte[] fmtBytes = PoeFmtWriter.Write(fmtVerts, [0u, 1u, 2u], [new PoeFmtShape("s", "Art/a.mat", 0, 3)]).FmtBytes;
        PoeFmtMesh fmt = PoeFmtWriter.Read(fmtBytes);
        var (fVer, fLodVer, fFlags, fBounds, fVerts, fIndices, fShapes, fAtts) = fmt;
        Assert.Equal(fmt.Version, fVer);
        Assert.Equal(1, fmt.LodCount);
        Assert.NotEmpty(fShapes);
        _ = (fLodVer, fFlags, fBounds, fVerts, fIndices, fAtts);
    }

    [Fact]
    public void Export_TextureWithTransparency_UsesAlphaMask()
    {
        var png = new Dictionary<string, byte[]> { ["Art/a.mat"] = [0x89, 0x50, 0x4E, 0x47] };
        JsonNode masked = GlbJson(PoeToGlbExporter.Export(Triangle(false), null, png, new HashSet<string> { "Art/a.mat" }).Glb);
        JsonNode opaque = GlbJson(PoeToGlbExporter.Export(Triangle(false), null, png).Glb);
        Assert.Equal("MASK", (string?)masked["materials"]![0]!["alphaMode"]);
        Assert.Null(opaque["materials"]![0]!["alphaMode"]);
    }

    [Fact]
    public void Load_AlphaMaskOnlyForNonOpaqueMaterialWithCutoutTexels()
    {
        (byte[] smd, _) = BuildSkinnedQuad();
        string root = Path.Combine(Path.GetTempPath(), "lece-export-glb-" + Guid.NewGuid().ToString("N"));
        string art = Path.Combine(root, "Art", "Test");
        Directory.CreateDirectory(art);
        try
        {
            // 2x2 texture: one texel at alpha 0 (cut out), one at 250 (DXT5 noise on an opaque material).
            byte[] pixels = [255, 0, 0, 0, 255, 0, 0, 250, 255, 0, 0, 255, 255, 0, 0, 255];
            File.WriteAllBytes(Path.Combine(art, "c.dds"), DdsTextureConverter.ConvertFromRgba(new RgbaImage(2, 2, pixels), PoeDdsFormat.Rgba8, generateMipmaps: false).DdsBytes);
            byte[] noisy = [255, 0, 0, 250, 255, 0, 0, 255, 255, 0, 0, 255, 255, 0, 0, 255];
            File.WriteAllBytes(Path.Combine(art, "n.dds"), DdsTextureConverter.ConvertFromRgba(new RgbaImage(2, 2, noisy), PoeDdsFormat.Rgba8, generateMipmaps: false).DdsBytes);
            string Mat(string dds, string? blend) =>
                "{\"version\":4," + (blend is null ? string.Empty : "\"defaultgraph\":{\"version\":3,\"overriden_blend_mode\":\"" + blend + "\"},")
                + "\"graphinstances\":[{\"custom_parameters\":[{\"name\":\"base_color_texture\",\"parameters\":[{\"path\":\"Art/Test/" + dds + "\"}]}]}]}";
            File.WriteAllText(Path.Combine(art, "opaque.mat"), Mat("c.dds", "Opaque"));
            File.WriteAllText(Path.Combine(art, "cutout.mat"), Mat("c.dds", null));
            File.WriteAllText(Path.Combine(art, "noisy.mat"), Mat("n.dds", null));
            File.WriteAllBytes(Path.Combine(art, "rig.smd"), smd);

            IReadOnlySet<string> Masked(string mat)
            {
                File.WriteAllText(Path.Combine(art, "rig.sm"), $"version 7\nSkinnedMeshData \"Art/Test/rig.smd\"\nMaterials 1\n\t\"Art/Test/{mat}\" 2\n");
                PoeGlbSource source = PoeGlbSourceLoader.Load(Path.Combine(art, "rig.sm"));
                Assert.Single(source.BaseColorPngByMaterial);
                return source.AlphaMaskMaterials!;
            }

            Assert.Empty(Masked("opaque.mat"));
            Assert.Equal(["Art/Test/cutout.mat"], Masked("cutout.mat"));
            Assert.Empty(Masked("noisy.mat"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Load_SmForAnotherSmd_Throws()
    {
        (byte[] smd, _) = BuildSkinnedQuad();
        string root = Path.Combine(Path.GetTempPath(), "lece-export-glb-" + Guid.NewGuid().ToString("N"));
        string art = Path.Combine(root, "Art", "Test");
        Directory.CreateDirectory(art);
        try
        {
            File.WriteAllBytes(Path.Combine(art, "rig.smd"), smd);
            File.WriteAllText(Path.Combine(art, "other.sm"), "version 7\nSkinnedMeshData \"Art/Test/other.smd\"\nMaterials 1\n\t\"Art/Test/x.mat\" 2\n");
            var ex = Assert.Throws<InvalidDataException>(() =>
                PoeGlbSourceLoader.Load(Path.Combine(art, "rig.smd"), smPath: Path.Combine(art, "other.sm")));
            Assert.Contains("Art/Test/other.smd", ex.Message, StringComparison.Ordinal);

            // --in already an .sm: an extra --sm is ignored, and the user is told so.
            File.WriteAllText(Path.Combine(art, "rig.sm"), "version 7\nSkinnedMeshData \"Art/Test/rig.smd\"\nMaterials 1\n\t\"Art/Test/x.mat\" 2\n");
            PoeGlbSource source = PoeGlbSourceLoader.Load(Path.Combine(art, "rig.sm"), smPath: Path.Combine(art, "other.sm"));
            Assert.Contains(source.Notices, n => n.Contains("ignored", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Load_BareSmd_UsesTheSiblingSmThatNamesIt_AndExportWiresTheTexture()
    {
        (byte[] smd, _) = BuildSkinnedQuad();
        string root = Path.Combine(Path.GetTempPath(), "lece-export-glb-" + Guid.NewGuid().ToString("N"));
        string art = Path.Combine(root, "Art", "Test");
        Directory.CreateDirectory(art);
        try
        {
            byte[] pixels = [200, 50, 20, 255, 200, 50, 20, 255, 200, 50, 20, 255, 200, 50, 20, 255];
            File.WriteAllBytes(Path.Combine(art, "c.dds"), DdsTextureConverter.ConvertFromRgba(new RgbaImage(2, 2, pixels), PoeDdsFormat.Rgba8, generateMipmaps: false).DdsBytes);
            // UTF-16 with BOM and the stock AlbedoTransparency_TEX name, as in stock monster .mat files.
            File.WriteAllBytes(Path.Combine(art, "c.mat"), System.Text.Encoding.Unicode.GetPreamble().Concat(System.Text.Encoding.Unicode.GetBytes(
                "{\"version\":4,\"graphinstances\":[{\"custom_parameters\":[{\"name\":\"AlbedoTransparency_TEX\",\"parameters\":[{\"path\":\"Art/Test/c.dds\"}]}]}]}")).ToArray());
            File.WriteAllBytes(Path.Combine(art, "rig.smd"), smd);
            File.WriteAllText(Path.Combine(art, "other.sm"), "version 7\nSkinnedMeshData \"Art/Test/other.smd\"\nMaterials 1\n\t\"Art/Test/x.mat\" 2\n");
            File.WriteAllText(Path.Combine(art, "Rig.sm"), "version 7\nSkinnedMeshData \"Art/Test/RIG.smd\"\nMaterials 1\n\t\"Art/Test/c.mat\" 2\n");
            // Not owners: a broken .sm (skipped with a notice) and one naming a same-named .smd in another folder.
            File.WriteAllText(Path.Combine(art, "bad.sm"), "version 7\nSkinnedMeshData \"Art/Test/rig.smd\"\nMaterials 3\n\t\"x\" 1\n");
            Directory.CreateDirectory(Path.Combine(root, "Art", "Other"));
            File.WriteAllBytes(Path.Combine(root, "Art", "Other", "rig.smd"), smd);
            File.WriteAllText(Path.Combine(art, "elsewhere.sm"), "version 7\nSkinnedMeshData \"Art/Other/rig.smd\"\nMaterials 1\n\t\"Art/Test/c.mat\" 2\n");

            PoeGlbSource source = PoeGlbSourceLoader.Load(Path.Combine(art, "rig.smd"));
            Assert.Contains(source.Notices, n => n.Contains("'Rig.sm'", StringComparison.Ordinal));
            Assert.Contains(source.Notices, n => n.StartsWith("Skipped 'bad.sm'", StringComparison.Ordinal));
            Assert.Single(source.BaseColorPngByMaterial);

            JsonNode glb = GlbJson(PoeToGlbExporter.Export(source.Mesh, source.Skeleton, source.BaseColorPngByMaterial, source.AlphaMaskMaterials).Glb);
            Assert.Single(glb["meshes"]!.AsArray());
            Assert.Single(glb["images"]!.AsArray());
            Assert.All(glb["materials"]!.AsArray(), m => Assert.Equal(0, (int)m!["pbrMetallicRoughness"]!["baseColorTexture"]!["index"]!));

            // Two .sm files naming the same .smd: no guess, the user is told to pick one.
            File.WriteAllText(Path.Combine(art, "variant.sm"), "version 7\nSkinnedMeshData \"Art/Test/rig.smd\"\nMaterials 1\n\t\"Art/Test/c.mat\" 2\n");
            PoeGlbSource ambiguous = PoeGlbSourceLoader.Load(Path.Combine(art, "rig.smd"));
            Assert.Empty(ambiguous.BaseColorPngByMaterial);
            Assert.Contains(ambiguous.Notices, n => n.Contains("Rig.sm, variant.sm", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Load_LightAnimationTrack_ThrowsNotSupported()
    {
        (byte[] smd, _) = BuildSkinnedQuad();
        byte[] blob = AstTrackDecodingTests.BuildTrackBlob(boneIndex: 1);
        string dir = WriteTemp(smd, AstTrackDecodingTests.BuildV8Ast(blob, blob.Length, version: 9, lights: 1));
        try
        {
            Assert.Throws<NotSupportedException>(() =>
                PoeGlbSourceLoader.Load(Path.Combine(dir, "rig_test.smd"), Path.Combine(dir, "rig.ast")));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void RoundTrip_SyntheticSkinnedSmd_Passes()
    {
        (byte[] smd, byte[] ast) = BuildSkinnedQuad();
        string dir = WriteTemp(smd, ast);
        try
        {
            PoeGlbRoundTripReport report = PoeGlbRoundTrip.CheckFile(Path.Combine(dir, "rig_test.smd"));
            Assert.True(report.Status == "PASS", report.Detail);
            Assert.Equal(2, report.Bones);
            Assert.Equal(1, report.Clips);
            Assert.True(report.Stable);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void RoundTrip_UnsupportedVersion_IsSkippedWithReason()
    {
        string dir = WriteTemp([1, 0, 0, 0], []);
        try
        {
            PoeGlbRoundTripReport report = PoeGlbRoundTrip.CheckFile(Path.Combine(dir, "rig_test.smd"));
            Assert.Equal("SKIP", report.Status);
            Assert.Contains("SMD v1", report.Detail, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void RoundTrip_SmdWithoutRigAst_WarnsMeshOnly()
    {
        (byte[] smd, byte[] ast) = BuildSkinnedQuad();
        string dir = WriteTemp(smd, ast);
        try
        {
            File.Delete(Path.Combine(dir, "rig.ast"));
            PoeGlbRoundTripReport report = PoeGlbRoundTrip.CheckFile(Path.Combine(dir, "rig_test.smd"));
            Assert.True(report.Status == "PASS", report.Detail);
            Assert.Contains("no sibling rig.ast", report.Warnings, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void RoundTrip_MixedClipFps_PassesWithWarning()
    {
        (byte[] smd, byte[] ast) = BuildSkinnedQuad();
        AstSkeleton skel = PoeAstWriter.Read(ast);
        AstAnimationClip wave = skel.Animations[0];
        byte[] mixed = PoeAstWriter.WriteV7(skel.Bones, [wave, wave with { Name = "slow", Fps = 15 }]);
        string dir = WriteTemp(smd, mixed);
        try
        {
            PoeGlbRoundTripReport report = PoeGlbRoundTrip.CheckFile(Path.Combine(dir, "rig_test.smd"));
            Assert.True(report.Status == "PASS", report.Detail);
            Assert.Contains("1 clip fps value(s) not carried back", report.Warnings, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void RoundTrip_LightAnimationTrack_IsSkippedAsUnsupported()
    {
        (byte[] smd, _) = BuildSkinnedQuad();
        byte[] blob = AstTrackDecodingTests.BuildTrackBlob(boneIndex: 1);
        string dir = WriteTemp(smd, AstTrackDecodingTests.BuildV8Ast(blob, blob.Length, version: 9, lights: 1));
        try
        {
            PoeGlbRoundTripReport report = PoeGlbRoundTrip.CheckFile(Path.Combine(dir, "rig_test.smd"));
            Assert.Equal("SKIP", report.Status);
            Assert.StartsWith("unsupported: ", report.Detail, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void RoundTrip_UndecodedRigTracks_SkipsAsNeedsOoz()
    {
        (byte[] smd, _) = BuildSkinnedQuad();
        byte[] blob = AstTrackDecodingTests.BuildTrackBlob();
        string dir = WriteTemp(smd, AstTrackDecodingTests.BuildV8Ast([0xDE, 0xAD, 0xBE, 0xEF, 0x01], blob.Length));
        try
        {
            PoeGlbRoundTripReport report = PoeGlbRoundTrip.CheckFile(Path.Combine(dir, "rig_test.smd"));
            Assert.Equal("SKIP", report.Status);
            Assert.StartsWith(PoeGlbRoundTrip.NeedsOozPrefix, report.Detail, StringComparison.Ordinal);

            // With a decoder that fails too, the file is a failure, not a quiet skip.
            report = PoeGlbRoundTrip.CheckFile(Path.Combine(dir, "rig_test.smd"), (_, _) => throw new InvalidOperationException("decoder offline"));
            Assert.Equal("FAIL", report.Status);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void RestPoseError_IsZeroForExportAndCatchesMismatchedInverseBind()
    {
        (byte[] smd, byte[] ast) = BuildSkinnedQuad();
        var mesh = PoeGlbMeshInput.FromSmd(PoeSmdWriter.Read(smd), [null, null]);
        GlbScene scene = GlbParser.Parse(PoeToGlbExporter.Export(mesh, PoeAstWriter.Read(ast)).Glb);
        Assert.True(PoeGlbRoundTrip.RestPoseError(scene) < 1e-5f);

        GlbSkin skin = Assert.Single(scene.Skins!);
        var shifted = skin.InverseBindMatrices.Select(m => m * Matrix4x4.CreateTranslation(0f, 0.5f, 0f)).ToList();
        GlbScene broken = scene with { Skins = [skin with { InverseBindMatrices = shifted }] };
        Assert.True(PoeGlbRoundTrip.RestPoseError(broken) > 0.01f);
    }

    [Fact]
    public void RotationAngleDegrees_MeasuresSmallAnglesAndTreatsNegatedQuaternionAsEqual()
    {
        Quaternion q = Quaternion.CreateFromAxisAngle(Vector3.Normalize(new Vector3(1f, 2f, 3f)), 1.2f);
        Assert.Equal(0f, PoeGlbRoundTrip.RotationAngleDegrees(q, -q), 3);
        Quaternion tiny = q * Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.1f * MathF.PI / 180f);
        Assert.InRange(PoeGlbRoundTrip.RotationAngleDegrees(q, tiny), 0.095f, 0.105f);
        Assert.True(PoeGlbRoundTrip.RotationAngleDegrees(q, tiny) > PoeGlbRoundTrip.KeyRotationToleranceDegrees);
    }

    /// <summary>
    /// Runs the round trip over extracted stock assets when LECE_STOCK_CORPUS points at a folder of them
    /// (see the roundtrip-check command). Game files are never part of the repository, so without the variable
    /// this test prints that it did not run instead of pretending to pass.
    /// </summary>
    [Fact]
    public void RoundTrip_StockCorpus_WhenAvailable()
    {
        string? corpus = Environment.GetEnvironmentVariable("LECE_STOCK_CORPUS");
        if (string.IsNullOrEmpty(corpus) || !Directory.Exists(corpus))
        {
            output.WriteLine("SKIPPED: set LECE_STOCK_CORPUS to a folder of extracted stock .smd/.fmt/rig.ast files to run this check.");
            return;
        }

        IReadOnlyList<PoeGlbRoundTripReport> reports = PoeGlbRoundTrip.CheckCorpus(corpus);
        foreach (PoeGlbRoundTripReport r in reports)
        {
            output.WriteLine($"{r.Status} {r.File} {r.Detail} {r.Warnings}");
        }

        int needOoz = reports.Count(r => r.Status == "SKIP" && r.Detail.StartsWith(PoeGlbRoundTrip.NeedsOozPrefix, StringComparison.Ordinal));
        if (needOoz > 0)
        {
            output.WriteLine($"NOT CHECKED: {needOoz} rig(s) need an Oodle decoder; run the roundtrip-check command with --ooz to cover them.");
        }

        Assert.DoesNotContain(reports, r => r.Status == "FAIL");
        Assert.Contains(reports, r => r.Status == "PASS");
    }

    [Fact]
    public void RoundTrip_NaNFailsAllToleranceChecks_AndTightensOneKeyAndBoundsChecks()
    {
        // NaN must NEVER pass a tolerance check.
        Assert.True(PoeGlbRoundTrip.ExceedsTolerance(float.NaN, PoeGlbRoundTrip.PositionTolerance));
        Assert.True(PoeGlbRoundTrip.ExceedsTolerance(float.PositiveInfinity, PoeGlbRoundTrip.BindTolerance));
        Assert.False(PoeGlbRoundTrip.ExceedsTolerance(0f, PoeGlbRoundTrip.PositionTolerance));

        var problems = new List<string>();
        PoeGlbRoundTrip.AppendToleranceProblems(float.NaN, float.NaN, float.NaN, float.NaN, float.NaN, float.NaN, float.NaN, float.NaN, problems);
        Assert.Equal(8, problems.Count);

        // 1-key channels accept only count 1 or 2, and when duplicated (count 2) must verify b[1].Value equals a[0].Value.
        var oneVec = new[] { new AstVec3Keyframe(0f, new Vector3(1f, 2f, 3f)) };
        var fiveVec = Enumerable.Range(0, 5).Select(i => new AstVec3Keyframe(i, new Vector3(1f, 2f, 3f))).ToArray();
        Assert.True(float.IsPositiveInfinity(PoeGlbRoundTrip.VecKeyError(oneVec, 30, fiveVec, 30, relative: false)));
        Assert.True(float.IsPositiveInfinity(PoeGlbRoundTrip.KeyTimeError([0f], 30, [0f, 1f, 2f, 3f, 4f], 30)));

        var dupBadVec = new[] { new AstVec3Keyframe(0f, new Vector3(1f, 2f, 3f)), new AstVec3Keyframe(1f, new Vector3(9f, 2f, 3f)) };
        Assert.True(PoeGlbRoundTrip.VecKeyError(oneVec, 30, dupBadVec, 30, relative: false) > 1f);

        var oneQuat = new[] { new AstQuatKeyframe(0f, Quaternion.Identity) };
        var dupBadQuat = new[] { new AstQuatKeyframe(0f, Quaternion.Identity), new AstQuatKeyframe(1f, Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.5f)) };
        Assert.True(PoeGlbRoundTrip.QuatKeyAngleDegrees(oneQuat, dupBadQuat) > 10f);

        // RestPoseError handles omitted IBMs (defaulting to identity) and throws InvalidDataException on out-of-range joints or short IBMs.
        (byte[] smd, byte[] ast) = BuildSkinnedQuad();
        GlbScene scene = GlbParser.Parse(PoeToGlbExporter.Export(PoeGlbMeshInput.FromSmd(PoeSmdWriter.Read(smd), [null, null]), PoeAstWriter.Read(ast)).Glb);
        GlbSkin skin = Assert.Single(scene.Skins!);
        // Empty IBMs -> identity (rest pose error is finite, non-zero because bone 1 is translated).
        float emptyIbmErr = PoeGlbRoundTrip.RestPoseError(scene with { Skins = [skin with { InverseBindMatrices = [] }] });
        Assert.True(float.IsFinite(emptyIbmErr) && emptyIbmErr > 0.1f);
        // Short IBMs (1 IBM for 2 joints) -> InvalidDataException.
        Assert.Throws<InvalidDataException>(() => PoeGlbRoundTrip.RestPoseError(scene with { Skins = [skin with { InverseBindMatrices = [Matrix4x4.Identity] }] }));
        // Out-of-range joint node index -> InvalidDataException.
        Assert.Throws<InvalidDataException>(() => PoeGlbRoundTrip.RestPoseError(scene with { Skins = [skin with { JointNodeIndices = [0, 99] }] }));
        // NaN IBM -> NaN error (caught by ExceedsTolerance).
        Matrix4x4 nanMat = Matrix4x4.Identity with { M11 = float.NaN };
        float nanRest = PoeGlbRoundTrip.RestPoseError(scene with { Skins = [skin with { InverseBindMatrices = [nanMat, Matrix4x4.Identity] }] });
        Assert.True(PoeGlbRoundTrip.ExceedsTolerance(nanRest, PoeGlbRoundTrip.RestPoseTolerance));
    }

    [Fact]
    public void RoundTrip_FindsCaseInsensitiveRigAst_HandlesUnreadableFile_AndCheckCorpusCliExitCodes()
    {
        (byte[] smd, byte[] ast) = BuildSkinnedQuad();
        string root = Path.Combine(Path.GetTempPath(), "lece-roundtrip-cli-" + Guid.NewGuid().ToString("N"));
        try
        {
            // 1. Missing/unreadable file and bad extension return FAIL report instead of throwing.
            PoeGlbRoundTripReport missing = PoeGlbRoundTrip.CheckFile(Path.Combine(root, "does-not-exist.smd"));
            Assert.Equal("FAIL", missing.Status);
            PoeGlbRoundTripReport badExt = PoeGlbRoundTrip.CheckFile(Path.Combine(root, "mesh.obj"));
            Assert.Equal("FAIL", badExt.Status);

            // 2. Empty corpus -> CLI exit 1.
            string emptyDir = Path.Combine(root, "empty");
            Directory.CreateDirectory(emptyDir);
            Assert.Empty(PoeGlbRoundTrip.CheckCorpus(emptyDir));
            Assert.Equal(1, LocalExile.Client.AssetPipeline.Program.Main(["roundtrip-check", "--corpus", emptyDir]));

            // 3. All-skip corpus -> CLI exit 1.
            string skipDir = Path.Combine(root, "skip");
            Directory.CreateDirectory(skipDir);
            File.WriteAllBytes(Path.Combine(skipDir, "old.smd"), [1, 0, 0, 0]);
            Assert.Equal("SKIP", Assert.Single(PoeGlbRoundTrip.CheckCorpus(skipDir)).Status);
            Assert.Equal(1, LocalExile.Client.AssetPipeline.Program.Main(["roundtrip-check", "--corpus", skipDir]));

            // 4. Pass corpus with mixed-case "Rig.ast" on Linux -> CheckCorpus & CLI exit 0, skeleton actually checked (Bones == 2)!
            string passDir = Path.Combine(root, "pass");
            Directory.CreateDirectory(passDir);
            File.WriteAllBytes(Path.Combine(passDir, "hero.smd"), smd);
            File.WriteAllBytes(Path.Combine(passDir, "Rig.ast"), ast);
            IReadOnlyList<PoeGlbRoundTripReport> passReports = PoeGlbRoundTrip.CheckCorpus(passDir);
            PoeGlbRoundTripReport passReport = Assert.Single(passReports);
            Assert.True(passReport.Status == "PASS", passReport.Detail);
            Assert.Equal(2, passReport.Bones);
            Assert.Equal(1, passReport.Clips);
            // No .sm in the folder: checked without materials, and the report says so.
            Assert.StartsWith("No .sm given", passReport.Warnings, StringComparison.Ordinal);
            Assert.Equal(0, LocalExile.Client.AssetPipeline.Program.Main(["roundtrip-check", "--corpus", passDir]));

            // 5. Failing corpus (valid v3 magic byte, truncated body) -> CLI exit 1.
            string failDir = Path.Combine(root, "fail");
            Directory.CreateDirectory(failDir);
            File.WriteAllBytes(Path.Combine(failDir, "hero.smd"), smd);
            File.WriteAllBytes(Path.Combine(failDir, "Rig.ast"), ast);
            File.WriteAllBytes(Path.Combine(failDir, "broken.smd"), [3, 0, 0, 0]);
            IReadOnlyList<PoeGlbRoundTripReport> failReports = PoeGlbRoundTrip.CheckCorpus(failDir);
            Assert.Contains(failReports, r => r.Status == "PASS");
            Assert.Contains(failReports, r => r.Status == "FAIL");
            Assert.Equal(1, LocalExile.Client.AssetPipeline.Program.Main(["roundtrip-check", "--corpus", failDir]));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
