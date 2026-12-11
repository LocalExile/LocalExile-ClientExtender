using System.Numerics;
using System.Text;
using LocalExile.Client.AssetPipeline.Mesh;
using Xunit;

namespace LocalExile.Client.AssetPipeline.Tests;

public sealed class GlbClipSettingsTests
{
    private static readonly Encoding Utf16Le = new UnicodeEncoding(bigEndian: false, byteOrderMark: false);

    private static GlbScene Rig() => GlbParser.Parse(Phase5MeshPipelineTests.BuildSyntheticRiggedGlb(nonRootFirstJointOrder: false));

    private static string ConvertAmd(GlbScene scene, Dictionary<string, GlbClipSettings> settings, float? span = null)
    {
        PoeSmdAssetBundle bundle = GlbToSmdConverter.Convert(scene, new PoeSmdMeshOptions
        {
            ModelBaseName = "golem",
            TargetLongestHorizontalSpan = span,
            CenterBase = span.HasValue,
            ClipSettings = settings,
        });
        return Utf16Le.GetString(bundle.Files[bundle.AmdVirtualPath]);
    }

    private static int LengthMs(GlbScene scene, string clip) =>
        (int)MathF.Round(scene.Animations!.Single(a => a.Name == clip).DurationSeconds * 1000f);

    [Fact]
    public void WithoutSettingsEveryClipLoopsWithNoEvents()
    {
        GlbScene scene = Rig();
        string amd = ConvertAmd(scene, []);
        Assert.Contains($"\"slam\"\r\n\tloop\r\n\t{LengthMs(scene, "slam")}\r\n\t0\r\n\t0\r\n\t0\r\n", amd);
        Assert.Contains("\"idle\"\r\n\tloop\r\n", amd);
    }

    [Fact]
    public void AClipCanPlayOnceAndCarryEventsInTheGivenOrder()
    {
        GlbScene scene = Rig();
        int len = LengthMs(scene, "slam");
        string amd = ConvertAmd(scene, new()
        {
            ["slam"] = new GlbClipSettings((byte)'o', [
                new GlbClipEvent("footstep", len, new Vector3(1, 0, 0)),
                new GlbClipEvent("contact", 500, new Vector3(0, 10, 2.5f)),
            ]),
        });

        // glTF (x, y, z) becomes PoE (-z, x, -y); no span, so no centring or scaling. -0 is written as 0. Events keep
        // the given order, as stock files do not always sort them by time.
        Assert.Contains(
            $"\"slam\"\r\n\tonce\r\n\t{len}\r\n\t2\r\n" +
            $"\t\"footstep\"\r\n\t\t{len}\r\n\t\t0 1 0\r\n" +
            "\t\"contact\"\r\n\t\t500\r\n\t\t-2.5 0 -10\r\n" +
            "\t0\r\n\t0\r\n\r\n",
            amd);
        Assert.Contains("\"idle\"\r\n\tloop\r\n", amd);
    }

    [Fact]
    public void CopyClipRetimesTypedEventsAndStandaloneMetadataTogether()
    {
        GlbAstConversionResult source = GlbToAstConverter.Convert(Rig(), new GlbToAstOptions
        {
            ClipSettings = new Dictionary<string, GlbClipSettings>
            {
                ["slam"] = new((byte)'o', [new GlbClipEvent("contact", 500), new GlbClipEvent("footstep", 100)]),
            },
        });
        ClipCopyResult copy = PoeClipCopy.CopyWithContact(source.Skeleton, PoeAmdFile.Read(source.AmdBytes), "slam", "zz_slam", 0.8);
        AmdDocument rebuilt = PoeAmdFile.Read(PoeAstWriter.BuildAmd(copy.Skeleton.Animations));
        Assert.NotEqual(500, copy.ContactMs);
        Assert.Equal(copy.Amd.Clips[copy.Index].Events, rebuilt.Clips[copy.Index].Events);
        Assert.Equal(500, source.Skeleton.Animations.Single(c => c.Name == "slam").Events[0].Ms);
    }

