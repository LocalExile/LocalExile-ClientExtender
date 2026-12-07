using System.Collections.Concurrent;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Sdk.Protocol;

namespace LocalExile.Client.ServerBridge;

/// <summary>
/// Discriminator identifying the declarative Dear ImGui / ImPlot widget rendered inside a server-pushed overlay tab.
/// </summary>
public enum ServerOverlayElementKind
{
    /// <summary>Plain unformatted text line.</summary>
    Text = 0,

    /// <summary>Colored text line using <see cref="ServerOverlayElement.ColorAbgr"/>.</summary>
    TextColored = 1,

    /// <summary>Word-wrapped text block with optional color.</summary>
    TextWrapped = 2,

    /// <summary>Secondary muted text line.</summary>
    TextDisabled = 3,

    /// <summary>Bulleted text item.</summary>
    BulletText = 4,

    /// <summary>Horizontal divider line.</summary>
    Separator = 5,

    /// <summary>Labeled horizontal section divider.</summary>
    SeparatorText = 6,

    /// <summary>Vertical spacing gap.</summary>
    Spacing = 7,

    /// <summary>Places the following widget on the same horizontal line.</summary>
    SameLine = 8,

    /// <summary>Progress bar (<see cref="ServerOverlayElement.FloatValue"/> in <c>0..1</c>).</summary>
    ProgressBar = 9,

    /// <summary>Compact rounded badge chip.</summary>
    BadgeChip = 10,

    /// <summary>Interactive push button emitting <c>"Clicked"</c> widget events.</summary>
    Button = 11,

    /// <summary>Compact inline button emitting <c>"Clicked"</c> widget events.</summary>
    SmallButton = 12,

    /// <summary>Interactive checkbox emitting <c>"Changed"</c> widget events with <c>BoolValue</c>.</summary>
    Checkbox = 13,

    /// <summary>Interactive float slider emitting <c>"Changed"</c> widget events with <c>FloatValue</c>.</summary>
    SliderFloat = 14,

    /// <summary>Interactive integer slider emitting <c>"Changed"</c> widget events with <c>IntValue</c>.</summary>
    SliderInt = 15,

    /// <summary>Interactive UTF-8 text box emitting <c>"Changed"</c> or <c>"Submitted"</c> widget events.</summary>
    InputText = 16,

    /// <summary>Interactive dropdown combo box emitting <c>"Selected"</c> widget events with <c>IntValue</c>.</summary>
    Combo = 17,

    /// <summary>Interactive selectable row emitting <c>"Clicked"</c> widget events.</summary>
    Selectable = 18,

    /// <summary>Collapsible section header containing nested <see cref="ServerOverlayElement.Children"/>.</summary>
    CollapsingHeader = 19,

    /// <summary>Horizontal/vertical layout group containing nested <see cref="ServerOverlayElement.Children"/>.</summary>
    Group = 20,

    /// <summary>Structured ImGui table described by <see cref="ServerOverlayElement.Table"/>.</summary>
    Table = 21,

    /// <summary>Interactive ImPlot chart described by <see cref="ServerOverlayElement.Plot"/>.</summary>
    Plot = 22,

    /// <summary>Clipped DrawList canvas described by <see cref="ServerOverlayElement.Canvas"/>.</summary>
    Canvas = 23,
}

/// <summary>Series plot kind rendered inside a declarative <see cref="ServerOverlayPlotData"/>.</summary>
public enum ServerOverlayPlotSeriesKind
{
    /// <summary>Line series (uniformly spaced <c>Values</c> or paired <c>Xs</c>/<c>Ys</c>).</summary>
    Line = 0,

    /// <summary>Vertical bar series.</summary>
    Bars = 1,

    /// <summary>Scatter point series.</summary>
    Scatter = 2,

    /// <summary>Horizontal threshold reference line at <see cref="ServerOverlayPlotSeries.YValue"/>.</summary>
    HorizontalLine = 3,
}

/// <summary>2D draw primitive kind rendered inside a declarative <see cref="ServerOverlayCanvasData"/>.</summary>
public enum ServerOverlayDrawPrimitiveKind
{
    /// <summary>Line segment from <c>(X0, Y0)</c> to <c>(X1, Y1)</c>.</summary>
    Line = 0,

    /// <summary>Axis-aligned rectangle between <c>(X0, Y0)</c> and <c>(X1, Y1)</c>.</summary>
    Rect = 1,

    /// <summary>Circle centered at <c>(X0, Y0)</c> with radius <c>Radius</c>.</summary>
    Circle = 2,

    /// <summary>Triangle through <c>(X0, Y0)</c>, <c>(X1, Y1)</c>, and <c>(X2, Y2)</c>.</summary>
    Triangle = 3,

    /// <summary>Text string anchored at <c>(X0, Y0)</c>.</summary>
    Text = 4,

    /// <summary>Multi-segment polyline connecting <see cref="ServerOverlayDrawPrimitive.Points"/>.</summary>
    Polyline = 5,
}

