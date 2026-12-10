using LocalExile.Client.Host;
using LocalExile.Client.Host.Loading;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Engine;
using Xunit;

namespace LocalExile.Client.Tests;

/// <summary>
/// Windows created with CreateWindowInto under the InGameUI are freed by the game with it (character select -> play):
/// the host must close them without native calls and raise HudChanged after that.
/// </summary>
[Collection("NativeEntryPointSerial")]
public sealed class FreedHudWindowTests
{
    private const string WindowUi = "Metadata/UI/Mods/Test/HudWindow.ui";
    private const string WindowSource = "begin Frame\n  id = \"hud_window\"\n  begin Frame\n    id = \"slot\"\n  end\n  begin Button\n    id = \"btn\"\n    text = \"Go\"\n  end\nend\n";

    private static (SimulatedNativeBridge Bridge, ClientHostRuntime Host, nint Hud, IDisposable File) Start()
    {
        var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        var host = new ClientHostRuntime(bridge);
        var hud = bridge.RegisterSimulatedStockControl("InGameUI_1");
        EnterGame(bridge, hud.Handle);
        host.TickFrame();
        IDisposable file = host.FileOverlayService.RegisterVirtualTextFile(WindowUi, WindowSource);
        return (bridge, host, hud.Handle, file);
    }

    private static void EnterGame(SimulatedNativeBridge bridge, nint hud)
    {
        bridge.SimulatedPreGameScreen = PreGameScreen.InGame;
        bridge.SimulatedInGameUiHandle = hud;
        bridge.SimulatedActivePanels = GamePanel.Hud;
        bridge.SetSimulatedPanelHandle(GamePanel.Hud, hud);
    }

    private static void LeaveGame(SimulatedNativeBridge bridge)
    {
        bridge.SimulatedPreGameScreen = PreGameScreen.SelectCharacter;
        bridge.SimulatedInGameUiHandle = nint.Zero;
        bridge.SimulatedActivePanels = GamePanel.None;
        bridge.SetSimulatedPanelHandle(GamePanel.Hud, nint.Zero);
    }

    /// <summary>The simulated control is untouched: still visible, still a child of its parent, not destroyed.</summary>
    private static void AssertUntouched(SimulatedNativeBridge bridge, nint parent, nint handle)
    {
        Assert.NotEqual(nint.Zero, handle);
        Assert.DoesNotContain(handle, bridge.DestroyedNativeUiHandles);
        Assert.Contains(handle, bridge.GetNativeUiChildren(parent));
        Assert.True(bridge.TryGetNativeUiVisible(handle, out bool visible));
        Assert.True(visible);
    }

