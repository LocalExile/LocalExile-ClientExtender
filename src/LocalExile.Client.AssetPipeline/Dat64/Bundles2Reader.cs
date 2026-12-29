using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using OozSharp;
using OozSharp.Exceptions;

namespace LocalExile.Client.AssetPipeline.Dat64;

/// <summary>
/// Read-only Path of Exile 3.29 Steam <c>Bundles2/</c> file reader implementing <see cref="IGameArchiveReader"/>.
/// Uses pure-managed <see cref="Kraken"/> (OozSharp) for Kraken/Mermaid chunks and automatically falls back
/// to LocalExile's persistent <c>ooz_worker.mjs</c> (WASM ooz) for Selkie/Leviathan chunks when present.
/// Supports bounded thread-safe LRU bundle-file + chunk caching and full virtual path enumeration via
/// <c>Bundles2/_.index.bin</c>'s embedded path representation table.
/// </summary>
public sealed class Bundles2Reader : IGameArchiveReader
{
    /// <summary>Default compressed-bundle LRU cache budget (256 MiB).</summary>
    public const long DefaultBundleCacheBudgetBytes = 256L * 1024 * 1024;

    private const long DefaultChunkCacheBudgetBytes = 64L * 1024 * 1024;
    private const int FileRecordSize = 20;
    private const int DirectoryRecordSize = 20;
    private const int MinBundleHeaderBytes = 60;
    private const int MaxBundleCount = 1_000_000;
    private const int MaxFileCount = 10_000_000;
    private const int MaxDirectoryCount = 1_000_000;
    private const int MaxBundleNameBytes = 4096;
    private const int MaxSliceBytes = 256 * 1024 * 1024;
    private const int MaxBundleDecompressedBytes = 1024 * 1024 * 1024;

    private readonly Func<string, byte[]?> _bundleLoader;
    private readonly string[] _bundleFiles;
    private readonly Dictionary<ulong, (int BundleIndex, int Offset, int Size)> _index;
    private readonly (int Offset, int Size)[] _directories;
    private readonly byte[] _pathTableBundle;
    private readonly HybridOodleDecoder _decoder;
    private readonly long _bundleCacheBudgetBytes;
    private readonly object _gate = new();

    // LRU compressed-bundle cache (most-recently-used at First).
    private readonly Dictionary<int, LinkedListNode<(int BundleIndex, byte[] Data)>> _bundleCache = new();
    private readonly LinkedList<(int BundleIndex, byte[] Data)> _bundleLru = new();
    private long _cachedBundleBytes;

    // LRU decompressed-chunk cache.
    private readonly Dictionary<(int BundleIndex, int ChunkIndex), LinkedListNode<((int BundleIndex, int ChunkIndex) Key, byte[] Data)>> _chunkCache = new();
    private readonly LinkedList<((int BundleIndex, int ChunkIndex) Key, byte[] Data)> _chunkLru = new();
    private long _cachedChunkBytes;

    private List<string>? _cachedPaths;
    private long _bundleDiskReads;
    private long _bundleCacheHits;

    private Bundles2Reader(
        Func<string, byte[]?> bundleLoader,
        string[] bundleFiles,
        Dictionary<ulong, (int BundleIndex, int Offset, int Size)> index,
        (int Offset, int Size)[] directories,
        byte[] pathTableBundle,
        HybridOodleDecoder decoder,
        long bundleCacheBudgetBytes)
    {
        _bundleLoader = bundleLoader;
        _bundleFiles = bundleFiles;
        _index = index;
        _directories = directories;
        _pathTableBundle = pathTableBundle;
        _decoder = decoder;
        _bundleCacheBudgetBytes = Math.Max(0L, bundleCacheBudgetBytes);
    }

    /// <inheritdoc/>
    public int FileCount => _index.Count;

    /// <summary>Number of <c>.bundle.bin</c> files registered in <c>_.index.bin</c>.</summary>
    public int BundleCount => _bundleFiles.Length;

    /// <summary>Number of compressed bundle files currently held in the LRU cache.</summary>
    public int CachedBundleCount
    {
        get { lock (_gate) return _bundleCache.Count; }
    }

    /// <summary>Total compressed bytes currently held in the bundle LRU cache.</summary>
    public long CachedBundleBytes
    {
        get { lock (_gate) return _cachedBundleBytes; }
    }

    /// <summary>Total number of bundle cache misses loaded from disk / backing loader.</summary>
    public long BundleDiskReads
    {
        get { lock (_gate) return _bundleDiskReads; }
    }

    /// <summary>Total number of bundle reads satisfied directly from the LRU cache.</summary>
    public long BundleCacheHits
    {
        get { lock (_gate) return _bundleCacheHits; }
    }

