using System.Runtime.InteropServices;
using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Client.Host.Native;

public sealed partial class SimulatedNativeBridge
{
    private readonly Dictionary<string, uint> _simOffsets = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (long IntValue, string? StringValue, bool IsString)> _simConstants = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<nint, (nuint Size, nuint Alignment, ushort Tag)> _simGameAllocs = [];
    private readonly Dictionary<int, (float X, float Y, float Z, float MinDist, float MaxDist, float BaseVolume)> _simAudio3d = [];
    private readonly Dictionary<uint, InventoryInfo> _simInventoryInfos = [];
    private readonly Dictionary<uint, List<HoveredItemInfo>> _simInventoryItems = [];
    private readonly Dictionary<nint, ItemExtraInfo> _simItemExtras = [];
    private readonly Dictionary<nint, ItemDetails> _simItemDetails = [];
    private readonly Dictionary<nint, List<ItemModInfo>> _simItemMods = [];
    private readonly Dictionary<nint, ItemSocketsInfo> _simItemSockets = [];
    private readonly Dictionary<StashMode, List<StashTabInfo>> _simStashTabs = [];
    private readonly Dictionary<StashMode, List<StashAffinityEntry>> _simStashAffinities = [];
    private readonly Dictionary<uint, WorldEntityExtraInfo> _simEntityExtras = [];
    private readonly Dictionary<uint, List<ItemModInfo>> _simMonsterMods = [];
    private readonly Dictionary<uint, GroundEffectInfo> _simGroundEffects = [];
    private readonly Dictionary<uint, List<ActiveBuffInfo>> _simEntityBuffs = [];
    private readonly Dictionary<uint, PlayerIdentityInfo> _simPlayerIdentities = [];
    private readonly Dictionary<uint, ActorStateInfo> _simActorStates = [];
    private readonly Dictionary<uint, List<ActorSkillInfo>> _simActorSkills = [];
    private readonly Dictionary<uint, List<DeployedObjectInfo>> _simDeployedObjects = [];
    private readonly List<Action<EntityLifecycleEventArgs>> _simEntityLifecycleCallbacks = [];
    private readonly List<Action<uint, int, int>> _simStatChangedCallbacks = [];
    private readonly List<Action<BuffChangedEventArgs>> _simBuffCallbacks = [];
    private readonly List<Action<int, uint, uint, uint>> _simPlayerLifecycleCallbacks = [];
    private readonly List<(PacketObserverFlags Flags, Action<ObservedPacketEventArgs> Callback)> _simPacketObservers = [];
    private readonly List<ItemFilterEntry> _simInstalledFilters = [];
    private readonly Dictionary<uint, string> _simWorldItemCustomSounds = [];
    private readonly List<string> _simStockGealBuiltins = [];
    private readonly List<MinimapIconInfo> _simMinimapIcons = [];
    private readonly Dictionary<bool, PassiveTreeStateInfo> _simPassiveStates = [];
    private readonly Dictionary<bool, List<ushort>> _simAllocatedPassives = [];
    private readonly Dictionary<byte, (Action<nint>? OnCreated, Action<uint, string>? OnScriptEvent, Action<float>? OnTick)> _simRulesetExtraCallbacks = [];

    private WorldLabelStateInfo _simWorldLabelState = new(0, nint.Zero, nint.Zero, false);
    private CameraStateEx _simCameraStateEx = CameraStateEx.Invalid;
    private CameraOverrides? _simCameraOverrides;
    private TerrainInfo? _simTerrainInfo;
    private byte[]? _simTerrainLayer0;
    private byte[]? _simTerrainLayer1;
    private Func<float, float, bool, (bool Hit, float Height)>? _simTerrainHeightResolver;
    private Func<string, uint, (ItemFilterResult Result, string? CustomSound)>? _simFilterSnippetEvaluator;

    /// <summary>Last 3D listener attributes passed to <see cref="SetAudioListener3d"/>.</summary>
    public (float PosX, float PosY, float PosZ, float FwdX, float FwdY, float FwdZ, float UpX, float UpY, float UpZ)? LastAudioListener3d { get; private set; }

    /// <summary>Count of calls to <see cref="CloseAllInGamePanels"/>.</summary>
    public int CloseAllPanelsCallCount { get; private set; }

    /// <summary>Last arguments passed to <see cref="OpenSplitStackDialog"/>.</summary>
    public (uint InventoryId, uint ItemId, uint MaxStack, ushort Flags, ushort Extra)? LastSplitStackDialog { get; private set; }

    /// <summary>Last cosmetics tab state passed to <see cref="SetInventoryCosmeticsTab"/>.</summary>
    public bool? LastInventoryCosmeticsTab { get; private set; }

    /// <summary>Last stash tab selected via <see cref="SelectStashTab"/>.</summary>
    public (StashMode Mode, int TabIndex)? LastSelectedStashTab { get; private set; }

    /// <summary>Last camera overrides pushed via <see cref="SetCameraOverrides"/>.</summary>
    public CameraOverrides? LastCameraOverrides
    {
        get { lock (_gate) { return _simCameraOverrides; } }
    }

    /// <summary>Last item filter selected via <see cref="SelectItemFilter"/>.</summary>
    public (string NameOrPath, uint FilterKind)? LastSelectedItemFilter { get; private set; }

    /// <summary>Last passive tree search query set via <see cref="SetPassiveSearchText"/>.</summary>
    public (bool IsAtlas, string Query)? LastPassiveSearchText { get; private set; }

    // ── Simulation Setters & Dispatchers ───────────────────────────────────────────────────────

    /// <summary>Registers a simulated struct field offset for <see cref="LookupOffset"/>.</summary>
    public void SetSimulatedOffset(string name, uint offset) { lock (_gate) { _simOffsets[name] = offset; } }

    /// <summary>Registers a simulated integer constant for <see cref="LookupConstant"/>.</summary>
    public void SetSimulatedIntConstant(string name, long value) { lock (_gate) { _simConstants[name] = (value, null, false); } }

    /// <summary>Registers a simulated string constant for <see cref="LookupConstant"/>.</summary>
    public void SetSimulatedStringConstant(string name, string value) { lock (_gate) { _simConstants[name] = (0, value, true); } }

    /// <summary>Configures a simulated inventory and its contained items.</summary>
    public void SetSimulatedInventory(InventoryInfo info, IEnumerable<HoveredItemInfo> items)
    {
        lock (_gate)
        {
            var list = items.ToList();
            _simInventoryInfos[info.InventoryId] = info with { ItemCount = list.Count };
            _simInventoryItems[info.InventoryId] = list;
        }
    }

    /// <summary>Configures fast enriched metadata for a simulated item entity handle.</summary>
    public void SetSimulatedItemExtra(nint itemEntityHandle, ItemExtraInfo extra)
    {
        lock (_gate) { _simItemExtras[itemEntityHandle] = extra; }
    }

