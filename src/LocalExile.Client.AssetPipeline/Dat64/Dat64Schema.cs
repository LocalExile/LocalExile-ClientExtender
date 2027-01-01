using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Reflection;
using System.Text.Json;

namespace LocalExile.Client.AssetPipeline.Dat64;

/// <summary>
/// Logical column types supported by Path of Exile 3.29 <c>.datc64</c> tables (matching <c>poe-tool-dev/dat-schema</c>).
/// </summary>
public enum Dat64ColumnType
{
    Bool,
    I16,
    U16,
    I32,
    U32,
    F32,
    String,
    Row,
    ForeignRow,
    EnumRow,
    Array,
    I8,
    U8,
    I64,
    U64,
    F64,
}

/// <summary>
/// Schema metadata for a single column inside a <c>.datc64</c> table.
/// </summary>
public sealed record Dat64ColumnSchema
{
    public required int Index { get; init; }
    public required string Name { get; init; }
    public required Dat64ColumnType Type { get; init; }
    public bool IsArray { get; init; }
    public bool IsInterval { get; init; }
    public bool IsUnique { get; init; }
    public bool IsLocalized { get; init; }
    public required int Offset { get; init; }
    public required int Size { get; init; }
    public required int ElementSize { get; init; }
    public string? ReferenceTable { get; init; }
    public string? ReferenceColumn { get; init; }

    public bool IsOpaqueArray => Type == Dat64ColumnType.Array;
    public bool IsForeignRowArray => IsArray && Type == Dat64ColumnType.ForeignRow;
    public bool IsRowArray => IsArray && Type == Dat64ColumnType.Row;
    public bool IsStringArray => IsArray && Type == Dat64ColumnType.String;
    public bool UsesVariableSection => IsArray || Type is Dat64ColumnType.String or Dat64ColumnType.Array;
}

/// <summary>
/// Schema layout for a single Path of Exile 3.29 <c>.datc64</c> table.
/// </summary>
public sealed class Dat64TableSchema
{
    private readonly Dictionary<string, Dat64ColumnSchema> _byName;
    private readonly Dictionary<int, Dat64ColumnSchema> _byOffset;

    public string Name { get; }
    public int ValidFor { get; }
    public int RowStride { get; }
    public IReadOnlyList<Dat64ColumnSchema> Columns { get; }

    public Dat64TablePolicy Policy { get; }
    public IReadOnlyList<string> CompositeUniqueColumns => Policy.CompositeUniqueColumns;
    public Dat64ColumnSchema? PrimaryIdColumn { get; }
    public Dat64ColumnSchema? Hash32Column { get; }
    public Dat64ColumnSchema? Hash16Column { get; }
    public IReadOnlyList<Dat64ColumnSchema> UniqueColumns { get; }
    public IReadOnlyList<Dat64ColumnSchema> VariableSectionColumns { get; }
    public IReadOnlyList<Dat64ColumnSchema> PointerArrayColumns { get; }

    public Dat64TableSchema(string name, int validFor, IReadOnlyList<Dat64ColumnSchema> columns)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(columns);

        Name = name;
        Policy = Dat64TablePolicy.ForTable(name);
        ValidFor = validFor;
        Columns = columns;

        _byName = new Dictionary<string, Dat64ColumnSchema>(columns.Count, StringComparer.OrdinalIgnoreCase);
        _byOffset = new Dictionary<int, Dat64ColumnSchema>(columns.Count);

        var uniqueCols = new List<Dat64ColumnSchema>();
        var varCols = new List<Dat64ColumnSchema>();
        var ptrArrCols = new List<Dat64ColumnSchema>();

        int stride = 0;
        Dat64ColumnSchema? primaryId = null;
        Dat64ColumnSchema? hash32 = null;
        Dat64ColumnSchema? hash16 = null;

        foreach (Dat64ColumnSchema col in columns)
        {
            _byName.TryAdd(col.Name, col);
            _byName.TryAdd($"__col{col.Index}", col);
            _byOffset.TryAdd(col.Offset, col);
            stride = Math.Max(stride, col.Offset + col.Size);

            if (col.IsUnique)
            {
                uniqueCols.Add(col);
                if (primaryId is null && !col.IsArray && col.Type == Dat64ColumnType.String)
                {
                    primaryId = col;
                }
            }

            if (col.UsesVariableSection)
            {
                varCols.Add(col);
            }

            if (col.IsForeignRowArray || col.IsRowArray)
            {
                ptrArrCols.Add(col);
            }

            if (hash32 is null && !col.IsArray && col.Type == Dat64ColumnType.U32 &&
                col.Name.Equals("HASH32", StringComparison.OrdinalIgnoreCase))
            {
                hash32 = col;
            }

            // Several 3.29 tables store a 16-bit wire identity in a four-byte i32/u32 DAT field (e.g. PassiveSkillOverrides, Music, GameObjectTasks, IncursionRooms).
            if (hash16 is null && !col.IsArray &&
                col.Type is Dat64ColumnType.U16 or Dat64ColumnType.I32 or Dat64ColumnType.U32 &&
                col.Name.Equals("HASH16", StringComparison.OrdinalIgnoreCase))
            {
                hash16 = col;
            }
        }

        if (name.Equals("BuffDefinitions", StringComparison.OrdinalIgnoreCase) && columns.Count > 7)
        {
            _byName.TryAdd("MergeMode", columns[7]);
        }

        // Some community layouts leave the verified Variant field unnamed. Named fields take precedence.
        int variant = name.ToUpperInvariant() switch
        {
            "MISCBEAMSARTVARIATIONS" or "MISCOBJECTSARTVARIATIONS" => 3,
            "MISCEFFECTPACKSARTVARIATIONS" => 2,
            "MONSTERVARIETIESARTVARIATIONS" => 1,
            _ => -1,
        };
        if (variant >= 0 && variant < columns.Count && columns[variant].Name == $"__col{variant}" &&
            columns[variant] is { Type: Dat64ColumnType.I32, IsArray: false })
        {
            _byName.TryAdd("Variant", columns[variant]);
        }

        // Several 3.29 schemas omit the uniqueness flag on Id. Display strings are not identities.
        primaryId ??= columns.FirstOrDefault(c => !c.IsArray && c.Type == Dat64ColumnType.String &&
            c.Name.Equals("Id", StringComparison.OrdinalIgnoreCase));

