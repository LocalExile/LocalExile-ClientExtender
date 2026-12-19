using LocalExile.Client.Sdk.Extend;

namespace LocalExile.Client.Sdk.Engine;

/// <summary>
/// Screen-space rectangle describing a UI control's position and dimensions in 3.29 UI coordinates.
/// </summary>
/// <param name="X">Absolute or layout X coordinate.</param>
/// <param name="Y">Absolute or layout Y coordinate.</param>
/// <param name="Width">Control width.</param>
/// <param name="Height">Control height.</param>
public readonly record struct UiRect(float X, float Y, float Width, float Height);

/// <summary>
/// Anchor placement mode for PoE's native <c>Control::AddTooltip</c> / <c>TextTooltip</c> system.
/// </summary>
public enum NativeTooltipAnchor : byte
{
    /// <summary>Follows the mouse cursor.</summary>
    Mouse = 0,

    /// <summary>Centered above the hovered control (PoE's default; flips left/right if clipped at top).</summary>
    Above = 1,

    /// <summary>Centered below the hovered control.</summary>
    Below = 2,

    /// <summary>Aligned to the left of the hovered control.</summary>
    Left = 3,

    /// <summary>Aligned to the right of the hovered control.</summary>
    Right = 4,

    /// <summary>Centered over the hovered control.</summary>
    Center = 5,
}

/// <summary>
/// Header art and title-color style for PoE's native <c>HeaderedPopup</c> tooltip system
/// (matching PoE's Passive Skill Tree and Item popups).
/// </summary>
public enum NativeTooltipHeaderStyle : byte
{
    /// <summary>Normal item header (<c>ItemsHeaderWhite</c>).</summary>
    Normal = 0,

    /// <summary>Magic item header (<c>ItemsHeaderMagic</c>).</summary>
    Magic = 1,

    /// <summary>Rare item header (<c>ItemsHeaderRareSingleLine</c>).</summary>
    Rare = 2,

    /// <summary>Unique item header (<c>ItemsHeaderUniqueSingleLine</c>).</summary>
    Unique = 3,

    /// <summary>Skill gem header (<c>ItemsHeaderGem</c>).</summary>
    Gem = 4,

    /// <summary>Normal passive skill node header (<c>NormalPassiveHeader</c>).</summary>
    Passive = 5,

    /// <summary>Notable passive skill node header (<c>NotablePassiveHeader</c>).</summary>
    Notable = 6,

    /// <summary>Keystone passive skill node header (<c>KeystonePassiveHeader</c>).</summary>
    Keystone = 7,
}

/// <summary>
/// Provides UTF-8/UTF-16 clipboard access through the Win32 clipboard (or simulated host buffer).
/// </summary>
public interface IClipboardService
{
    /// <summary>Reads the current text on the clipboard, or <c>null</c> if unavailable.</summary>
    string? GetText();

    /// <summary>Writes <paramref name="text"/> onto the clipboard.</summary>
    /// <param name="text">Text to place on the clipboard.</param>
    void SetText(string text);
}

/// <summary>
/// Base abstraction for a node in the client's native <c>.ui</c> control tree.
/// </summary>
public interface IUiControl
{
    /// <summary>The control's <c>id</c> attribute (may be empty for anonymous layout controls).</summary>
    string Id { get; }

    /// <summary>Underlying native <c>UI::Control*</c> pointer, or <see cref="nint.Zero"/> when managed-only.</summary>
    nint NativeHandle => nint.Zero;

    /// <summary>Native primary vtable address (<c>*(uint64_t*)NativeHandle</c>), or <c>0</c> if unavailable.</summary>
    ulong VtableAddress => 0;

    /// <summary>Native numeric tag at <c>Control+0x1d8</c> (for example <c>0xdc35</c> on <c>LeagueCard</c> or <c>0xc004</c> on <c>InventoryItemView</c>).</summary>
    uint Tag => 0;

    /// <summary>The control type name (for example <c>Frame</c>, <c>Label</c>, <c>Button</c>, <c>TextBox</c>, <c>CheckBox</c>).</summary>
    string ControlType { get; }

    /// <summary>The dotted id path of this control relative to its owning window.</summary>
    string Path { get; }

    /// <summary>Gets or sets whether the control is visible.</summary>
    bool Visible { get; set; }

    /// <summary>Gets or sets the control's text or caption.</summary>
    string Text { get; set; }

