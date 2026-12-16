using System.Collections.Concurrent;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk;

namespace LocalExile.Client.Host.Services;

/// <summary>
/// Managed <see cref="IAtlasWidgetService"/> bridging mod-registered Central Atlas beacons and
/// counter plaques to <see cref="INativeBridge"/>. Zero widgets are registered by default.
/// </summary>
public sealed class AtlasWidgetService : IAtlasWidgetService, IDisposable
{
    private readonly INativeBridge _bridge;
    private readonly Action<string, string, string>? _log;
    private readonly object _lifecycleLock = new();
    private readonly ConcurrentDictionary<uint, Action?> _clickHandlers = new();
    private readonly IDisposable _clickSubscription;
    private int _disposed;

    /// <summary>Creates a new <see cref="AtlasWidgetService"/> backed by <paramref name="bridge"/>.</summary>
    public AtlasWidgetService(INativeBridge bridge, Action<string, string, string>? log = null)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        _log = log;
        _clickSubscription = _bridge.RegisterAtlasWidgetClickCallback(DispatchClick);
    }

    /// <inheritdoc />
    public bool IsAvailable => Volatile.Read(ref _disposed) == 0 && _bridge.SupportsAtlasWidgets;

    /// <inheritdoc />
    public IAtlasWidgetHandle RegisterBeacon(AtlasBeaconOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ValidateFiniteOffsets(options.OffsetX, options.OffsetY);
        lock (_lifecycleLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || !_bridge.SupportsAtlasWidgets)
            {
                return NullAtlasWidgetService.Instance.RegisterBeacon(options);
            }

            uint id = _bridge.RegisterAtlasWidget(
                AtlasWidgetKind.Beacon,
                title: options.Title ?? string.Empty,
                text: null,
                tooltip: options.Tooltip ?? string.Empty,
                activeTooltip: options.ActiveTooltip,
                progress: Math.Max(0, options.Progress),
                maxProgress: Math.Max(0, options.MaxProgress),
                isActive: options.IsActive,
                offsetX: options.OffsetX,
                offsetY: options.OffsetY);

            if (id == 0)
            {
                return NullAtlasWidgetService.Instance.RegisterBeacon(options);
            }

            _clickHandlers[id] = options.OnClick;
            return new AtlasWidgetHandle(this, id, AtlasWidgetKind.Beacon);
        }
    }

    /// <inheritdoc />
    public IAtlasWidgetHandle RegisterCounter(AtlasCounterOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ValidateFiniteOffsets(options.OffsetX, options.OffsetY);
        lock (_lifecycleLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || !_bridge.SupportsAtlasWidgets)
            {
                return NullAtlasWidgetService.Instance.RegisterCounter(options);
            }

            uint id = _bridge.RegisterAtlasWidget(
                AtlasWidgetKind.Counter,
                title: null,
                text: options.Text ?? string.Empty,
                tooltip: options.Tooltip,
                activeTooltip: null,
                progress: 0,
                maxProgress: 0,
                isActive: false,
                offsetX: options.OffsetX,
                offsetY: options.OffsetY);

            if (id == 0)
            {
                return NullAtlasWidgetService.Instance.RegisterCounter(options);
            }

            _clickHandlers[id] = options.OnClick;
            return new AtlasWidgetHandle(this, id, AtlasWidgetKind.Counter);
        }
    }

    internal bool UpdateBeaconInternal(uint widgetId, AtlasBeaconOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ValidateFiniteOffsets(options.OffsetX, options.OffsetY);
        if (widgetId == 0)
        {
            return false;
        }

        lock (_lifecycleLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || !_clickHandlers.ContainsKey(widgetId))
            {
                return false;
            }

            bool ok = _bridge.UpdateAtlasWidget(
                widgetId,
                AtlasWidgetKind.Beacon,
                title: options.Title ?? string.Empty,
                text: null,
                tooltip: options.Tooltip ?? string.Empty,
                activeTooltip: options.ActiveTooltip,
                progress: Math.Max(0, options.Progress),
                maxProgress: Math.Max(0, options.MaxProgress),
                isActive: options.IsActive,
                offsetX: options.OffsetX,
                offsetY: options.OffsetY);
            if (ok)
            {
                _clickHandlers[widgetId] = options.OnClick;
            }

            return ok;
        }
    }

    internal bool UpdateCounterInternal(uint widgetId, AtlasCounterOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ValidateFiniteOffsets(options.OffsetX, options.OffsetY);
        if (widgetId == 0)
        {
            return false;
        }

        lock (_lifecycleLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || !_clickHandlers.ContainsKey(widgetId))
            {
                return false;
            }

            bool ok = _bridge.UpdateAtlasWidget(
                widgetId,
                AtlasWidgetKind.Counter,
                title: null,
                text: options.Text ?? string.Empty,
                tooltip: options.Tooltip,
                activeTooltip: null,
                progress: 0,
                maxProgress: 0,
                isActive: false,
                offsetX: options.OffsetX,
                offsetY: options.OffsetY);
            if (ok)
            {
                _clickHandlers[widgetId] = options.OnClick;
            }

            return ok;
        }
    }

    internal void UnregisterInternal(uint widgetId)
    {
        if (widgetId == 0)
        {
            return;
        }

        lock (_lifecycleLock)
        {
            _clickHandlers.TryRemove(widgetId, out _);
            _bridge.UnregisterAtlasWidget(widgetId);
        }
    }

    private void DispatchClick(uint widgetId)
    {
        if (!_clickHandlers.TryGetValue(widgetId, out Action? handler) || handler is null)
        {
            return;
        }

        try
        {
            handler();
        }
        catch (Exception ex)
        {
            _log?.Invoke("ERROR", "AtlasWidgets", $"Atlas widget {widgetId} click callback threw: {ex.Message}");
        }
    }

    private const float MaxAbsOffset = 10_000f;

    private static void ValidateFiniteOffsets(float offsetX, float offsetY)
    {
        if (!float.IsFinite(offsetX) || MathF.Abs(offsetX) > MaxAbsOffset)
        {
            throw new ArgumentOutOfRangeException(nameof(offsetX), $"OffsetX must be finite and within [-{MaxAbsOffset}, {MaxAbsOffset}].");
        }

        if (!float.IsFinite(offsetY) || MathF.Abs(offsetY) > MaxAbsOffset)
        {
            throw new ArgumentOutOfRangeException(nameof(offsetY), $"OffsetY must be finite and within [-{MaxAbsOffset}, {MaxAbsOffset}].");
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_lifecycleLock)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _clickHandlers.Clear();
            _clickSubscription.Dispose();
            _bridge.ClearAtlasWidgets();
        }
    }

    private sealed class AtlasWidgetHandle(AtlasWidgetService owner, uint widgetId, AtlasWidgetKind kind) : IAtlasWidgetHandle
    {
        private int _unregistered;

        public uint WidgetId => Volatile.Read(ref _unregistered) == 0 ? widgetId : 0;
        public AtlasWidgetKind Kind { get; } = kind;
        public bool IsRegistered => Volatile.Read(ref _unregistered) == 0 && owner.IsAvailable;

        public void UpdateBeacon(AtlasBeaconOptions options)
        {
            if (Kind != AtlasWidgetKind.Beacon)
            {
                throw new InvalidOperationException("Cannot call UpdateBeacon on a Counter widget handle.");
            }

            if (Volatile.Read(ref _unregistered) == 0)
            {
                owner.UpdateBeaconInternal(widgetId, options);
            }
        }

        public void UpdateCounter(AtlasCounterOptions options)
        {
            if (Kind != AtlasWidgetKind.Counter)
            {
                throw new InvalidOperationException("Cannot call UpdateCounter on a Beacon widget handle.");
            }

            if (Volatile.Read(ref _unregistered) == 0)
            {
                owner.UpdateCounterInternal(widgetId, options);
            }
        }

        public void Unregister()
        {
            if (Interlocked.Exchange(ref _unregistered, 1) == 0)
            {
                owner.UnregisterInternal(widgetId);
            }
        }

        public void Dispose() => Unregister();
    }
}
