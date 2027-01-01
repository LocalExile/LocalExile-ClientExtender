using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace LocalExile.Client.ServerBridge.Lite;

/// <summary>
/// Summary of an installed client mod reported inside a LECE <c>ClientHandshake</c>.
/// </summary>
/// <param name="Id">Unique mod identifier.</param>
/// <param name="Version">Mod version string.</param>
/// <param name="PayloadHash">Optional SHA-256 payload digest.</param>
public sealed record LiteInstalledMod(
    string Id,
    string Version,
    string? PayloadHash = null);

/// <summary>
/// Parsed LECE <c>ClientHandshake</c> metadata tracked per connected client by <see cref="ServerBridgeLite{TClient}"/>.
/// </summary>
public sealed record LiteClientHandshake(
    string ExtenderVersion,
    string SdkVersion,
    int Build,
    string BuildVersion,
    int ProtocolVersion,
    IReadOnlyList<LiteInstalledMod> InstalledMods,
    IReadOnlyList<string> Capabilities,
    string? ContentRowMapDigest = null)
{
    /// <summary>Optional SHA-256 digest of the client's appended WorldAreas rows.</summary>
    public string? AreaRowsDigest { get; init; }

    /// <summary>Optional gameplay SHA-256 reported by the client.</summary>
    public string? GameplayContentDigest { get; init; }

    /// <summary>Optional client presentation SHA-256.</summary>
    public string? CosmeticContentDigest { get; init; }

    /// <summary>Returns <c>true</c> if <paramref name="modId"/> (and optional matching <paramref name="expectedPayloadHash"/>) is installed.</summary>
    public bool HasMod(string modId, string? expectedPayloadHash = null)
    {
        if (string.IsNullOrWhiteSpace(modId))
        {
            return false;
        }

        foreach (LiteInstalledMod mod in InstalledMods)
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
}

/// <summary>
/// Decoded LECE <c>NMOD</c> wire envelope.
/// </summary>
public sealed record LiteEnvelope(
    string Channel,
    string MessageType,
    string PayloadJson,
    ushort ProtocolVersion = LiteWireCodec.ProtocolVersion,
    long Sequence = 0);

/// <summary>
/// Configuration options for <see cref="ServerBridgeLite{TClient}"/>.
/// </summary>
public sealed record LiteBridgeOptions
{
    /// <summary>Logical mod channel name (for example <c>"deathrecap"</c>, <c>"idols"</c>, or <c>"stashqol"</c>).</summary>
    public required string Channel { get; init; }

    /// <summary>Optional client mod identifier checked by <see cref="ServerBridgeLite{TClient}.IsPluginReady"/>; defaults to <see cref="Channel"/> when set, or any LECE host when <c>null</c>.</summary>
    public string? ClientModId { get; init; }

    /// <summary>Host ruleset slot ID (<c>0x00..0xAE</c>; defaults to <c>0xA0</c>).</summary>
    public byte HostRulesetId { get; init; } = LiteWireCodec.DefaultHostRulesetId;

    /// <summary>Server version advertised in <c>ServerHandshake</c>.</summary>
    public string ServerVersion { get; init; } = "LocalExile-3.29.3d";

    /// <summary>Bridge version advertised in <c>ServerHandshake</c>.</summary>
    public string BridgeVersion { get; init; } = "1.9.0";

    /// <summary>Optional client mod IDs advertised in <c>ServerHandshake.requiredMods</c>.</summary>
    public IReadOnlyList<string> RequiredMods { get; init; } = [];

    /// <summary>Optional server capabilities advertised in <c>ServerHandshake.serverCapabilities</c>.</summary>
    public IReadOnlyList<string> ServerCapabilities { get; init; } = ["ruleset.0x2c9", "transport.chunking", "rpc.correlation"];

    /// <summary>Optional expected SHA-256 <c>content-row-map.json</c> digest.</summary>
    public string? ExpectedContentRowMapDigest { get; init; }

    /// <summary>Optional SHA-256 digest of the server's appended WorldAreas rows.</summary>
    public string? ExpectedAreaRowsDigest { get; init; }

    /// <summary>Gameplay SHA-256 expected by the server, when configured.</summary>
    public string? ExpectedGameplayContentDigest { get; init; }

    /// <summary>Shared <see cref="AppDomain.CurrentDomain"/> slot key for cross-ALC GatewayBus coexistence.</summary>
    public string GatewayBusDomainKey { get; init; } = LiteWireCodec.DefaultGatewayBusDomainKey;

    /// <summary>Maximum payload bytes per outbound <c>NMCK</c> chunk over <c>HostRuleset</c> (<c>0x02C9</c>).</summary>
    public int MaxRulesetChunkPayloadBytes { get; init; } = LiteWireCodec.DefaultHostRulesetChunkPayloadBytes;

    /// <summary>Maximum raw payload bytes per outbound <c>NMCK</c> chunk over <c>ChatFallback</c>.</summary>
    public int MaxChatChunkPayloadBytes { get; init; } = LiteWireCodec.DefaultChatFallbackChunkPayloadBytes;

    /// <summary>Maximum total reassembled envelope size in bytes (default 16 MiB).</summary>
    public int MaxReassembledBytes { get; init; } = LiteWireCodec.DefaultMaxReassembledBytes;

    /// <summary>Maximum number of concurrent incomplete chunked <c>NMCK</c> transfers tracked per client.</summary>
    public int MaxPendingTransfers { get; init; } = LiteChunkReassembler.DefaultMaxPendingTransfers;

    /// <summary>Time-to-live after which incomplete chunked <c>NMCK</c> transfers are evicted.</summary>
    public TimeSpan TransferTimeout { get; init; } = LiteChunkReassembler.DefaultTransferTimeout;
}

/// <summary>
/// Zero-dependency, zero-static-cache JSON serializer/deserializer built directly on <see cref="Utf8JsonWriter"/>
/// and <see cref="JsonDocument"/>. Produces camelCase JSON wire-compatible with LECE without ever touching
/// <see cref="JsonSerializer"/>'s global metadata caches, guaranteeing clean collectible <c>AssemblyLoadContext</c> unloading.
/// </summary>
public static class LiteJsonCodec
{
    /// <summary>Serializes <paramref name="value"/> to a camelCase UTF-8 JSON string without pinning collectible ALCs.</summary>
    public static string Serialize<T>(T value) => Serialize(value, typeof(T));

    /// <summary>Serializes <paramref name="value"/> to a camelCase UTF-8 JSON string without pinning collectible ALCs.</summary>
    public static string Serialize(object? value, Type declaredType)
    {
        ArgumentNullException.ThrowIfNull(declaredType);
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteValue(writer, value, value?.GetType() ?? declaredType);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>Deserializes a JSON string into <typeparamref name="T"/> without pinning collectible ALCs.</summary>
    public static T? Deserialize<T>(string json) => (T?)Deserialize(json, typeof(T));

    /// <summary>Deserializes a JSON string into <paramref name="targetType"/> without pinning collectible ALCs.</summary>
    public static object? Deserialize(string json, Type targetType)
    {
        ArgumentNullException.ThrowIfNull(targetType);
        using JsonDocument doc = JsonDocument.Parse(json);
        return ReadValue(doc.RootElement, targetType);
    }

    private const int MaxSerializationDepth = 64;

    private static void WriteValue(Utf8JsonWriter writer, object? value, Type type, int depth = 0)
    {
        if (depth > MaxSerializationDepth)
        {
            throw new InvalidOperationException(
                $"JSON serialization exceeded maximum depth ({MaxSerializationDepth}).");
        }

        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }

        Type actualType = value.GetType();
        Type? nullableUnderlying = Nullable.GetUnderlyingType(actualType);
        if (nullableUnderlying is not null)
        {
            actualType = nullableUnderlying;
        }

        if (actualType == typeof(string))
        {
            writer.WriteStringValue((string)value);
            return;
        }

        if (actualType == typeof(bool))
        {
            writer.WriteBooleanValue((bool)value);
            return;
        }

        if (actualType == typeof(int))
        {
            writer.WriteNumberValue((int)value);
            return;
        }

        if (actualType == typeof(long))
        {
            writer.WriteNumberValue((long)value);
            return;
        }

        if (actualType == typeof(uint))
        {
            writer.WriteNumberValue((uint)value);
            return;
        }

        if (actualType == typeof(ulong))
        {
            writer.WriteNumberValue((ulong)value);
            return;
        }

        if (actualType == typeof(short))
        {
            writer.WriteNumberValue((short)value);
            return;
        }

        if (actualType == typeof(ushort))
        {
            writer.WriteNumberValue((ushort)value);
            return;
        }

        if (actualType == typeof(byte))
        {
            writer.WriteNumberValue((byte)value);
            return;
        }

        if (actualType == typeof(sbyte))
        {
            writer.WriteNumberValue((sbyte)value);
            return;
        }

        if (actualType == typeof(float))
        {
            writer.WriteNumberValue((float)value);
            return;
        }

        if (actualType == typeof(double))
        {
            writer.WriteNumberValue((double)value);
            return;
        }

        if (actualType == typeof(decimal))
        {
            writer.WriteNumberValue((decimal)value);
            return;
        }

        if (actualType == typeof(char))
        {
            writer.WriteStringValue(((char)value).ToString());
            return;
        }

        if (actualType == typeof(Guid))
        {
            writer.WriteStringValue((Guid)value);
            return;
        }

        if (actualType == typeof(DateTime))
        {
            writer.WriteStringValue((DateTime)value);
            return;
        }

        if (actualType == typeof(DateTimeOffset))
        {
            writer.WriteStringValue((DateTimeOffset)value);
            return;
        }

        if (actualType == typeof(TimeSpan))
        {
            writer.WriteStringValue(((TimeSpan)value).ToString("c", CultureInfo.InvariantCulture));
            return;
        }

        if (actualType == typeof(Uri))
        {
            writer.WriteStringValue(((Uri)value).OriginalString);
            return;
        }

        if (actualType.IsEnum)
        {
            writer.WriteNumberValue(Convert.ToInt64(value, CultureInfo.InvariantCulture));
            return;
        }

        if (actualType == typeof(byte[]))
        {
            writer.WriteBase64StringValue((byte[])value);
            return;
        }

        if (value is JsonElement jsonElement)
        {
            jsonElement.WriteTo(writer);
            return;
        }

        if (value is IDictionary dict)
        {
            writer.WriteStartObject();
            foreach (DictionaryEntry entry in dict)
            {
                string key = Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty;
                writer.WritePropertyName(key);
                WriteValue(writer, entry.Value, entry.Value?.GetType() ?? typeof(object), depth + 1);
            }

            writer.WriteEndObject();
            return;
        }

        if (TryGetReadOnlyDictionaryEntries(value, actualType, out List<(string Key, object? Val)>? roEntries))
        {
            writer.WriteStartObject();
            foreach ((string key, object? val) in roEntries!)
            {
                writer.WritePropertyName(key);
                WriteValue(writer, val, val?.GetType() ?? typeof(object), depth + 1);
            }

            writer.WriteEndObject();
            return;
        }

        if (value is IEnumerable enumerable)
        {
            writer.WriteStartArray();
            foreach (object? item in enumerable)
            {
                WriteValue(writer, item, item?.GetType() ?? typeof(object), depth + 1);
            }

            writer.WriteEndArray();
            return;
        }

        writer.WriteStartObject();
        foreach (PropertyInfo prop in actualType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!prop.CanRead || prop.GetIndexParameters().Length > 0)
            {
                continue;
            }

            JsonIgnoreAttribute? ignoreAttr = prop.GetCustomAttribute<JsonIgnoreAttribute>();
            if (ignoreAttr is { Condition: JsonIgnoreCondition.Always })
            {
                continue;
            }

            object? propVal = prop.GetValue(value);
            if (ignoreAttr is { Condition: JsonIgnoreCondition.WhenWritingNull } && propVal is null)
            {
                continue;
            }

            if (ignoreAttr is { Condition: JsonIgnoreCondition.WhenWritingDefault } && IsDefaultValue(propVal, prop.PropertyType))
            {
                continue;
            }

            JsonPropertyNameAttribute? nameAttr = prop.GetCustomAttribute<JsonPropertyNameAttribute>();
            string jsonName = nameAttr is not null ? nameAttr.Name : ToCamelCase(prop.Name);
            writer.WritePropertyName(jsonName);
            WriteValue(writer, propVal, propVal?.GetType() ?? prop.PropertyType, depth + 1);
        }

        writer.WriteEndObject();
    }

    private static object? ReadValue(JsonElement element, Type targetType)
    {
        if (element.ValueKind == JsonValueKind.Null || element.ValueKind == JsonValueKind.Undefined)
        {
            return targetType.IsValueType && Nullable.GetUnderlyingType(targetType) is null
                ? Activator.CreateInstance(targetType)
                : null;
        }

        Type? nullableUnderlying = Nullable.GetUnderlyingType(targetType);
        if (nullableUnderlying is not null)
        {
            return ReadValue(element, nullableUnderlying);
        }

        if (targetType == typeof(string))
        {
            return element.ValueKind == JsonValueKind.String ? element.GetString() : element.GetRawText();
        }

        if (targetType == typeof(bool))
        {
            return element.GetBoolean();
        }

        if (targetType == typeof(int))
        {
            return element.GetInt32();
        }

        if (targetType == typeof(long))
        {
            return element.GetInt64();
        }

        if (targetType == typeof(uint))
        {
            return element.GetUInt32();
        }

        if (targetType == typeof(ulong))
        {
            return element.GetUInt64();
        }

        if (targetType == typeof(short))
        {
            return element.GetInt16();
        }

        if (targetType == typeof(ushort))
        {
            return element.GetUInt16();
        }

        if (targetType == typeof(byte))
        {
            return element.GetByte();
        }

        if (targetType == typeof(sbyte))
        {
            return element.GetSByte();
        }

        if (targetType == typeof(float))
        {
            return element.GetSingle();
        }

        if (targetType == typeof(double))
        {
            return element.GetDouble();
        }

        if (targetType == typeof(decimal))
        {
            return element.GetDecimal();
        }

        if (targetType == typeof(char))
        {
            string? s = element.GetString();
            return !string.IsNullOrEmpty(s) ? s[0] : '\0';
        }

        if (targetType == typeof(Guid))
        {
            return element.GetGuid();
        }

        if (targetType == typeof(DateTime))
        {
            return element.GetDateTime();
        }

        if (targetType == typeof(DateTimeOffset))
        {
            return element.GetDateTimeOffset();
        }

        if (targetType == typeof(TimeSpan))
        {
            return TimeSpan.Parse(element.GetString() ?? "00:00:00", CultureInfo.InvariantCulture);
        }

        if (targetType == typeof(Uri))
        {
            return new Uri(element.GetString() ?? string.Empty, UriKind.RelativeOrAbsolute);
        }

        if (targetType.IsEnum)
        {
            if (element.ValueKind == JsonValueKind.String && element.GetString() is { } enumName)
            {
                return Enum.Parse(targetType, enumName, ignoreCase: true);
            }

            return Enum.ToObject(targetType, element.GetInt64());
        }

        if (targetType == typeof(byte[]))
        {
            return element.GetBytesFromBase64();
        }

        if (targetType == typeof(JsonElement))
        {
            return element.Clone();
        }

        if (targetType == typeof(object))
        {
            return element.ValueKind switch
            {
                JsonValueKind.String => element.GetString(),
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Number => element.TryGetInt64(out long l) ? l : element.GetDouble(),
                _ => element.Clone(),
            };
        }

        if (targetType.IsArray && element.ValueKind == JsonValueKind.Array)
        {
            Type elemType = targetType.GetElementType()!;
            int count = element.GetArrayLength();
            Array array = Array.CreateInstance(elemType, count);
            int idx = 0;
            foreach (JsonElement item in element.EnumerateArray())
            {
                array.SetValue(ReadValue(item, elemType), idx++);
            }

            return array;
        }

        if (TryGetImmutableArrayElementType(targetType, out Type? immElemType) && element.ValueKind == JsonValueKind.Array)
        {
            int count = element.GetArrayLength();
            Array array = Array.CreateInstance(immElemType!, count);
            int idx = 0;
            foreach (JsonElement item in element.EnumerateArray())
            {
                array.SetValue(ReadValue(item, immElemType!), idx++);
            }

            MethodInfo createMethod = typeof(ImmutableArray)
                .GetMethods(BindingFlags.Public | BindingFlags.Static)
                .First(m => m.Name == nameof(ImmutableArray.Create) &&
                            m.IsGenericMethodDefinition &&
                            m.GetParameters().Length == 1 &&
                            m.GetParameters()[0].ParameterType.IsArray);
            return createMethod.MakeGenericMethod(immElemType!).Invoke(null, [array]);
        }

        if (TryGetSetElementType(targetType, out Type? setElemType) && element.ValueKind == JsonValueKind.Array)
        {
            Type concreteSetType = typeof(HashSet<>).MakeGenericType(setElemType!);
            object setObj = Activator.CreateInstance(concreteSetType)!;
            MethodInfo addMethod = concreteSetType.GetMethod("Add")!;
            foreach (JsonElement item in element.EnumerateArray())
            {
                addMethod.Invoke(setObj, [ReadValue(item, setElemType!)]);
            }

            return setObj;
        }

        if (TryGetDictionaryTypes(targetType, out Type? dictKeyType, out Type? dictValType) && element.ValueKind == JsonValueKind.Object)
        {
            Type concreteDictType = typeof(Dictionary<,>).MakeGenericType(dictKeyType!, dictValType!);
            IDictionary dict = (IDictionary)Activator.CreateInstance(concreteDictType)!;
            foreach (JsonProperty prop in element.EnumerateObject())
            {
                object key = ConvertDictionaryKey(prop.Name, dictKeyType!);
                dict[key] = ReadValue(prop.Value, dictValType!);
            }

            return dict;
        }

        if (TryGetListElementType(targetType, out Type? listElemType) && element.ValueKind == JsonValueKind.Array)
        {
            Type concreteListType = typeof(List<>).MakeGenericType(listElemType!);
            IList list = (IList)Activator.CreateInstance(concreteListType)!;
            foreach (JsonElement item in element.EnumerateArray())
            {
                list.Add(ReadValue(item, listElemType!));
            }

            return list;
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            return ReadComplexObject(element, targetType);
        }

        throw new InvalidDataException($"Cannot deserialize JSON token '{element.ValueKind}' into type '{targetType.FullName}'.");
    }

    private static object ReadComplexObject(JsonElement element, Type targetType)
    {
        var propsByName = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (JsonProperty prop in element.EnumerateObject())
        {
            propsByName[prop.Name] = prop.Value;
        }

        PropertyInfo[] publicProps = targetType.GetProperties(BindingFlags.Public | BindingFlags.Instance);
        var jsonAliasByPropName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (PropertyInfo p in publicProps)
        {
            if (p.GetCustomAttribute<JsonPropertyNameAttribute>() is { } attr && !string.IsNullOrEmpty(attr.Name))
            {
                jsonAliasByPropName[p.Name] = attr.Name;
            }
        }

        ConstructorInfo[] ctors = targetType.GetConstructors(BindingFlags.Public | BindingFlags.Instance);
        ConstructorInfo? parameterless = ctors.FirstOrDefault(c => c.GetParameters().Length == 0);
        ConstructorInfo? primaryCtor = ctors
            .Where(c => c.GetParameters().Length > 0)
            .OrderByDescending(c => c.GetParameters().Length)
            .FirstOrDefault();

        object instance;
        HashSet<string> assigned = new(StringComparer.OrdinalIgnoreCase);

        if (parameterless is not null && (primaryCtor is null || CanSetAllJsonProperties(publicProps, propsByName.Keys)))
        {
            instance = parameterless.Invoke(null);
        }
        else if (primaryCtor is not null)
        {
            ParameterInfo[] parameters = primaryCtor.GetParameters();
            object?[] args = new object?[parameters.Length];
            for (int i = 0; i < parameters.Length; i++)
            {
                ParameterInfo param = parameters[i];
                string? paramName = param.Name;
                if (paramName is not null && TryResolvePropertyElement(propsByName, paramName, jsonAliasByPropName, out JsonElement val))
                {
                    args[i] = ReadValue(val, param.ParameterType);
                    assigned.Add(paramName);
                }
                else if (param.HasDefaultValue)
                {
                    args[i] = param.DefaultValue;
                }
                else
                {
                    args[i] = param.ParameterType.IsValueType ? Activator.CreateInstance(param.ParameterType) : null;
                }
            }

            instance = primaryCtor.Invoke(args);
        }
        else if (targetType.IsValueType)
        {
            instance = Activator.CreateInstance(targetType)!;
        }
        else
        {
            throw new InvalidDataException($"Type '{targetType.FullName}' has no public constructor usable for JSON deserialization.");
        }

        foreach (PropertyInfo prop in publicProps)
        {
            if (!prop.CanWrite || prop.GetIndexParameters().Length > 0 || assigned.Contains(prop.Name))
            {
                continue;
            }

            if (prop.GetCustomAttribute<JsonIgnoreAttribute>() is { Condition: JsonIgnoreCondition.Always })
            {
                continue;
            }

            if (TryResolvePropertyElement(propsByName, prop.Name, jsonAliasByPropName, out JsonElement val))
            {
                prop.SetValue(instance, ReadValue(val, prop.PropertyType));
            }
        }

        return instance;
    }

    private static bool TryResolvePropertyElement(
        Dictionary<string, JsonElement> propsByName,
        string clrName,
        Dictionary<string, string> jsonAliasByPropName,
        out JsonElement value)
    {
        if (jsonAliasByPropName.TryGetValue(clrName, out string? alias) && propsByName.TryGetValue(alias, out value))
        {
            return true;
        }

        return propsByName.TryGetValue(clrName, out value);
    }

    private static bool CanSetAllJsonProperties(PropertyInfo[] publicProps, IEnumerable<string> jsonPropNames)
    {
        var writable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (PropertyInfo prop in publicProps)
        {
            if (prop.CanWrite && prop.GetIndexParameters().Length == 0)
            {
                writable.Add(prop.Name);
                if (prop.GetCustomAttribute<JsonPropertyNameAttribute>() is { } attr && !string.IsNullOrEmpty(attr.Name))
                {
                    writable.Add(attr.Name);
                }
            }
        }

        foreach (string name in jsonPropNames)
        {
            if (!writable.Contains(name))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsDefaultValue(object? value, Type type)
    {
        if (value is null)
        {
            return true;
        }

        if (!type.IsValueType)
        {
            return false;
        }

        object? defaultVal = Activator.CreateInstance(type);
        return Equals(value, defaultVal);
    }

    private static bool TryGetImmutableArrayElementType(Type type, out Type? elementType)
    {
        elementType = null;
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ImmutableArray<>))
        {
            elementType = type.GetGenericArguments()[0];
            return true;
        }

        return false;
    }

    private static bool TryGetSetElementType(Type type, out Type? elementType)
    {
        elementType = null;
        if (!type.IsGenericType)
        {
            return false;
        }

        Type def = type.GetGenericTypeDefinition();
        if (def == typeof(HashSet<>) || def == typeof(ISet<>) || def == typeof(IReadOnlySet<>))
        {
            elementType = type.GetGenericArguments()[0];
            return true;
        }

        return false;
    }

    private static bool TryGetDictionaryTypes(Type type, out Type? keyType, out Type? valueType)
    {
        keyType = null;
        valueType = null;
        if (!type.IsGenericType)
        {
            return false;
        }

        Type def = type.GetGenericTypeDefinition();
        if (def == typeof(Dictionary<,>) || def == typeof(IDictionary<,>) || def == typeof(IReadOnlyDictionary<,>))
        {
            Type[] args = type.GetGenericArguments();
            keyType = args[0];
            valueType = args[1];
            return true;
        }

        return false;
    }

    private static object ConvertDictionaryKey(string rawKey, Type keyType)
    {
        if (keyType == typeof(string))
        {
            return rawKey;
        }

        if (keyType == typeof(int))
        {
            return int.Parse(rawKey, CultureInfo.InvariantCulture);
        }

        if (keyType == typeof(uint))
        {
            return uint.Parse(rawKey, CultureInfo.InvariantCulture);
        }

        if (keyType == typeof(long))
        {
            return long.Parse(rawKey, CultureInfo.InvariantCulture);
        }

        if (keyType == typeof(ulong))
        {
            return ulong.Parse(rawKey, CultureInfo.InvariantCulture);
        }

        if (keyType == typeof(short))
        {
            return short.Parse(rawKey, CultureInfo.InvariantCulture);
        }

        if (keyType == typeof(ushort))
        {
            return ushort.Parse(rawKey, CultureInfo.InvariantCulture);
        }

        if (keyType == typeof(Guid))
        {
            return Guid.Parse(rawKey);
        }

        if (keyType.IsEnum)
        {
            return Enum.Parse(keyType, rawKey, ignoreCase: true);
        }

        return Convert.ChangeType(rawKey, keyType, CultureInfo.InvariantCulture);
    }

    private static bool TryGetListElementType(Type type, out Type? elementType)
    {
        elementType = null;
        if (!type.IsGenericType)
        {
            return false;
        }

        Type def = type.GetGenericTypeDefinition();
        if (def == typeof(List<>) || def == typeof(IList<>) || def == typeof(IReadOnlyList<>)
            || def == typeof(ICollection<>) || def == typeof(IReadOnlyCollection<>) || def == typeof(IEnumerable<>))
        {
            elementType = type.GetGenericArguments()[0];
            return true;
        }

        return false;
    }

    private static bool TryGetReadOnlyDictionaryEntries(object value, Type actualType, out List<(string Key, object? Val)>? entries)
    {
        entries = null;
        Type? roDict = actualType.GetInterfaces()
            .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>));
        if (roDict is null)
        {
            return false;
        }

        var list = new List<(string, object?)>();
        foreach (object? item in (IEnumerable)value)
        {
            if (item is null)
            {
                continue;
            }

            Type kvType = item.GetType();
            object? rawKey = kvType.GetProperty("Key")?.GetValue(item);
            string key = Convert.ToString(rawKey, CultureInfo.InvariantCulture) ?? string.Empty;
            object? val = kvType.GetProperty("Value")?.GetValue(item);
            list.Add((key, val));
        }

        entries = list;
        return true;
    }

    private static string ToCamelCase(string name)
    {
        if (string.IsNullOrEmpty(name) || !char.IsUpper(name[0]))
        {
            return name;
        }

        char[] chars = name.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            if (i == 1 && !char.IsUpper(chars[i]))
            {
                break;
            }

            bool hasNext = i + 1 < chars.Length;
            if (i > 0 && hasNext && !char.IsUpper(chars[i + 1]))
            {
                break;
            }

            chars[i] = char.ToLowerInvariant(chars[i]);
        }

        return new string(chars);
    }
}

