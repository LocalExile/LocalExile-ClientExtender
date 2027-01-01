using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using LocalExile.Client.AssetPipeline.Dat64;
using Xunit;

namespace LocalExile.Client.AssetPipeline.Tests;

public sealed class DatPatchMergerTests
{
    [Fact]
    public void Parse_ReferenceOnlyTablesAreReadOnly()
    {
        var error = Assert.Throws<InvalidDataException>(() => DatPatchDocument.Parse("""
            {"modId":"test","tables":{"PassiveSkillOverrideTypes":{"modify":[{"rowIndex":0,"fields":{"Id":"x"}}]}}}
            """));
        Assert.Contains("read-only", error.Message);

        var villageError = Assert.Throws<InvalidDataException>(() => DatPatchDocument.Parse("""
            {"modId":"test","tables":{"VillageBaseStats":{"modify":[{"rowIndex":0,"fields":{"Id":"x"}}]}}}
            """));
        Assert.Contains("read-only", villageError.Message);
    }

    [Fact]
    public void Merge_PassiveSkillsRejectsColumnAliasesForOneField()
    {
        var source = StockWithIdentity("PassiveSkills", 354, 48, 25, wide: false);
        var patch = ParseIdentityPatch("PassiveSkills", "first", ",\"PassiveSkillGraphId\":26,\"@48\":27");

        var error = Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(source, [patch]));
        Assert.Contains("specified more than once", error.Message);
    }

    [Fact]
    public void Parse_RejectsRepeatedJsonFieldOnNodeTable()
    {
        var error = Assert.Throws<InvalidDataException>(() =>
            ParseIdentityPatch("PassiveSkills", "first", ",\"PassiveSkillGraphId\":26,\"PassiveSkillGraphId\":27"));
        Assert.Contains("Duplicate property", error.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Merge_RejectsCaseAmbiguousStockIdsButAcceptsRowIndices(bool reverse)
    {
        using var variable = new MemoryStream();
        WriteSentinel(variable);
        ulong upper = AppendStr(variable, "North");
        ulong lower = AppendStr(variable, "north");
        var pins = new byte[280];
        BinaryPrimitives.WriteUInt64LittleEndian(pins, reverse ? lower : upper);
        BinaryPrimitives.WriteUInt64LittleEndian(pins.AsSpan(140), reverse ? upper : lower);
        var source = new InMemoryDat64Source(new Dictionary<string, byte[]>
        {
            ["MapConnections"] = new Dat64Table(1, 120, new byte[120], variable.ToArray()).Serialize(),
            ["MapPins"] = new Dat64Table(2, 140, pins, variable.ToArray()).Serialize(),
        });

        static DatPatchDocument Edge(string firstPin) => DatPatchDocument.Parse($$$"""
            {"modId":"test","tables":{"MapConnections":{"append":[{"key":"edge",
            "fields":{"MapPinsKey0":{{{firstPin}}},"MapPinsKey1":1}}]} } }
            """);
        var lookupError = Assert.Throws<InvalidOperationException>(() =>
            DatPatchMerger.Merge(source, [Edge("\"$lookup:MapPins:north\"")]));
        var clone = DatPatchDocument.Parse("""
            {"modId":"test","tables":{"MapPins":{"append":[{"key":"new","cloneFromId":"north",
            "fields":{"Id":"new"}}]}}}
            """);
        var cloneError = Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(source, [clone]));
        Assert.Contains("Ambiguous stock ID 'north' in 'MapPins'", lookupError.Message);
        Assert.Equal(lookupError.Message, cloneError.Message);
        Assert.Contains("MapConnections", DatPatchMerger.Merge(source, [Edge("0")]).MergedTables.Keys);
    }

    [Theory]
    [InlineData("""{"modId":"test","tables":{"PassiveSkills":{"append":[{"key":"node","fields":{"Name":"\uD800"}}]}}}""")]
    [InlineData("""{"modId":"test","tables":{"PassiveSkills":{},"passiveskills":{}}}""")]
    [InlineData("""{"modId":"test","tables":{"PassiveSkills":{"append":[{"key":"node","arrayOps":{"Stats":{"setIndex":{"0":1,"00":2}}}}]}}}""")]
    [InlineData("""{"modId":"test","tables":{"PassiveSkills":{}},"allocateDeadStat":[null]}""")]
    [InlineData("""{"modId":"test","MODID":"override","tables":{"PassiveSkills":{}}}""")]
    [InlineData("""{"modId":"test","tables":{"PassiveSkills":{},"BaseItemTypes":{"modify":[{"rowIndex":0,"fields":{"\uD800":1}}]}}}""")]
    public void Parse_RejectsAmbiguousOrMalformedPatch(string json)
    {
        Assert.Throws<InvalidDataException>(() => DatPatchDocument.Parse(json));
    }

    [Fact]
    public void LoadStandaloneMergeInput_RejectsMalformedUtf8InsteadOfRepairingThePatch()
    {
        string path = Path.GetTempFileName();
        try
        {
            byte[] prefix = Encoding.UTF8.GetBytes("""{"modId":"test-""");
            File.WriteAllBytes(path, [.. prefix, 0xFF, (byte)'"', (byte)'}']);
            Assert.Contains("malformed text encoding", Assert.Throws<InvalidDataException>(() => DatPatchDocument.LoadStandaloneMergeInput(path)).Message);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Merge_RejectsUnterminatedStockNodeId()
    {
        const string name = "PassiveSkillMasteryGroups";
        var schema = Dat64SchemaRegistry.LoadDefault329().GetRequiredTable(name);
        using var variable = new MemoryStream();
        WriteSentinel(variable);
        var row = new byte[schema.RowStride];
        BinaryPrimitives.WriteUInt64LittleEndian(row, (ulong)variable.Length);
        variable.Write(Encoding.Unicode.GetBytes("stock"));
        var source = new InMemoryDat64Source(new Dictionary<string, byte[]>
        {
            [name] = new Dat64Table(1, schema.RowStride, row, variable.ToArray()).Serialize(),
        });

        var error = Assert.Throws<InvalidDataException>(() => DatPatchMerger.Merge(source, [ParseIdentityPatch(name, "new", "")]));
        Assert.Contains("Unterminated stock DAT string", error.Message);
    }

    [Fact]
    public void LoadStandaloneMergeInput_RejectsOversizePatchBeforeParsing()
    {
        string path = Path.GetTempFileName();
        try
        {
            using (FileStream file = File.OpenWrite(path))
            {
                file.SetLength(64 * 1024 * 1024 + 1);
            }

            var error = Assert.Throws<InvalidDataException>(() => DatPatchDocument.LoadStandaloneMergeInput(path));
            Assert.Contains("64 MiB", error.Message);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Merge_RejectsNodeSchemaWithSameStrideAndChangedLayout()
    {
        var baseline = Dat64SchemaRegistry.LoadDefault329();
        var table = baseline.GetRequiredTable("PassiveSkillOverrides");
        var source = StockWithIdentity(table.Name, table.RowStride, table.Hash16Column!.Offset, 25, wide: true);
        var patch = ParseIdentityPatch(table.Name, "test", "");
        var schemas = new Dictionary<string, Dat64TableSchema>(baseline.Tables, StringComparer.OrdinalIgnoreCase);
        var custom = new Dat64SchemaRegistry(schemas);
        Assert.Contains(table.Name, DatPatchMerger.Merge(source, [patch], custom).MergedTables.Keys);

        var columns = table.Columns.ToArray();
        columns[0] = columns[0] with { Offset = 1 };
        schemas[table.Name] = new Dat64TableSchema(table.Name, table.ValidFor, columns);
        Assert.Equal(table.RowStride, schemas[table.Name].RowStride);
        var error = Assert.Throws<InvalidOperationException>(() =>
            DatPatchMerger.Merge(source, [patch], new Dat64SchemaRegistry(schemas)));
        Assert.Contains("must match the bundled 3.29.3d node layout", error.Message);
    }

    [Theory]
    [InlineData(true, 1UL, 8UL)]
    [InlineData(false, 1UL, 8UL)]
    [InlineData(true, ulong.MaxValue, 0UL)]
    [InlineData(false, 1UL, ulong.MaxValue)]
    [InlineData(true, 1UL, 0UL)]
    [InlineData(false, 1UL, 0UL)]
    public void Merge_RejectsMalformedStockArrayBeforeCloneOrModify(bool clone, ulong count, ulong offset)
    {
        const string tableName = "PassiveSkillMasteryGroups";
        var table = Dat64SchemaRegistry.LoadDefault329().GetRequiredTable(tableName);
        using var variable = new MemoryStream();
        WriteSentinel(variable);
        var row = new byte[table.RowStride];
        BinaryPrimitives.WriteUInt64LittleEndian(row, AppendStr(variable, ""));
        if (offset == 0 && count == 1)
        {
            variable.Write(new byte[16]); // In bounds, so only the sentinel overlap can reject it.
        }

        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(8), count);
        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(16), offset);
        var source = new InMemoryDat64Source(new Dictionary<string, byte[]>
        {
            [tableName] = new Dat64Table(1, table.RowStride, row, variable.ToArray()).Serialize(),
        });
        var patch = clone
            ? ParseIdentityPatch(tableName, "added", "")
            : DatPatchDocument.Parse("""
                {"modId":"test","tables":{"PassiveSkillMasteryGroups":{"modify":[{"rowIndex":0,"fields":{"Id":"renamed"}}]}}}
                """);

        var error = Assert.Throws<InvalidDataException>(() => DatPatchMerger.Merge(source, [patch]));
        Assert.Contains("MasteryEffects row 0 has an array outside", error.Message);
    }

    [Fact]
    public void Parse_KeepsLegacyDuplicateBehaviorAndAcceptsValidSurrogatePairs()
    {
        DatPatchDocument patch = DatPatchDocument.Parse("""
            {"modId":"test","tables":{"BaseItemTypes":{"append":[{"key":"item","fields":{"Name":"old","Name":"new"},
            "arrayOps":{"TagsKeys":null}}]}}}
            """);

        Assert.Equal("new", patch.Tables["BaseItemTypes"].Append[0].Fields["Name"].GetString());
        Assert.Null(patch.Tables["BaseItemTypes"].Append[0].ArrayOps["TagsKeys"]);
        var node = DatPatchDocument.Parse("""
            {"modId":"test","tables":{"PassiveSkills":{"append":[{"key":"node","fields":{"Name":"\uD83C\uDF33"}}]}}}
            """);
        Assert.Equal("🌳", node.Tables["PassiveSkills"].Append[0].Fields["Name"].GetString());
    }

    [Theory]
    [InlineData("fields")]
    [InlineData("arrayOps")]
    public void Parse_RejectsNullAppendCollections(string property)
    {
        var error = Assert.Throws<InvalidDataException>(() => DatPatchDocument.Parse($$$"""
            {"modId":"test","tables":{"PassiveSkills":{"append":[{"key":"node","{{{property}}}":null}] } } }
            """));
        Assert.Contains("PassiveSkills", error.Message);
    }

    [Fact]
    public void Merge_RejectsChangingStockMasteryWireHash()
    {
        var registry = Dat64SchemaRegistry.LoadDefault329();
        var schema = registry.GetRequiredTable("PassiveSkillMasteryEffects");
        var source = StockWithIdentity(schema.Name, schema.RowStride, schema.Hash16Column!.Offset, 25, wide: false);
        var patch = DatPatchDocument.Parse("""
            {"modId":"test","tables":{"PassiveSkillMasteryEffects":{"modify":[{"rowIndex":0,"fields":{"HASH16":26}}]}}}
            """);

        var error = Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(source, [patch], registry));
        Assert.Contains("cannot modify the identity", error.Message);
    }

    [Theory]
    [InlineData("", null, false)]
    [InlineData(",\"PassiveSkillGraphId\":25", null, false)]
    [InlineData(",\"PassiveSkillGraphId\":0", null, false)]
    [InlineData(",\"PassiveSkillGraphId\":-1", null, false)]
    [InlineData(",\"PassiveSkillGraphId\":65536", null, false)]
    [InlineData(",\"PassiveSkillGraphId\":65535", 65535, false)]
    [InlineData(",\"PassiveSkillGraphId\":65535", 42, true)]
    public void Merge_PassiveSkillsRequiresExplicitUniqueGraphId(string fields, int? secondId, bool valid)
    {
        var source = StockWithIdentity("PassiveSkills", 354, 48, 25, wide: false);
        var first = ParseIdentityPatch("PassiveSkills", "first", fields);
        DatPatchDocument[] patches = secondId is int id
            ? [first, ParseIdentityPatch("PassiveSkills", "second", $",\"PassiveSkillGraphId\":{id}")]
            : [first];
        var schema = Dat64SchemaRegistry.LoadDefault329();

        if (!valid)
        {
            var error = Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(source, patches, schema));
            Assert.Contains("PassiveSkills.PassiveSkillGraphId", error.Message);
            return;
        }

        var table = Dat64Table.Parse(DatPatchMerger.Merge(source, patches, schema).MergedTables["PassiveSkills"]);
        Assert.Equal(ushort.MaxValue, table.ReadUInt16(1, 48));
        Assert.Equal((ushort)42, table.ReadUInt16(2, 48));
    }

    [Theory]
    [InlineData("", true)]
    [InlineData(",\"HASH16\":25", false)]
    [InlineData(",\"HASH16\":-1", false)]
    [InlineData(",\"HASH16\":65536", false)]
    public void Merge_PassiveSkillOverridesUses16BitHashInFourBytes(string fields, bool valid)
    {
        const string tableName = "PassiveSkillOverrides";
        var source = StockWithIdentity(tableName, 156, 56, 25, wide: true);
        var patch = ParseIdentityPatch(tableName, "test", fields);
        var schema = Dat64SchemaRegistry.LoadDefault329();

        if (!valid)
        {
            var error = Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(source, [patch], schema));
            Assert.Contains($"{tableName}.HASH16", error.Message);
            return;
        }

        var table = Dat64Table.Parse(DatPatchMerger.Merge(source, [patch], schema).MergedTables[tableName]);
        int hash = table.ReadInt32(1, 56);
        Assert.InRange(hash, 1, ushort.MaxValue);
        Assert.NotEqual(25, hash);
    }

    [Theory]
    [InlineData("0", 0)]
    [InlineData("\"$lookup:MapPins:stock\"", 0)]
    [InlineData("1", null)]
    [InlineData("9223372036854775807", null)]
    [InlineData("9223372036854775808", null, "requires an integer row index")]
    [InlineData("1.5", null, "requires an integer row index")]
    [InlineData("-1", null)]
    [InlineData("null", null)]
    [InlineData("\"$ref:MapPins:pin\"", 1)]
    [InlineData(null, null)]
    public void Merge_MapConnectionsChecksStockRowIndicesAndResolvesModPins(string? target, int? row, string diagnostic = "")
    {
        using var variable = new MemoryStream();
        WriteSentinel(variable);
        ulong stockId = AppendStr(variable, "stock");
        var pin = new byte[140];
        BinaryPrimitives.WriteUInt64LittleEndian(pin, stockId);
        var edge = new byte[120];
        BinaryPrimitives.WriteUInt64LittleEndian(edge, 1);
        var source = new InMemoryDat64Source(new Dictionary<string, byte[]>
        {
            ["MapConnections"] = new Dat64Table(1, 120, edge, variable.ToArray()).Serialize(),
            ["MapPins"] = new Dat64Table(1, 140, pin, variable.ToArray()).Serialize(),
        });
        string fields = target is null
            ? "\"cloneFromRow\":0"
            : $$""" "fields": { "MapPinsKey0": {{target}}, "MapPinsKey1": 0 } """;
        var patch = DatPatchDocument.Parse($$$"""
            { "schemaVersion": 1, "modId": "test", "tables": {
                "MapConnections": { "append": [
                    { "key": "edge", {{{fields}}} }
                ] },
                "MapPins": { "append": [ { "key": "pin", "fields": { "Id": "pin" } } ] }
            } }
            """);
        var schema = Dat64SchemaRegistry.LoadDefault329();

        if (row is null)
        {
            var error = Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(source, [patch], schema));
            Assert.Contains(diagnostic.Length != 0 ? diagnostic :
                target == "null" ? "must reference a map pin" : "Invalid stock row index", error.Message);
            return;
        }

        var table = Dat64Table.Parse(DatPatchMerger.Merge(source, [patch], schema).MergedTables["MapConnections"]);
        Assert.Equal((ulong)row.Value, table.ReadUInt64(1, 0));
    }

    [Theory]
    [InlineData("0", "Invalid stock row index", false)]
    [InlineData("\"$lookup:MapPins:stock\"", "stride", false)]
    [InlineData("0", "Invalid stock row index", true)]
    public void Merge_MapConnectionsRejectsWrongStockPinStride(string endpoint, string diagnostic, bool schemaOmitsPins)
    {
        using var variable = new MemoryStream();
        WriteSentinel(variable);
        var pin = new byte[141];
        BinaryPrimitives.WriteUInt64LittleEndian(pin, AppendStr(variable, "stock"));
        var source = new InMemoryDat64Source(new Dictionary<string, byte[]>
        {
            ["MapConnections"] = new Dat64Table(1, 120, new byte[120], variable.ToArray()).Serialize(),
            ["MapPins"] = new Dat64Table(1, 141, pin, variable.ToArray()).Serialize(),
        });
        var patch = DatPatchDocument.Parse($$$"""
            {"modId":"test","tables":{"MapConnections":{"append":[{"key":"edge",
            "fields":{"MapPinsKey0":{{{endpoint}}},"MapPinsKey1":0}}]} } }
            """);

        var bundled = Dat64SchemaRegistry.LoadDefault329();
        var registry = schemaOmitsPins
            ? new Dat64SchemaRegistry(new Dictionary<string, Dat64TableSchema>(StringComparer.OrdinalIgnoreCase)
            {
                ["MapConnections"] = bundled.GetRequiredTable("MapConnections"),
            })
            : bundled;

        var error = Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(source, [patch], registry));
        Assert.Contains("MapPins", error.Message);
        Assert.Contains(diagnostic, error.Message);
    }

    [Theory]
    [InlineData(""" "fields":{"Id":"mod","StatValues":{"appendItems":[2147483648]}} """)]
    [InlineData(""" "fields":{"Id":"mod"},"arrayOps":{"StatValues":{"appendItems":[2147483648]}} """)]
    public void Merge_ReportsNodeArrayOverflowAsInvalidPatch(string payload)
    {
        var schema = Dat64SchemaRegistry.LoadDefault329().GetRequiredTable("PassiveSkillOverrides");
        var source = StockWithIdentity(schema.Name, schema.RowStride, schema.Hash16Column!.Offset, 25, wide: true);
        var patch = DatPatchDocument.Parse($$$"""
            {"modId":"test","tables":{"PassiveSkillOverrides":{"append":[{"key":"node",{{{payload}}}}]} } }
            """);

        var error = Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(source, [patch]));
        Assert.Contains("PassiveSkillOverrides.StatValues", error.Message);
    }

    [Fact]
    public void Merge_RejectsRepeatedEditsToOneNodeArray()
    {
        var schema = Dat64SchemaRegistry.LoadDefault329().GetRequiredTable("PassiveSkillOverrides");
        var source = StockWithIdentity(schema.Name, schema.RowStride, schema.Hash16Column!.Offset, 25, wide: true);
        var patch = DatPatchDocument.Parse("""
            {"modId":"test","tables":{"PassiveSkillOverrides":{"modify":[
              {"rowIndex":0,"arrayOps":{"StatValues":{"appendItems":[1]}}},
              {"rowIndex":0,"arrayOps":{"StatValues":{"appendItems":[2]}}}
            ]}}}
            """);

        var error = Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(source, [patch]));
        Assert.Contains("Node column conflict", error.Message);
    }

    [Fact]
    public void Merge_RejectsInvalidInheritedMasteryEffect()
    {
        var registry = Dat64SchemaRegistry.LoadDefault329();
        var group = registry.GetRequiredTable("PassiveSkillMasteryGroups");
        var effect = registry.GetRequiredTable("PassiveSkillMasteryEffects");
        using var variable = new MemoryStream();
        WriteSentinel(variable);
        var groupPatcher = new Dat64TablePatcher(new Dat64Table(0, group.RowStride, [], variable.ToArray()));
        byte[] groupRow = groupPatcher.CreateBlankRow(group);
        groupPatcher.SetForeignRowArray(groupRow, 8, [1]);
        groupPatcher.AppendRow(groupRow);
        var effectPatcher = new Dat64TablePatcher(new Dat64Table(0, effect.RowStride, [], variable.ToArray()));
        effectPatcher.AppendRow(effectPatcher.CreateBlankRow(effect));
        var source = new InMemoryDat64Source(new Dictionary<string, byte[]>
        {
            [group.Name] = groupPatcher.BuildAndVerify().Serialize(),
            [effect.Name] = effectPatcher.BuildAndVerify().Serialize(),
        });
        var appendEffect = DatPatchDocument.Parse("""
            { "modId": "effect-mod", "tables": {
                "PassiveSkillMasteryEffects": { "append": [{ "key": "effect", "fields": { "Id": "NewEffect" } }] }
            } }
            """);
        var inherited = ParseIdentityPatch(group.Name, "new-group", "");
        var error = Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(source, [inherited]));
        Assert.Contains("PassiveSkillMasteryGroups.MasteryEffects", error.Message);
        error = Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(source, [inherited, appendEffect]));
        Assert.Contains("PassiveSkillMasteryGroups.MasteryEffects", error.Message);

        var explicitLink = DatPatchDocument.Parse("""
            { "modId": "group-mod", "depends": ["effect-mod"], "tables": {
                "PassiveSkillMasteryGroups": { "append": [{ "key": "group", "cloneFromRow": 0,
                    "fields": { "Id": "NewGroup", "MasteryEffects": ["$ref:PassiveSkillMasteryEffects:effect"] } }] }
            } }
            """);
        var mergedGroup = DatPatchMerger.Merge(source, [explicitLink, appendEffect]).MergedTables[group.Name];
        Assert.Equal([1UL], Dat64Table.Parse(mergedGroup).ReadForeignRowArray(1, 8));
    }

    [Theory]
    [InlineData("data/./passiveskilloverrides.datc64")]
    [InlineData("CONTENT-ROW-MAP.JSON")]
    [InlineData(".OFFLINE-NODE-DAT")]
    [InlineData("Metadata/StatDescriptions/./sample.txt")]
    public void Merge_RejectsAnOverlayThatAliasesNodeOutput(string outputPath)
    {
        var schema = Dat64SchemaRegistry.LoadDefault329().GetRequiredTable("PassiveSkillOverrides");
        var source = StockWithIdentity(schema.Name, schema.RowStride, schema.Hash16Column!.Offset, 25, wide: true);
        var patch = DatPatchDocument.Parse($$$"""
            {
                "modId": "test",
                "tables": { "PassiveSkillOverrides": { "append": [{ "key": "node", "fields": { "Id": "NewNode" } }] } },
                "statDescriptions": [{
                    "outputPath": "{{{outputPath}}}", "stats": ["test_stat"],
                    "description": { "variants": [{ "condition": "#", "text": "Test {0}" }] }
                }]
            }
            """);

        Assert.Contains(outputPath, Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(source, [patch])).Message);
    }

    [Theory]
    [InlineData(".offline-node-dat")]
    [InlineData("/.OFFLINE-NODE-DAT")]
    [InlineData(".offline-node-dat. ")]
    [InlineData("./.offline-node-dat")]
    [InlineData("Metadata\\.offline-node-dat./stats.txt")]
    public void Merge_RejectsALegacyOverlayNamedLikeTheOfflineMarker(string outputPath)
    {
        // Such a file in .merged-cache makes the host and shim refuse every mod's merged content.
        var patch = DatPatchDocument.Parse($$$"""
            {
                "modId": "test",
                "statDescriptions": [{
                    "outputPath": {{{System.Text.Json.JsonSerializer.Serialize(outputPath)}}}, "stats": ["test_stat"],
                    "description": { "variants": [{ "condition": "#", "text": "Test {0}" }] }
                }]
            }
            """);
        var source = new InMemoryDat64Source(new Dictionary<string, byte[]>());

        Assert.Contains("Unsafe StatDescriptions outputPath",
            Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(source, [patch])).Message);
    }

    [Fact]
    public void Merge_RejectsNodeOutputUnderLiveCache()
    {
        var schema = Dat64SchemaRegistry.LoadDefault329().GetRequiredTable("PassiveSkillOverrides");
        var source = StockWithIdentity(schema.Name, schema.RowStride, schema.Hash16Column!.Offset, 25, wide: true);
        var patch = ParseIdentityPatch(schema.Name, "test", "");
        var root = Directory.CreateTempSubdirectory("node-cache-path-");
        try
        {
            string destination = Path.Combine(root.FullName, ".MERGED-CACHE", "exports", "node");
            var error = Assert.Throws<InvalidOperationException>(() =>
                DatPatchMerger.Merge(source, [patch], outputDirectory: destination));
            Assert.Contains("outside the live .merged-cache", error.Message);
            Assert.False(Directory.Exists(Path.Combine(root.FullName, ".MERGED-CACHE")));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("""{ "key": "node", "fields": { "Id": "NewNode" }, "arrayOps": { "Stats": { "appendItem": [0] } } }""")]
    [InlineData("""{ "key": "node", "fields": { "Id": "NewNode" }, "arrayOps": { "Stats": { "appendItems": [0], "removeItem": [0] } } }""")]
    public void Parse_RejectsMisspelledExplicitNodeArrayOperation(string entry)
    {
        string json = $$$"""{ "modId": "test", "tables": { "PassiveSkillOverrides": { "append": [{{{entry}}}] } } }""";

        Assert.Contains("Unknown array operation", Assert.Throws<InvalidDataException>(() => DatPatchDocument.Parse(json)).Message);
    }

    [Theory]
    [InlineData("apend")]
    [InlineData("modfy")]
    public void Parse_RejectsMisspelledNodeTableOperation(string operation)
    {
        string json = $$$"""{ "modId": "test", "tables": { "PassiveSkills": { "{{{operation}}}": [] } } }""";

        Assert.Contains("Unknown operation", Assert.Throws<InvalidDataException>(() => DatPatchDocument.Parse(json)).Message);
        Assert.Empty(DatPatchDocument.Parse(json.Replace("PassiveSkills", "BaseItemTypes")).Tables["BaseItemTypes"].Append);
    }

    [Fact]
    public void Parse_KeepsLegacyNullStatDescriptionConditionAndHandler()
    {
        DatPatchDocument patch = DatPatchDocument.Parse("""
            { "modId": "test", "allocateDeadStat": [{ "key": "stat", "description": {
                "handlers": [null],
                "variants": [{ "condition": null, "text": "{0}", "handlers": [null, "negate 1"] }] } }] }
            """);

        Assert.Null(patch.AllocateDeadStat[0].Description!.Variants[0].Condition);
    }

    [Fact]
    public void Merge_RejectsNodeOutputThroughLinkedDirectory()
    {
        var schema = Dat64SchemaRegistry.LoadDefault329().GetRequiredTable("PassiveSkillOverrides");
        var source = StockWithIdentity(schema.Name, schema.RowStride, schema.Hash16Column!.Offset, 25, wide: true);
        var patch = ParseIdentityPatch(schema.Name, "test", "");
        var root = Directory.CreateTempSubdirectory("node-link-path-");
        string link = Path.Combine(root.FullName, "alias");
        try
        {
            string target = Directory.CreateDirectory(Path.Combine(root.FullName, "real")).FullName;
            if (OperatingSystem.IsWindows())
            {
                // Junctions need no privilege; symbolic links do.
                using var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                    "cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false })!;
                mklink.WaitForExit();
            }
            else
            {
                Directory.CreateSymbolicLink(link, target);
            }

            Assert.True(Directory.Exists(link));
            var error = Assert.Throws<InvalidOperationException>(() =>
                DatPatchMerger.Merge(source, [patch], outputDirectory: Path.Combine(link, "node")));
            Assert.Contains("Redirected offline output", error.Message);
            Assert.Empty(Directory.EnumerateFileSystemEntries(target));
        }
        finally
        {
            if (Directory.Exists(link))
            {
                Directory.Delete(link); // Recursive delete refuses to cross a junction.
            }

            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void Merge_RejectsEmbeddedNulInNodeStrings()
    {
        var schema = Dat64SchemaRegistry.LoadDefault329().GetRequiredTable("PassiveSkillOverrides");
        var source = StockWithIdentity(schema.Name, schema.RowStride, schema.Hash16Column!.Offset, 25, wide: true);
        var patch = ParseIdentityPatch(schema.Name, "test", """, "Name": "North\u0000South" """);

        var error = Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(source, [patch]));
        Assert.Contains("PassiveSkillOverrides.Name' cannot contain NUL", error.Message);
    }

    [Fact]
    public void DirectorySource_PrefersTheExactCaseStockDirectory()
    {
        var root = Directory.CreateTempSubdirectory("stock-case-");
        try
        {
            Directory.CreateDirectory(Path.Combine(root.FullName, "Data"));
            File.WriteAllBytes(Path.Combine(root.FullName, "Data", "Tags.datc64"), [7]);
            File.WriteAllBytes(Path.Combine(root.FullName, "Words.datc64"), [9]);
            if (!Directory.Exists(Path.Combine(root.FullName, "data")))
            {
                // Case-sensitive storage: a second spelling must not make a valid stock root unreadable
                // or shadow the exact root file.
                Directory.CreateDirectory(Path.Combine(root.FullName, "data"));
                File.WriteAllBytes(Path.Combine(root.FullName, "data", "words.datc64"), [1]);
            }

            using var source = new DirectoryDat64Source(root.FullName);
            Assert.True(source.TryReadTable("Tags", out byte[] bytes));
            Assert.Equal(new byte[] { 7 }, bytes);
            Assert.True(source.TryReadTable("Words", out bytes));
            Assert.Equal(new byte[] { 9 }, bytes);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static InMemoryDat64Source StockWithIdentity(string name, int stride, int offset, ushort identity, bool wide)
    {
        using var variable = new MemoryStream();
        WriteSentinel(variable);
        var empty = new Dat64Table(0, stride, [], variable.ToArray());
        var patcher = new Dat64TablePatcher(empty);
        var row = patcher.CreateBlankRow(Dat64SchemaRegistry.LoadDefault329().GetRequiredTable(name));
        patcher.SetString(row, 0, "stock");
        if (wide)
        {
            Dat64TablePatcher.WriteInt32(row, offset, identity);
        }
        else
        {
            Dat64TablePatcher.WriteUInt16(row, offset, identity);
        }

        patcher.AppendRow(row);
        return new InMemoryDat64Source(new Dictionary<string, byte[]>
        {
            [name] = patcher.BuildAndVerify().Serialize(),
        });
    }

    private static DatPatchDocument ParseIdentityPatch(string table, string id, string fields) =>
        DatPatchDocument.Parse($$$"""
            { "schemaVersion": 1, "modId": "{{{id}}}", "tables": {
                "{{{table}}}": { "append": [
                    { "key": "{{{id}}}", "cloneFromRow": 0, "fields": { "Id": "{{{id}}}"{{{fields}}} } }
                ] }
            } }
            """);

    [LiveClientFact]
    public void Live329_AppendedMasteryGroupReferencesNewEffect()
    {
        using var stock = new DirectoryDat64Source(LiveClientFactAttribute.ClientDir!);
        var patch = DatPatchDocument.Parse("""
        {
          "schemaVersion": 1, "modId": "mastery-test",
          "tables": {
            "PassiveSkillMasteryGroups": { "append": [
              { "key": "group", "cloneFromId": "Accuracy", "fields": {
                "Id": "TestGroup", "MasteryEffects": ["$ref:PassiveSkillMasteryEffects:effect"] } }
            ] },
            "PassiveSkillMasteryEffects": { "append": [
              { "key": "effect", "cloneFromId": "Accuracy1", "fields": { "Id": "TestEffect", "HASH16": 60001 } }
            ] }
          }
        }
        """);
        var result = DatPatchMerger.Merge(stock, [patch], Dat64SchemaRegistry.LoadDefault329());
        var groups = Dat64Table.Parse(result.MergedTables["PassiveSkillMasteryGroups"]);
        var effects = Dat64Table.Parse(result.MergedTables["PassiveSkillMasteryEffects"]);
        Assert.Equal([(ulong)(effects.RowCount - 1)], groups.ReadForeignRowArray(groups.RowCount - 1, 8));
        Assert.Equal("TestEffect", effects.ReadString(effects.RowCount - 1, 0));
    }

    [Fact]
    public void SchemaRegistry_Default329MatchesVerified329StridesAndPolicies()
    {
        Dat64SchemaRegistry schema = Dat64SchemaRegistry.LoadDefault329();

        // All 114 appendable registry tables (22 original + 9 audited pure-data tables in LECE 1.6.0
        // + 7 specialty stash tab layouts + WorldAreas, Maps, AtlasNode + NPCTextAudio + Topologies
        // + ItemisedVisualEffect + Ascendancy + PassiveSkillTreeUIArtAscendancy
        // + ArmourTypes, Flasks, WeaponTypes, ShieldTypes + 22 node tables
        // + 41 skill and art tables + gated ActionTypes) must be present in the bundled schema.
        Assert.Equal(114, Dat64SchemaRegistry.AppendableRegistryTables.Count);
        (string Name, int Stride)[] nodeTables =
        [
            ("PassiveSkills", 354), ("PassiveSkillMasteryGroups", 81), ("PassiveSkillMasteryEffects", 70),
            ("PassiveJewelSlots", 77), ("PassiveSkillOverrides", 156), ("PassiveSkillTattoos", 68),
            ("AlternatePassiveSkills", 184), ("PassiveTreeExpansionSkills", 64),
            ("MapDeviceRecipes", 154), ("MapPins", 140), ("MapConnections", 120),
            ("MemoryLineType", 118), ("DelveRooms", 40),
            ("LabyrinthSection", 40), ("LabyrinthSectionLayout", 108),
            ("PantheonPanelLayout", 286), ("VillageShippingPorts", 82),
            ("DeepwaterRooms", 142), ("SanctumRoomTypes", 101),
            ("SanctumRooms", 72), ("IncursionRooms", 188),
            ("DelveFeatures", 212),
        ];
        foreach (var (nodeTable, stride) in nodeTables)
        {
            Assert.Contains(nodeTable, Dat64SchemaRegistry.AppendableRegistryTables);
            Assert.Equal(stride, schema.GetRequiredTable(nodeTable).RowStride);
        }
        foreach (string tableName in Dat64SchemaRegistry.AppendableRegistryTables)
        {
            Assert.True(schema.TryGetTable(tableName, out Dat64TableSchema? tbl), $"Missing schema for appendable table '{tableName}'.");
            Assert.NotNull(tbl);
            Assert.True(tbl!.RowStride > 0);
        }

        // Verified 3.29.3d exact strides (including the 9 newly audited pure-data tables)
        Assert.Equal(28, schema.GetRequiredTable("Tags").RowStride);
        Assert.Equal(20, schema.GetRequiredTable("FlavourText").RowStride);
        Assert.Equal(33, schema.GetRequiredTable("SoundEffects").RowStride);
        Assert.Equal(83, schema.GetRequiredTable("UniqueStashLayout").RowStride);
        Assert.Equal(131, schema.GetRequiredTable("ItemVisualEffect").RowStride);
        Assert.Equal(141, schema.GetRequiredTable("Ascendancy").RowStride);
        Assert.Equal(281, schema.GetRequiredTable("ItemisedVisualEffect").RowStride);
        Assert.Equal(18, schema.GetRequiredTable("DivinationCardStashTabLayout").RowStride);
        Assert.Equal(72, schema.GetRequiredTable("FragmentStashTabLayout").RowStride);
        Assert.Equal(53, schema.GetRequiredTable("BlightStashTabLayout").RowStride);
        Assert.Equal(49, schema.GetRequiredTable("CurrencyStashTabLayout").RowStride);
        Assert.Equal(49, schema.GetRequiredTable("DeliriumStashTabLayout").RowStride);
        Assert.Equal(57, schema.GetRequiredTable("DelveStashTabLayout").RowStride);
        Assert.Equal(45, schema.GetRequiredTable("EssenceStashTabLayout").RowStride);
        Assert.Equal(48, schema.GetRequiredTable("MetamorphosisStashTabLayout").RowStride);
        Assert.Equal(112, schema.GetRequiredTable("HarvestCraftOptions").RowStride);
        Assert.Equal(53, schema.GetRequiredTable("UniqueStashTypes").RowStride);
        Assert.Equal(16, schema.GetRequiredTable("DropEffects").RowStride);
        Assert.Equal(60, schema.GetRequiredTable("ArmourTypes").RowStride);
        Assert.Equal(92, schema.GetRequiredTable("Flasks").RowStride);
        Assert.Equal(40, schema.GetRequiredTable("WeaponTypes").RowStride);
        Assert.Equal(20, schema.GetRequiredTable("ShieldTypes").RowStride);

        // Closed/unsafe/PoE2-only tables MUST NEVER be appendable
        Assert.DoesNotContain("Stats", Dat64SchemaRegistry.AppendableRegistryTables);
        Assert.DoesNotContain("ItemClasses", Dat64SchemaRegistry.AppendableRegistryTables);
        Assert.DoesNotContain("CraftableModTypes", Dat64SchemaRegistry.AppendableRegistryTables);
        Assert.DoesNotContain("VillageBaseStats", Dat64SchemaRegistry.AppendableRegistryTables);

        // Verified 3.29.3d exact strides
        Assert.Equal(374, schema.GetRequiredTable("BaseItemTypes").RowStride);
        Assert.Equal(604, schema.GetRequiredTable("ItemVisualIdentity").RowStride);
        Assert.Equal(205, schema.GetRequiredTable("CurrencyItems").RowStride);
        Assert.Equal(180, schema.GetRequiredTable("MtxTypes").RowStride);
        Assert.Equal(68, schema.GetRequiredTable("MtxTypeGameSpecific").RowStride);
        Assert.Equal(138, schema.GetRequiredTable("Pet").RowStride);
        Assert.Equal(654, schema.GetRequiredTable("Mods").RowStride);
        Assert.Equal(41, schema.GetRequiredTable("ModType").RowStride);
        Assert.Equal(314, schema.GetRequiredTable("BuffDefinitions").RowStride);
        Assert.Equal(34, schema.GetRequiredTable("MinimapIcons").RowStride);
        Assert.Equal(244, schema.GetRequiredTable("BuffVisuals").RowStride);
        Assert.Equal(389, schema.GetRequiredTable("NPCTalk").RowStride);
        Assert.Equal(105, schema.GetRequiredTable("Stats").RowStride);
        Assert.Equal(153, schema.GetRequiredTable("ItemClasses").RowStride);
        Assert.Equal(662, schema.GetRequiredTable("WorldAreas").RowStride);
        Assert.Equal(143, schema.GetRequiredTable("Maps").RowStride);
        Assert.Equal(261, schema.GetRequiredTable("AtlasNode").RowStride);
        Assert.Equal(64, schema.GetRequiredTable("Words").RowStride);

        // 30 dead stat slots, never containing row 464 (dummy_stat_display_nothing)
        Assert.Equal(30, Dat64SchemaRegistry.DeadStatSlots.Count);
        Assert.DoesNotContain(464, Dat64SchemaRegistry.DeadStatSlots);
        Assert.Contains("Stats", Dat64SchemaRegistry.ClosedRegistryTables);
        Assert.Contains("ItemClasses", Dat64SchemaRegistry.ClosedRegistryTables);
    }

    [Fact]
    public void Merge_MultiModConcurrentAppendsAcrossFourTables_ResolvesCrossTableRefsAndProducesDeterministicDigest()
    {
        InMemoryDat64Source stock = BuildSyntheticStockSource();

        // Mod B depends on Mod A and references Mod A's BaseItemTypes entry via $ref (FullStack_BaseItemTypesKey)
        // while both Mod A and Mod B concurrently append to BaseItemTypes, ItemVisualIdentity, CurrencyItems, and Mods!
        DatPatchDocument modA = DatPatchDocument.Parse("""
        {
          "schemaVersion": 1,
          "modId": "mod-alpha",
          "tables": {
            "ItemVisualIdentity": {
              "append": [
                {
                  "key": "alpha_orb_visual",
                  "cloneFromId": "CurrencyRemoveMod",
                  "fields": {
                    "Id": "AlphaOrbVisual",
                    "DDSFile": "Art/2DItems/Currency/Mods/Alpha/AlphaOrb.dds",
                    "AOFile": "Metadata/Items/Currency/CurrencyOrb.ao"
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
                    "ItemVisualIdentity": "$ref:ItemVisualIdentity:alpha_orb_visual",
                    "Implicit_ModsKeys": ["$ref:Mods:alpha_enchant"],
                    "TagsKeys": [1353]
                  }
                }
              ]
            },
            "CurrencyItems": {
              "append": [
                {
                  "key": "alpha_orb_currency",
                  "cloneFromId": "Metadata/Items/Currency/CurrencyRemoveMod",
                  "fields": {
                    "BaseItemTypesKey": "$ref:BaseItemTypes:alpha_orb",
                    "StackSize": 20,
                    "Description": "Alpha currency orb"
                  }
                }
              ]
            },
            "Mods": {
              "append": [
                {
                  "key": "alpha_enchant",
                  "cloneFromId": "Strength1",
                  "fields": {
                    "Id": "AlphaCustomEnchant1",
                    "Name": "of Alpha",
                    "Level": 1,
                    "Stat1Min": 10,
                    "Stat1Max": 20
                  }
                }
              ]
            }
          }
        }
        """);

        DatPatchDocument modB = DatPatchDocument.Parse("""
        {
          "schemaVersion": 1,
          "modId": "mod-beta",
          "depends": ["mod-alpha"],
          "tables": {
            "ItemVisualIdentity": {
              "append": [
                {
                  "key": "beta_shard_visual",
                  "cloneFromId": "CurrencyRemoveMod",
                  "fields": {
                    "Id": "BetaShardVisual",
                    "DDSFile": "Art/2DItems/Currency/Mods/Beta/BetaShard.dds"
                  }
                }
              ]
            },
            "BaseItemTypes": {
              "append": [
                {
                  "key": "beta_shard",
                  "cloneFromId": "Metadata/Items/Currency/CurrencyRemoveMod",
                  "fields": {
                    "Id": "Metadata/Items/Currency/Mods/Beta/BetaShard",
                    "Name": "Alpha Shard",
                    "ItemVisualIdentity": "$ref:ItemVisualIdentity:beta_shard_visual",
                    "TagsKeys": [231]
                  }
                }
              ]
            },
            "CurrencyItems": {
              "append": [
                {
                  "key": "beta_shard_currency",
                  "cloneFromRow": 0,
                  "fields": {
                    "BaseItemTypesKey": "$ref:BaseItemTypes:beta_shard",
                    "FullStack_BaseItemTypesKey": "$ref:BaseItemTypes:alpha_orb",
                    "StackSize": 20,
                    "Description": "Combine 20 into an Orb of Alpha"
                  }
                }
              ]
            },
            "Mods": {
              "append": [
                {
                  "key": "beta_affix",
                  "cloneFromId": "Strength1",
                  "fields": {
                    "Id": "BetaCustomAffix1",
                    "Name": "of Beta",
                    "Level": 50
                  }
                }
              ]
            }
          }
        }
        """);

        string tempCacheDir = Path.Combine(Path.GetTempPath(), $"nativemods-datmerger-{Guid.NewGuid():N}");
        try
        {
            // Merge in [modB, modA] order vs [modA, modB] order: deterministic sort MUST produce identical digests & bytes!
            DatPatchMergeResult res1 = DatPatchMerger.Merge(stock, [modB, modA], outputDirectory: tempCacheDir);
            DatPatchMergeResult res2 = DatPatchMerger.Merge(stock, [modA, modB]);

            Assert.Equal(res1.RowMap.Digest, res2.RowMap.Digest);
            Assert.Equal(["mod-alpha", "mod-beta"], res1.RowMap.Mods);

            // Verify merged cache output layout on disk
            Assert.True(File.Exists(Path.Combine(tempCacheDir, "content-row-map.json")));
            Assert.True(File.Exists(Path.Combine(tempCacheDir, "Data", "BaseItemTypes.datc64")));
            Assert.True(File.Exists(Path.Combine(tempCacheDir, "Data", "ItemVisualIdentity.datc64")));
            Assert.True(File.Exists(Path.Combine(tempCacheDir, "Data", "CurrencyItems.datc64")));
            Assert.True(File.Exists(Path.Combine(tempCacheDir, "Data", "Mods.datc64")));

            ContentRowMap reloadedMap = ContentRowMap.Parse(File.ReadAllText(Path.Combine(tempCacheDir, "content-row-map.json")));
            Assert.Equal(res1.RowMap.Digest, reloadedMap.Digest);

            Dat64Table bit = Dat64Table.Parse(res1.MergedTables["BaseItemTypes"]);
            Dat64Table ivi = Dat64Table.Parse(res1.MergedTables["ItemVisualIdentity"]);
            Dat64Table cur = Dat64Table.Parse(res1.MergedTables["CurrencyItems"]);
            Dat64Table mods = Dat64Table.Parse(res1.MergedTables["Mods"]);

            Assert.Equal(3, bit.RowCount);
            Assert.Equal(3, ivi.RowCount);
            Assert.Equal(3, cur.RowCount);
            Assert.Equal(3, mods.RowCount);

            // Cross-table $ref checks
            int alphaBitRow = res1.RowMap.Tables["BaseItemTypes"].Entries["alpha_orb"].RowIndex;
            int betaBitRow = res1.RowMap.Tables["BaseItemTypes"].Entries["beta_shard"].RowIndex;
            int alphaIviRow = res1.RowMap.Tables["ItemVisualIdentity"].Entries["alpha_orb_visual"].RowIndex;
            int betaIviRow = res1.RowMap.Tables["ItemVisualIdentity"].Entries["beta_shard_visual"].RowIndex;
            int alphaCurRow = res1.RowMap.Tables["CurrencyItems"].Entries["alpha_orb_currency"].RowIndex;
            int betaCurRow = res1.RowMap.Tables["CurrencyItems"].Entries["beta_shard_currency"].RowIndex;
            int alphaModRow = res1.RowMap.Tables["Mods"].Entries["alpha_enchant"].RowIndex;
            int betaModRow = res1.RowMap.Tables["Mods"].Entries["beta_affix"].RowIndex;

            Assert.Equal((ulong)alphaIviRow, bit.ReadForeignRow(alphaBitRow, CurrencyDatPatcher.BitItemVisualIdentityOffset));
            Assert.Equal((ulong)betaIviRow, bit.ReadForeignRow(betaBitRow, CurrencyDatPatcher.BitItemVisualIdentityOffset));
            Assert.Equal([(ulong)alphaModRow], bit.ReadForeignRowArray(alphaBitRow, CurrencyDatPatcher.BitImplicitModsOffset));
            Assert.Equal((ulong)alphaBitRow, cur.ReadForeignRow(alphaCurRow, CurrencyDatPatcher.CurBaseItemTypesKeyOffset));
            Assert.Equal((ulong)betaBitRow, cur.ReadForeignRow(betaCurRow, CurrencyDatPatcher.CurBaseItemTypesKeyOffset));
            Assert.Equal((ulong)alphaBitRow, cur.ReadForeignRow(betaCurRow, CurrencyDatPatcher.CurFullStackBaseItemOffset));

            // Auto-computed HASH32 = MurmurHash2-32(UTF-8 Id)
            uint expectedAlphaHash32 = PoeHashing.Hash32("Metadata/Items/Currency/Mods/Alpha/AlphaOrb");
            uint expectedBetaHash32 = PoeHashing.Hash32("Metadata/Items/Currency/Mods/Beta/BetaShard");
            Assert.Equal(expectedAlphaHash32, bit.ReadUInt32(alphaBitRow, CurrencyDatPatcher.BitHash32Offset));
            Assert.Equal(expectedBetaHash32, bit.ReadUInt32(betaBitRow, CurrencyDatPatcher.BitHash32Offset));
            Assert.Equal(expectedAlphaHash32, res1.RowMap.Tables["BaseItemTypes"].Entries["alpha_orb"].Hash32);

            // Auto-allocated collision-free non-zero HASH16 on ItemVisualIdentity and Mods
            ushort stockIviHash16 = ivi.ReadUInt16(0, CurrencyDatPatcher.IviHash16Offset);
            ushort alphaIviHash16 = ivi.ReadUInt16(alphaIviRow, CurrencyDatPatcher.IviHash16Offset);
            ushort betaIviHash16 = ivi.ReadUInt16(betaIviRow, CurrencyDatPatcher.IviHash16Offset);
            Assert.Equal(3, new HashSet<ushort> { stockIviHash16, alphaIviHash16, betaIviHash16 }.Count);
            Assert.NotEqual((ushort)0, alphaIviHash16);
            Assert.NotEqual((ushort)0, betaIviHash16);

            ushort stockModHash16 = mods.ReadUInt16(0, 8);
            ushort alphaModHash16 = mods.ReadUInt16(alphaModRow, 8);
            ushort betaModHash16 = mods.ReadUInt16(betaModRow, 8);
            Assert.Equal(3, new HashSet<ushort> { stockModHash16, alphaModHash16, betaModHash16 }.Count);
            Assert.Equal(alphaModHash16, res1.RowMap.Tables["Mods"].Entries["alpha_enchant"].Hash16);
            Assert.Equal(betaModHash16, res1.RowMap.Tables["Mods"].Entries["beta_affix"].Hash16);
        }
        finally
        {
            if (Directory.Exists(tempCacheDir))
            {
                Directory.Delete(tempCacheDir, recursive: true);
            }
        }
    }

    [Fact]
    public void Merge_DeepCopiesAllVariableSectionArraysAndStrings_NeverAliasesForeignRowOffsets()
    {
        // Stock Pet row 0 has non-empty Pet.__col7 ([1]) and Pet.Skills ([42, 43]),
        // Stock ItemVisualIdentity row 0 has non-empty SMFiles (["Art/Models/Test.sm"]) and Pickup_AchievementItemsKeys ([77]),
        // Stock Mods row 0 has non-empty Families ([5]), SpawnWeight_TagsKeys ([10, 20]), and SpawnWeight_Values ([1000, 500]).
        InMemoryDat64Source stock = BuildSyntheticStockSource();

        // Clone rows WITHOUT explicitly overriding any array columns -> merger MUST deep-copy ALL of them!
        DatPatchDocument patch = DatPatchDocument.Parse("""
        {
          "schemaVersion": 1,
          "modId": "deep-copy-mod",
          "tables": {
            "Pet": {
              "append": [
                {
                  "key": "pet_clone_1",
                  "cloneFromRow": 0,
                  "fields": {
                    "Id": "Metadata/Pet/Mods/DeepCopy/Pet1"
                  }
                },
                {
                  "key": "pet_clone_2",
                  "cloneFromRow": 0,
                  "fields": {
                    "Id": "Metadata/Pet/Mods/DeepCopy/Pet2"
                  }
                }
              ]
            },
            "ItemVisualIdentity": {
              "append": [
                {
                  "key": "ivi_clone",
                  "cloneFromRow": 0,
                  "fields": {
                    "Id": "DeepCopyIvi"
                  }
                }
              ]
            },
            "Mods": {
              "append": [
                {
                  "key": "mod_clone",
                  "cloneFromRow": 0,
                  "fields": {
                    "Id": "DeepCopyMod1"
                  }
                }
              ]
            }
          }
        }
        """);

        DatPatchMergeResult result = DatPatchMerger.Merge(stock, [patch]);

        // 1. Pet.__col7 (offset 36) and Pet.Skills (offset 68): all 3 rows have identical VALUES but 3 STRICTLY DISTINCT variable offsets!
        Dat64Table pet = Dat64Table.Parse(result.MergedTables["Pet"]);
        Assert.Equal(3, pet.RowCount);
        Assert.Equal([1UL], pet.ReadForeignRowArray(0, MaxwellDatPatcher.PetCol7Offset));
        Assert.Equal([1UL], pet.ReadForeignRowArray(1, MaxwellDatPatcher.PetCol7Offset));
        Assert.Equal([1UL], pet.ReadForeignRowArray(2, MaxwellDatPatcher.PetCol7Offset));
        Assert.Equal([42UL, 43UL], pet.ReadForeignRowArray(1, MaxwellDatPatcher.PetSkillsOffset));

        ulong petCol7Off0 = pet.ReadUInt64(0, MaxwellDatPatcher.PetCol7Offset + 8);
        ulong petCol7Off1 = pet.ReadUInt64(1, MaxwellDatPatcher.PetCol7Offset + 8);
        ulong petCol7Off2 = pet.ReadUInt64(2, MaxwellDatPatcher.PetCol7Offset + 8);
        Assert.Equal(3, new HashSet<ulong> { petCol7Off0, petCol7Off1, petCol7Off2 }.Count);

        ulong petSkillsOff0 = pet.ReadUInt64(0, MaxwellDatPatcher.PetSkillsOffset + 8);
        ulong petSkillsOff1 = pet.ReadUInt64(1, MaxwellDatPatcher.PetSkillsOffset + 8);
        ulong petSkillsOff2 = pet.ReadUInt64(2, MaxwellDatPatcher.PetSkillsOffset + 8);
        Assert.Equal(3, new HashSet<ulong> { petSkillsOff0, petSkillsOff1, petSkillsOff2 }.Count);

        // 2. ItemVisualIdentity string[] (SMFiles offset 242) and foreignrow[] (Pickup_AchievementItemsKeys offset 226)
        Dat64Table ivi = Dat64Table.Parse(result.MergedTables["ItemVisualIdentity"]);
        Assert.Equal(["Art/Models/Test.sm"], ivi.ReadStringArray(0, 242));
        Assert.Equal(["Art/Models/Test.sm"], ivi.ReadStringArray(1, 242));
        Assert.NotEqual(ivi.ReadUInt64(0, 242 + 8), ivi.ReadUInt64(1, 242 + 8));
        Assert.Equal([77UL], ivi.ReadForeignRowArray(1, 226));
        Assert.NotEqual(ivi.ReadUInt64(0, 226 + 8), ivi.ReadUInt64(1, 226 + 8));

        // 3. Mods foreignrow[] (Families offset 110, SpawnWeight_TagsKeys offset 158) and i32[] (SpawnWeight_Values offset 174)
        Dat64Table mods = Dat64Table.Parse(result.MergedTables["Mods"]);
        Assert.Equal([5UL], mods.ReadForeignRowArray(1, 110));
        Assert.NotEqual(mods.ReadUInt64(0, 110 + 8), mods.ReadUInt64(1, 110 + 8));
        Assert.Equal([10UL, 20UL], mods.ReadForeignRowArray(1, 158));
        Assert.NotEqual(mods.ReadUInt64(0, 158 + 8), mods.ReadUInt64(1, 158 + 8));
        Assert.Equal([1000, 500], mods.ReadInt32Array(1, 174));
        Assert.NotEqual(mods.ReadUInt64(0, 174 + 8), mods.ReadUInt64(1, 174 + 8));

        // 4. VerifyNoPointerArrayAliasing catches deliberate foreignrow[] aliasing!
        byte[] corruptedPet = (byte[])result.MergedTables["Pet"].Clone();
        int row1Col7OffPos = 4 + (1 * MaxwellDatPatcher.PetRowStride) + MaxwellDatPatcher.PetCol7Offset + 8;
        BinaryPrimitives.WriteUInt64LittleEndian(corruptedPet.AsSpan(row1Col7OffPos, 8), petCol7Off0);
        Dat64TableSchema petSchema = Dat64SchemaRegistry.LoadDefault329().GetRequiredTable("Pet");
        Assert.Throws<InvalidDataException>(() =>
            DatPatchMerger.VerifyNoPointerArrayAliasing(petSchema, Dat64Table.Parse(corruptedPet), stockRowCount: 1));
    }

    [Fact]
    public void Merge_InPlaceModify_UpdatesCurrencyStackSizeModsAndSafeStatsColumns()
    {
        InMemoryDat64Source stock = BuildSyntheticStockSource();

        DatPatchDocument patch = DatPatchDocument.Parse("""
        {
          "schemaVersion": 1,
          "modId": "qol-tweaks",
          "tables": {
            "CurrencyItems": {
              "modify": [
                {
                  "id": "Metadata/Items/Currency/CurrencyRemoveMod",
                  "fields": {
                    "StackSize": 65535,
                    "CurrencyTab_StackSize": 65535
                  }
                }
              ]
            },
            "Mods": {
              "modify": [
                {
                  "id": "Strength1",
                  "fields": {
                    "IsEssenceOnlyModifier": true,
                    "IsUnscalable": true,
                    "MaxLevel": 100
                  }
                }
              ]
            },
            "Stats": {
              "modify": [
                {
                  "rowIndex": 0,
                  "fields": {
                    "IsLocal": true,
                    "Semantics": 3
                  }
                }
              ]
            }
          }
        }
        """);

        DatPatchMergeResult result = DatPatchMerger.Merge(stock, [patch]);

        Dat64Table cur = Dat64Table.Parse(result.MergedTables["CurrencyItems"]);
        Assert.Equal(1, cur.RowCount); // In-place modify does NOT append
        Assert.Equal(65535, cur.ReadInt32(0, CurrencyDatPatcher.CurStackSizeOffset));
        Assert.Equal(65535, cur.ReadInt32(0, CurrencyDatPatcher.CurCurrencyTabStackSizeOffset));

        Dat64Table mods = Dat64Table.Parse(result.MergedTables["Mods"]);
        Assert.Equal(1, mods.RowCount);
        Assert.True(mods.ReadBool(0, 382)); // IsEssenceOnlyModifier
        Assert.True(mods.ReadBool(0, 653)); // IsUnscalable
        Assert.Equal(100, mods.ReadInt32(0, 407)); // MaxLevel

        Dat64Table stats = Dat64Table.Parse(result.MergedTables["Stats"]);
        Assert.Equal(Dat64SchemaRegistry.StockStatsRowCount329, stats.RowCount);
        Assert.Equal("stock_stat_0", stats.ReadString(0, 0)); // Stock Id untouched
        Assert.True(stats.ReadBool(0, 9)); // IsLocal
        Assert.Equal(3u, stats.ReadEnumRow(0, 11)); // Semantics
    }

    [Fact]
    public void Merge_AllocateDeadStat_AllocatesAll30VerifiedSlotsPreservesChecksumGeneratesUtf16BomOverlayAndRejects31st()
    {
        InMemoryDat64Source stock = BuildSyntheticStockSource();

        // Mod 1 allocates 1 dead stat with multi-variant description AND links a custom Mods row to it via $ref:Stats:<key>
        DatPatchDocument mod1 = DatPatchDocument.Parse("""
        {
          "schemaVersion": 1,
          "modId": "siphon-stats",
          "allocateDeadStat": [
            {
              "key": "siphon_power_pct",
              "isPublic": true,
              "isLocal": false,
              "isWeaponLocal": false,
              "semantics": 1,
              "description": {
                "variants": [
                  { "condition": "1|#", "text": "{0:+d}% increased Siphoned Power" },
                  { "condition": "#|-1", "text": "{0:d}% reduced Siphoned Power", "handlers": ["negate 1"] }
                ]
              }
            }
          ],
          "tables": {
            "Mods": {
              "append": [
                {
                  "key": "mod_siphon_power",
                  "cloneFromRow": 0,
                  "fields": {
                    "Id": "SiphonPowerMod1",
                    "Name": "of Siphoning",
                    "StatsKey1": "$ref:Stats:siphon_power_pct",
                    "Stat1Min": 5,
                    "Stat1Max": 15
                  }
                }
              ]
            }
          }
        }
        """);

        // Mod 2 allocates the remaining 29 dead slots -> exactly 30/30!
        var mod2Specs = new List<DeadStatAllocationSpec>(29);
        for (int i = 0; i < 29; i++)
        {
            mod2Specs.Add(new DeadStatAllocationSpec
            {
                Key = $"extra_stat_{i:D2}",
                IsLocal = true,
                Description = new DeadStatDescriptionSpec
                {
                    Template = $"{{0:+d}} to Extra Stat {i}",
                },
            });
        }

        var mod2 = new DatPatchDocument
        {
            ModId = "zz-pack",
            AllocateDeadStat = mod2Specs,
        };

        DatPatchMergeResult result = DatPatchMerger.Merge(stock, [mod1, mod2]);

        // Stats row count MUST remain strictly 23,362 (0x5b42)!
        Dat64Table stats = Dat64Table.Parse(result.MergedTables["Stats"]);
        Assert.Equal(Dat64SchemaRegistry.StockStatsRowCount329, stats.RowCount);

        // Verify all 30 allocated rows match the verified DeadStatSlots, never include row 464, and preserve stock Id + HASH32!
        ContentTableRowMap statsMap = result.RowMap.Tables["Stats"];
        Assert.Equal(30, statsMap.Entries.Count);
        var allocatedRows = statsMap.Entries.Values.Select(e => e.RowIndex).OrderBy(r => r).ToList();
        Assert.Equal(Dat64SchemaRegistry.DeadStatSlots, allocatedRows);
        Assert.DoesNotContain(464, allocatedRows);

        ContentRowMapEntry siphonStatEntry = statsMap.Entries["siphon_power_pct"];
        Assert.Equal(99, siphonStatEntry.RowIndex);
        Assert.Equal("old_do_not_use_slot_99", siphonStatEntry.StockId);
        // Stock Id & HASH32 preserved byte-for-byte (LocalExile Stat.Checksum intact!)
        Assert.Equal("old_do_not_use_slot_99", stats.ReadString(99, 0));
        Assert.Equal(PoeHashing.Hash32("old_do_not_use_slot_99"), stats.ReadUInt32(99, 34));
        Assert.True(stats.ReadBool(99, 8)); // IsPublic
        Assert.False(stats.ReadBool(99, 9)); // IsLocal
        Assert.Equal(1u, stats.ReadEnumRow(99, 11)); // Semantics

        // Verify Mods.StatsKey1 resolved "$ref:Stats:siphon_power_pct" -> row 99!
        Dat64Table mods = Dat64Table.Parse(result.MergedTables["Mods"]);
        int modRow = result.RowMap.Tables["Mods"].Entries["mod_siphon_power"].RowIndex;
        Assert.Equal(99UL, mods.ReadForeignRow(modRow, 30)); // StatsKey1 at offset 30

        // Verify generated Route A Metadata/StatDescriptions/siphon-stats_custom_stats.txt (UTF-16LE BOM + CRLF)
        const string expectedPath = "Metadata/StatDescriptions/siphon-stats_custom_stats.txt";
        Assert.True(result.GeneratedOverlays.TryGetValue(expectedPath, out byte[]? overlayBytes));
        Assert.NotNull(overlayBytes);
        Assert.True(overlayBytes!.Length >= 2 && overlayBytes[0] == 0xFF && overlayBytes[1] == 0xFE, "Overlay must have UTF-16LE BOM.");

        string overlayText = Encoding.Unicode.GetString(overlayBytes, 2, overlayBytes.Length - 2);
        Assert.Contains("description\r\n", overlayText, StringComparison.Ordinal);
        Assert.Contains("\t1 old_do_not_use_slot_99\r\n", overlayText, StringComparison.Ordinal);
        Assert.Contains("\t2\r\n", overlayText, StringComparison.Ordinal);
        Assert.Contains("\t\t1|# \"{0:+d}% increased Siphoned Power\"\r\n", overlayText, StringComparison.Ordinal);
        Assert.Contains("\t\t#|-1 \"{0:d}% reduced Siphoned Power\" negate 1\r\n", overlayText, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", overlayText.Replace("\r\n", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);

        // 31st dead stat allocation MUST fail cleanly!
        var mod3Overflow = new DatPatchDocument
        {
            ModId = "zzz-overflow",
            AllocateDeadStat = [new DeadStatAllocationSpec { Key = "stat_31" }],
        };
        InvalidOperationException overflowEx = Assert.Throws<InvalidOperationException>(() =>
            DatPatchMerger.Merge(stock, [mod1, mod2, mod3Overflow]));
        Assert.Contains("30", overflowEx.Message, StringComparison.Ordinal);

        // Explicitly requesting forbidden row 464 MUST fail cleanly!
        var mod464 = new DatPatchDocument
        {
            ModId = "bad-464",
            AllocateDeadStat = [new DeadStatAllocationSpec { Key = "bad_dummy", PreferredSlot = 464 }],
        };
        InvalidOperationException ex464 = Assert.Throws<InvalidOperationException>(() =>
            DatPatchMerger.Merge(stock, [mod464]));
        Assert.Contains("464", ex464.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Merge_RejectsAnExplicitBaseItemTypesHash32ThatIsNotMurmurOfTheId()
    {
        InMemoryDat64Source stock = BuildSyntheticStockSource();
        string Doc(string hash) => $$"""
        {
          "schemaVersion": 1,
          "modId": "hash-check",
          "tables": {
            "BaseItemTypes": {
              "append": [ { "key": "k", "cloneFromId": "Metadata/Items/Currency/CurrencyRemoveMod",
                "fields": { "Id": "Metadata/Items/Currency/HashCheck", "HASH32": {{hash}} } } ]
            }
          }
        }
        """;

        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
            DatPatchMerger.Merge(stock, [DatPatchDocument.Parse(Doc("516848240"))]));
        Assert.Contains("does not match Murmur(Id)", ex.Message, StringComparison.Ordinal);

        uint good = PoeHashing.Hash32("Metadata/Items/Currency/HashCheck");
        DatPatchMerger.Merge(stock, [DatPatchDocument.Parse(Doc(good.ToString(CultureInfo.InvariantCulture)))]);

        string modifyBadDoc = """
        {
          "schemaVersion": 1,
          "modId": "hash-check-modify",
          "tables": {
            "BaseItemTypes": {
              "modify": [ { "rowIndex": 0, "fields": { "HASH32": 516848240 } } ]
            }
          }
        }
        """;
        InvalidOperationException modEx = Assert.Throws<InvalidOperationException>(() =>
            DatPatchMerger.Merge(stock, [DatPatchDocument.Parse(modifyBadDoc)]));
        Assert.Contains("does not match Murmur(Id)", modEx.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Merge_AppendsMemoryLineTypeWithAutoHash16AndValidatesPantheonParallelArrays()
    {
        Dat64SchemaRegistry schema = Dat64SchemaRegistry.LoadDefault329();
        Dat64TableSchema memSchema = schema.GetRequiredTable("MemoryLineType");
        Dat64TableSchema panSchema = schema.GetRequiredTable("PantheonPanelLayout");
        int memIdOff = memSchema.TryResolveColumn("Id", out var c1) ? c1!.Offset : throw new InvalidOperationException();
        int memHashOff = memSchema.TryResolveColumn("HASH16", out var c2) ? c2!.Offset : throw new InvalidOperationException();
        int panIdOff = panSchema.TryResolveColumn("Id", out var c3) ? c3!.Offset : throw new InvalidOperationException();

        var stock = new InMemoryDat64Source(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["MemoryLineType"] = BuildMinimalTableBytes(memSchema, rowCount: 1, (row, buf, data) =>
            {
                long idOff = data.AddString("StockMemoryLine");
                BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(memIdOff, 8), idOff);
                BinaryPrimitives.WriteUInt16LittleEndian(
                    buf.AsSpan(memHashOff, 2),
                    PoeHashing.Hash16Content("StockMemoryLine"));
            }),
            ["PantheonPanelLayout"] = BuildMinimalTableBytes(panSchema, rowCount: 1, (row, buf, data) =>
            {
                long idOff = data.AddString("StockPantheon");
                BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(panIdOff, 8), idOff);
            }),
        });

        string memPatch = """
        {
          "schemaVersion": 1,
          "modId": "memory-line-test",
          "tables": {
            "MemoryLineType": {
              "append": [ { "key": "custom-mem", "cloneFromIndex": 0, "fields": { "Id": "CustomMemoryLine" } } ]
            }
          }
        }
        """;
        DatPatchMergeResult merged = DatPatchMerger.Merge(stock, [DatPatchDocument.Parse(memPatch)]);
        Assert.True(merged.MergedTables.TryGetValue("MemoryLineType", out byte[]? memBytes));
        Dat64Table parsedMem = Dat64Table.Parse(memBytes!);
        Assert.Equal(2, parsedMem.RowCount);
        ushort expectedHash16 = PoeHashing.Hash16Content("CustomMemoryLine");
        Assert.Equal(expectedHash16, parsedMem.ReadUInt16(1, memHashOff));

        // PantheonPanelLayout must reject mismatched Effect1_StatsKeys / Effect1_Values lengths.
        string badPantheon = """
        {
          "schemaVersion": 1,
          "modId": "pantheon-mismatch",
          "tables": {
            "PantheonPanelLayout": {
              "append": [ { "key": "bad-pan", "cloneFromIndex": 0, "fields": {
                "Id": "CustomPantheon",
                "Effect1_StatsKeys": [0, 1],
                "Effect1_Values": [10]
              } } ]
            }
          }
        }
        """;
        InvalidOperationException panEx = Assert.Throws<InvalidOperationException>(() =>
            DatPatchMerger.Merge(stock, [DatPatchDocument.Parse(badPantheon)]));
        Assert.Contains("Effect1_StatsKeys", panEx.Message, StringComparison.Ordinal);
    }

    private static byte[] BuildMinimalTableBytes(
        Dat64TableSchema schema,
        int rowCount,
        Action<int, byte[], SyntheticDataSection> fillRow)
    {
        var data = new SyntheticDataSection();
        byte[] rows = new byte[schema.RowStride * rowCount];
        for (int r = 0; r < rowCount; r++)
        {
            byte[] rowBuf = new byte[schema.RowStride];
            fillRow(r, rowBuf, data);
            Buffer.BlockCopy(rowBuf, 0, rows, r * schema.RowStride, schema.RowStride);
        }

        byte[] dataBytes = data.ToBytes();
        byte[] full = new byte[4 + rows.Length + 8 + dataBytes.Length];
        BinaryPrimitives.WriteInt32LittleEndian(full.AsSpan(0, 4), rowCount);
        Buffer.BlockCopy(rows, 0, full, 4, rows.Length);
        for (int i = 0; i < 8; i++)
        {
            full[4 + rows.Length + i] = 0xBB;
        }
        Buffer.BlockCopy(dataBytes, 0, full, 4 + rows.Length + 8, dataBytes.Length);
        return full;
    }

    private sealed class SyntheticDataSection
    {
        private readonly List<byte> _bytes = [0, 0, 0, 0, 0, 0, 0, 0];

        public long AddString(string value)
        {
            long offset = _bytes.Count;
            _bytes.AddRange(System.Text.Encoding.Unicode.GetBytes(value));
            _bytes.Add(0);
            _bytes.Add(0);
            _bytes.Add(0);
            _bytes.Add(0);
            return offset;
        }

        public byte[] ToBytes() => [.. _bytes];
    }

    [Fact]
    public void Merge_HardRejectsClosedTableAppendsDuplicateKeysMtxCol18CollisionsAndStatsIdEdits()
    {
        InMemoryDat64Source stock = BuildSyntheticStockSource();

        // 1. Hard-reject append on Stats
        DatPatchDocument appendStats = DatPatchDocument.Parse("""
        {
          "schemaVersion": 1,
          "modId": "bad-stats-append",
          "tables": {
            "Stats": {
              "append": [ { "key": "illegal_stat", "fields": { "Id": "my_illegal_stat" } } ]
            }
          }
        }
        """);
        InvalidOperationException statsEx = Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(stock, [appendStats]));
        Assert.Contains("closed table 'Stats'", statsEx.Message, StringComparison.Ordinal);

        // 2. Hard-reject append on ItemClasses
        DatPatchDocument appendItemClasses = DatPatchDocument.Parse("""
        {
          "schemaVersion": 1,
          "modId": "bad-itemclass-append",
          "tables": {
            "ItemClasses": {
              "append": [ { "key": "illegal_class", "fields": { "Id": "MyIllegalClass" } } ]
            }
          }
        }
        """);
        InvalidOperationException icEx = Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(stock, [appendItemClasses]));
        Assert.Contains("closed table 'ItemClasses'", icEx.Message, StringComparison.Ordinal);

        // 3. Hard-reject modifying Stats.Id (checksum preservation!)
        DatPatchDocument modifyStatsId = DatPatchDocument.Parse("""
        {
          "schemaVersion": 1,
          "modId": "bad-stats-id-modify",
          "tables": {
            "Stats": {
              "modify": [ { "rowIndex": 99, "fields": { "Id": "renamed_breaks_checksum" } } ]
            }
          }
        }
        """);
        InvalidOperationException statsIdEx = Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(stock, [modifyStatsId]));
        Assert.Contains("Checksum", statsIdEx.Message, StringComparison.Ordinal);

        // 4. Hard-reject duplicate (table, entryKey) across two mods
        DatPatchDocument dupA = DatPatchDocument.Parse("""
        {
          "schemaVersion": 1,
          "modId": "dup-a",
          "tables": {
            "ClientStrings": { "append": [ { "key": "shared_key", "fields": { "Id": "StrA", "Text": "A" } } ] }
          }
        }
        """);
        DatPatchDocument dupB = DatPatchDocument.Parse("""
        {
          "schemaVersion": 1,
          "modId": "dup-b",
          "tables": {
            "ClientStrings": { "append": [ { "key": "shared_key", "fields": { "Id": "StrB", "Text": "B" } } ] }
          }
        }
        """);
        InvalidOperationException dupEx = Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(stock, [dupA, dupB]));
        Assert.Contains("shared_key", dupEx.Message, StringComparison.Ordinal);

        // 5. Enforce unique MtxTypes.__col18 (offset 137): cloning stock Kiwi1 without overriding __col18 MUST fail,
        //    while overriding via byte offset "@137" with a unique value succeeds!
        DatPatchDocument mtxCollision = DatPatchDocument.Parse("""
        {
          "schemaVersion": 1,
          "modId": "mtx-bad",
          "tables": {
            "MtxTypes": {
              "append": [
                {
                  "key": "pet_mtx",
                  "cloneFromRow": 0,
                  "fields": { "Id": "Metadata/Items/Pets/Mods/NewPet" }
                }
              ]
            }
          }
        }
        """);
        InvalidOperationException mtxEx = Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(stock, [mtxCollision]));
        Assert.Contains("__col18", mtxEx.Message, StringComparison.Ordinal);

        DatPatchDocument mtxValid = DatPatchDocument.Parse("""
        {
          "schemaVersion": 1,
          "modId": "mtx-good",
          "tables": {
            "MtxTypes": {
              "append": [
                {
                  "key": "pet_mtx",
                  "cloneFromRow": 0,
                  "fields": {
                    "Id": "Metadata/Items/Pets/Mods/NewPet",
                    "@137": "NewPetShort"
                  }
                }
              ]
            }
          }
        }
        """);
        DatPatchMergeResult mtxRes = DatPatchMerger.Merge(stock, [mtxValid]);
        Dat64Table mtxTable = Dat64Table.Parse(mtxRes.MergedTables["MtxTypes"]);
        Assert.Equal("NewPetShort", mtxTable.ReadString(1, Dat64SchemaRegistry.MtxTypesShortIdOffset));

        // 6. Hard-reject exceeding 65,535 total rows (u16 ceiling)
        byte[] hugeClientStrings = BuildManyClientStringRows(Dat64SchemaRegistry.MaxTotalRows);
        var hugeSource = new InMemoryDat64Source(new Dictionary<string, byte[]> { ["ClientStrings"] = hugeClientStrings });
        InvalidOperationException ceilingEx = Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(hugeSource, [dupA]));
        Assert.Contains("65535", ceilingEx.Message, StringComparison.Ordinal);

        // 7. Hard-reject dependency cycles
        DatPatchDocument cycA = DatPatchDocument.Parse("""{ "schemaVersion": 1, "modId": "cyc-a", "depends": ["cyc-b"] }""");
        DatPatchDocument cycB = DatPatchDocument.Parse("""{ "schemaVersion": 1, "modId": "cyc-b", "depends": ["cyc-a"] }""");
        InvalidOperationException cycEx = Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(stock, [cycA, cycB]));
        Assert.Contains("cycle", cycEx.Message, StringComparison.OrdinalIgnoreCase);

        // 8. Hard-reject unresolved $ref and cross-table $ref type mismatch
        DatPatchDocument badRef = DatPatchDocument.Parse("""
        {
          "schemaVersion": 1,
          "modId": "bad-ref",
          "tables": {
            "CurrencyItems": {
              "append": [
                { "key": "c1", "fields": { "BaseItemTypesKey": "$ref:BaseItemTypes:does_not_exist" } }
              ]
            }
          }
        }
        """);
        Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(stock, [badRef]));

        DatPatchDocument wrongTableRef = DatPatchDocument.Parse("""
        {
          "schemaVersion": 1,
          "modId": "wrong-ref",
          "tables": {
            "ClientStrings": {
              "append": [ { "key": "s1", "fields": { "Id": "Str1", "Text": "Hi" } } ]
            },
            "CurrencyItems": {
              "append": [ { "key": "c1", "fields": { "BaseItemTypesKey": "$ref:ClientStrings:s1" } } ]
            }
          }
        }
        """);
        InvalidOperationException typeEx = Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(stock, [wrongTableRef]));
        Assert.Contains("mismatch", typeEx.Message, StringComparison.OrdinalIgnoreCase);

        // 9. Hard-reject explicit HASH16 collision against stock (32037) and HASH16 == 0
        DatPatchDocument dupHash16 = DatPatchDocument.Parse("""
        {
          "schemaVersion": 1,
          "modId": "dup-h16",
          "tables": {
            "ItemVisualIdentity": {
              "append": [ { "key": "v1", "fields": { "Id": "Vis1", "HASH16": 32037 } } ]
            }
          }
        }
        """);
        Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(stock, [dupHash16]));

        DatPatchDocument zeroHash16 = DatPatchDocument.Parse("""
        {
          "schemaVersion": 1,
          "modId": "zero-h16",
          "tables": {
            "ItemVisualIdentity": {
              "append": [ { "key": "v1", "fields": { "Id": "Vis1", "HASH16": 0 } } ]
            }
          }
        }
        """);
        Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(stock, [zeroHash16]));

        // 10. Hard-reject modifying forbidden Stats row 464
        DatPatchDocument modRow464 = DatPatchDocument.Parse("""
        {
          "schemaVersion": 1,
          "modId": "bad-mod-464",
          "tables": {
            "Stats": {
              "modify": [ { "rowIndex": 464, "fields": { "IsLocal": true } } ]
            }
          }
        }
        """);
        Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(stock, [modRow464]));
    }

    [Fact]
    public void Cli_MergeDatPatches_EmitsMergedCacheAndRowMapCleanly()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"nativemods-cli-merge-{Guid.NewGuid():N}");
        string stockDir = Path.Combine(tempRoot, "stock");
        string patchesDir = Path.Combine(tempRoot, "patches");
        string outDir = Path.Combine(tempRoot, "merged-cache");

        try
        {
            Directory.CreateDirectory(Path.Combine(stockDir, "Data"));
            Directory.CreateDirectory(patchesDir);

            InMemoryDat64Source stock = BuildSyntheticStockSource();
            foreach (string tbl in new[] { "ClientStrings", "Stats" })
            {
                Assert.True(stock.TryReadTable(tbl, out byte[] bytes));
                File.WriteAllBytes(Path.Combine(stockDir, "Data", $"{tbl}.datc64"), bytes);
            }

            File.WriteAllText(Path.Combine(patchesDir, "alpha.datpatch.json"), """
            {
              "schemaVersion": 1,
              "modId": "cli-alpha",
              "tables": {
                "ClientStrings": {
                  "append": [
                    { "key": "greeting", "fields": { "Id": "CliAlphaGreeting", "Text": "Hello Exile" } }
                  ]
                }
              },
              "allocateDeadStat": [
                {
                  "key": "cli_stat",
                  "description": { "template": "{0:+d} to CLI Testing" }
                }
              ]
            }
            """);

            int exitCode = Program.Main(["merge-dat-patches", "--client", stockDir, "--patches", patchesDir, "--out", outDir]);
            Assert.Equal(0, exitCode);
            Assert.True(File.Exists(Path.Combine(outDir, "content-row-map.json")));
            Assert.True(File.Exists(Path.Combine(outDir, "Data", "ClientStrings.datc64")));
            Assert.True(File.Exists(Path.Combine(outDir, "Data", "Stats.datc64")));
            Assert.True(File.Exists(Path.Combine(outDir, "Metadata", "StatDescriptions", "cli-alpha_custom_stats.txt")));

            ContentRowMap rowMap = ContentRowMap.Parse(File.ReadAllText(Path.Combine(outDir, "content-row-map.json")));
            Assert.Equal(64, rowMap.Digest.Length);
            Assert.Equal(1, rowMap.Tables["ClientStrings"].Entries["greeting"].RowIndex);
            Assert.Equal(99, rowMap.Tables["Stats"].Entries["cli_stat"].RowIndex);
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
    public void Merge_AppendsFullCosmeticChainWithItemisedVisualEffect_AndResolvesCloneFromIdByMtxTypesId()
    {
        var stock = new InMemoryDat64Source(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["MtxTypes"] = BuildStockMtxTypes(),
            ["MtxTypeGameSpecific"] = BuildStockMtxTypeGameSpecific(),
            ["ItemVisualIdentity"] = BuildStockItemVisualIdentity(),
            ["ItemisedVisualEffect"] = BuildStockItemisedVisualEffect(),
        });

        DatPatchDocument patch = DatPatchDocument.Parse("""
        {
          "schemaVersion": 1,
          "modId": "bodyauras-test",
          "tables": {
            "MtxTypes": {
              "append": [
                {
                  "key": "aura_mtx",
                  "cloneFromId": "Metadata/Items/Pets/Kiwi1",
                  "fields": {
                    "Id": "Metadata/Items/MicrotransactionCharacterEffects/CustomBodyAura",
                    "Name": "Custom Body Aura",
                    "@137": "CustomBodyAura"
                  }
                }
              ]
            },
            "MtxTypeGameSpecific": {
              "append": [
                {
                  "key": "aura_gs",
                  "cloneFromRow": 0,
                  "fields": {
                    "Type": "$ref:MtxTypes:aura_mtx",
                    "Category": 16
                  }
                }
              ]
            },
            "ItemVisualIdentity": {
              "append": [
                {
                  "key": "aura_ivi",
                  "cloneFromId": "CurrencyRemoveMod",
                  "fields": {
                    "Id": "CustomBodyAuraIdentity",
                    "EPKFile": "Metadata/Effects/Mods/custom/aura.epk"
                  }
                }
              ]
            },
            "ItemisedVisualEffect": {
              "append": [
                {
                  "key": "aura_ive",
                  "cloneFromId": "Metadata/Items/Pets/Kiwi1",
                  "fields": {
                    "Mtx": "$ref:MtxTypeGameSpecific:aura_gs",
                    "VisualIdentity": "$ref:ItemVisualIdentity:aura_ivi",
                    "ItemClasses": []
                  }
                }
              ]
            }
          }
        }
        """);

        DatPatchMergeResult result = DatPatchMerger.Merge(stock, [patch]);

        Dat64Table mtxTable = Dat64Table.Parse(result.MergedTables["MtxTypes"]);
        Dat64Table gsTable = Dat64Table.Parse(result.MergedTables["MtxTypeGameSpecific"]);
        Dat64Table iviTable = Dat64Table.Parse(result.MergedTables["ItemVisualIdentity"]);
        Dat64Table iveTable = Dat64Table.Parse(result.MergedTables["ItemisedVisualEffect"]);

        Assert.Equal(2, mtxTable.RowCount);
        Assert.Equal(2, gsTable.RowCount);
        Assert.Equal(2, iviTable.RowCount);
        Assert.Equal(2, iveTable.RowCount);

        uint expectedHash = PoeHashing.Hash32("Metadata/Items/MicrotransactionCharacterEffects/CustomBodyAura");
        Assert.Equal(expectedHash, BinaryPrimitives.ReadUInt32LittleEndian(mtxTable.FixedRows.Span.Slice(MaxwellDatPatcher.MtxTypesRowStride + 8, 4)));
        Assert.Equal(expectedHash, BinaryPrimitives.ReadUInt32LittleEndian(gsTable.FixedRows.Span.Slice(MaxwellDatPatcher.MtxTypeGameSpecificRowStride + 16, 4)));

        Assert.Equal(1UL, iveTable.ReadForeignRow(1, 0));   // Mtx -> appended MtxTypeGameSpecific[1]
        Assert.Equal(1UL, iveTable.ReadForeignRow(1, 32));  // VisualIdentity -> appended ItemVisualIdentity[1]
        Assert.Equal(0UL, iveTable.ReadUInt64(1, 64));      // ItemClasses overridden to []
        Assert.Equal(12UL, iveTable.ReadForeignRow(1, 228)); // EffectSlotType preserved from clone

        Assert.Equal(1, result.RowMap.Tables["ItemisedVisualEffect"].Entries["aura_ive"].RowIndex);
    }

    [Fact]
    public void Merge_ItemisedVisualEffect_RejectsDuplicateMtxForeignKeyOnClone()
    {
        var stock = new InMemoryDat64Source(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["MtxTypes"] = BuildStockMtxTypes(),
            ["MtxTypeGameSpecific"] = BuildStockMtxTypeGameSpecific(),
            ["ItemisedVisualEffect"] = BuildStockItemisedVisualEffect(),
        });

        DatPatchDocument patch = DatPatchDocument.Parse("""
        {
          "schemaVersion": 1,
          "modId": "dup-ive-mtx",
          "tables": {
            "ItemisedVisualEffect": {
              "append": [
                {
                  "key": "dup_ive",
                  "cloneFromId": "Metadata/Items/Pets/Kiwi1"
                }
              ]
            }
          }
        }
        """);

        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(stock, [patch]));
        Assert.Contains("ItemisedVisualEffect.Mtx", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Merge_MtxTypeGameSpecific_InheritsHash32FromUntouchedStockMtxTypes()
    {
        using var varMs = new MemoryStream();
        WriteSentinel(varMs);
        byte[] stockGsRow = new byte[MaxwellDatPatcher.MtxTypeGameSpecificRowStride];
        Dat64TablePatcher.WriteForeignRow(stockGsRow, 0, null);
        byte[] stockGs = new Dat64Table(1, MaxwellDatPatcher.MtxTypeGameSpecificRowStride, stockGsRow, varMs.ToArray()).Serialize();

        var stock = new InMemoryDat64Source(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["MtxTypes"] = BuildStockMtxTypes(),
            ["MtxTypeGameSpecific"] = stockGs,
        });

        DatPatchDocument patch = DatPatchDocument.Parse("""
        {
          "schemaVersion": 1,
          "modId": "stock-mtx-hash-test",
          "tables": {
            "MtxTypeGameSpecific": {
              "append": [
                {
                  "key": "kiwi_gs",
                  "fields": {
                    "Type": "$lookup:MtxTypes:Metadata/Items/Pets/Kiwi1",
                    "Category": 16
                  }
                }
              ]
            }
          }
        }
        """);

        DatPatchMergeResult result = DatPatchMerger.Merge(stock, [patch]);
        Dat64Table gsTable = Dat64Table.Parse(result.MergedTables["MtxTypeGameSpecific"]);

        uint expectedHash = PoeHashing.Hash32("Metadata/Items/Pets/Kiwi1");
        Assert.Equal(expectedHash, gsTable.ReadUInt32(1, 16));
        Assert.Equal(expectedHash, result.RowMap.Tables["MtxTypeGameSpecific"].Entries["kiwi_gs"].Hash32);
    }

    [Fact]
    public void Merge_ItemisedVisualEffect_SupportsStockLookupByMtxTypesId_AndDeepCopiesArrays()
    {
        var stock = new InMemoryDat64Source(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["MtxTypes"] = BuildStockMtxTypes(),
            ["MtxTypeGameSpecific"] = BuildStockMtxTypeGameSpecific(),
            ["ItemisedVisualEffect"] = BuildStockItemisedVisualEffect(),
        });

        DatPatchDocument patch = DatPatchDocument.Parse("""
        {
          "schemaVersion": 1,
          "modId": "ive-lookup-test",
          "tables": {
            "ItemisedVisualEffect": {
              "append": [
                {
                  "key": "cloned_ive",
                  "cloneFromId": "Metadata/Items/Pets/Kiwi1",
                  "fields": {
                    "Mtx": 42,
                    "__col22": "$lookup:ItemisedVisualEffect:Metadata/Items/Pets/Kiwi1"
                  }
                }
              ]
            }
          }
        }
        """);

        DatPatchMergeResult result = DatPatchMerger.Merge(stock, [patch]);
        Dat64Table iveTable = Dat64Table.Parse(result.MergedTables["ItemisedVisualEffect"]);

        Assert.Equal(2, iveTable.RowCount);
        Assert.Equal(42UL, iveTable.ReadForeignRow(1, 0));
        Assert.Equal(0, iveTable.ReadInt32(1, 277)); // $lookup:ItemisedVisualEffect:Metadata/Items/Pets/Kiwi1 -> row 0
        Assert.Equal([55UL], iveTable.ReadForeignRowArray(1, 64));
        Assert.NotEqual(iveTable.ReadUInt64(0, 64 + 8), iveTable.ReadUInt64(1, 64 + 8)); // ItemClasses deep-copied
    }

    private static byte[] BuildStockMtxTypeGameSpecific()
    {
        using var varMs = new MemoryStream();
        WriteSentinel(varMs);
        ulong ddsOff = AppendStr(varMs, "Art/2DItems/Effects/Kiwi.dds");

        byte[] row = new byte[MaxwellDatPatcher.MtxTypeGameSpecificRowStride];
        Dat64TablePatcher.WriteForeignRow(row, 0, 0UL);
        Dat64TablePatcher.WriteUInt32(row, 16, PoeHashing.Hash32("Metadata/Items/Pets/Kiwi1"));
        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(20, 8), ddsOff);
        Dat64TablePatcher.WriteInt32(row, 28, 16);
        return new Dat64Table(1, MaxwellDatPatcher.MtxTypeGameSpecificRowStride, row, varMs.ToArray()).Serialize();
    }

    private static byte[] BuildStockItemisedVisualEffect()
    {
        using var varMs = new MemoryStream();
        WriteSentinel(varMs);
        ulong itemClassesOff = AppendForeignRowArray(varMs, [55UL]);

        byte[] row = new byte[281];
        Dat64TablePatcher.WriteForeignRow(row, 0, 0UL);
        Dat64TablePatcher.WriteForeignRow(row, 16, Dat64Table.NullForeignRow);
        Dat64TablePatcher.WriteForeignRow(row, 32, 0UL);
        Dat64TablePatcher.WriteArrayHeader(row, 64, 1UL, itemClassesOff);
        Dat64TablePatcher.WriteForeignRow(row, 228, 12UL);
        return new Dat64Table(1, 281, row, varMs.ToArray()).Serialize();
    }

    private static InMemoryDat64Source BuildSyntheticStockSource()
    {
        return new InMemoryDat64Source(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["ItemVisualIdentity"] = BuildStockItemVisualIdentity(),
            ["BaseItemTypes"] = BuildStockBaseItemTypes(),
            ["CurrencyItems"] = BuildStockCurrencyItems(),
            ["Mods"] = BuildStockMods(),
            ["MtxTypes"] = BuildStockMtxTypes(),
            ["Pet"] = BuildStockPet(),
            ["ClientStrings"] = BuildManyClientStringRows(1),
            ["Stats"] = BuildStockStats23362(),
            ["ItemClasses"] = BuildBlankSingleRow(153),
        });
    }

    private static byte[] BuildStockItemVisualIdentity()
    {
        using var varMs = new MemoryStream();
        WriteSentinel(varMs);
        ulong idOff = AppendStr(varMs, "CurrencyRemoveMod");
        ulong ddsOff = AppendStr(varMs, "Art/2DItems/Currency/AnnullOrb.dds");
        ulong aoOff = AppendStr(varMs, "Metadata/Items/Currency/CurrencyOrb.ao");
        ulong pickupOff = AppendForeignRowArray(varMs, [77UL]);
        ulong smStrOff = AppendStr(varMs, "Art/Models/Test.sm");
        ulong smArrOff = AppendUInt64Array(varMs, [smStrOff]);

        byte[] row = new byte[CurrencyDatPatcher.ItemVisualIdentityRowStride];
        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(0, 8), idOff);
        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(8, 8), ddsOff);
        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(16, 8), aoOff);
        Dat64TablePatcher.WriteForeignRow(row, 24, 33UL);
        Dat64TablePatcher.WriteUInt16(row, 40, 32037);
        Dat64TablePatcher.WriteArrayHeader(row, 226, 1UL, pickupOff);
        Dat64TablePatcher.WriteArrayHeader(row, 242, 1UL, smArrOff);
        return new Dat64Table(1, CurrencyDatPatcher.ItemVisualIdentityRowStride, row, varMs.ToArray()).Serialize();
    }

    private static byte[] BuildStockBaseItemTypes()
    {
        using var varMs = new MemoryStream();
        WriteSentinel(varMs);
        ulong idOff = AppendStr(varMs, "Metadata/Items/Currency/CurrencyRemoveMod");
        ulong nameOff = AppendStr(varMs, "Orb of Annulment");
        ulong inhOff = AppendStr(varMs, "Metadata/Items/Currency/StackableCurrency");
        ulong tagsOff = AppendForeignRowArray(varMs, [1353UL]);

        byte[] row = new byte[CurrencyDatPatcher.BaseItemTypesRowStride];
        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(0, 8), idOff);
        Dat64TablePatcher.WriteForeignRow(row, 8, 30UL);
        Dat64TablePatcher.WriteInt32(row, 24, 1);
        Dat64TablePatcher.WriteInt32(row, 28, 1);
        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(32, 8), nameOff);
        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(40, 8), inhOff);
        Dat64TablePatcher.WriteInt32(row, 48, 35);
        Dat64TablePatcher.WriteArrayHeader(row, 104, 1UL, tagsOff);
        Dat64TablePatcher.WriteInt32(row, 120, 43);
        Dat64TablePatcher.WriteForeignRow(row, 124, 0UL);
        Dat64TablePatcher.WriteUInt32(row, 140, PoeHashing.Hash32("Metadata/Items/Currency/CurrencyRemoveMod"));
        return new Dat64Table(1, CurrencyDatPatcher.BaseItemTypesRowStride, row, varMs.ToArray()).Serialize();
    }

    private static byte[] BuildStockCurrencyItems()
    {
        using var varMs = new MemoryStream();
        WriteSentinel(varMs);
        ulong actOff = AppendStr(varMs, "remove_random_mod");
        ulong dirOff = AppendStr(varMs, "Right click this item then left click on an item.");
        ulong descOff = AppendStr(varMs, "Removes a random modifier from an item");
        ulong usageOff = AppendForeignRowArray(varMs, [99UL]);

        byte[] row = new byte[CurrencyDatPatcher.CurrencyItemsRowStride];
        Dat64TablePatcher.WriteForeignRow(row, 0, 0UL);
        Dat64TablePatcher.WriteInt32(row, 16, 20);
        Dat64TablePatcher.WriteInt32(row, 20, 2);
        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(24, 8), actOff);
        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(32, 8), dirOff);
        Dat64TablePatcher.WriteForeignRow(row, 40, null);
        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(56, 8), descOff);
        Dat64TablePatcher.WriteArrayHeader(row, 64, 1UL, usageOff);
        Dat64TablePatcher.WriteInt32(row, 129, 10000);
        return new Dat64Table(1, CurrencyDatPatcher.CurrencyItemsRowStride, row, varMs.ToArray()).Serialize();
    }

    private static byte[] BuildStockMods()
    {
        using var varMs = new MemoryStream();
        WriteSentinel(varMs);
        ulong idOff = AppendStr(varMs, "Strength1");
        ulong nameOff = AppendStr(varMs, "of the Brute");
        ulong famOff = AppendForeignRowArray(varMs, [5UL]);
        ulong swTagsOff = AppendForeignRowArray(varMs, [10UL, 20UL]);
        ulong swValsOff = AppendInt32Array(varMs, [1000, 500]);

        byte[] row = new byte[654];
        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(0, 8), idOff);
        Dat64TablePatcher.WriteUInt16(row, 8, 22100);
        Dat64TablePatcher.WriteForeignRow(row, 10, 0UL);
        Dat64TablePatcher.WriteInt32(row, 26, 1);
        Dat64TablePatcher.WriteForeignRow(row, 30, 0UL);
        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(98, 8), nameOff);
        Dat64TablePatcher.WriteArrayHeader(row, 110, 1UL, famOff);
        Dat64TablePatcher.WriteArrayHeader(row, 158, 2UL, swTagsOff);
        Dat64TablePatcher.WriteArrayHeader(row, 174, 2UL, swValsOff);
        Dat64TablePatcher.WriteUInt32(row, 613, PoeHashing.Hash32("Strength1"));
        return new Dat64Table(1, 654, row, varMs.ToArray()).Serialize();
    }

    private static byte[] BuildStockMtxTypes()
    {
        using var varMs = new MemoryStream();
        WriteSentinel(varMs);
        ulong idOff = AppendStr(varMs, "Metadata/Items/Pets/Kiwi1");
        ulong nameOff = AppendStr(varMs, "Kiwi Pet");
        ulong shortOff = AppendStr(varMs, "Kiwi1");

        byte[] row = new byte[MaxwellDatPatcher.MtxTypesRowStride];
        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(0, 8), idOff);
        Dat64TablePatcher.WriteUInt32(row, 8, PoeHashing.Hash32("Metadata/Items/Pets/Kiwi1"));
        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(12, 8), nameOff);
        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(Dat64SchemaRegistry.MtxTypesShortIdOffset, 8), shortOff);
        return new Dat64Table(1, MaxwellDatPatcher.MtxTypesRowStride, row, varMs.ToArray()).Serialize();
    }

    private static byte[] BuildStockPet()
    {
        using var varMs = new MemoryStream();
        WriteSentinel(varMs);
        ulong idOff = AppendStr(varMs, "Metadata/Pet/Kiwi/Basic");
        ulong col7Off = AppendForeignRowArray(varMs, [1UL]);
        ulong skillsOff = AppendForeignRowArray(varMs, [42UL, 43UL]);

        byte[] row = new byte[MaxwellDatPatcher.PetRowStride];
        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(0, 8), idOff);
        Dat64TablePatcher.WriteForeignRow(row, 8, 0UL);
        Dat64TablePatcher.WriteUInt32(row, 24, 0x7C5A9464u);
        Dat64TablePatcher.WriteUInt16(row, 28, 0xE83E);
        Dat64TablePatcher.WriteArrayHeader(row, MaxwellDatPatcher.PetCol7Offset, 1UL, col7Off);
        Dat64TablePatcher.WriteArrayHeader(row, MaxwellDatPatcher.PetSkillsOffset, 2UL, skillsOff);
        return new Dat64Table(1, MaxwellDatPatcher.PetRowStride, row, varMs.ToArray()).Serialize();
    }

    private static byte[] BuildStockStats23362()
    {
        const int rowCount = Dat64SchemaRegistry.StockStatsRowCount329;
        const int stride = 105;

        using var varMs = new MemoryStream(8192);
        WriteSentinel(varMs);
        ulong emptyStrOff = AppendStr(varMs, string.Empty);

        byte[] fixedRows = new byte[rowCount * stride];
        for (int r = 0; r < rowCount; r++)
        {
            Span<byte> row = fixedRows.AsSpan(r * stride, stride);
            BinaryPrimitives.WriteUInt64LittleEndian(row[0..8], emptyStrOff);
        }

        // Populate row 0, forbidden row 464, and all 30 verified dead slots with authentic stock-like IDs & HASH32s
        void SetStatRow(int r, string id)
        {
            ulong off = AppendStr(varMs, id);
            Span<byte> row = fixedRows.AsSpan(r * stride, stride);
            BinaryPrimitives.WriteUInt64LittleEndian(row[0..8], off);
            BinaryPrimitives.WriteUInt32LittleEndian(row.Slice(34, 4), PoeHashing.Hash32(id));
        }

        SetStatRow(0, "stock_stat_0");
        SetStatRow(464, "dummy_stat_display_nothing");
        foreach (int deadRow in Dat64SchemaRegistry.DeadStatSlots)
        {
            SetStatRow(deadRow, $"old_do_not_use_slot_{deadRow.ToString(CultureInfo.InvariantCulture)}");
        }

        return new Dat64Table(rowCount, stride, fixedRows, varMs.ToArray()).Serialize();
    }

    private static byte[] BuildManyClientStringRows(int rowCount)
    {
        const int stride = 52;
        using var varMs = new MemoryStream(256);
        WriteSentinel(varMs);
        ulong emptyOff = AppendStr(varMs, string.Empty);
        ulong id0Off = AppendStr(varMs, "GameName");
        ulong text0Off = AppendStr(varMs, "Path of Exile");

        byte[] fixedRows = new byte[rowCount * stride];
        for (int r = 0; r < rowCount; r++)
        {
            Span<byte> row = fixedRows.AsSpan(r * stride, stride);
            BinaryPrimitives.WriteUInt64LittleEndian(row[0..8], r == 0 ? id0Off : emptyOff);
            BinaryPrimitives.WriteUInt64LittleEndian(row[8..16], r == 0 ? text0Off : emptyOff);
        }

        return new Dat64Table(rowCount, stride, fixedRows, varMs.ToArray()).Serialize();
    }

    [Fact]
    public void Phase5FourNewAppendableTables_SchemaLookupLiveBundles2StrideAndMergeRoundTrip()
    {
        Dat64SchemaRegistry schema = Dat64SchemaRegistry.LoadDefault329();
        (string TableName, string BundlePath, int ExpectedStride, int ExpectedColumns)[] tables =
        [
            ("MinimapIcons", "data/minimapicons.datc64", 34, 9),
            ("BuffVisuals", "data/buffvisuals.datc64", 244, 24),
            ("NPCTalk", "data/npctalk.datc64", 389, 38),
            ("Words", "data/words.datc64", 64, 7),
        ];

        foreach ((string tableName, _, int expectedStride, int expectedColumns) in tables)
        {
            Assert.Contains(tableName, Dat64SchemaRegistry.AppendableRegistryTables);
            Dat64TableSchema tableSchema = schema.GetRequiredTable(tableName);
            Assert.Equal(expectedStride, tableSchema.RowStride);
            Assert.Equal(expectedColumns, tableSchema.Columns.Count);
        }

        // Verify exact row-stride match against live 3.29.3d Bundles2 when available on disk.
        string liveClientDir = Environment.GetEnvironmentVariable("LOCALEXILE_STOCK_CLIENT_DIR")
            ?? "/home/nam/Git/LocalExile/Client";
        if (File.Exists(Path.Combine(liveClientDir, "Bundles2", "_.index.bin")))
        {
            using Bundles2Reader bundles = Bundles2Reader.Open(liveClientDir);
            foreach ((string tableName, string bundlePath, int expectedStride, _) in tables)
            {
                byte[] raw = bundles.ReadFile(bundlePath);
                Dat64Table parsed = Dat64Table.Parse(raw);
                Assert.True(parsed.RowCount > 0, $"Live {bundlePath} should have rows.");
                Assert.Equal(expectedStride, parsed.RowStride);
            }
        }

        // Synthetic stock source for deterministic DatPatchMerger append round-trip across all 4 tables.
        var stock = new InMemoryDat64Source(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["MinimapIcons"] = BuildStockMinimapIcons(),
            ["BuffVisuals"] = BuildStockBuffVisuals(),
            ["NPCTalk"] = BuildStockNpcTalk(),
            ["Words"] = BuildStockWords(),
        });

        DatPatchDocument patch = DatPatchDocument.Parse("""
        {
          "schemaVersion": 1,
          "modId": "mod-league-tables",
          "tables": {
            "MinimapIcons": {
              "append": [
                {
                  "key": "custom_altar_icon",
                  "cloneFromId": "Shrine",
                  "fields": {
                    "Id": "CustomLeagueAltar",
                    "MinimapIconRadius": 18,
                    "LargemapIconRadius": 24,
                    "MinimapIconPointerMaxDistance": 600
                  }
                }
              ]
            },
            "BuffVisuals": {
              "append": [
                {
                  "key": "custom_league_buff_vis",
                  "cloneFromId": "StockBuffVisual",
                  "fields": {
                    "Id": "CustomLeagueBuffVisual",
                    "BuffDDSFile": "Art/2DArt/BuffIcons/CustomLeagueBuff.dds",
                    "BuffName": "League Surge",
                    "BuffDescription": "Empowered by the custom league altar."
                  }
                }
              ]
            },
            "NPCTalk": {
              "append": [
                {
                  "key": "custom_npc_greeting",
                  "cloneFromRow": 0,
                  "fields": {
                    "DialogueOption": "Tell me about the Custom League",
                    "Script": "custom_league_intro"
                  }
                }
              ]
            },
            "Words": {
              "append": [
                {
                  "key": "custom_unique_word",
                  "cloneFromId": "StockWord",
                  "fields": {
                    "Text": "Aetherbound",
                    "Text2": "Aetherbound",
                    "Inflection": "N"
                  }
                }
              ]
            }
          }
        }
        """);

        DatPatchMergeResult result = DatPatchMerger.Merge(stock, [patch], schema);
        Assert.Equal(4, result.MergedTables.Count);
        Assert.Equal(1, result.RowMap.Tables["MinimapIcons"].Entries["custom_altar_icon"].RowIndex);
        Assert.Equal(1, result.RowMap.Tables["BuffVisuals"].Entries["custom_league_buff_vis"].RowIndex);
        Assert.Equal(1, result.RowMap.Tables["NPCTalk"].Entries["custom_npc_greeting"].RowIndex);
        Assert.Equal(1, result.RowMap.Tables["Words"].Entries["custom_unique_word"].RowIndex);

        Dat64Table mergedIcons = Dat64Table.Parse(result.MergedTables["MinimapIcons"]);
        Assert.Equal(2, mergedIcons.RowCount);
        Assert.Equal(34, mergedIcons.RowStride);
        Assert.Equal("CustomLeagueAltar", mergedIcons.ReadString(1, 0));
        Assert.Equal(18, mergedIcons.ReadInt32(1, 8));
        Assert.Equal(24, mergedIcons.ReadInt32(1, 12));
        Assert.Equal(600, mergedIcons.ReadInt32(1, 18));

        Dat64Table mergedBuffs = Dat64Table.Parse(result.MergedTables["BuffVisuals"]);
        Assert.Equal(2, mergedBuffs.RowCount);
        Assert.Equal(244, mergedBuffs.RowStride);
        Assert.Equal("CustomLeagueBuffVisual", mergedBuffs.ReadString(1, 0));
        Assert.Equal("Art/2DArt/BuffIcons/CustomLeagueBuff.dds", mergedBuffs.ReadString(1, 8));
        Assert.Equal("League Surge", mergedBuffs.ReadString(1, 65));
        Assert.Equal("Empowered by the custom league altar.", mergedBuffs.ReadString(1, 105));

        Dat64Table mergedNpcTalk = Dat64Table.Parse(result.MergedTables["NPCTalk"]);
        Assert.Equal(2, mergedNpcTalk.RowCount);
        Assert.Equal(389, mergedNpcTalk.RowStride);
        Assert.Equal("Tell me about the Custom League", mergedNpcTalk.ReadString(1, 20));
        Assert.Equal("custom_league_intro", mergedNpcTalk.ReadString(1, 76));

        Dat64Table mergedWords = Dat64Table.Parse(result.MergedTables["Words"]);
        Assert.Equal(2, mergedWords.RowCount);
        Assert.Equal(64, mergedWords.RowStride);
        Assert.Equal("Aetherbound", mergedWords.ReadString(1, 4));
        Assert.Equal(PoeHashing.Hash32("Aetherbound"), mergedWords.ReadUInt32(1, 44));
        Assert.Equal("Aetherbound", mergedWords.ReadString(1, 48));
        Assert.Equal("N", mergedWords.ReadString(1, 56));
    }

    private static byte[] BuildStockMinimapIcons()
    {
        using var varMs = new MemoryStream();
        WriteSentinel(varMs);
        ulong idOff = AppendStr(varMs, "Shrine");
        byte[] row = new byte[34];
        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(0, 8), idOff);
        Dat64TablePatcher.WriteInt32(row, 8, 12);
        Dat64TablePatcher.WriteInt32(row, 12, 16);
        Dat64TablePatcher.WriteInt32(row, 18, 400);
        return new Dat64Table(1, 34, row, varMs.ToArray()).Serialize();
    }

    private static byte[] BuildStockBuffVisuals()
    {
        using var varMs = new MemoryStream();
        WriteSentinel(varMs);
        ulong idOff = AppendStr(varMs, "StockBuffVisual");
        ulong ddsOff = AppendStr(varMs, "Art/2DArt/BuffIcons/Stock.dds");
        ulong nameOff = AppendStr(varMs, "Stock Buff");
        ulong descOff = AppendStr(varMs, "Stock description");
        ulong emptyOff = AppendStr(varMs, string.Empty);
        byte[] row = new byte[244];
        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(0, 8), idOff);
        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(8, 8), ddsOff);
        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(65, 8), nameOff);
        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(105, 8), descOff);
        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(113, 8), emptyOff);
        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(122, 8), emptyOff);
        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(210, 8), emptyOff);
        return new Dat64Table(1, 244, row, varMs.ToArray()).Serialize();
    }

    private static byte[] BuildStockNpcTalk()
    {
        using var varMs = new MemoryStream();
        WriteSentinel(varMs);
        ulong optOff = AppendStr(varMs, "Introduction");
        ulong scriptOff = AppendStr(varMs, "intro");
        ulong emptyOff = AppendStr(varMs, string.Empty);
        byte[] row = new byte[389];
        Dat64TablePatcher.WriteForeignRow(row, 0, 1UL);
        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(20, 8), optOff);
        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(76, 8), scriptOff);
        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(164, 8), emptyOff);
        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(252, 8), emptyOff);
        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(381, 8), emptyOff);
        return new Dat64Table(1, 389, row, varMs.ToArray()).Serialize();
    }

    private static byte[] BuildStockWords()
    {
        using var varMs = new MemoryStream();
        WriteSentinel(varMs);
        ulong textOff = AppendStr(varMs, "StockWord");
        ulong emptyOff = AppendStr(varMs, string.Empty);
        byte[] row = new byte[64];
        Dat64TablePatcher.WriteInt32(row, 0, 1);
        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(4, 8), textOff);
        Dat64TablePatcher.WriteUInt32(row, 44, PoeHashing.Hash32("StockWord"));
        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(48, 8), textOff);
        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(56, 8), emptyOff);
        return new Dat64Table(1, 64, row, varMs.ToArray()).Serialize();
    }

    private static byte[] BuildBlankSingleRow(int stride)
    {
        using var varMs = new MemoryStream(32);
        WriteSentinel(varMs);
        AppendStr(varMs, string.Empty);
        return new Dat64Table(1, stride, new byte[stride], varMs.ToArray()).Serialize();
    }

    private static void WriteSentinel(MemoryStream ms)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(buf, Dat64Table.Sentinel);
        ms.Write(buf);
    }

    private static ulong AppendStr(MemoryStream ms, string s)
    {
        ulong off = (ulong)ms.Length;
        ms.Write(Encoding.Unicode.GetBytes(s));
        ms.Write([0, 0, 0, 0]);
        return off;
    }

    private static ulong AppendForeignRowArray(MemoryStream ms, ulong[] values)
    {
        ulong off = (ulong)ms.Length;
        Span<byte> buf = stackalloc byte[16];
        foreach (ulong v in values)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(buf[..8], v);
            BinaryPrimitives.WriteUInt64LittleEndian(buf[8..16], 0UL);
            ms.Write(buf);
        }

        return off;
    }

    [Fact]
    public void Merge_ItemTypeCompanionTables_AppendAndWarnWhenMissing()
    {
        Dat64SchemaRegistry registry = Dat64SchemaRegistry.LoadDefault329();
        Dat64TableSchema baseSchema = registry.GetRequiredTable("BaseItemTypes");
        Dat64TableSchema armourSchema = registry.GetRequiredTable("ArmourTypes");
        Dat64TableSchema flaskSchema = registry.GetRequiredTable("Flasks");
        Dat64TableSchema weaponSchema = registry.GetRequiredTable("WeaponTypes");
        Dat64TableSchema shieldSchema = registry.GetRequiredTable("ShieldTypes");

        byte[] baseStock = BuildItemBaseTypes(baseSchema);
        byte[] armourStock = BuildCompanionTable(armourSchema, [0, 1]);
        byte[] shieldStock = BuildCompanionTable(shieldSchema, [1]);
        byte[] flaskStock = BuildFlaskStock(flaskSchema, baseRow: 2);
        byte[] weaponStock = BuildWeaponStock(weaponSchema, baseRow: 3);

        var source = new InMemoryDat64Source(new Dictionary<string, byte[]>
        {
            ["BaseItemTypes"] = baseStock,
            ["ArmourTypes"] = armourStock,
            ["ShieldTypes"] = shieldStock,
            ["Flasks"] = flaskStock,
            ["WeaponTypes"] = weaponStock,
        });

        // 1. Appending BaseItemTypes rows cloned from armour, shield, flask, and weapon bases without companions warns.
        var missingPatch = DatPatchDocument.Parse("""
            {
              "schemaVersion": 1,
              "modId": "test.missing",
              "tables": {
                "BaseItemTypes": {
                  "append": [
                    {
                      "key": "custom_body_missing",
                      "cloneFromId": "Metadata/Items/Armours/BodyArmours/BodyStr15",
                      "fields": {
                        "Id": "Metadata/Items/Armours/BodyArmours/CustomMissing",
                        "Name": "Custom Missing"
                      }
                    },
                    {
                      "key": "custom_shield_missing",
                      "cloneFromId": "Metadata/Items/Armours/Shields/ShieldStr1",
                      "fields": {
                        "Id": "Metadata/Items/Armours/Shields/CustomShieldMissing",
                        "Name": "Custom Shield Missing"
                      }
                    },
                    {
                      "key": "custom_flask_missing",
                      "cloneFromId": "Metadata/Items/Flasks/FlaskUtility1",
                      "fields": {
                        "Id": "Metadata/Items/Flasks/CustomFlaskMissing",
                        "Name": "Custom Flask Missing"
                      }
                    },
                    {
                      "key": "custom_weapon_missing",
                      "cloneFromId": "Metadata/Items/Weapons/OneHandWeapons/OneHandSwords/OneHandSword1",
                      "fields": {
                        "Id": "Metadata/Items/Weapons/OneHandWeapons/OneHandSwords/CustomSwordMissing",
                        "Name": "Custom Sword Missing"
                      }
                    }
                  ]
                }
              }
            }
            """);
        DatPatchMergeResult missingResult = DatPatchMerger.Merge(source, [missingPatch], registry);
        Assert.Contains(
            missingResult.Warnings,
            w => w.Contains("ArmourTypes", StringComparison.Ordinal) &&
                 w.Contains("custom_body_missing", StringComparison.Ordinal));
        Assert.Contains(
            missingResult.Warnings,
            w => w.Contains("ArmourTypes", StringComparison.Ordinal) &&
                 w.Contains("custom_shield_missing", StringComparison.Ordinal));
        Assert.Contains(
            missingResult.Warnings,
            w => w.Contains("ShieldTypes", StringComparison.Ordinal) &&
                 w.Contains("custom_shield_missing", StringComparison.Ordinal));
        Assert.Contains(
            missingResult.Warnings,
            w => w.Contains("Flasks", StringComparison.Ordinal) &&
                 w.Contains("custom_flask_missing", StringComparison.Ordinal));
        Assert.Contains(
            missingResult.Warnings,
            w => w.Contains("WeaponTypes", StringComparison.Ordinal) &&
                 w.Contains("custom_weapon_missing", StringComparison.Ordinal));

        // 2. Appending all 4 companion tables via cloneFromId FK chain and $ref succeeds with zero warnings.
        var pairedPatch = DatPatchDocument.Parse("""
            {
              "schemaVersion": 1,
              "modId": "test.paired",
              "tables": {
                "BaseItemTypes": {
                  "append": [
                    {
                      "key": "custom_body",
                      "cloneFromId": "Metadata/Items/Armours/BodyArmours/BodyStr15",
                      "fields": {
                        "Id": "Metadata/Items/Armours/BodyArmours/CustomBody",
                        "Name": "Custom Body"
                      }
                    },
                    {
                      "key": "custom_shield",
                      "cloneFromId": "Metadata/Items/Armours/Shields/ShieldStr1",
                      "fields": {
                        "Id": "Metadata/Items/Armours/Shields/CustomShield",
                        "Name": "Custom Shield"
                      }
                    },
                    {
                      "key": "custom_flask",
                      "cloneFromId": "Metadata/Items/Flasks/FlaskUtility1",
                      "fields": {
                        "Id": "Metadata/Items/Flasks/CustomFlask",
                        "Name": "Custom Flask"
                      }
                    },
                    {
                      "key": "custom_weapon",
                      "cloneFromId": "Metadata/Items/Weapons/OneHandWeapons/OneHandSwords/OneHandSword1",
                      "fields": {
                        "Id": "Metadata/Items/Weapons/OneHandWeapons/OneHandSwords/CustomSword",
                        "Name": "Custom Sword"
                      }
                    }
                  ]
                },
                "ArmourTypes": {
                  "append": [
                    {
                      "key": "custom_body_armour",
                      "cloneFromId": "Metadata/Items/Armours/BodyArmours/BodyStr15",
                      "fields": {
                        "BaseItemTypesKey": "$ref:BaseItemTypes:custom_body",
                        "ArmourMin": 500,
                        "ArmourMax": 600
                      }
                    },
                    {
                      "key": "custom_shield_armour",
                      "cloneFromId": "Metadata/Items/Armours/Shields/ShieldStr1",
                      "fields": {
                        "BaseItemTypesKey": "$ref:BaseItemTypes:custom_shield",
                        "ArmourMin": 200,
                        "ArmourMax": 250
                      }
                    }
                  ]
                },
                "ShieldTypes": {
                  "append": [
                    {
                      "key": "custom_shield_block",
                      "cloneFromId": "Metadata/Items/Armours/Shields/ShieldStr1",
                      "fields": {
                        "BaseItemTypesKey": "$ref:BaseItemTypes:custom_shield",
                        "Block": 30
                      }
                    }
                  ]
                },
                "Flasks": {
                  "append": [
                    {
                      "key": "custom_flask_row",
                      "cloneFromId": "Metadata/Items/Flasks/FlaskUtility1",
                      "fields": {
                        "BaseItemTypesKey": "$ref:BaseItemTypes:custom_flask",
                        "Name": "Custom Utility Flask",
                        "RecoveryTime": 75
                      }
                    }
                  ]
                },
                "WeaponTypes": {
                  "append": [
                    {
                      "key": "custom_weapon_row",
                      "cloneFromId": "Metadata/Items/Weapons/OneHandWeapons/OneHandSwords/OneHandSword1",
                      "fields": {
                        "BaseItemTypesKey": "$ref:BaseItemTypes:custom_weapon",
                        "DamageMin": 40,
                        "DamageMax": 80
                      }
                    }
                  ]
                }
              }
            }
            """);
        DatPatchMergeResult pairedResult = DatPatchMerger.Merge(source, [pairedPatch], registry);
        Assert.Empty(pairedResult.Warnings);
        Dat64Table mergedArmour = Dat64Table.Parse(pairedResult.MergedTables["ArmourTypes"]);
        Dat64Table mergedShield = Dat64Table.Parse(pairedResult.MergedTables["ShieldTypes"]);
        Dat64Table mergedFlask = Dat64Table.Parse(pairedResult.MergedTables["Flasks"]);
        Dat64Table mergedWeapon = Dat64Table.Parse(pairedResult.MergedTables["WeaponTypes"]);
        Assert.Equal(4, mergedArmour.RowCount);
        Assert.Equal(2, mergedShield.RowCount);
        Assert.Equal(2, mergedFlask.RowCount);
        Assert.Equal(2, mergedWeapon.RowCount);
        Assert.Equal(500, mergedArmour.ReadInt32(2, 16));
        Assert.Equal(30, mergedShield.ReadInt32(1, 16));
        Assert.Equal(4, mergedFlask.ReadInt32(1, 24));
        Assert.Equal(75, mergedFlask.ReadInt32(1, 36));
        Assert.Equal([40, 5], ReadInt32Array(mergedFlask, 1, 56));
        Assert.Equal([40, 5], ReadInt32Array(mergedFlask, 1, 76));
        Assert.Equal(40, mergedWeapon.ReadInt32(1, 24));
        Assert.Equal(80, mergedWeapon.ReadInt32(1, 28));

        // 3. Repointing a stock companion row does not suppress missing-companion warnings for clones of its template.
        var repointPatch = DatPatchDocument.Parse("""
            {
              "schemaVersion": 1,
              "modId": "test.repoint",
              "tables": {
                "BaseItemTypes": {
                  "append": [
                    {
                      "key": "custom_body_after_repoint",
                      "cloneFromId": "Metadata/Items/Armours/BodyArmours/BodyStr15",
                      "fields": {
                        "Id": "Metadata/Items/Armours/BodyArmours/CustomRepointed",
                        "Name": "Custom Repointed"
                      }
                    }
                  ]
                },
                "ArmourTypes": {
                  "modify": [
                    {
                      "rowIndex": 0,
                      "fields": { "BaseItemTypesKey": null }
                    }
                  ]
                }
              }
            }
            """);
        DatPatchMergeResult repointResult = DatPatchMerger.Merge(source, [repointPatch], registry);
        Assert.Contains(
            repointResult.Warnings,
            w => w.Contains("ArmourTypes", StringComparison.Ordinal) &&
                 w.Contains("custom_body_after_repoint", StringComparison.Ordinal));

        // 4. Malformed untouched companion table warns on cloned append without aborting, and is skipped on blank.
        var malformedSource = new InMemoryDat64Source(new Dictionary<string, byte[]>
        {
            ["BaseItemTypes"] = baseStock,
            ["ArmourTypes"] = [1, 2, 3],
        });
        var blankPatch = DatPatchDocument.Parse("""
            {
              "schemaVersion": 1,
              "modId": "test.blank",
              "tables": {
                "BaseItemTypes": {
                  "append": [
                    {
                      "key": "blank_item",
                      "fields": {
                        "Id": "Metadata/Items/Currency/BlankTest",
                        "Name": "Blank Test"
                      }
                    }
                  ]
                }
              }
            }
            """);
        DatPatchMergeResult blankResult = DatPatchMerger.Merge(malformedSource, [blankPatch], registry);
        Assert.Empty(blankResult.Warnings);

        var malformedClonedResult = DatPatchMerger.Merge(malformedSource, [missingPatch], registry);
        Assert.Contains(
            malformedClonedResult.Warnings,
            w => w.Contains("Skipped missing-companion check for 'ArmourTypes'", StringComparison.Ordinal));

        static byte[] BuildItemBaseTypes(Dat64TableSchema schema)
        {
            using var varMs = new MemoryStream();
            WriteSentinel(varMs);
            (string Id, string Name, int Class)[] items =
            [
                ("Metadata/Items/Armours/BodyArmours/BodyStr15", "Astral Plate", 101),
                ("Metadata/Items/Armours/Shields/ShieldStr1", "Splintered Tower Shield", 102),
                ("Metadata/Items/Flasks/FlaskUtility1", "Ruby Flask", 103),
                ("Metadata/Items/Weapons/OneHandWeapons/OneHandSwords/OneHandSword1", "Rusted Sword", 104),
            ];
            byte[] fixedRows = new byte[items.Length * schema.RowStride];
            for (int i = 0; i < items.Length; i++)
            {
                Span<byte> row = fixedRows.AsSpan(i * schema.RowStride, schema.RowStride);
                ulong idOff = AppendStr(varMs, items[i].Id);
                ulong nameOff = AppendStr(varMs, items[i].Name);
                BinaryPrimitives.WriteUInt64LittleEndian(row[..8], idOff);
                Dat64TablePatcher.WriteForeignRow(row, 8, (ulong)items[i].Class);
                Dat64TablePatcher.WriteInt32(row, 24, 2);
                Dat64TablePatcher.WriteInt32(row, 28, 3);
                BinaryPrimitives.WriteUInt64LittleEndian(row.Slice(32, 8), nameOff);
                Dat64TablePatcher.WriteUInt32(row, 140, PoeHashing.Hash32Seed0(items[i].Id));
            }
            return new Dat64Table(items.Length, schema.RowStride, fixedRows, varMs.ToArray()).Serialize();
        }

        static byte[] BuildCompanionTable(Dat64TableSchema schema, int[] baseRows)
        {
            using var varMs = new MemoryStream();
            WriteSentinel(varMs);
            byte[] fixedRows = new byte[baseRows.Length * schema.RowStride];
            for (int i = 0; i < baseRows.Length; i++)
            {
                Span<byte> row = fixedRows.AsSpan(i * schema.RowStride, schema.RowStride);
                Dat64TablePatcher.WriteForeignRow(row, 0, (ulong)baseRows[i]);
            }
            return new Dat64Table(baseRows.Length, schema.RowStride, fixedRows, varMs.ToArray()).Serialize();
        }

        static byte[] BuildFlaskStock(Dat64TableSchema schema, int baseRow)
        {
            using var varMs = new MemoryStream();
            WriteSentinel(varMs);
            ulong nameOff = AppendStr(varMs, "Ruby Flask");
            ulong buffVals1Off = AppendInt32Array(varMs, [40, 5]);
            ulong buffVals2Off = AppendInt32Array(varMs, [40, 5]);
            byte[] row = new byte[schema.RowStride];
            Dat64TablePatcher.WriteForeignRow(row, 0, (ulong)baseRow);
            BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(16, 8), nameOff);
            Dat64TablePatcher.WriteInt32(row, 24, 4);
            Dat64TablePatcher.WriteInt32(row, 36, 80);
            Dat64TablePatcher.WriteForeignRow(row, 40, 117UL);
            Dat64TablePatcher.WriteArrayHeader(row, 56, 2UL, buffVals1Off);
            Dat64TablePatcher.WriteInt32(row, 72, 55);
            Dat64TablePatcher.WriteArrayHeader(row, 76, 2UL, buffVals2Off);
            return new Dat64Table(1, schema.RowStride, row, varMs.ToArray()).Serialize();
        }

        static byte[] BuildWeaponStock(Dat64TableSchema schema, int baseRow)
        {
            using var varMs = new MemoryStream();
            WriteSentinel(varMs);
            byte[] row = new byte[schema.RowStride];
            Dat64TablePatcher.WriteForeignRow(row, 0, (ulong)baseRow);
            Dat64TablePatcher.WriteInt32(row, 16, 500);
            Dat64TablePatcher.WriteInt32(row, 20, 667);
            Dat64TablePatcher.WriteInt32(row, 24, 10);
            Dat64TablePatcher.WriteInt32(row, 28, 20);
            Dat64TablePatcher.WriteInt32(row, 32, 11);
            return new Dat64Table(1, schema.RowStride, row, varMs.ToArray()).Serialize();
        }

        static int[] ReadInt32Array(Dat64Table table, int row, int offset)
        {
            int count = checked((int)table.ReadUInt64(row, offset));
            int start = checked((int)table.ReadUInt64(row, offset + 8));
            int[] values = new int[count];
            for (int i = 0; i < count; i++)
            {
                values[i] = BinaryPrimitives.ReadInt32LittleEndian(
                    table.VariableSection.Span.Slice(start + (i * 4), 4));
            }
            return values;
        }
    }

    private static ulong AppendUInt64Array(MemoryStream ms, ulong[] values)
    {
        ulong off = (ulong)ms.Length;
        Span<byte> buf = stackalloc byte[8];
        foreach (ulong v in values)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(buf, v);
            ms.Write(buf);
        }

        return off;
    }

    private static ulong AppendInt32Array(MemoryStream ms, int[] values)
    {
        ulong off = (ulong)ms.Length;
        Span<byte> buf = stackalloc byte[4];
        foreach (int v in values)
        {
            BinaryPrimitives.WriteInt32LittleEndian(buf, v);
            ms.Write(buf);
        }

        return off;
    }

    [Fact]
    public void Merge_FragmentStashTabLayout_AppendsUnaliasedForeignRowArrayAndResolvesBaseItemTypeRef()
    {
        Dat64SchemaRegistry schema = Dat64SchemaRegistry.LoadDefault329();
        Dat64TableSchema fragSchema = schema.GetRequiredTable("FragmentStashTabLayout");
        Assert.Equal(72, fragSchema.RowStride);

        using var varMs = new MemoryStream();
        WriteSentinel(varMs);
        ulong idOff = AppendStr(varMs, "Metadata/Items/MapFragments/ResplendenceAllflamePack");
        ulong artOff = AppendStr(varMs, "Art/2DArt/UIImages/InGame/MTX/FragmentTab/TestSlot");
        ulong storedItemsOff = AppendForeignRowArray(varMs, [0UL, 0UL]);

        byte[] fragRow = new byte[72];
        BinaryPrimitives.WriteUInt64LittleEndian(fragRow.AsSpan(0, 8), idOff);
        BinaryPrimitives.WriteInt32LittleEndian(fragRow.AsSpan(8, 4), 278);   // XOffset
        BinaryPrimitives.WriteInt32LittleEndian(fragRow.AsSpan(12, 4), 364);  // YOffset
        BinaryPrimitives.WriteInt32LittleEndian(fragRow.AsSpan(16, 4), 3);    // FirstSlotIndex
        BinaryPrimitives.WriteInt32LittleEndian(fragRow.AsSpan(20, 4), 1);    // Width
        BinaryPrimitives.WriteInt32LittleEndian(fragRow.AsSpan(24, 4), 1);    // Height
        BinaryPrimitives.WriteInt32LittleEndian(fragRow.AsSpan(29, 4), 4);    // Tab
        BinaryPrimitives.WriteInt32LittleEndian(fragRow.AsSpan(33, 4), 75);   // SlotSize
        BinaryPrimitives.WriteInt32LittleEndian(fragRow.AsSpan(38, 4), 1);    // Subtab
        Dat64TablePatcher.WriteArrayHeader(fragRow, 42, 2UL, storedItemsOff); // StoredItems (multi-element)
        BinaryPrimitives.WriteUInt64LittleEndian(fragRow.AsSpan(59, 8), artOff);
        byte[] fragBytes = new Dat64Table(1, 72, fragRow, varMs.ToArray()).Serialize();

        var stock = new InMemoryDat64Source(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["BaseItemTypes"] = BuildStockBaseItemTypes(),
            ["FragmentStashTabLayout"] = fragBytes,
        });

        DatPatchDocument patch = DatPatchDocument.Parse("""
        {
          "schemaVersion": 1,
          "modId": "test.fragtab",
          "tables": {
            "BaseItemTypes": {
              "append": [
                {
                  "key": "CustomOrb",
                  "cloneFromRow": 0,
                  "fields": {
                    "Id": "Metadata/Items/Currency/TestCustomOrb"
                  }
                }
              ]
            },
            "FragmentStashTabLayout": {
              "append": [
                {
                  "key": "CustomOrbSlot",
                  "cloneFromId": "Metadata/Items/MapFragments/ResplendenceAllflamePack",
                  "fields": {
                    "Id": "Metadata/Items/Currency/TestCustomOrb",
                    "FirstSlotIndex": 11,
                    "XOffset": 278,
                    "YOffset": 604,
                    "StoredItems": ["$ref:BaseItemTypes:CustomOrb"]
                  }
                },
                {
                  "key": "ClonedMultiSlot",
                  "cloneFromId": "Metadata/Items/MapFragments/ResplendenceAllflamePack",
                  "fields": {
                    "Id": "Metadata/Items/Currency/TestClonedMultiSlot",
                    "FirstSlotIndex": 12
                  }
                }
              ]
            }
          }
        }
        """);

        DatPatchMergeResult result = DatPatchMerger.Merge(stock, [patch], schema);
        Dat64Table merged = Dat64Table.Parse(result.MergedTables["FragmentStashTabLayout"]);
        Assert.Equal(3, merged.RowCount);
        Assert.Equal(72, merged.RowStride);

        // Verify pointer-array and non-empty string non-aliasing between stock row 0 and appended row 1.
        Assert.NotEqual(merged.ReadUInt64(0, 42 + 8), merged.ReadUInt64(1, 42 + 8));
        Assert.NotEqual(merged.ReadUInt64(0, 59), merged.ReadUInt64(1, 59));
        Assert.Equal("Art/2DArt/UIImages/InGame/MTX/FragmentTab/TestSlot", merged.ReadString(1, 59));

        // Verify $ref:BaseItemTypes:CustomOrb resolved to appended BaseItemTypes row 1.
        Assert.Equal([1UL], merged.ReadForeignRowArray(1, 42));
        Assert.Equal(4, merged.ReadInt32(1, 29));
        Assert.Equal(1, merged.ReadInt32(1, 38));
        Assert.Equal(11, merged.ReadInt32(1, 16));
        Assert.Equal("Metadata/Items/Currency/TestCustomOrb", merged.ReadString(1, 0));

        // Verify cloned multi-element StoredItems array is preserved and unaliased.
        Assert.NotEqual(merged.ReadUInt64(0, 42 + 8), merged.ReadUInt64(2, 42 + 8));
        Assert.Equal([0UL, 0UL], merged.ReadForeignRowArray(2, 42));
        Assert.NotEqual(merged.ReadUInt64(0, 59), merged.ReadUInt64(2, 59));
        Assert.Equal("Art/2DArt/UIImages/InGame/MTX/FragmentTab/TestSlot", merged.ReadString(2, 59));
    }

    [Theory]
    [InlineData("BlightStashTabLayout", 53, false)]
    [InlineData("CurrencyStashTabLayout", 49, false)]
    [InlineData("DeliriumStashTabLayout", 49, false)]
    [InlineData("DelveStashTabLayout", 57, true)]
    [InlineData("EssenceStashTabLayout", 45, false)]
    [InlineData("MetamorphosisStashTabLayout", 48, false)]
    public void Merge_SpecialtyStashTabLayout_ClonesRowAndResolvesBaseItemTypeRef(
        string tableName,
        int expectedStride,
        bool hasImageStringColumn)
    {
        Dat64SchemaRegistry schema = Dat64SchemaRegistry.LoadDefault329();
        Dat64TableSchema tableSchema = schema.GetRequiredTable(tableName);
        Assert.Equal(expectedStride, tableSchema.RowStride);

        using var varMs = new MemoryStream();
        WriteSentinel(varMs);
        ulong idOff = AppendStr(varMs, $"Metadata/Items/Currency/Stock_{tableName}");
        ulong imageOff = hasImageStringColumn
            ? AppendStr(varMs, "Art/2DArt/UIImages/InGame/MTX/DelveTab/StockSlot")
            : 0UL;

        byte[] row = new byte[expectedStride];
        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(0, 8), idOff);
        Dat64TablePatcher.WriteForeignRow(row, 8, 0UL);       // StoredItem -> BaseItemTypes[0]
        BinaryPrimitives.WriteInt32LittleEndian(row.AsSpan(24, 4), 100); // XOffset
        BinaryPrimitives.WriteInt32LittleEndian(row.AsSpan(28, 4), 200); // YOffset
        BinaryPrimitives.WriteInt32LittleEndian(row.AsSpan(32, 4), 0);   // FirstSlotIndex
        BinaryPrimitives.WriteInt32LittleEndian(row.AsSpan(36, 4), 1);   // Width
        BinaryPrimitives.WriteInt32LittleEndian(row.AsSpan(40, 4), 1);   // Height
        if (hasImageStringColumn)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(49, 8), imageOff);
        }

        byte[] tableBytes = new Dat64Table(1, expectedStride, row, varMs.ToArray()).Serialize();
        var stock = new InMemoryDat64Source(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["BaseItemTypes"] = BuildStockBaseItemTypes(),
            [tableName] = tableBytes,
        });

        DatPatchDocument patch = DatPatchDocument.Parse($$"""
        {
          "schemaVersion": 1,
          "modId": "test.stashtab",
          "tables": {
            "BaseItemTypes": {
              "append": [
                {
                  "key": "CustomItem",
                  "cloneFromRow": 0,
                  "fields": {
                    "Id": "Metadata/Items/Currency/Custom_{{tableName}}"
                  }
                }
              ]
            },
            "{{tableName}}": {
              "append": [
                {
                  "key": "CustomSlot",
                  "cloneFromId": "Metadata/Items/Currency/Stock_{{tableName}}",
                  "fields": {
                    "Id": "Metadata/Items/Currency/Custom_{{tableName}}",
                    "FirstSlotIndex": 99,
                    "StoredItem": "$ref:BaseItemTypes:CustomItem"
                  }
                }
              ]
            }
          }
        }
        """);

        DatPatchMergeResult result = DatPatchMerger.Merge(stock, [patch], schema);
        Dat64Table merged = Dat64Table.Parse(result.MergedTables[tableName]);
        Assert.Equal(2, merged.RowCount);
        Assert.Equal(expectedStride, merged.RowStride);
        Assert.Equal($"Metadata/Items/Currency/Custom_{tableName}", merged.ReadString(1, 0));
        Assert.Equal(1UL, merged.ReadForeignRow(1, 8));
        Assert.Equal(99, merged.ReadInt32(1, 32));
        Assert.Equal(100, merged.ReadInt32(1, 24));
        Assert.Equal(200, merged.ReadInt32(1, 28));

        if (hasImageStringColumn)
        {
            Assert.NotEqual(merged.ReadUInt64(0, 49), merged.ReadUInt64(1, 49));
            Assert.Equal("Art/2DArt/UIImages/InGame/MTX/DelveTab/StockSlot", merged.ReadString(1, 49));
        }
    }
}
