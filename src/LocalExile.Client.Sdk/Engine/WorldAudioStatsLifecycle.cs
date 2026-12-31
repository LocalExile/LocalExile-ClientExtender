namespace LocalExile.Client.Sdk.Engine;

/// <summary>
/// Strongly typed handle identifying an active audio channel returned by <see cref="IAudioService"/>.
/// Implicitly converts to and from <see cref="int"/> for seamless interoperability with existing <c>int</c> channel APIs.
/// </summary>
/// <param name="Value">Underlying native/host channel handle (&gt; 0 when valid).</param>
public readonly record struct AudioChannelHandle(int Value)
{
    /// <summary>Invalid / empty audio channel handle.</summary>
    public static AudioChannelHandle Invalid => default;

    /// <summary>Gets whether this handle refers to a valid allocated audio channel (<c>Value &gt; 0</c>).</summary>
    public bool IsValid => Value > 0;

    /// <summary>Returns the raw integer channel handle value.</summary>
    public int ToInt32() => Value;

    /// <summary>Creates an <see cref="AudioChannelHandle"/> from a raw integer channel handle value.</summary>
    public static AudioChannelHandle FromInt32(int value) => new(value);

    /// <summary>Implicitly converts an <see cref="AudioChannelHandle"/> to its underlying <see cref="int"/> handle.</summary>
    public static implicit operator int(AudioChannelHandle handle) => handle.Value;

    /// <summary>Implicitly converts an <see cref="int"/> channel handle to an <see cref="AudioChannelHandle"/>.</summary>
    public static implicit operator AudioChannelHandle(int value) => new(value);
}

/// <summary>
/// Plays FMOD Studio events and loose/overlaid <c>.ogg</c> audio files through the client's audio manager,
/// including 3D world-positioned audio with live camera-distance attenuation.
/// </summary>
/// <remarks>
/// When a mod unloads, the host tries to stop every channel the mod owns. If a stop fails,
/// playback may continue. The host retries on later frames with the same audio backend until
/// the stop succeeds or another sound reuses the handle.
/// </remarks>
public interface IAudioService
{
    /// <summary>
    /// Gets the number of channels the host tracks as active across all mods. Channels being stopped
    /// or awaiting an unload retry are excluded, so playback can continue even when the count is zero.
    /// </summary>
    int ActiveChannelCount { get; }

    /// <summary>Plays a named FMOD Studio event (for example <c>event:/Harvest/PlotReady</c>).</summary>
    /// <param name="fmodEventPath">FMOD event path.</param>
    /// <param name="volume">Linear volume multiplier (0.0 to 1.0).</param>
    /// <returns>An opaque channel handle.</returns>
    int PlayEvent(string fmodEventPath, float volume = 1.0f);

    /// <summary>Plays an <c>.ogg</c> audio file resolved through the client's file layer.</summary>
    /// <param name="virtualOggPath">Virtual path to the <c>.ogg</c> file.</param>
    /// <param name="volume">Linear volume multiplier (0.0 to 1.0).</param>
    /// <returns>An opaque channel handle.</returns>
    int PlaySoundFile(string virtualOggPath, float volume = 1.0f);

    /// <summary>
    /// Plays an <c>.ogg</c> audio file resolved through the client's file overlay or disk with optional infinite looping.
    /// </summary>
    /// <param name="virtualOggPath">Virtual path to the <c>.ogg</c> file (e.g. <c>Audio/Mods/Maxwell/stock_market.ogg</c>).</param>
    /// <param name="volume">Linear volume multiplier (0.0 to 1.0).</param>
    /// <param name="loop"><c>true</c> to loop continuously until stopped via <see cref="StopChannel"/>.</param>
    /// <returns>An opaque channel handle.</returns>
    int PlaySoundFile(string virtualOggPath, float volume, bool loop) => PlaySoundFile(virtualOggPath, volume);

