using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LocalExile.Client.AssetPipeline.Audio;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Vfx;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Waypoint;

namespace LocalExile.Client.Cli;

internal sealed class CliUsageException(string message) : Exception(message);

internal sealed class DirectoryBudgetExceededException(string message) : Exception(message);

/// <summary>
/// Main entry point and command dispatcher for the <c>nativemods</c> developer CLI.
/// Supports <c>new</c> (<c>tier1</c>, <c>dual</c>, <c>content</c>, <c>overlay</c>),
/// <c>validate</c>, <c>merge</c>, <c>convert-audio</c>, <c>build</c>, <c>pack</c>, <c>deploy</c>, <c>watch</c>,
/// and <c>inspect</c> (<c>bundles2</c>, <c>ggpk</c>, <c>datc64</c>, <c>mesh</c>, <c>bank</c>, <c>ctl</c>).
/// </summary>
public static class NativeModsCliApp
{
    public const int ExitSuccess = 0;
    public const int ExitFailure = 1;
    public const int ExitUsageError = 2;

    private static readonly JsonSerializerOptions JsonOutputOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    public static int Run(string[] args, TextWriter stdout, TextWriter stderr) =>
        Run(args, stdout, stderr, CancellationToken.None);

    public static int Run(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);

        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage(stdout);
            return ExitSuccess;
        }

        if (args[0] is "-v" or "--version" or "version")
        {
            stdout.WriteLine($"nativemods {SdkVersion.Current}");
            return ExitSuccess;
        }

        string command = args[0].ToLowerInvariant();
        string[] rest = args[1..];

        try
        {
            return command switch
            {
                "export-character-rig" or "import-player-clip" or "verify-player-rig" =>
                    PlayerAnimationCommands.Run(command, rest, stdout),
                "new" => RunNew(rest, stdout, stderr),
                "rebuild-cache" => RunRebuildCache(rest, stdout, stderr),
                "validate-skills" => RunValidateSkills(rest, stdout, stderr),
                "inspect-skill-tables" => InspectSkillTables(rest, stdout),
                "build-vfx" => RunBuildVfx(rest, stdout, stderr),
                "validate-vfx" => RunValidateVfx(rest, stdout, stderr),
                "validate" => RunValidate(rest, stdout, stderr),
                "merge" => RunMerge(rest, stdout, stderr),
                "convert-audio" => RunConvertAudio(rest, stdout, stderr),
                "build" => RunBuild(rest, stdout, stderr),
                "pack" => RunPack(rest, stdout, stderr),
                "deploy" => RunDeploy(rest, stdout, stderr),
                "watch" => RunWatch(rest, stdout, stderr, cancellationToken),
                "inspect" => NativeModsInspectCommands.Run(rest, stdout, stderr, cancellationToken),
                _ => UnknownCommand(args[0], stderr),
            };
        }
        catch (CliUsageException ex)
        {
            stderr.WriteLine($"Error: {ex.Message}");
            return ExitUsageError;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return ExitSuccess;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or ArgumentException or JsonException or NotSupportedException or OverflowException)
        {
            stderr.WriteLine($"Error: {ex.Message}");
            return ExitFailure;
        }
    }

    private static int RunRebuildCache(string[] args, TextWriter stdout, TextWriter stderr)
    {
        string? rootDir = null, clientDir = null, modsDir = null, stockDir = null, serverExportDir = null;
        List<string>? enabledMods = null;
        bool checkOnly = false, cleanOnly = false, jsonOutput = false;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--root" when i + 1 < args.Length: rootDir = args[++i]; break;
                case "--client-dir" when i + 1 < args.Length: clientDir = args[++i]; break;
                case "--mods-dir" when i + 1 < args.Length: modsDir = args[++i]; break;
                case "--stock" when i + 1 < args.Length: stockDir = args[++i]; break;
                case "--server-export-dir" when i + 1 < args.Length: serverExportDir = args[++i]; break;
                case "--enabled-mods" when i + 1 < args.Length:
                    enabledMods = args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                    break;
                case "--check": checkOnly = true; break;
                case "--clean": cleanOnly = true; break;
                case "--json": jsonOutput = true; break;
                default:
                    throw new CliUsageException(
                        "Usage: nativemods rebuild-cache [--root <dir>] [--client-dir <dir>] [--mods-dir <dir>] [--stock <dir>] [--server-export-dir <dir>] [--enabled-mods a,b] [--check|--clean] [--json]");
            }
        }

        string action = cleanOnly ? "clean-cache" : checkOnly ? "check-cache" : "rebuild-cache";
        var response = LeceCacheBridge.Execute(new LeceCacheBridge.BridgeRequest
        {
            Action = action,
            RootDirectory = rootDir,
            ClientDirectory = clientDir,
            ModsDirectory = modsDir,
            StockClientDirectory = stockDir,
            ServerExportDirectory = serverExportDir,
            EnabledModIds = enabledMods,
        });

        if (jsonOutput)
        {
            stdout.WriteLine(JsonSerializer.Serialize(response, JsonOutputOptions));
        }
        else if (!response.Ok)
        {
            stderr.WriteLine($"Error: {response.Error}");
        }
        else
        {
            stdout.WriteLine($"{action}: ok={response.Ok} current={response.IsCurrent} rebuilt={response.Rebuilt} tables={response.MergedTables.Count} overlays={response.GeneratedOverlays.Count} digest={response.ContentRowMapDigest ?? "none"}");
        }

        return response.Ok && (!checkOnly || response.IsCurrent) ? ExitSuccess : ExitFailure;
    }

    private static int RunBuildVfx(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            PrintBuildVfxUsage(stdout);
            return ExitSuccess;
        }

        string? specPath = null;
        string? outDir = null;
        string? stockNodesDir = null;
        bool force = false;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg is "--out" or "-o")
            {
                outDir = RequireValue(args, ref i, arg);
            }
            else if (arg == "--stock-nodes")
            {
                stockNodesDir = RequireValue(args, ref i, arg);
            }
            else if (arg == "--force")
            {
                force = true;
            }
            else if (arg.StartsWith('-'))
            {
                throw new CliUsageException($"Unrecognized option '{arg}' for 'nativemods build-vfx'.");
            }
            else if (specPath is null)
            {
                specPath = arg;
            }
            else
            {
                throw new CliUsageException($"Unexpected positional argument '{arg}' for 'nativemods build-vfx'.");
            }
        }

        if (string.IsNullOrWhiteSpace(specPath))
        {
            throw new CliUsageException(
                "Usage: nativemods build-vfx <spec.json> --out <dir> [--stock-nodes <dir>] [--force]");
        }

        if (string.IsNullOrWhiteSpace(outDir))
        {
            throw new CliUsageException("Missing required '--out <dir>' option for 'nativemods build-vfx'.");
        }

        string fullSpec = Path.GetFullPath(specPath);
        VfxFileGuards.EnsureRegularNonSymlinkFile(fullSpec, "VFX spec file");

        IReadOnlySet<string>? knownNodeTypes = null;
        if (!string.IsNullOrWhiteSpace(stockNodesDir))
        {
            string fullStockNodes = Path.GetFullPath(stockNodesDir);
            if (VfxFileGuards.IsReparsePointOrSymlink(fullStockNodes))
            {
                throw new InvalidDataException(
                    $"Stock nodes directory '{stockNodesDir}' cannot be a symbolic link or reparse point.");
            }

            if (!Directory.Exists(fullStockNodes))
            {
                throw new DirectoryNotFoundException($"Stock nodes directory not found: '{stockNodesDir}'.");
            }

            VfxFileGuards.EnsureDirectoryNotSymlink(fullStockNodes, "Stock nodes directory");
            knownNodeTypes = ShaderNodeMerger.LoadStockFragmentNames(fullStockNodes);
        }

        NeutralVfxSpec spec = NeutralVfxSpec.Parse(ReadBoundedText(fullSpec, MaxVfxSpecFileBytes, "VFX spec file"));
        NeutralVfxBuildResult result = NeutralVfxBuilder.Build(spec, knownNodeTypes);
        string fullOut = Path.GetFullPath(outDir);
        if (!force && Directory.Exists(fullOut))
        {
            foreach (string virtualPath in result.Files.Keys)
            {
                string destPath = Path.Combine(fullOut, virtualPath.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(destPath))
                {
                    throw new InvalidDataException(
                        $"Output file '{virtualPath}' already exists under '{outDir}'. Re-run with '--force' to overwrite.");
                }
            }
        }

        NeutralVfxBuilder.WriteToDirectory(result, fullOut);

        stdout.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Built VFX '{spec.Name}' ({result.Files.Count} file(s)) into '{fullOut}':"));
        foreach (var (virtualPath, bytes) in result.Files.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            stdout.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"  + {virtualPath} ({bytes.Length} bytes)"));
        }

        _ = stderr;
        return ExitSuccess;
    }

    private static int RunValidateVfx(string[] args, TextWriter stdout, TextWriter stderr) =>
        RunValidateVfx(args, stdout, stderr, MaxVfxDirectoryTotalBytes);

    internal static int RunValidateVfx(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        long maxDirectoryTotalBytes)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            PrintValidateVfxUsage(stdout);
            return ExitSuccess;
        }

        string? targetPath = null;
        string? stockNodesDir = null;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg == "--stock-nodes")
            {
                stockNodesDir = RequireValue(args, ref i, arg);
            }
            else if (arg.StartsWith('-'))
            {
                throw new CliUsageException($"Unrecognized option '{arg}' for 'nativemods validate-vfx'.");
            }
            else if (targetPath is null)
            {
                targetPath = arg;
            }
            else
            {
                throw new CliUsageException($"Unexpected positional argument '{arg}' for 'nativemods validate-vfx'.");
            }
        }

        if (string.IsNullOrWhiteSpace(targetPath))
        {
            throw new CliUsageException("Usage: nativemods validate-vfx <path> [--stock-nodes <dir>]");
        }

        IReadOnlySet<string>? knownNodeTypes = null;
        if (!string.IsNullOrWhiteSpace(stockNodesDir))
        {
            string fullStockNodes = Path.GetFullPath(stockNodesDir);
            if (VfxFileGuards.IsReparsePointOrSymlink(fullStockNodes))
            {
                throw new InvalidDataException(
                    $"Stock nodes directory '{stockNodesDir}' cannot be a symbolic link or reparse point.");
            }

            if (!Directory.Exists(fullStockNodes))
            {
                throw new DirectoryNotFoundException($"Stock nodes directory not found: '{stockNodesDir}'.");
            }

            VfxFileGuards.EnsureDirectoryNotSymlink(fullStockNodes, "Stock nodes directory");
            knownNodeTypes = ShaderNodeMerger.LoadStockFragmentNames(fullStockNodes);
        }

        int totalErrors = 0;
        int totalWarnings = 0;
        int siblingFfxCount = 0;
        long totalBytesRead = 0;
        bool budgetExhausted = false;

        string fullTarget = Path.GetFullPath(targetPath);
        if (VfxFileGuards.IsReparsePointOrSymlink(fullTarget))
        {
            throw new InvalidDataException(
                $"VFX input path '{targetPath}' cannot be a symbolic link or reparse point.");
        }

        var filesToValidate = new List<string>();
        bool isDir = Directory.Exists(fullTarget);
        if (isDir)
        {
            VfxFileGuards.EnsureDirectoryNotSymlink(fullTarget, "VFX directory");
            foreach (string pattern in new[] { "*.pet", "*.fxgraph", "*.trl", "*.epk" })
            {
                filesToValidate.AddRange(EnumerateProjectFiles(fullTarget, pattern, MaxVfxDirectoryFileCount));
                if (filesToValidate.Count > MaxVfxDirectoryFileCount)
                {
                    throw new InvalidDataException(
                        $"VFX directory '{targetPath}' exceeds maximum allowed file count of " +
                        $"{MaxVfxDirectoryFileCount}.");
                }
            }

            filesToValidate.Sort(StringComparer.OrdinalIgnoreCase);
            if (filesToValidate.Count == 0)
            {
                throw new InvalidDataException(
                    $"No .pet, .fxgraph, .trl, or .epk files found under '{targetPath}'.");
            }

            List<string> siblingFfxFiles = EnumerateProjectFiles(fullTarget, "*.ffx", MaxVfxDirectoryFileCount);
            siblingFfxCount = siblingFfxFiles.Count;
            if (filesToValidate.Count + siblingFfxFiles.Count > MaxVfxDirectoryFileCount)
            {
                throw new InvalidDataException(
                    $"VFX directory '{targetPath}' exceeds maximum allowed file count of " +
                    $"{MaxVfxDirectoryFileCount}.");
            }

            HashSet<string>? combined = knownNodeTypes is not null
                ? new HashSet<string>(knownNodeTypes, StringComparer.OrdinalIgnoreCase)
                : null;
            foreach (string ffxFile in siblingFfxFiles)
            {
                string ffxDisplay = Path.GetRelativePath(fullTarget, ffxFile).Replace('\\', '/');
                byte[] ffxBytes;
                try
                {
                    ffxBytes = ReadBoundedBytes(
                        ffxFile,
                        MaxVfxAssetFileBytes,
                        "Shader node file",
                        maxDirectoryTotalBytes - totalBytesRead,
                        maxDirectoryTotalBytes);
                }
                catch (DirectoryBudgetExceededException ex)
                {
                    stderr.WriteLine($"[ERROR] {ffxDisplay}: {ex.Message}");
                    totalErrors++;
                    budgetExhausted = true;
                    break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    stderr.WriteLine($"[ERROR] {ffxDisplay}: {ex.Message}");
                    totalErrors++;
                    continue;
                }

                totalBytesRead += ffxBytes.Length;

                if (!ShaderNodeMerger.TryDecodeStrictUtf16LeBomCrlf(ffxBytes, out string ffxText, out string? encErr))
                {
                    stderr.WriteLine($"[ERROR] {ffxDisplay}: {encErr}");
                    totalErrors++;
                    continue;
                }

                try
                {
                    IReadOnlyList<ShaderNodeBlock> blocks =
                        ShaderNodeMerger.ParseBlocks(ffxText, ffxDisplay, strictBlocksOnly: true);
                    if (combined is not null)
                    {
                        foreach (ShaderNodeBlock block in blocks)
                        {
                            if (block.Kind == ShaderNodeBlockKind.Fragment)
                            {
                                combined.Add(block.Name);
                            }
                        }
                    }
                }
                catch (InvalidDataException ex)
                {
                    stderr.WriteLine($"[ERROR] {ffxDisplay}: {ex.Message}");
                    totalErrors++;
                }
            }

            if (combined is not null)
            {
                knownNodeTypes = combined;
            }
        }
        else if (File.Exists(fullTarget))
        {
            VfxFileGuards.EnsureRegularNonSymlinkFile(fullTarget, "VFX asset file");
            string ext = Path.GetExtension(fullTarget);
            if (!ext.Equals(".pet", StringComparison.OrdinalIgnoreCase)
                && !ext.Equals(".fxgraph", StringComparison.OrdinalIgnoreCase)
                && !ext.Equals(".trl", StringComparison.OrdinalIgnoreCase)
                && !ext.Equals(".epk", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"Unsupported VFX extension '{ext}' for '{targetPath}'. Expected .pet, .fxgraph, .trl, or .epk.");
            }

            filesToValidate.Add(fullTarget);
        }
        else
        {
            throw new FileNotFoundException($"VFX file or directory not found: '{targetPath}'.", fullTarget);
        }

        var graphOptions = new FxGraphValidationOptions(
            KnownNodeTypes: knownNodeTypes,
            RequireStrictEncoding: true);

        foreach (string file in filesToValidate)
        {
            if (budgetExhausted)
            {
                break;
            }

            string displayPath = isDir
                ? Path.GetRelativePath(fullTarget, file).Replace('\\', '/')
                : Path.GetFileName(file);
            byte[] bytes;
            if (isDir)
            {
                try
                {
                    bytes = ReadBoundedBytes(
                        file,
                        MaxVfxAssetFileBytes,
                        "VFX asset file",
                        maxDirectoryTotalBytes - totalBytesRead,
                        maxDirectoryTotalBytes);
                }
                catch (DirectoryBudgetExceededException ex)
                {
                    stderr.WriteLine($"[ERROR] {displayPath}: {ex.Message}");
                    totalErrors++;
                    budgetExhausted = true;
                    break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    stderr.WriteLine($"[ERROR] {displayPath}: {ex.Message}");
                    totalErrors++;
                    continue;
                }
            }
            else
            {
                bytes = ReadBoundedBytes(
                    file,
                    MaxVfxAssetFileBytes,
                    "VFX asset file",
                    null,
                    null);
            }

            totalBytesRead += bytes.Length;
            string ext = Path.GetExtension(file).ToLowerInvariant();

            IReadOnlyList<string> errors;
            IReadOnlyList<string> warnings;
            if (ext == ".fxgraph")
            {
                FxGraphValidationResult res = FxGraphParser.Validate(bytes, graphOptions);
                errors = res.Errors;
                warnings = res.Warnings;
            }
            else
            {
                VfxValidationResult res = ext switch
                {
                    ".pet" => VfxAssetParser.ValidatePet(bytes, requireStrictEncoding: true),
                    ".trl" => VfxAssetParser.ValidateTrl(bytes, requireStrictEncoding: true),
                    ".epk" => VfxAssetParser.ValidateEpk(bytes, requireStrictEncoding: true),
                    _ => throw new InvalidDataException($"Unsupported VFX extension '{ext}'."),
                };
                errors = res.Errors;
                warnings = res.Warnings;
            }

            foreach (string err in errors)
            {
                stderr.WriteLine($"[ERROR] {displayPath}: {err}");
                totalErrors++;
            }

            foreach (string warn in warnings)
            {
                stdout.WriteLine($"[WARNING] {displayPath}: {warn}");
                totalWarnings++;
            }
        }

        int totalValidatedFiles = filesToValidate.Count + siblingFfxCount;
        string status = totalErrors == 0 ? "VALID" : "FAILED";
        stdout.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"VFX validation {status}: {totalValidatedFiles} file(s), {totalErrors} error(s), " +
            $"{totalWarnings} warning(s)."));
        return totalErrors == 0 ? ExitSuccess : ExitFailure;
    }

    private static int RunValidateSkills(string[] args, TextWriter stdout, TextWriter stderr)
    {
        const string usage = "Usage: nativemods validate-skills <patchOrModDir> [--stock <stockDir>] [--against <patchOrModDir>...]";
        if (args.Length == 0) throw new CliUsageException(usage);
        string? stockDir = null;
        var companions = new List<string>();
        for (int i = 1; i < args.Length; i++)
        {
            string flag = args[i];
            if (flag == "--stock") stockDir = RequireValue(args, ref i, flag);
            else if (flag is "--against" or "-a")
                companions.AddRange(RequireValue(args, ref i, flag).Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            else throw new CliUsageException(usage);
        }
        var files = ResolveValidationInputs(args[0]);
        if (files.Count == 0) throw new InvalidDataException("No .datpatch.json files or action aliases found.");
        using var stock = stockDir is null ? null : new DirectoryDat64Source(ResolveStockRootDirectory(stockDir));
        var result = DatPatchValidator.ValidateFiles(files, companions.SelectMany(ResolveValidationInputs).ToArray(),
            combineModFiles: true, stock: stock);
        foreach (var d in result.Diagnostics)
            (d.Severity == DiagnosticSeverity.Error ? stderr : stdout).WriteLine($"{d.Code} {d.FilePath} {d.Message}");
        foreach (var conflict in result.Conflicts) stderr.WriteLine($"{conflict.Code} {conflict.Message}");
        if (!result.IsValid) return ExitFailure;
        if (stock is not null)
        {
            DatPatchMerger.Merge(stock, result.ParsedDocuments, options: new() { SynchronizeLocalizedSiblings = false });
        }
        int patchCount = files.Count(path => path.EndsWith(".datpatch.json", StringComparison.OrdinalIgnoreCase));
        stdout.WriteLine($"Validated {patchCount} skill patch file(s).");
        return ExitSuccess;
    }

    private static int InspectSkillTables(string[] args, TextWriter stdout)
    {
        if (args.Length != 0) throw new CliUsageException("Usage: nativemods inspect-skill-tables");
        var registry = Dat64SchemaRegistry.LoadDefault329();
        foreach (var name in Dat64SchemaRegistry.SkillTables.Concat(["BaseItemTypes", "BuffDefinitions", "BuffVisuals",
                     "Projectiles", "MtxTypes", "MtxTypeGameSpecific", "ItemisedVisualEffect", "ActionTypes",
                     "GemTags", "CostTypes", "ActiveSkillType"]).Order(StringComparer.Ordinal))
        {
            var table = registry.GetRequiredTable(name);
            var policy = table.Policy;
            string access = table.Name == "ActionTypes" ? "append with actionAliases" :
                Dat64SchemaRegistry.CanAppend(table) ? "append" : "reference-only";
            var details = new List<string> { $"{name} {access}", $"stride={table.RowStride}", $"rows={policy.MaxTotalRows}",
                policy.RowIndexWidth.ToString(), $"HASH32={policy.Hash32}", $"HASH16={policy.Hash16}" };
            if (policy.CompositeUniqueColumns.Count > 0) details.Add($"key=({string.Join(", ", policy.CompositeUniqueColumns)})");
            if (policy.EnumColumn is not null) details.Add($"{policy.EnumColumn} {policy.EnumBounds}");
            details.AddRange(policy.ArrayMaxLengths.Select(p => $"{p.Key}<={p.Value}"));
            if (name == "SkillArtVariations") details.Add("__col7=Hash16ActionFold(Variants)");
            stdout.WriteLine(string.Join(' ', details));
        }
        return ExitSuccess;
    }

    private static int RunNew(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            PrintNewUsage(stdout);
            return ExitSuccess;
        }

        if (args.Length < 2)
        {
            throw new CliUsageException("Usage: nativemods new <tier1|dual|content|overlay> <ModId> [--out <dir>] [--name <displayName>] [--author <author>] [--force]");
        }

        ModTemplateKind template = args[0].ToLowerInvariant() switch
        {
            "tier1" => ModTemplateKind.Tier1,
            "dual" => ModTemplateKind.Dual,
            "content" => ModTemplateKind.Content,
            "overlay" => ModTemplateKind.Overlay,
            _ => throw new CliUsageException($"Unknown template '{args[0]}'. Expected one of: tier1, dual, content, overlay."),
        };

        string rawModId = args[1];
        string? outDir = null;
        string? displayName = null;
        string? author = null;
        bool force = false;

        for (int i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--out":
                case "-o":
                    outDir = RequireValue(args, ref i, args[i]);
                    break;
                case "--name":
                    displayName = RequireValue(args, ref i, args[i]);
                    break;
                case "--author":
                    author = RequireValue(args, ref i, args[i]);
                    break;
                case "--force":
                case "-f":
                    force = true;
                    break;
                default:
                    throw new CliUsageException($"Unrecognized option '{args[i]}' for 'nativemods new'.");
            }
        }

        string canonicalId = ModScaffolder.NormalizeCanonicalId(rawModId);
        string targetDir = string.IsNullOrWhiteSpace(outDir)
            ? Path.Combine(Directory.GetCurrentDirectory(), string.IsNullOrWhiteSpace(canonicalId) ? rawModId : canonicalId)
            : outDir;

        ScaffoldResult result = ModScaffolder.Scaffold(template, rawModId, targetDir, displayName, author, force);

        stdout.WriteLine($"Scaffolded {result.Template.ToString().ToLowerInvariant()} mod '{result.ModId}' in '{result.OutputDirectory}':");
        foreach (string file in result.CreatedFiles)
        {
            stdout.WriteLine($"  + {file}");
        }

        return ExitSuccess;
    }

    private static int RunValidate(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            PrintValidateUsage(stdout);
            return ExitSuccess;
        }

        string? modDir = null;
        var againstDirs = new List<string>();
        string? stockDir = null;
        string? schemaPath = null;
        string? sdkVersionArg = null;
        bool jsonOutput = false;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg is "--against" or "-a")
            {
                string raw = RequireValue(args, ref i, arg);
                foreach (string item in raw.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    againstDirs.Add(item);
                }
            }
            else if (arg is "--stock" or "--client")
            {
                stockDir = RequireValue(args, ref i, arg);
            }
            else if (arg is "--schema")
            {
                schemaPath = RequireValue(args, ref i, arg);
            }
            else if (arg is "--sdk-version")
            {
                sdkVersionArg = RequireValue(args, ref i, arg);
            }
            else if (arg is "--json")
            {
                jsonOutput = true;
            }
            else if (arg.StartsWith('-'))
            {
                throw new CliUsageException($"Unrecognized option '{arg}' for 'nativemods validate'.");
            }
            else if (modDir is null)
            {
                modDir = arg;
            }
            else
            {
                throw new CliUsageException($"Unexpected positional argument '{arg}' for 'nativemods validate'.");
            }
        }

        if (string.IsNullOrWhiteSpace(modDir))
        {
            throw new CliUsageException("Usage: nativemods validate <patchOrModDir> [--against <patchOrModDir>...] [--stock <stockDir>] [--schema <schema.json>] [--sdk-version <ver>] [--json]");
        }

        SemVer currentSdk = SemVer.Parse(SdkVersion.Current);
        if (!string.IsNullOrWhiteSpace(sdkVersionArg))
        {
            if (!SemVer.TryParse(sdkVersionArg, out currentSdk))
            {
                throw new CliUsageException($"Invalid --sdk-version '{sdkVersionArg}'. Expected SemVer such as '0.4.0' or '1.0.0'.");
            }
        }

        Dat64SchemaRegistry schema = string.IsNullOrWhiteSpace(schemaPath)
            ? Dat64SchemaRegistry.LoadDefault329()
            : Dat64SchemaRegistry.LoadFromFile(schemaPath);

        string fullModDir = Path.GetFullPath(modDir);

        // Collect --against companion inputs up front so package validation sees dependency-ordered companion aliases.
        var companionPatchFiles = new List<string>();
        var manifestsForConflictCheck = new List<DualModManifest>();
        var againstDiagnostics = new List<ValidationDiagnostic>();

        if (Directory.Exists(fullModDir) && TryLoadManifest(fullModDir) is { } mainManifest)
        {
            manifestsForConflictCheck.Add(mainManifest);
        }

        foreach (string otherDir in againstDirs)
        {
            string fullOther = Path.GetFullPath(otherDir);
            if (File.Exists(fullOther) && fullOther.EndsWith(".datpatch.json", StringComparison.OrdinalIgnoreCase))
            {
                companionPatchFiles.Add(fullOther);
                continue;
            }
            if (!Directory.Exists(fullOther))
            {
                againstDiagnostics.Add(new(DiagnosticSeverity.Error, "CLI001", $"Companion --against directory not found: '{otherDir}'.", otherDir));
                continue;
            }

            if (TryLoadManifest(fullOther) is { } otherManifest)
            {
                manifestsForConflictCheck.Add(otherManifest);
            }
            else
            {
                againstDiagnostics.Add(new(DiagnosticSeverity.Error, "CLI002", $"Companion --against directory '{otherDir}' is missing a valid mod.json.", otherDir));
            }

            companionPatchFiles.AddRange(ResolveValidationInputs(fullOther));
        }

        // 1. Package & manifest & payload .ui/.act validation via DualModPackageValidator.
        bool standalone = File.Exists(fullModDir) && fullModDir.EndsWith(".datpatch.json", StringComparison.OrdinalIgnoreCase);
        var preDiagnostics = new List<ValidationDiagnostic>();
        HashSet<string>? validAnimationKeys = null;
        if (!standalone && !string.IsNullOrWhiteSpace(stockDir))
        {
            string resolvedStock = ResolveStockRootDirectory(stockDir);
            validAnimationKeys = AnimationDatReader.TryLoadValidActionKeys(resolvedStock);
            if (validAnimationKeys is null)
            {
                preDiagnostics.Add(new ValidationDiagnostic(
                    DiagnosticSeverity.Warning,
                    "ACT002",
                    $"Stock directory '{stockDir}' does not contain Data/Animation.datc64; skipping .act animation key cross-check."));
            }
        }

        PackageValidationOptions? pkgOptions = !standalone && (companionPatchFiles.Count > 0 || validAnimationKeys is not null)
            ? new PackageValidationOptions
            {
                CompanionPatches = companionPatchFiles.Count > 0 ? DatPatchValidator.LoadCompanionDocuments(companionPatchFiles) : null,
                ValidAnimationKeys = validAnimationKeys,
            }
            : null;
        ValidationReport pkgReport = standalone ? new([]) : DualModPackageValidator.ValidatePackageDirectory(fullModDir, currentSdk, pkgOptions);
        var allDiagnostics = new List<ValidationDiagnostic>(preDiagnostics);
        allDiagnostics.AddRange(pkgReport.Diagnostics);
        var allConflicts = new List<CrossModConflict>();

        string? payloadFullDir = null;
        // 2. Lint any stray .ui files outside payloadDir that DualModPackageValidator did not inspect.
        if (Directory.Exists(fullModDir))
        {
            DualModManifest? primaryManifest = TryLoadManifest(fullModDir);
            string payloadSubDir = pkgReport.Errors.Any(d => d.Code == "PAY001") ? "client"
                : DualModManifest.ResolveNormalizedPayloadDir(primaryManifest?.NativeClient);
            payloadFullDir = Path.GetFullPath(Path.Combine(fullModDir, payloadSubDir));

            foreach (string uiFile in EnumerateProjectFiles(fullModDir, "*.ui"))
            {
                string fullUi = Path.GetFullPath(uiFile);
                bool insidePayload = fullUi.StartsWith(payloadFullDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                if (insidePayload && primaryManifest?.HasNativeClient == true)
                {
                    continue;
                }

                string relPath = Path.GetRelativePath(fullModDir, fullUi).Replace('\\', '/');
                string content = DualModPackageValidator.ReadTextAutoEncoding(fullUi);
                allDiagnostics.AddRange(UiLayoutLinter.Lint(content, relPath, primaryManifest?.NativeClient?.CustomControls));
            }
        }

        // 3. Validate .datpatch.json files (and cross-mod conflicts against --against dirs).
        List<string> primaryPatchFiles = standalone || Directory.Exists(fullModDir) ? ResolveValidationInputs(fullModDir) : [];
        int patchCount = primaryPatchFiles.Count(p => p.EndsWith(".datpatch.json", StringComparison.OrdinalIgnoreCase));
        allDiagnostics.AddRange(againstDiagnostics);

        if (manifestsForConflictCheck.Count > 1)
        {
            var animations = new List<AssetPipeline.Animation.AnimationPatchInput>();
            foreach (string directory in againstDirs.Prepend(fullModDir).Where(Directory.Exists))
            {
                if (TryLoadManifest(directory) is not { NativeClient: { } client } mod) continue;
                try { animations.AddRange(DualModPackageValidator.LoadAnimations(Path.Combine(directory, DualModManifest.ResolveNormalizedPayloadDir(client)), mod)); }
                catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
                { allDiagnostics.Add(new(DiagnosticSeverity.Error, "ANI001", ex.Message)); }
            }
            allConflicts.AddRange(DualModPackageValidator.DetectAnimationConflicts(animations));
            allConflicts.AddRange(DualModPackageValidator.DetectConflicts(manifestsForConflictCheck).Where(c => c.Code != "CNF014"));
        }

        if (primaryPatchFiles.Count > 0 || companionPatchFiles.Count > 0)
        {
            DatPatchValidationResult patchResult = DatPatchValidator.ValidateFiles(primaryPatchFiles, companionPatchFiles, schema, combineModFiles: true);
            // Both passes check effect references. The package audit uses payload-relative paths,
            // while combineModFiles collapses multi-patch errors onto the first patch path.
            var reported = pkgReport.Diagnostics.ToHashSet();
            var reportedDat035 = new Dictionary<(DiagnosticSeverity Severity, string Message), int>();
            foreach (var d in pkgReport.Diagnostics)
            {
                if (d.Code == "DAT035")
                    reportedDat035[(d.Severity, d.Message)] = reportedDat035.GetValueOrDefault((d.Severity, d.Message)) + 1;
            }
            bool warned = reported.Any(d => d.Code == "VFX005");
            foreach (var diagnostic in patchResult.Diagnostics)
            {
                if (diagnostic.Code == "VFX005")
                {
                    if (warned) continue;
                    warned = true;
                }
                if (diagnostic.Code is "VFX004" or "PAY001" && !reported.Add(diagnostic)) continue;
                if (diagnostic.Code == "DAT035" && payloadFullDir is not null && diagnostic.FilePath is { } path)
                {
                    string relative = Path.GetRelativePath(payloadFullDir, path).Replace('\\', '/');
                    var key = (diagnostic.Severity, diagnostic.Message);
                    if (DualModPackageValidator.IsSafeRelativeVirtualPath(relative) &&
                        reportedDat035.TryGetValue(key, out int count) && count > 0)
                    {
                        reportedDat035[key] = count - 1;
                        continue;
                    }
                }
                allDiagnostics.Add(diagnostic);
            }
            allConflicts.AddRange(patchResult.Conflicts);
        }

        int errorCount = allDiagnostics.Count(d => d.Severity == DiagnosticSeverity.Error);
        int warningCount = allDiagnostics.Count(d => d.Severity == DiagnosticSeverity.Warning);
        bool isValid = errorCount == 0 && allConflicts.Count == 0;

        if (jsonOutput)
        {
            var payload = new
            {
                Valid = isValid,
                ModDirectory = fullModDir,
                ErrorCount = errorCount,
                WarningCount = warningCount,
                ConflictCount = allConflicts.Count,
                PatchFileCount = patchCount,
                Diagnostics = allDiagnostics,
                Conflicts = allConflicts,
            };
            stdout.WriteLine(JsonSerializer.Serialize(payload, JsonOutputOptions));
        }
        else
        {
            foreach (ValidationDiagnostic diag in allDiagnostics)
            {
                string loc = diag.FilePath is not null
                    ? (diag.Line.HasValue ? $" ({diag.FilePath}:{diag.Line.Value})" : $" ({diag.FilePath})")
                    : string.Empty;
                TextWriter target = diag.Severity == DiagnosticSeverity.Error ? stderr : stdout;
                target.WriteLine($"[{diag.Severity.ToString().ToUpperInvariant()}] {diag.Code}{loc}: {diag.Message}");
            }

            foreach (CrossModConflict conflict in allConflicts)
            {
                stderr.WriteLine($"[CONFLICT] {conflict.Code} ({conflict.Kind} '{conflict.Resource}', {conflict.ModA} vs {conflict.ModB}): {conflict.Message}");
            }

            string status = isValid ? "VALID" : "FAILED";
            stdout.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"Validation {status}: {errorCount} error(s), {warningCount} warning(s), {allConflicts.Count} conflict(s), {patchCount} .datpatch.json file(s) checked."));
        }

        return isValid ? ExitSuccess : ExitFailure;
    }

    private static int RunMerge(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            PrintMergeUsage(stdout);
            return ExitSuccess;
        }

        string? stockDir = null;
        string? outDir = null;
        string? schemaPath = null;
        string? oozWorkerPath = null;
        bool jsonOutput = false;
        var inputs = new List<string>();

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg is "--stock" or "--client")
            {
                stockDir = RequireValue(args, ref i, arg);
            }
            else if (arg is "--out" or "-o")
            {
                outDir = RequireValue(args, ref i, arg);
            }
            else if (arg is "--schema")
            {
                schemaPath = RequireValue(args, ref i, arg);
            }
            else if (arg is "--ooz-worker" or "--ooz")
            {
                if (oozWorkerPath is not null)
                {
                    throw new CliUsageException("Duplicate '--ooz-worker' option.");
                }
                oozWorkerPath = RequireValue(args, ref i, arg);
            }
            else if (arg is "--patches")
            {
                string raw = RequireValue(args, ref i, arg);
                foreach (string item in raw.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    inputs.Add(item);
                }
            }
            else if (arg is "--json")
            {
                jsonOutput = true;
            }
            else if (arg.StartsWith('-'))
            {
                throw new CliUsageException($"Unrecognized option '{arg}' for 'nativemods merge'.");
            }
            else
            {
                inputs.Add(arg);
            }
        }

        if (string.IsNullOrWhiteSpace(stockDir))
        {
            throw new CliUsageException("Missing required '--stock <stockDir>' option.");
        }

        if (string.IsNullOrWhiteSpace(outDir))
        {
            throw new CliUsageException("Missing required '--out <outputDir>' option.");
        }

        if (inputs.Count == 0)
        {
            throw new CliUsageException("At least one <patchOrModDir> argument is required.");
        }

        string? resolvedOozWorker = null;
        if (!string.IsNullOrWhiteSpace(oozWorkerPath))
        {
            string fullOozWorker = Path.GetFullPath(oozWorkerPath);
            if (Directory.Exists(fullOozWorker))
            {
                throw new FileNotFoundException(
                    $"Ooz worker path '{oozWorkerPath}' is a directory; pass the path to 'ooz_worker.mjs'.",
                    fullOozWorker);
            }

            if (!File.Exists(fullOozWorker))
            {
                throw new FileNotFoundException(
                    $"Ooz worker script not found: '{oozWorkerPath}'.",
                    fullOozWorker);
            }

            resolvedOozWorker = fullOozWorker;
        }

        List<string> patchFiles = ResolvePatchInputPaths(inputs);
        if (patchFiles.Count == 0)
        {
            throw new InvalidOperationException("No *.datpatch.json files were found in the supplied input path(s).");
        }

        List<DatPatchDocument> docs = patchFiles.Select(DatPatchDocument.LoadStandaloneMergeInput).ToList();
        Dat64SchemaRegistry schema = string.IsNullOrWhiteSpace(schemaPath)
            ? Dat64SchemaRegistry.LoadDefault329()
            : Dat64SchemaRegistry.LoadFromFile(schemaPath);

        string resolvedStockDir = ResolveStockRootDirectory(stockDir);
        using var source = new DirectoryDat64Source(resolvedStockDir, resolvedOozWorker);
        DatPatchMergeResult result = DatPatchMerger.Merge(source, docs, schema, outDir);

        if (jsonOutput)
        {
            var payload = new
            {
                OutputDirectory = Path.GetFullPath(outDir),
                Digest = result.RowMap.Digest,
                Mods = result.RowMap.Mods,
                Tables = result.RowMap.Tables.ToDictionary(
                    kv => kv.Key,
                    kv => new
                    {
                        kv.Value.StockRowCount,
                        kv.Value.MergedRowCount,
                        EntryCount = kv.Value.Entries.Count,
                        kv.Value.TableSha256,
                    }),
                GeneratedOverlays = result.RowMap.GeneratedOverlays,
            };
            stdout.WriteLine(JsonSerializer.Serialize(payload, JsonOutputOptions));
        }
        else
        {
            stdout.WriteLine($"Merged {docs.Count} mod patch(es) into '{Path.GetFullPath(outDir)}':");
            stdout.WriteLine($"  Mods:   {string.Join(", ", result.RowMap.Mods)}");
            stdout.WriteLine($"  Digest: {result.RowMap.Digest}");
            foreach (var (tableName, tbl) in result.RowMap.Tables)
            {
                stdout.WriteLine($"  Table   Data/{tableName}.datc64: {tbl.StockRowCount} -> {tbl.MergedRowCount} rows ({tbl.Entries.Count} mapped, sha256={tbl.TableSha256[..12]}...)");
            }

            foreach (GeneratedOverlayEntry ov in result.RowMap.GeneratedOverlays)
            {
                stdout.WriteLine($"  Overlay {ov.VirtualPath} (sha256={ov.Sha256[..12]}...)");
            }

            stdout.WriteLine($"  RowMap  {Path.Combine(Path.GetFullPath(outDir), "content-row-map.json")}");
        }

        _ = stderr;
        return ExitSuccess;
    }

    private static int RunConvertAudio(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            PrintConvertAudioUsage(stdout);
            return ExitSuccess;
        }

        string? inputPath = null;
        string? outputPath = null;
        int sampleRate = AudioTranscoder.DefaultSampleRate;
        int channels = AudioTranscoder.DefaultChannels;
        int quality = 5;
        bool jsonOutput = false;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg is "--in" or "-i")
            {
                if (inputPath is not null)
                {
                    throw new CliUsageException("Duplicate input audio option for 'nativemods convert-audio'.");
                }

                inputPath = RequireValue(args, ref i, arg);
            }
            else if (arg is "--out" or "-o")
            {
                if (outputPath is not null)
                {
                    throw new CliUsageException("Duplicate '--out' option for 'nativemods convert-audio'.");
                }

                outputPath = RequireValue(args, ref i, arg);
            }
            else if (arg is "--sample-rate")
            {
                string raw = RequireValue(args, ref i, arg);
                if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out sampleRate) ||
                    sampleRate < 8000 || sampleRate > 192000)
                {
                    throw new CliUsageException($"Invalid --sample-rate '{raw}'. Expected an integer between 8000 and 192000.");
                }
            }
            else if (arg is "--channels")
            {
                string raw = RequireValue(args, ref i, arg);
                if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out channels) ||
                    channels is not (1 or 2))
                {
                    throw new CliUsageException($"Invalid --channels '{raw}'. Expected 1 (mono) or 2 (stereo).");
                }
            }
            else if (arg is "--quality")
            {
                string raw = RequireValue(args, ref i, arg);
                if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out quality) ||
                    quality < 0 || quality > 10)
                {
                    throw new CliUsageException($"Invalid --quality '{raw}'. Expected an integer between 0 and 10.");
                }
            }
            else if (arg is "--json")
            {
                jsonOutput = true;
            }
            else if (arg.StartsWith('-'))
            {
                throw new CliUsageException($"Unrecognized option '{arg}' for 'nativemods convert-audio'.");
            }
            else if (inputPath is null)
            {
                inputPath = arg;
            }
            else
            {
                throw new CliUsageException($"Unexpected positional argument '{arg}' for 'nativemods convert-audio'.");
            }
        }

        if (string.IsNullOrWhiteSpace(inputPath))
        {
            throw new CliUsageException("Missing required '--in <audioFile>' option.");
        }

        if (string.IsNullOrWhiteSpace(outputPath))
        {
            throw new CliUsageException("Missing required '--out <file.ogg>' option.");
        }

        string fullIn = Path.GetFullPath(inputPath);
        if (Path.EndsInDirectorySeparator(inputPath) || Directory.Exists(fullIn))
        {
            throw new FileNotFoundException($"Source audio path '{inputPath}' is a directory; pass an audio file.", fullIn);
        }

        if (!File.Exists(fullIn))
        {
            throw new FileNotFoundException($"Source audio file not found: '{inputPath}'.", fullIn);
        }

        if (Path.EndsInDirectorySeparator(outputPath))
        {
            throw new IOException($"Output audio path '{outputPath}' is a directory; pass a target .ogg file path.");
        }

        string fullOut = Path.GetFullPath(outputPath);
        if (Path.EndsInDirectorySeparator(fullOut) || Directory.Exists(fullOut))
        {
            throw new IOException($"Output audio path '{outputPath}' is a directory; pass a target .ogg file path.");
        }

        StringComparison pathComparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (string.Equals(fullIn, fullOut, pathComparison))
        {
            throw new ArgumentException($"Input and output audio paths must differ ('{fullIn}').");
        }

        OggVorbisInfo info = AudioTranscoder.TranscodeToOggVorbis(fullIn, fullOut, sampleRate, channels, quality);

        if (jsonOutput)
        {
            stdout.WriteLine(JsonSerializer.Serialize(new
            {
                Input = fullIn,
                Output = fullOut,
                info.SampleRate,
                info.Channels,
                info.FileSizeBytes,
            }, JsonOutputOptions));
        }
        else
        {
            stdout.WriteLine($"Transcoded '{fullIn}' -> '{fullOut}' ({info.SampleRate}Hz, {info.Channels}ch Vorbis, {info.FileSizeBytes} bytes).");
        }

        _ = stderr;
        return ExitSuccess;
    }

    private static int RunBuild(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length > 0 && args[0] is "-h" or "--help")
        {
            PrintBuildUsage(stdout);
            return ExitSuccess;
        }

        string? modDir = null;
        string configuration = "Release";
        string? outputDir = null;
        bool skipValidate = false;
        bool jsonOutput = false;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg is "--configuration" or "-c") configuration = RequireValue(args, ref i, arg);
            else if (arg is "--output" or "--out" or "-o") outputDir = RequireValue(args, ref i, arg);
            else if (arg is "--skip-validate") skipValidate = true;
            else if (arg is "--json") jsonOutput = true;
            else if (arg.StartsWith('-')) throw new CliUsageException($"Unrecognized option '{arg}' for 'nativemods build'.");
            else if (modDir is null) modDir = arg;
            else throw new CliUsageException($"Unexpected positional argument '{arg}' for 'nativemods build'.");
        }

        string fullModDir = Path.GetFullPath(string.IsNullOrWhiteSpace(modDir) ? Directory.GetCurrentDirectory() : modDir);
        if (!Directory.Exists(fullModDir))
        {
            throw new DirectoryNotFoundException($"Mod directory not found: '{fullModDir}'.");
        }

        if (!skipValidate)
        {
            using var valOut = new StringWriter();
            using var valErr = new StringWriter();
            int valExit = RunValidate([fullModDir], valOut, valErr);
            if (valExit != ExitSuccess)
            {
                if (!jsonOutput)
                {
                    stderr.Write(valErr.ToString());
                    stdout.Write(valOut.ToString());
                }
                else
                {
                    stdout.WriteLine(JsonSerializer.Serialize(new
                    {
                        Succeeded = false,
                        ModDirectory = fullModDir,
                        Stage = "validate",
                        Error = valErr.ToString().Trim(),
                    }, JsonOutputOptions));
                }

                return ExitFailure;
            }
        }

        List<string> csprojFiles = EnumerateProjectFiles(fullModDir, "*.csproj");
        var builtProjects = new List<string>();
        var copiedArtifacts = new List<string>();

        if (!string.IsNullOrWhiteSpace(outputDir))
        {
            Directory.CreateDirectory(outputDir);
        }

        foreach (string csproj in csprojFiles)
        {
            var psi = new ProcessStartInfo
            {
                FileName = "dotnet",
                WorkingDirectory = Path.GetDirectoryName(csproj) ?? fullModDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("build");
            psi.ArgumentList.Add(csproj);
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(configuration);
            psi.ArgumentList.Add("--nologo");
            if (!string.IsNullOrWhiteSpace(outputDir))
            {
                psi.ArgumentList.Add("-o");
                psi.ArgumentList.Add(Path.GetFullPath(outputDir));
            }

            using Process proc = Process.Start(psi)
                ?? throw new InvalidOperationException("Failed to launch 'dotnet build'.");
            Task<string> errTask = proc.StandardError.ReadToEndAsync();
            string procOut = proc.StandardOutput.ReadToEnd();
            string procErr = errTask.GetAwaiter().GetResult();
            proc.WaitForExit();

            if (proc.ExitCode != 0)
            {
                if (!jsonOutput)
                {
                    if (!string.IsNullOrWhiteSpace(procOut)) stdout.WriteLine(procOut.TrimEnd());
                    if (!string.IsNullOrWhiteSpace(procErr)) stderr.WriteLine(procErr.TrimEnd());
                    stderr.WriteLine($"Build failed for '{Path.GetRelativePath(fullModDir, csproj)}' (exit code {proc.ExitCode}).");
                }
                else
                {
                    stdout.WriteLine(JsonSerializer.Serialize(new
                    {
                        Succeeded = false,
                        ModDirectory = fullModDir,
                        Stage = "dotnet-build",
                        FailedProject = Path.GetRelativePath(fullModDir, csproj),
                        ExitCode = proc.ExitCode,
                        Output = procOut,
                        Error = procErr,
                    }, JsonOutputOptions));
                }

                return ExitFailure;
            }

            builtProjects.Add(Path.GetRelativePath(fullModDir, csproj).Replace('\\', '/'));
        }

        if (!string.IsNullOrWhiteSpace(outputDir) && Directory.Exists(outputDir))
        {
            copiedArtifacts.AddRange(Directory.EnumerateFiles(outputDir, "*.dll", SearchOption.TopDirectoryOnly)
                .Select(Path.GetFileName)
                .OfType<string>()
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase));
        }

        if (jsonOutput)
        {
            stdout.WriteLine(JsonSerializer.Serialize(new
            {
                Succeeded = true,
                ModDirectory = fullModDir,
                Configuration = configuration,
                BuiltProjects = builtProjects,
                OutputDirectory = outputDir is null ? null : Path.GetFullPath(outputDir),
                Artifacts = copiedArtifacts,
            }, JsonOutputOptions));
        }
        else
        {
            if (builtProjects.Count == 0)
            {
                stdout.WriteLine($"Build SUCCEEDED (no .csproj files; validated script/content mod at '{fullModDir}').");
            }
            else
            {
                stdout.WriteLine($"Build SUCCEEDED ({builtProjects.Count} project(s), configuration={configuration}):");
                foreach (string proj in builtProjects)
                {
                    stdout.WriteLine($"  + {proj}");
                }
            }
        }

        return ExitSuccess;
    }

    private static int RunPack(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length > 0 && args[0] is "-h" or "--help")
        {
            PrintPackUsage(stdout);
            return ExitSuccess;
        }

        string? modDir = null;
        string? outArg = null;
        string compressionArg = "stored";
        bool createZip = false;
        bool packBundle = true;
        bool skipValidate = false;
        bool jsonOutput = false;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg is "--out" or "-o") outArg = RequireValue(args, ref i, arg);
            else if (arg is "--compression") compressionArg = RequireValue(args, ref i, arg);
            else if (arg is "--zip") createZip = true;
            else if (arg is "--no-bundle") packBundle = false;
            else if (arg is "--skip-validate") skipValidate = true;
            else if (arg is "--json") jsonOutput = true;
            else if (arg.StartsWith('-')) throw new CliUsageException($"Unrecognized option '{arg}' for 'nativemods pack'.");
            else if (modDir is null) modDir = arg;
            else throw new CliUsageException($"Unexpected positional argument '{arg}' for 'nativemods pack'.");
        }

        BundleCompressionMode compression = ParseCompressionMode(compressionArg);
        string fullModDir = Path.GetFullPath(string.IsNullOrWhiteSpace(modDir) ? Directory.GetCurrentDirectory() : modDir);
        if (!Directory.Exists(fullModDir))
        {
            throw new DirectoryNotFoundException($"Mod directory not found: '{fullModDir}'.");
        }

        DualModManifest manifest = DualModManifest.LoadFromFile(Path.Combine(fullModDir, "mod.json"));

        if (!skipValidate)
        {
            using var valOut = new StringWriter();
            using var valErr = new StringWriter();
            int valExit = RunValidate([fullModDir], valOut, valErr);
            if (valExit != ExitSuccess)
            {
                stderr.Write(valErr.ToString());
                if (!jsonOutput) stdout.Write(valOut.ToString());
                return ExitFailure;
            }
        }

        bool outIsZipFile = !string.IsNullOrWhiteSpace(outArg) && outArg.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
        if (outIsZipFile)
        {
            createZip = true;
        }

        string outDir = outIsZipFile
            ? (Path.GetDirectoryName(Path.GetFullPath(outArg!)) ?? fullModDir)
            : Path.GetFullPath(string.IsNullOrWhiteSpace(outArg) ? Path.Combine(fullModDir, "dist") : outArg);
        Directory.CreateDirectory(outDir);

        PackedBundleResult? bundleResult = null;
        if (packBundle && manifest.NativeClient is { } nc)
        {
            string payloadFull = Path.Combine(fullModDir, DualModManifest.ResolveNormalizedPayloadDir(nc));
            if (Directory.Exists(payloadFull) && Directory.EnumerateFiles(payloadFull, "*", SearchOption.AllDirectories).Any())
            {
                bundleResult = ModBundlePacker.Pack(
                    manifest.Id,
                    manifest.Version,
                    payloadFull,
                    outDir,
                    encodeTextAsUtf16Le: true,
                    compression: compression);
            }
        }

        string? zipPath = null;
        string? zipSha256 = null;
        int zipEntryCount = 0;

        if (createZip)
        {
            zipPath = outIsZipFile
                ? Path.GetFullPath(outArg!)
                : Path.Combine(outDir, $"{manifest.Id}-{manifest.Version}.zip");
            if (File.Exists(zipPath))
            {
                File.Delete(zipPath);
            }

            using (ZipArchive archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                string fullOutDir = Path.GetFullPath(outDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                foreach (string file in Directory.EnumerateFiles(fullModDir, "*", SearchOption.AllDirectories)
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                {
                    string fullFile = Path.GetFullPath(file);
                    if (fullFile.Equals(zipPath, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (fullFile.StartsWith(fullOutDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string rel = Path.GetRelativePath(fullModDir, fullFile).Replace('\\', '/');
                    string[] segments = rel.Split('/');
                    if (segments.Any(s => s is "bin" or "obj" or ".git" or ".vs" or ".merged-cache" or "dist"))
                    {
                        continue;
                    }

                    archive.CreateEntryFromFile(fullFile, rel, CompressionLevel.Optimal);
                    zipEntryCount++;
                }
            }

            zipSha256 = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(zipPath)));
        }

        if (jsonOutput)
        {
            stdout.WriteLine(JsonSerializer.Serialize(new
            {
                ModId = manifest.Id,
                Version = manifest.Version,
                Compression = compression.ToString().ToLowerInvariant(),
                OutputDirectory = outDir,
                BundlePath = bundleResult?.BundlePath,
                BundleManifestPath = bundleResult?.ManifestPath,
                BundleSha256 = bundleResult?.Manifest.BundleSha256,
                BundleFileCount = bundleResult?.Manifest.Files.Count ?? 0,
                ZipPath = zipPath,
                ZipSha256 = zipSha256,
                ZipEntryCount = zipEntryCount,
            }, JsonOutputOptions));
        }
        else
        {
            stdout.WriteLine($"Packed '{manifest.Id}' v{manifest.Version} into '{outDir}':");
            if (bundleResult is not null)
            {
                stdout.WriteLine($"  Bundle: {bundleResult.BundlePath} ({bundleResult.Manifest.Files.Count} file(s), compression={bundleResult.Manifest.Compression}, sha256={bundleResult.Manifest.BundleSha256[..12]}...)");
            }

            if (zipPath is not null)
            {
                stdout.WriteLine($"  Zip:    {zipPath} ({zipEntryCount} entry(ies), sha256={zipSha256![..12]}...)");
            }
        }

        return ExitSuccess;
    }

    private static int RunDeploy(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            PrintDeployUsage(stdout);
            return ExitSuccess;
        }

        string? sourceArg = null;
        string? targetRoot = null;
        string? stockDir = null;
        string compressionArg = "stored";
        bool allowConflicts = false;
        bool allowRawAccess = false;
        bool rebuildMergedCache = true;
        bool jsonOutput = false;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg is "--target" or "-t") targetRoot = RequireValue(args, ref i, arg);
            else if (arg is "--stock" or "--client") stockDir = RequireValue(args, ref i, arg);
            else if (arg is "--compression") compressionArg = RequireValue(args, ref i, arg);
            else if (arg is "--allow-conflicts") allowConflicts = true;
            else if (arg is "--allow-raw-access") allowRawAccess = true;
            else if (arg is "--no-merge") rebuildMergedCache = false;
            else if (arg is "--json") jsonOutput = true;
            else if (arg.StartsWith('-')) throw new CliUsageException($"Unrecognized option '{arg}' for 'nativemods deploy'.");
            else if (sourceArg is null) sourceArg = arg;
            else throw new CliUsageException($"Unexpected positional argument '{arg}' for 'nativemods deploy'.");
        }

        if (string.IsNullOrWhiteSpace(targetRoot))
        {
            throw new CliUsageException("Missing required '--target <localExileRoot>' option for 'nativemods deploy'.");
        }

        string resolvedSource = Path.GetFullPath(string.IsNullOrWhiteSpace(sourceArg) ? Directory.GetCurrentDirectory() : sourceArg);
        string resolvedTarget = Path.GetFullPath(targetRoot);
        BundleCompressionMode compression = ParseCompressionMode(compressionArg);

        var installOptions = new InstallOptions
        {
            CurrentSdkVersion = SemVer.Parse(SdkVersion.Current),
            StockClientDirectory = string.IsNullOrWhiteSpace(stockDir) ? null : ResolveStockRootDirectory(stockDir),
            AllowConflicts = allowConflicts,
            AllowRawAccess = allowRawAccess,
            RebuildMergedCache = rebuildMergedCache,
            BundleCompression = compression,
        };

        var installer = new WaypointModInstaller();
        InstallAuditReport report = File.Exists(resolvedSource) && resolvedSource.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            ? installer.InstallFromZip(resolvedSource, resolvedTarget, installOptions)
            : installer.Install(resolvedSource, resolvedTarget, installOptions);

        if (jsonOutput)
        {
            stdout.WriteLine(JsonSerializer.Serialize(new
            {
                report.Succeeded,
                report.IsUpgrade,
                report.PreviousVersion,
                report.ModId,
                report.ModName,
                report.Version,
                report.ServerTargetDir,
                report.ClientTargetDir,
                report.BundleFile,
                report.MergedCacheDigest,
                report.FailureReason,
                DeployedFileCount = report.DeployedFiles.Count,
                ErrorCount = report.Validation.Errors.Count(),
                ConflictCount = report.Conflicts.Count,
            }, JsonOutputOptions));
        }
        else
        {
            stdout.WriteLine(report.ToHumanReadableSummary());
            if (!report.Succeeded)
            {
                foreach (ValidationDiagnostic err in report.Validation.Errors)
                {
                    stderr.WriteLine($"[ERROR] {err.Code}: {err.Message}");
                }

                foreach (CrossModConflict c in report.Conflicts)
                {
                    stderr.WriteLine($"[CONFLICT] {c.Code}: {c.Message}");
                }
            }
        }

        return report.Succeeded ? ExitSuccess : ExitFailure;
    }

    private static int RunWatch(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken cancellationToken)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            PrintWatchUsage(stdout);
            return ExitSuccess;
        }

        string? modDir = null;
        string? targetRoot = null;
        string? stockDir = null;
        string compressionArg = "stored";
        int debounceMs = 300;
        bool once = false;
        bool noBuild = false;
        bool allowConflicts = false;
        bool allowRawAccess = false;
        bool jsonOutput = false;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg is "--target" or "-t") targetRoot = RequireValue(args, ref i, arg);
            else if (arg is "--stock" or "--client") stockDir = RequireValue(args, ref i, arg);
            else if (arg is "--compression") compressionArg = RequireValue(args, ref i, arg);
            else if (arg is "--debounce-ms")
            {
                string raw = RequireValue(args, ref i, arg);
                if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out debounceMs) || debounceMs < 10)
                {
                    throw new CliUsageException($"Invalid --debounce-ms '{raw}' (expected integer >= 10).");
                }
            }
            else if (arg is "--once") once = true;
            else if (arg is "--no-build") noBuild = true;
            else if (arg is "--allow-conflicts") allowConflicts = true;
            else if (arg is "--allow-raw-access") allowRawAccess = true;
            else if (arg is "--json") jsonOutput = true;
            else if (arg.StartsWith('-')) throw new CliUsageException($"Unrecognized option '{arg}' for 'nativemods watch'.");
            else if (modDir is null) modDir = arg;
            else throw new CliUsageException($"Unexpected positional argument '{arg}' for 'nativemods watch'.");
        }

        if (string.IsNullOrWhiteSpace(targetRoot))
        {
            throw new CliUsageException("Missing required '--target <localExileRoot>' option for 'nativemods watch'.");
        }

        string fullModDir = Path.GetFullPath(string.IsNullOrWhiteSpace(modDir) ? Directory.GetCurrentDirectory() : modDir);
        if (!Directory.Exists(fullModDir))
        {
            throw new DirectoryNotFoundException($"Mod directory not found: '{fullModDir}'.");
        }

        int ExecuteCycle(int cycleNum)
        {
            if (!jsonOutput)
            {
                stdout.WriteLine($"[watch #{cycleNum}] Syncing '{fullModDir}' -> '{Path.GetFullPath(targetRoot)}'...");
            }

            if (!noBuild && EnumerateProjectFiles(fullModDir, "*.csproj").Count > 0)
            {
                int buildExit = RunBuild([fullModDir], stdout, stderr);
                if (buildExit != ExitSuccess)
                {
                    return buildExit;
                }
            }

            var deployArgs = new List<string> { fullModDir, "--target", targetRoot, "--compression", compressionArg };
            if (!string.IsNullOrWhiteSpace(stockDir)) { deployArgs.Add("--stock"); deployArgs.Add(stockDir); }
            if (allowConflicts) deployArgs.Add("--allow-conflicts");
            if (allowRawAccess) deployArgs.Add("--allow-raw-access");
            if (jsonOutput) deployArgs.Add("--json");

            return RunDeploy([.. deployArgs], stdout, stderr);
        }

        int firstExit = ExecuteCycle(1);
        if (once || cancellationToken.IsCancellationRequested)
        {
            return firstExit;
        }

        using var changeSignal = new ManualResetEventSlim(false);
        using var watcher = new FileSystemWatcher(fullModDir)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime | NotifyFilters.Size,
        };

        void OnFsEvent(object _, FileSystemEventArgs e)
        {
            string rel = Path.GetRelativePath(fullModDir, e.FullPath);
            string[] segments = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (segments.Any(s => s is "bin" or "obj" or ".git" or ".vs" or ".merged-cache" or "dist"))
            {
                return;
            }

            changeSignal.Set();
        }

        watcher.Changed += OnFsEvent;
        watcher.Created += OnFsEvent;
        watcher.Deleted += OnFsEvent;
        watcher.Renamed += (s, e) => OnFsEvent(s, e);
        watcher.EnableRaisingEvents = true;

        if (!jsonOutput)
        {
            stdout.WriteLine($"Watching '{fullModDir}' for changes (debounce={debounceMs}ms). Press Ctrl+C to stop.");
        }

        int cycle = 1;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                changeSignal.Wait(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            changeSignal.Reset();
            // Coalesce burst writes during debounce window
            try
            {
                Task.Delay(debounceMs, cancellationToken).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                break;
            }

            changeSignal.Reset();
            cycle++;
            ExecuteCycle(cycle);
        }

        return ExitSuccess;
    }

    private static BundleCompressionMode ParseCompressionMode(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "stored" or "none" => BundleCompressionMode.Stored,
        "deflate" => BundleCompressionMode.Deflate,
        "brotli" or "br" => BundleCompressionMode.Brotli,
        _ => throw new CliUsageException($"Unsupported --compression '{raw}'. Expected one of: stored, deflate, brotli."),
    };

    /// <summary>
    /// Normalizes a <c>--stock</c> directory so callers can pass either a PoE client root containing
    /// <c>Bundles2/_.index.bin</c>, a <c>Bundles2/</c> directory directly containing <c>_.index.bin</c>,
    /// or a directory of loose <c>Data/*.datc64</c> / <c>*.datc64</c> files.
    /// </summary>
    public static string ResolveStockRootDirectory(string stockDir)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stockDir);
        string full = Path.GetFullPath(stockDir);
        if (!Directory.Exists(full))
        {
            throw new DirectoryNotFoundException($"Stock directory not found: '{stockDir}'.");
        }

        if (File.Exists(Path.Combine(full, "_.index.bin")) &&
            string.Equals(Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)), "Bundles2", StringComparison.OrdinalIgnoreCase))
        {
            string? parent = Path.GetDirectoryName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (!string.IsNullOrEmpty(parent))
            {
                return parent;
            }
        }

        return full;
    }

    private static List<string> ResolvePatchInputPaths(IReadOnlyList<string> inputs)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<string>();

        foreach (string input in inputs)
        {
            if (File.Exists(input))
            {
                string full = Path.GetFullPath(input);
                if (seen.Add(full))
                {
                    files.Add(full);
                }
            }
            else if (Directory.Exists(input))
            {
                foreach (string patchFile in EnumerateProjectFiles(input, "*.datpatch.json"))
                {
                    string full = Path.GetFullPath(patchFile);
                    if (seen.Add(full))
                    {
                        files.Add(full);
                    }
                }
            }
            else
            {
                throw new FileNotFoundException($"Patch file or mod directory not found: '{input}'.", input);
            }
        }

        return files;
    }

    private const long MaxVfxSpecFileBytes = 16L * 1024 * 1024;
    private const long MaxVfxAssetFileBytes = 32L * 1024 * 1024;
    private const int MaxVfxDirectoryFileCount = 4096;
    private const long MaxVfxDirectoryTotalBytes = 256L * 1024 * 1024;

    private static readonly UTF8Encoding StrictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);

    private static string ReadBoundedText(string path, long maxBytes, string kind)
    {
        byte[] bytes = ReadBoundedBytes(path, maxBytes, kind);
        ReadOnlySpan<byte> span = bytes;
        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
        {
            span = span[3..];
        }

        try
        {
            return StrictUtf8.GetString(span);
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException($"{kind} '{path}' is not valid UTF-8: {ex.Message}", ex);
        }
    }

    private static byte[] ReadBoundedBytes(
        string path,
        long maxBytes,
        string kind,
        long? remainingTotalBytes = null,
        long? maxAggregateBytes = null)
    {
        using FileStream stream = VfxFileGuards.OpenRegularNonSymlinkFileForRead(path, kind);
        if (stream.CanSeek)
        {
            long length = stream.Length;
            if (length > maxBytes)
            {
                throw new InvalidDataException(
                    $"{kind} '{path}' ({length} bytes) exceeds maximum allowed size of {maxBytes} bytes.");
            }

            if (remainingTotalBytes.HasValue && length > remainingTotalBytes.Value)
            {
                long aggregateLimit = maxAggregateBytes ?? remainingTotalBytes.Value;
                throw new DirectoryBudgetExceededException(
                    $"Directory scan exceeds maximum aggregate size of {aggregateLimit} bytes at '{path}'.");
            }
        }

        long cap = remainingTotalBytes.HasValue
            ? Math.Min(maxBytes, Math.Max(0L, remainingTotalBytes.Value))
            : maxBytes;
        using var ms = new MemoryStream();
        byte[] buffer = new byte[81920];
        long total = 0;
        while (true)
        {
            int toRead = (int)Math.Min(buffer.Length, (cap - total) + 1);
            int read = stream.Read(buffer, 0, toRead);
            if (read == 0)
            {
                break;
            }

            total += read;
            if (total > maxBytes)
            {
                throw new InvalidDataException(
                    $"{kind} '{path}' exceeds maximum allowed size of {maxBytes} bytes.");
            }

            if (remainingTotalBytes.HasValue && total > remainingTotalBytes.Value)
            {
                long aggregateLimit = maxAggregateBytes ?? remainingTotalBytes.Value;
                throw new DirectoryBudgetExceededException(
                    $"Directory scan exceeds maximum aggregate size of {aggregateLimit} bytes at '{path}'.");
            }

            ms.Write(buffer, 0, read);
        }

        return ms.ToArray();
    }

    private static List<string> EnumerateProjectFiles(string rootDir, string searchPattern, int? maxCount = null)
    {
        var results = new List<string>();
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            MatchCasing = MatchCasing.CaseInsensitive,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        foreach (string file in Directory.EnumerateFiles(rootDir, searchPattern, options))
        {
            string rel = Path.GetRelativePath(rootDir, file);
            string[] segments = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (segments.Any(s => s is "bin" or "obj" or ".git" or ".vs" or ".merged-cache"))
            {
                continue;
            }

            if (maxCount.HasValue && results.Count >= maxCount.Value)
            {
                throw new InvalidDataException(
                    $"Directory '{rootDir}' exceeds maximum allowed file count of {maxCount.Value}.");
            }

            results.Add(file);
        }

        results.Sort(StringComparer.OrdinalIgnoreCase);
        return results;
    }

    private static List<string> ResolveValidationInputs(string input)
    {
        var files = ResolvePatchInputPaths([input]);
        // A manifest can own hashes even when the mod supplies no DAT files.
        if (!Directory.Exists(input)) return files;
        foreach (string manifestPath in EnumerateProjectFiles(input, "mod.json"))
        {
            string modDir = Path.GetDirectoryName(Path.GetFullPath(manifestPath))!;
            if (files.Any(path => path.StartsWith(modDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))) continue;
            if (TryLoadManifest(modDir)?.NativeClient?.ActionAliases?.Count > 0) files.Add(manifestPath);
        }
        return files;
    }

    private static DualModManifest? TryLoadManifest(string modDir)
    {
        string path = Path.Combine(modDir, "mod.json");
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return DualModManifest.LoadFromFile(path);
        }
        catch
        {
            return null;
        }
    }

    private static string RequireValue(string[] args, ref int index, string flagName)
    {
        if (index + 1 >= args.Length || string.IsNullOrWhiteSpace(args[index + 1]))
        {
            throw new CliUsageException($"Option '{flagName}' requires a value.");
        }

        index++;
        return args[index];
    }

    private static int UnknownCommand(string cmd, TextWriter stderr)
    {
        stderr.WriteLine($"Unknown command '{cmd}'. Run 'nativemods --help' for usage.");
        return ExitUsageError;
    }

    private static void PrintUsage(TextWriter writer)
    {
        writer.WriteLine($"nativemods {SdkVersion.Current} — LocalExile NativeMods Developer CLI");
        writer.WriteLine();
        writer.WriteLine("Commands:");
        writer.WriteLine("  nativemods export-character-rig <class-or-ast> --stock <dir> --out <rig.glb> [--reference-clip <name>]");
        writer.WriteLine("  nativemods import-player-clip <clip.glb> --rig <class-or-ast> --stock <dir> --clip-name <name> [--contacts <ms,...>] [--cancel <ms>] [--action <stance:action>] --out-dir <dir> [--mod-id <id>]");
        writer.WriteLine("  nativemods verify-player-rig <file.ast> [--amd <file.amd>] [--act <file.act>] [--contacts <animation-contacts.json>] [--json]");
        writer.WriteLine("  nativemods new tier1 <ModId> [--out <dir>] [--name <title>] [--author <name>] [--force]");
        writer.WriteLine("  nativemods new dual <ModId> [--out <dir>] [--name <title>] [--author <name>] [--force]");
        writer.WriteLine("  nativemods new content <ModId> [--out <dir>] [--name <title>] [--author <name>] [--force]");
        writer.WriteLine("  nativemods new overlay <ModId> [--out <dir>] [--name <title>] [--author <name>] [--force]");
        writer.WriteLine("  nativemods validate-skills <patchOrModDir> [--stock <stockDir>] [--against <patchOrModDir>...]");
        writer.WriteLine("  nativemods inspect-skill-tables");
        writer.WriteLine("  nativemods build-vfx <spec.json> --out <dir> [--stock-nodes <dir>] [--force]");
        writer.WriteLine("  nativemods validate-vfx <path> [--stock-nodes <dir>]");
        writer.WriteLine("  nativemods validate <patchOrModDir> [--against <patchOrModDir>...] [--stock <stockDir>] [--schema <schema.json>] [--sdk-version <ver>] [--json]");
        writer.WriteLine("  nativemods merge --stock <stockDir> --out <outputDir> [--schema <schema.json>] [--ooz-worker <ooz_worker.mjs>] [--json] <patchOrModDir>...");
        writer.WriteLine("  nativemods convert-audio --in <audioFile> --out <file.ogg> [--sample-rate <hz>] [--channels <1|2>] [--quality <0..10>] [--json]");
        writer.WriteLine("  nativemods build [modDir] [--configuration <Release|Debug>] [--output <dir>] [--skip-validate] [--json]");
        writer.WriteLine("  nativemods pack [modDir] [--out <dirOrZip>] [--compression <stored|deflate|brotli>] [--zip] [--no-bundle] [--json]");
        writer.WriteLine("  nativemods deploy <modDirOrZip> --target <localExileRoot> [--stock <stockDir>] [--compression <mode>] [--json]");
        writer.WriteLine("  nativemods watch <modDir> --target <localExileRoot> [--stock <stockDir>] [--debounce-ms <ms>] [--once] [--json]");
        writer.WriteLine("  nativemods inspect <bundles2|ggpk|datc64|mesh|bank|ctl> <target> [options] [--json]");
    }

    private static void PrintNewUsage(TextWriter writer)
    {
        writer.WriteLine("Usage: nativemods new <tier1|dual|content|overlay> <ModId> [--out <dir>] [--name <title>] [--author <name>] [--force]");
    }

    private static void PrintBuildVfxUsage(TextWriter writer)
    {
        writer.WriteLine("Usage: nativemods build-vfx <spec.json> --out <dir> [--stock-nodes <dir>] [--force]");
    }

    private static void PrintValidateVfxUsage(TextWriter writer)
    {
        writer.WriteLine("Usage: nativemods validate-vfx <path> [--stock-nodes <dir>]");
    }

    private static void PrintValidateUsage(TextWriter writer)
    {
        writer.WriteLine("Usage: nativemods validate <patchOrModDir> [--against <patchOrModDir>...] [--stock <stockDir>] [--schema <schema.json>] [--sdk-version <ver>] [--json]");
    }

    private static void PrintMergeUsage(TextWriter writer)
    {
        writer.WriteLine("Usage: nativemods merge --stock <stockDir> --out <outputDir> [--schema <schema.json>] [--ooz-worker <ooz_worker.mjs>] [--json] <patchOrModDir>...");
        writer.WriteLine("Offline node DAT patches require a new or empty standalone output directory outside .merged-cache.");
    }

    private static void PrintConvertAudioUsage(TextWriter writer)
    {
        writer.WriteLine("Usage: nativemods convert-audio --in <audioFile> --out <file.ogg> [--sample-rate <hz>] [--channels <1|2>] [--quality <0..10>] [--json]");
    }

    private static void PrintBuildUsage(TextWriter writer)
    {
        writer.WriteLine("Usage: nativemods build [modDir] [--configuration <Release|Debug>] [--output <dir>] [--skip-validate] [--json]");
    }

    private static void PrintPackUsage(TextWriter writer)
    {
        writer.WriteLine("Usage: nativemods pack [modDir] [--out <dirOrZip>] [--compression <stored|deflate|brotli>] [--zip] [--no-bundle] [--skip-validate] [--json]");
    }

    private static void PrintDeployUsage(TextWriter writer)
    {
        writer.WriteLine("Usage: nativemods deploy <modDirOrZip> --target <localExileRoot> [--stock <stockDir>] [--compression <stored|deflate|brotli>] [--allow-conflicts] [--allow-raw-access] [--no-merge] [--json]");
    }

    private static void PrintWatchUsage(TextWriter writer)
    {
        writer.WriteLine("Usage: nativemods watch <modDir> --target <localExileRoot> [--stock <stockDir>] [--compression <stored|deflate|brotli>] [--debounce-ms <ms>] [--once] [--no-build] [--json]");
    }
}
