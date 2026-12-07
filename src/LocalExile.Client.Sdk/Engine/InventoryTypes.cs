namespace LocalExile.Client.Sdk.Engine;

/// <summary>
/// Stash container mode matching <c>nm_stash_tab_info_t.stash_mode</c> (SDK 1.6.0+).
/// </summary>
public enum StashMode : uint
{
    /// <summary>Personal character/league stash.</summary>
    Personal = 0,

    /// <summary>Guild stash.</summary>
    Guild = 1,

    /// <summary>Trade / merchant stash.</summary>
    Trade = 2,
}

/// <summary>
/// Header metadata and grid dimensions for an active client inventory (SDK 1.6.0+).
/// </summary>
/// <param name="InventoryId">Inventory identifier (e.g. <c>1</c> = MainInventory, <c>12</c> = Cursor, stash tab ids).</param>
/// <param name="InventoryType">Engine inventory type code (<c>items.inventory.inv_type</c>).</param>
/// <param name="Width">Grid width in columns.</param>
/// <param name="Height">Grid height in rows.</param>
/// <param name="ItemCount">Number of items currently stored in this inventory.</param>
public sealed record InventoryInfo(
    uint InventoryId,
    uint InventoryType,
    int Width,
    int Height,
    int ItemCount);

/// <summary>
/// Snapshot of an inventory's dimensions and all items currently inside it (SDK 1.6.0+).
/// </summary>
/// <param name="InventoryId">Inventory identifier.</param>
/// <param name="Width">Grid width in columns.</param>
/// <param name="Height">Grid height in rows.</param>
/// <param name="Items">Items currently present in this inventory.</param>
public sealed record InventorySnapshot(
    uint InventoryId,
    int Width,
    int Height,
    IReadOnlyList<HoveredItemInfo> Items)
{
    /// <summary>Engine inventory type code (<c>items.inventory.inv_type</c>).</summary>
    public uint InventoryType { get; init; }
}

/// <summary>
/// Item influence bitmask matching <c>nm_item_details_t.influences_mask</c> (SDK 1.6.0+).
/// </summary>
[Flags]
public enum ItemInfluenceFlags : byte
{
    /// <summary>No influences.</summary>
    None = 0,

    /// <summary>Shaper influence (bit 0).</summary>
    Shaper = 1 << 0,

    /// <summary>Elder influence (bit 1).</summary>
    Elder = 1 << 1,

    /// <summary>Crusader influence (bit 2).</summary>
    Crusader = 1 << 2,

    /// <summary>Redeemer influence (bit 3).</summary>
    Redeemer = 1 << 3,

    /// <summary>Hunter influence (bit 4).</summary>
    Hunter = 1 << 4,

    /// <summary>Warlord influence (bit 5).</summary>
    Warlord = 1 << 5,

    /// <summary>Searing Exarch eldritch influence (bit 6).</summary>
    SearingExarch = 1 << 6,

    /// <summary>Eater of Worlds eldritch influence (bit 7).</summary>
    EaterOfWorlds = 1 << 7,
}

/// <summary>
/// Helper utilities for <see cref="ItemInfluenceFlags"/> (SDK 1.6.0+).
/// </summary>
public static class ItemInfluenceHelper
{
    /// <summary>Converts an <see cref="ItemInfluenceFlags"/> bitmask into canonical influence names.</summary>
    public static IReadOnlyList<string> ToNames(ItemInfluenceFlags flags)
    {
        if (flags == ItemInfluenceFlags.None)
        {
            return [];
        }

        var list = new List<string>(4);
        if ((flags & ItemInfluenceFlags.Shaper) != 0) list.Add("Shaper");
        if ((flags & ItemInfluenceFlags.Elder) != 0) list.Add("Elder");
        if ((flags & ItemInfluenceFlags.Crusader) != 0) list.Add("Crusader");
        if ((flags & ItemInfluenceFlags.Redeemer) != 0) list.Add("Redeemer");
        if ((flags & ItemInfluenceFlags.Hunter) != 0) list.Add("Hunter");
        if ((flags & ItemInfluenceFlags.Warlord) != 0) list.Add("Warlord");
        if ((flags & ItemInfluenceFlags.SearingExarch) != 0) list.Add("SearingExarch");
        if ((flags & ItemInfluenceFlags.EaterOfWorlds) != 0) list.Add("EaterOfWorlds");
        return list;
    }
}

