using System.Collections.Concurrent;
using System.Diagnostics;
using LocalExile.Client.Sdk.Addresses;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Sdk.Extend;
using LocalExile.Client.Sdk.Protocol;

namespace LocalExile.Client.ServerBridge;

/// <summary>
/// Gateway-side NativeMods bridge managing per-connection <see cref="IClientSession"/> state,
/// handshake negotiation, typed mod channels, server-driven UI commands, and both
/// <see cref="NetTransportKind.HostRuleset"/> (<c>0x02C9</c>/<c>0x02CA</c>) and
/// <see cref="NetTransportKind.ChatFallback"/> (<c>##NM </c>/<c>/nm </c>) transports.
/// </summary>
public sealed class ClientBridgeHost : IDisposable
{
    /// <summary>Reserved host system channel identifier (<see cref="MessageCodec.SystemChannel"/>).</summary>
    public const string HostChannelId = MessageCodec.SystemChannel;

    private readonly IGatewayPacketSink _sink;
    private readonly ClientBridgeOptions _options;
    private readonly ConcurrentDictionary<string, ClientSession> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Channel, string MessageType), List<Func<IClientSession, ModEnvelope, CancellationToken, Task>>> _globalHandlers = [];
    private readonly List<Func<IClientSession, CancellationToken, Task>> _clientReadyHandlers = [];
    private readonly Lock _gate = new();
    private GatewayBridgeRegistration? _busRegistration;
    private string? _defaultChannel;
    private string? _expectedContentRowMapDigest;
    private string? _expectedGameplayContentDigest;
    private ContentRowMap? _contentRowMap;
    private long _sequence;
    private uint _transferId;
    private int _disposed;

    /// <summary>Active bridge configuration options.</summary>
    public ClientBridgeOptions Options => _options;

    /// <summary>Expected SHA-256 <c>content-row-map.json</c> digest enforced during client handshakes, or <c>null</c> if unset.</summary>
    public string? ExpectedContentRowMapDigest => Volatile.Read(ref _expectedContentRowMapDigest);

    /// <summary>Gameplay SHA-256 expected by the server, when configured.</summary>
    public string? ExpectedGameplayContentDigest => Volatile.Read(ref _expectedGameplayContentDigest);

    /// <summary>Optional <see cref="ContentRowMap"/> bound to this bridge for server-side row/hash resolution.</summary>
    public ContentRowMap? ContentRowMap => Volatile.Read(ref _contentRowMap);

    /// <summary>Default channel used by channel-less <c>SendAsync</c> overloads when configured.</summary>
    public string? DefaultChannel
    {
        get => Volatile.Read(ref _defaultChannel);
        internal set => Volatile.Write(ref _defaultChannel, string.IsNullOrWhiteSpace(value) ? null : value.Trim());
    }

    /// <summary>Snapshot of all tracked sessions.</summary>
    public IReadOnlyCollection<IClientSession> Sessions => _sessions.Values.ToArray();

    /// <summary>Whether this host is currently attached to a cross-ALC <see cref="GatewayBridgeBus"/>.</summary>
    public bool IsAttachedToGatewayBus => Volatile.Read(ref _busRegistration) is not null;

    internal IGatewayPacketSink Sink => _sink;

    /// <summary>Raised when a client completes a NativeMods handshake.</summary>
    public event Action<IClientSession>? ClientReady;

    /// <summary>Raised asynchronously when a client completes a NativeMods handshake.</summary>
    public event Func<IClientSession, CancellationToken, Task>? ClientReadyAsync;

    /// <summary>Raised whenever any valid <see cref="ModEnvelope"/> arrives from a client.</summary>
    public event Action<IClientSession, ModEnvelope>? MessageReceived;

    /// <summary>Raised whenever a subscribed sync or async handler throws an unhandled exception.</summary>
    public event Action<string, Exception>? HandlerError;

    /// <summary>
    /// Raised when a client's <see cref="ClientHandshake.ContentRowMapDigest"/> does not match
    /// <see cref="ExpectedContentRowMapDigest"/> (preventing silent row-ID desynchronization).
    /// </summary>
    public event Action<ContentRowMapDigestMismatchEventArgs>? ContentRowMapDigestMismatch;

    /// <summary>Creates a new <see cref="ClientBridgeHost"/> writing outbound traffic through <paramref name="sink"/>.</summary>
    public ClientBridgeHost(IGatewayPacketSink sink, ClientBridgeOptions? options = null)
    {
        _sink = sink ?? throw new ArgumentNullException(nameof(sink));
        _options = options ?? new ClientBridgeOptions();
        _defaultChannel = string.IsNullOrWhiteSpace(_options.DefaultChannel) ? null : _options.DefaultChannel.Trim();
        _contentRowMap = _options.ContentRowMap;
        string? configuredDigest = !string.IsNullOrWhiteSpace(_options.ExpectedContentRowMapDigest)
            ? _options.ExpectedContentRowMapDigest.Trim()
            : (!string.IsNullOrWhiteSpace(_options.ContentRowMap?.Digest) ? _options.ContentRowMap.Digest.Trim() : null);
        _expectedContentRowMapDigest = configuredDigest;
        _expectedGameplayContentDigest = !string.IsNullOrWhiteSpace(_options.ExpectedGameplayContentDigest)
            ? _options.ExpectedGameplayContentDigest.Trim()
            : (!string.IsNullOrWhiteSpace(_options.ContentRowMap?.GameplayDigest) ? _options.ContentRowMap.GameplayDigest.Trim() : null);
        if (_options.HostRulesetId > IRulesetRegistry.MaxRulesetId)
        {
            throw new ArgumentOutOfRangeException(nameof(options), $"HostRulesetId 0x{_options.HostRulesetId:X2} exceeds maximum 0x{IRulesetRegistry.MaxRulesetId:X2}.");
        }

        if (_options.MaxRulesetChunkPayloadBytes <= 0 || _options.MaxRulesetChunkPayloadBytes > ServerBridgeChunkCodec.MaxRulesetChunkPayloadBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(options), $"MaxRulesetChunkPayloadBytes must be in range 1..{ServerBridgeChunkCodec.MaxRulesetChunkPayloadBytes}.");
        }

        if (_options.MaxChatChunkPayloadBytes <= 0 || _options.MaxChatChunkPayloadBytes > ServerBridgeChunkCodec.MaxRulesetChunkPayloadBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(options), $"MaxChatChunkPayloadBytes must be in range 1..{ServerBridgeChunkCodec.MaxRulesetChunkPayloadBytes}.");
        }

        if (_options.MaxReassembledEnvelopeBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxReassembledEnvelopeBytes must be positive.");
        }

        if (_options.MaxPendingTransfers <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxPendingTransfers must be positive.");
        }

        if (_options.TransferTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "TransferTimeout must be positive.");
        }
    }

    /// <summary>Binds a server-loaded <see cref="ContentRowMap"/> and enforces its digest on future handshakes.</summary>
    public void SetExpectedContentRowMap(ContentRowMap? rowMap)
    {
        Volatile.Write(ref _contentRowMap, rowMap);
        Volatile.Write(ref _expectedContentRowMapDigest, string.IsNullOrWhiteSpace(rowMap?.Digest) ? null : rowMap.Digest.Trim());
        Volatile.Write(ref _expectedGameplayContentDigest, string.IsNullOrWhiteSpace(rowMap?.GameplayDigest) ? null : rowMap.GameplayDigest.Trim());
    }

    /// <summary>
    /// Sets or clears the expected SHA-256 <c>content-row-map.json</c> digest enforced during client handshakes.
    /// Also clears any previously configured expected gameplay content digest so callers cannot leave a stale value.
    /// </summary>
    public void SetExpectedContentRowMapDigest(string? digest)
    {
        Volatile.Write(ref _expectedContentRowMapDigest, string.IsNullOrWhiteSpace(digest) ? null : digest.Trim());
        Volatile.Write(ref _expectedGameplayContentDigest, null);
    }

    /// <summary>Sets or clears the expected gameplay content SHA-256 digest enforced during client handshakes.</summary>
    public void SetExpectedGameplayContentDigest(string? digest) =>
        Volatile.Write(ref _expectedGameplayContentDigest, string.IsNullOrWhiteSpace(digest) ? null : digest.Trim());

    /// <summary>
    /// Attaches this bridge to the process-wide cross-<c>AssemblyLoadContext</c> <see cref="GatewayBridgeBus"/> so
    /// multiple LocalExile server mods loaded simultaneously receive fanned-out <c>ClientHandshake</c>,
    /// <c>ClientUiEventNotification</c>, and mod-channel packets over <c>0x02CA</c> and <c>/nm</c> while emitting
    /// only a single deduplicated <see cref="ServerHandshake"/> on the wire.
    /// Dispose the returned handle when the mod unloads.
    /// </summary>
    /// <param name="ownerId">Unique LocalExile mod identifier (for example <c>mod.Manifest.Id</c>).</param>
    /// <param name="onGatewayContext">
    /// Optional callback invoked with <c>(connectionId, characterName, gatewayContext)</c> before this host process
    /// a fanned-out packet or chat command so the mod can register the live Gateway player and character binding.
    /// </param>
    /// <param name="domainKey">Optional isolated <see cref="AppDomain"/> slot key (defaults to <see cref="GatewayBridgeBus.DefaultDomainKey"/>).</param>
    /// <param name="onDispatchError">Optional callback invoked when any bus participant throws during fan-out.</param>
    public GatewayBridgeRegistration AttachToGatewayBus(
        string ownerId,
        Action<string, string?, object?>? onGatewayContext = null,
        string? domainKey = null,
        Action<string, Exception>? onDispatchError = null)
    {
        GatewayBridgeRegistration next = GatewayBridgeBus.Attach(this, ownerId, onGatewayContext, domainKey, onDispatchError);
        GatewayBridgeRegistration? previous = Interlocked.Exchange(ref _busRegistration, next);
        previous?.Dispose();
        return next;
    }

    internal void DetachBusRegistration(GatewayBridgeRegistration registration) =>
        Interlocked.CompareExchange(ref _busRegistration, null, registration);

    /// <summary>Gets or creates the <see cref="IClientSession"/> for <paramref name="connectionId"/>.</summary>
    public IClientSession For(string connectionId) => GetOrCreateSession(connectionId);

    /// <summary>Gets or creates the <see cref="IClientSession"/> for <paramref name="connectionId"/>.</summary>
    public IClientSession GetOrCreateSession(string connectionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        ClientSession session = _sessions.GetOrAdd(connectionId, id => new ClientSession(this, id, _options.DefaultTransport));
        if (!session.HasNativeHost && Volatile.Read(ref _busRegistration) is { } bus)
        {
            TryHydrateSessionFromBus(session, bus);
        }

        return session;
    }

    /// <summary>Returns <c>true</c> if <paramref name="connectionId"/> has completed a NativeMods client handshake.</summary>
    public bool IsClientReady(string connectionId) =>
        TryResolveExistingOrHydratedSession(connectionId) is { HasNativeHost: true };

    /// <summary>
    /// Returns <c>true</c> if <paramref name="connectionId"/> has completed a NativeMods handshake and
    /// reports <paramref name="modId"/> (and optional matching <paramref name="expectedPayloadHash"/>).
    /// </summary>
    public bool HasMod(string connectionId, string modId, string? expectedPayloadHash = null)
    {
        if (string.IsNullOrWhiteSpace(modId))
        {
            return false;
        }

        return TryResolveExistingOrHydratedSession(connectionId) is { } session && session.HasClientMod(modId, expectedPayloadHash);
    }

    /// <summary>Removes a closed connection's session state and closes any open server UI windows.</summary>
    public bool RemoveSession(string connectionId)
    {
        if (string.IsNullOrWhiteSpace(connectionId))
        {
            return false;
        }

        Volatile.Read(ref _busRegistration)?.ClearCachedHandshake(connectionId);
        if (_sessions.TryRemove(connectionId, out ClientSession? session))
        {
            session.CloseSessionNonBlocking();
            return true;
        }

        return false;
    }

    /// <summary>Removes a closed connection's session state and awaits closing any open server UI windows.</summary>
    public async Task<bool> RemoveSessionAsync(string connectionId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(connectionId))
        {
            return false;
        }

        Volatile.Read(ref _busRegistration)?.ClearCachedHandshake(connectionId);
        if (_sessions.TryRemove(connectionId, out ClientSession? session))
        {
            await session.CloseSessionAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }

        return false;
    }

    /// <summary>Subscribes a synchronous callback invoked when any client completes a NativeMods handshake.</summary>
    public IDisposable OnClientReady(Action<IClientSession> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return OnClientReady((session, _) =>
        {
            handler(session);
            return Task.CompletedTask;
        });
    }

    /// <summary>Subscribes an asynchronous callback invoked when any client completes a NativeMods handshake.</summary>
    public IDisposable OnClientReady(Func<IClientSession, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return OnClientReady((session, _) => handler(session));
    }

    /// <summary>Subscribes an asynchronous callback with cancellation support invoked when any client completes a NativeMods handshake.</summary>
    public IDisposable OnClientReady(Func<IClientSession, CancellationToken, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        lock (_gate)
        {
            _clientReadyHandlers.Add(handler);
        }

        return new Subscription(() =>
        {
            lock (_gate)
            {
                _clientReadyHandlers.Remove(handler);
            }
        });
    }

    /// <summary>
    /// Subscribes to incoming typed messages from any connected client on <paramref name="channel"/>.
    /// </summary>
    public IDisposable On<T>(string channel, Action<IClientSession, T> handler, string? messageType = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channel);
        ArgumentNullException.ThrowIfNull(handler);
        return RegisterGlobalHandler<T>(
            channel.ToLowerInvariant(),
            messageType,
            (session, payload, _) =>
            {
                handler(session, payload);
                return Task.CompletedTask;
            });
    }

    /// <summary>
    /// Subscribes asynchronously to incoming typed messages from any connected client on <paramref name="channel"/>.
    /// </summary>
    public IDisposable On<T>(string channel, Func<IClientSession, T, Task> handler, string? messageType = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channel);
        ArgumentNullException.ThrowIfNull(handler);
        return RegisterGlobalHandler<T>(
            channel.ToLowerInvariant(),
            messageType,
            (session, payload, _) => handler(session, payload));
    }

    /// <summary>
    /// Subscribes asynchronously with cancellation support to incoming typed messages from any connected client on <paramref name="channel"/>.
    /// </summary>
    public IDisposable On<T>(string channel, Func<IClientSession, T, CancellationToken, Task> handler, string? messageType = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channel);
        ArgumentNullException.ThrowIfNull(handler);
        return RegisterGlobalHandler<T>(channel.ToLowerInvariant(), messageType, handler);
    }

    /// <summary>
    /// Subscribes to incoming typed messages from any connected client across any channel.
    /// </summary>
    public IDisposable On<T>(Action<IClientSession, T> handler, string? messageType = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return RegisterGlobalHandler<T>(
            string.Empty,
            messageType,
            (session, payload, _) =>
            {
                handler(session, payload);
                return Task.CompletedTask;
            });
    }

    /// <summary>
    /// Subscribes asynchronously to incoming typed messages from any connected client across any channel.
    /// </summary>
    public IDisposable On<T>(Func<IClientSession, T, Task> handler, string? messageType = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return RegisterGlobalHandler<T>(
            string.Empty,
            messageType,
            (session, payload, _) => handler(session, payload));
    }

    /// <summary>
    /// Subscribes asynchronously with cancellation support to incoming typed messages from any connected client across any channel.
    /// </summary>
    public IDisposable On<T>(Func<IClientSession, T, CancellationToken, Task> handler, string? messageType = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return RegisterGlobalHandler<T>(string.Empty, messageType, handler);
    }

    private Subscription RegisterGlobalHandler<T>(
        string normalizedChannel,
        string? messageType,
        Func<IClientSession, T, CancellationToken, Task> handler)
    {
        string typeName = string.IsNullOrWhiteSpace(messageType) ? typeof(T).Name : messageType;
        var key = (normalizedChannel, typeName);
        Func<IClientSession, ModEnvelope, CancellationToken, Task> wrapper = (session, env, ct) =>
        {
            T payload = MessageCodec.DeserializePayload<T>(env);
            return handler(session, payload, ct);
        };

        lock (_gate)
        {
            if (!_globalHandlers.TryGetValue(key, out List<Func<IClientSession, ModEnvelope, CancellationToken, Task>>? list))
            {
                list = [];
                _globalHandlers[key] = list;
            }

            list.Add(wrapper);
        }

        return new Subscription(() =>
        {
            lock (_gate)
            {
                if (_globalHandlers.TryGetValue(key, out List<Func<IClientSession, ModEnvelope, CancellationToken, Task>>? list))
                {
                    list.Remove(wrapper);
                    if (list.Count == 0)
                    {
                        _globalHandlers.Remove(key);
                    }
                }
            }
        });
    }

    /// <summary>Sends a typed message to <paramref name="connectionId"/> on <paramref name="channel"/>.</summary>
    public Task SendAsync<T>(string connectionId, string channel, T message, string? messageType = null, CancellationToken cancellationToken = default) =>
        GetOrCreateSession(connectionId).SendAsync(channel, message, messageType, cancellationToken);

    /// <summary>Sends a typed message to <paramref name="connectionId"/> using <see cref="DefaultChannel"/> (or <see cref="HostChannelId"/>).</summary>
    public Task SendAsync<T>(string connectionId, T message, CancellationToken cancellationToken = default) =>
        GetOrCreateSession(connectionId).SendAsync(ResolveDefaultChannel(), message, messageType: null, cancellationToken);

    /// <summary>
    /// Attempts to send a typed message to an existing, handshake-ready <paramref name="connectionId"/> on <paramref name="channel"/>.
    /// Returns <c>false</c> without throwing if the session does not exist or is not ready.
    /// </summary>
    public async Task<bool> TrySendAsync<T>(string connectionId, string channel, T message, string? messageType = null, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            TryResolveExistingOrHydratedSession(connectionId) is not { HasNativeHost: true, IsClosed: false } session)
        {
            return false;
        }

        return await session.TryQueueOrSendEnvelopeAsync(channel, message, messageType, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Attempts to send a typed message to an existing, handshake-ready <paramref name="connectionId"/> using <see cref="DefaultChannel"/>.
    /// Returns <c>false</c> without throwing if the session does not exist or is not ready.
    /// </summary>
    public Task<bool> TrySendAsync<T>(string connectionId, T message, CancellationToken cancellationToken = default) =>
        TrySendAsync(connectionId, ResolveDefaultChannel(), message, messageType: null, cancellationToken);

    /// <summary>Displays a NativeMods HUD toast notification on <paramref name="connectionId"/>.</summary>
    public Task ShowToastAsync(
        string connectionId,
        string title,
        string message,
        ToastSeverity severity = ToastSeverity.Info,
        int durationMs = 4000,
        CancellationToken cancellationToken = default) =>
        GetOrCreateSession(connectionId).ShowToastAsync(title, message, severity, durationMs, cancellationToken);

    /// <summary>Queries the current active screen, open panels, active stash tab, and map tier on <paramref name="connectionId"/>.</summary>
    public Task<ClientScreenStateSnapshot> QueryScreenStateAsync(
        string connectionId,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        GetOrCreateSession(connectionId).QueryScreenStateAsync(timeout, cancellationToken);

    /// <summary>Queries the currently hovered control, hovered item, and cursor item on <paramref name="connectionId"/>.</summary>
    public Task<ClientHoverStateSnapshot> QueryHoverStateAsync(
        string connectionId,
        bool refresh = true,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        GetOrCreateSession(connectionId).QueryHoverStateAsync(refresh, timeout, cancellationToken);

    /// <summary>Queries all currently filter-visible ground items on <paramref name="connectionId"/>.</summary>
    public Task<IReadOnlyList<ClientWorldEntitySnapshot>> QueryVisibleGroundItemsAsync(
        string connectionId,
        float? maxDistance = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        GetOrCreateSession(connectionId).QueryVisibleGroundItemsAsync(maxDistance, timeout, cancellationToken);

    /// <summary>Queries live world entities on <paramref name="connectionId"/>.</summary>
    public Task<IReadOnlyList<ClientWorldEntitySnapshot>> QueryWorldEntitiesAsync(
        string connectionId,
        ClientWorldEntityQuery? query = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        GetOrCreateSession(connectionId).QueryWorldEntitiesAsync(query, timeout, cancellationToken);

    /// <summary>Queries the local player entity snapshot on <paramref name="connectionId"/>.</summary>
    public Task<ClientWorldEntitySnapshot?> QueryLocalPlayerAsync(
        string connectionId,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        GetOrCreateSession(connectionId).QueryLocalPlayerAsync(timeout, cancellationToken);

    /// <summary>Queries all live numeric stats on an entity (or local player when <paramref name="entityId"/> is <c>0</c>) on <paramref name="connectionId"/>.</summary>
    public Task<ClientEntityStatsSnapshot> QueryEntityStatsAsync(
        string connectionId,
        uint entityId = 0,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        GetOrCreateSession(connectionId).QueryEntityStatsAsync(entityId, timeout, cancellationToken);

    /// <summary>Queries a single live numeric stat on an entity (or local player when <paramref name="entityId"/> is <c>0</c>) on <paramref name="connectionId"/>.</summary>
    public Task<ClientStatValueSnapshot> QueryStatAsync(
        string connectionId,
        int statId,
        uint entityId = 0,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        GetOrCreateSession(connectionId).QueryStatAsync(statId, entityId, timeout, cancellationToken);

    /// <summary>Queries the currently loaded game area metadata on <paramref name="connectionId"/>.</summary>
    public Task<AreaInfo?> QueryAreaInfoAsync(
        string connectionId,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        GetOrCreateSession(connectionId).QueryAreaInfoAsync(timeout, cancellationToken);

    /// <summary>Queries the active item-filter state on <paramref name="connectionId"/>.</summary>
    public Task<ItemFilterState> QueryItemFilterStateAsync(
        string connectionId,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        GetOrCreateSession(connectionId).QueryItemFilterStateAsync(timeout, cancellationToken);

    /// <summary>Triggers a game-thread reload of the currently selected item filter on <paramref name="connectionId"/>.</summary>
    public Task<bool> ReloadItemFilterAsync(
        string connectionId,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        GetOrCreateSession(connectionId).ReloadItemFilterAsync(timeout, cancellationToken);

    /// <summary>Evaluates a world-item or item entity against the active item filter on <paramref name="connectionId"/>.</summary>
    public Task<ItemFilterResult> EvaluateWorldItemFilterAsync(
        string connectionId,
        uint entityId,
        bool liveEvaluate = false,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        GetOrCreateSession(connectionId).EvaluateWorldItemFilterAsync(entityId, liveEvaluate, timeout, cancellationToken);

    /// <summary>Queries the active in-game camera state on <paramref name="connectionId"/>.</summary>
    public Task<CameraState> QueryCameraStateAsync(
        string connectionId,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        GetOrCreateSession(connectionId).QueryCameraStateAsync(timeout, cancellationToken);

    /// <summary>Sets or clears a server-owned camera zoom override on <paramref name="connectionId"/> (auto-restored on disconnect/dispose).</summary>
    public Task SetCameraZoomOverrideAsync(
        string connectionId,
        float? zoomOverride,
        CancellationToken cancellationToken = default) =>
        GetOrCreateSession(connectionId).SetCameraZoomOverrideAsync(zoomOverride, cancellationToken);

    /// <summary>Queries a player's loot allocation key (<c>Player+0x188</c>) on <paramref name="connectionId"/>.</summary>
    public Task<uint> QueryPlayerAllocationKeyAsync(
        string connectionId,
        uint entityId = 0,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        GetOrCreateSession(connectionId).QueryPlayerAllocationKeyAsync(entityId, timeout, cancellationToken);

    /// <summary>Queries ground <c>WorldItem</c> loot allocation state on <paramref name="connectionId"/>.</summary>
    public Task<WorldItemAllocationInfo?> QueryWorldItemAllocationAsync(
        string connectionId,
        uint entityId,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        GetOrCreateSession(connectionId).QueryWorldItemAllocationAsync(entityId, timeout, cancellationToken);

    /// <summary>Queries full Life/Mana/Energy Shield pool snapshots and corpse flags for an entity on <paramref name="connectionId"/>.</summary>
    public Task<EntityLifePoolsSnapshot?> QueryEntityLifePoolsAsync(
        string connectionId,
        uint entityId = 0,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        GetOrCreateSession(connectionId).QueryEntityLifePoolsAsync(entityId, timeout, cancellationToken);

    /// <summary>Queries whether a quest flag or league quest flag is set on a player entity on <paramref name="connectionId"/>.</summary>
    public Task<bool> QueryPlayerQuestFlagAsync(
        string connectionId,
        uint flagId,
        bool isLeagueFlag = false,
        uint entityId = 0,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        GetOrCreateSession(connectionId).QueryPlayerQuestFlagAsync(flagId, isLeagueFlag, entityId, timeout, cancellationToken);

    /// <summary>Queries all active quest flag IDs or league quest flag IDs on a player entity on <paramref name="connectionId"/>.</summary>
    public Task<IReadOnlyList<uint>> QueryPlayerQuestFlagsAsync(
        string connectionId,
        bool isLeagueFlag = false,
        uint entityId = 0,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        GetOrCreateSession(connectionId).QueryPlayerQuestFlagsAsync(isLeagueFlag, entityId, timeout, cancellationToken);

    /// <summary>Returns a scoped <see cref="IServerModChannel"/> bound to <paramref name="channelId"/> on <paramref name="connectionId"/>.</summary>
    public IServerModChannel GetChannel(string connectionId, string channelId) =>
        GetOrCreateSession(connectionId).GetChannel(channelId);

    /// <summary>Sends a correlated RPC request on <paramref name="channel"/> to <paramref name="connectionId"/> and awaits the typed response.</summary>
    public Task<TResp> RequestAsync<TReq, TResp>(
        string connectionId,
        string channel,
        TReq request,
        TimeSpan? timeout = null,
        string? requestMessageType = null,
        string? responseMessageType = null,
        CancellationToken cancellationToken = default) =>
        GetOrCreateSession(connectionId).RequestAsync<TReq, TResp>(channel, request, timeout, requestMessageType, responseMessageType, cancellationToken);

    /// <summary>Sends a correlated RPC request on <see cref="DefaultChannel"/> to <paramref name="connectionId"/> and awaits the typed response.</summary>
    public Task<TResp> RequestAsync<TReq, TResp>(
        string connectionId,
        TReq request,
        TimeSpan? timeout = null,
        string? requestMessageType = null,
        string? responseMessageType = null,
        CancellationToken cancellationToken = default) =>
        GetOrCreateSession(connectionId).RequestAsync<TReq, TResp>(ResolveDefaultChannel(), request, timeout, requestMessageType, responseMessageType, cancellationToken);

    /// <summary>Queries the client's Dear ImGui <see cref="OverlayState"/> snapshot on <paramref name="connectionId"/>.</summary>
    public Task<OverlayState> QueryOverlayStateAsync(string connectionId, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        GetOrCreateSession(connectionId).QueryOverlayStateAsync(timeout, cancellationToken);

    /// <summary>Captures a backbuffer PNG screenshot from <paramref name="connectionId"/>.</summary>
    public Task<ClientScreenshotResult> CaptureScreenshotAsync(string connectionId, bool includeOverlay = true, int timeoutMs = 3000, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        GetOrCreateSession(connectionId).CaptureScreenshotAsync(includeOverlay, timeoutMs, timeout, cancellationToken);

    /// <summary>Queries all items inside <paramref name="inventoryId"/> on <paramref name="connectionId"/>.</summary>
    public Task<ClientInventorySnapshot> QueryInventoryItemsAsync(string connectionId, uint inventoryId, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        GetOrCreateSession(connectionId).QueryInventoryItemsAsync(inventoryId, timeout, cancellationToken);

    /// <summary>Queries all stash tabs visible on <paramref name="connectionId"/>.</summary>
    public Task<IReadOnlyList<StashTabInfo>> QueryStashTabsAsync(string connectionId, bool includeGuild = false, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        GetOrCreateSession(connectionId).QueryStashTabsAsync(includeGuild, timeout, cancellationToken);

    /// <summary>Queries deep item details for an item on <paramref name="connectionId"/>.</summary>
    public Task<ClientItemDetailsSnapshot?> QueryItemDetailsAsync(string connectionId, uint inventoryId, uint itemId, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        GetOrCreateSession(connectionId).QueryItemDetailsAsync(inventoryId, itemId, timeout, cancellationToken);

    /// <summary>Queries active buffs, debuffs, and flasks on an entity (or local player when <paramref name="entityId"/> is <c>0</c>) on <paramref name="connectionId"/>.</summary>
    public Task<IReadOnlyList<ClientBuffSnapshot>> QueryEntityBuffsAsync(string connectionId, uint entityId = 0, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        GetOrCreateSession(connectionId).QueryEntityBuffsAsync(entityId, timeout, cancellationToken);

    /// <summary>Queries player character identity, class/ascendancy, level/XP, and death state on <paramref name="connectionId"/>.</summary>
    public Task<ClientPlayerIdentitySnapshot?> QueryPlayerIdentityAsync(string connectionId, uint entityId = 0, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        GetOrCreateSession(connectionId).QueryPlayerIdentityAsync(entityId, timeout, cancellationToken);

    /// <summary>Queries actor skills, cooldowns, and deployed objects on <paramref name="connectionId"/>.</summary>
    public Task<ClientActorSkillsSnapshot?> QueryActorSkillsAsync(string connectionId, uint entityId = 0, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        GetOrCreateSession(connectionId).QueryActorSkillsAsync(entityId, timeout, cancellationToken);

    /// <summary>Queries the active area terrain walkability grid and minimap icons on <paramref name="connectionId"/>.</summary>
    public Task<ClientTerrainGridSnapshot?> QueryTerrainGridAsync(string connectionId, bool includeMinimapIcons = true, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        GetOrCreateSession(connectionId).QueryTerrainGridAsync(includeMinimapIcons, timeout, cancellationToken);

    /// <summary>Queries allocated passive or Atlas passive tree nodes on <paramref name="connectionId"/>.</summary>
    public Task<ClientPassiveTreeSnapshot> QueryAllocatedPassivesAsync(string connectionId, bool atlasTree = false, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        GetOrCreateSession(connectionId).QueryAllocatedPassivesAsync(atlasTree, timeout, cancellationToken);

    /// <summary>Queries the world entity currently hovered under the cursor on <paramref name="connectionId"/>.</summary>
    public Task<ClientWorldEntitySnapshot?> QueryHoveredWorldEntityAsync(string connectionId, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        GetOrCreateSession(connectionId).QueryHoveredWorldEntityAsync(timeout, cancellationToken);

    /// <summary>Reads the OS clipboard text from <paramref name="connectionId"/>.</summary>
    public Task<string?> GetClipboardTextAsync(string connectionId, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        GetOrCreateSession(connectionId).GetClipboardTextAsync(timeout, cancellationToken);

    /// <summary>Writes text to the OS clipboard on <paramref name="connectionId"/>.</summary>
    public Task SetClipboardTextAsync(string connectionId, string text, CancellationToken cancellationToken = default) =>
        GetOrCreateSession(connectionId).SetClipboardTextAsync(text, cancellationToken);

    internal string ResolveDefaultChannel() => DefaultChannel ?? MessageCodec.SystemChannel;

    /// <summary>
    /// Handles an incoming decoded <see cref="ModEnvelope"/> directly (useful for standalone tests and custom transports).
    /// When attached via <see cref="AttachToGatewayBus"/> and within the ruleset payload limit, fans out via the shared bus.
    /// </summary>
    public async Task<bool> HandleIncomingEnvelopeAsync(
        string connectionId,
        ModEnvelope envelope,
        string? characterName = null,
        object? gatewayContext = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        ArgumentNullException.ThrowIfNull(envelope);

        if (Volatile.Read(ref _busRegistration) is { } bus)
        {
            byte[] encoded = MessageCodec.EncodeEnvelope(envelope);
            if (encoded.Length <= MessageCodec.MaxRulesetPayloadBytes)
            {
                byte[] body = MessageCodec.EncodeRulesetBody(_options.HostRulesetId, encoded);
                return await bus.DispatchPacketAsync(
                    connectionId,
                    IOpcodeRegistry.ClientRulesetOpcode,
                    body,
                    characterName,
                    gatewayContext,
                    cancellationToken).ConfigureAwait(false);
            }

            uint transferId = NextTransferId();
            byte[][] chunks = ServerBridgeChunkCodec.SplitEnvelopeBytes(encoded, transferId, _options.MaxRulesetChunkPayloadBytes);
            bool anyHandled = false;
            foreach (byte[] chunkFrame in chunks)
            {
                byte[] body = MessageCodec.EncodeRulesetBody(_options.HostRulesetId, chunkFrame);
                if (await bus.DispatchPacketAsync(
                    connectionId,
                    IOpcodeRegistry.ClientRulesetOpcode,
                    body,
                    characterName,
                    gatewayContext,
                    cancellationToken).ConfigureAwait(false))
                {
                    anyHandled = true;
                }
            }

            return anyHandled;
        }

        ClientSession session = (ClientSession)GetOrCreateSession(connectionId);
        int result = await DispatchIncomingEnvelopeAsync(
            session,
            envelope,
            suppressServerHandshakeReply: false,
            mergedRequiredMods: null,
            mergedCapabilities: null,
            onServerHandshakeSent: null,
            cancellationToken).ConfigureAwait(false);
        return (result & GatewayBridgeBus.ResultHandled) != 0;
    }

    /// <summary>
    /// Handles an incoming C→S packet from LocalExile's <c>GameEvents.Packet(0x02CA)</c> hook.
    /// When attached via <see cref="AttachToGatewayBus"/>, fans out across all loaded mods' bridges
    /// (across separate <c>AssemblyLoadContext</c>s) and deduplicates <see cref="ServerHandshake"/> replies.
    /// Returns <c>true</c> if the packet belonged to NativeMods and was consumed; <c>false</c> so stock handlers continue running.
    /// </summary>
    /// <param name="connectionId">Source player connection identifier.</param>
    /// <param name="opcode">Incoming wire opcode (expected <c>0x02CA</c> for C→S ruleset traffic).</param>
    /// <param name="payload">Packet body bytes (without the 2-byte opcode prefix: <c>[u8 rulesetId][compact-uint len][envelope]</c>).</param>
    /// <param name="cancellationToken">Optional cancellation token.</param>
    public Task<bool> HandleIncomingPacketAsync(
        string connectionId,
        ushort opcode,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken = default) =>
        HandleIncomingPacketAsync(connectionId, opcode, payload, characterName: null, gatewayContext: null, cancellationToken);

    /// <summary>
    /// Handles an incoming C→S packet from LocalExile's <c>GameEvents.Packet(0x02CA)</c> hook,
    /// propagating optional <paramref name="characterName"/> and live Gateway <paramref name="gatewayContext"/>
    /// (for example the live <c>Player</c> instance) to every mod attached to the <see cref="GatewayBridgeBus"/>.
    /// </summary>
    /// <param name="connectionId">Source player connection identifier.</param>
    /// <param name="opcode">Incoming wire opcode (expected <c>0x02CA</c> for C→S ruleset traffic).</param>
    /// <param name="payload">Packet body bytes (without the 2-byte opcode prefix).</param>
    /// <param name="characterName">Optional active character name associated with <paramref name="connectionId"/>.</param>
    /// <param name="gatewayContext">Optional live Gateway context object (such as <c>Player</c>) passed to each bus participant.</param>
    /// <param name="cancellationToken">Optional cancellation token.</param>
    public async Task<bool> HandleIncomingPacketAsync(
        string connectionId,
        ushort opcode,
        ReadOnlyMemory<byte> payload,
        string? characterName,
        object? gatewayContext = null,
        CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _busRegistration) is { } bus)
        {
            return await bus.DispatchPacketAsync(
                connectionId,
                opcode,
                payload,
                characterName,
                gatewayContext,
                cancellationToken).ConfigureAwait(false);
        }

        int result = await HandleIncomingPacketLocalAsync(
            connectionId,
            opcode,
            payload,
            suppressServerHandshakeReply: false,
            mergedRequiredMods: null,
            mergedCapabilities: null,
            onServerHandshakeSent: null,
            cancellationToken).ConfigureAwait(false);
        return (result & GatewayBridgeBus.ResultHandled) != 0;
    }

    /// <summary>
    /// Handles an incoming C→S chat command line (<c>/nm env &lt;base64&gt;</c>) for the chat fallback transport.
    /// When attached via <see cref="AttachToGatewayBus"/>, fans out across all loaded mods' bridges
    /// and deduplicates <see cref="ServerHandshake"/> replies.
    /// Returns <c>true</c> if the command was a NativeMods envelope and was consumed.
    /// </summary>
    public Task<bool> HandleIncomingChatCommandAsync(
        string connectionId,
        string commandLine,
        CancellationToken cancellationToken = default) =>
        HandleIncomingChatCommandAsync(connectionId, commandLine, characterName: null, gatewayContext: null, cancellationToken);

    /// <summary>
    /// Handles an incoming C→S chat command line (<c>/nm env &lt;base64&gt;</c>), propagating optional
    /// <paramref name="characterName"/> and live Gateway <paramref name="gatewayContext"/> to every mod
    /// attached to the <see cref="GatewayBridgeBus"/>.
    /// </summary>
    public async Task<bool> HandleIncomingChatCommandAsync(
        string connectionId,
        string commandLine,
        string? characterName,
        object? gatewayContext = null,
        CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _busRegistration) is { } bus)
        {
            return await bus.DispatchChatCommandAsync(
                connectionId,
                commandLine,
                characterName,
                gatewayContext,
                cancellationToken).ConfigureAwait(false);
        }

        int result = await HandleIncomingChatCommandLocalAsync(
            connectionId,
            commandLine,
            suppressServerHandshakeReply: false,
            mergedRequiredMods: null,
            mergedCapabilities: null,
            onServerHandshakeSent: null,
            cancellationToken).ConfigureAwait(false);
        return (result & GatewayBridgeBus.ResultHandled) != 0;
    }

    internal async Task<int> HandleIncomingPacketLocalAsync(
        string connectionId,
        ushort opcode,
        ReadOnlyMemory<byte> payload,
        bool suppressServerHandshakeReply,
        IReadOnlyList<string>? mergedRequiredMods,
        IReadOnlyList<string>? mergedCapabilities,
        Action? onServerHandshakeSent,
        CancellationToken cancellationToken)
    {
        if (opcode != IOpcodeRegistry.ClientRulesetOpcode)
        {
            return GatewayBridgeBus.ResultNone;
        }

        if (!MessageCodec.TryDecodeRulesetBody(payload, out byte rulesetId, out ReadOnlyMemory<byte> inner)
            || rulesetId != _options.HostRulesetId)
        {
            return GatewayBridgeBus.ResultNone;
        }

        if (ServerBridgeChunkCodec.IsChunkFrame(inner.Span))
        {
            ClientSession chunkSession = (ClientSession)GetOrCreateSession(connectionId);
            chunkSession.SetActiveTransport(NetTransportKind.HostRuleset);
            if (!chunkSession.ChunkReassembler.TryFeedChunk(inner, out byte[]? reassembled))
            {
                ReportHandlerError(
                    $"ChunkReassembler({connectionId})",
                    new InvalidDataException("Dropped malformed or overflowed ruleset NMCK chunk frame."));
                return GatewayBridgeBus.ResultNone;
            }

            if (reassembled is null)
            {
                return GatewayBridgeBus.ResultHandled;
            }

            inner = reassembled;
        }

        ModEnvelope envelope;
        try
        {
            envelope = MessageCodec.DecodeEnvelope(inner.Span);
        }
        catch (InvalidDataException)
        {
            return GatewayBridgeBus.ResultNone;
        }

        ClientSession session = (ClientSession)GetOrCreateSession(connectionId);
        session.SetActiveTransport(NetTransportKind.HostRuleset);
        return await DispatchIncomingEnvelopeAsync(
            session,
            envelope,
            suppressServerHandshakeReply,
            mergedRequiredMods,
            mergedCapabilities,
            onServerHandshakeSent,
            cancellationToken).ConfigureAwait(false);
    }

    internal async Task<int> HandleIncomingChatCommandLocalAsync(
        string connectionId,
        string commandLine,
        bool suppressServerHandshakeReply,
        IReadOnlyList<string>? mergedRequiredMods,
        IReadOnlyList<string>? mergedCapabilities,
        Action? onServerHandshakeSent,
        CancellationToken cancellationToken)
    {
        if (!MessageCodec.TryDecodeClientChatEnvelope(commandLine, out ModEnvelope? envelope) || envelope is null)
        {
            if (!ServerBridgeChunkCodec.TryDecodeClientChatChunk(commandLine, out byte[] chunkFrame))
            {
                return GatewayBridgeBus.ResultNone;
            }

            ClientSession chunkSession = (ClientSession)GetOrCreateSession(connectionId);
            chunkSession.SetActiveTransport(NetTransportKind.ChatFallback);
            if (!chunkSession.ChunkReassembler.TryFeedChunk(chunkFrame, out byte[]? reassembled))
            {
                ReportHandlerError(
                    $"ChunkReassembler({connectionId})",
                    new InvalidDataException("Dropped malformed or overflowed chat NMCK chunk frame."));
                return GatewayBridgeBus.ResultNone;
            }

            if (reassembled is null)
            {
                return GatewayBridgeBus.ResultHandled;
            }

            try
            {
                envelope = MessageCodec.DecodeEnvelope(reassembled);
            }
            catch (InvalidDataException)
            {
                return GatewayBridgeBus.ResultNone;
            }
        }

        ClientSession session = (ClientSession)GetOrCreateSession(connectionId);
        session.SetActiveTransport(NetTransportKind.ChatFallback);
        return await DispatchIncomingEnvelopeAsync(
            session,
            envelope,
            suppressServerHandshakeReply,
            mergedRequiredMods,
            mergedCapabilities,
            onServerHandshakeSent,
            cancellationToken).ConfigureAwait(false);
    }

    private ClientSession? TryResolveExistingOrHydratedSession(string connectionId)
    {
        if (string.IsNullOrWhiteSpace(connectionId))
        {
            return null;
        }

        if (_sessions.TryGetValue(connectionId, out ClientSession? existing))
        {
            if (!existing.HasNativeHost && Volatile.Read(ref _busRegistration) is { } existingBus)
            {
                TryHydrateSessionFromBus(existing, existingBus);
            }

            return existing;
        }

        if (Volatile.Read(ref _busRegistration) is { } bus &&
            bus.TryGetCachedHandshake(connectionId, _options.HostRulesetId, out _, out _))
        {
            return (ClientSession)GetOrCreateSession(connectionId);
        }

        return null;
    }

    private void TryHydrateSessionFromBus(ClientSession session, GatewayBridgeRegistration bus)
    {
        if (!bus.TryGetCachedHandshake(session.ConnectionId, _options.HostRulesetId, out byte[] rawEnvelope, out bool isChatFallback))
        {
            return;
        }

        try
        {
            ModEnvelope envelope = MessageCodec.DecodeEnvelope(rawEnvelope);
            ClientHandshake handshake = MessageCodec.DeserializePayload<ClientHandshake>(envelope);
            session.TryApplyCachedHandshake(
                isChatFallback ? NetTransportKind.ChatFallback : NetTransportKind.HostRuleset,
                handshake);
        }
        catch (Exception)
        {
            // Ignore malformed cached handshake payloads; live handshake will still apply normally.
        }
    }

    internal void AppendEncodedBatchItems(ClientSession session, ModEnvelope envelope, List<GatewayBatchItem> target)
    {
        byte[] inner = MessageCodec.EncodeEnvelope(envelope);

        if (session.ActiveTransport == NetTransportKind.ChatFallback)
        {
            if (inner.Length <= _options.MaxChatChunkPayloadBytes)
            {
                string line = $"{MessageCodec.ServerChatPrefix}env {Convert.ToBase64String(inner)}";
                target.Add(new GatewayBatchItem(IsChatReply: true, Opcode: 0, Payload: ReadOnlyMemory<byte>.Empty, ChatText: line));
                return;
            }

            uint transferId = NextTransferId();
            byte[][] chunks = ServerBridgeChunkCodec.SplitEnvelopeBytes(inner, transferId, _options.MaxChatChunkPayloadBytes);
            foreach (byte[] chunkFrame in chunks)
            {
                string line = ServerBridgeChunkCodec.EncodeServerChatChunk(chunkFrame);
                target.Add(new GatewayBatchItem(IsChatReply: true, Opcode: 0, Payload: ReadOnlyMemory<byte>.Empty, ChatText: line));
            }

            return;
        }

        if (inner.Length <= MessageCodec.MaxRulesetPayloadBytes)
        {
            byte[] rulesetBody = MessageCodec.EncodeRulesetBody(_options.HostRulesetId, inner);
            target.Add(new GatewayBatchItem(IsChatReply: false, Opcode: IOpcodeRegistry.ServerRulesetOpcode, Payload: rulesetBody, ChatText: null));
            return;
        }

        uint rulesetTransferId = NextTransferId();
        byte[][] rulesetChunks = ServerBridgeChunkCodec.SplitEnvelopeBytes(inner, rulesetTransferId, _options.MaxRulesetChunkPayloadBytes);
        foreach (byte[] chunkFrame in rulesetChunks)
        {
            byte[] rulesetBody = MessageCodec.EncodeRulesetBody(_options.HostRulesetId, chunkFrame);
            target.Add(new GatewayBatchItem(IsChatReply: false, Opcode: IOpcodeRegistry.ServerRulesetOpcode, Payload: rulesetBody, ChatText: null));
        }
    }

    internal async Task SendEnvelopeAsync(ClientSession session, ModEnvelope envelope, CancellationToken cancellationToken)
    {
        var items = new List<GatewayBatchItem>(1);
        AppendEncodedBatchItems(session, envelope, items);
        if (items.Count == 1)
        {
            GatewayBatchItem item = items[0];
            if (item.IsChatReply)
            {
                await _sink.SendChatReplyAsync(session.ConnectionId, item.ChatText ?? string.Empty, cancellationToken).ConfigureAwait(false);
                return;
            }

            await _sink.SendPacketAsync(session.ConnectionId, item.Opcode, item.Payload, cancellationToken).ConfigureAwait(false);
            return;
        }

        await SendBatchItemsAsync(session, items, cancellationToken).ConfigureAwait(false);
    }

    internal uint NextTransferId()
    {
        uint id = Interlocked.Increment(ref _transferId);
        return id == 0 ? Interlocked.Increment(ref _transferId) : id;
    }

    internal async Task SendBatchItemsAsync(ClientSession session, IReadOnlyList<GatewayBatchItem> items, CancellationToken cancellationToken)
    {
        if (items.Count == 0)
        {
            return;
        }

        if (_sink is IBatchingGatewayPacketSink batchingSink)
        {
            await batchingSink.SendBatchAsync(session.ConnectionId, items, cancellationToken).ConfigureAwait(false);
            return;
        }

        foreach (GatewayBatchItem item in items)
        {
            if (item.IsChatReply)
            {
                await _sink.SendChatReplyAsync(session.ConnectionId, item.ChatText ?? string.Empty, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await _sink.SendPacketAsync(session.ConnectionId, item.Opcode, item.Payload, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    internal long NextSequence() => Interlocked.Increment(ref _sequence);

    internal void ReportHandlerError(string source, Exception exception)
    {
        if (HandlerError is { } errorEvent)
        {
            foreach (Delegate del in errorEvent.GetInvocationList())
            {
                try
                {
                    ((Action<string, Exception>)del)(source, exception);
                }
                catch
                {
                    // Never allow error subscriber exceptions to abort dispatch.
                }
            }
        }

        Trace.TraceWarning($"[ClientBridgeHost] Handler error in '{source}': {exception}");
    }

    private async Task<int> DispatchIncomingEnvelopeAsync(
        ClientSession session,
        ModEnvelope envelope,
        bool suppressServerHandshakeReply,
        IReadOnlyList<string>? mergedRequiredMods,
        IReadOnlyList<string>? mergedCapabilities,
        Action? onServerHandshakeSent,
        CancellationToken cancellationToken)
    {
        if (MessageReceived is { } msgReceived)
        {
            foreach (Delegate del in msgReceived.GetInvocationList())
            {
                try
                {
                    ((Action<IClientSession, ModEnvelope>)del)(session, envelope);
                }
                catch (Exception ex)
                {
                    ReportHandlerError($"MessageReceived({envelope.Channel}/{envelope.MessageType})", ex);
                }
            }
        }

        if (string.Equals(envelope.Channel, MessageCodec.SystemChannel, StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(envelope.MessageType, nameof(ClientHandshake), StringComparison.Ordinal))
            {
                ClientHandshake handshake = MessageCodec.DeserializePayload<ClientHandshake>(envelope);
                session.ApplyHandshake(handshake);
                VerifyContentRowMapDigest(session, handshake);

                int flags = GatewayBridgeBus.ResultHandled | GatewayBridgeBus.ResultWasClientHandshake;
                if (!suppressServerHandshakeReply)
                {
                    var reply = new ServerHandshake(
                        ServerVersion: _options.ServerVersion,
                        BridgeVersion: _options.BridgeVersion,
                        ProtocolVersion: Sdk.SdkVersion.ProtocolVersion,
                        HostRulesetId: _options.HostRulesetId,
                        PreferredTransport: session.ActiveTransport,
                        RequiredMods: mergedRequiredMods ?? _options.RequiredMods,
                        ServerCapabilities: mergedCapabilities ?? _options.ServerCapabilities,
                        ExpectedContentRowMapDigest: ExpectedContentRowMapDigest)
                    {
                        ExpectedGameplayContentDigest = ExpectedGameplayContentDigest,
                        ExpectedAreaRowsDigest = _options.ExpectedAreaRowsDigest ?? ContentRowMap?.AreaRowsDigest,
                    };

                    await session.SendDirectAsync(MessageCodec.SystemChannel, reply, messageType: null, cancellationToken).ConfigureAwait(false);
                    onServerHandshakeSent?.Invoke();
                    flags |= GatewayBridgeBus.ResultSentServerHandshake;
                }

                await DispatchClientReadyAsync(session, cancellationToken).ConfigureAwait(false);
                return flags;
            }

            if (string.Equals(envelope.MessageType, nameof(ClientUiEventNotification), StringComparison.Ordinal))
            {
                ClientUiEventNotification uiEvent = MessageCodec.DeserializePayload<ClientUiEventNotification>(envelope);
                await session.DispatchUiEventAsync(uiEvent, cancellationToken).ConfigureAwait(false);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.SlotButtonClick, StringComparison.Ordinal))
            {
                Tier1SlotButtonClickPayload click = MessageCodec.DeserializePayload<Tier1SlotButtonClickPayload>(envelope);
                await session.DispatchTier1SlotButtonClickAsync(click, cancellationToken).ConfigureAwait(false);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.HotkeyTriggered, StringComparison.Ordinal))
            {
                ClientHotkeyTriggeredEvent hotkeyEvt = MessageCodec.DeserializePayload<ClientHotkeyTriggeredEvent>(envelope);
                await session.DispatchTier1HotkeyTriggeredAsync(hotkeyEvt, cancellationToken).ConfigureAwait(false);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.ScreenStateResponse, StringComparison.Ordinal))
            {
                Tier1ScreenStateResponsePayload screenResp = MessageCodec.DeserializePayload<Tier1ScreenStateResponsePayload>(envelope);
                session.HandleTier1ScreenStateResponse(screenResp);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.HoverStateResponse, StringComparison.Ordinal))
            {
                Tier1HoverStateResponsePayload hoverResp = MessageCodec.DeserializePayload<Tier1HoverStateResponsePayload>(envelope);
                session.HandleTier1HoverStateResponse(hoverResp);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.ScreenStateChanged, StringComparison.Ordinal))
            {
                ClientScreenChangedEvent screenChanged = MessageCodec.DeserializePayload<ClientScreenChangedEvent>(envelope);
                await session.DispatchTier1ScreenChangedAsync(screenChanged, cancellationToken).ConfigureAwait(false);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.HoverStateChanged, StringComparison.Ordinal))
            {
                ClientHoverStateSnapshot hoverChanged = MessageCodec.DeserializePayload<ClientHoverStateSnapshot>(envelope);
                await session.DispatchTier1HoverChangedAsync(hoverChanged, cancellationToken).ConfigureAwait(false);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.WorldEntitiesResponse, StringComparison.Ordinal))
            {
                Tier1WorldEntitiesResponsePayload worldResp = MessageCodec.DeserializePayload<Tier1WorldEntitiesResponsePayload>(envelope);
                session.HandleTier1WorldEntitiesResponse(worldResp);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.LocalPlayerResponse, StringComparison.Ordinal))
            {
                Tier1LocalPlayerResponsePayload playerResp = MessageCodec.DeserializePayload<Tier1LocalPlayerResponsePayload>(envelope);
                session.HandleTier1LocalPlayerResponse(playerResp);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.EntityStatsResponse, StringComparison.Ordinal))
            {
                Tier1EntityStatsResponsePayload statsResp = MessageCodec.DeserializePayload<Tier1EntityStatsResponsePayload>(envelope);
                session.HandleTier1EntityStatsResponse(statsResp);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.StatResponse, StringComparison.Ordinal))
            {
                Tier1StatResponsePayload statResp = MessageCodec.DeserializePayload<Tier1StatResponsePayload>(envelope);
                session.HandleTier1StatResponse(statResp);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.AreaInfoResponse, StringComparison.Ordinal))
            {
                Tier1AreaInfoResponsePayload areaResp = MessageCodec.DeserializePayload<Tier1AreaInfoResponsePayload>(envelope);
                session.HandleTier1AreaInfoResponse(areaResp);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.AreaChanged, StringComparison.Ordinal))
            {
                ClientAreaChangedEvent areaChanged = MessageCodec.DeserializePayload<ClientAreaChangedEvent>(envelope);
                await session.DispatchTier1AreaChangedAsync(areaChanged, cancellationToken).ConfigureAwait(false);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.ItemFilterStateResponse, StringComparison.Ordinal))
            {
                Tier1ItemFilterStateResponsePayload filterStateResp = MessageCodec.DeserializePayload<Tier1ItemFilterStateResponsePayload>(envelope);
                session.HandleTier1ItemFilterStateResponse(filterStateResp);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.ReloadItemFilterResponse, StringComparison.Ordinal))
            {
                Tier1ReloadItemFilterResponsePayload filterReloadResp = MessageCodec.DeserializePayload<Tier1ReloadItemFilterResponsePayload>(envelope);
                session.HandleTier1ReloadItemFilterResponse(filterReloadResp);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.EvaluateWorldItemFilterResponse, StringComparison.Ordinal))
            {
                Tier1EvaluateWorldItemFilterResponsePayload filterEvalResp = MessageCodec.DeserializePayload<Tier1EvaluateWorldItemFilterResponsePayload>(envelope);
                session.HandleTier1EvaluateWorldItemFilterResponse(filterEvalResp);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.FilterReloaded, StringComparison.Ordinal))
            {
                ItemFilterReloadedEventArgs filterReloaded = MessageCodec.DeserializePayload<ItemFilterReloadedEventArgs>(envelope);
                await session.DispatchTier1FilterReloadedAsync(filterReloaded, cancellationToken).ConfigureAwait(false);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.CameraStateResponse, StringComparison.Ordinal))
            {
                Tier1CameraStateResponsePayload cameraResp = MessageCodec.DeserializePayload<Tier1CameraStateResponsePayload>(envelope);
                session.HandleTier1CameraStateResponse(cameraResp);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.PlayAudioExResponse, StringComparison.Ordinal))
            {
                Tier1PlayAudioExResponsePayload audioResp = MessageCodec.DeserializePayload<Tier1PlayAudioExResponsePayload>(envelope);
                session.HandleTier1PlayAudioExResponse(audioResp);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.SpawnClientObjectResponse, StringComparison.Ordinal))
            {
                Tier1SpawnClientObjectResponsePayload objResp = MessageCodec.DeserializePayload<Tier1SpawnClientObjectResponsePayload>(envelope);
                session.HandleTier1SpawnClientObjectResponse(objResp);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.GridCellClick, StringComparison.Ordinal))
            {
                ClientGridCellClickedEvent gridClick = MessageCodec.DeserializePayload<ClientGridCellClickedEvent>(envelope);
                await session.DispatchTier1GridCellClickAsync(gridClick, cancellationToken).ConfigureAwait(false);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.PlayerAllocationKeyResponse, StringComparison.Ordinal))
            {
                Tier1PlayerAllocationKeyResponsePayload allocKeyResp = MessageCodec.DeserializePayload<Tier1PlayerAllocationKeyResponsePayload>(envelope);
                session.HandleTier1PlayerAllocationKeyResponse(allocKeyResp);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.WorldItemAllocationResponse, StringComparison.Ordinal))
            {
                Tier1WorldItemAllocationResponsePayload itemAllocResp = MessageCodec.DeserializePayload<Tier1WorldItemAllocationResponsePayload>(envelope);
                session.HandleTier1WorldItemAllocationResponse(itemAllocResp);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.EntityLifePoolsResponse, StringComparison.Ordinal))
            {
                Tier1EntityLifePoolsResponsePayload poolsResp = MessageCodec.DeserializePayload<Tier1EntityLifePoolsResponsePayload>(envelope);
                session.HandleTier1EntityLifePoolsResponse(poolsResp);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.PlayerQuestFlagResponse, StringComparison.Ordinal))
            {
                Tier1PlayerQuestFlagResponsePayload flagResp = MessageCodec.DeserializePayload<Tier1PlayerQuestFlagResponsePayload>(envelope);
                session.HandleTier1PlayerQuestFlagResponse(flagResp);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.PlayerQuestFlagsResponse, StringComparison.Ordinal))
            {
                Tier1PlayerQuestFlagsResponsePayload flagsResp = MessageCodec.DeserializePayload<Tier1PlayerQuestFlagsResponsePayload>(envelope);
                session.HandleTier1PlayerQuestFlagsResponse(flagsResp);
                return GatewayBridgeBus.ResultHandled;
            }

            // ---- Phase 7 (1.6.0) Overlay ----
            if (string.Equals(envelope.MessageType, Tier1MessageTypes.OverlayWidgetEvent, StringComparison.Ordinal))
            {
                ClientOverlayWidgetEvent widgetEvt = MessageCodec.DeserializePayload<ClientOverlayWidgetEvent>(envelope);
                await session.DispatchTier1OverlayWidgetEventAsync(widgetEvt, cancellationToken).ConfigureAwait(false);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.OverlayStateResponse, StringComparison.Ordinal))
            {
                Tier1OverlayStateResponsePayload overlayResp = MessageCodec.DeserializePayload<Tier1OverlayStateResponsePayload>(envelope);
                session.HandleTier1OverlayStateResponse(overlayResp);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.CaptureScreenshotResponse, StringComparison.Ordinal))
            {
                Tier1CaptureScreenshotResponsePayload shotResp = MessageCodec.DeserializePayload<Tier1CaptureScreenshotResponsePayload>(envelope);
                session.HandleTier1CaptureScreenshotResponse(shotResp);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.RecentLogsResponse, StringComparison.Ordinal))
            {
                Tier1RecentLogsResponsePayload logsResp = MessageCodec.DeserializePayload<Tier1RecentLogsResponsePayload>(envelope);
                session.HandleTier1RecentLogsResponse(logsResp);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.InvokeControlActionResponse, StringComparison.Ordinal))
            {
                Tier1InvokeControlActionResponsePayload ctlResp = MessageCodec.DeserializePayload<Tier1InvokeControlActionResponsePayload>(envelope);
                session.HandleTier1InvokeControlActionResponse(ctlResp);
                return GatewayBridgeBus.ResultHandled;
            }

            // ---- Phase 7 (1.6.0) GameState ----
            if (string.Equals(envelope.MessageType, Tier1MessageTypes.InventoryItemsResponse, StringComparison.Ordinal))
            {
                Tier1InventoryItemsResponsePayload invResp = MessageCodec.DeserializePayload<Tier1InventoryItemsResponsePayload>(envelope);
                session.HandleTier1InventoryItemsResponse(invResp);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.StashTabsResponse, StringComparison.Ordinal))
            {
                Tier1StashTabsResponsePayload tabsResp = MessageCodec.DeserializePayload<Tier1StashTabsResponsePayload>(envelope);
                session.HandleTier1StashTabsResponse(tabsResp);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.SelectStashTabResponse, StringComparison.Ordinal))
            {
                Tier1SelectStashTabResponsePayload selResp = MessageCodec.DeserializePayload<Tier1SelectStashTabResponsePayload>(envelope);
                session.HandleTier1SelectStashTabResponse(selResp);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.ItemDetailsResponse, StringComparison.Ordinal))
            {
                Tier1ItemDetailsResponsePayload itemResp = MessageCodec.DeserializePayload<Tier1ItemDetailsResponsePayload>(envelope);
                session.HandleTier1ItemDetailsResponse(itemResp);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.EntityBuffsResponse, StringComparison.Ordinal))
            {
                Tier1EntityBuffsResponsePayload buffsResp = MessageCodec.DeserializePayload<Tier1EntityBuffsResponsePayload>(envelope);
                session.HandleTier1EntityBuffsResponse(buffsResp);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.PlayerIdentityResponse, StringComparison.Ordinal))
            {
                Tier1PlayerIdentityResponsePayload idResp = MessageCodec.DeserializePayload<Tier1PlayerIdentityResponsePayload>(envelope);
                session.HandleTier1PlayerIdentityResponse(idResp);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.ActorSkillsResponse, StringComparison.Ordinal))
            {
                Tier1ActorSkillsResponsePayload skillsResp = MessageCodec.DeserializePayload<Tier1ActorSkillsResponsePayload>(envelope);
                session.HandleTier1ActorSkillsResponse(skillsResp);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.TerrainGridResponse, StringComparison.Ordinal))
            {
                Tier1TerrainGridResponsePayload terrainResp = MessageCodec.DeserializePayload<Tier1TerrainGridResponsePayload>(envelope);
                session.HandleTier1TerrainGridResponse(terrainResp);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.AllocatedPassivesResponse, StringComparison.Ordinal))
            {
                Tier1AllocatedPassivesResponsePayload passivesResp = MessageCodec.DeserializePayload<Tier1AllocatedPassivesResponsePayload>(envelope);
                session.HandleTier1AllocatedPassivesResponse(passivesResp);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.HoveredWorldEntityResponse, StringComparison.Ordinal))
            {
                Tier1HoveredWorldEntityResponsePayload hweResp = MessageCodec.DeserializePayload<Tier1HoveredWorldEntityResponsePayload>(envelope);
                session.HandleTier1HoveredWorldEntityResponse(hweResp);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.PlayerDied, StringComparison.Ordinal))
            {
                ClientPlayerDiedEvent diedEvt = MessageCodec.DeserializePayload<ClientPlayerDiedEvent>(envelope);
                await session.DispatchTier1PlayerDiedAsync(diedEvt, cancellationToken).ConfigureAwait(false);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.PlayerRespawned, StringComparison.Ordinal))
            {
                ClientPlayerRespawnedEvent respawnEvt = MessageCodec.DeserializePayload<ClientPlayerRespawnedEvent>(envelope);
                await session.DispatchTier1PlayerRespawnedAsync(respawnEvt, cancellationToken).ConfigureAwait(false);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.EntitySpawned, StringComparison.Ordinal))
            {
                ClientWorldEntitySnapshot spawnedEvt = MessageCodec.DeserializePayload<ClientWorldEntitySnapshot>(envelope);
                await session.DispatchTier1EntitySpawnedAsync(spawnedEvt, cancellationToken).ConfigureAwait(false);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.EntityRemoved, StringComparison.Ordinal))
            {
                ClientEntityRemovedEvent removedEvt = MessageCodec.DeserializePayload<ClientEntityRemovedEvent>(envelope);
                await session.DispatchTier1EntityRemovedAsync(removedEvt, cancellationToken).ConfigureAwait(false);
                return GatewayBridgeBus.ResultHandled;
            }

            // ---- Phase 7 (1.6.0) Phase 5 Gaps ----
            if (string.Equals(envelope.MessageType, Tier1MessageTypes.ClipboardTextResponse, StringComparison.Ordinal))
            {
                Tier1ClipboardTextResponsePayload clipResp = MessageCodec.DeserializePayload<Tier1ClipboardTextResponsePayload>(envelope);
                session.HandleTier1ClipboardTextResponse(clipResp);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.ChatMessageMatched, StringComparison.Ordinal))
            {
                ClientChatMessageMatchedEvent chatEvt = MessageCodec.DeserializePayload<ClientChatMessageMatchedEvent>(envelope);
                await session.DispatchTier1ChatMessageMatchedAsync(chatEvt, cancellationToken).ConfigureAwait(false);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.ReadStockGameFileResponse, StringComparison.Ordinal))
            {
                Tier1ReadStockGameFileResponsePayload fileResp = MessageCodec.DeserializePayload<Tier1ReadStockGameFileResponsePayload>(envelope);
                session.HandleTier1ReadStockGameFileResponse(fileResp);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.InvokeGealFunctionResponse, StringComparison.Ordinal))
            {
                Tier1InvokeGealFunctionResponsePayload gealResp = MessageCodec.DeserializePayload<Tier1InvokeGealFunctionResponsePayload>(envelope);
                session.HandleTier1InvokeGealFunctionResponse(gealResp);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.GealBuiltinsResponse, StringComparison.Ordinal))
            {
                Tier1GealBuiltinsResponsePayload builtinsResp = MessageCodec.DeserializePayload<Tier1GealBuiltinsResponsePayload>(envelope);
                session.HandleTier1GealBuiltinsResponse(builtinsResp);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.AudioChannelPlayingResponse, StringComparison.Ordinal))
            {
                Tier1AudioChannelPlayingResponsePayload playingResp = MessageCodec.DeserializePayload<Tier1AudioChannelPlayingResponsePayload>(envelope);
                session.HandleTier1AudioChannelPlayingResponse(playingResp);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.ShowToastWithIdResponse, StringComparison.Ordinal))
            {
                Tier1ShowToastWithIdResponsePayload toastResp = MessageCodec.DeserializePayload<Tier1ShowToastWithIdResponsePayload>(envelope);
                session.HandleTier1ShowToastWithIdResponse(toastResp);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.ListItemFiltersResponse, StringComparison.Ordinal))
            {
                Tier1ListItemFiltersResponsePayload listResp = MessageCodec.DeserializePayload<Tier1ListItemFiltersResponsePayload>(envelope);
                session.HandleTier1ListItemFiltersResponse(listResp);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.SelectItemFilterResponse, StringComparison.Ordinal))
            {
                Tier1SelectItemFilterResponsePayload selectResp = MessageCodec.DeserializePayload<Tier1SelectItemFilterResponsePayload>(envelope);
                session.HandleTier1SelectItemFilterResponse(selectResp);
                return GatewayBridgeBus.ResultHandled;
            }

            if (string.Equals(envelope.MessageType, Tier1MessageTypes.ScreenToWorldResponse, StringComparison.Ordinal))
            {
                Tier1ScreenToWorldResponsePayload s2wResp = MessageCodec.DeserializePayload<Tier1ScreenToWorldResponsePayload>(envelope);
                session.HandleTier1ScreenToWorldResponse(s2wResp);
                return GatewayBridgeBus.ResultHandled;
            }
        }

        if (await session.TryHandleRpcEnvelopeAsync(envelope, cancellationToken).ConfigureAwait(false))
        {
            return GatewayBridgeBus.ResultHandled;
        }

        await session.DispatchEnvelopeAsync(envelope, cancellationToken).ConfigureAwait(false);

        string normalizedChannel = envelope.Channel.ToLowerInvariant();
        Func<IClientSession, ModEnvelope, CancellationToken, Task>[] exactGlobals;
        Func<IClientSession, ModEnvelope, CancellationToken, Task>[] wildcardGlobals;
        lock (_gate)
        {
            exactGlobals = _globalHandlers.TryGetValue((normalizedChannel, envelope.MessageType), out var exactList)
                ? [.. exactList]
                : [];
            wildcardGlobals = _globalHandlers.TryGetValue((string.Empty, envelope.MessageType), out var wildcardList)
                ? [.. wildcardList]
                : [];
        }

        await InvokeEnvelopeHandlersAsync(exactGlobals, session, envelope, cancellationToken).ConfigureAwait(false);
        await InvokeEnvelopeHandlersAsync(wildcardGlobals, session, envelope, cancellationToken).ConfigureAwait(false);

        return GatewayBridgeBus.ResultHandled;
    }

    private void VerifyContentRowMapDigest(ClientSession session, ClientHandshake handshake)
    {
        string? expectedGameplay = ExpectedGameplayContentDigest;
        string? expectedFull = ExpectedContentRowMapDigest;
        // Align with LocalExile: a cosmetic-only bound map (cosmeticDigest without gameplayDigest) imposes no gameplay parity requirement.
        if (string.IsNullOrWhiteSpace(expectedGameplay) &&
            ContentRowMap is { } bound &&
            string.IsNullOrWhiteSpace(bound.GameplayDigest) &&
            !string.IsNullOrWhiteSpace(bound.CosmeticDigest) &&
            string.Equals(expectedFull, bound.Digest?.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // Prefer gameplay parity when negotiated. Legacy clients can still prove parity with the full map.
        bool gameplay = !string.IsNullOrWhiteSpace(expectedGameplay) &&
            (!string.IsNullOrWhiteSpace(handshake.GameplayContentDigest) || string.IsNullOrWhiteSpace(expectedFull));
        string? expected = gameplay ? expectedGameplay : expectedFull;
        if (string.IsNullOrWhiteSpace(expected))
        {
            return;
        }

        string? reported = gameplay ? handshake.GameplayContentDigest : handshake.ContentRowMapDigest;
        string? actual = string.IsNullOrWhiteSpace(reported) ? null : reported.Trim();

        if (string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        string kind = gameplay ? "gameplay content" : "content-row-map.json";
        string message = actual is null
            ? $"Client '{session.ConnectionId}' reported no {kind} digest, but server expects '{expected}'. Rebuild Client/Mods/.merged-cache/ via Waypoint to avoid row-ID desynchronization."
            : $"Client '{session.ConnectionId}' {kind} digest '{actual}' does not match server expected digest '{expected}'. Rebuild Client/Mods/.merged-cache/ via Waypoint to avoid row-ID desynchronization.";

        Trace.TraceWarning($"[ClientBridgeHost] {message}");

        var args = new ContentRowMapDigestMismatchEventArgs(
            session.ConnectionId,
            session,
            actual,
            expected,
            message);

        if (ContentRowMapDigestMismatch is { } mismatchEvent)
        {
            foreach (Delegate del in mismatchEvent.GetInvocationList())
            {
                try
                {
                    ((Action<ContentRowMapDigestMismatchEventArgs>)del)(args);
                }
                catch (Exception ex)
                {
                    ReportHandlerError($"ContentRowMapDigestMismatch({session.ConnectionId})", ex);
                }
            }
        }
    }

    private async Task DispatchClientReadyAsync(ClientSession session, CancellationToken cancellationToken)
    {
        if (ClientReady is { } syncEvent)
        {
            foreach (Delegate del in syncEvent.GetInvocationList())
            {
                try
                {
                    ((Action<IClientSession>)del)(session);
                }
                catch (Exception ex)
                {
                    ReportHandlerError($"ClientReady({session.ConnectionId})", ex);
                }
            }
        }

        if (ClientReadyAsync is { } asyncEvent)
        {
            foreach (Delegate del in asyncEvent.GetInvocationList())
            {
                try
                {
                    await ((Func<IClientSession, CancellationToken, Task>)del)(session, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    ReportHandlerError($"ClientReadyAsync({session.ConnectionId})", ex);
                }
            }
        }

        Func<IClientSession, CancellationToken, Task>[] readySnapshot;
        lock (_gate)
        {
            readySnapshot = [.. _clientReadyHandlers];
        }

        foreach (Func<IClientSession, CancellationToken, Task> handler in readySnapshot)
        {
            try
            {
                await handler(session, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                ReportHandlerError($"OnClientReady({session.ConnectionId})", ex);
            }
        }
    }

    internal async Task InvokeEnvelopeHandlersAsync(
        Func<IClientSession, ModEnvelope, CancellationToken, Task>[] handlers,
        ClientSession session,
        ModEnvelope envelope,
        CancellationToken cancellationToken)
    {
        foreach (Func<IClientSession, ModEnvelope, CancellationToken, Task> handler in handlers)
        {
            try
            {
                await handler(session, envelope, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                ReportHandlerError($"On<{envelope.MessageType}>({envelope.Channel})", ex);
            }
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Interlocked.Exchange(ref _busRegistration, null)?.Dispose();

        foreach (string key in _sessions.Keys.ToArray())
        {
            if (_sessions.TryRemove(key, out ClientSession? session))
            {
                session.CloseSessionNonBlocking();
            }
        }

        lock (_gate)
        {
            _globalHandlers.Clear();
            _clientReadyHandlers.Clear();
        }
    }

    internal sealed class Subscription(Action onDispose) : IDisposable
    {
        private Action? _onDispose = onDispose;

        public void Dispose() => Interlocked.Exchange(ref _onDispose, null)?.Invoke();
    }

    internal sealed class NoOpDisposable : IDisposable
    {
        public static readonly NoOpDisposable Instance = new();
        public void Dispose() { }
    }
}

/// <summary>
/// Ambient static facade matching LocalExile's <c>Client.For(conn)</c> server-mod ergonomic pattern (<c>11-client-sdk.md</c> §4).
/// </summary>
public static class Client
{
    private static ClientBridgeHost? _defaultHost;

    /// <summary>Gets the active ambient <see cref="ClientBridgeHost"/>, or <c>null</c> if not initialized.</summary>
    public static ClientBridgeHost? DefaultHost => _defaultHost;

    /// <summary>Binds the ambient <see cref="ClientBridgeHost"/> used by <see cref="For"/>.</summary>
    public static void Initialize(ClientBridgeHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        _defaultHost = host;
    }

    /// <summary>Clears the ambient <see cref="ClientBridgeHost"/>.</summary>
    public static void Reset() => _defaultHost = null;

    /// <summary>Returns the <see cref="IClientSession"/> for <paramref name="connectionId"/> from <see cref="DefaultHost"/>.</summary>
    public static IClientSession For(string connectionId)
    {
        ClientBridgeHost host = _defaultHost
            ?? throw new InvalidOperationException("Client bridge has not been initialized. Call Client.Initialize(host) first.");
        return host.For(connectionId);
    }
}

internal sealed class ClientSession : IClientSession
{
    private readonly ClientBridgeHost _host;
    private readonly ClientUiSession _ui;
    private readonly ClientPhase1Session _phase1;
    private readonly ClientPhase2Session _phase2;
    private readonly ClientPhase4Session _phase4;
    private readonly ClientOverlaySession _overlay;
    private readonly ClientGameStateSession _gameState;
    private readonly ClientPhase5Session _phase5;
    private readonly SessionRpcCoordinator _rpc;
    private readonly Dictionary<(string Channel, string MessageType), List<Func<IClientSession, ModEnvelope, CancellationToken, Task>>> _handlers = [];
    private readonly List<PendingBatchEntry> _batchQueue = [];
    private readonly Lock _gate = new();
    private readonly Lock _batchGate = new();
    private int _batchDepth;
    private int _closed;

    internal ServerBridgeChunkReassembler ChunkReassembler { get; }

    public string ConnectionId { get; }
    internal bool IsClosed => Volatile.Read(ref _closed) != 0;
    public bool HasNativeHost => Handshake is not null;
    public ClientHandshake? Handshake { get; private set; }
    public NetTransportKind ActiveTransport { get; private set; }
    public ClientBuildId ClientBuild => Handshake?.Build ?? ClientBuildId.Unknown;
    public string? ExtenderVersion => Handshake?.ExtenderVersion;
    public string? ClientSdkVersion => Handshake?.SdkVersion;
    public string? ClientContentRowMapDigest => Handshake?.ContentRowMapDigest;
    public string? ExpectedContentRowMapDigest => _host.ExpectedContentRowMapDigest;

    /// <summary>Gameplay SHA-256 expected by the server, when configured.</summary>
    public string? ExpectedGameplayContentDigest => _host.ExpectedGameplayContentDigest;
    public bool? IsContentRowMapDigestMatched
    {
        get
        {
            string? expected = _host.ExpectedContentRowMapDigest;
            if (string.IsNullOrWhiteSpace(expected) || Handshake is null)
            {
                return null;
            }

            return string.Equals(Handshake.ContentRowMapDigest?.Trim(), expected, StringComparison.OrdinalIgnoreCase);
        }
    }
    public IReadOnlyCollection<InstalledClientModInfo> InstalledMods => Handshake?.InstalledMods ?? [];
    public IReadOnlyCollection<string> ClientMods =>
        Handshake?.InstalledMods is { Count: > 0 } mods ? mods.Select(m => m.Id).ToArray() : [];
    public IClientUiSession Ui => _ui;
    public IClientPhase1Session Phase1 => _phase1;
    public IClientPhase2Session Phase2 => _phase2;
    public IClientPhase4Session Phase4 => _phase4;
    public IClientOverlaySession Overlay => _overlay;
    public IClientGameStateSession GameState => _gameState;
    public IClientPhase5Session Phase5 => _phase5;

    public ClientSession(ClientBridgeHost host, string connectionId, NetTransportKind defaultTransport)
    {
        _host = host;
        ConnectionId = connectionId;
        ActiveTransport = defaultTransport;
        ChunkReassembler = new ServerBridgeChunkReassembler(
            host.Options.MaxReassembledEnvelopeBytes,
            host.Options.MaxPendingTransfers,
            host.Options.TransferTimeout);
        _ui = new ClientUiSession(this, host);
        _phase1 = new ClientPhase1Session(this, host);
        _phase2 = new ClientPhase2Session(this, host);
        _phase4 = new ClientPhase4Session(this, host);
        _overlay = new ClientOverlaySession(this, host);
        _gameState = new ClientGameStateSession(this, host);
        _phase5 = new ClientPhase5Session(this, host);
        _rpc = new SessionRpcCoordinator(this, host);
    }

    internal void SetActiveTransport(NetTransportKind kind)
    {
        lock (_gate)
        {
            ActiveTransport = kind;
        }
    }

    internal void ApplyHandshake(ClientHandshake handshake)
    {
        lock (_gate)
        {
            Handshake = handshake;
        }
    }

    internal void TryApplyCachedHandshake(NetTransportKind kind, ClientHandshake handshake)
    {
        lock (_gate)
        {
            if (Handshake is null)
            {
                ActiveTransport = kind;
                Handshake = handshake;
            }
        }
    }

    public bool HasClientMod(string modId, string? expectedPayloadHash = null)
    {
        if (string.IsNullOrWhiteSpace(modId) || Handshake is null)
        {
            return false;
        }

        foreach (InstalledClientModInfo mod in Handshake.InstalledMods)
        {
            if (string.Equals(mod.Id, modId, StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(expectedPayloadHash))
                {
                    return true;
                }

                return string.Equals(mod.PayloadHash, expectedPayloadHash, StringComparison.OrdinalIgnoreCase);
            }
        }

        return false;
    }

    public Task SendAsync<T>(string channel, T message, string? messageType = null, CancellationToken cancellationToken = default)
    {
        if (IsClosed)
        {
            return Task.CompletedTask;
        }

        ModEnvelope envelope = MessageCodec.CreateTypedEnvelope(channel, message, messageType, _host.NextSequence());
        return QueueOrSendAsync(envelope, uiCommand: null, cancellationToken);
    }

    public Task SendAsync<T>(T message, CancellationToken cancellationToken = default) =>
        SendAsync(_host.ResolveDefaultChannel(), message, messageType: null, cancellationToken);

    internal Task<bool> TryQueueOrSendEnvelopeAsync<T>(string channel, T message, string? messageType, CancellationToken cancellationToken)
    {
        if (IsClosed)
        {
            return Task.FromResult(false);
        }

        ModEnvelope envelope = MessageCodec.CreateTypedEnvelope(channel, message, messageType, _host.NextSequence());
        return QueueOrSendAsync(envelope, uiCommand: null, cancellationToken);
    }

    internal Task SendDirectAsync<T>(string channel, T message, string? messageType, CancellationToken cancellationToken)
    {
        if (IsClosed)
        {
            return Task.CompletedTask;
        }

        ModEnvelope envelope = MessageCodec.CreateTypedEnvelope(channel, message, messageType, _host.NextSequence());
        return _host.SendEnvelopeAsync(this, envelope, cancellationToken);
    }

    internal Task QueueOrSendUiCommandAsync(ServerUiCommand command, CancellationToken cancellationToken)
    {
        if (IsClosed)
        {
            return Task.CompletedTask;
        }

        ModEnvelope envelope = MessageCodec.CreateTypedEnvelope(MessageCodec.SystemChannel, command, messageType: null, _host.NextSequence());
        return QueueOrSendAsync(envelope, command, cancellationToken);
    }

    internal Task QueueOrSendSystemMessageAsync<T>(string messageType, T payload, CancellationToken cancellationToken)
    {
        if (IsClosed)
        {
            return Task.CompletedTask;
        }

        ModEnvelope envelope = MessageCodec.CreateTypedEnvelope(MessageCodec.SystemChannel, payload, messageType, _host.NextSequence());
        return QueueOrSendAsync(envelope, uiCommand: null, cancellationToken);
    }

    // ---- IClientPhase1Session forwarding ----

    public Task<ServerSlotButtonHandle> RegisterSlotButtonAsync(ScreenSlot slot, string id, string text, SlotAttachmentOptions? options = null, CancellationToken cancellationToken = default) =>
        _phase1.RegisterSlotButtonAsync(slot, id, text, options, cancellationToken);

    public Task<ServerSlotButtonHandle> RegisterSlotButtonAsync(ScreenSlot slot, string id, string text, Action<IClientSession> onClick, SlotAttachmentOptions? options = null, CancellationToken cancellationToken = default) =>
        _phase1.RegisterSlotButtonAsync(slot, id, text, onClick, options, cancellationToken);

    public Task<ServerSlotButtonHandle> RegisterSlotButtonAsync(ScreenSlot slot, string id, string text, Func<IClientSession, Task> onClick, SlotAttachmentOptions? options = null, CancellationToken cancellationToken = default) =>
        _phase1.RegisterSlotButtonAsync(slot, id, text, onClick, options, cancellationToken);

    public Task<ServerSlotButtonHandle> RegisterSlotButtonAsync(ScreenSlot slot, string id, string text, Func<IClientSession, CancellationToken, Task> onClick, SlotAttachmentOptions? options = null, CancellationToken cancellationToken = default) =>
        _phase1.RegisterSlotButtonAsync(slot, id, text, onClick, options, cancellationToken);

    public Task RemoveSlotButtonAsync(ScreenSlot slot, string id, CancellationToken cancellationToken = default) =>
        _phase1.RemoveSlotButtonAsync(slot, id, cancellationToken);

    public Task<IDisposable> OnSlotButtonClickAsync(ScreenSlot slot, string id, Action<IClientSession> handler, CancellationToken cancellationToken = default) =>
        _phase1.OnSlotButtonClickAsync(slot, id, handler, cancellationToken);

    public Task<IDisposable> OnSlotButtonClickAsync(ScreenSlot slot, string id, Func<IClientSession, Task> handler, CancellationToken cancellationToken = default) =>
        _phase1.OnSlotButtonClickAsync(slot, id, handler, cancellationToken);

    public Task<IDisposable> OnSlotButtonClickAsync(ScreenSlot slot, string id, Func<IClientSession, CancellationToken, Task> handler, CancellationToken cancellationToken = default) =>
        _phase1.OnSlotButtonClickAsync(slot, id, handler, cancellationToken);

    public Task ShowToastAsync(string title, string message, ToastSeverity severity = ToastSeverity.Info, int durationMs = 4000, CancellationToken cancellationToken = default) =>
        _phase1.ShowToastAsync(title, message, severity, durationMs, cancellationToken);

    public Task<ServerHotkeyHandle> RegisterHotkeyAsync(string id, string displayName, KeyChord defaultChord, bool allowWhenTextInputFocused = false, bool suppressGameInput = false, CancellationToken cancellationToken = default) =>
        _phase1.RegisterHotkeyAsync(id, displayName, defaultChord, allowWhenTextInputFocused, suppressGameInput, cancellationToken);

    public Task<ServerHotkeyHandle> RegisterHotkeyAsync(string id, string displayName, string defaultChord, bool allowWhenTextInputFocused = false, bool suppressGameInput = false, CancellationToken cancellationToken = default) =>
        _phase1.RegisterHotkeyAsync(id, displayName, defaultChord, allowWhenTextInputFocused, suppressGameInput, cancellationToken);

    public Task<ServerHotkeyHandle> RegisterHotkeyAsync(string id, string displayName, KeyChord defaultChord, Func<IClientSession, ClientHotkeyTriggeredEvent, CancellationToken, Task> onTriggered, bool allowWhenTextInputFocused = false, bool suppressGameInput = false, CancellationToken cancellationToken = default) =>
        _phase1.RegisterHotkeyAsync(id, displayName, defaultChord, onTriggered, allowWhenTextInputFocused, suppressGameInput, cancellationToken);

    public Task<ServerHotkeyHandle> RegisterHotkeyAsync(string id, string displayName, string defaultChord, Func<IClientSession, ClientHotkeyTriggeredEvent, CancellationToken, Task> onTriggered, bool allowWhenTextInputFocused = false, bool suppressGameInput = false, CancellationToken cancellationToken = default) =>
        _phase1.RegisterHotkeyAsync(id, displayName, defaultChord, onTriggered, allowWhenTextInputFocused, suppressGameInput, cancellationToken);

    public Task<IDisposable> OnHotkeyAsync(string id, Action<IClientSession, ClientHotkeyTriggeredEvent> handler, CancellationToken cancellationToken = default) =>
        _phase1.OnHotkeyAsync(id, handler, cancellationToken);

    public Task<IDisposable> OnHotkeyAsync(string id, Func<IClientSession, ClientHotkeyTriggeredEvent, Task> handler, CancellationToken cancellationToken = default) =>
        _phase1.OnHotkeyAsync(id, handler, cancellationToken);

    public Task<IDisposable> OnHotkeyAsync(string id, Func<IClientSession, ClientHotkeyTriggeredEvent, CancellationToken, Task> handler, CancellationToken cancellationToken = default) =>
        _phase1.OnHotkeyAsync(id, handler, cancellationToken);

    public Task UnregisterHotkeyAsync(string id, CancellationToken cancellationToken = default) =>
        _phase1.UnregisterHotkeyAsync(id, cancellationToken);

    public Task<ClientScreenStateSnapshot> QueryScreenStateAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _phase1.QueryScreenStateAsync(timeout, cancellationToken);

    public Task<ClientHoverStateSnapshot> QueryHoverStateAsync(bool refresh = true, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _phase1.QueryHoverStateAsync(refresh, timeout, cancellationToken);

    public Task<IDisposable> OnScreenChangedAsync(Action<IClientSession, ClientScreenChangedEvent> handler, CancellationToken cancellationToken = default) =>
        _phase1.OnScreenChangedAsync(handler, cancellationToken);

    public Task<IDisposable> OnScreenChangedAsync(Func<IClientSession, ClientScreenChangedEvent, Task> handler, CancellationToken cancellationToken = default) =>
        _phase1.OnScreenChangedAsync(handler, cancellationToken);

    public Task<IDisposable> OnScreenChangedAsync(Func<IClientSession, ClientScreenChangedEvent, CancellationToken, Task> handler, CancellationToken cancellationToken = default) =>
        _phase1.OnScreenChangedAsync(handler, cancellationToken);

    public Task<IDisposable> OnHoverChangedAsync(Action<IClientSession, ClientHoverStateSnapshot> handler, CancellationToken cancellationToken = default) =>
        _phase1.OnHoverChangedAsync(handler, cancellationToken);

    public Task<IDisposable> OnHoverChangedAsync(Func<IClientSession, ClientHoverStateSnapshot, Task> handler, CancellationToken cancellationToken = default) =>
        _phase1.OnHoverChangedAsync(handler, cancellationToken);

    public Task<IDisposable> OnHoverChangedAsync(Func<IClientSession, ClientHoverStateSnapshot, CancellationToken, Task> handler, CancellationToken cancellationToken = default) =>
        _phase1.OnHoverChangedAsync(handler, cancellationToken);

    // ---- IClientPhase2Session forwarding ----

    public Task<IReadOnlyList<ClientWorldEntitySnapshot>> QueryVisibleGroundItemsAsync(float? maxDistance = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _phase2.QueryVisibleGroundItemsAsync(maxDistance, timeout, cancellationToken);

    public Task<IReadOnlyList<ClientWorldEntitySnapshot>> QueryWorldEntitiesAsync(ClientWorldEntityQuery? query = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _phase2.QueryWorldEntitiesAsync(query, timeout, cancellationToken);

    public Task<ClientWorldEntitySnapshot?> QueryLocalPlayerAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _phase2.QueryLocalPlayerAsync(timeout, cancellationToken);

    public Task<ClientEntityStatsSnapshot> QueryEntityStatsAsync(uint entityId = 0, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _phase2.QueryEntityStatsAsync(entityId, timeout, cancellationToken);

    public Task<ClientStatValueSnapshot> QueryStatAsync(int statId, uint entityId = 0, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _phase2.QueryStatAsync(statId, entityId, timeout, cancellationToken);

    public Task<AreaInfo?> QueryAreaInfoAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _phase2.QueryAreaInfoAsync(timeout, cancellationToken);

    public Task<IDisposable> OnAreaChangedAsync(Action<IClientSession, ClientAreaChangedEvent> handler, CancellationToken cancellationToken = default) =>
        _phase2.OnAreaChangedAsync(handler, cancellationToken);

    public Task<IDisposable> OnAreaChangedAsync(Func<IClientSession, ClientAreaChangedEvent, Task> handler, CancellationToken cancellationToken = default) =>
        _phase2.OnAreaChangedAsync(handler, cancellationToken);

    public Task<IDisposable> OnAreaChangedAsync(Func<IClientSession, ClientAreaChangedEvent, CancellationToken, Task> handler, CancellationToken cancellationToken = default) =>
        _phase2.OnAreaChangedAsync(handler, cancellationToken);

    public Task<ItemFilterState> QueryItemFilterStateAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _phase2.QueryItemFilterStateAsync(timeout, cancellationToken);

    public Task<bool> ReloadItemFilterAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _phase2.ReloadItemFilterAsync(timeout, cancellationToken);

    public Task<ItemFilterResult> EvaluateWorldItemFilterAsync(uint entityId, bool liveEvaluate = false, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _phase2.EvaluateWorldItemFilterAsync(entityId, liveEvaluate, timeout, cancellationToken);

    public Task<IDisposable> OnFilterReloadedAsync(Action<IClientSession, ItemFilterReloadedEventArgs> handler, CancellationToken cancellationToken = default) =>
        _phase2.OnFilterReloadedAsync(handler, cancellationToken);

    public Task<IDisposable> OnFilterReloadedAsync(Func<IClientSession, ItemFilterReloadedEventArgs, Task> handler, CancellationToken cancellationToken = default) =>
        _phase2.OnFilterReloadedAsync(handler, cancellationToken);

    public Task<IDisposable> OnFilterReloadedAsync(Func<IClientSession, ItemFilterReloadedEventArgs, CancellationToken, Task> handler, CancellationToken cancellationToken = default) =>
        _phase2.OnFilterReloadedAsync(handler, cancellationToken);

    public Task<CameraState> QueryCameraStateAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _phase2.QueryCameraStateAsync(timeout, cancellationToken);

    public Task SetCameraZoomOverrideAsync(float? zoomOverride, CancellationToken cancellationToken = default) =>
        _phase2.SetCameraZoomOverrideAsync(zoomOverride, cancellationToken);

    public Task<uint> QueryPlayerAllocationKeyAsync(uint entityId = 0, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _phase2.QueryPlayerAllocationKeyAsync(entityId, timeout, cancellationToken);

    public Task<WorldItemAllocationInfo?> QueryWorldItemAllocationAsync(uint entityId, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _phase2.QueryWorldItemAllocationAsync(entityId, timeout, cancellationToken);

    public Task<EntityLifePoolsSnapshot?> QueryEntityLifePoolsAsync(uint entityId = 0, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _phase2.QueryEntityLifePoolsAsync(entityId, timeout, cancellationToken);

    public Task<bool> QueryPlayerQuestFlagAsync(uint flagId, bool isLeagueFlag = false, uint entityId = 0, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _phase2.QueryPlayerQuestFlagAsync(flagId, isLeagueFlag, entityId, timeout, cancellationToken);

    public Task<IReadOnlyList<uint>> QueryPlayerQuestFlagsAsync(bool isLeagueFlag = false, uint entityId = 0, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _phase2.QueryPlayerQuestFlagsAsync(isLeagueFlag, entityId, timeout, cancellationToken);

    // ---- IClientPhase4Session forwarding ----

    public Task ShowTooltipAsync(TooltipContent content, float screenX, float screenY, CancellationToken cancellationToken = default) =>
        _phase4.ShowTooltipAsync(content, screenX, screenY, cancellationToken);

    public Task HideTooltipAsync(CancellationToken cancellationToken = default) =>
        _phase4.HideTooltipAsync(cancellationToken);

    public Task<ServerItemTooltipRuleHandle> RegisterItemTooltipRuleAsync(ServerItemTooltipRule rule, CancellationToken cancellationToken = default) =>
        _phase4.RegisterItemTooltipRuleAsync(rule, cancellationToken);

    public Task RemoveItemTooltipRuleAsync(string ruleId, CancellationToken cancellationToken = default) =>
        _phase4.RemoveItemTooltipRuleAsync(ruleId, cancellationToken);

    public Task<ServerStashAffinityRouteHandle> RegisterStashAffinityRouteAsync(ServerStashAffinityRouteRule rule, CancellationToken cancellationToken = default) =>
        _phase4.RegisterStashAffinityRouteAsync(rule, cancellationToken);

    public Task<ServerStashAffinityRouteHandle> RegisterStashAffinityRouteAsync(string id, ushort targetTabIndex, string? metadataPrefix = null, uint? itemClassId = null, StashKind? stashKind = null, bool replaceStockTargets = false, byte affinityId = 0, int priority = 0, CancellationToken cancellationToken = default) =>
        _phase4.RegisterStashAffinityRouteAsync(id, targetTabIndex, metadataPrefix, itemClassId, stashKind, replaceStockTargets, affinityId, priority, cancellationToken);

    public Task RemoveStashAffinityRouteAsync(string routeId, CancellationToken cancellationToken = default) =>
        _phase4.RemoveStashAffinityRouteAsync(routeId, cancellationToken);

    public Task SetPictureTextureAsync(string windowId, string controlPath, string texturePath, bool resizeToImage = false, CancellationToken cancellationToken = default) =>
        _phase4.SetPictureTextureAsync(windowId, controlPath, texturePath, resizeToImage, cancellationToken);

    public Task SetComboBoxSelectedAsync(string windowId, string controlPath, int selectedIndex, CancellationToken cancellationToken = default) =>
        _phase4.SetComboBoxSelectedAsync(windowId, controlPath, selectedIndex, cancellationToken);

    public Task SelectTabAsync(string windowId, string controlPath, int tabIndex, CancellationToken cancellationToken = default) =>
        _phase4.SelectTabAsync(windowId, controlPath, tabIndex, cancellationToken);

    public Task CreateItemGridAsync(string windowId, string parentControlPath, string gridId, UiItemGridOptions options, CancellationToken cancellationToken = default) =>
        _phase4.CreateItemGridAsync(windowId, parentControlPath, gridId, options, cancellationToken);

    public Task SetGridItemAsync(string windowId, string gridPath, ServerGridItem item, CancellationToken cancellationToken = default) =>
        _phase4.SetGridItemAsync(windowId, gridPath, item, cancellationToken);

    public Task RemoveGridItemAsync(string windowId, string gridPath, string itemId, CancellationToken cancellationToken = default) =>
        _phase4.RemoveGridItemAsync(windowId, gridPath, itemId, cancellationToken);

    public Task ClearGridAsync(string windowId, string gridPath, CancellationToken cancellationToken = default) =>
        _phase4.ClearGridAsync(windowId, gridPath, cancellationToken);

    public Task<IDisposable> OnGridCellClickAsync(string windowId, string gridPath, Action<IClientSession, ClientGridCellClickedEvent> handler, CancellationToken cancellationToken = default) =>
        _phase4.OnGridCellClickAsync(windowId, gridPath, handler, cancellationToken);

    public Task<IDisposable> OnGridCellClickAsync(string windowId, string gridPath, Func<IClientSession, ClientGridCellClickedEvent, Task> handler, CancellationToken cancellationToken = default) =>
        _phase4.OnGridCellClickAsync(windowId, gridPath, handler, cancellationToken);

    public Task<IDisposable> OnGridCellClickAsync(string windowId, string gridPath, Func<IClientSession, ClientGridCellClickedEvent, CancellationToken, Task> handler, CancellationToken cancellationToken = default) =>
        _phase4.OnGridCellClickAsync(windowId, gridPath, handler, cancellationToken);

    public Task<AudioChannelHandle> PlayAudioExAsync(string pathOrEvent, float volume = 1.0f, bool loop = false, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _phase4.PlayAudioExAsync(pathOrEvent, volume, loop, timeout, cancellationToken);

    public Task StopAudioAsync(AudioChannelHandle channel, CancellationToken cancellationToken = default) =>
        _phase4.StopAudioAsync(channel, cancellationToken);

    public Task<AudioChannelHandle> PlaySoundAtPositionAsync(string pathOrEvent, float x, float y, float z, float volume = 1.0f, float maxDistance = 1200f, bool loop = false, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _phase4.PlaySoundAtPositionAsync(pathOrEvent, x, y, z, volume, maxDistance, loop, timeout, cancellationToken);

    public Task SetAudioPositionAsync(AudioChannelHandle channel, float x, float y, float z, float maxDistance = 1200f, CancellationToken cancellationToken = default) =>
        _phase4.SetAudioPositionAsync(channel, x, y, z, maxDistance, cancellationToken);

    public Task<uint> SpawnClientObjectAsync(string metadataPath, float x, float y, float z = 0f, float rotationRadians = 0f, float scale = 1.0f, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _phase4.SpawnClientObjectAsync(metadataPath, x, y, z, rotationRadians, scale, timeout, cancellationToken);

    public Task RemoveClientObjectAsync(uint objectId, CancellationToken cancellationToken = default) =>
        _phase4.RemoveClientObjectAsync(objectId, cancellationToken);

    public Task SetExtendedU32StacksAsync(bool enabled, bool? formatMillions = null, CancellationToken cancellationToken = default) =>
        _phase4.SetExtendedU32StacksAsync(enabled, formatMillions, cancellationToken);

    public Task SetEntityStackOverrideAsync(uint entityId, uint stackSize, CancellationToken cancellationToken = default) =>
        _phase4.SetEntityStackOverrideAsync(entityId, stackSize, cancellationToken);

    public Task SetCompactSocketsAsync(bool enabled, CancellationToken cancellationToken = default) =>
        _phase4.SetCompactSocketsAsync(enabled, cancellationToken);

    // ---- IClientOverlaySession forwarding ----

    public Task<ServerOverlayTabHandle> RegisterOverlayTabAsync(ServerOverlayTab tab, CancellationToken cancellationToken = default) =>
        _overlay.RegisterOverlayTabAsync(tab, cancellationToken);

    public Task UpdateOverlayTabContentAsync(string tabId, IReadOnlyList<ServerOverlayElement> elements, CancellationToken cancellationToken = default) =>
        _overlay.UpdateOverlayTabContentAsync(tabId, elements, cancellationToken);

    public Task UnregisterOverlayTabAsync(string tabId, CancellationToken cancellationToken = default) =>
        _overlay.UnregisterOverlayTabAsync(tabId, cancellationToken);

    public Task<IDisposable> OnOverlayWidgetEventAsync(string tabId, string elementId, Action<IClientSession, ClientOverlayWidgetEvent> handler, CancellationToken cancellationToken = default) =>
        _overlay.OnOverlayWidgetEventAsync(tabId, elementId, handler, cancellationToken);

    public Task<IDisposable> OnOverlayWidgetEventAsync(string tabId, string elementId, Func<IClientSession, ClientOverlayWidgetEvent, Task> handler, CancellationToken cancellationToken = default) =>
        _overlay.OnOverlayWidgetEventAsync(tabId, elementId, handler, cancellationToken);

    public Task<IDisposable> OnOverlayWidgetEventAsync(string tabId, string elementId, Func<IClientSession, ClientOverlayWidgetEvent, CancellationToken, Task> handler, CancellationToken cancellationToken = default) =>
        _overlay.OnOverlayWidgetEventAsync(tabId, elementId, handler, cancellationToken);

    public Task SetOverlayVisibleAsync(bool visible, CancellationToken cancellationToken = default) =>
        _overlay.SetOverlayVisibleAsync(visible, cancellationToken);

    public Task<OverlayState> QueryOverlayStateAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _overlay.QueryOverlayStateAsync(timeout, cancellationToken);

    public Task<ClientScreenshotResult> CaptureScreenshotAsync(bool includeOverlay = true, int timeoutMs = 3000, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _overlay.CaptureScreenshotAsync(includeOverlay, timeoutMs, timeout, cancellationToken);

    public Task<IReadOnlyList<OverlayLogEntry>> QueryRecentLogsAsync(int maxCount = 500, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _overlay.QueryRecentLogsAsync(maxCount, timeout, cancellationToken);

    public Task<ClientControlActionResult> InvokeControlActionAsync(string actionName, string? requestJson = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _overlay.InvokeControlActionAsync(actionName, requestJson, timeout, cancellationToken);

    // ---- IClientGameStateSession forwarding ----

    public Task<ClientInventorySnapshot> QueryInventoryItemsAsync(uint inventoryId, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _gameState.QueryInventoryItemsAsync(inventoryId, timeout, cancellationToken);

    public Task<IReadOnlyList<StashTabInfo>> QueryStashTabsAsync(bool includeGuild = false, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _gameState.QueryStashTabsAsync(includeGuild, timeout, cancellationToken);

    public Task<bool> SelectStashTabAsync(int tabIndex, bool isGuild = false, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _gameState.SelectStashTabAsync(tabIndex, isGuild, timeout, cancellationToken);

    public Task<ClientItemDetailsSnapshot?> QueryItemDetailsAsync(uint inventoryId, uint itemId, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _gameState.QueryItemDetailsAsync(inventoryId, itemId, timeout, cancellationToken);

    public Task<IReadOnlyList<ClientBuffSnapshot>> QueryEntityBuffsAsync(uint entityId = 0, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _gameState.QueryEntityBuffsAsync(entityId, timeout, cancellationToken);

    public Task<ClientPlayerIdentitySnapshot?> QueryPlayerIdentityAsync(uint entityId = 0, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _gameState.QueryPlayerIdentityAsync(entityId, timeout, cancellationToken);

    public Task<ClientActorSkillsSnapshot?> QueryActorSkillsAsync(uint entityId = 0, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _gameState.QueryActorSkillsAsync(entityId, timeout, cancellationToken);

    public Task<ClientTerrainGridSnapshot?> QueryTerrainGridAsync(bool includeMinimapIcons = true, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _gameState.QueryTerrainGridAsync(includeMinimapIcons, timeout, cancellationToken);

    public Task<ClientPassiveTreeSnapshot> QueryAllocatedPassivesAsync(bool atlasTree = false, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _gameState.QueryAllocatedPassivesAsync(atlasTree, timeout, cancellationToken);

    public Task<ClientWorldEntitySnapshot?> QueryHoveredWorldEntityAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _gameState.QueryHoveredWorldEntityAsync(timeout, cancellationToken);

    public Task CloseAllPanelsAsync(CancellationToken cancellationToken = default) =>
        _gameState.CloseAllPanelsAsync(cancellationToken);

    public event Action<IClientSession, ClientPlayerDiedEvent>? PlayerDied
    {
        add => _gameState.PlayerDied += value;
        remove => _gameState.PlayerDied -= value;
    }

    public event Action<IClientSession, ClientPlayerRespawnedEvent>? PlayerRespawned
    {
        add => _gameState.PlayerRespawned += value;
        remove => _gameState.PlayerRespawned -= value;
    }

    public event Action<IClientSession, ClientWorldEntitySnapshot>? EntitySpawned
    {
        add => _gameState.EntitySpawned += value;
        remove => _gameState.EntitySpawned -= value;
    }

    public event Action<IClientSession, ClientEntityRemovedEvent>? EntityRemoved
    {
        add => _gameState.EntityRemoved += value;
        remove => _gameState.EntityRemoved -= value;
    }

    public Task<IDisposable> OnPlayerDiedAsync(Action<IClientSession, ClientPlayerDiedEvent> handler, CancellationToken cancellationToken = default) =>
        _gameState.OnPlayerDiedAsync(handler, cancellationToken);

    public Task<IDisposable> OnPlayerDiedAsync(Func<IClientSession, ClientPlayerDiedEvent, Task> handler, CancellationToken cancellationToken = default) =>
        _gameState.OnPlayerDiedAsync(handler, cancellationToken);

    public Task<IDisposable> OnPlayerDiedAsync(Func<IClientSession, ClientPlayerDiedEvent, CancellationToken, Task> handler, CancellationToken cancellationToken = default) =>
        _gameState.OnPlayerDiedAsync(handler, cancellationToken);

    public Task<IDisposable> OnPlayerRespawnedAsync(Action<IClientSession, ClientPlayerRespawnedEvent> handler, CancellationToken cancellationToken = default) =>
        _gameState.OnPlayerRespawnedAsync(handler, cancellationToken);

    public Task<IDisposable> OnPlayerRespawnedAsync(Func<IClientSession, ClientPlayerRespawnedEvent, Task> handler, CancellationToken cancellationToken = default) =>
        _gameState.OnPlayerRespawnedAsync(handler, cancellationToken);

    public Task<IDisposable> OnPlayerRespawnedAsync(Func<IClientSession, ClientPlayerRespawnedEvent, CancellationToken, Task> handler, CancellationToken cancellationToken = default) =>
        _gameState.OnPlayerRespawnedAsync(handler, cancellationToken);

    public Task<IDisposable> OnEntitySpawnedAsync(Action<IClientSession, ClientWorldEntitySnapshot> handler, CancellationToken cancellationToken = default) =>
        _gameState.OnEntitySpawnedAsync(handler, cancellationToken);

    public Task<IDisposable> OnEntitySpawnedAsync(Func<IClientSession, ClientWorldEntitySnapshot, Task> handler, CancellationToken cancellationToken = default) =>
        _gameState.OnEntitySpawnedAsync(handler, cancellationToken);

    public Task<IDisposable> OnEntitySpawnedAsync(Func<IClientSession, ClientWorldEntitySnapshot, CancellationToken, Task> handler, CancellationToken cancellationToken = default) =>
        _gameState.OnEntitySpawnedAsync(handler, cancellationToken);

    public Task<IDisposable> OnEntityRemovedAsync(Action<IClientSession, ClientEntityRemovedEvent> handler, CancellationToken cancellationToken = default) =>
        _gameState.OnEntityRemovedAsync(handler, cancellationToken);

    public Task<IDisposable> OnEntityRemovedAsync(Func<IClientSession, ClientEntityRemovedEvent, Task> handler, CancellationToken cancellationToken = default) =>
        _gameState.OnEntityRemovedAsync(handler, cancellationToken);

    public Task<IDisposable> OnEntityRemovedAsync(Func<IClientSession, ClientEntityRemovedEvent, CancellationToken, Task> handler, CancellationToken cancellationToken = default) =>
        _gameState.OnEntityRemovedAsync(handler, cancellationToken);

    // ---- IClientPhase5Session forwarding ----

    public Task<string?> GetClipboardTextAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _phase5.GetClipboardTextAsync(timeout, cancellationToken);

    public Task SetClipboardTextAsync(string text, CancellationToken cancellationToken = default) =>
        _phase5.SetClipboardTextAsync(text, cancellationToken);

    public Task SendChatLineAsync(string text, CancellationToken cancellationToken = default) =>
        _phase5.SendChatLineAsync(text, cancellationToken);

    public Task<ServerChatFilterHandle> RegisterChatFilterAsync(ServerChatFilterRule rule, CancellationToken cancellationToken = default) =>
        _phase5.RegisterChatFilterAsync(rule, cancellationToken);

    public Task RemoveChatFilterAsync(string filterId, CancellationToken cancellationToken = default) =>
        _phase5.RemoveChatFilterAsync(filterId, cancellationToken);

    public Task<IDisposable> OnChatMessageMatchedAsync(string filterId, Action<IClientSession, ClientChatMessageMatchedEvent> handler, CancellationToken cancellationToken = default) =>
        _phase5.OnChatMessageMatchedAsync(filterId, handler, cancellationToken);

    public Task<IDisposable> OnChatMessageMatchedAsync(string filterId, Func<IClientSession, ClientChatMessageMatchedEvent, Task> handler, CancellationToken cancellationToken = default) =>
        _phase5.OnChatMessageMatchedAsync(filterId, handler, cancellationToken);

    public Task<IDisposable> OnChatMessageMatchedAsync(string filterId, Func<IClientSession, ClientChatMessageMatchedEvent, CancellationToken, Task> handler, CancellationToken cancellationToken = default) =>
        _phase5.OnChatMessageMatchedAsync(filterId, handler, cancellationToken);

    public Task<ServerVirtualFileHandle> RegisterVirtualTextFileAsync(string virtualPath, string text, int priority = 100, CancellationToken cancellationToken = default) =>
        _phase5.RegisterVirtualTextFileAsync(virtualPath, text, priority, cancellationToken);

    public Task RemoveVirtualFileAsync(string virtualPath, CancellationToken cancellationToken = default) =>
        _phase5.RemoveVirtualFileAsync(virtualPath, cancellationToken);

    public Task<ClientGameFileReadResult> ReadStockGameFileAsync(string virtualPath, bool asText = true, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _phase5.ReadStockGameFileAsync(virtualPath, asText, timeout, cancellationToken);

    public Task InvalidateAssetAsync(string virtualPath, CancellationToken cancellationToken = default) =>
        _phase5.InvalidateAssetAsync(virtualPath, cancellationToken);

    public Task<GealInvocationResult> InvokeGealFunctionAsync(uint objectId, string functionName, IReadOnlyList<GealValue>? arguments = null, bool isEvent = false, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _phase5.InvokeGealFunctionAsync(objectId, functionName, arguments, isEvent, timeout, cancellationToken);

    public Task<IReadOnlyList<string>> QueryGealBuiltinsAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _phase5.QueryGealBuiltinsAsync(timeout, cancellationToken);

    public Task CreateControlAsync(string windowId, string parentControlPath, UiControlKind kind, string controlId, string? initialText = null, string? texturePath = null, CancellationToken cancellationToken = default) =>
        _phase5.CreateControlAsync(windowId, parentControlPath, kind, controlId, initialText, texturePath, cancellationToken);

    public Task SetControlPositionAsync(string windowId, string controlPath, float x, float y, CancellationToken cancellationToken = default) =>
        _phase5.SetControlPositionAsync(windowId, controlPath, x, y, cancellationToken);

    public Task SetControlSizeAsync(string windowId, string controlPath, float width, float height, CancellationToken cancellationToken = default) =>
        _phase5.SetControlSizeAsync(windowId, controlPath, width, height, cancellationToken);

    public Task SetControlEnabledAsync(string windowId, string controlPath, bool enabled, CancellationToken cancellationToken = default) =>
        _phase5.SetControlEnabledAsync(windowId, controlPath, enabled, cancellationToken);

    public Task DestroyControlAsync(string windowId, string controlPath, CancellationToken cancellationToken = default) =>
        _phase5.DestroyControlAsync(windowId, controlPath, cancellationToken);

    public Task AddComboBoxItemAsync(string windowId, string controlPath, string text, bool enabled = true, uint tag = 0, CancellationToken cancellationToken = default) =>
        _phase5.AddComboBoxItemAsync(windowId, controlPath, text, enabled, tag, cancellationToken);

    public Task AddTabAsync(string windowId, string controlPath, string title, string? iconPath = null, bool hidden = false, CancellationToken cancellationToken = default) =>
        _phase5.AddTabAsync(windowId, controlPath, title, iconPath, hidden, cancellationToken);

    public Task ClearTabsAsync(string windowId, string controlPath, CancellationToken cancellationToken = default) =>
        _phase5.ClearTabsAsync(windowId, controlPath, cancellationToken);

    public Task SetLocalStatAsync(int statId, int value, uint entityId = 0, CancellationToken cancellationToken = default) =>
        _phase5.SetLocalStatAsync(statId, value, entityId, cancellationToken);

    public Task SetLocalStatAsync(string statKey, int value, CancellationToken cancellationToken = default) =>
        _phase5.SetLocalStatAsync(statKey, value, cancellationToken);

    public Task SetAudioChannelVolumeAsync(AudioChannelHandle channel, float volume, CancellationToken cancellationToken = default) =>
        _phase5.SetAudioChannelVolumeAsync(channel, volume, cancellationToken);

    public Task<bool> QueryAudioChannelPlayingAsync(AudioChannelHandle channel, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _phase5.QueryAudioChannelPlayingAsync(channel, timeout, cancellationToken);

    public Task<ulong> ShowToastWithIdAsync(string title, string message, ToastSeverity severity = ToastSeverity.Info, int durationMs = 4000, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _phase5.ShowToastWithIdAsync(title, message, severity, durationMs, timeout, cancellationToken);

    public Task DismissToastAsync(ulong toastId, CancellationToken cancellationToken = default) =>
        _phase5.DismissToastAsync(toastId, cancellationToken);

    public Task ClearToastsAsync(CancellationToken cancellationToken = default) =>
        _phase5.ClearToastsAsync(cancellationToken);

    public Task<IReadOnlyList<ClientItemFilterEntry>> ListItemFiltersAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _phase5.ListItemFiltersAsync(timeout, cancellationToken);

    public Task<bool> SelectItemFilterAsync(string filterNameOrPath, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _phase5.SelectItemFilterAsync(filterNameOrPath, timeout, cancellationToken);

    public Task SetCameraRotationAsync(float? zRotationRadians, float? offsetX = null, float? offsetY = null, float? offsetZ = null, CancellationToken cancellationToken = default) =>
        _phase5.SetCameraRotationAsync(zRotationRadians, offsetX, offsetY, offsetZ, cancellationToken);

    public Task<ClientScreenToWorldResult> ScreenToWorldAsync(float screenX, float screenY, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        _phase5.ScreenToWorldAsync(screenX, screenY, timeout, cancellationToken);

    // ---- Scoped channel & correlated RPC ----

    public IServerModChannel GetChannel(string channelId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channelId);
        return new ServerModChannel(this, channelId.Trim());
    }

    public Task<TResp> RequestAsync<TReq, TResp>(
        string channel,
        TReq request,
        TimeSpan? timeout = null,
        string? requestMessageType = null,
        string? responseMessageType = null,
        CancellationToken cancellationToken = default) =>
        _rpc.RequestAsync<TReq, TResp>(channel, request, timeout, requestMessageType, responseMessageType, cancellationToken);

    public Task<TResp> RequestAsync<TReq, TResp>(
        TReq request,
        TimeSpan? timeout = null,
        string? requestMessageType = null,
        string? responseMessageType = null,
        CancellationToken cancellationToken = default) =>
        _rpc.RequestAsync<TReq, TResp>(_host.ResolveDefaultChannel(), request, timeout, requestMessageType, responseMessageType, cancellationToken);

    public IDisposable OnRequest<TReq, TResp>(
        string channel,
        Func<IClientSession, TReq, TResp> handler,
        string? requestMessageType = null,
        string? responseMessageType = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return _rpc.OnRequest<TReq, TResp>(channel, (s, req, _) => Task.FromResult(handler(s, req)), requestMessageType, responseMessageType);
    }

    public IDisposable OnRequest<TReq, TResp>(
        string channel,
        Func<IClientSession, TReq, Task<TResp>> handler,
        string? requestMessageType = null,
        string? responseMessageType = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return _rpc.OnRequest<TReq, TResp>(channel, (s, req, _) => handler(s, req), requestMessageType, responseMessageType);
    }

    public IDisposable OnRequest<TReq, TResp>(
        string channel,
        Func<IClientSession, TReq, CancellationToken, Task<TResp>> handler,
        string? requestMessageType = null,
        string? responseMessageType = null) =>
        _rpc.OnRequest(channel, handler, requestMessageType, responseMessageType);

    internal Task<bool> TryHandleRpcEnvelopeAsync(ModEnvelope envelope, CancellationToken cancellationToken) =>
        _rpc.TryHandleEnvelopeAsync(envelope, cancellationToken);

    private Task<bool> QueueOrSendAsync(ModEnvelope envelope, ServerUiCommand? uiCommand, CancellationToken cancellationToken)
    {
        lock (_batchGate)
        {
            if (Volatile.Read(ref _closed) != 0)
            {
                return Task.FromResult(false);
            }

            if (_batchDepth > 0)
            {
                _batchQueue.Add(new PendingBatchEntry(envelope, uiCommand));
                return Task.FromResult(true);
            }
        }

        return SendEnvelopeAndReturnTrueAsync(envelope, cancellationToken);
    }

    private async Task<bool> SendEnvelopeAndReturnTrueAsync(ModEnvelope envelope, CancellationToken cancellationToken)
    {
        await _host.SendEnvelopeAsync(this, envelope, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public IDisposable On<T>(string channel, Action<IClientSession, T> handler, string? messageType = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channel);
        ArgumentNullException.ThrowIfNull(handler);
        return RegisterHandler<T>(
            channel.ToLowerInvariant(),
            messageType,
            (session, payload, _) =>
            {
                handler(session, payload);
                return Task.CompletedTask;
            });
    }

    public IDisposable On<T>(string channel, Func<IClientSession, T, Task> handler, string? messageType = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channel);
        ArgumentNullException.ThrowIfNull(handler);
        return RegisterHandler<T>(
            channel.ToLowerInvariant(),
            messageType,
            (session, payload, _) => handler(session, payload));
    }

    public IDisposable On<T>(string channel, Func<IClientSession, T, CancellationToken, Task> handler, string? messageType = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channel);
        ArgumentNullException.ThrowIfNull(handler);
        return RegisterHandler<T>(channel.ToLowerInvariant(), messageType, handler);
    }

    public IDisposable On<T>(Action<IClientSession, T> handler, string? messageType = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return RegisterHandler<T>(
            string.Empty,
            messageType,
            (session, payload, _) =>
            {
                handler(session, payload);
                return Task.CompletedTask;
            });
    }

    public IDisposable On<T>(Func<IClientSession, T, Task> handler, string? messageType = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return RegisterHandler<T>(
            string.Empty,
            messageType,
            (session, payload, _) => handler(session, payload));
    }

    public IDisposable On<T>(Func<IClientSession, T, CancellationToken, Task> handler, string? messageType = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return RegisterHandler<T>(string.Empty, messageType, handler);
    }

    private IDisposable RegisterHandler<T>(
        string normalizedChannel,
        string? messageType,
        Func<IClientSession, T, CancellationToken, Task> handler)
    {
        string typeName = string.IsNullOrWhiteSpace(messageType) ? typeof(T).Name : messageType;
        var key = (normalizedChannel, typeName);
        Func<IClientSession, ModEnvelope, CancellationToken, Task> wrapper = (session, env, ct) =>
        {
            T payload = MessageCodec.DeserializePayload<T>(env);
            return handler(session, payload, ct);
        };

        lock (_gate)
        {
            if (Volatile.Read(ref _closed) != 0)
            {
                return ClientBridgeHost.NoOpDisposable.Instance;
            }

            if (!_handlers.TryGetValue(key, out List<Func<IClientSession, ModEnvelope, CancellationToken, Task>>? list))
            {
                list = [];
                _handlers[key] = list;
            }

            list.Add(wrapper);
        }

        return new ClientBridgeHost.Subscription(() =>
        {
            lock (_gate)
            {
                if (_handlers.TryGetValue(key, out List<Func<IClientSession, ModEnvelope, CancellationToken, Task>>? list))
                {
                    list.Remove(wrapper);
                    if (list.Count == 0)
                    {
                        _handlers.Remove(key);
                    }
                }
            }
        });
    }

    public IClientCommandBatch BeginBatch()
    {
        lock (_batchGate)
        {
            if (Volatile.Read(ref _closed) != 0)
            {
                return new ClosedCommandBatch();
            }

            int watermark = _batchQueue.Count;
            _batchDepth++;
            return new ClientCommandBatch(this, watermark);
        }
    }

    public Task FlushAsync(CancellationToken cancellationToken = default) =>
        FlushBatchQueueAsync(cancellationToken);

    public async Task BatchAsync(Func<IClientSession, Task> action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        IClientCommandBatch batch = BeginBatch();
        try
        {
            await action(this).ConfigureAwait(false);
            await batch.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            batch.Discard();
            throw;
        }
    }

    public async Task BatchAsync(Func<IClientSession, CancellationToken, Task> action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        IClientCommandBatch batch = BeginBatch();
        try
        {
            await action(this, cancellationToken).ConfigureAwait(false);
            await batch.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            batch.Discard();
            throw;
        }
    }

    internal int BatchCount
    {
        get
        {
            lock (_batchGate)
            {
                return _batchQueue.Count;
            }
        }
    }

    internal void DiscardFromWatermark(int watermark)
    {
        lock (_batchGate)
        {
            if (watermark < _batchQueue.Count)
            {
                _batchQueue.RemoveRange(watermark, _batchQueue.Count - watermark);
            }

            if (_batchDepth > 0)
            {
                _batchDepth--;
            }
        }
    }

    internal Task CompleteBatchAsync(CancellationToken cancellationToken)
    {
        bool shouldFlush;
        lock (_batchGate)
        {
            if (_batchDepth > 0)
            {
                _batchDepth--;
            }

            shouldFlush = _batchDepth == 0 && _batchQueue.Count > 0;
        }

        return shouldFlush ? FlushBatchQueueAsync(cancellationToken) : Task.CompletedTask;
    }

    internal void CompleteBatchNonBlocking()
    {
        Task task = CompleteBatchAsync(CancellationToken.None);
        if (task.IsFaulted && task.Exception is not null)
        {
            _host.ReportHandlerError($"Batch.Dispose({ConnectionId})", task.Exception.GetBaseException());
        }
        else if (!task.IsCompleted)
        {
            _ = task.ContinueWith(
                t => _host.ReportHandlerError($"Batch.Dispose({ConnectionId})", t.Exception?.GetBaseException() ?? new InvalidOperationException("Batch flush failed.")),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private Task FlushBatchQueueAsync(CancellationToken cancellationToken)
    {
        PendingBatchEntry[] snapshot;
        lock (_batchGate)
        {
            if (Volatile.Read(ref _closed) != 0)
            {
                _batchQueue.Clear();
                return Task.CompletedTask;
            }

            if (_batchQueue.Count == 0)
            {
                return Task.CompletedTask;
            }

            snapshot = [.. _batchQueue];
            _batchQueue.Clear();
        }

        List<PendingBatchEntry> coalesced = CoalesceBatchEntries(snapshot);
        var wireItems = new List<GatewayBatchItem>(coalesced.Count);
        for (int i = 0; i < coalesced.Count; i++)
        {
            _host.AppendEncodedBatchItems(this, coalesced[i].Envelope, wireItems);
        }

        return _host.SendBatchItemsAsync(this, wireItems, cancellationToken);
    }

    private static List<PendingBatchEntry> CoalesceBatchEntries(PendingBatchEntry[] raw)
    {
        var result = new List<PendingBatchEntry>(raw.Length);
        int segmentStart = 0;

        foreach (PendingBatchEntry entry in raw)
        {
            if (entry.UiCommand is not { } cmd)
            {
                result.Add(entry);
                segmentStart = result.Count;
                continue;
            }

            if (cmd.Kind is ServerUiCommandKind.OpenWindow or ServerUiCommandKind.CloseWindow or ServerUiCommandKind.ReloadWindow)
            {
                result.Add(entry);
                segmentStart = result.Count;
                continue;
            }

            if (cmd.Kind is ServerUiCommandKind.SetText or ServerUiCommandKind.SetVisible or ServerUiCommandKind.SetProperty or ServerUiCommandKind.SubscribeEvent)
            {
                for (int i = result.Count - 1; i >= segmentStart; i--)
                {
                    if (result[i].UiCommand is { } prior && IsSameCoalesceKey(prior, cmd))
                    {
                        result.RemoveAt(i);
                        break;
                    }
                }
            }

            result.Add(entry);
        }

        return result;
    }

    private static bool IsSameCoalesceKey(ServerUiCommand a, ServerUiCommand b) =>
        a.Kind == b.Kind &&
        string.Equals(a.WindowId, b.WindowId, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(a.ControlPath, b.ControlPath, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(a.PropertyName, b.PropertyName, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(a.EventName, b.EventName, StringComparison.OrdinalIgnoreCase);

    internal async Task DispatchEnvelopeAsync(ModEnvelope envelope, CancellationToken cancellationToken)
    {
        string normalizedChannel = envelope.Channel.ToLowerInvariant();
        Func<IClientSession, ModEnvelope, CancellationToken, Task>[] exactHandlers;
        Func<IClientSession, ModEnvelope, CancellationToken, Task>[] wildcardHandlers;
        lock (_gate)
        {
            exactHandlers = _handlers.TryGetValue((normalizedChannel, envelope.MessageType), out var exactList)
                ? [.. exactList]
                : [];
            wildcardHandlers = _handlers.TryGetValue((string.Empty, envelope.MessageType), out var wildcardList)
                ? [.. wildcardList]
                : [];
        }

        await _host.InvokeEnvelopeHandlersAsync(exactHandlers, this, envelope, cancellationToken).ConfigureAwait(false);
        await _host.InvokeEnvelopeHandlersAsync(wildcardHandlers, this, envelope, cancellationToken).ConfigureAwait(false);
    }

    internal Task DispatchUiEventAsync(ClientUiEventNotification uiEvent, CancellationToken cancellationToken) =>
        _ui.DispatchEventAsync(uiEvent, cancellationToken);

    internal Task DispatchTier1SlotButtonClickAsync(Tier1SlotButtonClickPayload payload, CancellationToken cancellationToken) =>
        _phase1.DispatchSlotButtonClickAsync(payload, cancellationToken);

    internal Task DispatchTier1HotkeyTriggeredAsync(ClientHotkeyTriggeredEvent evt, CancellationToken cancellationToken) =>
        _phase1.DispatchHotkeyTriggeredAsync(evt, cancellationToken);

    internal void HandleTier1ScreenStateResponse(Tier1ScreenStateResponsePayload payload) =>
        _phase1.HandleScreenStateResponse(payload);

    internal void HandleTier1HoverStateResponse(Tier1HoverStateResponsePayload payload) =>
        _phase1.HandleHoverStateResponse(payload);

    internal Task DispatchTier1ScreenChangedAsync(ClientScreenChangedEvent evt, CancellationToken cancellationToken) =>
        _phase1.DispatchScreenChangedAsync(evt, cancellationToken);

    internal Task DispatchTier1HoverChangedAsync(ClientHoverStateSnapshot snapshot, CancellationToken cancellationToken) =>
        _phase1.DispatchHoverChangedAsync(snapshot, cancellationToken);

    internal void HandleTier1WorldEntitiesResponse(Tier1WorldEntitiesResponsePayload payload) =>
        _phase2.HandleWorldEntitiesResponse(payload);

    internal void HandleTier1LocalPlayerResponse(Tier1LocalPlayerResponsePayload payload) =>
        _phase2.HandleLocalPlayerResponse(payload);

    internal void HandleTier1EntityStatsResponse(Tier1EntityStatsResponsePayload payload) =>
        _phase2.HandleEntityStatsResponse(payload);

    internal void HandleTier1StatResponse(Tier1StatResponsePayload payload) =>
        _phase2.HandleStatResponse(payload);

    internal void HandleTier1AreaInfoResponse(Tier1AreaInfoResponsePayload payload) =>
        _phase2.HandleAreaInfoResponse(payload);

    internal Task DispatchTier1AreaChangedAsync(ClientAreaChangedEvent evt, CancellationToken cancellationToken) =>
        _phase2.DispatchAreaChangedAsync(evt, cancellationToken);

    internal void HandleTier1ItemFilterStateResponse(Tier1ItemFilterStateResponsePayload payload) =>
        _phase2.HandleItemFilterStateResponse(payload);

    internal void HandleTier1ReloadItemFilterResponse(Tier1ReloadItemFilterResponsePayload payload) =>
        _phase2.HandleReloadItemFilterResponse(payload);

    internal void HandleTier1EvaluateWorldItemFilterResponse(Tier1EvaluateWorldItemFilterResponsePayload payload) =>
        _phase2.HandleEvaluateWorldItemFilterResponse(payload);

    internal Task DispatchTier1FilterReloadedAsync(ItemFilterReloadedEventArgs evt, CancellationToken cancellationToken) =>
        _phase2.DispatchFilterReloadedAsync(evt, cancellationToken);

    internal void HandleTier1CameraStateResponse(Tier1CameraStateResponsePayload payload) =>
        _phase2.HandleCameraStateResponse(payload);

    internal void HandleTier1PlayerAllocationKeyResponse(Tier1PlayerAllocationKeyResponsePayload payload) =>
        _phase2.HandlePlayerAllocationKeyResponse(payload);

    internal void HandleTier1WorldItemAllocationResponse(Tier1WorldItemAllocationResponsePayload payload) =>
        _phase2.HandleWorldItemAllocationResponse(payload);

    internal void HandleTier1EntityLifePoolsResponse(Tier1EntityLifePoolsResponsePayload payload) =>
        _phase2.HandleEntityLifePoolsResponse(payload);

    internal void HandleTier1PlayerQuestFlagResponse(Tier1PlayerQuestFlagResponsePayload payload) =>
        _phase2.HandlePlayerQuestFlagResponse(payload);

    internal void HandleTier1PlayerQuestFlagsResponse(Tier1PlayerQuestFlagsResponsePayload payload) =>
        _phase2.HandlePlayerQuestFlagsResponse(payload);

    internal void HandleTier1PlayAudioExResponse(Tier1PlayAudioExResponsePayload payload) =>
        _phase4.HandlePlayAudioExResponse(payload);

    internal void HandleTier1SpawnClientObjectResponse(Tier1SpawnClientObjectResponsePayload payload) =>
        _phase4.HandleSpawnClientObjectResponse(payload);

    internal Task DispatchTier1GridCellClickAsync(ClientGridCellClickedEvent evt, CancellationToken cancellationToken) =>
        _phase4.DispatchGridCellClickAsync(evt, cancellationToken);

    internal Task DispatchTier1OverlayWidgetEventAsync(ClientOverlayWidgetEvent evt, CancellationToken cancellationToken) =>
        _overlay.DispatchWidgetEventAsync(evt, cancellationToken);

    internal void HandleTier1OverlayStateResponse(Tier1OverlayStateResponsePayload payload) =>
        _overlay.HandleOverlayStateResponse(payload);

    internal void HandleTier1CaptureScreenshotResponse(Tier1CaptureScreenshotResponsePayload payload) =>
        _overlay.HandleCaptureScreenshotResponse(payload);

    internal void HandleTier1RecentLogsResponse(Tier1RecentLogsResponsePayload payload) =>
        _overlay.HandleRecentLogsResponse(payload);

    internal void HandleTier1InvokeControlActionResponse(Tier1InvokeControlActionResponsePayload payload) =>
        _overlay.HandleInvokeControlActionResponse(payload);

    internal void HandleTier1InventoryItemsResponse(Tier1InventoryItemsResponsePayload payload) =>
        _gameState.HandleInventoryItemsResponse(payload);

    internal void HandleTier1StashTabsResponse(Tier1StashTabsResponsePayload payload) =>
        _gameState.HandleStashTabsResponse(payload);

    internal void HandleTier1SelectStashTabResponse(Tier1SelectStashTabResponsePayload payload) =>
        _gameState.HandleSelectStashTabResponse(payload);

    internal void HandleTier1ItemDetailsResponse(Tier1ItemDetailsResponsePayload payload) =>
        _gameState.HandleItemDetailsResponse(payload);

    internal void HandleTier1EntityBuffsResponse(Tier1EntityBuffsResponsePayload payload) =>
        _gameState.HandleEntityBuffsResponse(payload);

    internal void HandleTier1PlayerIdentityResponse(Tier1PlayerIdentityResponsePayload payload) =>
        _gameState.HandlePlayerIdentityResponse(payload);

    internal void HandleTier1ActorSkillsResponse(Tier1ActorSkillsResponsePayload payload) =>
        _gameState.HandleActorSkillsResponse(payload);

    internal void HandleTier1TerrainGridResponse(Tier1TerrainGridResponsePayload payload) =>
        _gameState.HandleTerrainGridResponse(payload);

    internal void HandleTier1AllocatedPassivesResponse(Tier1AllocatedPassivesResponsePayload payload) =>
        _gameState.HandleAllocatedPassivesResponse(payload);

    internal void HandleTier1HoveredWorldEntityResponse(Tier1HoveredWorldEntityResponsePayload payload) =>
        _gameState.HandleHoveredWorldEntityResponse(payload);

    internal Task DispatchTier1PlayerDiedAsync(ClientPlayerDiedEvent evt, CancellationToken cancellationToken) =>
        _gameState.DispatchPlayerDiedAsync(evt, cancellationToken);

    internal Task DispatchTier1PlayerRespawnedAsync(ClientPlayerRespawnedEvent evt, CancellationToken cancellationToken) =>
        _gameState.DispatchPlayerRespawnedAsync(evt, cancellationToken);

    internal Task DispatchTier1EntitySpawnedAsync(ClientWorldEntitySnapshot evt, CancellationToken cancellationToken) =>
        _gameState.DispatchEntitySpawnedAsync(evt, cancellationToken);

    internal Task DispatchTier1EntityRemovedAsync(ClientEntityRemovedEvent evt, CancellationToken cancellationToken) =>
        _gameState.DispatchEntityRemovedAsync(evt, cancellationToken);

    internal void HandleTier1ClipboardTextResponse(Tier1ClipboardTextResponsePayload payload) =>
        _phase5.HandleClipboardTextResponse(payload);

    internal Task DispatchTier1ChatMessageMatchedAsync(ClientChatMessageMatchedEvent evt, CancellationToken cancellationToken) =>
        _phase5.DispatchChatMessageMatchedAsync(evt, cancellationToken);

    internal void HandleTier1ReadStockGameFileResponse(Tier1ReadStockGameFileResponsePayload payload) =>
        _phase5.HandleReadStockGameFileResponse(payload);

    internal void HandleTier1InvokeGealFunctionResponse(Tier1InvokeGealFunctionResponsePayload payload) =>
        _phase5.HandleInvokeGealFunctionResponse(payload);

    internal void HandleTier1GealBuiltinsResponse(Tier1GealBuiltinsResponsePayload payload) =>
        _phase5.HandleGealBuiltinsResponse(payload);

    internal void HandleTier1AudioChannelPlayingResponse(Tier1AudioChannelPlayingResponsePayload payload) =>
        _phase5.HandleAudioChannelPlayingResponse(payload);

    internal void HandleTier1ShowToastWithIdResponse(Tier1ShowToastWithIdResponsePayload payload) =>
        _phase5.HandleShowToastWithIdResponse(payload);

    internal void HandleTier1ListItemFiltersResponse(Tier1ListItemFiltersResponsePayload payload) =>
        _phase5.HandleListItemFiltersResponse(payload);

    internal void HandleTier1SelectItemFilterResponse(Tier1SelectItemFilterResponsePayload payload) =>
        _phase5.HandleSelectItemFilterResponse(payload);

    internal void HandleTier1ScreenToWorldResponse(Tier1ScreenToWorldResponsePayload payload) =>
        _phase5.HandleScreenToWorldResponse(payload);

    internal async Task CloseSessionAsync(CancellationToken cancellationToken)
    {
        Interlocked.Exchange(ref _closed, 1);
        lock (_gate)
        {
            _handlers.Clear();
        }

        lock (_batchGate)
        {
            _batchQueue.Clear();
            _batchDepth = 0;
        }

        ChunkReassembler.Clear();
        _rpc.CloseSession();
        _phase1.CloseSession();
        _phase2.CloseSession();
        _phase4.CloseSession();
        _overlay.CloseSession();
        _gameState.CloseSession();
        _phase5.CloseSession();
        await _ui.CloseAllWindowsAsync(cancellationToken).ConfigureAwait(false);
    }

    internal void CloseSessionNonBlocking()
    {
        Interlocked.Exchange(ref _closed, 1);
        lock (_gate)
        {
            _handlers.Clear();
        }

        lock (_batchGate)
        {
            _batchQueue.Clear();
            _batchDepth = 0;
        }

        ChunkReassembler.Clear();
        _rpc.CloseSession();
        _phase1.CloseSession();
        _phase2.CloseSession();
        _phase4.CloseSession();
        _overlay.CloseSession();
        _gameState.CloseSession();
        _phase5.CloseSession();
        _ui.CloseAllWindowsNonBlocking();
    }

    private readonly record struct PendingBatchEntry(ModEnvelope Envelope, ServerUiCommand? UiCommand);

    private sealed class ClosedCommandBatch : IClientCommandBatch
    {
        private int _state;

        public int Count => 0;
        public bool IsFlushed => Volatile.Read(ref _state) == 1;
        public bool IsDiscarded => Volatile.Read(ref _state) == 2;

        public Task FlushAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.CompareExchange(ref _state, 1, 0);
            return Task.CompletedTask;
        }

        public void Discard() => Interlocked.CompareExchange(ref _state, 2, 0);

        public ValueTask DisposeAsync()
        {
            Interlocked.CompareExchange(ref _state, 1, 0);
            return ValueTask.CompletedTask;
        }

        public void Dispose() => Interlocked.CompareExchange(ref _state, 1, 0);
    }

    private sealed class ClientCommandBatch(ClientSession session, int watermark) : IClientCommandBatch
    {
        // 0 = active, 1 = flushed, 2 = discarded
        private int _state;

        public int Count => session.BatchCount;
        public bool IsFlushed => Volatile.Read(ref _state) == 1;
        public bool IsDiscarded => Volatile.Read(ref _state) == 2;

        public Task FlushAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.CompareExchange(ref _state, 1, 0) != 0)
            {
                return Task.CompletedTask;
            }

            return session.CompleteBatchAsync(cancellationToken);
        }

        public void Discard()
        {
            if (Interlocked.CompareExchange(ref _state, 2, 0) != 0)
            {
                return;
            }

            session.DiscardFromWatermark(watermark);
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.CompareExchange(ref _state, 1, 0) != 0)
            {
                return;
            }

            await session.CompleteBatchAsync(CancellationToken.None).ConfigureAwait(false);
        }

        public void Dispose()
        {
            if (Interlocked.CompareExchange(ref _state, 1, 0) != 0)
            {
                return;
            }

            session.CompleteBatchNonBlocking();
        }
    }
}

internal sealed class ClientUiSession(ClientSession session, ClientBridgeHost host) : IClientUiSession
{
    private readonly Dictionary<(string WindowId, string ControlPath, string EventName), List<Func<IClientSession, string?, CancellationToken, Task>>> _eventHandlers = [];
    private readonly Dictionary<string, ServerUiWindowHandle> _openWindows = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();
    private bool _closed;

    public async Task<ServerUiWindowHandle> OpenAsync(string virtualPath, string? windowId = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);
        string resolvedId = !string.IsNullOrWhiteSpace(windowId)
            ? windowId.Trim()
            : Path.GetFileNameWithoutExtension(virtualPath);

        var nextHandle = new ServerUiWindowHandle(this, resolvedId, virtualPath, host.ReportHandlerError);
        ServerUiWindowHandle? replaced = null;
        bool isClosed;
        lock (_gate)
        {
            isClosed = _closed || session.IsClosed;
            if (!isClosed)
            {
                _openWindows.TryGetValue(resolvedId, out replaced);
                _openWindows[resolvedId] = nextHandle;
            }
        }

        if (isClosed)
        {
            await nextHandle.MarkClosedAsync(cancellationToken).ConfigureAwait(false);
            return nextHandle;
        }

        if (replaced is not null)
        {
            await replaced.MarkClosedAsync(cancellationToken).ConfigureAwait(false);
        }

        var cmd = new ServerUiCommand(ServerUiCommandKind.OpenWindow, resolvedId, VirtualPath: virtualPath);
        await session.QueueOrSendUiCommandAsync(cmd, cancellationToken).ConfigureAwait(false);
        return nextHandle;
    }

    public async Task CloseAsync(string windowId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(windowId);
        ServerUiWindowHandle? handle;
        lock (_gate)
        {
            _openWindows.Remove(windowId, out handle);
        }

        await session.QueueOrSendUiCommandAsync(new ServerUiCommand(ServerUiCommandKind.CloseWindow, windowId), cancellationToken).ConfigureAwait(false);
        if (handle is not null)
        {
            await handle.MarkClosedAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public Task ReloadAsync(string windowId, CancellationToken cancellationToken = default) =>
        session.QueueOrSendUiCommandAsync(new ServerUiCommand(ServerUiCommandKind.ReloadWindow, windowId), cancellationToken);

    public Task SetTextAsync(string windowId, string controlPath, string text, CancellationToken cancellationToken = default) =>
        session.QueueOrSendUiCommandAsync(new ServerUiCommand(ServerUiCommandKind.SetText, windowId, ControlPath: controlPath, Value: text), cancellationToken);

    public Task SetVisibleAsync(string windowId, string controlPath, bool visible, CancellationToken cancellationToken = default) =>
        session.QueueOrSendUiCommandAsync(new ServerUiCommand(ServerUiCommandKind.SetVisible, windowId, ControlPath: controlPath, BoolValue: visible), cancellationToken);

    public Task SetPropertyAsync(string windowId, string controlPath, string propertyName, string value, CancellationToken cancellationToken = default) =>
        session.QueueOrSendUiCommandAsync(new ServerUiCommand(ServerUiCommandKind.SetProperty, windowId, ControlPath: controlPath, PropertyName: propertyName, Value: value), cancellationToken);

    public IDisposable OnButtonClick(string windowId, string controlPath, Action<IClientSession> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return OnControlEvent(windowId, controlPath, "Clicked", (s, _) => handler(s));
    }

    public IDisposable OnButtonClick(string windowId, string controlPath, Func<IClientSession, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return OnControlEvent(windowId, controlPath, "Clicked", (s, _) => handler(s));
    }

    public IDisposable OnButtonClick(string windowId, string controlPath, Func<IClientSession, CancellationToken, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return OnControlEvent(windowId, controlPath, "Clicked", (s, _, ct) => handler(s, ct));
    }

    public Task<IDisposable> OnButtonClickAsync(string windowId, string controlPath, Action<IClientSession> handler, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return OnControlEventAsync(windowId, controlPath, "Clicked", (s, _) => handler(s), cancellationToken);
    }

    public Task<IDisposable> OnButtonClickAsync(string windowId, string controlPath, Func<IClientSession, Task> handler, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return OnControlEventAsync(windowId, controlPath, "Clicked", (s, _) => handler(s), cancellationToken);
    }

    public Task<IDisposable> OnButtonClickAsync(string windowId, string controlPath, Func<IClientSession, CancellationToken, Task> handler, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return OnControlEventAsync(windowId, controlPath, "Clicked", (s, _, ct) => handler(s, ct), cancellationToken);
    }

    public IDisposable OnControlEvent(string windowId, string controlPath, string eventName, Action<IClientSession, string?> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return OnControlEvent(windowId, controlPath, eventName, (s, val, _) =>
        {
            handler(s, val);
            return Task.CompletedTask;
        });
    }

    public IDisposable OnControlEvent(string windowId, string controlPath, string eventName, Func<IClientSession, string?, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return OnControlEvent(windowId, controlPath, eventName, (s, val, _) => handler(s, val));
    }

    public IDisposable OnControlEvent(string windowId, string controlPath, string eventName, Func<IClientSession, string?, CancellationToken, Task> handler)
    {
        (IDisposable sub, ServerUiCommand? subscribeCmd) = RegisterControlEventHandler(windowId, controlPath, eventName, handler);
        if (subscribeCmd is not null)
        {
            Task sendTask = session.QueueOrSendUiCommandAsync(subscribeCmd, CancellationToken.None);
            if (sendTask.IsFaulted && sendTask.Exception is not null)
            {
                host.ReportHandlerError($"Ui.SubscribeEvent({windowId}/{controlPath}/{eventName})", sendTask.Exception.GetBaseException());
            }
            else if (!sendTask.IsCompleted)
            {
                _ = sendTask.ContinueWith(
                    t => host.ReportHandlerError($"Ui.SubscribeEvent({windowId}/{controlPath}/{eventName})", t.Exception?.GetBaseException() ?? new InvalidOperationException("SubscribeEvent failed.")),
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }

        return sub;
    }

    public Task<IDisposable> OnControlEventAsync(string windowId, string controlPath, string eventName, Action<IClientSession, string?> handler, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return OnControlEventAsync(windowId, controlPath, eventName, (s, val, _) =>
        {
            handler(s, val);
            return Task.CompletedTask;
        }, cancellationToken);
    }

    public Task<IDisposable> OnControlEventAsync(string windowId, string controlPath, string eventName, Func<IClientSession, string?, Task> handler, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return OnControlEventAsync(windowId, controlPath, eventName, (s, val, _) => handler(s, val), cancellationToken);
    }

    public async Task<IDisposable> OnControlEventAsync(string windowId, string controlPath, string eventName, Func<IClientSession, string?, CancellationToken, Task> handler, CancellationToken cancellationToken = default)
    {
        (IDisposable sub, ServerUiCommand? subscribeCmd) = RegisterControlEventHandler(windowId, controlPath, eventName, handler);
        if (subscribeCmd is not null)
        {
            await session.QueueOrSendUiCommandAsync(subscribeCmd, cancellationToken).ConfigureAwait(false);
        }

        return sub;
    }

    private (IDisposable Subscription, ServerUiCommand? SubscribeCommand) RegisterControlEventHandler(
        string windowId,
        string controlPath,
        string eventName,
        Func<IClientSession, string?, CancellationToken, Task> handler)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(windowId);
        ArgumentException.ThrowIfNullOrWhiteSpace(controlPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);
        ArgumentNullException.ThrowIfNull(handler);

        var key = (windowId.ToLowerInvariant(), controlPath.ToLowerInvariant(), eventName.ToLowerInvariant());
        bool firstForKey;
        lock (_gate)
        {
            if (_closed ||
                session.IsClosed ||
                (_openWindows.TryGetValue(windowId, out ServerUiWindowHandle? openWindow) && !openWindow.IsOpen))
            {
                return (ClientBridgeHost.NoOpDisposable.Instance, null);
            }

            if (!_eventHandlers.TryGetValue(key, out List<Func<IClientSession, string?, CancellationToken, Task>>? list))
            {
                list = [];
                _eventHandlers[key] = list;
                firstForKey = true;
            }
            else
            {
                firstForKey = list.Count == 0;
            }

            list.Add(handler);
        }

        ServerUiCommand? cmd = firstForKey
            ? new ServerUiCommand(ServerUiCommandKind.SubscribeEvent, windowId, ControlPath: controlPath, EventName: eventName)
            : null;

        var subscription = new ClientBridgeHost.Subscription(() =>
        {
            lock (_gate)
            {
                if (_eventHandlers.TryGetValue(key, out List<Func<IClientSession, string?, CancellationToken, Task>>? list))
                {
                    list.Remove(handler);
                    if (list.Count == 0)
                    {
                        _eventHandlers.Remove(key);
                    }
                }
            }
        });

        return (subscription, cmd);
    }

    public Task PlayAudioAsync(string pathOrEvent, CancellationToken cancellationToken = default) =>
        session.QueueOrSendUiCommandAsync(new ServerUiCommand(ServerUiCommandKind.PlayAudio, string.Empty, Value: pathOrEvent), cancellationToken);

    public Task PlayEffectAsync(uint objectId, string effectPath, CancellationToken cancellationToken = default) =>
        session.QueueOrSendUiCommandAsync(new ServerUiCommand(ServerUiCommandKind.PlayEffect, string.Empty, ControlPath: objectId.ToString(System.Globalization.CultureInfo.InvariantCulture), Value: effectPath), cancellationToken);

    public Task<ServerSlotButtonHandle> RegisterSlotButtonAsync(ScreenSlot slot, string id, string text, SlotAttachmentOptions? options = null, CancellationToken cancellationToken = default) =>
        session.Phase1.RegisterSlotButtonAsync(slot, id, text, options, cancellationToken);

    public Task<ServerSlotButtonHandle> RegisterSlotButtonAsync(ScreenSlot slot, string id, string text, Action<IClientSession> onClick, SlotAttachmentOptions? options = null, CancellationToken cancellationToken = default) =>
        session.Phase1.RegisterSlotButtonAsync(slot, id, text, onClick, options, cancellationToken);

    public Task<ServerSlotButtonHandle> RegisterSlotButtonAsync(ScreenSlot slot, string id, string text, Func<IClientSession, Task> onClick, SlotAttachmentOptions? options = null, CancellationToken cancellationToken = default) =>
        session.Phase1.RegisterSlotButtonAsync(slot, id, text, onClick, options, cancellationToken);

    public Task<ServerSlotButtonHandle> RegisterSlotButtonAsync(ScreenSlot slot, string id, string text, Func<IClientSession, CancellationToken, Task> onClick, SlotAttachmentOptions? options = null, CancellationToken cancellationToken = default) =>
        session.Phase1.RegisterSlotButtonAsync(slot, id, text, onClick, options, cancellationToken);

    public Task RemoveSlotButtonAsync(ScreenSlot slot, string id, CancellationToken cancellationToken = default) =>
        session.Phase1.RemoveSlotButtonAsync(slot, id, cancellationToken);

    public Task<IDisposable> OnSlotButtonClickAsync(ScreenSlot slot, string id, Action<IClientSession> handler, CancellationToken cancellationToken = default) =>
        session.Phase1.OnSlotButtonClickAsync(slot, id, handler, cancellationToken);

    public Task<IDisposable> OnSlotButtonClickAsync(ScreenSlot slot, string id, Func<IClientSession, Task> handler, CancellationToken cancellationToken = default) =>
        session.Phase1.OnSlotButtonClickAsync(slot, id, handler, cancellationToken);

    public Task<IDisposable> OnSlotButtonClickAsync(ScreenSlot slot, string id, Func<IClientSession, CancellationToken, Task> handler, CancellationToken cancellationToken = default) =>
        session.Phase1.OnSlotButtonClickAsync(slot, id, handler, cancellationToken);

    public Task ShowToastAsync(string title, string message, ToastSeverity severity = ToastSeverity.Info, int durationMs = 4000, CancellationToken cancellationToken = default) =>
        session.Phase1.ShowToastAsync(title, message, severity, durationMs, cancellationToken);

    public IClientCommandBatch BeginBatch() => session.BeginBatch();

    public Task FlushAsync(CancellationToken cancellationToken = default) => session.FlushAsync(cancellationToken);

    public async Task BatchAsync(Func<IClientUiSession, Task> action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        IClientCommandBatch batch = BeginBatch();
        try
        {
            await action(this).ConfigureAwait(false);
            await batch.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            batch.Discard();
            throw;
        }
    }

    public async Task BatchAsync(Func<IClientUiSession, CancellationToken, Task> action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        IClientCommandBatch batch = BeginBatch();
        try
        {
            await action(this, cancellationToken).ConfigureAwait(false);
            await batch.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            batch.Discard();
            throw;
        }
    }

    internal async Task DispatchEventAsync(ClientUiEventNotification uiEvent, CancellationToken cancellationToken)
    {
        if (string.Equals(uiEvent.EventName, "Closed", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(uiEvent.WindowId))
        {
            ServerUiWindowHandle? closedHandle;
            lock (_gate)
            {
                _openWindows.Remove(uiEvent.WindowId, out closedHandle);
            }

            if (closedHandle is not null)
            {
                await closedHandle.MarkClosedAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        var key = (uiEvent.WindowId.ToLowerInvariant(), uiEvent.ControlPath.ToLowerInvariant(), uiEvent.EventName.ToLowerInvariant());
        Func<IClientSession, string?, CancellationToken, Task>[] handlers;
        lock (_gate)
        {
            handlers = _eventHandlers.TryGetValue(key, out List<Func<IClientSession, string?, CancellationToken, Task>>? list) ? [.. list] : [];
        }

        foreach (Func<IClientSession, string?, CancellationToken, Task> handler in handlers)
        {
            try
            {
                await handler(session, uiEvent.Value, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                host.ReportHandlerError($"Ui.{uiEvent.EventName}({uiEvent.WindowId}/{uiEvent.ControlPath})", ex);
            }
        }
    }

    internal async Task CloseAllWindowsAsync(CancellationToken cancellationToken)
    {
        ServerUiWindowHandle[] handles;
        lock (_gate)
        {
            _closed = true;
            handles = [.. _openWindows.Values];
            _openWindows.Clear();
            _eventHandlers.Clear();
        }

        foreach (ServerUiWindowHandle handle in handles)
        {
            await handle.MarkClosedAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    internal void CloseAllWindowsNonBlocking()
    {
        ServerUiWindowHandle[] handles;
        lock (_gate)
        {
            _closed = true;
            handles = [.. _openWindows.Values];
            _openWindows.Clear();
            _eventHandlers.Clear();
        }

        foreach (ServerUiWindowHandle handle in handles)
        {
            handle.MarkClosedNonBlocking();
        }
    }
}
