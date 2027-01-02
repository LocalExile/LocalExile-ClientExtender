using System.Text.Json;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.Sdk.Assets;
using Xunit;

namespace LocalExile.Client.AssetPipeline.Tests;

public sealed class StashTabLayoutPlannerTests
{
    [Fact]
    public void Plan_IsDeterministicAcrossModLoadOrdersAndSkipsReservedStockSlots()
    {
        var modA = new[]
        {
            new StashTabSlotDeclaration
            {
                Key = "moda.orb2",
                BaseItemTypeId = "Metadata/Items/Currency/ModAOrb2",
                Group = "Alpha",
                Order = 20,
            },
            new StashTabSlotDeclaration
            {
                Key = "moda.orb1",
                BaseItemTypeId = "Metadata/Items/Currency/ModAOrb1",
                Group = "Alpha",
                Order = 10,
            },
        };

        var modB = new[]
        {
            new StashTabSlotDeclaration
            {
                Key = "modb.token",
                BaseItemTypeId = "Metadata/Items/Currency/ModBToken",
                Group = "Beta",
                Order = 1,
            },
        };

        var opts = new StashTabLayoutPlanOptions
        {
            TargetTable = NativeStashLayoutKind.Fragment,
            Tab = 4,
            Subtab = 1,
            Columns = 2,
            StartSlotIndex = 10,
            ReservedSlotIndices = [11, 12, 13, 14],
        };

        StashTabLayoutPlan orderAB = StashTabLayoutPlanner.Plan([.. modA, .. modB], opts);
        StashTabLayoutPlan orderBA = StashTabLayoutPlanner.Plan([.. modB, .. modA], opts);

        Assert.Equal(orderAB.Slots.Select(s => s.Declaration.Key), orderBA.Slots.Select(s => s.Declaration.Key));
        Assert.Equal([10, 15, 16], orderAB.Slots.Select(s => s.FirstSlotIndex));
        Assert.Equal("FragmentStashTabLayout", orderAB.TableName);
        Assert.Empty(orderAB.Warnings);
        Assert.True(orderAB.Slots[2].YOffset > orderAB.Slots[0].YOffset);
    }

    [Theory]
    [InlineData(NativeStashLayoutKind.Fragment)]
    [InlineData(NativeStashLayoutKind.Currency)]
    [InlineData(NativeStashLayoutKind.Essence)]
    [InlineData(NativeStashLayoutKind.Delve)]
    [InlineData(NativeStashLayoutKind.Blight)]
    [InlineData(NativeStashLayoutKind.Delirium)]
    [InlineData(NativeStashLayoutKind.Ultimatum)]
    public void ToDatPatchDocument_EmitsOnlyValidSchemaColumnsForAllSupportedTables(NativeStashLayoutKind kind)
    {
        Dat64SchemaRegistry registry = Dat64SchemaRegistry.LoadDefault329();
        string tableName = StashTabLayoutPlanner.GetTableName(kind);
        Dat64TableSchema schema = registry.GetRequiredTable(tableName);
        var validCols = new HashSet<string>(
            schema.Columns.Where(c => c.Name is not null).Select(c => c.Name!),
            StringComparer.OrdinalIgnoreCase);

        DatPatchDocument doc = StashTabLayoutPlanner
            .Plan(
                [
                    new StashTabSlotDeclaration
                    {
                        Key = $"test.{kind}",
                        BaseItemTypeId = $"Metadata/Items/Currency/Test{kind}",
                        HideIfEmpty = true,
                    },
                ],
                new StashTabLayoutPlanOptions { TargetTable = kind, Tab = 4, Subtab = 1, SlotGroup = 2 })
            .ToDatPatchDocument("testmod");

        DatAppendEntry entry = Assert.Single(doc.Tables[tableName].Append);
        foreach (string col in entry.Fields.Keys)
        {
            Assert.True(validCols.Contains(col), $"Column '{col}' does not exist in {tableName}.");
        }

        if (kind == NativeStashLayoutKind.Essence)
        {
            Assert.False(entry.Fields.ContainsKey("SlotSize"));
            Assert.True(entry.Fields.ContainsKey("IsUpgradableEssenceSlot"));
        }
        else if (kind == NativeStashLayoutKind.Delve)
        {
            Assert.True(entry.Fields.ContainsKey("HideIfEmpty"));
            Assert.True(entry.Fields.ContainsKey("SlotSize"));
        }
    }

