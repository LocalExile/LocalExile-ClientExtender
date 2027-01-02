namespace LocalExile.Client.Sdk.Engine;

/// <summary>Horizontal alignment of the socket grid inside a dynamic stash tab view.</summary>
public enum StashTabViewHorizontalAlignment
{
    /// <summary>Center the socket grid horizontally (default).</summary>
    Center = 0,

    /// <summary>Align the socket grid to the left edge.</summary>
    Left = 1,

    /// <summary>Align the socket grid to the right edge.</summary>
    Right = 2,
}

/// <summary>Vertical alignment of the socket grid and groups inside a dynamic stash tab view.</summary>
public enum StashTabViewVerticalAlignment
{
    /// <summary>Anchor groups to the top of the view below the header (default).</summary>
    Top = 0,

    /// <summary>Center groups vertically within the panel (similar to the Allflame specialty tab).</summary>
    Center = 1,

    /// <summary>Anchor groups near the bottom of the view.</summary>
    Bottom = 2,
}

/// <summary>
/// Procedural dark-fantasy color palette (packed ABGR <c>0xAABBGGRR</c>) used when rendering a
/// <see cref="StashTabViewDefinition"/>. All defaults are pure procedural colors (zero copyrighted assets).
/// </summary>
public sealed record StashTabViewTheme
{
    /// <summary>Default Path of Exile-inspired slate-teal engraved stone and tarnished bronze theme.</summary>
    public static StashTabViewTheme DarkFantasy { get; } = new();

    /// <summary>Top panel background color.</summary>
    public uint PanelBackground { get; init; } = OverlayColors.Rgba(24, 34, 34, 248);

    /// <summary>Bottom panel background color for subtle vertical shading.</summary>
    public uint PanelBackgroundBottom { get; init; } = OverlayColors.Rgba(12, 18, 18, 250);

    /// <summary>Header strip background color.</summary>
    public uint HeaderBackground { get; init; } = OverlayColors.Rgba(19, 24, 23, 252);

    /// <summary>Tint applied to the procedural engraved background image.</summary>
    public uint BackgroundTextureTint { get; init; } = 0xFFFFFFFFu;

    /// <summary>Outer tarnished bronze frame border.</summary>
    public uint BorderOuter { get; init; } = OverlayColors.Rgba(112, 92, 58, 255);

    /// <summary>Inner recessed iron border.</summary>
    public uint BorderInner { get; init; } = OverlayColors.Rgba(28, 34, 30, 255);

    /// <summary>Antique gold accent used for header divider and flourishes.</summary>
    public uint AccentGold { get; init; } = OverlayColors.Rgba(168, 138, 84, 235);

    /// <summary>Color of decorative corner bracket flourishes.</summary>
    public uint CornerFlourish { get; init; } = OverlayColors.Rgba(188, 156, 98, 220);

    /// <summary>Background fill of an empty recessed socket.</summary>
    public uint SocketEmptyFill { get; init; } = OverlayColors.Rgba(9, 10, 10, 245);

    /// <summary>Background fill of an occupied socket.</summary>
    public uint SocketOccupiedFill { get; init; } = OverlayColors.Rgba(18, 21, 20, 248);

    /// <summary>Top/left inset shadow color inside sockets.</summary>
    public uint SocketShadow { get; init; } = OverlayColors.Rgba(2, 3, 3, 255);

    /// <summary>Bottom/right metallic rim color on empty sockets.</summary>
    public uint SocketRimEmpty { get; init; } = OverlayColors.Rgba(78, 68, 48, 240);

    /// <summary>Highlight rim color on occupied sockets.</summary>
    public uint SocketRimOccupied { get; init; } = OverlayColors.Rgba(162, 132, 76, 255);

    /// <summary>Highlight rim color on hovered sockets.</summary>
    public uint SocketRimHovered { get; init; } = OverlayColors.Rgba(230, 198, 128, 255);

    /// <summary>Header title text color.</summary>
    public uint TitleText { get; init; } = OverlayColors.Rgba(223, 207, 168, 255);

    /// <summary>Group section header text color.</summary>
    public uint GroupText { get; init; } = OverlayColors.Rgba(214, 190, 138, 255);

