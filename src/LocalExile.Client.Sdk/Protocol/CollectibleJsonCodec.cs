using System.Collections;
using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LocalExile.Client.Sdk.Protocol;

/// <summary>
/// Configuration options controlling <see cref="CollectibleJsonCodec"/> serialization and deserialization behavior.
/// </summary>
/// <param name="WriteIndented">When <c>true</c>, writes pretty-printed indented JSON.</param>
/// <param name="UseStringEnums">When <c>true</c>, serializes enum values as string names instead of numeric integers (deserialization always accepts both).</param>
/// <param name="CamelCaseProperties">When <c>true</c> (default), converts CLR property names without an explicit <see cref="JsonPropertyNameAttribute"/> to camelCase.</param>
/// <param name="IgnoreNullValues">When <c>true</c>, omits properties whose value is <c>null</c> during serialization.</param>
public sealed record CollectibleJsonOptions(
    bool WriteIndented = false,
    bool UseStringEnums = false,
    bool CamelCaseProperties = true,
    bool IgnoreNullValues = false)
{
    /// <summary>Default wire-compatible compact camelCase options matching <see cref="MessageCodec.JsonOptions"/>.</summary>
    public static CollectibleJsonOptions Default { get; } = new();

    /// <summary>Pretty-printed human-readable options suitable for persisted settings files.</summary>
    public static CollectibleJsonOptions Indented { get; } = new(WriteIndented: true);
}

/// <summary>
/// Allocation-light, collectible-ALC-safe JSON serializer/deserializer built directly on <see cref="Utf8JsonWriter"/>
/// and <see cref="JsonDocument"/> for types defined inside collectible <see cref="System.Runtime.Loader.AssemblyLoadContext"/>s.
/// Caches reflection metadata exclusively in a <see cref="ConditionalWeakTable{TKey,TValue}"/> keyed by <see cref="Type"/>
/// without touching <see cref="JsonSerializer"/>'s internal global caches, guaranteeing 100% clean ALC unloading on .NET 10.
/// </summary>
public static class CollectibleJsonCodec
{
    private sealed class PropertyMetadata
    {
        public required PropertyInfo Property { get; init; }
        public required string ClrName { get; init; }
        public required string CamelName { get; init; }
        public required string? ExplicitJsonName { get; init; }
        public required JsonIgnoreCondition IgnoreCondition { get; init; }
        public required bool UseStringEnum { get; init; }
        public required bool CanRead { get; init; }
        public required bool CanWrite { get; init; }

        public string GetWriteName(bool camelCase) =>
            ExplicitJsonName ?? (camelCase ? CamelName : ClrName);
    }

    private sealed class ParameterMetadata
    {
        public required ParameterInfo Parameter { get; init; }
        public required string ClrName { get; init; }
        public required string? ExplicitJsonName { get; init; }
        public required bool UseStringEnum { get; init; }
    }

    private sealed class TypeReflectionMetadata
    {
        public required PropertyMetadata[] Properties { get; init; }
        public required Dictionary<string, PropertyMetadata> WritableByName { get; init; }
        public required ConstructorInfo? ParameterlessCtor { get; init; }
        public required ConstructorInfo? PreferredParameterizedCtor { get; init; }
        public required ParameterMetadata[] PreferredCtorParameters { get; init; }
        public required bool TypeUseStringEnum { get; init; }
        public required Type? KeyValuePairDictInterface { get; init; }
        public required Type? DictionaryKeyType { get; init; }
        public required Type? DictionaryValueType { get; init; }
        public required Type? CollectionElementType { get; init; }
        public required CollectionKind CollectionKind { get; init; }
    }

    private enum CollectionKind
    {
        None = 0,
        List = 1,
        HashSet = 2,
        ImmutableArray = 3,
        ImmutableList = 4,
        ImmutableHashSet = 5,
        Dictionary = 6,
        ImmutableDictionary = 7,
    }

    private const int MaxSerializationDepth = 64;

    // Keyed weakly by Type: when a collectible ALC unloads and no external reference to its Types exists,
    // the GC reclaims both the Type key and its TypeReflectionMetadata entry cleanly.
    private static readonly ConditionalWeakTable<Type, TypeReflectionMetadata> MetadataCache = [];