    [Fact]
    public void WindowsUnderFreedHud_AreClosedWithoutNativeCalls_ThenHudChangedIsRaised()
    {
        (SimulatedNativeBridge bridge, ClientHostRuntime host, nint hud1, IDisposable file) = Start();
        using var _b = bridge;
        using var _h = host;
        using var _f = file;

        var panel = bridge.RegisterSimulatedStockControl("SkillPanel_1", parentHandle: hud1);
        var elsewhere = bridge.RegisterSimulatedStockControl("EscapeMenu");
        IUiControl hudControl = host.Screens.GetPanelControl(GamePanel.Hud)!;
        IUiWindow withId = host.Ui.CreateWindowInto(hudControl, WindowUi, "probe_window");
        IUiWindow withoutId = host.Ui.CreateWindowInto(host.Ui.WrapControl(panel.Handle)!, WindowUi);
        IUiWindow nested = host.Ui.CreateWindowInto(withId.Require<IUiControl>("slot"), WindowUi, "probe_nested");
        IUiWindow outside = host.Ui.CreateWindowInto(host.Ui.WrapControl(elsewhere.Handle)!, WindowUi, "probe_outside");
        nint withIdHandle = withId.NativeHandle, withoutIdHandle = withoutId.NativeHandle, nestedHandle = nested.NativeHandle;
        nint buttonHandle = withId.Require<IButton>("btn").NativeHandle;

        List<string> order = [];
        withId.Closed += () => order.Add($"closed withId open={withId.IsOpen}");
        withoutId.Closed += () => order.Add("closed withoutId");
        nested.Closed += () => order.Add("closed nested");
        outside.Closed += () => order.Add("closed outside");
        host.Screens.HudChanged += e => order.Add($"hud {e.OldHud == hud1} {e.NewHud}");

        LeaveGame(bridge);
        host.TickFrame();

        Assert.False(withId.IsOpen);
        Assert.False(withoutId.IsOpen);
        Assert.False(nested.IsOpen);
        Assert.True(outside.IsOpen);
        Assert.Equal(nint.Zero, withId.NativeHandle);
        Assert.Equal(nint.Zero, nested.NativeHandle);
        Assert.Null(host.Ui.GetWindow("probe_window"));
        Assert.Null(host.Ui.GetWindow("probe_nested"));
        Assert.Same(outside, host.Ui.GetWindow("probe_outside"));
        Assert.Equal(4, order.Count);
        Assert.Contains("closed withId open=False", order);
        Assert.Contains("closed withoutId", order);
        Assert.Contains("closed nested", order);
        Assert.Equal("hud True 0", order[^1]);

        // Nothing reached the freed controls.
        AssertUntouched(bridge, hud1, withIdHandle);
        AssertUntouched(bridge, panel.Handle, withoutIdHandle);
        Assert.DoesNotContain(nestedHandle, bridge.DestroyedNativeUiHandles);
        Assert.DoesNotContain(buttonHandle, bridge.DestroyedNativeUiHandles);

        // The mod disposes its windows (unload) and creates the window again on the new HUD with the same id.
        var hud2 = bridge.RegisterSimulatedStockControl("InGameUI_2");
        EnterGame(bridge, hud2.Handle);
        host.TickFrame();
        Assert.Equal($"hud False {hud2.Handle}", order[^1]);
        withId.Dispose();
        withoutId.Dispose();
        nested.Dispose();
        IUiWindow again = host.Ui.CreateWindowInto(host.Screens.GetPanelControl(GamePanel.Hud)!, WindowUi, "probe_window");
        Assert.True(again.IsOpen);
        again.Closed += () => order.Add("closed again");
        Assert.Contains(again.NativeHandle, bridge.GetNativeUiChildren(hud2.Handle));
        AssertUntouched(bridge, hud1, withIdHandle);
        AssertUntouched(bridge, panel.Handle, withoutIdHandle);
        Assert.Equal(5, order.Count);
        Assert.True(outside.IsOpen);

        // A second change forgets the new window too, once.
        LeaveGame(bridge);
        host.TickFrame();
        Assert.False(again.IsOpen);
        Assert.Equal(["closed again", "hud False 0"], order[5..]);
    }

    [Fact]
    public void WindowsUnderLiveHud_KeepNormalNativeCleanup()
    {
        (SimulatedNativeBridge bridge, ClientHostRuntime host, nint hud, IDisposable file) = Start();
        using var _b = bridge;
        using var _h = host;
        using var _f = file;

        IUiControl hudControl = host.Screens.GetPanelControl(GamePanel.Hud)!;
        IUiWindow first = host.Ui.CreateWindowInto(hudControl, WindowUi, "probe_window");
        nint firstHandle = first.NativeHandle;
        int closed = 0;
        first.Closed += () => closed++;

        // Replacing it on the live HUD still destroys the old native window.
        IUiWindow second = host.Ui.CreateWindowInto(hudControl, WindowUi, "probe_window");
        Assert.Equal(1, closed);
        Assert.Contains(firstHandle, bridge.DestroyedNativeUiHandles);

        // Closing it on the live HUD still destroys it; a later HUD change raises nothing more for it.
        nint secondHandle = second.NativeHandle;
        int secondClosed = 0;
        second.Closed += () => secondClosed++;
        second.Close();
        Assert.Contains(secondHandle, bridge.DestroyedNativeUiHandles);
        LeaveGame(bridge);
        host.TickFrame();
        Assert.Equal(1, closed);
        Assert.Equal(1, secondClosed);
    }

    [Fact]
    public async Task ModHudChangedHandler_IsFaultIsolatedAndRemovedOnUnload()
    {
        (SimulatedNativeBridge bridge, ClientHostRuntime host, nint hud, IDisposable file) = Start();
        using var _b = bridge;
        using var _h = host;
        using var _f = file;

        var mod = new HudChangedMod();
        host.Loader.LoadInProcessMod(new ClientModManifest("hud-changed-mod", "Hud Changed", "1.0.0"), mod);
        int hostSeen = 0;
        host.Screens.HudChanged += _ => hostSeen++;

        LeaveGame(bridge);
        host.TickFrame();
        Assert.Equal([new HudChangedEventArgs(hud, nint.Zero)], mod.Seen);
        Assert.Equal(1, hostSeen);

        ModUnloadResult unload = await host.Loader.UnloadModAsync("hud-changed-mod");
        Assert.True(unload.WasLoaded);
        var hud2 = bridge.RegisterSimulatedStockControl("InGameUI_2");
        EnterGame(bridge, hud2.Handle);
        host.TickFrame();
        Assert.Single(mod.Seen);
        Assert.Equal(2, hostSeen);
    }

