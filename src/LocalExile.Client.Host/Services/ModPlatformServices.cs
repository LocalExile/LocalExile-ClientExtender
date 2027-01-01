using System.Collections;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LocalExile.Client.Host.Loading;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Sdk.Protocol;

namespace LocalExile.Client.Host.Services;

/// <summary>
/// Per-mod CPU microsecond profiler bucket tracking Frame, Overlay, and Input callback timings.
/// </summary>
internal sealed class ModProfilerBucket
{
    private readonly Lock _gate = new();
    private double _lastFrameUs, _totalFrameUs, _peakFrameUs;
    private long _frameCount;
    private double _lastOverlayUs, _totalOverlayUs, _peakOverlayUs;
    private long _overlayCount;
    private double _lastInputUs, _totalInputUs, _peakInputUs;
    private long _inputCount;

    public void RecordFrame(long elapsedTimestampTicks)
    {
        double us = TicksToMicroseconds(elapsedTimestampTicks);
        lock (_gate)
        {
            _lastFrameUs = us;
            _totalFrameUs += us;
            if (us > _peakFrameUs) _peakFrameUs = us;
            _frameCount++;
        }
    }

    public void RecordOverlay(long elapsedTimestampTicks)
    {
        double us = TicksToMicroseconds(elapsedTimestampTicks);
        lock (_gate)
        {
            _lastOverlayUs = us;
            _totalOverlayUs += us;
            if (us > _peakOverlayUs) _peakOverlayUs = us;
            _overlayCount++;
        }
    }

    public void RecordInput(long elapsedTimestampTicks)
    {
        double us = TicksToMicroseconds(elapsedTimestampTicks);
        lock (_gate)
        {
            _lastInputUs = us;
            _totalInputUs += us;
            if (us > _peakInputUs) _peakInputUs = us;
            _inputCount++;
        }
    }

    public PerModProfilerStats ToSnapshot()
    {
        lock (_gate)
        {
            return new PerModProfilerStats(
                LastFrameMicroseconds: _lastFrameUs,
                AverageFrameMicroseconds: _frameCount > 0 ? _totalFrameUs / _frameCount : 0,
                PeakFrameMicroseconds: _peakFrameUs,
                FrameCallbackCount: _frameCount,
                LastOverlayMicroseconds: _lastOverlayUs,
                AverageOverlayMicroseconds: _overlayCount > 0 ? _totalOverlayUs / _overlayCount : 0,
                PeakOverlayMicroseconds: _peakOverlayUs,
                OverlayCallbackCount: _overlayCount,
                LastInputMicroseconds: _lastInputUs,
                AverageInputMicroseconds: _inputCount > 0 ? _totalInputUs / _inputCount : 0,
                PeakInputMicroseconds: _peakInputUs,
                InputCallbackCount: _inputCount);
        }
    }

    private static double TicksToMicroseconds(long elapsedTicks) =>
        elapsedTicks <= 0 ? 0.0 : (elapsedTicks * 1_000_000.0) / Stopwatch.Frequency;
}

/// <summary>
/// Per-mod persistent settings service implementing <see cref="IModSettingsService"/>.
/// Parses <c>&lt;ModDirectory&gt;/settings.json</c> schemas (supporting version-1 <c>settings</c> maps,
/// flat schema objects, <c>fields</c> arrays, nested <c>group</c>s, and flat key-value defaults),
/// merges user overrides from <c>&lt;ModDataDirectory&gt;/user-settings.json</c>, and routes all typed
/// serialization through <see cref="CollectibleJsonCodec"/> so collectible ALCs never pin.
/// </summary>
public sealed class ModSettingsService : IModSettingsService
{
    private readonly string _modDirectory;
    private readonly string _modDataDirectory;
    private readonly Action<string, string, string>? _log;
    private readonly Action? _onSchemaAvailable;
    private readonly Lock _gate = new();
    private ModSettingsSchema? _schema;
    private Dictionary<string, object?> _defaults = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, object?> _userOverrides = new(StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc/>
    public string ModId { get; }

    /// <inheritdoc/>
    public string UserSettingsPath { get; }

    /// <inheritdoc/>
    public ModSettingsSchema? Schema
    {
        get { lock (_gate) { return _schema; } }
    }

    /// <summary>Returns <c>true</c> if this mod has any schema fields or saved settings values.</summary>
    public bool HasSettings
    {
        get
        {
            lock (_gate)
            {
                return (_schema is { Fields.Count: > 0 }) || _defaults.Count > 0 || _userOverrides.Count > 0;
            }
        }
    }

    /// <inheritdoc/>
    public event Action? Changed;

    /// <summary>Creates a new <see cref="ModSettingsService"/> for a mod.</summary>
    public ModSettingsService(
        string modId,
        string modDisplayName,
        string modDirectory,
        string modDataDirectory,
        Action<string, string, string>? log = null,
        Action? onSchemaAvailable = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modId);
        ModId = modId;
        _modDirectory = Path.GetFullPath(modDirectory);
        _modDataDirectory = Path.GetFullPath(modDataDirectory);
        UserSettingsPath = Path.Combine(_modDataDirectory, "user-settings.json");
        _log = log;
        _onSchemaAvailable = onSchemaAvailable;

        LoadSchemaFromDisk(string.IsNullOrWhiteSpace(modDisplayName) ? modId : modDisplayName);
        LoadUserOverridesFromDisk();
    }