    /// <summary>Group divider hairline color.</summary>
    public uint GroupLine { get; init; } = OverlayColors.Rgba(134, 110, 68, 225);

    /// <summary>Stack count label color.</summary>
    public uint StackText { get; init; } = OverlayColors.Rgba(255, 246, 216, 255);

    /// <summary>Stack count drop-shadow color.</summary>
    public uint StackShadow { get; init; } = OverlayColors.Rgba(0, 0, 0, 245);

    /// <summary>Fallback text color when an icon texture is unavailable.</summary>
    public uint FallbackLabel { get; init; } = OverlayColors.Rgba(185, 170, 138, 230);

    /// <summary>Tint applied to icons in empty sockets.</summary>
    public uint EmptyIconTint { get; init; } = 0x5CFFFFFFu;

    /// <summary>Tint applied to icons in occupied sockets.</summary>
    public uint OccupiedIconTint { get; init; } = 0xFFFFFFFFu;
}

/// <summary>
/// Configuration defining a dynamic custom-currency / slotted stash tab view rendered over a vanilla
/// normal, premium, or quad backing stash tab. Multiple mods can register slots into the same
/// <see cref="Key"/> so items compose dynamically with zero hardcoded slot indices or coordinates.
/// </summary>
public sealed record StashTabViewDefinition
{
    /// <summary>Unique view key (case-insensitive) shared by slot registrations belonging to this view.</summary>
    public required string Key { get; init; }

    /// <summary>Optional display title rendered in the view header bar.</summary>
    public string Title { get; init; } = string.Empty;

    /// <summary>Optional backing stash tab name to bind to (case-insensitive exact match).</summary>
    public string? TabName { get; init; }

    /// <summary>Optional backing stash tab server index to bind to (<see cref="StashTabInfo.Index"/>).</summary>
    public int? TabIndex { get; init; }

    /// <summary>Optional backing stash tab unique identifier to bind to (<see cref="StashTabInfo.Id"/>).</summary>
    public uint? TabId { get; init; }

    /// <summary>
    /// Optional explicit backing inventory id used to read items from <see cref="IInventoryService"/>.
    /// Defaults to the active <see cref="StashTabInfo.Id"/> when omitted.
    /// </summary>
    public uint? InventoryId { get; init; }

    /// <summary>Stash container mode matched by this view (defaults to <see cref="StashMode.Personal"/>).</summary>
    public StashMode StashMode { get; init; } = StashMode.Personal;

    /// <summary>Fixed number of socket columns per row, or <c>0</c> to auto-fit from the stash panel width.</summary>
    public int Columns { get; init; }

    /// <summary>Square socket size in PoE virtual UI units (1600-high coordinate space).</summary>
    public float SocketSize { get; init; } = 72f;

    /// <summary>Spacing between adjacent sockets in PoE virtual UI units.</summary>
    public float SocketPadding { get; init; } = 10f;

    /// <summary>Horizontal alignment of the socket grid inside the panel (defaults to <see cref="StashTabViewHorizontalAlignment.Center"/>).</summary>
    public StashTabViewHorizontalAlignment HorizontalAlignment { get; init; } = StashTabViewHorizontalAlignment.Center;

    /// <summary>Vertical alignment of the socket grid inside the panel (defaults to <see cref="StashTabViewVerticalAlignment.Top"/>).</summary>
    public StashTabViewVerticalAlignment VerticalAlignment { get; init; } = StashTabViewVerticalAlignment.Top;

    /// <summary>Optional left inset override (in virtual UI units) from the stash panel left edge.</summary>
    public float? GridInsetLeft { get; init; }

    /// <summary>Optional right inset override (in virtual UI units) from the stash panel right edge.</summary>
    public float? GridInsetRight { get; init; }

    /// <summary>Optional top inset override (in virtual UI units) from the stash panel top edge.</summary>
    public float? GridInsetTop { get; init; }

    /// <summary>Optional bottom inset override (in virtual UI units) from the stash panel bottom edge.</summary>
    public float? GridInsetBottom { get; init; }

    /// <summary>Optional procedural color theme override (defaults to <see cref="StashTabViewTheme.DarkFantasy"/>).</summary>
    public StashTabViewTheme? Theme { get; init; }

