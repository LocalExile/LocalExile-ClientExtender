using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Addresses;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Sdk.Extend;
using LocalExile.Client.Sdk.Raw;

namespace LocalExile.Client.Host.Services;

/// <summary>
/// Result of mounting a Waypoint-built <c>Client/Mods/.merged-cache/</c> directory into <see cref="FileOverlayService"/>
/// and <see cref="ContentRegistry"/> during managed startup.
/// </summary>
public sealed record MergedCacheMountResult(
    bool Mounted,
    string MergedCacheDirectory,
    IReadOnlyList<string> MountedVirtualPaths,
    ContentRowMap? RowMap,
    IDisposable? OverlayHandle)
{
    /// <summary>SHA-256 digest of the mounted <see cref="RowMap"/>, if loaded.</summary>
    public string? ContentRowMapDigest => RowMap?.Digest;

    internal string? VerifiedAreaTableHash { get; init; }
}

/// <summary>
/// Layered file overlay service supporting virtual files, loose directories, and packed bundle overlays
/// with deterministic priority ordering, automatic UTF-16LE CRLF encoding for client text files,
/// and asset invalidation.
/// </summary>
public sealed class FileOverlayService : IFileOverlayService, IStockFileProvider, IGameDataDecompressor
{
    private sealed record VirtualFileLayer(long Id, string NormalizedPath, byte[] Bytes, string OwnerModId, int Priority);
    internal const int MaxAreaTableBytes = 64 << 20;
    internal const int MaxMemoryOverlayFileBytes = 24 * 1024 * 1024;
    internal const long MaxTotalMemoryOverlayBytes = 256L * 1024 * 1024;
    private const int MaxVirtualPathChars = 512;
    private const int MaxAreaSnapshotBytes = 256 << 20;
    private const string WorldAreasPath = "data/worldareas.datc64";
    private sealed record DirectoryLayer(long Id, string RootDirectory, string OwnerModId, int Priority, Dictionary<string, string> IndexedFiles,
        IReadOnlySet<string>? ExcludedNormalizedPaths = null, byte[]? ValidatedAreaBytes = null);
    private sealed record BundleEntrySlice(
        string NormalizedPath,
        long Offset,
        int Size,
        int? UncompressedSize = null,
        int? BlockCount = null,
        int? FormatVersion = null,
        int BlockSize = 0x40000,
        string? Sha256 = null);
    private sealed record BundleLayer(long Id, string BundlePath, string ManifestPath, string OwnerModId, int Priority, Dictionary<string, BundleEntrySlice> Entries);
    private sealed record SpriteRegistration(long Id, string OwnerModId, string SpriteName, string DdsPath, int X1, int Y1, int X2, int Y2);
    private sealed record TextPatchRegistration(long Id, string OwnerModId, string NormalizedPath, int Priority, Func<string, string> Patcher);

    private const string UiImagesVirtualPath = "art/uiimages1.txt";

    private readonly INativeBridge _bridge;
    private readonly string? _startupWorldAreasSha256;
    private readonly List<VirtualFileLayer> _virtualFiles = [];
    private readonly List<DirectoryLayer> _directories = [];
    private readonly List<BundleLayer> _bundles = [];
    private readonly List<SpriteRegistration> _sprites = [];
    private readonly List<TextPatchRegistration> _textPatches = [];
    private readonly Dictionary<string, byte[]> _memoryOverrides = new(StringComparer.Ordinal);
    private long _totalMemoryOverrideBytes;
    private readonly Lock _gate = new();
    private readonly Lock _publicationGate = new();
    private Dictionary<string, Func<byte[]?>> _resolvedIndex = new(StringComparer.Ordinal);
    private Dictionary<string, Func<bool>> _existsIndex = new(StringComparer.Ordinal);
    private long _nextLayerId = 1;
    private Func<byte[]?>? _uiImagesBaseReader;
    private Action<string, string, string>? _log;

    /// <summary>Optional hook notified whenever a virtual asset path is invalidated (used by <see cref="DatTableService"/>).</summary>
    internal event Action<string>? AssetInvalidated;

    internal void AttachLog(Action<string, string, string> log) => _log = log;

    /// <summary>Creates a new <see cref="FileOverlayService"/> wired to <paramref name="bridge"/>.</summary>
    public FileOverlayService(INativeBridge bridge)
    {
        _bridge = bridge;
        // Without every file hook armed the game may have read WorldAreas past the overlay, so no table is proven.
        if (bridge is NativeShimBridge { GameReadsOverlays: true } native)
        {
            try { _startupWorldAreasSha256 = HashAreaTable(native.ReadNativeOverlay(WorldAreasPath)); }
            catch (OverflowException) { }
        }
        _bridge.RegisterFileOverlayResolver(ResolveOverlayOnly);
        _bridge.SetFileOverlayKnownPaths([]);
    }

    internal bool IsEffectiveAreaTable(string expectedHash)
    {
        try
        {
            byte[]? bytes = _bridge is NativeShimBridge native
                ? native.ReadNativeOverlay(WorldAreasPath)
                : ResolveOverlayOnly(WorldAreasPath);
            return AreaTableHashMatches(HashAreaTable(bytes), expectedHash);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OverflowException)
        {
            return false;
        }
    }

    private static string? HashAreaTable(byte[]? bytes) =>
        bytes is null ? null : Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static bool AreaTableHashMatches(string? actual, string? expected) =>
        expected is not null && string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc/>
    public IDisposable RegisterDirectory(string rootDirectory, int priority = 0) =>
        RegisterDirectoryForMod("host", rootDirectory, priority);

    internal IDisposable RegisterDirectoryForMod(string ownerModId, string rootDirectory, int priority) =>
        RegisterDirectoryForMod(ownerModId, rootDirectory, priority, excludedNormalizedPaths: null);

    internal IDisposable RegisterDirectoryForMod(
        string ownerModId,
        string rootDirectory,
        int priority,
        IReadOnlySet<string>? excludedNormalizedPaths)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        string full = Path.GetFullPath(rootDirectory);
        if (IsOfflineNodeOutput(full))
        {
            return new ActionDisposable(() => { });
        }