/// <summary>
/// Fast enriched item metadata matching <c>nm_item_extra_t</c> (SDK 1.6.0+).
/// </summary>
public sealed record ItemExtraInfo(
    int Quality,
    uint RequiredLevel,
    int SocketCount,
    uint BaseHash32,
    bool IsAccountBound,
    bool IsCorrupted,
    ItemInfluenceFlags Influences,
    bool HasQuality,
    bool HasSockets,
    bool IsMirrored,
    bool IsSplit,
    bool IsSynthesised,
    bool IsFoil);

/// <summary>
/// Category of an item or monster modifier record matching <c>nm_item_mod_kind_t</c> (SDK 1.6.0+).
/// </summary>
public enum ItemModKind
{
    /// <summary>Implicit modifier.</summary>
    Implicit = 0,

    /// <summary>Explicit modifier (including crafted/fractured).</summary>
    Explicit = 1,

    /// <summary>Enchantment modifier.</summary>
    Enchant = 2,

    /// <summary>Scourge / crucible / corruption-implicit extra modifier.</summary>
    Scourge = 3,

    /// <summary>Hidden / internal modifier.</summary>
    Hidden = 4,
}

/// <summary>
/// Filter mask for querying modifier categories matching <c>nm_item_mod_mask_t</c> (SDK 1.6.0+).
/// </summary>
[Flags]
public enum ItemModKindMask : uint
{
    /// <summary>All modifier categories.</summary>
    All = 0u,

    /// <summary>Implicit modifiers.</summary>
    Implicit = 1u << 0,

    /// <summary>Explicit modifiers.</summary>
    Explicit = 1u << 1,

    /// <summary>Enchant modifiers.</summary>
    Enchant = 1u << 2,

    /// <summary>Scourge modifiers.</summary>
    Scourge = 1u << 3,

    /// <summary>Hidden modifiers.</summary>
    Hidden = 1u << 4,
}

/// <summary>
/// Individual modifier record rolled on an item or monster matching <c>nm_item_mod_t</c> (SDK 1.6.0+).
/// </summary>
/// <param name="Kind">Modifier category (implicit, explicit, enchant, scourge, hidden).</param>
/// <param name="Id">Canonical <c>Mods.Id</c> string.</param>
/// <param name="Name">Localized affix name (e.g. <c>Tyrannical</c>, <c>of the Rainbow</c>).</param>
/// <param name="Domain">Modifier domain code (<c>9</c> = Crafted).</param>
/// <param name="GenerationType">Generation type (<c>1</c>=Prefix, <c>2</c>=Suffix, <c>3</c>=Unique, <c>5</c>=Corrupted, <c>10</c>=Enchant, <c>0x1c</c>=Exarch, <c>0x1d</c>=Eater).</param>
/// <param name="Hash32">32-bit MurmurHash2 identifier.</param>
/// <param name="Hash16">16-bit mod hash.</param>
/// <param name="IsCrafted"><c>true</c> when <paramref name="Domain"/> == 9 (bench-crafted).</param>
/// <param name="IsFractured"><c>true</c> for fractured explicit modifiers.</param>
/// <param name="Values">Rolled integer stat values for this modifier.</param>
public sealed record ItemModInfo(
    ItemModKind Kind,
    string Id,
    string Name,
    int Domain,
    int GenerationType,
    uint Hash32,
    ushort Hash16,
    bool IsCrafted,
    bool IsFractured,
    IReadOnlyList<int> Values);

/// <summary>
/// Socket color code matching <c>nm_item_sockets_t.colors</c> (SDK 1.6.0+).
/// </summary>
public enum ItemSocketColor : byte
{
    /// <summary>Empty or unknown socket color.</summary>
    Unknown = 0,

    /// <summary>Strength (Red) socket.</summary>
    Red = 1,

    /// <summary>Dexterity (Green) socket.</summary>
    Green = 2,

    /// <summary>Intelligence (Blue) socket.</summary>
    Blue = 3,

    /// <summary>White (any color) socket.</summary>
    White = 4,