    /// <summary>Serializes <paramref name="value"/> to a JSON string using default options.</summary>
    public static string Serialize(object? value, Type declaredType) =>
        Serialize(value, declaredType, CollectibleJsonOptions.Default);

    /// <summary>Serializes <paramref name="value"/> to a JSON string using the specified <paramref name="options"/>.</summary>
    public static string Serialize(object? value, Type declaredType, CollectibleJsonOptions? options)
    {
        CollectibleJsonOptions opts = options ?? CollectibleJsonOptions.Default;
        using var stream = new MemoryStream();
        var writerOpts = new JsonWriterOptions
        {
            Indented = opts.WriteIndented,
            MaxDepth = MaxSerializationDepth,
        };
        using (var writer = new Utf8JsonWriter(stream, writerOpts))
        {
            var activePath = new HashSet<object>(ReferenceEqualityComparer.Instance);
            WriteValue(writer, value, value?.GetType() ?? declaredType, opts, forceStringEnum: false, 0, activePath);
        }

        return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
    }

    /// <summary>Serializes a strongly typed <paramref name="value"/> to a JSON string.</summary>
    public static string Serialize<T>(T value, CollectibleJsonOptions? options = null) =>
        Serialize(value, typeof(T), options);

    /// <summary>Serializes a strongly typed <paramref name="value"/> to UTF-8 JSON bytes.</summary>
    public static byte[] SerializeToUtf8Bytes<T>(T value, CollectibleJsonOptions? options = null)
    {
        CollectibleJsonOptions opts = options ?? CollectibleJsonOptions.Default;
        using var stream = new MemoryStream();
        var writerOpts = new JsonWriterOptions
        {
            Indented = opts.WriteIndented,
            MaxDepth = MaxSerializationDepth,
        };
        using (var writer = new Utf8JsonWriter(stream, writerOpts))
        {
            var activePath = new HashSet<object>(ReferenceEqualityComparer.Instance);
            WriteValue(writer, value, value?.GetType() ?? typeof(T), opts, forceStringEnum: false, 0, activePath);
        }

        return stream.ToArray();
    }

    /// <summary>Deserializes a JSON string into <paramref name="targetType"/> using default options.</summary>
    public static object? Deserialize(string json, Type targetType) =>
        Deserialize(json, targetType, CollectibleJsonOptions.Default);