        // A lower native layer may have won because this directory was unreadable at startup.
        if (_bridge is NativeShimBridge)
            excludedNormalizedPaths = new HashSet<string>(excludedNormalizedPaths ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase) { WorldAreasPath };
        Dictionary<string, string> indexed = IndexDirectory(full, excludedNormalizedPaths);
        return RegisterIndexedDirectory(ownerModId, full, priority, indexed, excludedNormalizedPaths);
    }

    private ActionDisposable RegisterIndexedDirectory(string ownerModId, string full, int priority,
        Dictionary<string, string> indexed, IReadOnlySet<string>? excludedNormalizedPaths, byte[]? validatedAreaBytes = null)
    {
        long id = Interlocked.Increment(ref _nextLayerId);
        var layer = new DirectoryLayer(id, full, ownerModId, priority, indexed, excludedNormalizedPaths, validatedAreaBytes);
        lock (_gate)
        {
            if (validatedAreaBytes is not null && validatedAreaBytes.Length > RemainingAreaBudget())
                throw new IOException("WorldAreas snapshot budget exceeded.");
            _directories.Add(layer);
            RebuildResolvedIndexLocked();
        }

        try
        {
            PublishKnownPaths();
        }
        catch
        {
            lock (_gate)
            {
                _directories.RemoveAll(l => l.Id == id);
                RebuildResolvedIndexLocked();
            }
            throw;
        }

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                _directories.RemoveAll(l => l.Id == id);
                RebuildResolvedIndexLocked();
            }

            PublishKnownPaths();
        });
    }

    private int RemainingAreaBudget() =>
        MaxAreaSnapshotBytes - _directories.Sum(d => d.ValidatedAreaBytes?.Length ?? 0);

    private byte[] ReadAreaTable(string path)
    {
        using var file = File.OpenRead(path);
        long length = file.Length;
        lock (_gate)
            if (length > MaxAreaTableBytes || length > RemainingAreaBudget())
                throw new IOException("WorldAreas snapshot budget exceeded.");
        byte[] bytes = new byte[(int)length];
        file.ReadExactly(bytes);
        if (file.ReadByte() != -1) throw new IOException("WorldAreas changed during validation.");
        return bytes;
    }

    private static bool IsOfflineNodeOutput(string directory) =>
        File.Exists(Path.Combine(directory, ".offline-node-dat"));

    /// <summary>
    /// Detects and mounts a <c>Client/Mods/.merged-cache/</c> directory during managed startup: registers all merged
    /// <c>.datc64</c> tables and Route A <c>Metadata/StatDescriptions/*.txt</c> overlays (excluding metadata
    /// <c>content-row-map.json</c> from game file overlays) and parses <c>content-row-map.json</c> into
    /// <paramref name="contentRegistry"/> when provided.
    /// </summary>
    public MergedCacheMountResult MountMergedCache(
        string mergedCacheDirectory,
        ContentRegistry? contentRegistry = null,
        int priority = 500,
        Action<string, string, string>? log = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mergedCacheDirectory);
        string fullDir = Path.GetFullPath(mergedCacheDirectory);
        if (!Directory.Exists(fullDir))
        {
            return new MergedCacheMountResult(false, fullDir, [], null, null);
        }

        if (IsOfflineNodeOutput(fullDir))
        {
            contentRegistry?.SetRowMap(null); // The caller has already dropped the previous cache's overlay.
            log?.Invoke("WARN", "content", $"'{fullDir}' is standalone node DAT output and cannot be mounted as a merged cache.");
            return new MergedCacheMountResult(false, fullDir, [], null, null);
        }

        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ContentRowMap.FileName,
            LocalExile.Client.Waypoint.LeceCacheBridge.MergeFingerprintFileName,
        };

        var ambiguous = new HashSet<string>(StringComparer.Ordinal);
        Dictionary<string, string> indexed = IndexDirectory(fullDir, excluded, ambiguous);
        ContentRowMap? rowMap = null;
        byte[]? validatedAreaBytes = null;
        string? verifiedAreaTableHash = null;
        bool malformedAreaDigest = false;
        string rowMapPath = Path.Combine(fullDir, ContentRowMap.FileName);
        if (File.Exists(rowMapPath))
        {
            try
            {
                rowMap = ContentRowMap.LoadFromFile(rowMapPath);
            }
            catch (JsonException ex) when (string.Equals(ex.Path, "$.areaRowsDigest", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(ex.Path, "$.areaTableBinding", StringComparison.OrdinalIgnoreCase))
            {
                log?.Invoke("WARN", "content", "The merged cache's area digest or its table binding is malformed (expected a string of 64 hex digits). " +
                    $"The area digest is withheld. {ClientHostRuntime.AreaCacheRebuildHint}");
                malformedAreaDigest = true;
                rowMap = LoadRowMapWithoutAreaDigest(rowMapPath);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or ArgumentException or UnauthorizedAccessException)
            {
                log?.Invoke("WARN", "content", $"Could not load the merged cache's content-row-map.json. {ClientHostRuntime.AreaCacheRebuildHint}");
            }
        }
        if (rowMap is not null)
        {
            var areaTables = rowMap.Tables?.Where(t => t.Key.Equals("WorldAreas", StringComparison.OrdinalIgnoreCase)).ToArray() ?? [];
            ContentTableMap? areas = areaTables.Length == 1 ? areaTables[0].Value : null;
            if (rowMap.AreaRowsDigest is { } digest)
            {
                // Verify the table against the row map summary regardless of the digest claim so a damaged table is
                // never mounted; only a verified table may be served once the cache advertises an area digest.
                bool areaHashValid = areas?.TableSha256 is { } areaHash && ClientHostRuntime.IsSha256Hex(areaHash);
                if (areaHashValid && !ambiguous.Contains(WorldAreasPath) &&
                    indexed.TryGetValue(WorldAreasPath, out string? areaPath))
                {
                    try
                    {
                        byte[] bytes = ReadAreaTable(areaPath);
                        if (DatTableService.MatchesAreaTable(bytes, areas!))
                        {
                            validatedAreaBytes = bytes;
                            verifiedAreaTableHash = areas!.TableSha256;
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Unreadable or oversized tables leave validatedAreaBytes null and are excluded below.
                    }
                }
                if (validatedAreaBytes is null)
                {
                    excluded.Add(WorldAreasPath);
                }
                bool isWellFormedDigest = ClientHostRuntime.IsSha256Hex(digest);
                bool bindingMatches = isWellFormedDigest && areaHashValid && areas is not null &&
                    rowMap.AreaTableBinding is { } binding &&
                    ComputeAreaTableBinding(digest, areas.TableSha256).Equals(binding, StringComparison.OrdinalIgnoreCase);
                if (validatedAreaBytes is null || !bindingMatches)
                {
                    string problem = isWellFormedDigest
                        ? "The merged cache's area digest does not match a valid WorldAreas table or has no matching table binding."
                        : "The merged cache's area digest is malformed (expected 64 hex digits).";
                    log?.Invoke("WARN", "content", $"{problem} {ClientHostRuntime.AreaCacheRebuildHint}");
                    rowMap = rowMap with { AreaRowsDigest = null };
                }
                else if (_bridge is NativeShimBridge && !AreaTableHashMatches(_startupWorldAreasSha256, verifiedAreaTableHash))
                {
                    // The cache itself is valid, so rebuilding it would not help.
                    log?.Invoke("WARN", "content", _bridge is NativeShimBridge { GameReadsOverlays: false }
                        ? "The area digest is withheld: the client's file hooks are not all armed, so the WorldAreas table the game loaded cannot be confirmed."
                        : _startupWorldAreasSha256 is null
                        ? "The area digest is withheld: the merged WorldAreas table was missing or could not be read when the client started, " +
                          "so it is not used this session. Restart the client."
                        : "The area digest is withheld: the WorldAreas table the game loaded at startup is not the one in the merged cache. " +
                          "Remove any other overlay that replaces WorldAreas and restart the client after the cache changes.");
                    rowMap = rowMap with { AreaRowsDigest = null };
                }
            }
            else if (!malformedAreaDigest && areas is not null && areas.MergedRowCount > areas.StockRowCount)
            {
                log?.Invoke("WARN", "content", "The merged cache lists appended WorldAreas rows but has no area digest. " +
                    ClientHostRuntime.AreaCacheRebuildHint);
            }
        }
        else if (!File.Exists(rowMapPath) && indexed.ContainsKey(WorldAreasPath))
        {
            log?.Invoke("WARN", "content", $"The merged cache has WorldAreas but is missing {ContentRowMap.FileName}. " +
                ClientHostRuntime.AreaCacheRebuildHint);
        }

        // Never let a managed disk reader replace a missing or different native startup snapshot.
        if (_bridge is NativeShimBridge && !AreaTableHashMatches(_startupWorldAreasSha256, verifiedAreaTableHash))
        {
            validatedAreaBytes = null;
            verifiedAreaTableHash = null;
            excluded.Add(WorldAreasPath);
        }
        if (excluded.Contains(WorldAreasPath)) indexed.Remove(WorldAreasPath);

        if (indexed.Count == 0 && rowMap is null)
        {
            return new MergedCacheMountResult(false, fullDir, [], null, null);
        }

        string[] mountedPaths = [.. indexed.Keys.OrderBy(p => p, StringComparer.Ordinal)];
        log?.Invoke(
            "INFO",
            "content",
            $"Mounted .merged-cache from '{fullDir}' during managed startup ({mountedPaths.Length} overlay file(s), digest={(rowMap?.Digest is not { } cacheDigest ? "<none>" : ClientHostRuntime.IsSha256Hex(cacheDigest) ? cacheDigest : "<invalid>")}).");

        IDisposable? overlayHandle = indexed.Count > 0
            ? RegisterIndexedDirectory("__merged-cache", fullDir, priority, indexed, excluded, validatedAreaBytes)
            : null;
        contentRegistry?.SetRowMap(rowMap);
        return new MergedCacheMountResult(
            Mounted: true,
            MergedCacheDirectory: fullDir,
            MountedVirtualPaths: mountedPaths,
            RowMap: rowMap,
            OverlayHandle: overlayHandle) { VerifiedAreaTableHash = verifiedAreaTableHash };
    }

    // A malformed area digest costs only the area claim: the other tables' symbols and the cache digest still load.
    private static ContentRowMap? LoadRowMapWithoutAreaDigest(string rowMapPath)
    {
        try
        {
            // Same leniency as ContentRowMap.Parse. Enumerate properties instead of building a JsonObject so that
            // duplicate root area fields (which JsonObject cannot hold) are dropped with the malformed claim.
            var lenient = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(rowMapPath), lenient);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            using var filtered = new MemoryStream();
            using (var writer = new Utf8JsonWriter(filtered))
            {
                writer.WriteStartObject();
                foreach (JsonProperty property in document.RootElement.EnumerateObject())
                {
                    if (property.Name.Equals("areaRowsDigest", StringComparison.OrdinalIgnoreCase) ||
                        property.Name.Equals("areaTableBinding", StringComparison.OrdinalIgnoreCase))
                        continue;
                    property.WriteTo(writer);
                }
                writer.WriteEndObject();
            }
            return ContentRowMap.Parse(Encoding.UTF8.GetString(filtered.ToArray()));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static string ComputeAreaTableBinding(string digest, string tableHash) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes($"{digest.ToLowerInvariant()}\n{tableHash.ToLowerInvariant()}")));

    /// <inheritdoc/>
    public IDisposable RegisterVirtualFile(string virtualPath, ReadOnlyMemory<byte> rawBytes, int priority = 100) =>
        RegisterVirtualFileForMod("host", virtualPath, rawBytes, priority);

    internal IDisposable RegisterVirtualFileForMod(string ownerModId, string virtualPath, ReadOnlyMemory<byte> rawBytes, int priority)
    {
        string normalized = ClientTextEncoding.NormalizeVirtualPath(virtualPath);
        long id = Interlocked.Increment(ref _nextLayerId);
        var layer = new VirtualFileLayer(id, normalized, rawBytes.ToArray(), ownerModId, priority);
        lock (_gate)
        {
            _virtualFiles.Add(layer);
            RebuildResolvedIndexLocked();
        }

        PublishKnownPaths();

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                _virtualFiles.RemoveAll(l => l.Id == id);
                RebuildResolvedIndexLocked();
            }

            PublishKnownPaths();
        });
    }

    /// <inheritdoc/>
    public IDisposable RegisterVirtualTextFile(string virtualPath, string text, int priority = 100) =>
        RegisterVirtualTextFileForMod("host", virtualPath, text, priority);

    internal IDisposable RegisterVirtualTextFileForMod(string ownerModId, string virtualPath, string text, int priority)
    {
        ArgumentNullException.ThrowIfNull(text);
        byte[] encoded = ClientTextEncoding.EncodeTextForPath(virtualPath, text);
        return RegisterVirtualFileForMod(ownerModId, virtualPath, encoded, priority);
    }

    /// <inheritdoc/>
    public IDisposable RegisterBundle(string bundlePath, string manifestPath, int priority = -10) =>
        RegisterBundleForMod("host", bundlePath, manifestPath, priority);

    internal IDisposable RegisterBundleForMod(string ownerModId, string bundlePath, string manifestPath, int priority)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bundlePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(manifestPath);
        Dictionary<string, BundleEntrySlice> entries = ParseBundleManifest(manifestPath);
        long id = Interlocked.Increment(ref _nextLayerId);
        var layer = new BundleLayer(id, Path.GetFullPath(bundlePath), Path.GetFullPath(manifestPath), ownerModId, priority, entries);
        lock (_gate)
        {
            _bundles.Add(layer);
            RebuildResolvedIndexLocked();
        }

        PublishKnownPaths();

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                _bundles.RemoveAll(l => l.Id == id);
                RebuildResolvedIndexLocked();
            }

            PublishKnownPaths();
        });
    }

    /// <inheritdoc/>
    public bool Exists(string virtualPath)
    {
        string normalized = ClientTextEncoding.NormalizeVirtualPath(virtualPath);
        Dictionary<string, Func<bool>> existsIndex = Volatile.Read(ref _existsIndex);
        if (existsIndex.TryGetValue(normalized, out Func<bool>? probe))
        {
            if (probe())
            {
                return true;
            }
        }

        return (normalized == WorldAreasPath && _startupWorldAreasSha256 is not null) || _bridge.HasStockGameFile(normalized);
    }

    /// <inheritdoc/>
    public IReadOnlyList<string> EnumerateFiles(string? virtualPrefix = null)
    {
        Dictionary<string, Func<byte[]?>> index = Volatile.Read(ref _resolvedIndex);
        if (index.Count == 0)
        {
            return [];
        }

        string prefix = string.IsNullOrWhiteSpace(virtualPrefix)
            ? string.Empty
            : ClientTextEncoding.NormalizeVirtualPath(virtualPrefix);

        var matches = new List<string>();
        foreach (string key in index.Keys)
        {
            if (prefix.Length == 0 || key.StartsWith(prefix, StringComparison.Ordinal))
            {
                matches.Add(key);
            }
        }

        matches.Sort(StringComparer.Ordinal);
        return matches;
    }

    /// <inheritdoc/>
    public IDisposable RegisterSprite(
        string spriteName,
        string ddsPath,
        int x1 = 0,
        int y1 = 0,
        int x2 = 0,
        int y2 = 0,
        int width = 0,
        int height = 0) =>
        RegisterSpriteForMod("host", spriteName, ddsPath, x1, y1, x2, y2, width, height);

    internal IDisposable RegisterSpriteForMod(
        string ownerModId,
        string spriteName,
        string ddsPath,
        int x1 = 0,
        int y1 = 0,
        int x2 = 0,
        int y2 = 0,
        int width = 0,
        int height = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(spriteName);
        ArgumentException.ThrowIfNullOrWhiteSpace(ddsPath);

        int resolvedX2 = x2;
        int resolvedY2 = y2;
        if (resolvedX2 == 0 && width > 0)
        {
            resolvedX2 = x1 + width - 1;
        }

        if (resolvedY2 == 0 && height > 0)
        {
            resolvedY2 = y1 + height - 1;
        }

        long id = Interlocked.Increment(ref _nextLayerId);
        var reg = new SpriteRegistration(id, ownerModId, spriteName.Trim(), ddsPath.Trim().Replace('\\', '/'), x1, y1, resolvedX2, resolvedY2);
        lock (_gate)
        {
            _sprites.Add(reg);
            RebuildResolvedIndexLocked();
        }

        PublishKnownPaths();
        _bridge.InvalidateCachedAsset(UiImagesVirtualPath);

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                _sprites.RemoveAll(s => s.Id == id);
                RebuildResolvedIndexLocked();
            }

            PublishKnownPaths();
            _bridge.InvalidateCachedAsset(UiImagesVirtualPath);
        });
    }

    /// <inheritdoc/>
    public IDisposable RegisterTextPatch(string virtualPath, Func<string, string> patcher, int priority = 0) =>
        RegisterTextPatchForMod("host", virtualPath, patcher, priority);

    internal IDisposable RegisterTextPatchForMod(string ownerModId, string virtualPath, Func<string, string> patcher, int priority = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);
        ArgumentNullException.ThrowIfNull(patcher);

        string normalized = ClientTextEncoding.NormalizeVirtualPath(virtualPath);
        long id = Interlocked.Increment(ref _nextLayerId);
        var reg = new TextPatchRegistration(id, ownerModId, normalized, priority, patcher);
        lock (_gate)
        {
            _textPatches.Add(reg);
            RebuildResolvedIndexLocked();
        }

        PublishKnownPaths();
        _bridge.InvalidateCachedAsset(normalized);

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                _textPatches.RemoveAll(p => p.Id == id);
                RebuildResolvedIndexLocked();
            }

            PublishKnownPaths();
            _bridge.InvalidateCachedAsset(normalized);
        });
    }

    /// <inheritdoc/>
    public byte[]? ReadAllBytes(string virtualPath)
    {
        string normalized = ClientTextEncoding.NormalizeVirtualPath(virtualPath);
        byte[]? bytes = ResolveOverlayOnly(normalized);
        if (bytes is null && normalized == WorldAreasPath && _startupWorldAreasSha256 is not null && _bridge is NativeShimBridge native)
        {
            try { bytes = native.ReadNativeOverlay(normalized); }
            catch (OverflowException) { return null; }
        }
        return bytes ?? _bridge.ReadStockGameFile(normalized);
    }

    /// <inheritdoc/>
    public byte[]? ReadStockGameFile(string virtualPath)
    {
        string normalized = NativeShimBridge.NormalizeAndValidateVirtualPath(virtualPath);
        return _bridge.ReadStockGameFile(normalized);
    }

    /// <inheritdoc/>
    public bool CanDecompressOodle => _bridge.SupportsOodleDecompress;

    /// <inheritdoc/>
    public void DecompressOodle(ReadOnlySpan<byte> compressed, Span<byte> output)
    {
        // INativeBridge.DecompressOodle validates sizes by contract (mods can call this interface directly).
        if (!_bridge.SupportsOodleDecompress)
        {
            throw new NotSupportedException("Oodle decompression is not available on this client.");
        }

        _bridge.DecompressOodle(compressed, output);
    }

    /// <inheritdoc/>
    public string? ReadAllText(string virtualPath)
    {
        byte[]? bytes = ReadAllBytes(virtualPath);
        return bytes is null ? null : ClientTextEncoding.DecodeText(bytes);
    }

    /// <summary>
    /// Validates and canonicalizes a virtual overlay path, rejecting traversal segments, leading slashes,
    /// leading/trailing whitespace, drive letters/colons, NUL/control characters, and empty segments.
    /// </summary>
    public static bool TryValidateMemoryOverlayPath(string? virtualPath, out string normalizedPath, out string error)
    {
        normalizedPath = string.Empty;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(virtualPath))
        {
            error = "missing_virtual_path";
            return false;
        }

        if (virtualPath.Length > MaxVirtualPathChars)
        {
            error = "virtual_path_too_long";
            return false;
        }

        if (char.IsWhiteSpace(virtualPath[0]) || char.IsWhiteSpace(virtualPath[^1]))
        {
            error = "invalid_virtual_path";
            return false;
        }

        foreach (char c in virtualPath)
        {
            if (c == '\0' || c < 0x20 || c == 0x7F || char.IsControl(c) || c == ':')
            {
                error = "invalid_virtual_path";
                return false;
            }
        }

        if (virtualPath[0] is '/' or '\\')
        {
            error = "invalid_virtual_path";
            return false;
        }

        string replaced = virtualPath.Replace('\\', '/');
        if (!ValidateVirtualPathSegments(replaced))
        {
            error = "invalid_virtual_path";
            return false;
        }

        string candidate = ClientTextEncoding.NormalizeVirtualPath(replaced);
        if (string.IsNullOrEmpty(candidate) ||
            char.IsWhiteSpace(candidate[0]) ||
            char.IsWhiteSpace(candidate[^1]) ||
            candidate[0] is '/' or '\\')
        {
            error = "invalid_virtual_path";
            return false;
        }

        foreach (char c in candidate)
        {
            if (c == '\0' || c < 0x20 || c == 0x7F || char.IsControl(c) || c == ':')
            {
                error = "invalid_virtual_path";
                return false;
            }
        }

        if (!ValidateVirtualPathSegments(candidate))
        {
            error = "invalid_virtual_path";
            return false;
        }

        normalizedPath = candidate;
        return true;
    }

    private static bool ValidateVirtualPathSegments(string path)
    {
        string[] segments = path.Split('/');
        if (segments.Length == 0)
        {
            return false;
        }

        foreach (string seg in segments)
        {
            string trimmed = seg.Trim();
            if (seg.Length == 0 || trimmed.Length == 0 || trimmed is "." or "..")
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Stores or replaces an in-memory live overlay file with highest precedence over <c>.merged-cache/</c>,
    /// mod virtual files, and stock bundles. Enforces per-file and total memory caps.
    /// </summary>
    public string SetMemoryOverlayFile(string virtualPath, byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (!TryValidateMemoryOverlayPath(virtualPath, out string normalized, out string err))
        {
            throw new ArgumentException($"Invalid virtual path '{virtualPath}' ({err}).", nameof(virtualPath));
        }

        if (bytes.Length > MaxMemoryOverlayFileBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(bytes), $"Memory overlay file exceeds {MaxMemoryOverlayFileBytes} byte limit.");
        }

        byte[] copy = (byte[])bytes.Clone();
        lock (_gate)
        {
            long prevLen = _memoryOverrides.TryGetValue(normalized, out byte[]? existing) ? existing.Length : 0L;
            long nextTotal = _totalMemoryOverrideBytes - prevLen + copy.Length;
            if (nextTotal > MaxTotalMemoryOverlayBytes)
            {
                throw new InvalidOperationException($"Total memory overlay budget ({MaxTotalMemoryOverlayBytes} bytes) exceeded.");
            }

            _memoryOverrides[normalized] = copy;
            _totalMemoryOverrideBytes = nextTotal;
            RebuildResolvedIndexLocked();
        }

        PublishKnownPaths();
        return normalized;
    }

    /// <summary>Removes an in-memory live overlay file if present. Returns <c>true</c> if an entry was removed.</summary>
    public bool RemoveMemoryOverlayFile(string virtualPath, out string normalizedPath)
    {
        if (!TryValidateMemoryOverlayPath(virtualPath, out normalizedPath, out string err))
        {
            throw new ArgumentException($"Invalid virtual path '{virtualPath}' ({err}).", nameof(virtualPath));
        }

        bool removed;
        lock (_gate)
        {
            if (_memoryOverrides.Remove(normalizedPath, out byte[]? existing))
            {
                _totalMemoryOverrideBytes = Math.Max(0L, _totalMemoryOverrideBytes - existing.Length);
                RebuildResolvedIndexLocked();
                removed = true;
            }
            else
            {
                removed = false;
            }
        }

        if (removed)
        {
            PublishKnownPaths();
        }

        return removed;
    }

    /// <summary>Per-path refusal record returned when <c>nm_files_invalidate</c> returns a non-OK <see cref="NmStatus"/>.</summary>
    public readonly record struct OverlayPathInvalidationResult(string VirtualPath, NmStatus Status);

    /// <summary>Aggregate result of invalidating one or more virtual overlay paths via <c>nm_files_invalidate</c>.</summary>
    public sealed record OverlayInvalidationBatchResult(
        int ReloadedCount,
        IReadOnlyList<OverlayPathInvalidationResult> RefusedPaths)
    {
        /// <summary><c>true</c> when every requested path invalidated cleanly with <see cref="NmStatus.Ok"/>.</summary>
        public bool AllSucceeded => RefusedPaths.Count == 0;

        /// <summary>First non-OK status encountered, or <see cref="NmStatus.Ok"/> when all paths succeeded.</summary>
        public NmStatus AggregateStatus => RefusedPaths.Count == 0 ? NmStatus.Ok : RefusedPaths[0].Status;
    }

    /// <summary>Invalidates a single virtual overlay path in both the file overlay cache and native engine (<c>nm_files_invalidate</c>).</summary>
    public NmStatus InvalidateOverlayPath(string virtualPath)
    {
        string normalized = ClientTextEncoding.NormalizeVirtualPath(virtualPath);
        RefreshDirectoryIndexesIfNeeded();
        NmStatus status = _bridge.InvalidateCachedAssetWithStatus(normalized);
        if (status == NmStatus.Ok)
        {
            AssetInvalidated?.Invoke(normalized);
        }

        return status;
    }

    /// <summary>Refreshes loose-directory overlay indexes once, then invalidates each listed virtual path via <c>nm_files_invalidate</c>.</summary>
    public OverlayInvalidationBatchResult InvalidateOverlayPaths(IReadOnlyList<string> virtualPaths)
    {
        ArgumentNullException.ThrowIfNull(virtualPaths);
        RefreshDirectoryIndexesIfNeeded();

        int reloadedCount = 0;
        List<OverlayPathInvalidationResult>? refused = null;
        foreach (string virtualPath in virtualPaths)
        {
            string normalized = ClientTextEncoding.NormalizeVirtualPath(virtualPath);
            NmStatus status = _bridge.InvalidateCachedAssetWithStatus(normalized);
            if (status == NmStatus.Ok)
            {
                reloadedCount++;
                AssetInvalidated?.Invoke(normalized);
            }
            else
            {
                refused ??= [];
                refused.Add(new OverlayPathInvalidationResult(normalized, status));
            }
        }

        return new OverlayInvalidationBatchResult(
            reloadedCount,
            refused is null ? Array.Empty<OverlayPathInvalidationResult>() : refused);
    }

    /// <summary>
    /// Refreshes loose-directory overlay indexes once and invalidates every active overlay path
    /// (in-memory overrides, virtual files, loose-directory files, and bundle overlays) via <c>nm_files_invalidate</c>
    /// (<c>0x1010560</c>), avoiding <c>files.hot_reload_all</c> (<c>0x1011270</c>) which self-deadlocks inside <c>pass_a</c>.
    /// </summary>
    public OverlayInvalidationBatchResult InvalidateAllOverlays()
    {
        bool refreshed;
        string[] paths;
        lock (_gate)
        {
            refreshed = RefreshDirectoryIndexesLocked();
            Dictionary<string, Func<byte[]?>> index = Volatile.Read(ref _resolvedIndex);
            paths = new string[index.Count];
            index.Keys.CopyTo(paths, 0);
        }

        if (refreshed)
        {
            PublishKnownPaths();
        }

        int reloadedCount = 0;
        List<OverlayPathInvalidationResult>? refused = null;
        foreach (string path in paths)
        {
            NmStatus status = _bridge.InvalidateCachedAssetWithStatus(path);
            if (status == NmStatus.Ok)
            {
                reloadedCount++;
                AssetInvalidated?.Invoke(path);
            }
            else
            {
                refused ??= [];
                refused.Add(new OverlayPathInvalidationResult(path, status));
            }
        }

        return new OverlayInvalidationBatchResult(
            reloadedCount,
            refused is null ? Array.Empty<OverlayPathInvalidationResult>() : refused);
    }

    /// <summary>Invokes the native engine's full hot-reload routine (<c>nm_files_hot_reload_all</c>, <c>0x1011270</c>).</summary>
    public NmStatus HotReloadAll() => _bridge.HotReloadAllAssets();

    /// <inheritdoc/>
    public void Invalidate(string virtualPath) => _ = InvalidateOverlayPath(virtualPath);

    private void RefreshDirectoryIndexesIfNeeded()
    {
        bool refreshed;
        lock (_gate)
        {
            refreshed = RefreshDirectoryIndexesLocked();
        }

        if (refreshed)
        {
            PublishKnownPaths();
        }
    }

    private bool RefreshDirectoryIndexesLocked()
    {
        if (_directories.Count == 0)
        {
            return false;
        }

        for (int i = 0; i < _directories.Count; i++)
        {
            DirectoryLayer d = _directories[i];
            _directories[i] = d with { IndexedFiles = IndexDirectory(d.RootDirectory, d.ExcludedNormalizedPaths) };
        }

        RebuildResolvedIndexLocked();
        return true;
    }

    /// <inheritdoc/>
    public IReadOnlyList<FileOverlayEntry> GetRegisteredOverlays()
    {
        var result = new List<FileOverlayEntry>();
        lock (_gate)
        {
            foreach (VirtualFileLayer vf in _virtualFiles)
            {
                result.Add(new FileOverlayEntry(vf.NormalizedPath, FileOverlaySourceKind.VirtualFile, vf.OwnerModId, vf.Priority));
            }

            foreach (DirectoryLayer dir in _directories)
            {
                result.Add(new FileOverlayEntry("*", FileOverlaySourceKind.LooseDirectory, dir.OwnerModId, dir.Priority, dir.RootDirectory));
            }

            foreach (BundleLayer b in _bundles)
            {
                foreach (string path in b.Entries.Keys)
                {
                    result.Add(new FileOverlayEntry(path, FileOverlaySourceKind.BundleOverlay, b.OwnerModId, b.Priority, b.BundlePath));
                }
            }
        }

        return result;
    }

    private byte[]? ResolveOverlayOnly(string virtualPath)
    {
        string normalized = ClientTextEncoding.NormalizeVirtualPath(virtualPath);
        Dictionary<string, Func<byte[]?>> index = Volatile.Read(ref _resolvedIndex);
        return index.TryGetValue(normalized, out Func<byte[]?>? reader) ? reader() : null;
    }

    private void PublishKnownPaths()
    {
        // Publish the newest immutable snapshot before returning, even if another writer overtook us.
        lock (_publicationGate)
        {
            _bridge.SetFileOverlayKnownPaths(Volatile.Read(ref _resolvedIndex).Keys);
        }
    }

    private void RebuildResolvedIndexLocked()
    {
        var winners = new Dictionary<string, (int Priority, int KindRank, long Id, Func<byte[]?> Reader, Func<bool> ExistsProbe)>(StringComparer.Ordinal);

        void Consider(string normalizedPath, int priority, int kindRank, long id, Func<byte[]?> reader, Func<bool> existsProbe)
        {
            if (winners.TryGetValue(normalizedPath, out var existing))
            {
                int p = priority.CompareTo(existing.Priority);
                if (p < 0) return;
                if (p == 0)
                {
                    int k = kindRank.CompareTo(existing.KindRank);
                    if (k < 0) return;
                    if (k == 0 && id < existing.Id) return;
                }
            }

            winners[normalizedPath] = (priority, kindRank, id, reader, existsProbe);
        }

        foreach (BundleLayer bundle in _bundles)
        {
            if (!File.Exists(bundle.BundlePath))
            {
                continue;
            }

            string bundlePath = bundle.BundlePath;
            foreach (KeyValuePair<string, BundleEntrySlice> kv in bundle.Entries)
            {
                BundleEntrySlice slice = kv.Value;
                Consider(kv.Key, bundle.Priority, 1, bundle.Id, () => ReadBundleSlice(bundlePath, slice), () => File.Exists(bundlePath));
            }
        }

        foreach (DirectoryLayer dir in _directories)
        {
            if (dir.ValidatedAreaBytes is { } bytes)
                Consider(WorldAreasPath, dir.Priority, 2, dir.Id, () => (byte[])bytes.Clone(), static () => true);
            foreach (KeyValuePair<string, string> kv in dir.IndexedFiles)
            {
                string diskPath = kv.Value;
                if (kv.Key == WorldAreasPath && dir.ValidatedAreaBytes is not null) continue;
                Consider(kv.Key, dir.Priority, 2, dir.Id, () => File.Exists(diskPath) ? File.ReadAllBytes(diskPath) : null, () => File.Exists(diskPath));
            }
        }

        foreach (VirtualFileLayer vf in _virtualFiles)
        {
            byte[] captured = vf.Bytes;
            Consider(vf.NormalizedPath, vf.Priority, 3, vf.Id, () => (byte[])captured.Clone(), static () => true);
        }

        _uiImagesBaseReader = winners.TryGetValue(UiImagesVirtualPath, out var uiImagesBase) ? uiImagesBase.Reader : null;

        // Compose dynamically registered UI sprites into virtual art/uiimages1.txt (UTF-16LE No-BOM CRLF).
        if (_sprites.Count > 0)
        {
            SpriteRegistration[] spriteSnapshot = [.. _sprites];
            Func<byte[]?>? baseReader = winners.TryGetValue(UiImagesVirtualPath, out var existingUiImages)
                ? existingUiImages.Reader
                : null;
            Func<byte[]?> mergedSpriteReader = () => BuildMergedUiImagesBytes(baseReader, spriteSnapshot);
            winners[UiImagesVirtualPath] = (int.MaxValue - 1, 4, long.MaxValue - 1, mergedSpriteReader, static () => true);
        }

        // Layer composable multi-mod text patches on top of whichever base source (overlay or stock) exists.
        if (_textPatches.Count > 0)
        {
            foreach (IGrouping<string, TextPatchRegistration> group in _textPatches.GroupBy(p => p.NormalizedPath, StringComparer.Ordinal))
            {
                string targetPath = group.Key;
                TextPatchRegistration[] orderedPatches = [.. group.OrderBy(p => p.Priority).ThenBy(p => p.Id)];
                Func<byte[]?>? baseReader = winners.TryGetValue(targetPath, out var existingEntry)
                    ? existingEntry.Reader
                    : null;
                Func<bool>? baseExists = winners.TryGetValue(targetPath, out var existingForExists)
                    ? existingForExists.ExistsProbe
                    : null;

                Func<byte[]?> patchedReader = () => ApplyTextPatches(targetPath, baseReader, orderedPatches);
                Func<bool> patchedExists = () => (baseExists is not null && baseExists()) || _bridge.HasStockGameFile(targetPath);
                winners[targetPath] = (int.MaxValue, 5, long.MaxValue, patchedReader, patchedExists);
            }
        }

        // Live editor in-memory overrides take highest precedence over all disk, bundle, virtual, and patch layers.
        if (_memoryOverrides.Count > 0)
        {
            foreach (KeyValuePair<string, byte[]> kv in _memoryOverrides)
            {
                byte[] captured = kv.Value;
                winners[kv.Key] = (int.MaxValue, 6, long.MaxValue, () => (byte[])captured.Clone(), static () => true);
            }
        }

        var next = new Dictionary<string, Func<byte[]?>>(winners.Count, StringComparer.Ordinal);
        var nextExists = new Dictionary<string, Func<bool>>(winners.Count, StringComparer.Ordinal);
        foreach (var kv in winners)
        {
            next[kv.Key] = kv.Value.Reader;
            nextExists[kv.Key] = kv.Value.ExistsProbe;
        }

        Volatile.Write(ref _resolvedIndex, next);
        Volatile.Write(ref _existsIndex, nextExists);
    }

    private byte[] BuildMergedUiImagesBytes(Func<byte[]?>? baseReader, SpriteRegistration[] sprites)
    {
        byte[]? baseBytes = baseReader?.Invoke() ?? _bridge.ReadStockGameFile(UiImagesVirtualPath);
        string baseText = baseBytes is not null ? ClientTextEncoding.DecodeText(baseBytes) : string.Empty;

        var lines = new List<string>();
        var existingIndexByName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrEmpty(baseText))
        {
            string[] split = baseText.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", "\n", StringComparison.Ordinal).Split('\n');
            foreach (string rawLine in split)
            {
                if (string.IsNullOrEmpty(rawLine) && lines.Count > 0 && rawLine == split[^1])
                {
                    continue;
                }

                string? parsedName = ExtractLeadingQuotedToken(rawLine);
                if (!string.IsNullOrEmpty(parsedName))
                {
                    existingIndexByName[parsedName] = lines.Count;
                }

                lines.Add(rawLine);
            }
        }

        foreach (SpriteRegistration sprite in sprites)
        {
            string formatted = string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"\"{sprite.SpriteName}\" \"{sprite.DdsPath}\" {sprite.X1} {sprite.Y1} {sprite.X2} {sprite.Y2}");
            if (existingIndexByName.TryGetValue(sprite.SpriteName, out int existingIdx))
            {
                lines[existingIdx] = formatted;
            }
            else
            {
                existingIndexByName[sprite.SpriteName] = lines.Count;
                lines.Add(formatted);
            }
        }

        string mergedText = string.Join("\r\n", lines) + "\r\n";
        return ClientTextEncoding.EncodeUtf16LeNoBomCrlf(mergedText);
    }

    /// <summary>
    /// The names among <paramref name="spriteNames"/> that exist only through <see cref="RegisterSprite"/>: not in
    /// <c>art/uiimages1.txt</c> below that layer (stock, overlays, <c>.merged-cache</c>). The game reads the list once
    /// at startup, before mods load, so these names never resolve in game UI. Other names are trusted (the shim also
    /// serves native-only startup overlays the managed index does not see).
    /// </summary>
    internal HashSet<string> LateRegisteredSprites(IEnumerable<string> spriteNames)
    {
        var late = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Func<byte[]?>? baseReader;
        lock (_gate)
        {
            foreach (string name in spriteNames)
            {
                if (_sprites.Any(s => string.Equals(s.SpriteName, name.Trim(), StringComparison.OrdinalIgnoreCase)))
                {
                    late.Add(name.Trim());
                }
            }

            baseReader = _uiImagesBaseReader;
        }

        if (late.Count == 0)
        {
            return late;
        }

        byte[]? bytes;
        try
        {
            bytes = baseReader?.Invoke() ?? _bridge.ReadStockGameFile(UiImagesVirtualPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        if (bytes is null)
        {
            return [];
        }

        foreach (string line in ClientTextEncoding.DecodeText(bytes).Split('\n'))
        {
            if (ExtractLeadingQuotedToken(line) is { } name)
            {
                late.Remove(name);
            }
        }

        return late;
    }

    private static string? ExtractLeadingQuotedToken(string line)
    {
        ReadOnlySpan<char> span = line.AsSpan().TrimStart();
        if (span.Length < 2 || span[0] != '"')
        {
            return null;
        }

        int closing = span[1..].IndexOf('"');
        return closing > 0 ? span.Slice(1, closing).ToString() : null;
    }

    private byte[]? ApplyTextPatches(string normalizedPath, Func<byte[]?>? baseReader, TextPatchRegistration[] patches)
    {
        byte[]? baseBytes = baseReader?.Invoke() ?? _bridge.ReadStockGameFile(normalizedPath);
        if (baseBytes is null)
        {
            return null;
        }

        string text = ClientTextEncoding.DecodeText(baseBytes);
        foreach (TextPatchRegistration patch in patches)
        {
            try
            {
                text = patch.Patcher(text) ?? text;
            }
            catch (Exception ex)
            {
                string msg = $"Text patcher '{patch.OwnerModId}' threw {ex.GetType().Name} " +
                    $"while patching '{normalizedPath}': {ex.Message}";
                if (_log is not null)
                {
                    _log("ERROR", "overlay", msg);
                }
                else
                {
                    System.Diagnostics.Trace.TraceError($"[overlay] {msg}");
                }
            }
        }

        return ClientTextEncoding.EncodeTextForPath(normalizedPath, text);
    }

    private static Dictionary<string, string> IndexDirectory(
        string rootDirectory,
        IReadOnlySet<string>? excludedNormalizedPaths = null,
        HashSet<string>? ambiguous = null)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!Directory.Exists(rootDirectory) || IsOfflineNodeOutput(rootDirectory))
        {
            return map;
        }

        try
        {
            foreach (string fullPath in Directory.EnumerateFiles(rootDirectory, "*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(rootDirectory, fullPath);
                string normalized = ClientTextEncoding.NormalizeVirtualPath(rel);
                if (!string.IsNullOrEmpty(normalized) &&
                    (excludedNormalizedPaths is null || !excludedNormalizedPaths.Contains(normalized)))
                {
                    if (!map.TryAdd(normalized, fullPath))
                    {
                        ambiguous?.Add(normalized);
                        map[normalized] = fullPath;
                    }
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return map;
    }

    private static byte[] ReadBundleSlice(string bundlePath, BundleEntrySlice slice)
    {
        if (slice.FormatVersion is int fv && fv != 1)
        {
            throw new InvalidDataException($"Unsupported bundle format version {fv}.");
        }

        using var fs = new FileStream(bundlePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        byte[] hdr = new byte[(int)Math.Min(16, fs.Length)];
        if (hdr.Length > 0)
        {
            fs.ReadExactly(hdr);
        }

        bool hasNmb1Magic = hdr.Length == 16 && hdr.AsSpan(0, 4).SequenceEqual("NMB1"u8);
        bool isNmb1 = slice.FormatVersion == 1 || (slice.FormatVersion is null && hasNmb1Magic && slice.Offset >= 16);

        if (isNmb1)
        {
            if (!hasNmb1Magic)
            {
                throw new InvalidDataException("Invalid NMB1 bundle header.");
            }

            int headerVersion = BinaryPrimitives.ReadInt32LittleEndian(hdr.AsSpan(4, 4));
            int headerEntryCount = BinaryPrimitives.ReadInt32LittleEndian(hdr.AsSpan(8, 4));
            int headerBlockSize = BinaryPrimitives.ReadInt32LittleEndian(hdr.AsSpan(12, 4));
            if (headerVersion != 1)
            {
                throw new InvalidDataException($"Unsupported NMB1 header version {headerVersion}.");
            }

            if (headerEntryCount < 0)
            {
                throw new InvalidDataException($"Invalid NMB1 entry count {headerEntryCount}.");
            }

            if (headerBlockSize <= 0)
            {
                throw new InvalidDataException($"Invalid NMB1 block size {headerBlockSize}.");
            }

            if (slice.BlockSize <= 0)
            {
                throw new InvalidDataException($"Invalid NMB1 manifest block size {slice.BlockSize}.");
            }

            if (slice.BlockSize != headerBlockSize)
            {
                throw new InvalidDataException($"NMB1 block size mismatch: manifest {slice.BlockSize}, header {headerBlockSize}.");
            }

            if (slice.Offset < 16 || slice.Size < 0 || slice.Offset > fs.Length - slice.Size)
            {
                throw new InvalidDataException("NMB1 entry offset/size falls outside bundle bounds.");
            }

            fs.Seek(slice.Offset, SeekOrigin.Begin);
            byte[] raw = new byte[slice.Size];
            fs.ReadExactly(raw);

            if (slice.UncompressedSize is int expectedUncompressed && (expectedUncompressed < 0 || expectedUncompressed > raw.Length))
            {
                throw new InvalidDataException($"Invalid NMB1 uncompressedSize {expectedUncompressed} for stored size {raw.Length}.");
            }

            using var output = slice.UncompressedSize is int cap ? new MemoryStream(cap) : new MemoryStream();
            int pos = 0;
            int blocksRead = 0;
            while (pos < raw.Length)
            {
                if (pos + 6 > raw.Length)
                {
                    throw new InvalidDataException("Truncated NMB1 stored block header.");
                }

                int chunkLen = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(pos, 4));
                if (chunkLen < 0 || chunkLen > headerBlockSize)
                {
                    throw new InvalidDataException($"Invalid NMB1 stored block length {chunkLen}.");
                }

                if (raw[pos + 4] != 0xCC || raw[pos + 5] != 0x06)
                {
                    throw new InvalidDataException("Invalid NMB1 stored block marker (expected 0xCC 0x06).");
                }

                pos += 6;
                if (chunkLen > raw.Length - pos)
                {
                    throw new InvalidDataException("Truncated NMB1 stored block payload.");
                }

                output.Write(raw, pos, chunkLen);
                pos += chunkLen;
                blocksRead++;
            }

            if (blocksRead == 0)
            {
                throw new InvalidDataException("NMB1 entry contains no stored blocks.");
            }

            if (slice.BlockCount is int expectedBlocks && blocksRead != expectedBlocks)
            {
                throw new InvalidDataException($"NMB1 block count mismatch: expected {expectedBlocks}, read {blocksRead}.");
            }

            byte[] result = output.ToArray();
            if (slice.UncompressedSize is int expectedSize && result.Length != expectedSize)
            {
                throw new InvalidDataException($"NMB1 uncompressed size mismatch: expected {expectedSize}, got {result.Length}.");
            }

            if (!string.IsNullOrWhiteSpace(slice.Sha256) &&
                !Convert.ToHexStringLower(SHA256.HashData(result)).Equals(slice.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"NMB1 entry '{slice.NormalizedPath}' failed SHA-256 verification.");
            }

            return result;
        }

        if (slice.Offset < 0 || slice.Size < 0 || slice.Offset > fs.Length - slice.Size)
        {
            throw new InvalidDataException("Bundle entry offset/size falls outside bundle bounds.");
        }

        fs.Seek(slice.Offset, SeekOrigin.Begin);
        byte[] legacyRaw = new byte[slice.Size];
        fs.ReadExactly(legacyRaw);

        // Unwrap stored Oodle block prefix (0xCC 0x06) when present (10-verification.md §2).
        if (legacyRaw.Length >= 2 && legacyRaw[0] == 0xCC && legacyRaw[1] == 0x06)
        {
            return legacyRaw[2..];
        }

        return legacyRaw;
    }

    private static Dictionary<string, BundleEntrySlice> ParseBundleManifest(string manifestPath)
    {
        var map = new Dictionary<string, BundleEntrySlice>(StringComparer.Ordinal);
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
        int? formatVersion = doc.RootElement.TryGetProperty("formatVersion", out JsonElement fv) && fv.ValueKind == JsonValueKind.Number
            ? fv.GetInt32()
            : null;
        int blockSize = doc.RootElement.TryGetProperty("blockSize", out JsonElement bs) && bs.ValueKind == JsonValueKind.Number
            ? bs.GetInt32()
            : 0x40000;

        if (doc.RootElement.TryGetProperty("files", out JsonElement files) && files.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in files.EnumerateArray())
            {
                string? path = item.TryGetProperty("path", out JsonElement p) ? p.GetString()
                    : item.TryGetProperty("virtualPath", out JsonElement vp) ? vp.GetString() : null;
                if (string.IsNullOrWhiteSpace(path))
                {
                    continue;
                }

                long offset = item.TryGetProperty("offset", out JsonElement o) && o.ValueKind == JsonValueKind.Number ? o.GetInt64() : 0;
                int size = item.TryGetProperty("size", out JsonElement s) && s.ValueKind == JsonValueKind.Number ? s.GetInt32()
                    : item.TryGetProperty("storedSize", out JsonElement ss) && ss.ValueKind == JsonValueKind.Number ? ss.GetInt32() : 0;
                int? uncompressedSize = item.TryGetProperty("uncompressedSize", out JsonElement us) && us.ValueKind == JsonValueKind.Number
                    ? us.GetInt32()
                    : null;
                int? blockCount = item.TryGetProperty("blockCount", out JsonElement bc) && bc.ValueKind == JsonValueKind.Number
                    ? bc.GetInt32()
                    : null;
                string? sha256 = item.TryGetProperty("sha256", out JsonElement sh) && sh.ValueKind == JsonValueKind.String
                    ? sh.GetString()
                    : null;

                string normalized = ClientTextEncoding.NormalizeVirtualPath(path);
                map[normalized] = new BundleEntrySlice(normalized, offset, size, uncompressedSize, blockCount, formatVersion, blockSize, sha256);
            }
        }

        return map;
    }
}

// A bridge may retain a callback even if unregistration fails. Keep the mod
// behind a per-registration reference that can be cleared before any releases.
internal abstract class CallbackRegistration<T>(T target) where T : class
{
    private T? _target = target;
    private IDisposable? _subscription = NoopDisposable.Instance;

    internal T? Target => Volatile.Read(ref _target);

    internal IDisposable Retire()
    {
        Volatile.Write(ref _target, null);
        return Interlocked.Exchange(ref _subscription, null) ?? NoopDisposable.Instance;
    }

    internal void Attach(IDisposable subscription)
    {
        // Registration can synchronously call into a mod that shuts the host down.
        // If shutdown already retired this entry, release the late subscription.
        if (Interlocked.CompareExchange(ref _subscription, subscription, NoopDisposable.Instance) is null)
        {
            RegistrationCleanup.DisposeAll([subscription]);
            throw new ObjectDisposedException(GetType().Name);
        }
    }
}

internal static class RegistrationCleanup
{
    internal static void DisposeAll(IDisposable[] subscriptions)
    {
        // A custom bridge can throw while unregistering. Keep tearing down
        // the remaining registrations and services even when one fails.
        foreach (var subscription in subscriptions)
        {
            try { subscription.Dispose(); }
            catch (Exception) { }
        }
    }
}

/// <summary>
/// Registry of custom GEAL built-in functions callable from <c>.ot</c> client scripts,
/// wired live to 3.29 <c>geal.builtin_factory_table</c> when running on the native shim.
/// </summary>
public sealed class GealBuiltinRegistry : IGealBuiltinRegistry
{
    private sealed class Registration(Func<uint, GealArguments, GealValue> handler)
        : CallbackRegistration<Func<uint, GealArguments, GealValue>>(handler)
    {
        public GealValue Invoke(uint id, GealArguments args) => Target?.Invoke(id, args) ?? GealValue.Null;
    }

    private readonly INativeBridge? _bridge;
    private readonly Dictionary<string, Registration> _builtins = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();
    private bool _shutdown;

    /// <summary>Creates a new <see cref="GealBuiltinRegistry"/> optionally backed by <paramref name="bridge"/>.</summary>
    public GealBuiltinRegistry(INativeBridge? bridge = null)
    {
        _bridge = bridge;
    }

    /// <inheritdoc/>
    public IReadOnlyCollection<string> RegisteredNames
    {
        get { lock (_gate) { return [.. _builtins.Keys]; } }
    }

    /// <inheritdoc/>
    public IDisposable Register(string name, Func<uint, GealArguments, GealValue> handler) =>
        RegisterCore(name, hasReturnValue: true, handler);

    /// <inheritdoc/>
    public IDisposable Register(string name, Action<uint, GealArguments> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return RegisterCore(name, hasReturnValue: false, (objId, args) =>
        {
            handler(objId, args);
            return GealValue.Null;
        });
    }

    private ActionDisposable RegisterCore(string name, bool hasReturnValue, Func<uint, GealArguments, GealValue> handler)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(handler);

        string trimmedName = name.Trim();
        var registration = new Registration(handler);
        IDisposable nativeSub;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_shutdown, this);
            if (!_builtins.TryAdd(trimmedName, registration))
            {
                throw new InvalidOperationException($"GEAL built-in '{trimmedName}' is already registered.");
            }

            try
            {
                nativeSub = _bridge?.RegisterNativeGealBuiltin(trimmedName, hasReturnValue, registration.Invoke) ?? NoopDisposable.Instance;
            }
            catch
            {
                registration.Retire();
                _builtins.Remove(trimmedName);
                throw;
            }
        }
        registration.Attach(nativeSub);

        return new ActionDisposable(() =>
        {
            IDisposable? toDispose = null;
            lock (_gate)
            {
                if (_builtins.Remove(trimmedName, out var entry))
                {
                    toDispose = entry.Retire();
                }
            }

            toDispose?.Dispose();
        });
    }

    // Mod scopes release their own registrations during loader teardown.
    // Retire any registrations made directly through the runtime as well.
    internal void Shutdown()
    {
        IDisposable[] subscriptions;
        lock (_gate)
        {
            _shutdown = true;
            subscriptions = [.. _builtins.Values.Select(entry => entry.Retire())];
            _builtins.Clear();
        }

        RegistrationCleanup.DisposeAll(subscriptions);
    }

    /// <inheritdoc/>
    public bool IsRegistered(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        lock (_gate)
        {
            return _builtins.ContainsKey(name.Trim());
        }
    }

    /// <inheritdoc/>
    public GealInvocationResult Invoke(string name, uint objectId, params GealValue[] arguments)
    {
        Func<uint, GealArguments, GealValue>? handler;
        lock (_gate)
        {
            handler = _builtins.GetValueOrDefault(name)?.Target;
        }

        if (handler is null)
        {
            return new GealInvocationResult(false, GealValue.Null, $"GEAL built-in '{name}' is not registered.");
        }

        try
        {
            GealValue result = handler(objectId, new GealArguments(arguments));
            return new GealInvocationResult(true, result);
        }
        catch (Exception ex)
        {
            return new GealInvocationResult(false, GealValue.Null, ex.Message);
        }
    }
}