    /// <summary>Whether to draw ornate antique corner bracket flourishes on the panel and occupied sockets.</summary>
    public bool ShowCornerFlourishes { get; init; } = true;

    /// <summary>Whether to draw the procedural copyright-safe engraved slate-teal stone background image behind sockets.</summary>
    public bool ShowBackgroundPattern { get; init; } = true;

    /// <summary>
    /// When <c>true</c>, clicking an occupied slot forwards a click to the underlying item's real cell
    /// in the backing normal/premium/quad stash tab so players can pick up or transfer items directly.
    /// </summary>
    public bool ForwardClicksToBackingTab { get; init; } = true;

    /// <summary>Whether to render the compact top header bar containing the title and affinity toggle.</summary>
    public bool ShowHeader { get; init; } = true;

    /// <summary>Whether to render dark recessed empty socket frames when a registered item is not present.</summary>
    public bool ShowEmptySockets { get; init; } = true;

    /// <summary>Initial state of the lightweight affinity toggle in the view header.</summary>
    public bool AffinityEnabled { get; init; } = true;

    /// <summary>
    /// When <c>true</c>, allows binding to <see cref="StashTabType.Quad"/> backing tabs in addition to
    /// <see cref="StashTabType.Normal"/> and <see cref="StashTabType.Premium"/>.
    /// </summary>
    public bool AllowQuadTab { get; init; } = true;

    /// <summary>
    /// When <c>true</c>, automatically registers a custom route on <see cref="IStashAffinityService"/>
    /// that routes items matching any slot in this view to the bound backing tab while affinity is enabled.
    /// </summary>
    public bool AutoRegisterAffinityRoute { get; init; }

    /// <summary>Priority used when <see cref="AutoRegisterAffinityRoute"/> registers on <see cref="IStashAffinityService"/>.</summary>
    public int AffinityRoutePriority { get; init; }

    /// <summary>Optional callback invoked when the player clicks a rendered slot in this view.</summary>
    public Action<StashTabViewSlotInteraction>? OnSlotClicked { get; init; }

    /// <summary>Optional callback invoked when the player toggles the affinity control in the view header.</summary>
    public Action<bool>? OnAffinityToggled { get; init; }
}

/// <summary>
/// Registers a single item type or metadata prefix into a dynamic <see cref="IStashTabViewService"/> view.
/// </summary>
public sealed record StashTabSlotRegistration
{
    /// <summary>Unique registration identifier (case-insensitive).</summary>
    public required string Id { get; init; }

    /// <summary>Target view key (<see cref="StashTabViewDefinition.Key"/>).</summary>
    public required string ViewKey { get; init; }

    /// <summary>Exact <c>BaseItemTypes</c> metadata id to match (for example <c>Metadata/Items/Currency/...</c>).</summary>
    public string? BaseItemTypeId { get; init; }

    /// <summary>Optional metadata path prefix to match when <see cref="BaseItemTypeId"/> is omitted.</summary>
    public string? MetadataPrefix { get; init; }

    /// <summary>Optional section/group label; slots sharing the same group render together under a header.</summary>
    public string? Group { get; init; }

    /// <summary>Optional display label used as tooltip/fallback when item art or base name is unavailable.</summary>
    public string? DisplayName { get; init; }

    /// <summary>Optional effect/description line rendered in blue inside the slot hover tooltip.</summary>
    public string? Description { get; init; }

    /// <summary>
    /// Optional explicit virtual <c>.dds</c> icon path. When omitted, the host resolves the icon from
    /// <c>BaseItemTypes</c> / <c>ItemVisualIdentity.DDSFile</c> using <see cref="BaseItemTypeId"/>.
    /// </summary>
    public string? IconPath { get; init; }

    /// <summary>Ascending display order within the group (tie-broken by registration sequence).</summary>
    public int Order { get; init; }

    /// <summary>Optional custom predicate matching an inventory item into this slot.</summary>
    public Func<HoveredItemInfo, bool>? Matcher { get; init; }
}

