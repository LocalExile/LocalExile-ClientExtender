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

    /// <summary>Restores from minimized state and brings the client window to the foreground.</summary>
    Focus = 3,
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

    /// <summary>Disallow whitespace.</summary>
    CharsNoBlank = 1u << 4,

    /// <summary>Return submitted on Enter key.</summary>
    EnterReturnsTrue = 1u << 6,

    /// <summary>Clear text on Escape key.</summary>
    EscapeClearsAll = 1u << 7,

    /// <summary>Prevent editing (allow selection/copy).</summary>
    ReadOnly = 1u << 9,

    /// <summary>Select all text when focused.</summary>
    AutoSelectAll = 1u << 12,

    /// <summary>Emit Tab completion event instead of cycling focus.</summary>
    CallbackCompletion = 1u << 18,

    /// <summary>Emit Up/Down arrow history events.</summary>
    CallbackHistory = 1u << 19,
}

/// <summary>Collapsing-header flags matching Dear ImGui <c>ImGuiTreeNodeFlags_</c> (1.92.9b).</summary>
[Flags]
public enum OverlayTreeNodeFlags : uint
{
    /// <summary>Default collapsed header.</summary>
    None = 0,

    /// <summary>Draw selected highlight.</summary>
    Selected = 1u << 0,

    /// <summary>Draw full frame box.</summary>
    Framed = 1u << 1,

    /// <summary>Start expanded by default.</summary>
    DefaultOpen = 1u << 5,

    /// <summary>Span available width.</summary>
    SpanAvailWidth = 1u << 11,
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

    /// <summary>Proportional stretch columns.</summary>
    SizingStretchProp = 3u << 13,

    /// <summary>Equal stretch columns.</summary>
    SizingStretchSame = 4u << 13,

    /// <summary>Enable horizontal scroll inside table.</summary>
    ScrollX = 1u << 24,

    /// <summary>Enable vertical scroll inside table.</summary>
    ScrollY = 1u << 25,

    /// <summary>Standard dense scrollable data table styling.</summary>
    DataTable = Resizable | RowBg | BordersInnerH | BordersOuterH | BordersInnerV | BordersOuterV | ScrollY | SizingStretchProp,
}

/// <summary>Table column flags matching Dear ImGui <c>ImGuiTableColumnFlags_</c> (1.92.9b).</summary>
[Flags]
public enum OverlayTableColumnFlags : uint
{
    /// <summary>Default column behavior.</summary>
    None = 0,

    /// <summary>Stretch column proportionally using weight.</summary>
    WidthStretch = 1u << 3,

    /// <summary>Fixed pixel width column.</summary>
    WidthFixed = 1u << 4,

    /// <summary>Disable dragging column width.</summary>
    NoResize = 1u << 5,

    /// <summary>Hide column header label text.</summary>
    NoHeaderLabel = 1u << 12,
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

/// <summary>Mouse interaction report for an interactive clipped DrawList canvas.</summary>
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
    bool IsDragging);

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
}
