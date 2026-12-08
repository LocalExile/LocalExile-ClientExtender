using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using LocalExile.Client.Host;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Addresses;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Sdk.Extend;
using LocalExile.Client.Sdk.Protocol;
using LocalExile.Client.ServerBridge;
using Xunit;

namespace LocalExile.Client.Tests;

/// <summary>
/// Comprehensive unit and loopback tests for LECE 1.3.0 / C ABI 0.7.0 protocol endpoints
/// (Items 1–4 from LocalExile PR #1732: Player/WorldItem allocation, Life/Mana/ES pool reservations
/// &amp; recharge delay, AreaInfo/AreaEventArgs TransitionType, and Player QuestFlags / LeagueQuestFlags).
/// </summary>
[Collection("NativeEntryPointSerial")]
public sealed class Phase6ProtocolEndpoints130Tests
{
    private const string ConnId = "player-tier1-130-conn";

    private static uint s_mockAllocKey;
    private static uint s_mockAllocKeyEntity;
    private static uint s_mockWorldItemEntity;
    private static uint s_mockLifePoolsEntity;
    private static uint s_mockQuestFlagEntity;
    private static uint s_mockQuestFlagId;
    private static int s_mockQuestFlagIsLeague;
    private static int s_mockQuestFlagsListCalls;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockGetHostInfo070(NmHostInfo* outInfo)
    {
        outInfo->StructSize = (uint)sizeof(NmHostInfo);
        outInfo->AbiVersion = NativeShimConstants.AbiVersion;
        outInfo->BuildId = NmBuildId.Build3293d328228;
        outInfo->Flags = NmHostFlags.Initialized | NmHostFlags.Simulated;
        outInfo->ImageBase = NativeShimConstants.NominalImageBase;
        outInfo->ImageSize = 0x0500_0000u;
        "3.29.3d\0"u8.CopyTo(new Span<byte>(outInfo->BuildVersion, 16));
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockGetAreaInfo070(NmAreaInfo* outInfo)
    {
        outInfo->StructSize = (uint)sizeof(NmAreaInfo);
        outInfo->InGame = 1;
        outInfo->IsTown = 0;
        outInfo->IsHideout = 0;
        outInfo->IsGuildHideout = 0;
        outInfo->Act = 11;
        outInfo->AreaLevel = 83;
        outInfo->EffectiveLevel = 83;
        outInfo->Hash16 = 0x55AA;
        outInfo->TransitionType = (byte)AreaTransitionType.MapPortal;
        outInfo->Reserved = 0;
        outInfo->AreaSeed = 0xCAFEBABEu;
        outInfo->RulesetCount = 1;
        outInfo->RulesetIds[0] = 0x20u;
        "MapWorldsStrand\0"u8.CopyTo(new Span<byte>(outInfo->AreaId, 128));
        "Strand Map\0"u8.CopyTo(new Span<byte>(outInfo->AreaName, 128));
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockWorldGetPlayerAllocationKey(uint entityId, uint* outKey)
    {
        s_mockAllocKeyEntity = entityId;
        *outKey = entityId == 0 ? s_mockAllocKey : s_mockAllocKey + entityId;
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockWorldGetWorldItemAllocation(uint entityId, NmWorldItemAllocation* outAlloc)
    {
        s_mockWorldItemEntity = entityId;
        if (entityId != 9001u)
        {
            return NmStatus.ErrNotFound;
        }

        outAlloc->EntityId = entityId;
        outAlloc->OwnerAllocationKey = 0x11223344u;
        outAlloc->LocalPlayerAllocationKey = 0x11223344u;
        outAlloc->DurationMs = 5000u;
        outAlloc->ExpireTickMs = 123456u;
        outAlloc->RemainingMs = 3250;
        outAlloc->IsPermanentlyAllocated = 0;
        outAlloc->IsAllocatedToOther = 0;
        outAlloc->IsAllocatedToLocal = 1;
        outAlloc->IsDroppedFresh = 1;
        outAlloc->Reserved = 0;
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockWorldGetEntityLifePools(uint entityId, NmLifePools* outPools)
    {
        s_mockLifePoolsEntity = entityId;
        outPools->EntityId = entityId == 0 ? 100u : entityId;
        outPools->CorpseUsable = 1;
        outPools->PreventCorpseSinking = 0;
        outPools->Reserved = 0;
        outPools->Life = new NmLifePool
        {
            Current = 3200,
            Maximum = 4500,
            FlatReserved = 150,
            ReservedPermyriad = 1000,
            TotalReserved = 600,
            UnreservedMax = 3900,
            RechargeDelaySeconds = 0f,
        };
        outPools->Mana = new NmLifePool
        {
            Current = 120,
            Maximum = 1000,
            FlatReserved = 40,
            ReservedPermyriad = 8500,
            TotalReserved = 890,
            UnreservedMax = 110,
            RechargeDelaySeconds = 0f,
        };
        outPools->EnergyShield = new NmLifePool
        {
            Current = 950,
            Maximum = 1200,
            FlatReserved = 0,
            ReservedPermyriad = 0,
            TotalReserved = 0,
            UnreservedMax = 1200,
            RechargeDelaySeconds = 1.45f,
        };
        outPools->Reserved2 = 0;
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockWorldHasPlayerQuestFlag(uint entityId, uint flagId, int isLeagueFlag, int* outHasFlag)
    {
        s_mockQuestFlagEntity = entityId;
        s_mockQuestFlagId = flagId;
        s_mockQuestFlagIsLeague = isLeagueFlag;
        *outHasFlag = (isLeagueFlag == 0 && flagId == 42u) || (isLeagueFlag != 0 && flagId == 300u) ? 1 : 0;
        return NmStatus.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockWorldListPlayerQuestFlags(
        uint entityId,
        int isLeagueFlag,
        uint* outFlagIds,
        uint capacity,
        uint* outCount,
        uint* outTotal)
    {
        s_mockQuestFlagsListCalls++;
        if (isLeagueFlag != 0)
        {
            // Return 3 league flags cleanly on first call.
            *outTotal = 3u;
            if (outFlagIds is null || capacity < 3u)
            {
                *outCount = 0u;
                return NmStatus.ErrBufferTooSmall;
            }

            outFlagIds[0] = 5u;
            outFlagIds[1] = 128u;
            outFlagIds[2] = 300u;
            *outCount = 3u;
            return NmStatus.Ok;
        }

        // Exercise two-phase buffer growth (> 256 initial buffer): 300 flags total.
        const uint TotalFlags = 300u;
        *outTotal = TotalFlags;
        if (outFlagIds is null || capacity < TotalFlags)
        {
            *outCount = 0u;
            return NmStatus.ErrBufferTooSmall;
        }

        for (uint i = 0; i < TotalFlags; i++)
        {
            outFlagIds[i] = i * 3u;
        }

        *outCount = TotalFlags;
        return NmStatus.Ok;
    }

    [Fact]
    public unsafe void Abi070_StructSizesOffsetsAndAll5Protocol130SlotsRoundTripThroughNativeShimBridge()
    {
        Assert.Equal("1.6.11", SdkVersion.Current);
        Assert.Equal(new Version(1, 6, 11), SdkVersion.Parsed);
        Assert.Equal(1, SdkVersion.ProtocolVersion);
        Assert.Equal(0x00000900u, NativeShimConstants.AbiVersion);

        // Exact struct sizes matching nativemods_abi.h (C ABI 0.7.0, x64).
        Assert.Equal(352, sizeof(NmAreaInfo));
        Assert.Equal(32, sizeof(NmWorldItemAllocation));
        Assert.Equal(28, sizeof(NmLifePool));
        Assert.Equal(96, sizeof(NmLifePools));
        Assert.Equal(1800, sizeof(NmAbiTable));
        Assert.Equal(32, Marshal.SizeOf<NmWorldItemAllocation>());
        Assert.Equal(28, Marshal.SizeOf<NmLifePool>());
        Assert.Equal(96, Marshal.SizeOf<NmLifePools>());

        // Exact NmAreaInfo split at +0x16.
        Assert.Equal(0x16, (int)Marshal.OffsetOf<NmAreaInfo>(nameof(NmAreaInfo.TransitionType)));
        Assert.Equal(0x17, (int)Marshal.OffsetOf<NmAreaInfo>(nameof(NmAreaInfo.Reserved)));
        Assert.Equal(0x18, (int)Marshal.OffsetOf<NmAreaInfo>(nameof(NmAreaInfo.AreaSeed)));

        // Exact NmWorldItemAllocation field offsets.
        Assert.Equal(0x00, (int)Marshal.OffsetOf<NmWorldItemAllocation>(nameof(NmWorldItemAllocation.EntityId)));
        Assert.Equal(0x04, (int)Marshal.OffsetOf<NmWorldItemAllocation>(nameof(NmWorldItemAllocation.OwnerAllocationKey)));
        Assert.Equal(0x08, (int)Marshal.OffsetOf<NmWorldItemAllocation>(nameof(NmWorldItemAllocation.LocalPlayerAllocationKey)));
        Assert.Equal(0x0c, (int)Marshal.OffsetOf<NmWorldItemAllocation>(nameof(NmWorldItemAllocation.DurationMs)));
        Assert.Equal(0x10, (int)Marshal.OffsetOf<NmWorldItemAllocation>(nameof(NmWorldItemAllocation.ExpireTickMs)));
        Assert.Equal(0x14, (int)Marshal.OffsetOf<NmWorldItemAllocation>(nameof(NmWorldItemAllocation.RemainingMs)));
        Assert.Equal(0x18, (int)Marshal.OffsetOf<NmWorldItemAllocation>(nameof(NmWorldItemAllocation.IsPermanentlyAllocated)));
        Assert.Equal(0x19, (int)Marshal.OffsetOf<NmWorldItemAllocation>(nameof(NmWorldItemAllocation.IsAllocatedToOther)));
        Assert.Equal(0x1a, (int)Marshal.OffsetOf<NmWorldItemAllocation>(nameof(NmWorldItemAllocation.IsAllocatedToLocal)));
        Assert.Equal(0x1b, (int)Marshal.OffsetOf<NmWorldItemAllocation>(nameof(NmWorldItemAllocation.IsDroppedFresh)));
        Assert.Equal(0x1c, (int)Marshal.OffsetOf<NmWorldItemAllocation>(nameof(NmWorldItemAllocation.Reserved)));

        // Exact NmLifePool field offsets.
        Assert.Equal(0x00, (int)Marshal.OffsetOf<NmLifePool>(nameof(NmLifePool.Current)));
        Assert.Equal(0x04, (int)Marshal.OffsetOf<NmLifePool>(nameof(NmLifePool.Maximum)));
        Assert.Equal(0x08, (int)Marshal.OffsetOf<NmLifePool>(nameof(NmLifePool.FlatReserved)));
        Assert.Equal(0x0c, (int)Marshal.OffsetOf<NmLifePool>(nameof(NmLifePool.ReservedPermyriad)));
        Assert.Equal(0x10, (int)Marshal.OffsetOf<NmLifePool>(nameof(NmLifePool.TotalReserved)));
        Assert.Equal(0x14, (int)Marshal.OffsetOf<NmLifePool>(nameof(NmLifePool.UnreservedMax)));
        Assert.Equal(0x18, (int)Marshal.OffsetOf<NmLifePool>(nameof(NmLifePool.RechargeDelaySeconds)));

        // Exact NmLifePools field offsets.
        Assert.Equal(0x00, (int)Marshal.OffsetOf<NmLifePools>(nameof(NmLifePools.EntityId)));
        Assert.Equal(0x04, (int)Marshal.OffsetOf<NmLifePools>(nameof(NmLifePools.CorpseUsable)));
        Assert.Equal(0x05, (int)Marshal.OffsetOf<NmLifePools>(nameof(NmLifePools.PreventCorpseSinking)));
        Assert.Equal(0x06, (int)Marshal.OffsetOf<NmLifePools>(nameof(NmLifePools.Reserved)));
        Assert.Equal(0x08, (int)Marshal.OffsetOf<NmLifePools>(nameof(NmLifePools.Life)));
        Assert.Equal(0x24, (int)Marshal.OffsetOf<NmLifePools>(nameof(NmLifePools.Mana)));
        Assert.Equal(0x40, (int)Marshal.OffsetOf<NmLifePools>(nameof(NmLifePools.EnergyShield)));
        Assert.Equal(0x5c, (int)Marshal.OffsetOf<NmLifePools>(nameof(NmLifePools.Reserved2)));

        // Exact tail ABI slots 145..149 offsets in NmAbiTable (150 slots total).
        Assert.Equal(1168, (int)Marshal.OffsetOf<NmAbiTable>(nameof(NmAbiTable.WorldGetPlayerAllocationKey)));
        Assert.Equal(1176, (int)Marshal.OffsetOf<NmAbiTable>(nameof(NmAbiTable.WorldGetWorldItemAllocation)));
        Assert.Equal(1184, (int)Marshal.OffsetOf<NmAbiTable>(nameof(NmAbiTable.WorldGetEntityLifePools)));
        Assert.Equal(1192, (int)Marshal.OffsetOf<NmAbiTable>(nameof(NmAbiTable.WorldHasPlayerQuestFlag)));
        Assert.Equal(1200, (int)Marshal.OffsetOf<NmAbiTable>(nameof(NmAbiTable.WorldListPlayerQuestFlags)));

        s_mockAllocKey = 0x11223344u;
        s_mockAllocKeyEntity = 999u;
        s_mockWorldItemEntity = 0u;
        s_mockLifePoolsEntity = 999u;
        s_mockQuestFlagEntity = 999u;
        s_mockQuestFlagId = 0u;
        s_mockQuestFlagIsLeague = -1;
        s_mockQuestFlagsListCalls = 0;

        NmAbiTable table = default;
        table.StructSize = (uint)sizeof(NmAbiTable);
        table.AbiVersion = NativeShimConstants.AbiVersion;
        table.GetHostInfo = &MockGetHostInfo070;
        table.LifecycleGetAreaInfo = &MockGetAreaInfo070;
        table.WorldGetPlayerAllocationKey = &MockWorldGetPlayerAllocationKey;
        table.WorldGetWorldItemAllocation = &MockWorldGetWorldItemAllocation;
        table.WorldGetEntityLifePools = &MockWorldGetEntityLifePools;
        table.WorldHasPlayerQuestFlag = &MockWorldHasPlayerQuestFlag;
        table.WorldListPlayerQuestFlags = &MockWorldListPlayerQuestFlags;

        using var bridge = new NativeShimBridge((nint)(&table));

        // Item 3: AreaInfo.TransitionType marshaling
        AreaInfo? area = bridge.GetAreaInfo();
        Assert.NotNull(area);
        Assert.Equal("MapWorldsStrand", area!.AreaId);
        Assert.Equal(AreaTransitionType.MapPortal, area.TransitionType);

        // Item 1: Player allocation key & WorldItem allocation
        Assert.Equal(0x11223344u, bridge.GetPlayerAllocationKey());
        Assert.Equal(0u, s_mockAllocKeyEntity);
        Assert.Equal(0x11223344u + 77u, bridge.GetPlayerAllocationKey(77u));
        Assert.Equal(77u, s_mockAllocKeyEntity);

        WorldItemAllocationInfo? itemAlloc = bridge.GetWorldItemAllocation(9001u);
        Assert.NotNull(itemAlloc);
        Assert.Equal(9001u, s_mockWorldItemEntity);
        Assert.Equal(0x11223344u, itemAlloc!.OwnerAllocationKey);
        Assert.Equal(0x11223344u, itemAlloc.LocalPlayerAllocationKey);
        Assert.Equal(5000u, itemAlloc.DurationMs);
        Assert.Equal(123456u, itemAlloc.ExpireTickMs);
        Assert.Equal(3250, itemAlloc.RemainingMs);
        Assert.False(itemAlloc.IsPermanentlyAllocated);
        Assert.False(itemAlloc.IsAllocatedToOther);
        Assert.True(itemAlloc.IsAllocatedToLocal);
        Assert.True(itemAlloc.IsDroppedFresh);
        Assert.False(itemAlloc.IsFreeForAll);
        Assert.Null(bridge.GetWorldItemAllocation(9999u));

        // Item 2: Life pools & ES recharge delay
        EntityLifePoolsSnapshot? pools = bridge.GetEntityLifePools();
        Assert.NotNull(pools);
        Assert.Equal(0u, s_mockLifePoolsEntity);
        Assert.Equal(100u, pools!.EntityId);
        Assert.True(pools.CorpseUsable);
        Assert.False(pools.PreventCorpseSinking);
        Assert.Equal(3200, pools.Life.Current);
        Assert.Equal(4500, pools.Life.Maximum);
        Assert.Equal(150, pools.Life.FlatReserved);
        Assert.Equal(1000, pools.Life.ReservedPermyriad);
        Assert.Equal(600, pools.Life.TotalReserved);
        Assert.Equal(3900, pools.Life.UnreservedMax);
        Assert.Equal(890, pools.Mana.TotalReserved);
        Assert.Equal(110, pools.Mana.UnreservedMax);
        Assert.Equal(1.45f, pools.EnergyShield.RechargeDelaySeconds, precision: 3);

        // Item 4: QuestFlags & LeagueQuestFlags (including 2-phase buffer growth for 300 flags)
        Assert.True(bridge.HasPlayerQuestFlag(42u, isLeagueFlag: false, entityId: 0u));
        Assert.Equal(0u, s_mockQuestFlagEntity);
        Assert.Equal(42u, s_mockQuestFlagId);
        Assert.Equal(0, s_mockQuestFlagIsLeague);
        Assert.False(bridge.HasPlayerQuestFlag(43u, isLeagueFlag: false, entityId: 0u));
        Assert.True(bridge.HasPlayerQuestFlag(300u, isLeagueFlag: true, entityId: 55u));
        Assert.Equal(55u, s_mockQuestFlagEntity);
        Assert.Equal(1, s_mockQuestFlagIsLeague);

        IReadOnlyList<uint> questFlags = bridge.GetPlayerQuestFlags(isLeagueFlag: false);
        Assert.Equal(300, questFlags.Count);
        Assert.Equal(0u, questFlags[0]);
        Assert.Equal(897u, questFlags[299]);
        Assert.Equal(2, s_mockQuestFlagsListCalls);

        IReadOnlyList<uint> leagueFlags = bridge.GetPlayerQuestFlags(isLeagueFlag: true);
        Assert.Equal([5u, 128u, 300u], leagueFlags);
    }

    [Fact]
    public void Item1_WorldItemAllocation_SemanticsSimulatedBridgeAndScopedWorldService()
    {
        using var bridge = new SimulatedNativeBridge();
        using var runtime = new ClientHostRuntime(bridge);

        bridge.SetSimulatedLocalPlayer(
            new WorldEntitySnapshot(100u, 0x1000, WorldEntityKind.Player | WorldEntityKind.LocalPlayer, "Metadata/Characters/Dex/Dex", 10, 10, new WorldPosition3D(10f, 10f, 0f)));
        bridge.SetSimulatedPlayerAllocationKey(0xABCD1234u);
        bridge.SetSimulatedPlayerAllocationKey(0xDEADBEEFu, entityId: 200u);

        // Local timed allocation
        bridge.SetSimulatedWorldItemAllocation(5001u, ownerAllocationKey: 0xABCD1234u, durationMs: 5000u, expireTickMs: 60000u, remainingMs: 2500, isDroppedFresh: true);
        // Other player timed allocation
        bridge.SetSimulatedWorldItemAllocation(5002u, ownerAllocationKey: 0xDEADBEEFu, durationMs: 5000u, expireTickMs: 60000u, remainingMs: 4100);
        // Expired timed allocation -> becomes FFA
        bridge.SetSimulatedWorldItemAllocation(5003u, ownerAllocationKey: 0xDEADBEEFu, durationMs: 5000u, expireTickMs: 50000u, remainingMs: 0);
        // Permanent allocation to other -> NOT FFA even with remainingMs == 0
        bridge.SetSimulatedWorldItemAllocation(5004u, ownerAllocationKey: 0xDEADBEEFu, durationMs: 0u, expireTickMs: 0u, remainingMs: 0, isPermanentlyAllocated: true);
        // Unallocated FFA drop
        bridge.SetSimulatedWorldItemAllocation(5005u, ownerAllocationKey: 0u);

        var mod = new Protocol130InspectorMod();
        runtime.Loader.LoadInProcessMod(new ClientModManifest("proto130-mod", "Proto 1.3.0 Inspector", "1.0.0", SdkVersionRange: ">=1.3.0 <2.0.0"), mod);
        IWorldService scopedWorld = mod.CapturedWorld!;

        Assert.Equal(0xABCD1234u, scopedWorld.GetPlayerAllocationKey());
        Assert.Equal(0xABCD1234u, scopedWorld.GetPlayerAllocationKey(100u));
        Assert.Equal(0xDEADBEEFu, scopedWorld.GetPlayerAllocationKey(200u));

        WorldItemAllocationInfo aLocal = Assert.IsType<WorldItemAllocationInfo>(scopedWorld.GetWorldItemAllocation(5001u));
        Assert.True(aLocal.IsAllocatedToLocal);
        Assert.False(aLocal.IsAllocatedToOther);
        Assert.False(aLocal.IsFreeForAll);
        Assert.True(aLocal.IsDroppedFresh);

        WorldItemAllocationInfo aOther = Assert.IsType<WorldItemAllocationInfo>(scopedWorld.GetWorldItemAllocation(5002u));
        Assert.False(aOther.IsAllocatedToLocal);
        Assert.True(aOther.IsAllocatedToOther);
        Assert.False(aOther.IsFreeForAll);

        WorldItemAllocationInfo aExpired = Assert.IsType<WorldItemAllocationInfo>(scopedWorld.GetWorldItemAllocation(5003u));
        Assert.False(aExpired.IsAllocatedToLocal);
        Assert.False(aExpired.IsAllocatedToOther);
        Assert.True(aExpired.IsFreeForAll);

        WorldItemAllocationInfo aPerm = Assert.IsType<WorldItemAllocationInfo>(scopedWorld.GetWorldItemAllocation(5004u));
        Assert.True(aPerm.IsPermanentlyAllocated);
        Assert.True(aPerm.IsAllocatedToOther);
        Assert.False(aPerm.IsFreeForAll);

        WorldItemAllocationInfo aFfa = Assert.IsType<WorldItemAllocationInfo>(scopedWorld.GetWorldItemAllocation(5005u));
        Assert.True(aFfa.IsFreeForAll);
        Assert.False(aFfa.IsAllocatedToLocal);
        Assert.False(aFfa.IsAllocatedToOther);
    }

    [Fact]
    public void Item2_EntityLifePools_ReservationRoundingAndRechargeDelay()
    {
        using var bridge = new SimulatedNativeBridge();
        using var runtime = new ClientHostRuntime(bridge);

        bridge.SetSimulatedLocalPlayer(
            new WorldEntitySnapshot(101u, 0x1010, WorldEntityKind.Player | WorldEntityKind.LocalPlayer, "Metadata/Characters/Int/Int", 5, 5, new WorldPosition3D(0f, 0f, 0f)));

        // Verify positive ceiling rounding: 1001 * 2500 / 10000 = 250.25 -> ceil = 251 + flat 10 = 261
        LifePoolSnapshot hp = SimulatedNativeBridge.CreateSimulatedLifePool(current: 700, maximum: 1001, flatReserved: 10, reservedPermyriad: 2500);
        Assert.Equal(261, hp.TotalReserved);
        Assert.Equal(740, hp.UnreservedMax);

        // Over-reserved clamps UnreservedMax at 0
        LifePoolSnapshot mana = SimulatedNativeBridge.CreateSimulatedLifePool(current: 0, maximum: 500, flatReserved: 100, reservedPermyriad: 9500);
        Assert.Equal(575, mana.TotalReserved);
        Assert.Equal(0, mana.UnreservedMax);

        // Energy shield with active recharge delay
        LifePoolSnapshot es = SimulatedNativeBridge.CreateSimulatedLifePool(current: 1800, maximum: 3200, rechargeDelaySeconds: 1.75f);
        Assert.Equal(0, es.TotalReserved);
        Assert.Equal(3200, es.UnreservedMax);
        Assert.Equal(1.75f, es.RechargeDelaySeconds, precision: 3);

        bridge.SetSimulatedEntityLifePools(new EntityLifePoolsSnapshot(
            EntityId: 0u,
            Life: hp,
            Mana: mana,
            EnergyShield: es,
            CorpseUsable: true,
            PreventCorpseSinking: true));

        EntityLifePoolsSnapshot? snapshot = runtime.World.GetEntityLifePools();
        Assert.NotNull(snapshot);
        Assert.Equal(101u, snapshot!.EntityId);
        Assert.Equal(261, snapshot.Life.TotalReserved);
        Assert.Equal(740, snapshot.Life.UnreservedMax);
        Assert.Equal(0, snapshot.Mana.UnreservedMax);
        Assert.Equal(1.75f, snapshot.EnergyShield.RechargeDelaySeconds, precision: 3);
        Assert.True(snapshot.CorpseUsable);
        Assert.True(snapshot.PreventCorpseSinking);
        Assert.Equal(snapshot, runtime.World.GetEntityLifePools(101u));
    }

    [Fact]
    public void Item3_AreaTransitionType_FlowsIntoAreaInfoAndAreaEnteredEvents()
    {
        Assert.Equal((byte)0, (byte)AreaTransitionType.Exit);
        Assert.Equal((byte)1, (byte)AreaTransitionType.TownPortal);
        Assert.Equal((byte)2, (byte)AreaTransitionType.Waypoint);
        Assert.Equal((byte)4, (byte)AreaTransitionType.HideoutReturn);
        Assert.Equal((byte)5, (byte)AreaTransitionType.MapPortal);
        Assert.Equal((byte)7, (byte)AreaTransitionType.Special);

        // 1.2.x positional constructors still default cleanly to Exit.
        var legacyArea = new AreaInfo("1_1_town", "Lioneye's Watch", 1, 1, 1, 0x1234, true, false, false, []);
        Assert.Equal(AreaTransitionType.Exit, legacyArea.TransitionType);
        var legacyArgs = new AreaEventArgs("1_1_town", 42u, []);
        Assert.Equal(AreaTransitionType.Exit, legacyArgs.TransitionType);

        using var bridge = new SimulatedNativeBridge();
        using var runtime = new ClientHostRuntime(bridge);
        runtime.Start();

        var seenTransitions = new List<AreaTransitionType>();
        runtime.Lifecycle.AreaEntered += args => seenTransitions.Add(args.TransitionType);

        // Native area hook fires with Waypoint transition
        var wpArea = new AreaInfo("1_2_town", "The Forest Encampment", 2, 12, 12, 0x2222, true, false, false, [], AreaSeed: 777u, TransitionType: AreaTransitionType.Waypoint);
        bridge.SimulateAreaEntered(wpArea);

        Assert.Single(seenTransitions);
        Assert.Equal(AreaTransitionType.Waypoint, seenTransitions[0]);
        Assert.Equal(AreaTransitionType.Waypoint, runtime.Lifecycle.CurrentArea?.TransitionType);

        // Managed NotifyAreaEntered without explicit TransitionType inherits from GetAreaInfo()
        runtime.NotifyAreaEntered("1_2_town", 777u);
        Assert.Equal(2, seenTransitions.Count);
        Assert.Equal(AreaTransitionType.Waypoint, seenTransitions[1]);

        // Explicit TransitionType override on NotifyAreaEntered
        runtime.NotifyAreaEntered("HideoutBattleScarred", 888u, transitionType: AreaTransitionType.HideoutReturn);
        Assert.Equal(3, seenTransitions.Count);
        Assert.Equal(AreaTransitionType.HideoutReturn, seenTransitions[2]);
    }

    [Fact]
    public void Item4_QuestFlagsAndLeagueQuestFlags_SortedLookupToggleAndDefaultInterfaceCompat()
    {
        using var bridge = new SimulatedNativeBridge();
        using var runtime = new ClientHostRuntime(bridge);

        bridge.SetSimulatedLocalPlayer(
            new WorldEntitySnapshot(100u, 0x1000, WorldEntityKind.Player | WorldEntityKind.LocalPlayer, "Metadata/Characters/Str/Str", 1, 1, new WorldPosition3D(0f, 0f, 0f)));

        bridge.SetSimulatedPlayerQuestFlags([512u, 7u, 64u, 63u], isLeagueFlag: false);
        bridge.SetSimulatedPlayerQuestFlag(1024u, isSet: true, isLeagueFlag: false);
        bridge.SetSimulatedPlayerQuestFlag(64u, isSet: false, isLeagueFlag: false);

        bridge.SetSimulatedPlayerQuestFlags([90u, 12u], isLeagueFlag: true);
        bridge.SetSimulatedPlayerQuestFlags([3u, 1u], isLeagueFlag: false, entityId: 250u);

        Assert.True(runtime.World.HasPlayerQuestFlag(7u));
        Assert.True(runtime.World.HasPlayerQuestFlag(63u));
        Assert.False(runtime.World.HasPlayerQuestFlag(64u));
        Assert.True(runtime.World.HasPlayerQuestFlag(1024u));
        Assert.False(runtime.World.HasPlayerQuestFlag(7u, isLeagueFlag: true));
        Assert.True(runtime.World.HasPlayerQuestFlag(12u, isLeagueFlag: true));
        Assert.True(runtime.World.HasPlayerQuestFlag(3u, isLeagueFlag: false, entityId: 250u));

        Assert.Equal([7u, 63u, 512u, 1024u], runtime.World.GetPlayerQuestFlags(isLeagueFlag: false));
        Assert.Equal([12u, 90u], runtime.World.GetPlayerQuestFlags(isLeagueFlag: true));
        Assert.Equal([1u, 3u], runtime.World.GetPlayerQuestFlags(isLeagueFlag: false, entityId: 250u));

        // Verify backward compatibility: a 1.2.x IWorldService mock implementing none of the 1.3.0 methods still compiles and returns safe defaults.
        IWorldService legacyMock = new Legacy120WorldServiceMock();
        Assert.Equal(0u, legacyMock.GetPlayerAllocationKey());
        Assert.Null(legacyMock.GetWorldItemAllocation(1u));
        Assert.Null(legacyMock.GetEntityLifePools());
        Assert.False(legacyMock.HasPlayerQuestFlag(1u));
        Assert.Empty(legacyMock.GetPlayerQuestFlags());
    }

    [Fact]
    public async Task ServerBridge_Tier1_130_QueriesAndAreaTransitionRoundTrip()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"nativemods-sb130-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            using var simBridge = new SimulatedNativeBridge(ClientBuildId.Build3293d);
            using var clientHost = new ClientHostRuntime(simBridge, new ClientHostOptions
            {
                TransportKind = NetTransportKind.HostRuleset,
                HostRulesetId = IRulesetRegistry.DefaultHostChannelRulesetId,
                KeybindsPath = Path.Combine(tempDir, "keybinds.json"),
            });
            clientHost.Start();

            var sink = new LoopbackGatewaySink(simBridge);
            using var serverBridge = new ClientBridgeHost(sink, new ClientBridgeOptions
            {
                DefaultTransport = NetTransportKind.HostRuleset,
                HostRulesetId = IRulesetRegistry.DefaultHostChannelRulesetId,
            });

            simBridge.OnOutgoingRulesetPacket = (rulesetId, innerPayload) =>
            {
                byte[] body = MessageCodec.EncodeRulesetBody(rulesetId, innerPayload.Span);
                serverBridge.HandleIncomingPacketAsync(ConnId, IOpcodeRegistry.ClientRulesetOpcode, body).GetAwaiter().GetResult();
            };

            clientHost.SendHandshake();
            IClientSession session = serverBridge.For(ConnId);

            // Seed client world state
            simBridge.SetSimulatedLocalPlayer(
                new WorldEntitySnapshot(100u, 0x1000, WorldEntityKind.Player | WorldEntityKind.LocalPlayer, "Metadata/Characters/Dex/Dex", 10, 10, new WorldPosition3D(10f, 10f, 0f)));
            simBridge.SetSimulatedPlayerAllocationKey(0xCAFE0001u);
            simBridge.SetSimulatedWorldItemAllocation(7001u, ownerAllocationKey: 0xCAFE0001u, durationMs: 5000u, expireTickMs: 90000u, remainingMs: 4200, isDroppedFresh: true);
            simBridge.SetSimulatedEntityLifePools(new EntityLifePoolsSnapshot(
                EntityId: 0u,
                Life: SimulatedNativeBridge.CreateSimulatedLifePool(4000, 4200, flatReserved: 50, reservedPermyriad: 500),
                Mana: SimulatedNativeBridge.CreateSimulatedLifePool(200, 900, flatReserved: 0, reservedPermyriad: 7500),
                EnergyShield: SimulatedNativeBridge.CreateSimulatedLifePool(1500, 1500, rechargeDelaySeconds: 0.85f),
                CorpseUsable: false,
                PreventCorpseSinking: true));
            simBridge.SetSimulatedPlayerQuestFlags([11u, 99u, 500u], isLeagueFlag: false);
            simBridge.SetSimulatedPlayerQuestFlags([77u], isLeagueFlag: true);

            // Area subscription & TransitionType over Tier 1
            ClientAreaChangedEvent? receivedAreaEvent = null;
            using IDisposable areaSub = await session.OnAreaChangedAsync((_, evt) => receivedAreaEvent = evt);
            simBridge.SimulateAreaEntered(new AreaInfo(
                AreaId: "1_1_town",
                AreaName: "Lioneye's Watch",
                Act: 1,
                AreaLevel: 1,
                EffectiveLevel: 1,
                Hash16: 0x1234,
                IsTown: true,
                IsHideout: false,
                IsGuildHideout: false,
                ActiveRulesetIds: [0xA0u],
                AreaSeed: 12345u,
                TransitionType: AreaTransitionType.TownPortal));
            simBridge.DrainGameThreadQueue();

            Assert.NotNull(receivedAreaEvent);
            Assert.Equal(AreaTransitionType.TownPortal, receivedAreaEvent!.TransitionType);
            Assert.Equal(AreaTransitionType.TownPortal, receivedAreaEvent.Area?.TransitionType);

            AreaInfo? queriedArea = await serverBridge.QueryAreaInfoAsync(ConnId);
            Assert.NotNull(queriedArea);
            Assert.Equal(AreaTransitionType.TownPortal, queriedArea!.TransitionType);

            // Pump client game thread whenever a query packet arrives on the simulated bridge
            Task<uint> keyTask = serverBridge.QueryPlayerAllocationKeyAsync(ConnId);
            simBridge.DrainGameThreadQueue();
            Assert.Equal(0xCAFE0001u, await keyTask);

            Task<WorldItemAllocationInfo?> allocTask = session.QueryWorldItemAllocationAsync(7001u);
            simBridge.DrainGameThreadQueue();
            WorldItemAllocationInfo? itemAlloc = await allocTask;
            Assert.NotNull(itemAlloc);
            Assert.True(itemAlloc!.IsAllocatedToLocal);
            Assert.Equal(4200, itemAlloc.RemainingMs);

            Task<EntityLifePoolsSnapshot?> poolsTask = serverBridge.QueryEntityLifePoolsAsync(ConnId);
            simBridge.DrainGameThreadQueue();
            EntityLifePoolsSnapshot? pools = await poolsTask;
            Assert.NotNull(pools);
            Assert.Equal(100u, pools!.EntityId);
            Assert.Equal(260, pools.Life.TotalReserved);
            Assert.Equal(675, pools.Mana.TotalReserved);
            Assert.Equal(0.85f, pools.EnergyShield.RechargeDelaySeconds, precision: 3);
            Assert.True(pools.PreventCorpseSinking);

            Task<bool> hasQuestTask = session.QueryPlayerQuestFlagAsync(99u);
            simBridge.DrainGameThreadQueue();
            Assert.True(await hasQuestTask);

            Task<bool> hasMissingTask = session.QueryPlayerQuestFlagAsync(100u);
            simBridge.DrainGameThreadQueue();
            Assert.False(await hasMissingTask);

            Task<IReadOnlyList<uint>> listQuestTask = serverBridge.QueryPlayerQuestFlagsAsync(ConnId, isLeagueFlag: false);
            simBridge.DrainGameThreadQueue();
            Assert.Equal([11u, 99u, 500u], await listQuestTask);

            Task<IReadOnlyList<uint>> listLeagueTask = session.QueryPlayerQuestFlagsAsync(isLeagueFlag: true);
            simBridge.DrainGameThreadQueue();
            Assert.Equal([77u], await listLeagueTask);
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    private sealed class Protocol130InspectorMod : IClientMod
    {
        public IWorldService? CapturedWorld { get; private set; }
        public void Load(IClientContext context) => CapturedWorld = context.Game.World;
    }

    private sealed class Legacy120WorldServiceMock : IWorldService
    {
        public string CurrentAreaId => string.Empty;
        public IReadOnlyCollection<WorldObjectInfo> Objects => [];
        public WorldObjectInfo? FindObject(uint objectId) => null;
        public uint SpawnClientObject(string metadataPath, float x, float y, float z = 0f) => 0u;
        public bool RemoveClientObject(uint objectId) => false;
        public void PlayEffect(uint targetObjectId, string effectPath) { }
    }

    private sealed class LoopbackGatewaySink(SimulatedNativeBridge simBridge) : IGatewayPacketSink
    {
        public Task SendPacketAsync(string connectionId, ushort opcode, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
        {
            if (opcode == IOpcodeRegistry.ServerRulesetOpcode &&
                MessageCodec.TryDecodeRulesetBody(payload, out byte rulesetId, out ReadOnlyMemory<byte> inner))
            {
                simBridge.SimulateIncomingRulesetPacket(rulesetId, inner);
            }

            return Task.CompletedTask;
        }

        public Task SendChatReplyAsync(string connectionId, string message, CancellationToken cancellationToken = default)
        {
            simBridge.SimulateIncomingChat("System", message);
            return Task.CompletedTask;
        }
    }
}
