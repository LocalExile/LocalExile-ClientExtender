namespace LocalExile.Client.Sdk.Engine;

/// <summary>
/// Built-in 3.29 native UI control kinds supported for programmatic creation via <see cref="IUiService.CreateControl(IUiControl, UiControlKind, string?)"/>.
/// All controls are allocated through the engine's slab-pooled factories so <see cref="IUiControl.Destroy"/>
/// releases them safely through <c>Control::ReleaseOrDestroy</c>.
/// </summary>
public enum UiControlKind
{
    /// <summary>Unrecognized or unclassified native control kind (SDK 1.6.0+).</summary>
    Unknown = -1,

    /// <summary>Generic container frame (<c>UI::Controls::Frame</c>).</summary>
    Frame = 0,

    /// <summary>Text display label (<c>UI::Controls::Label</c>).</summary>
    Label = 1,

    /// <summary>Interactive push button (<c>UI::Controls::Button</c>).</summary>
    Button = 2,

    /// <summary>Editable text box (<c>UI::Controls::TextBox</c>).</summary>
    TextBox = 3,

    /// <summary>Toggleable check box (<c>UI::Controls::CheckBox</c>).</summary>
    CheckBox = 4,

    /// <summary>Texture/image display control (<c>UI::Controls::Picture</c>).</summary>
    Picture = 5,

    /// <summary>Linear vertical/horizontal stack layout (<c>Layout::StackLayout</c>).</summary>
    StackLayout = 6,

    /// <summary>Scrollable viewport container (<c>UI::Controls::ScrollableFrame</c>).</summary>
    ScrollableFrame = 7,

    /// <summary>Multi-tab container (<c>UI::Controls::TabContainer</c>).</summary>
    TabContainer = 8,

    /// <summary>Dropdown selection combo box (<c>UI::Controls::ComboBox</c>).</summary>
    ComboBox = 9,

    /// <summary>Scrollable selectable control list (<c>UI::Controls::ControlListBox</c>).</summary>
    ListBox = 10,

    /// <summary>Scroll bar control (<c>UI::Controls::ScrollBar</c>) (SDK 1.6.0+).</summary>
    ScrollBar = 11,

    /// <summary>Flow layout container (<c>Layout::FlowLayout</c>) (SDK 1.6.0+).</summary>
    FlowLayout = 12,

    /// <summary>Stock item hover popup (<c>UI::Controls::ItemPopup</c>) (SDK 1.6.0+).</summary>
    ItemPopup = 13,

    /// <summary>Stock tooltip bubble control (SDK 1.6.0+).</summary>
    TooltipBubble = 14,

    /// <summary>Ground world-item label control (SDK 1.6.0+).</summary>
    WorldItemLabel = 15,
}

/// <summary>
/// Native image/texture display control (<c>Picture</c> in <c>.ui</c>).
/// Supports loading any stock or Route-A overlaid <c>.dds</c> / <c>Art/2DArt/UIImages/...</c> texture path.
/// </summary>
public interface IPicture : IUiControl
{
    /// <summary>Most recently assigned texture path, or <c>null</c> if none is set.</summary>
    string? TexturePath { get; }

    /// <summary>
    /// Binds a stock or overlaid virtual texture path to this picture control.
    /// </summary>
    /// <param name="texturePath">Virtual texture path (for example <c>Art/2DArt/UIImages/InGame/Icon.dds</c>).</param>
    /// <param name="resizeToImage">When <c>true</c>, resizes the control to match the loaded texture's native dimensions.</param>
    void SetTexture(string texturePath, bool resizeToImage = false);
}

/// <summary>
/// Stock image button control (<c>ImageButton</c> in <c>.ui</c>), a Button-derived clickable control.
/// Dynamically created instances expose <see cref="IClickableControl.Clicked"/> on the game thread and support
/// programmatic <see cref="IClickableControl.Click"/>.
/// </summary>
public interface IImageButton : IClickableControl
{
}

/// <summary>
/// Scrollable viewport frame (<c>ScrollableFrame</c> in <c>.ui</c>).
/// </summary>
public interface IScrollableFrame : IUiControl
{
    /// <summary>Current vertical scroll offset.</summary>
    float ScrollOffset { get; }

    /// <summary>Maximum vertical scroll offset.</summary>
    float MaxScrollOffset { get; }

    /// <summary>Container control that holds scrollable child controls.</summary>
    IUiControl ContentContainer { get; }

    /// <summary>Sets the current vertical scroll offset (clamped to <c>[0, MaxScrollOffset]</c>).</summary>
    /// <param name="offset">Desired vertical scroll offset.</param>
    void SetScrollOffset(float offset);

