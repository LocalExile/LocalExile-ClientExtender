using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.ServerBridge;
using Xunit;

namespace LocalExile.Client.AssetPipeline.Tests;

public sealed class DatEnginePolicyTests
{
    private static Dat64SchemaRegistry Default => Dat64SchemaRegistry.LoadDefault329();

    private static byte[] Table(int stride, int count = 1, Action<byte[], int>? fill = null)
    {
        byte[] rows = new byte[stride * count];
        for (int i = 0; i < count; i++) fill?.Invoke(rows, i * stride);
        byte[] variable = new byte[12];
        BinaryPrimitives.WriteUInt64LittleEndian(variable, Dat64Table.Sentinel);
        return new Dat64Table(count, stride, rows, variable).Serialize();
    }

    private static InMemoryDat64Source Source(string name, byte[] bytes) =>
        new(new Dictionary<string, byte[]> { [name] = bytes });

    private static DatPatchDocument Patch(string name, object operations, string mod = "test") =>
        DatPatchDocument.Parse(JsonSerializer.Serialize(new { modId = mod, tables = new Dictionary<string, object> { [name] = operations } }));

    private static DatPatchDocument Append(string name, object fields, string key = "a", string mod = "test") =>
        Patch(name, new { append = new[] { new { key, fields } } }, mod);

    [Fact]
    public void U16FinalSlotIsUsableButNextAppendIsRejected()
    {
        const string name = "BuffDefinitions";
        var schema = Dat64SchemaRegistry.LoadFromJson("""{"tables":[{"name":"BuffDefinitions","columns":[{"name":"Level","type":"i32"}]}]}""");
        var patch = Append(name, new { Level = 1 });
        var result = DatPatchMerger.Merge(Source(name, Table(4, 65534)), [patch], schema);
        Assert.Equal(65535, result.RowMap.Tables[name].MergedRowCount);
        Assert.Equal(65534, result.RowMap.Tables[name].Entries["a"].RequireUInt16RowIndex());
        Assert.Equal(65535, Dat64SchemaRegistry.GetMaxTotalRows("Unknown"));
        var ex = Assert.Throws<InvalidOperationException>(() =>
            DatPatchMerger.Merge(Source(name, result.MergedTables[name]), [patch], schema));
        Assert.Contains("65535", ex.Message);
    }

