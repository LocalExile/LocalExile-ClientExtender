using System.Text.Json;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Text;

namespace LocalExile.Client.AssetPipeline.Skills;

/// <summary>Offline checks shared by the author CLI and Waypoint. Stock row lookups are resolved at merge time.</summary>
public static class SkillPatchValidator
{
    private static readonly string[] AssetExtensions = [".ot", ".ao", ".epk", ".pet", ".dds", ".mat"];

    public static IReadOnlyList<string> Validate(DatPatchDocument expanded, Dat64SchemaRegistry registry,
        Func<string, bool>? hasAsset = null, IDat64Source? stock = null) =>
        Validate(expanded, registry, hasAsset, stock, companions: null);

    internal static IReadOnlyList<string> Validate(DatPatchDocument expanded, Dat64SchemaRegistry registry,
        Func<string, bool>? hasAsset, IDat64Source? stock, IEnumerable<DatPatchDocument>? companions)
    {
        var errors = new List<string>(ActionCatalog.Validate(expanded, companions, stock, registry));
        if (expanded.StatFilterOverrides.Count > 0)
        {
            try
            {
                StatDescriptionsMerger.Merge([0xff, 0xfe], [expanded], (_, stat) =>
                    stat.StartsWith("$ref:Stats:", StringComparison.OrdinalIgnoreCase) ? stat[11..] : stat);
            }
            catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or ArgumentException) { errors.Add(ex.Message); }
        }

        foreach (var (table, patch) in expanded.Tables)
        {
            if (patch is null || !registry.TryGetTable(table, out var schema) || schema is null) continue;
            if (!Dat64SchemaRegistry.SkillTables.Contains(schema.Name) && schema.Name is not
                ("ActionTypes" or "BaseItemTypes" or "BuffDefinitions" or "BuffVisuals" or "Projectiles" or "MtxTypes" or
                 "MtxTypeGameSpecific" or "ItemisedVisualEffect" or "ItemVisualEffect")) continue;
            foreach (var row in patch.Append)
                CheckRow(schema, row.Fields, row.ArrayOps, row.CloneFromRow is null && row.CloneFromId is null);
            foreach (var row in patch.Modify)
                CheckRow(schema, row.Fields, row.ArrayOps, false);
        }
        return errors;

