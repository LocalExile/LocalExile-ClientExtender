namespace LocalExile.Client.Sdk.Engine;

/// <summary>Active graphics API rendering backend hosting the LECE Dear ImGui overlay.</summary>
public enum OverlayBackend
{
    /// <summary>No graphics backend has attached to a swapchain yet.</summary>
    None = 0,

    /// <summary>DirectX 12 (<c>IDXGISwapChain3</c> + <c>ID3D12CommandQueue</c>).</summary>
    Dx12 = 1,

    /// <summary>Vulkan (<c>vkQueuePresentKHR</c> via PE export-table redirect).</summary>
    Vulkan = 2,
}

/// <summary>Game window layout action dispatched onto the client window thread.</summary>
public enum OverlayWindowMode
{
    /// <summary>Restores the window style and rectangle saved before the last change.</summary>
    Restore = 0,

    /// <summary>Switches to a normal resizable overlapped window of the requested client size.</summary>
    Windowed = 1,

    /// <summary>Switches to borderless fullscreen covering the nearest monitor.</summary>
    Fullscreen = 2,

    /// <summary>Restores from minimized state and brings the client window to the foreground (takes the real focus).</summary>
    Focus = 3,

    /// <summary>
    /// Makes the game believe its window is foreground and focused so synthetic input is accepted while another
    /// window has the real focus. Off by default; the real foreground window never changes. Only the game
    /// executable's static USER32 imports (GetForegroundWindow, GetActiveWindow, GetFocus, SetForegroundWindow)
    /// are redirected: other modules, GetProcAddress lookups, GetKeyState and raw input still see the real state.
    /// Needs a native shim from the release after 1.6.11: older shims (1.6.11 and earlier) accept the mode and do nothing.
    /// Waits for the game's window thread (up to 2 s). Returns false when the game window isn't ready yet, nothing could be redirected, the window
    /// thread did not answer in time (a busy thread still applies the last request later), or a later request
    /// overtook this one.
    /// </summary>
    VirtualFocus = 4,

    /// <summary>
    /// Ends <see cref="VirtualFocus"/>; the game sees the real foreground window again. Returns false when the
    /// game window isn't ready yet, the window thread did not answer within 2 s (a busy thread still applies the last request later) or a later request overtook this one.
    /// </summary>
    VirtualFocusOff = 5,
}

/// <summary>Built-in keyboard shortcuts emitted while the overlay is open.</summary>
public enum OverlayShortcut : ushort
{
    /// <summary><c>Ctrl+P</c> command &amp; page palette.</summary>
    CommandPalette = 1,

    /// <summary><c>Ctrl+F</c> focus active page filter.</summary>
    FocusFilter = 2,

    /// <summary><c>Ctrl+PageUp</c> cycle to previous tab/page.</summary>
    PrevTab = 3,

    /// <summary><c>Ctrl+PageDown</c> cycle to next tab/page.</summary>
    NextTab = 4,

    /// <summary><c>Escape</c> dismiss modal/palette or close capture.</summary>
    Escape = 5,
}

/// <summary>Synthetic input action kind for opt-in loopback playtest control.</summary>
public enum OverlaySyntheticInputKind : uint
{
    /// <summary>Virtual-key press down (<c>WM_KEYDOWN</c>).</summary>
    KeyDown = 1,

    /// <summary>Virtual-key release (<c>WM_KEYUP</c>).</summary>
    KeyUp = 2,

    /// <summary>Virtual-key down immediately followed by up.</summary>
    KeyPress = 3,

    /// <summary>UTF-16 character message (<c>WM_CHAR</c>).</summary>
    Char = 4,

    /// <summary>Mouse move in client coordinates (<c>WM_MOUSEMOVE</c>).</summary>
    MouseMove = 5,

    /// <summary>Mouse button down (<c>code</c>: 1=left, 2=right, 3=middle).</summary>
    MouseDown = 6,

    /// <summary>Mouse button up (<c>code</c>: 1=left, 2=right, 3=middle).</summary>
    MouseUp = 7,

    /// <summary>Mouse click (<c>code</c>: 1=left, 2=right, 3=middle).</summary>
    MouseClick = 8,

    /// <summary>Vertical mouse wheel tick (<c>delta</c> in <c>WHEEL_DELTA</c>=120 units).</summary>
    MouseWheel = 9,
}

/// <summary>Condition flags matching Dear ImGui <c>ImGuiCond_</c> (1.92.9b).</summary>
public enum OverlayCond : byte
{
    /// <summary>No condition (same as <see cref="Always"/>).</summary>
    None = 0,

    /// <summary>Apply every frame.</summary>
    Always = 1 << 0,

    /// <summary>Apply once per runtime session.</summary>
    Once = 1 << 1,

    /// <summary>Apply only when no saved <c>imgui.ini</c> entry exists.</summary>
    FirstUseEver = 1 << 2,

    /// <summary>Apply each time the window becomes visible.</summary>
    Appearing = 1 << 3,
}

/// <summary>Window behavior flags matching Dear ImGui <c>ImGuiWindowFlags_</c> (1.92.9b).</summary>
[Flags]
public enum OverlayWindowFlags : uint
{
    /// <summary>Default resizable, movable, titled window.</summary>
    None = 0,

    /// <summary>Disable title bar.</summary>
    NoTitleBar = 1u << 0,

    /// <summary>Disable user resizing.</summary>
    NoResize = 1u << 1,

    /// <summary>Disable user dragging/moving.</summary>
    NoMove = 1u << 2,

    /// <summary>Disable scrollbars.</summary>
    NoScrollbar = 1u << 3,

    /// <summary>Disable mouse-wheel scrolling.</summary>
    NoScrollWithMouse = 1u << 4,

    /// <summary>Disable collapsing by double-clicking title bar.</summary>
    NoCollapse = 1u << 5,

    /// <summary>Automatically resize window to its content each frame.</summary>
    AlwaysAutoResize = 1u << 6,

    /// <summary>Disable drawing window background.</summary>
    NoBackground = 1u << 7,

    /// <summary>Do not load/save position and size from <c>imgui.ini</c>.</summary>
    NoSavedSettings = 1u << 8,

    /// <summary>Disable mouse interaction (click-through).</summary>
    NoMouseInputs = 1u << 9,

    /// <summary>Include a menu bar.</summary>
    MenuBar = 1u << 10,

    /// <summary>Allow horizontal scrollbar when content overflows.</summary>
    HorizontalScrollbar = 1u << 11,

    /// <summary>Do not steal focus when appearing.</summary>
    NoFocusOnAppearing = 1u << 12,

    /// <summary>Do not bring window to front on focus.</summary>
    NoBringToFrontOnFocus = 1u << 13,

    /// <summary>Always display vertical scrollbar.</summary>
    AlwaysVerticalScrollbar = 1u << 14,

    /// <summary>Always display horizontal scrollbar.</summary>
    AlwaysHorizontalScrollbar = 1u << 15,

    /// <summary>Disable keyboard/gamepad navigation inputs.</summary>
    NoNavInputs = 1u << 16,

    /// <summary>Disable keyboard/gamepad navigation focus.</summary>
    NoNavFocus = 1u << 17,

    /// <summary>Convenience combination for click-through HUD badges/toasts.</summary>
    NoInputs = NoMouseInputs | NoNavInputs | NoNavFocus,

    /// <summary>Convenience combination for frameless non-interactive HUD strips.</summary>
    HudStrip = NoTitleBar | NoResize | NoMove | NoScrollbar | NoSavedSettings | NoFocusOnAppearing | NoBringToFrontOnFocus | NoInputs | AlwaysAutoResize,
}

/// <summary>Child region flags matching Dear ImGui <c>ImGuiChildFlags_</c> (1.92.9b).</summary>
[Flags]
public enum OverlayChildFlags : uint
{
    /// <summary>No border or auto-sizing.</summary>
    None = 0,

    /// <summary>Draw border around child region.</summary>
    Borders = 1u << 0,

    /// <summary>Always apply window padding inside child.</summary>
    AlwaysUseWindowPadding = 1u << 1,

    /// <summary>Allow user horizontal resize splitter.</summary>
    ResizeX = 1u << 2,

    /// <summary>Allow user vertical resize splitter.</summary>
    ResizeY = 1u << 3,

    /// <summary>Auto-resize width to fit contents.</summary>
    AutoResizeX = 1u << 4,

    /// <summary>Auto-resize height to fit contents.</summary>
    AutoResizeY = 1u << 5,

    /// <summary>Style child with frame background/rounding.</summary>
    FrameStyle = 1u << 7,
}

/// <summary>Text input flags matching Dear ImGui <c>ImGuiInputTextFlags_</c> (1.92.9b).</summary>
[Flags]
public enum OverlayInputTextFlags : uint
{
    /// <summary>Default editable UTF-8 text box.</summary>
    None = 0,

    /// <summary>Allow digits and decimal characters only.</summary>
    CharsDecimal = 1u << 0,

    /// <summary>Allow hexadecimal characters only.</summary>
    CharsHexadecimal = 1u << 1,

    /// <summary>Allow scientific notation characters.</summary>
    CharsScientific = 1u << 2,

    /// <summary>Convert lowercase ASCII letters to uppercase.</summary>
    CharsUppercase = 1u << 3,

    /// <summary>Disallow whitespace.</summary>
    CharsNoBlank = 1u << 4,

    /// <summary>Insert a literal tab character when pressing Tab.</summary>
    AllowTabInput = 1u << 5,

    /// <summary>Return submitted on Enter key.</summary>
    EnterReturnsTrue = 1u << 6,

    /// <summary>Clear text on Escape key.</summary>
    EscapeClearsAll = 1u << 7,

    /// <summary>In multiline mode, validate with Enter and insert newline with Ctrl+Enter.</summary>
    CtrlEnterForNewLine = 1u << 8,

    /// <summary>Prevent editing (allow selection/copy).</summary>
    ReadOnly = 1u << 9,

    /// <summary>Display characters masked as asterisks and disable copy.</summary>
    Password = 1u << 10,

    /// <summary>Overwrite characters instead of inserting.</summary>
    AlwaysOverwrite = 1u << 11,

    /// <summary>Select all text when focused.</summary>
    AutoSelectAll = 1u << 12,

    /// <summary>Disable horizontal scrolling.</summary>
    NoHorizontalScroll = 1u << 15,

    /// <summary>Disable undo/redo history.</summary>
    NoUndoRedo = 1u << 16,

    /// <summary>Elide text on the left when overflowing (useful for file paths).</summary>
    ElideLeft = 1u << 17,

    /// <summary>Emit Tab completion event instead of cycling focus.</summary>
    CallbackCompletion = 1u << 18,

    /// <summary>Emit Up/Down arrow history events.</summary>
    CallbackHistory = 1u << 19,

    /// <summary>Wrap long lines inside <c>InputTextMultiline</c>.</summary>
    WordWrap = 1u << 24,
}

/// <summary>Tree-node and collapsing-header flags matching Dear ImGui <c>ImGuiTreeNodeFlags_</c> (1.92.9b).</summary>
[Flags]
public enum OverlayTreeNodeFlags : uint
{
    /// <summary>Default collapsed header.</summary>
    None = 0,

    /// <summary>Draw selected highlight.</summary>
    Selected = 1u << 0,

    /// <summary>Draw full frame box.</summary>
    Framed = 1u << 1,

    /// <summary>Allow subsequent items to overlap this node's hit box.</summary>
    AllowOverlap = 1u << 2,

    /// <summary>Do not indent or push onto ID stack when open.</summary>
    NoTreePushOnOpen = 1u << 3,

    /// <summary>Do not auto-open when logging is active.</summary>
    NoAutoOpenOnLog = 1u << 4,

    /// <summary>Start expanded by default.</summary>
    DefaultOpen = 1u << 5,

    /// <summary>Toggle open state on double-click.</summary>
    OpenOnDoubleClick = 1u << 6,

    /// <summary>Toggle open state only when clicking the arrow glyph.</summary>
    OpenOnArrow = 1u << 7,

    /// <summary>Leaf node without collapsing arrow.</summary>
    Leaf = 1u << 8,

    /// <summary>Display a bullet instead of a disclosure arrow.</summary>
    Bullet = 1u << 9,

    /// <summary>Use frame padding to align vertically with regular widgets.</summary>
    FramePadding = 1u << 10,

    /// <summary>Span available width.</summary>
    SpanAvailWidth = 1u << 11,

    /// <summary>Span full width including indent region.</summary>
    SpanFullWidth = 1u << 12,

    /// <summary>Restrict hit box to label text width.</summary>
    SpanLabelWidth = 1u << 13,

    /// <summary>Span frame across all columns of an enclosing table.</summary>
    SpanAllColumns = 1u << 14,

    /// <summary>Draw hierarchy guide lines down to <c>EndTreeNode</c>.</summary>
    DrawLinesFull = 1u << 19,

    /// <summary>Draw hierarchy guide lines down to the last child node.</summary>
    DrawLinesToNodes = 1u << 20,
}

/// <summary>Selectable flags matching Dear ImGui <c>ImGuiSelectableFlags_</c> (1.92.9b).</summary>
[Flags]
public enum OverlaySelectableFlags : uint
{
    /// <summary>Default selectable.</summary>
    None = 0,

    /// <summary>Keep parent popup open on click.</summary>
    NoAutoClosePopups = 1u << 0,

    /// <summary>Highlight across all table columns.</summary>
    SpanAllColumns = 1u << 1,

    /// <summary>Enable double-click detection.</summary>
    AllowDoubleClick = 1u << 2,

    /// <summary>Disable interaction.</summary>
    Disabled = 1u << 3,
}

