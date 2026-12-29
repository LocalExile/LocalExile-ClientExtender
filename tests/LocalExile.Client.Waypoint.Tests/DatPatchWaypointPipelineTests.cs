using System.Buffers.Binary;
using System.Text;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.Host;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Host.Services;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Extend;
using LocalExile.Client.Sdk.Protocol;
using LocalExile.Client.ServerBridge;
using LocalExile.Client.Waypoint;
using Xunit;
using SdkContentRowMap = LocalExile.Client.Sdk.Extend.ContentRowMap;

namespace LocalExile.Client.Waypoint.Tests;

[Collection("LeceCacheBridgeSerial")]
public sealed class DatPatchWaypointPipelineTests
{
    [Fact]
    public void OfflineNodeOutput_IsRejectedByBothManagedDirectoryEntrypoints()
    {
        string directory = Directory.CreateTempSubdirectory("offline-node-overlay-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(directory, "Data"));
            File.WriteAllBytes(Path.Combine(directory, "Data", "BaseItemTypes.datc64"), [1]);
            string marker = Path.Combine(directory, ".offline-node-dat");
            File.WriteAllText(marker, "Standalone output");

            using var bridge = new SimulatedNativeBridge();
            var overlays = new FileOverlayService(bridge);
            var content = new ContentRegistry(overlays);
            content.SetRowMap(new SdkContentRowMap { Digest = "previous-cache" });
            Assert.False(overlays.MountMergedCache(directory, content).Mounted);
            Assert.Null(content.ContentRowMapDigest);
            using var excluded = overlays.RegisterDirectory(directory);
            Assert.Empty(overlays.GetRegisteredOverlays());

            File.Delete(marker);
            using var supported = overlays.RegisterDirectory(directory);
            Assert.Single(overlays.GetRegisteredOverlays());
            const string asset = "Data/BaseItemTypes.datc64";
            Assert.Equal(new byte[] { 1 }, overlays.ReadAllBytes(asset));

            File.WriteAllText(marker, "Standalone output");
            overlays.Invalidate(asset);
            Assert.Null(overlays.ReadAllBytes(asset));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void DualModManifest_RoundTripsDatPatchesAndCatalogSummary()
    {
        var manifest = new DualModManifest
        {
            Id = "custom-orbs",
            Name = "Custom Orbs",
            Description = "Declarative .datpatch.json mod.",
            Author = "Community",
            Version = "1.0.0",
            CompatibleClientVersions = ["0.5.2-beta"],
            Kind = "feature",
            Depends = ["Game"],
            NativeClient = new NativeClientManifest
            {
                SdkVersionRange = ">=1.0.0 <2.0.0",
                PayloadDir = "client",
                DatPatches = ["Mods/custom-orbs/orbs.datpatch.json"],
            },
        };

        string json = manifest.ToJson();
        DualModManifest reparsed = DualModManifest.Parse(json);
        Assert.NotNull(reparsed.NativeClient);
        Assert.Equal(["Mods/custom-orbs/orbs.datpatch.json"], reparsed.NativeClient!.DatPatches);

        var entry = WaypointCatalogModEntry.FromManifest(reparsed, isProject: true, hasSettings: false);
        Assert.Equal(1, entry.NativeClient!.DatPatchesCount);

        ValidationReport report = DualModPackageValidator.ValidateManifest(reparsed, SemVer.Parse(SdkVersion.Current));
        Assert.True(report.IsValid);
    }

    [Fact]
    public void Validator_RejectsClosedTablesStatsAndItemClassesForAppend_AndInvalidDeadStatSlots()
    {
        const string badStatsAppendJson = """
        {
          "schemaVersion": 1,
          "modId": "bad-mod",
          "tables": {
            "Stats": {
              "append": [
                { "key": "illegal_stat", "fields": { "Id": "illegal_stat" } }
              ]
            },
            "ItemClasses": {
              "append": [
                { "key": "illegal_class", "fields": { "Id": "IllegalClass" } }
              ]
            },
            "WorldAreas": {
              "append": [
                { "key": "appendable_area", "fields": { "Id": "CustomArea" } }
              ]
            },
            "UnverifiedTable": {
              "append": [
                { "key": "non_appendable_row", "fields": { "Id": "CustomSkill" } }
              ]
            }
          },
          "allocateDeadStat": [
            { "key": "forbidden_dummy", "preferredSlot": 464 },
            { "key": "not_dead_slot", "preferredSlot": 12 }
          ]
        }
        """;

        var extendedTables = new Dictionary<string, Dat64TableSchema>(
            Dat64SchemaRegistry.LoadDefault329().Tables,
            StringComparer.OrdinalIgnoreCase)
        {
            ["UnverifiedTable"] = new Dat64TableSchema("UnverifiedTable", 1,
            [
                new Dat64ColumnSchema
                {
                    Index = 0,
                    Name = "Id",
                    Type = Dat64ColumnType.String,
                    IsUnique = true,
                    Offset = 0,
                    Size = 8,
                    ElementSize = 8,
                }
            ])
        };
        var extendedSchema = new Dat64SchemaRegistry(extendedTables);

        ValidationReport report = DualModPackageValidator.ValidateDatPatchJson(
            badStatsAppendJson,
            expectedModId: "bad-mod",
            filePath: null,
            schemaRegistry: extendedSchema);
        Assert.False(report.IsValid);
        Assert.Contains(report.Errors, d => d.Code == "DAT004" && d.Message.Contains("Stats", StringComparison.Ordinal));
        Assert.Contains(report.Errors, d => d.Code == "DAT004" && d.Message.Contains("ItemClasses", StringComparison.Ordinal));
        // WorldAreas is appendable since mod areas (cloned map areas) were live-verified.
        Assert.DoesNotContain(report.Errors, d => d.Message.Contains("WorldAreas", StringComparison.Ordinal));
        Assert.Contains(report.Errors, d => d.Code == "DAT005" && d.Message.Contains("UnverifiedTable", StringComparison.Ordinal));
        Assert.Contains(report.Errors, d => d.Code == "DAT009" && d.Message.Contains("464", StringComparison.Ordinal));
        Assert.Contains(report.Errors, d => d.Code == "DAT009" && d.Message.Contains("12", StringComparison.Ordinal));
    }

    [Fact]
    public void Validator_TwoModsSharingSameDatTablesViaDatPatchesHaveZeroConflicts_DuplicateKeyConflicts()
    {
        DatPatchDocument patchA = DatPatchDocument.Parse("""
        {
          "schemaVersion": 1,
          "modId": "mod-alpha",
          "tables": {
            "BaseItemTypes": {
              "append": [{ "key": "alpha_orb", "fields": { "Name": "Alpha Orb" } }]
            }
          },
          "allocateDeadStat": [{ "key": "alpha_stat", "preferredSlot": 99 }]
        }
        """);

        DatPatchDocument patchB = DatPatchDocument.Parse("""
        {
          "schemaVersion": 1,
          "modId": "mod-beta",
          "tables": {
            "BaseItemTypes": {
              "append": [{ "key": "beta_orb", "fields": { "Name": "Beta Orb" } }]
            }
          },
          "allocateDeadStat": [{ "key": "beta_stat", "preferredSlot": 101 }]
        }
        """);

        // Zero conflicts when two mods both append distinct keys to BaseItemTypes!
        Assert.Empty(DualModPackageValidator.DetectDatPatchConflicts([patchA, patchB]));

        // Duplicate (table, entryKey) across mods -> CNF007, duplicate preferredSlot -> CNF008!
        DatPatchDocument patchCollision = DatPatchDocument.Parse("""
        {
          "schemaVersion": 1,
          "modId": "mod-gamma",
          "tables": {
            "BaseItemTypes": {
              "append": [{ "key": "alpha_orb", "fields": { "Name": "Collision Orb" } }]
            }
          },
          "allocateDeadStat": [{ "key": "gamma_stat", "preferredSlot": 99 }]
        }
        """);

        IReadOnlyList<CrossModConflict> conflicts = DualModPackageValidator.DetectDatPatchConflicts([patchA, patchCollision]);
        Assert.Contains(conflicts, c => c.Code == "CNF007" && c.Resource == "BaseItemTypes:alpha_orb");
        Assert.Contains(conflicts, c => c.Code == "CNF008" && c.Resource == "Stats[99]");
    }

    [Fact]
    public async Task WaypointInstaller_BuildsMergedCache_AutoMountsInHostT0_AndVerifiesServerBridgeDigest()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"nativemods-wp-datpatch-{Guid.NewGuid():N}");
        string localExileRoot = Path.Combine(tempRoot, "LocalExile");
        string pkgAlphaDir = Path.Combine(tempRoot, "pkg-alpha");
        string pkgBetaDir = Path.Combine(tempRoot, "pkg-beta");
        string pkgCollisionDir = Path.Combine(tempRoot, "pkg-collision");

        try
        {
            InMemoryDat64Source stock = BuildSyntheticStockSource();

            CreateModPackage(pkgAlphaDir, "mod-alpha", """
            {
              "schemaVersion": 1,
              "modId": "mod-alpha",
              "tables": {
                "ItemVisualIdentity": {
                  "append": [
                    {
                      "key": "alpha_visual",
                      "cloneFromId": "CurrencyRemoveMod",
                      "fields": {
                        "Id": "AlphaVisual",
                        "DDSFile": "Art/2DItems/Currency/Mods/Alpha/AlphaOrb.dds"
                      }
                    }
                  ]
                },
                "BaseItemTypes": {
                  "append": [
                    {
                      "key": "alpha_orb",
                      "cloneFromId": "Metadata/Items/Currency/CurrencyRemoveMod",
                      "fields": {
                        "Id": "Metadata/Items/Currency/Mods/Alpha/AlphaOrb",
                        "Name": "Orb of Alpha",
                        "ItemVisualIdentity": "$ref:ItemVisualIdentity:alpha_visual"
                      },
                      "arrayOps": { "TagsKeys": null }
                    }
                  ]
                },
                "CurrencyItems": {
                  "append": [
                    {
                      "key": "alpha_currency",
                      "cloneFromRow": 0,
                      "fields": {
                        "BaseItemTypesKey": "$ref:BaseItemTypes:alpha_orb",
                        "StackSize": 20,
                        "Description": "Alpha currency"
                      }
                    }
                  ]
                }
              },
              "allocateDeadStat": [
                {
                  "key": "alpha_power",
                  "preferredSlot": 99,
                  "isPublic": true,
                  "description": {
                    "template": "{0:+d}% increased Alpha Power"
                  }
                }
              ]
            }
            """);

            CreateModPackage(pkgBetaDir, "mod-beta", """
            {
              "schemaVersion": 1,
              "modId": "mod-beta",
              "depends": ["mod-alpha"],
              "tables": {
                "ItemVisualIdentity": {
                  "append": [
                    {
                      "key": "beta_visual",
                      "cloneFromId": "CurrencyRemoveMod",
                      "fields": {
                        "Id": "BetaVisual",
                        "DDSFile": "Art/2DItems/Currency/Mods/Beta/BetaOrb.dds"
                      }
                    }
                  ]
                },
                "BaseItemTypes": {
                  "append": [
                    {
                      "key": "beta_orb",
                      "cloneFromId": "Metadata/Items/Currency/CurrencyRemoveMod",
                      "fields": {
                        "Id": "Metadata/Items/Currency/Mods/Beta/BetaOrb",
                        "Name": "Orb of Beta",
                        "ItemVisualIdentity": "$ref:ItemVisualIdentity:beta_visual"
                      }
                    }
                  ]
                },
                "CurrencyItems": {
                  "append": [
                    {
                      "key": "beta_currency",
                      "cloneFromRow": 0,
                      "fields": {
                        "BaseItemTypesKey": "$ref:BaseItemTypes:beta_orb",
                        "FullStack_BaseItemTypesKey": "$ref:BaseItemTypes:alpha_orb",
                        "StackSize": 10,
                        "Description": "Beta shard"
                      }
                    }
                  ]
                }
              }
            }
            """);

            CreateModPackage(pkgCollisionDir, "mod-collision", """
            {
              "schemaVersion": 1,
              "modId": "mod-collision",
              "tables": {
                "BaseItemTypes": {
                  "append": [
                    {
                      "key": "alpha_orb",
                      "cloneFromId": "Metadata/Items/Currency/CurrencyRemoveMod",
                      "fields": {
                        "Id": "Metadata/Items/Currency/Mods/Collision/Orb",
                        "Name": "Duplicate Key Orb"
                      }
                    }
                  ]
                }
              }
            }
            """);

            var installer = new WaypointModInstaller();
            var installOpts = new InstallOptions
            {
                CurrentSdkVersion = SemVer.Parse(SdkVersion.Current),
                Dat64Source = stock,
            };

            // 1. Install mod-alpha -> builds Client/Mods/.merged-cache/
            InstallAuditReport alphaReport = installer.Install(pkgAlphaDir, localExileRoot, installOpts);
            Assert.True(alphaReport.Succeeded, alphaReport.ToHumanReadableSummary());
            Assert.False(string.IsNullOrWhiteSpace(alphaReport.MergedCacheDigest));

            string nodeUpgrade = Path.Combine(tempRoot, "pkg-node-upgrade");
            CreateModPackage(nodeUpgrade, "mod-alpha", """
            {
              "schemaVersion": 1,
              "modId": "mod-alpha",
              "tables": {
                "mApCoNnEcTiOnS": { "append": [{ "key": "edge", "fields": { "MapPinsKey0": null } }] }
              }
            }
            """);
            var before = Directory.EnumerateFiles(localExileRoot, "*", SearchOption.AllDirectories)
                .Order(StringComparer.Ordinal).ToDictionary(path => path, File.ReadAllBytes);
            InstallAuditReport rejected = installer.Install(nodeUpgrade, localExileRoot, installOpts);
            Assert.False(rejected.Succeeded);
            Assert.Contains("DAT033", rejected.ToHumanReadableSummary(), StringComparison.Ordinal);
            Assert.Equal(before.Keys, Directory.EnumerateFiles(localExileRoot, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal));
            foreach (var (path, expected) in before)
            {
                Assert.Equal(expected, File.ReadAllBytes(path));
            }

            // Raw node DATs are refused in the flat and the localized layout; other localized tables still install.
            foreach (string rawDat in new[] { "Data/PassiveSkills.datc64", "Data/English/PassiveSkills.datc64", "Data/French/mappins.datc64", "Data/French/passiveskills.datcl64" })
            {
                string rawPackage = Path.Combine(tempRoot, "pkg-raw-" + Guid.NewGuid().ToString("N"));
                CreateModPackage(rawPackage, "mod-alpha", File.ReadAllText(Path.Combine(pkgAlphaDir, "client", "Mods", "mod-alpha", "content.datpatch.json")));
                string rawPath = Path.Combine(rawPackage, "client", Path.Combine(rawDat.Split('/')));
                Directory.CreateDirectory(Path.GetDirectoryName(rawPath)!);
                File.WriteAllBytes(rawPath, [0]);
                InstallAuditReport rawRejected = installer.Install(rawPackage, localExileRoot, installOpts);
                Assert.False(rawRejected.Succeeded);
                Assert.Contains(rawRejected.Validation.Diagnostics, d => d.Code == "DAT033" && d.Message.Contains(rawDat));
                Assert.Equal(before.Keys, Directory.EnumerateFiles(localExileRoot, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal));
                foreach (var (path, expected) in before)
                {
                    Assert.Equal(expected, File.ReadAllBytes(path));
                }

                File.Move(rawPath, Path.Combine(Path.GetDirectoryName(rawPath)!, "Tags.datc64"));
                Assert.DoesNotContain(installer.AuditPackage(rawPackage, localExileRoot, installOpts).Validation.Diagnostics, d => d.Code == "DAT033");
            }

            string installedPatch = Assert.Single(before.Keys, path => path.EndsWith("content.datpatch.json", StringComparison.Ordinal));
            File.Copy(Path.Combine(nodeUpgrade, "client", "Mods", "mod-alpha", "content.datpatch.json"), installedPatch, overwrite: true);
            var rebuildError = Assert.Throws<InvalidDataException>(() => installer.RebuildMergedCache(localExileRoot, stock));
            Assert.Contains("offline-only table", rebuildError.Message);
            Assert.Equal(alphaReport.MergedCacheDigest, WaypointModInstaller.ReadLedger(localExileRoot).MergedCacheDigest);
            foreach (var (path, expected) in before.Where(entry => entry.Key != installedPatch))
            {
                Assert.Equal(expected, File.ReadAllBytes(path));
            }

            File.WriteAllBytes(installedPatch, before[installedPatch]);

            // 2. Install mod-beta targeting the EXACT SAME .datc64 tables -> ZERO conflicts, merged cache updated!
            InstallAuditReport betaReport = installer.Install(pkgBetaDir, localExileRoot, installOpts);
            Assert.True(betaReport.Succeeded, betaReport.ToHumanReadableSummary());
            Assert.Empty(betaReport.Conflicts);
            Assert.False(string.IsNullOrWhiteSpace(betaReport.MergedCacheDigest));
            Assert.NotEqual(alphaReport.MergedCacheDigest, betaReport.MergedCacheDigest);

            string mergedCacheDir = WaypointModInstaller.GetMergedCacheDirectory(localExileRoot);
            Assert.True(File.Exists(Path.Combine(mergedCacheDir, "Data", "BaseItemTypes.datc64")));
            Assert.True(File.Exists(Path.Combine(mergedCacheDir, "Data", "CurrencyItems.datc64")));
            Assert.True(File.Exists(Path.Combine(mergedCacheDir, "Data", "Stats.datc64")));
            Assert.True(File.Exists(Path.Combine(mergedCacheDir, "Metadata", "StatDescriptions", "mod-alpha_custom_stats.txt")));
            Assert.True(File.Exists(Path.Combine(mergedCacheDir, SdkContentRowMap.FileName)));

            DeploymentLedger ledger = WaypointModInstaller.ReadLedger(localExileRoot);
            Assert.Equal(betaReport.MergedCacheDigest, ledger.MergedCacheDigest);

            File.Copy(Path.Combine(nodeUpgrade, "client", "Mods", "mod-alpha", "content.datpatch.json"), installedPatch, overwrite: true);
            var beforeBlockedUninstall = Directory.EnumerateFiles(localExileRoot, "*", SearchOption.AllDirectories)
                .Order(StringComparer.Ordinal).ToDictionary(path => path, File.ReadAllBytes);
            Assert.False(installer.Uninstall("mod-beta", localExileRoot, installOpts).Succeeded);
            Assert.Equal(beforeBlockedUninstall.Keys, Directory.EnumerateFiles(localExileRoot, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal));
            foreach (var (path, expected) in beforeBlockedUninstall)
            {
                Assert.Equal(expected, File.ReadAllBytes(path));
            }

            File.WriteAllBytes(installedPatch, before[installedPatch]);
            File.AppendAllText(installedPatch, new string(' ', 16 * 1024 * 1024 - before[installedPatch].Length));
            Assert.Equal(betaReport.MergedCacheDigest, installer.RebuildMergedCache(localExileRoot, stock).Digest);
            File.AppendAllText(installedPatch, " ");
            var oversized = Assert.Throws<InvalidDataException>(() => installer.RebuildMergedCache(localExileRoot, stock));
            Assert.Contains("16 MiB", oversized.Message);

            File.Delete(installedPatch);
            Assert.DoesNotContain(installer.AuditPackage(pkgCollisionDir, localExileRoot, installOpts)
                .Validation.Diagnostics, d => d.Code == "DAT034");
            File.WriteAllBytes(installedPatch, before[installedPatch]);

            // 3. Attempting to install mod-collision with duplicate (BaseItemTypes, alpha_orb) is blocked with CNF007!
            InstallAuditReport collisionReport = installer.Install(pkgCollisionDir, localExileRoot, installOpts);
            Assert.False(collisionReport.Succeeded);
            Assert.Contains(collisionReport.Conflicts, c => c.Code == "CNF007" && c.Resource == "BaseItemTypes:alpha_orb");

            // 4. Host t=0 auto-mounts Client/Mods/.merged-cache/, resolves both mods' rows, and matches ServerBridge digest!
            using var sim = new SimulatedNativeBridge();
            var sentRulesetPackets = new List<(byte RulesetId, byte[] InnerPayload)>();
            sim.OnOutgoingRulesetPacket = (rulesetId, innerPayload) => sentRulesetPackets.Add((rulesetId, innerPayload.ToArray()));
            using var host = new ClientHostRuntime(sim, new ClientHostOptions
            {
                ModsRootDirectory = WaypointModInstaller.GetClientModsRoot(localExileRoot),
            });

            Assert.Equal(betaReport.MergedCacheDigest, host.Content.ContentRowMapDigest);
            Assert.True(host.Content.TryResolveRow("BaseItemTypes", "alpha_orb", out ContentRowEntry? alphaRow));
            Assert.True(host.Content.TryResolveRow("BaseItemTypes", "beta_orb", out ContentRowEntry? betaRow));
            Assert.True(host.Content.TryResolveRow("Stats", "alpha_power", out ContentRowEntry? statRow));
            Assert.Equal(99, statRow!.RowIndex);
            Assert.Equal("old_do_not_use_99", statRow.StockId);
            Assert.NotEqual(alphaRow!.RowIndex, betaRow!.RowIndex);

            // Server side loads content-row-map.json from LocalExile root and verifies client handshake digest!
            ServerContentRowMap? serverRowMap = ServerContentRowMap.TryLoadFromLocalExileRoot(localExileRoot);
            Assert.NotNull(serverRowMap);
            Assert.Equal(betaReport.MergedCacheDigest, serverRowMap!.Digest);
            Assert.Equal(alphaRow.RowIndex, serverRowMap.RequireRowIndex("BaseItemTypes", "alpha_orb"));
            Assert.Equal(betaRow.RowIndex, serverRowMap.RequireRowIndex("BaseItemTypes", "beta_orb"));

            var sink = new NullSink();
            using var serverBridge = new ClientBridgeHost(sink, new ClientBridgeOptions
            {
                ContentRowMap = serverRowMap.RowMap,
            });
            ClientHandshake hello = host.SendHandshake();
            Assert.Equal(betaReport.MergedCacheDigest, hello.ContentRowMapDigest);
            Assert.Single(sentRulesetPackets);
            (byte rulesetId, byte[] innerPayload) = sentRulesetPackets[0];
            byte[] rulesetBody = MessageCodec.EncodeRulesetBody(rulesetId, innerPayload);
            Assert.True(await serverBridge.HandleIncomingPacketAsync("conn-wp", IOpcodeRegistry.ClientRulesetOpcode, rulesetBody));
            Assert.True(serverBridge.For("conn-wp").IsContentRowMapDigestMatched);

            // 5. Uninstall mod-beta -> .merged-cache/ rebuilds cleanly back to alpha's digest!
            UninstallResult unBeta = installer.Uninstall("mod-beta", localExileRoot, installOpts);
            Assert.True(unBeta.Succeeded);
            DeploymentLedger afterBeta = WaypointModInstaller.ReadLedger(localExileRoot);
            Assert.Equal(alphaReport.MergedCacheDigest, afterBeta.MergedCacheDigest);

            // 6. Uninstall mod-alpha -> .merged-cache/ is removed and MergedCacheDigest is cleared!
            UninstallResult unAlpha = installer.Uninstall("mod-alpha", localExileRoot, installOpts);
            Assert.True(unAlpha.Succeeded);
            Assert.False(Directory.Exists(mergedCacheDir));
            DeploymentLedger afterAlpha = WaypointModInstaller.ReadLedger(localExileRoot);
            Assert.Null(afterAlpha.MergedCacheDigest);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void SkillPatchInstallComposesFiltersAndRecordsGeneratedFiles()
    {
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            const string path = "Metadata/StatDescriptions/skillpopup_stat_filters.txt";
            var source = new InMemoryDat64Source(new Dictionary<string, byte[]>
            {
                [path] = Encoding.Unicode.GetBytes("\uFEFFgroup spell_damage\r\n{\r\n}\r\n"),
            });
            var installer = new WaypointModInstaller();
            string game = Path.Combine(dir, "game");
            foreach (string mod in new[] { "first", "second" })
            {
                string package = Path.Combine(dir, mod);
                CreateModPackage(package, mod, $$"""
                    {"modId":"{{mod}}","statFilterOverrides":[{"skillId":"{{mod}}","filters":["$spell_damage"]}]}
                    """);
                var report = installer.Install(package, game, new InstallOptions
                {
                    Dat64Source = source, CurrentSdkVersion = SemVer.Parse(SdkVersion.Current),
                    DeployServerFiles = false, UpdateModState = false,
                });
                Assert.True(report.Succeeded, report.ToHumanReadableSummary());
            }
            Assert.False(Directory.Exists(Path.Combine(game, "Mods/Binaries")));
            string cache = WaypointModInstaller.GetMergedCacheDirectory(game);
            string text = File.ReadAllText(Path.Combine(cache, path));
            Assert.Contains("first_first_stat_descriptions.txt", text);
            Assert.Contains("second_second_stat_descriptions.txt", text);
            var map = AssetPipeline.Dat64.ContentRowMap.Parse(File.ReadAllText(Path.Combine(cache, "content-row-map.json")));
            Assert.Equal(3, map.GeneratedOverlays.Count);
            Assert.All(map.GeneratedOverlays, entry => Assert.True(File.Exists(Path.Combine(cache, entry.VirtualPath))));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void SkillPolicyAndPackageAssetsAreCheckedBeforeInstall()
    {
        Assert.All(Dat64SchemaRegistry.SkillTables, table => Assert.Contains(table, DualModPackageValidator.AppendableRegistryTables));
        var report = DualModPackageValidator.ValidateDatPatchJson("""
            {"modId":"demo","tables":{"ActionTypes":{"append":[{"key":"new"}]},
             "SkillTotemVariations":{"append":[{"key":"bad","fields":{"SkillTotemsKey":14}}]},
             "SkillArtVariations":{"append":[{"key":"bad","fields":{"ProjectileArt":[0,1,2,3,4]}}]},
             "ItemisedVisualEffect":{"append":[{"key":"bad","fields":{"Mtx":"$ref:Projectiles:bad"}}]}}}
            """);
        foreach (string expected in new[] { "native action registration", "SkillTotemsKey", "ProjectileArt", "MtxTypeGameSpecific" })
            Assert.Contains(report.Errors, e => e.Message.Contains(expected, StringComparison.Ordinal));
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            CreateModPackage(dir, "demo", """
                {"modId":"demo","customProjectiles":[{"id":"new","aoFiles":["Metadata/Mods/demo/missing.ao"]}]}
                """);
            var invalid = DualModPackageValidator.ValidatePackageDirectory(dir);
            Assert.Contains(invalid.Errors, e => e.Message.Contains("missing.ao", StringComparison.Ordinal));
            Assert.DoesNotContain(invalid.Errors, e => e.Message.Contains(".ot", StringComparison.Ordinal));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void InstalledAliasOnlyModParticipatesInRebuild()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string game = Path.Combine(root, "game");
            string package = Directory.CreateDirectory(Path.Combine(root, "package")).FullName;
            var manifest = new DualModManifest
            {
                Id = "alias-only", Name = "Aliases", Version = "1.0.0", Author = "Test", Description = "Aliases only",
                CompatibleClientVersions = ["0.5.2-beta"], Kind = "feature",
                NativeClient = new() { ActionAliases = [new("Alias535", "Fireball")] },
            };
            File.WriteAllText(Path.Combine(package, "mod.json"), manifest.ToJson());
            var source = new InMemoryDat64Source(new Dictionary<string, byte[]>());
            var installer = new WaypointModInstaller();
            var audit = installer.Install(package, game, new InstallOptions
            {
                Dat64Source = source, CurrentSdkVersion = SemVer.Parse(SdkVersion.Current),
                DeployServerFiles = false, UpdateModState = false,
            });
            Assert.True(audit.Succeeded, audit.ToHumanReadableSummary());
            var result = installer.RebuildMergedCache(game, source);
            Assert.Equal(["alias-only"], result.IncludedMods);
            Assert.Empty(result.MergedTables);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void ManifestAliasAuthorizesPairedDatRowAndConflictsAreDetectedByHash()
    {
        const string json = """
            {"modId":"demo","tables":{"ActionTypes":{"append":[{"key":"arrow","fields":{"Id":"Alias535"}}]}}}
            """;
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            CreateModPackage(dir, "demo", json);
            Assert.False(DualModPackageValidator.ValidatePackageDirectory(dir).IsValid);
            string path = Path.Combine(dir, "mod.json");
            var manifest = DualModManifest.LoadFromFile(path);
            var client = manifest.NativeClient! with { ActionAliases = [new("Alias535", "Fireball")] };
            manifest = manifest with { NativeClient = client };
            File.WriteAllText(path, manifest.ToJson());
            var report = DualModPackageValidator.ValidatePackageDirectory(dir);
            Assert.Empty(report.Errors);
            var missing = manifest with { NativeClient = client with { ContentRegistries = [new("ActionTypes", "Unknown")] } };
            Assert.Contains(DualModPackageValidator.ValidateManifest(missing).Errors, e => e.Code == "NC016");
            const string secondPath = "Mods/demo/extra.datpatch.json";
            File.WriteAllText(Path.Combine(dir, "client", secondPath), """
                {"modId":"demo","actionAliases":[{"newActionId":"Alias540","baseActionId":"IceShot"}]}
                """);
            File.WriteAllText(path, (manifest with { NativeClient = client with { DatPatches = [.. client.DatPatches, secondPath] } }).ToJson());
            var invalid = DualModPackageValidator.ValidatePackageDirectory(dir);
            Assert.Contains(invalid.Errors, e => e.Code == "DAT036");
            Assert.DoesNotContain(invalid.Errors, e => e.Code == "DAT009");
            var patch = WaypointModInstaller.ConsolidateModDatPatches("demo", [], [DatPatchDocument.Parse(json)], client.ActionAliases)!;
            Assert.True(DualModPackageValidator.ValidateDatPatchJson(patch.ToJson(), "demo").IsValid);
            var sibling = patch with { ModId = "other", ActionAliases = [new("Alias540", "IceShot")] };
            Assert.Contains(DualModPackageValidator.DetectDatPatchConflicts([patch, sibling]), c => c.Kind == "ActionAliases");
            Assert.False(DualModPackageValidator.ValidateManifest(manifest with
                { NativeClient = client with { ActionAliases = [new("Alias535", "Unknown")] } }).IsValid);
        }
        finally { Directory.Delete(dir, true); }
    }

    private static string Patch(string id, int hash) => $$"""
        { "schemaVersion": 1, "modId": "{{id}}", "tables": { "WorldAreas": { "append": [
          { "key": "{{id}}", "cloneFromRow": 0, "fields": { "Id": "{{id}}", "HASH16": {{hash}} } }
        ] } } }
        """;
    private static InMemoryDat64Source Stock(bool malformed, byte id = 65)
    {
        var row = new byte[662];
        BinaryPrimitives.WriteUInt64LittleEndian(row, 8);
        byte[] variables = [0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB, id, malformed ? (byte)0xD8 : (byte)0, 0, 0];
        return new(new Dictionary<string, byte[]>
        {
            ["WorldAreas"] = new Dat64Table(1, row.Length, row, variables).Serialize(),
        });
    }
    private static string[] Snapshot(string directory) => Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
        .Order(StringComparer.Ordinal)
        .Select(path => $"{Path.GetRelativePath(directory, path)}:{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)))}")
        .ToArray();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MalformedDatEncodingRejectsInstallAndRebuildWithoutPublication(bool utf16)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string install = Path.Combine(root.FullName, "install");
            string package = Path.Combine(root.FullName, "package");
            const string id = "area-encoding";
            string patch = Patch(id, 1234).Replace($"\"Id\": \"{id}\"", "\"Id\": \"AreaX\"");
            CreateModPackage(package, id, patch);
            string input = Path.Combine(package, "client", "Mods", id, "content.datpatch.json");
            Encoding encoding = utf16 ? Encoding.Unicode : new UTF8Encoding(false);
            File.WriteAllText(input, patch.Replace("AreaX", "Area\U0001F600\uFFFD"), encoding);
            var installer = new WaypointModInstaller();
            var options = new InstallOptions { Dat64Source = Stock(false) };
            var result = installer.Install(package, install, options);
            Assert.True(result.Succeeded, result.ToHumanReadableSummary());
            var rebuilt = installer.RebuildMergedCache(install, Stock(false));
            Assert.True(rebuilt.Built);
            string table = Assert.Single(Directory.GetFiles(rebuilt.MergedCacheDirectory, "*", SearchOption.AllDirectories),
                path => path.EndsWith("WorldAreas.datc64", StringComparison.OrdinalIgnoreCase));
            Assert.True(File.ReadAllBytes(table).AsSpan().IndexOf(Encoding.Unicode.GetBytes("Area\U0001F600\uFFFD")) >= 0);

            byte[] malformed = [.. encoding.GetPreamble(), .. encoding.GetBytes(patch)];
            int offset = malformed.AsSpan().IndexOf(encoding.GetBytes("X"));
            if (utf16) malformed[offset + 1] = 0xD8;
            else malformed[offset] = 0xFF;
            File.WriteAllBytes(input, malformed);
            string[] before = Snapshot(install);
            var rejected = installer.Install(package, install, options);
            Assert.False(rejected.Succeeded);
            Assert.Contains("malformed text encoding", rejected.ToHumanReadableSummary());
            Assert.Equal(before, Snapshot(install));

            string installed = Assert.Single(Directory.GetFiles(install, "content.datpatch.json", SearchOption.AllDirectories));
            File.WriteAllBytes(installed, malformed);
            before = Snapshot(install);
            var error = Assert.Throws<InvalidDataException>(() => installer.RebuildMergedCache(install, Stock(false)));
            Assert.Contains("malformed text encoding", error.Message);
            Assert.Equal(before, Snapshot(install));
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData("""[{"kind":"InsertAfter, MergeBlock","anchor":"base"}]""")]
    [InlineData("""[{"kind":7,"Kind":"Delete","anchor":"base"}]""")]
    [InlineData("""[{"kind":"InsertAfter","kind":"Delete","anchor":"base","content":"new"}]""")]
    [InlineData("""[{"kind":"Delete","anchor":"base","\uD800":1}]""")]
    public void MalformedTextPatchRejectsInstallBeforeReplacingCache(string malformedOperations)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string install = Path.Combine(root.FullName, "install");
            string package = Path.Combine(root.FullName, "package");
            string stockClientDir = Path.Combine(root.FullName, "stock-client");
            const string id = "text-guard";

            Directory.CreateDirectory(Path.Combine(stockClientDir, "Metadata"));
            File.WriteAllText(Path.Combine(stockClientDir, "Metadata", "a.txt"), "base\r\n", new UTF8Encoding(false));

            Directory.CreateDirectory(Path.Combine(package, "client", "Mods", id));
            var manifest = new DualModManifest
            {
                Id = id,
                Name = id,
                Description = "Malformed text patch guard",
                Author = "Test",
                Version = "1.0.0",
                CompatibleClientVersions = ["0.5.2-beta"],
                Kind = "feature",
                NativeClient = new NativeClientManifest
                {
                    SdkVersionRange = ">=1.0.0 <2.0.0",
                    PayloadDir = "client",
                    DatPatches = [$"Mods/{id}/content.datpatch.json"],
                    TextPatches = [$"Mods/{id}/text.textpatch.json"],
                },
            };
            File.WriteAllText(Path.Combine(package, "mod.json"), manifest.ToJson(), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(package, "client", "Mods", id, "content.datpatch.json"), Patch(id, 4321), new UTF8Encoding(false));
            string validText = $$"""{"schemaVersion":1,"modId":"{{id}}","targetPath":"Metadata/a.txt","operations":[{"kind":"InsertAfter","anchor":"base","content":"_ok"}]}""";
            string textPath = Path.Combine(package, "client", "Mods", id, "text.textpatch.json");
            File.WriteAllText(textPath, validText, new UTF8Encoding(false));

            var installer = new WaypointModInstaller();
            var options = new InstallOptions
            {
                Dat64Source = Stock(false),
                StockClientDirectory = stockClientDir,
            };
            var initial = installer.Install(package, install, options);
            Assert.True(initial.Succeeded, initial.ToHumanReadableSummary());

            string[] before = Snapshot(install);
            string malformedText = $$"""{"schemaVersion":1,"modId":"{{id}}","targetPath":"Metadata/a.txt","operations":{{malformedOperations}}}""";
            File.WriteAllText(textPath, malformedText, new UTF8Encoding(false));

            var rejected = installer.Install(package, install, options);
            Assert.False(rejected.Succeeded);
            Assert.Contains("TXT001", rejected.ToHumanReadableSummary());
            Assert.Equal(before, Snapshot(install));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task Upgrade_ValidatesStockIdentityAndRetainedPatchesBeforeReplacingAnyFiles()
    {
        string root = Path.Combine(Path.GetTempPath(), $"lece-waypoint-preflight-{Guid.NewGuid():N}");
        string installRoot = Path.Combine(root, "install");
        string package = Path.Combine(root, "package");
        string retained = Path.Combine(root, "retained");
        const string modId = "area-upgrade";
        const string retainedId = "area-retained";
        try
        {
            CreateModPackage(package, modId, Patch(modId, 1234));
            CreateModPackage(retained, retainedId, Patch(retainedId, 1235));
            var installer = new WaypointModInstaller();
            var valid = new InstallOptions { Dat64Source = Stock(false), EnableOnInstall = false };
            using var firstReading = new ManualResetEventSlim();
            using var letFirstFinish = new ManualResetEventSlim();
            using var secondStarted = new ManualResetEventSlim();
            using var secondReading = new ManualResetEventSlim();
            var first = Task.Run(() => installer.Install(package, installRoot, valid with
            {
                Dat64Source = new ObservedStockSource(Stock(false), () =>
                {
                    firstReading.Set();
                    Assert.True(letFirstFinish.Wait(TimeSpan.FromSeconds(10)));
                }),
            }));
            Task<InstallAuditReport>? second = null;
            try
            {
                Assert.True(firstReading.Wait(TimeSpan.FromSeconds(10)));
                second = Task.Run(() =>
                {
                    secondStarted.Set();
                    return new WaypointModInstaller().Install(retained, Path.Combine(installRoot, "."), valid with
                    {
                        Dat64Source = new ObservedStockSource(Stock(false), secondReading.Set),
                    });
                });
                Assert.True(secondStarted.Wait(TimeSpan.FromSeconds(10)));
                Assert.False(secondReading.Wait(TimeSpan.FromMilliseconds(250)));
            }
            finally
            {
                letFirstFinish.Set();
                await Task.WhenAll(second is null ? [first] : new[] { first, second });
            }
            Assert.True((await first).Succeeded);
            Assert.True((await second!).Succeeded);

            CreateModPackage(package, modId, Patch(modId, 1236));
            string[] installed = Snapshot(installRoot);
            var upgrade = valid with { EnableOnInstall = true };
            Assert.False(installer.Install(package, installRoot, upgrade with { Dat64Source = Stock(true) }).Succeeded);
            Assert.Equal(installed, Snapshot(installRoot));

            string retainedPatch = Directory.GetFiles(installRoot, "content.datpatch.json", SearchOption.AllDirectories)
                .Single(path => path.Contains(retainedId, StringComparison.Ordinal));
            byte[] original = File.ReadAllBytes(retainedPatch);
            File.WriteAllText(retainedPatch, "invalid");
            string[] damaged = Snapshot(installRoot);
            Assert.False(installer.Install(package, installRoot, upgrade).Succeeded);
            Assert.Equal(damaged, Snapshot(installRoot));
            File.WriteAllBytes(retainedPatch, original);

            Assert.True(installer.Install(package, installRoot, upgrade).Succeeded);
            Assert.NotEqual(installed, Snapshot(installRoot));
            string mapPath = Directory.GetFiles(installRoot, "content-row-map.json", SearchOption.AllDirectories).Single();
            var merged = LocalExile.Client.AssetPipeline.Dat64.ContentRowMap.Parse(File.ReadAllText(mapPath));
            Assert.Equal((ushort)1236, merged.Tables["WorldAreas"].Entries[modId].Hash16);
            Assert.Equal((ushort)1235, merged.Tables["WorldAreas"].Entries[retainedId].Hash16);
            Assert.NotNull(merged.AreaRowsDigest);
            using var bridge = new SimulatedNativeBridge();
            using var runtime = new ClientHostRuntime(bridge, new ClientHostOptions
            {
                MergedCacheDirectory = WaypointModInstaller.GetMergedCacheDirectory(installRoot),
            });
            Assert.Equal(merged.AreaRowsDigest, runtime.SendHandshake().AreaRowsDigest);

            if (OperatingSystem.IsWindows())
            {
                string cache = WaypointModInstaller.GetMergedCacheDirectory(installRoot);
                string[] before = Snapshot(cache);
                string ledgerPath = WaypointModInstaller.GetLedgerPath(installRoot);
                using var openLedger = new FileStream(ledgerPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                Exception? failure = Record.Exception(() => installer.RebuildMergedCache(installRoot, Stock(false, id: 66)));
                Assert.True(failure is IOException or UnauthorizedAccessException, failure?.ToString());
                Assert.Equal(before, Snapshot(cache));

                // A failed ledger publication leaves payload, mod state and cache as the ledger describes them.
                CreateModPackage(package, modId, Patch(modId, 1237));
                string[] deployed = Snapshot(installRoot);
                Assert.False(installer.Install(package, installRoot, upgrade with { EnableOnInstall = false }).Succeeded);
                Assert.Equal(deployed, Snapshot(installRoot));
                Assert.False(installer.Uninstall(retainedId, installRoot, upgrade).Succeeded);
                Assert.Equal(deployed, Snapshot(installRoot));
                Assert.Empty(Directory.GetDirectories(installRoot, ".prev-*", SearchOption.AllDirectories));
            }

            // Removing the last area mod clears the cache even though the sprite mod's stock sheet is missing.
            string sprites = Path.Combine(root, "sprites");
            string textures = Path.Combine(sprites, "client", "Art", "Textures", "Mods", "sprite-only");
            Directory.CreateDirectory(textures);
            File.WriteAllBytes(Path.Combine(textures, "atlas.dds"), [1]);
            File.WriteAllBytes(Path.Combine(textures, "atlas.dds.header"), [1]);
            File.WriteAllText(Path.Combine(sprites, "mod.json"), """
                {
                  "id": "sprite-only", "name": "Sprite only", "version": "1.0.0",
                  "compatibleClientVersions": ["0.5.2-beta"], "kind": "feature",
                  "nativeClient": {
                    "sdkVersionRange": ">=1.0.0 <2.0.0", "payloadDir": "client",
                    "spritePatches": [
                      { "name": "Art/2DArt/UIImages/Mods/sprite-only/Gem", "texture": "Art/Textures/Mods/sprite-only/atlas.dds", "x1": 1, "y1": 1, "x2": 64, "y2": 64 }
                    ]
                  }
                }
                """);
            var spriteInstall = installer.Install(sprites, installRoot, valid);
            Assert.True(spriteInstall.Succeeded, spriteInstall.ToHumanReadableSummary());
            Assert.Single(Directory.GetFiles(installRoot, "content-row-map.json", SearchOption.AllDirectories));
            installer.Uninstall(retainedId, installRoot, valid);
            Assert.Single(Directory.GetFiles(installRoot, "content-row-map.json", SearchOption.AllDirectories));
            installer.Uninstall(modId, installRoot, valid);
            Assert.Empty(Directory.GetFiles(installRoot, "content-row-map.json", SearchOption.AllDirectories));

            // A damaged patch in a remaining mod does not block an uninstall: the cache is cleared instead.
            Assert.True(installer.Install(package, installRoot, valid).Succeeded);
            string keptPatch = Directory.GetFiles(installRoot, "content.datpatch.json", SearchOption.AllDirectories).Single();
            string keptPatchText = File.ReadAllText(keptPatch);
            // A patch that does not parse, one that parses but no longer merges, and a stock sprite sheet that is malformed.
            string badStock = Path.Combine(root, "bad-stock");
            Directory.CreateDirectory(Path.Combine(badStock, "art"));
            File.WriteAllBytes(Path.Combine(badStock, "art", "uiimages1.txt"), [1, 2, 3]);
            foreach ((string damagedPatch, InstallOptions uninstall, string cause) in new[]
            {
                ("invalid", valid, "Cannot read DAT patch"),
                ("", valid, "Cannot read DAT patch"),
                (keptPatchText.Replace("WorldAreas", "Stats"), valid, "closed table 'Stats'"),
                (keptPatchText, valid with { StockClientDirectory = badStock }, "Expected opening quote for sprite name"),
            })
            {
                Assert.True(installer.Install(retained, installRoot, valid).Succeeded);
                Assert.Single(Directory.GetFiles(installRoot, "content-row-map.json", SearchOption.AllDirectories));
                File.WriteAllText(keptPatch, damagedPatch);
                UninstallResult blocked = installer.Uninstall(retainedId, installRoot, uninstall);
                Assert.True(blocked.Succeeded && blocked.RemovedClientDir, blocked.Message);
                Assert.Contains(cause, blocked.Message);
                Assert.Empty(Directory.GetFiles(installRoot, "content-row-map.json", SearchOption.AllDirectories));
                Assert.Null(WaypointModInstaller.ReadLedger(installRoot).MergedCacheDigest);
                File.WriteAllText(keptPatch, keptPatchText);
            }

            // A patch that is only locked is not damaged: the uninstall fails and changes nothing.
            Assert.True(installer.Install(retained, installRoot, valid).Succeeded);
            using (new FileStream(keptPatch, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.False(installer.Uninstall(retainedId, installRoot, valid).Succeeded);
            }
            Assert.Single(Directory.GetFiles(installRoot, "content-row-map.json", SearchOption.AllDirectories));
            File.Delete(keptPatch);
            Directory.CreateDirectory(keptPatch);
            Assert.False(installer.Uninstall(retainedId, installRoot, valid).Succeeded);
            Directory.Delete(keptPatch);
            Assert.True(installer.Uninstall(retainedId, installRoot, valid).RemovedClientDir);
            Assert.Null(WaypointModInstaller.ReadLedger(installRoot).MergedCacheDigest);
            Assert.True(installer.Uninstall(modId, installRoot, valid).RemovedClientDir);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Uninstall_DoesNotBypassLockedLowercasePatchViaHybridCaseSibling()
    {
        string root = Path.Combine(Path.GetTempPath(), $"lece-hybrid-case-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            string installRoot = Path.Combine(root, "game");
            string stockClientDir = Path.Combine(root, "stock-client");
            Directory.CreateDirectory(Path.Combine(stockClientDir, "metadata"));
            File.WriteAllText(Path.Combine(stockClientDir, "metadata", "hybridkeep.txt"), "base", new UTF8Encoding(false));

            string modId = "hybrid-keep";
            string removedId = "hybrid-remove";
            string keptPkg = Path.Combine(root, "pkg-keep");
            string removedPkg = Path.Combine(root, "pkg-remove");
            string keptDat = Patch(modId, 1241);
            string keptText = """{"schemaVersion":1,"modId":"hybrid-keep","targetPath":"metadata/hybridkeep.txt","operations":[{"kind":"InsertAfter","anchor":"base","content":"\nkeep-line"}]}""";
            string removedDat = Patch(removedId, 1242);

            Directory.CreateDirectory(Path.Combine(keptPkg, "client", "Mods", modId));
            var keptManifest = new DualModManifest
            {
                Id = modId,
                Name = modId,
                Description = "Hybrid case test",
                Author = "Test",
                Version = "1.0.0",
                CompatibleClientVersions = ["0.5.2-beta"],
                Kind = "feature",
                NativeClient = new NativeClientManifest
                {
                    SdkVersionRange = ">=1.0.0 <2.0.0",
                    PayloadDir = "client",
                    DatPatches = [$"Mods/{modId}/Content.datpatch.json"],
                    TextPatches = [$"Mods/{modId}/Text.textpatch.json"],
                },
            };
            File.WriteAllText(Path.Combine(keptPkg, "mod.json"), keptManifest.ToJson(), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(keptPkg, "client", "Mods", modId, "Content.datpatch.json"), keptDat, new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(keptPkg, "client", "Mods", modId, "Text.textpatch.json"), keptText, new UTF8Encoding(false));
            CreateModPackage(removedPkg, removedId, removedDat);

            var options = new InstallOptions
            {
                Dat64Source = Stock(false),
                StockClientDirectory = stockClientDir,
                EnableOnInstall = false,
            };
            var installer = new WaypointModInstaller();
            var keepInstall = installer.Install(keptPkg, installRoot, options);
            Assert.True(keepInstall.Succeeded, keepInstall.ToHumanReadableSummary());
            var remInstall = installer.Install(removedPkg, installRoot, options);
            Assert.True(remInstall.Succeeded, remInstall.ToHumanReadableSummary());

            string clientModsRoot = WaypointModInstaller.GetClientModsRoot(installRoot);
            string filesDir = Path.Combine(clientModsRoot, modId, "files");
            string lowerDat = Path.Combine(filesDir, "mods", modId, "content.datpatch.json");
            string lowerText = Path.Combine(filesDir, "mods", modId, "text.textpatch.json");
            Assert.True(File.Exists(lowerDat));
            Assert.True(File.Exists(lowerText));

            // On case-sensitive filesystems, place undeclared hybrid siblings (Mods/.../content.datpatch.json
            // and Mods/.../text.textpatch.json). Whole-path resolution must ignore them and still hit the
            // locked lowercase files.
            string hybridDir = Path.Combine(filesDir, "Mods", modId);
            bool caseSensitive = !Directory.Exists(hybridDir);
            if (caseSensitive)
            {
                Directory.CreateDirectory(hybridDir);
                File.WriteAllText(Path.Combine(hybridDir, "content.datpatch.json"), keptDat, new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(hybridDir, "text.textpatch.json"), keptText, new UTF8Encoding(false));
            }

            string ledgerPath = WaypointModInstaller.GetLedgerPath(installRoot);
            string ledgerBefore = File.ReadAllText(ledgerPath);
            string rowMapPath = Assert.Single(Directory.GetFiles(installRoot, "content-row-map.json", SearchOption.AllDirectories));
            string rowMapBefore = File.ReadAllText(rowMapPath);
            string removedClientDir = Path.Combine(clientModsRoot, removedId);

            // Lock lowercase DAT patch: uninstall must fail and preserve ledger, cache, and removed mod dir.
            using (new FileStream(lowerDat, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.False(installer.Uninstall(removedId, installRoot, options).Succeeded);
            }
            Assert.Equal(ledgerBefore, File.ReadAllText(ledgerPath));
            Assert.Equal(rowMapBefore, File.ReadAllText(rowMapPath));
            Assert.True(Directory.Exists(removedClientDir));

            // Lock lowercase text patch: uninstall must likewise fail and preserve everything.
            using (new FileStream(lowerText, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.False(installer.Uninstall(removedId, installRoot, options).Succeeded);
            }
            Assert.Equal(ledgerBefore, File.ReadAllText(ledgerPath));
            Assert.Equal(rowMapBefore, File.ReadAllText(rowMapPath));
            Assert.True(Directory.Exists(removedClientDir));

            // After unlocking both, retry succeeds cleanly.
            Assert.True(installer.Uninstall(removedId, installRoot, options).RemovedClientDir);
            Assert.False(Directory.Exists(removedClientDir));

            // On case-sensitive Unix, when the exact directory permits traversal (0100) but denies listing,
            // enumeration is inconclusive and must fall back to reading the exact path directly rather than
            // silently selecting the lowercase sibling.
            if (!OperatingSystem.IsWindows() && caseSensitive)
            {
                Assert.True(installer.Install(removedPkg, installRoot, options).Succeeded);
                string exactDat = Path.Combine(hybridDir, "Content.datpatch.json");
                string exactText = Path.Combine(hybridDir, "Text.textpatch.json");
                File.WriteAllText(exactDat, keptDat, new UTF8Encoding(false));
                File.WriteAllText(exactText, keptText, new UTF8Encoding(false));

                string permLedgerBefore = File.ReadAllText(ledgerPath);
                string permRowMapPath = Assert.Single(Directory.GetFiles(installRoot, "content-row-map.json", SearchOption.AllDirectories));
                string permRowMapBefore = File.ReadAllText(permRowMapPath);

                try
                {
                    File.SetUnixFileMode(hybridDir, UnixFileMode.UserExecute);
                    using (new FileStream(exactDat, FileMode.Open, FileAccess.Read, FileShare.None))
                    {
                        Assert.False(installer.Uninstall(removedId, installRoot, options).Succeeded);
                    }
                    Assert.Equal(permLedgerBefore, File.ReadAllText(ledgerPath));
                    Assert.Equal(permRowMapBefore, File.ReadAllText(permRowMapPath));
                    Assert.True(Directory.Exists(removedClientDir));

                    using (new FileStream(exactText, FileMode.Open, FileAccess.Read, FileShare.None))
                    {
                        Assert.False(installer.Uninstall(removedId, installRoot, options).Succeeded);
                    }
                    Assert.Equal(permLedgerBefore, File.ReadAllText(ledgerPath));
                    Assert.Equal(permRowMapBefore, File.ReadAllText(permRowMapPath));
                    Assert.True(Directory.Exists(removedClientDir));

                    Assert.True(installer.Uninstall(removedId, installRoot, options).RemovedClientDir);
                    Assert.False(Directory.Exists(removedClientDir));
                }
                finally
                {
                    File.SetUnixFileMode(hybridDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class ObservedStockSource(IDat64Source stock, Action onRead) : IDat64Source
    {
        public bool TryReadTable(string tableName, out byte[] bytes)
        {
            onRead();
            return stock.TryReadTable(tableName, out bytes);
        }
    }

    private static void CreateModPackage(string dir, string modId, string datPatchJson)
    {
        Directory.CreateDirectory(Path.Combine(dir, "client", "Mods", modId));
        var manifest = new DualModManifest
        {
            Id = modId,
            Name = modId,
            Description = $"Test mod {modId}",
            Author = "Test",
            Version = "1.0.0",
            CompatibleClientVersions = ["0.5.2-beta"],
            Kind = "feature",
            NativeClient = new NativeClientManifest
            {
                SdkVersionRange = ">=1.0.0 <2.0.0",
                PayloadDir = "client",
                DatPatches = [$"Mods/{modId}/content.datpatch.json"],
            },
        };

        File.WriteAllText(Path.Combine(dir, "mod.json"), manifest.ToJson(), new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(dir, "client", "Mods", modId, "content.datpatch.json"), datPatchJson, new UTF8Encoding(false));
    }

    private static InMemoryDat64Source BuildSyntheticStockSource()
    {
        Dat64SchemaRegistry schema = Dat64SchemaRegistry.LoadDefault329();

        // ItemVisualIdentity (1 stock row)
        Dat64TableSchema iviSchema = schema.GetRequiredTable("ItemVisualIdentity");
        var iviVar = new MemoryStream();
        iviVar.Write([0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB]);
        byte[] iviRow = new byte[iviSchema.RowStride];
        ulong iviIdOff = AppendUtf16String(iviVar, "CurrencyRemoveMod");
        BinaryPrimitives.WriteUInt64LittleEndian(iviRow.AsSpan(iviSchema.PrimaryIdColumn!.Offset, 8), iviIdOff);
        BinaryPrimitives.WriteUInt16LittleEndian(iviRow.AsSpan(iviSchema.Hash16Column!.Offset, 2), 0x1111);
        byte[] iviBytes = BuildDatBytes(1, iviRow, iviVar.ToArray());

        // BaseItemTypes (1 stock row)
        Dat64TableSchema bitSchema = schema.GetRequiredTable("BaseItemTypes");
        var bitVar = new MemoryStream();
        bitVar.Write([0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB]);
        byte[] bitRow = new byte[bitSchema.RowStride];
        ulong bitIdOff = AppendUtf16String(bitVar, "Metadata/Items/Currency/CurrencyRemoveMod");
        BinaryPrimitives.WriteUInt64LittleEndian(bitRow.AsSpan(bitSchema.PrimaryIdColumn!.Offset, 8), bitIdOff);
        BinaryPrimitives.WriteUInt32LittleEndian(
            bitRow.AsSpan(bitSchema.Hash32Column!.Offset, 4),
            PoeHashing.Hash32("Metadata/Items/Currency/CurrencyRemoveMod"));
        byte[] bitBytes = BuildDatBytes(1, bitRow, bitVar.ToArray());

        // CurrencyItems (1 stock row)
        Dat64TableSchema curSchema = schema.GetRequiredTable("CurrencyItems");
        var curVar = new MemoryStream();
        curVar.Write([0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB]);
        byte[] curRow = new byte[curSchema.RowStride];
        curSchema.TryResolveColumn("BaseItemTypesKey", out Dat64ColumnSchema? curBitCol);
        BinaryPrimitives.WriteUInt64LittleEndian(curRow.AsSpan(curBitCol!.Offset, 8), 0ul);
        BinaryPrimitives.WriteUInt64LittleEndian(curRow.AsSpan(curBitCol.Offset + 8, 8), 0ul);
        byte[] curBytes = BuildDatBytes(1, curRow, curVar.ToArray());

        // Stats (105 stock rows so dead slot 99 exists)
        Dat64TableSchema statsSchema = schema.GetRequiredTable("Stats");
        var statsVar = new MemoryStream();
        statsVar.Write([0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB]);
        const int stockStatsRows = 105;
        byte[] statsFixed = new byte[stockStatsRows * statsSchema.RowStride];
        for (int r = 0; r < stockStatsRows; r++)
        {
            string id = r == 99 ? "old_do_not_use_99" : $"stock_stat_{r}";
            ulong idOff = AppendUtf16String(statsVar, id);
            BinaryPrimitives.WriteUInt64LittleEndian(statsFixed.AsSpan(r * statsSchema.RowStride + statsSchema.PrimaryIdColumn!.Offset, 8), idOff);
        }
        byte[] statsBytes = BuildDatBytes(stockStatsRows, statsFixed, statsVar.ToArray());

        return new InMemoryDat64Source(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["ItemVisualIdentity"] = iviBytes,
            ["BaseItemTypes"] = bitBytes,
            ["CurrencyItems"] = curBytes,
            ["Stats"] = statsBytes,
        });
    }

    private static ulong AppendUtf16String(MemoryStream varStream, string text)
    {
        ulong offset = (ulong)varStream.Length;
        byte[] bytes = Encoding.Unicode.GetBytes(text);
        varStream.Write(bytes);
        varStream.Write([0x00, 0x00, 0x00, 0x00]);
        return offset;
    }

    private static byte[] BuildDatBytes(int rowCount, byte[] fixedSection, byte[] varSection)
    {
        byte[] output = new byte[4 + fixedSection.Length + varSection.Length];
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(0, 4), rowCount);
        Buffer.BlockCopy(fixedSection, 0, output, 4, fixedSection.Length);
        Buffer.BlockCopy(varSection, 0, output, 4 + fixedSection.Length, varSection.Length);
        return output;
    }

    private sealed class NullSink : IGatewayPacketSink
    {
        public Task SendPacketAsync(string connectionId, ushort opcode, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task SendChatReplyAsync(string connectionId, string text, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