    /// <summary>
    /// Plays an FMOD event or <c>.ogg</c> sound anchored at a 3D world coordinate using live camera-distance attenuation.
    /// The host updates attenuation each frame on the game thread.
    /// Native <c>.ogg</c> 3D audio uses FMOD Core 2.03 default left-handed mode (<c>FMOD_INIT_NORMAL = 0x0</c>)
    /// with true PoE <c>world_up = (0, 0, -1)</c>, matching all three camera axes (right, up, forward) in PoE's Z-down world.
    /// </summary>
    /// <param name="pathOrEvent">Virtual <c>.ogg</c> file path or FMOD Studio event path.</param>
    /// <param name="x">World X coordinate.</param>
    /// <param name="y">World Y coordinate.</param>
    /// <param name="z">World Z coordinate.</param>
    /// <param name="volume">Base linear volume multiplier (0.0 to 1.0) before distance attenuation.</param>
    /// <param name="maxDistance">Maximum audible distance in world units (attenuates linearly to 0 at or beyond this distance).</param>
    /// <param name="loop"><c>true</c> to loop continuously until stopped.</param>
    /// <returns>A strongly typed <see cref="AudioChannelHandle"/> for the started channel.</returns>
    AudioChannelHandle PlaySoundAtPosition(
        string pathOrEvent,
        float x,
        float y,
        float z,
        float volume = 1.0f,
        float maxDistance = 1200f,
        bool loop = false)
    {
        int ch = pathOrEvent.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase)
            ? PlaySoundFile(pathOrEvent, volume, loop)
            : PlayEvent(pathOrEvent, volume);
        return new AudioChannelHandle(ch);
    }

    /// <summary>
    /// Sets or updates the 3D position and attenuation radius of an active channel owned by this mod.
    /// The host immediately recalculates gain based on listener distance. It ignores changes to other channels.
    /// </summary>
    /// <param name="channel">Active channel handle.</param>
    /// <param name="x">New world X coordinate.</param>
    /// <param name="y">New world Y coordinate.</param>
    /// <param name="z">New world Z coordinate.</param>
    /// <param name="maxDistance">Maximum audible distance in world units.</param>
    void SetChannelPosition(AudioChannelHandle channel, float x, float y, float z, float maxDistance = 1200f) { }

    /// <summary>
    /// Updates the linear volume (0.0 to 1.0) of an active channel owned by this mod.
    /// The host ignores changes to other channels.
    /// </summary>
    void SetChannelVolume(int channelHandle, float volume) { }

    /// <summary>Returns <c>true</c> while the channel is playing, even if another mod owns it.</summary>
    bool IsChannelPlaying(int channelHandle) => false;

    /// <summary>
    /// Returns <c>true</c> only when the host confirms that this mod owns the channel
    /// and it is playing. Returns <c>false</c> for other owners, missing or stopped channels,
    /// and unknown playback status. Implementations without ownership support return
    /// <c>false</c> by default. A false result alone does not confirm that playback ended.
    /// </summary>
    bool IsOwnedChannelPlaying(int channelHandle) => false;

    /// <summary>
    /// Returns <c>true</c> for confirmed owned playback, <c>false</c> if playback ended or
    /// the host cannot safely attribute the handle to this mod, and <c>null</c> if playback
    /// status is unknown. The default implementation reports only confirmed playback.
    /// </summary>
    bool? QueryOwnedChannelPlaying(int channelHandle) => IsOwnedChannelPlaying(channelHandle) ? true : null;

    /// <summary>
    /// Stops a channel owned by this mod. If the audio backend reports failure, the host throws
    /// <see cref="InvalidOperationException"/>. If the mod is still loaded and the channel is still
    /// current, the host restores tracking so you can retry.
    /// </summary>
    /// <exception cref="InvalidOperationException">The audio backend reported that the stop failed.</exception>
    void StopChannel(int channelHandle);
}

/// <summary>
/// Reads client stats and sets display-only local stats (synchronously notifying client listeners).
/// Local stat writes are invisible to the server and overwritten on the next server sync.
/// </summary>
public interface IStatsService
{
    /// <summary>Reads a client stat by key, returning <paramref name="defaultValue"/> if unset.</summary>
    int GetStat(string statKey, int defaultValue = 0);

    /// <summary>Sets a display-only local stat and notifies any registered listeners.</summary>
    void SetLocalStat(string statKey, int value);

    /// <summary>Subscribes to changes for a specific stat key.</summary>
    IDisposable OnStatChanged(string statKey, Action<int> listener);

    /// <summary>
    /// Reads a live numeric stat (<c>StatsComponent</c>) on the given world entity, returning <c>0</c> if absent or unavailable.
    /// Passing <c>0</c> for <paramref name="entityId"/> reads from the local player entity.
    /// </summary>
    /// <param name="entityId">World entity id, or <c>0</c> for the local player.</param>
    /// <param name="statId">Numeric stat identifier (supports high-ID custom stats <c>&gt;= 0x10000</c>).</param>
    int ReadStat(uint entityId, int statId) => TryReadStat(entityId, statId, out int value) ? value : 0;

    /// <summary>
    /// Attempts to read a live numeric stat (<c>StatsComponent</c>) on the given world entity.
    /// Passing <c>0</c> for <paramref name="entityId"/> reads from the local player entity.
    /// </summary>
    /// <param name="entityId">World entity id, or <c>0</c> for the local player.</param>
    /// <param name="statId">Numeric stat identifier (supports high-ID custom stats <c>&gt;= 0x10000</c>).</param>
    /// <param name="value">Receives the stat value when found.</param>
    /// <returns><c>true</c> if the entity and stat were resolved; otherwise <c>false</c>.</returns>
    bool TryReadStat(uint entityId, int statId, out int value)
    {
        value = 0;
        return false;
    }

    /// <summary>
    /// Sets a display-only local numeric stat on the given world entity and notifies native client stat listeners.
    /// Passing <c>0</c> for <paramref name="entityId"/> targets the local player entity.
    /// </summary>
    /// <param name="entityId">World entity id, or <c>0</c> for the local player.</param>
    /// <param name="statId">Numeric stat identifier (supports high-ID custom stats <c>&gt;= 0x10000</c>).</param>
    /// <param name="value">New local stat value.</param>
    void SetLocalStat(uint entityId, int statId, int value) { }

    /// <summary>
    /// Enumerates all numeric stats currently present on the given world entity's <c>StatsComponent</c>,
    /// including high-ID (<c>&gt;= 0x10000</c>) custom stats. Passing <c>0</c> targets the local player entity.
    /// </summary>
    /// <param name="entityId">World entity id, or <c>0</c> for the local player.</param>
    IReadOnlyDictionary<int, int> GetAllStats(uint entityId) => new Dictionary<int, int>();

    /// <summary>Reads a live numeric stat on the local player entity (convenience alias for <see cref="ReadStat(uint, int)"/> with <c>entityId = 0</c>).</summary>
    /// <param name="statId">Numeric stat identifier.</param>
    int ReadLocalPlayerStat(int statId) => ReadStat(0u, statId);

    /// <summary>Attempts to read a live numeric stat on the local player entity.</summary>
    /// <param name="statId">Numeric stat identifier.</param>
    /// <param name="value">Receives the stat value when found.</param>
    bool TryReadLocalPlayerStat(int statId, out int value) => TryReadStat(0u, statId, out value);

    /// <summary>Enumerates all numeric stats on the local player entity (convenience alias for <see cref="GetAllStats(uint)"/> with <c>entityId = 0</c>).</summary>
    IReadOnlyDictionary<int, int> GetLocalPlayerStats() => GetAllStats(0u);