    /// <summary>Abyssal jewel socket.</summary>
    Abyss = 5,

    /// <summary>Delve / Resonator socket.</summary>
    Delve = 6,
}

/// <summary>
/// Single socket entry on an item including its link group index and optional socketed gem (SDK 1.6.0+).
/// </summary>
/// <param name="Index">Zero-based socket index (<c>0..5</c>).</param>
/// <param name="Group">Zero-based link group index (sockets with the same group are linked).</param>
/// <param name="Color">Socket color.</param>
/// <param name="SocketedGemEntityHandle">Native <c>Entity*</c> handle of the socketed gem, or <see cref="nint.Zero"/> if empty.</param>
/// <param name="Gem">Optional inspected details for the socketed gem when available.</param>
public sealed record ItemSocketInfo(
    int Index,
    int Group,
    ItemSocketColor Color,
    nint SocketedGemEntityHandle = 0,
    ItemDetails? Gem = null)
{
    /// <summary>Canonical short/display color name (<c>"R"</c>, <c>"G"</c>, <c>"B"</c>, <c>"W"</c>, <c>"A"</c>, <c>"D"</c>).</summary>
    public string ColorCode => Color switch
    {
        ItemSocketColor.Red => "R",
        ItemSocketColor.Green => "G",
        ItemSocketColor.Blue => "B",
        ItemSocketColor.White => "W",
        ItemSocketColor.Abyss => "A",
        ItemSocketColor.Delve => "D",
        _ => "?",
    };
}

/// <summary>
/// Complete socket layout for an item matching <c>nm_item_sockets_t</c> (SDK 1.6.0+).
/// </summary>
/// <param name="SocketCount">Number of sockets (<c>0..6</c>).</param>
/// <param name="LinkGroups">Size of each contiguous linked socket group.</param>
/// <param name="Sockets">Ordered per-socket color, link group, and socketed gem details.</param>
/// <param name="HasHiddenSockets"><c>true</c> if the item carries hidden sockets (<c>Sockets+0x78</c>).</param>
public sealed record ItemSocketsInfo(
    int SocketCount,
    IReadOnlyList<int> LinkGroups,
    IReadOnlyList<ItemSocketInfo> Sockets,
    bool HasHiddenSockets = false)
{
    /// <summary>Empty socket layout for items without sockets.</summary>
    public static ItemSocketsInfo Empty { get; } = new(0, [], [], false);

    /// <summary>Largest contiguous linked socket count (e.g. 6 for a 6-link).</summary>
    public int MaxLinkCount => LinkGroups.Count == 0 ? 0 : LinkGroups.Max();
}

/// <summary>
/// Component presence bitmask matching <c>nm_item_details_has_flags_t</c> (SDK 1.6.0+).
/// </summary>
[Flags]
public enum ItemDetailsComponentFlags : byte
{
    /// <summary>No specialized item components.</summary>
    None = 0,

    /// <summary>Item has <c>ModsComponent</c>.</summary>
    Mods = 1 << 0,

    /// <summary>Item has <c>SocketsComponent</c>.</summary>
    Sockets = 1 << 1,

    /// <summary>Item has <c>QualityComponent</c>.</summary>
    Quality = 1 << 2,

    /// <summary>Item has <c>SkillGemComponent</c>.</summary>
    Gem = 1 << 3,

    /// <summary>Item has <c>MapComponent</c>.</summary>
    Map = 1 << 4,

    /// <summary>Item has <c>ArmourComponent</c>.</summary>
    Armour = 1 << 5,

    /// <summary>Item has <c>WeaponComponent</c>.</summary>
    Weapon = 1 << 6,

    /// <summary>Item has <c>ChargesComponent</c> (flask/tincture).</summary>
    Charges = 1 << 7,
}

/// <summary>
/// Comprehensive deep inspection snapshot of an item entity including modifiers, rolls, sockets, links,
/// socketed gems, quality, requirements, influences, defences, weapon damage, flask charges, and map/gem stats (SDK 1.6.0+).
/// </summary>
public sealed record ItemDetails
{
    /// <summary>Native <c>Entity*</c> handle for the item.</summary>
    public nint EntityHandle { get; init; }

    /// <summary>Item identifier within its inventory (when queried from an inventory).</summary>
    public uint ItemId { get; init; }

