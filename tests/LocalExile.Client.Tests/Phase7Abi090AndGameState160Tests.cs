using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using LocalExile.Client.Host;
using LocalExile.Client.Host.Addresses;
using LocalExile.Client.Host.Loading;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Host.Services;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Addresses;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Sdk.Extend;
using LocalExile.Client.Sdk.Protocol;
using LocalExile.Client.Sdk.Raw;
using Xunit;

namespace LocalExile.Client.Tests;

/// <summary>
/// Comprehensive LECE 1.6.0 Stage 2 verification suite covering C ABI 0.9.0 binary layout &amp; slot round-trips
/// (<c>162..222</c>), <see cref="IAddressLibrary"/> / <see cref="IRawMemory"/> additions, UI completeness &amp;
/// <see cref="IUiService.WrapControl"/> classification, 3D spatial audio, all P0/P2 game-state services,
/// Stage 2 Tier 1 ServerBridge handlers, and collectible ALC zero-pinning unload.
/// </summary>
public sealed class Phase7Abi090AndGameState160Tests
{
    // =========================================================================
    // 1. Exact C ABI 0.9.0 Struct Sizes, Field Offsets & Slot Indices (0..222)
    // =========================================================================

    [Fact]
    public unsafe void Abi090StructsAndTableMatchNativeHeaderLayoutByteForByte()
    {
        Assert.Equal(0x00000C00u, NativeShimConstants.AbiVersion);
        Assert.Equal(1936, sizeof(NmAbiTable));

        // Verify zero-hidden-padding sizes of every ABI 0.9.0 Stage 1 & Stage 2 struct
        Assert.Equal(24, sizeof(NmInventoryInfo));
        Assert.Equal(32, sizeof(NmItemExtra));
        Assert.Equal(160, sizeof(NmStashTabInfo));
        Assert.Equal(168, sizeof(NmWorldEntityExtra));
        Assert.Equal(32, sizeof(NmWorldLabelState));
        Assert.Equal(112, sizeof(NmScreensPanelsEx));
        Assert.Equal(240, sizeof(NmCameraStateEx));
        Assert.Equal(32, sizeof(NmCameraOverride));
        Assert.Equal(400, sizeof(NmItemFilterEntry));

        Assert.Equal(320, sizeof(NmItemDetails));
        Assert.Equal(192, sizeof(NmItemMod));
        Assert.Equal(80, sizeof(NmItemSockets));
        Assert.Equal(240, sizeof(NmBuffInfo));
        Assert.Equal(104, sizeof(NmPlayerIdentity));
        Assert.Equal(64, sizeof(NmActorState));
        Assert.Equal(112, sizeof(NmActorSkill));
        Assert.Equal(16, sizeof(NmDeployedObject));
        Assert.Equal(40, sizeof(NmTerrainInfo));
        Assert.Equal(112, sizeof(NmMinimapIcon));
        Assert.Equal(48, sizeof(NmPassiveTreeState));
        Assert.Equal(40, sizeof(NmGroundEffect));
        Assert.Equal(88, sizeof(NmScreensPanelsP2));

        // Verify exact slot byte offsets in NmAbiTable (slot i lives at 8 + i * 8)
        static nint SlotOffset(int slot) => 8 + (slot * 8);
        Assert.Equal(SlotOffset(0), Marshal.OffsetOf<NmAbiTable>(nameof(NmAbiTable.GetHostInfo)));
        Assert.Equal(SlotOffset(161), Marshal.OffsetOf<NmAbiTable>(nameof(NmAbiTable.OverlaySendInput)));
        Assert.Equal(SlotOffset(162), Marshal.OffsetOf<NmAbiTable>(nameof(NmAbiTable.UiPictureSetTextureEx)));
        Assert.Equal(SlotOffset(175), Marshal.OffsetOf<NmAbiTable>(nameof(NmAbiTable.UiInventorySetCosmetics)));
        Assert.Equal(SlotOffset(176), Marshal.OffsetOf<NmAbiTable>(nameof(NmAbiTable.AudioPlayOgg3d)));
        Assert.Equal(SlotOffset(178), Marshal.OffsetOf<NmAbiTable>(nameof(NmAbiTable.AudioSetListener3d)));
        Assert.Equal(SlotOffset(179), Marshal.OffsetOf<NmAbiTable>(nameof(NmAbiTable.InvGetInfo)));
        Assert.Equal(SlotOffset(184), Marshal.OffsetOf<NmAbiTable>(nameof(NmAbiTable.StashGetAffinities)));
        Assert.Equal(SlotOffset(185), Marshal.OffsetOf<NmAbiTable>(nameof(NmAbiTable.WorldGetEntityExtra)));
        Assert.Equal(SlotOffset(187), Marshal.OffsetOf<NmAbiTable>(nameof(NmAbiTable.WorldSetEntityLifecycleCallback)));
        Assert.Equal(SlotOffset(188), Marshal.OffsetOf<NmAbiTable>(nameof(NmAbiTable.ScreensGetPanelHandles)));
        Assert.Equal(SlotOffset(189), Marshal.OffsetOf<NmAbiTable>(nameof(NmAbiTable.ChatAddLocal)));
        Assert.Equal(SlotOffset(190), Marshal.OffsetOf<NmAbiTable>(nameof(NmAbiTable.CameraGetStateEx)));
        Assert.Equal(SlotOffset(192), Marshal.OffsetOf<NmAbiTable>(nameof(NmAbiTable.FilterListInstalled)));
        Assert.Equal(SlotOffset(196), Marshal.OffsetOf<NmAbiTable>(nameof(NmAbiTable.StatsSetChangedCallback)));
        Assert.Equal(SlotOffset(199), Marshal.OffsetOf<NmAbiTable>(nameof(NmAbiTable.LookupOffset)));
        Assert.Equal(SlotOffset(200), Marshal.OffsetOf<NmAbiTable>(nameof(NmAbiTable.LookupConstant)));
        Assert.Equal(SlotOffset(201), Marshal.OffsetOf<NmAbiTable>(nameof(NmAbiTable.ItemGetDetails)));
        Assert.Equal(SlotOffset(204), Marshal.OffsetOf<NmAbiTable>(nameof(NmAbiTable.WorldListEntityBuffs)));
        Assert.Equal(SlotOffset(206), Marshal.OffsetOf<NmAbiTable>(nameof(NmAbiTable.WorldGetPlayerIdentity)));
        Assert.Equal(SlotOffset(211), Marshal.OffsetOf<NmAbiTable>(nameof(NmAbiTable.WorldGetTerrainInfo)));
        Assert.Equal(SlotOffset(215), Marshal.OffsetOf<NmAbiTable>(nameof(NmAbiTable.PassiveGetTreeState)));
        Assert.Equal(SlotOffset(219), Marshal.OffsetOf<NmAbiTable>(nameof(NmAbiTable.WorldGetGroundEffect)));
        Assert.Equal(SlotOffset(220), Marshal.OffsetOf<NmAbiTable>(nameof(NmAbiTable.ScreensGetP2Panels)));
        Assert.Equal(SlotOffset(221), Marshal.OffsetOf<NmAbiTable>(nameof(NmAbiTable.NetRegisterPacketObserver)));
        Assert.Equal(SlotOffset(222), Marshal.OffsetOf<NmAbiTable>(nameof(NmAbiTable.NetUnregisterPacketObserver)));
        Assert.Equal(SlotOffset(223), Marshal.OffsetOf<NmAbiTable>(nameof(NmAbiTable.FilesOodleDecompress)));

        // Key critical internal struct offsets
        Assert.Equal(0x20, Marshal.OffsetOf<NmItemSockets>(nameof(NmItemSockets.SocketedGems)));
        Assert.Equal(0x90, Marshal.OffsetOf<NmItemDetails>(nameof(NmItemDetails.ItemName)));
        Assert.Equal(0x40, Marshal.OffsetOf<NmItemMod>(nameof(NmItemMod.Id)));
        Assert.Equal(0x80, Marshal.OffsetOf<NmItemMod>(nameof(NmItemMod.Name)));
        Assert.Equal(0x28, Marshal.OffsetOf<NmBuffInfo>(nameof(NmBuffInfo.Id)));
        Assert.Equal(0x88, Marshal.OffsetOf<NmBuffInfo>(nameof(NmBuffInfo.Name)));
        Assert.Equal(0x18, Marshal.OffsetOf<NmPlayerIdentity>(nameof(NmPlayerIdentity.CharacterName)));
        Assert.Equal(0x30, Marshal.OffsetOf<NmActorSkill>(nameof(NmActorSkill.InternalId)));
        Assert.Equal(0x28, Marshal.OffsetOf<NmMinimapIcon>(nameof(NmMinimapIcon.IconId)));
    }

    // =========================================================================
    // 2. NativeShimBridge Live Function-Pointer Round-Trips (Slots 162..222)
    // =========================================================================

    private static readonly Lock MockGate = new();
    private static int s_mockPictureResizeFlag;
    private static float s_mockScrollMin;
    private static float s_mockScrollMax;
    private static int s_mockScrollBoundsUpdated;
    private static int s_mockTabsCleared;
    private static string? s_mockTabIcon;
    private static uint s_mockLabelColor;
    private static int s_mockCloseAllPanels;
    private static string? s_mockLocalChatText;
    private static uint s_mockLocalChatArgb;
    private static int s_mockAudio3dCalls;
    private static ulong s_mockNextObserverToken;
    private static unsafe delegate* unmanaged[Cdecl]<int, ushort, uint, byte*, uint, void*, void> s_mockPacketCb;
    private static unsafe void* s_mockPacketUd;
    private static unsafe delegate* unmanaged[Cdecl]<uint, void*, void*, void> s_mockRulesetCreated;
    private static unsafe delegate* unmanaged[Cdecl]<uint, uint, byte*, void*, void> s_mockRulesetScriptEvt;
    private static unsafe delegate* unmanaged[Cdecl]<uint, float, void*, void> s_mockRulesetTick;
    private static unsafe void* s_mockRulesetUd;

    [Fact]
    public unsafe void PacketObserverSnapshotCannotReachAReplacementSubscription()
    {
        lock (MockGate)
        {
            NmAbiTable table = default;
            table.StructSize = (uint)sizeof(NmAbiTable);
            table.AbiVersion = NativeShimConstants.AbiVersion;
            table.NetRegisterPacketObserver = &MockNetRegisterPacketObserver;
            table.NetUnregisterPacketObserver = &MockNetUnregisterPacketObserver;
            using var bridge = new NativeShimBridge((nint)(&table));

            // The shim snapshots registrations, releases its lock and then invokes them. The control
            // server can disarm and re-arm between those steps, including while the game is paused.
            int calls = 0;
            var first = bridge.RegisterPacketObserver(PacketObserverFlags.ServerToClientRaw, _ => calls++);
            var oldCallback = s_mockPacketCb;
            void* oldData = s_mockPacketUd;
            first.Dispose();
            using var second = bridge.RegisterPacketObserver(PacketObserverFlags.ServerToClientRaw, _ => calls++);

            Assert.NotEqual((nint)oldData, (nint)s_mockPacketUd);
            oldCallback((int)NmPacketDir.S2c, 1, 0, null, 0, oldData);
            Assert.Equal(0, calls);
            void* currentData = s_mockPacketUd;
            s_mockPacketCb((int)NmPacketDir.S2c, 1, 0, null, 0, currentData);
            Assert.Equal(1, calls);

            bridge.Dispose();
            Assert.True(s_mockPacketCb is null);
            oldCallback((int)NmPacketDir.S2c, 1, 0, null, 0, currentData);
            Assert.Equal(1, calls);
        }
    }

    [Fact]
    public unsafe void NativeShimBridgeRoundTripsAbi090Stage1AndStage2Slots()
    {
        lock (MockGate)
        {
            s_mockPictureResizeFlag = -1;
            s_mockScrollMin = 0f;
            s_mockScrollMax = 0f;
            s_mockScrollBoundsUpdated = 0;
            s_mockTabsCleared = 0;
            s_mockTabIcon = null;
            s_mockLabelColor = 0u;
            s_mockCloseAllPanels = 0;
            s_mockLocalChatText = null;
            s_mockLocalChatArgb = 0u;
            s_mockAudio3dCalls = 0;
            s_mockNextObserverToken = 100u;
            s_mockPacketCb = null;
            s_mockPacketUd = null;
            s_mockRulesetCreated = null;
            s_mockRulesetScriptEvt = null;
            s_mockRulesetTick = null;
            s_mockRulesetUd = null;

            NmAbiTable table = default;
            table.StructSize = (uint)sizeof(NmAbiTable);
            table.AbiVersion = NativeShimConstants.AbiVersion;
            table.GetHostInfo = &MockGetHostInfo;
            table.UiPictureSetTextureEx = &MockUiPictureSetTextureEx;
            table.UiScrollableSetRange = &MockUiScrollableSetRange;
            table.UiScrollableUpdateBounds = &MockUiScrollableUpdateBounds;
            table.UiTabContainerAddTabEx = &MockUiTabContainerAddTabEx;
            table.UiTabContainerClearTabs = &MockUiTabContainerClearTabs;
            table.UiComboBoxGetCount = &MockUiComboGetCount;
            table.UiComboBoxGetSelected = &MockUiComboGetSelected;
            table.UiComboBoxGetSelectedText = &MockUiComboGetSelectedText;
            table.UiLabelSetColor = &MockUiLabelSetColor;
            table.UiGetText = &MockUiGetText;
            table.UiClassifyControl = &MockUiClassifyControl;
            table.UiAddChild = &MockUiAddChild;
            table.UiInGameCloseAllPanels = &MockUiCloseAllPanels;
            table.AudioPlayOgg3d = &MockAudioPlayOgg3d;
            table.ChatAddLocal = &MockChatAddLocal;
            table.LookupOffset = &MockLookupOffset;
            table.LookupConstant = &MockLookupConstant;
            table.ScreensGetPanelHandles = &MockScreensGetPanelHandles;
            table.ScreensGetP2Panels = &MockScreensGetP2Panels;
            table.ItemGetDetails = &MockItemGetDetails;
            table.ItemListMods = &MockItemListMods;
            table.ItemGetSockets = &MockItemGetSockets;
            table.WorldListEntityBuffs = &MockWorldListEntityBuffs;
            table.WorldGetPlayerIdentity = &MockWorldGetPlayerIdentity;
            table.WorldGetTerrainInfo = &MockWorldGetTerrainInfo;
            table.WorldReadTerrainWalkability = &MockWorldReadTerrainWalkability;
            table.PassiveGetTreeState = &MockPassiveGetTreeState;
            table.PassiveListAllocated = &MockPassiveListAllocated;
            table.NetRegisterPacketObserver = &MockNetRegisterPacketObserver;
            table.NetUnregisterPacketObserver = &MockNetUnregisterPacketObserver;
            table.RulesetRegisterNative = &MockRulesetRegisterNative;
            table.RulesetUnregisterNative = &MockRulesetUnregisterNative;

            using var bridge = new NativeShimBridge((nint)(&table));

            // Previously no-op UI slots + new ABI 0.9.0 UI slots
            bridge.SetNativeUiPictureTexture(0x1001, "Art/Icons/Test.dds", resizeToImage: true);
            Assert.Equal(1, s_mockPictureResizeFlag);

            bridge.SetNativeUiScrollRange(0x1002, 5f, 420f);
            Assert.Equal(5f, s_mockScrollMin);
            Assert.Equal(420f, s_mockScrollMax);

            bridge.UpdateNativeUiScrollContentBounds(0x1002);
            Assert.Equal(1, s_mockScrollBoundsUpdated);

            nint tabPage = bridge.AddNativeUiTab(0x1003, "Settings", iconPath: "Art/TabIcon.dds", hidden: false);
            Assert.Equal((nint)0x9001, tabPage);
            Assert.Equal("Art/TabIcon.dds", s_mockTabIcon);

            bridge.ClearNativeUiTabs(0x1003);
            Assert.Equal(1, s_mockTabsCleared);

            Assert.True(bridge.TryGetNativeUiComboBoxState(0x1004, out int cCount, out int cSel, out string? cText));
            Assert.Equal(3, cCount);
            Assert.Equal(1, cSel);
            Assert.Equal("Chaos Orb", cText);

            Assert.True(bridge.SetNativeUiLabelColor(0x1005, 0xFF8040FFu));
            Assert.Equal(0xFF8040FFu, s_mockLabelColor);
            Assert.Equal("NativeLabelText", bridge.GetNativeUiText(0x1005));
            Assert.Equal(UiControlKind.Label, bridge.ClassifyNativeUiControl(0x1005));
            Assert.True(bridge.AddNativeUiChild(0x1001, 0x1005, index: 2));

            Assert.True(bridge.CloseAllInGamePanels());
            Assert.Equal(1, s_mockCloseAllPanels);

            // Local chat & 3D audio
            bridge.AddLocalChatMessage("Welcome to LECE 1.6.0", "LECE", 0xFFAAEEFFu);
            Assert.Equal("Welcome to LECE 1.6.0", s_mockLocalChatText);
            Assert.Equal(0xFFAAEEFFu, s_mockLocalChatArgb);

            Assert.Equal(42, bridge.PlayAudio3d("Audio/Ping.ogg", 10f, 20f, 30f, 0.8f, 5f, 500f, false));
            Assert.Equal(1, s_mockAudio3dCalls);

            // Address library offsets & constants
            Assert.True(bridge.LookupOffset("items.inventory.cols", out uint offVal));
            Assert.Equal(0x148u, offVal);
            Assert.True(bridge.LookupConstant("protocol.ruleset_max_payload", out long intVal, out _, out bool isStr));
            Assert.False(isStr);
            Assert.Equal(65535L, intVal);

            // Expanded Stage 1 + Stage 2 panels
            GamePanel activePanels = bridge.GetActivePanels();
            Assert.True(activePanels.HasFlag(GamePanel.EscapeMenu));
            Assert.True(activePanels.HasFlag(GamePanel.DeathScreen));
            Assert.True(activePanels.HasFlag(GamePanel.CharacterSheet));
            Assert.True(activePanels.HasFlag(GamePanel.CurrencyExchange));
            Assert.Equal((nint)0xE5CA, bridge.GetPanelControlHandle(GamePanel.EscapeMenu));
            Assert.Equal((nint)0xDEAD, bridge.GetPanelControlHandle(GamePanel.DeathScreen));
            Assert.Equal((nint)0xC01A, bridge.GetPanelControlHandle(GamePanel.CurrencyExchange));

            // Deep item inspection (details + mods + sockets)
            ItemDetails? details = bridge.GetItemDetails(0x7001);
            Assert.NotNull(details);
            Assert.Equal("Headhunter", details.ItemName);
            Assert.Equal(20, details.Quality);
            Assert.Equal(86, details.ItemLevel);
            Assert.True(details.IsSynthesised);
            Assert.True(details.Influences.HasFlag(ItemInfluenceFlags.Shaper | ItemInfluenceFlags.SearingExarch));
            Assert.Single(details.ImplicitMods);
            Assert.Single(details.CraftedMods);
            Assert.Single(details.FracturedMods);
            Assert.Equal(3, details.Sockets.SocketCount);
            Assert.Equal(3, details.Sockets.MaxLinkCount);
            Assert.Equal("R", details.Sockets.Sockets[0].ColorCode);
            Assert.Equal("G", details.Sockets.Sockets[1].ColorCode);
            Assert.Equal("B", details.Sockets.Sockets[2].ColorCode);

            // Buffs, Player, Terrain, Passives
            IReadOnlyList<ActiveBuffInfo> buffs = bridge.GetEntityBuffs(0);
            Assert.Single(buffs);
            Assert.Equal("flask_utility_quicksilver", buffs[0].BuffId);
            Assert.True(buffs[0].IsFlask);

            PlayerIdentityInfo? pid = bridge.GetPlayerIdentity(0);
            Assert.NotNull(pid);
            Assert.Equal("ExileOne", pid.CharacterName);
            Assert.Equal("Witch", pid.ClassName);
            Assert.Equal("Necromancer", pid.AscendancyName);
            Assert.Equal(97, pid.Level);

            TerrainInfo? terrain = bridge.GetTerrainInfo();
            Assert.NotNull(terrain);
            Assert.Equal(46, terrain.Width);
            byte[]? walk = bridge.ReadTerrainWalkability(0);
            Assert.NotNull(walk);
            Assert.Equal(0x52, walk[0]);

            PassiveTreeStateInfo? pState = bridge.GetPassiveTreeState(atlasTree: true);
            Assert.NotNull(pState);
            Assert.True(pState.IsAtlasTree);
            Assert.Equal(12, pState.UnspentPoints);
            IReadOnlyList<ushort> allocNodes = bridge.GetAllocatedPassives(atlasTree: true);
            Assert.Equal(new ushort[] { 101, 202, 303 }, allocNodes);

            // Read-only Packet Observer round-trip
            ObservedPacketEventArgs? observed = null;
            using (bridge.RegisterPacketObserver(PacketObserverFlags.ServerToClientRuleset, e => observed = e))
            {
                Assert.True(s_mockPacketCb is not null);
                byte[] wire = [0xAA, 0xBB, 0xCC];
                fixed (byte* pWire = wire)
                {
                    s_mockPacketCb((int)NmPacketDir.S2c, 0x02C9, 0xA0, pWire, (uint)wire.Length, s_mockPacketUd);
                }
            }

            Assert.NotNull(observed);
            Assert.Equal(PacketDirection.ServerToClient, observed.Direction);
            Assert.Equal((ushort)0x02C9, observed.Opcode);
            Assert.Equal(0xA0u, observed.RulesetId);
            Assert.Equal(new byte[] { 0xAA, 0xBB, 0xCC }, observed.Payload.ToArray());

            // All 7 IClientRuleset callbacks including OnCreated, OnScriptEvent, OnTick
            nint createdInst = 0;
            (uint Src, string Evt)? scriptEvt = null;
            float tickDt = 0f;
            using (bridge.RegisterNativeRuleset(
                IRulesetRegistry.FirstFreeNativeRulesetId,
                _ => { }, _ => { }, _ => { }, () => { },
                inst => createdInst = inst,
                (src, ev) => scriptEvt = (src, ev),
                dt => tickDt = dt))
            {
                Assert.True(s_mockRulesetCreated is not null);
                Assert.True(s_mockRulesetScriptEvt is not null);
                Assert.True(s_mockRulesetTick is not null);
                s_mockRulesetCreated(0xAE, (void*)0x5555, s_mockRulesetUd);
                byte[] evUtf8 = "OnShrineClicked\0"u8.ToArray();
                fixed (byte* pEv = evUtf8)
                {
                    s_mockRulesetScriptEvt(0xAE, 77u, pEv, s_mockRulesetUd);
                }

                s_mockRulesetTick(0xAE, 0.033f, s_mockRulesetUd);
            }

            Assert.Equal((nint)0x5555, createdInst);
            Assert.Equal((77u, "OnShrineClicked"), scriptEvt);
            Assert.Equal(0.033f, tickDt, precision: 4);
        }
    }

