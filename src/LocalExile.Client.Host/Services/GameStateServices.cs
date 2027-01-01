using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Client.Host.Services;

/// <summary>
/// Managed <see cref="IInventoryService"/> bridging inventory inspection, stash tab listing/switching,
/// stock affinity queries, and deep item details (mods, rolls, sockets, gems, defences, weapon stats).
/// </summary>
public sealed class InventoryService(INativeBridge bridge) : IInventoryService
{
    /// <inheritdoc/>
    public InventoryInfo? GetInventoryInfo(uint inventoryId) => bridge.GetInventoryInfo(inventoryId);

    /// <inheritdoc/>
    public InventorySnapshot? GetInventory(uint inventoryId)
    {
        InventoryInfo? info = bridge.GetInventoryInfo(inventoryId);
        IReadOnlyList<HoveredItemInfo> items = bridge.GetInventoryItems(inventoryId);
        if (info is null && items.Count == 0)
        {
            return null;
        }

        return new InventorySnapshot(
            InventoryId: info?.InventoryId ?? inventoryId,
            Width: info?.Width ?? 0,
            Height: info?.Height ?? 0,
            Items: items)
        {
            InventoryType = info?.InventoryType ?? 0u,
        };
    }

    /// <inheritdoc/>
    public IReadOnlyList<HoveredItemInfo> GetInventoryItems(uint inventoryId) => bridge.GetInventoryItems(inventoryId);

    /// <inheritdoc/>
    public ItemExtraInfo? GetItemExtra(nint itemEntityHandle) => bridge.GetItemExtra(itemEntityHandle);

    /// <inheritdoc/>
    public ItemDetails? GetItemDetails(nint itemEntityHandle) => bridge.GetItemDetails(itemEntityHandle);

    /// <inheritdoc/>
    public ItemDetails? GetItemDetails(uint inventoryId, uint itemId)
    {
        IReadOnlyList<HoveredItemInfo> items = bridge.GetInventoryItems(inventoryId);
        HoveredItemInfo? match = null;
        foreach (HoveredItemInfo item in items)
        {
            if (item.ItemId == itemId)
            {
                match = item;
                break;
            }
        }

        if (match is null || match.EntityHandle == nint.Zero)
        {
            return null;
        }

        return bridge.GetItemDetails(match.EntityHandle, match);
    }

    /// <inheritdoc/>
    public IReadOnlyList<ItemModInfo> GetItemMods(nint itemEntityHandle, ItemModKindMask mask = ItemModKindMask.All) =>
        bridge.GetItemMods(itemEntityHandle, mask);

    /// <inheritdoc/>
    public ItemSocketsInfo? GetItemSockets(nint itemEntityHandle) => bridge.GetItemSockets(itemEntityHandle);

    /// <inheritdoc/>
    public IReadOnlyList<StashTabInfo> GetStashTabs(StashMode mode = StashMode.Personal) => bridge.GetStashTabs(mode);

    /// <inheritdoc/>
    public IReadOnlyList<StashTabInfo> GetStashTabs(bool includeGuild)
    {
        IReadOnlyList<StashTabInfo> personal = bridge.GetStashTabs(StashMode.Personal);
        if (!includeGuild)
        {
            return personal;
        }

        IReadOnlyList<StashTabInfo> guild = bridge.GetStashTabs(StashMode.Guild);
        if (guild.Count == 0)
        {
            return personal;
        }

        var combined = new List<StashTabInfo>(personal.Count + guild.Count);
        combined.AddRange(personal);
        combined.AddRange(guild);
        return combined;
    }

    /// <inheritdoc/>
    public bool SelectStashTab(int tabIndex, StashMode mode = StashMode.Personal) =>
        tabIndex >= 0 && bridge.SelectStashTab(mode, tabIndex);

    /// <inheritdoc/>
    public IReadOnlyList<StashAffinityEntry> GetStashAffinities(StashMode mode = StashMode.Personal) =>
        bridge.GetStashAffinities(mode);
}

/// <summary>
/// Managed <see cref="IBuffsService"/> bridging live entity buffs/debuffs/flasks and native add/remove events.
/// </summary>
public sealed class BuffsService : IBuffsService, IDisposable
{
    private readonly INativeBridge _bridge;
    private readonly Action<string, string, string>? _log;
    private readonly Lock _gate = new();
    private IDisposable? _nativeSub;
    private event Action<BuffChangedEventArgs>? _buffAdded;
    private event Action<BuffChangedEventArgs>? _buffRemoved;
    private bool _disposed;

