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

/// <summary>Width and height in 1600-high virtual UI units, for example a measured native text size.</summary>
/// <param name="Width">Measured width.</param>
/// <param name="Height">Measured height.</param>
public readonly record struct UiSize(float Width, float Height);

/// <summary>Native label text alignment values matching the <c>.ui</c> <c>text_align</c> property.</summary>
public enum UiTextAlign
{
    /// <summary>Top-left aligned text.</summary>
    TopLeft = 0,
    /// <summary>Top-centre aligned text.</summary>
    TopCentre = 1,
    /// <summary>Top-right aligned text.</summary>
    TopRight = 2,
    /// <summary>Middle-left aligned text (default for most PoE labels).</summary>
    MiddleLeft = 3,
    /// <summary>Middle-centre aligned text.</summary>
    MiddleCentre = 4,
    /// <summary>Middle-right aligned text.</summary>
    MiddleRight = 5,
    /// <summary>Bottom-left aligned text.</summary>
    BottomLeft = 6,
    /// <summary>Bottom-centre aligned text.</summary>
    BottomCentre = 7,
    /// <summary>Bottom-right aligned text.</summary>
    BottomRight = 8,
}

/// <summary>Button state art slot used by <see cref="IUiControl.SetButtonImage"/>.</summary>
public enum UiButtonImageState
{
    /// <summary>Normal (idle) state image; equivalent to the <c>.ui</c> <c>normal_image</c> property.</summary>
    Normal = 0,
    /// <summary>Hovered state image; equivalent to <c>.ui</c> <c>hover_image</c>.</summary>
    Hover = 1,
    /// <summary>Pressed state image; equivalent to <c>.ui</c> <c>pressed_image</c>.</summary>
    Pressed = 2,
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

    /// <summary>
    /// Gets whether this control wrapper is still live (not destroyed and not invalidated by a HUD/InGameUI rebuild).
    /// Mutators safely no-op when <c>false</c> due to native invalidation.
    /// </summary>
    bool IsValid => true;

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

    /// <summary>
    /// Binds a native UI font face to this control's base text style. <paramref name="fontId"/> accepts
    /// <c>Fonts.&lt;id&gt;</c>, <c>Fonts["Set"].&lt;id&gt;</c>, or a bare font id declared in the client's
    /// <c>Metadata/UI/UISettings.xml</c> (including custom <c>nativeClient.uiFonts</c> entries).
    /// </summary>
    /// <param name="fontId">Font identifier, for example <c>Fonts.Normal</c>, <c>Fonts[ "TextBox" ].Normal</c>, <c>Fonts.UiShowcaseTitle</c>, or <c>Normal</c>.</param>
    /// <param name="fontSize">Point size in virtual units, or <c>0</c> to keep the font face's declared default size (1–512 otherwise).</param>
    /// <returns><c>true</c> when the native style was applied (or recorded on a managed-only control); <c>false</c> when the font id is unavailable or the native call failed.</returns>
    bool SetFont(string fontId, float fontSize = 0f) => false;

    /// <summary>
    /// Changes the point size of this control's current native font style without changing its font face.
    /// </summary>
    /// <param name="fontSize">Point size in virtual units (1–512).</param>
    /// <returns><c>true</c> when the native style was updated (or recorded on a managed-only control).</returns>
    bool SetFontSize(float fontSize) => false;

    /// <summary>
    /// Changes the control's native background colour at runtime (the same style field as <c>.ui</c>
    /// <c>background_colour</c>), useful for selected rows, active tabs, and toggles.
    /// </summary>
    /// <param name="rgba">Packed colour in the SDK's <c>0xRRGGBBAA</c> convention (see <see cref="UiShape.PackRgba"/>).</param>
    /// <returns><c>true</c> when applied (or recorded on a managed-only control); <c>false</c> when the native shim is older than the host or the control cannot be styled.</returns>
    bool SetBackgroundColorRgba(uint rgba) => false;

    /// <summary>
    /// Changes the control's native pixel border colour at runtime (the same style field as <c>.ui</c>
    /// <c>pixel_border_colour</c>).
    /// </summary>
    /// <param name="rgba">Packed colour in the SDK's <c>0xRRGGBBAA</c> convention.</param>
    /// <returns><c>true</c> when applied (or recorded on a managed-only control); <c>false</c> when the native shim is older than the host or the control cannot be styled.</returns>
    bool SetBorderColorRgba(uint rgba) => false;

