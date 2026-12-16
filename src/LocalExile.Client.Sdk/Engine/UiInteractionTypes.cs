namespace LocalExile.Client.Sdk.Engine;

/// <summary>
/// Pointer event payload raised by an <see cref="IUiControlInteractions"/> handle. Coordinates are in the game's
/// 1600-high virtual UI units.
/// </summary>
public sealed class UiPointerEventArgs : EventArgs
{
    /// <summary>Creates a pointer event payload.</summary>
    /// <param name="control">Owning control.</param>
    /// <param name="x">Pointer X in virtual UI units.</param>
    /// <param name="y">Pointer Y in virtual UI units.</param>
    /// <param name="button">Mouse button, or <see cref="MouseButton.None"/>.</param>
    /// <param name="modifiers">Active keyboard modifiers.</param>
    /// <param name="wheelDelta">Wheel delta, or <c>0</c>.</param>
    public UiPointerEventArgs(
        IUiControl control,
        float x,
        float y,
        MouseButton button,
        KeyModifiers modifiers,
        int wheelDelta = 0)
    {
        Control = control;
        X = x;
        Y = y;
        Button = button;
        Modifiers = modifiers;
        WheelDelta = wheelDelta;
    }

    /// <summary>Control that owns the interaction target.</summary>
    public IUiControl Control { get; }

    /// <summary>Pointer X in virtual UI units.</summary>
    public float X { get; }

    /// <summary>Pointer Y in virtual UI units.</summary>
    public float Y { get; }

    /// <summary>Pointer X relative to <see cref="Control"/>'s top-left corner.</summary>
    public float LocalX => X - Control.Rect.X;

    /// <summary>Pointer Y relative to <see cref="Control"/>'s top-left corner.</summary>
    public float LocalY => Y - Control.Rect.Y;

    /// <summary>Mouse button involved, or <see cref="MouseButton.None"/> for hover and move events.</summary>
    public MouseButton Button { get; }

    /// <summary>Active keyboard modifiers.</summary>
    public KeyModifiers Modifiers { get; }

    /// <summary>Wheel delta for wheel events, or <c>0</c>.</summary>
    public int WheelDelta { get; }

    /// <summary>Set to <c>true</c> from a handler to suppress the event from reaching lower targets or the game.</summary>
    public bool Handled { get; set; }
}

/// <summary>
/// Disposable pointer interaction handle for any <see cref="IUiControl"/> (including plain <c>Frame</c> rows). It
/// hit-tests the control's <see cref="IUiControl.Rect"/> on the game thread through the low-level input service and
/// raises enter/leave, button, click, right-click, double-click, and drag events without requiring a native Button.
/// </summary>
public interface IUiControlInteractions : IDisposable
{
    /// <summary>Observed control.</summary>
    IUiControl Control { get; }

    /// <summary>Whether the pointer is currently over the control.</summary>
    bool IsHovered { get; }

    /// <summary>Whether a pointer button is currently held down on the control.</summary>
    bool IsPressed { get; }

    /// <summary>Whether a left-button drag gesture may start from the control.</summary>
    bool DragEnabled { get; set; }

    /// <summary>Whether pointer down/up events over the control are consumed instead of reaching the game.</summary>
    bool ConsumePointerEvents { get; set; }

    /// <summary>Distance in virtual UI units the pointer must move before <see cref="DragStarted"/> fires.</summary>
    float DragThreshold { get; set; }

    /// <summary>Raised once when the pointer enters the control.</summary>
    event Action<UiPointerEventArgs>? MouseEnter;

    /// <summary>Raised once when the pointer leaves the control.</summary>
    event Action<UiPointerEventArgs>? MouseLeave;

    /// <summary>Raised when a pointer button is pressed over the control.</summary>
    event Action<UiPointerEventArgs>? PointerDown;

    /// <summary>Raised when a pointer button is released after being pressed on the control.</summary>
    event Action<UiPointerEventArgs>? PointerUp;

    /// <summary>Raised when the left button is clicked (pressed and released) on the control.</summary>
    event Action<UiPointerEventArgs>? Clicked;

    /// <summary>Raised when the right button is clicked (pressed and released) on the control.</summary>
    event Action<UiPointerEventArgs>? RightClicked;