    /// <summary>Owning inventory identifier (when queried from an inventory).</summary>
    public uint InventoryId { get; init; }

    /// <summary>Top-left X cell coordinate inside its inventory.</summary>
    public int GridX { get; init; }

    /// <summary>Top-left Y cell coordinate inside its inventory.</summary>
    public int GridY { get; init; }

    /// <summary>Item width in grid cells.</summary>
    public int Width { get; init; } = 1;

    /// <summary>Item height in grid cells.</summary>
    public int Height { get; init; } = 1;

    /// <summary>Canonical <c>BaseItemTypes</c> metadata path.</summary>
    public string MetadataPath { get; init; } = string.Empty;

    /// <summary>Localized base item display name.</summary>
    public string BaseName { get; init; } = string.Empty;

    /// <summary>Rare/unique/custom item name (empty for normal/unidentified items).</summary>
    public string ItemName { get; init; } = string.Empty;

    /// <summary>Current stack count.</summary>
    public uint StackSize { get; init; } = 1;

    /// <summary>Maximum stack count.</summary>
    public uint MaxStackSize { get; init; } = 1;

    /// <summary>Item rarity tier.</summary>
    public ItemRarity Rarity { get; init; }

    /// <summary>Item level.</summary>
    public int ItemLevel { get; init; }

    /// <summary>Required character level to equip/use.</summary>
    public int RequiredLevel { get; init; }

    /// <summary>Item quality percentage (e.g. 20).</summary>
    public int Quality { get; init; }

    /// <summary>Whether the item is identified.</summary>
    public bool IsIdentified { get; init; }

    /// <summary>Whether the item is corrupted.</summary>
    public bool IsCorrupted { get; init; }

    /// <summary>Whether the item is account-bound.</summary>
    public bool IsAccountBound { get; init; }

    /// <summary>Whether the item is mirrored.</summary>
    public bool IsMirrored { get; init; }

    /// <summary>Whether the item has the Split tag.</summary>
    public bool IsSplit { get; init; }

    /// <summary>Whether the item is Synthesised.</summary>
    public bool IsSynthesised { get; init; }

    /// <summary>Whether the item has one or more fractured modifiers.</summary>
    public bool IsFractured { get; init; }

    /// <summary>Number of fractured modifiers on the item.</summary>
    public int FracturedModCount { get; init; }

    /// <summary>Whether the item is a Reliquary Foil item.</summary>
    public bool IsFoil { get; init; }

    /// <summary>Whether the item is flagged as unusable by the current character.</summary>
    public bool CannotUse { get; init; }

    /// <summary>Bitmask of item influences (Shaper/Elder/Conquerors/Eldritch).</summary>
    public ItemInfluenceFlags Influences { get; init; }

    /// <summary>Canonical names of active influences on this item.</summary>
    public IReadOnlyList<string> InfluenceNames => ItemInfluenceHelper.ToNames(Influences);

    /// <summary>Bitmask of specialized item components present on this entity.</summary>
    public ItemDetailsComponentFlags ComponentFlags { get; init; }

    /// <summary>32-bit MurmurHash2 of the item's <c>BaseItemTypes</c> row.</summary>
    public uint BaseHash32 { get; init; }

    /// <summary>Implicit modifiers.</summary>
    public IReadOnlyList<ItemModInfo> ImplicitMods { get; init; } = [];

    /// <summary>Non-crafted, non-fractured explicit modifiers.</summary>
    public IReadOnlyList<ItemModInfo> ExplicitMods { get; init; } = [];

    /// <summary>Bench-crafted modifiers (<c>Domain == 9</c>).</summary>
    public IReadOnlyList<ItemModInfo> CraftedMods { get; init; } = [];

    /// <summary>Fractured explicit modifiers.</summary>
    public IReadOnlyList<ItemModInfo> FracturedMods { get; init; } = [];

    /// <summary>Enchantment modifiers.</summary>
    public IReadOnlyList<ItemModInfo> EnchantMods { get; init; } = [];

    /// <summary>Scourge / extra modifiers.</summary>
    public IReadOnlyList<ItemModInfo> ScourgeMods { get; init; } = [];

