namespace LocalExile.Client.Sdk.Engine;

/// <summary>
/// Active top-level screen state derived from PoE 3.29's <c>StateStack</c>.
/// </summary>
public enum PreGameScreen
{
    /// <summary>Screen state could not be determined or client is still booting.</summary>
    Unknown = 0,

    /// <summary>Login screen (<c>LoginState</c>).</summary>
    Login = 1,

    /// <summary>Character selection screen (<c>SelectCharacterState</c>).</summary>
    SelectCharacter = 2,

    /// <summary>Character creation screen (<c>CreateCharacterState</c> with league overlay closed).</summary>
    CreateCharacter = 3,

    /// <summary>League selection modal overlay (<c>CreateCharacterState</c> with visible <c>LeagueOverlay</c>).</summary>
    LeagueOverlay = 4,

    /// <summary>Active gameplay instance (<c>InGameState</c>).</summary>
    InGame = 5,
}

/// <summary>
/// Bit-flag enumeration of stock in-game UI panels tracked by <see cref="IScreensService"/>.
/// </summary>
[Flags]
public enum GamePanel
{
    /// <summary>No tracked panel open.</summary>
    None = 0,

    /// <summary>Primary in-game HUD (<c>InGameUI</c>).</summary>
    Hud = 1 << 0,

    /// <summary>Character inventory panel (<c>InventoryPanel</c>, Inventory tab active).</summary>
    Inventory = 1 << 1,

    /// <summary>Personal, guild, or trade stash panel (<c>StashPanel</c> / <c>GuildStashPanel</c>).</summary>
    Stash = 1 << 2,

    /// <summary>Map stash tab page (<c>MapStashPage</c>, active when a Map tab is selected).</summary>
    MapStash = 1 << 3,

    /// <summary>Blight stash tab page (<c>BlightStashPage</c>, active when a Blight tab is selected).</summary>
    BlightStash = 1 << 4,

    /// <summary>Passive skill tree panel (<c>PassiveShellPC</c>).</summary>
    PassiveTree = 1 << 5,

    /// <summary>NPC vendor buy/sell window (<c>VendorBuyWindow</c> / <c>VendorSellWindow</c>).</summary>
    Vendor = 1 << 6,

    /// <summary>Atlas passive skill tree panel (<c>AtlasPassiveShellPC</c>).</summary>
    AtlasPassiveTree = 1 << 7,

    /// <summary>NPC dialogue window (<c>NPCDialogueWindow</c>).</summary>
    NpcDialogue = 1 << 8,

    /// <summary>Player-to-player trade window (<c>PlayerTradeWindow</c>).</summary>
    PlayerTrade = 1 << 9,

    /// <summary>Pause / Escape menu overlay (<c>EscapeMenu</c> in <c>EscapeState</c>) (SDK 1.6.0+).</summary>
    EscapeMenu = 1 << 10,

    /// <summary>Resurrect / death overlay screen (<c>InGameUI+0xb78</c>) (SDK 1.6.0+).</summary>
    DeathScreen = 1 << 11,

    /// <summary>Character sheet / stats panel (<c>InGameUI+0x670</c>) (SDK 1.6.0+).</summary>
    CharacterSheet = 1 << 12,

    /// <summary>Hideout map device panel (<c>InGameUI+0x908</c>) (SDK 1.6.0+).</summary>
    MapDevice = 1 << 13,

    /// <summary>Hideout crafting bench panel (<c>InGameUI+0x880</c>) (SDK 1.6.0+).</summary>
    CraftingBench = 1 << 14,

    /// <summary>Asynchronous trade market / merchant panel (<c>InGameUI+0xb50</c>) (SDK 1.6.0+).</summary>
    TradeMarket = 1 << 15,

    /// <summary>Currency exchange panel (<c>InGameUI+0xa78</c>) (SDK 1.6.0+).</summary>
    CurrencyExchange = 1 << 16,

    /// <summary>NPC vendor purchase window (<c>InGameUI+0x7b8</c>) (SDK 1.6.0+).</summary>
    VendorBuy = 1 << 17,

    /// <summary>NPC vendor sell window (<c>InGameUI+0x7c8</c>) (SDK 1.6.0+).</summary>
    VendorSell = 1 << 18,

    /// <summary>Inventory cosmetics tab (<c>InventoryPanel+0x520</c>) (SDK 1.6.0+).</summary>
    Cosmetics = 1 << 19,

    /// <summary>Corner/overlay minimap control (<c>InGameUI+0x6e0</c>) (SDK 1.6.0+).</summary>
    Minimap = 1 << 20,