    /// <summary>Changes the control's native foreground/text style colour at runtime (the same field as <c>.ui</c> <c>foreground_colour</c>).</summary>
    /// <param name="rgba">Packed colour in <c>0xRRGGBBAA</c>.</param>
    /// <returns><c>true</c> when applied or recorded on a managed-only control.</returns>
    bool SetForegroundColorRgba(uint rgba) => false;

    /// <summary>Changes the control's native outline style colour at runtime (the same field as <c>.ui</c> <c>outline_colour</c>).</summary>
    /// <param name="rgba">Packed colour in <c>0xRRGGBBAA</c>.</param>
    /// <returns><c>true</c> when applied or recorded on a managed-only control.</returns>
    bool SetOutlineColorRgba(uint rgba) => false;

    /// <summary>Changes the control's native glow style colour at runtime (the same field as <c>.ui</c> <c>glow_colour</c>).</summary>
    /// <param name="rgba">Packed colour in <c>0xRRGGBBAA</c>.</param>
    /// <returns><c>true</c> when applied or recorded on a managed-only control.</returns>
    bool SetGlowColorRgba(uint rgba) => false;

    /// <summary>
    /// Replaces the control's style background sprite at runtime (the same image setter as the <c>.ui</c>
    /// <c>background</c> property). An empty path clears the background sprite.
    /// </summary>
    /// <param name="texturePath">Virtual image/sprite path accepted by <c>.ui</c> backgrounds, or empty to clear.</param>
    /// <returns><c>true</c> when applied or recorded on a managed-only control; <c>false</c> when the control has no background style interface or the shim is older.</returns>
    bool SetBackgroundTexture(string texturePath) => false;

    /// <summary>Clears the control's runtime background sprite (equivalent to <see cref="SetBackgroundTexture"/> with an empty path).</summary>
    /// <returns><c>true</c> when cleared.</returns>
    bool ClearBackgroundTexture() => SetBackgroundTexture(string.Empty);

    /// <summary>
    /// Replaces the control's eight border sprites at runtime (the same image descriptor as the <c>.ui</c>
    /// <c>border = [ "tl", "t", "tr", "l", "r", "bl", "b", "br" ]</c> property). Pass one path to repeat it for all
    /// eight slots, or eight paths in that order. An empty list clears the border sprites.
    /// </summary>
    /// <param name="texturePaths">One or eight virtual image/sprite paths, or an empty list to clear the border.</param>
    /// <returns><c>true</c> when applied or recorded on a managed-only control.</returns>
    bool SetBorderSprites(IReadOnlyList<string> texturePaths) => false;

    /// <summary>Replaces all eight runtime border sprites with one virtual image/sprite path (pass an empty path to clear).</summary>
    /// <param name="texturePath">Virtual image/sprite path, or empty to clear.</param>
    /// <returns><c>true</c> when applied.</returns>
    bool SetBorderTexture(string texturePath) => SetBorderSprites([texturePath]);

    /// <summary>Clears all runtime border sprites set by <see cref="SetBorderSprites"/>.</summary>
    /// <returns><c>true</c> when cleared.</returns>
    bool ClearBorderSprites() => SetBorderSprites([]);

    /// <summary>
    /// Sets the control layout's automatic width/height sizing flags (the same flags as the <c>.ui</c>
    /// <c>auto_size = width, height</c> property).
    /// </summary>
    /// <param name="autoWidth">Whether the layout may size the control width automatically.</param>
    /// <param name="autoHeight">Whether the layout may size the control height automatically.</param>
    /// <returns><c>true</c> when applied or recorded on a managed-only control.</returns>
    bool SetAutoSize(bool autoWidth, bool autoHeight) => false;

    /// <summary>
    /// Replaces one native image state (normal/hover/pressed) of a live <c>Button</c> or <c>ImageButton</c> with the
    /// given virtual image path, using the same loader as the <c>.ui</c> state-image properties. An empty path clears
    /// that state image.
    /// </summary>
    /// <param name="state">Button state slot to replace.</param>
    /// <param name="texturePath">Virtual sprite/image path accepted by <c>.ui</c> state images, or empty to clear.</param>
    /// <returns><c>true</c> when applied (or recorded on a managed-only control); <c>false</c> when the control has no button image interface or the native shim is older than the host.</returns>
    bool SetButtonImage(UiButtonImageState state, string texturePath) => false;