        RowStride = stride;
        PrimaryIdColumn = CompositeUniqueColumns.Count == 0 ? primaryId : null;
        Hash32Column = hash32;
        Hash16Column = hash16;
        UniqueColumns = uniqueCols;
        VariableSectionColumns = varCols;
        PointerArrayColumns = ptrArrCols;
    }

    /// <summary>
    /// Resolves a column by logical name (case-insensitive), <c>__colN</c>, or explicit byte offset (<c>@137</c> / <c>offset:137</c>).
    /// </summary>
    public bool TryResolveColumn(string nameOrOffset, out Dat64ColumnSchema? column)
    {
        if (string.IsNullOrWhiteSpace(nameOrOffset))
        {
            column = null;
            return false;
        }

        string trimmed = nameOrOffset.Trim();
        if (_byName.TryGetValue(trimmed, out column))
        {
            return true;
        }

        if (TryParseByteOffset(trimmed, out int byteOffset) && _byOffset.TryGetValue(byteOffset, out column))
        {
            return true;
        }

        column = null;
        return false;
    }

    public static bool TryParseByteOffset(string token, out int byteOffset)
    {
        byteOffset = -1;
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        ReadOnlySpan<char> span = token.AsSpan().Trim();
        if (span.StartsWith("@", StringComparison.Ordinal))
        {
            span = span[1..];
        }
        else if (span.StartsWith("offset:", StringComparison.OrdinalIgnoreCase))
        {
            span = span["offset:".Length..];
        }
        else
        {
            return false;
        }

        return int.TryParse(span, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out byteOffset)
            && byteOffset >= 0;
    }
}

/// <summary>
/// Registry of Path of Exile 3.29 <c>.datc64</c> table schemas, appendability policy, and verified dead <c>Stats</c> slots.
/// </summary>
public sealed class Dat64SchemaRegistry
{
    public const int MaxTotalRows = ushort.MaxValue;

    public static int GetMaxTotalRows(string tableName) => Dat64TablePolicy.ForTable(tableName).MaxTotalRows;

    public static string SchemaFingerprint => LoadDefault329().ComputeFingerprint();

    public const int StockStatsRowCount329 = 23_362;
    public const int ForbiddenDummyStatRow = 464;
    public const int MtxTypesShortIdOffset = 137;

    private const string EmbeddedSchemaResourceName = "LocalExile.Client.AssetPipeline.Schemas.poe-3.29-dat-schema.json";