    /// <summary>Left-side panel container (<c>InGameUI+0x608</c>) (SDK 1.6.0+).</summary>
    LeftSide = 1 << 21,

    /// <summary>Right-side panel container (<c>InGameUI+0x610</c>) (SDK 1.6.0+).</summary>
    RightSide = 1 << 22,

    /// <summary>Guild stash panel (<c>InGameUI+0x638</c>) (SDK 1.6.0+).</summary>
    GuildStash = 1 << 23,

    /// <summary>Trade/merchant stash panel (<c>InGameUI+0x640</c>) (SDK 1.6.0+).</summary>
    TradeStash = 1 << 24,

    /// <summary>In-game chat box panel (<c>InGameUI+0x540</c>) (SDK 1.6.0+).</summary>
    ChatBox = 1 << 25,

    /// <summary>World map receptacle panel (<c>InGameUI+0x7d8</c>) (SDK 1.6.0+).</summary>
    MapReceptacle = 1 << 26,

    /// <summary>Dynamic / league crafting bench panel (<c>InGameUI+0xa88</c>) (SDK 1.6.0+).</summary>
    DynamicCraftingBench = 1 << 27,

    /// <summary>Encounter mercenary loadout (<c>InGameUI+0xa10</c>), separate from the hired mercenary loadout.</summary>
    MercenaryEncounter = 1 << 28,
}

/// <summary>
/// Stock Path of Exile 3.29 stash tab type codes (<c>StashTabInfo + 0x34</c>).
/// </summary>
public enum StashTabType
{
    /// <summary>Standard 12×12 stash tab.</summary>
    Normal = 0,

    /// <summary>Premium 12×12 stash tab.</summary>
    Premium = 1,

    /// <summary>Currency stash tab.</summary>
    Currency = 3,

    /// <summary>Unique collection stash tab.</summary>
    Unique = 4,

    /// <summary>Map stash tab.</summary>
    Map = 5,

    /// <summary>Divination card stash tab.</summary>
    Divination = 6,

    /// <summary>Quad 24×24 stash tab.</summary>
    Quad = 7,

    /// <summary>Essence stash tab.</summary>
    Essence = 8,

    /// <summary>Fragment stash tab.</summary>
    Fragment = 9,

    /// <summary>Alternate Essence stash tab code.</summary>
    EssenceAlt = 11,

    /// <summary>Delve stash tab.</summary>
    Delve = 12,

    /// <summary>Blight stash tab.</summary>
    Blight = 13,

    /// <summary>Ultimatum stash tab.</summary>
    Ultimatum = 14,

    /// <summary>Delirium stash tab.</summary>
    Delirium = 15,

    /// <summary>Stash folder container.</summary>
    Folder = 16,

    /// <summary>Flask stash tab.</summary>
    Flask = 17,

    /// <summary>Gem stash tab.</summary>
    Gem = 18,

    /// <summary>Breach stash tab.</summary>
    Breach = 22,

    /// <summary>Unknown or unmapped stash tab type.</summary>
    Unknown = 255,
}

/// <summary>
/// Metadata describing the currently selected stash tab (including nested folder resolution and active map tier).
/// </summary>
/// <param name="Index">Server-side stash tab index (<c>StashTabView + 0x08</c>).</param>
/// <param name="Id">Unique server stash tab identifier (<c>StashTabInfo + 0x28</c>).</param>
/// <param name="Type">Stash tab layout type (<c>StashTabInfo + 0x34</c>).</param>
/// <param name="Name">Player-visible stash tab name.</param>
/// <param name="MapTier">Active map tier (1–17) when <paramref name="Type"/> is <see cref="StashTabType.Map"/>, or <c>null</c>.</param>
/// <param name="IsGuild"><c>true</c> if the active stash is a guild stash tab.</param>
/// <param name="IsRemoveOnly"><c>true</c> if the tab has the remove-only flag (<c>0x08</c>).</param>
/// <param name="Color">Packed RGB tab color value.</param>
/// <param name="ParentFolderIndex">Parent folder index if nested inside a stash folder, or <c>null</c>.</param>
public sealed record StashTabInfo(
    int Index,
    uint Id,
    StashTabType Type,
    string Name,
    int? MapTier = null,
    bool IsGuild = false,
    bool IsRemoveOnly = false,
    uint Color = 0,
    int? ParentFolderIndex = null)
{
    /// <summary>Raw <c>StashTabInfo+0x3d</c> flags bitmask (<c>0x08</c> remove-only, <c>0x20</c> hidden child) (SDK 1.6.0+).</summary>
    public uint Flags { get; init; }

    /// <summary>Stash container mode (Personal, Guild, Trade) (SDK 1.6.0+).</summary>
    public StashMode Mode { get; init; }
}

