using LocalExile.Client.Host;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk.Engine;
using Xunit;

namespace LocalExile.Client.Tests;

public sealed class ScreenSlotLifecycleTests
{
    private static readonly string[] StockModes = ["Hardcore", "SSF", "Ruthless"];

    [Theory]
    [InlineData(ScreenSlot.InventoryToolbar, GamePanel.Inventory, 970, 1350, 24, 682)]
    [InlineData(ScreenSlot.StashHeader, GamePanel.Stash, 970, 1344, 24, 10)]
    [InlineData(ScreenSlot.StashFooter, GamePanel.Stash, 970, 1344, 24, 1298)]
    [InlineData(ScreenSlot.MapTabBar, GamePanel.MapStash, 900, 950, 24, 890)]
    [InlineData(ScreenSlot.BlightTabBar, GamePanel.BlightStash, 900, 1040, 24, 977)]
    [InlineData(ScreenSlot.PassiveTreeHeader, GamePanel.PassiveTree, 1380, 70, 340, 16)]
    [InlineData(ScreenSlot.CreateCharacterBar, GamePanel.None, 1024, 110, 24, 64)]
    [InlineData(ScreenSlot.MercenaryEncounterActions, GamePanel.MercenaryEncounter, 960, 1344, 24, 1298)]
    public void PanelFrames_LandAtParentLocalCoordinatesAndFollowTheSameParent(
        ScreenSlot slot, GamePanel panel, float width, float height, float x, float y)
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true, SimulatedRectFollowsLayout = true };
        using var host = new ClientHostRuntime(bridge);
        var parent = bridge.RegisterSimulatedStockControl("panel", rect: new UiRect(1120f, 90f, width, height));
        bridge.SimulatedPositionMapping = (child, dx, dy) =>
            (parent.Rect.X + (parent.Rect.Width - child.Width) / 2f + dx,
             parent.Rect.Y + (parent.Rect.Height - child.Height) / 2f + dy);
        bridge.SimulatedPreGameScreen = panel == GamePanel.None ? PreGameScreen.CreateCharacter : PreGameScreen.InGame;
        bridge.SimulatedActivePanels = panel;
        bridge.SetSimulatedPanelHandle(panel, parent.Handle);
        bridge.SetSimulatedSlotParentHandle(slot, parent.Handle);
        host.TickFrame();

        using var second = host.Screens.RegisterSlotButton(slot, "second", "Second", () => { },
            new SlotAttachmentOptions(Order: 2, Width: 135f, Height: 34f));
        using var first = host.Screens.RegisterSlotButton(slot, "first", "First", () => { },
            new SlotAttachmentOptions(Order: 1, Width: 90f, Height: 34f, Spacing: 8f));
        Assert.Equal(new UiRect(x, y, 90f, 34f), first.ComputedRect);
        Assert.Equal(new UiRect(x + 98f, y, 135f, 34f), second.ComputedRect);
        AssertPlacement(first);
        AssertPlacement(second);

        var frame = bridge.GetSimulatedNativeUiControlByHandle(second.Control!.NativeHandle)!;
        int updates = frame.LayoutUpdateCount;
        host.TickFrame();
        Assert.Equal(updates, frame.LayoutUpdateCount);
        parent.Rect = new UiRect(41f, 33f, width + 160f, height + 80f);
        host.TickFrame();
        Assert.True(frame.LayoutUpdateCount > updates);
        AssertPlacement(first);
        AssertPlacement(second);

        first.Dispose();
        Assert.Equal(x, second.ComputedRect.X);
        AssertPlacement(second);

        void AssertPlacement(ISlotAttachment attachment)
        {
            UiRect target = attachment.ComputedRect;
            Assert.InRange(target.X, 0f, parent.Rect.Width - target.Width);
            Assert.InRange(target.Y, 0f, parent.Rect.Height - target.Height);
            Assert.Equal(target with { X = parent.Rect.X + target.X, Y = parent.Rect.Y + target.Y }, attachment.Control!.Rect);
        }
    }

    [Fact]
    public void HudFrames_KeepTheirRightMarginOnAspectChange()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true, SimulatedRectFollowsLayout = true };
        using var host = new ClientHostRuntime(bridge);
        var hud = bridge.RegisterSimulatedStockControl("hud", rect: new UiRect(0, 0, 2560, 1600));
        bridge.SimulatedInGameUiHandle = hud.Handle;
        bridge.SimulatedPositionMapping = (child, dx, dy) =>
            ((hud.Rect.Width - child.Width) / 2f + dx, (hud.Rect.Height - child.Height) / 2f + dy);
        host.TickFrame();

        using var slot = host.Screens.RegisterSlotButton(ScreenSlot.HudTopRight, "status", "Status", () => { },
            new SlotAttachmentOptions(Width: 100, Height: 40));
        Assert.Equal(new UiRect(2444, 16, 100, 40), slot.Control!.Rect);
        hud.Rect = hud.Rect with { Width = 2844 };
        host.TickFrame();
        Assert.Equal(new UiRect(2728, 16, 100, 40), slot.Control.Rect);
        bridge.SimulatedMinimapVisible = true;
        host.TickFrame();
        Assert.Equal(new UiRect(2308, 16, 100, 40), slot.Control.Rect);
    }

    [Fact]
    public void StashFooter_WrapsAsOneStripAboveTheLowerEdge()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var host = new ClientHostRuntime(bridge);
        var panel = bridge.RegisterSimulatedStockControl("stash", rect: new UiRect(0f, 0f, 300f, 1100f));
        bridge.SimulatedActivePanels = GamePanel.Stash;
        bridge.SetSimulatedPanelHandle(GamePanel.Stash, panel.Handle);
        host.TickFrame();
        using var top = host.Screens.RegisterSlotButton(ScreenSlot.StashFooter, "a", "A", () => { },
            new SlotAttachmentOptions(Width: 180f));
        using var bottom = host.Screens.RegisterSlotButton(ScreenSlot.StashFooter, "b", "B", () => { },
            new SlotAttachmentOptions(Width: 180f));
        Assert.Equal(top.ComputedRect.X, bottom.ComputedRect.X);
        Assert.True(top.ComputedRect.Y + top.ComputedRect.Height < bottom.ComputedRect.Y);
        Assert.Equal(1088f, bottom.ComputedRect.Y + bottom.ComputedRect.Height);
    }

    [Fact]
    public void MercenaryActions_FollowOnlyTheOpenEncounterPanel()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true, SimulatedPreGameScreen = PreGameScreen.InGame };
        using var host = new ClientHostRuntime(bridge);
        List<ScreenChangedEventArgs> changes = [];
        host.Screens.ScreenChanged += changes.Add;
        var panel = bridge.RegisterSimulatedStockControl("EncounterMercenaryLoadout", rect: new UiRect(0f, 0f, 900f, 1300f));
        bridge.SetSimulatedPanelHandle(GamePanel.MercenaryEncounter, panel.Handle);
        int clicks = 0;
        using var slot = host.Screens.RegisterSlotButton(ScreenSlot.MercenaryEncounterActions, "exile", "Exile", () => clicks++);
        Assert.False(slot.IsAttached);
        bridge.SimulatedActivePanels = GamePanel.MercenaryEncounter;
        host.TickFrame();
        Assert.True(host.Screens.IsPanelOpen(GamePanel.MercenaryEncounter));
        Assert.Equal(panel.Handle, Assert.Single(changes).PanelControl!.NativeHandle);
        nint frame = slot.Control!.NativeHandle;
        Assert.Equal(panel.Handle, bridge.GetNativeUiParent(frame));
        slot.Control.Require<IButton>("btn").Click();
        Assert.Equal(1, clicks);
        bridge.SimulatedActivePanels = GamePanel.None;
        host.TickFrame();
        Assert.False(slot.IsAttached);
        Assert.Contains(frame, bridge.DestroyedNativeUiHandles);
        Assert.Equal(new ScreenChangedEventArgs(GamePanel.MercenaryEncounter, false, null), changes[^1]);
    }

    [Fact]
    public void DisposingModes_RemovesOnlyTheirCheckBoxesAndRestoresStockGeometry()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var host = new ClientHostRuntime(bridge);
        var card = bridge.RegisterSimulatedStockControl("Standard", rect: new UiRect(0, 0, 500, 905));
        var stack = bridge.RegisterSimulatedStockControl("stack", card.Handle, rect: new UiRect(120, 700, 260, 177));
        var stock = StockModes.Select((name, i) =>
            bridge.RegisterSimulatedStockControl(name, stack.Handle, rect: new UiRect(0, i * 59, 210 + i * 20, 59))).ToArray();
        UiRect[] sizes = [.. stock.Select(cb => cb.Rect)];
        UiRect originalStack = stack.Rect;
        bridge.SimulateLeagueOverlayFilled(0x8800, [new LeagueCardInfo(0, "Standard", card.Handle, stack.Handle, 3, 652f, 700f, 250f)]);

        using var a = host.Screens.RegisterLeagueCardMode(new("a", "First", Order: 10));
        nint first = bridge.GetNativeUiChildren(stack.Handle)[3];
        Assert.True(bridge.SimulateNativeUiCheckBoxChanged(first, true));
        using var b = host.Screens.RegisterLeagueCardMode(new("b", "A much wider second option", Order: 5));
        var children = bridge.GetNativeUiChildren(stack.Handle);
        Assert.Equal(5, children.Count);
        Assert.Contains(first, bridge.DestroyedNativeUiHandles);
        Assert.True(bridge.GetSimulatedNativeUiControlByHandle(children[4])!.IsChecked);
        Assert.True(stock[0].Rect.Height < 59f);
        Assert.NotEqual(originalStack, stack.Rect);

        b.Dispose();
        b.Dispose();
        Assert.Equal(4, bridge.GetNativeUiChildren(stack.Handle).Count);
        Assert.Equal(4, host.Screens.LastLeagueCardLayouts[0].TotalCheckboxes);
        Assert.True(bridge.SimulateNativeUiCheckBoxChanged(children[4], false));
        Assert.False(a.GetChecked("Standard"));
        a.Dispose();
        Assert.Equal(stock.Select(cb => cb.Handle), bridge.GetNativeUiChildren(stack.Handle));
        Assert.Equal(sizes, stock.Select(cb => cb.Rect));
        Assert.Equal(originalStack, stack.Rect);
        Assert.Empty(host.Screens.LastLeagueCardLayouts);
        Assert.Equal(3, bridge.DestroyedNativeUiHandles.Distinct().Count());
        Assert.Equal(3, bridge.DestroyedNativeUiHandles.Count);

        using var reload = host.Screens.RegisterLeagueCardMode(new("a", "Reloaded"));
        Assert.Equal(4, bridge.GetNativeUiChildren(stack.Handle).Count);
        host.Screens.Dispose();
        Assert.Equal(stock.Select(cb => cb.Handle), bridge.GetNativeUiChildren(stack.Handle));
        Assert.Equal(originalStack, stack.Rect);
    }

    [Fact]
    public void OverlayFill_DetachesLiveCharacterBarBeforeNotificationAndForgetsRebuiltCards()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true, SimulatedPreGameScreen = PreGameScreen.CreateCharacter };
        using var host = new ClientHostRuntime(bridge);
        var frame = bridge.RegisterSimulatedStockControl("create_character_frame");
        bridge.SetSimulatedSlotParentHandle(ScreenSlot.CreateCharacterBar, frame.Handle);
        host.TickFrame();
        using var bar = host.Screens.RegisterSlotButton(ScreenSlot.CreateCharacterBar, "mode", "Mode", () => { });
        nint original = bar.Control!.NativeHandle;
        using var mode = host.Screens.RegisterLeagueCardMode(new("mode", "Mode"));
        int unmounted = 0;
        bar.Unmounted += () => unmounted++;
        host.Screens.PreGameScreenChanged += change =>
        {
            if (change.Current == PreGameScreen.LeagueOverlay)
            {
                Assert.Null(bar.Control);
                Assert.Equal(1, unmounted);
            }
        };

        var card = bridge.RegisterSimulatedStockControl("card");
        var stack = bridge.RegisterSimulatedStockControl("stack", card.Handle);
        bridge.SimulateLeagueOverlayFilled(0x8100, [new LeagueCardInfo(0, "Standard", card.Handle, stack.Handle, 0, 580f, 628f, 0f)]);
        Assert.False(bar.IsAttached);
        Assert.Contains(original, bridge.DestroyedNativeUiHandles);
        nint injected = Assert.Single(bridge.GetNativeUiChildren(stack.Handle));
        bridge.SimulateLeagueOverlayFilled(0x8100, []);
        Assert.DoesNotContain(injected, bridge.DestroyedNativeUiHandles);
        Assert.False(bridge.SimulateNativeUiCheckBoxChanged(injected, true));
        Assert.Equal(1, unmounted);
        bridge.SimulatedPreGameScreen = PreGameScreen.CreateCharacter;
        host.TickFrame();
        Assert.NotEqual(original, bar.Control!.NativeHandle);
        Assert.Single(bridge.GetNativeUiChildren(frame.Handle));

        // Leaving character creation frees the frame itself. No second native destroy on the stale child.
        nint rebuilt = bar.Control.NativeHandle;
        bridge.SimulatedPreGameScreen = PreGameScreen.SelectCharacter;
        host.TickFrame();
        Assert.False(bar.IsAttached);
        Assert.DoesNotContain(rebuilt, bridge.DestroyedNativeUiHandles);
        Assert.Equal(2, unmounted);
    }

    private static CameraState Viewport1080p =>
        CameraState.Invalid with { IsValid = true, ViewportWidth = 1920, ViewportHeight = 1080 };

    [Fact]
    public void HudIconBar_MultiModFlowWrapsShiftsForInventoryAndPushesToastsLeft()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true, SimulatedRectFollowsLayout = true };
        using var host = new ClientHostRuntime(bridge);
        bridge.SimulatedCameraState = Viewport1080p;
        var hud = bridge.RegisterSimulatedStockControl("hud", rect: new UiRect(0f, 0f, 2844f, 1600f));
        bridge.SimulatedInGameUiHandle = hud.Handle;
        bridge.SimulatedMinimapVisible = true;
        bridge.SimulatedPositionMapping = (child, dx, dy) =>
            ((hud.Rect.Width - child.Width) / 2f + dx, (hud.Rect.Height - child.Height) / 2f + dy);
        host.TickFrame();

        int clicks = 0;
        var buttons = new ISlotAttachment[6];
        for (int i = 0; i < 5; i++)
        {
            int idx = i;
            buttons[i] = host.Screens.RegisterSlotIconButton(
                ScreenSlot.HudIconBar,
                $"loottools.btn{idx}",
                "Art/Textures/Test/Icon.dds",
                () => clicks++,
                options: new SlotAttachmentOptions(Order: (idx + 1) * 10),
                tooltip: () => TooltipContent.FromLines($"Tool {idx}", []));
        }

        buttons[5] = host.Screens.RegisterSlotIconButton(
            ScreenSlot.HudIconBar,
            "idols.board",
            "Art/Textures/Test/Idols.dds",
            () => clicks += 10,
            options: new SlotAttachmentOptions(Order: 100),
            tooltip: () => TooltipContent.FromLines("Idols", []));

        using var toast = host.Screens.RegisterSlotButton(
            ScreenSlot.HudTopRight,
            "toast",
            "Toast",
            () => { },
            new SlotAttachmentOptions(Width: 320f, Height: 56f));
        host.TickFrame();

        try
        {
            // 5 items on row 1, 6th wraps to row 2 aligned to the same right edge.
            Assert.Equal(buttons[0].Control!.Rect.Y, buttons[4].Control!.Rect.Y);
            Assert.True(buttons[5].Control!.Rect.Y > buttons[0].Control!.Rect.Y + buttons[0].Control!.Rect.Height);
            Assert.Equal(
                buttons[4].Control!.Rect.X + buttons[4].Control!.Rect.Width,
                buttons[5].Control!.Rect.X + buttons[5].Control!.Rect.Width,
                1);

            Assert.True(host.Screens.TryGetSlotBounds(ScreenSlot.HudIconBar, out UiRect barBounds));
            Assert.True(toast.Control!.Rect.X + toast.Control!.Rect.Width < barBounds.X);

            // Clicking an icon button invokes its callback.
            buttons[5].Control!.Require<IButton>("btn").Click();
            Assert.Equal(10, clicks);

            // Hiding an item removes it with zero gap.
            float oldRow1Left = buttons[0].Control!.Rect.X;
            buttons[2].Visible = false;
            host.TickFrame();
            Assert.False(buttons[2].Control!.Visible);
            Assert.Equal(buttons[0].Control!.Rect.Y, buttons[5].Control!.Rect.Y);
            Assert.Equal(oldRow1Left, buttons[0].Control!.Rect.X, 1);
            buttons[2].Visible = true;
            host.TickFrame();

            // Opening Inventory shifts the icon bar left of Inventory + shifted minimap and wraps to 2 columns.
            var inv = bridge.RegisterSimulatedStockControl("inventory", rect: new UiRect(1858f, 0f, 986f, 1344f));
            bridge.SetSimulatedPanelHandle(GamePanel.Inventory, inv.Handle);
            bridge.SimulatedActivePanels = GamePanel.Inventory;
            host.TickFrame();

            Assert.True(host.Screens.TryGetSlotBounds(ScreenSlot.HudIconBar, out UiRect invBarBounds));
            Assert.True(invBarBounds.X + invBarBounds.Width <= inv.Rect.X - 420f);
            Assert.Equal(buttons[0].Control!.Rect.Y, buttons[1].Control!.Rect.Y);
            Assert.True(buttons[2].Control!.Rect.Y > buttons[0].Control!.Rect.Y);
            Assert.True(toast.Control!.Rect.X + toast.Control!.Rect.Width < invBarBounds.X);

            // SuppressHudIconBar hides the bar and lets HudTopRight reclaim space.
            using (host.Screens.SuppressHudIconBar("idols_board"))
            {
                Assert.False(host.Screens.TryGetSlotBounds(ScreenSlot.HudIconBar, out _));
                Assert.All(buttons, b => Assert.False(b.Control!.Visible));
            }

            Assert.True(host.Screens.TryGetSlotBounds(ScreenSlot.HudIconBar, out _));
            Assert.True(buttons[0].Control!.Visible);

            // Opening Stash hides HudIconBar cleanly.
            var stash = bridge.RegisterSimulatedStockControl("stash", rect: new UiRect(0f, 0f, 970f, 1344f));
            bridge.SetSimulatedPanelHandle(GamePanel.Stash, stash.Handle);
            bridge.SimulatedActivePanels = GamePanel.Stash | GamePanel.Inventory;
            host.TickFrame();
            Assert.False(host.Screens.TryGetSlotBounds(ScreenSlot.HudIconBar, out _));
            Assert.All(buttons, b => Assert.False(b.Control!.Visible));
        }
        finally
        {
            foreach (ISlotAttachment b in buttons)
            {
                b.Dispose();
            }
        }

        // Disposing the last HudIconBar item clears bounds cleanly.
        Assert.False(host.Screens.TryGetSlotBounds(ScreenSlot.HudIconBar, out _));
    }

    [Fact]
    public void StashExteriorRail_StacksMultiModButtonsShiftsForDrawerAndSurvivesInGameUiRebuild()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true, SimulatedRectFollowsLayout = true };
        using var host = new ClientHostRuntime(bridge);
        bridge.SimulatedCameraState = Viewport1080p;
        var hud = bridge.RegisterSimulatedStockControl("hud", rect: new UiRect(0f, 0f, 2844f, 1600f));
        var stash = bridge.RegisterSimulatedStockControl("stash", hud.Handle, rect: new UiRect(0f, 0f, 970f, 1344f));
        bridge.SimulatedInGameUiHandle = hud.Handle;
        bridge.SetSimulatedPanelHandle(GamePanel.Stash, stash.Handle);
        bridge.SimulatedActivePanels = GamePanel.Stash;
        bridge.SimulatedPositionMapping = (child, dx, dy) =>
            ((hud.Rect.Width - child.Width) / 2f + dx, (hud.Rect.Height - child.Height) / 2f + dy);
        host.TickFrame();

        using var deposit = host.Screens.RegisterSlotIconButton(
            ScreenSlot.StashExteriorRail, "stashqol.deposit", "Art/Textures/Test/Deposit.dds", () => { },
            options: new SlotAttachmentOptions(Order: 10));
        using var contextual = host.Screens.RegisterSlotIconButton(
            ScreenSlot.StashExteriorRail, "stashqol.maps", "Art/Textures/Test/Maps.dds", () => { },
            options: new SlotAttachmentOptions(Order: 20));
        using var secondMod = host.Screens.RegisterSlotIconButton(
            ScreenSlot.StashExteriorRail, "othermod.action", "Art/Textures/Test/Other.dds", () => { },
            options: new SlotAttachmentOptions(Order: 30));
        host.TickFrame();

        Assert.True(deposit.IsAttached);
        Assert.True(contextual.IsAttached);
        Assert.True(secondMod.IsAttached);
        Assert.True(deposit.Control!.Rect.X > stash.Rect.X + stash.Rect.Width);
        Assert.True(contextual.Control!.Rect.Y > deposit.Control!.Rect.Y + deposit.Control!.Rect.Height);
        Assert.True(secondMod.Control!.Rect.Y > contextual.Control!.Rect.Y + contextual.Control!.Rect.Height);

        // Backdrop must be mounted before the buttons in HUD child order.
        List<nint> hudChildren = [.. bridge.GetNativeUiChildren(hud.Handle)];
        nint backdropHandle = hudChildren.Single(h =>
            bridge.GetSimulatedNativeUiControlByHandle(h)?.Key.Contains("rail_backdrop_stashexteriorrail", StringComparison.OrdinalIgnoreCase) == true);
        Assert.True(hudChildren.IndexOf(backdropHandle) < hudChildren.IndexOf(deposit.Control!.NativeHandle));

        // Hiding middle contextual button collapses the gap cleanly.
        float normalThirdY = secondMod.Control!.Rect.Y;
        contextual.Visible = false;
        host.TickFrame();
        Assert.False(contextual.Control!.Visible);
        Assert.True(secondMod.Control!.Rect.Y < normalThirdY);

        // Expanding the stash tab drawer shifts the rail past the drawer and reports expanded bounds.
        float normalRailX = deposit.Control!.Rect.X;
        var drawer = bridge.RegisterSimulatedStockControl("stash_tab_list", stash.Handle, rect: new UiRect(960f, 120f, 180f, 900f));
        host.TickFrame();
        Assert.True(deposit.Control!.Rect.X > drawer.Rect.X + drawer.Rect.Width);
        Assert.True(host.Screens.TryGetPanelExteriorBounds(GamePanel.Stash, out UiRect extBounds));
        Assert.Equal(drawer.Rect.X + drawer.Rect.Width, extBounds.X + extBounds.Width, 1);

        // Collapsing the drawer returns the rail.
        drawer.Visible = false;
        host.TickFrame();
        Assert.Equal(normalRailX, deposit.Control!.Rect.X, 1);

        // InGameUI rebuild must forget the stale backdrop & buttons without calling native destroy on freed handles.
        nint oldButtonHandle = deposit.Control!.NativeHandle;
        var hud2 = bridge.RegisterSimulatedStockControl("hud2", rect: new UiRect(0f, 0f, 2844f, 1600f));
        var stash2 = bridge.RegisterSimulatedStockControl("stash2", hud2.Handle, rect: new UiRect(0f, 0f, 970f, 1344f));
        bridge.SimulatedInGameUiHandle = hud2.Handle;
        bridge.SetSimulatedPanelHandle(GamePanel.Stash, stash2.Handle);
        host.TickFrame();
        Assert.DoesNotContain(backdropHandle, bridge.DestroyedNativeUiHandles);
        Assert.DoesNotContain(oldButtonHandle, bridge.DestroyedNativeUiHandles);
        Assert.True(deposit.IsAttached);
        Assert.NotEqual(oldButtonHandle, deposit.Control!.NativeHandle);
    }

    [Fact]
    public void ExteriorPanelRailsAndAtlasTreeHeader_AnchorAndYieldCleanly()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true, SimulatedRectFollowsLayout = true };
        using var host = new ClientHostRuntime(bridge);
        bridge.SimulatedCameraState = Viewport1080p;
        var hud = bridge.RegisterSimulatedStockControl("hud", rect: new UiRect(0f, 0f, 2844f, 1600f));
        var inv = bridge.RegisterSimulatedStockControl("inventory", hud.Handle, rect: new UiRect(1858f, 0f, 986f, 1344f));
        var leftSide = bridge.RegisterSimulatedStockControl("world_map", hud.Handle, rect: new UiRect(0f, 0f, 920f, 1344f));
        var atlas = bridge.RegisterSimulatedStockControl("atlas_tree", hud.Handle, rect: new UiRect(0f, 0f, 1380f, 70f));
        bridge.SimulatedInGameUiHandle = hud.Handle;
        bridge.SetSimulatedPanelHandle(GamePanel.Inventory, inv.Handle);
        bridge.SetSimulatedPanelHandle(GamePanel.LeftSide, leftSide.Handle);
        bridge.SetSimulatedPanelHandle(GamePanel.AtlasPassiveTree, atlas.Handle);
        bridge.SimulatedPositionMapping = (child, dx, dy) =>
            ((hud.Rect.Width - child.Width) / 2f + dx, (hud.Rect.Height - child.Height) / 2f + dy);
        host.TickFrame();

        using var invRail = host.Screens.RegisterSlotIconButton(
            ScreenSlot.InventoryExteriorRail, "mod.inv", "Art/Textures/Test/Inv.dds", () => { });
        using var mtxRail = host.Screens.RegisterSlotIconButton(
            ScreenSlot.CosmeticsExteriorRail, "mod.mtx", "Art/Textures/Test/Mtx.dds", () => { });
        using var leftRail = host.Screens.RegisterSlotIconButton(
            ScreenSlot.LeftPanelExteriorRail, "mod.world", "Art/Textures/Test/World.dds", () => { });
        using var atlasBtn = host.Screens.RegisterSlotButton(
            ScreenSlot.AtlasTreeHeader, "mod.atlas", "Atlas Helper", () => { });

        // Inventory open without Cosmetics: InventoryExteriorRail mounts left of Inventory, CosmeticsExteriorRail stays unmounted.
        bridge.SimulatedActivePanels = GamePanel.Inventory;
        host.TickFrame();
        Assert.True(invRail.IsAttached);
        Assert.True(invRail.Control!.Rect.X + invRail.Control!.Rect.Width < inv.Rect.X);
        Assert.False(mtxRail.IsAttached);

        // Switching to Cosmetics tab swaps InventoryExteriorRail -> CosmeticsExteriorRail.
        bridge.SimulatedActivePanels = GamePanel.Inventory | GamePanel.Cosmetics;
        host.TickFrame();
        Assert.False(invRail.IsAttached);
        Assert.True(mtxRail.IsAttached);
        Assert.True(mtxRail.Control!.Rect.X + mtxRail.Control!.Rect.Width < inv.Rect.X);

        // LeftSide panel without a dedicated left-panel slot (e.g. World Map) mounts LeftPanelExteriorRail.
        bridge.SimulatedActivePanels = GamePanel.LeftSide;
        host.TickFrame();
        Assert.True(leftRail.IsAttached);
        Assert.True(leftRail.Control!.Rect.X > leftSide.Rect.X + leftSide.Rect.Width);

        // When Stash shares the exact LeftSide handle, LeftPanelExteriorRail yields to StashExteriorRail.
        bridge.SetSimulatedPanelHandle(GamePanel.Stash, leftSide.Handle);
        bridge.SimulatedActivePanels = GamePanel.LeftSide | GamePanel.Stash;
        host.TickFrame();
        Assert.False(leftRail.IsAttached);

        // AtlasPassiveTree mounts AtlasTreeHeader directly inside the atlas panel.
        bridge.SimulatedActivePanels = GamePanel.AtlasPassiveTree;
        host.TickFrame();
        Assert.True(atlasBtn.IsAttached);
        Assert.Equal(atlas.Handle, bridge.GetNativeUiParent(atlasBtn.Control!.NativeHandle));
    }

    [Fact]
    public void CustomTooltipOverlay_MountsIntoLiveInGameUiAndRemountsSafelyOnRebuild()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true, SimulatedRectFollowsLayout = true };
        using var host = new ClientHostRuntime(bridge);
        var hud1 = bridge.RegisterSimulatedStockControl("hud1", rect: new UiRect(0f, 0f, 2844f, 1600f));
        bridge.SimulatedInGameUiHandle = hud1.Handle;
        host.TickFrame();

        host.Tooltips.ShowTooltip(TooltipContent.FromLines("Tip 1", [new TooltipLine("Body")]), 100f, 100f);
        Assert.True(host.Tooltips.IsCustomTooltipVisible);
        nint tip1 = Assert.Single(bridge.GetNativeUiChildren(hud1.Handle));

        // Rebuild InGameUI: next tooltip mounts into the new live InGameUI without calling native destroy on the freed handle.
        var hud2 = bridge.RegisterSimulatedStockControl("hud2", rect: new UiRect(0f, 0f, 2844f, 1600f));
        bridge.SimulatedInGameUiHandle = hud2.Handle;
        host.TickFrame();

        host.Tooltips.ShowTooltip(TooltipContent.FromLines("Tip 2", [new TooltipLine("Body 2")]), 120f, 120f);
        Assert.DoesNotContain(tip1, bridge.DestroyedNativeUiHandles);
        nint tip2 = Assert.Single(bridge.GetNativeUiChildren(hud2.Handle));
        Assert.NotEqual(tip1, tip2);
    }

    [Fact]
    public void ExteriorRail_ThrowingMountedAndUnmountedHandlers_AreIsolatedFromSiblingMods()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true, SimulatedRectFollowsLayout = true };
        using var host = new ClientHostRuntime(bridge);
        var hud = bridge.RegisterSimulatedStockControl("hud", rect: new UiRect(0f, 0f, 2844f, 1600f));
        var stash = bridge.RegisterSimulatedStockControl("stash", rect: new UiRect(0f, 0f, 986f, 1600f));
        bridge.SimulatedInGameUiHandle = hud.Handle;
        bridge.SetSimulatedPanelHandle(GamePanel.Hud, hud.Handle);
        bridge.SetSimulatedPanelHandle(GamePanel.Stash, stash.Handle);
        bridge.SimulatedActivePanels = GamePanel.None;
        host.TickFrame();

        using var bad = host.Screens.RegisterSlotIconButton(
            ScreenSlot.StashExteriorRail, "modA.bad", "Art/Textures/Test/A.dds", () => { },
            options: new SlotAttachmentOptions(Order: 10));
        using var good = host.Screens.RegisterSlotIconButton(
            ScreenSlot.StashExteriorRail, "modB.good", "Art/Textures/Test/B.dds", () => { },
            options: new SlotAttachmentOptions(Order: 20));

        int goodMounted = 0;
        int goodUnmounted = 0;
        bad.Mounted += _ => throw new InvalidOperationException("boom mount");
        bad.Unmounted += () => throw new ObjectDisposedException("boom unmount");
        good.Mounted += _ => goodMounted++;
        good.Unmounted += () => goodUnmounted++;

        // Opening Stash mounts both even though modA's Mounted callback throws.
        bridge.SimulatedActivePanels = GamePanel.Stash;
        host.TickFrame();
        Assert.True(bad.IsAttached);
        Assert.True(good.IsAttached);
        Assert.Equal(1, goodMounted);
        Assert.True(host.Screens.TryGetSlotBounds(ScreenSlot.StashExteriorRail, out UiRect bounds));
        Assert.True(bounds.Width > 0f);

        // Closing Stash unmounts both cleanly even though modA's Unmounted callback throws.
        bridge.SimulatedActivePanels = GamePanel.None;
        host.TickFrame();
        Assert.False(bad.IsAttached);
        Assert.False(good.IsAttached);
        Assert.Equal(1, goodUnmounted);

        // Reopening Stash mounts both cleanly again.
        bridge.SimulatedActivePanels = GamePanel.Stash;
        host.TickFrame();
        Assert.True(good.IsAttached);
        Assert.Equal(2, goodMounted);
    }
}