    /// <summary>Raised when the left button is double-clicked on the control.</summary>
    event Action<UiPointerEventArgs>? DoubleClicked;

    /// <summary>Raised when a left-button drag gesture starts (<see cref="DragEnabled"/> must be <c>true</c>).</summary>
    event Action<UiPointerEventArgs>? DragStarted;

    /// <summary>Raised repeatedly while dragging; coordinates are the current pointer position in virtual UI units.</summary>
    event Action<UiPointerEventArgs>? DragMoved;

    /// <summary>Raised when a drag gesture ends or is cancelled.</summary>
    event Action<UiPointerEventArgs>? DragEnded;

    /// <summary>Raised on wheel events over the control; set <see cref="UiPointerEventArgs.Handled"/> to consume the wheel.</summary>
    event Action<UiPointerEventArgs>? Wheel;
}

/// <summary>Options for dragging a control around with <see cref="IUiService.EnableWindowDrag"/>.</summary>
public sealed record UiDragMoveOptions
{
    /// <summary>Whether pointer down/up events on the drag handle are consumed instead of reaching the game.</summary>
    public bool ConsumePointerEvents { get; init; } = true;

    /// <summary>Distance in virtual UI units before dragging starts.</summary>
    public float DragThreshold { get; init; } = 2f;

    /// <summary>Whether the moved target should be clamped so its top-left stays inside the visible game UI area.</summary>
    public bool ClampToViewport { get; init; } = true;

    /// <summary>Optional minimum X position in virtual UI units; used when <see cref="ClampToViewport"/> is <c>false</c>.</summary>
    public float? MinX { get; init; }

    /// <summary>Optional minimum Y position in virtual UI units; used when <see cref="ClampToViewport"/> is <c>false</c>.</summary>
    public float? MinY { get; init; }

    /// <summary>Optional maximum X position in virtual UI units; used when <see cref="ClampToViewport"/> is <c>false</c>.</summary>
    public float? MaxX { get; init; }

    /// <summary>Optional maximum Y position in virtual UI units; used when <see cref="ClampToViewport"/> is <c>false</c>.</summary>
    public float? MaxY { get; init; }
}

/// <summary>Disposable handle returned by <see cref="IUiService.EnableWindowDrag"/>.</summary>
public interface IUiWindowDragHandle : IDisposable
{
    /// <summary>Control being moved.</summary>
    IUiControl Target { get; }

    /// <summary>Control receiving the drag gesture.</summary>
    IUiControl Handle { get; }

    /// <summary>Whether dragging is currently active.</summary>
    bool IsDragging { get; }

    /// <summary>Whether drag gestures are enabled.</summary>
    bool Enabled { get; set; }

    /// <summary>Raised on the game thread after the target has been moved; carries the new absolute rectangle.</summary>
    event Action<UiRect>? Moved;
}

/// <summary>Visual and behaviour options for <see cref="IUiService.CreateWindowChrome"/>.</summary>
public sealed record UiWindowChromeOptions
{
    /// <summary>Title-bar height in virtual UI units.</summary>
    public float Height { get; init; } = 32f;

    /// <summary>Window title text.</summary>
    public string Title { get; init; } = string.Empty;

    /// <summary>Title-bar background colour in <c>0xRRGGBBAA</c>.</summary>
    public uint BackgroundRgba { get; init; } = 0x141A24F2u;

    /// <summary>Title-bar border colour in <c>0xRRGGBBAA</c>.</summary>
    public uint BorderRgba { get; init; } = 0x8A7A5AFFu;

    /// <summary>Title text colour in <c>0xRRGGBBAA</c>.</summary>
    public uint TextRgba { get; init; } = 0xE8D9B0FFu;

    /// <summary>Close-button background colour in <c>0xRRGGBBAA</c>.</summary>
    public uint ButtonBackgroundRgba { get; init; } = 0x2A1D1DFF;

    /// <summary>Close-button hover background colour in <c>0xRRGGBBAA</c>.</summary>
    public uint ButtonHoverBackgroundRgba { get; init; } = 0x6E2B2BFFu;

    /// <summary>Close-button pressed background colour in <c>0xRRGGBBAA</c>.</summary>
    public uint ButtonPressedBackgroundRgba { get; init; } = 0x451818FFu;

