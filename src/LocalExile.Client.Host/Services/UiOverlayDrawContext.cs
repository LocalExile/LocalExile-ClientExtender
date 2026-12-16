using System.Buffers;
using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Client.Host.Services;

/// <summary>Minimal swapchain-pixel draw sink used by <see cref="UiOverlayDrawContext"/> (mapped onto <see cref="IOverlayDraw"/>).</summary>
internal interface IUiDrawTarget
{
    void DrawLine(float x0, float y0, float x1, float y1, uint abgr, float thickness);
    void DrawRect(float x0, float y0, float x1, float y1, uint abgr, bool filled, float thickness, float rounding);
    void DrawCircle(float cx, float cy, float radius, uint abgr, bool filled, float thickness, int segments);
    void DrawTriangle(float x0, float y0, float x1, float y1, float x2, float y2, uint abgr, bool filled, float thickness);
    void DrawPolyline(ReadOnlySpan<float> xs, ReadOnlySpan<float> ys, uint abgr, float thickness, bool closed);
    void DrawConvexPolyFilled(ReadOnlySpan<float> xs, ReadOnlySpan<float> ys, uint abgr);
    void DrawBezierCubic(float x0, float y0, float x1, float y1, float x2, float y2, float x3, float y3, uint abgr, float thickness, int numSegments);
    void DrawText(float x, float y, uint abgr, string text, float fontScale);
    void DrawImage(OverlayTextureHandle texture, float x0, float y0, float x1, float y1, uint tintAbgr, float uv0X, float uv0Y, float uv1X, float uv1Y);
}

/// <summary>Adapts <see cref="IOverlayDraw"/> to <see cref="IUiDrawTarget"/>.</summary>
internal sealed class OverlayUiDrawTarget(IOverlayDraw ui) : IUiDrawTarget
{
    public void DrawLine(float x0, float y0, float x1, float y1, uint abgr, float thickness) =>
        ui.DrawLine(x0, y0, x1, y1, abgr, thickness);

    public void DrawRect(float x0, float y0, float x1, float y1, uint abgr, bool filled, float thickness, float rounding) =>
        ui.DrawRect(x0, y0, x1, y1, abgr, filled, thickness, rounding);

    public void DrawCircle(float cx, float cy, float radius, uint abgr, bool filled, float thickness, int segments) =>
        ui.DrawCircle(cx, cy, radius, abgr, filled, thickness, segments);

    public void DrawTriangle(float x0, float y0, float x1, float y1, float x2, float y2, uint abgr, bool filled, float thickness) =>
        ui.DrawTriangle(x0, y0, x1, y1, x2, y2, abgr, filled, thickness);

    public void DrawPolyline(ReadOnlySpan<float> xs, ReadOnlySpan<float> ys, uint abgr, float thickness, bool closed) =>
        ui.DrawPolyline(xs, ys, abgr, thickness, closed);

    public void DrawConvexPolyFilled(ReadOnlySpan<float> xs, ReadOnlySpan<float> ys, uint abgr) =>
        ui.DrawConvexPolyFilled(xs, ys, abgr);

    public void DrawBezierCubic(float x0, float y0, float x1, float y1, float x2, float y2, float x3, float y3, uint abgr, float thickness, int numSegments) =>
        ui.DrawBezierCubic(x0, y0, x1, y1, x2, y2, x3, y3, abgr, thickness, numSegments);

    public void DrawText(float x, float y, uint abgr, string text, float fontScale) =>
        ui.DrawText(x, y, abgr, text, fontScale);

    public void DrawImage(OverlayTextureHandle texture, float x0, float y0, float x1, float y1, uint tintAbgr, float uv0X, float uv0Y, float uv1X, float uv1Y) =>
        ui.DrawImage(texture, x0, y0, x1, y1, tintAbgr, uv0X, uv0Y, uv1X, uv1Y);
}

