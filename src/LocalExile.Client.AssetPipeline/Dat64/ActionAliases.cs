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
        Dat64SchemaRegistry? registry = null) =>
        ValidateCore(patches, target: null, source, registry);

    /// <summary>Validates <paramref name="target"/> in deterministic dependency order alongside optional
    /// <paramref name="companions"/>, emitting diagnostics only for <paramref name="target"/> while admitting
    /// only valid preceding companion aliases as available bases.</summary>
    internal static IEnumerable<string> Validate(DatPatchDocument target, IEnumerable<DatPatchDocument>? companions,
        IDat64Source? source = null, Dat64SchemaRegistry? registry = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        return ValidateCore(OrderForValidation(target, companions), target, source, registry);
    }

    private static List<DatPatchDocument> OrderForValidation(DatPatchDocument target, IEnumerable<DatPatchDocument>? companions)
    {
        if (companions is null) return [target];
        string targetKey = string.IsNullOrWhiteSpace(target.ModId) ? "\0target" : target.ModId.Trim();
        var docsByKey = new Dictionary<string, List<DatPatchDocument>>(StringComparer.OrdinalIgnoreCase)
        {
            [targetKey] = [target],
        };
        var depsByKey = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
        {
            [targetKey] = new(StringComparer.OrdinalIgnoreCase),
        };
        foreach (string dep in target.Depends ?? [])
            if (!string.IsNullOrWhiteSpace(dep)) depsByKey[targetKey].Add(dep.Trim());

        foreach (var peer in companions)
        {
            if (peer is null || ReferenceEquals(peer, target) || string.IsNullOrWhiteSpace(peer.ModId)) continue;
            string key = peer.ModId.Trim();
            if (key.Equals(targetKey, StringComparison.OrdinalIgnoreCase)) continue;
            if (!docsByKey.TryGetValue(key, out var list))
            {
                list = [];
                docsByKey[key] = list;
                depsByKey[key] = new(StringComparer.OrdinalIgnoreCase);
            }
            list.Add(peer);
            foreach (string dep in peer.Depends ?? [])
                if (!string.IsNullOrWhiteSpace(dep)) depsByKey[key].Add(dep.Trim());
        }

        if (docsByKey.Count == 1) return [target];

        var inDegree = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var dependents = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (string key in docsByKey.Keys)
        {
            inDegree[key] = 0;
            dependents[key] = [];
        }
        foreach (var (key, deps) in depsByKey)
        {
            foreach (string dep in deps)
            {
                if (dep.Equals(key, StringComparison.OrdinalIgnoreCase) || !docsByKey.ContainsKey(dep)) continue;
                dependents[dep].Add(key);
                inDegree[key]++;
            }
        }

        var ready = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, deg) in inDegree)
            if (deg == 0) ready.Add(key);

        var ordered = new List<DatPatchDocument>(docsByKey.Count);
        bool targetEmitted = false;
        while (ready.Count > 0)
        {
            string next = ready.Min!;
            ready.Remove(next);
            ordered.AddRange(docsByKey[next]);
            if (next.Equals(targetKey, StringComparison.OrdinalIgnoreCase))
            {
                targetEmitted = true;
                break;
            }
            foreach (string depMod in dependents[next])
            {
                if (--inDegree[depMod] == 0) ready.Add(depMod);
            }
        }
        if (!targetEmitted) ordered.Add(target);
        return ordered;
    }

    private static IEnumerable<string> ValidateCore(IEnumerable<DatPatchDocument> patches, DatPatchDocument? target,
        IDat64Source? source, Dat64SchemaRegistry? registry)
    {
        var used = new HashSet<ushort>(Reserved);
        var bases = new Dictionary<string, ActionRegistrationMode>(StringComparer.Ordinal);
        HashSet<string>? stock = null;
        foreach (var patch in patches)
        {
            bool emit = target is null || ReferenceEquals(patch, target);
            var registered = new HashSet<string>(StringComparer.Ordinal);
            if (patch.ActionAliases is null)
            {
                if (emit) yield return "actionAliases must be an array.";
                if (target is not null && emit) yield break;
                continue;
            }
            if (patch.ActionAliases.Count == 0 && !patch.Tables.Keys.Any(name =>
                    name.Trim().Equals("ActionTypes", StringComparison.OrdinalIgnoreCase)))
            {
                if (target is not null && emit) yield break;
                continue;
            }
            registry ??= Dat64SchemaRegistry.LoadDefault329();
            if (!registry.TryGetTable("ActionTypes", out var schema) || schema is null ||
                !schema.TryResolveColumn("Id", out var idColumn) || idColumn is null ||
                !schema.TryResolveColumn("HASH16", out var hashColumn) || hashColumn is null)
            {
                if (emit) yield return "ActionTypes requires Id and HASH16 columns in the DAT schema.";
                if (target is not null && emit) yield break;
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
                    if (emit) yield return $"Invalid actionAliases ID or mode in '{patch.ModId}'.";
                    continue;
                }
                ushort hash = PoeHashing.Hash16ActionFold(alias.NewActionId);
                bool collision = hash == 0 || used.Contains(hash);
                if (collision && emit)
                    yield return $"ActionTypes HASH16 collision or reserved hash 0x{hash:X4} for '{alias.NewActionId}' in '{patch.ModId}'.";
                string parent = alias.BaseActionId;
                bool badBase = bases.TryGetValue(parent, out var mode)
                    ? mode != ActionRegistrationMode.Both && mode != alias.Mode
                    : Factories.GetValueOrDefault(PoeHashing.Hash16ActionFold(parent)) != parent &&
                      (stock?.Contains(parent) != true || Reserved.Contains(PoeHashing.Hash16ActionFold(parent)));
                if (badBase && emit)
                    yield return $"Unknown or incompatible actionAliases base '{parent}' in '{patch.ModId}'.";
                if (collision || badBase) continue;
                used.Add(hash);
                bases[alias.NewActionId] = alias.Mode;
                registered.Add(alias.NewActionId);
            }
            if (emit)
            {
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
            if (target is not null && emit) yield break;
        }
    }
}