    /// <summary>Creates a new <see cref="BuffsService"/> wired to <paramref name="bridge"/>.</summary>
    public BuffsService(INativeBridge bridge, Action<string, string, string>? log = null)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        _log = log;
    }

    /// <inheritdoc/>
    public event Action<BuffChangedEventArgs>? BuffAdded
    {
        add
        {
            lock (_gate)
            {
                _buffAdded += value;
                EnsureSubscribedLocked();
            }
        }
        remove
        {
            lock (_gate)
            {
                _buffAdded -= value;
                ReleaseIfUnusedLocked();
            }
        }
    }

    /// <inheritdoc/>
    public event Action<BuffChangedEventArgs>? BuffRemoved
    {
        add
        {
            lock (_gate)
            {
                _buffRemoved += value;
                EnsureSubscribedLocked();
            }
        }
        remove
        {
            lock (_gate)
            {
                _buffRemoved -= value;
                ReleaseIfUnusedLocked();
            }
        }
    }

    /// <inheritdoc/>
    public IReadOnlyList<ActiveBuffInfo> GetBuffs(uint entityId = 0) => _bridge.GetEntityBuffs(entityId);

    /// <inheritdoc/>
    public bool HasBuff(string buffId, uint entityId = 0)
    {
        if (string.IsNullOrWhiteSpace(buffId))
        {
            return false;
        }

        IReadOnlyList<ActiveBuffInfo> buffs = _bridge.GetEntityBuffs(entityId);
        foreach (ActiveBuffInfo b in buffs)
        {
            if (string.Equals(b.BuffId, buffId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private void EnsureSubscribedLocked()
    {
        if (!_disposed && _nativeSub is null && (_buffAdded is not null || _buffRemoved is not null))
        {
            _nativeSub = _bridge.RegisterBuffCallback(HandleBuffEvent);
        }
    }

    private void ReleaseIfUnusedLocked()
    {
        if (_buffAdded is null && _buffRemoved is null && _nativeSub is not null)
        {
            _nativeSub.Dispose();
            _nativeSub = null;
        }
    }

    private void HandleBuffEvent(BuffChangedEventArgs args)
    {
        Action<BuffChangedEventArgs>? handlers;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            handlers = args.IsAdded ? _buffAdded : _buffRemoved;
        }

        if (handlers is null)
        {
            return;
        }

        foreach (Delegate d in handlers.GetInvocationList())
        {
            try
            {
                ((Action<BuffChangedEventArgs>)d)(args);
            }
            catch (Exception ex)
            {
                _log?.Invoke("ERROR", "buffs", $"Buff event handler failed: {ex.Message}");
            }
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        IDisposable? sub;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            sub = _nativeSub;
            _nativeSub = null;
            _buffAdded = null;
            _buffRemoved = null;
        }

        sub?.Dispose();
    }
}

/// <summary>
/// Managed <see cref="IPlayerService"/> bridging player identity, death/respawn/level-up lifecycle events,
/// and actor state/skills/cooldowns/deployed objects.
/// </summary>
public sealed class PlayerService : IPlayerService, IDisposable
{
    private readonly INativeBridge _bridge;
    private readonly GameLifecycle _lifecycle;
    private readonly Action<string, string, string>? _log;
    private readonly Lock _gate = new();
    private IDisposable? _nativeSub;
    private event Action<PlayerDiedEventArgs>? _playerDied;
    private event Action<PlayerRespawnedEventArgs>? _playerRespawned;
    private event Action<PlayerLevelUpEventArgs>? _levelUp;
    private Action<PlayerActionEvent>? _actionChanged;
    private bool _recordingActions;
    private bool _disposed;

    /// <summary>Creates a new <see cref="PlayerService"/> wired to <paramref name="bridge"/> and <paramref name="lifecycle"/>.</summary>
    public PlayerService(INativeBridge bridge, GameLifecycle lifecycle, Action<string, string, string>? log = null)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        _lifecycle = lifecycle ?? throw new ArgumentNullException(nameof(lifecycle));
        _log = log;
    }

    /// <inheritdoc/>
    public event Action<PlayerDiedEventArgs>? PlayerDied
    {
        add { lock (_gate) { _playerDied += value; EnsureSubscribedLocked(); } }
        remove { lock (_gate) { _playerDied -= value; ReleaseIfUnusedLocked(); } }
    }

    /// <inheritdoc/>
    public event Action<PlayerRespawnedEventArgs>? PlayerRespawned
    {
        add { lock (_gate) { _playerRespawned += value; EnsureSubscribedLocked(); } }
        remove { lock (_gate) { _playerRespawned -= value; ReleaseIfUnusedLocked(); } }
    }

    /// <inheritdoc/>
    public event Action<PlayerLevelUpEventArgs>? LevelUp
    {
        add { lock (_gate) { _levelUp += value; EnsureSubscribedLocked(); } }
        remove { lock (_gate) { _levelUp -= value; ReleaseIfUnusedLocked(); } }
    }

    /// <inheritdoc/>
    public bool ActionEventsAvailable => _bridge.ActionEventsAvailable;

    /// <inheritdoc/>
    public event Action<PlayerActionEvent>? ActionChanged
    {
        add { lock (_gate) { if (!_disposed) _actionChanged += value; } }
        remove { lock (_gate) { _actionChanged -= value; } }
    }

    /// <summary>Delivers the action events of the last frame. Recording follows the subscriptions.</summary>
    internal void TickActionEvents()
    {
        IReadOnlyList<PlayerActionEvent> events;
        lock (_gate)
        {
            if (_disposed) return;
            if (_actionChanged is null)
            {
                if (_recordingActions) _bridge.StopActionEvents();
                _recordingActions = false;
                return;
            }

            _recordingActions = true;
            events = _bridge.PollActionEvents();
        }

        foreach (PlayerActionEvent actionEvent in events)
        {
            Action<PlayerActionEvent>? handlers;
            // Read again for every event: a handler can unsubscribe, or unload a mod, part-way through the batch.
            lock (_gate) handlers = _actionChanged;
            foreach (Action<PlayerActionEvent> handler in Delegate.EnumerateInvocationList(handlers))
            {
                try { handler(actionEvent); }
                catch (Exception ex) { _log?.Invoke("ERROR", "player", $"ActionChanged handler failed: {ex.Message}"); }
            }
        }
    }

    /// <inheritdoc/>
    public PlayerIdentityInfo? GetIdentity(uint entityId = 0) => _bridge.GetPlayerIdentity(entityId);

    /// <inheritdoc/>
    public ActorStateInfo? GetActorState(uint entityId = 0) => _bridge.GetActorState(entityId);

    /// <inheritdoc/>
    public ActorSkillsSnapshot? GetActorSkills(uint entityId = 0)
    {
        ActorStateInfo? state = _bridge.GetActorState(entityId);
        IReadOnlyList<ActorSkillInfo> skills = _bridge.GetActorSkills(entityId);
        IReadOnlyList<DeployedObjectInfo> deployed = _bridge.GetDeployedObjects(entityId);
        if (state is null && skills.Count == 0 && deployed.Count == 0)
        {
            return null;
        }

        uint resolvedId = state?.EntityId ?? entityId;
        ActorStateInfo effectiveState = state ?? new ActorStateInfo(resolvedId, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, skills.Count, deployed.Count);
        return new ActorSkillsSnapshot(resolvedId, effectiveState, skills, deployed);
    }

    /// <inheritdoc/>
    public IReadOnlyList<ActorSkillInfo> GetSkills(uint entityId = 0) => _bridge.GetActorSkills(entityId);

    /// <inheritdoc/>
    public IReadOnlyList<DeployedObjectInfo> GetDeployedObjects(uint entityId = 0) => _bridge.GetDeployedObjects(entityId);

    private void EnsureSubscribedLocked()
    {
        if (!_disposed && _nativeSub is null && (_playerDied is not null || _playerRespawned is not null || _levelUp is not null))
        {
            _nativeSub = _bridge.RegisterPlayerLifecycleCallback(HandleNativeLifecycle);
        }
    }

    private void ReleaseIfUnusedLocked()
    {
        if (_playerDied is null && _playerRespawned is null && _levelUp is null && _nativeSub is not null)
        {
            _nativeSub.Dispose();
            _nativeSub = null;
        }
    }

    private void HandleNativeLifecycle(int eventKind, uint entityId, uint param0, uint param1)
    {
        string areaId = _lifecycle.CurrentAreaId ?? string.Empty;
        WorldPosition3D pos = _bridge.GetWorldEntity(entityId)?.Position
            ?? _bridge.GetLocalPlayerEntity()?.Position
            ?? default;

        switch ((NmPlayerLifecycleEvent)eventKind)
        {
            case NmPlayerLifecycleEvent.Died:
            {
                Action<PlayerDiedEventArgs>? handlers;
                lock (_gate) { if (_disposed) return; handlers = _playerDied; }
                if (handlers is null) return;
                uint killerId = param0;
                string? killerName = killerId != 0
                    ? _bridge.GetWorldEntityExtra(killerId)?.DisplayName ?? _bridge.GetWorldEntity(killerId)?.MetadataPath
                    : null;
                var args = new PlayerDiedEventArgs(entityId, areaId, pos, killerName, killerId);
                foreach (Delegate d in handlers.GetInvocationList())
                {
                    try { ((Action<PlayerDiedEventArgs>)d)(args); }
                    catch (Exception ex) { _log?.Invoke("ERROR", "player", $"PlayerDied handler failed: {ex.Message}"); }
                }

                break;
            }
            case NmPlayerLifecycleEvent.Respawned:
            {
                Action<PlayerRespawnedEventArgs>? handlers;
                lock (_gate) { if (_disposed) return; handlers = _playerRespawned; }
                if (handlers is null) return;
                var args = new PlayerRespawnedEventArgs(entityId, areaId, pos);
                foreach (Delegate d in handlers.GetInvocationList())
                {
                    try { ((Action<PlayerRespawnedEventArgs>)d)(args); }
                    catch (Exception ex) { _log?.Invoke("ERROR", "player", $"PlayerRespawned handler failed: {ex.Message}"); }
                }

                break;
            }
            case NmPlayerLifecycleEvent.LevelUp:
            {
                Action<PlayerLevelUpEventArgs>? handlers;
                lock (_gate) { if (_disposed) return; handlers = _levelUp; }
                if (handlers is null) return;
                int newLevel = checked((int)param0);
                int prevLevel = checked((int)param1);
                var args = new PlayerLevelUpEventArgs(entityId, newLevel, prevLevel);
                foreach (Delegate d in handlers.GetInvocationList())
                {
                    try { ((Action<PlayerLevelUpEventArgs>)d)(args); }
                    catch (Exception ex) { _log?.Invoke("ERROR", "player", $"LevelUp handler failed: {ex.Message}"); }
                }

                break;
            }
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        IDisposable? sub;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            sub = _nativeSub;
            _nativeSub = null;
            _playerDied = null;
            _playerRespawned = null;
            _levelUp = null;
            _actionChanged = null;
            if (_recordingActions) _bridge.StopActionEvents();
            _recordingActions = false;
        }

        sub?.Dispose();
    }
}

/// <summary>
/// Managed <see cref="ITerrainService"/> bridging terrain walkability grids, elevation queries, and minimap icons.
/// </summary>
public sealed class TerrainService(INativeBridge bridge, GameLifecycle lifecycle) : ITerrainService
{
    /// <inheritdoc/>
    public TerrainInfo? GetTerrainInfo() => bridge.GetTerrainInfo();

    /// <inheritdoc/>
    public TerrainGridSnapshot? GetTerrainGrid(bool includeMinimapIcons = true, bool includeProjectileLayer = false)
    {
        TerrainInfo? info = bridge.GetTerrainInfo();
        if (info is null)
        {
            return null;
        }

        byte[] layer0 = bridge.ReadTerrainWalkability(0u) ?? [];
        byte[]? layer1 = includeProjectileLayer ? bridge.ReadTerrainWalkability(1u) : null;
        IReadOnlyList<MinimapIconInfo> icons = includeMinimapIcons ? bridge.GetMinimapIcons() : [];
        return new TerrainGridSnapshot(
            AreaId: lifecycle.CurrentAreaId ?? string.Empty,
            Info: info,
            Layer0WalkabilityBytes: layer0,
            Layer1WalkabilityBytes: layer1,
            MinimapIcons: icons);
    }

    /// <inheritdoc/>
    public byte GetWalkability(int gridX, int gridY, int layer = 0)
    {
        TerrainInfo? info = bridge.GetTerrainInfo();
        if (info is null || gridX < 0 || gridY < 0 || gridX >= info.Width || gridY >= info.Height || info.RowStrideBytes <= 0)
        {
            return 0;
        }

        byte[]? data = bridge.ReadTerrainWalkability(layer == 1 ? 1u : 0u);
        if (data is null)
        {
            return 0;
        }

        int byteIndex = (gridY * info.RowStrideBytes) + (gridX >> 1);
        if ((uint)byteIndex >= (uint)data.Length)
        {
            return 0;
        }

        byte packed = data[byteIndex];
        return (byte)((gridX & 1) == 0 ? (packed & 0x0F) : ((packed >> 4) & 0x0F));
    }

    /// <inheritdoc/>
    public bool TryGetHeight(float x, float y, out float height, bool isGridCoords = true) =>
        bridge.TryGetTerrainHeight(x, y, isGridCoords, out height);

    /// <inheritdoc/>
    public IReadOnlyList<MinimapIconInfo> GetMinimapIcons() => bridge.GetMinimapIcons();
}

/// <summary>
/// Managed <see cref="IPassiveTreeService"/> bridging character/Atlas passive allocations and search highlighting.
/// </summary>
public sealed class PassiveTreeService(INativeBridge bridge) : IPassiveTreeService
{
    /// <inheritdoc/>
    public PassiveTreeStateInfo? GetTreeState(bool atlasTree = false) => bridge.GetPassiveTreeState(atlasTree);

    /// <inheritdoc/>
    public AllocatedPassivesSnapshot GetAllocatedPassives(bool atlasTree = false, bool includeClusters = true)
    {
        IReadOnlyList<ushort> nodes = bridge.GetAllocatedPassives(atlasTree, includeClusters);
        PassiveTreeStateInfo state = bridge.GetPassiveTreeState(atlasTree)
            ?? new PassiveTreeStateInfo(atlasTree, nodes.Count, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        return new AllocatedPassivesSnapshot(atlasTree, state, nodes);
    }

    /// <inheritdoc/>
    public bool IsNodeAllocated(ushort nodeId, bool atlasTree = false)
    {
        IReadOnlyList<ushort> nodes = bridge.GetAllocatedPassives(atlasTree, includeClusters: true);
        for (int i = 0; i < nodes.Count; i++)
        {
            if (nodes[i] == nodeId)
            {
                return true;
            }
        }

        return false;
    }

    /// <inheritdoc/>
    public bool SetSearchText(string query, bool atlasTree = false) =>
        bridge.SetPassiveSearchText(atlasTree, query ?? string.Empty);
}

/// <summary>
/// Managed <see cref="IPacketObserverService"/> providing strictly read-only stock packet and ruleset observation.
/// </summary>
public sealed class PacketObserverService(INativeBridge bridge, Action<string, string, string>? log = null) : IPacketObserverService
{
    /// <inheritdoc/>
    public IDisposable ObservePackets(PacketObserverFlags flags, Action<ObservedPacketEventArgs> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        if (flags == PacketObserverFlags.None)
        {
            return NoopDisposable.Instance;
        }

        return bridge.RegisterPacketObserver(flags, args =>
        {
            try
            {
                callback(args);
            }
            catch (Exception ex)
            {
                log?.Invoke("ERROR", "packet-observer", $"Packet observer failed (op=0x{args.Opcode:X4}): {ex.Message}");
            }
        });
    }

    /// <inheritdoc/>
    public IDisposable ObserveServerPackets(ushort? opcodeFilter, Action<ObservedPacketEventArgs> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return ObservePackets(PacketObserverFlags.ServerToClientRaw, args =>
        {
            if (!opcodeFilter.HasValue || args.Opcode == opcodeFilter.Value)
            {
                callback(args);
            }
        });
    }

    /// <inheritdoc/>
    public IDisposable ObserveClientPackets(ushort? opcodeFilter, Action<ObservedPacketEventArgs> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return ObservePackets(PacketObserverFlags.ClientToServerRaw, args =>
        {
            if (!opcodeFilter.HasValue || args.Opcode == opcodeFilter.Value)
            {
                callback(args);
            }
        });
    }

    /// <inheritdoc/>
    public IDisposable ObserveRulesetPackets(byte? rulesetIdFilter, Action<ObservedPacketEventArgs> callback, bool includeClientToServer = false)
    {
        ArgumentNullException.ThrowIfNull(callback);
        PacketObserverFlags flags = includeClientToServer
            ? PacketObserverFlags.ServerToClientRuleset | PacketObserverFlags.ClientToServerRuleset
            : PacketObserverFlags.ServerToClientRuleset;
        return ObservePackets(flags, args =>
        {
            if (!rulesetIdFilter.HasValue || args.RulesetId == rulesetIdFilter.Value)
            {
                callback(args);
            }
        });
    }
}