/// <summary>
/// Manages GEAL script invocation, validation/linting, and custom built-in registration.
/// </summary>
public sealed class ScriptService : IScriptService
{
    private static readonly Regex CallPattern = new(@"\b([A-Za-z_][A-Za-z0-9_]*)\s*\(", RegexOptions.Compiled);

    // Representative server-only GEAL built-ins known to fail client compilation (10-verification.md §4).
    private static readonly HashSet<string> KnownServerOnlyBuiltins = new(StringComparer.OrdinalIgnoreCase)
    {
        "SendOpenScreen", "SendOpenStashScreen", "SendOpenTradeScreen", "GrantItem", "DropItem",
        "SetQuestFlag", "SpawnMonster", "SpawnMonsterPack", "AddBuff", "RemoveBuff", "DealDamage",
    };

    private static readonly string[] CoreStockClientBuiltins =
    [
        "If", "While", "DoWhile", "Repeat", "ForEach", "IfState", "Delay", "Call",
        "PlayAnimation", "PlayEffect", "AddEffectPack", "PlayAudio", "PlayNPCAudio",
        "Transition", "DisableRendering", "ShowMinimapIcon", "DispatchRulesetEvent",
        "SetCustomCameraSpeed", "ATan2", "Xor",
    ];

    private readonly INativeBridge _bridge;
    private readonly GealBuiltinRegistry _builtins;
    private readonly ChatService? _chat;

    /// <summary>Creates a new <see cref="ScriptService"/>.</summary>
    public ScriptService(INativeBridge bridge, GealBuiltinRegistry builtins, ChatService? chat = null)
    {
        _bridge = bridge;
        _builtins = builtins;
        _chat = chat;
    }

    /// <inheritdoc/>
    public GealInvocationResult InvokeFunction(uint objectId, string functionName, params GealValue[] arguments)
    {
        if (_builtins.IsRegistered(functionName))
        {
            return _builtins.Invoke(functionName, objectId, arguments);
        }

        return _bridge.InvokeGeal(objectId, functionName, isEvent: false, arguments);
    }

    /// <inheritdoc/>
    public GealInvocationResult InvokeEvent(uint objectId, string eventName, params GealValue[] arguments) =>
        _bridge.InvokeGeal(objectId, eventName, isEvent: true, arguments);

    /// <inheritdoc/>
    public IReadOnlyList<GealScriptDiagnostic> ValidateScript(string gealSource)
    {
        var diagnostics = new List<GealScriptDiagnostic>();
        if (string.IsNullOrWhiteSpace(gealSource))
        {
            return diagnostics;
        }

        int braceDepth = 0;
        string[] lines = gealSource.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            int lineNum = i + 1;
            string line = lines[i];
            foreach (char ch in line)
            {
                if (ch == '{')
                {
                    braceDepth++;
                }
                else if (ch == '}')
                {
                    braceDepth--;
                    if (braceDepth < 0)
                    {
                        diagnostics.Add(new GealScriptDiagnostic(true, "GEAL001", "Unmatched closing brace '}'.", lineNum));
                        braceDepth = 0;
                    }
                }
            }

            foreach (Match m in CallPattern.Matches(line))
            {
                string fn = m.Groups[1].Value;
                if (KnownServerOnlyBuiltins.Contains(fn))
                {
                    diagnostics.Add(new GealScriptDiagnostic(true, "GEAL002", $"Function '{fn}' is server-only and does not compile on the 3.29 client.", lineNum));
                }

                if (string.Equals(fn, "Repeat", StringComparison.OrdinalIgnoreCase))
                {
                    diagnostics.Add(new GealScriptDiagnostic(false, "GEAL003", "GEAL 'Repeat(n)' has no client iteration watchdog (unlike While/DoWhile capped at 1000); verify the bound.", lineNum));
                }
            }
        }

        if (braceDepth > 0)
        {
            diagnostics.Add(new GealScriptDiagnostic(true, "GEAL004", $"Unclosed '{{' block ({braceDepth} remaining at EOF).", lines.Length));
        }

        return diagnostics;
    }

    /// <inheritdoc/>
    public IReadOnlyCollection<string> GetRegisteredBuiltins()
    {
        var all = new HashSet<string>(CoreStockClientBuiltins, StringComparer.OrdinalIgnoreCase);
        foreach (string liveStock in _bridge.GetStockGealBuiltins())
        {
            if (!string.IsNullOrWhiteSpace(liveStock))
            {
                all.Add(liveStock);
            }
        }

        foreach (string custom in _builtins.RegisteredNames)
        {
            all.Add(custom);
        }

        return all;
    }

    /// <inheritdoc/>
    public IReadOnlyList<string> GetStockBuiltins()
    {
        IReadOnlyList<string> live = _bridge.GetStockGealBuiltins();
        return live.Count > 0 ? live : [.. CoreStockClientBuiltins];
    }

    /// <inheritdoc/>
    public IDisposable Register(string name, Func<uint, GealArguments, GealValue> callback) =>
        _builtins.Register(name, callback);

    /// <inheritdoc/>
    public IDisposable Register(string name, Action<uint, GealArguments> callback) =>
        _builtins.Register(name, callback);

    /// <inheritdoc/>
    public IDisposable RegisterChatInterceptor(Func<string, string, bool> interceptor)
    {
        ArgumentNullException.ThrowIfNull(interceptor);
        return _chat is not null
            ? _chat.RegisterInterceptor(interceptor)
            : _bridge.RegisterChatInterceptor(interceptor);
    }
}

/// <summary>Managed <see cref="IClipboardService"/> backed by <see cref="INativeBridge"/>.</summary>
public sealed class ClipboardService(INativeBridge bridge) : IClipboardService
{
    /// <inheritdoc/>
    public string? GetText() => bridge.GetClipboardText();

    /// <inheritdoc/>
    public void SetText(string text) => bridge.SetClipboardText(text);
}

/// <summary>Managed <see cref="IChatService"/> backed by <see cref="INativeBridge"/>.</summary>
public sealed class ChatService(INativeBridge bridge) : IChatService
{
    /// <inheritdoc/>
    public IDisposable RegisterInterceptor(Func<string, string, bool> interceptor)
    {
        ArgumentNullException.ThrowIfNull(interceptor);
        return bridge.RegisterChatInterceptor(interceptor);
    }

    /// <inheritdoc/>
    public void SendLine(string text)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);
        bridge.SendChatLine(text);
    }

    /// <inheritdoc/>
    public void AddLocalMessage(string text, string? sender = null, uint argbColor = 0)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);
        bridge.AddLocalChatMessage(text, sender, argbColor);
    }
}

/// <summary>Managed <see cref="IAudioService"/> implementation with live 3D camera-distance spatial attenuation.</summary>
public sealed class AudioService : IAudioService
{
    private readonly INativeBridge bridge;
    private readonly PlaybackState _playback;
    private readonly Lock _gate;

    private readonly long _serviceId;
    private volatile bool _framesRetired;
    private static readonly ConditionalWeakTable<INativeBridge, PlaybackState> ManagedPlayback = new();

    // A shim can outlive every wrapper and managed runtime. Share one session
    // per table, including when the public constructor bypasses NativeEntryPoint.
    private static readonly Lock SessionGate = new();
    private static readonly Dictionary<nint, PlaybackSlot> NativePlayback = [];

    private sealed class PlaybackSlot
    {
        public required WeakReference<PlaybackState> Current;
        public PlaybackState? Retained;
    }

    private static PlaybackState PlaybackFor(nint table)
    {
        lock (SessionGate)
        {
            if (NativePlayback.TryGetValue(table, out var slot) && slot.Current.TryGetTarget(out var state))
                return state;

            foreach (var (key, entry) in NativePlayback)
            {
                if (!entry.Current.TryGetTarget(out _)) NativePlayback.Remove(key);
            }

            state = new PlaybackState();
            NativePlayback[table] = state.Slot = new PlaybackSlot { Current = new(state) };
            return state;
        }
    }

    private static PlaybackState PlaybackFor(INativeBridge bridge) => bridge is NativeShimBridge native
        ? PlaybackFor(native.BackendId)
        : ManagedPlayback.GetOrCreateValue(bridge);

    public AudioService(INativeBridge bridge) : this(bridge, PlaybackFor(bridge)) { }

    internal AudioService(INativeBridge bridge, AudioService? previous)
        : this(bridge, previous is not null && previous.SharesPlaybackWith(bridge) ? previous._playback : PlaybackFor(bridge)) { }

    private AudioService(INativeBridge bridge, PlaybackState playback)
    {
        this.bridge = bridge;
        _playback = playback;
        _gate = playback.Gate;
        _activeChannels = playback.ActiveChannels;
        _spatialChannels = playback.SpatialChannels;
        _volumeSync = playback.VolumeSync;
        lock (_gate) { _serviceId = ++playback.LatestServiceId; }
    }

    // The backend can outlive managed shutdown. Channel state carries neither
    // a reference to the old runtime nor a mod load context.
    internal sealed class PlaybackSession
    {
        private readonly PlaybackState _state;
        internal PlaybackSession() => _state = new();
        internal PlaybackSession(nint table) => _state = PlaybackFor(table);
        internal AudioService Attach(INativeBridge bridge) => new(bridge, _state);

        internal bool HasPendingWork
        {
            get
            {
                lock (_state.Gate)
                {
                    // The loader detaches a mod before running Unload. It can still
                    // start a sound or owe a stop until its audio scope is disposed.
                    return _state.LiveOwners != 0 || _state.PlaysInFlight != 0 ||
                        _state.StoppingChannels.Count != 0 || _state.LegacyVolumeDrains.Count != 0;
                }
            }
        }
    }

    private bool SharesPlaybackWith(INativeBridge other) =>
        ReferenceEquals(bridge, other) ||
        (bridge is NativeShimBridge native && other is NativeShimBridge next && native.BackendId == next.BackendId);

    private sealed record SpatialChannelState(
        float X,
        float Y,
        float Z,
        float BaseVolume,
        float MaxDistance,
        float LastAppliedVolume,
        bool IsNative3d,
        long Generation);

    internal static float ClampVolume(float volume) =>
        Math.Clamp(float.IsFinite(volume) ? volume : 0f, 0f, 1f);

    internal static float NormalizeNativeMaxDistance(float maxDistance)
    {
        if (!float.IsFinite(maxDistance) || maxDistance <= 0f)
        {
            return maxDistance;
        }

        float minRepresentableMax = MathF.BitIncrement(float.Epsilon);
        return maxDistance < minRepresentableMax ? minRepresentableMax : maxDistance;
    }

    internal static float ComputeNativeMinDistance(float maxDistance)
    {
        double mx = maxDistance;
        if (!(mx > 0.0) || !double.IsFinite(mx))
        {
            return float.Epsilon;
        }

        double mn = Math.Min(10.0, mx * 0.1);
        float maxPrev = MathF.BitDecrement(maxDistance);
        if (maxPrev <= 0f)
        {
            return maxDistance;
        }

        float minF = (float)mn;
        if (minF <= 0f)
        {
            minF = float.Epsilon;
        }

        return MathF.Min(minF, maxPrev);
    }

    private sealed class ChannelVolumeSync
    {
        public float DesiredVolume;
        public long Generation;
        public long BridgeToken;
        public bool HasPending;
        public bool RepairPending;
        public bool Applying;
        public bool Stopped;
    }

    private const int Max2dVolumeRepairRetries = 3;
    private const int MaxWritesPerVolumeDrain = 8;

    // A scope carries no reference to the mod or its load context. Ownership follows
    // each playback generation, including while a stop is in flight.
    internal sealed class PlaybackOwner
    {
        public PlaybackOwner(AudioService service)
        {
            lock (service._gate) { service._playback.LiveOwners++; }
        }

        public bool Unloaded;
    }

    private readonly record struct ActiveChannelEntry(
        long Generation,
        long PublisherId,
        float DesiredVolume,
        bool VolumeDirty = false,
        int VolumeRetriesLeft = 0,
        long BridgeToken = 0,
        PlaybackOwner? Owner = null);

    private sealed class StoppingChannelState
    {
        public int Count;
        public bool Succeeded;
        public ActiveChannelEntry RemovedActive;
        public SpatialChannelState? RemovedSpatial;
    }