/// <summary>Computed layout and occupancy snapshot for a single slot inside a <see cref="StashTabViewLayout"/>.</summary>
/// <param name="Registration">Source registration that produced this slot.</param>
/// <param name="GroupIndex">Zero-based index of the owning group.</param>
/// <param name="Column">Zero-based column index within the group grid.</param>
/// <param name="Row">Zero-based row index within the group grid.</param>
/// <param name="X">Left edge in view-local virtual UI units.</param>
/// <param name="Y">Top edge in view-local virtual UI units.</param>
/// <param name="Width">Socket width in virtual UI units.</param>
/// <param name="Height">Socket height in virtual UI units.</param>
/// <param name="IsOccupied"><c>true</c> when at least one matching item is present in the backing tab.</param>
/// <param name="TotalStackSize">Combined stack count across all matching items in the backing tab.</param>
/// <param name="MatchingItems">Items from the backing tab matched to this slot.</param>
/// <param name="ResolvedIconPath">Resolved virtual <c>.dds</c> icon path (may be empty if unresolved).</param>
/// <param name="ResolvedLabel">Resolved display name/label for tooltip and fallback rendering.</param>
public sealed record StashTabViewSlotState(
    StashTabSlotRegistration Registration,
    int GroupIndex,
    int Column,
    int Row,
    float X,
    float Y,
    float Width,
    float Height,
    bool IsOccupied,
    uint TotalStackSize,
    IReadOnlyList<HoveredItemInfo> MatchingItems,
    string ResolvedIconPath,
    string ResolvedLabel);

/// <summary>Computed group section inside a <see cref="StashTabViewLayout"/>.</summary>
/// <param name="Label">Optional group header text, or <c>null</c> for ungrouped slots.</param>
/// <param name="HeaderY">Top Y coordinate of the group header in view-local virtual UI units.</param>
/// <param name="Slots">Ordered slots belonging to this group.</param>
public sealed record StashTabViewGroupLayout(
    string? Label,
    float HeaderY,
    IReadOnlyList<StashTabViewSlotState> Slots);

/// <summary>Complete auto-reflowed layout for a dynamic stash tab view.</summary>
/// <param name="ViewKey">Canonical view key.</param>
/// <param name="Title">Header title text.</param>
/// <param name="Columns">Resolved number of columns per row.</param>
/// <param name="ContentWidth">Total inner width used for layout in virtual UI units.</param>
/// <param name="ContentHeight">Total inner height consumed by header, groups, and sockets in virtual UI units.</param>
/// <param name="HeaderHeight">Height reserved for the top header bar in virtual UI units.</param>
/// <param name="Groups">Ordered group sections.</param>
/// <param name="Slots">Flattened ordered list of all laid-out slots.</param>
/// <param name="UnmatchedItems">Items in the backing tab that did not match any registered slot.</param>
public sealed record StashTabViewLayout(
    string ViewKey,
    string Title,
    int Columns,
    float ContentWidth,
    float ContentHeight,
    float HeaderHeight,
    IReadOnlyList<StashTabViewGroupLayout> Groups,
    IReadOnlyList<StashTabViewSlotState> Slots,
    IReadOnlyList<HoveredItemInfo> UnmatchedItems);

/// <summary>Payload passed to <see cref="StashTabViewDefinition.OnSlotClicked"/> when a user clicks a slot.</summary>
/// <param name="ViewKey">Canonical view key.</param>
/// <param name="Slot">Clicked slot state and matching items.</param>
/// <param name="Button">Mouse button used for the click.</param>
/// <param name="IsCtrlHeld"><c>true</c> if Ctrl was held during the click.</param>
/// <param name="ActiveTab">Currently active backing stash tab snapshot, if available.</param>
public sealed record StashTabViewSlotInteraction(
    string ViewKey,
    StashTabViewSlotState Slot,
    OverlayMouseButton Button,
    bool IsCtrlHeld,
    StashTabInfo? ActiveTab);

/// <summary>
/// Composable dynamic custom-currency / slotted stash tab view service rendered over a vanilla
/// normal, premium, or quad backing stash tab (<c>game.StashTabViews</c>).
/// </summary>
public interface IStashTabViewService
{
    /// <summary>
    /// Registers or configures a dynamic stash tab view bound to a backing normal, premium, or quad tab.
    /// </summary>
    /// <param name="view">View definition and binding rules.</param>
    /// <returns>Disposable handle that unregisters the view.</returns>
    IDisposable RegisterView(StashTabViewDefinition view);