    [Fact]
    public void ExpandAll_SharesCurrencySlotSpaceReservesManualAppendsAndTrimsKeys()
    {
        var modA = new DatPatchDocument
        {
            ModId = "mod-a",
            Tables = new Dictionary<string, DatTablePatch>(StringComparer.OrdinalIgnoreCase)
            {
                ["CurrencyStashTabLayout"] = new DatTablePatch
                {
                    Append =
                    [
                        new DatAppendEntry
                        {
                            Key = "manual.slot0",
                            Fields = new Dictionary<string, JsonElement>
                            {
                                ["FirstSlotIndex"] = JsonSerializer.SerializeToElement(0),
                            },
                        },
                    ],
                },
            },
            StashSlots =
            [
                new StashTabSlotSpec
                {
                    Key = "  moda.orb.b  ",
                    BaseItemTypeId = "Metadata/Items/Currency/ModAOrbB",
                    TargetTable = NativeStashLayoutKind.Currency,
                    SlotGroup = 1,
                    Group = "Orbs",
                    Order = 2,
                },
            ],
        };
        var modB = new DatPatchDocument
        {
            ModId = "mod-b",
            StashSlots =
            [
                new StashTabSlotSpec
                {
                    Key = "modb.orb.a",
                    BaseItemTypeId = "Metadata/Items/Currency/ModBOrbA",
                    TargetTable = NativeStashLayoutKind.Currency,
                    SlotGroup = 2,
                    Group = "Orbs",
                    Order = 1,
                },
            ],
        };

        var source = new InMemoryDat64Source(new Dictionary<string, byte[]>());
        var registry = Dat64SchemaRegistry.LoadDefault329();

        List<DatPatchDocument> ab = StashTabLayoutPlanner.ExpandAll([modA, modB], source, registry);
        List<DatPatchDocument> ba = StashTabLayoutPlanner.ExpandAll([modB, modA], source, registry);

        int slotA_ab = ab[0].Tables["CurrencyStashTabLayout"].Append[1].Fields["FirstSlotIndex"].GetInt32();
        int slotB_ab = ab[1].Tables["CurrencyStashTabLayout"].Append[0].Fields["FirstSlotIndex"].GetInt32();
        int slotB_ba = ba[0].Tables["CurrencyStashTabLayout"].Append[0].Fields["FirstSlotIndex"].GetInt32();
        int slotA_ba = ba[1].Tables["CurrencyStashTabLayout"].Append[1].Fields["FirstSlotIndex"].GetInt32();

        // Slot 0 is reserved by manual append; modb.orb.a (Order 1) gets 1, moda.orb.b (Order 2) gets 2.
        Assert.Equal(1, slotB_ab);
        Assert.Equal(2, slotA_ab);
        Assert.Equal(slotB_ab, slotB_ba);
        Assert.Equal(slotA_ab, slotA_ba);
        Assert.Equal(1, ab[0].Tables["CurrencyStashTabLayout"].Append[1].Fields["SlotGroup"].GetInt32());
        Assert.Equal(2, ab[1].Tables["CurrencyStashTabLayout"].Append[0].Fields["SlotGroup"].GetInt32());
    }

    [Fact]
    public void DatPatchDocument_ParsesStringEnumTargetTableAndRejectsNullEntries()
    {
        string json = """
        {
          "modId": "demo",
          "stashSlots": [
            {
              "key": "demo.orb",
              "baseItemTypeId": "Metadata/Items/Currency/DemoOrb",
              "targetTable": "Currency",
              "slotGroup": 3
            }
          ]
        }
        """;
        DatPatchDocument doc = DatPatchDocument.Parse(json);
        Assert.Equal(NativeStashLayoutKind.Currency, doc.StashSlots[0].TargetTable);
        Assert.Equal(3, doc.StashSlots[0].SlotGroup);

        string badJson = """
        {
          "modId": "demo",
          "stashSlots": [null]
        }
        """;
        Assert.Throws<InvalidDataException>(() => DatPatchDocument.Parse(badJson));
    }