    /// <summary>
    /// Subscribes to live native stat changes on <paramref name="entityId"/> (<c>0</c> = local player or any entity when paired with <see cref="OnAnyStatChanged"/>)
    /// for <paramref name="statId"/> (SDK 1.6.0+).
    /// </summary>
    IDisposable OnStatChanged(uint entityId, int statId, Action<int> listener) => StatsNullDisposable.Instance;

    /// <summary>
    /// Subscribes to all live native stat changes across all entities (<c>(entityId, statId, newValue)</c>) (SDK 1.6.0+).
    /// </summary>
    IDisposable OnAnyStatChanged(Action<uint, int, int> listener) => StatsNullDisposable.Instance;
}

internal sealed class StatsNullDisposable : IDisposable
{
    public static readonly StatsNullDisposable Instance = new();
    public void Dispose() { }
}

/// <summary>
/// 3D world-space coordinate in Path of Exile client world units.
/// </summary>
/// <param name="X">World X coordinate.</param>
/// <param name="Y">World Y coordinate.</param>
/// <param name="Z">World Z (elevation) coordinate.</param>
public readonly record struct WorldPosition3D(float X, float Y, float Z)
{
    /// <summary>Computes the 3D Euclidean distance from this position to <paramref name="other"/>.</summary>
    public float DistanceTo(WorldPosition3D other)
    {
        float dx = X - other.X;
        float dy = Y - other.Y;
        float dz = Z - other.Z;
        return MathF.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
    }

    /// <summary>Computes the 2D XY-plane distance from this position to <paramref name="other"/>.</summary>
    public float Distance2DTo(WorldPosition3D other)
    {
        float dx = X - other.X;
        float dy = Y - other.Y;
        return MathF.Sqrt((dx * dx) + (dy * dy));
    }
}

/// <summary>
/// Component and classification flags describing a live world entity in the active client area.
/// </summary>
[Flags]
public enum WorldEntityKind : uint
{
    /// <summary>No classification flags set.</summary>
    None = 0u,

    /// <summary>Entity has a <c>Player</c> component.</summary>
    Player = 1u << 0,

    /// <summary>Entity is a monster or combat actor.</summary>
    Monster = 1u << 1,

    /// <summary>Entity is a ground loot drop with a <c>WorldItem</c> component.</summary>
    WorldItem = 1u << 2,

    /// <summary>Entity has a <c>Chest</c> component.</summary>
    Chest = 1u << 3,

    /// <summary>Entity has an <c>NPC</c> component.</summary>
    Npc = 1u << 4,

    /// <summary>Entity has a <c>Portal</c> component.</summary>
    Portal = 1u << 5,

    /// <summary>Entity has an <c>AreaTransition</c> component.</summary>
    AreaTransition = 1u << 6,

    /// <summary>Entity has a <c>MinimapIcon</c> component.</summary>
    MinimapIcon = 1u << 7,

    /// <summary>Entity is currently targetable by the player.</summary>
    Targetable = 1u << 8,

    /// <summary>Entity has a <c>Life</c> component with current HP &gt; 0.</summary>
    Alive = 1u << 9,

    /// <summary>Chest or transitionable entity is already opened.</summary>
    Opened = 1u << 10,

    /// <summary>Entity is the local player entity.</summary>
    LocalPlayer = 1u << 11,

    /// <summary>Entity was spawned locally on the client (<c>EntityId &gt;= 0x40000000</c>).</summary>
    ClientOnly = 1u << 12,
}

