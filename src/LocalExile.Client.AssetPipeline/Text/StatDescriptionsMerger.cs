using System.Globalization;
using System.Text;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Skills;

namespace LocalExile.Client.AssetPipeline.Text;

public static class StatDescriptionsMerger
{
    private const string Directory = "Metadata/StatDescriptions/";
    public const string FilterPath = Directory + "skillpopup_stat_filters.txt";
    private static readonly UnicodeEncoding Utf16 = new(false, true, true);

    public static IReadOnlyDictionary<string, byte[]> Merge(byte[] stock, IEnumerable<DatPatchDocument> documents,
        Func<string, string, string>? resolveStat = null)
    {
        if (!stock.AsSpan().StartsWith(Utf16.Preamble)) throw new InvalidDataException($"Expected UTF-16LE BOM in {FilterPath}.");
        string decoded;
        try
        {
            decoded = Utf16.GetString(stock, 2, stock.Length - 2);
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException($"Invalid UTF-16 in {FilterPath}: {ex.Message}", ex);
        }
        var lines = decoded.ReplaceLineEndings("\n").Split('\n').ToList();
        if (lines.Count == 1 && lines[0].Length == 0) lines.Clear();
        List<string> stockLines = [.. lines];
        var files = new SortedDictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var owners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in documents.OrderBy(d => d.ModId, StringComparer.OrdinalIgnoreCase))
        foreach (var spec in doc.StatFilterOverrides.OrderBy(s => s.SkillId, StringComparer.OrdinalIgnoreCase))
        {
            string id = Token(spec.SkillId);
            if (!owners.TryAdd(id, doc.ModId))
                throw new InvalidOperationException($"Conflicting stat filter for '{id}' in '{owners[id]}' and '{doc.ModId}'.");
            string path = $"{Directory}{Token(doc.ModId)}_{id}_stat_descriptions.txt";
            // Always inherit stock body and parent chain from the unmodified stock snapshot so mod/skill sort order never alters inheritance.
            var (_, _, body, stockParent) = FindBlock(stockLines, id);
            string effectiveParent = !string.IsNullOrWhiteSpace(spec.Parent) ? spec.Parent! : (stockParent ?? SkillStatFilterSpec.DefaultParent);
            if (!files.TryAdd(path, BuildDescriptions(spec, effectiveParent, raw => resolveStat?.Invoke(doc.ModId, raw) ?? raw, out var identifiers)))
                throw new InvalidOperationException($"Duplicate stat description path '{path}'.");
            string header = $"{id} \"{path}\"";
            foreach (string filter in spec.Filters.Concat(identifiers))
            {
                string token = Token(filter, allowGroup: true);
                if (!body.Any(line => line.Trim() == token)) body.Add("\t" + token);
            }
            int insertAt = RemoveAllEntries(lines, id);
            if (insertAt < 0)
            {
                if (lines.Count > 0 && lines[^1].Length != 0) lines.Add("");
                insertAt = lines.Count;
            }
            lines.InsertRange(insertAt, [header, "{", .. body, "}"]);
        }
        if (owners.Count > 0)
        {
            if (lines.Count > 0 && lines[^1].Length != 0) lines.Add("");
            files.Add(FilterPath, Encode(string.Join("\r\n", lines)));
        }
        return files;
    }

    // A stock "copy child parent" inherits the parent's body and parent description file. Materialize both when overriding.
    private static (int Start, int End, List<string> Body, string? StockParent) FindBlock(List<string> lines, string id, HashSet<string>? seen = null)
    {
        seen ??= new(StringComparer.OrdinalIgnoreCase);
        if (!seen.Add(id)) throw new InvalidDataException($"Cyclic filter copy at '{id}'.");
        for (int i = 0; i < lines.Count; i++)
        {
            string[] words = lines[i].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 3 && words[0] == "copy" && words[1].Equals(id, StringComparison.OrdinalIgnoreCase))
            {
                var inherited = FindBlock(lines, words[2], seen);
                return (i, i, inherited.Body, inherited.StockParent);
            }
            if (words.Length < 2 || !words[0].Equals(id, StringComparison.OrdinalIgnoreCase) || !words[1].StartsWith('"')) continue;
            if (i + 1 >= lines.Count || lines[i + 1].Trim() != "{") throw new InvalidDataException($"Malformed filter '{id}'.");
            int end = lines.FindIndex(i + 2, line => line.Trim() == "}");
            if (end < 0) throw new InvalidDataException($"Unclosed filter '{id}'.");
            string? stockParent = ExtractQuotedToken(lines[i], words[0].Length);
            return (i, end, lines.GetRange(i + 2, end - i - 2), stockParent);
        }
        return (-1, -1, [], null);
    }

    private static string? ExtractQuotedToken(string line, int afterIndex)
    {
        int first = line.IndexOf('"', afterIndex);
        if (first < 0) return null;
        int second = line.IndexOf('"', first + 1);
        return second > first + 1 ? line[(first + 1)..second] : null;
    }

    private static int RemoveAllEntries(List<string> lines, string id)
    {
        int firstRemoved = -1;
        for (int i = lines.Count - 1; i >= 0; i--)
        {
            string[] words = lines[i].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 3 && words[0] == "copy" && words[1].Equals(id, StringComparison.OrdinalIgnoreCase))
            {
                lines.RemoveAt(i);
                firstRemoved = i;
            }
            else if (words.Length >= 2 && words[0].Equals(id, StringComparison.OrdinalIgnoreCase) && words[1].StartsWith('"') &&
                i + 1 < lines.Count && lines[i + 1].Trim() == "{")
            {
                int end = lines.FindIndex(i + 2, line => line.Trim() == "}");
                if (end > i + 1)
                {
                    lines.RemoveRange(i, end - i + 1);
                    firstRemoved = i;
                }
            }
        }
        return firstRemoved;
    }

    private static byte[] BuildDescriptions(SkillStatFilterSpec spec, string parentPath, Func<string, string> resolve, out List<string> identifiers)
    {
        string parent = TextAssetPatcher.ValidateAndNormalizeSafeVirtualPath(parentPath);
        if (!parent.StartsWith(Directory, StringComparison.OrdinalIgnoreCase) ||
            !parent.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) || parent.Contains('"'))
            throw new InvalidDataException($"Invalid StatDescriptions parent '{parent}'.");
        var text = new StringBuilder($"include \"{parent}\"\r\n\r\nhas_identifiers\r\n");
        identifiers = [];
        foreach (var block in spec.Descriptions)
        {
            var stats = block.Stats.Concat(block.Description.AdditionalStats).Select(s => Token(resolve(s))).ToArray();
            if (stats.Length == 0) throw new InvalidDataException($"Empty stat block for '{spec.SkillId}'.");
            string identifier = Token(block.Identifier ?? stats[0]);
            if (identifiers.Contains(identifier)) throw new InvalidDataException($"Duplicate description identifier '{identifier}'.");
            identifiers.Add(identifier);
            text.Append("\r\ndescription ").Append(identifier).Append("\r\n\t").Append(stats.Length.ToString(CultureInfo.InvariantCulture))
                .Append(' ').AppendJoin(' ', stats).Append("\r\n");
            AppendVariants(text, DatPatchMerger.ResolveDescriptionVariants(block.Description, stats.Length), stats.Length);
            AppendLanguages(text, block.Description, stats.Length);
        }
        return Encode(text.ToString());
    }

    internal static void AppendLanguages(StringBuilder text, DeadStatDescriptionSpec spec, int count)
    {
        foreach (var (language, variants) in spec.Languages.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(language) || language.Contains('"') || language.Any(char.IsControl))
                throw new InvalidDataException("Invalid stat language name.");
            text.Append("\tlang \"").Append(language).Append("\"\r\n");
            AppendVariants(text, variants, count);
        }
    }

    internal static void AppendVariants(StringBuilder text, IReadOnlyList<DeadStatDescriptionVariant> variants, int count)
    {
        if (variants is not { Count: > 0 }) throw new InvalidDataException("A stat description requires a template or variants.");
        text.Append('\t').Append(variants.Count.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        foreach (var variant in variants)
        {
            if (variant is not { Text: not null, Handlers: not null }) throw new InvalidDataException("Invalid stat variant.");
            string condition = string.IsNullOrWhiteSpace(variant.Condition) || variant.Condition == "#"
                ? string.Join(' ', Enumerable.Repeat("#", count)) : variant.Condition.Trim();
            if (condition.IndexOfAny(['\r', '\n', '"']) >= 0 || condition.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length != count)
                throw new InvalidDataException($"Invalid condition '{condition}' for {count} stats.");
            text.Append("\t\t").Append(condition).Append(" \"").Append(variant.Text.ReplaceLineEndings("\\n").Replace("\"", "\\\"")).Append('"');
            foreach (string handler in variant.Handlers)
            {
                if (string.IsNullOrWhiteSpace(handler)) continue;
                if (handler.Any(char.IsControl)) throw new InvalidDataException("Invalid stat handler.");
                text.Append(' ').Append(handler.Trim());
            }
            text.Append("\r\n");
        }
    }

    private static byte[] Encode(string text)
    {
        try
        {
            return [.. Utf16.Preamble, .. Utf16.GetBytes(text)];
        }
        catch (EncoderFallbackException ex)
        {
            throw new InvalidDataException($"Invalid UTF-16 character in StatDescriptions text: {ex.Message}", ex);
        }
    }

    private static string Token(string value, bool allowGroup = false)
    {
        if (string.IsNullOrWhiteSpace(value) || value is "." or ".." ||
            value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.' or '+' or '%') && !(allowGroup && c == '$')))
            throw new InvalidDataException($"Invalid StatDescriptions token '{value}'.");
        return value;
    }
}
