using System.Collections.Concurrent;
using System.Text.Json;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Sdk.Extend;
using LocalExile.Client.Sdk.Protocol;

namespace LocalExile.Client.Host.Transport;

/// <summary>
/// Pluggable client-side wire transport carrying <see cref="ModEnvelope"/> frames to and from the LocalExile server.
/// </summary>
public interface IClientTransport : IDisposable
{
    /// <summary>Describes the active transport configuration.</summary>
    NetTransportInfo Info { get; }

    /// <summary>Raised when a complete <see cref="ModEnvelope"/> arrives from the server.</summary>
    event Action<ModEnvelope>? EnvelopeReceived;

    /// <summary>Encodes and sends an envelope to the server.</summary>
    void SendEnvelope(ModEnvelope envelope);
}

/// <summary>
/// Primary NativeMods transport riding an unused slot in the 3.29 ruleset creator array:
/// S→C <c>0x2c9</c> (length-delimited by client filter, max 65535 bytes) and C→S <c>0x2ca</c>.
/// Transparently splits payloads larger than 65,535 bytes across <c>NMCK</c> v1 chunks and reassembles incoming chunks.
/// Stock clients without the extender simply log one line and drop traffic safely.
/// </summary>
public sealed class HostRulesetTransport : IClientTransport
{
    private readonly INativeBridge _bridge;
    private readonly byte _rulesetId;
    private readonly IDisposable _subscription;
    private readonly EnvelopeChunkReassembler _reassembler = new();
    private readonly NetTransportInfo _baseInfo;

    /// <inheritdoc/>
    public NetTransportInfo Info =>
        _bridge.SupportsConnectionToken
            ? _baseInfo with { IsConnected = _bridge.GetActiveConnectionToken() != 0 }
            : _baseInfo;

    /// <inheritdoc/>
    public event Action<ModEnvelope>? EnvelopeReceived;

    /// <summary>Creates a new <see cref="HostRulesetTransport"/> bound to <paramref name="rulesetId"/>.</summary>
    public HostRulesetTransport(INativeBridge bridge, byte rulesetId = IRulesetRegistry.DefaultHostChannelRulesetId)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        if (rulesetId > IRulesetRegistry.MaxRulesetId)
        {
            throw new ArgumentOutOfRangeException(nameof(rulesetId));
        }

        _bridge = bridge;
        _rulesetId = rulesetId;
        _baseInfo = new NetTransportInfo(
            NetTransportKind.HostRuleset,
            IncomingOpcode: IOpcodeRegistry.ServerRulesetOpcode,
            OutgoingOpcode: IOpcodeRegistry.ClientRulesetOpcode,
            RulesetId: rulesetId,
            MaxPayloadBytes: MessageCodec.MaxRulesetPayloadBytes,
            IsConnected: true);

        _subscription = _bridge.RegisterRulesetReceiver(_rulesetId, OnRawRulesetPayload);
    }

    /// <inheritdoc/>
    public void SendEnvelope(ModEnvelope envelope)
    {
        IReadOnlyList<byte[]> frames = MessageCodec.EncodeChunkedFrames(
            envelope,
            maxSingleFrameBytes: MessageCodec.MaxRulesetPayloadBytes,
            maxChunkSliceBytes: MessageCodec.DefaultRulesetChunkSliceBytes);

        foreach (byte[] frame in frames)
        {
            _bridge.SendRulesetPacket(_rulesetId, frame);
        }
    }

    private void OnRawRulesetPayload(ReadOnlyMemory<byte> payload)
    {
        if (_reassembler.TryProcessFrame(payload.Span, out ModEnvelope? env) && env is not null)
        {
            EnvelopeReceived?.Invoke(env);
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _subscription.Dispose();
        _reassembler.Clear();
    }
}

/// <summary>
/// Chat fallback transport matching spike S4:
/// S→C <c>0x17</c> chat lines prefixed with <c>##NM env </c> / <c>##NM chk </c> are intercepted and hidden from chat;
/// C→S <c>0x15</c> chat commands prefixed with <c>/nm env </c> / <c>/nm chk </c> carry encoded or chunked envelopes back to the server.
/// </summary>
public sealed class ChatFallbackTransport : IClientTransport
{
    private readonly INativeBridge _bridge;
    private readonly IDisposable _subscription;
    private readonly EnvelopeChunkReassembler _reassembler = new();
    private readonly NetTransportInfo _baseInfo;