/// <summary>
/// Managed conflict-free auto-flow attachment slots on stock in-game and pre-game screens.
/// </summary>
public enum ScreenSlot
{
    /// <summary>Horizontal toolbar strip above the 12×5 main inventory grid (auto-hides in Cosmetics tab).</summary>
    InventoryToolbar = 0,

    /// <summary>Top header bar of the stash panel.</summary>
    StashHeader = 1,

    /// <summary>Bottom footer bar of the stash panel (left of search box).</summary>
    StashFooter = 2,

    /// <summary>Toolbar strip attached to the active <c>MapStashPage</c>.</summary>
    MapTabBar = 3,

    /// <summary>Toolbar strip attached to the active <c>BlightStashPage</c>.</summary>
    BlightTabBar = 4,

    /// <summary>Header toolbar attached to the passive skill tree (<c>PassiveShellPC</c>).</summary>
    PassiveTreeHeader = 5,

    /// <summary>Top-right HUD overlay anchor (shifts left when right side panel or minimap is visible).</summary>
    HudTopRight = 6,

    /// <summary>Mode checkbox stack inside each <c>0xdc35</c> <c>LeagueCard</c> on <c>LeagueOverlay</c>, re-injected on every <c>LeagueOverlay::Fill</c>.</summary>
    LeagueCardModes = 7,

    /// <summary>Bottom bar on <c>CreateCharacterState</c> for character creation toggles/badges when <c>LeagueOverlay</c> is closed or skipped.</summary>
    CreateCharacterBar = 8,

    /// <summary>Action buttons along the lower edge of the open <see cref="GamePanel.MercenaryEncounter"/>.</summary>
    MercenaryEncounterActions = 9,

    /// <summary>
    /// Shared compact icon toolbar anchored beside the top-right corner minimap (SDK 1.7.0+).
    /// Flows icons into right-aligned rows above the combat quest tracker, shifts left of the shifted minimap
    /// when Inventory alone is open, coordinates clearance with <see cref="HudTopRight"/> toasts, and auto-hides
    /// when competing panels or <see cref="IScreensService.SuppressHudIconBar"/> tokens are active.
    /// </summary>
    HudIconBar = 10,

    /// <summary>
    /// Shared vertical exterior icon rail docked to the right edge of open <see cref="GamePanel.Stash"/> (SDK 1.7.0+).
    /// Automatically detects and clears PoE's expanded stash tab-list drawer and wraps visible buttons from all mods
    /// inside a unified rail backdrop.
    /// </summary>
    StashExteriorRail = 11,

    /// <summary>
    /// Shared vertical exterior icon rail docked to the left edge of open <see cref="GamePanel.Inventory"/>
    /// while the Inventory tab is active (auto-hides on <see cref="GamePanel.Cosmetics"/> and clears the shifted minimap) (SDK 1.7.0+).
    /// </summary>
    InventoryExteriorRail = 12,

    /// <summary>
    /// Shared vertical exterior icon rail docked to the left edge of open <see cref="GamePanel.Inventory"/>
    /// while the <see cref="GamePanel.Cosmetics"/> tab is active (SDK 1.7.0+).
    /// </summary>
    CosmeticsExteriorRail = 13,

    /// <summary>
    /// Shared vertical exterior icon rail docked to the right edge of open <see cref="GamePanel.CharacterSheet"/> (SDK 1.7.0+).
    /// </summary>
    CharacterSheetExteriorRail = 14,

    /// <summary>
    /// Shared vertical exterior icon rail docked to the right edge of open <see cref="GamePanel.Vendor"/> /
    /// <see cref="GamePanel.VendorBuy"/> / <see cref="GamePanel.VendorSell"/> (SDK 1.7.0+).
    /// </summary>
    VendorExteriorRail = 15,

    /// <summary>
    /// Shared vertical exterior icon rail docked to the right edge of open <see cref="GamePanel.MapDevice"/> /
    /// <see cref="GamePanel.MapReceptacle"/> (SDK 1.7.0+).
    /// </summary>
    MapDeviceExteriorRail = 16,

    /// <summary>
    /// Shared vertical exterior icon rail docked to the right edge of open <see cref="GamePanel.CraftingBench"/> /
    /// <see cref="GamePanel.DynamicCraftingBench"/> (SDK 1.7.0+).
    /// </summary>
    CraftingBenchExteriorRail = 17,

