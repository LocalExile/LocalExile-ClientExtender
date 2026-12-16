using LocalExile.Client.Sdk.Extend;

namespace LocalExile.Client.Sdk.Engine;

/// <summary>
/// Immediate-mode vector draw surface passed to an <see cref="ICustomUiDrawable"/> custom control's
/// <c>OnDraw</c> callback while its native <c>.ui</c> control is visible.
/// </summary>
/// <remarks>
/// <para>
/// This is an optional hybrid escape hatch for mod-defined native <c>.ui</c> controls: the native control keeps
/// its native layout, control tree, scaling, and visibility, while LECE renders its leaf content each frame through
/// the Dear ImGui screen draw list (DX12/Vulkan overlay host). Existing sprite/native-styled custom controls remain
/// unchanged and do not need to implement <see cref="ICustomUiDrawable"/>.
/// </para>
/// <para>
/// All coordinates and sizes are in Path of Exile's 1600-high virtual UI units, relative to the custom control's
/// top-left corner (<see cref="IUiControl.Rect"/> origin). Coordinates and lengths (thickness, radius, rounding)
/// are converted to swapchain pixels by the host using <see cref="CameraState"/> and the overlay display size.
/// </para>
/// <para>
/// Colors use the same packed ABGR (<c>0xAABBGGRR</c>, Dear ImGui <c>ImU32</c>) convention as
/// <see cref="IOverlayDraw"/> and <see cref="OverlayColors"/> (for example <see cref="OverlayColors.Rgba"/>).
/// Values are passed through to the overlay unchanged.
/// </para>
/// <para>
/// Drawing requires the LECE DX12/Vulkan overlay. When the overlay is unavailable, hidden, the window is closed,
/// the control is hidden, or its rect is empty, <c>OnDraw</c> is not called (or all methods no-op). Screen draw
/// primitives are click-through and never capture mouse or keyboard input.
/// </para>
/// </remarks>
public interface IUiDrawContext
{
    /// <summary>Width of the custom control in virtual UI units.</summary>
    float Width { get; }

    /// <summary>Height of the custom control in virtual UI units.</summary>
    float Height { get; }

    /// <summary>
    /// Client pixel size of one virtual UI unit on the current viewport
    /// (<c>ViewportHeight / 1600</c>, for example <c>0.45</c> at 720p). Useful for sizing text or primitives.
    /// </summary>
    float UiScale { get; }

    /// <summary>Draws a rectangle outline or filled box in control-local virtual UI units.</summary>
    /// <param name="x0">Left edge in virtual UI units.</param>
    /// <param name="y0">Top edge in virtual UI units.</param>
    /// <param name="x1">Right edge in virtual UI units.</param>
    /// <param name="y1">Bottom edge in virtual UI units.</param>
    /// <param name="abgr">Packed ABGR color (<c>0xAABBGGRR</c>, see <see cref="OverlayColors.Rgba"/>).</param>
    /// <param name="filled"><c>true</c> to fill the rectangle; <c>false</c> to stroke its outline.</param>
    /// <param name="thickness">Outline thickness in virtual UI units.</param>
    /// <param name="rounding">Corner rounding radius in virtual UI units.</param>
    void DrawRect(float x0, float y0, float x1, float y1, uint abgr, bool filled = false, float thickness = 1f, float rounding = 0f);

    /// <summary>Draws a line segment in control-local virtual UI units.</summary>
    /// <param name="x0">Start X in virtual UI units.</param>
    /// <param name="y0">Start Y in virtual UI units.</param>
    /// <param name="x1">End X in virtual UI units.</param>
    /// <param name="y1">End Y in virtual UI units.</param>
    /// <param name="abgr">Packed ABGR color (<c>0xAABBGGRR</c>).</param>
    /// <param name="thickness">Line thickness in virtual UI units.</param>
    void DrawLine(float x0, float y0, float x1, float y1, uint abgr, float thickness = 1f);

    /// <summary>Draws a circle outline or filled dot in control-local virtual UI units.</summary>
    /// <param name="cx">Center X in virtual UI units.</param>
    /// <param name="cy">Center Y in virtual UI units.</param>
    /// <param name="radius">Radius in virtual UI units.</param>
    /// <param name="abgr">Packed ABGR color (<c>0xAABBGGRR</c>).</param>
    /// <param name="filled"><c>true</c> for a filled dot; <c>false</c> for an outline.</param>
    /// <param name="thickness">Outline thickness in virtual UI units.</param>
    /// <param name="segments">Optional tessellation segment count; <c>0</c> uses the overlay default.</param>
    void DrawCircle(float cx, float cy, float radius, uint abgr, bool filled = true, float thickness = 1f, int segments = 0);