        void CheckRow(Dat64TableSchema schema, IReadOnlyDictionary<string, JsonElement> fields,
            IReadOnlyDictionary<string, DatArrayOperation> operations, bool blank)
        {
            var values = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in fields)
            {
                if (!schema.TryResolveColumn(name, out var col) || col is null)
                {
                    errors.Add($"Unknown column {schema.Name}.{name}.");
                    continue;
                }
                if (!values.TryAdd(col.Name, value)) errors.Add($"Duplicate {schema.Name}.{col.Name}.");
                if (col.IsArray && DatArrayOperation.TryParseFromJsonObject(value, out var op, out string? error))
                {
                    if (error is not null || op is null) errors.Add($"Invalid {schema.Name}.{name} operation. {error}");
                    else CheckOperation(col, op);
                }
                else if (col.IsArray)
                {
                    if (value.ValueKind != JsonValueKind.Array) errors.Add($"{schema.Name}.{name} requires an array.");
                    else
                    {
                        CheckLength(col, value.GetArrayLength());
                        foreach (var item in value.EnumerateArray()) CheckValue(schema, col, item);
                    }
                }
                else CheckValue(schema, col, value);
            }
            foreach (var (name, op) in operations)
            {
                if (op is null) continue;
                if (!schema.TryResolveColumn(name, out var col) || col is not { IsArray: true } ||
                    op is not { AppendItems: not null, SetIndex: not null, RemoveItems: not null })
                    errors.Add($"Invalid array operation {schema.Name}.{name}.");
                else CheckOperation(col, op);
            }
            if (schema.Name == "GrantedEffects" && values.TryGetValue("Id", out var id) && id.ValueKind == JsonValueKind.String &&
                values.TryGetValue("HASH32", out var hash) && hash.ValueKind == JsonValueKind.Number &&
                (!hash.TryGetUInt32(out var number) || number != PoeHashing.Hash32Content(id.GetString()!)))
                errors.Add("GrantedEffects.HASH32 must use Murmur2Utf8SeedC58F1A7B.");
            if (schema.Name == "SkillArtVariations" &&
                values.TryGetValue("Variants", out var variantsEl) && variantsEl.ValueKind == JsonValueKind.Array &&
                values.TryGetValue("__col7", out var hashesEl) && hashesEl.ValueKind == JsonValueKind.Array)
            {
                var expectedHashes = variantsEl.EnumerateArray()
                    .Select(v => v.ValueKind == JsonValueKind.String ? (int)PoeHashing.Hash16ActionFold(v.GetString()!) : -1)
                    .ToArray();
                var actualHashes = hashesEl.EnumerateArray()
                    .Select(v => v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n) ? n : -2)
                    .ToArray();
                if (!expectedHashes.SequenceEqual(actualHashes))
                    errors.Add("SkillArtVariations.__col7 must match Hash16ActionFold(Variants).");
            }
            if (schema.Name == "BuffDefinitions" && values.TryGetValue("__col7", out var mergeModeEl) &&
                (mergeModeEl.ValueKind != JsonValueKind.Number || !mergeModeEl.TryGetInt32(out int modeVal) || modeVal is < 1 or > 13))
                errors.Add("BuffDefinitions.__col7 (MergeMode) must be in 1..13 (0x01c1 wire contract).");
            foreach (var (left, right) in Dat64TablePolicy.ParallelArrays)
            {
                if (values.TryGetValue(left, out var l) && l.ValueKind == JsonValueKind.Array &&
                    values.TryGetValue(right, out var r) && r.ValueKind == JsonValueKind.Array &&
                    l.GetArrayLength() != r.GetArrayLength())
                    errors.Add($"{schema.Name}.{left} and {right} must have equal lengths.");
            }
            if (!blank) return;
            if (schema.Policy.EnumColumn is { } key) Require(key);
            switch (schema.Name)
            {
                case "ActiveSkills":
                    Require("Id");
                    Require("ActionType", " (must reference a registered ActionTypes row)");
                    break;
                case "BuffDefinitions":
                    foreach (string name in new[] { "IsRecovery", "__col44", "__col7", "BuffLimit", "Id2", "GrantedStats", "BuffVisualsKey" })
                        Require(name, " (0x01c1 wire contract)");
                    break;
                case "Projectiles": Require("InheritsFrom"); break;
                case "ActionTypes":
                case "MtxTypes": Require("Id"); break;
                case "MtxTypeGameSpecific": Require("Type"); break;
                case "ItemisedVisualEffect": Require("Mtx"); break;
                case "MicrotransactionPortalVariations": Require("MtxTypeGameSpecific"); break;
            }

            void Require(string name, string reason = "")
            {
                if (!values.TryGetValue(name, out var v) || v.ValueKind == JsonValueKind.Null)
                    errors.Add($"{schema.Name}.{name} must be explicit{reason}.");
            }

            void CheckLength(Dat64ColumnSchema col, int count)
            {
                if (schema.Policy.ArrayMaxLengths.TryGetValue(col.Name, out int max) && count > max)
                    errors.Add($"{schema.Name}.{col.Name} exceeds maximum length {max}.");
            }

            void CheckOperation(Dat64ColumnSchema col, DatArrayOperation op)
            {
                CheckLength(col, op.AppendItems.Count);
                foreach (var i in op.SetIndex.Keys) CheckLength(col, i + 1);
                foreach (var item in op.AppendItems.Concat(op.SetIndex.Values)) CheckValue(schema, col, item);
            }
        }

        void CheckValue(Dat64TableSchema schema, Dat64ColumnSchema col, JsonElement value)
        {
            string field = $"{schema.Name}.{col.Name}";
            if (schema.Policy.EnumColumn == col.Name && (value.ValueKind != JsonValueKind.Number ||
                !value.TryGetInt32(out int key) || !schema.Policy.AllowsEnum(key)))
                errors.Add($"{field} must be {schema.Policy.EnumBounds}.");
            if (col.Type == Dat64ColumnType.Bool && value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                errors.Add($"{field} requires a boolean.");
            if (col.Type == Dat64ColumnType.ForeignRow && col.ReferenceTable is { } target)
            {
                bool optional = field is not ("ActiveSkills.ActionType" or "BuffDefinitions.GrantedStats" or
                    "BuffDefinitions.BuffVisualsKey" or "ItemisedVisualEffect.Mtx" or "MtxTypeGameSpecific.Type" or
                    "MicrotransactionPortalVariations.MtxTypeGameSpecific");
                if (value.ValueKind == JsonValueKind.Null && optional) return;
                int limit = target switch
                {
                    "ActionTypes" => 1351, "Stats" => Dat64SchemaRegistry.StockStatsRowCount329,
                    "GemTags" => 54, "ActiveSkillType" => 135, "CostTypes" => 13, "ItemClasses" => 103,
                    _ => Dat64SchemaRegistry.GetMaxTotalRows(target),
                };
                if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int row) && row >= 0 && row < limit) return;
                if (value.ValueKind == JsonValueKind.String)
                {
                    var parts = value.GetString()!.Split(':', 3);
                    if (parts.Length == 3 && parts[1].Equals(target, StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(parts[2]) && (parts[0].Equals("$lookup", StringComparison.OrdinalIgnoreCase) ||
                        parts[0].Equals("$ref", StringComparison.OrdinalIgnoreCase))) return;
                }
                errors.Add($"{field} requires a valid {target} reference.");
            }
            if (col.Type != Dat64ColumnType.String) return;
            if (value.ValueKind != JsonValueKind.String) { errors.Add($"{field} requires a string."); return; }
            string path = value.GetString()!;
            if (path.Length == 0)
            {
                if (field is "Projectiles.InheritsFrom" or "MtxTypes.Id")
                    errors.Add($"{field} cannot be empty.");
                return;
            }
            string? expected = AssetExtensions.FirstOrDefault(ext => col.Name.Contains(ext[1..] + "File", StringComparison.OrdinalIgnoreCase));
            bool isExplicitAssetColumn = expected is not null ||
                col.Name.EndsWith("File", StringComparison.OrdinalIgnoreCase) ||
                col.Name.EndsWith("Files", StringComparison.OrdinalIgnoreCase) ||
                col.Name.Equals("AnimatedObject", StringComparison.OrdinalIgnoreCase) ||
                field is "Projectiles.InheritsFrom" or "Projectiles.Id" or "BaseItemTypes.InheritsFrom";
            if (!isExplicitAssetColumn) return;
            if (field == "Projectiles.Id")
            {
                try
                {
                    if (TextAssetPatcher.ValidateAndNormalizeSafeVirtualPath(path) != path || path.Contains('"') || !path.Contains('/'))
                        errors.Add($"{field} has an invalid virtual path '{path}'.");
                }
                catch (InvalidDataException ex) { errors.Add($"{field} {ex.Message}"); }
                return;
            }
            if (field is "Projectiles.InheritsFrom" or "MicrotransactionPortalVariations.OTFile")
            {
                if (field == "Projectiles.InheritsFrom" && path.Equals(CustomProjectileSpec.StockTemplate, StringComparison.OrdinalIgnoreCase)) return;
                if (!Path.HasExtension(path)) path += ".ot";
                expected = ".ot";
            }
            if (field == "BaseItemTypes.InheritsFrom")
            {
                try
                {
                    if (TextAssetPatcher.ValidateAndNormalizeSafeVirtualPath(path) != path || path.Contains('"') || !path.Contains('/'))
                        errors.Add($"{field} has an invalid virtual path '{path}'.");
                }
                catch (InvalidDataException ex) { errors.Add($"{field} {ex.Message}"); }
                return;
            }
            try
            {
                if (TextAssetPatcher.ValidateAndNormalizeSafeVirtualPath(path) != path || path.Contains('"') ||
                    !path.Contains('/') || (expected is not null && !path.EndsWith(expected, StringComparison.OrdinalIgnoreCase)))
                    errors.Add($"{field} has an invalid {expected} path '{path}'.");
                else if (hasAsset is not null && !hasAsset(path) &&
                    (path.StartsWith("Mods/", StringComparison.OrdinalIgnoreCase) ||
                    path.Contains("/Mods/", StringComparison.OrdinalIgnoreCase) ||
                    !(path.StartsWith("Metadata/", StringComparison.OrdinalIgnoreCase) || path.StartsWith("Art/", StringComparison.OrdinalIgnoreCase)) ||
                    (stock is not null && stock.ReadStockAsset(path) is null)))
                    errors.Add($"{field} references a missing package asset '{path}'.");
            }
            catch (InvalidDataException ex) { errors.Add($"{field} {ex.Message}"); }
        }
    }
}