/// <summary>
/// Zero-dependency LECE binary wire codec covering <c>HostRuleset</c> (<c>0x02C9</c>/<c>0x02CA</c>, slot <c>0xA0</c>),
/// <c>NMOD</c> envelopes, <c>NMCK</c> multi-frame chunking, chat fallback lines, and correlated RPC wrappers.
/// </summary>
public static class LiteWireCodec
{
    /// <summary>S→C ruleset packet opcode (<c>0x02C9</c>).</summary>
    public const ushort ServerRulesetOpcode = 0x02C9;

    /// <summary>C→S ruleset packet opcode (<c>0x02CA</c>).</summary>
    public const ushort ClientRulesetOpcode = 0x02CA;

    /// <summary>Default LECE host ruleset channel slot (<c>0xA0</c>).</summary>
    public const byte DefaultHostRulesetId = 0xA0;

    /// <summary>Maximum valid 3.29 ruleset slot index (<c>0xAE</c>).</summary>
    public const byte MaxRulesetId = 0xAE;

    /// <summary>Reserved LECE host control channel name (<c>"__host"</c>).</summary>
    public const string SystemChannel = "__host";

    /// <summary>Wire message type for client handshakes.</summary>
    public const string ClientHandshakeType = "ClientHandshake";

    /// <summary>Wire message type for server handshakes.</summary>
    public const string ServerHandshakeType = "ServerHandshake";