    /// <summary>Configures deep item inspection details (plus mods &amp; sockets) for a simulated item entity handle.</summary>
    public void SetSimulatedItemDetails(nint itemEntityHandle, ItemDetails details)
    {
        lock (_gate)
        {
            _simItemDetails[itemEntityHandle] = details;
            var allMods = new List<ItemModInfo>();
            allMods.AddRange(details.ImplicitMods);
            allMods.AddRange(details.ExplicitMods);
            allMods.AddRange(details.CraftedMods);
            allMods.AddRange(details.FracturedMods);
            allMods.AddRange(details.EnchantMods);
            allMods.AddRange(details.ScourgeMods);
            allMods.AddRange(details.HiddenMods);
            _simItemMods[itemEntityHandle] = allMods;
            _simItemSockets[itemEntityHandle] = details.Sockets;
        }
    }

    /// <summary>Configures simulated stash tabs for <paramref name="mode"/>.</summary>
    public void SetSimulatedStashTabs(StashMode mode, IEnumerable<StashTabInfo> tabs)
    {
        lock (_gate) { _simStashTabs[mode] = tabs.ToList(); }
    }

    /// <summary>Configures simulated stock stash affinities for <paramref name="mode"/>.</summary>
    public void SetSimulatedStashAffinities(StashMode mode, IEnumerable<StashAffinityEntry> affinities)
    {
        lock (_gate) { _simStashAffinities[mode] = affinities.ToList(); }
    }

    /// <summary>Configures enriched world entity metadata for <paramref name="entityId"/>.</summary>
    public void SetSimulatedWorldEntityExtra(uint entityId, WorldEntityExtraInfo extra)
    {
        lock (_gate) { _simEntityExtras[entityId] = extra; }
    }

    /// <summary>Configures live simulated <c>WorldLabelManager</c> state.</summary>
    public void SetSimulatedWorldLabelState(WorldLabelStateInfo state)
    {
        lock (_gate) { _simWorldLabelState = state; }
    }

    /// <summary>Configures simulated monster mods for <paramref name="entityId"/>.</summary>
    public void SetSimulatedMonsterMods(uint entityId, IEnumerable<ItemModInfo> mods)
    {
        lock (_gate) { _simMonsterMods[entityId] = mods.ToList(); }
    }

    /// <summary>Configures simulated <c>GroundEffect</c> metadata for <paramref name="entityId"/>.</summary>
    public void SetSimulatedGroundEffect(uint entityId, GroundEffectInfo effect)
    {
        lock (_gate) { _simGroundEffects[entityId] = effect; }
    }

    /// <summary>Configures simulated extended camera matrices/state.</summary>
    public void SetSimulatedCameraStateEx(CameraStateEx stateEx)
    {
        lock (_gate) { _simCameraStateEx = stateEx; }
    }

    /// <summary>Configures simulated installed item filters.</summary>
    public void SetSimulatedInstalledFilters(IEnumerable<ItemFilterEntry> filters)
    {
        lock (_gate)
        {
            _simInstalledFilters.Clear();
            _simInstalledFilters.AddRange(filters);
        }
    }

    /// <summary>Configures a custom alert sound path for a ground world item.</summary>
    public void SetSimulatedWorldItemCustomSound(uint entityId, string customSound)
    {
        lock (_gate) { _simWorldItemCustomSounds[entityId] = customSound; }
    }

    /// <summary>Configures a deterministic evaluator for <see cref="ParseAndEvaluateItemFilter"/>.</summary>
    public void SetSimulatedFilterSnippetEvaluator(Func<string, uint, (ItemFilterResult Result, string? CustomSound)>? evaluator)
    {
        lock (_gate) { _simFilterSnippetEvaluator = evaluator; }
    }

    /// <summary>Configures simulated stock GEAL built-in names.</summary>
    public void SetSimulatedStockGealBuiltins(IEnumerable<string> names)
    {
        lock (_gate)
        {
            _simStockGealBuiltins.Clear();
            _simStockGealBuiltins.AddRange(names);
        }
    }

    /// <summary>Configures simulated active buffs for <paramref name="entityId"/> (<c>0</c> = local player).</summary>
    public void SetSimulatedEntityBuffs(uint entityId, IEnumerable<ActiveBuffInfo> buffs)
    {
        lock (_gate) { _simEntityBuffs[entityId] = buffs.ToList(); }
    }

    /// <summary>Configures simulated player identity for <paramref name="entityId"/> (<c>0</c> = local player).</summary>
    public void SetSimulatedPlayerIdentity(uint entityId, PlayerIdentityInfo identity)
    {
        lock (_gate) { _simPlayerIdentities[entityId] = identity; }
    }

    /// <summary>Configures simulated actor state, skills, and deployed objects for <paramref name="entityId"/>.</summary>
    public void SetSimulatedActor(
        uint entityId,
        ActorStateInfo state,
        IEnumerable<ActorSkillInfo>? skills = null,
        IEnumerable<DeployedObjectInfo>? deployed = null)
    {
        lock (_gate)
        {
            _simActorStates[entityId] = state;
            _simActorSkills[entityId] = skills?.ToList() ?? [];
            _simDeployedObjects[entityId] = deployed?.ToList() ?? [];
        }
    }

    /// <summary>Configures simulated terrain dimensions, nibble-packed walkability layers, height resolver, and minimap icons.</summary>
    public void SetSimulatedTerrain(
        TerrainInfo info,
        byte[] layer0,
        byte[]? layer1 = null,
        IEnumerable<MinimapIconInfo>? minimapIcons = null,
        Func<float, float, bool, (bool Hit, float Height)>? heightResolver = null)
    {
        lock (_gate)
        {
            _simTerrainInfo = info;
            _simTerrainLayer0 = layer0.ToArray();
            _simTerrainLayer1 = layer1?.ToArray();
            _simTerrainHeightResolver = heightResolver;
            _simMinimapIcons.Clear();
            if (minimapIcons is not null)
            {
                _simMinimapIcons.AddRange(minimapIcons);
            }
        }
    }

    /// <summary>Configures simulated passive or Atlas passive tree state and allocated node ids.</summary>
    public void SetSimulatedPassiveTree(bool atlasTree, PassiveTreeStateInfo state, IEnumerable<ushort> allocatedNodes)
    {
        lock (_gate)
        {
            var nodes = allocatedNodes.ToList();
            _simPassiveStates[atlasTree] = state with { IsAtlasTree = atlasTree, AllocatedCount = nodes.Count };
            _simAllocatedPassives[atlasTree] = nodes;
        }
    }

    /// <summary>Dispatches a simulated world entity spawn or removal event.</summary>
    public void SimulateEntityLifecycle(uint entityId, bool isSpawned, WorldEntitySnapshot? snapshot)
    {
        Action<EntityLifecycleEventArgs>[] cbs;
        lock (_gate) { cbs = [.. _simEntityLifecycleCallbacks]; }
        using GameThreadScope _ = EnterSimulatedGameThreadScope(captureGameThreadId: true);
        var args = new EntityLifecycleEventArgs(entityId, isSpawned, snapshot);
        foreach (Action<EntityLifecycleEventArgs> cb in cbs) cb(args);
    }

