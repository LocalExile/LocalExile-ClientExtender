using System.Collections.Concurrent;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Sdk.Protocol;

namespace LocalExile.Client.ServerBridge;

/// <summary>
/// Portable JSON snapshot of a single item residing inside a client inventory or stash container.
/// </summary>
public sealed record ClientInventoryItemSnapshot(
    uint ItemId,
    uint InventoryId,
    int GridX,
    int GridY,
    int Width,
    int Height,
    string MetadataPath,
    string BaseName,
    string? DisplayName = null,
    uint StackSize = 1,
    uint MaxStackSize = 1,
    ItemRarity Rarity = ItemRarity.Normal,
    bool IsIdentified = true,
    bool IsCorrupted = false,
    int ItemLevel = 0,
    int RequiredLevel = 0,
    uint ItemClassId = 0,
    int Quality = 0,
    int SocketCount = 0,
    bool IsAccountBound = false,
    uint BaseHash32 = 0,
    ulong EntityHandle = 0);

/// <summary>
/// Portable snapshot of an entire client inventory grid (<c>InventoryId</c> + dimensions + contained items).
/// </summary>
public sealed record ClientInventorySnapshot(
    uint InventoryId,
    int Width,
    int Height,
    IReadOnlyList<ClientInventoryItemSnapshot> Items);

/// <summary>
/// Single mod entry (implicit, explicit, crafted, fractured, enchant, or scourge) inspected on an item.
/// </summary>
public sealed record ClientItemModEntry(
    string ModId,
    string DisplayName,
    IReadOnlyList<int> Values,
    int Tier = 0,
    bool IsPrefix = false,
    bool IsSuffix = false);

/// <summary>
/// Snapshot of a skill or support gem socketed into an item.
/// </summary>
public sealed record ClientSocketedGemInfo(
    string MetadataPath,
    string BaseName,
    int Level = 1,
    int Quality = 0,
    uint Experience = 0,
    bool IsVaal = false,
    bool IsSupport = false);

/// <summary>
/// Single item socket including its link group index, socket color code (<c>"R"</c>/<c>"G"</c>/<c>"B"</c>/<c>"W"</c>/<c>"A"</c>/<c>"D"</c>),
/// and optional socketed gem.
/// </summary>
public sealed record ClientItemSocketInfo(
    int Group,
    string Color,
    ClientSocketedGemInfo? Gem = null);

/// <summary>
/// Deep item inspection snapshot covering all mod categories, rolled values, sockets/links/gems,
/// quality, influences, flags, map tier, gem progression, and local defences/weapon damage.
/// </summary>
public sealed record ClientItemDetailsSnapshot(
    uint ItemId,
    uint InventoryId,
    int GridX,
    int GridY,
    int Width,
    int Height,
    string MetadataPath,
    string BaseName,
    string? DisplayName = null,
    ItemRarity Rarity = ItemRarity.Normal,
    bool IsIdentified = true,
    bool IsCorrupted = false,
    int ItemLevel = 0,
    int RequiredLevel = 0,
    uint ItemClassId = 0,
    uint StackSize = 1,
    uint MaxStackSize = 1,
    int Quality = 0,
    bool IsMirrored = false,
    bool IsSplit = false,
    bool IsSynthesised = false,
    bool IsFractured = false,
    bool IsFoil = false,
    bool IsAccountBound = false,
    IReadOnlyList<string>? Influences = null,
    IReadOnlyList<ClientItemModEntry>? ImplicitMods = null,
    IReadOnlyList<ClientItemModEntry>? ExplicitMods = null,
    IReadOnlyList<ClientItemModEntry>? CraftedMods = null,
    IReadOnlyList<ClientItemModEntry>? FracturedMods = null,
    IReadOnlyList<ClientItemModEntry>? EnchantMods = null,
    IReadOnlyList<ClientItemModEntry>? ScourgeMods = null,
    IReadOnlyList<ClientItemSocketInfo>? Sockets = null,
    int GemLevel = 0,
    uint GemExperience = 0,
    int MapTier = 0,
    int Armour = 0,
    int Evasion = 0,
    int EnergyShield = 0,
    int Ward = 0,
    int PhysicalDamageMin = 0,
    int PhysicalDamageMax = 0,
    float AttacksPerSecond = 0f,
    float CriticalStrikeChance = 0f);

/// <summary>
/// Snapshot of an active buff, debuff, or flask effect on a live world entity.
/// </summary>
public sealed record ClientBuffSnapshot(
    string BuffId,
    string DisplayName,
    int Stacks = 0,
    int Charges = 0,
    float Duration = 0f,
    float TimeLeft = 0f,
    uint SourceEntityId = 0,
    bool IsDebuff = false,
    bool IsFlask = false);

/// <summary>
/// Snapshot of a player entity's character identity, class/ascendancy, level/experience, death state, and loot allocation key.
/// </summary>
public sealed record ClientPlayerIdentitySnapshot(
    uint EntityId,
    string CharacterName,
    int ClassId,
    string ClassName,
    int AscendancyId = 0,
    string AscendancyName = "",
    int Level = 1,
    ulong Experience = 0,
    bool IsDead = false,
    uint AllocationKey = 0);

/// <summary>
/// Snapshot of a single active skill entry on an <c>Actor</c> component.
/// </summary>
public sealed record ClientActorSkillInfo(
    ushort SkillId,
    string InternalName,
    string DisplayName,
    bool IsOnCooldown = false,
    float CooldownRemaining = 0f,
    int UsesRemaining = 0,
    int MaxUses = 0,
    int VaalSouls = 0,
    int VaalSoulsRequired = 0,
    int ManaCost = 0,
    bool CanBeUsed = true);