    private readonly Dictionary<int, ActiveChannelEntry> _activeChannels;
    private readonly Dictionary<int, SpatialChannelState> _spatialChannels;
    private readonly Dictionary<int, ChannelVolumeSync> _volumeSync;

    // Publication, ownership, queued writes and stop retries all refer to the
    // same playback generation, even when a new runtime takes over mid-call.
    private sealed class PlaybackState
    {
        public PlaybackSlot? Slot;

        // Services, detached owners and in-flight calls keep their state alive.
        // Between runtimes only tracked playback or an outstanding stop needs a root.
        public void UpdateRetentionLocked()
        {
            if (Slot is not null)
                Slot.Retained = ActiveChannels.Count != 0 || StoppingChannels.Count != 0 ? this : null;
        }

        public long LatestServiceId;
        public long NextChannelGeneration;
        public readonly Dictionary<int, ActiveChannelEntry> ActiveChannels = [];
        public readonly Dictionary<int, SpatialChannelState> SpatialChannels = [];
        public readonly Dictionary<int, ChannelVolumeSync> VolumeSync = [];
        public readonly Dictionary<int, StoppingChannelState> StoppingChannels = [];
        // Remember publications only while another play can still return an older instance.
        public readonly Dictionary<int, long> PublishedTokens = [];
        public readonly HashSet<int> LegacyWritesDuringPlay = [];
        // A tokenless write can land on a handle republished by another service.
        // Keep its latest publisher only until the last queued drain finishes.
        public readonly Dictionary<int, (AudioService Publisher, int Count)> LegacyVolumeDrains = [];
        public int LiveOwners;
        public int PlaysInFlight;
        public readonly Lock Gate = new();
        public readonly Lock ListenerPushGate = new();
        public long ListenerReadEpoch;
        public long LastListenerEpoch;
        public long ListenerRevision;
        public bool HasLastListener;
        public bool ListenerErrorReported;
        public float LastListenerPosX, LastListenerPosY, LastListenerPosZ;
        public float LastListenerFwdX, LastListenerFwdY, LastListenerFwdZ;
        public float LastListenerUpX, LastListenerUpY, LastListenerUpZ;
    }

    internal bool HasLastListenerForTests
    {
        get { lock (_playback.ListenerPushGate) { return _playback.HasLastListener; } }
    }

    internal bool TryGetSpatialChannelBaseVolumeForTests(int channelHandle, out float baseVolume)
    {
        lock (_gate)
        {
            if (_spatialChannels.TryGetValue(channelHandle, out SpatialChannelState? state))
            {
                baseVolume = state.BaseVolume;
                return true;
            }
        }

        baseVolume = 0f;
        return false;
    }

    internal bool TryGetSpatialChannelStateForTests(
        int channelHandle,
        out float x,
        out float y,
        out float z,
        out float baseVolume,
        out float maxDistance)
    {
        lock (_gate)
        {
            if (_spatialChannels.TryGetValue(channelHandle, out SpatialChannelState? state))
            {
                x = state.X;
                y = state.Y;
                z = state.Z;
                baseVolume = state.BaseVolume;
                maxDistance = state.MaxDistance;
                return true;
            }
        }

        x = y = z = baseVolume = maxDistance = 0f;
        return false;
    }

    /// <inheritdoc/>
    public int ActiveChannelCount
    {
        get
        {
            lock (_gate)
            {
                return _serviceId == _playback.LatestServiceId ? _activeChannels.Count :
                    _activeChannels.Values.Count(channel => channel.PublisherId <= _serviceId);
            }
        }
    }

    /// <summary>Number of active audio channels currently tracked with 3D spatial attenuation.</summary>
    public int SpatialChannelCount
    {
        get
        {
            lock (_gate)
            {
                return _serviceId == _playback.LatestServiceId ? _spatialChannels.Count :
                    _spatialChannels.Keys.Count(handle => _activeChannels[handle].PublisherId <= _serviceId);
            }
        }
    }

    /// <inheritdoc/>
    public int PlayEvent(string fmodEventPath, float volume = 1.0f) =>
        PlayNonSpatial(fmodEventPath, isFmodEvent: true, volume, loop: false);

    /// <inheritdoc/>
    public int PlaySoundFile(string virtualOggPath, float volume = 1.0f) =>
        PlaySoundFile(virtualOggPath, volume, loop: false);

    /// <inheritdoc/>
    public int PlaySoundFile(string virtualOggPath, float volume, bool loop) =>
        PlayNonSpatial(virtualOggPath, isFmodEvent: false, volume, loop);

    private bool BeginPlay(PlaybackOwner? owner)
    {
        lock (_gate)
        {
            if (owner?.Unloaded == true) return false;
            _playback.PlaysInFlight++;
            return true;
        }
    }