    /// <summary>Shared AppDomain key used by <c>GatewayBridgeBus</c>.</summary>
    public const string DefaultGatewayBusDomainKey = "LocalExile.NativeMods.GatewayBus.v1";

    /// <summary>4-byte ASCII magic (<c>NMOD</c>).</summary>
    public const uint EnvelopeMagic = 0x4E4D4F44u;

    /// <summary>4-byte ASCII magic (<c>NMCK</c>).</summary>
    public const uint ChunkMagic = 0x4E4D434Bu;

    /// <summary>Current LECE envelope protocol version.</summary>
    public const ushort ProtocolVersion = 1;

    /// <summary>Current <c>NMCK</c> chunk wire version.</summary>
    public const ushort ChunkVersion = 1;

    /// <summary>Fixed byte size of an <c>NMCK</c> chunk header.</summary>
    public const int ChunkHeaderBytes = 22;

    /// <summary>Maximum payload length accepted by the 3.29 ruleset packet filter (<c>65,535</c> B).</summary>
    public const int MaxRulesetPayloadBytes = 0xFFFF;

    /// <summary>Maximum allowed payload bytes inside a single <c>NMCK</c> ruleset chunk frame (<c>65,535 - 22 = 65,513</c> B).</summary>
    public const int MaxRulesetChunkPayloadBytes = MaxRulesetPayloadBytes - ChunkHeaderBytes;

    /// <summary>Default payload bytes per outbound <c>NMCK</c> ruleset chunk.</summary>
    public const int DefaultHostRulesetChunkPayloadBytes = 60_000;

    /// <summary>Default raw payload bytes per outbound <c>NMCK</c> chat fallback chunk.</summary>
    public const int DefaultChatFallbackChunkPayloadBytes = 1_200;

    /// <summary>Default maximum total reassembled envelope bytes (16 MiB).</summary>
    public const int DefaultMaxReassembledBytes = 16 * 1024 * 1024;

    /// <summary>S→C chat envelope prefix (<c>"##NM env "</c>).</summary>
    public const string ServerChatEnvelopePrefix = "##NM env ";

    /// <summary>C→S chat envelope command prefix (<c>"/nm env "</c>).</summary>
    public const string ClientChatEnvelopePrefix = "/nm env ";

    /// <summary>S→C chat chunk prefix (<c>"##NM chk "</c>).</summary>
    public const string ServerChatChunkPrefix = "##NM chk ";

    /// <summary>C→S chat chunk command prefix (<c>"/nm chk "</c>).</summary>
    public const string ClientChatChunkPrefix = "/nm chk ";

    /// <summary>RPC request message-type prefix.</summary>
    public const string RpcRequestPrefix = "__rpc_req:";

    /// <summary>RPC response message-type prefix.</summary>
    public const string RpcResponsePrefix = "__rpc_resp:";

