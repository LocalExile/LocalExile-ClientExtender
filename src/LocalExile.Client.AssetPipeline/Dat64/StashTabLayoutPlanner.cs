using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using LocalExile.Client.Sdk.Assets;

namespace LocalExile.Client.AssetPipeline.Dat64;

/// <summary>Supported native Path of Exile specialty stash tab layout tables.</summary>
public enum NativeStashLayoutKind
{
    /// <summary><c>FragmentStashTabLayout</c> (multi-subtab, <c>StoredItems</c> array).</summary>
    Fragment = 0,

    /// <summary>
    /// <c>CurrencyStashTabLayout</c> (<c>StoredItem</c> scalar, <c>ShowIfEmpty</c>,
    /// <c>SlotGroup</c>).
    /// </summary>
    Currency = 1,

    /// <summary><c>EssenceStashTabLayout</c> (<c>StoredItem</c> scalar, <c>IsUpgradableEssenceSlot</c>).</summary>
    Essence = 2,

    /// <summary><c>DelveStashTabLayout</c> (<c>StoredItem</c> scalar, <c>SlotSize</c>, <c>HideIfEmpty</c>).</summary>
    Delve = 3,

    /// <summary><c>BlightStashTabLayout</c> (<c>StoredItem</c> scalar, <c>SlotSize</c>).</summary>
    Blight = 4,

    /// <summary><c>DeliriumStashTabLayout</c> (<c>StoredItem</c> scalar, <c>SlotSize</c>).</summary>
    Delirium = 5,

    /// <summary><c>Ultimatum</c> (<c>MetamorphosisStashTabLayout</c>).</summary>
    Ultimatum = 6,
}

/// <summary>Axis-aligned bounding box of a reserved stock layout slot used for overlap detection.</summary>
public readonly record struct StashTabSlotBox(string Id, int X, int Y, int Width, int Height)
{
    public bool Overlaps(int x, int y, int width, int height) =>
        Width > 0 && Height > 0 && width > 0 && height > 0 &&
        (long)x < (long)X + Width &&
        (long)x + width > X &&
        (long)y < (long)Y + Height &&
        (long)y + height > Y;
}

/// <summary>
/// Declarative <c>.datpatch.json</c> entry (<c>"stashSlots"</c>) allowing mods to register specialty
/// stash tab slots without hardcoding <c>XOffset</c>, <c>YOffset</c>, or <c>FirstSlotIndex</c>.
/// Expanded deterministically across all loaded mods by <see cref="StashTabLayoutPlanner.ExpandAll"/>.
/// </summary>
public sealed record StashTabSlotSpec
{
    /// <summary>Unique symbolic row key for the emitted <see cref="DatAppendEntry"/>.</summary>
    public required string Key { get; init; }

    /// <summary>Target <c>BaseItemTypes.Id</c> (or <c>"$ref:BaseItemTypes:&lt;key&gt;"</c>).</summary>
    public required string BaseItemTypeId { get; init; }

    /// <summary>Target specialty stash tab layout table.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public NativeStashLayoutKind TargetTable { get; init; } = NativeStashLayoutKind.Fragment;

    /// <summary><c>Tab</c> column value for <c>FragmentStashTabLayout</c>.</summary>
    public int Tab { get; init; }

    /// <summary><c>Subtab</c> column value for <c>FragmentStashTabLayout</c>.</summary>
    public int Subtab { get; init; }

    /// <summary><c>SlotGroup</c> column value for <c>CurrencyStashTabLayout</c>.</summary>
    public int SlotGroup { get; init; }

    /// <summary>Optional section/group name clustering items across multiple mods.</summary>
    public string? Group { get; init; }

    /// <summary>Ascending display order within the group (tie-broken by <see cref="Key"/>).</summary>
    public int Order { get; init; }

    /// <summary>Native slot size value (default <c>1</c>).</summary>
    public int SlotSize { get; init; } = 1;

    /// <summary>When <c>true</c>, hides the empty slot on supported tables.</summary>
    public bool HideIfEmpty { get; init; }
}

/// <summary>
/// Declarative request from a mod to place a single custom item into a shared native specialty stash tab
/// without hardcoding <c>XOffset</c>, <c>YOffset</c>, or <c>FirstSlotIndex</c>.
/// </summary>
public sealed record StashTabSlotDeclaration
{
    /// <summary>Unique symbolic row key for the emitted <see cref="DatAppendEntry"/>.</summary>
    public required string Key { get; init; }

