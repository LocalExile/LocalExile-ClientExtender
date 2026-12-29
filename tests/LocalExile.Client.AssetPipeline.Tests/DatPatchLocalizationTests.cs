using System.Buffers.Binary;
using System.Text;
using LocalExile.Client.AssetPipeline.Dat64;
using Xunit;

namespace LocalExile.Client.AssetPipeline.Tests;

public sealed class DatPatchLocalizationTests
{
    [Fact]
    public void AppendAndModify_AppliesLocalizedFieldsToSiblingsAndPreservesGameplayDigest()
    {
        Dat64TableSchema schema = Dat64SchemaRegistry.LoadDefault329().GetRequiredTable("BaseItemTypes");
        int idOff = schema.PrimaryIdColumn!.Offset;
        int nameOff = ColumnOffset(schema, "Name");

        byte[] stockEn = BuildBaseItemTypes(schema,
            (DatLocaleMap.ChaosOrbStockId, "Chaos Orb"),
            ("Metadata/Items/Currency/CurrencyUpgradeToRare", "Orb of Alchemy"));
        byte[] stockZhTw = BuildBaseItemTypes(schema,
            (DatLocaleMap.ChaosOrbStockId, "渾沌石"),
            ("Metadata/Items/Currency/CurrencyUpgradeToRare", "點金石"));
        byte[] stockJa = BuildBaseItemTypes(schema,
            (DatLocaleMap.ChaosOrbStockId, "カオスのオーブ"),
            ("Metadata/Items/Currency/CurrencyUpgradeToRare", "アルケミーオーブ"));
        byte[] stockRu = BuildBaseItemTypes(schema,
            (DatLocaleMap.ChaosOrbStockId, "Сфера хаоса"),
            ("Metadata/Items/Currency/CurrencyUpgradeToRare", "Сфера алхимии"));

        var source = new InMemoryDat64Source(new Dictionary<string, byte[]>
        {
            ["Data/BaseItemTypes.datc64"] = stockEn,
            ["Data/Traditional Chinese/BaseItemTypes.datc64"] = stockZhTw,
            ["Data/Japanese/BaseItemTypes.datc64"] = stockJa,
            ["Data/Russian/BaseItemTypes.datc64"] = stockRu,
        });

        DatPatchDocument patchWithLocalized = DatPatchDocument.Parse("""
        {
          "modId": "loc-mod",
          "tables": {
            "BaseItemTypes": {
              "modify": [
                {
                  "rowIndex": 0,
                  "fields": { "Name": "Chaos Orb Plus" },
                  "localizedFields": {
                    "zh-TW": { "Name": "渾沌石改" },
                    "Japanese": { "Name": "カオス改" }
                  }
                },
                {
                  "rowIndex": 1,
                  "localizedFields": {
                    "ru": { "Name": "Алхимия Плюс" }
                  }
                }
              ],
              "append": [
                {
                  "key": "siphon_orb",
                  "cloneFromRow": 0,
                  "fields": {
                    "Id": "Metadata/Items/Currency/Mods/loc-mod/SiphonOrb",
                    "Name": "Siphon Orb"
                  },
                  "localizedFields": {
                    "zh-TW": { "Name": "虹吸石" },
                    "ja": { "Name": "サイフォンオーブ" },
                    "Russian": { "Name": "Сфера сифона" }
                  }
                }
              ]
            }
          }
        }
        """);

        DatPatchDocument patchWithoutLocalized = DatPatchDocument.Parse("""
        {
          "modId": "loc-mod",
          "tables": {
            "BaseItemTypes": {
              "modify": [
                {
                  "rowIndex": 0,
                  "fields": { "Name": "Chaos Orb Plus" }
                }
              ],
              "append": [
                {
                  "key": "siphon_orb",
                  "cloneFromRow": 0,
                  "fields": {
                    "Id": "Metadata/Items/Currency/Mods/loc-mod/SiphonOrb",
                    "Name": "Siphon Orb"
                  }
                }
              ]
            }
          }
        }
        """);

        DatPatchMergeResult localizedResult = DatPatchMerger.Merge(source, [patchWithLocalized]);
        DatPatchMergeResult baseResult = DatPatchMerger.Merge(source, [patchWithoutLocalized]);

        // GameplayDigest MUST be byte-identical with and without localizedFields.
        Assert.NotNull(baseResult.RowMap.GameplayDigest);
        Assert.Equal(baseResult.RowMap.GameplayDigest, localizedResult.RowMap.GameplayDigest);

        // Primary table keeps canonical English display strings.
        Dat64Table primary = Dat64Table.Parse(localizedResult.MergedTables["BaseItemTypes"]);
        Assert.Equal("Chaos Orb Plus", primary.ReadString(0, nameOff));
        Assert.Equal("Orb of Alchemy", primary.ReadString(1, nameOff));
        Assert.Equal("Siphon Orb", primary.ReadString(2, nameOff));
        Assert.Equal("Metadata/Items/Currency/Mods/loc-mod/SiphonOrb", primary.ReadString(2, idOff));

        // Traditional Chinese sibling gets zh-TW overrides and preserves untouched row 1 stock text.
        Dat64Table zhTw = Dat64Table.Parse(
            localizedResult.GeneratedOverlays["Data/Traditional Chinese/BaseItemTypes.datc64"]);
        Assert.Equal("渾沌石改", zhTw.ReadString(0, nameOff));
        Assert.Equal("點金石", zhTw.ReadString(1, nameOff));
        Assert.Equal("虹吸石", zhTw.ReadString(2, nameOff));

        // Japanese sibling gets Japanese/ja overrides and preserves untouched row 1 stock text.
        Dat64Table ja = Dat64Table.Parse(
            localizedResult.GeneratedOverlays["Data/Japanese/BaseItemTypes.datc64"]);
        Assert.Equal("カオス改", ja.ReadString(0, nameOff));
        Assert.Equal("アルケミーオーブ", ja.ReadString(1, nameOff));
        Assert.Equal("サイフォンオーブ", ja.ReadString(2, nameOff));

        // Russian sibling gets English fallback on row 0 (no ru override), ru localized-only modify on row 1,
        // and ru localized append on row 2.
        Dat64Table ru = Dat64Table.Parse(
            localizedResult.GeneratedOverlays["Data/Russian/BaseItemTypes.datc64"]);
        Assert.Equal("Chaos Orb Plus", ru.ReadString(0, nameOff));
        Assert.Equal("Алхимия Плюс", ru.ReadString(1, nameOff));
        Assert.Equal("Сфера сифона", ru.ReadString(2, nameOff));
    }

