using System.Diagnostics;
using System.Text.Json;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.Waypoint;
using Xunit;

namespace LocalExile.Client.Cli.Tests;

public sealed class SkillCliTests
{
    [Fact]
    public void InspectIncludesCapsHashesCompositeKeysAndEnumBounds()
    {
        using var output = new StringWriter();
        Assert.Equal(0, NativeModsCliApp.Run(["inspect-skill-tables"], output, TextWriter.Null));
        string text = output.ToString();
        Assert.Contains("GrantedEffectsPerLevel append stride=120 rows=2147483647 U32", text);
        Assert.Contains("Murmur2Utf8SeedC58F1A7B", text);
        Assert.Contains("key=(Id, Variant)", text);
        Assert.Contains("SkillTotemsKey 1..21 excluding 14", text);
        Assert.Contains("ActionTypes append with actionAliases", text);
    }

    [Fact]
    public void ValidateSkillsExpandsAndChecksAssetsAndWireFields()
    {
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string patch = Path.Combine(dir, "skill.datpatch.json");
            File.WriteAllText(patch, """
                {"modId":"demo","skillGems":[{"id":"New","name":"New Gem","activeSkill":
                 {"id":"new_gem","displayedName":"New","actionType":"Fireball","icon_DDSFile":"Art/Mods/demo/new.dds"}}]}
                """);
            using var error = new StringWriter();
            Assert.Equal(1, NativeModsCliApp.Run(["validate-skills", patch], TextWriter.Null, error));
            Assert.Contains("missing package asset", error.ToString());
            Directory.CreateDirectory(Path.Combine(dir, "Art/Mods/demo"));
            File.WriteAllBytes(Path.Combine(dir, "Art/Mods/demo/new.dds"), [1]);
            Assert.Equal(0, NativeModsCliApp.Run(["validate-skills", dir], TextWriter.Null, error));
            File.WriteAllText(patch, """
                {"modId":"demo","tables":{"BuffDefinitions":{"append":[{"key":"bad","fields":{"IsRecovery":true}}]},
                "SkillMineVariations":{"append":[{"key":"bad","fields":{"SkillMinesKey":8}}]}}}
                """);
            Assert.Equal(1, NativeModsCliApp.Run(["validate-skills", dir], TextWriter.Null, error));
            Assert.Contains("0x01c1", error.ToString());
            Assert.Contains("SkillMinesKey", error.ToString());
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void ManifestOnlyAliasAuthorizesRowsInBridgeAndBothCliValidators()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string client = Directory.CreateDirectory(Path.Combine(root, "Client")).FullName;
            string data = Directory.CreateDirectory(Path.Combine(client, "Data")).FullName;
            string stock = Path.Combine(data, "actiontypes.datc64");
            int stride = Dat64SchemaRegistry.LoadDefault329().GetRequiredTable("ActionTypes").RowStride;
            byte[] variable = new byte[12];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(variable, Dat64Table.Sentinel);
            File.WriteAllBytes(stock, new Dat64Table(1, stride, new byte[stride], variable).Serialize());

            string dir = Path.Combine(client, "Mods", "demo");
            string payload = Directory.CreateDirectory(Path.Combine(dir, "client", "Mods", "demo")).FullName;
            string patch = Path.Combine(payload, "skill.datpatch.json");
            File.WriteAllText(patch, """
                {"modId":"demo","tables":{"ActionTypes":{"append":[{"key":"arrow","fields":{"Id":"Alias535"}}]}}}
                """);
            var manifest = new DualModManifest
            {
                Id = "demo", Name = "Demo", Version = "1.0.0", Author = "Test", Description = "Test arrows",
                CompatibleClientVersions = ["0.5.2-beta"], Kind = "feature",
                NativeClient = new NativeClientManifest
                {
                    DatPatches = ["Mods/demo/skill.datpatch.json"], ActionAliases = [new("Alias535", "Fireball")],
                },
            };
            string manifestPath = Path.Combine(dir, "mod.json");
            File.WriteAllText(manifestPath, manifest.ToJson());
            var request = new LeceCacheBridge.BridgeRequest { Action = "validate-package", RootDirectory = root, PackageDirectory = dir };
            var validation = LeceCacheBridge.Execute(request);
            Assert.True(validation.Ok, validation.Error);
            var rebuilt = LeceCacheBridge.Execute(request with { Action = "rebuild-cache" });
            Assert.True(rebuilt.Rebuilt, rebuilt.Error);
            Assert.Contains("ActionTypes", rebuilt.MergedTables);
            var map = ContentRowMap.Parse(File.ReadAllText(Path.Combine(rebuilt.MergedCacheDirectory!, LeceCacheBridge.ContentRowMapFileName)));
            Assert.Equal((ushort)62136, map.Tables["ActionTypes"].Entries["arrow"].Hash16);
            Assert.True(LeceCacheBridge.CheckCache(request).IsCurrent);
            File.SetLastWriteTimeUtc(stock, File.GetLastWriteTimeUtc(stock).AddMinutes(1));
            Assert.False(LeceCacheBridge.CheckCache(request).IsCurrent);
            using var errors = new StringWriter();
            Assert.Equal(0, NativeModsCliApp.Run(["rebuild-cache", "--root", root], TextWriter.Null, errors));
            Assert.True(LeceCacheBridge.CheckCache(request).IsCurrent);
            foreach (string relative in new[] { "Game.exe", "Content.ggpk", "Bundles2/_.index.bin" })
            {
                string path = Path.Combine(client, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, [1]);
                Assert.False(LeceCacheBridge.CheckCache(request).IsCurrent);
                File.Delete(path);
                Assert.True(LeceCacheBridge.CheckCache(request).IsCurrent);
            }

            foreach (string command in new[] { "validate", "validate-skills" })
            foreach (string input in new[] { dir, patch })
                Assert.True(NativeModsCliApp.Run([command, input], TextWriter.Null, errors) == 0, errors.ToString());

            Assert.True(NativeModsCliApp.Run(["validate-skills", patch, "--stock", client], TextWriter.Null, errors) == 0,
                errors.ToString());

            // This companion has no patch file. The candidate now declares its alias only in the patch.
            string other = Directory.CreateDirectory(Path.Combine(client, "Mods", "other")).FullName;
            File.WriteAllText(Path.Combine(other, "mod.json"), (manifest with
            {
                Id = "other", NativeClient = new() { ActionAliases = [new("Alias540", "IceShot")] },
            }).ToJson());
            File.WriteAllText(manifestPath, (manifest with { NativeClient = manifest.NativeClient with { ActionAliases = [] } }).ToJson());
            File.WriteAllText(patch, (DatPatchDocument.LoadFromFile(patch) with { ActionAliases = manifest.NativeClient.ActionAliases }).ToJson());
            foreach (string command in new[] { "validate", "validate-skills" })
            {
                using var collision = new StringWriter();
                Assert.Equal(1, NativeModsCliApp.Run([command, dir, "--against", other], TextWriter.Null, collision));
                Assert.Contains("CNF014", collision.ToString());
            }
            foreach (string action in new[] { "validate-package", "rebuild-cache" })
            {
                var result = LeceCacheBridge.Execute(request with { Action = action });
                Assert.False(result.Ok);
                Assert.Equal("CNF014", Assert.Single(result.Conflicts).Code);
            }
            var reverse = LeceCacheBridge.ValidatePackage(request with { PackageDirectory = other });
            Assert.Equal("CNF014", Assert.Single(reverse.Conflicts).Code);
            Assert.True(LeceCacheBridge.CheckCache(request with { EnabledModIds = ["other"] }).HasMergedContent);
            using var combined = new StringWriter();
            Assert.Equal(1, NativeModsCliApp.Run(["validate-skills", Path.Combine(client, "Mods")], TextWriter.Null, combined));
            Assert.Contains("CNF014", combined.ToString());
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void RebuildCacheAndBridgeBuildCheckExportAndClean()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string clientDir = Directory.CreateDirectory(Path.Combine(root, "Client")).FullName;
            string dataDir = Directory.CreateDirectory(Path.Combine(clientDir, "Data")).FullName;
            string modDir = Directory.CreateDirectory(Path.Combine(clientDir, "Mods", "demo-skill")).FullName;
            string exportDir = Path.Combine(root, "server-export");

            // Minimal stock ClientStrings.datc64 (1 empty row, stride from default schema).
            int stride = AssetPipeline.Dat64.Dat64SchemaRegistry.LoadDefault329().GetRequiredTable("ClientStrings").RowStride;
            byte[] dat = new byte[4 + stride + 8 + 4];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(dat, 1);
            dat.AsSpan(4 + stride, 8).Fill(0xBB);
            File.WriteAllBytes(Path.Combine(dataDir, "clientstrings.datc64"), dat);

            File.WriteAllText(Path.Combine(modDir, "mod.json"), """
                {"schemaVersion":1,"id":"demo-skill","name":"Demo Skill","version":"1.0.0",
                 "nativeClient":{"datPatches":["patches/demo.datpatch.json"]}}
                """);
            Directory.CreateDirectory(Path.Combine(modDir, "patches"));
            File.WriteAllText(Path.Combine(modDir, "patches", "demo.datpatch.json"), """
                {"modId":"demo-skill","tables":{"ClientStrings":{"append":[{"key":"k1","fields":{"Id":"DemoKey","Text":"Hello"}}]}}}
                """);

            // Check reports stale before first build.
            using var checkOut = new StringWriter();
            Assert.Equal(1, NativeModsCliApp.Run(["rebuild-cache", "--root", root, "--check", "--json"], checkOut, TextWriter.Null));
            using (var doc = JsonDocument.Parse(checkOut.ToString()))
            {
                Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
                Assert.False(doc.RootElement.GetProperty("isCurrent").GetBoolean());
                Assert.True(doc.RootElement.GetProperty("hasMergedContent").GetBoolean());
            }

            // Rebuild succeeds and exports server projection bundle.
            using var buildOut = new StringWriter();
            Assert.Equal(0, NativeModsCliApp.Run(["rebuild-cache", "--root", root, "--server-export-dir", exportDir, "--json"], buildOut, TextWriter.Null));
            using (var doc = JsonDocument.Parse(buildOut.ToString()))
            {
                Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
                Assert.True(doc.RootElement.GetProperty("rebuilt").GetBoolean());
                Assert.True(doc.RootElement.GetProperty("isCurrent").GetBoolean());
            }
            Assert.True(File.Exists(Path.Combine(clientDir, "Mods", ".merged-cache", "content-row-map.json")));
            Assert.True(File.Exists(Path.Combine(exportDir, "content-row-map.json")));

            // Subsequent check via InvokeJson reports current.
            string bridgeReply = LocalExile.Client.Waypoint.LeceCacheBridge.InvokeJson(JsonSerializer.Serialize(new
            {
                action = "check-cache",
                rootDirectory = root,
            }));
            using (var doc = JsonDocument.Parse(bridgeReply))
            {
                Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
                Assert.True(doc.RootElement.GetProperty("isCurrent").GetBoolean());
            }

            // Clean removes .merged-cache/.
            using var cleanOut = new StringWriter();
            Assert.Equal(0, NativeModsCliApp.Run(["rebuild-cache", "--root", root, "--clean", "--json"], cleanOut, TextWriter.Null));
            Assert.False(Directory.Exists(Path.Combine(clientDir, "Mods", ".merged-cache")));

            // Waypoint deployed layout: Client/Mods/<id>/files/... + flat .client-mod-state.json toggle.
            string wpModDir = Path.Combine(clientDir, "Mods", "wp-mod");
            Directory.CreateDirectory(Path.Combine(wpModDir, "files", "patches"));
            File.WriteAllText(Path.Combine(wpModDir, "mod.json"), """
                {"schemaVersion":1,"id":"wp-mod","name":"WP Mod","version":"1.0.0",
                 "nativeClient":{"datPatches":["patches/wp.datpatch.json"]}}
                """);
            File.WriteAllText(Path.Combine(wpModDir, "files", "patches", "wp.datpatch.json"), """
                {"modId":"wp-mod","tables":{"ClientStrings":{"append":[{"key":"wp1","fields":{"Id":"WpKey","Text":"Hi"}}]}}}
                """);
            File.WriteAllText(Path.Combine(clientDir, "Mods", ".client-mod-state.json"), """{"demo-skill":false,"wp-mod":true}""");
            string wpReply = LocalExile.Client.Waypoint.LeceCacheBridge.InvokeJson(JsonSerializer.Serialize(new
            {
                action = "rebuild-cache",
                rootDirectory = root,
            }));
            using (var doc = JsonDocument.Parse(wpReply))
            {
                Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
                Assert.True(doc.RootElement.GetProperty("rebuilt").GetBoolean());
                var mods = doc.RootElement.GetProperty("includedMods").EnumerateArray().Select(e => e.GetString()!).ToArray();
                Assert.Equal(["wp-mod"], mods);
            }

            // Trailing directory separators on serverExportDirectory and modsDirectory must not break swaps or parent resolution.
            string trailingExport = exportDir + Path.DirectorySeparatorChar;
            string trailingMods = Path.Combine(clientDir, "Mods") + Path.DirectorySeparatorChar;
            string trailingReply = LocalExile.Client.Waypoint.LeceCacheBridge.InvokeJson(JsonSerializer.Serialize(new
            {
                action = "rebuild-cache",
                modsDirectory = trailingMods,
                serverExportDirectory = trailingExport,
            }));
            using (var doc = JsonDocument.Parse(trailingReply))
            {
                Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
                Assert.True(doc.RootElement.GetProperty("rebuilt").GetBoolean());
            }
            Assert.True(File.Exists(Path.Combine(exportDir, "content-row-map.json")));

            // Deleting a declared merged .datc64 must mark the cache stale on check-cache.
            File.Delete(Path.Combine(clientDir, "Mods", ".merged-cache", "Data", "ClientStrings.datc64"));
            string staleReply = LocalExile.Client.Waypoint.LeceCacheBridge.InvokeJson(JsonSerializer.Serialize(new
            {
                action = "check-cache",
                modsDirectory = trailingMods,
            }));
            using (var doc = JsonDocument.Parse(staleReply))
            {
                Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
                Assert.False(doc.RootElement.GetProperty("isCurrent").GetBoolean());
            }

            // Missing declared datPatches file in an enabled mod must fail closed instead of silently skipping.
            File.Delete(Path.Combine(wpModDir, "files", "patches", "wp.datpatch.json"));
            string missingPatchReply = LocalExile.Client.Waypoint.LeceCacheBridge.InvokeJson(JsonSerializer.Serialize(new
            {
                action = "rebuild-cache",
                rootDirectory = root,
            }));
            using (var doc = JsonDocument.Parse(missingPatchReply))
            {
                Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
                Assert.Contains("missing datPatch", doc.RootElement.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void NullActionAliasesDoesNotThrowAndCrossModAliasChainValidatesWithCompanion()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string nullMod = Directory.CreateDirectory(Path.Combine(root, "null-aliases")).FullName;
            File.WriteAllText(Path.Combine(nullMod, "mod.json"), """
                {"schemaVersion":1,"id":"null-aliases","name":"Null Aliases","version":"1.0.0",
                 "nativeClient":{"actionAliases":null}}
                """);
            using var nullOut = new StringWriter();
            using var nullErr = new StringWriter();
            int exitNull = NativeModsCliApp.Run(["validate", nullMod], nullOut, nullErr);
            Assert.NotEqual(0, exitNull);
            Assert.Contains("DAT035", nullOut.ToString() + nullErr.ToString(), StringComparison.Ordinal);

            string modA = Directory.CreateDirectory(Path.Combine(root, "mod-a")).FullName;
            File.WriteAllText(Path.Combine(modA, "mod.json"), """
                {"schemaVersion":1,"id":"mod-a","name":"Mod A","version":"1.0.0",
                 "nativeClient":{"actionAliases":[{"newActionId":"Pr3ChainBase","baseActionId":"BurningArrow","mode":"Both"}]}}
                """);
            string modB = Directory.CreateDirectory(Path.Combine(root, "mod-b")).FullName;
            File.WriteAllText(Path.Combine(modB, "mod.json"), """
                {"schemaVersion":1,"id":"mod-b","name":"Mod B","version":"1.0.0","depends":["mod-a"],
                 "nativeClient":{"datPatches":["patches/b.datpatch.json"]}}
                """);
            Directory.CreateDirectory(Path.Combine(modB, "patches"));
            File.WriteAllText(Path.Combine(modB, "patches", "b.datpatch.json"), """
                {"modId":"mod-b","depends":["mod-a"],
                 "actionAliases":[{"newActionId":"Pr3ChainLeaf","baseActionId":"Pr3ChainBase","mode":"Ranged1"}]}
                """);
            using var chainOut = new StringWriter();
            using var chainErr = new StringWriter();
            Assert.Equal(0, NativeModsCliApp.Run(["validate-skills", modB, "--against", modA], chainOut, chainErr));

            // Corrupted companion mod.json attributes DAT002 to mod.json, not the valid .datpatch.json.
            string badManifestMod = Directory.CreateDirectory(Path.Combine(root, "bad-manifest")).FullName;
            File.WriteAllText(Path.Combine(badManifestMod, "mod.json"), "{ invalid json");
            Directory.CreateDirectory(Path.Combine(badManifestMod, "patches"));
            string goodPatch = Path.Combine(badManifestMod, "patches", "good.datpatch.json");
            File.WriteAllText(goodPatch, """{"modId":"bad-manifest","tables":{}}""");
            var parsed = DatPatchValidator.ValidateFiles([goodPatch]);
            Assert.Contains(parsed.Diagnostics, d => d.Code == "DAT002" && d.FilePath?.EndsWith("mod.json", StringComparison.OrdinalIgnoreCase) == true);

            // Stock fingerprint includes *.datcl64 siblings and treats case-equivalent stockDir/clientDir identically on Windows.
            string clientDir = Directory.CreateDirectory(Path.Combine(root, "Client")).FullName;
            string dataDir = Directory.CreateDirectory(Path.Combine(clientDir, "Data")).FullName;
            string modDir = Directory.CreateDirectory(Path.Combine(clientDir, "Mods", "fp-mod")).FullName;
            int stride = AssetPipeline.Dat64.Dat64SchemaRegistry.LoadDefault329().GetRequiredTable("ClientStrings").RowStride;
            byte[] dat = new byte[4 + stride + 8 + 4];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(dat, 1);
            dat.AsSpan(4 + stride, 8).Fill(0xBB);
            File.WriteAllBytes(Path.Combine(dataDir, "clientstrings.datc64"), dat);
            string sibling = Path.Combine(dataDir, "clientstrings.datcl64");
            File.WriteAllBytes(sibling, dat);
            File.WriteAllText(Path.Combine(clientDir, "Game.exe"), "stub-exe");
            File.WriteAllText(Path.Combine(modDir, "mod.json"), """
                {"schemaVersion":1,"id":"fp-mod","name":"FP","version":"1.0.0",
                 "nativeClient":{"datPatches":["patches/fp.datpatch.json"]}}
                """);
            Directory.CreateDirectory(Path.Combine(modDir, "patches"));
            File.WriteAllText(Path.Combine(modDir, "patches", "fp.datpatch.json"), """
                {"modId":"fp-mod","tables":{"ClientStrings":{"append":[{"key":"k1","fields":{"Id":"FpKey","Text":"Hi"}}]}}}
                """);
            var rebuilt = LocalExile.Client.Waypoint.LeceCacheBridge.RebuildCache(new()
            {
                Action = "rebuild-cache",
                ClientDirectory = clientDir,
                StockClientDirectory = clientDir,
            });
            Assert.True(rebuilt.Ok);
            if (OperatingSystem.IsWindows())
            {
                var caseCheck = LocalExile.Client.Waypoint.LeceCacheBridge.CheckCache(new()
                {
                    Action = "check-cache",
                    ClientDirectory = clientDir,
                    StockClientDirectory = clientDir.ToUpperInvariant(),
                });
                Assert.True(caseCheck.Ok && caseCheck.IsCurrent);
            }
            File.WriteAllBytes(sibling, [.. dat, 0x00]);
            var siblingStale = LocalExile.Client.Waypoint.LeceCacheBridge.CheckCache(new()
            {
                Action = "check-cache",
                ClientDirectory = clientDir,
                StockClientDirectory = clientDir,
            });
            Assert.True(siblingStale.Ok && !siblingStale.IsCurrent);
        }
        finally { Directory.Delete(root, true); }
    }
}
