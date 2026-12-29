namespace LocalExile.Client.Sdk.Engine;

/// <summary>
/// Pure-managed world-space 2D overlay drawing extensions built on top of
/// <see cref="IOverlayDraw.BeginScreenDraw"/> and
/// <see cref="ICameraService.TryWorldToScreen(WorldPosition3D, out float, out float)"/>.
/// Intended to be invoked inside a <c>BeginScreenDraw(OverlayDrawLayer.Background)</c> /
/// <c>EndScreenDraw()</c> scope with automatic behind-camera rejection and viewport-bounds culling.
/// </summary>
public static class OverlayWorldDrawExtensions
{
    private const int MinRingSegments = 8;
    private const int MaxRingSegments = 128;

    /// <summary>
    /// Projects a 3D world point to overlay swapchain coordinates, rejecting points behind the camera
    /// or outside the viewport expanded by <paramref name="cullMarginPixels"/>.
    /// </summary>
    public static bool TryProjectToOverlayScreen(
        IOverlayDraw draw,
        ICameraService camera,
        WorldPosition3D worldPosition,
        out float screenX,
        out float screenY,
        float cullMarginPixels = 0f)
    {
        ArgumentNullException.ThrowIfNull(draw);
        ArgumentNullException.ThrowIfNull(camera);

        if (!float.IsFinite(cullMarginPixels))
        {
            screenX = 0f;
            screenY = 0f;
            return false;
        }

        if (!camera.TryWorldToScreen(worldPosition, out float sx, out float sy))
        {
            screenX = 0f;
            screenY = 0f;
            return false;
        }

        if (!float.IsFinite(sx) || !float.IsFinite(sy))
        {
            screenX = 0f;
            screenY = 0f;
            return false;
        }

        CameraState camState = camera.GetState();
        float viewW = camState.ViewportWidth;
        float viewH = camState.ViewportHeight;
        bool finiteCamView = float.IsFinite(viewW) && float.IsFinite(viewH) && viewW > 0f && viewH > 0f;
        OverlayState ovState = draw.State;
        if (ovState.DisplayWidth > 0u && ovState.DisplayHeight > 0u && finiteCamView)
        {
            camState.TryClientPixelsToSwapchain(
                sx, sy, ovState.DisplayWidth, ovState.DisplayHeight, out sx, out sy);
            if (!float.IsFinite(sx) || !float.IsFinite(sy))
            {
                screenX = 0f;
                screenY = 0f;
                return false;
            }

            viewW = ovState.DisplayWidth;
            viewH = ovState.DisplayHeight;
        }
        else if (!finiteCamView)
        {
            viewW = ovState.DisplayWidth;
            viewH = ovState.DisplayHeight;
        }

        if (viewW > 0f && viewH > 0f)
        {
            float margin = MathF.Max(0f, cullMarginPixels);
            if (sx < -margin || sx > viewW + margin || sy < -margin || sy > viewH + margin)
            {
                screenX = 0f;
                screenY = 0f;
                return false;
            }
        }

        screenX = sx;
        screenY = sy;
        return true;
    }

    /// <summary>
    /// Projects both endpoints of a 3D line segment and draws it if both endpoints lie in front of the
    /// camera and the segment's bounding box intersects the viewport.
    /// </summary>
    public static bool DrawWorldLine(
        this IOverlayDraw draw,
        ICameraService camera,
        WorldPosition3D start,
        WorldPosition3D end,
        uint abgr,
        float thickness = 1.5f)
    {
        ArgumentNullException.ThrowIfNull(draw);
        ArgumentNullException.ThrowIfNull(camera);

        if (!float.IsFinite(thickness) || thickness <= 0f)
        {
            return false;
        }

        if (!TryProjectUnclipped(draw, camera, start, out float x0, out float y0, out float viewW, out float viewH)
            || !TryProjectUnclipped(draw, camera, end, out float x1, out float y1, out _, out _))
        {
            return false;
        }

        if (viewW > 0f && viewH > 0f)
        {
            float margin = MathF.Max(0f, thickness);
            float minX = MathF.Min(x0, x1);
            float maxX = MathF.Max(x0, x1);
            float minY = MathF.Min(y0, y1);
            float maxY = MathF.Max(y0, y1);
            if (maxX < -margin || minX > viewW + margin || maxY < -margin || minY > viewH + margin)
            {
                return false;
            }
        }

        draw.DrawLine(x0, y0, x1, y1, abgr, thickness);
        return true;
    }

