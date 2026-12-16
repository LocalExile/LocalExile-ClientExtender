using System.Collections.Frozen;
using System.Text.Json;
using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Client.AssetPipeline.Dat64;

/// <summary>3.29 factory names from constant registrations at Game.exe RVA 1947300.
/// ActionTypes IDs with no constant registration are reserved against collisions.
/// Animation names are indexed in Animation.datc64 row order.</summary>
public static class ActionCatalog
{
    private static string[] Load(string name)
    {
        using var reader = new StreamReader(typeof(ActionCatalog).Assembly.GetManifestResourceStream($"{name}-3.29.txt")!);
        return reader.ReadToEnd().Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
    }

    public static IReadOnlyDictionary<ushort, string> Factories { get; } =
        Load("action-factories").ToFrozenDictionary(PoeHashing.Hash16ActionFold);
    public static IReadOnlySet<ushort> Reserved { get; } =
        Factories.Keys.Concat(Load("action-reserved").Select(PoeHashing.Hash16ActionFold)).ToFrozenSet();
    public static IReadOnlyDictionary<string, int> Animations { get; } =
        Load("animation-ids").Select((name, i) => (name, i)).ToFrozenDictionary(x => x.name, x => x.i, StringComparer.Ordinal);

    public static bool ValidId(string? id) => id is { Length: > 0 and < 256 } && id.All(c => c is > ' ' and < (char)127);

    public static IEnumerable<string> Validate(IEnumerable<DatPatchDocument> patches, IDat64Source? source = null,
        Dat64SchemaRegistry? registry = null)
    {
        var used = new HashSet<ushort>(Reserved);
        var bases = new Dictionary<string, ActionRegistrationMode>(StringComparer.Ordinal);
        HashSet<string>? stock = null;
        foreach (var patch in patches)
        {
            var registered = new HashSet<string>(StringComparer.Ordinal);
            if (patch.ActionAliases is null)
            {
                yield return "actionAliases must be an array.";
                continue;
            }
            if (patch.ActionAliases.Count == 0 && !patch.Tables.Keys.Any(name =>
                    name.Trim().Equals("ActionTypes", StringComparison.OrdinalIgnoreCase))) continue;
            registry ??= Dat64SchemaRegistry.LoadDefault329();
            if (!registry.TryGetTable("ActionTypes", out var schema) || schema is null ||
                !schema.TryResolveColumn("Id", out var idColumn) || idColumn is null ||
                !schema.TryResolveColumn("HASH16", out var hashColumn) || hashColumn is null)
            {
                yield return "ActionTypes requires Id and HASH16 columns in the DAT schema.";
                continue;
            }
            if (patch.ActionAliases.Count > 0 && stock is null && source is not null &&
                source.TryReadTable("ActionTypes", out var data))
            {
                var table = Dat64Table.Parse(data);
                stock = new(StringComparer.Ordinal);
                for (int i = 0; i < table.RowCount; i++)
                {
                    string id = table.ReadString(i, idColumn.Offset);
                    stock.Add(id);
                    used.Add(PoeHashing.Hash16ActionFold(id));
                    used.Add(table.ReadUInt16(i, hashColumn.Offset));
                }
            }

            foreach (var alias in patch.ActionAliases)
            {
                if (alias is null || !ValidId(alias.NewActionId) || !ValidId(alias.BaseActionId) || !Enum.IsDefined(alias.Mode))
                {
                    yield return $"Invalid actionAliases ID or mode in '{patch.ModId}'.";
                    continue;
                }
                ushort hash = PoeHashing.Hash16ActionFold(alias.NewActionId);
                bool collision = hash == 0 || !used.Add(hash);
                if (collision)
                    yield return $"ActionTypes HASH16 collision or reserved hash 0x{hash:X4} for '{alias.NewActionId}' in '{patch.ModId}'.";
                string parent = alias.BaseActionId;
                bool badBase = bases.TryGetValue(parent, out var mode)
                    ? mode != ActionRegistrationMode.Both && mode != alias.Mode
                    : Factories.GetValueOrDefault(PoeHashing.Hash16ActionFold(parent)) != parent &&
                      (stock?.Contains(parent) != true || Reserved.Contains(PoeHashing.Hash16ActionFold(parent)));
                if (badBase)
                    yield return $"Unknown or incompatible actionAliases base '{parent}' in '{patch.ModId}'.";
                if (collision || badBase) continue;
                bases[alias.NewActionId] = alias.Mode;
                registered.Add(alias.NewActionId);
            }
            foreach (var (name, table) in patch.Tables)
            {
                if (!name.Trim().Equals("ActionTypes", StringComparison.OrdinalIgnoreCase) || table is null) continue;
                foreach (var row in table.Append)
                {
                    var id = row.Fields.FirstOrDefault(f => schema.TryResolveColumn(f.Key, out var col) &&
                        col?.Offset == idColumn.Offset).Value;
                    if (id.ValueKind != JsonValueKind.String || !registered.Contains(id.GetString()!))
                        yield return $"ActionTypes row '{row.Key}' requires a matching actionAliases native action registration for its Id.";
                }
                foreach (var fields in table.Append.Select(r => r.Fields).Concat(table.Modify.Select(r => r.Fields)))
                    if (fields.Keys.Any(k => schema.TryResolveColumn(k, out var col) && col?.Offset == hashColumn.Offset))
                        yield return "ActionTypes.HASH16 is derived from Id and cannot be supplied.";
            }
        }
    }
}