    /// <summary>
    /// Gets the control's top-left corner on screen (native controls: <c>Control::GetAbsPos</c>) and its size, in UI
    /// units (1600 high). All zeros when it cannot be read.
    /// </summary>
    UiRect Rect { get; }

    /// <summary>Alias for <see cref="Rect"/>.</summary>
    UiRect Bounds => Rect;

    /// <summary>Gets or sets whether the control is enabled for interaction.</summary>
    bool IsEnabled { get; set; }

    /// <summary>
    /// Updates the control's position as the game takes it: relative to where its parent's layout puts the control,
    /// not its top-left corner on screen. For a window loaded at the root, (0, 0) is where the game centres it. Use
    /// <see cref="MoveTo"/> to put the control's top-left corner at a <see cref="Rect"/> position.
    /// </summary>
    void SetPosition(float x, float y);

    /// <summary>
    /// Moves the control so that its <see cref="Rect"/> top-left corner is at <c>(x, y)</c>, in the units of
    /// <see cref="Rect"/>, whatever <see cref="SetPosition"/> is relative to. To centre a control on an area:
    /// <c>control.MoveTo(area.X + ((area.Width - control.Rect.Width) / 2), area.Y + ((area.Height - control.Rect.Height) / 2))</c>.
    /// </summary>
    /// <remarks>
    /// Measures the offset with <see cref="SetPosition"/>(0, 0), <see cref="UpdateLayout"/> and a read of
    /// <see cref="Rect"/> (the game refreshes a control's rect in its layout pass), so call it after
    /// <see cref="SetSize"/> (a root window's offset depends on its size) and again when the parent moves or resizes.
    /// Call it on the game thread (from a UI event, key handler or frame callback); there nothing is drawn between its
    /// steps, so the control does not flash at the measuring position. Checked live on visible controls; call it after
    /// showing a control.
    /// </remarks>
    /// <returns><c>false</c> when the control did not land there right after the move (its position is then still set
    /// to the computed offset). On 3.29.3d a <c>StackLayout</c> child lands and stays where it is moved. When the
    /// rect reads as all zeros at (0, 0) (it cannot be read, or the control has no size yet), it falls back to
    /// <c>SetPosition(x, y)</c> and reports whether the rect then reads as <c>(x, y)</c>; an unreadable rect gives
    /// <c>false</c>.</returns>
    bool MoveTo(float x, float y)
    {
        SetPosition(0f, 0f);
        UpdateLayout();
        UiRect origin = Rect;
        if (origin == default)
        {
            SetPosition(x, y);
            UpdateLayout();
            UiRect fallback = Rect;
            return fallback != default && Math.Abs(fallback.X - x) <= 1.0f && Math.Abs(fallback.Y - y) <= 1.0f;
        }

        float dx = x - origin.X;
        float dy = y - origin.Y;
        SetPosition(dx, dy);
        UpdateLayout();
        UiRect placed = Rect;
        if (Math.Abs(placed.X - x) >= 0.5f || Math.Abs(placed.Y - y) >= 0.5f)
        {
            // PoE's Control::SetPosition floors relative offsets to integer virtual units (floorf).
            // Nudge once toward the nearest achievable integer VU so fractional targets like 988.89 land at 989.
            float targetX = MathF.Round(x);
            float targetY = MathF.Round(y);
            SetPosition(dx + (targetX - placed.X), dy + (targetY - placed.Y));
            UpdateLayout();
            placed = Rect;
        }

        return Math.Abs(placed.X - x) <= 1.0f && Math.Abs(placed.Y - y) <= 1.0f;
    }

    /// <summary>Updates the control's dimensions.</summary>
    void SetSize(float width, float height);

    /// <summary>Updates the control's width (native <c>Control::SetWidth</c> vtable slot 17).</summary>
    void SetWidth(float width) => SetSize(width, Rect.Height);

    /// <summary>Updates the control's height (native <c>Control::SetHeight</c> vtable slot 18).</summary>
    void SetHeight(float height) => SetSize(Rect.Width, height);

    /// <summary>Updates horizontal and vertical layout anchors and offsets (<c>Control+0x158..+0x164</c>).</summary>
    void SetAnchor(byte xAnchor, float xOffset, byte yAnchor, float yOffset) { }

    /// <summary>Enables or disables automatic width sizing on layout controls and checkboxes.</summary>
    void SetAutoWidth(bool enabled) { }

    /// <summary>Triggers a native layout recalculation (<c>Layout::Update</c>) for this control's layout container.</summary>
    void UpdateLayout() { }

