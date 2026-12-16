namespace LocalExile.Client.Sdk.Engine;

/// <summary>
/// Visual style for a composite <see cref="IUiPanelWidget"/> background.
/// </summary>
/// <remarks>
/// Colors use the SDK's packed <c>0xRRGGBBAA</c> convention. Keep <see cref="ShadowBlur"/> and
/// <see cref="ShadowOffsetX"/>/<see cref="ShadowOffsetY"/> within reasonable bounds relative to the panel size;
/// the shadow is rendered by a native <c>Picture</c> extending beyond the panel frame.
/// </remarks>
public sealed record UiPanelStyle
{
    /// <summary>Panel background fill color packed as <c>0xRRGGBBAA</c>.</summary>
    public uint FillRgba { get; init; } = 0x141A24F2u;

    /// <summary>Panel border color packed as <c>0xRRGGBBAA</c>; zero alpha disables the border.</summary>
    public uint BorderRgba { get; init; } = 0x8A7A5AFFu;

    /// <summary>Border thickness in pixels.</summary>
    public float BorderWidth { get; init; } = 1f;

    /// <summary>Corner radius in pixels.</summary>
    public float CornerRadius { get; init; } = 6f;

    /// <summary>Whether to render a soft drop shadow behind the panel.</summary>
    public bool Shadow { get; init; } = true;

    /// <summary>Shadow feather width in pixels.</summary>
    public float ShadowBlur { get; init; } = 10f;

    /// <summary>Horizontal shadow offset in pixels; <c>0</c> by default.</summary>
    public float ShadowOffsetX { get; init; }

    /// <summary>Vertical shadow offset in pixels.</summary>
    public float ShadowOffsetY { get; init; } = 4f;

    /// <summary>Shadow color packed as <c>0xRRGGBBAA</c>.</summary>
    public uint ShadowRgba { get; init; } = 0x000000A0u;
}

/// <summary>
/// Options for creating a composite <see cref="IUiPanelWidget"/>.
/// </summary>
public sealed record UiPanelOptions
{
    /// <summary>Panel width in virtual UI units / pixels (must be positive).</summary>
    public float Width { get; init; } = 320f;

    /// <summary>Panel height in virtual UI units / pixels (must be positive).</summary>
    public float Height { get; init; } = 200f;

    /// <summary>Inner padding in pixels between the panel edge and <see cref="IUiPanelWidget.Content"/>.</summary>
    public float Padding { get; init; } = 8f;

    /// <summary>Background, border, corner, and shadow styling.</summary>
    public UiPanelStyle Style { get; init; } = new();
}

/// <summary>
/// Composite native panel widget built from a <c>Frame</c> root, generated shadow/background <c>Picture</c> controls,
/// and a child <see cref="Content"/> <c>Frame</c> for arbitrary child controls. Disposing or destroying the root
/// cleans up the widget.
/// </summary>
public interface IUiPanelWidget : IDisposable
{
    /// <summary>Root <c>Frame</c> control representing the panel.</summary>
    IUiControl Root { get; }

    /// <summary>Inner <c>Frame</c> positioned inside the panel padding where content controls are attached.</summary>
    IUiControl Content { get; }

    /// <summary>Gets or sets whether the whole panel is visible.</summary>
    bool Visible { get; set; }

    /// <summary>Current screen-space rectangle of <see cref="Root"/>.</summary>
    UiRect Rect { get; }

    /// <summary>Current visual style.</summary>
    UiPanelStyle Style { get; }

    /// <summary>Updates the panel style, regenerating and resizing the background and shadow pictures in place.</summary>
    /// <param name="style">New visual style.</param>
    void SetStyle(UiPanelStyle style);

    /// <summary>Resizes the panel root, regenerating background/shadow pictures and resizing <see cref="Content"/>.</summary>
    /// <param name="width">New panel width (positive).</param>
    /// <param name="height">New panel height (positive).</param>
    void SetSize(float width, float height);
}

/// <summary>
/// Options for creating a composite <see cref="IUiProgressBarWidget"/>.
/// </summary>
public sealed record UiProgressBarOptions
{
    /// <summary>Bar width in virtual UI units / pixels (must be positive).</summary>
    public float Width { get; init; } = 200f;

    /// <summary>Bar height in virtual UI units / pixels (must be positive).</summary>
    public float Height { get; init; } = 16f;

    /// <summary>Initial normalized progress value in <c>[0, 1]</c> (default <c>0</c>).</summary>
    public double Value { get; init; }

    /// <summary>Track fill color packed as <c>0xRRGGBBAA</c>.</summary>
    public uint TrackRgba { get; init; } = 0x0B0E14E6u;

    /// <summary>Track border color packed as <c>0xRRGGBBAA</c>; zero alpha disables the border.</summary>
    public uint TrackBorderRgba { get; init; } = 0x6E6248FFu;

    /// <summary>Track border thickness in pixels.</summary>
    public float TrackBorderWidth { get; init; } = 1f;

    /// <summary>Fill gradient start color (left) packed as <c>0xRRGGBBAA</c>.</summary>
    public uint FillStartRgba { get; init; } = 0xB8862EFFu;

    /// <summary>Fill gradient end color (right) packed as <c>0xRRGGBBAA</c>.</summary>
    public uint FillEndRgba { get; init; } = 0xF0D27AFFu;

    /// <summary>Corner radius in pixels.</summary>
    public float CornerRadius { get; init; } = 4f;

    /// <summary>Inset in pixels between the track and the fill.</summary>
    public float Padding { get; init; } = 1f;
}

