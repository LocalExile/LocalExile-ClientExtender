using LocalExile.Client.AssetPipeline.Dat64;
using Xunit;

namespace LocalExile.Client.AssetPipeline.Tests;

public sealed class AscendancyArtAppendTests
{
    private const string Table = "PassiveSkillTreeUIArtAscendancy";

    private static readonly string[] Columns =
    [
        "Id", "StartNode",
        "PassiveFrameNormal", "PassiveFrameCanAllocate", "PassiveFrameActive", "PassiveFrameMask",
        "NotableFrameNormal", "NotableFrameCanAllocate", "NotableFrameActive", "NotableFrameMask",
        "SocketFrameNormal", "SocketFrameCanAllocate", "SocketFrameActive", "SocketFrameMask",
    ];

    private static readonly Dat64SchemaRegistry Registry = Dat64SchemaRegistry.LoadDefault329();

    private static readonly Dat64TableSchema Schema = Registry.GetRequiredTable(Table);

    [Fact]
    public void Schema_MatchesThe329dLayout()
    {
        Assert.Equal(112, Schema.RowStride);
        Assert.Equal(Columns, Schema.Columns.Select(c => c.Name));
        Assert.Equal(Enumerable.Range(0, Columns.Length).Select(i => i * 8), Schema.Columns.Select(c => c.Offset));
        Assert.All(Schema.Columns, c => Assert.Equal(Dat64ColumnType.String, c.Type));
        Assert.Equal("Id", Schema.PrimaryIdColumn?.Name);
        Assert.True(Dat64SchemaRegistry.CanAppend(Schema));
        Assert.False(Dat64SchemaRegistry.IsOfflineOnlyTable(Table));
        Assert.True(Dat64TableClassification.IsCosmeticOnlyTable(Table));
    }

    [Theory]
    [InlineData("")]
    [InlineData(""","Id":"ModAsc_Alpha" """)]
    public void Append_ClonesAStockRowUnderTheAscendancyId(string extra)
    {
        var merged = Merge(Patch(Entry("ModAsc_Alpha",
            "\"StartNode\":\"Art/Alpha/Start\",\"NotableFrameNormal\":\"Art/Alpha/Notable\",\"NotableFrameMask\":\"Art/Alpha/Mask.dds\"" + extra)));
        Dat64Table table = Dat64Table.Parse(merged.MergedTables[Table]);

        Assert.Equal(3, table.RowCount);
        Assert.Equal("ModAsc_Alpha", Str(table, 2, "Id"));
        Assert.Equal("Art/Alpha/Start", Str(table, 2, "StartNode"));
        Assert.Equal("Art/Alpha/Notable", Str(table, 2, "NotableFrameNormal"));
        Assert.Equal("Art/Alpha/Mask.dds", Str(table, 2, "NotableFrameMask"));
        // Unset columns come from the template, including the ones the stock Default row leaves empty.
        Assert.Equal("Default/PassiveFrameNormal", Str(table, 2, "PassiveFrameNormal"));
        Assert.Equal("", Str(table, 2, "PassiveFrameMask"));
        Assert.Equal("", Str(table, 2, "SocketFrameNormal"));
        // Stock rows are unchanged.
        Assert.Equal("Default/StartNode", Str(table, 0, "StartNode"));
        Assert.Equal("Azmeri/SocketFrameMask", Str(table, 1, "SocketFrameMask"));
    }

    [Theory]
    [InlineData("""{"key":"ModAsc_Alpha","fields":{"StartNode":"Art/Alpha/Start"}}""", "cloneFromId or cloneFromRow")]
    [InlineData("""{"key":"ModAsc_Alpha","cloneFromId":"Default","fields":{"Id":"Other"}}""", "set it to 'ModAsc_Alpha'")]
    [InlineData("""{"key":"ModAsc_Alpha","cloneFromId":"Default","fields":{"StartNode":""}}""", "must not empty StartNode")]
    [InlineData("""{"key":"ModAsc_Alpha","cloneFromRow":0,"fields":{"PassiveFrameActive":" "}}""", "must not empty PassiveFrameActive")]
    [InlineData("""{"key":"ModAsc_Alpha","cloneFromRow":0,"fields":{"NotableFrameCanAllocate":null}}""", "must not empty NotableFrameCanAllocate")]
    public void Append_RejectsIncompleteRows(string entry, string expected)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Merge(Patch(entry)));

        Assert.StartsWith(AscendancyArtAppendRules.DiagnosticCode + ":", error.Message, StringComparison.Ordinal);
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"rowIndex":0,"fields":{"StartNode":"Art/Other"}}""")]
    [InlineData("""{"id":"Default","fields":{"PassiveFrameNormal":"Art/Other"}}""")]
    public void Modify_IsRejectedBecauseTheTableIsAppendOnly(string modify)
    {
        var doc = DatPatchDocument.Parse("{\"modId\":\"alpha\",\"tables\":{\"" + Table + "\":{\"modify\":[" + modify + "]}}}");

        var error = Assert.Throws<InvalidOperationException>(() => Merge(doc));

        Assert.StartsWith(AscendancyArtAppendRules.DiagnosticCode + ":", error.Message, StringComparison.Ordinal);
        Assert.Contains("append-only", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Default")]
    [InlineData("default")]
    public void Append_RejectsAnIdThatAStockRowUses(string key)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Merge(Patch(Entry(key, ""))));

        Assert.StartsWith(AscendancyArtAppendRules.DiagnosticCode + ":", error.Message, StringComparison.Ordinal);
        Assert.Contains($"Duplicate {Table}.Id '{key}'", error.Message, StringComparison.Ordinal);
    }

    private static DatPatchMergeResult Merge(params DatPatchDocument[] patches) =>
        DatPatchMerger.Merge(StockSource(), patches, Registry);

    private static DatPatchDocument Patch(string entries) =>
        DatPatchDocument.Parse("{\"schemaVersion\":1,\"modId\":\"alpha\",\"tables\":{\"" + Table + "\":{\"append\":[" + entries + "]}}}");

    private static string Entry(string key, string fields) =>
        "{\"key\":\"" + key + "\",\"cloneFromId\":\"Default\",\"fields\":{" + fields.TrimStart(',') + "}}";

    private static string Str(Dat64Table table, int row, string column) =>
        table.ReadString(row, Schema.Columns.Single(c => c.Name == column).Offset);

    /// <summary>Two stock-like rows: <c>Default</c> without masks or socket frames, and one with every column set.</summary>
    private static InMemoryDat64Source StockSource()
    {
        var patcher = new Dat64TablePatcher(new Dat64Table(0, Schema.RowStride, [], AscendancyAppendTests.Sentinel()));
        foreach (string id in (ReadOnlySpan<string>)["Default", "DescendancyAzmeri"])
        {
            byte[] row = patcher.CreateBlankRow(Schema);
            string prefix = id == "Default" ? "Default" : "Azmeri";
            foreach (Dat64ColumnSchema column in Schema.Columns)
            {
                bool empty = id == "Default" &&
                             (column.Name.StartsWith("Socket", StringComparison.Ordinal) || column.Name.EndsWith("Mask", StringComparison.Ordinal));
                patcher.SetString(row, column.Offset, column.Name == "Id" ? id : empty ? "" : $"{prefix}/{column.Name}");
            }

            patcher.AppendRow(row);
        }

        return new InMemoryDat64Source(new Dictionary<string, byte[]>
        {
            [$"Data/{Table}.datc64"] = patcher.BuildAndVerify().Serialize(),
        });
    }
}