    /// <summary>Header toolbar attached to the Atlas passive skill tree (<see cref="GamePanel.AtlasPassiveTree"/>) (SDK 1.7.0+).</summary>
    AtlasTreeHeader = 18,

    /// <summary>
    /// Shared vertical exterior icon rail docked to the right edge of an active generic <see cref="GamePanel.LeftSide"/>
    /// panel (such as the campaign World Map / Waypoint screen or Social panel) when no dedicated left-panel exterior
    /// rail owns that panel (SDK 1.7.0+).
    /// </summary>
    LeftPanelExteriorRail = 19,
}

/// <summary>
/// Event payload raised when a stock in-game panel opens or closes.
/// </summary>
/// <param name="Panel">The affected panel.</param>
/// <param name="IsOpen"><c>true</c> when the panel became visible; <c>false</c> when closed or torn down.</param>
/// <param name="PanelControl">Live wrapped <see cref="IUiControl"/> for the panel when open, or <c>null</c>.</param>
public sealed record ScreenChangedEventArgs(GamePanel Panel, bool IsOpen, IUiControl? PanelControl);

/// <summary>
/// Event payload raised when the client transitions between pre-game and in-game screens.
/// </summary>
/// <param name="Previous">The previous screen state.</param>
/// <param name="Current">The newly active screen state.</param>
public sealed record PreGameScreenChangedEventArgs(PreGameScreen Previous, PreGameScreen Current);

/// <summary>
/// Event payload raised when the active stash tab or map sub-tab tier changes.
/// </summary>
/// <param name="Previous">Previously active stash tab metadata, or <c>null</c>.</param>
/// <param name="Current">Newly active stash tab metadata, or <c>null</c> when stash closes.</param>
public sealed record ActiveStashTabChangedEventArgs(StashTabInfo? Previous, StashTabInfo? Current);

/// <summary>
/// Snapshot describing a single main <c>0xdc35</c> <c>LeagueCard</c> built during <c>LeagueOverlay::Fill</c>.
/// </summary>
/// <param name="CardIndex">Zero-based index of this card in <c>LeagueOverlay</c>.</param>
/// <param name="LeagueId">Base league name/identifier shown on this card.</param>
/// <param name="CardHandle">Native <c>LeagueCard*</c> pointer.</param>
/// <param name="ModeStackHandle">Native mode <c>StackLayout*</c> pointer holding HC/SSF/Ruthless and mod checkboxes.</param>
/// <param name="StockCheckboxCount">Number of stock mode checkboxes (0–3) present on this card.</param>
/// <param name="DescBottomY">Bottom Y coordinate (<c>desc.rel_y + desc.height</c>) of the card description label inside the <c>500×905</c> card.</param>
/// <param name="ModeStackY">Initial Y coordinate of the mode <c>StackLayout</c> inside the card.</param>
/// <param name="MaxStockCheckboxWidth">Maximum natural width of the stock checkboxes on this card.</param>
public sealed record LeagueCardInfo(
    int CardIndex,
    string LeagueId,
    nint CardHandle,
    nint ModeStackHandle,
    int StockCheckboxCount,
    float DescBottomY = 580f,
    float ModeStackY = 628f,
    float MaxStockCheckboxWidth = 220f);

/// <summary>
/// Event payload raised after <c>LeagueOverlay::Fill</c> rebuilds league cards and managed <see cref="ScreenSlot.LeagueCardModes"/> checkboxes have been re-injected.
/// </summary>
/// <param name="OverlayHandle">Native <c>LeagueOverlay*</c> pointer.</param>
/// <param name="Cards">Snapshot of all <c>0xdc35</c> cards built by this fill pass.</param>
public sealed record LeagueOverlayFilledEventArgs(nint OverlayHandle, IReadOnlyList<LeagueCardInfo> Cards);

/// <summary>
/// Event payload of <see cref="IScreensService.HudChanged"/>.
/// </summary>
/// <param name="OldHud">The previous in-game UI root (<c>InGameUI*</c>), or zero. The game has freed it: compare it, never pass it to a native call.</param>
/// <param name="NewHud">The current in-game UI root, or zero while there is none (login, character select).</param>
public sealed record HudChangedEventArgs(nint OldHud, nint NewHud);

