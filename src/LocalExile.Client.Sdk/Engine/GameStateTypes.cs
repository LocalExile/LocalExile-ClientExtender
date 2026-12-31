namespace LocalExile.Client.Sdk.Engine;

// ── Buffs, Debuffs & Active Flasks ────────────────────────────────────────────────────────────

/// <summary>
/// Snapshot of an active buff, debuff, aura, or flask effect on a world entity matching <c>nm_buff_info_t</c> (SDK 1.6.0+).
/// </summary>
public sealed record ActiveBuffInfo(
    string BuffId,
    string DisplayName,
    int Charges,
    float Duration,
    float TimeLeft,
    float TimeRate,
    uint SourceEntityId,
    int BuffCategory,
    ushort InstanceId,
    ushort SkillId,
    ushort FlaskSlot,
    bool IsDebuff,
    bool IsFlask,
    bool IsInvisible,
    bool IsRemovable,
    byte DisplayMode = 0,
    byte Flags = 0)
{
    /// <summary>Alias for <see cref="Charges"/> (stack count).</summary>
    public int Stacks => Charges;
}

/// <summary>
/// Event payload raised when a buff is added to or removed from an entity (SDK 1.6.0+).
/// </summary>
/// <param name="EntityId">Affected world entity id.</param>
/// <param name="InstanceId">Buff instance id (<c>Buff+0x9c</c>).</param>
/// <param name="IsAdded"><c>true</c> if the buff was added; <c>false</c> if removed.</param>
/// <param name="Buff">Populated buff metadata when available (<c>null</c> if unavailable on removal).</param>
public sealed record BuffChangedEventArgs(
    uint EntityId,
    ushort InstanceId,
    bool IsAdded,
    ActiveBuffInfo? Buff);

/// <summary>
/// Inspects active buffs, debuffs, and flask effects on world entities and raises add/remove events (SDK 1.6.0+).
/// </summary>
public interface IBuffsService
{
    /// <summary>Enumerates all active buffs on <paramref name="entityId"/> (<c>0</c> = local player).</summary>
    IReadOnlyList<ActiveBuffInfo> GetBuffs(uint entityId = 0);

    /// <summary>Returns <c>true</c> if <paramref name="entityId"/> (<c>0</c> = local player) currently has a buff with <paramref name="buffId"/>.</summary>
    bool HasBuff(string buffId, uint entityId = 0);

    /// <summary>Raised on the game thread when a buff is added to a tracked entity.</summary>
    event Action<BuffChangedEventArgs>? BuffAdded;

    /// <summary>Raised on the game thread when a buff is removed from a tracked entity.</summary>
    event Action<BuffChangedEventArgs>? BuffRemoved;
}

// ── Player Identity, Lifecycle & Actor/Skills ─────────────────────────────────────────────────

/// <summary>
/// Helper mapping Path of Exile 3.29 character class and ascendancy ids to canonical display names (SDK 1.6.0+).
/// </summary>
public static class PlayerClassNames
{
    /// <summary>Resolves a canonical base class name from <paramref name="classId"/> (<c>0..6</c>).</summary>
    public static string GetClassName(byte classId) => classId switch
    {
        0 => "Scion",
        1 => "Marauder",
        2 => "Ranger",
        3 => "Witch",
        4 => "Duelist",
        5 => "Templar",
        6 => "Shadow",
        _ => $"Class{classId}",
    };

    /// <summary>Resolves a canonical ascendancy name from <paramref name="classId"/> and <paramref name="ascendancyId"/>.</summary>
    public static string GetAscendancyName(byte classId, byte ascendancyId)
    {
        if (ascendancyId == 0)
        {
            return string.Empty;
        }

        return (classId, ascendancyId) switch
        {
            (0, 1) => "Ascendant",
            (1, 1) => "Juggernaut",
            (1, 2) => "Berserker",
            (1, 3) => "Chieftain",
            (2, 1) => "Warden",
            (2, 2) => "Deadeye",
            (2, 3) => "Pathfinder",
            (3, 1) => "Occultist",
            (3, 2) => "Elementalist",
            (3, 3) => "Necromancer",
            (4, 1) => "Slayer",
            (4, 2) => "Gladiator",
            (4, 3) => "Champion",
            (5, 1) => "Inquisitor",
            (5, 2) => "Hierophant",
            (5, 3) => "Guardian",
            (6, 1) => "Assassin",
            (6, 2) => "Trickster",
            (6, 3) => "Saboteur",
            _ => $"Ascendancy{ascendancyId}",
        };
    }
}