/// <summary>Tab item flags matching Dear ImGui <c>ImGuiTabItemFlags_</c> (1.92.9b).</summary>
[Flags]
public enum OverlayTabItemFlags : uint
{
    /// <summary>Default tab item.</summary>
    None = 0,

    /// <summary>Programmatically activate this tab on the next frame.</summary>
    SetSelected = 1u << 1,

    /// <summary>Prevent closing with middle-click.</summary>
    NoCloseWithMiddleMouseButton = 1u << 2,
}

/// <summary>Table flags matching Dear ImGui <c>ImGuiTableFlags_</c> (1.92.9b).</summary>
[Flags]
public enum OverlayTableFlags : uint
{
    /// <summary>Default table.</summary>
    None = 0,

    /// <summary>Allow resizing columns.</summary>
    Resizable = 1u << 0,

    /// <summary>Allow reordering columns.</summary>
    Reorderable = 1u << 1,

    /// <summary>Allow hiding/showing columns from the header context menu.</summary>
    Hideable = 1u << 2,

    /// <summary>Enable column sorting (query via <see cref="IOverlayDraw.TableGetSortSpecs"/>).</summary>
    Sortable = 1u << 3,

    /// <summary>Do not persist column order/width/sort state to <c>imgui.ini</c>.</summary>
    NoSavedSettings = 1u << 4,

    /// <summary>Allow right-clicking table body cells to open the table context menu.</summary>
    ContextMenuInBody = 1u << 5,

    /// <summary>Alternate row background shading.</summary>
    RowBg = 1u << 6,

    /// <summary>Horizontal borders between rows.</summary>
    BordersInnerH = 1u << 7,

    /// <summary>Horizontal borders at top and bottom.</summary>
    BordersOuterH = 1u << 8,

    /// <summary>Vertical borders between columns.</summary>
    BordersInnerV = 1u << 9,

    /// <summary>Vertical borders at left and right.</summary>
    BordersOuterV = 1u << 10,

    /// <summary>All inner and outer borders.</summary>
    Borders = BordersInnerH | BordersOuterH | BordersInnerV | BordersOuterV,

    /// <summary>Size columns to fit content.</summary>
    SizingFixedFit = 1u << 13,

    /// <summary>Size all columns to match the widest column's contents.</summary>
    SizingFixedSame = 2u << 13,

    /// <summary>Proportional stretch columns.</summary>
    SizingStretchProp = 3u << 13,

    /// <summary>Equal stretch columns.</summary>
    SizingStretchSame = 4u << 13,

    /// <summary>Enable horizontal scroll inside table.</summary>
    ScrollX = 1u << 24,

    /// <summary>Enable vertical scroll inside table.</summary>
    ScrollY = 1u << 25,

    /// <summary>Allow multi-column sorting when holding Shift while clicking headers.</summary>
    SortMulti = 1u << 26,

    /// <summary>Allow cycling column sort state to unsorted (ascending -&gt; descending -&gt; none).</summary>
    SortTristate = 1u << 27,

    /// <summary>Highlight column header when hovered.</summary>
    HighlightHoveredColumn = 1u << 28,

    /// <summary>Standard dense scrollable data table styling.</summary>
    DataTable = Resizable | RowBg | BordersInnerH | BordersOuterH | BordersInnerV | BordersOuterV | ScrollY | SizingStretchProp,
}

/// <summary>Table column flags matching Dear ImGui <c>ImGuiTableColumnFlags_</c> (1.92.9b).</summary>
[Flags]
public enum OverlayTableColumnFlags : uint
{
    /// <summary>Default column behavior.</summary>
    None = 0,

    /// <summary>Permanently disable/hide this column.</summary>
    Disabled = 1u << 0,

    /// <summary>Start hidden by default (can be re-enabled in table context menu).</summary>
    DefaultHide = 1u << 1,

    /// <summary>Start sorted by this column by default.</summary>
    DefaultSort = 1u << 2,

    /// <summary>Stretch column proportionally using weight.</summary>
    WidthStretch = 1u << 3,

    /// <summary>Fixed pixel width column.</summary>
    WidthFixed = 1u << 4,

    /// <summary>Disable dragging column width.</summary>
    NoResize = 1u << 5,

    /// <summary>Disable dragging to reorder this column.</summary>
    NoReorder = 1u << 6,

    /// <summary>Prevent hiding this column in the context menu.</summary>
    NoHide = 1u << 7,

    /// <summary>Disable cell clip rectangle for this column.</summary>
    NoClip = 1u << 8,

    /// <summary>Disable sorting on this column even on a sortable table.</summary>
    NoSort = 1u << 9,

    /// <summary>Disallow ascending sort on this column.</summary>
    NoSortAscending = 1u << 10,

    /// <summary>Disallow descending sort on this column.</summary>
    NoSortDescending = 1u << 11,

    /// <summary>Hide column header label text.</summary>
    NoHeaderLabel = 1u << 12,

    /// <summary>Prefer ascending order when first clicking this column to sort.</summary>
    PreferSortAscending = 1u << 14,

    /// <summary>Prefer descending order when first clicking this column to sort.</summary>
    PreferSortDescending = 1u << 15,
}

/// <summary>Screen-space click-through DrawList layer for <see cref="IOverlayDraw.BeginScreenDraw"/>.</summary>
public enum OverlayDrawLayer : byte
{
    /// <summary>Rendered behind all ImGui windows (ideal for world-space markers and ESP overlays).</summary>
    Background = 0,

    /// <summary>Rendered in front of all ImGui windows (ideal for top-most reticles and badges).</summary>
    Foreground = 1,
}

/// <summary>Glyph range preset for custom TTF/OTF fonts registered via <see cref="IOverlayService.LoadFontFromBytes"/>.</summary>
public enum OverlayFontGlyphRange : byte
{
    /// <summary>Dynamic on-demand Unicode glyph loading (Dear ImGui 1.92 default).</summary>
    Default = 0,

    /// <summary>Basic and extended Latin glyphs.</summary>
    Latin = 1,

    /// <summary>Latin plus Cyrillic glyphs.</summary>
    Cyrillic = 2,

    /// <summary>Latin plus Greek and Coptic glyphs.</summary>
    Greek = 3,

    /// <summary>Latin plus Japanese Hiragana, Katakana, and common Kanji.</summary>
    Japanese = 4,

    /// <summary>Latin plus Korean Hangul glyphs.</summary>
    Korean = 5,

    /// <summary>Latin plus common Simplified Chinese CJK glyphs.</summary>
    ChineseSimplified = 6,

    /// <summary>Latin plus full CJK Unified Ideographs.</summary>
    ChineseFull = 7,

    /// <summary>Latin plus Thai glyphs.</summary>
    Thai = 8,

    /// <summary>Latin plus Vietnamese glyphs.</summary>
    Vietnamese = 9,

    /// <summary>Private Use Area icon range (<c>U+E000..U+F8FF</c>).</summary>
    Icons = 10,
}

/// <summary>Mouse button identifier matching Dear ImGui <c>ImGuiMouseButton_</c>.</summary>
public enum OverlayMouseButton
{
    /// <summary>Primary left mouse button.</summary>
    Left = 0,

    /// <summary>Secondary right mouse button.</summary>
    Right = 1,

    /// <summary>Middle mouse wheel button.</summary>
    Middle = 2,
}

/// <summary>Cardinal direction matching Dear ImGui <c>ImGuiDir</c> (for <see cref="IOverlayDraw.ArrowButton"/>).</summary>
public enum OverlayDir
{
    /// <summary>No direction.</summary>
    None = -1,

    /// <summary>Left arrow.</summary>
    Left = 0,

    /// <summary>Right arrow.</summary>
    Right = 1,

    /// <summary>Up arrow.</summary>
    Up = 2,

    /// <summary>Down arrow.</summary>
    Down = 3,
}

/// <summary>Keyboard modifier bitmask reported in <see cref="OverlayCanvasInput.KeyModifiers"/>.</summary>
[Flags]
public enum OverlayKeyModifiers : byte
{
    /// <summary>No modifier keys held.</summary>
    None = 0,

    /// <summary>Control key held.</summary>
    Ctrl = 1 << 0,

    /// <summary>Shift key held.</summary>
    Shift = 1 << 1,

    /// <summary>Alt key held.</summary>
    Alt = 1 << 2,

    /// <summary>Windows / Super key held.</summary>
    Super = 1 << 3,
}

/// <summary>Popup behavior flags matching Dear ImGui <c>ImGuiPopupFlags_</c> (1.92.9b).</summary>
[Flags]
public enum OverlayPopupFlags : uint
{
    /// <summary>Default popup behavior (right mouse button for context popups).</summary>
    None = 0,

    /// <summary>Open context popup on left mouse release.</summary>
    MouseButtonLeft = 1u << 2,

    /// <summary>Open context popup on right mouse release (default).</summary>
    MouseButtonRight = 2u << 2,

    /// <summary>Open context popup on middle mouse release.</summary>
    MouseButtonMiddle = 3u << 2,

    /// <summary>Do not reopen if already open.</summary>
    NoReopen = 1u << 5,

    /// <summary>Do not open if another popup is already open at this stack level.</summary>
    NoOpenOverExistingPopup = 1u << 7,

    /// <summary>For <c>BeginPopupContextWindow</c>, only open when hovering empty window space.</summary>
    NoOpenOverItems = 1u << 8,
}

/// <summary>Hover query flags matching Dear ImGui <c>ImGuiHoveredFlags_</c> (1.92.9b).</summary>
[Flags]
public enum OverlayHoveredFlags : uint
{
    /// <summary>Return true when directly over the item and unobstructed.</summary>
    None = 0,

    /// <summary>Include child windows in hover query.</summary>
    ChildWindows = 1u << 0,

    /// <summary>Test from root window of current hierarchy.</summary>
    RootWindow = 1u << 1,

    /// <summary>Return true if any window is hovered.</summary>
    AnyWindow = 1u << 2,

    /// <summary>Allow hover detection even when blocked by a popup.</summary>
    AllowWhenBlockedByPopup = 1u << 5,

    /// <summary>Allow hover detection even when another item is active.</summary>
    AllowWhenBlockedByActiveItem = 1u << 7,

    /// <summary>Allow hover detection when overlapped by another item.</summary>
    AllowWhenOverlappedByItem = 1u << 8,

    /// <summary>Allow hover detection when overlapped by another window.</summary>
    AllowWhenOverlappedByWindow = 1u << 9,

    /// <summary>Allow hover detection on disabled items.</summary>
    AllowWhenDisabled = 1u << 10,

    /// <summary>Test item bounding rectangle regardless of blocking popups/items/windows.</summary>
    RectOnly = AllowWhenBlockedByPopup | AllowWhenBlockedByActiveItem | AllowWhenOverlappedByItem | AllowWhenOverlappedByWindow,

    /// <summary>Use standard tooltip hover flags (stationary + short delay).</summary>
    ForTooltip = 1u << 12,

    /// <summary>Require mouse to be stationary before reporting hover.</summary>
    Stationary = 1u << 13,

    /// <summary>Report hover immediately with no delay.</summary>
    DelayNone = 1u << 14,

    /// <summary>Report hover after short delay (~0.15s).</summary>
    DelayShort = 1u << 15,

    /// <summary>Report hover after normal delay (~0.40s).</summary>
    DelayNormal = 1u << 16,
}

/// <summary>Drag-and-drop flags matching Dear ImGui <c>ImGuiDragDropFlags_</c> (1.92.9b).</summary>
[Flags]
public enum OverlayDragDropFlags : uint
{
    /// <summary>Default drag-and-drop behavior.</summary>
    None = 0,

    /// <summary>Do not automatically open a preview tooltip on drag source.</summary>
    SourceNoPreviewTooltip = 1u << 0,

    /// <summary>Keep source item hover active during drag.</summary>
    SourceNoDisableHover = 1u << 1,

    /// <summary>Disable auto-opening tree nodes/headers while hovering with dragged item.</summary>
    SourceNoHoldToOpenOthers = 1u << 2,

    /// <summary>Allow non-interactive items without unique IDs to act as drag sources.</summary>
    SourceAllowNullId = 1u << 3,

    /// <summary>External drag source.</summary>
    SourceExtern = 1u << 4,

    /// <summary>Expire payload automatically if source ceases to be submitted.</summary>
    PayloadAutoExpire = 1u << 5,

    /// <summary>Deliver payload preview before mouse button release.</summary>
    AcceptBeforeDelivery = 1u << 10,

    /// <summary>Do not draw default drop-target highlight rectangle.</summary>
    AcceptNoDrawDefaultRect = 1u << 11,

    /// <summary>Hide source preview tooltip while hovering target.</summary>
    AcceptNoPreviewTooltip = 1u << 12,

    /// <summary>Draw target item as hovered when accepting payload.</summary>
    AcceptDrawAsHovered = 1u << 13,

    /// <summary>Peek payload without drawing default drop highlight.</summary>
    AcceptPeekOnly = AcceptBeforeDelivery | AcceptNoDrawDefaultRect,
}

/// <summary>Slider and drag widget flags matching Dear ImGui <c>ImGuiSliderFlags_</c> (1.92.9b).</summary>
[Flags]
public enum OverlaySliderFlags : uint
{
    /// <summary>Default linear slider/drag.</summary>
    None = 0,

    /// <summary>Logarithmic value scaling.</summary>
    Logarithmic = 1u << 5,

    /// <summary>Do not round underlying value to display format precision.</summary>
    NoRoundToFormat = 1u << 6,

    /// <summary>Disable Ctrl+Click manual text entry.</summary>
    NoInput = 1u << 7,

    /// <summary>Wrap drag values from max back to min and vice versa.</summary>
    WrapAround = 1u << 8,

    /// <summary>Clamp values entered manually via Ctrl+Click to min/max bounds.</summary>
    ClampOnInput = 1u << 9,