    /// <inheritdoc/>
    public T Load<T>() where T : new()
    {
        string? mergedJson = null;
        bool schemaInferred = false;
        lock (_gate)
        {
            if (_schema is null)
            {
                schemaInferred = TryInferSchemaFromTypeLocked<T>();
            }

            Dictionary<string, object?> merged = BuildMergedMapLocked();
            if (merged.Count > 0)
            {
                mergedJson = SerializeRawMapToJson(merged, indented: false);
            }
        }

        if (schemaInferred)
        {
            _onSchemaAvailable?.Invoke();
        }

        if (mergedJson is null)
        {
            return new T();
        }

        try
        {
            T? deserialized = CollectibleJsonCodec.Deserialize<T>(mergedJson);
            return deserialized is not null ? deserialized : new T();
        }
        catch (Exception ex)
        {
            _log?.Invoke("WARN", ModId, $"Failed to deserialize mod settings into {typeof(T).Name}; falling back to defaults: {ex.Message}");
            return new T();
        }
    }

    /// <inheritdoc/>
    public void Save<T>(T settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        string json = CollectibleJsonCodec.Serialize(settings, CollectibleJsonOptions.Indented);
        Dictionary<string, object?> parsed = ParseRawObjectMap(json);

        bool schemaInferred = false;
        lock (_gate)
        {
            if (_schema is null)
            {
                schemaInferred = TryInferSchemaFromTypeLocked(settings.GetType(), settings);
            }

            _userOverrides = parsed;
            WriteAtomicFile(UserSettingsPath, json);
        }

        if (schemaInferred)
        {
            _onSchemaAvailable?.Invoke();
        }

        Changed?.Invoke();
    }

    /// <inheritdoc/>
    public void Reset()
    {
        lock (_gate)
        {
            _userOverrides.Clear();
            try
            {
                if (File.Exists(UserSettingsPath))
                {
                    File.Delete(UserSettingsPath);
                }
            }
            catch (IOException ex)
            {
                _log?.Invoke("WARN", ModId, $"Failed to delete '{UserSettingsPath}' during Reset(): {ex.Message}");
            }
        }

        Changed?.Invoke();
    }

    /// <inheritdoc/>
    public IReadOnlyDictionary<string, object?> GetRawValues()
    {
        lock (_gate)
        {
            return BuildMergedMapLocked();
        }
    }

    /// <inheritdoc/>
    public void SetRawValue(string key, object? value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        lock (_gate)
        {
            _userOverrides[key.Trim()] = NormalizeRawValue(value);
            string json = SerializeRawMapToJson(_userOverrides, indented: true);
            WriteAtomicFile(UserSettingsPath, json);
        }

        Changed?.Invoke();
    }