    /// <summary>
    /// Registers a single item slot into the view identified by <see cref="StashTabSlotRegistration.ViewKey"/>.
    /// Multiple mods may register slots into the same view key; the grid auto-reflows as slots are added or removed.
    /// </summary>
    /// <param name="slot">Slot registration descriptor.</param>
    /// <returns>Disposable handle that unregisters the slot.</returns>
    IDisposable RegisterSlot(StashTabSlotRegistration slot);

    /// <summary>
    /// Registers a batch of item slots and returns a single disposable that unregisters all of them together.
    /// </summary>
    /// <param name="slots">Slot registration descriptors.</param>
    /// <returns>Composite disposable handle.</returns>
    IDisposable RegisterSlots(IEnumerable<StashTabSlotRegistration> slots);

    /// <summary>Returns all explicitly registered view definitions.</summary>
    IReadOnlyList<StashTabViewDefinition> GetRegisteredViews();

    /// <summary>Returns all registered slots for <paramref name="viewKey"/> in display order.</summary>
    IReadOnlyList<StashTabSlotRegistration> GetRegisteredSlots(string viewKey);

    /// <summary>Returns the first registered view definition matching <paramref name="tab"/>, or <c>null</c>.</summary>
    StashTabViewDefinition? FindMatchingView(StashTabInfo? tab);

    /// <summary>Gets whether the lightweight affinity toggle for <paramref name="viewKey"/> is currently enabled.</summary>
    bool IsAffinityEnabled(string viewKey);

    /// <summary>Sets the lightweight affinity toggle state for <paramref name="viewKey"/>.</summary>
    void SetAffinityEnabled(string viewKey, bool enabled);

    /// <summary>
    /// Computes the auto-reflowed grid layout and occupancy state for <paramref name="viewKey"/> given
    /// the available backing grid area in virtual UI units.
    /// </summary>
    /// <param name="viewKey">Target view key.</param>
    /// <param name="panelWidth">Available width in virtual UI units.</param>
    /// <param name="panelHeight">Available height in virtual UI units.</param>
    /// <param name="items">Optional item list from the backing tab.</param>
    /// <returns>Computed layout snapshot, or <c>null</c> if the view has no registered slots.</returns>
    StashTabViewLayout? BuildLayout(
        string viewKey,
        float panelWidth,
        float panelHeight,
        IReadOnlyList<HoveredItemInfo>? items = null);

    /// <summary>Hit-tests a view-local virtual UI point against the slots in <paramref name="layout"/>.</summary>
    /// <param name="layout">Computed layout snapshot.</param>
    /// <param name="localX">X coordinate in view-local virtual UI units.</param>
    /// <param name="localY">Y coordinate in view-local virtual UI units.</param>
    /// <returns>The slot containing the point, or <c>null</c>.</returns>
    StashTabViewSlotState? HitTestSlot(StashTabViewLayout layout, float localX, float localY);
}

internal sealed class NullStashTabViewService : IStashTabViewService
{
    public static readonly NullStashTabViewService Instance = new();

    public IDisposable RegisterView(StashTabViewDefinition view) => NullDisposable.Instance;
    public IDisposable RegisterSlot(StashTabSlotRegistration slot) => NullDisposable.Instance;
    public IDisposable RegisterSlots(IEnumerable<StashTabSlotRegistration> slots) => NullDisposable.Instance;
    public IReadOnlyList<StashTabViewDefinition> GetRegisteredViews() => [];
    public IReadOnlyList<StashTabSlotRegistration> GetRegisteredSlots(string viewKey) => [];
    public StashTabViewDefinition? FindMatchingView(StashTabInfo? tab) => null;
    public bool IsAffinityEnabled(string viewKey) => false;
    public void SetAffinityEnabled(string viewKey, bool enabled) { }
    public StashTabViewLayout? BuildLayout(string viewKey, float panelWidth, float panelHeight, IReadOnlyList<HoveredItemInfo>? items = null) => null;
    public StashTabViewSlotState? HitTestSlot(StashTabViewLayout layout, float localX, float localY) => null;

    private sealed class NullDisposable : IDisposable
    {
        public static readonly NullDisposable Instance = new();
        public void Dispose() { }
    }
}