/// <summary>
/// Immutable snapshot describing a live entity in the active client world (<c>EntityManager</c>).
/// </summary>
/// <param name="EntityId">Unique world entity identifier (<c>&lt; 0x40000000</c> server, <c>&gt;= 0x40000000</c> client-only).</param>
/// <param name="EntityHandle">Native <c>Entity*</c> pointer (or <see cref="nint.Zero"/> when simulated).</param>
/// <param name="Kind">Classification and state bitflags for this entity.</param>
/// <param name="MetadataPath">Object type metadata path (for example <c>Metadata/Monsters/...</c> or <c>Metadata/MiscellaneousObjects/WorldItem</c>).</param>
/// <param name="GridX">Tile/grid X coordinate from <c>Positioned</c>.</param>
/// <param name="GridY">Tile/grid Y coordinate from <c>Positioned</c>.</param>
/// <param name="Position">3D world-space position from <c>Positioned</c>/<c>Render</c>.</param>
/// <param name="Hp">Current hit points from <c>Life</c>, or <c>0</c> if absent.</param>
/// <param name="MaxHp">Maximum hit points from <c>Life</c>, or <c>0</c> if absent.</param>
/// <param name="Rarity">Magic/rare/unique rarity from <c>ObjectMagicProperties</c> or item mods.</param>
/// <param name="IsFilterVisible">For <see cref="WorldEntityKind.WorldItem"/> entities, whether the active item filter shows the item.</param>
/// <param name="WorldItem">Populated item metadata snapshot when the entity carries a <c>WorldItem</c> component; otherwise <c>null</c>.</param>
public sealed record WorldEntitySnapshot(
    uint EntityId,
    nint EntityHandle,
    WorldEntityKind Kind,
    string MetadataPath,
    int GridX,
    int GridY,
    WorldPosition3D Position,
    int Hp = 0,
    int MaxHp = 0,
    ItemRarity Rarity = ItemRarity.Normal,
    bool IsFilterVisible = false,
    HoveredItemInfo? WorldItem = null)
{
    /// <summary>Gets whether this entity is a player.</summary>
    public bool IsPlayer => (Kind & WorldEntityKind.Player) != 0;

    /// <summary>Gets whether this entity is a monster.</summary>
    public bool IsMonster => (Kind & WorldEntityKind.Monster) != 0;

    /// <summary>Gets whether this entity is a ground world item.</summary>
    public bool IsWorldItem => (Kind & WorldEntityKind.WorldItem) != 0;

    /// <summary>Gets whether this entity is alive.</summary>
    public bool IsAlive => (Kind & WorldEntityKind.Alive) != 0;

    /// <summary>Gets whether this entity is targetable.</summary>
    public bool IsTargetable => (Kind & WorldEntityKind.Targetable) != 0;

    /// <summary>Gets whether this entity was spawned locally on the client.</summary>
    public bool IsClientOnly => (Kind & WorldEntityKind.ClientOnly) != 0 || EntityId >= 0x4000_0000u;

    /// <summary>Whether the entity has a <c>Transitionable</c> component (SDK 1.6.0+).</summary>
    public bool HasTransitionable { get; init; }

    /// <summary>Current <c>Transitionable+0x121</c> state byte (SDK 1.6.0+).</summary>
    public byte TransitionableState { get; init; }

    /// <summary>Entity team/allegiance bitflags from <c>Positioned+0x1e0</c> (SDK 1.6.0+).</summary>
    public uint TeamFlags { get; init; }

    /// <summary>Entity yaw rotation in radians (<c>[0, 2π)</c>) from <c>Positioned+0x29c</c> (SDK 1.6.0+).</summary>
    public float Rotation { get; init; }

    /// <summary>Optional localized display name from <c>Render+0x148</c> (SDK 1.6.0+).</summary>
    public string? DisplayName { get; init; }

    /// <summary>Render bounding box X extent (<c>Render+0x12c[0]</c>) (SDK 1.6.0+).</summary>
    public float BoundsX { get; init; }

    /// <summary>Render bounding box Y extent (<c>Render+0x12c[1]</c>) (SDK 1.6.0+).</summary>
    public float BoundsY { get; init; }

    /// <summary>Render bounding box Z extent (<c>Render+0x12c[2]</c>) (SDK 1.6.0+).</summary>
    public float BoundsZ { get; init; }

    /// <summary>Whether this chest entity is a Strongbox (<c>Chest+0x16b</c>) (SDK 1.6.0+).</summary>
    public bool IsStrongbox { get; init; }

    /// <summary>Whether this chest entity is locked (<c>Chest+0x16a</c>) (SDK 1.6.0+).</summary>
    public bool IsLocked { get; init; }

    /// <summary>Whether this chest entity is destroyed (<c>Chest+0x169</c>) (SDK 1.6.0+).</summary>
    public bool IsDestroyed { get; init; }

    /// <summary>Whether this targetable entity is currently hovered (<c>Targetable+0x52</c>) (SDK 1.6.0+).</summary>
    public bool IsHovered { get; init; }

    /// <summary>Area tile hash (<c>ClientWorld+0x114</c>) captured alongside extra metadata (SDK 1.6.0+).</summary>
    public uint TileHash { get; init; }
}

/// <summary>
/// Enriched per-entity world metadata matching <c>nm_world_entity_extra_t</c> (SDK 1.6.0+).
/// </summary>
public sealed record WorldEntityExtraInfo(
    uint EntityId,
    uint TeamFlags,
    float Rotation,
    float BoundsX,
    float BoundsY,
    float BoundsZ,
    uint TileHash,
    bool HasTransitionable,
    byte TransitionableState,
    bool IsHovered,
    bool IsStrongbox,
    bool IsLocked,
    bool IsDestroyed,
    string DisplayName);

/// <summary>
/// Live <c>WorldLabelManager</c> hover and always-highlight state matching <c>nm_world_label_state_t</c> (SDK 1.6.0+).
/// </summary>
public sealed record WorldLabelStateInfo(
    uint HoveredEntityId,
    nint HoveredEntityHandle,
    nint HoveredLabelHandle,
    bool AlwaysHighlightEnabled);

/// <summary>
/// Snapshot of an entity's <c>GroundEffect</c> component matching <c>nm_ground_effect_t</c> (SDK 1.6.0+).
/// </summary>
public sealed record GroundEffectInfo(
    uint EntityId,
    uint EffectKind,
    float Scale,
    bool IsHidden,
    nint GroundEffectRowHandle);

/// <summary>
/// Event payload raised when a world entity is spawned into or removed from the active area (SDK 1.6.0+).
/// </summary>
/// <param name="EntityId">Affected world entity id.</param>
/// <param name="IsSpawned"><c>true</c> if spawned; <c>false</c> if removed.</param>
/// <param name="Snapshot">Entity snapshot when available.</param>
public sealed record EntityLifecycleEventArgs(
    uint EntityId,
    bool IsSpawned,
    WorldEntitySnapshot? Snapshot);

/// <summary>
/// Filter criteria for querying live entities from <see cref="IWorldService.GetEntities"/>.
/// </summary>
/// <param name="RequiredKind">Bitmask of <see cref="WorldEntityKind"/> flags that MUST all be present on matching entities.</param>
/// <param name="ExcludedKind">Bitmask of <see cref="WorldEntityKind"/> flags that MUST NOT be present on matching entities.</param>
/// <param name="MetadataPrefix">Optional case-insensitive prefix filter on <see cref="WorldEntitySnapshot.MetadataPath"/>.</param>
/// <param name="MaxDistance">Optional maximum 3D Euclidean distance from <paramref name="Origin"/> (or the local player if <paramref name="Origin"/> is <c>null</c>).</param>
/// <param name="Origin">Optional reference origin for <paramref name="MaxDistance"/> filtering; defaults to the local player's position.</param>
/// <param name="FilterVisibleOnly">When <c>true</c>, only includes entities with <see cref="WorldEntitySnapshot.IsFilterVisible"/> set.</param>
/// <param name="MaxResults">Optional maximum number of entities to return.</param>
public sealed record WorldEntityQuery(
    WorldEntityKind RequiredKind = WorldEntityKind.None,
    WorldEntityKind ExcludedKind = WorldEntityKind.None,
    string? MetadataPrefix = null,
    float? MaxDistance = null,
    WorldPosition3D? Origin = null,
    bool FilterVisibleOnly = false,
    int? MaxResults = null);