    private sealed class HudChangedMod : IClientMod
    {
        public List<HudChangedEventArgs> Seen { get; } = [];

        public void Load(IClientContext context)
        {
            context.Game.Screens.HudChanged += e =>
            {
                Seen.Add(e);
                throw new InvalidOperationException("mod bug");
            };
        }
    }

    [Fact]
    public void ClosedHandlerThatThrows_DoesNotStopTheOtherWindows()
    {
        (SimulatedNativeBridge bridge, ClientHostRuntime host, nint hud, IDisposable file) = Start();
        using var _b = bridge;
        using var _h = host;
        using var _f = file;

        IUiControl hudControl = host.Screens.GetPanelControl(GamePanel.Hud)!;
        IUiWindow a = host.Ui.CreateWindowInto(hudControl, WindowUi, "probe_a");
        IUiWindow b = host.Ui.CreateWindowInto(hudControl, WindowUi, "probe_b");
        nint aHandle = a.NativeHandle, bHandle = b.NativeHandle;
        nint aButton = a.Require<IButton>("btn").NativeHandle, bButton = b.Require<IButton>("btn").NativeHandle;
        int aTexts = bridge.GetSimulatedNativeUiControlByHandle(aButton)!.SetTextCallCount;
        int bTexts = bridge.GetSimulatedNativeUiControlByHandle(bButton)!.SetTextCallCount;
        // Each handler also touches the other window (a setter, then close): the freed controls must stay untouched.
        void Touch(IUiWindow other)
        {
            if (!other.IsOpen) return;
            other.Require<IButton>("btn").Text = "x";
            other.Close();
        }
        a.Closed += () => { Touch(b); throw new InvalidOperationException("mod bug"); };
        b.Closed += () => { Touch(a); throw new InvalidOperationException("mod bug"); };
        int hudChanged = 0;
        host.Screens.HudChanged += _ => hudChanged++;

        LeaveGame(bridge);
        host.TickFrame();

        Assert.False(a.IsOpen);
        Assert.False(b.IsOpen);
        Assert.Equal(1, hudChanged);
        AssertUntouched(bridge, hud, aHandle);
        AssertUntouched(bridge, hud, bHandle);
        Assert.Equal(aTexts, bridge.GetSimulatedNativeUiControlByHandle(aButton)!.SetTextCallCount);
        Assert.Equal(bTexts, bridge.GetSimulatedNativeUiControlByHandle(bButton)!.SetTextCallCount);
    }

    [Fact]
    public void DirectSwapToANewHud_ClosesTheOldHudsWindowsOnly()
    {
        (SimulatedNativeBridge bridge, ClientHostRuntime host, nint hud1, IDisposable file) = Start();
        using var _b = bridge;
        using var _h = host;
        using var _f = file;

        IUiWindow old = host.Ui.CreateWindowInto(host.Screens.GetPanelControl(GamePanel.Hud)!, WindowUi, "probe_window");
        nint oldHandle = old.NativeHandle;
        List<HudChangedEventArgs> changes = [];
        host.Screens.HudChanged += changes.Add;

        // A direct swap (not seen on 3.29.3d, where select -> play goes through zero): the game frees the InGameUI and
        // builds a new one between two frames.
        var hud2 = bridge.RegisterSimulatedStockControl("InGameUI_2");
        EnterGame(bridge, hud2.Handle);
        host.TickFrame();
        IUiWindow current = host.Ui.CreateWindowInto(host.Screens.GetPanelControl(GamePanel.Hud)!, WindowUi, "probe_current");
        host.TickFrame();

        Assert.False(old.IsOpen);
        Assert.True(current.IsOpen);
        AssertUntouched(bridge, hud1, oldHandle);
        Assert.Equal([new HudChangedEventArgs(hud1, hud2.Handle)], changes);
    }

