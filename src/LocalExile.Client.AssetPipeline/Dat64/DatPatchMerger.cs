using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LocalExile.Client.AssetPipeline.Dat64;

/// <summary>
/// Abstraction for loading stock baseline <c>.datc64</c> table bytes by logical table name (e.g. <c>"BaseItemTypes"</c>).
/// </summary>
public interface IDat64Source
{
    bool TryReadTable(string tableName, out byte[] bytes);

    byte[]? ReadStockAsset(string virtualPath) => null;

    /// <summary>Localized virtual paths and their stock bytes. Legacy sources expose logical tables only.</summary>
    IEnumerable<KeyValuePair<string, byte[]>> ReadLocalizedSiblings(string tableName) => [];
}

/// <summary>
/// In-memory <see cref="IDat64Source"/> backed by a table-name dictionary (ideal for tests and programmatic merging).
/// </summary>
public sealed class InMemoryDat64Source : IDat64Source
{
    private readonly Dictionary<string, byte[]> _tables;

    public InMemoryDat64Source(IReadOnlyDictionary<string, byte[]> tables)
    {
        ArgumentNullException.ThrowIfNull(tables);
        _tables = new Dictionary<string, byte[]>(tables, StringComparer.OrdinalIgnoreCase);
    }

    public byte[]? ReadStockAsset(string virtualPath) => _tables.GetValueOrDefault(virtualPath);

    public IEnumerable<KeyValuePair<string, byte[]>> ReadLocalizedSiblings(string tableName) =>
        _tables.Where(pair => DatPatchMerger.IsLocalizedSibling(pair.Key, tableName));

    public bool TryReadTable(string tableName, out byte[] bytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        if (_tables.TryGetValue(tableName, out byte[]? found) ||
            _tables.TryGetValue($"Data/{tableName}.datc64", out found) ||
            _tables.TryGetValue($"{tableName}.datc64", out found))
        {
            bytes = found;
            return true;
        }

        bytes = [];
        return false;
    }
}

/// <summary>
/// Directory-backed <see cref="IDat64Source"/> supporting loose <c>Data/&lt;Table&gt;.datc64</c>,
/// direct <c>&lt;Table&gt;.datc64</c>, standalone <c>Content.ggpk</c> (<see cref="GgpkReader"/>),
/// or live read-only extraction from PoE 3.29 <c>Bundles2/_.index.bin</c> (<see cref="Bundles2Reader"/>).
/// </summary>
public sealed class DirectoryDat64Source : IDat64Source, IDisposable
{
    private readonly string _rootDir;
    private readonly string? _oozWorker;
    private IGameArchiveReader? _archive;
    private ILookup<string, string>? _localizedArchivePaths;

    /// <summary>LocalExile's stock decoder, for both Client and the Tools/re extracted tree.</summary>
    public string? OozWorker => _oozWorker ?? ResolveOozWorker(_rootDir);

    internal static string? ResolveOozWorker(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
            return Bundles2Reader.DiscoverOozWorker(string.Empty);
        string root;
        try
        {
            root = Path.GetFullPath(directory);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Bundles2Reader.DiscoverOozWorker(string.Empty);
        }
        while (Path.TrimEndingDirectorySeparator(root) is { } trimmed && trimmed.Length < root.Length)
            root = trimmed;
        if (File.Exists(root)) root = Path.GetDirectoryName(root) ?? root;
        string name = Path.GetFileName(root);
        if (name.Equals("Data", StringComparison.OrdinalIgnoreCase) || name.Equals("Bundles2", StringComparison.OrdinalIgnoreCase))
            root = Path.GetDirectoryName(root) ?? root;
        string suffix = Path.Combine("Tools", "re", "out", "full", "content", "files");
        if (root.EndsWith(Path.DirectorySeparatorChar + suffix, StringComparison.OrdinalIgnoreCase))
            root = Path.Combine(root[..^suffix.Length], "Client");
        return Bundles2Reader.DiscoverOozWorker(root);
    }

    public DirectoryDat64Source(string rootDir) : this(rootDir, oozWorker: null) { }

    public DirectoryDat64Source(string rootDir, string? oozWorker)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDir);
        _rootDir = rootDir;
        _oozWorker = string.IsNullOrWhiteSpace(oozWorker) ? null : oozWorker;
    }

    public bool TryReadTable(string tableName, out byte[] bytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        string fileName = tableName.EndsWith(".datc64", StringComparison.OrdinalIgnoreCase)
            ? tableName
            : tableName + ".datc64";

        if (File.Exists(_rootDir))
        {
            _archive ??= GgpkReader.Open(_rootDir, oozWorkerScript: OozWorker);
            if (_archive.TryReadFile($"Data/{fileName}", out bytes))
            {
                return true;
            }

            bytes = [];
            return false;
        }

        // Exact-case paths keep their earlier precedence; other spellings are a fallback.
        string exactDataPath = Path.Combine(_rootDir, "Data", fileName);
        string exactRootPath = Path.Combine(_rootDir, fileName);
        string? loosePath = File.Exists(exactDataPath) ? exactDataPath
            : File.Exists(exactRootPath) ? exactRootPath
            : FindLooseEntry(_rootDir, "Data", directories: true) is { } dataDirectory &&
              FindLooseEntry(dataDirectory, fileName) is { } looseDataPath ? looseDataPath
            : FindLooseEntry(_rootDir, fileName);
        if (loosePath is not null)
        {
            bytes = File.ReadAllBytes(loosePath);
            return true;
        }

        // Check loose DAT files under _rootDir first (for Data/ directories), then archives under AssetRoot (handles Data/ and Bundles2/).
        string archiveRoot = AssetRoot;
        string ggpkPath = Path.Combine(archiveRoot, "Content.ggpk");
        if (File.Exists(ggpkPath))
        {
            _archive ??= GgpkReader.Open(ggpkPath, oozWorkerScript: OozWorker);
            if (_archive.TryReadFile($"Data/{fileName}", out bytes))
            {
                return true;
            }
        }

        string indexPath = Path.Combine(archiveRoot, "Bundles2", "_.index.bin");
        if (File.Exists(indexPath))
        {
            _archive ??= Bundles2Reader.Open(archiveRoot, OozWorker);
            if (_archive.TryReadFile($"Data/{fileName}", out bytes))
            {
                return true;
            }
        }

        bytes = [];
        return false;
    }

    public IEnumerable<KeyValuePair<string, byte[]>> ReadLocalizedSiblings(string tableName)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(_rootDir))
        {
            bool hasArchive = File.Exists(Path.Combine(_rootDir, "Content.ggpk")) ||
                File.Exists(Path.Combine(_rootDir, "Bundles2", "_.index.bin"));
            string? looseDataDir = FindLooseEntry(_rootDir, "Data", directories: true);
            string root = looseDataDir ?? _rootDir;
            // Only scan subdirectories of a loose Data/ folder (or standalone loose-data root without an archive).
            IEnumerable<string> dirs = looseDataDir is not null || !hasArchive
                ? Directory.EnumerateDirectories(root).Prepend(root)
                : [root];
            foreach (string dir in dirs)
            {
                foreach (string extension in new[] { ".datc64", ".datcl64" })
                {
                    string path = dir == root ? $"Data/{tableName}{extension}" : $"Data/{Path.GetFileName(dir)}/{tableName}{extension}";
                    if (DatPatchMerger.IsLocalizedSibling(path, tableName) &&
                        FindLooseEntry(dir, tableName + extension) is { } file && seen.Add(path))
                    {
                        yield return new(path, File.ReadAllBytes(file));
                    }
                }
            }
        }
        string archiveRoot = AssetRoot;
        if (_archive is null && (File.Exists(archiveRoot) || File.Exists(Path.Combine(archiveRoot, "Content.ggpk")) ||
            File.Exists(Path.Combine(archiveRoot, "Bundles2", "_.index.bin"))))
        {
            _archive = GameArchiveReader.Open(archiveRoot, OozWorker);
        }
        if (_archive is not null)
        {
            _localizedArchivePaths ??= _archive.ListPaths("Data/")
                .Where(path => path.EndsWith(".datc64", StringComparison.OrdinalIgnoreCase) ||
                    path.EndsWith(".datcl64", StringComparison.OrdinalIgnoreCase))
                .ToLookup(path => Path.GetFileNameWithoutExtension(path), StringComparer.OrdinalIgnoreCase);
            foreach (string path in _localizedArchivePaths[tableName])
            {
                if (DatPatchMerger.IsLocalizedSibling(path, tableName) && seen.Add(path))
                {
                    yield return new(path, _archive.ReadFile(path));
                }
            }
        }
    }

    private string AssetRoot
    {
        get
        {
            string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(_rootDir));
            return name.Equals("Data", StringComparison.OrdinalIgnoreCase) || name.Equals("Bundles2", StringComparison.OrdinalIgnoreCase)
                ? Path.GetFullPath(Path.Combine(_rootDir, "..")) : _rootDir;
        }
    }

    public byte[]? ReadStockAsset(string virtualPath)
    {
        string path = Text.TextAssetPatcher.ValidateAndNormalizeSafeVirtualPath(virtualPath);
        string root = AssetRoot;
        if (FindLooseAsset(path) is { } file) return File.ReadAllBytes(file);
        string ggpk = File.Exists(root) ? root : Path.Combine(root, "Content.ggpk");
        if (File.Exists(ggpk)) _archive ??= GgpkReader.Open(ggpk, oozWorkerScript: OozWorker);
        else if (File.Exists(Path.Combine(root, "Bundles2", "_.index.bin"))) _archive ??= Bundles2Reader.Open(root, OozWorker);
        return _archive is not null && _archive.TryReadFile(path, out var bytes) ? bytes : null;
    }

    public string? FindLooseAsset(string virtualPath)
    {
        string path = Text.TextAssetPatcher.ValidateAndNormalizeSafeVirtualPath(virtualPath);
        string root = AssetRoot;
        string[] parts = path.Split('/');
        string? dir = root;
        foreach (string part in parts[..^1])
        {
            dir = FindLooseEntry(dir, part, directories: true);
            if (dir is null) break;
        }
        return dir is null ? null : FindLooseEntry(dir, parts[^1]);
    }

    internal static string? FindLooseEntry(string directory, string name, bool directories = false)
    {
        if (!Directory.Exists(directory))
        {
            return null;
        }

        // An exact-case entry wins, as it did before case-insensitive lookup was added.
        string exact = Path.Combine(directory, name);
        if (directories ? Directory.Exists(exact) : File.Exists(exact))
        {
            return exact;
        }

        string? found = null;
        foreach (string entry in directories ? Directory.EnumerateDirectories(directory) : Directory.EnumerateFiles(directory))
        {
            if (!Path.GetFileName(entry).Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (found is not null)
            {
                throw new InvalidDataException($"Ambiguous loose asset path '{Path.Combine(directory, name)}'.");
            }

            found = entry;
        }

        return found;
    }

    public void Dispose()
    {
        _archive?.Dispose();
        _archive = null;
        _localizedArchivePaths = null;
    }
}

/// <summary>
/// Recorded metadata for a single merged content entry in <c>content-row-map.json</c>.
/// </summary>
public sealed record ContentRowMapEntry
{
    public required string ModId { get; init; }
    public required int RowIndex
    {
        get;
        init => field = value >= 0 ? value : throw new JsonException("Row index must be non-negative.");
    }

    public bool TryGetUInt16RowIndex(out ushort index)
    {
        index = RowIndex <= ushort.MaxValue ? (ushort)RowIndex : default;
        return RowIndex <= ushort.MaxValue;
    }

    public ushort RequireUInt16RowIndex() => TryGetUInt16RowIndex(out ushort index)
        ? index : throw new InvalidOperationException($"Row index {RowIndex} does not fit in a UInt16.");

    public uint? Hash32 { get; init; }
    public ushort? Hash16 { get; init; }
    public string? StockId { get; init; }
}

public sealed record ContentModifiedRowEntry
{
    public ContentModifiedRowEntry(string modId, int rowIndex, string? key, IReadOnlyList<string> columns)
    {
        ModId = modId;
        RowIndex = rowIndex;
        Key = key;
        Columns = columns;
    }

    public string ModId { get; init; }

    public int RowIndex
    {
        get;
        init => field = value >= 0 ? value : throw new JsonException("Modified row index must be non-negative.");
    }

    public string? Key { get; init; }
    public IReadOnlyList<string> Columns { get; init; }
}

/// <summary>
/// Per-table summary and symbolic entry mapping recorded in <c>content-row-map.json</c>.
/// </summary>
public sealed record ContentTableRowMap
{
    public string? RelativePath { get; init; }
    public IReadOnlyList<ContentModifiedRowEntry>? ModifiedRows { get; init; }

    public required int StockRowCount { get; init; }
    public required int MergedRowCount { get; init; }
    public required string TableSha256 { get; init; }
    public required IReadOnlyDictionary<string, ContentRowMapEntry> Entries { get; init; }
}

/// <summary>
/// Metadata for a generated Route A text overlay (e.g. <c>Metadata/StatDescriptions/&lt;mod&gt;_custom_stats.txt</c>).
/// </summary>
public sealed record GeneratedOverlayEntry
{
    public required string VirtualPath { get; init; }
    public required string Sha256 { get; init; }
}

/// <summary>
/// Deterministic <c>content-row-map.json</c> manifest + SHA-256 handshake digest emitted by <see cref="DatPatchMerger"/>
/// so client and server can verify exact row-ID and hash parity at handshake.
/// </summary>
public sealed record ContentRowMap
{
    public const int CurrentSchemaVersion = 1;
    public string? ClientBuild { get; init; }
    public string? SchemaFingerprint { get; init; }
    public string? GameplayDigest { get; init; }
    public string? CosmeticDigest { get; init; }


    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly JsonSerializerOptions ReadJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public required string Digest { get; init; }
    public required IReadOnlyList<string> Mods { get; init; }
    public required IReadOnlyDictionary<string, ContentTableRowMap> Tables { get; init; }
    public required IReadOnlyList<GeneratedOverlayEntry> GeneratedOverlays { get; init; }

    /// <summary>SHA-256 over the appended <c>WorldAreas</c> rows (<see cref="Dat64.AreaRowsDigest"/>); null without any.</summary>
    public string? AreaRowsDigest { get; init; }

    /// <summary>SHA-256 of the area digest and WorldAreas table checksum, separated by a newline.</summary>
    public string? AreaTableBinding { get; init; }

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    public static ContentRowMap Parse(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        return JsonSerializer.Deserialize<ContentRowMap>(json, ReadJsonOptions)
            ?? throw new InvalidDataException("Failed to deserialize content-row-map.json.");
    }
}

