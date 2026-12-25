using System.Buffers.Binary;
using LocalExile.Client.AssetPipeline.Dat64;
using Xunit;

namespace LocalExile.Client.AssetPipeline.Tests;

public sealed class AscendancyAppendTests
{
    private const string Table = "Ascendancy";

    internal static readonly string[] Languages =
        ["french", "german", "japanese", "korean", "portuguese", "russian", "spanish", "thai", "traditional chinese"];

    private static readonly string[] MergedOrder =
        ["Juggernaut", "Elementalist", "Reliquarian", "ModAsc_Alpha2", "ModAsc_Alpha1", "ModAsc_Zeta"];

    private static readonly string[] Extensions = [".datc64", ".datcl64"];

    private static readonly Dat64SchemaRegistry Registry = Dat64SchemaRegistry.LoadDefault329();

    private static readonly Dat64TableSchema Schema = Registry.GetRequiredTable(Table);

    [Fact]
    public void Schema_MatchesThe329dLayoutAndCapsRowsAtOneByte()
    {
        Assert.Equal(141, Schema.RowStride);
        Assert.Equal(20, Schema.Columns.Count);
        Assert.Equal("Id", Schema.PrimaryIdColumn?.Name);
        (string Name, int Offset)[] layout =
        [
            ("Id", 0), ("ClassNo", 8), ("Character", 12), ("CoordinateRect", 28), ("Name", 44), ("FlavourText", 52),
            ("PassiveTreeImage", 68), ("BackgroundImage", 84), ("LeagueName", 92), ("LeagueIcon", 132), ("Disabled", 140),
        ];
        foreach (var (name, offset) in layout)
        {
            Assert.Equal(offset, Col(name).Offset);
        }

        Assert.Equal("Characters", Col("Character").ReferenceTable);
        Assert.True(Dat64SchemaRegistry.CanAppend(Schema));
        Assert.False(Dat64SchemaRegistry.IsOfflineOnlyTable(Table));
        Assert.Equal(255, Dat64SchemaRegistry.GetMaxTotalRows(Table));
        Assert.Equal(ushort.MaxValue, Dat64SchemaRegistry.GetMaxTotalRows("WorldAreas"));
    }

    [Theory]
    [InlineData("")]
    [InlineData(""","Id":"ModAsc_Alpha","Character":null,"ClassNo":0,"Disabled":false""")]
    public void Append_ClonesAStockAscendancyAsADetachedRow(string extra)
    {
        var merged = Merge(StockSource(), Patch("alpha", Entry("ModAsc_Alpha", "Alpha", extra)));
        Dat64Table table = Dat64Table.Parse(merged.MergedTables[Table]);

        Assert.Equal(4, table.RowCount);
        Assert.Equal("ModAsc_Alpha", Str(table, 3, "Id"));
        Assert.Equal(0, table.ReadInt32(3, Col("ClassNo").Offset));
        Assert.Equal(Dat64Table.NullForeignRow, table.ReadUInt64(3, Col("Character").Offset));
        Assert.Equal(Dat64Table.NullForeignRow, table.ReadUInt64(3, Col("Character").Offset + 8));
        Assert.Equal("Alpha", Str(table, 3, "Name"));
        Assert.Equal("", Str(table, 3, "FlavourText"));
        Assert.Equal("Art/Alpha/Background", Str(table, 3, "BackgroundImage"));
        Assert.False(table.ReadBool(3, Col("Disabled").Offset));

        // Unset columns come from the template; League* columns follow the row's own normal columns.
        Assert.Equal("125,475,510,768", Str(table, 3, "CoordinateRect"));
        Assert.Equal(-2232, table.ReadInt32(3, 76));
        Assert.Equal("Art/Elementalist/Tree", Str(table, 3, "PassiveTreeImage"));
        Assert.Equal("Alpha", Str(table, 3, "LeagueName"));
        Assert.Equal("", Str(table, 3, "LeagueFlavourText"));
        Assert.Equal("Art/Alpha/Background", Str(table, 3, "LeagueBackgroundImage"));
        Assert.Equal("Art/Elementalist/Tree", Str(table, 3, "LeaguePassiveTreeImage"));
        Assert.Equal("Art/Icons/Int", Str(table, 3, "LeagueIcon"));

        // Stock rows keep their class mapping.
        Assert.Equal(2, table.ReadInt32(1, Col("ClassNo").Offset));
        Assert.Equal(1UL, table.ReadUInt64(1, Col("Character").Offset));
        Assert.Equal("Herald", Str(table, 1, "LeagueName"));
    }

