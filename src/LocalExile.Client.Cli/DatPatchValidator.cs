using LocalExile.Client.AssetPipeline.Skills;
using System.Globalization;
using System.Text.Json;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.Waypoint;

namespace LocalExile.Client.Cli;

/// <summary>
/// Result of statically validating one or more <c>.datpatch.json</c> files against <see cref="Dat64SchemaRegistry"/>.
/// </summary>
public sealed record DatPatchValidationResult(
    IReadOnlyList<ValidationDiagnostic> Diagnostics,
    IReadOnlyList<CrossModConflict> Conflicts,
    IReadOnlyList<DatPatchDocument> ParsedDocuments)
{
    public bool IsValid =>
        !Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error) &&
        Conflicts.Count == 0;
}

/// <summary>
/// Static schema and policy validator for declarative <c>.datpatch.json</c> patch files and multi-mod sets.
/// Runs without requiring stock <c>.datc64</c> binaries so <c>nativemods validate</c> works offline in CI.
/// </summary>
public static class DatPatchValidator
{
    private const string RefPrefix = "$ref:";
    private const string LookupPrefix = "$lookup:";

    private static readonly HashSet<string> ForbiddenStatsModifyColumns = new(StringComparer.OrdinalIgnoreCase)
    {
        "Id",
        "HASH32",
    };