/// <summary>
/// Complete output of a multi-mod <see cref="DatPatchMerger"/> run.
/// </summary>
public sealed record DatPatchMergeResult(
    IReadOnlyDictionary<string, byte[]> MergedTables,
    IReadOnlyDictionary<string, byte[]> GeneratedOverlays,
    ContentRowMap RowMap,
    string RowMapJson)
{
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

public sealed record MergeOptions
{
    public bool SynchronizeLocalizedSiblings { get; init; } = true;
    public IReadOnlyDictionary<string, byte[]>? AdditionalOverlays { get; init; }
    public IReadOnlyList<string> OverlayMods { get; init; } = [];

    /// <summary>
    /// Optional opt-in locale (BCP-47 tag or PoE folder name, e.g. <c>"zh-CN"</c> / <c>"Simplified Chinese"</c>)
    /// applied to primary <c>Data/&lt;Table&gt;.datc64</c> display string columns after computing canonical
    /// <c>GameplayDigest</c>. Keeps multiplayer digests invariant across languages.
    /// </summary>
    public string? PreferredPrimaryLocale { get; init; }

    /// <summary>
    /// When <see langword="true"/> and <see cref="PreferredPrimaryLocale"/> is unset, probes stock
    /// <c>BaseItemTypes.datc64</c> (<c>CurrencyRerollRare</c>) for an exact-match in-place community translation.
    /// </summary>
    public bool DetectPrimaryLocaleFromStock { get; init; }
}

/// <summary>
/// Schema-driven multi-mod <c>.datc64</c> delta merger.
/// Deterministically merges append/modify/allocateDeadStat patches from multiple mods into a single
/// conflict-free set of <c>.datc64</c> binaries, Route A <c>Metadata/StatDescriptions/*.txt</c> overlays,
/// and a SHA-256-digested <c>content-row-map.json</c>.
/// </summary>
public static partial class DatPatchMerger
{
    private static readonly HashSet<string> NodeTableNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "PassiveSkills", "PassiveSkillMasteryGroups", "PassiveSkillMasteryEffects",
        "PassiveJewelSlots", "PassiveSkillOverrides", "PassiveSkillTattoos", "AlternatePassiveSkills",
        "PassiveTreeExpansionSkills", "MapDeviceRecipes", "MapPins", "MapConnections",
        "MemoryLineType", "PantheonPanelLayout", "VillageShippingPorts",
        "DeepwaterRooms", "SanctumRoomTypes", "SanctumRooms",
        "IncursionRooms", "DelveFeatures", "DelveRooms",
        "LabyrinthSection", "LabyrinthSectionLayout",
    };

    internal static bool IsNodeTable(string tableName) => NodeTableNames.Contains(tableName);

    private const string RefPrefix = "$ref:";
    private const string LookupPrefix = "$lookup:";

    private static readonly HashSet<string> ForbiddenStatsModifyColumns = new(StringComparer.OrdinalIgnoreCase)
    {
        "Id",
        "HASH32",
    };

    /// <summary>
    /// Merges an ordered/unordered set of <see cref="DatPatchDocument"/> patches against stock <c>.datc64</c>
    /// tables and optionally writes the output directory. Node DAT outputs require a new or empty
    /// standalone directory and cannot be mounted as a runtime <c>Client/Mods/.merged-cache/</c>.
    /// </summary>
    public static DatPatchMergeResult Merge(
        IDat64Source source,
        IReadOnlyList<DatPatchDocument> patches,
        Dat64SchemaRegistry? schemaRegistry = null,
        string? outputDirectory = null,
        MergeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(patches);

        bool includesOfflineTables = false;
        foreach (DatPatchDocument patch in patches)
        {
            ArgumentNullException.ThrowIfNull(patch);
            DatPatchDocument.ValidateStructure(patch);
            includesOfflineTables |= patch.Tables.Keys.Any(Dat64SchemaRegistry.IsOfflineOnlyTable);
        }

        Dat64SchemaRegistry registry = schemaRegistry ?? Dat64SchemaRegistry.LoadDefault329();
        if (includesOfflineTables && schemaRegistry is not null)
        {
            ValidateNodeLayouts(registry);
        }

        // 1. Deterministic topological sort by Declared Depends + OrdinalIgnoreCase ModId tie-breaker,
        //    then lower skill, voice, and specialty stash slot declarations before reserving cross-table references.
        List<DatPatchDocument> orderedMods = StashTabLayoutPlanner.ExpandAll(
            [.. SortModsDeterministically(patches)
                .Select(Skills.SkillPatchExpander.Expand)
                .Select(p => VoiceLineExpander.Expand(p, source, registry))],
            source,
            registry);

        if (ActionCatalog.Validate(orderedMods, source, registry).FirstOrDefault() is { } actionError)
            throw new InvalidOperationException(actionError);

        // 2. Policy & schema pre-validation across all mods before touching any bytes.
        var touchedTableNames = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenEntryKeys = new Dictionary<(string Table, string Key), string>(TupleKeyComparer.Instance);
        int totalDeadStatRequests = 0;
        // Mods whose PassiveSkills patch adds Atlas ascendancy nodes, and node tables that keep the merge offline.
        var ascendancyNodeMods = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var runtimeNodeTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var offlineNodeTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (DatPatchDocument mod in orderedMods)
        {
            if (mod.AllocateDeadStat.Count > 0)
            {
                touchedTableNames.Add("Stats");
                totalDeadStatRequests += mod.AllocateDeadStat.Count;

                foreach (DeadStatAllocationSpec deadSpec in mod.AllocateDeadStat)
                {
                    if (string.IsNullOrWhiteSpace(deadSpec.Key))
                    {
                        throw new InvalidOperationException($"Mod '{mod.ModId}' contains an allocateDeadStat entry with an empty key.");
                    }

                    var tupleKey = ("Stats", deadSpec.Key.Trim());
                    if (seenEntryKeys.TryGetValue(tupleKey, out string? existingMod))
                    {
                        throw new InvalidOperationException(
                            $"Duplicate (table, entryKey) conflict for ('Stats', '{deadSpec.Key}'): declared by both '{existingMod}' and '{mod.ModId}'.");
                    }

                    seenEntryKeys[tupleKey] = mod.ModId;
                }
            }

            var seenNodeTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (rawTableName, tablePatch) in mod.Tables)
            {
                if (Dat64SchemaRegistry.IsOfflineOnlyTable(rawTableName) && !seenNodeTables.Add(rawTableName.Trim()))
                {
                    throw new InvalidOperationException($"Node table '{rawTableName}' is specified more than once in mod '{mod.ModId}'.");
                }

                if (tablePatch is null)
                {
                    continue;
                }

                if (tablePatch.Append.Count > 0 && Dat64SchemaRegistry.RestrictedTables.TryGetValue(rawTableName.Trim(), out string? reason))
                {
                    throw new InvalidOperationException($"Mod '{mod.ModId}' attempted to append to closed table '{rawTableName}'. {reason}");
                }

                Dat64TableSchema tableSchema = registry.GetRequiredTable(rawTableName);
                string canonicalName = tableSchema.Name;

                if (tablePatch.Modify.Count > 0 && Dat64SchemaRegistry.ReferenceOnlyTables.Contains(canonicalName))
                {
                    throw new InvalidOperationException($"Table '{canonicalName}' is read-only and cannot be modified by '{mod.ModId}'.");
                }

                if (AscendancyAppendRules.IsAscendancyTable(canonicalName) &&
                    AscendancyAppendRules.Validate(tablePatch, tableSchema) is [string ascendancyError, ..])
                {
                    throw AscendancyAppendRules.Error(mod.ModId, ascendancyError);
                }

                if (AscendancyArtAppendRules.IsAscendancyArtTable(canonicalName) &&
                    AscendancyArtAppendRules.Validate(tablePatch, tableSchema) is [string artError, ..])
                {
                    throw AscendancyArtAppendRules.Error(mod.ModId, artError);
                }

                if (AscendancyNodeAppendRules.IsAscendancyNodePatch(canonicalName, tablePatch))
                {
                    if (AscendancyNodeAppendRules.Validate(tablePatch, tableSchema) is [string nodeError, ..])
                    {
                        throw AscendancyNodeAppendRules.Error(mod.ModId, nodeError);
                    }

                    ascendancyNodeMods.Add(mod.ModId);
                    runtimeNodeTables.Add(canonicalName);
                }
                else if (IsNodeTable(canonicalName))
                {
                    offlineNodeTables.Add(canonicalName);
                }

                if (tablePatch.Append.Count > 0)
                {
                    if (tableSchema.Hash32Column is not null && tableSchema.Policy.Hash32 == Dat64Hash32Policy.None)
                    {
                        throw new InvalidOperationException($"No verified HASH32 policy registered for '{canonicalName}' in mod '{mod.ModId}'.");
                    }

                    if (tableSchema.Hash16Column is not null && tableSchema.Policy.Hash16 == Dat64Hash16Policy.None)
                    {
                        throw new InvalidOperationException($"No verified HASH16 policy registered for '{canonicalName}' in mod '{mod.ModId}'.");
                    }

                    ValidateTableAppendable(tableSchema, mod.ModId);

                    foreach (DatAppendEntry entry in tablePatch.Append)
                    {
                        if (string.IsNullOrWhiteSpace(entry.Key))
                        {
                            throw new InvalidOperationException(
                                $"Mod '{mod.ModId}' contains an append entry on table '{canonicalName}' with an empty key.");
                        }

                        var tupleKey = (canonicalName, entry.Key.Trim());
                        if (seenEntryKeys.TryGetValue(tupleKey, out string? existingMod))
                        {
                            throw new InvalidOperationException(
                                $"Duplicate (table, entryKey) conflict for ('{canonicalName}', '{entry.Key}'): declared by both '{existingMod}' and '{mod.ModId}'.");
                        }

                        seenEntryKeys[tupleKey] = mod.ModId;
                    }
                }

                if (tablePatch.Append.Count > 0 || tablePatch.Modify.Count > 0)
                {
                    touchedTableNames.Add(canonicalName);
                }
            }
        }

        if (totalDeadStatRequests > Dat64SchemaRegistry.DeadStatSlots.Count)
        {
            throw new InvalidOperationException(
                $"Dead stat allocation limit exceeded: mods requested {totalDeadStatRequests} custom Stats slots, but only {Dat64SchemaRegistry.DeadStatSlots.Count} verified dead stock rows exist in Stats.datc64. " +
                "Use unbounded high-ID StatsComponent (>= 0x10000) for additional entity stats.");
        }

        // 3. Load stock tables & validate row strides.
        var tableStates = new Dictionary<string, TableMergeState>(StringComparer.OrdinalIgnoreCase);
        foreach (string tableName in touchedTableNames)
        {
            LoadTableState(tableName, source, registry, tableStates);
        }

        // Auxiliary read-only lookup cache for referenced tables (e.g., resolving CurrencyItems Id via BaseItemTypes or $lookup:Table:Id).
        var auxReadTables = new Dictionary<string, Dat64Table>(StringComparer.OrdinalIgnoreCase);

        // 4. Pass 1 — Reserve row indices for all dead-stat allocations & all append entries (enables forward/mutual $ref).
        var reservedSymbols = new Dictionary<(string Table, string Key), ReservedRow>(TupleKeyComparer.Instance);
        var lookupContext = new LookupResolutionContext(source, registry, tableStates, auxReadTables, reservedSymbols);
        var allocatedDeadSlots = new List<(DatPatchDocument Mod, DeadStatAllocationSpec Spec, int RowIndex, string StockId)>();

        if (totalDeadStatRequests > 0)
        {
            TableMergeState statsState = tableStates["Stats"];
            var usedDeadSlots = new HashSet<int>();

            // First validate and reserve any explicit PreferredSlot requests.
            var assignedSlots = new Dictionary<(string ModId, string Key), int>();
            foreach (DatPatchDocument mod in orderedMods)
            {
                foreach (DeadStatAllocationSpec spec in mod.AllocateDeadStat)
                {
                    if (!spec.PreferredSlot.HasValue)
                    {
                        continue;
                    }

                    int slot = spec.PreferredSlot.Value;
                    if (slot == Dat64SchemaRegistry.ForbiddenDummyStatRow)
                    {
                        throw new InvalidOperationException(
                            $"Mod '{mod.ModId}' requested forbidden Stats row {Dat64SchemaRegistry.ForbiddenDummyStatRow} ('dummy_stat_display_nothing', referenced by 375 stock mods) for dead stat '{spec.Key}'.");
                    }

                    if (!Dat64SchemaRegistry.DeadStatSlotSet.Contains(slot))
                    {
                        throw new InvalidOperationException(
                            $"Mod '{mod.ModId}' requested Stats row {slot} for dead stat '{spec.Key}', which is not in the 30 live-verified dead stock slots.");
                    }

                    if (!usedDeadSlots.Add(slot))
                    {
                        throw new InvalidOperationException(
                            $"Dead stat slot {slot} collision: requested by mod '{mod.ModId}' ('{spec.Key}') after already being allocated.");
                    }

                    assignedSlots[(mod.ModId, spec.Key.Trim())] = slot;
                }
            }

            // Deterministically assign remaining dead stat allocations from the 30-slot pool in ascending verified order.
            int poolCursor = 0;
            foreach (DatPatchDocument mod in orderedMods)
            {
                foreach (DeadStatAllocationSpec spec in mod.AllocateDeadStat)
                {
                    string key = spec.Key.Trim();
                    int slot;
                    if (!assignedSlots.TryGetValue((mod.ModId, key), out slot))
                    {
                        while (poolCursor < Dat64SchemaRegistry.DeadStatSlots.Count &&
                               usedDeadSlots.Contains(Dat64SchemaRegistry.DeadStatSlots[poolCursor]))
                        {
                            poolCursor++;
                        }

                        if (poolCursor >= Dat64SchemaRegistry.DeadStatSlots.Count)
                        {
                            throw new InvalidOperationException(
                                $"Dead stat slot pool exhausted while allocating '{key}' for mod '{mod.ModId}' (max {Dat64SchemaRegistry.DeadStatSlots.Count}).");
                        }

                        slot = Dat64SchemaRegistry.DeadStatSlots[poolCursor++];
                        usedDeadSlots.Add(slot);
                    }

                    if (slot < 0 || slot >= statsState.StockTable.RowCount)
                    {
                        throw new InvalidOperationException(
                            $"Allocated dead Stats row {slot} exceeds stock Stats.datc64 row count ({statsState.StockTable.RowCount}).");
                    }

                    string stockId = statsState.StockTable.ReadString(slot, statsState.Schema.PrimaryIdColumn!.Offset);
                    allocatedDeadSlots.Add((mod, spec, slot, stockId));
                    reservedSymbols[("Stats", key)] = new ReservedRow(mod.ModId, "Stats", key, slot, stockId);
                }
            }
        }

        // Reserve row indices for every appended entry across all mods (deterministic mod -> canonical table -> entry order).
        var stagedAppends = new List<(DatPatchDocument Mod, TableMergeState State, DatAppendEntry Entry, int ReservedRowIndex)>();
        foreach (DatPatchDocument mod in orderedMods)
        {
            foreach (string rawTableName in mod.Tables.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
            {
                DatTablePatch? tablePatch = mod.Tables[rawTableName];
                if (tablePatch is null || tablePatch.Append.Count == 0)
                {
                    continue;
                }

                Dat64TableSchema schema = registry.GetRequiredTable(rawTableName);
                TableMergeState state = tableStates[schema.Name];

                foreach (DatAppendEntry entry in tablePatch.Append)
                {
                    if (state.NextReservedRowIndex >= schema.Policy.MaxTotalRows)
                    {
                        if (schema.Policy.RowCap is int cap)
                        {
                            string message = $"Table '{schema.Name}' exceeds its limit of {cap} total rows ({schema.Policy.RowCapReason}) while appending '{entry.Key}'.";
                            throw AscendancyAppendRules.IsAscendancyTable(schema.Name)
                                ? AscendancyAppendRules.Error(mod.ModId, message)
                                : new InvalidOperationException($"{message} Mod '{mod.ModId}'.");
                        }

                        throw new InvalidOperationException(
                            $"Table '{schema.Name}' exceeds PoE 3.29's {schema.Policy.RowIndexWidth.ToString().ToLowerInvariant()} index ceiling of {schema.Policy.MaxTotalRows} total rows while appending '{entry.Key}' for mod '{mod.ModId}'.");
                    }

                    int newRowIndex = state.NextReservedRowIndex++;
                    string key = entry.Key.Trim();
                    reservedSymbols[(schema.Name, key)] = new ReservedRow(mod.ModId, schema.Name, key, newRowIndex, StockId: null);
                    state.ReservedAppends.Add(entry);
                    stagedAppends.Add((mod, state, entry, newRowIndex));
                }
            }
        }

        // 5. Pass 2a — Apply allocated dead stats on Stats.datc64 & stage Route A StatDescriptions overlays.
        var statDescriptionBlocksByPath = new SortedDictionary<string, List<(IReadOnlyList<string> StatIds, DeadStatDescriptionSpec Spec)>>(StringComparer.OrdinalIgnoreCase);
        bool nodeMerge = tableStates.Values.Any(state => IsOfflineNodeTable(state.Schema.Name));

        foreach (var (mod, spec, rowIndex, stockId) in allocatedDeadSlots)
        {
            TableMergeState statsState = tableStates["Stats"];
            byte[] rowBytes = statsState.Patcher.CloneRow(rowIndex);

            string[] editedColumns = ApplyDeadStatNonIdOverrides(statsState, rowBytes, mod.ModId, spec, reservedSymbols, lookupContext);
            if (editedColumns.Length > 0)
            {
                statsState.Patcher.UpdateRow(rowIndex, rowBytes);
                statsState.ModifiedRows.Add(rowIndex);
                statsState.Edits.Add(new(mod.ModId, rowIndex, spec.Key.Trim(), editedColumns));
            }

            statsState.RowMapEntries[spec.Key.Trim()] = new ContentRowMapEntry
            {
                ModId = mod.ModId,
                RowIndex = rowIndex,
                StockId = stockId,
            };

            if (spec.Description is not null)
            {
                var statIds = new List<string>(1 + spec.Description.AdditionalStats.Count) { stockId };
                foreach (string extraRef in spec.Description.AdditionalStats)
                {
                    statIds.Add(ResolveStatDescriptionStatId(extraRef, mod.ModId, $"allocateDeadStat '{spec.Key}'", reservedSymbols));
                }

                AddStatDescriptionBlock(statDescriptionBlocksByPath, ResolveStatDescriptionOutputPath(mod.ModId, spec.OutputPath, nodeMerge), statIds, spec.Description);
            }
        }

        // Also stage standalone single- and multi-stat StatDescriptions entries (e.g. \t2 <stat1> <stat2> min/max ranges).
        foreach (DatPatchDocument mod in orderedMods)
        {
            foreach (MultiStatDescriptionSpec multiSpec in mod.StatDescriptions)
            {
                if (multiSpec is null || multiSpec.Stats.Count == 0 || multiSpec.Description is null)
                {
                    throw new InvalidOperationException(
                        $"Mod '{mod.ModId}' contains a statDescriptions entry with empty 'stats' or missing 'description'.");
                }

                var statIds = new List<string>(multiSpec.Stats.Count);
                foreach (string rawStat in multiSpec.Stats)
                {
                    statIds.Add(ResolveStatDescriptionStatId(rawStat, mod.ModId, "statDescriptions", reservedSymbols));
                }

                AddStatDescriptionBlock(statDescriptionBlocksByPath, ResolveStatDescriptionOutputPath(mod.ModId, multiSpec.OutputPath, nodeMerge), statIds, multiSpec.Description);
            }
        }

        // 6. Pass 2b — Apply in-place modify entries on existing stock rows.
        // WorldAreas columns a modify changed, per stock row: an area cloned from that row carries them in its digest.
        var modifiedAreaOffsets = new Dictionary<int, HashSet<int>>();
        var nodeClaims = new Dictionary<(string Table, int Row, int Offset), string>();
        var deferredMtxAutoHashRows = new HashSet<int>();
        foreach (DatPatchDocument mod in orderedMods)
        {
            foreach (string rawTableName in mod.Tables.Keys
                         .OrderBy(k => k.Equals("MtxTypes", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                         .ThenBy(k => k, StringComparer.OrdinalIgnoreCase))
            {
                DatTablePatch? tablePatch = mod.Tables[rawTableName];
                if (tablePatch is null || tablePatch.Modify.Count == 0)
                {
                    continue;
                }

                Dat64TableSchema schema = registry.GetRequiredTable(rawTableName);
                TableMergeState state = tableStates[schema.Name];

                foreach (DatModifyEntry modEntry in tablePatch.Modify)
                {
                    int targetRow = ResolveExistingStockRow(state, modEntry.RowIndex, modEntry.Id, mod.ModId, source, registry, tableStates, auxReadTables);
                    if (schema.Name.Equals("Stats", StringComparison.OrdinalIgnoreCase) &&
                        targetRow == Dat64SchemaRegistry.ForbiddenDummyStatRow)
                    {
                        throw new InvalidOperationException(
                            $"Mod '{mod.ModId}' attempted to modify forbidden Stats row {Dat64SchemaRegistry.ForbiddenDummyStatRow} ('dummy_stat_display_nothing').");
                    }

                    if (IsNodeTable(schema.Name))
                    {
                        ValidateNodeStockPointers(state, targetRow);
                        RecordInheritedNodeColumns(state, targetRow, targetRow, modEntry.Fields);
                    }

                    byte[] rowBytes = state.Patcher.CloneRow(targetRow);
                    string ctx = $"modify row {targetRow}";
                    bool isStats = schema.Name.Equals("Stats", StringComparison.OrdinalIgnoreCase);
                    var fieldOffsets = ApplyFields(
                        state,
                        rowBytes,
                        modEntry.Fields,
                        mod.ModId,
                        entryContext: ctx,
                        reservedSymbols,
                        lookupContext,
                        forbidStatsId: isStats);

                    var opOffsets = ApplyExplicitArrayOps(
                        state,
                        rowBytes,
                        modEntry.ArrayOps,
                        mod.ModId,
                        entryContext: ctx,
                        reservedSymbols,
                        lookupContext,
                        forbidStatsId: isStats);

                    if (NodeTableNames.Contains(schema.Name) &&
                        (WasWritten(schema.PrimaryIdColumn) || WasWritten(schema.Hash16Column) ||
                         WasWritten(schema.Hash32Column) || WasWritten(state.PassiveGraphIdColumn)))
                    {
                        throw new InvalidOperationException(
                            $"Mod '{mod.ModId}' cannot modify the identity of stock {schema.Name} row {targetRow}.");
                    }

                    bool WasWritten(Dat64ColumnSchema? column) => column is not null && fieldOffsets.Contains(column.Offset);

                    if (IsNodeTable(schema.Name))
                    {
                        CheckNodeColumnOverlap(schema.Name, fieldOffsets, opOffsets, mod.ModId, ctx);
                        foreach (int offset in fieldOffsets.Concat(opOffsets))
                        {
                            var claim = (schema.Name, targetRow, offset);
                            if (!nodeClaims.TryAdd(claim, mod.ModId))
                            {
                                throw new InvalidOperationException(
                                    $"Node column conflict on {schema.Name} row {targetRow} offset {offset}: " +
                                    $"mods '{DiagnosticValue(nodeClaims[claim])}' and '{DiagnosticValue(mod.ModId)}'. A column may be edited only once.");
                            }
                        }
                    }

                    ValidateMapConnection(state, rowBytes, fieldOffsets, targetRow, mod.ModId, ctx, lookupContext);
                    // Validate modified identity/hash columns and keep derived hashes & primary-ID index coherent.
                    if (schema.PrimaryIdColumn is { } modIdCol && fieldOffsets.Contains(modIdCol.Offset))
                    {
                        string oldId = ReadStringFromPatcherSnapshot(state.Patcher,
                            BinaryPrimitives.ReadUInt64LittleEndian(state.Patcher.GetFixedRowSpan(targetRow).Slice(modIdCol.Offset, 8)));
                        string newId = ReadStringFromPatcherSnapshot(state.Patcher,
                            BinaryPrimitives.ReadUInt64LittleEndian(rowBytes.AsSpan(modIdCol.Offset, 8)));
                        if (!string.Equals(oldId, newId, StringComparison.Ordinal))
                        {
                            if (!string.IsNullOrEmpty(newId) && !state.UsedPrimaryIds.Add(newId))
                            {
                                throw new InvalidOperationException(
                                    $"Duplicate {schema.Name}.{modIdCol.Name} ('{newId}') while modifying row {targetRow} in mod '{mod.ModId}'.");
                            }
                            if (!string.IsNullOrEmpty(oldId))
                            {
                                state.UsedPrimaryIds.Remove(oldId);
                            }
                        }
                    }
                    if (schema.Hash32Column is { } modH32)
                    {
                        bool explicitH32 = fieldOffsets.Contains(modH32.Offset);
                        if (schema.Policy.Hash32 == Dat64Hash32Policy.None)
                        {
                            bool idWritten = schema.PrimaryIdColumn is { } uncfgIdCol && fieldOffsets.Contains(uncfgIdCol.Offset);
                            if (explicitH32 || idWritten)
                            {
                                throw new InvalidOperationException(
                                    $"No verified HASH32 policy registered for '{schema.Name}'; modifying identity or HASH32 on row {targetRow} in mod '{mod.ModId}' is not allowed.");
                            }
                        }
                        else if (schema.Policy.Hash32 == Dat64Hash32Policy.ForeignMtxTypeHash32)
                        {
                            bool typeChanged = schema.TryResolveColumn("Type", out var typeCol) && typeCol is not null &&
                                fieldOffsets.Contains(typeCol.Offset);
                            if (explicitH32)
                            {
                                deferredMtxAutoHashRows.Remove(targetRow);
                                if (TryResolveForeignMtxHash32(state, rowBytes, tableStates, registry, source, auxReadTables, out uint expectedMtxHash))
                                {
                                    uint actualH32 = BinaryPrimitives.ReadUInt32LittleEndian(rowBytes.AsSpan(modH32.Offset, 4));
                                    if (actualH32 != expectedMtxHash)
                                    {
                                        throw new InvalidOperationException(
                                            $"{schema.Name}.HASH32 (0x{actualH32:X8}) does not match referenced MtxTypes.HASH32 (0x{expectedMtxHash:X8}) while modifying row {targetRow} in mod '{mod.ModId}'.");
                                    }
                                }
                            }
                            else if (typeChanged)
                            {
                                if (TryResolveForeignMtxHash32(state, rowBytes, tableStates, registry, source, auxReadTables, out uint resolvedMtxHash))
                                {
                                    Dat64TablePatcher.WriteUInt32(rowBytes, modH32.Offset, resolvedMtxHash);
                                    fieldOffsets.Add(modH32.Offset);
                                    deferredMtxAutoHashRows.Remove(targetRow);
                                }
                                else if (typeCol is not null &&
                                         tableStates.TryGetValue("MtxTypes", out var mtxTargetState) &&
                                         BinaryPrimitives.ReadUInt64LittleEndian(rowBytes.AsSpan(typeCol.Offset, 8)) is ulong targetTypeIdx &&
                                         targetTypeIdx >= (ulong)mtxTargetState.Patcher.RowCount &&
                                         targetTypeIdx < (ulong)mtxTargetState.NextReservedRowIndex)
                                {
                                    // Forward reference to an appended MtxTypes row: resolve HASH32 once MtxTypes appends materialize in Pass 2c.
                                    deferredMtxAutoHashRows.Add(targetRow);
                                }
                                else
                                {
                                    uint recomputed = ComputeAutoHash32(state, rowBytes, ctx, tableStates, registry, source, auxReadTables);
                                    Dat64TablePatcher.WriteUInt32(rowBytes, modH32.Offset, recomputed);
                                    fieldOffsets.Add(modH32.Offset);
                                }
                            }
                        }
                        else if (explicitH32 && schema.Name.Equals("BaseItemTypes", StringComparison.OrdinalIgnoreCase))
                        {
                            // The client resolves item bases by Murmur(Id); reject mismatched explicit HASH32 on modify as well as append.
                            string srcName = schema.Policy.Hash32SourceColumn ?? schema.PrimaryIdColumn?.Name ?? "Id";
                            uint expected = ComputeStringHash(schema.Policy.Hash32, ReadHashSource(state, rowBytes, srcName));
                            uint actualH32 = BinaryPrimitives.ReadUInt32LittleEndian(rowBytes.AsSpan(modH32.Offset, 4));
                            if (actualH32 != expected)
                            {
                                throw new InvalidOperationException(
                                    $"BaseItemTypes.HASH32 0x{actualH32:X8} on row {targetRow} in mod '{mod.ModId}' does not match Murmur(Id) 0x{expected:X8}; omit HASH32 to auto-compute it.");
                            }
                        }
                        else if (!explicitH32 &&
                            schema.Policy.Hash32 is Dat64Hash32Policy.Murmur2Utf8Seed0 or Dat64Hash32Policy.Murmur2Utf8SeedC58F1A7B)
                        {
                            string? srcName = schema.Policy.Hash32SourceColumn ?? schema.PrimaryIdColumn?.Name;
                            if (srcName is not null && schema.TryResolveColumn(srcName, out var srcCol) && srcCol is not null &&
                                fieldOffsets.Contains(srcCol.Offset))
                            {
                                uint recomputed = ComputeStringHash(schema.Policy.Hash32, ReadHashSource(state, rowBytes, srcName));
                                Dat64TablePatcher.WriteUInt32(rowBytes, modH32.Offset, recomputed);
                                fieldOffsets.Add(modH32.Offset);
                            }
                        }
                    }
                    if (schema.Hash16Column is { } modH16)
                    {
                        bool explicitH16 = fieldOffsets.Contains(modH16.Offset);
                        if (schema.Policy.Hash16 == Dat64Hash16Policy.None)
                        {
                            bool idWritten = schema.PrimaryIdColumn is { } uncfgIdCol && fieldOffsets.Contains(uncfgIdCol.Offset);
                            if (explicitH16 || idWritten)
                            {
                                throw new InvalidOperationException(
                                    $"No verified HASH16 policy registered for '{schema.Name}'; modifying identity or HASH16 on row {targetRow} in mod '{mod.ModId}' is not allowed.");
                            }
                        }
                        if (schema.Policy.Hash16 == Dat64Hash16Policy.FoldFromHash32 && schema.Hash32Column is { } foldH32)
                        {
                            bool h32Changed = fieldOffsets.Contains(foldH32.Offset);
                            uint currentH32 = BinaryPrimitives.ReadUInt32LittleEndian(rowBytes.AsSpan(foldH32.Offset, 4));
                            ushort folded = PoeHashing.FoldHash16(currentH32);
                            if (h32Changed && !explicitH16)
                            {
                                if (folded == 0)
                                {
                                    throw new InvalidOperationException(
                                        $"{schema.Name}.HASH16 folded from HASH32 0x{currentH32:X8} cannot be 0 when modifying row {targetRow} in mod '{mod.ModId}'.");
                                }
                                WriteHash16(modH16, rowBytes, folded);
                                fieldOffsets.Add(modH16.Offset);
                                explicitH16 = true;
                            }
                            else if (explicitH16 || h32Changed)
                            {
                                long actualH16 = ReadHash16(modH16, rowBytes);
                                if (actualH16 != folded)
                                {
                                    throw new InvalidOperationException(
                                        $"{schema.Name}.HASH16 ({actualH16}) must equal FoldHash16(HASH32=0x{currentH32:X8})={folded} when modifying row {targetRow} in mod '{mod.ModId}'.");
                                }
                            }
                        }
                        if (explicitH16)
                        {
                            long h16Val = ReadHash16(modH16, rowBytes);
                            if (h16Val <= 0 || h16Val > ushort.MaxValue)
                            {
                                throw new InvalidOperationException(
                                    $"{schema.Name}.HASH16 must be in 1..65535 when modifying row {targetRow} in mod '{mod.ModId}'.");
                            }
                        }
                    }
                    foreach (var (column, input, policy) in schema.Policy.AdditionalHashes)
                    {
                        if (schema.TryResolveColumn(column, out var hCol) && hCol is not null &&
                            !fieldOffsets.Contains(hCol.Offset) &&
                            schema.TryResolveColumn(input, out var srcCol) && srcCol is not null &&
                            fieldOffsets.Contains(srcCol.Offset))
                        {
                            uint hash = ComputeStringHash(policy, ReadHashSource(state, rowBytes, input));
                            Dat64TablePatcher.WriteUInt32(rowBytes, hCol.Offset, hash);
                            fieldOffsets.Add(hCol.Offset);
                        }
                    }

                    var localizedOverrides = ValidateLocalizedFieldsOrThrow(
                        schema, modEntry.LocalizedFields, mod.ModId, ctx);

                    if (modEntry.ProjectileVariantIndex is int index)
                        AlignProjectileVariant(state, rowBytes, index, mod.ModId);
                    fieldOffsets.UnionWith(opOffsets);
                    ApplySkillRules(state, rowBytes, fieldOffsets, lookupContext, mod.ModId, ctx, append: false);
                    var columns = schema.Columns.Where(c => fieldOffsets.Contains(c.Offset))
                        .Select(c => c.Name).ToArray();
                    if (columns.Length > 0)
                    {
                        state.Patcher.UpdateRow(targetRow, rowBytes);
                        state.ModifiedRows.Add(targetRow);
                        state.Edits.Add(new(mod.ModId, targetRow, modEntry.Id, columns));
                    }
                    if (localizedOverrides.Count > 0)
                    {
                        state.RecordLocalizedOverrides(targetRow, localizedOverrides);
                    }
                    if (schema.Name.Equals("WorldAreas", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!modifiedAreaOffsets.TryGetValue(targetRow, out var modified))
                        {
                            modifiedAreaOffsets[targetRow] = modified = [];
                        }

                        modified.UnionWith(fieldOffsets);
                    }
                }
            }
        }

        foreach (var state in tableStates.Values)
        {
            state.IndexOccupiedHashes();
        }

        // 7. Pass 2c — Apply append entries in exact reserved order, deep-copying variable slices & auto-allocating hashes.
        // MtxTypes first: an appended MtxTypeGameSpecific row (or deferred modify) copies HASH32 from its MtxTypes row, which must exist by then.
        var areaRows = new List<AreaRow>();
        var ascendancyNodes = new AscendancyNodeTally(orderedMods);
        bool resolvedDeferredMtx = false;
        foreach (var (mod, state, entry, reservedRowIndex) in stagedAppends
                     .OrderBy(a => a.State.Schema.Name.Equals("MtxTypes", StringComparison.OrdinalIgnoreCase) ? 0 : 1))
        {
            if (!resolvedDeferredMtx && !state.Schema.Name.Equals("MtxTypes", StringComparison.OrdinalIgnoreCase))
            {
                ResolveDeferredMtxGameSpecificModifies(tableStates, registry, source, auxReadTables, deferredMtxAutoHashRows);
                resolvedDeferredMtx = true;
            }
            byte[] rowBytes;
            bool isArea = state.Schema.Name.Equals("WorldAreas", StringComparison.OrdinalIgnoreCase);
            string copyOf = string.Empty;
            int? areaTemplateRow = null;
            int? stockTemplateRow = null;
            if (entry.CloneFromRow.HasValue || !string.IsNullOrWhiteSpace(entry.CloneFromId))
            {
                int templateRow = ResolveExistingStockRow(
                    state,
                    entry.CloneFromRow,
                    entry.CloneFromId,
                    mod.ModId,
                    source,
                    registry,
                    tableStates,
                    auxReadTables);
                stockTemplateRow = templateRow;
                if (state.Schema.Name.Equals("MapConnections", StringComparison.OrdinalIgnoreCase) &&
                    state.Schema.VariableSectionColumns.Any(col =>
                        col.IsOpaqueArray && state.StockTable.ReadUInt64(templateRow, col.Offset) != 0))
                {
                    throw new InvalidOperationException(
                        $"Cannot clone MapConnections row {templateRow} for '{DiagnosticValue(entry.Key)}' in mod '{DiagnosticValue(mod.ModId)}': its opaque array is populated.");
                }

                if (IsNodeTable(state.Schema.Name))
                {
                    ValidateNodeStockPointers(state, templateRow);
                    RecordInheritedNodeColumns(state, reservedRowIndex, templateRow, entry.Fields);
                }

                if (isArea)
                {
                    try
                    {
                        copyOf = state.StockTable.ReadIdentityString(templateRow, state.Schema.PrimaryIdColumn!.Offset);
                    }
                    catch (System.Text.DecoderFallbackException ex)
                    {
                        throw new InvalidDataException($"WorldAreas stock row {templateRow} has an invalid UTF-16 Id.", ex);
                    }
                    if (!AreaRowsDigest.IsValidId(copyOf))
                    {
                        throw new InvalidDataException(
                            $"WorldAreas stock row {templateRow} Id cannot be used as copyOf: it contains control characters or unpaired UTF-16 surrogates.");
                    }
                    areaTemplateRow = templateRow;
                }
                rowBytes = state.Patcher.CloneRowDeep(templateRow, state.Schema);
            }
            else
            {
                rowBytes = state.Patcher.CreateBlankRow(state.Schema);
            }

            string ctx = $"append '{entry.Key}'";
            var localizedOverrides = ValidateLocalizedFieldsOrThrow(
                state.Schema, entry.LocalizedFields, mod.ModId, ctx);
            HashSet<int> explicitlyWrittenOffsets = ApplyFields(
                state,
                rowBytes,
                entry.Fields,
                mod.ModId,
                entryContext: ctx,
                reservedSymbols,
                lookupContext,
                forbidStatsId: false);

            HashSet<int> arrayOpOffsets = ApplyExplicitArrayOps(
                state,
                rowBytes,
                entry.ArrayOps,
                mod.ModId,
                entryContext: ctx,
                reservedSymbols,
                lookupContext,
                forbidStatsId: false);
            if (IsNodeTable(state.Schema.Name))
            {
                CheckNodeColumnOverlap(state.Schema.Name, explicitlyWrittenOffsets, arrayOpOffsets, mod.ModId, ctx);
            }
            explicitlyWrittenOffsets.UnionWith(arrayOpOffsets);
            ApplyAscendancyRules(state, rowBytes, explicitlyWrittenOffsets, mod.ModId, entry.Key.Trim());
            ApplyAscendancyArtRules(state, rowBytes, explicitlyWrittenOffsets, mod.ModId, entry.Key.Trim());
            if (AscendancyNodeAppendRules.IsPassiveSkillsTable(state.Schema.Name) && ascendancyNodeMods.Contains(mod.ModId))
            {
                ApplyAscendancyNodeRules(state, rowBytes, explicitlyWrittenOffsets, mod, entry, reservedSymbols, ascendancyNodes);
            }

            ApplySkillRules(state, rowBytes, explicitlyWrittenOffsets, lookupContext, mod.ModId, ctx, append: true);
            ValidateMapConnection(state, rowBytes, explicitlyWrittenOffsets, stockTemplateRow, mod.ModId, ctx, lookupContext);

            if (state.PassiveGraphIdColumn is { } graphId)
            {
                ushort id = BinaryPrimitives.ReadUInt16LittleEndian(rowBytes.AsSpan(graphId.Offset, sizeof(ushort)));
                if (!explicitlyWrittenOffsets.Contains(graphId.Offset) || id == 0 || !state.UsedPassiveGraphIds.Add(id))
                {
                    throw new InvalidOperationException(
                        $"PassiveSkills.PassiveSkillGraphId must be an explicit, unused nonzero ID for {DiagnosticValue(ctx)} in mod '{DiagnosticValue(mod.ModId)}'.");
                }
            }

            // Auto-compute HASH32 when present and not explicitly provided.
            uint? computedHash32 = null;
            if (state.Schema.Hash32Column is { } h32Col)
            {
                uint hash32;
                if (explicitlyWrittenOffsets.Contains(h32Col.Offset))
                {
                    hash32 = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(rowBytes.AsSpan(h32Col.Offset, 4));
                    if (state.Schema.Policy.Hash32 == Dat64Hash32Policy.ForeignMtxTypeHash32 &&
                        TryResolveForeignMtxHash32(state, rowBytes, tableStates, registry, source, auxReadTables, out uint expectedMtxHash) &&
                        hash32 != expectedMtxHash)
                    {
                        throw new InvalidOperationException(
                            $"{state.Schema.Name}.HASH32 (0x{hash32:X8}) does not match referenced MtxTypes.HASH32 (0x{expectedMtxHash:X8}) while appending '{entry.Key}' for mod '{mod.ModId}'.");
                    }

                    // The client resolves item bases by Murmur(Id); any other BaseItemTypes HASH32 makes the item invisible.
                    if (state.Schema.Name.Equals("BaseItemTypes", StringComparison.OrdinalIgnoreCase))
                    {
                        uint expected = ComputeAutoHash32(state, rowBytes, entry.Key, tableStates, registry, source, auxReadTables);
                        if (hash32 != expected)
                        {
                            throw new InvalidOperationException(
                                $"BaseItemTypes.HASH32 0x{hash32:X8} for '{entry.Key}' in mod '{mod.ModId}' does not match Murmur(Id) 0x{expected:X8}; omit HASH32 to auto-compute it.");
                        }
                    }
                }
                else
                {
                    hash32 = ComputeAutoHash32(state, rowBytes, entry.Key, tableStates, registry, source, auxReadTables);
                    Dat64TablePatcher.WriteUInt32(rowBytes, h32Col.Offset, hash32);
                }

                if (state.Schema.Policy.IsUniqueHash32 && !state.UsedHash32s.Add(hash32))
                {
                    throw new InvalidOperationException(
                        $"{state.Schema.Name}.HASH32 collision (0x{hash32:X8}) while appending '{entry.Key}' for mod '{mod.ModId}'.");
                }

                computedHash32 = hash32;
            }

            foreach (var (column, input, policy) in state.Schema.Policy.AdditionalHashes)
            {
                if (state.Schema.TryResolveColumn(column, out var col) && col is not null && !explicitlyWrittenOffsets.Contains(col.Offset))
                {
                    uint hash = ComputeStringHash(policy, ReadHashSource(state, rowBytes, input));
                    Dat64TablePatcher.WriteUInt32(rowBytes, col.Offset, hash);
                }
            }

            // Auto-allocate collision-free non-zero HASH16 when present.
            ushort? computedHash16 = null;
            if (state.Schema.Hash16Column is { } h16Col)
            {
                ushort hash16;
                if (state.Schema.Name == "ActionTypes")
                {
                    string actionId = ReadHashSource(state, rowBytes, "Id");
                    if (!mod.ActionAliases.Any(alias => alias.NewActionId == actionId))
                        throw new InvalidOperationException($"ActionTypes.Id '{actionId}' requires a matching actionAliases declaration.");
                    hash16 = PoeHashing.Hash16ActionFold(actionId);
                    if (hash16 == 0 || !state.UsedHash16s.Add(hash16))
                        throw new InvalidOperationException($"ActionTypes.HASH16 collision for '{entry.Key}' in '{mod.ModId}'.");
                    Dat64TablePatcher.WriteUInt16(rowBytes, h16Col.Offset, hash16);
                }
                else if (explicitlyWrittenOffsets.Contains(h16Col.Offset))
                {
                    long packedHash = ReadHash16(h16Col, rowBytes);
                    if (packedHash == 0)
                    {
                        throw new InvalidOperationException(
                            $"{state.Schema.Name}.HASH16 cannot be 0 for '{entry.Key}' in mod '{mod.ModId}'.");
                    }
                    if (packedHash is < 0 or > ushort.MaxValue)
                    {
                        throw new InvalidOperationException(
                            $"{state.Schema.Name}.HASH16 must be in 1..65535 for '{entry.Key}' in mod '{mod.ModId}'.");
                    }

                    hash16 = (ushort)packedHash;
                    if (state.Schema.Policy.Hash16 == Dat64Hash16Policy.FoldFromHash32 && computedHash32.HasValue)
                    {
                        ushort expectedFold = PoeHashing.FoldHash16(computedHash32.Value);
                        if (hash16 != expectedFold)
                        {
                            throw new InvalidOperationException(
                                $"{state.Schema.Name}.HASH16 ({hash16}) must equal FoldHash16(HASH32=0x{computedHash32.Value:X8})={expectedFold} for '{entry.Key}' in mod '{mod.ModId}'.");
                        }
                    }

                    if (state.Schema.Policy.IsUniqueHash16 && !state.UsedHash16s.Add(hash16))
                    {
                        throw new InvalidOperationException(
                            $"{state.Schema.Name}.HASH16 collision (0x{hash16:X4}) for '{entry.Key}' in mod '{mod.ModId}'.");
                    }
                }
                else
                {
                    string seed = state.Schema.Policy.Hash16SourceColumn is { } h16Src
                        ? ReadHashSource(state, rowBytes, h16Src)
                        : ReadPrimaryStringOrFallback(state, rowBytes, $"{state.Schema.Name}:{entry.Key}");
                    hash16 = state.Schema.Policy.Hash16 switch
                    {
                        Dat64Hash16Policy.FoldMurmur2SeedC58F1A7BUnique =>
                            AllocateUniqueHash16(PoeHashing.Hash16Content(seed), state.UsedHash16s, state.Schema.Name),
                        Dat64Hash16Policy.FoldMurmur2SeedC58F1A7BNonUnique =>
                            PoeHashing.Hash16Content(seed),
                        Dat64Hash16Policy.ActionHash16FoldUnique =>
                            AllocateUniqueHash16(PoeHashing.Hash16ActionFold(seed), state.UsedHash16s, state.Schema.Name),
                        Dat64Hash16Policy.FoldFromHash32 when computedHash32.HasValue => PoeHashing.FoldHash16(computedHash32.Value),
                        _ => throw new InvalidOperationException($"No verified HASH16 policy or source for '{state.Schema.Name}'."),
                    };
                    if (state.Schema.Policy.Hash16 == Dat64Hash16Policy.FoldFromHash32 &&
                        (hash16 == 0 || !state.UsedHash16s.Add(hash16)))
                    {
                        throw new InvalidOperationException($"{state.Schema.Name}.HASH16 collision or zero after folding HASH32 for '{entry.Key}'.");
                    }
                    WriteHash16(h16Col, rowBytes, hash16);
                }

                computedHash16 = hash16;
            }

            // Enforce unique MtxTypes.__col18 (offset 137) on MtxTypes appends.
            if (state.Schema.Name.Equals("MtxTypes", StringComparison.OrdinalIgnoreCase) &&
                rowBytes.Length >= Dat64SchemaRegistry.MtxTypesShortIdOffset + 8)
            {
                ulong shortIdOff = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(
                    rowBytes.AsSpan(Dat64SchemaRegistry.MtxTypesShortIdOffset, 8));
                string shortId = ReadStringFromPatcherSnapshot(state.Patcher, shortIdOff);
                if (!string.IsNullOrEmpty(shortId) && !state.UsedMtxShortIds.Add(shortId))
                {
                    throw new InvalidOperationException(
                        $"MtxTypes.__col18 ('{shortId}') collides with an existing row while appending '{entry.Key}' for mod '{mod.ModId}'. " +
                        "Provide a unique '__col18' string when appending to MtxTypes.");
                }
            }

            // Enforce primary unique column constraints (e.g. BaseItemTypes.Id, CurrencyItems.BaseItemTypesKey, ModType.Name).
            EnforceUniqueColumnsOnAppend(state, rowBytes, mod.ModId, entry.Key);

            string areaId = string.Empty;
            if (isArea)
            {
                areaId = ReadPrimaryStringOrFallback(state, rowBytes, string.Empty);
                if (!AreaRowsDigest.IsValidId(areaId))
                {
                    throw new InvalidDataException(
                        $"WorldAreas row appended as '{entry.Key}' in mod '{mod.ModId}' has an Id with control characters or unpaired UTF-16 surrogates.");
                }
            }

            int actualRowIndex = state.Patcher.AppendRow(rowBytes);
            if (actualRowIndex != reservedRowIndex)
            {
                throw new InvalidOperationException(
                    $"Internal row-reservation mismatch on '{state.Schema.Name}' for '{entry.Key}': reserved {reservedRowIndex}, appended {actualRowIndex}.");
            }
            if (localizedOverrides.Count > 0)
            {
                state.RecordLocalizedOverrides(actualRowIndex, localizedOverrides);
            }

            string? clonedStockId = null;
            if (state.Schema.Name.Equals("BaseItemTypes", StringComparison.OrdinalIgnoreCase) &&
                stockTemplateRow is int tmplRow && tmplRow >= 0 && tmplRow < state.StockTable.RowCount &&
                state.Schema.PrimaryIdColumn is { } baseIdCol)
            {
                clonedStockId = state.StockTable.ReadString(tmplRow, baseIdCol.Offset);
                if (string.IsNullOrEmpty(clonedStockId)) clonedStockId = null;
            }

            state.RowMapEntries[entry.Key.Trim()] = new ContentRowMapEntry
            {
                ModId = mod.ModId,
                RowIndex = actualRowIndex,
                Hash32 = computedHash32,
                Hash16 = computedHash16,
                StockId = clonedStockId,
            };

            if (isArea)
            {
                if (areaTemplateRow is int template && modifiedAreaOffsets.TryGetValue(template, out var inherited))
                {
                    explicitlyWrittenOffsets.UnionWith(inherited);
                }

                areaRows.Add(new AreaRow(
                    actualRowIndex,
                    areaId,
                    computedHash16 ?? 0,
                    copyOf,
                    AreaOverrideTexts(state, rowBytes, explicitlyWrittenOffsets)));
            }
        }

        if (!resolvedDeferredMtx)
        {
            ResolveDeferredMtxGameSpecificModifies(tableStates, registry, source, auxReadTables, deferredMtxAutoHashRows);
        }
        ascendancyNodes.VerifyStartingNodes();
        ValidateFinalMtxTypeCoherence(tableStates, registry, source, auxReadTables);

        // 8. Finalize, round-trip verify, and run schema-wide zero-aliasing verification on every merged table.
        var mergedTableBytes = new SortedDictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var rowMapTables = new SortedDictionary<string, ContentTableRowMap>(StringComparer.Ordinal);
        var generatedOverlays = new SortedDictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        string? effectivePrimaryLocale = ResolveEffectivePrimaryLocale(
            source, registry, tableStates, auxReadTables, options);
        var warnings = new List<string>();
        var finalCompanionTables = new Dictionary<string, Dat64Table>(StringComparer.OrdinalIgnoreCase);
        using var gameplay = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var cosmetic = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        bool hasGameplay = false;
        bool hasCosmetic = false;

        foreach (string tableName in touchedTableNames.OrderBy(n => n, StringComparer.Ordinal))
        {
            TableMergeState state = tableStates[tableName];
            Dat64Table finalTable = state.Patcher.BuildAndVerify();

            if (state.Schema.Name.Equals("Stats", StringComparison.OrdinalIgnoreCase) &&
                finalTable.RowCount != state.StockTable.RowCount)
            {
                throw new InvalidOperationException(
                    $"Closed table invariant violation: Stats.datc64 row count changed from {state.StockTable.RowCount} to {finalTable.RowCount}.");
            }

            if (finalTable.RowCount > state.Schema.Policy.MaxTotalRows)
            {
                throw new InvalidOperationException(
                    $"Table '{state.Schema.Name}' row count ({finalTable.RowCount}) exceeds {state.Schema.Policy.RowIndexWidth} ceiling ({state.Schema.Policy.MaxTotalRows}).");
            }

            if (IsBaseItemTypeCompanionTable(state.Schema.Name))
            {
                finalCompanionTables[state.Schema.Name] = finalTable;
            }

            if (IsNodeTable(state.Schema.Name))
            {
                VerifyNodeReferences(state, finalTable, lookupContext);
            }
            ValidateMergedRows(state, finalTable);
            VerifyNoPointerArrayAliasing(state.Schema, finalTable, state.StockTable.RowCount, state.ModifiedRows);

            var sortedEntries = new SortedDictionary<string, ContentRowMapEntry>(
                state.RowMapEntries, StringComparer.Ordinal);
            // Hash canonical base fields BEFORE optional primary-table localization so GameplayDigest never drifts.
            AddContentDigests(state, finalTable, sortedEntries, gameplay, cosmetic, ref hasGameplay, ref hasCosmetic);
            SynchronizeSiblings(source, state, finalTable, generatedOverlays, warnings, options);

            Dat64Table emittedTable = effectivePrimaryLocale is not null
                ? ApplyPrimaryTableLocalization(state, finalTable, effectivePrimaryLocale)
                : finalTable;
            byte[] serialized = emittedTable.Serialize();
            string sha256 = Convert.ToHexStringLower(SHA256.HashData(serialized));
            mergedTableBytes[state.Schema.Name] = serialized;

            rowMapTables[state.Schema.Name] = new ContentTableRowMap
            {
                StockRowCount = state.StockTable.RowCount,
                MergedRowCount = emittedTable.RowCount,
                TableSha256 = sha256,
                Entries = sortedEntries,
                RelativePath = $"Data/{state.Schema.Name}.datc64",
                // Always emit [] (never null) so servers distinguish zero stock edits from legacy maps.
                ModifiedRows = state.Edits.ToArray(),
            };
        }

        // 9. Build Route A UTF-16LE (with BOM + CRLF) StatDescriptions overlay files.
        foreach (var (virtualPath, blocks) in statDescriptionBlocksByPath)
        {
            byte[] overlayBytes = BuildMultiStatDescriptionsOverlayBytes(blocks);
            generatedOverlays[virtualPath] = overlayBytes;
        }
        if (orderedMods.Any(m => m.StatFilterOverrides.Count > 0))
        {
            var stock = source.ReadStockAsset(Text.StatDescriptionsMerger.FilterPath)
                ?? throw new FileNotFoundException($"Missing stock {Text.StatDescriptionsMerger.FilterPath}. Refusing to replace it with a partial filter.");
            foreach (var (path, data) in Text.StatDescriptionsMerger.Merge(stock, orderedMods,
                (mod, stat) => ResolveStatDescriptionStatId(stat, mod, "statFilterOverrides", reservedSymbols)))
            {
                if (!generatedOverlays.TryAdd(path, data)) throw new InvalidOperationException($"Duplicate stat overlay '{path}'.");
            }
        }
        if (options?.AdditionalOverlays is { } extra)
        {
            foreach (var (path, bytes) in extra)
            {
                string safe = Text.TextAssetPatcher.ValidateAndNormalizeSafeVirtualPath(path);
                if (safe.EndsWith(".datc64", StringComparison.OrdinalIgnoreCase) ||
                    safe.EndsWith(".datcl64", StringComparison.OrdinalIgnoreCase) ||
                    safe.Equals("content-row-map.json", StringComparison.OrdinalIgnoreCase) ||
                    safe.Equals(OfflineNodeMarker, StringComparison.OrdinalIgnoreCase) || !generatedOverlays.TryAdd(safe, bytes))
                {
                    throw new InvalidOperationException($"Reserved or duplicate overlay path '{path}'.");
                }
            }
        }
        var overlayEntries = new List<GeneratedOverlayEntry>(generatedOverlays.Count);
        foreach (var (virtualPath, overlayBytes) in generatedOverlays)
        {
            overlayEntries.Add(new GeneratedOverlayEntry
            {
                VirtualPath = virtualPath,
                Sha256 = Convert.ToHexStringLower(SHA256.HashData(overlayBytes)),
            });
        }

        // 10. Compute deterministic overall SHA-256 handshake digest.
        string digest = ComputeHandshakeDigest(rowMapTables, overlayEntries);
        foreach (var overlay in overlayEntries)
        {
            bool isCosmetic = Dat64TableClassification.IsCosmeticOnlyOverlay(overlay.VirtualPath);
            var destination = isCosmetic ? cosmetic : gameplay;
            destination.AppendData(JsonSerializer.SerializeToUtf8Bytes(overlay));
            if (isCosmetic) hasCosmetic = true;
            else hasGameplay = true;
        }
        WarnMissingBaseItemTypeCompanions(
            tableStates, finalCompanionTables, source, registry, auxReadTables, warnings);

        string? areaDigest = AreaRowsDigest.Compute(areaRows);
        var rowMap = new ContentRowMap
        {
            ClientBuild = "3.29.3d",
            Digest = digest,
            SchemaFingerprint = registry.ComputeFingerprint(),
            GameplayDigest = hasGameplay ? Convert.ToHexStringLower(gameplay.GetHashAndReset()) : null,
            CosmeticDigest = hasCosmetic ? Convert.ToHexStringLower(cosmetic.GetHashAndReset()) : null,
            Mods = orderedMods.Select(m => m.ModId)
                .Union((options?.OverlayMods ?? []).Order(StringComparer.Ordinal), StringComparer.OrdinalIgnoreCase).ToList(),
            Tables = rowMapTables,
            GeneratedOverlays = overlayEntries,
            AreaRowsDigest = areaDigest,
            AreaTableBinding = areaDigest is null ? null : Convert.ToHexStringLower(
                SHA256.HashData(Encoding.ASCII.GetBytes($"{areaDigest}\n{rowMapTables["WorldAreas"].TableSha256}"))),
        };
        string rowMapJson = rowMap.ToJson();

        bool offlineNodeOutput = mergedTableBytes.Keys.Any(IsOfflineNodeTable);

        // 11. Emit the requested directory layout.
        if (!string.IsNullOrWhiteSpace(outputDirectory))
        {
            PublishMergeOutput(outputDirectory, offlineNodeOutput, mergedTableBytes, generatedOverlays, rowMapJson);
        }

        return new DatPatchMergeResult(mergedTableBytes, generatedOverlays, rowMap, rowMapJson) { Warnings = warnings };

        // A node table reaches the runtime cache only when every patch to it adds Atlas ascendancy nodes (DAT038).
        bool IsOfflineNodeTable(string tableName) =>
            IsNodeTable(tableName) && (!runtimeNodeTables.Contains(tableName) || offlineNodeTables.Contains(tableName));
    }

    /// <summary>
    /// Generates UTF-16LE (with BOM <c>FF FE</c> and <c>CRLF</c> line endings) PoE 3.29 <c>Metadata/StatDescriptions/*.txt</c>
    /// overlay bytes mapping single-stat display templates onto stock dead-slot <c>Stats[row].Id</c> identifiers.
    /// </summary>
    public static byte[] BuildStatDescriptionsOverlayBytes(
        IReadOnlyList<(string StockId, DeadStatDescriptionSpec Spec)> blocks)
    {
        ArgumentNullException.ThrowIfNull(blocks);
        var multi = new List<(IReadOnlyList<string> StatIds, DeadStatDescriptionSpec Spec)>(blocks.Count);
        foreach (var (stockId, spec) in blocks)
        {
            multi.Add(([stockId], spec));
        }

        return BuildMultiStatDescriptionsOverlayBytes(multi);
    }

    /// <summary>
    /// Generates UTF-16LE (with BOM <c>FF FE</c> and <c>CRLF</c> line endings) PoE 3.29 <c>Metadata/StatDescriptions/*.txt</c>
    /// overlay bytes supporting both single-stat (<c>\t1 &lt;stat&gt;</c>) and multi-stat (<c>\t2 &lt;stat1&gt; &lt;stat2&gt;</c>)
    /// min/max range templates.
    /// </summary>
    public static byte[] BuildMultiStatDescriptionsOverlayBytes(
        IReadOnlyList<(IReadOnlyList<string> StatIds, DeadStatDescriptionSpec Spec)> blocks)
    {
        ArgumentNullException.ThrowIfNull(blocks);

        var sb = new StringBuilder();
        for (int b = 0; b < blocks.Count; b++)
        {
            var (statIds, spec) = blocks[b];
            if (statIds.Count == 0)
            {
                continue;
            }

            IReadOnlyList<DeadStatDescriptionVariant> variants = ResolveDescriptionVariants(spec, statIds.Count);
            if (variants.Count == 0)
            {
                continue;
            }

            if (sb.Length > 0)
            {
                sb.Append("\r\n");
            }

            sb.Append("description\r\n");
            sb.Append('\t').Append(statIds.Count.ToString(CultureInfo.InvariantCulture));
            foreach (string statId in statIds)
            {
                sb.Append(' ').Append(statId);
            }

            sb.Append("\r\n");
            Text.StatDescriptionsMerger.AppendVariants(sb, variants, statIds.Count);
            Text.StatDescriptionsMerger.AppendLanguages(sb, spec, statIds.Count);
        }

        byte[] payload = Encoding.Unicode.GetBytes(sb.ToString());
        byte[] withBom = new byte[2 + payload.Length];
        withBom[0] = 0xFF;
        withBom[1] = 0xFE;
        Buffer.BlockCopy(payload, 0, withBom, 2, payload.Length);
        return withBom;
    }

    private static string BuildDefaultCondition(int statCount) =>
        statCount <= 1 ? "#" : string.Join(' ', Enumerable.Repeat("#", statCount));

    private static void AddStatDescriptionBlock(
        SortedDictionary<string, List<(IReadOnlyList<string> StatIds, DeadStatDescriptionSpec Spec)>> blocksByPath,
        string virtualPath,
        IReadOnlyList<string> statIds,
        DeadStatDescriptionSpec spec)
    {
        if (!blocksByPath.TryGetValue(virtualPath, out var list))
        {
            list = [];
            blocksByPath[virtualPath] = list;
        }

        list.Add((statIds, spec));
    }

    private static string ResolveStatDescriptionStatId(
        string rawStat,
        string modId,
        string context,
        Dictionary<(string Table, string Key), ReservedRow> reservedSymbols)
    {
        if (string.IsNullOrWhiteSpace(rawStat))
        {
            throw new InvalidOperationException($"Empty stat reference in mod '{modId}' ({context}).");
        }

        string trimmed = rawStat.Trim();
        if (trimmed.StartsWith(RefPrefix, StringComparison.OrdinalIgnoreCase))
        {
            if (!TryResolveSymbolicRef(trimmed, modId, context, reservedSymbols, out ReservedRow resolved))
            {
                throw new InvalidOperationException($"Failed to resolve stat reference '{trimmed}' in mod '{modId}' ({context}).");
            }

            if (!resolved.Table.Equals("Stats", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(resolved.StockId))
            {
                throw new InvalidOperationException(
                    $"StatDescriptions reference '{trimmed}' in mod '{modId}' ({context}) must target an allocated 'Stats' dead slot.");
            }

            return resolved.StockId;
        }

        return trimmed;
    }

    /// <summary>
    /// Verifies that no appended or modified row overlaps a non-empty variable-section range on any
    /// <c>foreignrow[]</c> or <c>row[]</c> column with any other row in the table (preventing PoE 3.29's
    /// in-place pointer resolution crash at <c>Game.patched.exe + 0x129838</c>), and that no appended row shares
    /// any other array (<c>string[]</c>, <c>i32[]</c>, ...) with another row (a shared <c>WorldAreas.LoadingScreens</c>
    /// crashes 3.29.3d on area entry).
    /// </summary>
    public static void VerifyNoPointerArrayAliasing(
        Dat64TableSchema schema,
        Dat64Table table,
        int stockRowCount,
        IReadOnlySet<int>? modifiedRows = null)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(table);

        Dat64TablePatcher.VerifyNoPointerArrayAliasing(schema, table, stockRowCount, modifiedRows);
    }

    private static List<DatPatchDocument> SortModsDeterministically(IReadOnlyList<DatPatchDocument> patches)
    {
        var byId = new Dictionary<string, DatPatchDocument>(StringComparer.OrdinalIgnoreCase);
        foreach (DatPatchDocument patch in patches)
        {
            ArgumentNullException.ThrowIfNull(patch);
            if (string.IsNullOrWhiteSpace(patch.ModId))
            {
                throw new InvalidOperationException("Every DatPatchDocument must declare a non-empty ModId.");
            }

            if (!byId.TryAdd(patch.ModId, patch))
            {
                throw new InvalidOperationException($"Duplicate DatPatchDocument ModId '{patch.ModId}'.");
            }
        }

        var inDegree = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var dependents = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (string id in byId.Keys)
        {
            inDegree[id] = 0;
            dependents[id] = [];
        }

        foreach (DatPatchDocument mod in byId.Values)
        {
            var seenDeps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string dep in mod.Depends)
            {
                if (string.IsNullOrWhiteSpace(dep))
                {
                    continue;
                }

                if (dep.Equals(mod.ModId, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"Mod '{mod.ModId}' cannot depend on itself.");
                }

                if (byId.ContainsKey(dep) && seenDeps.Add(dep))
                {
                    dependents[dep].Add(mod.ModId);
                    inDegree[mod.ModId]++;
                }
            }
        }

        var ready = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, deg) in inDegree)
        {
            if (deg == 0)
            {
                ready.Add(id);
            }
        }

        var ordered = new List<DatPatchDocument>(byId.Count);
        while (ready.Count > 0)
        {
            string next = ready.Min!;
            ready.Remove(next);
            ordered.Add(byId[next]);

            foreach (string depMod in dependents[next])
            {
                inDegree[depMod]--;
                if (inDegree[depMod] == 0)
                {
                    ready.Add(depMod);
                }
            }
        }

        if (ordered.Count != byId.Count)
        {
            string remaining = string.Join(", ", inDegree.Where(kv => kv.Value > 0).Select(kv => kv.Key).OrderBy(k => k, StringComparer.OrdinalIgnoreCase));
            throw new InvalidOperationException($"Dependency cycle detected among .datpatch.json mods: [{remaining}].");
        }

        return ordered;
    }

    private static readonly string[] BaseItemTypeCompanionTables =
    [
        "ArmourTypes",
        "Flasks",
        "WeaponTypes",
        "ShieldTypes",
    ];

    private static bool IsBaseItemTypeCompanionTable(string tableName) =>
        BaseItemTypeCompanionTables.Contains(tableName, StringComparer.OrdinalIgnoreCase);

    private static void WarnMissingBaseItemTypeCompanions(
        Dictionary<string, TableMergeState> tableStates,
        Dictionary<string, Dat64Table> finalCompanionTables,
        IDat64Source source,
        Dat64SchemaRegistry registry,
        Dictionary<string, Dat64Table> auxReadTables,
        List<string> warnings)
    {
        if (!tableStates.TryGetValue("BaseItemTypes", out TableMergeState? baseState) ||
            baseState.RowMapEntries.Count == 0)
        {
            return;
        }

        // Pre-filter and sort cloned appends once so blank appends never read untouched companion tables.
        var candidates = new List<(string Key, ContentRowMapEntry Entry, string StockId, int TemplateRow)>();
        foreach ((string key, ContentRowMapEntry entry) in baseState.RowMapEntries)
        {
            if (entry.RowIndex < baseState.StockTable.RowCount ||
                entry.StockId is not { } stockId ||
                !baseState.StockRowByPrimaryId.TryGetValue(stockId, out int tmplRow) ||
                tmplRow < 0)
            {
                continue;
            }

            candidates.Add((key, entry, stockId, tmplRow));
        }

        if (candidates.Count == 0)
        {
            return;
        }

        candidates.Sort(static (a, b) => a.Entry.RowIndex.CompareTo(b.Entry.RowIndex));

        foreach (string companionName in BaseItemTypeCompanionTables)
        {
            if (!registry.TryGetTable(companionName, out Dat64TableSchema? companionSchema) ||
                companionSchema is null ||
                !companionSchema.TryResolveColumn("BaseItemTypesKey", out Dat64ColumnSchema? fkCol) ||
                fkCol is not { IsArray: false, Type: Dat64ColumnType.ForeignRow } ||
                fkCol.Offset + 8 > companionSchema.RowStride)
            {
                continue;
            }

            Dat64Table? stockTable;
            try
            {
                stockTable = TryGetReadOnlyStockTable(companionName, source, tableStates, auxReadTables);
            }
            catch (InvalidDataException ex)
            {
                warnings.Add(
                    $"Skipped missing-companion check for '{companionName}' because the stock table " +
                    $"could not be parsed: {ex.Message}");
                continue;
            }

            if (stockTable is null || stockTable.RowStride != companionSchema.RowStride)
            {
                continue;
            }

            var stockKeys = ReadForeignRowKeys(stockTable, fkCol.Offset);
            HashSet<ulong> mergedKeys = finalCompanionTables.TryGetValue(companionName, out Dat64Table? finalTable)
                ? ReadForeignRowKeys(finalTable, fkCol.Offset)
                : stockKeys;

            foreach (var (key, entry, stockId, tmplRow) in candidates)
            {
                if (stockKeys.Contains((ulong)tmplRow) && !mergedKeys.Contains((ulong)entry.RowIndex))
                {
                    warnings.Add(
                        $"Mod '{entry.ModId}' appended BaseItemTypes row '{key}' (row {entry.RowIndex}) " +
                        $"cloned from '{stockId}' (row {tmplRow}), which has a row in '{companionName}', " +
                        $"but no matching '{companionName}' row with BaseItemTypesKey={entry.RowIndex} was found. " +
                        "Game.exe may crash when this item spawns.");
                }
            }
        }
    }

    private static HashSet<ulong> ReadForeignRowKeys(Dat64Table table, int columnOffset)
    {
        var keys = new HashSet<ulong>(table.RowCount);
        for (int r = 0; r < table.RowCount; r++)
        {
            if (table.ReadForeignRow(r, columnOffset) is ulong refIdx)
            {
                keys.Add(refIdx);
            }
        }

        return keys;
    }

    private static void ValidateTableAppendable(Dat64TableSchema schema, string modId)
    {
        string tableName = schema.Name;
        if (!Dat64SchemaRegistry.CanAppend(schema))
        {
            throw new InvalidOperationException(
                $"Mod '{modId}' attempted to append to non-appendable table '{tableName}'. " +
                $"Only the {Dat64SchemaRegistry.AppendableRegistryTables.Count} allowlisted registry tables accept 'append' entries.");
        }
    }

    private static void LoadTableState(
        string tableName,
        IDat64Source source,
        Dat64SchemaRegistry registry,
        Dictionary<string, TableMergeState> states)
    {
        if (states.ContainsKey(tableName))
        {
            return;
        }

        Dat64TableSchema schema = registry.GetRequiredTable(tableName);
        if (!source.TryReadTable(schema.Name, out byte[] rawBytes))
        {
            throw new FileNotFoundException(
                $"Stock .datc64 table 'Data/{schema.Name}.datc64' was not found in the supplied stock source.",
                $"Data/{schema.Name}.datc64");
        }

        Dat64Table stock = Dat64Table.Parse(rawBytes);
        if (stock.RowStride != schema.RowStride)
        {
            throw new InvalidDataException(
                $"Stock '{schema.Name}.datc64' stride mismatch: schema expects {schema.RowStride} bytes, binary has {stock.RowStride} bytes.");
        }

        states[schema.Name] = new TableMergeState(schema, stock);
    }

    private static int ResolveExistingStockRow(
        TableMergeState state,
        int? rowIndex,
        string? primaryId,
        string modId,
        IDat64Source source,
        Dat64SchemaRegistry registry,
        Dictionary<string, TableMergeState> loadedStates,
        Dictionary<string, Dat64Table> auxReadTables)
    {
        if (rowIndex.HasValue && !string.IsNullOrWhiteSpace(primaryId))
        {
            throw new InvalidOperationException(
                $"Mod '{modId}' on table '{state.Schema.Name}' specified both rowIndex ({rowIndex.Value}) and id ('{primaryId}'); specify only one.");
        }

        if (rowIndex.HasValue)
        {
            int idx = rowIndex.Value;
            if (idx < 0 || idx >= state.StockTable.RowCount)
            {
                throw new InvalidOperationException(
                    $"Mod '{modId}' referenced stock row {idx} on '{state.Schema.Name}', which is out of range (stock rows: {state.StockTable.RowCount}).");
            }

            return idx;
        }

        if (string.IsNullOrWhiteSpace(primaryId))
        {
            throw new InvalidOperationException(
                $"Mod '{modId}' on table '{state.Schema.Name}' must specify either 'rowIndex' or 'id'.");
        }

        if (state.StockRowByPrimaryId.TryGetValue(primaryId, out int directRow))
        {
            return ResolveIndexedStockId(directRow, state.Schema.Name, primaryId, IsNodeTable(state.Schema.Name));
        }

        // Ergonomic fallback for join tables keyed by a unique foreignrow chain to a table with a string Id
        // (e.g. CurrencyItems -> BaseItemTypes, MtxTypeGameSpecific -> MtxTypes, ItemisedVisualEffect -> MtxTypeGameSpecific -> MtxTypes).
        int fkRow = TryResolveRowByForeignKeyChain(state.Schema, state.StockTable, primaryId, source, registry, loadedStates,
            auxReadTables, strict: IsNodeTable(state.Schema.Name));
        if (fkRow >= 0)
        {
            return fkRow;
        }

        throw new InvalidOperationException(
            $"Mod '{modId}' could not find stock row with id '{primaryId}' in '{state.Schema.Name}'.");
    }

    private static int TryResolveRowByForeignKeyChain(
        Dat64TableSchema schema,
        Dat64Table table,
        string primaryId,
        IDat64Source source,
        Dat64SchemaRegistry registry,
        Dictionary<string, TableMergeState> loadedStates,
        Dictionary<string, Dat64Table> auxReadTables,
        bool strict,
        int maxDepth = 2)
    {
        if (maxDepth <= 0)
        {
            return -1;
        }

        Dat64ColumnSchema? fkCol = schema.UniqueColumns.FirstOrDefault(c =>
            !c.IsArray && c.Type == Dat64ColumnType.ForeignRow && !string.IsNullOrWhiteSpace(c.ReferenceTable));

        // Support external schemas (e.g. upstream poe-dat-schema via --schema) where ItemisedVisualEffect.Mtx is not marked unique.
        if (fkCol is null &&
            schema.Name.Equals("ItemisedVisualEffect", StringComparison.OrdinalIgnoreCase) &&
            schema.TryResolveColumn("Mtx", out Dat64ColumnSchema? iveMtx) &&
            iveMtx is { IsArray: false, Type: Dat64ColumnType.ForeignRow } &&
            !string.IsNullOrWhiteSpace(iveMtx.ReferenceTable))
        {
            fkCol = iveMtx;
        }

        if (fkCol is null ||
            !registry.TryGetTable(fkCol.ReferenceTable!, out Dat64TableSchema? refSchema) ||
            refSchema is null)
        {
            return -1;
        }

        int refRow = -1;
        if (refSchema.PrimaryIdColumn is { } refIdCol)
        {
            if (!strict && loadedStates.TryGetValue(refSchema.Name, out TableMergeState? loadedRef))
            {
                refRow = loadedRef.StockRowByPrimaryId.TryGetValue(primaryId, out int cachedRow)
                    ? ResolveIndexedStockId(cachedRow, refSchema.Name, primaryId, strict: false)
                    : -1;
            }
            else if (TryGetReadOnlyStockTable(refSchema.Name, source, loadedStates, auxReadTables) is { } refTable)
            {
                for (int row = 0; row < refTable.RowCount; row++)
                {
                    if (!string.Equals(ReadStockId(refTable, row, refIdCol.Offset, strict), primaryId, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (refRow >= 0)
                    {
                        throw AmbiguousStockId(refSchema.Name, primaryId);
                    }

                    refRow = row;
                    if (!strict)
                    {
                        break;
                    }
                }
            }
        }
        else if (maxDepth > 1 && TryGetReadOnlyStockTable(refSchema.Name, source, loadedStates, auxReadTables) is { } refTable)
        {
            refRow = TryResolveRowByForeignKeyChain(
                refSchema, refTable, primaryId, source, registry, loadedStates, auxReadTables, strict, maxDepth - 1);
        }

        if (refRow < 0)
        {
            return -1;
        }

        for (int r = 0; r < table.RowCount; r++)
        {
            if (table.ReadForeignRow(r, fkCol.Offset) == (ulong)refRow)
            {
                return r;
            }
        }

        return -1;
    }

    private static Dat64Table? TryGetReadOnlyStockTable(
        string tableName,
        IDat64Source source,
        Dictionary<string, TableMergeState> loadedStates,
        Dictionary<string, Dat64Table> auxReadTables)
    {
        if (loadedStates.TryGetValue(tableName, out TableMergeState? state))
        {
            return state.StockTable;
        }

        if (auxReadTables.TryGetValue(tableName, out Dat64Table? cached))
        {
            return cached;
        }

        if (source.TryReadTable(tableName, out byte[] bytes))
        {
            Dat64Table parsed = Dat64Table.Parse(bytes);
            auxReadTables[tableName] = parsed;
            return parsed;
        }

        return null;
    }

    private static string[] ApplyDeadStatNonIdOverrides(
        TableMergeState statsState,
        Span<byte> rowBytes,
        string modId,
        DeadStatAllocationSpec spec,
        Dictionary<(string Table, string Key), ReservedRow> reservedSymbols,
        LookupResolutionContext lookupContext)
    {
        var writtenOffsets = new HashSet<int>();
        if (spec.IsPublic.HasValue && WriteNamedBool(statsState.Schema, rowBytes, "IsPublic", spec.IsPublic.Value) is int pubOff)
        {
            writtenOffsets.Add(pubOff);
        }

        if (spec.IsLocal.HasValue && WriteNamedBool(statsState.Schema, rowBytes, "IsLocal", spec.IsLocal.Value) is int locOff)
        {
            writtenOffsets.Add(locOff);
        }

        if (spec.IsWeaponLocal.HasValue && WriteNamedBool(statsState.Schema, rowBytes, "IsWeaponLocal", spec.IsWeaponLocal.Value) is int wpnOff)
        {
            writtenOffsets.Add(wpnOff);
        }

        if (spec.Semantics.HasValue)
        {
            if (statsState.Schema.TryResolveColumn("Semantics", out Dat64ColumnSchema? semCol) && semCol is not null)
            {
                Dat64TablePatcher.WriteEnumRow(rowBytes, semCol.Offset, unchecked((uint)spec.Semantics.Value));
                writtenOffsets.Add(semCol.Offset);
            }
        }

        if (spec.IsScalable.HasValue && WriteNamedBool(statsState.Schema, rowBytes, "IsScalable", spec.IsScalable.Value) is int sclOff)
        {
            writtenOffsets.Add(sclOff);
        }

        if (spec.Fields.Count > 0)
        {
            writtenOffsets.UnionWith(ApplyFields(
                statsState,
                rowBytes,
                spec.Fields,
                modId,
                entryContext: $"allocateDeadStat '{spec.Key}'",
                reservedSymbols,
                lookupContext,
                forbidStatsId: true));
        }

        return statsState.Schema.Columns
            .Where(c => writtenOffsets.Contains(c.Offset))
            .Select(c => c.Name)
            .ToArray();
    }

    private static int? WriteNamedBool(Dat64TableSchema schema, Span<byte> rowBytes, string colName, bool value)
    {
        if (schema.TryResolveColumn(colName, out Dat64ColumnSchema? col) && col is not null)
        {
            Dat64TablePatcher.WriteBool(rowBytes, col.Offset, value);
            return col.Offset;
        }

        return null;
    }

    // Read merged cells so aliases, row references, array operations and template edits all reflect
    // the final values. Variable-section offsets are allocator details and must never enter the digest.
    private static Dictionary<string, string> AreaOverrideTexts(
        TableMergeState state, ReadOnlySpan<byte> rowBytes, HashSet<int> writtenOffsets)
    {
        var texts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var col in state.Schema.Columns)
        {
            if (!writtenOffsets.Contains(col.Offset) || !AreaRowsDigest.IsOverride(col.Name))
            {
                continue;
            }

            ReadOnlySpan<byte> cell = rowBytes.Slice(col.Offset, col.Size);
            if (col.IsArray)
            {
                // All array types in the 3.29 WorldAreas schema. Opaque arrays can only be cleared.
                texts[col.Name] = col.Type switch
                {
                    Dat64ColumnType.String => JsonSerializer.Serialize(state.Patcher.ReadStringArrayFromRow(rowBytes, col.Offset)),
                    Dat64ColumnType.Row => JsonSerializer.Serialize(state.Patcher.ReadRowArrayFromRow(rowBytes, col.Offset)),
                    Dat64ColumnType.ForeignRow => JsonSerializer.Serialize(state.Patcher.ReadForeignRowArrayFromRow(rowBytes, col.Offset)),
                    Dat64ColumnType.I32 => JsonSerializer.Serialize(state.Patcher.ReadInt32ArrayFromRow(rowBytes, col.Offset)),
                    Dat64ColumnType.Array => "[]",
                    _ => Convert.ToHexStringLower(state.Patcher.ReadRawArrayFromRow(rowBytes, col.Offset, col.ElementSize).RawBytes),
                };
                continue;
            }

            texts[col.Name] = col.Type switch
            {
                Dat64ColumnType.Bool => AreaRowsDigest.Text(cell[0] != 0),
                Dat64ColumnType.I8 => AreaRowsDigest.Text((long)(sbyte)cell[0]),
                Dat64ColumnType.U8 => AreaRowsDigest.Text((ulong)cell[0]),
                Dat64ColumnType.I16 => AreaRowsDigest.Text((long)System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(cell)),
                Dat64ColumnType.U16 => AreaRowsDigest.Text((ulong)System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(cell)),
                Dat64ColumnType.I32 => AreaRowsDigest.Text((long)System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(cell)),
                Dat64ColumnType.U32 => AreaRowsDigest.Text((ulong)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(cell)),
                Dat64ColumnType.I64 => AreaRowsDigest.Text(System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(cell)),
                Dat64ColumnType.U64 => AreaRowsDigest.Text(System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(cell)),
                Dat64ColumnType.F32 => AreaRowsDigest.Text(System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(cell)),
                Dat64ColumnType.F64 => AreaRowsDigest.Text(System.Buffers.Binary.BinaryPrimitives.ReadDoubleLittleEndian(cell)),
                Dat64ColumnType.String => AreaRowsDigest.Text(state.Patcher.ReadStringAtOffset(System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(cell))),
                Dat64ColumnType.Row or Dat64ColumnType.ForeignRow => AreaRowsDigest.Text(System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(cell)),
                _ => Convert.ToHexStringLower(cell),
            };
        }

        return texts;
    }

    private static HashSet<int> ApplyFields(
        TableMergeState state,
        Span<byte> rowBytes,
        IReadOnlyDictionary<string, JsonElement> fields,
        string modId,
        string entryContext,
        Dictionary<(string Table, string Key), ReservedRow> reservedSymbols,
        LookupResolutionContext lookupContext,
        bool forbidStatsId)
    {
        var writtenOffsets = new HashSet<int>();

        foreach (var (fieldKey, value) in fields)
        {
            if (!state.Schema.TryResolveColumn(fieldKey, out Dat64ColumnSchema? col) || col is null)
            {
                throw new InvalidOperationException(
                    $"Unknown column '{fieldKey}' on table '{state.Schema.Name}' in mod '{modId}' ({entryContext}).");
            }

            if (forbidStatsId && (ForbiddenStatsModifyColumns.Contains(col.Name) || col.Offset == 0))
            {
                throw new InvalidOperationException(
                    $"Mod '{modId}' attempted to modify protected Stats.{col.Name} ({entryContext}). " +
                    "Stock Stats[row].Id and HASH32 MUST remain intact to preserve LocalExile's Stat.Checksum.");
            }

            if (!writtenOffsets.Add(col.Offset) && NodeTableNames.Contains(state.Schema.Name))
            {
                throw new InvalidOperationException(
                    $"Column '{state.Schema.Name}.{col.Name}' is specified more than once in mod '{DiagnosticValue(modId)}' ({DiagnosticValue(entryContext)}).");
            }

            try
            {
                WriteFieldValue(state, rowBytes, col, value, modId, entryContext, reservedSymbols, lookupContext);
            }
            catch (Exception ex) when (IsNodeTable(state.Schema.Name) && ex is FormatException or OverflowException)
            {
                throw new InvalidOperationException(
                    $"Column '{state.Schema.Name}.{col.Name}' has a value outside its supported format or range in mod '{DiagnosticValue(modId)}' ({DiagnosticValue(entryContext)}).", ex);
            }
        }

        return writtenOffsets;
    }

    private static HashSet<int> ApplyExplicitArrayOps(
        TableMergeState state,
        Span<byte> rowBytes,
        IReadOnlyDictionary<string, DatArrayOperation> arrayOps,
        string modId,
        string entryContext,
        Dictionary<(string Table, string Key), ReservedRow> reservedSymbols,
        LookupResolutionContext lookupContext,
        bool forbidStatsId)
    {
        var writtenOffsets = new HashSet<int>();
        if (arrayOps.Count == 0)
        {
            return writtenOffsets;
        }

        foreach (var (fieldKey, op) in arrayOps)
        {
            if (op is null || !op.HasOperations)
            {
                continue;
            }

            if (!state.Schema.TryResolveColumn(fieldKey, out Dat64ColumnSchema? col) || col is null)
            {
                throw new InvalidOperationException(
                    $"Unknown column '{fieldKey}' in arrayOps on table '{state.Schema.Name}' in mod '{modId}' ({entryContext}).");
            }

            if (forbidStatsId && (ForbiddenStatsModifyColumns.Contains(col.Name) || col.Offset == 0))
            {
                throw new InvalidOperationException(
                    $"Mod '{modId}' attempted to modify protected Stats.{col.Name} ({entryContext}).");
            }

            if (!col.IsArray || col.IsOpaqueArray)
            {
                throw new InvalidOperationException(
                    $"Column '{state.Schema.Name}.{col.Name}' in mod '{modId}' ({entryContext}) is not a typed array column and cannot accept array operations.");
            }

            if (!writtenOffsets.Add(col.Offset) && NodeTableNames.Contains(state.Schema.Name))
            {
                throw new InvalidOperationException(
                    $"Column '{state.Schema.Name}.{col.Name}' is specified more than once in arrayOps in mod '{modId}' ({entryContext}).");
            }

            try
            {
                ApplyArrayOperation(state, rowBytes, col, op, modId, entryContext, reservedSymbols, lookupContext);
            }
            catch (Exception ex) when (IsNodeTable(state.Schema.Name) && ex is FormatException or OverflowException)
            {
                throw new InvalidOperationException(
                    $"Column '{state.Schema.Name}.{col.Name}' has a value outside its supported format or range in mod '{DiagnosticValue(modId)}' ({DiagnosticValue(entryContext)}).", ex);
            }
        }

        return writtenOffsets;
    }

    private static void CheckNodeColumnOverlap(string table, HashSet<int> fields, HashSet<int> arrayOps, string mod, string context)
    {
        if (fields.Overlaps(arrayOps))
        {
            throw new InvalidOperationException(
                $"A column on '{table}' is specified in both fields and arrayOps in mod '{mod}' ({context}).");
        }
    }

    private static void WriteFieldValue(
        TableMergeState state,
        Span<byte> rowBytes,
        Dat64ColumnSchema col,
        JsonElement value,
        string modId,
        string entryContext,
        Dictionary<(string Table, string Key), ReservedRow> reservedSymbols,
        LookupResolutionContext lookupContext)
    {
        if (col.IsOpaqueArray)
        {
            if (value.ValueKind == JsonValueKind.Null || (value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 0))
            {
                state.Patcher.SetEmptyArrayHeader(rowBytes, col.Offset);
                return;
            }

            throw new InvalidOperationException(
                $"Opaque array column '{state.Schema.Name}.{col.Name}' in mod '{modId}' ({entryContext}) only accepts null or an empty array [].");
        }

        if (col.IsArray)
        {
            if (value.ValueKind == JsonValueKind.Null)
            {
                state.Patcher.SetEmptyArrayHeader(rowBytes, col.Offset);
                return;
            }

            if (value.ValueKind == JsonValueKind.Object)
            {
                if (!DatArrayOperation.TryParseFromJsonObject(value, out DatArrayOperation? inlineOp, out string? parseErr,
                        strict: IsNodeTable(state.Schema.Name)) ||
                    parseErr is not null || inlineOp is null)
                {
                    throw new InvalidOperationException(
                        $"Invalid array operation object on '{state.Schema.Name}.{col.Name}' in mod '{modId}' ({entryContext}): {parseErr ?? "expected appendItems/removeItems/setIndex"}.");
                }

                ApplyArrayOperation(state, rowBytes, col, inlineOp, modId, entryContext, reservedSymbols, lookupContext);
                return;
            }

            if (value.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidOperationException(
                    $"Column '{state.Schema.Name}.{col.Name}' expects a JSON array, array operation object, or null in mod '{modId}' ({entryContext}), got {value.ValueKind}.");
            }

            if (col.IsInterval)
            {
                WriteIntervalArray(state, rowBytes, col, value, modId, entryContext, reservedSymbols, lookupContext);
                return;
            }

            switch (col.Type)
            {
                case Dat64ColumnType.ForeignRow:
                {
                    var items = new List<ulong>(value.GetArrayLength());
                    foreach (JsonElement el in value.EnumerateArray())
                    {
                        items.Add(ResolveRowReferenceOrNull(el, state.Schema.Name, col, modId, entryContext, reservedSymbols, lookupContext) ?? Dat64Table.NullForeignRow);
                    }

                    state.Patcher.SetForeignRowArray(rowBytes, col.Offset, items.ToArray());
                    return;
                }
                case Dat64ColumnType.Row:
                {
                    var items = new List<ulong>(value.GetArrayLength());
                    foreach (JsonElement el in value.EnumerateArray())
                    {
                        items.Add(ResolveRowReferenceOrNull(el, state.Schema.Name, col, modId, entryContext, reservedSymbols, lookupContext) ?? Dat64Table.NullForeignRow);
                    }

                    state.Patcher.SetRowArray(rowBytes, col.Offset, items.ToArray());
                    return;
                }
                case Dat64ColumnType.String:
                {
                    var items = new List<string>(value.GetArrayLength());
                    foreach (JsonElement el in value.EnumerateArray())
                    {
                        items.Add(el.ValueKind == JsonValueKind.Null ? string.Empty : RequireString(el, state.Schema.Name, col.Name, modId, entryContext));
                    }

                    state.Patcher.SetStringArray(rowBytes, col.Offset, items);
                    return;
                }
                case Dat64ColumnType.Bool:
                {
                    var items = new List<bool>(value.GetArrayLength());
                    foreach (JsonElement el in value.EnumerateArray())
                    {
                        items.Add(RequireBool(el, state.Schema.Name, col.Name, modId, entryContext));
                    }

                    state.Patcher.SetBoolArray(rowBytes, col.Offset, items.ToArray());
                    return;
                }
                case Dat64ColumnType.I8:
                {
                    var items = new List<sbyte>(value.GetArrayLength());
                    foreach (JsonElement el in value.EnumerateArray())
                    {
                        items.Add(checked((sbyte)ResolveInt64(el, state.Schema.Name, col.Name, modId, entryContext, reservedSymbols, lookupContext)));
                    }

                    state.Patcher.SetSByteArray(rowBytes, col.Offset, items.ToArray());
                    return;
                }
                case Dat64ColumnType.U8:
                {
                    var items = new List<byte>(value.GetArrayLength());
                    foreach (JsonElement el in value.EnumerateArray())
                    {
                        items.Add(checked((byte)ResolveUInt64(el, state.Schema.Name, col.Name, modId, entryContext, reservedSymbols, lookupContext)));
                    }

                    state.Patcher.SetByteArray(rowBytes, col.Offset, items.ToArray());
                    return;
                }
                case Dat64ColumnType.I16:
                {
                    var items = new List<short>(value.GetArrayLength());
                    foreach (JsonElement el in value.EnumerateArray())
                    {
                        items.Add(checked((short)ResolveInt64(el, state.Schema.Name, col.Name, modId, entryContext, reservedSymbols, lookupContext)));
                    }

                    state.Patcher.SetInt16Array(rowBytes, col.Offset, items.ToArray());
                    return;
                }
                case Dat64ColumnType.U16:
                {
                    var items = new List<ushort>(value.GetArrayLength());
                    foreach (JsonElement el in value.EnumerateArray())
                    {
                        items.Add(checked((ushort)ResolveUInt64(el, state.Schema.Name, col.Name, modId, entryContext, reservedSymbols, lookupContext)));
                    }

                    state.Patcher.SetUInt16Array(rowBytes, col.Offset, items.ToArray());
                    return;
                }
                case Dat64ColumnType.I32:
                {
                    var items = new List<int>(value.GetArrayLength());
                    foreach (JsonElement el in value.EnumerateArray())
                    {
                        items.Add(ResolveInt32(el, state.Schema.Name, col.Name, modId, entryContext, reservedSymbols, lookupContext));
                    }

                    state.Patcher.SetInt32Array(rowBytes, col.Offset, items.ToArray());
                    return;
                }
                case Dat64ColumnType.U32:
                {
                    var items = new List<uint>(value.GetArrayLength());
                    foreach (JsonElement el in value.EnumerateArray())
                    {
                        items.Add(checked((uint)ResolveUInt64(el, state.Schema.Name, col.Name, modId, entryContext, reservedSymbols, lookupContext)));
                    }

                    state.Patcher.SetUInt32Array(rowBytes, col.Offset, items.ToArray());
                    return;
                }
                case Dat64ColumnType.I64:
                {
                    var items = new List<long>(value.GetArrayLength());
                    foreach (JsonElement el in value.EnumerateArray())
                    {
                        items.Add(ResolveInt64(el, state.Schema.Name, col.Name, modId, entryContext, reservedSymbols, lookupContext));
                    }

                    state.Patcher.SetInt64Array(rowBytes, col.Offset, items.ToArray());
                    return;
                }
                case Dat64ColumnType.U64:
                {
                    var items = new List<ulong>(value.GetArrayLength());
                    foreach (JsonElement el in value.EnumerateArray())
                    {
                        items.Add(ResolveUInt64(el, state.Schema.Name, col.Name, modId, entryContext, reservedSymbols, lookupContext));
                    }

                    state.Patcher.SetUInt64Array(rowBytes, col.Offset, items.ToArray());
                    return;
                }
                case Dat64ColumnType.EnumRow:
                {
                    var items = new List<uint>(value.GetArrayLength());
                    foreach (JsonElement el in value.EnumerateArray())
                    {
                        items.Add(ResolveEnumRowOrNull(el, state.Schema.Name, col, modId, entryContext, reservedSymbols, lookupContext)
                            ?? Dat64Table.NullEnumRow);
                    }

                    state.Patcher.SetEnumRowArray(rowBytes, col.Offset, items.ToArray());
                    return;
                }
                case Dat64ColumnType.F32:
                {
                    var items = new List<float>(value.GetArrayLength());
                    foreach (JsonElement el in value.EnumerateArray())
                    {
                        items.Add(RequireSingle(el, state.Schema.Name, col.Name, modId, entryContext));
                    }

                    state.Patcher.SetSingleArray(rowBytes, col.Offset, items.ToArray());
                    return;
                }
                case Dat64ColumnType.F64:
                {
                    var items = new List<double>(value.GetArrayLength());
                    foreach (JsonElement el in value.EnumerateArray())
                    {
                        items.Add(RequireDouble(el, state.Schema.Name, col.Name, modId, entryContext));
                    }

                    state.Patcher.SetDoubleArray(rowBytes, col.Offset, items.ToArray());
                    return;
                }
                default:
                    throw new InvalidOperationException(
                        $"Unsupported array element type '{col.Type}' for '{state.Schema.Name}.{col.Name}'.");
            }
        }

        if (col.IsInterval)
        {
            (JsonElement minEl, JsonElement maxEl) = ExtractIntervalPair(value, state.Schema.Name, col.Name, modId, entryContext);
            WriteScalarAtOffset(state, rowBytes, col, col.Offset, minEl, modId, entryContext, reservedSymbols, lookupContext);
            WriteScalarAtOffset(state, rowBytes, col, col.Offset + col.ElementSize, maxEl, modId, entryContext, reservedSymbols, lookupContext);
            return;
        }

        WriteScalarAtOffset(state, rowBytes, col, col.Offset, value, modId, entryContext, reservedSymbols, lookupContext);
    }

    private static void WriteScalarAtOffset(
        TableMergeState state,
        Span<byte> targetBuffer,
        Dat64ColumnSchema col,
        int byteOffset,
        JsonElement value,
        string modId,
        string entryContext,
        Dictionary<(string Table, string Key), ReservedRow> reservedSymbols,
        LookupResolutionContext lookupContext)
    {
        switch (col.Type)
        {
            case Dat64ColumnType.Bool:
                Dat64TablePatcher.WriteBool(targetBuffer, byteOffset, RequireBool(value, state.Schema.Name, col.Name, modId, entryContext));
                break;
            case Dat64ColumnType.I8:
                Dat64TablePatcher.WriteSByte(targetBuffer, byteOffset, checked((sbyte)ResolveInt64(value, state.Schema.Name, col.Name, modId, entryContext, reservedSymbols, lookupContext)));
                break;
            case Dat64ColumnType.U8:
                Dat64TablePatcher.WriteByte(targetBuffer, byteOffset, checked((byte)ResolveUInt64(value, state.Schema.Name, col.Name, modId, entryContext, reservedSymbols, lookupContext)));
                break;
            case Dat64ColumnType.I16:
                Dat64TablePatcher.WriteInt16(targetBuffer, byteOffset, checked((short)ResolveInt64(value, state.Schema.Name, col.Name, modId, entryContext, reservedSymbols, lookupContext)));
                break;
            case Dat64ColumnType.U16:
                Dat64TablePatcher.WriteUInt16(targetBuffer, byteOffset, checked((ushort)ResolveUInt64(value, state.Schema.Name, col.Name, modId, entryContext, reservedSymbols, lookupContext)));
                break;
            case Dat64ColumnType.I32:
                Dat64TablePatcher.WriteInt32(targetBuffer, byteOffset, ResolveInt32(value, state.Schema.Name, col.Name, modId, entryContext, reservedSymbols, lookupContext));
                break;
            case Dat64ColumnType.U32:
                Dat64TablePatcher.WriteUInt32(targetBuffer, byteOffset, checked((uint)ResolveUInt64(value, state.Schema.Name, col.Name, modId, entryContext, reservedSymbols, lookupContext)));
                break;
            case Dat64ColumnType.I64:
                Dat64TablePatcher.WriteInt64(targetBuffer, byteOffset, ResolveInt64(value, state.Schema.Name, col.Name, modId, entryContext, reservedSymbols, lookupContext));
                break;
            case Dat64ColumnType.U64:
                Dat64TablePatcher.WriteUInt64(targetBuffer, byteOffset, ResolveUInt64(value, state.Schema.Name, col.Name, modId, entryContext, reservedSymbols, lookupContext));
                break;
            case Dat64ColumnType.F32:
                Dat64TablePatcher.WriteSingle(targetBuffer, byteOffset, RequireSingle(value, state.Schema.Name, col.Name, modId, entryContext));
                break;
            case Dat64ColumnType.F64:
                Dat64TablePatcher.WriteDouble(targetBuffer, byteOffset, RequireDouble(value, state.Schema.Name, col.Name, modId, entryContext));
                break;
            case Dat64ColumnType.String:
            {
                string str = value.ValueKind == JsonValueKind.Null
                    ? string.Empty
                    : RequireString(value, state.Schema.Name, col.Name, modId, entryContext);
                if (IsNodeTable(state.Schema.Name) && str.Contains('\0'))
                {
                    throw new InvalidOperationException($"Column '{state.Schema.Name}.{col.Name}' cannot contain NUL in mod '{DiagnosticValue(modId)}' ({DiagnosticValue(entryContext)}).");
                }
                // Validate before writing: an embedded NUL terminates the DAT string on readback.
                if (state.Schema.Name.Equals("WorldAreas", StringComparison.OrdinalIgnoreCase) &&
                    col.Offset == state.Schema.PrimaryIdColumn?.Offset && !AreaRowsDigest.IsValidId(str))
                {
                    throw new InvalidOperationException(
                        $"WorldAreas.Id in mod '{modId}' ({entryContext}) cannot contain control characters or unpaired UTF-16 surrogates.");
                }
                state.Patcher.SetStringFresh(targetBuffer, byteOffset, str);
                break;
            }
            case Dat64ColumnType.ForeignRow:
            {
                ulong? target = ResolveRowReferenceOrNull(value, state.Schema.Name, col, modId, entryContext, reservedSymbols, lookupContext);
                Dat64TablePatcher.WriteForeignRow(targetBuffer, byteOffset, target);
                break;
            }
            case Dat64ColumnType.Row:
            {
                ulong? target = ResolveRowReferenceOrNull(value, state.Schema.Name, col, modId, entryContext, reservedSymbols, lookupContext);
                Dat64TablePatcher.WriteRow(targetBuffer, byteOffset, target);
                break;
            }
            case Dat64ColumnType.EnumRow:
            {
                uint? enumVal = ResolveEnumRowOrNull(value, state.Schema.Name, col, modId, entryContext, reservedSymbols, lookupContext);
                Dat64TablePatcher.WriteEnumRow(targetBuffer, byteOffset, enumVal);
                break;
            }
            default:
                throw new InvalidOperationException($"Unsupported scalar type '{col.Type}' for '{state.Schema.Name}.{col.Name}'.");
        }
    }

    private static (JsonElement Min, JsonElement Max) ExtractIntervalPair(
        JsonElement value,
        string tableName,
        string colName,
        string modId,
        string entryContext)
    {
        if (value.ValueKind == JsonValueKind.Array)
        {
            if (value.GetArrayLength() != 2)
            {
                throw new InvalidOperationException(
                    $"Interval column '{tableName}.{colName}' in mod '{modId}' ({entryContext}) requires a 2-element [min, max] array, got {value.GetArrayLength()} element(s).");
            }

            return (value[0], value[1]);
        }

        if (value.ValueKind == JsonValueKind.Object)
        {
            JsonElement minEl = default;
            JsonElement maxEl = default;
            bool hasMin = false;
            bool hasMax = false;
            foreach (JsonProperty p in value.EnumerateObject())
            {
                if (p.Name.Equals("min", StringComparison.OrdinalIgnoreCase))
                {
                    minEl = p.Value;
                    hasMin = true;
                }
                else if (p.Name.Equals("max", StringComparison.OrdinalIgnoreCase))
                {
                    maxEl = p.Value;
                    hasMax = true;
                }
            }

            if (hasMin && hasMax)
            {
                return (minEl, maxEl);
            }
        }

        throw new InvalidOperationException(
            $"Interval column '{tableName}.{colName}' in mod '{modId}' ({entryContext}) requires a 2-element [min, max] array or {{ \"min\": ..., \"max\": ... }} object, got '{value}'.");
    }

    private static void WriteIntervalArray(
        TableMergeState state,
        Span<byte> rowBytes,
        Dat64ColumnSchema col,
        JsonElement arrayEl,
        string modId,
        string entryContext,
        Dictionary<(string Table, string Key), ReservedRow> reservedSymbols,
        LookupResolutionContext lookupContext)
    {
        int count = arrayEl.GetArrayLength();
        if (count == 0)
        {
            state.Patcher.SetEmptyArrayHeader(rowBytes, col.Offset);
            return;
        }

        int pairSize = col.ElementSize * 2;
        byte[] raw = new byte[checked(count * pairSize)];
        for (int i = 0; i < count; i++)
        {
            (JsonElement minEl, JsonElement maxEl) = ExtractIntervalPair(arrayEl[i], state.Schema.Name, col.Name, modId, entryContext);
            Span<byte> slot = raw.AsSpan(i * pairSize, pairSize);
            WriteScalarAtOffset(state, slot, col, 0, minEl, modId, entryContext, reservedSymbols, lookupContext);
            WriteScalarAtOffset(state, slot, col, col.ElementSize, maxEl, modId, entryContext, reservedSymbols, lookupContext);
        }

        state.Patcher.SetRawArray(rowBytes, col.Offset, raw, (ulong)count);
    }

    private static void ApplyArrayOperation(
        TableMergeState state,
        Span<byte> rowBytes,
        Dat64ColumnSchema col,
        DatArrayOperation op,
        string modId,
        string entryContext,
        Dictionary<(string Table, string Key), ReservedRow> reservedSymbols,
        LookupResolutionContext lookupContext)
    {
        static List<T> ApplyTyped<T>(
            T[] existing,
            DatArrayOperation arrayOp,
            Func<JsonElement, T> convert,
            IEqualityComparer<T>? comparer,
            string tableName,
            string colName,
            string mod,
            string ctx)
        {
            var list = new List<T>(existing);
            IEqualityComparer<T> cmp = comparer ?? EqualityComparer<T>.Default;

            if (arrayOp.RemoveItems.Count > 0)
            {
                var toRemove = new HashSet<T>(arrayOp.RemoveItems.Count, cmp);
                foreach (JsonElement el in arrayOp.RemoveItems)
                {
                    toRemove.Add(convert(el));
                }

                list.RemoveAll(toRemove.Contains);
            }

            if (arrayOp.SetIndex.Count > 0)
            {
                foreach (var (index, el) in arrayOp.SetIndex.OrderBy(kv => kv.Key))
                {
                    if ((uint)index >= (uint)list.Count)
                    {
                        throw new InvalidOperationException(
                            $"Array operation setIndex[{index}] out of range (array length={list.Count}) on '{tableName}.{colName}' in mod '{mod}' ({ctx}).");
                    }

                    list[index] = convert(el);
                }
            }

            if (arrayOp.AppendItems.Count > 0)
            {
                foreach (JsonElement el in arrayOp.AppendItems)
                {
                    list.Add(convert(el));
                }
            }

            return list;
        }

        string tName = state.Schema.Name;
        if (col.IsInterval)
        {
            if (col.Type == Dat64ColumnType.String)
            {
                string[] existingFlat = state.Patcher.ReadStringArrayFromRow(rowBytes, col.Offset, multiplier: 2);
                int pairCount = existingFlat.Length / 2;
                var existingPairs = new (string Min, string Max)[pairCount];
                for (int i = 0; i < pairCount; i++)
                {
                    existingPairs[i] = (existingFlat[i * 2], existingFlat[(i * 2) + 1]);
                }

                List<(string Min, string Max)> updatedPairs = ApplyTyped(
                    existingPairs,
                    op,
                    el =>
                    {
                        (JsonElement minEl, JsonElement maxEl) = ExtractIntervalPair(el, tName, col.Name, modId, entryContext);
                        string minS = minEl.ValueKind == JsonValueKind.Null ? string.Empty : RequireString(minEl, tName, col.Name, modId, entryContext);
                        string maxS = maxEl.ValueKind == JsonValueKind.Null ? string.Empty : RequireString(maxEl, tName, col.Name, modId, entryContext);
                        return (minS, maxS);
                    },
                    null,
                    tName,
                    col.Name,
                    modId,
                    entryContext);

                var flatOut = new List<string>(updatedPairs.Count * 2);
                foreach (var (minS, maxS) in updatedPairs)
                {
                    flatOut.Add(minS);
                    flatOut.Add(maxS);
                }

                state.Patcher.SetStringIntervalArray(rowBytes, col.Offset, flatOut);
                return;
            }

            int pairSize = col.ElementSize * 2;
            (ulong existingCount, byte[] existingRaw) = state.Patcher.ReadRawArrayFromRow(rowBytes, col.Offset, pairSize);
            int existingIntCount = checked((int)existingCount);
            byte[][] existingItems = new byte[existingIntCount][];
            for (int i = 0; i < existingIntCount; i++)
            {
                existingItems[i] = existingRaw.AsSpan(i * pairSize, pairSize).ToArray();
            }

            List<byte[]> updatedItems = ApplyTyped(
                existingItems,
                op,
                el =>
                {
                    (JsonElement minEl, JsonElement maxEl) = ExtractIntervalPair(el, tName, col.Name, modId, entryContext);
                    byte[] slot = new byte[pairSize];
                    WriteScalarAtOffset(state, slot, col, 0, minEl, modId, entryContext, reservedSymbols, lookupContext);
                    WriteScalarAtOffset(state, slot, col, col.ElementSize, maxEl, modId, entryContext, reservedSymbols, lookupContext);
                    return slot;
                },
                ByteArraySequenceComparer.Instance,
                tName,
                col.Name,
                modId,
                entryContext);

            byte[] packedOut = new byte[checked(updatedItems.Count * pairSize)];
            for (int i = 0; i < updatedItems.Count; i++)
            {
                Buffer.BlockCopy(updatedItems[i], 0, packedOut, i * pairSize, pairSize);
            }

            state.Patcher.SetRawArray(rowBytes, col.Offset, packedOut, (ulong)updatedItems.Count);
            return;
        }

        switch (col.Type)
        {
            case Dat64ColumnType.ForeignRow:
            {
                List<ulong> updated = ApplyTyped(
                    state.Patcher.ReadForeignRowArrayFromRow(rowBytes, col.Offset),
                    op,
                    el => ResolveRowReferenceOrNull(el, tName, col, modId, entryContext, reservedSymbols, lookupContext) ?? Dat64Table.NullForeignRow,
                    null, tName, col.Name, modId, entryContext);
                state.Patcher.SetForeignRowArray(rowBytes, col.Offset, updated.ToArray());
                break;
            }
            case Dat64ColumnType.Row:
            {
                List<ulong> updated = ApplyTyped(
                    state.Patcher.ReadRowArrayFromRow(rowBytes, col.Offset),
                    op,
                    el => ResolveRowReferenceOrNull(el, tName, col, modId, entryContext, reservedSymbols, lookupContext) ?? Dat64Table.NullForeignRow,
                    null, tName, col.Name, modId, entryContext);
                state.Patcher.SetRowArray(rowBytes, col.Offset, updated.ToArray());
                break;
            }
            case Dat64ColumnType.String:
            {
                List<string> updated = ApplyTyped(
                    state.Patcher.ReadStringArrayFromRow(rowBytes, col.Offset),
                    op,
                    el => el.ValueKind == JsonValueKind.Null ? string.Empty : RequireString(el, tName, col.Name, modId, entryContext),
                    StringComparer.Ordinal, tName, col.Name, modId, entryContext);
                state.Patcher.SetStringArray(rowBytes, col.Offset, updated);
                break;
            }
            case Dat64ColumnType.Bool:
            {
                List<bool> updated = ApplyTyped(
                    state.Patcher.ReadBoolArrayFromRow(rowBytes, col.Offset),
                    op,
                    el => RequireBool(el, tName, col.Name, modId, entryContext),
                    null, tName, col.Name, modId, entryContext);
                state.Patcher.SetBoolArray(rowBytes, col.Offset, updated.ToArray());
                break;
            }
            case Dat64ColumnType.I8:
            {
                List<sbyte> updated = ApplyTyped(
                    state.Patcher.ReadSByteArrayFromRow(rowBytes, col.Offset),
                    op,
                    el => checked((sbyte)ResolveInt64(el, tName, col.Name, modId, entryContext, reservedSymbols, lookupContext)),
                    null, tName, col.Name, modId, entryContext);
                state.Patcher.SetSByteArray(rowBytes, col.Offset, updated.ToArray());
                break;
            }
            case Dat64ColumnType.U8:
            {
                List<byte> updated = ApplyTyped(
                    state.Patcher.ReadByteArrayFromRow(rowBytes, col.Offset),
                    op,
                    el => checked((byte)ResolveUInt64(el, tName, col.Name, modId, entryContext, reservedSymbols, lookupContext)),
                    null, tName, col.Name, modId, entryContext);
                state.Patcher.SetByteArray(rowBytes, col.Offset, updated.ToArray());
                break;
            }
            case Dat64ColumnType.I16:
            {
                List<short> updated = ApplyTyped(
                    state.Patcher.ReadInt16ArrayFromRow(rowBytes, col.Offset),
                    op,
                    el => checked((short)ResolveInt64(el, tName, col.Name, modId, entryContext, reservedSymbols, lookupContext)),
                    null, tName, col.Name, modId, entryContext);
                state.Patcher.SetInt16Array(rowBytes, col.Offset, updated.ToArray());
                break;
            }
            case Dat64ColumnType.U16:
            {
                List<ushort> updated = ApplyTyped(
                    state.Patcher.ReadUInt16ArrayFromRow(rowBytes, col.Offset),
                    op,
                    el => checked((ushort)ResolveUInt64(el, tName, col.Name, modId, entryContext, reservedSymbols, lookupContext)),
                    null, tName, col.Name, modId, entryContext);
                state.Patcher.SetUInt16Array(rowBytes, col.Offset, updated.ToArray());
                break;
            }
            case Dat64ColumnType.I32:
            {
                List<int> updated = ApplyTyped(
                    state.Patcher.ReadInt32ArrayFromRow(rowBytes, col.Offset),
                    op,
                    el => ResolveInt32(el, tName, col.Name, modId, entryContext, reservedSymbols, lookupContext),
                    null, tName, col.Name, modId, entryContext);
                state.Patcher.SetInt32Array(rowBytes, col.Offset, updated.ToArray());
                break;
            }
            case Dat64ColumnType.U32:
            {
                List<uint> updated = ApplyTyped(
                    state.Patcher.ReadUInt32ArrayFromRow(rowBytes, col.Offset),
                    op,
                    el => checked((uint)ResolveUInt64(el, tName, col.Name, modId, entryContext, reservedSymbols, lookupContext)),
                    null, tName, col.Name, modId, entryContext);
                state.Patcher.SetUInt32Array(rowBytes, col.Offset, updated.ToArray());
                break;
            }
            case Dat64ColumnType.I64:
            {
                List<long> updated = ApplyTyped(
                    state.Patcher.ReadInt64ArrayFromRow(rowBytes, col.Offset),
                    op,
                    el => ResolveInt64(el, tName, col.Name, modId, entryContext, reservedSymbols, lookupContext),
                    null, tName, col.Name, modId, entryContext);
                state.Patcher.SetInt64Array(rowBytes, col.Offset, updated.ToArray());
                break;
            }
            case Dat64ColumnType.U64:
            {
                List<ulong> updated = ApplyTyped(
                    state.Patcher.ReadUInt64ArrayFromRow(rowBytes, col.Offset),
                    op,
                    el => ResolveUInt64(el, tName, col.Name, modId, entryContext, reservedSymbols, lookupContext),
                    null, tName, col.Name, modId, entryContext);
                state.Patcher.SetUInt64Array(rowBytes, col.Offset, updated.ToArray());
                break;
            }
            case Dat64ColumnType.EnumRow:
            {
                List<uint> updated = ApplyTyped(
                    state.Patcher.ReadEnumRowArrayFromRow(rowBytes, col.Offset),
                    op,
                    el => ResolveEnumRowOrNull(el, tName, col, modId, entryContext, reservedSymbols, lookupContext) ?? Dat64Table.NullEnumRow,
                    null, tName, col.Name, modId, entryContext);
                state.Patcher.SetEnumRowArray(rowBytes, col.Offset, updated.ToArray());
                break;
            }
            case Dat64ColumnType.F32:
            {
                List<float> updated = ApplyTyped(
                    state.Patcher.ReadSingleArrayFromRow(rowBytes, col.Offset),
                    op,
                    el => RequireSingle(el, tName, col.Name, modId, entryContext),
                    null, tName, col.Name, modId, entryContext);
                state.Patcher.SetSingleArray(rowBytes, col.Offset, updated.ToArray());
                break;
            }
            case Dat64ColumnType.F64:
            {
                List<double> updated = ApplyTyped(
                    state.Patcher.ReadDoubleArrayFromRow(rowBytes, col.Offset),
                    op,
                    el => RequireDouble(el, tName, col.Name, modId, entryContext),
                    null, tName, col.Name, modId, entryContext);
                state.Patcher.SetDoubleArray(rowBytes, col.Offset, updated.ToArray());
                break;
            }
            default:
                throw new InvalidOperationException(
                    $"Array operations are not supported for element type '{col.Type}' on '{tName}.{col.Name}'.");
        }
    }

    private static void RecordInheritedNodeColumns(
        TableMergeState state, int finalRow, int stockRow, IReadOnlyDictionary<string, JsonElement> fields)
    {
        if (!state.NodeStockRows.TryGetValue(finalRow, out var lineage))
        {
            state.NodeStockRows[finalRow] = lineage = (stockRow, []);
        }

        foreach (var (field, value) in fields)
        {
            if (state.Schema.TryResolveColumn(field, out Dat64ColumnSchema? column) && column is not null &&
                (!column.IsArray || value.ValueKind != JsonValueKind.Object))
            {
                lineage.ReplacedOffsets.Add(column.Offset);
            }
        }
    }

    private static void ValidateNodeLayouts(Dat64SchemaRegistry registry)
    {
        Dat64SchemaRegistry baseline = Dat64SchemaRegistry.LoadDefault329();
        if (ReferenceEquals(registry, baseline))
        {
            return;
        }

        foreach (Dat64TableSchema table in registry.Tables.Values)
        {
            if (!Dat64SchemaRegistry.IsOfflineOnlyTable(table.Name))
            {
                continue;
            }

            Dat64TableSchema verified = baseline.GetRequiredTable(table.Name);
            if (table.RowStride != verified.RowStride || table.Columns.Count != verified.Columns.Count ||
                !table.Columns.Zip(verified.Columns).All(pair =>
                    string.Equals(pair.First.ReferenceTable, pair.Second.ReferenceTable, StringComparison.OrdinalIgnoreCase) &&
                    pair.First with { ReferenceTable = pair.Second.ReferenceTable } == pair.Second))
            {
                throw new InvalidOperationException($"Schema for '{table.Name}' must match the bundled 3.29.3d node layout.");
            }
        }
    }

    private static void ValidateNodeStockPointers(TableMergeState state, int row)
    {
        foreach (Dat64ColumnSchema column in state.Schema.VariableSectionColumns)
        {
            if (column.IsArray && !column.IsOpaqueArray)
            {
                ReadOnlySpan<byte> array = ReadNodeArray(state.StockTable, row, state.Schema.Name, column);
                if (column.Type == Dat64ColumnType.String)
                {
                    for (int offset = 0; offset < array.Length; offset += sizeof(ulong))
                    {
                        ReadNodeString(state.StockTable, BinaryPrimitives.ReadUInt64LittleEndian(array[offset..]));
                    }
                }
            }
            else if (!column.IsArray && column.Type == Dat64ColumnType.String)
            {
                ReadStockId(state.StockTable, row, column.Offset, strict: true);
                if (column.IsInterval)
                {
                    ReadStockId(state.StockTable, row, column.Offset + column.ElementSize, strict: true);
                }
            }
        }
    }

    private static readonly Encoding StrictDatStringEncoding = new UnicodeEncoding(false, false, true);

    private static string ReadStockId(Dat64Table table, int row, int offset, bool strict) =>
        strict ? ReadNodeString(table, table.ReadUInt64(row, offset)) : table.ReadString(row, offset);

    private static string ReadNodeString(Dat64Table table, ulong offset)
    {
        ReadOnlySpan<byte> variable = table.VariableSection.Span;
        if (offset <= (ulong)variable.Length)
        {
            ReadOnlySpan<byte> text = variable[(int)offset..];
            for (int end = 0; end + sizeof(ushort) <= text.Length; end += sizeof(ushort))
            {
                if (BinaryPrimitives.ReadUInt16LittleEndian(text[end..]) == 0)
                {
                    try
                    {
                        return StrictDatStringEncoding.GetString(text[..end]);
                    }
                    catch (DecoderFallbackException ex)
                    {
                        throw new InvalidDataException($"Malformed stock DAT UTF-16 string at variable offset {offset}.", ex);
                    }
                }
            }
        }

        throw new InvalidDataException($"Unterminated stock DAT string at variable offset {offset}.");
    }

    private static ReadOnlySpan<byte> ReadNodeArray(Dat64Table table, int row, string tableName, Dat64ColumnSchema column)
    {
        ulong count = table.ReadUInt64(row, column.Offset);
        if (count == 0)
        {
            return [];
        }

        ulong start = table.ReadUInt64(row, column.Offset + sizeof(ulong));
        ulong length = (ulong)table.VariableSection.Length;
        int width = column.ElementSize * (column.IsInterval ? 2 : 1);
        // The first eight bytes of the variable section are the sentinel, never array data.
        if (start < sizeof(ulong) || start > length || count > (length - start) / (ulong)width)
        {
            throw new InvalidDataException($"{tableName}.{column.Name} row {row} has an array outside the variable section.");
        }

        return table.VariableSection.Span.Slice((int)start, (int)count * width);
    }

    private static void VerifyNodeReferences(TableMergeState state, Dat64Table table, LookupResolutionContext lookup)
    {
        var touchedRows = state.ModifiedRows.Concat(
            Enumerable.Range(state.StockTable.RowCount, table.RowCount - state.StockTable.RowCount));
        foreach (int row in touchedRows)
        {
            foreach (Dat64ColumnSchema column in state.Schema.Columns)
            {
                string? target = column.ReferenceTable;
                if (column.Type == Dat64ColumnType.Row)
                {
                    target ??= state.Schema.Name;
                }

                // Some enum values are engine constants, not row indices into the named table.
                if (target is null || column.IsOpaqueArray || IsOpaqueNodeEnum(column))
                {
                    continue;
                }

                if (state.NodeStockRows.TryGetValue(row, out var lineage) && !lineage.ReplacedOffsets.Contains(column.Offset))
                {
                    // An incremental array edit can retain stock values; validate the original links too.
                    VerifyColumn(state.StockTable, lineage.StockRow, stockOnly: true);
                }

                VerifyColumn(table, row, stockOnly: false);

                void VerifyColumn(Dat64Table source, int sourceRow, bool stockOnly)
                {
                    int offset = column.Offset;
                    switch (column.Type, column.IsArray)
                    {
                        case (Dat64ColumnType.Row, false):
                            Check(source.ReadRow(sourceRow, offset), stockOnly);
                            break;
                        case (Dat64ColumnType.ForeignRow, false):
                            Check(source.ReadForeignRow(sourceRow, offset), stockOnly);
                            break;
                        case (Dat64ColumnType.EnumRow, false):
                            Check(source.ReadEnumRow(sourceRow, offset), stockOnly: true);
                            break;
                        case (Dat64ColumnType.Row or Dat64ColumnType.ForeignRow, true):
                            ReadOnlySpan<byte> rows = ReadNodeArray(source, sourceRow, state.Schema.Name, column);
                            for (int index = 0; index < rows.Length; index += column.ElementSize)
                            {
                                ulong item = BinaryPrimitives.ReadUInt64LittleEndian(rows[index..]);
                                if (item != Dat64Table.NullForeignRow)
                                {
                                    Check(item, stockOnly);
                                }
                            }
                            break;
                        case (Dat64ColumnType.EnumRow, true):
                            ReadOnlySpan<byte> enums = ReadNodeArray(source, sourceRow, state.Schema.Name, column);
                            for (int index = 0; index < enums.Length; index += column.ElementSize)
                            {
                                uint item = BinaryPrimitives.ReadUInt32LittleEndian(enums[index..]);
                                if (item != Dat64Table.NullEnumRow)
                                {
                                    Check(item, stockOnly: true);
                                }
                            }
                            break;
                    }
                }

                void Check(ulong? index, bool stockOnly)
                {
                    if (index is { } value && !lookup.IsKnownRow(target, value, stockOnly))
                    {
                        throw new InvalidOperationException(
                            $"{state.Schema.Name}.{column.Name} row {row} has invalid reference {value} to '{target}'.");
                    }
                }
            }
        }
    }

    private static void ValidateMapConnection(
        TableMergeState state, byte[] row, HashSet<int> writtenOffsets, int? stockRow,
        string modId, string context, LookupResolutionContext lookupContext)
    {
        Dat64TableSchema schema = state.Schema;
        if (!schema.Name.Equals("MapConnections", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        foreach (string endpoint in new[] { "MapPinsKey0", "MapPinsKey1" })
        {
            if (!schema.TryResolveColumn(endpoint, out var column) ||
                column is not { Type: Dat64ColumnType.ForeignRow, IsArray: false } ||
                !string.Equals(column.ReferenceTable, "MapPins", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"MapConnections.{endpoint} must reference a map pin in mod '{DiagnosticValue(modId)}' ({DiagnosticValue(context)}).");
            }

            ulong target = BinaryPrimitives.ReadUInt64LittleEndian(row.AsSpan(column.Offset));
            if (target == Dat64Table.NullForeignRow)
            {
                throw new InvalidOperationException(
                    $"MapConnections.{endpoint} must reference a map pin in mod '{DiagnosticValue(modId)}' ({DiagnosticValue(context)}).");
            }

            // Earlier patches can supply a validated symbolic pin to a stock row.
            if (!writtenOffsets.Contains(column.Offset) && stockRow is int index &&
                target == state.StockTable.ReadUInt64(index, column.Offset))
            {
                lookupContext.ValidateStockRowIndex("MapPins", unchecked((long)target), modId, $"MapConnections.{endpoint} ({context})");
            }
        }
    }

    private static uint? ResolveEnumRowOrNull(
        JsonElement element,
        string tableName,
        Dat64ColumnSchema col,
        string modId,
        string entryContext,
        Dictionary<(string Table, string Key), ReservedRow> reservedSymbols,
        LookupResolutionContext lookupContext)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (!NodeTableNames.Contains(tableName))
        {
            return unchecked((uint)ResolveInt32(element, tableName, col.Name, modId, entryContext, reservedSymbols, lookupContext));
        }

        string context = $"{tableName}.{col.Name} ({entryContext})";
        if (IsOpaqueNodeEnum(col))
        {
            throw new InvalidOperationException($"{context} must inherit its enum value from stock or use null in mod '{modId}'.");
        }

        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out int row))
        {
            throw new InvalidOperationException($"{context} requires a stock enum index or null in mod '{modId}'.");
        }

        lookupContext.ValidateStockRowIndex(col.ReferenceTable, row, modId, context);
        return (uint)row;
    }

    private static bool IsOpaqueNodeEnum(Dat64ColumnSchema column) =>
        column.Type == Dat64ColumnType.EnumRow &&
        (string.Equals(column.ReferenceTable, "PassiveSkillTypes", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(column.ReferenceTable, "PassiveSkillSizes", StringComparison.OrdinalIgnoreCase));

    private static ulong? ResolveRowReferenceOrNull(
        JsonElement element,
        string tableName,
        Dat64ColumnSchema col,
        string modId,
        string entryContext,
        Dictionary<(string Table, string Key), ReservedRow> reservedSymbols,
        LookupResolutionContext lookupContext)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        string? targetTable = col.ReferenceTable;
        bool isNodeTable = NodeTableNames.Contains(tableName);
        if (isNodeTable)
        {
            targetTable ??= col.Type == Dat64ColumnType.Row ? tableName : null;
            if (string.IsNullOrWhiteSpace(targetTable))
            {
                throw new InvalidOperationException(
                    $"Cannot write a non-null reference to '{tableName}.{col.Name}' in mod '{modId}' ({entryContext}): the target table is unknown.");
            }
        }

        if (element.ValueKind == JsonValueKind.Number)
        {
            if (!element.TryGetInt64(out long raw))
            {
                throw new InvalidOperationException(
                    $"{tableName}.{col.Name} requires an integer row index in mod '{modId}' ({entryContext}).");
            }
            if (isNodeTable || targetTable == "ActionTypes")
            {
                lookupContext.ValidateStockRowIndex(targetTable, raw, modId, $"{tableName}.{col.Name} ({entryContext})");
            }

            return raw < 0 ? null : (ulong)raw;
        }

        if (element.ValueKind == JsonValueKind.String)
        {
            string s = element.GetString() ?? string.Empty;
            string context = $"{tableName}.{col.Name} ({DiagnosticValue(entryContext)})";
            if (TryResolveSymbolicRef(s, modId, context, reservedSymbols, out ReservedRow resolved))
            {
                if (!string.IsNullOrWhiteSpace(targetTable) &&
                    !targetTable.Equals(resolved.Table, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"Cross-table reference type mismatch in mod '{DiagnosticValue(modId)}' ({context}): column references table '{targetTable}', but '{DiagnosticValue(s)}' targets '{resolved.Table}'.");
                }

                return (ulong)resolved.RowIndex;
            }

            if (TryResolveStockLookup(s, targetTable, modId, context, lookupContext, out int lookupRow,
                requireExactStride: IsNodeTable(tableName)))
            {
                return (ulong)lookupRow;
            }
        }

        throw new InvalidOperationException(
            $"Column '{tableName}.{col.Name}' expects null, a non-negative integer row index, '$ref:TableName:EntryKey', or '$lookup:TableName:RowId' in mod '{DiagnosticValue(modId)}' ({DiagnosticValue(entryContext)}), got '{DiagnosticValue(element.ToString())}'.");
    }

    private static string DiagnosticValue(string value)
    {
        const int maxLength = 96;
        var result = new StringBuilder();
        int length = Math.Min(value.Length, maxLength);
        if (length < value.Length && char.IsHighSurrogate(value[length - 1]))
        {
            length--;
        }

        foreach (Rune character in value.AsSpan(0, length).EnumerateRunes())
        {
            if (Rune.IsControl(character) || character.Value is 0x2028 or 0x2029)
            {
                result.Append("\\u").Append(character.Value.ToString("X4", CultureInfo.InvariantCulture));
            }
            else
            {
                result.Append(character.ToString());
            }
        }

        return (value.Length > maxLength ? result.Append('…') : result).ToString();
    }

    private static bool TryResolveSymbolicRef(
        string raw,
        string modId,
        string context,
        Dictionary<(string Table, string Key), ReservedRow> reservedSymbols,
        out ReservedRow resolved)
    {
        if (!raw.StartsWith(RefPrefix, StringComparison.OrdinalIgnoreCase))
        {
            resolved = default!;
            return false;
        }

        string remainder = raw[RefPrefix.Length..];
        int sep = remainder.IndexOf(':', StringComparison.Ordinal);
        if (sep <= 0 || sep + 1 >= remainder.Length)
        {
            throw new InvalidOperationException(
                $"Malformed symbolic reference '{DiagnosticValue(raw)}' in mod '{DiagnosticValue(modId)}' ({DiagnosticValue(context)}). Expected '$ref:TableName:EntryKey'.");
        }

        string targetTable = remainder[..sep].Trim();
        string targetKey = remainder[(sep + 1)..].Trim();

        if (!reservedSymbols.TryGetValue((targetTable, targetKey), out resolved!))
        {
            throw new InvalidOperationException(
                $"Unresolved symbolic reference '{DiagnosticValue(raw)}' in mod '{DiagnosticValue(modId)}' ({DiagnosticValue(context)}).");
        }

        return true;
    }

    private static bool TryResolveStockLookup(
        string raw,
        string? expectedReferenceTable,
        string modId,
        string context,
        LookupResolutionContext lookupContext,
        out int resolvedRowIndex,
        bool requireExactStride = false)
    {
        if (!raw.StartsWith(LookupPrefix, StringComparison.OrdinalIgnoreCase))
        {
            resolvedRowIndex = -1;
            return false;
        }

        string remainder = raw[LookupPrefix.Length..];
        int sep = remainder.IndexOf(':', StringComparison.Ordinal);
        if (sep <= 0 || sep + 1 >= remainder.Length)
        {
            throw new InvalidOperationException(
                $"Malformed stock lookup '{DiagnosticValue(raw)}' in mod '{DiagnosticValue(modId)}' ({DiagnosticValue(context)}). Expected '$lookup:TableName:RowId'.");
        }

        string targetTable = remainder[..sep].Trim();
        string rawPayload = remainder[(sep + 1)..];
        string targetRowId = IndexOfUnescaped(rawPayload, '=') >= 0 ? TrimUnescaped(rawPayload) : rawPayload.Trim();
        if (string.IsNullOrWhiteSpace(targetTable) || string.IsNullOrWhiteSpace(targetRowId))
        {
            throw new InvalidOperationException(
                $"Malformed stock lookup '{DiagnosticValue(raw)}' in mod '{DiagnosticValue(modId)}' ({DiagnosticValue(context)}). Expected '$lookup:TableName:RowId'.");
        }

        if (!string.IsNullOrWhiteSpace(expectedReferenceTable) &&
            !expectedReferenceTable.Equals(targetTable, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Cross-table $lookup type mismatch in mod '{DiagnosticValue(modId)}' ({DiagnosticValue(context)}): column references table '{expectedReferenceTable}', but '{DiagnosticValue(raw)}' targets '{DiagnosticValue(targetTable)}'.");
        }

        resolvedRowIndex = lookupContext.ResolveStockRowById(targetTable, targetRowId, modId, context, requireExactStride);
        return true;
    }

    private static int ResolveInt32(
        JsonElement el,
        string tableName,
        string colName,
        string modId,
        string ctx,
        Dictionary<(string Table, string Key), ReservedRow> reservedSymbols,
        LookupResolutionContext lookupContext) =>
        checked((int)ResolveInt64(el, tableName, colName, modId, ctx, reservedSymbols, lookupContext));

    private static long ResolveInt64(
        JsonElement el,
        string tableName,
        string colName,
        string modId,
        string ctx,
        Dictionary<(string Table, string Key), ReservedRow> reservedSymbols,
        LookupResolutionContext lookupContext)
    {
        if (el.ValueKind == JsonValueKind.Number)
        {
            return el.GetInt64();
        }

        if (el.ValueKind == JsonValueKind.String)
        {
            string s = el.GetString() ?? string.Empty;
            if (TryResolveSymbolicRef(s, modId, $"{tableName}.{colName} ({ctx})", reservedSymbols, out ReservedRow resolved))
            {
                return resolved.RowIndex;
            }

            if (TryResolveStockLookup(s, expectedReferenceTable: null, modId, $"{tableName}.{colName} ({ctx})", lookupContext, out int lookupRow))
            {
                return lookupRow;
            }

            if (TryParseHexOrInt64(s, out long parsed))
            {
                return parsed;
            }
        }

        throw new InvalidOperationException(
            $"Column '{tableName}.{colName}' expects an integer in mod '{modId}' ({ctx}), got '{el}'.");
    }

    private static ulong ResolveUInt64(
        JsonElement el,
        string tableName,
        string colName,
        string modId,
        string ctx,
        Dictionary<(string Table, string Key), ReservedRow> reservedSymbols,
        LookupResolutionContext lookupContext)
    {
        if (el.ValueKind == JsonValueKind.Number)
        {
            return el.GetUInt64();
        }

        if (el.ValueKind == JsonValueKind.String)
        {
            string s = el.GetString() ?? string.Empty;
            if (TryResolveSymbolicRef(s, modId, $"{tableName}.{colName} ({ctx})", reservedSymbols, out ReservedRow resolved))
            {
                return (ulong)resolved.RowIndex;
            }

            if (TryResolveStockLookup(s, expectedReferenceTable: null, modId, $"{tableName}.{colName} ({ctx})", lookupContext, out int lookupRow))
            {
                return (ulong)lookupRow;
            }

            if (TryParseHexOrUInt64(s, out ulong parsed))
            {
                return parsed;
            }
        }

        throw new InvalidOperationException(
            $"Column '{tableName}.{colName}' expects an unsigned integer in mod '{modId}' ({ctx}), got '{el}'.");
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

    private static bool RequireBool(JsonElement el, string tableName, string colName, string modId, string ctx)
    {
        if (el.ValueKind == JsonValueKind.True) return true;
        if (el.ValueKind == JsonValueKind.False) return false;
        if (tableName != "ActionTypes" && el.ValueKind == JsonValueKind.Number) return el.GetInt32() != 0;
        throw new InvalidOperationException($"Column '{tableName}.{colName}' expects a boolean in mod '{modId}' ({ctx}), got '{el}'.");
    }

    private static float RequireSingle(JsonElement el, string tableName, string colName, string modId, string ctx)
    {
        if (el.ValueKind == JsonValueKind.Number && el.TryGetSingle(out float value) && float.IsFinite(value)) return value;
        throw new InvalidOperationException($"Column '{tableName}.{colName}' expects a finite float in mod '{DiagnosticValue(modId)}' ({DiagnosticValue(ctx)}), got '{DiagnosticValue(el.ToString())}'.");
    }

    private static double RequireDouble(JsonElement el, string tableName, string colName, string modId, string ctx)
    {
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double value) && double.IsFinite(value)) return value;
        throw new InvalidOperationException($"Column '{tableName}.{colName}' expects a finite double in mod '{DiagnosticValue(modId)}' ({DiagnosticValue(ctx)}), got '{DiagnosticValue(el.ToString())}'.");
    }

    private static string RequireString(JsonElement el, string tableName, string colName, string modId, string ctx)
    {
        if (el.ValueKind == JsonValueKind.String) return el.GetString() ?? string.Empty;
        throw new InvalidOperationException($"Column '{tableName}.{colName}' expects a string in mod '{modId}' ({ctx}), got '{el}'.");
    }

    private static uint ComputeAutoHash32(
        TableMergeState state,
        ReadOnlySpan<byte> rowBytes,
        string entryKey,
        Dictionary<string, TableMergeState> loadedStates,
        Dat64SchemaRegistry registry,
        IDat64Source source,
        Dictionary<string, Dat64Table> auxReadTables)
    {
        Dat64Hash32Policy policy = state.Schema.Policy.Hash32;
        if (policy != Dat64Hash32Policy.ForeignMtxTypeHash32)
        {
            string id = state.Schema.Policy.Hash32SourceColumn is { } sourceColumn
                ? ReadHashSource(state, rowBytes, sourceColumn)
                : ReadPrimaryStringOrFallback(state, rowBytes, $"{state.Schema.Name}:{entryKey}");
            if (policy == Dat64Hash32Policy.UniqueSeed0)
            {
                uint start = PoeHashing.Hash32Seed0(id);
                uint candidate = start;
                while (state.UsedHash32s.Contains(candidate) ||
                    (state.Schema.Policy.Hash16 == Dat64Hash16Policy.FoldFromHash32 &&
                     (PoeHashing.FoldHash16(candidate) == 0 || state.UsedHash16s.Contains(PoeHashing.FoldHash16(candidate)))))
                {
                    candidate = unchecked(candidate + 1);
                    if (candidate == start)
                    {
                        throw new InvalidOperationException($"Exhausted all unique HASH32/HASH16 candidates for '{state.Schema.Name}' entry '{entryKey}'.");
                    }
                }
                return candidate;
            }
            return ComputeStringHash(policy, id);
        }

        // MtxTypeGameSpecific.HASH32 mirrors its referenced MtxTypes row's HASH32, whether MtxTypes was patched or untouched.
        if (TryResolveForeignMtxHash32(state, rowBytes, loadedStates, registry, source, auxReadTables, out uint foreignHash32))
        {
            return foreignHash32;
        }

        throw new InvalidOperationException($"Cannot resolve MtxTypes.Type for '{entryKey}'. Supply a valid Type or explicit HASH32.");
    }

    private static bool TryResolveForeignMtxHash32(
        TableMergeState state,
        ReadOnlySpan<byte> rowBytes,
        Dictionary<string, TableMergeState> loadedStates,
        Dat64SchemaRegistry registry,
        IDat64Source source,
        Dictionary<string, Dat64Table> auxReadTables,
        out uint hash32)
    {
        hash32 = 0;
        if (state.Schema.TryResolveColumn("Type", out var type) && type is not null &&
            registry.TryGetTable("MtxTypes", out Dat64TableSchema? mtxSchema) &&
            mtxSchema is not null)
        {
            ulong mtxRow = BinaryPrimitives.ReadUInt64LittleEndian(rowBytes.Slice(type.Offset, 8));
            if (mtxRow != Dat64Table.NullForeignRow)
            {
                if (loadedStates.TryGetValue("MtxTypes", out TableMergeState? mtxState))
                {
                    if (mtxRow < (ulong)mtxState.Patcher.RowCount)
                    {
                        var bytes = mtxState.Patcher.GetFixedRowSpan((int)mtxRow);
                        hash32 = mtxSchema.Hash32Column is { } hash
                            ? BinaryPrimitives.ReadUInt32LittleEndian(bytes[hash.Offset..])
                            : PoeHashing.Hash32Seed0(ReadHashSource(mtxState, bytes, "Id"));
                        return true;
                    }
                }
                else if (TryGetReadOnlyStockTable("MtxTypes", source, loadedStates, auxReadTables) is { } stockMtx &&
                         mtxRow < (ulong)stockMtx.RowCount)
                {
                    if (mtxSchema.Hash32Column is { } hash)
                    {
                        hash32 = stockMtx.ReadUInt32((int)mtxRow, hash.Offset);
                        return true;
                    }
                    if (mtxSchema.PrimaryIdColumn is { } id)
                    {
                        hash32 = PoeHashing.Hash32Seed0(stockMtx.ReadString((int)mtxRow, id.Offset));
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static void ResolveDeferredMtxGameSpecificModifies(
        Dictionary<string, TableMergeState> loadedStates,
        Dat64SchemaRegistry registry,
        IDat64Source source,
        Dictionary<string, Dat64Table> auxReadTables,
        HashSet<int> deferredRows)
    {
        if (deferredRows.Count == 0 ||
            !loadedStates.TryGetValue("MtxTypeGameSpecific", out TableMergeState? gsState) ||
            gsState.Schema.Hash32Column is not { } gsH32Col)
        {
            return;
        }

        foreach (int row in deferredRows.Order())
        {
            byte[] rowBytes = gsState.Patcher.CloneRow(row);
            uint recomputed = ComputeAutoHash32(gsState, rowBytes, $"modify row {row}", loadedStates, registry, source, auxReadTables);
            Dat64TablePatcher.WriteUInt32(rowBytes, gsH32Col.Offset, recomputed);
            gsState.Patcher.UpdateRow(row, rowBytes);

            int editIdx = gsState.Edits.FindLastIndex(e => e.RowIndex == row);
            if (editIdx >= 0 && !gsState.Edits[editIdx].Columns.Contains(gsH32Col.Name, StringComparer.Ordinal))
            {
                var edit = gsState.Edits[editIdx];
                gsState.Edits[editIdx] = edit with { Columns = [.. edit.Columns, gsH32Col.Name] };
            }
        }

        deferredRows.Clear();
        gsState.IndexOccupiedHashes();
    }

    private static void ValidateFinalMtxTypeCoherence(
        Dictionary<string, TableMergeState> loadedStates,
        Dat64SchemaRegistry registry,
        IDat64Source source,
        Dictionary<string, Dat64Table> auxReadTables)
    {
        loadedStates.TryGetValue("MtxTypes", out TableMergeState? mtxState);
        loadedStates.TryGetValue("MtxTypeGameSpecific", out TableMergeState? gsState);

        bool mtxModified = mtxState is not null && mtxState.ModifiedRows.Count > 0;
        bool gsTouched = gsState is not null && (gsState.ModifiedRows.Count > 0 || gsState.Patcher.RowCount > gsState.StockTable.RowCount);
        if (!mtxModified && !gsTouched)
        {
            return;
        }

        if (!registry.TryGetTable("MtxTypeGameSpecific", out Dat64TableSchema? gsSchema) ||
            gsSchema is null ||
            !gsSchema.TryResolveColumn("Type", out Dat64ColumnSchema? typeCol) ||
            typeCol is null ||
            gsSchema.Hash32Column is not { } gsH32Col)
        {
            return;
        }

        if (gsState is not null)
        {
            for (int r = 0; r < gsState.Patcher.RowCount; r++)
            {
                ReadOnlySpan<byte> span = gsState.Patcher.GetFixedRowSpan(r);
                ulong typeIdx = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(typeCol.Offset, 8));
                bool rowTouched = gsState.ModifiedRows.Contains(r) || r >= gsState.StockTable.RowCount;
                bool targetModified = mtxModified && typeIdx != Dat64Table.NullForeignRow && typeIdx <= int.MaxValue &&
                    mtxState!.ModifiedRows.Contains((int)typeIdx);
                if (!rowTouched && !targetModified)
                {
                    continue;
                }

                CheckRow(r, span, gsState);
            }
            return;
        }

        if (TryGetReadOnlyStockTable("MtxTypeGameSpecific", source, loadedStates, auxReadTables) is { } stockGs &&
            stockGs.RowStride == gsSchema.RowStride &&
            mtxState is not null &&
            mtxState.Schema.Hash32Column is { } mtxH32Col)
        {
            for (int r = 0; r < stockGs.RowCount; r++)
            {
                ReadOnlySpan<byte> span = stockGs.GetRowSpan(r);
                ulong typeIdx = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(typeCol.Offset, 8));
                if (typeIdx == Dat64Table.NullForeignRow || typeIdx > int.MaxValue ||
                    !mtxState.ModifiedRows.Contains((int)typeIdx))
                {
                    continue;
                }

                uint expectedHash = BinaryPrimitives.ReadUInt32LittleEndian(mtxState.Patcher.GetFixedRowSpan((int)typeIdx).Slice(mtxH32Col.Offset, 4));
                uint actualHash = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(gsH32Col.Offset, 4));
                if (actualHash != expectedHash)
                {
                    throw new InvalidOperationException(
                        $"Modified MtxTypes[{typeIdx}].HASH32 (0x{expectedHash:X8}) leaves MtxTypeGameSpecific[{r}].HASH32 (0x{actualHash:X8}) stale. Update referencing MtxTypeGameSpecific rows or keep MtxTypes identity unchanged.");
                }
            }
        }

        void CheckRow(int gsRowIndex, ReadOnlySpan<byte> rowSpan, TableMergeState state)
        {
            ulong typeIdx = BinaryPrimitives.ReadUInt64LittleEndian(rowSpan.Slice(typeCol.Offset, 8));
            if (typeIdx == Dat64Table.NullForeignRow)
            {
                return;
            }

            if (!TryResolveForeignMtxHash32(state, rowSpan, loadedStates, registry, source, auxReadTables, out uint expectedHash))
            {
                throw new InvalidOperationException(
                    $"MtxTypeGameSpecific[{gsRowIndex}].Type references missing MtxTypes row {typeIdx}.");
            }

            uint actualHash = BinaryPrimitives.ReadUInt32LittleEndian(rowSpan.Slice(gsH32Col.Offset, 4));
            if (actualHash != expectedHash)
            {
                throw new InvalidOperationException(
                    $"MtxTypeGameSpecific[{gsRowIndex}].HASH32 (0x{actualHash:X8}) does not match referenced MtxTypes[{typeIdx}].HASH32 (0x{expectedHash:X8}).");
            }
        }
    }

    private static long ReadHash16(Dat64ColumnSchema column, ReadOnlySpan<byte> row) => column.Type switch
    {
        Dat64ColumnType.I32 => BinaryPrimitives.ReadInt32LittleEndian(row.Slice(column.Offset, sizeof(int))),
        Dat64ColumnType.U32 => BinaryPrimitives.ReadUInt32LittleEndian(row.Slice(column.Offset, sizeof(uint))),
        _ => BinaryPrimitives.ReadUInt16LittleEndian(row.Slice(column.Offset, sizeof(ushort))),
    };

    private static void WriteHash16(Dat64ColumnSchema column, Span<byte> row, ushort value)
    {
        switch (column.Type)
        {
            case Dat64ColumnType.I32:
                Dat64TablePatcher.WriteInt32(row, column.Offset, value);
                break;
            case Dat64ColumnType.U32:
                Dat64TablePatcher.WriteUInt32(row, column.Offset, value);
                break;
            default:
                Dat64TablePatcher.WriteUInt16(row, column.Offset, value);
                break;
        }
    }

    private static string ReadHashSource(TableMergeState state, ReadOnlySpan<byte> row, string name)
    {
        if (!state.Schema.TryResolveColumn(name, out var column) || column is not { Type: Dat64ColumnType.String, IsArray: false })
        {
            throw new InvalidOperationException($"Missing string hash source {state.Schema.Name}.{name}.");
        }
        return state.Patcher.ReadStringAtOffset(BinaryPrimitives.ReadUInt64LittleEndian(row[column.Offset..]));
    }

    private static uint ComputeStringHash(Dat64Hash32Policy policy, string input) => policy switch
    {
        Dat64Hash32Policy.Murmur2Utf8Seed0 => PoeHashing.Hash32Seed0(input),
        Dat64Hash32Policy.Murmur2Utf8SeedC58F1A7B => PoeHashing.Hash32Content(input),
        _ => throw new InvalidOperationException($"No verified string HASH32 policy for '{policy}'."),
    };

    private static string ReadPrimaryStringOrFallback(TableMergeState state, ReadOnlySpan<byte> rowBytes, string fallback)
    {
        if (state.Schema.PrimaryIdColumn is { } idCol)
        {
            ulong strOff = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(rowBytes.Slice(idCol.Offset, 8));
            string value = ReadStringFromPatcherSnapshot(state.Patcher, strOff);
            if (!string.IsNullOrEmpty(value))
            {
                return value;
            }
        }

        return fallback;
    }

    private static string ReadStringFromPatcherSnapshot(Dat64TablePatcher patcher, ulong varOffset) =>
        patcher.ReadStringAtOffset(varOffset);

    internal static ushort AllocateUniqueHash16(ushort candidate, HashSet<ushort> used, string tableName)
    {
        for (int attempt = 0; attempt <= ushort.MaxValue; attempt++)
        {
            ushort h = (ushort)((candidate + attempt) & 0xFFFF);
            if (h != 0 && used.Add(h))
            {
                return h;
            }
        }

        throw new InvalidOperationException($"Exhausted all 16-bit HASH16 values on table '{tableName}'.");
    }

    private static void EnforceUniqueColumnsOnAppend(
        TableMergeState state,
        ReadOnlySpan<byte> rowBytes,
        string modId,
        string entryKey)
    {
        if (state.Schema.PrimaryIdColumn is { } idCol)
        {
            ulong strOff = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(rowBytes.Slice(idCol.Offset, 8));
            string id = ReadStringFromPatcherSnapshot(state.Patcher, strOff);
            if (IsNodeTable(state.Schema.Name) && string.IsNullOrWhiteSpace(id))
            {
                throw new InvalidOperationException(
                    $"{state.Schema.Name}.{idCol.Name} must be nonblank while appending '{DiagnosticValue(entryKey)}' for mod '{DiagnosticValue(modId)}'.");
            }
            if (!string.IsNullOrEmpty(id) && !state.UsedPrimaryIds.Add(id))
            {
                throw new InvalidOperationException(
                    $"Duplicate {state.Schema.Name}.{idCol.Name} '{id}' while appending '{entryKey}' for mod '{modId}'.");
            }
        }

        foreach (Dat64ColumnSchema uniqCol in state.Schema.UniqueColumns)
        {
            if (state.Schema.CompositeUniqueColumns.Contains(uniqCol.Name, StringComparer.OrdinalIgnoreCase) ||
                uniqCol.IsArray || uniqCol.Type != Dat64ColumnType.ForeignRow)
            {
                continue;
            }

            ulong fk = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(rowBytes.Slice(uniqCol.Offset, 8));
            if (fk != Dat64Table.NullForeignRow)
            {
                if (!state.UsedUniqueForeignKeys.TryGetValue(uniqCol.Offset, out HashSet<ulong>? set))
                {
                    set = [];
                    state.UsedUniqueForeignKeys[uniqCol.Offset] = set;
                }

                if (!set.Add(fk))
                {
                    throw new InvalidOperationException(
                        $"Duplicate unique foreign key {state.Schema.Name}.{uniqCol.Name} = {fk} while appending '{entryKey}' for mod '{modId}'.");
                }
            }
        }
    }

    internal static IReadOnlyList<DeadStatDescriptionVariant> ResolveDescriptionVariants(DeadStatDescriptionSpec spec, int statCount)
    {
        if (spec.Variants.Count > 0)
        {
            return spec.Variants;
        }

        if (!string.IsNullOrWhiteSpace(spec.Template))
        {
            return
            [
                new DeadStatDescriptionVariant
                {
                    Condition = string.IsNullOrWhiteSpace(spec.Condition) ? BuildDefaultCondition(statCount) : spec.Condition,
                    Text = spec.Template,
                    Handlers = spec.Handlers,
                },
            ];
        }

        return [];
    }

    private static string ResolveStatDescriptionOutputPath(string modId, string? explicitPath, bool nodeMerge)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath) && !nodeMerge)
        {
            // Merges without node tables keep the path rule existing mods were written against.
            string normalized = explicitPath.Replace('\\', '/').Trim().TrimStart('/');
            // A file with the marker's name makes the host and shim refuse the whole cache. Windows drops trailing dots and spaces.
            if (normalized.Contains("..", StringComparison.Ordinal) || normalized.Contains(':', StringComparison.Ordinal) ||
                normalized.Split('/').Any(segment => segment.TrimEnd('.', ' ').Equals(OfflineNodeMarker, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException(
                    $"Unsafe StatDescriptions outputPath '{DiagnosticValue(explicitPath)}' in mod '{DiagnosticValue(modId)}'.");
            }

            return normalized;
        }

        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            string[] segments = explicitPath.Replace('\\', '/').Trim().Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length != 3 ||
                !segments[0].Equals("Metadata", StringComparison.OrdinalIgnoreCase) ||
                !segments[1].Equals("StatDescriptions", StringComparison.OrdinalIgnoreCase) ||
                !segments[2].EndsWith(".txt", StringComparison.OrdinalIgnoreCase) ||
                segments[2].Contains("..", StringComparison.Ordinal) ||
                segments[2].IndexOfAny([':', '*', '?', '"', '<', '>', '|']) >= 0 ||
                segments[2].Any(char.IsControl))
            {
                throw new InvalidOperationException(
                    $"Unsafe StatDescriptions outputPath '{DiagnosticValue(explicitPath)}' in mod '{DiagnosticValue(modId)}'. Use Metadata/StatDescriptions/<file>.txt.");
            }

            return $"Metadata/StatDescriptions/{segments[2]}";
        }

        var safeName = new StringBuilder(modId.Length);
        foreach (char c in modId)
        {
            safeName.Append(char.IsLetterOrDigit(c) || c is '_' or '-' ? char.ToLowerInvariant(c) : '_');
        }

        return $"Metadata/StatDescriptions/{safeName}_custom_stats.txt";
    }

    private static string ComputeHandshakeDigest(
        SortedDictionary<string, ContentTableRowMap> tables,
        List<GeneratedOverlayEntry> overlays)
    {
        var canonical = new StringBuilder();
        canonical.Append("content-row-map:v1\n");

        foreach (var (tableName, tbl) in tables)
        {
            canonical.Append("T:").Append(tableName)
                .Append('|').Append(tbl.StockRowCount.ToString(CultureInfo.InvariantCulture))
                .Append('|').Append(tbl.MergedRowCount.ToString(CultureInfo.InvariantCulture))
                .Append('|').Append(tbl.TableSha256).Append('\n');

            foreach (var (entryKey, entry) in tbl.Entries)
            {
                canonical.Append("E:").Append(tableName)
                    .Append(':').Append(entryKey)
                    .Append('|').Append(entry.ModId)
                    .Append('|').Append(entry.RowIndex.ToString(CultureInfo.InvariantCulture))
                    .Append('|').Append(entry.Hash32?.ToString("X8", CultureInfo.InvariantCulture) ?? "-")
                    .Append('|').Append(entry.Hash16?.ToString("X4", CultureInfo.InvariantCulture) ?? "-")
                    .Append('|').Append(entry.StockId ?? "-")
                    .Append('\n');
            }
        }

        foreach (GeneratedOverlayEntry ov in overlays.OrderBy(o => o.VirtualPath, StringComparer.Ordinal))
        {
            canonical.Append("O:").Append(ov.VirtualPath).Append('|').Append(ov.Sha256).Append('\n');
        }

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString()));
        return Convert.ToHexStringLower(hash);
    }

    private const string OfflineNodeMarker = ".offline-node-dat";

    private static void PublishMergeOutput(
        string outputDirectory,
        bool offlineNodeOutput,
        SortedDictionary<string, byte[]> mergedTables,
        SortedDictionary<string, byte[]> generatedOverlays,
        string rowMapJson)
    {
        string destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(outputDirectory));
        string? parent = Path.GetDirectoryName(destination);
        if (parent is null)
        {
            throw new InvalidOperationException("The DAT merge output path must not be a filesystem root.");
        }

        string lockKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(destination.ToUpperInvariant())));
        using var reservation = new Mutex(false, $"LECE-DatMerge-{lockKey}");
        try
        {
            if (!reservation.WaitOne(0))
            {
                throw new IOException("Another DAT merge is publishing to this output directory.");
            }
        }
        catch (AbandonedMutexException)
        {
            // The previous writer exited and this writer now owns the reservation.
        }

        try
        {
            if (offlineNodeOutput)
            {
                for (DirectoryInfo? directory = new(destination); directory is not null; directory = directory.Parent)
                {
                    if (directory.Name.Equals(".merged-cache", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException("Use an offline output directory outside the live .merged-cache.");
                    }

                    // A link or junction could name the live cache or stock data under another spelling.
                    if (directory.Exists && directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        throw new InvalidOperationException("Redirected offline output paths are not supported. Use a physical directory.");
                    }
                }

                Directory.CreateDirectory(parent);
                WriteOfflineNodeOutput(destination, parent, mergedTables, generatedOverlays, rowMapJson);
            }
            else
            {
                if (File.Exists(Path.Combine(destination, OfflineNodeMarker)))
                {
                    throw new InvalidOperationException("The output directory contains an offline node merge. Use a fresh output directory.");
                }

                WriteMergedCache(destination, mergedTables, generatedOverlays, rowMapJson);
            }
        }
        finally
        {
            reservation.ReleaseMutex();
        }
    }

    private static void WriteOfflineNodeOutput(
        string destination,
        string parent,
        SortedDictionary<string, byte[]> mergedTables,
        SortedDictionary<string, byte[]> generatedOverlays,
        string rowMapJson)
    {
        if (Directory.Exists(destination) && Directory.EnumerateFileSystemEntries(destination).Any())
        {
            throw new InvalidOperationException("Use a new or empty offline output directory outside the live .merged-cache.");
        }

        string staging = Path.Combine(parent, $".node-merge-{Guid.NewGuid():N}");
        try
        {
            WriteMergedCache(staging, mergedTables, generatedOverlays, rowMapJson);
            File.WriteAllText(Path.Combine(staging, OfflineNodeMarker), "Standalone node DAT output.\n");
            if (Directory.Exists(destination))
            {
                Directory.Delete(destination); // Fails if another writer has populated it.
            }
            Directory.Move(staging, destination);
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                Directory.Delete(staging, recursive: true);
            }
        }
    }

    private static void WriteMergedCache(
        string outputDirectory,
        SortedDictionary<string, byte[]> mergedTables,
        SortedDictionary<string, byte[]> generatedOverlays,
        string rowMapJson)
    {
        Directory.CreateDirectory(outputDirectory);

        foreach (var (tableName, bytes) in mergedTables)
        {
            string fullPath = Path.Combine(outputDirectory, "Data", $"{tableName}.datc64");
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            File.WriteAllBytes(fullPath, bytes);
        }

        foreach (var (virtualPath, bytes) in generatedOverlays)
        {
            string fullPath = Path.Combine(outputDirectory, virtualPath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            File.WriteAllBytes(fullPath, bytes);
        }

        File.WriteAllText(Path.Combine(outputDirectory, "content-row-map.json"), rowMapJson, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private sealed record ReservedRow(string ModId, string Table, string Key, int RowIndex, string? StockId);

    private sealed class LookupResolutionContext(
        IDat64Source source,
        Dat64SchemaRegistry registry,
        Dictionary<string, TableMergeState> loadedStates,
        Dictionary<string, Dat64Table> auxReadTables,
        Dictionary<(string Table, string Key), ReservedRow> reservedSymbols)
    {
        private readonly Dictionary<(string Table, bool Strict), Dictionary<string, int>> _cachedIdMaps = new();
        private int _predicateDepth;

        public void ValidateStockRowIndex(string? tableName, long row, string modId, string context)
        {
            if (row < 0 || tableName is null || !IsKnownRow(tableName, (ulong)row, stockOnly: true))
            {
                throw new InvalidOperationException(
                    $"Invalid stock row index {row} for '{DiagnosticValue(tableName ?? "unknown target")}' in mod '{DiagnosticValue(modId)}' ({DiagnosticValue(context)}). Use null for no reference or '$ref:Table:Key' for a mod row.");
            }
        }

        public bool IsKnownRow(string tableName, ulong row, bool stockOnly)
        {
            // A custom schema that omits the target still gets the bundled layout's stride check.
            if (TryGetReadOnlyStockTable(tableName, source, loadedStates, auxReadTables) is not { } target ||
                ((registry.TryGetTable(tableName, out Dat64TableSchema? schema) ||
                  Dat64SchemaRegistry.LoadDefault329().TryGetTable(tableName, out schema)) &&
                 target.RowStride != schema!.RowStride))
            {
                return false;
            }

            int rowCount = !stockOnly && loadedStates.TryGetValue(tableName, out TableMergeState? state)
                ? state.NextReservedRowIndex
                : target.RowCount;
            return row < (ulong)rowCount;
        }

        public int ResolveStockRowById(string tableName, string rowId, string modId, string context, bool requireExactStride)
        {
            if (!registry.TryGetTable(tableName, out Dat64TableSchema? schema) || schema is null)
            {
                throw new InvalidOperationException(
                    $"Unknown stock lookup table '{DiagnosticValue(tableName)}' in mod '{DiagnosticValue(modId)}' ({DiagnosticValue(context)}). Use a stock row index or supply the target table schema.");
            }

            string canonical = schema.Name;

            int separator = rowId.IndexOf('=', StringComparison.Ordinal);
            if (separator > 0 &&
                (schema.TryResolveColumn(rowId[..separator], out _) || rowId.Contains('&', StringComparison.Ordinal)))
            {
                Dat64Table stock = TryGetReadOnlyStockTable(canonical, source, loadedStates, auxReadTables)
                    ?? throw new FileNotFoundException($"Missing lookup table '{canonical}'.");
                loadedStates.TryGetValue(canonical, out var state);
                if (_predicateDepth >= 8)
                {
                    throw new InvalidOperationException($"Nested $lookup depth exceeded while resolving '$lookup:{canonical}:{rowId}' in mod '{modId}'.");
                }
                _predicateDepth++;
                try
                {
                    return ResolvePredicates(schema, stock, state, rowId, modId, context, reservedSymbols, this);
                }
                finally
                {
                    _predicateDepth--;
                }
            }

            if ((!requireExactStride || IsNodeTable(canonical)) &&
                loadedStates.TryGetValue(canonical, out TableMergeState? loadedState) &&
                loadedState.StockRowByPrimaryId.TryGetValue(rowId, out int loadedRow))
            {
                return ResolveIndexedStockId(loadedRow, canonical, rowId, requireExactStride);
            }

            Dat64Table? table = TryGetReadOnlyStockTable(canonical, source, loadedStates, auxReadTables);
            if (table is null)
            {
                throw new FileNotFoundException(
                    $"Stock lookup '$lookup:{canonical}:{DiagnosticValue(rowId)}' in mod '{DiagnosticValue(modId)}' ({DiagnosticValue(context)}) failed: stock table 'Data/{canonical}.datc64' was not found.",
                    $"Data/{canonical}.datc64");
            }

            if (requireExactStride && table.RowStride != schema.RowStride)
            {
                throw new InvalidOperationException(
                    $"Stock table '{canonical}' has stride {table.RowStride}, expected {schema.RowStride}, in mod '{DiagnosticValue(modId)}' ({DiagnosticValue(context)}).");
            }

            if (schema.PrimaryIdColumn is { } idCol)
            {
                var cacheKey = (canonical, requireExactStride);
                if (!_cachedIdMaps.TryGetValue(cacheKey, out Dictionary<string, int>? map))
                {
                    map = new Dictionary<string, int>(table.RowCount, StringComparer.OrdinalIgnoreCase);
                    for (int r = 0; r < table.RowCount; r++)
                    {
                        string id = ReadStockId(table, r, idCol.Offset, requireExactStride);
                        if (!string.IsNullOrEmpty(id))
                        {
                            AddStockId(map, id, r);
                        }
                    }

                    _cachedIdMaps[cacheKey] = map;
                }

                if (map.TryGetValue(rowId, out int found))
                {
                    return ResolveIndexedStockId(found, canonical, rowId, requireExactStride);
                }
            }

            // Fallback for join tables keyed by a unique foreignrow chain (e.g. CurrencyItems, MtxTypeGameSpecific, ItemisedVisualEffect).
            int fkRow = TryResolveRowByForeignKeyChain(schema, table, rowId, source, registry, loadedStates, auxReadTables, requireExactStride);
            if (fkRow >= 0)
            {
                return fkRow;
            }

            throw new InvalidOperationException(
                $"Unresolved stock lookup '$lookup:{canonical}:{DiagnosticValue(rowId)}' in mod '{DiagnosticValue(modId)}' ({DiagnosticValue(context)}).");
        }
    }

    private static void AddStockId(Dictionary<string, int> rows, string id, int row)
    {
        if (rows.TryGetValue(id, out int first))
        {
            // Keep the first index for legacy callers while marking ambiguity for node lookups.
            rows[id] = first >= 0 ? ~first : first;
        }
        else
        {
            rows.Add(id, row);
        }
    }

    private static int ResolveIndexedStockId(int row, string table, string id, bool strict) =>
        row >= 0 ? row : strict ? throw AmbiguousStockId(table, id) : ~row;

    private static InvalidOperationException AmbiguousStockId(string table, string id) =>
        new($"Ambiguous stock ID '{DiagnosticValue(id)}' in '{table}'; use a stock row index.");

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

    private sealed class TableMergeState
    {
        public Dat64TableSchema Schema { get; }
        public Dat64Table StockTable { get; }
        public Dat64TablePatcher Patcher { get; }
        public int NextReservedRowIndex { get; set; }
        public List<DatAppendEntry> ReservedAppends { get; } = [];
        public Dictionary<string, int> StockRowByPrimaryId { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> UsedPrimaryIds { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<uint> UsedHash32s { get; } = [];
        public HashSet<ushort> UsedHash16s { get; } = [];
        public Dat64ColumnSchema? PassiveGraphIdColumn { get; }
        public HashSet<ushort> UsedPassiveGraphIds { get; } = [];
        public HashSet<string> UsedMtxShortIds { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<int, HashSet<ulong>> UsedUniqueForeignKeys { get; } = [];
        public List<ContentModifiedRowEntry> Edits { get; } = [];
        public HashSet<int> ModifiedRows { get; } = [];
        public Dictionary<int, (int StockRow, HashSet<int> ReplacedOffsets)> NodeStockRows { get; } = [];
        public Dictionary<string, ContentRowMapEntry> RowMapEntries { get; } = new(StringComparer.Ordinal);
        public Dictionary<int, Dictionary<string, Dictionary<int, string>>> LocalizedRowOverrides { get; } = [];

        public void RecordLocalizedOverrides(int rowIndex, Dictionary<string, Dictionary<int, string>> normalized)
        {
            if (normalized.Count == 0)
            {
                return;
            }

            if (!LocalizedRowOverrides.TryGetValue(rowIndex, out var byLocale))
            {
                LocalizedRowOverrides[rowIndex] = byLocale = new(StringComparer.OrdinalIgnoreCase);
            }

            foreach (var (locale, cols) in normalized)
            {
                if (!byLocale.TryGetValue(locale, out var target))
                {
                    byLocale[locale] = target = [];
                }

                foreach (var (offset, value) in cols)
                {
                    target[offset] = value;
                }
            }
        }

        // Seed after all stock edits so modified identities are occupied and collisions on edited rows fail loudly.
        public void IndexOccupiedHashes()
        {
            if (Schema.Hash32Column is { } h32Col)
            {
                UsedHash32s.Clear();
                var editedH32 = Edits.Where(e => e.Columns.Contains(h32Col.Name, StringComparer.Ordinal))
                    .Select(e => e.RowIndex).ToHashSet();
                for (int r = 0; r < Patcher.RowCount; r++)
                {
                    if (!editedH32.Contains(r))
                    {
                        UsedHash32s.Add(BinaryPrimitives.ReadUInt32LittleEndian(Patcher.GetFixedRowSpan(r)[h32Col.Offset..]));
                    }
                }
                foreach (int r in editedH32.Order())
                {
                    uint h32 = BinaryPrimitives.ReadUInt32LittleEndian(Patcher.GetFixedRowSpan(r)[h32Col.Offset..]);
                    if (Schema.Policy.IsUniqueHash32 && !UsedHash32s.Add(h32))
                    {
                        throw new InvalidOperationException(
                            $"{Schema.Name}.HASH32 collision (0x{h32:X8}) after modifying row {r}.");
                    }
                    UsedHash32s.Add(h32);
                }
            }

            if (Schema.Hash16Column is { } h16Col)
            {
                UsedHash16s.Clear();
                var editedH16 = Edits.Where(e => e.Columns.Contains(h16Col.Name, StringComparer.Ordinal))
                    .Select(e => e.RowIndex).ToHashSet();
                for (int r = 0; r < Patcher.RowCount; r++)
                {
                    long h16 = ReadHash16(h16Col, Patcher.GetFixedRowSpan(r));
                    if (h16 is < 0 or > ushort.MaxValue)
                    {
                        throw new InvalidOperationException(
                            $"Stock {Schema.Name}.HASH16 is outside 0..65535 at row {r}.");
                    }
                    if (!editedH16.Contains(r) && h16 != 0)
                    {
                        UsedHash16s.Add((ushort)h16);
                    }
                }
                foreach (int r in editedH16.Order())
                {
                    long h16 = ReadHash16(h16Col, Patcher.GetFixedRowSpan(r));
                    if (h16 <= 0 || h16 > ushort.MaxValue)
                    {
                        throw new InvalidOperationException(
                            $"{Schema.Name}.HASH16 must be in 1..65535 after modifying row {r}.");
                    }
                    if (Schema.Policy.IsUniqueHash16 && !UsedHash16s.Add((ushort)h16))
                    {
                        throw new InvalidOperationException(
                            $"{Schema.Name}.HASH16 collision (0x{h16:X4}) after modifying row {r}.");
                    }
                    UsedHash16s.Add((ushort)h16);
                }
            }

            if (Schema.Name.Equals("MtxTypes", StringComparison.OrdinalIgnoreCase) &&
                StockTable.RowStride >= Dat64SchemaRegistry.MtxTypesShortIdOffset + 8 &&
                ModifiedRows.Count > 0)
            {
                UsedMtxShortIds.Clear();
                var editedShort = Schema.TryResolveColumn($"@{Dat64SchemaRegistry.MtxTypesShortIdOffset}", out var shortCol) && shortCol is not null
                    ? Edits.Where(e => e.Columns.Contains(shortCol.Name, StringComparer.Ordinal)).Select(e => e.RowIndex).ToHashSet()
                    : [];
                for (int r = 0; r < Patcher.RowCount; r++)
                {
                    if (editedShort.Contains(r)) continue;
                    string shortId = Patcher.ReadString(r, Dat64SchemaRegistry.MtxTypesShortIdOffset);
                    if (!string.IsNullOrEmpty(shortId)) UsedMtxShortIds.Add(shortId);
                }
                foreach (int r in editedShort.Order())
                {
                    string shortId = Patcher.ReadString(r, Dat64SchemaRegistry.MtxTypesShortIdOffset);
                    if (!string.IsNullOrEmpty(shortId) && !UsedMtxShortIds.Add(shortId))
                    {
                        throw new InvalidOperationException($"MtxTypes.__col18 ('{shortId}') collision after modifying row {r}.");
                    }
                }
            }

            if (ModifiedRows.Count > 0)
            {
                foreach (Dat64ColumnSchema uniqCol in Schema.UniqueColumns)
                {
                    if (Schema.CompositeUniqueColumns.Contains(uniqCol.Name, StringComparer.OrdinalIgnoreCase) ||
                        uniqCol.IsArray || uniqCol.Type != Dat64ColumnType.ForeignRow)
                    {
                        continue;
                    }
                    var set = UsedUniqueForeignKeys[uniqCol.Offset];
                    set.Clear();
                    var editedFk = Edits.Where(e => e.Columns.Contains(uniqCol.Name, StringComparer.Ordinal)).Select(e => e.RowIndex).ToHashSet();
                    for (int r = 0; r < Patcher.RowCount; r++)
                    {
                        if (editedFk.Contains(r)) continue;
                        ulong fk = BinaryPrimitives.ReadUInt64LittleEndian(Patcher.GetFixedRowSpan(r)[uniqCol.Offset..]);
                        if (fk != Dat64Table.NullForeignRow) set.Add(fk);
                    }
                    foreach (int r in editedFk.Order())
                    {
                        ulong fk = BinaryPrimitives.ReadUInt64LittleEndian(Patcher.GetFixedRowSpan(r)[uniqCol.Offset..]);
                        if (fk != Dat64Table.NullForeignRow && !set.Add(fk))
                        {
                            throw new InvalidOperationException($"Duplicate {Schema.Name}.{uniqCol.Name} (row {fk}) after modifying row {r}.");
                        }
                    }
                }
            }
        }

        public TableMergeState(Dat64TableSchema schema, Dat64Table stockTable)
        {
            Schema = schema;
            StockTable = stockTable;
            Patcher = new Dat64TablePatcher(stockTable);
            NextReservedRowIndex = stockTable.RowCount;

            if (schema.Name.Equals("PassiveSkills", StringComparison.OrdinalIgnoreCase))
            {
                if (!schema.TryResolveColumn("PassiveSkillGraphId", out var graphId) ||
                    graphId is not { Type: Dat64ColumnType.U16, IsArray: false, Offset: 48 })
                {
                    throw new InvalidOperationException("The 3.29 PassiveSkills schema must define PassiveSkillGraphId as a scalar U16 at offset 48.");
                }

                PassiveGraphIdColumn = graphId;
                for (int r = 0; r < stockTable.RowCount; r++)
                {
                    UsedPassiveGraphIds.Add(stockTable.ReadUInt16(r, graphId.Offset));
                }
            }

            if (schema.PrimaryIdColumn is { } idCol)
            {
                for (int r = 0; r < stockTable.RowCount; r++)
                {
                    string id = ReadStockId(stockTable, r, idCol.Offset, IsNodeTable(schema.Name));
                    if (!string.IsNullOrEmpty(id))
                    {
                        AddStockId(StockRowByPrimaryId, id, r);
                        UsedPrimaryIds.Add(id);
                    }
                }
            }

            if (schema.Name.Equals("MtxTypes", StringComparison.OrdinalIgnoreCase) &&
                stockTable.RowStride >= Dat64SchemaRegistry.MtxTypesShortIdOffset + 8)
            {
                for (int r = 0; r < stockTable.RowCount; r++)
                {
                    string shortId = stockTable.ReadString(r, Dat64SchemaRegistry.MtxTypesShortIdOffset);
                    if (!string.IsNullOrEmpty(shortId))
                    {
                        UsedMtxShortIds.Add(shortId);
                    }
                }
            }

            foreach (Dat64ColumnSchema uniqCol in schema.UniqueColumns)
            {
                if (uniqCol.IsArray || uniqCol.Type != Dat64ColumnType.ForeignRow)
                {
                    continue;
                }

                var set = new HashSet<ulong>();
                for (int r = 0; r < stockTable.RowCount; r++)
                {
                    if (stockTable.ReadForeignRow(r, uniqCol.Offset) is ulong fk)
                    {
                        set.Add(fk);
                    }
                }

                UsedUniqueForeignKeys[uniqCol.Offset] = set;
            }
        }
    }

    private sealed class ByteArraySequenceComparer : IEqualityComparer<byte[]>
    {
        public static readonly ByteArraySequenceComparer Instance = new();

        public bool Equals(byte[]? x, byte[]? y)
        {
            if (ReferenceEquals(x, y)) return true;
            if (x is null || y is null) return false;
            return x.AsSpan().SequenceEqual(y);
        }

        public int GetHashCode(byte[] obj)
        {
            var hc = new HashCode();
            hc.AddBytes(obj);
            return hc.ToHashCode();
        }
    }
}
