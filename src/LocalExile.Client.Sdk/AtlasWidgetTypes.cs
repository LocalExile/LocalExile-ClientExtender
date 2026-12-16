namespace LocalExile.Client.Sdk;

/// <summary>Kind of custom widget rendered in the central Atlas of Worlds boss-tracker area.</summary>
public enum AtlasWidgetKind : uint
{
    /// <summary>Custom central Atlas beacon/boss tracker button with progress counter and active glow state.</summary>
    Beacon = 1,

    /// <summary>Custom central Atlas centered counter plaque with hover-only tooltip.</summary>
    Counter = 2,
}

/// <summary>Configuration for registering or updating a custom Central Atlas beacon widget.</summary>
/// <param name="Title">Short fallback title shown when <paramref name="MaxProgress"/> is 0.</param>
/// <param name="Tooltip">Default hover tooltip text.</param>
/// <param name="ActiveTooltip">Optional hover tooltip text shown when <paramref name="IsActive"/> is <see langword="true"/>.</param>
/// <param name="Progress">Current progress numerator (&gt;= 0).</param>
/// <param name="MaxProgress">Progress denominator (&gt;= 0). When &gt; 0, renders <c>Progress/MaxProgress</c>.</param>
/// <param name="IsActive">Whether the beacon's active glow state is enabled.</param>
/// <param name="OffsetX">Horizontal offset in UI units relative to Maven's central tracker.</param>
/// <param name="OffsetY">Vertical offset in UI units relative to Maven's central tracker.</param>
/// <param name="OnClick">Optional callback invoked when the player clicks the beacon.</param>
public sealed record AtlasBeaconOptions(
    string Title,
    string Tooltip,
    string? ActiveTooltip = null,
    int Progress = 0,
    int MaxProgress = 10,
    bool IsActive = false,
    float OffsetX = 0f,
    float OffsetY = 0f,
    Action? OnClick = null);

/// <summary>Configuration for registering or updating a custom Central Atlas counter plaque widget.</summary>
/// <param name="Text">Centered plaque text (for example <c>"4/12"</c> or <c>"Tier 16"</c>).</param>
/// <param name="Tooltip">Optional hover-only tooltip text.</param>
/// <param name="OffsetX">Horizontal offset in UI units relative to Maven's central tracker.</param>
/// <param name="OffsetY">Vertical offset in UI units relative to Maven's central tracker.</param>
/// <param name="OnClick">Optional callback invoked when the player clicks the plaque.</param>
public sealed record AtlasCounterOptions(
    string Text,
    string? Tooltip = null,
    float OffsetX = 0f,
    float OffsetY = 0f,
    Action? OnClick = null);

/// <summary>Live handle to a registered Central Atlas widget (beacon or counter plaque).</summary>
public interface IAtlasWidgetHandle : IDisposable
{
    /// <summary>Native widget identifier assigned by the host, or <c>0</c> if unavailable/unregistered.</summary>
    uint WidgetId { get; }

    /// <summary>Widget kind (<see cref="AtlasWidgetKind.Beacon"/> or <see cref="AtlasWidgetKind.Counter"/>).</summary>
    AtlasWidgetKind Kind { get; }

    /// <summary><see langword="true"/> while the widget remains registered with the host.</summary>
    bool IsRegistered { get; }

    /// <summary>Updates a registered beacon widget's progress, active state, offset, text, and click handler.</summary>
    void UpdateBeacon(AtlasBeaconOptions options);

    /// <summary>Updates a registered counter plaque's text, tooltip, offset, and click handler.</summary>
    void UpdateCounter(AtlasCounterOptions options);

    /// <summary>Unregisters and hides the widget from the Atlas screen. Idempotent.</summary>
    void Unregister();
}

/// <summary>
/// Service for registering custom Central Atlas beacons and counter plaques alongside the stock
/// primordial boss trackers. Zero widgets are registered by default.
/// </summary>
public interface IAtlasWidgetService
{
    /// <summary><see langword="true"/> when the host bridge supports Central Atlas widgets.</summary>
    bool IsAvailable { get; }

    /// <summary>Registers a custom Central Atlas beacon widget and returns a handle to update or remove it.</summary>
    IAtlasWidgetHandle RegisterBeacon(AtlasBeaconOptions options);

    /// <summary>Registers a custom Central Atlas counter plaque widget and returns a handle to update or remove it.</summary>
    IAtlasWidgetHandle RegisterCounter(AtlasCounterOptions options);
}

/// <summary>No-op fallback implementation of <see cref="IAtlasWidgetService"/>.</summary>
public sealed class NullAtlasWidgetService : IAtlasWidgetService
{
    /// <summary>Singleton instance.</summary>
    public static readonly NullAtlasWidgetService Instance = new();

    private NullAtlasWidgetService() { }

    /// <inheritdoc />
    public bool IsAvailable => false;

    /// <inheritdoc />
    public IAtlasWidgetHandle RegisterBeacon(AtlasBeaconOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new NullAtlasWidgetHandle(AtlasWidgetKind.Beacon);
    }

    /// <inheritdoc />
    public IAtlasWidgetHandle RegisterCounter(AtlasCounterOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new NullAtlasWidgetHandle(AtlasWidgetKind.Counter);
    }

    private sealed class NullAtlasWidgetHandle(AtlasWidgetKind kind) : IAtlasWidgetHandle
    {
        public uint WidgetId => 0;
        public AtlasWidgetKind Kind { get; } = kind;
        public bool IsRegistered => false;
        public void UpdateBeacon(AtlasBeaconOptions options)
        {
            if (Kind != AtlasWidgetKind.Beacon)
            {
                throw new InvalidOperationException("Cannot call UpdateBeacon on a Counter widget handle.");
            }

            ArgumentNullException.ThrowIfNull(options);
        }

        public void UpdateCounter(AtlasCounterOptions options)
        {
            if (Kind != AtlasWidgetKind.Counter)
            {
                throw new InvalidOperationException("Cannot call UpdateCounter on a Beacon widget handle.");
            }

            ArgumentNullException.ThrowIfNull(options);
        }
        public void Unregister() { }
        public void Dispose() { }
    }
}
