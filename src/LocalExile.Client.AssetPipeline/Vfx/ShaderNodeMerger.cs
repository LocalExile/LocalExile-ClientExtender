using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Client.AssetPipeline.Vfx;

/// <summary>Top-level block kind inside a Path of Exile 3.29 <c>.ffx</c> shader node file.</summary>
public enum ShaderNodeBlockKind
{
    Declarations = 0,
    Fragment = 1,
}

/// <summary>A single parsed <c>DECLARATIONS</c> or <c>FRAGMENT</c> block from an <c>.ffx</c> file.</summary>
public sealed record ShaderNodeBlock(
    ShaderNodeBlockKind Kind,
    string Name,
    string RawText,
    int StartLine);

/// <summary>
/// One mod's <c>.ffx</c> snippet contribution targeting a stock <c>shaders/renderer/nodes/*.ffx</c> file.
/// </summary>
public sealed record ShaderNodeSnippet(
    string ModId,
    string TargetPath,
    string SourcePath,
    string Content);

/// <summary>Result of merging one or more mod <c>.ffx</c> snippets onto a stock node file.</summary>
public sealed record ShaderNodeMergeResult(
    string TargetPath,
    byte[] EncodedBytes,
    IReadOnlyList<string> StockFragments,
    IReadOnlyList<string> AddedFragments,
    IReadOnlyList<string> AddedDeclarations,
    string Sha256);

/// <summary>
/// Append-only parser and multi-mod merger for Path of Exile 3.29 <c>shaders/renderer/nodes/*.ffx</c> files.
/// Preserves stock <c>DECLARATIONS</c> and <c>FRAGMENT</c> blocks verbatim, enforces mod-ID namespacing on
/// every added <c>FRAGMENT</c> name, rejects duplicate names across stock and all mods, and emits
/// UTF-16LE with BOM (<c>0xFF 0xFE</c>) + CRLF line endings.
/// </summary>
public static partial class ShaderNodeMerger
{
    /// <summary>Normalized virtual directory prefix for stock shader node files.</summary>
    public const string NodesDirectoryPrefix = "shaders/renderer/nodes/";

    [GeneratedRegex(
        @"^(?<kind>FRAGMENT|DECLARATIONS)\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*$",
        RegexOptions.CultureInvariant)]
    private static partial Regex BlockHeaderRegex();

    [GeneratedRegex(@"^\s*(?:FRAGMENT|DECLARATIONS)\b", RegexOptions.CultureInvariant)]
    private static partial Regex LeadingBlockHeaderRegex();

    [GeneratedRegex(
        @"^(?:(?:in|out|inout|uniform)\s+[A-Za-z_][A-Za-z0-9_<>]*\s+[A-Za-z_][A-Za-z0-9_]*" +
        @"(?:\s*\[[^\]]*\])?(?:\s*:\s*[A-Za-z_][A-Za-z0-9_]*)?(?:\s*=\s*[^;{}]+)?" +
        @"|[A-Za-z_][A-Za-z0-9_]*\s*:\s*[^;{}]+)$",
        RegexOptions.CultureInvariant)]
    private static partial Regex FragmentHeaderClauseRegex();

    [GeneratedRegex(@"[^A-Za-z0-9]+", RegexOptions.CultureInvariant)]
    private static partial Regex NonAlphanumericRegex();

