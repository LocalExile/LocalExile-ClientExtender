using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using System.Text.Json;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Mesh;
using LocalExile.Client.Cli;
using LocalExile.Client.Waypoint;
using Xunit;

namespace LocalExile.Client.Cli.Tests;

public sealed class MonsterModdingGapsTests
{
    [Fact]
    public void ConvertGlbSmd_EmitsUtf16LeBomAo_AndPassesValidateWithZeroErrors()
    {
        string tempDir = CreateTempDir("glb-smd-validate");
        try
        {
            string modDir = Path.Combine(tempDir, "mod");
            string clientDir = Path.Combine(modDir, "client");
            Directory.CreateDirectory(clientDir);

            // Convert a minimal rigged scene into client/ payload
            GlbScene scene = BuildMinimalRiggedScene();
            PoeSmdAssetBundle bundle = GlbToSmdConverter.Convert(scene, new PoeSmdMeshOptions
            {
                ArtBasePath = "Art/Models/Mods/test-monster/goblin",
                MetadataBasePath = "Metadata/Monsters/Mods/test-monster",
                ModelBaseName = "goblin",
                ObjectBaseName = "Goblin",
                EmitAoWrapper = true,
            });

            Assert.NotNull(bundle.AoVirtualPath);
            foreach (var (virtualPath, bytes) in bundle.Files)
            {
                string fullPath = Path.Combine(clientDir, virtualPath.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                File.WriteAllBytes(fullPath, bytes);
            }

            // Verify .ao has UTF-16LE BOM (FF FE) + CRLF, while .sm/.mat/.amd are BOM-less UTF-16LE
            byte[] aoBytes = bundle.Files[bundle.AoVirtualPath!];
            Assert.True(aoBytes.Length >= 4);
            Assert.Equal((byte)0xFF, aoBytes[0]);
            Assert.Equal((byte)0xFE, aoBytes[1]);
            string aoText = Encoding.Unicode.GetString(aoBytes, 2, aoBytes.Length - 2);
            Assert.Contains("\r\n", aoText, StringComparison.Ordinal);

            foreach (string noBomPath in bundle.Files.Keys.Where(k =>
                k.EndsWith(".sm", StringComparison.OrdinalIgnoreCase)
                || k.EndsWith(".mat", StringComparison.OrdinalIgnoreCase)
                || k.EndsWith(".amd", StringComparison.OrdinalIgnoreCase)))
            {
                byte[] b = bundle.Files[noBomPath];
                bool hasBom = b.Length >= 2 && ((b[0] == 0xFF && b[1] == 0xFE) || (b[0] == 0xFE && b[1] == 0xFF));
                Assert.False(hasBom, $"Expected BOM-less UTF-16LE for '{noBomPath}'.");
            }

            WriteMinimalModJson(modDir, "test-monster");

            var (exit, stdout, stderr) = RunCli("validate", modDir, "--json");
            Assert.Equal(NativeModsCliApp.ExitSuccess, exit);
            Assert.Equal(string.Empty, stderr);

            using JsonDocument doc = JsonDocument.Parse(stdout);
            Assert.True(doc.RootElement.GetProperty("valid").GetBoolean());
            Assert.Equal(0, doc.RootElement.GetProperty("errorCount").GetInt32());
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    [Fact]
    public void ExtractActActionKeys_HandlesCommentsDirectivesNestedBlocksAndAliases()
    {
        string act = """
            // Leading comment: FakeTop = "nope";
            animated_object "Metadata/Monsters/Mods/test-monster/Goblin.ao"
            {
                // Walk = "walk"; (commented out)
                /*
                   BadBlock = "nope";
                */
                Idle = "idle";
                Run = "run";
                Melee = "attack1, attack2";
                then "attack_followup";
                Emerge = "emerge"
                    effect_detached "Metadata/Effects/foo.ao" "release";
                timeline_variation SomeName::1 "Metadata/foo.atl";
                custom_directive "arg" = "val";
                flag == "x" = "y";
                if (weapon == 1)
                {
                    TakeHit = "hit"
                    Death = "death"
                }
                Puncture = "@Melee";
            }
            movement_speed 375
            action_set monster
            """;

        IReadOnlyList<(string Key, int LineNumber)> extracted = DualModPackageValidator.ExtractActActionKeys(act);
        string[] keys = extracted.Select(k => k.Key).ToArray();
        Assert.Equal(["Idle", "Run", "Melee", "Emerge", "TakeHit", "Death", "Puncture"], keys);
    }

    [Fact]
    public void ExtractActActionKeys_HandlesSemicolonLessDirectivesAndMultilineStrings()
    {
        string act = """
            animated_object "Metadata/Monsters/Mods/test-monster/Goblin.ao"
            {
                movement_speed 330

                Idle = "idle_01";
                Run =
                "
                    run_01 : speed=380,
                    gallop_01 : min_speed=540
                "
                Emerge = "emerge_01"
                    effect_detached "Metadata/Effects/foo.ao" "release"
                Walk = "walk_01"
                then "walk_02"
                Death = "death_01"

                stance stance2
                {
                    movement_speed 55
                    BadStanceKey = "waddle_01";
                }
            }
            action_set monster
            """;

        IReadOnlyList<(string Key, int LineNumber)> extracted = DualModPackageValidator.ExtractActActionKeys(act);
        Assert.Equal(
            [("Idle", 5), ("Run", 6), ("Emerge", 11), ("Walk", 13), ("Death", 15), ("BadStanceKey", 20)],
            extracted);
    }

    [Fact]
    public void Validate_WithStockAnimationDat_RejectsInvalidActKeysWithAct001_AndAcceptsValidKeys()
    {
        string tempDir = CreateTempDir("act-validate");
        try
        {
            string stockDir = Path.Combine(tempDir, "stock");
            Directory.CreateDirectory(Path.Combine(stockDir, "Data"));
            File.WriteAllBytes(
                Path.Combine(stockDir, "Data", "Animation.datc64"),
                BuildSyntheticAnimationDat("Idle", "Run", "Death", "Emerge", "TakeHit"));

            string modDir = Path.Combine(tempDir, "mod");
            string actPath = Path.Combine(modDir, "client", "Metadata", "Monsters", "Mods", "test-monster", "Goblin.act");
            Directory.CreateDirectory(Path.GetDirectoryName(actPath)!);
            WriteMinimalModJson(modDir, "test-monster");

            // 1. Invalid "Walk" + wrong-case "idle" fail with ACT001 when --stock is provided
            string badAct =
                "animated_object \"Metadata/Monsters/Mods/test-monster/Goblin.ao\"\r\n" +
                "{\r\n" +
                "\tidle = \"idle\";\r\n" +
                "\tWalk = \"walk\";\r\n" +
                "\tDeath = \"death\";\r\n" +
                "}\r\n";
            File.WriteAllBytes(actPath, ModBundlePacker.EncodeClientText(badAct));

            // Offline validation (without --stock) remains non-breaking
            var (offlineExit, _, _) = RunCli("validate", modDir, "--json");
            Assert.Equal(NativeModsCliApp.ExitSuccess, offlineExit);

            // With --stock, ACT001 catches both 'idle' (case mismatch) and 'Walk' (should be 'Run')
            var (badExit, badStdout, badStderr) = RunCli("validate", modDir, "--stock", stockDir, "--json");
            Assert.Equal(NativeModsCliApp.ExitFailure, badExit);
            Assert.Equal(string.Empty, badStderr);

            using (JsonDocument badDoc = JsonDocument.Parse(badStdout))
            {
                Assert.False(badDoc.RootElement.GetProperty("valid").GetBoolean());
                var actDiags = badDoc.RootElement.GetProperty("diagnostics").EnumerateArray()
                    .Where(d => d.GetProperty("code").GetString() == "ACT001")
                    .Select(d => (Line: d.GetProperty("line").GetInt32(), Message: d.GetProperty("message").GetString()!))
                    .ToList();
                Assert.Equal(2, actDiags.Count);
                Assert.Contains(actDiags, d => d.Line == 3 && d.Message.Contains("'idle'", StringComparison.Ordinal) && d.Message.Contains("Did you mean 'Idle'?", StringComparison.Ordinal));
                Assert.Contains(actDiags, d => d.Line == 4 && d.Message.Contains("'Walk'", StringComparison.Ordinal) && d.Message.Contains("'Run'", StringComparison.Ordinal));
            }

            // 2. Valid keys (including built-in Melee and Throw) pass with 0 errors
            string goodAct =
                "animated_object \"Metadata/Monsters/Mods/test-monster/Goblin.ao\"\r\n" +
                "{\r\n" +
                "\tIdle = \"idle\";\r\n" +
                "\tRun = \"run\";\r\n" +
                "\tMelee = \"attack\";\r\n" +
                "\tThrow = \"throw\";\r\n" +
                "\tDeath = \"death\";\r\n" +
                "}\r\n";
            File.WriteAllBytes(actPath, ModBundlePacker.EncodeClientText(goodAct));

            var (goodExit, goodStdout, goodStderr) = RunCli("validate", modDir, "--stock", stockDir, "--json");
            Assert.Equal(NativeModsCliApp.ExitSuccess, goodExit);
            Assert.Equal(string.Empty, goodStderr);
            using (JsonDocument goodDoc = JsonDocument.Parse(goodStdout))
            {
                Assert.True(goodDoc.RootElement.GetProperty("valid").GetBoolean());
                Assert.Equal(0, goodDoc.RootElement.GetProperty("errorCount").GetInt32());
            }

            // 3. Stock directory lacking Animation.datc64 emits ACT002 warning instead of silently pretending it checked
            string emptyStock = Path.Combine(tempDir, "empty-stock");
            Directory.CreateDirectory(emptyStock);
            var (warnExit, warnStdout, _) = RunCli("validate", modDir, "--stock", emptyStock, "--json");
            Assert.Equal(NativeModsCliApp.ExitSuccess, warnExit);
            using (JsonDocument warnDoc = JsonDocument.Parse(warnStdout))
            {
                Assert.Contains(
                    warnDoc.RootElement.GetProperty("diagnostics").EnumerateArray(),
                    d => d.GetProperty("code").GetString() == "ACT002" && d.GetProperty("severity").GetString() == "Warning");
            }
            // 4. Direct DualModPackageValidator enforces case-sensitivity even if caller passes a case-insensitive set
            File.WriteAllBytes(actPath, ModBundlePacker.EncodeClientText(badAct));
            var ignoreCaseSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Idle", "Run", "Death" };
            ValidationReport directReport = DualModPackageValidator.ValidatePackageDirectory(
                modDir,
                currentSdkVersion: null,
                options: new PackageValidationOptions { ValidAnimationKeys = ignoreCaseSet });
            Assert.Contains(directReport.Errors, d =>
                d.Code == "ACT001"
                && d.Line == 3
                && d.Message.Contains("'idle'", StringComparison.Ordinal)
                && d.Message.Contains("Did you mean 'Idle'?", StringComparison.Ordinal));
        }
        finally
        {
            Cleanup(tempDir);
        }
    }

    private static byte[] BuildSyntheticAnimationDat(params string[] ids)
    {
        const int rowStride = 16; // 8-byte string offset + 8 bytes padding
        var fixedRows = new byte[ids.Length * rowStride];
        using var varMs = new MemoryStream();
        Span<byte> sentinel = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(sentinel, Dat64Table.Sentinel);
        varMs.Write(sentinel);

        for (int i = 0; i < ids.Length; i++)
        {
            ulong offset = (ulong)varMs.Position;
            BinaryPrimitives.WriteUInt64LittleEndian(fixedRows.AsSpan(i * rowStride, 8), offset);
            byte[] utf16 = Encoding.Unicode.GetBytes(ids[i]);
            varMs.Write(utf16);
            varMs.Write(new byte[4]); // PoE double UTF-16LE NUL terminator
        }

        byte[] varSection = varMs.ToArray();
        var dat = new byte[4 + fixedRows.Length + varSection.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(dat.AsSpan(0, 4), (uint)ids.Length);
        fixedRows.CopyTo(dat, 4);
        varSection.CopyTo(dat, 4 + fixedRows.Length);
        return dat;
    }

    private static GlbScene BuildMinimalRiggedScene()
    {
        var prim = new GlbPrimitive(
            Name: "Body",
            MaterialIndex: 0,
            Positions: [new Vector3(0, 0, 0), new Vector3(1, 0, 0), new Vector3(0, 1, 0)],
            Normals: [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ],
            Uvs: [new Vector2(0, 0), new Vector2(1, 0), new Vector2(0, 1)],
            Indices: [0, 1, 2],
            SkinInfluences:
            [
                new GlbSkinInfluence(0, 0, 0, 0, 1f, 0f, 0f, 0f),
                new GlbSkinInfluence(0, 0, 0, 0, 1f, 0f, 0f, 0f),
                new GlbSkinInfluence(0, 0, 0, 0, 1f, 0f, 0f, 0f),
            ],
            SkinIndex: 0);

        var materials = new[] { new GlbMaterial("BodyMat", "OPAQUE", false, null, BaseColorFactor: Vector4.One) };
        var nodes = new[]
        {
            new GlbNode(0, "root", -1, Vector3.Zero, Quaternion.Identity, Vector3.One, Matrix4x4.Identity, Matrix4x4.Identity, null, null, []),
        };
        var skins = new[] { new GlbSkin("Rig", [0], [Matrix4x4.Identity], 0) };
        var anims = new[]
        {
            new GlbAnimationClip("idle", 0.5f,
            [
                new GlbAnimationChannel(0, "translation", "LINEAR", [0f, 0.5f], [0f, 0f, 0f, 0f, 0f, 0f]),
            ]),
        };

        return new GlbScene([prim], materials, [], nodes, skins, anims);
    }

    private static void WriteMinimalModJson(string modDir, string modId)
    {
        string json = $$"""
            {
              "id": "{{modId}}",
              "name": "Test Monster",
              "version": "1.0.0",
              "kind": "feature",
              "author": "Test",
              "description": "Test monster mod.",
              "nativeClient": {
                "minSdkVersion": "0.1.0",
                "payloadDir": "client"
              }
            }
            """;
        File.WriteAllText(Path.Combine(modDir, "mod.json"), json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private static (int ExitCode, string StdOut, string StdErr) RunCli(params string[] args)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        int exit = NativeModsCliApp.Run(args, stdout, stderr);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    private static string CreateTempDir(string prefix)
    {
        string path = Path.Combine(Path.GetTempPath(), $"lece-gaps-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void Cleanup(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }
}