    /// <summary>Close-button caption color in <c>0xRRGGBBAA</c>.</summary>
    public uint ButtonTextRgba { get; init; } = 0xF0D8D8FFu;

    /// <summary>Title font identifier accepted by <see cref="IUiControl.SetFont"/>.</summary>
    public string FontId { get; init; } = "Fonts.Normal";

    /// <summary>Title font point size in virtual units (0 keeps the face default).</summary>
    public float FontSize { get; init; } = 18f;

    /// <summary>Horizontal padding from title-bar edges in virtual UI units.</summary>
    public float PaddingX { get; init; } = 10f;

    /// <summary>Close button width in virtual UI units.</summary>
    public float CloseButtonWidth { get; init; } = 26f;

    /// <summary>Close button caption; an empty string uses a simple <c>X</c>.</summary>
    public string CloseGlyph { get; init; } = "X";

    /// <summary>Whether to create a close button.</summary>
    public bool ShowCloseButton { get; init; } = true;

    /// <summary>Whether dragging the title bar moves <see cref="IUiService.CreateWindowChrome"/>'s window.</summary>
    public bool Draggable { get; init; } = true;

    /// <summary>When <c>true</c>, clicking the close button closes an <see cref="IUiWindow"/> target (or hides a non-window frame).</summary>
    public bool CloseWindowOnClick { get; init; } = true;

    /// <summary>Optional runtime background sprite path for the title bar (the same path rules as <c>.ui</c> <c>background</c>).</summary>
    public string? BackgroundTexture { get; init; }

    /// <summary>Optional runtime border sprite path repeated across all eight border slots.</summary>
    public string? BorderTexture { get; init; }

    /// <summary>Optional normal-state image for the close button.</summary>
    public string? CloseButtonNormalImage { get; init; }

    /// <summary>Optional hover-state image for the close button.</summary>
    public string? CloseButtonHoverImage { get; init; }

    /// <summary>Optional pressed-state image for the close button.</summary>
    public string? CloseButtonPressedImage { get; init; }
}

/// <summary>Handle for a custom draggable window title bar created by <see cref="IUiService.CreateWindowChrome"/>.</summary>
public interface IUiWindowChrome : IDisposable
{
    /// <summary>Title-bar root control attached to the window.</summary>
    IUiControl Root { get; }

    /// <summary>Control used as the drag handle (the title-bar root).</summary>
    IUiControl TitleBar { get; }

    /// <summary>Title text label.</summary>
    ILabel TitleLabel { get; }

    /// <summary>Close button control, or <c>null</c> when <see cref="UiWindowChromeOptions.ShowCloseButton"/> is <c>false</c>.</summary>
    IUiControl? CloseButton { get; }

    /// <summary>Gets or sets the title text.</summary>
    string Title { get; set; }

    /// <summary>Gets or sets whether the chrome controls are visible.</summary>
    bool Visible { get; set; }

    /// <summary>Gets or sets whether dragging the title bar moves the window.</summary>
    bool Draggable { get; set; }

    /// <summary>Raised on the game thread when the close button is clicked.</summary>
    event Action? CloseRequested;

    /// <summary>Re-reads the window width and repositions the title bar, label, and close button.</summary>
    void SyncLayout();

    /// <summary>Updates the title-bar width explicitly (for example from a resize handler).</summary>
    /// <param name="width">Window width in virtual UI units.</param>
    void SetSize(float width);
}

/// <summary>Options for <see cref="IUiService.CreateRichText"/>.</summary>
public sealed record UiRichTextOptions
{
    /// <summary>Font identifier accepted by <see cref="IUiControl.SetFont"/>; defaults to <c>Fonts.Normal</c>.</summary>
    public string FontId { get; init; } = "Fonts.Normal";

    /// <summary>Font point size in virtual units, or <c>0</c> to keep the face default.</summary>
    public float FontSize { get; init; }

    /// <summary>Available line width in virtual UI units; <c>0</c> auto-sizes to the longest unwrapped line.</summary>
    public float Width { get; init; }

    /// <summary>Whether text wraps to <see cref="Width"/>; ignored when <see cref="Width"/> is <c>0</c>.</summary>
    public bool Wrap { get; init; }