    /// <summary>Clamp even when min and max are both zero.</summary>
    ClampZeroRange = 1u << 10,

    /// <summary>Disable Shift/Alt speed modifiers while dragging.</summary>
    NoSpeedTweaks = 1u << 11,

    /// <summary>Always clamp values including manual text input and zero ranges.</summary>
    AlwaysClamp = ClampOnInput | ClampZeroRange,
}

/// <summary>Color editor/picker/button flags matching Dear ImGui <c>ImGuiColorEditFlags_</c> (1.92.9b).</summary>
[Flags]
public enum OverlayColorEditFlags : uint
{
    /// <summary>Default color widget options.</summary>
    None = 0,

    /// <summary>Ignore alpha component.</summary>
    NoAlpha = 1u << 1,

    /// <summary>Disable popup color picker when clicking preview square.</summary>
    NoPicker = 1u << 2,

    /// <summary>Disable right-click options menu.</summary>
    NoOptions = 1u << 3,

    /// <summary>Hide inline color preview square.</summary>
    NoSmallPreview = 1u << 4,

    /// <summary>Hide numeric channel inputs.</summary>
    NoInputs = 1u << 5,

    /// <summary>Disable hover tooltip on color square.</summary>
    NoTooltip = 1u << 6,

    /// <summary>Hide inline text label.</summary>
    NoLabel = 1u << 7,

    /// <summary>Hide side preview swatch in picker.</summary>
    NoSidePreview = 1u << 8,

    /// <summary>Disable color drag-and-drop.</summary>
    NoDragDrop = 1u << 9,

    /// <summary>Disable border around color button.</summary>
    NoBorder = 1u << 10,

    /// <summary>Render preview square fully opaque.</summary>
    AlphaOpaque = 1u << 12,

    /// <summary>Disable checkerboard background behind transparent colors.</summary>
    AlphaNoBg = 1u << 13,

    /// <summary>Render half-opaque / half-transparent preview swatch.</summary>
    AlphaPreviewHalf = 1u << 14,

    /// <summary>Show alpha gradient bar in picker.</summary>
    AlphaBar = 1u << 18,

    /// <summary>Allow HDR component values outside 0..1.</summary>
    Hdr = 1u << 19,

    /// <summary>Display RGB channels.</summary>
    DisplayRgb = 1u << 20,

    /// <summary>Display HSV channels.</summary>
    DisplayHsv = 1u << 21,

    /// <summary>Display hex representation.</summary>
    DisplayHex = 1u << 22,

    /// <summary>Format channels as 0..255 integers.</summary>
    Uint8 = 1u << 23,

    /// <summary>Format channels as 0..1 floats.</summary>
    Float = 1u << 24,

    /// <summary>Use vertical hue bar + saturation/value rectangle in picker.</summary>
    PickerHueBar = 1u << 25,

    /// <summary>Use hue wheel + saturation/value triangle in picker.</summary>
    PickerHueWheel = 1u << 26,

    /// <summary>Interpret input/output values as RGB.</summary>
    InputRgb = 1u << 28,

    /// <summary>Interpret input/output values as HSV.</summary>
    InputHsv = 1u << 29,
}

/// <summary>Table column sort direction matching Dear ImGui <c>ImGuiSortDirection</c>.</summary>
public enum OverlaySortDirection : byte
{
    /// <summary>Not sorted.</summary>
    None = 0,

    /// <summary>Ascending order (A-&gt;Z, 0-&gt;9).</summary>
    Ascending = 1,

    /// <summary>Descending order (Z-&gt;A, 9-&gt;0).</summary>
    Descending = 2,
}

/// <summary>Table background target layer matching Dear ImGui <c>ImGuiTableBgTarget_</c>.</summary>
public enum OverlayTableBgTarget
{
    /// <summary>No background target.</summary>
    None = 0,

    /// <summary>Base row background layer 0 (overrides alternating RowBg).</summary>
    RowBg0 = 1,

    /// <summary>Overlay row background layer 1 (blended over RowBg0, e.g. selection highlight).</summary>
    RowBg1 = 2,

    /// <summary>Top-most individual cell background layer.</summary>
    CellBg = 3,
}

/// <summary>Typed Dear ImGui style color indices matching <c>ImGuiCol_</c> (1.92.9b).</summary>
public enum OverlayStyleColor
{
    /// <summary>Primary text color.</summary>
    Text = 0,
    /// <summary>Disabled/muted text color.</summary>
    TextDisabled = 1,
    /// <summary>Normal window background.</summary>
    WindowBg = 2,
    /// <summary>Child window background.</summary>
    ChildBg = 3,
    /// <summary>Popup, menu, and tooltip background.</summary>
    PopupBg = 4,
    /// <summary>Window and widget border color.</summary>
    Border = 5,
    /// <summary>Border drop shadow color.</summary>
    BorderShadow = 6,
    /// <summary>Widget frame background (inputs, sliders, checkboxes).</summary>
    FrameBg = 7,
    /// <summary>Hovered widget frame background.</summary>
    FrameBgHovered = 8,
    /// <summary>Active widget frame background.</summary>
    FrameBgActive = 9,
    /// <summary>Unfocused window title bar background.</summary>
    TitleBg = 10,
    /// <summary>Focused window title bar background.</summary>
    TitleBgActive = 11,
    /// <summary>Collapsed window title bar background.</summary>
    TitleBgCollapsed = 12,
    /// <summary>Window menu bar background.</summary>
    MenuBarBg = 13,
    /// <summary>Scrollbar track background.</summary>
    ScrollbarBg = 14,
    /// <summary>Scrollbar grab handle.</summary>
    ScrollbarGrab = 15,
    /// <summary>Hovered scrollbar grab handle.</summary>
    ScrollbarGrabHovered = 16,
    /// <summary>Active scrollbar grab handle.</summary>
    ScrollbarGrabActive = 17,
    /// <summary>Checkbox check mark and radio dot.</summary>
    CheckMark = 18,
    /// <summary>Selected checkbox background.</summary>
    CheckboxSelectedBg = 19,
    /// <summary>Slider grab handle.</summary>
    SliderGrab = 20,
    /// <summary>Active slider grab handle.</summary>
    SliderGrabActive = 21,
    /// <summary>Button background.</summary>
    Button = 22,
    /// <summary>Hovered button background.</summary>
    ButtonHovered = 23,
    /// <summary>Active/pressed button background.</summary>
    ButtonActive = 24,
    /// <summary>CollapsingHeader, TreeNode, Selectable, and MenuItem background.</summary>
    Header = 25,
    /// <summary>Hovered header/selectable background.</summary>
    HeaderHovered = 26,
    /// <summary>Active header/selectable background.</summary>
    HeaderActive = 27,
    /// <summary>Separator line color.</summary>
    Separator = 28,
    /// <summary>Hovered separator color.</summary>
    SeparatorHovered = 29,
    /// <summary>Active separator color.</summary>
    SeparatorActive = 30,
    /// <summary>Window resize grip color.</summary>
    ResizeGrip = 31,
    /// <summary>Hovered window resize grip color.</summary>
    ResizeGripHovered = 32,
    /// <summary>Active window resize grip color.</summary>
    ResizeGripActive = 33,
    /// <summary>InputText caret color.</summary>
    InputTextCursor = 34,
    /// <summary>Hovered tab background.</summary>
    TabHovered = 35,
    /// <summary>Unselected tab background.</summary>
    Tab = 36,
    /// <summary>Selected tab background.</summary>
    TabSelected = 37,
    /// <summary>Selected tab top overline.</summary>
    TabSelectedOverline = 38,
    /// <summary>Dimmed unselected tab background.</summary>
    TabDimmed = 39,
    /// <summary>Dimmed selected tab background.</summary>
    TabDimmedSelected = 40,
    /// <summary>Dimmed selected tab top overline.</summary>
    TabDimmedSelectedOverline = 41,
    /// <summary>Docking preview highlight.</summary>
    DockingPreview = 42,
    /// <summary>Empty dockspace background.</summary>
    DockingEmptyBg = 43,
    /// <summary>ImGui built-in plot line color.</summary>
    PlotLines = 44,
    /// <summary>Hovered ImGui built-in plot line color.</summary>
    PlotLinesHovered = 45,
    /// <summary>ImGui built-in histogram color.</summary>
    PlotHistogram = 46,
    /// <summary>Hovered ImGui built-in histogram color.</summary>
    PlotHistogramHovered = 47,
    /// <summary>Table header row background.</summary>
    TableHeaderBg = 48,
    /// <summary>Table outer and header border color.</summary>
    TableBorderStrong = 49,
    /// <summary>Table inner grid border color.</summary>
    TableBorderLight = 50,
    /// <summary>Table even row background.</summary>
    TableRowBg = 51,
    /// <summary>Table odd row background.</summary>
    TableRowBgAlt = 52,
    /// <summary>Hyperlink text color.</summary>
    TextLink = 53,
    /// <summary>Selected text highlight background.</summary>
    TextSelectedBg = 54,
    /// <summary>Tree hierarchy guide lines color.</summary>
    TreeLines = 55,
    /// <summary>Drag-and-drop target border highlight.</summary>
    DragDropTarget = 56,
    /// <summary>Drag-and-drop target fill highlight.</summary>
    DragDropTargetBg = 57,
    /// <summary>Unsaved document dot marker.</summary>
    UnsavedMarker = 58,
    /// <summary>Keyboard/gamepad navigation highlight.</summary>
    NavCursor = 59,
    /// <summary>Window switcher highlight border.</summary>
    NavWindowingHighlight = 60,
    /// <summary>Window switcher backdrop dim color.</summary>
    NavWindowingDimBg = 61,
    /// <summary>Modal popup backdrop dim color.</summary>
    ModalWindowDimBg = 62,
}

/// <summary>Typed Dear ImGui style variable indices matching <c>ImGuiStyleVar_</c> (1.92.9b).</summary>
public enum OverlayStyleVar
{
    /// <summary>Global alpha multiplier (float).</summary>
    Alpha = 0,
    /// <summary>Disabled block alpha multiplier (float).</summary>
    DisabledAlpha = 1,
    /// <summary>Window inner padding (Vec2).</summary>
    WindowPadding = 2,
    /// <summary>Window corner rounding (float).</summary>
    WindowRounding = 3,
    /// <summary>Window border thickness (float).</summary>
    WindowBorderSize = 4,
    /// <summary>Minimum window size (Vec2).</summary>
    WindowMinSize = 5,
    /// <summary>Window title text alignment (Vec2).</summary>
    WindowTitleAlign = 6,
    /// <summary>Child corner rounding (float).</summary>
    ChildRounding = 7,
    /// <summary>Child border thickness (float).</summary>
    ChildBorderSize = 8,
    /// <summary>Popup corner rounding (float).</summary>
    PopupRounding = 9,
    /// <summary>Popup border thickness (float).</summary>
    PopupBorderSize = 10,
    /// <summary>Widget frame padding (Vec2).</summary>
    FramePadding = 11,
    /// <summary>Widget frame corner rounding (float).</summary>
    FrameRounding = 12,
    /// <summary>Widget frame border thickness (float).</summary>
    FrameBorderSize = 13,
    /// <summary>Horizontal and vertical spacing between items (Vec2).</summary>
    ItemSpacing = 14,
    /// <summary>Spacing between sub-elements of a widget (Vec2).</summary>
    ItemInnerSpacing = 15,
    /// <summary>Horizontal indentation step (float).</summary>
    IndentSpacing = 16,
    /// <summary>Table cell padding (Vec2).</summary>
    CellPadding = 17,
    /// <summary>Scrollbar width/height (float).</summary>
    ScrollbarSize = 18,
    /// <summary>Scrollbar corner rounding (float).</summary>
    ScrollbarRounding = 19,
    /// <summary>Scrollbar padding (float).</summary>
    ScrollbarPadding = 20,
    /// <summary>Minimum slider/scrollbar grab width (float).</summary>
    GrabMinSize = 21,
    /// <summary>Slider grab rounding (float).</summary>
    GrabRounding = 22,
    /// <summary>Image corner rounding (float).</summary>
    ImageRounding = 23,
    /// <summary>Image border thickness (float).</summary>
    ImageBorderSize = 24,
    /// <summary>Tab corner rounding (float).</summary>
    TabRounding = 25,
    /// <summary>Tab border thickness (float).</summary>
    TabBorderSize = 26,
    /// <summary>Base minimum tab width (float).</summary>
    TabMinWidthBase = 27,
    /// <summary>Shrunk minimum tab width (float).</summary>
    TabMinWidthShrink = 28,
    /// <summary>Tab bar divider thickness (float).</summary>
    TabBarBorderSize = 29,
    /// <summary>Active tab overline thickness (float).</summary>
    TabBarOverlineSize = 30,
    /// <summary>Table angled header angle in radians (float).</summary>
    TableAngledHeadersAngle = 31,
    /// <summary>Table angled header text alignment (Vec2).</summary>
    TableAngledHeadersTextAlign = 32,
    /// <summary>Tree line thickness (float).</summary>
    TreeLinesSize = 33,
    /// <summary>Tree line corner rounding (float).</summary>
    TreeLinesRounding = 34,
    /// <summary>Menu item corner rounding (float).</summary>
    MenuItemRounding = 35,
    /// <summary>Selectable corner rounding (float).</summary>
    SelectableRounding = 36,
    /// <summary>Drag-and-drop highlight corner rounding (float).</summary>
    DragDropTargetRounding = 37,
    /// <summary>Button label text alignment (Vec2).</summary>
    ButtonTextAlign = 38,
    /// <summary>Selectable label text alignment (Vec2).</summary>
    SelectableTextAlign = 39,
    /// <summary>Separator thickness (float).</summary>
    SeparatorSize = 40,
    /// <summary>SeparatorText border thickness (float).</summary>
    SeparatorTextBorderSize = 41,
    /// <summary>SeparatorText alignment (Vec2).</summary>
    SeparatorTextAlign = 42,
    /// <summary>SeparatorText padding (Vec2).</summary>
    SeparatorTextPadding = 43,
    /// <summary>Docking splitter thickness (float).</summary>
    DockingSeparatorSize = 44,
}