/// <summary>
/// Player character identity, class, ascendancy, level, experience, and alive/dead status matching <c>nm_player_identity_t</c> (SDK 1.6.0+).
/// </summary>
public sealed record PlayerIdentityInfo(
    uint EntityId,
    string CharacterName,
    byte ClassId,
    string ClassName,
    byte AscendancyId,
    string AscendancyName,
    int Level,
    uint Experience,
    bool IsDead,
    uint AllocationKey,
    ushort PortraitFrame = 0,
    ushort PortraitId = 0);

/// <summary>
/// Live actor action, animation, and movement/death state matching <c>nm_actor_state_t</c> (SDK 1.6.0+).
/// </summary>
public sealed record ActorStateInfo(
    uint EntityId,
    uint CurrentAnimationId,
    uint PreviousAnimationId,
    byte Flags,
    byte Flags2,
    ushort CurrentSkillId,
    ushort CurrentActionSeq,
    ushort CurrentActionFlags,
    uint TargetEntityId,
    int TargetGridX,
    int TargetGridY,
    ushort QueuedSkillId,
    int SkillCount,
    int DeployedCount)
{
    /// <summary>
    /// Elapsed time in seconds of the active animation (<c>AnimationController+0x1a4</c>, 0 when unavailable).
    /// </summary>
    public float AnimationElapsedTime { get; init; }

    /// <summary>
    /// Total duration in seconds of the active animation (<c>end_t - start_t</c>, 0 when unavailable).
    /// </summary>
    public float AnimationDuration { get; init; }

    /// <summary>
    /// Playback speed multiplier of the active animation (<c>AnimationController+0x1b0</c>, 0 when unavailable).
    /// </summary>
    public float AnimationPlaybackSpeed { get; init; }

    /// <summary>Normalized playback progress (<c>elapsed / duration</c>, 0 when unavailable).</summary>
    public float AnimationNormalizedProgress { get; init; }

    /// <summary>Whether the actor is currently executing an action (<c>Flags &amp; 0x02</c>).</summary>
    public bool IsExecutingAction => (Flags & 0x02) != 0;

    /// <summary>Whether the actor dead flag is set (<c>Flags &amp; 0x40</c>).</summary>
    public bool IsDead => (Flags & 0x40) != 0;

    /// <summary>Whether the actor is moving (<c>Flags &amp; 0x80</c>).</summary>
    public bool IsMoving => (Flags & 0x80) != 0;

    /// <summary>Whether the actor currently has detonatable mines (<c>Flags2 &amp; 0x08</c>).</summary>
    public bool CanDetonateMines => (Flags2 & 0x08) != 0;
}

/// <summary>
/// Single skill entry on an actor including cooldown charges and Vaal souls matching <c>nm_actor_skill_t</c> (SDK 1.6.0+).
/// </summary>
public sealed record ActorSkillInfo(
    ushort SkillId,
    ushort ActionTypeId,
    string InternalId,
    int BaseCooldownMs,
    int CooldownMs,
    int MaxUses,
    int ActiveUses,
    float NextChargeRemainingSeconds,
    float NextChargeTotalSeconds,
    uint VaalSoulsCurrent,
    uint VaalSoulsCapacity,
    bool IsVaal,
    bool IsOnCooldown);

