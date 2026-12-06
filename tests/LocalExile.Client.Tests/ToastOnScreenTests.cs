using LocalExile.Client.Host.Native;
using LocalExile.Client.Host;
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
        foreach (string label in new[] { "toast_0.title", "toast_0.body" })
        {
            var node = (UiControlNode)overlay.Require<ILabel>(label);
            Assert.Equal("false", node.GetProperty("auto_size"));
            Assert.Equal("Fonts.Normal", node.GetProperty("font"));
        }

        // Offsets from the 440-high overlay's centre: card 0 at its top, card 1 one 94 px stride below.
        Assert.Equal("0, -176", ((UiControlNode)overlay.Find("toast_0")!).GetProperty("location"));
        Assert.Equal("0, -82", ((UiControlNode)overlay.Find("toast_1")!).GetProperty("location"));
    }
}
