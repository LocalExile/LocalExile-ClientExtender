using System.Collections.Concurrent;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Sdk.Protocol;

namespace LocalExile.Client.ServerBridge;

/// <summary>
/// Declarative server-pushed client S→C chat filter rule evaluated inside <see cref="IChatService.RegisterInterceptor"/>.
/// </summary>
/// <param name="Id">Unique rule identifier (re-registering replaces the existing rule).</param>
/// <param name="SenderContains">Optional sender substring filter.</param>
/// <param name="TextContains">Optional chat text substring filter.</param>
/// <param name="RegexPattern">Optional regular expression matched against the chat text.</param>
/// <param name="Suppress">When <c>true</c>, hides matching messages from PoE's chat box.</param>
/// <param name="ForwardToServer">When <c>true</c>, forwards matching messages back via <see cref="Tier1MessageTypes.ChatMessageMatched"/>.</param>
/// <param name="IgnoreCase">When <c>true</c>, performs case-insensitive matching.</param>
public sealed record ServerChatFilterRule(
    string Id,
    string? SenderContains = null,
    string? TextContains = null,
    string? RegexPattern = null,
    bool Suppress = true,
    bool ForwardToServer = false,
    bool IgnoreCase = true);

/// <summary>
/// Event payload emitted when an incoming client chat message matches a server-registered <see cref="ServerChatFilterRule"/>
/// with <see cref="ServerChatFilterRule.ForwardToServer"/> enabled.
/// </summary>
public sealed record ClientChatMessageMatchedEvent(
    string FilterId,
    string Sender,
    string Text,
    bool Suppressed);

/// <summary>
/// Ergonomic handle representing a server-registered client chat filter rule.
/// Disposing removes the filter from the client host and disposes bound callbacks.
/// </summary>
public sealed class ServerChatFilterHandle : IAsyncDisposable
{
    private readonly IClientPhase5Session _phase5;
    private readonly List<IDisposable> _boundSubscriptions = [];
    private readonly Lock _gate = new();
    private int _removed;

    /// <summary>Unique filter rule identifier.</summary>
    public string Id { get; }

    /// <summary>Whether this filter is still registered.</summary>
    public bool IsRegistered => Volatile.Read(ref _removed) == 0;

    internal ServerChatFilterHandle(IClientPhase5Session phase5, string id)
    {
        _phase5 = phase5;
        Id = id;
    }