    /// <inheritdoc/>
    public void SaveRawValues(IReadOnlyDictionary<string, object?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        lock (_gate)
        {
            _userOverrides.Clear();
            foreach (KeyValuePair<string, object?> kv in values)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key))
                {
                    _userOverrides[kv.Key.Trim()] = NormalizeRawValue(kv.Value);
                }
            }

            string json = SerializeRawMapToJson(_userOverrides, indented: true);
            WriteAtomicFile(UserSettingsPath, json);
        }

        Changed?.Invoke();
    }

    private Dictionary<string, object?> BuildMergedMapLocked()
    {
        var merged = new Dictionary<string, object?>(_defaults, StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, object?> kv in _userOverrides)
        {
            merged[kv.Key] = kv.Value;
        }

        return merged;
    }

    private void LoadSchemaFromDisk(string displayTitle)
    {
        string schemaPath = Path.Combine(_modDirectory, "settings.json");
        if (!File.Exists(schemaPath))
        {
            return;
        }

        try
        {
            string rawJson = File.ReadAllText(schemaPath);
            using JsonDocument doc = JsonDocument.Parse(rawJson, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });

            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            JsonElement root = doc.RootElement;
            string title = root.TryGetProperty("title", out JsonElement tEl) && tEl.ValueKind == JsonValueKind.String
                ? tEl.GetString() ?? displayTitle
                : displayTitle;

            var fields = new List<ModSettingField>();
            var defaults = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

            // Format 1: { "version": 1, "settings": { "<key>": { "type": ..., "default": ... } } }
            if (root.TryGetProperty("settings", out JsonElement settingsObj) && settingsObj.ValueKind == JsonValueKind.Object)
            {
                ParseSchemaObjectEntries(settingsObj, category: null, keyPrefix: null, fields, defaults);
            }
            // Format 2: { "title": "...", "fields": [ { "key": "...", "type": "...", ... } ] }
            else if (root.TryGetProperty("fields", out JsonElement fieldsArr) && fieldsArr.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in fieldsArr.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object &&
                        item.TryGetProperty("key", out JsonElement keyEl) &&
                        keyEl.ValueKind == JsonValueKind.String &&
                        !string.IsNullOrWhiteSpace(keyEl.GetString()))
                    {
                        string key = keyEl.GetString()!.Trim();
                        ModSettingField field = ParseSchemaField(key, item, inheritedCategory: null);
                        fields.Add(field);
                        defaults[key] = field.DefaultValue;
                    }
                }
            }
            // Format 3: flat schema { "<key>": { "type": "int", "default": 6, ... } }
            else if (LooksLikeFlatSchemaMap(root))
            {
                ParseSchemaObjectEntries(root, category: null, keyPrefix: null, fields, defaults, skipRootMetadata: true);
            }
            // Format 4: flat key-value defaults { "autoLoot": true, "maxDistance": 500 }
            else
            {
                foreach (JsonProperty prop in root.EnumerateObject())
                {
                    object? val = JsonElementToRawObject(prop.Value);
                    ModSettingKind kind = InferKindFromJsonElement(prop.Value);
                    fields.Add(new ModSettingField(
                        Key: prop.Name,
                        Label: HumanizeKey(prop.Name),
                        Kind: kind,
                        DefaultValue: val));
                    defaults[prop.Name] = val;
                }
            }

            string defaultsJson = SerializeRawMapToJson(defaults, indented: false);
            lock (_gate)
            {
                _defaults = defaults;
                _schema = new ModSettingsSchema(ModId, title, fields, defaultsJson);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _log?.Invoke("WARN", ModId, $"Failed to parse settings schema '{schemaPath}': {ex.Message}");
        }
    }

    private static bool LooksLikeFlatSchemaMap(JsonElement root)
    {
        foreach (JsonProperty prop in root.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.Object &&
                (prop.Value.TryGetProperty("type", out _) || prop.Value.TryGetProperty("default", out _)))
            {
                return true;
            }
        }

        return false;
    }

    private static void ParseSchemaObjectEntries(
        JsonElement container,
        string? category,
        string? keyPrefix,
        List<ModSettingField> fields,
        Dictionary<string, object?> defaults,
        bool skipRootMetadata = false)
    {
        foreach (JsonProperty prop in container.EnumerateObject())
        {
            if (skipRootMetadata &&
                string.IsNullOrEmpty(keyPrefix) &&
                (prop.Name.Equals("version", StringComparison.OrdinalIgnoreCase) ||
                 prop.Name.Equals("title", StringComparison.OrdinalIgnoreCase) ||
                 prop.Name.Equals("renamed", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (prop.Value.ValueKind != JsonValueKind.Object)
            {
                object? scalarVal = JsonElementToRawObject(prop.Value);
                string scalarKey = string.IsNullOrEmpty(keyPrefix) ? prop.Name : $"{keyPrefix}.{prop.Name}";
                fields.Add(new ModSettingField(scalarKey, HumanizeKey(prop.Name), InferKindFromJsonElement(prop.Value), scalarVal, Category: category));
                defaults[scalarKey] = scalarVal;
                continue;
            }

            string typeStr = GetOptString(prop.Value, "type") ?? string.Empty;
            if (string.Equals(typeStr, "group", StringComparison.OrdinalIgnoreCase))
            {
                string groupLabel = GetOptString(prop.Value, "label") ?? HumanizeKey(prop.Name);
                JsonElement childSettings = prop.Value.TryGetProperty("settings", out JsonElement s) && s.ValueKind == JsonValueKind.Object
                    ? s
                    : prop.Value.TryGetProperty("children", out JsonElement c) && c.ValueKind == JsonValueKind.Object
                        ? c
                        : default;
                if (childSettings.ValueKind == JsonValueKind.Object)
                {
                    string nextPrefix = string.IsNullOrEmpty(keyPrefix) ? prop.Name : $"{keyPrefix}.{prop.Name}";
                    ParseSchemaObjectEntries(childSettings, groupLabel, nextPrefix, fields, defaults);
                }

                continue;
            }

            string fullKey = string.IsNullOrEmpty(keyPrefix) ? prop.Name : $"{keyPrefix}.{prop.Name}";
            ModSettingField field = ParseSchemaField(fullKey, prop.Value, category);
            fields.Add(field);
            defaults[fullKey] = field.DefaultValue;
        }
    }

    private static ModSettingField ParseSchemaField(string key, JsonElement obj, string? inheritedCategory)
    {
        string typeStr = GetOptString(obj, "type") ?? string.Empty;
        string label = GetOptString(obj, "label") ?? HumanizeKey(key);
        string? desc = GetOptString(obj, "description");
        string? category = GetOptString(obj, "category") ?? inheritedCategory;
        string? unit = GetOptString(obj, "unit");
        string? format = GetOptString(obj, "format");
        string? applies = GetOptString(obj, "applies");
        double? min = GetOptDouble(obj, "min");
        double? max = GetOptDouble(obj, "max");
        double? step = GetOptDouble(obj, "step");

        object? defaultVal = obj.TryGetProperty("default", out JsonElement defEl)
            ? JsonElementToRawObject(defEl)
            : null;

        List<string>? choices = null;
        List<string>? choiceLabels = null;
        JsonElement optsEl = default;
        if (obj.TryGetProperty("options", out JsonElement optArr) && optArr.ValueKind == JsonValueKind.Array)
        {
            optsEl = optArr;
        }
        else if (obj.TryGetProperty("choices", out JsonElement chArr) && chArr.ValueKind == JsonValueKind.Array)
        {
            optsEl = chArr;
        }

        if (optsEl.ValueKind == JsonValueKind.Array)
        {
            choices = [];
            choiceLabels = [];
            foreach (JsonElement item in optsEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    string v = item.GetString() ?? string.Empty;
                    choices.Add(v);
                    choiceLabels.Add(v);
                }
                else if (item.ValueKind == JsonValueKind.Object)
                {
                    string v = GetOptString(item, "value") ?? string.Empty;
                    string l = GetOptString(item, "label") ?? v;
                    choices.Add(v);
                    choiceLabels.Add(l);
                }
            }
        }

        Dictionary<string, object?>? whenMap = null;
        if (obj.TryGetProperty("when", out JsonElement whenEl) && whenEl.ValueKind == JsonValueKind.Object)
        {
            whenMap = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonProperty wp in whenEl.EnumerateObject())
            {
                whenMap[wp.Name] = JsonElementToRawObject(wp.Value);
            }
        }

        ModSettingKind kind = MapSettingKind(typeStr, defaultVal, min, max, step, choices);
        return new ModSettingField(
            Key: key,
            Label: label,
            Kind: kind,
            DefaultValue: defaultVal,
            Description: desc,
            Min: min,
            Max: max,
            Step: step,
            Choices: choices,
            Category: category,
            ChoiceLabels: choiceLabels,
            Unit: unit,
            Format: format,
            When: whenMap,
            Applies: applies);
    }

    private static ModSettingKind MapSettingKind(
        string typeStr,
        object? defaultVal,
        double? min,
        double? max,
        double? step,
        List<string>? choices)
    {
        switch (typeStr.Trim().ToLowerInvariant())
        {
            case "bool":
            case "boolean":
                return ModSettingKind.Bool;
            case "int":
            case "integer":
                return ModSettingKind.Int;
            case "float":
            case "double":
                return ModSettingKind.Float;
            case "number":
                bool hasFractional = (defaultVal is double d && Math.Abs(d - Math.Truncate(d)) > 1e-9)
                    || (min is double mn && Math.Abs(mn - Math.Truncate(mn)) > 1e-9)
                    || (max is double mx && Math.Abs(mx - Math.Truncate(mx)) > 1e-9)
                    || (step is double st && Math.Abs(st - Math.Truncate(st)) > 1e-9);
                return hasFractional ? ModSettingKind.Float : ModSettingKind.Int;
            case "string":
            case "text":
                return choices is { Count: > 0 } ? ModSettingKind.Choice : ModSettingKind.String;
            case "choice":
            case "enum":
            case "select":
                return ModSettingKind.Choice;
            case "choices":
            case "multichoice":
            case "multiselect":
                return ModSettingKind.MultiChoice;
            case "range":
                return ModSettingKind.Range;
            default:
                if (defaultVal is bool) return ModSettingKind.Bool;
                if (defaultVal is int or long) return ModSettingKind.Int;
                if (defaultVal is float or double) return ModSettingKind.Float;
                if (defaultVal is string) return choices is { Count: > 0 } ? ModSettingKind.Choice : ModSettingKind.String;
                return ModSettingKind.Json;
        }
    }

    private bool TryInferSchemaFromTypeLocked<T>() where T : new() =>
        TryInferSchemaFromTypeLocked(typeof(T), new T());

    private bool TryInferSchemaFromTypeLocked(Type settingsType, object? sample)
    {
        // IMPORTANT: Extract pure string/primitive ModSettingField records without retaining ANY Type/PropertyInfo references
        // so collectible AssemblyLoadContext unloading is never pinned!
        if (sample is null)
        {
            try
            {
                sample = Activator.CreateInstance(settingsType);
            }
            catch
            {
                return false;
            }
        }

        if (sample is null)
        {
            return false;
        }

        var fields = new List<ModSettingField>();
        var defaults = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        foreach (PropertyInfo prop in settingsType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!prop.CanRead || !prop.CanWrite || prop.GetIndexParameters().Length > 0)
            {
                continue;
            }

            if (prop.GetCustomAttribute<JsonIgnoreAttribute>() is { Condition: JsonIgnoreCondition.Always })
            {
                continue;
            }

            string key = prop.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name
                ?? ToCamelCase(prop.Name);
            Type pt = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
            object? val = prop.GetValue(sample);

            ModSettingKind kind;
            string[]? choices = null;
            object? normalizedDefault;

            if (pt == typeof(bool))
            {
                kind = ModSettingKind.Bool;
                normalizedDefault = val is bool b && b;
            }
            else if (pt == typeof(int) || pt == typeof(long) || pt == typeof(short) || pt == typeof(byte) || pt == typeof(uint))
            {
                kind = ModSettingKind.Int;
                normalizedDefault = val is not null ? Convert.ToInt64(val, CultureInfo.InvariantCulture) : 0L;
            }
            else if (pt == typeof(float) || pt == typeof(double) || pt == typeof(decimal))
            {
                kind = ModSettingKind.Float;
                normalizedDefault = val is not null ? Convert.ToDouble(val, CultureInfo.InvariantCulture) : 0.0;
            }
            else if (pt == typeof(string))
            {
                kind = ModSettingKind.String;
                normalizedDefault = val as string ?? string.Empty;
            }
            else if (pt.IsEnum)
            {
                kind = ModSettingKind.Choice;
                choices = Enum.GetNames(pt);
                normalizedDefault = val?.ToString() ?? (choices.Length > 0 ? choices[0] : string.Empty);
            }
            else
            {
                kind = ModSettingKind.Json;
                normalizedDefault = val is null ? null : CollectibleJsonCodec.Serialize(val, pt);
            }

            fields.Add(new ModSettingField(
                Key: key,
                Label: HumanizeKey(prop.Name),
                Kind: kind,
                DefaultValue: normalizedDefault,
                Choices: choices,
                ChoiceLabels: choices));
            defaults[key] = normalizedDefault;
        }

        if (fields.Count > 0)
        {
            _defaults = defaults;
            _schema = new ModSettingsSchema(ModId, ModId, fields, SerializeRawMapToJson(defaults, indented: false));
            return true;
        }

        return false;
    }

    private void LoadUserOverridesFromDisk()
    {
        if (!File.Exists(UserSettingsPath))
        {
            return;
        }

        try
        {
            string json = File.ReadAllText(UserSettingsPath);
            Dictionary<string, object?> loaded = ParseRawObjectMap(json);
            lock (_gate)
            {
                _userOverrides = loaded;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _log?.Invoke("WARN", ModId, $"Failed to read user settings '{UserSettingsPath}': {ex.Message}");
        }
    }

    private static Dictionary<string, object?> ParseRawObjectMap(string json)
    {
        var map = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        using JsonDocument doc = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip,
        });
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            return map;
        }

        foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
        {
            map[prop.Name] = JsonElementToRawObject(prop.Value);
        }

        return map;
    }

    private static object? JsonElementToRawObject(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.String => el.GetString(),
        JsonValueKind.Number => el.TryGetInt64(out long l) ? l : el.GetDouble(),
        JsonValueKind.Array => el.EnumerateArray().Select(JsonElementToRawObject).ToList(),
        JsonValueKind.Object => el.EnumerateObject().ToDictionary(p => p.Name, p => JsonElementToRawObject(p.Value), StringComparer.OrdinalIgnoreCase),
        _ => null,
    };

    private static object? NormalizeRawValue(object? value) => value switch
    {
        null => null,
        JsonElement el => JsonElementToRawObject(el),
        bool or string or int or long or float or double or decimal => value,
        IEnumerable<string> strs => strs.ToList(),
        IEnumerable enumerable when value is not string => enumerable.Cast<object?>().Select(NormalizeRawValue).ToList(),
        _ => value.ToString(),
    };

    private static ModSettingKind InferKindFromJsonElement(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.True or JsonValueKind.False => ModSettingKind.Bool,
        JsonValueKind.Number => el.TryGetInt64(out _) ? ModSettingKind.Int : ModSettingKind.Float,
        JsonValueKind.String => ModSettingKind.String,
        _ => ModSettingKind.Json,
    };

    private static string SerializeRawMapToJson(IReadOnlyDictionary<string, object?> map, bool indented)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = indented }))
        {
            WriteRawObject(writer, map);
        }

        return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
    }

    private static void WriteRawObject(Utf8JsonWriter writer, IReadOnlyDictionary<string, object?> map)
    {
        writer.WriteStartObject();
        foreach (KeyValuePair<string, object?> kv in map)
        {
            writer.WritePropertyName(kv.Key);
            WriteRawValue(writer, kv.Value);
        }

        writer.WriteEndObject();
    }

    private static void WriteRawValue(Utf8JsonWriter writer, object? val)
    {
        switch (val)
        {
            case null:
                writer.WriteNullValue();
                break;
            case bool b:
                writer.WriteBooleanValue(b);
                break;
            case int i:
                writer.WriteNumberValue(i);
                break;
            case long l:
                writer.WriteNumberValue(l);
                break;
            case float f:
                writer.WriteNumberValue(f);
                break;
            case double d:
                writer.WriteNumberValue(d);
                break;
            case decimal dec:
                writer.WriteNumberValue(dec);
                break;
            case string s:
                writer.WriteStringValue(s);
                break;
            case JsonElement je:
                je.WriteTo(writer);
                break;
            case IReadOnlyDictionary<string, object?> nestedMap:
                WriteRawObject(writer, nestedMap);
                break;
            case IDictionary dict:
                writer.WriteStartObject();
                foreach (DictionaryEntry entry in dict)
                {
                    writer.WritePropertyName(Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty);
                    WriteRawValue(writer, entry.Value);
                }

                writer.WriteEndObject();
                break;
            case IEnumerable seq:
                writer.WriteStartArray();
                foreach (object? item in seq)
                {
                    WriteRawValue(writer, item);
                }

                writer.WriteEndArray();
                break;
            default:
                writer.WriteStringValue(Convert.ToString(val, CultureInfo.InvariantCulture) ?? string.Empty);
                break;
        }
    }

    private static void WriteAtomicFile(string path, string content)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tmpPath = $"{path}.tmp.{Guid.NewGuid():N}";
        File.WriteAllText(tmpPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(tmpPath, path, overwrite: true);
    }

    private static string? GetOptString(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static double? GetOptDouble(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.Number ? el.GetDouble() : null;

    private static string HumanizeKey(string key)
    {
        string leaf = key.Contains('.') ? key[(key.LastIndexOf('.') + 1)..] : key;
        if (string.IsNullOrEmpty(leaf))
        {
            return key;
        }

        var sb = new StringBuilder(leaf.Length + 6);
        for (int i = 0; i < leaf.Length; i++)
        {
            char c = leaf[i];
            if (c is '_' or '-')
            {
                sb.Append(' ');
                continue;
            }

            if (i == 0)
            {
                sb.Append(char.ToUpperInvariant(c));
            }
            else if (char.IsUpper(c) && !char.IsUpper(leaf[i - 1]) && leaf[i - 1] != ' ')
            {
                sb.Append(' ').Append(c);
            }
            else
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    private static string ToCamelCase(string name)
    {
        if (string.IsNullOrEmpty(name) || !char.IsUpper(name[0]))
        {
            return name;
        }

        return char.ToLowerInvariant(name[0]) + name[1..];
    }

    /// <summary>
    /// Renders a generic Dear ImGui "Mod Settings" tab for all mods with schemas/settings in <paramref name="registry"/>.
    /// </summary>
    internal static void DrawModSettingsImGuiTab(IOverlayDraw ui, IModRegistryService registry)
    {
        IReadOnlyList<ModInfo> mods = registry.GetLoadedMods();
        ui.TextDisabled(LeceText.IsZh
            ? $"LECE 模组设置（已加载 {mods.Count} 个模组）"
            : $"LECE Mod Settings ({mods.Count} loaded mod(s))");
        ui.Separator();

        bool drewAny = false;
        foreach (ModInfo mod in mods)
        {
            IModSettingsService? svc = registry.GetModSettings(mod.Id);
            if (svc?.Schema is not { Fields.Count: > 0 } schema)
            {
                continue;
            }

            drewAny = true;
            ui.PushId(mod.Id);
            if (ui.BeginCollapsingHeader($"{mod.DisplayNameOrName} v{mod.Version}##hdr", OverlayTreeNodeFlags.DefaultOpen))
            {
                IReadOnlyDictionary<string, object?> raw = svc.GetRawValues();
                foreach (ModSettingField field in schema.Fields)
                {
                    if (!EvaluateWhenCondition(field.When, raw))
                    {
                        continue;
                    }

                    ui.PushId(field.Key);
                    raw.TryGetValue(field.Key, out object? cur);
                    DrawSettingFieldWidget(ui, svc, field, cur);
                    if (!string.IsNullOrWhiteSpace(field.Description))
                    {
                        ui.BeginItemTooltip();
                        ui.TextWrapped(field.Description);
                        ui.EndTooltip();
                    }

                    ui.PopId();
                }

                ui.Spacing();
                if (ui.SmallButton(LeceText.T("Reset to Defaults", "恢复默认")))
                {
                    svc.Reset();
                }
            }

            ui.EndCollapsingHeader();
            ui.PopId();
        }

        if (!drewAny)
        {
            ui.TextDisabled(LeceText.T("No loaded mods currently expose editable settings.", "当前没有已加载的模组提供可编辑设置。"));
        }
    }

    private static bool EvaluateWhenCondition(IReadOnlyDictionary<string, object?>? when, IReadOnlyDictionary<string, object?> currentValues)
    {
        if (when is null || when.Count == 0)
        {
            return true;
        }

        foreach (KeyValuePair<string, object?> req in when)
        {
            if (!currentValues.TryGetValue(req.Key, out object? actual))
            {
                return false;
            }

            if (!Equals(actual?.ToString(), req.Value?.ToString()))
            {
                return false;
            }
        }

        return true;
    }

    private static void DrawSettingFieldWidget(IOverlayDraw ui, IModSettingsService svc, ModSettingField field, object? currentValue)
    {
        string label = string.IsNullOrWhiteSpace(field.Unit)
            ? field.Label
            : $"{field.Label} ({field.Unit})";

        switch (field.Kind)
        {
            case ModSettingKind.Bool:
            {
                bool val = currentValue is bool b ? b : (field.DefaultValue is bool db && db);
                if (ui.Checkbox(label, ref val))
                {
                    svc.SetRawValue(field.Key, val);
                }

                break;
            }

            case ModSettingKind.Int:
            {
                int val = currentValue is not null ? Convert.ToInt32(currentValue, CultureInfo.InvariantCulture) : 0;
                bool changed = field.Min.HasValue && field.Max.HasValue
                    ? ui.SliderInt(label, ref val, (int)field.Min.Value, (int)field.Max.Value)
                    : ui.InputInt(label, ref val, field.Step.HasValue ? Math.Max(1, (int)field.Step.Value) : 1);
                if (changed)
                {
                    svc.SetRawValue(field.Key, val);
                }

                break;
            }

            case ModSettingKind.Float:
            {
                float val = currentValue is not null ? Convert.ToSingle(currentValue, CultureInfo.InvariantCulture) : 0f;
                float min = field.Min.HasValue ? (float)field.Min.Value : 0f;
                float max = field.Max.HasValue ? (float)field.Max.Value : Math.Max(100f, val * 2f + 1f);
                if (ui.SliderFloat(label, ref val, min, max))
                {
                    svc.SetRawValue(field.Key, val);
                }

                break;
            }

            case ModSettingKind.Choice when field.Choices is { Count: > 0 }:
            {
                string currentStr = currentValue?.ToString() ?? field.DefaultValue?.ToString() ?? field.Choices[0];
                int idx = 0;
                for (int i = 0; i < field.Choices.Count; i++)
                {
                    if (string.Equals(field.Choices[i], currentStr, StringComparison.OrdinalIgnoreCase))
                    {
                        idx = i;
                        break;
                    }
                }

                IReadOnlyList<string> labels = field.ChoiceLabels is { Count: > 0 } cl && cl.Count == field.Choices.Count
                    ? cl
                    : field.Choices;
                if (ui.Combo(label, ref idx, labels) && idx >= 0 && idx < field.Choices.Count)
                {
                    svc.SetRawValue(field.Key, field.Choices[idx]);
                }

                break;
            }

            case ModSettingKind.MultiChoice when field.Choices is { Count: > 0 }:
            {
                var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (currentValue is IEnumerable seq && currentValue is not string)
                {
                    foreach (object? item in seq)
                    {
                        if (item?.ToString() is { Length: > 0 } s)
                        {
                            selected.Add(s);
                        }
                    }
                }

                ui.Text(label);
                ui.Indent(12f);
                bool modified = false;
                for (int i = 0; i < field.Choices.Count; i++)
                {
                    string choiceVal = field.Choices[i];
                    string choiceLabel = field.ChoiceLabels is { Count: > 0 } cl && i < cl.Count ? cl[i] : choiceVal;
                    bool isSel = selected.Contains(choiceVal);
                    if (ui.Checkbox(choiceLabel, ref isSel))
                    {
                        if (isSel) selected.Add(choiceVal);
                        else selected.Remove(choiceVal);
                        modified = true;
                    }
                }

                ui.Unindent(12f);
                if (modified)
                {
                    svc.SetRawValue(field.Key, field.Choices.Where(selected.Contains).ToList());
                }

                break;
            }

            default:
            {
                string val = currentValue?.ToString() ?? string.Empty;
                OverlayInputTextResult res = ui.InputText(label, ref val, maxLength: 4096);
                if (res.Changed || res.Submitted)
                {
                    svc.SetRawValue(field.Key, val);
                }

                break;
            }
        }
    }
}

/// <summary>
/// Host implementation of <see cref="IServiceRegistry"/> for typed and ALC-safe JSON mod-to-mod IPC.
/// </summary>
public sealed class ServiceRegistry : IServiceRegistry
{
    private sealed record TypedEntry(long Token, Type ContractType, string? Name, string OwnerModId, object Instance);
    private sealed record JsonContractEntry(long Token, string ContractName, string OwnerModId, Func<string, string?> Handler);

    private readonly Dictionary<(Type ContractType, string Name), TypedEntry> _typed = [];
    private readonly Dictionary<string, JsonContractEntry> _jsonContracts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();
    private long _nextToken;

    /// <inheritdoc/>
    public IDisposable Register<TService>(TService instance, string? name = null) where TService : class =>
        RegisterForMod("host", instance, name);

    internal IDisposable RegisterForMod<TService>(string ownerModId, TService instance, string? name = null) where TService : class
    {
        ArgumentNullException.ThrowIfNull(instance);
        string normalizedName = name?.Trim() ?? string.Empty;
        var key = (typeof(TService), normalizedName);
        long token = Interlocked.Increment(ref _nextToken);
        var entry = new TypedEntry(token, typeof(TService), string.IsNullOrEmpty(normalizedName) ? null : normalizedName, ownerModId, instance);

        lock (_gate)
        {
            _typed[key] = entry;
        }

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                if (_typed.TryGetValue(key, out TypedEntry? existing) && existing.Token == token)
                {
                    _typed.Remove(key);
                }
            }
        });
    }

    /// <inheritdoc/>
    public bool TryGet<TService>([NotNullWhen(true)] out TService? service, string? name = null) where TService : class
    {
        string normalizedName = name?.Trim() ?? string.Empty;
        lock (_gate)
        {
            if (_typed.TryGetValue((typeof(TService), normalizedName), out TypedEntry? entry) && entry.Instance is TService matched)
            {
                service = matched;
                return true;
            }
        }

        service = null;
        return false;
    }

    /// <inheritdoc/>
    public TService GetRequired<TService>(string? name = null) where TService : class
    {
        if (TryGet(out TService? service, name))
        {
            return service;
        }

        string qualifier = string.IsNullOrWhiteSpace(name) ? string.Empty : $" (name='{name}')";
        throw new KeyNotFoundException($"Service '{typeof(TService).FullName}'{qualifier} is not registered.");
    }

    /// <inheritdoc/>
    public IDisposable RegisterJsonContract(string contractName, Func<string, string?> handler) =>
        RegisterJsonContractForMod("host", contractName, handler);

    internal IDisposable RegisterJsonContractForMod(string ownerModId, string contractName, Func<string, string?> handler)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contractName);
        ArgumentNullException.ThrowIfNull(handler);
        string key = contractName.Trim();
        long token = Interlocked.Increment(ref _nextToken);
        var entry = new JsonContractEntry(token, key, ownerModId, handler);

        lock (_gate)
        {
            _jsonContracts[key] = entry;
        }

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                if (_jsonContracts.TryGetValue(key, out JsonContractEntry? existing) && existing.Token == token)
                {
                    _jsonContracts.Remove(key);
                }
            }
        });
    }

    /// <inheritdoc/>
    public bool TryInvokeContract<TRequest, TResponse>(string contractName, TRequest request, [MaybeNullWhen(false)] out TResponse response)
    {
        response = default;
        if (string.IsNullOrWhiteSpace(contractName))
        {
            return false;
        }

        Func<string, string?>? handler;
        lock (_gate)
        {
            handler = _jsonContracts.TryGetValue(contractName.Trim(), out JsonContractEntry? entry) ? entry.Handler : null;
        }

        if (handler is null)
        {
            return false;
        }

        string reqJson = CollectibleJsonCodec.Serialize(request, request?.GetType() ?? typeof(TRequest));
        string? respJson = handler(reqJson);
        if (respJson is null)
        {
            return false;
        }

        TResponse? parsed = CollectibleJsonCodec.Deserialize<TResponse>(respJson);
        if (parsed is null)
        {
            return false;
        }

        response = parsed;
        return true;
    }

    /// <inheritdoc/>
    public IReadOnlyList<ServiceRegistrationInfo> GetRegisteredServices()
    {
        lock (_gate)
        {
            var list = new List<ServiceRegistrationInfo>(_typed.Count + _jsonContracts.Count);
            foreach (TypedEntry t in _typed.Values)
            {
                list.Add(new ServiceRegistrationInfo(t.ContractType.FullName ?? t.ContractType.Name, t.Name, t.OwnerModId));
            }

            foreach (JsonContractEntry j in _jsonContracts.Values)
            {
                list.Add(new ServiceRegistrationInfo($"json:{j.ContractName}", null, j.OwnerModId));
            }

            return list;
        }
    }
}