    /// <summary>Updates the scrollable range and refreshes native scrollbar thumb bounds.</summary>
    /// <param name="maxScrollOffset">Maximum scroll offset (&gt;= 0).</param>
    void SetMaxScrollOffset(float maxScrollOffset) { }

    /// <summary>Recomputes native content bounds and scrollbar layout.</summary>
    void UpdateContentBounds() => UpdateLayout();
}

/// <summary>
/// Multi-tab container control (<c>TabContainer</c> in <c>.ui</c>).
/// </summary>
public interface ITabContainer : IUiControl
{
    /// <summary>Total number of tabs currently in this container.</summary>
    int TabCount { get; }

    /// <summary>Zero-based index of the currently active tab, or <c>-1</c> if no tab is active.</summary>
    int ActiveTabIndex { get; }

    /// <summary>Selects the tab at <paramref name="index"/> and raises <see cref="ActiveTabChanged"/> if changed.</summary>
    /// <param name="index">Zero-based tab index.</param>
    void SelectTab(int index);

    /// <summary>
    /// Appends a new tab with the given caption and optional icon, returning the tab's content container control.
    /// </summary>
    /// <param name="title">Display caption for the tab header.</param>
    /// <param name="iconPath">Optional virtual texture path for the tab header icon.</param>
    /// <param name="hidden">Whether the newly added tab starts hidden.</param>
    /// <returns>The content container <see cref="IUiControl"/> for the new tab.</returns>
    IUiControl AddTab(string title, string? iconPath = null, bool hidden = false);

    /// <summary>
    /// Appends a new tab with optional native colours. <paramref name="backgroundColor"/> tints the tab button's
    /// background/base colour (native <c>TabButton+0x330</c>); <paramref name="foregroundColor"/> overrides the
    /// tab caption's text colour (native <c>TabButton+0x334</c>). Colours are packed <c>0xAARRGGBB</c>;
    /// <c>null</c> leaves that colour at the game's default. The game applies the foreground override when the
    /// tab's visual state updates (hover/select). Requires a shim/host that supports tab colour overrides.
    /// </summary>
    /// <param name="title">Display caption for the tab header.</param>
    /// <param name="iconPath">Optional virtual texture path for the tab header icon.</param>
    /// <param name="hidden">Whether the newly added tab starts hidden.</param>
    /// <param name="backgroundColor">Optional background/tint colour, packed <c>0xAARRGGBB</c>.</param>
    /// <param name="foregroundColor">Optional caption text colour, packed <c>0xAARRGGBB</c>.</param>
    /// <returns>The content container <see cref="IUiControl"/> for the new tab.</returns>
    IUiControl AddTab(
        string title,
        string? iconPath,
        bool hidden,
        uint? backgroundColor,
        uint? foregroundColor)
    {
        int countBefore = TabCount;
        IUiControl page = AddTab(title, iconPath, hidden);
        // Only recolour the tab this call actually appended; a failed/ignored AddTab must never touch the previous tab.
        if ((backgroundColor.HasValue || foregroundColor.HasValue) && TabCount == countBefore + 1)
        {
            _ = TrySetTabColors(TabCount - 1, backgroundColor, foregroundColor);
        }

        return page;
    }

    /// <summary>
    /// Updates the colours of an existing tab by zero-based index. <paramref name="backgroundColor"/> writes the
    /// native button background/tint colour; <paramref name="foregroundColor"/> writes the caption text colour.
    /// Pass <c>null</c> for a colour to leave that field unchanged. Returns <c>false</c> when the host does not
    /// support colour overrides or the index is out of range.
    /// </summary>
    /// <param name="index">Zero-based tab index.</param>
    /// <param name="backgroundColor">Background/tint colour packed <c>0xAARRGGBB</c>, or <c>null</c> to keep it.</param>
    /// <param name="foregroundColor">Caption text colour packed <c>0xAARRGGBB</c>, or <c>null</c> to keep it.</param>
    bool TrySetTabColors(int index, uint? backgroundColor, uint? foregroundColor) => false;

    /// <summary>Removes all tabs from this container.</summary>
    void ClearTabs();

    /// <summary>Raised on the game thread when the active tab index changes.</summary>
    event Action<int>? ActiveTabChanged;
}

/// <summary>
/// Dropdown selection combo box control (<c>ComboBox</c> in <c>.ui</c>).
/// </summary>
public interface IComboBox : IUiControl
{
    /// <summary>Number of items currently in the dropdown.</summary>
    int ItemCount { get; }

