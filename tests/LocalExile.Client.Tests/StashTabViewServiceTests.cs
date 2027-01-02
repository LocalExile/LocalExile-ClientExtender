using LocalExile.Client.Host.Native;
using LocalExile.Client.Host.Services;
using LocalExile.Client.Sdk.Engine;
using Xunit;

namespace LocalExile.Client.Tests;

public sealed class StashTabViewServiceTests
{
    private static HoveredItemInfo MakeItem(string metadataPath, uint stackSize = 1, string baseName = "Test Orb") =>
        new(
            EntityHandle: 0x1234,
            ControlHandle: 0,
            ItemId: 1,
            InventoryId: 10,
            GridX: 0,
            GridY: 0,
            Width: 1,
            Height: 1,
            MetadataPath: metadataPath,
            BaseName: baseName,
            StackSize: stackSize,
            MaxStackSize: 100,
            Rarity: ItemRarity.Normal,
            IsIdentified: true,
            IsCorrupted: false,
            ItemLevel: 80);

    private static (StashTabViewService Service, SimulatedNativeBridge Bridge, ScreensService Screens, StashAffinityService Affinity, OverlayService Overlay) CreateHarness()
    {
        var bridge = new SimulatedNativeBridge();
        var files = new FileOverlayService(bridge);
        var uiControls = new UiControlRegistry(bridge);
        var ui = new UiService(files, uiControls, bridge);
        var screens = new ScreensService(bridge, ui, files);
        var inventory = new InventoryService(bridge);
        var affinity = new StashAffinityService(bridge);
        var camera = new CameraService(bridge);
        var overlay = new OverlayService(bridge, static (_, _, _) => { }, static () => [], files: files);
        var service = new StashTabViewService(screens, inventory, affinity, camera, overlay);
        return (service, bridge, screens, affinity, overlay);
    }

    [Fact]
    public void MatchesTab_SupportsNormalPremiumAndQuadOnlyWhenAllowed()
    {
        var view = new StashTabViewDefinition
        {
            Key = "mod.orbs",
            TabName = "Anima",
            AllowQuadTab = false,
        };

        Assert.True(StashTabViewService.MatchesTab(view, new StashTabInfo(0, 10, StashTabType.Normal, "Anima")));
        Assert.True(StashTabViewService.MatchesTab(view, new StashTabInfo(1, 11, StashTabType.Premium, "anima")));
        Assert.False(StashTabViewService.MatchesTab(view, new StashTabInfo(2, 12, StashTabType.Quad, "Anima")));
        Assert.False(StashTabViewService.MatchesTab(view, new StashTabInfo(3, 13, StashTabType.Fragment, "Anima")));
        Assert.False(StashTabViewService.MatchesTab(view, new StashTabInfo(4, 14, StashTabType.Normal, "Other")));

        var quadAllowed = view with { AllowQuadTab = true };
        Assert.True(StashTabViewService.MatchesTab(quadAllowed, new StashTabInfo(2, 12, StashTabType.Quad, "Anima")));
    }