/// <summary>
/// Deployed minion, totem, trap, mine, or brand entry matching <c>nm_deployed_object_t</c> (SDK 1.6.0+).
/// </summary>
public readonly record struct DeployedObjectInfo(uint EntityId, uint SkillId, ushort ObjectTypeId);

/// <summary>
/// Combined snapshot of an entity's actor state, skills/cooldowns, and deployed objects (SDK 1.6.0+).
/// </summary>
public sealed record ActorSkillsSnapshot(
    uint EntityId,
    ActorStateInfo State,
    IReadOnlyList<ActorSkillInfo> Skills,
    IReadOnlyList<DeployedObjectInfo> DeployedObjects);

/// <summary>Event payload raised when the local player dies (SDK 1.6.0+).</summary>
public sealed record PlayerDiedEventArgs(
    uint EntityId,
    string AreaId,
    WorldPosition3D Position,
    string? KillerName = null,
    uint KillerEntityId = 0);

/// <summary>Event payload raised when the local player respawns (SDK 1.6.0+).</summary>
public sealed record PlayerRespawnedEventArgs(
    uint EntityId,
    string AreaId,
    WorldPosition3D Position);

/// <summary>Event payload raised when a player gains a level (SDK 1.6.0+).</summary>
public sealed record PlayerLevelUpEventArgs(
    uint EntityId,
    int NewLevel,
    int PreviousLevel = 0);

/// <summary>What happened to an action of the local player.</summary>
public enum PlayerActionEventKind : byte
{
    /// <summary>The action started running in its slot.</summary>
    Started = 1,

    /// <summary>A started action left its slot.</summary>
    Ended = 2,

    /// <summary>The client created the action but never ran it.</summary>
    Rejected = 3,
}

/// <summary>The place an action occupies on the actor. Both can be busy at once.</summary>
public enum PlayerActionSlot : byte
{
    /// <summary>Skills and attacks.</summary>
    Main = 0,

    /// <summary>Walking, including the approach of a skill that needs to get closer.</summary>
    Movement = 1,
}

/// <summary>Why an action ended or never ran, as far as the client itself decided it.</summary>
public enum PlayerActionOutcome : byte
{
    /// <summary>No outcome: the action started.</summary>
    None = 0,

    /// <summary>Ended through the action's own finish path. This says nothing about the server's result.</summary>
    Finished = 1,

    /// <summary>Ended early while <see cref="PlayerActionEvent.NextSkillId"/> was waiting to take over.</summary>
    Replaced = 2,

    /// <summary>Ended early with no other action waiting.</summary>
    Stopped = 3,

    /// <summary>The approach is over. The same <see cref="PlayerActionEvent.Instance"/> starts in the main slot.</summary>
    HandedOver = 4,

    /// <summary>Movement ended. The client gives no reason.</summary>
    Ended = 5,

    /// <summary>Rejected when it was requested, for example because the current action cannot be interrupted.</summary>
    NotAdmitted = 6,

    /// <summary>Rejected after waiting in the queue: another request took its place, or it was dropped.</summary>
    Discarded = 7,

    /// <summary>Rejected by its start checks, such as cost or cooldown.</summary>
    NotExecuted = 8,
}