    /// <summary>Extra vertical spacing in virtual UI units added between wrapped/explicit lines.</summary>
    public float LineSpacing { get; init; }

    /// <summary>Extra horizontal spacing in virtual UI units inserted between runs.</summary>
    public float RunGap { get; init; }

    /// <summary>Alignment applied to every run label (for example <see cref="UiTextAlign.MiddleLeft"/> or <see cref="UiTextAlign.TopLeft"/>).</summary>
    public UiTextAlign Align { get; init; } = UiTextAlign.MiddleLeft;

    /// <summary>Optional hover background colour in <c>0xRRGGBBAA</c> used for interactive runs that do not set their own.</summary>
    public uint? HoverBackgroundRgba { get; init; } = 0xFFFFFF22u;
}

/// <summary>Event data for an interactive run in an <see cref="IUiRichTextWidget"/>.</summary>
/// <param name="RunIndex">Zero-based index into <see cref="IUiRichTextWidget.Runs"/>.</param>
/// <param name="Run">Run descriptor.</param>
/// <param name="Button">Mouse button involved.</param>
/// <param name="Modifiers">Active keyboard modifiers.</param>
public sealed record UiRichTextPointerEventArgs(
    int RunIndex,
    UiTextRun Run,
    MouseButton Button,
    KeyModifiers Modifiers);

/// <summary>
/// Multi-run rich-text widget composed of separate native <c>Label</c> controls laid out with native text
/// measurement. Supports per-run hover/click/right-click callbacks, wrapping, custom line spacing, and auto-size.
/// </summary>
public interface IUiRichTextWidget : IDisposable
{
    /// <summary>Root <c>Frame</c> control representing the text block.</summary>
    IUiControl Root { get; }

    /// <summary>Current styled runs in display order.</summary>
    IReadOnlyList<UiTextRun> Runs { get; }

    /// <summary>Available width in virtual UI units; <c>0</c> auto-sizes the widget width.</summary>
    float Width { get; set; }

    /// <summary>Measured height of the laid-out runs in virtual UI units.</summary>
    float Height { get; }

    /// <summary>Extra vertical spacing between lines in virtual UI units.</summary>
    float LineSpacing { get; set; }

    /// <summary>Whether long runs wrap at <see cref="Width"/>.</summary>
    bool Wrap { get; set; }

    /// <summary>Gets or sets whether the widget root is visible.</summary>
    bool Visible { get; set; }

    /// <summary>Replaces all runs and rebuilds the layout.</summary>
    /// <param name="runs">Runs in display order.</param>
    void SetRuns(params UiTextRun[] runs);

    /// <summary>Replaces all runs and rebuilds the layout.</summary>
    /// <param name="runs">Runs in display order.</param>
    void SetRuns(IEnumerable<UiTextRun> runs);

    /// <summary>Removes all runs.</summary>
    void Clear();

    /// <summary>Moves the widget root so its top-left rect corner is at <c>(x, y)</c>.</summary>
    /// <param name="x">Absolute virtual UI X.</param>
    /// <param name="y">Absolute virtual UI Y.</param>
    void SetPosition(float x, float y);

    /// <summary>Changes the default font used for run labels and re-measures the layout.</summary>
    /// <param name="fontId">Font identifier accepted by <see cref="IUiControl.SetFont"/>.</param>
    /// <param name="fontSize">Point size or <c>0</c> for the face default.</param>
    void SetFont(string fontId, float fontSize = 0f);

    /// <summary>Raised when an interactive run is left-clicked (after its <see cref="UiTextRun.OnClick"/> callback).</summary>
    event Action<UiRichTextPointerEventArgs>? RunClicked;

    /// <summary>Raised when an interactive run is right-clicked (after its <see cref="UiTextRun.OnRightClick"/> callback).</summary>
    event Action<UiRichTextPointerEventArgs>? RunRightClicked;

    /// <summary>Raised when the pointer enters an interactive run.</summary>
    event Action<UiRichTextPointerEventArgs>? RunHovered;

    /// <summary>Raised when the pointer leaves an interactive run.</summary>
    event Action<UiRichTextPointerEventArgs>? RunHoverLeft;
}