    [Theory]
    [InlineData("Reliquarian", "")]
    [InlineData("Reliquarian", ""","Disabled":false""")]
    public void Append_IsEnabledEvenWhenItsTemplateIsDisabled(string template, string extra)
    {
        string entry = Entry("ModAsc_Alpha", "Alpha", extra).Replace("Elementalist", template, StringComparison.Ordinal);
        Dat64Table table = Dat64Table.Parse(Merge(StockSource(), Patch("alpha", entry)).MergedTables[Table]);

        Assert.True(table.ReadBool(2, Col("Disabled").Offset)); // the stock row stays disabled
        Assert.False(table.ReadBool(3, Col("Disabled").Offset));
    }

    [Theory]
    [InlineData("true")]
    [InlineData("1")]
    [InlineData("null")]
    [InlineData("\"false\"")]
    public void Append_RejectsADisabledRow(string value)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            Merge(StockSource(), Patch("alpha", Entry("ModAsc_Alpha", "Alpha", ",\"Disabled\":" + value))));

        Assert.StartsWith(AscendancyAppendRules.DiagnosticCode + ":", error.Message, StringComparison.Ordinal);
        Assert.Contains("must leave Disabled false", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Append_KeepsExplicitLeagueColumns()
    {
        var merged = Merge(StockSource(), Patch("alpha", Entry("ModAsc_Alpha", "Alpha",
            ""","LeagueName":"Alpha Variant","LeagueBackgroundImage":"Art/Alpha/League" """)));
        Dat64Table table = Dat64Table.Parse(merged.MergedTables[Table]);

        Assert.Equal("Alpha Variant", Str(table, 3, "LeagueName"));
        Assert.Equal("Art/Alpha/League", Str(table, 3, "LeagueBackgroundImage"));
        Assert.Equal("", Str(table, 3, "LeagueFlavourText"));
    }

    [Theory]
    [InlineData(""","Character":1""", "Character null")]
    [InlineData(""","Character":"$lookup:Characters:Witch" """, "Character null")]
    [InlineData(""","ClassNo":2""", "ClassNo at 0")]
    [InlineData(""","ClassNo":"0" """, "ClassNo at 0")]
    public void Append_RejectsRowsAttachedToAClass(string extra, string expected)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            Merge(StockSource(), Patch("alpha", Entry("ModAsc_Alpha", "Alpha", extra))));

        Assert.StartsWith(AscendancyAppendRules.DiagnosticCode + ":", error.Message, StringComparison.Ordinal);
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
        Assert.Contains("'alpha'", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"key":"ModAsc_Alpha","fields":{"Name":"Alpha","BackgroundImage":"Art/Alpha/Background"}}""", "cloneFromId or cloneFromRow")]
    [InlineData("""{"key":"ModAsc_Alpha","cloneFromId":"Elementalist","fields":{"BackgroundImage":"Art/Alpha/Background"}}""", "non-empty Name")]
    [InlineData("""{"key":"ModAsc_Alpha","cloneFromId":"Elementalist","fields":{"Name":"Alpha"}}""", "non-empty BackgroundImage")]
    [InlineData("""{"key":"ModAsc_Alpha","cloneFromRow":1,"fields":{"Name":"Alpha","BackgroundImage":" "}}""", "non-empty BackgroundImage")]
    [InlineData("""{"key":"ModAsc_Alpha","cloneFromId":"Elementalist","fields":{"Id":"Other","Name":"Alpha","BackgroundImage":"Art/Alpha/Background"}}""", "set it to 'ModAsc_Alpha'")]
    public void Append_RejectsIncompleteRows(string entry, string expected)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Merge(StockSource(), Patch("alpha", entry)));

        Assert.StartsWith(AscendancyAppendRules.DiagnosticCode + ":", error.Message, StringComparison.Ordinal);
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"rowIndex":1,"fields":{"Name":"Renamed"}}""")]
    [InlineData("""{"id":"Elementalist","fields":{"ClassNo":0}}""")]
    public void Modify_IsRejectedBecauseTheTableIsAppendOnly(string modify)
    {
        var doc = DatPatchDocument.Parse("{\"modId\":\"alpha\",\"tables\":{\"Ascendancy\":{\"modify\":[" + modify + "]}}}");

        var error = Assert.Throws<InvalidOperationException>(() => Merge(StockSource(), doc));

        Assert.StartsWith(AscendancyAppendRules.DiagnosticCode + ":", error.Message, StringComparison.Ordinal);
        Assert.Contains("append-only", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(252, true)]
    [InlineData(253, false)]
    public void Append_CapsTheTableAt255Rows(int count, bool valid)
    {
        string entries = string.Join(',', Enumerable.Range(0, count).Select(i => Entry($"ModAsc_{i:D3}", $"Asc {i}")));
        DatPatchDocument doc = Patch("bulk", entries);

        if (!valid)
        {
            var error = Assert.Throws<InvalidOperationException>(() => Merge(StockSource(), doc));
            Assert.StartsWith(AscendancyAppendRules.DiagnosticCode + ":", error.Message, StringComparison.Ordinal);
            Assert.Contains("limit of 255 total rows", error.Message, StringComparison.Ordinal);
            Assert.Contains("ModAsc_252", error.Message, StringComparison.Ordinal);
            return;
        }

        Dat64Table table = Dat64Table.Parse(Merge(StockSource(), doc).MergedTables[Table]);
        Assert.Equal(255, table.RowCount);
        Assert.Equal("ModAsc_251", Str(table, 254, "Id"));
    }

    [Theory]
    [InlineData("Elementalist")]
    [InlineData("elementalist")]
    public void Append_RejectsAnIdThatAStockRowUses(string key)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Merge(StockSource(), Patch("alpha", Entry(key, "Alpha"))));

        Assert.StartsWith(AscendancyAppendRules.DiagnosticCode + ":", error.Message, StringComparison.Ordinal);
        Assert.Contains($"Duplicate {Table}.Id '{key}'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Append_RejectsTheSameIdFromTwoMods()
    {
        var error = Assert.Throws<InvalidOperationException>(() => Merge(StockSource(),
            Patch("alpha", Entry("ModAsc_Shared", "Alpha")),
            Patch("beta", Entry("modasc_shared", "Beta"))));

        // The key equals the Id, so the generic cross-mod key check stops this before the Id check.
        Assert.StartsWith("Duplicate (table, entryKey) conflict", error.Message, StringComparison.Ordinal);
        Assert.Contains("ModAsc_Shared", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Append_OrderIsStockFirstThenModIdOrderWhateverTheInputOrder()
    {
        DatPatchDocument zeta = Patch("zeta", Entry("ModAsc_Zeta", "Zeta"));
        DatPatchDocument alpha = Patch("Alpha", Entry("ModAsc_Alpha2", "Alpha 2") + "," + Entry("ModAsc_Alpha1", "Alpha 1"));

        DatPatchMergeResult first = Merge(StockSource(), zeta, alpha);
        DatPatchMergeResult second = Merge(StockSource(), alpha, zeta);

        Assert.Equal(first.MergedTables[Table], second.MergedTables[Table]);
        Assert.Equal(first.RowMapJson, second.RowMapJson);
        Dat64Table table = Dat64Table.Parse(first.MergedTables[Table]);
        Assert.Equal(MergedOrder, Enumerable.Range(0, table.RowCount).Select(row => Str(table, row, "Id")));
    }

    [Fact]
    public void Ref_ResolvesAnAppendedAscendancyByIdInTheSameMerge()
    {
        var source = StockSource(passiveSkills: true);
        DatPatchDocument zeta = Patch("zeta", Entry("ModAsc_Zeta", "Zeta"));
        DatPatchDocument alpha = Patch("alpha", Entry("ModAsc_Alpha", "Alpha"));
        // An Atlas ascendancy node (DAT038) refers to the appended row; an offline node patch still reaches stock rows.
        DatPatchDocument nodes = DatPatchDocument.Parse("""
            {"modId":"nodes","depends":["zeta"],"tables":{"PassiveSkills":{"append":[
              {"key":"zeta_node","cloneFromRow":0,"fields":{"Id":"zeta_node","PassiveSkillGraphId":42,"AscendancyKey":"$ref:Ascendancy:ModAsc_Zeta","IsAscendancyStartingNode":true}}
            ]}}}
            """);
        DatPatchDocument offline = DatPatchDocument.Parse("""
            {"modId":"offline","tables":{"PassiveSkills":{"append":[
              {"key":"stock_node","cloneFromRow":0,"fields":{"Id":"stock_node","PassiveSkillGraphId":43,"AscendancyKey":"$lookup:Ascendancy:Elementalist"}}
            ]}}}
            """);

        foreach (DatPatchDocument[] patches in new[] { new[] { zeta, nodes, offline }, new[] { alpha, zeta, nodes, offline } })
        {
            var merged = DatPatchMerger.Merge(source, patches, Registry);
            Dat64Table ascendancy = Dat64Table.Parse(merged.MergedTables[Table]);
            Dat64Table passives = Dat64Table.Parse(merged.MergedTables["PassiveSkills"]);
            int zetaRow = Enumerable.Range(0, ascendancy.RowCount).Single(row => Str(ascendancy, row, "Id") == "ModAsc_Zeta");
            Dat64TableSchema passiveSchema = Registry.GetRequiredTable("PassiveSkills");
            int keyOffset = passiveSchema.Columns.Single(c => c.Name == "AscendancyKey").Offset;
            int PassiveRow(string id) =>
                Enumerable.Range(0, passives.RowCount).Single(row => passives.ReadString(row, passiveSchema.Columns[0].Offset) == id);

            Assert.Equal(patches.Length == 3 ? 3 : 4, zetaRow);
            Assert.Equal((ulong)zetaRow, passives.ReadForeignRow(PassiveRow("zeta_node"), keyOffset));
            Assert.Equal(1UL, passives.ReadForeignRow(PassiveRow("stock_node"), keyOffset));
        }
    }

    [Fact]
    public void Append_WritesEveryLocalizedVariantWithTheNewRow()
    {
        var merged = Merge(StockSource(localized: true), Patch("alpha", Entry("ModAsc_Alpha", "Alpha")));

        string[] siblings = merged.GeneratedOverlays.Keys
            .Where(key => key.Contains("ascendancy.datc", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        Assert.Equal(19, siblings.Length);
        Assert.Contains("Data/Ascendancy.datcl64", siblings);
        foreach (string language in Languages)
        {
            foreach (string extension in Extensions)
            {
                string path = $"Data/{language}/ascendancy{extension}";
                Assert.Contains(path, siblings, StringComparer.OrdinalIgnoreCase);
                Dat64Table table = Dat64Table.Parse(merged.GeneratedOverlays[siblings.Single(s => s.Equals(path, StringComparison.OrdinalIgnoreCase))],
                    extension == ".datcl64");
                Assert.Equal(4, table.RowCount);
                Assert.Equal($"Elementalist ({language})", Str(table, 1, "Name"));
                Assert.Equal("ModAsc_Alpha", Str(table, 3, "Id"));
                Assert.Equal("Alpha", Str(table, 3, "Name"));
                Assert.Equal(0, table.ReadInt32(3, Col("ClassNo").Offset));
                Assert.Null(table.ReadForeignRow(3, Col("Character").Offset));
            }
        }
    }

    [Fact]
    public void Validate_ReportsEveryViolationWithoutStockData()
    {
        DatPatchDocument doc = DatPatchDocument.Parse("""
            {"modId":"alpha","tables":{"Ascendancy":{
              "append":[
                {"key":"ok","cloneFromId":"Elementalist","fields":{"Name":"Ok","BackgroundImage":"Art/Ok"}},
                {"key":"bad","fields":{"Id":"other","Character":0,"ClassNo":3}}
              ],
              "modify":[{"rowIndex":0,"fields":{"Name":"x"}}]
            }}}
            """);

        IReadOnlyList<string> errors = AscendancyAppendRules.Validate(doc.Tables[Table]!, Schema);

        Assert.Equal(7, errors.Count);
        Assert.DoesNotContain(errors, error => error.Contains("'ok'", StringComparison.Ordinal));
    }

    private static DatPatchMergeResult Merge(IDat64Source source, params DatPatchDocument[] patches) =>
        DatPatchMerger.Merge(source, patches, Registry);

    private static DatPatchDocument Patch(string modId, string entries) =>
        DatPatchDocument.Parse("{\"schemaVersion\":1,\"modId\":\"" + modId + "\",\"tables\":{\"Ascendancy\":{\"append\":[" + entries + "]}}}");

    private static string Entry(string key, string name, string extra = "") =>
        "{\"key\":\"" + key + "\",\"cloneFromId\":\"Elementalist\",\"fields\":{\"Name\":\"" + name +
        "\",\"FlavourText\":\"\",\"BackgroundImage\":\"Art/" + name.Replace(' ', '_') + "/Background\"" + extra + "}}";

    private static Dat64ColumnSchema Col(string name) => Schema.Columns.Single(column => column.Name == name);

    private static string Str(Dat64Table table, int row, string column) => table.ReadString(row, Col(column).Offset);

    /// <summary>Three stock-like rows: two class ascendancies and a disabled one, with alternate-league values.</summary>
    private static InMemoryDat64Source StockSource(bool localized = false, bool passiveSkills = false)
    {
        var files = new Dictionary<string, byte[]> { ["Data/Ascendancy.datc64"] = StockTable(null, utf32: false) };
        if (localized)
        {
            files["Data/Ascendancy.datcl64"] = StockTable(null, utf32: true);
            foreach (string language in Languages)
            {
                files[$"data/{language}/ascendancy.datc64"] = StockTable(language, utf32: false);
                files[$"data/{language}/ascendancy.datcl64"] = StockTable(language, utf32: true);
            }
        }

        if (passiveSkills)
        {
            var patcher = new Dat64TablePatcher(new Dat64Table(0, 354, [], Sentinel()));
            byte[] row = patcher.CreateBlankRow(Registry.GetRequiredTable("PassiveSkills"));
            patcher.SetString(row, 0, "stock");
            Dat64TablePatcher.WriteUInt16(row, 48, 25);
            // An Atlas node, so that it can serve as the template of an Atlas ascendancy node.
            Dat64TablePatcher.WriteEnumRow(row, Registry.GetRequiredTable("PassiveSkills").Columns.Single(c => c.Name == "SkillType").Offset, 1);
            patcher.AppendRow(row);
            files["PassiveSkills"] = patcher.BuildAndVerify().Serialize();
        }

        return new InMemoryDat64Source(files);
    }

    internal static byte[] StockTable(string? language, bool utf32)
    {
        var patcher = new Dat64TablePatcher(new Dat64Table(0, Schema.RowStride, [], Sentinel(), utf32));
        string suffix = language is null ? "" : $" ({language})";
        (string Id, int ClassNo, ulong Character, string League, string Tree, string Icon, bool Disabled)[] rows =
        [
            ("Juggernaut", 1, 0, "Ancestral Commander", "Art/Juggernaut/Tree", "Art/Icons/Str", false),
            ("Elementalist", 2, 1, "Herald", "Art/Elementalist/Tree", "Art/Icons/Int", false),
            ("Reliquarian", 2, 2, "", "Art/Reliquarian/Tree", "Art/Icons/Int", true),
        ];
        foreach (var stock in rows)
        {
            byte[] row = patcher.CreateBlankRow(Schema);
            patcher.SetString(row, Col("Id").Offset, stock.Id);
            Dat64TablePatcher.WriteInt32(row, Col("ClassNo").Offset, stock.ClassNo);
            Dat64TablePatcher.WriteForeignRow(row, Col("Character").Offset, stock.Character);
            patcher.SetString(row, Col("CoordinateRect").Offset, "125,475,510,768");
            patcher.SetString(row, Col("Name").Offset, stock.Id + suffix);
            patcher.SetString(row, Col("FlavourText").Offset, "Stock flavour" + suffix);
            patcher.SetString(row, Col("PassiveTreeImage").Offset, stock.Tree);
            Dat64TablePatcher.WriteInt32(row, 76, -2232);
            patcher.SetString(row, Col("BackgroundImage").Offset, $"Art/{stock.Id}/Background");
            patcher.SetString(row, Col("LeagueName").Offset, stock.League + suffix);
            patcher.SetString(row, Col("LeagueFlavourText").Offset, "League flavour" + suffix);
            patcher.SetString(row, Col("LeagueBackgroundImage").Offset, "Art/League/Background");
            patcher.SetString(row, Col("LeaguePassiveTreeImage").Offset, "Art/League/Tree");
            patcher.SetString(row, Col("LeagueIcon").Offset, stock.Icon);
            Dat64TablePatcher.WriteBool(row, Col("Disabled").Offset, stock.Disabled);
            patcher.AppendRow(row);
        }

        return patcher.BuildAndVerify().Serialize();
    }

    internal static byte[] Sentinel()
    {
        byte[] bytes = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, Dat64Table.Sentinel);
        return bytes;
    }
}