    /// <summary>Dispatches a simulated live entity stat-change notification.</summary>
    public void SimulateStatChanged(uint entityId, int statId, int newValue)
    {
        Action<uint, int, int>[] cbs;
        lock (_gate) { cbs = [.. _simStatChangedCallbacks]; }
        using GameThreadScope _ = EnterSimulatedGameThreadScope(captureGameThreadId: true);
        foreach (Action<uint, int, int> cb in cbs) cb(entityId, statId, newValue);
    }

    /// <summary>Dispatches a simulated buff added or removed event.</summary>
    public void SimulateBuffEvent(uint entityId, ushort instanceId, bool isAdded, ActiveBuffInfo? buff)
    {
        Action<BuffChangedEventArgs>[] cbs;
        lock (_gate) { cbs = [.. _simBuffCallbacks]; }
        using GameThreadScope _ = EnterSimulatedGameThreadScope(captureGameThreadId: true);
        var args = new BuffChangedEventArgs(entityId, instanceId, isAdded, buff);
        foreach (Action<BuffChangedEventArgs> cb in cbs) cb(args);
    }

    /// <summary>Dispatches a simulated player lifecycle event (<c>1=Died, 2=Respawned, 3=LevelUp</c>).</summary>
    public void SimulatePlayerLifecycle(int eventKind, uint entityId, uint param0 = 0, uint param1 = 0)
    {
        Action<int, uint, uint, uint>[] cbs;
        lock (_gate) { cbs = [.. _simPlayerLifecycleCallbacks]; }
        using GameThreadScope _ = EnterSimulatedGameThreadScope(captureGameThreadId: true);
        foreach (Action<int, uint, uint, uint> cb in cbs) cb(eventKind, entityId, param0, param1);
    }

    /// <summary>Dispatches a simulated stock packet or ruleset packet to registered read-only observers.</summary>
    public void SimulateObservedPacket(PacketDirection direction, ushort opcode, ReadOnlyMemory<byte> payload, uint? rulesetId = null)
    {
        (PacketObserverFlags Flags, Action<ObservedPacketEventArgs> Callback)[] observers;
        lock (_gate) { observers = [.. _simPacketObservers]; }
        PacketObserverFlags required = (direction, rulesetId.HasValue) switch
        {
            (PacketDirection.ServerToClient, false) => PacketObserverFlags.ServerToClientRaw,
            (PacketDirection.ClientToServer, false) => PacketObserverFlags.ClientToServerRaw,
            (PacketDirection.ServerToClient, true) => PacketObserverFlags.ServerToClientRuleset,
            (PacketDirection.ClientToServer, true) => PacketObserverFlags.ClientToServerRuleset,
            _ => PacketObserverFlags.None,
        };
        var args = new ObservedPacketEventArgs(direction, opcode, rulesetId, payload.ToArray());
        foreach ((PacketObserverFlags flags, Action<ObservedPacketEventArgs> cb) in observers)
        {
            if ((flags & required) != 0)
            {
                cb(args);
            }
        }
    }

    // ── INativeBridge ABI 0.9.0 Implementations ────────────────────────────────────────────────

    /// <inheritdoc/>
    public unsafe nint GameAlloc(nuint size, nuint alignment = 16, ushort tag = NativeShimConstants.DefaultAllocTag)
    {
        if (size == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(size), "Allocation size must be positive.");
        }

        // The shim's GameAllocator limits (NM_ERR_INVALID_ARG there).
        if (alignment < 16 || alignment > 4096 || !nuint.IsPow2(alignment) || size > nuint.MaxValue - alignment)
        {
            throw new InvalidOperationException($"GameAlloc({size}, {alignment}) failed with status InvalidArg.");
        }

        nint ptr = (nint)NativeMemory.AlignedAlloc(size, alignment);
        lock (_gate)
        {
            _simGameAllocs[ptr] = (size, alignment, tag);
        }