/// <summary>
/// Layout options controlling ordering, sizing, and spacing of an attachment inside a managed <see cref="ScreenSlot"/>.
/// </summary>
/// <param name="Order">Sort priority (lower values appear earlier in flow order).</param>
/// <param name="Width">Preferred width in UI virtual units (<c>0</c> uses control's natural width or slot default).</param>
/// <param name="Height">Preferred height in UI virtual units (<c>0</c> uses control's natural height or slot default).</param>
/// <param name="Spacing">Extra trailing gap in virtual units between this item and the next sibling.</param>
/// <param name="Tooltip">Optional tooltip text.</param>
public sealed record SlotAttachmentOptions(
    int Order = 0,
    float Width = 0f,
    float Height = 0f,
    float Spacing = 6f,
    string? Tooltip = null);

/// <summary>
/// Handle representing a mod control attached to a managed <see cref="ScreenSlot"/> or raw native control.
/// Disposing detaches and destroys the attachment and reflows remaining siblings.
/// </summary>
public interface ISlotAttachment : IDisposable
{
    /// <summary>Target slot (or <see cref="ScreenSlot.HudTopRight"/> for raw control attachments).</summary>
    ScreenSlot Slot { get; }

    /// <summary>Unique identifier of this attachment within its slot.</summary>
    string Id { get; }

    /// <summary>Ordering priority inside the slot.</summary>
    int Order { get; }

    /// <summary>Whether the attachment is currently mounted to a live parent control.</summary>
    bool IsAttached { get; }

    /// <summary>The mounted managed/native control handle, or <c>null</c> while its target screen is not active.</summary>
    IUiControl? Control { get; }

    /// <summary>The layout rectangle in parent-local units for panel slots, or screen virtual units for HUD and exterior rail slots.</summary>
    UiRect ComputedRect { get; }

    /// <summary>
    /// Gets or sets whether this attachment participates in its slot's layout (SDK 1.7.0+).
    /// Setting <c>false</c> hides the mounted control and reflows remaining visible siblings without leaving a gap.
    /// </summary>
    bool Visible { get => true; set { } }

    /// <summary>Raised on the game thread whenever this attachment is mounted (or re-mounted after a zone change) (SDK 1.6.0+).</summary>
    event Action<IUiControl>? Mounted { add { } remove { } }

    /// <summary>Raised on the game thread whenever this attachment is unmounted (panel closed, zone left, or disposed) (SDK 1.6.0+).</summary>
    event Action? Unmounted { add { } remove { } }
}

/// <summary>The game's own mode checkboxes on a league card. A card shows only the ones its league offers.</summary>
/// <remarks>Unreleased.</remarks>
[Flags]
public enum StockLeagueModes
{
    /// <summary>No stock mode.</summary>
    None = 0,

    /// <summary>The Hardcore checkbox.</summary>
    Hardcore = 1 << 0,

    /// <summary>The Solo Self-Found checkbox.</summary>
    SoloSelfFound = 1 << 1,

    /// <summary>The Ruthless checkbox.</summary>
    Ruthless = 1 << 2,
}

/// <summary>
/// Options for registering a mod mode checkbox inside <see cref="ScreenSlot.LeagueCardModes"/>.
/// </summary>
/// <param name="Id">Unique option identifier (for example <c>skip_campaign</c>).</param>
/// <param name="Caption">Checkbox caption displayed alongside HC/SSF/Ruthless.</param>
/// <param name="DefaultChecked">Initial checked state when a league card is first shown.</param>
/// <param name="Order">Sort priority relative to other mod mode checkboxes.</param>
/// <param name="Tooltip">Optional hover tooltip text.</param>
/// <param name="NaturalWidth">Estimated natural caption+box width in virtual units (used for width equalization when simulated).</param>
/// <param name="LeagueFilter">Optional predicate selecting which league IDs display this checkbox (<c>null</c> = all leagues).</param>
public sealed record LeagueModeCheckboxOptions(
    string Id,
    string Caption,
    bool DefaultChecked = false,
    int Order = 0,
    string? Tooltip = null,
    float NaturalWidth = 220f,
    Func<string, bool>? LeagueFilter = null)
{
    /// <summary>
    /// Stock modes that cannot be combined with this one. On each card, checking this checkbox unchecks and disables
    /// them, and checking one of them unchecks and disables this checkbox. Unchecking lifts the lock.
    /// </summary>
    /// <remarks>
    /// Unreleased. A stock mode stays disabled while any mod's checked checkbox excludes it. The latest change wins, also
    /// when it comes from <see cref="ILeagueModeRegistration.SetChecked"/>. When the game shows a card with a stock mode
    /// already checked, the stock mode wins. A card without that checkbox has nothing to lock: Hardcore Allflame is a
    /// separate card with no Hardcore checkbox, so this checkbox stays available there. This only guides the player: the
    /// server must still reject the combination.
    /// </remarks>
    public StockLeagueModes IncompatibleStockModes { get; init; }
}