/// <summary>
/// Snapshot describing an object in the active client area.
/// </summary>
/// <param name="ObjectId">Unique world object identifier.</param>
/// <param name="MetadataPath">Object type metadata path (for example <c>Metadata/MiscellaneousObjects/Mods/Garden/Plot</c>).</param>
/// <param name="X">World X coordinate.</param>
/// <param name="Y">World Y coordinate.</param>
/// <param name="Z">World Z coordinate.</param>
/// <param name="IsClientOnly"><c>true</c> if spawned locally via the client-only object factory.</param>
/// <param name="Components">Optional snapshot of known component property values.</param>
public sealed record WorldObjectInfo(
    uint ObjectId,
    string MetadataPath,
    float X,
    float Y,
    float Z,
    bool IsClientOnly,
    IReadOnlyDictionary<string, string> Components);

/// <summary>
/// Transition kind carried by <c>ConnectInstance (0x27) + 0x89</c> and persisted on
/// <c>InstanceDetails + 0x84</c> for the lifetime of the loaded area instance.
/// </summary>
public enum AreaTransitionType : byte
{
    /// <summary>Standard area exit or initial character login (<c>0x14</c>).</summary>
    Exit = 0,

    /// <summary>Town portal transition (triggers <c>PortalEnter</c> presentation).</summary>
    TownPortal = 1,

    /// <summary>Waypoint teleport transition.</summary>
    Waypoint = 2,

    /// <summary>Return to hideout transition.</summary>
    HideoutReturn = 4,

    /// <summary>Map portal transition (triggers <c>PortalEnter</c> presentation).</summary>
    MapPortal = 5,

    /// <summary>Special server-directed area transition.</summary>
    Special = 7,
}

/// <summary>
/// Immutable snapshot of ground <c>WorldItem</c> loot allocation state (<c>WorldItem+0x40..0x52</c>)
/// compared against the local player's <c>Player+0x188</c> allocation key.
/// </summary>
/// <param name="EntityId">World entity identifier of the ground <c>WorldItem</c>.</param>
/// <param name="OwnerAllocationKey">Owner player's allocation key (<c>WorldItem+0x40</c>), or <c>0</c> for free-for-all.</param>
/// <param name="LocalPlayerAllocationKey">Local player's allocation key (<c>Player+0x188</c>), or <c>0</c> if unavailable.</param>
/// <param name="DurationMs">Allocation duration in milliseconds (<c>WorldItem+0x44 &amp; 0x7FFFFFFF</c>).</param>
/// <param name="ExpireTickMs">Win32 <c>GetTickCount()</c> tick when timed allocation expires (<c>WorldItem+0x48</c>).</param>
/// <param name="RemainingMs">Remaining allocation duration in milliseconds (clamped to <c>&gt;= 0</c>; <c>0</c> when FFA, expired, or permanently allocated).</param>
/// <param name="IsPermanentlyAllocated"><c>true</c> if the item is permanently allocated (<c>WorldItem+0x52 != 0</c>).</param>
/// <param name="IsAllocatedToOther"><c>true</c> if the item is currently allocated to another player.</param>
/// <param name="IsAllocatedToLocal"><c>true</c> if the item is currently allocated to the local player.</param>
/// <param name="IsDroppedFresh"><c>true</c> if the item was freshly dropped (<c>WorldItem+0x50 != 0</c>).</param>
public sealed record WorldItemAllocationInfo(
    uint EntityId,
    uint OwnerAllocationKey,
    uint LocalPlayerAllocationKey,
    uint DurationMs,
    uint ExpireTickMs,
    int RemainingMs,
    bool IsPermanentlyAllocated,
    bool IsAllocatedToOther,
    bool IsAllocatedToLocal,
    bool IsDroppedFresh)
{
    /// <summary>
    /// Gets whether the ground item is currently free-for-all (unallocated, or timed allocation expired).
    /// </summary>
    public bool IsFreeForAll => OwnerAllocationKey == 0 || (!IsPermanentlyAllocated && RemainingMs <= 0);
}

/// <summary>
/// Immutable snapshot of a single <c>Life</c> component resource pool (Life, Mana, or Energy Shield),
/// including flat/permyriad reservation, computed total reserved, unreserved maximum, and recharge delay.
/// </summary>
/// <param name="Current">Current pool value (<c>pool+0x30</c>).</param>
/// <param name="Maximum">Maximum pool value (<c>pool+0x2c</c>).</param>
/// <param name="FlatReserved">Flat reserved amount (<c>pool+0x10</c>).</param>
/// <param name="ReservedPermyriad">Percentage reserved in basis points / permyriad (<c>10000 = 100%</c>, signed <c>pool+0x14</c>).</param>
/// <param name="TotalReserved">Total reserved amount computed identically to retail <c>LifePool::GetTotalReserved</c>.</param>
/// <param name="UnreservedMax">Effective unreserved maximum (<c>max(0, Maximum - TotalReserved)</c>).</param>
/// <param name="RechargeDelaySeconds">Remaining recharge delay countdown in seconds (<c>pool+0x40</c>, primarily used by Energy Shield).</param>
public sealed record LifePoolSnapshot(
    int Current,
    int Maximum,
    int FlatReserved,
    int ReservedPermyriad,
    int TotalReserved,
    int UnreservedMax,
    float RechargeDelaySeconds);

