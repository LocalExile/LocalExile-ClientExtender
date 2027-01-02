using LocalExile.Client.AssetPipeline.Dat64;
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

        // Simulate ScarabMercenaries1..4 occupying slots 11..14 on Subtab 1.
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

        // Alpha group rows come first, Beta group starts below with extra GroupGapY.
        Assert.True(orderAB.Slots[2].YOffset > orderAB.Slots[0].YOffset);
    }

    [Fact]
    public void ToDatPatchDocument_EmitsFragmentAndCurrencySchemasCleanly()
    {
        var decls = new[]
        {
            new StashTabSlotDeclaration
            {
                Key = "anima.orb.alpha",
                BaseItemTypeId = "Metadata/Items/Currency/AnimaAlpha",
                Group = "Orbs",
                Order = 1,
                HideIfEmpty = false,
            },
        };

        DatPatchDocument fragDoc = StashTabLayoutPlanner
            .Plan(decls, new StashTabLayoutPlanOptions { TargetTable = NativeStashLayoutKind.Fragment, Tab = 4, Subtab = 1 })
            .ToDatPatchDocument("animaleague");

        Assert.True(fragDoc.Tables.ContainsKey("FragmentStashTabLayout"));
        DatAppendEntry fragEntry = Assert.Single(fragDoc.Tables["FragmentStashTabLayout"].Append);
        Assert.True(fragEntry.Fields.ContainsKey("StoredItems"));
        Assert.True(fragEntry.Fields.ContainsKey("HideIfEmpty"));

        DatPatchDocument currDoc = StashTabLayoutPlanner
            .Plan(decls, new StashTabLayoutPlanOptions { TargetTable = NativeStashLayoutKind.Currency, SlotGroup = 2 })
            .ToDatPatchDocument("animaleague");

        Assert.True(currDoc.Tables.ContainsKey("CurrencyStashTabLayout"));
        DatAppendEntry currEntry = Assert.Single(currDoc.Tables["CurrencyStashTabLayout"].Append);
        Assert.True(currEntry.Fields.ContainsKey("StoredItem"));
        Assert.True(currEntry.Fields.ContainsKey("ShowIfEmpty"));
        Assert.True(currEntry.Fields.ContainsKey("SlotGroup"));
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
    public void GenerateBlankBackgroundRgba32_ProducesOpaqueProceduralPixels()
    {
        byte[] px = StashTabLayoutPlanner.GenerateBlankBackgroundRgba32(64);
        Assert.Equal(64 * 64 * 4, px.Length);
        Assert.Equal(255, px[3]);
    }

    [Fact]
    public void GenerateBlankBackgroundDds_ProducesValidDdsHeader()
    {
        byte[] dds = StashTabLayoutPlanner.GenerateBlankBackgroundDds(64);
        Assert.True(dds.Length > 128);
        Assert.Equal((byte)'D', dds[0]);
        Assert.Equal((byte)'D', dds[1]);
        Assert.Equal((byte)'S', dds[2]);
        Assert.Equal((byte)' ', dds[3]);
    }

    [Fact]
    public void ExpandAll_MergesDeclarativeStashSlotsDeterministicallyAcrossMods()
    {
        var modA = new DatPatchDocument
        {
            ModId = "mod-a",
            StashSlots =
            [
                new StashTabSlotSpec
                {
                    Key = "moda.orb.b",
                    BaseItemTypeId = "Metadata/Items/Currency/ModAOrbB",
                    TargetTable = NativeStashLayoutKind.Fragment,
                    Tab = 4,
                    Subtab = 1,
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
                    TargetTable = NativeStashLayoutKind.Fragment,
                    Tab = 4,
                    Subtab = 1,
                    Group = "Orbs",
                    Order = 1,
                },
            ],
        };

        var source = new InMemoryDat64Source(new Dictionary<string, byte[]>());
        var registry = Dat64SchemaRegistry.LoadDefault329();

        List<DatPatchDocument> ab = StashTabLayoutPlanner.ExpandAll([modA, modB], source, registry);
        List<DatPatchDocument> ba = StashTabLayoutPlanner.ExpandAll([modB, modA], source, registry);

        int slotA_ab = ab[0].Tables["FragmentStashTabLayout"].Append[0].Fields["FirstSlotIndex"].GetInt32();
        int slotB_ab = ab[1].Tables["FragmentStashTabLayout"].Append[0].Fields["FirstSlotIndex"].GetInt32();
        int slotB_ba = ba[0].Tables["FragmentStashTabLayout"].Append[0].Fields["FirstSlotIndex"].GetInt32();
        int slotA_ba = ba[1].Tables["FragmentStashTabLayout"].Append[0].Fields["FirstSlotIndex"].GetInt32();

        // modb.orb.a (Order 1) always gets slot 0; moda.orb.b (Order 2) always gets slot 1.
        Assert.Equal(0, slotB_ab);
        Assert.Equal(1, slotA_ab);
        Assert.Equal(slotB_ab, slotB_ba);
        Assert.Equal(slotA_ab, slotA_ba);
        Assert.Empty(ab[0].StashSlots);
        Assert.Empty(ab[1].StashSlots);
    }
}