    [Fact]
    public void BuildLayout_MultiModSlotsAutoReflowAndGroupCleanly()
    {
        (StashTabViewService service, _, _, _, _) = CreateHarness();
        using (service)
        {
            using IDisposable viewSub = service.RegisterView(new StashTabViewDefinition
            {
                Key = "shared.currency",
                Title = "Mod Currencies",
                TabName = "Mod Currency",
                SocketSize = 64f,
                SocketPadding = 8f,
                ShowHeader = true,
            });

            using IDisposable modASub = service.RegisterSlots(
            [
                new StashTabSlotRegistration
                {
                    Id = "moda.orb1",
                    ViewKey = "shared.currency",
                    BaseItemTypeId = "Metadata/Items/Currency/ModAOrb1",
                    Group = "Alpha",
                    Order = 10,
                },
                new StashTabSlotRegistration
                {
                    Id = "moda.orb2",
                    ViewKey = "shared.currency",
                    BaseItemTypeId = "Metadata/Items/Currency/ModAOrb2",
                    Group = "Alpha",
                    Order = 20,
                },
            ]);

            IDisposable modBSub = service.RegisterSlot(new StashTabSlotRegistration
            {
                Id = "modb.token",
                ViewKey = "shared.currency",
                MetadataPrefix = "Metadata/Items/Currency/ModB/",
                Group = "Beta",
                Order = 5,
            });

            StashTabViewLayout? layout = service.BuildLayout(
                "shared.currency",
                panelWidth: 260f,
                panelHeight: 600f,
                items:
                [
                    MakeItem("Metadata/Items/Currency/ModAOrb1", stackSize: 4),
                    MakeItem("Metadata/Items/Currency/ModAOrb1", stackSize: 7),
                    MakeItem("Metadata/Items/Currency/ModB/Shard", stackSize: 2),
                    MakeItem("Metadata/Items/Currency/Unrelated", stackSize: 9),
                ]);

            Assert.NotNull(layout);
            Assert.Equal(2, layout.Groups.Count);
            Assert.Equal("Beta", layout.Groups[0].Label);
            Assert.Equal("Alpha", layout.Groups[1].Label);
            Assert.Equal(3, layout.Slots.Count);
            Assert.Single(layout.UnmatchedItems);

            // Occupied and summed stack sizes.
            StashTabViewSlotState orb1 = layout.Slots.Single(s => s.Registration.Id == "moda.orb1");
            Assert.True(orb1.IsOccupied);
            Assert.Equal(11u, orb1.TotalStackSize);
            Assert.Equal(2, orb1.MatchingItems.Count);

            // Empty recessed socket remains present.
            StashTabViewSlotState orb2 = layout.Slots.Single(s => s.Registration.Id == "moda.orb2");
            Assert.False(orb2.IsOccupied);
            Assert.Equal(0u, orb2.TotalStackSize);

            // Unloading Mod B reflows the layout cleanly.
            modBSub.Dispose();
            StashTabViewLayout? afterUnload = service.BuildLayout("shared.currency", 260f, 600f);
            Assert.NotNull(afterUnload);
            Assert.Single(afterUnload.Groups);
            Assert.Equal(2, afterUnload.Slots.Count);
        }
    }

    [Fact]
    public void AutoAffinityRoute_RespectsHeaderToggleAndUnregistersOnDispose()
    {
        (StashTabViewService service, _, _, StashAffinityService affinity, _) = CreateHarness();
        using (service)
        {
            IDisposable viewSub = service.RegisterView(new StashTabViewDefinition
            {
                Key = "anima.orbs",
                TabIndex = 5,
                AutoRegisterAffinityRoute = true,
                AffinityEnabled = true,
            });

            using IDisposable slotSub = service.RegisterSlot(new StashTabSlotRegistration
            {
                Id = "anima.orb.alpha",
                ViewKey = "anima.orbs",
                BaseItemTypeId = "Metadata/Items/Currency/AnimaOrbAlpha",
            });

            var ctx = new StashAffinityItemContext(MakeItem("Metadata/Items/Currency/AnimaOrbAlpha"));
            Assert.Equal((ushort)5, affinity.EvaluateRoutes(ctx).Single().TabIndex);

            bool? toggledTo = null;
            viewSub.Dispose();
            using IDisposable viewSub2 = service.RegisterView(new StashTabViewDefinition
            {
                Key = "anima.orbs",
                TabIndex = 5,
                AutoRegisterAffinityRoute = true,
                AffinityEnabled = true,
                OnAffinityToggled = state => toggledTo = state,
            });

            service.SetAffinityEnabled("anima.orbs", false);
            Assert.False(service.IsAffinityEnabled("anima.orbs"));
            Assert.Equal(false, toggledTo);
            Assert.Empty(affinity.EvaluateRoutes(ctx));

            service.SetAffinityEnabled("anima.orbs", true);
            Assert.Equal((ushort)5, affinity.EvaluateRoutes(ctx).Single().TabIndex);
        }
    }