/// <summary>Typed ImPlot flags matching <c>ImPlotFlags_</c>.</summary>
[Flags]
public enum OverlayPlotFlags : uint
{
    /// <summary>Default interactive plot.</summary>
    None = 0,
    /// <summary>Hide plot title.</summary>
    NoTitle = 1u << 0,
    /// <summary>Hide plot legend.</summary>
    NoLegend = 1u << 1,
    /// <summary>Hide hover coordinate readout inside plot.</summary>
    NoMouseText = 1u << 2,
    /// <summary>Disable all mouse/keyboard interaction with the plot.</summary>
    NoInputs = 1u << 3,
    /// <summary>Disable right-click plot context menus.</summary>
    NoMenus = 1u << 4,
    /// <summary>Disable right-drag box zoom selection.</summary>
    NoBoxSelect = 1u << 5,
    /// <summary>Do not draw outer frame border/background.</summary>
    NoFrame = 1u << 6,
    /// <summary>Constrain X and Y axes to equal units per pixel.</summary>
    Equal = 1u << 7,
    /// <summary>Draw full-plot crosshairs when hovered.</summary>
    Crosshairs = 1u << 8,
    /// <summary>Minimal sparkline/canvas style hiding title, legend, menus, box-select, and mouse text.</summary>
    CanvasOnly = NoTitle | NoLegend | NoMenus | NoBoxSelect | NoMouseText,
}

/// <summary>ImPlot axis slot identifier matching <c>ImAxis_</c>.</summary>
public enum OverlayPlotAxis : byte
{
    /// <summary>Primary horizontal axis (bottom).</summary>
    X1 = 0,
    /// <summary>Secondary horizontal axis.</summary>
    X2 = 1,
    /// <summary>Tertiary horizontal axis.</summary>
    X3 = 2,
    /// <summary>Primary vertical axis (left).</summary>
    Y1 = 3,
    /// <summary>Secondary vertical axis (right).</summary>
    Y2 = 4,
    /// <summary>Tertiary vertical axis.</summary>
    Y3 = 5,
}

/// <summary>ImPlot axis scale transformation matching <c>ImPlotScale_</c>.</summary>
public enum OverlayPlotAxisScale : byte
{
    /// <summary>Default linear scale.</summary>
    Linear = 0,
    /// <summary>Unix timestamp date/time scale.</summary>
    Time = 1,
    /// <summary>Base-10 logarithmic scale.</summary>
    Log10 = 2,
    /// <summary>Symmetric logarithmic scale.</summary>
    SymLog = 3,
}

/// <summary>ImPlot axis configuration flags matching <c>ImPlotAxisFlags_</c>.</summary>
[Flags]
public enum OverlayPlotAxisFlags : uint
{
    /// <summary>Default axis flags.</summary>
    None = 0,
    /// <summary>Hide axis label.</summary>
    NoLabel = 1u << 0,
    /// <summary>Hide grid lines.</summary>
    NoGridLines = 1u << 1,
    /// <summary>Hide tick marks.</summary>
    NoTickMarks = 1u << 2,
    /// <summary>Hide tick labels.</summary>
    NoTickLabels = 1u << 3,
    /// <summary>Do not auto-fit on initial frame.</summary>
    NoInitialFit = 1u << 4,
    /// <summary>Disable right-click axis menu.</summary>
    NoMenus = 1u << 5,
    /// <summary>Render ticks and labels on the opposite side (right/top).</summary>
    Opposite = 1u << 8,
    /// <summary>Render grid lines in front of plotted data.</summary>
    Foreground = 1u << 9,
    /// <summary>Invert axis direction.</summary>
    Invert = 1u << 10,
    /// <summary>Continuously auto-fit axis range to plotted data.</summary>
    AutoFit = 1u << 11,
    /// <summary>Auto-fit only points inside orthogonal axis visible range.</summary>
    RangeFit = 1u << 12,
    /// <summary>Lock minimum axis limit.</summary>
    LockMin = 1u << 14,
    /// <summary>Lock maximum axis limit.</summary>
    LockMax = 1u << 15,
    /// <summary>Lock both minimum and maximum axis limits.</summary>
    Lock = LockMin | LockMax,
    /// <summary>Hide labels, grid lines, ticks, and tick labels.</summary>
    NoDecorations = NoLabel | NoGridLines | NoTickMarks | NoTickLabels,
    /// <summary>Default styling for secondary auxiliary axes (no grid lines, opposite side).</summary>
    AuxDefault = NoGridLines | Opposite,
}

/// <summary>ImPlot scatter/line point marker style matching <c>ImPlotMarker_</c>.</summary>
public enum OverlayPlotMarker : sbyte
{
    /// <summary>No marker.</summary>
    None = -2,
    /// <summary>Automatic cycling marker.</summary>
    Auto = -1,
    /// <summary>Circle marker.</summary>
    Circle = 0,
    /// <summary>Square marker.</summary>
    Square = 1,
    /// <summary>Diamond marker.</summary>
    Diamond = 2,
    /// <summary>Upward triangle marker.</summary>
    Up = 3,
    /// <summary>Downward triangle marker.</summary>
    Down = 4,
    /// <summary>Leftward triangle marker.</summary>
    Left = 5,
    /// <summary>Rightward triangle marker.</summary>
    Right = 6,
    /// <summary>Cross (X) marker.</summary>
    Cross = 7,
    /// <summary>Plus (+) marker.</summary>
    Plus = 8,
    /// <summary>Asterisk (*) marker.</summary>
    Asterisk = 9,
}

/// <summary>ImPlot histogram options matching <c>ImPlotHistogramFlags_</c>.</summary>
[Flags]
public enum OverlayPlotHistogramFlags : uint
{
    /// <summary>Default vertical count histogram.</summary>
    None = 0,
    /// <summary>Render histogram bars horizontally.</summary>
    Horizontal = 1u << 10,
    /// <summary>Accumulate previous bin counts (CDF).</summary>
    Cumulative = 1u << 11,
    /// <summary>Normalize bin heights to probability density (PDF/CDF).</summary>
    Density = 1u << 12,
    /// <summary>Exclude samples outside the explicit range from normalization.</summary>
    NoOutliers = 1u << 13,
}

/// <summary>Built-in ImPlot colormaps matching <c>ImPlotColormap_</c>.</summary>
public enum OverlayPlotColormap
{
    /// <summary>Seaborn Deep qualitative palette.</summary>
    Deep = 0,
    /// <summary>Matplotlib Set1 qualitative palette.</summary>
    Dark = 1,
    /// <summary>Pastel qualitative palette.</summary>
    Pastel = 2,
    /// <summary>Paired qualitative palette.</summary>
    Paired = 3,
    /// <summary>Perceptually uniform Viridis sequential colormap.</summary>
    Viridis = 4,
    /// <summary>Perceptually uniform Plasma sequential colormap.</summary>
    Plasma = 5,
    /// <summary>Hot black-red-yellow-white colormap.</summary>
    Hot = 6,
    /// <summary>Cool cyan-magenta colormap.</summary>
    Cool = 7,
    /// <summary>Pink sequential colormap.</summary>
    Pink = 8,
    /// <summary>Jet rainbow colormap.</summary>
    Jet = 9,
    /// <summary>Twilight cyclic colormap.</summary>
    Twilight = 10,
    /// <summary>Red-Blue diverging colormap.</summary>
    RdBu = 11,
    /// <summary>Brown-BlueGreen diverging colormap.</summary>
    BrBG = 12,
    /// <summary>Pink-YellowGreen diverging colormap.</summary>
    PiYG = 13,
    /// <summary>Spectral diverging colormap.</summary>
    Spectral = 14,
    /// <summary>White-to-black grayscale colormap.</summary>
    Greys = 15,
}

/// <summary>Semantic U5 ABGR packed colors matching Dear ImGui <c>IM_COL32(r, g, b, a)</c>.</summary>
public static class OverlayColors
{
    /// <summary>Packs 8-bit RGBA components into Dear ImGui <c>ImU32</c> (ABGR little-endian).</summary>
    public static uint Rgba(byte r, byte g, byte b, byte a = 255) =>
        r | ((uint)g << 8) | ((uint)b << 16) | ((uint)a << 24);

    /// <summary>Primary bright text.</summary>
    public static readonly uint Text = Rgba(238, 240, 244);

    /// <summary>Secondary muted text (matches U5 <c>TextDisabled = 0.64</c>).</summary>
    public static readonly uint Muted = Rgba(163, 163, 163);

    /// <summary>Positive / connected / synced green.</summary>
    public static readonly uint Ok = Rgba(102, 217, 102);

    /// <summary>Warning / changed / highlight yellow.</summary>
    public static readonly uint Warn = Rgba(255, 217, 64);

    /// <summary>Error / disconnect / slow red.</summary>
    public static readonly uint Bad = Rgba(255, 102, 89);

    /// <summary>Accent cyan/blue for headings and selections.</summary>
    public static readonly uint Accent = Rgba(106, 184, 255);

    /// <summary>PoE gold accent for highlights and markers.</summary>
    public static readonly uint Gold = Rgba(218, 178, 104);

    /// <summary>Neutral badge chip background.</summary>
    public static readonly uint ChipBg = Rgba(46, 52, 64);

    /// <summary>Positive badge chip background.</summary>
    public static readonly uint ChipOkBg = Rgba(30, 74, 40);

    /// <summary>Warning badge chip background.</summary>
    public static readonly uint ChipWarnBg = Rgba(84, 68, 22);

    /// <summary>Error badge chip background.</summary>
    public static readonly uint ChipBadBg = Rgba(88, 30, 30);

    /// <summary>Solid dark opaque window/canvas backdrop.</summary>
    public static readonly uint CanvasBg = Rgba(15, 17, 21);
}

/// <summary>Read-only snapshot of the native Dear ImGui overlay backend state.</summary>
public sealed record OverlayState(
    OverlayBackend Backend,
    bool IsInitialized,
    bool IsVisible,
    bool WantCaptureMouse,
    bool WantCaptureKeyboard,
    bool WantTextInput,
    bool HasFailed,
    bool HasModalAlerts,
    uint DisplayWidth,
    uint DisplayHeight,
    float EffectiveScale,
    float Fps,
    float FrameMs,
    uint TextureCount,
    ulong RenderedFrames,
    ulong WindowHandle,
    uint DroppedEvents)
{
    /// <summary>Empty state returned when no overlay backend is initialized.</summary>
    public static OverlayState Empty { get; } = new(
        OverlayBackend.None, false, false, false, false, false, false, false,
        0, 0, 1.0f, 0f, 0f, 0, 0, 0, 0);
}

/// <summary>Host-level configuration applied to the native overlay backend.</summary>
public sealed record OverlayConfig(
    uint ToggleVirtualKey = 0x2Du,
    uint SnapshotVirtualKey = 0x24u,
    float ScaleOverride = 0.0f,
    bool OpaqueBackground = true,
    bool Enabled = true,
    bool HasModalAlerts = false,
    string? IniPath = null);

/// <summary>Opaque handle to a dynamic RGBA32 overlay texture uploaded to the GPU backend.</summary>
public readonly record struct OverlayTextureHandle(uint Id)
{
    /// <summary>Gets whether this handle refers to a valid uploaded texture.</summary>
    public bool IsValid => Id != 0;
}

/// <summary>Opaque handle to a custom TTF/OTF font uploaded to the overlay font atlas.</summary>
public readonly record struct OverlayFontHandle(uint Id)
{
    /// <summary>Gets whether this handle refers to a registered custom font.</summary>
    public bool IsValid => Id != 0;

    /// <summary>Represents the built-in default overlay vector font.</summary>
    public static OverlayFontHandle Default => default;
}

/// <summary>Snapshot of the shared overlay dynamic GPU texture budget.</summary>
/// <param name="Used">Live and queued overlay textures across all loaded mods and the host.</param>
/// <param name="UsedByThisMod">Textures owned or held via <c>LoadGameTexture</c> by the calling mod.</param>
/// <param name="Limit">Maximum number of dynamic textures the overlay backend can hold simultaneously.</param>
public readonly record struct OverlayTextureBudget(int Used, int UsedByThisMod, int Limit);

/// <summary>Snapshot of the shared overlay custom font atlas budget.</summary>
/// <param name="Used">Registered and queued custom fonts across all loaded mods and the host.</param>
/// <param name="UsedByThisMod">Custom fonts owned by the calling mod.</param>
/// <param name="Limit">Maximum number of custom fonts the overlay runtime can hold simultaneously.</param>
public readonly record struct OverlayFontBudget(int Used, int UsedByThisMod, int Limit);

/// <summary>Two-dimensional floating-point vector in swapchain/layout pixels.</summary>
public readonly record struct OverlayVec2(float X, float Y);

/// <summary>Two-dimensional double-precision coordinate in ImPlot axis units.</summary>
public readonly record struct OverlayPlotPoint(double X, double Y);

/// <summary>Detailed click report returned by <see cref="IOverlayDraw.SelectableEx"/>.</summary>
public readonly record struct OverlaySelectableResult(
    bool Clicked,
    bool RightClicked,
    bool DoubleClicked);

/// <summary>Visible item range returned by <see cref="IOverlayDraw.BeginListClipper"/> for virtualized lists and tables.</summary>
public readonly record struct OverlayListClipperRange(
    int DisplayStart,
    int DisplayEnd,
    int TotalCount,
    float ItemHeight);

