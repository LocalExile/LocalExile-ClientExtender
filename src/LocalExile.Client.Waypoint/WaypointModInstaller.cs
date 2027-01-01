using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LocalExile.Client.AssetPipeline.Animation;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Text;
using LocalExile.Client.AssetPipeline.Vfx;
using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Client.Waypoint;

/// <summary>
/// Options controlling how <see cref="WaypointModInstaller"/> deploys a dual-side mod.
/// </summary>
public sealed record InstallOptions
{
    /// <summary>Current NativeMods Client SDK version used to check <c>nativeClient.sdkVersionRange</c>.</summary>
    public SemVer? CurrentSdkVersion { get; init; }

    /// <summary>Whether to also pack <c>client/</c> into a deterministic <c>.bundle.bin</c> + <c>manifest.json</c> under <c>Client/Mods/&lt;id&gt;/</c>.</summary>
    public bool PackClientBundle { get; init; } = true;

    /// <summary>Whether to also deploy loose UTF-16LE BOM CRLF text overlays under <c>Client/Mods/&lt;id&gt;/files/</c>.</summary>
    public bool DeployLooseOverlays { get; init; } = true;

    /// <summary>Disable when the launcher deploys the server half separately.</summary>
    public bool DeployServerFiles { get; init; } = true;

    /// <summary>Disable when the launcher manages the server's mod-state.txt.</summary>
    public bool UpdateModState { get; init; } = true;

    // A staged launcher install has a copy of the ledger but reads existing patches from the active checkout.
    internal string? InstalledPatchRoot { get; init; }

    /// <summary>When false, cross-mod conflicts abort installation rather than warning.</summary>
    public bool AllowConflicts { get; init; }

    /// <summary>When false (the safe default), mods requesting <c>rawAccess: true</c> are blocked until explicitly approved by the player.</summary>
    public bool AllowRawAccess { get; init; }

    /// <summary>Whether to enable the mod in <c>Mods/Binaries/mod-state.txt</c> upon install (null uses manifest default).</summary>
    public bool? EnableOnInstall { get; init; }

    /// <summary>
    /// Optional stock PoE 3.29 client or <c>Data/</c> directory used by <see cref="DatPatchMerger"/>,
    /// <c>SpriteSheetMerger</c>, <c>TextAssetPatcher</c>, and <c>UiFontSettingsPatcher</c> to build
    /// <c>Client/Mods/.merged-cache/</c> when installed mods declare <c>nativeClient.datPatches</c>,
    /// <c>spritePatches</c>, <c>textPatches</c>, or <c>uiFonts</c>.
    /// When omitted, <see cref="WaypointModInstaller"/> checks <c>&lt;localExileRoot&gt;/Client</c> automatically.
    /// </summary>
    public string? StockClientDirectory { get; init; }

    /// <summary>
    /// Optional explicit <see cref="IDat64Source"/> supplying stock <c>.datc64</c> tables for
    /// <see cref="DatPatchMerger"/> (takes precedence over <see cref="StockClientDirectory"/>).
    /// </summary>
    public IDat64Source? Dat64Source { get; init; }

    /// <summary>
    /// Whether to deterministically build or update <c>Client/Mods/.merged-cache/</c> whenever installed mods
    /// declare patches (default <c>true</c>). If a DAT or animation merge requires unavailable stock assets,
    /// the install clears the previous cache and its ledger digest.
    /// </summary>
    public bool RebuildMergedCache { get; init; } = true;

    /// <summary>Optional package validation limit/strictness overrides (defaults to Waypoint's 64 MB / 512-file safe defaults).</summary>
    public PackageValidationOptions? ValidationOptions { get; init; }

    /// <summary>Block compression mode for packed <c>NMB1</c> client bundles (default <see cref="BundleCompressionMode.Stored"/>).</summary>
    public BundleCompressionMode BundleCompression { get; init; } = BundleCompressionMode.Stored;
}

/// <summary>Result of rebuilding <c>Client/Mods/.merged-cache/</c> via <see cref="DatPatchMerger"/>.</summary>
public sealed record MergedCacheBuildResult(
    bool Built,
    string MergedCacheDirectory,
    string? Digest,
    IReadOnlyList<string> IncludedMods,
    IReadOnlyList<string> MergedTables,
    IReadOnlyList<string> GeneratedOverlays);

/// <summary>A single file recorded in the deployment ledger.</summary>
public sealed record DeployedFileRecord(
    [property: JsonPropertyName("relativePath")] string RelativePath,
    [property: JsonPropertyName("area")] string Area,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("sizeBytes")] long SizeBytes);

/// <summary>Deployment record for one installed dual-side mod in <c>Client/Mods/.nativemods-ledger.json</c>.</summary>
public sealed record InstalledDualModRecord(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("installedUtc")] DateTimeOffset InstalledUtc,
    [property: JsonPropertyName("serverDir")] string ServerDir,
    [property: JsonPropertyName("clientDir")] string? ClientDir,
    [property: JsonPropertyName("bundleFile")] string? BundleFile,
    [property: JsonPropertyName("rawAccess")] bool RawAccess,
    [property: JsonPropertyName("rawAccessJustification")] string? RawAccessJustification,
    [property: JsonPropertyName("replaces")] IReadOnlyList<string> Replaces,
    [property: JsonPropertyName("overlays")] IReadOnlyList<string> Overlays,
    [property: JsonPropertyName("customOpcodes")] IReadOnlyList<CustomOpcodeDeclaration> CustomOpcodes,
    [property: JsonPropertyName("gealBuiltins")] IReadOnlyList<string> GealBuiltins,
    [property: JsonPropertyName("customControls")] IReadOnlyList<string> CustomControls,
    [property: JsonPropertyName("contentRegistries")] IReadOnlyList<ContentRegistryDeclaration> ContentRegistries,
    [property: JsonPropertyName("manifest")] DualModManifest Manifest,
    [property: JsonPropertyName("files")] IReadOnlyList<DeployedFileRecord> Files,
    [property: JsonPropertyName("datPatches")] IReadOnlyList<string>? DatPatches = null);

/// <summary>Persistent deployment ledger stored at <c>&lt;localExileRoot&gt;/Client/Mods/.nativemods-ledger.json</c>.</summary>
public sealed record DeploymentLedger(
    [property: JsonPropertyName("schemaVersion")] int SchemaVersion,
    [property: JsonPropertyName("updatedUtc")] DateTimeOffset UpdatedUtc,
    [property: JsonPropertyName("mods")] IReadOnlyList<InstalledDualModRecord> Mods,
    [property: JsonPropertyName("mergedCacheDigest")] string? MergedCacheDigest = null,
    [property: JsonPropertyName("mergedCacheUpdatedUtc")] DateTimeOffset? MergedCacheUpdatedUtc = null);

/// <summary>
/// Human-readable and machine-readable audit report returned by <see cref="WaypointModInstaller"/>
/// before or after installing a dual-side mod.
/// </summary>
public sealed record InstallAuditReport(
    bool Succeeded,
    bool IsUpgrade,
    string? PreviousVersion,
    string ModId,
    string ModName,
    string Version,
    bool HasNativeClient,
    bool RawAccessRequested,
    string? RawAccessJustification,
    IReadOnlyList<string> ReplacedStockPaths,
    IReadOnlyList<string> AddedOverlayPaths,
    IReadOnlyList<CustomOpcodeDeclaration> CustomOpcodes,
    IReadOnlyList<string> GealBuiltins,
    IReadOnlyList<string> CustomControls,
    IReadOnlyList<ContentRegistryDeclaration> ContentRegistries,
    ValidationReport Validation,
    IReadOnlyList<CrossModConflict> Conflicts,
    IReadOnlyList<DeployedFileRecord> DeployedFiles,
    string? ServerTargetDir,
    string? ClientTargetDir,
    string? BundleFile,
    string? FailureReason = null,
    IReadOnlyList<string>? DatPatches = null,
    string? MergedCacheDigest = null)
{
    public string ToHumanReadableSummary()
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.AppendLine(inv, $"=== NativeMods Install Audit: {ModName} ({ModId} v{Version}) ===");
        sb.AppendLine(inv, $"Outcome: {(Succeeded ? (IsUpgrade ? $"UPGRADED (from v{PreviousVersion})" : "INSTALLED") : $"BLOCKED - {FailureReason}")}");
        sb.AppendLine(inv, $"Native Client Half: {(HasNativeClient ? "Yes" : "No (server-only)")}");
        sb.AppendLine(inv, $"Raw Memory/Hook Access: {(RawAccessRequested ? $"YES — {RawAccessJustification}" : "No")}");

        if (ReplacedStockPaths.Count > 0)
        {
            sb.AppendLine(inv, $"Replaced Stock Client Paths ({ReplacedStockPaths.Count}):");
            foreach (string path in ReplacedStockPaths)
                sb.AppendLine(inv, $"  [OVERRIDE] {path}");
        }
        else
        {
            sb.AppendLine("Replaced Stock Client Paths: None");
        }

        if (AddedOverlayPaths.Count > 0)
            sb.AppendLine(inv, $"Added Namespaced Overlays: {AddedOverlayPaths.Count}");
        if (CustomOpcodes.Count > 0)
            sb.AppendLine(inv, $"Custom Opcodes: {string.Join(", ", CustomOpcodes.Select(o => $"{o.Name} (0x{o.Id:X4}, {o.Direction})"))}");
        if (GealBuiltins.Count > 0)
            sb.AppendLine(inv, $"GEAL Built-ins: {string.Join(", ", GealBuiltins)}");
        if (CustomControls.Count > 0)
            sb.AppendLine(inv, $"Custom UI Controls: {string.Join(", ", CustomControls)}");
        if (ContentRegistries.Count > 0)
            sb.AppendLine(inv, $"Content Registries: {string.Join(", ", ContentRegistries.Select(r => $"{r.Table}:{r.EntryId} ({r.Mode})"))}");
        if (DatPatches is { Count: > 0 })
            sb.AppendLine(inv, $"Declarative Dat Patches: {string.Join(", ", DatPatches)}");
        if (!string.IsNullOrWhiteSpace(MergedCacheDigest))
            sb.AppendLine(inv, $"Merged Cache Digest: {MergedCacheDigest}");

        if (Conflicts.Count > 0)
        {
            sb.AppendLine(inv, $"Cross-Mod Conflicts ({Conflicts.Count}):");
            foreach (var c in Conflicts)
                sb.AppendLine(inv, $"  [{c.Code}] {c.Message}");
        }
        else
        {
            sb.AppendLine("Cross-Mod Conflicts: None");
        }

        int errors = Validation.Errors.Count();
        int warnings = Validation.Warnings.Count();
        sb.AppendLine(inv, $"Validation: {errors} error(s), {warnings} warning(s)");
        foreach (var diag in Validation.Diagnostics.Where(d => d.Severity != DiagnosticSeverity.Info))
        {
            string loc = diag.FilePath is not null ? $" ({diag.FilePath}{(diag.Line is not null ? $":{diag.Line}" : "")})" : "";
            sb.AppendLine(inv, $"  [{diag.Severity}] {diag.Code}{loc}: {diag.Message}");
        }

        if (Succeeded)
        {
            sb.AppendLine(inv, $"Deployed Files: {DeployedFiles.Count}");
            if (ServerTargetDir is not null) sb.AppendLine(inv, $"  Server Dir: {ServerTargetDir}");
            if (ClientTargetDir is not null) sb.AppendLine(inv, $"  Client Dir: {ClientTargetDir}");
            if (BundleFile is not null) sb.AppendLine(inv, $"  Packed Bundle: {BundleFile}");
        }

        return sb.ToString();
    }
}