/// <summary>Structured table specification for a declarative remote overlay element.</summary>
/// <param name="Id">ImGui table identifier.</param>
/// <param name="Columns">Ordered column header captions.</param>
/// <param name="Rows">Ordered rows of cell display strings.</param>
/// <param name="Flags">Optional ImGui table flags (defaults to <see cref="OverlayTableFlags.DataTable"/>).</param>
public sealed record ServerOverlayTableData(
    string Id,
    IReadOnlyList<string> Columns,
    IReadOnlyList<IReadOnlyList<string>> Rows,
    OverlayTableFlags Flags = OverlayTableFlags.DataTable);

/// <summary>Single data series inside a declarative remote ImPlot chart.</summary>
/// <param name="Kind">Plot series kind.</param>
/// <param name="Label">Legend label.</param>
/// <param name="ColorAbgr">Packed ABGR color (<see cref="OverlayColors.Rgba"/>).</param>
/// <param name="Values">Evenly spaced Y values (for <see cref="ServerOverlayPlotSeriesKind.Line"/> / <see cref="ServerOverlayPlotSeriesKind.Bars"/>).</param>
/// <param name="Xs">Optional explicit X coordinates paired with <paramref name="Ys"/>.</param>
/// <param name="Ys">Optional explicit Y coordinates paired with <paramref name="Xs"/>.</param>
/// <param name="Shaded">Whether to draw shaded fill beneath a line series.</param>
/// <param name="XStart">Starting X coordinate when using <paramref name="Values"/>.</param>
/// <param name="XStep">Step increment between samples when using <paramref name="Values"/>.</param>
/// <param name="YValue">Constant Y threshold when <paramref name="Kind"/> is <see cref="ServerOverlayPlotSeriesKind.HorizontalLine"/>.</param>
public sealed record ServerOverlayPlotSeries(
    ServerOverlayPlotSeriesKind Kind,
    string Label,
    uint ColorAbgr,
    IReadOnlyList<float>? Values = null,
    IReadOnlyList<float>? Xs = null,
    IReadOnlyList<float>? Ys = null,
    bool Shaded = false,
    float XStart = 0f,
    float XStep = 1f,
    double YValue = 0.0);

/// <summary>Declarative ImPlot chart descriptor rendered in a remote overlay tab.</summary>
/// <param name="Title">Chart title.</param>
/// <param name="Series">Ordered plotted series.</param>
/// <param name="Width">Chart width in pixels (<c>-1</c> fills available width).</param>
/// <param name="Height">Chart height in pixels.</param>
/// <param name="XLabel">Optional X-axis caption.</param>
/// <param name="YLabel">Optional Y-axis caption.</param>
/// <param name="AutoFit">Whether axes auto-fit data each frame.</param>
/// <param name="YMin">Minimum Y-axis bound when <paramref name="AutoFit"/> is <c>false</c>.</param>
/// <param name="YMax">Maximum Y-axis bound when <paramref name="AutoFit"/> is <c>false</c>.</param>
public sealed record ServerOverlayPlotData(
    string Title,
    IReadOnlyList<ServerOverlayPlotSeries> Series,
    float Width = -1f,
    float Height = 160f,
    string? XLabel = null,
    string? YLabel = null,
    bool AutoFit = true,
    double YMin = 0.0,
    double YMax = 0.0);

/// <summary>2D coordinate pair used in polyline canvas draw primitives.</summary>
/// <param name="X">Canvas-local X coordinate.</param>
/// <param name="Y">Canvas-local Y coordinate.</param>
public readonly record struct ServerOverlayPoint2D(float X, float Y);

/// <summary>Single 2D vector draw primitive rendered inside a declarative remote canvas.</summary>
public sealed record ServerOverlayDrawPrimitive(
    ServerOverlayDrawPrimitiveKind Kind,
    float X0 = 0f,
    float Y0 = 0f,
    float X1 = 0f,
    float Y1 = 0f,
    float X2 = 0f,
    float Y2 = 0f,
    float Radius = 0f,
    uint ColorAbgr = 0xFFFFFFFFu,
    bool Filled = false,
    float Thickness = 1f,
    string? Text = null,
    IReadOnlyList<ServerOverlayPoint2D>? Points = null);

/// <summary>Declarative DrawList canvas descriptor rendered in a remote overlay tab.</summary>
/// <param name="Id">ImGui canvas identifier.</param>
/// <param name="Width">Canvas width in pixels.</param>
/// <param name="Height">Canvas height in pixels.</param>
/// <param name="BackgroundAbgr">Packed ABGR backdrop color.</param>
/// <param name="Primitives">Ordered 2D draw primitives.</param>
public sealed record ServerOverlayCanvasData(
    string Id,
    float Width,
    float Height,
    uint BackgroundAbgr,
    IReadOnlyList<ServerOverlayDrawPrimitive> Primitives);