        return ptr;
    }

    /// <inheritdoc/>
    public unsafe void GameFree(nint ptr, nuint alignment = 16)
    {
        // Like the shim: null is a no-op before the alignment is checked.
        if (ptr == nint.Zero)
        {
            return;
        }

        OnGameFree?.Invoke(ptr);
        lock (_gate)
        {
            if (!_simGameAllocs.TryGetValue(ptr, out (nuint Size, nuint Alignment, ushort Tag) allocated))
            {
                throw new InvalidOperationException($"0x{(ulong)ptr:X} is not a live simulated game allocation.");
            }

            // Like the shim, which compares against the block header's log2(alignment).
            if (allocated.Alignment != alignment)
            {
                throw new InvalidOperationException($"GameFree(0x{(ulong)ptr:X}) failed with status InvalidArg: allocated with alignment {allocated.Alignment}, not {alignment}.");
            }

            _simGameAllocs.Remove(ptr);
        }

        NativeMemory.AlignedFree((void*)ptr);
    }

    /// <inheritdoc/>
    public ulong InstallInlineHookAt(nint address, string? expectedBytesHex, nint detourTarget, out nint trampoline)
    {
        if (address == nint.Zero)
        {
            throw new ArgumentException("Cannot install hook at null address.", nameof(address));
        }

        if (!string.IsNullOrWhiteSpace(expectedBytesHex) && !VerifyExpectedBytes(address, expectedBytesHex))
        {
            throw new InvalidOperationException($"Byte verification failed at 0x{(ulong)address:X} for expected pattern '{expectedBytesHex}'.");
        }

        // Like the shim: publish the original into the caller's storage first, then make the detour live.
        trampoline = address;
        ulong handle;
        lock (_gate)
        {
            handle = _nextHookHandle++;
            _activeHooks[handle] = ($"@0x{(ulong)address:X}", detourTarget);
            PatchSimulatedImage(address, handle);
        }

        OnRawHookLive?.Invoke(handle, detourTarget);
        return handle;
    }

    /// <inheritdoc/>
    public bool LookupOffset(string name, out uint offset)
    {
        lock (_gate) { return _simOffsets.TryGetValue(name, out offset); }
    }

    /// <inheritdoc/>
    public bool LookupConstant(string name, out long intValue, out string? stringValue, out bool isString)
    {
        lock (_gate)
        {
            if (_simConstants.TryGetValue(name, out (long IntValue, string? StringValue, bool IsString) found))
            {
                intValue = found.IntValue;
                stringValue = found.StringValue;
                isString = found.IsString;
                return true;
            }
        }

        intValue = 0;
        stringValue = null;
        isString = false;
        return false;
    }

    /// <inheritdoc/>
    public bool SetNativeUiLabelColor(nint labelControl, uint rgba)
    {
        if (!EnableSimulatedNativeUi || labelControl == nint.Zero)
        {
            return false;
        }

        lock (_gate)
        {
            if (_nativeUiControls.TryGetValue(labelControl, out SimulatedNativeUiControl? ctrl) && !ctrl.Destroyed)
            {
                ctrl.LabelColorRgba = rgba;
                return true;
            }
        }

        return false;
    }

    /// <inheritdoc/>
    public string? GetNativeUiText(nint control)
    {
        if (!EnableSimulatedNativeUi || control == nint.Zero)
        {
            return null;
        }

        lock (_gate)
        {
            return _nativeUiControls.TryGetValue(control, out SimulatedNativeUiControl? ctrl) && !ctrl.Destroyed
                ? ctrl.Text
                : null;
        }
    }

    /// <inheritdoc/>
    public UiControlKind ClassifyNativeUiControl(nint control)
    {
        if (!EnableSimulatedNativeUi || control == nint.Zero)
        {
            return UiControlKind.Unknown;
        }

        lock (_gate)
        {
            if (_nativeUiControls.TryGetValue(control, out SimulatedNativeUiControl? ctrl) && !ctrl.Destroyed && ctrl.ControlKind.HasValue)
            {
                return ctrl.ControlKind.Value;
            }
        }

        return UiControlKind.Unknown;
    }

    /// <inheritdoc/>
    public bool AddNativeUiChild(nint parentControl, nint childControl, int index = -1)
    {
        if (!EnableSimulatedNativeUi || parentControl == nint.Zero || childControl == nint.Zero)
        {
            return false;
        }

        lock (_gate)
        {
            if (_nativeUiControls.TryGetValue(childControl, out SimulatedNativeUiControl? ctrl) && !ctrl.Destroyed)
            {
                ctrl.ParentHandle = parentControl;
                return true;
            }
        }

        return false;
    }

    /// <inheritdoc/>
    public bool CloseAllInGamePanels()
    {
        lock (_gate)
        {
            CloseAllPanelsCallCount++;
            _simulatedActivePanels = GamePanel.Hud;
            return true;
        }
    }

    /// <inheritdoc/>
    public bool OpenSplitStackDialog(uint inventoryId, uint itemId, uint maxStack, ushort flags = 0, ushort extra = 0)
    {
        lock (_gate)
        {
            LastSplitStackDialog = (inventoryId, itemId, maxStack, flags, extra);
            return true;
        }
    }

    /// <inheritdoc/>
    public bool SetInventoryCosmeticsTab(bool showCosmetics)
    {
        lock (_gate)
        {
            LastInventoryCosmeticsTab = showCosmetics;
            if (showCosmetics)
            {
                _simulatedActivePanels |= GamePanel.Cosmetics;
            }
            else
            {
                _simulatedActivePanels &= ~GamePanel.Cosmetics;
            }

            return true;
        }
    }

    private int _getCameraStateCalls;
    private int _setAudioListener3dCalls;
    internal int GetCameraStateCalls => Volatile.Read(ref _getCameraStateCalls);
    internal int SetAudioListener3dCalls => Volatile.Read(ref _setAudioListener3dCalls);
    private volatile bool _failNextSetAudioListener3d;
    private volatile bool _failPlayAudio;
    private volatile bool _failPlayAudio3d;
    private volatile Action<float, float, float>? _onBeforeSetAudioListener3d;
    private volatile Action<int, float>? _onBeforeSetAudioVolume;
    private volatile Func<int, float, bool>? _onTrySetAudioVolume;
    private volatile Action<int>? _onBeforeStopAudio;
    private volatile Action? _onBeforeGetCameraState;
    internal bool FailNextSetAudioListener3d { get => _failNextSetAudioListener3d; set => _failNextSetAudioListener3d = value; }
    internal bool FailPlayAudio { get => _failPlayAudio; set => _failPlayAudio = value; }
    internal bool FailPlayAudio3d { get => _failPlayAudio3d; set => _failPlayAudio3d = value; }
    internal Action<float, float, float>? OnBeforeSetAudioListener3d { get => _onBeforeSetAudioListener3d; set => _onBeforeSetAudioListener3d = value; }
    internal Action<int, float>? OnBeforeSetAudioVolume { get => _onBeforeSetAudioVolume; set => _onBeforeSetAudioVolume = value; }
    internal Func<int, float, bool>? OnTrySetAudioVolume { get => _onTrySetAudioVolume; set => _onTrySetAudioVolume = value; }
    internal Action<int>? OnBeforeStopAudio { get => _onBeforeStopAudio; set => _onBeforeStopAudio = value; }
    internal Action? OnBeforeGetCameraState { get => _onBeforeGetCameraState; set => _onBeforeGetCameraState = value; }

    internal bool IsSimulatedAudioChannel3d(int channelHandle)
    {
        lock (_gate)
        {
            return _simAudio3d.ContainsKey(channelHandle);
        }
    }

    /// <inheritdoc/>
    public int PlayAudio3d(string virtualOrDiskPath, float x, float y, float z, float volume, float minDistance, float maxDistance, bool loop) =>
        PlayAudio3dWithToken(virtualOrDiskPath, x, y, z, volume, minDistance, maxDistance, loop, out _);

    /// <inheritdoc/>
    public int PlayAudio3dWithToken(string virtualOrDiskPath, float x, float y, float z, float volume, float minDistance, float maxDistance, bool loop, out long channelToken)
    {
        channelToken = 0;
        if (Volatile.Read(ref _disposed) || FailPlayAudio || FailPlayAudio3d)
        {
            return 0;
        }

        if (string.IsNullOrWhiteSpace(virtualOrDiskPath) ||
            !float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z) || !float.IsFinite(volume) ||
            !float.IsFinite(minDistance) || !float.IsFinite(maxDistance) ||
            minDistance < 0f || maxDistance < 0f ||
            (maxDistance > 0f && minDistance > 0f && maxDistance <= minDistance))
        {
            return 0;
        }

        float baseVol = Math.Clamp(volume, 0f, 1f);
        lock (_gate)
        {
            float effVol = ComputeSimulated3dAttenuationLocked(baseVol, x, y, z, minDistance, maxDistance);
            int ch = _nextAudioChannel++;
            _audioChannels[ch] = (virtualOrDiskPath, false, effVol, loop, true);
            channelToken = _nextAudioChannelToken++;
            _audioChannelTokens[ch] = channelToken;
            _simAudio3d[ch] = (x, y, z, minDistance, maxDistance, baseVol);
            return ch;
        }
    }

    /// <inheritdoc/>
    public bool SetAudioChannel3d(int channelHandle, float x, float y, float z, float minDistance, float maxDistance) =>
        SetAudioChannel3dWithToken(channelHandle, 0, x, y, z, minDistance, maxDistance);

    /// <inheritdoc/>
    public bool SetAudioChannel3dWithToken(int channelHandle, long expectedToken, float x, float y, float z, float minDistance, float maxDistance)
    {
        if (Volatile.Read(ref _disposed) ||
            !float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z) ||
            !float.IsFinite(minDistance) || !float.IsFinite(maxDistance) ||
            minDistance < 0f || maxDistance < 0f ||
            (maxDistance > 0f && minDistance > 0f && maxDistance <= minDistance))
        {
            return false;
        }

        lock (_gate)
        {
            if (_disposed || !_audioChannels.TryGetValue(channelHandle, out var entry) || !entry.Active ||
                (expectedToken != 0 && _audioChannelTokens.GetValueOrDefault(channelHandle) != expectedToken))
            {
                return false;
            }

            float baseVol = _simAudio3d.TryGetValue(channelHandle, out var existing) ? existing.BaseVolume : entry.Volume;
            _simAudio3d[channelHandle] = (x, y, z, minDistance, maxDistance, baseVol);
            float effVol = ComputeSimulated3dAttenuationLocked(baseVol, x, y, z, minDistance, maxDistance);
            _audioChannels[channelHandle] = entry with { Volume = effVol };
            return true;
        }
    }

    /// <inheritdoc/>
    public bool SetAudioListener3d(float posX, float posY, float posZ, float fwdX, float fwdY, float fwdZ, float upX, float upY, float upZ)
    {
        if (Volatile.Read(ref _disposed) ||
            !float.IsFinite(posX) || !float.IsFinite(posY) || !float.IsFinite(posZ) ||
            !float.IsFinite(fwdX) || !float.IsFinite(fwdY) || !float.IsFinite(fwdZ) ||
            !float.IsFinite(upX) || !float.IsFinite(upY) || !float.IsFinite(upZ))
        {
            return false;
        }

        OnBeforeSetAudioListener3d?.Invoke(posX, posY, posZ);
        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }

            Interlocked.Increment(ref _setAudioListener3dCalls);
            if (FailNextSetAudioListener3d)
            {
                FailNextSetAudioListener3d = false;
                return false;
            }

            LastAudioListener3d = (posX, posY, posZ, fwdX, fwdY, fwdZ, upX, upY, upZ);
            foreach (KeyValuePair<int, (float X, float Y, float Z, float MinDist, float MaxDist, float BaseVolume)> kvp in _simAudio3d)
            {
                if (_audioChannels.TryGetValue(kvp.Key, out var entry) && entry.Active)
                {
                    var s = kvp.Value;
                    float effVol = ComputeSimulated3dAttenuationLocked(s.BaseVolume, s.X, s.Y, s.Z, s.MinDist, s.MaxDist);
                    _audioChannels[kvp.Key] = entry with { Volume = effVol };
                }
            }
        }

        return true;
    }

    private float ComputeSimulated3dAttenuationLocked(
        float baseVolume,
        float srcX, float srcY, float srcZ,
        float minDistance, float maxDistance)
    {
        float vol = Services.AudioService.ClampVolume(baseVolume);
        if (vol <= 0f)
        {
            return 0f;
        }

        bool hasMin = float.IsFinite(minDistance) && minDistance > 0f;
        bool hasMax = float.IsFinite(maxDistance) && maxDistance > 0f;
        double mn = hasMin
            ? minDistance
            : (hasMax ? Math.Max(float.Epsilon, Math.Min(100.0, (double)maxDistance * 0.1)) : 100.0);
        double mx = hasMax && (double)maxDistance >= mn ? maxDistance : (mn * 10.0);
        float lx = LastAudioListener3d?.PosX ?? 0f;
        float ly = LastAudioListener3d?.PosY ?? 0f;
        float lz = LastAudioListener3d?.PosZ ?? 0f;
        double dx = (double)srcX - lx;
        double dy = (double)srcY - ly;
        double dz = (double)srcZ - lz;
        double dist = Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
        if (!double.IsFinite(dist))
        {
            return 0f;
        }

        if (dist >= mx)
        {
            return 0f;
        }

        if (dist <= mn)
        {
            return vol;
        }

        double t = (dist - mn) / (mx - mn);
        return Services.AudioService.ClampVolume((float)(vol * (1.0 - t)));
    }

    /// <inheritdoc/>
    public InventoryInfo? GetInventoryInfo(uint inventoryId)
    {
        lock (_gate) { return _simInventoryInfos.TryGetValue(inventoryId, out InventoryInfo? info) ? info : null; }
    }

    /// <inheritdoc/>
    public IReadOnlyList<HoveredItemInfo> GetInventoryItems(uint inventoryId)
    {
        lock (_gate) { return _simInventoryItems.TryGetValue(inventoryId, out List<HoveredItemInfo>? items) ? [.. items] : []; }
    }

    /// <inheritdoc/>
    public ItemExtraInfo? GetItemExtra(nint itemEntityHandle)
    {
        lock (_gate) { return _simItemExtras.TryGetValue(itemEntityHandle, out ItemExtraInfo? extra) ? extra : null; }
    }

    /// <inheritdoc/>
    public ItemDetails? GetItemDetails(nint itemEntityHandle, HoveredItemInfo? baseSnapshot = null)
    {
        lock (_gate)
        {
            if (!_simItemDetails.TryGetValue(itemEntityHandle, out ItemDetails? det))
            {
                return null;
            }

            if (baseSnapshot is not null && det.ItemId == 0)
            {
                det = det with
                {
                    ItemId = baseSnapshot.ItemId,
                    InventoryId = baseSnapshot.InventoryId,
                    GridX = baseSnapshot.GridX,
                    GridY = baseSnapshot.GridY,
                    Width = baseSnapshot.Width,
                    Height = baseSnapshot.Height,
                    MetadataPath = string.IsNullOrEmpty(det.MetadataPath) ? baseSnapshot.MetadataPath : det.MetadataPath,
                    BaseName = string.IsNullOrEmpty(det.BaseName) ? baseSnapshot.BaseName : det.BaseName,
                };
            }

            return det;
        }
    }

    /// <inheritdoc/>
    public IReadOnlyList<ItemModInfo> GetItemMods(nint itemEntityHandle, ItemModKindMask mask = ItemModKindMask.All)
    {
        lock (_gate)
        {
            if (!_simItemMods.TryGetValue(itemEntityHandle, out List<ItemModInfo>? mods))
            {
                return [];
            }

            return FilterModsByMask(mods, mask);
        }
    }

    /// <inheritdoc/>
    public ItemSocketsInfo? GetItemSockets(nint itemEntityHandle, bool inspectGems = true)
    {
        lock (_gate) { return _simItemSockets.TryGetValue(itemEntityHandle, out ItemSocketsInfo? s) ? s : null; }
    }

    /// <inheritdoc/>
    public IReadOnlyList<StashTabInfo> GetStashTabs(StashMode mode = StashMode.Personal)
    {
        lock (_gate) { return _simStashTabs.TryGetValue(mode, out List<StashTabInfo>? tabs) ? [.. tabs] : []; }
    }

    /// <inheritdoc/>
    public bool SelectStashTab(StashMode mode, int tabIndex)
    {
        lock (_gate)
        {
            if (tabIndex < 0)
            {
                return false;
            }

            LastSelectedStashTab = (mode, tabIndex);
            if (_simStashTabs.TryGetValue(mode, out List<StashTabInfo>? tabs))
            {
                StashTabInfo? match = tabs.FirstOrDefault(t => t.Index == tabIndex);
                if (match is not null)
                {
                    _simulatedActiveStashTab = match;
                }
            }

            return true;
        }
    }

    /// <inheritdoc/>
    public IReadOnlyList<StashAffinityEntry> GetStashAffinities(StashMode mode = StashMode.Personal)
    {
        lock (_gate) { return _simStashAffinities.TryGetValue(mode, out List<StashAffinityEntry>? list) ? [.. list] : []; }
    }

    /// <inheritdoc/>
    public WorldEntityExtraInfo? GetWorldEntityExtra(uint entityId)
    {
        lock (_gate) { return _simEntityExtras.TryGetValue(entityId, out WorldEntityExtraInfo? extra) ? extra : null; }
    }

    /// <inheritdoc/>
    public WorldLabelStateInfo GetWorldLabelState()
    {
        lock (_gate) { return _simWorldLabelState; }
    }

    /// <inheritdoc/>
    public IDisposable RegisterEntityLifecycleCallback(Action<EntityLifecycleEventArgs> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (_gate) { _simEntityLifecycleCallbacks.Add(callback); }
        return new ActionDisposable(() => { lock (_gate) { _simEntityLifecycleCallbacks.Remove(callback); } });
    }

    /// <inheritdoc/>
    public CameraStateEx GetCameraStateEx()
    {
        lock (_gate) { return _simCameraStateEx; }
    }

    /// <inheritdoc/>
    public bool SetCameraOverrides(CameraOverrides? overrides)
    {
        lock (_gate)
        {
            _simCameraOverrides = overrides;
            return true;
        }
    }

    /// <inheritdoc/>
    public IReadOnlyList<ItemFilterEntry> ListInstalledItemFilters()
    {
        lock (_gate) { return [.. _simInstalledFilters]; }
    }

    /// <inheritdoc/>
    public bool SelectItemFilter(string nameOrPath, uint filterKind = 1)
    {
        if (string.IsNullOrWhiteSpace(nameOrPath))
        {
            return false;
        }

        lock (_gate)
        {
            LastSelectedItemFilter = (nameOrPath.Trim(), filterKind);
            for (int i = 0; i < _simInstalledFilters.Count; i++)
            {
                ItemFilterEntry e = _simInstalledFilters[i];
                bool active = string.Equals(e.Name, nameOrPath.Trim(), StringComparison.OrdinalIgnoreCase)
                    || string.Equals(e.Path, nameOrPath.Trim(), StringComparison.OrdinalIgnoreCase);
                _simInstalledFilters[i] = e with { IsActive = active };
            }

            return true;
        }
    }

    /// <inheritdoc/>
    public ItemFilterResult ParseAndEvaluateItemFilter(string filterText, uint entityId, out string? customSound)
    {
        Func<string, uint, (ItemFilterResult Result, string? CustomSound)>? eval;
        lock (_gate) { eval = _simFilterSnippetEvaluator; }
        if (eval is not null)
        {
            (ItemFilterResult result, string? sound) = eval(filterText, entityId);
            customSound = sound;
            return result;
        }

        customSound = null;
        return ItemFilterResult.Unevaluated;
    }

    /// <inheritdoc/>
    public string? GetWorldItemCustomSound(uint entityId)
    {
        lock (_gate) { return _simWorldItemCustomSounds.TryGetValue(entityId, out string? s) ? s : null; }
    }

    /// <inheritdoc/>
    public IDisposable RegisterStatChangedCallback(Action<uint, int, int> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (_gate) { _simStatChangedCallbacks.Add(callback); }
        return new ActionDisposable(() => { lock (_gate) { _simStatChangedCallbacks.Remove(callback); } });
    }

    /// <inheritdoc/>
    public IReadOnlyList<string> GetStockGealBuiltins()
    {
        lock (_gate) { return [.. _simStockGealBuiltins]; }
    }

    /// <inheritdoc/>
    public IReadOnlyList<ActiveBuffInfo> GetEntityBuffs(uint entityId = 0)
    {
        lock (_gate)
        {
            if (_simEntityBuffs.TryGetValue(entityId, out List<ActiveBuffInfo>? buffs))
            {
                return [.. buffs];
            }

            if (entityId == 0 && _simulatedLocalPlayerId != 0 && _simEntityBuffs.TryGetValue(_simulatedLocalPlayerId, out buffs))
            {
                return [.. buffs];
            }

            return [];
        }
    }

    /// <inheritdoc/>
    public IDisposable RegisterBuffCallback(Action<BuffChangedEventArgs> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (_gate) { _simBuffCallbacks.Add(callback); }
        return new ActionDisposable(() => { lock (_gate) { _simBuffCallbacks.Remove(callback); } });
    }

    /// <inheritdoc/>
    public PlayerIdentityInfo? GetPlayerIdentity(uint entityId = 0)
    {
        lock (_gate)
        {
            if (_simPlayerIdentities.TryGetValue(entityId, out PlayerIdentityInfo? id))
            {
                return id;
            }

            if (entityId == 0 && _simulatedLocalPlayerId != 0 && _simPlayerIdentities.TryGetValue(_simulatedLocalPlayerId, out id))
            {
                return id;
            }

            return null;
        }
    }

    /// <inheritdoc/>
    public IDisposable RegisterPlayerLifecycleCallback(Action<int, uint, uint, uint> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (_gate) { _simPlayerLifecycleCallbacks.Add(callback); }
        return new ActionDisposable(() => { lock (_gate) { _simPlayerLifecycleCallbacks.Remove(callback); } });
    }

    /// <inheritdoc/>
    public ActorStateInfo? GetActorState(uint entityId = 0)
    {
        lock (_gate)
        {
            if (_simActorStates.TryGetValue(entityId, out ActorStateInfo? s))
            {
                return s;
            }

            if (entityId == 0 && _simulatedLocalPlayerId != 0 && _simActorStates.TryGetValue(_simulatedLocalPlayerId, out s))
            {
                return s;
            }

            return null;
        }
    }

    /// <inheritdoc/>
    public IReadOnlyList<ActorSkillInfo> GetActorSkills(uint entityId = 0)
    {
        lock (_gate)
        {
            if (_simActorSkills.TryGetValue(entityId, out List<ActorSkillInfo>? list))
            {
                return [.. list];
            }

            if (entityId == 0 && _simulatedLocalPlayerId != 0 && _simActorSkills.TryGetValue(_simulatedLocalPlayerId, out list))
            {
                return [.. list];
            }

            return [];
        }
    }

    /// <inheritdoc/>
    public IReadOnlyList<DeployedObjectInfo> GetDeployedObjects(uint entityId = 0)
    {
        lock (_gate)
        {
            if (_simDeployedObjects.TryGetValue(entityId, out List<DeployedObjectInfo>? list))
            {
                return [.. list];
            }

            if (entityId == 0 && _simulatedLocalPlayerId != 0 && _simDeployedObjects.TryGetValue(_simulatedLocalPlayerId, out list))
            {
                return [.. list];
            }

            return [];
        }
    }

    /// <inheritdoc/>
    public TerrainInfo? GetTerrainInfo()
    {
        lock (_gate) { return _simTerrainInfo; }
    }

    /// <inheritdoc/>
    public byte[]? ReadTerrainWalkability(uint layer = 0)
    {
        lock (_gate)
        {
            byte[]? src = layer == 1 ? _simTerrainLayer1 : _simTerrainLayer0;
            return src?.ToArray();
        }
    }

    /// <inheritdoc/>
    public bool TryGetTerrainHeight(float x, float y, bool isGridCoords, out float height)
    {
        Func<float, float, bool, (bool Hit, float Height)>? fn;
        lock (_gate) { fn = _simTerrainHeightResolver; }
        if (fn is not null)
        {
            (bool hit, float h) = fn(x, y, isGridCoords);
            height = h;
            return hit;
        }

        height = 0f;
        return false;
    }

    /// <inheritdoc/>
    public IReadOnlyList<MinimapIconInfo> GetMinimapIcons()
    {
        lock (_gate) { return [.. _simMinimapIcons]; }
    }

    /// <inheritdoc/>
    public PassiveTreeStateInfo? GetPassiveTreeState(bool atlasTree = false)
    {
        lock (_gate) { return _simPassiveStates.TryGetValue(atlasTree, out PassiveTreeStateInfo? s) ? s : null; }
    }

    /// <inheritdoc/>
    public IReadOnlyList<ushort> GetAllocatedPassives(bool atlasTree = false, bool includeClusters = true)
    {
        lock (_gate) { return _simAllocatedPassives.TryGetValue(atlasTree, out List<ushort>? list) ? [.. list] : []; }
    }

    /// <inheritdoc/>
    public bool SetPassiveSearchText(bool atlasTree, string query)
    {
        lock (_gate)
        {
            LastPassiveSearchText = (atlasTree, query ?? string.Empty);
            return true;
        }
    }

    /// <inheritdoc/>
    public IReadOnlyList<ItemModInfo> GetMonsterMods(uint entityId, ItemModKindMask mask = ItemModKindMask.All)
    {
        lock (_gate)
        {
            return _simMonsterMods.TryGetValue(entityId, out List<ItemModInfo>? mods)
                ? FilterModsByMask(mods, mask)
                : [];
        }
    }

    /// <inheritdoc/>
    public GroundEffectInfo? GetGroundEffect(uint entityId)
    {
        lock (_gate) { return _simGroundEffects.TryGetValue(entityId, out GroundEffectInfo? g) ? g : null; }
    }

    /// <summary>Registered simulated packet observers and entity lifecycle callbacks (tests check for leaks).</summary>
    internal (int PacketObservers, int EntityLifecycleCallbacks) SimSubscriptionCounts
    {
        get
        {
            lock (_gate)
            {
                return (_simPacketObservers.Count, _simEntityLifecycleCallbacks.Count);
            }
        }
    }

    /// <inheritdoc/>
    public IDisposable RegisterPacketObserver(PacketObserverFlags flags, Action<ObservedPacketEventArgs> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        if (flags == PacketObserverFlags.None)
        {
            return NoopDisposable.Instance;
        }

        var entry = (flags, callback);
        lock (_gate) { _simPacketObservers.Add(entry); }
        return new ActionDisposable(() => { lock (_gate) { _simPacketObservers.Remove(entry); } });
    }

    /// <inheritdoc/>
    public IDisposable RegisterNativeRuleset(
        byte rulesetId,
        Action<AreaEventArgs> onAreaEntered,
        Action<ReadOnlyMemory<byte>> onRulesetUpdate,
        Action<float> onFrame,
        Action onAreaLeft,
        Action<nint>? onCreated,
        Action<uint, string>? onScriptEvent,
        Action<float>? onTick)
    {
        IDisposable inner = RegisterNativeRuleset(rulesetId, onAreaEntered, onRulesetUpdate, onFrame, onAreaLeft);
        lock (_gate)
        {
            _simRulesetExtraCallbacks[rulesetId] = (onCreated, onScriptEvent, onTick);
        }

        return new ActionDisposable(() =>
        {
            lock (_gate) { _simRulesetExtraCallbacks.Remove(rulesetId); }
            inner.Dispose();
        });
    }

    /// <summary>Dispatches a simulated <c>ClientRuleset::OnCreated</c> callback.</summary>
    public void SimulateNativeRulesetCreated(byte rulesetId, nint instanceClientHandle)
    {
        Action<nint>? cb;
        lock (_gate) { cb = _simRulesetExtraCallbacks.TryGetValue(rulesetId, out var e) ? e.OnCreated : null; }
        cb?.Invoke(instanceClientHandle);
    }

    /// <summary>Dispatches a simulated <c>ClientRuleset::OnScriptEvent</c> callback.</summary>
    public void SimulateNativeRulesetScriptEvent(byte rulesetId, uint sourceEntityId, string eventName)
    {
        Action<uint, string>? cb;
        lock (_gate) { cb = _simRulesetExtraCallbacks.TryGetValue(rulesetId, out var e) ? e.OnScriptEvent : null; }
        cb?.Invoke(sourceEntityId, eventName);
    }

    /// <summary>Dispatches a simulated <c>ClientRuleset::OnTick</c> callback.</summary>
    public void SimulateNativeRulesetTick(byte rulesetId, float fixedDt)
    {
        Action<float>? cb;
        lock (_gate) { cb = _simRulesetExtraCallbacks.TryGetValue(rulesetId, out var e) ? e.OnTick : null; }
        cb?.Invoke(fixedDt);
    }

    private readonly Dictionary<uint, SimulatedAtlasWidget> _simAtlasWidgets = [];
    private uint _nextSimAtlasWidgetId = 1;
    private Action<uint>? _simAtlasWidgetClickCallback;
    private long _simAtlasWidgetClickToken;

    /// <summary>Snapshot of a custom Central Atlas widget registered against <see cref="SimulatedNativeBridge"/>.</summary>
    public sealed record SimulatedAtlasWidget(
        uint WidgetId,
        LocalExile.Client.Sdk.AtlasWidgetKind Kind,
        string Title,
        string Text,
        string Tooltip,
        string ActiveTooltip,
        int Progress,
        int MaxProgress,
        bool IsActive,
        float OffsetX,
        float OffsetY);

    // Mirrors kMaxRegisteredAtlasWidgets in src/native-shim/src/atlas_widgets_patch.cpp.
    private const int MaxSimulatedAtlasWidgets = 32;

    // Mirrors the native NmAtlasWidgetDesc fixed buffers (Title/Text 64 bytes, Tooltip/ActiveTooltip
    // 256 bytes, NUL-terminated): keep at most capacity-1 UTF-8 bytes without splitting a code point.
    private static string TruncateSimulatedAtlasUtf8(string? value, int capacity)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        int maxBytes = capacity - 1;
        if (System.Text.Encoding.UTF8.GetByteCount(value) <= maxBytes)
        {
            return value;
        }

        Span<byte> buf = stackalloc byte[maxBytes];
        System.Text.Encoder encoder = System.Text.Encoding.UTF8.GetEncoder();
        encoder.Convert(value.AsSpan(), buf, flush: true, out _, out int written, out _);
        return System.Text.Encoding.UTF8.GetString(buf[..written]);
    }
    private const float MaxSimulatedAtlasWidgetOffset = 10_000f;

    /// <summary>Controls whether simulated Central Atlas widget support is advertised.</summary>
    public bool EnableSimulatedAtlasWidgets { get; set; } = true;

    /// <inheritdoc/>
    public bool SupportsAtlasWidgets => !Volatile.Read(ref _disposed) && EnableSimulatedAtlasWidgets;

    private static bool IsValidSimulatedAtlasWidgetArgs(
        LocalExile.Client.Sdk.AtlasWidgetKind kind,
        int progress,
        int maxProgress,
        float offsetX,
        float offsetY) =>
        (kind == LocalExile.Client.Sdk.AtlasWidgetKind.Beacon || kind == LocalExile.Client.Sdk.AtlasWidgetKind.Counter)
        && progress >= 0
        && maxProgress >= 0
        && float.IsFinite(offsetX) && MathF.Abs(offsetX) <= MaxSimulatedAtlasWidgetOffset
        && float.IsFinite(offsetY) && MathF.Abs(offsetY) <= MaxSimulatedAtlasWidgetOffset;

    /// <inheritdoc/>
    public uint RegisterAtlasWidget(
        LocalExile.Client.Sdk.AtlasWidgetKind kind,
        string? title,
        string? text,
        string? tooltip,
        string? activeTooltip,
        int progress,
        int maxProgress,
        bool isActive,
        float offsetX,
        float offsetY)
    {
        if (Volatile.Read(ref _disposed) || !EnableSimulatedAtlasWidgets
            || !IsValidSimulatedAtlasWidgetArgs(kind, progress, maxProgress, offsetX, offsetY))
        {
            return 0;
        }

        lock (_gate)
        {
            if (_nextSimAtlasWidgetId == 0 || _simAtlasWidgets.Count >= MaxSimulatedAtlasWidgets)
            {
                return 0;
            }

            uint id = _nextSimAtlasWidgetId++;
            _simAtlasWidgets[id] = new SimulatedAtlasWidget(
                id,
                kind,
                TruncateSimulatedAtlasUtf8(title, 64),
                TruncateSimulatedAtlasUtf8(text, 64),
                TruncateSimulatedAtlasUtf8(tooltip, 256),
                TruncateSimulatedAtlasUtf8(activeTooltip, 256),
                progress,
                maxProgress,
                isActive,
                offsetX,
                offsetY);
            return id;
        }
    }

    /// <inheritdoc/>
    public bool UpdateAtlasWidget(
        uint widgetId,
        LocalExile.Client.Sdk.AtlasWidgetKind kind,
        string? title,
        string? text,
        string? tooltip,
        string? activeTooltip,
        int progress,
        int maxProgress,
        bool isActive,
        float offsetX,
        float offsetY)
    {
        if (Volatile.Read(ref _disposed) || !EnableSimulatedAtlasWidgets
            || !IsValidSimulatedAtlasWidgetArgs(kind, progress, maxProgress, offsetX, offsetY))
        {
            return false;
        }

        lock (_gate)
        {
            if (!_simAtlasWidgets.ContainsKey(widgetId))
            {
                return false;
            }

            _simAtlasWidgets[widgetId] = new SimulatedAtlasWidget(
                widgetId,
                kind,
                TruncateSimulatedAtlasUtf8(title, 64),
                TruncateSimulatedAtlasUtf8(text, 64),
                TruncateSimulatedAtlasUtf8(tooltip, 256),
                TruncateSimulatedAtlasUtf8(activeTooltip, 256),
                progress,
                maxProgress,
                isActive,
                offsetX,
                offsetY);
            return true;
        }
    }

    /// <inheritdoc/>
    public bool UnregisterAtlasWidget(uint widgetId)
    {
        if (Volatile.Read(ref _disposed))
        {
            return false;
        }

        lock (_gate)
        {
            return _simAtlasWidgets.Remove(widgetId);
        }
    }

    /// <inheritdoc/>
    public void ClearAtlasWidgets()
    {
        if (Volatile.Read(ref _disposed))
        {
            return;
        }

        lock (_gate)
        {
            _simAtlasWidgets.Clear();
        }
    }

    /// <inheritdoc/>
    public IDisposable RegisterAtlasWidgetClickCallback(Action<uint> onClick)
    {
        ArgumentNullException.ThrowIfNull(onClick);
        long token;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed))
            {
                return new ActionDisposable(static () => { });
            }

            token = ++_simAtlasWidgetClickToken;
            _simAtlasWidgetClickCallback = onClick;
        }

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                if (_simAtlasWidgetClickToken == token)
                {
                    _simAtlasWidgetClickCallback = null;
                    _simAtlasWidgetClickToken = 0;
                }
            }
        });
    }

    /// <summary>Returns a snapshot of all currently registered simulated Central Atlas widgets.</summary>
    public IReadOnlyList<SimulatedAtlasWidget> GetSimulatedAtlasWidgets()
    {
        lock (_gate)
        {
            return [.. _simAtlasWidgets.Values.OrderBy(w => w.WidgetId)];
        }
    }

    /// <summary>Dispatches a simulated player click on a registered Central Atlas beacon.</summary>
    public bool SimulateAtlasWidgetClick(uint widgetId)
    {
        Action<uint>? cb;
        lock (_gate)
        {
            if (!_simAtlasWidgets.TryGetValue(widgetId, out var widget) || widget.Kind != LocalExile.Client.Sdk.AtlasWidgetKind.Beacon)
            {
                return false;
            }

            cb = _simAtlasWidgetClickCallback;
        }

        cb?.Invoke(widgetId);
        return cb is not null;
    }

    private static List<ItemModInfo> FilterModsByMask(List<ItemModInfo> mods, ItemModKindMask mask)
    {
        if (mask == ItemModKindMask.All)
        {
            return [.. mods];
        }

        var result = new List<ItemModInfo>(mods.Count);
        foreach (ItemModInfo m in mods)
        {
            ItemModKindMask bit = m.Kind switch
            {
                ItemModKind.Implicit => ItemModKindMask.Implicit,
                ItemModKind.Explicit => ItemModKindMask.Explicit,
                ItemModKind.Enchant => ItemModKindMask.Enchant,
                ItemModKind.Scourge => ItemModKindMask.Scourge,
                ItemModKind.Hidden => ItemModKindMask.Hidden,
                _ => ItemModKindMask.Explicit,
            };
            if ((mask & bit) != 0)
            {
                result.Add(m);
            }
        }

        return result;
    }
}