    /// <summary>Hidden modifiers.</summary>
    public IReadOnlyList<ItemModInfo> HiddenMods { get; init; } = [];

    /// <summary>Socket colors, links, and socketed gems.</summary>
    public ItemSocketsInfo Sockets { get; init; } = ItemSocketsInfo.Empty;

    /// <summary>Skill gem level (0 for non-gems).</summary>
    public int GemLevel { get; init; }

    /// <summary>Skill gem max natural level (0 for non-gems).</summary>
    public int GemMaxLevel { get; init; }

    /// <summary>Skill gem accumulated experience (0 for non-gems).</summary>
    public uint GemExperience { get; init; }

    /// <summary>Skill gem component flags (<c>SkillGem+0x10</c>).</summary>
    public byte GemFlags { get; init; }

    /// <summary>Map tier (0 for non-maps).</summary>
    public int MapTier { get; init; }

    /// <summary>Total armour defence value.</summary>
    public int Armour { get; init; }

    /// <summary>Total evasion rating defence value.</summary>
    public int Evasion { get; init; }

    /// <summary>Total energy shield defence value.</summary>
    public int EnergyShield { get; init; }

    /// <summary>Total ward defence value.</summary>
    public int Ward { get; init; }

    /// <summary>Shield block chance percentage.</summary>
    public int BlockChance { get; init; }

    /// <summary>Minimum physical weapon damage.</summary>
    public int PhysicalDamageMin { get; init; }

    /// <summary>Maximum physical weapon damage.</summary>
    public int PhysicalDamageMax { get; init; }

    /// <summary>Minimum fire weapon damage.</summary>
    public int FireDamageMin { get; init; }

    /// <summary>Maximum fire weapon damage.</summary>
    public int FireDamageMax { get; init; }

    /// <summary>Minimum cold weapon damage.</summary>
    public int ColdDamageMin { get; init; }

    /// <summary>Maximum cold weapon damage.</summary>
    public int ColdDamageMax { get; init; }

    /// <summary>Minimum lightning weapon damage.</summary>
    public int LightningDamageMin { get; init; }

    /// <summary>Maximum lightning weapon damage.</summary>
    public int LightningDamageMax { get; init; }

    /// <summary>Minimum chaos weapon damage.</summary>
    public int ChaosDamageMin { get; init; }

    /// <summary>Maximum chaos weapon damage.</summary>
    public int ChaosDamageMax { get; init; }

    /// <summary>Weapon attack time in milliseconds.</summary>
    public int AttackTimeMs { get; init; }

    /// <summary>Weapon attacks per second (<c>1000 / AttackTimeMs</c>, or <c>0</c> if non-weapon).</summary>
    public float AttacksPerSecond => AttackTimeMs > 0 ? 1000f / AttackTimeMs : 0f;

    /// <summary>Weapon critical strike chance in basis points (e.g. <c>500</c> = <c>5.00%</c>).</summary>
    public int CriticalStrikeChanceBasisPoints { get; init; }

    /// <summary>Weapon critical strike chance percentage (e.g. <c>5.0f</c> = 5%).</summary>
    public float CriticalStrikeChance => CriticalStrikeChanceBasisPoints / 100f;

    /// <summary>Weapon melee strike range.</summary>
    public int WeaponRange { get; init; }

    /// <summary>Current flask/item charges.</summary>
    public int CurrentCharges { get; init; }

    /// <summary>Maximum flask/item charges.</summary>
    public int MaxCharges { get; init; }

    /// <summary>Charges consumed per use.</summary>
    public int ChargesPerUse { get; init; }

    /// <summary>Memory strands count (<c>Mods+0x2db</c>).</summary>
    public uint MemoryStrands { get; init; }
}

/// <summary>
/// Server-configured stash tab affinity mapping entry (SDK 1.6.0+).
/// </summary>
/// <param name="TabIndex">Target stash tab server index.</param>
/// <param name="AffinityId">Stock affinity category identifier.</param>
public readonly record struct StashAffinityEntry(int TabIndex, byte AffinityId);