    internal int PlayNonSpatial(string pathOrEvent, bool isFmodEvent, float volume, bool loop, PlaybackOwner? owner = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pathOrEvent);
        float clamped = ClampVolume(volume);
        if (!BeginPlay(owner)) return default;
        try
        {
            int handle = bridge.PlayAudioWithToken(pathOrEvent, isFmodEvent, clamped, loop, out long token);
            return PublishChannel(handle, token, clamped, null, owner);
        }
        finally
        {
            FinishPlay();
        }
    }

    private void FinishPlay()
    {
        lock (_gate)
        {
            if (--_playback.PlaysInFlight == 0)
            {
                _playback.PublishedTokens.Clear();
                _playback.LegacyWritesDuringPlay.Clear();
            }
        }
    }

    private int PublishChannel(int handle, long token, float volume, SpatialChannelState? spatial, PlaybackOwner? owner)
    {
        if (handle <= 0)
        {
            return 0;
        }

        ChannelVolumeSync? repair = null;
        PlaybackOwner? unloadedOwner;
        lock (_gate)
        {
            if (token != 0)
            {
                if (_playback.PublishedTokens.TryGetValue(handle, out long latest) && token < latest)
                {
                    return 0;
                }
                if (_playback.PlaysInFlight > 1)
                {
                    _playback.PublishedTokens[handle] = token;
                }
            }

            _playback.StoppingChannels.Remove(handle);
            if (_playback.LegacyVolumeDrains.TryGetValue(handle, out var writes) && writes.Publisher != this)
            {
                _playback.LegacyVolumeDrains[handle] = (this, writes.Count);
            }
            RemoveChannelLocked(handle);
            long generation = ++_playback.NextChannelGeneration;
            _activeChannels[handle] = new ActiveChannelEntry(generation, _serviceId, volume, BridgeToken: token, Owner: owner);
            _playback.UpdateRetentionLocked();
            if (spatial is not null)
            {
                _spatialChannels[handle] = spatial with { Generation = generation };
            }
            if (spatial?.IsNative3d != true && !HasAnyNative3dChannelLocked())
            {
                ClearCachedListenerLocked();
            }
            unloadedOwner = owner is { Unloaded: true } ? owner : null;
            if (unloadedOwner is null && token == 0 && _playback.LegacyWritesDuringPlay.Contains(handle))
            {
                repair = QueueChannelVolumeLocked(handle, volume, generation);
            }
        }

        if (unloadedOwner is not null)
        {
            // The owner unloaded during the bridge call.
            TryStopUnloadedChannel(handle, unloadedOwner);
            return 0;
        }
        if (repair is not null)
        {
            // A tokenless write finished after the bridge recycled this handle but
            // before we could publish it. Repair outside the gate as for a late drain.
            try { DrainChannelVolume(handle, repair); }
            catch { /* The drain marked the volume dirty for the next tick. */ }
        }
        return handle;
    }

    /// <inheritdoc/>
    public AudioChannelHandle PlaySoundAtPosition(
        string pathOrEvent,
        float x,
        float y,
        float z,
        float volume = 1.0f,
        float maxDistance = 1200f,
        bool loop = false) =>
        PlaySpatial(pathOrEvent, x, y, z, volume, maxDistance, loop, null);

    internal AudioChannelHandle PlaySpatial(
        string pathOrEvent, float x, float y, float z, float volume, float maxDistance, bool loop, PlaybackOwner? owner)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pathOrEvent);
        ValidateSpatialParams(x, y, z, maxDistance);

        float baseVolume = ClampVolume(volume);
        bool isFmodEvent = !pathOrEvent.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase);

        if (!BeginPlay(owner)) return default;
        try
        {
            int handle = 0;
            long token = 0;
            bool isNative3d = false;
            float nativeMax = NormalizeNativeMaxDistance(maxDistance);
            CameraState camera = CameraState.Invalid;
            if (!isFmodEvent)
            {
                camera = bridge.GetCameraState();
                long epoch = Interlocked.Increment(ref _playback.ListenerReadEpoch);
                PushNativeListener3d(camera, epoch, force: true);
                float minDist = ComputeNativeMinDistance(nativeMax);
                handle = bridge.PlayAudio3dWithToken(pathOrEvent, x, y, z, baseVolume, minDist, nativeMax, loop, out token);
                isNative3d = handle > 0;
            }

            float initialVolume = baseVolume;
            if (!isNative3d)
            {
                WorldPosition3D? listener = !isFmodEvent
                    ? (camera.IsValid ? camera.Target : bridge.GetLocalPlayerEntity()?.Position)
                    : TryGetListenerPosition();
                initialVolume = ComputeAttenuatedVolume(x, y, z, baseVolume, maxDistance, listener);
                handle = bridge.PlayAudioWithToken(pathOrEvent, isFmodEvent, initialVolume, loop, out token);
            }

            if (handle <= 0)
            {
                lock (_gate)
                {
                    if (!isFmodEvent && !HasAnyNative3dChannelLocked())
                    {
                        ClearCachedListenerLocked();
                    }
                }
                return default;
            }

            var spatial = new SpatialChannelState(x, y, z, baseVolume, isNative3d ? nativeMax : maxDistance,
                initialVolume, isNative3d, Generation: 0);
            return new AudioChannelHandle(PublishChannel(handle, token, initialVolume, spatial, owner));
        }
        finally
        {
            FinishPlay();
        }
    }

    // Public host playback can pass to a successor. A stale host handle must
    // never authorize a write to a newer publication or to a mod-owned sound.
    private bool OwnsChannel(ActiveChannelEntry channel, PlaybackOwner? owner) =>
        channel.Owner == owner && (owner is not null || channel.PublisherId <= _serviceId);

    private bool TryGetWritableChannelLocked(int handle, PlaybackOwner? owner, out ActiveChannelEntry channel) =>
        _activeChannels.TryGetValue(handle, out channel) && owner?.Unloaded != true && OwnsChannel(channel, owner);

    /// <inheritdoc/>
    public void SetChannelPosition(AudioChannelHandle channel, float x, float y, float z, float maxDistance = 1200f) =>
        SetChannelPosition(channel, x, y, z, maxDistance, null);

    internal void SetChannelPosition(AudioChannelHandle channel, float x, float y, float z, float maxDistance, PlaybackOwner? owner)
    {
        ValidateSpatialParams(x, y, z, maxDistance);
        int handle = channel.Value;
        if (handle <= 0)
        {
            return;
        }

        float baseVolume;
        bool isNative3d;
        bool wasTracked;
        long expectedGen;
        lock (_gate)
        {
            if (!TryGetWritableChannelLocked(handle, owner, out var activeEntry)) return;
            expectedGen = activeEntry.Generation;
            wasTracked = _spatialChannels.TryGetValue(handle, out SpatialChannelState? existing);
            baseVolume = existing?.BaseVolume ?? activeEntry.DesiredVolume;
            isNative3d = existing?.IsNative3d == true;
        }

        if (isNative3d)
        {
            CameraState camera = bridge.GetCameraState();
            long epoch = Interlocked.Increment(ref _playback.ListenerReadEpoch);
            PushNativeListener3d(camera, epoch, force: false);
            long expectedBridgeToken;
            lock (_gate)
            {
                if (!_spatialChannels.TryGetValue(handle, out SpatialChannelState? live) ||
                    live.Generation != expectedGen ||
                    !live.IsNative3d)
                {
                    return;
                }
                expectedBridgeToken = _activeChannels.TryGetValue(handle, out var act) ? act.BridgeToken : 0;
            }
            float nativeMax = NormalizeNativeMaxDistance(maxDistance);
            if (!bridge.SetAudioChannel3dWithToken(handle, expectedBridgeToken, x, y, z, ComputeNativeMinDistance(nativeMax), nativeMax))
            {
                return;
            }

            lock (_gate)
            {
                // Re-check membership and generation under _gate so a concurrently stopped or recycled
                // handle cannot be resurrected or mutated, and preserve any concurrent BaseVolume update.
                if (_spatialChannels.TryGetValue(handle, out SpatialChannelState? current) &&
                    current.Generation == expectedGen &&
                    current.IsNative3d)
                {
                    _spatialChannels[handle] = current with
                    {
                        X = x,
                        Y = y,
                        Z = z,
                        MaxDistance = nativeMax,
                    };
                }
            }
            return;
        }

        WorldPosition3D? listener = TryGetListenerPosition();
        float attenuated = ComputeAttenuatedVolume(x, y, z, baseVolume, maxDistance, listener);
        ChannelVolumeSync? volumeToApply = null;
        lock (_gate)
        {
            if (_playback.StoppingChannels.ContainsKey(handle))
            {
                return;
            }

            if (_spatialChannels.TryGetValue(handle, out SpatialChannelState? current))
            {
                if (current.IsNative3d || current.Generation != expectedGen)
                {
                    return;
                }

                if (current.BaseVolume != baseVolume)
                {
                    attenuated = ComputeAttenuatedVolume(x, y, z, current.BaseVolume, maxDistance, listener);
                }

                _spatialChannels[handle] = current with
                {
                    X = x,
                    Y = y,
                    Z = z,
                    MaxDistance = maxDistance,
                };
                volumeToApply = QueueChannelVolumeLocked(handle, attenuated, current.Generation);
            }
            else if (!wasTracked &&
                     _activeChannels.TryGetValue(handle, out var currentActiveEntry) &&
                     currentActiveEntry.Generation == expectedGen)
            {
                // The camera read can reenter SetChannelVolume before spatial attachment.
                if (currentActiveEntry.DesiredVolume != baseVolume)
                {
                    baseVolume = currentActiveEntry.DesiredVolume;
                    attenuated = ComputeAttenuatedVolume(x, y, z, baseVolume, maxDistance, listener);
                }
                _spatialChannels[handle] = new SpatialChannelState(x, y, z, baseVolume, maxDistance, float.NaN, IsNative3d: false, expectedGen);
                volumeToApply = QueueChannelVolumeLocked(handle, attenuated, expectedGen);
            }
        }

        if (volumeToApply is not null)
        {
            DrainChannelVolume(handle, volumeToApply);
        }
    }

    /// <inheritdoc/>
    public void SetChannelVolume(int channelHandle, float volume) =>
        SetChannelVolume(channelHandle, volume, null);

    internal void SetChannelVolume(int channelHandle, float volume, PlaybackOwner? owner)
    {
        if (channelHandle <= 0)
        {
            return;
        }

        float clamped = ClampVolume(volume);
        SpatialChannelState? spatial;
        ChannelVolumeSync? immediateToApply = null;
        lock (_gate)
        {
            if (!TryGetWritableChannelLocked(channelHandle, owner, out var activeEntry)) return;

            if (!_spatialChannels.TryGetValue(channelHandle, out spatial))
            {
                // An identical request during a write shares its outcome and retry
                // budget. A later independent sync can still retry an exhausted gain.
                if (_volumeSync.TryGetValue(channelHandle, out var current) && current.Applying &&
                    current.Generation == activeEntry.Generation && current.DesiredVolume == clamped)
                    return;

                _activeChannels[channelHandle] = activeEntry with
                {
                    DesiredVolume = clamped,
                    VolumeDirty = false,
                    VolumeRetriesLeft = Max2dVolumeRepairRetries,
                };
                immediateToApply = QueueChannelVolumeLocked(channelHandle, clamped, activeEntry.Generation);
            }
            else if (spatial.IsNative3d)
            {
                _spatialChannels[channelHandle] = spatial with { BaseVolume = clamped };
                immediateToApply = QueueChannelVolumeLocked(channelHandle, clamped, spatial.Generation);
            }
        }

        if (immediateToApply is not null)
        {
            DrainChannelVolume(channelHandle, immediateToApply);
            return;
        }

        if (spatial is null || spatial.IsNative3d)
        {
            return;
        }

        long expectedGen = spatial.Generation;
        WorldPosition3D? listener = TryGetListenerPosition();
        float attenuated = ComputeAttenuatedVolume(spatial.X, spatial.Y, spatial.Z, clamped, spatial.MaxDistance, listener);
        ChannelVolumeSync? fallbackVolumeToApply = null;
        lock (_gate)
        {
            if (_spatialChannels.TryGetValue(channelHandle, out SpatialChannelState? current) &&
                current.Generation == expectedGen &&
                !current.IsNative3d)
            {
                if (current.X != spatial.X || current.Y != spatial.Y || current.Z != spatial.Z || current.MaxDistance != spatial.MaxDistance)
                {
                    attenuated = ComputeAttenuatedVolume(current.X, current.Y, current.Z, clamped, current.MaxDistance, listener);
                }

                _spatialChannels[channelHandle] = current with { BaseVolume = clamped };
                fallbackVolumeToApply = QueueChannelVolumeLocked(channelHandle, attenuated, current.Generation);
            }
        }

        if (fallbackVolumeToApply is not null)
        {
            DrainChannelVolume(channelHandle, fallbackVolumeToApply);
        }
    }

    /// <inheritdoc/>
    public bool IsChannelPlaying(int channelHandle) =>
        bridge.IsAudioPlaying(channelHandle);

    /// <inheritdoc/>
    public bool IsOwnedChannelPlaying(int channelHandle) => QueryOwnedChannelPlaying(channelHandle) == true;

    /// <inheritdoc/>
    public bool? QueryOwnedChannelPlaying(int channelHandle) => QueryOwnedChannelPlaying(channelHandle, null);

    internal bool? QueryOwnedChannelPlaying(int channelHandle, PlaybackOwner? owner)
    {
        long generation;
        lock (_gate)
        {
            // Playback queries take only a handle. Until a play publishes its result,
            // the bridge may already be playing a replacement under that handle.
            if (_playback.PlaysInFlight != 0 ||
                !TryGetWritableChannelLocked(channelHandle, owner, out var entry)) return false;
            generation = entry.Generation;
        }

        // The bridge can reenter playback and recycle the handle during the query.
        bool? playing = QueryPlayback(channelHandle);
        lock (_gate)
        {
            if (_playback.PlaysInFlight != 0 ||
                !TryGetWritableChannelLocked(channelHandle, owner, out var current) ||
                current.Generation != generation) return false;
            return playing;
        }
    }

    /// <inheritdoc/>
    public void StopChannel(int channelHandle) => StopChannel(channelHandle, null);

    internal void StopChannel(int channelHandle, PlaybackOwner? owner, bool throwOnFailure = true)
    {
        StoppingChannelState stopState;
        lock (_gate)
        {
            if (_playback.StoppingChannels.TryGetValue(channelHandle, out StoppingChannelState? existingStop))
            {
                if (!OwnsChannel(existingStop.RemovedActive, owner)) return;
                stopState = existingStop;
                stopState.Count++;
            }
            else
            {
                if (!_activeChannels.TryGetValue(channelHandle, out var active) || !OwnsChannel(active, owner))
                {
                    return;
                }

                _activeChannels.Remove(channelHandle);
                _spatialChannels.Remove(channelHandle, out SpatialChannelState? spatial);
                stopState = new StoppingChannelState
                {
                    Count = 1,
                    RemovedActive = active,
                    RemovedSpatial = spatial,
                };
                RetireVolumeSyncLocked(channelHandle);
                _playback.StoppingChannels[channelHandle] = stopState;
            }
            if (!HasAnyNative3dChannelLocked())
            {
                ClearCachedListenerLocked();
            }
        }

        bool stopped = false;
        try
        {
            stopped = bridge.TryStopAudio(channelHandle, stopState.RemovedActive.BridgeToken);
            if (!stopped && throwOnFailure)
            {
                throw new InvalidOperationException($"Failed to stop audio channel {channelHandle}.");
            }
        }
        catch (Exception ex) when (throwOnFailure && ex is not InvalidOperationException)
        {
            throw new InvalidOperationException($"Failed to stop audio channel {channelHandle}. {ex.Message}", ex);
        }
        finally
        {
            lock (_gate)
            {
                if (stopped)
                {
                    stopState.Succeeded = true;
                }

                stopState.Count--;
                if (stopState.Count == 0 && _playback.StoppingChannels.TryGetValue(channelHandle, out var current)
                    && ReferenceEquals(current, stopState))
                {
                    // Keep failed unloads in the stopping set for the next frame. Do not
                    // restore gain or expose a channel that no longer has a live owner.
                    bool retryOnUnload = !stopState.Succeeded && stopState.RemovedActive.Owner?.Unloaded == true;
                    if (!retryOnUnload) _playback.StoppingChannels.Remove(channelHandle);
                    if (!stopState.Succeeded && !retryOnUnload)
                    {
                        // The backend may have muted playback before failing. Reapply the
                        // desired gain even when the cache was clean before the stop.
                        _activeChannels[channelHandle] = stopState.RemovedActive with
                        {
                            VolumeDirty = true,
                            VolumeRetriesLeft = Max2dVolumeRepairRetries,
                        };
                        if (stopState.RemovedSpatial is { } spatial)
                        {
                            _spatialChannels[channelHandle] = spatial with { LastAppliedVolume = float.NaN };
                        }
                    }
                    _playback.UpdateRetentionLocked();
                }
            }
        }
    }

    internal void Unload(PlaybackOwner owner)
    {
        int[] handles;
        lock (_gate)
        {
            if (owner.Unloaded) return;
            owner.Unloaded = true;
            handles = [.. _activeChannels.Where(pair => pair.Value.Owner == owner).Select(pair => pair.Key)];
        }
        foreach (int handle in handles) TryStopUnloadedChannel(handle, owner);
        // Only release the session after any failed stops are visible to its next host.
        lock (_gate) { _playback.LiveOwners--; }
    }

    private void TryStopUnloadedChannel(int handle, PlaybackOwner owner)
    {
        try { StopChannel(handle, owner, throwOnFailure: false); }
        catch { /* Failed stops remain queued until success or replacement. */ }
    }

    private bool? QueryPlayback(int handle)
    {
        try
        {
            return bridge.TryQueryAudioPlaying(handle, out bool playing) ? playing : null;
        }
        catch (Exception)
        {
            // A legacy bridge can throw from IsAudioPlaying. Unknown playback
            // confirms neither completion for pruning nor playback for reuse.
            return null;
        }
    }

    // Playback is shared across runtimes, but each service drives its own frames.
    // A bridge callback can retire this service and queue work on its successor.
    internal void RetireFrames() => _framesRetired = true;

    /// <summary>
    /// Updates distance attenuation for all active 3D spatial channels on the game thread
    /// and prunes channels that have finished playing.
    /// </summary>
    public void TickSpatialChannels()
    {
        if (_framesRetired) return;
        KeyValuePair<int, SpatialChannelState>[] snapshot;
        List<(int Handle, PlaybackOwner Owner)>? pendingStops = null;
        List<(int Handle, long Generation)>? nonSpatialActive = null;
        List<(int Handle, long Generation)>? dirtyNonSpatial = null;
        bool canQueryPlaying = bridge.SupportsAudioPlayingQuery;
        if (_framesRetired) return;
        lock (_gate)
        {
            foreach (var (handle, stop) in _playback.StoppingChannels)
            {
                if (stop.Count == 0 && stop.RemovedActive.Owner is { Unloaded: true } owner)
                {
                    pendingStops ??= [];
                    pendingStops.Add((handle, owner));
                }
            }
            snapshot = _spatialChannels.Count == 0 ? [] : [.. _spatialChannels];
            if (_activeChannels.Count > _spatialChannels.Count)
            {
                foreach (var (ch, entry) in _activeChannels)
                {
                    if (!_spatialChannels.ContainsKey(ch))
                    {
                        if (canQueryPlaying)
                        {
                            nonSpatialActive ??= [];
                            nonSpatialActive.Add((ch, entry.Generation));
                        }

                        if (entry.VolumeDirty && entry.VolumeRetriesLeft > 0)
                        {
                            dirtyNonSpatial ??= [];
                            dirtyNonSpatial.Add((ch, entry.Generation));
                        }
                    }
                }
            }
        }

        if (pendingStops is not null)
        {
            foreach (var (handle, owner) in pendingStops)
            {
                TryStopUnloadedChannel(handle, owner);
                if (_framesRetired) return;
            }
        }

        if (nonSpatialActive is not null)
        {
            List<(int Handle, long Generation)>? endedNonSpatial = null;
            foreach (var (ch, gen) in nonSpatialActive)
            {
                bool? playing = QueryPlayback(ch);
                if (_framesRetired) return;
                if (playing == false)
                {
                    endedNonSpatial ??= [];
                    endedNonSpatial.Add((ch, gen));
                }
            }

            if (endedNonSpatial is not null)
            {
                lock (_gate)
                {
                    foreach (var (ch, gen) in endedNonSpatial)
                    {
                        if (_activeChannels.TryGetValue(ch, out var curEntry) &&
                            curEntry.Generation == gen &&
                            !_spatialChannels.ContainsKey(ch))
                        {
                            RemoveChannelLocked(ch);
                        }
                    }
                }
            }
        }

        if (dirtyNonSpatial is not null)
        {
            foreach (var (ch, gen) in dirtyNonSpatial)
            {
                ChannelVolumeSync? retry2d = null;
                lock (_gate)
                {
                    if (_activeChannels.TryGetValue(ch, out var curEntry) &&
                        curEntry.Generation == gen &&
                        !_spatialChannels.ContainsKey(ch) &&
                        curEntry.VolumeDirty &&
                        curEntry.VolumeRetriesLeft > 0)
                    {
                        _activeChannels[ch] = curEntry with { VolumeRetriesLeft = curEntry.VolumeRetriesLeft - 1 };
                        retry2d = QueueChannelVolumeLocked(ch, curEntry.DesiredVolume, gen);
                    }
                }

                if (retry2d is not null)
                {
                    try
                    {
                        DrainChannelVolume(ch, retry2d);
                    }
                    catch
                    {
                        // Isolate per-channel background retry failures so remaining frame work proceeds.
                    }
                    if (_framesRetired) return;
                }
            }
        }

        if (snapshot.Length == 0)
        {
            return;
        }

        CameraState camera = bridge.GetCameraState();
        if (_framesRetired) return;
        long epoch = Interlocked.Increment(ref _playback.ListenerReadEpoch);
        bool hasNative3d = false;
        bool hasFallback2d = false;
        foreach (var (_, state) in snapshot)
        {
            if (state.IsNative3d)
            {
                hasNative3d = true;
            }
            else
            {
                hasFallback2d = true;
            }

            if (hasNative3d && hasFallback2d)
            {
                break;
            }
        }
        WorldPosition3D? listener = hasFallback2d
            ? (camera.IsValid ? camera.Target : bridge.GetLocalPlayerEntity()?.Position)
            : null;
        if (_framesRetired) return;
        if (hasNative3d)
        {
            PushNativeListener3d(camera, epoch, force: false, background: true);
        }
        List<(int Handle, long Generation)>? ended = null;

        foreach (var (handle, state) in snapshot)
        {
            if (_framesRetired) return;
            bool? playing = canQueryPlaying ? QueryPlayback(handle) : null;
            if (_framesRetired) return;
            if (playing == false)
            {
                ended ??= [];
                ended.Add((handle, state.Generation));
                continue;
            }

            if (state.IsNative3d)
            {
                if (!float.IsFinite(state.LastAppliedVolume))
                {
                    ChannelVolumeSync? retryNative = null;
                    lock (_gate)
                    {
                        if (_spatialChannels.TryGetValue(handle, out SpatialChannelState? current) &&
                            current.Generation == state.Generation &&
                            current.IsNative3d &&
                            !float.IsFinite(current.LastAppliedVolume))
                        {
                            retryNative = QueueChannelVolumeLocked(handle, current.BaseVolume, current.Generation);
                        }
                    }

                    if (retryNative is not null)
                    {
                        try
                        {
                            DrainChannelVolume(handle, retryNative);
                        }
                        catch
                        {
                            // Isolate per-channel background retry failures so remaining frame work proceeds.
                        }
                    }
                }

                continue;
            }

            float nextVolume = ComputeAttenuatedVolume(state.X, state.Y, state.Z, state.BaseVolume, state.MaxDistance, listener);
            if (!float.IsFinite(state.LastAppliedVolume) || MathF.Abs(nextVolume - state.LastAppliedVolume) >= 1e-4f)
            {
                ChannelVolumeSync? volumeToApply = null;
                lock (_gate)
                {
                    if (_spatialChannels.TryGetValue(handle, out SpatialChannelState? current) &&
                        current.Generation == state.Generation &&
                        !current.IsNative3d)
                    {
                        if (current.X != state.X || current.Y != state.Y || current.Z != state.Z ||
                            current.MaxDistance != state.MaxDistance || current.BaseVolume != state.BaseVolume)
                        {
                            nextVolume = ComputeAttenuatedVolume(current.X, current.Y, current.Z, current.BaseVolume, current.MaxDistance, listener);
                        }

                        if (!float.IsFinite(current.LastAppliedVolume) || MathF.Abs(nextVolume - current.LastAppliedVolume) >= 1e-4f)
                        {
                            volumeToApply = QueueChannelVolumeLocked(handle, nextVolume, current.Generation);
                        }
                    }
                }

                if (volumeToApply is not null)
                {
                    try
                    {
                        DrainChannelVolume(handle, volumeToApply);
                    }
                    catch
                    {
                        // Isolate per-channel background retry failures so remaining frame work proceeds.
                    }
                }
            }
        }

        if (_framesRetired) return;
        if (ended is not null)
        {
            lock (_gate)
            {
                foreach (var (ch, gen) in ended)
                {
                    if (_spatialChannels.TryGetValue(ch, out SpatialChannelState? current) &&
                        current.Generation == gen)
                    {
                        RemoveChannelLocked(ch);
                    }
                }

                if (!HasAnyNative3dChannelLocked())
                {
                    ClearCachedListenerLocked();
                }
            }
        }
    }

    // Always call under _gate. Marks any existing volume sync stopped and removes it.
    private void RetireVolumeSyncLocked(int channelHandle)
    {
        if (_volumeSync.Remove(channelHandle, out ChannelVolumeSync? existing))
        {
            existing.Stopped = true;
            existing.HasPending = false;
        }
    }

    // Always call under _gate.
    private void RemoveChannelLocked(int channelHandle)
    {
        _activeChannels.Remove(channelHandle);
        _spatialChannels.Remove(channelHandle);
        RetireVolumeSyncLocked(channelHandle);
        _playback.UpdateRetentionLocked();
    }

    // Always call under _gate. Returns non-null sync when the caller must drain outside _gate.
    private ChannelVolumeSync? QueueChannelVolumeLocked(int channelHandle, float volume, long expectedGeneration)
    {
        if (_volumeSync.TryGetValue(channelHandle, out ChannelVolumeSync? sync))
        {
            if (sync.Generation != expectedGeneration)
            {
                sync.Stopped = true;
                sync.HasPending = false;
                sync = new ChannelVolumeSync { DesiredVolume = volume, Generation = expectedGeneration, HasPending = true };
                _volumeSync[channelHandle] = sync;
            }
            else
            {
                sync.DesiredVolume = volume;
                sync.HasPending = true;
                if (sync.Applying)
                {
                    return null;
                }
            }
        }
        else
        {
            sync = new ChannelVolumeSync { DesiredVolume = volume, Generation = expectedGeneration, HasPending = true };
            _volumeSync[channelHandle] = sync;
        }

        sync.Applying = true;
        sync.BridgeToken = _activeChannels[channelHandle].BridgeToken;
        if (sync.BridgeToken == 0)
        {
            int count = _playback.LegacyVolumeDrains.GetValueOrDefault(channelHandle).Count;
            _playback.LegacyVolumeDrains[channelHandle] = (this, count + 1);
        }
        return sync;
    }

    // The channel already holds the newest base gain, including changes during the write.
    private void DeferVolumeWriteLocked(int handle)
    {
        if (_spatialChannels.TryGetValue(handle, out var spatial))
        {
            _spatialChannels[handle] = spatial with { LastAppliedVolume = float.NaN };
        }
        else if (_activeChannels.TryGetValue(handle, out var active))
        {
            _activeChannels[handle] = active with { VolumeDirty = true, VolumeRetriesLeft = Max2dVolumeRepairRetries };
        }
    }

    private void FinishVolumeDrainLocked(int handle, ChannelVolumeSync sync)
    {
        sync.Applying = false;
        sync.HasPending = false;
        if (sync.BridgeToken != 0) return;

        var (publisher, count) = _playback.LegacyVolumeDrains[handle];
        if (count == 1)
        {
            _playback.LegacyVolumeDrains.Remove(handle);
        }
        else
        {
            _playback.LegacyVolumeDrains[handle] = (publisher, count - 1);
        }
    }

    /// <summary>
    /// Drains queued volume updates for <paramref name="channelHandle"/> outside <c>_gate</c>.
    /// </summary>
    /// <remarks>
    /// Coalescing and error-attribution contract: concurrent callers that find <c>Applying == true</c>
    /// update <c>DesiredVolume</c> and return immediately without blocking or observing later drain errors.
    /// The draining thread advances <c>LastAppliedVolume</c> only after <c>bridge.TrySetAudioVolume</c> returns
    /// <see langword="true"/> (guarded by <c>!sync.Stopped &amp;&amp; ReferenceEquals(cur, sync)</c> so recycled handles are never overwritten).
    /// On failure or exception, <c>LastAppliedVolume</c> is invalidated to <see cref="float.NaN"/> so the next tick
    /// retries, the first exception is captured via <see cref="ExceptionDispatchInfo"/> (later exceptions
    /// during the same drain are discarded), and <c>firstError</c> is rethrown on the draining thread.
    /// A callback can keep queuing new gains. After a bounded number of writes the next
    /// frame applies the latest requested gain using the existing repair path.
    /// </remarks>
    private void DrainChannelVolume(int channelHandle, ChannelVolumeSync sync)
    {
        AudioService service = this;
        ExceptionDispatchInfo? firstError = null;
        for (int writes = 0; ; writes++)
        {
            float vol;
            lock (_gate)
            {
                ChannelVolumeSync? cur = null;
                if (sync.Stopped ||
                    !service._volumeSync.TryGetValue(channelHandle, out cur) ||
                    !ReferenceEquals(cur, sync) ||
                    !sync.HasPending || writes >= MaxWritesPerVolumeDrain)
                {
                    if (!sync.Stopped && ReferenceEquals(cur, sync))
                    {
                        if (sync.HasPending) service.DeferVolumeWriteLocked(channelHandle);
                        service._volumeSync.Remove(channelHandle);
                    }
                    FinishVolumeDrainLocked(channelHandle, sync);
                    break;
                }

                vol = sync.DesiredVolume;
                sync.HasPending = false;
                sync.RepairPending = false;
            }

            float applied = float.NaN;
            try
            {
                if (service.bridge.TrySetAudioVolume(channelHandle, vol, sync.BridgeToken))
                {
                    applied = vol;
                }
            }
            catch (Exception ex)
            {
                firstError ??= ExceptionDispatchInfo.Capture(ex);
            }

            lock (_gate)
            {
                if (sync.BridgeToken == 0)
                {
                    service = _playback.LegacyVolumeDrains[channelHandle].Publisher;
                }
                if (service.ReconcileDrainOutcomeLocked(channelHandle, sync, applied) is { } repair)
                {
                    FinishVolumeDrainLocked(channelHandle, sync);
                    sync = repair;
                }
            }
        }

        firstError?.Throw();
    }

    // Always call under _gate. Updates cache for the current generation or repairs recycled
    // spatial AND ordinary 2D replacement channels after a late write from a stopped/older sync.
    private ChannelVolumeSync? ReconcileDrainOutcomeLocked(
        int channelHandle, ChannelVolumeSync sync, float appliedOrNaN)
    {
        long bridgeToken = sync.BridgeToken;
        if (bridgeToken == 0 && _playback.PlaysInFlight != 0)
        {
            _playback.LegacyWritesDuringPlay.Add(channelHandle);
        }

        // Conditional writes cannot have touched a different instance. Leave its cache
        // and any in-flight update alone. Legacy bridges still need late-write repair.
        if (bridgeToken != 0 && _activeChannels.GetValueOrDefault(channelHandle).BridgeToken != bridgeToken)
        {
            return null;
        }

        _volumeSync.TryGetValue(channelHandle, out ChannelVolumeSync? cur);
        bool isCurrentSync = !sync.Stopped && ReferenceEquals(cur, sync);
        // A successful write also satisfies an identical request made by its callback.
        // A late tokenless write may have overwritten it and still needs a repair.
        if (isCurrentSync && !sync.RepairPending && appliedOrNaN == sync.DesiredVolume)
        {
            sync.HasPending = false;
        }

        if (_spatialChannels.TryGetValue(channelHandle, out SpatialChannelState? current))
        {
            if (isCurrentSync && current.Generation == sync.Generation)
            {
                _spatialChannels[channelHandle] = current with { LastAppliedVolume = appliedOrNaN };
                return null;
            }
            if (sync.Stopped || !ReferenceEquals(cur, sync) ||
                current.Generation != sync.Generation)
            {
                float repairVol = current.IsNative3d ? current.BaseVolume : current.LastAppliedVolume;
                _spatialChannels[channelHandle] = current with { LastAppliedVolume = float.NaN };
                if (cur is not null && !ReferenceEquals(cur, sync) && cur.Applying)
                {
                    cur.HasPending = cur.RepairPending = true;
                    return null;
                }
                if (float.IsFinite(repairVol))
                {
                    return QueueChannelVolumeLocked(channelHandle, repairVol, current.Generation);
                }
            }
            return null;
        }

        // Ordinary 2D replacement channel: TickSpatialChannels refreshes dirty 2D entries with bounded retries.
        if (_activeChannels.TryGetValue(channelHandle, out var active2d))
        {
            if (isCurrentSync && active2d.Generation == sync.Generation)
            {
                bool succeeded = float.IsFinite(appliedOrNaN);
                if (succeeded)
                {
                    if (active2d.VolumeDirty || active2d.VolumeRetriesLeft != 0)
                    {
                        _activeChannels[channelHandle] = active2d with { VolumeDirty = false, VolumeRetriesLeft = 0 };
                    }
                }
                else
                {
                    int retries = active2d.VolumeDirty ? active2d.VolumeRetriesLeft : Max2dVolumeRepairRetries;
                    _activeChannels[channelHandle] = active2d with { VolumeDirty = retries > 0, VolumeRetriesLeft = retries };
                }
                return null;
            }

            if (sync.Stopped || !ReferenceEquals(cur, sync) ||
                active2d.Generation != sync.Generation)
            {
                _activeChannels[channelHandle] = active2d with { VolumeDirty = true, VolumeRetriesLeft = Max2dVolumeRepairRetries };
                if (cur is not null && !ReferenceEquals(cur, sync) && cur.Applying)
                {
                    cur.HasPending = cur.RepairPending = true;
                    return null;
                }
                if (float.IsFinite(active2d.DesiredVolume))
                {
                    return QueueChannelVolumeLocked(channelHandle, active2d.DesiredVolume, active2d.Generation);
                }
            }
        }

        return null;
    }

    // Always call under _gate.
    private bool HasAnyNative3dChannelLocked()
    {
        foreach (SpatialChannelState state in _spatialChannels.Values)
        {
            if (state.IsNative3d)
            {
                return true;
            }
        }

        return false;
    }

    // Always call under _gate (fixed lock order: _gate -> _playback.ListenerPushGate).
    private void ClearCachedListenerLocked()
    {
        lock (_playback.ListenerPushGate)
        {
            _playback.HasLastListener = false;
            _playback.ListenerRevision++;
        }
    }

    private WorldPosition3D? TryGetListenerPosition()
    {
        CameraState camera = bridge.GetCameraState();
        if (camera.IsValid)
        {
            return camera.Target;
        }

        return bridge.GetLocalPlayerEntity()?.Position;
    }

    private static bool TryNormalize3(ref float x, ref float y, ref float z, float fallbackX, float fallbackY, float fallbackZ)
    {
        float scale = MathF.Max(MathF.Abs(x), MathF.Max(MathF.Abs(y), MathF.Abs(z)));
        if (!float.IsFinite(scale) || scale <= 1e-6f)
        {
            x = fallbackX; y = fallbackY; z = fallbackZ;
            return false;
        }

        x /= scale;
        y /= scale;
        z /= scale;
        float len = MathF.Sqrt((x * x) + (y * y) + (z * z));
        if (!float.IsFinite(len) || len <= 1e-6f)
        {
            x = fallbackX; y = fallbackY; z = fallbackZ;
            return false;
        }

        x /= len;
        y /= len;
        z /= len;
        return true;
    }

    private void PushNativeListener3d(CameraState camera, long epoch, bool force, bool background = false)
    {
        if (!camera.IsValid ||
            !float.IsFinite(camera.Position.X) || !float.IsFinite(camera.Position.Y) || !float.IsFinite(camera.Position.Z) ||
            !float.IsFinite(camera.Target.X) || !float.IsFinite(camera.Target.Y) || !float.IsFinite(camera.Target.Z))
        {
            return;
        }

        float px = camera.Target.X;
        float py = camera.Target.Y;
        float pz = camera.Target.Z;
        // Subtract and normalize in double so finite extremes (e.g. -3e38f vs +3e38f) do not overflow to +Inf.
        double dfx = (double)px - camera.Position.X;
        double dfy = (double)py - camera.Position.Y;
        double dfz = (double)pz - camera.Position.Z;
        float fx = 0f, fy = 1f, fz = 0f;
        double fscale = Math.Max(Math.Abs(dfx), Math.Max(Math.Abs(dfy), Math.Abs(dfz)));
        if (double.IsFinite(fscale) && fscale > 1e-6)
        {
            dfx /= fscale;
            dfy /= fscale;
            dfz /= fscale;
            double flen = Math.Sqrt((dfx * dfx) + (dfy * dfy) + (dfz * dfz));
            if (double.IsFinite(flen) && flen > 1e-6)
            {
                fx = (float)(dfx / flen);
                fy = (float)(dfy / flen);
                fz = (float)(dfz / flen);
            }
        }

        // PoE 3.29 is Z-down (world up (0, 0, -1)) with a left-handed camera basis.
        // Using FMOD Core 2.03 default LH (FMOD_INIT_NORMAL = 0x0, +right = up x fwd) with true
        // world_up = (0, 0, -1) matches all three camera axes (right, up, forward) with zero elevation flip.
        // Gram-Schmidt orthogonalize up against fwd so FMOD always receives perpendicular unit vectors.
        float ux = 0f, uy = 0f, uz = -1f;
        float dot = (ux * fx) + (uy * fy) + (uz * fz);
        if (MathF.Abs(dot) > 0.99f)
        {
            ux = 0f; uy = 1f; uz = 0f;
            dot = (ux * fx) + (uy * fy) + (uz * fz);
        }

        ux -= dot * fx;
        uy -= dot * fy;
        uz -= dot * fz;
        _ = TryNormalize3(ref ux, ref uy, ref uz, 0f, 0f, -1f);

        if (!float.IsFinite(px) || !float.IsFinite(py) || !float.IsFinite(pz) ||
            !float.IsFinite(fx) || !float.IsFinite(fy) || !float.IsFinite(fz) ||
            !float.IsFinite(ux) || !float.IsFinite(uy) || !float.IsFinite(uz))
        {
            return;
        }

        long revision;
        lock (_playback.ListenerPushGate)
        {
            if (epoch < _playback.LastListenerEpoch)
            {
                return;
            }

            if (!force && _playback.HasLastListener &&
                MathF.Abs(px - _playback.LastListenerPosX) < 1e-3f &&
                MathF.Abs(py - _playback.LastListenerPosY) < 1e-3f &&
                MathF.Abs(pz - _playback.LastListenerPosZ) < 1e-3f &&
                MathF.Abs(fx - _playback.LastListenerFwdX) < 1e-4f &&
                MathF.Abs(fy - _playback.LastListenerFwdY) < 1e-4f &&
                MathF.Abs(fz - _playback.LastListenerFwdZ) < 1e-4f &&
                MathF.Abs(ux - _playback.LastListenerUpX) < 1e-4f &&
                MathF.Abs(uy - _playback.LastListenerUpY) < 1e-4f &&
                MathF.Abs(uz - _playback.LastListenerUpZ) < 1e-4f)
            {
                return;
            }

            revision = _playback.ListenerRevision;
        }

        // Keep retrying each frame even when a custom listener throws. Report
        // the first background error until recovery and preserve direct call errors.
        bool applied;
        try
        {
            applied = bridge.SetAudioListener3d(px, py, pz, fx, fy, fz, ux, uy, uz);
        }
        catch (Exception ex)
        {
            bool report;
            lock (_playback.ListenerPushGate)
            {
                _playback.HasLastListener = false;
                _playback.ListenerRevision++;
                report = background && !_playback.ListenerErrorReported;
                if (report) _playback.ListenerErrorReported = true;
            }
            if (!background) throw;
            if (report) Console.Error.WriteLine($"Audio listener update failed ({ex.GetType().Name}): {ex.Message}");
            return;
        }

        if (applied)
        {
            lock (_playback.ListenerPushGate)
            {
                _playback.ListenerErrorReported = false;
                if (revision == _playback.ListenerRevision && epoch >= _playback.LastListenerEpoch)
                {
                    _playback.HasLastListener = true;
                    _playback.LastListenerEpoch = epoch;
                    _playback.LastListenerPosX = px; _playback.LastListenerPosY = py; _playback.LastListenerPosZ = pz;
                    _playback.LastListenerFwdX = fx; _playback.LastListenerFwdY = fy; _playback.LastListenerFwdZ = fz;
                    _playback.LastListenerUpX = ux; _playback.LastListenerUpY = uy; _playback.LastListenerUpZ = uz;
                }
                else
                {
                    _playback.HasLastListener = false;
                }

                // Overlapping writes can reach the backend in either order.
                // Invalidate any other in-flight writer's snapshot on every completion.
                _playback.ListenerRevision++;
            }
        }
        else
        {
            // A failed listener update may still have partially updated native listener/fallback volumes;
            // always invalidate cached listener state so A -> failed B -> A forces a resync.
            lock (_playback.ListenerPushGate)
            {
                _playback.HasLastListener = false;
                _playback.ListenerRevision++;
            }
        }
    }

    private float ComputeAttenuatedVolume(float x, float y, float z, float baseVolume, float maxDistance) =>
        ComputeAttenuatedVolume(x, y, z, baseVolume, maxDistance, TryGetListenerPosition());

    private static float ComputeAttenuatedVolume(
        float x,
        float y,
        float z,
        float baseVolume,
        float maxDistance,
        WorldPosition3D? listener)
    {
        float clampedBase = ClampVolume(baseVolume);
        if (listener is null ||
            !float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z) ||
            !float.IsFinite(maxDistance) || maxDistance <= 0f ||
            !float.IsFinite(listener.Value.X) || !float.IsFinite(listener.Value.Y) || !float.IsFinite(listener.Value.Z))
        {
            return clampedBase;
        }

        double dx = (double)x - listener.Value.X;
        double dy = (double)y - listener.Value.Y;
        double dz = (double)z - listener.Value.Z;
        double distance = Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
        float gain = (float)Math.Clamp(1.0 - (distance / maxDistance), 0.0, 1.0);
        return Math.Clamp(clampedBase * gain, 0f, 1f);
    }

    private static void ValidateSpatialParams(float x, float y, float z, float maxDistance)
    {
        if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
        {
            throw new ArgumentOutOfRangeException(nameof(x), "Spatial audio coordinates must be finite numbers.");
        }

        if (!float.IsFinite(maxDistance) || maxDistance <= 0f)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDistance), "Spatial audio maxDistance must be a finite positive value.");
        }
    }
}

