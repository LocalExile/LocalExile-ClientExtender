using System.Buffers.Binary;
using System.Text;
using LocalExile.Client.AssetPipeline.Dat64;
using Xunit;

namespace LocalExile.Client.AssetPipeline.Tests;

public sealed class WorldAreasAppendTests
{
    // WorldAreas 3.29.3d column offsets (stride 662).
    private const int IdOff = 0;
    private const int NameOff = 8;
    private const int ConnectionsOff = 22;      // row[]
    private const int Hash16Off = 42;
    private const int LoadingScreensOff = 52;   // string[]
    private const int TopologiesOff = 104;      // foreignrow[]
    private const int SpawnWeightValuesOff = 212; // i32[]

    private const ushort StockHash16 = 0xBE0C;

    private static readonly Dat64SchemaRegistry Schema = Dat64SchemaRegistry.LoadDefault329();

    [Fact]
    public void Merge_AppendWorldAreaCloneFromMap_GivesTheNewRowItsOwnCopyOfEveryArray()
    {
        DatPatchMergeResult result = DatPatchMerger.Merge(BuildStock(), [Parse("""
        {
          "schemaVersion": 1,
          "modId": "lece-beach",
          "tables": {
            "WorldAreas": {
              "append": [
                { "key": "lece_beach", "cloneFromId": "MapWorldsBeach", "fields": { "Id": "MapLeceBeach", "Name": "Lece Beach" } }
              ]
            }
          }
        }
        """)], Schema);

        Dat64Table areas = Dat64Table.Parse(result.MergedTables["WorldAreas"]);
        Assert.Equal(2, areas.RowCount);
        Assert.Equal(662, areas.RowStride);
        Assert.Equal("MapLeceBeach", areas.ReadString(1, IdOff));
        Assert.Equal("Lece Beach", areas.ReadString(1, NameOff));

        ushort hash16 = areas.ReadUInt16(1, Hash16Off);
        Assert.NotEqual(0, hash16);
        Assert.NotEqual(StockHash16, hash16);
        ContentRowMapEntry entry = result.RowMap.Tables["WorldAreas"].Entries["lece_beach"];
        Assert.Equal(1, entry.RowIndex);
        Assert.Equal(hash16, entry.Hash16);

        // Same values as the template, never the template's variable-section data.
        Assert.Equal(["Art/Textures/Interface/Loadingimages/Beach.dds"], areas.ReadStringArray(1, LoadingScreensOff));
        Assert.Equal([5UL], areas.ReadForeignRowArray(1, TopologiesOff));
        Assert.Equal([100], areas.ReadInt32Array(1, SpawnWeightValuesOff));
        Assert.Equal([0UL], areas.ReadRowArray(1, ConnectionsOff));
        foreach (int off in new[] { LoadingScreensOff, TopologiesOff, SpawnWeightValuesOff, ConnectionsOff })
        {
            Assert.NotEqual(areas.ReadUInt64(0, off + 8), areas.ReadUInt64(1, off + 8));
        }
    }

    [Fact]
    public void Merge_AreaRowsDigestCoversRowIdHashCopyOfAndSortedOverrides()
    {
        DatPatchMergeResult result = DatPatchMerger.Merge(BuildStock(), [Parse("""
        {
          "schemaVersion": 1,
          "modId": "lece-beach",
          "tables": {
            "WorldAreas": { "append": [ { "key": "lece_beach", "cloneFromId": "MapWorldsBeach",
              "fields": { "Id": "MapLeceBeach", "Name": "Lece Beach", "HASH16": 4660, "IsTown": false, "AreaLevel": 68 } } ] }
          }
        }
        """)], Schema);

        // The same text the server builds from mod.json "areas" (its digest test uses this vector too).
        const string expected = "1\tMapLeceBeach\t4660\tmapworldsbeach\tarealevel=68;istown=false\n";
        Assert.Equal(Sha256Hex(expected), result.RowMap.AreaRowsDigest);
        Assert.Contains("\"areaRowsDigest\"", result.RowMapJson, StringComparison.Ordinal);
    }

    [Fact]
    public void Merge_AreaRowsDigestIgnoresOtherTablesAndIsNullWithoutAreaAppends()
    {
        string Digest(string mapsBase, bool withArea, out string whole)
        {
            string area = withArea
                ? """ "WorldAreas": { "append": [ { "key": "lece_beach", "cloneFromId": "MapWorldsBeach", "fields": { "Id": "MapLeceBeach", "HASH16": 4660 } } ] },"""
                : string.Empty;
            DatPatchMergeResult r = DatPatchMerger.Merge(StockWithMapsAndNodes(), [Parse($$"""
            { "schemaVersion": 1, "modId": "m", "tables": { {{area}}
              "Maps": { "append": [ { "key": "map", "cloneFromRow": 0, "fields": { "BaseItemTypesKey": {{mapsBase}} } } ] } } }
            """)], Schema);
            whole = r.RowMap.Digest;
            return r.RowMap.AreaRowsDigest!;
        }

        string a = Digest("9", withArea: true, out string wholeA);
        string b = Digest("10", withArea: true, out string wholeB);
        Assert.NotEqual(wholeA, wholeB);
        Assert.Equal(a, b);
        Assert.Null(Digest("9", withArea: false, out _));
    }