/// <summary>One start, end or rejection of a local player action, taken from the client's own action functions.</summary>
/// <param name="Order">Counts up by one per event while recording. A gap means that events were lost.</param>
/// <param name="TimestampUtc">When it happened, by the local clock. Events arrive on the following frame.</param>
/// <param name="Instance">Shared by the start and end of one action.</param>
/// <param name="Kind">Start, end or rejection.</param>
/// <param name="Slot">Slot the action used.</param>
/// <param name="Outcome">Reason for an end or rejection.</param>
/// <param name="EntityId">Local player entity id.</param>
/// <param name="SkillId">Skill id, see <see cref="ActorSkillInfo.SkillId"/>.</param>
/// <param name="ActionTypeId">Action type hash, see <see cref="ActorSkillInfo.ActionTypeId"/>.</param>
/// <param name="Sequence">Action sequence number shared with the server. It wraps, so compare it together with the skill id.</param>
/// <param name="Flags">Raw action flags.</param>
/// <param name="Stage">Raw action stage.</param>
/// <param name="NextSkillId">Skill that was waiting when the action ended, or 0.</param>
/// <param name="TargetEntityId">Target entity, or 0.</param>
/// <param name="TargetGridX">Target grid X.</param>
/// <param name="TargetGridY">Target grid Y.</param>
public sealed record PlayerActionEvent(
    long Order,
    DateTime TimestampUtc,
    uint Instance,
    PlayerActionEventKind Kind,
    PlayerActionSlot Slot,
    PlayerActionOutcome Outcome,
    uint EntityId,
    ushort SkillId,
    ushort ActionTypeId,
    ushort Sequence,
    ushort Flags = 0,
    byte Stage = 0,
    ushort NextSkillId = 0,
    uint TargetEntityId = 0,
    int TargetGridX = 0,
    int TargetGridY = 0)
{
    /// <summary>Whether the server chose the sequence, as it does for every action in Lockstep.</summary>
    public bool IsServerSequence => (Sequence & 0x8000) != 0;
}

/// <summary>
/// Inspects player identity, class/ascendancy, level/XP, death/respawn/level-up lifecycle events,
/// and actor skills, cooldowns, Vaal souls, and deployed objects (SDK 1.6.0+).
/// </summary>
public interface IPlayerService
{
    /// <summary>Reads player identity metadata for <paramref name="entityId"/> (<c>0</c> = local player), or <c>null</c> if unavailable.</summary>
    PlayerIdentityInfo? GetIdentity(uint entityId = 0);

    /// <summary>Reads live actor action/animation state for <paramref name="entityId"/> (<c>0</c> = local player).</summary>
    ActorStateInfo? GetActorState(uint entityId = 0);

    /// <summary>Reads combined actor state, skills, cooldowns, and deployed objects for <paramref name="entityId"/> (<c>0</c> = local player).</summary>
    ActorSkillsSnapshot? GetActorSkills(uint entityId = 0);

    /// <summary>Enumerates all skills and cooldown states on <paramref name="entityId"/> (<c>0</c> = local player).</summary>
    IReadOnlyList<ActorSkillInfo> GetSkills(uint entityId = 0);

    /// <summary>Enumerates all active deployed objects (minions, totems, traps, mines) owned by <paramref name="entityId"/> (<c>0</c> = local player).</summary>
    IReadOnlyList<DeployedObjectInfo> GetDeployedObjects(uint entityId = 0);

    /// <summary>Raised on the game thread when the local player dies.</summary>
    event Action<PlayerDiedEventArgs>? PlayerDied;

    /// <summary>Raised on the game thread when the local player respawns.</summary>
    event Action<PlayerRespawnedEventArgs>? PlayerRespawned;

    /// <summary>Raised on the game thread when the player gains a level.</summary>
    event Action<PlayerLevelUpEventArgs>? LevelUp;

    /// <summary>
    /// Whether <see cref="ActionChanged"/> can report events on this client. Only build 3.29.3d has the needed addresses.
    /// </summary>
    bool ActionEventsAvailable => false;

    /// <summary>
    /// Raised on the game thread for every start, end and rejection of a local player action, once per frame in the order
    /// they happened. The client records only while something is subscribed.
    /// </summary>
    event Action<PlayerActionEvent>? ActionChanged { add { } remove { } }
}

// ── Terrain Walkability Grid & Minimap Icons ──────────────────────────────────────────────────

/// <summary>
/// Dimensions and buffer metrics of the active area's terrain walkability grid matching <c>nm_terrain_info_t</c> (SDK 1.6.0+).
/// </summary>
public sealed record TerrainInfo(
    uint TilesX,
    uint TilesY,
    int Width,
    int Height,
    int RowStrideBytes,
    int Layer0ByteLength,
    int Layer1ByteLength,
    short HeightStep,
    uint TileHash);