    [Fact]
    public void EventPositionsMoveWithTheMeshWhenItIsCentredAndScaled()
    {
        GlbScene scene = Rig();
        var settings = new Dictionary<string, GlbClipSettings>
        {
            ["slam"] = new(null, [new GlbClipEvent("contact", 0, new Vector3(5, 10, 0))]),
        };
        PoeSmdAssetBundle bundle = GlbToSmdConverter.Convert(scene, new PoeSmdMeshOptions
        {
            ModelBaseName = "golem", TargetLongestHorizontalSpan = 100f, CenterBase = true, ClipSettings = settings,
        });
        (Vector3 center, float scale) = GlbToFmtConverter.ComputeTransform(scene.Primitives, 100f, true);
        Assert.NotEqual(1f, scale);
        Vector3 expected = GlbToPoeMeshConverter.GltfToPoeAxes((new Vector3(5, 10, 0) - center) * scale);
        string line = Utf16Le.GetString(bundle.Files[bundle.AmdVirtualPath]).Split("\r\n")
            .SkipWhile(l => l != "\t\"contact\"").Skip(2).First();
        float[] xyz = line.Trim().Split(' ').Select(v => float.Parse(v, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        Assert.Equal(expected.X, xyz[0], 3);
        Assert.Equal(expected.Y, xyz[1], 3);
        Assert.Equal(expected.Z, xyz[2], 3);
    }

    [Fact]
    public void AnEventWithoutAPositionHoldsTheRigOriginEvenWhenTheMeshIsCentred()
    {
        string amd = ConvertAmd(Rig(), new() { ["slam"] = new(null, [new GlbClipEvent("remove_collidability", 0)]) }, span: 100f);
        Assert.Contains("\t\"remove_collidability\"\r\n\t\t0\r\n\t\t0 0 0\r\n", amd);
    }

    [Fact]
    public void PositionsAreWrittenAsPlainDecimalsWithoutExponents()
    {
        // glTF (1e-7, -1e6, -2e-7) becomes PoE (2e-7, 1e-7, 1e6): float residues round to 0, large values stay plain.
        string amd = ConvertAmd(Rig(), new() { ["slam"] = new(null, [new GlbClipEvent("contact", 0, new Vector3(1e-7f, -1e6f, -2e-7f))]) });
        Assert.Contains("\t\"contact\"\r\n\t\t0\r\n\t\t0 0 1000000\r\n", amd);
    }

    [Fact]
    public void SettingsForANameTwoAnimationsShareAreAnError()
    {
        GlbScene scene = Rig();
        scene = scene with { Animations = [.. scene.Animations!, scene.Animations!.Single(a => a.Name == "slam")] };
        var ex = Assert.Throws<ArgumentException>(() => ConvertAmd(scene, new() { ["slam"] = new((byte)'o') }));
        Assert.Contains("2 animations", ex.Message);
    }

    [Fact]
    public void CaseInsensitiveSettingsDoNotChangeAnotherClip()
    {
        GlbScene scene = Rig();
        GlbAnimationClip slam = scene.Animations!.Single(a => a.Name == "slam");
        scene = scene with { Animations = [slam, slam with { Name = "Slam" }] };
        var settings = new Dictionary<string, GlbClipSettings>(StringComparer.OrdinalIgnoreCase)
        {
            ["slam"] = new((byte)'o'),
        };
        AstSkeleton rig = GlbToAstConverter.Convert(scene, new GlbToAstOptions { ClipSettings = settings }).Skeleton;
        Assert.Equal([(byte)'o', (byte)'l'], rig.Animations.Select(c => c.Playback));
    }

    [Fact]
    public void ANullEventIsAnArgumentError()
    {
        Assert.Throws<ArgumentException>(() => ConvertAmd(Rig(), new() { ["slam"] = new(null, [null!]) }));
    }

    [Fact]
    public void AnUnknownClipNameIsAnErrorThatListsTheClips()
    {
        var ex = Assert.Throws<ArgumentException>(() => ConvertAmd(Rig(), new() { ["Slam"] = new((byte)'o') }));
        Assert.Contains("'Slam'", ex.Message);
        Assert.Contains("'idle', 'slam'", ex.Message);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)] // past the clip end (added to the clip length below)
    public void AnEventOutsideTheClipIsAnError(int offset)
    {
        GlbScene scene = Rig();
        int ms = offset < 0 ? -1 : LengthMs(scene, "slam") + offset;
        var ex = Assert.Throws<ArgumentException>(() =>
            ConvertAmd(scene, new() { ["slam"] = new(null, [new GlbClipEvent("contact", ms, Vector3.Zero)]) }));
        Assert.Contains("outside the clip", ex.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("con\"tact")]
    [InlineData("con\ntact")]
    public void AnEventNameTheReaderWouldMisreadIsAnError(string name)
    {
        Assert.Throws<ArgumentException>(() =>
            ConvertAmd(Rig(), new() { ["slam"] = new(null, [new GlbClipEvent(name, 0, Vector3.Zero)]) }));
    }

    [Fact]
    public void ANonFinitePositionAndABadPlaybackAreErrors()
    {
        Assert.Throws<ArgumentException>(() =>
            ConvertAmd(Rig(), new() { ["slam"] = new(null, [new GlbClipEvent("contact", 0, new Vector3(float.NaN, 0, 0))]) }));
        Assert.Throws<ArgumentException>(() => ConvertAmd(Rig(), new() { ["slam"] = new((byte)'x') }));
    }

    [Fact]
    public void SettingsForASceneWithoutASkinAreAnError()
    {
        GlbScene scene = Rig() with { Skins = [] };
        Assert.Throws<ArgumentException>(() => GlbToAstConverter.Convert(scene, new GlbToAstOptions
        {
            ClipSettings = new Dictionary<string, GlbClipSettings> { ["slam"] = new((byte)'o') },
        }));
    }

    [Fact]
    public void TheJsonFileReadsPlaybackAndEvents()
    {
        Dictionary<string, GlbClipSettings> s = GlbClipSettingsJson.Parse("""
            {
              // comments and trailing commas are fine
              "slam": { "playback": "once", "events": [ { "name": "contact", "ms": 420, "position": [1, 2.5, -3] }, ] },
              "idle": { "playback": "loop" },
              "walk": { "events": [ { "name": "footstep", "ms": 0 } ] }
            }
            """);
        Assert.Equal((byte)'o', s["slam"].Playback);
        Assert.Equal(new GlbClipEvent("contact", 420, new Vector3(1, 2.5f, -3)), Assert.Single(s["slam"].Events!));
        Assert.Equal((byte)'l', s["idle"].Playback);
        Assert.Null(s["walk"].Playback);
        Assert.Equal(new GlbClipEvent("footstep", 0), Assert.Single(s["walk"].Events!));
    }

    [Theory]
    [InlineData("""{"slam":{"playback":"once","playback":"loop"}}""")]
    [InlineData("""{"slam":{"events":[{"name":"contact","ms":0,"ms":100}]}}""")]
    [InlineData("[]")]
    [InlineData("{ \"slam\": 1 }")]
    [InlineData("{ \"slam\": { \"playback\": \"loopnoint\" } }")]
    [InlineData("{ \"slam\": { \"loop\": true } }")]
    [InlineData("{ \"slam\": { \"events\": {} } }")]
    [InlineData("{ \"slam\": { \"events\": [ { \"name\": \"contact\" } ] } }")]
    [InlineData("{ \"slam\": { \"events\": [ { \"name\": \"contact\", \"ms\": 1.5 } ] } }")]
    [InlineData("{ \"slam\": { \"events\": [ { \"name\": \"contact\", \"ms\": 1, \"position\": [1, 2] } ] } }")]
    [InlineData("{ \"slam\": { \"events\": [ { \"name\": \"contact\", \"ms\": 1, \"time\": 2 } ] } }")]
    [InlineData("{ \"slam\": {}, \"slam\": {} }")]
    [InlineData("{ \"slam\": ")]
    public void ABadJsonFileIsAnInvalidDataError(string json)
    {
        Assert.Throws<InvalidDataException>(() => GlbClipSettingsJson.Parse(json));
    }

    [Fact]
    public void TheCliTakesAClipsFile()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"lece-clips-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string glb = Path.Combine(dir, "rig.glb");
            File.WriteAllBytes(glb, Phase5MeshPipelineTests.BuildSyntheticRiggedGlb(nonRootFirstJointOrder: false));
            string clips = Path.Combine(dir, "clips.json");
            File.WriteAllText(clips, "{ \"slam\": { \"playback\": \"once\", \"events\": [ { \"name\": \"contact\", \"ms\": 100 } ] } }");
            string outDir = Path.Combine(dir, "out");

            Assert.Equal(0, Program.Main(["convert-glb-smd", "--in", glb, "--out", outDir, "--name", "knight", "--clips", clips]));
            string amd = Utf16Le.GetString(File.ReadAllBytes(Path.Combine(outDir, "Art", "Models", "Mods", "knight", "knight.amd")));
            Assert.Contains("\"slam\"\r\n\tonce\r\n", amd);
            Assert.Contains("\t\"contact\"\r\n\t\t100\r\n", amd);

            File.WriteAllText(clips, "{ \"nope\": { \"playback\": \"once\" } }");
            Assert.NotEqual(0, Program.Main(["convert-glb-smd", "--in", glb, "--out", outDir, "--name", "knight", "--clips", clips]));
            File.WriteAllText(clips, "{ \"slam\": { \"playback\": \"twice\" } }");
            Assert.NotEqual(0, Program.Main(["convert-glb-smd", "--in", glb, "--out", outDir, "--name", "knight", "--clips", clips]));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
