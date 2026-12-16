using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LocalExile.Client.AssetPipeline.Animation;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Text;
using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Client.Waypoint;

/// <summary>
/// Stable JSON bridge owned by LECE for building, checking, cleaning, and validating <c>Client/Mods/.merged-cache/</c>.
/// Invoked directly by <c>nativemods rebuild-cache</c>, by LECE's own <c>ClientHostRuntime</c> startup check, and by
/// launchers such as Waypoint via an isolated <c>AssemblyLoadContext</c> so launchers never vendor DAT merger code.
/// </summary>
public static class LeceCacheBridge
{
    public const string ContentRowMapFileName = "content-row-map.json";
    public const string MergeFingerprintFileName = ".merge-fingerprint.json";
    public const string ClientModStateFileName = ".client-mod-state.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public sealed record BridgeRequest
    {
        public required string Action { get; init; }
        public string? RootDirectory { get; init; }
        public string? ClientDirectory { get; init; }
        public string? ModsDirectory { get; init; }
        public string? StockClientDirectory { get; init; }
        public string? ServerExportDirectory { get; init; }
        public string? PackageDirectory { get; init; }
        public IReadOnlyList<string>? EnabledModIds { get; init; }
        public bool IncludeStandaloneMods { get; init; } = true;
    }

    public sealed record BridgeDiagnostic(string Severity, string Code, string Message, string? Path = null);

    public sealed record BridgeConflict(string Code, string Kind, string ModA, string ModB, string Resource, string Message);

    public sealed record BridgeResponse
    {
        public required bool Ok { get; init; }
        public string? Error { get; init; }
        public bool Rebuilt { get; init; }
        public bool Cleaned { get; init; }
        public bool IsCurrent { get; init; }
        public bool MergedCachePresent { get; init; }
        public bool HasMergedContent { get; init; }
        public string? StockDatSourceKind { get; init; }
        public string? MergedCacheDirectory { get; init; }
        public string? ContentRowMapDigest { get; init; }
        public string? GameplayDigest { get; init; }
        public string? CosmeticDigest { get; init; }
        public string? AreaRowsDigest { get; init; }
        public IReadOnlyList<string> IncludedMods { get; init; } = [];
        public IReadOnlyList<string> MergedTables { get; init; } = [];
        public IReadOnlyList<string> GeneratedOverlays { get; init; } = [];
        public IReadOnlyList<string> Warnings { get; init; } = [];
        public IReadOnlyList<BridgeDiagnostic> Diagnostics { get; init; } = [];
        public IReadOnlyList<BridgeConflict> Conflicts { get; init; } = [];
    }

