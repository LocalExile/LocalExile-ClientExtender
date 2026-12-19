using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using LocalExile.Client.Host;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk.Engine;
using Xunit;

namespace LocalExile.Client.Tests;

[Collection("NativeEntryPointSerial")]
public sealed class NativeTooltipAndFlashingTests
{
    private static readonly object s_mockGate = new();
    private static nint s_lastTooltipOwner;
    private static string? s_lastTooltipMarkup;
    private static byte s_lastTooltipAnchor;
    private static float s_lastTooltipMaxWidth;
    private static int s_setTooltipCalls;
    private static int s_removeTooltipCalls;
    private static nint s_lastRemovedOwner;
    private static byte s_lastRemovedAnchor;
    private static int s_setFlashingCalls;
    private static nint s_lastFlashingButton;
    private static int s_lastFlashingEnabled;
    private static int s_setHeaderTooltipCalls;
    private static nint s_lastHeaderOwner;
    private static string? s_lastHeaderTitle;
    private static string? s_lastHeaderBody;
    private static byte s_lastHeaderStyle;
    private static byte s_lastHeaderAnchor;
    private static float s_lastHeaderMaxWidth;
    private static int s_attachTooltipCalls;
    private static nint s_lastAttachOwner;
    private static nint s_lastAttachTip;
    private static byte s_lastAttachAnchor;
    private static int s_setItemTooltipCalls;
    private static nint s_lastItemOwner;
    private static uint s_lastItemInvId;
    private static uint s_lastItemId;
    private static byte s_lastItemAnchor;
    private static readonly Queue<(nint Callback, nint UserData)> s_mainThreadWork = new();