/// <summary>
/// Flat, non-polymorphic, collectible-ALC-safe declarative ImGui/ImPlot element node pushed by a server mod
/// into a client Mod-Tab Hub tab.
/// </summary>
public sealed record ServerOverlayElement(
    ServerOverlayElementKind Kind,
    string? Id = null,
    string? Label = null,
    string? Text = null,
    uint? ColorAbgr = null,
    uint? BackgroundAbgr = null,
    float Width = 0f,
    float Height = 0f,
    bool BoolValue = false,
    int IntValue = 0,
    float FloatValue = 0f,
    float MinFloat = 0f,
    float MaxFloat = 1f,
    int MinInt = 0,
    int MaxInt = 100,
    IReadOnlyList<string>? Items = null,
    ServerOverlayTableData? Table = null,
    ServerOverlayPlotData? Plot = null,
    ServerOverlayCanvasData? Canvas = null,
    IReadOnlyList<ServerOverlayElement>? Children = null)
{
    /// <summary>Creates a plain text element.</summary>
    public static ServerOverlayElement CreateText(string text) =>
        new(ServerOverlayElementKind.Text, Text: text);

    /// <summary>Creates a colored text element.</summary>
    public static ServerOverlayElement CreateTextColored(uint abgr, string text) =>
        new(ServerOverlayElementKind.TextColored, Text: text, ColorAbgr: abgr);

    /// <summary>Creates a labeled section separator.</summary>
    public static ServerOverlayElement CreateSeparatorText(string label) =>
        new(ServerOverlayElementKind.SeparatorText, Label: label);

    /// <summary>Creates a rounded status badge chip.</summary>
    public static ServerOverlayElement CreateBadge(string label, uint backgroundAbgr, uint foregroundAbgr) =>
        new(ServerOverlayElementKind.BadgeChip, Label: label, ColorAbgr: foregroundAbgr, BackgroundAbgr: backgroundAbgr);

    /// <summary>Creates a progress bar element (<paramref name="fraction"/> in <c>0..1</c>).</summary>
    public static ServerOverlayElement CreateProgressBar(float fraction, string? overlayText = null, float width = -1f, float height = 0f) =>
        new(ServerOverlayElementKind.ProgressBar, Text: overlayText, FloatValue: fraction, Width: width, Height: height);

    /// <summary>Creates an interactive push button.</summary>
    public static ServerOverlayElement CreateButton(string id, string label, float width = 0f, float height = 0f) =>
        new(ServerOverlayElementKind.Button, Id: id, Label: label, Width: width, Height: height);

    /// <summary>Creates an interactive checkbox.</summary>
    public static ServerOverlayElement CreateCheckbox(string id, string label, bool isChecked) =>
        new(ServerOverlayElementKind.Checkbox, Id: id, Label: label, BoolValue: isChecked);

    /// <summary>Creates an interactive float slider.</summary>
    public static ServerOverlayElement CreateSliderFloat(string id, string label, float value, float min, float max) =>
        new(ServerOverlayElementKind.SliderFloat, Id: id, Label: label, FloatValue: value, MinFloat: min, MaxFloat: max);

    /// <summary>Creates an interactive integer slider.</summary>
    public static ServerOverlayElement CreateSliderInt(string id, string label, int value, int min, int max) =>
        new(ServerOverlayElementKind.SliderInt, Id: id, Label: label, IntValue: value, MinInt: min, MaxInt: max);

    /// <summary>Creates an interactive text input box.</summary>
    public static ServerOverlayElement CreateInputText(string id, string label, string value, string? hint = null) =>
        new(ServerOverlayElementKind.InputText, Id: id, Label: label, Text: value, Items: hint is null ? null : [hint]);

    /// <summary>Creates an interactive dropdown combo box.</summary>
    public static ServerOverlayElement CreateCombo(string id, string label, int selectedIndex, IReadOnlyList<string> items) =>
        new(ServerOverlayElementKind.Combo, Id: id, Label: label, IntValue: selectedIndex, Items: items);

    /// <summary>Creates a structured ImGui data table.</summary>
    public static ServerOverlayElement CreateTable(ServerOverlayTableData table) =>
        new(ServerOverlayElementKind.Table, Id: table.Id, Table: table);

    /// <summary>Creates an ImPlot chart element.</summary>
    public static ServerOverlayElement CreatePlot(ServerOverlayPlotData plot) =>
        new(ServerOverlayElementKind.Plot, Label: plot.Title, Plot: plot);

    /// <summary>Creates a 2D DrawList canvas element.</summary>
    public static ServerOverlayElement CreateCanvas(ServerOverlayCanvasData canvas) =>
        new(ServerOverlayElementKind.Canvas, Id: canvas.Id, Canvas: canvas);
}

