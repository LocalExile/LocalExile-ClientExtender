using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LocalExile.Client.Waypoint;

/// <summary>
/// Block encoding mode used inside <c>NMB1</c> mod bundles.
/// </summary>
public enum BundleCompressionMode
{
    /// <summary>Uncompressed Oodle-compatible stored blocks (<c>0xCC 0x06</c>).</summary>
    Stored = 0,
    /// <summary>RFC 1951 raw Deflate compressed blocks (<c>0xCC 0x07</c>).</summary>
    Deflate = 1,
    /// <summary>RFC 7932 Brotli compressed blocks (<c>0xCC 0x08</c>).</summary>
    Brotli = 2,
}

/// <summary>Metadata for a single file stored inside a NativeMods prototype bundle.</summary>
public sealed record BundleFileEntry(
    [property: JsonPropertyName("virtualPath")] string VirtualPath,
    [property: JsonPropertyName("offset")] long Offset,
    [property: JsonPropertyName("uncompressedSize")] int UncompressedSize,
    [property: JsonPropertyName("storedSize")] int StoredSize,
    [property: JsonPropertyName("blockCount")] int BlockCount,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("encoding")] string Encoding);

/// <summary>Companion <c>manifest.json</c> written beside <c>&lt;id&gt;-&lt;hash&gt;.bundle.bin</c>.</summary>
public sealed record ModBundleManifest(
    [property: JsonPropertyName("formatVersion")] int FormatVersion,
    [property: JsonPropertyName("modId")] string ModId,
    [property: JsonPropertyName("modVersion")] string ModVersion,
    [property: JsonPropertyName("bundleFile")] string BundleFile,
    [property: JsonPropertyName("bundleSha256")] string BundleSha256,
    [property: JsonPropertyName("blockSize")] int BlockSize,
    [property: JsonPropertyName("files")] IReadOnlyList<BundleFileEntry> Files,
    [property: JsonPropertyName("compression")] string Compression = "stored");

/// <summary>Result of packing a mod's <c>client/</c> directory into a deterministic bundle.</summary>
public sealed record PackedBundleResult(
    string BundlePath,
    string ManifestPath,
    ModBundleManifest Manifest);

/// <summary>Result of verifying a packed bundle against its companion <c>manifest.json</c>.</summary>
public sealed record BundleVerificationResult(
    bool IsValid,
    IReadOnlyList<string> Errors);

/// <summary>
/// Packs a mod's <c>client/</c> payload directory into a deterministic <c>&lt;id&gt;-&lt;hash&gt;.bundle.bin</c>
/// using Oodle-compatible uncompressed stored blocks (<c>0xCC 0x06</c> per 0x40000-byte chunk, as verified in
/// <c>10-verification.md</c> §2) plus a companion <c>manifest.json</c> with SHA-256 verification.
/// </summary>
public static class ModBundlePacker
{
    public const int FormatVersion = 1;
    public const int StoredBlockSize = 0x40000; // 256 KiB, matching PoE bundle granule size
    public const long MaxEntryUncompressedBytes = 128L * 1024 * 1024;
    public const long MaxBundleUncompressedBytes = 512L * 1024 * 1024;
    public const int MaxBlockCount = (int)((MaxEntryUncompressedBytes + StoredBlockSize - 1) / StoredBlockSize);
    public static readonly byte[] Magic = "NMB1"u8.ToArray();
    private static readonly byte[] OodleStoredBlockHeader = [0xCC, 0x06];
    private static readonly byte[] DeflateBlockHeader = [0xCC, 0x07];
    private static readonly byte[] BrotliBlockHeader = [0xCC, 0x08];

    private static readonly Encoding Utf16LeNoBom = new UnicodeEncoding(bigEndian: false, byteOrderMark: false);

