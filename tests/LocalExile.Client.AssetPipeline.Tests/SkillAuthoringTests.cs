using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Skills;
using LocalExile.Client.AssetPipeline.Text;
using Xunit;

namespace LocalExile.Client.AssetPipeline.Tests;

public sealed class SkillAuthoringTests
{
    private static Dat64SchemaRegistry Registry => Dat64SchemaRegistry.LoadDefault329();
    private static int Offset(string table, string col)
    {
        Assert.True(Registry.GetRequiredTable(table).TryResolveColumn(col, out var column));
        return column!.Offset;
    }

    private static readonly (string Table, int Stride)[] Layouts =
    [
        ("SkillGems", 135), ("GemEffects", 132), ("GrantedEffects", 235),
        ("GrantedEffectsPerLevel", 120), ("GrantedEffectStatSets", 68), ("GrantedEffectStatSetsPerLevel", 184),
        ("GrantedEffectQualityStats", 80), ("ActiveSkills", 257), ("ActiveSkillRequirements", 73),
        ("ActiveSkillRequirementIcons", 16), ("SkillGemInfo", 64), ("ItemExperienceTypes", 8),
        ("ItemExperiencePerLevel", 24), ("SkillArtVariations", 216), ("ProjectilesArtVariations", 48),
        ("MiscAnimatedArtVariations", 48), ("MiscEffectPacks", 54), ("MiscEffectPacksArtVariations", 28),
        ("MiscBeamsArtVariations", 48), ("MiscObjectsArtVariations", 48), ("MonsterVarietiesArtVariations", 28),
        ("BuffVisualsArtVariations", 28), ("BuffTemplates", 138), ("BuffVisualOrbs", 72),
        ("BuffVisualOrbArt", 161), ("BuffVisualOrbTypes", 86), ("BuffVisualSetEntries", 32),
        ("SkillTrapVariations", 28), ("SkillTotemVariations", 24), ("SkillMineVariations", 24),
        ("SkillMorphDisplay", 90), ("SkillSurgeEffects", 95), ("SkillWeaponEffects", 33),
        ("GeometryAttack", 305), ("GeometryProjectiles", 100), ("GeometryChannel", 130),
        ("GeometryTrigger", 231), ("MicrotransactionPortalVariations", 98), ("ClientStrings2", 52),
        ("IndexableSkillGems", 60), ("IndexableSupportGems", 28), ("ActionTypes", 12),
        ("ActiveSkillType", 24), ("GemTags", 80), ("CostTypes", 36),
    ];

    [Fact]
    public void AllLayoutsRoundTripSyntheticTables()
    {
        foreach (var (table, stride) in Layouts)
        {
            var schema = Registry.GetRequiredTable(table);
            Assert.Equal(stride, schema.RowStride);
            Assert.Equal(table is not ("ActiveSkillType" or "CostTypes" or "GemTags"), Dat64SchemaRegistry.CanAppend(schema));
            VerifyBytes(Blank(table), stride);
        }
    }

    [StockClientFact]
    public void AllLayoutsAndStockRoundTrips()
    {
        using var source = new DirectoryDat64Source(StockClientFactAttribute.ClientDir!);
        foreach (var (table, stride) in Layouts)
        {
            Assert.True(source.TryReadTable(table, out var bytes), table);
            var data = VerifyBytes(bytes, stride);
            if (table != "SkillArtVariations") continue;
            int total = 0;
            for (int i = 0; i < data.RowCount; i++)
            {
                var names = data.ReadStringArray(i, Offset(table, "Variants"));
                var hashes = data.ReadInt32Array(i, Offset(table, "__col7"));
                Assert.Equal(names.Select(n => (int)PoeHashing.Hash16ActionFold(n)), hashes);
                total += names.Length;
            }
            Assert.Equal(1352, total);
        }
    }

    private static Dat64Table VerifyBytes(byte[] bytes, int stride)
    {
        var data = Dat64Table.Parse(bytes);
        Assert.Equal(stride, data.RowStride);
        Assert.True(bytes.AsSpan().SequenceEqual(new Dat64TablePatcher(data).BuildAndVerify().Serialize()));
        return data;
    }

    private static byte[] Blank(string name, int count = 1)
    {
        var schema = Registry.GetRequiredTable(name);
        byte[] fixedRows = new byte[schema.RowStride * count];
        byte[] variable = new byte[12];
        BinaryPrimitives.WriteUInt64LittleEndian(variable, Dat64Table.Sentinel);
        if (schema.CompositeUniqueColumns.Count != 0 && count > 1)
        {
            int offset = Offset(name, schema.CompositeUniqueColumns[1]);
            for (int i = 0; i < count; i++) BinaryPrimitives.WriteInt32LittleEndian(fixedRows.AsSpan(i * schema.RowStride + offset), i);
        }
        return new Dat64Table(count, schema.RowStride, fixedRows, variable).Serialize();
    }