/// <summary>
/// Host implementation of <see cref="IUiDrawContext"/> that maps a custom native control's local virtual UI
/// coordinates (1600-high PoE UI space) onto swapchain pixels for the overlay screen draw list.
/// </summary>
internal sealed class UiOverlayDrawContext : IUiDrawContext
{
    /// <summary>ImGui default overlay font size in pixels used by the host overlay runtime.</summary>
    internal const float OverlayBaseFontSizePixels = 13f;

    private readonly IUiDrawTarget _target;
    private readonly CameraState _camera;
    private readonly uint _displayWidth;
    private readonly uint _displayHeight;
    private readonly float _originX;
    private readonly float _originY;
    private readonly float _scaleX;
    private readonly float _scaleY;
    private readonly float _uiScale;
    private readonly bool _useCamera;
    private readonly bool _active;

    /// <summary>Creates a draw context for a control whose top-left is <paramref name="controlRect"/> in virtual UI units.</summary>
    internal UiOverlayDrawContext(
        IUiDrawTarget target,
        CameraState camera,
        uint displayWidth,
        uint displayHeight,
        UiRect controlRect)
    {
        _target = target ?? throw new ArgumentNullException(nameof(target));
        CameraState cameraState = camera ?? CameraState.Invalid;
        _camera = cameraState;
        _displayWidth = displayWidth;
        _displayHeight = displayHeight;
        _originX = controlRect.X;
        _originY = controlRect.Y;
        Width = controlRect.Width;
        Height = controlRect.Height;

        bool finiteRect = float.IsFinite(controlRect.X) && float.IsFinite(controlRect.Y)
            && float.IsFinite(controlRect.Width) && float.IsFinite(controlRect.Height);
        bool hasDisplay = displayWidth > 0 && displayHeight > 0;
        bool hasViewport = float.IsFinite(cameraState.ViewportWidth) && float.IsFinite(cameraState.ViewportHeight)
            && cameraState.ViewportWidth > 0f && cameraState.ViewportHeight > 0f;

        if (!finiteRect || !hasDisplay)
        {
            _active = false;
            _useCamera = false;
            _uiScale = 1f;
            _scaleX = 1f;
            _scaleY = 1f;
            return;
        }

        if (hasViewport)
        {
            _useCamera = true;
            _uiScale = cameraState.ViewportHeight / CameraState.VirtualUiHeight;
            _scaleX = _uiScale * (displayWidth / cameraState.ViewportWidth);
            _scaleY = _uiScale * (displayHeight / cameraState.ViewportHeight);
        }
        else
        {
            // Camera unavailable (for example pre-game menus): map the 1600-high virtual UI space directly
            // onto the overlay display height so controls still align with native UI.
            _useCamera = false;
            _uiScale = displayHeight / CameraState.VirtualUiHeight;
            _scaleX = _uiScale;
            _scaleY = _uiScale;
        }

        _active = float.IsFinite(_uiScale) && _uiScale > 0f
            && float.IsFinite(_scaleX) && _scaleX > 0f
            && float.IsFinite(_scaleY) && _scaleY > 0f;
    }

    /// <summary>Whether a valid display/viewport mapping is available; when <c>false</c> all draw methods no-op.</summary>
    internal bool IsActive => _active;

    /// <inheritdoc/>
    public float Width { get; }

    /// <inheritdoc/>
    public float Height { get; }

    /// <inheritdoc/>
    public float UiScale => _uiScale;

    /// <inheritdoc/>
    public void DrawRect(float x0, float y0, float x1, float y1, uint abgr, bool filled = false, float thickness = 1f, float rounding = 0f)
    {
        if (!_active)
        {
            return;
        }

        float minX = MathF.Min(x0, x1);
        float maxX = MathF.Max(x0, x1);
        float minY = MathF.Min(y0, y1);
        float maxY = MathF.Max(y0, y1);
        if (!TryMapPoint(minX, minY, out float sx0, out float sy0) ||
            !TryMapPoint(maxX, maxY, out float sx1, out float sy1) ||
            !TryScaleLength(thickness, out float scaledThickness) ||
            !TryScaleLength(rounding, out float scaledRounding))
        {
            return;
        }

        _target.DrawRect(sx0, sy0, sx1, sy1, abgr, filled, scaledThickness, scaledRounding);
    }