/// <summary>
/// Immutable snapshot of all three <c>Life</c> component resource pools (Life, Mana, Energy Shield)
/// and corpse state flags for a live world entity.
/// </summary>
/// <param name="EntityId">Resolved world entity identifier (local player id when queried with <c>0</c>).</param>
/// <param name="Life">Life (HP) pool snapshot (<c>Life+0x178</c>).</param>
/// <param name="Mana">Mana pool snapshot (<c>Life+0x1c8</c>).</param>
/// <param name="EnergyShield">Energy Shield pool snapshot (<c>Life+0x210</c>).</param>
/// <param name="CorpseUsable"><c>true</c> if the entity's corpse is usable by skills (<c>Life+0x26a</c>).</param>
/// <param name="PreventCorpseSinking"><c>true</c> if the entity's corpse is prevented from sinking (<c>Life+0x26b</c>).</param>
public sealed record EntityLifePoolsSnapshot(
    uint EntityId,
    LifePoolSnapshot Life,
    LifePoolSnapshot Mana,
    LifePoolSnapshot EnergyShield,
    bool CorpseUsable,
    bool PreventCorpseSinking);

/// <summary>Opaque generation-tagged handle to a live spawned effect entity (SDK 1.9.0+).</summary>
public readonly record struct EffectHandle(ulong Value)
{
    /// <summary>Invalid sentinel handle.</summary>
    public static readonly EffectHandle Invalid = new(0);

    /// <summary>Whether this handle is non-zero.</summary>
    public bool IsValid => Value != 0;
}

/// <summary>
/// Placement descriptor for <see cref="IWorldService.PlayEffect(string, EffectPlacement)"/> (SDK 1.9.0+).
/// </summary>
public readonly record struct EffectPlacement(
    WorldPosition3D? WorldPosition = null,
    uint? EntityId = null,
    string? BoneName = null,
    WorldPosition3D Offset = default,
    float RotationRadians = 0f,
    float Scale = 1f)
{
    /// <summary>Places the effect at an explicit world coordinate without an anchor entity.</summary>
    public static EffectPlacement AtWorldPoint(
        WorldPosition3D position, float rotationRadians = 0f, float scale = 1f) =>
        new(WorldPosition: position, RotationRadians: rotationRadians, Scale: scale);

    /// <summary>
    /// Places the effect on an entity (or local player when <paramref name="entityId"/> is 0),
    /// optionally on a named bone with an offset.
    /// </summary>
    public static EffectPlacement AtEntity(
        uint entityId = 0,
        string? boneName = null,
        WorldPosition3D offset = default,
        float rotationRadians = 0f,
        float scale = 1f) =>
        new(EntityId: entityId, BoneName: boneName, Offset: offset, RotationRadians: rotationRadians, Scale: scale);
}

/// <summary>
/// Inspects world objects and live entities in the current area, spawns client-only objects, and plays visual effects.
/// </summary>
public interface IWorldService
{
    /// <summary>The current area identifier (empty when not in an area).</summary>
    string CurrentAreaId { get; }

    /// <summary>Snapshot of all tracked objects in the current area.</summary>
    IReadOnlyCollection<WorldObjectInfo> Objects { get; }

    /// <summary>Finds an object by id, or <c>null</c> if absent.</summary>
    WorldObjectInfo? FindObject(uint objectId);

    /// <summary>Spawns a client-only object invisible to the server (requires no dat row).</summary>
    /// <param name="metadataPath">Path to the object's <c>.ot</c> definition.</param>
    /// <param name="x">World X coordinate.</param>
    /// <param name="y">World Y coordinate.</param>
    /// <param name="z">World Z coordinate.</param>
    /// <returns>The allocated client-only object id.</returns>
    uint SpawnClientObject(string metadataPath, float x, float y, float z = 0f);

    /// <summary>Spawns a client-only object invisible to the server with explicit rotation and scale transform.</summary>
    /// <param name="metadataPath">Path to the object's <c>.ot</c> definition.</param>
    /// <param name="x">World X coordinate.</param>
    /// <param name="y">World Y coordinate.</param>
    /// <param name="z">World Z coordinate.</param>
    /// <param name="rotationRadians">Yaw rotation in radians.</param>
    /// <param name="scale">Uniform scale multiplier (must be positive; defaults to <c>1.0</c>).</param>
    /// <returns>The allocated client-only object id.</returns>
    uint SpawnClientObject(string metadataPath, float x, float y, float z, float rotationRadians, float scale = 1.0f) =>
        SpawnClientObject(metadataPath, x, y, z);

    /// <summary>Removes a previously spawned client-only object.</summary>
    bool RemoveClientObject(uint objectId);

    /// <summary>Queues a visual effect on a target object.</summary>
    /// <param name="targetObjectId">Target world object id.</param>
    /// <param name="effectPath"><c>.ot</c> metadata path, <c>.ao</c> asset path, or bare GEAL entity function name. <c>.epk</c> is not supported.</param>
    void PlayEffect(uint targetObjectId, string effectPath);

    /// <summary>
    /// Spawns a live <c>.ao</c> effect and returns a handle that can be moved, updated, or stopped.
    /// Other paths (such as <c>.epk</c>) return <see cref="EffectHandle.Invalid"/>.
    /// </summary>
    EffectHandle PlayEffect(string path, EffectPlacement placement) => EffectHandle.Invalid;

    /// <summary>Updates the world transform of a live effect handle.</summary>
    bool SetTransform(EffectHandle effect, WorldPosition3D position, float rotationRadians, float scale = 1f) => false;