    /// <summary>
    /// Draws a 2D screen-space circle/marker centered at the projected 3D world position.
    /// </summary>
    public static bool DrawWorldCircle(
        this IOverlayDraw draw,
        ICameraService camera,
        WorldPosition3D center,
        float screenRadius,
        uint abgr,
        bool filled = true,
        float thickness = 1.5f,
        int segments = 0)
    {
        ArgumentNullException.ThrowIfNull(draw);
        ArgumentNullException.ThrowIfNull(camera);

        if (!float.IsFinite(screenRadius) || screenRadius <= 0f
            || !float.IsFinite(thickness) || thickness <= 0f)
        {
            return false;
        }

        float margin = screenRadius + thickness;
        if (!TryProjectToOverlayScreen(draw, camera, center, out float cx, out float cy, margin))
        {
            return false;
        }

        draw.DrawCircle(cx, cy, screenRadius, abgr, filled, thickness, segments);
        return true;
    }

    /// <summary>
    /// Draws a 3D horizontal ground-plane ring (sweeping X/Y at constant Z) projected onto the screen.
    /// Segments whose endpoints fall behind the camera are skipped cleanly.
    /// </summary>
    public static bool DrawWorldRing3D(
        this IOverlayDraw draw,
        ICameraService camera,
        WorldPosition3D center,
        float worldRadius,
        uint abgr,
        float thickness = 1.5f,
        int segments = 32)
    {
        ArgumentNullException.ThrowIfNull(draw);
        ArgumentNullException.ThrowIfNull(camera);

        if (worldRadius <= 0f || !float.IsFinite(worldRadius)
            || !float.IsFinite(thickness) || thickness <= 0f)
        {
            return false;
        }

        int count = Math.Clamp(segments, MinRingSegments, MaxRingSegments);
        Span<float> xs = stackalloc float[count];
        Span<float> ys = stackalloc float[count];
        Span<bool> valid = stackalloc bool[count];

        float viewW = 0f;
        float viewH = 0f;
        bool allValid = true;
        int validCount = 0;
        float minX = float.PositiveInfinity;
        float maxX = float.NegativeInfinity;
        float minY = float.PositiveInfinity;
        float maxY = float.NegativeInfinity;
        float margin = thickness;

        for (int i = 0; i < count; i++)
        {
            float angle = (MathF.PI * 2f * i) / count;
            var pt = new WorldPosition3D(
                center.X + (MathF.Cos(angle) * worldRadius),
                center.Y + (MathF.Sin(angle) * worldRadius),
                center.Z);
            if (TryProjectUnclipped(draw, camera, pt, out float sx, out float sy, out float vw, out float vh))
            {
                xs[i] = sx;
                ys[i] = sy;
                valid[i] = true;
                validCount++;
                viewW = vw;
                viewH = vh;
                if (sx < minX) minX = sx;
                if (sx > maxX) maxX = sx;
                if (sy < minY) minY = sy;
                if (sy > maxY) maxY = sy;
            }
            else
            {
                allValid = false;
            }
        }

        if (validCount < 2)
        {
            return false;
        }

        if (viewW > 0f && viewH > 0f
            && (maxX < -margin || minX > viewW + margin || maxY < -margin || minY > viewH + margin))
        {
            return false;
        }

        if (allValid)
        {
            draw.DrawPolyline(xs, ys, abgr, thickness, closed: true);
            return true;
        }

        bool drew = false;
        for (int i = 0; i < count; i++)
        {
            int next = (i + 1) % count;
            if (!valid[i] || !valid[next])
            {
                continue;
            }

            if (viewW > 0f && viewH > 0f)
            {
                float segMinX = MathF.Min(xs[i], xs[next]);
                float segMaxX = MathF.Max(xs[i], xs[next]);
                float segMinY = MathF.Min(ys[i], ys[next]);
                float segMaxY = MathF.Max(ys[i], ys[next]);
                if (segMaxX < -margin || segMinX > viewW + margin || segMaxY < -margin || segMinY > viewH + margin)
                {
                    continue;
                }
            }

            draw.DrawLine(xs[i], ys[i], xs[next], ys[next], abgr, thickness);
            drew = true;
        }

        return drew;
    }

    /// <summary>
    /// Draws a screen-space text label anchored at the projected 3D world position.
    /// </summary>
    public static bool DrawWorldText(
        this IOverlayDraw draw,
        ICameraService camera,
        WorldPosition3D worldPosition,
        uint abgr,
        string text,
        float offsetX = 0f,
        float offsetY = 0f,
        float fontScale = 1f)
    {
        ArgumentNullException.ThrowIfNull(draw);
        ArgumentNullException.ThrowIfNull(camera);

        if (string.IsNullOrEmpty(text)
            || !float.IsFinite(offsetX) || !float.IsFinite(offsetY)
            || !float.IsFinite(fontScale) || fontScale <= 0f)
        {
            return false;
        }

        float margin = MathF.Max(MathF.Abs(offsetX), MathF.Abs(offsetY)) + 256f;
        if (!TryProjectToOverlayScreen(draw, camera, worldPosition, out float sx, out float sy, margin))
        {
            return false;
        }

        float x = sx + offsetX;
        float y = sy + offsetY;
        if (!float.IsFinite(x) || !float.IsFinite(y))
        {
            return false;
        }

        draw.DrawText(x, y, abgr, text, fontScale);
        return true;
    }