    /// <summary>Target <c>BaseItemTypes.Id</c> (or <c>"$ref:BaseItemTypes:&lt;key&gt;"</c>).</summary>
    public required string BaseItemTypeId { get; init; }

    /// <summary>Optional section/group name used to cluster related items across multiple mods.</summary>
    public string? Group { get; init; }

    /// <summary>Ascending display order within the group (tie-broken by <see cref="Key"/>).</summary>
    public int Order { get; init; }

    /// <summary>Native slot size value (default <c>1</c>).</summary>
    public int SlotSize { get; init; } = 1;

    /// <summary>When <c>true</c>, hides the empty slot on supported tables.</summary>
    public bool HideIfEmpty { get; init; }

    /// <summary>Optional <c>SlotGroup</c> override for <c>CurrencyStashTabLayout</c>.</summary>
    public int? SlotGroupOverride { get; init; }
}

/// <summary>Layout configuration controlling target table, grid geometry, and collision avoidance.</summary>
public sealed record StashTabLayoutPlanOptions
{
    /// <summary>Target native stash tab layout table.</summary>
    public NativeStashLayoutKind TargetTable { get; init; } = NativeStashLayoutKind.Fragment;

    /// <summary><c>Tab</c> column value for <c>FragmentStashTabLayout</c>.</summary>
    public int Tab { get; init; }

    /// <summary><c>Subtab</c> column value for <c>FragmentStashTabLayout</c>.</summary>
    public int Subtab { get; init; }

    /// <summary><c>SlotGroup</c> column value for <c>CurrencyStashTabLayout</c>.</summary>
    public int SlotGroup { get; init; }

    /// <summary>Number of columns per row before wrapping to the next row.</summary>
    public int Columns { get; init; } = 5;

    /// <summary>Top-left X offset of the first slot.</summary>
    public int OriginX { get; init; } = 120;

    /// <summary>Top-left Y offset of the first slot.</summary>
    public int OriginY { get; init; } = 180;

    /// <summary>Horizontal stride between adjacent slot origins.</summary>
    public int CellWidth { get; init; } = 78;

    /// <summary>Vertical stride between adjacent slot rows.</summary>
    public int CellHeight { get; init; } = 78;

    /// <summary>Extra vertical gap inserted between distinct groups.</summary>
    public int GroupGapY { get; init; } = 28;

    /// <summary>Optional starting <c>FirstSlotIndex</c>; auto-picks after the highest reserved slot.</summary>
    public int? StartSlotIndex { get; init; }

    /// <summary>Occupied stock or manual <c>FirstSlotIndex</c> values that the planner must never assign.</summary>
    public IReadOnlyCollection<int> ReservedSlotIndices { get; init; } = [];

    /// <summary>Optional stock slot rectangles used to warn on visual overlap.</summary>
    public IReadOnlyList<StashTabSlotBox> ReservedBoxes { get; init; } = [];

    /// <summary>Optional stock row index to clone when emitting <see cref="DatAppendEntry"/> rows.</summary>
    public int? CloneFromRow { get; init; }
}

/// <summary>Resolved collision-free native slot assignment for a single declaration.</summary>
public sealed record PlannedStashSlot(
    StashTabSlotDeclaration Declaration,
    int FirstSlotIndex,
    int XOffset,
    int YOffset,
    int Column,
    int Row,
    int GroupIndex);

