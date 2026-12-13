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
}
