using System.Reflection;
using LocalExile.Client.Host;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Host.Services;
using LocalExile.Client.Sdk.Engine;
using Xunit;

namespace LocalExile.Client.Tests;

public sealed class ToastOnScreenTests
{
    [Fact]
    public void Hud_slot_offset_keeps_the_rect_its_distance_from_the_right_edge_of_a_wider_hud()
    {
        // Measured in 3.29.3d at 16:9: the toast overlay sits at (1242, 580) at offset (0, 0), so the live HUD is 2844 wide.
        var centred = new UiRect(1242f, 580f, 360f, 440f);
        var rect = new UiRect(1764f, 16f, 360f, 440f);

        (float x, float y) = SlotFlowLayoutEngine.HudOffset(rect, centred);

        Assert.Equal(806f, x);
        Assert.Equal(-564f, y);
        Assert.Equal(16f, centred.Y + y);
        Assert.Equal(SlotFlowLayoutEngine.HudLayoutWidth - rect.X - rect.Width, 2844f - (centred.X + x) - rect.Width);
    }

    [Fact]
    public void Toast_labels_have_a_size_and_a_font_and_cards_stack_from_the_overlay_top()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var host = new ClientHostRuntime(bridge);

        host.Toasts.Show("First", "one");
        host.Toasts.Show("Second", "two");

        IUiControl overlay = host.Toasts.OverlayControl!;
        var titleNode = (UiControlNode)overlay.Require<ILabel>("toast_0.title");
        Assert.Equal("false", titleNode.GetProperty("auto_size"));
        Assert.Equal("Fonts.NormalSC", titleNode.GetProperty("font"));
        Assert.False(string.IsNullOrWhiteSpace(titleNode.GetProperty("foreground_colour")));

        var bodyNode = (UiControlNode)overlay.Require<ILabel>("toast_0.body");
        Assert.Equal("false", bodyNode.GetProperty("auto_size"));
        Assert.Equal("Fonts.Normal", bodyNode.GetProperty("font"));
        Assert.False(string.IsNullOrWhiteSpace(bodyNode.GetProperty("foreground_colour")));

        Assert.NotNull(overlay.Require<IButton>("toast_0.dismiss_btn"));

