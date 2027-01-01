using System.Numerics;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Client.Host.Services;

/// <summary>
/// Managed <see cref="ICameraService"/> providing live 3.29 camera snapshots, <c>WorldToScreen</c> projection,
/// and per-owner zoom override tracking so unloading a mod cleanly restores stock zoom (<c>-1.0f</c>).
/// </summary>
public sealed class CameraService : ICameraService, IDisposable
{
    /// <summary>Sentinel value written to <c>CameraController + 0x4ac</c> to disable zoom override and restore stock zoom.</summary>
    public const float StockZoomOverride = -1.0f;

    private const string HostOwnerKey = "__host__";
    private const float WorldUnitsPerGridCell = 250.0f / 23.0f;

    private readonly INativeBridge _bridge;
    private readonly List<(string OwnerId, float Zoom)> _overrideStack = [];
    private readonly List<(string OwnerId, CameraOverrides Overrides)> _cameraOverridesStack = [];
    private readonly Lock _gate = new();
    private bool _disposed;

    /// <summary>Creates a new <see cref="CameraService"/> wired to <paramref name="bridge"/>.</summary>
    public CameraService(INativeBridge bridge)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
    }

    /// <summary>Gets the active zoom override currently pushed to the native bridge (<c>null</c> when stock zoom is active).</summary>
    public float? ActiveZoomOverride
    {
        get
        {
            lock (_gate)
            {
                return _overrideStack.Count > 0 ? _overrideStack[^1].Zoom : null;
            }
        }
    }

    /// <inheritdoc/>
    public CameraState GetState() => _bridge.GetCameraState();

    /// <inheritdoc/>
    public bool TryWorldToScreen(float worldX, float worldY, float worldZ, out float screenX, out float screenY) =>
        _bridge.TryCameraWorldToScreen(worldX, worldY, worldZ, out screenX, out screenY);

    /// <inheritdoc/>
    public bool TryWorldToScreen(WorldPosition3D worldPosition, out float screenX, out float screenY) =>
        TryWorldToScreen(worldPosition.X, worldPosition.Y, worldPosition.Z, out screenX, out screenY);

    /// <inheritdoc/>
    public bool TryWorldToUiPosition(float worldX, float worldY, float worldZ, out float uiX, out float uiY)
    {
        if (!_bridge.TryCameraWorldToScreen(worldX, worldY, worldZ, out float screenX, out float screenY))
        {
            uiX = 0f;
            uiY = 0f;
            return false;
        }

        CameraState state = _bridge.GetCameraState();
        return state.TryScreenToUiPosition(screenX, screenY, out uiX, out uiY);
    }

    /// <inheritdoc/>
    public bool TryWorldToUiPosition(WorldPosition3D worldPosition, out float uiX, out float uiY) =>
        TryWorldToUiPosition(worldPosition.X, worldPosition.Y, worldPosition.Z, out uiX, out uiY);

    /// <inheritdoc/>
    public bool TryClientPixelsToVirtualUi(float clientX, float clientY, out float uiX, out float uiY) =>
        _bridge.GetCameraState().TryClientPixelsToVirtualUi(clientX, clientY, out uiX, out uiY);

    /// <inheritdoc/>
    public bool TryVirtualUiToClientPixels(float uiX, float uiY, out float clientX, out float clientY) =>
        _bridge.GetCameraState().TryVirtualUiToClientPixels(uiX, uiY, out clientX, out clientY);

    /// <inheritdoc/>
    public bool TryClientPixelsToSwapchain(float clientX, float clientY, out float swapX, out float swapY)
    {
        CameraState cam = _bridge.GetCameraState();
        OverlayState ov = _bridge.OverlayGetState();
        if (ov.DisplayWidth > 0 && ov.DisplayHeight > 0 && cam.ViewportWidth > 0f && cam.ViewportHeight > 0f)
        {
            return cam.TryClientPixelsToSwapchain(clientX, clientY, ov.DisplayWidth, ov.DisplayHeight, out swapX, out swapY);
        }

        swapX = clientX;
        swapY = clientY;
        return cam.ViewportWidth > 0f && cam.ViewportHeight > 0f;
    }

    /// <inheritdoc/>
    public CameraStateEx GetStateEx() => _bridge.GetCameraStateEx();

    /// <inheritdoc/>
    public void SetOverrides(CameraOverrides? overrides) => SetOverridesForOwner(HostOwnerKey, overrides);

    internal void SetOverridesForOwner(string ownerId, CameraOverrides? overrides)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerId);
        CameraOverrides? toApply;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _cameraOverridesStack.RemoveAll(e => string.Equals(e.OwnerId, ownerId, StringComparison.OrdinalIgnoreCase));
            if (overrides is not null && IsFinite(overrides) && (overrides.KeepStockFog || MovesCamera(overrides)))
            {
                _cameraOverridesStack.Add((ownerId, overrides));
            }

            toApply = EffectiveOverrides();
        }

        _bridge.SetCameraOverrides(toApply);
    }

    // The shim refuses an override with a value that is not finite, and the other owners' share of it too.
    private static bool IsFinite(CameraOverrides o) =>
        float.IsFinite(o.ZRotationRadians ?? 0f) &&
        float.IsFinite(o.OffsetX ?? 0f) && float.IsFinite(o.OffsetY ?? 0f) && float.IsFinite(o.OffsetZ ?? 0f);

    private static bool MovesCamera(CameraOverrides o) =>
        o.ZRotationRadians.HasValue || o.OffsetX.HasValue || o.OffsetY.HasValue || o.OffsetZ.HasValue ||
        o.DisableShake.HasValue;

    /// <summary>
    /// The newest override that moves the camera, with the fog kept when any owner asks for it. Call under the gate.
    /// </summary>
    private CameraOverrides? EffectiveOverrides()
    {
        CameraOverrides? top = _cameraOverridesStack.FindLast(static e => MovesCamera(e.Overrides)).Overrides;
        return _cameraOverridesStack.Exists(static e => e.Overrides.KeepStockFog)
            ? (top ?? new CameraOverrides()) with { KeepStockFog = true }
            : top;
    }

    internal void ClearOverridesForOwner(string ownerId)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            return;
        }

        CameraOverrides? toApply;
        bool hadEntry;
        lock (_gate)
        {
            hadEntry = _cameraOverridesStack.RemoveAll(e => string.Equals(e.OwnerId, ownerId, StringComparison.OrdinalIgnoreCase)) > 0;
            toApply = EffectiveOverrides();
        }

        if (hadEntry)
        {
            _bridge.SetCameraOverrides(toApply);
        }
    }

    /// <inheritdoc/>
    public bool TryScreenToWorld(float screenX, float screenY, out WorldPosition3D worldPosition, out int gridX, out int gridY)
    {
        worldPosition = default;
        gridX = 0;
        gridY = 0;

        CameraState cam = _bridge.GetCameraState();
        if (!cam.IsValid || cam.ViewProjectionMatrix is null || cam.ViewProjectionMatrix.Count < 16 ||
            cam.ViewportWidth <= 0f || cam.ViewportHeight <= 0f)
        {
            return false;
        }

        IReadOnlyList<float> m = cam.ViewProjectionMatrix;
        var vp = new Matrix4x4(
            m[0], m[1], m[2], m[3],
            m[4], m[5], m[6], m[7],
            m[8], m[9], m[10], m[11],
            m[12], m[13], m[14], m[15]);
        if (!Matrix4x4.Invert(vp, out Matrix4x4 invVp))
        {
            return false;
        }

        float ndcX = ((2.0f * screenX) / cam.ViewportWidth) - 1.0f;
        float ndcY = 1.0f - ((2.0f * screenY) / cam.ViewportHeight);

        // Unproject interior NDC depths (0.25 and 0.75) so standard Z [0,1], OpenGL [-1,1],
        // and infinite reversed-Z [1,0] (where ndcZ = 0 maps to infinity with W = 0) all yield
        // finite, well-conditioned world points.
        Vector4 clipA = Vector4.Transform(new Vector4(ndcX, ndcY, 0.25f, 1.0f), invVp);
        Vector4 clipB = Vector4.Transform(new Vector4(ndcX, ndcY, 0.75f, 1.0f), invVp);
        if (MathF.Abs(clipA.W) < 1e-6f || MathF.Abs(clipB.W) < 1e-6f)
        {
            return false;
        }

        Vector3 worldA = new(clipA.X / clipA.W, clipA.Y / clipA.W, clipA.Z / clipA.W);
        Vector3 worldB = new(clipB.X / clipB.W, clipB.Y / clipB.W, clipB.Z / clipB.W);
        Vector3 camPos = new(cam.Position.X, cam.Position.Y, cam.Position.Z);
        Vector3 camTarget = new(cam.Target.X, cam.Target.Y, cam.Target.Z);
        Vector3 camFwd = camTarget - camPos;
        bool hasCamFwd = camFwd.LengthSquared() > 1e-6f;

        Vector3 rayOrigin = worldA;
        Vector3 dir = worldB - worldA;
        if (hasCamFwd && Vector3.Dot(dir, camFwd) < 0f)
        {
            // Reversed-Z projection maps larger NDC Z closer to the camera; orient ray forward.
            rayOrigin = worldB;
            dir = worldA - worldB;
        }

        float planeZ = _bridge.GetLocalPlayerEntity()?.Position.Z ?? cam.Target.Z;
        if (MathF.Abs(dir.Z) < 1e-6f)
        {
            return false;
        }

        float t = (planeZ - rayOrigin.Z) / dir.Z;
        if (!float.IsFinite(t))
        {
            return false;
        }

        Vector3 hit = rayOrigin + (dir * t);
        if (hasCamFwd ? Vector3.Dot(hit - camPos, camFwd) <= 0f : t < 0f)
        {
            return false;
        }

        // Refine elevation against live terrain heightmap when available (up to 2 iterations).
        if (_bridge.TryGetTerrainHeight(hit.X, hit.Y, isGridCoords: false, out float terrainZ) && float.IsFinite(terrainZ))
        {
            float t2 = (terrainZ - rayOrigin.Z) / dir.Z;
            if (float.IsFinite(t2))
            {
                Vector3 candidate = rayOrigin + (dir * t2);
                if (hasCamFwd ? Vector3.Dot(candidate - camPos, camFwd) > 0f : t2 >= 0f)
                {
                    hit = candidate;
                    if (_bridge.TryGetTerrainHeight(hit.X, hit.Y, isGridCoords: false, out float refinedZ) && float.IsFinite(refinedZ))
                    {
                        hit.Z = refinedZ;
                    }
                }
            }
        }

        worldPosition = new WorldPosition3D(hit.X, hit.Y, hit.Z);
        gridX = (int)MathF.Round(hit.X / WorldUnitsPerGridCell);
        gridY = (int)MathF.Round(hit.Y / WorldUnitsPerGridCell);
        return true;
    }

    /// <inheritdoc/>
    public void SetZoomOverride(float? zoomOverride) => SetZoomOverrideForOwner(HostOwnerKey, zoomOverride);

    internal void SetZoomOverrideForOwner(string ownerId, float? zoomOverride)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerId);
        float valueToApply;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _overrideStack.RemoveAll(e => string.Equals(e.OwnerId, ownerId, StringComparison.OrdinalIgnoreCase));
            if (zoomOverride is float z && !float.IsNaN(z) && !float.IsInfinity(z) && z >= 0f)
            {
                _overrideStack.Add((ownerId, z));
            }

            valueToApply = _overrideStack.Count > 0 ? _overrideStack[^1].Zoom : StockZoomOverride;
        }

        _bridge.SetCameraZoomOverride(valueToApply);
    }

    internal void ClearZoomOverrideForOwner(string ownerId)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            return;
        }

        float valueToApply;
        bool hadEntry;
        lock (_gate)
        {
            int removed = _overrideStack.RemoveAll(e => string.Equals(e.OwnerId, ownerId, StringComparison.OrdinalIgnoreCase));
            hadEntry = removed > 0;
            valueToApply = _overrideStack.Count > 0 ? _overrideStack[^1].Zoom : StockZoomOverride;
        }

        if (hadEntry)
        {
            _bridge.SetCameraZoomOverride(valueToApply);
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        bool hadAnyZoom;
        bool hadAnyCameraOverrides;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            hadAnyZoom = _overrideStack.Count > 0;
            hadAnyCameraOverrides = _cameraOverridesStack.Count > 0;
            _overrideStack.Clear();
            _cameraOverridesStack.Clear();
        }

        if (hadAnyZoom)
        {
            try
            {
                _bridge.SetCameraZoomOverride(StockZoomOverride);
            }
            catch
            {
                // Ignore teardown errors if the native bridge is already shutting down.
            }
        }

        if (hadAnyCameraOverrides)
        {
            try
            {
                _bridge.SetCameraOverrides(null);
            }
            catch
            {
            }
        }
    }
}