    private static byte[] Named(string name, params string[] ids)
    {
        var patcher = new Dat64TablePatcher(Dat64Table.Parse(Blank(name, ids.Length)));
        for (int i = 0; i < ids.Length; i++)
        {
            var row = patcher.CreateBlankRow(Registry.GetRequiredTable(name));
            patcher.SetStringFresh(row, Offset(name, "Id"), ids[i]);
            patcher.UpdateRow(i, row);
        }
        return patcher.BuildAndVerify().Serialize();
    }

    private static InMemoryDat64Source Source(DatPatchDocument patch, bool wide = false)
    {
        var data = SkillPatchExpander.Expand(patch).Tables.Keys.ToDictionary(t => t, t => Blank(t));
        data["BaseItemTypes"] = Named("BaseItemTypes", "Metadata/Items/Gems/SkillGemFireball", "Metadata/Items/Gems/SupportGemAddedFireDamage");
        data["ActionTypes"] = Named("ActionTypes", "Fireball");
        data["CostTypes"] = Named("CostTypes", "Mana");
        data["ActiveSkillType"] = Named("ActiveSkillType", "Spell");
        data["GemTags"] = Named("GemTags", "Fire");
        data["Stats"] = Named("Stats", "maximum_life_+%", "damage_+%");
        if (wide)
        {
            data["GrantedEffectsPerLevel"] = Blank("GrantedEffectsPerLevel", 80600);
            data["GrantedEffectStatSetsPerLevel"] = Blank("GrantedEffectStatSetsPerLevel", 79927);
        }
        return new(data);
    }

    private static DatPatchDocument NewGem()
    {
        var projectile = new CustomProjectileBuilder("Metadata/Projectiles/TestBolt").WithSpeed(1100).Build();
        var active = new ActiveSkillBuilder("test_bolt", "Test Bolt", "Fireball").WithDescription("A bolt.")
            .WithProjectile(projectile).Build();
        var levels = new SkillLevelCurveBuilder().Through(20, i => new(i)
        {
            PlayerLevelReq = i * 2, Costs = new Dictionary<string, int> { ["Mana"] = i },
            Cooldown = 500, CostMultiplier = 120,
            FloatStats = new Dictionary<string, SkillFloatStat> { ["0"] = new(i / 2f, i) },
            AdditionalStats = new Dictionary<string, int> { ["1"] = i + 4 },
        }).Build();
        var gem = new SkillGemBuilder("TestBolt", "Test Bolt").WithActiveSkill(active).WithLevels(levels)
            .WithVisual(1).WithQualityStat("0", 50).WithConstantStat("1", 5).Build();
        return DatPatchDocument.Parse(new DatPatchDocument { ModId = "new-gem", SkillGems = [gem] }.ToJson());
    }