    private static void ResetMocks()
    {
        lock (s_mockGate)
        {
            s_lastTooltipOwner = nint.Zero;
            s_lastTooltipMarkup = null;
            s_lastTooltipAnchor = 0xFF;
            s_lastTooltipMaxWidth = -1f;
            s_setTooltipCalls = 0;
            s_removeTooltipCalls = 0;
            s_lastRemovedOwner = nint.Zero;
            s_lastRemovedAnchor = 0xFF;
            s_setFlashingCalls = 0;
            s_lastFlashingButton = nint.Zero;
            s_lastFlashingEnabled = -1;
            s_setHeaderTooltipCalls = 0;
            s_lastHeaderOwner = nint.Zero;
            s_lastHeaderTitle = null;
            s_lastHeaderBody = null;
            s_lastHeaderStyle = 0xFF;
            s_lastHeaderAnchor = 0xFF;
            s_lastHeaderMaxWidth = -1f;
            s_attachTooltipCalls = 0;
            s_lastAttachOwner = nint.Zero;
            s_lastAttachTip = nint.Zero;
            s_lastAttachAnchor = 0xFF;
            s_setItemTooltipCalls = 0;
            s_lastItemOwner = nint.Zero;
            s_lastItemInvId = 0;
            s_lastItemId = 0;
            s_lastItemAnchor = 0xFF;
            s_mainThreadWork.Clear();
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int MockSetTextTooltip(void* owner, byte* markupUtf8, byte anchor, float maxWidth)
    {
        lock (s_mockGate)
        {
            s_setTooltipCalls++;
            s_lastTooltipOwner = (nint)owner;
            s_lastTooltipMarkup = markupUtf8 is null ? null : Marshal.PtrToStringUTF8((nint)markupUtf8);
            s_lastTooltipAnchor = anchor;
            s_lastTooltipMaxWidth = maxWidth;
        }

        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int MockRemoveTooltip(void* owner, byte anchor)
    {
        lock (s_mockGate)
        {
            s_removeTooltipCalls++;
            s_lastRemovedOwner = (nint)owner;
            s_lastRemovedAnchor = anchor;
        }

        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int MockSetHeaderTooltip(void* owner, byte* titleUtf8, byte* bodyUtf8, byte style, byte anchor, float maxWidth)
    {
        lock (s_mockGate)
        {
            s_setHeaderTooltipCalls++;
            s_lastHeaderOwner = (nint)owner;
            s_lastHeaderTitle = titleUtf8 is null ? null : Marshal.PtrToStringUTF8((nint)titleUtf8);
            s_lastHeaderBody = bodyUtf8 is null ? null : Marshal.PtrToStringUTF8((nint)bodyUtf8);
            s_lastHeaderStyle = style;
            s_lastHeaderAnchor = anchor;
            s_lastHeaderMaxWidth = maxWidth;
        }

        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int MockAttachTooltip(void* owner, void* tip, byte anchor)
    {
        lock (s_mockGate)
        {
            s_attachTooltipCalls++;
            s_lastAttachOwner = (nint)owner;
            s_lastAttachTip = (nint)tip;
            s_lastAttachAnchor = anchor;
        }

        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int MockSetItemTooltip(void* owner, uint invId, uint itemId, byte anchor)
    {
        lock (s_mockGate)
        {
            s_setItemTooltipCalls++;
            s_lastItemOwner = (nint)owner;
            s_lastItemInvId = invId;
            s_lastItemId = itemId;
            s_lastItemAnchor = anchor;
        }

        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int MockButtonSetFlashing(void* button, int enabled)
    {
        lock (s_mockGate)
        {
            s_setFlashingCalls++;
            s_lastFlashingButton = (nint)button;
            s_lastFlashingEnabled = enabled;
        }

        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockEnqueueMainThread(delegate* unmanaged[Cdecl]<void*, void> cb, void* userData)
    {
        lock (s_mockGate)
        {
            s_mainThreadWork.Enqueue(((nint)cb, (nint)userData));
        }

        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockDrainMainThread(float deltaSeconds, uint maxItems)
    {
        List<(nint Callback, nint UserData)> batch = [];
        lock (s_mockGate)
        {
            while (s_mainThreadWork.Count > 0 && batch.Count < (int)maxItems)
            {
                batch.Add(s_mainThreadWork.Dequeue());
            }
        }

        foreach ((nint cb, nint ud) in batch)
        {
            ((delegate* unmanaged[Cdecl]<void*, void>)cb)((void*)ud);
        }

        return NmStatus.Ok;
    }

    [Fact]
    public void UiControl_SetAndClearNativeTooltip_UpdatesAndClearsSimulatedNativeControl()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var host = new ClientHostRuntime(bridge);

        IUiControl root = host.Ui.GetRootControl()!;
        IButton btn = host.Ui.CreateButton(root, "Queue", "lfg_eye");
        SimulatedNativeBridge.SimulatedNativeUiControl simCtrl = bridge.GetSimulatedNativeUiControlByHandle(btn.NativeHandle)!;

        // Attach tooltip with PoE rich-text markup on default anchor (Above) + maxWidth.
        Assert.True(btn.SetNativeTooltip("<title>{Dungeon Finder}\n<magicitem>{In Queue: 0:42}", NativeTooltipAnchor.Above, 420f));
        Assert.True(simCtrl.NativeTooltips.TryGetValue(NativeTooltipAnchor.Above, out (string Markup, float MaxWidth) tip));
        Assert.Equal("<title>{Dungeon Finder}\n<magicitem>{In Queue: 0:42}", tip.Markup);
        Assert.Equal(420f, tip.MaxWidth);

        // Live-update same anchor (replaces text in place) and attach a second independent anchor.
        Assert.True(btn.SetNativeTooltip("<title>{Dungeon Finder}\n<magicitem>{In Queue: 0:43}", NativeTooltipAnchor.Above, 460f));
        Assert.True(btn.SetNativeTooltip("<unmet>{Right-click to leave}", NativeTooltipAnchor.Below));
        Assert.Equal(2, simCtrl.NativeTooltips.Count);
        Assert.Equal("<title>{Dungeon Finder}\n<magicitem>{In Queue: 0:43}", simCtrl.NativeTooltips[NativeTooltipAnchor.Above].Markup);
        Assert.Equal(460f, simCtrl.NativeTooltips[NativeTooltipAnchor.Above].MaxWidth);
        Assert.Equal("<unmet>{Right-click to leave}", simCtrl.NativeTooltips[NativeTooltipAnchor.Below].Markup);

        // Passing null/empty removes only that anchor.
        Assert.True(btn.SetNativeTooltip(string.Empty, NativeTooltipAnchor.Above));
        Assert.False(simCtrl.NativeTooltips.ContainsKey(NativeTooltipAnchor.Above));
        Assert.True(simCtrl.NativeTooltips.ContainsKey(NativeTooltipAnchor.Below));

        // Explicit ClearNativeTooltip clears remaining anchor.
        Assert.True(btn.ClearNativeTooltip(NativeTooltipAnchor.Below));
        Assert.Empty(simCtrl.NativeTooltips);

        // Out-of-range anchor is rejected cleanly.
        Assert.False(btn.SetNativeTooltip("Bad", (NativeTooltipAnchor)99));
        Assert.False(btn.ClearNativeTooltip((NativeTooltipAnchor)99));
    }

    [Fact]
    public void Button_SetFlashing_TogglesSimulatedNativeStateAndComboBoxArgbColorWorks()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var host = new ClientHostRuntime(bridge);

        IUiControl root = host.Ui.GetRootControl()!;
        IButton btn = host.Ui.CreateButton(root, "Ready!", "ready_btn");
        SimulatedNativeBridge.SimulatedNativeUiControl simBtn = bridge.GetSimulatedNativeUiControlByHandle(btn.NativeHandle)!;

        Assert.False(simBtn.IsFlashing);
        Assert.True(btn.SetFlashing(true));
        Assert.True(simBtn.IsFlashing);
        Assert.True(btn.SetFlashing(false));
        Assert.False(simBtn.IsFlashing);

        // Verify IComboBox.AddItem argbColor named argument and pass-through.
        IComboBox combo = host.Ui.CreateComboBox(root, "role_combo");
        int idx0 = combo.AddItem("Tank", enabled: true, argbColor: 0u);
        int idx1 = combo.AddItem("Healer", enabled: true, argbColor: 0xFFFFFFFFu);
        Assert.Equal(0, idx0);
        Assert.Equal(1, idx1);
        Assert.Equal(2, combo.ItemCount);
    }

    [Fact]
    public void ManagedOnlyControls_ReturnFalseForNativeTooltipAndFlashing()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = false };
        using var host = new ClientHostRuntime(bridge);

        using IDisposable uiFile = host.FileOverlayService.RegisterVirtualTextFile(
            "Metadata/UI/Mods/Test/ManagedOnly.ui",
            """
            <DEFINITIONS>
            begin Frame
              id = root;
              begin Button
                id = btn;
                text = "Test";
              end
            end
            """);
        using IUiWindow win = host.Ui.Load("Metadata/UI/Mods/Test/ManagedOnly.ui", "managed_only");
        IButton btn = win.Require<IButton>("btn");

        Assert.Equal(nint.Zero, btn.NativeHandle);
        Assert.False(btn.SetNativeTooltip("<title>{Tip}"));
        Assert.False(btn.ClearNativeTooltip());
        Assert.False(btn.SetFlashing(true));
    }

    [Fact]
    public unsafe void NativeShimBridge_MarshalsTooltipAndFlashingCallsOntoGameThread()
    {
        ResetMocks();

        NmAbiTable table = new()
        {
            AbiVersion = NativeShimConstants.AbiVersion,
            StructSize = (uint)sizeof(NmAbiTable),
            EnqueueMainThread = &MockEnqueueMainThread,
            DrainMainThreadQueue = &MockDrainMainThread,
        };

        using var bridge = new NativeShimBridge((nint)(&table))
        {
            UiControlSetTextTooltipOverride = &MockSetTextTooltip,
            UiControlRemoveTooltipOverride = &MockRemoveTooltip,
            UiButtonSetFlashingOverride = &MockButtonSetFlashing,
        };

        nint ctrl = 0x12340000;
        nint btn = 0x12340100;

        // Off game thread: calls enqueue work instead of invoking native pointers immediately.
        Assert.False(bridge.IsOnGameThread);
        Assert.True(bridge.SetNativeUiTextTooltip(ctrl, "<title>{Queued}", NativeTooltipAnchor.Left, 360f));
        Assert.True(bridge.ClearNativeUiTooltip(ctrl, NativeTooltipAnchor.Right));
        Assert.True(bridge.SetNativeUiButtonFlashing(btn, true));
        Assert.Equal(0, s_setTooltipCalls);
        Assert.Equal(0, s_removeTooltipCalls);
        Assert.Equal(0, s_setFlashingCalls);

        // Drain on game thread: all 3 native exports execute with exact arguments.
        bridge.DrainGameThreadQueue();
        Assert.Equal(1, s_setTooltipCalls);
        Assert.Equal(ctrl, s_lastTooltipOwner);
        Assert.Equal("<title>{Queued}", s_lastTooltipMarkup);
        Assert.Equal((byte)NativeTooltipAnchor.Left, s_lastTooltipAnchor);
        Assert.Equal(360f, s_lastTooltipMaxWidth);

        Assert.Equal(1, s_removeTooltipCalls);
        Assert.Equal(ctrl, s_lastRemovedOwner);
        Assert.Equal((byte)NativeTooltipAnchor.Right, s_lastRemovedAnchor);

        Assert.Equal(1, s_setFlashingCalls);
        Assert.Equal(btn, s_lastFlashingButton);
        Assert.Equal(1, s_lastFlashingEnabled);

        // Now that DrainGameThreadQueue captured this thread as the game thread, calls execute synchronously.
        Assert.True(bridge.IsOnGameThread);
        Assert.True(bridge.SetNativeUiTextTooltip(ctrl, "<magicitem>{Live}", NativeTooltipAnchor.Above, 400f));
        Assert.Equal(2, s_setTooltipCalls);
        Assert.Equal("<magicitem>{Live}", s_lastTooltipMarkup);
        Assert.Equal((byte)NativeTooltipAnchor.Above, s_lastTooltipAnchor);
        Assert.Equal(400f, s_lastTooltipMaxWidth);

        Assert.True(bridge.SetNativeUiButtonFlashing(btn, false));
        Assert.Equal(2, s_setFlashingCalls);
        Assert.Equal(0, s_lastFlashingEnabled);

        // Null handle and out-of-range anchor return false without invoking native exports.
        Assert.False(bridge.SetNativeUiTextTooltip(nint.Zero, "x"));
        Assert.False(bridge.SetNativeUiTextTooltip(ctrl, "x", (NativeTooltipAnchor)7));
        Assert.False(bridge.ClearNativeUiTooltip(nint.Zero));
        Assert.False(bridge.SetNativeUiButtonFlashing(nint.Zero, true));
        Assert.Equal(2, s_setTooltipCalls);
        Assert.Equal(1, s_removeTooltipCalls);
        Assert.Equal(2, s_setFlashingCalls);
    }

    [Fact]
    public void UiControl_SetAndClearNativeHeaderTooltip_UpdatesAndClearsSimulatedNativeControl()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var host = new ClientHostRuntime(bridge);

        IUiControl root = host.Ui.GetRootControl()!;
        IButton btn = host.Ui.CreateButton(root, "Node", "talent_node_0");
        SimulatedNativeBridge.SimulatedNativeUiControl simCtrl = bridge.GetSimulatedNativeUiControlByHandle(btn.NativeHandle)!;

        Assert.True(btn.SetNativeHeaderTooltip("Bloodlust", "<magicitem>{+10% Attack Speed}", NativeTooltipHeaderStyle.Keystone, NativeTooltipAnchor.Above, 460f));
        Assert.True(simCtrl.NativeHeaderTooltips.TryGetValue(NativeTooltipAnchor.Above, out var tip));
        Assert.Equal("Bloodlust", tip.Title);
        Assert.Equal("<magicitem>{+10% Attack Speed}", tip.BodyMarkup);
        Assert.Equal(NativeTooltipHeaderStyle.Keystone, tip.Style);
        Assert.Equal(460f, tip.MaxWidth);

        // Updating with empty title clears the header tooltip.
        Assert.True(btn.SetNativeHeaderTooltip(string.Empty, null, NativeTooltipHeaderStyle.Passive, NativeTooltipAnchor.Above));
        Assert.Empty(simCtrl.NativeHeaderTooltips);

        // Invalid anchor rejected.
        Assert.False(btn.SetNativeHeaderTooltip("Bad", "Body", NativeTooltipHeaderStyle.Notable, (NativeTooltipAnchor)99));
    }

    [Fact]
    public unsafe void NativeShimBridge_MarshalsHeaderAndAttachTooltipCallsOntoGameThread()
    {
        ResetMocks();

        NmAbiTable table = new()
        {
            AbiVersion = NativeShimConstants.AbiVersion,
            StructSize = (uint)sizeof(NmAbiTable),
            EnqueueMainThread = &MockEnqueueMainThread,
            DrainMainThreadQueue = &MockDrainMainThread,
        };

        using var bridge = new NativeShimBridge((nint)(&table))
        {
            UiControlSetHeaderTooltipOverride = &MockSetHeaderTooltip,
            UiControlAttachTooltipOverride = &MockAttachTooltip,
        };

        nint ctrl = 0x22340000;
        nint tipCtrl = 0x22340080;

        Assert.False(bridge.IsOnGameThread);
        Assert.True(bridge.SetNativeUiHeaderTooltip(ctrl, "Mortal Strike", "<magicitem>{+15% Physical Damage}", NativeTooltipHeaderStyle.Notable, NativeTooltipAnchor.Above, 460f));
        Assert.True(bridge.AttachNativeUiTooltip(ctrl, tipCtrl, NativeTooltipAnchor.Below));
        Assert.Equal(0, s_setHeaderTooltipCalls);
        Assert.Equal(0, s_attachTooltipCalls);

        bridge.DrainGameThreadQueue();
        Assert.Equal(1, s_setHeaderTooltipCalls);
        Assert.Equal(ctrl, s_lastHeaderOwner);
        Assert.Equal("Mortal Strike", s_lastHeaderTitle);
        Assert.Equal("<magicitem>{+15% Physical Damage}", s_lastHeaderBody);
        Assert.Equal((byte)NativeTooltipHeaderStyle.Notable, s_lastHeaderStyle);
        Assert.Equal((byte)NativeTooltipAnchor.Above, s_lastHeaderAnchor);
        Assert.Equal(460f, s_lastHeaderMaxWidth);

        Assert.Equal(1, s_attachTooltipCalls);
        Assert.Equal(ctrl, s_lastAttachOwner);
        Assert.Equal(tipCtrl, s_lastAttachTip);
        Assert.Equal((byte)NativeTooltipAnchor.Below, s_lastAttachAnchor);

        // Invalid arguments rejected without invoking native exports.
        Assert.False(bridge.SetNativeUiHeaderTooltip(nint.Zero, "x", null));
        Assert.False(bridge.SetNativeUiHeaderTooltip(ctrl, "x", null, NativeTooltipHeaderStyle.Passive, (NativeTooltipAnchor)9));
        Assert.False(bridge.AttachNativeUiTooltip(ctrl, ctrl));
        Assert.False(bridge.AttachNativeUiTooltip(nint.Zero, tipCtrl));
        Assert.Equal(1, s_setHeaderTooltipCalls);
        Assert.Equal(1, s_attachTooltipCalls);
    }

    [Fact]
    public void UiControl_SetAndClearNativeItemTooltip_UpdatesAndClearsSimulatedNativeControl()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var host = new ClientHostRuntime(bridge);

        IUiControl root = host.Ui.GetRootControl()!;
        IButton btn = host.Ui.CreateButton(root, "Slot", "item_slot_0");
        SimulatedNativeBridge.SimulatedNativeUiControl simCtrl = bridge.GetSimulatedNativeUiControlByHandle(btn.NativeHandle)!;

        Assert.True(btn.SetNativeItemTooltip(1u, 42u, NativeTooltipAnchor.Above));
        Assert.True(simCtrl.NativeItemTooltips.TryGetValue(NativeTooltipAnchor.Above, out (uint InventoryId, uint ItemId) tip));
        Assert.Equal(1u, tip.InventoryId);
        Assert.Equal(42u, tip.ItemId);

        Assert.True(btn.ClearNativeTooltip(NativeTooltipAnchor.Above));
        Assert.Empty(simCtrl.NativeItemTooltips);

        Assert.False(btn.SetNativeItemTooltip(1u, 42u, (NativeTooltipAnchor)99));
    }

    [Fact]
    public unsafe void NativeShimBridge_MarshalsItemTooltipCallsOntoGameThread()
    {
        ResetMocks();

        NmAbiTable table = new()
        {
            AbiVersion = NativeShimConstants.AbiVersion,
            StructSize = (uint)sizeof(NmAbiTable),
            EnqueueMainThread = &MockEnqueueMainThread,
            DrainMainThreadQueue = &MockDrainMainThread,
        };

        using var bridge = new NativeShimBridge((nint)(&table))
        {
            UiControlSetItemTooltipOverride = &MockSetItemTooltip,
        };

        nint ctrl = 0x32340000;

        Assert.False(bridge.IsOnGameThread);
        Assert.True(bridge.SetNativeUiItemTooltip(ctrl, 3u, 77u, NativeTooltipAnchor.Right));
        Assert.Equal(0, s_setItemTooltipCalls);

        bridge.DrainGameThreadQueue();
        Assert.Equal(1, s_setItemTooltipCalls);
        Assert.Equal(ctrl, s_lastItemOwner);
        Assert.Equal(3u, s_lastItemInvId);
        Assert.Equal(77u, s_lastItemId);
        Assert.Equal((byte)NativeTooltipAnchor.Right, s_lastItemAnchor);

        // Synchronous execution on game thread.
        Assert.True(bridge.IsOnGameThread);
        Assert.True(bridge.SetNativeUiItemTooltip(ctrl, 5u, 99u, NativeTooltipAnchor.Above));
        Assert.Equal(2, s_setItemTooltipCalls);
        Assert.Equal(5u, s_lastItemInvId);
        Assert.Equal(99u, s_lastItemId);
        Assert.Equal((byte)NativeTooltipAnchor.Above, s_lastItemAnchor);

        // Invalid arguments rejected without invoking native export.
        Assert.False(bridge.SetNativeUiItemTooltip(nint.Zero, 1u, 1u));
        Assert.False(bridge.SetNativeUiItemTooltip(ctrl, 1u, 1u, (NativeTooltipAnchor)9));
        Assert.Equal(2, s_setItemTooltipCalls);
    }
}