    /// <summary>
    /// Measures <paramref name="text"/> using this control's current native text style (font face, point size,
    /// bold/italic, scale) and returns the layout size in 1600-high virtual UI units. Measures the supplied text as
    /// plain text; rich-text markup tags are measured literally, so measure plain run text when laying out markup.
    /// </summary>
    /// <param name="text">Plain text to measure.</param>
    /// <returns>Measured size, or <c>(0, 0)</c> when measurement is unavailable (managed-only control or older native shim).</returns>
    UiSize MeasureText(string text) => default;

    /// <summary>
    /// Sets native label text alignment at runtime (same field/setter as the <c>.ui</c> <c>text_align</c> property).
    /// Applies to <c>Label</c> controls; returns <c>false</c> for other control types or an older native shim.
    /// </summary>
    /// <param name="align">Text alignment.</param>
    bool SetTextAlign(UiTextAlign align) => false;

    /// <summary>Sets <see cref="Text"/> to formatted native rich-text markup built from <paramref name="runs"/>.</summary>
    /// <param name="runs">Styled inline runs.</param>
    void SetRichText(params UiTextRun[] runs) => Text = UiRichText.Format(runs);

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
}

/// <summary>
/// Contract for native UI controls that raise a click event (<c>Button</c> and button-like stock controls
/// such as <c>BasicButton</c>, <c>GreenButton</c>, <c>ImageButton</c>, and <c>IconLabelButton</c>).
/// </summary>
public interface IClickableControl : IUiControl
{
    /// <summary>Gets or sets whether the control responds to clicks.</summary>
    bool Enabled { get; set; }

    /// <summary>Raised on the game thread when the player clicks the control.</summary>
    event Action? Clicked;

    /// <summary>Programmatically triggers the control's click event if enabled and visible.</summary>
    void Click();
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
}

/// <summary>
/// Text display control (<c>Label</c> in <c>.ui</c>).
/// </summary>
public interface ILabel : IUiControl
{
    /// <summary>Gets or sets the label's foreground color expression (for example <c>Colours.White</c> or <c>rgb(164, 221, 124)</c>).</summary>
    string? ForegroundColor { get; set; }

    /// <summary>Sets the label's foreground text color using a packed <c>0xRRGGBBAA</c> value (SDK 1.6.0+).</summary>
    new void SetForegroundColorRgba(uint rgba) { }

    /// <summary>Sets the label to multiple inline colored/styled runs in one line (native rich-text markup).</summary>
    /// <param name="runs">Styled runs, in display order.</param>
    void SetRuns(params UiTextRun[] runs) => Text = UiRichText.Format(runs);

    /// <summary>
    /// Gets or sets the label text as raw native rich-text markup. <see cref="IUiControl.Text"/> already accepts
    /// markup; this alias documents intent when storing multi-colour strings.
    /// </summary>
    string RichText
    {
        get => Text;
        set => Text = value;
    }
}

/// <summary>
/// Editable text input control (<c>TextBox</c> in <c>.ui</c>).
/// </summary>
public interface ITextBox : IUiControl
{
    /// <summary>Gets or sets the maximum character length allowed, or 0 for unlimited.</summary>
    int MaxLength { get; set; }

    /// <summary>
    /// Gets or sets the placeholder/hint text shown while the text box is empty (the <c>.ui</c> <c>empty_text</c>
    /// property). An empty string clears it.
    /// </summary>
    string Placeholder { get => string.Empty; set { } }

    /// <summary>Alias for <see cref="Placeholder"/> matching the <c>.ui</c> property name.</summary>
    string EmptyText
    {
        get => Placeholder;
        set => Placeholder = value;
    }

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