/// <summary>
/// Descriptor and initial declarative widget tree for registering a server-owned Dear ImGui tab
/// inside the client Mod-Tab Hub via <see cref="IClientOverlaySession.RegisterOverlayTabAsync"/>.
/// </summary>
/// <param name="Id">Unique tab identifier.</param>
/// <param name="Label">Display label shown in the Mod-Tab Hub sidebar.</param>
/// <param name="Group">Sidebar group heading (defaults to <c>"MODS"</c>).</param>
/// <param name="Order">Sort priority within <paramref name="Group"/>.</param>
/// <param name="Summary">Optional short subtitle/summary.</param>
/// <param name="Elements">Initial declarative widget/table/plot/canvas tree rendered inside the tab.</param>
public sealed record ServerOverlayTab(
    string Id,
    string Label,
    string Group = "MODS",
    int Order = 100,
    string? Summary = null,
    IReadOnlyList<ServerOverlayElement>? Elements = null);

/// <summary>
/// Event payload emitted by the client when a user interacts with a declarative widget inside a server-registered overlay tab.
/// </summary>
/// <param name="TabId">Owning overlay tab identifier.</param>
/// <param name="ElementId">Widget element identifier.</param>
/// <param name="EventKind">Interaction kind (for example <c>"Clicked"</c>, <c>"Changed"</c>, <c>"Submitted"</c>, <c>"Selected"</c>).</param>
/// <param name="BoolValue">Optional boolean value (for checkboxes).</param>
/// <param name="IntValue">Optional integer value (for sliders, combos).</param>
/// <param name="FloatValue">Optional float value (for float sliders).</param>
/// <param name="StringValue">Optional string value (for text inputs).</param>
public sealed record ClientOverlayWidgetEvent(
    string TabId,
    string ElementId,
    string EventKind,
    bool? BoolValue = null,
    int? IntValue = null,
    float? FloatValue = null,
    string? StringValue = null);

/// <summary>
/// Result of capturing a client backbuffer screenshot over Tier 1 ServerBridge.
/// Large PNG payloads transparently traverse <c>NMCK</c> multi-frame chunking.
/// </summary>
/// <param name="Succeeded"><c>true</c> if a PNG frame was captured.</param>
/// <param name="PngBytes">Encoded PNG image bytes when <paramref name="Succeeded"/> is <c>true</c>; otherwise <c>null</c>.</param>
/// <param name="Error">Optional diagnostic error message when capture failed or timed out.</param>
public sealed record ClientScreenshotResult(
    bool Succeeded,
    byte[]? PngBytes = null,
    string? Error = null);

/// <summary>
/// Result of invoking a named client playtest control action registered via <see cref="IOverlayService.RegisterControlAction(string, Func{string?, string})"/>.
/// </summary>
/// <param name="Found"><c>true</c> if the named control action existed on the client.</param>
/// <param name="ResponseJson">JSON string returned by the control action handler.</param>
/// <param name="Error">Optional error message if invocation failed.</param>
public sealed record ClientControlActionResult(
    bool Found,
    string ResponseJson = "",
    string? Error = null);

/// <summary>
/// Ergonomic handle representing a server-registered declarative Dear ImGui tab in the client Mod-Tab Hub.
/// Disposing unregisters the tab from the client and releases bound widget event subscriptions.
/// </summary>
public sealed class ServerOverlayTabHandle : IAsyncDisposable
{
    private readonly IClientOverlaySession _overlay;
    private readonly List<IDisposable> _boundSubscriptions = [];
    private readonly Lock _gate = new();
    private int _removed;

    /// <summary>Unique overlay tab identifier.</summary>
    public string TabId { get; }

    /// <summary>Sidebar display label.</summary>
    public string Label { get; }

    /// <summary>Whether this tab is still registered.</summary>
    public bool IsRegistered => Volatile.Read(ref _removed) == 0;

    internal ServerOverlayTabHandle(IClientOverlaySession overlay, string tabId, string label)
    {
        _overlay = overlay;
        TabId = tabId;
        Label = label;
    }

    /// <summary>Replaces the declarative widget tree rendered inside this tab.</summary>
    public Task UpdateContentAsync(IReadOnlyList<ServerOverlayElement> elements, CancellationToken cancellationToken = default) =>
        _overlay.UpdateOverlayTabContentAsync(TabId, elements, cancellationToken);