    [Theory]
    [InlineData("""{ "Id": "MapLeceBeach", "HASH16": 4661 }""")]
    [InlineData("""{ "Id": "MapLeceBeach2", "HASH16": 4660 }""")]
    [InlineData("""{ "Id": "MapLeceBeach", "HASH16": 4660, "AreaLevel": 67 }""")]
    public void Merge_AreaRowsDigestChangesWithTheAreaRow(string fields)
    {
        string Digest(string f) => DatPatchMerger.Merge(BuildStock(), [Parse($$"""
            { "schemaVersion": 1, "modId": "m", "tables": { "WorldAreas": { "append": [
              { "key": "a", "cloneFromId": "MapWorldsBeach", "fields": {{f}} } ] } } }
            """)], Schema).RowMap.AreaRowsDigest!;

        Assert.NotEqual(Digest("""{ "Id": "MapLeceBeach", "HASH16": 4660 }"""), Digest(fields));
    }

    [Fact]
    public void Merge_AreaRowsDigestUsesTheStoredValuesAndTheStockIdOfTheCopy()
    {
        // The same row however the patch spells it: copyOf in another case, a bool as 0, an integer as a hex string.
        string Digest(string cloneFromId, string fields) => (DatPatchMerger.Merge(BuildStock(), [Parse($$"""
            { "schemaVersion": 1, "modId": "m", "tables": { "WorldAreas": { "append": [
              { "key": "a", "cloneFromId": "{{cloneFromId}}", "fields": { "Id": "MapLeceBeach", "HASH16": 4660, {{fields}} } } ] } } }
            """)], Schema).RowMap.AreaRowsDigest!);

        string expected = Sha256Hex("1\tMapLeceBeach\t4660\tmapworldsbeach\tarealevel=68;istown=false\n");
        Assert.Equal(expected, Digest("MapWorldsBeach", """ "IsTown": false, "AreaLevel": 68 """));
        Assert.Equal(expected, Digest("mapworldsbeach", """ "IsTown": 0, "AreaLevel": "0x44" """));
        Assert.Equal("1.1", AreaRowsDigest.Text(1.10000002f));
    }

    [Fact]
    public void Merge_AreaRowsDigestCarriesAModifyOfTheCopiedStockRow()
    {
        // One mod raises the stock area's level, another copies it: the copy holds level 70, which a server copying the
        // game's row does not, so the digest must show it. The append's own value wins on the same column.
        string Digest(string appendFields) => DatPatchMerger.Merge(BuildStock(),
        [
            Parse("""
            { "schemaVersion": 1, "modId": "first", "tables": { "WorldAreas": {
              "modify": [ { "id": "MapWorldsBeach", "fields": { "AreaLevel": 70, "Act": 2 } } ] } } }
            """),
            Parse($$"""
            { "schemaVersion": 1, "modId": "second", "tables": { "WorldAreas": { "append": [
              { "key": "a", "cloneFromId": "MapWorldsBeach", "fields": { "Id": "MapLeceBeach", "HASH16": 4660{{appendFields}} } } ] } } }
            """),
        ], Schema).RowMap.AreaRowsDigest!;

        Assert.Equal(Sha256Hex("1\tMapLeceBeach\t4660\tmapworldsbeach\tact=2;arealevel=70\n"), Digest(string.Empty));
        Assert.Equal(Sha256Hex("1\tMapLeceBeach\t4660\tmapworldsbeach\tact=2;arealevel=68\n"), Digest(""", "AreaLevel": 68"""));
        // HASH16 named by its offset is still HASH16, not an override.
        Assert.Equal(Digest(string.Empty), Digest(""", "@42": 4660"""));
    }

    [Theory]
    [InlineData("modify")]
    [InlineData("append")]
    public void Merge_AreaRowsDigestMarksAnArrayChangedByArrayOps(string where)
    {
        // A server copies the game's arrays, so a row whose array was changed by arrayOps (on the copied stock row or on
        // the appended row itself) must not give the digest of a plain copy.
        const string Op = """ "arrayOps": { "LoadingScreens": { "appendItems": [ "Art/Textures/Interface/Loadingimages/Lece.dds" ] } } """;
        string modify = where == "modify" ? $$"""{ "id": "MapWorldsBeach", {{Op}} }""" : """{ "id": "MapWorldsBeach", "fields": { "Act": 1 } }""";
        string append = where == "append" ? "," + Op : string.Empty;
        DatPatchMergeResult result = DatPatchMerger.Merge(BuildStock(),
        [
            Parse($$"""
            { "schemaVersion": 1, "modId": "first", "tables": { "WorldAreas": { "modify": [ {{modify}} ] } } }
            """),
            Parse($$"""
            { "schemaVersion": 1, "modId": "second", "tables": { "WorldAreas": { "append": [
              { "key": "a", "cloneFromId": "MapWorldsBeach", "fields": { "Id": "MapLeceBeach", "HASH16": 4660 }{{append}} } ] } } }
            """),
        ], Schema);

        string act = where == "append" ? "act=1;" : string.Empty;
        const string screens = """["Art/Textures/Interface/Loadingimages/Beach.dds","Art/Textures/Interface/Loadingimages/Lece.dds"]""";
        Assert.Equal(Sha256Hex($"1\tMapLeceBeach\t4660\tmapworldsbeach\t{act}loadingscreens={screens}\n"), result.RowMap.AreaRowsDigest);
    }

