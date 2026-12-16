namespace LocalExile.Client.Sdk.Engine;

/// <summary>
/// Geometry rendered by <see cref="IUiShapeService"/> into a native <c>Picture</c> texture.
/// </summary>
public enum UiShapeKind
{
    /// <summary>Sharp-cornered rectangle filling the entire texture with <see cref="UiShape.FillRgba"/>.</summary>
    Solid = 0,

    /// <summary>Rounded rectangle with optional fill, inside border, and corner radius.</summary>
    RoundedRect = 1,

    /// <summary>Rhombus whose vertices touch the midpoints of the texture's four edges.</summary>
    Diamond = 2,

    /// <summary>Horizontal line filling the texture width; texture height is the line thickness.</summary>
    LineHorizontal = 3,

    /// <summary>Vertical line filling the texture height; texture width is the line thickness.</summary>
    LineVertical = 4,

    /// <summary>Linear gradient filling the texture (optionally rounded and bordered).</summary>
    GradientLinear = 5,

    /// <summary>Soft blurred rounded-rectangle shadow using <see cref="UiShape.ShadowRgba"/> and <see cref="UiShape.ShadowBlur"/>.</summary>
    Shadow = 6,
}

/// <summary>
/// Immutable description of a generated RGBA8 texture shape for native Path of Exile <c>Picture</c> controls.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Width"/> and <see cref="Height"/> are texture dimensions in pixels. At Path of Exile's typical
/// 1600-high virtual UI coordinate space one texture pixel maps to roughly one virtual UI unit, so sizing a
/// <c>Picture</c> with <c>SetSize(shape.Width, shape.Height)</c> displays the texture 1:1 on 1600p layouts.
/// </para>
/// <para>
/// All colors use the SDK's packed <c>0xRRGGBBAA</c> convention (red in bits 31..24, green in 23..16,
/// blue in 15..8, alpha in 7..0), matching <see cref="IUiControl.SetForegroundColorRgba"/> and
/// <see cref="TooltipLine.RgbaColor"/>. Pixels are stored as straight-alpha RGBA8 with top-left origin.
/// </para>
/// <para>
/// Fill and border colors composite source-over: the fill covers the full geometry (including under the
/// border), then the border is drawn inside the geometry's edge with thickness <see cref="BorderWidth"/>.
/// For <see cref="UiShapeKind.LineHorizontal"/> and <see cref="UiShapeKind.LineVertical"/>, a gradient/fade
/// along the line is used when <see cref="GradientStartRgba"/> or <see cref="GradientEndRgba"/> is non-zero;
/// otherwise <see cref="FillRgba"/> is used. For <see cref="UiShapeKind.GradientLinear"/>,
/// <see cref="GradientStartRgba"/> and <see cref="GradientEndRgba"/> define the two ends of the gradient.
/// For <see cref="UiShapeKind.Shadow"/>, the blurred rounded rectangle core is the texture bounds inset by
/// <c>ceil(ShadowBlur / 2) + 1</c> pixels on each side when <see cref="ShadowBlur"/> is positive (no inset for
/// a hard shadow), then shifted by <see cref="ShadowOffsetX"/>/<see cref="ShadowOffsetY"/>; <see cref="ShadowRgba"/>
/// supplies the shadow color. Add matching margins to the texture dimensions when the offset would otherwise clip.
/// </para>
/// </remarks>
public sealed record UiShape
{
    /// <summary>Geometry to render. Defaults to <see cref="UiShapeKind.RoundedRect"/>.</summary>
    public UiShapeKind Kind { get; init; } = UiShapeKind.RoundedRect;

    /// <summary>Output texture width in pixels (1..2048).</summary>
    public int Width { get; init; } = 64;

    /// <summary>Output texture height in pixels (1..2048).</summary>
    public int Height { get; init; } = 32;

    /// <summary>Fill color packed as <c>0xRRGGBBAA</c>. Ignored by <see cref="UiShapeKind.Shadow"/>.</summary>
    public uint FillRgba { get; init; } = 0xFFFFFFFFu;

    /// <summary>Border color packed as <c>0xRRGGBBAA</c>. A zero alpha (the default <c>0x00000000</c>) disables the border.</summary>
    public uint BorderRgba { get; init; }

    /// <summary>Inside border thickness in pixels; non-negative, and <c>0</c> (the default) disables the border.</summary>
    public float BorderWidth { get; init; }

    /// <summary>Corner radius in pixels for <see cref="UiShapeKind.RoundedRect"/>, <see cref="UiShapeKind.GradientLinear"/>, and <see cref="UiShapeKind.Shadow"/>.</summary>
    public float CornerRadius { get; init; }

    /// <summary>Gradient/fade start color packed as <c>0xRRGGBBAA</c> (top or left end); set explicitly for gradients.</summary>
    public uint GradientStartRgba { get; init; }

