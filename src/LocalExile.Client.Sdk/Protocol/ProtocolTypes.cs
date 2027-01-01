using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using LocalExile.Client.Sdk.Addresses;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Sdk.Extend;

namespace LocalExile.Client.Sdk.Protocol;

/// <summary>
/// Self-delimiting cross-side message envelope transported over HostRuleset (<c>0x2c9</c>/<c>0x2ca</c>),
/// reserved opcodes (<c>0x2fc+</c>), or the chat fallback (<c>##NM </c> / <c>/nm </c>).
/// </summary>
/// <param name="Channel">Logical channel id (mod id, or <see cref="MessageCodec.SystemChannel"/> for host control/handshake/UI).</param>
/// <param name="MessageType">Message type discriminator (typically the record CLR name).</param>
/// <param name="PayloadJson">UTF-8 JSON serialized payload.</param>
/// <param name="ProtocolVersion">Wire protocol version (<see cref="SdkVersion.ProtocolVersion"/>).</param>
/// <param name="Sequence">Monotonic per-direction sequence number.</param>
public sealed record ModEnvelope(
    string Channel,
    string MessageType,
    string PayloadJson,
    int ProtocolVersion = SdkVersion.ProtocolVersion,
    long Sequence = 0);

/// <summary>
/// Summary of an installed client mod reported by the client host during handshake negotiation.
/// </summary>
/// <param name="Id">Unique mod identifier.</param>
/// <param name="Version">Mod version string.</param>
/// <param name="PayloadHash">Optional SHA-256 digest of the mod's client payload.</param>
public sealed record InstalledClientModInfo(
    string Id,
    string Version,
    string? PayloadHash = null);

/// <summary>
/// Handshake sent from the client host to the LocalExile server upon entering an area or connecting.
/// </summary>
public sealed record ClientHandshake(
    string ExtenderVersion,
    string SdkVersion,
    ClientBuildId Build,
    string BuildVersion,
    int ProtocolVersion,
    IReadOnlyList<InstalledClientModInfo> InstalledMods,
    IReadOnlyList<string> Capabilities,
    string? ContentRowMapDigest = null)
{
    /// <summary>Optional SHA-256 digest of the appended WorldAreas rows.</summary>
    public string? AreaRowsDigest { get; init; }

    /// <summary>Optional gameplay SHA-256 reported by the client.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? GameplayContentDigest { get; init; }

    /// <summary>Optional client presentation SHA-256.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CosmeticContentDigest { get; init; }
}

/// <summary>
/// Handshake response sent from the LocalExile server bridge to the client host.
/// </summary>
public sealed record ServerHandshake(
    string ServerVersion,
    string BridgeVersion,
    int ProtocolVersion,
    byte HostRulesetId,
    NetTransportKind PreferredTransport,
    IReadOnlyList<string> RequiredMods,
    IReadOnlyList<string> ServerCapabilities,
    string? ExpectedContentRowMapDigest = null)
{
    /// <summary>Optional SHA-256 digest of the appended WorldAreas rows.</summary>
    public string? ExpectedAreaRowsDigest { get; init; }

    /// <summary>Gameplay SHA-256 expected by the server, when configured.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExpectedGameplayContentDigest { get; init; }
}

/// <summary>
/// Closed set of server-driven client UI/media operations available even without a custom client mod DLL.
/// </summary>
public enum ServerUiCommandKind
{
    /// <summary>Open a <c>.ui</c> window by virtual path.</summary>
    OpenWindow = 0,

    /// <summary>Close an open window by id.</summary>
    CloseWindow = 1,

    /// <summary>Reload an open window from its <c>.ui</c> overlay.</summary>
    ReloadWindow = 2,

    /// <summary>Update the text of a control inside a window.</summary>
    SetText = 3,

    /// <summary>Show or hide a control inside a window.</summary>
    SetVisible = 4,

    /// <summary>Set an arbitrary string property on a control.</summary>
    SetProperty = 5,

    /// <summary>Subscribe to an interactive control event (for example <c>Clicked</c>, <c>CheckedChanged</c>, <c>Submitted</c>).</summary>
    SubscribeEvent = 6,

    /// <summary>Play an FMOD event or <c>.ogg</c> sound file.</summary>
    PlayAudio = 7,

    /// <summary>Play a visual effect on a world object.</summary>
    PlayEffect = 8,
}

/// <summary>
/// Server-to-client command driving native UI windows and presentation without requiring custom client code.
/// </summary>
public sealed record ServerUiCommand(
    ServerUiCommandKind Kind,
    string WindowId,
    string? VirtualPath = null,
    string? ControlPath = null,
    string? PropertyName = null,
    string? Value = null,
    bool? BoolValue = null,
    string? EventName = null);

/// <summary>
/// Client-to-server notification emitted when a player interacts with a server-driven UI control.
/// </summary>
public sealed record ClientUiEventNotification(
    string WindowId,
    string ControlPath,
    string EventName,
    string? Value = null);