/// <summary>Managed <see cref="IStatsService"/> implementation.</summary>
public sealed class StatsService(INativeBridge bridge) : IStatsService, IDisposable
{
    private readonly Dictionary<string, List<Action<int>>> _listeners = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(uint EntityId, int StatId), List<Action<int>>> _numericListeners = [];
    private readonly List<Action<uint, int, int>> _anyNumericListeners = [];
    private readonly Dictionary<string, (bool Existed, int Value)> _namedBaselines =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<(string Owner, int Value)>> _namedStacks =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(uint EntityId, int StatId), (bool Existed, int Value)> _numericBaselines = [];
    private readonly Dictionary<(uint EntityId, int StatId), List<(string Owner, int Value)>> _numericStacks = [];
    private readonly Lock _gate = new();
    private IDisposable? _nativeStatSub;
    private bool _disposed;

    /// <inheritdoc/>
    public int GetStat(string statKey, int defaultValue = 0) => bridge.ReadStat(statKey, defaultValue);

    /// <inheritdoc/>
    public void SetLocalStat(string statKey, int value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(statKey);
        bridge.WriteLocalStat(statKey, value);
        lock (_gate)
        {
            _namedBaselines[statKey] = (true, value);
        }

        NotifyNamedListeners(statKey, value);
    }

    internal void SetLocalStatForOwner(string owner, string statKey, int value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(statKey);
        bridge.WriteLocalStat(statKey, value);
        lock (_gate)
        {
            if (!_namedStacks.TryGetValue(statKey, out List<(string Owner, int Value)>? stack))
            {
                stack = [];
                _namedStacks[statKey] = stack;
            }

            stack.RemoveAll(e => string.Equals(e.Owner, owner, StringComparison.OrdinalIgnoreCase));
            stack.Add((owner, value));
        }

        NotifyNamedListeners(statKey, value);
    }

    internal void SetLocalStatForOwner(string owner, uint entityId, int statId, int value)
    {
        var key = (entityId, statId);
        bool haveBaseline;
        lock (_gate)
        {
            haveBaseline = _numericBaselines.ContainsKey(key);
        }

        bool existed = false;
        int prior = 0;
        if (!haveBaseline)
        {
            existed = bridge.TryReadEntityStat(entityId, statId, out prior);
        }

        bridge.SetLocalEntityStat(entityId, statId, value);
        lock (_gate)
        {
            if (!_numericBaselines.ContainsKey(key))
            {
                _numericBaselines[key] = (existed, prior);
            }

            if (!_numericStacks.TryGetValue(key, out List<(string Owner, int Value)>? stack))
            {
                stack = [];
                _numericStacks[key] = stack;
            }

            stack.RemoveAll(e => string.Equals(e.Owner, owner, StringComparison.OrdinalIgnoreCase));
            stack.Add((owner, value));
        }

        DispatchNumericStatChanged(entityId, statId, value);
    }

    internal void ClearLocalStatsForOwner(string owner)
    {
        List<(string Key, bool Remove, int Value)> namedOps = [];
        List<(uint EntityId, int StatId, bool Remove, int Value)> numericOps = [];
        lock (_gate)
        {
            foreach (KeyValuePair<string, List<(string Owner, int Value)>> kv in _namedStacks.ToArray())
            {
                List<(string Owner, int Value)> stack = kv.Value;
                if (stack.Count == 0)
                {
                    _namedStacks.Remove(kv.Key);
                    continue;
                }

                bool wasTop = string.Equals(stack[^1].Owner, owner, StringComparison.OrdinalIgnoreCase);
                int removed = stack.RemoveAll(e => string.Equals(e.Owner, owner, StringComparison.OrdinalIgnoreCase));
                if (removed == 0 || !wasTop)
                {
                    if (stack.Count == 0)
                    {
                        _namedStacks.Remove(kv.Key);
                    }

                    continue;
                }

                if (stack.Count > 0)
                {
                    namedOps.Add((kv.Key, false, stack[^1].Value));
                }
                else
                {
                    _namedStacks.Remove(kv.Key);
                    if (_namedBaselines.TryGetValue(kv.Key, out (bool Existed, int Value) baseline) && baseline.Existed)
                    {
                        namedOps.Add((kv.Key, false, baseline.Value));
                    }
                    else
                    {
                        namedOps.Add((kv.Key, true, 0));
                    }
                }
            }

            foreach (KeyValuePair<(uint EntityId, int StatId), List<(string Owner, int Value)>> kv in
                _numericStacks.ToArray())
            {
                List<(string Owner, int Value)> stack = kv.Value;
                if (stack.Count == 0)
                {
                    _numericStacks.Remove(kv.Key);
                    _numericBaselines.Remove(kv.Key);
                    continue;
                }

                bool wasTop = string.Equals(stack[^1].Owner, owner, StringComparison.OrdinalIgnoreCase);
                int removed = stack.RemoveAll(e => string.Equals(e.Owner, owner, StringComparison.OrdinalIgnoreCase));
                if (removed == 0 || !wasTop)
                {
                    if (stack.Count == 0)
                    {
                        _numericStacks.Remove(kv.Key);
                        _numericBaselines.Remove(kv.Key);
                    }

                    continue;
                }

                if (stack.Count > 0)
                {
                    numericOps.Add((kv.Key.EntityId, kv.Key.StatId, false, stack[^1].Value));
                }
                else
                {
                    _numericStacks.Remove(kv.Key);
                    if (_numericBaselines.Remove(kv.Key, out (bool Existed, int Value) baseline) && baseline.Existed)
                    {
                        numericOps.Add((kv.Key.EntityId, kv.Key.StatId, false, baseline.Value));
                    }
                    else
                    {
                        numericOps.Add((kv.Key.EntityId, kv.Key.StatId, true, 0));
                    }
                }
            }
        }

        foreach ((string key, bool remove, int val) in namedOps)
        {
            if (remove)
            {
                try { bridge.RemoveLocalStat(key); }
                catch { }
                NotifyNamedListeners(key, 0);
            }
            else
            {
                try { bridge.WriteLocalStat(key, val); }
                catch { }
                NotifyNamedListeners(key, val);
            }
        }

        foreach ((uint entityId, int statId, bool remove, int val) in numericOps)
        {
            if (remove)
            {
                bool removed = false;
                try { removed = bridge.TryRemoveLocalEntityStat(entityId, statId); }
                catch { }
                if (!removed)
                {
                    try { bridge.SetLocalEntityStat(entityId, statId, 0); }
                    catch { }
                }

                DispatchNumericStatChanged(entityId, statId, 0);
            }
            else
            {
                try { bridge.SetLocalEntityStat(entityId, statId, val); }
                catch { }
                DispatchNumericStatChanged(entityId, statId, val);
            }
        }
    }

    private void NotifyNamedListeners(string statKey, int value)
    {
        Action<int>[] snapshot;
        lock (_gate)
        {
            snapshot = _listeners.TryGetValue(statKey, out List<Action<int>>? list) ? [.. list] : [];
        }

        foreach (Action<int> listener in snapshot)
        {
            try { listener(value); }
            catch { }
        }
    }

    /// <inheritdoc/>
    public IDisposable OnStatChanged(string statKey, Action<int> listener)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(statKey);
        ArgumentNullException.ThrowIfNull(listener);
        lock (_gate)
        {
            if (!_listeners.TryGetValue(statKey, out List<Action<int>>? list))
            {
                list = [];
                _listeners[statKey] = list;
            }

            list.Add(listener);
        }

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                if (_listeners.TryGetValue(statKey, out List<Action<int>>? list))
                {
                    list.Remove(listener);
                }
            }
        });
    }

    /// <inheritdoc/>
    public int ReadStat(uint entityId, int statId) =>
        bridge.TryReadEntityStat(entityId, statId, out int value) ? value : 0;

    /// <inheritdoc/>
    public bool TryReadStat(uint entityId, int statId, out int value) =>
        bridge.TryReadEntityStat(entityId, statId, out value);

    /// <inheritdoc/>
    public void SetLocalStat(uint entityId, int statId, int value)
    {
        bridge.SetLocalEntityStat(entityId, statId, value);
        lock (_gate)
        {
            _numericBaselines[(entityId, statId)] = (true, value);
        }

        DispatchNumericStatChanged(entityId, statId, value);
    }

    /// <inheritdoc/>
    public IReadOnlyDictionary<int, int> GetAllStats(uint entityId) =>
        bridge.GetAllEntityStats(entityId);

    /// <inheritdoc/>
    public int ReadLocalPlayerStat(int statId) => ReadStat(0u, statId);

    /// <inheritdoc/>
    public bool TryReadLocalPlayerStat(int statId, out int value) => TryReadStat(0u, statId, out value);

    /// <inheritdoc/>
    public IReadOnlyDictionary<int, int> GetLocalPlayerStats() => GetAllStats(0u);

    /// <inheritdoc/>
    public IDisposable OnStatChanged(uint entityId, int statId, Action<int> listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        var key = (entityId, statId);
        lock (_gate)
        {
            if (!_numericListeners.TryGetValue(key, out List<Action<int>>? list))
            {
                list = [];
                _numericListeners[key] = list;
            }

            list.Add(listener);
            EnsureNativeStatSubscribedLocked();
        }

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                if (_numericListeners.TryGetValue(key, out List<Action<int>>? list))
                {
                    list.Remove(listener);
                    if (list.Count == 0)
                    {
                        _numericListeners.Remove(key);
                    }
                }

                ReleaseNativeStatIfUnusedLocked();
            }
        });
    }

    /// <inheritdoc/>
    public IDisposable OnAnyStatChanged(Action<uint, int, int> listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        lock (_gate)
        {
            _anyNumericListeners.Add(listener);
            EnsureNativeStatSubscribedLocked();
        }

        return new ActionDisposable(() =>
        {
            lock (_gate)
            {
                _anyNumericListeners.Remove(listener);
                ReleaseNativeStatIfUnusedLocked();
            }
        });
    }

    private void EnsureNativeStatSubscribedLocked()
    {
        if (!_disposed && _nativeStatSub is null && (_numericListeners.Count > 0 || _anyNumericListeners.Count > 0))
        {
            _nativeStatSub = bridge.RegisterStatChangedCallback(DispatchNumericStatChanged);
        }
    }

    private void ReleaseNativeStatIfUnusedLocked()
    {
        if (_numericListeners.Count == 0 && _anyNumericListeners.Count == 0 && _nativeStatSub is not null)
        {
            _nativeStatSub.Dispose();
            _nativeStatSub = null;
        }
    }

    private void DispatchNumericStatChanged(uint entityId, int statId, int newValue)
    {
        uint? localPlayerId = null;
        Action<int>[] exactListeners;
        Action<int>[] localAliasListeners = [];
        Action<uint, int, int>[] anyListeners;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            exactListeners = _numericListeners.TryGetValue((entityId, statId), out List<Action<int>>? exact) ? [.. exact] : [];
            if (entityId != 0 && _numericListeners.TryGetValue((0u, statId), out List<Action<int>>? zeroList))
            {
                localPlayerId = bridge.GetLocalPlayerEntity()?.EntityId;
                if (localPlayerId.HasValue && localPlayerId.Value == entityId)
                {
                    localAliasListeners = [.. zeroList];
                }
            }

            anyListeners = _anyNumericListeners.Count > 0 ? [.. _anyNumericListeners] : [];
        }

        foreach (Action<int> cb in exactListeners)
        {
            try { cb(newValue); } catch { }
        }

        foreach (Action<int> cb in localAliasListeners)
        {
            try { cb(newValue); } catch { }
        }

        foreach (Action<uint, int, int> cb in anyListeners)
        {
            try { cb(entityId, statId, newValue); } catch { }
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        IDisposable? sub;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            sub = _nativeStatSub;
            _nativeStatSub = null;
            _numericListeners.Clear();
            _anyNumericListeners.Clear();
            _listeners.Clear();
        }

        sub?.Dispose();
    }
}

/// <summary>Managed <see cref="IWorldService"/> implementation.</summary>
public sealed class WorldService(INativeBridge bridge, GameLifecycle lifecycle) : IWorldService, IDisposable
{
    private readonly Lock _lifecycleGate = new();
    private IDisposable? _entityLifecycleSub;
    private event Action<EntityLifecycleEventArgs>? _entitySpawned;
    private event Action<EntityLifecycleEventArgs>? _entityRemoved;
    private bool _disposed;

    /// <inheritdoc/>
    public event Action<EntityLifecycleEventArgs>? EntitySpawned
    {
        add { lock (_lifecycleGate) { _entitySpawned += value; EnsureEntityLifecycleSubscribedLocked(); } }
        remove { lock (_lifecycleGate) { _entitySpawned -= value; ReleaseEntityLifecycleIfUnusedLocked(); } }
    }

    /// <inheritdoc/>
    public event Action<EntityLifecycleEventArgs>? EntityRemoved
    {
        add { lock (_lifecycleGate) { _entityRemoved += value; EnsureEntityLifecycleSubscribedLocked(); } }
        remove { lock (_lifecycleGate) { _entityRemoved -= value; ReleaseEntityLifecycleIfUnusedLocked(); } }
    }
    /// <inheritdoc/>
    public string CurrentAreaId => lifecycle.CurrentAreaId ?? string.Empty;

    /// <inheritdoc/>
    public IReadOnlyCollection<WorldObjectInfo> Objects => bridge.GetWorldObjects();

    /// <inheritdoc/>
    public WorldObjectInfo? FindObject(uint objectId) =>
        bridge.GetWorldObjects().FirstOrDefault(o => o.ObjectId == objectId);