/// <summary>Result of uninstalling a dual-side mod.</summary>
public sealed record UninstallResult(
    bool Succeeded,
    string ModId,
    bool RemovedServerDir,
    bool RemovedClientDir,
    string Message);

/// <summary>
/// Installs, upgrades, audits, and cleanly uninstalls dual-side mods into a LocalExile checkout's
/// <c>Mods/Binaries/&lt;id&gt;/</c> and <c>Client/Mods/&lt;id&gt;/</c> directories.
/// Never touches stock client files (<c>Client/Game.exe</c>, <c>Client/Content.ggpk</c>, <c>Client/Bundles2/</c>).
/// </summary>
public sealed class WaypointModInstaller
{
    public const string LedgerFileName = ".nativemods-ledger.json";
    public const string ModStateFileName = "mod-state.txt";
    public const string MergedCacheDirectoryName = ".merged-cache";

    public static string GetServerBinariesRoot(string localExileRoot) =>
        Path.Combine(localExileRoot, "Mods", "Binaries");

    public static string GetClientModsRoot(string localExileRoot) =>
        Path.Combine(localExileRoot, "Client", "Mods");

    public static string GetMergedCacheDirectory(string localExileRoot) =>
        Path.Combine(GetClientModsRoot(localExileRoot), MergedCacheDirectoryName);

    public static string GetLedgerPath(string localExileRoot) =>
        Path.Combine(GetClientModsRoot(localExileRoot), LedgerFileName);

    /// <summary>Reads the deployment ledger, returning an empty ledger when none exists yet.</summary>
    public static DeploymentLedger ReadLedger(string localExileRoot)
    {
        string path = GetLedgerPath(localExileRoot);
        if (!File.Exists(path))
            return new DeploymentLedger(1, DateTimeOffset.UtcNow, []);

        string json = File.ReadAllText(path);
        return JsonSerializer.Deserialize<DeploymentLedger>(json, DualModManifest.SerializerOptions)
            ?? new DeploymentLedger(1, DateTimeOffset.UtcNow, []);
    }

    /// <summary>
    /// Audits a candidate dual-side mod package directory against the target LocalExile checkout without modifying disk.
    /// </summary>
    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Uniform instance service API for Waypoint DI/composition.")]
    public InstallAuditReport AuditPackage(
        string packageDir,
        string localExileRoot,
        InstallOptions? options = null) =>
        AuditPackageCore(packageDir, localExileRoot, options, allowAutoNormalizedEncErrors: false);