    [Fact]
    public void OptInPrimaryLocale_AppliesLocalizedFieldsToPrimaryTableWhilePreservingGameplayDigest()
    {
        Dat64TableSchema schema = Dat64SchemaRegistry.LoadDefault329().GetRequiredTable("BaseItemTypes");
        int nameOff = ColumnOffset(schema, "Name");

        byte[] stockEn = BuildBaseItemTypes(schema, (DatLocaleMap.ChaosOrbStockId, "Chaos Orb"));
        byte[] stockInPlaceZhCn = BuildBaseItemTypes(schema, (DatLocaleMap.ChaosOrbStockId, "混沌石"));

        DatPatchDocument patch = DatPatchDocument.Parse("""
        {
          "modId": "loc-primary",
          "tables": {
            "BaseItemTypes": {
              "append": [
                {
                  "key": "custom_orb",
                  "cloneFromRow": 0,
                  "fields": {
                    "Id": "Metadata/Items/Currency/Mods/loc-primary/CustomOrb",
                    "Name": "Custom Orb"
                  },
                  "localizedFields": {
                    "zh-CN": { "Name": "自定义通货" }
                  }
                }
              ]
            }
          }
        }
        """);

        var enSource = new InMemoryDat64Source(new Dictionary<string, byte[]>
        {
            ["Data/BaseItemTypes.datc64"] = stockEn,
        });

        DatPatchMergeResult canonical = DatPatchMerger.Merge(enSource, [patch]);
        DatPatchMergeResult explicitZhCn = DatPatchMerger.Merge(
            enSource,
            [patch],
            options: new MergeOptions { PreferredPrimaryLocale = "zh-CN" });

        // Primary table is localized when PreferredPrimaryLocale is set, while GameplayDigest stays identical!
        Assert.Equal(canonical.RowMap.GameplayDigest, explicitZhCn.RowMap.GameplayDigest);
        Assert.Equal("Custom Orb", Dat64Table.Parse(canonical.MergedTables["BaseItemTypes"]).ReadString(1, nameOff));
        Assert.Equal("自定义通货", Dat64Table.Parse(explicitZhCn.MergedTables["BaseItemTypes"]).ReadString(1, nameOff));

        // Opt-in stock probe detects in-place Simplified Chinese BaseItemTypes without explicit PreferredPrimaryLocale.
        var zhSource = new InMemoryDat64Source(new Dictionary<string, byte[]>
        {
            ["Data/BaseItemTypes.datc64"] = stockInPlaceZhCn,
        });
        DatPatchMergeResult detectedZhCn = DatPatchMerger.Merge(
            zhSource,
            [patch],
            options: new MergeOptions { DetectPrimaryLocaleFromStock = true });
        Assert.Equal("自定义通货", Dat64Table.Parse(detectedZhCn.MergedTables["BaseItemTypes"]).ReadString(1, nameOff));
    }