    /// <summary>
    /// Spawns a client-only world object from an extensionless <c>.ot</c> metadata path (optional <c>.ot</c> suffix).
    /// Non-<c>.ot</c> asset paths (e.g. <c>.ao</c>, <c>.epk</c>) are rejected by the native shim.
    /// </summary>
    public uint SpawnClientObject(string metadataPath, float x, float y, float z = 0f)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(metadataPath);
        return bridge.SpawnClientObject(metadataPath, x, y, z);
    }

    /// <summary>
    /// Spawns a client-only world object with yaw rotation and uniform scale from an extensionless <c>.ot</c> metadata path
    /// (optional <c>.ot</c> suffix). Non-<c>.ot</c> asset paths (e.g. <c>.ao</c>, <c>.epk</c>) are rejected by the native shim.
    /// </summary>
    public uint SpawnClientObject(string metadataPath, float x, float y, float z, float rotationRadians, float scale = 1.0f)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(metadataPath);
        if (!float.IsFinite(rotationRadians))
        {
            throw new ArgumentOutOfRangeException(nameof(rotationRadians), "Rotation must be a finite number.");
        }

        if (!float.IsFinite(scale) || scale <= 0f)
        {
            throw new ArgumentOutOfRangeException(nameof(scale), "Scale must be a finite positive number.");
        }

        return bridge.SpawnClientObject(metadataPath, x, y, z, rotationRadians, scale);
    }

    /// <inheritdoc/>
    public bool RemoveClientObject(uint objectId) => bridge.RemoveClientObject(objectId);

    /// <summary>
    /// Plays an effect on <paramref name="targetObjectId"/> using an extensionless <c>.ot</c> metadata path
    /// (optional <c>.ot</c> suffix), an <c>.ao</c> asset path, or a bare GEAL entity function name. Other asset
    /// paths (such as <c>.epk</c>) are rejected cleanly by the native shim.
    /// </summary>
    public void PlayEffect(uint targetObjectId, string effectPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(effectPath);
        bridge.PlayEffect(targetObjectId, effectPath);
    }

    private readonly HashSet<EffectHandle> _activeEffects = [];
    private readonly Lock _effectsGate = new();
    private readonly Lock _areaHookGate = new();
    private Action<string>? _onAreaLeft;
    private bool _areaHooked;

    private void EnsureAreaCleanupHooked()
    {
        if (Volatile.Read(ref _disposed) || Volatile.Read(ref _areaHooked)) return;
        lock (_areaHookGate)
        {
            if (Volatile.Read(ref _disposed) || _areaHooked) return;
            Action<string> onAreaLeft = _ => ClearActiveEffects();
            // Clear only on AreaLeft; AreaEntered can fire frames after CurrentAreaId
            // becomes non-null and would wipe newly spawned current-area effects.
            lifecycle.AreaLeft += onAreaLeft;
            _onAreaLeft = onAreaLeft;
            Volatile.Write(ref _areaHooked, true);
        }
    }

    private void ClearActiveEffects()
    {
        EffectHandle[] handles;
        lock (_effectsGate)
        {
            if (_activeEffects.Count == 0) return;
            handles = [.. _activeEffects];
            _activeEffects.Clear();
        }

        foreach (EffectHandle h in handles)
        {
            try { bridge.StopEffect(h, letParticlesFinish: false); }
            catch { }
        }
    }

    /// <inheritdoc/>
    public EffectHandle PlayEffect(string path, EffectPlacement placement)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (Volatile.Read(ref _disposed)) return EffectHandle.Invalid;
        EnsureAreaCleanupHooked();
        if (Volatile.Read(ref _disposed)) return EffectHandle.Invalid;

        EffectHandle handle = bridge.PlayEffect(path, placement);
        if (handle.IsValid)
        {
            bool stopImmediately = false;
            lock (_effectsGate)
            {
                if (Volatile.Read(ref _disposed)) stopImmediately = true;
                else _activeEffects.Add(handle);
            }

            if (stopImmediately)
            {
                try { bridge.StopEffect(handle, letParticlesFinish: false); }
                catch { }
                return EffectHandle.Invalid;
            }
        }

        return handle;
    }

    /// <inheritdoc/>
    public bool SetTransform(EffectHandle effect, WorldPosition3D position, float rotationRadians, float scale = 1f)
    {
        if (Volatile.Read(ref _disposed) || !effect.IsValid) return false;
        return bridge.SetEffectTransform(effect, position, rotationRadians, scale);
    }

    /// <inheritdoc/>
    public bool SetParameter(EffectHandle effect, string name, float x, float y = 0f, float z = 0f, float w = 0f)
    {
        if (Volatile.Read(ref _disposed) || !effect.IsValid || string.IsNullOrWhiteSpace(name)) return false;
        return bridge.SetEffectParameter(effect, name, x, y, z, w);
    }

    /// <inheritdoc/>
    public void Stop(EffectHandle effect, bool letParticlesFinish = true)
    {
        if (Volatile.Read(ref _disposed) || !effect.IsValid) return;
        lock (_effectsGate) { _activeEffects.Remove(effect); }
        bridge.StopEffect(effect, letParticlesFinish);
    }

    /// <inheritdoc/>
    public bool PreloadEffect(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (Volatile.Read(ref _disposed)) return false;
        return bridge.PreloadEffect(path);
    }

    /// <inheritdoc/>
    public WorldPosition3D? GetBoneWorldPosition(uint entityId, string boneName) =>
        TryGetBoneWorldPosition(entityId, boneName, out WorldPosition3D pos) ? pos : null;

    /// <inheritdoc/>
    public bool TryGetBoneWorldPosition(uint entityId, string boneName, out WorldPosition3D position)
    {
        position = default;
        if (Volatile.Read(ref _disposed) || string.IsNullOrWhiteSpace(boneName)) return false;
        return bridge.TryGetBoneWorldPosition(entityId, boneName, out position);
    }

    /// <inheritdoc/>
    public WorldEntitySnapshot? GetLocalPlayer() => bridge.GetLocalPlayerEntity();

    /// <inheritdoc/>
    public IReadOnlyList<WorldEntitySnapshot> GetEntities(WorldEntityQuery? query = null)
    {
        WorldEntityQuery? effectiveQuery = query;
        if (query is { MaxDistance: not null, Origin: null })
        {
            WorldEntitySnapshot? player = bridge.GetLocalPlayerEntity();
            if (player is not null)
            {
                effectiveQuery = query with { Origin = player.Position };
            }
        }

        IReadOnlyList<WorldEntitySnapshot> entities = bridge.GetWorldEntities(effectiveQuery);
        if (effectiveQuery is null)
        {
            return entities;
        }

        // Apply client-side guard filtering so Managed + Native + Simulated bridges have 100% identical query semantics.
        List<WorldEntitySnapshot>? filtered = null;
        float? maxDistSq = effectiveQuery.MaxDistance is float md && md >= 0f ? md * md : null;
        WorldPosition3D? origin = effectiveQuery.Origin;
        int maxResults = effectiveQuery.MaxResults ?? int.MaxValue;

        for (int i = 0; i < entities.Count; i++)
        {
            WorldEntitySnapshot e = entities[i];
            if (!MatchesQuery(e, effectiveQuery, origin, maxDistSq))
            {
                filtered ??= [.. entities.Take(i)];
                continue;
            }

            if (filtered is not null)
            {
                if (filtered.Count >= maxResults)
                {
                    break;
                }

                filtered.Add(e);
            }
            else if (i >= maxResults)
            {
                filtered = [.. entities.Take(maxResults)];
                break;
            }
        }

        return filtered ?? entities;
    }

    /// <inheritdoc/>
    public WorldEntitySnapshot? GetEntity(uint entityId) => bridge.GetWorldEntity(entityId);

    /// <inheritdoc/>
    public IReadOnlyList<WorldEntitySnapshot> GetWorldItems(bool filterVisibleOnly = false, float? maxDistance = null) =>
        GetEntities(new WorldEntityQuery(
            RequiredKind: WorldEntityKind.WorldItem,
            MaxDistance: maxDistance,
            FilterVisibleOnly: filterVisibleOnly));

    /// <inheritdoc/>
    public WorldPosition3D? GetEntityPosition(uint entityId)
    {
        if (bridge.GetWorldEntity(entityId) is { } entity)
        {
            return entity.Position;
        }

        if (FindObject(entityId) is { } obj)
        {
            return new WorldPosition3D(obj.X, obj.Y, obj.Z);
        }

        return null;
    }

    /// <inheritdoc/>
    public uint GetPlayerAllocationKey(uint entityId = 0) => bridge.GetPlayerAllocationKey(entityId);

    /// <inheritdoc/>
    public WorldItemAllocationInfo? GetWorldItemAllocation(uint entityId) => bridge.GetWorldItemAllocation(entityId);

    /// <inheritdoc/>
    public EntityLifePoolsSnapshot? GetEntityLifePools(uint entityId = 0) => bridge.GetEntityLifePools(entityId);

    /// <inheritdoc/>
    public bool HasPlayerQuestFlag(uint flagId, bool isLeagueFlag = false, uint entityId = 0) =>
        bridge.HasPlayerQuestFlag(flagId, isLeagueFlag, entityId);

    /// <inheritdoc/>
    public IReadOnlyList<uint> GetPlayerQuestFlags(bool isLeagueFlag = false, uint entityId = 0) =>
        bridge.GetPlayerQuestFlags(isLeagueFlag, entityId);

    /// <inheritdoc/>
    public WorldEntityExtraInfo? GetEntityExtra(uint entityId) => bridge.GetWorldEntityExtra(entityId);

    /// <inheritdoc/>
    public WorldLabelStateInfo GetWorldLabelState() => bridge.GetWorldLabelState();

    /// <inheritdoc/>
    public WorldEntitySnapshot? GetHoveredWorldEntity()
    {
        WorldLabelStateInfo label = bridge.GetWorldLabelState();
        if (label.HoveredEntityId != 0 && bridge.GetWorldEntity(label.HoveredEntityId) is { } labelEntity)
        {
            return EnrichSnapshot(labelEntity);
        }

        foreach (WorldEntitySnapshot entity in bridge.GetWorldEntities(new WorldEntityQuery(RequiredKind: WorldEntityKind.Targetable)))
        {
            WorldEntityExtraInfo? extra = bridge.GetWorldEntityExtra(entity.EntityId);
            if (extra is { IsHovered: true })
            {
                return ApplyExtra(entity, extra);
            }
        }

        return null;
    }

    /// <inheritdoc/>
    public IReadOnlyList<ItemModInfo> GetMonsterMods(uint entityId, ItemModKindMask mask = ItemModKindMask.All) =>
        bridge.GetMonsterMods(entityId, mask);

    /// <inheritdoc/>
    public GroundEffectInfo? GetGroundEffect(uint entityId) => bridge.GetGroundEffect(entityId);

    private WorldEntitySnapshot EnrichSnapshot(WorldEntitySnapshot snapshot)
    {
        WorldEntityExtraInfo? extra = bridge.GetWorldEntityExtra(snapshot.EntityId);
        return extra is not null ? ApplyExtra(snapshot, extra) : snapshot;
    }

    private static WorldEntitySnapshot ApplyExtra(WorldEntitySnapshot snapshot, WorldEntityExtraInfo extra) =>
        snapshot with
        {
            HasTransitionable = extra.HasTransitionable,
            TransitionableState = extra.TransitionableState,
            TeamFlags = extra.TeamFlags,
            Rotation = extra.Rotation,
            DisplayName = string.IsNullOrEmpty(extra.DisplayName) ? snapshot.DisplayName : extra.DisplayName,
            BoundsX = extra.BoundsX,
            BoundsY = extra.BoundsY,
            BoundsZ = extra.BoundsZ,
            IsStrongbox = extra.IsStrongbox,
            IsLocked = extra.IsLocked,
            IsDestroyed = extra.IsDestroyed,
            IsHovered = extra.IsHovered,
            TileHash = extra.TileHash,
        };

    private void EnsureEntityLifecycleSubscribedLocked()
    {
        if (!_disposed && _entityLifecycleSub is null && (_entitySpawned is not null || _entityRemoved is not null))
        {
            _entityLifecycleSub = bridge.RegisterEntityLifecycleCallback(HandleEntityLifecycle);
        }
    }

    private void ReleaseEntityLifecycleIfUnusedLocked()
    {
        if (_entitySpawned is null && _entityRemoved is null && _entityLifecycleSub is not null)
        {
            _entityLifecycleSub.Dispose();
            _entityLifecycleSub = null;
        }
    }

    private void HandleEntityLifecycle(EntityLifecycleEventArgs args)
    {
        Action<EntityLifecycleEventArgs>? handlers;
        lock (_lifecycleGate)
        {
            if (_disposed)
            {
                return;
            }

            handlers = args.IsSpawned ? _entitySpawned : _entityRemoved;
        }

        if (handlers is null)
        {
            return;
        }

        foreach (Delegate d in handlers.GetInvocationList())
        {
            try { ((Action<EntityLifecycleEventArgs>)d)(args); } catch { }
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        IDisposable? sub;
        lock (_lifecycleGate)
        {
            if (_disposed)
            {
                return;
            }

            Volatile.Write(ref _disposed, true);
            sub = _entityLifecycleSub;
            _entityLifecycleSub = null;
            _entitySpawned = null;
            _entityRemoved = null;
        }

        Action<string>? onAreaLeft;
        lock (_areaHookGate)
        {
            onAreaLeft = _onAreaLeft;
            _onAreaLeft = null;
            Volatile.Write(ref _areaHooked, false);
        }

        if (onAreaLeft is not null)
        {
            try { lifecycle.AreaLeft -= onAreaLeft; }
            catch { }
        }

        ClearActiveEffects();
        sub?.Dispose();
    }

    private static bool MatchesQuery(WorldEntitySnapshot entity, WorldEntityQuery query, WorldPosition3D? origin, float? maxDistSq)
    {
        if (query.RequiredKind != WorldEntityKind.None && (entity.Kind & query.RequiredKind) != query.RequiredKind)
        {
            return false;
        }

        if (query.ExcludedKind != WorldEntityKind.None && (entity.Kind & query.ExcludedKind) != 0)
        {
            return false;
        }

        if (query.FilterVisibleOnly && !entity.IsFilterVisible)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(query.MetadataPrefix) &&
            !entity.MetadataPath.StartsWith(query.MetadataPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (maxDistSq.HasValue && origin.HasValue)
        {
            float dx = entity.Position.X - origin.Value.X;
            float dy = entity.Position.Y - origin.Value.Y;
            float dz = entity.Position.Z - origin.Value.Z;
            if ((dx * dx) + (dy * dy) + (dz * dz) > maxDistSq.Value)
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>Managed <see cref="IGameLifecycle"/> implementation.</summary>
public sealed class GameLifecycle : IGameLifecycle
{
    private readonly INativeBridge? _bridge;
    private long _frameCount;
    private string? _currentAreaId;
    private AreaInfo? _currentArea;
    private bool _hasObservedAreaState;

    /// <summary>Creates a new <see cref="GameLifecycle"/> optionally backed by <paramref name="bridge"/> for live area queries.</summary>
    public GameLifecycle(INativeBridge? bridge = null)
    {
        _bridge = bridge;
    }

    /// <inheritdoc/>
    public long FrameCount => Interlocked.Read(ref _frameCount);

    /// <inheritdoc/>
    public bool IsConnected { get; private set; }

    /// <inheritdoc/>
    public string? CurrentAreaId => _hasObservedAreaState ? _currentAreaId : (_currentAreaId ?? _bridge?.GetAreaInfo()?.AreaId);

    /// <inheritdoc/>
    public AreaInfo? CurrentArea => _hasObservedAreaState ? _currentArea : (_currentArea ?? _bridge?.GetAreaInfo());

    /// <inheritdoc/>
    public event Action<float>? Frame;

    /// <inheritdoc/>
    public event Action<AreaEventArgs>? AreaEntered;

    /// <inheritdoc/>
    public event Action<string>? AreaLeft;

    /// <inheritdoc/>
    public event Action? Connected;

    /// <inheritdoc/>
    public event Action<string?>? Disconnected;

    internal void RaiseFrame(float deltaSeconds)
    {
        Interlocked.Increment(ref _frameCount);
        Action<float>? snapshot = Frame;
        if (snapshot is null)
        {
            return;
        }

        foreach (Delegate d in snapshot.GetInvocationList())
        {
            try { ((Action<float>)d)(deltaSeconds); }
            catch { }
        }
    }

    internal void RaiseAreaEntered(AreaEventArgs args)
    {
        _hasObservedAreaState = true;
        _currentAreaId = args.AreaId;
        AreaInfo? resolvedArea = args.Area ?? _bridge?.GetAreaInfo();
        _currentArea = resolvedArea;
        AreaEventArgs effectiveArgs = args;
        if (resolvedArea is not null)
        {
            if (effectiveArgs.Area is null)
            {
                effectiveArgs = effectiveArgs with { Area = resolvedArea };
            }

            if (effectiveArgs.TransitionType == AreaTransitionType.Exit && resolvedArea.TransitionType != AreaTransitionType.Exit)
            {
                effectiveArgs = effectiveArgs with { TransitionType = resolvedArea.TransitionType };
            }
        }

        Action<AreaEventArgs>? snapshot = AreaEntered;
        if (snapshot is null)
        {
            return;
        }

        foreach (Delegate d in snapshot.GetInvocationList())
        {
            try { ((Action<AreaEventArgs>)d)(effectiveArgs); }
            catch { }
        }
    }

    internal void RaiseAreaLeft(string areaId)
    {
        _hasObservedAreaState = true;
        if (string.Equals(_currentAreaId, areaId, StringComparison.Ordinal) ||
            string.IsNullOrEmpty(areaId))
        {
            _currentAreaId = null;
            _currentArea = null;
        }
        else if (_currentArea is not null && string.Equals(_currentArea.AreaId, areaId, StringComparison.Ordinal))
        {
            _currentArea = null;
        }

        Action<string>? snapshot = AreaLeft;
        if (snapshot is null)
        {
            return;
        }

        foreach (Delegate d in snapshot.GetInvocationList())
        {
            try { ((Action<string>)d)(areaId); }
            catch { }
        }
    }

    internal void RaiseConnected()
    {
        IsConnected = true;
        Action? snapshot = Connected;
        if (snapshot is null)
        {
            return;
        }

        foreach (Delegate d in snapshot.GetInvocationList())
        {
            try { ((Action)d)(); }
            catch { }
        }
    }

    internal void RaiseDisconnected(string? reason)
    {
        IsConnected = false;
        _hasObservedAreaState = true;
        _currentAreaId = null;
        _currentArea = null;
        Action<string?>? snapshot = Disconnected;
        if (snapshot is null)
        {
            return;
        }

        foreach (Delegate d in snapshot.GetInvocationList())
        {
            try { ((Action<string?>)d)(reason); }
            catch { }
        }
    }
}

/// <summary>
/// Managed <see cref="IRulesetRegistry"/> implementation for 3.29 native <c>rulesets.creator_table</c>
/// free slots (<c>0x00..0xAE</c>). Rejects occupied stock slots (including <c>0xA0</c>, which remains
/// reserved exclusively for the <c>0x02C9</c> filter-hook host transport channel).
/// </summary>
public sealed class RulesetRegistry : IRulesetRegistry
{
    private sealed class Registration(IClientRuleset instance, bool isNativeCreatorTable)
        : CallbackRegistration<IClientRuleset>(instance)
    {
        public bool IsNativeCreatorTable { get; } = isNativeCreatorTable;

        public void Enter(AreaEventArgs area)
        {
            try { Target?.OnAreaEntered(area); }
            catch { }
        }

        public void Update(ReadOnlyMemory<byte> payload)
        {
            try { Target?.OnRulesetUpdate(payload.Span); }
            catch { }
        }

        public void Frame(float dt)
        {
            try { Target?.OnFrame(dt); }
            catch { }
        }

        public void Leave()
        {
            try { Target?.OnAreaLeft(); }
            catch { }
        }

        public void Created(nint instanceClient)
        {
            try { Target?.OnCreated(instanceClient); }
            catch { }
        }

        public void ScriptEvent(uint sourceEntityId, string eventName)
        {
            try { Target?.OnScriptEvent(sourceEntityId, eventName); }
            catch { }
        }

        public void Tick(float fixedDt)
        {
            try { Target?.OnTick(fixedDt); }
            catch { }
        }
    }

    private readonly INativeBridge _bridge;
    private readonly Dictionary<byte, Registration> _rulesets = [];
    private readonly Lock _gate = new();
    private bool _shutdown;

    /// <summary>Creates a new <see cref="RulesetRegistry"/>.</summary>
    public RulesetRegistry(INativeBridge bridge)
    {
        _bridge = bridge;
    }

    /// <inheritdoc/>
    public IReadOnlyCollection<byte> RegisteredIds
    {
        get { lock (_gate) { return [.. _rulesets.Keys]; } }
    }

    /// <inheritdoc/>
    public IDisposable Register<TRuleset>() where TRuleset : class, IClientRuleset, new()
    {
        var probe = new TRuleset();
        return Register(probe.RulesetId, static () => new TRuleset());
    }

    /// <inheritdoc/>
    public IDisposable Register(byte rulesetId, Func<IClientRuleset> factory) =>
        RegisterInternal(rulesetId, factory, requireNativeCreatorTableSlot: false);

    /// <inheritdoc/>
    public IDisposable RegisterNative<TRuleset>() where TRuleset : class, IClientRuleset, new()
    {
        var probe = new TRuleset();
        return RegisterNative(probe.RulesetId, static () => new TRuleset());
    }

    /// <inheritdoc/>
    public IDisposable RegisterNative(byte rulesetId, Func<IClientRuleset> factory) =>
        RegisterInternal(rulesetId, factory, requireNativeCreatorTableSlot: true);

    private ActionDisposable RegisterInternal(byte rulesetId, Func<IClientRuleset> factory, bool requireNativeCreatorTableSlot)
    {
        ArgumentNullException.ThrowIfNull(factory);
        if (rulesetId > IRulesetRegistry.MaxRulesetId)
        {
            throw new ArgumentOutOfRangeException(nameof(rulesetId), $"Ruleset id 0x{rulesetId:X2} exceeds 3.29 creator table max 0x{IRulesetRegistry.MaxRulesetId:X2}.");
        }

        bool isFreeNativeSlot = IRulesetRegistry.IsNativeSlotFree(rulesetId);
        if (rulesetId == IRulesetRegistry.DefaultHostChannelRulesetId || (requireNativeCreatorTableSlot && !isFreeNativeSlot))
        {
            throw new InvalidOperationException(
                $"Ruleset slot 0x{rulesetId:X2} is occupied by a stock 3.29.3d ruleset in rulesets.creator_table " +
                $"(0xA0 is reserved only for the 0x02C9 filter-hook host transport). " +
                $"Use IRulesetRegistry.FirstFreeNativeRulesetId (0x{IRulesetRegistry.FirstFreeNativeRulesetId:X2}) or another verified free slot (0xAE, 0xAA, 0xA9, 0xA3, 0x9C, 0x90).");
        }

        var registration = new Registration(factory(), isFreeNativeSlot);
        IDisposable nativeSub;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_shutdown, this);
            if (!_rulesets.TryAdd(rulesetId, registration))
            {
                throw new InvalidOperationException($"Ruleset slot 0x{rulesetId:X2} is already registered.");
            }

            try
            {
                nativeSub = isFreeNativeSlot
                    ? _bridge.RegisterNativeRuleset(rulesetId, registration.Enter, registration.Update, registration.Frame,
                        registration.Leave, registration.Created, registration.ScriptEvent, registration.Tick)
                    : _bridge.RegisterRulesetReceiver(rulesetId, registration.Update);
            }
            catch
            {
                registration.Retire();
                _rulesets.Remove(rulesetId);
                throw;
            }
        }
        registration.Attach(nativeSub);

        return new ActionDisposable(() =>
        {
            IDisposable? sub = null;
            lock (_gate)
            {
                if (_rulesets.Remove(rulesetId, out var entry))
                {
                    sub = entry.Retire();
                }
            }

            sub?.Dispose();
        });
    }

    internal void Shutdown()
    {
        IDisposable[] subscriptions;
        lock (_gate)
        {
            _shutdown = true;
            subscriptions = [.. _rulesets.Values.Select(entry => entry.Retire())];
            _rulesets.Clear();
        }

        RegistrationCleanup.DisposeAll(subscriptions);
    }

    /// <inheritdoc/>
    public bool IsRegistered(byte rulesetId)
    {
        lock (_gate)
        {
            return _rulesets.ContainsKey(rulesetId);
        }
    }

    /// <inheritdoc/>
    public bool TryDispatchUpdate(byte rulesetId, ReadOnlySpan<byte> payload)
    {
        IClientRuleset? instance;
        lock (_gate)
        {
            instance = _rulesets.GetValueOrDefault(rulesetId)?.Target;
        }

        if (instance is null)
        {
            return false;
        }

        try { instance.OnRulesetUpdate(payload); }
        catch { }
        return true;
    }

    private Registration[] SnapshotLifecycle()
    {
        bool nativeDrives = _bridge.DrivesNativeRulesetLifecycle;
        lock (_gate)
        {
            // Keep registration identities so a callback can retire another entry
            // even if the same ruleset instance is immediately registered again.
            if (_rulesets.Count == 0) return [];
            return [.. _rulesets.Values.Where(v => !(nativeDrives && v.IsNativeCreatorTable))];
        }
    }

    internal void NotifyAreaEntered(AreaEventArgs args)
    {
        foreach (var registration in SnapshotLifecycle()) registration.Enter(args);
    }

    internal void NotifyFrame(float dt)
    {
        foreach (var registration in SnapshotLifecycle()) registration.Frame(dt);
    }

    internal void NotifyAreaLeft()
    {
        foreach (var registration in SnapshotLifecycle()) registration.Leave();
    }
}

/// <summary>Managed <see cref="IOpcodeRegistry"/> implementation for handler groups and reserved opcodes (<c>0x2fc+</c>).</summary>
public sealed class OpcodeRegistry(INativeBridge bridge) : IOpcodeRegistry
{
    private sealed record GroupEntry(ushort MinOpcode, ushort MaxOpcode, Action<ushort, ReadOnlyMemory<byte>>? Handler, IDisposable NativeSub);

    private readonly Dictionary<ushort, List<(Action<ReadOnlyMemory<byte>> Handler, IDisposable NativeSub)>> _handlers = [];
    private readonly List<GroupEntry> _groups = [];
    private readonly Lock _gate = new();

    /// <inheritdoc/>
    public IReadOnlyCollection<ushort> RegisteredOpcodes
    {
        get
        {
            lock (_gate)
            {
                var set = new HashSet<ushort>(_handlers.Keys);
                foreach (GroupEntry g in _groups)
                {
                    if (g.MinOpcode == g.MaxOpcode)
                    {
                        set.Add(g.MinOpcode);
                    }
                }

                return [.. set];
            }
        }
    }

    /// <inheritdoc/>
    public IDisposable RegisterHandler(ushort opcode, Action<ReadOnlyMemory<byte>> handler, string? groupName = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ValidateReservedOpcode(opcode);

        IDisposable nativeSub = bridge.RegisterRawOpcodeReceiver(opcode, handler);
        var entry = (handler, nativeSub);
        lock (_gate)
        {
            if (!_handlers.TryGetValue(opcode, out List<(Action<ReadOnlyMemory<byte>>, IDisposable)>? list))
            {
                list = [];
                _handlers[opcode] = list;
            }

            list.Add(entry);
        }

        return new ActionDisposable(() =>
        {
            nativeSub.Dispose();
            lock (_gate)
            {
                if (_handlers.TryGetValue(opcode, out List<(Action<ReadOnlyMemory<byte>>, IDisposable)>? list))
                {
                    list.Remove(entry);
                    if (list.Count == 0)
                    {
                        _handlers.Remove(opcode);
                    }
                }
            }
        });
    }

    /// <inheritdoc/>
    public IDisposable RegisterGroup(ushort minOpcode, ushort maxOpcode, Action<ushort, ReadOnlyMemory<byte>> handler, string? groupName = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ValidateReservedRange(minOpcode, maxOpcode);

        IDisposable nativeSub = bridge.RegisterRawOpcodeGroup(minOpcode, maxOpcode, handler);
        var entry = new GroupEntry(minOpcode, maxOpcode, handler, nativeSub);
        lock (_gate)
        {
            _groups.Add(entry);
        }

        return new ActionDisposable(() =>
        {
            nativeSub.Dispose();
            lock (_gate)
            {
                _groups.Remove(entry);
            }
        });
    }

    /// <inheritdoc/>
    public IDisposable RegisterStreamHandler(ushort minOpcode, ushort maxOpcode, Func<ushort, INativePacketStream, ReadOnlyMemory<byte>, bool> handler, string? groupName = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ValidateReservedRange(minOpcode, maxOpcode);

        IDisposable nativeSub = bridge.RegisterRawOpcodeStreamHandler(minOpcode, maxOpcode, handler);
        var entry = new GroupEntry(minOpcode, maxOpcode, null, nativeSub);
        lock (_gate)
        {
            _groups.Add(entry);
        }

        return new ActionDisposable(() =>
        {
            nativeSub.Dispose();
            lock (_gate)
            {
                _groups.Remove(entry);
            }
        });
    }

    /// <inheritdoc/>
    public bool IsRegistered(ushort opcode)
    {
        lock (_gate)
        {
            if (_handlers.TryGetValue(opcode, out var list) && list.Count > 0)
            {
                return true;
            }

            return _groups.Any(g => opcode >= g.MinOpcode && opcode <= g.MaxOpcode);
        }
    }

    /// <inheritdoc/>
    public bool TryDispatch(ushort opcode, ReadOnlyMemory<byte> payload)
    {
        Action<ReadOnlyMemory<byte>>[] snapshot;
        GroupEntry[] groupSnapshot;
        lock (_gate)
        {
            snapshot = _handlers.TryGetValue(opcode, out var list) && list.Count > 0
                ? [.. list.Select(e => e.Handler)]
                : [];
            groupSnapshot = [.. _groups.Where(g => opcode >= g.MinOpcode && opcode <= g.MaxOpcode && g.Handler is not null)];
        }

        if (snapshot.Length == 0 && groupSnapshot.Length == 0)
        {
            return false;
        }

        foreach (Action<ReadOnlyMemory<byte>> handler in snapshot)
        {
            try { handler(payload); }
            catch { }
        }

        foreach (GroupEntry group in groupSnapshot)
        {
            try { group.Handler!(opcode, payload); }
            catch { }
        }

        return true;
    }

    private static void ValidateReservedOpcode(ushort opcode)
    {
        if (opcode < IOpcodeRegistry.FirstReservedOpcode)
        {
            throw new ArgumentOutOfRangeException(
                nameof(opcode),
                $"Custom opcode 0x{opcode:X4} is below reserved minimum 0x{IOpcodeRegistry.FirstReservedOpcode:X4}.");
        }
    }

    private static void ValidateReservedRange(ushort minOpcode, ushort maxOpcode)
    {
        ValidateReservedOpcode(minOpcode);
        if (maxOpcode < minOpcode)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxOpcode),
                $"maxOpcode (0x{maxOpcode:X4}) must be >= minOpcode (0x{minOpcode:X4}).");
        }
    }
}

/// <summary>Managed <see cref="IContentRegistry"/> implementation tracking append-only dat rows, item bases, world objects, overlays, and the live <c>content-row-map.json</c>.</summary>
public sealed class ContentRegistry(FileOverlayService files) : IContentRegistry
{
    private readonly List<DatRowDeclaration> _datRows = [];
    private readonly List<ItemBaseDeclaration> _itemBases = [];
    private readonly List<WorldObjectDeclaration> _worldObjects = [];
    private readonly List<ObjectOverlayDeclaration> _overlays = [];
    private readonly Lock _gate = new();
    private ContentRowMap? _rowMap;

    /// <inheritdoc/>
    public ContentRowMap? RowMap => Volatile.Read(ref _rowMap);

    /// <inheritdoc/>
    public string? ContentRowMapDigest => Volatile.Read(ref _rowMap)?.Digest;

    /// <inheritdoc/>
    public IReadOnlyList<DatRowDeclaration> DatRows { get { lock (_gate) { return [.. _datRows]; } } }

    /// <inheritdoc/>
    public IReadOnlyList<ItemBaseDeclaration> ItemBases { get { lock (_gate) { return [.. _itemBases]; } } }

    /// <inheritdoc/>
    public IReadOnlyList<WorldObjectDeclaration> WorldObjects { get { lock (_gate) { return [.. _worldObjects]; } } }

    /// <inheritdoc/>
    public IReadOnlyList<ObjectOverlayDeclaration> Overlays { get { lock (_gate) { return [.. _overlays]; } } }

    /// <summary>Sets or replaces the live <see cref="ContentRowMap"/> loaded from <c>Client/Mods/.merged-cache/content-row-map.json</c>.</summary>
    public void SetRowMap(ContentRowMap? rowMap) => Volatile.Write(ref _rowMap, rowMap);

    /// <summary>Loads a <see cref="ContentRowMap"/> from a <c>content-row-map.json</c> file on disk and binds it as the live <see cref="RowMap"/>.</summary>
    public ContentRowMap LoadRowMapFromFile(string path)
    {
        ContentRowMap map = ContentRowMap.LoadFromFile(path);
        SetRowMap(map);
        return map;
    }