/// <summary>
/// Live minimap icon metadata for a world entity matching <c>nm_minimap_icon_t</c> (SDK 1.6.0+).
/// </summary>
public sealed record MinimapIconInfo(
    uint EntityId,
    string IconId,
    float WorldX,
    float WorldY,
    int GridX,
    int GridY,
    int MinimapRadius,
    int LargeMapRadius,
    bool IsHidden,
    bool HasVisibilityOverride);

/// <summary>
/// Snapshot of the active area's nibble-packed walkability grid and minimap icons (SDK 1.6.0+).
/// </summary>
public sealed record TerrainGridSnapshot(
    string AreaId,
    TerrainInfo Info,
    byte[] Layer0WalkabilityBytes,
    byte[]? Layer1WalkabilityBytes,
    IReadOnlyList<MinimapIconInfo> MinimapIcons)
{
    /// <summary>
    /// Reads the 4-bit walkability nibble (<c>0..15</c>; <c>0</c> = impassable, <c>&gt; 0</c> = walkable/clearance)
    /// at cell coordinates <c>(cellX, cellY)</c> from the selected layer (<c>0</c> = ground, <c>1</c> = projectile/fly).
    /// </summary>
    public byte GetWalkabilityNibble(int cellX, int cellY, int layer = 0)
    {
        byte[]? data = layer == 1 ? Layer1WalkabilityBytes : Layer0WalkabilityBytes;
        if (data is null || cellX < 0 || cellY < 0 || cellX >= Info.Width || cellY >= Info.Height || Info.RowStrideBytes <= 0)
        {
            return 0;
        }

        int byteIndex = (cellY * Info.RowStrideBytes) + (cellX >> 1);
        if ((uint)byteIndex >= (uint)data.Length)
        {
            return 0;
        }

        byte packed = data[byteIndex];
        return (byte)((cellX & 1) == 0 ? (packed & 0x0F) : ((packed >> 4) & 0x0F));
    }
}

/// <summary>
/// Exposes the active area's terrain walkability grid, height queries, and world minimap icons (SDK 1.6.0+).
/// </summary>
public interface ITerrainService
{
    /// <summary>Reads dimensions and tile hash of the current area's terrain grid, or <c>null</c> outside an area.</summary>
    TerrainInfo? GetTerrainInfo();

    /// <summary>Reads a full walkability grid snapshot (plus optional projectile layer and minimap icons).</summary>
    TerrainGridSnapshot? GetTerrainGrid(bool includeMinimapIcons = true, bool includeProjectileLayer = false);

    /// <summary>Reads the 4-bit walkability value (<c>0..15</c>) at grid cell <c>(gridX, gridY)</c> for <paramref name="layer"/> (<c>0</c>=ground, <c>1</c>=fly).</summary>
    byte GetWalkability(int gridX, int gridY, int layer = 0);

    /// <summary>Queries terrain elevation at grid or world coordinates.</summary>
    bool TryGetHeight(float x, float y, out float height, bool isGridCoords = true);

    /// <summary>Enumerates all live minimap icons in the current area.</summary>
    IReadOnlyList<MinimapIconInfo> GetMinimapIcons();
}

// ── Passive Skill Tree & Atlas Passive Tree ───────────────────────────────────────────────────

/// <summary>
/// Summary of allocated counts, unspent points, and character/atlas preset metadata matching <c>nm_passive_tree_state_t</c> (SDK 1.6.0+).
/// </summary>
public sealed record PassiveTreeStateInfo(
    bool IsAtlasTree,
    int AllocatedCount,
    int ClusterCount,
    int UnspentPoints,
    int UnspentAscendancyPoints,
    int RefundPoints,
    int AscendancyTotal,
    int AscendancyAllocated,
    int AtlasPresetIndex,
    byte ClassId,
    byte AscendancyId,
    int Level);

/// <summary>
/// Snapshot of allocated passive or atlas skill node ids and point summaries (SDK 1.6.0+).
/// </summary>
public sealed record AllocatedPassivesSnapshot(
    bool IsAtlasTree,
    PassiveTreeStateInfo State,
    IReadOnlyList<ushort> AllocatedNodeIds);