    /// <summary>Stable string-in / string-out JSON entrypoint for isolated launcher / ALC invocation.</summary>
    public static string InvokeJson(string requestJson)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestJson);
        try
        {
            BridgeRequest request = JsonSerializer.Deserialize<BridgeRequest>(requestJson, JsonOptions)
                ?? throw new InvalidDataException("Empty LeceCacheBridge request.");
            BridgeResponse response = Execute(request);
            return JsonSerializer.Serialize(response, JsonOptions);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new BridgeResponse
            {
                Ok = false,
                Error = ex.Message,
            }, JsonOptions);
        }
    }

    /// <summary>Executes a structured cache/validation request directly in-process.</summary>
    public static BridgeResponse Execute(BridgeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Action.Trim().ToLowerInvariant() switch
        {
            "rebuild-cache" => RebuildCache(request),
            "check-cache" => CheckCache(request),
            "clean-cache" => CleanCache(request),
            "validate-package" => ValidatePackage(request),
            _ => new BridgeResponse { Ok = false, Error = $"Unknown LeceCacheBridge action '{request.Action}'." },
        };
    }

    /// <summary>
    /// Ensures <c>Client/Mods/.merged-cache/</c> matches all enabled/present client mods when a stock archive source is
    /// available. Safe to invoke on LECE startup (returns <see langword="null"/> if no rebuild was needed).
    /// </summary>
    public static BridgeResponse? EnsureMergedCacheUpToDate(string clientDirectory, string? modsDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientDirectory);
        var checkReq = new BridgeRequest
        {
            Action = "check-cache",
            ClientDirectory = clientDirectory,
            ModsDirectory = modsDirectory,
            StockClientDirectory = clientDirectory,
        };
        BridgeResponse status = CheckCache(checkReq);
        if (!status.Ok) return status;
        if (status.IsCurrent)
        {
            return null;
        }

        if (!status.HasMergedContent)
        {
            return CleanCache(checkReq with { Action = "clean-cache" });
        }

        if (string.Equals(status.StockDatSourceKind, "none", StringComparison.OrdinalIgnoreCase))
        {
            return status;
        }

        return RebuildCache(checkReq with { Action = "rebuild-cache" });
    }

    private static BridgeResponse RunCacheOperation(BridgeRequest request, Func<BridgeRequest, BridgeResponse> operation)
    {
        try { return operation(request); }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or JsonException
            or ArgumentException or InvalidOperationException or NotSupportedException or OverflowException)
        {
            return new BridgeResponse { Ok = false, IsCurrent = false, Error = ex.Message };
        }
    }

    public static BridgeResponse CheckCache(BridgeRequest request) => RunCacheOperation(request, CheckCacheCore);

    private static BridgeResponse CheckCacheCore(BridgeRequest request)
    {
        var (clientDir, modsDir, mergedCacheDir, stockDir, sourceKind) = ResolveDirectories(request);
        List<DiscoveredClientMod> activeMods = DiscoverEnabledMods(modsDir, request.EnabledModIds, request.IncludeStandaloneMods);
        bool hasContent = activeMods.Any(m => m.HasMergedContent);
        bool cachePresent = Directory.Exists(mergedCacheDir) && File.Exists(Path.Combine(mergedCacheDir, ContentRowMapFileName));
        string fingerprint = ComputeInputFingerprint(activeMods, clientDir, stockDir);

        string? savedFingerprint = ReadSavedFingerprint(mergedCacheDir);
        bool isCurrent = hasContent
            ? cachePresent && string.Equals(savedFingerprint, fingerprint, StringComparison.Ordinal)
            : !cachePresent;

        ContentRowMap? rowMap = null;
        if (cachePresent)
        {
            try
            {
                rowMap = ContentRowMap.Parse(File.ReadAllText(Path.Combine(mergedCacheDir, ContentRowMapFileName)));
                if (isCurrent)
                {
                    bool hasRequiredAnimationContacts = !activeMods.Any(m => m.Animations.Count > 0) ||
                        rowMap.GeneratedOverlays.Any(o => o.VirtualPath.Equals(AnimationContactsExporter.FileName, StringComparison.OrdinalIgnoreCase));
                    isCurrent = hasRequiredAnimationContacts && AllDeclaredOutputsValid(mergedCacheDir, rowMap);
                }
            }
            catch
            {
                isCurrent = false;
            }
        }

        return new BridgeResponse
        {
            Ok = true,
            IsCurrent = isCurrent,
            MergedCachePresent = cachePresent,
            HasMergedContent = hasContent,
            StockDatSourceKind = sourceKind,
            MergedCacheDirectory = mergedCacheDir,
            ContentRowMapDigest = rowMap?.Digest,
            GameplayDigest = rowMap?.GameplayDigest,
            CosmeticDigest = rowMap?.CosmeticDigest,
            AreaRowsDigest = rowMap?.AreaRowsDigest,
            IncludedMods = rowMap?.Mods ?? activeMods.Select(m => m.ModId).ToArray(),
            MergedTables = rowMap?.Tables.Keys.Order(StringComparer.Ordinal).ToArray() ?? [],
            GeneratedOverlays = rowMap?.GeneratedOverlays.Select(o => o.VirtualPath).Order(StringComparer.Ordinal).ToArray() ?? [],
        };
    }

    public static BridgeResponse CleanCache(BridgeRequest request)
    {
        var (_, _, mergedCacheDir, _, sourceKind) = ResolveDirectories(request);
        bool cleaned = false;
        if (Directory.Exists(mergedCacheDir))
        {
            Directory.Delete(mergedCacheDir, recursive: true);
            cleaned = true;
        }

        return new BridgeResponse
        {
            Ok = true,
            Cleaned = cleaned,
            IsCurrent = true,
            MergedCachePresent = false,
            HasMergedContent = false,
            StockDatSourceKind = sourceKind,
            MergedCacheDirectory = mergedCacheDir,
        };
    }

    public static BridgeResponse RebuildCache(BridgeRequest request) => RunCacheOperation(request, RebuildCacheCore);

    private static BridgeResponse RebuildCacheCore(BridgeRequest request)
    {
        var (clientDir, modsDir, mergedCacheDir, stockDir, sourceKind) = ResolveDirectories(request);
        List<DiscoveredClientMod> activeMods = DiscoverEnabledMods(modsDir, request.EnabledModIds, request.IncludeStandaloneMods);
        bool hasContent = activeMods.Any(m => m.HasMergedContent);
        if (!hasContent)
        {
            return CleanCache(request);
        }

        var datPatches = new List<DatPatchDocument>();
        var spritePatches = new List<ModSpriteSheetPatch>();
        var textPatches = new List<TextAssetPatchDocument>();
        var warnings = new List<string>();

        foreach (DiscoveredClientMod mod in activeMods)
        {
            if (mod.ConsolidateModPatches() is { } patch) datPatches.Add(patch);
            spritePatches.AddRange(mod.SpritePatches);
            textPatches.AddRange(mod.TextPatches);
        }

        var animations = activeMods.SelectMany(m => m.Animations).ToList();
        var conflicts = DualModPackageValidator.DetectDatPatchConflicts(datPatches).ToList();
        conflicts.AddRange(DualModPackageValidator.DetectAnimationConflicts(animations));
        if (conflicts.Count > 0)
        {
            return new BridgeResponse
            {
                Ok = false,
                Error = string.Join("; ", conflicts.Select(c => c.Message)),
                Conflicts = conflicts.Select(ToBridgeConflict).ToArray(),
                HasMergedContent = true,
                StockDatSourceKind = sourceKind,
                MergedCacheDirectory = mergedCacheDir,
            };
        }

        if (animations.Count > 0 && stockDir is null)
            return new BridgeResponse { Ok = false, Error = "Animation patches require a stock client or extracted files.", HasMergedContent = true };

        if (activeMods.Any(m => m.DatPatches.Count > 0) && stockDir is null)
        {
            return new BridgeResponse
            {
                Ok = false,
                Error = "Enabled mods declare datPatches, but no stock PoE 3.29 client archive (Content.ggpk, Bundles2/_.index.bin, or Data/*.datc64) was found.",
                HasMergedContent = true,
                StockDatSourceKind = sourceKind,
                MergedCacheDirectory = mergedCacheDir,
            };
        }

        Directory.CreateDirectory(modsDir);
        string stagingDir = Path.Combine(modsDir, $".staging-merged-cache-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDir);

        try
        {
            var includedOverlayMods = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            var extraOverlays = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

            using DirectoryDat64Source? dirSource = stockDir is not null ? new DirectoryDat64Source(stockDir) : null;

            if (spritePatches.Count > 0)
            {
                byte[]? stockUiImages = dirSource?.ReadStockAsset(SpriteSheetMerger.UiImagesVirtualPath);
                if (stockUiImages is not null)
                {
                    SpriteSheetMergeResult spriteResult = SpriteSheetMerger.Merge(stockUiImages, spritePatches, allowOverrideStock: false);
                    foreach (ModSpriteSheetPatch sp in spritePatches) includedOverlayMods.Add(sp.ModId);
                    extraOverlays[SpriteSheetMerger.UiImagesVirtualPath] = spriteResult.EncodedBytes;
                }
                else
                {
                    warnings.Add($"Skipped spritePatches merge: stock '{SpriteSheetMerger.UiImagesVirtualPath}' not found.");
                }
            }

            if (textPatches.Count > 0)
            {
                foreach (var group in textPatches.GroupBy(t => DualModPackageValidator.NormalizeVirtualPath(t.TargetPath), StringComparer.OrdinalIgnoreCase))
                {
                    if (!DualModPackageValidator.IsSafeRelativeVirtualPath(group.Key))
                    {
                        warnings.Add($"Skipped unsafe textPatch target path '{group.Key}'.");
                        continue;
                    }

                    byte[]? stockBytes = dirSource?.ReadStockAsset(group.Key);
                    if (stockBytes is null)
                    {
                        warnings.Add($"Skipped textPatch for '{group.Key}': stock file not found.");
                        continue;
                    }

                    TextAssetPatchResult txtRes = TextAssetPatcher.Apply(group.Key, stockBytes, group.ToList());
                    foreach (TextAssetPatchDocument doc in group) includedOverlayMods.Add(doc.ModId);
                    extraOverlays[txtRes.VirtualPath] = txtRes.EncodedBytes;
                }
            }

            if (animations.Count > 0)
            {
                foreach (var pair in AnimationPatchMerger.Merge(dirSource!, animations))
                    if (!extraOverlays.TryAdd(pair.Key, pair.Value))
                        throw new InvalidDataException($"Conflicting animation overlay '{pair.Key}'.");
                foreach (var input in animations) includedOverlayMods.Add(input.Document.ModId);
            }

            if (datPatches.Count == 0 && extraOverlays.Count == 0)
            {
                return CleanCache(request);
            }

            var options = new MergeOptions
            {
                AdditionalOverlays = extraOverlays,
                OverlayMods = includedOverlayMods.ToArray(),
            };

            IDat64Source mergeSource = (IDat64Source?)dirSource ?? new InMemoryDat64Source(new Dictionary<string, byte[]>());
            DatPatchMergeResult result = DatPatchMerger.Merge(
                mergeSource,
                datPatches,
                outputDirectory: stagingDir,
                options: options);

            warnings.AddRange(result.Warnings);

            string fingerprint = ComputeInputFingerprint(activeMods, clientDir, stockDir);
            File.WriteAllText(
                Path.Combine(stagingDir, MergeFingerprintFileName),
                JsonSerializer.Serialize(new { schemaVersion = 1, fingerprint, digest = result.RowMap.Digest, gameplayDigest = result.RowMap.GameplayDigest }, JsonOptions));

            SwapDirectoryAtomically(stagingDir, mergedCacheDir);

            if (!string.IsNullOrWhiteSpace(request.ServerExportDirectory))
            {
                ExportServerBundle(mergedCacheDir, Path.GetFullPath(request.ServerExportDirectory));
            }

            return new BridgeResponse
            {
                Ok = true,
                Rebuilt = true,
                IsCurrent = true,
                MergedCachePresent = true,
                HasMergedContent = true,
                StockDatSourceKind = sourceKind,
                MergedCacheDirectory = mergedCacheDir,
                ContentRowMapDigest = result.RowMap.Digest,
                GameplayDigest = result.RowMap.GameplayDigest,
                CosmeticDigest = result.RowMap.CosmeticDigest,
                AreaRowsDigest = result.RowMap.AreaRowsDigest,
                IncludedMods = result.RowMap.Mods.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
                MergedTables = result.MergedTables.Keys.Order(StringComparer.Ordinal).ToArray(),
                GeneratedOverlays = result.GeneratedOverlays.Keys.Order(StringComparer.Ordinal).ToArray(),
                Warnings = warnings,
            };
        }
        finally
        {
            TryDeleteDirectoryQuietly(stagingDir);
        }
    }

    public static BridgeResponse ValidatePackage(BridgeRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.PackageDirectory))
        {
            return new BridgeResponse { Ok = false, Error = "validate-package requires packageDirectory." };
        }

        string pkgDir = Path.GetFullPath(request.PackageDirectory);
        ValidationReport validation = DualModPackageValidator.ValidatePackageDirectory(pkgDir);

        var conflicts = new List<CrossModConflict>();
        string manifestPath = Path.Combine(pkgDir, "mod.json");
        if (File.Exists(manifestPath) &&
            (!string.IsNullOrWhiteSpace(request.RootDirectory) ||
             !string.IsNullOrWhiteSpace(request.ClientDirectory) ||
             !string.IsNullOrWhiteSpace(request.ModsDirectory)))
        {
            try
            {
                DualModManifest candidateManifest = DualModManifest.LoadFromFile(manifestPath);
                var (_, modsDir, _, _, _) = ResolveDirectories(request);
                var allManifests = new List<DualModManifest> { candidateManifest };
                string payloadDir = DualModManifest.ResolveNormalizedPayloadDir(candidateManifest.NativeClient);
                var animationInputs = DualModPackageValidator.LoadAnimations(Path.Combine(pkgDir, payloadDir), candidateManifest);
                var allPatches = new List<DatPatchDocument>();

                if (candidateManifest.NativeClient is not null)
                {
                    var candidatePatches = new List<DatPatchDocument>();
                    foreach (string rel in candidateManifest.NativeClient.DatPatches)
                    {
                        string? full = ResolveModFile(pkgDir, rel, payloadDir);
                        if (full is not null)
                        {
                            candidatePatches.Add(DatPatchDocument.LoadFromFile(full));
                        }
                    }
                    if (WaypointModInstaller.ConsolidateModDatPatches(candidateManifest.Id, candidateManifest.Depends,
                            candidatePatches, candidateManifest.NativeClient.ActionAliases) is { } candidate)
                        allPatches.Add(candidate);
                }

                foreach (DiscoveredClientMod existing in DiscoverEnabledMods(modsDir, request.EnabledModIds, request.IncludeStandaloneMods))
                {
                    if (string.Equals(existing.ModId, candidateManifest.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    string existingManifestPath = Path.Combine(existing.DirectoryPath, "mod.json");
                    if (File.Exists(existingManifestPath))
                    {
                        allManifests.Add(DualModManifest.LoadFromFile(existingManifestPath));
                    }
                    animationInputs.AddRange(existing.Animations);
                    if (existing.ConsolidateModPatches() is { } patch) allPatches.Add(patch);
                }

                conflicts.AddRange(DualModPackageValidator.DetectAnimationConflicts(animationInputs));
                // All alias sources are combined below, including mods without DAT files.
                conflicts.AddRange(DualModPackageValidator.DetectConflicts(allManifests).Where(c => c.Code != "CNF014"));
                if (allPatches.Count > 1)
                {
                    conflicts.AddRange(DualModPackageValidator.DetectDatPatchConflicts(allPatches));
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException
                or ArgumentException or InvalidOperationException or NotSupportedException or OverflowException)
            {
                if (validation.IsValid)
                    validation = new ValidationReport([.. validation.Diagnostics, new(DiagnosticSeverity.Error, "ANI001", ex.Message)]);
            }
        }

        bool ok = validation.IsValid && conflicts.Count == 0;
        var errorMessages = validation.Errors.Select(e => e.Message).Concat(conflicts.Select(c => c.Message)).ToArray();
        return new BridgeResponse
        {
            Ok = ok,
            Error = ok ? null : string.Join("; ", errorMessages),
            Diagnostics = validation.Diagnostics.Select(d => new BridgeDiagnostic(d.Severity.ToString(), d.Code, d.Message, d.FilePath)).ToArray(),
            Conflicts = conflicts.Select(ToBridgeConflict).ToArray(),
        };
    }

    private static BridgeConflict ToBridgeConflict(CrossModConflict c) =>
        new(c.Code, c.Kind, c.ModA, c.ModB, c.Resource, c.Message);

    private sealed record DiscoveredClientMod(
        string ModId,
        string DirectoryPath,
        IReadOnlyList<string> Depends,
        IReadOnlyList<DatPatchDocument> DatPatches,
        IReadOnlyList<ActionAliasDeclaration> ActionAliases,
        IReadOnlyList<ModSpriteSheetPatch> SpritePatches,
        IReadOnlyList<TextAssetPatchDocument> TextPatches,
        IReadOnlyList<AnimationPatchInput> Animations,
        IReadOnlyList<string> FingerprintedFiles)
    {
        public bool HasMergedContent => DatPatches.Count > 0 || ActionAliases.Count > 0 ||
            SpritePatches.Count > 0 || TextPatches.Count > 0 || Animations.Count > 0;

        public DatPatchDocument? ConsolidateModPatches() =>
            WaypointModInstaller.ConsolidateModDatPatches(ModId, Depends, DatPatches, ActionAliases);
    }

    private static (string ClientDir, string ModsDir, string MergedCacheDir, string? StockDir, string SourceKind) ResolveDirectories(BridgeRequest request)
    {
        string clientDir;
        string modsDir;
        if (!string.IsNullOrWhiteSpace(request.ClientDirectory))
        {
            clientDir = NormalizeDirPath(request.ClientDirectory);
            modsDir = !string.IsNullOrWhiteSpace(request.ModsDirectory)
                ? NormalizeDirPath(request.ModsDirectory)
                : Path.Combine(clientDir, "Mods");
        }
        else if (!string.IsNullOrWhiteSpace(request.RootDirectory))
        {
            string root = NormalizeDirPath(request.RootDirectory);
            clientDir = Path.Combine(root, "Client");
            modsDir = !string.IsNullOrWhiteSpace(request.ModsDirectory)
                ? NormalizeDirPath(request.ModsDirectory)
                : WaypointModInstaller.GetClientModsRoot(root);
        }
        else if (!string.IsNullOrWhiteSpace(request.ModsDirectory))
        {
            modsDir = NormalizeDirPath(request.ModsDirectory);
            clientDir = Directory.GetParent(modsDir)?.FullName ?? modsDir;
        }
        else
        {
            throw new InvalidDataException("LeceCacheBridge requires rootDirectory, clientDirectory, or modsDirectory.");
        }

        string mergedCacheDir = Path.Combine(modsDir, WaypointModInstaller.MergedCacheDirectoryName);
        string? explicitStock = !string.IsNullOrWhiteSpace(request.StockClientDirectory)
            ? NormalizeDirPath(request.StockClientDirectory)
            : null;
        string? stockDir = DetectStockDirectory(explicitStock) ?? DetectStockDirectory(clientDir);
        string sourceKind = DetectStockSourceKind(stockDir);
        return (clientDir, modsDir, mergedCacheDir, stockDir, sourceKind);
    }

    private static string? DetectStockDirectory(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate) || !Directory.Exists(candidate)) return null;
        if (File.Exists(Path.Combine(candidate, "Content.ggpk")) ||
            File.Exists(Path.Combine(candidate, "Bundles2", "_.index.bin")) ||
            HasLooseDatFiles(Path.Combine(candidate, "Data")) ||
            HasLooseDatFiles(candidate) || HasLooseRigs(candidate))
        {
            return candidate;
        }
        return null;
    }

    private static string DetectStockSourceKind(string? stockDir)
    {
        if (stockDir is null) return "none";
        if (HasLooseDatFiles(Path.Combine(stockDir, "Data")) || HasLooseDatFiles(stockDir)) return "loose";
        if (File.Exists(Path.Combine(stockDir, "Content.ggpk"))) return "ggpk";
        if (File.Exists(Path.Combine(stockDir, "Bundles2", "_.index.bin"))) return "bundles2";
        return HasLooseRigs(stockDir) ? "loose" : "none";
    }

    internal static bool HasLooseRigs(string dir) => Directory.Exists(Path.Combine(dir, "Art", "Models", "Characters")) ||
        Directory.Exists(Path.Combine(dir, "art", "models", "characters"));

    private static bool HasLooseDatFiles(string dir) =>
        Directory.Exists(dir) && Directory.EnumerateFiles(dir, "*.datc64", SearchOption.TopDirectoryOnly).Any();

    private static List<DiscoveredClientMod> DiscoverEnabledMods(
        string modsDir,
        IReadOnlyList<string>? explicitEnabledIds,
        bool includeStandaloneMods)
    {
        if (!Directory.Exists(modsDir)) return [];

        HashSet<string>? explicitEnabled = explicitEnabledIds is not null
            ? new HashSet<string>(explicitEnabledIds, StringComparer.OrdinalIgnoreCase)
            : null;
        Dictionary<string, bool>? stateEnabled = ReadClientModState(modsDir);

        var discovered = new Dictionary<string, DiscoveredClientMod>(StringComparer.OrdinalIgnoreCase);
        foreach (string modDir in Directory.EnumerateDirectories(modsDir).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            string folderName = Path.GetFileName(modDir);
            if (folderName.StartsWith('.')) continue;

            string manifestPath = Path.Combine(modDir, "mod.json");
            if (!File.Exists(manifestPath)) continue;

            DualModManifest manifest;
            try
            {
                manifest = DualModManifest.LoadFromFile(manifestPath);
            }
            catch
            {
                continue;
            }

            if (manifest.NativeClient is null) continue;
            if (!includeStandaloneMods && explicitEnabled is null && stateEnabled is not null && !stateEnabled.ContainsKey(manifest.Id)) continue;
            if (explicitEnabled is not null)
            {
                if (!explicitEnabled.Contains(manifest.Id)) continue;
            }
            else if (stateEnabled is not null && stateEnabled.TryGetValue(manifest.Id, out bool isEnabled))
            {
                if (!isEnabled) continue;
            }
            else if (!manifest.Enabled)
            {
                continue;
            }

            if (explicitEnabled is null &&
                Directory.Exists(Path.Combine(modDir, "files.off")) &&
                !Directory.Exists(Path.Combine(modDir, "files")))
            {
                continue;
            }

            var datDocs = new List<DatPatchDocument>();
            var spriteList = new List<ModSpriteSheetPatch>();
            var textList = new List<TextAssetPatchDocument>();
            var files = new List<string> { manifestPath };
            string payloadDir = DualModManifest.ResolveNormalizedPayloadDir(manifest.NativeClient);

            foreach (string rel in manifest.NativeClient.DatPatches)
            {
                string full = ResolveModFile(modDir, rel, payloadDir)
                    ?? throw new FileNotFoundException($"Enabled mod '{manifest.Id}' declares missing datPatch '{rel}'.");
                datDocs.Add(DatPatchDocument.LoadFromFile(full));
                files.Add(full);
            }

            if (manifest.NativeClient.SpritePatches.Count > 0)
            {
                spriteList.Add(new ModSpriteSheetPatch(
                    manifest.Id,
                    manifest.NativeClient.SpritePatches.Select(d => new SpriteSheetEntry(d.Name, d.Texture, d.X1, d.Y1, d.X2, d.Y2)).ToArray()));
            }

            foreach (string rel in manifest.NativeClient.TextPatches)
            {
                string full = ResolveModFile(modDir, rel, payloadDir)
                    ?? throw new FileNotFoundException($"Enabled mod '{manifest.Id}' declares missing textPatch '{rel}'.");
                textList.Add(TextAssetPatchDocument.LoadFromFile(full));
                files.Add(full);
            }

            string installed = Path.Combine(modDir, "files");
            string payload = Directory.Exists(installed) ? installed :
                Path.Combine(modDir, payloadDir);
            var animations = DualModPackageValidator.LoadAnimations(payload, manifest, files);
            discovered[manifest.Id] = new DiscoveredClientMod(manifest.Id, modDir, manifest.Depends, datDocs,
                manifest.NativeClient.ActionAliases ?? [], spriteList, textList, animations, files);
        }

        return discovered.Values.OrderBy(m => m.ModId, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string? ResolveModFile(string modDir, string relativePath, string payloadDir)
    {
        string norm = DualModPackageValidator.NormalizeVirtualPath(relativePath);
        if (!DualModPackageValidator.IsSafeRelativeVirtualPath(norm)) return null;

        string fullRoot = Path.GetFullPath(modDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        string relExact = norm.Replace('/', Path.DirectorySeparatorChar);
        string relLower = norm.ToLowerInvariant().Replace('/', Path.DirectorySeparatorChar);

        string[] candidateBases = [Path.Combine(modDir, "files"), modDir, Path.Combine(modDir, payloadDir), Path.Combine(modDir, "client")];

        StringComparison pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (string baseDir in candidateBases)
        {
            foreach (string rel in new[] { relExact, relLower })
            {
                string candidate = Path.GetFullPath(Path.Combine(baseDir, rel));
                if (candidate.StartsWith(fullRoot, pathComparison) && File.Exists(candidate) &&
                    (File.GetAttributes(candidate) & FileAttributes.ReparsePoint) == 0)
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static Dictionary<string, bool>? ReadClientModState(string modsDir)
    {
        string path = Path.Combine(modsDir, ClientModStateFileName);
        if (!File.Exists(path)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            var map = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            if (doc.RootElement.TryGetProperty("mods", out var mods) && mods.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in mods.EnumerateObject())
                {
                    if (prop.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        map[prop.Name] = prop.Value.GetBoolean();
                    else if (prop.Value.ValueKind == JsonValueKind.Object &&
                             prop.Value.TryGetProperty("enabled", out var en) &&
                             en.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        map[prop.Name] = en.GetBoolean();
                }
            }
            else if (doc.RootElement.TryGetProperty("enabled", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in list.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } id)
                        map[id] = true;
            }
            else
            {
                // Waypoint writes flat {"mod-id": true/false} dictionaries into .client-mod-state.json.
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        map[prop.Name] = prop.Value.GetBoolean();
                }
            }
            return map.Count > 0 ? map : null;
        }
        catch
        {
            return null;
        }
    }

    private static string ComputeInputFingerprint(IReadOnlyList<DiscoveredClientMod> mods, string clientDir, string? stockDir)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Feed(string s) => hash.AppendData(Encoding.UTF8.GetBytes(s + "\n"));
        Feed($"schema:{Dat64SchemaRegistry.LoadDefault329().ComputeFingerprint()}");
        Feed($"merger:{typeof(DatPatchMerger).Assembly.ManifestModule.ModuleVersionId}");
        Feed($"stock:{DetectStockSourceKind(stockDir)}");
        void FeedStockFile(string path)
        {
            var file = new FileInfo(path);
            if (file.Exists)
                Feed($"stock-file:{Path.GetRelativePath(clientDir, path)}:{file.Length}:{file.LastWriteTimeUtc.Ticks}");
        }

        FeedStockFile(Path.Combine(clientDir, "Game.exe"));
        if (stockDir is not null)
        {
            if (stockDir != clientDir) FeedStockFile(Path.Combine(stockDir, "Game.exe"));
            FeedStockFile(Path.Combine(stockDir, "Bundles2", "_.index.bin"));
            FeedStockFile(Path.Combine(stockDir, "Content.ggpk"));
            var rigs = mods.SelectMany(m => m.Animations).SelectMany(a => a.Document.Rigs.Keys)
                .SelectMany(CharacterRigCatalog.Expand).Distinct().OrderBy(r => r.AoPath, StringComparer.Ordinal);
            using var source = new DirectoryDat64Source(stockDir);
            foreach (var rig in rigs)
                foreach (var path in new[] { rig.AstPath, rig.AmdPath, rig.ActPath, rig.ControllerPath })
                    if (source.FindLooseAsset(path) is { } file) FeedStockFile(file);
            foreach (string dir in new[] { stockDir, Path.Combine(stockDir, "Data") })
            {
                if (!Directory.Exists(dir)) continue;
                foreach (string path in Directory.EnumerateFiles(dir, "*.datc64").Order(StringComparer.Ordinal))
                    FeedStockFile(path);
            }
        }
        foreach (DiscoveredClientMod mod in mods)
        {
            Feed($"mod:{mod.ModId}");
            foreach (string file in mod.FingerprintedFiles.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                string rel = Path.GetRelativePath(mod.DirectoryPath, file).Replace('\\', '/');
                Feed($"file:{rel}:{Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file)))}");
            }
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static string? ReadSavedFingerprint(string mergedCacheDir)
    {
        string path = Path.Combine(mergedCacheDir, MergeFingerprintFileName);
        if (!File.Exists(path)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.TryGetProperty("fingerprint", out var fp) && fp.ValueKind == JsonValueKind.String
                ? fp.GetString()
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static string NormalizeDirPath(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool AllDeclaredOutputsValid(string mergedCacheDir, ContentRowMap rowMap)
    {
        string normalizedRoot = NormalizeDirPath(mergedCacheDir);
        string rootPrefix = normalizedRoot + Path.DirectorySeparatorChar;
        StringComparison pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        string? ResolveCacheFile(string relativeVirtualPath)
        {
            string norm = DualModPackageValidator.NormalizeVirtualPath(relativeVirtualPath);
            if (!DualModPackageValidator.IsSafeRelativeVirtualPath(norm)) return null;
            string full = Path.GetFullPath(Path.Combine(normalizedRoot, norm.Replace('/', Path.DirectorySeparatorChar)));
            return full.StartsWith(rootPrefix, pathComparison) && File.Exists(full) && DualModPackageValidator.IsPhysicalPath(full)
                ? full
                : null;
        }

        foreach (var (tableName, table) in rowMap.Tables)
        {
            if (ResolveCacheFile(table.RelativePath ?? $"Data/{tableName}.datc64") is not { } path) return false;
            if (!string.IsNullOrEmpty(table.TableSha256) &&
                !table.TableSha256.Equals(DualModPackageValidator.ComputeFileSha256(path), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        foreach (var overlay in rowMap.GeneratedOverlays)
        {
            if (ResolveCacheFile(overlay.VirtualPath) is not { } path ||
                !overlay.Sha256.Equals(DualModPackageValidator.ComputeFileSha256(path), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        return true;
    }

    private static void ExportServerBundle(string mergedCacheDir, string serverExportDir)
    {
        string targetDir = NormalizeDirPath(serverExportDir);
        string staging = $"{targetDir}.staging-{Guid.NewGuid():N}";
        Directory.CreateDirectory(staging);
        try
        {
            foreach (string file in Directory.EnumerateFiles(mergedCacheDir, "*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(mergedCacheDir, file);
                if (rel.Equals(MergeFingerprintFileName, StringComparison.OrdinalIgnoreCase)) continue;
                string dest = Path.Combine(staging, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(file, dest, overwrite: true);
            }
            SwapDirectoryAtomically(staging, targetDir);
        }
        finally
        {
            TryDeleteDirectoryQuietly(staging);
        }
    }

    private static void SwapDirectoryAtomically(string stagingDir, string targetDir)
    {
        stagingDir = NormalizeDirPath(stagingDir);
        targetDir = NormalizeDirPath(targetDir);
        string? backupDir = null;
        if (Directory.Exists(targetDir))
        {
            backupDir = $"{targetDir}.prev-{Guid.NewGuid():N}";
            Directory.Move(targetDir, backupDir);
        }

        try
        {
            Directory.Move(stagingDir, targetDir);
        }
        catch
        {
            if (backupDir is not null && Directory.Exists(backupDir) && !Directory.Exists(targetDir))
            {
                Directory.Move(backupDir, targetDir);
            }
            throw;
        }

        if (backupDir is not null)
        {
            TryDeleteDirectoryQuietly(backupDir);
        }
    }

    private static void TryDeleteDirectoryQuietly(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // Best-effort cleanup of temp/backup directories.
        }
    }
}
