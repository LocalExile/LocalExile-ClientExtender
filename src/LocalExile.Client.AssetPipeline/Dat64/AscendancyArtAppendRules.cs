using System.Text.Json;

namespace LocalExile.Client.AssetPipeline.Dat64;

/// <summary>
/// Rules for mod rows appended to the 3.29.3d <c>PassiveSkillTreeUIArtAscendancy</c> table, reported as <c>DAT039</c>.
/// </summary>
/// <remarks>
/// A row holds the start node and frame art of an ascendancy wheel: sprite names for the frames, <c>.dds</c> paths for
/// the masks. The client draws every ascendancy with the stock <c>Default</c> row; the host gives a mod's Atlas
/// ascendancy the row whose <c>Id</c> equals its ascendancy id. Mods append only, so stock ascendancies keep their art.
/// Every appended row clones a stock template and uses its append key as <c>Id</c>. Stock rows leave some masks and
/// the socket columns empty, so only <c>StartNode</c> and the passive and notable frames have to be set.
/// </remarks>
public static class AscendancyArtAppendRules
{
    public const string TableName = "PassiveSkillTreeUIArtAscendancy";

    public const string DiagnosticCode = "DAT039";

    /// <summary>Columns that no stock row leaves empty, besides <c>Id</c>.</summary>
    internal static IReadOnlyList<string> RequiredColumns { get; } =
    [
        "StartNode",
        "PassiveFrameNormal", "PassiveFrameCanAllocate", "PassiveFrameActive",
        "NotableFrameNormal", "NotableFrameCanAllocate", "NotableFrameActive",
    ];

    public static bool IsAscendancyArtTable(string tableName)
    {
        ArgumentNullException.ThrowIfNull(tableName);
        return tableName.Trim().Equals(TableName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Checks a table patch without stock data. Returns one message per violation.</summary>
    public static IReadOnlyList<string> Validate(DatTablePatch patch, Dat64TableSchema schema)
    {
        ArgumentNullException.ThrowIfNull(patch);
        ArgumentNullException.ThrowIfNull(schema);
        var errors = new List<string>();
        if (patch.Modify.Count > 0)
        {
            errors.Add($"{TableName} is append-only; {patch.Modify.Count} modify entries would change stock rows.");
        }

        foreach (DatAppendEntry entry in patch.Append)
        {
            string key = entry.Key?.Trim() ?? string.Empty;
            string where = $"{TableName} append '{key}'";
            if (entry.CloneFromRow is null && string.IsNullOrWhiteSpace(entry.CloneFromId))
            {
                errors.Add($"{where} needs cloneFromId or cloneFromRow; new rows start from a stock row.");
            }

            foreach (var (field, value) in entry.Fields)
            {
                if (!schema.TryResolveColumn(field, out Dat64ColumnSchema? column) || column is null)
                {
                    continue; // The merger reports unknown columns.
                }

                if (column.Name == "Id")
                {
                    if (!TryGetText(value, out string? id) || !string.Equals(id, key, StringComparison.Ordinal))
                    {
                        errors.Add($"{where} sets Id to a value other than its key; omit Id or set it to '{key}'.");
                    }
                }
                else if (RequiredColumns.Contains(column.Name) &&
                         (!TryGetText(value, out string? art) || string.IsNullOrWhiteSpace(art)))
                {
                    errors.Add($"{where} must not empty {column.Name}; set a non-empty value or omit it to keep the template's.");
                }
            }
        }

        return errors;
    }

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
