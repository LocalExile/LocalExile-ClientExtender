using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Mesh;
using LocalExile.Client.AssetPipeline.Vfx;
using LocalExile.Client.Cli;
using LocalExile.Client.Waypoint;
using Xunit;

namespace LocalExile.Client.Cli.Tests;

public sealed class Lece160CliTests
{
    [Theory]
    [InlineData("Audio/Dialogue/NPC/Nessa/Mods/m/Hi.wav")]
    [InlineData("Audio/Music/Mods/m/Hi.ogg")]
    [InlineData("")]
    public void DatPatchValidator_RejectsBadVoiceLines(string file)
    {
        string tempDir = CreateTempDir("dpv-voice");
        try
        {
            string path = Path.Combine(tempDir, "voice.datpatch.json");
            File.WriteAllText(path, JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                modId = "m",
                voiceLines = new[] { new { id = "M_Hi", npc = "Metadata/NPC/Act1/Nessa", file } },
            }));

            DatPatchValidationResult res = DatPatchValidator.ValidateFiles([path], [], Dat64SchemaRegistry.LoadDefault329());
            Assert.Contains(res.Diagnostics, d => d.Code == "DAT032");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("""[ { "npc": "Metadata/NPC/Act1/Nessa", "file": "Audio/Dialogue/NPC/Nessa/Mods/m/Hi.ogg" } ]""")]
    [InlineData("""[ { "id": "M_Hi", "npc": "Metadata/NPC/Act1/Nessa", "file": "Audio/Dialogue/NPC/Nessa/../Hi.ogg" } ]""")]
    [InlineData("""[ { "id": "M_Hi", "npc": "Metadata/NPC/Act1/Nessa", "file": "Audio/Dialogue/NPC/Nessa/Mods/m/Hi.ogg" }, { "id": "m_hi", "npc": "Metadata/NPC/Act1/Nessa", "file": "Audio/Dialogue/NPC/Nessa/Mods/m/Hi2.ogg" } ]""")]
    public void DatPatchValidator_ReportsMissingIdUnsafePathAndDuplicateIdAsDat032(string voiceLines)
    {
        string tempDir = CreateTempDir("dpv-voice-shape");
        try
        {
            string path = Path.Combine(tempDir, "voice.datpatch.json");
            File.WriteAllText(path, $$"""{ "schemaVersion": 1, "modId": "m", "voiceLines": {{voiceLines}} }""");

            DatPatchValidationResult res = DatPatchValidator.ValidateFiles([path], [], Dat64SchemaRegistry.LoadDefault329());
            Assert.Contains(res.Diagnostics, d => d.Code == "DAT032");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void DatPatchValidator_AcceptsDialogueVoiceLine()
    {
        string tempDir = CreateTempDir("dpv-voice-ok");
        try
        {
            string path = Path.Combine(tempDir, "voice.datpatch.json");
            File.WriteAllText(path, """
            { "schemaVersion": 1, "modId": "m",
              "voiceLines": [ { "id": "M_Hi", "npc": "Metadata/NPC/Act1/Nessa", "file": "Audio/Dialogue/NPC/Nessa/Mods/m/Hi.ogg" } ] }
            """);

            DatPatchValidationResult res = DatPatchValidator.ValidateFiles([path], [], Dat64SchemaRegistry.LoadDefault329());
            Assert.DoesNotContain(res.Diagnostics, d => d.Code == "DAT032");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("""{"key":"AscMod_One","cloneFromId":"Elementalist","fields":{"Name":"One","BackgroundImage":"Art/One"}}""", 0)]
    [InlineData("""{"key":"AscMod_One","cloneFromId":"Elementalist","fields":{"Name":"One","BackgroundImage":"Art/One","ClassNo":2}}""", 1)]
    [InlineData("""{"key":"AscMod_One","fields":{"Id":"Other","Character":1}}""", 5)]
    public void DatPatchValidator_ReportsAscendancyAppendRulesAsDat037(string entry, int expected)
    {
        string tempDir = CreateTempDir("dpv-ascendancy");
        try
        {
            string path = Path.Combine(tempDir, "asc.datpatch.json");
            File.WriteAllText(path, "{\"schemaVersion\":1,\"modId\":\"m\",\"tables\":{\"Ascendancy\":{\"append\":[" + entry + "]}}}");

            DatPatchValidationResult res = DatPatchValidator.ValidateFiles([path], [], Dat64SchemaRegistry.LoadDefault329());
            ValidationDiagnostic[] errors = res.Diagnostics.Where(d => d.Code == AscendancyAppendRules.DiagnosticCode).ToArray();
            Assert.Equal(expected, errors.Length);
            Assert.All(errors, d => Assert.StartsWith("Mod 'm': Ascendancy", d.Message, StringComparison.Ordinal));
            Assert.Equal(expected == 0, res.IsValid);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("""{"key":"AscMod_One","cloneFromId":"Default","fields":{"StartNode":"Art/One/Start"}}""", 0)]
    [InlineData("""{"key":"AscMod_One","cloneFromId":"Default","fields":{"StartNode":""}}""", 1)]
    [InlineData("""{"key":"AscMod_One","fields":{"Id":"Other"}}""", 2)]
    public void DatPatchValidator_ReportsAscendancyArtAppendRulesAsDat039(string entry, int expected)
    {
        string tempDir = CreateTempDir("dpv-ascendancy-art");
        try
        {
            string path = Path.Combine(tempDir, "art.datpatch.json");
            File.WriteAllText(path, "{\"schemaVersion\":1,\"modId\":\"m\",\"tables\":{\"PassiveSkillTreeUIArtAscendancy\":{\"append\":[" + entry + "]}}}");

            DatPatchValidationResult res = DatPatchValidator.ValidateFiles([path], [], Dat64SchemaRegistry.LoadDefault329());
            ValidationDiagnostic[] errors = res.Diagnostics.Where(d => d.Code == AscendancyArtAppendRules.DiagnosticCode).ToArray();
            Assert.Equal(expected, errors.Length);
            Assert.All(errors, d => Assert.StartsWith("Mod 'm': PassiveSkillTreeUIArtAscendancy", d.Message, StringComparison.Ordinal));
            Assert.Equal(expected == 0, res.IsValid);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("""{"key":"AscMod_One_Start","cloneFromId":"atlas_map_tier_1_3","fields":{"PassiveSkillGraphId":45960,"AscendancyKey":"$ref:Ascendancy:AscMod_One","IsAscendancyStartingNode":true}}""", 0)]
    [InlineData("""{"key":"AscMod_One_Start","cloneFromId":"atlas_map_tier_1_3","fields":{"PassiveSkillGraphId":45960,"AscendancyKey":"$ref:Ascendancy:AscMod_One","IsAscendancyStartingNode":true,"IsJewelSocket":true}}""", 1)]
    [InlineData("""{"key":"AscMod_One_Start","fields":{"Id":"Other","AscendancyKey":"$ref:Ascendancy:AscMod_One","SkillType":0}}""", 4)]
    public void DatPatchValidator_ReportsAtlasAscendancyNodeRulesAsDat038(string node, int expected)
    {
        string tempDir = CreateTempDir("dpv-ascendancy-nodes");
        try
        {
            string path = Path.Combine(tempDir, "nodes.datpatch.json");
            File.WriteAllText(path, "{\"schemaVersion\":1,\"modId\":\"m\",\"tables\":{\"Ascendancy\":{\"append\":[" +
                """{"key":"AscMod_One","cloneFromId":"Pathfinder","fields":{"Name":"One","BackgroundImage":"Art/One"}}""" +
                "]},\"PassiveSkills\":{\"append\":[" + node + "]}}}");

            DatPatchValidationResult res = DatPatchValidator.ValidateFiles([path], [], Dat64SchemaRegistry.LoadDefault329());
            ValidationDiagnostic[] errors = res.Diagnostics.Where(d => d.Code == AscendancyNodeAppendRules.DiagnosticCode).ToArray();
            Assert.Equal(expected, errors.Length);
            Assert.All(errors, d => Assert.StartsWith("Mod 'm': PassiveSkills", d.Message, StringComparison.Ordinal));
            Assert.Equal(expected == 0, res.IsValid);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void DatPatchValidator_RegistersVoiceLinesInPass1_EnablingRef_AgainstAndMultiPatchCollisions()
    {
        Dat64SchemaRegistry schema = Dat64SchemaRegistry.LoadDefault329();
        string tempDir = CreateTempDir("dpv-voice-pass1");
        try
        {
            // 1. $ref:NPCTextAudio:<VoiceLineId> resolves cleanly without DAT025.
            string refPath = Path.Combine(tempDir, "ref.datpatch.json");
            File.WriteAllText(refPath, """
            {
              "schemaVersion": 1,
              "modId": "voice-ref-mod",
              "voiceLines": [
                { "id": "My_Nessa_Line", "npc": "Metadata/NPC/Act1/Nessa", "file": "Audio/Dialogue/NPC/Nessa/Mods/m/Hi.ogg" }
              ],
              "tables": {
                "NPCTalk": {
                  "append": [
                    {
                      "key": "my_talk",
                      "cloneFromRow": 0,
                      "fields": { "NPCTextAudioKeys": [ "$ref:NPCTextAudio:My_Nessa_Line" ] }
                    }
                  ]
                }
              }
            }
            """);
            DatPatchValidationResult refRes = DatPatchValidator.ValidateFiles([refPath], [], schema);
            Assert.True(refRes.IsValid, string.Join("; ", refRes.Diagnostics.Select(d => $"{d.Code}:{d.Message}")));
            Assert.DoesNotContain(refRes.Diagnostics, d => d.Code == "DAT025");

            // 2. --against cross-mod voiceLines collision emits DPF002.
            string otherModPath = Path.Combine(tempDir, "other.datpatch.json");
            File.WriteAllText(otherModPath, """
            {
              "schemaVersion": 1,
              "modId": "other-voice-mod",
              "voiceLines": [
                { "id": "  My_Nessa_Line  ", "npc": "Metadata/NPC/Act1/Nessa", "file": "Audio/Dialogue/NPC/Nessa/Mods/o/Hi.ogg" }
              ]
            }
            """);
            DatPatchValidationResult againstRes = DatPatchValidator.ValidateFiles([refPath], [otherModPath], schema);
            Assert.False(againstRes.IsValid);
            Assert.Contains(againstRes.Conflicts, c => c.Code == "DPF002" && c.Resource.Contains("NPCTextAudio:My_Nessa_Line", StringComparison.OrdinalIgnoreCase));

            // 3. Multi-patch intra-mod voiceLines duplicate & null element emit DAT032.
            string multi1 = Path.Combine(tempDir, "multi1.datpatch.json");
            string multi2 = Path.Combine(tempDir, "multi2.datpatch.json");
            File.WriteAllText(multi1, """
            {
              "schemaVersion": 1,
              "modId": "multi-voice",
              "voiceLines": [
                { "id": "DupAcrossFiles", "npc": "Metadata/NPC/Act1/Nessa", "file": "Audio/Dialogue/NPC/Nessa/Mods/m/a.ogg" }
              ]
            }
            """);
            File.WriteAllText(multi2, """
            {
              "schemaVersion": 1,
              "modId": "multi-voice",
              "voiceLines": [
                null,
                { "id": "DupAcrossFiles", "npc": "Metadata/NPC/Act1/Nessa", "file": "Audio/Dialogue/NPC/Nessa/Mods/m/b.ogg" }
              ]
            }
            """);
            DatPatchValidationResult multiRes = DatPatchValidator.ValidateFiles([multi1, multi2], [], schema);
            Assert.False(multiRes.IsValid);
            Assert.True(multiRes.Diagnostics.Count(d => d.Code == "DAT032") >= 2);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void DatPatchValidator_ValidatesFieldTypesRangesLookupsArrayOpsAndCrossModModifyConflicts()
    {
        Dat64SchemaRegistry schema = Dat64SchemaRegistry.LoadDefault329();
        string tempDir = CreateTempDir("dpv");
        try
        {
            string badPath = Path.Combine(tempDir, "bad-types.datpatch.json");
            File.WriteAllText(badPath, """
            {
              "schemaVersion": 1,
              "modId": "bad-types",
              "statDescriptions": [
                { "stats": [], "description": { "variants": [] } }
              ],
              "tables": {
                "CurrencyItems": {
                  "append": [
                    {
                      "key": "bad_cur",
                      "cloneFromRow": 0,
                      "fields": {
                        "StackSize": "not_an_int",
                        "Description": 12345,
                        "BaseItemTypesKey": "$lookup:DoesNotExistTable:Foo"
                      }
                    }
                  ]
                },
                "ItemVisualIdentity": {
                  "append": [
                    {
                      "key": "overflow_hash",
                      "cloneFromRow": 0,
                      "fields": {
                        "Id": "OverflowVis",
                        "HASH16": 70000
                      }
                    }
                  ]
                },
                "BaseItemTypes": {
                  "append": [
                    {
                      "key": "bad_arr_op",
                      "cloneFromRow": 0,
                      "fields": {
                        "Id": "Metadata/Items/Mods/bad/A"
                      },
                      "arrayOps": {
                        "Width": { "appendItems": [ 1 ] }
                      }
                    }
                  ]
                }
              }
            }
            """);

            DatPatchValidationResult res = DatPatchValidator.ValidateFiles([badPath], [], schema);
            Assert.False(res.IsValid);
            Assert.Contains(res.Diagnostics, d => d.Code == "DAT027"); // string for i32 / int for string
            Assert.Contains(res.Diagnostics, d => d.Code == "DAT028"); // u16 > 65535
            Assert.Contains(res.Diagnostics, d => d.Code == "DAT029"); // unknown lookup table
            Assert.Contains(res.Diagnostics, d => d.Code == "DAT030"); // arrayOps on non-array column
            Assert.Contains(res.Diagnostics, d => d.Code == "DAT031"); // multi-stat description <2 stats

            // Cross-mod modify conflict detection (DPF006)
            string modAPath = Path.Combine(tempDir, "mod-a.datpatch.json");
            string modBPath = Path.Combine(tempDir, "mod-b.datpatch.json");
            File.WriteAllText(modAPath, """
            {
              "schemaVersion": 1,
              "modId": "mod-a",
              "tables": {
                "CurrencyItems": {
                  "modify": [ { "id": "Metadata/Items/Currency/CurrencyRemoveMod", "fields": { "StackSize": 50 } } ]
                }
              }
            }
            """);
            File.WriteAllText(modBPath, """
            {
              "schemaVersion": 1,
              "modId": "mod-b",
              "tables": {
                "CurrencyItems": {
                  "modify": [ { "id": "Metadata/Items/Currency/CurrencyRemoveMod", "fields": { "StackSize": 100 } } ]
                }
              }
            }
            """);

            DatPatchValidationResult conflictRes = DatPatchValidator.ValidateFiles([modAPath], [modBPath], schema);
            Assert.False(conflictRes.IsValid);
            Assert.Contains(conflictRes.Conflicts, c => c.Code == "DPF006" && c.Kind == "DatPatchModify");

            // Regression (#5): arrayOps on IsArray && IsInterval columns validate [min, max] pairs (reject scalar elements)
            Dat64SchemaRegistry intervalArraySchema = Dat64SchemaRegistry.LoadFromJson("""
            {
              "tables": [
                {
                  "name": "Tags",
                  "validFor": 3,
                  "columns": [
                    { "name": "Id", "type": "string", "unique": true },
                    { "name": "Ranges", "type": "i32", "array": true, "interval": true }
                  ]
                }
              ]
            }
            """);

            string badIntervalOpPath = Path.Combine(tempDir, "bad-interval-arrayop.datpatch.json");
            File.WriteAllText(badIntervalOpPath, """
            {
              "schemaVersion": 1,
              "modId": "bad-interval-op",
              "tables": {
                "Tags": {
                  "modify": [
                    {
                      "rowIndex": 0,
                      "arrayOps": {
                        "Ranges": { "appendItems": [ 42 ] }
                      }
                    }
                  ]
                }
              }
            }
            """);
            DatPatchValidationResult badIntRes = DatPatchValidator.ValidateFiles([badIntervalOpPath], [], intervalArraySchema);
            Assert.False(badIntRes.IsValid);
            Assert.Contains(badIntRes.Diagnostics, d => d.Code == "DAT030");

            string goodIntervalOpPath = Path.Combine(tempDir, "good-interval-arrayop.datpatch.json");
            File.WriteAllText(goodIntervalOpPath, """
            {
              "schemaVersion": 1,
              "modId": "good-interval-op",
              "tables": {
                "Tags": {
                  "modify": [
                    {
                      "rowIndex": 0,
                      "arrayOps": {
                        "Ranges": {
                          "appendItems": [ [10, 20] ],
                          "setIndex": { "0": { "min": 1, "max": 5 } }
                        }
                      }
                    }
                  ]
                }
              }
            }
            """);
            DatPatchValidationResult goodIntRes = DatPatchValidator.ValidateFiles([goodIntervalOpPath], [], intervalArraySchema);
            Assert.True(goodIntRes.IsValid, string.Join("; ", goodIntRes.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        }
        finally
        {
            DeleteTempDir(tempDir);
        }
    }

    [Fact]
    public void DatPatchValidator_ValidatesLocalizedFieldsAndDetectsCrossModLocalizedConflicts()
    {
        string tempDir = CreateTempDir("localized-validator");
        try
        {
            Dat64SchemaRegistry schema = Dat64SchemaRegistry.LoadDefault329();

            string badPath = Path.Combine(tempDir, "bad-loc.datpatch.json");
            File.WriteAllText(badPath, """
            {
              "schemaVersion": 1,
              "modId": "bad-loc",
              "tables": {
                "BaseItemTypes": {
                  "append": [
                    {
                      "key": "custom_orb",
                      "cloneFromRow": 0,
                      "fields": { "Id": "Metadata/Items/Currency/Mods/bad-loc/Orb", "Name": "Orb" },
                      "localizedFields": { "Klingon": { "Name": "X" }, "zh-TW": { "Id": "Bad" } }
                    }
                  ],
                  "modify": [
                    {
                      "rowIndex": 0,
                      "localizedFields": { "zh-CN": { "InheritsFrom": "Bad" } }
                    }
                  ]
                }
              }
            }
            """);

            DatPatchValidationResult badRes = DatPatchValidator.ValidateFiles([badPath], [], schema);
            Assert.False(badRes.IsValid);
            Assert.Contains(badRes.Diagnostics, d => d.Code == "DAT040");
            Assert.Contains(badRes.Diagnostics, d => d.Code == "DAT041" && d.Message.Contains("append"));
            Assert.Contains(badRes.Diagnostics, d => d.Code == "DAT041" && d.Message.Contains("modify"));

            string locAPath = Path.Combine(tempDir, "loc-a.datpatch.json");
            string locBPath = Path.Combine(tempDir, "loc-b.datpatch.json");
            string locCPath = Path.Combine(tempDir, "loc-c.datpatch.json");
            File.WriteAllText(locAPath, """
            {
              "schemaVersion": 1,
              "modId": "loc-a",
              "tables": {
                "BaseItemTypes": {
                  "modify": [ { "rowIndex": 0, "localizedFields": { "zh-TW": { "Name": "A" } } } ]
                }
              }
            }
            """);
            File.WriteAllText(locBPath, """
            {
              "schemaVersion": 1,
              "modId": "loc-b",
              "tables": {
                "BaseItemTypes": {
                  "modify": [ { "rowIndex": 0, "localizedFields": { "Traditional Chinese": { "Name": "B" } } } ]
                }
              }
            }
            """);
            File.WriteAllText(locCPath, """
            {
              "schemaVersion": 1,
              "modId": "loc-c",
              "tables": {
                "BaseItemTypes": {
                  "modify": [ { "rowIndex": 0, "localizedFields": { "ja": { "Name": "C" } } } ]
                }
              }
            }
            """);

            DatPatchValidationResult collision = DatPatchValidator.ValidateFiles([locAPath], [locBPath], schema);
            Assert.False(collision.IsValid);
            Assert.Contains(collision.Conflicts, c =>
                c.Code == "DPF006" && c.Message.Contains("Traditional Chinese", StringComparison.Ordinal));

            DatPatchValidationResult disjoint = DatPatchValidator.ValidateFiles([locAPath], [locCPath], schema);
            Assert.True(disjoint.IsValid, string.Join("; ", disjoint.Conflicts.Select(c => c.Message)));
        }
        finally
        {
            DeleteTempDir(tempDir);
        }
    }

    [Fact]
    public void New_OverlayAndDual_ScaffoldConditionalSdkFallbackAndNoDeadTooltipBoilerplate()
    {
        string tempRoot = CreateTempDir("scaffolds");
        string overlayDir = Path.Combine(tempRoot, "telemetry-hud");
        string dualDir = Path.Combine(tempRoot, "dual-clean");
        string tier1Dir = Path.Combine(tempRoot, "tier1-clean");
        try
        {
            // 1. nativemods new overlay
            var (ovExit, ovOut, ovErr) = RunCli("new", "overlay", "TelemetryHud", "--out", overlayDir, "--author", "Test");
            Assert.Equal(NativeModsCliApp.ExitSuccess, ovExit);
            Assert.Equal(string.Empty, ovErr);
            Assert.Contains("telemetry-hud", ovOut, StringComparison.Ordinal);

            string ovCsproj = File.ReadAllText(Path.Combine(overlayDir, "TelemetryHudOverlayMod.csproj"));
            Assert.Contains("<Choose>", ovCsproj, StringComparison.Ordinal);
            Assert.Contains("Exists('$(LeceSdkProjectPath)')", ovCsproj, StringComparison.Ordinal);
            Assert.Contains("PackageReference Include=\"LocalExile.Client.Sdk\"", ovCsproj, StringComparison.Ordinal);

            string ovCode = File.ReadAllText(Path.Combine(overlayDir, "TelemetryHudOverlayMod.cs"));
            Assert.Contains("RegisterTab", ovCode, StringComparison.Ordinal);
            Assert.Contains("OverlayTabDescriptor", ovCode, StringComparison.Ordinal);
            Assert.Contains("RegisterControlAction", ovCode, StringComparison.Ordinal);
            Assert.Contains("BeginPlot", ovCode, StringComparison.Ordinal);
            // Regression (#1): never pin collectible ALC via JsonSerializer.Serialize on anonymous/mod-defined types
            Assert.DoesNotContain("JsonSerializer.Serialize(", ovCode, StringComparison.Ordinal);
            Assert.Contains("JsonObject", ovCode, StringComparison.Ordinal);

            var (ovValExit, _, ovValErr) = RunCli("validate", overlayDir, "--sdk-version", "1.6.0");
            Assert.Equal(NativeModsCliApp.ExitSuccess, ovValExit);
            Assert.Equal(string.Empty, ovValErr);

            // 2. nativemods new dual: conditional SDK/ServerBridge fallback & no dead Tooltip:
            Assert.Equal(0, RunCli("new", "dual", "DualClean", "--out", dualDir).ExitCode);
            string dualClientCsproj = File.ReadAllText(Path.Combine(dualDir, "Client", "DualMod.DualClean.Client.csproj"));
            string dualServerCsproj = File.ReadAllText(Path.Combine(dualDir, "Server", "DualMod.DualClean.Server.csproj"));
            string dualClientCode = File.ReadAllText(Path.Combine(dualDir, "Client", "DualCleanClientMod.cs"));
            Assert.Contains("PackageReference Include=\"LocalExile.Client.Sdk\"", dualClientCsproj, StringComparison.Ordinal);
            Assert.Contains("PackageReference Include=\"LocalExile.Client.ServerBridge\"", dualServerCsproj, StringComparison.Ordinal);
            Assert.DoesNotContain("Tooltip:", dualClientCode, StringComparison.Ordinal);

            // 3. nativemods new tier1: no dead Tooltip:
            Assert.Equal(0, RunCli("new", "tier1", "Tier1Clean", "--out", tier1Dir).ExitCode);
            string tier1Code = File.ReadAllText(Path.Combine(tier1Dir, "Tier1CleanLocalExileEntry.cs"));
            Assert.DoesNotContain("Tooltip:", tier1Code, StringComparison.Ordinal);
        }
        finally
        {
            DeleteTempDir(tempRoot);
        }
    }

    [Fact]
    public void Cli_BuildPackDeployAndWatchOnce_WorkEndToEnd()
    {
        string tempRoot = CreateTempDir("workflow");
        string modDir = Path.Combine(tempRoot, "quick-mod");
        string distDir = Path.Combine(tempRoot, "dist");
        string localExileRoot = Path.Combine(tempRoot, "LocalExile");
        try
        {
            Assert.Equal(0, RunCli("new", "tier1", "QuickMod", "--out", modDir).ExitCode);

            // 1. nativemods build (validates script mod with zero csproj cleanly)
            var (buildExit, buildOut, buildErr) = RunCli("build", modDir, "--json");
            Assert.Equal(NativeModsCliApp.ExitSuccess, buildExit);
            Assert.Equal(string.Empty, buildErr);
            using (JsonDocument bd = JsonDocument.Parse(buildOut))
            {
                Assert.True(bd.RootElement.GetProperty("succeeded").GetBoolean());
            }

            // 2. nativemods pack --zip --compression brotli
            var (packExit, packOut, packErr) = RunCli("pack", modDir, "--out", distDir, "--compression", "brotli", "--zip", "--json");
            Assert.Equal(NativeModsCliApp.ExitSuccess, packExit);
            Assert.Equal(string.Empty, packErr);
            string zipPath;
            using (JsonDocument pd = JsonDocument.Parse(packOut))
            {
                zipPath = pd.RootElement.GetProperty("zipPath").GetString()!;
                Assert.True(File.Exists(zipPath));
                Assert.Equal("brotli", pd.RootElement.GetProperty("compression").GetString());
            }

            // 3. nativemods deploy <zip> --target <localExileRoot>
            var (deployExit, deployOut, deployErr) = RunCli("deploy", zipPath, "--target", localExileRoot, "--json");
            Assert.Equal(NativeModsCliApp.ExitSuccess, deployExit);
            Assert.Equal(string.Empty, deployErr);
            using (JsonDocument dd = JsonDocument.Parse(deployOut))
            {
                Assert.True(dd.RootElement.GetProperty("succeeded").GetBoolean());
                Assert.Equal("quick-mod", dd.RootElement.GetProperty("modId").GetString());
            }

            // 4. nativemods watch --once (re-deploys cleanly as an upgrade!)
            var (watchExit, watchOut, watchErr) = RunCli("watch", modDir, "--target", localExileRoot, "--once", "--no-build", "--json");
            Assert.Equal(NativeModsCliApp.ExitSuccess, watchExit);
            Assert.Equal(string.Empty, watchErr);
            using (JsonDocument wd = JsonDocument.Parse(watchOut))
            {
                Assert.True(wd.RootElement.GetProperty("succeeded").GetBoolean());
                Assert.True(wd.RootElement.GetProperty("isUpgrade").GetBoolean());
            }
        }
        finally
        {
            DeleteTempDir(tempRoot);
        }
    }

    [Fact]
    public async Task Cli_Inspect_SupportsGgpkDatc64MeshVfxBankAndLoopbackCtl()
    {
        string tempRoot = CreateTempDir("inspect-all");
        try
        {
            // 1. inspect ggpk
            string ggpkPath = Path.Combine(tempRoot, "Content.ggpk");
            File.WriteAllBytes(ggpkPath, BuildMinimalGgpk("Data/Hello.txt", "world"u8.ToArray()));
            var (gExit, gOut, gErr) = RunCli("inspect", "ggpk", ggpkPath, "--raw", "--prefix", "Data/", "--json");
            Assert.Equal(0, gExit);
            Assert.Equal(string.Empty, gErr);
            using (JsonDocument gd = JsonDocument.Parse(gOut))
            {
                Assert.Equal(1, gd.RootElement.GetProperty("matchCount").GetInt32());
                Assert.Equal("Data/Hello.txt", gd.RootElement.GetProperty("paths")[0].GetString());
            }

            // 2. inspect datc64 (Tags.datc64)
            string tagsPath = Path.Combine(tempRoot, "Tags.datc64");
            Dat64SchemaRegistry schema = Dat64SchemaRegistry.LoadDefault329();
            Dat64TableSchema tagsSchema = schema.GetRequiredTable("Tags");
            byte[] emptyVar = new byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(emptyVar, Dat64Table.Sentinel);
            var patcher = new Dat64TablePatcher(new Dat64Table(0, tagsSchema.RowStride, [], emptyVar));
            byte[] r0 = patcher.CreateBlankRow(tagsSchema);
            patcher.SetString(r0, 0, "currency_tag");
            patcher.AppendRow(r0);
            File.WriteAllBytes(tagsPath, patcher.BuildAndVerify().Serialize());

            var (dExit, dOut, dErr) = RunCli("inspect", "datc64", tagsPath, "--find", "currency", "--json");
            Assert.Equal(0, dExit);
            Assert.Equal(string.Empty, dErr);
            using (JsonDocument dd = JsonDocument.Parse(dOut))
            {
                Assert.True(dd.RootElement.GetProperty("strideMatches").GetBoolean());
                Assert.True(dd.RootElement.GetProperty("isAppendable").GetBoolean());
                Assert.Equal(1, dd.RootElement.GetProperty("sampleRows").GetArrayLength());
            }

            // 3. inspect mesh (.pet VFX & .fmt static mesh)
            string petPath = Path.Combine(tempRoot, "spark.pet");
            File.WriteAllBytes(petPath, VfxAssetParser.WritePet(new PetDocument(5, [new PetEmitterBlock("PointEmitter", "Art/spark.mat", [])])));
            var (pExit, pOut, pErr) = RunCli("inspect", "mesh", petPath, "--json");
            Assert.Equal(0, pExit);
            Assert.Equal(string.Empty, pErr);
            using (JsonDocument pd = JsonDocument.Parse(pOut))
            {
                Assert.True(pd.RootElement.GetProperty("isValid").GetBoolean());
                Assert.Equal("pet", pd.RootElement.GetProperty("format").GetString());
            }

            // 3a. a UTF-16BE .pet is checked as the game gets it (converted like `validate` and the packer do)
            string bePath = Path.Combine(tempRoot, "spark-be.pet");
            File.WriteAllBytes(bePath, [0xFE, 0xFF, .. Encoding.BigEndianUnicode.GetBytes("1\r\n{\r\n\tPointEmitter\r\n\t\"Art/spark.mat\"\r\n}\r\n")]);
            var (beExit, beOut, beErr) = RunCli("inspect", "mesh", bePath, "--json");
            Assert.Equal((0, string.Empty), (beExit, beErr));
            using (JsonDocument bed = JsonDocument.Parse(beOut))
            {
                Assert.True(bed.RootElement.GetProperty("isValid").GetBoolean(), beOut);
            }

            // 3b. inspect an .epk in text mode: referenced files and warnings (a pass with no material) are printed
            string epkPath = Path.Combine(tempRoot, "buff.epk");
            File.WriteAllBytes(epkPath, VfxAssetParser.WriteEpk(new EpkDocument("RenderPasses", [new EpkRenderPass(true, "Append", string.Empty)])
            {
                Statements = [new EpkStatement("ParticleEffect", "\"<root>\" \"Metadata/x/orb.pet\"")],
            }));
            var (eExit, eOut, eErr) = RunCli("inspect", "mesh", epkPath);
            Assert.Equal(0, eExit);
            Assert.Equal(string.Empty, eErr);
            Assert.Contains("  File: Metadata/x/orb.pet", eOut);
            Assert.Contains("  [WARN] .epk pass[0] has no 'filename' material.", eOut);

            string fmtPath = Path.Combine(tempRoot, "prop.fmt");
            var verts = new[]
            {
                new PoeFmtVertex(new(0, 0, 0), new(0, 0, -1), new(1, 0, 0), 1f, new(0, 0)),
                new PoeFmtVertex(new(1, 0, 0), new(0, 0, -1), new(1, 0, 0), 1f, new(1, 0)),
                new PoeFmtVertex(new(0, 1, 0), new(0, 0, -1), new(1, 0, 0), 1f, new(0, 1)),
            };
            var shapes = new[] { new PoeFmtShape("base", "Art/base.mat", 0, 3) };
            (byte[] fmtBytes, byte[] fmtHdr) = PoeFmtWriter.Write(verts, [0u, 1u, 2u], shapes, PoeFmtWriter.ComputeBounds(verts));
            File.WriteAllBytes(fmtPath, fmtBytes);
            File.WriteAllBytes(fmtPath + ".header", fmtHdr);
            var (mExit, mOut, mErr) = RunCli("inspect", "mesh", fmtPath, "--json");
            Assert.Equal(0, mExit);
            Assert.Equal(string.Empty, mErr);
            using (JsonDocument md = JsonDocument.Parse(mOut))
            {
                Assert.Equal(3, md.RootElement.GetProperty("vertexCount").GetInt32());
                Assert.Equal(1, md.RootElement.GetProperty("triangleCount").GetInt32());
            }

            // An older (v6) mesh is checked against its header too: here one with no geometry and its padded header.
            string oldFmtPath = Path.Combine(tempRoot, "old.fmt");
            byte[] oldFmt = new byte[43];
            oldFmt[0] = 6;
            byte[] oldHdr = new byte[128];
            oldHdr[36] = 1;
            File.WriteAllBytes(oldFmtPath, oldFmt);
            File.WriteAllBytes(oldFmtPath + ".header", oldHdr);
            Assert.Equal(0, RunCli("inspect", "mesh", oldFmtPath).ExitCode);
            oldHdr[^1] = 1;
            File.WriteAllBytes(oldFmtPath + ".header", oldHdr);
            Assert.NotEqual(0, RunCli("inspect", "mesh", oldFmtPath).ExitCode);

            // 4. inspect bank
            string bankPath = Path.Combine(tempRoot, "Sample.bank");
            Guid bankGuid = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
            File.WriteAllBytes(bankPath, BuildMinimalFmodBank(bankGuid));
            var (bExit, bOut, bErr) = RunCli("inspect", "bank", bankPath, "--json");
            Assert.Equal(0, bExit);
            Assert.Equal(string.Empty, bErr);
            using (JsonDocument bd = JsonDocument.Parse(bOut))
            {
                Assert.Equal(bankGuid.ToString(), bd.RootElement.GetProperty("bankGuid").GetString());
            }

            // 5. inspect ctl against a live ephemeral loopback TCP server verifying Bearer auth!
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            const string expectedToken = "deadbeef01234567";
            string? receivedAuth = null;

            Task serverTask = Task.Run(() =>
            {
                using TcpClient client = listener.AcceptTcpClient();
                using NetworkStream ns = client.GetStream();
                using var reader = new StreamReader(ns, Encoding.ASCII, leaveOpen: true);
                string? line;
                while (!string.IsNullOrEmpty(line = reader.ReadLine()))
                {
                    if (line.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase))
                    {
                        receivedAuth = line["Authorization:".Length..].Trim();
                    }
                }

                string json = """{"ok":true,"backend":"Dx12","fps":144}""";
                string resp = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(json)}\r\nConnection: close\r\n\r\n{json}";
                ns.Write(Encoding.ASCII.GetBytes(resp));
            });

            var (cExit, cOut, cErr) = RunCli("inspect", "ctl", "health", "--port", port.ToString(CultureInfo.InvariantCulture), "--token", expectedToken, "--json");
            await serverTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(0, cExit);
            Assert.Equal(string.Empty, cErr);
            Assert.Equal($"Bearer {expectedToken}", receivedAuth);
            using (JsonDocument cd = JsonDocument.Parse(cOut))
            {
                Assert.Equal(200, cd.RootElement.GetProperty("statusCode").GetInt32());
                Assert.Equal("Dx12", cd.RootElement.GetProperty("body").GetProperty("backend").GetString());
            }
        }
        finally
        {
            DeleteTempDir(tempRoot);
        }
    }

    private static (int ExitCode, string Stdout, string Stderr) RunCli(params string[] args)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        int exit = NativeModsCliApp.Run(args, stdout, stderr);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    private static byte[] BuildMinimalGgpk(string path, byte[] fileData)
    {
        string[] parts = path.Split('/');
        using var ms = new MemoryStream();
        ms.Write(new byte[32]); // GGPK header placeholder

        long fileOff = ms.Position;
        byte[] fnBytes = Encoding.Unicode.GetBytes(parts[1] + "\0");
        WriteU32(ms, (uint)(44 + fnBytes.Length + fileData.Length));
        ms.Write("FILE"u8);
        WriteU32(ms, (uint)(parts[1].Length + 1));
        ms.Write(SHA256.HashData(fileData));
        ms.Write(fnBytes);
        ms.Write(fileData);

        long subDirOff = ms.Position;
        byte[] dirBytes = Encoding.Unicode.GetBytes(parts[0] + "\0");
        WriteU32(ms, (uint)(48 + dirBytes.Length + 12));
        ms.Write("PDIR"u8);
        WriteU32(ms, (uint)(parts[0].Length + 1));
        WriteU32(ms, 1u);
        ms.Write(new byte[32]);
        ms.Write(dirBytes);
        WriteU32(ms, 0u);
        WriteU64(ms, (ulong)fileOff);

        long rootOff = ms.Position;
        byte[] emptyDir = Encoding.Unicode.GetBytes("\0");
        WriteU32(ms, (uint)(48 + emptyDir.Length + 12));
        ms.Write("PDIR"u8);
        WriteU32(ms, 1u);
        WriteU32(ms, 1u);
        ms.Write(new byte[32]);
        ms.Write(emptyDir);
        WriteU32(ms, 0u);
        WriteU64(ms, (ulong)subDirOff);

        ms.Position = 0;
        WriteU32(ms, 32u);
        ms.Write("GGPK"u8);
        WriteU32(ms, 2u);
        WriteU64(ms, (ulong)rootOff);
        WriteU64(ms, 0UL);
        return ms.ToArray();
    }

    private static byte[] BuildMinimalFmodBank(Guid bankGuid)
    {
        byte[] fmt = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(0, 4), 146u);
        BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(4, 4), 146u);

        byte[] bnki = new byte[32];
        bankGuid.TryWriteBytes(bnki.AsSpan(0, 16));

        using var proj = new MemoryStream();
        proj.Write("PROJ"u8);
        proj.Write("BNKI"u8); WriteU32(proj, 32u); proj.Write(bnki);
        byte[] projBytes = proj.ToArray();

        using var body = new MemoryStream();
        body.Write("FEV "u8);
        body.Write("FMT "u8); WriteU32(body, 8u); body.Write(fmt);
        body.Write("LIST"u8); WriteU32(body, (uint)projBytes.Length); body.Write(projBytes);
        byte[] bodyBytes = body.ToArray();

        using var riff = new MemoryStream();
        riff.Write("RIFF"u8); WriteU32(riff, (uint)bodyBytes.Length); riff.Write(bodyBytes);
        return riff.ToArray();
    }

    private static void WriteU32(Stream s, uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); s.Write(b); }
    private static void WriteU64(Stream s, ulong v) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteUInt64LittleEndian(b, v); s.Write(b); }

    private static string CreateTempDir(string suffix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"cli-lece160-{suffix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void DeleteTempDir(string dir)
    {
        if (Directory.Exists(dir))
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
