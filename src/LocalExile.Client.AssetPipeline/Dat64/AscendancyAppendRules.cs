using System.Text.Json;

namespace LocalExile.Client.AssetPipeline.Dat64;

/// <summary>
/// Rules for mod rows appended to the 3.29.3d <c>Ascendancy</c> table, reported as <c>DAT037</c>.
/// </summary>
/// <remarks>
/// The client draws an ascendancy wheel for every row. A row whose <c>Character</c> and <c>ClassNo</c> match a class
/// also joins that class's Labyrinth choices, so appended rows stay detached: <c>Character</c> null, <c>ClassNo</c> 0.
/// <c>Disabled</c> stays false, because the client's ascendancy window may leave a disabled row out.
/// Mods append only; stock rows keep the class mapping that the server relies on. Every appended row clones a stock
/// template, sets its own <c>Name</c> and <c>BackgroundImage</c>, and uses its append key as <c>Id</c>, so
/// <c>$ref:Ascendancy:&lt;Id&gt;</c> finds the row whatever index the merge gives it.
/// </remarks>
public static class AscendancyAppendRules
{
    public const string TableName = "Ascendancy";

    public const string DiagnosticCode = "DAT037";

    /// <summary>Total rows including stock: the server's 0x39 ascendancy reply carries the row index in one byte.</summary>
    public const int MaxTotalRows = 255;

    /// <summary>League columns that copy their normal column when the patch leaves them unset.</summary>
    internal static IReadOnlyList<(string League, string Normal)> LeagueDefaults { get; } =
    [
        ("LeagueName", "Name"),
        ("LeagueFlavourText", "FlavourText"),
        ("LeagueBackgroundImage", "BackgroundImage"),
        ("LeaguePassiveTreeImage", "PassiveTreeImage"),
    ];

    public static bool IsAscendancyTable(string tableName)
    {
        ArgumentNullException.ThrowIfNull(tableName);
        return tableName.Trim().Equals(TableName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Checks an <c>Ascendancy</c> table patch without stock data. Returns one message per violation.</summary>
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
                errors.Add($"{where} needs cloneFromId or cloneFromRow; new rows start from a stock ascendancy.");
            }

            bool hasName = false;
            bool hasBackground = false;
            foreach (var (field, value) in entry.Fields)
            {
                if (!schema.TryResolveColumn(field, out Dat64ColumnSchema? column) || column is null)
                {
                    continue; // The merger reports unknown columns.
                }

                switch (column.Name)
                {
                    case "Id" when !TryGetText(value, out string? id) || !string.Equals(id, key, StringComparison.Ordinal):
                        errors.Add($"{where} sets Id to a value other than its key; omit Id or set it to '{key}'.");
                        break;
                    case "Character" when value.ValueKind != JsonValueKind.Null:
                        errors.Add($"{where} must leave Character null; a class reference adds the row to that class's Labyrinth choices.");
                        break;
                    case "ClassNo" when value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out long classNo) || classNo != 0:
                        errors.Add($"{where} must leave ClassNo at 0; a class slot adds the row to that class's Labyrinth choices.");
                        break;
                    case "Disabled" when !IsFalse(value):
                        errors.Add($"{where} must leave Disabled false; the ascendancy window may leave a disabled row out.");
                        break;
                    case "Name":
                        hasName = TryGetText(value, out string? name) && !string.IsNullOrWhiteSpace(name);
                        break;
                    case "BackgroundImage":
                        hasBackground = TryGetText(value, out string? background) && !string.IsNullOrWhiteSpace(background);
                        break;
                }
            }

            if (!hasName)
            {
                errors.Add($"{where} must set a non-empty Name.");
            }

            if (!hasBackground)
            {
                errors.Add($"{where} must set a non-empty BackgroundImage.");
            }
        }

        return errors;
    }

    internal static InvalidOperationException Error(string modId, string message) =>
        new($"{DiagnosticCode}: Mod '{modId}': {message}");

    private static bool IsFalse(JsonElement value) =>
        value.ValueKind == JsonValueKind.False ||
        (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number) && number == 0);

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