/// <summary>
/// Snapshot of an entity's <c>Actor</c> component (current action/animation, active skills, and deployed objects).
/// </summary>
public sealed record ClientActorSkillsSnapshot(
    uint EntityId,
    int CurrentActionId,
    uint TargetEntityId,
    string CurrentAnimation,
    IReadOnlyList<ClientActorSkillInfo> Skills,
    IReadOnlyList<uint> DeployedObjectIds);

/// <summary>
/// Snapshot of an entity's minimap icon marker in tile coordinates.
/// </summary>
public sealed record ClientMinimapIconSnapshot(
    uint EntityId,
    string IconName,
    int GridX,
    int GridY,
    bool IsVisible = true,
    bool IsHide = false);

/// <summary>
/// Snapshot of the active area's terrain walkability grid and minimap icons.
/// Large walkability grids transparently traverse <c>NMCK</c> multi-frame chunking.
/// </summary>
public sealed record ClientTerrainGridSnapshot(
    string AreaId,
    uint TileHash,
    int Width,
    int Height,
    byte[] WalkabilityBytes,
    IReadOnlyList<ClientMinimapIconSnapshot> MinimapIcons);

/// <summary>
/// Snapshot of allocated passive skill tree or Atlas passive tree node IDs.
/// </summary>
public sealed record ClientPassiveTreeSnapshot(
    bool IsAtlasTree,
    IReadOnlyList<ushort> AllocatedNodeIds,
    int UnspentPoints = 0,
    int AscendancyPoints = 0);

/// <summary>
/// Opt-in lifecycle event payload emitted when the local player dies in an active area.
/// </summary>
public sealed record ClientPlayerDiedEvent(
    uint EntityId,
    string AreaId,
    WorldPosition3D Position,
    string? KillerName = null,
    uint KillerEntityId = 0);

/// <summary>
/// Opt-in lifecycle event payload emitted when the local player respawns.
/// </summary>
public sealed record ClientPlayerRespawnedEvent(
    uint EntityId,
    string AreaId,
    WorldPosition3D Position);

/// <summary>
/// Opt-in lifecycle event payload emitted when a world entity is removed from <c>EntityManager</c>.
/// </summary>
public sealed record ClientEntityRemovedEvent(
    uint EntityId,
    WorldEntityKind Kind = WorldEntityKind.None,
    string? MetadataPath = null);

/// <summary>
/// Tier 1 <c>ServerBridge 1.6.0</c> Game-State session surface providing remote queries for
/// inventories, stash tabs, deep item details, active buffs, player identity, actor skills,
/// terrain walkability grids, allocated passives/Atlas tree, hovered world entity, panel dismissal,
/// and opt-in ref-counted player/entity lifecycle events.
/// </summary>
public interface IClientGameStateSession
{
    /// <summary>Queries all items inside inventory <paramref name="inventoryId"/> on the client.</summary>
    Task<ClientInventorySnapshot> QueryInventoryItemsAsync(
        uint inventoryId,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new ClientInventorySnapshot(inventoryId, 0, 0, []));

