using LocalExile.Client.Host.Native;
using LocalExile.Client.Host.Services;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Sdk.Extend;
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

        const string guardPanelMarkup = """
            begin Frame
                id = my_panel
                width = 300
                height = 200
                begin Label
                    id = title
                    text = "Hello"
                end
                begin TextBox
                    id = search_box
                end
                begin CheckBox
                    id = opt_toggle
                end
            end
            """;

        IUiControl root = ui.GetRootControl()!;
        IUiWindow? win = ui.CreateFreshPanel(root, guardPanelMarkup, "Metadata/UI/Mods/Test/Guard");
        Assert.NotNull(win);
        IUiControl? title = win.Find("title");
        ITextBox? textBox = win.Find("search_box") as ITextBox;
        ICheckBox? checkBox = win.Find("opt_toggle") as ICheckBox;
        Assert.NotNull(title);
        Assert.NotNull(textBox);
        Assert.NotNull(checkBox);
        Assert.True(win.IsValid);
        Assert.True(title.IsValid);
        Assert.True(textBox.IsValid);
        Assert.True(checkBox.IsValid);

        textBox.Text = "initial";
        textBox.Placeholder = "initial_hint";
        checkBox.IsChecked = true;
        Assert.True(checkBox.IsChecked);

        int textChangedCount = 0;
        int submittedCount = 0;
        int checkedChangedCount = 0;
        textBox.TextChanged += _ => textChangedCount++;
        textBox.Submitted += _ => submittedCount++;
        checkBox.CheckedChanged += _ => checkedChangedCount++;

        // Simulate InGameUI/HUD rebuild invalidating native handles recursively
        ((UiControlNode)win).InvalidateNativeHandlesRecursive();

        Assert.False(win.IsValid);
        Assert.False(title.IsValid);
        Assert.False(textBox.IsValid);
        Assert.False(checkBox.IsValid);
        Assert.Equal(nint.Zero, win.NativeHandle);
        Assert.Equal(nint.Zero, title.NativeHandle);
        Assert.Equal(nint.Zero, textBox.NativeHandle);
        Assert.Equal(nint.Zero, checkBox.NativeHandle);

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
        Assert.False(((UiControlNode)title).IsEffectivelyVisible());

        // Stale TextBox/CheckBox mutators and getters no-op without mutating state or firing events
        textBox.Text = "stale";
        textBox.Placeholder = "stale_hint";
        textBox.Submit();
        Assert.Equal(string.Empty, textBox.Text);
        Assert.Equal("initial_hint", textBox.Placeholder);
        Assert.Equal("initial_hint", textBox.GetProperty("empty_text"));
        Assert.Equal(0, textChangedCount);
        Assert.Equal(0, submittedCount);

        Assert.False(checkBox.IsChecked);
        checkBox.IsChecked = false;
        checkBox.IsChecked = true;
        Assert.False(checkBox.IsChecked);
        Assert.Equal("true", checkBox.GetProperty("checked"));
        Assert.Equal(0, checkedChangedCount);

        // Style and property mutators also no-op and return false without mutating Properties
        Assert.False(title.SetFont("Fontin-SmallCaps", 18f));
        Assert.False(title.SetFontSize(18f));
        Assert.False(title.SetBackgroundColorRgba(0x112233FFu));
        Assert.False(title.SetBorderColorRgba(0x112233FFu));
        Assert.False(title.SetForegroundColorRgba(0x112233FFu));
        Assert.False(title.SetOutlineColorRgba(0x112233FFu));
        Assert.False(title.SetGlowColorRgba(0x112233FFu));
        Assert.False(title.SetBackgroundTexture("Art/Textures/test.dds"));
        Assert.False(title.SetBorderSprites(["Art/Textures/border.dds"]));
        Assert.False(title.SetAutoSize(true, true));
        Assert.False(title.SetTextAlign(UiTextAlign.MiddleCentre));
        Assert.False(title.SetButtonImage(UiButtonImageState.Normal, "Art/Textures/btn.dds"));
        title.SetProperty("custom_key", "should_not_set");
        Assert.Null(title.GetProperty("custom_key"));
        Assert.Null(title.GetProperty("font"));
        Assert.Null(title.GetProperty("background_colour"));
        Assert.Null(title.GetProperty("background"));
        Assert.Null(title.GetProperty("text_align"));

        // Closing after invalidation completes cleanly
        win.Close();
    }

    private sealed class CallbackCustomControl(
        string typeName,
        Action<IUiControl>? onInit = null,
        Action? onDestroy = null) : ICustomUiControl
    {
        public string ControlTypeName => typeName;
        public void OnInitialize(IUiControl hostControl) => onInit?.Invoke(hostControl);
        public void OnPropertyChanged(string propertyName, string value) { }
        public void OnFrame(float deltaSeconds) { }
        public void OnDestroy() => onDestroy?.Invoke();
    }

    [Fact]
    public void ClosedWindow_IsInvalid_AndSetPanelTopLeftPosition_RejectsNonFinite()
    {
        var files = new FileOverlayService(new SimulatedNativeBridge());
        var controls = new UiControlRegistry();
        var ui = new UiService(files, controls, bridge: null);

        files.RegisterVirtualTextFile("Metadata/UI/Mods/CloseValid.ui", SamplePanelMarkup);
        IUiWindow win = ui.Load("Metadata/UI/Mods/CloseValid.ui");
        IUiControl? title = win.Find("title");
        Assert.NotNull(title);
        Assert.True(win.IsValid);
        Assert.True(title.IsValid);

        // Non-finite coordinates rejected and Rect preserved
        Assert.True(ui.SetPanelTopLeftPosition(win, 40f, 60f));
        Assert.False(ui.SetPanelTopLeftPosition(win, float.NaN, 60f));
        Assert.False(ui.SetPanelTopLeftPosition(win, 40f, float.PositiveInfinity));
        Assert.Equal(40f, win.Rect.X);
        Assert.Equal(60f, win.Rect.Y);

        win.Close();
        Assert.False(win.IsValid);
        Assert.False(title.IsValid);
    }

    [Fact]
    public void CreateFreshPanel_CleansUpVirtualFileOnThrowAndSelfClose_AndReplaceDoesNotDeadlock()
    {
        var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        var files = new FileOverlayService(bridge);
        var controls = new UiControlRegistry();
        var ui = new UiService(files, controls, bridge);
        IUiControl root = ui.GetRootControl()!;

        // 1. Throwing TryCreateWindowInto (via SyncInGameUi) cleans up salted virtual file
        ui.SyncInGameUi = () => throw new InvalidOperationException("sync fail");
        try
        {
            Assert.Throws<InvalidOperationException>(
                () => ui.CreateFreshPanel(root, SamplePanelMarkup, "Metadata/UI/Mods/Test/ThrowPanel"));
        }
        finally
        {
            ui.SyncInGameUi = null;
        }

        Assert.False(files.Exists("Metadata/UI/Mods/Test/ThrowPanel_1.ui"));

        // 2. Self-closing OnInitialize cleans up salted virtual file
        controls.RegisterFactory(
            "SelfCloseCtrl",
            () => new CallbackCustomControl("SelfCloseCtrl", host =>
            {
                IUiControl? cur = host;
                while (cur is not null && cur is not IUiWindow)
                {
                    cur = cur.Parent;
                }

                (cur as IUiWindow)?.Close();
            }));
        const string selfCloseMarkup = """
            begin Frame
                id = close_panel
                begin SelfCloseCtrl
                    id = inner
                end
            end
            """;
        IUiWindow? closedWin = ui.CreateFreshPanel(root, selfCloseMarkup, "Metadata/UI/Mods/Test/SelfClosePanel");
        Assert.NotNull(closedWin);
        Assert.False(closedWin.IsOpen);
        Assert.False(files.Exists(closedWin.SourcePath));

        // 3. Replacing a window whose OnDestroy queries UiService from another thread does not deadlock
        bool workerCompleted = false;
        controls.RegisterFactory(
            "ReplaceCtrl",
            () => new CallbackCustomControl("ReplaceCtrl", onDestroy: () =>
            {
                Task t = Task.Run(() => _ = ui.GetWindow("shared_win"));
                workerCompleted = t.Wait(TimeSpan.FromSeconds(5));
            }));
        const string replaceMarkup = """
            begin Frame
                id = rep_panel
                begin ReplaceCtrl
                    id = inner
                end
            end
            """;
        files.RegisterVirtualTextFile("Metadata/UI/Mods/Test/Replace.ui", replaceMarkup);
        IUiWindow? first = ui.TryCreateWindowInto(root, "Metadata/UI/Mods/Test/Replace.ui", "shared_win");
        Assert.NotNull(first);
        IUiWindow? second = ui.TryCreateWindowInto(root, "Metadata/UI/Mods/Test/Replace.ui", "shared_win");
        Assert.NotNull(second);
        Assert.True(workerCompleted);
        second.Close();
    }
}