    [Fact]
    public void Merge_AreaRowsDigestReflectsResolvedTopologyArraysAndFinalOverrides()
    {
        string Digest(string fields, string op = "") => DatPatchMerger.Merge(BuildStock(), [Parse($$"""
            { "schemaVersion": 1, "modId": "m", "tables": { "WorldAreas": { "append": [
              { "key": "a", "cloneFromId": "MapWorldsBeach", "fields": { "Id": "MapLeceBeach", "HASH16": 4660{{fields}} }{{op}} } ] } } }
            """)], Schema).RowMap.AreaRowsDigest!;

        const string addSix = """, "arrayOps": { "TopologiesKeys": { "appendItems": [6] } }""";
        string expected = Sha256Hex("1\tMapLeceBeach\t4660\tmapworldsbeach\ttopologieskeys=[5,6]\n");
        Assert.Equal(expected, Digest("", addSix));
        Assert.Equal(expected, Digest(""", "@104": [ 5, 6 ]"""));
        Assert.Equal(expected, Digest(""", "TopologiesKeys": { "appendItems": [6] }"""));
        Assert.NotEqual(expected, Digest("", """, "arrayOps": { "TopologiesKeys": { "appendItems": [7] } }"""));
    }

    [Fact]
    public void Merge_AreaRowsDigestRetainsStockCopyIdAndResolvesReferenceOverrides()
    {
        var result = DatPatchMerger.Merge(BuildStock(), [Parse("""
          { "schemaVersion": 1, "modId": "m", "tables": {
            "WorldAreas": {
              "modify": [ { "id": "MapWorldsBeach", "fields": { "Id": "Renamed", "Inflection": "original" } } ],
              "append": [ { "key": "a", "cloneFromRow": 0, "fields": {
                "Id": "MapLeceBeach", "HASH16": 4660, "Inflection": "changed", "ParentTown_WorldAreasKey": "$lookup:WorldAreas:MapWorldsBeach"
              } } ]
            }
          } }
          """)], Schema);

        Assert.Equal(Sha256Hex("1\tMapLeceBeach\t4660\tmapworldsbeach\tinflection=\"changed\";parenttown_worldareaskey=0\n"),
            result.RowMap.AreaRowsDigest);
    }

    [Fact]
    public void Merge_AreaRowsDigestHasOneLinePerModRowInRowOrder()
    {
        DatPatchMergeResult result = DatPatchMerger.Merge(BuildStock(),
        [
            Parse("""
            { "schemaVersion": 1, "modId": "first", "tables": { "WorldAreas": { "append": [
              { "key": "a", "cloneFromRow": 0, "fields": { "Id": "FirstArea", "HASH16": 4660 } } ] } } }
            """),
            Parse("""
            { "schemaVersion": 1, "modId": "second", "tables": { "WorldAreas": { "append": [
              { "key": "b", "cloneFromId": "MapWorldsBeach", "fields": { "Id": "SecondArea", "HASH16": 4661, "Act": 3 } } ] } } }
            """),
        ], Schema);

        Assert.Equal(Sha256Hex("1\tFirstArea\t4660\tmapworldsbeach\t\n2\tSecondArea\t4661\tmapworldsbeach\tact=3\n"), result.RowMap.AreaRowsDigest);
    }

    [Fact]
    public void AreaRowsDigest_CanonicalTextMatchesTheServerVector()
    {
        // Shared with the server's ModAreaDigest test: keep both byte for byte the same.
        var overrides = new Dictionary<string, string>
        {
            ["AreaLevel"] = AreaRowsDigest.Text(68L),
            ["Act"] = AreaRowsDigest.Text(10L),
            ["Tag"] = AreaRowsDigest.Text("a\"b"),
            ["IsTown"] = AreaRowsDigest.Text(true),
        };
        AreaRow[] rows =
        [
            new(5001, "ModB", 2, "1_1_town", new Dictionary<string, string>()),
            new(5000, "ModA", 65535, "MapWorldsBeach", overrides),
        ];

        Assert.Equal(
            "5000\tModA\t65535\tmapworldsbeach\tact=10;arealevel=68;istown=true;tag=\"a\\u0022b\"\n5001\tModB\t2\t1_1_town\t\n",
            AreaRowsDigest.CanonicalText(rows));
        Assert.Equal(Sha256Hex(AreaRowsDigest.CanonicalText(rows)), AreaRowsDigest.Compute(rows));
        Assert.Equal("a3747b68463536460494aecae0049b2530a4c061af8f594f7e0bee8f08d0a02b", AreaRowsDigest.Compute(rows));
        Assert.Null(AreaRowsDigest.Compute([]));
    }

