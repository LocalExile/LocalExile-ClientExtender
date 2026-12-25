using LocalExile.Client.AssetPipeline.Dat64;
using Xunit;

namespace LocalExile.Client.AssetPipeline.Tests;

public sealed class AscendancyNodeAppendTests
{
    private const string Table = "PassiveSkills";

    private static readonly Dat64SchemaRegistry Registry = Dat64SchemaRegistry.LoadDefault329();

    private static readonly Dat64TableSchema Schema = Registry.GetRequiredTable(Table);

    [Fact]
    public void Append_AddsAtlasNodesThatReachTheRuntimeCache()
    {
        DatPatchDocument wheel = Mod("wheel", Asc("ModAsc_Wheel"), Wheel("ModAsc_Wheel", 9001, 3));
        string output = Path.Combine(Path.GetTempPath(), "lece-asc-nodes-" + Guid.NewGuid().ToString("N"));
        try
        {
            DatPatchMergeResult merged = DatPatchMerger.Merge(Source(), [wheel], Registry, output);
            Dat64Table table = Dat64Table.Parse(merged.MergedTables[Table]);

            Assert.Equal(7, table.RowCount);
            string[] ids = ["ModAsc_Wheel_Start", "ModAsc_Wheel_N001", "ModAsc_Wheel_N002"];
            for (int i = 0; i < ids.Length; i++)
            {
                int row = 4 + i;
                Assert.Equal(ids[i], Str(table, row, "Id"));
                Assert.Equal(ids[i] + " name", Str(table, row, "Name"));
                Assert.Equal(ids[i] + " text", Str(table, row, "FlavourText"));
                Assert.Equal(9001 + i, table.ReadUInt16(row, Col("PassiveSkillGraphId").Offset));
                Assert.Equal(3UL, table.ReadForeignRow(row, Col("AscendancyKey").Offset));
                Assert.Equal(i == 0, table.ReadBool(row, Col("IsAscendancyStartingNode").Offset));
                Assert.Equal(AscendancyNodeAppendRules.AtlasSkillType, table.ReadInt32(row, Col("SkillType").Offset));
                Assert.Equal("Art/Template.dds", Str(table, row, "Icon_DDSFile"));
            }

            Assert.Contains(Table, merged.RowMap.Tables.Keys);
            Assert.Contains(AscendancyAppendRules.TableName, merged.RowMap.Tables.Keys);
            Assert.False(string.IsNullOrEmpty(merged.RowMap.GameplayDigest));
            Assert.True(File.Exists(Path.Combine(output, "content-row-map.json")));
            Assert.True(File.Exists(Path.Combine(output, "Data", "PassiveSkills.datc64")));
            Assert.True(File.Exists(Path.Combine(output, "Data", "Ascendancy.datc64")));
            Assert.False(File.Exists(Path.Combine(output, ".offline-node-dat")));
        }
        finally
        {
            if (Directory.Exists(output))
            {
                Directory.Delete(output, recursive: true);
            }
        }
    }

    [Fact]
    public void OfflineOnly_DependsOnWhetherThePatchAddsAtlasAscendancyNodes()
    {
        DatPatchDocument wheel = Mod("wheel", Asc("ModAsc_Wheel"), Wheel("ModAsc_Wheel", 9001, 2));
        DatPatchDocument offline = OfflineNodes();

        Assert.True(Dat64SchemaRegistry.IsOfflineOnlyTable(Table));
        Assert.True(AscendancyNodeAppendRules.IsAscendancyNodePatch(Table, wheel.Tables[Table]));
        Assert.False(Dat64SchemaRegistry.IsOfflineOnlyPatch(Table, wheel.Tables[Table]));
        Assert.False(AscendancyNodeAppendRules.IsAscendancyNodePatch(Table, offline.Tables[Table]));
        Assert.True(Dat64SchemaRegistry.IsOfflineOnlyPatch(Table, offline.Tables[Table]));
        Assert.True(Dat64SchemaRegistry.IsOfflineOnlyPatch("PassiveJewelSlots", null));
    }