    /// <inheritdoc/>
    public NetTransportInfo Info =>
        _bridge.SupportsConnectionToken
            ? _baseInfo with { IsConnected = _bridge.GetActiveConnectionToken() != 0 }
            : _baseInfo;

    /// <inheritdoc/>
    public event Action<ModEnvelope>? EnvelopeReceived;

    /// <summary>Creates a new <see cref="ChatFallbackTransport"/>.</summary>
    public ChatFallbackTransport(INativeBridge bridge)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        _bridge = bridge;
        _baseInfo = new NetTransportInfo(
            NetTransportKind.ChatFallback,
            IncomingOpcode: 0x0017,
            OutgoingOpcode: 0x0015,
            RulesetId: null,
            MaxPayloadBytes: 2048,
            IsConnected: true);

        _subscription = _bridge.RegisterChatInterceptor(OnIncomingChat);
    }

    /// <inheritdoc/>
    public void SendEnvelope(ModEnvelope envelope)
    {
        IReadOnlyList<byte[]> frames = MessageCodec.EncodeChunkedFrames(
            envelope,
            maxSingleFrameBytes: Info.MaxPayloadBytes,
            maxChunkSliceBytes: MessageCodec.DefaultChatChunkSliceBytes);

        if (frames.Count == 1 && !MessageCodec.IsChunkFrame(frames[0]))
        {
            string cmd = $"{MessageCodec.ClientChatCommandPrefix}env {Convert.ToBase64String(frames[0])}";
            _bridge.SendChatLine(cmd);
            return;
        }

        foreach (byte[] chunk in frames)
        {
            _bridge.SendChatLine(MessageCodec.EncodeClientChatChunk(chunk));
        }
    }

    private bool OnIncomingChat(string sender, string text)
    {
        if (MessageCodec.TryDecodeServerChatChunk(text, out byte[]? chunkFrame) && chunkFrame is not null)
        {
            if (_reassembler.TryProcessFrame(chunkFrame, out ModEnvelope? reassembled) && reassembled is not null)
            {
                EnvelopeReceived?.Invoke(reassembled);
            }

            return true;
        }

        if (!MessageCodec.TryDecodeServerChatEnvelope(text, out ModEnvelope? envelope) || envelope is null)
        {
            return false;
        }

        EnvelopeReceived?.Invoke(envelope);
        return true; // Suppress ##NM line from the in-game chat box.
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _subscription.Dispose();
        _reassembler.Clear();
    }
}

/// <summary>
/// Central envelope router dispatching incoming <see cref="ModEnvelope"/> messages to per-channel <see cref="ClientNetChannel"/> instances.
/// </summary>
public sealed class ClientChannelRouter : IDisposable
{
    private readonly INativeBridge _bridge;
    private readonly IOpcodeRegistry _opcodes;
    private readonly IModScheduler? _scheduler;
    private readonly Dictionary<(string Channel, string MessageType), List<Action<ModEnvelope>>> _typedHandlers = [];
    private readonly Lock _gate = new();
    private IClientTransport _transport;
    private long _sequence;
    private ServerHandshake? _lastHandshake;

    /// <summary>Creates a router over <paramref name="transport"/>.</summary>
    public ClientChannelRouter(INativeBridge bridge, IOpcodeRegistry opcodes, IClientTransport transport, IModScheduler? scheduler = null)
    {
        _bridge = bridge;
        _opcodes = opcodes;
        _transport = transport;
        _scheduler = scheduler;
        _transport.EnvelopeReceived += DispatchEnvelope;
    }

    /// <summary>Gets the active underlying transport info.</summary>
    public NetTransportInfo TransportInfo => _transport.Info;

    /// <summary>Gets whether the client/server handshake has completed on the active connection.</summary>
    public bool IsHandshakeComplete => Volatile.Read(ref _lastHandshake) is not null;

    /// <summary>Raised whenever the server acknowledges the client extender handshake.</summary>
    public event Action<ServerHandshake>? HandshakeCompleted;

    internal IModScheduler? Scheduler => _scheduler;

    internal void NotifyHandshakeCompleted(ServerHandshake handshake)
    {
        Volatile.Write(ref _lastHandshake, handshake);
        HandshakeCompleted?.Invoke(handshake);
    }

    internal void ResetHandshakeState()
    {
        Volatile.Write(ref _lastHandshake, null);
    }

    /// <summary>Switches the active transport (for example falling back from HostRuleset to ChatFallback).</summary>
    public void SwitchTransport(IClientTransport nextTransport)
    {
        ArgumentNullException.ThrowIfNull(nextTransport);
        lock (_gate)
        {
            _transport.EnvelopeReceived -= DispatchEnvelope;
            _transport.Dispose();
            _transport = nextTransport;
            _transport.EnvelopeReceived += DispatchEnvelope;
        }
    }