/// <summary>Single column sorting criterion reported by <see cref="IOverlayDraw.TableGetSortSpecs"/>.</summary>
public readonly record struct OverlayTableColumnSortSpec(
    int ColumnIndex,
    uint ColumnUserId,
    int SortOrder,
    OverlaySortDirection Direction);

/// <summary>Active multi-column sort specification for a sortable Dear ImGui table.</summary>
public sealed record OverlayTableSortSpecs(
    IReadOnlyList<OverlayTableColumnSortSpec> Specs,
    bool IsDirty)
{
    /// <summary>Empty non-dirty sort specification.</summary>
    public static OverlayTableSortSpecs Empty { get; } = new([], false);
}

/// <summary>Metadata describing a sidebar tab contributed by any LECE mod to the Mod-Tab Hub.</summary>
public sealed record OverlayTabDescriptor(
    string Id,
    string Label,
    string Group = "MODS",
    int Order = 100,
    string? Summary = null,
    string? OwnerModId = null);

/// <summary>Registered tab descriptor paired with its fault-isolated draw callback.</summary>
public sealed record OverlayRegisteredTab(
    OverlayTabDescriptor Descriptor,
    Action<IOverlayDraw> OnDraw);

/// <summary>Mouse and modifier interaction report for an interactive clipped DrawList canvas.</summary>
public readonly record struct OverlayCanvasInput(
    float MouseX,
    float MouseY,
    float DragDeltaX,
    float DragDeltaY,
    float Wheel,
    float Width,
    float Height,
    bool IsHovered,
    bool LeftClicked,
    bool RightClicked,
    bool IsDragging,
    bool MiddleClicked = false,
    bool DoubleClicked = false,
    bool IsRightDragging = false,
    bool IsMiddleDragging = false,
    float RightDragDeltaX = 0f,
    float RightDragDeltaY = 0f,
    float MiddleDragDeltaX = 0f,
    float MiddleDragDeltaY = 0f,
    OverlayKeyModifiers KeyModifiers = OverlayKeyModifiers.None);

/// <summary>Interaction flags returned from <see cref="IOverlayDraw.InputText"/>.</summary>
public readonly record struct OverlayInputTextResult(
    bool Changed,
    bool Submitted,
    bool TabPressed,
    int HistoryDelta);

/// <summary>Single unified native or managed log entry exposed to overlay Log tabs and control plane.</summary>
public readonly record struct OverlayLogEntry(
    long Sequence,
    string Source,
    string Level,
    string Message);

/// <summary>
/// Thread-safe, ALC-safe immediate-mode Dear ImGui + ImPlot writer passed to client mods on the game thread.
/// Encodes a validated binary command stream replayed natively on the DX12/Vulkan <c>Present</c> thread.
/// </summary>
public interface IOverlayDraw
{
    /// <summary>Current overlay backend state snapshot for this frame.</summary>
    OverlayState State { get; }

    /// <summary>Current effective DPI/user UI scale factor.</summary>
    float Scale { get; }

    /// <summary>Registers global pass-through virtual-key hotkeys (e.g. capture checklist bindings).</summary>
    void SetPassthroughHotkeys(ReadOnlySpan<ushort> virtualKeys);

    /// <summary>Enables or disables one-shot physical key capture for hotkey rebinding.</summary>
    void SetHotkeyCapture(bool capturing);

    /// <summary>Positions the next window in swapchain pixels.</summary>
    void SetNextWindowPos(float x, float y, OverlayCond cond = OverlayCond.FirstUseEver, float pivotX = 0f, float pivotY = 0f);

    /// <summary>Sizes the next window in swapchain pixels.</summary>
    void SetNextWindowSize(float width, float height, OverlayCond cond = OverlayCond.FirstUseEver);

    /// <summary>Clamps min/max dimensions for the next window.</summary>
    void SetNextWindowSizeConstraints(float minW, float minH, float maxW, float maxH);

    /// <summary>Overrides background alpha for the next window (use <c>1.0f</c> on main/popup windows to avoid sRGB bleed).</summary>
    void SetNextWindowBgAlpha(float alpha);

    /// <summary>Sets width of the next widget (negative values leave right margin).</summary>
    void SetNextItemWidth(float width);

    /// <summary>Requests keyboard focus on the upcoming widget.</summary>
    void SetKeyboardFocusHere(int offset = 0);

    /// <summary>Scrolls the current container to keep the cursor visible (<c>1.0f</c> = bottom).</summary>
    void SetScrollHereY(float centerYRatio = 1.0f);

    /// <summary>Begins a top-level overlay window. Always pair with <see cref="EndWindow"/>.</summary>
    bool BeginWindow(string title, ref bool open, OverlayWindowFlags flags = OverlayWindowFlags.None);

    /// <summary>Begins a non-closable top-level overlay window. Always pair with <see cref="EndWindow"/>.</summary>
    void BeginWindow(string title, OverlayWindowFlags flags = OverlayWindowFlags.None);

    /// <summary>Ends the current top-level window.</summary>
    void EndWindow();

    /// <summary>Begins a scrollable child pane. Always pair with <see cref="EndChild"/>.</summary>
    void BeginChild(string id, float width = 0f, float height = 0f, OverlayChildFlags childFlags = OverlayChildFlags.None, OverlayWindowFlags windowFlags = OverlayWindowFlags.None);

    /// <summary>Ends the current child pane.</summary>
    void EndChild();

    /// <summary>Begins a tab bar. Always pair with <see cref="EndTabBar"/>.</summary>
    void BeginTabBar(string id, uint flags = 0);

    /// <summary>Ends the current tab bar.</summary>
    void EndTabBar();

    /// <summary>Begins a tab item; returns <c>true</c> if activated on the prior frame. Always pair with <see cref="EndTabItem"/>.</summary>
    bool BeginTabItem(string label, OverlayTabItemFlags flags = OverlayTabItemFlags.None);

    /// <summary>Ends the current tab item.</summary>
    void EndTabItem();

    /// <summary>Begins a structured data table. Always pair with <see cref="EndTable"/>.</summary>
    void BeginTable(string id, int columns, OverlayTableFlags flags = OverlayTableFlags.DataTable, float outerWidth = 0f, float outerHeight = 0f);

    /// <summary>Declares a table column.</summary>
    void TableSetupColumn(string label, OverlayTableColumnFlags flags = OverlayTableColumnFlags.None, float initWidthOrWeight = 0f);

    /// <summary>Freezes top rows / leading columns during scrolling.</summary>
    void TableSetupScrollFreeze(int cols, int rows);

    /// <summary>Emits the table header row.</summary>
    void TableHeadersRow();

    /// <summary>Advances to a new table row.</summary>
    void TableNextRow(uint rowFlags = 0, float minRowHeight = 0f);

    /// <summary>Advances to the next column cell.</summary>
    void TableNextColumn();

    /// <summary>Selects a specific zero-based column index.</summary>
    void TableSetColumnIndex(int columnIndex);

    /// <summary>Ends the current table.</summary>
    void EndTable();

    /// <summary>Begins a collapsible section header. Always pair with <see cref="EndCollapsingHeader"/>.</summary>
    bool BeginCollapsingHeader(string label, OverlayTreeNodeFlags flags = OverlayTreeNodeFlags.None, bool? forceOpen = null);

    /// <summary>Ends the current collapsible section.</summary>
    void EndCollapsingHeader();

    /// <summary>Begins a horizontal/vertical layout group.</summary>
    void BeginGroup();

    /// <summary>Ends the current layout group.</summary>
    void EndGroup();

    /// <summary>Begins a modal popup dialog; returns <c>true</c> if closed by user. Always pair with <see cref="EndPopup"/>.</summary>
    bool BeginPopupModal(string title, bool openNow = false, OverlayWindowFlags flags = OverlayWindowFlags.AlwaysAutoResize);

    /// <summary>Closes the currently executing popup modal.</summary>
    void CloseCurrentPopup();

    /// <summary>Ends the current popup modal.</summary>
    void EndPopup();

    /// <summary>Begins a hover tooltip attached to the immediately preceding item. Always pair with <see cref="EndTooltip"/>.</summary>
    void BeginItemTooltip();

    /// <summary>Ends the current hover tooltip.</summary>
    void EndTooltip();

    /// <summary>Begins a visually dimmed disabled block. Always pair with <see cref="EndDisabled"/>.</summary>
    void BeginDisabled(bool disabled = true);

    /// <summary>Ends the current disabled block.</summary>
    void EndDisabled();

    /// <summary>Places the next widget on the same line as the previous one.</summary>
    void SameLine(float offsetFromStartX = 0f, float spacing = -1f);

    /// <summary>Draws a horizontal divider rule.</summary>
    void Separator();

    /// <summary>Draws a labeled horizontal section divider.</summary>
    void SeparatorText(string label);

    /// <summary>Inserts vertical spacing.</summary>
    void Spacing();

    /// <summary>Inserts an invisible spacer box.</summary>
    void Dummy(float width, float height);

    /// <summary>Indents subsequent widgets.</summary>
    void Indent(float width = 0f);

    /// <summary>Unindents subsequent widgets.</summary>
    void Unindent(float width = 0f);

    /// <summary>Pushes an integer scope onto the widget ID stack.</summary>
    void PushId(int id);

    /// <summary>Pushes a string scope onto the widget ID stack.</summary>
    void PushId(string id);

    /// <summary>Pops the top widget ID scope.</summary>
    void PopId();

    /// <summary>Pushes a Dear ImGui <c>ImGuiCol</c> override color (packed ABGR).</summary>
    void PushStyleColor(int imguiColIndex, uint abgr);

    /// <summary>Pops one or more style color overrides.</summary>
    void PopStyleColor(int count = 1);

    /// <summary>Pushes a scalar Dear ImGui <c>ImGuiStyleVar</c> override.</summary>
    void PushStyleVar(int imguiStyleVarIndex, float value);

    /// <summary>Pushes a 2D vector Dear ImGui <c>ImGuiStyleVar</c> override.</summary>
    void PushStyleVar(int imguiStyleVarIndex, float x, float y);

    /// <summary>Pops one or more style variable overrides.</summary>
    void PopStyleVar(int count = 1);

    /// <summary>Moves local layout cursor X coordinate.</summary>
    void SetCursorPosX(float x);

    /// <summary>Moves local layout cursor Y coordinate.</summary>
    void SetCursorPosY(float y);

    /// <summary>Draws literal unformatted text.</summary>
    void Text(string text);

    /// <summary>Draws literal unformatted text with an explicit ABGR color.</summary>
    void TextColored(uint abgr, string text);

    /// <summary>Draws wrapped literal text (optional ABGR color).</summary>
    void TextWrapped(string text, uint? abgr = null);

    /// <summary>Draws secondary muted text.</summary>
    void TextDisabled(string text);

    /// <summary>Draws a bulleted line of literal text.</summary>
    void BulletText(string text);

    /// <summary>Draws a progress bar (<c>fraction</c> in <c>0..1</c>).</summary>
    void ProgressBar(float fraction, float width = -1f, float height = 0f, string? overlay = null);

    /// <summary>Draws a compact rounded status badge chip.</summary>
    void BadgeChip(string label, uint backgroundAbgr, uint foregroundAbgr);

    /// <summary>Draws a push button; returns <c>true</c> when clicked.</summary>
    bool Button(string label, float width = 0f, float height = 0f);

    /// <summary>Draws a compact inline button; returns <c>true</c> when clicked.</summary>
    bool SmallButton(string label);

    /// <summary>Draws a compact button that copies <paramref name="textToCopy"/> straight to the OS clipboard.</summary>
    bool CopyButton(string label, string textToCopy);

    /// <summary>Draws a toggle checkbox; updates <paramref name="value"/> and returns <c>true</c> when toggled.</summary>
    bool Checkbox(string label, ref bool value);

    /// <summary>Draws a selectable row/button; returns <c>true</c> on left-click.</summary>
    bool Selectable(string label, bool selected = false, OverlaySelectableFlags flags = OverlaySelectableFlags.None, float width = 0f, float height = 0f);

    /// <summary>Draws an editable UTF-8 text input with native zero-lag editing, Tab completion, and Up/Down history.</summary>
    OverlayInputTextResult InputText(
        string label,
        ref string value,
        string? hint = null,
        int maxLength = 512,
        OverlayInputTextFlags flags = OverlayInputTextFlags.None,
        bool forceSetBuffer = false);

    /// <summary>Draws a floating-point slider. <paramref name="format"/> is passed to Dear ImGui as a C <c>printf</c> format string; pass only trusted literal format strings.</summary>
    bool SliderFloat(string label, ref float value, float min, float max, string format = "%.2f");

    /// <summary>Draws an integer slider. <paramref name="format"/> is passed to Dear ImGui as a C <c>printf</c> format string; pass only trusted literal format strings.</summary>
    bool SliderInt(string label, ref int value, int min, int max, string format = "%d");

    /// <summary>Draws a numeric integer input with +/- step buttons.</summary>
    bool InputInt(string label, ref int value, int step = 1);

    /// <summary>Draws a dropdown combo box.</summary>
    bool Combo(string label, ref int selectedIndex, IReadOnlyList<string> items);

    /// <summary>Draws an uploaded dynamic RGBA32 texture.</summary>
    void Image(OverlayTextureHandle texture, float width, float height, float uv0X = 0f, float uv0Y = 0f, float uv1X = 1f, float uv1Y = 1f);

    /// <summary>Begins a clipped interactive <c>DrawList</c> canvas (ideal for pan/zoom walkable minimap + right-click teleport). Pair with <see cref="EndCanvas"/>.</summary>
    OverlayCanvasInput BeginCanvas(string id, float width, float height, uint backgroundAbgr);