    private static InstallAuditReport AuditPackageCore(
        string packageDir,
        string localExileRoot,
        InstallOptions? options,
        bool allowAutoNormalizedEncErrors)
    {
        options ??= new InstallOptions();
        var validation = DualModPackageValidator.ValidatePackageDirectory(packageDir, options.CurrentSdkVersion, options.ValidationOptions);

        string manifestPath = Path.Combine(packageDir, "mod.json");
        if (!File.Exists(manifestPath))
        {
            return new InstallAuditReport(
                false, false, null, Path.GetFileName(packageDir), Path.GetFileName(packageDir), "0.0.0",
                false, false, null, [], [], [], [], [], [],
                validation, [], [], null, null, null, "Missing mod.json.");
        }

        DualModManifest manifest;
        try
        {
            manifest = DualModManifest.LoadFromFile(manifestPath);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException)
        {
            return new InstallAuditReport(
                false, false, null, Path.GetFileName(packageDir), Path.GetFileName(packageDir), "0.0.0",
                false, false, null, [], [], [], [], [], [],
                validation, [], [], null, null, null, $"Invalid mod.json: {ex.Message}");
        }

        var ledger = ReadLedger(localExileRoot);
        var existingRecord = ledger.Mods.FirstOrDefault(m => m.Id.Equals(manifest.Id, StringComparison.OrdinalIgnoreCase));
        var otherManifests = ledger.Mods
            .Where(m => !m.Id.Equals(manifest.Id, StringComparison.OrdinalIgnoreCase))
            .Select(m => m.Manifest)
            .Append(manifest)
            .ToList();

        var conflicts = DualModPackageValidator.DetectConflicts(otherManifests).ToList();

        if (validation.IsValid || allowAutoNormalizedEncErrors && validation.Errors.All(e => e.Code == "ENC001"))
        {
            try
            {
                var animations = InstalledAnimations(options.InstalledPatchRoot ?? localExileRoot,
                    ledger.Mods.Where(m => !m.Id.Equals(manifest.Id, StringComparison.OrdinalIgnoreCase)));
                string payload = Path.Combine(packageDir, DualModManifest.ResolveNormalizedPayloadDir(manifest.NativeClient));
                animations.AddRange(DualModPackageValidator.LoadAnimations(payload, manifest));
                conflicts.AddRange(DualModPackageValidator.DetectAnimationConflicts(animations));
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                validation = new ValidationReport([.. validation.Diagnostics, new(DiagnosticSeverity.Error, "ANI001", ex.Message)]);
            }

            try
            {
                var otherInstalled = ledger.Mods
                    .Where(m => !m.Id.Equals(manifest.Id, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                var shaderNodes = CollectInstalledModShaderNodes(
                    options.InstalledPatchRoot ?? localExileRoot,
                    otherInstalled);
                string payload = Path.Combine(
                    packageDir,
                    DualModManifest.ResolveNormalizedPayloadDir(manifest.NativeClient));
                shaderNodes.AddRange(DualModPackageValidator.LoadShaderNodes(payload, manifest));
                if (shaderNodes.Count > 0)
                {
                    foreach (CrossModConflict sc in DualModPackageValidator.DetectShaderNodeConflicts(shaderNodes))
                    {
                        if (!conflicts.Any(c => c.Code == sc.Code
                            && c.Kind == sc.Kind
                            && c.Resource.Equals(sc.Resource, StringComparison.OrdinalIgnoreCase)))
                        {
                            conflicts.Add(sc);
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                validation = new ValidationReport(
                    [.. validation.Diagnostics, new(DiagnosticSeverity.Error, "SHD001", ex.Message)]);
            }
        }

        var allDatPatches = new List<DatPatchDocument>();
        foreach (InstalledDualModRecord installed in ledger.Mods)
        {
            if (installed.Id.Equals(manifest.Id, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                if (TryLoadInstalledModDatPatch(options.InstalledPatchRoot ?? localExileRoot, installed) is { } installedPatch)
                {
                    allDatPatches.Add(installedPatch);
                }
            }
            catch (InvalidDataException ex)
            {
                validation = new ValidationReport([.. validation.Diagnostics, new(DiagnosticSeverity.Error, "DAT034", ex.Message)]);
            }
        }

        if (!validation.Errors.Any(e => e.Code == "PAY001") && TryLoadPackageDatPatch(packageDir, manifest) is { } candidatePatch)
        {
            allDatPatches.Add(candidatePatch);
        }

        if (allDatPatches.Count > 1)
        {
            conflicts.AddRange(DualModPackageValidator.DetectDatPatchConflicts(allDatPatches));
        }

        var nc = manifest.NativeClient;

        bool hasBlockingValidationErrors = allowAutoNormalizedEncErrors
            ? validation.Errors.Any(d => !string.Equals(d.Code, "ENC001", StringComparison.Ordinal))
            : !validation.IsValid;

        string? failureReason = null;
        if (hasBlockingValidationErrors)
            failureReason = "Package validation failed with errors.";
        else if (nc is { RawAccess: true } && !options.AllowRawAccess)
            failureReason = "Mod requests RawAccess, which is not approved in InstallOptions.";
        else if (conflicts.Count > 0 && !options.AllowConflicts)
            failureReason = $"Detected {conflicts.Count} cross-mod conflict(s).";

        return new InstallAuditReport(
            Succeeded: failureReason is null,
            IsUpgrade: existingRecord is not null,
            PreviousVersion: existingRecord?.Version,
            ModId: manifest.Id,
            ModName: manifest.DisplayName,
            Version: manifest.Version,
            HasNativeClient: nc is not null,
            RawAccessRequested: nc?.RawAccess ?? false,
            RawAccessJustification: nc?.RawAccessJustification,
            ReplacedStockPaths: nc?.Replaces ?? [],
            AddedOverlayPaths: nc?.Overlays ?? [],
            CustomOpcodes: nc?.CustomOpcodes ?? [],
            GealBuiltins: nc?.GealBuiltins ?? [],
            CustomControls: nc?.CustomControls ?? [],
            ContentRegistries: nc?.ContentRegistries ?? [],
            Validation: validation,
            Conflicts: conflicts,
            DeployedFiles: [],
            ServerTargetDir: Path.Combine(GetServerBinariesRoot(localExileRoot), manifest.Id),
            ClientTargetDir: nc is not null ? Path.Combine(GetClientModsRoot(localExileRoot), manifest.Id) : null,
            BundleFile: null,
            FailureReason: failureReason,
            DatPatches: nc?.DatPatches ?? []);
    }

    /// <summary>
    /// Installs or upgrades a dual-side mod from a `.zip` release archive into the LocalExile checkout.
    /// </summary>
    public InstallAuditReport InstallFromZip(
        string zipPath,
        string localExileRoot,
        InstallOptions? options = null)
    {
        if (!File.Exists(zipPath))
            throw new FileNotFoundException("Mod archive not found.", zipPath);

        PackageValidationOptions valOpts = options?.ValidationOptions ?? PackageValidationOptions.Default;

        long zipLen = new FileInfo(zipPath).Length;
        if (valOpts.MaxPackageBytes > 0 && zipLen > valOpts.MaxPackageBytes)
            throw new InvalidDataException($"Mod zip ({zipLen} bytes) exceeds configured limit of {valOpts.MaxPackageBytes} bytes.");

        string tempStage = Path.Combine(Path.GetTempPath(), "waypoint-nativemods-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempStage);
        try
        {
            using (var zip = ZipFile.OpenRead(zipPath))
            {
                var entries = zip.Entries
                    .Select(e => (Entry: e, Name: e.FullName.Replace('\\', '/')))
                    .Where(x => !x.Name.EndsWith('/'))
                    .ToList();

                if (entries.Count == 0)
                    throw new InvalidDataException("Zip archive contains no files.");
                if (valOpts.MaxPackageFiles > 0 && entries.Count > valOpts.MaxPackageFiles)
                    throw new InvalidDataException($"Zip archive exceeds configured limit of {valOpts.MaxPackageFiles} files.");

                // Strip single top-level wrapper directory if present (matching Waypoint ModRepository.Extract)
                string? singlePrefix = null;
                if (entries.All(x => x.Name.Contains('/')))
                {
                    string candidate = entries[0].Name.Split('/')[0] + "/";
                    if (entries.All(x => x.Name.StartsWith(candidate, StringComparison.Ordinal)))
                        singlePrefix = candidate;
                }

                long declaredTotalUncompressed = 0;
                long actualTotalUncompressed = 0;
                var extractedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                byte[] copyBuffer = new byte[81920];
                foreach (var (entry, rawName) in entries)
                {
                    string rel = singlePrefix is not null ? rawName[singlePrefix.Length..] : rawName;
                    if (!DualModPackageValidator.IsSafeRelativeVirtualPath(rel))
                        throw new InvalidDataException($"Zip contains unsafe entry path '{rawName}'.");
                    if (!extractedPaths.Add(rel))
                        throw new InvalidDataException($"Zip contains duplicate entry path '{rel}'.");

                    if (entry.Length < 0)
                        throw new InvalidDataException($"Zip entry '{rawName}' has invalid negative length.");

                    if (valOpts.MaxPackageBytes > 0)
                    {
                        if (entry.Length > valOpts.MaxPackageBytes - declaredTotalUncompressed)
                            throw new InvalidDataException(
                                $"Extracted mod size exceeds configured limit of {valOpts.MaxPackageBytes} bytes.");
                        declaredTotalUncompressed += entry.Length;
                    }

                    string dest = Path.Combine(tempStage, Path.Combine(rel.Split('/')));
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    ExtractEntryWithByteLimit(
                        entry,
                        dest,
                        valOpts.MaxPackageBytes,
                        copyBuffer,
                        ref actualTotalUncompressed);
                }
            }

            return Install(tempStage, localExileRoot, options);
        }
        finally
        {
            try { Directory.Delete(tempStage, recursive: true); } catch { }
        }
    }

    private static void ExtractEntryWithByteLimit(
        ZipArchiveEntry entry,
        string destPath,
        long maxPackageBytes,
        byte[] buffer,
        ref long actualTotalUncompressed)
    {
        using Stream src = entry.Open();
        ExtractStreamWithByteLimit(src, destPath, maxPackageBytes, buffer, ref actualTotalUncompressed);
    }

    internal static void ExtractStreamWithByteLimit(
        Stream src,
        string destPath,
        long maxPackageBytes,
        byte[] buffer,
        ref long actualTotalUncompressed)
    {
        using var dst = new FileStream(destPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        int read;
        while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (maxPackageBytes > 0 && read > maxPackageBytes - actualTotalUncompressed)
            {
                throw new InvalidDataException(
                    $"Extracted mod size exceeds configured limit of {maxPackageBytes} bytes.");
            }
            actualTotalUncompressed += read;

            dst.Write(buffer, 0, read);
        }
    }

    /// <summary>
    /// Installs or cleanly upgrades a dual-side mod from <paramref name="packageDir"/> into <paramref name="localExileRoot"/>.
    /// </summary>
    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Uniform instance service API for Waypoint DI/composition.")]
    public InstallAuditReport Install(
        string packageDir,
        string localExileRoot,
        InstallOptions? options = null)
    {
        options ??= new InstallOptions();
        if (!DualModPackageValidator.IsPhysicalPath(localExileRoot))
            throw new IOException("Redirected LocalExile root paths are not supported.");

        FileStream deploymentLock;
        try
        {
            deploymentLock = OpenDeploymentLock(localExileRoot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            return LockFailureReport(packageDir, ex.Message);
        }

        using var deploymentLockScope = deploymentLock;
        var audit = AuditPackageCore(packageDir, localExileRoot, options, allowAutoNormalizedEncErrors: true);
        if (!audit.Succeeded)
            return audit;

        try
        {
            return StageAndInstall(packageDir, localExileRoot, options, audit);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or JsonException
            or ArgumentException or InvalidOperationException or NotSupportedException or OverflowException)
        {
            return audit with { Succeeded = false, FailureReason = ex.Message };
        }
    }

    private static InstallAuditReport LockFailureReport(string packageDir, string message)
    {
        string modId = Path.GetFileName(Path.TrimEndingDirectorySeparator(packageDir));
        if (string.IsNullOrEmpty(modId)) modId = packageDir;
        string modName = modId;
        string version = "0.0.0";
        bool hasNativeClient = false;
        try
        {
            DualModManifest manifest = DualModManifest.LoadFromFile(Path.Combine(packageDir, "mod.json"));
            modId = manifest.Id;
            modName = manifest.DisplayName;
            version = manifest.Version;
            hasNativeClient = manifest.NativeClient is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException)
        {
        }

        return new InstallAuditReport(
            Succeeded: false,
            IsUpgrade: false,
            PreviousVersion: null,
            ModId: modId,
            ModName: modName,
            Version: version,
            HasNativeClient: hasNativeClient,
            RawAccessRequested: false,
            RawAccessJustification: null,
            ReplacedStockPaths: [],
            AddedOverlayPaths: [],
            CustomOpcodes: [],
            GealBuiltins: [],
            CustomControls: [],
            ContentRegistries: [],
            Validation: new ValidationReport([]),
            Conflicts: [],
            DeployedFiles: [],
            ServerTargetDir: null,
            ClientTargetDir: null,
            BundleFile: null,
            FailureReason: message);
    }

    internal static FileStream OpenDeploymentLock(string localExileRoot)
    {
        string root = Path.GetFullPath(localExileRoot);
        string path = Path.Combine(root, ".lece-deployment.lock");
        if (!DualModPackageValidator.IsPhysicalPath(path))
            throw new IOException("Redirected LocalExile deployment lock paths are not supported.");
        Directory.CreateDirectory(root);
        // Keep the lock file: unlinking it would let another process lock a different file.
        var wait = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException ex) when ((ex.HResult & 0xFFFF) is 11 or 32 or 33 && wait.Elapsed < TimeSpan.FromSeconds(30))
            {
                Thread.Sleep(50);
            }
        }
    }

    private static InstallAuditReport StageAndInstall(string packageDir, string localExileRoot, InstallOptions options,
        InstallAuditReport audit)
    {
        var manifest = DualModManifest.LoadFromFile(Path.Combine(packageDir, "mod.json"));
        string serverRoot = GetServerBinariesRoot(localExileRoot);
        string clientRoot = GetClientModsRoot(localExileRoot);
        string serverTarget = Path.Combine(serverRoot, manifest.Id);
        string? clientTarget = manifest.NativeClient is not null ? Path.Combine(clientRoot, manifest.Id) : null;

        EnsureWithinDirectory(serverTarget, serverRoot);
        if (clientTarget is not null)
            EnsureWithinDirectory(clientTarget, clientRoot);

        using var deployment = new StagedDeployment();
        var deployedFiles = new List<DeployedFileRecord>();
        if (options.DeployServerFiles)
        {
            // Preserve existing user settings.json (and any settings.user.json override file) during an upgrade.
            // Never allow an upgraded package's default settings.json to overwrite customized user values!
            string? preservedSettings = null;
            string? preservedUserOverrides = null;
            string existingSettingsPath = Path.Combine(serverTarget, "settings.json");
            string existingUserOverridesPath = Path.Combine(serverTarget, "settings.user.json");
            if (audit.IsUpgrade)
            {
                if (File.Exists(existingSettingsPath))
                    preservedSettings = File.ReadAllText(existingSettingsPath);
                if (File.Exists(existingUserOverridesPath))
                    preservedUserOverrides = File.ReadAllText(existingUserOverridesPath);
            }

            string serverStaging = deployment.Stage(serverTarget);
            DeployServerFiles(packageDir, manifest, serverStaging);

            string stagedSettingsPath = Path.Combine(serverStaging, "settings.json");
            var utf8NoBom = new UTF8Encoding(false);
            if (File.Exists(stagedSettingsPath))
            {
                string incomingDefaults = File.ReadAllText(stagedSettingsPath);
                // Persist pristine package defaults separately so tools can inspect/reset defaults without clobbering user settings.
                File.WriteAllText(Path.Combine(serverStaging, "settings.defaults.json"), incomingDefaults, utf8NoBom);

                if (preservedSettings is not null)
                {
                    string mergedSettings = MergeUserSettingsOnUpgrade(preservedSettings, incomingDefaults);
                    File.WriteAllText(stagedSettingsPath, mergedSettings, utf8NoBom);
                }
            }
            else if (preservedSettings is not null)
            {
                File.WriteAllText(stagedSettingsPath, preservedSettings, utf8NoBom);
            }

            if (preservedUserOverrides is not null)
            {
                File.WriteAllText(Path.Combine(serverStaging, "settings.user.json"), preservedUserOverrides, utf8NoBom);
            }

            RecordFiles(serverStaging, "server");
        }

        string? deployedBundleFile = null;
        string? clientStaging = null;
        if (manifest.NativeClient is { } nc && clientTarget is not null)
        {
            clientStaging = deployment.Stage(clientTarget);
            deployedBundleFile = DeployClientFiles(packageDir, manifest, nc, clientStaging, options);
            RecordFiles(clientStaging, "client");
        }
        else if (audit.IsUpgrade)
        {
            deployment.Remove(Path.Combine(clientRoot, manifest.Id));
        }

        void RecordFiles(string directory, string area)
        {
            foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                string rel = DualModPackageValidator.NormalizeVirtualPath(Path.GetRelativePath(directory, file));
                deployedFiles.Add(new(rel, area, DualModPackageValidator.ComputeFileSha256(file), new FileInfo(file).Length));
            }
        }

        // Keep final deployment paths in the ledger. Only the merge should read the staged client.
        var ledger = ReadLedger(localExileRoot);
        var updatedMods = ledger.Mods
            .Where(m => !m.Id.Equals(manifest.Id, StringComparison.OrdinalIgnoreCase))
            .ToList();

        updatedMods.Add(new InstalledDualModRecord(
            manifest.Id,
            manifest.DisplayName,
            manifest.Version,
            DateTimeOffset.UtcNow,
            DualModPackageValidator.NormalizeVirtualPath(Path.GetRelativePath(localExileRoot, serverTarget)),
            clientTarget is not null ? DualModPackageValidator.NormalizeVirtualPath(Path.GetRelativePath(localExileRoot, clientTarget)) : null,
            deployedBundleFile,
            manifest.NativeClient?.RawAccess ?? false,
            manifest.NativeClient?.RawAccessJustification,
            manifest.NativeClient?.Replaces ?? [],
            manifest.NativeClient?.Overlays ?? [],
            manifest.NativeClient?.CustomOpcodes ?? [],
            manifest.NativeClient?.GealBuiltins ?? [],
            manifest.NativeClient?.CustomControls ?? [],
            manifest.NativeClient?.ContentRegistries ?? [],
            manifest,
            deployedFiles,
            manifest.NativeClient?.DatPatches ?? []));

        updatedMods = updatedMods.OrderBy(m => m.Id, StringComparer.OrdinalIgnoreCase).ToList();

        string? mergedCacheDigest = ledger.MergedCacheDigest;
        DateTimeOffset? mergedCacheUpdatedUtc = ledger.MergedCacheUpdatedUtc;
        if (options.RebuildMergedCache)
        {
            var mergeMods = updatedMods.Select(m => m.Id == manifest.Id && clientStaging != null
                ? m with { ClientDir = Path.GetRelativePath(localExileRoot, clientStaging) } : m).ToList();
            MergedCacheBuildResult? buildResult = TryRebuildMergedCacheForMods(localExileRoot, mergeMods, options, deployment: deployment);
            if (buildResult is not null)
            {
                mergedCacheDigest = buildResult.Digest;
                mergedCacheUpdatedUtc = buildResult.Built ? DateTimeOffset.UtcNow : null;
            }
        }

        if (options.UpdateModState)
            WriteModStateChoice(serverRoot, manifest.Id, options.EnableOnInstall ?? manifest.Enabled, deployment);
        WriteLedger(localExileRoot, new DeploymentLedger(1, DateTimeOffset.UtcNow, updatedMods, mergedCacheDigest, mergedCacheUpdatedUtc), deployment);
        deployment.Publish();

        return audit with
        {
            Succeeded = true,
            DeployedFiles = deployedFiles,
            BundleFile = deployedBundleFile,
            MergedCacheDigest = mergedCacheDigest,
        };
    }

    /// <summary>
    /// Deterministically rebuilds <c>Client/Mods/.merged-cache/</c> from all currently installed mods'
    /// declared <c>datPatches</c> using <paramref name="source"/> and updates the ledger's recorded digest.
    /// </summary>
    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Uniform instance service API for Waypoint DI/composition.")]
    public MergedCacheBuildResult RebuildMergedCache(string localExileRoot, IDat64Source source)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localExileRoot);
        ArgumentNullException.ThrowIfNull(source);

        using var deploymentLock = OpenDeploymentLock(localExileRoot);
        using var deployment = new StagedDeployment();
        var ledger = ReadLedger(localExileRoot);
        MergedCacheBuildResult result = BuildMergedCacheCore(localExileRoot, ledger.Mods, source, deployment: deployment)
            ?? new MergedCacheBuildResult(false, GetMergedCacheDirectory(localExileRoot), null, [], [], []);
        WriteLedger(
            localExileRoot,
            new DeploymentLedger(
                ledger.SchemaVersion,
                DateTimeOffset.UtcNow,
                ledger.Mods,
                result.Digest,
                result.Built ? DateTimeOffset.UtcNow : null), deployment);
        deployment.Publish();
        return result;
    }

    /// <summary>
    /// Deterministically rebuilds <c>Client/Mods/.merged-cache/</c> from all currently installed mods'
    /// declared <c>datPatches</c>, <c>spritePatches</c>, <c>textPatches</c>, and <c>uiFonts</c> using stock tables/assets in
    /// <paramref name="stockClientDirectory"/> and updates the ledger.
    /// </summary>
    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Uniform instance service API for Waypoint DI/composition.")]
    public MergedCacheBuildResult RebuildMergedCache(string localExileRoot, string stockClientDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localExileRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(stockClientDirectory);
        using var deploymentLock = OpenDeploymentLock(localExileRoot);
        using var deployment = new StagedDeployment();
        var ledger = ReadLedger(localExileRoot);
        using var source = new DirectoryDat64Source(stockClientDirectory);
        MergedCacheBuildResult result = BuildMergedCacheCore(localExileRoot, ledger.Mods, source, stockClientDir: stockClientDirectory, deployment: deployment)
            ?? new MergedCacheBuildResult(false, GetMergedCacheDirectory(localExileRoot), null, [], [], []);
        WriteLedger(
            localExileRoot,
            new DeploymentLedger(
                ledger.SchemaVersion,
                DateTimeOffset.UtcNow,
                ledger.Mods,
                result.Digest,
                result.Built ? DateTimeOffset.UtcNow : null), deployment);
        deployment.Publish();
        return result;
    }

    /// <summary>
    /// Cleanly uninstalls a dual-side mod from both <c>Mods/Binaries/&lt;id&gt;/</c> and <c>Client/Mods/&lt;id&gt;/</c>,
    /// removes it from <c>mod-state.txt</c> and the deployment ledger, updates or cleans <c>.merged-cache/</c>,
    /// and never touches stock client files.
    /// </summary>
    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Uniform instance service API for Waypoint DI/composition.")]
    public UninstallResult Uninstall(string modId, string localExileRoot) =>
        Uninstall(modId, localExileRoot, options: null);

    /// <summary>
    /// Cleanly uninstalls a dual-side mod and rebuilds (or removes) <c>Client/Mods/.merged-cache/</c> using
    /// optional stock source settings from <paramref name="options"/>.
    /// </summary>
    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Uniform instance service API for Waypoint DI/composition.")]
    public UninstallResult Uninstall(string modId, string localExileRoot, InstallOptions? options)
    {
        if (!DualModManifest.IsValidId(modId))
            return new(false, modId, false, false, $"Invalid mod id '{modId}'.");

        string serverRoot = GetServerBinariesRoot(localExileRoot);
        string clientRoot = GetClientModsRoot(localExileRoot);
        string serverDir = Path.Combine(serverRoot, modId);
        string clientDir = Path.Combine(clientRoot, modId);

        EnsureWithinDirectory(serverDir, serverRoot);
        EnsureWithinDirectory(clientDir, clientRoot);

        FileStream deploymentLock;
        try
        {
            deploymentLock = OpenDeploymentLock(localExileRoot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            return new(false, modId, false, false, ex.Message);
        }

        using var deploymentLockScope = deploymentLock;
        var ledger = ReadLedger(localExileRoot);
        var remaining = ledger.Mods
            .Where(m => !m.Id.Equals(modId, StringComparison.OrdinalIgnoreCase))
            .ToList();
        bool wasInLedger = remaining.Count != ledger.Mods.Count;
        string? cacheFailure = null;
        List<DatPatchDocument>? remainingDatPatches = null;
        List<TextAssetPatchDocument>? remainingTextPatches = null;
        if (wasInLedger && (options?.RebuildMergedCache ?? true))
        {
            try
            {
                remainingTextPatches = CollectInstalledModTextPatches(localExileRoot, remaining);
                remainingDatPatches = CollectInstalledModDatPatches(localExileRoot, remaining);
                _ = InstalledAnimations(localExileRoot, remaining);
            }
            catch (Exception ex) when (remainingTextPatches is not null && ex is (FileNotFoundException or InvalidDataException { InnerException: JsonException or InvalidDataException }))
            {
                cacheFailure = ex.Message;
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            {
                return new(false, modId, false, false, ex.Message);
            }
        }

        bool removedServer = false;
        bool removedClient = false;

        try
        {
            using var deployment = new StagedDeployment();

            if (Directory.Exists(serverDir))
            {
                deployment.Remove(serverDir);
                removedServer = true;
            }

            if (Directory.Exists(clientDir))
            {
                deployment.Remove(clientDir);
                removedClient = true;
            }

            if (!removedServer && !removedClient && !wasInLedger)
                return new(false, modId, false, false, $"Mod '{modId}' is not installed.");

            RemoveModStateChoice(serverRoot, modId, deployment);

            if (wasInLedger)
            {
                string? mergedCacheDigest = ledger.MergedCacheDigest;
                DateTimeOffset? mergedCacheUpdatedUtc = ledger.MergedCacheUpdatedUtc;
                if (remainingDatPatches is not null)
                {
                    try
                    {
                        MergedCacheBuildResult? buildResult = TryRebuildMergedCacheForMods(
                            localExileRoot, remaining, options ?? new InstallOptions(), remainingDatPatches, remainingTextPatches, deployment);
                        if (buildResult?.Built != true && remaining.Any(m => m.Manifest.NativeClient?.AnimationPatches.Count > 0))
                            return new(false, modId, false, false, "Cannot rebuild the cache required by remaining animation mods.");
                        mergedCacheDigest = buildResult?.Digest;
                        mergedCacheUpdatedUtc = buildResult?.Built == true ? DateTimeOffset.UtcNow : null;
                    }
                    catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or FileNotFoundException or OverflowException or FormatException)
                    {
                        cacheFailure = ex.Message;
                    }
                }
                if (cacheFailure is not null)
                {
                    // Remaining animation mods need their merged stock assets to keep working.
                    if (remaining.Any(m => m.Manifest.NativeClient?.AnimationPatches.Count > 0))
                        return new(false, modId, false, false, cacheFailure);
                    deployment.Remove(GetMergedCacheDirectory(localExileRoot));
                    mergedCacheDigest = null;
                    mergedCacheUpdatedUtc = null;
                }

                WriteLedger(localExileRoot, new DeploymentLedger(1, DateTimeOffset.UtcNow, remaining, mergedCacheDigest, mergedCacheUpdatedUtc), deployment);
            }

            deployment.Publish();
            return new(true, modId, removedServer, removedClient, cacheFailure is null
                ? $"Uninstalled '{modId}' cleanly."
                : $"Uninstalled '{modId}' and cleared the merged cache: {cacheFailure}");
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or JsonException
            or ArgumentException or InvalidOperationException or NotSupportedException or OverflowException)
        {
            return new(false, modId, false, false, ex.Message);
        }
    }

    /// <summary>Reads <c>Mods/Binaries/mod-state.txt</c> using Waypoint's exact format.</summary>
    public static Dictionary<string, bool> ReadModStateChoices(string serverBinariesRoot)
    {
        var choices = new Dictionary<string, bool>(StringComparer.Ordinal);
        string path = Path.Combine(serverBinariesRoot, ModStateFileName);
        if (!File.Exists(path))
            return choices;

        foreach (string line in File.ReadAllLines(path))
        {
            string[] words = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words is [var id, "on" or "off"] && DualModManifest.IsValidId(id))
                choices[id] = words[1] == "on";
        }
        return choices;
    }

    private static void WriteModStateChoice(string serverBinariesRoot, string id, bool enabled, StagedDeployment deployment)
    {
        Directory.CreateDirectory(serverBinariesRoot);
        string path = Path.Combine(serverBinariesRoot, ModStateFileName);
        var lines = new List<string>();
        if (File.Exists(path))
        {
            foreach (string raw in File.ReadAllLines(path))
            {
                string trimmed = raw.TrimEnd('\r');
                if (trimmed.Length == 0) continue;
                string[] words = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (words is [var other, "on" or "off"] && other == id) continue;
                lines.Add(trimmed);
            }
        }
        lines.Add(id + (enabled ? " on" : " off"));
        File.WriteAllLines(deployment.Stage(path, isFile: true), lines, new UTF8Encoding(false));
    }

    private static void RemoveModStateChoice(string serverBinariesRoot, string id, StagedDeployment deployment)
    {
        string path = Path.Combine(serverBinariesRoot, ModStateFileName);
        if (!File.Exists(path)) return;

        var lines = File.ReadAllLines(path)
            .Select(l => l.TrimEnd('\r'))
            .Where(l => l.Length > 0 && (l.Split(' ', StringSplitOptions.RemoveEmptyEntries) is not [var other, "on" or "off"] || other != id))
            .ToList();

        File.WriteAllLines(deployment.Stage(path, isFile: true), lines, new UTF8Encoding(false));
    }

    /// <summary>
    /// Non-destructively merges a user's existing <c>settings.json</c> with an upgraded package's incoming defaults:
    /// every customized user value is preserved while brand-new keys introduced in the upgrade are added cleanly.
    /// </summary>
    public static string MergeUserSettingsOnUpgrade(string existingUserJson, string incomingDefaultJson)
    {
        ArgumentNullException.ThrowIfNull(existingUserJson);
        ArgumentNullException.ThrowIfNull(incomingDefaultJson);

        try
        {
            JsonNode? existingNode = JsonNode.Parse(existingUserJson);
            JsonNode? incomingNode = JsonNode.Parse(incomingDefaultJson);
            if (existingNode is JsonObject existingObj && incomingNode is JsonObject incomingObj)
            {
                JsonObject merged = DeepMergePreservingExisting(existingObj, incomingObj);
                return merged.ToJsonString(DualModManifest.SerializerOptions);
            }
        }
        catch (JsonException)
        {
            // Never lose user settings if either file is non-standard JSON.
        }

        return existingUserJson;
    }

    private static JsonObject DeepMergePreservingExisting(JsonObject existing, JsonObject incoming)
    {
        var result = new JsonObject();

        // Start with incoming keys so newly added v2 settings are present.
        foreach (var kv in incoming)
        {
            result[kv.Key] = kv.Value?.DeepClone();
        }

        // Overlay all existing user keys recursively so customized user values always win.
        foreach (var kv in existing)
        {
            if (kv.Value is JsonObject existingChild && result[kv.Key] is JsonObject incomingChild)
            {
                result[kv.Key] = DeepMergePreservingExisting(existingChild, incomingChild);
            }
            else
            {
                result[kv.Key] = kv.Value?.DeepClone();
            }
        }

        return result;
    }

    private static void DeployServerFiles(string packageDir, DualModManifest manifest, string serverStaging)
    {
        string payloadDirName = DualModManifest.ResolveNormalizedPayloadDir(manifest.NativeClient).Split('/')[0];

        string? clientAsm = manifest.NativeClient?.Assembly;
        string? bundleFile = manifest.NativeClient?.BundleFile;

        foreach (string file in Directory.EnumerateFiles(packageDir, "*", SearchOption.AllDirectories))
        {
            string rel = DualModPackageValidator.NormalizeVirtualPath(Path.GetRelativePath(packageDir, file));
            string[] parts = rel.Split('/');

            // Exclude build artifacts, client-only payload/assembly/bundle, and README.md (per LocalExile-Mods build-release.ps1)
            if (parts.Any(p => p is "bin" or "obj" or ".git" or ".vs"))
                continue;
            if (parts[0].Equals(payloadDirName, StringComparison.OrdinalIgnoreCase))
                continue;
            if (parts[0].Equals("Client", StringComparison.OrdinalIgnoreCase) && parts.Length > 1)
                continue;
            if (rel.Equals("README.md", StringComparison.OrdinalIgnoreCase))
                continue;
            if (clientAsm is not null && rel.Equals(clientAsm, StringComparison.OrdinalIgnoreCase))
                continue;
            if (bundleFile is not null && rel.Equals(bundleFile, StringComparison.OrdinalIgnoreCase))
                continue;

            string dest = Path.Combine(serverStaging, Path.Combine(parts));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest, overwrite: true);
        }
    }

    private static string? DeployClientFiles(
        string packageDir,
        DualModManifest manifest,
        NativeClientManifest nc,
        string clientStaging,
        InstallOptions options)
    {
        // Copy mod.json into Client/Mods/<id>/ so the managed client host can inspect manifest + RawAccess flags
        File.Copy(Path.Combine(packageDir, "mod.json"), Path.Combine(clientStaging, "mod.json"), overwrite: true);

        // Copy client assembly if shipped in package root (or Client/)
        if (!string.IsNullOrWhiteSpace(nc.Assembly))
        {
            string rootAsm = Path.Combine(packageDir, nc.Assembly);
            string nestedAsm = Path.Combine(packageDir, "Client", nc.Assembly);
            string? foundAsm = File.Exists(rootAsm) ? rootAsm : File.Exists(nestedAsm) ? nestedAsm : null;
            if (foundAsm is not null)
                File.Copy(foundAsm, Path.Combine(clientStaging, nc.Assembly), overwrite: true);
        }

        string sourcePayloadDir = Path.Combine(packageDir, DualModManifest.ResolveNormalizedPayloadDir(nc));

        string? bundleFileName = null;
        if (Directory.Exists(sourcePayloadDir))
        {
            if (options.DeployLooseOverlays || nc.DatPatches.Count > 0 || nc.TextPatches.Count > 0
                || nc.AnimationPatches.Count > 0 || nc.ShaderNodes is { Count: > 0 })
            {
                string filesDest = Path.Combine(clientStaging, "files");
                Directory.CreateDirectory(filesDest);
                var declaredPatchFiles = new HashSet<string>(
                    nc.DatPatches.Concat(nc.TextPatches)
                        .Concat((nc.ShaderNodes ?? new Dictionary<string, IReadOnlyList<string>>())
                            .Values.SelectMany(v => v ?? []))
                        .Select(DualModPackageValidator.NormalizeVirtualPath),
                    StringComparer.OrdinalIgnoreCase);

                var animationFiles = new List<string>();
                DualModPackageValidator.LoadAnimations(sourcePayloadDir, manifest, animationFiles);
                foreach (string file in animationFiles)
                    declaredPatchFiles.Add(DualModPackageValidator.NormalizeVirtualPath(Path.GetRelativePath(sourcePayloadDir, file)));

                foreach (string srcFile in Directory.EnumerateFiles(sourcePayloadDir, "*", SearchOption.AllDirectories))
                {
                    string rawRel = DualModPackageValidator.NormalizeVirtualPath(Path.GetRelativePath(sourcePayloadDir, srcFile));
                    if (!options.DeployLooseOverlays && !declaredPatchFiles.Contains(rawRel))
                    {
                        continue;
                    }

                    string rel = rawRel.ToLowerInvariant();
                    string dest = Path.Combine(filesDest, Path.Combine(rel.Split('/')));
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);

                    // Encode text overlays (.ui, .ot, .it, etc. with BOM; .sm, .mat, .amd without BOM) to UTF-16LE CRLF as 3.29 expects!
                    if (ModBundlePacker.IsClientTextExtension(rel))
                    {
                        string text = DualModPackageValidator.ReadTextAutoEncoding(srcFile);
                        byte[] encoded = ModBundlePacker.IsClientTextNoBomExtension(rel)
                            ? ModBundlePacker.EncodeClientTextNoBom(text)
                            : ModBundlePacker.EncodeClientText(text);
                        File.WriteAllBytes(dest, encoded);
                    }
                    else
                    {
                        File.Copy(srcFile, dest, overwrite: true);
                    }
                }
            }

            if (options.PackClientBundle)
            {
                var packed = ModBundlePacker.Pack(
                    manifest.Id,
                    manifest.Version,
                    sourcePayloadDir,
                    clientStaging,
                    encodeTextAsUtf16Le: true,
                    compression: options.BundleCompression);
                bundleFileName = packed.Manifest.BundleFile;
            }
        }
        else if (!string.IsNullOrWhiteSpace(nc.BundleFile))
        {
            string prebuiltBundle = Path.Combine(packageDir, nc.BundleFile);
            if (File.Exists(prebuiltBundle))
            {
                File.Copy(prebuiltBundle, Path.Combine(clientStaging, Path.GetFileName(nc.BundleFile)), overwrite: true);
                bundleFileName = Path.GetFileName(nc.BundleFile);
                string prebuiltManifest = Path.Combine(packageDir, "manifest.json");
                if (File.Exists(prebuiltManifest))
                    File.Copy(prebuiltManifest, Path.Combine(clientStaging, "manifest.json"), overwrite: true);
            }
        }

        return bundleFileName;
    }

    private static void WriteLedger(string localExileRoot, DeploymentLedger ledger, StagedDeployment? deployment = null)
    {
        string clientRoot = GetClientModsRoot(localExileRoot);
        Directory.CreateDirectory(clientRoot);
        string path = GetLedgerPath(localExileRoot);
        string tmp = deployment?.Stage(path, isFile: true) ?? path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(ledger, DualModManifest.SerializerOptions), new UTF8Encoding(false));
        if (deployment == null) File.Move(tmp, path, overwrite: true);
    }

