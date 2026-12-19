namespace LocalExile.Client.Sdk.Engine;

/// <summary>
/// Insertion mode controlling where an augmented <see cref="TooltipSection"/> is placed relative to stock or other mod sections (SDK 1.6.0+).
/// </summary>
public enum TooltipAugmentMode
{
    /// <summary>Append after stock tooltip sections (default).</summary>
    Append = 0,

    /// <summary>Prepend ahead of appended sections.</summary>
    Prepend = 1,

    /// <summary>Replace previously accumulated sections with this augmenter's sections.</summary>
    Replace = 2,
}

/// <summary>
/// Single styled line inside a stock item tooltip augmentation or custom mod tooltip.
/// </summary>
/// <param name="Text">UTF-8 display text for the line.</param>
/// <param name="Color">Optional <c>.ui</c> color expression (for example <c>Colours.White</c> or <c>rgb(136, 136, 255)</c>).</param>
/// <param name="Centered">Whether the line is horizontally centered.</param>
/// <param name="RgbaColor">Optional packed <c>0xRRGGBBAA</c> color used by native tooltip label injection (<c>0</c> = default stock color).</param>
public sealed record TooltipLine(
    string Text,
    string? Color = null,
    bool Centered = false,
    uint RgbaColor = 0);

/// <summary>
/// Logical section of lines appended to a stock item tooltip or displayed inside a custom tooltip.
/// </summary>
/// <param name="Lines">Ordered text lines rendered inside this section.</param>
/// <param name="PrependSeparator">Whether a native item-popup separator line is inserted before this section.</param>
public sealed record TooltipSection(
    IReadOnlyList<TooltipLine> Lines,
    bool PrependSeparator = true)
{
    /// <summary>Insertion mode for this section when returned by an item tooltip augmenter (SDK 1.6.0+).</summary>
    public TooltipAugmentMode Mode { get; init; } = TooltipAugmentMode.Append;

    /// <summary>Creates a <see cref="TooltipSection"/> from a single line of text.</summary>
    public static TooltipSection SingleLine(string text, string? color = null, bool prependSeparator = true, uint rgbaColor = 0) =>
        new([new TooltipLine(text, color, Centered: false, RgbaColor: rgbaColor)], prependSeparator);
}

/// <summary>
/// Visual presentation style for a custom tooltip rendered by <see cref="ITooltipService"/> (SDK 1.7.0+).
/// </summary>
public enum TooltipStyle
{
    /// <summary>Rich framed tooltip with header title, gold border, and multi-line body sections (default).</summary>
    Rich = 0,

    /// <summary>
    /// Minimal translucent black PoE HUD tooltip bar (<c>argb(236, 0, 0, 0)</c>, no border, centered single line),
    /// matching stock Path of Exile HUD tooltips such as <c>"11 Passive Skill Points available"</c>.
    /// </summary>
    Simple = 1,
}