    [Fact]
    public void Append_NextToAnOfflineNodePatchKeepsTheWholeMergeOffline()
    {
        DatPatchDocument wheel = Mod("wheel", Asc("ModAsc_Wheel"), Wheel("ModAsc_Wheel", 9001, 2));
        string output = Path.Combine(Path.GetTempPath(), "lece-asc-nodes-" + Guid.NewGuid().ToString("N"));
        try
        {
            DatPatchMergeResult merged = DatPatchMerger.Merge(Source(), [wheel, OfflineNodes()], Registry, output);

            Assert.Equal(7, Dat64Table.Parse(merged.MergedTables[Table]).RowCount);
            Assert.True(File.Exists(Path.Combine(output, ".offline-node-dat")));
        }
        finally
        {
            if (Directory.Exists(output))
            {
                Directory.Delete(output, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("atlas_template", ""","Id":"Other" """, "omit Id or set it to 'ModAsc_Wheel_Bad'")]
    [InlineData("atlas_template", ""","SkillType":0""", "must keep SkillType 1")]
    [InlineData("stock_char_node", "", "clone a stock Atlas node")]
    [InlineData("atlas_template", ""","IsKeystone":true""", "cannot set IsKeystone")]
    [InlineData("atlas_template", ""","IsJewelSocket":true""", "cannot set IsJewelSocket")]
    [InlineData("atlas_template", ""","Characters":[0]""", "cannot set Characters")]
    [InlineData("atlas_template", ""","SkillPointsGranted":1""", "cannot set SkillPointsGranted")]
    [InlineData("atlas_template", ""","MasteryGroup":null""", "cannot set MasteryGroup")]
    [InlineData("atlas_keystone", "", "has IsKeystone set by its clone")]
    [InlineData("atlas_group_icon", "", "has IsJustIcon set by its clone")]
    [InlineData(null, "", "cloneFromId or cloneFromRow")]
    public void Append_RefusesNodesThatAreNotPlainAtlasAscendancyNodes(string? clone, string extra, string expected)
    {
        string nodes = Wheel("ModAsc_Wheel", 9001, 1) + "," + Node("ModAsc_Wheel_Bad", "ModAsc_Wheel", 9002, extra: extra, clone: clone);

        AssertRefused(expected, Mod("wheel", Asc("ModAsc_Wheel"), nodes));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(65535)] // the client's "no node"
    [InlineData(70000)]
    public void Append_RequiresAUsableGraphId(int? graphId)
    {
        string nodes = Wheel("ModAsc_Wheel", 9001, 1) + "," + Node("ModAsc_Wheel_Bad", "ModAsc_Wheel", graphId);

        AssertRefused("must set PassiveSkillGraphId to a graph id from 1 to 65534", Mod("wheel", Asc("ModAsc_Wheel"), nodes));
    }

    [Fact]
    public void Append_AcceptsTheHighestGraphId()
    {
        string nodes = Wheel("ModAsc_Wheel", 9001, 1) + "," + Node("ModAsc_Wheel_Last", "ModAsc_Wheel", AscendancyNodeAppendRules.MaxGraphId);
        DatPatchDocument doc = Mod("wheel", Asc("ModAsc_Wheel"), nodes);

        Assert.Empty(AscendancyNodeAppendRules.Validate(doc.Tables["PassiveSkills"]!, Registry.GetRequiredTable("PassiveSkills")));
    }

    [Fact]
    public void Append_RefusesOtherPassiveSkillsRowsInTheSamePatch()
    {
        string nodes = Wheel("ModAsc_Wheel", 9001, 1) +
            """,{"key":"plain_node","cloneFromId":"atlas_template","fields":{"PassiveSkillGraphId":9002,"AscendancyKey":"$lookup:Ascendancy:Elementalist"}}""";

        AssertRefused("must set AscendancyKey to '$ref:Ascendancy:<key>'", Mod("wheel", Asc("ModAsc_Wheel"), nodes));
    }

    [Fact]
    public void Modify_IsRefusedInAPatchWithAtlasAscendancyNodes()
    {
        DatPatchDocument doc = DatPatchDocument.Parse(
            "{\"modId\":\"wheel\",\"tables\":{\"Ascendancy\":{\"append\":[" + Asc("ModAsc_Wheel") + "]},\"PassiveSkills\":{\"append\":[" +
            Wheel("ModAsc_Wheel", 9001, 1) + "],\"modify\":[{\"id\":\"atlas_template\",\"fields\":{\"Name\":\"Renamed\"}}]}}}");

        AssertRefused("append-only", doc);
    }

    [Fact]
    public void Append_RefusesArrayOpsOnColumnsThatMustStayEmpty()
    {
        string bad = """{"key":"ModAsc_Wheel_Bad","cloneFromId":"atlas_template","fields":{"PassiveSkillGraphId":9002,"AscendancyKey":"$ref:Ascendancy:ModAsc_Wheel"},"arrayOps":{"PassiveSkillBuffs":{"appendItems":[0]}}}""";

        AssertRefused("cannot change PassiveSkillBuffs with arrayOps", Mod("wheel", Asc("ModAsc_Wheel"), Wheel("ModAsc_Wheel", 9001, 1) + "," + bad));
    }

    [Fact]
    public void Append_NeedsExactlyOneStartingNodePerAscendancy()
    {
        string two = Wheel("ModAsc_Wheel", 9001, 1) + "," + Node("ModAsc_Wheel_Start2", "ModAsc_Wheel", 9002, start: true);
        string none = Node("ModAsc_Wheel_N001", "ModAsc_Wheel", 9001);

        AssertRefused("2 rows with IsAscendancyStartingNode", Mod("wheel", Asc("ModAsc_Wheel"), two));
        AssertRefused("0 nodes with IsAscendancyStartingNode", Mod("wheel", Asc("ModAsc_Wheel"), none));
    }

    [Fact]
    public void Append_AllowsNodesForAnAscendancyOfAModItDependsOn()
    {
        DatPatchDocument wheel = Mod("wheel", Asc("ModAsc_Wheel"), Wheel("ModAsc_Wheel", 9001, 2));
        DatPatchDocument addon = Mod("addon", "", Node("Addon_N1", "ModAsc_Wheel", 9100), "wheel");
        DatPatchDocument later = Mod("later", "", Node("Later_N1", "ModAsc_Wheel", 9101), "addon");

        Dat64Table table = Dat64Table.Parse(Merge(later, addon, wheel).MergedTables[Table]);

        Assert.Equal(["ModAsc_Wheel_Start", "ModAsc_Wheel_N001", "Addon_N1", "Later_N1"], Ids(table).Skip(4));
        Assert.All(Enumerable.Range(4, 4), row => Assert.Equal(3UL, table.ReadForeignRow(row, Col("AscendancyKey").Offset)));
    }

    [Fact]
    public void Append_RefusesNodesForAnAscendancyOfAnUnrelatedMod()
    {
        DatPatchDocument wheel = Mod("wheel", Asc("ModAsc_Wheel"), Wheel("ModAsc_Wheel", 9001, 2));
        DatPatchDocument addon = Mod("addon", "", Node("Addon_N1", "ModAsc_Wheel", 9100));

        var error = AssertRefused("only to its own ascendancies or to those of mods it depends on", wheel, addon);
        Assert.Contains("Mod 'addon'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Append_RefusesARefToAStockAscendancy()
    {
        string nodes = Node("Stock_Start", "Elementalist", 9001, start: true);

        var error = Assert.Throws<InvalidOperationException>(() => Merge(Mod("wheel", "", nodes)));

        Assert.Contains("Unresolved symbolic reference '$ref:Ascendancy:Elementalist'", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("atlas_template")]
    [InlineData("ATLAS_TEMPLATE")]
    public void Append_RefusesAnIdThatAStockRowUses(string key)
    {
        string nodes = Wheel("ModAsc_Wheel", 9001, 1) + "," + Node(key, "ModAsc_Wheel", 9002);

        AssertRefused($"Duplicate PassiveSkills.Id '{key}'", Mod("wheel", Asc("ModAsc_Wheel"), nodes));
    }

    [Fact]
    public void Append_RefusesAGraphIdThatTheStockTreeUses()
    {
        string nodes = Wheel("ModAsc_Wheel", 9001, 1) + "," + Node("ModAsc_Wheel_Bad", "ModAsc_Wheel", 26);

        AssertRefused("uses PassiveSkillGraphId 26, which stock row 1 'atlas_template' already uses", Mod("wheel", Asc("ModAsc_Wheel"), nodes));
    }

    [Fact]
    public void Append_RefusesAGraphIdThatAnotherModUses()
    {
        DatPatchDocument wheel = Mod("wheel", Asc("ModAsc_Wheel"), Wheel("ModAsc_Wheel", 9001, 3));
        DatPatchDocument second = Mod("second", Asc("ModAsc_Second"), Wheel("ModAsc_Second", 9003, 2));

        var error = AssertRefused("uses PassiveSkillGraphId 9003, which 'ModAsc_Second_Start' of mod 'second' already uses", wheel, second);
        Assert.Contains("Mod 'wheel'", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(128, true)]
    [InlineData(129, false)]
    public void Append_CapsTheNodesOfOneAscendancyInOnePatch(int count, bool valid)
    {
        DatPatchDocument wheel = Mod("wheel", Asc("ModAsc_Wheel"), Wheel("ModAsc_Wheel", 9001, count));

        if (valid)
        {
            Assert.Equal(4 + count, Dat64Table.Parse(Merge(wheel).MergedTables[Table]).RowCount);
            return;
        }

        AssertRefused($"has 129 nodes; the limit is {AscendancyNodeAppendRules.MaxNodesPerAscendancy}", wheel);
    }

    [Theory]
    [InlineData(28, true)]
    [InlineData(29, false)]
    public void Append_CapsTheNodesOfOneAscendancyAcrossMods(int addonNodes, bool valid)
    {
        DatPatchDocument wheel = Mod("wheel", Asc("ModAsc_Wheel"), Wheel("ModAsc_Wheel", 9001, 100));
        string nodes = string.Join(',', Enumerable.Range(1, addonNodes).Select(i => Node($"Addon_N{i:D3}", "ModAsc_Wheel", 9200 + i)));
        DatPatchDocument addon = Mod("addon", "", nodes, "wheel");

        if (valid)
        {
            Assert.Equal(132, Dat64Table.Parse(Merge(wheel, addon).MergedTables[Table]).RowCount);
            return;
        }

        var error = AssertRefused("has more than 128 nodes after 'Addon_N029'", wheel, addon);
        Assert.Contains("Mod 'addon'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Append_WritesEveryLocalizedVariantWithTheNewNodes()
    {
        DatPatchMergeResult merged = Merge(Source(localized: true), Mod("wheel", Asc("ModAsc_Wheel"), Wheel("ModAsc_Wheel", 9001, 2)));

        string[] siblings = merged.GeneratedOverlays.Keys
            .Where(key => key.Contains("passiveskills.datc", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        Assert.Equal(19, siblings.Length);
        Assert.Contains("Data/PassiveSkills.datcl64", siblings);
        foreach (string language in AscendancyAppendTests.Languages)
        {
            foreach (string extension in new[] { ".datc64", ".datcl64" })
            {
                string path = siblings.Single(s => s.Equals($"Data/{language}/passiveskills{extension}", StringComparison.OrdinalIgnoreCase));
                Dat64Table table = Dat64Table.Parse(merged.GeneratedOverlays[path], extension == ".datcl64");
                Assert.Equal(6, table.RowCount);
                Assert.Equal($"Template ({language})", Str(table, 1, "Name"));
                Assert.Equal("ModAsc_Wheel_Start", Str(table, 4, "Id"));
                Assert.Equal("ModAsc_Wheel_N001 name", Str(table, 5, "Name"));
                Assert.Equal("ModAsc_Wheel_N001 text", Str(table, 5, "FlavourText"));
                Assert.Equal(9002, table.ReadUInt16(5, Col("PassiveSkillGraphId").Offset));
                Assert.Equal(3UL, table.ReadForeignRow(5, Col("AscendancyKey").Offset));
            }
        }

        Assert.Equal(19, merged.GeneratedOverlays.Keys.Count(key => key.Contains("ascendancy.datc", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void Append_OrderIsStockFirstThenModIdOrderWhateverTheInputOrder()
    {
        DatPatchDocument zeta = Mod("zeta", Asc("ModAsc_Zeta"), Wheel("ModAsc_Zeta", 9001, 2));
        DatPatchDocument alpha = Mod("Alpha", Asc("ModAsc_Alpha"), Wheel("ModAsc_Alpha", 9011, 2));

        DatPatchMergeResult first = Merge(zeta, alpha);
        DatPatchMergeResult second = Merge(alpha, zeta);

        Assert.Equal(first.MergedTables[Table], second.MergedTables[Table]);
        Assert.Equal(first.MergedTables[AscendancyAppendRules.TableName], second.MergedTables[AscendancyAppendRules.TableName]);
        Assert.Equal(first.RowMapJson, second.RowMapJson);
        Dat64Table table = Dat64Table.Parse(first.MergedTables[Table]);
        Assert.Equal(["ModAsc_Alpha_Start", "ModAsc_Alpha_N001", "ModAsc_Zeta_Start", "ModAsc_Zeta_N001"], Ids(table).Skip(4));
        Assert.Equal([3UL, 3UL, 4UL, 4UL], Enumerable.Range(4, 4).Select(row => table.ReadForeignRow(row, Col("AscendancyKey").Offset)!.Value));
    }

    [Fact]
    public void Validate_ReportsEveryViolationWithoutStockData()
    {
        DatPatchDocument doc = DatPatchDocument.Parse("""
            {"modId":"wheel","tables":{"PassiveSkills":{
              "append":[
                {"key":"ok","cloneFromId":"atlas_template","fields":{"PassiveSkillGraphId":1,"AscendancyKey":"$ref:Ascendancy:A","IsAscendancyStartingNode":true}},
                {"key":"bad","fields":{"Id":"other","IsKeystone":true,"AscendancyKey":"$ref:Ascendancy:A","IsAscendancyStartingNode":true}},
                {"key":"plain","cloneFromRow":0,"fields":{"PassiveSkillGraphId":3}}
              ],
              "modify":[{"rowIndex":0,"fields":{"Name":"x"}}]
            }}}
            """);

        IReadOnlyList<string> errors = AscendancyNodeAppendRules.Validate(doc.Tables[Table], Schema);

        // modify; bad: clone, Id, IsKeystone, graph id; plain: AscendancyKey; A: two starts.
        Assert.Equal(7, errors.Count);
        Assert.DoesNotContain(errors, error => error.Contains("'ok'", StringComparison.Ordinal));
    }

    private static InvalidOperationException AssertRefused(string expected, params DatPatchDocument[] patches)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Merge(patches));
        Assert.StartsWith(AscendancyNodeAppendRules.DiagnosticCode + ":", error.Message, StringComparison.Ordinal);
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
        return error;
    }

    private static DatPatchMergeResult Merge(params DatPatchDocument[] patches) => Merge(Source(), patches);

    private static DatPatchMergeResult Merge(IDat64Source source, params DatPatchDocument[] patches) =>
        DatPatchMerger.Merge(source, patches, Registry);

    private static DatPatchDocument Mod(string modId, string ascendancies, string nodes, params string[] depends)
    {
        var tables = new List<string>();
        if (ascendancies.Length > 0)
        {
            tables.Add("\"Ascendancy\":{\"append\":[" + ascendancies + "]}");
        }

        if (nodes.Length > 0)
        {
            tables.Add("\"PassiveSkills\":{\"append\":[" + nodes + "]}");
        }

        return DatPatchDocument.Parse("{\"schemaVersion\":1,\"modId\":\"" + modId + "\",\"depends\":[" +
            string.Join(',', depends.Select(d => "\"" + d + "\"")) + "],\"tables\":{" + string.Join(',', tables) + "}}");
    }

    private static DatPatchDocument OfflineNodes() => DatPatchDocument.Parse("""
        {"modId":"offline","tables":{"PassiveSkills":{"append":[
          {"key":"plain_node","cloneFromId":"stock_char_node","fields":{"Id":"plain_node","PassiveSkillGraphId":500}}
        ]}}}
        """);

    private static string Asc(string key) =>
        "{\"key\":\"" + key + "\",\"cloneFromId\":\"Elementalist\",\"fields\":{\"Name\":\"" + key +
        "\",\"FlavourText\":\"\",\"BackgroundImage\":\"Art/" + key + "\"}}";

    private static string Node(string key, string ascendancy, int? graphId, bool start = false, string extra = "",
        string? clone = "atlas_template") =>
        "{\"key\":\"" + key + "\"" + (clone is null ? "" : ",\"cloneFromId\":\"" + clone + "\"") +
        ",\"fields\":{\"Name\":\"" + key + " name\",\"FlavourText\":\"" + key + " text\"" +
        (graphId is null ? "" : ",\"PassiveSkillGraphId\":" + graphId) +
        ",\"AscendancyKey\":\"$ref:Ascendancy:" + ascendancy + "\",\"IsAscendancyStartingNode\":" + (start ? "true" : "false") +
        extra + "}}";

    /// <summary>A starting node followed by <paramref name="count"/> - 1 plain nodes, on consecutive graph ids.</summary>
    private static string Wheel(string ascendancy, int firstGraphId, int count) =>
        string.Join(',', Enumerable.Range(0, count).Select(i =>
            Node(i == 0 ? ascendancy + "_Start" : $"{ascendancy}_N{i:D3}", ascendancy, firstGraphId + i, start: i == 0)));

    private static Dat64ColumnSchema Col(string name) => Schema.Columns.Single(column => column.Name == name);

    private static string Str(Dat64Table table, int row, string column) => table.ReadString(row, Col(column).Offset);

    private static IEnumerable<string> Ids(Dat64Table table) =>
        Enumerable.Range(0, table.RowCount).Select(row => Str(table, row, "Id"));

    /// <summary>The three stock-like Ascendancy rows of <see cref="AscendancyAppendTests"/> and four PassiveSkills rows.</summary>
    private static InMemoryDat64Source Source(bool localized = false)
    {
        var files = new Dictionary<string, byte[]>
        {
            ["Data/Ascendancy.datc64"] = AscendancyAppendTests.StockTable(null, utf32: false),
            ["Data/PassiveSkills.datc64"] = StockPassives(null, utf32: false),
        };
        if (localized)
        {
            files["Data/Ascendancy.datcl64"] = AscendancyAppendTests.StockTable(null, utf32: true);
            files["Data/PassiveSkills.datcl64"] = StockPassives(null, utf32: true);
            foreach (string language in AscendancyAppendTests.Languages)
            {
                files[$"data/{language}/ascendancy.datc64"] = AscendancyAppendTests.StockTable(language, utf32: false);
                files[$"data/{language}/ascendancy.datcl64"] = AscendancyAppendTests.StockTable(language, utf32: true);
                files[$"data/{language}/passiveskills.datc64"] = StockPassives(language, utf32: false);
                files[$"data/{language}/passiveskills.datcl64"] = StockPassives(language, utf32: true);
            }
        }

        return new InMemoryDat64Source(files);
    }

    /// <summary>A character node, a plain Atlas node (the template), an Atlas keystone and an Atlas group icon.</summary>
    private static byte[] StockPassives(string? language, bool utf32)
    {
        var patcher = new Dat64TablePatcher(new Dat64Table(0, Schema.RowStride, [], AscendancyAppendTests.Sentinel(), utf32));
        string suffix = language is null ? "" : $" ({language})";
        (string Id, string Name, ushort GraphId, uint SkillType, string? Flag)[] rows =
        [
            ("stock_char_node", "Character", 25, 0, null),
            ("atlas_template", "Template", 26, 1, null),
            ("atlas_keystone", "Keystone", 27, 1, "IsKeystone"),
            ("atlas_group_icon", "Group", 28, 1, "IsJustIcon"),
        ];
        foreach (var stock in rows)
        {
            byte[] row = patcher.CreateBlankRow(Schema);
            patcher.SetString(row, Col("Id").Offset, stock.Id);
            patcher.SetString(row, Col("Icon_DDSFile").Offset, $"Art/{stock.Name}.dds");
            patcher.SetString(row, Col("Name").Offset, stock.Name + suffix);
            patcher.SetString(row, Col("FlavourText").Offset, "Stock text" + suffix);
            Dat64TablePatcher.WriteUInt16(row, Col("PassiveSkillGraphId").Offset, stock.GraphId);
            Dat64TablePatcher.WriteEnumRow(row, Col("SkillType").Offset, stock.SkillType);
            if (stock.Flag is not null)
            {
                Dat64TablePatcher.WriteBool(row, Col(stock.Flag).Offset, true);
            }

            patcher.AppendRow(row);
        }

        return patcher.BuildAndVerify().Serialize();
    }
}