    /// <summary>Attaches a child control under this control.</summary>
    void AddChild(IUiControl child);

    /// <summary>Attaches a child control under this control at <paramref name="index"/> (<c>-1</c> appends) (SDK 1.6.0+).</summary>
    void AddChild(IUiControl child, int index) => AddChild(child);

    /// <summary>Detaches a child control from this control.</summary>
    bool RemoveChild(IUiControl child);

    /// <summary>Destroys this control, detaching it from its parent and releasing native resources.</summary>
    void Destroy();

    /// <summary>The parent control, or <c>null</c> for a window root.</summary>
    IUiControl? Parent { get; }

    /// <summary>Ordered child controls directly under this control.</summary>
    IReadOnlyList<IUiControl> Children { get; }

    /// <summary>Returns the live ordered child controls (enumerating native stock children at <c>+0xb8</c> when backed by a native control).</summary>
    IReadOnlyList<IUiControl> GetChildren() => Children;

    /// <summary>Key-value properties parsed from the <c>.ui</c> layout or set dynamically at runtime.</summary>
    IReadOnlyDictionary<string, string> Properties { get; }

    /// <summary>Reads a raw property value by name, or <c>null</c> if unset.</summary>
    string? GetProperty(string name);

    /// <summary>Sets a raw property value by name.</summary>
    void SetProperty(string name, string value);

    /// <summary>Finds a descendant control by dotted id path (for example <c>body.buttons.plant</c>) or direct id.</summary>
    IUiControl? Find(string idPath);

    /// <summary>Finds a descendant control by dotted id path and casts it to <typeparamref name="T"/>.</summary>
    /// <typeparam name="T">Expected control interface.</typeparam>
    /// <param name="idPath">Dotted id path or descendant id.</param>
    T? Find<T>(string idPath) where T : class, IUiControl;

    /// <summary>Finds a descendant control by dotted id path or throws <see cref="KeyNotFoundException"/> if absent or wrong type.</summary>
    /// <typeparam name="T">Expected control interface.</typeparam>
    /// <param name="idPath">Dotted id path or descendant id.</param>
    T Require<T>(string idPath) where T : class, IUiControl;

    /// <summary>
    /// Attaches or updates a native PoE <c>TextTooltip</c> on this control using PoE's native
    /// <c>Control::AddTooltip</c> system. Passing <c>null</c> or an empty string removes any existing
    /// native tooltip at <paramref name="anchor"/>.
    /// </summary>
    /// <param name="poeMarkup">PoE rich-text markup (for example <c>&lt;title&gt;{...}</c>, <c>&lt;magicitem&gt;{...}</c>, <c>&lt;unmet&gt;{...}</c>), or <c>null</c>/empty to clear.</param>
    /// <param name="anchor">Placement anchor relative to this control (defaults to <see cref="NativeTooltipAnchor.Above"/>).</param>
    /// <param name="maxWidth">Optional maximum tooltip width in virtual UI units (<c>0</c> keeps PoE's default).</param>
    /// <returns><c>true</c> if the native tooltip was attached, updated, or cleared; otherwise <c>false</c>.</returns>
    bool SetNativeTooltip(string? poeMarkup, NativeTooltipAnchor anchor = NativeTooltipAnchor.Above, float maxWidth = 0f) => false;

    /// <summary>
    /// Attaches or updates a native PoE <c>HeaderedPopup</c> tooltip (the real Passive Skill Tree / Item
    /// framed three-part header banner + dark body popup) on this control via PoE's native
    /// <c>Control::AddTooltip</c> system. Passing an empty <paramref name="title"/> removes any existing
    /// native tooltip at <paramref name="anchor"/>.
    /// </summary>
    /// <param name="title">Header title text (plain text is automatically wrapped in PoE's header size tag).</param>
    /// <param name="bodyMarkup">Optional PoE rich-text markup rendered in the framed body underneath the header.</param>
    /// <param name="style">Ornate three-part header art and title-color style (defaults to <see cref="NativeTooltipHeaderStyle.Passive"/>).</param>
    /// <param name="anchor">Placement anchor relative to this control (defaults to <see cref="NativeTooltipAnchor.Above"/>).</param>
    /// <param name="maxWidth">Maximum body width in virtual UI units (defaults to <c>460</c>).</param>
    /// <returns><c>true</c> if the native header tooltip was attached, updated, or cleared; otherwise <c>false</c>.</returns>
    bool SetNativeHeaderTooltip(
        string title,
        string? bodyMarkup,
        NativeTooltipHeaderStyle style = NativeTooltipHeaderStyle.Passive,
        NativeTooltipAnchor anchor = NativeTooltipAnchor.Above,
        float maxWidth = 460f) => false;