/// <summary>
/// Handle for a mod mode checkbox registered into <see cref="ScreenSlot.LeagueCardModes"/>.
/// Persists per-league checked state across <c>LeagueOverlay::Fill</c> card rebuilds.
/// </summary>
public interface ILeagueModeRegistration : IDisposable
{
    /// <summary>Unique registration identifier.</summary>
    string Id { get; }

    /// <summary>Checkbox caption text.</summary>
    string Caption { get; }

    /// <summary>Gets whether the mode checkbox is checked for the most recently toggled or default league.</summary>
    bool IsChecked { get; }

    /// <summary>Gets whether this mode checkbox is checked for <paramref name="leagueId"/>.</summary>
    bool GetChecked(string leagueId);

    /// <summary>Sets the checked state for <paramref name="leagueId"/> and updates any live injected checkbox control.</summary>
    void SetChecked(string leagueId, bool isChecked);

    /// <summary>Raised on the game thread when the player toggles this checkbox on a league card, passing <c>(leagueId, isChecked)</c>.</summary>
    event Action<string, bool>? CheckedChanged;
}

/// <summary>
/// Tracks in-game and pre-game screens, active stash tabs, and conflict-free managed auto-flow toolbar slots
/// with automatic re-attachment across area transitions and <c>LeagueOverlay::Fill</c> rebuilds.
/// </summary>
public interface IScreensService
{
    /// <summary>Current pre-game or in-game screen state.</summary>
    PreGameScreen CurrentPreGameScreen { get; }

    /// <summary>Returns <c>true</c> when <see cref="CurrentPreGameScreen"/> is <see cref="PreGameScreen.InGame"/>.</summary>
    bool IsInGame => CurrentPreGameScreen == PreGameScreen.InGame;

    /// <summary>Bitmask of all currently visible in-game panels.</summary>
    GamePanel ActivePanels { get; }

    /// <summary>Returns <c>true</c> if the specified panel is currently visible.</summary>
    bool IsPanelOpen(GamePanel panel);

    /// <summary>Returns the live wrapped <see cref="IUiControl"/> for a currently open panel, or <c>null</c>.</summary>
    IUiControl? GetPanelControl(GamePanel panel);

    /// <summary>Metadata for the currently active stash tab, or <c>null</c> when stash is closed.</summary>
    StashTabInfo? ActiveStashTab { get; }

    /// <summary>Snapshot of the active <c>0xdc35</c> league cards from the most recent <c>LeagueOverlay::Fill</c>.</summary>
    IReadOnlyList<LeagueCardInfo> ActiveLeagueCards { get; }

    /// <summary>
    /// Registers a <c>.ui</c> layout into a managed conflict-free auto-flow <see cref="ScreenSlot"/>.
    /// Automatically mounts when the target screen opens and re-attaches after zone transitions.
    /// </summary>
    /// <param name="slot">Target screen slot.</param>
    /// <param name="id">Unique attachment identifier.</param>
    /// <param name="virtualUiPath">Virtual path to the <c>.ui</c> layout file.</param>
    /// <param name="options">Optional ordering, sizing, and spacing overrides.</param>
    ISlotAttachment RegisterSlot(ScreenSlot slot, string id, string virtualUiPath, SlotAttachmentOptions? options = null);

    /// <summary>
    /// Registers a convenience push button into a managed conflict-free auto-flow <see cref="ScreenSlot"/>.
    /// </summary>
    /// <param name="slot">Target screen slot.</param>
    /// <param name="id">Unique button identifier.</param>
    /// <param name="text">Button caption text.</param>
    /// <param name="onClick">Game-thread callback invoked when clicked.</param>
    /// <param name="options">Optional ordering, sizing, and spacing overrides.</param>
    ISlotAttachment RegisterSlotButton(ScreenSlot slot, string id, string text, Action onClick, SlotAttachmentOptions? options = null);