    [Fact]
    public void WindowCallsBeforeTheFramesTick_DoNotReachTheFreedHud_AndEventsWaitForTick()
    {
        (SimulatedNativeBridge bridge, ClientHostRuntime host, nint hud1, IDisposable file) = Start();
        using var _b = bridge;
        using var _h = host;
        using var _f = file;

        IUiControl hudControl = host.Screens.GetPanelControl(GamePanel.Hud)!;
        IUiWindow replaced = host.Ui.CreateWindowInto(hudControl, WindowUi, "probe_window");
        IUiWindow closed = host.Ui.CreateWindowInto(hudControl, WindowUi, "probe_closed");
        IUiWindow reloaded = host.Ui.CreateWindowInto(hudControl, WindowUi, "probe_reloaded");
        nint replacedHandle = replaced.NativeHandle, closedHandle = closed.NativeHandle, reloadedHandle = reloaded.NativeHandle;
        List<string> order = [];
        replaced.Closed += () => order.Add("closed replaced");
        closed.Closed += () => order.Add("closed closed");
        reloaded.Closed += () => order.Add("closed reloaded");
        host.Screens.HudChanged += e => order.Add($"hud {e.NewHud == nint.Zero}");

        // An AreaEntered-style callback runs after the swap but before the frame's Tick.
        var hud2 = bridge.RegisterSimulatedStockControl("InGameUI_2");
        EnterGame(bridge, hud2.Handle);
        IUiWindow again = host.Ui.CreateWindowInto(host.Screens.GetPanelControl(GamePanel.Hud)!, WindowUi, "probe_window");
        closed.Close();
        reloaded.Reload();

        AssertUntouched(bridge, hud1, replacedHandle);
        AssertUntouched(bridge, hud1, closedHandle);
        AssertUntouched(bridge, hud1, reloadedHandle);
        Assert.True(again.IsOpen);
        Assert.Contains(again.NativeHandle, bridge.GetNativeUiChildren(hud2.Handle));
        // The replace and the explicit close raise Closed as before; the forgotten window and HudChanged wait for Tick.
        Assert.Equal(["closed replaced", "closed closed"], order);

        host.TickFrame();
        Assert.False(reloaded.IsOpen);
        Assert.Equal(["closed replaced", "closed closed", "closed reloaded", "hud False"], order);
        Assert.True(again.IsOpen);
        AssertUntouched(bridge, hud1, reloadedHandle);
    }

    [Theory]
    [InlineData("replace")]
    [InlineData("close")]
    [InlineData("reload")]
    [InlineData("destroy")]
    [InlineData("load")]
    public void EachWindowCallBeforeTheFramesTick_NoticesTheFreedHudFirst(string call)
    {
        (SimulatedNativeBridge bridge, ClientHostRuntime host, nint hud1, IDisposable file) = Start();
        using var _b = bridge;
        using var _h = host;
        using var _f = file;

        IUiWindow window = host.Ui.CreateWindowInto(host.Screens.GetPanelControl(GamePanel.Hud)!, WindowUi, "probe_window");
        nint handle = window.NativeHandle;
        var hud2 = bridge.RegisterSimulatedStockControl("InGameUI_2");
        EnterGame(bridge, hud2.Handle);
        int setVisibleCalls = bridge.GetSimulatedNativeUiControlByHandle(handle)!.SetVisibleCallCount;

        switch (call)
        {
            case "replace": host.Ui.CreateWindowInto(host.Ui.WrapControl(hud2.Handle)!, WindowUi, "probe_window"); break;
            case "close": window.Close(); break;
            case "destroy": window.Destroy(); break;
            case "load": host.Ui.Load(WindowUi, "probe_window"); break;
            default: window.Reload(); break;
        }

        AssertUntouched(bridge, hud1, handle);
        Assert.Equal(setVisibleCalls, bridge.GetSimulatedNativeUiControlByHandle(handle)!.SetVisibleCallCount);
    }