    /// <summary>
    /// Attaches a genuine native PoE <c>ItemPopup</c> tooltip (identical to hovering an item in Inventory,
    /// Equipment, or Stash) for the live client item entity identified by (<paramref name="inventoryId"/>,
    /// <paramref name="itemId"/>) on this control via PoE's native <c>Control::AddTooltip</c> system.
    /// </summary>
    /// <param name="inventoryId">Live PoE inventory ID containing the item (personal, guild, or trade).</param>
    /// <param name="itemId">Item ID within <paramref name="inventoryId"/>.</param>
    /// <param name="anchor">Placement anchor relative to this control (defaults to <see cref="NativeTooltipAnchor.Above"/>).</param>
    /// <returns><c>true</c> if the native item tooltip was created and attached (or queued onto the game thread); otherwise <c>false</c>.</returns>
    bool SetNativeItemTooltip(
        uint inventoryId,
        uint itemId,
        NativeTooltipAnchor anchor = NativeTooltipAnchor.Above) => false;

    /// <summary>
    /// Removes and destroys any native PoE tooltip attached to this control for <paramref name="anchor"/>.
    /// </summary>
    /// <param name="anchor">Anchor slot to clear (defaults to <see cref="NativeTooltipAnchor.Above"/>).</param>
    /// <returns><c>true</c> if the native tooltip removal call succeeded; otherwise <c>false</c>.</returns>
    bool ClearNativeTooltip(NativeTooltipAnchor anchor = NativeTooltipAnchor.Above) => false;
}

/// <summary>
/// Interactive push button control (<c>Button</c> in <c>.ui</c>).
/// </summary>
public interface IButton : IUiControl
{
    /// <summary>Gets or sets whether the button responds to clicks.</summary>
    bool Enabled { get; set; }

    /// <summary>Raised on the game thread when the player clicks the button.</summary>
    event Action? Clicked;

    /// <summary>Programmatically triggers the button's click event if enabled and visible.</summary>
    void Click();

    /// <summary>
    /// Enables or disables PoE's native button flashing pulse (<c>BasicButton::SetFlashing</c>),
    /// pulsing opacity between 0.50 and 1.00 identical to stock <c>available_points_button</c>.
    /// </summary>
    /// <param name="enabled"><c>true</c> to start flashing; <c>false</c> to stop and restore saved opacity.</param>
    /// <returns><c>true</c> if the native call succeeded; otherwise <c>false</c>.</returns>
    bool SetFlashing(bool enabled) => false;
}

/// <summary>
/// Text display control (<c>Label</c> in <c>.ui</c>).
/// </summary>
public interface ILabel : IUiControl
{
    /// <summary>Gets or sets the label's foreground color expression (for example <c>Colours.White</c> or <c>rgb(164, 221, 124)</c>).</summary>
    string? ForegroundColor { get; set; }

    /// <summary>Sets the label's foreground text color using a packed <c>0xRRGGBBAA</c> value (SDK 1.6.0+).</summary>
    void SetForegroundColorRgba(uint rgba) { }
}

/// <summary>
/// Editable text input control (<c>TextBox</c> in <c>.ui</c>).
/// </summary>
public interface ITextBox : IUiControl
{
    /// <summary>Gets or sets the maximum character length allowed, or 0 for unlimited.</summary>
    int MaxLength { get; set; }

    /// <summary>Raised when the text box content changes.</summary>
    event Action<string>? TextChanged;

    /// <summary>Raised when the user presses Enter inside the text box.</summary>
    event Action<string>? Submitted;

    /// <summary>Programmatically raises <see cref="Submitted"/> with the current text.</summary>
    void Submit();
}

/// <summary>
/// Toggleable check box control (<c>CheckBox</c> in <c>.ui</c>).
/// </summary>
public interface ICheckBox : IUiControl
{
    /// <summary>Gets or sets whether the check box is checked.</summary>
    bool IsChecked { get; set; }

    /// <summary>Alias for <see cref="IsChecked"/>.</summary>
    bool Checked
    {
        get => IsChecked;
        set => IsChecked = value;
    }

    /// <summary>Raised when <see cref="IsChecked"/> changes.</summary>
    event Action<bool>? CheckedChanged;
}

