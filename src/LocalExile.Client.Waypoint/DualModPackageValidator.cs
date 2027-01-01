using System.Collections.Frozen;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.AssetPipeline.Animation;
using LocalExile.Client.AssetPipeline.Skills;
using System.Security.Cryptography;
using System.Text.Json;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Text;
using LocalExile.Client.AssetPipeline.Vfx;

namespace LocalExile.Client.Waypoint;

/// <summary>Result of validating a dual-side mod manifest and/or package directory.</summary>
public sealed record ValidationReport(IReadOnlyList<ValidationDiagnostic> Diagnostics)
{
    public bool IsValid => !Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);
    public IEnumerable<ValidationDiagnostic> Errors => Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error);
    public IEnumerable<ValidationDiagnostic> Warnings => Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Warning);
    public IEnumerable<ValidationDiagnostic> Infos => Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Info);
}

/// <summary>A conflict detected between two installed or candidate dual-side mods.</summary>
public sealed record CrossModConflict(
    string Code,
    string Kind,
    string Resource,
    string ModA,
    string ModB,
    string Message);

/// <summary>
/// Configurable package safety and strictness limits for <see cref="DualModPackageValidator"/>.
/// Defaults match Waypoint's safe stock limits (512 MB / 10,000 files / 1 MB manifest).
/// </summary>
public sealed record PackageValidationOptions(
    long MaxPackageBytes = DualModManifest.MaxPackageBytes,
    int MaxPackageFiles = DualModManifest.MaxPackageFiles,
    int MaxManifestBytes = DualModManifest.MaxManifestBytes,
    bool RequireStrictUiEncoding = false)
{
    /// <summary>Default Waypoint package validation limits (512 MB, 10,000 files, 1 MB manifest).</summary>
    public static PackageValidationOptions Default { get; } = new();

    /// <summary>Optional companion mod DAT patches available in dependency order during action-alias validation.</summary>
    internal IReadOnlyList<DatPatchDocument>? CompanionPatches { get; init; }

    /// <summary>
    /// Optional set of valid <c>Animation.dat</c> action keys (case-sensitive, e.g. loaded via
    /// <see cref="AnimationDatReader.TryLoadValidActionKeys(string)"/>). When non-null, every <c>.act</c> file
    /// in the mod payload has its action keys checked against this set (<c>ACT001</c>).
    /// </summary>
    public IReadOnlySet<string>? ValidAnimationKeys { get; init; }
}