/// <summary>
/// Host implementation of <see cref="IModEventBus"/> with direct zero-copy delivery for shared types
/// and automatic <see cref="CollectibleJsonCodec"/> envelope serialization fallback across collectible ALC boundaries.
/// </summary>
public sealed class ModEventBus : IModEventBus
{
    private sealed record SubscriberEntry(long Token, string Topic, Action<object?, Func<string>> Deliver);

    private const int MaxPublishDepth = 16;

    [ThreadStatic]
    private static int _publishDepth;

    private readonly Dictionary<string, List<SubscriberEntry>> _subscribers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();
    private long _nextToken;

    /// <inheritdoc/>
    public void Publish<T>(T payload, string? topic = null)
    {
        if (_publishDepth >= MaxPublishDepth)
        {
            System.Diagnostics.Trace.TraceWarning(
                $"[ModEventBus] Recursion depth limit ({MaxPublishDepth}) reached publishing topic " +
                $"'{topic ?? typeof(T).FullName}'; dropping re-entrant publish.");
            return;
        }

        string resolvedTopic = ResolveTopic<T>(topic);
        SubscriberEntry[] snapshot = GetSubscribers(resolvedTopic);
        if (snapshot.Length == 0)
        {
            return;
        }

        string? cachedJson = null;
        string GetJson() => cachedJson ??= CollectibleJsonCodec.Serialize(payload, payload?.GetType() ?? typeof(T));

        _publishDepth++;
        try
        {
            foreach (SubscriberEntry sub in snapshot)
            {
                try
                {
                    sub.Deliver(payload, GetJson);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Trace.TraceError(
                        $"[ModEventBus] Subscriber for topic '{resolvedTopic}' threw {ex.GetType().Name}: " +
                        $"{ex.Message}");
                }
            }
        }
        finally
        {
            _publishDepth--;
        }
    }

