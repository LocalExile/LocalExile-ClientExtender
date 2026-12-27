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

/// <summary>One mod's <c>.ffx</c> snippet contribution targeting a stock <c>shaders/renderer/nodes/*.ffx</c> file.</summary>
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

    [GeneratedRegex(@"^(?<kind>FRAGMENT|DECLARATIONS)\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex BlockHeaderRegex();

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
        if (normalized.Contains(':') || normalized.Contains("..", StringComparison.Ordinal))
        {
            string[] segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Any(s => s is "." or "..") || normalized.Contains(':'))
            {
                return false;
            }
        }

        return normalized.StartsWith(NodesDirectoryPrefix, StringComparison.OrdinalIgnoreCase)
               && normalized.EndsWith(".ffx", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Converts a mod ID (such as <c>my-boss-mod</c>) into a valid HLSL identifier prefix
    /// (<c>my_boss_mod</c>) for <c>FRAGMENT</c> namespacing.
    /// </summary>
    public static string NormalizeModIdPrefix(string modId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modId);
        string normalized = NonAlphanumericRegex().Replace(modId.Trim(), "_").Trim('_');
        if (normalized.Length == 0)
        {
            throw new ArgumentException($"Mod ID '{modId}' cannot be normalized into a valid shader node prefix.", nameof(modId));
        }

        return normalized;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="fragmentName"/> begins with
    /// <c>&lt;NormalizedModId&gt;_</c> (case-insensitive).
    /// </summary>
    public static bool HasModIdPrefix(string fragmentName, string modId)
    {
        if (string.IsNullOrWhiteSpace(fragmentName) || string.IsNullOrWhiteSpace(modId))
        {
            return false;
        }

        string prefix = NormalizeModIdPrefix(modId) + "_";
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
                        $"Shader node snippet '{sourceName}' line {i + 1}: only 'DECLARATIONS <Name>' and 'FRAGMENT <Name>' blocks are allowed (found '{trimmed}').");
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
            int endIndex = startIndex;
            bool bodyInBlockComment = false;

            while (i < lines.Length)
            {
                string bodyLine = StripComments(lines[i], ref bodyInBlockComment);
                if (!foundOpen)
                {
                    int openIdx = bodyLine.IndexOf("{{", StringComparison.Ordinal);
                    if (openIdx >= 0)
                    {
                        foundOpen = true;
                        int closeIdx = bodyLine.IndexOf("}}", openIdx + 2, StringComparison.Ordinal);
                        if (closeIdx >= 0)
                        {
                            foundClose = true;
                            endIndex = i;
                            i++;
                            break;
                        }
                    }
                }
                else
                {
                    if (bodyLine.Contains("}}", StringComparison.Ordinal))
                    {
                        foundClose = true;
                        endIndex = i;
                        i++;
                        break;
                    }
                }

                i++;
            }

            if (!foundOpen)
            {
                throw new InvalidDataException(
                    $"Shader node file '{sourceName}' line {startIndex + 1}: {kind} '{name}' is missing opening '{{{{'.");
            }

            if (!foundClose)
            {
                throw new InvalidDataException(
                    $"Shader node file '{sourceName}' line {startIndex + 1}: {kind} '{name}' is missing closing '}}}}'.");
            }

            string blockText = string.Join('\n', lines, startIndex, endIndex - startIndex + 1);
            blocks.Add(new ShaderNodeBlock(kind, name, blockText, startIndex + 1));
        }

        return blocks;
    }

    /// <summary>Extracts all <c>FRAGMENT</c> block names declared in <paramref name="ffxText"/>.</summary>
    public static IReadOnlySet<string> ExtractFragmentNames(string ffxText)
    {
        ArgumentNullException.ThrowIfNull(ffxText);
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (ShaderNodeBlock block in ParseBlocks(ffxText, strictBlocksOnly: false))
        {
            if (block.Kind == ShaderNodeBlockKind.Fragment)
            {
                set.Add(block.Name);
            }
        }

        return set;
    }

    /// <summary>
    /// Scans all <c>*.ffx</c> files under <paramref name="stockNodesDirectory"/> and returns every stock
    /// <c>FRAGMENT</c> name found (used by <see cref="FxGraphParser"/> for validating node types).
    /// </summary>
    public static IReadOnlySet<string> LoadStockFragmentNames(string stockNodesDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stockNodesDirectory);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(stockNodesDirectory))
        {
            return names;
        }

        foreach (string file in Directory.EnumerateFiles(stockNodesDirectory, "*.ffx", SearchOption.AllDirectories)
                     .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            string text = ClientTextEncoding.DecodeText(File.ReadAllBytes(file));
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
                $"Invalid shaderNodes target path '{targetPath}': must be a safe relative path under '{NodesDirectoryPrefix}*.ffx'.");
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

        var sb = new StringBuilder(stockText.Length + 512);
        sb.Append(stockText.TrimEnd('\n'));
        sb.Append('\n');

        var addedFragments = new List<string>();
        var addedDeclarations = new List<string>();

        foreach (ShaderNodeSnippet snippet in orderedSnippets)
        {
            if (string.IsNullOrWhiteSpace(snippet.ModId))
            {
                throw new InvalidDataException(
                    $"Shader node snippet '{snippet.SourcePath}' for '{normalizedTarget}' is missing a mod ID.");
            }

            IReadOnlyList<ShaderNodeBlock> blocks = ParseBlocks(
                snippet.Content,
                snippet.SourcePath,
                strictBlocksOnly: true);

            if (blocks.Count == 0)
            {
                throw new InvalidDataException(
                    $"Shader node snippet '{snippet.SourcePath}' in mod '{snippet.ModId}' targeting '{normalizedTarget}' contains no DECLARATIONS or FRAGMENT blocks.");
            }

            foreach (ShaderNodeBlock block in blocks)
            {
                if (block.Kind == ShaderNodeBlockKind.Fragment)
                {
                    if (!HasModIdPrefix(block.Name, snippet.ModId))
                    {
                        string expectedPrefix = NormalizeModIdPrefix(snippet.ModId) + "_";
                        throw new InvalidDataException(
                            $"FRAGMENT '{block.Name}' in mod '{snippet.ModId}' snippet '{snippet.SourcePath}' (target '{normalizedTarget}') " +
                            $"must be namespaced with prefix '{expectedPrefix}'.");
                    }

                    if (fragmentOwners.TryGetValue(block.Name, out string? existingOwner))
                    {
                        bool isStock = existingOwner.StartsWith("stock:", StringComparison.Ordinal);
                        throw new InvalidDataException(
                            isStock
                                ? $"Mod '{snippet.ModId}' snippet '{snippet.SourcePath}' cannot modify or duplicate stock FRAGMENT '{block.Name}' in '{normalizedTarget}'."
                                : $"Duplicate FRAGMENT '{block.Name}' in '{normalizedTarget}': already declared by '{existingOwner}' and duplicated by mod '{snippet.ModId}' ('{snippet.SourcePath}').");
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
                                ? $"Mod '{snippet.ModId}' snippet '{snippet.SourcePath}' cannot modify or duplicate stock DECLARATIONS '{block.Name}' in '{normalizedTarget}'."
                                : $"Duplicate DECLARATIONS '{block.Name}' in '{normalizedTarget}': already declared by '{existingOwner}' and duplicated by mod '{snippet.ModId}' ('{snippet.SourcePath}').");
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

    private static string StripComments(string line, ref bool inBlockComment)
    {
        var sb = new StringBuilder(line.Length);
        for (int i = 0; i < line.Length; i++)
        {
            if (inBlockComment)
            {
                if (i + 1 < line.Length && line[i] == '*' && line[i + 1] == '/')
                {
                    inBlockComment = false;
                    i++;
                }

                continue;
            }

            if (i + 1 < line.Length && line[i] == '/' && line[i + 1] == '/')
            {
                break;
            }

            if (i + 1 < line.Length && line[i] == '/' && line[i + 1] == '*')
            {
                inBlockComment = true;
                i++;
                continue;
            }

            sb.Append(line[i]);
        }

        return sb.ToString();
    }
}
