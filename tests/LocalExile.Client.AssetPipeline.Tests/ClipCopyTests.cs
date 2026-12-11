using System.Numerics;
using System.Text;
using LocalExile.Client.AssetPipeline.Mesh;
using Xunit;

namespace LocalExile.Client.AssetPipeline.Tests;

public sealed class ClipCopyTests
{
    // Shaped like a stock version 3 Rig.amd: tab indents, events as name / ms / position, a float count after the events.
    private static readonly string[] AmdLines =
    [
        "version 3",
        "2",
        "\"attack\"",
        "\tonce",
        "\t1000",
        "\t2",
        "\t\"contact\"",
        "\t\t500",
        "\t\t-14.3051 -144.803 -101.684",
        "\t\"swing_sound\"",
        "\t\t750",
        "\t\t0 0 0",
        "\t2",
        "\t0.25 0.5",
        "\"walk\"",
        "\tloop",
        "\t800",
        "\t0",
        "\t0",
        "",
    ];

    private static byte[] AmdBytes(params string[] lines) =>
        new UnicodeEncoding(false, false).GetBytes(string.Join("\r\n", lines));

    private static AstBoneTrack Track(int bone, params float[] frames) =>
        new(
            bone,
            [.. frames.Select(f => new AstVec3Keyframe(f, Vector3.One))],
            [.. frames.Select(f => new AstQuatKeyframe(f, Quaternion.Identity))],
            [.. frames.Select(f => new AstVec3Keyframe(f, new Vector3(f, 0, 0)))]);

    private static AstSkeleton Rig(int lights = 0) =>
        new(
            7,
            [new AstBone("root", -1, Matrix4x4.Identity), new AstBone("arm", 0, Matrix4x4.Identity)],
            [
                new AstAnimationClip("attack", 30, (byte)'o', [Track(0, 0f, 15f, 30f), Track(1, 0f, 10f)]),
                new AstAnimationClip("walk", 30, (byte)'l', [Track(0, 0f, 24f)]),
            ],
            LightCount: lights);

    private static AmdDocument Amd() => PoeAmdFile.Read(AmdBytes(AmdLines));

    [Fact]
    public void AmdRoundTripsByteForByte()
    {
        byte[] bytes = AmdBytes([.. AmdLines[..^1], "BoneGroups 1", "\"arm\"", "1", "arm", ""]);
        AmdDocument doc = PoeAmdFile.Read(bytes);

        Assert.Equal(3, doc.Version);
        Assert.Equal(["attack", "walk"], doc.Clips.Select(c => c.Name));
        Assert.Equal("once", doc.Clips[0].Playback);
        Assert.Equal(1000, doc.Clips[0].LengthMs);
        Assert.Equal(new AmdEvent("contact", 500, "-14.3051 -144.803 -101.684"), doc.Clips[0].Events[0]);
        Assert.Equal(["\t2", "\t0.25 0.5"], doc.Clips[0].RestLines);
        Assert.Equal("loop", doc.Clips[1].Playback);
        Assert.Equal(["BoneGroups 1", "\"arm\"", "1", "arm", ""], doc.TailLines);
        Assert.Equal(bytes, PoeAmdFile.Write(doc));
    }

