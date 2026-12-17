using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using LocalExile.Client.AssetPipeline.Animation;
using LocalExile.Client.AssetPipeline.Mesh;
using LocalExile.Client.Waypoint;
using Xunit;

namespace LocalExile.Client.Cli.Tests;

public sealed class PlayerAnimationCliTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("player-clips-").FullName;
    private readonly CharacterRig player = CharacterRigCatalog.Resolve("Int");
    private string Stock => Path.Combine(root, "Stock");
    private string Mods => Path.Combine(root, "Mods");
    private string Cache => Path.Combine(Mods, ".merged-cache");
    private static readonly AstAnimationClip Idle = new("idle", 30, (byte)'l',
        [new(0, [new(0, Vector3.One), new(30, Vector3.One)], [new(0, Quaternion.Identity), new(30, Quaternion.Identity)],
            [new(0, Vector3.Zero), new(30, Vector3.UnitX)])]);

    public void Dispose() => Directory.Delete(root, true);

    // Independent v12 header, root, clip table, seek table and stored track bytes.
    private static byte[] Fixture()
    {
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream);
        w.Write(new byte[] { 12, 1, 0, 1, 0, 0, 0, 0, 255, 255 });
        for (int i = 0; i < 16; ++i) w.Write(i % 5 == 0 ? 1f : 0f);
        w.Write((ushort)4);
        w.Write("root"u8);
        w.Write(new byte[] { 1, 0, 30, (byte)'l', 0, 4, 0 });
        w.Write(0);
        w.Write(137);
        w.Write("idle"u8);
        foreach (int n in new[] { 137, 139, 52, 12, 1, 137, 0, 139, 0, 1, 262144, 0, 0, 0, 0, 139 }) w.Write(n);
        w.Write((ushort)0x06cc);
        w.Write((byte)0);
        foreach (int n in new[] { 0, 2, 2, 2, 0, 0, 0, 0 }) w.Write(n);
        foreach (float f in new float[] { 0, 1, 1, 1, 30, 1, 1, 1, 0, 0, 0, 0, 1, 30, 0, 0, 0, 1, 0, 0, 0, 0, 30, 1, 0, 0 }) w.Write(f);
        return stream.ToArray();
    }

    private void Setup()
    {
        void Write(string path, byte[] data)
        {
            string file = Path.Combine(Stock, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(file, data);
        }
        Write(player.AstPath, Fixture());
        Write(player.AmdPath, PoeAstWriter.BuildAmd([Idle]));
        Write(player.ActPath, Encoding.Unicode.GetBytes($"\uFEFFanimated_object \"{player.AoPath}\"\r\n{{\r\n\tIdle = \"idle\";\r\n\tstance Shield {{ }}\r\n}}\r\n"));
        Write(player.ControllerPath, Encoding.Unicode.GetBytes("\uFEFFAnimationController\r\n{\r\n}\r\nMelee\r\n{\r\n\tanimations = '[]'\r\n}\r\n"));
    }

    private string Package(string id, string name, string? payloadDir = "client")
    {
        string dir = Path.Combine(Mods, id);
        string folder = Path.Combine(dir, string.IsNullOrWhiteSpace(payloadDir) ? "client" : payloadDir.Replace('\\', '/'), "Sources");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(dir, "mod.json"), JsonSerializer.Serialize(new
        {
            id, name = id, version = "1.0.0", author = "test", enabled = true,
            nativeClient = new { payloadDir, animationPatches = (string[])["sources/test.animpatch.json"] },
        }));
        File.WriteAllBytes(Path.Combine(folder, "Move.glb"), new PoeAstV12Patcher(Fixture()).ExportRig("idle"));
        var patch = new AnimationRigPatch([new(name, "move.glb", [320], LengthMs: 850, CancelMs: 680,
            Positions: [[1, 2, 3]], Events: new() { ["sound"] = [100] }, MeleeWindows: [[200, 500]])],
            new() { [name + "Fast"] = new(name, 0, 500) },
            new() { ["Shield"] = new() { [name + "Act"] = [new(name + "Fast", BudgetSeconds: .5), new(name)], [name + "Alias"] = [new(Alias: "Idle")] } });
        File.WriteAllBytes(Path.Combine(folder, "Test.animpatch.json"), new AnimationPatchDocument(1, id, new() { ["witch"] = patch }).Write());
        return dir;
    }

    [Fact]
    public void SyntheticAstRejectsCorruptBoundariesAndAppendsMultipleBlocks()
    {
        byte[] bytes = Fixture();
        var rig = new PoeAstV12Patcher(bytes);
        Assert.Equal(1, PoeAstV12Patcher.Verify(bytes).AnimationCount);
        Assert.Throws<InvalidDataException>(() => rig.Append([Idle]));
        byte[] original = PoeAstWriter.BuildAmd([Idle]);
        Assert.Throws<InvalidDataException>(() => PoeAmdMerger.Append(original, [Idle]));
        var replaced = PoeAmdMerger.Append(original, [Idle with { DurationSeconds = .5f }], overrideStock: true);
        Assert.Equal(500, Assert.Single(PoeAmdFile.Read(replaced).Clips).LengthMs);
        foreach (int offset in new[] { 0, 8, 9, 80, 82, 87, 91, 99, 103, 107, 119, 127, 135, 139, 159, 166, 170 })
        {
            byte[] invalid = bytes.ToArray();
            invalid[offset] ^= offset == 82 ? (byte)30 : (byte)1;
            Assert.Throws<InvalidDataException>(() => PoeAstV12Patcher.Verify(invalid));
        }
        Assert.Throws<InvalidDataException>(() => PoeAstV12Patcher.Verify(bytes.AsSpan(..^1)));
        var longTrack = Idle.Tracks[0] with { TranslationKeys = Enumerable.Range(0, 35000).Select(i => new AstVec3Keyframe(i, new Vector3(i))).ToArray() };
        byte[] edited = rig.Append([Idle with { Name = "large", Tracks = [longTrack] }, Idle with { Name = "last" }]);
        Assert.Equal(3, PoeAstV12Patcher.Verify(edited).AnimationCount);
        Assert.Equal(35000, PoeAstWriter.Read(edited).Animations[1].Tracks[0].TranslationKeys.Count);
        const int table = 99 + 20 + 19;
        Assert.Equal(3, BinaryPrimitives.ReadInt32LittleEndian(edited.AsSpan(table + 36)));
        Assert.True(bytes.AsSpan(165).SequenceEqual(edited.AsSpan(table + 60 + 12 + 2, 137)));

        // Four 137-byte tracks plus three extra rotations and 16,346 extra translations fill one block.
        var alignedTrack = Idle.Tracks[0] with
        {
            TranslationKeys = Enumerable.Range(0, 16348).Select(i => new AstVec3Keyframe(i, Vector3.Zero)).ToArray(),
            RotationKeys = [.. Idle.Tracks[0].RotationKeys, new(31, Quaternion.Identity), new(32, Quaternion.Identity), new(33, Quaternion.Identity)],
        };
        byte[] aligned = rig.Append([Idle with { Name = "a", Tracks = [alignedTrack] },
            Idle with { Name = "b" }, Idle with { Name = "c" }]);
        const int alignedTable = 99 + 3 * 16;
        Assert.Equal(262144, BinaryPrimitives.ReadInt32LittleEndian(aligned.AsSpan(alignedTable)));
        byte[] more = new PoeAstV12Patcher(aligned).Append([Idle with { Name = "d" }]);
        Assert.True(aligned.AsSpan(alignedTable + 64).SequenceEqual(more.AsSpan(alignedTable + 16 + 68, 262146)));
        Assert.Equal(5, PoeAstV12Patcher.Verify(more).AnimationCount);
    }

    [Theory]
    [InlineData("Default", "Unarmed")]
    [InlineData("unarmed", "Unarmed")]
    [InlineData("shield", "Shield")]
    public void CommandsRoundTripAndRejectInconsistentSidecars(string stance, string canonical)
    {
        Setup();
        string glb = Path.Combine(root, "wave.glb");
        string output = Path.Combine(root, "output");
        string Run(params string[] args)
        {
            using var stdout = new StringWriter(CultureInfo.InvariantCulture);
            using var stderr = new StringWriter(CultureInfo.InvariantCulture);
            Assert.True(NativeModsCliApp.Run(args, stdout, stderr) == 0, stderr.ToString());
            return stdout.ToString();
        }
        Run("export-character-rig", "--json", "--stock", Stock, "witch", "--reference-clip", "idle", "--out", glb);
        Run("import-player-clip", "--json", glb, "--rig", Path.Combine(Stock, player.AstPath), "--stock", Stock,
            "--clip-name", "Wave", "--contacts", "320", "--cancel", "680", "--action", stance + ":WaveAct", "--out-dir", output, "--mod-id", "wave");
        string[] verify = ["verify-player-rig", Path.Combine(output, "rig.ast"), "--amd", Path.Combine(output, "rig.amd"),
            "--act", Path.Combine(output, "Int.act"), "--contacts", Path.Combine(output, "animation-contacts.json"), "--json"];
        Assert.Contains("\"clips\":2", Run(verify), StringComparison.Ordinal);
        var actions = AnimationContactsExporter.Read(File.ReadAllBytes(verify[7])).Rigs[player.AoPath].Actions!;
        Assert.Equal(canonical, Assert.Single(actions).Key);
        Assert.True(actions[canonical].ContainsKey("WaveAct"));
        Assert.Single(AnimationPatchInput.Load(output, "player.animpatch.json", "wave").Scenes);
        File.Copy(Path.Combine(Stock, player.AmdPath), verify[3], true);
        Assert.NotEqual(0, NativeModsCliApp.Run(verify, TextWriter.Null, TextWriter.Null));
    }

    [Fact]
    public void BridgeAndInstallerMergeValidateFingerprintAndExport()
    {
        Setup();
        string one = Package("one", "Alpha"), two = Package("two", "Beta");
        var request = new LeceCacheBridge.BridgeRequest
        {
            Action = "validate-package", ClientDirectory = Stock, ModsDirectory = Mods, StockClientDirectory = Stock, PackageDirectory = one,
            ServerExportDirectory = Path.Combine(root, "Server"),
        };
        var validation = LeceCacheBridge.Execute(request);
        Assert.True(validation.Ok, validation.Error);
        var first = LeceCacheBridge.RebuildCache(request);
        Assert.True(first.Ok, first.Error);
        Assert.True(LeceCacheBridge.CheckCache(request).IsCurrent);
        Assert.Equal(5, first.GeneratedOverlays.Count);
        string ast = Path.Combine(Cache, player.AstPath);
        byte[] original = File.ReadAllBytes(ast);
        File.WriteAllBytes(ast, [0, 1, 2]);
        Assert.False(LeceCacheBridge.CheckCache(request).IsCurrent);
        File.WriteAllBytes(ast, original);
        Assert.True(LeceCacheBridge.CheckCache(request).IsCurrent);
        var file = AnimationContactsExporter.FileName;
        byte[] contacts = File.ReadAllBytes(Path.Combine(Cache, file));
        Assert.Equal(contacts, File.ReadAllBytes(Path.Combine(root, "Server", file)));
        File.WriteAllText(Path.Combine(Cache, file), "{}");
        Assert.False(LeceCacheBridge.CheckCache(request).IsCurrent);
        var rig = AnimationContactsExporter.Read(contacts).Rigs[player.AoPath];
        Assert.Equal(1u, rig.Clips!["Alpha"].Index);
        Assert.Equal(2u, rig.Clips["Beta"].Index);
        Assert.Equal(first.GameplayDigest, LeceCacheBridge.RebuildCache(request).GameplayDigest);
        string glb = Path.Combine(one, "client/Sources/Move.glb");
        var different = Idle with { Tracks = [Idle.Tracks[0] with { TranslationKeys = [new(0, Vector3.One), new(30, Vector3.UnitZ)] }] };
        File.WriteAllBytes(glb, PoeToGlbExporter.ExportRig(new AstSkeleton(12, [new("root", -1, Matrix4x4.Identity)], [different])));
        Assert.False(LeceCacheBridge.CheckCache(request).IsCurrent);
        var visual = LeceCacheBridge.RebuildCache(request);
        Assert.Equal(first.GameplayDigest, visual.GameplayDigest);
        Assert.NotEqual(first.CosmeticDigest, visual.CosmeticDigest);
        string patch = Path.Combine(one, "client/Sources/Test.animpatch.json");
        File.WriteAllText(patch, File.ReadAllText(patch).Replace("320", "321", StringComparison.Ordinal));
        Assert.False(LeceCacheBridge.CheckCache(request).IsCurrent);
        Assert.NotEqual(first.GameplayDigest, LeceCacheBridge.RebuildCache(request).GameplayDigest);
        var installer = new WaypointModInstaller();
        string installed = Path.Combine(root, "Installed");
        var options = new InstallOptions { StockClientDirectory = Stock, DeployLooseOverlays = false };
        var audit = installer.Install(one, installed, options);
        Assert.True(audit.Succeeded, audit.ToString());
        Assert.True(File.Exists(Path.Combine(WaypointModInstaller.GetMergedCacheDirectory(installed), file)));
        Package("two", "Alpha");
        Assert.False(installer.AuditPackage(two, installed).Succeeded);
        Assert.Contains(LeceCacheBridge.ValidatePackage(request).Conflicts, c => c.Code == "CNF015");
        Assert.False(LeceCacheBridge.RebuildCache(request).Ok);
        Assert.True(LeceCacheBridge.RebuildCache(request with { EnabledModIds = ["one"] }).Ok);
        File.WriteAllText(patch, File.ReadAllText(patch).Replace("move.glb", "../Move.glb", StringComparison.Ordinal));
        Assert.False(DualModPackageValidator.ValidatePackageDirectory(one).IsValid);
    }

    [Theory]
    [InlineData("payload\\client")]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(null)]
    public void NormalizedPayloadPathsParticipateInConflictChecks(string? payloadDir)
    {
        Setup();
        string first = Package("first", "Wave", payloadDir);
        string second = Package("second", "Wave", payloadDir);
        string installed = Path.Combine(root, "Installed");
        var installer = new WaypointModInstaller();
        var options = new InstallOptions { StockClientDirectory = Stock };
        var result = installer.Install(first, installed, options);
        Assert.True(result.Succeeded, result.ToHumanReadableSummary());
        Assert.Contains(installer.AuditPackage(second, installed).Conflicts, c => c.Code == "CNF015");
        var request = new LeceCacheBridge.BridgeRequest
        {
            Action = "validate-package", ModsDirectory = Mods, PackageDirectory = second, StockClientDirectory = Stock,
        };
        Assert.Contains(LeceCacheBridge.ValidatePackage(request).Conflicts, c => c.Code == "CNF015");
        Assert.True(LeceCacheBridge.RebuildCache(request with { EnabledModIds = ["first"] }).Ok);
        using var stdout = new StringWriter(CultureInfo.InvariantCulture);
        Assert.Equal(1, NativeModsCliApp.Run(["validate", first, "--against", second, "--json"], stdout, TextWriter.Null));
        Assert.Contains("CNF015", stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void FailedAnimationInstallLeavesDeploymentAndLedgerUntouched()
    {
        Setup();
        string installed = Path.Combine(root, "Installed");
        string package = Package("wave", "idle");
        var options = new InstallOptions { StockClientDirectory = Stock };
        var installer = new WaypointModInstaller();
        string cache = WaypointModInstaller.GetMergedCacheDirectory(installed);
        var rejected = installer.Install(package, installed, options);
        Assert.False(rejected.Succeeded);
        Assert.Contains("duplicate AST clip", rejected.FailureReason, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(cache));
        Assert.False(File.Exists(WaypointModInstaller.GetLedgerPath(installed)));
        Assert.False(Directory.Exists(Path.Combine(WaypointModInstaller.GetServerBinariesRoot(installed), "wave")));
        Assert.False(Directory.Exists(Path.Combine(WaypointModInstaller.GetClientModsRoot(installed), "wave")));

        Package("wave", "Wave");
        Assert.True(installer.Install(package, installed, options).Succeeded);
        string[] Snapshot() => Directory.EnumerateFiles(installed, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(path => path + " " + DualModPackageValidator.ComputeFileSha256(path)).ToArray();
        var before = Snapshot();
        File.WriteAllText(Path.Combine(package, "new-server-file.txt"), "upgrade");
        var badGlb = PoeToGlbExporter.ExportRig(new AstSkeleton(12,
            [new("root", -1, Matrix4x4.Identity), new("unknown", 0, Matrix4x4.Identity)], [Idle]));
        File.WriteAllBytes(Path.Combine(package, "client/Sources/Move.glb"), badGlb);
        var failed = installer.Install(package, installed, options with { EnableOnInstall = false });
        Assert.False(failed.Succeeded);
        Assert.Contains("Unknown skin bone", failed.FailureReason, StringComparison.Ordinal);
        Assert.Equal(before, Snapshot());
        Assert.Empty(Directory.EnumerateDirectories(installed, ".staging-*", SearchOption.AllDirectories));

        Package("wave", "NewWave");
        string patch = Path.Combine(package, "client/Sources/Test.animpatch.json");
        File.WriteAllText(patch, File.ReadAllText(patch).Replace("Shield", "Default", StringComparison.Ordinal)
            .Replace("NewWaveAct", "Idle", StringComparison.Ordinal));
        var duplicate = installer.Install(package, installed, options);
        Assert.False(duplicate.Succeeded);
        Assert.Contains("ACT action", duplicate.FailureReason, StringComparison.Ordinal);
        Assert.Equal(before, Snapshot());

        Package("wave", "NewWave");
        Assert.True(installer.Install(package, installed).Succeeded);
        Assert.False(Directory.Exists(cache));
        var ledger = WaypointModInstaller.ReadLedger(installed);
        Assert.Null(ledger.MergedCacheDigest);
        Assert.Null(ledger.MergedCacheUpdatedUtc);
    }

    [Fact]
    public void PublicationFailureRollsBackEarlierRenames()
    {
        Setup();
        string installed = Path.Combine(root, "Installed");
        string package = Package("wave", "Wave");
        string server = Path.Combine(WaypointModInstaller.GetServerBinariesRoot(installed), "wave");
        Directory.CreateDirectory(server);
        File.WriteAllText(Path.Combine(server, "previous.txt"), "preserved");
        // A directory in place of the state file forces publication to fail after both halves and the cache move.
        Directory.CreateDirectory(Path.Combine(WaypointModInstaller.GetServerBinariesRoot(installed), WaypointModInstaller.ModStateFileName));
        var result = new WaypointModInstaller().Install(package, installed, new() { StockClientDirectory = Stock });
        Assert.False(result.Succeeded);
        Assert.Equal("preserved", File.ReadAllText(Path.Combine(server, "previous.txt")));
        Assert.False(File.Exists(Path.Combine(server, "mod.json")));
        Assert.False(File.Exists(WaypointModInstaller.GetLedgerPath(installed)));
        Assert.False(Directory.Exists(Path.Combine(WaypointModInstaller.GetClientModsRoot(installed), "wave")));
        Assert.False(Directory.Exists(WaypointModInstaller.GetMergedCacheDirectory(installed)));
        Assert.Empty(Directory.EnumerateFileSystemEntries(installed, ".staging-*", SearchOption.AllDirectories));
        Assert.Empty(Directory.EnumerateFileSystemEntries(installed, ".prev-*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("Move.glb", "corrupt")]
    [InlineData("Move.glb", "missing")]
    [InlineData("Move.glb", "directory")]
    [InlineData("Test.animpatch.json", "corrupt")]
    public void InvalidEnabledAnimationInputsReturnStructuredFailures(string file, string problem)
    {
        Setup();
        string package = Package("wave", "Wave");
        string installed = Path.Combine(root, "Installed");
        var installer = new WaypointModInstaller();
        Assert.True(installer.Install(package, installed, new() { StockClientDirectory = Stock }).Succeeded);
        void Damage(string path)
        {
            File.Delete(path);
            if (problem == "directory") Directory.CreateDirectory(path);
            if (problem == "corrupt") File.WriteAllText(path, "{");
        }
        Damage(Path.Combine(package, "client/Sources", file));
        Damage(Path.Combine(WaypointModInstaller.GetClientModsRoot(installed), "wave/files/sources", file.ToLowerInvariant()));
        Assert.Contains(DualModPackageValidator.ValidatePackageDirectory(package).Errors, e => e.Code == "ANI001");
        var request = new LeceCacheBridge.BridgeRequest { Action = "check-cache", ModsDirectory = Mods, StockClientDirectory = Stock };
        void CheckFailure(LeceCacheBridge.BridgeResponse? response)
        {
            Assert.NotNull(response);
            Assert.False(response.Ok);
            Assert.False(response.IsCurrent);
            Assert.Contains("wave", response.Error, StringComparison.Ordinal);
        }
        CheckFailure(LeceCacheBridge.CheckCache(request));
        CheckFailure(LeceCacheBridge.RebuildCache(request));
        CheckFailure(LeceCacheBridge.EnsureMergedCacheUpToDate(Stock, Mods));
        using var stdout = new StringWriter(CultureInfo.InvariantCulture);
        Assert.Equal(1, NativeModsCliApp.Run(["rebuild-cache", "--mods-dir", Mods, "--stock", Stock, "--json"], stdout, TextWriter.Null));
        using var json = JsonDocument.Parse(stdout.ToString());
        Assert.False(json.RootElement.GetProperty("ok").GetBoolean());
        Assert.False(json.RootElement.GetProperty("isCurrent").GetBoolean());
        Assert.Contains("wave", json.RootElement.GetProperty("error").GetString(), StringComparison.Ordinal);
        var audit = installer.Install(Package("other", "AnotherWave"), installed);
        Assert.False(audit.Succeeded);
        Assert.Contains(audit.Validation.Errors, e => e.Code == "ANI001");
    }

    [Fact]
    public void CommandFailuresAndDuplicateOptionsAreJson()
    {
        Setup();
        void Check(int code, params string[] args)
        {
            using var stdout = new StringWriter(CultureInfo.InvariantCulture);
            Assert.Equal(code, NativeModsCliApp.Run(args, stdout, TextWriter.Null));
            using var doc = JsonDocument.Parse(stdout.ToString());
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.False(string.IsNullOrEmpty(doc.RootElement.GetProperty("error").GetString()));
        }
        Check(2, "verify-player-rig", "--json", "input", "--json");
        Check(2, "export-character-rig", "--out", "a", "witch", "--out", "b", "--json");
        Check(1, "verify-player-rig", "--json", Stock);
        Check(1, "export-character-rig", "--stock", Stock, "witch", "--json", "--out", Stock);
        Check(1, "import-player-clip", "--json", "--stock", Stock, "--rig", "witch", "--clip-name", "New", "--out-dir", root, Stock);
    }

    [Fact]
    public void PublicClipApisRejectUnsafeNames()
    {
        var rig = new PoeAstV12Patcher(Fixture());
        var scene = GlbParser.Parse(rig.ExportRig("idle"));
        byte[] amd = PoeAstWriter.BuildAmd([Idle]);
        foreach (string name in new[] { "a\"b", "a\rb", "a\nb", "a\tb", "a b", "a\0b", "", new string('a', 256) })
        {
            var clip = Idle with { Name = name };
            Assert.Throws<InvalidDataException>(() => rig.Append([clip]));
            Assert.Throws<InvalidDataException>(() => PoeAmdMerger.Append(amd, [clip]));
            Assert.Throws<InvalidDataException>(() => PlayerClipCompiler.Compile(rig.Skeleton, scene, new(name, "source.glb", [])));
        }
    }

    [Fact]
    public void ReferenceClipInheritsChannelsAndPreservesTrackFlags()
    {
        var rig = new PoeAstV12Patcher(Fixture());
        var relative = Idle with { Name = "relative", Tracks = [Idle.Tracks[0] with { Flags = 1 }] };
        var derived = Idle with
        {
            Name = "derived", SecondName = "idle", Playback = (byte)'n',
            Tracks = [Idle.Tracks[0] with { TranslationKeys = [], ScaleKeys = [new(0, new Vector3(2))] }],
        };
        byte[] ast = rig.Append([relative, derived]);
        Assert.Equal(1u, PoeAstWriter.Read(ast).Animations[1].Tracks[0].Flags);
        var patched = new PoeAstV12Patcher(ast);
        Assert.Equal("idle", patched.Skeleton.Animations[2].SecondName);
        var animation = Assert.Single(GlbParser.Parse(patched.ExportRig("derived")).Animations!);
        Assert.Equal("derived", animation.Name);
        Assert.Equal(-1f, animation.Channels.Single(c => c.Path == "translation").OutputValues[^1]);
        Assert.Equal(2f, animation.Channels.Single(c => c.Path == "scale").OutputValues[0]);
        var amd = PoeAmdMerger.Append(PoeAstWriter.BuildAmd([Idle]), [derived]);
        Assert.Equal("loopnoint", PoeAmdFile.Read(amd).Clips[^1].Playback);

        // Out-of-range bone index in direct Append and missing/duplicate resources in direct MergeRig fail with InvalidDataException.
        var badBoneClip = Idle with { Name = "bad_bone", Tracks = [Idle.Tracks[0] with { BoneIndex = 5 }] };
        Assert.Throws<InvalidDataException>(() => rig.Append([badBoneClip]));
        Setup();
        Assert.Throws<InvalidDataException>(() => AnimationPatchMerger.MergeRig(
            player.AoPath, Fixture(), PoeAstWriter.BuildAmd([Idle]),
            File.ReadAllBytes(Path.Combine(Stock, player.ActPath)), () => null,
            [(new AnimationRigPatch([new("MissingGlb", "absent.glb", [])]), new Dictionary<string, GlbScene>())]));
        Assert.Throws<InvalidDataException>(() => AnimationPatchMerger.MergeRig(
            player.AoPath, Fixture(), PoeAstWriter.BuildAmd([Idle]),
            File.ReadAllBytes(Path.Combine(Stock, player.ActPath)), () => null,
            [
                (new AnimationRigPatch(Actions: new() { ["Default"] = new() { ["Dup"] = [new("idle")] } }), new Dictionary<string, GlbScene>()),
                (new AnimationRigPatch(Actions: new() { ["Unarmed"] = new() { ["dup"] = [new("idle")] } }), new Dictionary<string, GlbScene>()),
            ]));
    }

    [Fact]
    public void UninstallRollbackCleanCacheJsonAndChainedCliPreserveState()
    {
        Setup();
        // CleanCache missing directories must return structured JSON instead of throwing.
        using (var stdout = new StringWriter(CultureInfo.InvariantCulture))
        {
            Assert.Equal(1, NativeModsCliApp.Run(["rebuild-cache", "--clean", "--json"], stdout, TextWriter.Null));
            using var doc = JsonDocument.Parse(stdout.ToString());
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        }

        // Failed Uninstall cache rebuild must leave both mods, ledger, and cache untouched.
        string installed = Path.Combine(root, "InstalledUninstall");
        var installer = new WaypointModInstaller();
        var options = new InstallOptions { StockClientDirectory = Stock };
        string first = Package("first", "Alpha"), second = Package("second", "Beta");
        Assert.True(installer.Install(first, installed, options).Succeeded);
        Assert.True(installer.Install(second, installed, options).Succeeded);
        string[] Snapshot() => Directory.EnumerateFiles(installed, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(p => p + " " + DualModPackageValidator.ComputeFileSha256(p)).ToArray();
        var before = Snapshot();
        Assert.False(installer.Uninstall("first", installed).Succeeded);
        Assert.Equal(before, Snapshot());
        // Corrupt stock AST so remaining mod's cache rebuild throws during uninstall of 'first'.
        File.WriteAllBytes(Path.Combine(Stock, player.AstPath), [0, 1, 2]);
        var failedUninstall = installer.Uninstall("first", installed, options);
        Assert.False(failedUninstall.Succeeded);
        Assert.Equal(before, Snapshot());
        Assert.Empty(Directory.EnumerateFileSystemEntries(installed, ".staging-*", SearchOption.AllDirectories));
        Assert.Empty(Directory.EnumerateFileSystemEntries(installed, ".prev-*", SearchOption.AllDirectories));
        // Restore stock AST and verify chaining import-player-clip onto preview/rig.ast preserves prior ACT edits,
        // handles quotes inside leading ACT comments, and rejects clips colliding with stock NoWind.ao view_name.
        Setup();
        File.WriteAllBytes(Path.Combine(Stock, player.ActPath), Encoding.Unicode.GetBytes(
            $"\uFEFF// leading \"quote\" comment\r\nanimated_object \"{player.AoPath}\"\r\n{{\r\n\tIdle = \"idle\";\r\n\tstance Shield {{ }}\r\n}}\r\n"));
        File.WriteAllBytes(Path.Combine(Stock, player.ControllerPath), Encoding.Unicode.GetBytes(
            "\uFEFFAnimationController\r\n{\r\n\tmetadata = \"Art/Models/CHARACTERS/Witch/rig.amd\"\r\n\tview_of = \"idle\"\r\n\t\tview_name = \"stock_view\"\r\n}\r\nMelee\r\n{\r\n\tanimations = '[]'\r\n}\r\n"));
        string glb = Path.Combine(root, "chain.glb");
        string preview = Path.Combine(root, "preview");
        using (var stdout = new StringWriter(CultureInfo.InvariantCulture))
        {
            Assert.Equal(0, NativeModsCliApp.Run(["export-character-rig", "witch", "--stock", Stock, "--reference-clip", "idle", "--out", glb], stdout, TextWriter.Null));
            Assert.Equal(1, NativeModsCliApp.Run(["import-player-clip", glb, "--rig", "witch", "--stock", Stock, "--clip-name", "stock_view", "--out-dir", preview, "--json"], stdout, TextWriter.Null));
            Assert.Equal(0, NativeModsCliApp.Run(["import-player-clip", glb, "--rig", "witch", "--stock", Stock, "--clip-name", "FirstClip", "--action", "Unarmed:FirstAct", "--out-dir", preview], stdout, TextWriter.Null));
            // Copied preview/rig.ast with explicit --act must still resolve the player NoWind.ao controller and reject stock_view collisions.
            Assert.Equal(1, NativeModsCliApp.Run(["import-player-clip", glb, "--rig", Path.Combine(preview, "rig.ast"), "--act", Path.Combine(preview, "Int.act"), "--stock", Stock, "--clip-name", "stock_view", "--out-dir", preview, "--json"], stdout, TextWriter.Null));
            Assert.Equal(0, NativeModsCliApp.Run(["import-player-clip", glb, "--rig", Path.Combine(preview, "rig.ast"), "--stock", Stock, "--clip-name", "SecondClip", "--action", "Shield:SecondAct", "--out-dir", preview], stdout, TextWriter.Null));
        }
        // Clip-only MergeRig for a known player rig must fail closed when the stock controller is missing.
        Assert.Throws<InvalidDataException>(() => AnimationPatchMerger.MergeRig(
            player.AoPath, Fixture(), PoeAstWriter.BuildAmd([Idle]),
            File.ReadAllBytes(Path.Combine(Stock, player.ActPath)), () => null,
            [(new AnimationRigPatch([new("OnlyClip", "move.glb", [])]), new Dictionary<string, GlbScene> { ["move.glb"] = GlbParser.ParseFile(glb) })]));
        string chainedAct = Encoding.Unicode.GetString(File.ReadAllBytes(Path.Combine(preview, "Int.act")));
        Assert.Contains("FirstAct = \"FirstClip\";", chainedAct, StringComparison.Ordinal);
        Assert.Contains("SecondAct = \"SecondClip\";", chainedAct, StringComparison.Ordinal);

        // Uninstalling an animation mod while a remaining text-only mod lacks stock files must clear stale merged cache.
        string staleRoot = Path.Combine(root, "StaleCacheUninstall");
        string animPkg = Package("anim-mod", "AnimClip");
        string textPkg = Path.Combine(Mods, "text-mod");
        Directory.CreateDirectory(Path.Combine(textPkg, "client", "patches"));
        File.WriteAllText(Path.Combine(textPkg, "mod.json"), JsonSerializer.Serialize(new
        {
            id = "text-mod", name = "text-mod", version = "1.0.0", author = "test", enabled = true,
            nativeClient = new { textPatches = (string[])["patches/missing.textpatch.json"] },
        }));
        File.WriteAllText(Path.Combine(textPkg, "client", "patches", "missing.textpatch.json"),
            """{"schemaVersion":1,"modId":"text-mod","targetPath":"Metadata/Nonexistent/Missing.ot","operations":[{"kind":"InsertAfter","anchor":"a","content":"b"}]}""");
        Assert.True(installer.Install(animPkg, staleRoot, new() { StockClientDirectory = Stock }).Succeeded);
        Assert.True(installer.Install(textPkg, staleRoot, new() { StockClientDirectory = Stock }).Succeeded);
        string retained = Directory.GetFiles(staleRoot, "missing.textpatch.json", SearchOption.AllDirectories).Single();
        string original = File.ReadAllText(retained);
        foreach (string invalid in new[] { "   ", original.Replace("InsertAfter", "InvalidKind", StringComparison.Ordinal) })
        {
            File.WriteAllText(retained, invalid);
            Assert.False(installer.Uninstall("anim-mod", staleRoot, options).Succeeded);
            Assert.Equal(2, WaypointModInstaller.ReadLedger(staleRoot).Mods.Count);
        }
        File.WriteAllText(retained, original);
        string staleCache = WaypointModInstaller.GetMergedCacheDirectory(staleRoot);
        Assert.True(File.Exists(Path.Combine(staleCache, AnimationContactsExporter.FileName)));
        Assert.True(installer.Uninstall("anim-mod", staleRoot, new() { StockClientDirectory = Stock }).Succeeded);
        Assert.False(Directory.Exists(staleCache));
        Assert.Null(WaypointModInstaller.ReadLedger(staleRoot).MergedCacheDigest);

        // verify-player-rig with non-player AO key in multi-rig contacts must fail with clean InvalidDataException (not unknown rig crash).
        string multiContacts = Path.Combine(root, "multi-contacts.json");
        File.WriteAllBytes(multiContacts, AnimationContactsExporter.Write(new(1, new()
        {
            ["Metadata/Monsters/Custom/Custom.ao"] = new(new() { ["idle"] = new(1000, []) }),
            [player.AoPath] = new(new() { ["FirstClip"] = new(1000, []) }),
        })));
        using (var stdout = new StringWriter(CultureInfo.InvariantCulture))
        {
            Assert.Equal(1, NativeModsCliApp.Run(["verify-player-rig", Path.Combine(preview, "rig.ast"), "--contacts", multiContacts, "--json"], stdout, TextWriter.Null));
            using var doc = JsonDocument.Parse(stdout.ToString());
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Contains("Specify --ao", doc.RootElement.GetProperty("error").GetString(), StringComparison.Ordinal);
        }
    }
}
