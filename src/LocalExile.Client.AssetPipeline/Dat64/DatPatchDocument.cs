using LocalExile.Client.AssetPipeline.Skills;
using System.Globalization;
using System.Text;
using LocalExile.Client.Sdk.Engine;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LocalExile.Client.AssetPipeline.Dat64;

/// <summary>
/// Declarative <c>.datpatch.json</c> document allowing a mod to compose append-only registry entries,
/// safe in-place stock row edits, and 30-slot dead-stat allocations with Route A <c>StatDescriptions</c> overlays.
/// </summary>
public sealed record DatPatchDocument
{
    public const int CurrentSchemaVersion = 1;

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Schema version of this <c>.datpatch.json</c> file (currently <c>1</c>).</summary>
    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    /// <summary>Unique mod identifier owning this patch document.</summary>
    public required string ModId { get; init; }

    /// <summary>Optional mod IDs that should be merged before this mod (deterministic topological sort).</summary>
    public IReadOnlyList<string> Depends { get; init; } = [];

    /// <summary>Native action aliases registered by the client host at mod load.</summary>
    [JsonPropertyName("actionAliases")]
    public IReadOnlyList<ActionAliasDeclaration> ActionAliases { get; init; } = [];

    /// <summary>Per-table patch operations keyed by <c>.datc64</c> table name (e.g. <c>BaseItemTypes</c>, <c>CurrencyItems</c>, <c>Mods</c>).</summary>
    public IReadOnlyDictionary<string, DatTablePatch> Tables { get; init; } =
        new Dictionary<string, DatTablePatch>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Custom tooltip stat allocations carved out of the 30 live-verified dead <c>Stats.datc64</c> stock rows
    /// (keeping stock <c>Stats[row].Id</c> intact for <c>LocalExile</c>'s <c>Stat.Checksum</c> and emitting Route A
    /// <c>Metadata/StatDescriptions/&lt;mod&gt;_custom_stats.txt</c> overlays).
    /// </summary>
    public IReadOnlyList<DeadStatAllocationSpec> AllocateDeadStat { get; init; } = [];

    /// <summary>
    /// Standalone single- or multi-stat <c>Metadata/StatDescriptions/*.txt</c> blocks (e.g. <c>\t2 &lt;stat1&gt; &lt;stat2&gt;</c>
    /// min/max damage ranges) referencing allocated dead stats via <c>$ref:Stats:&lt;key&gt;</c> or stock <c>Stats.Id</c> names.
    /// </summary>
    public IReadOnlyList<MultiStatDescriptionSpec> StatDescriptions { get; init; } = [];

    /// <summary>
    /// New NPC voice lines, expanded at merge time into <c>NPCTextAudio</c> append entries (see <see cref="VoiceLineSpec"/>).
    /// </summary>
    public IReadOnlyList<VoiceLineSpec> VoiceLines { get; init; } = [];

    public IReadOnlyList<SkillGemSpec> SkillGems { get; init; } = [];
    public IReadOnlyList<SupportGemSpec> SupportGems { get; init; } = [];
    public IReadOnlyList<ActiveSkillSpec> ActiveSkills { get; init; } = [];
    public IReadOnlyList<CustomBuffSpec> CustomBuffs { get; init; } = [];
    public IReadOnlyList<CustomProjectileSpec> CustomProjectiles { get; init; } = [];
    public IReadOnlyList<SkillStatFilterSpec> StatFilterOverrides { get; init; } = [];

    /// <summary>
    /// Declarative native specialty stash tab slot requests across one or more mods, expanded deterministically
    /// by <see cref="StashTabLayoutPlanner.ExpandAll"/> into collision-free <c>*StashTabLayout</c> append entries
    /// (avoiding hardcoded <c>XOffset</c>/<c>YOffset</c>/<c>FirstSlotIndex</c> values).
    /// </summary>
    public IReadOnlyList<StashTabSlotSpec> StashSlots { get; init; } = [];