    /// <inheritdoc/>
    public IDisposable Subscribe<T>(Action<T> handler, string? topic = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        string resolvedTopic = ResolveTopic<T>(topic);
        return AddSubscriber(resolvedTopic, (rawObj, getJson) =>
        {
            if (rawObj is T direct)
            {
                handler(direct);
                return;
            }

            if (rawObj is null && default(T) is null)
            {
                handler(default!);
                return;
            }

            string json = getJson();
            T? deserialized = CollectibleJsonCodec.Deserialize<T>(json);
            if (deserialized is not null || default(T) is null)
            {
                handler(deserialized!);
            }
        });
    }

    /// <inheritdoc/>
    public void PublishJson(string topic, string payloadJson)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);
        ArgumentNullException.ThrowIfNull(payloadJson);
        if (_publishDepth >= MaxPublishDepth)
        {
            System.Diagnostics.Trace.TraceWarning(
                $"[ModEventBus] Recursion depth limit ({MaxPublishDepth}) reached publishing JSON topic " +
                $"'{topic}'; dropping re-entrant publish.");
            return;
        }

        string resolvedTopic = topic.Trim();
        SubscriberEntry[] snapshot = GetSubscribers(resolvedTopic);
        _publishDepth++;
        try
        {
            foreach (SubscriberEntry sub in snapshot)
            {
                try
                {
                    sub.Deliver(null, () => payloadJson);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Trace.TraceError(
                        $"[ModEventBus] JSON subscriber for topic '{resolvedTopic}' threw {ex.GetType().Name}: " +
                        $"{ex.Message}");
                }
            }
        }
        finally
        {
            _publishDepth--;
        }
    }

    /// <inheritdoc/>
    public IDisposable SubscribeJson(string topic, Action<string> handler)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);
        ArgumentNullException.ThrowIfNull(handler);
        return AddSubscriber(topic.Trim(), (_, getJson) => handler(getJson()));
    }

    private ActionDisposable AddSubscriber(string topic, Action<object?, Func<string>> deliver)
    {
        long token = Interlocked.Increment(ref _nextToken);
        var entry = new SubscriberEntry(token, topic, deliver);
        lock (_gate)
        {
            if (!_subscribers.TryGetValue(topic, out List<SubscriberEntry>? list))
            {
                list = [];
                _subscribers[topic] = list;
            }

            list.Add(entry);
        }

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                if (_subscribers.TryGetValue(topic, out List<SubscriberEntry>? list))
                {
                    list.RemoveAll(e => e.Token == token);
                    if (list.Count == 0)
                    {
                        _subscribers.Remove(topic);
                    }
                }
            }
        });
    }

    private SubscriberEntry[] GetSubscribers(string topic)
    {
        lock (_gate)
        {
            return _subscribers.TryGetValue(topic, out List<SubscriberEntry>? list) && list.Count > 0
                ? [.. list]
                : [];
        }
    }

    private static string ResolveTopic<T>(string? topic) =>
        !string.IsNullOrWhiteSpace(topic)
            ? topic.Trim()
            : typeof(T).FullName ?? typeof(T).Name;
}