    /// <summary>
    /// Loads a <c>.ui</c> layout and attaches it as a child of <paramref name="parent"/>, returning <c>null</c>
    /// if the parent is invalid, the layout file is missing, or native window creation fails
    /// (<see cref="IUiControl.NativeHandle"/> is <see cref="nint.Zero"/> when a native parent was supplied).
    /// </summary>
    /// <param name="parent">Parent control receiving the loaded child window.</param>
    /// <param name="virtualPath">Virtual path to the <c>.ui</c> layout.</param>
    /// <param name="windowId">Optional explicit window identifier.</param>
    /// <returns>The loaded child window handle, or <c>null</c> if creation failed.</returns>
    IUiWindow? TryCreateWindowInto(IUiControl parent, string virtualPath, string? windowId = null)
    {
        ArgumentNullException.ThrowIfNull(parent);
        if (!parent.IsValid || string.IsNullOrWhiteSpace(virtualPath))
        {
            return null;
        }

        try
        {
            IUiWindow window = CreateWindowInto(parent, virtualPath, windowId);
            if (parent.NativeHandle != nint.Zero && window.NativeHandle == nint.Zero)
            {
                window.Close();
                return null;
            }

            return window;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// Registers <paramref name="uiMarkup"/> under a unique monotonically-salted virtual <c>.ui</c> path with a
    /// unique root <c>id</c>, attaches the resulting panel under <paramref name="parent"/>, and automatically
    /// unregisters the temporary virtual file when the panel closes or fails to build.
    /// </summary>
    /// <param name="parent">Parent control receiving the freshly created panel.</param>
    /// <param name="uiMarkup">Raw <c>.ui</c> layout markup.</param>
    /// <param name="virtualPathPrefix">
    /// Optional virtual path prefix (for example <c>Metadata/UI/Mods/MyMod/Panel</c>).
    /// </param>
    /// <param name="windowId">Optional explicit window identifier.</param>
    /// <returns>The created panel window handle, or <c>null</c> if native creation failed.</returns>
    IUiWindow? CreateFreshPanel(
        IUiControl parent,
        string uiMarkup,
        string? virtualPathPrefix = null,
        string? windowId = null) =>
        throw new NotSupportedException("This IUiService implementation does not support CreateFreshPanel.");

    /// <summary>
    /// Actual width of the active viewport in Path of Exile's 1600-high virtual UI coordinate space
    /// (<c>1600 * (ViewportWidth / ViewportHeight)</c>, e.g. <c>2844.44</c> at 16:9), or <c>2560</c> when unavailable.
    /// </summary>
    float VirtualScreenWidth => 2560f;

    /// <summary>
    /// Positions <paramref name="panel"/> so its top-left corner lands at <c>(x, y)</c> in 1600-high virtual UI
    /// coordinates (accounting for center-relative panel anchoring).
    /// </summary>
    /// <param name="panel">Control or window to position.</param>
    /// <param name="x">Desired top-left X coordinate in 1600-high virtual UI units.</param>
    /// <param name="y">Desired top-left Y coordinate in 1600-high virtual UI units.</param>
    /// <returns><c>true</c> if the panel is valid and was positioned; otherwise <c>false</c>.</returns>
    bool SetPanelTopLeftPosition(IUiControl panel, float x, float y)
    {
        ArgumentNullException.ThrowIfNull(panel);
        if (!panel.IsValid || !float.IsFinite(x) || !float.IsFinite(y))
        {
            return false;
        }

        if (panel.NativeHandle == nint.Zero)
        {
            panel.SetPosition(x, y);
            return true;
        }

        return panel.MoveTo(x, y);
    }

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

    /// <summary>
    /// Dynamically creates a native UI control from a stock or registered control type name (for example
    /// <c>ImageButton</c>, <c>BasicButton</c>, <c>GreenButton</c>, <c>IconLabelButton</c>, <c>FlowLayout</c>,
    /// <c>CollapsableFrame</c>, <c>Table</c>, or <c>ScrollBar</c>) and attaches it under <paramref name="parent"/>.
    /// Stock names may be unqualified (<c>ImageButton</c>) or namespace-qualified (<c>Standard::ImageButton</c>).
    /// </summary>
    /// <param name="parent">Parent control receiving the newly created child.</param>
    /// <param name="controlTypeName">Stock or registered control type name to instantiate.</param>
    /// <param name="id">Optional control identifier.</param>
    /// <returns>The created control wrapper; button-like stock controls implement <see cref="IClickableControl"/>.</returns>
    /// <remarks>
    /// When the host is older than this method or the native shim lacks the named-creation export, the control is
    /// still returned as a managed-only wrapper when supported by the host; otherwise a
    /// <see cref="NotSupportedException"/> may be thrown by the default interface implementation.
    /// </remarks>
    IUiControl CreateControl(IUiControl parent, string controlTypeName, string? id = null)
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentException.ThrowIfNullOrWhiteSpace(controlTypeName);
        string shortName = controlTypeName.Trim();
        int ns = shortName.LastIndexOf("::", StringComparison.Ordinal);
        if (ns >= 0)
        {
            shortName = shortName[(ns + 2)..];
        }

        return shortName.ToLowerInvariant() switch
        {
            "frame" => CreateControl(parent, UiControlKind.Frame, id),
            "label" => CreateControl(parent, UiControlKind.Label, id),
            "button" => CreateControl(parent, UiControlKind.Button, id),
            "textbox" => CreateControl(parent, UiControlKind.TextBox, id),
            "checkbox" => CreateControl(parent, UiControlKind.CheckBox, id),
            "picture" => CreateControl(parent, UiControlKind.Picture, id),
            "stacklayout" => CreateControl(parent, UiControlKind.StackLayout, id),
            "scrollableframe" => CreateControl(parent, UiControlKind.ScrollableFrame, id),
            "tabcontainer" => CreateControl(parent, UiControlKind.TabContainer, id),
            "combobox" => CreateControl(parent, UiControlKind.ComboBox, id),
            "controllistbox" or "listbox" => CreateControl(parent, UiControlKind.ListBox, id),
            "scrollbar" => CreateControl(parent, UiControlKind.ScrollBar, id),
            "flowlayout" => CreateControl(parent, UiControlKind.FlowLayout, id),
            "itempopup" => CreateControl(parent, UiControlKind.ItemPopup, id),
            "tooltipbubble" => CreateControl(parent, UiControlKind.TooltipBubble, id),
            "worlditemlabel" => CreateControl(parent, UiControlKind.WorldItemLabel, id),
            _ => throw new NotSupportedException($"Host does not support creating UI control type '{controlTypeName}'."),
        };
    }

    /// <summary>Dynamically creates an <c>ImageButton</c> under <paramref name="parent"/>.</summary>
    /// <param name="parent">Parent control receiving the newly created child.</param>
    /// <param name="id">Optional control identifier.</param>
    /// <returns>The created clickable image button wrapper.</returns>
    IImageButton CreateImageButton(IUiControl parent, string? id = null) =>
        (IImageButton)CreateControl(parent, "ImageButton", id);

    /// <summary>Dynamically creates a <c>FlowLayout</c> container under <paramref name="parent"/>.</summary>
    /// <param name="parent">Parent control receiving the newly created child.</param>
    /// <param name="id">Optional control identifier.</param>
    /// <returns>The created flow layout wrapper.</returns>
    IUiControl CreateFlowLayout(IUiControl parent, string? id = null) =>
        CreateControl(parent, "FlowLayout", id);

    /// <summary>Dynamically creates a <c>StackLayout</c> container under <paramref name="parent"/>.</summary>
    /// <param name="parent">Parent control receiving the newly created child.</param>
    /// <param name="id">Optional control identifier.</param>
    /// <returns>The created stack layout wrapper.</returns>
    IUiControl CreateStackLayout(IUiControl parent, string? id = null) =>
        CreateControl(parent, "StackLayout", id);

    /// <summary>Dynamically creates a <c>CollapsableFrame</c> container under <paramref name="parent"/>.</summary>
    /// <param name="parent">Parent control receiving the newly created child.</param>
    /// <param name="id">Optional control identifier.</param>
    /// <returns>The created collapsable frame wrapper.</returns>
    IUiControl CreateCollapsableFrame(IUiControl parent, string? id = null) =>
        CreateControl(parent, "CollapsableFrame", id);

    /// <summary>Dynamically creates a <c>Table</c> control under <paramref name="parent"/>.</summary>
    /// <param name="parent">Parent control receiving the newly created child.</param>
    /// <param name="id">Optional control identifier.</param>
    /// <returns>The created table wrapper.</returns>
    IUiControl CreateTable(IUiControl parent, string? id = null) =>
        CreateControl(parent, "Table", id);

    /// <summary>Dynamically creates a <c>ScrollBar</c> control under <paramref name="parent"/>.</summary>
    /// <param name="parent">Parent control receiving the newly created child.</param>
    /// <param name="id">Optional control identifier.</param>
    /// <returns>The created scroll bar wrapper.</returns>
    IUiControl CreateScrollBar(IUiControl parent, string? id = null) =>
        CreateControl(parent, "ScrollBar", id);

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

    /// <summary>
    /// Runtime shape and generated-texture service for rendering rounded rectangles, diamonds, lines, gradients,
    /// and soft shadows through native <c>Picture</c> controls.
    /// </summary>
    IUiShapeService Shapes => NullUiShapeService.Instance;

    /// <summary>Creates a slab-safe composite panel widget with a styled generated background and shadow under a child content frame.</summary>
    /// <param name="parent">Parent control receiving the panel root frame.</param>
    /// <param name="options">Panel dimensions, padding, and visual style.</param>
    /// <param name="id">Optional root control identifier.</param>
    /// <returns>The created panel widget handle.</returns>
    IUiPanelWidget CreatePanel(IUiControl parent, UiPanelOptions options, string? id = null) =>
        throw new NotSupportedException("This IUiService implementation does not support CreatePanel.");

    /// <summary>Creates a slab-safe composite progress bar widget built from generated track and fill pictures.</summary>
    /// <param name="parent">Parent control receiving the progress bar root frame.</param>
    /// <param name="options">Bar dimensions, colors, and initial value.</param>
    /// <param name="id">Optional root control identifier.</param>
    /// <returns>The created progress bar widget handle.</returns>
    IUiProgressBarWidget CreateProgressBar(IUiControl parent, UiProgressBarOptions options, string? id = null) =>
        throw new NotSupportedException("This IUiService implementation does not support CreateProgressBar.");

    /// <summary>Creates a slab-safe composite interactive horizontal slider widget with mouse dragging.</summary>
    /// <param name="parent">Parent control receiving the slider root frame.</param>
    /// <param name="options">Slider dimensions, range, step, and colors.</param>
    /// <param name="id">Optional root control identifier.</param>
    /// <returns>The created slider widget handle.</returns>
    IUiSliderWidget CreateSlider(IUiControl parent, UiSliderOptions options, string? id = null) =>
        throw new NotSupportedException("This IUiService implementation does not support CreateSlider.");

    /// <summary>Creates a slab-safe composite <see cref="IUiItemGrid"/> attached under <paramref name="parent"/>.</summary>
    /// <param name="parent">Parent control receiving the item grid.</param>
    /// <param name="options">Grid dimensions, cell size, and tooltip behavior options.</param>
    /// <param name="id">Optional control identifier.</param>
    IUiItemGrid CreateItemGrid(IUiControl parent, UiItemGridOptions options, string? id = null);

    /// <summary>Creates a slab-safe composite <see cref="IUiItemGrid"/> with the specified dimensions and cell size.</summary>
    IUiItemGrid CreateItemGrid(IUiControl parent, int columns, int rows, float cellSize = 48f, string? id = null) =>
        CreateItemGrid(parent, new UiItemGridOptions(columns, rows, cellSize), id);
    /// <summary>Resolves stock item art for a BaseItemTypes id/metadata path, localized base type name, or unique item name.</summary>
    /// <param name="itemIdOrName">Base item metadata path (for example <c>Metadata/Items/Currency/CurrencyRerollRare</c>), localized base/unique name, or a direct <c>Art/2DItems/...</c> icon path.</param>
    /// <param name="art">Resolved item art on success; <c>null</c> otherwise.</param>
    /// <returns><c>true</c> when item dimensions and/or an icon path were resolved.</returns>
    bool TryResolveItemArt(string itemIdOrName, out UiItemArt? art) { art = null; return false; }

    /// <summary>Creates a composite native item-art preview under <paramref name="parent"/>.</summary>
    /// <param name="parent">Parent control receiving the preview widget.</param>
    /// <param name="itemIdOrName">Item metadata path, localized base/unique name, or icon path accepted by <see cref="TryResolveItemArt"/>.</param>
    /// <param name="options">Preview size and styling options.</param>
    /// <param name="id">Optional control identifier.</param>
    /// <returns>The created preview widget.</returns>
    IUiItemPreview CreateItemPreview(IUiControl parent, string itemIdOrName, UiItemPreviewOptions? options = null, string? id = null) =>
        throw new NotSupportedException("This IUiService implementation does not support CreateItemPreview.");

    /// <summary>
    /// Attaches pointer enter/leave, click, right-click, double-click and drag events to any control (for example a
    /// plain <c>Frame</c> row). The implementation hit-tests the control's <see cref="IUiControl.Rect"/> on the game
    /// thread through the low-level input service.
    /// </summary>
    /// <param name="control">Control to observe.</param>
    /// <param name="consumePointerEvents"><c>true</c> to suppress the game's click handling while the pointer is over the control.</param>
    /// <returns>A disposable interaction handle owning the subscriptions.</returns>
    IUiControlInteractions AttachInteractions(IUiControl control, bool consumePointerEvents = true) =>
        throw new NotSupportedException("This IUiService implementation does not support AttachInteractions.");

    /// <summary>Makes <paramref name="dragHandle"/> drag <paramref name="target"/> around the UI tree when the mouse is dragged.</summary>
    /// <param name="target">Control to move (often a window root <c>Frame</c>).</param>
    /// <param name="dragHandle">Control that receives the drag gesture (often a title bar or header control).</param>
    /// <param name="options">Drag threshold, pointer consumption, and optional bounds options.</param>
    /// <returns>A disposable drag handle.</returns>
    IUiWindowDragHandle EnableWindowDrag(IUiControl target, IUiControl dragHandle, UiDragMoveOptions? options = null) =>
        throw new NotSupportedException("This IUiService implementation does not support EnableWindowDrag.");

    /// <summary>
    /// Creates a custom draggable title-bar/chrome widget attached to <paramref name="window"/>: a styled bar with a
    /// title label, optional close button, optional background/border sprites, and drag-to-move behaviour.
    /// </summary>
    /// <param name="window">Window or frame root to chrome and drag.</param>
    /// <param name="options">Chrome styling and behaviour options.</param>
    /// <param name="id">Optional chrome root control identifier.</param>
    /// <returns>The created chrome handle.</returns>
    IUiWindowChrome CreateWindowChrome(IUiControl window, UiWindowChromeOptions? options = null, string? id = null) =>
        throw new NotSupportedException("This IUiService implementation does not support CreateWindowChrome.");

    /// <summary>
    /// Creates a rich-text widget that lays out styled runs as native <c>Label</c> controls with per-run measurement,
    /// line wrapping, custom line spacing, auto-size, hover feedback, and independent click/right-click callbacks.
    /// </summary>
    /// <param name="parent">Parent control receiving the widget root.</param>
    /// <param name="options">Font, wrapping, spacing, alignment, and width options.</param>
    /// <param name="id">Optional control identifier.</param>
    /// <returns>The created rich-text widget.</returns>
    IUiRichTextWidget CreateRichText(IUiControl parent, UiRichTextOptions? options = null, string? id = null) =>
        throw new NotSupportedException("This IUiService implementation does not support CreateRichText.");

    /// <summary>Creates a custom-styled tab strip with themeable tab buttons and per-tab content containers.</summary>
    /// <param name="parent">Parent control receiving the widget root.</param>
    /// <param name="options">Dimensions and visual theme.</param>
    /// <param name="id">Optional control identifier.</param>
    /// <returns>The created tab strip widget.</returns>
    IUiTabStrip CreateTabStrip(IUiControl parent, UiTabStripOptions? options = null, string? id = null) =>
        throw new NotSupportedException("This IUiService implementation does not support CreateTabStrip.");

    /// <summary>Creates a custom-styled dropdown selection control (a dark-skinned combo box) with themeable header and rows.</summary>
    /// <param name="parent">Parent control receiving the widget root.</param>
    /// <param name="options">Dimensions, dropdown height, and visual theme.</param>
    /// <param name="id">Optional control identifier.</param>
    /// <returns>The created select widget.</returns>
    IUiSelect CreateSelect(IUiControl parent, UiSelectOptions? options = null, string? id = null) =>
        throw new NotSupportedException("This IUiService implementation does not support CreateSelect.");

    /// <summary>Creates a custom-styled check box/toggle row with a themeable box, check glyph, and caption.</summary>
    /// <param name="parent">Parent control receiving the widget root.</param>
    /// <param name="options">Caption, initial state, dimensions, and visual theme.</param>
    /// <param name="id">Optional control identifier.</param>
    /// <returns>The created styled check box widget.</returns>
    IUiStyledCheckBox CreateStyledCheckBox(IUiControl parent, UiStyledCheckBoxOptions? options = null, string? id = null) =>
        throw new NotSupportedException("This IUiService implementation does not support CreateStyledCheckBox.");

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