    [Theory]
    [InlineData("GrantedEffectsPerLevel", "GrantedEffect", "Level")]
    [InlineData("GrantedEffectStatSetsPerLevel", "StatSet", "GemLevel")]
    public void U32RowsRetainStockOrderAndRoundTripAcrossServer(string name, string foreign, string level)
    {
        var schema = Default.GetRequiredTable(name);
        Assert.Equal(int.MaxValue, Dat64SchemaRegistry.GetMaxTotalRows(name));
        Assert.Equal(Dat64RowIndexWidth.U32, schema.Policy.RowIndexWidth);
        const int count = 80600;
        var stock = Table(schema.RowStride, count, (bytes, offset) =>
            BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(offset), (ulong)(count - offset / schema.RowStride)));
        var patch = Append(name, new Dictionary<string, int> { [foreign] = 0, [level] = 2 });
        var result = DatPatchMerger.Merge(Source(name, stock), [patch]);
        var output = Dat64Table.Parse(result.MergedTables[name]);
        Assert.Equal(count + 1, output.RowCount);
        Assert.True(output.FixedRows.Span[..(count * schema.RowStride)].SequenceEqual(stock.AsSpan(4, count * schema.RowStride)));
        var server = ServerContentRowMap.Parse(result.RowMapJson);
        Assert.Equal(count, server.RequireRowIndex(name, "a"));
        Assert.False(server.TryGetUInt16RowIndex(name, "a", out _));
        Assert.Throws<InvalidOperationException>(() => server.RequireUInt16RowIndex(name, "a"));
        Assert.Equal(count, ContentRowMap.Parse(result.RowMapJson).Tables[name].Entries["a"].RowIndex);
    }

    [LiveClientFact]
    public void Live329_WideTablesAppendInPlace()
    {
        using var source = new DirectoryDat64Source(LiveClientFactAttribute.ClientDir!);
        var result = DatPatchMerger.Merge(source, [
            Append("GrantedEffectsPerLevel", new { GrantedEffect = 1, Level = 12345 }),
            Append("GrantedEffectStatSetsPerLevel", new { StatSet = 1, GemLevel = 12345 }, mod: "second"),
        ]);
        Assert.Equal(80601, result.RowMap.Tables["GrantedEffectsPerLevel"].MergedRowCount);
        Assert.Equal(79928, result.RowMap.Tables["GrantedEffectStatSetsPerLevel"].MergedRowCount);
    }

    [Theory]
    [InlineData("Animation", "0xB3 (179)")]
    [InlineData("Stats", "allocateDeadStat")]
    [InlineData("ItemClasses", "103-entry")]
    [InlineData("ActiveSkillType", "Compiled")]
    [InlineData("GemTags", "Compiled")]
    [InlineData("MicrotransactionSkillGemEffectSlotTypes", "Compiled")]
    public void ClosedTablesExplainTheCompiledConstraintBeforeLoadingStock(string table, string reason)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(Source(table, []), [Append(table, new { })]));
        Assert.Contains(reason, ex.Message);
    }

    [Fact]
    public void CompositeConflictsNameStockAndBothModsIncludingEdits()
    {
        const string name = "GrantedEffectsPerLevel";
        int stride = Default.GetRequiredTable(name).RowStride;
        var stock = Source(name, Table(stride, 2, (b, off) => BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(off + 16), off == 0 ? 1 : 2)));
        var a = Append(name, new { GrantedEffect = 0, Level = 1 }, "a", "alpha");
        var error = Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(stock, [a]));
        Assert.Contains("GrantedEffect=0, Level=1", error.Message);
        Assert.Contains("stock", error.Message);
        Assert.Contains("alpha", error.Message);
        var next = new { GrantedEffect = 0, Level = 3 };
        var b = Append(name, next, "b", "beta");
        foreach (var other in new[] { Append(name, next, "a", "alpha"),
            Patch(name, new { modify = new[] { new { rowIndex = 0, fields = next } } }, "alpha") })
        {
            error = Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(stock, [b, other]));
            Assert.Contains("alpha", error.Message);
            Assert.Contains("beta", error.Message);
        }
    }

    [Fact]
    public void CompositeAndNamedLookupsSupportStringsIntegersAndSymbolicForeignRows()
    {
        var registry = Dat64SchemaRegistry.LoadFromJson("""
            {"tables":[
              {"name":"Tags","columns":[{"name":"Id","type":"string"}]},
              {"name":"ProjectilesArtVariations","columns":[{"name":"Id","type":"string"},{"name":"Variant","type":"i32"},
                {"name":"Tag","type":"foreignrow","references":{"table":"Tags"}}]},
              {"name":"BuffDefinitions","columns":[{"name":"Single","type":"i32"},{"name":"Composite","type":"i32"},{"name":"Foreign","type":"i32"}]}
            ]}
            """);
        var source = new InMemoryDat64Source(new Dictionary<string, byte[]>
        {
            ["Tags"] = Table(8), ["ProjectilesArtVariations"] = Table(28), ["BuffDefinitions"] = Table(12),
        });
        var patch = DatPatchDocument.Parse("""
            {"modId":"test","tables":{
              "Tags":{"append":[{"key":"tag","fields":{"Id":"TestTag"}}]},
              "ProjectilesArtVariations":{"append":[
                {"key":"one","fields":{"Id":"same","Variant":1}},
                {"key":"two","fields":{"Id":"same","Variant":2,"Tag":"$ref:Tags:tag"}}]},
              "BuffDefinitions":{"append":[{"key":"word","fields":{
                "Single":"$lookup:Tags:Id=TestTag",
                "Composite":"$lookup:ProjectilesArtVariations:Id=same&Variant=2",
                "Foreign":"$lookup:ProjectilesArtVariations:Tag=$ref:Tags:tag&Variant=2"}}]}
            }}
            """);
        var words = Dat64Table.Parse(DatPatchMerger.Merge(source, [patch], registry).MergedTables["BuffDefinitions"]);
        Assert.Equal(1, words.ReadInt32(1, 0));
        Assert.Equal(2, words.ReadInt32(1, 4));
        Assert.Equal(2, words.ReadInt32(1, 8));
    }

    [Fact]
    public void IntervalCheckFindsCrossColumnOverlapAndIgnoresEmptyOrNullHeaders()
    {
        var schema = Dat64SchemaRegistry.LoadFromJson("""
            {"tables":[{"name":"Test","columns":[{"type":"foreignrow","array":true},{"type":"i32","array":true}]}]}
            """).GetRequiredTable("Test");
        byte[] fixedRows = new byte[64];
        byte[] variable = new byte[64];
        BinaryPrimitives.WriteUInt64LittleEndian(variable, Dat64Table.Sentinel);
        var table = new Dat64Table(2, 32, fixedRows, variable);
        void Check() => DatPatchMerger.VerifyNoPointerArrayAliasing(schema, table, 1);
        BinaryPrimitives.WriteUInt64LittleEndian(fixedRows, 2);
        BinaryPrimitives.WriteUInt64LittleEndian(fixedRows.AsSpan(8), 8);
        BinaryPrimitives.WriteUInt64LittleEndian(fixedRows.AsSpan(56), 36);
        Check();
        BinaryPrimitives.WriteUInt64LittleEndian(fixedRows.AsSpan(48), 1);
        Assert.Throws<InvalidDataException>(Check);
        foreach (ulong start in new[] { 40UL, 0xFEFEFEFEUL, 0xFEFEFEFEFEFEFEFEUL })
        {
            BinaryPrimitives.WriteUInt64LittleEndian(fixedRows.AsSpan(56), start);
            Check();
        }
    }

    [Fact]
    public void ArrayLimitsAndParityAreEnforcedOnFinalRows()
    {
        const string name = "GrantedEffectsPerLevel";
        var stock = Source(name, Table(Default.GetRequiredTable(name).RowStride));
        var bad = Append(name, new { GrantedEffect = 1, Level = 2, CostAmounts = (int[])[7] });
        Assert.Contains("CostTypes", Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(stock, [bad])).Message);
        var registry = Dat64SchemaRegistry.LoadFromJson("""
            {"tables":[{"name":"SkillArtVariations","columns":[{"name":"ProjectileArt","type":"foreignrow","array":true}]}]}
            """);
        var edit = Patch("SkillArtVariations", new { modify = new[] { new { rowIndex = 0, fields = new { ProjectileArt = (int[])[0, 1, 2, 3, 4] } } } });
        Assert.Contains("maximum length 4", Assert.Throws<InvalidOperationException>(() =>
            DatPatchMerger.Merge(Source("SkillArtVariations", Table(16)), [edit], registry)).Message);
    }

    [Fact]
    public void ManifestSeparatesChangesInTheSameTableAndReadsLegacyMaps()
    {
        const string name = "BaseItemTypes";
        var registry = Dat64SchemaRegistry.LoadFromJson("""
            {"tables":[{"name":"BaseItemTypes","columns":[{"name":"Id","type":"string"},{"name":"Name","type":"string"},{"name":"Width","type":"i32"}]}]}
            """);
        var stock = Source(name, Table(20));
        DatPatchMergeResult Merge(string title, int width) => DatPatchMerger.Merge(stock, [Patch(name, new
        {
            modify = new[] { new { rowIndex = 0, fields = new { Name = title, Width = width } } },
            append = new[] { new { key = "a", fields = new { Id = "appended" } } },
        })], registry);
        var original = Merge("Title", 1);
        var cosmetic = Merge("A much longer name", 1).RowMap;
        var gameplay = Merge("Title", 2).RowMap;
        var map = ServerContentRowMap.Parse(original.RowMapJson);
        Assert.Equal(1, map.RowMap.SchemaVersion);
        Assert.Equal("3.29.3d", map.ClientBuild);
        Assert.Equal(registry.ComputeFingerprint(), map.SchemaFingerprint);
        Assert.NotEqual(Dat64SchemaRegistry.LoadDefault329().ComputeFingerprint(), map.SchemaFingerprint);
        Assert.Matches("^[a-f0-9]{64}$", map.GameplayDigest);
        Assert.Matches("^[a-f0-9]{64}$", map.CosmeticDigest);
        Assert.Equal(map.GameplayDigest, cosmetic.GameplayDigest);
        Assert.NotEqual(map.CosmeticDigest, cosmetic.CosmeticDigest);
        Assert.NotEqual(map.GameplayDigest, gameplay.GameplayDigest);
        Assert.Equal(map.CosmeticDigest, gameplay.CosmeticDigest);
        Assert.Equal("Data/BaseItemTypes.datc64", map.RowMap.Tables[name].RelativePath);
        var modified = Assert.Single(map.RowMap.Tables[name].ModifiedRows!);
        Assert.Equal(["Name", "Width"], modified.Columns);
        Assert.Equal("test", modified.ModId);
        // Append-only table MUST emit an explicit empty modifiedRows array ([]) so LocalExile preserves SQL fixes.
        var appendOnly = DatPatchMerger.Merge(stock, [Append(name, new { Id = "only_appended" })], registry);
        Assert.NotNull(appendOnly.RowMap.Tables[name].ModifiedRows);
        Assert.Empty(appendOnly.RowMap.Tables[name].ModifiedRows!);
        Assert.Contains("\"modifiedRows\": []", appendOnly.RowMapJson);
        var legacy = ServerContentRowMap.Parse("""{"schemaVersion":1,"digest":"legacy","mods":[],"tables":{},"generatedOverlays":[]}""");
        Assert.Null(legacy.ClientBuild);
        Assert.Null(legacy.SchemaFingerprint);
        Assert.Null(legacy.GameplayDigest);
        Assert.Null(legacy.CosmeticDigest);
        Assert.Equal(Dat64SchemaRegistry.LoadDefault329().ComputeFingerprint(), Dat64SchemaRegistry.SchemaFingerprint);
        // Default STJ serialization on SDK ContentRowMap preserves camelCase via [JsonPropertyName] on all fields.
        string sdkDefaultJson = JsonSerializer.Serialize(map.RowMap);
        Assert.Contains("\"clientBuild\":", sdkDefaultJson, StringComparison.Ordinal);
        Assert.Contains("\"schemaFingerprint\":", sdkDefaultJson, StringComparison.Ordinal);
        Assert.Contains("\"gameplayDigest\":", sdkDefaultJson, StringComparison.Ordinal);
        Assert.Contains("\"cosmeticDigest\":", sdkDefaultJson, StringComparison.Ordinal);
        Assert.Contains("\"relativePath\":", sdkDefaultJson, StringComparison.Ordinal);
        Assert.Contains("\"modifiedRows\":", sdkDefaultJson, StringComparison.Ordinal);
    }

    [Fact]
    public void RegisteredHashesUseResolvedInputsAndProbeModifiedAndAppendedValues()
    {
        var registry = Dat64SchemaRegistry.LoadFromJson("""
            {"tables":[
              {"name":"GameObjectTasks","columns":[{"name":"Id","type":"string"},{"name":"HASH16","type":"u16"}]},
              {"name":"Pet","columns":[{"name":"Id","type":"string"},{"name":"HASH32","type":"u32"},{"name":"HASH16","type":"u16"}]},
              {"name":"MiscObjects","columns":[{"name":"Id","type":"string"},{"name":"EffectVirtualPath","type":"string"},
                {"name":"EffectHASH32","type":"u32"},{"name":"ObjectHASH32","type":"u32"}]},
              {"name":"Mods","columns":[{"name":"Id","type":"string"},{"name":"HASH16","type":"u16"},{"name":"HASH32","type":"u32"}]}
            ]}
            """);
        var source = new InMemoryDat64Source(new Dictionary<string, byte[]>
        {
            ["GameObjectTasks"] = Table(10), ["Pet"] = Table(14), ["MiscObjects"] = Table(24), ["Mods"] = Table(14),
        });
        var patch = DatPatchDocument.Parse("""
            {"modId":"test","tables":{
              "GameObjectTasks":{"append":[{"key":"action","fields":{"Id":"Sweep"}}]},
              "Pet":{"append":[{"key":"first","fields":{"Id":"First","HASH32":1230318748}},
                               {"key":"second","fields":{"Id":"Strength1"}}]},
              "MiscObjects":{"append":[{"key":"object","fields":{"Id":"LegacyWaypointEffect","EffectVirtualPath":"Sweep"}}]},
              "Mods":{"modify":[{"rowIndex":0,"fields":{"HASH16":22100}}],
                      "append":[{"key":"mod","fields":{"Id":"Strength1"}}]}
            }}
            """);
        var result = DatPatchMerger.Merge(source, [patch], registry);
        var pet = result.RowMap.Tables["Pet"].Entries["second"];
        Assert.Equal(1230318749u, pet.Hash32);
        Assert.Equal(PoeHashing.FoldHash16(1230318749u), pet.Hash16);
        Assert.Equal((ushort)36657, result.RowMap.Tables["GameObjectTasks"].Entries["action"].Hash16);
        Assert.Equal((ushort)22101, result.RowMap.Tables["Mods"].Entries["mod"].Hash16);
        Assert.Equal(3406667097u, result.RowMap.Tables["Mods"].Entries["mod"].Hash32);
        var misc = Dat64Table.Parse(result.MergedTables["MiscObjects"]);
        Assert.Equal(1307584850u, misc.ReadUInt32(1, 16));
        Assert.Equal(1418994860u, misc.ReadUInt32(1, 20));
    }

    [Fact]
    public void MissingHashPolicyFailsBeforeStockRead()
    {
        var registry = Dat64SchemaRegistry.LoadFromJson("""
            {"tables":[{"name":"BuffDefinitions","columns":[{"name":"HASH32","type":"u32"}]}]}
            """);
        var error = Assert.Throws<InvalidOperationException>(() =>
            DatPatchMerger.Merge(Source("BuffDefinitions", []), [Append("BuffDefinitions", new { })], registry));
        Assert.Contains("No verified HASH32 policy", error.Message);
    }

    [Fact]
    public void CosmeticOnlyModsAndOverlaysDoNotChangeGameplayDigest()
    {
        var registry = Dat64SchemaRegistry.LoadFromJson("""
            {"tables":[{"name":"BaseItemTypes","columns":[{"name":"Name","type":"string"}]},
                       {"name":"ClientStrings","columns":[{"name":"Id","type":"string"}]}]}
            """);
        var stock = new InMemoryDat64Source(new Dictionary<string, byte[]> { ["BaseItemTypes"] = Table(8), ["ClientStrings"] = Table(8) });
        var baseline = DatPatchMerger.Merge(stock, [], registry).RowMap;
        var cosmetic = DatPatchMerger.Merge(stock, [
            Patch("BaseItemTypes", new { modify = new[] { new { rowIndex = 0, fields = new { Name = "New name" } } } }),
            Append("ClientStrings", new { Id = "Text" }, mod: "text"),
        ], registry).RowMap;
        Assert.Null(baseline.GameplayDigest);
        Assert.Null(baseline.CosmeticDigest);
        Assert.Null(cosmetic.GameplayDigest);
        Assert.Matches("^[a-f0-9]{64}$", cosmetic.CosmeticDigest);
        ContentRowMap Overlay(string path) => DatPatchMerger.Merge(stock, [], registry, options: new()
        {
            AdditionalOverlays = new Dictionary<string, byte[]> { [path] = [1, 2, 3] },
        }).RowMap;
        var art = Overlay("Art/uiimages1.txt");
        var obj = Overlay("Metadata/Objects/Test.ot");
        Assert.Null(art.GameplayDigest);
        Assert.NotNull(art.CosmeticDigest);
        Assert.NotNull(obj.GameplayDigest);
        Assert.Null(obj.CosmeticDigest);
        // MiscObjects and MiscAnimated are server-spawnable world-object carriers and MUST affect GameplayDigest.
        Assert.False(Dat64TableClassification.IsCosmeticOnlyTable("MiscObjects"));
        Assert.False(Dat64TableClassification.IsCosmeticOnlyTable("MiscAnimated"));
    }

    [LiveClientFact]
    public void Live329_LocalizedClientStringsHaveTheSameAppendedIndex()
    {
        using var source = new DirectoryDat64Source(LiveClientFactAttribute.ClientDir!);
        var result = DatPatchMerger.Merge(source, [Append("ClientStrings", new { Id = "TestClientString", Text = "Custom text" })]);
        int index = result.RowMap.Tables["ClientStrings"].Entries["a"].RowIndex;
        Assert.NotEmpty(result.GeneratedOverlays);
        foreach (var (path, bytes) in result.GeneratedOverlays)
        {
            var sibling = Dat64Table.Parse(bytes, path.EndsWith(".datcl64", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(index + 1, sibling.RowCount);
            Assert.Equal("GameName", sibling.ReadString(0, 0));
            Assert.Equal("TestClientString", sibling.ReadString(index, 0));
            Assert.Equal("Custom text", sibling.ReadString(index, 8));
        }
    }

    [Fact]
    public void LocalizationPreservesTranslatedStockAndRebasesNewStrings()
    {
        const string name = "ClientStrings";
        var registry = Dat64SchemaRegistry.LoadFromJson("""
            {"tables":[{"name":"ClientStrings","columns":[{"name":"Id","type":"string"},{"name":"Text","type":"string"},{"name":"HASH32","type":"u32"}]}]}
            """);
        byte[] stock = Table(20);
        var localizedUtf16 = new Dat64TablePatcher(Dat64Table.Parse(stock));
        var row16 = localizedUtf16.CloneRow(0);
        localizedUtf16.SetStringFresh(row16, 8, "Übersetzung");
        localizedUtf16.UpdateRow(0, row16);
        byte[] translatedUtf16 = localizedUtf16.BuildAndVerify().Serialize();

        var localizedUtf32 = new Dat64TablePatcher(Dat64Table.Parse(stock, utf32Strings: true));
        var row32 = localizedUtf32.CloneRow(0);
        localizedUtf32.SetStringFresh(row32, 8, "Übersetzung🔥");
        localizedUtf32.UpdateRow(0, row32);
        byte[] translatedUtf32 = localizedUtf32.BuildAndVerify().Serialize();

        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "Data", "German"));
            File.WriteAllBytes(Path.Combine(root, "Data", "clientstrings.datc64"), stock);
            File.WriteAllBytes(Path.Combine(root, "Data", "German", "clientstrings.datc64"), translatedUtf16);
            File.WriteAllBytes(Path.Combine(root, "Data", "clientstrings.datcl64"), translatedUtf32);
            using var source = new DirectoryDat64Source(root);
            var patch = Append(name, new { Id = "NewId", Text = "NewText🔥" });
            var merged = DatPatchMerger.Merge(source, [patch], registry, Path.Combine(root, "output"));
            Assert.Equal(2, merged.GeneratedOverlays.Count);
            foreach (var (path, data) in merged.GeneratedOverlays)
            {
                bool isUtf32 = path.EndsWith(".datcl64", StringComparison.OrdinalIgnoreCase);
                Assert.Equal(data, File.ReadAllBytes(Path.Combine(root, "output", path)));
                var table = Dat64Table.Parse(data, isUtf32);
                Assert.Equal(2, table.RowCount);
                Assert.Equal(isUtf32 ? "Übersetzung🔥" : "Übersetzung", table.ReadString(0, 8));
                Assert.Equal("NewId", table.ReadString(1, 0));
                Assert.Equal("NewText🔥", table.ReadString(1, 8));
                Assert.Equal(PoeHashing.Hash32Content("NewId"), table.ReadUInt32(1, 16));
                if (isUtf32)
                {
                    ulong textOff = table.ReadUInt64(1, 8);
                    Assert.Equal(0UL, textOff % 4);
                    // Verify raw bytes at offset are genuine UTF-32LE + 4-byte NUL (not UTF-16LE).
                    byte[] expectedBytes = [.. new System.Text.UTF32Encoding(false, false).GetBytes("NewText🔥"), 0, 0, 0, 0];
                    Assert.True(table.VariableSection.Span.Slice((int)textOff, expectedBytes.Length).SequenceEqual(expectedBytes));
                }
            }
            var skipped = DatPatchMerger.Merge(source, [patch], registry, options: new() { SynchronizeLocalizedSiblings = false });
            Assert.Equal(2, skipped.Warnings.Count);
            Assert.Equal(merged.RowMap.GameplayDigest, skipped.RowMap.GameplayDigest);
            Assert.NotEqual(merged.RowMap.CosmeticDigest, skipped.RowMap.CosmeticDigest);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void LocalizedArchivePathsCanonicalizeToDataPrefixAndNoOpModifyOmitsEmptyColumns()
    {
        const string name = "ClientStrings";
        var registry = Dat64SchemaRegistry.LoadFromJson("""
            {"tables":[{"name":"ClientStrings","columns":[{"name":"Id","type":"string"},{"name":"Text","type":"string"},{"name":"HASH32","type":"u32"}]}]}
            """);
        byte[] stock = Table(20);
        var source = new InMemoryDat64Source(new Dictionary<string, byte[]>
        {
            ["Data/ClientStrings.datc64"] = stock,
            ["data/french/clientstrings.datc64"] = stock,
            ["data/clientstrings.datcl64"] = stock,
        });
        var patch = Patch(name, new
        {
            modify = new[] { new { rowIndex = 0, fields = new { } } },
            append = new[] { new { key = "a", fields = new { Id = "NewId", Text = "NewText" } } },
        });
        string outDir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var merged = DatPatchMerger.Merge(source, [patch], registry, outDir);
            Assert.All(merged.GeneratedOverlays.Keys, path => Assert.StartsWith("Data/", path, StringComparison.Ordinal));
            Assert.Empty(merged.RowMap.Tables[name].ModifiedRows!);
            // On case-sensitive filesystems, only uppercase Data/ must be created — never a sibling lowercase data/.
            var dataDirs = Directory.EnumerateDirectories(outDir)
                .Where(d => Path.GetFileName(d).Equals("Data", StringComparison.OrdinalIgnoreCase)).ToArray();
            Assert.Single(dataDirs);
            Assert.Equal("Data", Path.GetFileName(dataDirs[0]));
        }
        finally { Directory.Delete(outDir, true); }
    }

    [Fact]
    public void WideHash16ContainersExecutePoliciesAndRespectNonUniqueSanctum()
    {
        var registry = Dat64SchemaRegistry.LoadFromJson("""
            {"tables":[
              {"name":"Music","columns":[{"name":"Id","type":"string"},{"name":"HASH16","type":"i32"}]},
              {"name":"GameObjectTasks","columns":[{"name":"Id","type":"string"},{"name":"HASH16","type":"i32"}]},
              {"name":"LabyrinthCraftOptions","columns":[{"name":"Id","type":"string"},{"name":"HASH16","type":"u32"}]},
              {"name":"SanctumPersistentEffects","columns":[{"name":"Name","type":"string"},{"name":"HASH16","type":"i32"}]}
            ]}
            """);
        var source = new InMemoryDat64Source(new Dictionary<string, byte[]>
        {
            ["Music"] = Table(12), ["GameObjectTasks"] = Table(12),
            ["LabyrinthCraftOptions"] = Table(12), ["SanctumPersistentEffects"] = Table(12),
        });
        var patch = DatPatchDocument.Parse("""
            {"modId":"test","tables":{
              "Music":{"append":[{"key":"m","fields":{"Id":"Strength1"}}]},
              "GameObjectTasks":{"append":[{"key":"g","fields":{"Id":"Sweep"}}]},
              "LabyrinthCraftOptions":{"append":[{"key":"r","fields":{"Id":"Strength1"}}]},
              "SanctumPersistentEffects":{"append":[
                {"key":"s1","fields":{"Name":"Boon"}},
                {"key":"s2","fields":{"Name":"Boon"}},
                {"key":"s3","fields":{"Name":"ExplicitDup","HASH16":4242}},
                {"key":"s4","fields":{"Name":"ExplicitDup2","HASH16":4242}}]}
            }}
            """);
        var result = DatPatchMerger.Merge(source, [patch], registry);
        Assert.Equal((ushort)22100, result.RowMap.Tables["Music"].Entries["m"].Hash16);
        Assert.Equal(22100, Dat64Table.Parse(result.MergedTables["Music"]).ReadInt32(1, 8));
        Assert.Equal((ushort)36657, result.RowMap.Tables["GameObjectTasks"].Entries["g"].Hash16);
        Assert.Equal(36657, Dat64Table.Parse(result.MergedTables["GameObjectTasks"]).ReadInt32(1, 8));
        Assert.Equal((ushort)22100, result.RowMap.Tables["LabyrinthCraftOptions"].Entries["r"].Hash16);
        Assert.Equal(22100u, Dat64Table.Parse(result.MergedTables["LabyrinthCraftOptions"]).ReadUInt32(1, 8));
        ushort boonHash = PoeHashing.Hash16Content("Boon");
        Assert.Equal(boonHash, result.RowMap.Tables["SanctumPersistentEffects"].Entries["s1"].Hash16);
        Assert.Equal(boonHash, result.RowMap.Tables["SanctumPersistentEffects"].Entries["s2"].Hash16);
        Assert.Equal((ushort)4242, result.RowMap.Tables["SanctumPersistentEffects"].Entries["s4"].Hash16);

        // IncursionRooms is bundled as an offline node table with a verified 3.29.3d layout; verify its u32 HASH16 policy against the real layout.
        var defaultRegistry = Dat64SchemaRegistry.LoadDefault329();
        Dat64TableSchema incursionSchema = defaultRegistry.GetRequiredTable("IncursionRooms");
        var incursionSource = new InMemoryDat64Source(new Dictionary<string, byte[]>
        {
            ["IncursionRooms"] = Table(incursionSchema.RowStride),
        });
        var incursionPatch = DatPatchDocument.Parse("""
            {"modId":"test-incursion","tables":{
              "IncursionRooms":{"append":[{"key":"r","fields":{"Id":"Strength1"}}]}
            }}
            """);
        var incursionResult = DatPatchMerger.Merge(incursionSource, [incursionPatch], defaultRegistry);
        Assert.Equal((ushort)22100, incursionResult.RowMap.Tables["IncursionRooms"].Entries["r"].Hash16);
        Assert.Equal(22100u, Dat64Table.Parse(incursionResult.MergedTables["IncursionRooms"]).ReadUInt32(1, incursionSchema.Hash16Column!.Offset));
    }

    [Fact]
    public void ModifyRecomputesDerivedHashesAndRejectsDuplicateOrInconsistentPolicies()
    {
        var registry = Dat64SchemaRegistry.LoadFromJson("""
            {"tables":[
              {"name":"ClientStrings","columns":[{"name":"Id","type":"string"},{"name":"Text","type":"string"},{"name":"HASH32","type":"u32"}]},
              {"name":"MtxTypes","columns":[{"name":"Id","type":"string"},{"name":"HASH32","type":"u32"}]},
              {"name":"MtxTypeGameSpecific","columns":[{"name":"Type","type":"foreignrow","references":{"table":"MtxTypes"}},{"name":"HASH32","type":"u32"}]},
              {"name":"Pet","columns":[{"name":"Id","type":"string"},{"name":"HASH32","type":"u32"},{"name":"HASH16","type":"u16"}]},
              {"name":"Mods","columns":[{"name":"Id","type":"string"},{"name":"HASH16","type":"u16"},{"name":"HASH32","type":"u32"}]}
            ]}
            """);
        byte[] csStock = Table(20, 2, (b, off) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(off + 16), off == 0 ? 111u : 222u));
        byte[] mtxStock = Table(12, 2, (b, off) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(off + 8), off == 0 ? 1001u : 2002u));
        byte[] gsStock = Table(20, 1, (b, off) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(off + 16), 1001u));
        byte[] petStock = Table(14, 1, (b, off) =>
        {
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(off + 8), 0x00010002u);
            BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(off + 12), PoeHashing.FoldHash16(0x00010002u));
        });
        byte[] modsStock = Table(14, 2, (b, off) =>
        {
            BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(off + 8), off == 0 ? (ushort)10 : (ushort)20);
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(off + 10), off == 0 ? 100u : 200u);
        });
        var source = new InMemoryDat64Source(new Dictionary<string, byte[]>
        {
            ["ClientStrings"] = csStock, ["MtxTypes"] = mtxStock, ["MtxTypeGameSpecific"] = gsStock, ["Pet"] = petStock, ["Mods"] = modsStock,
        });

        // 1. Modifying Id / Type / Pet.HASH32 recomputes dependent hashes and records them in ModifiedRows.
        var okPatch = DatPatchDocument.Parse("""
            {"modId":"test","tables":{
              "ClientStrings":{"modify":[{"rowIndex":0,"fields":{"Id":"RenamedString"}}]},
              "MtxTypeGameSpecific":{"modify":[{"rowIndex":0,"fields":{"Type":1}}]},
              "Pet":{"modify":[{"rowIndex":0,"fields":{"HASH32":1230318748}}]}
            }}
            """);
        var merged = DatPatchMerger.Merge(source, [okPatch], registry);
        Assert.Equal(PoeHashing.Hash32Content("RenamedString"), Dat64Table.Parse(merged.MergedTables["ClientStrings"]).ReadUInt32(0, 16));
        Assert.Contains("HASH32", merged.RowMap.Tables["ClientStrings"].ModifiedRows!.Single().Columns);
        Assert.Equal(2002u, Dat64Table.Parse(merged.MergedTables["MtxTypeGameSpecific"]).ReadUInt32(0, 16));
        Assert.Contains("HASH32", merged.RowMap.Tables["MtxTypeGameSpecific"].ModifiedRows!.Single().Columns);
        Assert.Equal(PoeHashing.FoldHash16(1230318748u), Dat64Table.Parse(merged.MergedTables["Pet"]).ReadUInt16(0, 12));
        Assert.Contains("HASH16", merged.RowMap.Tables["Pet"].ModifiedRows!.Single().Columns);

        // 2. Duplicate HASH16 on stock modify fails loudly.
        var dupModH16 = Patch("Mods", new { modify = new[] { new { rowIndex = 1, fields = new { HASH16 = 10 } } } });
        Assert.Contains("HASH16 collision", Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(source, [dupModH16], registry)).Message);

        // 3. Duplicate explicit ClientStrings.HASH32 on append fails loudly.
        var dupCsH32 = Append("ClientStrings", new { Id = "UniqueId", HASH32 = 111u });
        Assert.Contains("HASH32 collision", Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(source, [dupCsH32], registry)).Message);

        // 4. Explicit Pet mismatched HASH32/HASH16 fails loudly.
        var badPet = Append("Pet", new { Id = "BadPet", HASH32 = 1u, HASH16 = 2 });
        Assert.Contains("FoldHash16", Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(source, [badPet], registry)).Message);

        // 5. Explicit MtxTypeGameSpecific mismatched HASH32 fails loudly.
        var badGs = Append("MtxTypeGameSpecific", new { Type = 1, HASH32 = 9999u });
        Assert.Contains("does not match referenced MtxTypes.HASH32", Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(source, [badGs], registry)).Message);

        // 6. Modify-only on an unconfigured HASH32/HASH16 table allows non-identity edits, rejects identity/hash edits, and rejects appends.
        var customReg = Dat64SchemaRegistry.LoadFromJson("""
            {"tables":[
              {"name":"BuffDefinitions","columns":[{"name":"Id","type":"string"},{"name":"HASH32","type":"u32"},{"name":"MaximumStats","type":"i32"}]},
              {"name":"DropEffects","columns":[{"name":"Id","type":"string"},{"name":"HASH16","type":"u16"},{"name":"Flags","type":"i32"}]}
            ]}
            """);
        var customSrc = new InMemoryDat64Source(new Dictionary<string, byte[]> { ["BuffDefinitions"] = Table(16), ["DropEffects"] = Table(14) });
        var nonIdMod = Patch("BuffDefinitions", new { modify = new[] { new { rowIndex = 0, fields = new { MaximumStats = 5 } } } });
        Assert.Equal(5, Dat64Table.Parse(DatPatchMerger.Merge(customSrc, [nonIdMod], customReg).MergedTables["BuffDefinitions"]).ReadInt32(0, 12));
        var badH32IdMod = Patch("BuffDefinitions", new { modify = new[] { new { rowIndex = 0, fields = new { Id = "Changed" } } } });
        Assert.Contains("No verified HASH32 policy", Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(customSrc, [badH32IdMod], customReg)).Message);
        var badH16Mod = Patch("DropEffects", new { modify = new[] { new { rowIndex = 0, fields = new { HASH16 = 42 } } } });
        Assert.Contains("No verified HASH16 policy", Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(customSrc, [badH16Mod], customReg)).Message);
        var badH16Append = Append("DropEffects", new { Id = "X", HASH16 = 42 });
        Assert.Contains("No verified HASH16 policy", Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(customSrc, [badH16Append], customReg)).Message);

        // 7. Renaming MtxTypes.Id without updating referencing MtxTypeGameSpecific rows (stock or cross-mod) is rejected; updating both succeeds.
        var staleMtxMod = Patch("MtxTypes", new { modify = new[] { new { rowIndex = 0, fields = new { Id = "RenamedMtx0" } } } });
        Assert.Contains("leaves MtxTypeGameSpecific[0].HASH32", Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(source, [staleMtxMod], registry)).Message);
        var crossModA = Patch("MtxTypeGameSpecific", new { modify = new[] { new { rowIndex = 0, fields = new { Type = 1 } } } }, mod: "mod-a");
        var crossModB = Patch("MtxTypes", new { modify = new[] { new { rowIndex = 1, fields = new { Id = "RenamedMtx1" } } } }, mod: "mod-b");
        Assert.Contains("does not match referenced MtxTypes[1].HASH32", Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(source, [crossModA, crossModB], registry)).Message);
        uint renamedHash = PoeHashing.Hash32Seed0("RenamedMtx0");
        var coherentMtx = DatPatchDocument.Parse(JsonSerializer.Serialize(new
        {
            modId = "coherent",
            tables = new Dictionary<string, object>
            {
                ["MtxTypes"] = new { modify = new[] { new { rowIndex = 0, fields = new { Id = "RenamedMtx0" } } } },
                ["MtxTypeGameSpecific"] = new { modify = new[] { new { rowIndex = 0, fields = new { HASH32 = renamedHash } } } },
            },
        }));
        var coherentRes = DatPatchMerger.Merge(source, [coherentMtx], registry);
        Assert.Equal(renamedHash, Dat64Table.Parse(coherentRes.MergedTables["MtxTypeGameSpecific"]).ReadUInt32(0, 16));

        // 7b. Restoring a modified MtxTypes.HASH32 back to stock after an earlier mod copied the temporary value fails loudly.
        var restoreModA = DatPatchDocument.Parse(JsonSerializer.Serialize(new
        {
            modId = "mod-a",
            tables = new Dictionary<string, object>
            {
                ["MtxTypes"] = new { modify = new[] { new { rowIndex = 1, fields = new { HASH32 = 3003u } } } },
                ["MtxTypeGameSpecific"] = new { modify = new[] { new { rowIndex = 0, fields = new { Type = 1 } } } },
            },
        }));
        var restoreModB = Patch("MtxTypes", new { modify = new[] { new { rowIndex = 1, fields = new { HASH32 = 2002u } } } }, mod: "mod-b");
        Assert.Contains("does not match referenced MtxTypes[1].HASH32", Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(source, [restoreModA, restoreModB], registry)).Message);

        // 7c. Modifying MtxTypeGameSpecific.Type to a forward-appended MtxTypes row resolves HASH32 automatically and rejects wrong explicit HASH32.
        var forwardAuto = DatPatchDocument.Parse(JsonSerializer.Serialize(new
        {
            modId = "fwd-auto",
            tables = new Dictionary<string, object>
            {
                ["MtxTypes"] = new { append = new[] { new { key = "new_mtx", fields = new { Id = "ForwardAppendedMtx" } } } },
                ["MtxTypeGameSpecific"] = new { modify = new[] { new { rowIndex = 0, fields = new { Type = "$ref:MtxTypes:new_mtx" } } } },
            },
        }));
        var forwardRes = DatPatchMerger.Merge(source, [forwardAuto], registry);
        uint expectedFwdHash = PoeHashing.Hash32Seed0("ForwardAppendedMtx");
        Assert.Equal(expectedFwdHash, Dat64Table.Parse(forwardRes.MergedTables["MtxTypeGameSpecific"]).ReadUInt32(0, 16));
        Assert.Contains("HASH32", forwardRes.RowMap.Tables["MtxTypeGameSpecific"].ModifiedRows!.Single().Columns);

        var forwardBadExplicit = DatPatchDocument.Parse(JsonSerializer.Serialize(new
        {
            modId = "fwd-bad",
            tables = new Dictionary<string, object>
            {
                ["MtxTypes"] = new { append = new[] { new { key = "new_mtx", fields = new { Id = "ForwardAppendedMtx" } } } },
                ["MtxTypeGameSpecific"] = new { modify = new[] { new { rowIndex = 0, fields = new { Type = "$ref:MtxTypes:new_mtx", HASH32 = 9999u } } } },
            },
        }));
        Assert.Contains("does not match referenced MtxTypes[2].HASH32", Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(source, [forwardBadExplicit], registry)).Message);

        // 7d. Full bundled 3.29 MTX schema forward-reference modify + append.
        var fullMtx = Default.GetRequiredTable("MtxTypes");
        var fullGs = Default.GetRequiredTable("MtxTypeGameSpecific");
        var fullMtxSrc = new InMemoryDat64Source(new Dictionary<string, byte[]>
        {
            ["MtxTypes"] = Table(fullMtx.RowStride, 1),
            ["MtxTypeGameSpecific"] = Table(fullGs.RowStride, 1),
        });
        var fullFwd = DatPatchDocument.Parse(JsonSerializer.Serialize(new
        {
            modId = "fwd-full",
            tables = new Dictionary<string, object>
            {
                ["MtxTypes"] = new { append = new[] { new { key = "new_mtx", fields = new { Id = "FullSchemaMtx", __col18 = "FullMtxShort" } } } },
                ["MtxTypeGameSpecific"] = new { modify = new[] { new { rowIndex = 0, fields = new { Type = "$ref:MtxTypes:new_mtx" } } } },
            },
        }));
        var fullFwdRes = DatPatchMerger.Merge(fullMtxSrc, [fullFwd]);
        Assert.Equal(PoeHashing.Hash32Seed0("FullSchemaMtx"), Dat64Table.Parse(fullFwdRes.MergedTables["MtxTypeGameSpecific"]).ReadUInt32(0, fullGs.Hash32Column!.Offset));

        // 8. Renaming Mods.Id recomputes HASH32 while preserving historical stock HASH16.
        var modRename = Patch("Mods", new { modify = new[] { new { rowIndex = 0, fields = new { Id = "RenamedMod0" } } } });
        var renamedMods = Dat64Table.Parse(DatPatchMerger.Merge(source, [modRename], registry).MergedTables["Mods"]);
        Assert.Equal((ushort)10, renamedMods.ReadUInt16(0, 8));
        Assert.Equal(PoeHashing.Hash32Content("RenamedMod0"), renamedMods.ReadUInt32(0, 10));
    }

    [Fact]
    public void SpacedLanguageFoldersSyncWhileBalanceAndArchiveRootSubdirsAreIgnored()
    {
        const string name = "ClientStrings";
        var registry = Dat64SchemaRegistry.LoadFromJson("""
            {"tables":[{"name":"ClientStrings","columns":[{"name":"Id","type":"string"},{"name":"Text","type":"string"},{"name":"HASH32","type":"u32"}]}]}
            """);
        byte[] stock = Table(20);
        var source = new InMemoryDat64Source(new Dictionary<string, byte[]>
        {
            ["Data/ClientStrings.datc64"] = stock,
            ["data/traditional chinese/clientstrings.datc64"] = stock,
            ["data/traditional chinese/clientstrings.datcl64"] = stock,
            ["data/balance/clientstrings.datc64"] = stock,
        });
        var merged = DatPatchMerger.Merge(source, [Append(name, new { Id = "NewId", Text = "Hello" })], registry);
        Assert.Contains("Data/traditional chinese/clientstrings.datc64", merged.GeneratedOverlays.Keys);
        Assert.Contains("Data/traditional chinese/clientstrings.datcl64", merged.GeneratedOverlays.Keys);
        Assert.DoesNotContain(merged.GeneratedOverlays.Keys, k => k.Contains("balance", StringComparison.OrdinalIgnoreCase));

        // Client root containing a Content.ggpk without loose Data/ must not treat arbitrary client subfolders as locales.
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            byte[] emptyGgpk = [12, 0, 0, 0, (byte)'G', (byte)'G', (byte)'P', (byte)'K', 4, 0, 0, 0];
            File.WriteAllBytes(Path.Combine(root, "Content.ggpk"), emptyGgpk);
            Directory.CreateDirectory(Path.Combine(root, "Backup"));
            File.WriteAllBytes(Path.Combine(root, "Backup", "ClientStrings.datc64"), stock);
            using (var archiveOnly = new DirectoryDat64Source(root))
            {
                Assert.Empty(archiveOnly.ReadLocalizedSiblings(name));
            }
            Directory.CreateDirectory(Path.Combine(root, "Data", "Traditional Chinese"));
            File.WriteAllBytes(Path.Combine(root, "Data", "ClientStrings.datc64"), stock);
            File.WriteAllBytes(Path.Combine(root, "Data", "Traditional Chinese", "ClientStrings.datc64"), stock);
            using var dirSource = new DirectoryDat64Source(root);
            var disk = DatPatchMerger.Merge(dirSource, [Append(name, new { Id = "NewId", Text = "Hello" })], registry);
            Assert.Contains("Data/Traditional Chinese/ClientStrings.datc64", disk.GeneratedOverlays.Keys);
            Assert.DoesNotContain(disk.GeneratedOverlays.Keys, k => k.Contains("Backup", StringComparison.OrdinalIgnoreCase));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void ForwardLookupCanonicalizesHexDefaultsAndEscapedWhitespaceAndCompanionArraysAreChecked()
    {
        var registry = Dat64SchemaRegistry.LoadFromJson("""
            {"tables":[
              {"name":"Tags","columns":[{"name":"Id","type":"string"}]},
              {"name":"ProjectilesArtVariations","columns":[{"name":"Id","type":"string"},{"name":"Variant","type":"i32"}]},
              {"name":"BuffDefinitions","columns":[{"name":"HexMatch","type":"i32"},{"name":"DefaultMatch","type":"i32"},{"name":"SpaceMatch","type":"i32"}]}
            ]}
            """);
        var source = new InMemoryDat64Source(new Dictionary<string, byte[]>
        {
            ["Tags"] = Table(8), ["ProjectilesArtVariations"] = Table(12), ["BuffDefinitions"] = Table(12),
        });
        var patch = DatPatchDocument.Parse("""
            {"modId":"test","tables":{
              "Tags":{"append":[{"key":"t","fields":{"Id":"Trailing "}}]},
              "ProjectilesArtVariations":{"append":[
                {"key":"hex","fields":{"Id":"same","Variant":"0x65"}},
                {"key":"def","fields":{"Id":"zero"}}]},
              "BuffDefinitions":{"append":[{"key":"b","fields":{
                "HexMatch":"$lookup:ProjectilesArtVariations:Id=same&Variant=101",
                "DefaultMatch":"$lookup:ProjectilesArtVariations:Id=zero&Variant=0",
                "SpaceMatch":"$lookup:Tags:Id=Trailing\\ "}}]}
            }}
            """);
        var defs = Dat64Table.Parse(DatPatchMerger.Merge(source, [patch], registry).MergedTables["BuffDefinitions"]);
        Assert.Equal(1, defs.ReadInt32(1, 0));
        Assert.Equal(2, defs.ReadInt32(1, 4));
        Assert.Equal(1, defs.ReadInt32(1, 8));

        // Companion array checks on GrantedEffectStatSetsPerLevel (FloatStatsValues, InterpolationBases, StatInterpolations sum).
        const string ssName = "GrantedEffectStatSetsPerLevel";
        var ssStock = Source(ssName, Table(Default.GetRequiredTable(ssName).RowStride));
        var badFsv = Append(ssName, new { StatSet = 1, GemLevel = 2, FloatStats = (int[])[0], BaseResolvedValues = (float[])[1f], FloatStatsValues = Array.Empty<int>(), InterpolationBases = (int[])[0], StatInterpolations = (int[])[1] });
        Assert.Contains("FloatStatsValues", Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(ssStock, [badFsv])).Message);
        var badInterp = Append(ssName, new { StatSet = 1, GemLevel = 2, FloatStats = (int[])[0], BaseResolvedValues = (float[])[1f], FloatStatsValues = (int[])[1], InterpolationBases = (int[])[0], AdditionalStats = (int[])[1], AdditionalStatsValues = (int[])[2], StatInterpolations = (int[])[1] });
        Assert.Contains("StatInterpolations", Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(ssStock, [badInterp])).Message);

        // Sentinel-overlap check (< 8) in VerifyNoPointerArrayAliasing.
        var arrSchema = Dat64SchemaRegistry.LoadFromJson("""{"tables":[{"name":"Test","columns":[{"type":"i32","array":true}]}]}""").GetRequiredTable("Test");
        byte[] fixedRows = new byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(fixedRows, 1);
        BinaryPrimitives.WriteUInt64LittleEndian(fixedRows.AsSpan(8), 4);
        byte[] varSec = new byte[24];
        BinaryPrimitives.WriteUInt64LittleEndian(varSec, Dat64Table.Sentinel);
        Assert.Throws<InvalidDataException>(() => DatPatchMerger.VerifyNoPointerArrayAliasing(arrSchema, new Dat64Table(1, 16, fixedRows, varSec), 0));
    }

    [Fact]
    public void DeadStatWithoutColumnOverridesOmitsEmptyModifiedRowEntry()
    {
        var statsSchema = Default.GetRequiredTable("Stats");
        byte[] stockStats = Table(statsSchema.RowStride, 100);
        var patch = DatPatchDocument.Parse("""
            {"modId":"dead-stat-test","allocateDeadStat":[{"key":"no_override_stat","preferredSlot":99}]}
            """);
        var merged = DatPatchMerger.Merge(Source("Stats", stockStats), [patch]);
        Assert.Equal(99, merged.RowMap.Tables["Stats"].Entries["no_override_stat"].RowIndex);
        Assert.Empty(merged.RowMap.Tables["Stats"].ModifiedRows!);
        Assert.NotNull(merged.RowMap.GameplayDigest);
    }
}