    /// <summary>
    /// Draws a 3D wireframe axis-aligned bounding box (12 edges) projected onto the screen.
    /// </summary>
    public static bool DrawWorldBox(
        this IOverlayDraw draw,
        ICameraService camera,
        WorldPosition3D min,
        WorldPosition3D max,
        uint abgr,
        float thickness = 1.5f)
    {
        ArgumentNullException.ThrowIfNull(draw);
        ArgumentNullException.ThrowIfNull(camera);

        if (!float.IsFinite(thickness) || thickness <= 0f)
        {
            return false;
        }

        Span<WorldPosition3D> corners =
        [
            new(min.X, min.Y, min.Z),
            new(max.X, min.Y, min.Z),
            new(max.X, max.Y, min.Z),
            new(min.X, max.Y, min.Z),
            new(min.X, min.Y, max.Z),
            new(max.X, min.Y, max.Z),
            new(max.X, max.Y, max.Z),
            new(min.X, max.Y, max.Z),
        ];

        ReadOnlySpan<int> edges =
        [
            0, 1, 1, 2, 2, 3, 3, 0,
            4, 5, 5, 6, 6, 7, 7, 4,
            0, 4, 1, 5, 2, 6, 3, 7,
        ];

        bool drew = false;
        for (int i = 0; i < edges.Length; i += 2)
        {
            if (draw.DrawWorldLine(camera, corners[edges[i]], corners[edges[i + 1]], abgr, thickness))
            {
                drew = true;
            }
        }

        return drew;
    }

    /// <summary>
    /// Draws a screen-space image billboard centered at the projected 3D world position.
    /// </summary>
    public static bool DrawWorldImage(
        this IOverlayDraw draw,
        ICameraService camera,
        WorldPosition3D worldPosition,
        OverlayTextureHandle texture,
        float width,
        float height,
        uint tintAbgr = 0xFFFFFFFFu,
        float offsetX = 0f,
        float offsetY = 0f)
    {
        ArgumentNullException.ThrowIfNull(draw);
        ArgumentNullException.ThrowIfNull(camera);

        if (!float.IsFinite(width) || width <= 0f
            || !float.IsFinite(height) || height <= 0f
            || !float.IsFinite(offsetX) || !float.IsFinite(offsetY))
        {
            return false;
        }

        float halfW = width * 0.5f;
        float halfH = height * 0.5f;
        float margin = MathF.Max(halfW + MathF.Abs(offsetX), halfH + MathF.Abs(offsetY));
        if (!TryProjectToOverlayScreen(draw, camera, worldPosition, out float sx, out float sy, margin))
        {
            return false;
        }

        float cx = sx + offsetX;
        float cy = sy + offsetY;
        float x0 = cx - halfW;
        float y0 = cy - halfH;
        float x1 = cx + halfW;
        float y1 = cy + halfH;
        if (!float.IsFinite(x0) || !float.IsFinite(y0) || !float.IsFinite(x1) || !float.IsFinite(y1))
        {
            return false;
        }

        draw.DrawImage(texture, x0, y0, x1, y1, tintAbgr);
        return true;
    }

    private static bool TryProjectUnclipped(
        IOverlayDraw draw,
        ICameraService camera,
        WorldPosition3D worldPosition,
        out float screenX,
        out float screenY,
        out float viewW,
        out float viewH)
    {
        if (!camera.TryWorldToScreen(worldPosition, out float sx, out float sy)
            || !float.IsFinite(sx) || !float.IsFinite(sy))
        {
            screenX = 0f;
            screenY = 0f;
            viewW = 0f;
            viewH = 0f;
            return false;
        }

        CameraState camState = camera.GetState();
        viewW = camState.ViewportWidth;
        viewH = camState.ViewportHeight;
        bool finiteCamView = float.IsFinite(viewW) && float.IsFinite(viewH) && viewW > 0f && viewH > 0f;
        OverlayState ovState = draw.State;
        if (ovState.DisplayWidth > 0u && ovState.DisplayHeight > 0u && finiteCamView)
        {
            camState.TryClientPixelsToSwapchain(
                sx, sy, ovState.DisplayWidth, ovState.DisplayHeight, out sx, out sy);
            if (!float.IsFinite(sx) || !float.IsFinite(sy))
            {
                screenX = 0f;
                screenY = 0f;
                viewW = 0f;
                viewH = 0f;
                return false;
            }

            viewW = ovState.DisplayWidth;
            viewH = ovState.DisplayHeight;
        }
        else if (!finiteCamView)
        {
            viewW = ovState.DisplayWidth;
            viewH = ovState.DisplayHeight;
        }

        screenX = sx;
        screenY = sy;
        return true;
    }
}
