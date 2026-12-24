using System.Collections.Frozen;
using System.Text.Json;

namespace LocalExile.Client.AssetPipeline.Dat64;

/// <summary>
/// Rules for Atlas ascendancy nodes: <c>PassiveSkills</c> rows appended for an <c>Ascendancy</c> row that a mod appends
/// under <see cref="AscendancyAppendRules"/>. Violations are reported as <c>DAT038</c>.
/// </summary>
/// <remarks>
/// <para>
/// <c>PassiveSkills</c> is otherwise an offline-only node table. A patch opts into these rules when one of its appended
/// rows sets <c>AscendancyKey</c> to <c>$ref:Ascendancy:&lt;key&gt;</c>. The whole patch must then follow them, and the
/// merged table may go to the runtime cache.
/// </para>
/// <para>
/// Every row clones a stock Atlas node, keeps the Atlas skill type and adds no client-side gameplay of its own: no
/// keystone, jewel socket, mastery, Atlas group, buff, granted skill, skill points, class or expansion data. Each row
/// belongs to a class-less <c>Ascendancy</c> row appended by the same mod or by one it depends on, which keeps it out of
/// the character tree, the Labyrinth and the stock Atlas tree. <c>PassiveSkillGraphId</c> links the row to the
/// separately shipped <c>.psg</c>; the merger checks that no stock row or other mod uses it.
/// </para>
/// </remarks>
public static class AscendancyNodeAppendRules
{
    public const string TableName = "PassiveSkills";

    public const string DiagnosticCode = "DAT038";

    /// <summary>Most nodes one appended ascendancy may have. The largest 3.29.3d ascendancy (Ascendant) has 104.</summary>
    public const int MaxNodesPerAscendancy = 128;

    /// <summary><c>PassiveSkillTypes</c> row of the Atlas tree.</summary>
    public const int AtlasSkillType = 1;

    /// <summary>Highest usable <c>PassiveSkillGraphId</c>: the client reads <c>0xffff</c> as "no node".</summary>
    public const int MaxGraphId = ushort.MaxValue - 1;

    private const string RefPrefix = "$ref:";