    public static DatPatchDocument Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new InvalidDataException(".datpatch.json is empty.");
        }

        using JsonDocument input = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            AllowTrailingCommas = ReadOptions.AllowTrailingCommas,
            CommentHandling = ReadOptions.ReadCommentHandling,
        });
        ValidateNodeJson(input.RootElement);
        DatPatchDocument doc = input.RootElement.Deserialize<DatPatchDocument>(ReadOptions)
            ?? throw new InvalidDataException("Failed to deserialize .datpatch.json: root JSON evaluated to null.");
        ValidateStructure(doc);
        return doc;
    }

    private static void ValidateNodeJson(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        try
        {
            // Version 1 legacy-only patches retain the previous JSON duplicate semantics.
            foreach (JsonProperty property in root.EnumerateObject())
            {
                if (!property.Name.Equals("tables", StringComparison.OrdinalIgnoreCase) ||
                    property.Value.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                bool hasNodeTable = false;
                foreach (JsonProperty table in property.Value.EnumerateObject())
                {
                    if (!Dat64SchemaRegistry.IsOfflineOnlyTable(table.Name))
                    {
                        continue;
                    }

                    hasNodeTable = true;
                    // The deserializer drops unknown members, so a misspelled operation would be a silent no-op.
                    if (table.Value.ValueKind == JsonValueKind.Object && table.Value.EnumerateObject().Any(op =>
                            !op.Name.Equals("append", StringComparison.OrdinalIgnoreCase) &&
                            !op.Name.Equals("modify", StringComparison.OrdinalIgnoreCase)))
                    {
                        throw new InvalidDataException("Unknown operation in node table patch. Use append or modify.");
                    }
                }

                if (hasNodeTable)
                {
                    ValidateNodeValue(root);
                    return;
                }
            }
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidDataException("Invalid string or property name in .datpatch.json.", ex);
        }
    }

    private static void ValidateNodeValue(JsonElement value, bool setIndex = false)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var indices = setIndex ? new HashSet<int>() : null;
            foreach (JsonProperty property in value.EnumerateObject())
            {
                string name = property.Name;
                if (!names.Add(name) || (setIndex &&
                    int.TryParse(name, NumberStyles.Integer, CultureInfo.InvariantCulture, out int index) && !indices!.Add(index)))
                {
                    throw new InvalidDataException("Duplicate property in node patch.");
                }

                if (name.Equals("arrayOps", StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.Object)
                {
                    // The deserializer drops unknown members, so a misspelled operation would be a silent no-op.
                    foreach (JsonProperty column in property.Value.EnumerateObject())
                    {
                        if (column.Value.ValueKind == JsonValueKind.Object && column.Value.EnumerateObject().Any(op =>
                                !op.Name.Equals("appendItems", StringComparison.OrdinalIgnoreCase) &&
                                !op.Name.Equals("removeItems", StringComparison.OrdinalIgnoreCase) &&
                                !op.Name.Equals("setIndex", StringComparison.OrdinalIgnoreCase)))
                        {
                            throw new InvalidDataException("Unknown array operation in node patch arrayOps. Use appendItems, removeItems or setIndex.");
                        }
                    }
                }

                ValidateNodeValue(property.Value, name.Equals("setIndex", StringComparison.OrdinalIgnoreCase));
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            var indices = setIndex ? new HashSet<int>() : null;
            foreach (JsonElement item in value.EnumerateArray())
            {
                if (setIndex && item.ValueKind == JsonValueKind.Object &&
                    item.TryGetProperty("index", out var indexValue) && indexValue.ValueKind == JsonValueKind.Number &&
                    indexValue.TryGetInt32(out int index) && !indices!.Add(index))
                {
                    throw new InvalidDataException($"Duplicate setIndex entry {index} in node patch.");
                }

                ValidateNodeValue(item);
            }
        }
        else if (value.ValueKind == JsonValueKind.String)
        {
            _ = value.GetString();
        }
    }

    public static DatPatchDocument LoadStandaloneMergeInput(string path) => LoadFromFile(path);

    /// <summary>Reads a DAT patch with bounded, strict decoding.</summary>
    public static DatPatchDocument LoadFromFile(string path)
        => Parse(PatchDocumentFile.ReadText(path, ".datpatch.json"));

    public string ToJson() => JsonSerializer.Serialize(this, WriteOptions);

    internal static void ValidateStructure(DatPatchDocument doc)
    {
        if (doc.SchemaVersion != CurrentSchemaVersion)
        {
            throw new InvalidDataException(
                $"Unsupported .datpatch.json schemaVersion {doc.SchemaVersion} in mod '{doc.ModId}' (expected {CurrentSchemaVersion}).");
        }

        if (string.IsNullOrWhiteSpace(doc.ModId))
        {
            throw new InvalidDataException(".datpatch.json must declare a non-empty 'modId'.");
        }

        if (doc.Tables is null || doc.Depends is null || doc.AllocateDeadStat is null ||
            doc.StatDescriptions is null || doc.VoiceLines is null || doc.StashSlots is null)
        {
            throw new InvalidDataException(
                ".datpatch.json tables, depends, allocateDeadStat, statDescriptions, " +
                "voiceLines and stashSlots cannot be null.");
        }

        if (doc.StashSlots.Any(static s =>
                s is null ||
                string.IsNullOrWhiteSpace(s.Key) ||
                string.IsNullOrWhiteSpace(s.BaseItemTypeId) ||
                !Enum.IsDefined(s.TargetTable)))
        {
            throw new InvalidDataException(
                ".datpatch.json stashSlots entries cannot be null and must declare a valid " +
                "'targetTable' and non-empty 'key' and 'baseItemTypeId'.");
        }

        if (doc.ActionAliases is null || doc.ActionAliases.Any(a => a is null) || doc.SkillGems is null || doc.SupportGems is null || doc.ActiveSkills is null || doc.CustomBuffs is null ||
            doc.CustomProjectiles is null || doc.StatFilterOverrides is null ||
            doc.StatFilterOverrides.Any(s => s is not { Descriptions: not null, Filters: not null } ||
                s.Filters.Any(token => token is null) || s.Descriptions.Any(b => b is not { Stats: not null, Description: not null } || b.Stats.Any(stat => stat is null) || !ValidStatDescription(b.Description))))
        {
            throw new InvalidDataException("Invalid or null skill collections or stat filter overrides.");
        }

        if (doc.Depends.Any(entry => entry is null) ||
            doc.AllocateDeadStat.Any(entry => entry?.Fields is null ||
                (entry.Description is not null && !ValidStatDescription(entry.Description))) ||
            doc.StatDescriptions.Any(entry => entry is not { Stats: not null, Description: not null } ||
                entry.Stats.Any(stat => stat is null) || !ValidStatDescription(entry.Description)))
        {
            throw new InvalidDataException(".datpatch.json depends, allocateDeadStat and statDescriptions cannot contain null entries or stat collections.");
        }

        foreach (var (table, patch) in doc.Tables)
        {
            if (patch is not null &&
                (patch.Append is null || patch.Modify is null ||
                 patch.Append.Any(entry => entry?.Fields is null || !ValidArrayOps(entry.ArrayOps, table) ||
                     !ValidLocalizedFields(entry.LocalizedFields)) ||
                 patch.Modify.Any(entry => entry?.Fields is null || !ValidArrayOps(entry.ArrayOps, table) ||
                     !ValidLocalizedFields(entry.LocalizedFields))))
            {
                throw new InvalidDataException(
                    $"Table '{table}' cannot contain null rows or null append, modify, fields, " +
                    "arrayOps, or localizedFields collections.");
            }

            if (patch is { Modify.Count: > 0 } && Dat64SchemaRegistry.IsLookupOnly(table.Trim()))
            {
                throw new InvalidDataException($"Table '{table}' is read-only and cannot be modified.");
            }
            if (patch is null || !table.Trim().Equals("WorldAreas", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var schema = Dat64SchemaRegistry.LoadDefault329().GetRequiredTable("WorldAreas");
            foreach (var fields in patch.Append.Select(row => row.Fields).Concat(patch.Modify.Select(row => row.Fields)))
            {
                foreach (var (field, value) in fields)
                {
                    if (value.ValueKind != JsonValueKind.String ||
                        !schema.TryResolveColumn(field, out var column) ||
                        column?.Offset != schema.PrimaryIdColumn!.Offset)
                    {
                        continue;
                    }

                    string? id;
                    try
                    {
                        id = value.GetString();
                    }
                    catch (InvalidOperationException ex)
                    {
                        throw new InvalidDataException("A WorldAreas.Id contains invalid UTF-16.", ex);
                    }
                    if (!AreaRowsDigest.IsValidId(id))
                    {
                        throw new InvalidDataException("A WorldAreas.Id cannot contain control characters or unpaired UTF-16 surrogates.");
                    }
                }
            }
        }

        static bool ValidArrayOps(IReadOnlyDictionary<string, DatArrayOperation>? arrayOps, string table) =>
            arrayOps is not null && (!Dat64SchemaRegistry.IsOfflineOnlyTable(table) ||
                arrayOps.Values.All(op => op is { AppendItems: not null, RemoveItems: not null, SetIndex: not null }));

        static bool ValidLocalizedFields(
            IReadOnlyDictionary<string, IReadOnlyDictionary<string, JsonElement>>? localizedFields) =>
            localizedFields is null || localizedFields.Values.All(fields => fields is not null);

        static bool ValidStatDescription(DeadStatDescriptionSpec description) =>
            description is { AdditionalStats: not null, Handlers: not null, Variants: not null, Languages: not null } &&
            description.AdditionalStats.All(stat => stat is not null) &&
            description.Languages.Values.All(v => v is not null && v.All(line => line is { Text: not null, Handlers: not null })) &&
            // A null condition or handler keeps its earlier meaning: default condition, handler skipped.
            description.Variants.All(variant => variant is { Text: not null, Handlers: not null });
    }
}

/// <summary>
/// Declarative append and in-place modify operations for a single <c>.datc64</c> table.
/// </summary>
public sealed record DatTablePatch
{
    /// <summary>New rows to append to an appendable registry table (rejected on closed tables like <c>Stats</c>/<c>ItemClasses</c>).</summary>
    public IReadOnlyList<DatAppendEntry> Append { get; init; } = [];

    /// <summary>In-place field updates on existing stock rows (by <c>rowIndex</c> or primary <c>id</c>).</summary>
    public IReadOnlyList<DatModifyEntry> Modify { get; init; } = [];
}

/// <summary>
/// A single row to append to an appendable <c>.datc64</c> table.
/// </summary>
public sealed record DatAppendEntry
{
    /// <summary>
    /// Symbolic entry key unique per <c>(table, key)</c> across all merged mods.
    /// Referenced via <c>"$ref:TableName:EntryKey"</c> and exported in <c>content-row-map.json</c>.
    /// </summary>
    public required string Key { get; init; }

    /// <summary>Optional stock row index to deep-clone before applying <see cref="Fields"/> overrides.</summary>
    public int? CloneFromRow { get; init; }

    /// <summary>Optional stock row primary ID (e.g. <c>BaseItemTypes.Id</c>) to deep-clone before applying <see cref="Fields"/>.</summary>
    public string? CloneFromId { get; init; }

    /// <summary>
    /// Field overrides keyed by schema column name (e.g. <c>"Name"</c>, <c>"__col18"</c>) or byte offset (<c>"@137"</c> / <c>"offset:137"</c>).
    /// Values may use symbolic cross-table references <c>"$ref:TableName:EntryKey"</c>, stock ID lookups
    /// <c>"$lookup:TableName:RowId"</c>, named predicates such as
    /// <c>"$lookup:GrantedEffectsPerLevel:GrantedEffect=$ref:GrantedEffects:key&amp;Level=1"</c>,
    /// or inline array operation objects (<c>appendItems</c>/<c>removeItems</c>/<c>setIndex</c>).
    /// </summary>
    public IReadOnlyDictionary<string, JsonElement> Fields { get; init; } =
        new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Optional explicit incremental array operations (<c>appendItems</c>, <c>removeItems</c>, <c>setIndex</c>)
    /// applied to typed array columns without replacing the entire array.
    /// </summary>
    public IReadOnlyDictionary<string, DatArrayOperation> ArrayOps { get; init; } =
        new Dictionary<string, DatArrayOperation>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Optional per-locale display string overrides (<c>locale -&gt; { columnName -&gt; localizedString }</c>).
    /// Accepts PoE folder names (e.g. <c>"Traditional Chinese"</c>, <c>"Japanese"</c>) or BCP-47 tags
    /// (e.g. <c>"zh-TW"</c>, <c>"zh-CN"</c>, <c>"ja"</c>, <c>"ru"</c>). Applied to localized siblings without
    /// altering multiplayer <c>GameplayDigest</c>.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, JsonElement>>? LocalizedFields { get; init; }
}

/// <summary>
/// An in-place column update on an existing stock row in a <c>.datc64</c> table.
/// </summary>
public sealed record DatModifyEntry
{
    // Generated projectile edits must place the name at the same index as ProjectilesArtVariations.Variant.
    internal int? ProjectileVariantIndex { get; init; }

    /// <summary>Zero-based stock row index to modify (mutually exclusive with <see cref="Id"/>).</summary>
    public int? RowIndex { get; init; }

    /// <summary>Primary string ID (e.g. <c>BaseItemTypes.Id</c>, <c>Mods.Id</c>, or <c>CurrencyItems</c>' linked <c>BaseItemTypes.Id</c>) of the stock row to modify.</summary>
    public string? Id { get; init; }

    /// <summary>Field updates keyed by schema column name or byte offset (<c>"@offset"</c>).</summary>
    public IReadOnlyDictionary<string, JsonElement> Fields { get; init; } =
        new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Optional incremental array operations (<c>appendItems</c>, <c>removeItems</c>, <c>setIndex</c>)
    /// applied to existing array columns on the target stock row.
    /// </summary>
    public IReadOnlyDictionary<string, DatArrayOperation> ArrayOps { get; init; } =
        new Dictionary<string, DatArrayOperation>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Optional per-locale display string overrides (<c>locale -&gt; { columnName -&gt; localizedString }</c>).
    /// Accepts PoE folder names (e.g. <c>"Traditional Chinese"</c>, <c>"Japanese"</c>) or BCP-47 tags
    /// (e.g. <c>"zh-TW"</c>, <c>"zh-CN"</c>, <c>"ja"</c>, <c>"ru"</c>). Applied to localized siblings without
    /// altering multiplayer <c>GameplayDigest</c>.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, JsonElement>>? LocalizedFields { get; init; }
}

/// <summary>
/// Incremental mutation operations on a <c>.datc64</c> array column so mods can add, remove, or update
/// individual elements without overwriting the entire array.
/// Applied in deterministic order: <see cref="RemoveItems"/>, then <see cref="SetIndex"/>, then <see cref="AppendItems"/>.
/// </summary>
public sealed record DatArrayOperation
{
    /// <summary>Items to append to the end of the array (supports <c>$ref:</c> and <c>$lookup:</c>).</summary>
    public IReadOnlyList<JsonElement> AppendItems { get; init; } = [];

    /// <summary>Items to remove by resolved value (supports <c>$ref:</c> and <c>$lookup:</c>).</summary>
    public IReadOnlyList<JsonElement> RemoveItems { get; init; } = [];

    /// <summary>Zero-based element index replacements (<c>{ "0": value }</c>).</summary>
    public IReadOnlyDictionary<int, JsonElement> SetIndex { get; init; } = new Dictionary<int, JsonElement>();

    /// <summary>Returns <see langword="true"/> when at least one operation is specified.</summary>
    [JsonIgnore]
    public bool HasOperations => AppendItems.Count > 0 || RemoveItems.Count > 0 || SetIndex.Count > 0;

    /// <summary>
    /// Attempts to parse an inline JSON object inside <c>fields</c> as a <see cref="DatArrayOperation"/>
    /// (recognizing <c>appendItems</c>, <c>removeItems</c>, and <c>setIndex</c>).
    /// </summary>
    public static bool TryParseFromJsonObject(JsonElement obj, out DatArrayOperation? operation, out string? error)
        => TryParseFromJsonObject(obj, out operation, out error, strict: false);

    internal static bool TryParseFromJsonObject(JsonElement obj, out DatArrayOperation? operation, out string? error, bool strict)
    {
        operation = null;
        error = null;
        if (obj.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var append = new List<JsonElement>();
        var remove = new List<JsonElement>();
        var setIdx = new Dictionary<int, JsonElement>();
        bool sawAnyOpProp = false;
        var properties = strict ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : null;

        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (properties is not null && !properties.Add(prop.Name))
            {
                error = "Duplicate array operation property.";
                return true;
            }

            if (prop.Name.Equals("appendItems", StringComparison.OrdinalIgnoreCase))
            {
                sawAnyOpProp = true;
                if (prop.Value.ValueKind != JsonValueKind.Array)
                {
                    error = "'appendItems' must be a JSON array.";
                    return true;
                }

                foreach (JsonElement el in prop.Value.EnumerateArray())
                {
                    append.Add(el.Clone());
                }
            }
            else if (prop.Name.Equals("removeItems", StringComparison.OrdinalIgnoreCase))
            {
                sawAnyOpProp = true;
                if (prop.Value.ValueKind != JsonValueKind.Array)
                {
                    error = "'removeItems' must be a JSON array.";
                    return true;
                }

                foreach (JsonElement el in prop.Value.EnumerateArray())
                {
                    remove.Add(el.Clone());
                }
            }
            else if (prop.Name.Equals("setIndex", StringComparison.OrdinalIgnoreCase))
            {
                sawAnyOpProp = true;
                if (prop.Value.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty idxProp in prop.Value.EnumerateObject())
                    {
                        if (!int.TryParse(idxProp.Name, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int idx) || idx < 0)
                        {
                            error = $"'setIndex' key '{idxProp.Name}' must be a non-negative integer index.";
                            return true;
                        }

                        if (!AddIndex(idx, idxProp.Value))
                        {
                            error = $"Duplicate setIndex entry {idx}.";
                            return true;
                        }
                    }
                }
                else if (prop.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in prop.Value.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object ||
                            !item.TryGetProperty("index", out JsonElement idxEl) || !idxEl.TryGetInt32(out int idx) || idx < 0 ||
                            !item.TryGetProperty("value", out JsonElement valEl))
                        {
                            error = "'setIndex' array entries must be objects of shape { \"index\": <non-negative int>, \"value\": <val> }.";
                            return true;
                        }

                        if (!AddIndex(idx, valEl))
                        {
                            error = $"Duplicate setIndex entry {idx}.";
                            return true;
                        }
                    }
                }
                else
                {
                    error = "'setIndex' must be a JSON object mapping index -> value or an array of { index, value } objects.";
                    return true;
                }
            }
            else
            {
                error = $"Unknown array operation property '{prop.Name}'. Expected 'appendItems', 'removeItems', or 'setIndex'.";
                return true;
            }
        }

        if (!sawAnyOpProp)
        {
            error = "Array operation object must specify at least one of 'appendItems', 'removeItems', or 'setIndex'.";
            return true;
        }

        operation = new DatArrayOperation
        {
            AppendItems = append,
            RemoveItems = remove,
            SetIndex = setIdx,
        };
        return true;

        bool AddIndex(int index, JsonElement value)
        {
            if (strict)
            {
                return setIdx.TryAdd(index, value.Clone());
            }

            setIdx[index] = value.Clone();
            return true;
        }
    }
}