    [Theory]
    [InlineData("timer")]
    [InlineData("area")]
    [InlineData("notify")]
    [InlineData("queued")]
    [InlineData("queuedAsync")]
    [InlineData("queuedFunc")]
    public void HandlersThatRunBeforeTheFramesTick_DoNotSetPropertiesOnTheFreedHud(string trigger)
    {
        static void RunOnOtherThread(Action action)
        {
            var thread = new Thread(() => action());
            thread.Start();
            thread.Join();
        }

        (SimulatedNativeBridge bridge, ClientHostRuntime host, nint hud1, IDisposable file) = Start();
        using var _b = bridge;
        using var _h = host;
        using var _f = file;

        IUiWindow window = host.Ui.CreateWindowInto(host.Screens.GetPanelControl(GamePanel.Hud)!, WindowUi, "probe_window");
        nint handle = window.NativeHandle;
        var hud2 = bridge.RegisterSimulatedStockControl("InGameUI_2");
        EnterGame(bridge, hud2.Handle);
        int setVisibleCalls = bridge.GetSimulatedNativeUiControlByHandle(handle)!.SetVisibleCallCount;
        bool? openInHandler = null;
        void Handler()
        {
            openInHandler = window.IsOpen;
            window.Visible = false;
        }

        if (trigger == "timer")
        {
            using IDisposable timer = host.Scheduler.RunAfter(TimeSpan.Zero, Handler);
            host.TickFrame();
        }
        else if (trigger == "queued")
        {
            // Work queued from another thread runs before the frame callbacks, so before OnFrame's sync.
            RunOnOtherThread(() => host.Scheduler.RunOnGameThread(Handler));
            host.TickFrame();
        }
        else if (trigger == "queuedAsync")
        {
            Task queued = Task.CompletedTask;
            RunOnOtherThread(() => queued = host.Scheduler.RunOnGameThreadAsync(Handler));
            host.TickFrame();
            Assert.True(queued.IsCompletedSuccessfully);
        }
        else if (trigger == "queuedFunc")
        {
            Task<int> queued = Task.FromResult(0);
            RunOnOtherThread(() => queued = host.Scheduler.RunOnGameThreadAsync(() =>
            {
                Handler();
                return 1;
            }));
            host.TickFrame();
            Assert.True(queued.IsCompletedSuccessfully);
        }
        else if (trigger == "notify")
        {
            host.Lifecycle.AreaEntered += _ => Handler();
            host.NotifyAreaEntered("1_1_town");
        }
        else
        {
            host.Lifecycle.AreaEntered += _ => Handler();
            bridge.SimulateAreaEntered(new AreaInfo("1_1_town", "Lioneye's Watch", 1, 1, 1, 0x0011, true, false, false, []));
        }

        // The handler ran with the window still open (Closed waits for Tick), but its handle was already gone.
        Assert.True(openInHandler);
        AssertUntouched(bridge, hud1, handle);
        Assert.Equal(setVisibleCalls, bridge.GetSimulatedNativeUiControlByHandle(handle)!.SetVisibleCallCount);
    }

    [Fact]
    public async Task DynamicChildControlsUnderFreedHud_DestroyedOrModUnloadedBeforeTick_DoNotTouchFreedHud()
    {
        (SimulatedNativeBridge bridge, ClientHostRuntime host, nint hud1, IDisposable file) = Start();
        using var _b = bridge;
        using var _h = host;
        using var _f = file;

        // Case 1: direct dynamic child Destroy() after HUD freed but before TickFrame.
        IUiWindow directWin = host.Ui.CreateWindowInto(host.Screens.GetPanelControl(GamePanel.Hud)!, WindowUi, "direct_win");
        IButton directBtn = host.Ui.CreateButton(directWin, "Direct", "direct_dyn_btn");
        nint directWinHandle = directWin.NativeHandle;
        nint directBtnHandle = directBtn.NativeHandle;
        Assert.NotEqual(nint.Zero, directBtnHandle);

        // Case 2: mod tracks CreateWindowInto + CreateButton; LIFO unload disposes the child button BEFORE the window!
        var mod = new HudChildMod();
        host.Loader.LoadInProcessMod(new ClientModManifest("hud-child-mod", "Hud Child Mod", "1.0.0"), mod);
        Assert.NotNull(mod.Window);
        Assert.NotNull(mod.ChildButton);
        nint modWinHandle = mod.Window!.NativeHandle;
        nint modBtnHandle = mod.ChildButton!.NativeHandle;
        Assert.NotEqual(nint.Zero, modBtnHandle);

        LeaveGame(bridge);

        // Destroy the direct child and unload the mod BEFORE TickFrame runs.
        directBtn.Destroy();
        ModUnloadResult unload = await host.Loader.UnloadModAsync("hud-child-mod");
        Assert.True(unload.WasLoaded);

        AssertUntouched(bridge, hud1, directWinHandle);
        AssertUntouched(bridge, directWinHandle, directBtnHandle);
        AssertUntouched(bridge, hud1, modWinHandle);
        AssertUntouched(bridge, modWinHandle, modBtnHandle);
    }