/// <summary>
/// Inspects allocated character passives, cluster jewel nodes, and atlas passive tree nodes, and controls tree search highlighting (SDK 1.6.0+).
/// </summary>
public interface IPassiveTreeService
{
    /// <summary>Reads summary counts and unspent points for the character (<c>false</c>) or Atlas (<c>true</c>) passive tree.</summary>
    PassiveTreeStateInfo? GetTreeState(bool atlasTree = false);

    /// <summary>Reads all allocated node ids and summary state for the character or Atlas passive tree.</summary>
    AllocatedPassivesSnapshot GetAllocatedPassives(bool atlasTree = false, bool includeClusters = true);

    /// <summary>Returns <c>true</c> if <paramref name="nodeId"/> is allocated on the specified tree.</summary>
    bool IsNodeAllocated(ushort nodeId, bool atlasTree = false);

    /// <summary>Sets the in-game passive or Atlas tree search box text to highlight matching nodes.</summary>
    bool SetSearchText(string query, bool atlasTree = false);
}

// ── Read-Only Stock Packet & Ruleset Observers ────────────────────────────────────────────────

/// <summary>Direction of an observed stock game packet (SDK 1.6.0+).</summary>
public enum PacketDirection
{
    /// <summary>Server-to-client packet.</summary>
    ServerToClient = 0,

    /// <summary>Client-to-server packet.</summary>
    ClientToServer = 1,
}

/// <summary>Observer subscription mask matching <c>nm_packet_observer_flags_t</c> (SDK 1.6.0+).</summary>
[Flags]
public enum PacketObserverFlags : uint
{
    /// <summary>No packet streams.</summary>
    None = 0u,

    /// <summary>Observe raw S→C packets.</summary>
    ServerToClientRaw = 1u << 0,

    /// <summary>Observe raw C→S packets.</summary>
    ClientToServerRaw = 1u << 1,

    /// <summary>Observe S→C <c>0x02C9</c> ruleset updates.</summary>
    ServerToClientRuleset = 1u << 2,

    /// <summary>Observe C→S <c>0x02CA</c> ruleset events.</summary>
    ClientToServerRuleset = 1u << 3,

    /// <summary>Observe all stock packet and ruleset streams.</summary>
    All = 0x0Fu,
}

/// <summary>
/// Read-only payload delivered to a stock packet or ruleset observer (SDK 1.6.0+).
/// </summary>
/// <param name="Direction">Packet direction (S→C or C→S).</param>
/// <param name="Opcode">16-bit packet opcode.</param>
/// <param name="RulesetId">Non-null ruleset identifier for <c>0x02C9</c>/<c>0x02CA</c> ruleset streams; otherwise <c>null</c>.</param>
/// <param name="Payload">Read-only copy of the observed packet payload bytes.</param>
public sealed record ObservedPacketEventArgs(
    PacketDirection Direction,
    ushort Opcode,
    uint? RulesetId,
    ReadOnlyMemory<byte> Payload);

/// <summary>
/// Provides strictly read-only observation of stock S→C and C→S game packets and <c>0x02C9</c>/<c>0x02CA</c> ruleset updates (SDK 1.6.0+).
/// </summary>
public interface IPacketObserverService
{
    /// <summary>Subscribes a read-only observer for the packet streams selected by <paramref name="flags"/>.</summary>
    IDisposable ObservePackets(PacketObserverFlags flags, Action<ObservedPacketEventArgs> callback);

    /// <summary>Subscribes a read-only observer for S→C packets, optionally filtered to a single <paramref name="opcodeFilter"/>.</summary>
    IDisposable ObserveServerPackets(ushort? opcodeFilter, Action<ObservedPacketEventArgs> callback);

    /// <summary>Subscribes a read-only observer for C→S packets, optionally filtered to a single <paramref name="opcodeFilter"/>.</summary>
    IDisposable ObserveClientPackets(ushort? opcodeFilter, Action<ObservedPacketEventArgs> callback);