/// <summary>
/// Composite native progress bar built from a <c>Frame</c> root, a rounded track <c>Picture</c>, and a gradient fill
/// <c>Picture</c> whose generated texture width tracks <see cref="Value"/>.
/// </summary>
public interface IUiProgressBarWidget : IDisposable
{
    /// <summary>Root <c>Frame</c> control representing the progress bar.</summary>
    IUiControl Root { get; }

    /// <summary>Normalized progress value in <c>[0, 1]</c>; setting updates the fill picture size and texture.</summary>
    double Value { get; set; }

    /// <summary>Gets or sets whether the progress bar is visible.</summary>
    bool Visible { get; set; }

    /// <summary>Current screen-space rectangle of <see cref="Root"/>.</summary>
    UiRect Rect { get; }

    /// <summary>Raised when <see cref="Value"/> changes (after clamping to <c>[0, 1]</c>).</summary>
    event Action<double>? ValueChanged;

    /// <summary>Sets the normalized progress value (clamped to <c>[0, 1]</c>).</summary>
    /// <param name="value">New normalized progress value.</param>
    void SetValue(double value);

    /// <summary>Resizes the progress bar and regenerates its track/fill pictures.</summary>
    /// <param name="width">New width (positive).</param>
    /// <param name="height">New height (positive).</param>
    void SetSize(float width, float height);
}

/// <summary>
/// Options for creating a composite interactive <see cref="IUiSliderWidget"/>.
/// </summary>
public sealed record UiSliderOptions
{
    /// <summary>Slider width in virtual UI units / pixels (must be positive).</summary>
    public float Width { get; init; } = 220f;

    /// <summary>Slider height in virtual UI units / pixels (must be positive).</summary>
    public float Height { get; init; } = 24f;

    /// <summary>Minimum value (inclusive); <c>0</c> by default.</summary>
    public double Minimum { get; init; }

    /// <summary>Maximum value (inclusive); must be greater than <see cref="Minimum"/>.</summary>
    public double Maximum { get; init; } = 100.0;

    /// <summary>Initial value, clamped to <c>[Minimum, Maximum]</c> and snapped to <see cref="Step"/> (default <c>0</c>).</summary>
    public double Value { get; init; }

    /// <summary>Snap increment relative to <see cref="Minimum"/>; <c>0</c> (or negative) disables snapping.</summary>
    public double Step { get; init; } = 1.0;

    /// <summary>Track line thickness in pixels.</summary>
    public float TrackThickness { get; init; } = 6f;

    /// <summary>Square knob size in pixels.</summary>
    public float KnobSize { get; init; } = 18f;

    /// <summary>Track fill color packed as <c>0xRRGGBBAA</c>.</summary>
    public uint TrackRgba { get; init; } = 0x0B0E14E6u;

    /// <summary>Track border color packed as <c>0xRRGGBBAA</c>; zero alpha disables the border.</summary>
    public uint TrackBorderRgba { get; init; } = 0x6E6248FFu;

    /// <summary>Track border thickness in pixels.</summary>
    public float TrackBorderWidth { get; init; } = 1f;

    /// <summary>Fill gradient start color (left) packed as <c>0xRRGGBBAA</c>.</summary>
    public uint FillStartRgba { get; init; } = 0xB8862EFFu;

    /// <summary>Fill gradient end color (right) packed as <c>0xRRGGBBAA</c>.</summary>
    public uint FillEndRgba { get; init; } = 0xF0D27AFFu;

    /// <summary>Knob fill color packed as <c>0xRRGGBBAA</c>.</summary>
    public uint KnobRgba { get; init; } = 0xE8D9B0FFu;

    /// <summary>Knob border color packed as <c>0xRRGGBBAA</c>.</summary>
    public uint KnobBorderRgba { get; init; } = 0x4A3F2AFFu;

    /// <summary>Knob border thickness in pixels.</summary>
    public float KnobBorderWidth { get; init; } = 2f;
}

/// <summary>
/// Composite native horizontal slider built from a <c>Frame</c> root, generated track/fill/knob <c>Picture</c>
/// controls, and a low-level mouse handler that maps client pixel coordinates through the camera's virtual UI
/// transform while dragging.
/// </summary>
public interface IUiSliderWidget : IDisposable
{
    /// <summary>Root <c>Frame</c> control representing the slider interaction rectangle.</summary>
    IUiControl Root { get; }

    /// <summary>Minimum slider value.</summary>
    double Minimum { get; }

    /// <summary>Maximum slider value.</summary>
    double Maximum { get; }

    /// <summary>Snap increment; <c>0</c> means continuous movement.</summary>
    double Step { get; }

    /// <summary>Current value, clamped to <c>[Minimum, Maximum]</c> and snapped to <see cref="Step"/> when set.</summary>
    double Value { get; set; }

    /// <summary>Gets or sets whether the slider is visible and interactive.</summary>
    bool Visible { get; set; }

    /// <summary>Current screen-space rectangle of <see cref="Root"/> used for mouse hit testing.</summary>
    UiRect Rect { get; }

    /// <summary>Raised when <see cref="Value"/> changes from user dragging or programmatic updates.</summary>
    event Action<double>? ValueChanged;

    /// <summary>Sets the current value, clamping to <c>[Minimum, Maximum]</c> and snapping to <see cref="Step"/>.</summary>
    /// <param name="value">New value.</param>
    void SetValue(double value);

    /// <summary>Resizes the slider and regenerates its track/fill/knob pictures.</summary>
    /// <param name="width">New width (positive).</param>
    /// <param name="height">New height (positive).</param>
    void SetSize(float width, float height);
}