    [Theory]
    [InlineData(""" "Id": "A\u0000B" """)]
    [InlineData(""" "Id": "A\tB" """)]
    [InlineData(""" "Id": "A\u0085B" """)]
    [InlineData(""" "@0": "A\nB" """)]
    [InlineData(""" "Id": "A\uD800B" """)]
    public void Parse_RejectsAmbiguousAreaIdsBeforeDeployOrMerge(string fields)
    {
        var error = Assert.Throws<InvalidDataException>(() => Parse($$"""
            { "schemaVersion": 1, "modId": "m", "tables": { "WorldAreas": { "append": [
              { "key": "a", "cloneFromRow": 0, "fields": { {{fields}} } }
            ] } } }
            """));
        Assert.Contains("WorldAreas.Id", error.Message);
    }

    [Fact]
    public void Merge_RejectsAnUnpairedSurrogateInTheStockAreaId()
    {
        byte[] table = BuildStockTable(rows: 1, shareLoadingScreens: false);
        Dat64Table parsed = Dat64Table.Parse(table);
        int id = table.Length - parsed.VariableSection.Length + (int)parsed.ReadUInt64(0, IdOff);
        BinaryPrimitives.WriteUInt16LittleEndian(table.AsSpan(id, 2), 0xD800);
        var stock = new InMemoryDat64Source(new Dictionary<string, byte[]> { ["WorldAreas"] = table });
        var patch = Parse("""
            { "schemaVersion": 1, "modId": "m", "tables": { "WorldAreas": { "append": [
              { "key": "a", "cloneFromRow": 0, "fields": { "Id": "MapA" } }
            ] } } }
            """);

        var error = Assert.Throws<InvalidDataException>(() => DatPatchMerger.Merge(stock, [patch], Schema));
        Assert.Contains("invalid UTF-16 Id", error.Message);
    }

    [Theory]
    [InlineData(0x0A)]
    [InlineData(0x09)]
    [InlineData(0x85)]
    public void Merge_RejectsAControlCharacterInTheStockAreaId(int unit)
    {
        byte[] table = BuildStockTable(rows: 1, shareLoadingScreens: false);
        Dat64Table parsed = Dat64Table.Parse(table);
        int id = table.Length - parsed.VariableSection.Length + (int)parsed.ReadUInt64(0, IdOff);
        BinaryPrimitives.WriteUInt16LittleEndian(table.AsSpan(id, 2), (ushort)unit);
        var stock = new InMemoryDat64Source(new Dictionary<string, byte[]> { ["WorldAreas"] = table });
        var patch = Parse("""
            { "schemaVersion": 1, "modId": "m", "tables": { "WorldAreas": { "append": [
              { "key": "a", "cloneFromRow": 0, "fields": { "Id": "MapA" } }
            ] } } }
            """);

        var error = Assert.Throws<InvalidDataException>(() => DatPatchMerger.Merge(stock, [patch], Schema));
        Assert.Contains("WorldAreas stock row 0", error.Message);
        Assert.Contains("copyOf", error.Message);
    }

    [Fact]
    public void CanonicalText_RejectsUnpairedSurrogatesInEitherIdentity()
    {
        var fields = new Dictionary<string, string>();
        Assert.Throws<ArgumentException>(() => AreaRowsDigest.CanonicalText([new AreaRow(1, "Map\ud800", 2, "", fields)]));
        Assert.Throws<ArgumentException>(() => AreaRowsDigest.CanonicalText([new AreaRow(1, "Map", 2, "Stock\udc00", fields)]));
        Assert.Equal("1\tMap😀\t2\tstock😀\t\n",
            AreaRowsDigest.CanonicalText([new AreaRow(1, "Map😀", 2, "Stock😀", fields)]));
    }