    /// <summary>Opens a Steam PoE 3.29 client directory containing <c>Bundles2/_.index.bin</c>.</summary>
    public static Bundles2Reader Open(
        string clientDirectory,
        string? oozWorkerScript = null,
        long bundleCacheBudgetBytes = DefaultBundleCacheBudgetBytes)
    {
        ArgumentException.ThrowIfNullOrEmpty(clientDirectory);
        string indexPath = Path.Combine(clientDirectory, "Bundles2", "_.index.bin");
        if (!File.Exists(indexPath))
        {
            throw new FileNotFoundException($"PoE Bundles2 index not found at '{indexPath}'.", indexPath);
        }

        string? resolvedWorker = oozWorkerScript ?? DirectoryDat64Source.ResolveOozWorker(clientDirectory);
        byte[] indexBundle = ReadFileShared(indexPath);
        string canonicalRoot = Path.GetFullPath(clientDirectory);
        if (!canonicalRoot.EndsWith(Path.DirectorySeparatorChar))
        {
            canonicalRoot += Path.DirectorySeparatorChar;
        }

        StringComparison pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        return OpenFromLoader(
            indexBundle,
            bundleVirtualPath =>
            {
                string fullPath = Path.GetFullPath(
                    Path.Combine(clientDirectory, bundleVirtualPath.Replace('/', Path.DirectorySeparatorChar)));
                if (!fullPath.StartsWith(canonicalRoot, pathComparison))
                {
                    throw new InvalidDataException(
                        $"Bundle path '{bundleVirtualPath}' escapes client directory.");
                }

                return File.Exists(fullPath) ? ReadFileShared(fullPath) : null;
            },
            resolvedWorker,
            bundleCacheBudgetBytes);
    }

    /// <summary>
    /// Opens a <see cref="Bundles2Reader"/> from raw <c>_.index.bin</c> bytes and an arbitrary bundle-file loader
    /// (used by <see cref="GgpkReader"/> for standalone <c>Content.ggpk</c> and by unit tests).
    /// </summary>
    public static Bundles2Reader OpenFromLoader(
        ReadOnlySpan<byte> indexBundleBytes,
        Func<string, byte[]?> bundleLoader,
        string? oozWorkerScript = null,
        long bundleCacheBudgetBytes = DefaultBundleCacheBudgetBytes)
    {
        ArgumentNullException.ThrowIfNull(bundleLoader);
        var decoder = new HybridOodleDecoder(oozWorkerScript);
        try
        {
            byte[] indexContent = DecompressWhole(indexBundleBytes, decoder);
            return ParseIndexContent(indexContent, bundleLoader, decoder, bundleCacheBudgetBytes);
        }
        catch
        {
            decoder.Dispose();
            throw;
        }
    }

    /// <inheritdoc/>
    public bool FileExists(string virtualPath)
    {
        if (string.IsNullOrWhiteSpace(virtualPath))
        {
            return false;
        }

        ulong hash = PoeHashing.HashBundlePath(virtualPath.Trim().TrimStart('/'));
        return _index.TryGetValue(hash, out var loc) && (uint)loc.BundleIndex < (uint)_bundleFiles.Length;
    }