    /// <summary>Subscribes a read-only observer for <c>0x02C9</c>/<c>0x02CA</c> ruleset packets, optionally filtered by <paramref name="rulesetIdFilter"/>.</summary>
    IDisposable ObserveRulesetPackets(byte? rulesetIdFilter, Action<ObservedPacketEventArgs> callback, bool includeClientToServer = false);
}

// ── Null Fallbacks for Backward Compatibility ─────────────────────────────────────────────────

internal sealed class NullBuffsService : IBuffsService
{
    public static readonly NullBuffsService Instance = new();
    public IReadOnlyList<ActiveBuffInfo> GetBuffs(uint entityId = 0) => [];
    public bool HasBuff(string buffId, uint entityId = 0) => false;
    public event Action<BuffChangedEventArgs>? BuffAdded { add { } remove { } }
    public event Action<BuffChangedEventArgs>? BuffRemoved { add { } remove { } }
}

internal sealed class NullPlayerService : IPlayerService
{
    public static readonly NullPlayerService Instance = new();
    public PlayerIdentityInfo? GetIdentity(uint entityId = 0) => null;
    public ActorStateInfo? GetActorState(uint entityId = 0) => null;
    public ActorSkillsSnapshot? GetActorSkills(uint entityId = 0) => null;
    public IReadOnlyList<ActorSkillInfo> GetSkills(uint entityId = 0) => [];
    public IReadOnlyList<DeployedObjectInfo> GetDeployedObjects(uint entityId = 0) => [];
    public event Action<PlayerDiedEventArgs>? PlayerDied { add { } remove { } }
    public event Action<PlayerRespawnedEventArgs>? PlayerRespawned { add { } remove { } }
    public event Action<PlayerLevelUpEventArgs>? LevelUp { add { } remove { } }
}

internal sealed class NullTerrainService : ITerrainService
{
    public static readonly NullTerrainService Instance = new();
    public TerrainInfo? GetTerrainInfo() => null;
    public TerrainGridSnapshot? GetTerrainGrid(bool includeMinimapIcons = true, bool includeProjectileLayer = false) => null;
    public byte GetWalkability(int gridX, int gridY, int layer = 0) => 0;
    public bool TryGetHeight(float x, float y, out float height, bool isGridCoords = true) { height = 0f; return false; }
    public IReadOnlyList<MinimapIconInfo> GetMinimapIcons() => [];
}

internal sealed class NullPassiveTreeService : IPassiveTreeService
{
    public static readonly NullPassiveTreeService Instance = new();
    public PassiveTreeStateInfo? GetTreeState(bool atlasTree = false) => null;
    public AllocatedPassivesSnapshot GetAllocatedPassives(bool atlasTree = false, bool includeClusters = true) =>
        new(atlasTree, new PassiveTreeStateInfo(atlasTree, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0), []);
    public bool IsNodeAllocated(ushort nodeId, bool atlasTree = false) => false;
    public bool SetSearchText(string query, bool atlasTree = false) => false;
}

internal sealed class NullPacketObserverService : IPacketObserverService
{
    public static readonly NullPacketObserverService Instance = new();
    private sealed class Noop : IDisposable { public static readonly Noop Shared = new(); public void Dispose() { } }
    public IDisposable ObservePackets(PacketObserverFlags flags, Action<ObservedPacketEventArgs> callback) => Noop.Shared;
    public IDisposable ObserveServerPackets(ushort? opcodeFilter, Action<ObservedPacketEventArgs> callback) => Noop.Shared;
    public IDisposable ObserveClientPackets(ushort? opcodeFilter, Action<ObservedPacketEventArgs> callback) => Noop.Shared;
    public IDisposable ObserveRulesetPackets(byte? rulesetIdFilter, Action<ObservedPacketEventArgs> callback, bool includeClientToServer = false) => Noop.Shared;
}