    internal static readonly IReadOnlySet<string> ReferenceOnlyTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "PassiveSkillOverrideTypes", "AlternatePassiveAdditions", "AlternateTreeVersions",
        "PassiveTreeExpansionJewels", "PassiveTreeExpansionSpecialSkills", "PassiveTreeExpansionJewelSizes",
        "BrequelPassiveSubTrees", "BrequelTreeSlots", "BrequelGrafts", "AtlasVoidstoneSlots", "CostTypes",
        "VillageBaseStats",
    };

    public static IReadOnlySet<string> SkillTables { get; } = new[]
    {
        "GrantedEffectsPerLevel",
        "GrantedEffectStatSetsPerLevel",
        "SkillGems",
        "GemEffects",
        "GrantedEffects",
        "GrantedEffectStatSets",
        "GrantedEffectQualityStats",
        "ActiveSkills",
        "ActiveSkillRequirements",
        "ActiveSkillRequirementIcons",
        "SkillGemInfo",
        "ItemExperienceTypes",
        "ItemExperiencePerLevel",
        "SkillArtVariations",
        "ProjectilesArtVariations",
        "MiscAnimatedArtVariations",
        "MiscEffectPacks",
        "MiscEffectPacksArtVariations",
        "MiscBeamsArtVariations",
        "MiscObjectsArtVariations",
        "MonsterVarietiesArtVariations",
        "BuffVisualsArtVariations",
        "BuffTemplates",
        "BuffVisualOrbs",
        "BuffVisualOrbArt",
        "BuffVisualOrbTypes",
        "BuffVisualSetEntries",
        "SkillTrapVariations",
        "SkillTotemVariations",
        "SkillMineVariations",
        "SkillMorphDisplay",
        "SkillSurgeEffects",
        "SkillWeaponEffects",
        "GeometryAttack",
        "GeometryProjectiles",
        "GeometryChannel",
        "GeometryTrigger",
        "MicrotransactionPortalVariations",
        "ClientStrings2",
        "IndexableSkillGems",
        "IndexableSupportGems",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The registry tables admitted for append by the bundled 3.29 schemas.
    /// Includes offline-only node tables that Waypoint does not install.
    /// Admission covers table merging; runtime behavior depends on the consuming game data.
    /// Closed tables (<c>Stats</c> fixed 23,362 rows, <c>ItemClasses</c> 103-entry enum) and PoE 2-only tables
    /// (<c>CraftableModTypes</c>) are strictly excluded.
    /// </summary>
    public static IReadOnlySet<string> AppendableRegistryTables { get; } = new HashSet<string>(SkillTables, StringComparer.OrdinalIgnoreCase)
    {
        "BaseItemTypes",
        "ArmourTypes",
        "Flasks",
        "WeaponTypes",
        "ShieldTypes",
        "ItemVisualIdentity",
        "CurrencyItems",
        "MtxTypes",
        "MtxTypeGameSpecific",
        "Pet",
        "MonsterVarieties",
        "NPCs",
        "Chests",
        "Projectiles",
        "ActionTypes", // Requires a matching actionAliases declaration before reservation.
        "MiscObjects",
        "MiscAnimated",
        "HideoutDoodads",
        "ExecuteGEAL",
        "ClientStrings",
        "Mods",
        "ModType",
        "BuffDefinitions",
        "MinimapIcons",
        "BuffVisuals",
        "NPCTalk",
        "Words",
        // 1.6.0 audited & live-verified 3.29.3d pure data registry tables (zero compiled enum caps):
        "Tags",
        "FlavourText",
        "SoundEffects",
        "UniqueStashLayout",
        "ItemVisualEffect",
        "DivinationCardStashTabLayout",
        "FragmentStashTabLayout",
        "BlightStashTabLayout",
        "CurrencyStashTabLayout",
        "DeliriumStashTabLayout",
        "DelveStashTabLayout",
        "EssenceStashTabLayout",
        "MetamorphosisStashTabLayout",
        "HarvestCraftOptions",
        "UniqueStashTypes",
        "DropEffects",
        // Live-verified 3.29.3d: a mod-appended WorldAreas row (cloned from a map area) is entered with /goto and generates
        // the same layout as its template. Maps and AtlasNode rows point at areas by row index, so they append with it.
        "WorldAreas",
        "Maps",
        "AtlasNode",
        // Live-verified 3.29.3d: an appended row played through InstanceNpcs TextAudio (0x01c7) on an existing NPC's FMOD event.
        "NPCTextAudio",
        // Live-verified 3.29.3d: an appended row (own .dgr) named by an appended WorldAreas row's TopologiesKeys generates
        // that graph's layout.
        "Topologies",
        // Live-verified 3.29.3d: 281 B, 4,545 stock rows (links MtxTypeGameSpecific to visual identities/effects/slots).
        "ItemisedVisualEffect",
        // Live-verified 3.29.3d: a detached row (Character null, ClassNo 0) cloned from a stock ascendancy loads through
        // login, character select, the Atlas and relog. Appends only, with the rules in AscendancyAppendRules.
        AscendancyAppendRules.TableName,
        // Start node and frame art for a mod's Atlas ascendancy wheel; the host looks its row up by ascendancy id.
        AscendancyArtAppendRules.TableName,
        // Passive graph data, Atlas recipes and act map pins.
        "PassiveSkills",
        "PassiveSkillMasteryGroups",
        "PassiveSkillMasteryEffects",
        "PassiveJewelSlots",
        "PassiveSkillOverrides",
        "PassiveSkillTattoos",
        "AlternatePassiveSkills",
        "PassiveTreeExpansionSkills",
        "MapDeviceRecipes",
        "MapPins",
        "MapConnections",
        // Node-system displays & generated/league node tables (offline-only via DatPatchMerger):
        "MemoryLineType",
        "PantheonPanelLayout",
        "VillageShippingPorts",
        "DeepwaterRooms",
        "SanctumRoomTypes",
        "SanctumRooms",
        "IncursionRooms",
        "DelveFeatures",
        "DelveRooms",
        "LabyrinthSection",
        "LabyrinthSectionLayout",
    };

    // Additional policy targets can be supplied by a full 3.29 schema before their layouts are bundled.
    public static bool CanAppend(Dat64TableSchema schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        return !ClosedRegistryTables.Contains(schema.Name) && !ReferenceOnlyTables.Contains(schema.Name) &&
            (AppendableRegistryTables.Contains(schema.Name) || schema.CompositeUniqueColumns.Count > 0 ||
             schema.Policy.ArrayMaxLengths.Count > 0 || schema.Policy.Hash32 != Dat64Hash32Policy.None ||
             schema.Policy.Hash16 != Dat64Hash16Policy.None);
    }

    internal static bool IsLookupOnly(string tableName) => ReferenceOnlyTables.Contains(tableName) ||
        tableName.Equals("ActionTypes", StringComparison.OrdinalIgnoreCase) ||
        tableName.Equals("ActiveSkillType", StringComparison.OrdinalIgnoreCase) ||
        tableName.Equals("GemTags", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a table is available for offline node-data tooling only.</summary>
    public static bool IsOfflineOnlyTable(string tableName) =>
        DatPatchMerger.IsNodeTable(tableName.Trim()) || ReferenceOnlyTables.Contains(tableName.Trim());

    /// <summary>
    /// Whether a table patch is available for offline node-data tooling only. Atlas ascendancy nodes
    /// (<see cref="AscendancyNodeAppendRules"/>) are the one <c>PassiveSkills</c> patch that may reach the runtime cache.
    /// </summary>
    public static bool IsOfflineOnlyPatch(string tableName, DatTablePatch? patch) =>
        IsOfflineOnlyTable(tableName) && !AscendancyNodeAppendRules.IsAscendancyNodePatch(tableName, patch);

    /// <summary>
    /// Closed tables that MUST NEVER accept appended rows in 3.29.3d
    /// (<c>ItemClasses</c> compiled 103-entry enum; <c>Stats</c> fixed 23,362 / 0x5b42 rows).
    /// </summary>
    public static IReadOnlyDictionary<string, string> RestrictedTables { get; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Animation"] = "Actor uses the compiled ANIMATION_NONE sentinel 0xB3 (179) at 0x141e9e8d0 and 0x141e957f0.",
            ["Stats"] = "Fixed at 23,362 rows (compiled StatId::INVALID = 0x5b43). Use allocateDeadStat for the 30 verified dead slots, never row 464.",
            ["ItemClasses"] = "Compiled 103-entry enum and index checks.",
            ["ActiveSkillType"] = "Compiled active skill type index checks.",
            ["GemTags"] = "Compiled gem tag index checks.",
            ["MicrotransactionSkillGemEffectSlotTypes"] = "Compiled skill gem effect slot index checks.",
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlySet<string> ClosedRegistryTables { get; } =
        RestrictedTables.Keys.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The 30 live-verified dead <c>Stats.datc64</c> stock rows (<c>old_do_not_use_*</c> / <c>currently_unused_*</c>)
    /// with zero references in <c>Mods.sql</c>, <c>LocalExile</c>, and <c>Game.exe</c>'s virtual stat graph.
    /// Row <c>464</c> (<c>dummy_stat_display_nothing</c>, 375 stock refs) is strictly excluded.
    /// </summary>
    public static IReadOnlyList<int> DeadStatSlots { get; } =
    [
        99, 101, 102, 103, 379, 380, 565, 804, 805, 826,
        827, 1155, 1156, 1657, 1767, 1913, 1914, 2139, 2174, 2175,
        2176, 2177, 2182, 2193, 2254, 2427, 2434, 2622, 2744, 14334,
    ];

    public static IReadOnlySet<int> DeadStatSlotSet { get; } = new HashSet<int>(DeadStatSlots);

    private static readonly Lazy<Dat64SchemaRegistry> Default329Instance = new(LoadEmbeddedDefault329);

    private readonly Dictionary<string, Dat64TableSchema> _tables;

    public IReadOnlyDictionary<string, Dat64TableSchema> Tables => _tables;

    public Dat64SchemaRegistry(IReadOnlyDictionary<string, Dat64TableSchema> tables)
    {
        ArgumentNullException.ThrowIfNull(tables);
        _tables = new Dictionary<string, Dat64TableSchema>(tables, StringComparer.OrdinalIgnoreCase);
    }

    private string? _computedFingerprint;

    /// <summary>Deterministic SHA-256 fingerprint of this registry's table schemas and policies.</summary>
    public string ComputeFingerprint()
    {
        if (_computedFingerprint is not null)
        {
            return _computedFingerprint;
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Feed(string value) => hash.AppendData(System.Text.Encoding.UTF8.GetBytes(value + "\n"));
        foreach (string name in _tables.Keys.OrderBy(static k => k, StringComparer.OrdinalIgnoreCase))
        {
            Dat64TableSchema t = _tables[name];
            Feed($"T:{t.Name}:{t.ValidFor}:{t.RowStride}:{t.Policy.RowIndexWidth}:{t.Policy.Hash32}:{t.Policy.IsUniqueHash32}:{t.Policy.Hash16}:{t.Policy.Hash32SourceColumn}:{t.Policy.Hash16SourceColumn}");
            foreach (var (col, src, pol) in t.Policy.AdditionalHashes)
            {
                Feed($"H:{col}:{src}:{pol}");
            }
            if (t.Policy.CompositeUniqueColumns.Count > 0)
            {
                Feed($"U:{string.Join(',', t.Policy.CompositeUniqueColumns)}");
            }
            foreach (var (col, maxLen) in t.Policy.ArrayMaxLengths.OrderBy(static kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            {
                Feed($"M:{col}:{maxLen}");
            }
            foreach (Dat64ColumnSchema c in t.Columns)
            {
                Feed($"C:{c.Index}:{c.Name}:{c.Type}:{c.IsArray}:{c.IsInterval}:{c.IsUnique}:{c.IsLocalized}:{c.Offset}:{c.Size}:{c.ReferenceTable}");
            }
        }

        _computedFingerprint = Convert.ToHexStringLower(hash.GetHashAndReset());
        return _computedFingerprint;
    }

    public static Dat64SchemaRegistry LoadDefault329() => Default329Instance.Value;

    public static Dat64SchemaRegistry LoadFromFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return LoadFromJson(File.ReadAllText(path));
    }

    public static Dat64SchemaRegistry LoadFromJson(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);

        using var doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        var tables = new Dictionary<string, Dat64TableSchema>(StringComparer.OrdinalIgnoreCase);

        if (!root.TryGetProperty("tables", out JsonElement tablesEl) || tablesEl.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("Invalid poe-dat-schema JSON: missing 'tables' array.");
        }

        foreach (JsonElement t in tablesEl.EnumerateArray())
        {
            if (!t.TryGetProperty("name", out JsonElement nameEl) || nameEl.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            string tableName = nameEl.GetString()!;
            int validFor = t.TryGetProperty("validFor", out JsonElement vfEl) && vfEl.ValueKind == JsonValueKind.Number
                ? vfEl.GetInt32()
                : 3;

            var cols = new List<Dat64ColumnSchema>();
            int offset = 0;

            if (t.TryGetProperty("columns", out JsonElement colsEl) && colsEl.ValueKind == JsonValueKind.Array)
            {
                int index = 0;
                foreach (JsonElement c in colsEl.EnumerateArray())
                {
                    Dat64ColumnSchema parsed = ParseColumn(c, index, offset);
                    cols.Add(parsed);
                    offset += parsed.Size;
                    index++;
                }
            }

            var schema = new Dat64TableSchema(tableName, validFor, cols);

            // Prefer PoE 1 (validFor & 1 != 0) when a table name appears for both PoE 1 and PoE 2.
            if (tables.TryGetValue(tableName, out Dat64TableSchema? existing))
            {
                bool newIsGame1 = (validFor & 1) != 0;
                bool existingIsGame1 = (existing.ValidFor & 1) != 0;
                if (newIsGame1 && !existingIsGame1)
                {
                    tables[tableName] = schema;
                }
            }
            else
            {
                tables[tableName] = schema;
            }
        }

        return new Dat64SchemaRegistry(tables);
    }

    public bool TryGetTable(string tableName, out Dat64TableSchema? schema)
    {
        if (string.IsNullOrWhiteSpace(tableName))
        {
            schema = null;
            return false;
        }

        return _tables.TryGetValue(tableName.Trim(), out schema);
    }

    public Dat64TableSchema GetRequiredTable(string tableName)
    {
        if (!TryGetTable(tableName, out Dat64TableSchema? schema) || schema is null)
        {
            throw new InvalidOperationException(
                $"No schema definition found for .datc64 table '{tableName}'. Supply a full poe-dat-schema JSON via --schema if targeting a custom table.");
        }

        return schema;
    }

    public static int GetAtomSize(Dat64ColumnType type) => type switch
    {
        Dat64ColumnType.Bool => 1,
        Dat64ColumnType.I8 => 1,
        Dat64ColumnType.U8 => 1,
        Dat64ColumnType.I16 => 2,
        Dat64ColumnType.U16 => 2,
        Dat64ColumnType.I32 => 4,
        Dat64ColumnType.U32 => 4,
        Dat64ColumnType.F32 => 4,
        Dat64ColumnType.EnumRow => 4,
        Dat64ColumnType.I64 => 8,
        Dat64ColumnType.U64 => 8,
        Dat64ColumnType.F64 => 8,
        Dat64ColumnType.String => 8,
        Dat64ColumnType.Row => 8,
        Dat64ColumnType.ForeignRow => 16,
        Dat64ColumnType.Array => 16,
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Unsupported Dat64ColumnType."),
    };

    private static Dat64ColumnSchema ParseColumn(JsonElement c, int index, int offset)
    {
        string colName = c.TryGetProperty("name", out JsonElement nEl) && nEl.ValueKind == JsonValueKind.String
            ? nEl.GetString()!
            : string.Empty;
        if (string.IsNullOrWhiteSpace(colName))
        {
            colName = $"__col{index}";
        }

        string typeStr = c.TryGetProperty("type", out JsonElement tyEl) && tyEl.ValueKind == JsonValueKind.String
            ? tyEl.GetString()!
            : "array";

        Dat64ColumnType colType = MapType(typeStr);
        bool isArray = ReadBoolProp(c, "array") || colType == Dat64ColumnType.Array;
        bool isInterval = ReadBoolProp(c, "interval");
        bool isUnique = ReadBoolProp(c, "unique");
        bool isLocalized = ReadBoolProp(c, "localized");

        string? refTable = null;
        string? refColumn = null;
        if (c.TryGetProperty("references", out JsonElement rfEl) && rfEl.ValueKind == JsonValueKind.Object)
        {
            if (rfEl.TryGetProperty("table", out JsonElement rtEl) && rtEl.ValueKind == JsonValueKind.String)
            {
                refTable = rtEl.GetString();
            }

            if (rfEl.TryGetProperty("column", out JsonElement rcEl) && rcEl.ValueKind == JsonValueKind.String)
            {
                refColumn = rcEl.GetString();
            }
        }

        int elementSize = GetAtomSize(colType);
        int size = isArray ? 16 : elementSize * (isInterval ? 2 : 1);

        return new Dat64ColumnSchema
        {
            Index = index,
            Name = colName,
            Type = colType,
            IsArray = isArray,
            IsInterval = isInterval,
            IsUnique = isUnique,
            IsLocalized = isLocalized,
            Offset = offset,
            Size = size,
            ElementSize = elementSize,
            ReferenceTable = refTable,
            ReferenceColumn = refColumn,
        };
    }

    private static bool ReadBoolProp(JsonElement obj, string propName) =>
        obj.TryGetProperty(propName, out JsonElement el) && el.ValueKind == JsonValueKind.True;

    private static Dat64ColumnType MapType(string typeStr) => typeStr switch
    {
        "bool" => Dat64ColumnType.Bool,
        "i8" => Dat64ColumnType.I8,
        "u8" => Dat64ColumnType.U8,
        "i16" => Dat64ColumnType.I16,
        "u16" => Dat64ColumnType.U16,
        "i32" => Dat64ColumnType.I32,
        "u32" => Dat64ColumnType.U32,
        "i64" => Dat64ColumnType.I64,
        "u64" => Dat64ColumnType.U64,
        "f32" => Dat64ColumnType.F32,
        "f64" => Dat64ColumnType.F64,
        "string" => Dat64ColumnType.String,
        "row" => Dat64ColumnType.Row,
        "foreignrow" => Dat64ColumnType.ForeignRow,
        "enumrow" => Dat64ColumnType.EnumRow,
        "array" => Dat64ColumnType.Array,
        _ => Dat64ColumnType.Array,
    };

    private static Dat64SchemaRegistry LoadEmbeddedDefault329()
    {
        Assembly asm = typeof(Dat64SchemaRegistry).Assembly;
        using Stream? stream = asm.GetManifestResourceStream(EmbeddedSchemaResourceName);
        if (stream is null)
        {
            throw new InvalidOperationException(
                $"Embedded 3.29 .datc64 schema resource '{EmbeddedSchemaResourceName}' was not found in assembly '{asm.FullName}'.");
        }

        using var reader = new StreamReader(stream);
        Dat64SchemaRegistry baseRegistry = LoadFromJson(reader.ReadToEnd());

        // Merge live-verified 3.29.3d supplementary table schemas for expanded appendable tables not in the minimal JSON bundle.
        var combined = new Dictionary<string, Dat64TableSchema>(baseRegistry.Tables, StringComparer.OrdinalIgnoreCase);
        foreach (Dat64TableSchema extra in BuildSupplementaryVerified329Schemas())
        {
            combined.TryAdd(extra.Name, extra);
        }

        return new Dat64SchemaRegistry(combined);
    }

    /// <summary>
    /// Builds exact 3.29.3d stride-verified schemas for supplementary appendable tables:
    /// <c>ItemVisualEffect</c> (131 B, 336 stock rows), <c>DivinationCardStashTabLayout</c> (18 B, 470 stock rows),
    /// <c>FragmentStashTabLayout</c> (72 B, 305 stock rows), <c>BlightStashTabLayout</c> (53 B, 23 stock rows),
    /// <c>CurrencyStashTabLayout</c> (49 B, 141 stock rows), <c>DeliriumStashTabLayout</c> (49 B, 29 stock rows),
    /// <c>DelveStashTabLayout</c> (57 B, 35 stock rows), <c>EssenceStashTabLayout</c> (45 B, 109 stock rows),
    /// <c>MetamorphosisStashTabLayout</c> (48 B, 13 stock rows),
    /// <c>HarvestCraftOptions</c> (112 B, 74 stock rows), <c>UniqueStashTypes</c> (53 B, 23 stock rows),
    /// <c>DropEffects</c> (16 B, 11 stock rows), <c>ArmourTypes</c> (60 B, 481 stock rows),
    /// <c>Flasks</c> (92 B, 51 stock rows), <c>WeaponTypes</c> (40 B, 366 stock rows),
    /// <c>ShieldTypes</c> (20 B, 98 stock rows), <c>Maps</c> (143 B), <c>AtlasNode</c> (261 B),
    /// <c>NPCTextAudio</c> (127 B, 27,828 stock rows), <c>Topologies</c> (48 B, 2,655 stock rows),
    /// <c>Ascendancy</c> (141 B, 21 stock rows), and <c>PassiveSkillTreeUIArtAscendancy</c> (112 B, 15 stock rows).
    /// </summary>
    private static IReadOnlyList<Dat64TableSchema> BuildSupplementaryVerified329Schemas()
    {
        static Dat64TableSchema Build(
            string name,
            int validFor,
            params (string? Name, Dat64ColumnType Type, bool IsArray, bool IsUnique, bool IsLocalized, string? RefTable)[] defs)
        {
            var cols = new List<Dat64ColumnSchema>(defs.Length);
            int offset = 0;
            for (int i = 0; i < defs.Length; i++)
            {
                var d = defs[i];
                int elemSize = GetAtomSize(d.Type);
                int size = d.IsArray || d.Type == Dat64ColumnType.Array ? 16 : elemSize;
                cols.Add(new Dat64ColumnSchema
                {
                    Index = i,
                    Name = string.IsNullOrWhiteSpace(d.Name) ? $"__col{i}" : d.Name,
                    Type = d.Type,
                    IsArray = d.IsArray || d.Type == Dat64ColumnType.Array,
                    IsUnique = d.IsUnique,
                    IsLocalized = d.IsLocalized,
                    Offset = offset,
                    Size = size,
                    ElementSize = elemSize,
                    ReferenceTable = d.RefTable,
                });
                offset += size;
            }

            return new Dat64TableSchema(name, validFor, cols);
        }

        return
        [
            Build("ItemVisualEffect", 1,
                ("Id", Dat64ColumnType.String, false, true, false, null),
                ("DaggerEPKFile", Dat64ColumnType.String, false, false, false, null),
                ("BowEPKFile", Dat64ColumnType.String, false, false, false, null),
                ("OneHandedMaceEPKFile", Dat64ColumnType.String, false, false, false, null),
                ("OneHandedSwordEPKFile", Dat64ColumnType.String, false, false, false, null),
                (null, Dat64ColumnType.String, false, false, false, null),
                ("TwoHandedSwordEPKFile", Dat64ColumnType.String, false, false, false, null),
                ("TwoHandedStaffEPKFile", Dat64ColumnType.String, false, false, false, null),
                ("HASH16", Dat64ColumnType.U16, false, false, false, null),
                ("TwoHandedMaceEPKFile", Dat64ColumnType.String, false, false, false, null),
                ("OneHandedAxeEPKFile", Dat64ColumnType.String, false, false, false, null),
                ("TwoHandedAxeEPKFile", Dat64ColumnType.String, false, false, false, null),
                ("ClawEPKFile", Dat64ColumnType.String, false, false, false, null),
                ("PETFile", Dat64ColumnType.String, false, false, false, null),
                ("Shield", Dat64ColumnType.String, true, false, false, null),
                (null, Dat64ColumnType.Bool, false, false, false, null),
                (null, Dat64ColumnType.String, false, false, false, null)),

            Build("DivinationCardStashTabLayout", 3,
                ("StoredItem", Dat64ColumnType.ForeignRow, false, true, false, "BaseItemTypes"),
                ("IsInGame", Dat64ColumnType.Bool, false, false, false, null),
                ("IsEnabled", Dat64ColumnType.Bool, false, false, false, null)),

            // 72 B, 305 stock rows (3.29.3c/3.29.3d). StoredItems is a foreignrow[] referencing BaseItemTypes.
            Build("FragmentStashTabLayout", 1,
                ("Id", Dat64ColumnType.String, false, false, false, null),
                ("XOffset", Dat64ColumnType.I32, false, false, false, null),
                ("YOffset", Dat64ColumnType.I32, false, false, false, null),
                ("FirstSlotIndex", Dat64ColumnType.I32, false, false, false, null),
                ("Width", Dat64ColumnType.I32, false, false, false, null),
                ("Height", Dat64ColumnType.I32, false, false, false, null),
                (null, Dat64ColumnType.Bool, false, false, false, null),
                ("Tab", Dat64ColumnType.I32, false, false, false, null),
                ("SlotSize", Dat64ColumnType.I32, false, false, false, null),
                ("HideIfEmpty", Dat64ColumnType.Bool, false, false, false, null),
                ("Subtab", Dat64ColumnType.I32, false, false, false, null),
                ("StoredItems", Dat64ColumnType.ForeignRow, true, false, false, "BaseItemTypes"),
                (null, Dat64ColumnType.Bool, false, false, false, null),
                (null, Dat64ColumnType.String, false, false, false, null),
                (null, Dat64ColumnType.I32, false, false, false, null),
                (null, Dat64ColumnType.Bool, false, false, false, null)),

            // 53 B, 23 stock rows (3.29.3c/3.29.3d).
            Build("BlightStashTabLayout", 1,
                ("Id", Dat64ColumnType.String, false, true, false, null),
                ("StoredItem", Dat64ColumnType.ForeignRow, false, false, false, "BaseItemTypes"),
                ("XOffset", Dat64ColumnType.I32, false, false, false, null),
                ("YOffset", Dat64ColumnType.I32, false, false, false, null),
                ("FirstSlotIndex", Dat64ColumnType.I32, false, false, false, null),
                ("Width", Dat64ColumnType.I32, false, false, false, null),
                ("Height", Dat64ColumnType.I32, false, false, false, null),
                ("SlotSize", Dat64ColumnType.I32, false, false, false, null),
                (null, Dat64ColumnType.Bool, false, false, false, null),
                (null, Dat64ColumnType.Bool, false, false, false, null),
                (null, Dat64ColumnType.Bool, false, false, false, null),
                (null, Dat64ColumnType.Bool, false, false, false, null),
                (null, Dat64ColumnType.Bool, false, false, false, null)),

            // 49 B, 141 stock rows (3.29.3c/3.29.3d).
            Build("CurrencyStashTabLayout", 1,
                ("Id", Dat64ColumnType.String, false, false, false, null),
                ("StoredItem", Dat64ColumnType.ForeignRow, false, false, false, "BaseItemTypes"),
                ("XOffset", Dat64ColumnType.I32, false, false, false, null),
                ("YOffset", Dat64ColumnType.I32, false, false, false, null),
                ("FirstSlotIndex", Dat64ColumnType.I32, false, false, false, null),
                ("Width", Dat64ColumnType.I32, false, false, false, null),
                ("Height", Dat64ColumnType.I32, false, false, false, null),
                ("ShowIfEmpty", Dat64ColumnType.Bool, false, false, false, null),
                ("SlotGroup", Dat64ColumnType.I32, false, false, false, null)),

            // 49 B, 29 stock rows (3.29.3c/3.29.3d).
            Build("DeliriumStashTabLayout", 1,
                ("Id", Dat64ColumnType.String, false, true, false, null),
                ("StoredItem", Dat64ColumnType.ForeignRow, false, false, false, "BaseItemTypes"),
                ("XOffset", Dat64ColumnType.I32, false, false, false, null),
                ("YOffset", Dat64ColumnType.I32, false, false, false, null),
                ("FirstSlotIndex", Dat64ColumnType.I32, false, false, false, null),
                ("Width", Dat64ColumnType.I32, false, false, false, null),
                ("Height", Dat64ColumnType.I32, false, false, false, null),
                ("SlotSize", Dat64ColumnType.I32, false, false, false, null),
                (null, Dat64ColumnType.Bool, false, false, false, null)),

            // 57 B, 35 stock rows (3.29.3c/3.29.3d).
            Build("DelveStashTabLayout", 3,
                ("Id", Dat64ColumnType.String, false, true, false, null),
                ("StoredItem", Dat64ColumnType.ForeignRow, false, false, false, "BaseItemTypes"),
                ("XOffset", Dat64ColumnType.I32, false, false, false, null),
                ("YOffset", Dat64ColumnType.I32, false, false, false, null),
                ("FirstSlotIndex", Dat64ColumnType.I32, false, false, false, null),
                ("Width", Dat64ColumnType.I32, false, false, false, null),
                ("Height", Dat64ColumnType.I32, false, false, false, null),
                ("SlotSize", Dat64ColumnType.I32, false, false, false, null),
                ("HideIfEmpty", Dat64ColumnType.Bool, false, false, false, null),
                ("Image", Dat64ColumnType.String, false, false, false, null)),

            // 45 B, 109 stock rows (3.29.3c/3.29.3d).
            Build("EssenceStashTabLayout", 1,
                ("Id", Dat64ColumnType.String, false, true, false, null),
                ("StoredItem", Dat64ColumnType.ForeignRow, false, false, false, "BaseItemTypes"),
                ("XOffset", Dat64ColumnType.I32, false, false, false, null),
                ("YOffset", Dat64ColumnType.I32, false, false, false, null),
                ("FirstSlotIndex", Dat64ColumnType.I32, false, false, false, null),
                ("Width", Dat64ColumnType.I32, false, false, false, null),
                ("Height", Dat64ColumnType.I32, false, false, false, null),
                ("IsUpgradableEssenceSlot", Dat64ColumnType.Bool, false, false, false, null)),

            // 48 B, 13 stock rows (3.29.3c/3.29.3d).
            Build("MetamorphosisStashTabLayout", 1,
                ("Id", Dat64ColumnType.String, false, true, false, null),
                ("StoredItem", Dat64ColumnType.ForeignRow, false, false, false, "BaseItemTypes"),
                ("XOffset", Dat64ColumnType.I32, false, false, false, null),
                ("YOffset", Dat64ColumnType.I32, false, false, false, null),
                ("FirstSlotIndex", Dat64ColumnType.I32, false, false, false, null),
                ("Width", Dat64ColumnType.I32, false, false, false, null),
                ("Height", Dat64ColumnType.I32, false, false, false, null),
                ("SlotSize", Dat64ColumnType.I32, false, false, false, null)),

            Build("HarvestCraftOptions", 1,
                ("Id", Dat64ColumnType.String, false, true, false, null),
                ("Text", Dat64ColumnType.String, false, false, false, null),
                ("Tier", Dat64ColumnType.ForeignRow, false, false, false, "HarvestCraftTiers"),
                ("Command", Dat64ColumnType.String, false, false, false, null),
                ("Parameters", Dat64ColumnType.String, false, false, false, null),
                ("MirageAchievements", Dat64ColumnType.ForeignRow, true, false, false, "AchievementItems"),
                ("HASH16", Dat64ColumnType.U16, false, false, false, null),
                ("Description", Dat64ColumnType.String, false, false, false, null),
                ("IsEnchant", Dat64ColumnType.Bool, false, false, false, null),
                ("LifeforceType", Dat64ColumnType.I32, false, false, false, null),
                ("LifeforceCost", Dat64ColumnType.I32, false, false, false, null),
                ("SacredCost", Dat64ColumnType.I32, false, false, false, null),
                ("IsProportionalToStackSize", Dat64ColumnType.Bool, false, false, false, null),
                ("NecropolisAchievements", Dat64ColumnType.ForeignRow, true, false, false, "AchievementItems"),
                ("GameMode", Dat64ColumnType.EnumRow, false, false, false, "GameModes"),
                ("RancourCost", Dat64ColumnType.I32, false, false, false, null)),

            Build("UniqueStashTypes", 3,
                ("Id", Dat64ColumnType.String, false, false, false, null),
                ("Order", Dat64ColumnType.I32, false, false, false, null),
                ("Width", Dat64ColumnType.I32, false, false, false, null),
                ("Height", Dat64ColumnType.I32, false, false, false, null),
                ("TotalCount", Dat64ColumnType.I32, false, false, false, null),
                (null, Dat64ColumnType.I32, false, false, false, null),
                ("Name", Dat64ColumnType.String, false, false, true, null),
                ("StandardCount", Dat64ColumnType.I32, false, false, false, null),
                ("Image", Dat64ColumnType.String, false, false, false, null),
                ("ChallengeLeagueCount", Dat64ColumnType.I32, false, false, false, null),
                ("IsDisabled", Dat64ColumnType.Bool, false, false, false, null)),

            Build("DropEffects", 3,
                ("Id", Dat64ColumnType.String, false, true, false, null),
                ("AOFile", Dat64ColumnType.String, false, false, false, null)),

            // 60 B, 481 stock rows. Companion table required by Game.exe for armour (and shield) BaseItemTypes rows.
            Build("ArmourTypes", 1,
                ("BaseItemTypesKey", Dat64ColumnType.ForeignRow, false, true, false, "BaseItemTypes"),
                ("ArmourMin", Dat64ColumnType.I32, false, false, false, null),
                ("ArmourMax", Dat64ColumnType.I32, false, false, false, null),
                ("EvasionMin", Dat64ColumnType.I32, false, false, false, null),
                ("EvasionMax", Dat64ColumnType.I32, false, false, false, null),
                ("EnergyShieldMin", Dat64ColumnType.I32, false, false, false, null),
                ("EnergyShieldMax", Dat64ColumnType.I32, false, false, false, null),
                ("IncreasedMovementSpeed", Dat64ColumnType.I32, false, false, false, null),
                ("WardMin", Dat64ColumnType.I32, false, false, false, null),
                ("WardMax", Dat64ColumnType.I32, false, false, false, null),
                (null, Dat64ColumnType.I32, false, false, false, null),
                (null, Dat64ColumnType.I32, false, false, false, null)),

            // 92 B, 51 stock rows. Companion table required by Game.exe for flask BaseItemTypes rows.
            Build("Flasks", 1,
                ("BaseItemTypesKey", Dat64ColumnType.ForeignRow, false, true, false, "BaseItemTypes"),
                ("Name", Dat64ColumnType.String, false, false, false, null),
                ("Type", Dat64ColumnType.EnumRow, false, false, false, "FlaskType"),
                ("LifePerUse", Dat64ColumnType.I32, false, false, false, null),
                ("ManaPerUse", Dat64ColumnType.I32, false, false, false, null),
                ("RecoveryTime", Dat64ColumnType.I32, false, false, false, null),
                ("BuffDefinitionsKey", Dat64ColumnType.ForeignRow, false, false, false, "BuffDefinitions"),
                ("BuffStatValues", Dat64ColumnType.I32, true, false, false, null),
                ("RecoveryTime2", Dat64ColumnType.I32, false, false, false, null),
                ("BuffStatValues2", Dat64ColumnType.I32, true, false, false, null)),

            // 40 B, 366 stock rows. Companion table required by Game.exe for weapon BaseItemTypes rows.
            Build("WeaponTypes", 1,
                ("BaseItemTypesKey", Dat64ColumnType.ForeignRow, false, true, false, "BaseItemTypes"),
                ("Critical", Dat64ColumnType.I32, false, false, false, null),
                ("Speed", Dat64ColumnType.I32, false, false, false, null),
                ("DamageMin", Dat64ColumnType.I32, false, false, false, null),
                ("DamageMax", Dat64ColumnType.I32, false, false, false, null),
                ("RangeMax", Dat64ColumnType.I32, false, false, false, null),
                (null, Dat64ColumnType.I32, false, false, false, null)),

            // 20 B, 98 stock rows. Companion table required by Game.exe for shield BaseItemTypes rows
            // (alongside ArmourTypes).
            Build("ShieldTypes", 1,
                ("BaseItemTypesKey", Dat64ColumnType.ForeignRow, false, true, false, "BaseItemTypes"),
                ("Block", Dat64ColumnType.I32, false, false, false, null)),

            Build("Maps", 1,
                ("BaseItemTypesKey", Dat64ColumnType.ForeignRow, false, true, false, "BaseItemTypes"),
                ("Regular_WorldAreasKey", Dat64ColumnType.ForeignRow, false, false, false, "WorldAreas"),
                ("Unique_WorldAreasKey", Dat64ColumnType.ForeignRow, false, false, false, "WorldAreas"),
                ("MapUpgrade_BaseItemTypesKey", Dat64ColumnType.ForeignRow, false, false, false, "BaseItemTypes"),
                ("MonsterPacksKeys", Dat64ColumnType.ForeignRow, true, false, false, "MonsterPacks"),
                ("AchievementItem", Dat64ColumnType.ForeignRow, false, false, false, "AchievementItems"),
                ("Tier", Dat64ColumnType.I32, false, false, false, null),
                ("Shaped_Base_MapsKey", Dat64ColumnType.Row, false, false, false, "Maps"),
                ("Shaped_AreaLevel", Dat64ColumnType.I32, false, false, false, null),
                ("UpgradedFrom_MapsKey", Dat64ColumnType.Row, false, false, false, "Maps"),
                ("MapsKey2", Dat64ColumnType.Row, false, false, false, "Maps"),
                ("MapsKey3", Dat64ColumnType.Row, false, false, false, "Maps"),
                ("MapGeneration", Dat64ColumnType.EnumRow, false, false, false, "MapGenerations"),
                (null, Dat64ColumnType.Bool, false, false, false, null),
                (null, Dat64ColumnType.Bool, false, false, false, null),
                (null, Dat64ColumnType.Bool, false, false, false, null)),

            Build("AtlasNode", 3,
                ("Id", Dat64ColumnType.String, false, true, false, null),
                ("Area1", Dat64ColumnType.ForeignRow, false, false, false, "WorldAreas"),
                (null, Dat64ColumnType.Bool, false, false, false, null),
                ("FlavourText", Dat64ColumnType.ForeignRow, false, false, false, "FlavourText"),
                ("Connections", Dat64ColumnType.Row, true, false, false, "AtlasNode"),
                (null, Dat64ColumnType.F32, false, false, false, null),
                (null, Dat64ColumnType.F32, false, false, false, null),
                (null, Dat64ColumnType.F32, false, false, false, null),
                (null, Dat64ColumnType.F32, false, false, false, null),
                (null, Dat64ColumnType.F32, false, false, false, null),
                ("UniqueArt", Dat64ColumnType.String, false, false, false, null),
                ("StartingNode", Dat64ColumnType.Bool, false, false, false, null),
                ("NotOnAtlas", Dat64ColumnType.Bool, false, false, false, null),
                ("DivCards", Dat64ColumnType.ForeignRow, true, false, false, "BaseItemTypes"),
                ("DivCardsHardmode", Dat64ColumnType.ForeignRow, true, false, false, "BaseItemTypes"),
                ("Tier", Dat64ColumnType.I32, false, false, false, null),
                ("HASH16", Dat64ColumnType.U16, false, false, false, null),
                ("IsUniqueMap", Dat64ColumnType.Bool, false, false, false, null),
                ("Region", Dat64ColumnType.ForeignRow, false, false, false, "AtlasRegions"),
                ("Node_DDSFile", Dat64ColumnType.String, false, false, false, null),
                ("IsNormalMap", Dat64ColumnType.Bool, false, false, false, null),
                ("RequiresSpecificItem", Dat64ColumnType.Bool, false, false, false, null),
                ("VoidstoneSlot", Dat64ColumnType.ForeignRow, false, false, false, "AtlasVoidstoneSlots"),
                ("MapDeviceLayout", Dat64ColumnType.ForeignRow, false, false, false, "MapDeviceLayouts"),
                ("QuestStates", Dat64ColumnType.I32, true, false, false, null),
                (null, Dat64ColumnType.Bool, false, false, false, null),
                ("NodeDisplayName", Dat64ColumnType.ForeignRow, false, false, false, "ClientStrings2"),
                ("Area2", Dat64ColumnType.ForeignRow, false, false, false, "WorldAreas"),
                (null, Dat64ColumnType.Bool, false, false, false, null),
                (null, Dat64ColumnType.Bool, false, false, false, null),
                (null, Dat64ColumnType.F32, false, false, false, null),
                (null, Dat64ColumnType.Bool, false, false, false, null),
                ("MapNodeHeader", Dat64ColumnType.ForeignRow, false, false, false, "MapNodeHeader"),
                (null, Dat64ColumnType.Bool, false, false, false, null),
                (null, Dat64ColumnType.I32, false, false, false, null)),

            Build("NPCTextAudio", 1,
                ("Id", Dat64ColumnType.String, false, true, false, null),
                ("Characters", Dat64ColumnType.ForeignRow, true, false, false, "Characters"),
                ("Text", Dat64ColumnType.String, false, false, true, null),
                ("Mono_AudioFile", Dat64ColumnType.String, false, false, false, null),
                ("Stereo_AudioFile", Dat64ColumnType.String, false, false, false, null),
                ("HasStereo", Dat64ColumnType.Bool, false, false, false, null),
                (null, Dat64ColumnType.Bool, false, false, false, null),
                ("Video", Dat64ColumnType.String, false, false, false, null),
                (null, Dat64ColumnType.I32, false, false, false, null),
                (null, Dat64ColumnType.I32, false, false, false, null),
                (null, Dat64ColumnType.I32, false, false, false, null),
                ("NPCs", Dat64ColumnType.ForeignRow, true, false, false, "NPCs"),
                ("NPCPortrait", Dat64ColumnType.ForeignRow, false, false, false, "NPCPortraits"),
                (null, Dat64ColumnType.Bool, false, false, false, null),
                (null, Dat64ColumnType.F32, false, false, false, null),
                ("Cooldown", Dat64ColumnType.ForeignRow, true, false, false, "MiscCooldowns"),
                (null, Dat64ColumnType.I32, false, false, false, null)),

            // 48 B. The level generator picks one of an area's topologies by Variant, then an orientation from Orientations.
            Build("Topologies", 1,
                ("Id", Dat64ColumnType.String, false, true, false, null),
                ("DGRFile", Dat64ColumnType.String, false, false, false, null),
                (null, Dat64ColumnType.I32, false, false, false, null),
                (null, Dat64ColumnType.I32, false, false, false, null),
                (null, Dat64ColumnType.I32, false, false, false, null),
                ("Orientations", Dat64ColumnType.I32, true, false, false, null),
                ("Variant", Dat64ColumnType.I32, false, false, false, null)),

            // 141 B, 21 stock rows. The client builds an ascendancy wheel per row; Character/ClassNo select the
            // Labyrinth class choice, so appended rows stay detached (see AscendancyAppendRules).
            Build(AscendancyAppendRules.TableName, 1,
                ("Id", Dat64ColumnType.String, false, true, false, null),
                ("ClassNo", Dat64ColumnType.I32, false, false, false, null),
                ("Character", Dat64ColumnType.ForeignRow, false, false, false, "Characters"),
                ("CoordinateRect", Dat64ColumnType.String, false, false, false, null),
                ("RGBFlavourTextColour", Dat64ColumnType.String, false, false, false, null),
                ("Name", Dat64ColumnType.String, false, false, false, null),
                ("FlavourText", Dat64ColumnType.String, false, false, false, null),
                ("OGGFile", Dat64ColumnType.String, false, false, false, null),
                ("PassiveTreeImage", Dat64ColumnType.String, false, false, false, null),
                (null, Dat64ColumnType.I32, false, false, false, null),
                (null, Dat64ColumnType.I32, false, false, false, null),
                ("BackgroundImage", Dat64ColumnType.String, false, false, false, null),
                ("LeagueName", Dat64ColumnType.String, false, false, false, null),
                ("LeagueFlavourText", Dat64ColumnType.String, false, false, false, null),
                ("LeagueBackgroundImage", Dat64ColumnType.String, false, false, false, null),
                ("LeaguePassiveTreeImage", Dat64ColumnType.String, false, false, false, null),
                (null, Dat64ColumnType.I32, false, false, false, null),
                (null, Dat64ColumnType.I32, false, false, false, null),
                ("LeagueIcon", Dat64ColumnType.String, false, false, false, null),
                ("Disabled", Dat64ColumnType.Bool, false, false, false, null)),

            // 112 B, 15 stock rows. Frames are sprite names, masks are .dds paths.
            Build(AscendancyArtAppendRules.TableName, 1,
                ("Id", Dat64ColumnType.String, false, true, false, null),
                ("StartNode", Dat64ColumnType.String, false, false, false, null),
                ("PassiveFrameNormal", Dat64ColumnType.String, false, false, false, null),
                ("PassiveFrameCanAllocate", Dat64ColumnType.String, false, false, false, null),
                ("PassiveFrameActive", Dat64ColumnType.String, false, false, false, null),
                ("PassiveFrameMask", Dat64ColumnType.String, false, false, false, null),
                ("NotableFrameNormal", Dat64ColumnType.String, false, false, false, null),
                ("NotableFrameCanAllocate", Dat64ColumnType.String, false, false, false, null),
                ("NotableFrameActive", Dat64ColumnType.String, false, false, false, null),
                ("NotableFrameMask", Dat64ColumnType.String, false, false, false, null),
                ("SocketFrameNormal", Dat64ColumnType.String, false, false, false, null),
                ("SocketFrameCanAllocate", Dat64ColumnType.String, false, false, false, null),
                ("SocketFrameActive", Dat64ColumnType.String, false, false, false, null),
                ("SocketFrameMask", Dat64ColumnType.String, false, false, false, null)),
        ];
    }
}