    /// <summary>Draws an uploaded texture inside the active canvas in canvas-local coordinates.</summary>
    void CanvasImage(OverlayTextureHandle texture, float x0, float y0, float x1, float y1, uint tintAbgr = 0xFFFFFFFFu, float uv0X = 0f, float uv0Y = 0f, float uv1X = 1f, float uv1Y = 1f);

    /// <summary>Draws a line segment inside the active canvas.</summary>
    void CanvasLine(float x0, float y0, float x1, float y1, uint abgr, float thickness = 1f);

    /// <summary>Draws a rectangle outline or filled box inside the active canvas.</summary>
    void CanvasRect(float x0, float y0, float x1, float y1, uint abgr, bool filled = false, float thickness = 1f);

    /// <summary>Draws a circle outline or filled dot inside the active canvas.</summary>
    void CanvasCircle(float cx, float cy, float radius, uint abgr, bool filled = true, float thickness = 1f);

    /// <summary>Draws a triangle inside the active canvas (e.g. player facing marker).</summary>
    void CanvasTriangle(float x0, float y0, float x1, float y1, float x2, float y2, uint abgr, bool filled = true);

    /// <summary>Draws text inside the active canvas.</summary>
    void CanvasText(float x, float y, uint abgr, string text);

    /// <summary>Ends the active clipped canvas.</summary>
    void EndCanvas();

    /// <summary>Begins an interactive ImPlot chart. Always pair with <see cref="EndPlot"/>.</summary>
    void BeginPlot(string title, float width = -1f, float height = 160f, string? xLabel = null, string? yLabel = null, bool autoFit = true, double yMin = 0.0, double yMax = 0.0, uint plotFlags = 0);

    /// <summary>Plots an evenly spaced float series inside the active ImPlot chart.</summary>
    void PlotLine(string label, ReadOnlySpan<float> values, uint abgr, bool shaded = false, float xStart = 0f, float xStep = 1f);

    /// <summary>Plots paired X/Y float series inside the active ImPlot chart.</summary>
    void PlotLineXY(string label, ReadOnlySpan<float> xs, ReadOnlySpan<float> ys, uint abgr);

    /// <summary>Plots a horizontal reference threshold line inside the active ImPlot chart.</summary>
    void PlotHorizontalLine(string label, double yValue, uint abgr);

    /// <summary>Ends the active ImPlot chart.</summary>
    void EndPlot();

    // ── LECE 1.6.0 Extensions (default implementations preserve backward compatibility) ────────

    /// <summary>Pushes a typed Dear ImGui style color override (packed ABGR).</summary>
    void PushStyleColor(OverlayStyleColor color, uint abgr) => PushStyleColor((int)color, abgr);

    /// <summary>Pushes a typed scalar Dear ImGui style variable override.</summary>
    void PushStyleVar(OverlayStyleVar styleVar, float value) => PushStyleVar((int)styleVar, value);

    /// <summary>Pushes a typed 2D vector Dear ImGui style variable override.</summary>
    void PushStyleVar(OverlayStyleVar styleVar, float x, float y) => PushStyleVar((int)styleVar, x, y);

    /// <summary>Pushes a custom font (or <see cref="OverlayFontHandle.Default"/> with an optional unscaled pixel size). Always pair with <see cref="PopFont"/>.</summary>
    void PushFont(OverlayFontHandle font, float fontSizePixels = 0f) { }

    /// <summary>Pops the top font scope pushed by <see cref="PushFont"/>.</summary>
    void PopFont() { }

    /// <summary>Scales font rendering for the current window (<c>0.25f..4.0f</c>).</summary>
    void SetWindowFontScale(float scale) { }

    /// <summary>Begins a window menu bar (requires <see cref="OverlayWindowFlags.MenuBar"/> on the enclosing window). Always pair with <see cref="EndMenuBar"/>.</summary>
    void BeginMenuBar() { }

    /// <summary>Ends the current window menu bar.</summary>
    void EndMenuBar() { }

    /// <summary>Begins a top-of-screen main menu bar. Always pair with <see cref="EndMainMenuBar"/>.</summary>
    void BeginMainMenuBar() { }

    /// <summary>Ends the current main menu bar.</summary>
    void EndMainMenuBar() { }

    /// <summary>Begins a dropdown submenu inside a menu bar or popup. Always pair with <see cref="EndMenu"/>.</summary>
    void BeginMenu(string label, bool enabled = true) { }

    /// <summary>Ends the current submenu.</summary>
    void EndMenu() { }

    /// <summary>Draws a menu item; returns <c>true</c> when activated.</summary>
    bool MenuItem(string label, string? shortcut = null, bool selected = false, bool enabled = true) => false;

    /// <summary>Draws a toggleable menu item; flips <paramref name="selected"/> and returns <c>true</c> when activated.</summary>
    bool MenuItem(string label, string? shortcut, ref bool selected, bool enabled = true)
    {
        if (!MenuItem(label, shortcut, selected, enabled))
        {
            return false;
        }

        selected = !selected;
        return true;
    }

    /// <summary>Begins a collapsible hierarchical tree node; returns prior-frame open state. Always pair with <see cref="EndTreeNode"/>.</summary>
    bool BeginTreeNode(string label, OverlayTreeNodeFlags flags = OverlayTreeNodeFlags.None, bool? forceOpen = null) => false;

    /// <summary>Ends the current tree node scope.</summary>
    void EndTreeNode() { }

    /// <summary>Marks a non-modal popup as open for the upcoming <see cref="BeginPopup"/>.</summary>
    void OpenPopup(string id, OverlayPopupFlags flags = OverlayPopupFlags.None) { }

    /// <summary>Begins a non-modal popup window. Always pair with <see cref="EndPopup"/>.</summary>
    void BeginPopup(string id, OverlayWindowFlags flags = OverlayWindowFlags.None) { }

    /// <summary>Begins a context popup triggered by clicking the preceding item. Always pair with <see cref="EndPopup"/>.</summary>
    void BeginPopupContextItem(string? id = null, OverlayPopupFlags flags = OverlayPopupFlags.None) { }

    /// <summary>Begins a context popup triggered by clicking the current window. Always pair with <see cref="EndPopup"/>.</summary>
    void BeginPopupContextWindow(string? id = null, OverlayPopupFlags flags = OverlayPopupFlags.None) { }

    /// <summary>Begins a standalone tooltip window. Always pair with <see cref="EndTooltip"/>.</summary>
    void BeginTooltip() { }

    /// <summary>Begins a drag-and-drop source attached to the preceding item. Always pair with <see cref="EndDragDropSource"/>.</summary>
    void BeginDragDropSource(OverlayDragDropFlags flags = OverlayDragDropFlags.None) { }

    /// <summary>Attaches a typed binary payload (up to 65535 bytes) inside an active drag-and-drop source.</summary>
    void SetDragDropPayload(string type, ReadOnlySpan<byte> payload) { }

    /// <summary>Ends the current drag-and-drop source scope.</summary>
    void EndDragDropSource() { }

    /// <summary>Begins a drag-and-drop target attached to the preceding item. Always pair with <see cref="EndDragDropTarget"/>.</summary>
    void BeginDragDropTarget() { }

    /// <summary>Accepts a delivered drag-and-drop payload matching <paramref name="type"/> inside a drag-and-drop target.</summary>
    bool AcceptDragDropPayload(string type, out byte[]? payload, OverlayDragDropFlags flags = OverlayDragDropFlags.None)
    {
        payload = null;
        return false;
    }

    /// <summary>Ends the current drag-and-drop target scope.</summary>
    void EndDragDropTarget() { }

    /// <summary>
    /// Begins a virtualized list/table clipper returning the visible index range <c>[DisplayStart, DisplayEnd)</c>
    /// so huge lists (100k+ rows) never exceed the 16 MiB frame cap. Always pair with <see cref="EndListClipper"/>.
    /// </summary>
    OverlayListClipperRange BeginListClipper(string id, int itemCount, float itemHeight = 0f) =>
        new(0, Math.Min(Math.Max(0, itemCount), 64), Math.Max(0, itemCount), itemHeight);

    /// <summary>Ends the current virtualized list clipper and emits trailing spacer height.</summary>
    void EndListClipper() { }

    /// <summary>Convenience helper that clips <paramref name="itemCount"/> items and invokes <paramref name="drawItem"/> only for visible indices.</summary>
    void DrawClippedList(string id, int itemCount, Action<int> drawItem, float itemHeight = 0f)
    {
        ArgumentNullException.ThrowIfNull(drawItem);
        OverlayListClipperRange range = BeginListClipper(id, itemCount, itemHeight);
        try
        {
            for (int i = range.DisplayStart; i < range.DisplayEnd; i++)
            {
                drawItem(i);
            }
        }
        finally
        {
            EndListClipper();
        }
    }

    /// <summary>Declares a table column with an explicit <paramref name="userId"/> propagated into <see cref="OverlayTableColumnSortSpec"/>.</summary>
    void TableSetupColumn(string label, OverlayTableColumnFlags flags, float initWidthOrWeight, uint userId) =>
        TableSetupColumn(label, flags, initWidthOrWeight);

    /// <summary>Returns the current table's sorting specification when <see cref="OverlayTableFlags.Sortable"/> is set.</summary>
    OverlayTableSortSpecs TableGetSortSpecs() => OverlayTableSortSpecs.Empty;

    /// <summary>Overrides a table row or cell background color (packed ABGR).</summary>
    void TableSetBgColor(OverlayTableBgTarget target, uint abgr, int columnIndex = -1) { }

    /// <summary>Draws a selectable row/button returning full left-click, right-click, and double-click states.</summary>
    OverlaySelectableResult SelectableEx(
        string label,
        bool selected = false,
        OverlaySelectableFlags flags = OverlaySelectableFlags.None,
        float width = 0f,
        float height = 0f) =>
        new(Selectable(label, selected, flags, width, height), false, false);

    /// <summary>Draws a radio button; returns <c>true</c> when clicked.</summary>
    bool RadioButton(string label, bool active) => false;

    /// <summary>Draws a radio button bound to an integer selection; updates <paramref name="currentValue"/> and returns <c>true</c> when clicked.</summary>
    bool RadioButton(string label, ref int currentValue, int buttonValue)
    {
        if (!RadioButton(label, currentValue == buttonValue))
        {
            return false;
        }

        currentValue = buttonValue;
        return true;
    }

    /// <summary>Draws a floating-point numeric input field.</summary>
    bool InputFloat(
        string label,
        ref float value,
        float step = 0f,
        float stepFast = 0f,
        string format = "%.3f",
        OverlayInputTextFlags flags = OverlayInputTextFlags.None) => false;

    /// <summary>Draws a double-precision numeric input field.</summary>
    bool InputDouble(
        string label,
        ref double value,
        double step = 0.0,
        double stepFast = 0.0,
        string format = "%.6f",
        OverlayInputTextFlags flags = OverlayInputTextFlags.None) => false;

    /// <summary>Draws a multiline editable UTF-8 text box.</summary>
    OverlayInputTextResult InputTextMultiline(
        string label,
        ref string value,
        float width = 0f,
        float height = 0f,
        int maxLength = 4096,
        OverlayInputTextFlags flags = OverlayInputTextFlags.None,
        bool forceSetBuffer = false) => default;

    /// <summary>Draws a horizontal drag-float scalar widget.</summary>
    bool DragFloat(
        string label,
        ref float value,
        float speed = 1f,
        float min = 0f,
        float max = 0f,
        string format = "%.3f",
        OverlaySliderFlags flags = OverlaySliderFlags.None) => false;

    /// <summary>Draws a horizontal drag-int scalar widget.</summary>
    bool DragInt(
        string label,
        ref int value,
        float speed = 1f,
        int min = 0,
        int max = 0,
        string format = "%d",
        OverlaySliderFlags flags = OverlaySliderFlags.None) => false;

    /// <summary>Draws a 2-component drag-float widget.</summary>
    bool DragFloat2(
        string label,
        ref float x,
        ref float y,
        float speed = 1f,
        float min = 0f,
        float max = 0f,
        string format = "%.3f",
        OverlaySliderFlags flags = OverlaySliderFlags.None) => false;

    /// <summary>Draws a 3-component drag-float widget.</summary>
    bool DragFloat3(
        string label,
        ref float x,
        ref float y,
        ref float z,
        float speed = 1f,
        float min = 0f,
        float max = 0f,
        string format = "%.3f",
        OverlaySliderFlags flags = OverlaySliderFlags.None) => false;

    /// <summary>Draws a 2-component float slider.</summary>
    bool SliderFloat2(
        string label,
        ref float x,
        ref float y,
        float min,
        float max,
        string format = "%.2f",
        OverlaySliderFlags flags = OverlaySliderFlags.None) => false;

    /// <summary>Draws a 3-component float slider.</summary>
    bool SliderFloat3(
        string label,
        ref float x,
        ref float y,
        ref float z,
        float min,
        float max,
        string format = "%.2f",
        OverlaySliderFlags flags = OverlaySliderFlags.None) => false;

    /// <summary>Draws an RGB color editor (0..1 float channels).</summary>
    bool ColorEdit3(
        string label,
        ref float r,
        ref float g,
        ref float b,
        OverlayColorEditFlags flags = OverlayColorEditFlags.None) => false;

    /// <summary>Draws an RGBA color editor (0..1 float channels).</summary>
    bool ColorEdit4(
        string label,
        ref float r,
        ref float g,
        ref float b,
        ref float a,
        OverlayColorEditFlags flags = OverlayColorEditFlags.None) => false;

    /// <summary>Draws a full RGBA color picker widget (0..1 float channels).</summary>
    bool ColorPicker4(
        string label,
        ref float r,
        ref float g,
        ref float b,
        ref float a,
        OverlayColorEditFlags flags = OverlayColorEditFlags.None) => false;