    [Fact]
    public void Plan_RejectsDuplicateKeysAndReportsReservedBoxOverlap()
    {
        var duplicate = new[]
        {
            new StashTabSlotDeclaration { Key = "dup", BaseItemTypeId = "A" },
            new StashTabSlotDeclaration { Key = "DUP", BaseItemTypeId = "B" },
        };
        Assert.Throws<InvalidOperationException>(() => StashTabLayoutPlanner.Plan(duplicate));

        StashTabLayoutPlan overlap = StashTabLayoutPlanner.Plan(
            [new StashTabSlotDeclaration { Key = "a", BaseItemTypeId = "ItemA" }],
            new StashTabLayoutPlanOptions
            {
                OriginX = 100,
                OriginY = 100,
                ReservedBoxes = [new StashTabSlotBox("stock.allflame1", 110, 110, 50, 50)],
            });
        Assert.Single(overlap.Warnings);
    }

    [Fact]
    public void GenerateBlankBackground_ValidatesBoundsAndProducesValidDdsHeader()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => StashTabLayoutPlanner.GenerateBlankBackgroundRgba32(0));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => StashTabLayoutPlanner.GenerateBlankBackgroundRgba32(DdsCodec.MaxTextureDimension + 1));

        byte[] px = StashTabLayoutPlanner.GenerateBlankBackgroundRgba32(64);
        Assert.Equal(64 * 64 * 4, px.Length);
        Assert.Equal(255, px[3]);

        byte[] dds = StashTabLayoutPlanner.GenerateBlankBackgroundDds(64);
        Assert.True(dds.Length > 128);
        Assert.Equal((byte)'D', dds[0]);
        Assert.Equal((byte)'D', dds[1]);
        Assert.Equal((byte)'S', dds[2]);
        Assert.Equal((byte)' ', dds[3]);
    }

    [Theory]
    [InlineData(NativeStashLayoutKind.Fragment)]
    [InlineData(NativeStashLayoutKind.Currency)]
    [InlineData(NativeStashLayoutKind.Essence)]
    [InlineData(NativeStashLayoutKind.Delve)]
    [InlineData(NativeStashLayoutKind.Blight)]
    [InlineData(NativeStashLayoutKind.Delirium)]
    [InlineData(NativeStashLayoutKind.Ultimatum)]
    public void ToDatPatchDocument_MergesEndToEndAcrossAllSupportedTables(NativeStashLayoutKind kind)
    {
        Dat64SchemaRegistry registry = Dat64SchemaRegistry.LoadDefault329();
        string tableName = StashTabLayoutPlanner.GetTableName(kind);
        Dat64TableSchema layoutSchema = registry.GetRequiredTable(tableName);
        Dat64TableSchema baseItemSchema = registry.GetRequiredTable("BaseItemTypes");

        string itemId = $"Metadata/Items/Currency/Test{kind}";
        byte[] baseItemsRaw = BuildSingleStringIdTable(baseItemSchema, itemId);
        byte[] layoutRaw = BuildSingleStringIdTable(layoutSchema, $"stock.{kind}");

        var source = new InMemoryDat64Source(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["BaseItemTypes"] = baseItemsRaw,
            [tableName] = layoutRaw,
        });

        DatPatchDocument patch = StashTabLayoutPlanner
            .Plan(
                [
                    new StashTabSlotDeclaration
                    {
                        Key = $"test.{kind}",
                        BaseItemTypeId = itemId,
                        HideIfEmpty = true,
                    },
                ],
                new StashTabLayoutPlanOptions
                {
                    TargetTable = kind,
                    Tab = 4,
                    Subtab = 1,
                    SlotGroup = 2,
                    StartSlotIndex = 7,
                    OriginX = 150,
                    OriginY = 210,
                })
            .ToDatPatchDocument("testmod");

        DatPatchMergeResult merged = DatPatchMerger.Merge(source, [patch], registry);
        Dat64Table mergedTable = Dat64Table.Parse(merged.MergedTables[tableName]);
        Assert.Equal(2, mergedTable.RowCount);

        Dat64ColumnSchema firstSlotCol = layoutSchema.Columns.First(
            c => string.Equals(c.Name, "FirstSlotIndex", StringComparison.OrdinalIgnoreCase));
        Dat64ColumnSchema xCol = layoutSchema.Columns.First(
            c => string.Equals(c.Name, "XOffset", StringComparison.OrdinalIgnoreCase));
        Dat64ColumnSchema yCol = layoutSchema.Columns.First(
            c => string.Equals(c.Name, "YOffset", StringComparison.OrdinalIgnoreCase));

        Assert.Equal(7, mergedTable.ReadInt32(1, firstSlotCol.Offset));
        Assert.Equal(150, mergedTable.ReadInt32(1, xCol.Offset));
        Assert.Equal(210, mergedTable.ReadInt32(1, yCol.Offset));
    }

    [Fact]
    public void ExpandAll_HandlesCaseInsensitiveAndTrimmedTablesDuplicateCaseAndEncodedManualSlots()
    {
        Dat64SchemaRegistry registry = Dat64SchemaRegistry.LoadDefault329();
        Dat64TableSchema currencySchema = registry.GetRequiredTable("CurrencyStashTabLayout");
        Dat64ColumnSchema firstSlotCol = currencySchema.Columns.First(
            c => string.Equals(c.Name, "FirstSlotIndex", StringComparison.OrdinalIgnoreCase));

        // Stock row 0 occupies FirstSlotIndex = 10; cloned append without explicit FirstSlotIndex reserves 10.
        byte[] stockBytes = BuildTableWithInt32Row(currencySchema.RowStride, firstSlotCol.Offset, 10);
        var source = new InMemoryDat64Source(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["CurrencyStashTabLayout"] = stockBytes,
        });

        // Duplicate-case & whitespace-padded table keys in mod.Tables (ordinal dict simulates raw JSON).
        var rawTables = new Dictionary<string, DatTablePatch>(StringComparer.Ordinal)
        {
            ["  currencyStashTabLayout  "] = new DatTablePatch
            {
                Append =
                [
                    new DatAppendEntry
                    {
                        Key = "manual.str",
                        Fields = new Dictionary<string, JsonElement>
                        {
                            ["  FirstSlotIndex  "] = JsonSerializer.SerializeToElement("11"),
                        },
                    },
                    new DatAppendEntry
                    {
                        Key = "manual.hex",
                        Fields = new Dictionary<string, JsonElement>
                        {
                            [$"@{firstSlotCol.Offset}"] = JsonSerializer.SerializeToElement("0xC"),
                        },
                    },
                ],
            },
            ["CURRENCYSTASHTABLAYOUT"] = new DatTablePatch
            {
                Append =
                [
                    new DatAppendEntry
                    {
                        Key = "manual.clone",
                        CloneFromRow = 0,
                        Fields = new Dictionary<string, JsonElement>(),
                    },
                ],
            },
        };

        var mod = new DatPatchDocument
        {
            ModId = "mod-casing",
            Tables = rawTables,
            StashSlots =
            [
                new StashTabSlotSpec
                {
                    Key = "auto.after",
                    BaseItemTypeId = "Metadata/Items/Currency/AutoAfter",
                    TargetTable = NativeStashLayoutKind.Currency,
                },
            ],
        };

        List<DatPatchDocument> expanded = StashTabLayoutPlanner.ExpandAll([mod], source, registry);
        DatTablePatch mergedTablePatch = expanded[0].Tables["CurrencyStashTabLayout"];
        DatAppendEntry autoEntry = mergedTablePatch.Append.Single(e => e.Key == "auto.after");

        // 10 (stock/clone), 11 ("11"), 12 ("0xC") are all reserved -> auto entry gets 13.
        Assert.Equal(13, autoEntry.Fields["FirstSlotIndex"].GetInt32());
    }

    [Fact]
    public void Validation_RejectsUndefinedEnumNegativeGapDuplicateLookupEmptyMaxAndZeroBox()
    {
        string badEnumJson = """
        {
          "modId": "demo",
          "stashSlots": [
            {
              "key": "demo.orb",
              "baseItemTypeId": "Metadata/Items/Currency/DemoOrb",
              "targetTable": 99
            }
          ]
        }
        """;
        Assert.Throws<InvalidDataException>(() => DatPatchDocument.Parse(badEnumJson));

        Assert.Throws<ArgumentOutOfRangeException>(() => StashTabLayoutPlanner.Plan(
            [],
            new StashTabLayoutPlanOptions { GroupGapY = -1 }));

        // Empty declarations must succeed even when ReservedSlotIndices contains int.MaxValue.
        StashTabLayoutPlan emptyPlan = StashTabLayoutPlanner.Plan(
            [],
            new StashTabLayoutPlanOptions { ReservedSlotIndices = [int.MaxValue] });
        Assert.Empty(emptyPlan.Slots);

        // Syntactic duplicate BaseItemTypeId ("Metadata/Items/X" vs "$lookup:BaseItemTypes:Metadata/Items/X").
        Assert.Throws<InvalidOperationException>(() => StashTabLayoutPlanner.Plan(
            [
                new StashTabSlotDeclaration { Key = "k1", BaseItemTypeId = "Metadata/Items/X" },
                new StashTabSlotDeclaration
                {
                    Key = "k2",
                    BaseItemTypeId = "$lookup:BaseItemTypes:Metadata/Items/X",
                },
            ]));

        // Zero/negative dimension box never overlaps.
        var zeroBox = new StashTabSlotBox("zero", 10, 10, 0, 10);
        Assert.False(zeroBox.Overlaps(5, 5, 20, 20));
        var validBox = new StashTabSlotBox("valid", 10, 10, 10, 10);
        Assert.False(validBox.Overlaps(12, 12, 0, 5));
        Assert.False(validBox.Overlaps(12, 12, -5, 5));

        // Cross-subtab duplicate Key on Fragment is rejected by ExpandAll.
        var source = new InMemoryDat64Source(new Dictionary<string, byte[]>());
        var registry = Dat64SchemaRegistry.LoadDefault329();
        var fragMod = new DatPatchDocument
        {
            ModId = "frag-dup",
            StashSlots =
            [
                new StashTabSlotSpec
                {
                    Key = "shared.key",
                    BaseItemTypeId = "Metadata/Items/Currency/FragA",
                    TargetTable = NativeStashLayoutKind.Fragment,
                    Tab = 1,
                    Subtab = 0,
                },
                new StashTabSlotSpec
                {
                    Key = "SHARED.KEY",
                    BaseItemTypeId = "Metadata/Items/Currency/FragB",
                    TargetTable = NativeStashLayoutKind.Fragment,
                    Tab = 1,
                    Subtab = 1,
                },
            ],
        };
        Assert.Throws<InvalidOperationException>(() => StashTabLayoutPlanner.ExpandAll([fragMod], source, registry));

        // Mismatched stock table stride is rejected by ExpandAll.
        Dat64TableSchema fragSchema = registry.GetRequiredTable("FragmentStashTabLayout");
        var badSource = new InMemoryDat64Source(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["FragmentStashTabLayout"] = BuildTableWithInt32Row(fragSchema.RowStride + 4, 0, 0),
        });
        var singleMod = new DatPatchDocument
        {
            ModId = "frag-stride",
            StashSlots =
            [
                new StashTabSlotSpec
                {
                    Key = "frag.one",
                    BaseItemTypeId = "Metadata/Items/Currency/FragOne",
                    TargetTable = NativeStashLayoutKind.Fragment,
                },
            ],
        };
        Assert.Throws<InvalidDataException>(() => StashTabLayoutPlanner.ExpandAll([singleMod], badSource, registry));
    }

    private static byte[] BuildSingleStringIdTable(Dat64TableSchema schema, string id)
    {
        Dat64ColumnSchema idCol = schema.PrimaryIdColumn!;
        byte[] idBytes = System.Text.Encoding.Unicode.GetBytes(id + "\0");
        var bytes = new byte[4 + schema.RowStride + 8 + idBytes.Length];
        BitConverter.TryWriteBytes(bytes.AsSpan(0, 4), 1);
        // Offset 8 in variable section (after 8-byte 0xBB separator) holds the UTF-16 string.
        BitConverter.TryWriteBytes(bytes.AsSpan(4 + idCol.Offset, 8), 8L);
        int sepOffset = 4 + schema.RowStride;
        for (int i = 0; i < 8; i++)
        {
            bytes[sepOffset + i] = 0xBB;
        }

        idBytes.CopyTo(bytes, sepOffset + 8);
        return bytes;
    }

    private static byte[] BuildTableWithInt32Row(int rowStride, int fieldOffset, int value)
    {
        var bytes = new byte[4 + rowStride + 8];
        BitConverter.TryWriteBytes(bytes.AsSpan(0, 4), 1);
        BitConverter.TryWriteBytes(bytes.AsSpan(4 + fieldOffset, 4), value);
        int sepOffset = 4 + rowStride;
        for (int i = 0; i < 8; i++)
        {
            bytes[sepOffset + i] = 0xBB;
        }

        return bytes;
    }
}