/// <summary>Deterministic multi-mod layout plan ready for emission as a <see cref="DatPatchDocument"/>.</summary>
public sealed record StashTabLayoutPlan(
    string TableName,
    StashTabLayoutPlanOptions Options,
    IReadOnlyList<PlannedStashSlot> Slots,
    IReadOnlyList<string> Warnings)
{
    /// <summary>
    /// Converts this layout plan into a declarative <see cref="DatPatchDocument"/> containing append entries
    /// matching the exact <see cref="Dat64SchemaRegistry"/> columns of <see cref="TableName"/>.
    /// </summary>
    public DatPatchDocument ToDatPatchDocument(string modId, IReadOnlyList<string>? depends = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modId);

        var appends = new List<DatAppendEntry>(Slots.Count);
        foreach (PlannedStashSlot slot in Slots)
        {
            string key = slot.Declaration.Key.Trim();
            string itemId = slot.Declaration.BaseItemTypeId.Trim();
            var fields = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase)
            {
                ["Id"] = JsonSerializer.SerializeToElement(key),
                ["XOffset"] = JsonSerializer.SerializeToElement(slot.XOffset),
                ["YOffset"] = JsonSerializer.SerializeToElement(slot.YOffset),
                ["FirstSlotIndex"] = JsonSerializer.SerializeToElement(slot.FirstSlotIndex),
                ["Width"] = JsonSerializer.SerializeToElement(1),
                ["Height"] = JsonSerializer.SerializeToElement(1),
            };

            string itemRef = itemId.StartsWith('$')
                ? itemId
                : $"$lookup:BaseItemTypes:{itemId}";

            switch (Options.TargetTable)
            {
                case NativeStashLayoutKind.Fragment:
                    fields["Tab"] = JsonSerializer.SerializeToElement(Options.Tab);
                    fields["Subtab"] = JsonSerializer.SerializeToElement(Options.Subtab);
                    fields["SlotSize"] = JsonSerializer.SerializeToElement(Math.Max(1, slot.Declaration.SlotSize));
                    fields["HideIfEmpty"] = JsonSerializer.SerializeToElement(slot.Declaration.HideIfEmpty);
                    fields["StoredItems"] = JsonSerializer.SerializeToElement(new[] { itemRef });
                    break;

                case NativeStashLayoutKind.Currency:
                    fields["StoredItem"] = JsonSerializer.SerializeToElement(itemRef);
                    fields["ShowIfEmpty"] = JsonSerializer.SerializeToElement(!slot.Declaration.HideIfEmpty);
                    fields["SlotGroup"] = JsonSerializer.SerializeToElement(
                        slot.Declaration.SlotGroupOverride ?? Options.SlotGroup);
                    break;

                case NativeStashLayoutKind.Essence:
                    // EssenceStashTabLayout has no SlotSize column in 3.29.3c/3.29.3d.
                    fields["StoredItem"] = JsonSerializer.SerializeToElement(itemRef);
                    fields["IsUpgradableEssenceSlot"] = JsonSerializer.SerializeToElement(false);
                    break;

                case NativeStashLayoutKind.Delve:
                    fields["StoredItem"] = JsonSerializer.SerializeToElement(itemRef);
                    fields["SlotSize"] = JsonSerializer.SerializeToElement(Math.Max(1, slot.Declaration.SlotSize));
                    fields["HideIfEmpty"] = JsonSerializer.SerializeToElement(slot.Declaration.HideIfEmpty);
                    break;

                default:
                    // Blight, Delirium, and Metamorphosis (Ultimatum).
                    fields["StoredItem"] = JsonSerializer.SerializeToElement(itemRef);
                    fields["SlotSize"] = JsonSerializer.SerializeToElement(Math.Max(1, slot.Declaration.SlotSize));
                    break;
            }

            appends.Add(new DatAppendEntry
            {
                Key = key,
                CloneFromRow = Options.CloneFromRow,
                Fields = fields,
            });
        }

        return new DatPatchDocument
        {
            ModId = modId.Trim(),
            Depends = depends ?? [],
            Tables = new Dictionary<string, DatTablePatch>(StringComparer.OrdinalIgnoreCase)
            {
                [TableName] = new DatTablePatch { Append = appends },
            },
        };
    }
}

/// <summary>
/// Deterministic multi-mod planner for native Path of Exile specialty stash tab layout tables
/// (<c>FragmentStashTabLayout</c>, <c>CurrencyStashTabLayout</c>, etc.).
/// Eliminates hardcoded <c>XOffset</c>/<c>YOffset</c>/<c>FirstSlotIndex</c> values and prevents
/// collisions with stock rows (such as <c>ScarabMercenaries1..4</c>).
/// </summary>
public static class StashTabLayoutPlanner
{
    /// <summary>Returns the canonical <c>.datc64</c> table name for <paramref name="kind"/>.</summary>
    public static string GetTableName(NativeStashLayoutKind kind) => kind switch
    {
        NativeStashLayoutKind.Fragment => "FragmentStashTabLayout",
        NativeStashLayoutKind.Currency => "CurrencyStashTabLayout",
        NativeStashLayoutKind.Essence => "EssenceStashTabLayout",
        NativeStashLayoutKind.Delve => "DelveStashTabLayout",
        NativeStashLayoutKind.Blight => "BlightStashTabLayout",
        NativeStashLayoutKind.Delirium => "DeliriumStashTabLayout",
        NativeStashLayoutKind.Ultimatum => "MetamorphosisStashTabLayout",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported stash layout table."),
    };

    /// <summary>
    /// Computes a deterministic, collision-free slot layout invariant to input registration order.
    /// </summary>
    public static StashTabLayoutPlan Plan(
        IEnumerable<StashTabSlotDeclaration> declarations,
        StashTabLayoutPlanOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(declarations);
        options ??= new StashTabLayoutPlanOptions();
        if (options.Columns <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Columns must be positive.");
        }

        if (options.CellWidth <= 0 || options.CellHeight <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "CellWidth and CellHeight must be positive.");
        }

