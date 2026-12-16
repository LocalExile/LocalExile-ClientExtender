using System.Numerics;
using System.Text;
using LocalExile.Client.AssetPipeline.Animation;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Mesh;
using Xunit;

namespace LocalExile.Client.AssetPipeline.Tests;

public sealed class PlayerAnimationTests
{
    private static AstAnimationClip Wave(string name) => new(name, 30, (byte)'o',
        [new(0, [new(0, Vector3.One), new(30, new Vector3(1, 2, 3))],
            [new(0, Quaternion.Identity), new(30, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.7f))],
            [new(0, Vector3.Zero), new(30, new(5, 1, 7))])]);

    [Fact]
    public void StockPlayerRoundTrips()
    {
        string root = Environment.GetEnvironmentVariable("LOCALEXILE_EXTRACTED_FILES") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Git/LocalExile/Tools/re/out/full/content/files");
        if (!Directory.Exists(root))
        {
            if (Environment.GetEnvironmentVariable("LOCALEXILE_STOCK_CLIENT_DIR") is not { Length: > 0 } stockRoot) return;
            root = stockRoot;
        }
        using var source = new DirectoryDat64Source(root);
        Assert.Equal(7, CharacterRigCatalog.Players.Count);
        foreach (var player in CharacterRigCatalog.Players)
        {
            byte[] Read(string path) => source.ReadStockAsset(path) ?? throw new FileNotFoundException(path);
            Assert.Contains(player.Attribute + "NoWind", Encoding.Unicode.GetString(Read(player.AoPath)), StringComparison.OrdinalIgnoreCase);
            Assert.Contains(player.AmdPath, Encoding.Unicode.GetString(Read(player.ControllerPath)), StringComparison.OrdinalIgnoreCase);
            var stock = Read(player.AstPath);
            var rig = new PoeAstV12Patcher(stock, source.OozWorker);
            var scene = GlbParser.Parse(rig.ExportRig());
            Assert.Equal(rig.Skeleton.Bones.Select(b => b.Name), scene.Nodes!.Select(n => n.Name));
            Assert.Equal(rig.Skeleton.Bones.Select(b => b.ParentIndex), scene.Nodes!.Select(n => n.ParentIndex));
            Assert.InRange(PoeGlbRoundTrip.RestPoseError(scene), 0, 0.001f);
            var animated = GlbParser.Parse(PoeToGlbExporter.ExportRig(rig.Skeleton with { Animations = [Wave("test")] }));
            var clip = PlayerClipCompiler.Compile(rig.Skeleton, animated, new("test", "test.glb", []));
            var wave = Wave("test").Tracks[0];
            Assert.Equal(wave.ScaleKeys, clip.Tracks[0].ScaleKeys);
            Assert.Equal(wave.TranslationKeys, clip.Tracks[0].TranslationKeys);
            Assert.Equal(wave.RotationKeys.Count, clip.Tracks[0].RotationKeys.Count);
            for (int i = 0; i < wave.RotationKeys.Count; ++i)
            {
                var key = clip.Tracks[0].RotationKeys[i];
                Assert.Equal(wave.RotationKeys[i].Frame, key.Frame);
                Assert.Equal(1f, Math.Abs(Quaternion.Dot(wave.RotationKeys[i].Value, key.Value)), 5);
            }

            var result = rig.Append([clip]);
            var after = new PoeAstV12Patcher(result, source.OozWorker);
            var info = PoeAstV12Patcher.Verify(result, source.OozWorker);
            Assert.Equal("test", info.AnimationNames[^1]);
            var original = rig.Decompress();
            var raw = after.Decompress();
            Assert.True(raw.AsSpan(0, original.Length).SequenceEqual(original));
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            PoeAstWriter.WriteTracks(writer, clip, info.BoneCount, 12);
            Assert.True(raw.AsSpan(original.Length).SequenceEqual(stream.ToArray()));
            int untouched = 0;
            int chunkCount = (original.Length + 0x3ffff) / 0x40000;
            for (int i = 0; i < original.Length / 0x40000; ++i)
                untouched += BitConverter.ToInt32(stock, rig.PayloadOffset - 4 * (chunkCount - i));
            Assert.True(result.AsSpan(after.PayloadOffset, untouched).SequenceEqual(stock.AsSpan(rig.PayloadOffset, untouched)));
            var amd = Read(player.AmdPath);
            if (player.ClassName == "witch")
            {
                const string derived = "moving_shield_down";
                Assert.Equal("moving_shield", rig.Skeleton.Animations.Single(a => a.Name == derived).SecondName);
                var reference = GlbParser.Parse(rig.ExportRig(derived));
                var animation = Assert.Single(reference.Animations!);
                var height = animation.Channels.Single(c => c.TargetNodeIndex == 0 && c.Path == "translation");
                Assert.All(Enumerable.Range(0, height.InputTimes.Count), i =>
                    Assert.InRange(height.OutputValues[3 * i + 1], 84.33f, 84.35f));
                var compiled = PlayerClipCompiler.Compile(rig.Skeleton, reference, new("copy", "derived.glb", []));
                AssertReferenceKeys(animation, compiled);

                var bow = new ClipContacts(1066, [399], Events: new() { ["arrow_appear"] = [766] });
                var stockAmd = PoeAmdFile.Read(amd);
                Assert.Equal("arrow_appear", stockAmd.Clips.Single(c => c.Name == "attack1_bow").Events[0].Name);
                PoeAmdMerger.Verify(PoeAstWriter.Inspect(stock), stockAmd, new(new() { ["attack1_bow"] = bow }));
                var contacts = new RigContacts(Actions: new() { ["Default"] = new() { ["WaveAct"] = [new("test")] } });
                PoeActPatcher.Patch(Read(player.ActPath), contacts, player.AoPath, out var canonical);
                var json = AnimationContactsExporter.Write(new(1, new() { [player.AoPath] = canonical }));
                Assert.Equal("Unarmed", Assert.Single(AnimationContactsExporter.Read(json).Rigs[player.AoPath].Actions!).Key);
            }
            byte[] merged = PoeAmdMerger.Append(amd, [clip]);
            PoeAmdMerger.Verify(info, PoeAmdFile.Read(merged));
            Assert.Throws<InvalidDataException>(() => PoeAmdMerger.Append(merged, [clip]));
            var timing = new RigContacts(Views: new() { ["short_test"] = new("test", 0, 500) },
                Actions: new() { ["Shield"] = new() { ["TestAction"] = [new("short_test", BudgetSeconds: 0.4)] } },
                MeleeWindows: new() { ["test"] = [[200, 300]] });
            byte[] act = PoeActPatcher.Patch(Read(player.ActPath), timing, player.AoPath);
            PoeActPatcher.Verify(act, player.AoPath, timing);
            byte[] controller = PoeActPatcher.PatchController(Read(player.ControllerPath), timing, new Dictionary<string, int> { ["test"] = 1000 });
            Assert.Contains("short_test", Encoding.Unicode.GetString(controller), StringComparison.Ordinal);
        }
    }

    private static void AssertReferenceKeys(GlbAnimationClip source, AstAnimationClip compiled)
    {
        foreach (var channel in source.Channels)
        {
            var track = compiled.Tracks[channel.TargetNodeIndex];
            var values = channel.OutputValues;
            for (int i = 0; i < channel.InputTimes.Count; ++i)
            {
                float frame = channel.InputTimes[i] * compiled.Fps;
                if (channel.Path == "rotation")
                {
                    int p = 4 * i;
                    var expected = new Quaternion(-values[p + 2], values[p], -values[p + 1], values[p + 3]);
                    var key = track.RotationKeys[i];
                    Assert.Equal(frame, key.Frame, 4);
                    Assert.Equal(1f, Math.Abs(Quaternion.Dot(expected, key.Value)), 5);
                }
                else
                {
                    int p = 3 * i;
                    bool scale = channel.Path == "scale";
                    var expected = scale ? new Vector3(values[p + 2], values[p], values[p + 1])
                        : new Vector3(-values[p + 2], values[p], -values[p + 1]);
                    var key = (scale ? track.ScaleKeys : track.TranslationKeys)[i];
                    Assert.Equal(frame, key.Frame, 4);
                    Assert.Equal(expected, key.Value);
                }
            }
        }
    }

    [Fact]
    public void SingleKeyAtZeroCompilesAsOneFrame()
    {
        var pose = Wave("pose") with { Tracks = [new(0, [], [], [new(0, new Vector3(1, 2, 3))])] };
        var skeleton = new AstSkeleton(12, [new("root", -1, Matrix4x4.Identity)], [pose]);
        var scene = GlbParser.Parse(PoeToGlbExporter.ExportRig(skeleton));
        var patch = new AnimationClipPatch("hold", "pose.glb", []);
        var clip = PlayerClipCompiler.Compile(skeleton, scene, patch, out int length);
        Assert.Equal(33, length);
        Assert.Equal(1f, clip.Tracks[0].TranslationKeys[^1].Frame);
        Assert.Equal(new Vector3(1, 2, 3), clip.Tracks[0].TranslationKeys[^1].Value);
        Assert.Equal(33, Assert.Single(PoeAmdFile.Read(PoeAstWriter.BuildAmd([clip])).Clips).LengthMs);
        Assert.Throws<InvalidDataException>(() => PlayerClipCompiler.Compile(skeleton, scene, patch with { LengthMs = 0 }));
    }

    [Fact]
    public void EventComparisonPreservesMultiplicity()
    {
        var clip = Wave("bow") with { Events = [new("arrow_appear", 766, default), new("contact", 399, default),
            new("arrow_appear", 766, default)] };
        var amd = PoeAmdFile.Read(PoeAstWriter.BuildAmd([clip]));
        var info = new AstValidationInfo(12, 1, 1, ["bow"]);
        var timing = new ClipContacts(1000, [399], Events: new() { ["arrow_appear"] = [766, 766] });
        var rig = new RigContacts(new() { ["bow"] = timing });
        PoeAmdMerger.Verify(info, amd, rig);
        timing.Events!["arrow_appear"] = [766];
        Assert.Throws<InvalidDataException>(() => PoeAmdMerger.Verify(info, amd, rig));
    }

    [Fact]
    public void ExpandedAliasesClaimTheSameResources()
    {
        static AnimationPatchInput Input(string id, string key, AnimationRigPatch patch) =>
            new(new(1, id, new() { [key] = patch }), new Dictionary<string, GlbScene>());
        var first = Input("all", "all-players", new([new("Wave", "wave.glb", [])],
            Actions: new() { ["Default"] = new() { ["WaveAction"] = [new("Wave")] } }));
        var second = Input("witch", "Metadata/Characters/Int/Int.ao", new(Views: new() { ["wave"] = new("idle") },
            Actions: new() { ["Unarmed"] = new() { ["waveaction"] = [new("idle")] } }));
        var conflicts = AnimationPatchMerger.Conflicts([first, second]);
        Assert.Equal(2, conflicts.Count);
        Assert.All(conflicts, c => Assert.Equal(("all", "witch"), (c.First, c.Second)));
    }

    [Fact]
    public void ContactsContract()
    {
        var valid = new ClipContacts(850, [320], [[0, 10, 0]], new() { ["contact"] = [320], ["sound"] = [150] }, 412, 680);
        static AnimationContactsOverlay Wrap(RigContacts rig) => new(1, new() { ["Metadata/Characters/Int/Int.ao"] = rig });
        static void Reject(RigContacts rig) => Assert.Throws<InvalidDataException>(() => AnimationContactsExporter.Write(Wrap(rig)));
        var overlay = Wrap(new(new() { ["Slash"] = valid }, new() { ["Fast"] = new("Slash", 0, 600) },
            new() { ["Default"] = new() { ["Act"] = [new("Slash", BudgetSeconds: .85)] } }, new() { ["Slash"] = [[.25, .45]] }));
        byte[] data = AnimationContactsExporter.Write(overlay);
        Assert.Equal("""{"schemaVersion":1,"rigs":{"Metadata/Characters/Int/Int.ao":{"clips":{"Slash":{"lengthMs":850,"contactsMs":[320],"positions":[[0,10,0]],"events":{"contact":[320],"sound":[150]},"index":412,"cancelMs":680}},"views":{"Fast":{"source":"Slash","beginMs":0,"endMs":600}},"actions":{"Default":{"Act":[{"animation":"Slash","budgetSeconds":0.85}]}},"meleeWindows":{"Slash":[[0.25,0.45]]}}}}""",
            Encoding.UTF8.GetString(data));
        Assert.Equal(data, AnimationContactsExporter.Write(AnimationContactsExporter.Read(data)));
        foreach (var bad in new ClipContacts[]
        {
            valid with { LengthMs = 0 }, valid with { ContactsMs = null! }, valid with { ContactsMs = [3, 1], Events = null },
            valid with { ContactsMs = [-1] }, valid with { ContactsMs = [851] }, valid with { Positions = [[1, 2]] },
            valid with { Positions = [[float.NaN, 0, 0]] }, valid with { CancelMs = -1 }, valid with { CancelMs = 851 },
            valid with { Events = new() { ["contact"] = [] } }, valid with { Events = new() { ["lock_cancelling"] = [681] } },
            valid with { Events = new() { ["sound"] = null! } }, valid with { Events = new() { ["sound"] = [900] } },
            valid with { Events = new() { [" "] = [] } },
        }) Reject(new(new() { ["Slash"] = bad }));
        Reject(new(new() { [" "] = valid }));
        foreach (var bad in new double[][] { [2, 1], [-1, 2], [1], [0, double.PositiveInfinity] })
            Reject(new(MeleeWindows: new() { ["test"] = [bad] }));
        foreach (var bad in new ClipView[] { new(" "), new("test", -1), new("test", 5, 5) })
            Reject(new(Views: new() { ["test"] = bad }));
        foreach (var bad in new ActionEntry[][] { [], [new()], [new("x", "y")], [new("x", BudgetSeconds: 0)], [null!] })
            Reject(new(Actions: new() { ["Default"] = new() { ["action"] = bad } }));
        foreach (string json in new[] { "null", "{}", "{", """{"schemaVersion":2,"rigs":{}}""", """{"schemaVersion":1,"rigs":{" ":{}}}""" })
            Assert.Throws<InvalidDataException>(() => AnimationContactsExporter.Read(Encoding.UTF8.GetBytes(json)));
    }

    [Fact]
    public void CompilerRejectsMissingRootUnknownChannelsAndNonFiniteKeys()
    {
        var skeleton = new AstSkeleton(12, [new("root", -1, Matrix4x4.Identity)], [Wave("source")]);
        var scene = GlbParser.Parse(PoeToGlbExporter.ExportRig(skeleton));
        var anim = scene.Animations![0];
        var patch = new AnimationClipPatch("new", "wave.glb", [], LengthMs: 500);
        void Reject(GlbScene input) => Assert.Throws<InvalidDataException>(() => PlayerClipCompiler.Compile(skeleton, input, patch));
        Reject(scene with { Nodes = [scene.Nodes![0] with { Name = "bad" }] });
        Reject(scene with { Nodes = [scene.Nodes![0] with { Name = "other" }, scene.Nodes[0]] });
        foreach (float v in new[] { float.NaN, 0, float.PositiveInfinity })
        {
            var channel = anim.Channels.First(c => c.Path == "rotation") with { OutputValues = [0, 0, 0, v, 0, 0, 0, 1] };
            Reject(scene with { Animations = [anim with { Channels = [channel] }] });
        }
        var clip = PlayerClipCompiler.Compile(skeleton, scene, patch);
        Assert.Equal(15, clip.Tracks[0].TranslationKeys[^1].Frame);
        Assert.Equal(new Vector3(5, 1, 7), clip.Tracks[0].TranslationKeys[^1].Value);

        // Multi-skin GLB must validate every skin and reject out-of-range joint indices.
        var validSkin = new GlbSkin("s0", [0], [Matrix4x4.Identity], 0);
        var badIndexSkin = new GlbSkin("s1", [99], [Matrix4x4.Identity], 0);
        Reject(scene with { Skins = [validSkin, badIndexSkin] });
        var extraNodeScene = scene with
        {
            Nodes = [scene.Nodes![0], scene.Nodes[0] with { Index = 1, Name = "extra", ParentIndex = 0 }],
            Skins = [validSkin, new GlbSkin("s1", [1], [Matrix4x4.Identity], 0)],
        };
        Reject(extraNodeScene);

        // Melee window exceeding resolved clip duration (explicit or derived from GLB) must fail closed.
        Assert.Throws<InvalidDataException>(() =>
            PlayerClipCompiler.Compile(skeleton, scene, patch with { LengthMs = 500, MeleeWindows = [[200, 600]] }));
        Assert.Throws<InvalidDataException>(() =>
            PlayerClipCompiler.Compile(skeleton, scene, new("new", "wave.glb", [], MeleeWindows: [[200, 1500]])));
    }

    [Fact]
    public void PatchersAndDocumentsRejectMalformedBindingsOutOfRangeMeleeWindowsAndDirectMergeConflicts()
    {
        byte[] act = Encoding.Unicode.GetBytes("\uFEFFanimated_object \"Metadata/Characters/Int/Int.ao\"\r\n{\r\n\tIdle = \"idle\";\r\n}\r\n");
        byte[] controller = Encoding.Unicode.GetBytes("\uFEFFAnimationController\r\n{\r\n}\r\nMelee\r\n{\r\n\tanimations = '[]'\r\n}\r\n");
        var lengths = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["idle"] = 1000 };

        // Odd UTF-16LE byte counts must fail closed.
        Assert.Throws<InvalidDataException>(() => PoeActPatcher.Patch(act.AsSpan(..^1), new RigContacts(), "Metadata/Characters/Int/Int.ao"));
        Assert.Throws<InvalidDataException>(() => PoeActPatcher.PatchController(controller.AsSpan(..^1), new RigContacts(), lengths));

        // Direct Patch calls must reject injectable ACT tokens and malformed entries.
        Assert.Throws<InvalidDataException>(() => PoeActPatcher.Patch(act,
            new RigContacts(Actions: new() { ["Unarmed"] = new() { ["Bad\"; Evil = \"x"] = [new("idle")] } }),
            "Metadata/Characters/Int/Int.ao"));
        Assert.Throws<InvalidDataException>(() => PoeActPatcher.Patch(act,
            new RigContacts(Actions: new() { ["Unarmed"] = new() { ["Ok"] = [new("idle\"\r\nBad = \"x")] } }),
            "Metadata/Characters/Int/Int.ao"));
        Assert.Throws<InvalidDataException>(() => PoeActPatcher.Patch(act,
            new RigContacts(Actions: new() { ["Unarmed"] = new() { ["Ok"] = [new("idle", BudgetSeconds: -1)] } }),
            "Metadata/Characters/Int/Int.ao"));

        // Direct PatchController calls must validate view bounds and melee clip lengths instead of throwing KeyNotFoundException or writing > 1.0 keyframes.
        Assert.Throws<InvalidDataException>(() => PoeActPatcher.PatchController(controller,
            new RigContacts(Views: new() { ["bad"] = new("idle", -10, 500) }), lengths));
        Assert.Throws<InvalidDataException>(() => PoeActPatcher.PatchController(controller,
            new RigContacts(Views: new() { ["bad"] = new("idle", 500, 400) }), lengths));
        Assert.Throws<InvalidDataException>(() => PoeActPatcher.PatchController(controller,
            new RigContacts(MeleeWindows: new() { ["missing_clip"] = [[100, 200]] }), lengths));
        Assert.Throws<InvalidDataException>(() => PoeActPatcher.PatchController(controller,
            new RigContacts(MeleeWindows: new() { ["idle"] = [[100, 1200]] }), lengths));
        Assert.Throws<InvalidDataException>(() => PoeActPatcher.PatchController(controller,
            new RigContacts(MeleeWindows: new() { ["idle"] = [] }), lengths));

        // Intra-rig case/canonical duplicates and melee window overflow fail document validation directly.
        Assert.Throws<InvalidDataException>(() => new AnimationPatchDocument(1, "m", new()
        {
            ["witch"] = new([new("Wave", "w.glb", [], LengthMs: 500, MeleeWindows: [[100, 600]])]),
        }).Validate());
        Assert.Throws<InvalidDataException>(() => new AnimationPatchDocument(1, "m", new()
        {
            ["witch"] = new(Views: new() { ["Fast"] = new("idle"), ["fast"] = new("idle") }),
        }).Validate());
        Assert.Throws<InvalidDataException>(() => new AnimationPatchDocument(1, "m", new()
        {
            ["witch"] = new([new("Wave", "w.glb", [])], Views: new() { ["wave"] = new("idle") }),
        }).Validate());
        Assert.Throws<InvalidDataException>(() => new AnimationPatchDocument(1, "m", new()
        {
            ["witch"] = new(Actions: new()
            {
                ["Default"] = new() { ["Act"] = [new("idle")] },
                ["Unarmed"] = new() { ["act"] = [new("idle")] },
            }),
        }).Validate());
    }

    [Fact]
    public void ResolveOozWorkerDiscoversWorkerFromGgpkDataBundles2AndExtractedTree()
    {
        string temp = Directory.CreateTempSubdirectory("ooz-worker-").FullName;
        string? prior = Environment.GetEnvironmentVariable("LOCALEXILE_OOZ_WORKER");
        try
        {
            Environment.SetEnvironmentVariable("LOCALEXILE_OOZ_WORKER", null);
            string worker = Path.Combine(temp, "Tools", "ooz", "ooz_worker.mjs");
            Directory.CreateDirectory(Path.GetDirectoryName(worker)!);
            File.WriteAllText(worker, "// worker");
            string client = Path.Combine(temp, "Client");
            string ggpk = Path.Combine(client, "Content.ggpk");
            string data = Path.Combine(client, "Data");
            string bundles2 = Path.Combine(client, "Bundles2");
            string extracted = Path.Combine(temp, "Tools", "re", "out", "full", "content", "files");
            Directory.CreateDirectory(data);
            Directory.CreateDirectory(bundles2);
            Directory.CreateDirectory(extracted);
            File.WriteAllBytes(ggpk, []);

            foreach (string path in new[] { client, ggpk, data, bundles2, extracted })
                Assert.Equal(worker, DirectoryDat64Source.ResolveOozWorker(path));

            using var overridden = new DirectoryDat64Source(client, Path.Combine(temp, "custom.mjs"));
            Assert.Equal(Path.Combine(temp, "custom.mjs"), overridden.OozWorker);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LOCALEXILE_OOZ_WORKER", prior);
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void BlendResamplesSparseLinearAndStepPreservesFrame31Transition()
    {
        var bindMatrix = Matrix4x4.CreateScale(new Vector3(1, 2, 1)) *
            Matrix4x4.CreateFromQuaternion(Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.5f)) *
            Matrix4x4.CreateTranslation(new Vector3(0, 10, 0));
        var skeleton = new AstSkeleton(12, [new("root", -1, Matrix4x4.Identity), new("arm", 0, bindMatrix)], []);

        // Sparse 2-key LINEAR motion (0 -> 10 over 1000 ms) with full BlendOutMs = 1000 must preserve interior peak (~2.5 at frame 15).
        var baseScene = GlbParser.Parse(PoeToGlbExporter.ExportRig(skeleton));
        var sparseLinear = baseScene with
        {
            Animations = [new("swing", 1f, [new(0, "translation", "LINEAR", [0f, 1f], [0f, 0f, 0f, 10f, 0f, 0f])])],
        };
        var blended = PlayerClipCompiler.Compile(skeleton, sparseLinear, new("swing", "swing.glb", [], BlendOutMs: 1000));
        var mid = blended.Tracks[0].TranslationKeys.Single(k => MathF.Abs(k.Frame - 15f) < 0.001f);
        Assert.InRange(mid.Value.Y, 2.49f, 2.51f);
        Assert.Equal(0f, blended.Tracks[0].TranslationKeys[0].Value.Y, 4);
        Assert.Equal(0f, blended.Tracks[0].TranslationKeys[^1].Value.Y, 4);

        // Unanimated child bone inherits exact non-identity bind pose.
        Assert.Equal(new Vector3(0, 10, 0), blended.Tracks[1].TranslationKeys[0].Value);
        Assert.Equal(new Vector3(1, 2, 1), blended.Tracks[1].ScaleKeys[0].Value);

        // STEP transition at frame 31 must produce a distinct timestamp in float32 seconds on ExportRig round-trip.
        var stepScene = sparseLinear with
        {
            Animations = [new("snap", 31f / 30f, [new(0, "translation", "STEP", [0f, 31f / 30f], [0f, 0f, 0f, 5f, 0f, 0f])])],
        };
        var stepped = PlayerClipCompiler.Compile(skeleton, stepScene, new("snap", "snap.glb", [], LengthMs: (int)Math.Round(31000d / 30d)));
        var reexported = GlbParser.Parse(PoeToGlbExporter.ExportRig(skeleton with { Animations = [stepped] }));
        var ch = reexported.Animations![0].Channels.Single(c => c.TargetNodeIndex == 0 && c.Path == "translation");
        Assert.Equal(3, ch.InputTimes.Count);
        Assert.True(ch.InputTimes[1] < ch.InputTimes[2]);
        Assert.Equal(0f, ch.OutputValues[3], 4);
        Assert.Equal(5f, ch.OutputValues[6], 4);

        // STEP transition coinciding with a blend boundary (507 ms / BlendInMs=507) must not be dropped by float32 rounding.
        var boundaryScene = baseScene with
        {
            Animations = [new("snap507", 0.507f, [new(0, "translation", "STEP", [0f, 0.507f], [0f, 0f, 0f, 5f, 0f, 0f])])],
        };
        var stepped507 = PlayerClipCompiler.Compile(skeleton, boundaryScene, new("snap507", "snap507.glb", [], LengthMs: 507, BlendInMs: 507));
        var re507 = GlbParser.Parse(PoeToGlbExporter.ExportRig(skeleton with { Animations = [stepped507] }));
        var ch507 = re507.Animations![0].Channels.Single(c => c.TargetNodeIndex == 0 && c.Path == "translation");
        Assert.Equal(3, ch507.InputTimes.Count);
        Assert.True(ch507.InputTimes[1] < ch507.InputTimes[2]);
        Assert.Equal(5f, ch507.OutputValues[6], 4);

        // Pathological multi-day blend durations must fail before allocating resampled keyframes.
        Assert.Throws<InvalidDataException>(() =>
            PlayerClipCompiler.Compile(skeleton, sparseLinear, new("huge", "swing.glb", [], LengthMs: 2_000_000_000, BlendOutMs: 2_000_000_000)));
    }

    [Fact]
    public void PatcherRejectsMissingAndCyclicSecondName()
    {
        var clip = Wave("base");
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(new byte[] { 12, 1, 0, 1, 0, 0, 0, 0, 255, 255 });
        for (int i = 0; i < 16; ++i) w.Write(i % 5 == 0 ? 1f : 0f);
        w.Write((ushort)4);
        w.Write("root"u8);
        using var trackMs = new MemoryStream();
        using var tw = new BinaryWriter(trackMs);
        PoeAstWriter.WriteTracks(tw, clip, 1, 12);
        byte[] trackBytes = trackMs.ToArray();
        w.Write(new byte[] { 1, 0, 30, (byte)'o', 0, 4, 0 });
        w.Write(0);
        w.Write(trackBytes.Length);
        w.Write("base"u8);
        int comp = trackBytes.Length + 2;
        foreach (int n in new[] { trackBytes.Length, comp, 52, 12, 1, trackBytes.Length, 0, comp, 0, 1, 262144, 0, 0, 0, 0, comp }) w.Write(n);
        w.Write((ushort)0x06cc);
        w.Write(trackBytes);

        var rig = new PoeAstV12Patcher(ms.ToArray());
        Assert.Throws<InvalidDataException>(() => rig.Append([clip with { Name = "orphan", SecondName = "missing" }]));
        Assert.Throws<InvalidDataException>(() => rig.Append([
            clip with { Name = "cycleA", SecondName = "cycleB" },
            clip with { Name = "cycleB", SecondName = "cycleA" },
        ]));
        Assert.Throws<InvalidDataException>(() => rig.Append([clip with { Name = "wrongcase", SecondName = "BASE" }]));
        byte[] ok = rig.Append([clip with { Name = "derived", SecondName = "base" }]);
        Assert.Equal(2, PoeAstV12Patcher.Verify(ok).AnimationCount);
    }

    [Fact]
    public void ActAndControllerEnforceExactCasingOrderStockStancesAndViewCollision()
    {
        const string ao = "Metadata/Characters/Int/Int.ao";
        byte[] act = Encoding.Unicode.GetBytes(
            "\uFEFF// comment with \"quote\"\r\nanimated_object \"Metadata/Characters/Int/Int.ao\"\r\n{\r\n\tIdle = \"idle\";\r\n\tMelee = \"atk\";\r\n\tstance Shield\r\n\t{\r\n\t\tBlock = \"blk\";\r\n\t}\r\n}\r\n");
        byte[] controller = Encoding.Unicode.GetBytes(
            "\uFEFFAnimationController\r\n{\r\n\tmetadata = \"Art/Models/CHARACTERS/Witch/rig.amd\"\r\n\tview_of = \"atk\"\r\n\t\tview_name = \"slice_sword_01a\"\r\n\t\tview_end = 400\r\n\tsubdivide_animation = \"atk 1\"\r\n}\r\nMelee\r\n{\r\n\tanimations = '[{\"name\":\"atk\",\"melee_data\":{\"damage_patterns\":[]}}]'\r\n}\r\n");
        var lengths = new Dictionary<string, int>(StringComparer.Ordinal) { ["idle"] = 1000, ["atk"] = 800, ["blk"] = 500, ["MySlash"] = 850 };

        // ReadAo must skip leading comments containing quotes.
        Assert.Equal(ao, PoeActPatcher.ReadAo(act));

        // Unknown stance, alias in then-chain, alias with budgetSeconds, wrong-case alias, and inherited case mismatch must all fail.
        Assert.Throws<InvalidDataException>(() => PoeActPatcher.Patch(act,
            new(Actions: new() { ["NonexistentStance"] = new() { ["Foo"] = [new("idle")] } }), ao));
        Assert.Throws<InvalidDataException>(() => PoeActPatcher.Patch(act,
            new(Actions: new() { ["Unarmed"] = new() { ["Foo"] = [new("idle"), new(Alias: "Melee")] } }), ao));
        Assert.Throws<InvalidDataException>(() => PoeActPatcher.Patch(act,
            new(Actions: new() { ["Unarmed"] = new() { ["Foo"] = [new(Alias: "Melee", BudgetSeconds: 0.5)] } }), ao));
        Assert.Throws<InvalidDataException>(() => AnimationContactsExporter.Write(new(1, new()
        {
            [ao] = new(Actions: new() { ["Unarmed"] = new() { ["Foo"] = [new("idle"), new(Alias: "Melee")] } }),
        })));
        Assert.Throws<InvalidDataException>(() => AnimationContactsExporter.Write(new(1, new()
        {
            [ao] = new(Actions: new() { ["Unarmed"] = new() { ["Foo"] = [new(Alias: "Melee", BudgetSeconds: 0.5)] } }),
        })));
        Assert.Throws<InvalidDataException>(() => PoeActPatcher.Patch(act,
            new(Actions: new() { ["Unarmed"] = new() { ["Foo"] = [new(Alias: "melee")] } }), ao));
        Assert.Throws<InvalidDataException>(() => PoeActPatcher.Patch(act,
            new(Actions: new() { ["Shield"] = new() { ["melee"] = [new("idle")] } }), ao));

        // Valid bindings must insert AFTER stock bindings and BEFORE child stances, and order same-stance aliases after their target.
        var validAct = new RigContacts(Actions: new()
        {
            ["Unarmed"] = new()
            {
                ["SecondAlias"] = [new(Alias: "FirstAction")],
                ["FirstAction"] = [new("MySlash")],
                ["StockAlias"] = [new(Alias: "Melee")],
            },
            ["Shield"] = new()
            {
                ["ChildAlias"] = [new(Alias: "FirstAction")],
            },
        });
        string patchedAct = Encoding.Unicode.GetString(PoeActPatcher.Patch(act, validAct, ao));
        Assert.True(patchedAct.IndexOf("Melee = \"atk\";", StringComparison.Ordinal) < patchedAct.IndexOf("FirstAction = \"MySlash\";", StringComparison.Ordinal));
        Assert.True(patchedAct.IndexOf("FirstAction = \"MySlash\";", StringComparison.Ordinal) < patchedAct.IndexOf("SecondAlias = \"@FirstAction\";", StringComparison.Ordinal));
        Assert.True(patchedAct.IndexOf("SecondAlias = \"@FirstAction\";", StringComparison.Ordinal) < patchedAct.IndexOf("stance Shield", StringComparison.Ordinal));
        Assert.True(patchedAct.IndexOf("Block = \"blk\";", StringComparison.Ordinal) < patchedAct.IndexOf("ChildAlias = \"@FirstAction\";", StringComparison.Ordinal));

        // Controller must reject new clip colliding with stock view_name, and reject case-mismatched view.Source / action.Animation / MeleeWindows.
        Assert.Throws<InvalidDataException>(() => PoeActPatcher.PatchController(controller,
            new(Clips: new() { ["slice_sword_01a"] = new(500, []) }), lengths));
        Assert.Throws<InvalidDataException>(() => PoeActPatcher.PatchController(controller,
            new(Views: new() { ["Fast"] = new("myslash", 0, 500) }), lengths));
        Assert.Throws<InvalidDataException>(() => PoeActPatcher.PatchController(controller,
            new(Actions: new() { ["Unarmed"] = new() { ["Foo"] = [new("myslash")] } }), lengths));
        Assert.Throws<InvalidDataException>(() => PoeActPatcher.PatchController(controller,
            new(MeleeWindows: new() { ["myslash"] = [[100, 200]] }), lengths));

        // Views insert right after metadata (before stock subdivide_animation), with view_begin/view_end, and Melee prepends with comma on non-empty array.
        var ctlRig = new RigContacts(
            Views: new() { ["MySlashMid"] = new("MySlash", 100, 600) },
            MeleeWindows: new() { ["MySlash"] = [[200, 500]] });
        string patchedCtl = Encoding.Unicode.GetString(PoeActPatcher.PatchController(controller, ctlRig, lengths));
        Assert.True(patchedCtl.IndexOf("metadata = ", StringComparison.Ordinal) < patchedCtl.IndexOf("view_name = \"MySlashMid\"", StringComparison.Ordinal));
        Assert.True(patchedCtl.IndexOf("view_name = \"MySlashMid\"", StringComparison.Ordinal) < patchedCtl.IndexOf("subdivide_animation =", StringComparison.Ordinal));
        Assert.Contains("view_begin = 100", patchedCtl, StringComparison.Ordinal);
        Assert.Contains("view_end = 600", patchedCtl, StringComparison.Ordinal);
        int meleeStart = patchedCtl.IndexOf("animations = '[", StringComparison.Ordinal) + "animations = '".Length;
        int meleeEnd = patchedCtl.IndexOf("]'", meleeStart, StringComparison.Ordinal) + 1;
        using var meleeDoc = System.Text.Json.JsonDocument.Parse(patchedCtl[meleeStart..meleeEnd]);
        Assert.Equal(2, meleeDoc.RootElement.GetArrayLength());
        Assert.Equal("MySlash", meleeDoc.RootElement[0].GetProperty("name").GetString());
        Assert.Equal("atk", meleeDoc.RootElement[1].GetProperty("name").GetString());
        // Client JSON parser requires decimal float tokens (IsDouble) for width/angle/length and key_frames.
        string meleeRaw = patchedCtl[meleeStart..meleeEnd];
        Assert.Contains("\"width\":50.0", meleeRaw, StringComparison.Ordinal);
        Assert.Contains("\"length\":150.0", meleeRaw, StringComparison.Ordinal);
        Assert.Contains(",0.0],[", meleeRaw, StringComparison.Ordinal);
        Assert.Contains(",1.0]]", meleeRaw, StringComparison.Ordinal);
        // Nested windows whose end times invert start order must be rejected before reaching the client.
        Assert.Throws<InvalidDataException>(() => PoeActPatcher.PatchController(controller,
            new(MeleeWindows: new() { ["MySlash"] = [[100, 600], [200, 500]] }), lengths));

        // Forward ACT alias targeting a late binding placed after a child stance must fail closed.
        byte[] lateAct = Encoding.Unicode.GetBytes(
            "\uFEFFanimated_object \"Metadata/Characters/Int/Int.ao\"\r\n{\r\n\tstance Shield { }\r\n\tLateAttack = \"atk\";\r\n}\r\n");
        Assert.Throws<InvalidDataException>(() => PoeActPatcher.Patch(lateAct,
            new(Actions: new() { ["Unarmed"] = new() { ["BadForward"] = [new(Alias: "LateAttack")] } }), ao));
    }
}
