using LocalExile.Client.Host;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Host.Services;
using LocalExile.Client.Sdk.Engine;
using Xunit;

namespace LocalExile.Client.Tests;

[Collection("NativeEntryPointSerial")]
public sealed class UiControlMoveToTests
{
    // A control whose SetPosition is taken the way the game takes a root window's: as an offset from where it is
    // centred on a 2844 x 1600 screen, so the offset depends on its size. Like the game, its rect only follows a new
    // position after a layout pass. A layout child ignores SetPosition. An unreadable control's rect is all zeros.
    private sealed class GameLikeControl(float width, float height, bool placedByLayout = false, bool rowLayout = false, bool unreadable = false) : IUiControl
    {
        private (float X, float Y) _position;
        private (float X, float Y) _laidOut;

        public int SetPositionCalls { get; private set; }

        public (float X, float Y) LastPosition => _position;

        public string Id => "c";
        public string ControlType => "Frame";
        public string Path => "c";
        public bool Visible { get; set; } = true;
        public string Text { get; set; } = string.Empty;
        public bool IsEnabled { get; set; } = true;

        public UiRect Rect => unreadable ? default : placedByLayout
            ? new UiRect(40f, 60f, width, height)
            : new UiRect(((2844f - width) / 2f) + _laidOut.X, rowLayout ? 60f : ((1600f - height) / 2f) + _laidOut.Y, width, height);

        public void SetPosition(float x, float y)
        {
            SetPositionCalls++;
            _position = (x, y);
        }

        public void SetSize(float w, float h) => (width, height) = (w, h);

        public void UpdateLayout() => _laidOut = _position;

        public IUiControl? Parent => null;
        public IReadOnlyList<IUiControl> Children => [];
        public IReadOnlyDictionary<string, string> Properties => new Dictionary<string, string>();
        public void AddChild(IUiControl child) => throw new NotSupportedException();
        public bool RemoveChild(IUiControl child) => false;
        public void Destroy()
        {
        }

        public string? GetProperty(string name) => null;
        public void SetProperty(string name, string value) => throw new NotSupportedException();
        public IUiControl? Find(string idPath) => null;
        public T? Find<T>(string idPath) where T : class, IUiControl => null;
        public T Require<T>(string idPath) where T : class, IUiControl => throw new NotSupportedException();
    }

    [Fact]
    public void MoveTo_PutsTheTopLeftCornerWhereAsked_WhateverSetPositionIsRelativeTo()
    {
        IUiControl control = new GameLikeControl(340f, 120f);

        Assert.True(control.MoveTo(568f, 400f));
        Assert.Equal((568f, 400f), (control.Rect.X, control.Rect.Y));

        // A new size moves the centre the position is relative to; MoveTo measures it again.
        control.SetSize(580f, 226f);
        Assert.True(control.MoveTo(568f, 400f));
        Assert.Equal((568f, 400f), (control.Rect.X, control.Rect.Y));

        // Centring on an area is one call.
        UiRect area = new(100f, 100f, 1000f, 500f);
        Assert.True(control.MoveTo(area.X + ((area.Width - control.Rect.Width) / 2f), area.Y + ((area.Height - control.Rect.Height) / 2f)));
        Assert.Equal((310f, 237f), (control.Rect.X, control.Rect.Y));
    }

    [Fact]
    public void MoveTo_ReportsFalse_AndFallsBackToSetPosition_WhenTheRectCannotBeRead()
    {
        var control = new GameLikeControl(340f, 120f, unreadable: true);
        Assert.False(((IUiControl)control).MoveTo(568f, 400f));
        Assert.Equal((568f, 400f), control.LastPosition);

        // An all-zero rect must not read as having landed at (0, 0).
        Assert.False(((IUiControl)control).MoveTo(0f, 0f));
    }

    [Fact]
    public void MoveTo_PlacesAZeroSizedControl_WhoseCornerCanBeRead()
    {
        // An unsized label (or one auto-sized from empty text) still has a real corner.
        var label = new GameLikeControl(0f, 0f);
        Assert.True(((IUiControl)label).MoveTo(568f, 400f));
        Assert.Equal((568f, 400f), (label.Rect.X, label.Rect.Y));
    }

    [Fact]
    public void MoveTo_ReportsFalse_WhenALayoutPlacesTheControl()
    {
        var control = new GameLikeControl(100f, 30f, placedByLayout: true);
        Assert.False(((IUiControl)control).MoveTo(500f, 500f));
        Assert.Equal((40f, 60f), (control.Rect.X, control.Rect.Y));

        // A row layout that only fixes the top edge still counts as not landing.
        var row = new GameLikeControl(100f, 30f, rowLayout: true);
        Assert.False(((IUiControl)row).MoveTo(500f, 500f));
        Assert.Equal((500f, 60f), (row.Rect.X, row.Rect.Y));
    }

    [Fact]
    public void MoveTo_ReportsTrue_ForUnsizedControlsWithoutANativeHandle_ThatLandWhereAsked()
    {
        // Without native UI a control's rect is the managed one SetPosition writes, all zeros while unsized at (0, 0).
        using var bridge = new SimulatedNativeBridge();
        using var host = new ClientHostRuntime(bridge);
        using IDisposable file = host.FileOverlayService.RegisterVirtualTextFile(
            "Metadata/UI/Mods/MoveTo/Plain.ui",
            """
            begin Frame
                id = plain_panel;
            end
            """);
        using IUiWindow win = host.Ui.Load("Metadata/UI/Mods/MoveTo/Plain.ui", "plain_panel");
        IButton btn = host.Ui.CreateButton(win, "Move me", "plain_btn");
        Assert.Equal(nint.Zero, ((UiControlNode)win).NativeControlHandle);

        Assert.True(win.MoveTo(250f, 120f));
        Assert.Equal((250f, 120f), (win.Rect.X, win.Rect.Y));
        Assert.True(btn.MoveTo(20f, 30f));
        Assert.Equal((20f, 30f), (btn.Rect.X, btn.Rect.Y));
    }

    [Fact]
    public void MoveTo_OnAHostControl_DispatchesThroughTheDefaultMethod()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var host = new ClientHostRuntime(bridge);
        using IDisposable file = host.FileOverlayService.RegisterVirtualTextFile(
            "Metadata/UI/Mods/MoveTo/Panel.ui",
            """
            begin Frame
                id = move_panel;
                size = 300, 100;
            end
            """);
        using IUiWindow win = host.Ui.Load("Metadata/UI/Mods/MoveTo/Panel.ui", "move_panel");
        IButton btn = host.Ui.CreateButton(win, "Move me", "move_btn");
        // The simulated bridge gives controls a zero rect until they are sized (the game sizes them from the .ui).
        win.SetSize(300f, 100f);
        btn.SetSize(120f, 30f);

        int layouts = bridge.GetSimulatedNativeUiControlByHandle(((UiControlNode)win).NativeControlHandle)!.LayoutUpdateCount;
        Assert.True(win.MoveTo(250f, 120f));
        Assert.Equal((250f, 120f), (win.Rect.X, win.Rect.Y));
        Assert.Equal(layouts + 2, bridge.GetSimulatedNativeUiControlByHandle(((UiControlNode)win).NativeControlHandle)!.LayoutUpdateCount);
        Assert.True(btn.MoveTo(20f, 30f));
        Assert.Equal((20f, 30f), (btn.Rect.X, btn.Rect.Y));
    }
}