    /// <summary>Encodes an <c>NMOD</c> binary envelope frame.</summary>
    public static byte[] EncodeEnvelope(string channel, string messageType, string payloadJson, long sequence, ushort protocolVersion = ProtocolVersion)
    {
        byte[] channelBytes = Encoding.UTF8.GetBytes(channel);
        byte[] typeBytes = Encoding.UTF8.GetBytes(messageType);
        byte[] payloadBytes = Encoding.UTF8.GetBytes(payloadJson);

        int totalLength = 4 + 2 + 2 + channelBytes.Length + 2 + typeBytes.Length + 4 + payloadBytes.Length + 8;
        byte[] buffer = new byte[totalLength];
        Span<byte> span = buffer;
        int offset = 0;

        BinaryPrimitives.WriteUInt32BigEndian(span.Slice(offset, 4), EnvelopeMagic);
        offset += 4;
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(offset, 2), protocolVersion);
        offset += 2;
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(offset, 2), checked((ushort)channelBytes.Length));
        offset += 2;
        channelBytes.CopyTo(span.Slice(offset, channelBytes.Length));
        offset += channelBytes.Length;
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(offset, 2), checked((ushort)typeBytes.Length));
        offset += 2;
        typeBytes.CopyTo(span.Slice(offset, typeBytes.Length));
        offset += typeBytes.Length;
        BinaryPrimitives.WriteUInt32BigEndian(span.Slice(offset, 4), (uint)payloadBytes.Length);
        offset += 4;
        payloadBytes.CopyTo(span.Slice(offset, payloadBytes.Length));
        offset += payloadBytes.Length;
        BinaryPrimitives.WriteInt64BigEndian(span.Slice(offset, 8), sequence);
        return buffer;
    }

    /// <summary>Attempts to decode an <c>NMOD</c> binary envelope frame.</summary>
    public static bool TryDecodeEnvelope(ReadOnlySpan<byte> frame, out LiteEnvelope? envelope)
    {
        envelope = null;
        if (frame.Length < 22)
        {
            return false;
        }

        int offset = 0;
        if (BinaryPrimitives.ReadUInt32BigEndian(frame.Slice(offset, 4)) != EnvelopeMagic)
        {
            return false;
        }

        offset += 4;
        ushort version = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(offset, 2));
        offset += 2;

        ushort channelLen = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(offset, 2));
        offset += 2;
        if (offset + channelLen + 2 > frame.Length)
        {
            return false;
        }

        string channel = Encoding.UTF8.GetString(frame.Slice(offset, channelLen));
        offset += channelLen;

        ushort typeLen = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(offset, 2));
        offset += 2;
        if (offset + typeLen + 4 > frame.Length)
        {
            return false;
        }

        string messageType = Encoding.UTF8.GetString(frame.Slice(offset, typeLen));
        offset += typeLen;

        uint payloadLen = BinaryPrimitives.ReadUInt32BigEndian(frame.Slice(offset, 4));
        offset += 4;
        if (payloadLen > int.MaxValue || offset + (long)payloadLen + 8 > frame.Length)
        {
            return false;
        }

        string payloadJson = Encoding.UTF8.GetString(frame.Slice(offset, (int)payloadLen));
        offset += (int)payloadLen;

        long sequence = BinaryPrimitives.ReadInt64BigEndian(frame.Slice(offset, 8));
        envelope = new LiteEnvelope(channel, messageType, payloadJson, version, sequence);
        return true;
    }

    /// <summary>Encodes a ruleset body (<c>[u8 rulesetId][CompactUInt length][payload]</c>).</summary>
    public static byte[] EncodeRulesetBody(byte rulesetId, ReadOnlySpan<byte> innerPayload)
    {
        if (rulesetId > MaxRulesetId)
        {
            throw new ArgumentOutOfRangeException(nameof(rulesetId), $"Ruleset id 0x{rulesetId:X2} exceeds maximum 0x{MaxRulesetId:X2}.");
        }

        if (innerPayload.Length > MaxRulesetPayloadBytes)
        {
            throw new ArgumentException($"Ruleset payload length {innerPayload.Length} exceeds 3.29 limit ({MaxRulesetPayloadBytes} B).", nameof(innerPayload));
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

    /// <summary>Encodes a full ruleset packet (<c>[u16 BE opcode][u8 rulesetId][CompactUInt length][payload]</c>).</summary>
    public static byte[] EncodeFullRulesetPacket(ushort opcode, byte rulesetId, ReadOnlySpan<byte> innerPayload)
    {
        byte[] body = EncodeRulesetBody(rulesetId, innerPayload);
        byte[] full = new byte[2 + body.Length];
        BinaryPrimitives.WriteUInt16BigEndian(full.AsSpan(0, 2), opcode);
        Buffer.BlockCopy(body, 0, full, 2, body.Length);
        return full;
    }

    /// <summary>Decodes a ruleset body (<c>[u8 rulesetId][CompactUInt length][payload]</c>).</summary>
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

    /// <summary>Decodes either a full <c>0x02CA</c> packet (with 2-byte big-endian opcode prefix) or a raw ruleset body.</summary>
    public static bool TryDecodeClientRulesetAction(ReadOnlyMemory<byte> packetOrBody, out byte rulesetId, out ReadOnlyMemory<byte> innerPayload)
    {
        if (packetOrBody.Length >= 4 &&
            BinaryPrimitives.ReadUInt16BigEndian(packetOrBody.Span[..2]) == ClientRulesetOpcode &&
            TryDecodeRulesetBody(packetOrBody[2..], out rulesetId, out innerPayload))
        {
            return true;
        }

        return TryDecodeRulesetBody(packetOrBody, out rulesetId, out innerPayload);
    }

    /// <summary>Returns <c>true</c> if <paramref name="frame"/> starts with the <c>NMCK</c> chunk magic.</summary>
    public static bool IsChunkFrame(ReadOnlySpan<byte> frame) =>
        frame.Length >= 4 && BinaryPrimitives.ReadUInt32BigEndian(frame[..4]) == ChunkMagic;

    /// <summary>Splits an encoded <c>NMOD</c> buffer into <c>NMCK</c> binary chunk frames.</summary>
    public static byte[][] SplitEnvelopeBytes(ReadOnlySpan<byte> encodedEnvelope, uint transferId, int maxChunkPayloadBytes = DefaultHostRulesetChunkPayloadBytes)
    {
        if (encodedEnvelope.IsEmpty)
        {
            throw new ArgumentException("Encoded envelope must not be empty.", nameof(encodedEnvelope));
        }

        if (transferId == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(transferId), "TransferId must be non-zero.");
        }

        if (maxChunkPayloadBytes <= 0 || maxChunkPayloadBytes > MaxRulesetChunkPayloadBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxChunkPayloadBytes),
                $"Chunk payload size must be in range 1..{MaxRulesetChunkPayloadBytes}.");
        }

        int totalChunks = checked((int)(((long)encodedEnvelope.Length + maxChunkPayloadBytes - 1) / maxChunkPayloadBytes));
        if (totalChunks > ushort.MaxValue)
        {
            throw new ArgumentException(
                $"Envelope ({encodedEnvelope.Length} bytes) requires {totalChunks} chunks at {maxChunkPayloadBytes} B/chunk, exceeding maximum {ushort.MaxValue}.",
                nameof(encodedEnvelope));
        }

        var frames = new byte[totalChunks][];
        int offset = 0;
        for (int i = 0; i < totalChunks; i++)
        {
            int sliceLen = Math.Min(maxChunkPayloadBytes, encodedEnvelope.Length - offset);
            byte[] frame = new byte[ChunkHeaderBytes + sliceLen];
            Span<byte> span = frame;
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(0, 4), ChunkMagic);
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(4, 2), ChunkVersion);
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(6, 4), transferId);
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(10, 2), (ushort)i);
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(12, 2), (ushort)totalChunks);
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(14, 4), (uint)encodedEnvelope.Length);
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(18, 4), (uint)sliceLen);
            encodedEnvelope.Slice(offset, sliceLen).CopyTo(span.Slice(ChunkHeaderBytes));
            frames[i] = frame;
            offset += sliceLen;
        }

        return frames;
    }

    /// <summary>Attempts to decode an <c>NMCK</c> binary chunk frame.</summary>
    public static bool TryDecodeChunkFrame(
        ReadOnlyMemory<byte> frame,
        int maxReassembledBytes,
        out uint transferId,
        out ushort chunkIndex,
        out ushort totalChunks,
        out uint totalBytes,
        out ReadOnlyMemory<byte> data)
    {
        transferId = 0;
        chunkIndex = 0;
        totalChunks = 0;
        totalBytes = 0;
        data = ReadOnlyMemory<byte>.Empty;

        if (frame.Length < ChunkHeaderBytes)
        {
            return false;
        }

        ReadOnlySpan<byte> span = frame.Span;
        if (BinaryPrimitives.ReadUInt32BigEndian(span.Slice(0, 4)) != ChunkMagic ||
            BinaryPrimitives.ReadUInt16BigEndian(span.Slice(4, 2)) != ChunkVersion)
        {
            return false;
        }

        transferId = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(6, 4));
        chunkIndex = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(10, 2));
        totalChunks = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(12, 2));
        totalBytes = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(14, 4));
        uint chunkLen = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(18, 4));

        if (transferId == 0 ||
            totalChunks == 0 ||
            chunkIndex >= totalChunks ||
            totalBytes == 0 ||
            totalBytes > (uint)maxReassembledBytes ||
            totalChunks > totalBytes ||
            chunkLen == 0 ||
            chunkLen > totalBytes ||
            ChunkHeaderBytes + (long)chunkLen > frame.Length)
        {
            return false;
        }

        data = frame.Slice(ChunkHeaderBytes, (int)chunkLen);
        return true;
    }

    /// <summary>Parses a <c>ClientHandshake</c> JSON payload using <see cref="JsonDocument"/> (zero STJ caching).</summary>
    public static LiteClientHandshake? TryParseClientHandshake(string payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return null;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(payloadJson);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            string extenderVersion = GetString(root, "extenderVersion") ?? string.Empty;
            string sdkVersion = GetString(root, "sdkVersion") ?? string.Empty;
            int build = GetInt32(root, "build");
            string buildVersion = GetString(root, "buildVersion") ?? string.Empty;
            int protocolVersion = GetInt32(root, "protocolVersion", ProtocolVersion);
            string? digest = GetString(root, "contentRowMapDigest");

            var mods = new List<LiteInstalledMod>();
            if ((TryGetProp(root, "installedMods", out JsonElement modsEl) || TryGetProp(root, "mods", out modsEl)) &&
                modsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement entry in modsEl.EnumerateArray())
                {
                    if (entry.ValueKind == JsonValueKind.Object)
                    {
                        string? id = GetString(entry, "id");
                        if (!string.IsNullOrWhiteSpace(id))
                        {
                            mods.Add(new LiteInstalledMod(id, GetString(entry, "version") ?? string.Empty, GetString(entry, "payloadHash")));
                        }
                    }
                }
            }

            var caps = new List<string>();
            if (TryGetProp(root, "capabilities", out JsonElement capsEl) && capsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement cap in capsEl.EnumerateArray())
                {
                    if (cap.ValueKind == JsonValueKind.String && cap.GetString() is { } s)
                    {
                        caps.Add(s);
                    }
                }
            }

            return new LiteClientHandshake(extenderVersion, sdkVersion, build, buildVersion, protocolVersion, mods, caps, digest)
            {
                AreaRowsDigest = GetString(root, "areaRowsDigest"),
                GameplayContentDigest = GetString(root, "gameplayContentDigest"),
                CosmeticContentDigest = GetString(root, "cosmeticContentDigest"),
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Serializes a <c>ServerHandshake</c> JSON payload using <see cref="Utf8JsonWriter"/>.</summary>
    public static string SerializeServerHandshakeJson(LiteBridgeOptions options, int preferredTransport = 1)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("serverVersion", options.ServerVersion);
            w.WriteString("bridgeVersion", options.BridgeVersion);
            w.WriteNumber("protocolVersion", ProtocolVersion);
            w.WriteNumber("hostRulesetId", options.HostRulesetId);
            w.WriteNumber("preferredTransport", preferredTransport);
            w.WriteStartArray("requiredMods");
            foreach (string mod in options.RequiredMods)
            {
                w.WriteStringValue(mod);
            }

            w.WriteEndArray();
            w.WriteStartArray("serverCapabilities");
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string cap in options.ServerCapabilities)
            {
                if (!string.IsNullOrWhiteSpace(cap) && seen.Add(cap))
                {
                    w.WriteStringValue(cap);
                }
            }

            if (!string.IsNullOrWhiteSpace(options.Channel) && seen.Add(options.Channel))
            {
                w.WriteStringValue(options.Channel);
            }

            w.WriteEndArray();
            if (options.ExpectedContentRowMapDigest is not null)
            {
                w.WriteString("expectedContentRowMapDigest", options.ExpectedContentRowMapDigest);
            }
            else
            {
                w.WriteNull("expectedContentRowMapDigest");
            }

            if (options.ExpectedGameplayContentDigest is not null)
            {
                w.WriteString("expectedGameplayContentDigest", options.ExpectedGameplayContentDigest);
            }

            if (options.ExpectedAreaRowsDigest is not null)
            {
                w.WriteString("expectedAreaRowsDigest", options.ExpectedAreaRowsDigest);
            }

            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    internal static string EncodeRpcRequestJson(string correlationId, string requestType, string responseType, string payloadJson)
    {
        var buffer = new ArrayBufferWriter<byte>(Math.Max(128, payloadJson.Length + 96));
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("correlationId", correlationId);
            w.WriteString("requestType", requestType);
            w.WriteString("responseType", responseType);
            w.WritePropertyName("payload");
            w.WriteRawValue(string.IsNullOrWhiteSpace(payloadJson) ? "null" : payloadJson);
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    internal static string EncodeRpcResponseJson(string correlationId, bool succeeded, string? error, string? payloadJson)
    {
        var buffer = new ArrayBufferWriter<byte>(Math.Max(128, (payloadJson?.Length ?? 4) + 96));
        using (var w = new Utf8JsonWriter(buffer))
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
            if (succeeded && !string.IsNullOrWhiteSpace(payloadJson))
            {
                w.WriteRawValue(payloadJson);
            }
            else
            {
                w.WriteNullValue();
            }

            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    internal static bool TryParseRpcRequestJson(string json, out string correlationId, out string requestType, out string responseType, out string payloadJson)
    {
        correlationId = string.Empty;
        requestType = string.Empty;
        responseType = string.Empty;
        payloadJson = "null";
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            string? corr = GetString(doc.RootElement, "correlationId");
            if (string.IsNullOrWhiteSpace(corr))
            {
                return false;
            }

            correlationId = corr;
            requestType = GetString(doc.RootElement, "requestType") ?? string.Empty;
            responseType = GetString(doc.RootElement, "responseType") ?? string.Empty;
            if (TryGetProp(doc.RootElement, "payload", out JsonElement p))
            {
                payloadJson = p.GetRawText();
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static bool TryParseRpcResponseJson(string json, out string correlationId, out bool succeeded, out string? error, out string payloadJson)
    {
        correlationId = string.Empty;
        succeeded = false;
        error = null;
        payloadJson = "null";
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            string? corr = GetString(doc.RootElement, "correlationId");
            if (string.IsNullOrWhiteSpace(corr))
            {
                return false;
            }

            correlationId = corr;
            if (TryGetProp(doc.RootElement, "succeeded", out JsonElement okEl))
            {
                succeeded = okEl.ValueKind == JsonValueKind.True;
            }

            error = GetString(doc.RootElement, "error");
            if (TryGetProp(doc.RootElement, "payload", out JsonElement p))
            {
                payloadJson = p.GetRawText();
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryGetProp(JsonElement obj, string name, out JsonElement value)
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

    private static string? GetString(JsonElement obj, string name) =>
        TryGetProp(obj, name, out JsonElement prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;

    private static int GetInt32(JsonElement obj, string name, int defaultValue = 0) =>
        TryGetProp(obj, name, out JsonElement prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out int v) ? v : defaultValue;
}

/// <summary>
/// Per-client bounded, out-of-order-tolerant <c>NMCK</c> chunk reassembler used by
/// <see cref="ServerBridgeLite{TClient}"/>.
/// </summary>
public sealed class LiteChunkReassembler
{
    /// <summary>Default maximum number of concurrent incomplete chunked transfers tracked per client.</summary>
    public const int DefaultMaxPendingTransfers = 128;

    /// <summary>Default aggregate byte cap across all buffered incomplete transfers per client (64 MiB).</summary>
    public const long DefaultMaxTotalBufferedBytes = 64L * 1024 * 1024;

    /// <summary>Default time-to-live after which incomplete chunked transfers are evicted.</summary>
    public static readonly TimeSpan DefaultTransferTimeout = TimeSpan.FromSeconds(30);

    private sealed class Transfer(ushort totalChunks, int totalBytes, long nowTicks)
    {
        public ushort TotalChunks { get; } = totalChunks;
        public int TotalBytes { get; } = totalBytes;
        public Dictionary<ushort, byte[]> Chunks { get; } = [];
        public int ReceivedCount;
        public long ReceivedBytes;
        public long LastTicks = nowTicks;
    }

    private readonly int _maxReassembledBytes;
    private readonly int _maxPendingTransfers;
    private readonly long _maxTotalBufferedBytes;
    private readonly long _timeoutTicks;

    private readonly Dictionary<uint, Transfer> _transfers = [];
    private long _totalBufferedBytes;
    private readonly Lock _gate = new();

    /// <summary>Creates a new <see cref="LiteChunkReassembler"/> with default transfer cap and timeout.</summary>
    public LiteChunkReassembler(int maxReassembledBytes = LiteWireCodec.DefaultMaxReassembledBytes)
        : this(maxReassembledBytes, DefaultMaxPendingTransfers, DefaultTransferTimeout)
    {
    }

    /// <summary>Creates a new <see cref="LiteChunkReassembler"/> with explicit transfer cap and timeout.</summary>
    public LiteChunkReassembler(
        int maxReassembledBytes,
        int maxPendingTransfers,
        TimeSpan? transferTimeout = null)
    {
        if (maxReassembledBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxReassembledBytes), "maxReassembledBytes must be positive.");
        }

        if (maxPendingTransfers <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxPendingTransfers), "maxPendingTransfers must be positive.");
        }

        if (transferTimeout.HasValue && transferTimeout.Value <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(transferTimeout), "transferTimeout must be positive.");
        }

        _maxReassembledBytes = maxReassembledBytes;
        _maxPendingTransfers = maxPendingTransfers;
        _maxTotalBufferedBytes = Math.Max(DefaultMaxTotalBufferedBytes, maxReassembledBytes);
        _timeoutTicks = (transferTimeout ?? DefaultTransferTimeout).Ticks;
    }

    /// <summary>
    /// Feeds a raw <c>NMCK</c> chunk frame and outputs the complete reassembled <c>NMOD</c> buffer
    /// once all chunks arrive.
    /// </summary>
    public bool TryFeedChunk(ReadOnlyMemory<byte> chunkFrame, out byte[]? reassembled)
    {
        reassembled = null;
        if (!LiteWireCodec.TryDecodeChunkFrame(
                chunkFrame,
                _maxReassembledBytes,
                out uint transferId,
                out ushort chunkIndex,
                out ushort totalChunks,
                out uint totalBytes,
                out ReadOnlyMemory<byte> data))
        {
            return false;
        }

        long now = DateTime.UtcNow.Ticks;
        lock (_gate)
        {
            long cutoff = now - _timeoutTicks;
            List<uint>? expiredIds = null;
            foreach (KeyValuePair<uint, Transfer> kv in _transfers)
            {
                if (kv.Value.LastTicks < cutoff)
                {
                    expiredIds ??= [];
                    expiredIds.Add(kv.Key);
                }
            }

            if (expiredIds is not null)
            {
                foreach (uint expiredId in expiredIds)
                {
                    if (_transfers.Remove(expiredId, out Transfer? expired))
                    {
                        _totalBufferedBytes = Math.Max(0, _totalBufferedBytes - expired.ReceivedBytes);
                    }
                }
            }

            bool isNew = false;
            if (!_transfers.TryGetValue(transferId, out Transfer? transfer))
            {
                if (_transfers.Count >= _maxPendingTransfers)
                {
                    return false;
                }

                transfer = new Transfer(totalChunks, (int)totalBytes, now);
                _transfers[transferId] = transfer;
                isNew = true;
            }
            else if (transfer.TotalChunks != totalChunks || transfer.TotalBytes != (int)totalBytes)
            {
                _totalBufferedBytes = Math.Max(0, _totalBufferedBytes - transfer.ReceivedBytes);
                _transfers.Remove(transferId);
                return false;
            }

            if (transfer.Chunks.TryGetValue(chunkIndex, out byte[]? dup))
            {
                return dup.Length == data.Length;
            }

            if (transfer.ReceivedBytes + data.Length > transfer.TotalBytes)
            {
                _totalBufferedBytes = Math.Max(0, _totalBufferedBytes - transfer.ReceivedBytes);
                _transfers.Remove(transferId);
                return false;
            }

            if (_totalBufferedBytes + data.Length > _maxTotalBufferedBytes)
            {
                if (isNew)
                {
                    _transfers.Remove(transferId);
                }

                return false;
            }

            transfer.LastTicks = now;
            transfer.Chunks[chunkIndex] = data.ToArray();
            transfer.ReceivedCount++;
            transfer.ReceivedBytes += data.Length;
            _totalBufferedBytes += data.Length;

            if (transfer.ReceivedCount < transfer.TotalChunks)
            {
                return true;
            }

            _totalBufferedBytes = Math.Max(0, _totalBufferedBytes - transfer.ReceivedBytes);
            _transfers.Remove(transferId);
            if (transfer.ReceivedBytes != transfer.TotalBytes)
            {
                return false;
            }

            byte[] merged = new byte[transfer.TotalBytes];
            int offset = 0;
            for (ushort i = 0; i < transfer.TotalChunks; i++)
            {
                byte[] part = transfer.Chunks[i];
                Buffer.BlockCopy(part, 0, merged, offset, part.Length);
                offset += part.Length;
            }

            reassembled = merged;
            return true;
        }
    }

    /// <summary>Clears all buffered incomplete transfers.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _transfers.Clear();
            _totalBufferedBytes = 0;
        }
    }
}