    /// <summary>Subscribes synchronously to interaction events from <paramref name="elementId"/> inside this tab.</summary>
    public async Task<IDisposable> OnWidgetEventAsync(
        string elementId,
        Action<IClientSession, ClientOverlayWidgetEvent> handler,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        if (!IsRegistered)
        {
            return ClientBridgeHost.NoOpDisposable.Instance;
        }

        return TrackSubscription(await _overlay.OnOverlayWidgetEventAsync(TabId, elementId, handler, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Subscribes asynchronously to interaction events from <paramref name="elementId"/> inside this tab.</summary>
    public async Task<IDisposable> OnWidgetEventAsync(
        string elementId,
        Func<IClientSession, ClientOverlayWidgetEvent, CancellationToken, Task> handler,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        if (!IsRegistered)
        {
            return ClientBridgeHost.NoOpDisposable.Instance;
        }

        return TrackSubscription(await _overlay.OnOverlayWidgetEventAsync(TabId, elementId, handler, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Unregisters this overlay tab from the client host and disposes bound subscriptions.</summary>
    public async Task UnregisterAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _removed, 1) != 0)
        {
            return;
        }

        DisposeSubscriptions();
        await _overlay.UnregisterOverlayTabAsync(TabId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync() => await UnregisterAsync(CancellationToken.None).ConfigureAwait(false);

    internal void MarkRemovedLocally()
    {
        if (Interlocked.Exchange(ref _removed, 1) != 0)
        {
            return;
        }

        DisposeSubscriptions();
    }

    private IDisposable TrackSubscription(IDisposable inner)
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _removed) != 0)
            {
                inner.Dispose();
                return ClientBridgeHost.NoOpDisposable.Instance;
            }

            _boundSubscriptions.Add(inner);
        }

        return new ClientBridgeHost.Subscription(() =>
        {
            lock (_gate)
            {
                _boundSubscriptions.Remove(inner);
            }

            inner.Dispose();
        });
    }

    private void DisposeSubscriptions()
    {
        IDisposable[] subs;
        lock (_gate)
        {
            subs = [.. _boundSubscriptions];
            _boundSubscriptions.Clear();
        }

        foreach (IDisposable sub in subs)
        {
            sub.Dispose();
        }
    }
}

/// <summary>
/// Tier 1 <c>ServerBridge 1.6.0</c> Overlay session surface allowing server-only mods to drive
/// the client's Dear ImGui + ImPlot Mod-Tab Hub (declarative tabs, widgets, tables, plots, canvases),
/// toggle overlay visibility, inspect overlay telemetry, capture backbuffer PNG screenshots,
/// read unified host logs, and invoke loopback control actions.
/// </summary>
public interface IClientOverlaySession
{
    /// <summary>Registers (or replaces) a declarative remote Dear ImGui tab in the client Mod-Tab Hub.</summary>
    Task<ServerOverlayTabHandle> RegisterOverlayTabAsync(
        ServerOverlayTab tab,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Overlay Tier 1 session is not implemented by this IClientSession.");

    /// <summary>Updates the declarative widget/table/plot/canvas tree of a previously registered remote overlay tab.</summary>
    Task UpdateOverlayTabContentAsync(
        string tabId,
        IReadOnlyList<ServerOverlayElement> elements,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>Unregisters a previously registered remote overlay tab from the client Mod-Tab Hub.</summary>
    Task UnregisterOverlayTabAsync(
        string tabId,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>Subscribes synchronously to interactive widget events from a remote overlay tab (pass <c>"*"</c> for all elements).</summary>
    Task<IDisposable> OnOverlayWidgetEventAsync(
        string tabId,
        string elementId,
        Action<IClientSession, ClientOverlayWidgetEvent> handler,
        CancellationToken cancellationToken = default) => Task.FromResult<IDisposable>(ClientBridgeHost.NoOpDisposable.Instance);

    /// <summary>Subscribes asynchronously to interactive widget events from a remote overlay tab.</summary>
    Task<IDisposable> OnOverlayWidgetEventAsync(
        string tabId,
        string elementId,
        Func<IClientSession, ClientOverlayWidgetEvent, Task> handler,
        CancellationToken cancellationToken = default) => Task.FromResult<IDisposable>(ClientBridgeHost.NoOpDisposable.Instance);

    /// <summary>Subscribes asynchronously with cancellation support to interactive widget events from a remote overlay tab.</summary>
    Task<IDisposable> OnOverlayWidgetEventAsync(
        string tabId,
        string elementId,
        Func<IClientSession, ClientOverlayWidgetEvent, CancellationToken, Task> handler,
        CancellationToken cancellationToken = default) => Task.FromResult<IDisposable>(ClientBridgeHost.NoOpDisposable.Instance);

    /// <summary>Shows or hides the client's Dear ImGui overlay shell.</summary>
    Task SetOverlayVisibleAsync(bool visible, CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>Queries the client's current <see cref="OverlayState"/> snapshot.</summary>
    Task<OverlayState> QueryOverlayStateAsync(
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) => Task.FromResult(OverlayState.Empty);

    /// <summary>Requests a client backbuffer PNG screenshot (transparently chunked over <c>NMCK</c> when &gt; 65,535 bytes).</summary>
    Task<ClientScreenshotResult> CaptureScreenshotAsync(
        bool includeOverlay = true,
        int timeoutMs = 3000,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new ClientScreenshotResult(false, null, "Not supported."));

    /// <summary>Queries up to <paramref name="maxCount"/> recent unified native + managed host log entries.</summary>
    Task<IReadOnlyList<OverlayLogEntry>> QueryRecentLogsAsync(
        int maxCount = 500,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<OverlayLogEntry>>([]);

    /// <summary>Invokes a named client control action registered on <see cref="IOverlayService.RegisterControlAction(string, Func{string?, string})"/>.</summary>
    Task<ClientControlActionResult> InvokeControlActionAsync(
        string actionName,
        string? requestJson = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new ClientControlActionResult(false, string.Empty, "Not supported."));
}

// -----------------------------------------------------------------------------
// Internal Wire DTOs (JSON schema aligned with LocalExile.Client.Host.Services.ServerBridgeTier1Handler)
// -----------------------------------------------------------------------------

internal sealed record Tier1RegisterOverlayTabPayload(
    string Id,
    string Label,
    string Group,
    int Order,
    string? Summary,
    IReadOnlyList<ServerOverlayElement> Elements);

internal sealed record Tier1UpdateOverlayTabContentPayload(
    string TabId,
    IReadOnlyList<ServerOverlayElement> Elements);

internal sealed record Tier1UnregisterOverlayTabPayload(string TabId);

internal sealed record Tier1SetOverlayVisiblePayload(bool Visible);

internal sealed record Tier1QueryOverlayStatePayload(string RequestId);

internal sealed record Tier1OverlayStateResponsePayload(string RequestId, OverlayState State);

internal sealed record Tier1CaptureScreenshotPayload(string RequestId, bool IncludeOverlay = true, int TimeoutMs = 3000);

internal sealed record Tier1CaptureScreenshotResponsePayload(string RequestId, bool Succeeded, byte[]? PngBytes = null, string? Error = null);

internal sealed record Tier1QueryRecentLogsPayload(string RequestId, int MaxCount = 500);

internal sealed record Tier1RecentLogsResponsePayload(string RequestId, IReadOnlyList<OverlayLogEntry> Entries);

internal sealed record Tier1InvokeControlActionPayload(string RequestId, string ActionName, string? RequestJson = null);

internal sealed record Tier1InvokeControlActionResponsePayload(string RequestId, bool Found, string ResponseJson = "", string? Error = null);

// -----------------------------------------------------------------------------
// Session Implementation
// -----------------------------------------------------------------------------

internal sealed class ClientOverlaySession(ClientSession session, ClientBridgeHost host) : IClientOverlaySession
{
    private static readonly TimeSpan DefaultQueryTimeout = TimeSpan.FromSeconds(5);

    private sealed class WidgetKeyComparer : IEqualityComparer<(string TabId, string ElementId)>
    {
        public static readonly WidgetKeyComparer Instance = new();

        public bool Equals((string TabId, string ElementId) x, (string TabId, string ElementId) y) =>
            string.Equals(x.TabId, y.TabId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.ElementId, y.ElementId, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string TabId, string ElementId) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.TabId),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.ElementId));
    }

    private readonly string _sessionNonce = Guid.NewGuid().ToString("N")[..8];
    private readonly Dictionary<string, ServerOverlayTabHandle> _tabHandles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string TabId, string ElementId), List<Func<IClientSession, ClientOverlayWidgetEvent, CancellationToken, Task>>> _widgetHandlers = new(WidgetKeyComparer.Instance);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<OverlayState>> _pendingOverlayState = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<ClientScreenshotResult>> _pendingScreenshots = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<IReadOnlyList<OverlayLogEntry>>> _pendingLogs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<ClientControlActionResult>> _pendingControlActions = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private long _nextRequestSeq;
    private int _closed;

    public async Task<ServerOverlayTabHandle> RegisterOverlayTabAsync(
        ServerOverlayTab tab,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tab);
        ArgumentException.ThrowIfNullOrWhiteSpace(tab.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(tab.Label);

        string trimmedId = tab.Id.Trim();
        string trimmedLabel = tab.Label.Trim();
        string group = string.IsNullOrWhiteSpace(tab.Group) ? "MODS" : tab.Group.Trim();
        var handle = new ServerOverlayTabHandle(this, trimmedId, trimmedLabel);

        ServerOverlayTabHandle? replaced = null;
        bool isClosed;
        lock (_gate)
        {
            isClosed = Volatile.Read(ref _closed) != 0 || session.IsClosed;
            if (!isClosed)
            {
                _tabHandles.TryGetValue(trimmedId, out replaced);
                _tabHandles[trimmedId] = handle;
            }
        }

        if (isClosed)
        {
            handle.MarkRemovedLocally();
            return handle;
        }

        replaced?.MarkRemovedLocally();
        var payload = new Tier1RegisterOverlayTabPayload(
            trimmedId,
            trimmedLabel,
            group,
            tab.Order,
            tab.Summary,
            tab.Elements ?? []);

        await session.QueueOrSendSystemMessageAsync(Tier1MessageTypes.RegisterOverlayTab, payload, cancellationToken).ConfigureAwait(false);
        return handle;
    }

    public Task UpdateOverlayTabContentAsync(
        string tabId,
        IReadOnlyList<ServerOverlayElement> elements,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tabId);
        ArgumentNullException.ThrowIfNull(elements);
        return session.QueueOrSendSystemMessageAsync(
            Tier1MessageTypes.UpdateOverlayTabContent,
            new Tier1UpdateOverlayTabContentPayload(tabId.Trim(), elements),
            cancellationToken);
    }