    /// <inheritdoc/>
    public bool TryReadFile(string virtualPath, out byte[] data)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);
        ulong hash = PoeHashing.HashBundlePath(virtualPath.Trim().TrimStart('/'));
        if (!_index.TryGetValue(hash, out var loc) || (uint)loc.BundleIndex >= (uint)_bundleFiles.Length)
        {
            data = [];
            return false;
        }

        lock (_gate)
        {
            byte[]? bundle = GetOrLoadBundleLocked(loc.BundleIndex);
            if (bundle is null)
            {
                data = [];
                return false;
            }

            data = DecompressSliceCachedLocked(loc.BundleIndex, bundle, loc.Offset, loc.Size);
            return true;
        }
    }

    /// <inheritdoc/>
    public byte[] ReadFile(string virtualPath)
    {
        if (!TryReadFile(virtualPath, out byte[] data))
        {
            throw new FileNotFoundException($"File '{virtualPath}' not found in PoE Bundles2 index.", virtualPath);
        }

        return data;
    }

    /// <inheritdoc/>
    public IReadOnlyList<string> ListPaths(string? prefix = null)
    {
        List<string> allPaths;
        lock (_gate)
        {
            _cachedPaths ??= DecodeAllPathsLocked();
            allPaths = _cachedPaths;
        }

        if (string.IsNullOrWhiteSpace(prefix))
        {
            return allPaths;
        }

        string normalizedPrefix = prefix.Replace('\\', '/').Trim().TrimStart('/');
        var filtered = new List<string>();
        foreach (string path in allPaths)
        {
            if (path.StartsWith(normalizedPrefix, StringComparison.OrdinalIgnoreCase))
            {
                filtered.Add(path);
            }
        }

        return filtered;
    }

    /// <summary>Clears all cached compressed bundles and decompressed chunks.</summary>
    public void ClearCache()
    {
        lock (_gate)
        {
            _bundleCache.Clear();
            _bundleLru.Clear();
            _cachedBundleBytes = 0;
            _chunkCache.Clear();
            _chunkLru.Clear();
            _cachedChunkBytes = 0;
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        ClearCache();
        _decoder.Dispose();
    }

    private static Bundles2Reader ParseIndexContent(
        byte[] indexContent,
        Func<string, byte[]?> bundleLoader,
        HybridOodleDecoder decoder,
        long bundleCacheBudgetBytes)
    {
        if (indexContent.Length < 4)
        {
            throw new InvalidDataException("Truncated Bundles2 index: missing bundle count.");
        }

        int offset = 0;
        int bundleCount = BinaryPrimitives.ReadInt32LittleEndian(indexContent.AsSpan(offset, 4));
        offset += 4;

        const long minBundleRecordBytes = 8; // 4-byte name length + 4-byte uncompressed size
        if (bundleCount < 0 || bundleCount > MaxBundleCount ||
            (long)bundleCount * minBundleRecordBytes > indexContent.Length - offset)
        {
            throw new InvalidDataException(
                $"Invalid Bundles2 bundle count {bundleCount} for index size {indexContent.Length}.");
        }

        string[] bundleFiles = new string[bundleCount];
        for (int i = 0; i < bundleCount; i++)
        {
            if (offset + 4 > indexContent.Length)
            {
                throw new InvalidDataException("Truncated Bundles2 index: missing bundle name length.");
            }

            int nameLen = BinaryPrimitives.ReadInt32LittleEndian(indexContent.AsSpan(offset, 4));
            offset += 4;
            if (nameLen < 0 || nameLen > MaxBundleNameBytes ||
                (long)offset + nameLen + 4L > indexContent.Length)
            {
                throw new InvalidDataException($"Invalid Bundles2 bundle name length {nameLen}.");
            }

            string name = Encoding.UTF8.GetString(indexContent, offset, nameLen);
            offset += nameLen;
            offset += 4; // uncompressed size

            ValidateBundleName(name);

            if (!name.EndsWith(".bundle.bin", StringComparison.OrdinalIgnoreCase))
            {
                name += ".bundle.bin";
            }

            if (!name.StartsWith("Bundles2/", StringComparison.OrdinalIgnoreCase))
            {
                name = "Bundles2/" + name;
            }

            bundleFiles[i] = name;
        }

        if (offset + 4 > indexContent.Length)
        {
            throw new InvalidDataException("Truncated Bundles2 index: missing file count.");
        }

        int fileCount = BinaryPrimitives.ReadInt32LittleEndian(indexContent.AsSpan(offset, 4));
        offset += 4;

        long fileTableBytes = (long)fileCount * FileRecordSize;
        if (fileCount < 0 || fileCount > MaxFileCount ||
            fileTableBytes > indexContent.Length - offset)
        {
            throw new InvalidDataException(
                $"Invalid Bundles2 file count {fileCount} for index size {indexContent.Length}.");
        }

        var map = new Dictionary<ulong, (int, int, int)>(fileCount);
        for (int i = 0; i < fileCount; i++)
        {
            ReadOnlySpan<byte> rec = indexContent.AsSpan(offset + (i * FileRecordSize), FileRecordSize);
            ulong hash = BinaryPrimitives.ReadUInt64LittleEndian(rec[..8]);
            int bundleIdx = BinaryPrimitives.ReadInt32LittleEndian(rec.Slice(8, 4));
            int fileOffset = BinaryPrimitives.ReadInt32LittleEndian(rec.Slice(12, 4));
            int size = BinaryPrimitives.ReadInt32LittleEndian(rec.Slice(16, 4));
            map.TryAdd(hash, (bundleIdx, fileOffset, size));
        }

        offset += (int)fileTableBytes;

        // Parse optional trailing directory table + embedded compressed path representation table.
        (int Offset, int Size)[] dirs = [];
        byte[] pathTableBundle = [];
        if (offset + 4 <= indexContent.Length)
        {
            int dirCount = BinaryPrimitives.ReadInt32LittleEndian(indexContent.AsSpan(offset, 4));
            offset += 4;
            long dirTableBytes = (long)dirCount * DirectoryRecordSize;
            if (dirCount < 0 || dirCount > MaxDirectoryCount ||
                dirTableBytes > indexContent.Length - offset)
            {
                throw new InvalidDataException(
                    $"Invalid Bundles2 directory count {dirCount} for index size {indexContent.Length}.");
            }

            dirs = new (int, int)[dirCount];
            for (int i = 0; i < dirCount; i++)
            {
                ReadOnlySpan<byte> d = indexContent.AsSpan(offset + (i * DirectoryRecordSize), DirectoryRecordSize);
                // u64 hash, i32 offset, i32 size, i32 recursiveSize
                dirs[i] = (
                    BinaryPrimitives.ReadInt32LittleEndian(d.Slice(8, 4)),
                    BinaryPrimitives.ReadInt32LittleEndian(d.Slice(12, 4)));
            }

            offset += (int)dirTableBytes;
            if (offset < indexContent.Length)
            {
                pathTableBundle = indexContent[offset..];
            }
        }

        return new Bundles2Reader(bundleLoader, bundleFiles, map, dirs, pathTableBundle, decoder, bundleCacheBudgetBytes);
    }

    private static void ValidateBundleName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new InvalidDataException("Bundles2 index contains an empty bundle name.");
        }

        if (name.Contains('\0', StringComparison.Ordinal) || name.Contains(':', StringComparison.Ordinal) ||
            name.StartsWith('/') || name.StartsWith('\\'))
        {
            throw new InvalidDataException($"Invalid Bundles2 bundle name '{name}'.");
        }

        foreach (string segment in name.Split('/', '\\'))
        {
            if (segment is "..")
            {
                throw new InvalidDataException($"Bundles2 bundle name '{name}' contains path traversal.");
            }
        }
    }

    private List<string> DecodeAllPathsLocked()
    {
        if (_directories.Length == 0 || _pathTableBundle.Length < 60)
        {
            return [];
        }

        byte[] pathTable = DecompressWhole(_pathTableBundle, _decoder);
        var paths = new List<string>();

        foreach (var (start, size) in _directories)
        {
            if (start < 0 || size <= 0 || (long)start + size > pathTable.Length)
            {
                continue;
            }

            var bases = new List<string>();
            bool baseMode = false;
            int pos = start;
            int end = start + size;

            while (pos + 4 <= end)
            {
                int n = BinaryPrimitives.ReadInt32LittleEndian(pathTable.AsSpan(pos, 4));
                pos += 4;
                if (n == 0)
                {
                    baseMode = !baseMode;
                    if (baseMode)
                    {
                        bases.Clear();
                    }

                    continue;
                }

                int zeroIdx = Array.IndexOf(pathTable, (byte)0, pos, end - pos);
                if (zeroIdx < 0)
                {
                    break;
                }

                string segment = Encoding.UTF8.GetString(pathTable, pos, zeroIdx - pos);
                pos = zeroIdx + 1;

                if (n - 1 >= 0 && n - 1 < bases.Count)
                {
                    segment = bases[n - 1] + segment;
                }

                if (baseMode)
                {
                    bases.Add(segment);
                }
                else
                {
                    paths.Add(segment);
                }
            }
        }

        paths.Sort(StringComparer.OrdinalIgnoreCase);
        return paths;
    }

    private byte[]? GetOrLoadBundleLocked(int bundleIndex)
    {
        if (_bundleCache.TryGetValue(bundleIndex, out var node))
        {
            _bundleLru.Remove(node);
            _bundleLru.AddFirst(node);
            _bundleCacheHits++;
            return node.Value.Data;
        }

        byte[]? raw = _bundleLoader(_bundleFiles[bundleIndex]);
        if (raw is null)
        {
            return null;
        }

        _bundleDiskReads++;

        if (_bundleCacheBudgetBytes > 0)
        {
            var newNode = _bundleLru.AddFirst((bundleIndex, raw));
            _bundleCache[bundleIndex] = newNode;
            _cachedBundleBytes += raw.Length;

            while (_cachedBundleBytes > _bundleCacheBudgetBytes && _bundleLru.Count > 1 && _bundleLru.Last is { } tail)
            {
                _bundleLru.RemoveLast();
                _bundleCache.Remove(tail.Value.BundleIndex);
                _cachedBundleBytes -= tail.Value.Data.Length;
            }
        }

        return raw;
    }

    private byte[] DecompressSliceCachedLocked(
        int bundleIndex,
        ReadOnlySpan<byte> bundle,
        int sliceOffset,
        int sliceSize)
    {
        ValidateBundleHeader(bundle, sliceOffset, sliceSize,
            out int decompressedSize, out int chunkCount, out int granularity);

        byte[] result = new byte[sliceSize];
        long chunkBegin = MinBundleHeaderBytes + ((long)chunkCount * 4L);
        long decompOffset = 0;
        int destOffset = 0;
        long sliceEnd = (long)sliceOffset + sliceSize;

        for (int idx = 0; idx < chunkCount && decompOffset < sliceEnd; idx++)
        {
            int chunkSize = BinaryPrimitives.ReadInt32LittleEndian(
                bundle.Slice(MinBundleHeaderBytes + (idx * 4), 4));
            long decompChunkSizeLong = idx == chunkCount - 1
                ? decompressedSize - decompOffset
                : granularity;
            if (chunkSize < 0 || chunkBegin + chunkSize > bundle.Length ||
                decompChunkSizeLong < 0 || decompChunkSizeLong > MaxSliceBytes)
            {
                throw new InvalidDataException($"Invalid Bundles2 chunk {idx} bounds.");
            }

            int decompChunkSize = (int)decompChunkSizeLong;
            if (decompChunkSize > 0 &&
                Math.Max(decompOffset, sliceOffset) < Math.Min(decompOffset + decompChunkSize, sliceEnd))
            {
                int begin = (int)Math.Max(sliceOffset - decompOffset, 0L);
                int end = (int)Math.Min(sliceEnd - decompOffset, decompChunkSize);

                byte[] chunkData = GetOrDecompressChunkLocked(
                    bundleIndex,
                    idx,
                    bundle.Slice((int)chunkBegin, chunkSize),
                    decompChunkSize);
                chunkData.AsSpan(begin, end - begin).CopyTo(result.AsSpan(destOffset));
                destOffset += end - begin;
            }

            decompOffset += decompChunkSize;
            chunkBegin += chunkSize;
        }

        if (destOffset != sliceSize)
        {
            throw new InvalidDataException($"Bundle slice incomplete: wrote {destOffset} of {sliceSize} bytes.");
        }

        return result;
    }

    private byte[] GetOrDecompressChunkLocked(int bundleIndex, int chunkIndex, ReadOnlySpan<byte> chunkCompressed, int decompChunkSize)
    {
        var key = (bundleIndex, chunkIndex);
        if (_chunkCache.TryGetValue(key, out var existing))
        {
            _chunkLru.Remove(existing);
            _chunkLru.AddFirst(existing);
            return existing.Value.Data;
        }

        byte[] chunkData = chunkCompressed.Length == decompChunkSize
            ? chunkCompressed.ToArray()
            : _decoder.Decompress(chunkCompressed, decompChunkSize);

        var node = _chunkLru.AddFirst((key, chunkData));
        _chunkCache[key] = node;
        _cachedChunkBytes += chunkData.Length;

        while (_cachedChunkBytes > DefaultChunkCacheBudgetBytes && _chunkLru.Count > 1 && _chunkLru.Last is { } tail)
        {
            _chunkLru.RemoveLast();
            _chunkCache.Remove(tail.Value.Key);
            _cachedChunkBytes -= tail.Value.Data.Length;
        }

        return chunkData;
    }

    private static byte[] ReadFileShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        byte[] data = new byte[fs.Length];
        fs.ReadExactly(data);
        return data;
    }

    internal static string? DiscoverOozWorker(string clientDirectory) =>
        DiscoverOozWorker(
            clientDirectory,
            Environment.CurrentDirectory,
            AppContext.BaseDirectory,
            Environment.GetEnvironmentVariable("LOCALEXILE_OOZ_WORKER"),
            Environment.GetEnvironmentVariable("LOCALEXILE_SERVER_DIR"));

    internal static string? DiscoverOozWorker(
        string clientDirectory,
        string? currentDirectory,
        string? appBaseDirectory,
        string? envOozWorker) =>
        DiscoverOozWorker(
            clientDirectory,
            currentDirectory,
            appBaseDirectory,
            envOozWorker,
            envServerDir: null);

    internal static string? DiscoverOozWorker(
        string clientDirectory,
        string? currentDirectory,
        string? appBaseDirectory,
        string? envOozWorker,
        string? envServerDir)
    {
        if (!string.IsNullOrWhiteSpace(envOozWorker))
        {
            try
            {
                string explicitPath = Path.GetFullPath(envOozWorker.Trim());
                if (File.Exists(explicitPath))
                {
                    return explicitPath;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // Ignore malformed env var and continue with normal discovery.
            }
        }

        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        void AddRoot(List<string> target, string? root)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                return;
            }

            string candidate = Path.Combine(root, "Tools", "ooz", "ooz_worker.mjs");
            if (seen.Add(candidate))
            {
                target.Add(candidate);
            }
        }

        static string NormalizeDir(string dir)
        {
            string full = Path.GetFullPath(dir);
            string? root = Path.GetPathRoot(full);
            return root is not null && string.Equals(full, root, StringComparison.Ordinal)
                ? full
                : full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        void AddAncestors(List<string> target, string? startDir, bool skipSelf)
        {
            if (string.IsNullOrWhiteSpace(startDir))
            {
                return;
            }

            string? cur = NormalizeDir(startDir);
            if (skipSelf)
            {
                cur = Path.GetDirectoryName(cur);
            }

            for (int depth = 0; depth < 6 && !string.IsNullOrEmpty(cur); depth++)
            {
                AddRoot(target, cur);
                if (TryResolveGitWorktreeMainRoot(cur) is { } mainRoot)
                {
                    AddRoot(target, mainRoot);
                }

                string? next = Path.GetDirectoryName(cur);
                if (string.Equals(next, cur, StringComparison.Ordinal))
                {
                    break;
                }

                cur = next;
            }
        }

        void AddServerRoot(List<string> target, string serverRoot)
        {
            AddRoot(target, serverRoot);
            if (TryResolveGitWorktreeMainRoot(serverRoot) is { } serverMainRoot)
            {
                AddRoot(target, serverMainRoot);
            }
        }

        void AddSiblingServerAncestors(List<string> target, string? startDir)
        {
            if (string.IsNullOrWhiteSpace(startDir))
            {
                return;
            }

            string tempRoot = NormalizeDir(Path.GetTempPath());
            StringComparison pathComparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

            string? cur = NormalizeDir(startDir);
            for (int depth = 0; depth < 10 && !string.IsNullOrEmpty(cur); depth++)
            {
                string? next = Path.GetDirectoryName(cur);
                if (string.IsNullOrEmpty(next) ||
                    string.Equals(next, cur, StringComparison.Ordinal) ||
                    string.Equals(cur, tempRoot, pathComparison))
                {
                    break;
                }

                AddServerRoot(target, Path.Combine(cur, "server"));
                if (TryResolveGitWorktreeMainRoot(cur) is { } mainRoot)
                {
                    string normalizedMain = NormalizeDir(mainRoot);
                    AddServerRoot(target, Path.Combine(normalizedMain, "server"));
                    if (Path.GetDirectoryName(normalizedMain) is { Length: > 0 } mainParent &&
                        !string.IsNullOrEmpty(Path.GetDirectoryName(mainParent)) &&
                        !string.Equals(mainParent, tempRoot, pathComparison))
                    {
                        AddServerRoot(target, Path.Combine(mainParent, "server"));
                    }
                }

                cur = next;
            }
        }

        static string? SelectCandidate(List<string> list)
        {
            string? firstWithoutNodeModules = null;
            foreach (string candidate in list)
            {
                if (!File.Exists(candidate))
                {
                    continue;
                }

                if (HasSiblingNodeModules(candidate))
                {
                    return candidate;
                }

                firstWithoutNodeModules ??= candidate;
            }

            return firstWithoutNodeModules;
        }

        // Prefer a worker co-located with the target client/stock directory (including its git worktree main root)
        // before falling back to ambient working/assembly directories.
        var clientCandidates = new List<string>();
        AddAncestors(clientCandidates, clientDirectory, skipSelf: true);
        if (SelectCandidate(clientCandidates) is { } clientWorker)
        {
            return clientWorker;
        }

        var ambientCandidates = new List<string>();
        AddAncestors(ambientCandidates, currentDirectory, skipSelf: false);
        AddAncestors(ambientCandidates, appBaseDirectory, skipSelf: false);
        if (SelectCandidate(ambientCandidates) is { } ambientWorker)
        {
            return ambientWorker;
        }

        // Fallback when CWD/executable is outside a server repo/worktree:
        // check LOCALEXILE_SERVER_DIR first, then sibling server/Tools/ooz relative to CWD / app base.
        if (!string.IsNullOrWhiteSpace(envServerDir))
        {
            try
            {
                string serverDir = NormalizeDir(envServerDir.Trim());
                var serverDirCandidates = new List<string>();
                AddServerRoot(serverDirCandidates, serverDir);

                if (SelectCandidate(serverDirCandidates) is { } serverDirWorker)
                {
                    return serverDirWorker;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // Ignore malformed env var and continue with sibling fallback.
            }
        }

        var siblingServerCandidates = new List<string>();
        AddSiblingServerAncestors(siblingServerCandidates, currentDirectory);
        AddSiblingServerAncestors(siblingServerCandidates, appBaseDirectory);
        return SelectCandidate(siblingServerCandidates);
    }

    internal static bool HasSiblingNodeModules(string? oozWorkerScript)
    {
        if (string.IsNullOrWhiteSpace(oozWorkerScript))
        {
            return false;
        }

        string? dir = Path.GetDirectoryName(Path.GetFullPath(oozWorkerScript));
        return !string.IsNullOrEmpty(dir) && Directory.Exists(Path.Combine(dir, "node_modules"));
    }

    /// <summary>
    /// The Node.js that runs <paramref name="oozWorkerScript"/>: the one a LocalExile release ships
    /// (<c>Tools/node</c> beside <c>Tools/ooz</c>), else <c>node</c> from PATH.
    /// </summary>
    internal static string NodeFor(string oozWorkerScript)
    {
        string? tools = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(oozWorkerScript)));
        if (string.IsNullOrEmpty(tools))
        {
            return "node";
        }

        string bundled = Path.Combine(tools, "node", OperatingSystem.IsWindows() ? "node.exe" : "node");
        return File.Exists(bundled) ? bundled : "node";
    }

    private static string? TryResolveGitWorktreeMainRoot(string dir)
    {
        string dotGitFile = Path.Combine(dir, ".git");
        if (!File.Exists(dotGitFile))
        {
            return null;
        }

        try
        {
            string? gitDirSpec = null;
            foreach (string rawLine in File.ReadLines(dotGitFile))
            {
                string line = rawLine.Trim();
                if (line.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase))
                {
                    gitDirSpec = line["gitdir:".Length..].Trim();
                    break;
                }
            }

            if (string.IsNullOrWhiteSpace(gitDirSpec))
            {
                return null;
            }

            string normalizedGitDirSpec = gitDirSpec.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
            string gitDir = Path.IsPathRooted(normalizedGitDirSpec)
                ? Path.GetFullPath(normalizedGitDirSpec)
                : Path.GetFullPath(Path.Combine(dir, normalizedGitDirSpec));

            string commonDirFile = Path.Combine(gitDir, "commondir");
            if (!File.Exists(commonDirFile))
            {
                return null;
            }

            string commonSpec = File.ReadAllText(commonDirFile).Trim();
            if (string.IsNullOrWhiteSpace(commonSpec))
            {
                return null;
            }

            string normalizedCommonSpec = commonSpec.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
            string commonGitDir = Path.IsPathRooted(normalizedCommonSpec)
                ? Path.GetFullPath(normalizedCommonSpec)
                : Path.GetFullPath(Path.Combine(gitDir, normalizedCommonSpec));

            return Path.GetDirectoryName(commonGitDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static byte[] DecompressWhole(ReadOnlySpan<byte> bundle, HybridOodleDecoder decoder)
    {
        if (bundle.Length < MinBundleHeaderBytes)
        {
            throw new InvalidDataException($"Truncated Bundles2 header ({bundle.Length} bytes).");
        }

        int decompressedSize = BinaryPrimitives.ReadInt32LittleEndian(bundle[..4]);
        if (decompressedSize < 0 || decompressedSize > MaxBundleDecompressedBytes)
        {
            throw new InvalidDataException($"Invalid Bundles2 decompressed size {decompressedSize}.");
        }

        return DecompressSlice(bundle, 0, decompressedSize, decoder);
    }

    private static byte[] DecompressSlice(
        ReadOnlySpan<byte> bundle,
        int sliceOffset,
        int sliceSize,
        HybridOodleDecoder decoder)
    {
        ValidateBundleHeader(bundle, sliceOffset, sliceSize,
            out int decompressedSize, out int chunkCount, out int granularity);

        byte[] result = new byte[sliceSize];
        long chunkBegin = MinBundleHeaderBytes + ((long)chunkCount * 4L);
        long decompOffset = 0;
        int destOffset = 0;
        long sliceEnd = (long)sliceOffset + sliceSize;

        for (int idx = 0; idx < chunkCount && decompOffset < sliceEnd; idx++)
        {
            int chunkSize = BinaryPrimitives.ReadInt32LittleEndian(
                bundle.Slice(MinBundleHeaderBytes + (idx * 4), 4));
            long decompChunkSizeLong = idx == chunkCount - 1
                ? decompressedSize - decompOffset
                : granularity;
            if (chunkSize < 0 || chunkBegin + chunkSize > bundle.Length ||
                decompChunkSizeLong < 0 || decompChunkSizeLong > MaxSliceBytes)
            {
                throw new InvalidDataException($"Invalid Bundles2 chunk {idx} bounds.");
            }

            int decompChunkSize = (int)decompChunkSizeLong;
            if (decompChunkSize > 0 &&
                Math.Max(decompOffset, sliceOffset) < Math.Min(decompOffset + decompChunkSize, sliceEnd))
            {
                int begin = (int)Math.Max(sliceOffset - decompOffset, 0L);
                int end = (int)Math.Min(sliceEnd - decompOffset, decompChunkSize);

                ReadOnlySpan<byte> chunkCompressed = bundle.Slice((int)chunkBegin, chunkSize);
                byte[] chunkData = chunkSize == decompChunkSize
                    ? chunkCompressed.ToArray()
                    : decoder.Decompress(chunkCompressed, decompChunkSize);

                chunkData.AsSpan(begin, end - begin).CopyTo(result.AsSpan(destOffset));
                destOffset += end - begin;
            }

            decompOffset += decompChunkSize;
            chunkBegin += chunkSize;
        }

        if (destOffset != sliceSize)
        {
            throw new InvalidDataException($"Bundle slice incomplete: wrote {destOffset} of {sliceSize} bytes.");
        }

        return result;
    }

    private static void ValidateBundleHeader(
        ReadOnlySpan<byte> bundle,
        int sliceOffset,
        int sliceSize,
        out int decompressedSize,
        out int chunkCount,
        out int granularity)
    {
        if (bundle.Length < MinBundleHeaderBytes)
        {
            throw new InvalidDataException($"Truncated Bundles2 header ({bundle.Length} bytes).");
        }

        decompressedSize = BinaryPrimitives.ReadInt32LittleEndian(bundle[..4]);
        chunkCount = BinaryPrimitives.ReadInt32LittleEndian(bundle.Slice(36, 4));
        granularity = BinaryPrimitives.ReadInt32LittleEndian(bundle.Slice(40, 4));

        if (decompressedSize < 0 || decompressedSize > MaxBundleDecompressedBytes)
        {
            throw new InvalidDataException($"Invalid Bundles2 decompressed size {decompressedSize}.");
        }

        if (sliceOffset < 0 || sliceSize < 0 || sliceSize > MaxSliceBytes ||
            (long)sliceOffset + sliceSize > decompressedSize)
        {
            throw new InvalidDataException(
                $"Invalid Bundles2 slice [{sliceOffset}, +{sliceSize}) for size {decompressedSize}.");
        }

        if (chunkCount < 0 || MinBundleHeaderBytes + ((long)chunkCount * 4L) > bundle.Length)
        {
            throw new InvalidDataException($"Invalid Bundles2 chunk count {chunkCount}.");
        }

        if (chunkCount > 1 && granularity <= 0)
        {
            throw new InvalidDataException($"Invalid Bundles2 chunk granularity {granularity}.");
        }
    }

    internal sealed class HybridOodleDecoder(string? oozWorkerScript) : IDisposable
    {
        private readonly Kraken _kraken = new();
        private Process? _nodeProcess;
        private Stream? _toWorker;
        private Stream? _fromWorker;
        private bool _preferWorker;

        public byte[] Decompress(ReadOnlySpan<byte> compressed, int uncompressedSize)
        {
            if (!_preferWorker)
            {
                try
                {
                    return _kraken.Decompress(compressed, uncompressedSize).ToArray();
                }
                // OozSharp also fails some stock Mermaid chunks with non-DecoderException errors (e.g. "DecodeBytes" in
                // v8 rig.ast bundles) that the ooz worker decodes fine.
                catch (Exception ex) when (!string.IsNullOrEmpty(oozWorkerScript) && ex is not OutOfMemoryException)
                {
                    _preferWorker = true;
                }
            }

            return DecompressWithNodeWorker(compressed, uncompressedSize);
        }

        private byte[] DecompressWithNodeWorker(ReadOnlySpan<byte> compressed, int uncompressedSize)
        {
            EnsureWorkerStarted();

            try
            {
                Span<byte> reqHeader = stackalloc byte[8];
                BinaryPrimitives.WriteUInt32LittleEndian(reqHeader[..4], (uint)uncompressedSize);
                BinaryPrimitives.WriteUInt32LittleEndian(reqHeader[4..8], (uint)compressed.Length);
                _toWorker!.Write(reqHeader);
                _toWorker.Write(compressed);
                _toWorker.Flush();

                Span<byte> respHeader = stackalloc byte[8];
                ReadExactly(_fromWorker!, respHeader);
                uint status = BinaryPrimitives.ReadUInt32LittleEndian(respHeader[..4]);
                int outLen = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(respHeader[4..8]));

                byte[] payload = new byte[outLen];
                ReadExactly(_fromWorker!, payload);
                if (status != 0)
                {
                    throw new InvalidDataException($"ooz_worker error: {Encoding.UTF8.GetString(payload)}");
                }

                return payload;
            }
            catch (Exception ex) when (ex is IOException or EndOfStreamException)
            {
                ResetWorker();
                throw;
            }
        }

        private void EnsureWorkerStarted()
        {
            if (_nodeProcess is not null)
            {
                if (!_nodeProcess.HasExited)
                {
                    return;
                }

                ResetWorker();
            }

            if (string.IsNullOrEmpty(oozWorkerScript) || !File.Exists(oozWorkerScript))
            {
                throw new InvalidOperationException(
                    "Oodle chunk requires Selkie/Leviathan support; supply pre-extracted Data/*.datc64 or LocalExile Tools/ooz/ooz_worker.mjs.");
            }

            string node = NodeFor(oozWorkerScript);
            var psi = new ProcessStartInfo
            {
                FileName = node,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = false,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add(oozWorkerScript);

            try
            {
                _nodeProcess = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start node ooz_worker.");
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                throw new InvalidOperationException($"Could not start '{node}' for ooz_worker ({ex.Message}); Node.js must be in Tools/node beside Tools/ooz or on PATH.", ex);
            }

            _toWorker = _nodeProcess.StandardInput.BaseStream;
            _fromWorker = _nodeProcess.StandardOutput.BaseStream;
        }

        private void ReadExactly(Stream stream, Span<byte> buffer)
        {
            int offset = 0;
            while (offset < buffer.Length)
            {
                int n = stream.Read(buffer[offset..]);
                if (n == 0)
                {
                    string hint = !string.IsNullOrEmpty(oozWorkerScript) && !HasSiblingNodeModules(oozWorkerScript)
                        ? $" (missing 'node_modules' beside '{oozWorkerScript}'; run 'npm ci' in Tools/ooz or set LOCALEXILE_OOZ_WORKER to a checkout with node_modules installed)"
                        : string.Empty;
                    throw new EndOfStreamException($"ooz_worker closed stdout unexpectedly{hint}.");
                }

                offset += n;
            }
        }

        private void ResetWorker()
        {
            if (_nodeProcess is null)
            {
                return;
            }

            try
            {
                _toWorker?.Dispose();
            }
            catch (IOException)
            {
            }

            try
            {
                _fromWorker?.Dispose();
            }
            catch (IOException)
            {
            }

            try
            {
                if (!_nodeProcess.HasExited && !_nodeProcess.WaitForExit(2000))
                {
                    _nodeProcess.Kill(entireProcessTree: true);
                }
            }
            catch (InvalidOperationException)
            {
            }

            _nodeProcess.Dispose();
            _nodeProcess = null;
            _toWorker = null;
            _fromWorker = null;
        }

        public void Dispose() => ResetWorker();
    }
}