    /// <summary>Normalizes a virtual path to lowercase forward-slash relative form with no leading slash.</summary>
    public static string NormalizeTargetPath(string virtualPath) =>
        ClientTextEncoding.NormalizeVirtualPath(virtualPath);

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="virtualPath"/> is a safe relative path
    /// under <c>shaders/renderer/nodes/</c> ending with <c>.ffx</c>.
    /// </summary>
    public static bool IsValidTargetNodePath(string? virtualPath)
    {
        if (string.IsNullOrWhiteSpace(virtualPath))
        {
            return false;
        }

        string normalized = NormalizeTargetPath(virtualPath);
        if (normalized.Contains(':') || normalized.Any(char.IsControl))
        {
            return false;
        }

        string[] segments = normalized.Split('/');
        if (segments.Any(s => s.Length == 0 || s is "." or ".."))
        {
            return false;
        }

        if (!normalized.StartsWith(NodesDirectoryPrefix, StringComparison.OrdinalIgnoreCase)
            || !normalized.EndsWith(".ffx", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string fileName = segments[^1];
        return fileName.Length > ".ffx".Length;
    }

    /// <summary>
    /// Attempts to convert a mod ID (such as <c>my-boss-mod</c>) into a valid HLSL identifier prefix
    /// (<c>my_boss_mod</c>) for <c>FRAGMENT</c> namespacing.
    /// </summary>
    public static bool TryNormalizeModIdPrefix(string? modId, out string prefix)
    {
        if (string.IsNullOrWhiteSpace(modId))
        {
            prefix = string.Empty;
            return false;
        }

        string normalized = NonAlphanumericRegex().Replace(modId.Trim(), "_").Trim('_');
        if (normalized.Length == 0)
        {
            prefix = string.Empty;
            return false;
        }

        if (char.IsAsciiDigit(normalized[0]))
        {
            normalized = "_" + normalized;
        }

        prefix = normalized;
        return true;
    }

    /// <summary>
    /// Converts a mod ID (such as <c>my-boss-mod</c>) into a valid HLSL identifier prefix
    /// (<c>my_boss_mod</c>) for <c>FRAGMENT</c> namespacing.
    /// </summary>
    public static string NormalizeModIdPrefix(string modId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modId);
        if (!TryNormalizeModIdPrefix(modId, out string prefix))
        {
            throw new ArgumentException(
                $"Mod ID '{modId}' cannot be normalized into a valid shader node prefix.",
                nameof(modId));
        }

        return prefix;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="fragmentName"/> begins with
    /// <c>&lt;NormalizedModId&gt;_</c> (case-insensitive).
    /// </summary>
    public static bool HasModIdPrefix(string fragmentName, string modId)
    {
        if (string.IsNullOrWhiteSpace(fragmentName)
            || !TryNormalizeModIdPrefix(modId, out string normalizedPrefix))
        {
            return false;
        }

        string prefix = normalizedPrefix + "_";
        return fragmentName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
               && fragmentName.Length > prefix.Length;
    }

    /// <summary>
    /// Parses all top-level <c>DECLARATIONS</c> and <c>FRAGMENT</c> blocks from an <c>.ffx</c> file or snippet.
    /// When <paramref name="strictBlocksOnly"/> is <see langword="true"/>, any non-blank/non-comment text outside
    /// a block (such as modification or deletion directives) throws <see cref="InvalidDataException"/>.
    /// </summary>
    public static IReadOnlyList<ShaderNodeBlock> ParseBlocks(
        string text,
        string sourceName = "<memory>",
        bool strictBlocksOnly = false)
    {
        ArgumentNullException.ThrowIfNull(text);
        string normalized = text.TrimStart('\uFEFF')
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
        string[] lines = normalized.Split('\n');
        var blocks = new List<ShaderNodeBlock>();

        int i = 0;
        bool inBlockComment = false;
        while (i < lines.Length)
        {
            string rawLine = lines[i];
            bool startedInBlockComment = inBlockComment;
            string trimmed = StripComments(rawLine, ref inBlockComment).Trim();
            if (trimmed.Length == 0)
            {
                i++;
                continue;
            }

            Match header = BlockHeaderRegex().Match(trimmed);
            if (!header.Success)
            {
                if (strictBlocksOnly)
                {
                    throw new InvalidDataException(
                        $"Shader node snippet '{sourceName}' line {i + 1}: only 'DECLARATIONS <Name>' " +
                        $"and 'FRAGMENT <Name>' blocks are allowed (found '{trimmed}').");
                }

                i++;
                continue;
            }

            ShaderNodeBlockKind kind = header.Groups["kind"].Value == "FRAGMENT"
                ? ShaderNodeBlockKind.Fragment
                : ShaderNodeBlockKind.Declarations;
            string name = header.Groups["name"].Value;
            int startIndex = i;
            i++;

            bool foundOpen = false;
            bool foundClose = false;
            int depth = 0;
            int endIndex = startIndex;

            while (i < lines.Length)
            {
                string bodyLine = StripComments(lines[i], ref inBlockComment);
                bool wasOpen = foundOpen;
                if (ScanBracePairs(
                        bodyLine,
                        ref foundOpen,
                        ref depth,
                        out int closeEndIdx,
                        out string? textBeforeOpen))
                {
                    if (!wasOpen && textBeforeOpen is not null)
                    {
                        ValidatePreOpenText(
                            textBeforeOpen,
                            sameLineAsOpen: true,
                            kind,
                            name,
                            sourceName,
                            i + 1,
                            strictBlocksOnly);
                    }

                    foundClose = true;
                    string trailing = bodyLine[closeEndIdx..].Trim();
                    if (trailing.Length > 0)
                    {
                        throw new InvalidDataException(
                            $"Shader node file '{sourceName}' line {i + 1}: unexpected trailing text " +
                            $"'{trailing}' after closing '}}}}' for {kind} '{name}'.");
                    }

                    if (inBlockComment)
                    {
                        throw new InvalidDataException(
                            $"Shader node file '{sourceName}' line {i + 1}: unclosed '/*' block comment " +
                            $"after closing '}}}}' for {kind} '{name}'.");
                    }

                    endIndex = i;
                    i++;
                    break;
                }

                if (!wasOpen)
                {
                    string prefixToCheck = foundOpen ? (textBeforeOpen ?? string.Empty) : bodyLine;
                    ValidatePreOpenText(
                        prefixToCheck,
                        sameLineAsOpen: foundOpen,
                        kind,
                        name,
                        sourceName,
                        i + 1,
                        strictBlocksOnly);
                }

                i++;
            }

            if (!foundOpen)
            {
                throw new InvalidDataException(
                    $"Shader node file '{sourceName}' line {startIndex + 1}: " +
                    $"{kind} '{name}' is missing opening '{{{{'.");
            }

            if (!foundClose)
            {
                throw new InvalidDataException(
                    $"Shader node file '{sourceName}' line {startIndex + 1}: " +
                    $"{kind} '{name}' is missing closing '}}}}'.");
            }

            string firstLine = rawLine;
            if (startedInBlockComment)
            {
                int closeIdx = rawLine.IndexOf("*/", StringComparison.Ordinal);
                if (closeIdx >= 0)
                {
                    firstLine = rawLine[(closeIdx + 2)..].TrimStart();
                }
            }

            string blockText = startIndex == endIndex
                ? firstLine
                : firstLine + "\n" + string.Join('\n', lines, startIndex + 1, endIndex - startIndex);
            blocks.Add(new ShaderNodeBlock(kind, name, blockText, startIndex + 1));
        }

        if (inBlockComment)
        {
            throw new InvalidDataException(
                $"Shader node file '{sourceName}': unclosed '/*' block comment at end of file.");
        }

        return blocks;
    }

    private static void ValidatePreOpenText(
        string text,
        bool sameLineAsOpen,
        ShaderNodeBlockKind kind,
        string name,
        string sourceName,
        int lineNumber,
        bool strictBlocksOnly)
    {
        if (LeadingBlockHeaderRegex().IsMatch(text))
        {
            throw new InvalidDataException(
                $"Shader node file '{sourceName}' line {lineNumber}: unexpected block header " +
                $"'{text.Trim()}' before opening '{{{{' for {kind} '{name}'.");
        }

        if (!strictBlocksOnly)
        {
            return;
        }

        string trimmed = text.Trim();
        if (trimmed.Length == 0)
        {
            return;
        }

        if (!sameLineAsOpen
            && kind == ShaderNodeBlockKind.Fragment
            && FragmentHeaderClauseRegex().IsMatch(trimmed))
        {
            return;
        }

        throw new InvalidDataException(
            $"Shader node file '{sourceName}' line {lineNumber}: unexpected text " +
            $"'{trimmed}' before opening '{{{{' for {kind} '{name}'.");
    }

    /// <summary>Extracts all <c>FRAGMENT</c> block names declared in <paramref name="ffxText"/>.</summary>
    public static IReadOnlySet<string> ExtractFragmentNames(string ffxText)
    {
        ArgumentNullException.ThrowIfNull(ffxText);
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ShaderNodeBlock block in ParseBlocks(ffxText, strictBlocksOnly: false))
        {
            if (block.Kind == ShaderNodeBlockKind.Fragment)
            {
                set.Add(block.Name);
            }
        }

        return set;
    }

    private const long MaxShaderNodeFileBytes = 32L * 1024 * 1024;
    private const int MaxStockShaderNodeFileCount = 4096;
    private const long MaxStockShaderNodeTotalBytes = 256L * 1024 * 1024;
    private static readonly Encoding StrictUtf16Le =
        new UnicodeEncoding(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Validates and decodes strict UTF-16LE BOM + CRLF <c>.ffx</c> shader node bytes.
    /// </summary>
    public static bool TryDecodeStrictUtf16LeBomCrlf(
        ReadOnlySpan<byte> bytes,
        out string text,
        out string? error)
    {
        if (bytes.IsEmpty)
        {
            text = string.Empty;
            error = "Shader node .ffx file is empty.";
            return false;
        }

        if (bytes.Length < 2 || bytes[0] != 0xFF || bytes[1] != 0xFE)
        {
            text = string.Empty;
            error = "Shader node .ffx must be UTF-16LE with BOM (0xFF 0xFE) per PoE 3.29 text encoding rules.";
            return false;
        }

        if ((bytes.Length & 1) != 0)
        {
            text = string.Empty;
            error = $"Shader node .ffx UTF-16LE file has odd byte length ({bytes.Length}).";
            return false;
        }

        try
        {
            text = StrictUtf16Le.GetString(bytes[2..]);
        }
        catch (DecoderFallbackException)
        {
            text = string.Empty;
            error = "Shader node .ffx contains invalid UTF-16LE surrogate sequence.";
            return false;
        }

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\r')
            {
                if (i + 1 >= text.Length || text[i + 1] != '\n')
                {
                    text = string.Empty;
                    error = "Shader node .ffx must use CRLF line endings (found bare CR).";
                    return false;
                }

                i++;
            }
            else if (c == '\n')
            {
                text = string.Empty;
                error = "Shader node .ffx must use CRLF line endings (found bare LF).";
                return false;
            }
        }

        error = null;
        return true;
    }

    private static byte[] ReadBoundedFileBytes(string path, long maxFileBytes, long remainingTotalBytes)
    {
        VfxFileGuards.EnsureRegularNonSymlinkFile(path, "Shader node file");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        VfxFileGuards.EnsureOpenedRegularFile(stream, path, "Shader node file");
        if (stream.CanSeek)
        {
            long length = stream.Length;
            if (length > maxFileBytes)
            {
                throw new InvalidDataException(
                    $"Shader node file '{path}' ({length} bytes) exceeds maximum allowed size of " +
                    $"{maxFileBytes} bytes.");
            }

            if (length > remainingTotalBytes)
            {
                throw new InvalidDataException(
                    $"Stock shader node scan exceeds maximum aggregate size of {MaxStockShaderNodeTotalBytes} bytes " +
                    $"at '{path}'.");
            }
        }

        long cap = Math.Min(maxFileBytes, remainingTotalBytes);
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
            if (total > maxFileBytes)
            {
                throw new InvalidDataException(
                    $"Shader node file '{path}' exceeds maximum allowed size of {maxFileBytes} bytes.");
            }

            if (total > remainingTotalBytes)
            {
                throw new InvalidDataException(
                    $"Stock shader node scan exceeds maximum aggregate size of {MaxStockShaderNodeTotalBytes} bytes " +
                    $"at '{path}'.");
            }

            ms.Write(buffer, 0, read);
        }

        return ms.ToArray();
    }