    /// <summary>Creates a scoped <see cref="INetChannel"/> for a mod or system channel.</summary>
    public INetChannel CreateChannel(string channelId, Action<string, Action>? faultGuard = null) =>
        new ClientNetChannel(this, _bridge, _opcodes, channelId, faultGuard);

    internal int GetSubscriptionCount(string channelId, string? messageTypePrefix = null)
    {
        lock (_gate)
        {
            int count = 0;
            foreach (KeyValuePair<(string Channel, string MessageType), List<Action<ModEnvelope>>> kvp in _typedHandlers)
            {
                if (!string.Equals(kvp.Key.Channel, channelId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (messageTypePrefix is null || kvp.Key.MessageType.StartsWith(messageTypePrefix, StringComparison.Ordinal))
                {
                    count += kvp.Value.Count;
                }
            }

            return count;
        }
    }

    internal void SendTyped<T>(string channelId, T payload, string? messageType)
    {
        long seq = Interlocked.Increment(ref _sequence);
        ModEnvelope envelope = MessageCodec.CreateTypedEnvelope(channelId, payload, messageType, seq);
        _transport.SendEnvelope(envelope);
    }

    internal void SendRawEnvelopeJson(string channelId, string messageType, string payloadJson)
    {
        long seq = Interlocked.Increment(ref _sequence);
        var envelope = new ModEnvelope(channelId, messageType, payloadJson, SdkVersion.ProtocolVersion, seq);
        _transport.SendEnvelope(envelope);
    }

    internal IDisposable SubscribeEnvelope(string channelId, string messageType, Action<ModEnvelope> handler)
    {
        var key = (channelId.ToLowerInvariant(), messageType);
        lock (_gate)
        {
            if (!_typedHandlers.TryGetValue(key, out List<Action<ModEnvelope>>? list))
            {
                list = [];
                _typedHandlers[key] = list;
            }

            list.Add(handler);
        }

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                if (_typedHandlers.TryGetValue(key, out List<Action<ModEnvelope>>? list))
                {
                    list.Remove(handler);
                }
            }
        });
    }

    internal void DispatchEnvelope(ModEnvelope envelope)
    {
        var key = (envelope.Channel.ToLowerInvariant(), envelope.MessageType);
        Action<ModEnvelope>[] handlers;
        lock (_gate)
        {
            handlers = _typedHandlers.TryGetValue(key, out List<Action<ModEnvelope>>? list) ? [.. list] : [];
        }

        foreach (Action<ModEnvelope> handler in handlers)
        {
            handler(envelope);
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _transport.EnvelopeReceived -= DispatchEnvelope;
        _transport.Dispose();
    }
}