/// <summary>
/// Declarative request to allocate one of the 30 live-verified dead <c>Stats.datc64</c> stock rows
/// while preserving its stock <c>Stats[row].Id</c> (for <c>LocalExile</c> <c>Stat.Checksum</c> compatibility)
/// and emitting a Route A <c>Metadata/StatDescriptions/&lt;mod&gt;_custom_stats.txt</c> overlay.
/// </summary>
public sealed record DeadStatAllocationSpec
{
    /// <summary>Symbolic entry key referenced via <c>"$ref:Stats:&lt;key&gt;"</c> and recorded in <c>content-row-map.json</c>.</summary>
    public required string Key { get; init; }

    /// <summary>Optional specific dead slot index from <see cref="Dat64SchemaRegistry.DeadStatSlots"/> (never row 464).</summary>
    public int? PreferredSlot { get; init; }

    /// <summary>Optional override for <c>Stats.IsPublic</c>.</summary>
    public bool? IsPublic { get; init; }

    /// <summary>Optional override for <c>Stats.IsLocal</c>.</summary>
    public bool? IsLocal { get; init; }

    /// <summary>Optional override for <c>Stats.IsWeaponLocal</c>.</summary>
    public bool? IsWeaponLocal { get; init; }

    /// <summary>Optional override for <c>Stats.Semantics</c> (<c>StatSemantics</c> enum value).</summary>
    public int? Semantics { get; init; }