/// <summary>
/// A top-level mod window loaded from a <c>.ui</c> layout file.
/// </summary>
public interface IUiWindow : IUiControl, IDisposable
{
    /// <summary>The virtual game path from which this window was loaded.</summary>
    string SourcePath { get; }

    /// <summary>Gets whether the window is currently open and attached to the UI tree.</summary>
    bool IsOpen { get; }

    /// <summary>Raised when the window is closed.</summary>
    event Action? Closed;

    /// <summary>Reloads this window's control tree from its <see cref="SourcePath"/> overlay.</summary>
    void Reload();

    /// <summary>Closes and detaches this window from the UI tree.</summary>
    void Close();

    /// <summary>Gets or sets whether this window can be dragged by the player with the left mouse button (SDK 1.7.0+).</summary>
    bool IsDraggable { get => false; set { } }

    /// <summary>
    /// Optional child control defining the draggable handle region when <see cref="IsDraggable"/> is <c>true</c>.
    /// When <c>null</c>, the top 44 virtual UI units of the window act as the title-bar drag region (SDK 1.7.0+).
    /// </summary>
    IUiControl? DragHandle { get => null; set { } }

    /// <summary>Gets whether the player is currently dragging this window (SDK 1.7.0+).</summary>
    bool IsDragging => false;

    /// <summary>
    /// Configures whether this window can be dragged with the left mouse button (SDK 1.7.0+).
    /// When <paramref name="dragHandle"/> is <c>null</c>, the top 44 virtual UI units of the window act as the
    /// drag title bar while automatically skipping interactive child controls such as Close buttons.
    /// </summary>
    /// <param name="enabled"><c>true</c> to enable dragging; <c>false</c> to disable and cancel any active drag.</param>
    /// <param name="dragHandle">Optional explicit drag-handle control inside the window.</param>
    void SetDraggable(bool enabled, IUiControl? dragHandle = null)
    {
        DragHandle = dragHandle;
        IsDraggable = enabled;
    }

    /// <summary>
    /// Brings this window to the topmost Z-order among its parent's children so it renders in front of sibling windows (SDK 1.7.0+).
    /// </summary>
    /// <returns><c>true</c> if the window is now topmost (or was already topmost); otherwise <c>false</c>.</returns>
    bool BringToFront() => false;
}

/// <summary>
/// High-level service for loading <c>.ui</c> layouts, managing mod windows, and registering custom UI control types.
/// </summary>
public interface IUiService
{
    /// <summary>Currently open mod windows.</summary>
    IReadOnlyCollection<IUiWindow> OpenWindows { get; }

    /// <summary>Returns the live native UI root control, or <c>null</c> if unavailable.</summary>
    IUiControl? GetRootControl();

    /// <summary>Wraps a raw native <c>UI::Control*</c> handle into a live <see cref="IUiControl"/> node, or returns <c>null</c> for <see cref="nint.Zero"/>.</summary>
    /// <param name="nativeHandle">Raw native control pointer.</param>
    IUiControl? WrapControl(nint nativeHandle) => null;

    /// <summary>Loads a <c>.ui</c> file through the file overlay and attaches a new isolated window to the active UI root.</summary>
    /// <param name="virtualPath">Virtual path to the <c>.ui</c> layout (for example <c>Metadata/UI/Mods/Garden/Stockpile.ui</c>).</param>
    /// <param name="windowId">Optional explicit window identifier; defaults to the root control id or filename.</param>
    /// <returns>The loaded window handle.</returns>
    IUiWindow Load(string virtualPath, string? windowId = null);

    /// <summary>Loads a <c>.ui</c> layout and attaches it directly as a child of <paramref name="parent"/>.</summary>
    /// <param name="parent">Parent control receiving the loaded child window.</param>
    /// <param name="virtualPath">Virtual path to the <c>.ui</c> layout.</param>
    /// <param name="windowId">Optional explicit window identifier.</param>
    /// <returns>The loaded child window handle.</returns>
    IUiWindow CreateWindowInto(IUiControl parent, string virtualPath, string? windowId = null);

    /// <summary>Retrieves an open window by its identifier, or <c>null</c> if not open.</summary>
    IUiWindow? GetWindow(string windowId);

    /// <summary>Closes an open window by its identifier.</summary>
    /// <returns><c>true</c> if the window existed and was closed.</returns>
    bool CloseWindow(string windowId);

    /// <summary>Reloads an open window from disk/overlay by its identifier.</summary>
    void ReloadWindow(string windowId);