    /// <summary>Draws a triangle outline or filled shape in control-local virtual UI units.</summary>
    /// <param name="x0">First vertex X in virtual UI units.</param>
    /// <param name="y0">First vertex Y in virtual UI units.</param>
    /// <param name="x1">Second vertex X in virtual UI units.</param>
    /// <param name="y1">Second vertex Y in virtual UI units.</param>
    /// <param name="x2">Third vertex X in virtual UI units.</param>
    /// <param name="y2">Third vertex Y in virtual UI units.</param>
    /// <param name="abgr">Packed ABGR color (<c>0xAABBGGRR</c>).</param>
    /// <param name="filled"><c>true</c> to fill; <c>false</c> to stroke.</param>
    /// <param name="thickness">Outline thickness in virtual UI units.</param>
    void DrawTriangle(float x0, float y0, float x1, float y1, float x2, float y2, uint abgr, bool filled = true, float thickness = 1.5f);

    /// <summary>Draws an open or closed multi-segment polyline in control-local virtual UI units.</summary>
    /// <param name="xs">X coordinates in virtual UI units.</param>
    /// <param name="ys">Y coordinates in virtual UI units; matched index-by-index with <paramref name="xs"/>.</param>
    /// <param name="abgr">Packed ABGR color (<c>0xAABBGGRR</c>).</param>
    /// <param name="thickness">Line thickness in virtual UI units.</param>
    /// <param name="closed"><c>true</c> to connect the last point back to the first.</param>
    void DrawPolyline(ReadOnlySpan<float> xs, ReadOnlySpan<float> ys, uint abgr, float thickness = 1f, bool closed = false);

    /// <summary>Draws a filled convex polygon (at least 3 vertices) in control-local virtual UI units.</summary>
    /// <param name="xs">X coordinates in virtual UI units.</param>
    /// <param name="ys">Y coordinates in virtual UI units; matched index-by-index with <paramref name="xs"/>.</param>
    /// <param name="abgr">Packed ABGR color (<c>0xAABBGGRR</c>).</param>
    void DrawConvexPolyFilled(ReadOnlySpan<float> xs, ReadOnlySpan<float> ys, uint abgr);

    /// <summary>Draws a cubic Bezier curve in control-local virtual UI units.</summary>
    /// <param name="x0">Start point X in virtual UI units.</param>
    /// <param name="y0">Start point Y in virtual UI units.</param>
    /// <param name="x1">First control point X in virtual UI units.</param>
    /// <param name="y1">First control point Y in virtual UI units.</param>
    /// <param name="x2">Second control point X in virtual UI units.</param>
    /// <param name="y2">Second control point Y in virtual UI units.</param>
    /// <param name="x3">End point X in virtual UI units.</param>
    /// <param name="y3">End point Y in virtual UI units.</param>
    /// <param name="abgr">Packed ABGR color (<c>0xAABBGGRR</c>).</param>
    /// <param name="thickness">Curve thickness in virtual UI units.</param>
    /// <param name="numSegments">Optional tessellation segment count; <c>0</c> uses the overlay default.</param>
    void DrawBezierCubic(
        float x0, float y0,
        float x1, float y1,
        float x2, float y2,
        float x3, float y3,
        uint abgr,
        float thickness = 1f,
        int numSegments = 0);

    /// <summary>
    /// Draws text at (<paramref name="x"/>, <paramref name="y"/>) in control-local virtual UI units.
    /// </summary>
    /// <remarks>
    /// The host approximates <paramref name="fontSizeVirtual"/> by mapping it to the overlay's built-in
    /// <c>13px</c> ImGui font via <c>fontScale = fontSizeVirtual * pixelScale / 13</c> (where <c>pixelScale</c>
    /// is swapchain pixels per virtual unit). This is an approximation of PoE's fonts; use native
    /// <c>Label</c> controls when exact game typography is required.
    /// </remarks>
    /// <param name="x">Text origin X in virtual UI units.</param>
    /// <param name="y">Text origin Y in virtual UI units.</param>
    /// <param name="abgr">Packed ABGR color (<c>0xAABBGGRR</c>).</param>
    /// <param name="text">Text to draw.</param>
    /// <param name="fontSizeVirtual">Approximate font height in virtual UI units (default <c>33</c>).</param>
    void DrawText(float x, float y, uint abgr, string text, float fontSizeVirtual = 33f);

    /// <summary>Draws an uploaded dynamic RGBA32 overlay texture in control-local virtual UI units.</summary>
    /// <param name="texture">Texture handle returned by <see cref="IOverlayService.CreateOrUpdateTexture"/>.</param>
    /// <param name="x0">Left edge in virtual UI units.</param>
    /// <param name="y0">Top edge in virtual UI units.</param>
    /// <param name="x1">Right edge in virtual UI units.</param>
    /// <param name="y1">Bottom edge in virtual UI units.</param>
    /// <param name="tintAbgr">Packed ABGR tint color; default <c>0xFFFFFFFF</c> (opaque white, untinted).</param>
    /// <param name="uv0X">Left texture coordinate.</param>
    /// <param name="uv0Y">Top texture coordinate.</param>
    /// <param name="uv1X">Right texture coordinate.</param>
    /// <param name="uv1Y">Bottom texture coordinate.</param>
    void DrawImage(
        OverlayTextureHandle texture,
        float x0, float y0,
        float x1, float y1,
        uint tintAbgr = 0xFFFFFFFFu,
        float uv0X = 0f, float uv0Y = 0f,
        float uv1X = 1f, float uv1Y = 1f);
}