    private static string Sha256Hex(string text) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    [Fact]
    public void VerifyNoPointerArrayAliasing_RejectsAnAppendedRowSharingAStringOrI32Array()
    {
        // Regression: a WorldAreas row appended with its template's LoadingScreens data (shared string[]) crashed the
        // 3.29.3d client on area entry (AV at Game.exe+0xF2E73). The check used to cover only foreignrow[] and row[].
        DatPatchMergeResult result = DatPatchMerger.Merge(BuildStock(), [Parse("""
        {
          "schemaVersion": 1,
          "modId": "lece-beach",
          "tables": { "WorldAreas": { "append": [ { "key": "a", "cloneFromRow": 0, "fields": { "Id": "MapA" } } ] } }
        }
        """)], Schema);
        Dat64TableSchema waSchema = Schema.GetRequiredTable("WorldAreas");

        foreach (int off in new[] { LoadingScreensOff, SpawnWeightValuesOff })
        {
            byte[] corrupted = (byte[])result.MergedTables["WorldAreas"].Clone();
            ulong stockOffset = Dat64Table.Parse(corrupted).ReadUInt64(0, off + 8);
            BinaryPrimitives.WriteUInt64LittleEndian(corrupted.AsSpan(4 + 662 + off + 8, 8), stockOffset);

            InvalidDataException ex = Assert.Throws<InvalidDataException>(() =>
                DatPatchMerger.VerifyNoPointerArrayAliasing(waSchema, Dat64Table.Parse(corrupted), stockRowCount: 1));
            Assert.Contains("WorldAreas[1]", ex.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void VerifyNoPointerArrayAliasing_ToleratesStockRowsSharingANonPointerArrayWhenOneIsModified()
    {
        // Modified rows keep their stock offsets; only pointer arrays are checked for them (as before).
        byte[] twoRows = BuildStockTable(rows: 2, shareLoadingScreens: true);
        Dat64TableSchema waSchema = Schema.GetRequiredTable("WorldAreas");
        DatPatchMerger.VerifyNoPointerArrayAliasing(waSchema, Dat64Table.Parse(twoRows), stockRowCount: 2, new HashSet<int> { 1 });
    }

    [Fact]
    public void Merge_AppendMapsAndAtlasNodeRowsPointingAtTheNewArea()
    {
        var stock = new InMemoryDat64Source(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["WorldAreas"] = BuildStockTable(rows: 1, shareLoadingScreens: false),
            ["Maps"] = BuildStockMaps(),
            ["AtlasNode"] = BuildStockAtlasNode(),
        });

        DatPatchMergeResult result = DatPatchMerger.Merge(stock, [Parse("""
        {
          "schemaVersion": 1,
          "modId": "lece-beach",
          "tables": {
            "WorldAreas": { "append": [ { "key": "lece_beach", "cloneFromId": "MapWorldsBeach", "fields": { "Id": "MapLeceBeach" } } ] },
            "Maps": { "append": [ { "key": "lece_beach_map", "cloneFromRow": 0,
                                    "fields": { "BaseItemTypesKey": 9, "Regular_WorldAreasKey": "$ref:WorldAreas:lece_beach" } } ] },
            "AtlasNode": { "append": [ { "key": "lece_beach_node", "cloneFromId": "MapWorldsBeach",
                                         "fields": { "Id": "MapLeceBeach", "Area1": "$ref:WorldAreas:lece_beach" } } ] }
          }
        }
        """)], Schema);

        Dat64Table maps = Dat64Table.Parse(result.MergedTables["Maps"]);
        Assert.Equal(143, maps.RowStride);
        Assert.Equal(2, maps.RowCount);
        Assert.Equal(9UL, maps.ReadUInt64(1, 0));
        Assert.Equal(1UL, maps.ReadUInt64(1, 16));
        Assert.Equal([4UL], maps.ReadForeignRowArray(1, 64));
        Assert.NotEqual(maps.ReadUInt64(0, 64 + 8), maps.ReadUInt64(1, 64 + 8));

        Dat64Table nodes = Dat64Table.Parse(result.MergedTables["AtlasNode"]);
        Assert.Equal(261, nodes.RowStride);
        Assert.Equal("MapLeceBeach", nodes.ReadString(1, 0));
        Assert.Equal(1UL, nodes.ReadUInt64(1, 8));
        Assert.Equal([0UL], nodes.ReadRowArray(1, 41));
        Assert.NotEqual(nodes.ReadUInt64(0, 41 + 8), nodes.ReadUInt64(1, 41 + 8));
        Assert.NotEqual(0, nodes.ReadUInt16(1, 123));
        Assert.NotEqual(nodes.ReadUInt16(0, 123), nodes.ReadUInt16(1, 123));
    }

    [LiveClientFact]
    public void Live329_StridesMatchAndAppendedMapAreaHasNoSharedArrays()
    {
        using var stock = new DirectoryDat64Source(LiveClientFactAttribute.ClientDir!);
        DatPatchMergeResult result = DatPatchMerger.Merge(stock, [Parse("""
        {
          "schemaVersion": 1,
          "modId": "lece-beach",
          "tables": {
            "WorldAreas": { "append": [ { "key": "lece_beach", "cloneFromId": "MapWorldsBeach", "fields": { "Id": "MapLeceBeach", "Name": "Lece Beach" } } ] },
            "Maps": { "append": [ { "key": "lece_beach_map", "cloneFromRow": 0, "fields": { "BaseItemTypesKey": "$lookup:BaseItemTypes:Metadata/Items/Currency/CurrencyIdentification", "Regular_WorldAreasKey": "$ref:WorldAreas:lece_beach" } } ] },
            "AtlasNode": { "append": [ { "key": "lece_beach_node", "cloneFromId": "MapWorldsBeach", "fields": { "Id": "MapLeceBeach", "Area1": "$ref:WorldAreas:lece_beach" } } ] }
          }
        }
        """)], Schema);

        foreach ((string table, int stride) in new[] { ("WorldAreas", 662), ("Maps", 143), ("AtlasNode", 261) })
        {
            Dat64Table merged = Dat64Table.Parse(result.MergedTables[table]);
            Assert.Equal(stride, merged.RowStride);
            int stockRows = merged.RowCount - 1;
            DatPatchMerger.VerifyNoPointerArrayAliasing(Schema.GetRequiredTable(table), merged, stockRows);
        }
    }

    [Theory]
    [InlineData("WorldAreas", """{ "key": "same_id", "cloneFromId": "MapWorldsBeach" }""")]
    [InlineData("AtlasNode", """{ "key": "same_id", "cloneFromId": "MapWorldsBeach" }""")]
    [InlineData("Maps", """{ "key": "same_base", "cloneFromRow": 0 }""")]
    [InlineData("WorldAreas", """{ "key": "stock_hash", "cloneFromId": "MapWorldsBeach", "fields": { "Id": "MapX", "HASH16": 48652 } }""")]
    public void Merge_RejectsACloneThatKeepsAUniqueKeyOrReusesAStockHash16(string table, string entry)
    {
        Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(StockWithMapsAndNodes(), [Parse($$"""
        { "schemaVersion": 1, "modId": "dup", "tables": { "{{table}}": { "append": [ {{entry}} ] } } }
        """)], Schema));
    }

    [Fact]
    public void Merge_ModifyingAStockAreaThatSharesLoadingScreensWithAnotherStockRowStillSucceeds()
    {
        var stock = new InMemoryDat64Source(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["WorldAreas"] = BuildStockTable(rows: 2, shareLoadingScreens: true),
        });

        DatPatchMergeResult result = DatPatchMerger.Merge(stock, [Parse("""
        { "schemaVersion": 1, "modId": "rename", "tables": { "WorldAreas": { "modify": [ { "id": "Area1", "fields": { "Name": "Renamed" } } ] } } }
        """)], Schema);
        Assert.Equal("Renamed", Dat64Table.Parse(result.MergedTables["WorldAreas"]).ReadString(1, NameOff));
    }