        if (options.GroupGapY < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "GroupGapY cannot be negative.");
        }

        var list = declarations.ToList();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenItems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (StashTabSlotDeclaration decl in list)
        {
            ArgumentNullException.ThrowIfNull(decl);
            ArgumentException.ThrowIfNullOrWhiteSpace(decl.Key);
            ArgumentException.ThrowIfNullOrWhiteSpace(decl.BaseItemTypeId);
            if (!seenKeys.Add(decl.Key.Trim()))
            {
                throw new InvalidOperationException($"Duplicate stash layout slot key '{decl.Key}'.");
            }

            string normalizedItemId = NormalizeItemIdentity(decl.BaseItemTypeId);
            if (!seenItems.Add(normalizedItemId))
            {
                throw new InvalidOperationException(
                    $"Duplicate stash layout BaseItemTypeId '{decl.BaseItemTypeId}'.");
            }
        }

        var ordered = list
            .OrderBy(static d => d.Group?.Trim() ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static d => d.Order)
            .ThenBy(static d => d.Key.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (ordered.Count == 0)
        {
            return new StashTabLayoutPlan(GetTableName(options.TargetTable), options, [], []);
        }

        var reserved = new HashSet<int>(options.ReservedSlotIndices);
        long startSlot = options.StartSlotIndex ?? (reserved.Count > 0 ? (long)reserved.Max() + 1L : 0L);
        if (startSlot < 0)
        {
            startSlot = 0;
        }

        if (startSlot > int.MaxValue)
        {
            throw new InvalidOperationException("Stash tab slot index space exhausted.");
        }

        int nextSlot = (int)startSlot;
        var planned = new List<PlannedStashSlot>(ordered.Count);
        var warnings = new List<string>();
        string? currentGroup = null;
        int groupIndex = -1;
        int localIndex = 0;
        long cursorY = options.OriginY;

        foreach (StashTabSlotDeclaration decl in ordered)
        {
            string normalizedGroup = decl.Group?.Trim() ?? string.Empty;
            if (currentGroup is null ||
                !string.Equals(currentGroup, normalizedGroup, StringComparison.OrdinalIgnoreCase))
            {
                if (currentGroup is not null)
                {
                    long prevRows = ((long)localIndex + options.Columns - 1L) / options.Columns;
                    cursorY = checked(cursorY + (prevRows * options.CellHeight) + options.GroupGapY);
                }

                currentGroup = normalizedGroup;
                groupIndex++;
                localIndex = 0;
            }

            while (reserved.Contains(nextSlot))
            {
                if (nextSlot == int.MaxValue)
                {
                    throw new InvalidOperationException("Stash tab slot index space exhausted.");
                }

                nextSlot++;
            }

            int slotIndex = nextSlot;
            reserved.Add(slotIndex);
            if (nextSlot < int.MaxValue)
            {
                nextSlot++;
            }

            int col = localIndex % options.Columns;
            int row = localIndex / options.Columns;
            int x = checked((int)((long)options.OriginX + ((long)col * options.CellWidth)));
            int y = checked((int)(cursorY + ((long)row * options.CellHeight)));

            foreach (StashTabSlotBox box in options.ReservedBoxes)
            {
                if (box.Overlaps(x, y, options.CellWidth, options.CellHeight))
                {
                    warnings.Add(
                        $"Slot '{decl.Key.Trim()}' ({x},{y}) overlaps reserved stock slot " +
                        $"'{box.Id}' ({box.X},{box.Y}).");
                }
            }

            planned.Add(new PlannedStashSlot(decl, slotIndex, x, y, col, row, groupIndex));
            localIndex++;
        }

        return new StashTabLayoutPlan(GetTableName(options.TargetTable), options, planned, warnings);
    }

    /// <summary>
    /// Collects occupied <c>FirstSlotIndex</c> values from a stock stash layout <see cref="Dat64Table"/>,
    /// optionally filtered by <c>Tab</c> and <c>Subtab</c> (for <c>FragmentStashTabLayout</c>).
    /// </summary>
    public static HashSet<int> CollectReservedSlots(
        Dat64Table table,
        Dat64TableSchema schema,
        int? tabFilter = null,
        int? subtabFilter = null)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(schema);
        var reserved = new HashSet<int>();

        Dat64ColumnSchema? firstSlotCol = schema.Columns.FirstOrDefault(
            static c => string.Equals(c.Name, "FirstSlotIndex", StringComparison.OrdinalIgnoreCase));
        if (firstSlotCol is null)
        {
            return reserved;
        }

        Dat64ColumnSchema? tabCol = tabFilter.HasValue
            ? schema.Columns.FirstOrDefault(
                static c => string.Equals(c.Name, "Tab", StringComparison.OrdinalIgnoreCase))
            : null;
        if (tabFilter.HasValue && tabCol is null)
        {
            throw new InvalidDataException(
                $"Table '{schema.Name}' is missing required 'Tab' column for tab filtering.");
        }

        Dat64ColumnSchema? subtabCol = subtabFilter.HasValue
            ? schema.Columns.FirstOrDefault(
                static c => string.Equals(c.Name, "Subtab", StringComparison.OrdinalIgnoreCase))
            : null;
        if (subtabFilter.HasValue && subtabCol is null)
        {
            throw new InvalidDataException(
                $"Table '{schema.Name}' is missing required 'Subtab' column for subtab filtering.");
        }

        for (int row = 0; row < table.RowCount; row++)
        {
            if (tabCol is not null && table.ReadInt32(row, tabCol.Offset) != tabFilter!.Value)
            {
                continue;
            }

            if (subtabCol is not null && table.ReadInt32(row, subtabCol.Offset) != subtabFilter!.Value)
            {
                continue;
            }

            int slot = table.ReadInt32(row, firstSlotCol.Offset);
            if (slot >= 0)
            {
                reserved.Add(slot);
            }
        }

        return reserved;
    }

    /// <summary>
    /// Expands declarative <see cref="DatPatchDocument.StashSlots"/> across all loaded mods in one
    /// deterministic pass, reserving both stock indices from <paramref name="source"/> and any manual
    /// <c>Append</c> entries already targeting the same table.
    /// </summary>
    public static List<DatPatchDocument> ExpandAll(
        IReadOnlyList<DatPatchDocument> mods,
        IDat64Source source,
        Dat64SchemaRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(mods);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(registry);

        if (mods.All(static m => m.StashSlots is null || m.StashSlots.Count == 0))
        {
            return [.. mods];
        }

        // Partition only on tables that genuinely partition slot indices:
        // Fragment partitions by (Tab, Subtab); all other specialty tables share one flat slot space.
        var groups = new Dictionary<(NativeStashLayoutKind Kind, int Tab, int Subtab),
            List<(int ModIndex, StashTabSlotSpec Spec)>>();
        var seenKeysByTable = new Dictionary<NativeStashLayoutKind, HashSet<string>>();
        for (int mi = 0; mi < mods.Count; mi++)
        {
            DatPatchDocument mod = mods[mi];
            if (mod.StashSlots is null)
            {
                continue;
            }

            foreach (StashTabSlotSpec spec in mod.StashSlots)
            {
                if (spec is null ||
                    string.IsNullOrWhiteSpace(spec.Key) ||
                    string.IsNullOrWhiteSpace(spec.BaseItemTypeId))
                {
                    throw new InvalidDataException(
                        $"Mod '{mod.ModId}' contains a null or incomplete stashSlots entry.");
                }

                if (!Enum.IsDefined(spec.TargetTable))
                {
                    throw new InvalidDataException(
                        $"Mod '{mod.ModId}' contains an invalid targetTable '{spec.TargetTable}'.");
                }

                if (!seenKeysByTable.TryGetValue(spec.TargetTable, out HashSet<string>? tableKeys))
                {
                    tableKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    seenKeysByTable[spec.TargetTable] = tableKeys;
                }

                if (!tableKeys.Add(spec.Key.Trim()))
                {
                    throw new InvalidOperationException(
                        $"Duplicate stash layout slot key '{spec.Key}' in table '{spec.TargetTable}'.");
                }

                int tab = spec.TargetTable == NativeStashLayoutKind.Fragment ? spec.Tab : 0;
                int subtab = spec.TargetTable == NativeStashLayoutKind.Fragment ? spec.Subtab : 0;
                var bucketKey = (spec.TargetTable, tab, subtab);
                if (!groups.TryGetValue(bucketKey, out List<(int, StashTabSlotSpec)>? bucket))
                {
                    bucket = [];
                    groups[bucketKey] = bucket;
                }

                bucket.Add((mi, spec));
            }
        }

        var extraAppends = new Dictionary<(int ModIndex, string TableName), List<DatAppendEntry>>();
        foreach (var (bucketKey, bucket) in groups)
        {
            (NativeStashLayoutKind kind, int tab, int subtab) = bucketKey;
            string tableName = GetTableName(kind);
            HashSet<int> reserved = [];
            Dat64TableSchema? schema = null;
            Dat64Table? stockTable = null;
            if (registry.TryGetTable(tableName, out schema) &&
                schema is not null &&
                source.TryReadTable(tableName, out byte[] raw) &&
                raw.Length > 0)
            {
                stockTable = Dat64Table.Parse(raw);
                if (stockTable.RowStride != schema.RowStride)
                {
                    throw new InvalidDataException(
                        $"Stock table '{tableName}' row stride {stockTable.RowStride} does not match " +
                        $"schema stride {schema.RowStride}.");
                }

                reserved = CollectReservedSlots(
                    stockTable,
                    schema,
                    tabFilter: kind == NativeStashLayoutKind.Fragment ? tab : null,
                    subtabFilter: kind == NativeStashLayoutKind.Fragment ? subtab : null);
            }

            // Also reserve FirstSlotIndex values already claimed by manual Append entries on this table.
            CollectManualAppendedSlots(mods, tableName, kind, tab, subtab, schema, stockTable, reserved);

            var ownerByKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var decls = new List<StashTabSlotDeclaration>(bucket.Count);
            foreach ((int modIndex, StashTabSlotSpec spec) in bucket)
            {
                string trimmedKey = spec.Key.Trim();
                ownerByKey[trimmedKey] = modIndex;
                decls.Add(new StashTabSlotDeclaration
                {
                    Key = trimmedKey,
                    BaseItemTypeId = spec.BaseItemTypeId.Trim(),
                    Group = spec.Group,
                    Order = spec.Order,
                    SlotSize = spec.SlotSize,
                    HideIfEmpty = spec.HideIfEmpty,
                    SlotGroupOverride = kind == NativeStashLayoutKind.Currency ? spec.SlotGroup : null,
                });
            }

            StashTabLayoutPlan plan = Plan(
                decls,
                new StashTabLayoutPlanOptions
                {
                    TargetTable = kind,
                    Tab = tab,
                    Subtab = subtab,
                    ReservedSlotIndices = reserved,
                });

            DatPatchDocument emitted = plan.ToDatPatchDocument("lece.stash_layout_planner");
            foreach (DatAppendEntry entry in emitted.Tables[tableName].Append)
            {
                int ownerModIdx = ownerByKey[entry.Key.Trim()];
                var appendKey = (ownerModIdx, tableName);
                if (!extraAppends.TryGetValue(appendKey, out List<DatAppendEntry>? list))
                {
                    list = [];
                    extraAppends[appendKey] = list;
                }

                list.Add(entry);
            }
        }

        var result = new List<DatPatchDocument>(mods.Count);
        for (int mi = 0; mi < mods.Count; mi++)
        {
            DatPatchDocument mod = mods[mi];
            if (mod.StashSlots is null || mod.StashSlots.Count == 0)
            {
                result.Add(mod);
                continue;
            }

            var tables = new Dictionary<string, DatTablePatch>(StringComparer.OrdinalIgnoreCase);
            if (mod.Tables is not null)
            {
                foreach (KeyValuePair<string, DatTablePatch> kv in mod.Tables)
                {
                    if (kv.Value is null)
                    {
                        continue;
                    }

                    string trimmedTable = kv.Key.Trim();
                    if (tables.TryGetValue(trimmedTable, out DatTablePatch? prior))
                    {
                        tables[trimmedTable] = prior with
                        {
                            Append = [.. (prior.Append ?? []), .. (kv.Value.Append ?? [])],
                            Modify = [.. (prior.Modify ?? []), .. (kv.Value.Modify ?? [])],
                        };
                    }
                    else
                    {
                        tables[trimmedTable] = kv.Value;
                    }
                }
            }

            foreach (((int ownerIdx, string tableName), List<DatAppendEntry> added) in extraAppends)
            {
                if (ownerIdx != mi)
                {
                    continue;
                }

                if (tables.TryGetValue(tableName, out DatTablePatch? existing))
                {
                    tables[tableName] = existing with { Append = [.. (existing.Append ?? []), .. added] };
                }
                else
                {
                    tables[tableName] = new DatTablePatch { Append = added };
                }
            }

            result.Add(mod with { Tables = tables, StashSlots = [] });
        }

        return result;
    }

    private static string NormalizeItemIdentity(string raw)
    {
        const string LookupPrefix = "$lookup:BaseItemTypes:";
        string trimmed = raw.Trim();
        return trimmed.StartsWith(LookupPrefix, StringComparison.OrdinalIgnoreCase)
            ? trimmed[LookupPrefix.Length..].Trim()
            : trimmed;
    }

    private static void CollectManualAppendedSlots(
        IReadOnlyList<DatPatchDocument> mods,
        string tableName,
        NativeStashLayoutKind kind,
        int tab,
        int subtab,
        Dat64TableSchema? schema,
        Dat64Table? stockTable,
        HashSet<int> reserved)
    {
        foreach (DatPatchDocument mod in mods)
        {
            if (mod.Tables is null)
            {
                continue;
            }

            foreach (KeyValuePair<string, DatTablePatch> kv in mod.Tables)
            {
                if (!string.Equals(kv.Key.Trim(), tableName, StringComparison.OrdinalIgnoreCase) ||
                    kv.Value?.Append is null)
                {
                    continue;
                }

                foreach (DatAppendEntry entry in kv.Value.Append)
                {
                    if (entry is null)
                    {
                        continue;
                    }

                    int? clonedRow = TryResolveClonedRow(entry, schema, stockTable);
                    if (kind == NativeStashLayoutKind.Fragment)
                    {
                        if (TryReadEntryIntField(entry, "Tab", schema, stockTable, clonedRow, out int entryTab) &&
                            entryTab != tab)
                        {
                            continue;
                        }

                        if (TryReadEntryIntField(
                                entry, "Subtab", schema, stockTable, clonedRow, out int entrySubtab) &&
                            entrySubtab != subtab)
                        {
                            continue;
                        }
                    }

                    if (TryReadEntryIntField(
                            entry, "FirstSlotIndex", schema, stockTable, clonedRow, out int slot) &&
                        slot >= 0)
                    {
                        reserved.Add(slot);
                    }
                }
            }
        }
    }

    private static int? TryResolveClonedRow(
        DatAppendEntry entry,
        Dat64TableSchema? schema,
        Dat64Table? stockTable)
    {
        if (schema is null || stockTable is null || stockTable.RowStride != schema.RowStride)
        {
            return null;
        }

        if (entry.CloneFromRow is int rowIdx && rowIdx >= 0 && rowIdx < stockTable.RowCount)
        {
            return rowIdx;
        }

        if (!string.IsNullOrWhiteSpace(entry.CloneFromId) &&
            schema.PrimaryIdColumn is { Type: Dat64ColumnType.String, IsArray: false } idCol)
        {
            string targetId = entry.CloneFromId.Trim();
            for (int r = 0; r < stockTable.RowCount; r++)
            {
                if (string.Equals(
                        stockTable.ReadString(r, idCol.Offset),
                        targetId,
                        StringComparison.OrdinalIgnoreCase))
                {
                    return r;
                }
            }
        }

        return null;
    }

    private static bool TryReadEntryIntField(
        DatAppendEntry entry,
        string name,
        Dat64TableSchema? schema,
        Dat64Table? stockTable,
        int? clonedRow,
        out int value)
    {
        value = 0;
        if (entry.Fields is not null && TryReadIntField(entry.Fields, name, schema, out value))
        {
            return true;
        }

        if (clonedRow is int row && schema is not null && stockTable is not null)
        {
            Dat64ColumnSchema? col = schema.Columns.FirstOrDefault(
                c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
            if (col is not null && col.Offset + 4 <= stockTable.RowStride)
            {
                value = stockTable.ReadInt32(row, col.Offset);
                return true;
            }
        }

        return false;
    }

    private static bool TryReadIntField(
        IReadOnlyDictionary<string, JsonElement> fields,
        string name,
        Dat64TableSchema? schema,
        out int value)
    {
        value = 0;
        int? targetOffset = schema?.Columns.FirstOrDefault(
            c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))?.Offset;

        foreach (KeyValuePair<string, JsonElement> kv in fields)
        {
            bool matches = string.Equals(kv.Key.Trim(), name, StringComparison.OrdinalIgnoreCase);
            if (!matches && targetOffset.HasValue && schema!.TryResolveColumn(kv.Key.Trim(), out var col) &&
                col is not null)
            {
                matches = col.Offset == targetOffset.Value;
            }

            if (!matches)
            {
                continue;
            }

            if (kv.Value.ValueKind == JsonValueKind.Number && kv.Value.TryGetInt32(out value))
            {
                return true;
            }

            if (kv.Value.ValueKind == JsonValueKind.String && kv.Value.GetString() is string raw)
            {
                ReadOnlySpan<char> span = raw.AsSpan().Trim();
                if (span.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(span[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value))
                {
                    return true;
                }

                if (int.TryParse(span, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Encodes the procedural blank slate-teal engraved stone background directly into a PoE-compatible
    /// uncompressed RGBA8 <c>.dds</c> texture (zero copyrighted assets), ready for placement in a mod's
    /// <c>Client/Mods/.merged-cache/</c> overlay.
    /// Note: this helper returns only the raw <c>.dds</c> bytes and omits PoE 3.29's paired
    /// <c>.dds.header</c>; callers that need both files must call
    /// <see cref="DdsCodec.EncodePoeRgba8Dds"/> directly.
    /// </summary>
    public static byte[] GenerateBlankBackgroundDds(int size = 256)
    {
        byte[] rgba = GenerateBlankBackgroundRgba32(size);
        DdsCodec.EncodePoeRgba8Dds(rgba, size, size, out byte[] ddsBytes, out _);
        return ddsBytes;
    }

    /// <summary>
    /// Generates a seamless 100%-original procedural slate-teal engraved stone background image (RGBA32)
    /// with zero copyrighted GGG/PoE assets, suitable for encoding to DDS inside a mod's local overlay cache.
    /// </summary>
    public static byte[] GenerateBlankBackgroundRgba32(int size = 256)
    {
        if (size <= 0 || size > DdsCodec.MaxTextureDimension)
        {
            throw new ArgumentOutOfRangeException(
                nameof(size),
                $"Size must be between 1 and {DdsCodec.MaxTextureDimension}.");
        }

        int byteCount = checked((int)((long)size * size * 4L));
        var rgba = new byte[byteCount];
        float invSize = 1f / size;

        static float Hash2D(int ix, int iy)
        {
            unchecked
            {
                uint h = (uint)(ix * 374761393 + iy * 668265263);
                h = (h ^ (h >> 13)) * 1274126177u;
                return ((h ^ (h >> 16)) & 0xFFFFu) / 65535f;
            }
        }

        static float SmoothNoise(float u, float v, int period)
        {
            float px = u * period;
            float py = v * period;
            int x0 = ((int)MathF.Floor(px)) % period;
            int y0 = ((int)MathF.Floor(py)) % period;
            if (x0 < 0) x0 += period;
            if (y0 < 0) y0 += period;
            int x1 = (x0 + 1) % period;
            int y1 = (y0 + 1) % period;
            float fx = px - MathF.Floor(px);
            float fy = py - MathF.Floor(py);
            fx = fx * fx * (3f - 2f * fx);
            fy = fy * fy * (3f - 2f * fy);
            float n00 = Hash2D(x0, y0);
            float n10 = Hash2D(x1, y0);
            float n01 = Hash2D(x0, y1);
            float n11 = Hash2D(x1, y1);
            float nx0 = n00 + ((n10 - n00) * fx);
            float nx1 = n01 + ((n11 - n01) * fx);
            return nx0 + ((nx1 - nx0) * fy);
        }

        for (int y = 0; y < size; y++)
        {
            float v = y * invSize;
            float dy = (v - 0.5f) * 2f;
            for (int x = 0; x < size; x++)
            {
                float u = x * invSize;
                float dx = (u - 0.5f) * 2f;

                float distSq = (dx * dx * 0.85f) + (dy * dy * 0.72f);
                float vig = Math.Clamp(1f - (distSq * 0.55f), 0.28f, 1.0f);

                float n = (SmoothNoise(u, v, 4) * 0.5f)
                    + (SmoothNoise(u, v, 9) * 0.3f)
                    + (SmoothNoise(u, v, 19) * 0.2f);

                float d1 = MathF.Abs(((u + v) * 6f) - MathF.Round((u + v) * 6f));
                float d2 = MathF.Abs(((u - v) * 6f) - MathF.Round((u - v) * 6f));
                float etch = (d1 < 0.045f || d2 < 0.045f) ? (0.4f + (n * 0.6f)) : 0f;

                float grain = (Hash2D(x, y) - 0.5f) * 0.05f;
                float lum = Math.Clamp(0.30f + (n * 0.12f) + (etch * 0.06f) + grain, 0.14f, 0.60f) * vig;

                int idx = ((y * size) + x) * 4;
                rgba[idx] = (byte)Math.Clamp((int)(lum * 62f), 0, 255);
                rgba[idx + 1] = (byte)Math.Clamp((int)(lum * 94f), 0, 255);
                rgba[idx + 2] = (byte)Math.Clamp((int)(lum * 92f), 0, 255);
                rgba[idx + 3] = 255;
            }
        }

        return rgba;
    }
}