    /// <summary>Columns a patch may set. Every other column must stay false, 0, null or empty in the merged row.</summary>
    internal static FrozenSet<string> WritableColumns { get; } = new[]
    {
        "Id", "Icon_DDSFile", "Name", "FlavourText", "PassiveSkillGraphId", "AscendancyKey", "IsAscendancyStartingNode",
        "IsNotable", "SkillType", "SoundEffect", "ReminderStrings",
        "Stats", "Stat1Value", "Stat2Value", "Stat3Value", "Stat4Value", "Stat5Value",
        "NameHardmode", "HasHardmodeAlternate", "StatsHardmode",
        "Stat1ValueHardmode", "Stat2ValueHardmode", "Stat3ValueHardmode", "Stat4ValueHardmode", "Stat5ValueHardmode",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static bool IsPassiveSkillsTable(string tableName)
    {
        ArgumentNullException.ThrowIfNull(tableName);
        return tableName.Trim().Equals(TableName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Whether a table patch adds Atlas ascendancy nodes: a <c>PassiveSkills</c> patch with at least one appended row whose
    /// <c>AscendancyKey</c> is a <c>$ref:Ascendancy:</c> reference.
    /// </summary>
    public static bool IsAscendancyNodePatch(string tableName, DatTablePatch? patch)
    {
        ArgumentNullException.ThrowIfNull(tableName);
        if (patch?.Append is null || !IsPassiveSkillsTable(tableName))
        {
            return false;
        }

        Dat64TableSchema schema = Dat64SchemaRegistry.LoadDefault329().GetRequiredTable(TableName);
        return patch.Append.Any(entry => entry?.Fields is not null && TryGetAscendancyKey(entry, schema, out _));
    }

    /// <summary>Checks an Atlas ascendancy node patch without stock data. Returns one message per violation.</summary>
    public static IReadOnlyList<string> Validate(DatTablePatch patch, Dat64TableSchema schema)
    {
        ArgumentNullException.ThrowIfNull(patch);
        ArgumentNullException.ThrowIfNull(schema);
        var errors = new List<string>();
        if (patch.Modify.Count > 0)
        {
            errors.Add($"{TableName} with Atlas ascendancy nodes is append-only; {patch.Modify.Count} modify entries would change stock rows.");
        }

        var nodes = new Dictionary<string, (int Count, int Starts)>(StringComparer.OrdinalIgnoreCase);
        foreach (DatAppendEntry entry in patch.Append)
        {
            string key = entry.Key?.Trim() ?? string.Empty;
            string where = $"{TableName} append '{key}'";
            if (entry.CloneFromRow is null && string.IsNullOrWhiteSpace(entry.CloneFromId))
            {
                errors.Add($"{where} needs cloneFromId or cloneFromRow; Atlas ascendancy nodes start from a stock Atlas node.");
            }

            if (!TryGetAscendancyKey(entry, schema, out string? ascendancy))
            {
                errors.Add($"{where} must set AscendancyKey to '$ref:Ascendancy:<key>' of an appended Ascendancy row; a patch with Atlas ascendancy nodes cannot append other {TableName} rows.");
            }

            bool hasGraphId = false;
            bool start = false;
            foreach (var (field, value) in entry.Fields)
            {
                if (!schema.TryResolveColumn(field, out Dat64ColumnSchema? column) || column is null)
                {
                    continue; // The merger reports unknown columns.
                }

                if (!WritableColumns.Contains(column.Name))
                {
                    errors.Add($"{where} cannot set {column.Name}; Atlas ascendancy nodes keep it {NeutralText(column)}.");
                    continue;
                }

                switch (column.Name)
                {
                    case "Id" when !TryGetText(value, out string? id) || !string.Equals(id, key, StringComparison.Ordinal):
                        errors.Add($"{where} sets Id to a value other than its key; omit Id or set it to '{key}'.");
                        break;
                    case "PassiveSkillGraphId":
                        hasGraphId = value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int graphId) &&
                            graphId is > 0 and <= MaxGraphId;
                        break;
                    case "SkillType" when value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int skillType) ||
                        skillType != AtlasSkillType:
                        errors.Add($"{where} must keep SkillType {AtlasSkillType} (Atlas).");
                        break;
                    case "IsAscendancyStartingNode":
                        start = value.ValueKind == JsonValueKind.True ||
                            (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int flag) && flag != 0);
                        break;
                }
            }

            foreach (string arrayColumn in entry.ArrayOps.Keys)
            {
                if (schema.TryResolveColumn(arrayColumn, out Dat64ColumnSchema? column) && column is not null &&
                    !WritableColumns.Contains(column.Name))
                {
                    errors.Add($"{where} cannot change {column.Name} with arrayOps; Atlas ascendancy nodes keep it empty.");
                }
            }

            if (!hasGraphId)
            {
                errors.Add($"{where} must set PassiveSkillGraphId to a graph id from 1 to {MaxGraphId} that matches its node in the shipped .psg.");
            }

            if (ascendancy is not null)
            {
                nodes.TryGetValue(ascendancy, out var tally);
                nodes[ascendancy] = (tally.Count + 1, tally.Starts + (start ? 1 : 0));
            }
        }

        foreach (var (ascendancy, (count, starts)) in nodes.OrderBy(n => n.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (count > MaxNodesPerAscendancy)
            {
                errors.Add($"Ascendancy '{ascendancy}' has {count} nodes; the limit is {MaxNodesPerAscendancy}.");
            }

            if (starts > 1)
            {
                errors.Add($"Ascendancy '{ascendancy}' has {starts} rows with IsAscendancyStartingNode; it needs exactly one.");
            }
        }

        return errors;
    }

    /// <summary>Reads the <c>Ascendancy</c> key that an appended row's <c>AscendancyKey</c> refers to.</summary>
    internal static bool TryGetAscendancyKey(DatAppendEntry entry, Dat64TableSchema schema, out string? ascendancyKey)
    {
        ascendancyKey = null;
        foreach (var (field, value) in entry.Fields)
        {
            if (!schema.TryResolveColumn(field, out Dat64ColumnSchema? column) || column?.Name != "AscendancyKey" ||
                !TryGetText(value, out string? text) || !text!.StartsWith(RefPrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Same parsing as the merger's symbolic references: table and key are trimmed, the table ignores case.
            string remainder = text[RefPrefix.Length..];
            int separator = remainder.IndexOf(':', StringComparison.Ordinal);
            if (separator > 0 &&
                remainder[..separator].Trim().Equals(AscendancyAppendRules.TableName, StringComparison.OrdinalIgnoreCase) &&
                remainder[(separator + 1)..].Trim() is { Length: > 0 } key)
            {
                ascendancyKey = key;
                return true;
            }
        }

        return false;
    }

    internal static string NeutralText(Dat64ColumnSchema column) => column switch
    {
        { IsArray: true } or { Type: Dat64ColumnType.Array } => "empty",
        { Type: Dat64ColumnType.Bool } => "false",
        { Type: Dat64ColumnType.ForeignRow or Dat64ColumnType.Row } => "null",
        { Type: Dat64ColumnType.String } => "empty",
        _ => "0",
    };

    internal static InvalidOperationException Error(string modId, string message) =>
        new($"{DiagnosticCode}: Mod '{modId}': {message}");

    private static bool TryGetText(JsonElement value, out string? text)
    {
        text = null;
        if (value.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        try
        {
            text = value.GetString();
            return text is not null;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}