/// <summary>
/// Zero-dependency, collectible-ALC-safe thin LECE ServerBridge replacing ~300-line copy-pasted
/// <c>NativeBridgeProtocol.cs</c> implementations in LocalExile server mods.
/// Handles <c>HostRuleset 0xA0</c> (<c>0x02C9</c>/<c>0x02CA</c>) + <c>ChatFallback</c>, <c>NMOD</c> envelopes,
/// transparent <c>NMCK</c> chunking (&gt;65,535 B), cross-ALC <c>GatewayBus</c> handshake sharing/deduplication,
/// zero-STJ-cache JSON, and typed <c>SendAsync</c>/<c>On</c>/<c>RequestAsync</c>/<c>OnRequest</c>.
/// </summary>
/// <typeparam name="TClient">Connected player/client handle type (for example LocalExile's <c>Player</c> or a <see cref="string"/> connection ID).</typeparam>
public sealed class ServerBridgeLite<TClient> : IDisposable where TClient : class
{
    private sealed class ClientState(int maxReassembledBytes, int maxPendingTransfers, TimeSpan transferTimeout)
    {
        private int _removed;

        public bool HasNativeHost;
        public bool HasTargetPlugin;
        public bool UseChatFallback;
        public LiteClientHandshake? Handshake;
        public LiteChunkReassembler Reassembler { get; } =
            new(maxReassembledBytes, maxPendingTransfers, transferTimeout);
        public ConcurrentDictionary<string, TaskCompletionSource<RpcDelivery>> PendingRpcs { get; } = new(StringComparer.Ordinal);
        public bool IsRemoved => Volatile.Read(ref _removed) != 0;

        public void MarkRemovedAndFailPending(Exception failure)
        {
            Interlocked.Exchange(ref _removed, 1);
            Reassembler.Clear();
            foreach (KeyValuePair<string, TaskCompletionSource<RpcDelivery>> kv in PendingRpcs)
            {
                if (PendingRpcs.TryRemove(kv.Key, out var tcs))
                {
                    tcs.TrySetException(failure);
                }
            }
        }
    }

    private readonly record struct RpcDelivery(bool Succeeded, string? Error, string PayloadJson);

    private const string BusParticipantsKey = "participants";
    private const string BusHandshakesKey = "handshakes";
    private const string BusLiteRepliesKey = "lite_handshake_replies";
    private const int MaxBusEntries = 4096;

    private readonly LiteBridgeOptions _options;
    private readonly Func<TClient, byte[], string, Task> _sendFullPacketAsync;
    private readonly Func<TClient, string, Task>? _sendChatReplyAsync;
    private readonly Func<TClient, bool>? _isClientClosed;
    private readonly Func<TClient, string>? _getConnectionKey;
    private readonly Action<string, Exception>? _onError;
    private readonly ConditionalWeakTable<TClient, ClientState> _clients = new();
    private readonly Dictionary<string, List<Func<TClient, LiteEnvelope, CancellationToken, Task>>> _handlers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Func<TClient, string, CancellationToken, Task<(string ResponseType, string PayloadJson)>>> _rpcHandlers = new(StringComparer.Ordinal);
    private readonly List<Func<TClient, LiteClientHandshake, CancellationToken, Task>> _clientReadyHandlers = [];
    private readonly List<Func<TClient, LiteClientHandshake, CancellationToken, Task>> _pluginReadyHandlers = [];
    private readonly Lock _gate = new();
    private readonly string _nonce = Guid.NewGuid().ToString("N")[..8];
    private long _sequence;
    private uint _transferId;
    private long _rpcSeq;
    private int _disposed;

    /// <summary>Active bridge configuration.</summary>
    public LiteBridgeOptions Options => _options;

    /// <summary>
    /// Creates a new <see cref="ServerBridgeLite{TClient}"/> sending complete <c>0x02C9</c> packets via <paramref name="sendFullPacketAsync"/>
    /// (matching LocalExile's <c>(player, packet, log) =&gt; Program.Send(player, packet, log)</c>).
    /// </summary>
    public ServerBridgeLite(
        LiteBridgeOptions options,
        Func<TClient, byte[], string, Task> sendFullPacketAsync,
        Func<TClient, bool>? isClientClosed = null,
        Func<TClient, string>? getConnectionKey = null,
        Func<TClient, string, Task>? sendChatReplyAsync = null,
        Action<string, Exception>? onError = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        ArgumentException.ThrowIfNullOrWhiteSpace(_options.Channel);
        if (_options.HostRulesetId > LiteWireCodec.MaxRulesetId)
        {
            throw new ArgumentOutOfRangeException(nameof(options), $"HostRulesetId 0x{_options.HostRulesetId:X2} exceeds maximum 0x{LiteWireCodec.MaxRulesetId:X2}.");
        }

        if (_options.MaxRulesetChunkPayloadBytes <= 0 || _options.MaxRulesetChunkPayloadBytes > LiteWireCodec.MaxRulesetChunkPayloadBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                $"MaxRulesetChunkPayloadBytes must be in range 1..{LiteWireCodec.MaxRulesetChunkPayloadBytes}.");
        }

