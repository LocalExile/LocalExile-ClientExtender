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
}