    /// <summary>
    /// Scans all <c>*.ffx</c> files under <paramref name="stockNodesDirectory"/> and returns every stock
    /// <c>FRAGMENT</c> name found (used by <see cref="FxGraphParser"/> for validating node types).
    /// </summary>
    public static IReadOnlySet<string> LoadStockFragmentNames(string stockNodesDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stockNodesDirectory);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (VfxFileGuards.IsReparsePointOrSymlink(stockNodesDirectory))
        {
            throw new InvalidDataException(
                $"Stock shader node directory '{stockNodesDirectory}' cannot be a symbolic link or reparse point.");
        }

        if (!Directory.Exists(stockNodesDirectory))
        {
            return names;
        }

        VfxFileGuards.EnsureDirectoryNotSymlink(stockNodesDirectory, "Stock shader node directory");

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            MatchCasing = MatchCasing.CaseInsensitive,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };

        var files = new List<string>();
        foreach (string file in Directory.EnumerateFiles(stockNodesDirectory, "*.ffx", options))
        {
            if (files.Count >= MaxStockShaderNodeFileCount)
            {
                throw new InvalidDataException(
                    $"Stock shader node directory '{stockNodesDirectory}' exceeds maximum allowed file count " +
                    $"of {MaxStockShaderNodeFileCount}.");
            }

            files.Add(file);
        }

        files.Sort(StringComparer.OrdinalIgnoreCase);

        long totalBytes = 0;
        foreach (string file in files)
        {
            long remaining = MaxStockShaderNodeTotalBytes - totalBytes;
            byte[] bytes = ReadBoundedFileBytes(file, MaxShaderNodeFileBytes, remaining);
            totalBytes += bytes.Length;

            if (!TryDecodeStrictUtf16LeBomCrlf(bytes, out string text, out string? decodeError))
            {
                throw new InvalidDataException($"Stock shader node file '{file}': {decodeError}");
            }

            foreach (ShaderNodeBlock block in ParseBlocks(text, file, strictBlocksOnly: false))
            {
                if (block.Kind == ShaderNodeBlockKind.Fragment)
                {
                    names.Add(block.Name);
                }
            }
        }

        return names;
    }

    /// <summary>
    /// Merges one or more mod <c>.ffx</c> snippets onto stock <c>.ffx</c> bytes in append-only mode.
    /// Rejects duplicate <c>FRAGMENT</c> or <c>DECLARATIONS</c> names across stock and all mods,
    /// forbids modifying or removing stock nodes, enforces <c>&lt;NormalizedModId&gt;_</c> prefix on every
    /// added <c>FRAGMENT</c>, and emits UTF-16LE with BOM + CRLF line endings.
    /// </summary>
    public static ShaderNodeMergeResult Merge(
        string targetPath,
        ReadOnlySpan<byte> stockFfxBytes,
        IReadOnlyList<ShaderNodeSnippet> snippets,
        string? outputMergedCacheDir = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        ArgumentNullException.ThrowIfNull(snippets);

        if (!IsValidTargetNodePath(targetPath))
        {
            throw new InvalidDataException(
                $"Invalid shaderNodes target path '{targetPath}': " +
                $"must be a safe relative path under '{NodesDirectoryPrefix}*.ffx'.");
        }

        string normalizedTarget = NormalizeTargetPath(targetPath);
        if (stockFfxBytes.IsEmpty)
        {
            throw new InvalidDataException($"Stock shader node file '{normalizedTarget}' is empty.");
        }

        string stockText = ClientTextEncoding.DecodeText(stockFfxBytes).TrimStart('\uFEFF')
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');

        IReadOnlyList<ShaderNodeBlock> stockBlocks = ParseBlocks(stockText, normalizedTarget, strictBlocksOnly: false);
        var stockFragments = new List<string>();
        var fragmentOwners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var declarationOwners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (ShaderNodeBlock block in stockBlocks)
        {
            if (block.Kind == ShaderNodeBlockKind.Fragment)
            {
                stockFragments.Add(block.Name);
                fragmentOwners.TryAdd(block.Name, $"stock:{normalizedTarget}");
            }
            else
            {
                declarationOwners.TryAdd(block.Name, $"stock:{normalizedTarget}");
            }
        }

        var orderedSnippets = snippets
            .OrderBy(s => s.ModId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => s.SourcePath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var prefixOwners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (ShaderNodeSnippet snippet in orderedSnippets)
        {
            if (string.IsNullOrWhiteSpace(snippet.ModId))
            {
                throw new InvalidDataException(
                    $"Shader node snippet '{snippet.SourcePath}' for '{normalizedTarget}' is missing a mod ID.");
            }

            string modPrefix = NormalizeModIdPrefix(snippet.ModId);
            if (prefixOwners.TryGetValue(modPrefix, out string? existingModId)
                && !existingModId.Equals(snippet.ModId, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"Shader node prefix collision in '{normalizedTarget}': " +
                    $"mods '{existingModId}' and '{snippet.ModId}' " +
                    $"both normalize to prefix '{modPrefix}_'.");
            }

            prefixOwners[modPrefix] = snippet.ModId;
        }

        var sb = new StringBuilder(stockText.Length + 512);
        sb.Append(stockText.TrimEnd('\n'));
        sb.Append('\n');

        var addedFragments = new List<string>();
        var addedDeclarations = new List<string>();

        foreach (ShaderNodeSnippet snippet in orderedSnippets)
        {
            string modPrefix = NormalizeModIdPrefix(snippet.ModId);

            IReadOnlyList<ShaderNodeBlock> blocks = ParseBlocks(
                snippet.Content,
                snippet.SourcePath,
                strictBlocksOnly: true);

            if (blocks.Count == 0)
            {
                throw new InvalidDataException(
                    $"Shader node snippet '{snippet.SourcePath}' in mod '{snippet.ModId}' " +
                    $"targeting '{normalizedTarget}' contains no DECLARATIONS or FRAGMENT blocks.");
            }

            foreach (ShaderNodeBlock block in blocks)
            {
                if (!HasModIdPrefix(block.Name, snippet.ModId))
                {
                    string expectedPrefix = modPrefix + "_";
                    string kindLabel = block.Kind.ToString().ToUpperInvariant();
                    throw new InvalidDataException(
                        $"{kindLabel} '{block.Name}' in mod '{snippet.ModId}' " +
                        $"snippet '{snippet.SourcePath}' (target '{normalizedTarget}') " +
                        $"must be namespaced with prefix '{expectedPrefix}'.");
                }

                foreach (var (otherPrefix, otherModId) in prefixOwners)
                {
                    if (!otherModId.Equals(snippet.ModId, StringComparison.OrdinalIgnoreCase)
                        && otherPrefix.Length > modPrefix.Length
                        && block.Name.StartsWith(otherPrefix + "_", StringComparison.OrdinalIgnoreCase)
                        && block.Name.Length > otherPrefix.Length + 1)
                    {
                        string kindLabel = block.Kind.ToString().ToUpperInvariant();
                        throw new InvalidDataException(
                            $"{kindLabel} '{block.Name}' in mod '{snippet.ModId}' " +
                            $"snippet '{snippet.SourcePath}' (target '{normalizedTarget}') " +
                            $"collides with mod '{otherModId}' namespace prefix '{otherPrefix}_'.");
                    }
                }

                if (block.Kind == ShaderNodeBlockKind.Fragment)
                {
                    if (fragmentOwners.TryGetValue(block.Name, out string? existingOwner))
                    {
                        bool isStock = existingOwner.StartsWith("stock:", StringComparison.Ordinal);
                        throw new InvalidDataException(
                            isStock
                                ? $"Mod '{snippet.ModId}' snippet '{snippet.SourcePath}' cannot modify or " +
                                  $"duplicate stock FRAGMENT '{block.Name}' in '{normalizedTarget}'."
                                : $"Duplicate FRAGMENT '{block.Name}' in '{normalizedTarget}': already declared " +
                                  $"by '{existingOwner}' and duplicated by mod '{snippet.ModId}' " +
                                  $"('{snippet.SourcePath}').");
                    }

                    fragmentOwners[block.Name] = $"{snippet.ModId} ({snippet.SourcePath})";
                    addedFragments.Add(block.Name);
                }
                else
                {
                    if (declarationOwners.TryGetValue(block.Name, out string? existingOwner))
                    {
                        bool isStock = existingOwner.StartsWith("stock:", StringComparison.Ordinal);
                        throw new InvalidDataException(
                            isStock
                                ? $"Mod '{snippet.ModId}' snippet '{snippet.SourcePath}' cannot modify or " +
                                  $"duplicate stock DECLARATIONS '{block.Name}' in '{normalizedTarget}'."
                                : $"Duplicate DECLARATIONS '{block.Name}' in '{normalizedTarget}': already " +
                                  $"declared by '{existingOwner}' and duplicated by mod '{snippet.ModId}' " +
                                  $"('{snippet.SourcePath}').");
                    }

                    declarationOwners[block.Name] = $"{snippet.ModId} ({snippet.SourcePath})";
                    addedDeclarations.Add(block.Name);
                }

                sb.Append('\n');
                sb.Append(block.RawText);
                sb.Append('\n');
            }
        }

        byte[] encoded = ClientTextEncoding.EncodeUtf16LeBomCrlf(sb.ToString());
        string sha256 = Convert.ToHexStringLower(SHA256.HashData(encoded));

        if (!string.IsNullOrWhiteSpace(outputMergedCacheDir))
        {
            string outPath = Path.Combine(
                outputMergedCacheDir,
                Path.Combine(normalizedTarget.Split('/')));
            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
            File.WriteAllBytes(outPath, encoded);
        }

        return new ShaderNodeMergeResult(
            normalizedTarget,
            encoded,
            stockFragments,
            addedFragments,
            addedDeclarations,
            sha256);
    }

    private static bool ScanBracePairs(
        string line,
        ref bool foundOpen,
        ref int depth,
        out int closeEndIdx,
        out string? textBeforeOpen)
    {
        closeEndIdx = -1;
        textBeforeOpen = null;
        bool inDoubleQuote = false;
        bool inSingleQuote = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (inDoubleQuote)
            {
                if (c == '\\' && i + 1 < line.Length)
                {
                    i++;
                }
                else if (c == '"')
                {
                    inDoubleQuote = false;
                }

                continue;
            }

            if (inSingleQuote)
            {
                if (c == '\\' && i + 1 < line.Length)
                {
                    i++;
                }
                else if (c == '\'')
                {
                    inSingleQuote = false;
                }

                continue;
            }

            if (c == '"')
            {
                inDoubleQuote = true;
                continue;
            }

            if (c == '\'')
            {
                inSingleQuote = true;
                continue;
            }

            if (!foundOpen)
            {
                if (i + 1 < line.Length && c == '{' && line[i + 1] == '{')
                {
                    textBeforeOpen = line[..i];
                    foundOpen = true;
                    depth = 0;
                    i++;
                }

                continue;
            }

            if (depth == 0 && i + 1 < line.Length && c == '}' && line[i + 1] == '}')
            {
                closeEndIdx = i + 2;
                return true;
            }

            if (c == '{')
            {
                depth++;
            }
            else if (c == '}' && depth > 0)
            {
                depth--;
            }
        }

        return false;
    }

    private static string StripComments(string line, ref bool inBlockComment)
    {
        var sb = new StringBuilder(line.Length);
        bool inDoubleQuote = false;
        bool inSingleQuote = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (inBlockComment)
            {
                if (i + 1 < line.Length && c == '*' && line[i + 1] == '/')
                {
                    inBlockComment = false;
                    sb.Append(' ');
                    i++;
                }

                continue;
            }

            if (inDoubleQuote)
            {
                sb.Append(c);
                if (c == '\\' && i + 1 < line.Length)
                {
                    sb.Append(line[++i]);
                }
                else if (c == '"')
                {
                    inDoubleQuote = false;
                }

                continue;
            }

            if (inSingleQuote)
            {
                sb.Append(c);
                if (c == '\\' && i + 1 < line.Length)
                {
                    sb.Append(line[++i]);
                }
                else if (c == '\'')
                {
                    inSingleQuote = false;
                }

                continue;
            }

            if (c == '"')
            {
                inDoubleQuote = true;
                sb.Append(c);
                continue;
            }

            if (c == '\'')
            {
                inSingleQuote = true;
                sb.Append(c);
                continue;
            }

            if (i + 1 < line.Length && c == '/' && line[i + 1] == '/')
            {
                break;
            }

            if (i + 1 < line.Length && c == '/' && line[i + 1] == '*')
            {
                inBlockComment = true;
                i++;
                continue;
            }

            sb.Append(c);
        }

        return sb.ToString();
    }
}