    /// <summary>Registers a custom UI control type usable in <c>.ui</c> layouts.</summary>
    /// <typeparam name="TControl">Custom control implementation with a parameterless constructor.</typeparam>
    /// <param name="controlTypeName">Type name referenced by <c>begin &lt;TypeName&gt;</c> in <c>.ui</c> files.</param>
    IDisposable RegisterControl<TControl>(string controlTypeName) where TControl : class, ICustomUiControl, new();

    /// <summary>Registers a custom UI control factory usable in <c>.ui</c> layouts.</summary>
    /// <param name="controlTypeName">Type name referenced by <c>begin &lt;TypeName&gt;</c> in <c>.ui</c> files.</param>
    /// <param name="factory">Factory producing a new control instance.</param>
    IDisposable RegisterControl(string controlTypeName, Func<ICustomUiControl> factory);

    /// <summary>Dynamically creates a slab-pooled native UI control of <paramref name="kind"/> and attaches it under <paramref name="parent"/>.</summary>
    /// <param name="parent">Parent control receiving the newly created child.</param>
    /// <param name="kind">Built-in 3.29 control kind to instantiate.</param>
    /// <param name="id">Optional control identifier.</param>
    IUiControl CreateControl(IUiControl parent, UiControlKind kind, string? id = null);

    /// <summary>Dynamically creates a <c>Frame</c> container under <paramref name="parent"/>.</summary>
    IUiControl CreateFrame(IUiControl parent, string? id = null);

    /// <summary>Dynamically creates a <c>Label</c> under <paramref name="parent"/> with optional initial <paramref name="text"/>.</summary>
    ILabel CreateLabel(IUiControl parent, string text = "", string? id = null);

    /// <summary>Dynamically creates a <c>Button</c> under <paramref name="parent"/> with optional initial <paramref name="text"/>.</summary>
    IButton CreateButton(IUiControl parent, string text = "", string? id = null);

    /// <summary>Dynamically creates a <c>Picture</c> under <paramref name="parent"/> with an optional virtual texture path.</summary>
    IPicture CreatePicture(IUiControl parent, string? texturePath = null, string? id = null);

    /// <summary>Dynamically creates a <c>ScrollableFrame</c> under <paramref name="parent"/>.</summary>
    IScrollableFrame CreateScrollableFrame(IUiControl parent, string? id = null);

    /// <summary>Dynamically creates a <c>TabContainer</c> under <paramref name="parent"/>.</summary>
    ITabContainer CreateTabContainer(IUiControl parent, string? id = null);

    /// <summary>Dynamically creates a <c>ComboBox</c> under <paramref name="parent"/>.</summary>
    IComboBox CreateComboBox(IUiControl parent, string? id = null);

    /// <summary>Dynamically creates a <c>ControlListBox</c> under <paramref name="parent"/>.</summary>
    IListBox CreateListBox(IUiControl parent, string? id = null);

    /// <summary>Creates a slab-safe composite <see cref="IUiItemGrid"/> attached under <paramref name="parent"/>.</summary>
    /// <param name="parent">Parent control receiving the item grid.</param>
    /// <param name="options">Grid dimensions, cell size, and tooltip behavior options.</param>
    /// <param name="id">Optional control identifier.</param>
    IUiItemGrid CreateItemGrid(IUiControl parent, UiItemGridOptions options, string? id = null);

    /// <summary>Creates a slab-safe composite <see cref="IUiItemGrid"/> with the specified dimensions and cell size.</summary>
    IUiItemGrid CreateItemGrid(IUiControl parent, int columns, int rows, float cellSize = 48f, string? id = null) =>
        CreateItemGrid(parent, new UiItemGridOptions(columns, rows, cellSize), id);

    /// <summary>
    /// Gets whether 6-socket compact icon scaling on small items (such as 2×2 helmets/gloves/boots or 1×3 weapons with 5–6 sockets)
    /// is currently enabled. Defaults to <c>false</c> and resets automatically when owning mods unload or disconnect.
    /// </summary>
    bool IsCompactSocketsEnabled => false;

    /// <summary>
    /// Enables or disables 6-socket compact icon scaling on <c>SocketOverlay</c> so 5–6 sockets fit cleanly inside
    /// 2×2 and 1×3 item rects without overflowing adjacent inventory cells.
    /// Automatically disabled when the owning mod unloads.
    /// </summary>
    /// <param name="enabled"><c>true</c> to opt into compact socket layout; <c>false</c> to release this mod's opt-in.</param>
    void SetCompactSocketsEnabled(bool enabled) { }
}