    /// <summary>Gets or sets the zero-based selected item index, or <c>-1</c> when nothing is selected.</summary>
    int SelectedIndex { get; set; }

    /// <summary>Gets the text of the currently selected item, or <c>null</c> if none is selected.</summary>
    string? SelectedText { get; }

    /// <summary>Ordered item display strings currently populated in the combo box.</summary>
    IReadOnlyList<string> Items { get; }

    /// <summary>
    /// Whether the combo box's dropdown list is open right now. The game closes it when an item is picked, when the
    /// combo box is clicked again, and on a click elsewhere. <c>false</c> when it cannot be read: the combo box has no
    /// native control, the host is older than this property, or the native shim is older than the host.
    /// </summary>
    /// <remarks>Read on the game thread (from a UI event, key handler or frame callback).</remarks>
    bool IsDropDownOpen => false;

    /// <summary>
    /// Closes the dropdown list if it is open, the way a click elsewhere does: the combo box loses the UI focus and the
    /// game closes the list as it does on that click. Returns <c>true</c> when the list was open and is
    /// now closed; <c>false</c> when it was not open or could not be closed (no native control, or a host or native
    /// shim older than this method).
    /// </summary>
    /// <remarks>
    /// Call on the game thread (from a UI event, key handler or frame callback). The game commits the item highlighted
    /// in the list as it closes, so <see cref="SelectionChanged"/> can be raised before this returns. Afterwards no
    /// control has the UI focus (a real click elsewhere gives it to the clicked control).
    /// </remarks>
    bool CloseDropDown() => false;

    /// <summary>
    /// Height of the dropdown list, in the same 1600-high virtual UI units as the <c>drop_height</c> property of a
    /// <c>.ui</c> file (the game's default is 100). Set it while the list is closed; it applies when the list opens. Reads as
    /// <c>0</c> and ignores sets when it cannot be accessed: the combo box has no native control, or the host or
    /// native shim is older than this property.
    /// </summary>
    /// <remarks>Use on the game thread (from a UI event, key handler or frame callback).</remarks>
    /// <exception cref="System.ArgumentOutOfRangeException">The value set is zero or negative.</exception>
    int DropDownHeight
    {
        get => 0;
        set => System.ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
    }

    /// <summary>
    /// Appends a selectable item to the dropdown and returns its zero-based index.
    /// </summary>
    /// <param name="text">Item display text.</param>
    /// <param name="enabled">Whether the item is selectable.</param>
    /// <param name="tag">Optional user-defined 32-bit tag.</param>
    /// <returns>Zero-based index of the added item.</returns>
    int AddItem(string text, bool enabled = true, uint tag = 0);

    /// <summary>Removes all items and resets <see cref="SelectedIndex"/> to <c>-1</c>.</summary>
    void ClearItems();

    /// <summary>Raised on the game thread when <see cref="SelectedIndex"/> changes.</summary>
    event Action<int>? SelectionChanged;
}

/// <summary>
/// Scrollable selectable list of child controls (<c>ControlListBox</c> in <c>.ui</c>).
/// </summary>
public interface IListBox : IUiControl
{
    /// <summary>Number of items currently in the list box.</summary>
    int ItemCount { get; }

    /// <summary>Gets or sets the zero-based selected item index, or <c>-1</c> when no item is selected.</summary>
    int SelectedIndex { get; set; }

    /// <summary>Ordered child item controls currently in the list box.</summary>
    IReadOnlyList<IUiControl> Items { get; }

    /// <summary>
    /// Inserts <paramref name="child"/> at <paramref name="index"/> (clamped to <see cref="ItemCount"/> for append).
    /// </summary>
    /// <param name="index">Zero-based insertion index.</param>
    /// <param name="child">Child control representing the list row.</param>
    /// <param name="userData">Optional 64-bit user data stored alongside the native list entry.</param>
    /// <returns><c>true</c> if the item was inserted.</returns>
    bool InsertItem(int index, IUiControl child, ulong userData = 0);

    /// <summary>Appends <paramref name="child"/> to the end of the list box.</summary>
    bool AddItem(IUiControl child, ulong userData = 0) => InsertItem(ItemCount, child, userData);

    /// <summary>Removes all items and clears the selection.</summary>
    void ClearItems();

    /// <summary>Clears the current selection, setting <see cref="SelectedIndex"/> to <c>-1</c>.</summary>
    void ClearSelection();

    /// <summary>Raised on the game thread when <see cref="SelectedIndex"/> changes.</summary>
    event Action<int>? SelectionChanged;
}