    /// <summary>Gradient/fade end color packed as <c>0xRRGGBBAA</c> (bottom or right end); default is fully transparent.</summary>
    public uint GradientEndRgba { get; init; }

    /// <summary><c>true</c> for a left-to-right gradient; <c>false</c> (the default) for a top-to-bottom gradient.</summary>
    public bool GradientHorizontal { get; init; }

    /// <summary>Shadow feather width in pixels for <see cref="UiShapeKind.Shadow"/>; non-negative.</summary>
    public float ShadowBlur { get; init; }

    /// <summary>Horizontal shift of a <see cref="UiShapeKind.Shadow"/> core rect within the texture, in pixels.</summary>
    public float ShadowOffsetX { get; init; }

    /// <summary>Vertical shift of a <see cref="UiShapeKind.Shadow"/> core rect within the texture, in pixels.</summary>
    public float ShadowOffsetY { get; init; }

    /// <summary>Shadow color packed as <c>0xRRGGBBAA</c> for <see cref="UiShapeKind.Shadow"/>.</summary>
    public uint ShadowRgba { get; init; } = 0x00000080u;

    /// <summary>
    /// Packs 8-bit red, green, blue, and alpha components into the SDK's <c>0xRRGGBBAA</c> color convention.
    /// </summary>
    /// <param name="red">Red channel (0..255).</param>
    /// <param name="green">Green channel (0..255).</param>
    /// <param name="blue">Blue channel (0..255).</param>
    /// <param name="alpha">Alpha channel (0..255).</param>
    /// <returns>Packed <c>0xRRGGBBAA</c> color value.</returns>
    public static uint PackRgba(byte red, byte green, byte blue, byte alpha = 255) =>
        ((uint)red << 24) | ((uint)green << 16) | ((uint)blue << 8) | alpha;
}

/// <summary>
/// Rasterizes <see cref="UiShape"/> descriptions into generated DDS textures registered in the virtual file
/// overlay and applies them to native <see cref="IPicture"/> controls.
/// </summary>
public interface IUiShapeService
{
    /// <summary>
    /// Returns the virtual <c>.dds</c> path for <paramref name="shape"/>, generating, rasterizing, and registering
    /// both the <c>.dds</c> and <c>.dds.header</c> virtual files on first use. Results are cached by shape and shared
    /// across mods using the same host runtime.
    /// </summary>
    /// <param name="shape">Shape geometry and styling to render.</param>
    /// <returns>Virtual texture path (ending in <c>.dds</c>) suitable for <see cref="IPicture.SetTexture"/>.</returns>
    string GetOrCreateTexture(UiShape shape);

    /// <summary>
    /// Creates a native <c>Picture</c> under <paramref name="parent"/>, binds the shape's generated texture, and sets
    /// the control size to the shape's pixel dimensions.
    /// </summary>
    /// <param name="parent">Parent control receiving the new <c>Picture</c>.</param>
    /// <param name="shape">Shape geometry and styling to render.</param>
    /// <param name="id">Optional control identifier.</param>
    /// <returns>The created picture control.</returns>
    IPicture CreatePicture(IUiControl parent, UiShape shape, string? id = null);

    /// <summary>
    /// Applies <paramref name="shape"/> to an existing picture control, updating its texture and (when
    /// <paramref name="resize"/> is <c>true</c>) resizing it to the shape's pixel dimensions.
    /// </summary>
    /// <param name="picture">Picture control to update.</param>
    /// <param name="shape">Shape geometry and styling to render.</param>
    /// <param name="resize"><c>true</c> to resize the picture to <see cref="UiShape.Width"/> × <see cref="UiShape.Height"/>.</param>
    void ApplyShape(IPicture picture, UiShape shape, bool resize = true);
}

/// <summary>
/// Default no-op <see cref="IUiShapeService"/> returned by <see cref="IUiService.Shapes"/> when a custom
/// <see cref="IUiService"/> implementation does not provide shape rendering.
/// </summary>
public sealed class NullUiShapeService : IUiShapeService
{
    /// <summary>Shared singleton instance.</summary>
    public static NullUiShapeService Instance { get; } = new();

    private NullUiShapeService()
    {
    }

    /// <inheritdoc/>
    public string GetOrCreateTexture(UiShape shape) =>
        throw new NotSupportedException("This IUiService implementation does not provide UiShape texture rendering.");

    /// <inheritdoc/>
    public IPicture CreatePicture(IUiControl parent, UiShape shape, string? id = null) =>
        throw new NotSupportedException("This IUiService implementation does not provide UiShape texture rendering.");

    /// <inheritdoc/>
    public void ApplyShape(IPicture picture, UiShape shape, bool resize = true) =>
        throw new NotSupportedException("This IUiService implementation does not provide UiShape texture rendering.");
}