    [Theory]
    [InlineData("Klingon", "Name", "\"x\"", "Invalid or unsupported locale")]
    [InlineData("../Evil", "Name", "\"x\"", "Invalid or unsupported locale")]
    [InlineData("zh-TW", "Id", "\"Metadata/Other\"", "primary ID")]
    [InlineData("zh-TW", "InheritsFrom", "\"Metadata/Other\"", "asset or metadata path")]
    [InlineData("zh-TW", "Width", "\"2\"", "not a scalar string")]
    [InlineData("zh-TW", "Name", "123", "must be a JSON string")]
    public void Merge_RejectsInvalidLocalizedFields(string locale, string field, string rawValue, string expectedError)
    {
        Dat64TableSchema schema = Dat64SchemaRegistry.LoadDefault329().GetRequiredTable("BaseItemTypes");
        var source = new InMemoryDat64Source(new Dictionary<string, byte[]>
        {
            ["Data/BaseItemTypes.datc64"] = BuildBaseItemTypes(schema, (DatLocaleMap.ChaosOrbStockId, "Chaos Orb")),
        });

        DatPatchDocument patch = DatPatchDocument.Parse($$"""
        {
          "modId": "bad-loc",
          "tables": {
            "BaseItemTypes": {
              "append": [
                {
                  "key": "bad_orb",
                  "cloneFromRow": 0,
                  "fields": {
                    "Id": "Metadata/Items/Currency/Mods/bad-loc/BadOrb",
                    "Name": "Bad Orb"
                  },
                  "localizedFields": {
                    "{{locale}}": { "{{field}}": {{rawValue}} }
                  }
                }
              ]
            }
          }
        }
        """);

        InvalidDataException ex = Assert.Throws<InvalidDataException>(() => DatPatchMerger.Merge(source, [patch]));
        Assert.Contains(expectedError, ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Merge_RejectsDuplicateLocaleAliasesAndClassifiesDirectionsCosmetic()
    {
        Dat64TableSchema schema = Dat64SchemaRegistry.LoadDefault329().GetRequiredTable("BaseItemTypes");
        var source = new InMemoryDat64Source(new Dictionary<string, byte[]>
        {
            ["Data/BaseItemTypes.datc64"] = BuildBaseItemTypes(schema, (DatLocaleMap.ChaosOrbStockId, "Chaos Orb")),
        });

        DatPatchDocument patch = DatPatchDocument.Parse("""
        {
          "modId": "dup-loc",
          "tables": {
            "BaseItemTypes": {
              "modify": [
                {
                  "rowIndex": 0,
                  "localizedFields": {
                    "zh-TW": { "Name": "A" },
                    "Traditional Chinese": { "Name": "B" }
                  }
                }
              ]
            }
          }
        }
        """);

        InvalidDataException ex = Assert.Throws<InvalidDataException>(() => DatPatchMerger.Merge(source, [patch]));
        Assert.Contains("Duplicate locale alias", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(Dat64TableClassification.IsCosmeticOnlyModification("CurrencyItems", ["Directions"]));
    }

    private static byte[] BuildBaseItemTypes(
        Dat64TableSchema schema,
        params (string Id, string Name)[] rows)
    {
        int idOff = schema.PrimaryIdColumn!.Offset;
        int nameOff = ColumnOffset(schema, "Name");
        int hashOff = schema.Hash32Column!.Offset;

        using var variable = new MemoryStream();
        variable.Write([0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB]);
        var fixedData = new byte[rows.Length * schema.RowStride];

        for (int i = 0; i < rows.Length; i++)
        {
            Span<byte> row = fixedData.AsSpan(i * schema.RowStride, schema.RowStride);
            ulong idPtr = AppendUtf16(variable, rows[i].Id);
            ulong namePtr = AppendUtf16(variable, rows[i].Name);
            BinaryPrimitives.WriteUInt64LittleEndian(row[idOff..], idPtr);
            BinaryPrimitives.WriteUInt64LittleEndian(row[nameOff..], namePtr);
            BinaryPrimitives.WriteUInt32LittleEndian(row[hashOff..], PoeHashing.Hash32Seed0(rows[i].Id));
        }

        return new Dat64Table(rows.Length, schema.RowStride, fixedData, variable.ToArray()).Serialize();
    }

    private static int ColumnOffset(Dat64TableSchema schema, string name)
    {
        Assert.True(schema.TryResolveColumn(name, out Dat64ColumnSchema? col) && col is not null);
        return col.Offset;
    }

    private static ulong AppendUtf16(MemoryStream stream, string text)
    {
        ulong offset = (ulong)stream.Position;
        stream.Write(Encoding.Unicode.GetBytes(text));
        stream.Write([0, 0, 0, 0]);
        return offset;
    }
}