    // =========================================================================
    // 3. Managed Host Services, AddressLibrary, IRawMemory, UI WrapControl, 3D Audio
    // =========================================================================

    [Fact]
    public void AddressLibraryAndRawMemoryExposeOffsetsConstantsVerifyAndGameAlloc()
    {
        using var bridge = new SimulatedNativeBridge();
        bridge.SetSimulatedOffset("items.inventory.cols", 0x148u);
        bridge.SetSimulatedIntConstant("protocol.max_payload", 65535L);
        bridge.SetSimulatedStringConstant("protocol.prefix", "##NM ");

        nint codeBuf = bridge.AllocateSimulatedMemory(16);
        bridge.WriteMemory(codeBuf, new byte[] { 0x48, 0x89, 0x5C, 0x24, 0x08 });
        bridge.RegisterSymbol(new AddressEntry(
            "test.hook_target",
            Rva: (ulong)(codeBuf - bridge.ImageBase),
            Category: "test",
            Status: "live_verified",
            ExpectedBytes: "48 89 5c 24 ??"));

        using var runtime = new ClientHostRuntime(bridge);

        Assert.True(runtime.Addresses.TryGetOffset("items.inventory.cols", out uint off));
        Assert.Equal(0x148u, off);
        Assert.True(runtime.Addresses.TryGetIntConstant("protocol.max_payload", out long maxPayload));
        Assert.Equal(65535L, maxPayload);
        Assert.True(runtime.Addresses.TryGetStringConstant("protocol.prefix", out string prefix));
        Assert.Equal("##NM ", prefix);
        Assert.True(runtime.Addresses.VerifyExpectedBytes("test.hook_target"));
        Assert.True(runtime.Addresses.VerifyExpectedBytes(codeBuf, "48 89 ?? 24 08"));
        Assert.False(runtime.Addresses.VerifyExpectedBytes(codeBuf, "90 90 90"));

        // IRawMemory GameAlloc / GameFree / InstallHookAt
        nint mem = runtime.RawMemory.GameAlloc(64, alignment: 16, tag: 0x0500);
        Assert.NotEqual(nint.Zero, mem);
        runtime.RawMemory.Write(mem, 0x12345678u);
        Assert.Equal(0x12345678u, runtime.RawMemory.Read<uint>(mem));
        runtime.RawMemory.GameFree(mem);

        using (IDisposable hook = runtime.RawMemory.InstallHookAt(codeBuf, "48 89 5c 24 ??", 0xCAFE, out nint tramp))
        {
            Assert.Equal(codeBuf, tramp);
            Assert.Equal(1, bridge.ActiveHookCount);
        }

        Assert.Equal(0, bridge.ActiveHookCount);
    }

    [Fact]
    public void UiWrapControlClassifiesVtableAndSupportsTextColorAndAddChild()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var runtime = new ClientHostRuntime(bridge);

        SimulatedNativeBridge.SimulatedNativeUiControl stockRoot = bridge.RegisterSimulatedStockControl("root_frame");
        stockRoot.ControlKind = UiControlKind.Frame;
        SimulatedNativeBridge.SimulatedNativeUiControl stockLabel = bridge.RegisterSimulatedStockControl("title_lbl", stockRoot.Handle);
        stockLabel.ControlKind = UiControlKind.Label;
        stockLabel.Text = "Stock Title";
        SimulatedNativeBridge.SimulatedNativeUiControl stockBtn = bridge.RegisterSimulatedStockControl("ok_btn", stockRoot.Handle);
        stockBtn.ControlKind = UiControlKind.Button;
        stockBtn.Text = "Accept";
        SimulatedNativeBridge.SimulatedNativeUiControl stockCombo = bridge.RegisterSimulatedStockControl("league_dd", stockRoot.Handle);
        stockCombo.ControlKind = UiControlKind.ComboBox;

        IUiControl? wrappedLabel = runtime.Ui.WrapControl(stockLabel.Handle);
        ILabel label = Assert.IsAssignableFrom<ILabel>(wrappedLabel);
        Assert.Equal("Stock Title", label.Text);
        label.ForegroundColor = "rgb(255, 128, 64)";
        Assert.Equal(0xFF8040FFu, stockLabel.LabelColorRgba);

        IButton button = Assert.IsAssignableFrom<IButton>(runtime.Ui.WrapControl(stockBtn.Handle));
        Assert.Equal("Accept", button.Text);

        Assert.IsAssignableFrom<IComboBox>(runtime.Ui.WrapControl(stockCombo.Handle));