    /// <summary>
    /// Validates a single mod's <c>.datpatch.json</c> files (and optionally checks cross-mod compatibility
    /// against additional <paramref name="companionPatchFiles"/> from <c>--against</c> mods).
    /// </summary>
    public static DatPatchValidationResult ValidateFiles(
        IReadOnlyList<string> primaryPatchFiles,
        IReadOnlyList<string>? companionPatchFiles = null,
        Dat64SchemaRegistry? schemaRegistry = null,
        bool combineModFiles = false,
        IDat64Source? stock = null)
    {
        ArgumentNullException.ThrowIfNull(primaryPatchFiles);

        Dat64SchemaRegistry registry = schemaRegistry ?? Dat64SchemaRegistry.LoadDefault329();
        var diagnostics = new List<ValidationDiagnostic>();
        var conflicts = new List<CrossModConflict>();
        var parsedPrimary = new List<(string FilePath, DatPatchDocument Doc)>();
        var parsedAll = new List<(string FilePath, DatPatchDocument Doc, bool IsPrimary)>();

        foreach (var (files, primary) in new[] { (primaryPatchFiles, true), (companionPatchFiles ?? [], false) })
        {
            var parsed = new List<(string FilePath, DatPatchDocument Doc)>();
            foreach (string file in files)
            {
                if (TryParsePatchFile(file, diagnostics, out var doc, expand: !combineModFiles) && doc is not null)
                    parsed.Add((file, doc));
            }

            if (combineModFiles)
            {
                var combined = new List<(string FilePath, DatPatchDocument Doc)>();
                foreach (var group in parsed.GroupBy(p => p.Doc.ModId, StringComparer.OrdinalIgnoreCase))
                {
                    string firstFile = group.First().FilePath;
                    DatPatchDocument merged = group.Count() == 1
                        ? group.First().Doc
                        : WaypointModInstaller.ConsolidateModDatPatches(
                            group.Key, [], group.Select(p => p.Doc).ToArray())!;
                    try
                    {
                        combined.Add((firstFile, SkillPatchExpander.Expand(merged)));
                    }
                    catch (Exception ex) when (ex is InvalidDataException or JsonException)
                    {
                        diagnostics.Add(new(DiagnosticSeverity.Error, "DAT002", $"Failed to expand .datpatch.json: {ex.Message}", firstFile));
                    }
                }
                parsed = combined;
            }
            if (primary) parsedPrimary.AddRange(parsed);
            parsedAll.AddRange(parsed.Select(p => (p.FilePath, p.Doc, primary)));
        }

        // Keep the CLI's detailed DPF diagnostics for other resources.
        var aliases = parsedAll.Where(p => p.Doc.ActionAliases is { Count: > 0 })
            .Select(p => new DatPatchDocument { ModId = p.Doc.ModId, ActionAliases = p.Doc.ActionAliases });
        conflicts.AddRange(DualModPackageValidator.DetectDatPatchConflicts(aliases));

        // First pass: register every symbolic (Table, EntryKey) across the combined set and detect cross-mod collisions.
        var modOwners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var symbolOwners = new Dictionary<(string Table, string Key), (string ModId, string FilePath)>(TupleKeyComparer.Instance);
        var modifyOwners = new Dictionary<(string Table, string Target, string Column), (string ModId, string FilePath)>(ModifyTargetComparer.Instance);
        var preferredSlotOwners = new Dictionary<int, (string ModId, string Key)>();
        int totalDeadStatCount = 0;

        foreach (var (filePath, doc, isPrimary) in parsedAll)
        {
            if (modOwners.TryGetValue(doc.ModId, out string? existingFile))
            {
                conflicts.Add(new CrossModConflict(
                    "DPF001",
                    "DatPatchModId",
                    doc.ModId,
                    doc.ModId,
                    doc.ModId,
                    $"Duplicate .datpatch.json modId '{doc.ModId}' found in '{existingFile}' and '{filePath}'."));
            }
            else
            {
                modOwners[doc.ModId] = filePath;
            }

            foreach (DeadStatAllocationSpec deadSpec in doc.AllocateDeadStat)
            {
                totalDeadStatCount++;
                if (string.IsNullOrWhiteSpace(deadSpec.Key))
                {
                    if (isPrimary)
                    {
                        diagnostics.Add(new(DiagnosticSeverity.Error, "DAT004",
                            $"Mod '{doc.ModId}' contains an allocateDeadStat entry with an empty key.", filePath));
                    }

                    continue;
                }

                string trimmedKey = deadSpec.Key.Trim();
                var symKey = ("Stats", trimmedKey);
                if (symbolOwners.TryGetValue(symKey, out var prior))
                {
                    if (string.Equals(prior.ModId, doc.ModId, StringComparison.OrdinalIgnoreCase))
                    {
                        if (isPrimary)
                        {
                            diagnostics.Add(new(DiagnosticSeverity.Error, "DAT005",
                                $"Duplicate allocateDeadStat key '{trimmedKey}' within mod '{doc.ModId}'.", filePath));
                        }
                    }
                    else
                    {
                        conflicts.Add(new CrossModConflict(
                            "DPF002",
                            "DatPatchKey",
                            $"Stats:{trimmedKey}",
                            prior.ModId,
                            doc.ModId,
                            $"Duplicate dead-stat key 'Stats:{trimmedKey}' declared by both '{prior.ModId}' and '{doc.ModId}'."));
                    }
                }
                else
                {
                    symbolOwners[symKey] = (doc.ModId, filePath);
                }

                if (deadSpec.PreferredSlot.HasValue)
                {
                    int slot = deadSpec.PreferredSlot.Value;
                    if (slot == Dat64SchemaRegistry.ForbiddenDummyStatRow)
                    {
                        if (isPrimary)
                        {
                            diagnostics.Add(new(DiagnosticSeverity.Error, "DAT006",
                                $"Mod '{doc.ModId}' requested forbidden Stats row {Dat64SchemaRegistry.ForbiddenDummyStatRow} ('dummy_stat_display_nothing') for '{trimmedKey}'.",
                                filePath));
                        }
                    }
                    else if (!Dat64SchemaRegistry.DeadStatSlotSet.Contains(slot))
                    {
                        if (isPrimary)
                        {
                            diagnostics.Add(new(DiagnosticSeverity.Error, "DAT007",
                                $"Mod '{doc.ModId}' requested Stats row {slot} for '{trimmedKey}', which is not in the 30 verified dead stock slots.",
                                filePath));
                        }
                    }
                    else if (preferredSlotOwners.TryGetValue(slot, out var priorSlot))
                    {
                        if (string.Equals(priorSlot.ModId, doc.ModId, StringComparison.OrdinalIgnoreCase))
                        {
                            if (isPrimary)
                            {
                                diagnostics.Add(new(DiagnosticSeverity.Error, "DAT008",
                                    $"Mod '{doc.ModId}' assigned preferredSlot {slot} to both '{priorSlot.Key}' and '{trimmedKey}'.",
                                    filePath));
                            }
                        }
                        else
                        {
                            conflicts.Add(new CrossModConflict(
                                "DPF003",
                                "DeadStatSlot",
                                $"Stats[{slot}]",
                                priorSlot.ModId,
                                doc.ModId,
                                $"Preferred dead Stats slot {slot} collides between '{priorSlot.ModId}' ('{priorSlot.Key}') and '{doc.ModId}' ('{trimmedKey}')."));
                        }
                    }
                    else
                    {
                        preferredSlotOwners[slot] = (doc.ModId, trimmedKey);
                    }
                }
            }

            foreach (var (rawTableName, tablePatch) in doc.Tables)
            {
                if (tablePatch is null)
                {
                    continue;
                }

                string? reason = null;
                bool restrictedAppend = tablePatch.Append.Count > 0 && Dat64SchemaRegistry.RestrictedTables.TryGetValue(rawTableName.Trim(), out reason);
                if (restrictedAppend)
                {
                    if (isPrimary)
                    {
                        diagnostics.Add(new(DiagnosticSeverity.Error, "DAT010",
                            $"Mod '{doc.ModId}' cannot append rows to closed table '{rawTableName}'. {reason}", filePath));
                    }
                    if (tablePatch.Modify.Count == 0)
                    {
                        continue;
                    }
                }

                if (!registry.TryGetTable(rawTableName, out Dat64TableSchema? schema) || schema is null)
                {
                    if (isPrimary && !restrictedAppend)
                    {
                        diagnostics.Add(new(DiagnosticSeverity.Error, "DAT009",
                            $"Unknown .datc64 table '{rawTableName}' in mod '{doc.ModId}' (not present in 3.29 schema registry).",
                            filePath));
                    }

                    continue;
                }

                string canonicalName = schema.Name;

                if (isPrimary && AscendancyAppendRules.IsAscendancyTable(canonicalName))
                {
                    foreach (string error in AscendancyAppendRules.Validate(tablePatch, schema))
                    {
                        diagnostics.Add(new(DiagnosticSeverity.Error, AscendancyAppendRules.DiagnosticCode,
                            $"Mod '{doc.ModId}': {error}", filePath));
                    }
                }

                if (isPrimary && AscendancyArtAppendRules.IsAscendancyArtTable(canonicalName))
                {
                    foreach (string error in AscendancyArtAppendRules.Validate(tablePatch, schema))
                    {
                        diagnostics.Add(new(DiagnosticSeverity.Error, AscendancyArtAppendRules.DiagnosticCode,
                            $"Mod '{doc.ModId}': {error}", filePath));
                    }
                }

                if (isPrimary && AscendancyNodeAppendRules.IsAscendancyNodePatch(canonicalName, tablePatch))
                {
                    foreach (string error in AscendancyNodeAppendRules.Validate(tablePatch, schema))
                    {
                        diagnostics.Add(new(DiagnosticSeverity.Error, AscendancyNodeAppendRules.DiagnosticCode,
                            $"Mod '{doc.ModId}': {error}", filePath));
                    }
                }

                if (tablePatch.Append.Count > 0 && !restrictedAppend)
                {
                    if (!Dat64SchemaRegistry.CanAppend(schema) && isPrimary)
                    {
                        diagnostics.Add(new(DiagnosticSeverity.Error, "DAT011",
                            $"Mod '{doc.ModId}' cannot append rows to non-appendable table '{canonicalName}'.", filePath));
                    }

                    foreach (DatAppendEntry entry in tablePatch.Append)
                    {
                        if (string.IsNullOrWhiteSpace(entry.Key))
                        {
                            if (isPrimary)
                            {
                                diagnostics.Add(new(DiagnosticSeverity.Error, "DAT012",
                                    $"Mod '{doc.ModId}' has an append entry on '{canonicalName}' with an empty key.",
                                    filePath));
                            }

                            continue;
                        }

                        string trimmedKey = entry.Key.Trim();
                        var symKey = (canonicalName, trimmedKey);
                        if (symbolOwners.TryGetValue(symKey, out var prior))
                        {
                            if (string.Equals(prior.ModId, doc.ModId, StringComparison.OrdinalIgnoreCase))
                            {
                                if (isPrimary)
                                {
                                    diagnostics.Add(new(DiagnosticSeverity.Error, "DAT013",
                                        $"Duplicate append key '{canonicalName}:{trimmedKey}' within mod '{doc.ModId}'.",
                                        filePath));
                                }
                            }
                            else
                            {
                                conflicts.Add(new CrossModConflict(
                                    "DPF002",
                                    "DatPatchKey",
                                    $"{canonicalName}:{trimmedKey}",
                                    prior.ModId,
                                    doc.ModId,
                                    $"Duplicate append entry key '{canonicalName}:{trimmedKey}' declared by both '{prior.ModId}' and '{doc.ModId}'."));
                            }
                        }
                        else
                        {
                            symbolOwners[symKey] = (doc.ModId, filePath);
                        }
                    }
                }

                // Track in-place modify targets per (Table, Row/Id, Column) to detect cross-mod modify conflicts.
                foreach (DatModifyEntry modEntry in tablePatch.Modify)
                {
                    string? targetKey = modEntry.RowIndex.HasValue
                        ? $"row:{modEntry.RowIndex.Value.ToString(CultureInfo.InvariantCulture)}"
                        : (!string.IsNullOrWhiteSpace(modEntry.Id) ? $"id:{modEntry.Id.Trim()}" : null);
                    if (targetKey is null)
                    {
                        continue;
                    }

                    var mutatedColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (string rawCol in modEntry.Fields.Keys)
                    {
                        mutatedColumns.Add(schema.TryResolveColumn(rawCol, out Dat64ColumnSchema? resolvedCol) && resolvedCol is not null
                            ? resolvedCol.Name
                            : rawCol.Trim());
                    }

                    foreach (var (rawCol, op) in modEntry.ArrayOps)
                    {
                        if (op is { HasOperations: true })
                        {
                            mutatedColumns.Add(schema.TryResolveColumn(rawCol, out Dat64ColumnSchema? resolvedCol) && resolvedCol is not null
                                ? resolvedCol.Name
                                : rawCol.Trim());
                        }
                    }

                    if (modEntry.LocalizedFields is { Count: > 0 })
                    {
                        foreach (var (rawLocale, locFields) in modEntry.LocalizedFields)
                        {
                            if (locFields is null)
                            {
                                continue;
                            }

                            string canonicalLocale = DatLocaleMap.TryNormalizeLocale(rawLocale, out string norm)
                                ? norm
                                : rawLocale.Trim();
                            foreach (string rawCol in locFields.Keys)
                            {
                                string resolved = schema.TryResolveColumn(rawCol, out Dat64ColumnSchema? rc) &&
                                                  rc is not null
                                    ? rc.Name
                                    : rawCol.Trim();
                                mutatedColumns.Add($"localizedFields[{canonicalLocale}].{resolved}");
                            }
                        }
                    }

                    foreach (string colName in mutatedColumns)
                    {
                        var modKey = (canonicalName, targetKey, colName);
                        if (modifyOwners.TryGetValue(modKey, out var priorMod))
                        {
                            if (!string.Equals(priorMod.ModId, doc.ModId, StringComparison.OrdinalIgnoreCase))
                            {
                                conflicts.Add(new CrossModConflict(
                                    "DPF006",
                                    "DatPatchModify",
                                    $"{canonicalName}[{targetKey}].{colName}",
                                    priorMod.ModId,
                                    doc.ModId,
                                    $"Conflicting in-place modify on '{canonicalName}[{targetKey}].{colName}' declared by both '{priorMod.ModId}' and '{doc.ModId}'."));
                            }
                        }
                        else
                        {
                            modifyOwners[modKey] = (doc.ModId, filePath);
                        }
                    }
                }
            }

            foreach (VoiceLineSpec? line in doc.VoiceLines)
            {
                if (line is null)
                {
                    if (isPrimary)
                    {
                        diagnostics.Add(new(DiagnosticSeverity.Error, "DAT032",
                            $"Voice line entry in mod '{doc.ModId}' must be an object with 'id', 'npc' and 'file'.",
                            filePath));
                    }

                    continue;
                }

                if (isPrimary && VoiceLineExpander.ShapeProblem(line) is { } problem)
                {
                    diagnostics.Add(new(DiagnosticSeverity.Error, "DAT032",
                        $"Voice line '{line.Id}' in mod '{doc.ModId}' {problem}.",
                        filePath));
                }

                if (string.IsNullOrWhiteSpace(line.Id))
                {
                    continue;
                }

                string trimmedId = line.Id.Trim();
                var symKey = ("NPCTextAudio", trimmedId);
                if (symbolOwners.TryGetValue(symKey, out var prior))
                {
                    if (string.Equals(prior.ModId, doc.ModId, StringComparison.OrdinalIgnoreCase))
                    {
                        if (isPrimary)
                        {
                            diagnostics.Add(new(DiagnosticSeverity.Error, "DAT032",
                                $"Voice line '{trimmedId}' in mod '{doc.ModId}' reuses an id already used by another NPCTextAudio append or voice line in this mod.",
                                filePath));
                        }
                    }
                    else
                    {
                        conflicts.Add(new CrossModConflict(
                            "DPF002",
                            "DatPatchKey",
                            $"NPCTextAudio:{trimmedId}",
                            prior.ModId,
                            doc.ModId,
                            $"Duplicate voice line / NPCTextAudio key 'NPCTextAudio:{trimmedId}' declared by both '{prior.ModId}' and '{doc.ModId}'."));
                    }
                }
                else
                {
                    symbolOwners[symKey] = (doc.ModId, filePath);
                }
            }
        }

        if (totalDeadStatCount > Dat64SchemaRegistry.DeadStatSlots.Count)
        {
            if (companionPatchFiles is { Count: > 0 })
            {
                conflicts.Add(new CrossModConflict(
                    "DPF004",
                    "DeadStatPool",
                    "Stats",
                    parsedAll.First().Doc.ModId,
                    parsedAll.Last().Doc.ModId,
                    $"Combined mods request {totalDeadStatCount} dead Stats slots, exceeding the 30 verified dead slots."));
            }
            else
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "DAT014",
                    $"Mod requests {totalDeadStatCount} dead Stats slots, exceeding the 30 verified dead slots."));
            }
        }

        var filterOwners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, doc, _) in parsedAll)
        foreach (var filter in doc.StatFilterOverrides)
        {
            if (!string.IsNullOrWhiteSpace(filter.SkillId) && !filterOwners.TryAdd(filter.SkillId, doc.ModId))
                conflicts.Add(new("DPF007", "StatFilter", filter.SkillId, filterOwners[filter.SkillId], doc.ModId,
                    $"Conflicting stat filter overrides for '{filter.SkillId}'."));
        }

        // Check dependency cycles across parsed documents.
        ValidateDependencyGraph(parsedAll, diagnostics, conflicts);

        // Second pass: validate per-entry columns, forbidden Stats edits, and symbolic $ref targets on primary docs.
        foreach (var (filePath, doc) in parsedPrimary)
        {
            string root = Path.GetDirectoryName(Path.GetFullPath(filePath))!;
            DualModManifest? manifest = null;
            string? looseClient = null;
            for (var dir = new DirectoryInfo(root); dir is not null; dir = dir.Parent)
            {
                string modJson = Path.Combine(dir.FullName, "mod.json");
                if (File.Exists(modJson))
                {
                    root = dir.FullName;
                    try
                    {
                        manifest = DualModManifest.LoadFromFile(modJson);
                    }
                    catch
                    {
                        // Manifest parse errors are reported by manifest validation.
                    }
                    break;
                }
                // A declared payload can itself end in client, e.g. assets/client.
                if (dir.Name.Equals("client", StringComparison.OrdinalIgnoreCase))
                    looseClient ??= dir.FullName;
            }
            if (manifest is null && looseClient is not null) root = looseClient;
            string? payloadDir = manifest?.NativeClient?.PayloadDir;
            var assetRoots = new List<string> { root, Path.Combine(root, "files"), Path.Combine(root, "client") };
            if (!string.IsNullOrWhiteSpace(payloadDir))
            {
                string normPayload = DualModPackageValidator.NormalizeVirtualPath(payloadDir);
                if (DualModPackageValidator.IsSafeRelativeVirtualPath(normPayload))
                {
                    assetRoots.Insert(0, Path.Combine(root, normPayload.Replace('/', Path.DirectorySeparatorChar)));
                }
            }
            bool HasAsset(string path) => assetRoots.Any(baseDir =>
                File.Exists(Path.Combine(baseDir, path)) || File.Exists(Path.Combine(baseDir, path.ToLowerInvariant())));
            var companions = parsedAll.Where(p => !ReferenceEquals(p.Doc, doc)).Select(p => p.Doc).ToList();
            Func<string, bool> resolve = HasAsset;
            if (manifest?.NativeClient is not null && string.Equals(manifest.Id, doc.ModId, StringComparison.OrdinalIgnoreCase))
            {
                // A patch in the declared payload must see the same effects as the package audit.
                // Keep loose patch and deployed files/ lookups for the other CLI layouts.
                Func<string, bool> hasEffect = HasAsset;
                bool validPayload = true;
                try
                {
                    string payload = Path.Combine(root, DualModManifest.ResolveNormalizedPayloadDir(manifest.NativeClient));
                    string relative = Path.GetRelativePath(payload, Path.GetFullPath(filePath));
                    if (DualModPackageValidator.IsSafeRelativeVirtualPath(relative))
                    {
                        var files = new Lazy<HashSet<string>>(() => Directory.EnumerateFiles(payload, "*",
                                new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })
                            .Select(f => DualModPackageValidator.NormalizeVirtualPath(Path.GetRelativePath(payload, f)))
                            .ToHashSet(StringComparer.OrdinalIgnoreCase));
                        hasEffect = path => files.Value.Contains(path);
                    }
                }
                catch (InvalidDataException ex)
                {
                    validPayload = false;
                    diagnostics.Add(new(DiagnosticSeverity.Error, "PAY001", ex.Message));
                }

                if (validPayload)
                {
                    var effects = new RuntimeEffectAssets(manifest, root, hasEffect, diagnostics);
                    resolve = path => effects.IsOwnedEffect(path) ? effects.HasAsset(path) : HasAsset(path);
                }
            }
            foreach (string error in SkillPatchValidator.Validate(doc, registry, resolve, stock, companions))
                diagnostics.Add(new(DiagnosticSeverity.Error, "DAT035", error, filePath));
            ValidatePrimaryDocumentDetails(filePath, doc, registry, symbolOwners, diagnostics);
        }

        return new DatPatchValidationResult(
            diagnostics,
            conflicts,
            parsedPrimary.Select(p => p.Doc).ToList());
    }

    internal static List<DatPatchDocument> LoadCompanionDocuments(IReadOnlyList<string> companionPatchFiles)
    {
        var parsed = new List<DatPatchDocument>();
        var ignoredDiagnostics = new List<ValidationDiagnostic>();
        foreach (string file in companionPatchFiles)
        {
            if (TryParsePatchFile(file, ignoredDiagnostics, out var doc, expand: false) && doc is not null)
                parsed.Add(doc);
        }
        var result = new List<DatPatchDocument>();
        foreach (var group in parsed.GroupBy(d => d.ModId, StringComparer.OrdinalIgnoreCase))
        {
            DatPatchDocument merged = group.Count() == 1
                ? group.First()
                : WaypointModInstaller.ConsolidateModDatPatches(group.Key, [], group.ToArray())!;
            try
            {
                result.Add(SkillPatchExpander.Expand(merged));
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException)
            {
                // Companion expansion errors are surfaced by ValidateFiles.
            }
        }
        return result;
    }

    private static bool TryParsePatchFile(
        string filePath,
        List<ValidationDiagnostic> diagnostics,
        out DatPatchDocument? doc,
        bool expand = true)
    {
        doc = null;
        if (!File.Exists(filePath))
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, "DAT001", $"Patch file not found: '{filePath}'.", filePath));
            return false;
        }

        try
        {
            if (Path.GetFileName(filePath).Equals("mod.json", StringComparison.OrdinalIgnoreCase))
            {
                var manifest = DualModManifest.LoadFromFile(filePath);
                doc = WaypointModInstaller.ConsolidateModDatPatches(manifest.Id, manifest.Depends ?? [], [], manifest.NativeClient?.ActionAliases);
                return true;
            }

            DatPatchDocument parsed = DatPatchDocument.LoadFromFile(filePath);
            doc = expand ? SkillPatchExpander.Expand(parsed) : parsed;
            for (var dir = new FileInfo(filePath).Directory; dir is not null; dir = dir.Parent)
            {
                string path = Path.Combine(dir.FullName, "mod.json");
                if (!File.Exists(path)) continue;
                try
                {
                    var manifest = DualModManifest.LoadFromFile(path);
                    if (manifest.Id.Equals(doc.ModId, StringComparison.OrdinalIgnoreCase))
                    {
                        if (manifest.Depends is { Count: > 0 } deps)
                            doc = doc with { Depends = [.. deps.Concat(doc.Depends ?? []).Distinct(StringComparer.OrdinalIgnoreCase)] };
                        if (doc.ActionAliases is not null && manifest.NativeClient?.ActionAliases is { Count: > 0 } aliases)
                            doc = doc with { ActionAliases = [.. aliases.Concat(doc.ActionAliases).Distinct()] };
                    }
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException)
                {
                    diagnostics.Add(new(DiagnosticSeverity.Error, "DAT002", $"Failed to parse companion mod.json: {ex.Message}", path));
                    return false;
                }
                break;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException)
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, "DAT002", $"Failed to parse .datpatch.json: {ex.Message}", filePath));
            return false;
        }
    }

    private static void ValidatePrimaryDocumentDetails(
        string filePath,
        DatPatchDocument doc,
        Dat64SchemaRegistry registry,
        Dictionary<(string Table, string Key), (string ModId, string FilePath)> symbolOwners,
        List<ValidationDiagnostic> diagnostics)
    {
        if (registry.TryGetTable("Stats", out Dat64TableSchema? statsSchema) && statsSchema is not null)
        {
            foreach (DeadStatAllocationSpec deadSpec in doc.AllocateDeadStat)
            {
                ValidateFields(
                    filePath,
                    doc.ModId,
                    $"allocateDeadStat '{deadSpec.Key}'",
                    statsSchema,
                    deadSpec.Fields,
                    registry,
                    symbolOwners,
                    forbidStatsId: true,
                    diagnostics);

                if (deadSpec.Description is { AdditionalStats.Count: > 0 })
                {
                    foreach (string extraStat in deadSpec.Description.AdditionalStats)
                    {
                        ValidateStatDescriptionReference(filePath, doc.ModId, $"allocateDeadStat '{deadSpec.Key}'", extraStat, symbolOwners, diagnostics);
                    }
                }

                if (!string.IsNullOrWhiteSpace(deadSpec.OutputPath))
                {
                    string normalized = deadSpec.OutputPath.Replace('\\', '/').Trim().TrimStart('/');
                    if (normalized.Contains("..", StringComparison.Ordinal) || normalized.Contains(':', StringComparison.Ordinal))
                    {
                        diagnostics.Add(new(DiagnosticSeverity.Error, "DAT015",
                            $"Unsafe allocateDeadStat outputPath '{deadSpec.OutputPath}' in mod '{doc.ModId}'.",
                            filePath));
                    }
                }
            }
        }

        foreach (MultiStatDescriptionSpec multiSpec in doc.StatDescriptions.Concat(doc.StatFilterOverrides.SelectMany(f => f.Descriptions)))
        {
            if (multiSpec.Stats.Count == 0)
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "DAT031",
                    $"statDescriptions entry in mod '{doc.ModId}' must specify at least one stat id or $ref:Stats:<key>.",
                    filePath));
            }
            else
            {
                foreach (string statRef in multiSpec.Stats)
                {
                    ValidateStatDescriptionReference(filePath, doc.ModId, "statDescriptions", statRef, symbolOwners, diagnostics);
                }
            }

            if (multiSpec.Description is { AdditionalStats.Count: > 0 })
            {
                foreach (string extraRef in multiSpec.Description.AdditionalStats)
                {
                    ValidateStatDescriptionReference(filePath, doc.ModId, "statDescriptions.additionalStats", extraRef, symbolOwners, diagnostics);
                }
            }

            if (!string.IsNullOrWhiteSpace(multiSpec.OutputPath))
            {
                string normalized = multiSpec.OutputPath.Replace('\\', '/').Trim().TrimStart('/');
                if (normalized.Contains("..", StringComparison.Ordinal) || normalized.Contains(':', StringComparison.Ordinal))
                {
                    diagnostics.Add(new(DiagnosticSeverity.Error, "DAT015",
                        $"Unsafe statDescriptions outputPath '{multiSpec.OutputPath}' in mod '{doc.ModId}'.",
                        filePath));
                }
            }
        }

        foreach (var (rawTableName, tablePatch) in doc.Tables)
        {
            if (tablePatch is null || !registry.TryGetTable(rawTableName, out Dat64TableSchema? schema) || schema is null)
            {
                continue;
            }

            bool isStats = schema.Name.Equals("Stats", StringComparison.OrdinalIgnoreCase);

            foreach (DatAppendEntry entry in tablePatch.Append)
            {
                if (entry.CloneFromRow.HasValue && !string.IsNullOrWhiteSpace(entry.CloneFromId))
                {
                    diagnostics.Add(new(DiagnosticSeverity.Error, "DAT016",
                        $"Append entry '{entry.Key}' on '{schema.Name}' specifies both cloneFromRow and cloneFromId.",
                        filePath));
                }
                else if (entry.CloneFromRow is < 0)
                {
                    diagnostics.Add(new(DiagnosticSeverity.Error, "DAT017",
                        $"Append entry '{entry.Key}' on '{schema.Name}' has negative cloneFromRow ({entry.CloneFromRow.Value}).",
                        filePath));
                }

                string entryCtx = $"append '{entry.Key}'";
                ValidateFields(
                    filePath,
                    doc.ModId,
                    entryCtx,
                    schema,
                    entry.Fields,
                    registry,
                    symbolOwners,
                    forbidStatsId: false,
                    diagnostics);

                ValidateExplicitArrayOps(
                    filePath,
                    doc.ModId,
                    entryCtx,
                    schema,
                    entry.ArrayOps,
                    registry,
                    symbolOwners,
                    forbidStatsId: false,
                    diagnostics);

                DatLocaleMap.ValidateAndNormalize(
                    schema,
                    entry.LocalizedFields,
                    doc.ModId,
                    entryCtx,
                    (code, msg) => diagnostics.Add(new(DiagnosticSeverity.Error, code, msg, filePath)));
            }

            foreach (DatModifyEntry modEntry in tablePatch.Modify)
            {
                bool hasRow = modEntry.RowIndex.HasValue;
                bool hasId = !string.IsNullOrWhiteSpace(modEntry.Id);
                if (hasRow == hasId)
                {
                    diagnostics.Add(new(DiagnosticSeverity.Error, "DAT018",
                        $"Modify entry on '{schema.Name}' in mod '{doc.ModId}' must specify exactly one of 'rowIndex' or 'id'.",
                        filePath));
                }
                else if (modEntry.RowIndex is < 0)
                {
                    diagnostics.Add(new(DiagnosticSeverity.Error, "DAT017",
                        $"Modify entry on '{schema.Name}' has negative rowIndex ({modEntry.RowIndex.Value}).",
                        filePath));
                }

                if (isStats && modEntry.RowIndex == Dat64SchemaRegistry.ForbiddenDummyStatRow)
                {
                    diagnostics.Add(new(DiagnosticSeverity.Error, "DAT006",
                        $"Mod '{doc.ModId}' attempted to modify forbidden Stats row {Dat64SchemaRegistry.ForbiddenDummyStatRow} ('dummy_stat_display_nothing').",
                        filePath));
                }

                string entryCtx = $"modify {(hasId ? $"'{modEntry.Id}'" : $"row {modEntry.RowIndex}")}";
                ValidateFields(
                    filePath,
                    doc.ModId,
                    entryCtx,
                    schema,
                    modEntry.Fields,
                    registry,
                    symbolOwners,
                    forbidStatsId: isStats,
                    diagnostics);

                ValidateExplicitArrayOps(
                    filePath,
                    doc.ModId,
                    entryCtx,
                    schema,
                    modEntry.ArrayOps,
                    registry,
                    symbolOwners,
                    forbidStatsId: isStats,
                    diagnostics);

                DatLocaleMap.ValidateAndNormalize(
                    schema,
                    modEntry.LocalizedFields,
                    doc.ModId,
                    entryCtx,
                    (code, msg) => diagnostics.Add(new(DiagnosticSeverity.Error, code, msg, filePath)));
            }
        }
    }

    private static void ValidateStatDescriptionReference(
        string filePath,
        string modId,
        string ctx,
        string rawStat,
        Dictionary<(string Table, string Key), (string ModId, string FilePath)> symbolOwners,
        List<ValidationDiagnostic> diagnostics)
    {
        if (string.IsNullOrWhiteSpace(rawStat))
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, "DAT031",
                $"Empty stat reference in {ctx} for mod '{modId}'.", filePath));
            return;
        }

        string trimmed = rawStat.Trim();
        if (!trimmed.StartsWith(RefPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        string remainder = trimmed[RefPrefix.Length..];
        int sep = remainder.IndexOf(':', StringComparison.Ordinal);
        if (sep <= 0 || sep + 1 >= remainder.Length)
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, "DAT023",
                $"Malformed symbolic reference '{trimmed}' in {ctx} for mod '{modId}'. Expected '$ref:Stats:EntryKey'.", filePath));
            return;
        }

        string targetTable = remainder[..sep].Trim();
        string targetKey = remainder[(sep + 1)..].Trim();
        if (!targetTable.Equals("Stats", StringComparison.OrdinalIgnoreCase))
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, "DAT024",
                $"StatDescriptions reference '{trimmed}' in {ctx} must target table 'Stats', not '{targetTable}'.", filePath));
            return;
        }

        if (!symbolOwners.ContainsKey(("Stats", targetKey)))
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, "DAT025",
                $"Unresolved symbolic reference '{trimmed}' in {ctx}: no dead stat '{targetKey}' declared.", filePath));
        }
    }

    private static void ValidateExplicitArrayOps(
        string filePath,
        string modId,
        string entryContext,
        Dat64TableSchema schema,
        IReadOnlyDictionary<string, DatArrayOperation> arrayOps,
        Dat64SchemaRegistry registry,
        Dictionary<(string Table, string Key), (string ModId, string FilePath)> symbolOwners,
        bool forbidStatsId,
        List<ValidationDiagnostic> diagnostics)
    {
        foreach (var (fieldKey, op) in arrayOps)
        {
            if (op is null)
            {
                continue;
            }

            if (!schema.TryResolveColumn(fieldKey, out Dat64ColumnSchema? col) || col is null)
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "DAT019",
                    $"Unknown column '{fieldKey}' in arrayOps on table '{schema.Name}' in mod '{modId}' ({entryContext}).",
                    filePath));
                continue;
            }

            if (forbidStatsId && (ForbiddenStatsModifyColumns.Contains(col.Name) || col.Offset == 0))
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "DAT020",
                    $"Protected column 'Stats.{col.Name}' cannot be modified in mod '{modId}' ({entryContext}).",
                    filePath));
                continue;
            }

            if (!col.IsArray || col.IsOpaqueArray)
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "DAT030",
                    $"Column '{schema.Name}.{col.Name}' in mod '{modId}' ({entryContext}) is not a typed array column and cannot accept array operations.",
                    filePath));
                continue;
            }

            ValidateArrayOperationElements(filePath, modId, entryContext, schema.Name, col, op, registry, symbolOwners, diagnostics);
        }
    }

    private static void ValidateFields(
        string filePath,
        string modId,
        string entryContext,
        Dat64TableSchema schema,
        IReadOnlyDictionary<string, JsonElement> fields,
        Dat64SchemaRegistry registry,
        Dictionary<(string Table, string Key), (string ModId, string FilePath)> symbolOwners,
        bool forbidStatsId,
        List<ValidationDiagnostic> diagnostics)
    {
        foreach (var (fieldKey, value) in fields)
        {
            if (!schema.TryResolveColumn(fieldKey, out Dat64ColumnSchema? col) || col is null)
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "DAT019",
                    $"Unknown column '{fieldKey}' on table '{schema.Name}' in mod '{modId}' ({entryContext}).",
                    filePath));
                continue;
            }

            if (forbidStatsId && (ForbiddenStatsModifyColumns.Contains(col.Name) || col.Offset == 0))
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "DAT020",
                    $"Protected column 'Stats.{col.Name}' cannot be modified in mod '{modId}' ({entryContext}) without breaking LocalExile Stat.Checksum.",
                    filePath));
                continue;
            }

            if (col.IsOpaqueArray)
            {
                if (value.ValueKind != JsonValueKind.Null && !(value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 0))
                {
                    diagnostics.Add(new(DiagnosticSeverity.Error, "DAT021",
                        $"Opaque array column '{schema.Name}.{col.Name}' only accepts null or [] in mod '{modId}' ({entryContext}).",
                        filePath));
                }

                continue;
            }

            if (col.IsArray)
            {
                if (value.ValueKind == JsonValueKind.Null)
                {
                    continue;
                }

                if (value.ValueKind == JsonValueKind.Object)
                {
                    if (!DatArrayOperation.TryParseFromJsonObject(value, out DatArrayOperation? inlineOp, out string? parseErr) ||
                        parseErr is not null || inlineOp is null)
                    {
                        diagnostics.Add(new(DiagnosticSeverity.Error, "DAT030",
                            $"Invalid array operation object on '{schema.Name}.{col.Name}' in mod '{modId}' ({entryContext}): {parseErr ?? "malformed array op"}.",
                            filePath));
                    }
                    else
                    {
                        ValidateArrayOperationElements(filePath, modId, entryContext, schema.Name, col, inlineOp, registry, symbolOwners, diagnostics);
                    }

                    continue;
                }

                if (value.ValueKind != JsonValueKind.Array)
                {
                    diagnostics.Add(new(DiagnosticSeverity.Error, "DAT021",
                        $"Column '{schema.Name}.{col.Name}' expects a JSON array, array operation object, or null in mod '{modId}' ({entryContext}), got {value.ValueKind}.",
                        filePath));
                    continue;
                }

                foreach (JsonElement el in value.EnumerateArray())
                {
                    if (col.IsInterval)
                    {
                        ValidateIntervalValue(filePath, modId, entryContext, schema.Name, col, el, registry, symbolOwners, diagnostics);
                    }
                    else
                    {
                        ValidateScalarValue(filePath, modId, entryContext, schema.Name, col, el, registry, symbolOwners, diagnostics);
                    }
                }
            }
            else if (col.IsInterval)
            {
                ValidateIntervalValue(filePath, modId, entryContext, schema.Name, col, value, registry, symbolOwners, diagnostics);
            }
            else
            {
                ValidateScalarValue(filePath, modId, entryContext, schema.Name, col, value, registry, symbolOwners, diagnostics);

                if (col.Name.Equals("HASH16", StringComparison.OrdinalIgnoreCase) &&
                    value.ValueKind == JsonValueKind.Number &&
                    value.TryGetInt64(out long h16) &&
                    h16 == 0)
                {
                    diagnostics.Add(new(DiagnosticSeverity.Error, "DAT022",
                        $"Column '{schema.Name}.HASH16' cannot be 0 in mod '{modId}' ({entryContext}).",
                        filePath));
                }
            }
        }
    }

    private static void ValidateArrayOperationElements(
        string filePath,
        string modId,
        string entryContext,
        string tableName,
        Dat64ColumnSchema col,
        DatArrayOperation op,
        Dat64SchemaRegistry registry,
        Dictionary<(string Table, string Key), (string ModId, string FilePath)> symbolOwners,
        List<ValidationDiagnostic> diagnostics)
    {
        void ValidateElement(string ctx, JsonElement el)
        {
            if (col.IsInterval)
            {
                ValidateIntervalValue(filePath, modId, ctx, tableName, col, el, registry, symbolOwners, diagnostics);
            }
            else
            {
                ValidateScalarValue(filePath, modId, ctx, tableName, col, el, registry, symbolOwners, diagnostics);
            }
        }

        foreach (JsonElement el in op.AppendItems)
        {
            ValidateElement($"{entryContext}.appendItems", el);
        }

        foreach (JsonElement el in op.RemoveItems)
        {
            ValidateElement($"{entryContext}.removeItems", el);
        }

        foreach (var (idx, el) in op.SetIndex)
        {
            if (idx < 0)
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "DAT030",
                    $"Negative setIndex ({idx}) on '{tableName}.{col.Name}' in mod '{modId}' ({entryContext}).",
                    filePath));
            }
            else
            {
                ValidateElement($"{entryContext}.setIndex[{idx}]", el);
            }
        }
    }

    private static void ValidateIntervalValue(
        string filePath,
        string modId,
        string entryContext,
        string tableName,
        Dat64ColumnSchema col,
        JsonElement value,
        Dat64SchemaRegistry registry,
        Dictionary<(string Table, string Key), (string ModId, string FilePath)> symbolOwners,
        List<ValidationDiagnostic> diagnostics)
    {
        if (value.ValueKind == JsonValueKind.Array)
        {
            if (value.GetArrayLength() != 2)
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "DAT030",
                    $"Interval column '{tableName}.{col.Name}' requires a 2-element [min, max] array in mod '{modId}' ({entryContext}), got {value.GetArrayLength()} element(s).",
                    filePath));
                return;
            }

            ValidateScalarValue(filePath, modId, $"{entryContext}[min]", tableName, col, value[0], registry, symbolOwners, diagnostics);
            ValidateScalarValue(filePath, modId, $"{entryContext}[max]", tableName, col, value[1], registry, symbolOwners, diagnostics);
            return;
        }

        if (value.ValueKind == JsonValueKind.Object)
        {
            JsonElement minEl = default;
            JsonElement maxEl = default;
            bool hasMin = false;
            bool hasMax = false;
            foreach (JsonProperty p in value.EnumerateObject())
            {
                if (p.Name.Equals("min", StringComparison.OrdinalIgnoreCase)) { minEl = p.Value; hasMin = true; }
                else if (p.Name.Equals("max", StringComparison.OrdinalIgnoreCase)) { maxEl = p.Value; hasMax = true; }
            }

            if (hasMin && hasMax)
            {
                ValidateScalarValue(filePath, modId, $"{entryContext}[min]", tableName, col, minEl, registry, symbolOwners, diagnostics);
                ValidateScalarValue(filePath, modId, $"{entryContext}[max]", tableName, col, maxEl, registry, symbolOwners, diagnostics);
                return;
            }
        }

        diagnostics.Add(new(DiagnosticSeverity.Error, "DAT030",
            $"Interval column '{tableName}.{col.Name}' requires a 2-element [min, max] array or {{ \"min\", \"max\" }} object in mod '{modId}' ({entryContext}), got {value.ValueKind}.",
            filePath));
    }

    private static void ValidateScalarValue(
        string filePath,
        string modId,
        string entryContext,
        string tableName,
        Dat64ColumnSchema col,
        JsonElement element,
        Dat64SchemaRegistry registry,
        Dictionary<(string Table, string Key), (string ModId, string FilePath)> symbolOwners,
        List<ValidationDiagnostic> diagnostics)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            string raw = element.GetString() ?? string.Empty;
            if (raw.StartsWith(RefPrefix, StringComparison.OrdinalIgnoreCase))
            {
                if (col.Type is Dat64ColumnType.Bool or Dat64ColumnType.F32 or Dat64ColumnType.F64 or Dat64ColumnType.String)
                {
                    diagnostics.Add(new(DiagnosticSeverity.Error, "DAT027",
                        $"Column '{tableName}.{col.Name}' (type {col.Type}) does not accept $ref reference '{raw}' in mod '{modId}' ({entryContext}).",
                        filePath));
                    return;
                }

                ValidateSymbolicRef(filePath, modId, entryContext, tableName, col, raw, symbolOwners, diagnostics);
                return;
            }

            if (raw.StartsWith(LookupPrefix, StringComparison.OrdinalIgnoreCase))
            {
                if (col.Type is Dat64ColumnType.Bool or Dat64ColumnType.F32 or Dat64ColumnType.F64 or Dat64ColumnType.String)
                {
                    diagnostics.Add(new(DiagnosticSeverity.Error, "DAT027",
                        $"Column '{tableName}.{col.Name}' (type {col.Type}) does not accept $lookup reference '{raw}' in mod '{modId}' ({entryContext}).",
                        filePath));
                    return;
                }

                ValidateStockLookupRef(filePath, modId, entryContext, tableName, col, raw, registry, diagnostics);
                return;
            }
        }

        switch (col.Type)
        {
            case Dat64ColumnType.Bool:
                if (element.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    if (!(element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out int bv) && bv is 0 or 1))
                    {
                        diagnostics.Add(new(DiagnosticSeverity.Error, "DAT027",
                            $"Column '{tableName}.{col.Name}' expects a boolean (true/false) in mod '{modId}' ({entryContext}), got '{element}'.",
                            filePath));
                    }
                }
                break;

            case Dat64ColumnType.I8:
                ValidateSignedIntRange(filePath, modId, entryContext, tableName, col, element, sbyte.MinValue, sbyte.MaxValue, "i8", diagnostics);
                break;

            case Dat64ColumnType.U8:
                ValidateUnsignedIntRange(filePath, modId, entryContext, tableName, col, element, byte.MaxValue, "u8", diagnostics);
                break;

            case Dat64ColumnType.I16:
                ValidateSignedIntRange(filePath, modId, entryContext, tableName, col, element, short.MinValue, short.MaxValue, "i16", diagnostics);
                break;

            case Dat64ColumnType.U16:
                ValidateUnsignedIntRange(filePath, modId, entryContext, tableName, col, element, ushort.MaxValue, "u16", diagnostics);
                break;

            case Dat64ColumnType.I32:
                bool isOverrideHash = registry.GetRequiredTable(tableName).Hash16Column == col;
                ValidateSignedIntRange(filePath, modId, entryContext, tableName, col, element,
                    isOverrideHash ? 1 : int.MinValue, isOverrideHash ? ushort.MaxValue : int.MaxValue, "i32", diagnostics);
                break;

            case Dat64ColumnType.U32:
                ValidateUnsignedIntRange(filePath, modId, entryContext, tableName, col, element, uint.MaxValue, "u32", diagnostics);
                break;

            case Dat64ColumnType.I64:
                ValidateSignedIntRange(filePath, modId, entryContext, tableName, col, element, long.MinValue, long.MaxValue, "i64", diagnostics);
                break;

            case Dat64ColumnType.U64:
                ValidateUnsignedIntRange(filePath, modId, entryContext, tableName, col, element, ulong.MaxValue, "u64", diagnostics);
                break;

            case Dat64ColumnType.F32:
                if (element.ValueKind != JsonValueKind.Number || !element.TryGetSingle(out float f32) || !float.IsFinite(f32))
                {
                    diagnostics.Add(new(DiagnosticSeverity.Error, "DAT027",
                        $"Column '{tableName}.{col.Name}' expects a finite f32 number in mod '{modId}' ({entryContext}), got '{element}'.",
                        filePath));
                }
                break;

            case Dat64ColumnType.F64:
                if (element.ValueKind != JsonValueKind.Number || !element.TryGetDouble(out double f64) || !double.IsFinite(f64))
                {
                    diagnostics.Add(new(DiagnosticSeverity.Error, "DAT027",
                        $"Column '{tableName}.{col.Name}' expects a finite f64 number in mod '{modId}' ({entryContext}), got '{element}'.",
                        filePath));
                }
                break;

            case Dat64ColumnType.String:
                if (element.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                {
                    diagnostics.Add(new(DiagnosticSeverity.Error, "DAT027",
                        $"Column '{tableName}.{col.Name}' expects a string or null in mod '{modId}' ({entryContext}), got {element.ValueKind}.",
                        filePath));
                }
                break;

            case Dat64ColumnType.Row:
            case Dat64ColumnType.ForeignRow:
                if (element.ValueKind == JsonValueKind.Null)
                {
                    break;
                }

                if (element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out _))
                {
                    break;
                }

                diagnostics.Add(new(DiagnosticSeverity.Error, "DAT027",
                    $"Column '{tableName}.{col.Name}' ({col.Type}) expects null, an integer row index, '$ref:Table:Key', or '$lookup:Table:Id' in mod '{modId}' ({entryContext}), got '{element}'.",
                    filePath));
                break;

            case Dat64ColumnType.EnumRow:
                if (element.ValueKind == JsonValueKind.Null)
                {
                    break;
                }

                ValidateSignedIntRange(filePath, modId, entryContext, tableName, col, element, int.MinValue, uint.MaxValue, "enumrow", diagnostics);
                break;
        }
    }

    private static void ValidateSignedIntRange(
        string filePath,
        string modId,
        string entryContext,
        string tableName,
        Dat64ColumnSchema col,
        JsonElement element,
        long min,
        long max,
        string typeLabel,
        List<ValidationDiagnostic> diagnostics)
    {
        long parsed;
        if (element.ValueKind == JsonValueKind.Number)
        {
            if (!element.TryGetInt64(out parsed))
            {
                if (element.TryGetDouble(out double d) && Math.Truncate(d) == d)
                {
                    diagnostics.Add(new(DiagnosticSeverity.Error, "DAT028",
                        $"Value '{element}' on '{tableName}.{col.Name}' ({typeLabel}) is out of range [{min}, {max}] in mod '{modId}' ({entryContext}).",
                        filePath));
                }
                else
                {
                    diagnostics.Add(new(DiagnosticSeverity.Error, "DAT027",
                        $"Column '{tableName}.{col.Name}' ({typeLabel}) expects an integer in mod '{modId}' ({entryContext}), got '{element}'.",
                        filePath));
                }

                return;
            }
        }
        else if (element.ValueKind == JsonValueKind.String)
        {
            string s = element.GetString() ?? string.Empty;
            if (!TryParseHexOrInt64(s, out parsed))
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "DAT027",
                    $"Column '{tableName}.{col.Name}' ({typeLabel}) expects an integer (or $ref/$lookup/0x hex) in mod '{modId}' ({entryContext}), got string '{s}'.",
                    filePath));
                return;
            }
        }
        else
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, "DAT027",
                $"Column '{tableName}.{col.Name}' ({typeLabel}) expects an integer in mod '{modId}' ({entryContext}), got {element.ValueKind}.",
                filePath));
            return;
        }

        if (parsed < min || parsed > max)
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, "DAT028",
                $"Value {parsed} on '{tableName}.{col.Name}' ({typeLabel}) is out of range [{min}, {max}] in mod '{modId}' ({entryContext}).",
                filePath));
        }
    }

    private static void ValidateUnsignedIntRange(
        string filePath,
        string modId,
        string entryContext,
        string tableName,
        Dat64ColumnSchema col,
        JsonElement element,
        ulong max,
        string typeLabel,
        List<ValidationDiagnostic> diagnostics)
    {
        ulong parsed;
        if (element.ValueKind == JsonValueKind.Number)
        {
            if (element.TryGetInt64(out long signedVal) && signedVal < 0)
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "DAT028",
                    $"Negative value {signedVal} on unsigned column '{tableName}.{col.Name}' ({typeLabel}) is out of range [0, {max}] in mod '{modId}' ({entryContext}).",
                    filePath));
                return;
            }

            if (!element.TryGetUInt64(out parsed))
            {
                if (element.TryGetDouble(out double d) && Math.Truncate(d) == d)
                {
                    diagnostics.Add(new(DiagnosticSeverity.Error, "DAT028",
                        $"Value '{element}' on '{tableName}.{col.Name}' ({typeLabel}) is out of range [0, {max}] in mod '{modId}' ({entryContext}).",
                        filePath));
                }
                else
                {
                    diagnostics.Add(new(DiagnosticSeverity.Error, "DAT027",
                        $"Column '{tableName}.{col.Name}' ({typeLabel}) expects an unsigned integer in mod '{modId}' ({entryContext}), got '{element}'.",
                        filePath));
                }

                return;
            }
        }
        else if (element.ValueKind == JsonValueKind.String)
        {
            string s = element.GetString() ?? string.Empty;
            if (TryParseHexOrInt64(s, out long signedStr) && signedStr < 0)
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "DAT028",
                    $"Negative value {signedStr} on unsigned column '{tableName}.{col.Name}' ({typeLabel}) is out of range [0, {max}] in mod '{modId}' ({entryContext}).",
                    filePath));
                return;
            }

            if (!TryParseHexOrUInt64(s, out parsed))
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "DAT027",
                    $"Column '{tableName}.{col.Name}' ({typeLabel}) expects an unsigned integer in mod '{modId}' ({entryContext}), got string '{s}'.",
                    filePath));
                return;
            }
        }
        else
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, "DAT027",
                $"Column '{tableName}.{col.Name}' ({typeLabel}) expects an unsigned integer in mod '{modId}' ({entryContext}), got {element.ValueKind}.",
                filePath));
            return;
        }

        if (parsed > max)
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, "DAT028",
                $"Value {parsed} on '{tableName}.{col.Name}' ({typeLabel}) exceeds maximum {max} in mod '{modId}' ({entryContext}).",
                filePath));
        }
    }

    private static bool TryParseHexOrInt64(string text, out long value)
    {
        ReadOnlySpan<char> span = text.AsSpan().Trim();
        if (span.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return long.TryParse(span[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        }

        return long.TryParse(span, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private static bool TryParseHexOrUInt64(string text, out ulong value)
    {
        ReadOnlySpan<char> span = text.AsSpan().Trim();
        if (span.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return ulong.TryParse(span[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        }

        return ulong.TryParse(span, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private static void ValidateSymbolicRef(
        string filePath,
        string modId,
        string entryContext,
        string tableName,
        Dat64ColumnSchema col,
        string raw,
        Dictionary<(string Table, string Key), (string ModId, string FilePath)> symbolOwners,
        List<ValidationDiagnostic> diagnostics)
    {
        string remainder = raw[RefPrefix.Length..];
        int sep = remainder.IndexOf(':', StringComparison.Ordinal);
        if (sep <= 0 || sep + 1 >= remainder.Length)
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, "DAT023",
                $"Malformed symbolic reference '{raw}' on '{tableName}.{col.Name}' in mod '{modId}' ({entryContext}). Expected '$ref:TableName:EntryKey'.",
                filePath));
            return;
        }

        string targetTable = remainder[..sep].Trim();
        string targetKey = remainder[(sep + 1)..].Trim();

        if (!string.IsNullOrWhiteSpace(col.ReferenceTable) &&
            !col.ReferenceTable.Equals(targetTable, StringComparison.OrdinalIgnoreCase))
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, "DAT024",
                $"Cross-table $ref type mismatch on '{tableName}.{col.Name}' in mod '{modId}' ({entryContext}): column references '{col.ReferenceTable}', but '{raw}' targets '{targetTable}'.",
                filePath));
        }

        if (!symbolOwners.ContainsKey((targetTable, targetKey)))
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, "DAT025",
                $"Unresolved symbolic reference '{raw}' on '{tableName}.{col.Name}' in mod '{modId}' ({entryContext}): no entry '{targetKey}' declared for table '{targetTable}'.",
                filePath));
        }
    }

    private static void ValidateStockLookupRef(
        string filePath,
        string modId,
        string entryContext,
        string tableName,
        Dat64ColumnSchema col,
        string raw,
        Dat64SchemaRegistry registry,
        List<ValidationDiagnostic> diagnostics)
    {
        string remainder = raw[LookupPrefix.Length..];
        int sep = remainder.IndexOf(':', StringComparison.Ordinal);
        if (sep <= 0 || sep + 1 >= remainder.Length)
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, "DAT029",
                $"Malformed stock lookup '{raw}' on '{tableName}.{col.Name}' in mod '{modId}' ({entryContext}). Expected '$lookup:TableName:RowId'.",
                filePath));
            return;
        }

        string targetTable = remainder[..sep].Trim();
        string targetId = remainder[(sep + 1)..].Trim();
        if (string.IsNullOrWhiteSpace(targetTable) || string.IsNullOrWhiteSpace(targetId))
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, "DAT029",
                $"Malformed stock lookup '{raw}' on '{tableName}.{col.Name}' in mod '{modId}' ({entryContext}). Expected '$lookup:TableName:RowId'.",
                filePath));
            return;
        }

        if (!string.IsNullOrWhiteSpace(col.ReferenceTable) &&
            !col.ReferenceTable.Equals(targetTable, StringComparison.OrdinalIgnoreCase))
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, "DAT024",
                $"Cross-table $lookup type mismatch on '{tableName}.{col.Name}' in mod '{modId}' ({entryContext}): column references '{col.ReferenceTable}', but '{raw}' targets '{targetTable}'.",
                filePath));
        }

        if (!registry.TryGetTable(targetTable, out _))
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, "DAT029",
                $"Stock lookup '{raw}' on '{tableName}.{col.Name}' targets unknown table '{targetTable}' not present in the 3.29 schema registry.",
                filePath));
        }
    }

    private static void ValidateDependencyGraph(
        List<(string FilePath, DatPatchDocument Doc, bool IsPrimary)> parsedAll,
        List<ValidationDiagnostic> diagnostics,
        List<CrossModConflict> conflicts)
    {
        var byId = new Dictionary<string, (string FilePath, DatPatchDocument Doc, bool IsPrimary)>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in parsedAll)
        {
            byId.TryAdd(item.Doc.ModId, item);
        }

        var inDegree = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var dependents = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (string id in byId.Keys)
        {
            inDegree[id] = 0;
            dependents[id] = [];
        }

        foreach (var (filePath, doc, isPrimary) in byId.Values)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string dep in doc.Depends)
            {
                if (string.IsNullOrWhiteSpace(dep))
                {
                    continue;
                }

                if (dep.Equals(doc.ModId, StringComparison.OrdinalIgnoreCase))
                {
                    if (isPrimary)
                    {
                        diagnostics.Add(new(DiagnosticSeverity.Error, "DAT026",
                            $"Mod '{doc.ModId}' cannot depend on itself in .datpatch.json.",
                            filePath));
                    }

                    continue;
                }

                if (byId.ContainsKey(dep) && seen.Add(dep))
                {
                    dependents[dep].Add(doc.ModId);
                    inDegree[doc.ModId]++;
                }
            }
        }

        var queue = new Queue<string>(inDegree.Where(kv => kv.Value == 0).Select(kv => kv.Key));
        int visited = 0;
        while (queue.Count > 0)
        {
            string cur = queue.Dequeue();
            visited++;
            foreach (string next in dependents[cur])
            {
                inDegree[next]--;
                if (inDegree[next] == 0)
                {
                    queue.Enqueue(next);
                }
            }
        }

        if (visited != byId.Count)
        {
            string[] cycleMembers = inDegree.Where(kv => kv.Value > 0)
                .Select(kv => kv.Key)
                .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            conflicts.Add(new CrossModConflict(
                "DPF005",
                "DependencyCycle",
                string.Join(" -> ", cycleMembers),
                cycleMembers.First(),
                cycleMembers.Last(),
                string.Create(CultureInfo.InvariantCulture, $"Dependency cycle detected among .datpatch.json mods: [{string.Join(", ", cycleMembers)}].")));
        }
    }

    private sealed class ModifyTargetComparer : IEqualityComparer<(string Table, string Target, string Column)>
    {
        public static readonly ModifyTargetComparer Instance = new();

        public bool Equals((string Table, string Target, string Column) x, (string Table, string Target, string Column) y) =>
            string.Equals(x.Table, y.Table, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.Target, y.Target, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.Column, y.Column, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Table, string Target, string Column) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Table),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Target),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Column));
    }

    private sealed class TupleKeyComparer : IEqualityComparer<(string Table, string Key)>
    {
        public static readonly TupleKeyComparer Instance = new();

        public bool Equals((string Table, string Key) x, (string Table, string Key) y) =>
            string.Equals(x.Table, y.Table, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.Key, y.Key, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Table, string Key) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Table),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Key));
    }
}