/// <summary>
/// ALC-safe serialized reload state bag implementing <see cref="IModReloadState"/>.
/// Stores all values as UTF-8 JSON strings via <see cref="CollectibleJsonCodec"/> so hot reloads never pin ALCs.
/// </summary>
public sealed class ModReloadStateBag : IModReloadState
{
    private readonly Dictionary<string, string> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();

    /// <inheritdoc/>
    public IReadOnlyCollection<string> Keys
    {
        get { lock (_gate) { return [.. _entries.Keys]; } }
    }

    /// <inheritdoc/>
    public void Set<T>(string key, T value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        string json = CollectibleJsonCodec.Serialize(value, value?.GetType() ?? typeof(T));
        lock (_gate)
        {
            _entries[key.Trim()] = json;
        }
    }

    /// <inheritdoc/>
    public bool TryGet<T>(string key, [MaybeNullWhen(false)] out T value)
    {
        value = default;
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        string? json;
        lock (_gate)
        {
            if (!_entries.TryGetValue(key.Trim(), out json))
            {
                return false;
            }
        }

        try
        {
            T? parsed = CollectibleJsonCodec.Deserialize<T>(json);
            if (parsed is null && default(T) is not null)
            {
                return false;
            }

            value = parsed!;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <inheritdoc/>
    public bool Remove(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        lock (_gate)
        {
            return _entries.Remove(key.Trim());
        }
    }

    /// <inheritdoc/>
    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
        }
    }
}