    [Fact]
    public void NewGemReservesWideRowsAndLinksEveryTable()
    {
        var patch = NewGem();
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var result = DatPatchMerger.Merge(Source(patch, true), [patch], outputDirectory: dir);
            var map = ContentRowMap.Parse(File.ReadAllText(Path.Combine(dir, "content-row-map.json")));
            Assert.NotNull(map.GameplayDigest);
            Assert.NotNull(map.CosmeticDigest);
            Assert.Equal(PoeHashing.Hash32Content("TestBolt"), map.Tables["GrantedEffects"].Entries["TestBolt"].Hash32);
            Assert.Equal(PoeHashing.Hash32Seed0("Metadata/Items/Gems/SkillGemTestBolt"), map.Tables["BaseItemTypes"].Entries["TestBolt"].Hash32);
            Dat64Table Read(string name) => Dat64Table.Parse(result.MergedTables[name]);
            ulong? Link(string table, string column) => Read(table).ReadForeignRow(1, Offset(table, column));
            Assert.Equal(2UL, Link("SkillGems", "BaseItemTypesKey"));
            Assert.Equal(1UL, Assert.Single(Read("SkillGems").ReadForeignRowArray(1, Offset("SkillGems", "GemVariants"))));
            Assert.Equal(1UL, Link("GemEffects", "GrantedEffect"));
            Assert.Equal(1UL, Link("GrantedEffects", "ActiveSkill"));
            Assert.Equal(1UL, Link("GrantedEffects", "StatSet1"));
            Assert.Equal(0UL, Link("ActiveSkills", "ActionType"));
            Assert.Equal(1UL, Link("GrantedEffectQualityStats", "GrantedEffectsKey"));
            Assert.Equal(5, Assert.Single(Read("GrantedEffectStatSets").ReadInt32Array(1, Offset("GrantedEffectStatSets", "ConstantStatsValues"))));
            const string gepl = "GrantedEffectsPerLevel", gess = "GrantedEffectStatSetsPerLevel";
            var costs = Read(gepl);
            var stats = Read(gess);
            for (int i = 1; i <= 20; i++)
            {
                string key = $"TestBolt.{i}";
                Assert.Equal(80599 + i, map.Tables[gepl].Entries[key].RowIndex);
                Assert.Equal(79926 + i, map.Tables[gess].Entries[key].RowIndex);
                Assert.Equal(i, Assert.Single(costs.ReadInt32Array(80599 + i, Offset(gepl, "CostAmounts"))));
                Assert.Equal(i + 4, Assert.Single(stats.ReadInt32Array(79926 + i, Offset(gess, "AdditionalStatsValues"))));
                Assert.Equal(i / 2f, Assert.Single(stats.ReadSingleArray(79926 + i, Offset(gess, "FloatStatsValues"))));
            }
            const string art = "SkillArtVariations", projectiles = "ProjectilesArtVariations";
            Assert.Equal((int)PoeHashing.Hash16ActionFold("Default"), Assert.Single(Read(art).ReadInt32Array(1, Offset(art, "__col7"))));
            Assert.Equal(1UL, Assert.Single(Read(art).ReadForeignRowArray(1, Offset(art, "ProjectileArt"))));
            Assert.Equal(1UL, Assert.Single(Read(projectiles).ReadForeignRowArray(1, Offset(projectiles, "Projectiles"))));
            Assert.Equal(CustomProjectileSpec.StockTemplate, Read("Projectiles").ReadString(1, Offset("Projectiles", "InheritsFrom")));
        }
        finally { Directory.Delete(dir, true); }
    }

    [StockClientFact]
    public void RealStockNewGemAndStockArrows()
    {
        using var stock = new DirectoryDat64Source(StockClientFactAttribute.ClientDir!);
        var patch = NewGem() with
        {
            CustomProjectiles = [
                new CustomProjectileBuilder("BurnTest").WithVariant("burning_arrow", 2, "Test").Build(),
                new CustomProjectileBuilder("IceTest").WithVariant("ice_shot", 5, "Test").Build(),
                new CustomProjectileBuilder("AcidTest").WithVariant("caustic_arrow", 6, "Test").Build(),
            ],
            StatFilterOverrides = [
                new SkillStatFilterSpec("test_bolt")
                {
                    Filters = ["$spell_damage"],
                    Descriptions = [new MultiStatDescriptionSpec
                    {
                        Identifier = "test_bolt_damage",
                        Stats = ["damage_+%"],
                        Description = new DeadStatDescriptionSpec { Template = "{0}% increased Test Damage" },
                    }],
                },
            ],
        };
        var result = DatPatchMerger.Merge(stock, [patch], options: new() { SynchronizeLocalizedSiblings = false });
        Assert.Equal(80620, result.RowMap.Tables["GrantedEffectsPerLevel"].MergedRowCount);
        Assert.Equal(79947, result.RowMap.Tables["GrantedEffectStatSetsPerLevel"].MergedRowCount);
        Assert.Equal(331, result.RowMap.Tables["ProjectilesArtVariations"].MergedRowCount);
        var art = Dat64Table.Parse(result.MergedTables["SkillArtVariations"]);
        Assert.Equal("Test", art.ReadStringArray(180, Offset("SkillArtVariations", "Variants"))[6]);
        Assert.Equal(2, art.ReadForeignRowArray(60, Offset("SkillArtVariations", "ProjectileArt")).Length);
        Assert.Equal((int)PoeHashing.Hash16ActionFold("Test"), art.ReadInt32Array(60, Offset("SkillArtVariations", "__col7"))[^1]);
        string mergedFilter = Encoding.Unicode.GetString(result.GeneratedOverlays[StatDescriptionsMerger.FilterPath]);
        Assert.Contains("test_bolt \"Metadata/StatDescriptions/new-gem_test_bolt_stat_descriptions.txt\"", mergedFilter);
        Assert.Contains("fireball \"Metadata/StatDescriptions/skill_stat_descriptions.txt\"", mergedFilter);
    }

    [Fact]
    public void SupportGemAndBuffUseIndependentLinks()
    {
        var gem = new SupportGemBuilder("Blue", "Blue Support").WithText("Supports spells.").WithLetter("B")
            .WithTypes("Spell").WithTags("Fire").Build();
        var buff = new CustomBuffBuilder("chilled_test", "Chilled").WithStats("damage_+%").WithStacking(1, 3)
            .WithWireFlags(true, true).Build() with { ArtVariant = 2, Id2 = "Chill" };
        var patch = new DatPatchDocument { ModId = "support", SupportGems = [gem], CustomBuffs = [buff] };
        var result = DatPatchMerger.Merge(Source(patch), [DatPatchDocument.Parse(patch.ToJson())]);
        Assert.DoesNotContain("ActiveSkills", result.MergedTables.Keys);
        var effect = Dat64Table.Parse(result.MergedTables["GrantedEffects"]);
        Assert.True(effect.ReadBool(1, Offset("GrantedEffects", "IsSupport")));
        Assert.Null(effect.ReadForeignRow(1, Offset("GrantedEffects", "ActiveSkill")));
        Assert.Equal("B", effect.ReadString(1, Offset("GrantedEffects", "SupportGemLetter")));
        const string table = "BuffDefinitions";
        var definition = Dat64Table.Parse(result.MergedTables[table]);
        Assert.True(definition.ReadBool(1, Offset(table, "__col44")));
        Assert.True(definition.ReadBool(1, Offset(table, "IsRecovery")));
        Assert.Equal(1, definition.ReadInt32(1, Offset(table, "__col7")));
        Assert.Equal(1UL, definition.ReadForeignRow(1, Offset(table, "BuffVisualsKey")));
        Assert.Equal(1UL, Assert.Single(definition.ReadForeignRowArray(1, Offset(table, "GrantedStats"))));
        Assert.Equal("Chill", definition.ReadString(1, Offset(table, "Id2")));
        Assert.Contains("BuffVisualsArtVariations", result.MergedTables.Keys);
    }

    [Theory]
    [InlineData("SkillTotemVariations", "SkillTotemsKey", 14)]
    [InlineData("SkillTotemVariations", "SkillTotemsKey", 22)]
    [InlineData("SkillMineVariations", "SkillMinesKey", 0)]
    [InlineData("SkillMineVariations", "SkillMinesKey", 8)]
    [InlineData("ActiveSkills", "ActionType", 1)]
    public void GuardsApplyToRawRows(string table, string field, int value)
    {
        var patch = DatPatchDocument.Parse(JsonSerializer.Serialize(new
        {
            modId = "guard", tables = new Dictionary<string, object>
            {
                [table] = new { append = new[] { new { key = "bad", fields = new Dictionary<string, int> { [field] = value } } } },
            },
        }));
        Assert.Contains(field, Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(Source(patch), [patch])).Message);
    }

    [Theory]
    [InlineData("""{"Id":"Pr3Arrow","@8":1}""", "HASH16")]
    [InlineData("""{"Id":"Pr3Arrow","offset:8":1}""", "HASH16")]
    [InlineData("""{"Id":"Pr3Arrow","Unknown":1}""", "Unknown column")]
    [InlineData("""{"Id":"Pr3Arrow","@10":1}""", "boolean")]
    [InlineData("""{"Id":12}""", "requires a string")]
    [InlineData("{}", "Id must be explicit")]
    public void InvalidActionRowsFailOfflineAndAtMerge(string fields, string message)
    {
        var patch = DatPatchDocument.Parse("""
            {"modId":"demo","actionAliases":[{"newActionId":"Pr3Arrow","baseActionId":"Fireball"}],
             "tables":{"ActionTypes":{"append":[{"key":"arrow","fields":FIELDS}]}}}
            """.Replace("FIELDS", fields, StringComparison.Ordinal));
        Assert.Contains(SkillPatchValidator.Validate(patch, Registry), e => e.Contains(message, StringComparison.Ordinal));
        Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(Source(patch), [patch]));
    }

    [Fact]
    public void ActionAliasUsesExactHashAndResolvesReservedRow()
    {
        var patch = DatPatchDocument.Parse("""
            {"modId":"arrows","actionAliases":[{"newActionId":"Pr3Arrow","baseActionId":"Fireball","mode":"Ranged1"}],
             "tables":{"ActionTypes":{"append":[{"key":"arrow","fields":{"Id":"Pr3Arrow"}}]},
              "ActiveSkills":{"append":[{"key":"skill","fields":{"Id":"new_arrow","ActionType":"$ref:ActionTypes:arrow"}}]}}}
            """);
        var result = DatPatchMerger.Merge(Source(patch), [patch]);
        Assert.Equal(42851, Dat64Table.Parse(result.MergedTables["ActionTypes"]).ReadUInt16(1, 8));
        Assert.Equal(1ul, Dat64Table.Parse(result.MergedTables["ActiveSkills"]).ReadForeignRow(1, Offset("ActiveSkills", "ActionType")));
        Assert.Equal((ushort)42851, result.RowMap.Tables["ActionTypes"].Entries["arrow"].Hash16);
        foreach (var bad in new[]
        {
            patch with { ActionAliases = [] },
            patch with { ActionAliases = [new("Pr3Arrow", "InvalidBase")] },
            patch with { ActionAliases = [new("Fireball", "Pr3Arrow")] },
            patch with { ActionAliases = [new("Alias535", "Fireball"), new("Alias540", "Fireball")] },
        })
            Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(Source(bad), [bad]));
    }

    [Fact]
    public void LookupOnlyGuardsAndExplicitHashes()
    {
        var patch = DatPatchDocument.Parse("""
            {"modId":"bad","tables":{"ActionTypes":{"append":[{"key":"new","fields":{"Id":"New"}}]}}}
            """);
        Assert.Contains("native action registration", Assert.Throws<InvalidOperationException>(() =>
            DatPatchMerger.Merge(Source(patch), [patch])).Message);
        patch = DatPatchDocument.Parse("""
            {"modId":"bad","tables":{"GrantedEffects":{"append":[{"key":"new","fields":{"Id":"New","HASH32":123}}]}}}
            """);
        Assert.Contains("C58F1A7B", Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(Source(patch), [patch])).Message);
        patch = DatPatchDocument.Parse("""
            {"modId":"art","tables":{"SkillArtVariations":{"append":[{"key":"new","fields":{"Id":"New","Variants":["A"],"__col7":[42]}}]}}}
            """);
        Assert.Contains("Hash16ActionFold", Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(Source(patch), [patch])).Message);
        patch = DatPatchDocument.Parse("""
            {"modId":"art","tables":{"SkillArtVariations":{"append":[{"key":"new","fields":{"Id":"New","Variants":["A"]}}]}}}
            """);
        var result = DatPatchMerger.Merge(Source(patch), [patch]);
        Assert.Null(result.RowMap.GameplayDigest);
        Assert.NotNull(result.RowMap.CosmeticDigest);
        Assert.Equal((int)PoeHashing.Hash16ActionFold("A"), Assert.Single(Dat64Table.Parse(result.MergedTables["SkillArtVariations"]).ReadInt32Array(1, Offset("SkillArtVariations", "__col7"))));
        // Raw blank ActiveSkills append omitting ActionType must be rejected by validator.
        var badSkill = DatPatchDocument.Parse("""{"modId":"bad","tables":{"ActiveSkills":{"append":[{"key":"s","fields":{"Id":"S"}}]}}}""");
        Assert.Contains(SkillPatchValidator.Validate(badSkill, Registry), e => e.Contains("ActionType", StringComparison.Ordinal));
        // Raw blank BuffDefinitions append omitting MergeMode/__col7 and BuffLimit must be rejected by validator.
        var badBuff = DatPatchDocument.Parse("""
            {"modId":"bad","tables":{"BuffDefinitions":{"append":[{"key":"b","fields":{"IsRecovery":false,"__col44":false,"Id2":"","GrantedStats":[],"BuffVisualsKey":0}}]}}}
            """);
        var buffErrors = SkillPatchValidator.Validate(badBuff, Registry);
        Assert.Contains(buffErrors, e => e.Contains("__col7", StringComparison.Ordinal));
        Assert.Contains(buffErrors, e => e.Contains("BuffLimit", StringComparison.Ordinal));
        // Free-text Description ending in '.ao' must NOT trigger false-positive asset path rejection.
        var okText = DatPatchDocument.Parse("""
            {"modId":"ok","tables":{"ActiveSkills":{"modify":[{"rowIndex":0,"fields":{"Description":"Deals damage ending in .ao"}}]}}}
            """);
        Assert.Empty(SkillPatchValidator.Validate(okText, Registry));
    }

    [Fact]
    public void StandaloneActiveSkillAndArrowVariantKeepOneProjectilePerSlot()
    {
        var skill = new ActiveSkillBuilder("bolt", "Bolt", 0).WithCastTime(300)
            .WithProjectile(new CustomProjectileSpec("first"))
            .WithProjectile(new CustomProjectileSpec("second") { Variant = 1 }).Build() with { Variants = ["Default", "Frost"] };
        var patch = new DatPatchDocument { ModId = "arrows", ActiveSkills = [skill] };
        var result = DatPatchMerger.Merge(Source(patch), [patch]);
        Assert.DoesNotContain("BaseItemTypes", result.MergedTables.Keys);
        Assert.Equal(2, result.RowMap.Tables["ProjectilesArtVariations"].Entries.Count);
        Assert.Single(Dat64Table.Parse(result.MergedTables["SkillArtVariations"]).ReadForeignRowArray(1, Offset("SkillArtVariations", "ProjectileArt")));
        var collision = patch with { CustomProjectiles = [new CustomProjectileSpec("third") { ArtId = "bolt", Variant = 1 }] };
        Assert.Contains("Duplicate composite key", Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(Source(collision), [collision])).Message);
    }

    [Fact]
    public void ScopedDeadStatUsesTheReservedStockIdentity()
    {
        var patch = DatPatchDocument.Parse("""
            {"modId":"cold","allocateDeadStat":[{"key":"power","preferredSlot":99}],
             "statFilterOverrides":[{"skillId":"ice_shot","descriptions":[
             {"stats":["$ref:Stats:power"],"description":{"template":"{0} Cold Power"}}]}]}
            """);
        var source = new InMemoryDat64Source(new Dictionary<string, byte[]>
        {
            ["Stats"] = Named("Stats", Enumerable.Range(0, 100).Select(i => $"old_do_not_use_{i}").ToArray()),
            [StatDescriptionsMerger.FilterPath] = [255, 254],
        });
        var result = DatPatchMerger.Merge(source, [patch]);
        var bytes = result.GeneratedOverlays["Metadata/StatDescriptions/cold_ice_shot_stat_descriptions.txt"];
        Assert.Contains("1 old_do_not_use_99", Encoding.Unicode.GetString(bytes));
    }

    [Fact]
    public void StockSkillEditAndArtVariants()
    {
        var patch = DatPatchDocument.Parse("""
            {"modId":"edit","tables":{"ActiveSkills":{"modify":[{"id":"fireball","fields":{"Description":"New description"}}]},
            "SkillArtVariations":{"modify":[{"rowIndex":0,"arrayOps":{"Variants":{"appendItems":["Ice","Fire"]}}}]}}}
            """);
        var data = new Dictionary<string, byte[]> { ["ActiveSkills"] = Named("ActiveSkills", "fireball"), ["SkillArtVariations"] = Blank("SkillArtVariations") };
        var result = DatPatchMerger.Merge(new InMemoryDat64Source(data), [patch]);
        Assert.Equal("New description", Dat64Table.Parse(result.MergedTables["ActiveSkills"]).ReadString(0, Offset("ActiveSkills", "Description")));
        Assert.Equal(new[] { (int)PoeHashing.Hash16ActionFold("Ice"), PoeHashing.Hash16ActionFold("Fire") },
            Dat64Table.Parse(result.MergedTables["SkillArtVariations"]).ReadInt32Array(0, Offset("SkillArtVariations", "__col7")));
    }

    [Fact]
    public void ScopedDescriptionsMergeStockAndNewFiltersAndRejectConflictingOwners()
    {
        const string path = StatDescriptionsMerger.FilterPath;
        var stock = new InMemoryDat64Source(new Dictionary<string, byte[]>
        {
            [path] = Encoding.Unicode.GetBytes("\uFEFFgroup damage\r\n{\r\n\tbase\r\n}\r\nburning_arrow \"Metadata/StatDescriptions/debuff_skill_stat_descriptions.txt\"\r\n{\r\n\t$damage\r\n}\r\ncopy dup_skill burning_arrow\r\ncopy dup_skill burning_arrow\r\n"),
        });
        var a = DatPatchDocument.Parse("""
            {"modId":"a","statFilterOverrides":[{"skillId":"burning_arrow","descriptions":[{"identifier":"range","stats":["min","max"],
            "description":{"template":"{0} to {1}","condition":"1|# #","handlers":["negate 1"],
            "languages":{"French":[{"text":"{0} à {1}"}]}}}]}]}
            """);
        var b = DatPatchDocument.Parse("""
            {"modId":"b","statFilterOverrides":[{"skillId":"new_bolt","filters":["$damage"],"descriptions":[
            {"stats":["mana"],"description":{"template":"{0} Mana"}}]},
            {"skillId":"dup_skill","descriptions":[{"stats":["bonus"],"description":{"template":"{0} Bonus"}}]}]}
            """);
        var result = DatPatchMerger.Merge(stock, [b, a]);
        Assert.Equal(result.RowMap.Digest, DatPatchMerger.Merge(stock, [a, b]).RowMap.Digest);
        Assert.Null(result.RowMap.GameplayDigest);
        Assert.Equal(4, result.RowMap.GeneratedOverlays.Count);
        foreach (var bytes in result.GeneratedOverlays.Values)
        {
            Assert.True(bytes.AsSpan().StartsWith(Encoding.Unicode.Preamble));
            Assert.DoesNotContain("\n", Encoding.Unicode.GetString(bytes).Replace("\r\n", ""));
        }
        string text = Encoding.Unicode.GetString(result.GeneratedOverlays[path]);
        Assert.Contains("burning_arrow \"Metadata/StatDescriptions/a_burning_arrow_stat_descriptions.txt\"\r\n{\r\n\t$damage\r\n\trange", text);
        // Duplicate stock copy lines must all be removed when overridden.
        Assert.DoesNotContain("copy dup_skill", text);
        Assert.Contains("dup_skill \"Metadata/StatDescriptions/b_dup_skill_stat_descriptions.txt\"", text);
        Assert.Contains("new_bolt \"Metadata/StatDescriptions/b_new_bolt_stat_descriptions.txt\"", text);
        // Overriding burning_arrow preserves its stock debuff_skill_stat_descriptions.txt parent chain!
        string block = Encoding.Unicode.GetString(result.GeneratedOverlays["Metadata/StatDescriptions/a_burning_arrow_stat_descriptions.txt"]);
        Assert.Contains("include \"Metadata/StatDescriptions/debuff_skill_stat_descriptions.txt\"", block);
        Assert.Contains("1|# # \"{0} to {1}\" negate 1", block);
        Assert.Contains("lang \"French\"\r\n\t1\r\n\t\t# #", block);
        // Brand-new skill defaults to skill_stat_descriptions.txt.
        string newBlock = Encoding.Unicode.GetString(result.GeneratedOverlays["Metadata/StatDescriptions/b_new_bolt_stat_descriptions.txt"]);
        Assert.Contains("include \"Metadata/StatDescriptions/skill_stat_descriptions.txt\"", newBlock);
        // Copy-child override always inherits the stock parent chain regardless of mod sort order.
        string dupBlock = Encoding.Unicode.GetString(result.GeneratedOverlays["Metadata/StatDescriptions/b_dup_skill_stat_descriptions.txt"]);
        Assert.Contains("include \"Metadata/StatDescriptions/debuff_skill_stat_descriptions.txt\"", dupBlock);
        Assert.DoesNotContain("a_burning_arrow_stat_descriptions.txt", dupBlock);
        var reversed = DatPatchMerger.Merge(stock, [a with { ModId = "z" }, b with { ModId = "a" }]);
        string dupReversedBlock = Encoding.Unicode.GetString(reversed.GeneratedOverlays["Metadata/StatDescriptions/a_dup_skill_stat_descriptions.txt"]);
        Assert.Contains("include \"Metadata/StatDescriptions/debuff_skill_stat_descriptions.txt\"", dupReversedBlock);
        Assert.DoesNotContain("z_burning_arrow_stat_descriptions.txt", dupReversedBlock);
        string reversedFilter = Encoding.Unicode.GetString(reversed.GeneratedOverlays[path]);
        Assert.Contains("dup_skill \"Metadata/StatDescriptions/a_dup_skill_stat_descriptions.txt\"\r\n{\r\n\t$damage\r\n\tbonus\r\n}", reversedFilter);
        Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(stock, [a, a with { ModId = "other" }]));
    }

    [Fact]
    public void ExpanderPreservesRawModifyOrderExplicitIdLookupsAndExtensionlessPortalOt()
    {
        // 1. Raw SkillArtVariations modify stays before generated customProjectiles variant edits.
        var mixed = DatPatchDocument.Parse("""
            {
              "modId": "mixed-art",
              "tables": {
                "SkillArtVariations": {
                  "modify": [{ "id": "caustic_arrow", "arrayOps": { "Variants": { "appendItems": ["RawSlot"] } } }]
                }
              },
              "customProjectiles": [
                { "id": "Metadata/Projectiles/Mods/mixed/P2", "artId": "caustic_arrow", "variant": 2, "stockVariantName": "GenSlot" }
              ]
            }
            """);
        var expanded = SkillPatchExpander.Expand(mixed);
        Assert.Equal(2, expanded.Tables["SkillArtVariations"].Modify.Count);
        Assert.Null(expanded.Tables["SkillArtVariations"].Modify[0].ProjectileVariantIndex);
        Assert.Equal(2, expanded.Tables["SkillArtVariations"].Modify[1].ProjectileVariantIndex);

        var artTable = new Dat64TablePatcher(Dat64Table.Parse(Blank("SkillArtVariations")));
        var artRow = artTable.CreateBlankRow(Registry.GetRequiredTable("SkillArtVariations"));
        artTable.SetStringFresh(artRow, Offset("SkillArtVariations", "Id"), "caustic_arrow");
        artTable.SetStringArray(artRow, Offset("SkillArtVariations", "Variants"), ["Default"]);
        artTable.UpdateRow(0, artRow);
        var merged = DatPatchMerger.Merge(new InMemoryDat64Source(new Dictionary<string, byte[]>
        {
            ["SkillArtVariations"] = artTable.BuildAndVerify().Serialize(),
            ["Projectiles"] = Blank("Projectiles"),
            ["ProjectilesArtVariations"] = Blank("ProjectilesArtVariations"),
        }), [mixed]);
        var variants = Dat64Table.Parse(merged.MergedTables["SkillArtVariations"]).ReadStringArray(0, Offset("SkillArtVariations", "Variants"));
        Assert.Equal(["Default", "RawSlot", "GenSlot"], variants);

        // 2. Explicit "Id=123" stays a $lookup instead of becoming row index 123.
        var explicitId = new DatPatchDocument
        {
            ModId = "id-lookup",
            ActiveSkills = [new ActiveSkillSpec("s1", "S1", "Id=123")],
        };
        var expId = SkillPatchExpander.Expand(explicitId);
        Assert.Equal("$lookup:ActionTypes:Id=123", expId.Tables["ActiveSkills"].Append[0].Fields["ActionType"].GetString());

        // 3. Extensionless MicrotransactionPortalVariations.OTFile (stock format) validates cleanly.
        var portal = DatPatchDocument.Parse("""
            {"modId":"portal","tables":{"MicrotransactionPortalVariations":{"append":[{"key":"p1","fields":{"MtxTypeGameSpecific":0,"OTFile":"metadata/miscellaneousobjects/ancestralmapdeviceapparition"}}]}}}
            """);
        Assert.Empty(SkillPatchValidator.Validate(portal, Registry));

        // 4. BOM-only stock emits no leading blank line, and malformed duplicate headers do not delete later blocks.
        var bomOnly = StatDescriptionsMerger.Merge([0xFF, 0xFE], [DatPatchDocument.Parse("""
            {"modId":"clean","statFilterOverrides":[{"skillId":"ice_shot","filters":["$cold"]}]}
            """)]);
        Assert.StartsWith("\uFEFFice_shot ", Encoding.Unicode.GetString(bomOnly[StatDescriptionsMerger.FilterPath]));
        byte[] malformedStock = Encoding.Unicode.GetBytes(
            "\uFEFFdup \"Metadata/StatDescriptions/skill_stat_descriptions.txt\"\r\n{\r\n\t$a\r\n}\r\ndup \"malformed_no_brace\"\r\nkeep \"Metadata/StatDescriptions/skill_stat_descriptions.txt\"\r\n{\r\n\t$keep\r\n}\r\n");
        var guarded = StatDescriptionsMerger.Merge(malformedStock, [DatPatchDocument.Parse("""
            {"modId":"safe","statFilterOverrides":[{"skillId":"dup","filters":["$b"]}]}
            """)]);
        Assert.Contains("keep \"Metadata/StatDescriptions/skill_stat_descriptions.txt\"\r\n{\r\n\t$keep\r\n}",
            Encoding.Unicode.GetString(guarded[StatDescriptionsMerger.FilterPath]));
    }
}

/// <summary>Runs against a local 3.29.3d stock client directory (Content.ggpk, Bundles2, or loose Data/) when configured.</summary>
internal sealed class StockClientFactAttribute : FactAttribute
{
    internal static readonly string? ClientDir = ResolveClientDir();

    public StockClientFactAttribute()
    {
        if (ClientDir is null)
        {
            Skip = "Set LOCALEXILE_STOCK_CLIENT_DIR to a 3.29.3d client directory (Content.ggpk, Bundles2, or loose Data/).";
        }
    }

    private static string? ResolveClientDir()
    {
        string? env = Environment.GetEnvironmentVariable("LOCALEXILE_STOCK_CLIENT_DIR");
        if (string.IsNullOrWhiteSpace(env) || !Directory.Exists(env)) return null;
        if (File.Exists(Path.Combine(env, "Content.ggpk")) ||
            File.Exists(Path.Combine(env, "Bundles2", "_.index.bin")) ||
            Directory.Exists(Path.Combine(env, "Data")) ||
            Directory.EnumerateFiles(env, "*.datc64", SearchOption.TopDirectoryOnly).Any())
        {
            return env;
        }
        return null;
    }
}
