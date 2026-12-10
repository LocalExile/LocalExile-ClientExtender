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
    public void Export_UndecomposableBone_WritesMatrixUnlessAnimated()
    {
        Matrix4x4 flat = Matrix4x4.Identity;
        flat.M21 = 0.8f; // shear: invertible but not translation/rotation/scale
        var still = new AstSkeleton(7, [new AstBone("root", -1, Matrix4x4.Identity), new AstBone("flat", 0, flat)], [], 0, 0);
        JsonNode node = GlbJson(PoeToGlbExporter.Export(Triangle(true), still).Glb)["nodes"]![1]!;
        Assert.Equal(16, node["matrix"]!.AsArray().Count);
        Assert.Null(node["translation"]);

        var track = new AstBoneTrack(1, [], [new AstQuatKeyframe(0f, Quaternion.Identity)], []);
        var animated = still with { Animations = [new AstAnimationClip("move", 30, (byte)'l', [track])] };
        InvalidDataException ex = Assert.Throws<InvalidDataException>(() => PoeToGlbExporter.Export(Triangle(true), animated));
        Assert.Contains("'flat'", ex.Message, StringComparison.Ordinal);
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
}