    /// <summary>
    /// Registers a painterly stretched-sprite icon button into a managed <see cref="ScreenSlot"/>
    /// (such as <see cref="ScreenSlot.HudIconBar"/> or any <c>*ExteriorRail</c>) (SDK 1.7.0+).
    /// Automatically scales to the rail's viewport-aware square icon size, wires click handling and dynamic hover tooltips,
    /// and reflows seamlessly alongside buttons from other mods.
    /// </summary>
    /// <param name="slot">Target screen slot.</param>
    /// <param name="id">Unique button identifier within <paramref name="slot"/>.</param>
    /// <param name="normalSprite">Normal state sprite name (declared in <c>nativeClient.spritePatches</c> or stock UI images).</param>
    /// <param name="onClick">Game-thread callback invoked when clicked.</param>
    /// <param name="hoverSprite">Optional hover state sprite name (defaults to <paramref name="normalSprite"/>).</param>
    /// <param name="pressedSprite">Optional pressed state sprite name (defaults to <paramref name="hoverSprite"/> or <paramref name="normalSprite"/>).</param>
    /// <param name="options">Optional ordering, sizing, spacing, and static tooltip overrides.</param>
    /// <param name="tooltip">Optional dynamic hover tooltip callback (takes precedence over <see cref="SlotAttachmentOptions.Tooltip"/>).</param>
    ISlotAttachment RegisterSlotIconButton(
        ScreenSlot slot,
        string id,
        string normalSprite,
        Action onClick,
        string? hoverSprite = null,
        string? pressedSprite = null,
        SlotAttachmentOptions? options = null,
        Func<TooltipContent?>? tooltip = null) =>
        throw new NotSupportedException("Slot icon buttons are not supported by this host.");

    /// <summary>
    /// Temporarily hides <see cref="ScreenSlot.HudIconBar"/> while a mod's own competing full-height or side panel is open (SDK 1.7.0+).
    /// Dispose the returned handle when the panel closes; handles are also released automatically on mod unload.
    /// </summary>
    /// <param name="reason">Diagnostic identifier naming the panel suppressing the icon bar.</param>
    IDisposable SuppressHudIconBar(string reason) => NoOpDisposable.Instance;

    /// <summary>
    /// Returns the live screen-space virtual-UI bounding box of all currently visible items (including any shared rail backdrop)
    /// in <paramref name="slot"/>, or <c>false</c> when the slot has no visible mounted controls (SDK 1.7.0+).
    /// </summary>
    bool TryGetSlotBounds(ScreenSlot slot, out UiRect bounds)
    {
        bounds = default;
        return false;
    }

    /// <summary>
    /// Returns the live screen-space virtual-UI outer bounding box of an open <paramref name="panel"/>,
    /// expanding <see cref="GamePanel.Stash"/> to include PoE's expanded tab-list drawer when open (SDK 1.7.0+).
    /// </summary>
    bool TryGetPanelExteriorBounds(GamePanel panel, out UiRect bounds)
    {
        bounds = default;
        return false;
    }

    /// <summary>
    /// Registers a mode checkbox into <see cref="ScreenSlot.LeagueCardModes"/> that is automatically re-injected
    /// into every <c>0xdc35</c> card's mode <c>StackLayout</c> on <c>LeagueOverlay::Fill</c>, equalizing widths
    /// with HC/SSF/Ruthless and compacting height/spacing within the <c>500×905</c> card budget.
    /// </summary>
    /// <param name="options">Checkbox caption, default state, ordering, and optional league filter.</param>
    /// <param name="onChanged">Optional callback invoked with <c>(leagueId, isChecked)</c> when toggled.</param>
    ILeagueModeRegistration RegisterLeagueCardMode(LeagueModeCheckboxOptions options, Action<string, bool>? onChanged = null);

    /// <summary>
    /// Low-level escape hatch attaching a <c>.ui</c> layout directly under an arbitrary native <c>UI::Control*</c> handle.
    /// </summary>
    /// <param name="parentHandle">Native parent <c>UI::Control*</c> handle.</param>
    /// <param name="virtualUiPath">Virtual path to the <c>.ui</c> layout file.</param>
    /// <param name="id">Optional attachment identifier.</param>
    /// <param name="x">Relative X offset inside parent.</param>
    /// <param name="y">Relative Y offset inside parent.</param>
    ISlotAttachment AttachToControl(nint parentHandle, string virtualUiPath, string? id = null, float x = 0f, float y = 0f);

    /// <summary>Returns all registered attachments currently ordered in <paramref name="slot"/>.</summary>
    IReadOnlyList<ISlotAttachment> GetSlotAttachments(ScreenSlot slot);

    /// <summary>Raised on the game thread when an in-game panel opens or closes.</summary>
    event Action<ScreenChangedEventArgs>? ScreenChanged;

