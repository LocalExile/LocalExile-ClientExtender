using System.Numerics;
using System.Text;
using LocalExile.Client.AssetPipeline.Mesh;
using Xunit;

namespace LocalExile.Client.AssetPipeline.Tests;

/// <summary>
/// convert-glb-smd with a stock skeleton: an edited stock mesh is written against the stock .ast/.amd
/// (weights index the stock bones) instead of a new rig.
/// </summary>
public sealed class GlbSmdBindStockRigTests
{
    private const string StockAst = "Art/Models/MONSTERS/Test/Rig.ast";
    private const string StockAmd = "Art/Models/MONSTERS/Test/Rig.amd";

    private static readonly Matrix4x4 TipBind =
        Matrix4x4.CreateFromQuaternion(Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.3f)) * Matrix4x4.CreateTranslation(10f, 0f, 2f);

    private static readonly PoeVertex[] QuadVertices =
    [
        V(0f, 0f, 0f, 0f, 0, 255, 0, 0),
        V(10f, 0f, 1f, 0f, 0, 128, 1, 127),
        V(10f, 10f, 1f, 1f, 1, 255, 0, 0),
        V(0f, 10f, 0f, 1f, 0, 200, 1, 55),
    ];

    private static PoeVertex V(float x, float y, float u, float v, byte b0, byte w0, byte b1, byte w1) =>
        new(new Vector3(x, y, 0f), new Vector3(0f, 0f, 1f), new Vector3(1f, 0f, 0f), 1f, new Vector2(u, v), b0, w0, b1, w1);

    private static AstAnimationClip Clip(string name, int bone) => new(
        name,
        30,
        (byte)'l',
        [new AstBoneTrack(
            bone,
            [new AstVec3Keyframe(0f, Vector3.One), new AstVec3Keyframe(10f, Vector3.One)],
            [new AstQuatKeyframe(0f, Quaternion.Identity), new AstQuatKeyframe(10f, Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.5f))],
            [new AstVec3Keyframe(0f, new Vector3(10f, 0f, 2f)), new AstVec3Keyframe(10f, new Vector3(10f, 5f, 2f))])]);

    /// <summary>A GLB as export-glb writes it for a two-bone (root, tip) skinned quad.</summary>
    private static GlbScene ExportedQuad()
    {
        byte[] smd = PoeSmdWriter.Write(QuadVertices, [0, 1, 2, 0, 2, 3], [new PoeShapeRange("bodyShape", 0, 6)]).SmdBytes;
        var skeleton = new AstSkeleton(
            PoeAstWriter.AstVersion,
            [new AstBone("root", -1, Matrix4x4.Identity), new AstBone("tip", 0, TipBind)],
            [Clip("wave", 1)]);
        var mesh = PoeGlbMeshInput.FromSmd(PoeSmdWriter.Read(smd), [null]);
        return GlbParser.Parse(PoeToGlbExporter.Export(mesh, skeleton).Glb);
    }

    /// <summary>The stock rig: same bones, plus one between them so "tip" is bone 2.</summary>
    private static AstSkeleton Stock(string tipParent = "root", Matrix4x4? tipBind = null) => new(
        PoeAstWriter.AstVersion,
        [
            new AstBone("root", -1, Matrix4x4.Identity),
            new AstBone("cape", 0, Matrix4x4.CreateTranslation(0f, 3f, 0f)),
            new AstBone("tip", tipParent == "root" ? 0 : 1, tipBind ?? TipBind),
        ],
        [Clip("idle", 0), Clip("run", 2)]);

    private static PoeSmdMeshOptions Options(AstSkeleton? stock) => new()
    {
        ArtBasePath = "Art/Models/Mods/EditedQuad",
        MetadataBasePath = "Metadata/Monsters/Mods/EditedQuad",
        ModelBaseName = "quad",
        ObjectBaseName = "EditedQuad",
        BindSkeleton = stock,
        BindAstPath = stock is null ? null : StockAst,
        BindAmdPath = stock is null ? null : StockAmd,
    };

    [Fact]
    public void BoundMeshWeightsIndexTheStockBonesAndTheAoPointsAtTheStockRig()
    {
        PoeSmdAssetBundle bundle = GlbToSmdConverter.Convert(ExportedQuad(), Options(Stock()));

        Assert.Equal(3, bundle.BoneCount);
        Assert.Equal(["idle", "run"], bundle.AnimationNames);
        Assert.Equal(StockAst, bundle.AstVirtualPath);
        Assert.Equal(StockAmd, bundle.AmdVirtualPath);
        Assert.DoesNotContain(bundle.Files.Keys, k => k.EndsWith(".ast", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(bundle.Files.Keys, k => k.EndsWith(".amd", StringComparison.OrdinalIgnoreCase));

        string ao = Encoding.Unicode.GetString(bundle.Files[bundle.AoVirtualPath!]);
        Assert.Contains(StockAst, ao, StringComparison.Ordinal);
        Assert.Contains(StockAmd, ao, StringComparison.Ordinal);
        Assert.DoesNotContain("EditedQuad/quad.ast", ao, StringComparison.Ordinal);

        PoeSmdMesh smd = PoeSmdWriter.Read(bundle.Files[bundle.SmdVirtualPath]);
        Assert.Equal(QuadVertices.Length, smd.Vertices.Count);
        foreach (PoeVertex v in smd.Vertices)
        {
            PoeVertex original = Assert.Single(QuadVertices, o => Vector3.Distance(o.Position, v.Position) < 1e-3f);
            var expected = new Dictionary<int, int>();
            foreach ((byte bone, byte weight) in new[] { (original.Bone0, original.Weight0), (original.Bone1, original.Weight1) })
            {
                if (weight > 0)
                {
                    expected[bone == 1 ? 2 : bone] = weight; // tip: bone 1 in the export, bone 2 in the stock rig
                }
            }

            var actual = new Dictionary<int, int>();
            foreach ((byte bone, byte weight) in new[] { (v.Bone0, v.Weight0), (v.Bone1, v.Weight1), (v.Bone2, v.Weight2), (v.Bone3, v.Weight3) })
            {
                if (weight > 0)
                {
                    actual[bone] = actual.GetValueOrDefault(bone) + weight;
                }
            }

            Assert.Equal(expected.Keys.Order(), actual.Keys.Order());
            Assert.All(expected, e => Assert.InRange(actual[e.Key], e.Value - 2, e.Value + 2));
        }
    }

    [Fact]
    public void WithoutBindSkeletonTheConverterStillWritesItsOwnRig()
    {
        PoeSmdAssetBundle bundle = GlbToSmdConverter.Convert(ExportedQuad(), Options(null));

        Assert.Equal(2, bundle.BoneCount);
        Assert.Equal(["wave"], bundle.AnimationNames);
        Assert.Equal("Art/Models/Mods/EditedQuad/quad.ast", bundle.AstVirtualPath);
        Assert.True(bundle.Files.ContainsKey(bundle.AstVirtualPath));
        Assert.True(bundle.Files.ContainsKey(bundle.AmdVirtualPath));
    }

    [Fact]
    public void AJointMissingFromTheStockRigIsRejected()
    {
        AstSkeleton stock = Stock() with { Bones = [new AstBone("root", -1, Matrix4x4.Identity), new AstBone("other", 0, TipBind)] };

        var ex = Assert.Throws<InvalidDataException>(() => GlbToSmdConverter.Convert(ExportedQuad(), Options(stock)));
        Assert.Contains("'tip'", ex.Message, StringComparison.Ordinal);
        Assert.Contains("no bone of that name", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AJointWithAnotherParentIsRejected()
    {
        var ex = Assert.Throws<InvalidDataException>(() => GlbToSmdConverter.Convert(ExportedQuad(), Options(Stock(tipParent: "cape"))));
        Assert.Contains("parent 'root'", ex.Message, StringComparison.Ordinal);
        Assert.Contains("parent 'cape'", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AMovedRestPoseIsRejectedButRoundingIsAccepted()
    {
        Matrix4x4 moved = TipBind * Matrix4x4.CreateTranslation(0f, 0f, 0.5f);
        var ex = Assert.Throws<InvalidDataException>(() => GlbToSmdConverter.Convert(ExportedQuad(), Options(Stock(tipBind: moved))));
        Assert.Contains("bind pose", ex.Message, StringComparison.Ordinal);

        Matrix4x4 rounded = TipBind * Matrix4x4.CreateTranslation(0f, 0f, 1e-4f);
        Assert.Equal(3, GlbToSmdConverter.Convert(ExportedQuad(), Options(Stock(tipBind: rounded))).BoneCount);
    }

    [Fact]
    public void AnUnskinnedMeshCannotBeBound()
    {
        byte[] smd = PoeSmdWriter.Write(QuadVertices, [0, 1, 2], [new PoeShapeRange("bodyShape", 0, 3)]).SmdBytes;
        var mesh = PoeGlbMeshInput.FromSmd(PoeSmdWriter.Read(smd), [null]);
        GlbScene scene = GlbParser.Parse(PoeToGlbExporter.Export(mesh, null).Glb);

        var ex = Assert.Throws<InvalidDataException>(() => GlbToSmdConverter.Convert(scene, Options(Stock())));
        Assert.Contains("no skin", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BindOptionsAreChecked()
    {
        GlbScene scene = ExportedQuad();
        var error = Assert.Throws<ArgumentException>(() => GlbToSmdConverter.Convert(scene, Options(Stock()) with
        {
            ClipSettings = new Dictionary<string, GlbClipSettings> { ["wave"] = new((byte)'o') },
        }));
        Assert.Contains("cannot be combined with ClipSettings", error.Message, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => GlbToSmdConverter.Convert(scene, Options(Stock()) with { BindAmdPath = null }));
        Assert.Throws<ArgumentException>(() => GlbToSmdConverter.Convert(scene, Options(Stock()) with { BindAstPath = " " }));
        Assert.Throws<ArgumentException>(() => GlbToSmdConverter.Convert(scene, Options(Stock()) with { CenterBase = true }));
        Assert.Throws<ArgumentException>(() => GlbToSmdConverter.Convert(scene, Options(Stock()) with { TargetLongestHorizontalSpan = 2f }));
    }

    [Theory]
    [InlineData("Art/Models/Rig\"Bad.ast", StockAmd)]
    [InlineData(StockAst, "Art/Models/Rig\nBad.amd")]
    [InlineData("C:/game/Art/Models/MONSTERS/Test/Rig.ast", StockAmd)]
    [InlineData("/Art/Models/MONSTERS/Test/Rig.ast", StockAmd)]
    [InlineData("Art/Models/MONSTERS/Test/Rig.smd", StockAmd)]
    [InlineData(StockAst, "Art/Models/MONSTERS/Test/Rig.ast")]
    [InlineData("Art\\Models\\MONSTERS\\Test\\Rig.ast", StockAmd)]
    [InlineData("Art/Models/../Test/Rig.ast", StockAmd)]
    [InlineData("Art/Models//Test/Rig.ast", StockAmd)]
    [InlineData(" Art/Models/MONSTERS/Test/Rig.ast", StockAmd)]
    [InlineData(StockAst, "Art/./Models/MONSTERS/Test/Rig.amd")]
    public void BindPathsMustBeRelativeGamePathsWithTheRightExtension(string ast, string amd)
    {
        var ex = Assert.Throws<ArgumentException>(() => GlbToSmdConverter.Convert(ExportedQuad(), Options(Stock()) with { BindAstPath = ast, BindAmdPath = amd }));
        Assert.Contains("game path", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void InvalidStockParentReportsTheBone()
    {
        AstBone[] bones = [.. Stock().Bones];
        bones[2] = bones[2] with { ParentIndex = bones.Length };
        var ex = Assert.Throws<InvalidDataException>(() => GlbToSmdConverter.Convert(ExportedQuad(), Options(Stock() with { Bones = bones })));
        Assert.Contains("'tip' has invalid parent index", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AStockRigWithTwoBonesOfTheSameNameIsRejected()
    {
        AstSkeleton stock = Stock() with { Bones = [.. Stock().Bones, new AstBone("tip", 0, TipBind)] };
        var ex = Assert.Throws<InvalidDataException>(() => GlbToSmdConverter.Convert(ExportedQuad(), Options(stock)));
        Assert.Contains("more than one bone named 'tip'", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AMovedRootIsRejected()
    {
        AstBone[] bones = [.. Stock().Bones];
        bones[0] = new AstBone("root", -1, Matrix4x4.CreateTranslation(0f, 0f, 1f));
        var ex = Assert.Throws<InvalidDataException>(() => GlbToSmdConverter.Convert(ExportedQuad(), Options(Stock() with { Bones = bones })));
        Assert.Contains("Joint 'root' bind pose", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AGlbRootThatIsNotTheStockRootIsRejected()
    {
        AstSkeleton stock = Stock() with
        {
            Bones =
            [
                new AstBone("world", -1, Matrix4x4.Identity),
                new AstBone("root", 0, Matrix4x4.Identity),
                new AstBone("tip", 1, TipBind),
            ],
        };
        var ex = Assert.Throws<InvalidDataException>(() => GlbToSmdConverter.Convert(ExportedQuad(), Options(stock)));
        Assert.Contains("Joint 'root' has parent '(none)' but the stock bone has parent 'world'", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CliBindsToTheStockRigAndChecksItsOptions()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lece-bind-cli-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string glb = Path.Combine(dir, "edited.glb");
            string ast = Path.Combine(dir, "Rig.ast");
            AstSkeleton stock = Stock();
            File.WriteAllBytes(glb, PoeToGlbExporter.Export(
                PoeGlbMeshInput.FromSmd(PoeSmdWriter.Read(PoeSmdWriter.Write(QuadVertices, [0, 1, 2, 0, 2, 3], [new PoeShapeRange("bodyShape", 0, 6)]).SmdBytes), [null]),
                new AstSkeleton(PoeAstWriter.AstVersion, [new AstBone("root", -1, Matrix4x4.Identity), new AstBone("tip", 0, TipBind)], [Clip("wave", 1)])).Glb);
            File.WriteAllBytes(ast, PoeAstWriter.WriteV7(stock.Bones, stock.Animations));
            string[] Args(string outDir, params string[] extra) =>
                ["convert-glb-smd", "--in", glb, "--out", Path.Combine(dir, outDir), "--name", "quad",
                 "--art-base", "Art/Models/Mods/EditedQuad", "--meta-base", "Metadata/Monsters/Mods/EditedQuad", .. extra];

            string clips = Path.Combine(dir, "clips.json");
            File.WriteAllText(clips, "{}");
            Assert.Equal(2, LocalExile.Client.AssetPipeline.Program.Main(Args("clips", "--bind-to", ast, "--bind-ast-path", StockAst, "--clips", clips)));
            Assert.Equal(2, LocalExile.Client.AssetPipeline.Program.Main(Args("a", "--bind-to", ast)));
            Assert.Equal(2, LocalExile.Client.AssetPipeline.Program.Main(Args("b", "--bind-ast-path", StockAst)));
            Assert.Equal(2, LocalExile.Client.AssetPipeline.Program.Main(Args("c", "--bind-to", ast, "--bind-ast-path", StockAst, "--span", "50")));
            Assert.Equal(2, LocalExile.Client.AssetPipeline.Program.Main(Args("d", "--bind-to", Path.Combine(dir, "missing.ast"), "--bind-ast-path", StockAst)));

            Assert.Equal(0, LocalExile.Client.AssetPipeline.Program.Main(Args("ok", "--bind-to", ast, "--bind-ast-path", @"Art\Models\MONSTERS\Test\Rig.ast")));
            string[] aos = Directory.GetFiles(Path.Combine(dir, "ok"), "*.ao", SearchOption.AllDirectories);
            string ao = Encoding.Unicode.GetString(File.ReadAllBytes(Assert.Single(aos)));
            Assert.Contains(StockAst, ao, StringComparison.Ordinal);
            Assert.Contains(StockAmd, ao, StringComparison.Ordinal);
            Assert.Empty(Directory.GetFiles(Path.Combine(dir, "ok"), "*.ast", SearchOption.AllDirectories));

            Assert.Equal(0, LocalExile.Client.AssetPipeline.Program.Main(Args("amd", "--bind-to", ast, "--bind-ast-path", StockAst, "--bind-amd-path", "Art/Models/MONSTERS/Test/Other.amd")));
            ao = Encoding.Unicode.GetString(File.ReadAllBytes(Assert.Single(Directory.GetFiles(Path.Combine(dir, "amd"), "*.ao", SearchOption.AllDirectories))));
            Assert.Contains("Art/Models/MONSTERS/Test/Other.amd", ao, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void AStockRigWithMoreThan256BonesIsRejected()
    {
        AstBone[] bones = [Stock().Bones[0], .. Enumerable.Range(1, 256).Select(i => new AstBone(i == 1 ? "tip" : $"b{i}", 0, TipBind))];
        var ex = Assert.Throws<InvalidDataException>(() => GlbToSmdConverter.Convert(ExportedQuad(), Options(Stock() with { Bones = bones })));
        Assert.Contains("257 bones", ex.Message, StringComparison.Ordinal);
    }
}
