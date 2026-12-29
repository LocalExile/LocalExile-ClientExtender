using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace LocalExile.Client.AssetPipeline.Text;

/// <summary>
/// One declarative UI font contribution merged into <c>Metadata/UI/UISettings.xml</c>:
/// an <c>&lt;InstalledFont id="..." typeface="..." value="..."/&gt;</c> binding and a
/// named <c>&lt;Font id="..." typeface="..." size="..."/&gt;</c> referenced as <c>Fonts.&lt;id&gt;</c>.
/// </summary>
public sealed record UiFontSettingsEntry(
    string ModId,
    string Id,
    string Typeface,
    string File,
    int Size = 33,
    string? Style = null,
    bool Bold = false,
    bool Italic = false,
    string? TypefaceId = null)
{
    /// <summary>
    /// Identifier written to <c>&lt;InstalledFont id="..."/&gt;</c>; defaults to <see cref="Id"/> when omitted.
    /// </summary>
    public string EffectiveTypefaceId =>
        string.IsNullOrWhiteSpace(TypefaceId) ? (Id ?? string.Empty).Trim() : TypefaceId.Trim();
}

/// <summary>Deterministic result of merging mod UI font declarations into stock <c>Metadata/UI/UISettings.xml</c>.</summary>
public sealed record UiFontSettingsMergeResult(
    byte[] EncodedBytes,
    IReadOnlyList<UiFontSettingsEntry> Entries,
    string Sha256);

/// <summary>
/// Multi-mod declarative UI font merger for Path of Exile 3.29's <c>Metadata/UI/UISettings.xml</c>.
/// Preserves the stock XML document, inserts deterministic <c>&lt;InstalledFont/&gt;</c> and
/// <c>&lt;Font/&gt;</c> entries inside the root <c>&lt;Props id="PathOfExile"&gt;</c> element, and always emits
/// UTF-16LE with BOM (<c>0xFF 0xFE</c>) + CRLF line endings.
/// </summary>
public static class UiFontSettingsPatcher
{
    /// <summary>Canonical virtual path of PoE 3.29's UI settings and font declaration file.</summary>
    public const string UiSettingsVirtualPath = "Metadata/UI/UISettings.xml";

    /// <summary>Minimum allowed UI font point size.</summary>
    public const int MinFontSize = 1;

    /// <summary>Maximum allowed UI font point size.</summary>
    public const int MaxFontSize = 512;

