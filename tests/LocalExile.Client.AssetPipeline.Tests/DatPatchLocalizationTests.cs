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
    [InlineData("English", "Name", "\"x\"", "not valid in localizedFields")]
    [InlineData("en", "Name", "\"x\"", "not valid in localizedFields")]
    [InlineData("zh-TW", "Id", "\"Metadata/Other\"", "primary ID")]
    [InlineData("zh-TW", "InheritsFrom", "\"Metadata/Other\"", "allowlisted display-text")]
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

    [Theory]
    [InlineData("ExecuteGEAL", "ScriptCommand")]
    [InlineData("MonsterVarieties", "AISFile")]
    [InlineData("ActiveSkills", "AIFile")]
    [InlineData("WorldAreas", "TSIFile")]
    [InlineData("CurrencyItems", "Action")]
    [InlineData("Mods", "MonsterOnDeath")]
    [InlineData("BuffDefinitions", "Id2")]
    [InlineData("ActiveSkills", "GrantedEffect")]
    public void DatLocaleMap_RejectsDisallowedGameplayColumnsWithDAT041(string tableName, string columnName)
    {
        Dat64TableSchema schema = Dat64SchemaRegistry.LoadDefault329().GetRequiredTable(tableName);
        var errors = new List<(string Code, string Message)>();
        using var doc = System.Text.Json.JsonDocument.Parse($$"""{ "zh-TW": { "{{columnName}}": "bad" } }""");
        var raw = DeserializeLocalizedFields(doc.RootElement);

        DatLocaleMap.ValidateAndNormalize(schema, raw, "bad-mod", "modify row 0", (c, m) => errors.Add((c, m)));

        (string code, _) = Assert.Single(errors);
        Assert.Equal(DatLocaleMap.InvalidFieldDiagnosticCode, code);
        Assert.Equal("DAT041", code);
        Assert.NotEqual(AscendancyAppendRules.DiagnosticCode, code);
    }

    [Fact]
    public void DatLocaleMap_RejectsUnnamedColumnWithDAT041AndUnknownLocaleWithDAT040AndPreservesCosmeticInvariant()
    {
        Dat64SchemaRegistry registry = Dat64SchemaRegistry.LoadDefault329();
        Dat64TableSchema tableWithUnnamed = registry.Tables.Values.First(t =>
            t.Columns.Any(c => !c.IsArray && c.Type == Dat64ColumnType.String &&
                c.Name.StartsWith("__col", StringComparison.OrdinalIgnoreCase)));
        Dat64ColumnSchema unnamedCol = tableWithUnnamed.Columns.First(c =>
            !c.IsArray && c.Type == Dat64ColumnType.String &&
            c.Name.StartsWith("__col", StringComparison.OrdinalIgnoreCase));

        var errors = new List<(string Code, string Message)>();
        using var doc = System.Text.Json.JsonDocument.Parse(
            $$"""{ "Klingon": { "Name": "x" }, "zh-TW": { "{{unnamedCol.Name}}": "y" } }""");
        DatLocaleMap.ValidateAndNormalize(
            tableWithUnnamed,
            DeserializeLocalizedFields(doc.RootElement),
            "bad-mod",
            "modify row 0",
            (c, m) => errors.Add((c, m)));

        Assert.Contains(errors, e => e.Code == "DAT040");
        Assert.Contains(errors, e => e.Code == "DAT041" && e.Message.Contains("unnamed", StringComparison.Ordinal));

        // Pin the exact allowlist of display-text columns allowed in localizedFields so accidental
        // additions to LocalizedDisplayColumns fail this test instead of passing tautologically.
        var pinnedLocalizedDisplayAllowlist = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Name", "Description", "Directions", "Text", "FlavourText",
            "DisplayedName", "ShortName", "XBoxDirections", "XBoxText", "XBoxText2",
            "PlaystationText", "DescriptionHardmode", "Description1", "Description2",
            "NameHardmode", "Text2", "DisplayString", "BuffName", "BuffDescription",
            "DialogueOption", "DialogueOption2", "RestrictedAreaText", "SupportText",
            "SupportName", "Inflection", "ReturnMessage", "FormatText",
            "WebsiteDescription", "Name1", "Name2", "GodName1", "GodName2",
            "GodName3", "GodName4",
        };
        var nonDisplayCosmeticColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Icon_DDSFile", "AOFile", "DDSFile", "AnimatedObject", "NodeIcon", "LoadingScreens",
        };

        foreach (Dat64TableSchema table in registry.Tables.Values)
        {
            foreach (Dat64ColumnSchema col in table.Columns)
            {
                bool allowed = !DatLocaleMap.IsForbiddenLocalizedColumn(table, col, out _);
                if (allowed)
                {
                    Assert.Contains(col.Name, pinnedLocalizedDisplayAllowlist);
                    Assert.DoesNotContain(col.Name, nonDisplayCosmeticColumns);
                    Assert.Equal(Dat64ColumnType.String, col.Type);
                    Assert.False(col.IsArray);
                }
                else if (nonDisplayCosmeticColumns.Contains(col.Name))
                {
                    Assert.True(DatLocaleMap.IsForbiddenLocalizedColumn(table, col, out _));
                }
            }
        }
    }

    [Fact]
    public void LocalizedFieldsOnlyModify_DoesNotPollutePrimaryModifiedRowsOrEmitPrimaryEdits()
    {
        Dat64TableSchema schema = Dat64SchemaRegistry.LoadDefault329().GetRequiredTable("BaseItemTypes");
        int nameOff = ColumnOffset(schema, "Name");

        byte[] stockEn = BuildBaseItemTypes(schema, (DatLocaleMap.ChaosOrbStockId, "Chaos Orb"));
        byte[] stockJa = BuildBaseItemTypes(schema, (DatLocaleMap.ChaosOrbStockId, "カオスのオーブ"));
        var source = new InMemoryDat64Source(new Dictionary<string, byte[]>
        {
            ["Data/BaseItemTypes.datc64"] = stockEn,
            ["Data/Japanese/BaseItemTypes.datc64"] = stockJa,
        });

        DatPatchDocument patch = DatPatchDocument.Parse("""
        {
          "modId": "loc-only-mod",
          "tables": {
            "BaseItemTypes": {
              "modify": [
                {
                  "rowIndex": 0,
                  "localizedFields": {
                    "ja": { "Name": "カオス改" }
                  }
                }
              ]
            }
          }
        }
        """);

        DatPatchMergeResult result = DatPatchMerger.Merge(source, [patch]);

        // Primary table has zero primary-row edits and keeps stock bytes.
        Assert.Empty(result.RowMap.Tables["BaseItemTypes"].ModifiedRows!);
        Assert.Equal("Chaos Orb", Dat64Table.Parse(result.MergedTables["BaseItemTypes"]).ReadString(0, nameOff));

        // Japanese sibling still receives the localizedFields-only modify.
        Dat64Table ja = Dat64Table.Parse(result.GeneratedOverlays["Data/Japanese/BaseItemTypes.datc64"]);
        Assert.Equal("カオス改", ja.ReadString(0, nameOff));

        // Thai alias normalizes cleanly for explicit selection; stock Chaos Orb probe returns false for unknown text.
        Assert.True(DatLocaleMap.TryNormalizeLocale("th", out string thaiCanonical));
        Assert.Equal(DatLocaleMap.Thai, thaiCanonical);
        Assert.False(DatLocaleMap.TryDetectLocaleFromCurrencyName("Unknown Orb", out _));
    }

    private static Dictionary<string, IReadOnlyDictionary<string, System.Text.Json.JsonElement>>
        DeserializeLocalizedFields(System.Text.Json.JsonElement root)
    {
        var result = new Dictionary<string, IReadOnlyDictionary<string, System.Text.Json.JsonElement>>();
        foreach (System.Text.Json.JsonProperty loc in root.EnumerateObject())
        {
            var fields = new Dictionary<string, System.Text.Json.JsonElement>();
            foreach (System.Text.Json.JsonProperty f in loc.Value.EnumerateObject())
            {
                fields[f.Name] = f.Value.Clone();
            }

            result[loc.Name] = fields;
        }

        return result;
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