    public Task UnregisterOverlayTabAsync(string tabId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tabId);
        string trimmedId = tabId.Trim();

        ServerOverlayTabHandle? existing;
        lock (_gate)
        {
            _tabHandles.Remove(trimmedId, out existing);
            foreach ((string TabId, string ElementId) key in _widgetHandlers.Keys.Where(k => string.Equals(k.TabId, trimmedId, StringComparison.OrdinalIgnoreCase)).ToArray())
            {
                _widgetHandlers.Remove(key);
            }
        }

        existing?.MarkRemovedLocally();
        return session.QueueOrSendSystemMessageAsync(
            Tier1MessageTypes.UnregisterOverlayTab,
            new Tier1UnregisterOverlayTabPayload(trimmedId),
            cancellationToken);
    }

    public Task<IDisposable> OnOverlayWidgetEventAsync(
        string tabId,
        string elementId,
        Action<IClientSession, ClientOverlayWidgetEvent> handler,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return OnOverlayWidgetEventAsync(
            tabId,
            elementId,
            (s, evt, _) =>
            {
                handler(s, evt);
                return Task.CompletedTask;
            },
            cancellationToken);
    }

    public Task<IDisposable> OnOverlayWidgetEventAsync(
        string tabId,
        string elementId,
        Func<IClientSession, ClientOverlayWidgetEvent, Task> handler,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return OnOverlayWidgetEventAsync(tabId, elementId, (s, evt, _) => handler(s, evt), cancellationToken);
    }

