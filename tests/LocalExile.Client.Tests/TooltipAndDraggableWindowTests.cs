using LocalExile.Client.Host;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Host.Services;
using LocalExile.Client.Sdk.Engine;
using Xunit;

namespace LocalExile.Client.Tests;

[Collection("NativeEntryPointSerial")]
public sealed class TooltipAndDraggableWindowTests
{
    private static CameraState CreateCamera1600p(float width = 2844f, float height = 1600f) =>
        new(
            IsValid: true,
            Position: default,
            Target: default,
            Zoom: 1f,
            ZoomOverride: -1f,
            ZoomTarget: 1f,
            Fov: 0.9f,
            ViewportWidth: width,
            ViewportHeight: height,
            ViewProjectionMatrix: CameraState.Invalid.ViewProjectionMatrix);

    [Fact]
    public void CustomTooltip_AlwaysPromotesToTopmostZOrderAboveNewerWindows()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true, SimulatedRectFollowsLayout = true };
        using var host = new ClientHostRuntime(bridge);

        var hud = bridge.RegisterSimulatedStockControl("hud", rect: new UiRect(0f, 0f, 2844f, 1600f));
        bridge.SimulatedInGameUiHandle = hud.Handle;
        host.TickFrame();

        // Mount tooltip first.
        host.Tooltips.ShowTooltip(TooltipContent.FromLines("First Tip", [new TooltipLine("Body")]), 200f, 200f);
        nint tipHandle = host.Tooltips.OverlayWindow!.NativeHandle;
        Assert.NotEqual(nint.Zero, tipHandle);
        Assert.Equal(tipHandle, bridge.GetNativeUiChildren(hud.Handle)[^1]);

        // Now open a mod window AFTER the tooltip overlay was mounted.
        using IDisposable winFile = host.FileOverlayService.RegisterVirtualTextFile(
            "Metadata/UI/Mods/WoE/Talents.ui",
            """
            // Talents window
            <DEFINITIONS>
            begin Frame
              id = woe_talents;
              size = 640, 480;
            end
            """);
        IUiControl hudCtrl = host.Ui.WrapControl(hud.Handle)!;
        using IUiWindow talents = host.Ui.CreateWindowInto(hudCtrl, "Metadata/UI/Mods/WoE/Talents.ui", "woe_talents");
        Assert.Equal(talents.NativeHandle, bridge.GetNativeUiChildren(hud.Handle)[^1]);

        // On next frame while tooltip is still visible, TooltipService promotes overlay back to topmost!
        host.TickFrame();
        Assert.Equal(tipHandle, bridge.GetNativeUiChildren(hud.Handle)[^1]);

        // Hide tooltip, bring window to front, then show tooltip again -> tooltip must be topmost immediately.
        host.Tooltips.HideTooltip();
        Assert.True(talents.BringToFront());
        Assert.Equal(talents.NativeHandle, bridge.GetNativeUiChildren(hud.Handle)[^1]);

        host.Tooltips.ShowTooltip(TooltipContent.FromLines("Second Tip", [new TooltipLine("Line")]), 300f, 300f);
        Assert.Equal(tipHandle, bridge.GetNativeUiChildren(hud.Handle)[^1]);
    }

    [Fact]
    public void CustomTooltip_FollowsMouseCursorEveryFrameAndFlipsNearViewportEdges()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true, SimulatedRectFollowsLayout = true };
        bridge.SimulatedCameraState = CreateCamera1600p(1920f, 1080f);
        bridge.SimulatedPositionMapping = (rect, x, y) => (x + (((1600f * (1920f / 1080f)) - rect.Width) / 2f), y + ((1600f - rect.Height) / 2f));
        using var host = new ClientHostRuntime(bridge);

        // Move cursor to (300, 270) in 1080p pixels -> (444.44, 400.0) VU.
        bridge.SimulateMouseEvent(MouseButton.None, InputEventKind.Move, 300, 270);
        host.Tooltips.ShowCursorTooltip(TooltipContent.FromLines("Cursor Tip", [new TooltipLine("Tracks cursor")]));

        float expectedUiX1 = 300f * (1600f / 1080f);
        float expectedUiY1 = 270f * (1600f / 1080f);
        Assert.InRange(host.Tooltips.CustomTooltipPosition.X, expectedUiX1 + 17.5f, expectedUiX1 + 18.5f);
        Assert.InRange(host.Tooltips.CustomTooltipPosition.Y, expectedUiY1 + 17.5f, expectedUiY1 + 18.5f);

        // Move cursor to (600, 540) in 1080p pixels -> (888.89, 800.0) VU, then tick frame.
        bridge.SimulateMouseEvent(MouseButton.None, InputEventKind.Move, 600, 540);
        host.TickFrame();

        float expectedUiX2 = 600f * (1600f / 1080f);
        float expectedUiY2 = 540f * (1600f / 1080f);
        Assert.InRange(host.Tooltips.CustomTooltipPosition.X, expectedUiX2 + 17.5f, expectedUiX2 + 18.5f);
        Assert.InRange(host.Tooltips.CustomTooltipPosition.Y, expectedUiY2 + 17.5f, expectedUiY2 + 18.5f);

        // Move cursor near bottom-right edge (1860, 1050) -> flips LEFT and ABOVE cursor.
        bridge.SimulateMouseEvent(MouseButton.None, InputEventKind.Move, 1860, 1050);
        host.TickFrame();

        float edgeCursorX = 1860f * (1600f / 1080f);
        float edgeCursorY = 1050f * (1600f / 1080f);
        UiRect overlayRect = host.Tooltips.OverlayWindow!.Rect;
        Assert.True(host.Tooltips.CustomTooltipPosition.X + overlayRect.Width <= edgeCursorX, "Tooltip should flip left of cursor near right edge.");
        Assert.True(host.Tooltips.CustomTooltipPosition.Y + overlayRect.Height <= edgeCursorY, "Tooltip should flip above cursor near bottom edge.");
    }

    [Fact]
    public void AttachTooltip_FollowsCursorAutomaticallyWhenLiveCursorIsAvailable()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        bridge.SimulatedCameraState = CreateCamera1600p(2844f, 1600f);
        using var host = new ClientHostRuntime(bridge);

        using IDisposable file = host.FileOverlayService.RegisterVirtualTextFile(
            "Metadata/UI/Mods/Test/Panel.ui",
            """
            // Test panel
            <DEFINITIONS>
            begin Frame
              id = test_panel;
              size = 400, 200;
            end
            """);
        using IUiWindow win = host.Ui.Load("Metadata/UI/Mods/Test/Panel.ui", "test_panel");
        IButton btn = host.Ui.CreateButton(win, "Hover Me", "hover_btn");
        btn.SetPosition(100f, 100f);
        btn.SetSize(120f, 40f);

        using IDisposable sub = host.Tooltips.AttachTooltip(btn, () => TooltipContent.FromLines("Skill", [new TooltipLine("Desc")]));

        bridge.SimulateMouseEvent(MouseButton.None, InputEventKind.Move, 150, 120);
        host.Tooltips.NotifyControlHovered(btn);
        Assert.Equal((168f, 138f), host.Tooltips.CustomTooltipPosition);

        bridge.SimulateMouseEvent(MouseButton.None, InputEventKind.Move, 190, 130);
        host.TickFrame();
        Assert.Equal((208f, 148f), host.Tooltips.CustomTooltipPosition);
    }

    [Fact]
    public void SimpleTooltipMode_RendersBorderlessTranslucentBlackBarWithCenteredSingleLine()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var host = new ClientHostRuntime(bridge);

        string simpleUi = TooltipService.BuildSimpleTooltipOverlayUi();
        Assert.Contains("background_colour = argb( 236, 0, 0, 0 );", simpleUi, StringComparison.Ordinal);
        Assert.DoesNotContain("pixel_border_colour", simpleUi, StringComparison.Ordinal);
        Assert.Contains("text_align = MiddleCenter;", simpleUi, StringComparison.Ordinal);
        Assert.Contains("mouse_enabled = false;", simpleUi, StringComparison.Ordinal);

        TooltipContent tip = TooltipContent.Simple("11 Passive Skill Points available");
        host.Tooltips.ShowTooltip(tip, 400f, 1450f);

        Assert.True(host.Tooltips.IsCustomTooltipVisible);
        Assert.NotNull(host.Tooltips.SimpleOverlayWindow);
        Assert.Same(host.Tooltips.SimpleOverlayWindow, host.Tooltips.OverlayWindow);
        Assert.Equal("11 Passive Skill Points available", host.Tooltips.SimpleOverlayWindow!.Require<ILabel>("simple_text").Text);
        Assert.Equal(40f, host.Tooltips.SimpleOverlayWindow.Rect.Height);
        Assert.True(host.Tooltips.SimpleOverlayWindow.Rect.Width >= 120f);

        // Switching back to Rich hides Simple and shows Rich.
        host.Tooltips.ShowTooltip(TooltipContent.FromLines("Rich Header", [new TooltipLine("Details")]), 400f, 500f);
        Assert.False(host.Tooltips.SimpleOverlayWindow.Visible);
        Assert.True(host.Tooltips.OverlayWindow!.Visible);
        Assert.Equal("nativemods_custom_tooltip", host.Tooltips.OverlayWindow.Id);
    }

    [Fact]
    public void DraggableWindow_DragsByTitleBarClampsToViewportConsumesMouseDownAndSkipsCloseButton()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true, SimulatedRectFollowsLayout = true };
        bridge.SimulatedCameraState = CreateCamera1600p(2844f, 1600f);
        bridge.SimulatedPositionMapping = (rect, x, y) => (x + ((2844f - rect.Width) / 2f), y + ((1600f - rect.Height) / 2f));
        using var host = new ClientHostRuntime(bridge);

        var hud = bridge.RegisterSimulatedStockControl("hud", rect: new UiRect(0f, 0f, 2844f, 1600f));
        bridge.SimulatedInGameUiHandle = hud.Handle;
        host.TickFrame();

        using IDisposable file = host.FileOverlayService.RegisterVirtualTextFile(
            "Metadata/UI/Mods/WoE/DungeonFinder.ui",
            """
            // Dungeon Finder
            <DEFINITIONS>
            begin Frame
              id = woe_dungeon_finder;
              size = 600, 420;
            end
            """);

        IUiControl hudCtrl = host.Ui.WrapControl(hud.Handle)!;
        using IUiWindow win = host.Ui.CreateWindowInto(hudCtrl, "Metadata/UI/Mods/WoE/DungeonFinder.ui", "woe_dungeon_finder");
        win.SetSize(600f, 420f);
        Assert.True(win.MoveTo(400f, 300f));

        // Add a Close [X] button inside the top 44 VU title bar.
        IButton closeBtn = host.Ui.CreateButton(win, "X", "close_btn");
        closeBtn.SetSize(32f, 32f);
        Assert.True(closeBtn.MoveTo(400f + 560f, 300f + 6f));

        win.SetDraggable(true);
        Assert.True(win.IsDraggable);
        Assert.False(win.IsDragging);

        // Clicking on Close [X] inside the top 44 VU must NOT start a drag or consume the click.
        bool closeConsumed = bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Down, 972, 320);
        Assert.False(closeConsumed);
        Assert.False(win.IsDragging);
        bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Up, 972, 320);

        // Clicking on window body (below top 44 VU) must NOT start a drag.
        bool bodyConsumed = bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Down, 500, 420);
        Assert.False(bodyConsumed);
        Assert.False(win.IsDragging);
        bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Up, 500, 420);

        // Left-button press in top 44 VU title bar begins drag and consumes MouseDown so the game doesn't walk.
        bool dragDownConsumed = bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Down, 500, 320);
        Assert.True(dragDownConsumed);
        Assert.True(win.IsDragging);

        // Drag by (+250, +150) VU -> window moves from (400, 300) to (650, 450).
        bridge.SimulateMouseEvent(MouseButton.None, InputEventKind.Move, 750, 470);
        host.TickFrame();
        Assert.Equal((650f, 450f), (win.Rect.X, win.Rect.Y));

        // Drag way past bottom-right viewport edge -> clamps cleanly inside (2844 - 600, 1600 - 420).
        bridge.SimulateMouseEvent(MouseButton.None, InputEventKind.Move, 4000, 3000);
        host.TickFrame();
        Assert.Equal((2244f, 1180f), (win.Rect.X, win.Rect.Y));

        // Release left button -> matching suppressed Up ends drag immediately.
        bool dragUpConsumed = bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Up, 4000, 3000);
        Assert.True(dragUpConsumed);
        Assert.False(win.IsDragging);

        // Moving mouse after release does NOT move the window.
        bridge.SimulateMouseEvent(MouseButton.None, InputEventKind.Move, 200, 200);
        host.TickFrame();
        Assert.Equal((2244f, 1180f), (win.Rect.X, win.Rect.Y));
    }

    [Fact]
    public void DraggableWindow_ExplicitDragHandleAndBringToFrontRespectZOrder()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true, SimulatedRectFollowsLayout = true };
        bridge.SimulatedCameraState = CreateCamera1600p(2844f, 1600f);
        using var host = new ClientHostRuntime(bridge);

        var hud = bridge.RegisterSimulatedStockControl("hud", rect: new UiRect(0f, 0f, 2844f, 1600f));
        bridge.SimulatedInGameUiHandle = hud.Handle;
        host.TickFrame();

        using IDisposable f1 = host.FileOverlayService.RegisterVirtualTextFile(
            "Metadata/UI/Mods/WoE/WinA.ui",
            "// WinA\n<DEFINITIONS>\nbegin Frame\n  id = win_a;\n  size = 400, 300;\nend\n");
        using IDisposable f2 = host.FileOverlayService.RegisterVirtualTextFile(
            "Metadata/UI/Mods/WoE/WinB.ui",
            "// WinB\n<DEFINITIONS>\nbegin Frame\n  id = win_b;\n  size = 400, 300;\nend\n");

        IUiControl hudCtrl = host.Ui.WrapControl(hud.Handle)!;
        using IUiWindow winA = host.Ui.CreateWindowInto(hudCtrl, "Metadata/UI/Mods/WoE/WinA.ui", "win_a");
        using IUiWindow winB = host.Ui.CreateWindowInto(hudCtrl, "Metadata/UI/Mods/WoE/WinB.ui", "win_b");
        winA.SetSize(400f, 300f);
        winB.SetSize(400f, 300f);
        winA.SetPosition(100f, 100f);
        winB.SetPosition(150f, 100f);
        winA.UpdateLayout();
        winB.UpdateLayout();

        IUiControl handleA = host.Ui.CreateFrame(winA, "custom_handle_a");
        handleA.SetSize(200f, 60f);
        handleA.SetPosition(100f, 100f);
        handleA.UpdateLayout();

        winA.SetDraggable(true, handleA);
        winB.SetDraggable(true);

        // winB is currently on top of winA.
        Assert.Equal(winB.NativeHandle, bridge.GetNativeUiChildren(hud.Handle)[^1]);

        // Clicking on winA's non-overlapped handle region starts dragging winA and promotes winA to front!
        Assert.True(bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Down, 120, 120));
        Assert.True(winA.IsDragging);
        Assert.False(winB.IsDragging);
        Assert.Equal(winA.NativeHandle, bridge.GetNativeUiChildren(hud.Handle)[^1]);

        bridge.SimulateMouseEvent(MouseButton.Left, InputEventKind.Up, 120, 120);
        Assert.False(winA.IsDragging);

        // Explicit BringToFront promotes winB back on top.
        Assert.True(winB.BringToFront());
        Assert.Equal(winB.NativeHandle, bridge.GetNativeUiChildren(hud.Handle)[^1]);
    }
}