    // All staging and backup paths are siblings of their targets, so publication only uses renames.
    private sealed class StagedDeployment : IDisposable
    {
        private readonly List<(string Target, string? Staging, bool File)> changes = [];
        private readonly Stack<(string From, string To, bool File)> undo = new();

        public string Stage(string target, bool isFile = false)
        {
            string parent = Path.GetDirectoryName(target)!;
            Directory.CreateDirectory(parent);
            string path = Path.Combine(parent, $".staging-{Guid.NewGuid():N}");
            changes.Add((target, path, isFile));
            if (!isFile) Directory.CreateDirectory(path);
            return path;
        }

        public void Remove(string target)
        {
            // A failed merge may already have staged a partial cache. Never publish it.
            if (changes.Count > 0 && changes[^1].Target == target && changes[^1].Staging is { } staging)
            {
                Cleanup(staging, false);
                changes.RemoveAt(changes.Count - 1);
            }
            changes.Add((target, null, false));
        }

        public void Publish()
        {
            var backups = new List<(string Path, bool File)>();
            try
            {
                foreach (var (target, staging, file) in changes)
                {
                    if (file ? File.Exists(target) : Directory.Exists(target))
                    {
                        string backup = Path.Combine(Path.GetDirectoryName(target)!, $".prev-{Guid.NewGuid():N}");
                        Move(target, backup, file);
                        undo.Push((backup, target, file));
                        backups.Add((backup, file));
                    }
                    if (staging != null)
                    {
                        Move(staging, target, file);
                        undo.Push((target, staging, file));
                    }
                }
            }
            catch (Exception publishError)
            {
                while (undo.TryPop(out var step))
                {
                    try { Move(step.From, step.To, step.File); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
                var remainingBackups = backups
                    .Where(b => b.File ? File.Exists(b.Path) : Directory.Exists(b.Path))
                    .Select(b => b.Path)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
                if (remainingBackups.Length > 0)
                {
                    throw new IOException(
                        $"{publishError.Message} Previous files remain at: {string.Join(", ", remainingBackups)}.",
                        publishError);
                }
                throw;
            }
            undo.Clear();
            foreach (var (path, file) in backups) Cleanup(path, file);
        }

        private static void Move(string from, string to, bool file)
        {
            if (file) File.Move(from, to);
            else Directory.Move(from, to);
        }

        private static void Cleanup(string path, bool file)
        {
            try
            {
                if (file) File.Delete(path);
                else if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        public void Dispose()
        {
            while (undo.TryPop(out var step))
            {
                try { Move(step.From, step.To, step.File); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            foreach (var (_, staging, file) in changes)
                if (staging != null) Cleanup(staging, file);
        }
    }

    private static MergedCacheBuildResult ClearMergedCache(string path, StagedDeployment? deployment)
    {
        if (deployment != null) deployment.Remove(path);
        else if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        return new(false, path, null, [], [], []);
    }

    private static MergedCacheBuildResult? TryRebuildMergedCacheForMods(
        string localExileRoot,
        IReadOnlyList<InstalledDualModRecord> installedMods,
        InstallOptions options,
        List<DatPatchDocument>? preloadedPatches = null,
        List<TextAssetPatchDocument>? preloadedTextPatches = null,
        StagedDeployment? deployment = null)
    {
        var patches = preloadedPatches ?? CollectInstalledModDatPatches(localExileRoot, installedMods);
        var spritePatches = CollectInstalledModSpritePatches(installedMods);
        var textPatches = preloadedTextPatches ?? CollectInstalledModTextPatches(localExileRoot, installedMods);
        var uiFonts = CollectInstalledModUiFonts(installedMods);
        var shaderNodes = CollectInstalledModShaderNodes(localExileRoot, installedMods);
        string mergedCacheDir = GetMergedCacheDirectory(localExileRoot);

        if (patches.Count == 0 && spritePatches.Count == 0 && textPatches.Count == 0 && uiFonts.Count == 0 &&
            shaderNodes.Count == 0 &&
            !installedMods.Any(m => m.Manifest.NativeClient?.AnimationPatches.Count > 0))
        {
            return ClearMergedCache(mergedCacheDir, deployment);
        }

        string? stockDir = ResolveStockClientDirectory(localExileRoot, options.StockClientDirectory);

        if (shaderNodes.Count > 0 && stockDir is null)
        {
            throw new InvalidDataException(
                "Cannot merge nativeClient.shaderNodes: no stock client directory containing target .ffx files " +
                "was found. Pass InstallOptions.StockClientDirectory or rebuild with " +
                "RebuildMergedCache(localExileRoot, stockClientDirectory).");
        }

        if (patches.Count > 0 || installedMods.Any(m => m.Manifest.NativeClient?.AnimationPatches.Count > 0))
        {
            if (options.Dat64Source is not null)
            {
                return BuildMergedCacheCore(
                    localExileRoot, installedMods, options.Dat64Source, patches, spritePatches, textPatches,
                    stockDir, uiFonts, deployment, shaderNodes);
            }

            if (stockDir is null)
            {
                if (uiFonts.Count > 0 && TryReadInstalledUiSettingsOverride(localExileRoot, installedMods, out _) is null)
                {
                    throw new InvalidDataException(
                        "Cannot merge nativeClient.uiFonts into Metadata/UI/UISettings.xml: " +
                        "no stock client directory containing Metadata/UI/UISettings.xml was found. " +
                        "Pass InstallOptions.StockClientDirectory or rebuild with RebuildMergedCache(localExileRoot, stockClientDirectory).");
                }

                return ClearMergedCache(mergedCacheDir, deployment);
            }

            using var dirSource = new DirectoryDat64Source(stockDir);
            return BuildMergedCacheCore(
                localExileRoot, installedMods, dirSource, patches, spritePatches, textPatches,
                stockDir, uiFonts, deployment, shaderNodes);
        }

        // Sprite-only, text-patch-only, uiFonts-only, or shaderNodes-only merged cache (no .datc64 source required).
        return BuildMergedCacheCore(
            localExileRoot, installedMods, source: null, patches, spritePatches, textPatches,
            stockDir, uiFonts, deployment, shaderNodes);
    }

    private static MergedCacheBuildResult? BuildMergedCacheCore(
        string localExileRoot,
        IReadOnlyList<InstalledDualModRecord> installedMods,
        IDat64Source? source,
        List<DatPatchDocument>? preloadedPatches = null,
        List<ModSpriteSheetPatch>? preloadedSpritePatches = null,
        List<TextAssetPatchDocument>? preloadedTextPatches = null,
        string? stockClientDir = null,
        List<UiFontSettingsEntry>? preloadedUiFonts = null,
        StagedDeployment? deployment = null,
        List<ShaderNodeSnippet>? preloadedShaderNodes = null)
    {
        List<DatPatchDocument> patches = preloadedPatches ?? CollectInstalledModDatPatches(localExileRoot, installedMods);
        List<ModSpriteSheetPatch> spritePatches = preloadedSpritePatches ?? CollectInstalledModSpritePatches(installedMods);
        List<TextAssetPatchDocument> textPatches = preloadedTextPatches ?? CollectInstalledModTextPatches(localExileRoot, installedMods);
        List<UiFontSettingsEntry> uiFonts = preloadedUiFonts ?? CollectInstalledModUiFonts(installedMods);
        List<ShaderNodeSnippet> shaderNodes =
            preloadedShaderNodes ?? CollectInstalledModShaderNodes(localExileRoot, installedMods);
        string clientRoot = GetClientModsRoot(localExileRoot);
        string mergedCacheDir = GetMergedCacheDirectory(localExileRoot);
        EnsureWithinDirectory(mergedCacheDir, clientRoot);

        if (patches.Count == 0 && spritePatches.Count == 0 && textPatches.Count == 0 && uiFonts.Count == 0 &&
            shaderNodes.Count == 0 &&
            !installedMods.Any(m => m.Manifest.NativeClient?.AnimationPatches.Count > 0))
        {
            return ClearMergedCache(mergedCacheDir, deployment);
        }

        if (uiFonts.Count > 0 &&
            textPatches.Any(t => DualModPackageValidator.NormalizeVirtualPath(t.TargetPath)
                .Equals(UiFontSettingsPatcher.UiSettingsVirtualPath, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException(
                $"Cannot combine nativeClient.uiFonts with a nativeClient.textPatches document targeting '{UiFontSettingsPatcher.UiSettingsVirtualPath}'.");
        }

        string? effectiveStockDir = stockClientDir ?? ResolveStockClientDirectory(localExileRoot, configuredStockDir: null);

        Directory.CreateDirectory(clientRoot);
        var includedMods = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var overlays = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

        if (spritePatches.Count > 0)
        {
            // Never fall back to empty stock bytes — doing so would wipe out all ~19,500 stock PoE UI sprites!
            byte[]? stockUiImages = TryReadStockAsset(effectiveStockDir, SpriteSheetMerger.UiImagesVirtualPath);
            if (stockUiImages is not null)
            {
                SpriteSheetMergeResult spriteResult = SpriteSheetMerger.Merge(
                    stockUiImages,
                    spritePatches,
                    allowOverrideStock: false);
                foreach (ModSpriteSheetPatch sp in spritePatches) includedMods.Add(sp.ModId);
                overlays.Add(SpriteSheetMerger.UiImagesVirtualPath, spriteResult.EncodedBytes);
            }
            else
            {
                System.Diagnostics.Trace.TraceWarning(
                    $"[Waypoint] Skipped spritePatches merge: stock '{SpriteSheetMerger.UiImagesVirtualPath}' " +
                    $"not found (stockClientDir='{effectiveStockDir ?? "<null>"}').");
            }
        }

        if (textPatches.Count > 0)
        {
            foreach (var group in textPatches.GroupBy(t => DualModPackageValidator.NormalizeVirtualPath(t.TargetPath), StringComparer.OrdinalIgnoreCase))
            {
                if (!DualModPackageValidator.IsSafeRelativeVirtualPath(group.Key))
                {
                    continue;
                }

                byte[]? stockBytes = TryReadStockAsset(effectiveStockDir, group.Key);
                if (stockBytes is null)
                {
                    System.Diagnostics.Trace.TraceWarning(
                        $"[Waypoint] Skipped textPatches for '{group.Key}': stock file not found " +
                        $"(stockClientDir='{effectiveStockDir ?? "<null>"}').");
                    continue;
                }

                TextAssetPatchResult txtRes = TextAssetPatcher.Apply(group.Key, stockBytes, group.ToList());
                foreach (TextAssetPatchDocument doc in group) includedMods.Add(doc.ModId);
                overlays[txtRes.VirtualPath] = txtRes.EncodedBytes;
            }
        }

        if (uiFonts.Count > 0)
        {
            byte[]? baseUiSettings = TryReadInstalledUiSettingsOverride(
                localExileRoot, installedMods, out string? uiSettingsOwner);
            if (baseUiSettings is not null && !string.IsNullOrEmpty(uiSettingsOwner))
            {
                includedMods.Add(uiSettingsOwner);
            }

            baseUiSettings ??= TryReadStockAsset(effectiveStockDir, UiFontSettingsPatcher.UiSettingsVirtualPath);
            if (baseUiSettings is null)
            {
                string reason = string.IsNullOrWhiteSpace(effectiveStockDir)
                    ? "no stock client directory containing Metadata/UI/UISettings.xml was found"
                    : $"stock client directory '{effectiveStockDir}' does not contain a readable Metadata/UI/UISettings.xml";
                throw new InvalidDataException(
                    $"Cannot merge nativeClient.uiFonts into Metadata/UI/UISettings.xml: {reason}. " +
                    "Pass InstallOptions.StockClientDirectory or rebuild with RebuildMergedCache(localExileRoot, stockClientDirectory).");
            }

            UiFontSettingsMergeResult fontResult = UiFontSettingsPatcher.Merge(
                baseUiSettings,
                uiFonts);
            foreach (UiFontSettingsEntry entry in uiFonts) includedMods.Add(entry.ModId);
            overlays[UiFontSettingsPatcher.UiSettingsVirtualPath] = fontResult.EncodedBytes;
        }

        var animations = InstalledAnimations(localExileRoot, installedMods);
        if (animations.Count > 0)
        {
            using var fallback = source is not DirectoryDat64Source && stockClientDir != null
                ? new DirectoryDat64Source(stockClientDir) : null;
            IDat64Source stock = fallback ?? source ??
                throw new InvalidDataException("Animation patches require stock character assets.");
            foreach (var pair in AnimationPatchMerger.Merge(stock, animations))
                if (!overlays.TryAdd(pair.Key, pair.Value))
                    throw new InvalidDataException($"Conflicting animation overlay '{pair.Key}'.");
            foreach (var input in animations) includedMods.Add(input.Document.ModId);
        }

        if (shaderNodes.Count > 0)
        {
            IReadOnlyList<CrossModConflict> shaderConflicts =
                DualModPackageValidator.DetectShaderNodeConflicts(shaderNodes);
            if (shaderConflicts.Count > 0)
            {
                throw new InvalidDataException(string.Join("; ", shaderConflicts.Select(c => c.Message)));
            }

            foreach (var group in shaderNodes.GroupBy(
                s => ShaderNodeMerger.NormalizeTargetPath(s.TargetPath),
                StringComparer.OrdinalIgnoreCase))
            {
                if (!ShaderNodeMerger.IsValidTargetNodePath(group.Key))
                {
                    throw new InvalidDataException($"Invalid shaderNodes target path '{group.Key}'.");
                }

                byte[]? stockBytes = TryReadStockAsset(effectiveStockDir, group.Key);
                if (stockBytes is null)
                {
                    string reason = string.IsNullOrWhiteSpace(effectiveStockDir)
                        ? $"no stock client directory containing '{group.Key}' was found"
                        : $"stock client directory '{effectiveStockDir}' does not contain a readable '{group.Key}'";
                    throw new InvalidDataException(
                        $"Cannot merge nativeClient.shaderNodes into '{group.Key}': {reason}. " +
                        "Pass InstallOptions.StockClientDirectory or rebuild with " +
                        "RebuildMergedCache(localExileRoot, stockClientDirectory).");
                }

                ShaderNodeMergeResult merged = ShaderNodeMerger.Merge(group.Key, stockBytes, group.ToList());
                foreach (ShaderNodeSnippet snippet in group) includedMods.Add(snippet.ModId);
                if (!overlays.TryAdd(merged.TargetPath, merged.EncodedBytes))
                {
                    throw new InvalidDataException($"Conflicting shaderNodes overlay '{merged.TargetPath}'.");
                }
            }
        }

        if ((patches.Count == 0 || source is null) && overlays.Count == 0)
        {
            return ClearMergedCache(mergedCacheDir, deployment);
        }

        // Publish all generated assets together so the manifest also covers text and sprite edits.
        var options = new MergeOptions
        {
            AdditionalOverlays = overlays,
            OverlayMods = includedMods.ToArray(),
            PreferredPrimaryLocale = LeceCacheBridge.ResolvePrimaryLocale(),
        };
        using var standalone = deployment == null ? new StagedDeployment() : null;
        string stagingDir = (deployment ?? standalone!).Stage(mergedCacheDir);
        var result = DatPatchMerger.Merge(source ?? new InMemoryDat64Source(new Dictionary<string, byte[]>()),
            source is null ? [] : patches, outputDirectory: stagingDir, options: options);
        standalone?.Publish();

        return new MergedCacheBuildResult(
            Built: true,
            MergedCacheDirectory: mergedCacheDir,
            Digest: result.RowMap.Digest,
            IncludedMods: result.RowMap.Mods.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
            MergedTables: result.MergedTables.Keys.Order(StringComparer.Ordinal).ToArray(),
            GeneratedOverlays: result.GeneratedOverlays.Keys.Order(StringComparer.Ordinal).ToArray());
    }

    private static List<AnimationPatchInput> InstalledAnimations(string root, IEnumerable<InstalledDualModRecord> mods)
    {
        var inputs = new List<AnimationPatchInput>();
        foreach (var mod in mods.Where(m => m.Manifest.NativeClient?.AnimationPatches.Count > 0))
        {
            string dir = string.IsNullOrWhiteSpace(mod.ClientDir) ? Path.Combine(GetClientModsRoot(root), mod.Id)
                : Path.Combine(root, mod.ClientDir.Replace('\\', '/'));
            EnsureWithinDirectory(dir, GetClientModsRoot(root));
            inputs.AddRange(DualModPackageValidator.LoadAnimations(Path.Combine(dir, "files"), mod.Manifest));
        }
        return inputs;
    }

    private static List<ModSpriteSheetPatch> CollectInstalledModSpritePatches(IReadOnlyList<InstalledDualModRecord> installedMods)
    {
        var result = new List<ModSpriteSheetPatch>();
        foreach (InstalledDualModRecord mod in installedMods.OrderBy(m => m.Id, StringComparer.OrdinalIgnoreCase))
        {
            IReadOnlyList<SpritePatchDeclaration>? decls = mod.Manifest.NativeClient?.SpritePatches;
            if (decls is { Count: > 0 })
            {
                result.Add(new ModSpriteSheetPatch(
                    mod.Id,
                    decls.Select(d => new SpriteSheetEntry(d.Name, d.Texture, d.X1, d.Y1, d.X2, d.Y2)).ToArray()));
            }
        }

        return result;
    }

    private static T ReadInstalledPatch<T>(string exactPath, string lowerPath, Func<string, T> read)
    {
        if (exactPath != lowerPath && ResolveCompleteOnDiskPath(exactPath, lowerPath) is { } onDiskPath)
        {
            return read(onDiskPath);
        }

        try { return read(exactPath); }
        catch (Exception ex) when (exactPath != lowerPath && ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return read(lowerPath);
        }
    }

    private static string? ResolveCompleteOnDiskPath(string exactPath, string lowerPath)
    {
        char[] seps = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];
        string[] exactParts = exactPath.Split(seps, StringSplitOptions.RemoveEmptyEntries);
        string[] lowerParts = lowerPath.Split(seps, StringSplitOptions.RemoveEmptyEntries);
        if (exactParts.Length != lowerParts.Length || exactParts.Length == 0)
            return null;

        int common = 0;
        while (common < exactParts.Length && string.Equals(exactParts[common], lowerParts[common], StringComparison.Ordinal))
            common++;

        string prefix = Path.GetPathRoot(exactPath) ?? "";
        int start = 0;
        if (!string.IsNullOrEmpty(prefix) && exactParts.Length > 0
            && string.Equals(exactParts[0], prefix.TrimEnd(seps), StringComparison.Ordinal))
        {
            start = 1;
        }
        for (int i = start; i < common; i++)
            prefix = string.IsNullOrEmpty(prefix) ? exactParts[i] : Path.Combine(prefix, exactParts[i]);

        bool? exactExists = ExactTailExistsOnDisk(prefix, exactParts, common);
        if (exactExists is null)
            return null;
        if (exactExists.Value)
            return exactPath;
        return ExactTailExistsOnDisk(prefix, lowerParts, common) == true ? lowerPath : null;
    }

    private static bool? ExactTailExistsOnDisk(string prefix, string[] parts, int startIndex)
    {
        string current = prefix;
        for (int i = startIndex; i < parts.Length; i++)
        {
            if (string.IsNullOrEmpty(current) || !Directory.Exists(current))
                return false;

            string? match = null;
            try
            {
                foreach (string entry in Directory.EnumerateFileSystemEntries(current))
                {
                    if (string.Equals(Path.GetFileName(entry), parts[i], StringComparison.Ordinal))
                    {
                        match = entry;
                        break;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }

            if (match is null)
                return false;
            current = match;
        }

        return File.Exists(current);
    }

    private static List<ShaderNodeSnippet> CollectInstalledModShaderNodes(
        string localExileRoot,
        IReadOnlyList<InstalledDualModRecord> installedMods)
    {
        var snippets = new List<ShaderNodeSnippet>();
        foreach (InstalledDualModRecord installed in installedMods.OrderBy(m => m.Id, StringComparer.OrdinalIgnoreCase))
        {
            IReadOnlyDictionary<string, IReadOnlyList<string>>? shaderNodes =
                installed.Manifest.NativeClient?.ShaderNodes;
            if (shaderNodes is not { Count: > 0 })
            {
                continue;
            }

            string clientModDir = !string.IsNullOrWhiteSpace(installed.ClientDir)
                ? Path.Combine(localExileRoot, Path.Combine(installed.ClientDir.Replace('\\', '/').Split('/')))
                : Path.Combine(GetClientModsRoot(localExileRoot), installed.Id);
            string filesDir = Path.Combine(clientModDir, "files");

            var orderedShaderNodes = shaderNodes.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase);
            foreach (var (targetPath, snippetPaths) in orderedShaderNodes)
            {
                if (!ShaderNodeMerger.IsValidTargetNodePath(targetPath))
                {
                    throw new InvalidDataException(
                        $"Mod '{installed.Id}' declares invalid shaderNodes target '{targetPath}'.");
                }

                string normalizedTarget = ShaderNodeMerger.NormalizeTargetPath(targetPath);
                foreach (string rawRel in snippetPaths ?? [])
                {
                    if (!DualModPackageValidator.IsSafeRelativeVirtualPath(rawRel))
                    {
                        throw new InvalidDataException(
                            $"Mod '{installed.Id}' declares unsafe shaderNodes snippet path '{rawRel}'.");
                    }

                    string normalized = DualModPackageValidator.NormalizeVirtualPath(rawRel);
                    string exactPath = Path.Combine(filesDir, Path.Combine(normalized.Split('/')));
                    string lowerPath = Path.Combine(filesDir, Path.Combine(normalized.ToLowerInvariant().Split('/')));
                    string content = ReadInstalledPatch(
                        exactPath,
                        lowerPath,
                        p => ClientTextEncoding.DecodeText(File.ReadAllBytes(p)));
                    snippets.Add(new ShaderNodeSnippet(installed.Id, normalizedTarget, normalized, content));
                }
            }
        }

        return snippets;
    }

    private static List<TextAssetPatchDocument> CollectInstalledModTextPatches(
        string localExileRoot,
        IReadOnlyList<InstalledDualModRecord> installedMods)
    {
        var docs = new List<TextAssetPatchDocument>();
        foreach (InstalledDualModRecord installed in installedMods.OrderBy(m => m.Id, StringComparer.OrdinalIgnoreCase))
        {
            IReadOnlyList<string>? patchPaths = installed.Manifest.NativeClient?.TextPatches;
            if (patchPaths is not { Count: > 0 })
            {
                continue;
            }

            string clientModDir = !string.IsNullOrWhiteSpace(installed.ClientDir)
                ? Path.Combine(localExileRoot, Path.Combine(installed.ClientDir.Replace('\\', '/').Split('/')))
                : Path.Combine(GetClientModsRoot(localExileRoot), installed.Id);
            string filesDir = Path.Combine(clientModDir, "files");

            foreach (string rawRel in patchPaths)
            {
                string normalized = DualModPackageValidator.NormalizeVirtualPath(rawRel);
                string exactPath = Path.Combine(filesDir, Path.Combine(normalized.Split('/')));
                string lowerPath = Path.Combine(filesDir, Path.Combine(normalized.ToLowerInvariant().Split('/')));
                docs.Add(ReadInstalledPatch(exactPath, lowerPath, TextAssetPatchDocument.LoadFromFile));
            }
        }

        return docs;
    }

    private static List<UiFontSettingsEntry> CollectInstalledModUiFonts(IReadOnlyList<InstalledDualModRecord> installedMods)
    {
        var entries = new List<UiFontSettingsEntry>();
        foreach (InstalledDualModRecord installed in installedMods.OrderBy(m => m.Id, StringComparer.OrdinalIgnoreCase))
        {
            IReadOnlyList<UiFontDeclaration>? fonts = installed.Manifest.NativeClient?.UiFonts;
            if (fonts is not { Count: > 0 })
            {
                continue;
            }

            foreach (UiFontDeclaration font in fonts)
            {
                if (font is null)
                {
                    continue;
                }

                entries.Add(new UiFontSettingsEntry(
                    installed.Id,
                    font.Id,
                    font.Typeface,
                    font.File,
                    font.Size,
                    font.Style,
                    font.Bold,
                    font.Italic,
                    font.TypefaceId));
            }
        }

        return entries;
    }

    private static byte[]? TryReadStockAsset(string? stockClientDir, string virtualPath)
    {
        if (string.IsNullOrWhiteSpace(stockClientDir) || !Directory.Exists(stockClientDir))
        {
            return null;
        }

        string normalized = DualModPackageValidator.NormalizeVirtualPath(virtualPath);
        if (!DualModPackageValidator.IsSafeRelativeVirtualPath(normalized))
        {
            return null;
        }

        string directPath = Path.Combine(stockClientDir, Path.Combine(normalized.Split('/')));
        if (File.Exists(directPath))
        {
            return File.ReadAllBytes(directPath);
        }

        string lowerPath = Path.Combine(stockClientDir, Path.Combine(normalized.ToLowerInvariant().Split('/')));
        if (File.Exists(lowerPath))
        {
            return File.ReadAllBytes(lowerPath);
        }

        using (var looseSource = new DirectoryDat64Source(stockClientDir))
        {
            if (looseSource.FindLooseAsset(normalized) is { } loosePath)
            {
                return File.ReadAllBytes(loosePath);
            }
        }

        string ggpkPath = Path.Combine(stockClientDir, "Content.ggpk");
        if (File.Exists(ggpkPath))
        {
            try
            {
                using GgpkReader ggpk = GgpkReader.Open(ggpkPath);
                if (ggpk.TryReadFile(normalized, out byte[] data))
                {
                    return data;
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException)
            {
            }
        }

        string indexPath = Path.Combine(stockClientDir, "Bundles2", "_.index.bin");
        if (File.Exists(indexPath))
        {
            try
            {
                using Bundles2Reader bundles = Bundles2Reader.Open(stockClientDir);
                if (bundles.TryReadFile(normalized, out byte[] data))
                {
                    return data;
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException)
            {
            }
        }

        return null;
    }

    private static string? ResolveStockClientDirectory(string localExileRoot, string? configuredStockDir)
    {
        if (!string.IsNullOrWhiteSpace(configuredStockDir) && Directory.Exists(configuredStockDir))
        {
            return configuredStockDir;
        }

        string defaultClientDir = Path.Combine(localExileRoot, "Client");
        if (Directory.Exists(defaultClientDir) &&
            (File.Exists(Path.Combine(defaultClientDir, "Content.ggpk")) ||
             File.Exists(Path.Combine(defaultClientDir, "Bundles2", "_.index.bin")) ||
             LeceCacheBridge.HasLooseRigs(defaultClientDir) ||
             LeceCacheBridge.HasLooseShaderNodes(defaultClientDir) ||
             Directory.Exists(Path.Combine(defaultClientDir, "Data")) ||
             File.Exists(Path.Combine(defaultClientDir, "Metadata", "UI", "UISettings.xml")) ||
             File.Exists(Path.Combine(defaultClientDir, "metadata", "ui", "uisettings.xml"))))
        {
            return defaultClientDir;
        }

        return null;
    }

    private static List<DatPatchDocument> CollectInstalledModDatPatches(
        string localExileRoot,
        IReadOnlyList<InstalledDualModRecord> installedMods)
    {
        var patches = new List<DatPatchDocument>();
        foreach (InstalledDualModRecord mod in installedMods.OrderBy(m => m.Id, StringComparer.OrdinalIgnoreCase))
        {
            // Manifest-only aliases reserve hashes even when this mod has no DAT files.
            if (mod.DatPatches is not { Count: > 0 } && mod.Manifest.NativeClient?.DatPatches.Count is not > 0 &&
                mod.Manifest.NativeClient?.ActionAliases is not { Count: > 0 })
                continue;
            if (TryLoadInstalledModDatPatch(localExileRoot, mod, required: true) is { } doc)
            {
                patches.Add(doc);
            }
        }

        return patches;
    }

    private static DatPatchDocument? TryLoadInstalledModDatPatch(string localExileRoot, InstalledDualModRecord installed, bool required = false)
    {
        IReadOnlyList<string> patchPaths = installed.DatPatches is { Count: > 0 }
            ? installed.DatPatches
            : (installed.Manifest.NativeClient?.DatPatches ?? []);

        if (patchPaths.Count == 0)
        {
            return ConsolidateModDatPatches(installed.Id, installed.Manifest.Depends, [], installed.Manifest.NativeClient?.ActionAliases);
        }

        string clientModDir = !string.IsNullOrWhiteSpace(installed.ClientDir)
            ? Path.Combine(localExileRoot, Path.Combine(installed.ClientDir.Replace('\\', '/').Split('/')))
            : Path.Combine(GetClientModsRoot(localExileRoot), installed.Id);

        string filesDir = Path.Combine(clientModDir, "files");
        var docs = new List<DatPatchDocument>();
        foreach (string rawRel in patchPaths)
        {
            string normalized = DualModPackageValidator.NormalizeVirtualPath(rawRel);
            string exactPath = Path.Combine(filesDir, Path.Combine(normalized.Split('/')));
            string lowerPath = Path.Combine(filesDir, Path.Combine(normalized.ToLowerInvariant().Split('/')));
            DatPatchDocument doc;
            try
            {
                doc = ReadInstalledPatch(exactPath, lowerPath, DatPatchDocument.LoadFromFile);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                if (required)
                    throw new FileNotFoundException($"Missing DAT patch '{normalized}' from installed mod '{installed.Id}'.", ex);
                continue;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException or ArgumentException)
            {
                throw new InvalidDataException($"Cannot read DAT patch '{normalized}' from installed mod '{installed.Id}': {ex.Message}", ex);
            }

            if (doc.Tables.FirstOrDefault(table => Dat64SchemaRegistry.IsOfflineOnlyPatch(table.Key, table.Value)).Key is { } offlineTable)
            {
                throw new InvalidDataException(
                    $"DAT patch '{normalized}' from installed mod '{installed.Id}' declares offline-only table '{offlineTable}'.");
            }

            docs.Add(doc);
        }

        return ConsolidateModDatPatches(installed.Id, installed.Manifest.Depends, docs, installed.Manifest.NativeClient?.ActionAliases);
    }

    private static DatPatchDocument? TryLoadPackageDatPatch(string packageDir, DualModManifest manifest)
    {
        NativeClientManifest? nc = manifest.NativeClient;
        if (nc is null)
        {
            return null;
        }

        string payloadDir = Path.Combine(packageDir, DualModManifest.ResolveNormalizedPayloadDir(nc));
        var docs = new List<DatPatchDocument>();

        foreach (string rawRel in nc.DatPatches)
        {
            string normalized = DualModPackageValidator.NormalizeVirtualPath(rawRel);
            string fullPath = Path.Combine(payloadDir, Path.Combine(normalized.Split('/')));
            if (!File.Exists(fullPath))
            {
                continue;
            }

            try
            {
                docs.Add(DatPatchDocument.LoadFromFile(fullPath));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException)
            {
                // Validation diagnostics already report syntax errors.
            }
        }

        return ConsolidateModDatPatches(manifest.Id, manifest.Depends, docs, nc.ActionAliases);
    }

    /// <summary>Combine a single mod's ordered patch files before cross-table reservation.</summary>
    public static DatPatchDocument? ConsolidateModDatPatches(
        string modId,
        IReadOnlyList<string> manifestDepends,
        IReadOnlyList<DatPatchDocument> docs,
        IReadOnlyList<LocalExile.Client.Sdk.Engine.ActionAliasDeclaration>? manifestAliases = null)
    {
        if (docs.Count == 0 && manifestAliases is not { Count: > 0 })
        {
            return null;
        }

        var depends = new List<string>();
        var seenDepends = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddDep(string dep)
        {
            if (string.IsNullOrWhiteSpace(dep) ||
                dep.Equals("Game", StringComparison.OrdinalIgnoreCase) ||
                dep.Equals(modId, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (seenDepends.Add(dep.Trim()))
            {
                depends.Add(dep.Trim());
            }
        }

        foreach (string dep in manifestDepends)
        {
            AddDep(dep);
        }

        var mergedTables = new Dictionary<string, (List<DatAppendEntry> Appends, List<DatModifyEntry> Modifies)>(StringComparer.OrdinalIgnoreCase);
        var mergedDeadStats = new List<DeadStatAllocationSpec>();
        var mergedStatDescriptions = new List<MultiStatDescriptionSpec>();
        var mergedVoiceLines = new List<VoiceLineSpec>();

        foreach (DatPatchDocument doc in docs)
        {
            foreach (string dep in doc.Depends)
            {
                AddDep(dep);
            }

            foreach (var (tableName, tablePatch) in doc.Tables)
            {
                if (tablePatch is null)
                {
                    continue;
                }

                if (!mergedTables.TryGetValue(tableName, out var lists))
                {
                    lists = ([], []);
                    mergedTables[tableName] = lists;
                }

                lists.Appends.AddRange(tablePatch.Append);
                lists.Modifies.AddRange(tablePatch.Modify);
            }

            mergedDeadStats.AddRange(doc.AllocateDeadStat);
            mergedStatDescriptions.AddRange(doc.StatDescriptions);
            mergedVoiceLines.AddRange(doc.VoiceLines);
        }

        var finalTables = new Dictionary<string, DatTablePatch>(StringComparer.OrdinalIgnoreCase);
        foreach (var (tableName, (appends, modifies)) in mergedTables)
        {
            finalTables[tableName] = new DatTablePatch
            {
                Append = appends,
                Modify = modifies,
            };
        }

        return new DatPatchDocument
        {
            SchemaVersion = DatPatchDocument.CurrentSchemaVersion,
            ModId = modId,
            Depends = depends,
            Tables = finalTables,
            ActionAliases = [.. (manifestAliases ?? []).Concat(docs.SelectMany(d => d.ActionAliases)).Distinct()],
            AllocateDeadStat = mergedDeadStats,
            StatDescriptions = mergedStatDescriptions,
            VoiceLines = mergedVoiceLines,
            SkillGems = docs.SelectMany(d => d.SkillGems).ToArray(),
            SupportGems = docs.SelectMany(d => d.SupportGems).ToArray(),
            ActiveSkills = docs.SelectMany(d => d.ActiveSkills).ToArray(),
            CustomBuffs = docs.SelectMany(d => d.CustomBuffs).ToArray(),
            CustomProjectiles = docs.SelectMany(d => d.CustomProjectiles).ToArray(),
            StatFilterOverrides = docs.SelectMany(d => d.StatFilterOverrides).ToArray(),
        };
    }

    private static byte[]? TryReadInstalledUiSettingsOverride(
        string localExileRoot,
        IReadOnlyList<InstalledDualModRecord> installedMods,
        out string? ownerModId)
    {
        ownerModId = null;
        foreach (InstalledDualModRecord installed in installedMods.OrderBy(m => m.Id, StringComparer.OrdinalIgnoreCase))
        {
            IReadOnlyList<string>? replaces = installed.Manifest.NativeClient?.Replaces;
            if (replaces is not { Count: > 0 })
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

            string clientModDir = !string.IsNullOrWhiteSpace(installed.ClientDir)
                ? Path.Combine(localExileRoot, Path.Combine(installed.ClientDir.Replace('\\', '/').Split('/')))
                : Path.Combine(GetClientModsRoot(localExileRoot), installed.Id);
            EnsureWithinDirectory(clientModDir, GetClientModsRoot(localExileRoot));
            string filesDir = Path.Combine(clientModDir, "files");
            if (!Directory.Exists(filesDir))
            {
                continue;
            }

            if (!DualModPackageValidator.IsPhysicalPath(clientModDir) ||
                !DualModPackageValidator.IsPhysicalPath(filesDir))
            {
                throw new InvalidDataException(
                    $"Mod '{installed.Id}' UISettings.xml override directory must not be or traverse a symlink or reparse point.");
            }

            string? candidate = DualModPackageValidator.ResolvePhysicalRelativeFile(
                filesDir, UiFontSettingsPatcher.UiSettingsVirtualPath, out bool rejectedAsSymlink);
            if (rejectedAsSymlink)
            {
                throw new InvalidDataException(
                    $"Mod '{installed.Id}' UISettings.xml override must not be or traverse a symlink or reparse point.");
            }

            if (candidate is not null)
            {
                EnsureWithinDirectory(candidate, filesDir);
                ownerModId = installed.Id;
                return LeceCacheBridge.ReadBoundedFileBytes(
                    candidate,
                    LeceCacheBridge.MaxUiSettingsOverrideBytes,
                    $"Mod '{installed.Id}' UISettings.xml override");
            }
        }

        return null;
    }

    private static void EnsureWithinDirectory(string candidatePath, string rootDir)
    {
        string fullRoot = Path.GetFullPath(rootDir);
        string rootWithSep = fullRoot.EndsWith(Path.DirectorySeparatorChar) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;
        string fullCandidate = Path.GetFullPath(candidatePath);
        if (!fullCandidate.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Target path '{candidatePath}' escapes '{rootDir}'.");
    }
}