    /// <summary>Raised on the game thread when the client transitions between pre-game and in-game screens.</summary>
    event Action<PreGameScreenChangedEventArgs>? PreGameScreenChanged;

    /// <summary>Raised on the game thread when the active stash tab or map sub-tab changes.</summary>
    event Action<ActiveStashTabChangedEventArgs>? ActiveStashTabChanged;

    /// <summary>Raised on the game thread after <c>LeagueOverlay::Fill</c> rebuilds cards and re-injects mod mode checkboxes.</summary>
    event Action<LeagueOverlayFilledEventArgs>? LeagueOverlayFilled;

    /// <summary>
    /// Raised on the game thread whenever the game's in-game UI root (<c>InGameUI</c>: the HUD and every in-game panel)
    /// changes: when it appears (entering the game, <see cref="HudChangedEventArgs.OldHud"/> zero), when it is freed
    /// (leaving to login or character select, <see cref="HudChangedEventArgs.NewHud"/> zero), or when it is replaced.
    /// Windows created with
    /// <see cref="IUiService.CreateWindowInto"/> under the old root were closed just before (without native calls; their
    /// <see cref="IUiWindow.Closed"/> was raised). To keep a HUD window, create it again under the new HUD when
    /// <see cref="HudChangedEventArgs.NewHud"/> is not zero.
    /// </summary>
    event Action<HudChangedEventArgs>? HudChanged { add { } remove { } }

    /// <summary>Closes all currently open in-game panels (<c>InGameUI::CloseAllPanels</c>) (SDK 1.6.0+).</summary>
    bool CloseAllPanels() => false;

    /// <summary>Opens Path of Exile's native stack-split dialog for the specified item (SDK 1.6.0+).</summary>
    bool OpenSplitStackDialog(uint inventoryId, uint itemId, uint maxStack, ushort flags = 0, ushort extra = 0) => false;

    /// <summary>Switches the inventory panel between main inventory (<c>false</c>) and cosmetics (<c>true</c>) (SDK 1.6.0+).</summary>
    bool SetInventoryCosmeticsTab(bool showCosmetics) => false;

    /// <summary>
    /// Adds a row to the in-game HUD menu (the popup holding Options, Social, ...) (SDK 1.6.11+). The host writes every registered
    /// row into the menu's <c>.ui</c> markup, so the menu grows to fit them and each row has its own icon (declared in
    /// mod.json <c>nativeClient.spritePatches</c>; a sprite that exists only through <c>RegisterSprite</c> shows as the
    /// stock Options icon).
    /// Rows appear the next time the HUD is built (entering the game from character select); a row registered while
    /// in game shows after the next character-select round trip. Clicking a row closes the menu, then calls
    /// <paramref name="onClick"/> on the game thread. Disposing the handle removes the row.
    /// </summary>
    /// <param name="id">Entry identifier, unique within the mod (case-sensitive, trimmed, at most 64 characters).</param>
    /// <param name="label">Row caption.</param>
    /// <param name="sprite">Icon sprite name: a stock sprite or one in the sprite list the game reads at startup (for
    /// example a mod.json <c>nativeClient.spritePatches</c> entry). A sprite added with
    /// <see cref="IFileOverlayService.RegisterSprite"/> after startup is not seen by the game; if the name exists only that
    /// way, the row uses the stock Options icon.</param>
    /// <param name="onClick">Game-thread callback invoked when the row is clicked.</param>
    /// <param name="hoverSprite">Icon sprite while hovered (defaults to <paramref name="sprite"/>, also when it exists only through RegisterSprite).</param>
    /// <param name="pressedSprite">Icon sprite while pressed (defaults to <paramref name="sprite"/>, also when it exists only through RegisterSprite).</param>
    IHudMenuEntry RegisterHudMenuEntry(string id, string label, string sprite, Action onClick, string? hoverSprite = null, string? pressedSprite = null) =>
        throw new NotSupportedException("HUD menu entries are not supported by this host.");
}

/// <summary>Handle for a row added to the in-game HUD menu with <see cref="IScreensService.RegisterHudMenuEntry"/> (SDK 1.6.11+). Disposing removes the row.</summary>
public interface IHudMenuEntry : IDisposable
{
    /// <summary>Entry identifier passed at registration.</summary>
    string Id { get; }

    /// <summary>Gets or sets the row caption. A change shows on the next frame if the row is in the current menu, otherwise with the next HUD build.</summary>
    string Label { get; set; }
}

file sealed class NoOpDisposable : IDisposable
{
    public static readonly NoOpDisposable Instance = new();
    public void Dispose() { }
}