    [Fact]
    public void AtlasNode_MapNodeHeaderIsForeignRowAtOffset240WithStride261()
    {
        Dat64TableSchema nodeSchema = Schema.GetRequiredTable("AtlasNode");
        Assert.Equal(261, nodeSchema.RowStride);
        Assert.True(nodeSchema.TryResolveColumn("MapNodeHeader", out Dat64ColumnSchema? headerCol));
        Assert.NotNull(headerCol);
        Assert.Equal(240, headerCol!.Offset);
        Assert.Equal(16, headerCol.Size);
        Assert.Equal(Dat64ColumnType.ForeignRow, headerCol.Type);
        Assert.False(headerCol.IsArray);
        Assert.Equal("MapNodeHeader", headerCol.ReferenceTable);

        // Blank appended row must initialize MapNodeHeader to NullForeignRow rather than 0 (MapNodeHeader[0]).
        DatPatchMergeResult result = DatPatchMerger.Merge(StockWithMapsAndNodes(), [Parse("""
        {
          "schemaVersion": 1,
          "modId": "blank-node",
          "tables": {
            "AtlasNode": { "append": [ { "key": "blank", "fields": { "Id": "MapBlank" } } ] }
          }
        }
        """)], Schema);
        Dat64Table nodes = Dat64Table.Parse(result.MergedTables["AtlasNode"]);
        Assert.Equal(Dat64Table.NullForeignRow, nodes.ReadUInt64(1, 240));
        Assert.Equal(Dat64Table.NullForeignRow, nodes.ReadUInt64(1, 248));
    }

    [Fact]
    public void Merge_AppendTopologyAndPointANewAreaAtIt()
    {
        var stock = new InMemoryDat64Source(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["WorldAreas"] = BuildStockTable(rows: 1, shareLoadingScreens: false),
            ["Topologies"] = BuildStockTopologies(),
        });

        DatPatchMergeResult result = DatPatchMerger.Merge(stock, [Parse("""
        {
          "schemaVersion": 1,
          "modId": "lece-room",
          "tables": {
            "Topologies": { "append": [ { "key": "lece_room", "cloneFromId": "HideoutBlankBlack",
                                          "fields": { "Id": "LeceRoom", "DGRFile": "Metadata/Terrain/Mods/LeceRoom/room.dgr" } } ] },
            "WorldAreas": { "append": [ { "key": "lece_room_area", "cloneFromId": "MapWorldsBeach",
                                          "fields": { "Id": "LeceRoom", "TopologiesKeys": [ "$ref:Topologies:lece_room" ] } } ] }
          }
        }
        """)], Schema);

        Dat64Table tops = Dat64Table.Parse(result.MergedTables["Topologies"]);
        Assert.Equal(48, tops.RowStride);
        Assert.Equal(2, tops.RowCount);
        Assert.Equal("LeceRoom", tops.ReadString(1, 0));
        Assert.Equal("Metadata/Terrain/Mods/LeceRoom/room.dgr", tops.ReadString(1, 8));
        Assert.Equal(100, tops.ReadInt32(1, 16));
        Assert.Equal(50, tops.ReadInt32(1, 20));
        Assert.Equal(100, tops.ReadInt32(1, 24));
        Assert.Equal([0, 2], tops.ReadInt32Array(1, 28));
        Assert.NotEqual(tops.ReadUInt64(0, 28 + 8), tops.ReadUInt64(1, 28 + 8));
        Assert.Equal(60, tops.ReadInt32(1, 44));
        Assert.Equal(1, result.RowMap.Tables["Topologies"].Entries["lece_room"].RowIndex);