    /// <summary>Subscribes synchronously to forwarded chat matches for this filter.</summary>
    public async Task<IDisposable> OnMatchedAsync(
        Action<IClientSession, ClientChatMessageMatchedEvent> handler,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        if (!IsRegistered)
        {
            return ClientBridgeHost.NoOpDisposable.Instance;
        }

        return TrackSubscription(await _phase5.OnChatMessageMatchedAsync(Id, handler, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Removes this chat filter from the client host.</summary>
    public async Task RemoveAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _removed, 1) != 0)
        {
            return;
        }

        DisposeSubscriptions();
        await _phase5.RemoveChatFilterAsync(Id, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync() => await RemoveAsync(CancellationToken.None).ConfigureAwait(false);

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
/// Ergonomic handle representing a server-registered virtual text file overlay on the client.
/// Disposing removes the virtual file registration from the client host.
/// </summary>
public sealed class ServerVirtualFileHandle : IAsyncDisposable
{
    private readonly IClientPhase5Session _phase5;
    private int _removed;

    /// <summary>Normalized virtual game path.</summary>
    public string VirtualPath { get; }

    /// <summary>Whether this virtual file registration is still active.</summary>
    public bool IsRegistered => Volatile.Read(ref _removed) == 0;

    internal ServerVirtualFileHandle(IClientPhase5Session phase5, string virtualPath)
    {
        _phase5 = phase5;
        VirtualPath = virtualPath;
    }

    /// <summary>Removes this virtual file overlay from the client host.</summary>
    public async Task RemoveAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _removed, 1) != 0)
        {
            return;
        }

        await _phase5.RemoveVirtualFileAsync(VirtualPath, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync() => await RemoveAsync(CancellationToken.None).ConfigureAwait(false);

    internal void MarkRemovedLocally() => Interlocked.Exchange(ref _removed, 1);
}

/// <summary>
/// Result of reading a stock or overlaid game file from the client via <see cref="IClientPhase5Session.ReadStockGameFileAsync"/>.
/// Large payloads transparently traverse <c>NMCK</c> multi-frame chunking.
/// </summary>
public sealed record ClientGameFileReadResult(
    bool Found,
    string VirtualPath,
    string? Text = null,
    byte[]? RawBytes = null);

/// <summary>
/// JSON-serializable wire projection of <see cref="GealValue"/> (whose SDK constructor is private).
/// Ensures lossless JSON serialization and deserialization across all codecs.
/// </summary>
public sealed record ClientGealValue(
    GealValueKind Kind,
    long IntValue = 0,
    float FloatValue = 0f,
    bool BoolValue = false,
    string? StringValue = null,
    uint ObjectIdValue = 0)
{
    /// <summary>Converts an SDK <see cref="GealValue"/> to a wire-serializable <see cref="ClientGealValue"/>.</summary>
    public static ClientGealValue FromGealValue(GealValue value) =>
        new(value.Kind, value.IntValue, value.FloatValue, value.BoolValue, value.StringValue, value.ObjectIdValue);

    /// <summary>Converts this wire value back into an SDK <see cref="GealValue"/>.</summary>
    public GealValue ToGealValue() => Kind switch
    {
        GealValueKind.Integer => GealValue.FromInt(IntValue),
        GealValueKind.Float => GealValue.FromFloat(FloatValue),
        GealValueKind.Bool => GealValue.FromBool(BoolValue),
        GealValueKind.String => GealValue.FromString(StringValue ?? string.Empty),
        GealValueKind.ObjectId => GealValue.FromObjectId(ObjectIdValue),
        _ => GealValue.Null,
    };
}

/// <summary>
/// Descriptor for an installed item filter returned by <see cref="IClientPhase5Session.ListItemFiltersAsync"/>.
/// </summary>
public sealed record ClientItemFilterEntry(
    string Name,
    string Path,
    bool IsActive = false,
    bool IsOnline = false);

/// <summary>
/// Result of raycasting/unprojecting a 2D client screen coordinate into 3D world and grid space.
/// </summary>
public sealed record ClientScreenToWorldResult(
    bool Hit,
    WorldPosition3D WorldPosition,
    int GridX = 0,
    int GridY = 0);

/// <summary>
/// Tier 1 <c>ServerBridge 1.6.0</c> Phase 5 gap-closing session surface providing full server-side parity for
/// Clipboard, Chat, File Overlays, GEAL Scripts, Dynamic UI Controls, Local Stats, Audio Channel Control,
/// Toast Dismissal/Clearing, Item Filter Listing/Selection, and Camera Rotation / ScreenToWorld raycasting.
/// </summary>
public interface IClientPhase5Session
{
    // ---- Clipboard ----

    /// <summary>Reads the client's current clipboard text, or <c>null</c> if unavailable.</summary>
    Task<string?> GetClipboardTextAsync(
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);

    /// <summary>Sets the client's OS clipboard text.</summary>
    Task SetClipboardTextAsync(string text, CancellationToken cancellationToken = default) => Task.CompletedTask;

    // ---- Chat ----

    /// <summary>Sends a C→S chat line or slash command from the client.</summary>
    Task SendChatLineAsync(string text, CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>Registers (or replaces) a declarative S→C chat filter/interceptor rule on the client.</summary>
    Task<ServerChatFilterHandle> RegisterChatFilterAsync(
        ServerChatFilterRule rule,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Chat filter Tier 1 session is not implemented by this IClientSession.");

    /// <summary>Removes a previously registered client chat filter rule.</summary>
    Task RemoveChatFilterAsync(string filterId, CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>Subscribes synchronously to forwarded chat messages matching <paramref name="filterId"/>.</summary>
    Task<IDisposable> OnChatMessageMatchedAsync(
        string filterId,
        Action<IClientSession, ClientChatMessageMatchedEvent> handler,
        CancellationToken cancellationToken = default) => Task.FromResult<IDisposable>(ClientBridgeHost.NoOpDisposable.Instance);

    /// <summary>Subscribes asynchronously to forwarded chat messages matching <paramref name="filterId"/>.</summary>
    Task<IDisposable> OnChatMessageMatchedAsync(
        string filterId,
        Func<IClientSession, ClientChatMessageMatchedEvent, Task> handler,
        CancellationToken cancellationToken = default) => Task.FromResult<IDisposable>(ClientBridgeHost.NoOpDisposable.Instance);

    /// <summary>Subscribes asynchronously with cancellation support to forwarded chat messages matching <paramref name="filterId"/>.</summary>
    Task<IDisposable> OnChatMessageMatchedAsync(
        string filterId,
        Func<IClientSession, ClientChatMessageMatchedEvent, CancellationToken, Task> handler,
        CancellationToken cancellationToken = default) => Task.FromResult<IDisposable>(ClientBridgeHost.NoOpDisposable.Instance);

    // ---- Files ----

    /// <summary>Registers an in-memory virtual text file overlay on the client (auto-encoded per PoE 3.29 BOM/CRLF rules).</summary>
    Task<ServerVirtualFileHandle> RegisterVirtualTextFileAsync(
        string virtualPath,
        string text,
        int priority = 100,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("File overlay Tier 1 session is not implemented by this IClientSession.");

    /// <summary>Removes a previously registered server-owned virtual file overlay on the client.</summary>
    Task RemoveVirtualFileAsync(string virtualPath, CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>Reads a stock or overlaid game file from the client's virtual filesystem.</summary>
    Task<ClientGameFileReadResult> ReadStockGameFileAsync(
        string virtualPath,
        bool asText = true,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new ClientGameFileReadResult(false, virtualPath));

    /// <summary>Invalidates any cached client engine representation of <paramref name="virtualPath"/>.</summary>
    Task InvalidateAssetAsync(string virtualPath, CancellationToken cancellationToken = default) => Task.CompletedTask;

    // ---- Scripts (GEAL) ----

    /// <summary>Invokes a GEAL <c>Functions { ... }</c> entry (or <c>on_*</c> event when <paramref name="isEvent"/> is <c>true</c>) on a client world object.</summary>
    Task<GealInvocationResult> InvokeGealFunctionAsync(
        uint objectId,
        string functionName,
        IReadOnlyList<GealValue>? arguments = null,
        bool isEvent = false,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new GealInvocationResult(false, GealValue.Null, "Not supported."));

    /// <summary>Queries all registered GEAL built-in function names in the client VM (stock + mod extensions).</summary>
    Task<IReadOnlyList<string>> QueryGealBuiltinsAsync(
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([]);

    // ---- UI Control Gaps ----

    /// <summary>Dynamically creates a native slab-pooled UI control under <paramref name="parentControlPath"/> inside <paramref name="windowId"/>.</summary>
    Task CreateControlAsync(
        string windowId,
        string parentControlPath,
        UiControlKind kind,
        string controlId,
        string? initialText = null,
        string? texturePath = null,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>Sets the relative UI position of <paramref name="controlPath"/> inside <paramref name="windowId"/>.</summary>
    Task SetControlPositionAsync(
        string windowId,
        string controlPath,
        float x,
        float y,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>Sets the dimensions of <paramref name="controlPath"/> inside <paramref name="windowId"/>.</summary>
    Task SetControlSizeAsync(
        string windowId,
        string controlPath,
        float width,
        float height,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>Enables or disables user interaction on <paramref name="controlPath"/> inside <paramref name="windowId"/>.</summary>
    Task SetControlEnabledAsync(
        string windowId,
        string controlPath,
        bool enabled,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>Destroys <paramref name="controlPath"/> inside <paramref name="windowId"/> safely via <c>Control::ReleaseOrDestroy</c>.</summary>
    Task DestroyControlAsync(
        string windowId,
        string controlPath,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>Appends an item to a <see cref="IComboBox"/> control inside <paramref name="windowId"/>.</summary>
    Task AddComboBoxItemAsync(
        string windowId,
        string controlPath,
        string text,
        bool enabled = true,
        uint tag = 0,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>Appends a tab to an <see cref="ITabContainer"/> control inside <paramref name="windowId"/>.</summary>
    Task AddTabAsync(
        string windowId,
        string controlPath,
        string title,
        string? iconPath = null,
        bool hidden = false,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>Clears all tabs from an <see cref="ITabContainer"/> control inside <paramref name="windowId"/>.</summary>
    Task ClearTabsAsync(
        string windowId,
        string controlPath,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    // ---- Stats ----

    /// <summary>Sets a display-only local numeric stat on <paramref name="entityId"/> (<c>0</c> = local player).</summary>
    Task SetLocalStatAsync(
        int statId,
        int value,
        uint entityId = 0,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>Sets a display-only local named stat key on the client.</summary>
    Task SetLocalStatAsync(
        string statKey,
        int value,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    // ---- Audio ----

    /// <summary>Updates the linear volume (<c>0.0..1.0</c>) of an active client audio channel.</summary>
    Task SetAudioChannelVolumeAsync(
        AudioChannelHandle channel,
        float volume,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>Queries whether an audio channel is currently playing on the client.</summary>
    Task<bool> QueryAudioChannelPlayingAsync(
        AudioChannelHandle channel,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) => Task.FromResult(false);

    // ---- Toasts ----

    /// <summary>Displays a HUD toast notification and returns its assigned client toast ID (usable with <see cref="DismissToastAsync"/>).</summary>
    Task<ulong> ShowToastWithIdAsync(
        string title,
        string message,
        ToastSeverity severity = ToastSeverity.Info,
        int durationMs = 4000,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) => Task.FromResult(0UL);

    /// <summary>Dismisses an active or queued HUD toast by its client identifier.</summary>
    Task DismissToastAsync(ulong toastId, CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>Clears all active and queued server-owned HUD toasts on the client.</summary>
    Task ClearToastsAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    // ---- ItemFilter ----

    /// <summary>Lists all item filters installed/visible in the client's filter manager.</summary>
    Task<IReadOnlyList<ClientItemFilterEntry>> ListItemFiltersAsync(
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ClientItemFilterEntry>>([]);

    /// <summary>Selects and applies an installed item filter by name or path on the client.</summary>
    Task<bool> SelectItemFilterAsync(
        string filterNameOrPath,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) => Task.FromResult(false);

    // ---- Camera ----

    /// <summary>Sets or clears camera Z-rotation (radians) and optional camera target offset overrides on the client.</summary>
    Task SetCameraRotationAsync(
        float? zRotationRadians,
        float? offsetX = null,
        float? offsetY = null,
        float? offsetZ = null,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>Unprojects a 2D client screen pixel coordinate into 3D world and grid space.</summary>
    Task<ClientScreenToWorldResult> ScreenToWorldAsync(
        float screenX,
        float screenY,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new ClientScreenToWorldResult(false, default));
}

// -----------------------------------------------------------------------------
// Internal Wire DTOs
// -----------------------------------------------------------------------------

internal sealed record Tier1GetClipboardTextPayload(string RequestId);

internal sealed record Tier1ClipboardTextResponsePayload(string RequestId, string? Text);

internal sealed record Tier1SetClipboardTextPayload(string Text);

internal sealed record Tier1SendChatLinePayload(string Text);

internal sealed record Tier1RemoveChatFilterPayload(string Id);

internal sealed record Tier1RegisterVirtualTextFilePayload(string VirtualPath, string Text, int Priority = 100);

internal sealed record Tier1RemoveVirtualFilePayload(string VirtualPath);

internal sealed record Tier1ReadStockGameFilePayload(string RequestId, string VirtualPath, bool AsText = true);

internal sealed record Tier1ReadStockGameFileResponsePayload(string RequestId, bool Found, string VirtualPath, string? Text = null, byte[]? RawBytes = null);

internal sealed record Tier1InvalidateAssetPayload(string VirtualPath);

internal sealed record Tier1InvokeGealFunctionPayload(string RequestId, uint ObjectId, string FunctionName, IReadOnlyList<ClientGealValue> Arguments, bool IsEvent = false);

internal sealed record Tier1InvokeGealFunctionResponsePayload(string RequestId, bool Succeeded, ClientGealValue ReturnValue, string? Error = null);

internal sealed record Tier1QueryGealBuiltinsPayload(string RequestId);

internal sealed record Tier1GealBuiltinsResponsePayload(string RequestId, IReadOnlyList<string> Builtins);

internal sealed record Tier1CreateControlPayload(string WindowId, string ParentControlPath, UiControlKind Kind, string ControlId, string? InitialText = null, string? TexturePath = null);

internal sealed record Tier1SetControlPositionPayload(string WindowId, string ControlPath, float X, float Y);

internal sealed record Tier1SetControlSizePayload(string WindowId, string ControlPath, float Width, float Height);

internal sealed record Tier1SetControlEnabledPayload(string WindowId, string ControlPath, bool Enabled);

internal sealed record Tier1DestroyControlPayload(string WindowId, string ControlPath);

internal sealed record Tier1AddComboBoxItemPayload(string WindowId, string ControlPath, string Text, bool Enabled = true, uint Tag = 0);

internal sealed record Tier1AddTabPayload(string WindowId, string ControlPath, string Title, string? IconPath = null, bool Hidden = false);

internal sealed record Tier1ClearTabsPayload(string WindowId, string ControlPath);

internal sealed record Tier1SetLocalStatPayload(uint EntityId, int? StatId, string? StatKey, int Value);

internal sealed record Tier1SetAudioChannelVolumePayload(int ChannelHandle, float Volume);

internal sealed record Tier1QueryAudioChannelPlayingPayload(string RequestId, int ChannelHandle);

internal sealed record Tier1AudioChannelPlayingResponsePayload(string RequestId, bool IsPlaying);

internal sealed record Tier1ShowToastWithIdPayload(string RequestId, string Title, string Message, ToastSeverity Severity = ToastSeverity.Info, int DurationMs = 4000);

internal sealed record Tier1ShowToastWithIdResponsePayload(string RequestId, ulong ToastId);

internal sealed record Tier1DismissToastPayload(ulong ToastId);

internal sealed record Tier1ClearToastsPayload();

internal sealed record Tier1ListItemFiltersPayload(string RequestId);

internal sealed record Tier1ListItemFiltersResponsePayload(string RequestId, IReadOnlyList<ClientItemFilterEntry> Filters);

internal sealed record Tier1SelectItemFilterPayload(string RequestId, string FilterNameOrPath);

internal sealed record Tier1SelectItemFilterResponsePayload(string RequestId, bool Succeeded);

internal sealed record Tier1SetCameraRotationPayload(float? ZRotationRadians, float? OffsetX = null, float? OffsetY = null, float? OffsetZ = null);

internal sealed record Tier1ScreenToWorldPayload(string RequestId, float ScreenX, float ScreenY);

internal sealed record Tier1ScreenToWorldResponsePayload(string RequestId, bool Hit, WorldPosition3D WorldPosition, int GridX = 0, int GridY = 0);

// -----------------------------------------------------------------------------
// Session Implementation
// -----------------------------------------------------------------------------

internal sealed class ClientPhase5Session(ClientSession session, ClientBridgeHost host) : IClientPhase5Session
{
    private static readonly TimeSpan DefaultQueryTimeout = TimeSpan.FromSeconds(5);

    private readonly string _sessionNonce = Guid.NewGuid().ToString("N")[..8];
    private readonly Dictionary<string, ServerChatFilterHandle> _chatFilterHandles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<Func<IClientSession, ClientChatMessageMatchedEvent, CancellationToken, Task>>> _chatMatchHandlers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ServerVirtualFileHandle> _virtualFileHandles = new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, TaskCompletionSource<string?>> _pendingClipboard = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<ClientGameFileReadResult>> _pendingFileReads = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<GealInvocationResult>> _pendingGealInvoke = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<IReadOnlyList<string>>> _pendingGealBuiltins = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _pendingAudioPlaying = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<ulong>> _pendingToastIds = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<IReadOnlyList<ClientItemFilterEntry>>> _pendingListFilters = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _pendingSelectFilter = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<ClientScreenToWorldResult>> _pendingScreenToWorld = new(StringComparer.Ordinal);

    private readonly Lock _gate = new();
    private long _nextRequestSeq;
    private int _closed;

    // ---- Clipboard ----

    public Task<string?> GetClipboardTextAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        ExecuteQueryAsync(
            _pendingClipboard,
            "clp",
            Tier1MessageTypes.GetClipboardText,
            id => new Tier1GetClipboardTextPayload(id),
            nameof(GetClipboardTextAsync),
            timeout,
            cancellationToken);

    public Task SetClipboardTextAsync(string text, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        return session.QueueOrSendSystemMessageAsync(
            Tier1MessageTypes.SetClipboardText,
            new Tier1SetClipboardTextPayload(text),
            cancellationToken);
    }

    // ---- Chat ----

    public Task SendChatLineAsync(string text, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        return session.QueueOrSendSystemMessageAsync(
            Tier1MessageTypes.SendChatLine,
            new Tier1SendChatLinePayload(text),
            cancellationToken);
    }

    public async Task<ServerChatFilterHandle> RegisterChatFilterAsync(
        ServerChatFilterRule rule,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentException.ThrowIfNullOrWhiteSpace(rule.Id);

        string trimmedId = rule.Id.Trim();
        ServerChatFilterRule normalized = rule with { Id = trimmedId };
        var handle = new ServerChatFilterHandle(this, trimmedId);

        ServerChatFilterHandle? replaced = null;
        bool isClosed;
        lock (_gate)
        {
            isClosed = Volatile.Read(ref _closed) != 0 || session.IsClosed;
            if (!isClosed)
            {
                _chatFilterHandles.TryGetValue(trimmedId, out replaced);
                _chatFilterHandles[trimmedId] = handle;
            }
        }

        if (isClosed)
        {
            handle.MarkRemovedLocally();
            return handle;
        }

        replaced?.MarkRemovedLocally();
        await session.QueueOrSendSystemMessageAsync(
            Tier1MessageTypes.RegisterChatFilter,
            normalized,
            cancellationToken).ConfigureAwait(false);
        return handle;
    }

    public Task RemoveChatFilterAsync(string filterId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filterId);
        string trimmedId = filterId.Trim();
        ServerChatFilterHandle? existing;
        lock (_gate)
        {
            _chatFilterHandles.Remove(trimmedId, out existing);
            _chatMatchHandlers.Remove(trimmedId);
        }

        existing?.MarkRemovedLocally();
        return session.QueueOrSendSystemMessageAsync(
            Tier1MessageTypes.RemoveChatFilter,
            new Tier1RemoveChatFilterPayload(trimmedId),
            cancellationToken);
    }

    public Task<IDisposable> OnChatMessageMatchedAsync(
        string filterId,
        Action<IClientSession, ClientChatMessageMatchedEvent> handler,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return OnChatMessageMatchedAsync(filterId, (s, evt, _) => { handler(s, evt); return Task.CompletedTask; }, cancellationToken);
    }

    public Task<IDisposable> OnChatMessageMatchedAsync(
        string filterId,
        Func<IClientSession, ClientChatMessageMatchedEvent, Task> handler,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return OnChatMessageMatchedAsync(filterId, (s, evt, _) => handler(s, evt), cancellationToken);
    }

    public Task<IDisposable> OnChatMessageMatchedAsync(
        string filterId,
        Func<IClientSession, ClientChatMessageMatchedEvent, CancellationToken, Task> handler,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filterId);
        ArgumentNullException.ThrowIfNull(handler);
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<IDisposable>(cancellationToken);
        }

        string trimmedId = filterId.Trim();
        lock (_gate)
        {
            if (Volatile.Read(ref _closed) != 0 || session.IsClosed)
            {
                return Task.FromResult<IDisposable>(ClientBridgeHost.NoOpDisposable.Instance);
            }

            if (!_chatMatchHandlers.TryGetValue(trimmedId, out var list))
            {
                list = [];
                _chatMatchHandlers[trimmedId] = list;
            }

            list.Add(handler);
        }

        IDisposable sub = new ClientBridgeHost.Subscription(() =>
        {
            lock (_gate)
            {
                if (_chatMatchHandlers.TryGetValue(trimmedId, out var list))
                {
                    list.Remove(handler);
                    if (list.Count == 0)
                    {
                        _chatMatchHandlers.Remove(trimmedId);
                    }
                }
            }
        });

        return Task.FromResult(sub);
    }

    // ---- Files ----

    public async Task<ServerVirtualFileHandle> RegisterVirtualTextFileAsync(
        string virtualPath,
        string text,
        int priority = 100,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);
        ArgumentNullException.ThrowIfNull(text);

        string normalized = ClientTextEncoding.NormalizeVirtualPath(virtualPath);
        var handle = new ServerVirtualFileHandle(this, normalized);

        ServerVirtualFileHandle? replaced = null;
        bool isClosed;
        lock (_gate)
        {
            isClosed = Volatile.Read(ref _closed) != 0 || session.IsClosed;
            if (!isClosed)
            {
                _virtualFileHandles.TryGetValue(normalized, out replaced);
                _virtualFileHandles[normalized] = handle;
            }
        }

        if (isClosed)
        {
            handle.MarkRemovedLocally();
            return handle;
        }

        replaced?.MarkRemovedLocally();
        await session.QueueOrSendSystemMessageAsync(
            Tier1MessageTypes.RegisterVirtualTextFile,
            new Tier1RegisterVirtualTextFilePayload(normalized, text, priority),
            cancellationToken).ConfigureAwait(false);
        return handle;
    }

    public Task RemoveVirtualFileAsync(string virtualPath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);
        string normalized = ClientTextEncoding.NormalizeVirtualPath(virtualPath);
        ServerVirtualFileHandle? existing;
        lock (_gate)
        {
            _virtualFileHandles.Remove(normalized, out existing);
        }

        existing?.MarkRemovedLocally();
        return session.QueueOrSendSystemMessageAsync(
            Tier1MessageTypes.RemoveVirtualFile,
            new Tier1RemoveVirtualFilePayload(normalized),
            cancellationToken);
    }

    public Task<ClientGameFileReadResult> ReadStockGameFileAsync(
        string virtualPath,
        bool asText = true,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);
        string normalized = ClientTextEncoding.NormalizeVirtualPath(virtualPath);
        return ExecuteQueryAsync(
            _pendingFileReads,
            "fil",
            Tier1MessageTypes.ReadStockGameFile,
            id => new Tier1ReadStockGameFilePayload(id, normalized, asText),
            nameof(ReadStockGameFileAsync),
            timeout,
            cancellationToken);
    }

    public Task InvalidateAssetAsync(string virtualPath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);
        string normalized = ClientTextEncoding.NormalizeVirtualPath(virtualPath);
        return session.QueueOrSendSystemMessageAsync(
            Tier1MessageTypes.InvalidateAsset,
            new Tier1InvalidateAssetPayload(normalized),
            cancellationToken);
    }

    // ---- Scripts (GEAL) ----

    public Task<GealInvocationResult> InvokeGealFunctionAsync(
        uint objectId,
        string functionName,
        IReadOnlyList<GealValue>? arguments = null,
        bool isEvent = false,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(functionName);
        ClientGealValue[] wireArgs = arguments is { Count: > 0 }
            ? arguments.Select(ClientGealValue.FromGealValue).ToArray()
            : [];

        return ExecuteQueryAsync(
            _pendingGealInvoke,
            "gel",
            Tier1MessageTypes.InvokeGealFunction,
            id => new Tier1InvokeGealFunctionPayload(id, objectId, functionName.Trim(), wireArgs, isEvent),
            nameof(InvokeGealFunctionAsync),
            timeout,
            cancellationToken);
    }

    public Task<IReadOnlyList<string>> QueryGealBuiltinsAsync(
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        ExecuteQueryAsync(
            _pendingGealBuiltins,
            "gbl",
            Tier1MessageTypes.QueryGealBuiltins,
            id => new Tier1QueryGealBuiltinsPayload(id),
            nameof(QueryGealBuiltinsAsync),
            timeout,
            cancellationToken);

    // ---- UI Control Gaps ----

    public Task CreateControlAsync(
        string windowId,
        string parentControlPath,
        UiControlKind kind,
        string controlId,
        string? initialText = null,
        string? texturePath = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(windowId);
        ArgumentException.ThrowIfNullOrWhiteSpace(controlId);
        return session.QueueOrSendSystemMessageAsync(
            Tier1MessageTypes.CreateControl,
            new Tier1CreateControlPayload(windowId.Trim(), parentControlPath?.Trim() ?? string.Empty, kind, controlId.Trim(), initialText, texturePath),
            cancellationToken);
    }

    public Task SetControlPositionAsync(
        string windowId,
        string controlPath,
        float x,
        float y,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(windowId);
        ArgumentException.ThrowIfNullOrWhiteSpace(controlPath);
        ValidateFinite(x, nameof(x));
        ValidateFinite(y, nameof(y));
        return session.QueueOrSendSystemMessageAsync(
            Tier1MessageTypes.SetControlPosition,
            new Tier1SetControlPositionPayload(windowId.Trim(), controlPath.Trim(), x, y),
            cancellationToken);
    }

    public Task SetControlSizeAsync(
        string windowId,
        string controlPath,
        float width,
        float height,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(windowId);
        ArgumentException.ThrowIfNullOrWhiteSpace(controlPath);
        ValidateFiniteNonNegative(width, nameof(width));
        ValidateFiniteNonNegative(height, nameof(height));
        return session.QueueOrSendSystemMessageAsync(
            Tier1MessageTypes.SetControlSize,
            new Tier1SetControlSizePayload(windowId.Trim(), controlPath.Trim(), width, height),
            cancellationToken);
    }

    public Task SetControlEnabledAsync(
        string windowId,
        string controlPath,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(windowId);
        ArgumentException.ThrowIfNullOrWhiteSpace(controlPath);
        return session.QueueOrSendSystemMessageAsync(
            Tier1MessageTypes.SetControlEnabled,
            new Tier1SetControlEnabledPayload(windowId.Trim(), controlPath.Trim(), enabled),
            cancellationToken);
    }

    public Task DestroyControlAsync(
        string windowId,
        string controlPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(windowId);
        ArgumentException.ThrowIfNullOrWhiteSpace(controlPath);
        return session.QueueOrSendSystemMessageAsync(
            Tier1MessageTypes.DestroyControl,
            new Tier1DestroyControlPayload(windowId.Trim(), controlPath.Trim()),
            cancellationToken);
    }

    public Task AddComboBoxItemAsync(
        string windowId,
        string controlPath,
        string text,
        bool enabled = true,
        uint tag = 0,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(windowId);
        ArgumentException.ThrowIfNullOrWhiteSpace(controlPath);
        ArgumentNullException.ThrowIfNull(text);
        return session.QueueOrSendSystemMessageAsync(
            Tier1MessageTypes.AddComboBoxItem,
            new Tier1AddComboBoxItemPayload(windowId.Trim(), controlPath.Trim(), text, enabled, tag),
            cancellationToken);
    }

    public Task AddTabAsync(
        string windowId,
        string controlPath,
        string title,
        string? iconPath = null,
        bool hidden = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(windowId);
        ArgumentException.ThrowIfNullOrWhiteSpace(controlPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        return session.QueueOrSendSystemMessageAsync(
            Tier1MessageTypes.AddTab,
            new Tier1AddTabPayload(windowId.Trim(), controlPath.Trim(), title.Trim(), iconPath, hidden),
            cancellationToken);
    }

    public Task ClearTabsAsync(
        string windowId,
        string controlPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(windowId);
        ArgumentException.ThrowIfNullOrWhiteSpace(controlPath);
        return session.QueueOrSendSystemMessageAsync(
            Tier1MessageTypes.ClearTabs,
            new Tier1ClearTabsPayload(windowId.Trim(), controlPath.Trim()),
            cancellationToken);
    }

    // ---- Stats ----

    public Task SetLocalStatAsync(
        int statId,
        int value,
        uint entityId = 0,
        CancellationToken cancellationToken = default) =>
        session.QueueOrSendSystemMessageAsync(
            Tier1MessageTypes.SetLocalStat,
            new Tier1SetLocalStatPayload(entityId, statId, StatKey: null, value),
            cancellationToken);

    public Task SetLocalStatAsync(
        string statKey,
        int value,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(statKey);
        return session.QueueOrSendSystemMessageAsync(
            Tier1MessageTypes.SetLocalStat,
            new Tier1SetLocalStatPayload(EntityId: 0, StatId: null, statKey.Trim(), value),
            cancellationToken);
    }

    // ---- Audio ----

    public Task SetAudioChannelVolumeAsync(
        AudioChannelHandle channel,
        float volume,
        CancellationToken cancellationToken = default)
    {
        if (float.IsNaN(volume) || float.IsInfinity(volume))
        {
            throw new ArgumentOutOfRangeException(nameof(volume), "Volume must be a finite number.");
        }

        return session.QueueOrSendSystemMessageAsync(
            Tier1MessageTypes.SetAudioChannelVolume,
            new Tier1SetAudioChannelVolumePayload(channel.Value, Math.Clamp(volume, 0f, 1f)),
            cancellationToken);
    }

    public Task<bool> QueryAudioChannelPlayingAsync(
        AudioChannelHandle channel,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        ExecuteQueryAsync(
            _pendingAudioPlaying,
            "aup",
            Tier1MessageTypes.QueryAudioChannelPlaying,
            id => new Tier1QueryAudioChannelPlayingPayload(id, channel.Value),
            nameof(QueryAudioChannelPlayingAsync),
            timeout,
            cancellationToken);

    // ---- Toasts ----

    public Task<ulong> ShowToastWithIdAsync(
        string title,
        string message,
        ToastSeverity severity = ToastSeverity.Info,
        int durationMs = 4000,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        ExecuteQueryAsync(
            _pendingToastIds,
            "tst",
            Tier1MessageTypes.ShowToastWithId,
            id => new Tier1ShowToastWithIdPayload(id, title ?? string.Empty, message ?? string.Empty, severity, durationMs),
            nameof(ShowToastWithIdAsync),
            timeout,
            cancellationToken);

    public Task DismissToastAsync(ulong toastId, CancellationToken cancellationToken = default) =>
        session.QueueOrSendSystemMessageAsync(
            Tier1MessageTypes.DismissToast,
            new Tier1DismissToastPayload(toastId),
            cancellationToken);

    public Task ClearToastsAsync(CancellationToken cancellationToken = default) =>
        session.QueueOrSendSystemMessageAsync(
            Tier1MessageTypes.ClearToasts,
            new Tier1ClearToastsPayload(),
            cancellationToken);

    // ---- ItemFilter ----

    public Task<IReadOnlyList<ClientItemFilterEntry>> ListItemFiltersAsync(
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        ExecuteQueryAsync(
            _pendingListFilters,
            "fls",
            Tier1MessageTypes.ListItemFilters,
            id => new Tier1ListItemFiltersPayload(id),
            nameof(ListItemFiltersAsync),
            timeout,
            cancellationToken);

    public Task<bool> SelectItemFilterAsync(
        string filterNameOrPath,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filterNameOrPath);
        return ExecuteQueryAsync(
            _pendingSelectFilter,
            "fsl",
            Tier1MessageTypes.SelectItemFilter,
            id => new Tier1SelectItemFilterPayload(id, filterNameOrPath.Trim()),
            nameof(SelectItemFilterAsync),
            timeout,
            cancellationToken);
    }

    // ---- Camera ----

    public Task SetCameraRotationAsync(
        float? zRotationRadians,
        float? offsetX = null,
        float? offsetY = null,
        float? offsetZ = null,
        CancellationToken cancellationToken = default)
    {
        if (zRotationRadians is float r)
        {
            ValidateFinite(r, nameof(zRotationRadians));
        }

        if (offsetX is float ox)
        {
            ValidateFinite(ox, nameof(offsetX));
        }

        if (offsetY is float oy)
        {
            ValidateFinite(oy, nameof(offsetY));
        }

        if (offsetZ is float oz)
        {
            ValidateFinite(oz, nameof(offsetZ));
        }

        return session.QueueOrSendSystemMessageAsync(
            Tier1MessageTypes.SetCameraRotation,
            new Tier1SetCameraRotationPayload(zRotationRadians, offsetX, offsetY, offsetZ),
            cancellationToken);
    }

    public Task<ClientScreenToWorldResult> ScreenToWorldAsync(
        float screenX,
        float screenY,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ValidateFinite(screenX, nameof(screenX));
        ValidateFinite(screenY, nameof(screenY));
        return ExecuteQueryAsync(
            _pendingScreenToWorld,
            "s2w",
            Tier1MessageTypes.ScreenToWorld,
            id => new Tier1ScreenToWorldPayload(id, screenX, screenY),
            nameof(ScreenToWorldAsync),
            timeout,
            cancellationToken);
    }

    // ---- Incoming Response & Event Dispatch ----

    internal void HandleClipboardTextResponse(Tier1ClipboardTextResponsePayload payload)
    {
        if (!string.IsNullOrWhiteSpace(payload.RequestId) && _pendingClipboard.TryRemove(payload.RequestId, out var tcs))
        {
            tcs.TrySetResult(payload.Text);
        }
    }

    internal async Task DispatchChatMessageMatchedAsync(ClientChatMessageMatchedEvent evt, CancellationToken cancellationToken)
    {
        string key = (evt.FilterId ?? string.Empty).Trim();
        Func<IClientSession, ClientChatMessageMatchedEvent, CancellationToken, Task>[] handlers;
        lock (_gate)
        {
            handlers = _chatMatchHandlers.TryGetValue(key, out var list) ? [.. list] : [];
        }

        foreach (var handler in handlers)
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
                host.ReportHandlerError($"Tier1.ChatMessageMatched({key})", ex);
            }
        }
    }

    internal void HandleReadStockGameFileResponse(Tier1ReadStockGameFileResponsePayload payload)
    {
        if (!string.IsNullOrWhiteSpace(payload.RequestId) && _pendingFileReads.TryRemove(payload.RequestId, out var tcs))
        {
            tcs.TrySetResult(new ClientGameFileReadResult(payload.Found, payload.VirtualPath ?? string.Empty, payload.Text, payload.RawBytes));
        }
    }

    internal void HandleInvokeGealFunctionResponse(Tier1InvokeGealFunctionResponsePayload payload)
    {
        if (!string.IsNullOrWhiteSpace(payload.RequestId) && _pendingGealInvoke.TryRemove(payload.RequestId, out var tcs))
        {
            GealValue retVal = payload.ReturnValue is not null ? payload.ReturnValue.ToGealValue() : GealValue.Null;
            tcs.TrySetResult(new GealInvocationResult(payload.Succeeded, retVal, payload.Error));
        }
    }

    internal void HandleGealBuiltinsResponse(Tier1GealBuiltinsResponsePayload payload)
    {
        if (!string.IsNullOrWhiteSpace(payload.RequestId) && _pendingGealBuiltins.TryRemove(payload.RequestId, out var tcs))
        {
            tcs.TrySetResult(payload.Builtins ?? []);
        }
    }

    internal void HandleAudioChannelPlayingResponse(Tier1AudioChannelPlayingResponsePayload payload)
    {
        if (!string.IsNullOrWhiteSpace(payload.RequestId) && _pendingAudioPlaying.TryRemove(payload.RequestId, out var tcs))
        {
            tcs.TrySetResult(payload.IsPlaying);
        }
    }

    internal void HandleShowToastWithIdResponse(Tier1ShowToastWithIdResponsePayload payload)
    {
        if (!string.IsNullOrWhiteSpace(payload.RequestId) && _pendingToastIds.TryRemove(payload.RequestId, out var tcs))
        {
            tcs.TrySetResult(payload.ToastId);
        }
    }

    internal void HandleListItemFiltersResponse(Tier1ListItemFiltersResponsePayload payload)
    {
        if (!string.IsNullOrWhiteSpace(payload.RequestId) && _pendingListFilters.TryRemove(payload.RequestId, out var tcs))
        {
            tcs.TrySetResult(payload.Filters ?? []);
        }
    }

    internal void HandleSelectItemFilterResponse(Tier1SelectItemFilterResponsePayload payload)
    {
        if (!string.IsNullOrWhiteSpace(payload.RequestId) && _pendingSelectFilter.TryRemove(payload.RequestId, out var tcs))
        {
            tcs.TrySetResult(payload.Succeeded);
        }
    }

    internal void HandleScreenToWorldResponse(Tier1ScreenToWorldResponsePayload payload)
    {
        if (!string.IsNullOrWhiteSpace(payload.RequestId) && _pendingScreenToWorld.TryRemove(payload.RequestId, out var tcs))
        {
            tcs.TrySetResult(new ClientScreenToWorldResult(payload.Hit, payload.WorldPosition, payload.GridX, payload.GridY));
        }
    }

    internal void CloseSession()
    {
        Interlocked.Exchange(ref _closed, 1);
        ServerChatFilterHandle[] filters;
        ServerVirtualFileHandle[] files;
        lock (_gate)
        {
            filters = [.. _chatFilterHandles.Values];
            _chatFilterHandles.Clear();
            _chatMatchHandlers.Clear();
            files = [.. _virtualFileHandles.Values];
            _virtualFileHandles.Clear();
        }

        foreach (ServerChatFilterHandle f in filters)
        {
            f.MarkRemovedLocally();
        }

        foreach (ServerVirtualFileHandle vf in files)
        {
            vf.MarkRemovedLocally();
        }

        FailAllPending(_pendingClipboard);
        FailAllPending(_pendingFileReads);
        FailAllPending(_pendingGealInvoke);
        FailAllPending(_pendingGealBuiltins);
        FailAllPending(_pendingAudioPlaying);
        FailAllPending(_pendingToastIds);
        FailAllPending(_pendingListFilters);
        FailAllPending(_pendingSelectFilter);
        FailAllPending(_pendingScreenToWorld);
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

    private static void ValidateFinite(float value, string paramName)
    {
        if (float.IsNaN(value) || float.IsInfinity(value))
        {
            throw new ArgumentOutOfRangeException(paramName, $"{paramName} must be a finite number.");
        }
    }

    private static void ValidateFiniteNonNegative(float value, string paramName)
    {
        if (float.IsNaN(value) || float.IsInfinity(value) || value < 0f)
        {
            throw new ArgumentOutOfRangeException(paramName, $"{paramName} must be a finite non-negative number.");
        }
    }
}