/// <summary>
/// Binary and chat-fallback wire codec for <see cref="ModEnvelope"/>, ruleset packets (<c>0x2c9</c>/<c>0x2ca</c>),
/// and GEAL function hashes (<c>0x285</c>).
/// </summary>
public static class MessageCodec
{
    /// <summary>Reserved channel identifier used for host handshake and server-driven UI traffic.</summary>
    public const string SystemChannel = "__host";

    /// <summary>4-byte ASCII magic header (<c>NMOD</c>) prefixing binary encoded envelopes.</summary>
    public const uint EnvelopeMagic = 0x4E4D4F44;

    /// <summary>4-byte ASCII magic header (<c>NMCK</c>) prefixing multi-frame chunked envelope frames (SDK 1.6.0+).</summary>
    public const uint ChunkMagic = 0x4E4D434B;

    /// <summary>Wire format version of <c>NMCK</c> chunk headers.</summary>
    public const ushort ChunkFormatVersion = 1;

    /// <summary>Fixed byte length of an <c>NMCK</c> chunk header (<c>4+2+4+2+2+4+4 = 22</c> bytes).</summary>
    public const int ChunkHeaderBytes = 22;

    /// <summary>Maximum total reassembled envelope size allowed by <see cref="EnvelopeChunkReassembler"/> (16 MiB).</summary>
    public const int MaxChunkedPayloadBytes = 16 * 1024 * 1024;

    /// <summary>Default raw slice size per <c>HostRuleset</c> <c>NMCK</c> chunk frame (60,000 B + 22 B header &lt; 65,535 B).</summary>
    public const int DefaultRulesetChunkSliceBytes = 60_000;

    /// <summary>Default raw slice size per <c>ChatFallback</c> <c>NMCK</c> chunk frame (1,200 B).</summary>
    public const int DefaultChatChunkSliceBytes = 1200;

    /// <summary>Server-to-client chat prefix intercepted and hidden by the client host (spike S4).</summary>
    public const string ServerChatPrefix = "##NM ";

    /// <summary>Client-to-server chat command prefix routed to the server bridge (spike S4).</summary>
    public const string ClientChatCommandPrefix = "/nm ";

    /// <summary>Maximum payload length accepted by the 3.29 client ruleset filter (<c>0x2c9</c>).</summary>
    public const int MaxRulesetPayloadBytes = 0xFFFF;

    private static int s_nextTransferId;

    /// <summary>Shared JSON serializer options used by SDK and ServerBridge for non-collectible types.</summary>
    public static JsonSerializerOptions JsonOptions { get; } = CreateJsonOptions();

    // Ephemeron table isolating System.Text.Json's JsonTypeInfo cache per collectible AssemblyLoadContext
    // so serializing/deserializing mod-defined message records never pins a client mod's ALC on hot reload / unload.
    private static readonly ConditionalWeakTable<AssemblyLoadContext, JsonSerializerOptions> CollectibleJsonOptions = [];

    private static JsonSerializerOptions CreateJsonOptions() => new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    /// <summary>
    /// Returns a <see cref="JsonSerializerOptions"/> instance safe for <paramref name="type"/>:
    /// collectible <see cref="AssemblyLoadContext"/> types get a dedicated <see cref="DefaultJsonTypeInfoResolver"/>
    /// scoped to that load context so unloading a client mod releases all cached metadata cleanly.
    /// </summary>
    public static JsonSerializerOptions GetJsonOptionsForType(Type type)
    {
        ArgumentNullException.ThrowIfNull(type);
        AssemblyLoadContext? collectibleAlc = FindCollectibleLoadContext(type);
        return collectibleAlc is not null
            ? CollectibleJsonOptions.GetValue(collectibleAlc, static _ => CreateJsonOptions())
            : JsonOptions;
    }

    private static AssemblyLoadContext? FindCollectibleLoadContext(Type type)
    {
        AssemblyLoadContext? alc = AssemblyLoadContext.GetLoadContext(type.Assembly);
        if (alc is not null && alc.IsCollectible)
        {
            return alc;
        }

        if (type.HasElementType && type.GetElementType() is { } elemType)
        {
            AssemblyLoadContext? elemAlc = FindCollectibleLoadContext(elemType);
            if (elemAlc is not null)
            {
                return elemAlc;
            }
        }

        if (type.IsGenericType)
        {
            foreach (Type arg in type.GetGenericArguments())
            {
                AssemblyLoadContext? argAlc = FindCollectibleLoadContext(arg);
                if (argAlc is not null)
                {
                    return argAlc;
                }
            }
        }

        return null;
    }