/// <summary>
/// Host implementation of <see cref="IModRegistryService"/> backed by <see cref="ClientModLoader"/>.
/// </summary>
public sealed class ModRegistryService : IModRegistryService
{
    private readonly ClientModLoader _loader;

    /// <inheritdoc/>
    public event Action<ModInfo>? ModLoaded;

    /// <inheritdoc/>
    public event Action<string>? ModUnloaded;

    /// <inheritdoc/>
    public event Action<string, Exception, bool>? ModFaulted;

    /// <summary>Creates a new <see cref="ModRegistryService"/> backed by <paramref name="loader"/>.</summary>
    public ModRegistryService(ClientModLoader loader)
    {
        _loader = loader ?? throw new ArgumentNullException(nameof(loader));
        _loader.ModLoaded += mod => ModLoaded?.Invoke(mod.ToModInfo());
        _loader.ModUnloaded += res => ModUnloaded?.Invoke(res.ModId);
        _loader.ModFaulted += (id, ex, disabled) => ModFaulted?.Invoke(id, ex, disabled);
    }

    /// <inheritdoc/>
    public IReadOnlyList<ModInfo> GetLoadedMods() =>
        [.. _loader.LoadedMods.Select(m => m.ToModInfo())];

    /// <inheritdoc/>
    public ModInfo? GetMod(string modId) =>
        string.IsNullOrWhiteSpace(modId) ? null : _loader.GetMod(modId.Trim())?.ToModInfo();

    /// <inheritdoc/>
    public bool IsModLoaded(string modId) =>
        !string.IsNullOrWhiteSpace(modId) && _loader.GetMod(modId.Trim()) is { IsDisabled: false };

    /// <inheritdoc/>
    public IModSettingsService? GetModSettings(string modId) =>
        string.IsNullOrWhiteSpace(modId) ? null : _loader.GetMod(modId.Trim())?.SettingsService;

    /// <inheritdoc/>
    public async Task<bool> ReloadModAsync(string modId)
    {
        if (string.IsNullOrWhiteSpace(modId) || _loader.GetMod(modId.Trim()) is null)
        {
            return false;
        }

        await _loader.ReloadModAsync(modId.Trim()).ConfigureAwait(false);
        return true;
    }
}