        if (_options.MaxChatChunkPayloadBytes <= 0 || _options.MaxChatChunkPayloadBytes > LiteWireCodec.MaxRulesetChunkPayloadBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                $"MaxChatChunkPayloadBytes must be in range 1..{LiteWireCodec.MaxRulesetChunkPayloadBytes}.");
        }

        if (_options.MaxReassembledBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxReassembledBytes must be positive.");
        }

        if (_options.MaxPendingTransfers <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxPendingTransfers must be positive.");
        }

        if (_options.TransferTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "TransferTimeout must be positive.");
        }

        _sendFullPacketAsync = sendFullPacketAsync ?? throw new ArgumentNullException(nameof(sendFullPacketAsync));
        _isClientClosed = isClientClosed;
        _getConnectionKey = getConnectionKey;
        _sendChatReplyAsync = sendChatReplyAsync;
        _onError = onError;
    }

    /// <summary>Returns <c>true</c> if <paramref name="client"/> has completed a LECE handshake (including via shared GatewayBus hydration).</summary>
    public bool IsClientReady(TClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        return TryGetOrHydrateState(client) is { HasNativeHost: true };
    }

    /// <summary>
    /// Returns <c>true</c> if <paramref name="client"/> has completed a handshake and reports <see cref="LiteBridgeOptions.ClientModId"/>
    /// (or any LECE host if <see cref="LiteBridgeOptions.ClientModId"/> is unset).
    /// </summary>
    public bool IsPluginReady(TClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        return TryGetOrHydrateState(client) is { HasTargetPlugin: true };
    }

    /// <summary>Returns <c>true</c> if <paramref name="client"/> reported <paramref name="modId"/> in its handshake.</summary>
    public bool HasClientMod(TClient client, string modId, string? expectedPayloadHash = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        return TryGetOrHydrateState(client)?.Handshake?.HasMod(modId, expectedPayloadHash) == true;
    }

    /// <summary>Returns the parsed <see cref="LiteClientHandshake"/> for <paramref name="client"/>, or <c>null</c> if stock/unseen.</summary>
    public LiteClientHandshake? GetHandshake(TClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        return TryGetOrHydrateState(client)?.Handshake;
    }

    /// <summary>Removes per-client state and fails any in-flight RPCs for <paramref name="client"/> (call on <c>PlayerLeaving</c> / disconnect).</summary>
    public void Remove(TClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        bool hadState = _clients.TryGetValue(client, out ClientState? state);
        _clients.Remove(client);
        ClearClientFromBus(ResolveConnectionKey(client));
        if (hadState && state is not null)
        {
            state.MarkRemovedAndFailPending(new InvalidOperationException($"Client '{ResolveConnectionKey(client)}' was removed before RPC response arrived."));
        }
    }

    /// <summary>Clears all tracked client states and fails any in-flight RPCs.</summary>
    public void Clear()
    {
        var snapshot = new List<ClientState>();
        foreach (KeyValuePair<TClient, ClientState> kv in _clients)
        {
            snapshot.Add(kv.Value);
        }

        _clients.Clear();
        var failure = new InvalidOperationException("Bridge client table was cleared before RPC response arrived.");
        foreach (ClientState state in snapshot)
        {
            state.MarkRemovedAndFailPending(failure);
        }
    }

    /// <summary>Subscribes synchronously to client handshakes.</summary>
    public IDisposable OnClientReady(Action<TClient, LiteClientHandshake> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return OnClientReady((c, hs, _) => { handler(c, hs); return Task.CompletedTask; });
    }

    /// <summary>Subscribes asynchronously to client handshakes.</summary>
    public IDisposable OnClientReady(Func<TClient, LiteClientHandshake, CancellationToken, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        lock (_gate)
        {
            _clientReadyHandlers.Add(handler);
        }

        return new LiteDisposable(() =>
        {
            lock (_gate)
            {
                _clientReadyHandlers.Remove(handler);
            }
        });
    }

    /// <summary>Subscribes synchronously when a client with the target <see cref="LiteBridgeOptions.ClientModId"/> completes handshake.</summary>
    public IDisposable OnPluginReady(Action<TClient, LiteClientHandshake> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return OnPluginReady((c, hs, _) => { handler(c, hs); return Task.CompletedTask; });
    }

    /// <summary>Subscribes asynchronously when a client with the target <see cref="LiteBridgeOptions.ClientModId"/> completes handshake.</summary>
    public IDisposable OnPluginReady(Func<TClient, LiteClientHandshake, CancellationToken, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        lock (_gate)
        {
            _pluginReadyHandlers.Add(handler);
        }

        return new LiteDisposable(() =>
        {
            lock (_gate)
            {
                _pluginReadyHandlers.Remove(handler);
            }
        });
    }

    /// <summary>Subscribes synchronously to incoming typed messages on <see cref="LiteBridgeOptions.Channel"/>.</summary>
    public IDisposable On<T>(Action<TClient, T> handler, string? messageType = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return On<T>((c, payload, _) => { handler(c, payload); return Task.CompletedTask; }, messageType);
    }

    /// <summary>Subscribes asynchronously to incoming typed messages on <see cref="LiteBridgeOptions.Channel"/>.</summary>
    public IDisposable On<T>(Func<TClient, T, Task> handler, string? messageType = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return On<T>((c, payload, _) => handler(c, payload), messageType);
    }

    /// <summary>Subscribes asynchronously with cancellation support to incoming typed messages on <see cref="LiteBridgeOptions.Channel"/>.</summary>
    public IDisposable On<T>(Func<TClient, T, CancellationToken, Task> handler, string? messageType = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        string typeName = string.IsNullOrWhiteSpace(messageType) ? typeof(T).Name : messageType.Trim();
        Func<TClient, LiteEnvelope, CancellationToken, Task> wrapper = (client, env, ct) =>
        {
            T? payload = LiteJsonCodec.Deserialize<T>(env.PayloadJson);
            if (payload is null)
            {
                throw new InvalidDataException($"Failed to deserialize '{env.Channel}/{env.MessageType}' into {typeof(T).Name}.");
            }

            return handler(client, payload, ct);
        };

        lock (_gate)
        {
            if (!_handlers.TryGetValue(typeName, out var list))
            {
                list = [];
                _handlers[typeName] = list;
            }

            list.Add(wrapper);
        }

        return new LiteDisposable(() =>
        {
            lock (_gate)
            {
                if (_handlers.TryGetValue(typeName, out var list))
                {
                    list.Remove(wrapper);
                    if (list.Count == 0)
                    {
                        _handlers.Remove(typeName);
                    }
                }
            }
        });
    }

    /// <summary>Sends a typed message on <see cref="LiteBridgeOptions.Channel"/>, automatically chunking via <c>NMCK</c> when &gt; 65,535 bytes.</summary>
    public Task SendAsync<T>(TClient client, T message, string? messageType = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (Volatile.Read(ref _disposed) != 0 || (_isClientClosed is not null && _isClientClosed(client)))
        {
            return Task.CompletedTask;
        }

        string typeName = string.IsNullOrWhiteSpace(messageType) ? typeof(T).Name : messageType.Trim();
        string json = LiteJsonCodec.Serialize(message, message?.GetType() ?? typeof(T));
        return SendRawJsonAsync(client, _options.Channel, typeName, json, cancellationToken);
    }

    /// <summary>Attempts to send a typed message only if <paramref name="client"/> is ready and open.</summary>
    public async Task<bool> TrySendAsync<T>(TClient client, T message, string? messageType = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (Volatile.Read(ref _disposed) != 0 ||
            (_isClientClosed is not null && _isClientClosed(client)) ||
            !IsClientReady(client))
        {
            return false;
        }

        await SendAsync(client, message, messageType, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>Sends a raw JSON payload on <paramref name="channel"/> / <paramref name="messageType"/> with automatic <c>NMCK</c> chunking.</summary>
    public async Task SendRawJsonAsync(
        TClient client,
        string channel,
        string messageType,
        string payloadJson,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (Volatile.Read(ref _disposed) != 0 || (_isClientClosed is not null && _isClientClosed(client)))
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        long seq = Interlocked.Increment(ref _sequence);
        byte[] encoded = LiteWireCodec.EncodeEnvelope(channel, messageType, payloadJson, seq);

        bool useChat = _clients.TryGetValue(client, out ClientState? st) && st.UseChatFallback && _sendChatReplyAsync is not null;
        if (useChat)
        {
            if (encoded.Length <= _options.MaxChatChunkPayloadBytes)
            {
                await _sendChatReplyAsync!(client, $"{LiteWireCodec.ServerChatEnvelopePrefix}{Convert.ToBase64String(encoded)}").ConfigureAwait(false);
                return;
            }

            byte[][] chatChunks = LiteWireCodec.SplitEnvelopeBytes(encoded, NextTransferId(), _options.MaxChatChunkPayloadBytes);
            foreach (byte[] chunk in chatChunks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await _sendChatReplyAsync!(client, $"{LiteWireCodec.ServerChatChunkPrefix}{Convert.ToBase64String(chunk)}").ConfigureAwait(false);
            }

            return;
        }

        if (encoded.Length <= LiteWireCodec.MaxRulesetPayloadBytes)
        {
            byte[] packet = LiteWireCodec.EncodeFullRulesetPacket(LiteWireCodec.ServerRulesetOpcode, _options.HostRulesetId, encoded);
            await _sendFullPacketAsync(client, packet, $"0x02c9 {channel}/{messageType}").ConfigureAwait(false);
            return;
        }

        byte[][] chunks = LiteWireCodec.SplitEnvelopeBytes(encoded, NextTransferId(), _options.MaxRulesetChunkPayloadBytes);
        for (int i = 0; i < chunks.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            byte[] packet = LiteWireCodec.EncodeFullRulesetPacket(LiteWireCodec.ServerRulesetOpcode, _options.HostRulesetId, chunks[i]);
            await _sendFullPacketAsync(client, packet, $"0x02c9 {channel}/{messageType} chunk {i + 1}/{chunks.Length}").ConfigureAwait(false);
        }
    }

    /// <summary>Sends a correlated RPC request on <see cref="LiteBridgeOptions.Channel"/> and awaits the typed response.</summary>
    public async Task<TResp> RequestAsync<TReq, TResp>(
        TClient client,
        TReq request,
        TimeSpan? timeout = null,
        string? requestMessageType = null,
        string? responseMessageType = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (Volatile.Read(ref _disposed) != 0 || (_isClientClosed is not null && _isClientClosed(client)))
        {
            throw new InvalidOperationException("Cannot send RPC request on a disposed bridge or closed client.");
        }

        TimeSpan effectiveTimeout = timeout ?? TimeSpan.FromSeconds(5);
        if (effectiveTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "Timeout must be positive.");
        }

        string reqType = string.IsNullOrWhiteSpace(requestMessageType) ? typeof(TReq).Name : requestMessageType.Trim();
        string respType = string.IsNullOrWhiteSpace(responseMessageType) ? typeof(TResp).Name : responseMessageType.Trim();
        string correlationId = $"lrpc-{_nonce}-{Interlocked.Increment(ref _rpcSeq)}";

        string innerJson = LiteJsonCodec.Serialize(request, request?.GetType() ?? typeof(TReq));
        string wrapperJson = LiteWireCodec.EncodeRpcRequestJson(correlationId, reqType, respType, innerJson);
        ClientState state = GetOrCreateState(client);
        var tcs = new TaskCompletionSource<RpcDelivery>(TaskCreationOptions.RunContinuationsAsynchronously);
        state.PendingRpcs[correlationId] = tcs;

        // Store-load barrier: re-check disposal/removal AFTER inserting into PendingRpcs so a concurrent
        // Remove(client) / Clear() / Dispose() cannot leave tcs orphaned until timeout.
        if (Volatile.Read(ref _disposed) != 0 || state.IsRemoved || (_isClientClosed is not null && _isClientClosed(client)))
        {
            state.PendingRpcs.TryRemove(correlationId, out _);
            throw new InvalidOperationException("Cannot send RPC request on a disposed bridge or removed/closed client.");
        }

        try
        {
            await SendRawJsonAsync(client, _options.Channel, $"{LiteWireCodec.RpcRequestPrefix}{reqType}", wrapperJson, cancellationToken).ConfigureAwait(false);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(effectiveTimeout);
            RpcDelivery delivery;
            try
            {
                delivery = await tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"Timed out after {effectiveTimeout.TotalMilliseconds:F0} ms waiting for RPC response '{_options.Channel}/{reqType}'.");
            }

            if (!delivery.Succeeded)
            {
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(delivery.Error) ? $"Remote RPC '{reqType}' failed." : delivery.Error);
            }

            TResp? result = LiteJsonCodec.Deserialize<TResp>(delivery.PayloadJson);
            return result is not null
                ? result
                : throw new InvalidDataException($"Failed to deserialize RPC response for '{reqType}' into {typeof(TResp).Name}.");
        }
        finally
        {
            state.PendingRpcs.TryRemove(correlationId, out _);
        }
    }

    /// <summary>Registers a synchronous RPC handler answering client-initiated <c>RequestAsync</c> calls on <see cref="LiteBridgeOptions.Channel"/>.</summary>
    public IDisposable OnRequest<TReq, TResp>(
        Func<TClient, TReq, TResp> handler,
        string? requestMessageType = null,
        string? responseMessageType = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return OnRequest<TReq, TResp>((c, req, _) => Task.FromResult(handler(c, req)), requestMessageType, responseMessageType);
    }

    /// <summary>Registers an asynchronous RPC handler answering client-initiated <c>RequestAsync</c> calls on <see cref="LiteBridgeOptions.Channel"/>.</summary>
    public IDisposable OnRequest<TReq, TResp>(
        Func<TClient, TReq, Task<TResp>> handler,
        string? requestMessageType = null,
        string? responseMessageType = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return OnRequest<TReq, TResp>((c, req, _) => handler(c, req), requestMessageType, responseMessageType);
    }

    /// <summary>Registers an asynchronous RPC handler with cancellation support on <see cref="LiteBridgeOptions.Channel"/>.</summary>
    public IDisposable OnRequest<TReq, TResp>(
        Func<TClient, TReq, CancellationToken, Task<TResp>> handler,
        string? requestMessageType = null,
        string? responseMessageType = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        string reqType = string.IsNullOrWhiteSpace(requestMessageType) ? typeof(TReq).Name : requestMessageType.Trim();
        string respType = string.IsNullOrWhiteSpace(responseMessageType) ? typeof(TResp).Name : responseMessageType.Trim();

        Func<TClient, string, CancellationToken, Task<(string, string)>> wrapper = async (client, innerJson, ct) =>
        {
            TReq? reqObj = LiteJsonCodec.Deserialize<TReq>(innerJson);
            if (reqObj is null)
            {
                throw new InvalidDataException($"Failed to deserialize RPC request into {typeof(TReq).Name}.");
            }

            TResp respObj = await handler(client, reqObj, ct).ConfigureAwait(false);
            string respJson = LiteJsonCodec.Serialize(respObj, respObj?.GetType() ?? typeof(TResp));
            return (respType, respJson);
        };

        lock (_gate)
        {
            _rpcHandlers[reqType] = wrapper;
        }

        return new LiteDisposable(() =>
        {
            lock (_gate)
            {
                if (_rpcHandlers.TryGetValue(reqType, out var existing) && ReferenceEquals(existing, wrapper))
                {
                    _rpcHandlers.Remove(reqType);
                }
            }
        });
    }

    /// <summary>
    /// Handles an incoming <c>C→S 0x02CA</c> packet (either full packet with 2-byte opcode prefix or body-only).
    /// Returns <c>false</c> for <c>ClientHandshake</c> so all other co-loaded mods and any external GatewayBus also receive it;
    /// returns <c>true</c> when consuming a message addressed to <see cref="LiteBridgeOptions.Channel"/>.
    /// </summary>
    public async Task<bool> TryHandleRulesetActionAsync(
        TClient client,
        ReadOnlyMemory<byte> packetOrBody,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        if (!LiteWireCodec.TryDecodeClientRulesetAction(packetOrBody, out byte rulesetId, out ReadOnlyMemory<byte> inner) ||
            rulesetId != _options.HostRulesetId)
        {
            return false;
        }

        ClientState state = GetOrCreateState(client);
        state.UseChatFallback = false;

        if (LiteWireCodec.IsChunkFrame(inner.Span))
        {
            if (!state.Reassembler.TryFeedChunk(inner, out byte[]? reassembled))
            {
                _onError?.Invoke(
                    $"LiteChunkReassembler({_options.Channel})",
                    new InvalidDataException("Dropped malformed or overflowed ruleset NMCK chunk frame."));
                return false;
            }

            if (reassembled is null)
            {
                return false; // Allow other co-loaded mods to observe chunks on 0xA0 too!
            }

            inner = reassembled;
        }

        if (!LiteWireCodec.TryDecodeEnvelope(inner.Span, out LiteEnvelope? envelope) || envelope is null)
        {
            return false;
        }

        return await DispatchIncomingEnvelopeAsync(client, state, envelope, inner.ToArray(), isChatFallback: false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Handles an incoming <c>C→S</c> chat fallback command (<c>/nm env ...</c> or <c>/nm chk ...</c>).
    /// </summary>
    public async Task<bool> TryHandleChatCommandAsync(
        TClient client,
        string commandLine,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(commandLine))
        {
            return false;
        }

        string trimmed = commandLine.Trim();
        ClientState state = GetOrCreateState(client);

        byte[] rawEnvelopeBytes;
        if (trimmed.StartsWith(LiteWireCodec.ClientChatEnvelopePrefix, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                rawEnvelopeBytes = Convert.FromBase64String(trimmed[LiteWireCodec.ClientChatEnvelopePrefix.Length..].Trim());
            }
            catch (FormatException)
            {
                return false;
            }
        }
        else if (trimmed.StartsWith(LiteWireCodec.ClientChatChunkPrefix, StringComparison.OrdinalIgnoreCase))
        {
            byte[] chunkFrame;
            try
            {
                chunkFrame = Convert.FromBase64String(trimmed[LiteWireCodec.ClientChatChunkPrefix.Length..].Trim());
            }
            catch (FormatException)
            {
                return false;
            }

            state.UseChatFallback = true;
            if (!state.Reassembler.TryFeedChunk(chunkFrame, out byte[]? reassembled))
            {
                _onError?.Invoke(
                    $"LiteChunkReassembler({_options.Channel})",
                    new InvalidDataException("Dropped malformed or overflowed chat NMCK chunk frame."));
                return false;
            }

            if (reassembled is null)
            {
                return false;
            }

            rawEnvelopeBytes = reassembled;
        }
        else
        {
            return false;
        }

        state.UseChatFallback = true;
        if (!LiteWireCodec.TryDecodeEnvelope(rawEnvelopeBytes, out LiteEnvelope? envelope) || envelope is null)
        {
            return false;
        }

        return await DispatchIncomingEnvelopeAsync(client, state, envelope, rawEnvelopeBytes, isChatFallback: true, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        lock (_gate)
        {
            _handlers.Clear();
            _rpcHandlers.Clear();
            _clientReadyHandlers.Clear();
            _pluginReadyHandlers.Clear();
        }

        var snapshot = new List<ClientState>();
        foreach (KeyValuePair<TClient, ClientState> kv in _clients)
        {
            snapshot.Add(kv.Value);
        }

        _clients.Clear();
        var disposedFailure = new ObjectDisposedException(nameof(ServerBridgeLite<TClient>));
        foreach (ClientState state in snapshot)
        {
            state.MarkRemovedAndFailPending(disposedFailure);
        }
    }

    private async Task<bool> DispatchIncomingEnvelopeAsync(
        TClient client,
        ClientState state,
        LiteEnvelope envelope,
        byte[] rawEnvelopeBytes,
        bool isChatFallback,
        CancellationToken cancellationToken)
    {
        if (string.Equals(envelope.Channel, LiteWireCodec.SystemChannel, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(envelope.MessageType, LiteWireCodec.ClientHandshakeType, StringComparison.Ordinal))
        {
            LiteClientHandshake? handshake = LiteWireCodec.TryParseClientHandshake(envelope.PayloadJson);
            if (handshake is not null)
            {
                ApplyHandshakeToState(state, handshake, isChatFallback);
                string connKey = ResolveConnectionKey(client);
                CacheHandshakeOnBus(connKey, rawEnvelopeBytes, isChatFallback);

                if (ShouldSendServerHandshakeReply(connKey, envelope.Sequence))
                {
                    string hsJson = LiteWireCodec.SerializeServerHandshakeJson(_options, preferredTransport: isChatFallback ? 3 : 1);
                    await SendRawJsonAsync(client, LiteWireCodec.SystemChannel, LiteWireCodec.ServerHandshakeType, hsJson, cancellationToken).ConfigureAwait(false);
                }

                await InvokeHandshakeCallbacksAsync(_clientReadyHandlers, client, handshake, "OnClientReady", cancellationToken).ConfigureAwait(false);
                if (state.HasTargetPlugin)
                {
                    await InvokeHandshakeCallbacksAsync(_pluginReadyHandlers, client, handshake, "OnPluginReady", cancellationToken).ConfigureAwait(false);
                }
            }

            // Always return false on ClientHandshake so other co-loaded mods and any external GatewayBus also observe it.
            return false;
        }

        if (!string.Equals(envelope.Channel, _options.Channel, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        state.HasNativeHost = true;
        state.HasTargetPlugin = true;

        // Correlated RPC response (strictly scoped to the sending client's ClientState!)
        if (envelope.MessageType.StartsWith(LiteWireCodec.RpcResponsePrefix, StringComparison.Ordinal))
        {
            if (LiteWireCodec.TryParseRpcResponseJson(
                    envelope.PayloadJson,
                    out string corrId,
                    out bool succeeded,
                    out string? error,
                    out string payloadJson) &&
                state.PendingRpcs.TryRemove(corrId, out var tcs))
            {
                tcs.TrySetResult(new RpcDelivery(succeeded, error, payloadJson));
            }

            return true;
        }

        // Correlated RPC request
        if (envelope.MessageType.StartsWith(LiteWireCodec.RpcRequestPrefix, StringComparison.Ordinal))
        {
            await HandleIncomingRpcRequestAsync(client, envelope, cancellationToken).ConfigureAwait(false);
            return true;
        }

        Func<TClient, LiteEnvelope, CancellationToken, Task>[] snapshot;
        lock (_gate)
        {
            snapshot = _handlers.TryGetValue(envelope.MessageType, out var list) ? [.. list] : [];
        }

        foreach (var handler in snapshot)
        {
            try
            {
                await handler(client, envelope, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _onError?.Invoke($"On<{envelope.MessageType}>({_options.Channel})", ex);
            }
        }

        return true;
    }

    private async Task HandleIncomingRpcRequestAsync(TClient client, LiteEnvelope envelope, CancellationToken cancellationToken)
    {
        if (!LiteWireCodec.TryParseRpcRequestJson(
                envelope.PayloadJson,
                out string correlationId,
                out string reqTypeBody,
                out string respTypeHint,
                out string innerJson))
        {
            return;
        }

        string reqTypeFromHeader = envelope.MessageType[LiteWireCodec.RpcRequestPrefix.Length..];
        string reqType = string.IsNullOrWhiteSpace(reqTypeBody) ? reqTypeFromHeader : reqTypeBody;

        Func<TClient, string, CancellationToken, Task<(string ResponseType, string PayloadJson)>>? handler;
        lock (_gate)
        {
            _rpcHandlers.TryGetValue(reqType, out handler);
        }

        string resolvedRespType = string.IsNullOrWhiteSpace(respTypeHint) ? "Response" : respTypeHint;
        string replyWrapperJson;

        if (handler is null)
        {
            replyWrapperJson = LiteWireCodec.EncodeRpcResponseJson(
                correlationId,
                succeeded: false,
                error: $"No RPC handler registered for '{_options.Channel}/{reqType}'.",
                payloadJson: null);
        }
        else
        {
            try
            {
                (string handlerRespType, string respJson) = await handler(client, innerJson, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(handlerRespType))
                {
                    resolvedRespType = handlerRespType;
                }

                replyWrapperJson = LiteWireCodec.EncodeRpcResponseJson(correlationId, succeeded: true, error: null, payloadJson: respJson);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _onError?.Invoke($"OnRequest({reqType})", ex);
                replyWrapperJson = LiteWireCodec.EncodeRpcResponseJson(correlationId, succeeded: false, error: ex.Message, payloadJson: null);
            }
        }

        await SendRawJsonAsync(
            client,
            _options.Channel,
            $"{LiteWireCodec.RpcResponsePrefix}{resolvedRespType}",
            replyWrapperJson,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task InvokeHandshakeCallbacksAsync(
        List<Func<TClient, LiteClientHandshake, CancellationToken, Task>> list,
        TClient client,
        LiteClientHandshake handshake,
        string source,
        CancellationToken cancellationToken)
    {
        Func<TClient, LiteClientHandshake, CancellationToken, Task>[] snapshot;
        lock (_gate)
        {
            snapshot = [.. list];
        }

        foreach (var cb in snapshot)
        {
            try
            {
                await cb(client, handshake, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _onError?.Invoke(source, ex);
            }
        }
    }

    private ClientState GetOrCreateState(TClient client) =>
        _clients.GetValue(
            client,
            _ => new ClientState(
                _options.MaxReassembledBytes, _options.MaxPendingTransfers, _options.TransferTimeout));

    private ClientState? TryGetOrHydrateState(TClient client)
    {
        if (_clients.TryGetValue(client, out ClientState? existing) && existing.HasNativeHost)
        {
            return existing;
        }

        string connKey = ResolveConnectionKey(client);
        if (TryGetCachedHandshakeFromBus(connKey, out byte[] rawBytes, out bool isChatFallback) &&
            LiteWireCodec.TryDecodeEnvelope(rawBytes, out LiteEnvelope? env) &&
            env is not null &&
            LiteWireCodec.TryParseClientHandshake(env.PayloadJson) is { } hs)
        {
            ClientState hydrated = GetOrCreateState(client);
            ApplyHandshakeToState(hydrated, hs, isChatFallback);
            return hydrated;
        }

        return existing;
    }

    private void ApplyHandshakeToState(ClientState state, LiteClientHandshake handshake, bool isChatFallback)
    {
        state.HasNativeHost = true;
        state.UseChatFallback = isChatFallback;
        state.Handshake = handshake;
        state.HasTargetPlugin = string.IsNullOrWhiteSpace(_options.ClientModId) || handshake.HasMod(_options.ClientModId);
    }

    private string ResolveConnectionKey(TClient client)
    {
        if (_getConnectionKey is not null)
        {
            return _getConnectionKey(client);
        }

        if (client is string s)
        {
            return s;
        }

        return $"obj:{RuntimeHelpers.GetHashCode(client)}";
    }

    private ConcurrentDictionary<string, object> GetOrCreateBusState()
    {
        string key = string.IsNullOrWhiteSpace(_options.GatewayBusDomainKey)
            ? LiteWireCodec.DefaultGatewayBusDomainKey
            : _options.GatewayBusDomainKey;

        if (AppDomain.CurrentDomain.GetData(key) is ConcurrentDictionary<string, object> existing)
        {
            return existing;
        }

        lock (AppDomain.CurrentDomain)
        {
            if (AppDomain.CurrentDomain.GetData(key) is ConcurrentDictionary<string, object> lockedExisting)
            {
                return lockedExisting;
            }

            var created = new ConcurrentDictionary<string, object>(StringComparer.Ordinal);
            created[BusParticipantsKey] = new ConcurrentDictionary<string, object[]>(StringComparer.Ordinal);
            created["counter"] = new long[1];
            created[BusHandshakesKey] = new ConcurrentDictionary<string, object[]>(StringComparer.Ordinal);
            created[BusLiteRepliesKey] = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
            AppDomain.CurrentDomain.SetData(key, created);
            return created;
        }
    }

    private bool ShouldSendServerHandshakeReply(string connectionKey, long clientHandshakeSeq)
    {
        ConcurrentDictionary<string, object> state = GetOrCreateBusState();
        if (state.TryGetValue(BusParticipantsKey, out object? rawParticipants) &&
            rawParticipants is ConcurrentDictionary<string, object[]> participants &&
            !participants.IsEmpty)
        {
            // Full GatewayBridgeBus owns ServerHandshake replies.
            return false;
        }

        var replies = (ConcurrentDictionary<string, long>)state.GetOrAdd(
            BusLiteRepliesKey,
            static _ => new ConcurrentDictionary<string, long>(StringComparer.Ordinal));

        if (replies.Count >= MaxBusEntries)
        {
            long cutoff = DateTime.UtcNow.AddMinutes(-5).Ticks;
            foreach (KeyValuePair<string, long> kv in replies)
            {
                if (kv.Value < cutoff)
                {
                    replies.TryRemove(kv.Key, out _);
                }
            }
        }

        string dedupeKey = $"{connectionKey}|{_options.HostRulesetId}|{clientHandshakeSeq}";
        long nowTicks = DateTime.UtcNow.Ticks;
        long dedupeWindowTicks = TimeSpan.FromMilliseconds(500).Ticks;

        while (true)
        {
            if (replies.TryGetValue(dedupeKey, out long previousTicks))
            {
                if (nowTicks - previousTicks < dedupeWindowTicks)
                {
                    return false;
                }

                if (replies.TryUpdate(dedupeKey, nowTicks, previousTicks))
                {
                    return true;
                }
            }
            else if (replies.TryAdd(dedupeKey, nowTicks))
            {
                return true;
            }
        }
    }

    private void ClearClientFromBus(string connectionKey)
    {
        string key = string.IsNullOrWhiteSpace(_options.GatewayBusDomainKey)
            ? LiteWireCodec.DefaultGatewayBusDomainKey
            : _options.GatewayBusDomainKey;

        if (string.IsNullOrWhiteSpace(connectionKey) ||
            AppDomain.CurrentDomain.GetData(key) is not ConcurrentDictionary<string, object> state)
        {
            return;
        }

        if (state.TryGetValue(BusHandshakesKey, out object? rawHandshakes) &&
            rawHandshakes is ConcurrentDictionary<string, object[]> handshakes)
        {
            handshakes.TryRemove(connectionKey, out _);
        }

        if (state.TryGetValue(BusLiteRepliesKey, out object? rawReplies) &&
            rawReplies is ConcurrentDictionary<string, long> replies)
        {
            string prefix = $"{connectionKey}|";
            foreach (string replyKey in replies.Keys)
            {
                if (replyKey.StartsWith(prefix, StringComparison.Ordinal))
                {
                    replies.TryRemove(replyKey, out _);
                }
            }
        }
    }

    private void CacheHandshakeOnBus(string connectionKey, byte[] rawEnvelopeBytes, bool isChatFallback)
    {
        if (string.IsNullOrWhiteSpace(connectionKey))
        {
            return;
        }

        ConcurrentDictionary<string, object> state = GetOrCreateBusState();
        var handshakes = (ConcurrentDictionary<string, object[]>)state.GetOrAdd(
            BusHandshakesKey,
            static _ => new ConcurrentDictionary<string, object[]>(StringComparer.Ordinal));

        if (handshakes.Count >= MaxBusEntries)
        {
            long cutoff = DateTime.UtcNow.AddHours(-24).Ticks;
            foreach (KeyValuePair<string, object[]> kv in handshakes)
            {
                if (kv.Value.Length >= 4 && kv.Value[3] is long ts && ts < cutoff)
                {
                    handshakes.TryRemove(kv.Key, out _);
                }
            }
        }

        // Exact 4-slot BCL layout shared with GatewayBridgeBus: [rulesetId, envelopeBytes, isChatFallback, utcTicks]
        handshakes[connectionKey] = [_options.HostRulesetId, rawEnvelopeBytes, isChatFallback, DateTime.UtcNow.Ticks];
    }

    private bool TryGetCachedHandshakeFromBus(string connectionKey, out byte[] rawEnvelopeBytes, out bool isChatFallback)
    {
        rawEnvelopeBytes = [];
        isChatFallback = false;

        string key = string.IsNullOrWhiteSpace(_options.GatewayBusDomainKey)
            ? LiteWireCodec.DefaultGatewayBusDomainKey
            : _options.GatewayBusDomainKey;

        if (string.IsNullOrWhiteSpace(connectionKey) ||
            AppDomain.CurrentDomain.GetData(key) is not ConcurrentDictionary<string, object> state ||
            !state.TryGetValue(BusHandshakesKey, out object? rawMap) ||
            rawMap is not ConcurrentDictionary<string, object[]> handshakes ||
            !handshakes.TryGetValue(connectionKey, out object[]? entry) ||
            entry.Length < 4)
        {
            return false;
        }

        byte cachedRuleset = (byte)entry[0];
        bool cachedChat = (bool)entry[2];
        if (!cachedChat && cachedRuleset != _options.HostRulesetId)
        {
            return false;
        }

        if (entry[1] is not byte[] bytes || bytes.Length == 0)
        {
            return false;
        }

        rawEnvelopeBytes = bytes;
        isChatFallback = cachedChat;
        return true;
    }

    private uint NextTransferId()
    {
        uint id = Interlocked.Increment(ref _transferId);
        return id == 0 ? Interlocked.Increment(ref _transferId) : id;
    }

    private sealed class LiteDisposable(Action onDispose) : IDisposable
    {
        private Action? _onDispose = onDispose;
        public void Dispose() => Interlocked.Exchange(ref _onDispose, null)?.Invoke();
    }
}

/// <summary>
/// Convenience factory helpers for creating <see cref="ServerBridgeLite{TClient}"/> instances.
/// </summary>
public static class ServerBridgeLite
{
    /// <summary>
    /// Creates a <see cref="ServerBridgeLite{TClient}"/> sending full <c>0x02C9</c> packets
    /// (matching LocalExile's <c>Program.Send(player, packet, log)</c>).
    /// </summary>
    public static ServerBridgeLite<TClient> Create<TClient>(
        string channel,
        Func<TClient, byte[], string, Task> sendFullPacketAsync,
        string? clientModId = null,
        Func<TClient, bool>? isClientClosed = null,
        Func<TClient, string>? getConnectionKey = null,
        Func<TClient, string, Task>? sendChatReplyAsync = null,
        Action<string, Exception>? onError = null) where TClient : class =>
        new(
            new LiteBridgeOptions
            {
                Channel = channel,
                ClientModId = clientModId,
            },
            sendFullPacketAsync,
            isClientClosed,
            getConnectionKey,
            sendChatReplyAsync,
            onError);

    /// <summary>
    /// Creates a <see cref="ServerBridgeLite{TClient}"/> adapting a sink that accepts <c>(client, opcode, rulesetBody)</c>
    /// rather than full opcode-prefixed packets.
    /// </summary>
    public static ServerBridgeLite<TClient> CreateForRulesetBody<TClient>(
        LiteBridgeOptions options,
        Func<TClient, ushort, ReadOnlyMemory<byte>, Task> sendBodyAsync,
        Func<TClient, bool>? isClientClosed = null,
        Func<TClient, string>? getConnectionKey = null,
        Func<TClient, string, Task>? sendChatReplyAsync = null,
        Action<string, Exception>? onError = null) where TClient : class
    {
        ArgumentNullException.ThrowIfNull(sendBodyAsync);
        return new ServerBridgeLite<TClient>(
            options,
            (client, fullPacket, _) =>
            {
                ushort opcode = BinaryPrimitives.ReadUInt16BigEndian(fullPacket.AsSpan(0, 2));
                return sendBodyAsync(client, opcode, fullPacket.AsMemory(2));
            },
            isClientClosed,
            getConnectionKey,
            sendChatReplyAsync,
            onError);
    }
}