        // AddChild reparents native handle
        IUiControl wrappedRoot = Assert.IsAssignableFrom<IUiControl>(runtime.Ui.WrapControl(stockRoot.Handle));
        SimulatedNativeBridge.SimulatedNativeUiControl orphan = bridge.RegisterSimulatedStockControl("orphan_lbl");
        orphan.ControlKind = UiControlKind.Label;
        IUiControl wrappedOrphan = Assert.IsAssignableFrom<IUiControl>(runtime.Ui.WrapControl(orphan.Handle));
        wrappedRoot.AddChild(wrappedOrphan, index: 0);
        Assert.Equal(stockRoot.Handle, orphan.ParentHandle);
    }

    [Fact]
    public void Audio3dUpdatesOrthogonalListenerAndCameraScreenToWorldRaycastsAccurately()
    {
        using var bridge = new SimulatedNativeBridge();
        // Build an exact perspective ViewProjection matrix looking from (0, -200, 200) at (0, 0, 0) with world up (0, 0, 1)
        var eye = new Vector3(0f, -200f, 200f);
        var target = new Vector3(0f, 0f, 0f);
        Matrix4x4 view = Matrix4x4.CreateLookAtLeftHanded(eye, target, Vector3.UnitZ);
        Matrix4x4 proj = Matrix4x4.CreatePerspectiveFieldOfViewLeftHanded(MathF.PI / 4f, 16f / 9f, 1f, 2000f);
        Matrix4x4 vp = view * proj;
        float[] vpArr =
        [
            vp.M11, vp.M12, vp.M13, vp.M14,
            vp.M21, vp.M22, vp.M23, vp.M24,
            vp.M31, vp.M32, vp.M33, vp.M34,
            vp.M41, vp.M42, vp.M43, vp.M44,
        ];
        bridge.SimulatedCameraState = new CameraState(
            IsValid: true,
            Position: new WorldPosition3D(eye.X, eye.Y, eye.Z),
            Target: new WorldPosition3D(target.X, target.Y, target.Z),
            Zoom: 1f,
            ZoomOverride: -1f,
            ZoomTarget: 1f,
            Fov: MathF.PI / 4f,
            ViewportWidth: 1920f,
            ViewportHeight: 1080f,
            ViewProjectionMatrix: vpArr);

        using var runtime = new ClientHostRuntime(bridge);

        // 3D spatial audio + orthogonal listener check on TickFrame
        AudioChannelHandle ch = runtime.Audio.PlaySoundAtPosition("Audio/Portal.ogg", 100f, 0f, 0f, volume: 1f, maxDistance: 1000f, loop: true);
        Assert.True(ch.IsValid);
        runtime.TickFrame();
        Assert.NotNull(bridge.LastAudioListener3d);
        var l = bridge.LastAudioListener3d.Value;
        float dot = (l.FwdX * l.UpX) + (l.FwdY * l.UpY) + (l.FwdZ * l.UpZ);
        Assert.InRange(MathF.Abs(dot), 0f, 1e-4f);

        // ScreenToWorld raycast of exact viewport center hits camera target (0, 0, 0)
        Assert.True(runtime.Camera.TryScreenToWorld(960f, 540f, out WorldPosition3D hitPos, out int gx, out int gy));
        Assert.InRange(hitPos.X, -0.5f, 0.5f);
        Assert.InRange(hitPos.Y, -0.5f, 0.5f);
        Assert.InRange(hitPos.Z, -0.5f, 0.5f);
        Assert.Equal(0, gx);
        Assert.Equal(0, gy);

        // Infinite reversed-Z projection ([1, 0], where ndcZ = 0 maps to infinity with W == 0):
        // Left-handed infinite reversed-Z: z_clip = near, w_clip = z_view => ndcZ = near / z_view.
        float f = 1f / MathF.Tan(MathF.PI / 8f);
        float near = 10f;
        var infRevZProj = new Matrix4x4(
            f / (16f / 9f), 0f, 0f, 0f,
            0f, f, 0f, 0f,
            0f, 0f, 0f, 1f,
            0f, 0f, near, 0f);
        Matrix4x4 revVp = view * infRevZProj;
        bridge.SimulatedCameraState = bridge.SimulatedCameraState with
        {
            ViewProjectionMatrix =
            [
                revVp.M11, revVp.M12, revVp.M13, revVp.M14,
                revVp.M21, revVp.M22, revVp.M23, revVp.M24,
                revVp.M31, revVp.M32, revVp.M33, revVp.M34,
                revVp.M41, revVp.M42, revVp.M43, revVp.M44,
            ],
        };

        Assert.True(runtime.Camera.TryScreenToWorld(960f, 540f, out WorldPosition3D revHit, out int revGx, out int revGy));
        Assert.InRange(revHit.X, -0.5f, 0.5f);
        Assert.InRange(revHit.Y, -0.5f, 0.5f);
        Assert.InRange(revHit.Z, -0.5f, 0.5f);
        Assert.Equal(0, revGx);
        Assert.Equal(0, revGy);

        // Ray angled above the horizon intersects planeZ=0 behind the camera -> must return false.
        Assert.False(runtime.Camera.TryScreenToWorld(960f, -5000f, out _, out _, out _));

        // Extended camera overrides
        runtime.Camera.SetOverrides(new CameraOverrides(ZRotationRadians: 0.75f, OffsetX: 10f, DisableShake: true));
        Assert.Equal(0.75f, bridge.LastCameraOverrides?.ZRotationRadians);
        Assert.Equal(true, bridge.LastCameraOverrides?.DisableShake);
    }

    [Fact]
    public void KeepStockFogCombinesWithTheOverridesOfOtherMods()
    {
        using var bridge = new SimulatedNativeBridge();
        using var camera = new CameraService(bridge);
        var fog = new CameraOverrides { KeepStockFog = true };

        camera.SetOverridesForOwner("zoom", fog);
        Assert.Equal(fog, bridge.LastCameraOverrides);

        // A later override keeps the fog, and a later fog keeps the override.
        camera.SetOverridesForOwner("tilt", new CameraOverrides(ZRotationRadians: 0.5f));
        Assert.Equal(new CameraOverrides(ZRotationRadians: 0.5f) { KeepStockFog = true }, bridge.LastCameraOverrides);
        camera.SetOverridesForOwner("zoom", fog);
        Assert.Equal(new CameraOverrides(ZRotationRadians: 0.5f) { KeepStockFog = true }, bridge.LastCameraOverrides);

        // The shim would refuse the whole override for one value that is not finite.
        CameraOverrides? before = bridge.LastCameraOverrides;
        foreach (CameraOverrides broken in new CameraOverrides[]
        {
            new(ZRotationRadians: float.NaN), new(OffsetX: float.NaN),
            new(OffsetY: float.PositiveInfinity), new(OffsetZ: float.NegativeInfinity),
        })
        {
            camera.SetOverridesForOwner("broken", broken);
            Assert.Equal(before, bridge.LastCameraOverrides);
        }

        camera.ClearOverridesForOwner("zoom");
        Assert.Equal(new CameraOverrides(ZRotationRadians: 0.5f), bridge.LastCameraOverrides);
        camera.ClearOverridesForOwner("tilt");
        Assert.Null(bridge.LastCameraOverrides);
    }

    [Fact]
    public void GameStateServicesExposeInventoryBuffsPlayerTerrainPassivesStatsBuiltinsAndPacketObserver()
    {
        using var bridge = new SimulatedNativeBridge();
        bridge.SetSimulatedInventory(
            new InventoryInfo(1, 0, 12, 5, 1),
            [new HoveredItemInfo(0x5001, 0, 44, 1, 2, 3, 2, 3, "Metadata/Items/Armours/BodyArmours/BodyInt1", "Simple Robe", 1, 1, ItemRarity.Unique, true, false, 84, 24)]);
        bridge.SetSimulatedItemDetails(0x5001, new ItemDetails
        {
            EntityHandle = 0x5001,
            ItemName = "Tabula Rasa",
            Quality = 20,
            ItemLevel = 84,
            Rarity = ItemRarity.Unique,
            IsIdentified = true,
            Sockets = new ItemSocketsInfo(6, [6], [
                new ItemSocketInfo(0, 0, ItemSocketColor.White),
                new ItemSocketInfo(1, 0, ItemSocketColor.White),
                new ItemSocketInfo(2, 0, ItemSocketColor.White),
                new ItemSocketInfo(3, 0, ItemSocketColor.White),
                new ItemSocketInfo(4, 0, ItemSocketColor.White),
                new ItemSocketInfo(5, 0, ItemSocketColor.White),
            ]),
        });
        bridge.SetSimulatedStashTabs(StashMode.Personal, [new StashTabInfo(0, 900, StashTabType.Currency, "Currency")]);
        bridge.SetSimulatedStashTabs(StashMode.Guild, [new StashTabInfo(0, 901, StashTabType.Normal, "Guild Dump", IsGuild: true)]);
        bridge.SetSimulatedEntityBuffs(0, [new ActiveBuffInfo("grace_aura", "Grace", 0, 0f, 0f, 1f, 100u, 1, 7, 12, 0, false, false, false, false)]);
        bridge.SetSimulatedPlayerIdentity(0, new PlayerIdentityInfo(100u, "ShadowRunner", 6, "Shadow", 2, "Trickster", 95, 2900000000u, false, 777u));
        bridge.SetSimulatedActor(
            100u,
            new ActorStateInfo(100u, 12u, 10u, 0x82, 0x08, 4096, 1, 0, 505u, 40, 50, 0, 1, 1),
            [new ActorSkillInfo(4096, 1, "frostblink", 3000, 2200, 1, 0, 0f, 2.2f, 0, 0, false, false)],
            [new DeployedObjectInfo(888u, 4096u, 5)]);
        bridge.SetSimulatedTerrain(
            new TerrainInfo(1, 1, 4, 2, 2, 4, 4, 10, 0x12345678u),
            layer0: [0x51, 0x30, 0x24, 0x00],
            minimapIcons: [new MinimapIconInfo(200u, "Waypoint", 100f, 200f, 9, 18, 12, 24, false, false)],
            heightResolver: (_, _, _) => (true, 42.5f));
        bridge.SetSimulatedPassiveTree(false, new PassiveTreeStateInfo(false, 2, 0, 3, 2, 1, 8, 6, 0, 6, 2, 95), [1001, 2002]);
        bridge.SetSimulatedStockGealBuiltins(["PlayEffect", "SetAnimation", "SpawnMonster"]);
        bridge.SetSimulatedInstalledFilters([new ItemFilterEntry(0, "NeverSink Strict", "NeverSink.filter", 1, true, false)]);

        using var runtime = new ClientHostRuntime(bridge);

        // Inventory & Stash
        InventorySnapshot? inv = runtime.Inventory.GetInventory(1);
        Assert.NotNull(inv);
        Assert.Single(inv.Items);
        ItemDetails? det = runtime.Inventory.GetItemDetails(1, 44);
        Assert.NotNull(det);
        Assert.Equal("Tabula Rasa", det.ItemName);
        Assert.Equal(6, det.Sockets.MaxLinkCount);
        Assert.Equal(2, runtime.Inventory.GetStashTabs(includeGuild: true).Count);
        Assert.True(runtime.Inventory.SelectStashTab(0, StashMode.Guild));
        Assert.Equal((StashMode.Guild, 0), bridge.LastSelectedStashTab);

        // Buffs & events
        Assert.True(runtime.Buffs.HasBuff("grace_aura"));
        BuffChangedEventArgs? buffEvt = null;
        runtime.Buffs.BuffAdded += e => buffEvt = e;
        bridge.SimulateBuffEvent(100u, 9, isAdded: true, new ActiveBuffInfo("onslaught", "Onslaught", 1, 4f, 4f, 1f, 100u, 1, 9, 0, 0, false, false, false, true));
        Assert.Equal("onslaught", buffEvt?.Buff?.BuffId);

        // Player & Actor/Skills & lifecycle
        PlayerIdentityInfo? pid = runtime.Player.GetIdentity();
        Assert.Equal("Trickster", pid?.AscendancyName);
        ActorSkillsSnapshot? actor = runtime.Player.GetActorSkills(100u);
        Assert.NotNull(actor);
        Assert.True(actor.State.IsMoving);
        Assert.True(actor.State.CanDetonateMines);
        Assert.Single(actor.Skills);
        Assert.Single(actor.DeployedObjects);

        PlayerDiedEventArgs? diedEvt = null;
        PlayerLevelUpEventArgs? lvlEvt = null;
        runtime.Player.PlayerDied += e => diedEvt = e;
        runtime.Player.LevelUp += e => lvlEvt = e;
        bridge.SimulatePlayerLifecycle((int)NmPlayerLifecycleEvent.Died, 100u, 505u, 0u);
        bridge.SimulatePlayerLifecycle((int)NmPlayerLifecycleEvent.LevelUp, 100u, 96u, 95u);
        Assert.Equal(100u, diedEvt?.EntityId);
        Assert.Equal(505u, diedEvt?.KillerEntityId);
        Assert.Equal(96, lvlEvt?.NewLevel);

        // Terrain nibble walkability & minimap icons
        TerrainGridSnapshot? grid = runtime.Terrain.GetTerrainGrid();
        Assert.NotNull(grid);
        Assert.Equal((byte)1, grid.GetWalkabilityNibble(0, 0));
        Assert.Equal((byte)5, grid.GetWalkabilityNibble(1, 0));
        Assert.Equal((byte)0, grid.GetWalkabilityNibble(2, 0));
        Assert.Equal((byte)3, grid.GetWalkabilityNibble(3, 0));
        Assert.Equal((byte)4, runtime.Terrain.GetWalkability(0, 1));
        Assert.True(runtime.Terrain.TryGetHeight(10f, 20f, out float h));
        Assert.Equal(42.5f, h);
        Assert.Single(grid.MinimapIcons);

        // Passive tree
        Assert.True(runtime.PassiveTree.IsNodeAllocated(2002));
        Assert.False(runtime.PassiveTree.IsNodeAllocated(9999));
        Assert.True(runtime.PassiveTree.SetSearchText("maximum life", atlasTree: false));
        Assert.Equal((false, "maximum life"), bridge.LastPassiveSearchText);

        // Live stats callback
        int? observedStatVal = null;
        using (runtime.Stats.OnStatChanged(100u, 42, v => observedStatVal = v))
        {
            bridge.SimulateStatChanged(100u, 42, 1337);
        }

        Assert.Equal(1337, observedStatVal);

        // Stock GEAL builtins & ItemFilter listing/selecting
        Assert.Contains("SpawnMonster", runtime.Scripts.GetStockBuiltins());
        Assert.Contains("SpawnMonster", runtime.Scripts.GetRegisteredBuiltins());
        Assert.Single(runtime.ItemFilter.ListInstalledFilters());
        Assert.True(runtime.ItemFilter.SelectFilter("NeverSink Strict"));

        // Read-only Packet Observer
        var observedOps = new List<ushort>();
        using (runtime.PacketObserver.ObserveServerPackets(0x0123, e => observedOps.Add(e.Opcode)))
        {
            bridge.SimulateObservedPacket(PacketDirection.ServerToClient, 0x0123, new byte[] { 1, 2 });
            bridge.SimulateObservedPacket(PacketDirection.ServerToClient, 0x0124, new byte[] { 3, 4 });
        }

        Assert.Equal(new ushort[] { 0x0123 }, observedOps);
    }

    // =========================================================================
    // 4. Stage 2 Tier 1 ServerBridge Wire Parity Round-Trips
    // =========================================================================

    [Fact]
    public void ServerBridgeTier1HandlerHandlesAllStage2GameStateAndPhase5Messages()
    {
        using var bridge = new SimulatedNativeBridge();
        bridge.SetSimulatedLocalPlayer(new WorldEntitySnapshot(
            100u, 0x100, WorldEntityKind.Player | WorldEntityKind.LocalPlayer | WorldEntityKind.Alive,
            "Metadata/Characters/Witch/Witch", 10, 20, new WorldPosition3D(108.7f, 217.4f, 0f), 1000, 1000));
        bridge.SetSimulatedInventory(
            new InventoryInfo(1, 0, 12, 5, 1),
            [new HoveredItemInfo(0x5001, 0, 77, 1, 0, 0, 1, 1, "Metadata/Items/Currency/CurrencyRerollRare", "Chaos Orb", 10, 20, ItemRarity.Normal, true, false)]);
        bridge.SetSimulatedItemDetails(0x5001, new ItemDetails { EntityHandle = 0x5001, ItemName = "", Quality = 0, BaseName = "Chaos Orb" });
        bridge.SetSimulatedStashTabs(StashMode.Personal, [new StashTabInfo(0, 11, StashTabType.Currency, "Currency")]);
        bridge.SetSimulatedEntityBuffs(0, [new ActiveBuffInfo("haste", "Haste", 0, 0f, 0f, 1f, 100u, 1, 1, 2, 0, false, false, false, false)]);
        bridge.SetSimulatedPlayerIdentity(0, new PlayerIdentityInfo(100u, "ArcWitch", 3, "Witch", 2, "Elementalist", 90, 1000u, false, 55u));
        bridge.SetSimulatedActor(100u, new ActorStateInfo(100u, 7u, 0u, 0x02, 0, 123, 1, 0, 0, 0, 0, 0, 1, 0),
            [new ActorSkillInfo(123, 1, "arc", 0, 0, 1, 0, 0f, 0f, 0, 0, false, false)]);
        bridge.SetSimulatedTerrain(new TerrainInfo(1, 1, 2, 2, 1, 2, 2, 10, 0xCAFEu), [0x11, 0x11]);
        bridge.SetSimulatedPassiveTree(false, new PassiveTreeStateInfo(false, 2, 0, 4, 0, 0, 0, 0, 0, 3, 2, 90), [10, 20]);
        bridge.SetSimulatedInstalledFilters([new ItemFilterEntry(0, "UberStrict", "uber.filter", 1, true, false)]);

        using var runtime = new ClientHostRuntime(bridge, new ClientHostOptions { AutoMountMergedCache = false });
        var captured = new Dictionary<string, string>(StringComparer.Ordinal);
        bridge.OnOutgoingRulesetPacket = (_, payload) =>
        {
            ModEnvelope env = MessageCodec.DecodeEnvelope(payload.Span);
            captured[env.MessageType] = env.PayloadJson;
        };

        void SendToClient(string msgType, string json)
        {
            byte[] frame = MessageCodec.EncodeEnvelope(new ModEnvelope(MessageCodec.SystemChannel, msgType, json));
            bridge.SimulateIncomingRulesetPacket(IRulesetRegistry.DefaultHostChannelRulesetId, frame);
            runtime.TickFrame();
        }

        SendToClient("Tier1QueryInventoryItems", """{"requestId":"r1","inventoryId":1}""");
        SendToClient("Tier1QueryStashTabs", """{"requestId":"r2","includeGuild":false}""");
        SendToClient("Tier1SelectStashTab", """{"requestId":"r3","tabIndex":0,"isGuild":false}""");
        SendToClient("Tier1QueryItemDetails", """{"requestId":"r4","inventoryId":1,"itemId":77}""");
        SendToClient("Tier1QueryEntityBuffs", """{"requestId":"r5","entityId":0}""");
        SendToClient("Tier1QueryPlayerIdentity", """{"requestId":"r6","entityId":0}""");
        SendToClient("Tier1QueryActorSkills", """{"requestId":"r7","entityId":0}""");
        SendToClient("Tier1QueryTerrainGrid", """{"requestId":"r8","includeMinimapIcons":true}""");
        SendToClient("Tier1QueryAllocatedPassives", """{"requestId":"r9","atlasTree":false}""");
        SendToClient("Tier1QueryHoveredWorldEntity", """{"requestId":"r10"}""");
        SendToClient("Tier1CloseAllPanels", """{}""");
        SendToClient("Tier1ListItemFilters", """{"requestId":"r11"}""");
        SendToClient("Tier1SelectItemFilter", """{"requestId":"r12","filterNameOrPath":"UberStrict"}""");
        SendToClient("Tier1SetCameraRotation", """{"zRotationRadians":0.5,"offsetX":12.0}""");
        SendToClient("Tier1ScreenToWorld", """{"requestId":"r13","screenX":960,"screenY":540}""");

        Assert.Contains("Tier1InventoryItemsResponse", captured.Keys);
        Assert.Contains("Chaos Orb", captured["Tier1InventoryItemsResponse"]);
        Assert.Contains("Tier1StashTabsResponse", captured.Keys);
        Assert.Contains("Tier1SelectStashTabResponse", captured.Keys);
        Assert.Contains("Tier1ItemDetailsResponse", captured.Keys);
        Assert.Contains("Tier1EntityBuffsResponse", captured.Keys);
        Assert.Contains("haste", captured["Tier1EntityBuffsResponse"]);
        Assert.Contains("Tier1PlayerIdentityResponse", captured.Keys);
        Assert.Contains("ArcWitch", captured["Tier1PlayerIdentityResponse"]);
        Assert.Contains("Tier1ActorSkillsResponse", captured.Keys);
        Assert.Contains("Tier1TerrainGridResponse", captured.Keys);
        Assert.Contains("Tier1AllocatedPassivesResponse", captured.Keys);
        Assert.Contains("Tier1HoveredWorldEntityResponse", captured.Keys);
        Assert.Contains("Tier1ListItemFiltersResponse", captured.Keys);
        Assert.Contains("UberStrict", captured["Tier1ListItemFiltersResponse"]);
        Assert.Contains("Tier1SelectItemFilterResponse", captured.Keys);
        Assert.Contains("Tier1ScreenToWorldResponse", captured.Keys);
        Assert.Equal(1, bridge.CloseAllPanelsCallCount);
        Assert.Equal(0.5f, bridge.LastCameraOverrides?.ZRotationRadians);

        // Lifecycle opt-in subscriptions + disconnect cleanup
        SendToClient("Tier1SetPlayerLifecycleSubscription", """{"enabled":true}""");
        SendToClient("Tier1SetEntityLifecycleSubscription", """{"enabled":true}""");
        Assert.True(runtime.Tier1Handler.IsPlayerLifecycleSubscriptionActive);
        Assert.True(runtime.Tier1Handler.IsEntityLifecycleSubscriptionActive);

        bridge.SimulatePlayerLifecycle((int)NmPlayerLifecycleEvent.Died, 100u, 0u, 0u);
        bridge.SimulateEntityLifecycle(333u, isSpawned: false, new WorldEntitySnapshot(333u, 0, WorldEntityKind.Monster, "Metadata/Monsters/Boss", 1, 1, default));
        Assert.Contains("Tier1PlayerDied", captured.Keys);
        Assert.Contains("Tier1EntityRemoved", captured.Keys);

        runtime.Tier1Handler.HandleDisconnected();
        runtime.TickFrame();
        Assert.False(runtime.Tier1Handler.IsPlayerLifecycleSubscriptionActive);
        Assert.False(runtime.Tier1Handler.IsEntityLifecycleSubscriptionActive);
        Assert.Null(bridge.LastCameraOverrides);
    }

    // =========================================================================
    // 5. Collectible ALC Zero-Pinning Test Across Stage 2 Services
    // =========================================================================

    [Fact]
    public async Task CollectibleModUsingStage2ServicesUnloadsCleanlyWithoutPinning()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"lece-160-s2-alc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            string modDir = Path.Combine(tempRoot, "stage2_probe");
            Directory.CreateDirectory(modDir);
            string dllPath = Path.Combine(modDir, "Stage2Probe.dll");
            BuildStage2ProbeModAssembly(dllPath);
            File.WriteAllText(Path.Combine(modDir, "mod.json"), """
                {
                  "id": "stage2_probe",
                  "name": "Stage 2 Probe",
                  "version": "1.0.0",
                  "sdkVersionRange": ">=1.6.0 <2.0.0",
                  "assembly": "Stage2Probe.dll"
                }
                """);

            using var bridge = new SimulatedNativeBridge();
            using var runtime = new ClientHostRuntime(bridge, new ClientHostOptions
            {
                ModsRootDirectory = tempRoot,
                ShadowCopyRoot = Path.Combine(tempRoot, ".shadow"),
                AutoMountMergedCache = false,
            });

            ModUnloadResult unloaded = await LoadExerciseAndUnloadStage2ModAsync(runtime, bridge, modDir);
            Assert.True(unloaded.WasLoaded);
            Assert.True(unloaded.UnloadedCleanly, $"Collectible AssemblyLoadContext was pinned after {unloaded.GcPasses} GC passes.");
            Assert.Null(bridge.LastCameraOverrides);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<ModUnloadResult> LoadExerciseAndUnloadStage2ModAsync(ClientHostRuntime runtime, SimulatedNativeBridge bridge, string modDir)
    {
        LoadAndExerciseStage2Mod(runtime, bridge, modDir);
        return await runtime.Loader.UnloadModAsync("stage2_probe", maxGcPasses: 12);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void LoadAndExerciseStage2Mod(ClientHostRuntime runtime, SimulatedNativeBridge bridge, string modDir)
    {
        LoadedClientMod loaded = runtime.Loader.LoadModFromDirectory(modDir);
        Assert.Equal("stage2_probe", loaded.Manifest.Id);
        Assert.NotNull(bridge.LastCameraOverrides);

        // Fire events while mod is loaded
        bridge.SimulateBuffEvent(100u, 1, true, new ActiveBuffInfo("test", "Test", 1, 1f, 1f, 1f, 100u, 1, 1, 0, 0, false, false, false, false));
        bridge.SimulatePlayerLifecycle((int)NmPlayerLifecycleEvent.LevelUp, 100u, 50u, 49u);
        bridge.SimulateEntityLifecycle(55u, true, new WorldEntitySnapshot(55u, 0, WorldEntityKind.Monster, "Metadata/Monsters/M", 1, 1, default));
        bridge.SimulateStatChanged(100u, 1, 99);
        bridge.SimulateObservedPacket(PacketDirection.ServerToClient, 0x0044, new byte[] { 1 });
    }

    private static void BuildStage2ProbeModAssembly(string outputPath)
    {
        var asmName = new AssemblyName("Stage2Probe");
        PersistedAssemblyBuilder ab = new(asmName, typeof(object).Assembly);
        ModuleBuilder mb = ab.DefineDynamicModule("Stage2Probe.dll");
        TypeBuilder tb = mb.DefineType("Stage2ProbeMod", TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class);
        tb.AddInterfaceImplementation(typeof(IClientMod));

        // Private callback methods on the collectible mod type to verify subscriptions don't pin the ALC after unload!
        MethodBuilder onBuff = tb.DefineMethod("OnBuff", MethodAttributes.Private, typeof(void), [typeof(BuffChangedEventArgs)]);
        onBuff.GetILGenerator().Emit(OpCodes.Ret);

        MethodBuilder onLvl = tb.DefineMethod("OnLevelUp", MethodAttributes.Private, typeof(void), [typeof(PlayerLevelUpEventArgs)]);
        onLvl.GetILGenerator().Emit(OpCodes.Ret);

        MethodBuilder onSpawn = tb.DefineMethod("OnSpawn", MethodAttributes.Private, typeof(void), [typeof(EntityLifecycleEventArgs)]);
        onSpawn.GetILGenerator().Emit(OpCodes.Ret);

        MethodBuilder onStat = tb.DefineMethod("OnStat", MethodAttributes.Private, typeof(void), [typeof(int)]);
        onStat.GetILGenerator().Emit(OpCodes.Ret);

        MethodBuilder onPkt = tb.DefineMethod("OnPkt", MethodAttributes.Private, typeof(void), [typeof(ObservedPacketEventArgs)]);
        onPkt.GetILGenerator().Emit(OpCodes.Ret);

        MethodBuilder load = tb.DefineMethod(nameof(IClientMod.Load), MethodAttributes.Public | MethodAttributes.Virtual, typeof(void), [typeof(IClientContext)]);
        ILGenerator il = load.GetILGenerator();

        // ctx.Game.Camera.SetOverrides(new CameraOverrides(0.25f, null, null, null, true))
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, typeof(IClientContext).GetProperty(nameof(IClientContext.Game))!.GetMethod!);
        il.Emit(OpCodes.Callvirt, typeof(IGameServices).GetProperty(nameof(IGameServices.Camera))!.GetMethod!);
        il.Emit(OpCodes.Ldc_R4, 0.25f);
        il.Emit(OpCodes.Newobj, typeof(float?).GetConstructor([typeof(float)])!);
        LocalBuilder nullF = il.DeclareLocal(typeof(float?));
        il.Emit(OpCodes.Ldloca, nullF);
        il.Emit(OpCodes.Initobj, typeof(float?));
        il.Emit(OpCodes.Ldloc, nullF);
        il.Emit(OpCodes.Ldloc, nullF);
        il.Emit(OpCodes.Ldloc, nullF);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Newobj, typeof(bool?).GetConstructor([typeof(bool)])!);
        il.Emit(OpCodes.Newobj, typeof(CameraOverrides).GetConstructors()[0]);
        il.Emit(OpCodes.Callvirt, typeof(ICameraService).GetMethod(nameof(ICameraService.SetOverrides))!);

        // ctx.Game.Buffs.BuffAdded += this.OnBuff
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, typeof(IClientContext).GetProperty(nameof(IClientContext.Game))!.GetMethod!);
        il.Emit(OpCodes.Callvirt, typeof(IGameServices).GetProperty(nameof(IGameServices.Buffs))!.GetMethod!);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldftn, onBuff);
        il.Emit(OpCodes.Newobj, typeof(Action<BuffChangedEventArgs>).GetConstructor([typeof(object), typeof(nint)])!);
        il.Emit(OpCodes.Callvirt, typeof(IBuffsService).GetEvent(nameof(IBuffsService.BuffAdded))!.AddMethod!);

        // ctx.Game.Player.LevelUp += this.OnLevelUp
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, typeof(IClientContext).GetProperty(nameof(IClientContext.Game))!.GetMethod!);
        il.Emit(OpCodes.Callvirt, typeof(IGameServices).GetProperty(nameof(IGameServices.Player))!.GetMethod!);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldftn, onLvl);
        il.Emit(OpCodes.Newobj, typeof(Action<PlayerLevelUpEventArgs>).GetConstructor([typeof(object), typeof(nint)])!);
        il.Emit(OpCodes.Callvirt, typeof(IPlayerService).GetEvent(nameof(IPlayerService.LevelUp))!.AddMethod!);

        // ctx.Game.World.EntitySpawned += this.OnSpawn
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, typeof(IClientContext).GetProperty(nameof(IClientContext.Game))!.GetMethod!);
        il.Emit(OpCodes.Callvirt, typeof(IGameServices).GetProperty(nameof(IGameServices.World))!.GetMethod!);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldftn, onSpawn);
        il.Emit(OpCodes.Newobj, typeof(Action<EntityLifecycleEventArgs>).GetConstructor([typeof(object), typeof(nint)])!);
        il.Emit(OpCodes.Callvirt, typeof(IWorldService).GetEvent(nameof(IWorldService.EntitySpawned))!.AddMethod!);

        // ctx.Game.Stats.OnStatChanged(100u, 1, this.OnStat)
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, typeof(IClientContext).GetProperty(nameof(IClientContext.Game))!.GetMethod!);
        il.Emit(OpCodes.Callvirt, typeof(IGameServices).GetProperty(nameof(IGameServices.Stats))!.GetMethod!);
        il.Emit(OpCodes.Ldc_I4, 100);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldftn, onStat);
        il.Emit(OpCodes.Newobj, typeof(Action<int>).GetConstructor([typeof(object), typeof(nint)])!);
        il.Emit(OpCodes.Callvirt, typeof(IStatsService).GetMethod(nameof(IStatsService.OnStatChanged), [typeof(uint), typeof(int), typeof(Action<int>)])!);
        il.Emit(OpCodes.Pop);

        // ctx.Game.PacketObserver.ObservePackets(PacketObserverFlags.All, this.OnPkt)
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, typeof(IClientContext).GetProperty(nameof(IClientContext.Game))!.GetMethod!);
        il.Emit(OpCodes.Callvirt, typeof(IGameServices).GetProperty(nameof(IGameServices.PacketObserver))!.GetMethod!);
        il.Emit(OpCodes.Ldc_I4, (int)PacketObserverFlags.All);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldftn, onPkt);
        il.Emit(OpCodes.Newobj, typeof(Action<ObservedPacketEventArgs>).GetConstructor([typeof(object), typeof(nint)])!);
        il.Emit(OpCodes.Callvirt, typeof(IPacketObserverService).GetMethod(nameof(IPacketObserverService.ObservePackets))!);
        il.Emit(OpCodes.Pop);

        il.Emit(OpCodes.Ret);

        tb.CreateType();
        ab.Save(outputPath);
    }

    // =========================================================================
    // Unmanaged Mock Callbacks for NativeShimBridge ABI 0.9.0 Tests
    // =========================================================================

    private static unsafe void CopyUtf8(byte* dst, int cap, string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        int len = Math.Min(bytes.Length, cap - 1);
        for (int i = 0; i < len; i++) dst[i] = bytes[i];
        dst[len] = 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockGetHostInfo(NmHostInfo* outInfo)
    {
        outInfo->StructSize = (uint)sizeof(NmHostInfo);
        outInfo->AbiVersion = NativeShimConstants.AbiVersion;
        outInfo->BuildId = NmBuildId.Build3293d328228;
        outInfo->ImageBase = NativeShimConstants.NominalImageBase;
        CopyUtf8(outInfo->BuildVersion, 16, "3.29.3d");
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockUiPictureSetTextureEx(void* ctrl, byte* path, int resizeToImage)
    {
        s_mockPictureResizeFlag = resizeToImage;
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockUiScrollableSetRange(void* ctrl, float minOff, float maxOff)
    {
        s_mockScrollMin = minOff;
        s_mockScrollMax = maxOff;
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockUiScrollableUpdateBounds(void* ctrl)
    {
        s_mockScrollBoundsUpdated++;
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockUiTabContainerAddTabEx(void* ctrl, byte* label, byte* iconPath, uint style, int hidden, void** outPage)
    {
        s_mockTabIcon = iconPath is not null ? Marshal.PtrToStringUTF8((nint)iconPath) : null;
        *outPage = (void*)0x9001;
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockUiTabContainerClearTabs(void* ctrl)
    {
        s_mockTabsCleared++;
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockUiComboGetCount(void* ctrl, uint* outCount) { *outCount = 3; return NmStatus.Ok; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockUiComboGetSelected(void* ctrl, int* outIdx) { *outIdx = 1; return NmStatus.Ok; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockUiComboGetSelectedText(void* ctrl, byte* buf, nuint cap, nuint* outLen)
    {
        byte[] text = "Chaos Orb"u8.ToArray();
        *outLen = (nuint)text.Length;
        if (buf is null || cap <= (nuint)text.Length) return NmStatus.ErrBufferTooSmall;
        for (int i = 0; i < text.Length; i++) buf[i] = text[i];
        buf[text.Length] = 0;
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockUiLabelSetColor(void* ctrl, uint rgba)
    {
        s_mockLabelColor = rgba;
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockUiGetText(void* ctrl, byte* buf, nuint cap, nuint* outLen)
    {
        byte[] text = "NativeLabelText"u8.ToArray();
        *outLen = (nuint)text.Length;
        if (buf is null || cap <= (nuint)text.Length) return NmStatus.ErrBufferTooSmall;
        for (int i = 0; i < text.Length; i++) buf[i] = text[i];
        buf[text.Length] = 0;
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockUiClassifyControl(void* ctrl, int* outKind)
    {
        *outKind = (int)NmUiControlKind.Label;
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockUiAddChild(void* parent, void* child, int index) => NmStatus.Ok;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static NmStatus MockUiCloseAllPanels() { s_mockCloseAllPanels++; return NmStatus.Ok; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockAudioPlayOgg3d(byte* path, float x, float y, float z, float vol, float minD, float maxD, int loop, int* outHandle)
    {
        s_mockAudio3dCalls++;
        *outHandle = 42;
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockChatAddLocal(byte* sender, byte* text, uint argb)
    {
        s_mockLocalChatText = text is not null ? Marshal.PtrToStringUTF8((nint)text) : null;
        s_mockLocalChatArgb = argb;
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockLookupOffset(byte* name, uint* outOffset)
    {
        string key = Marshal.PtrToStringUTF8((nint)name) ?? string.Empty;
        if (key == "items.inventory.cols") { *outOffset = 0x148u; return NmStatus.Ok; }
        return NmStatus.ErrNotFound;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockLookupConstant(byte* name, long* outInt, byte* outStr, nuint cap, nuint* outLen, int* outIsStr)
    {
        string key = Marshal.PtrToStringUTF8((nint)name) ?? string.Empty;
        if (key == "protocol.ruleset_max_payload") { *outInt = 65535L; *outIsStr = 0; *outLen = 0; return NmStatus.Ok; }
        return NmStatus.ErrNotFound;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockScreensGetPanelHandles(NmScreensPanelsEx* outPanels)
    {
        outPanels->VisiblePanels = (uint)NmPanelFlags.EscapeMenu;
        outPanels->EscapeMenuPanel = (void*)0xE5CA;
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockScreensGetP2Panels(NmScreensPanelsP2* outPanels)
    {
        outPanels->VisibleP2Panels = (uint)(NmPanelP2Flags.DeathScreen | NmPanelP2Flags.CharacterPanel | NmPanelP2Flags.CurrencyExchange);
        outPanels->DeathScreen = (void*)0xDEAD;
        outPanels->CurrencyExchange = (void*)0xC01A;
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockItemGetDetails(void* itemEnt, NmItemDetails* outDetails)
    {
        outDetails->StructSize = (uint)sizeof(NmItemDetails);
        outDetails->Quality = 20;
        outDetails->ItemLevel = 86;
        outDetails->ReqLevel = 40;
        outDetails->Rarity = 3;
        outDetails->Identified = 1;
        outDetails->Synthesised = 1;
        outDetails->InfluencesMask = (byte)(ItemInfluenceFlags.Shaper | ItemInfluenceFlags.SearingExarch);
        outDetails->FracturedCount = 1;
        CopyUtf8(outDetails->ItemName, 176, "Headhunter");
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockItemListMods(void* itemEnt, uint mask, NmItemMod* buf, uint cap, uint* outCount, uint* outTotal)
    {
        *outTotal = 3;
        if (cap < 3) return NmStatus.ErrBufferTooSmall;
        buf[0].ModKind = (uint)NmItemModKind.Implicit;
        buf[0].ValueCount = 1;
        buf[0].Values[0] = 40;
        CopyUtf8(buf[0].Id, 64, "StrengthImplicit");
        buf[1].ModKind = (uint)NmItemModKind.Explicit;
        buf[1].Domain = 9;
        buf[1].IsCrafted = 1;
        CopyUtf8(buf[1].Id, 64, "CraftedRes");
        buf[2].ModKind = (uint)NmItemModKind.Explicit;
        buf[2].IsFractured = 1;
        CopyUtf8(buf[2].Id, 64, "FracturedLife");
        *outCount = 3;
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockItemGetSockets(void* itemEnt, NmItemSockets* outSockets)
    {
        outSockets->StructSize = (uint)sizeof(NmItemSockets);
        outSockets->SocketCount = 3;
        outSockets->LinkGroupCount = 1;
        outSockets->LinkGroups[0] = 3;
        outSockets->Colors[0] = 1;
        outSockets->Colors[1] = 2;
        outSockets->Colors[2] = 3;
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockWorldListEntityBuffs(uint entityId, NmBuffInfo* buf, uint cap, uint* outCount, uint* outTotal)
    {
        *outTotal = 1;
        if (cap < 1) return NmStatus.ErrBufferTooSmall;
        buf[0].IsFlask = 1;
        buf[0].Duration = 4.5f;
        buf[0].TimeLeft = 3.2f;
        CopyUtf8(buf[0].Id, 96, "flask_utility_quicksilver");
        CopyUtf8(buf[0].Name, 104, "Quicksilver Flask");
        *outCount = 1;
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockWorldGetPlayerIdentity(uint entityId, NmPlayerIdentity* outId)
    {
        outId->StructSize = (uint)sizeof(NmPlayerIdentity);
        outId->EntityId = 100u;
        outId->ClassId = 3;
        outId->AscendancyId = 3;
        outId->Level = 97;
        CopyUtf8(outId->CharacterName, 80, "ExileOne");
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockWorldGetTerrainInfo(NmTerrainInfo* outInfo)
    {
        outInfo->StructSize = (uint)sizeof(NmTerrainInfo);
        outInfo->TilesX = 2;
        outInfo->TilesY = 2;
        outInfo->CellsX = 46;
        outInfo->CellsY = 46;
        outInfo->RowStrideBytes = 23;
        outInfo->Layer0ByteLen = 2;
        outInfo->TileHash = 0xABCDu;
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockWorldReadTerrainWalkability(uint layer, byte* buf, uint cap, uint* outLen)
    {
        *outLen = 2;
        if (buf is null || cap < 2) return NmStatus.ErrBufferTooSmall;
        buf[0] = 0x52;
        buf[1] = 0x10;
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockPassiveGetTreeState(int isAtlas, NmPassiveTreeState* outState)
    {
        outState->StructSize = (uint)sizeof(NmPassiveTreeState);
        outState->IsAtlas = (uint)isAtlas;
        outState->AllocatedCount = 3;
        outState->UnspentPoints = 12;
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockPassiveListAllocated(int isAtlas, int includeClusters, ushort* buf, uint cap, uint* outCount, uint* outTotal)
    {
        *outTotal = 3;
        if (cap < 3) return NmStatus.ErrBufferTooSmall;
        buf[0] = 101;
        buf[1] = 202;
        buf[2] = 303;
        *outCount = 3;
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockNetRegisterPacketObserver(
        uint flags,
        delegate* unmanaged[Cdecl]<int, ushort, uint, byte*, uint, void*, void> cb,
        void* ud,
        ulong* outToken)
    {
        s_mockPacketCb = cb;
        s_mockPacketUd = ud;
        *outToken = ++s_mockNextObserverToken;
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockNetUnregisterPacketObserver(ulong token)
    {
        s_mockPacketCb = null;
        s_mockPacketUd = null;
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockRulesetRegisterNative(uint rulesetId, NmNativeRulesetCallbacks* cbs, void* ud, ulong* outHandle)
    {
        s_mockRulesetCreated = cbs->OnCreated;
        s_mockRulesetScriptEvt = cbs->OnScriptEvent;
        s_mockRulesetTick = cbs->OnTick;
        s_mockRulesetUd = ud;
        *outHandle = 500u;
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static NmStatus MockRulesetUnregisterNative(ulong handle) => NmStatus.Ok;

    [Fact]
    public void AudioService_TickSpatialChannels_TracksListenerMovementAndSkipsUnchanged()
    {
        static CameraState MakeCam(WorldPosition3D pos, WorldPosition3D target) =>
            new(true, pos, target, 1f, -1f, 1f, 1f, 1920f, 1080f, CameraState.Invalid.ViewProjectionMatrix);

        var sim = new SimulatedNativeBridge();
        sim.SimulatedCameraState = MakeCam(new WorldPosition3D(0f, -100f, 100f), new WorldPosition3D(0f, 0f, 0f));
        var audio = new AudioService(sim);

        // No active 3D channels: zero camera reads and zero native listener updates.
        audio.TickSpatialChannels();
        Assert.Equal(0, sim.GetCameraStateCalls);
        Assert.Equal(0, sim.SetAudioListener3dCalls);

        // Starting a 3D sound pushes the initial listener attributes.
        AudioChannelHandle ch = audio.PlaySoundAtPosition("Audio/Mods/Test/ping.ogg", 50f, 0f, 0f, volume: 1f, maxDistance: 500f, loop: true);
        Assert.True(ch.Value > 0);
        Assert.Equal(1, sim.SetAudioListener3dCalls);
        Assert.NotNull(sim.LastAudioListener3d);
        Assert.Equal(0f, sim.LastAudioListener3d!.Value.PosX, 3);
        Assert.Equal(0f, sim.LastAudioListener3d.Value.PosY, 3);

        // Unchanged camera: TickSpatialChannels reads camera once and skips redundant SetAudioListener3d.
        int camBefore = sim.GetCameraStateCalls;
        audio.TickSpatialChannels();
        Assert.Equal(camBefore + 1, sim.GetCameraStateCalls);
        Assert.Equal(1, sim.SetAudioListener3dCalls);

        // Moving the player/camera target pushes the updated listener position.
        sim.SimulatedCameraState = MakeCam(new WorldPosition3D(120f, -100f, 100f), new WorldPosition3D(120f, 0f, 0f));
        audio.TickSpatialChannels();
        Assert.Equal(2, sim.SetAudioListener3dCalls);
        Assert.Equal(120f, sim.LastAudioListener3d.Value.PosX, 3);
        Assert.Equal(0f, sim.LastAudioListener3d.Value.PosY, 3);

        // Rotating camera orientation (same target, different eye position) pushes updated forward vector.
        sim.SimulatedCameraState = MakeCam(new WorldPosition3D(20f, 0f, 100f), new WorldPosition3D(120f, 0f, 0f));
        audio.TickSpatialChannels();
        Assert.Equal(3, sim.SetAudioListener3dCalls);
        Assert.True(sim.LastAudioListener3d.Value.FwdX > 0.5f);

        // Stopping the channel clears the cached listener and stops listener updates on subsequent ticks.
        Assert.True(audio.HasLastListenerForTests);
        audio.StopChannel(ch.Value);
        Assert.False(audio.HasLastListenerForTests);
        int camAfterStop = sim.GetCameraStateCalls;
        audio.TickSpatialChannels();
        Assert.Equal(camAfterStop, sim.GetCameraStateCalls);
        Assert.Equal(3, sim.SetAudioListener3dCalls);

        // force: true re-pushes even when camera is unchanged.
        AudioChannelHandle ch2 = audio.PlaySoundAtPosition("Audio/Mods/Test/ping2.ogg", 50f, 0f, 0f, volume: 1f, maxDistance: 500f, loop: true);
        Assert.Equal(4, sim.SetAudioListener3dCalls);
        AudioChannelHandle ch3 = audio.PlaySoundAtPosition("Audio/Mods/Test/ping3.ogg", 60f, 0f, 0f, volume: 1f, maxDistance: 500f, loop: true);
        Assert.Equal(5, sim.SetAudioListener3dCalls);

        // Channel expiry in TickSpatialChannels clears the cached listener.
        sim.StopAudio(ch2.Value);
        sim.StopAudio(ch3.Value);
        audio.TickSpatialChannels();
        Assert.Equal(0, audio.SpatialChannelCount);
        Assert.False(audio.HasLastListenerForTests);
    }

    [Fact]
    public void AudioService_PushNativeListener3d_HandlesLargeFiniteDeltaWithoutZeroForward()
    {
        static CameraState MakeCam(WorldPosition3D pos, WorldPosition3D target) =>
            new(true, pos, target, 1f, -1f, 1f, 1f, 1920f, 1080f, CameraState.Invalid.ViewProjectionMatrix);

        var sim = new SimulatedNativeBridge();
        sim.SimulatedCameraState = MakeCam(new WorldPosition3D(-1e20f, 0f, 0f), new WorldPosition3D(1e20f, 0f, 0f));

        var audio = new AudioService(sim);
        AudioChannelHandle ch = audio.PlaySoundAtPosition("Audio/Mods/Test/far.ogg", 0f, 0f, 0f, volume: 1f, maxDistance: 500f, loop: true);
        Assert.True(ch.Value > 0);
        Assert.Equal(1, sim.SetAudioListener3dCalls);
        Assert.NotNull(sim.LastAudioListener3d);
        var l = sim.LastAudioListener3d!.Value;
        Assert.True(float.IsFinite(l.FwdX) && float.IsFinite(l.FwdY) && float.IsFinite(l.FwdZ));
        Assert.Equal(1f, l.FwdX, 3);
        Assert.Equal(0f, l.FwdY, 3);
        Assert.Equal(0f, l.FwdZ, 3);
    }

    [Fact]
    public void AudioService_PlaySoundAtPosition_FailedPlayClearsCacheAndReadsCameraOnce()
    {
        var sim = new SimulatedNativeBridge
        {
            SimulatedCameraState = new CameraState(
                true,
                new WorldPosition3D(0f, -100f, 100f),
                new WorldPosition3D(0f, 0f, 0f),
                1f, -1f, 1f, 1f, 1920f, 1080f,
                CameraState.Invalid.ViewProjectionMatrix),
            FailPlayAudio = true,
        };

        var audio = new AudioService(sim);
        AudioChannelHandle ch = audio.PlaySoundAtPosition("Audio/Mods/Test/fail.ogg", 50f, 0f, 0f, volume: 1f, maxDistance: 500f, loop: false);
        Assert.Equal(0, ch.Value);
        Assert.Equal(0, audio.SpatialChannelCount);
        Assert.False(audio.HasLastListenerForTests);
        Assert.Equal(1, sim.GetCameraStateCalls);
    }

    [Fact]
    public void AudioService_PushNativeListener3d_IgnoresNonFiniteCoordinatesWithoutPoisoningCache()
    {
        static CameraState MakeCam(WorldPosition3D pos, WorldPosition3D target) =>
            new(true, pos, target, 1f, -1f, 1f, 1f, 1920f, 1080f, CameraState.Invalid.ViewProjectionMatrix);

        var sim = new SimulatedNativeBridge();
        sim.SimulatedCameraState = MakeCam(new WorldPosition3D(float.NaN, 0f, 100f), new WorldPosition3D(0f, 0f, 0f));

        var audio = new AudioService(sim);

        // NaN position on initial play must not invoke SetAudioListener3d or poison cache.
        AudioChannelHandle ch = audio.PlaySoundAtPosition("Audio/Mods/Test/ping.ogg", 50f, 0f, 0f, volume: 1f, maxDistance: 500f, loop: true);
        Assert.True(ch.Value > 0);
        Assert.Equal(0, sim.SetAudioListener3dCalls);

        // Infinity target must also be ignored.
        sim.SimulatedCameraState = MakeCam(new WorldPosition3D(0f, -100f, 100f), new WorldPosition3D(float.PositiveInfinity, 0f, 0f));
        audio.TickSpatialChannels();
        Assert.Equal(0, sim.SetAudioListener3dCalls);

        // First valid camera must push immediately.
        sim.SimulatedCameraState = MakeCam(new WorldPosition3D(0f, -100f, 100f), new WorldPosition3D(10f, 20f, 0f));
        audio.TickSpatialChannels();
        Assert.Equal(1, sim.SetAudioListener3dCalls);
        Assert.NotNull(sim.LastAudioListener3d);
        Assert.Equal(10f, sim.LastAudioListener3d!.Value.PosX, 3);

        // Non-finite tick after a valid push must neither call native nor corrupt the cached listener.
        sim.SimulatedCameraState = MakeCam(new WorldPosition3D(0f, float.NegativeInfinity, 100f), new WorldPosition3D(10f, 20f, 0f));
        audio.TickSpatialChannels();
        Assert.Equal(1, sim.SetAudioListener3dCalls);

        // Returning to the same valid camera skips the redundant push.
        sim.SimulatedCameraState = MakeCam(new WorldPosition3D(0f, -100f, 100f), new WorldPosition3D(10f, 20f, 0f));
        audio.TickSpatialChannels();
        Assert.Equal(1, sim.SetAudioListener3dCalls);
    }

    [Fact]
    public void AudioService_PushNativeListener3d_RetriesOnNextStationaryTickAfterNativeFailure()
    {
        static CameraState MakeCam(WorldPosition3D pos, WorldPosition3D target) =>
            new(true, pos, target, 1f, -1f, 1f, 1f, 1920f, 1080f, CameraState.Invalid.ViewProjectionMatrix);

        var sim = new SimulatedNativeBridge();
        sim.SimulatedCameraState = MakeCam(new WorldPosition3D(0f, -100f, 100f), new WorldPosition3D(42f, 0f, 0f));
        sim.FailNextSetAudioListener3d = true;

        var audio = new AudioService(sim);

        // First call returns false -> must not cache coordinates.
        AudioChannelHandle ch = audio.PlaySoundAtPosition("Audio/Mods/Test/ping.ogg", 50f, 0f, 0f, volume: 1f, maxDistance: 500f, loop: true);
        Assert.True(ch.Value > 0);
        Assert.Equal(1, sim.SetAudioListener3dCalls);
        Assert.Null(sim.LastAudioListener3d);

        // Next stationary tick retries and succeeds.
        audio.TickSpatialChannels();
        Assert.Equal(2, sim.SetAudioListener3dCalls);
        Assert.NotNull(sim.LastAudioListener3d);
        Assert.Equal(42f, sim.LastAudioListener3d!.Value.PosX, 3);

        // Following stationary tick now sees the cached listener and skips.
        audio.TickSpatialChannels();
        Assert.Equal(2, sim.SetAudioListener3dCalls);
    }

    [Fact]
    public async Task AudioService_PushNativeListener3d_OutOfOrderCompletionInvalidatesCacheAndResyncs()
    {
        static CameraState MakeCam(WorldPosition3D pos, WorldPosition3D target) =>
            new(true, pos, target, 1f, -1f, 1f, 1f, 1920f, 1080f, CameraState.Invalid.ViewProjectionMatrix);

        var sim = new SimulatedNativeBridge();
        var camA = MakeCam(new WorldPosition3D(0f, -100f, 100f), new WorldPosition3D(10f, 0f, 0f));
        var camB = MakeCam(new WorldPosition3D(0f, -100f, 100f), new WorldPosition3D(200f, 0f, 0f));
        sim.SimulatedCameraState = camA;

        var audio = new AudioService(sim);

        using var threadAEntered = new ManualResetEventSlim(false);
        using var allowThreadAToFinish = new ManualResetEventSlim(false);
        int pausedOnce = 0;
        bool threadAReleased = false;

        sim.OnBeforeSetAudioListener3d = (px, _, _) =>
        {
            if (MathF.Abs(px - 10f) < 1e-3f && Interlocked.Exchange(ref pausedOnce, 1) == 0)
            {
                threadAEntered.Set();
                threadAReleased = allowThreadAToFinish.Wait(TimeSpan.FromSeconds(5));
            }
        };

        var taskA = Task.Run(() =>
            audio.PlaySoundAtPosition("Audio/Mods/Test/a.ogg", 0f, 0f, 0f, volume: 1f, maxDistance: 500f, loop: true));

        Assert.True(threadAEntered.Wait(TimeSpan.FromSeconds(5)));

        // Thread B runs with newer camB while Thread A is stalled before SetAudioListener3d(camA).
        sim.SimulatedCameraState = camB;
        AudioChannelHandle chB = audio.PlaySoundAtPosition("Audio/Mods/Test/b.ogg", 0f, 0f, 0f, volume: 1f, maxDistance: 500f, loop: true);
        Assert.True(chB.Value > 0);
        Assert.Equal(200f, sim.LastAudioListener3d!.Value.PosX, 3);

        // Now let stale Thread A write camA to native.
        allowThreadAToFinish.Set();
        AudioChannelHandle chA = await taskA;
        Assert.True(threadAReleased);
        Assert.True(chA.Value > 0);

        // Cache must be invalidated so the next stationary tick resyncs native FMOD back to camB.
        Assert.False(audio.HasLastListenerForTests);
        int callsBeforeResync = sim.SetAudioListener3dCalls;
        audio.TickSpatialChannels();
        Assert.Equal(callsBeforeResync + 1, sim.SetAudioListener3dCalls);
        Assert.Equal(200f, sim.LastAudioListener3d!.Value.PosX, 3);
        Assert.True(audio.HasLastListenerForTests);
    }

    [Fact]
    public void AudioService_PlaySoundAtPosition_2DFallbackWithNaNCameraTargetReturnsFiniteBaseVolume()
    {
        var sim = new SimulatedNativeBridge
        {
            SimulatedCameraState = new CameraState(
                true,
                new WorldPosition3D(0f, -100f, 100f),
                new WorldPosition3D(float.NaN, 0f, 0f),
                1f, -1f, 1f, 1f, 1920f, 1080f,
                CameraState.Invalid.ViewProjectionMatrix),
            FailPlayAudio3d = true,
        };

        var audio = new AudioService(sim);
        AudioChannelHandle ch = audio.PlaySoundAtPosition("Audio/Mods/Test/fallback.ogg", 50f, 0f, 0f, volume: 0.65f, maxDistance: 500f, loop: false);
        Assert.True(ch.Value > 0);
        Assert.True(sim.TryGetSimulatedAudioChannel(ch.Value, out _, out _, out float volume, out _, out _));
        Assert.True(float.IsFinite(volume));
        Assert.Equal(0.65f, volume, 4);
    }

    [Fact]
    public void AudioService_PlaySoundAtPosition_FailPlayAudio3dOnlyClearsCachedListener()
    {
        var sim = new SimulatedNativeBridge
        {
            SimulatedCameraState = new CameraState(
                true,
                new WorldPosition3D(0f, -100f, 100f),
                new WorldPosition3D(25f, 0f, 0f),
                1f, -1f, 1f, 1f, 1920f, 1080f,
                CameraState.Invalid.ViewProjectionMatrix),
            FailPlayAudio3d = true,
            FailPlayAudio = false,
        };

        var audio = new AudioService(sim);
        AudioChannelHandle ch = audio.PlaySoundAtPosition("Audio/Mods/Test/only3dfail.ogg", 25f, 0f, 0f, volume: 0.8f, maxDistance: 500f, loop: true);
        Assert.True(ch.Value > 0);
        Assert.False(audio.HasLastListenerForTests);
        int callsBeforeTick = sim.SetAudioListener3dCalls;
        audio.TickSpatialChannels();
        Assert.Equal(callsBeforeTick, sim.SetAudioListener3dCalls);
        Assert.False(audio.HasLastListenerForTests);
    }

    [Fact]
    public void AudioService_PushNativeListener3d_ExtremeFinitePositionsSubtractAndNormalizeInDouble()
    {
        var sim = new SimulatedNativeBridge
        {
            SimulatedCameraState = new CameraState(
                true,
                new WorldPosition3D(-3e38f, 0f, 0f),
                new WorldPosition3D(3e38f, 0f, 0f),
                1f, -1f, 1f, 1f, 1920f, 1080f,
                CameraState.Invalid.ViewProjectionMatrix),
        };

        var audio = new AudioService(sim);
        AudioChannelHandle ch = audio.PlaySoundAtPosition("Audio/Mods/Test/extreme.ogg", 3e38f, 0f, 0f, volume: 1f, maxDistance: 500f, loop: true);
        Assert.True(ch.Value > 0);
        Assert.NotNull(sim.LastAudioListener3d);
        var listener = sim.LastAudioListener3d!.Value;
        Assert.Equal(1f, listener.FwdX, 4);
        Assert.Equal(0f, listener.FwdY, 4);
        Assert.Equal(0f, listener.FwdZ, 4);
    }

    [Fact]
    public void AudioService_PushNativeListener3d_LeftHandedListenerMatchesAllThreeLiveVpMatrixAxes()
    {
        // Live PoE 3.29.3d VP_MATRIX (Z-down, Eye=(-462,-462,-981.75), LookAt=(0,0,0)).
        var eye = new WorldPosition3D(-462f, -462f, -981.75f);
        var target = new WorldPosition3D(0f, 0f, 0f);
        float[] vp =
        [
            1004.225281f, 1.421155f, 0.425902f, 0.391762f,
            1000.811096f, 1.421155f, 0.425902f, 0.391762f,
            2130.351074f, -1.337558f, 0.905042f, 0.832494f,
            3017798.750000f, 0.000000f, 1064.629272f, 1179.288330f,
        ];

        var col0 = new Vector3(vp[0], vp[4], vp[8]);
        var col1 = new Vector3(vp[1], vp[5], vp[9]);
        var col3 = new Vector3(vp[3], vp[7], vp[11]);
        float cxLook = vp[12] / vp[15];
        Vector3 screenRight = Vector3.Normalize(col0 - (cxLook * col3));
        Vector3 screenUp = Vector3.Normalize(col1);
        Vector3 eyeToLook = Vector3.Normalize(new Vector3(target.X - eye.X, target.Y - eye.Y, target.Z - eye.Z));

        var sim = new SimulatedNativeBridge
        {
            SimulatedCameraState = new CameraState(true, eye, target, 1f, -1f, 1f, 0.7854f, 1920f, 1080f, vp),
        };

        var audio = new AudioService(sim);
        AudioChannelHandle ch = audio.PlaySoundAtPosition("Audio/Mods/Test/basis.ogg", 0f, 0f, 0f, volume: 1f, maxDistance: 500f, loop: true);
        Assert.True(ch.Value > 0);
        Assert.NotNull(sim.LastAudioListener3d);
        var l = sim.LastAudioListener3d!.Value;

        // With FMOD Core 2.03 default LH (FMOD_INIT_NORMAL = 0x0) and world_up = (0, 0, -1):
        // right = normalize(up x fwd), up_ortho = normalize(fwd x right).
        var fwd = new Vector3(l.FwdX, l.FwdY, l.FwdZ);
        var up = new Vector3(l.UpX, l.UpY, l.UpZ);
        Vector3 rightFmod = Vector3.Normalize(Vector3.Cross(up, fwd));
        Vector3 upFmodOrtho = Vector3.Normalize(Vector3.Cross(fwd, rightFmod));

        Assert.True(Vector3.Dot(fwd, eyeToLook) > 0.9999f);
        Assert.True(Vector3.Dot(rightFmod, screenRight) > 0.9999f);
        Assert.True(Vector3.Dot(upFmodOrtho, screenUp) > 0.9999f);
        Assert.True(upFmodOrtho.Z < 0f);
    }

    [Fact]
    public void AudioService_ComputeNativeMinDistance_FloatEpsilonNeverUnderflowsToZero()
    {
        float minDist = AudioService.ComputeNativeMinDistance(float.Epsilon);
        Assert.True(minDist > 0f);
        Assert.Equal(float.Epsilon, minDist);

        var sim = new SimulatedNativeBridge
        {
            SimulatedCameraState = new CameraState(
                true,
                new WorldPosition3D(0f, -100f, 100f),
                new WorldPosition3D(0f, 0f, 0f),
                1f, -1f, 1f, 1f, 1920f, 1080f,
                CameraState.Invalid.ViewProjectionMatrix),
        };
        var audio = new AudioService(sim);
        AudioChannelHandle ch = audio.PlaySoundAtPosition("Audio/Mods/Test/eps.ogg", 0f, 0f, 0f, volume: 0.7f, maxDistance: float.Epsilon, loop: false);
        Assert.True(ch.Value > 0);
        // Must take the primary native 3D path (not silent 2D fallback).
        Assert.Equal(1, sim.SetAudioListener3dCalls);
        Assert.True(audio.HasLastListenerForTests);
        Assert.True(sim.IsSimulatedAudioChannel3d(ch.Value));
        Assert.True(sim.TryGetSimulatedAudioChannel(ch.Value, out _, out _, out float volAtOrigin, out _, out _));
        Assert.Equal(0.7f, volAtOrigin, 4);
        Assert.True(audio.TryGetSpatialChannelStateForTests(ch.Value, out _, out _, out _, out _, out float storedMax));
        Assert.Equal(AudioService.NormalizeNativeMaxDistance(float.Epsilon), storedMax);
    }

    [Fact]
    public void AudioService_StopChannel_ClearsCachedListenerWhenLastNative3dStopsDespiteFallback2d()
    {
        var sim = new SimulatedNativeBridge
        {
            SimulatedCameraState = new CameraState(
                true,
                new WorldPosition3D(0f, -100f, 100f),
                new WorldPosition3D(10f, 0f, 0f),
                1f, -1f, 1f, 1f, 1920f, 1080f,
                CameraState.Invalid.ViewProjectionMatrix),
        };
        var audio = new AudioService(sim);

        // Start a 2D fallback channel (FMOD event path is never native 3D) and a native 3D .ogg channel.
        AudioChannelHandle ch2d = audio.PlaySoundAtPosition("event:/UI/test", 10f, 0f, 0f, volume: 0.5f, maxDistance: 500f, loop: true);
        AudioChannelHandle ch3d = audio.PlaySoundAtPosition("Audio/Mods/Test/native.ogg", 10f, 0f, 0f, volume: 0.8f, maxDistance: 500f, loop: true);
        Assert.True(ch2d.Value > 0);
        Assert.True(ch3d.Value > 0);
        Assert.True(audio.HasLastListenerForTests);

        // Stopping the last native 3D channel must clear _hasLastListener even though ch2d remains active.
        audio.StopChannel(ch3d.Value);
        Assert.Equal(1, audio.SpatialChannelCount);
        Assert.False(audio.HasLastListenerForTests);
    }

    [Fact]
    public void AudioService_SetChannelPosition_DoesNotResurrectConcurrentlyStoppedHandle()
    {
        var sim = new SimulatedNativeBridge
        {
            SimulatedCameraState = new CameraState(
                true,
                new WorldPosition3D(0f, -100f, 100f),
                new WorldPosition3D(10f, 0f, 0f),
                1f, -1f, 1f, 1f, 1920f, 1080f,
                CameraState.Invalid.ViewProjectionMatrix),
        };
        var audio = new AudioService(sim);
        AudioChannelHandle ch = audio.PlaySoundAtPosition("Audio/Mods/Test/race.ogg", 0f, 0f, 0f, volume: 1f, maxDistance: 500f, loop: true);
        Assert.True(ch.Value > 0);

        // Move listener so PushNativeListener3d invokes bridge.SetAudioListener3d, and simulate
        // StopChannel completing after SetChannelPosition drops _gate and before it re-inserts.
        sim.SimulatedCameraState = sim.SimulatedCameraState with { Target = new WorldPosition3D(25f, 0f, 0f) };
        sim.OnBeforeSetAudioListener3d = (_, _, _) => audio.StopChannel(ch.Value);
        audio.SetChannelPosition(ch, 50f, 0f, 0f, maxDistance: 500f);
        Assert.Equal(0, audio.SpatialChannelCount);
        Assert.False(audio.HasLastListenerForTests);
    }

    [Fact]
    public void AudioService_PushNativeListener3d_RetriesForceFalseFailureOnNextTick()
    {
        var sim = new SimulatedNativeBridge
        {
            SimulatedCameraState = new CameraState(
                true,
                new WorldPosition3D(0f, -100f, 100f),
                new WorldPosition3D(10f, 0f, 0f),
                1f, -1f, 1f, 1f, 1920f, 1080f,
                CameraState.Invalid.ViewProjectionMatrix),
        };

        var audio = new AudioService(sim);
        AudioChannelHandle ch = audio.PlaySoundAtPosition("Audio/Mods/Test/seed.ogg", 10f, 0f, 0f, volume: 1f, maxDistance: 500f, loop: true);
        Assert.True(ch.Value > 0);
        Assert.Equal(1, sim.SetAudioListener3dCalls);

        // Move camera and fail the force: false push on TickSpatialChannels.
        sim.SimulatedCameraState = sim.SimulatedCameraState with { Target = new WorldPosition3D(50f, 0f, 0f) };
        sim.FailNextSetAudioListener3d = true;
        audio.TickSpatialChannels();
        Assert.Equal(2, sim.SetAudioListener3dCalls);
        Assert.Equal(10f, sim.LastAudioListener3d!.Value.PosX, 3);

        // Next stationary TickSpatialChannels (force: false) must retry and push 50f.
        audio.TickSpatialChannels();
        Assert.Equal(3, sim.SetAudioListener3dCalls);
        Assert.Equal(50f, sim.LastAudioListener3d!.Value.PosX, 3);
    }

    [Fact]
    public void SimulatedNativeBridge_SetAudioListener3d_RejectsNonFiniteFloats()
    {
        var sim = new SimulatedNativeBridge();
        Assert.False(sim.SetAudioListener3d(float.NaN, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f));
        Assert.False(sim.SetAudioListener3d(0f, 0f, 0f, float.PositiveInfinity, 1f, 0f, 0f, 0f, 1f));
        Assert.False(sim.SetAudioListener3d(0f, 0f, 0f, 0f, 1f, 0f, 0f, float.NegativeInfinity, 1f));
        Assert.Null(sim.LastAudioListener3d);
    }

    [Fact]
    public void AudioService_PlaySoundAtPosition_ForceFailureClearsCachedListenerAndInfVolumeClampsToZero()
    {
        var sim = new SimulatedNativeBridge
        {
            SimulatedCameraState = new CameraState(
                true,
                new WorldPosition3D(0f, -100f, 100f),
                new WorldPosition3D(10f, 0f, 0f),
                1f, -1f, 1f, 1f, 1920f, 1080f,
                CameraState.Invalid.ViewProjectionMatrix),
        };

        var audio = new AudioService(sim);
        AudioChannelHandle ch1 = audio.PlaySoundAtPosition("Audio/Mods/Test/seed.ogg", 10f, 0f, 0f, volume: float.PositiveInfinity, maxDistance: 500f, loop: true);
        Assert.True(ch1.Value > 0);
        Assert.True(audio.HasLastListenerForTests);
        Assert.True(sim.TryGetSimulatedAudioChannel(ch1.Value, out _, out _, out float infVol, out _, out _));
        Assert.Equal(0f, infVol, 4);

        sim.FailNextSetAudioListener3d = true;
        AudioChannelHandle ch2 = audio.PlaySoundAtPosition("Audio/Mods/Test/fail.ogg", 10f, 0f, 0f, volume: 0.5f, maxDistance: 500f, loop: true);
        Assert.True(ch2.Value > 0);
        Assert.False(audio.HasLastListenerForTests);
    }

    [Fact]
    public void SimulatedNativeBridge_PlayAudio3d_LargeFiniteDistanceReturnsZeroVolume()
    {
        var sim = new SimulatedNativeBridge();
        Assert.True(sim.SetAudioListener3d(-3e38f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f));
        int ch = sim.PlayAudio3d("Audio/Mods/test.ogg", 3e38f, 0f, 0f, 1.0f, 10f, 1200f, false);
        Assert.True(ch > 0);
        Assert.True(sim.TryGetSimulatedAudioChannel(ch, out _, out _, out float effVol, out _, out _));
        Assert.Equal(0f, effVol, 4);
    }

    [Fact]
    public void AudioService_SetChannelPosition_PreservesConcurrentSetChannelVolume()
    {
        var sim = new SimulatedNativeBridge
        {
            SimulatedCameraState = new CameraState(
                true,
                new WorldPosition3D(0f, -100f, 100f),
                new WorldPosition3D(10f, 0f, 0f),
                1f, -1f, 1f, 1f, 1920f, 1080f,
                CameraState.Invalid.ViewProjectionMatrix),
        };

        var audio = new AudioService(sim);
        AudioChannelHandle ch = audio.PlaySoundAtPosition("Audio/Mods/Test/vol.ogg", 10f, 0f, 0f, volume: 0.8f, maxDistance: 500f, loop: true);
        Assert.True(ch.Value > 0);

        // Move camera so SetChannelPosition pushes the listener, and mutate volume concurrently mid-call.
        sim.SimulatedCameraState = sim.SimulatedCameraState with { Target = new WorldPosition3D(25f, 0f, 0f) };
        sim.OnBeforeSetAudioListener3d = (_, _, _) => audio.SetChannelVolume(ch.Value, 0.25f);
        audio.SetChannelPosition(ch, 50f, 0f, 0f, maxDistance: 500f);

        Assert.True(audio.TryGetSpatialChannelBaseVolumeForTests(ch.Value, out float baseVol));
        Assert.Equal(0.25f, baseVol, 4);
        Assert.True(sim.TryGetSimulatedAudioChannel(ch.Value, out _, out _, out float simVol, out _, out _));
        // listener moved to x=25, source at x=50, min=10, max=500 => attenuated base volume 0.25.
        float expectedSimVol = 0.25f * (1f - ((50f - 25f) - 10f) / (500f - 10f));
        Assert.Equal(expectedSimVol, simVol, 4);
    }

    [Fact]
    public void AudioService_SetChannelVolume_PreservesConcurrentSetChannelPosition()
    {
        var sim = new SimulatedNativeBridge
        {
            FailPlayAudio3d = true,
            SimulatedCameraState = new CameraState(
                true,
                new WorldPosition3D(0f, -100f, 100f),
                new WorldPosition3D(0f, 0f, 0f),
                1f, -1f, 1f, 1f, 1920f, 1080f,
                CameraState.Invalid.ViewProjectionMatrix),
        };

        var audio = new AudioService(sim);
        AudioChannelHandle ch = audio.PlaySoundAtPosition("Audio/Mods/Test/vol2d.ogg", 0f, 0f, 0f, volume: 0.8f, maxDistance: 200f, loop: true);
        Assert.True(ch.Value > 0);
        Assert.False(sim.IsSimulatedAudioChannel3d(ch.Value));

        // Concurrently move the channel between the two _gate acquisitions in SetChannelVolume.
        sim.OnBeforeGetCameraState = () =>
        {
            sim.OnBeforeGetCameraState = null;
            audio.SetChannelPosition(ch, 250f, 0f, 0f, maxDistance: 500f);
        };
        audio.SetChannelVolume(ch.Value, 0.4f);

        Assert.True(audio.TryGetSpatialChannelStateForTests(ch.Value, out float x, out float y, out float z, out float baseVol, out float maxDist));
        Assert.Equal(250f, x, 4);
        Assert.Equal(0f, y, 4);
        Assert.Equal(0f, z, 4);
        Assert.Equal(500f, maxDist, 4);
        Assert.Equal(0.4f, baseVol, 4);

        Assert.True(sim.TryGetSimulatedAudioChannel(ch.Value, out _, out _, out float simVol, out _, out _));
        // Distance from listener (0,0,0) to (250,0,0) with max=500 => 0.4 * (1 - 250/500) = 0.2.
        Assert.Equal(0.2f, simVol, 4);
    }

    [Fact]
    public void AudioService_TickSpatialChannels_PreservesConcurrentSetChannelPositionAndVolume()
    {
        var sim = new SimulatedNativeBridge
        {
            FailPlayAudio3d = true,
            SimulatedCameraState = new CameraState(
                true,
                new WorldPosition3D(0f, -100f, 100f),
                new WorldPosition3D(0f, 0f, 0f),
                1f, -1f, 1f, 1f, 1920f, 1080f,
                CameraState.Invalid.ViewProjectionMatrix),
        };

        var audio = new AudioService(sim);
        AudioChannelHandle ch = audio.PlaySoundAtPosition("Audio/Mods/Test/tick2d.ogg", 0f, 0f, 0f, volume: 0.8f, maxDistance: 200f, loop: true);
        Assert.True(ch.Value > 0);
        Assert.False(sim.IsSimulatedAudioChannel3d(ch.Value));

        // Move listener and concurrently mutate position + base volume before TickSpatialChannels commits.
        sim.SimulatedCameraState = sim.SimulatedCameraState with { Target = new WorldPosition3D(100f, 0f, 0f) };
        sim.OnBeforeGetCameraState = () =>
        {
            sim.OnBeforeGetCameraState = null;
            audio.SetChannelPosition(ch, 200f, 0f, 0f, maxDistance: 500f);
            audio.SetChannelVolume(ch.Value, 0.5f);
        };
        audio.TickSpatialChannels();

        Assert.True(audio.TryGetSpatialChannelStateForTests(ch.Value, out float x, out float y, out float z, out float baseVol, out float maxDist));
        Assert.Equal(200f, x, 4);
        Assert.Equal(0f, y, 4);
        Assert.Equal(0f, z, 4);
        Assert.Equal(500f, maxDist, 4);
        Assert.Equal(0.5f, baseVol, 4);

        Assert.True(sim.TryGetSimulatedAudioChannel(ch.Value, out _, out _, out float simVol, out _, out _));
        // Distance from listener (100,0,0) to (200,0,0) with max=500 => 0.5 * (1 - 100/500) = 0.4.
        Assert.Equal(0.4f, simVol, 4);
    }

    [Fact]
    public async Task AudioService_SetChannelVolume_RunsOutsideGateAndConvergesConcurrently()
    {
        var sim = new SimulatedNativeBridge
        {
            FailPlayAudio3d = true,
            SimulatedCameraState = new CameraState(
                true,
                new WorldPosition3D(0f, -100f, 100f),
                new WorldPosition3D(0f, 0f, 0f),
                1f, -1f, 1f, 1f, 1920f, 1080f,
                CameraState.Invalid.ViewProjectionMatrix),
        };

        var audio = new AudioService(sim);
        AudioChannelHandle ch = audio.PlaySoundAtPosition("Audio/Mods/Test/lockfree.ogg", 0f, 0f, 0f, volume: 0.8f, maxDistance: 500f, loop: true);
        Assert.True(ch.Value > 0);
        Assert.False(sim.IsSimulatedAudioChannel3d(ch.Value));

        using var enteredSetVol = new ManualResetEventSlim(false);
        using var concurrentUpdated = new ManualResetEventSlim(false);
        int callCount = 0;

        sim.OnBeforeSetAudioVolume = (_, _) =>
        {
            if (Interlocked.Increment(ref callCount) == 1)
            {
                enteredSetVol.Set();
                // Wait for the other thread to acquire _gate and enqueue a newer volume while this P/Invoke is in flight.
                Assert.True(concurrentUpdated.Wait(TimeSpan.FromSeconds(5)), "SetAudioVolume was called while holding _gate");
            }
        };

        Task posTask = Task.Run(() => audio.SetChannelPosition(ch, 250f, 0f, 0f, maxDistance: 500f));
        Assert.True(enteredSetVol.Wait(TimeSpan.FromSeconds(5)));

        // If _gate were held during bridge.SetAudioVolume, this would deadlock.
        audio.SetChannelVolume(ch.Value, 0.2f);
        concurrentUpdated.Set();

        await posTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, callCount);
        Assert.True(audio.TryGetSpatialChannelStateForTests(ch.Value, out float x, out _, out _, out float baseVol, out float maxDist));
        Assert.Equal(250f, x, 4);
        Assert.Equal(500f, maxDist, 4);
        Assert.Equal(0.2f, baseVol, 4);
        Assert.True(sim.TryGetSimulatedAudioChannel(ch.Value, out _, out _, out float simVol, out _, out _));
        // Distance from listener (0,0,0) to (250,0,0) with max=500 => 0.2 * (1 - 250/500) = 0.1.
        Assert.Equal(0.1f, simVol, 4);
    }

    [Fact]
    public async Task AudioService_SetChannelVolume_ExceptionDoesNotStrandConcurrentlyQueuedUpdate()
    {
        var sim = new SimulatedNativeBridge
        {
            FailPlayAudio3d = true,
            SimulatedCameraState = new CameraState(
                true,
                new WorldPosition3D(0f, -100f, 100f),
                new WorldPosition3D(0f, 0f, 0f),
                1f, -1f, 1f, 1f, 1920f, 1080f,
                CameraState.Invalid.ViewProjectionMatrix),
        };

        var audio = new AudioService(sim);
        AudioChannelHandle ch = audio.PlaySoundAtPosition("Audio/Mods/Test/throw-drain.ogg", 0f, 0f, 0f, volume: 0.8f, maxDistance: 500f, loop: true);
        Assert.True(ch.Value > 0);

        using var enteredSetVol = new ManualResetEventSlim(false);
        using var concurrentUpdated = new ManualResetEventSlim(false);
        int callCount = 0;

        sim.OnBeforeSetAudioVolume = (_, _) =>
        {
            if (Interlocked.Increment(ref callCount) == 1)
            {
                enteredSetVol.Set();
                Assert.True(concurrentUpdated.Wait(TimeSpan.FromSeconds(5)));
                throw new InvalidOperationException("transient bridge failure");
            }
        };

        Task posTask = Task.Run(() => audio.SetChannelPosition(ch, 250f, 0f, 0f, maxDistance: 500f));
        Assert.True(enteredSetVol.Wait(TimeSpan.FromSeconds(5)));

        audio.SetChannelVolume(ch.Value, 0.2f);
        concurrentUpdated.Set();

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => posTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("transient bridge failure", ex.Message);

        Assert.Equal(2, callCount);
        Assert.True(sim.TryGetSimulatedAudioChannel(ch.Value, out _, out _, out float simVol, out _, out _));
        Assert.Equal(0.1f, simVol, 4);
    }

    [Fact]
    public void AudioService_TickSpatialChannels_TransientThrowRetriesOnNextStationaryTick()
    {
        var sim = new SimulatedNativeBridge
        {
            FailPlayAudio3d = true,
            SimulatedCameraState = new CameraState(
                true,
                new WorldPosition3D(0f, -100f, 100f),
                new WorldPosition3D(0f, 0f, 0f),
                1f, -1f, 1f, 1f, 1920f, 1080f,
                CameraState.Invalid.ViewProjectionMatrix),
        };

        var audio = new AudioService(sim);
        AudioChannelHandle ch = audio.PlaySoundAtPosition("Audio/Mods/Test/retry-after-throw.ogg", 0f, 0f, 0f, volume: 0.8f, maxDistance: 500f, loop: true);
        Assert.True(ch.Value > 0);

        int callCount = 0;
        sim.OnBeforeSetAudioVolume = (_, _) =>
        {
            if (Interlocked.Increment(ref callCount) == 1)
            {
                throw new InvalidOperationException("transient bridge failure");
            }
        };

        Assert.Throws<InvalidOperationException>(() => audio.SetChannelPosition(ch, 250f, 0f, 0f, maxDistance: 500f));
        Assert.Equal(1, callCount);

        // Next stationary tick must retry because LastAppliedVolume was invalidated on throw rather than pre-committed.
        audio.TickSpatialChannels();
        Assert.Equal(2, callCount);
        Assert.True(sim.TryGetSimulatedAudioChannel(ch.Value, out _, out _, out float simVol, out _, out _));
        // Distance from listener (0,0,0) to (250,0,0) with max=500 => 0.8 * (1 - 250/500) = 0.4.
        Assert.Equal(0.4f, simVol, 4);
    }

    [Fact]
    public async Task AudioService_DrainChannelVolume_DoesNotClobberRecycledHandle()
    {
        await AssertDrainChannelVolumeDoesNotClobberRecycledHandle(throwOnOldDrain: false);
    }

    [Fact]
    public async Task AudioService_DrainChannelVolume_DoesNotInvalidateRecycledHandleOnThrow()
    {
        await AssertDrainChannelVolumeDoesNotClobberRecycledHandle(throwOnOldDrain: true);
    }

    private static async Task AssertDrainChannelVolumeDoesNotClobberRecycledHandle(bool throwOnOldDrain)
    {
        var sim = new SimulatedNativeBridge
        {
            FailPlayAudio3d = true,
            SimulatedCameraState = new CameraState(
                true,
                new WorldPosition3D(0f, -100f, 100f),
                new WorldPosition3D(0f, 0f, 0f),
                1f, -1f, 1f, 1f, 1920f, 1080f,
                CameraState.Invalid.ViewProjectionMatrix),
        };

        var audio = new AudioService(sim);
        AudioChannelHandle ch1 = audio.PlaySoundAtPosition("Audio/Mods/Test/old.ogg", 0f, 0f, 0f, volume: 0.8f, maxDistance: 500f, loop: true);
        Assert.True(ch1.Value > 0);

        using var enteredOldDrain = new ManualResetEventSlim(false);
        using var allowOldDrainToFinish = new ManualResetEventSlim(false);
        using var enteredNewDrain = new ManualResetEventSlim(false);
        using var allowNewDrainToFinish = new ManualResetEventSlim(false);
        int oldCalls = 0;
        int stalePendingCalls = 0;
        int newVolCalls = 0;

        sim.OnBeforeSetAudioVolume = (handle, vol) =>
        {
            if (handle == ch1.Value && MathF.Abs(vol - 0.1f) < 1e-4f && Interlocked.Increment(ref oldCalls) == 1)
            {
                enteredOldDrain.Set();
                Assert.True(allowOldDrainToFinish.Wait(TimeSpan.FromSeconds(5)));
                if (throwOnOldDrain)
                {
                    throw new InvalidOperationException("stale drain failure");
                }
            }
            else if (handle == ch1.Value && MathF.Abs(vol - 0.2f) < 1e-4f)
            {
                Interlocked.Increment(ref stalePendingCalls);
            }
            else if (handle == ch1.Value && MathF.Abs(vol - 0.9f) < 1e-4f)
            {
                if (Interlocked.Increment(ref newVolCalls) == 1)
                {
                    enteredNewDrain.Set();
                    Assert.True(allowNewDrainToFinish.Wait(TimeSpan.FromSeconds(5)));
                }
            }
        };

        // Start a drain on ch1 that will block inside bridge.SetAudioVolume(ch1, 0.1f).
        Task oldDrain = Task.Run(() => audio.SetChannelVolume(ch1.Value, 0.1f));
        Assert.True(enteredOldDrain.Wait(TimeSpan.FromSeconds(5)));

        // Queue a pending update (0.2f) onto ch1's in-flight sync so oldSync.HasPending == true.
        audio.SetChannelVolume(ch1.Value, 0.2f);

        // Stop ch1 and recycle the exact same handle id for a new channel with volume 0.9f.
        audio.StopChannel(ch1.Value);
        System.Reflection.FieldInfo? nextChField = typeof(SimulatedNativeBridge).GetField(
            "_nextAudioChannel",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(nextChField);
        nextChField!.SetValue(sim, ch1.Value);

        AudioChannelHandle ch2 = audio.PlaySoundAtPosition("Audio/Mods/Test/new.ogg", 0f, 0f, 0f, volume: 0.9f, maxDistance: 500f, loop: true);
        Assert.Equal(ch1.Value, ch2.Value);

        // Hold an active newSync entry in _volumeSync[ch2.Value] while oldDrain finishes,
        // so removing ReferenceEquals(cur, sync) in try/catch would still match TryGetValue.
        Task newDrain = Task.Run(() => audio.SetChannelVolume(ch2.Value, 0.9f));
        Assert.True(enteredNewDrain.Wait(TimeSpan.FromSeconds(5)));

        // Release oldDrain: it must neither loop to apply stale pending (0.2f) nor overwrite
        // ch2.LastAppliedVolume (to 0.1f on success or NaN on throw).
        allowOldDrainToFinish.Set();
        if (throwOnOldDrain)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => oldDrain.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        else
        {
            await oldDrain.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.Equal(0, stalePendingCalls);

        // Verify ch2.LastAppliedVolume stayed 0.9f before releasing newDrain.
        System.Reflection.FieldInfo? spatialField = typeof(AudioService).GetField(
            "_spatialChannels",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(spatialField);
        var spatialDict = (System.Collections.IDictionary)spatialField!.GetValue(audio)!;
        object? ch2State = spatialDict[ch2.Value];
        Assert.NotNull(ch2State);
        System.Reflection.PropertyInfo? lastAppliedProp = ch2State!.GetType().GetProperty("LastAppliedVolume");
        Assert.NotNull(lastAppliedProp);
        float lastApplied = (float)lastAppliedProp!.GetValue(ch2State)!;
        Assert.Equal(0.9f, lastApplied);

        // Stationary tick must not see a dirty/NaN LastAppliedVolume or queue a spurious SetAudioVolume call.
        audio.TickSpatialChannels();
        allowNewDrainToFinish.Set();
        await newDrain.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, newVolCalls);
        Assert.True(sim.TryGetSimulatedAudioChannel(ch2.Value, out _, out _, out float realBridgeVol, out _, out bool realActive));
        Assert.True(realActive);
        Assert.Equal(0.9f, realBridgeVol, 4);
    }

    [Fact]
    public async Task AudioService_RecycledHandle_OldDrainRepairsBridgeVolumeWithoutSecondWrite()
    {
        var sim = new SimulatedNativeBridge
        {
            FailPlayAudio3d = true,
            SimulatedCameraState = new CameraState(
                true,
                new WorldPosition3D(0f, -100f, 100f),
                new WorldPosition3D(0f, 0f, 0f),
                1f, -1f, 1f, 1f, 1920f, 1080f,
                CameraState.Invalid.ViewProjectionMatrix),
        };
        // Exercise late-write repair for a bridge without conditional writes.
        var audio = new AudioService(new UnsupportedQueryAudioBridge(sim));
        AudioChannelHandle ch1 = audio.PlaySoundAtPosition("Audio/Mods/Test/old.ogg", 0f, 0f, 0f, volume: 0.8f, maxDistance: 500f, loop: true);

        using var enteredOldDrain = new ManualResetEventSlim(false);
        using var allowOldDrainToFinish = new ManualResetEventSlim(false);
        sim.OnBeforeSetAudioVolume = (handle, vol) =>
        {
            if (handle == ch1.Value && MathF.Abs(vol - 0.1f) < 1e-4f)
            {
                enteredOldDrain.Set();
                Assert.True(allowOldDrainToFinish.Wait(TimeSpan.FromSeconds(5)));
            }
        };

        Task oldDrain = Task.Run(() => audio.SetChannelVolume(ch1.Value, 0.1f));
        Assert.True(enteredOldDrain.Wait(TimeSpan.FromSeconds(5)));

        audio.StopChannel(ch1.Value);
        System.Reflection.FieldInfo? nextChField = typeof(SimulatedNativeBridge).GetField(
            "_nextAudioChannel",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        nextChField!.SetValue(sim, ch1.Value);

        AudioChannelHandle ch2 = audio.PlaySoundAtPosition("Audio/Mods/Test/new.ogg", 0f, 0f, 0f, volume: 0.9f, maxDistance: 500f, loop: true);
        Assert.Equal(ch1.Value, ch2.Value);

        // No replacement drain is started: oldDrain alone must repair the bridge volume back to 0.9f.
        allowOldDrainToFinish.Set();
        await oldDrain.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(sim.TryGetSimulatedAudioChannel(ch2.Value, out _, out _, out float realBridgeVol, out _, out bool realActive));
        Assert.True(realActive);
        Assert.Equal(0.9f, realBridgeVol, 4);
    }

    [Fact]
    public void AudioService_SetChannelPosition_DoesNotResurrectStopped2dChannel()
    {
        var sim = new SimulatedNativeBridge();
        var audio = new AudioService(sim);
        int ch = audio.PlaySoundFile("Audio/Mods/Test/sfx.ogg", 0.7f, loop: false);
        Assert.Equal(1, audio.ActiveChannelCount);
        audio.StopChannel(ch);
        Assert.Equal(0, audio.ActiveChannelCount);
        audio.SetChannelPosition(new AudioChannelHandle(ch), 10f, 20f, 0f, 500f);
        Assert.Equal(0, audio.ActiveChannelCount);
        Assert.Equal(0, audio.SpatialChannelCount);
    }

    [Fact]
    public async Task AudioService_OverlappingStops_ThrowAfterPeerSuccess_DoesNotRestoreChannel()
    {
        var sim = new SimulatedNativeBridge { FailPlayAudio3d = true };
        var audio = new AudioService(sim);
        AudioChannelHandle ch = audio.PlaySoundAtPosition("Audio/Mods/Test/loop.ogg", 0f, 0f, 0f, volume: 0.8f, maxDistance: 500f, loop: true);

        using var firstEntered = new ManualResetEventSlim(false);
        using var allowFirstThrow = new ManualResetEventSlim(false);
        int stopCalls = 0;
        sim.OnBeforeStopAudio = handle =>
        {
            if (handle == ch.Value && Interlocked.Increment(ref stopCalls) == 1)
            {
                firstEntered.Set();
                Assert.True(allowFirstThrow.Wait(TimeSpan.FromSeconds(5)));
                throw new InvalidOperationException("first stop failed after peer succeeded");
            }
        };

        Task firstStop = Task.Run(() => audio.StopChannel(ch.Value));
        Assert.True(firstEntered.Wait(TimeSpan.FromSeconds(5)));

        // Second overlapping stop succeeds.
        audio.StopChannel(ch.Value);
        allowFirstThrow.Set();
        await Assert.ThrowsAsync<InvalidOperationException>(() => firstStop.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Equal(0, audio.ActiveChannelCount);
        Assert.Equal(0, audio.SpatialChannelCount);
    }

    [Fact]
    public async Task AudioService_OverlappingStops_FailureFirstThenPeerSuccess_DoesNotRestoreChannel()
    {
        var sim = new SimulatedNativeBridge { FailPlayAudio3d = true };
        var audio = new AudioService(sim);
        AudioChannelHandle ch = audio.PlaySoundAtPosition("Audio/Mods/Test/loop.ogg", 0f, 0f, 0f, volume: 0.8f, maxDistance: 500f, loop: true);

        using var firstEntered = new ManualResetEventSlim(false);
        using var secondEntered = new ManualResetEventSlim(false);
        using var allowFirstThrow = new ManualResetEventSlim(false);
        using var allowSecondSucceed = new ManualResetEventSlim(false);
        int stopCalls = 0;
        sim.OnBeforeStopAudio = handle =>
        {
            if (handle != ch.Value) return;
            int n = Interlocked.Increment(ref stopCalls);
            if (n == 1)
            {
                firstEntered.Set();
                Assert.True(allowFirstThrow.Wait(TimeSpan.FromSeconds(5)));
                throw new InvalidOperationException("first stop threw before peer finished");
            }
            if (n == 2)
            {
                secondEntered.Set();
                Assert.True(allowSecondSucceed.Wait(TimeSpan.FromSeconds(5)));
            }
        };

        Task firstStop = Task.Run(() => audio.StopChannel(ch.Value));
        Assert.True(firstEntered.Wait(TimeSpan.FromSeconds(5)));

        Task secondStop = Task.Run(() => audio.StopChannel(ch.Value));
        Assert.True(secondEntered.Wait(TimeSpan.FromSeconds(5)));

        allowFirstThrow.Set();
        await Assert.ThrowsAsync<InvalidOperationException>(() => firstStop.WaitAsync(TimeSpan.FromSeconds(5)));

        allowSecondSucceed.Set();
        await secondStop.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, audio.ActiveChannelCount);
        Assert.Equal(0, audio.SpatialChannelCount);
    }

    [Fact]
    public async Task AudioService_StopChannel_SupersededByRecycle_DoesNotResurrectOldGeneration()
    {
        var sim = new SimulatedNativeBridge { FailPlayAudio3d = true };
        var audio = new AudioService(sim);
        int ch1 = audio.PlaySoundFile("Audio/Mods/Test/a.ogg", 0.6f, loop: true);

        using var oldStopEntered = new ManualResetEventSlim(false);
        using var allowOldStopThrow = new ManualResetEventSlim(false);
        int stopCalls = 0;
        sim.OnBeforeStopAudio = handle =>
        {
            if (handle == ch1 && Interlocked.Increment(ref stopCalls) == 1)
            {
                oldStopEntered.Set();
                Assert.True(allowOldStopThrow.Wait(TimeSpan.FromSeconds(5)));
                throw new InvalidOperationException("old stop failed");
            }
        };

        Task oldStop = Task.Run(() => audio.StopChannel(ch1));
        Assert.True(oldStopEntered.Wait(TimeSpan.FromSeconds(5)));

        System.Reflection.FieldInfo? nextChField = typeof(SimulatedNativeBridge).GetField(
            "_nextAudioChannel",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        nextChField!.SetValue(sim, ch1);

        int ch2 = audio.PlaySoundFile("Audio/Mods/Test/b.ogg", 0.9f, loop: false);
        Assert.Equal(ch1, ch2);
        audio.StopChannel(ch2);

        allowOldStopThrow.Set();
        await Assert.ThrowsAsync<InvalidOperationException>(() => oldStop.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Equal(0, audio.ActiveChannelCount);
        Assert.Equal(0, audio.SpatialChannelCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AudioService_RecycledOrdinary2dChannel_OldDrainRepairsBridgeVolume(bool beforePublication)
    {
        var sim = new SimulatedNativeBridge();
        // Exercise late-write repair for a bridge without conditional writes.
        var bridge = new UnsupportedQueryAudioBridge(sim);
        var audio = new AudioService(bridge);
        int ch1 = audio.PlaySoundFile("Audio/Mods/Test/old2d.ogg", 0.8f, loop: true);

        using var enteredOldDrain = new ManualResetEventSlim(false);
        using var allowOldDrainToFinish = new ManualResetEventSlim(false);
        sim.OnBeforeSetAudioVolume = (handle, vol) =>
        {
            if (handle == ch1 && MathF.Abs(vol - 0.1f) < 1e-4f)
            {
                enteredOldDrain.Set();
                Assert.True(allowOldDrainToFinish.Wait(TimeSpan.FromSeconds(5)));
            }
        };

        using var finished = new ManualResetEventSlim(false);
        Task oldDrain = Task.Run(() =>
        {
            try { audio.SetChannelVolume(ch1, 0.1f); }
            finally { finished.Set(); }
        });
        Assert.True(enteredOldDrain.Wait(TimeSpan.FromSeconds(5)));

        audio.StopChannel(ch1);
        System.Reflection.FieldInfo? nextChField = typeof(SimulatedNativeBridge).GetField(
            "_nextAudioChannel",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        nextChField!.SetValue(sim, ch1);

        if (beforePublication)
        {
            bridge.OnReturningPlay = _ =>
            {
                allowOldDrainToFinish.Set();
                Assert.True(finished.Wait(TimeSpan.FromSeconds(5)));
            };
        }
        int ch2 = audio.PlaySoundFile("Audio/Mods/Test/new2d.ogg", 0.9f, loop: true);
        Assert.Equal(ch1, ch2);

        allowOldDrainToFinish.Set();
        await oldDrain.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(sim.TryGetSimulatedAudioChannel(ch2, out _, out _, out float realVol, out _, out bool active));
        Assert.True(active);
        Assert.Equal(0.9f, realVol, 4);
    }

    [Fact]
    public void AudioService_SetChannelPosition_Stale2dDoesNotMutateRecycledFallbackSpatialChannel()
    {
        var sim = new SimulatedNativeBridge
        {
            FailPlayAudio3d = true,
            SimulatedCameraState = new CameraState(
                true,
                new WorldPosition3D(0f, -100f, 100f),
                new WorldPosition3D(0f, 0f, 0f),
                1f, -1f, 1f, 1f, 1920f, 1080f,
                CameraState.Invalid.ViewProjectionMatrix),
        };
        var audio = new AudioService(sim);
        int ch1 = audio.PlaySoundFile("Audio/Mods/Test/a2d.ogg", 0.5f, loop: true);

        bool recycled = false;
        sim.OnBeforeGetCameraState = () =>
        {
            if (recycled) return;
            recycled = true;
            audio.StopChannel(ch1);
            System.Reflection.FieldInfo? nextChField = typeof(SimulatedNativeBridge).GetField(
                "_nextAudioChannel",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            nextChField!.SetValue(sim, ch1);
            audio.PlaySoundAtPosition("Audio/Mods/Test/new_spatial.ogg", 100f, 200f, 0f, volume: 0.9f, maxDistance: 600f, loop: true);
        };

        audio.SetChannelPosition(new AudioChannelHandle(ch1), 1f, 2f, 3f, 250f);

        Assert.True(audio.TryGetSpatialChannelStateForTests(ch1, out float x, out float y, out float z, out float baseVol, out float maxDist));
        Assert.Equal(100f, x);
        Assert.Equal(200f, y);
        Assert.Equal(0f, z);
        Assert.Equal(0.9f, baseVol, 4);
        Assert.Equal(600f, maxDist);
    }

    [Fact]
    public void AudioService_TickSpatialChannels_IsolatesThrowingNative3dRetry_AndPrunesCompleted2d()
    {
        var sim = new SimulatedNativeBridge
        {
            SimulatedCameraState = new CameraState(
                true,
                new WorldPosition3D(0f, -100f, 100f),
                new WorldPosition3D(0f, 0f, 0f),
                1f, -1f, 1f, 1f, 1920f, 1080f,
                CameraState.Invalid.ViewProjectionMatrix),
        };
        var audio = new AudioService(sim);
        AudioChannelHandle ch3d = audio.PlaySoundAtPosition("Audio/Mods/Test/n3d.ogg", 0f, 0f, 0f, volume: 0.8f, maxDistance: 500f, loop: true);
        int ch2d = audio.PlayEvent("event:/test/oneshot", 0.5f);
        Assert.Equal(2, audio.ActiveChannelCount);

        // Fail initial SetChannelVolume so LastAppliedVolume becomes NaN, then throw on tick retry.
        sim.OnTrySetAudioVolume = (h, _) => h != ch3d.Value;
        audio.SetChannelVolume(ch3d.Value, 0.4f);
        sim.OnBeforeSetAudioVolume = (h, _) =>
        {
            if (h == ch3d.Value) throw new InvalidOperationException("retry boom");
        };
        sim.StopAudio(ch2d);

        // Tick must not throw and must prune the naturally ended 2D one-shot channel.
        audio.TickSpatialChannels();
        Assert.Equal(1, audio.ActiveChannelCount);
        Assert.Equal(1, audio.SpatialChannelCount);
    }

    [Fact]
    public void SimulatedNativeBridge_3dTo2dReuse_ClearsSpatialMetadata_AndRejectsInactiveAndDisposed()
    {
        var sim = new SimulatedNativeBridge();
        int h = sim.PlayAudio3d("Audio/Mods/Test/a.ogg", 100f, 0f, 0f, 0.8f, 10f, 500f, loop: true);
        Assert.True(sim.SetAudioChannel3d(h, 200f, 0f, 0f, 10f, 500f));
        sim.StopAudio(h);
        Assert.False(sim.SetAudioChannel3d(h, 0f, 0f, 0f, 10f, 500f));

        System.Reflection.FieldInfo? nextChField = typeof(SimulatedNativeBridge).GetField(
            "_nextAudioChannel",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        nextChField!.SetValue(sim, h);

        int h2 = sim.PlayAudio("Audio/Mods/Test/b.ogg", isFmodEvent: false, volume: 0.6f, loop: false);
        Assert.Equal(h, h2);
        Assert.True(sim.TrySetAudioVolume(h2, 0.5f));
        Assert.True(sim.TryGetSimulatedAudioChannel(h2, out _, out _, out float vol, out _, out bool active));
        Assert.True(active);
        Assert.Equal(0.5f, vol, 4);

        sim.Dispose();
        Assert.Equal(0, sim.PlayAudio("Audio/Mods/Test/c.ogg", isFmodEvent: false, volume: 0.5f));
        Assert.Equal(0, sim.PlayAudio3d("Audio/Mods/Test/c.ogg", 0f, 0f, 0f, 0.5f, 10f, 500f, false));
        Assert.False(sim.SetAudioChannel3d(h2, 0f, 0f, 0f, 10f, 500f));
        Assert.False(sim.IsAudioPlaying(h2));
    }

    [Fact]
    public void AudioService_PlaySoundAtPosition_FmodEventReplacesLastNative3d_ClearsCachedListener()
    {
        var sim = new SimulatedNativeBridge
        {
            SimulatedCameraState = new CameraState(
                true,
                new WorldPosition3D(0f, -100f, 100f),
                new WorldPosition3D(0f, 0f, 0f),
                1f, -1f, 1f, 1f, 1920f, 1080f,
                CameraState.Invalid.ViewProjectionMatrix),
        };
        var audio = new AudioService(sim);
        AudioChannelHandle ch1 = audio.PlaySoundAtPosition("Audio/Mods/Test/n3d.ogg", 0f, 0f, 0f, volume: 0.8f, maxDistance: 500f, loop: true);
        Assert.True(audio.HasLastListenerForTests);

        System.Reflection.FieldInfo? nextChField = typeof(SimulatedNativeBridge).GetField(
            "_nextAudioChannel",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        nextChField!.SetValue(sim, ch1.Value);

        AudioChannelHandle ch2 = audio.PlaySoundAtPosition("event:/test/replace", 0f, 0f, 0f, volume: 0.8f, maxDistance: 500f, loop: false);
        Assert.Equal(ch1.Value, ch2.Value);
        Assert.False(audio.HasLastListenerForTests);
    }

    [Fact]
    public void AudioService_StopChannel_RemovesTrackingBeforeStopAudioAndReleasesGate()
    {
        var sim = new SimulatedNativeBridge
        {
            FailPlayAudio3d = true,
            SimulatedCameraState = new CameraState(
                true,
                new WorldPosition3D(0f, -100f, 100f),
                new WorldPosition3D(0f, 0f, 0f),
                1f, -1f, 1f, 1f, 1920f, 1080f,
                CameraState.Invalid.ViewProjectionMatrix),
        };
        var audio = new AudioService(sim);

        AudioChannelHandle ch = audio.PlaySoundAtPosition("Audio/Mods/Test/stop-order.ogg", 0f, 0f, 0f, volume: 0.7f, maxDistance: 500f, loop: true);
        Assert.True(ch.Value > 0);
        Assert.Equal(1, audio.SpatialChannelCount);

        FieldInfo? gateField = typeof(AudioService).GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(gateField);
        object gateObj = gateField!.GetValue(audio)!;

        int stopAudioCalls = 0;
        bool sawTrackingRemovedInsideStop = false;
        bool gateUnheldCrossThread = false;
        sim.OnBeforeStopAudio = handle =>
        {
            stopAudioCalls++;
            // Verify _gate is genuinely NOT held using a separate thread (Lock.TryEnter from another thread).
            gateUnheldCrossThread = Task.Run(() =>
            {
                if (gateObj is Lock l)
                {
                    if (!l.TryEnter(0))
                    {
                        return false;
                    }
                    l.Exit();
                    return true;
                }

                bool entered = Monitor.TryEnter(gateObj, 0);
                if (entered)
                {
                    Monitor.Exit(gateObj);
                }
                return entered;
            }).GetAwaiter().GetResult();

            sawTrackingRemovedInsideStop =
                handle == ch.Value &&
                !audio.TryGetSpatialChannelStateForTests(handle, out _, out _, out _, out _, out _) &&
                audio.SpatialChannelCount == 0;
        };

        audio.StopChannel(ch.Value);
        Assert.Equal(1, stopAudioCalls);
        Assert.True(gateUnheldCrossThread);
        Assert.True(sawTrackingRemovedInsideStop);
    }

    [Fact]
    public async Task AudioService_StopChannel_ThrowingStopRestoresTrackingAndBlocksResurrection()
    {
        var sim = new SimulatedNativeBridge
        {
            FailPlayAudio3d = true,
            SimulatedCameraState = new CameraState(
                true,
                new WorldPosition3D(0f, -100f, 100f),
                new WorldPosition3D(0f, 0f, 0f),
                1f, -1f, 1f, 1f, 1920f, 1080f,
                CameraState.Invalid.ViewProjectionMatrix),
        };
        var audio = new AudioService(sim);
        AudioChannelHandle ch = audio.PlaySoundAtPosition("Audio/Mods/Test/throw-stop.ogg", 0f, 0f, 0f, volume: 0.7f, maxDistance: 500f, loop: true);
        Assert.True(ch.Value > 0);

        using var inStop = new ManualResetEventSlim(false);
        using var allowStopThrow = new ManualResetEventSlim(false);
        sim.OnBeforeStopAudio = _ =>
        {
            inStop.Set();
            Assert.True(allowStopThrow.Wait(TimeSpan.FromSeconds(5)));
            throw new InvalidOperationException("stop failed");
        };

        Task stopTask = Task.Run(() => audio.StopChannel(ch.Value));
        Assert.True(inStop.Wait(TimeSpan.FromSeconds(5)));

        // Concurrent SetChannelPosition while StopAudio is in flight must NOT resurrect the stopping channel.
        audio.SetChannelPosition(ch, 100f, 0f, 0f, maxDistance: 500f);
        Assert.Equal(0, audio.SpatialChannelCount);

        allowStopThrow.Set();
        await Assert.ThrowsAsync<InvalidOperationException>(() => stopTask.WaitAsync(TimeSpan.FromSeconds(5)));

        // After StopAudio threw, tracking is restored so the still-playing channel is not orphaned.
        Assert.Equal(1, audio.SpatialChannelCount);
        Assert.True(sim.IsAudioPlaying(ch.Value));

        sim.OnBeforeStopAudio = null;
        audio.StopChannel(ch.Value);
        Assert.Equal(0, audio.SpatialChannelCount);
        Assert.False(sim.IsAudioPlaying(ch.Value));
    }

    [Fact]
    public void AudioService_SetChannelVolume_RecycledNative3dDuringListenerReadIsNotOverwritten()
    {
        var sim = new SimulatedNativeBridge
        {
            FailPlayAudio3d = true,
            SimulatedCameraState = new CameraState(
                true,
                new WorldPosition3D(0f, -100f, 100f),
                new WorldPosition3D(0f, 0f, 0f),
                1f, -1f, 1f, 1f, 1920f, 1080f,
                CameraState.Invalid.ViewProjectionMatrix),
        };
        var audio = new AudioService(sim);
        AudioChannelHandle ch1 = audio.PlaySoundAtPosition("Audio/Mods/Test/fallback.ogg", 250f, 0f, 0f, volume: 0.8f, maxDistance: 500f, loop: true);
        int reusedHandle = ch1.Value;

        FieldInfo? nextChField = typeof(SimulatedNativeBridge).GetField("_nextAudioChannel", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(nextChField);

        bool recycled = false;
        sim.OnBeforeGetCameraState = () =>
        {
            if (recycled)
            {
                return;
            }
            recycled = true;
            audio.StopChannel(reusedHandle);
            sim.FailPlayAudio3d = false;
            nextChField!.SetValue(sim, reusedHandle);
            AudioChannelHandle ch2 = audio.PlaySoundAtPosition("Audio/Mods/Test/native3d.ogg", 0f, 0f, 0f, volume: 0.9f, maxDistance: 500f, loop: true);
            Assert.Equal(reusedHandle, ch2.Value);
            Assert.True(sim.IsSimulatedAudioChannel3d(reusedHandle));
        };

        audio.SetChannelVolume(reusedHandle, 0.2f);
        Assert.True(recycled);
        Assert.True(audio.TryGetSpatialChannelBaseVolumeForTests(reusedHandle, out float baseVol));
        Assert.Equal(0.9f, baseVol, 4);
    }

    [Fact]
    public void AudioService_TickSpatialChannels_RetriesFailedNative3dVolumeWrite()
    {
        var sim = new SimulatedNativeBridge
        {
            FailPlayAudio3d = false,
            SimulatedCameraState = new CameraState(
                true,
                new WorldPosition3D(0f, -100f, 100f),
                new WorldPosition3D(0f, 0f, 0f),
                1f, -1f, 1f, 1f, 1920f, 1080f,
                CameraState.Invalid.ViewProjectionMatrix),
        };
        var audio = new AudioService(sim);
        AudioChannelHandle ch = audio.PlaySoundAtPosition("Audio/Mods/Test/native3d-retry.ogg", 0f, 0f, 0f, volume: 0.8f, maxDistance: 500f, loop: true);
        Assert.True(sim.IsSimulatedAudioChannel3d(ch.Value));

        int attempts = 0;
        sim.OnTrySetAudioVolume = (_, _) => Interlocked.Increment(ref attempts) != 1;
        audio.SetChannelVolume(ch.Value, 0.35f);
        Assert.Equal(1, attempts);

        audio.TickSpatialChannels();
        Assert.Equal(2, attempts);
        Assert.True(sim.TryGetSimulatedAudioChannel(ch.Value, out _, out _, out float simVol, out _, out _));
        Assert.Equal(0.35f, simVol, 4);
    }

    [Fact]
    public void AudioService_PlaySoundFile_ZeroHandleIsIgnoredAndReuseEvictsStaleSpatial()
    {
        var sim = new SimulatedNativeBridge
        {
            FailPlayAudio3d = true,
            SimulatedCameraState = new CameraState(
                true,
                new WorldPosition3D(0f, -100f, 100f),
                new WorldPosition3D(0f, 0f, 0f),
                1f, -1f, 1f, 1f, 1920f, 1080f,
                CameraState.Invalid.ViewProjectionMatrix),
        };
        var audio = new AudioService(sim);

        sim.FailPlayAudio = true;
        Assert.Equal(0, audio.PlaySoundFile("Audio/Mods/Test/missing.ogg"));
        Assert.Equal(0, audio.ActiveChannelCount);
        sim.FailPlayAudio = false;

        AudioChannelHandle ch = audio.PlaySoundAtPosition("Audio/Mods/Test/stale3d.ogg", 0f, 0f, 0f, volume: 0.8f, maxDistance: 500f, loop: true);
        Assert.Equal(1, audio.SpatialChannelCount);

        // Reuse the same id as a 2D sound without a prior TickSpatialChannels prune.
        FieldInfo? nextChField = typeof(SimulatedNativeBridge).GetField("_nextAudioChannel", BindingFlags.Instance | BindingFlags.NonPublic);
        nextChField!.SetValue(sim, ch.Value);
        int h2d = audio.PlaySoundFile("Audio/Mods/Test/reused2d.ogg", volume: 0.6f);
        Assert.Equal(ch.Value, h2d);
        Assert.Equal(0, audio.SpatialChannelCount);
        Assert.Equal(1, audio.ActiveChannelCount);
    }

    [Fact]
    public void SimulatedNativeBridge_TrySetAudioVolume_RejectsInvalidUnknownAndStoppedChannels()
    {
        var sim = new SimulatedNativeBridge();
        Assert.False(sim.TrySetAudioVolume(0, 0.5f));
        Assert.False(sim.TrySetAudioVolume(-1, 0.5f));
        Assert.False(sim.TrySetAudioVolume(99999, 0.5f));

        int ch = sim.PlayAudio("Audio/Mods/Test/sim-vol.ogg", isFmodEvent: false, volume: 0.7f, loop: true);
        Assert.True(sim.TrySetAudioVolume(ch, 0.4f));
        sim.StopAudio(ch);
        Assert.False(sim.TrySetAudioVolume(ch, 0.9f));
        Assert.True(sim.TryGetSimulatedAudioChannel(ch, out _, out _, out float vol, out _, out bool active));
        Assert.False(active);
        Assert.Equal(0.4f, vol, 4);
    }

    [Fact]
    public void AudioService_FirstPositionPreservesVolumeChangedDuringListenerRead()
    {
        var sim = new SimulatedNativeBridge();
        var audio = new AudioService(sim);
        int channel = audio.PlaySoundFile("Audio/Mods/Test/attach.ogg", 0.8f, loop: true);
        sim.OnBeforeGetCameraState = () => audio.SetChannelVolume(channel, 0.2f);

        audio.SetChannelPosition(new AudioChannelHandle(channel), 0f, 0f, 0f);

        Assert.True(audio.TryGetSpatialChannelStateForTests(channel, out _, out _, out _, out float gain, out _));
        Assert.Equal(0.2f, gain, 4);
        audio.StopChannel(channel);
    }

    [Fact]
    public async Task AudioService_SetChannelVolume_UntrackedSerializesWithSetChannelPositionAndStop()
    {
        var sim = new SimulatedNativeBridge
        {
            FailPlayAudio3d = true,
            SimulatedCameraState = new CameraState(
                true,
                new WorldPosition3D(0f, -100f, 100f),
                new WorldPosition3D(0f, 0f, 0f),
                1f, -1f, 1f, 1f, 1920f, 1080f,
                CameraState.Invalid.ViewProjectionMatrix),
        };
        var audio = new AudioService(sim);

        // Create a 2D (untracked in _spatialChannels) channel.
        int handle = audio.PlaySoundFile("Audio/Mods/Test/untracked.ogg", volume: 0.8f, loop: true);
        Assert.True(handle > 0);
        Assert.Equal(0, audio.SpatialChannelCount);

        using var enteredFirst = new ManualResetEventSlim(false);
        using var allowFirstToFinish = new ManualResetEventSlim(false);
        int activeCalls = 0;
        int maxConcurrentCalls = 0;
        var seenVolumes = new List<float>();

        sim.OnTrySetAudioVolume = (ch, vol) =>
        {
            if (ch != handle)
            {
                return true;
            }

            int now = Interlocked.Increment(ref activeCalls);
            bool first;
            lock (seenVolumes)
            {
                if (now > maxConcurrentCalls)
                {
                    maxConcurrentCalls = now;
                }
                seenVolumes.Add(vol);
                first = seenVolumes.Count == 1;
            }

            if (first)
            {
                enteredFirst.Set();
                Assert.True(allowFirstToFinish.Wait(TimeSpan.FromSeconds(5)));
            }

            Interlocked.Decrement(ref activeCalls);
            return true;
        };

        Task volTask = Task.Run(() => audio.SetChannelVolume(handle, 0.3f));
        Assert.True(enteredFirst.Wait(TimeSpan.FromSeconds(5)));

        // Concurrent SetChannelPosition on the previously untracked handle must serialize behind the active volume drain.
        audio.SetChannelPosition(new AudioChannelHandle(handle), 250f, 0f, 0f, maxDistance: 500f);
        allowFirstToFinish.Set();
        await volTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, maxConcurrentCalls);
        Assert.Equal(2, seenVolumes.Count);
        Assert.Equal(0.3f, seenVolumes[0], 4);
        // First spatial attachment must attenuate the requested gain, not reset it to unity.
        Assert.Equal(0.15f, seenVolumes[1], 4);

        audio.StopChannel(handle);

        // Stop on an untracked in-flight drain must cancel any pending volume write.
        int handle2 = audio.PlaySoundFile("Audio/Mods/Test/untracked-stop.ogg", volume: 0.8f, loop: true);
        using var enteredStopTest = new ManualResetEventSlim(false);
        using var allowStopTest = new ManualResetEventSlim(false);
        var stopVolumes = new List<float>();
        sim.OnTrySetAudioVolume = (ch, vol) =>
        {
            if (ch == handle2)
            {
                lock (stopVolumes)
                {
                    stopVolumes.Add(vol);
                }

                if (MathF.Abs(vol - 0.15f) < 1e-4f)
                {
                    enteredStopTest.Set();
                    Assert.True(allowStopTest.Wait(TimeSpan.FromSeconds(5)));
                }
            }

            return true;
        };

        Task drain2 = Task.Run(() => audio.SetChannelVolume(handle2, 0.15f));
        Assert.True(enteredStopTest.Wait(TimeSpan.FromSeconds(5)));
        audio.SetChannelVolume(handle2, 0.45f);
        audio.StopChannel(handle2);
        allowStopTest.Set();
        await drain2.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Single(stopVolumes);
        Assert.Equal(0.15f, stopVolumes[0], 4);
    }

    [Fact]
    public void AudioService_TrySetAudioVolumeFailure_InvalidatesLastAppliedVolumeAndRetries()
    {
        var sim = new SimulatedNativeBridge
        {
            FailPlayAudio3d = true,
            SimulatedCameraState = new CameraState(
                true,
                new WorldPosition3D(0f, -100f, 100f),
                new WorldPosition3D(0f, 0f, 0f),
                1f, -1f, 1f, 1f, 1920f, 1080f,
                CameraState.Invalid.ViewProjectionMatrix),
        };
        var audio = new AudioService(sim);

        AudioChannelHandle ch = audio.PlaySoundAtPosition("Audio/Mods/Test/fail-return.ogg", 0f, 0f, 0f, volume: 0.8f, maxDistance: 500f, loop: true);
        Assert.True(ch.Value > 0);

        int attempt = 0;
        sim.OnTrySetAudioVolume = (_, _) => Interlocked.Increment(ref attempt) != 1;

        audio.SetChannelPosition(ch, 250f, 0f, 0f, maxDistance: 500f);
        Assert.Equal(1, attempt);

        FieldInfo? spatialField = typeof(AudioService).GetField("_spatialChannels", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(spatialField);
        var spatialDict = (System.Collections.IDictionary)spatialField!.GetValue(audio)!;
        object? stateAfterFail = spatialDict[ch.Value];
        Assert.NotNull(stateAfterFail);
        float lastAppliedAfterFail = (float)stateAfterFail!.GetType().GetProperty("LastAppliedVolume")!.GetValue(stateAfterFail)!;
        Assert.True(float.IsNaN(lastAppliedAfterFail));

        audio.TickSpatialChannels();
        Assert.Equal(2, attempt);
        object? stateAfterRetry = spatialDict[ch.Value];
        Assert.NotNull(stateAfterRetry);
        float lastAppliedAfterRetry = (float)stateAfterRetry!.GetType().GetProperty("LastAppliedVolume")!.GetValue(stateAfterRetry)!;
        Assert.Equal(0.4f, lastAppliedAfterRetry, 4);
    }

    private static NmStatus s_mockAudioSetVolumeStatus = NmStatus.Ok;
    private static int s_mockAudioSetVolumeCalls;
    private static float s_mockAudioSetVolumeLast;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static NmStatus MockAudioSetVolume(int channelHandle, float volume)
    {
        s_mockAudioSetVolumeCalls++;
        s_mockAudioSetVolumeLast = volume;
        return s_mockAudioSetVolumeStatus;
    }

    [Fact]
    public unsafe void NativeShimBridge_TrySetAudioVolume_ChecksNmStatusAndNullSlot()
    {
        s_mockAudioSetVolumeCalls = 0;
        s_mockAudioSetVolumeLast = -1f;
        s_mockAudioSetVolumeStatus = NmStatus.ErrInvalidArg;

        NmAbiTable table = default;
        table.StructSize = (uint)sizeof(NmAbiTable);
        table.AbiVersion = NativeShimConstants.AbiVersion;
        table.AudioSetVolume = &MockAudioSetVolume;
        var bridge = new NativeShimBridge((nint)(&table));

        Assert.False(bridge.TrySetAudioVolume(42, 0.5f));
        Assert.Equal(1, s_mockAudioSetVolumeCalls);
        Assert.Equal(0.5f, s_mockAudioSetVolumeLast, 4);

        s_mockAudioSetVolumeStatus = NmStatus.Ok;
        Assert.True(bridge.TrySetAudioVolume(42, float.NaN));
        Assert.Equal(0f, s_mockAudioSetVolumeLast);
        Assert.True(bridge.TrySetAudioVolume(42, float.PositiveInfinity));
        Assert.Equal(0f, s_mockAudioSetVolumeLast);

        // Failed PlayAudio must return 0 (never a colliding synthetic ID).
        Assert.Equal(0, bridge.PlayAudio("Audio/Mods/Test/nope.ogg", isFmodEvent: false, volume: 0.5f, loop: false));

        Assert.False(bridge.TrySetAudioVolume(0, 0.5f));
        Assert.Equal(3, s_mockAudioSetVolumeCalls);

        table.AudioSetVolume = null;
        Assert.False(bridge.TrySetAudioVolume(42, 0.5f));
        Assert.Equal(3, s_mockAudioSetVolumeCalls);

        table.AudioSetVolume = &MockAudioSetVolume;
        table.AudioPlayOgg3d = &MockAudioPlayOgg3d;
        s_mockAudio3dCalls = 0;

        // Missing AudioStop slot must fail closed instead of reporting successful cleanup.
        Assert.False(bridge.TryStopAudio(42));

        // Positive finite control must reach native PlayAudioOgg3d.
        Assert.Equal(42, bridge.PlayAudio3d("Audio/Mods/Test/a.ogg", 0f, 0f, 0f, 0.5f, 10f, 500f, false));
        Assert.Equal(1, s_mockAudio3dCalls);

        // Nonfinite volume must be rejected by PlayAudio3d with zero additional native calls.
        Assert.Equal(0, bridge.PlayAudio3d("Audio/Mods/Test/a.ogg", 0f, 0f, 0f, float.NaN, 10f, 500f, false));
        Assert.Equal(0, bridge.PlayAudio3d("Audio/Mods/Test/a.ogg", 0f, 0f, 0f, float.PositiveInfinity, 10f, 500f, false));
        Assert.Equal(0, bridge.PlayAudio3d("Audio/Mods/Test/a.ogg", 0f, 0f, 0f, float.NegativeInfinity, 10f, 500f, false));
        Assert.Equal(1, s_mockAudio3dCalls);

        bridge.Dispose();
        Assert.False(bridge.TrySetAudioVolume(42, 0.5f));
        Assert.False(bridge.IsAudioPlaying(42));
        Assert.False(bridge.TryQueryAudioPlaying(42, out _));
        Assert.False(bridge.TryStopAudio(42));
        Assert.Equal(0, bridge.PlayAudio3d("Audio/Mods/Test/a.ogg", 0f, 0f, 0f, 0.5f, 10f, 500f, false));
        Assert.False(bridge.SetAudioChannel3d(42, 0f, 0f, 0f, 10f, 500f));
        Assert.False(bridge.SetAudioListener3d(0f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, -1f));
        Assert.Equal(3, s_mockAudioSetVolumeCalls);
        Assert.Equal(1, s_mockAudio3dCalls);
    }

    [Fact]
    public async Task AudioService_SupersededStop_DoesNotDeactivateOrBlockRecycledChannel()
    {
        var sim = new SimulatedNativeBridge();
        var audio = new AudioService(sim);
        int ch1 = audio.PlaySoundFile("Audio/Mods/Test/old.ogg", 0.6f, loop: true);

        using var oldStopEntered = new ManualResetEventSlim(false);
        using var allowOldStopProceed = new ManualResetEventSlim(false);
        int stopCalls = 0;
        sim.OnBeforeStopAudio = handle =>
        {
            if (handle == ch1 && Interlocked.Increment(ref stopCalls) == 1)
            {
                oldStopEntered.Set();
                Assert.True(allowOldStopProceed.Wait(TimeSpan.FromSeconds(5)));
            }
        };

        Task oldStop = Task.Run(() => audio.StopChannel(ch1));
        Assert.True(oldStopEntered.Wait(TimeSpan.FromSeconds(5)));

        System.Reflection.FieldInfo? nextChField = typeof(SimulatedNativeBridge).GetField(
            "_nextAudioChannel",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        nextChField!.SetValue(sim, ch1);

        int ch2 = audio.PlaySoundFile("Audio/Mods/Test/new.ogg", 0.2f, loop: true);
        Assert.Equal(ch1, ch2);

        // Replacement channel updates must NOT be blocked by the superseded in-flight stop.
        audio.SetChannelVolume(ch2, 0.85f);
        Assert.True(sim.TryGetSimulatedAudioChannel(ch2, out _, out _, out float volAfterUpdate, out _, out bool activeBefore));
        Assert.True(activeBefore);
        Assert.Equal(0.85f, volAfterUpdate, 4);

        // Delayed old stop completing must NOT deactivate the replacement generation.
        allowOldStopProceed.Set();
        await oldStop.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(sim.TryGetSimulatedAudioChannel(ch2, out _, out _, out float volAfterOldStop, out _, out bool activeAfter));
        Assert.True(activeAfter);
        Assert.Equal(0.85f, volAfterOldStop, 4);
    }

    [Fact]
    public void AudioService_RecycledOrdinary2dChannel_FailedRepairRetriesOnTick()
    {
        var sim = new SimulatedNativeBridge();
        var audio = new AudioService(sim);
        int ch = audio.PlaySoundFile("Audio/Mods/Test/retry2d.ogg", 0.2f, loop: true);
        int failCount = 1;
        sim.OnBeforeSetAudioVolume = (handle, vol) =>
        {
            if (handle == ch && MathF.Abs(vol - 0.9f) < 1e-4f && failCount-- > 0)
            {
                throw new InvalidOperationException("transient volume failure");
            }
        };

        Assert.Throws<InvalidOperationException>(() => audio.SetChannelVolume(ch, 0.9f));
        Assert.True(sim.TryGetSimulatedAudioChannel(ch, out _, out _, out float volBeforeTick, out _, out _));
        Assert.Equal(0.2f, volBeforeTick, 4);

        audio.TickSpatialChannels();
        Assert.True(sim.TryGetSimulatedAudioChannel(ch, out _, out _, out float volAfterTick, out _, out _));
        Assert.Equal(0.9f, volAfterTick, 4);
    }

    [Fact]
    public void AudioService_PushNativeListener3d_FailureInvalidatesCacheForSubsequentTick()
    {
        var sim = new SimulatedNativeBridge();
        var wrapper = new UnsupportedQueryAudioBridge(sim) { EnableQuery = true };
        static CameraState Cam(float x) =>
            new(true, new WorldPosition3D(x, -100f, 100f), new WorldPosition3D(x, 0f, 0f), 1f, -1f, 1f, 1f, 1920f, 1080f, CameraState.Invalid.ViewProjectionMatrix);

        sim.SimulatedCameraState = Cam(0f);
        var audio = new AudioService(wrapper);
        AudioChannelHandle ch = audio.PlaySoundAtPosition("Audio/Mods/Test/l3d.ogg", 50f, 0f, 0f, 0.8f, 500f, loop: true);
        Assert.True(ch.IsValid);
        Assert.True(audio.HasLastListenerForTests);
        int callsAfterInit = sim.SetAudioListener3dCalls;

        // Fail update to listener B, then return camera to A: cache MUST be invalidated so A is re-sent.
        wrapper.FailListener = true;
        sim.SimulatedCameraState = Cam(100f);
        audio.TickSpatialChannels();
        Assert.False(audio.HasLastListenerForTests);

        wrapper.FailListener = false;
        sim.SimulatedCameraState = Cam(0f);
        audio.TickSpatialChannels();
        Assert.True(audio.HasLastListenerForTests);
        Assert.True(sim.SetAudioListener3dCalls > callsAfterInit);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AudioService_LatePlayCannotReplaceOrReviveANewerInstance(bool stopReplacement)
    {
        var sim = new SimulatedNativeBridge();
        var wrapper = new UnsupportedQueryAudioBridge(sim) { UseTokens = true };
        var audio = new AudioService(wrapper);
        int replacement = 0;
        wrapper.OnReturningPlay = handle =>
        {
            wrapper.OnReturningPlay = null;
            typeof(SimulatedNativeBridge).GetField("_nextAudioChannel",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(sim, handle);
            replacement = audio.PlayEvent("event:/Mods/replacement", 0.7f);
            Assert.Equal(handle, replacement);
            if (stopReplacement)
            {
                audio.StopChannel(replacement);
            }
        };

        Assert.Equal(0, audio.PlaySoundFile("Audio/Mods/Test/late.ogg"));
        Assert.Equal(stopReplacement ? 0 : 1, audio.ActiveChannelCount);
        Assert.Equal(!stopReplacement, sim.IsAudioPlaying(replacement));
        if (!stopReplacement)
        {
            audio.StopChannel(replacement);
            Assert.False(sim.IsAudioPlaying(replacement));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AudioService_ModUnload_RetriesFailedLoopStop(bool explicitStopFirst)
    {
        var sim = new SimulatedNativeBridge();
        var bridge = new UnsupportedQueryAudioBridge(sim) { FailStop = true };
        var audio = new AudioService(bridge);
        using var mod = new ScopedGameServices.TrackedAudioService(audio);
        int handle = mod.PlaySoundAtPosition("Audio/Mods/Test/loop.ogg", 0, 0, 0, 0.8f, loop: true).Value;
        Assert.True(sim.IsAudioPlaying(handle));
        if (explicitStopFirst)
        {
            Assert.Throws<InvalidOperationException>(() => mod.StopChannel(handle));
            Assert.Equal(1, audio.SpatialChannelCount);
            bridge.FailStop = false;
        }

        mod.Dispose();
        Assert.Equal(0, audio.ActiveChannelCount);
        Assert.Equal(0, audio.SpatialChannelCount);
        Assert.Equal(!explicitStopFirst, sim.IsAudioPlaying(handle));
        bridge.FailStop = false;
        audio.TickSpatialChannels();
        Assert.False(sim.IsAudioPlaying(handle));
        audio.TickSpatialChannels();
        Assert.Equal(2, bridge.StopCalls);
    }

    [Fact]
    public void AudioService_ModUnload_DuringStopCannotRestoreOrStopReplacement()
    {
        var sim = new SimulatedNativeBridge();
        var audio = new AudioService(sim);
        using var mod = new ScopedGameServices.TrackedAudioService(audio);
        int handle = mod.PlaySoundFile("Audio/Mods/Test/old.ogg", 0.8f, loop: true);
        sim.OnBeforeStopAudio = _ =>
        {
            mod.Dispose();
            throw new InvalidOperationException("stop failed during unload");
        };
        Assert.Throws<InvalidOperationException>(() => mod.StopChannel(handle));
        Assert.Equal(0, audio.ActiveChannelCount);
        sim.OnBeforeStopAudio = null;
        typeof(SimulatedNativeBridge).GetField("_nextAudioChannel", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(sim, handle);
        using var next = new ScopedGameServices.TrackedAudioService(audio);
        Assert.Equal(handle, next.PlayEvent("event:/Mods/replacement"));
        mod.SetChannelVolume(handle, 0);
        mod.SetChannelPosition(new AudioChannelHandle(handle), 100, 200, 300);
        mod.StopChannel(handle);
        audio.TickSpatialChannels();
        Assert.Equal(0, audio.SpatialChannelCount);
        Assert.True(sim.TryGetSimulatedAudioChannel(handle, out _, out _, out float volume, out _, out bool playing));
        Assert.True(playing);
        Assert.Equal(1f, volume);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AudioService_ModUnload_DuringPlayRetiresLatePublication(bool failAfterReplacement)
    {
        var sim = new SimulatedNativeBridge();
        var bridge = new UnsupportedQueryAudioBridge(sim) { UseTokens = true, FailStop = failAfterReplacement };
        var audio = new AudioService(bridge);
        using var mod = new ScopedGameServices.TrackedAudioService(audio);
        AudioService? replacement = null;
        int late = 0;
        bridge.OnReturningPlay = handle =>
        {
            late = handle;
            mod.Dispose();
            if (failAfterReplacement) replacement = new AudioService(bridge, audio);
        };

        Assert.Equal(0, mod.PlaySoundFile("Audio/Mods/Test/late.ogg", 0.8f, loop: true));
        Assert.True(late > 0);
        if (failAfterReplacement)
        {
            Assert.True(sim.IsAudioPlaying(late));
            bridge.FailStop = false;
            replacement!.TickSpatialChannels();
        }
        Assert.False(sim.IsAudioPlaying(late));
        Assert.Equal(0, audio.ActiveChannelCount);
        Assert.Equal(0, mod.PlayEvent("event:/Mods/after-unload"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SimulatedAudio_DisposeBeforePublicationRejectsPlayback(bool spatial)
    {
        using var sim = new SimulatedNativeBridge();
        var gate = (Lock)typeof(SimulatedNativeBridge).GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(sim)!;
        int handle = -1;
        long token = -1;
        var play = new Thread(() => handle = spatial
            ? sim.PlayAudio3dWithToken("loop.ogg", 0, 0, 0, 1, 10, 200, true, out token)
            : sim.PlayAudioWithToken("loop.ogg", false, 1, true, out token));
        lock (gate)
        {
            play.Start();
            Assert.True(SpinWait.SpinUntil(() => play.ThreadState.HasFlag(ThreadState.WaitSleepJoin), TimeSpan.FromSeconds(5)));
            sim.Dispose();
        }
        Assert.True(play.Join(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, handle);
        Assert.Equal(0, token);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void SimulatedAudio_InvalidHandleRejectsStopAndQuery(int handle)
    {
        using var sim = new SimulatedNativeBridge();
        Assert.False(sim.TryStopAudio(handle));
        Assert.False(sim.TryQueryAudioPlaying(handle, out bool playing));
        Assert.False(playing);
    }

    [Fact]
    public void SimulatedAudio_StopAfterDisposalPreservesChannel()
    {
        var sim = new SimulatedNativeBridge();
        int handle = sim.PlayAudio3d("Audio/Mods/Test/loop.ogg", 0, 0, 0, 0.8f, 10, 200, true);
        sim.OnBeforeStopAudio = _ => sim.Dispose();
        Assert.False(sim.TryStopAudio(handle));
        Assert.True(sim.IsSimulatedAudioChannel3d(handle));
        Assert.True(sim.TryGetSimulatedAudioChannel(handle, out _, out _, out _, out _, out bool active));
        Assert.True(active);
    }

    private sealed class UnsupportedQueryAudioBridge(SimulatedNativeBridge inner) : INativeBridge
    {
        public bool UseTokens { get; init; }
        public Action<int>? OnReturningPlay { get; set; }
        public int PlayAudioWithToken(string pathOrEvent, bool isFmodEvent, float volume, bool loop, out long channelToken)
        {
            int handle = inner.PlayAudioWithToken(pathOrEvent, isFmodEvent, volume, loop, out channelToken);
            if (!UseTokens) channelToken = 0;
            OnReturningPlay?.Invoke(handle);
            return handle;
        }
        public bool FailStop { get; set; }
        public int StopCalls { get; private set; }
        public bool TryStopAudio(int channelHandle, long expectedToken)
        {
            StopCalls++;
            return !FailStop && inner.TryStopAudio(channelHandle, expectedToken);
        }
        public bool TrySetAudioVolume(int channelHandle, float volume, long expectedToken) =>
            inner.TrySetAudioVolume(channelHandle, volume, expectedToken);
        public bool EnableQuery { get; set; }
        public bool FailListener { get; set; }
        public bool SupportsAudioPlayingQuery => EnableQuery && inner.SupportsAudioPlayingQuery;
        public bool IsAudioPlaying(int channelHandle) => EnableQuery && inner.IsAudioPlaying(channelHandle);
        public bool TryQueryAudioPlaying(int channelHandle, out bool isPlaying)
        {
            if (!EnableQuery)
            {
                isPlaying = false;
                return false;
            }

            return inner.TryQueryAudioPlaying(channelHandle, out isPlaying);
        }
        public int PlayAudio3d(string virtualOrDiskPath, float x, float y, float z, float volume, float minDistance, float maxDistance, bool loop = false) =>
            inner.PlayAudio3d(virtualOrDiskPath, x, y, z, volume, minDistance, maxDistance, loop);
        public bool SetAudioChannel3d(int channelHandle, float x, float y, float z, float minDistance, float maxDistance) =>
            inner.SetAudioChannel3d(channelHandle, x, y, z, minDistance, maxDistance);
        public bool SetAudioListener3d(float posX, float posY, float posZ, float fwdX, float fwdY, float fwdZ, float upX, float upY, float upZ) =>
            !FailListener && inner.SetAudioListener3d(posX, posY, posZ, fwdX, fwdY, fwdZ, upX, upY, upZ);
        public ClientBuildId DetectedBuild => inner.DetectedBuild;
        public string BuildVersion => inner.BuildVersion;
        public string? ExecutableSha256 => inner.ExecutableSha256;
        public nint ImageBase => inner.ImageBase;
        public bool IsOnGameThread => inner.IsOnGameThread;
        public IReadOnlyCollection<AddressEntry> EnumerateSymbols() => inner.EnumerateSymbols();
        public bool ResolveSymbol(string name, out ulong rva, out nint address) => inner.ResolveSymbol(name, out rva, out address);
        public bool VerifyExpectedBytes(nint address, string expectedBytesHex) => inner.VerifyExpectedBytes(address, expectedBytesHex);
        public ulong InstallInlineHook(string symbolName, nint detourTarget, out nint trampoline) => inner.InstallInlineHook(symbolName, detourTarget, out trampoline);
        public ulong InstallVtableHook(nint vtableAddress, uint slotIndex, nint detourTarget, out nint originalSlot) => inner.InstallVtableHook(vtableAddress, slotIndex, detourTarget, out originalSlot);
        public bool RemoveHook(ulong hookHandle) => inner.RemoveHook(hookHandle);
        public void ReadMemory(nint address, Span<byte> destination) => inner.ReadMemory(address, destination);
        public void WriteMemory(nint address, ReadOnlySpan<byte> data) => inner.WriteMemory(address, data);
        public nint InvokeNative(string symbolName, ReadOnlySpan<nint> args) => inner.InvokeNative(symbolName, args);
        public IDisposable RegisterFrameCallback(Action<float> onFrame) => inner.RegisterFrameCallback(onFrame);
        public bool EnqueueGameThread(Action action) => inner.EnqueueGameThread(action);
        public int DrainGameThreadQueue(float deltaSeconds = 0f, int maxItems = 256) => inner.DrainGameThreadQueue(deltaSeconds, maxItems);
        public IDisposable RegisterFileOverlayResolver(Func<string, byte[]?> resolver) => inner.RegisterFileOverlayResolver(resolver);
        public byte[]? ReadStockGameFile(string virtualPath) => inner.ReadStockGameFile(virtualPath);
        public void InvalidateCachedAsset(string virtualPath) => inner.InvalidateCachedAsset(virtualPath);
        public IDisposable RegisterRulesetReceiver(byte rulesetId, Action<ReadOnlyMemory<byte>> onPayload) => inner.RegisterRulesetReceiver(rulesetId, onPayload);
        public void SendRulesetPacket(byte rulesetId, ReadOnlySpan<byte> payload) => inner.SendRulesetPacket(rulesetId, payload);
        public IDisposable RegisterChatInterceptor(Func<string, string, bool> onIncomingChat) => inner.RegisterChatInterceptor(onIncomingChat);
        public void SendChatLine(string text) => inner.SendChatLine(text);
        public IDisposable RegisterRawOpcodeReceiver(ushort opcode, Action<ReadOnlyMemory<byte>> onPayload) => inner.RegisterRawOpcodeReceiver(opcode, onPayload);
        public void SendRawPacket(ushort opcode, ReadOnlySpan<byte> payload) => inner.SendRawPacket(opcode, payload);
        public GealInvocationResult InvokeGeal(uint objectId, string entryName, bool isEvent, ReadOnlySpan<GealValue> args) => inner.InvokeGeal(objectId, entryName, isEvent, args);
        public int PlayAudio(string pathOrEvent, bool isFmodEvent, float volume) => inner.PlayAudio(pathOrEvent, isFmodEvent, volume);
        public int PlayAudio(string pathOrEvent, bool isFmodEvent, float volume, bool loop) => inner.PlayAudio(pathOrEvent, isFmodEvent, volume, loop);
        public void SetAudioVolume(int channelHandle, float volume) => inner.SetAudioVolume(channelHandle, volume);
        public void StopAudio(int channelHandle) => inner.StopAudio(channelHandle);
        public CameraState GetCameraState() => inner.GetCameraState();
        public int ReadStat(string statKey, int defaultValue) => inner.ReadStat(statKey, defaultValue);
        public void WriteLocalStat(string statKey, int value) => inner.WriteLocalStat(statKey, value);
        public IReadOnlyCollection<WorldObjectInfo> GetWorldObjects() => inner.GetWorldObjects();
        public uint SpawnClientObject(string metadataPath, float x, float y, float z) => inner.SpawnClientObject(metadataPath, x, y, z);
        public bool RemoveClientObject(uint objectId) => inner.RemoveClientObject(objectId);
        public void PlayEffect(uint targetObjectId, string effectPath) => inner.PlayEffect(targetObjectId, effectPath);
        public void Dispose() => inner.Dispose();
    }

    [Fact]
    public void AudioService_TickSpatialChannels_UnsupportedLegacyBridge_DoesNotPruneSpatialChannel()
    {
        var sim = new SimulatedNativeBridge { FailPlayAudio3d = true };
        var legacy = new UnsupportedQueryAudioBridge(sim);
        var audio = new AudioService(legacy);
        AudioChannelHandle ch = audio.PlaySoundAtPosition("Audio/Mods/Test/sp.ogg", 10f, 0f, 0f, 0.8f, 500f, loop: true);
        Assert.True(ch.IsValid);
        audio.TickSpatialChannels();
        Assert.Equal(1, audio.SpatialChannelCount);
    }
}