/// <summary>
/// Validates dual-side mod manifests, payloads, `.ui` layouts, namespace rules, SDK SemVer compatibility,
/// SHA-256 digests, and cross-mod collisions.
/// </summary>
public static class DualModPackageValidator
{
    private static readonly HashSet<string> AllowedKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "feature", "league", "script"
    };

    private static readonly HashSet<string> SupportedClientBuilds = new(StringComparer.OrdinalIgnoreCase)
    {
        "3.29.3d", "3.29.3c"
    };

    /// <summary>Tables admitted for append by Waypoint, excluding offline-only node tables.</summary>
    public static readonly IReadOnlySet<string> AppendableRegistryTables = Dat64SchemaRegistry.AppendableRegistryTables
        .Where(table => !Dat64SchemaRegistry.IsOfflineOnlyTable(table))
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Tables bound to compiled enums or fixed-size structures in 3.29 that cannot safely accept appended rows
    /// (<c>ItemClasses</c> compiled 103-entry enum; <c>Stats</c> fixed 23,362 / 0x5b42 rows where 0x5b43 is
    /// compiled <c>StatId::INVALID</c> across 35+ sites and 4 fixed-size tables OOB on <c>statId &gt;= 0x5b43</c>).
    /// </summary>
    public static readonly IReadOnlySet<string> ClosedRegistryTables = Dat64SchemaRegistry.ClosedRegistryTables;

    /// <summary>
    /// Validates a <see cref="DualModManifest"/> without inspecting disk files.
    /// </summary>
    public static ValidationReport ValidateManifest(DualModManifest manifest, SemVer? currentSdkVersion = null) =>
        ValidateManifest(manifest, currentSdkVersion, companionPatches: null);

    internal static ValidationReport ValidateManifest(
        DualModManifest manifest,
        SemVer? currentSdkVersion,
        IReadOnlyList<DatPatchDocument>? companionPatches)
    {
        var diagnostics = new List<ValidationDiagnostic>();

        if (!DualModManifest.IsValidId(manifest.Id))
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, "MAN001",
                $"Invalid mod id '{manifest.Id}'. Must match ^[A-Za-z0-9][A-Za-z0-9_.-]{{0,127}}$ and not be '.' or '..'."));
        }
        else if (!DualModManifest.IsCanonicalCatalogId(manifest.Id))
        {
            diagnostics.Add(new(DiagnosticSeverity.Warning, "MAN002",
                $"Mod id '{manifest.Id}' contains uppercase characters; LocalExile-Mods catalog requires lower-case ids."));
        }

        if (!SemVer.TryParse(manifest.Version, out _))
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, "MAN003",
                $"Invalid mod version '{manifest.Version}'. Expected <major>.<minor>.<patch>."));
        }

        if (!AllowedKinds.Contains(manifest.Kind))
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, "MAN004",
                $"Unknown mod kind '{manifest.Kind}'. Expected one of: feature, league, script."));
        }

        if (!DualModManifest.IsSafeAssemblyFileName(manifest.EffectiveAssembly))
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, "MAN005",
                $"Invalid server assembly '{manifest.EffectiveAssembly}'. Must be a single .dll filename with no path separators."));
        }

        if (manifest.CompatibleClientVersions.Count == 0)
        {
            diagnostics.Add(new(DiagnosticSeverity.Warning, "MAN006",
                "compatibleClientVersions is empty. LocalExile-Mods build-index.ps1 requires at least one LocalExile version (e.g. '0.5.2-beta')."));
        }
        else
        {
            foreach (string ver in manifest.CompatibleClientVersions)
            {
                if (!SemVer.TryParse(ver, out _))
                {
                    diagnostics.Add(new(DiagnosticSeverity.Error, "MAN007",
                        $"Invalid compatibleClientVersions entry '{ver}'. Expected SemVer such as '0.5.2-beta'."));
                }
            }
        }

        foreach (string dep in manifest.Depends)
        {
            if (!DualModManifest.IsValidId(dep))
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "MAN008", $"Invalid dependency id '{dep}'."));
            }
            else if (dep.Equals(manifest.Id, StringComparison.Ordinal))
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "MAN009", $"Mod '{manifest.Id}' cannot depend on itself."));
            }
        }

        if (manifest.NativeClient is { } nc)
        {
            ValidateNativeClientSection(manifest, nc, currentSdkVersion, companionPatches, diagnostics);
        }

        return new ValidationReport(diagnostics);
    }

    /// <summary>
    /// Validates a complete dual-side mod package directory on disk using Waypoint's default safety limits.
    /// </summary>
    public static ValidationReport ValidatePackageDirectory(string packageDir, SemVer? currentSdkVersion = null) =>
        ValidatePackageDirectory(packageDir, currentSdkVersion, options: null);

    /// <summary>
    /// Validates a complete dual-side mod package directory on disk (manifest, payload namespace rules,
    /// declared replaces/overlays vs actual files, `.ui` linting, configurable file/size limits, and SHA-256 digests).
    /// </summary>
    public static ValidationReport ValidatePackageDirectory(
        string packageDir,
        SemVer? currentSdkVersion,
        PackageValidationOptions? options)
    {
        options ??= PackageValidationOptions.Default;
        var diagnostics = new List<ValidationDiagnostic>();

        if (!Directory.Exists(packageDir))
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, "PKG001", $"Package directory not found: '{packageDir}'."));
            return new ValidationReport(diagnostics);
        }

        if (!IsPhysicalPath(packageDir))
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, "PKG002", "Redirected/symlinked package paths are not supported by Waypoint."));
            return new ValidationReport(diagnostics);
        }

        string manifestPath = Path.Combine(packageDir, "mod.json");
        if (!File.Exists(manifestPath))
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, "PKG003", "Missing required mod.json at package root.", manifestPath));
            return new ValidationReport(diagnostics);
        }

        long manifestLen = new FileInfo(manifestPath).Length;
        if (options.MaxManifestBytes > 0 && manifestLen > options.MaxManifestBytes)
        {
            diagnostics.Add(new(
                DiagnosticSeverity.Error,
                "PKG008",
                $"mod.json size ({manifestLen} bytes) exceeds configured manifest limit of {options.MaxManifestBytes} bytes.",
                manifestPath));
            return new ValidationReport(diagnostics);
        }

        DualModManifest manifest;
        try
        {
            manifest = DualModManifest.LoadFromFile(manifestPath, options.MaxManifestBytes);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException)
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, "PKG004", $"Failed to parse mod.json: {ex.Message}", manifestPath));
            return new ValidationReport(diagnostics);
        }

        diagnostics.AddRange(ValidateManifest(manifest, currentSdkVersion, options.CompanionPatches).Diagnostics);

        // Enforce Waypoint package size/file/symlink safety limits across the entire package
        long totalBytes = 0;
        int fileCount = 0;
        foreach (string file in Directory.EnumerateFiles(packageDir, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(packageDir, file);
            string[] segments = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (segments.Any(s => s is "bin" or "obj" or ".git" or ".vs"))
                continue;

            if (!IsPhysicalPath(file))
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "PKG005", $"Symlinked/reparse file '{rel}' is forbidden.", rel));
                continue;
            }

            fileCount++;
            totalBytes += new FileInfo(file).Length;
        }

        if (options.MaxPackageFiles > 0 && fileCount > options.MaxPackageFiles)
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, "PKG006",
                $"Package contains {fileCount} files, exceeding configured limit of {options.MaxPackageFiles}."));
        }

        if (options.MaxPackageBytes > 0 && totalBytes > options.MaxPackageBytes)
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, "PKG007",
                $"Package size ({totalBytes} bytes) exceeds configured limit of {options.MaxPackageBytes} bytes."));
        }

        if (manifest.NativeClient is not { } nc)
            return new ValidationReport(diagnostics);

        // Check client assembly & SHA-256 if declared
        if (!string.IsNullOrWhiteSpace(nc.AssemblySha256))
        {
            if (string.IsNullOrWhiteSpace(nc.Assembly))
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "INT001",
                    "nativeClient.assemblySha256 is declared, but nativeClient.assembly is not specified."));
            }
            else
            {
                string asmPath = Path.Combine(packageDir, nc.Assembly);
                if (!File.Exists(asmPath))
                {
                    diagnostics.Add(new(DiagnosticSeverity.Error, "INT001",
                        $"Declared client assembly '{nc.Assembly}' (with assemblySha256) is missing from package.", nc.Assembly));
                }
                else
                {
                    VerifyFileHash(asmPath, nc.AssemblySha256, nc.Assembly, "INT001", diagnostics);
                }
            }
        }

        // Check bundle SHA-256 if declared
        if (!string.IsNullOrWhiteSpace(nc.BundleSha256))
        {
            if (string.IsNullOrWhiteSpace(nc.BundleFile))
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "INT002",
                    "nativeClient.bundleSha256 is declared, but nativeClient.bundleFile is not specified."));
            }
            else
            {
                string bundlePath = Path.Combine(packageDir, nc.BundleFile);
                if (!File.Exists(bundlePath))
                {
                    diagnostics.Add(new(DiagnosticSeverity.Error, "INT002",
                        $"Declared client bundle '{nc.BundleFile}' (with bundleSha256) is missing from package.", nc.BundleFile));
                }
                else
                {
                    VerifyFileHash(bundlePath, nc.BundleSha256, nc.BundleFile, "INT002", diagnostics);
                }
            }
        }

        // Check integrity.files hashes if declared
        if (nc.Integrity?.Files is { Count: > 0 } declaredHashes)
        {
            foreach (var (relPath, expectedHash) in declaredHashes)
            {
                if (!IsSafeRelativeVirtualPath(relPath))
                {
                    diagnostics.Add(new(DiagnosticSeverity.Error, "INT003", $"Unsafe relative path in integrity.files: '{relPath}'.", relPath));
                    continue;
                }
                string fullPath = Path.Combine(packageDir, Path.Combine(relPath.Replace('\\', '/').Split('/')));
                if (!File.Exists(fullPath))
                {
                    diagnostics.Add(new(DiagnosticSeverity.Error, "INT004", $"Integrity entry '{relPath}' does not exist in package.", relPath));
                }
                else
                {
                    VerifyFileHash(fullPath, expectedHash, relPath, "INT005", diagnostics);
                }
            }
        }

        // Inspect payloadDir (default "client")
        string payloadDirRel;
        try { payloadDirRel = DualModManifest.ResolveNormalizedPayloadDir(nc); }
        catch (InvalidDataException ex)
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, "PAY001", ex.Message));
            return new ValidationReport(diagnostics);
        }

        string payloadFullDir = Path.Combine(packageDir, payloadDirRel);
        var actualPayloadFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(payloadFullDir))
        {
            var actualPayloadDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string dir in Directory.EnumerateDirectories(payloadFullDir, "*", SearchOption.AllDirectories))
            {
                string virtualDir = NormalizeVirtualPath(Path.GetRelativePath(payloadFullDir, dir));
                if (!actualPayloadDirs.Add(virtualDir))
                {
                    diagnostics.Add(new(DiagnosticSeverity.Error, "PAY009",
                        $"Multiple payload directories resolve to '{virtualDir}'.", virtualDir));
                }
            }

            foreach (string file in Directory.EnumerateFiles(payloadFullDir, "*", SearchOption.AllDirectories))
            {
                string virtualPath = NormalizeVirtualPath(Path.GetRelativePath(payloadFullDir, file));
                if (virtualPath.Equals(".offline-node-dat", StringComparison.OrdinalIgnoreCase) ||
                    // Also covers the localized Data/<Language>/ layout the host reads first.
                    (virtualPath.StartsWith("Data/", StringComparison.OrdinalIgnoreCase) &&
                     (virtualPath.EndsWith(".datc64", StringComparison.OrdinalIgnoreCase) ||
                      virtualPath.EndsWith(".datcl64", StringComparison.OrdinalIgnoreCase)) &&
                     Dat64SchemaRegistry.IsOfflineOnlyTable(Path.GetFileNameWithoutExtension(virtualPath))))
                {
                    diagnostics.Add(new(DiagnosticSeverity.Error, "DAT033",
                        $"Offline node DAT output cannot be installed by Waypoint: '{virtualPath}'.", virtualPath));
                }

                if (actualPayloadDirs.Contains(virtualPath))
                {
                    diagnostics.Add(new(DiagnosticSeverity.Error, "PAY009",
                        $"Payload file '{virtualPath}' collides with a payload directory.", virtualPath));
                }

                if (!actualPayloadFiles.TryAdd(virtualPath, file))
                {
                    diagnostics.Add(new(DiagnosticSeverity.Error, "PAY009",
                        $"Multiple payload files resolve to '{virtualPath}'.", virtualPath));
                }
            }
        }
        else if (nc.Overlays.Count > 0 || nc.Replaces.Count > 0 || nc.DatPatches.Count > 0
            || nc.TextPatches.Count > 0 || nc.UiFonts is { Count: > 0 }
            || nc.AnimationPatches is { Count: > 0 } || nc.ShaderNodes is { Count: > 0 })
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, "PAY002",
                "Manifest declares overlays/replaces/datPatches/textPatches/uiFonts/animationPatches/shaderNodes " +
                $"but payload directory '{payloadDirRel}/' does not exist."));
        }

        var declaredReplaces = new HashSet<string>(
            nc.Replaces.Select(NormalizeVirtualPath),
            StringComparer.OrdinalIgnoreCase);

        var declaredOverlays = new HashSet<string>(
            nc.Overlays.Select(NormalizeVirtualPath),
            StringComparer.OrdinalIgnoreCase);

        var declaredDatPatches = new HashSet<string>(
            nc.DatPatches.Select(NormalizeVirtualPath),
            StringComparer.OrdinalIgnoreCase);

        var declaredTextPatches = new HashSet<string>(
            nc.TextPatches.Select(NormalizeVirtualPath),
            StringComparer.OrdinalIgnoreCase);

        var declaredShaderNodeSnippets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var shaderNodeTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var addedModFragmentNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (nc.ShaderNodes is { Count: > 0 })
        {
            var seenBlocks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (targetPath, snippetPaths) in nc.ShaderNodes)
            {
                if (!ShaderNodeMerger.IsValidTargetNodePath(targetPath))
                {
                    diagnostics.Add(new(
                        DiagnosticSeverity.Error,
                        "SHD001",
                        $"Invalid nativeClient.shaderNodes target path '{targetPath}': " +
                        $"must be a safe relative path under '{ShaderNodeMerger.NodesDirectoryPrefix}*.ffx'.",
                        targetPath));
                    continue;
                }

                string normalizedTarget = ShaderNodeMerger.NormalizeTargetPath(targetPath);
                shaderNodeTargets.Add(normalizedTarget);
                if (declaredReplaces.Contains(normalizedTarget) || declaredOverlays.Contains(normalizedTarget))
                {
                    diagnostics.Add(new(
                        DiagnosticSeverity.Error,
                        "SHD006",
                        $"ShaderNodes target '{normalizedTarget}' conflicts with nativeClient.replaces/overlays " +
                        $"in mod '{manifest.Id}'.",
                        normalizedTarget));
                }

                foreach (string rawSnippetPath in snippetPaths ?? [])
                {
                    if (!IsSafeRelativeVirtualPath(rawSnippetPath))
                    {
                        diagnostics.Add(new(
                            DiagnosticSeverity.Error,
                            "SHD002",
                            $"Unsafe shaderNodes snippet path '{rawSnippetPath}' for target '{normalizedTarget}'.",
                            rawSnippetPath));
                        continue;
                    }

                    string snippetPath = NormalizeVirtualPath(rawSnippetPath);
                    declaredShaderNodeSnippets.Add(snippetPath);
                    if (!actualPayloadFiles.ContainsKey(snippetPath))
                    {
                        diagnostics.Add(new(
                            DiagnosticSeverity.Error,
                            "SHD002",
                            $"Declared shaderNodes snippet '{snippetPath}' for target '{normalizedTarget}' " +
                            $"was not found under '{payloadDirRel}/'.",
                            snippetPath));
                        continue;
                    }

                    try
                    {
                        string? resolvedPath = ResolvePhysicalRelativeFile(payloadFullDir, snippetPath);
                        if (resolvedPath is null)
                        {
                            diagnostics.Add(new(
                                DiagnosticSeverity.Error,
                                "SHD003",
                                $"Declared shaderNodes snippet '{snippetPath}' for target '{normalizedTarget}' " +
                                $"could not be resolved as a physical file under '{payloadDirRel}/'.",
                                snippetPath));
                            continue;
                        }

                        string content = ClientTextEncoding.DecodeText(File.ReadAllBytes(resolvedPath));
                        IReadOnlyList<ShaderNodeBlock> blocks = ShaderNodeMerger.ParseBlocks(
                            content,
                            snippetPath,
                            strictBlocksOnly: true);
                        if (blocks.Count == 0)
                        {
                            diagnostics.Add(new(
                                DiagnosticSeverity.Error,
                                "SHD003",
                                $"Shader node snippet '{snippetPath}' contains no DECLARATIONS or FRAGMENT blocks.",
                                snippetPath));
                            continue;
                        }

                        foreach (ShaderNodeBlock block in blocks)
                        {
                            if (!ShaderNodeMerger.TryNormalizeModIdPrefix(manifest.Id, out string modPrefix))
                            {
                                diagnostics.Add(new(
                                    DiagnosticSeverity.Error,
                                    "SHD004",
                                    $"Mod ID '{manifest.Id}' cannot be normalized into a valid shaderNodes prefix.",
                                    snippetPath));
                            }
                            else if (!ShaderNodeMerger.HasModIdPrefix(block.Name, manifest.Id))
                            {
                                diagnostics.Add(new(
                                    DiagnosticSeverity.Error,
                                    "SHD004",
                                    $"{block.Kind} '{block.Name}' in '{snippetPath}' (target '{normalizedTarget}') " +
                                    $"must start with prefix '{modPrefix}_'.",
                                    snippetPath));
                            }

                            string blockKey = $"{block.Kind}:{block.Name}";
                            if (seenBlocks.TryGetValue(blockKey, out string? existingTarget))
                            {
                                string dupMessage = existingTarget.Equals(
                                    normalizedTarget,
                                    StringComparison.OrdinalIgnoreCase)
                                    ? $"Duplicate {block.Kind} '{block.Name}' for target '{normalizedTarget}' " +
                                      $"in mod '{manifest.Id}' snippet '{snippetPath}'."
                                    : $"Duplicate {block.Kind} '{block.Name}' across shaderNodes targets " +
                                      $"('{existingTarget}' and '{normalizedTarget}') in mod '{manifest.Id}' " +
                                      $"snippet '{snippetPath}'.";
                                diagnostics.Add(new(DiagnosticSeverity.Error, "SHD005", dupMessage, snippetPath));
                                continue;
                            }

                            seenBlocks[blockKey] = normalizedTarget;

                            if (block.Kind == ShaderNodeBlockKind.Fragment)
                            {
                                addedModFragmentNames.Add(block.Name);
                            }
                        }
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException
                        or UnauthorizedAccessException or ArgumentException)
                    {
                        diagnostics.Add(new(
                            DiagnosticSeverity.Error,
                            "SHD003",
                            $"Invalid shaderNodes snippet '{snippetPath}': {ex.Message}",
                            snippetPath));
                    }
                }
            }
        }

        var animationFiles = new List<string>();
        try
        {
            var inputs = LoadAnimations(payloadFullDir, manifest, animationFiles);
            foreach (var conflict in DetectAnimationConflicts(inputs))
                diagnostics.Add(new(DiagnosticSeverity.Error, "ANI002", conflict.Message));
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException or JsonException or UnauthorizedAccessException)
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, "ANI001", ex.Message));
        }
        var declaredAnimations = animationFiles.Select(f => NormalizeVirtualPath(Path.GetRelativePath(payloadFullDir, f)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Enforce path namespace rule: every file in client/ MUST either be under a Mods/<namespace>/ segment,
        // be explicitly declared in nativeClient.replaces, or be a declared datPatches/textPatches file!
        foreach (string virtualPath in actualPayloadFiles.Keys.Order(StringComparer.OrdinalIgnoreCase))
        {
            bool isNamespaced = IsModNamespacedPath(virtualPath, manifest.Id);
            bool isDeclaredReplace = declaredReplaces.Contains(virtualPath);
            bool isDeclaredDatPatch = declaredDatPatches.Contains(virtualPath);
            bool isDeclaredTextPatch = declaredTextPatches.Contains(virtualPath);
            bool isDeclaredShaderNode = declaredShaderNodeSnippets.Contains(virtualPath);

            if (!isNamespaced && !isDeclaredReplace && !isDeclaredDatPatch && !isDeclaredTextPatch
                && !isDeclaredShaderNode && !declaredAnimations.Contains(virtualPath))
            {
                diagnostics.Add(new(
                    DiagnosticSeverity.Error,
                    "PAY003",
                    $"Payload file '{virtualPath}' is outside the 'Mods/<namespace>/' namespace and is not declared in nativeClient.replaces. " +
                    "Either move it under a Mods/<id>/ segment or explicitly declare it in nativeClient.replaces.",
                    virtualPath));
            }
            else if (isNamespaced && isDeclaredReplace)
            {
                diagnostics.Add(new(
                    DiagnosticSeverity.Warning,
                    "PAY004",
                    $"File '{virtualPath}' is in a Mods/ namespace yet also listed in nativeClient.replaces (which is intended for stock game paths).",
                    virtualPath));
            }
        }

        // Check declared replaces exist in client/
        foreach (string rep in declaredReplaces)
        {
            if (!actualPayloadFiles.ContainsKey(rep))
            {
                diagnostics.Add(new(
                    DiagnosticSeverity.Error,
                    "PAY005",
                    $"Declared nativeClient.replaces path '{rep}' was not found under '{payloadDirRel}/'.",
                    rep));
            }
        }

        // Check declared overlays exist in client/
        foreach (string ov in declaredOverlays)
        {
            if (!actualPayloadFiles.ContainsKey(ov))
            {
                diagnostics.Add(new(
                    DiagnosticSeverity.Error,
                    "PAY006",
                    $"Declared nativeClient.overlays path '{ov}' was not found under '{payloadDirRel}/'.",
                    ov));
            }
        }

        // Check declared textPatches exist in client/ and parse cleanly.
        foreach (string textPatchPath in declaredTextPatches.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            if (!actualPayloadFiles.TryGetValue(textPatchPath, out string? fullTextPatchPath))
            {
                diagnostics.Add(new(
                    DiagnosticSeverity.Error,
                    "PAY008",
                    $"Declared nativeClient.textPatches path '{textPatchPath}' was not found under '{payloadDirRel}/'.",
                    textPatchPath));
                continue;
            }

            try
            {
                TextAssetPatchDocument parsed = TextAssetPatchDocument.LoadFromFile(fullTextPatchPath);
                if (!parsed.ModId.Equals(manifest.Id, StringComparison.OrdinalIgnoreCase))
                {
                    diagnostics.Add(new(
                        DiagnosticSeverity.Error,
                        "TXT002",
                        $".textpatch.json modId '{parsed.ModId}' does not match manifest id '{manifest.Id}'.",
                        textPatchPath));
                }

                if (!IsSafeRelativeVirtualPath(parsed.TargetPath))
                {
                    diagnostics.Add(new(
                        DiagnosticSeverity.Error,
                        "TXT003",
                        $"Unsafe .textpatch.json targetPath '{parsed.TargetPath}' (path traversal or rooted paths are forbidden).",
                        textPatchPath));
                }
                else
                {
                    string normalizedTextTarget = NormalizeVirtualPath(parsed.TargetPath);
                    if (shaderNodeTargets.Contains(normalizedTextTarget))
                    {
                        diagnostics.Add(new(
                            DiagnosticSeverity.Error,
                            "SHD006",
                            $"TextPatch '{textPatchPath}' target '{normalizedTextTarget}' conflicts with " +
                            $"nativeClient.shaderNodes in mod '{manifest.Id}'.",
                            textPatchPath));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException)
            {
                diagnostics.Add(new(
                    DiagnosticSeverity.Error,
                    "TXT001",
                    $"Invalid .textpatch.json '{textPatchPath}': {ex.Message}",
                    textPatchPath));
            }
        }

        // Check declared uiFonts payload files exist under payloadDir/ (structure/path rules were checked by ValidateManifest).
        foreach (UiFontDeclaration font in nc.UiFonts ?? [])
        {
            if (font is null)
            {
                continue;
            }

            string rawFontPath = font.File ?? string.Empty;
            if (!IsSafeRelativeVirtualPath(rawFontPath))
            {
                continue;
            }

            string normalizedFontPath = NormalizeVirtualPath(rawFontPath);
            if (!actualPayloadFiles.ContainsKey(normalizedFontPath))
            {
                diagnostics.Add(new(
                    DiagnosticSeverity.Error,
                    "FNT003",
                    $"Declared nativeClient.uiFonts file '{rawFontPath}' for font '{font.Id}' was not found under '{payloadDirRel}/'.",
                    normalizedFontPath));
            }
        }

        // Check declared datPatches exist in client/ and validate their JSON syntax, schema tables, & dead-stat slots.
        var effects = new RuntimeEffectAssets(manifest, packageDir, actualPayloadFiles.ContainsKey, diagnostics,
            includeManifestChecks: false);
        var parsedModPatches = new List<DatPatchDocument>();
        foreach (string patchPath in declaredDatPatches.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            if (!actualPayloadFiles.TryGetValue(patchPath, out string? fullPatchPath))
            {
                diagnostics.Add(new(
                    DiagnosticSeverity.Error,
                    "PAY007",
                    $"Declared nativeClient.datPatches path '{patchPath}' was not found under '{payloadDirRel}/'.",
                    patchPath));
                continue;
            }

            try
            {
                DatPatchDocument? doc = ValidateDatPatchJsonCore(
                    () =>
                    {
                        var patch = DatPatchDocument.LoadFromFile(fullPatchPath);
                        var mergedDepends = (manifest.Depends ?? []).Concat(patch.Depends ?? [])
                            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                        if (patch.ActionAliases is null)
                            return patch with { Depends = mergedDepends };
                        return patch with
                        {
                            Depends = mergedDepends,
                            ActionAliases = [.. (nc.ActionAliases ?? []).Concat(patch.ActionAliases).Distinct()],
                        };
                    }, manifest.Id, patchPath, diagnostics, hasAsset: effects.HasAsset,
                    companionPatches: options.CompanionPatches);
                if (doc is not null)
                {
                    parsedModPatches.Add(doc);
                }
            }
            catch (IOException ex)
            {
                diagnostics.Add(new(
                    DiagnosticSeverity.Error,
                    "DAT001",
                    $"Failed to read .datpatch.json '{patchPath}': {ex.Message}",
                    patchPath));
            }
        }

        // Detect duplicate (table, entryKey) or dead-stat slot collisions across multiple .datpatch.json files within the same mod.
        if (parsedModPatches.Count > 1)
        {
            ValidateIntraModDatPatchCollisions(manifest.Id, parsedModPatches, diagnostics);
        }

        // Lint UI, VFX and loose text assets in the payload
        var lowerAssetSet = new HashSet<string>(
            actualPayloadFiles.Keys.Select(k => k.ToLowerInvariant()),
            StringComparer.Ordinal);

        var declaredSpriteNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (SpritePatchDeclaration sprite in nc.SpritePatches)
        {
            if (!string.IsNullOrWhiteSpace(sprite.Name))
                declaredSpriteNames.Add(sprite.Name.Trim());
        }

        // Validate declared spritePatches textures that point at mod payload assets (stock paths are not
        // required to be shipped by the mod, so only mod-scoped or payload-present paths are checked).
        foreach (SpritePatchDeclaration sprite in nc.SpritePatches)
        {
            if (string.IsNullOrWhiteSpace(sprite.Texture) || !IsSafeRelativeVirtualPath(sprite.Texture))
                continue;

            string normalizedTexture = NormalizeVirtualPath(sprite.Texture);
            bool inPayload = actualPayloadFiles.ContainsKey(normalizedTexture);
            bool modScoped = ContainsModsSegment(normalizedTexture);
            if (!inPayload && !modScoped)
                continue;

            string lowerTexture = normalizedTexture.ToLowerInvariant();
            if (!lowerAssetSet.Contains(lowerTexture))
            {
                diagnostics.Add(new(
                    DiagnosticSeverity.Error,
                    "UI025",
                    $"Sprite patch '{sprite.Name}' references texture '{normalizedTexture}', which is not present in the mod's payload directory '{payloadDirRel}/'.",
                    normalizedTexture));
                continue;
            }

            if (!lowerTexture.EndsWith(".dds", StringComparison.Ordinal))
            {
                diagnostics.Add(new(
                    DiagnosticSeverity.Error,
                    "UI027",
                    $"Sprite patch '{sprite.Name}' texture '{normalizedTexture}' is not a .dds file. PoE 3.29 UI sprites require a .dds + .dds.header pair.",
                    normalizedTexture));
                continue;
            }

            if (!lowerAssetSet.Contains(lowerTexture + ".header"))
            {
                diagnostics.Add(new(
                    DiagnosticSeverity.Error,
                    "UI026",
                    $"Sprite patch '{sprite.Name}' texture '{normalizedTexture}' is missing its streaming header '{normalizedTexture}.header' in the mod's payload.",
                    normalizedTexture));
            }
        }

        IReadOnlySet<string>? ordinalAnimationKeys = options.ValidAnimationKeys switch
        {
            null => null,
            HashSet<string> hs when ReferenceEquals(hs.Comparer, StringComparer.Ordinal) => hs,
            FrozenSet<string> fs when ReferenceEquals(fs.Comparer, StringComparer.Ordinal) => fs,
            var other => new HashSet<string>(other, StringComparer.Ordinal),
        };

        foreach (var (virtualPath, fullPath) in actualPayloadFiles.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (virtualPath.EndsWith(".sm", StringComparison.OrdinalIgnoreCase)
                || virtualPath.EndsWith(".mat", StringComparison.OrdinalIgnoreCase)
                || virtualPath.EndsWith(".amd", StringComparison.OrdinalIgnoreCase))
            {
                byte[] header = new byte[3];
                int read = 0;
                using (var fs = File.OpenRead(fullPath))
                {
                    read = fs.Read(header, 0, 3);
                }

                bool hasUtf16Bom = read >= 2 &&
                    ((header[0] == 0xFF && header[1] == 0xFE) || (header[0] == 0xFE && header[1] == 0xFF));
                bool hasUtf8Bom = read >= 3 && header[0] == 0xEF && header[1] == 0xBB && header[2] == 0xBF;
                if (hasUtf16Bom || hasUtf8Bom)
                {
                    string bomKind = hasUtf8Bom
                        ? "UTF-8 BOM (EF BB BF)"
                        : (header[0] == 0xFF ? "UTF-16LE BOM (FF FE)" : "UTF-16BE BOM (FE FF)");
                    diagnostics.Add(new(
                        DiagnosticSeverity.Error,
                        "ENC001",
                        $"Loose PoE asset '{virtualPath}' contains forbidden {bomKind}; .sm/.mat/.amd files must be BOM-less UTF-16LE CRLF.",
                        virtualPath));
                }
                continue;
            }

            if (IsVfxFile(virtualPath))
            {
                ValidateVfxPayloadFile(virtualPath, fullPath, manifest.Id, lowerAssetSet, effects, diagnostics);
                continue;
            }

            if (virtualPath.EndsWith(".fxgraph", StringComparison.OrdinalIgnoreCase))
            {
                ValidateFxGraphPayloadFile(
                    virtualPath,
                    fullPath,
                    manifest.Id,
                    lowerAssetSet,
                    addedModFragmentNames,
                    diagnostics);
                continue;
            }

            if (virtualPath.EndsWith(".act", StringComparison.OrdinalIgnoreCase) && ordinalAnimationKeys is not null)
            {
                ValidateActPayloadFile(virtualPath, fullPath, ordinalAnimationKeys, diagnostics);
                continue;
            }

            if (!virtualPath.EndsWith(".ui", StringComparison.OrdinalIgnoreCase))
                continue;

            byte[] uiBytes = File.ReadAllBytes(fullPath);
            string[] knownFontIds = (nc.UiFonts ?? [])
                .Where(f => f is not null && !string.IsNullOrWhiteSpace(f.Id))
                .Select(f => f.Id)
                .ToArray();
            var uiDiagnostics = UiLayoutLinter.LintBytes(
                uiBytes,
                virtualPath,
                nc.CustomControls,
                lowerAssetSet,
                requireStrictPoeEncoding: options.RequireStrictUiEncoding,
                knownSprites: declaredSpriteNames,
                knownFontIds: knownFontIds.Length > 0 ? knownFontIds : null);
            diagnostics.AddRange(uiDiagnostics);
        }

        return new ValidationReport(diagnostics);
    }

    private static bool ContainsModsSegment(string normalizedPath) =>
        normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Any(segment => segment.Equals("mods", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Detects collisions across a set of dual-side mods (duplicate IDs, overlapping replaced/overlay paths,
    /// custom opcodes, GEAL built-ins, custom UI controls, and content registry entries).
    /// </summary>
    public static IReadOnlyList<CrossModConflict> DetectConflicts(IEnumerable<DualModManifest> manifests)
    {
        var list = manifests.ToList();
        var conflicts = new List<CrossModConflict>();

        var modIds = new Dictionary<string, DualModManifest>(StringComparer.OrdinalIgnoreCase);
        var pathOwners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var opcodeOwners = new Dictionary<ushort, (string ModId, string Name)>();
        var gealOwners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var controlOwners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var registryOwners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var spriteOwners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var uiFontOwners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var installedFontOwners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var actionOwners = new Dictionary<ushort, (string Mod, ActionAliasDeclaration Alias)>();
        var shaderNodePrefixOwners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var shaderNodeTargetOwners = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var mod in list)
        {
            if (modIds.TryGetValue(mod.Id, out _))
            {
                conflicts.Add(new("CNF001", "ModId", mod.Id, mod.Id, mod.Id, $"Duplicate mod id '{mod.Id}'."));
                continue;
            }
            modIds[mod.Id] = mod;

            if (mod.NativeClient is not { } nc)
                continue;

            CheckActionConflicts(mod.Id, nc.ActionAliases, actionOwners, conflicts);

            // Check both replaces and overlays for virtual path collisions
            var allPaths = nc.Replaces.Concat(nc.Overlays)
                .Select(NormalizeVirtualPath)
                .Distinct(StringComparer.OrdinalIgnoreCase);

            foreach (string path in allPaths)
            {
                if (pathOwners.TryGetValue(path, out string? existing))
                {
                    conflicts.Add(new("CNF002", "FilePath", path, existing, mod.Id,
                        $"Virtual path '{path}' is claimed by both '{existing}' and '{mod.Id}'."));
                }
                else
                {
                    pathOwners[path] = mod.Id;
                }

                if (shaderNodeTargetOwners.TryGetValue(path, out List<string>? shaderMods))
                {
                    foreach (string shaderMod in shaderMods)
                    {
                        conflicts.Add(new("CNF002", "FilePath", path, shaderMod, mod.Id,
                            $"Virtual path '{path}' is patched by shaderNodes in '{shaderMod}' " +
                            $"and replaced/overlaid by '{mod.Id}'."));
                    }
                }
            }

            if (nc.ShaderNodes is { Count: > 0 })
            {
                if (ShaderNodeMerger.TryNormalizeModIdPrefix(mod.Id, out string modPrefix))
                {
                    if (shaderNodePrefixOwners.TryGetValue(modPrefix, out string? existingPrefixMod))
                    {
                        conflicts.Add(new("CNF016", "ShaderNodePrefix", modPrefix, existingPrefixMod, mod.Id,
                            $"ShaderNodes prefix '{modPrefix}_' collides between " +
                            $"'{existingPrefixMod}' and '{mod.Id}'."));
                    }
                    else
                    {
                        shaderNodePrefixOwners[modPrefix] = mod.Id;
                    }
                }

                foreach (string targetPath in nc.ShaderNodes.Keys)
                {
                    if (!ShaderNodeMerger.IsValidTargetNodePath(targetPath))
                    {
                        continue;
                    }

                    string normTarget = ShaderNodeMerger.NormalizeTargetPath(targetPath);
                    if (pathOwners.TryGetValue(normTarget, out string? existingPathMod)
                        && !existingPathMod.Equals(mod.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        conflicts.Add(new("CNF002", "FilePath", normTarget, existingPathMod, mod.Id,
                            $"Virtual path '{normTarget}' is replaced/overlaid by '{existingPathMod}' " +
                            $"and patched by shaderNodes in '{mod.Id}'."));
                    }

                    if (!shaderNodeTargetOwners.TryGetValue(normTarget, out List<string>? owners))
                    {
                        owners = [];
                        shaderNodeTargetOwners[normTarget] = owners;
                    }

                    owners.Add(mod.Id);
                }
            }

            foreach (var op in nc.CustomOpcodes)
            {
                if (opcodeOwners.TryGetValue(op.Id, out var existing))
                {
                    conflicts.Add(new("CNF003", "CustomOpcode", $"0x{op.Id:X4} ({op.Name})", existing.ModId, mod.Id,
                        $"Custom opcode {op.Id} (0x{op.Id:X4}) collides between '{existing.ModId}' ({existing.Name}) and '{mod.Id}' ({op.Name})."));
                }
                else
                {
                    opcodeOwners[op.Id] = (mod.Id, op.Name);
                }
            }

            foreach (string builtin in nc.GealBuiltins)
            {
                if (string.IsNullOrWhiteSpace(builtin)) continue;
                if (gealOwners.TryGetValue(builtin, out string? existing))
                {
                    conflicts.Add(new("CNF004", "GealBuiltin", builtin, existing, mod.Id,
                        $"GEAL built-in '{builtin}' is registered by both '{existing}' and '{mod.Id}'."));
                }
                else
                {
                    gealOwners[builtin] = mod.Id;
                }
            }

            foreach (string control in nc.CustomControls)
            {
                if (string.IsNullOrWhiteSpace(control)) continue;
                if (controlOwners.TryGetValue(control, out string? existing))
                {
                    conflicts.Add(new("CNF005", "CustomControl", control, existing, mod.Id,
                        $"Custom UI control '{control}' is registered by both '{existing}' and '{mod.Id}'."));
                }
                else
                {
                    controlOwners[control] = mod.Id;
                }
            }

            foreach (var reg in nc.ContentRegistries)
            {
                string key = $"{reg.Table}:{reg.EntryId}";
                if (registryOwners.TryGetValue(key, out string? existing))
                {
                    conflicts.Add(new("CNF006", "ContentRegistry", key, existing, mod.Id,
                        $"Content registry entry '{key}' is declared by both '{existing}' and '{mod.Id}'."));
                }
                else
                {
                    registryOwners[key] = mod.Id;
                }
            }

            foreach (SpritePatchDeclaration sprite in nc.SpritePatches)
            {
                if (string.IsNullOrWhiteSpace(sprite.Name))
                {
                    continue;
                }

                string spriteKey = sprite.Name.Trim();
                if (spriteOwners.TryGetValue(spriteKey, out string? existing))
                {
                    conflicts.Add(new("CNF011", "SpriteSheetEntry", spriteKey, existing, mod.Id,
                        $"UI sprite name '{spriteKey}' in art/uiimages1.txt is declared by both '{existing}' and '{mod.Id}'."));
                }
                else
                {
                    spriteOwners[spriteKey] = mod.Id;
                }
            }

            foreach (UiFontDeclaration font in nc.UiFonts ?? [])
            {
                if (font is null)
                {
                    continue;
                }

                string fontId = (font.Id ?? string.Empty).Trim();
                bool fontIdCollisionReported = false;
                string? fontIdExistingMod = null;
                if (fontId.Length > 0)
                {
                    if (uiFontOwners.TryGetValue(fontId, out string? existing))
                    {
                        fontIdCollisionReported = true;
                        fontIdExistingMod = existing;
                        conflicts.Add(new("CNF012", "UiFont", $"Fonts.{fontId}", existing, mod.Id,
                            $"UI font id 'Fonts.{fontId}' is declared by both '{existing}' and '{mod.Id}'."));
                    }
                    else
                    {
                        uiFontOwners[fontId] = mod.Id;
                    }
                }

                string typefaceId = font.EffectiveTypefaceId;
                if (typefaceId.Length > 0)
                {
                    if (installedFontOwners.TryGetValue(typefaceId, out string? existing))
                    {
                        bool sameLogicalId = fontIdCollisionReported &&
                            string.Equals(fontId, typefaceId, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(fontIdExistingMod, existing, StringComparison.OrdinalIgnoreCase);
                        if (!sameLogicalId)
                        {
                            conflicts.Add(new("CNF012", "UiFont", $"InstalledFont.{typefaceId}", existing, mod.Id,
                                $"UI InstalledFont id '{typefaceId}' is declared by both '{existing}' and '{mod.Id}'."));
                        }
                    }
                    else
                    {
                        installedFontOwners[typefaceId] = mod.Id;
                    }
                }
            }
        }

        return conflicts;
    }

    /// <summary>
    /// Detects cross-mod <c>shaderNodes</c> collisions across snippet payloads: colliding normalized
    /// mod-ID prefixes, cross-mod prefix squatting, and duplicate <c>FRAGMENT</c>/<c>DECLARATIONS</c> names
    /// globally across all <c>shaders/renderer/nodes/*.ffx</c> files.
    /// </summary>
    public static IReadOnlyList<CrossModConflict> DetectShaderNodeConflicts(IEnumerable<ShaderNodeSnippet> snippets)
    {
        ArgumentNullException.ThrowIfNull(snippets);

        var list = snippets.ToList();
        var conflicts = new List<CrossModConflict>();
        var prefixOwners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (ShaderNodeSnippet snippet in list)
        {
            if (!ShaderNodeMerger.TryNormalizeModIdPrefix(snippet.ModId, out string modPrefix))
            {
                continue;
            }

            if (prefixOwners.TryGetValue(modPrefix, out string? existingMod)
                && !existingMod.Equals(snippet.ModId, StringComparison.OrdinalIgnoreCase))
            {
                conflicts.Add(new(
                    "CNF016",
                    "ShaderNodePrefix",
                    modPrefix,
                    existingMod,
                    snippet.ModId,
                    $"ShaderNodes prefix '{modPrefix}_' collides between '{existingMod}' and '{snippet.ModId}'."));
            }
            else
            {
                prefixOwners[modPrefix] = snippet.ModId;
            }
        }

        var blockOwners = new Dictionary<(ShaderNodeBlockKind Kind, string Name), (string ModId, string Target)>();
        foreach (ShaderNodeSnippet snippet in list)
        {
            if (string.IsNullOrWhiteSpace(snippet.ModId)
                || !ShaderNodeMerger.IsValidTargetNodePath(snippet.TargetPath))
            {
                continue;
            }

            if (!ShaderNodeMerger.TryNormalizeModIdPrefix(snippet.ModId, out string modPrefix))
            {
                conflicts.Add(new(
                    "CNF016",
                    "InvalidShaderNode",
                    snippet.SourcePath,
                    snippet.ModId,
                    snippet.ModId,
                    $"Mod ID '{snippet.ModId}' cannot be normalized into a valid shader node prefix."));
                continue;
            }

            string normTarget = ShaderNodeMerger.NormalizeTargetPath(snippet.TargetPath);
            IReadOnlyList<ShaderNodeBlock> blocks;
            try
            {
                blocks = ShaderNodeMerger.ParseBlocks(snippet.Content, snippet.SourcePath, strictBlocksOnly: true);
            }
            catch (InvalidDataException ex)
            {
                conflicts.Add(new(
                    "CNF016",
                    "InvalidShaderNode",
                    snippet.SourcePath,
                    snippet.ModId,
                    snippet.ModId,
                    ex.Message));
                continue;
            }

            foreach (ShaderNodeBlock block in blocks)
            {
                foreach (var (otherPrefix, otherModId) in prefixOwners)
                {
                    if (!otherModId.Equals(snippet.ModId, StringComparison.OrdinalIgnoreCase)
                        && otherPrefix.Length > modPrefix.Length
                        && block.Name.StartsWith(otherPrefix + "_", StringComparison.OrdinalIgnoreCase)
                        && block.Name.Length > otherPrefix.Length + 1)
                    {
                        conflicts.Add(new(
                            "CNF016",
                            "ShaderNodeNamespace",
                            $"{normTarget}:{block.Kind}:{block.Name}",
                            otherModId,
                            snippet.ModId,
                            $"{block.Kind} '{block.Name}' in mod '{snippet.ModId}' collides with " +
                            $"mod '{otherModId}' namespace prefix '{otherPrefix}_'."));
                    }
                }

                var key = (block.Kind, block.Name.ToLowerInvariant());
                if (blockOwners.TryGetValue(key, out var existingOwner))
                {
                    string message = existingOwner.Target.Equals(normTarget, StringComparison.OrdinalIgnoreCase)
                        ? $"Duplicate {block.Kind} '{block.Name}' in '{normTarget}': " +
                          $"declared by both '{existingOwner.ModId}' and '{snippet.ModId}'."
                        : $"Duplicate {block.Kind} '{block.Name}' across shader node files " +
                          $"('{existingOwner.Target}' in '{existingOwner.ModId}' and " +
                          $"'{normTarget}' in '{snippet.ModId}').";
                    conflicts.Add(new(
                        "CNF016",
                        "ShaderNodeBlock",
                        $"{normTarget}:{block.Kind}:{block.Name}",
                        existingOwner.ModId,
                        snippet.ModId,
                        message));
                }
                else
                {
                    blockOwners[key] = (snippet.ModId, normTarget);
                }
            }
        }

        return conflicts;
    }

    internal static List<ShaderNodeSnippet> LoadShaderNodes(string payloadDir, DualModManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        IReadOnlyDictionary<string, IReadOnlyList<string>>? shaderNodes = manifest.NativeClient?.ShaderNodes;
        if (shaderNodes is not { Count: > 0 })
        {
            return [];
        }

        if (!IsPhysicalPath(payloadDir))
        {
            throw new InvalidDataException(
                $"Shader node payload directory '{payloadDir}' uses a symbolic link or junction and cannot be loaded.");
        }

        if (!Directory.Exists(payloadDir))
        {
            return [];
        }

        var snippets = new List<ShaderNodeSnippet>();
        foreach (var (targetPath, snippetPaths) in shaderNodes.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!ShaderNodeMerger.IsValidTargetNodePath(targetPath))
            {
                continue;
            }

            string normTarget = ShaderNodeMerger.NormalizeTargetPath(targetPath);
            foreach (string rawRel in snippetPaths ?? [])
            {
                if (!IsSafeRelativeVirtualPath(rawRel))
                {
                    continue;
                }

                string normalized = NormalizeVirtualPath(rawRel);
                string? filePath = ResolvePhysicalRelativeFile(payloadDir, normalized);
                if (filePath is null)
                {
                    throw new InvalidDataException(
                        $"Declared shaderNodes snippet '{normalized}' for target '{normTarget}' " +
                        "could not be resolved as a physical file.");
                }

                string content = ClientTextEncoding.DecodeText(File.ReadAllBytes(filePath));
                snippets.Add(new ShaderNodeSnippet(manifest.Id, normTarget, normalized, content));
            }
        }

        return snippets;
    }

    internal static string? ResolvePhysicalRelativeFile(string rootDir, string normalizedRelativePath) =>
        ResolvePhysicalRelativeFile(rootDir, normalizedRelativePath, out _);

    internal static string? ResolvePhysicalRelativeFile(
        string rootDir,
        string normalizedRelativePath,
        out bool rejectedAsSymlink)
    {
        rejectedAsSymlink = false;
        string[] segments = normalizedRelativePath.Split('/');
        string currentDir = rootDir;
        for (int i = 0; i < segments.Length - 1; i++)
        {
            List<string> matchingDirs = Directory.EnumerateDirectories(currentDir)
                .Where(d => Path.GetFileName(d).Equals(segments[i], StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (matchingDirs.Count > 1)
            {
                throw new InvalidDataException(
                    $"Ambiguous shader node path '{normalizedRelativePath}': " +
                    $"multiple case-insensitive directory matches for '{segments[i]}'.");
            }

            string? nextDir = matchingDirs.Count == 1 ? matchingDirs[0] : null;
            if (nextDir is null)
            {
                foreach (string entry in Directory.EnumerateFileSystemEntries(currentDir))
                {
                    if (Path.GetFileName(entry).Equals(segments[i], StringComparison.OrdinalIgnoreCase) &&
                        !IsPhysicalPath(entry))
                    {
                        rejectedAsSymlink = true;
                        return null;
                    }
                }

                return null;
            }

            if (!IsPhysicalPath(nextDir))
            {
                rejectedAsSymlink = true;
                return null;
            }

            currentDir = nextDir;
        }

        string fileName = segments[^1];
        List<string> matchingFiles = Directory.EnumerateFiles(currentDir)
            .Where(f => Path.GetFileName(f).Equals(fileName, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (matchingFiles.Count > 1)
        {
            throw new InvalidDataException(
                $"Ambiguous shader node path '{normalizedRelativePath}': " +
                $"multiple case-insensitive file matches for '{fileName}'.");
        }

        string? filePath = matchingFiles.Count == 1 ? matchingFiles[0] : null;
        if (filePath is null)
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(currentDir))
            {
                if (Path.GetFileName(entry).Equals(fileName, StringComparison.OrdinalIgnoreCase) &&
                    !IsPhysicalPath(entry))
                {
                    rejectedAsSymlink = true;
                    return null;
                }
            }

            return null;
        }

        if (!IsPhysicalPath(filePath))
        {
            rejectedAsSymlink = true;
            return null;
        }

        return filePath;
    }

    /// <summary>
    /// Validates a standalone <c>.datpatch.json</c> payload (JSON syntax, schema table membership,
    /// <see cref="AppendableRegistryTables"/> for <c>append</c>, hard rejection of closed
    /// <c>Stats</c>/<c>ItemClasses</c> tables for <c>append</c>, and valid <c>allocateDeadStat</c> slots).
    /// </summary>
    public static ValidationReport ValidateDatPatchJson(
        string json,
        string? expectedModId = null,
        string? filePath = null) =>
        ValidateDatPatchJson(json, expectedModId, filePath, schemaRegistry: null);

    /// <summary>
    /// Validates a standalone <c>.datpatch.json</c> payload against an explicit <see cref="Dat64SchemaRegistry"/>
    /// (falling back to <see cref="Dat64SchemaRegistry.LoadDefault329"/> when <paramref name="schemaRegistry"/> is <see langword="null"/>).
    /// </summary>
    public static ValidationReport ValidateDatPatchJson(
        string json,
        string? expectedModId,
        string? filePath,
        Dat64SchemaRegistry? schemaRegistry)
    {
        var diagnostics = new List<ValidationDiagnostic>();
        ValidateDatPatchJsonCore(() => DatPatchDocument.Parse(json), expectedModId, filePath, diagnostics, schemaRegistry);
        return new ValidationReport(diagnostics);
    }

    /// <summary>
    /// Detects cross-mod collisions across declarative <c>.datpatch.json</c> documents.
    /// Two mods appending distinct entry keys to the SAME <c>.datc64</c> table produce ZERO conflicts;
    /// conflicts are reported only for duplicate <c>(table, entryKey)</c> keys, colliding explicit
    /// <c>allocateDeadStat.preferredSlot</c> assignments, or exceeding the 30-slot dead-stat pool.
    /// </summary>
    public static IReadOnlyList<CrossModConflict> DetectDatPatchConflicts(IEnumerable<DatPatchDocument> patches)
    {
        ArgumentNullException.ThrowIfNull(patches);

        Dat64SchemaRegistry schemaRegistry = Dat64SchemaRegistry.LoadDefault329();
        var conflicts = new List<CrossModConflict>();
        var entryOwners = new Dictionary<(string Table, string Key), string>(TableKeyComparer.Instance);
        var modifyOwners = new Dictionary<(string Table, string Target, string Column), string>(ModifyTargetComparer.Instance);
        var deadSlotOwners = new Dictionary<int, (string ModId, string Key)>();
        int totalDeadStats = 0;
        string? firstDeadStatMod = null;

        var actionOwners = new Dictionary<ushort, (string Mod, ActionAliasDeclaration Alias)>();
        var filterOwners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DatPatchDocument input in patches)
        {
            if (input is null)
            {
                continue;
            }

            DatPatchDocument patch;
            try { patch = SkillPatchExpander.Expand(input); }
            catch (InvalidDataException ex)
            {
                conflicts.Add(new("CNF013", "InvalidDatPatch", input.ModId, input.ModId, input.ModId, ex.Message));
                continue;
            }
            CheckActionConflicts(patch.ModId, patch.ActionAliases, actionOwners, conflicts);
            foreach (var filter in patch.StatFilterOverrides)
            {
                if (string.IsNullOrWhiteSpace(filter.SkillId)) continue;
                if (!filterOwners.TryAdd(filter.SkillId, patch.ModId))
                    conflicts.Add(new("CNF012", "StatFilter", filter.SkillId, filterOwners[filter.SkillId], patch.ModId,
                        $"Conflicting stat filter overrides for '{filter.SkillId}'."));
            }

            foreach (var (rawTableName, tablePatch) in patch.Tables)
            {
                if (tablePatch is null)
                {
                    continue;
                }

                bool hasSchema = schemaRegistry.TryGetTable(rawTableName, out Dat64TableSchema? schema) && schema is not null;
                string canonicalTable = hasSchema ? schema!.Name : rawTableName.Trim();

                foreach (DatAppendEntry entry in tablePatch.Append)
                {
                    if (string.IsNullOrWhiteSpace(entry.Key))
                    {
                        continue;
                    }

                    string trimmedKey = entry.Key.Trim();
                    var tuple = (canonicalTable, trimmedKey);
                    if (entryOwners.TryGetValue(tuple, out string? existingMod))
                    {
                        conflicts.Add(new CrossModConflict(
                            "CNF007",
                            "DatPatchEntry",
                            $"{canonicalTable}:{trimmedKey}",
                            existingMod,
                            patch.ModId,
                            $"Duplicate .datpatch.json entry ('{canonicalTable}', '{trimmedKey}') is declared by both '{existingMod}' and '{patch.ModId}'."));
                    }
                    else
                    {
                        entryOwners[tuple] = patch.ModId;
                    }
                }

                foreach (DatModifyEntry modEntry in tablePatch.Modify)
                {
                    string? targetKey = NormalizeModifyTargetKey(modEntry);
                    if (targetKey is null)
                    {
                        continue;
                    }

                    var mutatedColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (string rawCol in modEntry.Fields.Keys)
                    {
                        mutatedColumns.Add(CanonicalizeColumnName(schema, rawCol));
                    }

                    foreach (var (rawCol, op) in modEntry.ArrayOps)
                    {
                        if (op is { HasOperations: true })
                        {
                            mutatedColumns.Add(CanonicalizeColumnName(schema, rawCol));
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
                                string canonicalCol = CanonicalizeColumnName(schema, rawCol);
                                mutatedColumns.Add($"localizedFields[{canonicalLocale}].{canonicalCol}");
                            }
                        }
                    }

                    foreach (string canonicalCol in mutatedColumns)
                    {
                        var modKey = (canonicalTable, targetKey, canonicalCol);
                        if (modifyOwners.TryGetValue(modKey, out string? existingMod))
                        {
                            if (!existingMod.Equals(patch.ModId, StringComparison.OrdinalIgnoreCase))
                            {
                                conflicts.Add(new CrossModConflict(
                                    "CNF010",
                                    "DatPatchModify",
                                    $"{canonicalTable}[{targetKey}].{canonicalCol}",
                                    existingMod,
                                    patch.ModId,
                                    $"Conflicting in-place modify on '{canonicalTable}[{targetKey}].{canonicalCol}' by both '{existingMod}' and '{patch.ModId}'."));
                            }
                        }
                        else
                        {
                            modifyOwners[modKey] = patch.ModId;
                        }
                    }
                }
            }

            foreach (DeadStatAllocationSpec deadSpec in patch.AllocateDeadStat)
            {
                totalDeadStats++;
                firstDeadStatMod ??= patch.ModId;

                if (!string.IsNullOrWhiteSpace(deadSpec.Key))
                {
                    string trimmedKey = deadSpec.Key.Trim();
                    var tuple = ("Stats", trimmedKey);
                    if (entryOwners.TryGetValue(tuple, out string? existingMod))
                    {
                        conflicts.Add(new CrossModConflict(
                            "CNF007",
                            "DatPatchEntry",
                            $"Stats:{trimmedKey}",
                            existingMod,
                            patch.ModId,
                            $"Duplicate dead-stat entry ('Stats', '{trimmedKey}') is declared by both '{existingMod}' and '{patch.ModId}'."));
                    }
                    else
                    {
                        entryOwners[tuple] = patch.ModId;
                    }
                }

                if (deadSpec.PreferredSlot is int slot)
                {
                    if (deadSlotOwners.TryGetValue(slot, out var existingSlot))
                    {
                        conflicts.Add(new CrossModConflict(
                            "CNF008",
                            "DeadStatSlot",
                            $"Stats[{slot}]",
                            existingSlot.ModId,
                            patch.ModId,
                            $"Dead-stat preferredSlot {slot} collides between '{existingSlot.ModId}' ('{existingSlot.Key}') and '{patch.ModId}' ('{deadSpec.Key}')."));
                    }
                    else
                    {
                        deadSlotOwners[slot] = (patch.ModId, deadSpec.Key);
                    }
                }
            }

            foreach (VoiceLineSpec? line in patch.VoiceLines)
            {
                if (line is null || string.IsNullOrWhiteSpace(line.Id))
                {
                    continue;
                }

                string trimmedId = line.Id.Trim();
                var tuple = ("NPCTextAudio", trimmedId);
                if (entryOwners.TryGetValue(tuple, out string? existingMod))
                {
                    conflicts.Add(new CrossModConflict(
                        "CNF007",
                        "DatPatchEntry",
                        $"NPCTextAudio:{trimmedId}",
                        existingMod,
                        patch.ModId,
                        $"Duplicate .datpatch.json entry ('NPCTextAudio', '{trimmedId}') is declared by both '{existingMod}' and '{patch.ModId}'."));
                }
                else
                {
                    entryOwners[tuple] = patch.ModId;
                }
            }

            if (totalDeadStats > Dat64SchemaRegistry.DeadStatSlots.Count && firstDeadStatMod is not null)
            {
                conflicts.Add(new CrossModConflict(
                    "CNF009",
                    "DeadStatPool",
                    "Stats",
                    firstDeadStatMod,
                    patch.ModId,
                    $"Combined allocateDeadStat requests ({totalDeadStats}) exceed the {Dat64SchemaRegistry.DeadStatSlots.Count} verified dead Stats stock slots."));
                break;
            }
        }

        return conflicts;
    }

    private static DatPatchDocument? ValidateDatPatchJsonCore(
        Func<DatPatchDocument> readPatch,
        string? expectedModId,
        string? filePath,
        List<ValidationDiagnostic> diagnostics,
        Dat64SchemaRegistry? schemaRegistryOverride = null,
        Func<string, bool>? hasAsset = null,
        IReadOnlyList<DatPatchDocument>? companionPatches = null)
    {
        DatPatchDocument doc;
        try
        {
            doc = SkillPatchExpander.Expand(readPatch());
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or ArgumentException)
        {
            diagnostics.Add(new(
                DiagnosticSeverity.Error,
                "DAT001",
                $"Invalid .datpatch.json syntax or schema: {ex.Message}",
                filePath));
            return null;
        }

        if (!string.IsNullOrWhiteSpace(expectedModId) &&
            !doc.ModId.Equals(expectedModId, StringComparison.OrdinalIgnoreCase))
        {
            diagnostics.Add(new(
                DiagnosticSeverity.Error,
                "DAT002",
                $".datpatch.json modId '{doc.ModId}' does not match manifest id '{expectedModId}'.",
                filePath));
        }

        Dat64SchemaRegistry schemaRegistry = schemaRegistryOverride ?? Dat64SchemaRegistry.LoadDefault329();
        foreach (var error in SkillPatchValidator.Validate(doc, schemaRegistry, hasAsset, stock: null, companionPatches))
            diagnostics.Add(new(DiagnosticSeverity.Error, "DAT035", error, filePath));

        var seenEntries = new HashSet<(string Table, string Key)>(TableKeyComparer.Instance);
        var usedPreferredSlots = new HashSet<int>();

        foreach (var (rawTableName, tablePatch) in doc.Tables)
        {
            // Atlas ascendancy nodes are the one PassiveSkills patch Waypoint installs; DAT038 checks them below.
            if (Dat64SchemaRegistry.IsOfflineOnlyPatch(rawTableName, tablePatch))
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "DAT033",
                    $"Table '{rawTableName}' is supported only by the standalone DAT merger; Waypoint cannot install it.", filePath));
                continue;
            }

            if (tablePatch is null)
            {
                continue;
            }

            if (tablePatch.Append.Count > 0 && Dat64SchemaRegistry.RestrictedTables.TryGetValue(rawTableName.Trim(), out string? reason))
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "DAT004", $"Table '{rawTableName}' is closed. {reason}", filePath));
                continue;
            }

            if (!schemaRegistry.TryGetTable(rawTableName, out Dat64TableSchema? tableSchema) || tableSchema is null)
            {
                diagnostics.Add(new(
                    DiagnosticSeverity.Error,
                    "DAT003",
                    $".datpatch.json references unknown 3.29 .datc64 table '{rawTableName}'.",
                    filePath));
                continue;
            }

            string canonicalName = tableSchema.Name;

            if (AscendancyAppendRules.IsAscendancyTable(canonicalName))
            {
                foreach (string error in AscendancyAppendRules.Validate(tablePatch, tableSchema))
                    diagnostics.Add(new(DiagnosticSeverity.Error, AscendancyAppendRules.DiagnosticCode, error, filePath));
            }

            if (AscendancyArtAppendRules.IsAscendancyArtTable(canonicalName))
            {
                foreach (string error in AscendancyArtAppendRules.Validate(tablePatch, tableSchema))
                    diagnostics.Add(new(DiagnosticSeverity.Error, AscendancyArtAppendRules.DiagnosticCode, error, filePath));
            }

            if (AscendancyNodeAppendRules.IsAscendancyNodePatch(canonicalName, tablePatch))
            {
                foreach (string error in AscendancyNodeAppendRules.Validate(tablePatch, tableSchema))
                    diagnostics.Add(new(DiagnosticSeverity.Error, AscendancyNodeAppendRules.DiagnosticCode, error, filePath));
            }

            if (tablePatch.Append.Count > 0)
            {
                if (tablePatch.Append.Count > tableSchema.Policy.MaxTotalRows)
                {
                    diagnostics.Add(new(DiagnosticSeverity.Error, "DAT004",
                        $"Table '{canonicalName}' exceeds its {tableSchema.Policy.MaxTotalRows} row limit.", filePath));
                }
                else if (!Dat64SchemaRegistry.CanAppend(tableSchema))
                {
                    diagnostics.Add(new(
                        DiagnosticSeverity.Error,
                        "DAT005",
                        $"Table '{canonicalName}' is not in the {AppendableRegistryTables.Count} allowlisted append targets.",
                        filePath));
                }

                foreach (DatAppendEntry entry in tablePatch.Append)
                {
                    if (string.IsNullOrWhiteSpace(entry.Key))
                    {
                        diagnostics.Add(new(
                            DiagnosticSeverity.Error,
                            "DAT006",
                            $"Append entry on table '{canonicalName}' must declare a non-empty 'key'.",
                            filePath));
                        continue;
                    }

                    if (!seenEntries.Add((canonicalName, entry.Key.Trim())))
                    {
                        diagnostics.Add(new(
                            DiagnosticSeverity.Error,
                            "DAT007",
                            $"Duplicate append entry key ('{canonicalName}', '{entry.Key}') in mod '{doc.ModId}'.",
                            filePath));
                    }

                    DatLocaleMap.ValidateAndNormalize(
                        tableSchema,
                        entry.LocalizedFields,
                        doc.ModId,
                        $"append '{entry.Key}'",
                        (code, msg) => diagnostics.Add(new(DiagnosticSeverity.Error, code, msg, filePath)));
                }
            }

            if (tablePatch.Modify.Count > 0)
            {
                bool isStats = canonicalName.Equals("Stats", StringComparison.OrdinalIgnoreCase);
                foreach (DatModifyEntry modEntry in tablePatch.Modify)
                {
                    if (isStats)
                    {
                        if (modEntry.RowIndex == Dat64SchemaRegistry.ForbiddenDummyStatRow)
                        {
                            diagnostics.Add(new(
                                DiagnosticSeverity.Error,
                                "DAT008",
                                $"Modifying forbidden Stats row {Dat64SchemaRegistry.ForbiddenDummyStatRow} " +
                                "('dummy_stat_display_nothing') is disallowed.",
                                filePath));
                        }

                        foreach (string colName in modEntry.Fields.Keys)
                        {
                            if (colName.Equals("Id", StringComparison.OrdinalIgnoreCase) ||
                                colName.Equals("HASH32", StringComparison.OrdinalIgnoreCase))
                            {
                                diagnostics.Add(new(
                                    DiagnosticSeverity.Error,
                                    "DAT008",
                                    $"Modifying 'Stats.{colName}' is forbidden because stock Stats IDs/HASH32 " +
                                    "must remain intact for Stat.Checksum compatibility.",
                                    filePath));
                            }
                        }
                    }

                    string modCtx = !string.IsNullOrWhiteSpace(modEntry.Id)
                        ? $"modify '{modEntry.Id}'"
                        : $"modify row {modEntry.RowIndex}";
                    DatLocaleMap.ValidateAndNormalize(
                        tableSchema,
                        modEntry.LocalizedFields,
                        doc.ModId,
                        modCtx,
                        (code, msg) => diagnostics.Add(new(DiagnosticSeverity.Error, code, msg, filePath)));
                }
            }
        }

        if (doc.AllocateDeadStat.Count > Dat64SchemaRegistry.DeadStatSlots.Count)
        {
            diagnostics.Add(new(
                DiagnosticSeverity.Error,
                "DAT009",
                $"Mod '{doc.ModId}' requests {doc.AllocateDeadStat.Count} allocateDeadStat entries, exceeding the {Dat64SchemaRegistry.DeadStatSlots.Count} verified dead stock slots.",
                filePath));
        }

        foreach (DeadStatAllocationSpec deadSpec in doc.AllocateDeadStat)
        {
            if (string.IsNullOrWhiteSpace(deadSpec.Key))
            {
                diagnostics.Add(new(
                    DiagnosticSeverity.Error,
                    "DAT006",
                    "allocateDeadStat entry must declare a non-empty 'key'.",
                    filePath));
            }
            else if (!seenEntries.Add(("Stats", deadSpec.Key.Trim())))
            {
                diagnostics.Add(new(
                    DiagnosticSeverity.Error,
                    "DAT007",
                    $"Duplicate allocateDeadStat key ('Stats', '{deadSpec.Key}') in mod '{doc.ModId}'.",
                    filePath));
            }

            if (deadSpec.PreferredSlot is int slot)
            {
                if (slot == Dat64SchemaRegistry.ForbiddenDummyStatRow)
                {
                    diagnostics.Add(new(
                        DiagnosticSeverity.Error,
                        "DAT009",
                        $"allocateDeadStat '{deadSpec.Key}' requests forbidden Stats row {Dat64SchemaRegistry.ForbiddenDummyStatRow} ('dummy_stat_display_nothing').",
                        filePath));
                }
                else if (!Dat64SchemaRegistry.DeadStatSlotSet.Contains(slot))
                {
                    diagnostics.Add(new(
                        DiagnosticSeverity.Error,
                        "DAT009",
                        $"allocateDeadStat '{deadSpec.Key}' requests Stats row {slot}, which is not in the {Dat64SchemaRegistry.DeadStatSlots.Count} live-verified dead stock slots.",
                        filePath));
                }
                else if (!usedPreferredSlots.Add(slot))
                {
                    diagnostics.Add(new(
                        DiagnosticSeverity.Error,
                        "DAT009",
                        $"Duplicate allocateDeadStat preferredSlot {slot} within mod '{doc.ModId}'.",
                        filePath));
                }
            }

            foreach (string colName in deadSpec.Fields.Keys)
            {
                if (colName.Equals("Id", StringComparison.OrdinalIgnoreCase) ||
                    colName.Equals("HASH32", StringComparison.OrdinalIgnoreCase))
                {
                    diagnostics.Add(new(
                        DiagnosticSeverity.Error,
                        "DAT008",
                        $"allocateDeadStat '{deadSpec.Key}' cannot override 'Stats.{colName}'; stock Stats.Id must remain intact.",
                        filePath));
                }
            }
        }

        foreach (VoiceLineSpec? line in doc.VoiceLines)
        {
            if (line is null)
            {
                diagnostics.Add(new(
                    DiagnosticSeverity.Error,
                    "DAT032",
                    $"Voice line entry in mod '{doc.ModId}' must be an object with 'id', 'npc' and 'file'.",
                    filePath));
                continue;
            }

            if (VoiceLineExpander.ShapeProblem(line) is { } problem)
            {
                diagnostics.Add(new(
                    DiagnosticSeverity.Error,
                    "DAT032",
                    $"Voice line '{line.Id}' in mod '{doc.ModId}' {problem}.",
                    filePath));
            }

            if (!string.IsNullOrWhiteSpace(line.Id))
            {
                string trimmedId = line.Id.Trim();
                if (!seenEntries.Add(("NPCTextAudio", trimmedId)))
                {
                    diagnostics.Add(new(
                        DiagnosticSeverity.Error,
                        "DAT032",
                        $"Voice line '{trimmedId}' in mod '{doc.ModId}' reuses an id already used by another NPCTextAudio append or voice line in this patch.",
                        filePath));
                }
            }
        }

        return doc;
    }

    private static void CheckActionConflicts(string modId, IReadOnlyList<ActionAliasDeclaration>? aliases,
        Dictionary<ushort, (string Mod, ActionAliasDeclaration Alias)> owners, List<CrossModConflict> conflicts)
    {
        foreach (var alias in aliases ?? [])
        {
            if (string.IsNullOrWhiteSpace(alias?.NewActionId)) continue;
            ushort hash = PoeHashing.Hash16ActionFold(alias.NewActionId);
            if (owners.TryAdd(hash, (modId, alias))) continue;
            var previous = owners[hash];
            // Each file can inherit the same manifest declaration.
            if (previous.Mod == modId && previous.Alias == alias) continue;
            conflicts.Add(new("CNF014", "ActionAliases", alias.NewActionId, previous.Mod, modId,
                $"ActionTypes HASH16 collision 0x{hash:X4} between '{previous.Alias.NewActionId}' and '{alias.NewActionId}'."));
        }
    }

    private static void ValidateIntraModDatPatchCollisions(
        string modId,
        IReadOnlyList<DatPatchDocument> modPatches,
        List<ValidationDiagnostic> diagnostics)
    {
        IReadOnlyList<CrossModConflict> internalConflicts = DetectDatPatchConflicts(modPatches);
        foreach (CrossModConflict conflict in internalConflicts)
        {
            string code = conflict.Code switch
            {
                "CNF007" => "DAT007",
                "CNF014" => "DAT036",
                _ => "DAT009",
            };
            diagnostics.Add(new(
                DiagnosticSeverity.Error,
                code,
                $"Intra-mod .datpatch.json collision in '{modId}': {conflict.Message}"));
        }
    }

    private static string? NormalizeModifyTargetKey(DatModifyEntry entry)
    {
        if (entry.RowIndex.HasValue)
        {
            return $"row:{entry.RowIndex.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
        }

        if (!string.IsNullOrWhiteSpace(entry.Id))
        {
            return $"id:{entry.Id.Trim()}";
        }

        return null;
    }

    private static string CanonicalizeColumnName(Dat64TableSchema? schema, string rawColumn)
    {
        if (schema is not null && schema.TryResolveColumn(rawColumn, out Dat64ColumnSchema? col) && col is not null)
        {
            return col.Name;
        }

        return rawColumn.Trim();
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

    private sealed class TableKeyComparer : IEqualityComparer<(string Table, string Key)>
    {
        public static readonly TableKeyComparer Instance = new();

        public bool Equals((string Table, string Key) x, (string Table, string Key) y) =>
            string.Equals(x.Table, y.Table, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.Key, y.Key, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Table, string Key) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Table),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Key));
    }

    /// <summary>
    /// Returns true if a virtual path is properly namespaced under a <c>Mods/&lt;segment&gt;/</c> path
    /// matching the mod id (or its final hyphen-separated component, e.g. <c>harvest-garden</c> -> <c>Mods/Garden/</c> or <c>Mods/harvest-garden/</c>).
    /// </summary>
    public static bool IsModNamespacedPath(string virtualPath, string modId)
    {
        string normalized = NormalizeVirtualPath(virtualPath);
        string[] parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);

        var allowedNamespaces = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { modId };
        // Also allow the short namespace suffix for hyphenated ids (e.g. "harvest-garden" -> "garden")
        int dash = modId.LastIndexOf('-');
        if (dash >= 0 && dash + 1 < modId.Length)
            allowedNamespaces.Add(modId[(dash + 1)..]);

        for (int i = 0; i < parts.Length - 2; i++)
        {
            if (parts[i].Equals("mods", StringComparison.OrdinalIgnoreCase) &&
                allowedNamespaces.Contains(parts[i + 1]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsVfxFile(string virtualPath) =>
        virtualPath.EndsWith(".pet", StringComparison.OrdinalIgnoreCase)
        || virtualPath.EndsWith(".epk", StringComparison.OrdinalIgnoreCase)
        || virtualPath.EndsWith(".trl", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Runs <see cref="VfxAssetParser"/> over one payload <c>.pet</c>/<c>.epk</c>/<c>.trl</c>: parser errors are
    /// <c>VFX001</c> errors, parser warnings <c>VFX002</c> warnings, and a material or file it references inside this
    /// mod's own <c>Mods/&lt;id&gt;/</c> (or <c>Mods/&lt;last-hyphen-segment&gt;/</c>, see <see cref="IsModNamespacedPath"/>)
    /// namespace that the payload does not contain is a <c>VFX003</c> warning. For mods with runtimeAssets,
    /// an eligible effect must be present or declared. References outside the namespace are stock files and are not checked. The file
    /// is checked the way the game gets it: decoded like the packer decodes it and re-encoded as UTF-16LE with a BOM.
    /// </summary>
    private static void ValidateVfxPayloadFile(
        string virtualPath,
        string fullPath,
        string modId,
        HashSet<string> lowerAssetSet,
        RuntimeEffectAssets effects,
        List<ValidationDiagnostic> diagnostics)
    {
        VfxValidationResult result;
        try
        {
            result = ValidateVfxAsDelivered(fullPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, "VFX001", $"Cannot read VFX file '{virtualPath}': {ex.Message}", virtualPath));
            return;
        }

        foreach (string error in result.Errors)
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, "VFX001", $"VFX file '{virtualPath}': {error}", virtualPath));
        }

        foreach (string warning in result.Warnings)
        {
            diagnostics.Add(new(DiagnosticSeverity.Warning, "VFX002", $"VFX file '{virtualPath}': {warning}", virtualPath));
        }

        foreach (string reference in result.ReferencedMaterials.Concat(result.ReferencedFiles).DistinctBy(NormalizeVirtualPath, StringComparer.OrdinalIgnoreCase))
        {
            string normalized = NormalizeVirtualPath(reference);
            if (IsModNamespacedPath(normalized, modId)
                && !lowerAssetSet.Contains(normalized.ToLowerInvariant()) && !effects.IsDeclared(normalized))
            {
                diagnostics.Add(new(
                    effects.RequiresDeclaration(normalized) ? DiagnosticSeverity.Error : DiagnosticSeverity.Warning,
                    "VFX003",
                    $"VFX file '{virtualPath}' references '{reference}' in this mod's namespace, but the payload has no such file.",
                    virtualPath));
            }
        }
    }

    private static void ValidateFxGraphPayloadFile(
        string virtualPath,
        string fullPath,
        string modId,
        HashSet<string> lowerAssetSet,
        HashSet<string> addedModFragmentNames,
        List<ValidationDiagnostic> diagnostics)
    {
        bool AssetExistsOrExternal(string reference)
        {
            if (!IsSafeRelativeVirtualPath(reference))
            {
                return false;
            }

            string normalized = NormalizeVirtualPath(reference);
            return !IsModNamespacedPath(normalized, modId)
                   || lowerAssetSet.Contains(normalized.ToLowerInvariant());
        }

        FxGraphValidationResult result;
        try
        {
            byte[] bytes = File.ReadAllBytes(fullPath);
            result = FxGraphParser.Validate(
                bytes,
                new FxGraphValidationOptions(
                    KnownNodeTypes: null,
                    MaterialExists: AssetExistsOrExternal,
                    TextureExists: AssetExistsOrExternal,
                    RequireStrictEncoding: true));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            diagnostics.Add(new(
                DiagnosticSeverity.Error,
                "FXG001",
                $"Cannot read .fxgraph file '{virtualPath}': {ex.Message}",
                virtualPath));
            return;
        }

        foreach (string error in result.Errors)
        {
            diagnostics.Add(new(
                DiagnosticSeverity.Error,
                "FXG001",
                $"Shader graph '{virtualPath}': {error}",
                virtualPath));
        }

        foreach (string nodeType in result.UsedNodeTypes)
        {
            if (ShaderNodeMerger.HasModIdPrefix(nodeType, modId)
                && !addedModFragmentNames.Contains(nodeType))
            {
                diagnostics.Add(new(
                    DiagnosticSeverity.Error,
                    "FXG001",
                    $"Shader graph '{virtualPath}': node '{nodeType}' uses this mod's prefix " +
                    "but is not declared in shaderNodes.",
                    virtualPath));
            }
        }

        foreach (string warning in result.Warnings)
        {
            diagnostics.Add(new(
                DiagnosticSeverity.Warning,
                "FXG002",
                $"Shader graph '{virtualPath}': {warning}",
                virtualPath));
        }
    }

    public static List<AnimationPatchInput> LoadAnimations(string payload, DualModManifest manifest, ICollection<string>? files = null)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (manifest.NativeClient is not { } nc) return [];
        if (nc.AnimationPatches == null) throw new InvalidDataException("animationPatches must be an array.");
        if (nc.AnimationPatches.Count == 0) return [];
        _ = DualModManifest.ResolveNormalizedPayloadDir(nc);
        if (!IsPhysicalPath(payload))
            throw new InvalidDataException($"Unsafe animation payload '{payload}'.");
        try
        {
            return nc.AnimationPatches.Select(path => AnimationPatchInput.Load(payload, path, manifest.Id, files)).ToList();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException
            or JsonException or NotSupportedException or OverflowException or InvalidOperationException)
        {
            throw new InvalidDataException($"Cannot load animations for mod '{manifest.Id}': {ex.Message}", ex);
        }
    }

    public static List<CrossModConflict> DetectAnimationConflicts(IEnumerable<AnimationPatchInput> inputs) =>
        AnimationPatchMerger.Conflicts(inputs).Select(c => new CrossModConflict("CNF015", "Animation", c.Resource,
            c.First, c.Second, $"Duplicate animation '{c.Resource}' in '{c.First}' and '{c.Second}'.")).ToList();

    private static readonly FrozenSet<string> ActNonActionKeywords = new[]
    {
        "then", "if", "else", "elif", "when", "while", "for"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Extracts <c>&lt;ActionKey&gt; = ...</c> assignments inside <c>{ ... }</c> blocks of a PoE <c>.act</c> file,
    /// ignoring comments, string literals, directives without <c>=</c>, and top-level metadata outside braces.
    /// </summary>
    public static IReadOnlyList<(string Key, int LineNumber)> ExtractActActionKeys(string actText)
    {
        ArgumentNullException.ThrowIfNull(actText);
        var keys = new List<(string Key, int LineNumber)>();
        int braceDepth = 0;
        int line = 1;
        int i = 0;
        int len = actText.Length;

        string? stmtFirstIdent = null;
        int stmtFirstLine = 0;
        bool stmtHasNonIdentFirst = false;
        bool stmtAssigned = false;
        string? prevLineSingleIdent = null;
        int prevLineSingleIdentLine = 0;

        void ResetStatement(bool clearPrevLine = true)
        {
            stmtFirstIdent = null;
            stmtFirstLine = 0;
            stmtHasNonIdentFirst = false;
            stmtAssigned = false;
            if (clearPrevLine)
            {
                prevLineSingleIdent = null;
                prevLineSingleIdentLine = 0;
            }
        }

        void OnNewLine()
        {
            if (braceDepth > 0 && !stmtAssigned && !stmtHasNonIdentFirst && stmtFirstIdent is not null)
            {
                prevLineSingleIdent = stmtFirstIdent;
                prevLineSingleIdentLine = stmtFirstLine;
            }
            else if (stmtAssigned || stmtHasNonIdentFirst)
            {
                prevLineSingleIdent = null;
                prevLineSingleIdentLine = 0;
            }

            ResetStatement(clearPrevLine: false);
        }

        while (i < len)
        {
            char c = actText[i];

            if (c == '\r')
            {
                if (i + 1 < len && actText[i + 1] == '\n') i++;
                OnNewLine();
                line++;
                i++;
                continue;
            }
            if (c == '\n')
            {
                OnNewLine();
                line++;
                i++;
                continue;
            }
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            // Line comment: // ...
            if (c == '/' && i + 1 < len && actText[i + 1] == '/')
            {
                i += 2;
                while (i < len && actText[i] != '\n' && actText[i] != '\r') i++;
                continue;
            }

            // Block comment: /* ... */
            if (c == '/' && i + 1 < len && actText[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < len && !(actText[i] == '*' && actText[i + 1] == '/'))
                {
                    if (actText[i] == '\r')
                    {
                        if (i + 1 < len && actText[i + 1] == '\n') i++;
                        line++;
                    }
                    else if (actText[i] == '\n')
                    {
                        line++;
                    }
                    i++;
                }
                i = Math.Min(i + 2, len);
                continue;
            }

            // Quoted string literal
            if (c == '"')
            {
                prevLineSingleIdent = null;
                prevLineSingleIdentLine = 0;
                if (braceDepth > 0 && !stmtAssigned) stmtHasNonIdentFirst = true;
                i++;
                while (i < len)
                {
                    char sc = actText[i];
                    if (sc == '\\' && i + 1 < len)
                    {
                        i += 2;
                        continue;
                    }
                    if (sc == '\r')
                    {
                        if (i + 1 < len && actText[i + 1] == '\n') i++;
                        line++;
                        i++;
                        continue;
                    }
                    if (sc == '\n')
                    {
                        line++;
                        i++;
                        continue;
                    }
                    i++;
                    if (sc == '"') break;
                }
                continue;
            }

            if (c == '{')
            {
                braceDepth++;
                ResetStatement();
                i++;
                continue;
            }

            if (c == '}')
            {
                if (braceDepth > 0) braceDepth--;
                ResetStatement();
                i++;
                continue;
            }

            if (c == ';')
            {
                ResetStatement();
                i++;
                continue;
            }

            if (c == '=')
            {
                bool isDoubleEquals = i + 1 < len && actText[i + 1] == '=';
                if (isDoubleEquals)
                {
                    prevLineSingleIdent = null;
                    prevLineSingleIdentLine = 0;
                    if (braceDepth > 0 && !stmtAssigned) stmtHasNonIdentFirst = true;
                    i += 2;
                    continue;
                }

                if (braceDepth > 0 && !stmtAssigned && !stmtHasNonIdentFirst)
                {
                    string? keyIdent = stmtFirstIdent ?? prevLineSingleIdent;
                    int keyLine = stmtFirstIdent is not null ? stmtFirstLine : prevLineSingleIdentLine;
                    if (keyIdent is not null)
                    {
                        if (!ActNonActionKeywords.Contains(keyIdent))
                        {
                            keys.Add((keyIdent, keyLine));
                        }
                        stmtAssigned = true;
                        prevLineSingleIdent = null;
                        prevLineSingleIdentLine = 0;
                    }
                }
                i++;
                continue;
            }

            if (char.IsLetter(c) || c == '_')
            {
                int start = i;
                int identLine = line;
                i++;
                while (i < len && (char.IsLetterOrDigit(actText[i]) || actText[i] == '_')) i++;
                prevLineSingleIdent = null;
                prevLineSingleIdentLine = 0;
                if (braceDepth > 0 && !stmtAssigned)
                {
                    if (stmtFirstIdent is null && !stmtHasNonIdentFirst)
                    {
                        stmtFirstIdent = actText[start..i];
                        stmtFirstLine = identLine;
                    }
                    else
                    {
                        // A second identifier before '=' means this is a directive (e.g. "timeline_variation Foo ..."),
                        // not an action assignment "<Key> = ...".
                        stmtHasNonIdentFirst = true;
                    }
                }
                continue;
            }

            prevLineSingleIdent = null;
            prevLineSingleIdentLine = 0;
            if (braceDepth > 0 && !stmtAssigned)
            {
                stmtHasNonIdentFirst = true;
            }
            i++;
        }

        return keys;
    }

    private static void ValidateActPayloadFile(
        string virtualPath,
        string fullPath,
        IReadOnlySet<string> validAnimationKeys,
        List<ValidationDiagnostic> diagnostics)
    {
        string text;
        try
        {
            text = ReadTextAutoEncoding(fullPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, "ACT001", $"Cannot read ACT file '{virtualPath}': {ex.Message}", virtualPath));
            return;
        }

        foreach (var (key, lineNumber) in ExtractActActionKeys(text))
        {
            if (validAnimationKeys.Contains(key))
            {
                continue;
            }

            string? caseMatch = validAnimationKeys.FirstOrDefault(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
            string hint = caseMatch is not null
                ? $" Did you mean '{caseMatch}'?"
                : string.Equals(key, "Walk", StringComparison.OrdinalIgnoreCase) && validAnimationKeys.Contains("Run")
                    ? " Path of Exile uses 'Run' for movement animations."
                    : string.Empty;

            diagnostics.Add(new(
                DiagnosticSeverity.Error,
                "ACT001",
                $"ACT file '{virtualPath}' line {lineNumber} uses unknown animation key '{key}' (not in Animation.dat).{hint}",
                virtualPath,
                lineNumber));
        }
    }

    public static string NormalizeVirtualPath(string path) =>
        path.Replace('\\', '/').Trim().TrimStart('/');

    public static bool IsSafeRelativeVirtualPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains(':'))
            return false;

        string normalized = path.Replace('\\', '/');
        if (normalized.StartsWith('/'))
            return false;

        string[] parts = normalized.Split('/');
        return parts.Length > 0 && parts.All(p => p is not ("" or "." or ".."));
    }

    public static bool IsPhysicalPath(string path)
    {
        for (string? current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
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
        }
        return true;
    }

    public static string ComputeFileSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    /// <summary>
    /// Runs <see cref="VfxAssetParser"/> over a <c>.pet</c>, <c>.epk</c> or <c>.trl</c> file as the game gets it:
    /// decoded like the packer and the Waypoint installer decode it, then re-encoded as UTF-16LE with a BOM and CRLF.
    /// </summary>
    public static VfxValidationResult ValidateVfxAsDelivered(string fullPath)
    {
        byte[] bytes = ModBundlePacker.EncodeClientText(ReadTextAutoEncoding(fullPath));
        return Path.GetExtension(fullPath).ToLowerInvariant() switch
        {
            ".pet" => VfxAssetParser.ValidatePet(bytes),
            ".epk" => VfxAssetParser.ValidateEpk(bytes),
            ".trl" => VfxAssetParser.ValidateTrl(bytes),
            _ => throw new ArgumentException("Not a .pet, .epk or .trl file.", nameof(fullPath)),
        };
    }

    /// <summary>Reads a text file from disk, auto-detecting UTF-16LE/BE (with or without BOM) or UTF-8 and stripping leading BOM characters.</summary>
    public static string ReadTextAutoEncoding(string path) =>
        DecodeTextAutoEncoding(File.ReadAllBytes(path));

    internal static string DecodeTextAutoEncoding(byte[] bytes)
    {
        string text;
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            text = System.Text.Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        }
        else if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            text = System.Text.Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        }
        else if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            text = System.Text.Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        }
        else if (bytes.Length >= 2 && (bytes.Length & 1) == 0 && bytes.AsSpan().IndexOf((byte)0) >= 0)
        {
            int evenZeros = 0;
            int oddZeros = 0;
            for (int i = 0; i < bytes.Length; i += 2)
            {
                if (bytes[i] == 0) evenZeros++;
                if (bytes[i + 1] == 0) oddZeros++;
            }

            if (evenZeros > oddZeros)
            {
                string beText = System.Text.Encoding.BigEndianUnicode.GetString(bytes);
                if (ContainsUnexpectedAsciiControlChar(beText))
                {
                    string leText = System.Text.Encoding.Unicode.GetString(bytes);
                    text = !ContainsUnexpectedAsciiControlChar(leText) ? leText : beText;
                }
                else
                {
                    text = beText;
                }
            }
            else
            {
                text = System.Text.Encoding.Unicode.GetString(bytes);
            }
        }
        else
        {
            text = System.Text.Encoding.UTF8.GetString(bytes);
        }

        return text.TrimStart('\uFEFF');
    }

    private static bool ContainsUnexpectedAsciiControlChar(string text)
    {
        foreach (char c in text)
        {
            if ((c >= '\x01' && c <= '\x08') || (c >= '\x0B' && c <= '\x0C') || (c >= '\x0E' && c <= '\x1F'))
            {
                return true;
            }
        }

        return false;
    }

    private static void ValidateNativeClientSection(
        DualModManifest manifest,
        NativeClientManifest nc,
        SemVer? currentSdkVersion,
        IReadOnlyList<DatPatchDocument>? companionPatches,
        List<ValidationDiagnostic> diagnostics)
    {
        if (!SemVerRange.TryParse(nc.SdkVersionRange, out var range) || range is null)
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, "NC001",
                $"Invalid nativeClient.sdkVersionRange '{nc.SdkVersionRange}'."));
        }
        else if (currentSdkVersion is { } sdkVer && !range.IsSatisfiedBy(sdkVer))
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, "NC002",
                $"Mod '{manifest.Id}' requires SDK version '{nc.SdkVersionRange}', which is incompatible with installed SDK '{sdkVer}'."));
        }

        if (nc.SupportedBuilds.Count == 0)
        {
            diagnostics.Add(new(DiagnosticSeverity.Warning, "NC003",
                "nativeClient.supportedBuilds is empty; expected 3.29.3d and/or 3.29.3c."));
        }
        else
        {
            foreach (string build in nc.SupportedBuilds)
            {
                if (!SupportedClientBuilds.Contains(build))
                {
                    diagnostics.Add(new(DiagnosticSeverity.Error, "NC004",
                        $"Unsupported client build '{build}'. NativeMods targets 3.29.3c and 3.29.3d only."));
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(nc.Assembly) && !DualModManifest.IsSafeAssemblyFileName(nc.Assembly))
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, "NC005",
                $"Invalid nativeClient.assembly '{nc.Assembly}'. Must be a single .dll filename with no path separators."));
        }

        if (!string.IsNullOrWhiteSpace(nc.AssemblySha256) && !DualModManifest.IsValidSha256(nc.AssemblySha256))
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, "NC006",
                "nativeClient.assemblySha256 must be a 64-character hex SHA-256 string."));
        }

        if (!string.IsNullOrWhiteSpace(nc.BundleSha256) && !DualModManifest.IsValidSha256(nc.BundleSha256))
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, "NC007",
                "nativeClient.bundleSha256 must be a 64-character hex SHA-256 string."));
        }

        if (nc.RawAccess)
        {
            if (string.IsNullOrWhiteSpace(nc.RawAccessJustification))
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "NC008",
                    "nativeClient.rawAccess is true, so nativeClient.rawAccessJustification must explain why Raw memory/hook access is needed."));
            }
            else
            {
                diagnostics.Add(new(DiagnosticSeverity.Warning, "NC009",
                    $"Mod '{manifest.Id}' requests Raw memory/hook access: {nc.RawAccessJustification}"));
            }
        }

        foreach (string path in nc.Overlays)
        {
            if (!IsSafeRelativeVirtualPath(path))
                diagnostics.Add(new(DiagnosticSeverity.Error, "NC010", $"Unsafe overlay virtual path '{path}'.", path));
        }

        foreach (string path in nc.Replaces)
        {
            if (!IsSafeRelativeVirtualPath(path))
                diagnostics.Add(new(DiagnosticSeverity.Error, "NC011", $"Unsafe replaces virtual path '{path}'.", path));
        }

        RuntimeEffectAssets.ValidateManifestDeclarations(manifest, diagnostics);

        foreach (var error in ActionCatalog.Validate(
                     new DatPatchDocument { ModId = manifest.Id, Depends = manifest.Depends, ActionAliases = nc.ActionAliases },
                     companionPatches))
            diagnostics.Add(new(DiagnosticSeverity.Error, "DAT035", error));

        foreach (string patchPath in nc.DatPatches)
        {
            if (!IsSafeRelativeVirtualPath(patchPath))
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "NC022", $"Unsafe datPatches relative path '{patchPath}'.", patchPath));
            }
            else if (!patchPath.EndsWith(".datpatch.json", StringComparison.OrdinalIgnoreCase))
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "NC023",
                    $"Invalid datPatches entry '{patchPath}'. Declared dat patches must use the '.datpatch.json' extension.", patchPath));
            }
        }

        var seenSpriteNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (SpritePatchDeclaration sprite in nc.SpritePatches)
        {
            if (string.IsNullOrWhiteSpace(sprite.Name) || sprite.Name.IndexOfAny(['"', '\r', '\n']) >= 0)
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "NC024",
                    $"Invalid spritePatches entry name '{sprite.Name}': must be non-empty and contain no quotes or newlines."));
            }
            else if (!seenSpriteNames.Add(sprite.Name.Trim()))
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "NC025",
                    $"Duplicate spritePatches name '{sprite.Name}' within mod '{manifest.Id}'."));
            }

            if (string.IsNullOrWhiteSpace(sprite.Texture) || !IsSafeRelativeVirtualPath(sprite.Texture))
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "NC024",
                    $"Invalid spritePatches texture path '{sprite.Texture}' for sprite '{sprite.Name}'."));
            }

            if (sprite.X1 < 0 || sprite.Y1 < 0 || sprite.X2 < sprite.X1 || sprite.Y2 < sprite.Y1)
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "NC024",
                    $"Invalid spritePatches coordinates ({sprite.X1}, {sprite.Y1}, {sprite.X2}, {sprite.Y2}) for sprite '{sprite.Name}'."));
            }
        }

        foreach (string path in nc.AnimationPatches ?? [])
            if (!IsSafeRelativeVirtualPath(path) || !path.EndsWith(".animpatch.json", StringComparison.OrdinalIgnoreCase))
                diagnostics.Add(new(DiagnosticSeverity.Error, "ANI001", $"Unsafe or invalid animation patch path '{path}'."));

        foreach (string textPatchPath in nc.TextPatches)
        {
            if (!IsSafeRelativeVirtualPath(textPatchPath))
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "NC026", $"Unsafe textPatches relative path '{textPatchPath}'.", textPatchPath));
            }
            else if (!textPatchPath.EndsWith(".textpatch.json", StringComparison.OrdinalIgnoreCase))
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "NC027",
                    $"Invalid textPatches entry '{textPatchPath}'. Declared text patches must use the '.textpatch.json' extension.", textPatchPath));
            }
        }

        ValidateUiFontDeclarations(manifest, nc, diagnostics);

        var seenOpcodes = new HashSet<ushort>();
        foreach (var op in nc.CustomOpcodes)
        {
            if (op.Id == 0)
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "NC012",
                    $"Custom opcode '{op.Name}' cannot use reserved id 0."));
            }
            else if (!seenOpcodes.Add(op.Id))
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "NC013",
                    $"Duplicate custom opcode id {op.Id} (0x{op.Id:X4}) within mod '{manifest.Id}'."));
            }

            if (string.IsNullOrWhiteSpace(op.Name))
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "NC014",
                    $"Custom opcode {op.Id} must declare a non-empty name."));
            }
        }

        foreach (var reg in nc.ContentRegistries)
        {
            if (string.IsNullOrWhiteSpace(reg.Table) || string.IsNullOrWhiteSpace(reg.EntryId))
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "NC015",
                    "Content registry entries must specify both 'table' and 'entryId'."));
                continue;
            }

            string tableName = reg.Table.Trim();
            if (Dat64SchemaRegistry.IsOfflineOnlyTable(tableName))
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "NC028",
                    $"Content registry table '{reg.Table}' is supported only by the standalone DAT merger; Waypoint cannot install it."));
            }
            else if (tableName.Equals("ActionTypes", StringComparison.OrdinalIgnoreCase) &&
                     !(nc.ActionAliases?.Any(a => a?.NewActionId == reg.EntryId) ?? false))
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "NC016",
                    $"ActionTypes entry '{reg.EntryId}' requires a matching actionAliases declaration."));
            }
            else if (ClosedRegistryTables.Contains(tableName))
            {
                string closedMessage = tableName.Equals("Stats", StringComparison.OrdinalIgnoreCase)
                    ? "Content registry table 'Stats' is closed in 3.29 (row count must remain 23,362 / 0x5b42 because 0x5b43 is compiled StatId::INVALID across 35+ sites and 4 fixed-size tables OOB on statId >= 0x5b43). " +
                      "Use in-place non-ID column edits, Phase 3 dead-slot allocation (30 unused old_do_not_use_*/currently_unused_* stock rows keeping stock Id + Route A Metadata/StatDescriptions/*.txt overlays), or unbounded high-ID StatsComponent (0x1b3 varint) entity stats instead."
                    : $"Content registry table '{reg.Table}' is closed. {Dat64SchemaRegistry.RestrictedTables[tableName]}";
                diagnostics.Add(new(DiagnosticSeverity.Error, "NC016", closedMessage));
            }
            else if (!AppendableRegistryTables.Contains(tableName))
            {
                diagnostics.Add(new(DiagnosticSeverity.Warning, "NC018",
                    $"Content registry table '{reg.Table}' has not yet been verified appendable in 3.29."));
            }

            if (!reg.Mode.Equals("append", StringComparison.OrdinalIgnoreCase))
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "NC019",
                    $"Content registry mode '{reg.Mode}' is unsupported; 3.29 tables only allow 'append' (never in-place insertion)."));
            }
        }

        if (nc.ServerHalf is { } sh)
        {
            if (!DualModManifest.IsValidId(sh.Id))
                diagnostics.Add(new(DiagnosticSeverity.Error, "NC020", $"Invalid serverHalf.id '{sh.Id}'."));
            if (!SemVer.TryParse(sh.MinVersion, out _))
                diagnostics.Add(new(DiagnosticSeverity.Error, "NC021", $"Invalid serverHalf.minVersion '{sh.MinVersion}'."));
        }
    }

    /// <summary>
    /// Validates declarative <c>nativeClient.uiFonts</c> declarations (without disk access).
    /// Diagnostics: <c>FNT001</c> invalid id/typefaceId/typeface, <c>FNT002</c> unsafe/unescaped or
    /// wrong-extension/out-of-namespace file path, <c>FNT004</c> invalid size/style, and <c>FNT005</c>
    /// duplicate font id or InstalledFont id within the same mod. Missing payload files emit <c>FNT003</c>
    /// in <see cref="ValidatePackageDirectory(string, SemVer?, PackageValidationOptions?)"/>.
    /// </summary>
    private static void ValidateUiFontDeclarations(
        DualModManifest manifest,
        NativeClientManifest nc,
        List<ValidationDiagnostic> diagnostics)
    {
        var seenFontIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenInstalledFontIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (UiFontDeclaration font in nc.UiFonts ?? [])
        {
            if (font is null)
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "FNT001",
                    "nativeClient.uiFonts entries must be JSON objects with 'id', 'typeface', and 'file'."));
                continue;
            }

            string rawId = font.Id ?? string.Empty;
            string rawTypefaceId = font.TypefaceId ?? string.Empty;
            bool validId = IsSafeUiFontIdentifier(rawId);
            bool validTypefaceId = rawTypefaceId.Length == 0 || IsSafeUiFontIdentifier(rawTypefaceId);
            if (!validId)
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "FNT001",
                    $"Invalid nativeClient.uiFonts id '{rawId}' for mod '{manifest.Id}': must be a non-empty ASCII identifier (letters, digits, underscore; not starting with a digit) and contain no XML-breaking characters."));
            }
            else if (!seenFontIds.Add(rawId.Trim()))
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "FNT005",
                    $"Duplicate nativeClient.uiFonts id 'Fonts.{rawId.Trim()}' within mod '{manifest.Id}'."));
            }

            if (!validTypefaceId)
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "FNT001",
                    $"Invalid nativeClient.uiFonts typefaceId '{rawTypefaceId}' for font '{rawId}': must be a non-empty ASCII identifier and contain no XML-breaking characters."));
            }
            else if (rawTypefaceId.Length > 0 || validId)
            {
                string effectiveTypefaceId = font.EffectiveTypefaceId;
                if (effectiveTypefaceId.Length > 0 && !seenInstalledFontIds.Add(effectiveTypefaceId))
                {
                    diagnostics.Add(new(DiagnosticSeverity.Error, "FNT005",
                        $"Duplicate nativeClient.uiFonts InstalledFont id '{effectiveTypefaceId}' within mod '{manifest.Id}'."));
                }
            }

            if (string.IsNullOrWhiteSpace(font.Typeface) || ContainsXmlUnsafeChars(font.Typeface))
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "FNT001",
                    $"Invalid nativeClient.uiFonts typeface '{font.Typeface}' for font '{rawId}': must be non-empty and contain no XML-breaking characters (< > & \" ')."));
            }

            string rawFile = font.File ?? string.Empty;
            if (string.IsNullOrWhiteSpace(rawFile) ||
                !IsSafeRelativeVirtualPath(rawFile) ||
                rawFile.Any(c => c < 0x20 || c == 0x7F || c is '<' or '>' or '&' or '"' or '\''))
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "FNT002",
                    $"Invalid nativeClient.uiFonts file path '{rawFile}' for font '{rawId}': must be a safe relative virtual path."));
            }
            else
            {
                string normalizedFile = NormalizeVirtualPath(rawFile);
                string ext = Path.GetExtension(normalizedFile);
                if (!ext.Equals(".ttf", StringComparison.OrdinalIgnoreCase) &&
                    !ext.Equals(".otf", StringComparison.OrdinalIgnoreCase))
                {
                    diagnostics.Add(new(DiagnosticSeverity.Error, "FNT002",
                        $"Invalid nativeClient.uiFonts file '{rawFile}' for font '{rawId}': expected a '.ttf' or '.otf' font file."));
                }
                else if (!IsModNamespacedPath(normalizedFile, manifest.Id))
                {
                    diagnostics.Add(new(DiagnosticSeverity.Error, "FNT002",
                        $"nativeClient.uiFonts file '{rawFile}' for font '{rawId}' must live under a 'Mods/<namespace>/' segment matching mod '{manifest.Id}' (e.g. Art/2DArt/Fonts/Mods/{manifest.Id}/{Path.GetFileName(normalizedFile)})."));
                }
            }

            if (font.Size < 1 || font.Size > 512)
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "FNT004",
                    $"Invalid nativeClient.uiFonts size {font.Size} for font '{rawId}': expected 1..512."));
            }

            string style = font.Style?.Trim() ?? string.Empty;
            if (style.Length > 0 &&
                !style.Equals("bold", StringComparison.OrdinalIgnoreCase) &&
                !style.Equals("italic", StringComparison.OrdinalIgnoreCase))
            {
                diagnostics.Add(new(DiagnosticSeverity.Error, "FNT004",
                    $"Invalid nativeClient.uiFonts style '{font.Style}' for font '{rawId}': expected '', 'bold', or 'italic'."));
            }
        }
    }

    private static bool IsSafeUiFontIdentifier(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        string trimmed = value.Trim();
        if (trimmed.Length != value.Length || trimmed.Length > 128)
        {
            return false;
        }

        if (!char.IsAsciiLetter(trimmed[0]) && trimmed[0] != '_')
        {
            return false;
        }

        for (int i = 1; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            if (!char.IsAsciiLetterOrDigit(c) && c != '_')
            {
                return false;
            }
        }

        return true;
    }

    private static bool ContainsXmlUnsafeChars(string value)
    {
        foreach (char c in value)
        {
            if (c < 0x20 || c == 0x7F || c is '<' or '>' or '&' or '"' or '\'')
            {
                return true;
            }
        }

        return false;
    }

    private static void VerifyFileHash(string fullPath, string expectedSha256, string displayPath, string code, List<ValidationDiagnostic> diagnostics)
    {
        if (!DualModManifest.IsValidSha256(expectedSha256))
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, code, $"Malformed expected SHA-256 for '{displayPath}'.", displayPath));
            return;
        }

        string actual = ComputeFileSha256(fullPath);
        if (!actual.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            diagnostics.Add(new(DiagnosticSeverity.Error, code,
                $"SHA-256 mismatch for '{displayPath}': expected {expectedSha256.ToLowerInvariant()}, actual {actual}.", displayPath));
        }
    }
}