    /// <summary>
    /// Updates a named <c>custom_parameter</c> on a live effect handle (returns <c>false</c> when unavailable).
    /// </summary>
    bool SetParameter(EffectHandle effect, string name, float x, float y = 0f, float z = 0f, float w = 0f) => false;

    /// <summary>Stops a live effect handle. Stale or invalid handles are ignored.</summary>
    void Stop(EffectHandle effect, bool letParticlesFinish = true) { }

    /// <summary>Preloads an <c>.ao</c> effect asset through the client resource cache. Returns <c>false</c> for other paths.</summary>
    bool PreloadEffect(string path) => false;

    /// <summary>
    /// Returns the current world position of a named bone on an entity, or <c>null</c> if unavailable.
    /// </summary>
    WorldPosition3D? GetBoneWorldPosition(uint entityId, string boneName) =>
        TryGetBoneWorldPosition(entityId, boneName, out WorldPosition3D pos) ? pos : null;

    /// <summary>Tries to resolve the current world position of a named bone on an entity.</summary>
    bool TryGetBoneWorldPosition(uint entityId, string boneName, out WorldPosition3D position)
    {
        position = default;
        return false;
    }

    /// <summary>Returns a snapshot of the local player entity in the current area, or <c>null</c> when not in-game.</summary>
    WorldEntitySnapshot? GetLocalPlayer() => null;

    /// <summary>Queries live entities in the current area's <c>EntityManager</c>, optionally filtered by <paramref name="query"/>.</summary>
    /// <param name="query">Optional filter criteria; pass <c>null</c> to return all entities.</param>
    IReadOnlyList<WorldEntitySnapshot> GetEntities(WorldEntityQuery? query = null) => [];

    /// <summary>Looks up a single live entity by its world entity id, or returns <c>null</c> if absent.</summary>
    /// <param name="entityId">World entity identifier.</param>
    WorldEntitySnapshot? GetEntity(uint entityId) => null;

    /// <summary>Returns all ground <c>WorldItem</c> entities in the current area, optionally filtering by item-filter visibility and distance from the local player.</summary>
    /// <param name="filterVisibleOnly">When <c>true</c>, only returns ground items shown by the active item filter.</param>
    /// <param name="maxDistance">Optional maximum 3D distance from the local player in world units.</param>
    IReadOnlyList<WorldEntitySnapshot> GetWorldItems(bool filterVisibleOnly = false, float? maxDistance = null) =>
        GetEntities(new WorldEntityQuery(
            RequiredKind: WorldEntityKind.WorldItem,
            MaxDistance: maxDistance,
            FilterVisibleOnly: filterVisibleOnly));

    /// <summary>Returns the current 3D world position of the specified entity, or <c>null</c> if not found.</summary>
    /// <param name="entityId">World entity identifier.</param>
    WorldPosition3D? GetEntityPosition(uint entityId) => GetEntity(entityId)?.Position;

    /// <summary>
    /// Reads the loot allocation key (<c>Player+0x188</c>) of the specified player entity
    /// (passing <c>0</c> targets the local player). Returns <c>0</c> if unavailable.
    /// </summary>
    /// <param name="entityId">World entity id, or <c>0</c> for the local player.</param>
    uint GetPlayerAllocationKey(uint entityId = 0) => 0;

    /// <summary>
    /// Reads live loot allocation metadata (<c>WorldItem+0x40..0x52</c>) for a ground <c>WorldItem</c> entity,
    /// compared against the local player's allocation key, or <c>null</c> if absent or not a <c>WorldItem</c>.
    /// </summary>
    /// <param name="entityId">World entity identifier of the ground item.</param>
    WorldItemAllocationInfo? GetWorldItemAllocation(uint entityId) => null;

    /// <summary>
    /// Reads full <c>Life</c>, <c>Mana</c>, and <c>EnergyShield</c> pool snapshots (including flat/permyriad
    /// reservation, computed total reserved, unreserved max, and recharge delay) plus corpse flags for
    /// <paramref name="entityId"/> (passing <c>0</c> targets the local player), or <c>null</c> if unavailable.
    /// </summary>
    /// <param name="entityId">World entity id, or <c>0</c> for the local player.</param>
    EntityLifePoolsSnapshot? GetEntityLifePools(uint entityId = 0) => null;

    /// <summary>
    /// Checks whether a quest flag (<c>Player+0x1b8</c>) or league quest flag (<c>Player+0x1d0</c>)
    /// is set on the specified player entity (passing <c>0</c> targets the local player).
    /// </summary>
    /// <param name="flagId">Zero-based quest flag identifier (<c>0..16383</c>).</param>
    /// <param name="isLeagueFlag"><c>false</c> to query <c>QuestFlags</c> (<c>Player+0x1b8</c>); <c>true</c> to query <c>LeagueQuestFlags</c> (<c>Player+0x1d0</c>).</param>
    /// <param name="entityId">World entity id, or <c>0</c> for the local player.</param>
    bool HasPlayerQuestFlag(uint flagId, bool isLeagueFlag = false, uint entityId = 0) => false;

    /// <summary>
    /// Returns all active quest flag IDs (<c>Player+0x1b8</c>) or league quest flag IDs (<c>Player+0x1d0</c>)
    /// set on the specified player entity (passing <c>0</c> targets the local player), sorted ascending.
    /// </summary>
    /// <param name="isLeagueFlag"><c>false</c> to list <c>QuestFlags</c>; <c>true</c> to list <c>LeagueQuestFlags</c>.</param>
    /// <param name="entityId">World entity id, or <c>0</c> for the local player.</param>
    IReadOnlyList<uint> GetPlayerQuestFlags(bool isLeagueFlag = false, uint entityId = 0) => Array.Empty<uint>();

