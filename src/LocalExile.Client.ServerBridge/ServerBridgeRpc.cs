using System.Buffers;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using LocalExile.Client.Sdk.Protocol;

namespace LocalExile.Client.ServerBridge;

/// <summary>
/// Scoped server-side mod messaging channel bound to a single <see cref="IClientSession"/> and logical channel id.
/// Mirrors the client-side <see cref="Sdk.Engine.INetChannel"/> with typed <see cref="SendAsync{T}"/>,
/// <see cref="On{T}(Action{T}, string?)"/>, and correlated request/response <see cref="RequestAsync{TReq, TResp}"/>.
/// </summary>
public interface IServerModChannel
{
    /// <summary>Logical mod channel identifier.</summary>
    string ChannelId { get; }

    /// <summary>Underlying connected client session.</summary>
    IClientSession Session { get; }

    /// <summary>Sends a typed message record to the client on <see cref="ChannelId"/>.</summary>
    Task SendAsync<T>(T message, string? messageType = null, CancellationToken cancellationToken = default);

    /// <summary>Subscribes synchronously to incoming typed messages from the client on <see cref="ChannelId"/>.</summary>
    IDisposable On<T>(Action<T> handler, string? messageType = null);

    /// <summary>Subscribes asynchronously to incoming typed messages from the client on <see cref="ChannelId"/>.</summary>
    IDisposable On<T>(Func<T, Task> handler, string? messageType = null);

    /// <summary>Subscribes asynchronously with cancellation support to incoming typed messages from the client on <see cref="ChannelId"/>.</summary>
    IDisposable On<T>(Func<T, CancellationToken, Task> handler, string? messageType = null);

    /// <summary>
    /// Sends a correlated request <typeparamref name="TReq"/> on <see cref="ChannelId"/> and awaits the matching
    /// <typeparamref name="TResp"/> response from the client within <paramref name="timeout"/> (defaults to 5 seconds).
    /// </summary>
    Task<TResp> RequestAsync<TReq, TResp>(
        TReq request,
        TimeSpan? timeout = null,
        string? requestMessageType = null,
        string? responseMessageType = null,
        CancellationToken cancellationToken = default);

    /// <summary>Registers a synchronous RPC handler answering client-initiated <c>RequestAsync</c> calls on <see cref="ChannelId"/>.</summary>
    IDisposable OnRequest<TReq, TResp>(
        Func<TReq, TResp> handler,
        string? requestMessageType = null,
        string? responseMessageType = null);

    /// <summary>Registers an asynchronous RPC handler answering client-initiated <c>RequestAsync</c> calls on <see cref="ChannelId"/>.</summary>
    IDisposable OnRequest<TReq, TResp>(
        Func<TReq, Task<TResp>> handler,
        string? requestMessageType = null,
        string? responseMessageType = null);

    /// <summary>Registers an asynchronous RPC handler with cancellation support answering client-initiated <c>RequestAsync</c> calls on <see cref="ChannelId"/>.</summary>
    IDisposable OnRequest<TReq, TResp>(
        Func<TReq, CancellationToken, Task<TResp>> handler,
        string? requestMessageType = null,
        string? responseMessageType = null);
}

/// <summary>
/// Wire codec for correlated <c>RequestAsync&lt;TReq, TResp&gt;</c> / <c>OnRequest&lt;TReq, TResp&gt;</c> envelopes
/// exchanged between <see cref="IServerModChannel"/> / <see cref="IClientSession"/> and client <see cref="Sdk.Engine.INetChannel"/>.
/// Uses <see cref="Utf8JsonWriter"/> and <see cref="JsonDocument"/> directly so collectible ALCs are never pinned.
/// </summary>
public static class ServerBridgeRpcCodec
{
    /// <summary><see cref="ModEnvelope.MessageType"/> prefix identifying a correlated RPC request.</summary>
    public const string RequestMessageTypePrefix = "__rpc_req:";

    /// <summary><see cref="ModEnvelope.MessageType"/> prefix identifying a correlated RPC response.</summary>
    public const string ResponseMessageTypePrefix = "__rpc_resp:";

    /// <summary>Builds the wire <see cref="ModEnvelope.MessageType"/> for an RPC request.</summary>
    public static string FormatRequestMessageType(string requestType) =>
        $"{RequestMessageTypePrefix}{requestType}";