    public Task<IDisposable> OnOverlayWidgetEventAsync(
        string tabId,
        string elementId,
        Func<IClientSession, ClientOverlayWidgetEvent, CancellationToken, Task> handler,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tabId);
        ArgumentException.ThrowIfNullOrWhiteSpace(elementId);
        ArgumentNullException.ThrowIfNull(handler);
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<IDisposable>(cancellationToken);
        }

        var key = (tabId.Trim(), elementId.Trim());
        lock (_gate)
        {
            if (Volatile.Read(ref _closed) != 0 || session.IsClosed)
            {
                return Task.FromResult<IDisposable>(ClientBridgeHost.NoOpDisposable.Instance);
            }

            if (!_widgetHandlers.TryGetValue(key, out var list))
            {
                list = [];
                _widgetHandlers[key] = list;
            }

            list.Add(handler);
        }

        IDisposable sub = new ClientBridgeHost.Subscription(() =>
        {
            lock (_gate)
            {
                if (_widgetHandlers.TryGetValue(key, out var list))
                {
                    list.Remove(handler);
                    if (list.Count == 0)
                    {
                        _widgetHandlers.Remove(key);
                    }
                }
            }
        });

        return Task.FromResult(sub);
    }

    public Task SetOverlayVisibleAsync(bool visible, CancellationToken cancellationToken = default) =>
        session.QueueOrSendSystemMessageAsync(
            Tier1MessageTypes.SetOverlayVisible,
            new Tier1SetOverlayVisiblePayload(visible),
            cancellationToken);

    public Task<OverlayState> QueryOverlayStateAsync(
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        ExecuteQueryAsync(
            _pendingOverlayState,
            "ovs",
            Tier1MessageTypes.QueryOverlayState,
            id => new Tier1QueryOverlayStatePayload(id),
            nameof(QueryOverlayStateAsync),
            timeout,
            cancellationToken);

    public Task<ClientScreenshotResult> CaptureScreenshotAsync(
        bool includeOverlay = true,
        int timeoutMs = 3000,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        if (timeoutMs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(timeoutMs), "timeoutMs must be positive.");
        }

        TimeSpan effectiveTimeout = timeout ?? TimeSpan.FromMilliseconds(Math.Max(timeoutMs + 2000, 5000));
        return ExecuteQueryAsync(
            _pendingScreenshots,
            "cap",
            Tier1MessageTypes.CaptureScreenshot,
            id => new Tier1CaptureScreenshotPayload(id, includeOverlay, timeoutMs),
            nameof(CaptureScreenshotAsync),
            effectiveTimeout,
            cancellationToken);
    }

    public Task<IReadOnlyList<OverlayLogEntry>> QueryRecentLogsAsync(
        int maxCount = 500,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        if (maxCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCount), "maxCount must be positive.");
        }

        return ExecuteQueryAsync(
            _pendingLogs,
            "log",
            Tier1MessageTypes.QueryRecentLogs,
            id => new Tier1QueryRecentLogsPayload(id, maxCount),
            nameof(QueryRecentLogsAsync),
            timeout,
            cancellationToken);
    }

    public Task<ClientControlActionResult> InvokeControlActionAsync(
        string actionName,
        string? requestJson = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actionName);
        return ExecuteQueryAsync(
            _pendingControlActions,
            "ctl",
            Tier1MessageTypes.InvokeControlAction,
            id => new Tier1InvokeControlActionPayload(id, actionName.Trim(), requestJson),
            nameof(InvokeControlActionAsync),
            timeout,
            cancellationToken);
    }

    internal async Task DispatchWidgetEventAsync(ClientOverlayWidgetEvent evt, CancellationToken cancellationToken)
    {
        string tabId = (evt.TabId ?? string.Empty).Trim();
        string elemId = (evt.ElementId ?? string.Empty).Trim();

        Func<IClientSession, ClientOverlayWidgetEvent, CancellationToken, Task>[] exactHandlers;
        Func<IClientSession, ClientOverlayWidgetEvent, CancellationToken, Task>[] wildcardHandlers;
        lock (_gate)
        {
            exactHandlers = _widgetHandlers.TryGetValue((tabId, elemId), out var exact) ? [.. exact] : [];
            wildcardHandlers = _widgetHandlers.TryGetValue((tabId, "*"), out var wild) ? [.. wild] : [];
        }

        foreach (var handler in exactHandlers.Concat(wildcardHandlers))
        {
            try
            {
                await handler(session, evt, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                host.ReportHandlerError($"Tier1.OverlayWidgetEvent({tabId}/{elemId})", ex);
            }
        }
    }

    internal void HandleOverlayStateResponse(Tier1OverlayStateResponsePayload payload)
    {
        if (!string.IsNullOrWhiteSpace(payload.RequestId) &&
            _pendingOverlayState.TryRemove(payload.RequestId, out var tcs))
        {
            tcs.TrySetResult(payload.State ?? OverlayState.Empty);
        }
    }

    internal void HandleCaptureScreenshotResponse(Tier1CaptureScreenshotResponsePayload payload)
    {
        if (!string.IsNullOrWhiteSpace(payload.RequestId) &&
            _pendingScreenshots.TryRemove(payload.RequestId, out var tcs))
        {
            tcs.TrySetResult(new ClientScreenshotResult(payload.Succeeded, payload.PngBytes, payload.Error));
        }
    }

    internal void HandleRecentLogsResponse(Tier1RecentLogsResponsePayload payload)
    {
        if (!string.IsNullOrWhiteSpace(payload.RequestId) &&
            _pendingLogs.TryRemove(payload.RequestId, out var tcs))
        {
            tcs.TrySetResult(payload.Entries ?? []);
        }
    }

    internal void HandleInvokeControlActionResponse(Tier1InvokeControlActionResponsePayload payload)
    {
        if (!string.IsNullOrWhiteSpace(payload.RequestId) &&
            _pendingControlActions.TryRemove(payload.RequestId, out var tcs))
        {
            tcs.TrySetResult(new ClientControlActionResult(payload.Found, payload.ResponseJson ?? string.Empty, payload.Error));
        }
    }

    internal void CloseSession()
    {
        Interlocked.Exchange(ref _closed, 1);
        ServerOverlayTabHandle[] tabs;
        lock (_gate)
        {
            tabs = [.. _tabHandles.Values];
            _tabHandles.Clear();
            _widgetHandlers.Clear();
        }

        foreach (ServerOverlayTabHandle tab in tabs)
        {
            tab.MarkRemovedLocally();
        }

        FailAllPending(_pendingOverlayState);
        FailAllPending(_pendingScreenshots);
        FailAllPending(_pendingLogs);
        FailAllPending(_pendingControlActions);
    }

    private async Task<TResult> ExecuteQueryAsync<TRequest, TResult>(
        ConcurrentDictionary<string, TaskCompletionSource<TResult>> pending,
        string prefix,
        string messageType,
        Func<string, TRequest> payloadFactory,
        string operationName,
        TimeSpan? timeout,
        CancellationToken cancellationToken)
    {
        if (session.IsClosed || Volatile.Read(ref _closed) != 0)
        {
            throw new InvalidOperationException($"Cannot execute {operationName} on closed client session '{session.ConnectionId}'.");
        }

        TimeSpan effectiveTimeout = timeout ?? DefaultQueryTimeout;
        if (effectiveTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "Query timeout must be positive.");
        }

        string requestId = $"{prefix}-{_sessionNonce}-{Interlocked.Increment(ref _nextRequestSeq)}";
        var tcs = new TaskCompletionSource<TResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[requestId] = tcs;
        if (session.IsClosed || Volatile.Read(ref _closed) != 0)
        {
            pending.TryRemove(requestId, out _);
            throw new InvalidOperationException($"Cannot execute {operationName} on closed client session '{session.ConnectionId}'.");
        }

        try
        {
            await session.SendDirectAsync(
                MessageCodec.SystemChannel,
                payloadFactory(requestId),
                messageType,
                cancellationToken).ConfigureAwait(false);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(effectiveTimeout);
            try
            {
                return await tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"Timed out after {effectiveTimeout.TotalMilliseconds:F0} ms waiting for client response to {operationName}.");
            }
        }
        finally
        {
            pending.TryRemove(requestId, out _);
        }
    }

    private void FailAllPending<T>(ConcurrentDictionary<string, TaskCompletionSource<T>> pending)
    {
        foreach (KeyValuePair<string, TaskCompletionSource<T>> kv in pending)
        {
            if (pending.TryRemove(kv.Key, out var tcs))
            {
                tcs.TrySetException(new InvalidOperationException($"Client session '{session.ConnectionId}' closed before query response arrived."));
            }
        }
    }
}