    /// <inheritdoc/>
    public void DrawLine(float x0, float y0, float x1, float y1, uint abgr, float thickness = 1f)
    {
        if (!_active)
        {
            return;
        }

        if (!TryMapPoint(x0, y0, out float sx0, out float sy0) ||
            !TryMapPoint(x1, y1, out float sx1, out float sy1) ||
            !TryScaleLength(thickness, out float scaledThickness))
        {
            return;
        }

        _target.DrawLine(sx0, sy0, sx1, sy1, abgr, scaledThickness);
    }

    /// <inheritdoc/>
    public void DrawCircle(float cx, float cy, float radius, uint abgr, bool filled = true, float thickness = 1f, int segments = 0)
    {
        if (!_active)
        {
            return;
        }

        if (!TryMapPoint(cx, cy, out float scx, out float scy) ||
            !TryScaleLength(radius, out float scaledRadius) ||
            !TryScaleLength(thickness, out float scaledThickness))
        {
            return;
        }

        _target.DrawCircle(scx, scy, scaledRadius, abgr, filled, scaledThickness, segments);
    }

    /// <inheritdoc/>
    public void DrawTriangle(float x0, float y0, float x1, float y1, float x2, float y2, uint abgr, bool filled = true, float thickness = 1.5f)
    {
        if (!_active)
        {
            return;
        }

        if (!TryMapPoint(x0, y0, out float sx0, out float sy0) ||
            !TryMapPoint(x1, y1, out float sx1, out float sy1) ||
            !TryMapPoint(x2, y2, out float sx2, out float sy2) ||
            !TryScaleLength(thickness, out float scaledThickness))
        {
            return;
        }

        _target.DrawTriangle(sx0, sy0, sx1, sy1, sx2, sy2, abgr, filled, scaledThickness);
    }

    /// <inheritdoc/>
    public void DrawPolyline(ReadOnlySpan<float> xs, ReadOnlySpan<float> ys, uint abgr, float thickness = 1f, bool closed = false)
    {
        if (!_active)
        {
            return;
        }

        int count = Math.Min(xs.Length, ys.Length);
        if (count < 2 || !TryScaleLength(thickness, out float scaledThickness))
        {
            return;
        }

        float[] rentedX = ArrayPool<float>.Shared.Rent(count);
        float[] rentedY = ArrayPool<float>.Shared.Rent(count);
        try
        {
            if (!TryMapSpans(xs, ys, count, rentedX, rentedY))
            {
                return;
            }

            _target.DrawPolyline(rentedX.AsSpan(0, count), rentedY.AsSpan(0, count), abgr, scaledThickness, closed);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(rentedX);
            ArrayPool<float>.Shared.Return(rentedY);
        }
    }

    /// <inheritdoc/>
    public void DrawConvexPolyFilled(ReadOnlySpan<float> xs, ReadOnlySpan<float> ys, uint abgr)
    {
        if (!_active)
        {
            return;
        }

        int count = Math.Min(xs.Length, ys.Length);
        if (count < 3)
        {
            return;
        }

        float[] rentedX = ArrayPool<float>.Shared.Rent(count);
        float[] rentedY = ArrayPool<float>.Shared.Rent(count);
        try
        {
            if (!TryMapSpans(xs, ys, count, rentedX, rentedY))
            {
                return;
            }

            _target.DrawConvexPolyFilled(rentedX.AsSpan(0, count), rentedY.AsSpan(0, count), abgr);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(rentedX);
            ArrayPool<float>.Shared.Return(rentedY);
        }
    }