    /// <summary>Draws a clickable color swatch button; returns <c>true</c> when clicked.</summary>
    bool ColorButton(
        string id,
        float r,
        float g,
        float b,
        float a = 1f,
        OverlayColorEditFlags flags = OverlayColorEditFlags.None,
        float width = 0f,
        float height = 0f) => false;

    /// <summary>Draws an uploaded dynamic texture with explicit ABGR tint and optional background color.</summary>
    void Image(
        OverlayTextureHandle texture,
        float width,
        float height,
        uint tintAbgr,
        uint bgAbgr = 0u,
        float uv0X = 0f,
        float uv0Y = 0f,
        float uv1X = 1f,
        float uv1Y = 1f) => Image(texture, width, height, uv0X, uv0Y, uv1X, uv1Y);

    /// <summary>Draws a clickable button displaying an uploaded texture; returns <c>true</c> when clicked.</summary>
    bool ImageButton(
        string id,
        OverlayTextureHandle texture,
        float width,
        float height,
        uint bgAbgr = 0u,
        uint tintAbgr = 0xFFFFFFFFu,
        float uv0X = 0f,
        float uv0Y = 0f,
        float uv1X = 1f,
        float uv1Y = 1f) => false;

    /// <summary>Draws a square button displaying a directional arrow; returns <c>true</c> when clicked.</summary>
    bool ArrowButton(string id, OverlayDir direction) => false;

    /// <summary>Returns whether the immediately preceding item was hovered on the prior native frame.</summary>
    bool IsItemHovered(OverlayHoveredFlags flags = OverlayHoveredFlags.None) => false;

    /// <summary>Returns whether the immediately preceding item was active on the prior native frame.</summary>
    bool IsItemActive() => false;

    /// <summary>Returns whether the immediately preceding item was clicked with <paramref name="button"/> on the prior native frame.</summary>
    bool IsItemClicked(OverlayMouseButton button = OverlayMouseButton.Left) => false;

    /// <summary>Returns whether the immediately preceding item's value was edited on the prior native frame.</summary>
    bool IsItemEdited() => false;

    /// <summary>Returns remaining available content region in the current window/child (pixels).</summary>
    OverlayVec2 GetContentRegionAvail() => default;

    /// <summary>Returns pixel size of <paramref name="text"/> in the active font (uses native cached measurement with instant fallback estimate).</summary>
    OverlayVec2 CalcTextSize(string text, float wrapWidth = 0f) => default;

    /// <summary>Returns current window top-left position in swapchain pixels.</summary>
    OverlayVec2 GetWindowPos() => default;

    /// <summary>Returns current window dimensions in swapchain pixels.</summary>
    OverlayVec2 GetWindowSize() => default;

    /// <summary>
    /// Begins a click-through full-viewport screen <c>DrawList</c> (<c>BackgroundDrawList</c> or <c>ForegroundDrawList</c>)
    /// with zero input capture. Pair with <see cref="EndScreenDraw"/> and use <c>Draw*</c> primitives.
    /// </summary>
    void BeginScreenDraw(OverlayDrawLayer layer = OverlayDrawLayer.Background) { }

    /// <summary>Ends the active screen <c>DrawList</c> scope.</summary>
    void EndScreenDraw() { }

    /// <summary>Draws a line segment in the active canvas or screen DrawList.</summary>
    void DrawLine(float x0, float y0, float x1, float y1, uint abgr, float thickness = 1f) =>
        CanvasLine(x0, y0, x1, y1, abgr, thickness);

    /// <summary>Draws a rectangle (outline or filled, with optional corner rounding) in the active canvas or screen DrawList.</summary>
    void DrawRect(float x0, float y0, float x1, float y1, uint abgr, bool filled = false, float thickness = 1f, float rounding = 0f) =>
        CanvasRect(x0, y0, x1, y1, abgr, filled, thickness);

    /// <summary>Draws a circle (outline or filled, with optional segment count) in the active canvas or screen DrawList.</summary>
    void DrawCircle(float cx, float cy, float radius, uint abgr, bool filled = true, float thickness = 1f, int segments = 0) =>
        CanvasCircle(cx, cy, radius, abgr, filled, thickness);

    /// <summary>Draws a triangle (outline or filled, with configurable outline thickness) in the active canvas or screen DrawList.</summary>
    void DrawTriangle(float x0, float y0, float x1, float y1, float x2, float y2, uint abgr, bool filled = true, float thickness = 1.5f) =>
        CanvasTriangle(x0, y0, x1, y1, x2, y2, abgr, filled);

    /// <summary>Draws a multi-segment polyline (optionally closed) in the active canvas or screen DrawList.</summary>
    void DrawPolyline(ReadOnlySpan<float> xs, ReadOnlySpan<float> ys, uint abgr, float thickness = 1f, bool closed = false) { }

    /// <summary>Draws a filled convex polygon (at least 3 vertices) in the active canvas or screen DrawList.</summary>
    void DrawConvexPolyFilled(ReadOnlySpan<float> xs, ReadOnlySpan<float> ys, uint abgr) { }

    /// <summary>Draws a cubic Bezier curve in the active canvas or screen DrawList.</summary>
    void DrawBezierCubic(
        float x0, float y0,
        float x1, float y1,
        float x2, float y2,
        float x3, float y3,
        uint abgr,
        float thickness = 1f,
        int numSegments = 0) { }

    /// <summary>Draws text with optional font scale multiplier in the active canvas or screen DrawList.</summary>
    void DrawText(float x, float y, uint abgr, string text, float fontScale = 1f) =>
        CanvasText(x, y, abgr, text);

    /// <summary>Draws an uploaded texture with optional ABGR tint and UVs in the active canvas or screen DrawList.</summary>
    void DrawImage(
        OverlayTextureHandle texture,
        float x0, float y0,
        float x1, float y1,
        uint tintAbgr = 0xFFFFFFFFu,
        float uv0X = 0f, float uv0Y = 0f,
        float uv1X = 1f, float uv1Y = 1f) =>
        CanvasImage(texture, x0, y0, x1, y1, tintAbgr, uv0X, uv0Y, uv1X, uv1Y);

    /// <summary>Begins an ImPlot chart with typed flags, X/Y limits, Log/Time scales, and optional secondary Y2 axis. Always pair with <see cref="EndPlot"/>.</summary>
    void BeginPlot(
        string title,
        float width,
        float height,
        OverlayPlotFlags flags,
        string? xLabel = null,
        string? yLabel = null,
        bool autoFit = true,
        double xMin = 0.0,
        double xMax = 0.0,
        double yMin = 0.0,
        double yMax = 0.0,
        OverlayPlotAxisScale xScale = OverlayPlotAxisScale.Linear,
        OverlayPlotAxisScale yScale = OverlayPlotAxisScale.Linear,
        string? y2Label = null,
        double y2Min = 0.0,
        double y2Max = 0.0,
        OverlayPlotAxisScale y2Scale = OverlayPlotAxisScale.Linear) =>
        BeginPlot(title, width, height, xLabel, yLabel, autoFit, yMin, yMax, (uint)flags);

    /// <summary>Configures an ImPlot axis label, flags, and scale inside <c>BeginPlot</c> before plotting series.</summary>
    void PlotSetupAxis(
        OverlayPlotAxis axis,
        string? label = null,
        OverlayPlotAxisFlags flags = OverlayPlotAxisFlags.None,
        OverlayPlotAxisScale scale = OverlayPlotAxisScale.Linear) { }

    /// <summary>Configures explicit min/max limits for an ImPlot axis before plotting series.</summary>
    void PlotSetupAxisLimits(OverlayPlotAxis axis, double min, double max, OverlayCond cond = OverlayCond.Once) { }

    /// <summary>Selects the target Y/X axis (e.g. <see cref="OverlayPlotAxis.Y2"/>) for subsequent plot series.</summary>
    void PlotSetAxis(OverlayPlotAxis axis) { }

    /// <summary>Plots an evenly spaced line series with configurable fill alpha, stroke weight, and point markers.</summary>
    void PlotLine(
        string label,
        ReadOnlySpan<float> values,
        uint abgr,
        bool shaded,
        float fillAlpha,
        float xStart = 0f,
        float xStep = 1f,
        float lineWeight = 1f,
        OverlayPlotMarker marker = OverlayPlotMarker.None,
        float markerSize = 4f) =>
        PlotLine(label, values, abgr, shaded, xStart, xStep);

    /// <summary>Plots a vertical or horizontal bar series inside the active ImPlot chart.</summary>
    void PlotBars(
        string label,
        ReadOnlySpan<float> values,
        uint abgr,
        double barSize = 0.67,
        double shift = 0.0,
        bool horizontal = false,
        float fillAlpha = 0.85f) { }

    /// <summary>Plots a paired X/Y bar series inside the active ImPlot chart.</summary>
    void PlotBarsXY(
        string label,
        ReadOnlySpan<float> xs,
        ReadOnlySpan<float> ys,
        uint abgr,
        double barSize = 0.67,
        bool horizontal = false,
        float fillAlpha = 0.85f) { }

    /// <summary>Plots a 2D scatter point series inside the active ImPlot chart.</summary>
    void PlotScatter(
        string label,
        ReadOnlySpan<float> xs,
        ReadOnlySpan<float> ys,
        uint abgr,
        OverlayPlotMarker marker = OverlayPlotMarker.Circle,
        float markerSize = 4f,
        float fillAlpha = 1f) { }

    /// <summary>Plots a binned frequency/density histogram inside the active ImPlot chart.</summary>
    void PlotHistogram(
        string label,
        ReadOnlySpan<float> values,
        uint abgr,
        int bins = -2,
        double barScale = 1.0,
        double rangeMin = 0.0,
        double rangeMax = 0.0,
        OverlayPlotHistogramFlags flags = OverlayPlotHistogramFlags.None,
        float fillAlpha = 0.75f) { }

    /// <summary>Plots a 2D row-major heatmap grid inside the active ImPlot chart.</summary>
    void PlotHeatmap(
        string label,
        ReadOnlySpan<float> values,
        int rows,
        int cols,
        double scaleMin = 0.0,
        double scaleMax = 0.0,
        string? labelFormat = "%.1f",
        double boundsMinX = 0.0,
        double boundsMinY = 0.0,
        double boundsMaxX = 1.0,
        double boundsMaxY = 1.0,
        OverlayPlotColormap colormap = OverlayPlotColormap.Viridis) { }

    /// <summary>Plots a stairstep line series inside the active ImPlot chart.</summary>
    void PlotStairs(
        string label,
        ReadOnlySpan<float> values,
        uint abgr,
        bool shaded = false,
        bool preStep = false,
        float xStart = 0f,
        float xStep = 1f,
        float fillAlpha = 0.25f) { }

    /// <summary>Plots a shaded band filled between two Y curves (<paramref name="ys1"/> and <paramref name="ys2"/>).</summary>
    void PlotShaded(
        string label,
        ReadOnlySpan<float> xs,
        ReadOnlySpan<float> ys1,
        ReadOnlySpan<float> ys2,
        uint abgr,
        float fillAlpha = 0.25f) { }

    /// <summary>Plots a shaded region between an evenly spaced curve and horizontal reference <paramref name="yRef"/>.</summary>
    void PlotShaded(
        string label,
        ReadOnlySpan<float> values,
        double yRef,
        uint abgr,
        float xStart = 0f,
        float xStep = 1f,
        float fillAlpha = 0.25f) { }

    /// <summary>Plots a vertical infinite reference line at <paramref name="xValue"/>.</summary>
    void PlotVerticalLine(string label, double xValue, uint abgr) { }

    /// <summary>Draws an inlay text label at plot coordinates (<paramref name="x"/>, <paramref name="y"/>).</summary>
    void PlotText(
        string text,
        double x,
        double y,
        float pixelOffsetX = 0f,
        float pixelOffsetY = 0f,
        bool vertical = false,
        uint? abgr = null) { }

    /// <summary>Draws a callout annotation anchored at plot coordinates (<paramref name="x"/>, <paramref name="y"/>).</summary>
    void PlotAnnotation(
        double x,
        double y,
        uint abgr,
        string text,
        float pixelOffsetX = 0f,
        float pixelOffsetY = 0f,
        bool clamp = true) { }

    /// <summary>Returns whether the currently open ImPlot plot area was hovered on the prior native frame.</summary>
    bool IsPlotHovered() => false;

    /// <summary>Returns mouse coordinates in plot units for the currently open ImPlot chart.</summary>
    OverlayPlotPoint GetPlotMousePos(
        OverlayPlotAxis xAxis = OverlayPlotAxis.X1,
        OverlayPlotAxis yAxis = OverlayPlotAxis.Y1) => default;
}

/// <summary>
/// Generic, mod-agnostic Dear ImGui + ImPlot in-game overlay host service exposed on <see cref="IGameServices.Overlay"/>.
/// Supports both top-level overlay shells (<see cref="RegisterRenderer"/>) and zero-dependency mod tab contributions
/// (<see cref="RegisterTab"/>) for the shared Mod-Tab Hub.
/// </summary>
public interface IOverlayService
{
    /// <summary>Returns whether a live graphics overlay backend (DX12 or Vulkan) is initialized.</summary>
    bool IsAvailable { get; }

    /// <summary>Gets or sets whether the main overlay shell is currently visible (toggled via <c>Insert</c> by default).</summary>
    bool IsVisible { get; set; }

    /// <summary>Gets the active configuration.</summary>
    OverlayConfig Config { get; }

    /// <summary>All sidebar tabs currently registered by loaded mods, sorted by <c>(Group, Order, Label)</c>.</summary>
    IReadOnlyList<OverlayRegisteredTab> RegisteredTabs { get; }

    /// <summary>Raised on the game thread whenever overlay visibility changes.</summary>
    event Action<bool>? VisibilityChanged;