/// <summary>
/// Inspects client inventories, stash tab metadata, stash tab switching, and deep item properties
/// including modifiers, rolls, sockets, links, gems, defences, and weapon stats (SDK 1.6.0+).
/// </summary>
public interface IInventoryService
{
    /// <summary>Reads header metadata and grid dimensions for <paramref name="inventoryId"/>, or <c>null</c> if unavailable.</summary>
    InventoryInfo? GetInventoryInfo(uint inventoryId);

    /// <summary>Reads a full snapshot (dimensions + items) of <paramref name="inventoryId"/>, or <c>null</c> if unavailable.</summary>
    InventorySnapshot? GetInventory(uint inventoryId);

    /// <summary>Enumerates all items currently inside <paramref name="inventoryId"/>.</summary>
    IReadOnlyList<HoveredItemInfo> GetInventoryItems(uint inventoryId);

    /// <summary>Reads fast enriched metadata (quality, req level, influences, socket count, flags) for an item entity pointer.</summary>
    ItemExtraInfo? GetItemExtra(nint itemEntityHandle);

    /// <summary>Reads full deep inspection details (mods, rolls, sockets, gems, defences, weapon/map/gem stats) for an item entity pointer.</summary>
    ItemDetails? GetItemDetails(nint itemEntityHandle);

    /// <summary>Reads full deep inspection details for an item identified by <paramref name="inventoryId"/> and <paramref name="itemId"/>.</summary>
    ItemDetails? GetItemDetails(uint inventoryId, uint itemId);

    /// <summary>Enumerates modifiers on an item entity pointer, optionally filtered by <paramref name="mask"/>.</summary>
    IReadOnlyList<ItemModInfo> GetItemMods(nint itemEntityHandle, ItemModKindMask mask = ItemModKindMask.All);

    /// <summary>Reads socket colors, link groups, and socketed gem entity handles for an item entity pointer.</summary>
    ItemSocketsInfo? GetItemSockets(nint itemEntityHandle);

    /// <summary>Enumerates stash tabs for the specified <paramref name="mode"/>.</summary>
    IReadOnlyList<StashTabInfo> GetStashTabs(StashMode mode = StashMode.Personal);

    /// <summary>Enumerates personal stash tabs, optionally appending guild stash tabs when <paramref name="includeGuild"/> is <c>true</c>.</summary>
    IReadOnlyList<StashTabInfo> GetStashTabs(bool includeGuild);

    /// <summary>Switches the active stash panel to <paramref name="tabIndex"/>.</summary>
    bool SelectStashTab(int tabIndex, StashMode mode = StashMode.Personal);

    /// <summary>Switches the active stash panel to <paramref name="tabIndex"/> (personal or guild).</summary>
    bool SelectStashTab(int tabIndex, bool isGuild) => SelectStashTab(tabIndex, isGuild ? StashMode.Guild : StashMode.Personal);

    /// <summary>Enumerates all configured stock stash tab affinities for <paramref name="mode"/>.</summary>
    IReadOnlyList<StashAffinityEntry> GetStashAffinities(StashMode mode = StashMode.Personal);
}

internal sealed class NullInventoryService : IInventoryService
{
    public static readonly NullInventoryService Instance = new();
    public InventoryInfo? GetInventoryInfo(uint inventoryId) => null;
    public InventorySnapshot? GetInventory(uint inventoryId) => null;
    public IReadOnlyList<HoveredItemInfo> GetInventoryItems(uint inventoryId) => [];
    public ItemExtraInfo? GetItemExtra(nint itemEntityHandle) => null;
    public ItemDetails? GetItemDetails(nint itemEntityHandle) => null;
    public ItemDetails? GetItemDetails(uint inventoryId, uint itemId) => null;
    public IReadOnlyList<ItemModInfo> GetItemMods(nint itemEntityHandle, ItemModKindMask mask = ItemModKindMask.All) => [];
    public ItemSocketsInfo? GetItemSockets(nint itemEntityHandle) => null;
    public IReadOnlyList<StashTabInfo> GetStashTabs(StashMode mode = StashMode.Personal) => [];
    public IReadOnlyList<StashTabInfo> GetStashTabs(bool includeGuild) => [];
    public bool SelectStashTab(int tabIndex, StashMode mode = StashMode.Personal) => false;
    public IReadOnlyList<StashAffinityEntry> GetStashAffinities(StashMode mode = StashMode.Personal) => [];
}