    /// <inheritdoc/>
    public bool TryResolveRow(string tableName, string entryKey, [NotNullWhen(true)] out ContentRowEntry? entry)
    {
        ContentRowMap? map = Volatile.Read(ref _rowMap);
        if (map is not null && map.TryResolveRow(tableName, entryKey, out entry))
        {
            return true;
        }

        entry = null;
        return false;
    }

    /// <summary>Looks up a live <see cref="DeclareDatRow"/> registration by table name and entry key.</summary>
    public bool TryGetDeclaredDatRow(string tableName, string entryKey, [NotNullWhen(true)] out DatRowDeclaration? declaration)
    {
        if (string.IsNullOrWhiteSpace(tableName) || string.IsNullOrWhiteSpace(entryKey))
        {
            declaration = null;
            return false;
        }

        lock (_gate)
        {
            foreach (DatRowDeclaration row in _datRows)
            {
                if (string.Equals(row.TableName, tableName, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(row.EntryKey, entryKey, StringComparison.OrdinalIgnoreCase))
                {
                    declaration = row;
                    return true;
                }
            }
        }

        declaration = null;
        return false;
    }

    /// <inheritdoc/>
    public IDisposable DeclareDatRow(DatRowDeclaration row)
    {
        ArgumentNullException.ThrowIfNull(row);
        lock (_gate)
        {
            if (_datRows.Any(d =>
                string.Equals(d.TableName, row.TableName, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(d.EntryKey, row.EntryKey, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException(
                    $"Duplicate DatRow declaration for table '{row.TableName}', key '{row.EntryKey}'.");
            }
            _datRows.Add(row);
        }
        return new ActionDisposable(() => { lock (_gate) { _datRows.Remove(row); } });
    }

    /// <inheritdoc/>
    public IDisposable DeclareItemBase(ItemBaseDeclaration itemBase)
    {
        ArgumentNullException.ThrowIfNull(itemBase);
        lock (_gate)
        {
            if (_itemBases.Any(b => string.Equals(b.MetadataPath, itemBase.MetadataPath, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException(
                    $"Duplicate ItemBase declaration for metadata path '{itemBase.MetadataPath}'.");
            }
            _itemBases.Add(itemBase);
        }
        return new ActionDisposable(() => { lock (_gate) { _itemBases.Remove(itemBase); } });
    }

    /// <inheritdoc/>
    public IDisposable DeclareWorldObject(WorldObjectDeclaration worldObject)
    {
        ArgumentNullException.ThrowIfNull(worldObject);
        lock (_gate)
        {
            if (_worldObjects.Any(w => string.Equals(w.MetadataPath, worldObject.MetadataPath, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException(
                    $"Duplicate WorldObject declaration for metadata path '{worldObject.MetadataPath}'.");
            }
            _worldObjects.Add(worldObject);
        }

        IDisposable? overlaySub = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(worldObject.OtOverlayContent))
            {
                string otPath = worldObject.MetadataPath.EndsWith(".ot", StringComparison.OrdinalIgnoreCase)
                    ? worldObject.MetadataPath
                    : worldObject.MetadataPath + ".ot";
                overlaySub = files.RegisterVirtualTextFile(otPath, worldObject.OtOverlayContent);
            }
        }
        catch
        {
            lock (_gate) { _worldObjects.Remove(worldObject); }
            throw;
        }

        return new ActionDisposable(() =>
        {
            overlaySub?.Dispose();
            lock (_gate) { _worldObjects.Remove(worldObject); }
        });
    }

    /// <inheritdoc/>
    public IDisposable DeclareOverlay(ObjectOverlayDeclaration overlay)
    {
        ArgumentNullException.ThrowIfNull(overlay);
        IDisposable fileSub = files.RegisterVirtualTextFile(overlay.VirtualPath, overlay.Content);
        lock (_gate) { _overlays.Add(overlay); }
        return new ActionDisposable(() =>
        {
            fileSub.Dispose();
            lock (_gate) { _overlays.Remove(overlay); }
        });
    }

    /// <inheritdoc/>
    public uint ComputeDeterministicId(string modId, string entryKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modId);
        ArgumentException.ThrowIfNullOrWhiteSpace(entryKey);
        byte[] bytes = Encoding.UTF8.GetBytes($"{modId.Trim().ToLowerInvariant()}:{entryKey.Trim().ToLowerInvariant()}");
        uint hash = 2166136261u;
        foreach (byte b in bytes)
        {
            hash ^= b;
            hash = unchecked(hash * 16777619u);
        }

        return hash;
    }
}

/// <summary>Backing <see cref="IRawMemory"/> service delegating to <see cref="IAddressLibrary"/> and <see cref="INativeBridge"/>.</summary>
public sealed class RawMemoryService(IAddressLibrary addresses, INativeBridge bridge) : IRawMemory
{
    private const int ScanChunk = 1 << 20;
    private readonly Dictionary<string, (nint Address, string ExpectedBytes)> _declared = new(StringComparer.Ordinal);

    /// <summary>A service sharing this one's library and bridge with its own (mod-private) declared symbols.</summary>
    public RawMemoryService ForMod() => new(addresses, bridge);

    /// <inheritdoc/>
    public nint GetAddress(string symbolName) =>
        Declared(symbolName) is { } d ? d.Address : addresses.ResolveAddress(symbolName);

    private (nint Address, string ExpectedBytes)? Declared(string symbolName)
    {
        lock (_declared)
        {
            return _declared.TryGetValue(symbolName, out var d) ? d : null;
        }
    }

    /// <inheritdoc/>
    public nint DeclareSymbol(string name, ulong rva, string expectedBytesHex)
    {
        CheckDeclarableName(name);
        byte?[] expected = PatternScanner.Parse(expectedBytesHex);
        CheckInCode(rva > long.MaxValue ? -1 : (long)rva, expected.Length, nameof(rva));
        nint address = unchecked((nint)((ulong)addresses.ImageBase + rva));
        byte[] actual = ReadOriginalCode(address, expected.Length);
        if (!PatternScanner.Matches(actual, expected))
        {
            throw new InvalidOperationException(
                $"Symbol '{name}': bytes at RVA 0x{rva:X} do not match '{expectedBytesHex}' (found {Convert.ToHexString(actual)}).");
        }

        return Declare(name, address, expectedBytesHex);
    }

    /// <inheritdoc/>
    public nint DeclareSymbolByPattern(string name, string pattern, int offset = 0)
    {
        // Before the scan, which reads the whole code section: a bad name fails fast.
        CheckDeclarableName(name);
        IReadOnlyList<nint> hits = FindPattern(pattern, maxResults: 2);
        if (hits.Count != 1)
        {
            throw new InvalidOperationException(
                $"Symbol '{name}': pattern '{pattern}' must match exactly once in the executable's code but matched {(hits.Count == 0 ? "nowhere" : "more than once")}.");
        }

        nint address = hits[0] + offset;
        // The check bytes are the pattern itself when the symbol is the match start; otherwise up to 8 bytes of original code there.
        string expected = pattern;
        if (offset != 0)
        {
            long left = CheckInCode((long)(hits[0] - addresses.ImageBase) + offset, 1, nameof(offset));
            expected = Convert.ToHexString(ReadOriginalCode(address, (int)Math.Min(8, left)));
        }

        return Declare(name, address, expected);
    }

    // A wrong RVA or offset must throw here, not fault reading game memory. Returns the bytes left in the section from rva.
    private long CheckInCode(long rva, int length, string paramName)
    {
        foreach ((uint start, uint size) in CodeSections())
        {
            // A subtraction, so an rva near long.MaxValue cannot wrap past the check.
            long left = (long)start + size - rva;
            if (rva >= start && length <= left)
            {
                return left;
            }
        }

        throw new ArgumentOutOfRangeException(paramName, $"RVA 0x{rva:X} (+{length} bytes) is outside the executable's code sections.");
    }

    private List<(uint Rva, uint Size)> CodeSections() =>
        PatternScanner.CodeSections((offset, count) => ReadBytes(addresses.ImageBase + (nint)offset, count));

    private void CheckDeclarableName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (addresses.TryGetEntry(name, out _))
        {
            throw new InvalidOperationException($"Symbol '{name}' is an Address Library symbol; declare it under another name.");
        }
    }

    // The duplicate check stays here: redeclaring a name at the same address is allowed, so it needs the address.
    private nint Declare(string name, nint address, string expectedBytesHex)
    {
        lock (_declared)
        {
            if (_declared.TryGetValue(name, out var existing) && existing.Address != address)
            {
                throw new InvalidOperationException($"Symbol '{name}' is already declared at 0x{(ulong)existing.Address:X}.");
            }

            _declared[name] = (address, PatternScanner.Compact(expectedBytesHex));
        }

        return address;
    }

    /// <inheritdoc/>
    public IReadOnlyList<nint> FindPattern(string pattern, int maxResults = 16)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxResults, 1);
        byte?[] parsed = PatternScanner.Parse(pattern);
        nint imageBase = addresses.ImageBase;
        var hits = new List<nint>();
        foreach ((uint rva, uint size) in CodeSections())
        {
            // Chunks overlap by pattern length - 1 so a match straddling two chunks is still seen once.
            for (long start = 0; start < size && hits.Count < maxResults; start += ScanChunk)
            {
                int length = (int)Math.Min(ScanChunk + parsed.Length - 1, size - start);
                byte[] chunk = ReadOriginalCode(imageBase + (nint)(rva + start), length);
                foreach (int hit in PatternScanner.Find(chunk, parsed, maxResults - hits.Count))
                {
                    if (hit < ScanChunk)
                    {
                        hits.Add(imageBase + (nint)(rva + start + hit));
                    }
                }
            }
        }

        return hits;
    }

    /// <inheritdoc/>
    public IDisposable InstallHook(nint address, string expectedBytesHex, nint detourTarget, out nint originalTrampoline)
    {
        // Same rules as a pattern (at least one fixed byte); the native check alone would accept "?? ??".
        PatternScanner.Parse(expectedBytesHex);
        // The native byte check rejects whitespace, but the documented form is "48 89 5C 24 ?? 57".
        ulong handle = bridge.InstallInlineHookAt(address, PatternScanner.Compact(expectedBytesHex), detourTarget, out originalTrampoline);
        return new ActionDisposable(() => bridge.RemoveHook(handle));
    }

    /// <inheritdoc/>
    public T Read<T>(nint address) where T : unmanaged
    {
        Span<byte> buf = stackalloc byte[Unsafe.SizeOf<T>()];
        bridge.ReadMemory(address, buf);
        return MemoryMarshal.Read<T>(buf);
    }

    /// <inheritdoc/>
    public bool TryRead<T>(nint address, out T value) where T : unmanaged
    {
        value = default;
        if (!bridge.TryReadMemory(address, MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref value, 1))))
        {
            value = default;
            return false;
        }

        return true;
    }

    /// <inheritdoc/>
    public void Write<T>(nint address, T value) where T : unmanaged
    {
        Span<byte> buf = stackalloc byte[Unsafe.SizeOf<T>()];
        MemoryMarshal.Write(buf, in value);
        bridge.WriteMemory(address, buf);
    }

    /// <inheritdoc/>
    public byte[] ReadBytes(nint address, int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        byte[] buf = new byte[count];
        if (count > 0)
        {
            bridge.ReadMemory(address, buf);
        }

        return buf;
    }

    // Code as it was before any installed hook patched it, so declarations and scans see through other mods' hooks.
    private byte[] ReadOriginalCode(nint address, int count)
    {
        byte[] buf = new byte[count];
        if (count > 0)
        {
            bridge.ReadOriginalCode(address, buf);
        }

        return buf;
    }

    /// <inheritdoc/>
    public void WriteBytes(nint address, ReadOnlySpan<byte> data)
    {
        if (!data.IsEmpty)
        {
            bridge.WriteMemory(address, data);
        }
    }

    /// <inheritdoc/>
    public IDisposable InstallHook(string symbolName, nint detourTarget, out nint originalTrampoline, HookType hookType = HookType.InlineDetour) =>
        InstallHook(symbolName, detourTarget, out originalTrampoline, hookType, vtableSlotIndex: 0);

    /// <inheritdoc/>
    public IDisposable InstallHook(
        string symbolName,
        nint detourTarget,
        out nint originalTrampoline,
        HookType hookType,
        uint vtableSlotIndex)
    {
        var declared = Declared(symbolName);
        ulong handle = hookType switch
        {
            HookType.InlineDetour when declared is { } d => bridge.InstallInlineHookAt(d.Address, d.ExpectedBytes, detourTarget, out originalTrampoline),
            HookType.InlineDetour => bridge.InstallInlineHook(symbolName, detourTarget, out originalTrampoline),
            HookType.VtableSlot => bridge.InstallVtableHook(GetAddress(symbolName), vtableSlotIndex, detourTarget, out originalTrampoline),
            _ => throw new ArgumentOutOfRangeException(nameof(hookType)),
        };

        return new ActionDisposable(() => bridge.RemoveHook(handle));
    }

    /// <inheritdoc/>
    public IDisposable InstallVtableHook(nint vtableAddress, uint slotIndex, nint detourTarget, out nint originalSlot)
    {
        ulong handle = bridge.InstallVtableHook(vtableAddress, slotIndex, detourTarget, out originalSlot);
        return new ActionDisposable(() => bridge.RemoveHook(handle));
    }

    /// <inheritdoc/>
    public IDisposable InstallHookChain(string symbolName, HookPhase phase, Action<HookContext> callback, int priority = 0)
    {
        ulong handle = Declared(symbolName) is { } d
            ? bridge.InstallInlineHookChainAt(d.Address, d.ExpectedBytes, phase, priority, callback)
            : bridge.InstallInlineHookChain(symbolName, phase, priority, callback);
        return new ActionDisposable(() => bridge.RemoveHook(handle));
    }

    /// <inheritdoc/>
    public IDisposable InstallHookChain(nint address, string? expectedBytesHex, HookPhase phase, Action<HookContext> callback, int priority = 0)
    {
        // null or empty means no check (as natively); anything else, whitespace-only included, follows the pattern rules.
        string? expected = string.IsNullOrEmpty(expectedBytesHex) ? expectedBytesHex : PatternScanner.Compact(expectedBytesHex);
        if (!string.IsNullOrEmpty(expectedBytesHex))
        {
            PatternScanner.Parse(expectedBytesHex);
        }

        ulong handle = bridge.InstallInlineHookChainAt(address, expected, phase, priority, callback);
        return new ActionDisposable(() => bridge.RemoveHook(handle));
    }

    /// <inheritdoc/>
    public IDisposable InstallVtableHookChain(nint vtableAddress, uint slotIndex, HookPhase phase, Action<HookContext> callback, int priority = 0)
    {
        ulong handle = bridge.InstallVtableHookChain(vtableAddress, slotIndex, phase, priority, callback);
        return new ActionDisposable(() => bridge.RemoveHook(handle));
    }

    /// <inheritdoc/>
    public nint Call(string symbolName, params nint[] args)
    {
        if (Declared(symbolName) is not { } d)
        {
            return bridge.InvokeNative(symbolName, args);
        }

        var ex = new NativeCallArgument[args.Length];
        for (int i = 0; i < args.Length; i++)
        {
            ex[i] = args[i];
        }

        return bridge.InvokeNativeEx(d.Address, ex).AsIntPtr;
    }

    /// <inheritdoc/>
    public NativeCallResult CallEx(string symbolName, ReadOnlySpan<NativeCallArgument> args, bool returnIsFloat = false)
    {
        nint address = GetAddress(symbolName);
        return bridge.InvokeNativeEx(address, args, returnIsFloat);
    }

    /// <inheritdoc/>
    public NativeCallResult CallEx(nint targetAddress, ReadOnlySpan<NativeCallArgument> args, bool returnIsFloat = false) =>
        bridge.InvokeNativeEx(targetAddress, args, returnIsFloat);

    /// <inheritdoc/>
    public nint GameAlloc(nuint size, nuint alignment = 16, ushort tag = 0x0500)
    {
        ArgumentOutOfRangeException.ThrowIfZero(size);
        CheckGameAlignment(alignment);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(size, nuint.MaxValue - alignment);
        return bridge.GameAlloc(size, alignment, tag);
    }

    // The shim's limits: the block header stores log2(alignment), and the payload sits alignment bytes into the block.
    private static void CheckGameAlignment(nuint alignment)
    {
        if (alignment < 16 || alignment > 4096 || !nuint.IsPow2(alignment))
        {
            throw new ArgumentOutOfRangeException(nameof(alignment), "Alignment must be a power of two from 16 to 4096.");
        }
    }

    /// <inheritdoc/>
    public void GameFree(nint ptr, nuint alignment = 16)
    {
        // Like free(NULL) and the shim: freeing null is a no-op whatever the alignment.
        if (ptr != nint.Zero)
        {
            CheckGameAlignment(alignment);
            bridge.GameFree(ptr, alignment);
        }
    }

    /// <inheritdoc/>
    public IDisposable InstallHookAt(nint address, string? expectedBytesHex, nint detourTarget, out nint originalTrampoline)
    {
        // null or empty skips the byte check; anything else follows the strict pattern rules and is compacted for the shim.
        string? expected = string.IsNullOrEmpty(expectedBytesHex) ? expectedBytesHex : PatternScanner.Compact(expectedBytesHex);
        if (!string.IsNullOrEmpty(expectedBytesHex))
        {
            PatternScanner.Parse(expectedBytesHex);
        }

        ulong handle = bridge.InstallInlineHookAt(address, expected, detourTarget, out originalTrampoline);
        return new ActionDisposable(() => bridge.RemoveHook(handle));
    }
}

/// <summary>Per-mod <see cref="IModScheduler"/> marshaling work onto the game thread via <see cref="INativeBridge"/>, with deterministic frame-driven delayed/repeating timers.</summary>
public sealed class GameThreadScheduler(INativeBridge bridge) : IModScheduler
{
    private sealed class ScheduledTimer
    {
        public required long Id { get; init; }
        public required double IntervalSeconds { get; init; }
        public required bool Repeating { get; init; }
        public required Action Callback { get; init; }
        public double RemainingSeconds { get; set; }
        public bool Cancelled { get; set; }
    }

    private readonly List<ScheduledTimer> _timers = [];
    private readonly List<Action> _nextFrameQueue = [];
    private readonly Lock _timerGate = new();
    private long _nextTimerId;

    /// <summary>
    /// Runs on the game thread before each item queued by <see cref="RunOnGameThread"/> or
    /// <see cref="RunOnGameThreadAsync(Action, CancellationToken)"/> from another thread. Queued items run before the
    /// frame callbacks, so the host uses this to notice a freed HUD before a mod's queued work touches its windows.
    /// </summary>
    internal Action? BeforeQueuedWork { get; set; }

    /// <inheritdoc/>
    public bool IsOnGameThread => bridge.IsOnGameThread;

    /// <inheritdoc/>
    public void RunOnGameThread(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (bridge.IsOnGameThread)
        {
            action();
            return;
        }

        if (!bridge.EnqueueGameThread(() =>
            {
                BeforeQueuedWork?.Invoke();
                action();
            }))
        {
            throw new InvalidOperationException("Failed to enqueue callback onto the game thread because the queue is full or disposed.");
        }
    }

    /// <inheritdoc/>
    public Task RunOnGameThreadAsync(Action action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool enqueued = bridge.EnqueueGameThread(() =>
        {
            if (cancellationToken.IsCancellationRequested)
            {
                tcs.TrySetCanceled(cancellationToken);
                return;
            }

            try
            {
                BeforeQueuedWork?.Invoke();
                action();
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });

        if (!enqueued)
        {
            tcs.TrySetException(new InvalidOperationException("Failed to enqueue callback onto the game thread because the queue is full or disposed."));
        }

        return tcs.Task;
    }

    /// <inheritdoc/>
    public Task<T> RunOnGameThreadAsync<T>(Func<T> func, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(func);
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<T>(cancellationToken);
        }

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool enqueued = bridge.EnqueueGameThread(() =>
        {
            if (cancellationToken.IsCancellationRequested)
            {
                tcs.TrySetCanceled(cancellationToken);
                return;
            }

            try
            {
                BeforeQueuedWork?.Invoke();
                tcs.TrySetResult(func());
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });

        if (!enqueued)
        {
            tcs.TrySetException(new InvalidOperationException("Failed to enqueue callback onto the game thread because the queue is full or disposed."));
        }

        return tcs.Task;
    }

    /// <inheritdoc/>
    public IDisposable RunAfter(TimeSpan delay, Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        return RegisterTimer(delay < TimeSpan.Zero ? 0.0 : delay.TotalSeconds, repeating: false, action);
    }

    /// <inheritdoc/>
    public IDisposable RunEvery(TimeSpan interval, Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (interval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(interval), "Repeating scheduler interval must be positive.");
        }

        return RegisterTimer(interval.TotalSeconds, repeating: true, action);
    }

    /// <inheritdoc/>
    public void NextFrame(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        lock (_timerGate)
        {
            _nextFrameQueue.Add(action);
        }
    }

    /// <summary>
    /// Advances frame-scheduled callbacks (<see cref="NextFrame"/>, <see cref="RunAfter"/>, <see cref="RunEvery"/>)
    /// on the game thread using elapsed <paramref name="deltaSeconds"/>.
    /// </summary>
    public void TickTimers(float deltaSeconds)
    {
        Action[] nextFrameSnapshot;
        List<Action>? dueCallbacks = null;
        double dt = deltaSeconds > 0f && float.IsFinite(deltaSeconds) ? deltaSeconds : 0.0;

        lock (_timerGate)
        {
            if (_nextFrameQueue.Count > 0)
            {
                nextFrameSnapshot = [.. _nextFrameQueue];
                _nextFrameQueue.Clear();
            }
            else
            {
                nextFrameSnapshot = [];
            }

            for (int i = _timers.Count - 1; i >= 0; i--)
            {
                ScheduledTimer timer = _timers[i];
                if (timer.Cancelled)
                {
                    _timers.RemoveAt(i);
                    continue;
                }

                timer.RemainingSeconds -= dt;
                if (timer.RemainingSeconds <= 1e-9)
                {
                    dueCallbacks ??= [];
                    dueCallbacks.Add(timer.Callback);
                    if (timer.Repeating)
                    {
                        timer.RemainingSeconds = timer.IntervalSeconds;
                    }
                    else
                    {
                        _timers.RemoveAt(i);
                    }
                }
            }
        }

        foreach (Action cb in nextFrameSnapshot)
        {
            try { cb(); }
            catch { }
        }

        if (dueCallbacks is not null)
        {
            for (int i = dueCallbacks.Count - 1; i >= 0; i--)
            {
                try { dueCallbacks[i](); }
                catch { }
            }
        }
    }

    private ActionDisposable RegisterTimer(double seconds, bool repeating, Action action)
    {
        long id = Interlocked.Increment(ref _nextTimerId);
        var entry = new ScheduledTimer
        {
            Id = id,
            IntervalSeconds = seconds,
            Repeating = repeating,
            RemainingSeconds = seconds,
            Callback = action,
        };

        lock (_timerGate)
        {
            _timers.Add(entry);
        }

        return new ActionDisposable(() =>
        {
            lock (_timerGate)
            {
                entry.Cancelled = true;
                _timers.Remove(entry);
            }
        });
    }
}

/// <summary>Default in-memory + console logger implementation for client mods.</summary>
public sealed class ModLogger(string modId, Action<string, string, string>? sink = null) : IModLogger
{
    /// <inheritdoc/>
    public void Debug(string message) => Emit("DEBUG", message);

    /// <inheritdoc/>
    public void Info(string message) => Emit("INFO", message);

    /// <inheritdoc/>
    public void Warn(string message) => Emit("WARN", message);

    /// <inheritdoc/>
    public void Error(string message, Exception? exception = null) =>
        Emit("ERROR", exception is null ? message : $"{message}: {exception}");

    private void Emit(string level, string message) => sink?.Invoke(level, modId, message);
}