    /// <summary>Reads enriched metadata (<c>Positioned</c>, <c>Render</c>, <c>Transitionable</c>, <c>Targetable</c>, <c>Chest</c>) for <paramref name="entityId"/> (SDK 1.6.0+).</summary>
    WorldEntityExtraInfo? GetEntityExtra(uint entityId) => null;

    /// <summary>Reads live <c>WorldLabelManager</c> hover and always-highlight state (SDK 1.6.0+).</summary>
    WorldLabelStateInfo GetWorldLabelState() => new(0, nint.Zero, nint.Zero, false);

    /// <summary>Returns the currently hovered world entity (label or targetable), or <c>null</c> if none (SDK 1.6.0+).</summary>
    WorldEntitySnapshot? GetHoveredWorldEntity() => null;

    /// <summary>Enumerates modifiers rolled on a monster/magic/rare entity (SDK 1.6.0+).</summary>
    IReadOnlyList<ItemModInfo> GetMonsterMods(uint entityId, ItemModKindMask mask = ItemModKindMask.All) => [];

    /// <summary>Reads <c>GroundEffect</c> metadata for <paramref name="entityId"/>, or <c>null</c> if absent (SDK 1.6.0+).</summary>
    GroundEffectInfo? GetGroundEffect(uint entityId) => null;

    /// <summary>Raised on the game thread when a world entity spawns in the active area (SDK 1.6.0+).</summary>
    event Action<EntityLifecycleEventArgs>? EntitySpawned { add { } remove { } }

    /// <summary>Raised on the game thread when a world entity is removed from the active area (SDK 1.6.0+).</summary>
    event Action<EntityLifecycleEventArgs>? EntityRemoved { add { } remove { } }
}

/// <summary>
/// Rich metadata snapshot describing the currently loaded game area (<c>WorldAreasRow</c> + <c>ClientWorld</c>).
/// </summary>
/// <param name="AreaId">Unique <c>WorldAreas.Id</c> string (for example <c>1_1_town</c>).</param>
/// <param name="AreaName">Localized display name of the area (for example <c>Lioneye's Watch</c>).</param>
/// <param name="Act">Act number (<c>WorldAreasRow + 0x10</c>).</param>
/// <param name="AreaLevel">Base area level from <c>WorldAreasRow + 0x26</c>.</param>
/// <param name="EffectiveLevel">Effective runtime monster/area level from <c>ClientWorld + 0xd4</c>.</param>
/// <param name="Hash16">16-bit area hash (<c>WorldAreasRow + 0x2a</c>).</param>
/// <param name="IsTown"><c>true</c> if the area is a town.</param>
/// <param name="IsHideout"><c>true</c> if the area is a player hideout.</param>
/// <param name="IsGuildHideout"><c>true</c> if the area is a guild hideout.</param>
/// <param name="ActiveRulesetIds">Active ruleset identifiers reported by <c>InstanceClient</c> for this instance.</param>
/// <param name="AreaSeed">Deterministic area generation seed from <c>ClientWorld + 0x8e0</c>, if available.</param>
/// <param name="TransitionType">Transition kind from <c>InstanceDetails + 0x84</c> describing how the client entered this area.</param>
public sealed record AreaInfo(
    string AreaId,
    string AreaName,
    int Act,
    int AreaLevel,
    int EffectiveLevel,
    ushort Hash16,
    bool IsTown,
    bool IsHideout,
    bool IsGuildHideout,
    IReadOnlyList<uint> ActiveRulesetIds,
    uint AreaSeed = 0,
    AreaTransitionType TransitionType = AreaTransitionType.Exit);

/// <summary>
/// Payload delivered when the client enters a game area.
/// </summary>
/// <param name="AreaId">The area identifier (for example <c>1_1_town</c> or <c>HarvestGrove</c>).</param>
/// <param name="Seed">Deterministic area generation seed.</param>
/// <param name="ActiveRulesetIds">Ruleset ids requested by the server for this area.</param>
/// <param name="TransitionType">Transition kind describing how the client entered this area (populated from <c>GetAreaInfo()</c> when available).</param>
public sealed record AreaEventArgs(
    string AreaId,
    uint Seed,
    IReadOnlyList<byte> ActiveRulesetIds,
    AreaTransitionType TransitionType = AreaTransitionType.Exit)
{
    /// <summary>Optional full <see cref="AreaInfo"/> metadata snapshot populated by live 3.29 area hooks.</summary>
    public AreaInfo? Area { get; init; }
}

/// <summary>
/// Core client lifecycle events dispatched on the game thread.
/// </summary>
public interface IGameLifecycle
{
    /// <summary>Total number of frames processed since host initialization.</summary>
    long FrameCount { get; }

    /// <summary>Gets whether the client is currently connected to an instance server.</summary>
    bool IsConnected { get; }

    /// <summary>Gets the active area id, or <c>null</c> when outside an area.</summary>
    string? CurrentAreaId { get; }

    /// <summary>Gets the full metadata snapshot of the active game area, or <c>null</c> when outside an area.</summary>
    AreaInfo? CurrentArea => null;

    /// <summary>Raised once per frame on the game thread with elapsed delta seconds.</summary>
    event Action<float>? Frame;

    /// <summary>Raised when the client finishes entering an area.</summary>
    event Action<AreaEventArgs>? AreaEntered;

    /// <summary>Raised when the client leaves an area.</summary>
    event Action<string>? AreaLeft;

    /// <summary>Raised when an instance server connection is established.</summary>
    event Action? Connected;

    /// <summary>Raised when disconnected from the server, with an optional reason.</summary>
    event Action<string?>? Disconnected;
}