/// <summary>
/// Complete custom tooltip payload displayed by <see cref="ITooltipService.ShowTooltip"/>,
/// <see cref="ITooltipService.ShowCursorTooltip"/>, or <see cref="ITooltipService.AttachTooltip"/>.
/// </summary>
/// <param name="Title">Header title line displayed at the top of the tooltip (or the single line in <see cref="TooltipStyle.Simple"/> mode).</param>
/// <param name="Sections">Ordered body sections rendered beneath the title.</param>
/// <param name="TitleColor">Optional explicit color expression for the header title.</param>
/// <param name="Rarity">Item rarity tier controlling default header color when <paramref name="TitleColor"/> is omitted.</param>
public sealed record TooltipContent(
    string Title,
    IReadOnlyList<TooltipSection> Sections,
    string? TitleColor = null,
    ItemRarity Rarity = ItemRarity.Normal)
{
    /// <summary>
    /// Whether the tooltip follows the live mouse cursor every frame at offset <c>(+18, +18)</c> VU,
    /// automatically flipping left or above the cursor near viewport edges (SDK 1.7.0+).
    /// When <c>null</c>, <see cref="ITooltipService.AttachTooltip"/> and <see cref="ITooltipService.ShowCursorTooltip"/>
    /// follow the cursor whenever live cursor coordinates are available, while
    /// <see cref="ITooltipService.ShowTooltip"/> remains anchored at the supplied coordinates.
    /// </summary>
    public bool? FollowCursor { get; init; }

    /// <summary>Visual presentation style (<see cref="TooltipStyle.Rich"/> or <see cref="TooltipStyle.Simple"/>) (SDK 1.7.0+).</summary>
    public TooltipStyle Style { get; init; } = TooltipStyle.Rich;

    /// <summary>Optional explicit tooltip width in virtual UI units (<c>null</c> uses the style default or auto-fitted width) (SDK 1.7.0+).</summary>
    public float? Width { get; init; }

    /// <summary>Creates a <see cref="TooltipContent"/> with a single body section built from <paramref name="lines"/>.</summary>
    public static TooltipContent FromLines(
        string title,
        IEnumerable<TooltipLine> lines,
        ItemRarity rarity = ItemRarity.Normal,
        string? titleColor = null)
    {
        ArgumentNullException.ThrowIfNull(lines);
        TooltipLine[] lineArray = [.. lines];
        IReadOnlyList<TooltipSection> sections = lineArray.Length > 0
            ? [new TooltipSection(lineArray, PrependSeparator: true)]
            : [];
        return new TooltipContent(title ?? string.Empty, sections, titleColor, rarity);
    }

    /// <summary>
    /// Creates a minimal PoE HUD-style single-line tooltip (<see cref="TooltipStyle.Simple"/>) with a pure
    /// translucent black backdrop (<c>argb(236, 0, 0, 0)</c>), no border, and centered text (SDK 1.7.0+).
    /// </summary>
    /// <param name="text">Single-line text to display.</param>
    /// <param name="color">Optional color expression (defaults to <c>Colours.White</c>).</param>
    /// <param name="followCursor">Optional cursor-following override (<c>null</c> uses the caller's default).</param>
    public static TooltipContent Simple(string text, string? color = null, bool? followCursor = null) =>
        new(text ?? string.Empty, [], color ?? "Colours.White", ItemRarity.Normal)
        {
            Style = TooltipStyle.Simple,
            FollowCursor = followCursor,
        };
}

/// <summary>
/// Context passed to registered stock item tooltip augmenters when the client builds or rebuilds an <c>ItemPopup</c>
/// (<c>ui.item_popup_rebuild</c>), across all item rarities (including Normal items with no mod sections)
/// and whenever the player toggles Alt for Advanced Mod Descriptions or applies currency.
/// </summary>
/// <param name="Item">Snapshot of the hovered item whose tooltip is being built (including <see cref="HoveredItemInfo.InventoryId"/>, <see cref="HoveredItemInfo.ItemId"/>, and grid coordinates for inventory/stash items).</param>
/// <param name="IsAltHeld"><c>true</c> when Alt (Advanced Mod Descriptions) is currently held.</param>
/// <param name="PopupHandle">Native <c>ItemPopup*</c> pointer, or <see cref="nint.Zero"/> when simulated.</param>
/// <param name="FrameStyle">Native item-popup frame style index (<c>ItemDescription+0x90</c>).</param>
/// <param name="IsCompact">Whether the popup is building in compact mode (<c>ItemDescription+0xf14</c>).</param>
public sealed record ItemTooltipContext(
    HoveredItemInfo Item,
    bool IsAltHeld,
    nint PopupHandle = 0,
    uint FrameStyle = 0,
    bool IsCompact = false);

/// <summary>
/// Stock item tooltip augmentation (<c>ui.item_popup_rebuild</c>) and NativeMods-owned
/// custom anchored tooltip overlay service (<c>game.Tooltips</c>).
/// </summary>
public interface ITooltipService
{
    /// <summary>Whether the NativeMods custom anchored tooltip overlay is currently visible.</summary>
    bool IsCustomTooltipVisible { get; }

    /// <summary>Currently displayed custom tooltip payload, or <c>null</c> when hidden.</summary>
    TooltipContent? ActiveCustomTooltip { get; }

    /// <summary>Top-left corner of the custom tooltip overlay in UI units, after it was moved inside the screen.</summary>
    (float X, float Y) CustomTooltipPosition { get; }

