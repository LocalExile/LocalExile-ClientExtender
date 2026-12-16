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

    [Theory]
    [InlineData("client")]
    [InlineData("client-assets")]
    [InlineData("assets/client")]
    public void RuntimeEffectsUseOnlyThePatchPayload(string payload)
    {
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            const string effect = "Metadata/Effects/Mods/test-aura/glow.epk";
            const string dll = "test-aura.Client.dll";
            File.Copy(typeof(SkillCliTests).Assembly.Location, Path.Combine(dir, dll));
            string patch = Path.Combine(Directory.CreateDirectory(Path.Combine(dir, payload, "patches")).FullName, "glow.datpatch.json");
            File.WriteAllText(patch, """
                {"schemaVersion":1,"modId":"test-aura","tables":{"BuffVisuals":{"append":[
                  {"key":"glow","cloneFromId":"celestial_spectres","fields":{"Id":"test_glow","EPKFile":"Metadata/Effects/Mods/test-aura/glow.epk"}}]}}}
                """);
            // A separate deployed copy under files/ is outside this package's payload.
            string other = Path.Combine(dir, "files", effect);
            Directory.CreateDirectory(Path.GetDirectoryName(other)!);
            File.WriteAllText(other, "unrelated");

            void Check(string[]? declarations, int exitCode, string? expected)
            {
                var client = new Dictionary<string, object>
                {
                    ["assembly"] = dll, ["payloadDir"] = payload, ["datPatches"] = new[] { "patches/glow.datpatch.json" }
                };
                if (declarations is not null) client["runtimeAssets"] = declarations;
                File.WriteAllText(Path.Combine(dir, "mod.json"), JsonSerializer.Serialize(new
                {
                    id = "test-aura", version = "1.0.0", compatibleClientVersions = (string[])["0.8.0-beta"], nativeClient = client
                }));
                foreach (string input in new[] { dir, patch })
                {
                    using var output = new StringWriter();
                    Assert.Equal(exitCode, NativeModsCliApp.Run(["validate", input, "--json"], output, TextWriter.Null));
                    using var json = JsonDocument.Parse(output.ToString());
                    var codes = json.RootElement.GetProperty("diagnostics").EnumerateArray()
                        .Select(d => d.GetProperty("code").GetString());
                    if (expected is null) Assert.Empty(codes);
                    else Assert.Equal(expected, Assert.Single(codes));
                }
            }

            Check(null, 0, "VFX005");
            Check([effect], 0, null);
            Check([], 1, "DAT035");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void MultiPatchValidateDeduplicatesDat035OntoOwningPatchFile()
    {
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            const string dll = "test-aura.Client.dll";
            File.Copy(typeof(SkillCliTests).Assembly.Location, Path.Combine(dir, dll));
            string patchesDir = Directory.CreateDirectory(Path.Combine(dir, "client", "patches")).FullName;
            File.WriteAllText(Path.Combine(patchesDir, "a.datpatch.json"), """
                {"schemaVersion":1,"modId":"test-aura","tables":{"BuffVisuals":{"append":[
                  {"key":"stock_glow","cloneFromId":"celestial_spectres","fields":{"Id":"test_stock","EPKFile":"Metadata/Effects/Spells/fireball/fireball.epk"}}]}}}
                """);
            File.WriteAllText(Path.Combine(patchesDir, "b.datpatch.json"), """
                {"schemaVersion":1,"modId":"test-aura","tables":{"BuffVisuals":{"append":[
                  {"key":"missing_glow","cloneFromId":"celestial_spectres","fields":{"Id":"test_missing","EPKFile":"Metadata/Effects/Mods/test-aura/missing.epk"}}]}}}
                """);
            File.WriteAllText(Path.Combine(dir, "mod.json"), JsonSerializer.Serialize(new
            {
                id = "test-aura", version = "1.0.0", compatibleClientVersions = (string[])["0.8.0-beta"],
                nativeClient = new
                {
                    assembly = dll,
                    datPatches = (string[])["patches/a.datpatch.json", "patches/b.datpatch.json"],
                    runtimeAssets = Array.Empty<string>(),
                }
            }));

            using var output = new StringWriter();
            Assert.Equal(1, NativeModsCliApp.Run(["validate", dir, "--json"], output, TextWriter.Null));
            using var json = JsonDocument.Parse(output.ToString());
            var diags = json.RootElement.GetProperty("diagnostics").EnumerateArray().ToList();
            var single = Assert.Single(diags);
            Assert.Equal("DAT035", single.GetProperty("code").GetString());
            Assert.Equal("patches/b.datpatch.json", single.GetProperty("filePath").GetString());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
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

            string modsRoot = Directory.CreateDirectory(Path.Combine(root, "Client", "Mods")).FullName;
            string modA = Directory.CreateDirectory(Path.Combine(modsRoot, "zzz-base")).FullName;
            File.WriteAllText(Path.Combine(modA, "mod.json"), """
                {"schemaVersion":1,"id":"zzz-base","name":"Mod A","version":"1.0.0",
                 "nativeClient":{"actionAliases":[{"newActionId":"Pr3ChainBase","baseActionId":"BurningArrow","mode":"Both"}]}}
                """);
            string modB = Directory.CreateDirectory(Path.Combine(root, "aaa-leaf")).FullName;
            File.WriteAllText(Path.Combine(modB, "mod.json"), """
                {"schemaVersion":1,"id":"aaa-leaf","name":"Mod B","version":"1.0.0","depends":["zzz-base"],
                 "nativeClient":{"datPatches":["Mods/aaa-leaf/b.datpatch.json"]}}
                """);
            Directory.CreateDirectory(Path.Combine(modB, "client", "Mods", "aaa-leaf"));
            File.WriteAllText(Path.Combine(modB, "client", "Mods", "aaa-leaf", "b.datpatch.json"), """
                {"modId":"aaa-leaf",
                 "actionAliases":[{"newActionId":"Pr3ChainLeaf","baseActionId":"Pr3ChainBase","mode":"Ranged1"}],
                 "tables":{"ActionTypes":{"append":[{"key":"pr3_chain_leaf","fields":{"Id":"Pr3ChainLeaf"}}]}}}
                """);
            using var chainOut = new StringWriter();
            using var chainErr = new StringWriter();
            Assert.True(NativeModsCliApp.Run(["validate", modB, "--against", modA], chainOut, chainErr) == 0, chainOut + chainErr.ToString());
            Assert.True(NativeModsCliApp.Run(["validate-skills", modB, "--against", modA], chainOut, chainErr) == 0, chainOut + chainErr.ToString());
            var bridgeValid = LeceCacheBridge.ValidatePackage(new LeceCacheBridge.BridgeRequest
            {
                Action = "validate-package",
                PackageDirectory = modB,
                ModsDirectory = modsRoot,
                IncludeStandaloneMods = true,
            });
            Assert.True(bridgeValid.Ok, bridgeValid.Error + string.Join("; ", bridgeValid.Diagnostics.Select(d => d.Message)));

            // Missing declared depends fails when target ModId sorts before companion ModId (matching DatPatchMerger).
            string noDepB = Directory.CreateDirectory(Path.Combine(root, "aaa-nodep")).FullName;
            File.WriteAllText(Path.Combine(noDepB, "mod.json"), """
                {"schemaVersion":1,"id":"aaa-nodep","name":"No Dep","version":"1.0.0",
                 "nativeClient":{"actionAliases":[{"newActionId":"Pr3NoDepLeaf","baseActionId":"Pr3ChainBase","mode":"Ranged1"}]}}
                """);
            using var noDepErr = new StringWriter();
            Assert.Equal(1, NativeModsCliApp.Run(["validate", noDepB, "--against", modA], TextWriter.Null, noDepErr));
            Assert.Contains("DAT035", noDepErr.ToString(), StringComparison.Ordinal);

            // Invalid companion alias must never satisfy a dependent alias.
            string badComp = Directory.CreateDirectory(Path.Combine(root, "bad-comp")).FullName;
            File.WriteAllText(Path.Combine(badComp, "mod.json"), """
                {"schemaVersion":1,"id":"bad-comp","name":"Bad Comp","version":"1.0.0",
                 "nativeClient":{"actionAliases":[{"newActionId":"Pr3BrokenBase","baseActionId":"MissingFactory","mode":"Both"}]}}
                """);
            string depOnBad = Directory.CreateDirectory(Path.Combine(root, "dep-bad")).FullName;
            File.WriteAllText(Path.Combine(depOnBad, "mod.json"), """
                {"schemaVersion":1,"id":"dep-bad","name":"Dep Bad","version":"1.0.0","depends":["bad-comp"],
                 "nativeClient":{"actionAliases":[{"newActionId":"Pr3DepBadLeaf","baseActionId":"Pr3BrokenBase","mode":"Ranged1"}]}}
                """);
            using var badCompErr = new StringWriter();
            Assert.Equal(1, NativeModsCliApp.Run(["validate", depOnBad, "--against", badComp], TextWriter.Null, badCompErr));
            Assert.Contains("DAT035", badCompErr.ToString(), StringComparison.Ordinal);
            badCompErr.GetStringBuilder().Clear();
            Assert.Equal(1, NativeModsCliApp.Run(["validate-skills", depOnBad, "--against", badComp], TextWriter.Null, badCompErr));
            Assert.Contains("DAT035", badCompErr.ToString(), StringComparison.Ordinal);

            // Compatible sibling alias must not mask an incompatible mode against the same companion base.
            string modeComp = Directory.CreateDirectory(Path.Combine(root, "mode-comp")).FullName;
            File.WriteAllText(Path.Combine(modeComp, "mod.json"), """
                {"schemaVersion":1,"id":"mode-comp","name":"Mode Comp","version":"1.0.0",
                 "nativeClient":{"actionAliases":[{"newActionId":"Pr3Ranged1Base","baseActionId":"BurningArrow","mode":"Ranged1"}]}}
                """);
            string mixedMod = Directory.CreateDirectory(Path.Combine(root, "mixed-mode")).FullName;
            File.WriteAllText(Path.Combine(mixedMod, "mod.json"), """
                {"schemaVersion":1,"id":"mixed-mode","name":"Mixed","version":"1.0.0","depends":["mode-comp"],
                 "nativeClient":{"actionAliases":[
                   {"newActionId":"Pr3LeafOk","baseActionId":"Pr3Ranged1Base","mode":"Ranged1"},
                   {"newActionId":"Pr3LeafBad","baseActionId":"Pr3Ranged1Base","mode":"Ranged0"}]}}
                """);
            using var mixedErr = new StringWriter();
            Assert.Equal(1, NativeModsCliApp.Run(["validate", mixedMod, "--against", modeComp], TextWriter.Null, mixedErr));
            Assert.Contains("DAT035", mixedErr.ToString(), StringComparison.Ordinal);
            mixedErr.GetStringBuilder().Clear();
            Assert.Equal(1, NativeModsCliApp.Run(["validate-skills", mixedMod, "--against", modeComp], TextWriter.Null, mixedErr));
            Assert.Contains("DAT035", mixedErr.ToString(), StringComparison.Ordinal);

            // Malformed alias with null baseActionId alongside a companion emits DAT035 instead of ArgumentNullException.
            string nullBasePatch = Path.Combine(root, "null-base.datpatch.json");
            File.WriteAllText(nullBasePatch, """
                {"modId":"null-base","depends":["zzz-base"],
                 "actionAliases":[{"newActionId":"BrokenAlias","baseActionId":null}]}
                """);
            var nullBaseResult = DatPatchValidator.ValidateFiles([nullBasePatch], [Path.Combine(modA, "mod.json")]);
            Assert.Contains(nullBaseResult.Diagnostics, d => d.Code == "DAT035");

            // Companion or primary mod.json with "depends": null must not throw NullReferenceException.
            string nullDepsMod = Directory.CreateDirectory(Path.Combine(root, "null-deps")).FullName;
            File.WriteAllText(Path.Combine(nullDepsMod, "mod.json"), """
                {"schemaVersion":1,"id":"null-deps","name":"Null Deps","version":"1.0.0","depends":null,
                 "nativeClient":{"actionAliases":[{"newActionId":"Pr3NullDepsAlias","baseActionId":"BurningArrow"}]}}
                """);
            Assert.Equal(0, NativeModsCliApp.Run(["validate-skills", nullDepsMod], TextWriter.Null, TextWriter.Null));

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

    [Fact]
    public void BridgeGuardsExportOverwriteManualCacheStockUpdatesOfflineTablesDependenciesAndValidation()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string clientDir = Directory.CreateDirectory(Path.Combine(root, "Client")).FullName;
            string dataDir = Directory.CreateDirectory(Path.Combine(clientDir, "Data")).FullName;
            string modsDir = Directory.CreateDirectory(Path.Combine(clientDir, "Mods")).FullName;

            byte[] MakeClientStrings(int rowCount)
            {
                int stride = AssetPipeline.Dat64.Dat64SchemaRegistry.LoadDefault329().GetRequiredTable("ClientStrings").RowStride;
                byte[] dat = new byte[4 + (stride * rowCount) + 8 + 4];
                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(dat, rowCount);
                dat.AsSpan(4 + (stride * rowCount), 8).Fill(0xBB);
                return dat;
            }
            string stockCsPath = Path.Combine(dataDir, "clientstrings.datc64");
            File.WriteAllBytes(stockCsPath, MakeClientStrings(1));

            // 1. Reverse-alphabetical manifest.Depends ('alpha' depends on 'zeta') must match WaypointModInstaller ordering.
            string alphaDir = Directory.CreateDirectory(Path.Combine(modsDir, "alpha", "files", "patches")).FullName;
            File.WriteAllText(Path.Combine(modsDir, "alpha", "mod.json"), """
                {"schemaVersion":1,"id":"alpha","name":"Alpha","version":"1.0.0","depends":["zeta"],
                 "nativeClient":{"datPatches":["patches/a.datpatch.json"]}}
                """);
            File.WriteAllText(Path.Combine(alphaDir, "a.datpatch.json"), """
                {"modId":"alpha","tables":{"ClientStrings":{"append":[{"key":"k_alpha","fields":{"Id":"AlphaKey","Text":"A"}}]}}}
                """);
            string zetaDir = Directory.CreateDirectory(Path.Combine(modsDir, "zeta", "files", "patches")).FullName;
            File.WriteAllText(Path.Combine(modsDir, "zeta", "mod.json"), """
                {"schemaVersion":1,"id":"zeta","name":"Zeta","version":"1.0.0",
                 "nativeClient":{"datPatches":["patches/z.datpatch.json"]}}
                """);
            File.WriteAllText(Path.Combine(zetaDir, "z.datpatch.json"), """
                {"modId":"zeta","tables":{"ClientStrings":{"append":[{"key":"k_zeta","fields":{"Id":"ZetaKey","Text":"Z"}}]}}}
                """);

            // Refuses to overwrite a non-empty export directory containing unrelated files.
            string unrelatedExport = Directory.CreateDirectory(Path.Combine(root, "unrelated-export")).FullName;
            string preciousFile = Path.Combine(unrelatedExport, "keep-me.txt");
            File.WriteAllText(preciousFile, "important");
            var badExport = LocalExile.Client.Waypoint.LeceCacheBridge.Execute(new()
            {
                Action = "rebuild-cache",
                RootDirectory = root,
                ServerExportDirectory = unrelatedExport,
            });
            Assert.False(badExport.Ok);
            Assert.True(File.Exists(preciousFile));
            Assert.False(Directory.Exists(Path.Combine(modsDir, ".merged-cache")));

            // Refuses overlapping serverExportDirectory inside Client/.
            var overlapExport = LocalExile.Client.Waypoint.LeceCacheBridge.Execute(new()
            {
                Action = "rebuild-cache",
                RootDirectory = root,
                ServerExportDirectory = Path.Combine(clientDir, "export-inside-client"),
            });
            Assert.False(overlapExport.Ok);

            // Clean rebuild places 'zeta' before 'alpha' per manifest.Depends.
            var built = LocalExile.Client.Waypoint.LeceCacheBridge.Execute(new()
            {
                Action = "rebuild-cache",
                RootDirectory = root,
            });
            Assert.True(built.Ok, built.Error);
            var rowMap = AssetPipeline.Dat64.ContentRowMap.Parse(
                File.ReadAllText(Path.Combine(modsDir, ".merged-cache", "content-row-map.json")));
            Assert.Equal(1, rowMap.Tables["ClientStrings"].Entries["k_zeta"].RowIndex);
            Assert.Equal(2, rowMap.Tables["ClientStrings"].Entries["k_alpha"].RowIndex);

            // 2. Updating stock ClientStrings.datc64 in place must invalidate check-cache.
            File.WriteAllBytes(stockCsPath, MakeClientStrings(2));
            var afterStockUpdate = LocalExile.Client.Waypoint.LeceCacheBridge.Execute(new()
            {
                Action = "check-cache",
                RootDirectory = root,
            });
            Assert.True(afterStockUpdate.Ok);
            Assert.False(afterStockUpdate.IsCurrent);

            // Rebuild again, then corrupt cached ClientStrings.datc64 -> TableSha256 mismatch must mark stale.
            Assert.True(LocalExile.Client.Waypoint.LeceCacheBridge.Execute(new() { Action = "rebuild-cache", RootDirectory = root }).Ok);
            string cachedCs = Path.Combine(modsDir, ".merged-cache", "Data", "ClientStrings.datc64");
            byte[] corrupted = File.ReadAllBytes(cachedCs);
            corrupted[^1] ^= 0xFF;
            File.WriteAllBytes(cachedCs, corrupted);
            Assert.False(LocalExile.Client.Waypoint.LeceCacheBridge.Execute(new() { Action = "check-cache", RootDirectory = root }).IsCurrent);

            // 3. Offline-only node table in installed mod must be rejected, never published with .offline-node-dat.
            string nodeDir = Directory.CreateDirectory(Path.Combine(modsDir, "node-bad", "files", "patches")).FullName;
            File.WriteAllText(Path.Combine(modsDir, "node-bad", "mod.json"), """
                {"schemaVersion":1,"id":"node-bad","name":"Node Bad","version":"1.0.0",
                 "nativeClient":{"datPatches":["patches/n.datpatch.json"]}}
                """);
            File.WriteAllText(Path.Combine(nodeDir, "n.datpatch.json"), """
                {"modId":"node-bad","tables":{"MapConnections":{"append":[{"key":"c1","fields":{}}]}}}
                """);
            var offlineReply = LocalExile.Client.Waypoint.LeceCacheBridge.Execute(new()
            {
                Action = "rebuild-cache",
                RootDirectory = root,
            });
            Assert.False(offlineReply.Ok);
            Assert.Contains("offline-only", offlineReply.Error, StringComparison.OrdinalIgnoreCase);
            Assert.False(File.Exists(Path.Combine(modsDir, ".merged-cache", ".offline-node-dat")));
            Directory.Delete(Path.Combine(modsDir, "node-bad"), true);

            // 4. Failed overlay-only rebuild must preserve existing cache and fail closed with warnings.
            string overlayOnlyDir = Directory.CreateDirectory(Path.Combine(modsDir, "sprite-only")).FullName;
            File.WriteAllText(Path.Combine(overlayOnlyDir, "mod.json"), """
                {"schemaVersion":1,"id":"sprite-only","name":"Sprite Only","version":"1.0.0",
                 "nativeClient":{"spritePatches":[{"name":"Mods/S1","texture":"Art/a.dds","x1":0,"y1":0,"x2":4,"y2":4}]}}
                """);
            Assert.True(LocalExile.Client.Waypoint.LeceCacheBridge.Execute(new()
            {
                Action = "rebuild-cache",
                RootDirectory = root,
                EnabledModIds = ["alpha", "zeta"],
            }).Ok);
            string preservedRowMap = Path.Combine(modsDir, ".merged-cache", "content-row-map.json");
            Assert.True(File.Exists(preservedRowMap));
            var failedOverlay = LocalExile.Client.Waypoint.LeceCacheBridge.Execute(new()
            {
                Action = "rebuild-cache",
                RootDirectory = root,
                EnabledModIds = ["sprite-only"],
            });
            Assert.False(failedOverlay.Ok);
            Assert.NotEmpty(failedOverlay.Warnings);
            Assert.True(File.Exists(preservedRowMap));

            // 5. Manually built .merged-cache (no .merge-fingerprint.json) must NOT be deleted by EnsureMergedCacheUpToDate.
            File.Delete(Path.Combine(modsDir, ".merged-cache", LocalExile.Client.Waypoint.LeceCacheBridge.MergeFingerprintFileName));
            File.WriteAllText(Path.Combine(modsDir, ".client-mod-state.json"), """{"alpha":false,"zeta":false,"sprite-only":false}""");
            Assert.Null(LocalExile.Client.Waypoint.LeceCacheBridge.EnsureMergedCacheUpToDate(clientDir, modsDir));
            Assert.True(File.Exists(preservedRowMap));

            // 6. ValidatePackage must report broken enabled installed mod instead of silently returning Ok=true,
            //    and still detect CNF012 statFilterOverrides conflicts against healthy installed mods.
            string healthyModDir = Directory.CreateDirectory(Path.Combine(modsDir, "filter-owner", "files", "patches")).FullName;
            File.WriteAllText(Path.Combine(modsDir, "filter-owner", "mod.json"), """
                {"schemaVersion":1,"id":"filter-owner","name":"Filter Owner","version":"1.0.0",
                 "nativeClient":{"datPatches":["patches/f.datpatch.json"]}}
                """);
            File.WriteAllText(Path.Combine(healthyModDir, "f.datpatch.json"), """
                {"modId":"filter-owner","statFilterOverrides":[{"skillId":"fireball","filters":["$spell_damage"]}]}
                """);
            string brokenModDir = Directory.CreateDirectory(Path.Combine(modsDir, "broken-installed")).FullName;
            File.WriteAllText(Path.Combine(brokenModDir, "mod.json"), """
                {"schemaVersion":1,"id":"broken-installed","name":"Broken","version":"1.0.0",
                 "nativeClient":{"datPatches":["patches/missing.datpatch.json"]}}
                """);
            string candidateDir = Directory.CreateDirectory(Path.Combine(root, "candidate-pkg")).FullName;
            Directory.CreateDirectory(Path.Combine(candidateDir, "client", "patches"));
            File.WriteAllText(Path.Combine(candidateDir, "mod.json"), """
                {"schemaVersion":1,"id":"candidate-pkg","name":"Candidate","version":"1.0.0",
                 "nativeClient":{"datPatches":["patches/c.datpatch.json"]}}
                """);
            File.WriteAllText(Path.Combine(candidateDir, "client", "patches", "c.datpatch.json"), """
                {"modId":"candidate-pkg","statFilterOverrides":[{"skillId":"fireball","filters":["$spell_damage"]}]}
                """);
            var valRes = LocalExile.Client.Waypoint.LeceCacheBridge.Execute(new()
            {
                Action = "validate-package",
                RootDirectory = root,
                PackageDirectory = candidateDir,
                EnabledModIds = ["filter-owner", "broken-installed"],
            });
            Assert.False(valRes.Ok);
            Assert.Contains(valRes.Diagnostics, d => d.Code == "LECE003" && d.Message.Contains("broken-installed", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(valRes.Conflicts, c => c.Code == "CNF012" && c.Resource.Equals("fireball", StringComparison.OrdinalIgnoreCase));

            // Repairing/upgrading a mod whose installed mod.json is corrupt must exclude its own folder instead of emitting LECE003.
            string corruptSameIdDir = Directory.CreateDirectory(Path.Combine(modsDir, "candidate-pkg")).FullName;
            File.WriteAllText(Path.Combine(corruptSameIdDir, "mod.json"), "{ corrupt");
            var repairRes = LocalExile.Client.Waypoint.LeceCacheBridge.Execute(new()
            {
                Action = "validate-package",
                RootDirectory = root,
                PackageDirectory = candidateDir,
                EnabledModIds = ["candidate-pkg"],
            });
            Assert.True(repairRes.Ok, repairRes.Error);
            Assert.DoesNotContain(repairRes.Diagnostics, d => d.Code == "LECE003");
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void ValidateSkillsCombinesMultiFileVariantsAndHonorsCustomPayloadDir()
    {
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            // Custom payloadDir asset must be found by CLI validator without false DAT035.
            string modRoot = Directory.CreateDirectory(Path.Combine(dir, "custom-payload")).FullName;
            Directory.CreateDirectory(Path.Combine(modRoot, "payload", "Art", "Mods", "demo"));
            Directory.CreateDirectory(Path.Combine(modRoot, "payload", "patches"));
            File.WriteAllBytes(Path.Combine(modRoot, "payload", "Art", "Mods", "demo", "icon.dds"), [1]);
            File.WriteAllText(Path.Combine(modRoot, "mod.json"), """
                {"schemaVersion":1,"id":"demo","name":"Demo","version":"1.0.0",
                 "nativeClient":{"payloadDir":"payload","datPatches":["patches/a.datpatch.json","patches/b.datpatch.json"]}}
                """);
            // Descending arrow variants split across two files (slot 3 then slot 2) must expand after combining.
            File.WriteAllText(Path.Combine(modRoot, "payload", "patches", "a.datpatch.json"), """
                {"modId":"demo","skillGems":[{"id":"G1","name":"G1","activeSkill":{"id":"g1","displayedName":"G1","actionType":"Fireball","icon_DDSFile":"Art/Mods/demo/icon.dds"}}],
                 "customProjectiles":[{"id":"Metadata/Projectiles/Mods/demo/P3","artId":"burning_arrow","variant":3,"stockVariantName":"Third"}]}
                """);
            File.WriteAllText(Path.Combine(modRoot, "payload", "patches", "b.datpatch.json"), """
                {"modId":"demo","customProjectiles":[{"id":"Metadata/Projectiles/Mods/demo/P2","artId":"burning_arrow","variant":2,"stockVariantName":"Second"}]}
                """);

            using var err = new StringWriter();
            Assert.Equal(0, NativeModsCliApp.Run(["validate-skills", modRoot], TextWriter.Null, err));
            Assert.Equal(string.Empty, err.ToString());

            var combined = DatPatchValidator.ValidateFiles(
                [Path.Combine(modRoot, "payload", "patches", "a.datpatch.json"),
                 Path.Combine(modRoot, "payload", "patches", "b.datpatch.json")],
                combineModFiles: true);
            Assert.True(combined.IsValid, string.Join("; ", combined.Diagnostics.Select(d => d.Message)));
            var modifies = combined.ParsedDocuments[0].Tables["SkillArtVariations"].Modify;
            Assert.Equal(2, modifies.Count);
            Assert.Equal("Second", modifies[0].Fields["Variants"].GetProperty("appendItems")[0].GetString());
            Assert.Equal("Third", modifies[1].Fields["Variants"].GetProperty("appendItems")[0].GetString());
        }
        finally { Directory.Delete(dir, true); }
    }
}