    /// <summary>Queries all stash tabs visible to the client (personal, and optionally guild).</summary>
    Task<IReadOnlyList<StashTabInfo>> QueryStashTabsAsync(
        bool includeGuild = false,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<StashTabInfo>>([]);

    /// <summary>Switches the active stash tab on the client to zero-based <paramref name="tabIndex"/>.</summary>
    Task<bool> SelectStashTabAsync(
        int tabIndex,
        bool isGuild = false,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    /// <summary>Queries deep item details (mods, rolls, sockets/links/gems, quality, influences, defences) for an item.</summary>
    Task<ClientItemDetailsSnapshot?> QueryItemDetailsAsync(
        uint inventoryId,
        uint itemId,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<ClientItemDetailsSnapshot?>(null);

    /// <summary>Queries all active buffs, debuffs, and flask effects on <paramref name="entityId"/> (<c>0</c> = local player).</summary>
    Task<IReadOnlyList<ClientBuffSnapshot>> QueryEntityBuffsAsync(
        uint entityId = 0,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ClientBuffSnapshot>>([]);

    /// <summary>Queries player character identity, class/ascendancy, level/XP, and death state (<c>0</c> = local player).</summary>
    Task<ClientPlayerIdentitySnapshot?> QueryPlayerIdentityAsync(
        uint entityId = 0,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<ClientPlayerIdentitySnapshot?>(null);

    /// <summary>Queries an entity's <c>Actor</c> active skills, cooldowns, Vaal souls, and deployed objects (<c>0</c> = local player).</summary>
    Task<ClientActorSkillsSnapshot?> QueryActorSkillsAsync(
        uint entityId = 0,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<ClientActorSkillsSnapshot?>(null);

    /// <summary>Queries the active area's terrain walkability grid and minimap icons.</summary>
    Task<ClientTerrainGridSnapshot?> QueryTerrainGridAsync(
        bool includeMinimapIcons = true,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<ClientTerrainGridSnapshot?>(null);

    /// <summary>Queries currently allocated passive skill tree (or Atlas passive tree) node IDs.</summary>
    Task<ClientPassiveTreeSnapshot> QueryAllocatedPassivesAsync(
        bool atlasTree = false,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new ClientPassiveTreeSnapshot(atlasTree, []));

    /// <summary>Queries the world entity currently hovered under the player's cursor, or <c>null</c>.</summary>
    Task<ClientWorldEntitySnapshot?> QueryHoveredWorldEntityAsync(
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<ClientWorldEntitySnapshot?>(null);

    /// <summary>Closes all open stock in-game UI panels (<c>InGameUI::CloseAllPanels</c>).</summary>
    Task CloseAllPanelsAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>Opt-in event raised when the local player dies (ref-counted wire subscription).</summary>
    event Action<IClientSession, ClientPlayerDiedEvent>? PlayerDied { add { } remove { } }

    /// <summary>Opt-in event raised when the local player respawns (ref-counted wire subscription).</summary>
    event Action<IClientSession, ClientPlayerRespawnedEvent>? PlayerRespawned { add { } remove { } }

    /// <summary>Opt-in event raised when a world entity spawns in <c>EntityManager</c> (ref-counted wire subscription).</summary>
    event Action<IClientSession, ClientWorldEntitySnapshot>? EntitySpawned { add { } remove { } }

    /// <summary>Opt-in event raised when a world entity is removed from <c>EntityManager</c> (ref-counted wire subscription).</summary>
    event Action<IClientSession, ClientEntityRemovedEvent>? EntityRemoved { add { } remove { } }

    /// <summary>Subscribes synchronously to opt-in client <c>PlayerDied</c> lifecycle notifications (ref-counted).</summary>
    Task<IDisposable> OnPlayerDiedAsync(
        Action<IClientSession, ClientPlayerDiedEvent> handler,
        CancellationToken cancellationToken = default) => Task.FromResult<IDisposable>(ClientBridgeHost.NoOpDisposable.Instance);

    /// <summary>Subscribes asynchronously to opt-in client <c>PlayerDied</c> lifecycle notifications (ref-counted).</summary>
    Task<IDisposable> OnPlayerDiedAsync(
        Func<IClientSession, ClientPlayerDiedEvent, Task> handler,
        CancellationToken cancellationToken = default) => Task.FromResult<IDisposable>(ClientBridgeHost.NoOpDisposable.Instance);

    /// <summary>Subscribes asynchronously with cancellation support to opt-in client <c>PlayerDied</c> notifications (ref-counted).</summary>
    Task<IDisposable> OnPlayerDiedAsync(
        Func<IClientSession, ClientPlayerDiedEvent, CancellationToken, Task> handler,
        CancellationToken cancellationToken = default) => Task.FromResult<IDisposable>(ClientBridgeHost.NoOpDisposable.Instance);

    /// <summary>Subscribes synchronously to opt-in client <c>PlayerRespawned</c> lifecycle notifications (ref-counted).</summary>
    Task<IDisposable> OnPlayerRespawnedAsync(
        Action<IClientSession, ClientPlayerRespawnedEvent> handler,
        CancellationToken cancellationToken = default) => Task.FromResult<IDisposable>(ClientBridgeHost.NoOpDisposable.Instance);

    /// <summary>Subscribes asynchronously to opt-in client <c>PlayerRespawned</c> lifecycle notifications (ref-counted).</summary>
    Task<IDisposable> OnPlayerRespawnedAsync(
        Func<IClientSession, ClientPlayerRespawnedEvent, Task> handler,
        CancellationToken cancellationToken = default) => Task.FromResult<IDisposable>(ClientBridgeHost.NoOpDisposable.Instance);

    /// <summary>Subscribes asynchronously with cancellation support to opt-in client <c>PlayerRespawned</c> notifications (ref-counted).</summary>
    Task<IDisposable> OnPlayerRespawnedAsync(
        Func<IClientSession, ClientPlayerRespawnedEvent, CancellationToken, Task> handler,
        CancellationToken cancellationToken = default) => Task.FromResult<IDisposable>(ClientBridgeHost.NoOpDisposable.Instance);

    /// <summary>Subscribes synchronously to opt-in client <c>EntitySpawned</c> world lifecycle notifications (ref-counted).</summary>
    Task<IDisposable> OnEntitySpawnedAsync(
        Action<IClientSession, ClientWorldEntitySnapshot> handler,
        CancellationToken cancellationToken = default) => Task.FromResult<IDisposable>(ClientBridgeHost.NoOpDisposable.Instance);

    /// <summary>Subscribes asynchronously to opt-in client <c>EntitySpawned</c> world lifecycle notifications (ref-counted).</summary>
    Task<IDisposable> OnEntitySpawnedAsync(
        Func<IClientSession, ClientWorldEntitySnapshot, Task> handler,
        CancellationToken cancellationToken = default) => Task.FromResult<IDisposable>(ClientBridgeHost.NoOpDisposable.Instance);

    /// <summary>Subscribes asynchronously with cancellation support to opt-in client <c>EntitySpawned</c> notifications (ref-counted).</summary>
    Task<IDisposable> OnEntitySpawnedAsync(
        Func<IClientSession, ClientWorldEntitySnapshot, CancellationToken, Task> handler,
        CancellationToken cancellationToken = default) => Task.FromResult<IDisposable>(ClientBridgeHost.NoOpDisposable.Instance);

    /// <summary>Subscribes synchronously to opt-in client <c>EntityRemoved</c> world lifecycle notifications (ref-counted).</summary>
    Task<IDisposable> OnEntityRemovedAsync(
        Action<IClientSession, ClientEntityRemovedEvent> handler,
        CancellationToken cancellationToken = default) => Task.FromResult<IDisposable>(ClientBridgeHost.NoOpDisposable.Instance);

    /// <summary>Subscribes asynchronously to opt-in client <c>EntityRemoved</c> world lifecycle notifications (ref-counted).</summary>
    Task<IDisposable> OnEntityRemovedAsync(
        Func<IClientSession, ClientEntityRemovedEvent, Task> handler,
        CancellationToken cancellationToken = default) => Task.FromResult<IDisposable>(ClientBridgeHost.NoOpDisposable.Instance);

    /// <summary>Subscribes asynchronously with cancellation support to opt-in client <c>EntityRemoved</c> notifications (ref-counted).</summary>
    Task<IDisposable> OnEntityRemovedAsync(
        Func<IClientSession, ClientEntityRemovedEvent, CancellationToken, Task> handler,
        CancellationToken cancellationToken = default) => Task.FromResult<IDisposable>(ClientBridgeHost.NoOpDisposable.Instance);
}

// -----------------------------------------------------------------------------
// Internal Wire DTOs
// -----------------------------------------------------------------------------

internal sealed record Tier1QueryInventoryItemsPayload(string RequestId, uint InventoryId);

internal sealed record Tier1InventoryItemsResponsePayload(string RequestId, ClientInventorySnapshot Snapshot);

internal sealed record Tier1QueryStashTabsPayload(string RequestId, bool IncludeGuild = false);

internal sealed record Tier1StashTabsResponsePayload(string RequestId, IReadOnlyList<StashTabInfo> Tabs);

internal sealed record Tier1SelectStashTabPayload(string RequestId, int TabIndex, bool IsGuild = false);

internal sealed record Tier1SelectStashTabResponsePayload(string RequestId, bool Succeeded);

internal sealed record Tier1QueryItemDetailsPayload(string RequestId, uint InventoryId, uint ItemId);

internal sealed record Tier1ItemDetailsResponsePayload(string RequestId, ClientItemDetailsSnapshot? Item);

internal sealed record Tier1QueryEntityBuffsPayload(string RequestId, uint EntityId = 0);

internal sealed record Tier1EntityBuffsResponsePayload(string RequestId, uint EntityId, IReadOnlyList<ClientBuffSnapshot> Buffs);

internal sealed record Tier1QueryPlayerIdentityPayload(string RequestId, uint EntityId = 0);

internal sealed record Tier1PlayerIdentityResponsePayload(string RequestId, ClientPlayerIdentitySnapshot? Player);

internal sealed record Tier1QueryActorSkillsPayload(string RequestId, uint EntityId = 0);

internal sealed record Tier1ActorSkillsResponsePayload(string RequestId, ClientActorSkillsSnapshot? Actor);

internal sealed record Tier1QueryTerrainGridPayload(string RequestId, bool IncludeMinimapIcons = true);

internal sealed record Tier1TerrainGridResponsePayload(string RequestId, ClientTerrainGridSnapshot? Terrain);

internal sealed record Tier1QueryAllocatedPassivesPayload(string RequestId, bool AtlasTree = false);

internal sealed record Tier1AllocatedPassivesResponsePayload(string RequestId, ClientPassiveTreeSnapshot Tree);

internal sealed record Tier1QueryHoveredWorldEntityPayload(string RequestId);

internal sealed record Tier1HoveredWorldEntityResponsePayload(string RequestId, ClientWorldEntitySnapshot? Entity);

internal sealed record Tier1CloseAllPanelsPayload();

// -----------------------------------------------------------------------------
// Session Implementation
// -----------------------------------------------------------------------------

internal sealed class ClientGameStateSession(ClientSession session, ClientBridgeHost host) : IClientGameStateSession
{
    private static readonly TimeSpan DefaultQueryTimeout = TimeSpan.FromSeconds(5);

    private readonly string _sessionNonce = Guid.NewGuid().ToString("N")[..8];
    private readonly List<Func<IClientSession, ClientPlayerDiedEvent, CancellationToken, Task>> _playerDiedHandlers = [];
    private readonly List<Func<IClientSession, ClientPlayerRespawnedEvent, CancellationToken, Task>> _playerRespawnedHandlers = [];
    private readonly List<Func<IClientSession, ClientWorldEntitySnapshot, CancellationToken, Task>> _entitySpawnedHandlers = [];
    private readonly List<Func<IClientSession, ClientEntityRemovedEvent, CancellationToken, Task>> _entityRemovedHandlers = [];
    private readonly Dictionary<Action<IClientSession, ClientPlayerDiedEvent>, Func<IClientSession, ClientPlayerDiedEvent, CancellationToken, Task>> _playerDiedEventMap = [];
    private readonly Dictionary<Action<IClientSession, ClientPlayerRespawnedEvent>, Func<IClientSession, ClientPlayerRespawnedEvent, CancellationToken, Task>> _playerRespawnedEventMap = [];
    private readonly Dictionary<Action<IClientSession, ClientWorldEntitySnapshot>, Func<IClientSession, ClientWorldEntitySnapshot, CancellationToken, Task>> _entitySpawnedEventMap = [];
    private readonly Dictionary<Action<IClientSession, ClientEntityRemovedEvent>, Func<IClientSession, ClientEntityRemovedEvent, CancellationToken, Task>> _entityRemovedEventMap = [];

    public event Action<IClientSession, ClientPlayerDiedEvent>? PlayerDied
    {
        add { if (value is not null) { AddSyncLifecycleEvent(_playerDiedHandlers, _playerDiedEventMap, value, isPlayer: true); } }
        remove { if (value is not null) { RemoveSyncLifecycleEvent(_playerDiedHandlers, _playerDiedEventMap, value, isPlayer: true); } }
    }

    public event Action<IClientSession, ClientPlayerRespawnedEvent>? PlayerRespawned
    {
        add { if (value is not null) { AddSyncLifecycleEvent(_playerRespawnedHandlers, _playerRespawnedEventMap, value, isPlayer: true); } }
        remove { if (value is not null) { RemoveSyncLifecycleEvent(_playerRespawnedHandlers, _playerRespawnedEventMap, value, isPlayer: true); } }
    }

    public event Action<IClientSession, ClientWorldEntitySnapshot>? EntitySpawned
    {
        add { if (value is not null) { AddSyncLifecycleEvent(_entitySpawnedHandlers, _entitySpawnedEventMap, value, isPlayer: false); } }
        remove { if (value is not null) { RemoveSyncLifecycleEvent(_entitySpawnedHandlers, _entitySpawnedEventMap, value, isPlayer: false); } }
    }

    public event Action<IClientSession, ClientEntityRemovedEvent>? EntityRemoved
    {
        add { if (value is not null) { AddSyncLifecycleEvent(_entityRemovedHandlers, _entityRemovedEventMap, value, isPlayer: false); } }
        remove { if (value is not null) { RemoveSyncLifecycleEvent(_entityRemovedHandlers, _entityRemovedEventMap, value, isPlayer: false); } }
    }

    private readonly ConcurrentDictionary<string, TaskCompletionSource<ClientInventorySnapshot>> _pendingInventory = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<IReadOnlyList<StashTabInfo>>> _pendingStashTabs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _pendingSelectStashTab = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<ClientItemDetailsSnapshot?>> _pendingItemDetails = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<IReadOnlyList<ClientBuffSnapshot>>> _pendingBuffs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<ClientPlayerIdentitySnapshot?>> _pendingPlayerIdentity = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<ClientActorSkillsSnapshot?>> _pendingActorSkills = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<ClientTerrainGridSnapshot?>> _pendingTerrainGrid = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<ClientPassiveTreeSnapshot>> _pendingPassives = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<ClientWorldEntitySnapshot?>> _pendingHoveredEntity = new(StringComparer.Ordinal);

    private readonly Lock _gate = new();
    private long _nextRequestSeq;
    private int _closed;

    public Task<ClientInventorySnapshot> QueryInventoryItemsAsync(
        uint inventoryId,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        ExecuteQueryAsync(
            _pendingInventory,
            "inv",
            Tier1MessageTypes.QueryInventoryItems,
            id => new Tier1QueryInventoryItemsPayload(id, inventoryId),
            nameof(QueryInventoryItemsAsync),
            timeout,
            cancellationToken);

    public Task<IReadOnlyList<StashTabInfo>> QueryStashTabsAsync(
        bool includeGuild = false,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        ExecuteQueryAsync(
            _pendingStashTabs,
            "stb",
            Tier1MessageTypes.QueryStashTabs,
            id => new Tier1QueryStashTabsPayload(id, includeGuild),
            nameof(QueryStashTabsAsync),
            timeout,
            cancellationToken);

    public Task<bool> SelectStashTabAsync(
        int tabIndex,
        bool isGuild = false,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        if (tabIndex < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(tabIndex), "tabIndex must be non-negative.");
        }

        return ExecuteQueryAsync(
            _pendingSelectStashTab,
            "sts",
            Tier1MessageTypes.SelectStashTab,
            id => new Tier1SelectStashTabPayload(id, tabIndex, isGuild),
            nameof(SelectStashTabAsync),
            timeout,
            cancellationToken);
    }

    public Task<ClientItemDetailsSnapshot?> QueryItemDetailsAsync(
        uint inventoryId,
        uint itemId,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        ExecuteQueryAsync(
            _pendingItemDetails,
            "itm",
            Tier1MessageTypes.QueryItemDetails,
            id => new Tier1QueryItemDetailsPayload(id, inventoryId, itemId),
            nameof(QueryItemDetailsAsync),
            timeout,
            cancellationToken);

    public Task<IReadOnlyList<ClientBuffSnapshot>> QueryEntityBuffsAsync(
        uint entityId = 0,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        ExecuteQueryAsync(
            _pendingBuffs,
            "buf",
            Tier1MessageTypes.QueryEntityBuffs,
            id => new Tier1QueryEntityBuffsPayload(id, entityId),
            nameof(QueryEntityBuffsAsync),
            timeout,
            cancellationToken);

    public Task<ClientPlayerIdentitySnapshot?> QueryPlayerIdentityAsync(
        uint entityId = 0,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        ExecuteQueryAsync(
            _pendingPlayerIdentity,
            "pid",
            Tier1MessageTypes.QueryPlayerIdentity,
            id => new Tier1QueryPlayerIdentityPayload(id, entityId),
            nameof(QueryPlayerIdentityAsync),
            timeout,
            cancellationToken);

    public Task<ClientActorSkillsSnapshot?> QueryActorSkillsAsync(
        uint entityId = 0,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        ExecuteQueryAsync(
            _pendingActorSkills,
            "act",
            Tier1MessageTypes.QueryActorSkills,
            id => new Tier1QueryActorSkillsPayload(id, entityId),
            nameof(QueryActorSkillsAsync),
            timeout,
            cancellationToken);

    public Task<ClientTerrainGridSnapshot?> QueryTerrainGridAsync(
        bool includeMinimapIcons = true,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        ExecuteQueryAsync(
            _pendingTerrainGrid,
            "trn",
            Tier1MessageTypes.QueryTerrainGrid,
            id => new Tier1QueryTerrainGridPayload(id, includeMinimapIcons),
            nameof(QueryTerrainGridAsync),
            timeout,
            cancellationToken);

    public Task<ClientPassiveTreeSnapshot> QueryAllocatedPassivesAsync(
        bool atlasTree = false,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        ExecuteQueryAsync(
            _pendingPassives,
            "pas",
            Tier1MessageTypes.QueryAllocatedPassives,
            id => new Tier1QueryAllocatedPassivesPayload(id, atlasTree),
            nameof(QueryAllocatedPassivesAsync),
            timeout,
            cancellationToken);

    public Task<ClientWorldEntitySnapshot?> QueryHoveredWorldEntityAsync(
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        ExecuteQueryAsync(
            _pendingHoveredEntity,
            "hwe",
            Tier1MessageTypes.QueryHoveredWorldEntity,
            id => new Tier1QueryHoveredWorldEntityPayload(id),
            nameof(QueryHoveredWorldEntityAsync),
            timeout,
            cancellationToken);

    public Task CloseAllPanelsAsync(CancellationToken cancellationToken = default) =>
        session.QueueOrSendSystemMessageAsync(
            Tier1MessageTypes.CloseAllPanels,
            new Tier1CloseAllPanelsPayload(),
            cancellationToken);

    // ---- Opt-in ref-counted lifecycle subscriptions ----

    public Task<IDisposable> OnPlayerDiedAsync(Action<IClientSession, ClientPlayerDiedEvent> handler, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return OnPlayerDiedAsync((s, evt, _) => { handler(s, evt); return Task.CompletedTask; }, cancellationToken);
    }

    public Task<IDisposable> OnPlayerDiedAsync(Func<IClientSession, ClientPlayerDiedEvent, Task> handler, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return OnPlayerDiedAsync((s, evt, _) => handler(s, evt), cancellationToken);
    }

    public Task<IDisposable> OnPlayerDiedAsync(
        Func<IClientSession, ClientPlayerDiedEvent, CancellationToken, Task> handler,
        CancellationToken cancellationToken = default) =>
        SubscribePlayerLifecycleAsync(_playerDiedHandlers, handler, cancellationToken);

    public Task<IDisposable> OnPlayerRespawnedAsync(Action<IClientSession, ClientPlayerRespawnedEvent> handler, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return OnPlayerRespawnedAsync((s, evt, _) => { handler(s, evt); return Task.CompletedTask; }, cancellationToken);
    }

    public Task<IDisposable> OnPlayerRespawnedAsync(Func<IClientSession, ClientPlayerRespawnedEvent, Task> handler, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return OnPlayerRespawnedAsync((s, evt, _) => handler(s, evt), cancellationToken);
    }

    public Task<IDisposable> OnPlayerRespawnedAsync(
        Func<IClientSession, ClientPlayerRespawnedEvent, CancellationToken, Task> handler,
        CancellationToken cancellationToken = default) =>
        SubscribePlayerLifecycleAsync(_playerRespawnedHandlers, handler, cancellationToken);

    public Task<IDisposable> OnEntitySpawnedAsync(Action<IClientSession, ClientWorldEntitySnapshot> handler, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return OnEntitySpawnedAsync((s, evt, _) => { handler(s, evt); return Task.CompletedTask; }, cancellationToken);
    }

    public Task<IDisposable> OnEntitySpawnedAsync(Func<IClientSession, ClientWorldEntitySnapshot, Task> handler, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return OnEntitySpawnedAsync((s, evt, _) => handler(s, evt), cancellationToken);
    }

    public Task<IDisposable> OnEntitySpawnedAsync(
        Func<IClientSession, ClientWorldEntitySnapshot, CancellationToken, Task> handler,
        CancellationToken cancellationToken = default) =>
        SubscribeEntityLifecycleAsync(_entitySpawnedHandlers, handler, cancellationToken);

    public Task<IDisposable> OnEntityRemovedAsync(Action<IClientSession, ClientEntityRemovedEvent> handler, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return OnEntityRemovedAsync((s, evt, _) => { handler(s, evt); return Task.CompletedTask; }, cancellationToken);
    }

    public Task<IDisposable> OnEntityRemovedAsync(Func<IClientSession, ClientEntityRemovedEvent, Task> handler, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return OnEntityRemovedAsync((s, evt, _) => handler(s, evt), cancellationToken);
    }

    public Task<IDisposable> OnEntityRemovedAsync(
        Func<IClientSession, ClientEntityRemovedEvent, CancellationToken, Task> handler,
        CancellationToken cancellationToken = default) =>
        SubscribeEntityLifecycleAsync(_entityRemovedHandlers, handler, cancellationToken);

    // ---- Incoming Response & Event Dispatch ----

    internal void HandleInventoryItemsResponse(Tier1InventoryItemsResponsePayload payload)
    {
        if (!string.IsNullOrWhiteSpace(payload.RequestId) && _pendingInventory.TryRemove(payload.RequestId, out var tcs))
        {
            tcs.TrySetResult(payload.Snapshot ?? new ClientInventorySnapshot(0, 0, 0, []));
        }
    }

    internal void HandleStashTabsResponse(Tier1StashTabsResponsePayload payload)
    {
        if (!string.IsNullOrWhiteSpace(payload.RequestId) && _pendingStashTabs.TryRemove(payload.RequestId, out var tcs))
        {
            tcs.TrySetResult(payload.Tabs ?? []);
        }
    }

    internal void HandleSelectStashTabResponse(Tier1SelectStashTabResponsePayload payload)
    {
        if (!string.IsNullOrWhiteSpace(payload.RequestId) && _pendingSelectStashTab.TryRemove(payload.RequestId, out var tcs))
        {
            tcs.TrySetResult(payload.Succeeded);
        }
    }

    internal void HandleItemDetailsResponse(Tier1ItemDetailsResponsePayload payload)
    {
        if (!string.IsNullOrWhiteSpace(payload.RequestId) && _pendingItemDetails.TryRemove(payload.RequestId, out var tcs))
        {
            tcs.TrySetResult(payload.Item);
        }
    }

    internal void HandleEntityBuffsResponse(Tier1EntityBuffsResponsePayload payload)
    {
        if (!string.IsNullOrWhiteSpace(payload.RequestId) && _pendingBuffs.TryRemove(payload.RequestId, out var tcs))
        {
            tcs.TrySetResult(payload.Buffs ?? []);
        }
    }

    internal void HandlePlayerIdentityResponse(Tier1PlayerIdentityResponsePayload payload)
    {
        if (!string.IsNullOrWhiteSpace(payload.RequestId) && _pendingPlayerIdentity.TryRemove(payload.RequestId, out var tcs))
        {
            tcs.TrySetResult(payload.Player);
        }
    }

    internal void HandleActorSkillsResponse(Tier1ActorSkillsResponsePayload payload)
    {
        if (!string.IsNullOrWhiteSpace(payload.RequestId) && _pendingActorSkills.TryRemove(payload.RequestId, out var tcs))
        {
            tcs.TrySetResult(payload.Actor);
        }
    }

    internal void HandleTerrainGridResponse(Tier1TerrainGridResponsePayload payload)
    {
        if (!string.IsNullOrWhiteSpace(payload.RequestId) && _pendingTerrainGrid.TryRemove(payload.RequestId, out var tcs))
        {
            tcs.TrySetResult(payload.Terrain);
        }
    }

    internal void HandleAllocatedPassivesResponse(Tier1AllocatedPassivesResponsePayload payload)
    {
        if (!string.IsNullOrWhiteSpace(payload.RequestId) && _pendingPassives.TryRemove(payload.RequestId, out var tcs))
        {
            tcs.TrySetResult(payload.Tree ?? new ClientPassiveTreeSnapshot(false, []));
        }
    }

    internal void HandleHoveredWorldEntityResponse(Tier1HoveredWorldEntityResponsePayload payload)
    {
        if (!string.IsNullOrWhiteSpace(payload.RequestId) && _pendingHoveredEntity.TryRemove(payload.RequestId, out var tcs))
        {
            tcs.TrySetResult(payload.Entity);
        }
    }

    internal Task DispatchPlayerDiedAsync(ClientPlayerDiedEvent evt, CancellationToken cancellationToken) =>
        DispatchEventListAsync(_playerDiedHandlers, evt, "Tier1.PlayerDied", cancellationToken);

    internal Task DispatchPlayerRespawnedAsync(ClientPlayerRespawnedEvent evt, CancellationToken cancellationToken) =>
        DispatchEventListAsync(_playerRespawnedHandlers, evt, "Tier1.PlayerRespawned", cancellationToken);

    internal Task DispatchEntitySpawnedAsync(ClientWorldEntitySnapshot evt, CancellationToken cancellationToken) =>
        DispatchEventListAsync(_entitySpawnedHandlers, evt, "Tier1.EntitySpawned", cancellationToken);

    internal Task DispatchEntityRemovedAsync(ClientEntityRemovedEvent evt, CancellationToken cancellationToken) =>
        DispatchEventListAsync(_entityRemovedHandlers, evt, "Tier1.EntityRemoved", cancellationToken);

    internal void CloseSession()
    {
        Interlocked.Exchange(ref _closed, 1);
        lock (_gate)
        {
            _playerDiedHandlers.Clear();
            _playerRespawnedHandlers.Clear();
            _entitySpawnedHandlers.Clear();
            _entityRemovedHandlers.Clear();
            _playerDiedEventMap.Clear();
            _playerRespawnedEventMap.Clear();
            _entitySpawnedEventMap.Clear();
            _entityRemovedEventMap.Clear();
        }

        FailAllPending(_pendingInventory);
        FailAllPending(_pendingStashTabs);
        FailAllPending(_pendingSelectStashTab);
        FailAllPending(_pendingItemDetails);
        FailAllPending(_pendingBuffs);
        FailAllPending(_pendingPlayerIdentity);
        FailAllPending(_pendingActorSkills);
        FailAllPending(_pendingTerrainGrid);
        FailAllPending(_pendingPassives);
        FailAllPending(_pendingHoveredEntity);
    }

    private void AddSyncLifecycleEvent<TEvent>(
        List<Func<IClientSession, TEvent, CancellationToken, Task>> targetList,
        Dictionary<Action<IClientSession, TEvent>, Func<IClientSession, TEvent, CancellationToken, Task>> map,
        Action<IClientSession, TEvent> handler,
        bool isPlayer)
    {
        bool shouldEnable;
        lock (_gate)
        {
            if (Volatile.Read(ref _closed) != 0 || session.IsClosed || map.ContainsKey(handler))
            {
                return;
            }

            int totalBefore = isPlayer
                ? _playerDiedHandlers.Count + _playerRespawnedHandlers.Count
                : _entitySpawnedHandlers.Count + _entityRemovedHandlers.Count;
            shouldEnable = totalBefore == 0;
            Func<IClientSession, TEvent, CancellationToken, Task> wrapped = (s, evt, _) =>
            {
                handler(s, evt);
                return Task.CompletedTask;
            };
            map[handler] = wrapped;
            targetList.Add(wrapped);
        }

        if (shouldEnable)
        {
            SendSubscriptionToggleNonBlocking(
                isPlayer ? Tier1MessageTypes.SetPlayerLifecycleSubscription : Tier1MessageTypes.SetEntityLifecycleSubscription,
                enabled: true);
        }
    }

    private void RemoveSyncLifecycleEvent<TEvent>(
        List<Func<IClientSession, TEvent, CancellationToken, Task>> targetList,
        Dictionary<Action<IClientSession, TEvent>, Func<IClientSession, TEvent, CancellationToken, Task>> map,
        Action<IClientSession, TEvent> handler,
        bool isPlayer)
    {
        bool shouldDisable = false;
        lock (_gate)
        {
            if (map.Remove(handler, out var wrapped) && targetList.Remove(wrapped))
            {
                int totalAfter = isPlayer
                    ? _playerDiedHandlers.Count + _playerRespawnedHandlers.Count
                    : _entitySpawnedHandlers.Count + _entityRemovedHandlers.Count;
                shouldDisable = Volatile.Read(ref _closed) == 0 && !session.IsClosed && totalAfter == 0;
            }
        }

        if (shouldDisable)
        {
            SendSubscriptionToggleNonBlocking(
                isPlayer ? Tier1MessageTypes.SetPlayerLifecycleSubscription : Tier1MessageTypes.SetEntityLifecycleSubscription,
                enabled: false);
        }
    }

    private async Task<IDisposable> SubscribePlayerLifecycleAsync<TEvent>(
        List<Func<IClientSession, TEvent, CancellationToken, Task>> targetList,
        Func<IClientSession, TEvent, CancellationToken, Task> handler,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(handler);
        bool shouldEnable;
        lock (_gate)
        {
            if (Volatile.Read(ref _closed) != 0 || session.IsClosed)
            {
                return ClientBridgeHost.NoOpDisposable.Instance;
            }

            int totalBefore = _playerDiedHandlers.Count + _playerRespawnedHandlers.Count;
            shouldEnable = totalBefore == 0;
            targetList.Add(handler);
        }

        if (shouldEnable)
        {
            try
            {
                await session.QueueOrSendSystemMessageAsync(
                    Tier1MessageTypes.SetPlayerLifecycleSubscription,
                    new Tier1SetSubscriptionPayload(Enabled: true),
                    cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                lock (_gate)
                {
                    targetList.Remove(handler);
                }

                throw;
            }
        }

        return new ClientBridgeHost.Subscription(() =>
        {
            bool shouldDisable = false;
            lock (_gate)
            {
                if (targetList.Remove(handler))
                {
                    int totalAfter = _playerDiedHandlers.Count + _playerRespawnedHandlers.Count;
                    shouldDisable = Volatile.Read(ref _closed) == 0 && !session.IsClosed && totalAfter == 0;
                }
            }

            if (shouldDisable)
            {
                SendSubscriptionToggleNonBlocking(Tier1MessageTypes.SetPlayerLifecycleSubscription, enabled: false);
            }
        });
    }

    private async Task<IDisposable> SubscribeEntityLifecycleAsync<TEvent>(
        List<Func<IClientSession, TEvent, CancellationToken, Task>> targetList,
        Func<IClientSession, TEvent, CancellationToken, Task> handler,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(handler);
        bool shouldEnable;
        lock (_gate)
        {
            if (Volatile.Read(ref _closed) != 0 || session.IsClosed)
            {
                return ClientBridgeHost.NoOpDisposable.Instance;
            }

            int totalBefore = _entitySpawnedHandlers.Count + _entityRemovedHandlers.Count;
            shouldEnable = totalBefore == 0;
            targetList.Add(handler);
        }

        if (shouldEnable)
        {
            try
            {
                await session.QueueOrSendSystemMessageAsync(
                    Tier1MessageTypes.SetEntityLifecycleSubscription,
                    new Tier1SetSubscriptionPayload(Enabled: true),
                    cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                lock (_gate)
                {
                    targetList.Remove(handler);
                }

                throw;
            }
        }

        return new ClientBridgeHost.Subscription(() =>
        {
            bool shouldDisable = false;
            lock (_gate)
            {
                if (targetList.Remove(handler))
                {
                    int totalAfter = _entitySpawnedHandlers.Count + _entityRemovedHandlers.Count;
                    shouldDisable = Volatile.Read(ref _closed) == 0 && !session.IsClosed && totalAfter == 0;
                }
            }

            if (shouldDisable)
            {
                SendSubscriptionToggleNonBlocking(Tier1MessageTypes.SetEntityLifecycleSubscription, enabled: false);
            }
        });
    }

    private async Task DispatchEventListAsync<TEvent>(
        List<Func<IClientSession, TEvent, CancellationToken, Task>> list,
        TEvent evt,
        string sourceName,
        CancellationToken cancellationToken)
    {
        Func<IClientSession, TEvent, CancellationToken, Task>[] snapshot;
        lock (_gate)
        {
            snapshot = [.. list];
        }

        foreach (var handler in snapshot)
        {
            try
            {
                await handler(session, evt, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                host.ReportHandlerError(sourceName, ex);
            }
        }
    }

    private void SendSubscriptionToggleNonBlocking(string messageType, bool enabled)
    {
        Task sendTask = session.QueueOrSendSystemMessageAsync(messageType, new Tier1SetSubscriptionPayload(enabled), CancellationToken.None);
        if (sendTask.IsFaulted && sendTask.Exception is not null)
        {
            host.ReportHandlerError($"Tier1.{messageType}({enabled})", sendTask.Exception.GetBaseException());
        }
        else if (!sendTask.IsCompleted)
        {
            _ = sendTask.ContinueWith(
                t => host.ReportHandlerError($"Tier1.{messageType}({enabled})", t.Exception?.GetBaseException() ?? new InvalidOperationException("Subscription toggle failed.")),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private async Task<TResult> ExecuteQueryAsync<TRequest, TResult>(
        ConcurrentDictionary<string, TaskCompletionSource<TResult>> pending,
        string prefix,
        string messageType,
        Func<string, TRequest> payloadFactory,
        string operationName,
        TimeSpan? timeout,
        CancellationToken cancellationToken)
    {
        if (session.IsClosed || Volatile.Read(ref _closed) != 0)
        {
            throw new InvalidOperationException($"Cannot execute {operationName} on closed client session '{session.ConnectionId}'.");
        }

        TimeSpan effectiveTimeout = timeout ?? DefaultQueryTimeout;
        if (effectiveTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "Query timeout must be positive.");
        }

        string requestId = $"{prefix}-{_sessionNonce}-{Interlocked.Increment(ref _nextRequestSeq)}";
        var tcs = new TaskCompletionSource<TResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[requestId] = tcs;
        if (session.IsClosed || Volatile.Read(ref _closed) != 0)
        {
            pending.TryRemove(requestId, out _);
            throw new InvalidOperationException($"Cannot execute {operationName} on closed client session '{session.ConnectionId}'.");
        }

        try
        {
            await session.SendDirectAsync(
                MessageCodec.SystemChannel,
                payloadFactory(requestId),
                messageType,
                cancellationToken).ConfigureAwait(false);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(effectiveTimeout);
            try
            {
                return await tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"Timed out after {effectiveTimeout.TotalMilliseconds:F0} ms waiting for client response to {operationName}.");
            }
        }
        finally
        {
            pending.TryRemove(requestId, out _);
        }
    }

    private void FailAllPending<T>(ConcurrentDictionary<string, TaskCompletionSource<T>> pending)
    {
        foreach (KeyValuePair<string, TaskCompletionSource<T>> kv in pending)
        {
            if (pending.TryRemove(kv.Key, out var tcs))
            {
                tcs.TrySetException(new InvalidOperationException($"Client session '{session.ConnectionId}' closed before query response arrived."));
            }
        }
    }
}