    private static readonly HashSet<string> ClientTextBomExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ui", ".ot", ".otc", ".ao", ".aoc", ".it", ".itc", ".act", ".epk", ".ddt", ".pet", ".trl",
        ".txt", ".xml", ".ffx", ".fxgraph"
    };

    private static readonly HashSet<string> ClientTextNoBomExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".sm", ".mat", ".amd"
    };

    /// <summary>
    /// Normalized virtual paths whose extension normally uses UTF-16LE BOM (e.g. <c>.txt</c>)
    /// but which Path of Exile 3.29 requires to be emitted without a BOM.
    /// </summary>
    private static readonly HashSet<string> ClientTextNoBomPaths = new(StringComparer.OrdinalIgnoreCase)
    {
        "art/uiimages1.txt"
    };

    /// <summary>
    /// Encodes a UTF-8 or UTF-16 text file to Path of Exile 3.29's expected BOM text format:
    /// UTF-16LE with BOM (<c>FF FE</c>) and CRLF line endings (matching <c>spikes/encode-overlay.py</c>).
    /// </summary>
    public static byte[] EncodeClientText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        string stripped = text.TrimStart('\uFEFF');
        string crlf = stripped.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal);
        byte[] payload = Encoding.Unicode.GetBytes(crlf);
        byte[] result = new byte[2 + payload.Length];
        result[0] = 0xFF;
        result[1] = 0xFE;
        payload.CopyTo(result, 2);
        return result;
    }

    /// <summary>
    /// Encodes a UTF-8 or UTF-16 text file to Path of Exile 3.29's BOM-less text format (<c>.sm</c>, <c>.mat</c>, <c>.amd</c>):
    /// UTF-16LE without BOM and CRLF line endings.
    /// </summary>
    public static byte[] EncodeClientTextNoBom(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        string stripped = text.TrimStart('\uFEFF');
        string crlf = stripped.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal);
        return Utf16LeNoBom.GetBytes(crlf);
    }

    private static byte[] ReadFileBounded(string fullPath, string virtualPath, long maxBytes)
    {
        using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (fs.CanSeek && fs.Length > maxBytes)
            throw new InvalidDataException(
                $"Bundle entry '{virtualPath}' ({fs.Length} bytes) exceeds max entry size ({maxBytes} bytes).");

        using var ms = new MemoryStream();
        byte[] chunk = new byte[8192];
        long totalRead = 0;
        while (true)
        {
            int toRead = (int)Math.Min(chunk.Length, maxBytes - totalRead + 1);
            int read = fs.Read(chunk, 0, toRead);
            if (read == 0)
                break;
            totalRead += read;
            if (totalRead > maxBytes)
                throw new InvalidDataException(
                    $"Bundle entry '{virtualPath}' exceeds max entry size ({maxBytes} bytes).");
            ms.Write(chunk, 0, read);
        }

        return ms.ToArray();
    }

    private static long ComputeClientTextByteLength(string text, bool includeBom)
    {
        int start = 0;
        while (start < text.Length && text[start] == '\uFEFF')
            start++;

        long bytes = includeBom ? 2L : 0L;
        for (int i = start; i < text.Length; i++)
        {
            char ch = text[i];
            if (ch == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n')
                    i++;
                bytes += 4L;
            }
            else if (ch == '\n')
            {
                bytes += 4L;
            }
            else
            {
                bytes += 2L;
            }
        }

        return bytes;
    }

    /// <summary>Encodes text according to <paramref name="virtualPath"/> (UTF-16LE BOM, UTF-16LE no-BOM, or UTF-8).</summary>
    public static byte[] EncodeClientText(string text, string virtualPath)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(virtualPath);
        if (IsClientTextNoBomPath(virtualPath))
            return EncodeClientTextNoBom(text);
        string ext = Path.GetExtension(DualModPackageValidator.NormalizeVirtualPath(virtualPath));
        if (ClientTextBomExtensions.Contains(ext))
            return EncodeClientText(text);
        return Encoding.UTF8.GetBytes(text);
    }

    /// <summary>
    /// Returns true if <paramref name="virtualPath"/> must be encoded as BOM-less UTF-16LE CRLF
    /// (either by extension such as <c>.sm</c>/<c>.mat</c>/<c>.amd</c>, or by normalized path exception such as <c>art/uiimages1.txt</c>).
    /// </summary>
    public static bool IsClientTextNoBomPath(string virtualPath)
    {
        if (string.IsNullOrWhiteSpace(virtualPath))
            return false;

        string normalized = DualModPackageValidator.NormalizeVirtualPath(virtualPath);
        return ClientTextNoBomPaths.Contains(normalized)
            || ClientTextNoBomExtensions.Contains(Path.GetExtension(normalized));
    }

    public static bool IsClientTextNoBomExtension(string virtualPath) =>
        IsClientTextNoBomPath(virtualPath);

    public static bool IsClientTextExtension(string virtualPath)
    {
        if (string.IsNullOrWhiteSpace(virtualPath))
            return false;

        string normalized = DualModPackageValidator.NormalizeVirtualPath(virtualPath);
        if (ClientTextNoBomPaths.Contains(normalized))
            return true;

        string ext = Path.GetExtension(normalized);
        return ClientTextBomExtensions.Contains(ext) || ClientTextNoBomExtensions.Contains(ext);
    }

    /// <summary>
    /// Packs all files under <paramref name="sourceClientDir"/> into a deterministic
    /// <c>&lt;modId&gt;-&lt;shortHash&gt;.bundle.bin</c> and <c>manifest.json</c> in <paramref name="outputDir"/>.
    /// Supports Oodle-compatible stored blocks (<c>0xCC 0x06</c>), Deflate (<c>0xCC 0x07</c>), and Brotli (<c>0xCC 0x08</c>).
    /// </summary>
    public static PackedBundleResult Pack(
        string modId,
        string modVersion,
        string sourceClientDir,
        string outputDir,
        bool encodeTextAsUtf16Le = true,
        BundleCompressionMode compression = BundleCompressionMode.Stored)
    {
        if (!DualModManifest.IsValidId(modId))
            throw new ArgumentException($"Invalid mod id '{modId}'.", nameof(modId));
        if (!Directory.Exists(sourceClientDir))
            throw new DirectoryNotFoundException($"Source client directory not found: '{sourceClientDir}'.");

        Directory.CreateDirectory(outputDir);

        // Deterministic ordering by lower-case ordinal virtual path
        var enumOpts = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        var sourceFiles = Directory.EnumerateFiles(sourceClientDir, "*", enumOpts)
            .Select(fullPath => (
                FullPath: fullPath,
                VirtualPath: DualModPackageValidator.NormalizeVirtualPath(Path.GetRelativePath(sourceClientDir, fullPath)).ToLowerInvariant()))
            .OrderBy(item => item.VirtualPath, StringComparer.Ordinal)
            .ToList();

        foreach (var (_, vpath) in sourceFiles)
        {
            if (!DualModPackageValidator.IsSafeRelativeVirtualPath(vpath))
                throw new InvalidDataException($"Unsafe virtual path '{vpath}'.");
        }

        // Build bundle bytes in memory (bounded by MaxBundleUncompressedBytes) for deterministic content hash naming
        using var bundleStream = new MemoryStream();
        WriteHeader(bundleStream, sourceFiles.Count);

        long totalUncompressed = 0;
        var entries = new List<BundleFileEntry>(sourceFiles.Count);
        foreach (var (fullPath, virtualPath) in sourceFiles)
        {
            var info = new FileInfo(fullPath);
            if (info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"Refusing to pack symlink/reparse point '{virtualPath}'.");

            byte[] rawBytes = ReadFileBounded(fullPath, virtualPath, MaxEntryUncompressedBytes);
            byte[] payloadBytes;
            string encoding;
            if (encodeTextAsUtf16Le && IsClientTextExtension(virtualPath))
            {
                string text = DualModPackageValidator.DecodeTextAutoEncoding(rawBytes);
                bool noBom = IsClientTextNoBomExtension(virtualPath);
                long expectedBytes = ComputeClientTextByteLength(text, includeBom: !noBom);
                if (expectedBytes > MaxEntryUncompressedBytes)
                    throw new InvalidDataException(
                        $"Bundle entry '{virtualPath}' ({expectedBytes} bytes after UTF-16LE CRLF encoding) " +
                        $"exceeds max entry size ({MaxEntryUncompressedBytes} bytes).");
                payloadBytes = noBom ? EncodeClientTextNoBom(text) : EncodeClientText(text);
                encoding = noBom ? "utf-16le-nobom-crlf" : "utf-16le-bom-crlf";
            }
            else
            {
                payloadBytes = rawBytes;
                encoding = "binary";
            }

            if (payloadBytes.Length > MaxEntryUncompressedBytes)
                throw new InvalidDataException(
                    $"Bundle entry '{virtualPath}' ({payloadBytes.Length} bytes) exceeds max entry size " +
                    $"({MaxEntryUncompressedBytes} bytes).");
            totalUncompressed = checked(totalUncompressed + payloadBytes.Length);
            if (totalUncompressed > MaxBundleUncompressedBytes)
                throw new InvalidDataException(
                    $"Total uncompressed bundle size ({totalUncompressed} bytes) exceeds limit " +
                    $"({MaxBundleUncompressedBytes} bytes).");

            string payloadSha = Convert.ToHexStringLower(SHA256.HashData(payloadBytes));
            long entryOffset = bundleStream.Position;
            int blockCount = WriteBlocks(bundleStream, payloadBytes, compression);
            int storedSize = checked((int)(bundleStream.Position - entryOffset));

            entries.Add(new BundleFileEntry(
                virtualPath,
                entryOffset,
                payloadBytes.Length,
                storedSize,
                blockCount,
                payloadSha,
                encoding));
        }

        byte[] bundleBytes = bundleStream.ToArray();
        string bundleSha256 = Convert.ToHexStringLower(SHA256.HashData(bundleBytes));
        string shortHash = bundleSha256[..12];
        string bundleFileName = $"{modId}-{shortHash}.bundle.bin";
        string bundlePath = Path.Combine(outputDir, bundleFileName);
        string manifestPath = Path.Combine(outputDir, "manifest.json");

        File.WriteAllBytes(bundlePath, bundleBytes);

        string compressionName = compression switch
        {
            BundleCompressionMode.Stored => "stored",
            BundleCompressionMode.Deflate => "deflate",
            BundleCompressionMode.Brotli => "brotli",
            _ => throw new ArgumentOutOfRangeException(nameof(compression)),
        };

        var manifest = new ModBundleManifest(
            FormatVersion,
            modId,
            modVersion,
            bundleFileName,
            bundleSha256,
            StoredBlockSize,
            entries,
            compressionName);

        File.WriteAllText(
            manifestPath,
            JsonSerializer.Serialize(manifest, DualModManifest.SerializerOptions),
            new UTF8Encoding(false));

        return new PackedBundleResult(bundlePath, manifestPath, manifest);
    }

    /// <summary>Loads a companion bundle <c>manifest.json</c>.</summary>
    public static ModBundleManifest LoadManifest(string manifestPath)
    {
        string json = File.ReadAllText(manifestPath);
        return JsonSerializer.Deserialize<ModBundleManifest>(json, DualModManifest.SerializerOptions)
            ?? throw new InvalidDataException("Bundle manifest is empty or invalid.");
    }

    /// <summary>
    /// Verifies the bundle binary header, overall SHA-256, and every entry's stored blocks and per-file SHA-256.
    /// </summary>
    public static BundleVerificationResult Verify(string bundlePath, string manifestPath)
    {
        var errors = new List<string>();
        if (!File.Exists(bundlePath))
        {
            errors.Add($"Bundle file not found: '{bundlePath}'.");
            return new(false, errors);
        }
        if (!File.Exists(manifestPath))
        {
            errors.Add($"Bundle manifest not found: '{manifestPath}'.");
            return new(false, errors);
        }

        ModBundleManifest manifest;
        try
        {
            manifest = LoadManifest(manifestPath);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException)
        {
            errors.Add($"Failed to parse bundle manifest: {ex.Message}");
            return new(false, errors);
        }

        if (manifest.FormatVersion != FormatVersion)
            errors.Add($"Unsupported bundle format version {manifest.FormatVersion}; expected {FormatVersion}.");

        byte[] bundleBytes = File.ReadAllBytes(bundlePath);
        string actualBundleSha = Convert.ToHexStringLower(SHA256.HashData(bundleBytes));
        if (!actualBundleSha.Equals(manifest.BundleSha256, StringComparison.OrdinalIgnoreCase))
            errors.Add($"Bundle SHA-256 mismatch: expected {manifest.BundleSha256}, actual {actualBundleSha}.");

        if (bundleBytes.Length < 16 || !bundleBytes.AsSpan(0, 4).SequenceEqual(Magic))
        {
            errors.Add("Invalid bundle magic header (expected 'NMB1').");
            return new(false, errors);
        }

        int headerVersion = BinaryPrimitives.ReadInt32LittleEndian(bundleBytes.AsSpan(4, 4));
        int headerEntryCount = BinaryPrimitives.ReadInt32LittleEndian(bundleBytes.AsSpan(8, 4));
        if (headerVersion != FormatVersion)
            errors.Add($"Header format version mismatch: {headerVersion}.");
        if (headerEntryCount != manifest.Files.Count)
            errors.Add($"Header file count ({headerEntryCount}) does not match manifest ({manifest.Files.Count}).");

        long totalUncompressed = 0;
        foreach (var entry in manifest.Files)
        {
            if (!DualModPackageValidator.IsSafeRelativeVirtualPath(entry.VirtualPath))
            {
                errors.Add($"Unsafe virtual path in manifest: '{entry.VirtualPath}'.");
                continue;
            }

            if (entry.UncompressedSize < 0 || entry.UncompressedSize > MaxEntryUncompressedBytes)
            {
                errors.Add(
                    $"Entry '{entry.VirtualPath}' uncompressedSize {entry.UncompressedSize} "
                    + $"exceeds limit {MaxEntryUncompressedBytes}.");
                continue;
            }

            totalUncompressed += entry.UncompressedSize;
            if (totalUncompressed > MaxBundleUncompressedBytes)
            {
                errors.Add(
                    $"Bundle total uncompressed size exceeds configured limit of {MaxBundleUncompressedBytes} bytes.");
                break;
            }

            try
            {
                byte[] decoded = ReadEntryBytes(bundleBytes, entry);
                string actualEntrySha = Convert.ToHexStringLower(SHA256.HashData(decoded));
                if (!actualEntrySha.Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
                    errors.Add($"Entry '{entry.VirtualPath}' SHA-256 mismatch.");
            }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentOutOfRangeException)
            {
                errors.Add($"Entry '{entry.VirtualPath}' failed to decode: {ex.Message}");
            }
        }

        return new(errors.Count == 0, errors);
    }

    /// <summary>Reads a single virtual path directly from a packed bundle, verifying its SHA-256.</summary>
    public static byte[] ReadEntry(string bundlePath, string manifestPath, string virtualPath)
    {
        string normalized = DualModPackageValidator.NormalizeVirtualPath(virtualPath).ToLowerInvariant();
        var manifest = LoadManifest(manifestPath);
        var entry = manifest.Files.FirstOrDefault(f => f.VirtualPath.Equals(normalized, StringComparison.OrdinalIgnoreCase))
            ?? throw new FileNotFoundException($"Virtual path '{virtualPath}' not found in bundle '{manifest.BundleFile}'.");

        byte[] bundleBytes = File.ReadAllBytes(bundlePath);
        byte[] decoded = ReadEntryBytes(bundleBytes, entry);
        string actualSha = Convert.ToHexStringLower(SHA256.HashData(decoded));
        if (!actualSha.Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Entry '{entry.VirtualPath}' failed SHA-256 verification.");

        return decoded;
    }

    /// <summary>
    /// Verifies and unpacks all files from a packed bundle into <paramref name="targetDir"/> in a single pass.
    /// </summary>
    public static IReadOnlyList<string> Unpack(string bundlePath, string manifestPath, string targetDir)
    {
        if (!File.Exists(bundlePath))
            throw new InvalidDataException($"Bundle verification failed: Bundle file not found: {bundlePath}");
        if (!File.Exists(manifestPath))
            throw new InvalidDataException($"Bundle verification failed: Manifest file not found: {manifestPath}");

        ModBundleManifest manifest;
        try
        {
            manifest = LoadManifest(manifestPath);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException)
        {
            throw new InvalidDataException(
                $"Bundle verification failed: Failed to parse bundle manifest: {ex.Message}", ex);
        }

        if (manifest.FormatVersion != FormatVersion)
        {
            throw new InvalidDataException(
                $"Bundle verification failed: Unsupported bundle format version "
                + $"{manifest.FormatVersion}; expected {FormatVersion}.");
        }

        byte[] bundleBytes = File.ReadAllBytes(bundlePath);
        string actualBundleSha = Convert.ToHexStringLower(SHA256.HashData(bundleBytes));
        if (!actualBundleSha.Equals(manifest.BundleSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"Bundle verification failed: Bundle SHA-256 mismatch: "
                + $"expected {manifest.BundleSha256}, actual {actualBundleSha}.");
        }

        if (bundleBytes.Length < 16 || !bundleBytes.AsSpan(0, 4).SequenceEqual(Magic))
        {
            throw new InvalidDataException(
                "Bundle verification failed: Invalid bundle magic header (expected 'NMB1').");
        }

        int headerVersion = BinaryPrimitives.ReadInt32LittleEndian(bundleBytes.AsSpan(4, 4));
        int headerEntryCount = BinaryPrimitives.ReadInt32LittleEndian(bundleBytes.AsSpan(8, 4));
        if (headerVersion != FormatVersion)
        {
            throw new InvalidDataException(
                $"Bundle verification failed: Header format version mismatch: {headerVersion}.");
        }

        if (headerEntryCount != manifest.Files.Count)
        {
            throw new InvalidDataException(
                $"Bundle verification failed: Header file count ({headerEntryCount}) "
                + $"does not match manifest ({manifest.Files.Count}).");
        }

        string fullRoot = Path.GetFullPath(targetDir);
        string trimmedRoot = NormalizeUnpackRoot(fullRoot);

        if (!DualModPackageValidator.IsPhysicalPath(trimmedRoot))
            throw new InvalidDataException($"Bundle target directory '{targetDir}' traverses a symbolic link or reparse point.");

        string rootWithSep = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;

        string? stageParent = FindNearestExistingDirectory(Path.GetDirectoryName(trimmedRoot) ?? trimmedRoot);
        if (stageParent is null)
            throw new DirectoryNotFoundException($"Unable to resolve staging volume for target directory '{targetDir}'.");

        string stageDir = Path.Combine(stageParent, $".nmb-unpack-{Guid.NewGuid():N}");
        string? backupDir = null;
        Directory.CreateDirectory(stageDir);

        try
        {
            long totalUncompressed = 0;
            var stagedPairs = new List<(string RelOsPath, string StagedPath, string FinalPath)>(manifest.Files.Count);
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var entry in manifest.Files)
            {
                if (!DualModPackageValidator.IsSafeRelativeVirtualPath(entry.VirtualPath))
                {
                    throw new InvalidDataException(
                        $"Bundle verification failed: Unsafe virtual path in manifest: '{entry.VirtualPath}'.");
                }

                string normalizedPath = entry.VirtualPath.Replace('\\', '/');
                if (!seenPaths.Add(normalizedPath))
                {
                    throw new InvalidDataException(
                        $"Bundle verification failed: Duplicate virtual path in manifest: '{entry.VirtualPath}'.");
                }

                string relOsPath = Path.Combine(normalizedPath.Split('/'));
                string dest = Path.GetFullPath(Path.Combine(fullRoot, relOsPath));
                if (!dest.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Bundle entry '{entry.VirtualPath}' escapes target directory.");
                if (!DualModPackageValidator.IsPhysicalPath(dest))
                    throw new InvalidDataException(
                        $"Bundle entry '{entry.VirtualPath}' targets a symbolic link or reparse point.");

                if (entry.UncompressedSize < 0 ||
                    entry.UncompressedSize > MaxBundleUncompressedBytes - totalUncompressed)
                {
                    throw new InvalidDataException(
                        $"Bundle verification failed: Total uncompressed size exceeds "
                        + $"limit of {MaxBundleUncompressedBytes} bytes.");
                }
                totalUncompressed += entry.UncompressedSize;

                byte[] data = ReadEntryBytes(bundleBytes, entry);
                string actualEntrySha = Convert.ToHexStringLower(SHA256.HashData(data));
                if (!actualEntrySha.Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(
                        $"Bundle verification failed: Entry '{entry.VirtualPath}' SHA-256 mismatch.");
                }

                string staged = Path.Combine(stageDir, relOsPath);
                Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
                File.WriteAllBytes(staged, data);
                stagedPairs.Add((relOsPath, staged, dest));
            }

            if (!Directory.Exists(trimmedRoot))
            {
                string? targetParent = Path.GetDirectoryName(trimmedRoot);
                if (!string.IsNullOrEmpty(targetParent))
                {
                    if (!DualModPackageValidator.IsPhysicalPath(targetParent))
                        throw new InvalidDataException(
                            $"Bundle target directory '{targetDir}' traverses a symbolic link or reparse point.");
                    Directory.CreateDirectory(targetParent);
                    if (!DualModPackageValidator.IsPhysicalPath(targetParent))
                        throw new InvalidDataException(
                            $"Bundle target directory '{targetDir}' traverses a symbolic link or reparse point.");
                }

                Directory.Move(stageDir, trimmedRoot);
                return stagedPairs.Select(p => p.FinalPath).ToList();
            }

            backupDir = Path.Combine(stageParent, $".nmb-backup-{Guid.NewGuid():N}");
            var movedFiles = new List<(string DestPath, string? BackupPath)>(stagedPairs.Count);
            var extracted = new List<string>(stagedPairs.Count);
            try
            {
                foreach (var (relOsPath, staged, dest) in stagedPairs)
                {
                    string destParent = Path.GetDirectoryName(dest)!;
                    EnsurePhysicalDestinationDirectory(destParent, dest, relOsPath);

                    if (File.Exists(dest))
                    {
                        string backupPath = Path.Combine(backupDir, relOsPath);
                        Directory.CreateDirectory(Path.GetDirectoryName(backupPath)!);
                        File.Move(dest, backupPath, overwrite: true);
                        movedFiles.Add((dest, backupPath));
                        File.Move(staged, dest, overwrite: false);
                    }
                    else
                    {
                        File.Move(staged, dest, overwrite: false);
                        movedFiles.Add((dest, null));
                    }

                    extracted.Add(dest);
                }
            }
            catch
            {
                for (int i = movedFiles.Count - 1; i >= 0; i--)
                {
                    var (destPath, backupPath) = movedFiles[i];
                    try
                    {
                        if (backupPath is not null && File.Exists(backupPath))
                            File.Move(backupPath, destPath, overwrite: true);
                        else if (File.Exists(destPath))
                            File.Delete(destPath);
                    }
                    catch { }
                }
                throw;
            }

            return extracted;
        }
        finally
        {
            if (Directory.Exists(stageDir))
                try { Directory.Delete(stageDir, recursive: true); } catch { }
            if (backupDir is not null && Directory.Exists(backupDir))
                try { Directory.Delete(backupDir, recursive: true); } catch { }
        }
    }

    internal static string NormalizeUnpackRoot(string fullRoot)
    {
        return Path.TrimEndingDirectorySeparator(fullRoot);
    }

    internal static void EnsurePhysicalDestinationDirectory(string destParent, string dest, string relOsPath)
    {
        if (!DualModPackageValidator.IsPhysicalPath(destParent))
            throw new InvalidDataException(
                $"Bundle entry '{relOsPath}' targets a symbolic link or reparse point.");
        Directory.CreateDirectory(destParent);
        if (!DualModPackageValidator.IsPhysicalPath(dest))
            throw new InvalidDataException(
                $"Bundle entry '{relOsPath}' targets a symbolic link or reparse point.");
    }

    private static string? FindNearestExistingDirectory(string? startDir)
    {
        for (string? current = startDir; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            if (Directory.Exists(current))
                return current;
        }

        return null;
    }

    private static void WriteHeader(Stream stream, int entryCount)
    {
        Span<byte> header = stackalloc byte[16];
        Magic.CopyTo(header[..4]);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..8], FormatVersion);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..12], entryCount);
        BinaryPrimitives.WriteInt32LittleEndian(header[12..16], StoredBlockSize);
        stream.Write(header);
    }

    /// <summary>
    /// Writes payload as 0x40000-byte chunks using stored (<c>0xCC 0x06</c>), Deflate (<c>0xCC 0x07</c>), or Brotli (<c>0xCC 0x08</c>) framing.
    /// Stored blocks use <c>[u32 rawLen][0xCC 0x06][raw...]</c>; compressed blocks use <c>[u32 compLen][0xCC 0x07|0x08][u32 rawLen][compressed...]</c>.
    /// </summary>
    private static int WriteBlocks(Stream stream, byte[] payload, BundleCompressionMode compression)
    {
        Span<byte> lenBuf = stackalloc byte[4];
        if (payload.Length == 0)
        {
            BinaryPrimitives.WriteInt32LittleEndian(lenBuf, 0);
            stream.Write(lenBuf);
            stream.Write(OodleStoredBlockHeader);
            return 1;
        }

        int blocks = 0;
        int offset = 0;
        while (offset < payload.Length)
        {
            int chunkLen = Math.Min(StoredBlockSize, payload.Length - offset);
            if (compression == BundleCompressionMode.Stored)
            {
                BinaryPrimitives.WriteInt32LittleEndian(lenBuf, chunkLen);
                stream.Write(lenBuf);
                stream.Write(OodleStoredBlockHeader);
                stream.Write(payload, offset, chunkLen);
            }
            else
            {
                byte[] compressed = CompressChunk(payload.AsSpan(offset, chunkLen), compression);
                // Fall back to stored block if compression did not shrink the chunk.
                if (compressed.Length + 4 >= chunkLen)
                {
                    BinaryPrimitives.WriteInt32LittleEndian(lenBuf, chunkLen);
                    stream.Write(lenBuf);
                    stream.Write(OodleStoredBlockHeader);
                    stream.Write(payload, offset, chunkLen);
                }
                else
                {
                    BinaryPrimitives.WriteInt32LittleEndian(lenBuf, compressed.Length);
                    stream.Write(lenBuf);
                    stream.Write(compression == BundleCompressionMode.Deflate ? DeflateBlockHeader : BrotliBlockHeader);
                    BinaryPrimitives.WriteInt32LittleEndian(lenBuf, chunkLen);
                    stream.Write(lenBuf);
                    stream.Write(compressed);
                }
            }

            offset += chunkLen;
            blocks++;
        }

        return blocks;
    }

    private static byte[] CompressChunk(ReadOnlySpan<byte> raw, BundleCompressionMode mode)
    {
        using var ms = new MemoryStream(raw.Length);
        if (mode == BundleCompressionMode.Deflate)
        {
            using var ds = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true);
            ds.Write(raw);
        }
        else if (mode == BundleCompressionMode.Brotli)
        {
            using var bs = new BrotliStream(ms, CompressionLevel.Optimal, leaveOpen: true);
            bs.Write(raw);
        }
        else
        {
            return raw.ToArray();
        }

        return ms.ToArray();
    }

    private static byte[] DecompressChunk(byte[] bundleBytes, int offset, int compLen, int expectedRawLen, byte markerSubType)
    {
        using var src = new MemoryStream(bundleBytes, offset, compLen, writable: false);
        using Stream decompressor = markerSubType switch
        {
            0x07 => new DeflateStream(src, CompressionMode.Decompress),
            0x08 => new BrotliStream(src, CompressionMode.Decompress),
            _ => throw new InvalidDataException($"Unsupported NMB1 compression block subtype 0x{markerSubType:X2}."),
        };

        byte[] dst = new byte[expectedRawLen];
        int totalRead = 0;
        while (totalRead < expectedRawLen)
        {
            int n = decompressor.Read(dst, totalRead, expectedRawLen - totalRead);
            if (n == 0)
            {
                break;
            }

            totalRead += n;
        }

        if (totalRead != expectedRawLen || decompressor.ReadByte() != -1)
        {
            throw new InvalidDataException(
                $"Compressed NMB1 block decompressed size mismatch (expected {expectedRawLen}, read {totalRead}).");
        }

        return dst;
    }

    private static byte[] ReadEntryBytes(byte[] bundleBytes, BundleFileEntry entry)
    {
        if (entry.Offset < 16 || entry.StoredSize < 0 || entry.Offset > bundleBytes.Length - entry.StoredSize)
            throw new InvalidDataException("Entry offset/size falls outside bundle bounds.");

        if (entry.BlockCount <= 0 || entry.BlockCount > MaxBlockCount)
            throw new InvalidDataException($"Invalid NMB1 blockCount {entry.BlockCount} (max {MaxBlockCount}).");

        long maxAllowedUncompressed = Math.Min((long)entry.BlockCount * StoredBlockSize, MaxEntryUncompressedBytes);
        if (entry.UncompressedSize < 0 || entry.UncompressedSize > maxAllowedUncompressed)
            throw new InvalidDataException($"Invalid NMB1 uncompressedSize {entry.UncompressedSize} for {entry.BlockCount} block(s) (max {maxAllowedUncompressed}).");

        int initialCapacity = Math.Min(entry.UncompressedSize, Math.Max(entry.StoredSize, 65536));
        using var output = new MemoryStream(initialCapacity);
        long pos = entry.Offset;
        long end = entry.Offset + entry.StoredSize;
        int blocksRead = 0;

        while (pos < end)
        {
            if (pos + 6 > end)
                throw new InvalidDataException("Truncated NMB1 block header.");

            int payloadLen = BinaryPrimitives.ReadInt32LittleEndian(bundleBytes.AsSpan((int)pos, 4));
            byte marker0 = bundleBytes[pos + 4];
            byte marker1 = bundleBytes[pos + 5];
            pos += 6;

            if (marker0 != 0xCC)
                throw new InvalidDataException($"Invalid NMB1 block marker 0x{marker0:X2} 0x{marker1:X2}.");

            if (marker1 == 0x06)
            {
                // Stored block: [u32 rawLen][0xCC 0x06][raw bytes]
                if (payloadLen < 0 || payloadLen > StoredBlockSize)
                    throw new InvalidDataException($"Invalid stored block length {payloadLen}.");
                if (payloadLen > end - pos)
                    throw new InvalidDataException("Truncated stored block payload.");

                output.Write(bundleBytes, (int)pos, payloadLen);
                pos += payloadLen;
            }
            else if (marker1 is 0x07 or 0x08)
            {
                // Compressed block: [u32 compLen][0xCC 0x07|0x08][u32 rawLen][compressed bytes]
                if (pos + 4 > end)
                    throw new InvalidDataException("Truncated compressed block raw-length header.");

                int rawLen = BinaryPrimitives.ReadInt32LittleEndian(bundleBytes.AsSpan((int)pos, 4));
                pos += 4;
                if (rawLen < 0 || rawLen > StoredBlockSize)
                    throw new InvalidDataException($"Invalid compressed block raw length {rawLen}.");
                if (payloadLen < 0 || payloadLen > end - pos)
                    throw new InvalidDataException("Truncated compressed block payload.");

                byte[] decompressed = DecompressChunk(bundleBytes, (int)pos, payloadLen, rawLen, marker1);
                output.Write(decompressed, 0, decompressed.Length);
                pos += payloadLen;
            }
            else
            {
                throw new InvalidDataException($"Invalid NMB1 block marker (expected 0xCC 0x06/0x07/0x08, got 0x{marker0:X2} 0x{marker1:X2}).");
            }

            if (output.Length > entry.UncompressedSize)
                throw new InvalidDataException($"NMB1 entry expanded beyond declared uncompressedSize ({entry.UncompressedSize}).");

            blocksRead++;
        }

        if (blocksRead == 0)
            throw new InvalidDataException("NMB1 entry contains no stored blocks.");

        if (blocksRead != entry.BlockCount)
            throw new InvalidDataException($"Block count mismatch: expected {entry.BlockCount}, read {blocksRead}.");

        byte[] result = output.ToArray();
        if (result.Length != entry.UncompressedSize)
            throw new InvalidDataException($"Uncompressed size mismatch: expected {entry.UncompressedSize}, got {result.Length}.");

        return result;
    }
}