    /// <summary>Creates a <see cref="ModEnvelope"/> containing the JSON serialization of <paramref name="payload"/>.</summary>
    public static ModEnvelope CreateTypedEnvelope<T>(string channel, T payload, string? messageType = null, long sequence = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channel);
        string typeName = string.IsNullOrWhiteSpace(messageType) ? typeof(T).Name : messageType;
        Type runtimeType = payload is not null ? payload.GetType() : typeof(T);
        string json = FindCollectibleLoadContext(runtimeType) is not null
            ? CollectibleJsonCodec.Serialize(payload, runtimeType)
            : JsonSerializer.Serialize(payload, JsonOptions);
        return new ModEnvelope(channel, typeName, json, SdkVersion.ProtocolVersion, sequence);
    }

    /// <summary>Deserializes the JSON payload of <paramref name="envelope"/> into <typeparamref name="T"/>.</summary>
    public static T DeserializePayload<T>(ModEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        T? value = FindCollectibleLoadContext(typeof(T)) is not null
            ? (T?)CollectibleJsonCodec.Deserialize(envelope.PayloadJson, typeof(T))
            : JsonSerializer.Deserialize<T>(envelope.PayloadJson, JsonOptions);
        return value is not null
            ? value
            : throw new InvalidDataException($"Failed to deserialize envelope payload for '{envelope.Channel}/{envelope.MessageType}' into {typeof(T).Name}.");
    }

    /// <summary>
    /// Encodes a <see cref="ModEnvelope"/> into a compact big-endian self-delimiting binary frame:
    /// <c>[u32 magic][u16 protocolVersion][u16 channelLen][utf8 channel][u16 typeLen][utf8 type][u32 payloadLen][utf8 payload][i64 sequence]</c>.
    /// </summary>
    public static byte[] EncodeEnvelope(ModEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        byte[] channelBytes = Encoding.UTF8.GetBytes(envelope.Channel);
        byte[] typeBytes = Encoding.UTF8.GetBytes(envelope.MessageType);
        byte[] payloadBytes = Encoding.UTF8.GetBytes(envelope.PayloadJson);

        if (channelBytes.Length > ushort.MaxValue)
        {
            throw new ArgumentException("Channel name exceeds maximum UTF-8 byte length of 65535.", nameof(envelope));
        }

        if (typeBytes.Length > ushort.MaxValue)
        {
            throw new ArgumentException("Message type exceeds maximum UTF-8 byte length of 65535.", nameof(envelope));
        }

        int totalLength = 4 + 2 + 2 + channelBytes.Length + 2 + typeBytes.Length + 4 + payloadBytes.Length + 8;
        byte[] buffer = new byte[totalLength];
        Span<byte> span = buffer;
        int offset = 0;

        BinaryPrimitives.WriteUInt32BigEndian(span.Slice(offset, 4), EnvelopeMagic);
        offset += 4;
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(offset, 2), checked((ushort)envelope.ProtocolVersion));
        offset += 2;
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(offset, 2), (ushort)channelBytes.Length);
        offset += 2;
        channelBytes.CopyTo(span.Slice(offset, channelBytes.Length));
        offset += channelBytes.Length;
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(offset, 2), (ushort)typeBytes.Length);
        offset += 2;
        typeBytes.CopyTo(span.Slice(offset, typeBytes.Length));
        offset += typeBytes.Length;
        BinaryPrimitives.WriteUInt32BigEndian(span.Slice(offset, 4), (uint)payloadBytes.Length);
        offset += 4;
        payloadBytes.CopyTo(span.Slice(offset, payloadBytes.Length));
        offset += payloadBytes.Length;
        BinaryPrimitives.WriteInt64BigEndian(span.Slice(offset, 8), envelope.Sequence);

        return buffer;
    }

    /// <summary>Decodes a binary frame created by <see cref="EncodeEnvelope"/>.</summary>
    public static ModEnvelope DecodeEnvelope(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < 4 + 2 + 2 + 2 + 4 + 8)
        {
            throw new InvalidDataException("Envelope frame is too short.");
        }

        int offset = 0;
        uint magic = BinaryPrimitives.ReadUInt32BigEndian(frame.Slice(offset, 4));
        offset += 4;
        if (magic != EnvelopeMagic)
        {
            throw new InvalidDataException($"Invalid envelope magic 0x{magic:X8}; expected 0x{EnvelopeMagic:X8}.");
        }

        ushort protocolVersion = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(offset, 2));
        offset += 2;

        ushort channelLen = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(offset, 2));
        offset += 2;
        if (offset + channelLen + 2 > frame.Length)
        {
            throw new InvalidDataException("Envelope frame truncated in channel field.");
        }

        string channel = Encoding.UTF8.GetString(frame.Slice(offset, channelLen));
        offset += channelLen;

        ushort typeLen = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(offset, 2));
        offset += 2;
        if (offset + typeLen + 4 > frame.Length)
        {
            throw new InvalidDataException("Envelope frame truncated in message type field.");
        }

        string messageType = Encoding.UTF8.GetString(frame.Slice(offset, typeLen));
        offset += typeLen;

        uint payloadLen = BinaryPrimitives.ReadUInt32BigEndian(frame.Slice(offset, 4));
        offset += 4;
        if (payloadLen > int.MaxValue || offset + (int)payloadLen + 8 > frame.Length)
        {
            throw new InvalidDataException("Envelope frame truncated in payload field.");
        }

        string payloadJson = Encoding.UTF8.GetString(frame.Slice(offset, (int)payloadLen));
        offset += (int)payloadLen;

        long sequence = BinaryPrimitives.ReadInt64BigEndian(frame.Slice(offset, 8));
        return new ModEnvelope(channel, messageType, payloadJson, protocolVersion, sequence);
    }

    /// <summary>Returns <c>true</c> if <paramref name="frame"/> starts with the 4-byte <c>NMCK</c> chunk magic.</summary>
    public static bool IsChunkFrame(ReadOnlySpan<byte> frame) =>
        frame.Length >= ChunkHeaderBytes && BinaryPrimitives.ReadUInt32BigEndian(frame[..4]) == ChunkMagic;

    /// <summary>
    /// Encodes <paramref name="envelope"/> into a single raw <c>NMOD</c> frame when it fits within
    /// <paramref name="maxSingleFrameBytes"/>, or splits it into <c>NMCK</c> v1 chunk frames when larger.
    /// Chunk header layout (22 B big-endian):
    /// <c>[u32 magic=NMCK][u16 version=1][u32 transferId][u16 chunkIndex][u16 totalChunks][u32 totalBytes][u32 chunkLen][byte[chunkLen]]</c>.
    /// </summary>
    public static IReadOnlyList<byte[]> EncodeChunkedFrames(
        ModEnvelope envelope,
        int maxSingleFrameBytes = MaxRulesetPayloadBytes,
        int maxChunkSliceBytes = DefaultRulesetChunkSliceBytes,
        uint? transferId = null)
    {
        byte[] raw = EncodeEnvelope(envelope);
        if (raw.Length <= maxSingleFrameBytes)
        {
            return [raw];
        }

        if (raw.Length > MaxChunkedPayloadBytes)
        {
            throw new InvalidOperationException(
                $"Encoded envelope ({raw.Length} bytes) exceeds maximum chunked payload cap ({MaxChunkedPayloadBytes} bytes).");
        }

        int sliceSize = Math.Clamp(maxChunkSliceBytes, 1, Math.Max(1, maxSingleFrameBytes - ChunkHeaderBytes));
        int totalChunks = (raw.Length + sliceSize - 1) / sliceSize;
        if (totalChunks > ushort.MaxValue)
        {
            throw new InvalidOperationException($"Encoded envelope requires {totalChunks} chunks, exceeding maximum {ushort.MaxValue}.");
        }

        uint xferId = transferId ?? unchecked((uint)Interlocked.Increment(ref s_nextTransferId));
        if (xferId == 0)
        {
            xferId = unchecked((uint)Interlocked.Increment(ref s_nextTransferId));
        }

        var frames = new byte[totalChunks][];
        for (int i = 0; i < totalChunks; i++)
        {
            int srcOffset = i * sliceSize;
            int chunkLen = Math.Min(sliceSize, raw.Length - srcOffset);
            byte[] frame = new byte[ChunkHeaderBytes + chunkLen];
            Span<byte> span = frame;
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(0, 4), ChunkMagic);
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(4, 2), ChunkFormatVersion);
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(6, 4), xferId);
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(10, 2), (ushort)i);
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(12, 2), (ushort)totalChunks);
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(14, 4), (uint)raw.Length);
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(18, 4), (uint)chunkLen);
            raw.AsSpan(srcOffset, chunkLen).CopyTo(span.Slice(ChunkHeaderBytes, chunkLen));
            frames[i] = frame;
        }

        return frames;
    }

    /// <summary>Encodes a binary <c>NMCK</c> chunk frame as a server-to-client chat line (<c>##NM chk &lt;base64&gt;</c>).</summary>
    public static string EncodeServerChatChunk(ReadOnlySpan<byte> chunkFrame) =>
        $"{ServerChatPrefix}chk {Convert.ToBase64String(chunkFrame)}";

    /// <summary>Attempts to decode a server-to-client chunk chat line (<c>##NM chk &lt;base64&gt;</c>).</summary>
    public static bool TryDecodeServerChatChunk(string chatLine, out byte[]? chunkFrame)
    {
        chunkFrame = null;
        if (string.IsNullOrEmpty(chatLine) || !chatLine.StartsWith(ServerChatPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        string rest = chatLine[ServerChatPrefix.Length..].Trim();
        if (!rest.StartsWith("chk ", StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            byte[] raw = Convert.FromBase64String(rest[4..].Trim());
            if (!IsChunkFrame(raw))
            {
                return false;
            }

            chunkFrame = raw;
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>Encodes a binary <c>NMCK</c> chunk frame as a client-to-server chat command (<c>/nm chk &lt;base64&gt;</c>).</summary>
    public static string EncodeClientChatChunk(ReadOnlySpan<byte> chunkFrame) =>
        $"{ClientChatCommandPrefix}chk {Convert.ToBase64String(chunkFrame)}";

    /// <summary>Attempts to decode a client-to-server chunk chat command (<c>/nm chk &lt;base64&gt;</c>).</summary>
    public static bool TryDecodeClientChatChunk(string commandLine, out byte[]? chunkFrame)
    {
        chunkFrame = null;
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return false;
        }

        string trimmed = commandLine.Trim();
        if (!trimmed.StartsWith(ClientChatCommandPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string rest = trimmed[ClientChatCommandPrefix.Length..].Trim();
        if (!rest.StartsWith("chk ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            byte[] raw = Convert.FromBase64String(rest[4..].Trim());
            if (!IsChunkFrame(raw))
            {
                return false;
            }

            chunkFrame = raw;
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>
    /// Encodes a ruleset wire packet body matching the 3.29 client ruleset framing (<c>0x141fa7c10</c>/<c>0x14089f790</c>
    /// and LocalExile <c>InstanceRulesets</c>):
    /// <c>[u8 rulesetId][CompactUInt payloadLength][payload]</c> (the 2-byte big-endian opcode <c>0x02C9</c> or <c>0x02CA</c>
    /// is carried in the packet opcode header or optionally prepended via <see cref="EncodeFullRulesetPacket"/>).
    /// </summary>
    public static byte[] EncodeRulesetBody(byte rulesetId, ReadOnlySpan<byte> innerPayload)
    {
        if (rulesetId > IRulesetRegistry.MaxRulesetId)
        {
            throw new ArgumentOutOfRangeException(nameof(rulesetId), $"Ruleset id 0x{rulesetId:X2} exceeds maximum 0x{IRulesetRegistry.MaxRulesetId:X2}.");
        }

        if (innerPayload.Length > MaxRulesetPayloadBytes)
        {
            throw new ArgumentException($"Ruleset payload length {innerPayload.Length} exceeds 3.29 client limit of {MaxRulesetPayloadBytes} bytes.", nameof(innerPayload));
        }

        uint length = (uint)innerPayload.Length;
        int lengthBytes = length <= 0x7Fu ? 1 : length <= 0x3FFFu ? 2 : 3;
        byte[] body = new byte[1 + lengthBytes + innerPayload.Length];
        body[0] = rulesetId;
        if (lengthBytes == 1)
        {
            body[1] = (byte)length;
        }
        else if (lengthBytes == 2)
        {
            body[1] = (byte)(0x80u | ((length >> 8) & 0x3Fu));
            body[2] = (byte)(length & 0xFFu);
        }
        else
        {
            body[1] = (byte)(0xC0u | ((length >> 16) & 0x1Fu));
            body[2] = (byte)((length >> 8) & 0xFFu);
            body[3] = (byte)(length & 0xFFu);
        }

        innerPayload.CopyTo(body.AsSpan(1 + lengthBytes));
        return body;
    }

    /// <summary>
    /// Decodes a ruleset wire packet body (<c>[u8 rulesetId][CompactUInt length][payload]</c>).
    /// </summary>
    public static bool TryDecodeRulesetBody(ReadOnlyMemory<byte> body, out byte rulesetId, out ReadOnlyMemory<byte> innerPayload)
    {
        rulesetId = 0;
        innerPayload = ReadOnlyMemory<byte>.Empty;
        if (body.Length < 2)
        {
            return false;
        }

        ReadOnlySpan<byte> span = body.Span;
        rulesetId = span[0];
        byte first = span[1];
        int lengthBytes = first < 0x80 ? 1 : first < 0xC0 ? 2 : first < 0xE0 ? 3 : first < 0xF0 ? 4 : 5;
        if (1 + lengthBytes > body.Length)
        {
            return false;
        }

        uint length = lengthBytes switch
        {
            1 => first,
            2 => (uint)(((first & 0x3F) << 8) | span[2]),
            3 => (uint)(((first & 0x1F) << 16) | (span[2] << 8) | span[3]),
            4 => (uint)(((first & 0x0F) << 24) | (span[2] << 16) | (span[3] << 8) | span[4]),
            _ => (uint)((span[2] << 24) | (span[3] << 16) | (span[4] << 8) | span[5]),
        };

        if (length > MaxRulesetPayloadBytes || 1 + lengthBytes + (long)length > body.Length)
        {
            return false;
        }

        innerPayload = body.Slice(1 + lengthBytes, (int)length);
        return true;
    }

    /// <summary>
    /// Encodes a complete ruleset packet including its 2-byte big-endian opcode (<c>0x02C9</c> S→C or <c>0x02CA</c> C→S).
    /// </summary>
    public static byte[] EncodeFullRulesetPacket(ushort opcode, byte rulesetId, ReadOnlySpan<byte> innerPayload)
    {
        byte[] body = EncodeRulesetBody(rulesetId, innerPayload);
        byte[] full = new byte[2 + body.Length];
        BinaryPrimitives.WriteUInt16BigEndian(full.AsSpan(0, 2), opcode);
        Buffer.BlockCopy(body, 0, full, 2, body.Length);
        return full;
    }

    /// <summary>
    /// Decodes a complete ruleset packet beginning with its 2-byte big-endian opcode.
    /// </summary>
    public static bool TryDecodeFullRulesetPacket(ReadOnlyMemory<byte> packet, out ushort opcode, out byte rulesetId, out ReadOnlyMemory<byte> innerPayload)
    {
        opcode = 0;
        rulesetId = 0;
        innerPayload = ReadOnlyMemory<byte>.Empty;
        if (packet.Length < 4)
        {
            return false;
        }

        opcode = BinaryPrimitives.ReadUInt16BigEndian(packet.Span.Slice(0, 2));
        return TryDecodeRulesetBody(packet.Slice(2), out rulesetId, out innerPayload);
    }

    /// <summary>Encodes an envelope as a server-to-client chat line (<c>##NM env &lt;base64&gt;</c>).</summary>
    public static string EncodeServerChatEnvelope(ModEnvelope envelope)
    {
        byte[] raw = EncodeEnvelope(envelope);
        return $"{ServerChatPrefix}env {Convert.ToBase64String(raw)}";
    }

    /// <summary>Attempts to decode a server-to-client chat line (<c>##NM env &lt;base64&gt;</c> or spike S4 <c>##NM open|set ...</c>).</summary>
    public static bool TryDecodeServerChatEnvelope(string chatLine, out ModEnvelope? envelope)
    {
        envelope = null;
        if (string.IsNullOrEmpty(chatLine) || !chatLine.StartsWith(ServerChatPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        string rest = chatLine[ServerChatPrefix.Length..].Trim();
        if (rest.StartsWith("env ", StringComparison.Ordinal))
        {
            try
            {
                byte[] bytes = Convert.FromBase64String(rest[4..].Trim());
                envelope = DecodeEnvelope(bytes);
                return true;
            }
            catch (Exception ex) when (ex is FormatException or InvalidDataException)
            {
                return false;
            }
        }

        // Backwards compatibility with spike S4 plain chat commands ("##NM open <path>" / "##NM set <ctrl> <text>").
        int space = rest.IndexOf(' ');
        string verb = space < 0 ? rest : rest[..space];
        string arg = space < 0 ? string.Empty : rest[(space + 1)..];
        if (string.Equals(verb, "open", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(arg))
        {
            string winId = Path.GetFileNameWithoutExtension(arg);
            var cmd = new ServerUiCommand(ServerUiCommandKind.OpenWindow, winId, VirtualPath: arg.Trim());
            envelope = CreateTypedEnvelope(SystemChannel, cmd);
            return true;
        }

        if (string.Equals(verb, "set", StringComparison.OrdinalIgnoreCase))
        {
            int argSpace = arg.IndexOf(' ');
            if (argSpace > 0)
            {
                string target = arg[..argSpace];
                string text = arg[(argSpace + 1)..];
                var cmd = new ServerUiCommand(ServerUiCommandKind.SetText, string.Empty, ControlPath: target, Value: text);
                envelope = CreateTypedEnvelope(SystemChannel, cmd);
                return true;
            }
        }

        return false;
    }

    /// <summary>Encodes an envelope as a client-to-server chat command (<c>/nm env &lt;base64&gt;</c>).</summary>
    public static string EncodeClientChatEnvelope(ModEnvelope envelope)
    {
        byte[] raw = EncodeEnvelope(envelope);
        return $"{ClientChatCommandPrefix}env {Convert.ToBase64String(raw)}";
    }

    /// <summary>Attempts to decode a client-to-server chat command (<c>/nm env &lt;base64&gt;</c>).</summary>
    public static bool TryDecodeClientChatEnvelope(string commandLine, out ModEnvelope? envelope)
    {
        envelope = null;
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return false;
        }

        string trimmed = commandLine.Trim();
        if (!trimmed.StartsWith(ClientChatCommandPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string rest = trimmed[ClientChatCommandPrefix.Length..].Trim();
        if (!rest.StartsWith("env ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            byte[] bytes = Convert.FromBase64String(rest[4..].Trim());
            envelope = DecodeEnvelope(bytes);
            return true;
        }
        catch (Exception ex) when (ex is FormatException or InvalidDataException)
        {
            return false;
        }
    }

    /// <summary>
    /// Computes the folded 16-bit FNV-1a hash used by the 3.29 client for S→C <c>0x285</c> GEAL <c>Functions</c> calls
    /// (verified in LocalExile's <c>ZoomMod.cs</c> and <c>10-verification.md</c> §4).
    /// </summary>
    public static ushort ComputeGealFunctionHash(string functionName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(functionName);
        uint hash = 0;
        foreach (byte b in Encoding.ASCII.GetBytes(functionName))
        {
            hash = unchecked(hash * 0x1000193u ^ b);
        }

        byte hi = (byte)((hash >> 24) ^ (hash >> 8));
        byte lo = (byte)((hash >> 16) ^ hash);
        return (ushort)((hi << 8) | lo);
    }
}

/// <summary>
/// Thread-safe, memory-bounded reassembler for <c>NMCK</c> v1 chunked <see cref="ModEnvelope"/> frames.
/// Also accepts unchunked <c>NMOD</c> frames directly for seamless backward compatibility.
/// </summary>
public sealed class EnvelopeChunkReassembler
{
    /// <summary>Default aggregate byte budget across all in-flight incomplete transfers (64 MiB).</summary>
    public const long DefaultMaxTotalBufferedBytes = 64L * 1024 * 1024;

    private sealed class TransferBuffer
    {
        public required int TotalChunks { get; init; }
        public required int TotalBytes { get; init; }
        public Dictionary<ushort, byte[]> Chunks { get; } = [];
        public long ReceivedBytes { get; set; }
        public long LastUpdatedTicks { get; set; }
    }

    private readonly Dictionary<uint, TransferBuffer> _inFlight = [];
    private readonly Lock _gate = new();
    private readonly int _maxConcurrentTransfers;
    private readonly TimeSpan _staleTransferTimeout;
    private readonly long _maxTotalBufferedBytes;
    private long _totalBufferedBytes;

    /// <summary>Creates a new <see cref="EnvelopeChunkReassembler"/>.</summary>
    public EnvelopeChunkReassembler(int maxConcurrentTransfers = 128, TimeSpan? staleTransferTimeout = null)
        : this(maxConcurrentTransfers, staleTransferTimeout, DefaultMaxTotalBufferedBytes)
    {
    }

    /// <summary>Creates a new <see cref="EnvelopeChunkReassembler"/> with an explicit aggregate byte budget.</summary>
    public EnvelopeChunkReassembler(
        int maxConcurrentTransfers,
        TimeSpan? staleTransferTimeout,
        long maxTotalBufferedBytes)
    {
        _maxConcurrentTransfers = Math.Max(1, maxConcurrentTransfers);
        _staleTransferTimeout = staleTransferTimeout ?? TimeSpan.FromSeconds(30);
        _maxTotalBufferedBytes = Math.Max(1, maxTotalBufferedBytes);
    }

    /// <summary>Number of incomplete multi-frame transfers currently buffered.</summary>
    public int PendingTransferCount
    {
        get { lock (_gate) { return _inFlight.Count; } }
    }

    /// <summary>
    /// Feeds a single raw <c>NMOD</c> or <c>NMCK</c> frame into the reassembler.
    /// Returns <c>true</c> and populates <paramref name="envelope"/> when a complete <see cref="ModEnvelope"/> is available.
    /// </summary>
    public bool TryProcessFrame(ReadOnlySpan<byte> frame, out ModEnvelope? envelope)
    {
        envelope = null;
        if (frame.Length < 4)
        {
            return false;
        }

        uint magic = BinaryPrimitives.ReadUInt32BigEndian(frame[..4]);
        if (magic == MessageCodec.EnvelopeMagic)
        {
            try
            {
                envelope = MessageCodec.DecodeEnvelope(frame);
                return true;
            }
            catch (InvalidDataException)
            {
                return false;
            }
        }

        if (magic != MessageCodec.ChunkMagic || frame.Length < MessageCodec.ChunkHeaderBytes)
        {
            return false;
        }

        ushort version = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(4, 2));
        if (version != MessageCodec.ChunkFormatVersion)
        {
            return false;
        }

        uint transferId = BinaryPrimitives.ReadUInt32BigEndian(frame.Slice(6, 4));
        ushort chunkIndex = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(10, 2));
        ushort totalChunks = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(12, 2));
        uint totalBytes = BinaryPrimitives.ReadUInt32BigEndian(frame.Slice(14, 4));
        uint chunkLen = BinaryPrimitives.ReadUInt32BigEndian(frame.Slice(18, 4));

        if (totalChunks == 0 || chunkIndex >= totalChunks ||
            totalBytes == 0 || totalBytes > MessageCodec.MaxChunkedPayloadBytes ||
            totalBytes > _maxTotalBufferedBytes ||
            chunkLen == 0 || chunkLen > totalBytes || totalChunks > totalBytes ||
            chunkLen > _maxTotalBufferedBytes ||
            MessageCodec.ChunkHeaderBytes + (long)chunkLen > frame.Length)
        {
            return false;
        }

        byte[] chunkData = frame.Slice(MessageCodec.ChunkHeaderBytes, (int)chunkLen).ToArray();
        byte[]? assembled = null;
        long now = Environment.TickCount64;

        lock (_gate)
        {
            PruneStaleLocked(now);

            if (!_inFlight.TryGetValue(transferId, out TransferBuffer? buf))
            {
                if (_inFlight.Count >= _maxConcurrentTransfers)
                {
                    EvictOldestLocked(excludeTransferId: null);
                }

                buf = new TransferBuffer
                {
                    TotalChunks = totalChunks,
                    TotalBytes = (int)totalBytes,
                    LastUpdatedTicks = now,
                };
                _inFlight[transferId] = buf;
            }
            else if (buf.TotalChunks != totalChunks || buf.TotalBytes != (int)totalBytes)
            {
                RemoveTransferLocked(transferId);
                return false;
            }

            buf.LastUpdatedTicks = now;
            if (!buf.Chunks.ContainsKey(chunkIndex))
            {
                if (chunkData.Length > buf.TotalBytes - buf.ReceivedBytes)
                {
                    RemoveTransferLocked(transferId);
                    return false;
                }

                while (chunkData.Length > _maxTotalBufferedBytes - _totalBufferedBytes && _inFlight.Count > 1)
                {
                    if (!EvictOldestLocked(excludeTransferId: transferId))
                    {
                        break;
                    }
                }

                if (chunkData.Length > _maxTotalBufferedBytes - _totalBufferedBytes)
                {
                    RemoveTransferLocked(transferId);
                    return false;
                }

                buf.Chunks[chunkIndex] = chunkData;
                buf.ReceivedBytes += chunkData.Length;
                _totalBufferedBytes += chunkData.Length;
            }

            if (buf.Chunks.Count == buf.TotalChunks)
            {
                RemoveTransferLocked(transferId);
                if (buf.ReceivedBytes != buf.TotalBytes)
                {
                    return false;
                }

                assembled = new byte[buf.TotalBytes];
                int dst = 0;
                for (int i = 0; i < buf.TotalChunks; i++)
                {
                    byte[] part = buf.Chunks[(ushort)i];
                    Buffer.BlockCopy(part, 0, assembled, dst, part.Length);
                    dst += part.Length;
                }
            }
        }

        if (assembled is null)
        {
            return false;
        }

        try
        {
            envelope = MessageCodec.DecodeEnvelope(assembled);
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    /// <summary>Clears all buffered incomplete transfers.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _inFlight.Clear();
            _totalBufferedBytes = 0;
        }
    }

    private void RemoveTransferLocked(uint transferId)
    {
        if (_inFlight.Remove(transferId, out TransferBuffer? removed))
        {
            _totalBufferedBytes = Math.Max(0, _totalBufferedBytes - removed.ReceivedBytes);
        }
    }

    private bool EvictOldestLocked(uint? excludeTransferId)
    {
        uint oldestKey = 0;
        long oldestTs = long.MaxValue;
        bool found = false;
        foreach (KeyValuePair<uint, TransferBuffer> kv in _inFlight)
        {
            if (excludeTransferId.HasValue && kv.Key == excludeTransferId.Value)
            {
                continue;
            }

            if (kv.Value.LastUpdatedTicks < oldestTs)
            {
                oldestTs = kv.Value.LastUpdatedTicks;
                oldestKey = kv.Key;
                found = true;
            }
        }

        if (found)
        {
            RemoveTransferLocked(oldestKey);
        }

        return found;
    }

    private void PruneStaleLocked(long nowTicks)
    {
        long maxAgeMs = (long)_staleTransferTimeout.TotalMilliseconds;
        if (maxAgeMs <= 0 || _inFlight.Count == 0)
        {
            return;
        }

        List<uint>? expired = null;
        foreach (KeyValuePair<uint, TransferBuffer> kv in _inFlight)
        {
            if (nowTicks - kv.Value.LastUpdatedTicks >= maxAgeMs)
            {
                expired ??= [];
                expired.Add(kv.Key);
            }
        }

        if (expired is not null)
        {
            foreach (uint id in expired)
            {
                RemoveTransferLocked(id);
            }
        }
    }
}

/// <summary>
/// Wire payload envelope for correlated RPC requests sent by <see cref="INetChannel.RequestAsync{TReq,TResp}"/> (SDK 1.6.0+).
/// </summary>
/// <param name="CorrelationId">Unique correlation identifier matching the corresponding response.</param>
/// <param name="RequestType">Logical request payload type name.</param>
/// <param name="ResponseType">Logical expected response payload type name.</param>
/// <param name="Payload">JSON representation of the request payload.</param>
public sealed record RpcRequestEnvelope(
    string CorrelationId,
    string RequestType,
    string ResponseType,
    JsonElement Payload);

/// <summary>
/// Wire payload envelope for correlated RPC responses matching <see cref="RpcRequestEnvelope"/> (SDK 1.6.0+).
/// </summary>
/// <param name="CorrelationId">Correlation identifier copied from the originating request.</param>
/// <param name="Succeeded">Whether the remote handler succeeded.</param>
/// <param name="Error">Optional error message when <paramref name="Succeeded"/> is <c>false</c>.</param>
/// <param name="Payload">JSON representation of the response payload.</param>
public sealed record RpcResponseEnvelope(
    string CorrelationId,
    bool Succeeded,
    string? Error,
    JsonElement Payload);