    /// <inheritdoc/>
    public void DrawBezierCubic(
        float x0, float y0,
        float x1, float y1,
        float x2, float y2,
        float x3, float y3,
        uint abgr,
        float thickness = 1f,
        int numSegments = 0)
    {
        if (!_active)
        {
            return;
        }

        if (!TryMapPoint(x0, y0, out float sx0, out float sy0) ||
            !TryMapPoint(x1, y1, out float sx1, out float sy1) ||
            !TryMapPoint(x2, y2, out float sx2, out float sy2) ||
            !TryMapPoint(x3, y3, out float sx3, out float sy3) ||
            !TryScaleLength(thickness, out float scaledThickness))
        {
            return;
        }

        _target.DrawBezierCubic(sx0, sy0, sx1, sy1, sx2, sy2, sx3, sy3, abgr, scaledThickness, numSegments);
    }

    /// <inheritdoc/>
    public void DrawText(float x, float y, uint abgr, string text, float fontSizeVirtual = 33f)
    {
        if (!_active || string.IsNullOrEmpty(text))
        {
            return;
        }

        if (!TryMapPoint(x, y, out float sx, out float sy) ||
            !float.IsFinite(fontSizeVirtual) || fontSizeVirtual <= 0f)
        {
            return;
        }

        float fontScale = fontSizeVirtual * _scaleY / OverlayBaseFontSizePixels;
        if (!float.IsFinite(fontScale) || fontScale <= 0f)
        {
            return;
        }

        _target.DrawText(sx, sy, abgr, text, fontScale);
    }

    /// <inheritdoc/>
    public void DrawImage(
        OverlayTextureHandle texture,
        float x0, float y0,
        float x1, float y1,
        uint tintAbgr = 0xFFFFFFFFu,
        float uv0X = 0f, float uv0Y = 0f,
        float uv1X = 1f, float uv1Y = 1f)
    {
        if (!_active || !texture.IsValid)
        {
            return;
        }

        float minX = MathF.Min(x0, x1);
        float maxX = MathF.Max(x0, x1);
        float minY = MathF.Min(y0, y1);
        float maxY = MathF.Max(y0, y1);
        if (!TryMapPoint(minX, minY, out float sx0, out float sy0) ||
            !TryMapPoint(maxX, maxY, out float sx1, out float sy1))
        {
            return;
        }

        if (!float.IsFinite(uv0X) || !float.IsFinite(uv0Y) || !float.IsFinite(uv1X) || !float.IsFinite(uv1Y))
        {
            return;
        }

        _target.DrawImage(texture, sx0, sy0, sx1, sy1, tintAbgr, uv0X, uv0Y, uv1X, uv1Y);
    }

    private bool TryMapPoint(float localX, float localY, out float swapX, out float swapY)
    {
        swapX = 0f;
        swapY = 0f;
        if (!_active || !float.IsFinite(localX) || !float.IsFinite(localY))
        {
            return false;
        }

        float absUiX = _originX + localX;
        float absUiY = _originY + localY;
        if (!float.IsFinite(absUiX) || !float.IsFinite(absUiY))
        {
            return false;
        }

        if (_useCamera)
        {
            if (!_camera.TryVirtualUiToClientPixels(absUiX, absUiY, out float clientX, out float clientY) ||
                !_camera.TryClientPixelsToSwapchain(clientX, clientY, _displayWidth, _displayHeight, out swapX, out swapY))
            {
                swapX = 0f;
                swapY = 0f;
                return false;
            }

            return float.IsFinite(swapX) && float.IsFinite(swapY);
        }

        swapX = absUiX * _scaleX;
        swapY = absUiY * _scaleY;
        return float.IsFinite(swapX) && float.IsFinite(swapY);
    }

    private bool TryScaleLength(float length, out float scaled)
    {
        scaled = 0f;
        if (!float.IsFinite(length) || length < 0f)
        {
            return false;
        }

        scaled = length * _scaleY;
        return float.IsFinite(scaled);
    }

    private bool TryMapSpans(ReadOnlySpan<float> xs, ReadOnlySpan<float> ys, int count, Span<float> tx, Span<float> ty)
    {
        for (int i = 0; i < count; i++)
        {
            if (!TryMapPoint(xs[i], ys[i], out tx[i], out ty[i]))
            {
                return false;
            }
        }

        return true;
    }
}