    /// <summary>Optional override for <c>Stats.IsScalable</c>.</summary>
    public bool? IsScalable { get; init; }

    /// <summary>Optional additional safe non-ID <c>Stats</c> column overrides (<c>Id</c> and <c>HASH32</c> are strictly forbidden).</summary>
    public IReadOnlyDictionary<string, JsonElement> Fields { get; init; } =
        new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Optional Route A <c>Metadata/StatDescriptions/*.txt</c> tooltip template specification.</summary>
    public DeadStatDescriptionSpec? Description { get; init; }

    /// <summary>Optional virtual path for the generated stat description file; defaults to <c>Metadata/StatDescriptions/&lt;modId&gt;_custom_stats.txt</c>.</summary>
    public string? OutputPath { get; init; }
}

/// <summary>
/// Tooltip description specification emitted into a Route A <c>Metadata/StatDescriptions/*.txt</c> overlay
/// targeting the allocated dead stat's stock <c>Stats[row].Id</c>.
/// </summary>
public sealed record DeadStatDescriptionSpec
{
    /// <summary>Shorthand single-variant display template (e.g. <c>"{0:+d}% increased Siphoned Power"</c>).</summary>
    public string? Template { get; init; }

    /// <summary>Shorthand condition when using <see cref="Template"/> (defaults to <c>"#"</c>).</summary>
    public string? Condition { get; init; }

    /// <summary>Optional shorthand handlers when using <see cref="Template"/> (e.g. <c>["negate 1"]</c>).</summary>
    public IReadOnlyList<string> Handlers { get; init; } = [];

    /// <summary>Explicit multi-variant stat description rules (takes precedence over <see cref="Template"/> when non-empty).</summary>
    public IReadOnlyList<DeadStatDescriptionVariant> Variants { get; init; } = [];

    /// <summary>
    /// Optional additional stat references (<c>$ref:Stats:&lt;key&gt;</c> or stock <c>Stats.Id</c> names)
    /// paired with this stat to emit a multi-stat block (<c>\t2 &lt;stat1&gt; &lt;stat2&gt;</c>).
    /// </summary>
    public IReadOnlyList<string> AdditionalStats { get; init; } = [];

    public IReadOnlyDictionary<string, IReadOnlyList<DeadStatDescriptionVariant>> Languages { get; init; } =
        new Dictionary<string, IReadOnlyList<DeadStatDescriptionVariant>>();
}

/// <summary>
/// Standalone single- or multi-stat <c>Metadata/StatDescriptions/*.txt</c> entry
/// (e.g. <c>\t2 &lt;minStat&gt; &lt;maxStat&gt;</c> for min/max damage ranges).
/// </summary>
public sealed record MultiStatDescriptionSpec
{
    /// <summary>
    /// Ordered stat identifiers (<c>$ref:Stats:&lt;key&gt;</c> resolving to allocated dead slot stock IDs,
    /// or literal stock <c>Stats.Id</c> names).
    /// </summary>
    public IReadOnlyList<string> Stats { get; init; } = [];

    /// <summary>Display template or conditional variants for this stat group.</summary>
    public string? Identifier { get; init; }

    public required DeadStatDescriptionSpec Description { get; init; }

    /// <summary>Optional virtual path for the generated overlay; defaults to <c>Metadata/StatDescriptions/&lt;modId&gt;_custom_stats.txt</c>.</summary>
    public string? OutputPath { get; init; }
}

/// <summary>
/// A single condition/text variant line in a PoE <c>Metadata/StatDescriptions/*.txt</c> block.
/// </summary>
public sealed record DeadStatDescriptionVariant
{
    /// <summary>PoE stat condition expression (e.g. <c>"#"</c>, <c>"1|#"</c>, <c>"#|-1"</c>, <c>"!0"</c>).</summary>
    public string Condition { get; init; } = "#";

    /// <summary>PoE stat display string (e.g. <c>"{0:+d}% increased Siphoned Power"</c>).</summary>
    public required string Text { get; init; }

    /// <summary>Optional PoE trailing handlers (e.g. <c>["negate 1", "canonical_line"]</c>).</summary>
    public IReadOnlyList<string> Handlers { get; init; } = [];
}