    private sealed class HudChildMod : IClientMod
    {
        public IUiWindow? Window { get; private set; }
        public IButton? ChildButton { get; private set; }

        public void Load(IClientContext context)
        {
            IUiControl hud = context.Game.Screens.GetPanelControl(GamePanel.Hud)!;
            Window = context.Game.Ui.CreateWindowInto(hud, WindowUi, "mod_hud_win");
            ChildButton = context.Game.Ui.CreateButton(Window, "ModBtn", "mod_dyn_btn");
        }
    }

    [Fact]
    public void ThrowingClosedHandler_StillCompletesWindowAndChildTeardown()
    {
        (SimulatedNativeBridge bridge, ClientHostRuntime host, nint hud1, IDisposable file) = Start();
        using var _b = bridge;
        using var _h = host;
        using var _f = file;

        IUiWindow win = host.Ui.CreateWindowInto(host.Screens.GetPanelControl(GamePanel.Hud)!, WindowUi, "throwing_closed_win");
        IButton dynBtn = host.Ui.CreateButton(win, "Dyn", "dyn_btn");
        IComboBox dynCombo = host.Ui.CreateComboBox(win, "dyn_combo");
        dynCombo.AddItem("a");
        dynCombo.AddItem("b");
        int comboFired = 0;
        dynCombo.SelectionChanged += _ => comboFired++;
        nint winHandle = win.NativeHandle;
        nint btnHandle = dynBtn.NativeHandle;
        nint comboHandle = dynCombo.NativeHandle;

        win.Closed += () => throw new InvalidOperationException("boom in Closed");

        LeaveGame(bridge);
        host.TickFrame();

        Assert.False(win.IsOpen);
        Assert.True(((LocalExile.Client.Host.Services.UiControlNode)win).IsDestroyed);
        Assert.True(((LocalExile.Client.Host.Services.UiControlNode)dynBtn).IsDestroyed);
        Assert.True(((LocalExile.Client.Host.Services.UiControlNode)dynCombo).IsDestroyed);
        Assert.Throws<ObjectDisposedException>(() => _ = win.Children);
        Assert.Empty(((LocalExile.Client.Host.Services.UiControlNode)win).MutableChildren);
        AssertUntouched(bridge, hud1, winHandle);
        AssertUntouched(bridge, winHandle, btnHandle);
        AssertUntouched(bridge, winHandle, comboHandle);

        // Child rich control subscriptions were released despite Closed throwing.
        bridge.SetNativeUiComboBoxSelectedIndex(comboHandle, 1);
        Assert.Equal(0, comboFired);
    }

    [Theory]
    [InlineData("disconnect")]
    [InlineData("area_left")]
    [InlineData("native_area_left")]
    public void DisconnectAndAreaLeft_SyncInGameUiHandleBeforeTick(string trigger)
    {
        (SimulatedNativeBridge bridge, ClientHostRuntime host, nint hud1, IDisposable file) = Start();
        using var _b = bridge;
        using var _h = host;
        using var _f = file;

        IUiWindow window = host.Ui.CreateWindowInto(host.Screens.GetPanelControl(GamePanel.Hud)!, WindowUi, "lifecycle_win");
        nint handle = window.NativeHandle;
        int setVisibleCalls = bridge.GetSimulatedNativeUiControlByHandle(handle)!.SetVisibleCallCount;

        LeaveGame(bridge);

        bool handlerRan = false;
        void TouchWindow()
        {
            handlerRan = true;
            window.Visible = false;
        }

        if (trigger == "disconnect")
        {
            host.Lifecycle.Disconnected += _ => TouchWindow();
            host.NotifyDisconnected("character_select");
        }
        else if (trigger == "area_left")
        {
            host.Lifecycle.AreaLeft += _ => TouchWindow();
            host.NotifyAreaLeft("1_1_town");
        }
        else
        {
            host.Lifecycle.AreaLeft += _ => TouchWindow();
            bridge.SimulateAreaLeft("1_1_town");
        }

        Assert.True(handlerRan);
        Assert.Equal(nint.Zero, window.NativeHandle);
        AssertUntouched(bridge, hud1, handle);
        Assert.Equal(setVisibleCalls, bridge.GetSimulatedNativeUiControlByHandle(handle)!.SetVisibleCallCount);
    }
}