    /// <summary>Raised on the game thread when the user presses the configured snapshot key (<c>Home</c> by default).</summary>
    event Action? SnapshotRequested;

    /// <summary>Raised on the game thread on built-in overlay shortcuts (<c>Ctrl+P</c>, <c>Ctrl+F</c>, <c>Ctrl+PgUp/PgDn</c>, <c>Escape</c>).</summary>
    event Action<OverlayShortcut>? ShortcutPressed;

    /// <summary>Raised on the game thread when a configured pass-through virtual key is pressed (e.g. checklist navigation).</summary>
    event Action<ushort>? PassthroughHotkeyPressed;

    /// <summary>Raised on the game thread when a physical key is captured during hotkey rebinding.</summary>
    event Action<ushort>? HotkeyCaptured;

    /// <summary>Reads the latest overlay backend snapshot.</summary>
    OverlayState GetState();

    /// <summary>Updates host overlay configuration (toggle/snapshot keys, scale override, opacity, <c>imgui.ini</c> path).</summary>
    void SetConfig(OverlayConfig config);

    /// <summary>Registers a low-level frame renderer callback executed on the game thread.</summary>
    IDisposable RegisterRenderer(string id, Action<IOverlayDraw> onDraw, int priority = 0, bool drawWhenHidden = false);

    /// <summary>Registers a tab in the shared Mod-Tab Hub without referencing any specific overlay mod assembly.</summary>
    IDisposable RegisterTab(OverlayTabDescriptor descriptor, Action<IOverlayDraw> onDraw);

    /// <summary>Uploads or updates a dynamic RGBA32 GPU texture (<c>width * height * 4</c> bytes).</summary>
    OverlayTextureHandle CreateOrUpdateTexture(uint width, uint height, ReadOnlySpan<byte> rgba32, OverlayTextureHandle existing = default);

    /// <summary>Releases a previously uploaded dynamic RGBA32 texture.</summary>
    void DestroyTexture(OverlayTextureHandle handle);

    /// <summary>Requests a backbuffer screenshot and encodes it as PNG bytes asynchronously (or <c>null</c> on timeout/unsupported backend).</summary>
    Task<byte[]?> CaptureScreenshotPngAsync(bool includeOverlay = true, int timeoutMs = 3000, CancellationToken cancellationToken = default);

    /// <summary>Returns up to <paramref name="maxCount"/> recent unified native + managed host log lines.</summary>
    IReadOnlyList<OverlayLogEntry> GetRecentLogs(int maxCount = 500);

    /// <summary>Adjusts the game client window layout safely on the window thread.</summary>
    bool SetWindowMode(OverlayWindowMode mode, int width = 0, int height = 0);

    /// <summary>Posts a synthetic input message onto the game client window.</summary>
    /// <remarks>A <see cref="OverlaySyntheticInputKind.KeyDown"/> of Shift, Ctrl or Alt (generic or left/right virtual key) stays held
    /// for later synthetic input until its <see cref="OverlaySyntheticInputKind.KeyUp"/>: the game thread's <c>GetKeyState</c> reports it
    /// and synthetic mouse messages carry <c>MK_SHIFT</c>/<c>MK_CONTROL</c>, so KeyDown 0x11, MouseClick, KeyUp 0x11 is a Ctrl+click.
    /// Always send the KeyUp: a held modifier only ends with it or when the overlay detaches from or switches to another game window, or the window is destroyed. Alt shows only in
    /// <c>GetKeyState</c>; key messages stay <c>WM_KEYDOWN</c>/<c>WM_KEYUP</c>, not <c>WM_SYSKEYDOWN</c>.</remarks>
    bool SendSyntheticInput(OverlaySyntheticInputKind kind, uint code = 0, int x = 0, int y = 0, int delta = 0);

    /// <summary>
    /// Exposes a named JSON handler to the host's opt-in <c>127.0.0.1</c> loopback playtest control server
    /// (<c>LECE_CTL_PORT</c>), allowing mods to answer diagnostic queries without opening any sockets themselves.
    /// </summary>
    IDisposable RegisterControlAction(string name, Func<string?, string> handler);

    /// <summary>Invokes a previously registered control action, if present.</summary>
    bool TryInvokeControlAction(string name, string? requestJson, out string responseJson);

    /// <summary>Returns metadata summaries of currently loaded client mods (id, version, generation, status).</summary>
    IReadOnlyList<string> GetLoadedModSummaries();

    /// <summary>Gets the active loopback control port, or <c>0</c> if disabled.</summary>
    int ControlPort { get; }

    // ── LECE 1.6.0 Service Extensions (default implementations preserve backward compatibility) ──

    /// <summary>Uploads a custom TTF or OTF font from raw memory into the overlay font atlas.</summary>
    OverlayFontHandle LoadFontFromBytes(
        ReadOnlySpan<byte> fontBytes,
        float sizePixels = 16f,
        OverlayFontGlyphRange glyphRange = OverlayFontGlyphRange.Default,
        bool mergeIntoPrevious = false,
        uint customRangeMin = 0,
        uint customRangeMax = 0) => default;

    /// <summary>Loads a custom TTF or OTF font from a disk path or game virtual path into the overlay font atlas.</summary>
    OverlayFontHandle LoadFontFromFile(
        string path,
        float sizePixels = 16f,
        OverlayFontGlyphRange glyphRange = OverlayFontGlyphRange.Default,
        bool mergeIntoPrevious = false,
        uint customRangeMin = 0,
        uint customRangeMax = 0) => default;

    /// <summary>Removes a previously registered custom font from the overlay font atlas.</summary>
    void DestroyFont(OverlayFontHandle handle) { }

    /// <summary>
    /// Loads and caches a game <c>.dds</c> or <c>.png</c> texture from <c>IFileOverlayService</c> / stock game archives
    /// (supporting RGBA8, BGRA8, BC1, BC2, BC3, BC4, BC5, BC7 DDS and PNG) and uploads it as a GPU overlay texture.
    /// </summary>
    OverlayTextureHandle LoadGameTexture(string virtualPath) => default;

    /// <summary>Decodes raw DDS bytes (RGBA8, BGRA8, BC1, BC2, BC3, BC4, BC5, BC7) in pure C# and uploads them as an overlay GPU texture.</summary>
    OverlayTextureHandle CreateTextureFromDds(ReadOnlySpan<byte> ddsBytes, OverlayTextureHandle existing = default) => default;

    /// <summary>Decodes raw PNG bytes in pure C# and uploads them as an overlay GPU texture.</summary>
    OverlayTextureHandle CreateTextureFromPng(ReadOnlySpan<byte> pngBytes, OverlayTextureHandle existing = default) => default;

    /// <summary>Returns the pixel dimensions of a texture created through this service, if known.</summary>
    bool TryGetTextureSize(OverlayTextureHandle handle, out uint width, out uint height)
    {
        width = 0;
        height = 0;
        return false;
    }

    /// <summary>Invalidates one cached virtual game texture path (or the entire cache when <paramref name="virtualPath"/> is <c>null</c>).</summary>
    void InvalidateGameTextureCache(string? virtualPath = null) { }

    /// <summary>Registers a mod-namespaced control action (<c>{modId}/{name}</c>) so multiple mods never collide on action names.</summary>
    IDisposable RegisterControlAction(string modId, string name, Func<string?, string> handler)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modId);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        string trimmedName = name.Trim();
        string prefix = modId.Trim() + "/";
        string full = trimmedName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? trimmedName
            : prefix + trimmedName;
        return RegisterControlAction(full, handler);
    }

    /// <summary>Returns all currently registered loopback control action names.</summary>
    IReadOnlyList<string> GetRegisteredControlActions() => [];

    /// <summary>
    /// Returns live and queued overlay textures across all mods, this mod's share, and the backend limit.
    /// </summary>
    OverlayTextureBudget GetTextureBudget() => new(0, 0, 2048);

    /// <summary>
    /// Returns registered and queued custom overlay fonts across all mods, this mod's share, and the backend limit.
    /// </summary>
    OverlayFontBudget GetFontBudget() => new(0, 0, 256);

    /// <summary>
    /// Raised on the game thread when GPU device reset or swapchain teardown invalidates all dynamic overlay textures.
    /// </summary>
    event Action? TexturesInvalidated
    {
        add { }
        remove { }
    }
}

/// <summary>No-op default <see cref="IOverlayService"/> used only as an interface fallback for external test stubs.</summary>
public sealed class NullOverlayService : IOverlayService
{
    private sealed class EmptyDisposable : IDisposable
    {
        public static readonly EmptyDisposable Instance = new();
        public void Dispose() { }
    }

    /// <summary>Shared singleton instance.</summary>
    public static NullOverlayService Instance { get; } = new();

    /// <inheritdoc/>
    public bool IsAvailable => false;

    /// <inheritdoc/>
    public bool IsVisible { get; set; }

    /// <inheritdoc/>
    public OverlayConfig Config { get; private set; } = new();

    /// <inheritdoc/>
    public IReadOnlyList<OverlayRegisteredTab> RegisteredTabs => [];

    /// <inheritdoc/>
    public int ControlPort => 0;

    /// <inheritdoc/>
    public event Action<bool>? VisibilityChanged { add { } remove { } }

    /// <inheritdoc/>
    public event Action? SnapshotRequested { add { } remove { } }

    /// <inheritdoc/>
    public event Action<OverlayShortcut>? ShortcutPressed { add { } remove { } }

    /// <inheritdoc/>
    public event Action<ushort>? PassthroughHotkeyPressed { add { } remove { } }

    /// <inheritdoc/>
    public event Action<ushort>? HotkeyCaptured { add { } remove { } }

    /// <inheritdoc/>
    public OverlayState GetState() => OverlayState.Empty;

    /// <inheritdoc/>
    public void SetConfig(OverlayConfig config) => Config = config ?? new();

    /// <inheritdoc/>
    public IDisposable RegisterRenderer(string id, Action<IOverlayDraw> onDraw, int priority = 0, bool drawWhenHidden = false) => EmptyDisposable.Instance;

    /// <inheritdoc/>
    public IDisposable RegisterTab(OverlayTabDescriptor descriptor, Action<IOverlayDraw> onDraw) => EmptyDisposable.Instance;

    /// <inheritdoc/>
    public OverlayTextureHandle CreateOrUpdateTexture(uint width, uint height, ReadOnlySpan<byte> rgba32, OverlayTextureHandle existing = default) => default;

    /// <inheritdoc/>
    public void DestroyTexture(OverlayTextureHandle handle) { }

    /// <inheritdoc/>
    public Task<byte[]?> CaptureScreenshotPngAsync(bool includeOverlay = true, int timeoutMs = 3000, CancellationToken cancellationToken = default) => Task.FromResult<byte[]?>(null);

    /// <inheritdoc/>
    public IReadOnlyList<OverlayLogEntry> GetRecentLogs(int maxCount = 500) => [];

    /// <inheritdoc/>
    public bool SetWindowMode(OverlayWindowMode mode, int width = 0, int height = 0) => false;

    /// <inheritdoc/>
    public bool SendSyntheticInput(OverlaySyntheticInputKind kind, uint code = 0, int x = 0, int y = 0, int delta = 0) => false;

    /// <inheritdoc/>
    public IDisposable RegisterControlAction(string name, Func<string?, string> handler) => EmptyDisposable.Instance;

    /// <inheritdoc/>
    public bool TryInvokeControlAction(string name, string? requestJson, out string responseJson)
    {
        responseJson = string.Empty;
        return false;
    }

    /// <inheritdoc/>
    public IReadOnlyList<string> GetLoadedModSummaries() => [];

    /// <inheritdoc/>
    public OverlayFontHandle LoadFontFromBytes(
        ReadOnlySpan<byte> fontBytes,
        float sizePixels = 16f,
        OverlayFontGlyphRange glyphRange = OverlayFontGlyphRange.Default,
        bool mergeIntoPrevious = false,
        uint customRangeMin = 0,
        uint customRangeMax = 0) => default;

    /// <inheritdoc/>
    public OverlayFontHandle LoadFontFromFile(
        string path,
        float sizePixels = 16f,
        OverlayFontGlyphRange glyphRange = OverlayFontGlyphRange.Default,
        bool mergeIntoPrevious = false,
        uint customRangeMin = 0,
        uint customRangeMax = 0) => default;

    /// <inheritdoc/>
    public void DestroyFont(OverlayFontHandle handle) { }

    /// <inheritdoc/>
    public OverlayTextureHandle LoadGameTexture(string virtualPath) => default;

    /// <inheritdoc/>
    public OverlayTextureHandle CreateTextureFromDds(ReadOnlySpan<byte> ddsBytes, OverlayTextureHandle existing = default) => default;

    /// <inheritdoc/>
    public OverlayTextureHandle CreateTextureFromPng(ReadOnlySpan<byte> pngBytes, OverlayTextureHandle existing = default) => default;

    /// <inheritdoc/>
    public bool TryGetTextureSize(OverlayTextureHandle handle, out uint width, out uint height)
    {
        width = 0;
        height = 0;
        return false;
    }

    /// <inheritdoc/>
    public void InvalidateGameTextureCache(string? virtualPath = null) { }

    /// <inheritdoc/>
    public IDisposable RegisterControlAction(string modId, string name, Func<string?, string> handler) => EmptyDisposable.Instance;

    /// <inheritdoc/>
    public IReadOnlyList<string> GetRegisteredControlActions() => [];

    /// <inheritdoc/>
    public OverlayTextureBudget GetTextureBudget() => new(0, 0, 2048);

    /// <inheritdoc/>
    public OverlayFontBudget GetFontBudget() => new(0, 0, 256);

    /// <inheritdoc/>
    public event Action? TexturesInvalidated { add { } remove { } }
}