    [Theory]
    [InlineData("nope", "version N")]
    [InlineData("version 9|0", "N from 1 to 5")]
    [InlineData("version 3|1|\"a\"|\tonce|\t100|\t-1", "no valid event count")]
    [InlineData("version 3|1|\"a\"|\tonce|\t-100|\t0", "no valid length")]
    [InlineData("version 3|3|\"walk\"|\tloop|\t800|\t0|\t0", "count line says 3 clips, found 1")]
    [InlineData("version 3|1|\"walk\"|\tloop|\t800|\t2|\t\"contact\"", "declares 2 events")]
    [InlineData("version 3|1|\"walk\"|\tloop|\tlong|\t0", "no valid length")]
    [InlineData("version 3|1|\"walk\"|\tloop", "no valid length")]
    [InlineData("version 3|0|\"walk\"|\tloop|\t800|\t0", "count line says 0 clips, found 1")]
    [InlineData("version 3|2|\"a\"|\tonce|\t800|\t1|\"b\"|\tonce|\t800|\t0", "clip 'a' declares 1 events")]
    [InlineData("version 3|1|\"walk\"|\tloop|\t800|\t1|\tcontact|\t\t1|\t\t0 0 0", "event 0 has no quoted name")]
    public void AmdReadRejectsBrokenFiles(string text, string message)
    {
        var ex = Assert.Throws<InvalidDataException>(() => PoeAmdFile.Read(AmdBytes(text.Split('|'))));
        Assert.Contains(message, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AmdReadRejectsVersionZeroAndCutsALongFirstLine()
    {
        var zero = Assert.Throws<InvalidDataException>(() => PoeAmdFile.Read(AmdBytes("version 0", "0", "")));
        Assert.Contains("N from 1 to 5", zero.Message, StringComparison.Ordinal);

        string longLine = "version " + new string('7', 60);
        var cut = Assert.Throws<InvalidDataException>(() => PoeAmdFile.Read(AmdBytes(longLine, "0", "")));
        Assert.Contains(longLine[..40] + "...", cut.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(longLine, cut.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AmdReadRejectsLfLineEnds()
    {
        byte[] lf = new UnicodeEncoding(false, false).GetBytes(string.Join("\n", AmdLines));
        var ex = Assert.Throws<InvalidDataException>(() => PoeAmdFile.Read(lf));
        Assert.Contains("CRLF", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AmdKeepsNegativeEventTimes()
    {
        string[] lines = [.. AmdLines];
        lines[7] = "\t\t-20";
        Assert.Equal(-20, PoeAmdFile.Read(AmdBytes(lines)).Clips[0].Events[0].Ms);
    }

    [Fact]
    public void AnAppendedClipGoesBeforeTheFinalLineEnd()
    {
        ClipCopyResult r = PoeClipCopy.CopyWithContact(Rig(), Amd(), "attack", "zz_new", 0.8);
        string text = new UnicodeEncoding(false, false).GetString(PoeAmdFile.Write(r.Amd));
        Assert.DoesNotContain("\r\n\r\n", text, StringComparison.Ordinal);
        Assert.EndsWith("\t0.25 0.5\r\n", text, StringComparison.Ordinal);
        Assert.Equal([""], r.Amd.TailLines);
    }

    [Fact]
    public void AnAppendedClipGoesBeforeTheBoneGroups()
    {
        string[] v5 = [.. AmdLines[..^1], "BoneGroups 1", "\"arm\"", "1", "arm", ""];
        v5[0] = "version 5";
        ClipCopyResult r = PoeClipCopy.CopyWithContact(Rig(), PoeAmdFile.Read(AmdBytes(v5)), "attack", "zz_new", 0.8);
        string text = new UnicodeEncoding(false, false).GetString(PoeAmdFile.Write(r.Amd));
        Assert.True(text.IndexOf("\"zz_new\"", StringComparison.Ordinal) < text.IndexOf("BoneGroups", StringComparison.Ordinal));
        Assert.EndsWith("\r\narm\r\n", text, StringComparison.Ordinal);
        Assert.Equal(3, PoeAmdFile.Read(PoeAmdFile.Write(r.Amd)).Clips.Count);
    }

    [Fact]
    public void AnEmptyPositionLineOfTheLastEventStaysWithItsClip()
    {
        byte[] bytes = AmdBytes("version 3", "1", "\"walk\"", "\tloop", "\t800", "\t1", "\t\"step\"", "\t\t100", "", "");
        AmdDocument doc = PoeAmdFile.Read(bytes);
        Assert.Equal(new AmdEvent("step", 100, ""), doc.Clips[0].Events[0]);
        Assert.Empty(doc.Clips[0].RestLines);
        Assert.Equal([""], doc.TailLines);
    }

    [Theory]
    [InlineData("version 3|0|")]
    [InlineData("version 3|0|foo|")]
    [InlineData("version 5|0|x|BoneGroups 1|\"arm\"|1|arm|")]
    public void AnAmdWithoutClipsRoundTrips(string text)
    {
        byte[] bytes = AmdBytes(text.Split('|'));
        AmdDocument doc = PoeAmdFile.Read(bytes);
        Assert.Empty(doc.Clips);
        Assert.Equal(bytes, PoeAmdFile.Write(doc));
    }

    [Fact]
    public void AmdReadSkipsAByteOrderMark()
    {
        byte[] bytes = AmdBytes(AmdLines);
        AmdDocument doc = PoeAmdFile.Read([0xFF, 0xFE, .. bytes]);
        Assert.Equal(2, doc.Clips.Count);
        Assert.Equal(bytes, PoeAmdFile.Write(doc));
    }

    [Fact]
    public void AmdWriteRejectsAQuoteInAName()
    {
        AmdDocument doc = Amd();
        AmdDocument bad = doc with { Clips = [doc.Clips[0] with { Name = "a\"b" }] };
        var ex = Assert.Throws<ArgumentException>(() => PoeAmdFile.Write(bad));
        Assert.Equal("doc", ex.ParamName);
    }

    [Fact]
    public void AmdWriteRejectsALineBreakInAnyString()
    {
        AmdDocument doc = Amd();
        AmdClip c = doc.Clips[0];
        AmdDocument[] bad =
        [
            doc with { Clips = [c with { Events = [c.Events[0] with { Position = "0 0\n0" }] }] },
            doc with { Clips = [c with { Events = [c.Events[0] with { Name = "con\rtact" }] }] },
            doc with { Clips = [c with { Playback = "once\r\n" }] },
            doc with { Clips = [c with { Indent = "\n" }] },
            doc with { Clips = [c with { RestLines = ["\t0\r\n\"x\""] }] },
            doc with { TailLines = ["Bone\nGroups"] },
        ];
        foreach (AmdDocument d in bad)
        {
            Assert.Throws<ArgumentException>(() => PoeAmdFile.Write(d));
        }
    }

    [Fact]
    public void CopyMovesTheContactAndWarpsKeysAndEvents()
    {
        AstSkeleton rig = Rig();
        AmdDocument amd = Amd();

        ClipCopyResult r = PoeClipCopy.CopyWithContact(rig, amd, "attack", "zz_attack_late", 0.8);

        Assert.Equal(2, r.Index);
        Assert.Equal(1000, r.LengthMs);
        Assert.Equal(800, r.ContactMs);
        Assert.Equal(["attack", "walk", "zz_attack_late"], r.Skeleton.Animations.Select(a => a.Name));
        Assert.Equal(["attack", "walk", "zz_attack_late"], r.Amd.Clips.Select(c => c.Name));

        // 30 frames, contact at 0.5: frame 15 (the contact) -> 24, frame 10 (u 1/3) -> 16, ends stay.
        AstAnimationClip copy = r.Skeleton.Animations[2];
        Assert.Equal([0f, 24f, 30f], copy.Tracks[0].RotationKeys.Select(k => k.Frame));
        Assert.Equal([0f, 24f, 30f], copy.Tracks[0].ScaleKeys.Select(k => k.Frame));
        Assert.Equal([0f, 24f, 30f], copy.Tracks[0].TranslationKeys.Select(k => k.Frame));
        Assert.Equal(16f, copy.Tracks[1].TranslationKeys[1].Frame, 4);
        Assert.Equal(15f, copy.Tracks[0].TranslationKeys[1].Value.X); // poses keep their values, only times move
        Assert.Equal((byte)'o', copy.Playback);

        AmdClip meta = r.Amd.Clips[2];
        Assert.Equal([new AmdEvent("contact", 800, "-14.3051 -144.803 -101.684"), new AmdEvent("swing_sound", 900, "0 0 0")], meta.Events);
        Assert.Equal(amd.Clips[0].RestLines, meta.RestLines);

        // The inputs are untouched and the stock clips keep their place.
        Assert.Equal(15f, rig.Animations[0].Tracks[0].RotationKeys[1].Frame);
        Assert.Equal(2, amd.Clips.Count);
        Assert.Same(rig.Animations[0], r.Skeleton.Animations[0]);
    }

    [Fact]
    public void SparseTracksKeepTheirPoseAtTheMovedContact()
    {
        AstSkeleton rig = Rig();
        AstBoneTrack sparse = Track(0, 0f, 30f) with
        {
            RotationKeys = [new(0f, Quaternion.Identity), new(30f, Quaternion.CreateFromAxisAngle(Vector3.UnitY, 1f))],
            ScaleKeys = [new(0f, Vector3.One), new(30f, Vector3.One * 3f)],
        };
        rig = rig with { Animations = [rig.Animations[0] with { Tracks = [sparse] }, rig.Animations[1]] };

        ClipCopyResult result = PoeClipCopy.CopyWithContact(rig, Amd(), "attack", "zz_late", 0.8);
        AstBoneTrack copy = PoeAstWriter.Read(PoeAstWriter.WriteV7(result.Skeleton)).Animations[2].Tracks[0];
        Assert.Equal([0f, 24f, 30f], copy.TranslationKeys.Select(k => k.Frame));
        Assert.Equal(15f, copy.TranslationKeys[1].Value.X);
        Assert.Equal(new Vector3(2f), copy.ScaleKeys[1].Value);
        Assert.Equal(MathF.Sin(0.25f), copy.RotationKeys[1].Value.Y, 5);
        Assert.Equal(2, sparse.TranslationKeys.Count);
    }

    [Fact]
    public void ACopyCanAlsoMoveTheContactEarlier()
    {
        ClipCopyResult r = PoeClipCopy.CopyWithContact(Rig(), Amd(), "attack", "zz_fast", 0.25);
        Assert.Equal(250, r.ContactMs);
        Assert.Equal([0f, 7.5f, 30f], r.Skeleton.Animations[2].Tracks[0].RotationKeys.Select(k => k.Frame));
        Assert.Equal(625, r.Amd.Clips[2].Events[1].Ms); // 0.75 -> 0.25 + 0.25 * 0.75 / 0.5
    }

    [Fact]
    public void TheCopyWritesAndReadsBackAsAVersion7Rig()
    {
        ClipCopyResult r = PoeClipCopy.CopyWithContact(Rig(), Amd(), "attack", "zz_attack_late", 0.8);
        AstSkeleton back = PoeAstWriter.Read(PoeAstWriter.WriteV7(r.Skeleton));
        Assert.Equal(7, back.Version);
        Assert.Equal(["attack", "walk", "zz_attack_late"], back.Animations.Select(a => a.Name));
        Assert.Equal([0f, 24f, 30f], back.Animations[2].Tracks[0].RotationKeys.Select(k => k.Frame));
        Assert.Equal(r.Amd, PoeAmdFile.Read(PoeAmdFile.Write(r.Amd)), new AmdComparer());
    }

    [Theory]
    [InlineData("zz_new", "nope", 0.8, "no clip named 'nope'")]
    [InlineData("aaa", "attack", 0.8, "must sort after every clip")]
    [InlineData("walj", "attack", 0.8, "must sort after every clip")]
    [InlineData("WALK", "attack", 0.8, "already has a clip named 'WALK'")]
    [InlineData("zz new", "attack", 0.8, "printable ASCII")]
    [InlineData("zz\"q", "attack", 0.8, "printable ASCII")]
    [InlineData("", "attack", 0.8, "printable ASCII")]
    [InlineData("zz_new", "walk", 0.8, "exactly one 'contact' event")]
    [InlineData("zz_new", "attack", 0.0, "between 0 and 1")]
    [InlineData("zz_new", "attack", 1.0, "between 0 and 1")]
    [InlineData("zz_new", "attack", double.NaN, "between 0 and 1")]
    [InlineData("zz_new", "attack", 0.0001, "would land at 0 ms")]
    public void CopyRejectsWhatWouldBreakTheRig(string name, string source, double fraction, string message)
    {
        var ex = Assert.ThrowsAny<ArgumentException>(() => PoeClipCopy.CopyWithContact(Rig(), Amd(), source, name, fraction));
        Assert.Contains(message, ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(1000)]
    public void CopyNeedsExactlyOneContactInsideTheClip(int extraContactOrMs)
    {
        AmdDocument amd = Amd();
        AmdClip attack = amd.Clips[0];
        AmdEvent[] events = extraContactOrMs == 2
            ? [.. attack.Events, new AmdEvent("contact", 600, "0 0 0")]
            : [attack.Events[0] with { Ms = extraContactOrMs }, attack.Events[1]];
        AmdDocument bad = amd with { Clips = [attack with { Events = events }, amd.Clips[1]] };

        var ex = Assert.Throws<ArgumentException>(() => PoeClipCopy.CopyWithContact(Rig(), bad, "attack", "zz_new", 0.8));
        Assert.Contains("exactly one 'contact' event", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CopyRejectsARigWithLightsOrAnotherRigsAmd()
    {
        var lights = Assert.Throws<ArgumentException>(() => PoeClipCopy.CopyWithContact(Rig(lights: 1), Amd(), "attack", "zz_new", 0.8));
        Assert.Contains("light", lights.Message, StringComparison.Ordinal);

        AmdDocument amd = Amd();
        AmdDocument other = amd with { Clips = [amd.Clips[1], amd.Clips[0]] };
        var mismatch = Assert.Throws<ArgumentException>(() => PoeClipCopy.CopyWithContact(Rig(), other, "attack", "zz_new", 0.8));
        Assert.Contains("different clips", mismatch.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1033, true)]
    [InlineData(967, true)]
    [InlineData(1034, false)]
    [InlineData(966, false)]
    public void CopyNeedsKeysAndAmdLengthToAgreeWithinAFrame(int amdLengthMs, bool ok)
    {
        AmdDocument amd = Amd();
        AmdDocument other = amd with { Clips = [amd.Clips[0] with { LengthMs = amdLengthMs }, amd.Clips[1]] };
        if (ok)
        {
            Assert.Equal(2, PoeClipCopy.CopyWithContact(Rig(), other, "attack", "zz_new", 0.8).Index);
            return;
        }

        var ex = Assert.Throws<ArgumentException>(() => PoeClipCopy.CopyWithContact(Rig(), other, "attack", "zz_new", 0.8));
        Assert.Contains("keys end at 1000 ms", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CopyRejectsAClipWithoutKeyTime()
    {
        AstSkeleton rig = Rig();
        AstSkeleton still = rig with { Animations = [rig.Animations[0] with { Tracks = [Track(0, 0f)] }, rig.Animations[1]] };
        var ex = Assert.Throws<ArgumentException>(() => PoeClipCopy.CopyWithContact(still, Amd(), "attack", "zz_new", 0.8));
        Assert.Contains("no keys after frame 0", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheClipLengthCountsEveryKeyArray()
    {
        AstSkeleton rig = Rig();
        var moveOnly = new AstBoneTrack(0, [], [], [new AstVec3Keyframe(0f, Vector3.Zero), new AstVec3Keyframe(15f, Vector3.One), new AstVec3Keyframe(30f, Vector3.One)]);
        AstSkeleton moving = rig with { Animations = [rig.Animations[0] with { Tracks = [moveOnly] }, rig.Animations[1]] };
        ClipCopyResult r = PoeClipCopy.CopyWithContact(moving, Amd(), "attack", "zz_new", 0.8);
        Assert.Equal([0f, 24f, 30f], r.Skeleton.Animations[2].Tracks[0].TranslationKeys.Select(k => k.Frame));
    }

    [Fact]
    public void WarpKeepsKeyOrderAndEnds()
    {
        Assert.Equal(0, PoeClipCopy.Warp(0, 0.5, 0.8));
        Assert.Equal(1, PoeClipCopy.Warp(1, 0.5, 0.8), 12);
        Assert.Equal(0.8, PoeClipCopy.Warp(0.5, 0.5, 0.8), 12);
        double[] w = [.. Enumerable.Range(0, 101).Select(i => PoeClipCopy.Warp(i / 100.0, 0.644, 0.85))];
        Assert.True(w.Zip(w.Skip(1)).All(p => p.First < p.Second));
    }

    [Fact]
    public void CliCopiesAClipIntoAnotherFolder()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lece-copyclip-" + Guid.NewGuid().ToString("N"));
        string outDir = Path.Combine(dir, "out");
        Directory.CreateDirectory(dir);
        try
        {
            string ast = Path.Combine(dir, "Rig.ast");
            string amd = Path.Combine(dir, "Rig.amd");
            File.WriteAllBytes(ast, PoeAstWriter.WriteV7(Rig()));
            File.WriteAllBytes(amd, AmdBytes(AmdLines));

            string[] Args(string contact, string to) =>
                ["copy-clip", "--ast", ast, "--amd", amd, "--from", "attack", "--name", "zz_late", "--contact", contact, "--out", to];

            Assert.Equal(0, Program.Main(Args("0.8", outDir)));
            Assert.Equal(["attack", "walk", "zz_late"], PoeAstWriter.Read(File.ReadAllBytes(Path.Combine(outDir, "Rig.ast"))).Animations.Select(a => a.Name));
            Assert.Equal(800, PoeAmdFile.Read(File.ReadAllBytes(Path.Combine(outDir, "Rig.amd"))).Clips[2].Events[0].Ms);

            Assert.Equal(2, Program.Main(Args("0,8", Path.Combine(dir, "out2"))));
            Assert.Equal(2, Program.Main(Args("-0.5", Path.Combine(dir, "out2"))));
            byte[] before = File.ReadAllBytes(ast);
            Assert.Equal(2, Program.Main(Args("0.8", dir)));
            Assert.Equal(before, File.ReadAllBytes(ast));

            // The .amd elsewhere: only the .ast would be overwritten, and that is refused too.
            string sub = Path.Combine(dir, "sub");
            Directory.CreateDirectory(sub);
            File.Move(amd, Path.Combine(sub, "Rig.amd"));
            amd = Path.Combine(sub, "Rig.amd");
            Assert.Equal(2, Program.Main(Args("0.8", dir)));
            Assert.Equal(before, File.ReadAllBytes(ast));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class AmdComparer : IEqualityComparer<AmdDocument>
    {
        public bool Equals(AmdDocument? x, AmdDocument? y) =>
            x is not null && y is not null && PoeAmdFile.Write(x).AsSpan().SequenceEqual(PoeAmdFile.Write(y));

        public int GetHashCode(AmdDocument obj) => 0;
    }
}