        // Offsets from the centre of the overlay, which is 464 high for the default 5 cards: card 0 at its top,
        // card 1 one 94 px stride below.
        Assert.Equal("360, 464", ((UiControlNode)overlay).GetProperty("size"));
        Assert.Equal("0, -188", ((UiControlNode)overlay.Find("toast_0")!).GetProperty("location"));
        Assert.Equal("0, -94", ((UiControlNode)overlay.Find("toast_1")!).GetProperty("location"));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(8)]
    public void Every_visible_toast_card_fits_inside_the_hud_overlay(int maxVisible)
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var host = new ClientHostRuntime(bridge);
        EnterInGame(bridge, host);

        host.Toasts.MaxVisibleToasts = maxVisible;
        for (int i = 0; i < maxVisible; i++)
        {
            host.Toasts.Show($"Toast {i}", "body");
        }

        host.TickFrame();

        ISlotAttachment slot = Assert.Single(host.Screens.GetSlotAttachments(ScreenSlot.HudTopRight));
        Assert.Same(slot.Control, host.Toasts.OverlayControl);
        float overlayHeight = slot.ComputedRect.Height;
        var last = (UiControlNode)host.Toasts.OverlayControl!.Find($"toast_{maxVisible - 1}")!;
        Assert.True(last.Visible);
        float centreOffsetY = ParsePair(last.GetProperty("location")!).Y;
        float cardHeight = ParsePair(last.GetProperty("size")!).Y;
        float bottom = centreOffsetY + (overlayHeight / 2f) + (cardHeight / 2f);
        Assert.True(bottom <= overlayHeight, $"card {maxVisible - 1} ends at {bottom}, overlay is {overlayHeight} high");
    }

    [Fact]
    public void Changing_MaxVisibleToasts_after_showing_requeues_the_excess_and_remounts_on_tick()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var host = new ClientHostRuntime(bridge);
        EnterInGame(bridge, host);
        for (int i = 0; i < 6; i++)
        {
            host.Toasts.Show($"T{i}", "body");
        }

        host.TickFrame();
        IUiControl oldOverlay = host.Toasts.OverlayControl!;

        host.Toasts.MaxVisibleToasts = 2;

        // Requeued at once, in front of the toast that was already waiting; the native remount waits for the tick.
        Assert.Equal(["T0", "T1"], host.Toasts.ActiveToasts.Select(t => t.Title));
        Assert.Equal(4, host.Toasts.QueuedCount);
        Assert.Same(oldOverlay, host.Toasts.OverlayControl);

        host.TickFrame();
        AssertMountedFor(2);
        Assert.False(((IUiWindow)oldOverlay).IsOpen);

        host.Toasts.MaxVisibleToasts = 8;
        host.TickFrame();
        Assert.Equal(["T0", "T1", "T2", "T3", "T4", "T5"], host.Toasts.ActiveToasts.Select(t => t.Title));
        Assert.Equal(0, host.Toasts.QueuedCount);
        AssertMountedFor(8);

        void AssertMountedFor(int cards)
        {
            ISlotAttachment slot = Assert.Single(host.Screens.GetSlotAttachments(ScreenSlot.HudTopRight));
            Assert.Same(slot.Control, host.Toasts.OverlayControl);
            Assert.Equal(ToastService.OverlayHeight(cards), slot.ComputedRect.Height);
            int shown = host.Toasts.ActiveToasts.Count;
            var last = (UiControlNode)slot.Control!.Find($"toast_{shown - 1}")!;
            Assert.True(last.Visible);
            float bottom = ParsePair(last.GetProperty("location")!).Y + (slot.ComputedRect.Height / 2f) + (ParsePair(last.GetProperty("size")!).Y / 2f);
            Assert.True(bottom <= slot.ComputedRect.Height, $"card {shown - 1} ends at {bottom}");
        }
    }

    [Fact]
    public void Raw_attachments_and_panel_slots_keep_their_xy_while_the_hud_slot_gets_the_offset()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var host = new ClientHostRuntime(bridge);
        var (_, inv) = EnterInGame(bridge, host);

        using var rawUi = host.FileOverlayService.RegisterVirtualTextFile(
            "Metadata/UI/Mods/Test/RawBadge.ui",
            "begin Frame\n  id = \"badge\"\n  size = 120, 40\nend\n");
        using ISlotAttachment raw = host.Screens.AttachToControl(inv.Handle, "Metadata/UI/Mods/Test/RawBadge.ui", "raw_badge", 15f, 25f);
        using ISlotAttachment panel = host.Screens.RegisterSlotButton(
            ScreenSlot.InventoryToolbar, "deposit_all", "Deposit All", () => { }, new SlotAttachmentOptions(Width: 110f, Height: 34f));
        using ISlotAttachment hud = host.Screens.RegisterSlotButton(
            ScreenSlot.HudTopRight, "hud_btn", "Hud", () => { }, new SlotAttachmentOptions(Width: 100f, Height: 30f));
        host.TickFrame();

        // The simulated window reports width 0, so "15, 25" alone can't tell the paths apart: also check it was never measured.
        var rawNode = (UiControlNode)raw.Control!;
        Assert.Equal("15, 25", rawNode.GetProperty("location"));
        Assert.Equal(0, bridge.GetSimulatedNativeUiControlByHandle(rawNode.NativeControlHandle)!.LayoutUpdateCount);
        Assert.Equal(
            $"{panel.ComputedRect.X:0.###}, {panel.ComputedRect.Y:0.###}",
            ((UiControlNode)panel.Control!).GetProperty("location"));

        // The simulated control reports (0, 0, 100, 30) at offset (0, 0), i.e. a 100-wide live HUD.
        var hudNode = (UiControlNode)hud.Control!;
        (float x, float y) = SlotFlowLayoutEngine.HudOffset(hud.ComputedRect, new UiRect(0f, 0f, 100f, 30f));
        Assert.Equal($"{x:0.###}, {y:0.###}", hudNode.GetProperty("location"));
        Assert.True(bridge.GetSimulatedNativeUiControlByHandle(hudNode.NativeControlHandle)!.LayoutUpdateCount > 0);
    }

    [Fact]
    public void The_toast_overlay_root_has_no_id_so_a_second_copy_in_the_same_parent_loads()
    {
        using var bridge = new SimulatedNativeBridge();
        using var host = new ClientHostRuntime(bridge);

        // The game rejects a root id that a sibling already has, then destroys every child of the parent.
        string ui = host.FileOverlayService.ReadAllText(ToastService.OverlayVirtualPath)!;
        string rootBlock = ui[ui.IndexOf("begin Frame", StringComparison.Ordinal)..ui.IndexOf("  begin Frame", StringComparison.Ordinal)];
        Assert.DoesNotContain("id =", rootBlock, StringComparison.Ordinal);
        Assert.Contains("id = toast_0;", ui, StringComparison.Ordinal);
        Assert.Contains("id = dismiss_btn;", ui, StringComparison.Ordinal);
    }

    [Fact]
    public void Leaving_the_game_with_a_toast_shown_never_touches_the_slot_controls_freed_with_the_old_InGameUI() =>
        AssertLeavingTheGameNeverTouchesTheOldSlot((bridge, host) =>
        {
            // Mods toast on the screen change and the host tears the overlay down on disconnect, both before the
            // next ScreensService poll would notice the InGameUI is gone.
            host.Screens.PreGameScreenChanged += _ => host.Toasts.Show("Screen", "changed");
            LeaveTheGame(bridge);
            host.Toasts.Show("Leaving", "area");
            host.NotifyDisconnected("left");
            host.TickFrame();
        });

    [Fact]
    public void A_disconnect_after_leaving_the_game_never_touches_the_slot_controls_freed_with_the_old_InGameUI() =>
        AssertLeavingTheGameNeverTouchesTheOldSlot((bridge, host) =>
        {
            LeaveTheGame(bridge);
            host.NotifyDisconnected("left");
            host.TickFrame();
        });

    [Fact]
    public void A_pending_remount_after_leaving_the_game_never_touches_the_slot_controls_freed_with_the_old_InGameUI() =>
        AssertLeavingTheGameNeverTouchesTheOldSlot(
            (bridge, host) =>
            {
                LeaveTheGame(bridge);
                host.TickFrame();
            },
            inGame: host => host.Toasts.MaxVisibleToasts = 3);

    [Fact]
    public void Slots_are_detached_before_PreGameScreenChanged_handlers_run_after_leaving_the_game()
    {
        IUiControl? controlSeenByHandler = null;
        bool handlerRan = false;
        AssertLeavingTheGameNeverTouchesTheOldSlot((bridge, host) =>
        {
            host.Screens.PreGameScreenChanged += _ =>
            {
                handlerRan = true;
                controlSeenByHandler = Assert.Single(host.Screens.GetSlotAttachments(ScreenSlot.HudTopRight)).Control;
            };
            LeaveTheGame(bridge);
            host.TickFrame();
        });

        Assert.True(handlerRan);
        Assert.Null(controlSeenByHandler);
    }

    [Fact]
    public void The_fallback_overlay_is_loaded_into_the_active_ui_root()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var host = new ClientHostRuntime(bridge);
        SetActiveUiRoot(bridge, 0x7E00); // differs from the root a plain Load picks

        host.Toasts.Show("Login", "body");

        var overlay = (UiControlNode)host.Toasts.OverlayControl!;
        Assert.NotEqual(nint.Zero, overlay.NativeControlHandle);
        Assert.Equal((nint)0x7E00, bridge.GetNativeUiParent(overlay.NativeControlHandle));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_fallback_overlay_freed_under_an_unchanged_root_pointer_is_dropped_without_touching_it(bool stockControlAtItsAddress)
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var host = new ClientHostRuntime(bridge);
        host.Toasts.Show("Login", "body");
        var oldOverlay = (UiControlNode)host.Toasts.OverlayControl!;
        var oldControls = NativeControls(oldOverlay).Select(h => bridge.GetSimulatedNativeUiControlByHandle(h)!).ToArray();
        var before = oldControls.Select(c => (c.SetVisibleCallCount, c.SetTextCallCount, c.Destroyed)).ToArray();

        // A new screen root allocated at the old root's address: the pointer matches but our window is gone, and a
        // stock child of the new root may sit at the window's old address.
        foreach (var control in stockControlAtItsAddress ? oldControls.Skip(1) : oldControls)
        {
            control.Destroyed = true;
        }

        var expected = oldControls.Select(c => (c.SetVisibleCallCount, c.SetTextCallCount, c.Destroyed)).ToArray();

        host.Toasts.Clear();

        Assert.Equal(expected, oldControls.Select(c => (c.SetVisibleCallCount, c.SetTextCallCount, c.Destroyed)).ToArray());
        Assert.Equal(before.Select(b => (b.SetVisibleCallCount, b.SetTextCallCount)), oldControls.Select(c => (c.SetVisibleCallCount, c.SetTextCallCount)));
        Assert.False(((IUiWindow)oldOverlay).IsOpen);
        Assert.Null(host.Toasts.OverlayControl);
    }

    [Fact]
    public void A_screen_change_drops_the_fallback_overlay_without_touching_it_and_mounts_a_new_one()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var host = new ClientHostRuntime(bridge);
        host.Toasts.Show("Login", "body");
        var oldOverlay = (UiControlNode)host.Toasts.OverlayControl!;
        Assert.DoesNotContain(host.Screens.GetSlotAttachments(ScreenSlot.HudTopRight), a => a.Control is not null);
        var oldControls = NativeControls(oldOverlay).Select(h => bridge.GetSimulatedNativeUiControlByHandle(h)!).ToArray();
        Assert.NotEmpty(oldControls);
        var before = oldControls.Select(c => (c.SetVisibleCallCount, c.SetTextCallCount, c.Destroyed)).ToArray();

        SetActiveUiRoot(bridge, 0x7F00);
        host.Toasts.Clear();

        Assert.Equal(before, oldControls.Select(c => (c.SetVisibleCallCount, c.SetTextCallCount, c.Destroyed)).ToArray());
        Assert.False(((IUiWindow)oldOverlay).IsOpen);
        Assert.Null(host.Toasts.OverlayControl);

        host.Toasts.Show("Character select", "body");
        var newOverlay = (UiControlNode)host.Toasts.OverlayControl!;
        Assert.NotSame(oldOverlay, newOverlay);
        Assert.True(((IUiWindow)newOverlay).IsOpen);
        Assert.Equal((nint)0x7F00, bridge.GetNativeUiParent(newOverlay.NativeControlHandle));
    }

    [Fact]
    public void A_slot_remount_onto_the_same_InGameUI_mounts_a_working_overlay_again()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var host = new ClientHostRuntime(bridge);
        var (hud, _) = EnterInGame(bridge, host);
        host.Toasts.Show("In game", "body");
        host.TickFrame();
        var oldOverlay = (UiControlNode)host.Toasts.OverlayControl!;

        // The InGameUI pointer reads zero for a frame and then the same pointer again: the slot set is remounted.
        bridge.SimulatedInGameUiHandle = nint.Zero;
        host.TickFrame();
        bridge.SimulatedInGameUiHandle = hud.Handle;
        host.TickFrame();
        host.Toasts.Show("Again", "body");

        var overlay = (UiControlNode)host.Toasts.OverlayControl!;
        Assert.NotSame(oldOverlay, overlay);
        Assert.Equal(hud.Handle, bridge.GetNativeUiParent(overlay.NativeControlHandle));
        Assert.True(overlay.Visible);
    }

    [Fact]
    public void Entering_the_game_destroys_the_fallback_overlay()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var host = new ClientHostRuntime(bridge);
        host.Toasts.Show("Login", "body");
        var fallback = bridge.GetSimulatedNativeUiControlByHandle(((UiControlNode)host.Toasts.OverlayControl!).NativeControlHandle)!;

        EnterInGame(bridge, host);
        host.Toasts.Show("In game", "body");

        Assert.Same(Assert.Single(host.Screens.GetSlotAttachments(ScreenSlot.HudTopRight)).Control, host.Toasts.OverlayControl);
        // A copy only hidden in the in-game root keeps the slot overlay from being drawn.
        Assert.True(fallback.Destroyed);
    }

    [Fact]
    public void Dismiss_button_and_empty_teardown_release_hud_slot_completely()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var host = new ClientHostRuntime(bridge);
        EnterInGame(bridge, host);

        Assert.Null(host.Toasts.OverlayControl);
        Assert.Empty(host.Screens.GetSlotAttachments(ScreenSlot.HudTopRight));

        host.Toasts.Show("Click dismiss", "body", ToastSeverity.Info, TimeSpan.FromSeconds(30));
        host.TickFrame();

        IUiControl overlay = host.Toasts.OverlayControl!;
        IButton dismissBtn = overlay.Require<IButton>("toast_0.dismiss_btn");
        bridge.SimulateNativeUiClick(dismissBtn.NativeHandle);

        Assert.Empty(host.Toasts.ActiveToasts);
        Assert.Null(host.Toasts.OverlayControl);
        Assert.Empty(host.Screens.GetSlotAttachments(ScreenSlot.HudTopRight));
    }

    private static void SetActiveUiRoot(SimulatedNativeBridge bridge, nint root)
    {
        // Use SimulatedNativeBridge.SimulatedActiveUiRoot directly once available; fall back cleanly on standalone branches.
        if (typeof(SimulatedNativeBridge).GetProperty("SimulatedActiveUiRoot") is { CanWrite: true } prop)
        {
            prop.SetValue(bridge, root);
            return;
        }

        FieldInfo controlsField = typeof(SimulatedNativeBridge).GetField("_nativeUiControls", BindingFlags.Instance | BindingFlags.NonPublic)!;
        FieldInfo rootField = typeof(SimulatedNativeBridge).GetField("_simulatedUiRootHandle", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var controls = (Dictionary<nint, SimulatedNativeBridge.SimulatedNativeUiControl>)controlsField.GetValue(bridge)!;
        if (root != nint.Zero && !controls.ContainsKey(root))
        {
            controls[root] = new SimulatedNativeBridge.SimulatedNativeUiControl
            {
                Handle = root,
                ParentHandle = nint.Zero,
                Key = "__root__",
                Visible = true,
            };
        }

        rootField.SetValue(bridge, root);
    }

    private static IEnumerable<nint> NativeControls(UiControlNode node)
    {
        if (node.NativeControlHandle != nint.Zero)
        {
            yield return node.NativeControlHandle;
        }

        foreach (UiControlNode child in node.MutableChildren)
        {
            foreach (nint handle in NativeControls(child))
            {
                yield return handle;
            }
        }
    }

    private static (SimulatedNativeBridge.SimulatedNativeUiControl Hud, SimulatedNativeBridge.SimulatedNativeUiControl Inventory) EnterInGame(SimulatedNativeBridge bridge, ClientHostRuntime host)
    {
        var hud = bridge.RegisterSimulatedStockControl("InGameUI_1");
        var inv = bridge.RegisterSimulatedStockControl("InventoryPanel_1", parentHandle: hud.Handle);
        bridge.SimulatedPreGameScreen = PreGameScreen.InGame;
        bridge.SimulatedInGameUiHandle = hud.Handle;
        bridge.SimulatedActivePanels = GamePanel.Hud | GamePanel.Inventory;
        bridge.SetSimulatedPanelHandle(GamePanel.Hud, hud.Handle);
        bridge.SetSimulatedPanelHandle(GamePanel.Inventory, inv.Handle);
        host.TickFrame();
        return (hud, inv);
    }

    private static void AssertLeavingTheGameNeverTouchesTheOldSlot(Action<SimulatedNativeBridge, ClientHostRuntime> leave, Action<ClientHostRuntime>? inGame = null)
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var host = new ClientHostRuntime(bridge);
        EnterInGame(bridge, host);
        host.Toasts.Show("In game", "body");
        host.TickFrame();
        inGame?.Invoke(host);
        IUiControl oldOverlay = host.Toasts.OverlayControl!;
        Assert.Same(Assert.Single(host.Screens.GetSlotAttachments(ScreenSlot.HudTopRight)).Control, oldOverlay);
        var oldControls = NativeControls((UiControlNode)oldOverlay).Select(h => bridge.GetSimulatedNativeUiControlByHandle(h)!).ToArray();
        Assert.NotEmpty(oldControls);
        var before = oldControls.Select(Fingerprint).ToArray();

        leave(bridge, host);

        Assert.Equal(before, oldControls.Select(Fingerprint).ToArray());
        Assert.False(((IUiWindow)oldOverlay).IsOpen);
        Assert.NotSame(oldOverlay, host.Toasts.OverlayControl);

        static (int, int, int, bool) Fingerprint(SimulatedNativeBridge.SimulatedNativeUiControl c) =>
            (c.SetVisibleCallCount, c.SetTextCallCount, c.LayoutUpdateCount, c.Destroyed);
    }

    private static void LeaveTheGame(SimulatedNativeBridge bridge)
    {
        bridge.SimulatedInGameUiHandle = nint.Zero;
        bridge.SimulatedPreGameScreen = PreGameScreen.SelectCharacter;
        bridge.SimulatedActivePanels = GamePanel.None;
    }

    private static (float X, float Y) ParsePair(string value)
    {
        string[] parts = value.Split(',');
        return (float.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture), float.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture));
    }
}