    /// <summary>
    /// Merges one or more mods' UI font declarations into stock <c>UISettings.xml</c> bytes, validating XML safety,
    /// sorting entries deterministically by mod id then font id, rejecting duplicate font ids, and optionally writing
    /// <c>&lt;outputMergedCacheDir&gt;/Metadata/UI/UISettings.xml</c>.
    /// </summary>
    public static UiFontSettingsMergeResult Merge(
        ReadOnlySpan<byte> stockUiSettingsBytes,
        IReadOnlyList<UiFontSettingsEntry> entries,
        string? outputMergedCacheDir = null)
    {
        ArgumentNullException.ThrowIfNull(entries);

        if (stockUiSettingsBytes.IsEmpty)
        {
            throw new InvalidDataException("Stock Metadata/UI/UISettings.xml is empty.");
        }

        string stockText = SpriteSheetMerger.DecodeAuto(stockUiSettingsBytes).TrimStart('\uFEFF');
        string lfText = stockText
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');

        XDocument stockDoc;
        try
        {
            stockDoc = XDocument.Parse(stockText);
        }
        catch (XmlException ex)
        {
            throw new InvalidDataException($"Stock Metadata/UI/UISettings.xml is not valid XML: {ex.Message}", ex);
        }

        XElement? root = stockDoc.Root;
        if (root is null ||
            !root.Name.LocalName.Equals("Props", StringComparison.Ordinal) ||
            !string.Equals((string?)root.Attribute("id"), "PathOfExile", StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                "Stock Metadata/UI/UISettings.xml must have a root <Props id=\"PathOfExile\"> element.");
        }

        List<UiFontSettingsEntry> ordered = entries
            .OrderBy(e => e.ModId ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.Id ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var seenFontIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var seenInstalledFontIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var lines = new List<string>(ordered.Count * 2);

        foreach (UiFontSettingsEntry entry in ordered)
        {
            ValidateEntry(entry);

            string modId = entry.ModId.Trim();
            string id = entry.Id.Trim();
            string typefaceId = entry.EffectiveTypefaceId;

            if (seenFontIds.TryGetValue(id, out string? priorFontMod))
            {
                throw new InvalidOperationException(
                    $"Duplicate UI font id 'Fonts.{id}' is declared by both '{priorFontMod}' and '{modId}'.");
            }

            seenFontIds[id] = modId;

            if (seenInstalledFontIds.TryGetValue(typefaceId, out string? priorInstalledMod))
            {
                throw new InvalidOperationException(
                    $"Duplicate UI InstalledFont id '{typefaceId}' is declared by both '{priorInstalledMod}' and '{modId}'.");
            }

            seenInstalledFontIds[typefaceId] = modId;

            lines.Add(BuildInstalledFontElement(entry, typefaceId));
            lines.Add(BuildFontElement(entry, id));
        }

        string rootName = root.Name.LocalName;
        string mergedText = InsertBeforeRootClose(lfText, rootName, lines);

        try
        {
            XDocument.Parse(mergedText);
        }
        catch (XmlException ex)
        {
            throw new InvalidDataException($"Merged Metadata/UI/UISettings.xml is not valid XML: {ex.Message}", ex);
        }

        (byte[] encoded, bool hasBom) = TextAssetPatcher.EncodeForPoEPath(UiSettingsVirtualPath, mergedText);
        if (!hasBom || encoded.Length < 2 || encoded[0] != 0xFF || encoded[1] != 0xFE)
        {
            throw new InvalidDataException("Merged Metadata/UI/UISettings.xml was not encoded as UTF-16LE with BOM.");
        }

        string sha256 = Convert.ToHexStringLower(SHA256.HashData(encoded));

        if (!string.IsNullOrWhiteSpace(outputMergedCacheDir))
        {
            string outPath = Path.Combine(outputMergedCacheDir, "Metadata", "UI", "UISettings.xml");
            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
            File.WriteAllBytes(outPath, encoded);
        }

        return new UiFontSettingsMergeResult(encoded, ordered, sha256);
    }

    private static string BuildInstalledFontElement(UiFontSettingsEntry entry, string typefaceId)
    {
        string style = NormalizeStyle(entry.Style);
        var sb = new StringBuilder(128);
        sb.Append("<InstalledFont id=\"").Append(EscapeXmlAttribute(typefaceId)).Append('"')
            .Append(" typeface=\"").Append(EscapeXmlAttribute(entry.Typeface)).Append('"');
        if (style.Length > 0)
        {
            sb.Append(" style=\"").Append(style).Append('"');
        }

        sb.Append(" value=\"").Append(EscapeXmlAttribute(NormalizeFilePath(entry.File))).Append("\"/>");
        return sb.ToString();
    }

    private static string BuildFontElement(UiFontSettingsEntry entry, string id)
    {
        var sb = new StringBuilder(128);
        sb.Append("<Font id=\"").Append(EscapeXmlAttribute(id)).Append('"')
            .Append(" typeface=\"").Append(EscapeXmlAttribute(entry.Typeface)).Append('"')
            .Append(" size=\"").Append(entry.Size.ToString(CultureInfo.InvariantCulture)).Append('"');
        if (entry.Bold)
        {
            sb.Append(" bold=\"true\"");
        }

        if (entry.Italic)
        {
            sb.Append(" italic=\"true\"");
        }

        sb.Append("/>");
        return sb.ToString();
    }

    private static string InsertBeforeRootClose(string lfText, string rootName, List<string> lines)
    {
        int rootOpenStart = FindRootElementOpenStart(lfText);
        int rootOpenEnd = FindTagEnd(lfText, rootOpenStart);
        int slash = rootOpenEnd - 1;
        while (slash > rootOpenStart && char.IsWhiteSpace(lfText[slash]))
        {
            slash--;
        }

        bool selfClosing = slash >= 0 && lfText[slash] == '/';
        if (lines.Count == 0)
        {
            return lfText;
        }

        if (selfClosing)
        {
            string before = lfText[..slash].TrimEnd();
            var block = new StringBuilder();
            foreach (string line in lines)
            {
                block.Append('\t').Append(line).Append('\n');
            }

            return before + ">\n" + block + "</" + rootName + ">" + lfText[(rootOpenEnd + 1)..];
        }

        string closingTag = "</" + rootName + ">";
        int rootCloseIndex = FindRootCloseTagStart(lfText, rootOpenEnd + 1, rootName);
        if (rootCloseIndex < 0)
        {
            throw new InvalidDataException(
                $"Stock Metadata/UI/UISettings.xml is missing the closing '{closingTag}' for its root element.");
        }

        int lineStart = rootCloseIndex == 0 ? 0 : lfText.LastIndexOf('\n', rootCloseIndex - 1) + 1;
        string linePrefix = lfText[lineStart..rootCloseIndex];
        if (linePrefix.Trim().Length == 0)
        {
            string indent = linePrefix + "\t";
            var block = new StringBuilder();
            foreach (string line in lines)
            {
                block.Append(indent).Append(line).Append('\n');
            }

            return lfText[..lineStart] + block + lfText[lineStart..];
        }
        else
        {
            var block = new StringBuilder();
            foreach (string line in lines)
            {
                block.Append("\n\t").Append(line);
            }

            return lfText[..rootCloseIndex] + block + "\n" + lfText[rootCloseIndex..];
        }
    }

    private static int FindRootCloseTagStart(string lfText, int startIndex, string rootName)
    {
        int depth = 1;
        int pos = startIndex;
        while (pos < lfText.Length)
        {
            int lt = lfText.IndexOf('<', pos);
            if (lt < 0)
            {
                return -1;
            }

            if (StartsWith(lfText, lt, "<!--"))
            {
                int end = lfText.IndexOf("-->", lt + 4, StringComparison.Ordinal);
                if (end < 0) return -1;
                pos = end + 3;
                continue;
            }

            if (StartsWith(lfText, lt, "<![CDATA["))
            {
                int end = lfText.IndexOf("]]>", lt + 9, StringComparison.Ordinal);
                if (end < 0) return -1;
                pos = end + 3;
                continue;
            }

            if (StartsWith(lfText, lt, "<?"))
            {
                int end = lfText.IndexOf("?>", lt + 2, StringComparison.Ordinal);
                if (end < 0) return -1;
                pos = end + 2;
                continue;
            }

            if (StartsWith(lfText, lt, "<!"))
            {
                int end = lfText.IndexOf('>', lt + 2);
                if (end < 0) return -1;
                pos = end + 1;
                continue;
            }

            int tagEnd = FindTagEnd(lfText, lt);
            if (lt + 1 < lfText.Length && lfText[lt + 1] == '/')
            {
                string closeName = lfText[(lt + 2)..tagEnd].Trim();
                if (closeName.Equals(rootName, StringComparison.Ordinal))
                {
                    depth--;
                    if (depth == 0)
                    {
                        return lt;
                    }
                }
            }
            else
            {
                int slash = tagEnd - 1;
                while (slash > lt && char.IsWhiteSpace(lfText[slash]))
                {
                    slash--;
                }

                bool selfClosing = slash > lt && lfText[slash] == '/';
                if (!selfClosing && MatchesElementName(lfText, lt + 1, rootName))
                {
                    depth++;
                }
            }

            pos = tagEnd + 1;
        }

        return -1;
    }

    private static bool MatchesElementName(string text, int pos, string name)
    {
        if (!StartsWith(text, pos, name))
        {
            return false;
        }

        int after = pos + name.Length;
        return after >= text.Length || char.IsWhiteSpace(text[after]) || text[after] is '>' or '/';
    }

    private static int FindRootElementOpenStart(string lfText)
    {
        int pos = 0;
        while (pos < lfText.Length)
        {
            while (pos < lfText.Length && char.IsWhiteSpace(lfText[pos]))
            {
                pos++;
            }

            if (pos >= lfText.Length || lfText[pos] != '<')
            {
                break;
            }

            if (StartsWith(lfText, pos, "<?"))
            {
                int end = lfText.IndexOf("?>", pos + 2, StringComparison.Ordinal);
                if (end < 0)
                {
                    break;
                }

                pos = end + 2;
                continue;
            }

            if (StartsWith(lfText, pos, "<!--"))
            {
                int end = lfText.IndexOf("-->", pos + 4, StringComparison.Ordinal);
                if (end < 0)
                {
                    break;
                }

                pos = end + 3;
                continue;
            }

            if (StartsWith(lfText, pos, "<!"))
            {
                int end = lfText.IndexOf('>', pos + 2);
                if (end < 0)
                {
                    break;
                }

                pos = end + 1;
                continue;
            }

            return pos;
        }

        throw new InvalidDataException("Stock Metadata/UI/UISettings.xml has no root element.");
    }

    private static int FindTagEnd(string lfText, int tagStart)
    {
        bool inQuote = false;
        char quoteChar = '\0';
        for (int i = tagStart + 1; i < lfText.Length; i++)
        {
            char ch = lfText[i];
            if (inQuote)
            {
                if (ch == quoteChar)
                {
                    inQuote = false;
                }

                continue;
            }

            if (ch == '"' || ch == '\'')
            {
                inQuote = true;
                quoteChar = ch;
            }
            else if (ch == '>')
            {
                return i;
            }
        }

        throw new InvalidDataException("Stock Metadata/UI/UISettings.xml has an unterminated root start tag.");
    }

    private static bool StartsWith(string text, int pos, string value) =>
        pos + value.Length <= text.Length &&
        string.CompareOrdinal(text, pos, value, 0, value.Length) == 0;

    private static void ValidateEntry(UiFontSettingsEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        if (string.IsNullOrWhiteSpace(entry.ModId))
        {
            throw new InvalidOperationException("UI font entry must specify a non-empty ModId.");
        }

        if (!IsSafeIdentifier(entry.Id))
        {
            throw new InvalidOperationException(
                $"Mod '{entry.ModId}' UI font id '{entry.Id}' must be an ASCII identifier (letters, digits, underscore; not starting with a digit).");
        }

        if (entry.TypefaceId is not null && !IsSafeIdentifier(entry.TypefaceId))
        {
            throw new InvalidOperationException(
                $"Mod '{entry.ModId}' UI font '{entry.Id}' typefaceId '{entry.TypefaceId}' must be an ASCII identifier.");
        }

        if (string.IsNullOrWhiteSpace(entry.Typeface) || ContainsForbiddenXmlAttributeChars(entry.Typeface))
        {
            throw new InvalidOperationException(
                $"Mod '{entry.ModId}' UI font '{entry.Id}' has an invalid or XML-unsafe typeface '{entry.Typeface}'.");
        }

        ValidateFilePath(entry);
        if (entry.Size < MinFontSize || entry.Size > MaxFontSize)
        {
            throw new InvalidOperationException(
                $"Mod '{entry.ModId}' UI font '{entry.Id}' size {entry.Size} is outside the allowed range {MinFontSize}..{MaxFontSize}.");
        }

        string style = NormalizeStyle(entry.Style);
        if (style.Length > 0 &&
            !style.Equals("bold", StringComparison.Ordinal) &&
            !style.Equals("italic", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Mod '{entry.ModId}' UI font '{entry.Id}' has unsupported style '{entry.Style}'; expected '', 'bold', or 'italic'.");
        }
    }

    private static void ValidateFilePath(UiFontSettingsEntry entry)
    {
        string raw = entry.File ?? string.Empty;
        if (string.IsNullOrWhiteSpace(raw) ||
            raw.Contains(':') ||
            raw.StartsWith('/') ||
            raw.StartsWith('\\') ||
            raw.Any(c => c < 0x20 || c == 0x7F))
        {
            throw new InvalidOperationException(
                $"Mod '{entry.ModId}' UI font '{entry.Id}' has unsafe file path '{entry.File}'.");
        }

        string normalized = NormalizeFilePath(raw);
        string[] segments = normalized.Split('/');
        if (segments.Length == 0 || segments.Any(s => s is "" or "." or ".."))
        {
            throw new InvalidOperationException(
                $"Mod '{entry.ModId}' UI font '{entry.Id}' has unsafe file path '{entry.File}'.");
        }

        string ext = Path.GetExtension(normalized);
        if (!ext.Equals(".ttf", StringComparison.OrdinalIgnoreCase) &&
            !ext.Equals(".otf", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Mod '{entry.ModId}' UI font '{entry.Id}' file '{entry.File}' must use the .ttf or .otf extension.");
        }
    }

    private static bool IsSafeIdentifier(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 128)
        {
            return false;
        }

        char first = value[0];
        if (!char.IsAsciiLetter(first) && first != '_')
        {
            return false;
        }

        for (int i = 1; i < value.Length; i++)
        {
            char c = value[i];
            if (!char.IsAsciiLetterOrDigit(c) && c != '_')
            {
                return false;
            }
        }

        return true;
    }

    private static bool ContainsForbiddenXmlAttributeChars(string value)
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

    private static string NormalizeStyle(string? style)
    {
        if (string.IsNullOrWhiteSpace(style))
        {
            return string.Empty;
        }

        string trimmed = style.Trim();
        if (trimmed.Equals("bold", StringComparison.OrdinalIgnoreCase))
        {
            return "bold";
        }

        if (trimmed.Equals("italic", StringComparison.OrdinalIgnoreCase))
        {
            return "italic";
        }

        return trimmed;
    }

    private static string NormalizeFilePath(string value) =>
        (value ?? string.Empty).Replace('\\', '/').Trim();

    private static string EscapeXmlAttribute(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (char c in value)
        {
            switch (c)
            {
                case '&':
                    sb.Append("&amp;");
                    break;
                case '<':
                    sb.Append("&lt;");
                    break;
                case '>':
                    sb.Append("&gt;");
                    break;
                case '"':
                    sb.Append("&quot;");
                    break;
                case '\'':
                    sb.Append("&apos;");
                    break;
                default:
                    if (c < 0x20 || c == 0x7F)
                    {
                        throw new InvalidOperationException("XML attribute value contains a forbidden control character.");
                    }

                    sb.Append(c);
                    break;
            }
        }

        return sb.ToString();
    }
}