        Dat64Table areas = Dat64Table.Parse(result.MergedTables["WorldAreas"]);
        Assert.Equal([1UL], areas.ReadForeignRowArray(1, TopologiesOff));
        Assert.Equal([5UL], areas.ReadForeignRowArray(0, TopologiesOff));
    }

    [LiveClientFact]
    public void Live329_TopologiesStrideAndAppendedTopologyHasNoSharedArrays()
    {
        using var stock = new DirectoryDat64Source(LiveClientFactAttribute.ClientDir!);
        DatPatchMergeResult result = DatPatchMerger.Merge(stock, [Parse("""
        {
          "schemaVersion": 1,
          "modId": "lece-room",
          "tables": {
            "Topologies": { "append": [ { "key": "lece_room", "cloneFromId": "HideoutBlankBlack",
                                          "fields": { "Id": "LeceRoom", "DGRFile": "Metadata/Terrain/Mods/LeceRoom/room.dgr" } } ] }
          }
        }
        """)], Schema);

        Dat64Table tops = Dat64Table.Parse(result.MergedTables["Topologies"]);
        Assert.Equal(48, tops.RowStride);
        int stockRows = tops.RowCount - 1;
        int blankBlack = FindRow(tops, "HideoutBlankBlack");
        Assert.Equal("Metadata/Terrain/Missions/Hideouts/BlankBlack/Graphs/hideout.dgr", tops.ReadString(blankBlack, 8), ignoreCase: true);
        Assert.Equal([0], tops.ReadInt32Array(blankBlack, 28));
        Assert.Equal(60, tops.ReadInt32(blankBlack, 44));
        Assert.Equal("LeceRoom", tops.ReadString(stockRows, 0));
        Assert.Equal("Metadata/Terrain/Mods/LeceRoom/room.dgr", tops.ReadString(stockRows, 8));
        Assert.Equal([0], tops.ReadInt32Array(stockRows, 28));
        Assert.Equal(60, tops.ReadInt32(stockRows, 44));
        DatPatchMerger.VerifyNoPointerArrayAliasing(Schema.GetRequiredTable("Topologies"), tops, stockRows);

        static int FindRow(Dat64Table t, string id)
        {
            for (int r = 0; r < t.RowCount; r++)
            {
                if (t.ReadString(r, 0) == id)
                {
                    return r;
                }
            }

            throw new InvalidOperationException($"no Topologies row {id}");
        }
    }

    /// <summary>Stock Topologies: row 0 HideoutBlankBlack (Orientations [0, 2], Variant 60).</summary>
    private static byte[] BuildStockTopologies()
    {
        using var v = new VarSection();
        byte[] row = new byte[48];
        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(0, 8), v.Str("HideoutBlankBlack"));
        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(8, 8), v.Str("Metadata/Terrain/Missions/Hideouts/BlankBlack/Graphs/hideout.dgr"));
        BinaryPrimitives.WriteInt32LittleEndian(row.AsSpan(16, 4), 100);
        BinaryPrimitives.WriteInt32LittleEndian(row.AsSpan(20, 4), 50);
        BinaryPrimitives.WriteInt32LittleEndian(row.AsSpan(24, 4), 100);
        WriteArray(row, 28, 2, v.I32s(0, 2));
        BinaryPrimitives.WriteInt32LittleEndian(row.AsSpan(44, 4), 60);
        return new Dat64Table(1, 48, row, v.ToArray()).Serialize();
    }

    private static InMemoryDat64Source StockWithMapsAndNodes() =>
        new(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["WorldAreas"] = BuildStockTable(rows: 1, shareLoadingScreens: false),
            ["Maps"] = BuildStockMaps(),
            ["AtlasNode"] = BuildStockAtlasNode(),
        });

    private static DatPatchDocument Parse(string json) => DatPatchDocument.Parse(json);

    private static InMemoryDat64Source BuildStock() =>
        new(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["WorldAreas"] = BuildStockTable(rows: 1, shareLoadingScreens: false),
        });

    /// <summary>Stock WorldAreas: row 0 MapWorldsBeach with non-empty row[], string[], foreignrow[] and i32[] arrays.</summary>
    private static byte[] BuildStockTable(int rows, bool shareLoadingScreens)
    {
        Dat64TableSchema waSchema = Schema.GetRequiredTable("WorldAreas");
        using var v = new VarSection();
        ulong empty = v.Str(string.Empty);
        byte[] fixedRows = new byte[rows * 662];
        ulong screensData = 0;
        for (int r = 0; r < rows; r++)
        {
            Span<byte> row = fixedRows.AsSpan(r * 662, 662);
            foreach (Dat64ColumnSchema col in waSchema.Columns)
            {
                if (!col.IsArray && col.Type == Dat64ColumnType.String)
                {
                    BinaryPrimitives.WriteUInt64LittleEndian(row.Slice(col.Offset, 8), empty);
                }
                else if (col.Type == Dat64ColumnType.ForeignRow && !col.IsArray)
                {
                    BinaryPrimitives.WriteUInt64LittleEndian(row.Slice(col.Offset, 8), Dat64Table.NullForeignRow);
                    BinaryPrimitives.WriteUInt64LittleEndian(row.Slice(col.Offset + 8, 8), Dat64Table.NullForeignRow);
                }
            }

            BinaryPrimitives.WriteUInt64LittleEndian(row.Slice(IdOff, 8), v.Str(r == 0 ? "MapWorldsBeach" : $"Area{r}"));
            BinaryPrimitives.WriteUInt64LittleEndian(row.Slice(NameOff, 8), v.Str("Beach"));
            BinaryPrimitives.WriteUInt16LittleEndian(row.Slice(Hash16Off, 2), (ushort)(StockHash16 + r));

            if (r == 0 || !shareLoadingScreens)
            {
                screensData = v.U64s(v.Str("Art/Textures/Interface/Loadingimages/Beach.dds"));
            }

            WriteArray(row, LoadingScreensOff, 1, screensData);
            WriteArray(row, TopologiesOff, 1, v.U64s(5UL, Dat64Table.NullForeignRow));
            WriteArray(row, SpawnWeightValuesOff - 16, 1, v.U64s(2UL, Dat64Table.NullForeignRow)); // matching SpawnWeight_TagsKeys
            WriteArray(row, SpawnWeightValuesOff, 1, v.I32s(100));
            WriteArray(row, ConnectionsOff, 1, v.U64s(0UL));
        }

        return new Dat64Table(rows, 662, fixedRows, v.ToArray()).Serialize();
    }

    private static byte[] BuildStockMaps()
    {
        using var v = new VarSection();
        byte[] row = new byte[143];
        for (int off = 0; off < 64; off += 16)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(off, 8), Dat64Table.NullForeignRow);
            BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(off + 8, 8), Dat64Table.NullForeignRow);
        }

        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(0, 8), 3UL);
        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(16, 8), 0UL);
        WriteArray(row, 64, 1, v.U64s(4UL, Dat64Table.NullForeignRow));
        return new Dat64Table(1, 143, row, v.ToArray()).Serialize();
    }

    private static byte[] BuildStockAtlasNode()
    {
        Dat64TableSchema nodeSchema = Schema.GetRequiredTable("AtlasNode");
        using var v = new VarSection();
        ulong empty = v.Str(string.Empty);
        byte[] row = new byte[261];
        foreach (Dat64ColumnSchema col in nodeSchema.Columns)
        {
            if (!col.IsArray && col.Type == Dat64ColumnType.String)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(col.Offset, 8), empty);
            }
            else if (col.Type == Dat64ColumnType.ForeignRow && !col.IsArray)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(col.Offset, 8), Dat64Table.NullForeignRow);
                BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(col.Offset + 8, 8), Dat64Table.NullForeignRow);
            }
        }

        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(0, 8), v.Str("MapWorldsBeach"));
        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(8, 8), 0UL);
        WriteArray(row, 41, 1, v.U64s(0UL));
        BinaryPrimitives.WriteUInt16LittleEndian(row.AsSpan(123, 2), 0x1234);
        return new Dat64Table(1, 261, row, v.ToArray()).Serialize();
    }

    private static void WriteArray(Span<byte> row, int offset, ulong count, ulong dataOffset)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(row.Slice(offset, 8), count);
        BinaryPrimitives.WriteUInt64LittleEndian(row.Slice(offset + 8, 8), dataOffset);
    }

    private sealed class VarSection : IDisposable
    {
        private readonly MemoryStream _ms = new();

        public VarSection()
        {
            Span<byte> buf = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(buf, Dat64Table.Sentinel);
            _ms.Write(buf);
        }

        public ulong Str(string s)
        {
            ulong off = (ulong)_ms.Length;
            _ms.Write(Encoding.Unicode.GetBytes(s));
            _ms.Write([0, 0, 0, 0]);
            return off;
        }

        public ulong U64s(params ulong[] values)
        {
            ulong off = (ulong)_ms.Length;
            Span<byte> buf = stackalloc byte[8];
            foreach (ulong x in values)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(buf, x);
                _ms.Write(buf);
            }

            return off;
        }

        public ulong I32s(params int[] values)
        {
            ulong off = (ulong)_ms.Length;
            Span<byte> buf = stackalloc byte[4];
            foreach (int x in values)
            {
                BinaryPrimitives.WriteInt32LittleEndian(buf, x);
                _ms.Write(buf);
            }

            return off;
        }

        public byte[] ToArray() => _ms.ToArray();

        public void Dispose() => _ms.Dispose();
    }
}

/// <summary>A fact that runs only when <c>LOCALEXILE_STOCK_CLIENT_DIR</c> names a live 3.29.3d client (reported as skipped otherwise).</summary>
public sealed class LiveClientFactAttribute : FactAttribute
{
    public static readonly string? ClientDir = Environment.GetEnvironmentVariable("LOCALEXILE_STOCK_CLIENT_DIR");

    public LiveClientFactAttribute()
    {
        if (ClientDir is null || !File.Exists(Path.Combine(ClientDir, "Bundles2", "_.index.bin")))
        {
            Skip = "Set LOCALEXILE_STOCK_CLIENT_DIR to a live 3.29.3d client.";
        }
    }
}