    /// <summary>Builds the wire <see cref="ModEnvelope.MessageType"/> for an RPC response.</summary>
    public static string FormatResponseMessageType(string responseType) =>
        $"{ResponseMessageTypePrefix}{responseType}";

    /// <summary>Returns <c>true</c> if <paramref name="messageType"/> is a correlated RPC request discriminator.</summary>
    public static bool TryExtractRequestType(string messageType, out string requestType)
    {
        if (!string.IsNullOrEmpty(messageType) &&
            messageType.StartsWith(RequestMessageTypePrefix, StringComparison.Ordinal))
        {
            requestType = messageType[RequestMessageTypePrefix.Length..];
            return requestType.Length > 0;
        }

        requestType = string.Empty;
        return false;
    }

    /// <summary>Returns <c>true</c> if <paramref name="messageType"/> is a correlated RPC response discriminator.</summary>
    public static bool IsResponseMessageType(string messageType) =>
        !string.IsNullOrEmpty(messageType) &&
        messageType.StartsWith(ResponseMessageTypePrefix, StringComparison.Ordinal);

    /// <summary>Encodes an RPC request wrapper JSON payload embedding <paramref name="payloadJson"/>.</summary>
    public static string EncodeRequestWrapperJson(
        string correlationId,
        string requestType,
        string responseType,
        string payloadJson)
    {
        var buffer = new ArrayBufferWriter<byte>(Math.Max(128, payloadJson.Length + 96));
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("correlationId", correlationId);
            writer.WriteString("requestType", requestType);
            writer.WriteString("responseType", responseType);
            writer.WritePropertyName("payload");
            writer.WriteRawValue(string.IsNullOrWhiteSpace(payloadJson) ? "null" : payloadJson);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>Encodes an RPC response wrapper JSON payload embedding optional <paramref name="payloadJson"/>.</summary>
    public static string EncodeResponseWrapperJson(
        string correlationId,
        bool succeeded,
        string? error,
        string? payloadJson)
    {
        var buffer = new ArrayBufferWriter<byte>(Math.Max(128, (payloadJson?.Length ?? 4) + 96));
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("correlationId", correlationId);
            writer.WriteBoolean("succeeded", succeeded);
            if (error is not null)
            {
                writer.WriteString("error", error);
            }
            else
            {
                writer.WriteNull("error");
            }

            writer.WritePropertyName("payload");
            if (succeeded && !string.IsNullOrWhiteSpace(payloadJson))
            {
                writer.WriteRawValue(payloadJson);
            }
            else
            {
                writer.WriteNullValue();
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>Attempts to parse a correlated RPC request wrapper JSON object.</summary>
    public static bool TryParseRequestWrapperJson(
        string json,
        out string correlationId,
        out string requestType,
        out string responseType,
        out string payloadJson)
    {
        correlationId = string.Empty;
        requestType = string.Empty;
        responseType = string.Empty;
        payloadJson = "null";

        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!TryGetPropertyIgnoreCase(doc.RootElement, "correlationId", out JsonElement corrEl) ||
                corrEl.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(corrEl.GetString()))
            {
                return false;
            }

            correlationId = corrEl.GetString()!;

            if (TryGetPropertyIgnoreCase(doc.RootElement, "requestType", out JsonElement reqTypeEl) &&
                reqTypeEl.ValueKind == JsonValueKind.String)
            {
                requestType = reqTypeEl.GetString() ?? string.Empty;
            }

            if (TryGetPropertyIgnoreCase(doc.RootElement, "responseType", out JsonElement respTypeEl) &&
                respTypeEl.ValueKind == JsonValueKind.String)
            {
                responseType = respTypeEl.GetString() ?? string.Empty;
            }

            if (TryGetPropertyIgnoreCase(doc.RootElement, "payload", out JsonElement payloadEl))
            {
                payloadJson = payloadEl.GetRawText();
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Attempts to parse a correlated RPC response wrapper JSON object.</summary>
    public static bool TryParseResponseWrapperJson(
        string json,
        out string correlationId,
        out bool succeeded,
        out string? error,
        out string payloadJson)
    {
        correlationId = string.Empty;
        succeeded = false;
        error = null;
        payloadJson = "null";

        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!TryGetPropertyIgnoreCase(doc.RootElement, "correlationId", out JsonElement corrEl) ||
                corrEl.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(corrEl.GetString()))
            {
                return false;
            }

            correlationId = corrEl.GetString()!;

            if (TryGetPropertyIgnoreCase(doc.RootElement, "succeeded", out JsonElement okEl))
            {
                succeeded = okEl.ValueKind == JsonValueKind.True;
            }

            if (TryGetPropertyIgnoreCase(doc.RootElement, "error", out JsonElement errEl) &&
                errEl.ValueKind == JsonValueKind.String)
            {
                error = errEl.GetString();
            }

            if (TryGetPropertyIgnoreCase(doc.RootElement, "payload", out JsonElement payloadEl))
            {
                payloadJson = payloadEl.GetRawText();
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value))
        {
            return true;
        }

        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }
}

internal sealed class ServerModChannel(IClientSession session, string channelId) : IServerModChannel
{
    public string ChannelId { get; } = channelId;

    public IClientSession Session { get; } = session;

    public Task SendAsync<T>(T message, string? messageType = null, CancellationToken cancellationToken = default) =>
        Session.SendAsync(ChannelId, message, messageType, cancellationToken);

    public IDisposable On<T>(Action<T> handler, string? messageType = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Session.On<T>(ChannelId, (_, payload) => handler(payload), messageType);
    }

    public IDisposable On<T>(Func<T, Task> handler, string? messageType = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Session.On<T>(ChannelId, (_, payload) => handler(payload), messageType);
    }

    public IDisposable On<T>(Func<T, CancellationToken, Task> handler, string? messageType = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Session.On<T>(ChannelId, (_, payload, ct) => handler(payload, ct), messageType);
    }

    public Task<TResp> RequestAsync<TReq, TResp>(
        TReq request,
        TimeSpan? timeout = null,
        string? requestMessageType = null,
        string? responseMessageType = null,
        CancellationToken cancellationToken = default) =>
        Session.RequestAsync<TReq, TResp>(
            ChannelId,
            request,
            timeout,
            requestMessageType,
            responseMessageType,
            cancellationToken);

    public IDisposable OnRequest<TReq, TResp>(
        Func<TReq, TResp> handler,
        string? requestMessageType = null,
        string? responseMessageType = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Session.OnRequest<TReq, TResp>(
            ChannelId,
            (_, req, _) => Task.FromResult(handler(req)),
            requestMessageType,
            responseMessageType);
    }

    public IDisposable OnRequest<TReq, TResp>(
        Func<TReq, Task<TResp>> handler,
        string? requestMessageType = null,
        string? responseMessageType = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Session.OnRequest<TReq, TResp>(
            ChannelId,
            (_, req, _) => handler(req),
            requestMessageType,
            responseMessageType);
    }

    public IDisposable OnRequest<TReq, TResp>(
        Func<TReq, CancellationToken, Task<TResp>> handler,
        string? requestMessageType = null,
        string? responseMessageType = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Session.OnRequest<TReq, TResp>(
            ChannelId,
            (_, req, ct) => handler(req, ct),
            requestMessageType,
            responseMessageType);
    }
}

internal sealed class SessionRpcCoordinator(ClientSession session, ClientBridgeHost host)
{
    private static readonly TimeSpan DefaultRpcTimeout = TimeSpan.FromSeconds(5);

    private readonly record struct RpcResponseDelivery(bool Succeeded, string? Error, string PayloadJson);

    private readonly string _nonce = Guid.NewGuid().ToString("N")[..8];
    private readonly ConcurrentDictionary<string, TaskCompletionSource<RpcResponseDelivery>> _pending = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Channel, string RequestType), Func<IClientSession, string, string, CancellationToken, Task<(string ResponseType, string PayloadJson)>>> _requestHandlers = [];
    private readonly Lock _gate = new();
    private long _nextSeq;
    private int _closed;

    public async Task<TResp> RequestAsync<TReq, TResp>(
        string channel,
        TReq request,
        TimeSpan? timeout = null,
        string? requestMessageType = null,
        string? responseMessageType = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channel);
        if (session.IsClosed || Volatile.Read(ref _closed) != 0)
        {
            throw new InvalidOperationException($"Cannot send RPC request on closed client session '{session.ConnectionId}'.");
        }

        TimeSpan effectiveTimeout = timeout ?? DefaultRpcTimeout;
        if (effectiveTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "RPC timeout must be positive.");
        }