    /// <summary>
    /// Registers a stock item tooltip augmenter invoked on the game thread whenever <c>ItemPopup::Rebuild</c>
    /// builds or rebuilds a hovered item tooltip (for all item rarities, including Normal items with no mod
    /// sections, currency-use updates, and Alt-held Advanced Mod Descriptions rebuilds).
    /// </summary>
    /// <param name="augmenter">Callback returning additional sections to append (or empty/null for no changes).</param>
    /// <param name="priority">Execution priority (lower values run first).</param>
    /// <returns>Disposable handle that unregisters the augmenter.</returns>
    IDisposable RegisterItemTooltipAugmenter(Func<ItemTooltipContext, IReadOnlyList<TooltipSection>> augmenter, int priority = 0);

    /// <summary>
    /// Registers a stock item tooltip augmenter with an explicit default <see cref="TooltipAugmentMode"/>
    /// (<see cref="TooltipAugmentMode.Append"/>, <see cref="TooltipAugmentMode.Prepend"/>, or <see cref="TooltipAugmentMode.Replace"/>) (SDK 1.6.0+).
    /// </summary>
    /// <param name="augmenter">Callback returning sections to apply.</param>
    /// <param name="mode">Default insertion mode applied to returned sections.</param>
    /// <param name="priority">Execution priority (lower values run first).</param>
    IDisposable RegisterItemTooltipAugmenter(
        Func<ItemTooltipContext, IReadOnlyList<TooltipSection>> augmenter,
        TooltipAugmentMode mode,
        int priority = 0) =>
        RegisterItemTooltipAugmenter(ctx =>
        {
            IReadOnlyList<TooltipSection> raw = augmenter(ctx);
            if (raw is null || raw.Count == 0 || mode == TooltipAugmentMode.Append)
            {
                return raw ?? [];
            }

            return [.. raw.Select(s => s with { Mode = mode })];
        }, priority);

    /// <summary>
    /// Displays a custom anchored tooltip with its top-left corner at <c>(screenX, screenY)</c>, moved inside the
    /// screen if it would not fit there. If <see cref="TooltipContent.FollowCursor"/> is <c>true</c>, the tooltip
    /// tracks the mouse cursor smoothly every frame instead.
    /// </summary>
    /// <param name="content">Tooltip title and sections to render. Lines too wide for the tooltip wrap at words; a
    /// title too wide is shortened with "...".</param>
    /// <param name="screenX">X in UI units, the same units as <see cref="IUiControl.Rect"/>.</param>
    /// <param name="screenY">Y in UI units, the same units as <see cref="IUiControl.Rect"/>.</param>
    void ShowTooltip(TooltipContent content, float screenX, float screenY);

    /// <summary>
    /// Displays a cursor-following custom tooltip at the current mouse cursor position (offset <c>(+18, +18)</c> VU,
    /// flipping cleanly near viewport edges) and tracks the cursor every frame until hidden (SDK 1.7.0+).
    /// </summary>
    /// <param name="content">Tooltip payload to render.</param>
    void ShowCursorTooltip(TooltipContent content)
    {
        ArgumentNullException.ThrowIfNull(content);
        ShowTooltip(content.FollowCursor.HasValue ? content : content with { FollowCursor = true }, 0f, 0f);
    }

    /// <summary>Hides the currently visible custom anchored tooltip overlay.</summary>
    void HideTooltip();

    /// <summary>
    /// Binds a dynamic tooltip provider to <paramref name="control"/> so hovering it automatically shows
    /// the returned <see cref="TooltipContent"/> and leaving hides it.
    /// </summary>
    /// <param name="control">Target UI control.</param>
    /// <param name="contentProvider">Callback invoked on hover; returning <c>null</c> keeps the tooltip hidden.</param>
    /// <returns>Disposable handle that detaches the tooltip binding.</returns>
    IDisposable AttachTooltip(IUiControl control, Func<TooltipContent?> contentProvider);

    /// <summary>
    /// Marks any currently displayed stock item tooltip(s) (primary and comparison) dirty so the client
    /// rebuilds them on the next UI tick and re-runs all registered item tooltip augmenters.
    /// Safe to call from any thread (marshals to the game thread when called off-thread).
    /// </summary>
    /// <returns>
    /// <c>true</c> if at least one hovered item tooltip was invalidated (on the game thread) or an invalidation
    /// was queued for the next game-thread drain (when called off-thread); otherwise <c>false</c>.
    /// </returns>
    bool InvalidateHoveredItemTooltip() => false;
}