    /// <summary>Deserializes a JSON string into <paramref name="targetType"/>.</summary>
    public static object? Deserialize(string json, Type targetType, CollectibleJsonOptions? options)
    {
        ArgumentNullException.ThrowIfNull(json);
        ArgumentNullException.ThrowIfNull(targetType);
        using JsonDocument doc = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip,
        });
        return ReadValue(doc.RootElement, targetType, options ?? CollectibleJsonOptions.Default);
    }

    /// <summary>Deserializes a JSON string into <typeparamref name="T"/>.</summary>
    public static T? Deserialize<T>(string json, CollectibleJsonOptions? options = null) =>
        (T?)Deserialize(json, typeof(T), options);

    /// <summary>Deserializes UTF-8 JSON bytes into <typeparamref name="T"/>.</summary>
    public static T? Deserialize<T>(ReadOnlySpan<byte> utf8Json, CollectibleJsonOptions? options = null)
    {
        using JsonDocument doc = JsonDocument.Parse(utf8Json.ToArray(), new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip,
        });
        return (T?)ReadValue(doc.RootElement, typeof(T), options ?? CollectibleJsonOptions.Default);
    }

    /// <summary>Deserializes a <see cref="JsonElement"/> into <paramref name="targetType"/> without touching STJ caches.</summary>
    public static object? DeserializeElement(JsonElement element, Type targetType, CollectibleJsonOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(targetType);
        return ReadValue(element, targetType, options ?? CollectibleJsonOptions.Default);
    }

    /// <summary>Deserializes a <see cref="JsonElement"/> into <typeparamref name="T"/> without touching STJ caches.</summary>
    public static T? DeserializeElement<T>(JsonElement element, CollectibleJsonOptions? options = null) =>
        (T?)ReadValue(element, typeof(T), options ?? CollectibleJsonOptions.Default);

    private static TypeReflectionMetadata GetMetadata(Type type) =>
        MetadataCache.GetValue(type, static t => BuildMetadata(t));

    private static TypeReflectionMetadata BuildMetadata(Type type)
    {
        bool typeStringEnum = HasStringEnumConverter(type);
        PropertyInfo[] rawProps = type.GetProperties(BindingFlags.Public | BindingFlags.Instance);
        var propMetas = new List<PropertyMetadata>(rawProps.Length);
        var writableByName = new Dictionary<string, PropertyMetadata>(StringComparer.OrdinalIgnoreCase);

        foreach (PropertyInfo prop in rawProps)
        {
            if (prop.GetIndexParameters().Length > 0)
            {
                continue;
            }

            JsonIgnoreAttribute? ignoreAttr = prop.GetCustomAttribute<JsonIgnoreAttribute>();
            JsonIgnoreCondition ignoreCond = ignoreAttr?.Condition ?? JsonIgnoreCondition.Never;
            JsonPropertyNameAttribute? nameAttr = prop.GetCustomAttribute<JsonPropertyNameAttribute>();
            bool propStringEnum = HasStringEnumConverter(prop) || HasStringEnumConverter(Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType);

            var meta = new PropertyMetadata
            {
                Property = prop,
                ClrName = prop.Name,
                CamelName = ToCamelCase(prop.Name),
                ExplicitJsonName = nameAttr?.Name,
                IgnoreCondition = ignoreCond,
                UseStringEnum = propStringEnum,
                CanRead = prop.CanRead && prop.GetMethod is { IsPublic: true },
                CanWrite = prop.CanWrite && (prop.SetMethod is { IsPublic: true } || prop.GetCustomAttribute<JsonIncludeAttribute>() is not null),
            };

            propMetas.Add(meta);
            if (meta.CanWrite && meta.IgnoreCondition != JsonIgnoreCondition.Always)
            {
                if (!string.IsNullOrEmpty(meta.ExplicitJsonName))
                {
                    writableByName[meta.ExplicitJsonName] = meta;
                }

                writableByName.TryAdd(meta.ClrName, meta);
            }
        }

        // Map explicit JsonPropertyName attributes on properties so record primary constructors inherit them!
        var explicitNameByClr = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var stringEnumByClr = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (PropertyMetadata pm in propMetas)
        {
            if (!string.IsNullOrEmpty(pm.ExplicitJsonName))
            {
                explicitNameByClr[pm.ClrName] = pm.ExplicitJsonName;
            }

            if (pm.UseStringEnum)
            {
                stringEnumByClr[pm.ClrName] = true;
            }
        }

        ConstructorInfo[] ctors = type.GetConstructors(BindingFlags.Public | BindingFlags.Instance);
        ConstructorInfo? jsonCtor = ctors.FirstOrDefault(c => c.GetCustomAttribute<JsonConstructorAttribute>() is not null);
        ConstructorInfo? parameterless = jsonCtor is not null
            ? (jsonCtor.GetParameters().Length == 0 ? jsonCtor : null)
            : ctors.FirstOrDefault(c => c.GetParameters().Length == 0);
        ConstructorInfo? preferredParam = jsonCtor is not null
            ? (jsonCtor.GetParameters().Length > 0 ? jsonCtor : null)
            : ctors.Where(c => c.GetParameters().Length > 0)
                   .OrderByDescending(c => c.GetParameters().Length)
                   .FirstOrDefault();

        ParameterMetadata[] paramMetas = [];
        if (preferredParam is not null)
        {
            ParameterInfo[] rawParams = preferredParam.GetParameters();
            paramMetas = new ParameterMetadata[rawParams.Length];
            for (int i = 0; i < rawParams.Length; i++)
            {
                ParameterInfo p = rawParams[i];
                string clrName = p.Name ?? string.Empty;
                string? explicitName = p.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name
                    ?? (explicitNameByClr.TryGetValue(clrName, out string? propJsonName) ? propJsonName : null);
                bool pStrEnum = HasStringEnumConverter(p)
                    || (stringEnumByClr.TryGetValue(clrName, out bool pse) && pse)
                    || HasStringEnumConverter(Nullable.GetUnderlyingType(p.ParameterType) ?? p.ParameterType);
                paramMetas[i] = new ParameterMetadata
                {
                    Parameter = p,
                    ClrName = clrName,
                    ExplicitJsonName = explicitName,
                    UseStringEnum = pStrEnum,
                };
            }
        }

        DetectCollectionShape(type, out CollectionKind colKind, out Type? elemType, out Type? dictKeyType, out Type? dictValType, out Type? roDictIface);

        return new TypeReflectionMetadata
        {
            Properties = [.. propMetas],
            WritableByName = writableByName,
            ParameterlessCtor = parameterless,
            PreferredParameterizedCtor = preferredParam,
            PreferredCtorParameters = paramMetas,
            TypeUseStringEnum = typeStringEnum,
            KeyValuePairDictInterface = roDictIface,
            DictionaryKeyType = dictKeyType,
            DictionaryValueType = dictValType,
            CollectionElementType = elemType,
            CollectionKind = colKind,
        };
    }

    private static bool HasStringEnumConverter(ICustomAttributeProvider provider)
    {
        foreach (object attr in provider.GetCustomAttributes(typeof(JsonConverterAttribute), inherit: true))
        {
            if (attr is JsonConverterAttribute conv && conv.ConverterType is { } ct)
            {
                if (ct == typeof(JsonStringEnumConverter))
                {
                    return true;
                }

                if (ct.IsGenericType && ct.GetGenericTypeDefinition() == typeof(JsonStringEnumConverter<>))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static void DetectCollectionShape(
        Type type,
        out CollectionKind kind,
        out Type? elementType,
        out Type? dictKeyType,
        out Type? dictValueType,
        out Type? roDictInterface)
    {
        kind = CollectionKind.None;
        elementType = null;
        dictKeyType = null;
        dictValueType = null;
        roDictInterface = type.GetInterfaces()
            .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>));

        if (!type.IsGenericType)
        {
            return;
        }

        Type def = type.GetGenericTypeDefinition();
        Type[] args = type.GetGenericArguments();

        if (def == typeof(Dictionary<,>) || def == typeof(IDictionary<,>) || def == typeof(IReadOnlyDictionary<,>))
        {
            kind = CollectionKind.Dictionary;
            dictKeyType = args[0];
            dictValueType = args[1];
            return;
        }

        if (def == typeof(ImmutableDictionary<,>) || def == typeof(IImmutableDictionary<,>))
        {
            kind = CollectionKind.ImmutableDictionary;
            dictKeyType = args[0];
            dictValueType = args[1];
            return;
        }

        if (def == typeof(ImmutableArray<>))
        {
            kind = CollectionKind.ImmutableArray;
            elementType = args[0];
            return;
        }

        if (def == typeof(ImmutableList<>) || def == typeof(IImmutableList<>))
        {
            kind = CollectionKind.ImmutableList;
            elementType = args[0];
            return;
        }

        if (def == typeof(ImmutableHashSet<>) || def == typeof(IImmutableSet<>))
        {
            kind = CollectionKind.ImmutableHashSet;
            elementType = args[0];
            return;
        }

        if (def == typeof(HashSet<>) || def == typeof(ISet<>) || def == typeof(IReadOnlySet<>))
        {
            kind = CollectionKind.HashSet;
            elementType = args[0];
            return;
        }

        if (def == typeof(List<>) || def == typeof(IList<>) || def == typeof(IReadOnlyList<>)
            || def == typeof(ICollection<>) || def == typeof(IReadOnlyCollection<>) || def == typeof(IEnumerable<>))
        {
            kind = CollectionKind.List;
            elementType = args[0];
        }
    }

    private static void WriteValue(
        Utf8JsonWriter writer,
        object? value,
        Type type,
        CollectibleJsonOptions options,
        bool forceStringEnum,
        int depth,
        HashSet<object> activePath)
    {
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
            bool asString = forceStringEnum || options.UseStringEnums || GetMetadata(actualType).TypeUseStringEnum;
            if (asString)
            {
                writer.WriteStringValue(value.ToString() ?? string.Empty);
            }
            else if (Type.GetTypeCode(Enum.GetUnderlyingType(actualType)) == TypeCode.UInt64)
            {
                writer.WriteNumberValue(Convert.ToUInt64(value, CultureInfo.InvariantCulture));
            }
            else
            {
                writer.WriteNumberValue(Convert.ToInt64(value, CultureInfo.InvariantCulture));
            }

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

        if (depth >= MaxSerializationDepth)
        {
            throw new InvalidOperationException(
                $"Maximum serialization depth of {MaxSerializationDepth} exceeded.");
        }

        bool trackedRef = !actualType.IsValueType;
        if (trackedRef && !activePath.Add(value))
        {
            throw new InvalidOperationException(
                $"Circular reference detected while serializing '{actualType.FullName}'.");
        }

        try
        {
            int nextDepth = depth + 1;

            if (value is IDictionary dict)
            {
                writer.WriteStartObject();
                foreach (DictionaryEntry entry in dict)
                {
                    string key = FormatDictionaryKey(entry.Key);
                    writer.WritePropertyName(key);
                    WriteValue(
                        writer,
                        entry.Value,
                        entry.Value?.GetType() ?? typeof(object),
                        options,
                        forceStringEnum: false,
                        nextDepth,
                        activePath);
                }

                writer.WriteEndObject();
                return;
            }

            TypeReflectionMetadata meta = GetMetadata(actualType);

            if (meta.KeyValuePairDictInterface is not null)
            {
                writer.WriteStartObject();
                foreach (object? item in (IEnumerable)value)
                {
                    if (item is null)
                    {
                        continue;
                    }

                    Type kvType = item.GetType();
                    object? rawKey = kvType.GetProperty("Key")?.GetValue(item);
                    object? rawVal = kvType.GetProperty("Value")?.GetValue(item);
                    writer.WritePropertyName(FormatDictionaryKey(rawKey));
                    WriteValue(
                        writer,
                        rawVal,
                        rawVal?.GetType() ?? typeof(object),
                        options,
                        forceStringEnum: false,
                        nextDepth,
                        activePath);
                }

                writer.WriteEndObject();
                return;
            }

            // Guard against default (uninitialized) ImmutableArray<T> which throws on GetEnumerator().
            if (meta.CollectionKind == CollectionKind.ImmutableArray)
            {
                PropertyInfo? isDefaultProp = actualType.GetProperty("IsDefault");
                if (isDefaultProp is not null && (bool)isDefaultProp.GetValue(value)!)
                {
                    writer.WriteStartArray();
                    writer.WriteEndArray();
                    return;
                }
            }

            if (value is IEnumerable enumerable)
            {
                writer.WriteStartArray();
                foreach (object? item in enumerable)
                {
                    WriteValue(
                        writer,
                        item,
                        item?.GetType() ?? typeof(object),
                        options,
                        forceStringEnum: false,
                        nextDepth,
                        activePath);
                }

                writer.WriteEndArray();
                return;
            }

            writer.WriteStartObject();
            foreach (PropertyMetadata pm in meta.Properties)
            {
                if (!pm.CanRead || pm.IgnoreCondition == JsonIgnoreCondition.Always)
                {
                    continue;
                }

                object? propVal = pm.Property.GetValue(value);
                if (propVal is null &&
                    (options.IgnoreNullValues || pm.IgnoreCondition == JsonIgnoreCondition.WhenWritingNull))
                {
                    continue;
                }

                if (pm.IgnoreCondition == JsonIgnoreCondition.WhenWritingDefault &&
                    IsDefaultValue(propVal, pm.Property.PropertyType))
                {
                    continue;
                }

                string jsonName = pm.GetWriteName(options.CamelCaseProperties);
                writer.WritePropertyName(jsonName);
                WriteValue(
                    writer,
                    propVal,
                    propVal?.GetType() ?? pm.Property.PropertyType,
                    options,
                    pm.UseStringEnum,
                    nextDepth,
                    activePath);
            }

            writer.WriteEndObject();
        }
        finally
        {
            if (trackedRef)
            {
                activePath.Remove(value);
            }
        }
    }

    private static bool IsDefaultValue(object? value, Type declaredType)
    {
        if (value is null)
        {
            return true;
        }

        if (declaredType.IsValueType && Nullable.GetUnderlyingType(declaredType) is null)
        {
            object? def = Activator.CreateInstance(declaredType);
            return Equals(value, def);
        }

        return false;
    }

    private static string FormatDictionaryKey(object? key)
    {
        if (key is null)
        {
            return string.Empty;
        }

        if (key is string s)
        {
            return s;
        }

        if (key is Uri uri)
        {
            return uri.OriginalString;
        }

        if (key is TimeSpan ts)
        {
            return ts.ToString("c", CultureInfo.InvariantCulture);
        }

        if (key is Enum)
        {
            return key.ToString() ?? string.Empty;
        }

        return Convert.ToString(key, CultureInfo.InvariantCulture) ?? string.Empty;
    }

    private static object ParseDictionaryKey(string rawKey, Type keyType)
    {
        if (keyType == typeof(string))
        {
            return rawKey;
        }

        if (keyType == typeof(int))
        {
            return int.Parse(rawKey, NumberStyles.Integer, CultureInfo.InvariantCulture);
        }

        if (keyType == typeof(uint))
        {
            return uint.Parse(rawKey, NumberStyles.Integer, CultureInfo.InvariantCulture);
        }

        if (keyType == typeof(long))
        {
            return long.Parse(rawKey, NumberStyles.Integer, CultureInfo.InvariantCulture);
        }

        if (keyType == typeof(ulong))
        {
            return ulong.Parse(rawKey, NumberStyles.Integer, CultureInfo.InvariantCulture);
        }

        if (keyType == typeof(short))
        {
            return short.Parse(rawKey, NumberStyles.Integer, CultureInfo.InvariantCulture);
        }

        if (keyType == typeof(ushort))
        {
            return ushort.Parse(rawKey, NumberStyles.Integer, CultureInfo.InvariantCulture);
        }

        if (keyType == typeof(byte))
        {
            return byte.Parse(rawKey, NumberStyles.Integer, CultureInfo.InvariantCulture);
        }

        if (keyType == typeof(sbyte))
        {
            return sbyte.Parse(rawKey, NumberStyles.Integer, CultureInfo.InvariantCulture);
        }

        if (keyType == typeof(Guid))
        {
            return Guid.Parse(rawKey, CultureInfo.InvariantCulture);
        }

        if (keyType == typeof(Uri))
        {
            return new Uri(rawKey, UriKind.RelativeOrAbsolute);
        }

        if (keyType == typeof(TimeSpan))
        {
            return TimeSpan.Parse(rawKey, CultureInfo.InvariantCulture);
        }

        if (keyType.IsEnum)
        {
            if (long.TryParse(rawKey, NumberStyles.Integer, CultureInfo.InvariantCulture, out long num))
            {
                return Enum.ToObject(keyType, num);
            }

            return Enum.Parse(keyType, rawKey, ignoreCase: true);
        }

        return Convert.ChangeType(rawKey, keyType, CultureInfo.InvariantCulture);
    }

    private static object? ReadValue(JsonElement element, Type targetType, CollectibleJsonOptions options)
    {
        if (element.ValueKind == JsonValueKind.Null || element.ValueKind == JsonValueKind.Undefined)
        {
            if (targetType.IsGenericType && targetType.GetGenericTypeDefinition() == typeof(ImmutableArray<>))
            {
                return CreateEmptyImmutableArray(targetType.GetGenericArguments()[0]);
            }

            return targetType.IsValueType && Nullable.GetUnderlyingType(targetType) is null
                ? Activator.CreateInstance(targetType)
                : null;
        }

        Type? nullableUnderlying = Nullable.GetUnderlyingType(targetType);
        if (nullableUnderlying is not null)
        {
            return ReadValue(element, nullableUnderlying, options);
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
            if (element.ValueKind == JsonValueKind.String && element.GetString() is { } tsText)
            {
                return TimeSpan.Parse(tsText, CultureInfo.InvariantCulture);
            }

            if (element.ValueKind == JsonValueKind.Number)
            {
                return TimeSpan.FromTicks(element.GetInt64());
            }

            throw new InvalidDataException($"Cannot deserialize JSON token '{element.ValueKind}' into TimeSpan.");
        }

        if (targetType == typeof(Uri))
        {
            if (element.ValueKind == JsonValueKind.String && element.GetString() is { } uriText)
            {
                return new Uri(uriText, UriKind.RelativeOrAbsolute);
            }

            throw new InvalidDataException($"Cannot deserialize JSON token '{element.ValueKind}' into Uri.");
        }

        if (targetType.IsEnum)
        {
            if (element.ValueKind == JsonValueKind.String && element.GetString() is { } enumName)
            {
                return Enum.Parse(targetType, enumName, ignoreCase: true);
            }

            if (Type.GetTypeCode(Enum.GetUnderlyingType(targetType)) == TypeCode.UInt64)
            {
                return Enum.ToObject(targetType, element.GetUInt64());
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
                array.SetValue(ReadValue(item, elemType, options), idx++);
            }

            return array;
        }

        TypeReflectionMetadata meta = GetMetadata(targetType);

        if (meta.CollectionKind is CollectionKind.Dictionary or CollectionKind.ImmutableDictionary && element.ValueKind == JsonValueKind.Object)
        {
            Type keyType = meta.DictionaryKeyType!;
            Type valType = meta.DictionaryValueType!;
            Type concreteDictType = typeof(Dictionary<,>).MakeGenericType(keyType, valType);
            IDictionary dict = (IDictionary)Activator.CreateInstance(concreteDictType)!;
            foreach (JsonProperty prop in element.EnumerateObject())
            {
                object parsedKey = ParseDictionaryKey(prop.Name, keyType);
                dict[parsedKey] = ReadValue(prop.Value, valType, options);
            }

            if (meta.CollectionKind == CollectionKind.ImmutableDictionary)
            {
                MethodInfo toImm = typeof(ImmutableDictionary)
                    .GetMethods(BindingFlags.Public | BindingFlags.Static)
                    .First(m => m.Name == nameof(ImmutableDictionary.ToImmutableDictionary)
                                && m.IsGenericMethodDefinition
                                && m.GetGenericArguments().Length == 2
                                && m.GetParameters().Length == 1)
                    .MakeGenericMethod(keyType, valType);
                return toImm.Invoke(null, [dict])!;
            }

            return dict;
        }

        if (meta.CollectionKind == CollectionKind.HashSet && element.ValueKind == JsonValueKind.Array)
        {
            Type elemType = meta.CollectionElementType!;
            Type concreteSetType = typeof(HashSet<>).MakeGenericType(elemType);
            object set = Activator.CreateInstance(concreteSetType)!;
            MethodInfo addMethod = concreteSetType.GetMethod("Add", [elemType])!;
            foreach (JsonElement item in element.EnumerateArray())
            {
                addMethod.Invoke(set, [ReadValue(item, elemType, options)]);
            }

            return set;
        }

        if (meta.CollectionKind == CollectionKind.ImmutableArray && element.ValueKind == JsonValueKind.Array)
        {
            Type elemType = meta.CollectionElementType!;
            Array rawArray = ReadTypedArray(element, elemType, options);
            MethodInfo createRange = typeof(ImmutableArray)
                .GetMethods(BindingFlags.Public | BindingFlags.Static)
                .First(m => m.Name == nameof(ImmutableArray.CreateRange)
                            && m.IsGenericMethodDefinition
                            && m.GetGenericArguments().Length == 1
                            && m.GetParameters().Length == 1
                            && m.GetParameters()[0].ParameterType.IsGenericType
                            && m.GetParameters()[0].ParameterType.GetGenericTypeDefinition() == typeof(IEnumerable<>))
                .MakeGenericMethod(elemType);
            return createRange.Invoke(null, [rawArray])!;
        }

        if (meta.CollectionKind == CollectionKind.ImmutableList && element.ValueKind == JsonValueKind.Array)
        {
            Type elemType = meta.CollectionElementType!;
            Array rawArray = ReadTypedArray(element, elemType, options);
            MethodInfo createRange = typeof(ImmutableList)
                .GetMethods(BindingFlags.Public | BindingFlags.Static)
                .First(m => m.Name == nameof(ImmutableList.CreateRange)
                            && m.IsGenericMethodDefinition
                            && m.GetGenericArguments().Length == 1
                            && m.GetParameters().Length == 1)
                .MakeGenericMethod(elemType);
            return createRange.Invoke(null, [rawArray])!;
        }

        if (meta.CollectionKind == CollectionKind.ImmutableHashSet && element.ValueKind == JsonValueKind.Array)
        {
            Type elemType = meta.CollectionElementType!;
            Array rawArray = ReadTypedArray(element, elemType, options);
            MethodInfo createRange = typeof(ImmutableHashSet)
                .GetMethods(BindingFlags.Public | BindingFlags.Static)
                .First(m => m.Name == nameof(ImmutableHashSet.CreateRange)
                            && m.IsGenericMethodDefinition
                            && m.GetGenericArguments().Length == 1
                            && m.GetParameters().Length == 1)
                .MakeGenericMethod(elemType);
            return createRange.Invoke(null, [rawArray])!;
        }

        if (meta.CollectionKind == CollectionKind.List && element.ValueKind == JsonValueKind.Array)
        {
            Type listElemType = meta.CollectionElementType!;
            Type concreteListType = typeof(List<>).MakeGenericType(listElemType);
            IList list = (IList)Activator.CreateInstance(concreteListType)!;
            foreach (JsonElement item in element.EnumerateArray())
            {
                list.Add(ReadValue(item, listElemType, options));
            }

            return list;
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            return ReadComplexObject(element, targetType, meta, options);
        }

        throw new InvalidDataException($"Cannot deserialize JSON token '{element.ValueKind}' into type '{targetType.FullName}'.");
    }

    private static Array ReadTypedArray(JsonElement element, Type elemType, CollectibleJsonOptions options)
    {
        int count = element.GetArrayLength();
        Array array = Array.CreateInstance(elemType, count);
        int idx = 0;
        foreach (JsonElement item in element.EnumerateArray())
        {
            array.SetValue(ReadValue(item, elemType, options), idx++);
        }

        return array;
    }

    private static object CreateEmptyImmutableArray(Type elemType)
    {
        FieldInfo emptyField = typeof(ImmutableArray<>).MakeGenericType(elemType).GetField("Empty", BindingFlags.Public | BindingFlags.Static)!;
        return emptyField.GetValue(null)!;
    }

    private static object ReadComplexObject(JsonElement element, Type targetType, TypeReflectionMetadata meta, CollectibleJsonOptions options)
    {
        var propsByName = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (JsonProperty prop in element.EnumerateObject())
        {
            propsByName[prop.Name] = prop.Value;
        }

        object instance;
        HashSet<string> assignedClrNames = new(StringComparer.OrdinalIgnoreCase);

        bool canUseParameterless = meta.ParameterlessCtor is not null
            && (meta.PreferredParameterizedCtor is null || CanSetAllJsonProperties(meta, propsByName.Keys));

        if (canUseParameterless)
        {
            instance = meta.ParameterlessCtor!.Invoke(null);
        }
        else if (meta.PreferredParameterizedCtor is not null)
        {
            ParameterMetadata[] parameters = meta.PreferredCtorParameters;
            object?[] args = new object?[parameters.Length];
            for (int i = 0; i < parameters.Length; i++)
            {
                ParameterMetadata pm = parameters[i];
                JsonElement val = default;
                bool matched = (!string.IsNullOrEmpty(pm.ExplicitJsonName) && propsByName.TryGetValue(pm.ExplicitJsonName, out val))
                    || (!string.IsNullOrEmpty(pm.ClrName) && propsByName.TryGetValue(pm.ClrName, out val));

                if (matched)
                {
                    args[i] = ReadValue(val, pm.Parameter.ParameterType, options);
                    assignedClrNames.Add(pm.ClrName);
                }
                else if (pm.Parameter.HasDefaultValue)
                {
                    args[i] = pm.Parameter.DefaultValue;
                }
                else
                {
                    args[i] = pm.Parameter.ParameterType.IsValueType
                        ? Activator.CreateInstance(pm.Parameter.ParameterType)
                        : null;
                }
            }

            instance = meta.PreferredParameterizedCtor.Invoke(args);
        }
        else if (targetType.IsValueType)
        {
            instance = Activator.CreateInstance(targetType)!;
        }
        else
        {
            throw new InvalidDataException($"Type '{targetType.FullName}' has no public constructor usable for JSON deserialization.");
        }

        foreach (PropertyMetadata pm in meta.Properties)
        {
            if (!pm.CanWrite || pm.IgnoreCondition == JsonIgnoreCondition.Always || assignedClrNames.Contains(pm.ClrName))
            {
                continue;
            }

            JsonElement val = default;
            bool matched = (!string.IsNullOrEmpty(pm.ExplicitJsonName) && propsByName.TryGetValue(pm.ExplicitJsonName, out val))
                || propsByName.TryGetValue(pm.ClrName, out val);

            if (matched)
            {
                pm.Property.SetValue(instance, ReadValue(val, pm.Property.PropertyType, options));
            }
        }

        return instance;
    }

    private static bool CanSetAllJsonProperties(TypeReflectionMetadata meta, IEnumerable<string> jsonPropNames)
    {
        foreach (string name in jsonPropNames)
        {
            if (!meta.WritableByName.ContainsKey(name))
            {
                return false;
            }
        }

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