        string reqType = string.IsNullOrWhiteSpace(requestMessageType) ? typeof(TReq).Name : requestMessageType.Trim();
        string respType = string.IsNullOrWhiteSpace(responseMessageType) ? typeof(TResp).Name : responseMessageType.Trim();
        string correlationId = $"rpc-{_nonce}-{Interlocked.Increment(ref _nextSeq)}";

        ModEnvelope innerEnv = MessageCodec.CreateTypedEnvelope(channel, request, reqType, 0);
        string wrapperJson = ServerBridgeRpcCodec.EncodeRequestWrapperJson(correlationId, reqType, respType, innerEnv.PayloadJson);
        var wireEnvelope = new ModEnvelope(
            channel,
            ServerBridgeRpcCodec.FormatRequestMessageType(reqType),
            wrapperJson,
            Sdk.SdkVersion.ProtocolVersion,
            host.NextSequence());

        var tcs = new TaskCompletionSource<RpcResponseDelivery>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[correlationId] = tcs;
        if (session.IsClosed || Volatile.Read(ref _closed) != 0)
        {
            _pending.TryRemove(correlationId, out _);
            throw new InvalidOperationException($"Cannot send RPC request on closed client session '{session.ConnectionId}'.");
        }

        try
        {
            await host.SendEnvelopeAsync(session, wireEnvelope, cancellationToken).ConfigureAwait(false);

            RpcResponseDelivery delivery = await WaitForResponseAsync(
                tcs.Task,
                effectiveTimeout,
                $"{channel}/{reqType}",
                cancellationToken).ConfigureAwait(false);

            if (!delivery.Succeeded)
            {
                throw new InvalidOperationException(
                    string.IsNullOrWhiteSpace(delivery.Error)
                        ? $"Remote RPC handler for '{channel}/{reqType}' failed."
                        : delivery.Error);
            }

            var responseEnv = new ModEnvelope(channel, respType, delivery.PayloadJson, Sdk.SdkVersion.ProtocolVersion, 0);
            return MessageCodec.DeserializePayload<TResp>(responseEnv);
        }
        finally
        {
            _pending.TryRemove(correlationId, out _);
        }
    }

    public IDisposable OnRequest<TReq, TResp>(
        string channel,
        Func<IClientSession, TReq, CancellationToken, Task<TResp>> handler,
        string? requestMessageType = null,
        string? responseMessageType = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channel);
        ArgumentNullException.ThrowIfNull(handler);

        string normalizedChannel = channel.Trim().ToLowerInvariant();
        string reqType = string.IsNullOrWhiteSpace(requestMessageType) ? typeof(TReq).Name : requestMessageType.Trim();
        string respType = string.IsNullOrWhiteSpace(responseMessageType) ? typeof(TResp).Name : responseMessageType.Trim();
        var key = (normalizedChannel, reqType);

        Func<IClientSession, string, string, CancellationToken, Task<(string, string)>> wrapper = async (s, reqChannel, innerJson, ct) =>
        {
            var reqEnv = new ModEnvelope(reqChannel, reqType, innerJson, Sdk.SdkVersion.ProtocolVersion, 0);
            TReq reqObj = MessageCodec.DeserializePayload<TReq>(reqEnv);
            TResp respObj = await handler(s, reqObj, ct).ConfigureAwait(false);
            ModEnvelope respEnv = MessageCodec.CreateTypedEnvelope(reqChannel, respObj, respType, 0);
            return (respType, respEnv.PayloadJson);
        };

        lock (_gate)
        {
            if (Volatile.Read(ref _closed) != 0 || session.IsClosed)
            {
                return ClientBridgeHost.NoOpDisposable.Instance;
            }

            _requestHandlers[key] = wrapper;
        }

        return new ClientBridgeHost.Subscription(() =>
        {
            lock (_gate)
            {
                if (_requestHandlers.TryGetValue(key, out var existing) && ReferenceEquals(existing, wrapper))
                {
                    _requestHandlers.Remove(key);
                }
            }
        });
    }

    public async Task<bool> TryHandleEnvelopeAsync(ModEnvelope envelope, CancellationToken cancellationToken)
    {
        if (ServerBridgeRpcCodec.IsResponseMessageType(envelope.MessageType))
        {
            if (ServerBridgeRpcCodec.TryParseResponseWrapperJson(
                    envelope.PayloadJson,
                    out string correlationId,
                    out bool succeeded,
                    out string? error,
                    out string payloadJson) &&
                _pending.TryRemove(correlationId, out TaskCompletionSource<RpcResponseDelivery>? tcs))
            {
                tcs.TrySetResult(new RpcResponseDelivery(succeeded, error, payloadJson));
            }

            return true;
        }

        if (ServerBridgeRpcCodec.TryExtractRequestType(envelope.MessageType, out string reqTypeFromHeader))
        {
            if (!ServerBridgeRpcCodec.TryParseRequestWrapperJson(
                    envelope.PayloadJson,
                    out string correlationId,
                    out string reqTypeBody,
                    out string respTypeHint,
                    out string innerPayloadJson))
            {
                return true;
            }

            string effectiveReqType = string.IsNullOrWhiteSpace(reqTypeBody) ? reqTypeFromHeader : reqTypeBody;
            string normalizedChannel = envelope.Channel.Trim().ToLowerInvariant();

            Func<IClientSession, string, string, CancellationToken, Task<(string ResponseType, string PayloadJson)>>? handler;
            lock (_gate)
            {
                _requestHandlers.TryGetValue((normalizedChannel, effectiveReqType), out handler);
            }

            string resolvedRespType = string.IsNullOrWhiteSpace(respTypeHint) ? "Response" : respTypeHint;
            string responseWrapperJson;

            if (handler is null)
            {
                responseWrapperJson = ServerBridgeRpcCodec.EncodeResponseWrapperJson(
                    correlationId,
                    succeeded: false,
                    error: $"No RPC handler registered on server for '{envelope.Channel}/{effectiveReqType}'.",
                    payloadJson: null);
            }
            else
            {
                try
                {
                    (string handlerRespType, string respPayloadJson) = await handler(session, envelope.Channel, innerPayloadJson, cancellationToken).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(handlerRespType))
                    {
                        resolvedRespType = handlerRespType;
                    }

                    responseWrapperJson = ServerBridgeRpcCodec.EncodeResponseWrapperJson(
                        correlationId,
                        succeeded: true,
                        error: null,
                        payloadJson: respPayloadJson);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    host.ReportHandlerError($"Rpc.OnRequest({envelope.Channel}/{effectiveReqType})", ex);
                    responseWrapperJson = ServerBridgeRpcCodec.EncodeResponseWrapperJson(
                        correlationId,
                        succeeded: false,
                        error: ex.Message,
                        payloadJson: null);
                }
            }

            if (!session.IsClosed)
            {
                var replyEnvelope = new ModEnvelope(
                    envelope.Channel,
                    ServerBridgeRpcCodec.FormatResponseMessageType(resolvedRespType),
                    responseWrapperJson,
                    Sdk.SdkVersion.ProtocolVersion,
                    host.NextSequence());
                await host.SendEnvelopeAsync(session, replyEnvelope, cancellationToken).ConfigureAwait(false);
            }

            return true;
        }

        return false;
    }

    public void CloseSession()
    {
        Interlocked.Exchange(ref _closed, 1);
        lock (_gate)
        {
            _requestHandlers.Clear();
        }

        foreach (KeyValuePair<string, TaskCompletionSource<RpcResponseDelivery>> kv in _pending)
        {
            if (_pending.TryRemove(kv.Key, out TaskCompletionSource<RpcResponseDelivery>? tcs))
            {
                tcs.TrySetException(new InvalidOperationException($"Client session '{session.ConnectionId}' closed before RPC response arrived."));
            }
        }
    }

    private static async Task<RpcResponseDelivery> WaitForResponseAsync(
        Task<RpcResponseDelivery> pendingTask,
        TimeSpan timeout,
        string operationName,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        try
        {
            return await pendingTask.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Timed out after {timeout.TotalMilliseconds:F0} ms waiting for RPC response to '{operationName}'.");
        }
    }
}
