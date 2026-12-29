using LocalExile.Client.Host.Native;
using LocalExile.Client.Host.Services;
using LocalExile.Client.Sdk.Engine;
using Xunit;

namespace LocalExile.Client.Tests;

public sealed class UiServiceErgonomicsTests
{
    private const string SamplePanelMarkup = """
        begin Frame
            id = my_panel
            width = 300
            height = 200
            begin Label
                id = title
                text = "Hello"
            end
        end
        """;

    [Fact]
    public void TryCreateWindowInto_ReturnsNullWhenFileMissingOrNativeCreationFails()
    {
        var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        var files = new FileOverlayService(bridge);
        var controls = new UiControlRegistry();
        var ui = new UiService(files, controls, bridge);

        IUiControl root = ui.GetRootControl()!;
        Assert.NotNull(root);

        // Missing file -> null (does not throw)
        Assert.Null(ui.TryCreateWindowInto(root, "Metadata/UI/Mods/DoesNotExist.ui"));

        // Native creation failure (CreateNativeUiWindowInto returns 0) -> null, never broken stub
        files.RegisterVirtualTextFile("Metadata/UI/Mods/FailPanel.ui", SamplePanelMarkup);
        bridge.EnableSimulatedNativeUi = false;
        IUiWindow? failed = ui.TryCreateWindowInto(root, "Metadata/UI/Mods/FailPanel.ui", "fail_win");
        Assert.Null(failed);
        Assert.Null(ui.GetWindow("fail_win"));

        // Succeeding native creation returns a valid window with non-zero NativeHandle
        bridge.EnableSimulatedNativeUi = true;
        IUiWindow? ok = ui.TryCreateWindowInto(root, "Metadata/UI/Mods/FailPanel.ui", "ok_win");
        Assert.NotNull(ok);
        Assert.NotEqual(nint.Zero, ok.NativeHandle);
        Assert.True(ok.IsValid);
        ok.Close();
    }

    [Fact]
    public void CreateFreshPanel_SaltsPathAndRootIdAndUnregistersOnClose()
    {
        var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        var files = new FileOverlayService(bridge);
        var controls = new UiControlRegistry();
        var ui = new UiService(files, controls, bridge);

        IUiControl root = ui.GetRootControl()!;

        IUiWindow? p1 = ui.CreateFreshPanel(root, SamplePanelMarkup, "Metadata/UI/Mods/Test/Card");
        IUiWindow? p2 = ui.CreateFreshPanel(root, SamplePanelMarkup, "Metadata/UI/Mods/Test/Card");

        Assert.NotNull(p1);
        Assert.NotNull(p2);
        Assert.NotEqual(p1.SourcePath, p2.SourcePath);
        Assert.NotEqual(p1.Id, p2.Id);
        Assert.StartsWith("my_panel_", p1.Id, StringComparison.Ordinal);
        Assert.StartsWith("my_panel_", p2.Id, StringComparison.Ordinal);
        Assert.True(files.Exists(p1.SourcePath));
        Assert.True(files.Exists(p2.SourcePath));

        string p1Path = p1.SourcePath;
        p1.Close();
        Assert.False(files.Exists(p1Path));
        Assert.True(files.Exists(p2.SourcePath));

        p2.Close();
        Assert.False(files.Exists(p2.SourcePath));
    }

    [Fact]
    public void VirtualScreenWidth_AndSetPanelTopLeftPosition_ReflectViewportAspect()
    {
        var bridge = new SimulatedNativeBridge();
        var files = new FileOverlayService(bridge);
        var controls = new UiControlRegistry();
        var camera = new CameraService(bridge);
        var ui = new UiService(files, controls, bridge);
        ui.AttachPhase4Services(tooltips: null, input: null, camera: camera);

        // 16:9 (1920x1080) -> 1600 * (1920/1080) = 2844.444...
        bridge.SimulatedCameraState = CameraState.Invalid with
        {
            IsValid = true,
            ViewportWidth = 1920f,
            ViewportHeight = 1080f,
        };
        Assert.InRange(ui.VirtualScreenWidth, 2844.4f, 2844.5f);

        // Ultrawide 21:9 (3440x1440) -> 1600 * (3440/1440) = 3822.222...
        bridge.SimulatedCameraState = CameraState.Invalid with
        {
            IsValid = true,
            ViewportWidth = 3440f,
            ViewportHeight = 1440f,
        };
        Assert.InRange(ui.VirtualScreenWidth, 3822.2f, 3822.3f);

        // Top-left positioning helper works on managed-only and native panels
        var managedUi = new UiService(files, controls, bridge: null);
        files.RegisterVirtualTextFile("Metadata/UI/Mods/PosTest.ui", SamplePanelMarkup);
        IUiWindow win = managedUi.Load("Metadata/UI/Mods/PosTest.ui");
        Assert.True(managedUi.SetPanelTopLeftPosition(win, 120f, 80f));
        Assert.Equal(120f, win.Rect.X);
        Assert.Equal(80f, win.Rect.Y);
        win.Close();
    }

    [Fact]
    public void NativeHandleInvalidationGuard_MarksStaleControlsInvalidAndNoOpsSafely()
    {
        var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        var files = new FileOverlayService(bridge);
        var controls = new UiControlRegistry();
        var ui = new UiService(files, controls, bridge);

        IUiControl root = ui.GetRootControl()!;
        IUiWindow? win = ui.CreateFreshPanel(root, SamplePanelMarkup, "Metadata/UI/Mods/Test/Guard");
        Assert.NotNull(win);
        IUiControl? title = win.Find("title");
        Assert.NotNull(title);
        Assert.True(win.IsValid);
        Assert.True(title.IsValid);

        // Simulate InGameUI/HUD rebuild invalidating native handles recursively
        ((UiControlNode)win).InvalidateNativeHandlesRecursive();

        Assert.False(win.IsValid);
        Assert.False(title.IsValid);
        Assert.Equal(nint.Zero, win.NativeHandle);
        Assert.Equal(nint.Zero, title.NativeHandle);

        // Stale mutators and getters safely no-op without throwing or dereferencing native handles
        title.Visible = false;
        title.Text = "stale";
        title.IsEnabled = false;
        title.SetPosition(10f, 20f);
        title.SetSize(50f, 50f);
        Assert.False(title.Visible);
        Assert.Equal(string.Empty, title.Text);
        Assert.Equal(default, title.Rect);
        Assert.False(ui.SetPanelTopLeftPosition(title, 10f, 20f));

        // Closing after invalidation completes cleanly
        win.Close();
    }
}