internal sealed class ClientNetChannel(
    ClientChannelRouter router,
    INativeBridge bridge,
    IOpcodeRegistry opcodes,
    string channelId,
    Action<string, Action>? faultGuard) : INetChannel, IDisposable
{
    private const string RpcRequestPrefix = "__rpc_req:";
    private const string RpcResponsePrefix = "__rpc_resp:";
    private static readonly TimeSpan DefaultRpcTimeout = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<string, (Action<string> OnResponse, Action Cancel)> _pendingRpcs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IDisposable> _rpcRespSubs = new(StringComparer.Ordinal);
    private readonly Lock _rpcGate = new();
    private long _rpcCounter;
    private bool _disposed;

    public string ChannelId => channelId;

    public NetTransportInfo Transport => router.TransportInfo;

    public bool IsHandshakeComplete => router.IsHandshakeComplete;

    public event Action<ServerHandshake>? HandshakeCompleted
    {
        add => router.HandshakeCompleted += value;
        remove => router.HandshakeCompleted -= value;
    }

    public void Send<T>(T message, string? messageType = null) =>
        router.SendTyped(channelId, message, messageType);

    public void SendRaw(ushort opcode, ReadOnlySpan<byte> payload) =>
        bridge.SendRawPacket(opcode, payload);

    public IDisposable On<T>(Action<T> handler, string? messageType = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        string typeName = string.IsNullOrWhiteSpace(messageType) ? typeof(T).Name : messageType;
        return router.SubscribeEnvelope(channelId, typeName, env =>
        {
            if (faultGuard is not null)
            {
                faultGuard(channelId, () =>
                {
                    T payload = MessageCodec.DeserializePayload<T>(env);
                    handler(payload);
                });
            }
            else
            {
                T payload = MessageCodec.DeserializePayload<T>(env);
                handler(payload);
            }
        });
    }

    public IDisposable OnGameThread<T>(Action<T> handler, string? messageType = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return On<T>(payload =>
        {
            IModScheduler? sched = router.Scheduler;
            if (sched is not null && !sched.IsOnGameThread)
            {
                sched.RunOnGameThread(() => InvokeGuarded(() => handler(payload)));
            }
            else
            {
                handler(payload);
            }
        }, messageType);
    }

    public IDisposable OnRaw(ushort opcode, Action<ReadOnlyMemory<byte>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return opcodes.RegisterHandler(opcode, data =>
        {
            if (faultGuard is not null)
            {
                faultGuard(channelId, () => handler(data));
            }
            else
            {
                handler(data);
            }
        }, channelId);
    }

    public async Task<TResp> RequestAsync<TReq, TResp>(
        TReq request,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);

        string reqType = typeof(TReq).Name;
        string respType = typeof(TResp).Name;
        string respMsgType = RpcResponsePrefix + respType;
        EnsureRpcResponseSubscription(respMsgType);

        string corrId = $"{channelId}-{Interlocked.Increment(ref _rpcCounter)}-{Guid.NewGuid():N}";
        var tcs = new TaskCompletionSource<TResp>(TaskCreationOptions.RunContinuationsAsynchronously);

        Action<string> onResponse = rawEnvJson =>
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(rawEnvJson);
                JsonElement root = doc.RootElement;
                bool succeeded = !root.TryGetProperty("succeeded", out JsonElement sEl) || sEl.ValueKind != JsonValueKind.False;
                if (!succeeded)
                {
                    string err = root.TryGetProperty("error", out JsonElement eEl) && eEl.ValueKind == JsonValueKind.String
                        ? eEl.GetString() ?? "Remote RPC handler returned an error."
                        : "Remote RPC handler returned an error.";
                    tcs.TrySetException(new InvalidOperationException(err));
                    return;
                }

                if (root.TryGetProperty("payload", out JsonElement payloadEl))
                {
                    TResp? result = CollectibleJsonCodec.DeserializeElement<TResp>(payloadEl);
                    if (result is not null || default(TResp) is null)
                    {
                        tcs.TrySetResult(result!);
                        return;
                    }
                }

                tcs.TrySetException(new InvalidDataException($"RPC response '{respType}' (correlationId='{corrId}') had a missing or null payload."));
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        };

        _pendingRpcs[corrId] = (onResponse, () => tcs.TrySetCanceled());
        if (Volatile.Read(ref _disposed))
        {
            _pendingRpcs.TryRemove(corrId, out _);
            throw new ObjectDisposedException(nameof(ClientNetChannel));
        }

        // Wire format matching ServerBridge 1.6.0 (#11):
        // MessageType = "__rpc_req:" + reqType, JSON {"correlationId","requestType","responseType","payload":<TReq>}
        string payloadJson = CollectibleJsonCodec.Serialize(request, request?.GetType() ?? typeof(TReq));
        string reqEnvelopeJson = BuildRpcRequestJson(corrId, reqType, respType, payloadJson);

        try
        {
            router.SendRawEnvelopeJson(channelId, RpcRequestPrefix + reqType, reqEnvelopeJson);

            TimeSpan effectiveTimeout = timeout ?? DefaultRpcTimeout;
            using var timeoutCts = new CancellationTokenSource(effectiveTimeout > TimeSpan.Zero ? effectiveTimeout : DefaultRpcTimeout);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
            using CancellationTokenRegistration reg = linkedCts.Token.Register(() =>
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    tcs.TrySetCanceled(cancellationToken);
                }
                else
                {
                    tcs.TrySetException(new TimeoutException(
                        $"RPC request '{reqType}' -> '{respType}' on channel '{channelId}' timed out after {effectiveTimeout.TotalMilliseconds:F0} ms."));
                }
            });

            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            _pendingRpcs.TryRemove(corrId, out _);
        }
    }

    public IDisposable OnRequest<TReq, TResp>(Func<TReq, TResp> handler, string? requestMessageType = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return OnRequestAsync<TReq, TResp>(req => Task.FromResult(handler(req)), requestMessageType);
    }

    public IDisposable OnRequestAsync<TReq, TResp>(Func<TReq, Task<TResp>> handler, string? requestMessageType = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        string reqType = string.IsNullOrWhiteSpace(requestMessageType) ? typeof(TReq).Name : requestMessageType.Trim();
        string respType = typeof(TResp).Name;
        return router.SubscribeEnvelope(channelId, RpcRequestPrefix + reqType, env =>
        {
            _ = HandleIncomingRpcAsync(env, respType, handler);
        });
    }

    private async Task HandleIncomingRpcAsync<TReq, TResp>(ModEnvelope env, string defaultRespType, Func<TReq, Task<TResp>> handler)
    {
        string corrId = string.Empty;
        string respType = defaultRespType;
        try
        {
            TReq? reqPayload;
            using (JsonDocument doc = JsonDocument.Parse(env.PayloadJson))
            {
                JsonElement root = doc.RootElement;
                if (root.TryGetProperty("correlationId", out JsonElement cEl) && cEl.ValueKind == JsonValueKind.String)
                {
                    corrId = cEl.GetString() ?? string.Empty;
                }

                if (root.TryGetProperty("responseType", out JsonElement rtEl) && rtEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(rtEl.GetString()))
                {
                    respType = rtEl.GetString()!;
                }

                reqPayload = root.TryGetProperty("payload", out JsonElement pEl)
                    ? CollectibleJsonCodec.DeserializeElement<TReq>(pEl)
                    : default;
            }

            if (reqPayload is null && default(TReq) is not null)
            {
                throw new InvalidDataException($"RPC request payload for '{typeof(TReq).Name}' was null.");
            }

            TResp response = await handler(reqPayload!).ConfigureAwait(false);
            string respPayloadJson = CollectibleJsonCodec.Serialize(response, response?.GetType() ?? typeof(TResp));
            string respJson = BuildRpcResponseJson(corrId, succeeded: true, error: null, respPayloadJson);
            router.SendRawEnvelopeJson(channelId, RpcResponsePrefix + respType, respJson);
        }
        catch (Exception ex)
        {
            if (!string.IsNullOrEmpty(corrId))
            {
                string respJson = BuildRpcResponseJson(corrId, succeeded: false, error: ex.Message, payloadJson: "null");
                try
                {
                    router.SendRawEnvelopeJson(channelId, RpcResponsePrefix + respType, respJson);
                }
                catch
                {
                }
            }
        }
    }

    private void EnsureRpcResponseSubscription(string respMsgType)
    {
        lock (_rpcGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_rpcRespSubs.ContainsKey(respMsgType))
            {
                return;
            }

            IDisposable sub = router.SubscribeEnvelope(channelId, respMsgType, env =>
            {
                string? corrId = null;
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(env.PayloadJson);
                    if (doc.RootElement.TryGetProperty("correlationId", out JsonElement cEl) && cEl.ValueKind == JsonValueKind.String)
                    {
                        corrId = cEl.GetString();
                    }
                }
                catch
                {
                    return;
                }

                if (!string.IsNullOrEmpty(corrId) && _pendingRpcs.TryRemove(corrId, out var pending))
                {
                    pending.OnResponse(env.PayloadJson);
                }
            });
            _rpcRespSubs[respMsgType] = sub;
        }
    }

    public void Dispose()
    {
        IDisposable[] subs;
        lock (_rpcGate)
        {
            if (_disposed)
            {
                return;
            }

            Volatile.Write(ref _disposed, true);
            subs = [.. _rpcRespSubs.Values];
            _rpcRespSubs.Clear();
        }

        foreach (IDisposable sub in subs)
        {
            try { sub.Dispose(); } catch { }
        }

        foreach (string key in _pendingRpcs.Keys.ToArray())
        {
            if (_pendingRpcs.TryRemove(key, out var pending))
            {
                try { pending.Cancel(); } catch { }
            }
        }
    }

    private static string BuildRpcRequestJson(string correlationId, string requestType, string responseType, string payloadJson)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("correlationId", correlationId);
            w.WriteString("requestType", requestType);
            w.WriteString("responseType", responseType);
            w.WritePropertyName("payload");
            w.WriteRawValue(payloadJson);
            w.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static string BuildRpcResponseJson(string correlationId, bool succeeded, string? error, string payloadJson)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("correlationId", correlationId);
            w.WriteBoolean("succeeded", succeeded);
            if (error is not null)
            {
                w.WriteString("error", error);
            }
            else
            {
                w.WriteNull("error");
            }

            w.WritePropertyName("payload");
            w.WriteRawValue(payloadJson);
            w.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private void InvokeGuarded(Action action)
    {
        if (faultGuard is not null)
        {
            faultGuard(channelId, action);
        }
        else
        {
            action();
        }
    }
}