    [Fact]
    public void HitTestAndCoordinateMapping_ScaleAcrossResolutions()
    {
        (StashTabViewService service, _, _, _, _) = CreateHarness();
        using (service)
        {
            using IDisposable slotSub = service.RegisterSlot(new StashTabSlotRegistration
            {
                Id = "test.slot",
                ViewKey = "view.test",
                BaseItemTypeId = "Metadata/Items/Currency/Test",
            });

            StashTabViewLayout? layout = service.BuildLayout("view.test", 600f, 800f);
            Assert.NotNull(layout);
            StashTabViewSlotState slot = Assert.Single(layout.Slots);

            Assert.Same(slot, service.HitTestSlot(layout, slot.X + 4f, slot.Y + 4f));
            Assert.Null(service.HitTestSlot(layout, -10f, -10f));

            UiRect grid = StashTabViewService.ComputeGridRectVirtual(new UiRect(0f, 100f, 850f, 1100f));
            Assert.True(grid.Width > 0f && grid.Height > 0f);

            var cam1080 = CameraState.Invalid with { ViewportWidth = 1920f, ViewportHeight = 1080f };
            Assert.True(StashTabViewService.TryMapVirtualToPixels(grid, cam1080, 1920, 1080, out _, out _, out float pw1080, out float ph1080, out _, out _));

            var cam1440 = CameraState.Invalid with { ViewportWidth = 2560f, ViewportHeight = 1440f };
            Assert.True(StashTabViewService.TryMapVirtualToPixels(grid, cam1440, 2560, 1440, out _, out _, out float pw1440, out float ph1440, out _, out _));

            Assert.True(pw1440 > pw1080);
            Assert.True(ph1440 > ph1080);
        }
    }

    [Fact]
    public void FormatStackCount_CompactsLargeValues()
    {
        Assert.Equal("42", StashTabViewService.FormatStackCount(42));
        Assert.Equal("9999", StashTabViewService.FormatStackCount(9999));
        Assert.Equal("12.5k", StashTabViewService.FormatStackCount(12500));
        Assert.Equal("2.5M", StashTabViewService.FormatStackCount(2_500_000));
    }

    [Fact]
    public void BuildLayout_SupportsVerticalCenterAlignmentAndInsetOverrides()
    {
        (StashTabViewService service, _, _, _, _) = CreateHarness();
        using (service)
        {
            using IDisposable topView = service.RegisterView(new StashTabViewDefinition
            {
                Key = "align.top",
                VerticalAlignment = StashTabViewVerticalAlignment.Top,
                HorizontalAlignment = StashTabViewHorizontalAlignment.Left,
                GridInsetTop = 220f,
                GridInsetBottom = 160f,
            });
            using IDisposable centerView = service.RegisterView(new StashTabViewDefinition
            {
                Key = "align.center",
                VerticalAlignment = StashTabViewVerticalAlignment.Center,
                HorizontalAlignment = StashTabViewHorizontalAlignment.Center,
            });

            using IDisposable s1 = service.RegisterSlot(new StashTabSlotRegistration
            {
                Id = "align.top.1",
                ViewKey = "align.top",
                BaseItemTypeId = "Metadata/Items/Currency/CurrencyRerollRare",
            });
            using IDisposable s2 = service.RegisterSlot(new StashTabSlotRegistration
            {
                Id = "align.center.1",
                ViewKey = "align.center",
                BaseItemTypeId = "Metadata/Items/Currency/CurrencyRerollRare",
            });

            StashTabViewLayout top = service.BuildLayout("align.top", 600f, 800f)!;
            StashTabViewLayout center = service.BuildLayout("align.center", 600f, 800f)!;

            Assert.True(center.Slots[0].Y > top.Slots[0].Y);
            Assert.True(center.Slots[0].X > top.Slots[0].X);

            UiRect customRect = StashTabViewService.ComputeGridRectVirtual(
                new UiRect(0f, 0f, 850f, 1600f),
                service.GetRegisteredViews().Single(v => v.Key == "align.top"));
            Assert.Equal(220f, customRect.Y);
            Assert.Equal(1600f - 220f - 160f, customRect.Height);
        }
    }
}
