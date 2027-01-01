using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LocalExile.Client.AssetPipeline.Animation;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Text;
using LocalExile.Client.AssetPipeline.Vfx;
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
    private const string OfflineNodeMarkerFileName = ".offline-node-dat";

    /// <summary>Returns <see langword="true"/> when <paramref name="directory"/> contains a supported stock PoE 3.29 source.</summary>
    public static bool HasStockSource(string? directory) => DetectStockDirectory(directory) is not null;

    /// <summary>Returns <see langword="true"/> when <paramref name="mergedCacheDir"/> was created by <see cref="LeceCacheBridge"/>.</summary>
    public static bool IsBridgeOwnedCache(string mergedCacheDir) =>
        !string.IsNullOrWhiteSpace(mergedCacheDir) && File.Exists(Path.Combine(mergedCacheDir, MergeFingerprintFileName));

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
        public string? PreferredPrimaryLocale { get; init; }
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
        try
        {
            return request.Action.Trim().ToLowerInvariant() switch
            {
                "rebuild-cache" => RebuildCache(request),
                "check-cache" => CheckCache(request),
                "clean-cache" => CleanCache(request),
                "validate-package" => ValidatePackage(request),
                _ => new BridgeResponse { Ok = false, Error = $"Unknown LeceCacheBridge action '{request.Action}'." },
            };
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or JsonException or UnauthorizedAccessException or ArgumentException)
        {
            return new BridgeResponse { Ok = false, Error = ex.Message };
        }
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
        // A read-only or current cache needs no lock; only serialize once a change may be required.
        BridgeResponse status = CheckCache(checkReq);
        if (!status.Ok) return status;
        if (status.IsCurrent)
        {
            return null;
        }

        FileStream deploymentLock;
        try
        {
            deploymentLock = OpenDeploymentLock(checkReq);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            return new BridgeResponse { Ok = false, IsCurrent = false, Error = ex.Message };
        }

        using var deploymentLockScope = deploymentLock;
        status = CheckCache(checkReq);
        if (!status.Ok) return status;
        if (status.IsCurrent)
        {
            return null;
        }

        if (!status.HasMergedContent)
        {
            // Preserve manually built .merged-cache/ directories (e.g. `nativemods merge`) that lack a bridge fingerprint.
            if (!status.MergedCachePresent || string.IsNullOrWhiteSpace(status.MergedCacheDirectory) ||
                !IsBridgeOwnedCache(status.MergedCacheDirectory))
            {
                return null;
            }
            // If unreadable manifests left zero active merged mods, preserve the directory on disk without mounting it as current.
            if (status.Warnings.Count > 0)
            {
                return status with { Ok = false, Error = string.Join("; ", status.Warnings) };
            }
            return RunCacheOperation(checkReq, CleanCacheCore);
        }

        if (string.Equals(status.StockDatSourceKind, "none", StringComparison.OrdinalIgnoreCase))
        {
            return status;
        }

        return RunCacheOperation(checkReq, RebuildCacheCore);
    }

    private static BridgeResponse RunCacheOperation(BridgeRequest request, Func<BridgeRequest, BridgeResponse> operation, bool write = false)
    {
        try
        {
            using var deploymentLock = write ? OpenDeploymentLock(request) : null;
            return operation(request);
        }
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
        var warnings = new List<string>();
        List<DiscoveredClientMod> activeMods = DiscoverEnabledMods(modsDir, request.EnabledModIds, request.IncludeStandaloneMods, manifestWarnings: warnings);
        bool hasContent = activeMods.Any(m => m.HasMergedContent);
        bool hasOfflineMarker = Directory.Exists(mergedCacheDir) && File.Exists(Path.Combine(mergedCacheDir, OfflineNodeMarkerFileName));
        bool cachePresent = Directory.Exists(mergedCacheDir) && File.Exists(Path.Combine(mergedCacheDir, ContentRowMapFileName));
        string? primaryLocale = ResolvePrimaryLocale(request.PreferredPrimaryLocale);
        string fingerprint = ComputeInputFingerprint(activeMods, stockDir, clientDir, primaryLocale);

        var (savedFingerprint, savedDigest, savedOutputs) = ReadSavedFingerprint(mergedCacheDir);
        bool isCurrent = !hasOfflineMarker && (hasContent
            ? cachePresent && string.Equals(savedFingerprint, fingerprint, StringComparison.Ordinal)
            : !cachePresent);

        ContentRowMap? rowMap = null;
        if (cachePresent)
        {
            try
            {
                rowMap = ContentRowMap.Parse(File.ReadAllText(Path.Combine(mergedCacheDir, ContentRowMapFileName)));
                if (rowMap.SchemaVersion != ContentRowMap.CurrentSchemaVersion || string.IsNullOrWhiteSpace(rowMap.Digest))
                {
                    isCurrent = false;
                }
                else if (isCurrent)
                {
                    bool hasRequiredAnimationContacts = !activeMods.Any(m => m.Animations.Count > 0) ||
                        rowMap.GeneratedOverlays.Any(o => o.VirtualPath.Equals(
                            AnimationContactsExporter.FileName, StringComparison.OrdinalIgnoreCase));
                    bool hasRequiredUiFonts = !activeMods.Any(m => m.UiFonts.Count > 0) ||
                        rowMap.GeneratedOverlays.Any(o => o.VirtualPath.Equals(
                            UiFontSettingsPatcher.UiSettingsVirtualPath, StringComparison.OrdinalIgnoreCase));
                    bool hasRequiredShaderNodes = activeMods
                        .SelectMany(m => m.ShaderNodes)
                        .Select(s => ShaderNodeMerger.NormalizeTargetPath(s.TargetPath))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .All(target => rowMap.GeneratedOverlays.Any(o =>
                            o.VirtualPath.Equals(target, StringComparison.OrdinalIgnoreCase)));
                    isCurrent = hasRequiredAnimationContacts &&
                        hasRequiredUiFonts &&
                        hasRequiredShaderNodes &&
                        string.Equals(savedDigest, rowMap.Digest, StringComparison.OrdinalIgnoreCase) &&
                        AllDeclaredOutputsIntact(mergedCacheDir, rowMap, savedOutputs);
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
            Warnings = warnings,
        };
    }

    public static BridgeResponse CleanCache(BridgeRequest request) => RunCacheOperation(request, CleanCacheCore, write: true);

    private static BridgeResponse CleanCacheCore(BridgeRequest request)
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

    public static BridgeResponse RebuildCache(BridgeRequest request) => RunCacheOperation(request, RebuildCacheCore, write: true);

    private static BridgeResponse RebuildCacheCore(BridgeRequest request)
    {
        var (clientDir, modsDir, mergedCacheDir, stockDir, sourceKind) = ResolveDirectories(request);
        var warnings = new List<string>();
        List<DiscoveredClientMod> activeMods = DiscoverEnabledMods(modsDir, request.EnabledModIds, request.IncludeStandaloneMods, manifestWarnings: warnings);
        bool hasContent = activeMods.Any(m => m.HasMergedContent);
        if (!hasContent)
        {
            if (warnings.Count > 0)
            {
                return new BridgeResponse
                {
                    Ok = false,
                    Error = string.Join("; ", warnings),
                    MergedCachePresent = Directory.Exists(mergedCacheDir) && File.Exists(Path.Combine(mergedCacheDir, ContentRowMapFileName)),
                    StockDatSourceKind = sourceKind,
                    MergedCacheDirectory = mergedCacheDir,
                    Warnings = warnings,
                };
            }
            return CleanCacheCore(request);
        }

        string? validatedExportDir = null;
        if (!string.IsNullOrWhiteSpace(request.ServerExportDirectory))
        {
            validatedExportDir = ValidateServerExportTarget(request.ServerExportDirectory, clientDir, modsDir, mergedCacheDir);
        }

        var datPatches = new List<DatPatchDocument>();
        var spritePatches = new List<ModSpriteSheetPatch>();
        var textPatches = new List<TextAssetPatchDocument>();
        var uiFonts = new List<UiFontSettingsEntry>();
        var shaderNodes = new List<ShaderNodeSnippet>();

        foreach (DiscoveredClientMod mod in activeMods)
        {
            if (mod.ConsolidateModPatches() is { } patch) datPatches.Add(patch);
            spritePatches.AddRange(mod.SpritePatches);
            textPatches.AddRange(mod.TextPatches);
            uiFonts.AddRange(mod.UiFonts);
            shaderNodes.AddRange(mod.ShaderNodes);
        }

        var animations = activeMods.SelectMany(m => m.Animations).ToList();
        var conflicts = DualModPackageValidator.DetectDatPatchConflicts(datPatches).ToList();
        conflicts.AddRange(DualModPackageValidator.DetectAnimationConflicts(animations));
        if (uiFonts.Count > 0)
        {
            conflicts.AddRange(DualModPackageValidator.DetectConflicts(activeMods.Select(m => m.Manifest)).Where(c =>
                c.Code == "CNF012" ||
                (c.Code == "CNF002" &&
                 DualModPackageValidator.NormalizeVirtualPath(c.Resource)
                     .Equals(UiFontSettingsPatcher.UiSettingsVirtualPath, StringComparison.OrdinalIgnoreCase))));
        }
        if (shaderNodes.Count > 0)
        {
            conflicts.AddRange(DualModPackageValidator.DetectShaderNodeConflicts(shaderNodes));
        }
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

        if (uiFonts.Count > 0 &&
            textPatches.Any(t => DualModPackageValidator.NormalizeVirtualPath(t.TargetPath)
                .Equals(UiFontSettingsPatcher.UiSettingsVirtualPath, StringComparison.OrdinalIgnoreCase)))
        {
            return new BridgeResponse
            {
                Ok = false,
                Error = $"Cannot combine nativeClient.uiFonts with a nativeClient.textPatches document targeting '{UiFontSettingsPatcher.UiSettingsVirtualPath}'.",
                HasMergedContent = true,
                MergedCachePresent = Directory.Exists(mergedCacheDir) && File.Exists(Path.Combine(mergedCacheDir, ContentRowMapFileName)),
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

        string? primaryLocale = ResolvePrimaryLocale(request.PreferredPrimaryLocale);
        string inputFingerprint = ComputeInputFingerprint(activeMods, stockDir, clientDir, primaryLocale);
        string? assetRoot = stockDir ?? (Directory.Exists(clientDir) ? clientDir : null);

        Directory.CreateDirectory(modsDir);
        string stagingDir = Path.Combine(modsDir, $".staging-merged-cache-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDir);

        try
        {
            var includedOverlayMods = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            var extraOverlays = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

            using DirectoryDat64Source? dirSource = assetRoot is not null ? new DirectoryDat64Source(assetRoot) : null;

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

            if (uiFonts.Count > 0)
            {
                byte[]? baseUiSettings = null;
                if (TryFindDeclaredUiSettingsOverride(
                        activeMods, out string? uiSettingsOwner, out string? overridePath))
                {
                    baseUiSettings = ReadBoundedFileBytes(
                        overridePath!,
                        MaxUiSettingsOverrideBytes,
                        $"Mod '{uiSettingsOwner}' UISettings.xml override");
                    if (!string.IsNullOrEmpty(uiSettingsOwner))
                    {
                        includedOverlayMods.Add(uiSettingsOwner);
                    }
                }
                else
                {
                    baseUiSettings = dirSource?.ReadStockAsset(UiFontSettingsPatcher.UiSettingsVirtualPath);
                }

                if (baseUiSettings is null)
                {
                    return new BridgeResponse
                    {
                        Ok = false,
                        Error = "Cannot merge nativeClient.uiFonts into Metadata/UI/UISettings.xml: no stock client directory containing Metadata/UI/UISettings.xml was found.",
                        HasMergedContent = true,
                        MergedCachePresent = Directory.Exists(mergedCacheDir) && File.Exists(Path.Combine(mergedCacheDir, ContentRowMapFileName)),
                        StockDatSourceKind = sourceKind,
                        MergedCacheDirectory = mergedCacheDir,
                        Warnings = warnings,
                    };
                }

                UiFontSettingsMergeResult fontResult = UiFontSettingsPatcher.Merge(baseUiSettings, uiFonts);
                foreach (UiFontSettingsEntry entry in uiFonts) includedOverlayMods.Add(entry.ModId);
                extraOverlays[UiFontSettingsPatcher.UiSettingsVirtualPath] = fontResult.EncodedBytes;
            }

            if (animations.Count > 0)
            {
                foreach (var pair in AnimationPatchMerger.Merge(dirSource!, animations))
                    if (!extraOverlays.TryAdd(pair.Key, pair.Value))
                        throw new InvalidDataException($"Conflicting animation overlay '{pair.Key}'.");
                foreach (var input in animations) includedOverlayMods.Add(input.Document.ModId);
            }

            if (shaderNodes.Count > 0)
            {
                foreach (var group in shaderNodes.GroupBy(
                    s => ShaderNodeMerger.NormalizeTargetPath(s.TargetPath),
                    StringComparer.OrdinalIgnoreCase))
                {
                    if (!ShaderNodeMerger.IsValidTargetNodePath(group.Key))
                    {
                        throw new InvalidDataException($"Invalid shaderNodes target path '{group.Key}'.");
                    }

                    byte[]? stockBytes = dirSource?.ReadStockAsset(group.Key);
                    if (stockBytes is null)
                    {
                        return new BridgeResponse
                        {
                            Ok = false,
                            Error = $"Cannot merge nativeClient.shaderNodes into '{group.Key}': " +
                                $"no stock client directory containing '{group.Key}' was found.",
                            HasMergedContent = true,
                            MergedCachePresent = Directory.Exists(mergedCacheDir)
                                && File.Exists(Path.Combine(mergedCacheDir, ContentRowMapFileName)),
                            StockDatSourceKind = sourceKind,
                            MergedCacheDirectory = mergedCacheDir,
                            Warnings = warnings,
                        };
                    }

                    ShaderNodeMergeResult merged = ShaderNodeMerger.Merge(group.Key, stockBytes, group.ToList());
                    foreach (ShaderNodeSnippet snippet in group) includedOverlayMods.Add(snippet.ModId);
                    if (!extraOverlays.TryAdd(merged.TargetPath, merged.EncodedBytes))
                    {
                        throw new InvalidDataException($"Conflicting shaderNodes overlay '{merged.TargetPath}'.");
                    }
                }
            }

            if (datPatches.Count == 0 && extraOverlays.Count == 0)
            {
                string detail = warnings.Count > 0
                    ? string.Join("; ", warnings)
                    : "Enabled overlay mods produced no merged outputs.";
                return new BridgeResponse
                {
                    Ok = false,
                    Error = $"Merged cache rebuild failed without modifying the existing cache: {detail}",
                    HasMergedContent = true,
                    MergedCachePresent = Directory.Exists(mergedCacheDir) && File.Exists(Path.Combine(mergedCacheDir, ContentRowMapFileName)),
                    StockDatSourceKind = sourceKind,
                    MergedCacheDirectory = mergedCacheDir,
                    Warnings = warnings,
                };
            }

            var options = new MergeOptions
            {
                AdditionalOverlays = extraOverlays,
                OverlayMods = includedOverlayMods.ToArray(),
                PreferredPrimaryLocale = primaryLocale,
            };

            IDat64Source mergeSource = (IDat64Source?)dirSource ?? new InMemoryDat64Source(new Dictionary<string, byte[]>());
            DatPatchMergeResult result = DatPatchMerger.Merge(
                mergeSource,
                datPatches,
                outputDirectory: stagingDir,
                options: options);

            if (File.Exists(Path.Combine(stagingDir, OfflineNodeMarkerFileName)))
            {
                throw new InvalidOperationException("Refusing to publish offline-only node DAT output into runtime .merged-cache/.");
            }

            warnings.AddRange(result.Warnings);

            var outputStamps = CollectOutputStamps(stagingDir, result.RowMap);
            File.WriteAllText(
                Path.Combine(stagingDir, MergeFingerprintFileName),
                JsonSerializer.Serialize(new
                {
                    schemaVersion = 1,
                    fingerprint = inputFingerprint,
                    digest = result.RowMap.Digest,
                    gameplayDigest = result.RowMap.GameplayDigest,
                    outputs = outputStamps,
                }, JsonOptions));

            SwapDirectoryAtomically(stagingDir, mergedCacheDir);

            if (validatedExportDir is not null)
            {
                ExportServerBundle(mergedCacheDir, validatedExportDir);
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
        var extraDiagnostics = new List<BridgeDiagnostic>();
        var conflicts = new List<CrossModConflict>();
        var existingManifests = new List<DualModManifest>();
        var existingPatches = new List<DatPatchDocument>();
        var existingAnimations = new List<AnimationPatchInput>();
        var existingShaderNodes = new List<ShaderNodeSnippet>();
        DualModManifest? candidateManifest = null;
        DatPatchDocument? candidatePatch = null;
        List<AnimationPatchInput>? candidateAnimations = null;
        List<ShaderNodeSnippet>? candidateShaderNodes = null;
        string manifestPath = Path.Combine(pkgDir, "mod.json");
        bool hasContext = File.Exists(manifestPath) &&
            (!string.IsNullOrWhiteSpace(request.RootDirectory) ||
             !string.IsNullOrWhiteSpace(request.ClientDirectory) ||
             !string.IsNullOrWhiteSpace(request.ModsDirectory));

        if (hasContext)
        {
            try
            {
                candidateManifest = DualModManifest.LoadFromFile(manifestPath);
                if (candidateManifest.NativeClient is not null)
                {
                    string payloadDir = DualModManifest.ResolveNormalizedPayloadDir(candidateManifest.NativeClient);
                    string payloadFull = Path.Combine(pkgDir, payloadDir);
                    candidateAnimations = DualModPackageValidator.LoadAnimations(payloadFull, candidateManifest);
                    try
                    {
                        candidateShaderNodes = DualModPackageValidator.LoadShaderNodes(payloadFull, candidateManifest);
                    }
                    catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
                    {
                        extraDiagnostics.Add(new BridgeDiagnostic("Error", "SHD001", ex.Message, payloadDir));
                    }
                    var candidateDocs = new List<DatPatchDocument>();
                    foreach (string rel in candidateManifest.NativeClient.DatPatches)
                    {
                        string? full = ResolveModFile(pkgDir, rel, payloadDir);
                        if (full is not null)
                        {
                            candidateDocs.Add(DatPatchDocument.LoadFromFile(full));
                        }
                    }
                    candidatePatch = WaypointModInstaller.ConsolidateModDatPatches(
                        candidateManifest.Id,
                        candidateManifest.Depends,
                        candidateDocs,
                        candidateManifest.NativeClient.ActionAliases);
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException
                or ArgumentException or InvalidOperationException or NotSupportedException or OverflowException)
            {
                // Candidate manifest/patch/animation parse errors are already surfaced by ValidatePackageDirectory.
                candidateManifest = null;
                candidatePatch = null;
                candidateAnimations = null;
                candidateShaderNodes = null;
            }

            if (candidateManifest is not null)
            {
                var (_, modsDir, _, _, _) = ResolveDirectories(request);
                List<DiscoveredClientMod> existingMods = DiscoverEnabledMods(
                    modsDir,
                    request.EnabledModIds,
                    request.IncludeStandaloneMods,
                    onModError: (modPath, message) =>
                        extraDiagnostics.Add(new BridgeDiagnostic("Error", "LECE003", message, modPath)),
                    excludeModId: candidateManifest.Id);

                foreach (DiscoveredClientMod existing in existingMods)
                {
                    existingManifests.Add(existing.Manifest);
                    existingAnimations.AddRange(existing.Animations);
                    existingShaderNodes.AddRange(existing.ShaderNodes);
                    if (existing.ConsolidateModPatches() is { } consolidated)
                    {
                        existingPatches.Add(consolidated);
                    }
                }
            }
        }

        PackageValidationOptions? validationOptions = existingPatches.Count > 0
            ? new PackageValidationOptions { CompanionPatches = existingPatches }
            : null;
        ValidationReport validation = DualModPackageValidator.ValidatePackageDirectory(pkgDir, currentSdkVersion: null, options: validationOptions);

        if (candidateManifest is not null)
        {
            var allManifests = new List<DualModManifest> { candidateManifest };
            allManifests.AddRange(existingManifests);
            var allPatches = new List<DatPatchDocument>();
            if (candidatePatch is not null)
            {
                allPatches.Add(candidatePatch);
            }
            allPatches.AddRange(existingPatches);

            var allAnimations = new List<AnimationPatchInput>();
            if (candidateAnimations is not null)
            {
                allAnimations.AddRange(candidateAnimations);
            }
            allAnimations.AddRange(existingAnimations);
            if (allAnimations.Count > 0)
            {
                conflicts.AddRange(DualModPackageValidator.DetectAnimationConflicts(allAnimations));
            }

            // All alias sources are combined below, including mods without DAT files.
            conflicts.AddRange(DualModPackageValidator.DetectConflicts(allManifests).Where(c => c.Code != "CNF014"));

            var allShaderNodes = new List<ShaderNodeSnippet>();
            if (candidateShaderNodes is not null)
            {
                allShaderNodes.AddRange(candidateShaderNodes);
            }
            allShaderNodes.AddRange(existingShaderNodes);
            if (allShaderNodes.Count > 0)
            {
                foreach (CrossModConflict sc in DualModPackageValidator.DetectShaderNodeConflicts(allShaderNodes))
                {
                    if (!conflicts.Any(c => c.Code == sc.Code
                        && c.Kind == sc.Kind
                        && c.Resource.Equals(sc.Resource, StringComparison.OrdinalIgnoreCase)))
                    {
                        conflicts.Add(sc);
                    }
                }
            }

            if (allPatches.Count > 1)
            {
                conflicts.AddRange(DualModPackageValidator.DetectDatPatchConflicts(allPatches));
            }
        }

        var allDiagnostics = validation.Diagnostics
            .Select(d => new BridgeDiagnostic(d.Severity.ToString(), d.Code, d.Message, d.FilePath))
            .Concat(extraDiagnostics)
            .ToArray();
        bool hasExtraErrors = extraDiagnostics.Any(d => d.Severity.Equals("Error", StringComparison.OrdinalIgnoreCase));
        bool ok = validation.IsValid && !hasExtraErrors && conflicts.Count == 0;
        var errorMessages = validation.Errors.Select(e => e.Message)
            .Concat(extraDiagnostics.Where(d => d.Severity.Equals("Error", StringComparison.OrdinalIgnoreCase)).Select(d => d.Message))
            .Concat(conflicts.Select(c => c.Message))
            .ToArray();
        return new BridgeResponse
        {
            Ok = ok,
            Error = ok ? null : string.Join("; ", errorMessages),
            Diagnostics = allDiagnostics,
            Conflicts = conflicts.Select(ToBridgeConflict).ToArray(),
        };
    }

    private static BridgeConflict ToBridgeConflict(CrossModConflict c) =>
        new(c.Code, c.Kind, c.ModA, c.ModB, c.Resource, c.Message);

    private sealed record DiscoveredClientMod(
        string ModId,
        string DirectoryPath,
        DualModManifest Manifest,
        IReadOnlyList<string> Depends,
        IReadOnlyList<(string FilePath, DatPatchDocument Doc)> DatPatches,
        IReadOnlyList<ActionAliasDeclaration> ActionAliases,
        IReadOnlyList<ModSpriteSheetPatch> SpritePatches,
        IReadOnlyList<TextAssetPatchDocument> TextPatches,
        IReadOnlyList<UiFontSettingsEntry> UiFonts,
        IReadOnlyList<AnimationPatchInput> Animations,
        IReadOnlyList<ShaderNodeSnippet> ShaderNodes,
        IReadOnlyList<string> FingerprintedFiles)
    {
        public bool HasMergedContent => DatPatches.Count > 0 || ActionAliases.Count > 0 ||
            SpritePatches.Count > 0 || TextPatches.Count > 0 || UiFonts.Count > 0 || Animations.Count > 0 ||
            ShaderNodes.Count > 0;

        public DatPatchDocument? ConsolidateModPatches() =>
            WaypointModInstaller.ConsolidateModDatPatches(ModId, Depends, DatPatches.Select(p => p.Doc).ToArray(), ActionAliases);
    }

    private static (string ClientDir, string ModsDir, string MergedCacheDir, string? StockDir, string SourceKind) ResolveDirectories(BridgeRequest request)
    {
        var (clientDir, modsDir) = ResolveClientAndMods(request);
        string mergedCacheDir = Path.Combine(modsDir, WaypointModInstaller.MergedCacheDirectoryName);
        string? explicitStock = !string.IsNullOrWhiteSpace(request.StockClientDirectory)
            ? NormalizeDirPath(request.StockClientDirectory)
            : null;
        string? stockDir = DetectStockDirectory(explicitStock) ?? DetectStockDirectory(clientDir);
        string sourceKind = DetectStockSourceKind(stockDir);
        return (clientDir, modsDir, mergedCacheDir, stockDir, sourceKind);
    }

    private static FileStream OpenDeploymentLock(BridgeRequest request)
    {
        var (_, modsDir) = ResolveClientAndMods(request);
        var client = Directory.GetParent(modsDir);
        string root = client?.Name.Equals("Client", StringComparison.OrdinalIgnoreCase) == true
            ? client.Parent?.FullName ?? client.FullName
            : client?.FullName ?? modsDir;
        return WaypointModInstaller.OpenDeploymentLock(root);
    }

    private static (string ClientDir, string ModsDir) ResolveClientAndMods(BridgeRequest request)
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

        return (clientDir, modsDir);
    }

    private static string? DetectStockDirectory(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate) || !Directory.Exists(candidate)) return null;
        if (File.Exists(Path.Combine(candidate, "Content.ggpk")) ||
            File.Exists(Path.Combine(candidate, "Bundles2", "_.index.bin")) ||
            HasLooseDatFiles(Path.Combine(candidate, "Data")) ||
            HasLooseDatFiles(candidate) || HasLooseRigs(candidate) ||
            HasLooseUiSettings(candidate) || HasLooseShaderNodes(candidate))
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
        return (HasLooseRigs(stockDir) || HasLooseUiSettings(stockDir) || HasLooseShaderNodes(stockDir))
            ? "loose"
            : "none";
    }

    internal static bool HasLooseRigs(string dir) => Directory.Exists(Path.Combine(dir, "Art", "Models", "Characters")) ||
        Directory.Exists(Path.Combine(dir, "art", "models", "characters"));

    internal static bool HasLooseShaderNodes(string dir) =>
        Directory.Exists(Path.Combine(dir, "Shaders", "Renderer", "Nodes")) ||
        Directory.Exists(Path.Combine(dir, "shaders", "renderer", "nodes"));

    private static bool HasLooseUiSettings(string dir) =>
        File.Exists(Path.Combine(dir, "Metadata", "UI", "UISettings.xml")) ||
        File.Exists(Path.Combine(dir, "metadata", "ui", "uisettings.xml"));

    private static bool HasLooseDatFiles(string dir) =>
        Directory.Exists(dir) && Directory.EnumerateFiles(dir, "*.datc64", SearchOption.TopDirectoryOnly).Any();

    private static List<DiscoveredClientMod> DiscoverEnabledMods(
        string modsDir,
        IReadOnlyList<string>? explicitEnabledIds,
        bool includeStandaloneMods,
        Action<string, string>? onModError = null,
        string? excludeModId = null,
        List<string>? manifestWarnings = null)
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

            if (!IsPhysicalUnderRoot(modsDir, modDir))
            {
                string msg = $"Client mod folder '{folderName}' uses a symbolic link or junction and cannot be loaded.";
                if (onModError is not null) { onModError(modDir, msg); continue; }
                throw new InvalidDataException(msg);
            }

            string manifestPath = Path.Combine(modDir, "mod.json");
            if (!File.Exists(manifestPath)) continue;

            if (!IsPhysicalUnderRoot(modDir, manifestPath))
            {
                string msg = $"Client mod manifest '{manifestPath}' uses a symbolic link or junction and cannot be loaded.";
                if (onModError is not null) { onModError(manifestPath, msg); continue; }
                throw new InvalidDataException(msg);
            }

            bool isParked = explicitEnabled is null &&
                Directory.Exists(Path.Combine(modDir, "files.off")) &&
                !Directory.Exists(Path.Combine(modDir, "files"));

            DualModManifest manifest;
            try
            {
                manifest = DualModManifest.LoadFromFile(manifestPath);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException or ArgumentException)
            {
                if (isParked ||
                    (excludeModId is not null && string.Equals(folderName, excludeModId, StringComparison.OrdinalIgnoreCase)) ||
                    (explicitEnabled is not null && !explicitEnabled.Contains(folderName)) ||
                    (explicitEnabled is null && stateEnabled is not null && stateEnabled.TryGetValue(folderName, out bool folderEn) && !folderEn))
                {
                    continue;
                }

                string msg = $"Installed mod '{folderName}' has an unreadable mod.json: {ex.Message}";
                if (onModError is not null) { onModError(manifestPath, msg); continue; }
                // Skip unreadable manifests during runtime cache discovery (matching ClientModLoader) so one broken mod
                // never blocks healthy mods' merged tables, while recording a warning to prevent unintended auto-cleanup.
                manifestWarnings?.Add(msg);
                continue;
            }

            if (excludeModId is not null && string.Equals(manifest.Id, excludeModId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (manifest.NativeClient is null) continue;
            if (explicitEnabled is not null)
            {
                if (!explicitEnabled.Contains(manifest.Id)) continue;
            }
            else
            {
                if (!includeStandaloneMods && (stateEnabled is null || !stateEnabled.ContainsKey(manifest.Id))) continue;
                if (stateEnabled is not null && stateEnabled.TryGetValue(manifest.Id, out bool isEnabled))
                {
                    if (!isEnabled) continue;
                }
                else if (!manifest.Enabled)
                {
                    continue;
                }
            }

            if (isParked)
            {
                continue;
            }

            try
            {
                var datDocs = new List<(string, DatPatchDocument)>();
                var spriteList = new List<ModSpriteSheetPatch>();
                var textList = new List<TextAssetPatchDocument>();
                var uiFontList = new List<UiFontSettingsEntry>();
                var shaderNodeList = new List<ShaderNodeSnippet>();
                var files = new List<string> { manifestPath };

                foreach (string rel in manifest.NativeClient.DatPatches)
                {
                    string full = ResolveModFile(modDir, rel, manifest.NativeClient.PayloadDir)
                        ?? throw new FileNotFoundException($"Enabled mod '{manifest.Id}' declares missing datPatch '{rel}'.");
                    DatPatchDocument doc = DatPatchDocument.LoadFromFile(full);
                    if (doc.Tables.FirstOrDefault(table => Dat64SchemaRegistry.IsOfflineOnlyPatch(table.Key, table.Value)).Key is { } offlineTable)
                    {
                        throw new InvalidDataException(
                            $"DAT patch '{rel}' from enabled mod '{manifest.Id}' declares offline-only table '{offlineTable}'.");
                    }
                    datDocs.Add((full, doc));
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
                    string full = ResolveModFile(modDir, rel, manifest.NativeClient.PayloadDir)
                        ?? throw new FileNotFoundException($"Enabled mod '{manifest.Id}' declares missing textPatch '{rel}'.");
                    textList.Add(TextAssetPatchDocument.LoadFromFile(full));
                    files.Add(full);
                }

                foreach (UiFontDeclaration font in manifest.NativeClient.UiFonts ?? [])
                {
                    if (font is null) continue;
                    uiFontList.Add(new UiFontSettingsEntry(
                        manifest.Id, font.Id, font.Typeface, font.File,
                        font.Size, font.Style, font.Bold, font.Italic, font.TypefaceId));
                }

                string payloadDir = DualModManifest.ResolveNormalizedPayloadDir(manifest.NativeClient);
                string installed = Path.Combine(modDir, "files");
                string animPayload = Directory.Exists(installed) ? installed : Path.Combine(modDir, payloadDir);

                var declaredShaderNodes = manifest.NativeClient.ShaderNodes
                    ?? new Dictionary<string, IReadOnlyList<string>>();
                if (declaredShaderNodes.Count > 0 && !IsPhysicalUnderRoot(modDir, animPayload))
                {
                    throw new InvalidDataException(
                        $"Enabled mod '{manifest.Id}' shaderNodes payload directory uses a symbolic link or junction.");
                }

                foreach (var (targetPath, snippetPaths) in declaredShaderNodes)
                {
                    if (!ShaderNodeMerger.IsValidTargetNodePath(targetPath))
                    {
                        throw new InvalidDataException(
                            $"Enabled mod '{manifest.Id}' declares invalid shaderNodes target '{targetPath}'.");
                    }

                    string normalizedTarget = ShaderNodeMerger.NormalizeTargetPath(targetPath);
                    foreach (string rel in snippetPaths ?? [])
                    {
                        if (!DualModPackageValidator.IsSafeRelativeVirtualPath(rel))
                        {
                            throw new InvalidDataException(
                                $"Enabled mod '{manifest.Id}' declares invalid shaderNodes snippet path '{rel}'.");
                        }

                        string normalizedRel = DualModPackageValidator.NormalizeVirtualPath(rel);
                        string? full = null;
                        if (Directory.Exists(animPayload))
                        {
                            full = DualModPackageValidator.ResolvePhysicalRelativeFile(
                                animPayload, normalizedRel, out bool rejectedAsSymlink);
                            if (rejectedAsSymlink)
                            {
                                throw new InvalidDataException(
                                    $"Enabled mod '{manifest.Id}' shaderNodes snippet '{normalizedRel}' uses a symbolic link or junction.");
                            }
                        }

                        full ??= ResolveModFile(modDir, normalizedRel, manifest.NativeClient.PayloadDir);
                        if (full is null)
                        {
                            throw new FileNotFoundException(
                                $"Enabled mod '{manifest.Id}' declares missing shaderNodes snippet '{normalizedRel}'.");
                        }

                        if (!IsPhysicalUnderRoot(modDir, full))
                        {
                            throw new InvalidDataException(
                                $"Enabled mod '{manifest.Id}' shaderNodes snippet '{normalizedRel}' uses a symbolic link or junction.");
                        }

                        string content = ClientTextEncoding.DecodeText(File.ReadAllBytes(full));
                        shaderNodeList.Add(new ShaderNodeSnippet(manifest.Id, normalizedTarget, normalizedRel, content));
                        files.Add(full);
                    }
                }

                var animations = DualModPackageValidator.LoadAnimations(animPayload, manifest, files);

                // Keep first discovered folder on duplicate IDs to match ClientModLoader precedence.
                if (!discovered.TryAdd(manifest.Id, new DiscoveredClientMod(
                    manifest.Id, modDir, manifest, manifest.Depends, datDocs,
                    manifest.NativeClient.ActionAliases ?? [],
                    spriteList,
                    textList,
                    uiFontList,
                    animations,
                    shaderNodeList,
                    files)))
                {
                    string dupMsg =
                        $"Duplicate enabled mod id '{manifest.Id}' found at '{manifestPath}'; keeping earlier.";
                    if (onModError is not null) onModError(manifestPath, dupMsg);
                    else manifestWarnings?.Add(dupMsg);
                }
            }
            catch (Exception ex) when (onModError is not null && ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException or ArgumentException)
            {
                onModError(manifestPath, $"Installed mod '{manifest.Id}' failed validation: {ex.Message}");
            }
        }

        return discovered.Values.OrderBy(m => m.ModId, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string? ResolveModFile(string modDir, string relativePath, string payloadDir)
    {
        string norm = DualModPackageValidator.NormalizeVirtualPath(relativePath);
        if (!DualModPackageValidator.IsSafeRelativeVirtualPath(norm)) return null;

        string normalizedModDir = NormalizeDirPath(modDir);
        string fullRoot = normalizedModDir + Path.DirectorySeparatorChar;
        string relExact = norm.Replace('/', Path.DirectorySeparatorChar);
        string relLower = norm.ToLowerInvariant().Replace('/', Path.DirectorySeparatorChar);

        var candidateBases = new List<string> { Path.Combine(normalizedModDir, "files"), normalizedModDir };
        if (!string.IsNullOrWhiteSpace(payloadDir))
        {
            string normPayload = DualModPackageValidator.NormalizeVirtualPath(payloadDir);
            if (DualModPackageValidator.IsSafeRelativeVirtualPath(normPayload))
            {
                candidateBases.Add(Path.Combine(normalizedModDir, normPayload.Replace('/', Path.DirectorySeparatorChar)));
            }
        }
        candidateBases.Add(Path.Combine(normalizedModDir, "client"));

        StringComparison pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (string baseDir in candidateBases)
        {
            foreach (string rel in new[] { relExact, relLower })
            {
                string candidate = Path.GetFullPath(Path.Combine(baseDir, rel));
                if (candidate.StartsWith(fullRoot, pathComparison) && File.Exists(candidate) &&
                    IsPhysicalUnderRoot(normalizedModDir, candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static bool IsPhysicalUnderRoot(string rootDir, string candidatePath)
    {
        string normRoot = NormalizeDirPath(rootDir);
        string normCandidate = NormalizeDirPath(candidatePath);
        StringComparison pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!normCandidate.Equals(normRoot, pathComparison) &&
            !normCandidate.StartsWith(normRoot + Path.DirectorySeparatorChar, pathComparison))
        {
            return false;
        }

        for (string? current = normCandidate; current is not null; current = Path.GetDirectoryName(current))
        {
            if (new FileInfo(current).LinkTarget is not null || new DirectoryInfo(current).LinkTarget is not null)
            {
                return false;
            }

            if ((File.Exists(current) || Directory.Exists(current)) &&
                (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            {
                return false;
            }
            if (current.Equals(normRoot, pathComparison))
            {
                break;
            }
        }
        return true;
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

    internal const long MaxUiSettingsOverrideBytes = 4 * 1024 * 1024;

    internal static string? ResolvePrimaryLocale(string? explicitLocale = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitLocale))
        {
            if (!DatLocaleMap.TryNormalizeLocale(explicitLocale, out string explicitCanonical))
            {
                throw new InvalidDataException(
                    $"Invalid or unsupported PreferredPrimaryLocale '{explicitLocale}'.");
            }

            return explicitCanonical.Equals(DatLocaleMap.English, StringComparison.OrdinalIgnoreCase)
                ? null
                : explicitCanonical;
        }

        string? envRaw = Environment.GetEnvironmentVariable("LECE_LANGUAGE");
        if (string.IsNullOrWhiteSpace(envRaw) || !DatLocaleMap.TryNormalizeLocale(envRaw, out string canonical))
        {
            return null;
        }

        return canonical.Equals(DatLocaleMap.English, StringComparison.OrdinalIgnoreCase)
            ? null
            : canonical;
    }

    private static bool TryFindDeclaredUiSettingsOverride(
        IReadOnlyList<DiscoveredClientMod> mods,
        out string? ownerModId,
        out string? fullPath)
    {
        ownerModId = null;
        fullPath = null;
        foreach (DiscoveredClientMod mod in mods.OrderBy(m => m.ModId, StringComparer.OrdinalIgnoreCase))
        {
            NativeClientManifest? nc = mod.Manifest.NativeClient;
            if (nc?.Replaces is not { Count: > 0 } replaces)
            {
                continue;
            }

            bool declaresUiSettings = replaces.Any(r =>
                !string.IsNullOrWhiteSpace(r) &&
                DualModPackageValidator.NormalizeVirtualPath(r)
                    .Equals(UiFontSettingsPatcher.UiSettingsVirtualPath, StringComparison.OrdinalIgnoreCase));
            if (!declaresUiSettings)
            {
                continue;
            }

            string payloadSubdir = DualModManifest.ResolveNormalizedPayloadDir(nc);
            string[] roots =
            [
                Path.Combine(mod.DirectoryPath, "files"),
                Path.Combine(mod.DirectoryPath, payloadSubdir.Replace('/', Path.DirectorySeparatorChar)),
            ];
            foreach (string root in roots)
            {
                if (!Directory.Exists(root))
                {
                    continue;
                }

                if (!IsPhysicalUnderRoot(mod.DirectoryPath, root))
                {
                    throw new InvalidDataException(
                        $"Mod '{mod.ModId}' UISettings.xml override directory must not be or traverse a symlink or reparse point.");
                }

                string? candidate = DualModPackageValidator.ResolvePhysicalRelativeFile(
                    root, UiFontSettingsPatcher.UiSettingsVirtualPath, out bool rejectedAsSymlink);
                if (rejectedAsSymlink)
                {
                    throw new InvalidDataException(
                        $"Mod '{mod.ModId}' UISettings.xml override must not be or traverse a symlink or reparse point.");
                }

                if (candidate is not null)
                {
                    if (!IsPhysicalUnderRoot(mod.DirectoryPath, candidate))
                    {
                        throw new InvalidDataException(
                            $"Mod '{mod.ModId}' UISettings.xml override escapes the mod directory or traverses a reparse point.");
                    }

                    ownerModId = mod.ModId;
                    fullPath = candidate;
                    return true;
                }
            }
        }

        return false;
    }

    internal static byte[] ReadBoundedFileBytes(string path, long maxBytes, string description)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (fs.CanSeek && fs.Length > maxBytes)
        {
            throw new InvalidDataException($"{description} exceeds maximum size ({maxBytes} bytes).");
        }

        using var ms = new MemoryStream(fs.CanSeek ? (int)Math.Min(fs.Length, maxBytes) : 0);
        byte[] buffer = new byte[81920];
        long totalRead = 0;
        while (true)
        {
            long remaining = maxBytes - totalRead;
            int toRead = (int)Math.Min(buffer.Length, remaining + 1);
            int read = fs.Read(buffer, 0, toRead);
            if (read == 0)
            {
                break;
            }

            totalRead += read;
            if (totalRead > maxBytes)
            {
                throw new InvalidDataException($"{description} exceeds maximum size ({maxBytes} bytes).");
            }

            ms.Write(buffer, 0, read);
        }

        return ms.ToArray();
    }

    private static string ComputeInputFingerprint(
        IReadOnlyList<DiscoveredClientMod> mods,
        string? stockDir,
        string? clientDir,
        string? primaryLocale = null)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Feed(string s) => hash.AppendData(Encoding.UTF8.GetBytes(s + "\n"));
        Feed($"schema:{Dat64SchemaRegistry.LoadDefault329().ComputeFingerprint()}");
        Feed($"merger:{typeof(DatPatchMerger).Assembly.ManifestModule.ModuleVersionId}");
        if (!string.IsNullOrEmpty(primaryLocale))
        {
            Feed($"primary-locale:{primaryLocale}");
        }
        string kind = DetectStockSourceKind(stockDir);
        Feed($"stock:{kind}");
        FeedStockIdentity(Feed, stockDir, clientDir, kind, mods);
        if (mods.Any(m => m.UiFonts.Count > 0) &&
            TryFindDeclaredUiSettingsOverride(mods, out string? uiSettingsOwner, out string? overridePath))
        {
            FeedFileIdentity(
                Feed,
                $"mod-uisettings:{uiSettingsOwner}",
                overridePath!,
                fullHashMaxBytes: 4 * 1024 * 1024);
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

    private static void FeedStockIdentity(
        Action<string> feed,
        string? stockDir,
        string? clientDir,
        string kind,
        IReadOnlyList<DiscoveredClientMod> mods)
    {
        StringComparison pathCmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (clientDir is not null)
            FeedFileIdentity(feed, "stock-exe", Path.Combine(clientDir, "Game.exe"), fullHashMaxBytes: 0);
        if (stockDir is not null)
        {
            if (clientDir is null || !string.Equals(NormalizeDirPath(stockDir), NormalizeDirPath(clientDir), pathCmp))
                FeedFileIdentity(feed, "stock-dir-exe", Path.Combine(stockDir, "Game.exe"), fullHashMaxBytes: 0);
            FeedFileIdentity(feed, "stock-ggpk", Path.Combine(stockDir, "Content.ggpk"), fullHashMaxBytes: 0);
            FeedFileIdentity(feed, "stock-bundles2", Path.Combine(stockDir, "Bundles2", "_.index.bin"), fullHashMaxBytes: 0);
            if (kind == "loose")
            {
                string dataRoot = Directory.Exists(Path.Combine(stockDir, "Data"))
                    ? Path.Combine(stockDir, "Data")
                    : stockDir;
                var looseFiles = Directory.EnumerateFiles(dataRoot, "*.datc64", SearchOption.AllDirectories)
                    .Concat(Directory.EnumerateFiles(dataRoot, "*.datcl64", SearchOption.AllDirectories))
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase);
                foreach (string file in looseFiles)
                {
                    string rel = Path.GetRelativePath(stockDir, file).Replace('\\', '/').ToLowerInvariant();
                    FeedFileIdentity(feed, $"stock-loose:{rel}", file, fullHashMaxBytes: 4 * 1024 * 1024);
                }
            }
        }

        string? assetRoot = stockDir ?? (clientDir is not null && Directory.Exists(clientDir) ? clientDir : null);
        if (assetRoot is null) return;

        var looseAssets = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        if (mods.Any(m => m.SpritePatches.Count > 0))
            looseAssets.Add(SpriteSheetMerger.UiImagesVirtualPath);
        if (mods.Any(m => m.UiFonts.Count > 0))
            looseAssets.Add(UiFontSettingsPatcher.UiSettingsVirtualPath);
        if (mods.Any(m => m.DatPatches.Any(d => d.Doc.StatFilterOverrides.Count > 0)))
            looseAssets.Add(StatDescriptionsMerger.FilterPath);
        foreach (var textPatch in mods.SelectMany(m => m.TextPatches))
        {
            string norm = DualModPackageValidator.NormalizeVirtualPath(textPatch.TargetPath);
            if (DualModPackageValidator.IsSafeRelativeVirtualPath(norm))
                looseAssets.Add(norm);
        }
        foreach (var shaderNode in mods.SelectMany(m => m.ShaderNodes))
        {
            if (ShaderNodeMerger.IsValidTargetNodePath(shaderNode.TargetPath))
                looseAssets.Add(ShaderNodeMerger.NormalizeTargetPath(shaderNode.TargetPath));
        }
        var rigs = mods.SelectMany(m => m.Animations).SelectMany(a => a.Document.Rigs.Keys)
            .SelectMany(CharacterRigCatalog.Expand).Distinct().OrderBy(r => r.AoPath, StringComparer.Ordinal).ToArray();
        using var looseSource = rigs.Length > 0 || looseAssets.Count > 0
            ? new DirectoryDat64Source(assetRoot)
            : null;
        if (rigs.Length > 0 && looseSource is not null)
        {
            foreach (var rig in rigs)
            {
                foreach (string rigPath in new[] { rig.AstPath, rig.AmdPath, rig.ActPath, rig.ControllerPath })
                {
                    if (looseSource.FindLooseAsset(rigPath) is { } file)
                    {
                        FeedFileIdentity(
                            feed, $"stock-rig:{rigPath.ToLowerInvariant()}", file, fullHashMaxBytes: 4 * 1024 * 1024);
                    }
                }
            }
        }

        foreach (string virtualPath in looseAssets)
        {
            string exact = Path.Combine(assetRoot, virtualPath.Replace('/', Path.DirectorySeparatorChar));
            string lower = Path.Combine(
                assetRoot, virtualPath.ToLowerInvariant().Replace('/', Path.DirectorySeparatorChar));
            string? resolved = File.Exists(exact)
                ? exact
                : File.Exists(lower)
                    ? lower
                    : looseSource?.FindLooseAsset(virtualPath);
            if (resolved is not null)
            {
                FeedFileIdentity(
                    feed, $"stock-asset:{virtualPath.ToLowerInvariant()}", resolved, fullHashMaxBytes: 4 * 1024 * 1024);
            }
        }
    }

    private static void FeedFileIdentity(Action<string> feed, string label, string path, long fullHashMaxBytes)
    {
        if (!File.Exists(path)) return;
        var info = new FileInfo(path);
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (info.Length <= fullHashMaxBytes)
        {
            string sha = Convert.ToHexStringLower(SHA256.HashData(fs));
            feed($"{label}:{info.Length}:{info.LastWriteTimeUtc.Ticks}:{sha}");
            return;
        }

        // For multi-gigabyte archives (Content.ggpk / _.index.bin), combine size, UTC mtime, and edge bytes.
        int sample = (int)Math.Min(4096, info.Length);
        byte[] buf = new byte[sample * 2];
        fs.ReadExactly(buf.AsSpan(0, sample));
        if (info.Length > sample)
        {
            fs.Position = info.Length - sample;
            fs.ReadExactly(buf.AsSpan(sample, sample));
        }
        else
        {
            sample = (int)info.Length;
        }
        string edgeSha = Convert.ToHexStringLower(SHA256.HashData(buf.AsSpan(0, info.Length > sample ? sample * 2 : sample)));
        feed($"{label}:{info.Length}:{info.LastWriteTimeUtc.Ticks}:{edgeSha}");
    }

    private static Dictionary<string, long[]> CollectOutputStamps(string cacheDir, ContentRowMap rowMap)
    {
        var stamps = new Dictionary<string, long[]>(StringComparer.OrdinalIgnoreCase);
        void Record(string relativeVirtualPath)
        {
            string norm = DualModPackageValidator.NormalizeVirtualPath(relativeVirtualPath);
            if (!DualModPackageValidator.IsSafeRelativeVirtualPath(norm)) return;
            string full = Path.Combine(cacheDir, norm.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(full)) return;
            var info = new FileInfo(full);
            stamps[norm] = [info.Length, info.LastWriteTimeUtc.Ticks];
        }

        foreach (var (tableName, table) in rowMap.Tables)
        {
            Record(table.RelativePath ?? $"Data/{tableName}.datc64");
        }
        foreach (var overlay in rowMap.GeneratedOverlays)
        {
            Record(overlay.VirtualPath);
        }
        return stamps;
    }

    private static (string? Fingerprint, string? Digest, Dictionary<string, (long Length, long MtimeTicks)>? Outputs) ReadSavedFingerprint(string mergedCacheDir)
    {
        string path = Path.Combine(mergedCacheDir, MergeFingerprintFileName);
        if (!File.Exists(path)) return (null, null, null);
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            string? fp = doc.RootElement.TryGetProperty("fingerprint", out var fpEl) && fpEl.ValueKind == JsonValueKind.String
                ? fpEl.GetString()
                : null;
            string? digest = doc.RootElement.TryGetProperty("digest", out var digEl) && digEl.ValueKind == JsonValueKind.String
                ? digEl.GetString()
                : null;
            Dictionary<string, (long Length, long MtimeTicks)>? outputs = null;
            if (doc.RootElement.TryGetProperty("outputs", out var outEl) && outEl.ValueKind == JsonValueKind.Object)
            {
                outputs = new Dictionary<string, (long Length, long MtimeTicks)>(StringComparer.OrdinalIgnoreCase);
                foreach (var prop in outEl.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.Array && prop.Value.GetArrayLength() == 2 &&
                        prop.Value[0].TryGetInt64(out long len) && prop.Value[1].TryGetInt64(out long ticks))
                    {
                        outputs[prop.Name] = (len, ticks);
                    }
                }
            }
            return (fp, digest, outputs);
        }
        catch
        {
            return (null, null, null);
        }
    }

    private static string NormalizeDirPath(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool AllDeclaredOutputsIntact(
        string mergedCacheDir,
        ContentRowMap rowMap,
        Dictionary<string, (long Length, long MtimeTicks)>? savedOutputs)
    {
        const long fullHashThresholdBytes = 256 * 1024;
        string normalizedRoot = NormalizeDirPath(mergedCacheDir);
        string rootPrefix = normalizedRoot + Path.DirectorySeparatorChar;
        StringComparison pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        bool MatchesInsideCache(string relativeVirtualPath, string? expectedSha256)
        {
            string norm = DualModPackageValidator.NormalizeVirtualPath(relativeVirtualPath);
            if (!DualModPackageValidator.IsSafeRelativeVirtualPath(norm)) return false;
            string full = Path.GetFullPath(Path.Combine(normalizedRoot, norm.Replace('/', Path.DirectorySeparatorChar)));
            if (!full.StartsWith(rootPrefix, pathComparison) || !File.Exists(full) || !IsPhysicalUnderRoot(normalizedRoot, full))
            {
                return false;
            }
            var info = new FileInfo(full);
            if (info.Length <= fullHashThresholdBytes || savedOutputs is null || !savedOutputs.TryGetValue(norm, out var stamp))
            {
                if (!string.IsNullOrWhiteSpace(expectedSha256) &&
                    !string.Equals(DualModPackageValidator.ComputeFileSha256(full), expectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
                return true;
            }
            return info.Length == stamp.Length && info.LastWriteTimeUtc.Ticks == stamp.MtimeTicks;
        }

        foreach (var (tableName, table) in rowMap.Tables)
        {
            if (!MatchesInsideCache(table.RelativePath ?? $"Data/{tableName}.datc64", table.TableSha256)) return false;
        }
        foreach (var overlay in rowMap.GeneratedOverlays)
        {
            if (!MatchesInsideCache(overlay.VirtualPath, overlay.Sha256)) return false;
        }
        return true;
    }

    private static string ValidateServerExportTarget(string serverExportDir, string clientDir, string modsDir, string mergedCacheDir)
    {
        string targetDir = NormalizeDirPath(serverExportDir);
        if (Directory.GetParent(targetDir) is null)
        {
            throw new InvalidOperationException($"Refusing to use root directory '{targetDir}' as server export target.");
        }
        if (!DualModPackageValidator.IsPhysicalPath(targetDir))
        {
            throw new InvalidOperationException($"Refusing to export server bundle into redirected/symlinked path '{targetDir}'.");
        }
        if (PathsOverlap(targetDir, clientDir) || PathsOverlap(targetDir, modsDir) || PathsOverlap(targetDir, mergedCacheDir))
        {
            throw new InvalidOperationException($"Server export directory '{targetDir}' cannot overlap client or merged-cache directories.");
        }

        if (Directory.Exists(targetDir) && Directory.EnumerateFileSystemEntries(targetDir).Any())
        {
            string rowMapPath = Path.Combine(targetDir, ContentRowMapFileName);
            if (!File.Exists(rowMapPath))
            {
                throw new InvalidOperationException(
                    $"Refusing to overwrite non-empty server export directory '{targetDir}' without an existing '{ContentRowMapFileName}'.");
            }

            ContentRowMap existingMap;
            try
            {
                existingMap = ContentRowMap.Parse(File.ReadAllText(rowMapPath));
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"Refusing to overwrite non-empty server export directory '{targetDir}': existing '{ContentRowMapFileName}' is invalid ({ex.Message}).", ex);
            }

            var ownedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ContentRowMapFileName };
            foreach (var (tableName, table) in existingMap.Tables)
            {
                ownedFiles.Add(DualModPackageValidator.NormalizeVirtualPath(table.RelativePath ?? $"Data/{tableName}.datc64"));
            }
            foreach (var overlay in existingMap.GeneratedOverlays)
            {
                ownedFiles.Add(DualModPackageValidator.NormalizeVirtualPath(overlay.VirtualPath));
            }

            foreach (string existingFile in Directory.EnumerateFiles(targetDir, "*", SearchOption.AllDirectories))
            {
                string rel = DualModPackageValidator.NormalizeVirtualPath(Path.GetRelativePath(targetDir, existingFile));
                if (!ownedFiles.Contains(rel))
                {
                    throw new InvalidOperationException(
                        $"Refusing to overwrite server export directory '{targetDir}' containing unrelated file '{rel}'.");
                }
            }
        }

        return targetDir;
    }

    private static bool PathsOverlap(string a, string b)
    {
        string na = NormalizeDirPath(a);
        string nb = NormalizeDirPath(b);
        StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return na.Equals(nb, cmp) ||
            na.StartsWith(nb + Path.DirectorySeparatorChar, cmp) ||
            nb.StartsWith(na + Path.DirectorySeparatorChar, cmp);
    }

    private static void ExportServerBundle(string mergedCacheDir, string serverExportDir)
    {
        string targetDir = NormalizeDirPath(serverExportDir);
        string parent = Directory.GetParent(targetDir)?.FullName
            ?? throw new InvalidOperationException($"Server export directory '{targetDir}' has no parent directory.");
        Directory.CreateDirectory(parent);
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
