using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using LocalExile.Client.AssetPipeline.Codecs;

namespace LocalExile.Client.AssetPipeline.Objects;

/// <summary>Base record for entries inside a PoE object file (<c>.ot</c>, <c>.otc</c>, <c>.ao</c>, <c>.aoc</c>, <c>.it</c>, <c>.itc</c>).</summary>
public abstract record ObjEntry;

/// <summary>A named brace-delimited section such as <c>Base { ... }</c>, <c>Animated { ... }</c>, or <c>GEAL { ... }</c>.</summary>
public sealed record ObjSectionEntry(string Name, IReadOnlyList<ObjEntry> Entries) : ObjEntry;

/// <summary>A <c>key = value</c> assignment.</summary>
public sealed record ObjKeyValueEntry(string Key, string Value) : ObjEntry;

/// <summary>An embedded GEAL event script assignment <c>on_* = { ... }</c>.</summary>
public sealed record ObjScriptEntry(string Key, GealScript Script) : ObjEntry;

/// <summary>A bare keyword/token entry inside a section or root.</summary>
public sealed record ObjWordEntry(string Word) : ObjEntry;

/// <summary>A preserved line or block comment (<c>// ...</c> or <c>/* ... */</c>).</summary>
public sealed record ObjCommentEntry(string Text) : ObjEntry;

/// <summary>Structured AST representation of a PoE object definition file (<c>.ot</c>/<c>.ao</c>/<c>.aoc</c>/<c>.it</c>).</summary>
public sealed record ObjFileDocument(
    int? Version,
    bool IsAbstract,
    IReadOnlyList<string> Extends,
    IReadOnlyList<ObjEntry> Entries);

/// <summary>
/// Lossless AST parser, canonical writer, validator, and inheritance resolver for PoE
/// <c>.ot</c>, <c>.otc</c>, <c>.ao</c>, <c>.aoc</c>, <c>.it</c>, and <c>.itc</c> files.
/// Always emits UTF-16LE with BOM (<c>FF FE</c>) and CRLF line endings.
/// </summary>
public sealed partial class ObjFileCodec : IAssetCodec<ObjFileDocument>
{
    /// <summary>Shared stateless singleton instance.</summary>
    public static ObjFileCodec Instance { get; } = new();

    /// <summary>Maximum allowed section/inheritance nesting depth to prevent stack overflow on hostile inputs.</summary>
    public const int MaxNestingDepth = 128;

    private enum TokenKind
    {
        Whitespace,
        Comment,
        String,
        Operator,
        Word,
    }

    private readonly record struct Token(TokenKind Kind, string Value, int Start, int End);

    [GeneratedRegex(
        @"(?<ws>\s+)|(?<comment>//[^\r\n]*|/\*[\s\S]*?\*/)|(?<str>""[^""]*""|'[^']*')|(?<op>[{}=])|(?<word>(?:(?!//|/\*)[^\s{}=""'])+)",
        RegexOptions.CultureInvariant)]
    private static partial Regex TokenRegex();

    /// <inheritdoc/>
    public ObjFileDocument Parse(ReadOnlyMemory<byte> bytes, string path)
        => ParseText(AssetTextEncoding.Decode(bytes.Span));

    /// <summary>Parses decoded text of an object file into an <see cref="ObjFileDocument"/> AST.</summary>
    public static ObjFileDocument ParseText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        string normalized = AssetTextEncoding.NormalizeToLf(text);
        var reader = new Reader(normalized, Tokenize(normalized));

        int? version = null;
        bool isAbstract = false;
        var extends = new List<string>();
        var entries = new List<ObjEntry>();

        while (!reader.IsDone)
        {
            if (reader.Kind() == TokenKind.Comment)
            {
                entries.Add(new ObjCommentEntry(reader.Value()!));
                reader.Advance();
                continue;
            }

            string? v = reader.Value();
            if (reader.Kind() == TokenKind.Word && v == "version" && reader.Kind(1) == TokenKind.Word)
            {
                string numText = reader.Value(1)!;
                if (!int.TryParse(numText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedVersion))
                {
                    throw new InvalidDataException($"Invalid object file version '{numText}'.");
                }

                version = parsedVersion;
                reader.Advance(2);
            }
            else if (reader.Kind() == TokenKind.Word && v == "abstract" && reader.NextNonCommentKind(1) != TokenKind.Operator)
            {
                isAbstract = true;
                reader.Advance();
            }
            else if (reader.Kind() == TokenKind.Word && v == "extends" && reader.NextNonCommentKind(1) != TokenKind.Operator)
            {
                string target = reader.ReadExtendsTarget(entries);
                extends.Add(target.Trim('"', '\''));
            }
            else
            {
                reader.ReadEntries(entries, depth: 0);
                if (!reader.IsDone)
                {
                    throw new InvalidDataException($"Stray '}}' near {reader.Around()}.");
                }
            }
        }

        return new ObjFileDocument(version, isAbstract, extends, entries);
    }

    /// <summary>Formats an <see cref="ObjFileDocument"/> to canonical object file text (LF newlines).</summary>
    public static string Format(ObjFileDocument model)
    {
        ArgumentNullException.ThrowIfNull(model);
        var sb = new StringBuilder();
        if (model.Version.HasValue)
        {
            sb.Append("version ").Append(model.Version.Value.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        if (model.IsAbstract)
        {
            sb.Append("abstract\n");
        }

        foreach (string parent in model.Extends)
        {
            sb.Append("extends \"").Append(parent).Append("\"\n");
        }

        if ((model.Version.HasValue || model.IsAbstract || model.Extends.Count > 0) && model.Entries.Count > 0)
        {
            sb.Append('\n');
        }

        FormatEntries(sb, model.Entries, depth: 0);
        return sb.ToString();
    }

    /// <inheritdoc/>
    public byte[] Write(ObjFileDocument model)
        => AssetTextEncoding.EncodeUtf16LeCrlf(Format(model), includeBom: true);

    /// <inheritdoc/>
    public IReadOnlyList<AssetDiagnostic> Validate(ObjFileDocument model, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        var diagnostics = new List<AssetDiagnostic>();

        if (model.Version is < 0)
        {
            diagnostics.Add(new AssetDiagnostic(
                AssetDiagnosticSeverity.Error,
                "OBJ001",
                $"Object file version must be non-negative (got {model.Version}).",
                path,
                "header.version"));
        }

        for (int i = 0; i < model.Extends.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(model.Extends[i]))
            {
                diagnostics.Add(new AssetDiagnostic(
                    AssetDiagnosticSeverity.Error,
                    "OBJ004",
                    "Extends directive has an empty parent path.",
                    path,
                    $"extends[{i}]"));
            }
        }

        ValidateEntries(model.Entries, diagnostics, path, "root", depth: 0);
        return diagnostics;
    }

    /// <summary>
    /// Resolves <c>extends</c> inheritance for <paramref name="virtualPath"/>, detecting cycles (<c>OBJ002</c>)
    /// and missing parents (<c>OBJ003</c>), and returns a merged effective <see cref="ObjFileDocument"/>.
    /// </summary>
    public static ObjFileDocument? ResolveInheritance(
        string virtualPath,
        Func<string, ObjFileDocument?> loader,
        out IReadOnlyList<AssetDiagnostic> diagnostics)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);
        ArgumentNullException.ThrowIfNull(loader);

        var diagList = new List<AssetDiagnostic>();
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visited = new Dictionary<string, ObjFileDocument?>(StringComparer.OrdinalIgnoreCase);
        ObjFileDocument? merged = ResolveRecursive(NormalizePath(virtualPath), loader, visiting, visited, diagList, depth: 0);
        diagnostics = diagList;
        return merged;
    }

    private static ObjFileDocument? ResolveRecursive(
        string path,
        Func<string, ObjFileDocument?> loader,
        HashSet<string> visiting,
        Dictionary<string, ObjFileDocument?> visited,
        List<AssetDiagnostic> diagnostics,
        int depth)
    {
        if (depth > MaxNestingDepth)
        {
            throw new InvalidDataException($"Object inheritance depth exceeds maximum of {MaxNestingDepth} at '{path}'.");
        }

        if (visited.TryGetValue(path, out ObjFileDocument? cached))
        {
            return cached;
        }

        if (!visiting.Add(path))
        {
            diagnostics.Add(new AssetDiagnostic(
                AssetDiagnosticSeverity.Error,
                "OBJ002",
                $"Cyclic object inheritance detected involving '{path}'.",
                path,
                "extends"));
            return null;
        }

        ObjFileDocument? doc = loader(path);
        if (doc is null)
        {
            visiting.Remove(path);
            diagnostics.Add(new AssetDiagnostic(
                AssetDiagnosticSeverity.Warning,
                "OBJ003",
                $"Referenced parent object '{path}' could not be loaded.",
                path,
                "extends"));
            visited[path] = null;
            return null;
        }

        var mergedEntries = new List<ObjEntry>();
        foreach (string parent in doc.Extends)
        {
            string parentPath = NormalizeParentPath(path, parent);
            ObjFileDocument? parentDoc = ResolveRecursive(parentPath, loader, visiting, visited, diagnostics, depth + 1);
            if (parentDoc is not null)
            {
                MergeEntries(mergedEntries, parentDoc.Entries, depth: 0);
            }
        }

        MergeEntries(mergedEntries, doc.Entries, depth: 0);
        visiting.Remove(path);

        var resolved = new ObjFileDocument(doc.Version, doc.IsAbstract, doc.Extends, mergedEntries);
        visited[path] = resolved;
        return resolved;
    }

    private static void MergeEntries(List<ObjEntry> target, IReadOnlyList<ObjEntry> incoming, int depth)
    {
        if (depth > MaxNestingDepth)
        {
            throw new InvalidDataException($"Object section nesting depth exceeds maximum of {MaxNestingDepth}.");
        }

        foreach (ObjEntry entry in incoming)
        {
            switch (entry)
            {
                case ObjCommentEntry:
                    break;

                case ObjSectionEntry sec:
                {
                    int idx = target.FindIndex(e => e is ObjSectionEntry existing && string.Equals(existing.Name, sec.Name, StringComparison.Ordinal));
                    if (idx >= 0 && target[idx] is ObjSectionEntry existingSection)
                    {
                        var combined = new List<ObjEntry>(existingSection.Entries);
                        MergeEntries(combined, sec.Entries, depth + 1);
                        target[idx] = new ObjSectionEntry(existingSection.Name, combined);
                    }
                    else
                    {
                        target.Add(sec);
                    }

                    break;
                }

                case ObjKeyValueEntry kv:
                {
                    int idx = target.FindIndex(e => e is ObjKeyValueEntry existing && string.Equals(existing.Key, kv.Key, StringComparison.Ordinal));
                    if (idx >= 0)
                    {
                        target[idx] = kv;
                    }
                    else
                    {
                        target.Add(kv);
                    }

                    break;
                }

                case ObjScriptEntry script:
                {
                    int idx = target.FindIndex(e => e is ObjScriptEntry existing && string.Equals(existing.Key, script.Key, StringComparison.Ordinal));
                    if (idx >= 0)
                    {
                        target[idx] = script;
                    }
                    else
                    {
                        target.Add(script);
                    }

                    break;
                }

                default:
                    target.Add(entry);
                    break;
            }
        }
    }

    private static string NormalizePath(string path) => path.Replace('\\', '/').Trim().TrimStart('/');

    private static string NormalizeParentPath(string childPath, string parent)
    {
        string p = NormalizePath(parent);
        if (!Path.HasExtension(p))
        {
            string childExt = Path.GetExtension(childPath);
            if (!string.IsNullOrEmpty(childExt))
            {
                p += childExt;
            }
        }

        return p;
    }

    private static void ValidateEntries(IReadOnlyList<ObjEntry> entries, List<AssetDiagnostic> diagnostics, string? path, string scope, int depth)
    {
        if (depth > MaxNestingDepth)
        {
            throw new InvalidDataException($"Object section nesting depth exceeds maximum of {MaxNestingDepth}.");
        }

        for (int i = 0; i < entries.Count; i++)
        {
            switch (entries[i])
            {
                case ObjSectionEntry sec:
                    if (string.IsNullOrWhiteSpace(sec.Name))
                    {
                        diagnostics.Add(new AssetDiagnostic(AssetDiagnosticSeverity.Error, "OBJ005", "Section has an empty name.", path, $"{scope}[{i}]"));
                    }
                    ValidateEntries(sec.Entries, diagnostics, path, $"{scope}.{sec.Name}", depth + 1);
                    break;

                case ObjKeyValueEntry kv:
                    if (string.IsNullOrWhiteSpace(kv.Key))
                    {
                        diagnostics.Add(new AssetDiagnostic(AssetDiagnosticSeverity.Error, "OBJ006", "Key-value entry has an empty key.", path, $"{scope}[{i}]"));
                    }
                    break;

                case ObjScriptEntry script:
                    if (string.IsNullOrWhiteSpace(script.Key))
                    {
                        diagnostics.Add(new AssetDiagnostic(AssetDiagnosticSeverity.Error, "OBJ006", "Script entry has an empty key.", path, $"{scope}[{i}]"));
                    }
                    foreach (AssetDiagnostic d in GealAstCodec.Validate(script.Script, path))
                    {
                        diagnostics.Add(d with { Location = $"{scope}.{script.Key}:{d.Location}" });
                    }
                    break;
            }
        }
    }

    private static void FormatEntries(StringBuilder sb, IReadOnlyList<ObjEntry> entries, int depth)
    {
        if (depth > MaxNestingDepth)
        {
            throw new InvalidDataException($"Object section nesting depth exceeds maximum of {MaxNestingDepth}.");
        }

        string pad = new('\t', depth);
        for (int i = 0; i < entries.Count; i++)
        {
            switch (entries[i])
            {
                case ObjCommentEntry comment:
                    sb.Append(pad).Append(comment.Text).Append('\n');
                    break;

                case ObjKeyValueEntry kv:
                    sb.Append(pad).Append(kv.Key).Append(" = ").Append(kv.Value).Append('\n');
                    break;

                case ObjWordEntry word:
                    sb.Append(pad).Append(word.Word).Append('\n');
                    break;

                case ObjScriptEntry script:
                    sb.Append(pad).Append(script.Key).Append(" =\n").Append(pad).Append("{\n");
                    sb.Append(GealAstCodec.Format(script.Script, depth + 1));
                    sb.Append(pad).Append("}\n");
                    break;

                case ObjSectionEntry sec:
                    sb.Append(pad).Append(sec.Name).Append('\n').Append(pad).Append("{\n");
                    FormatEntries(sb, sec.Entries, depth + 1);
                    sb.Append(pad).Append("}\n");
                    if (depth == 0 && i + 1 < entries.Count)
                    {
                        sb.Append('\n');
                    }
                    break;
            }
        }
    }

    private static List<Token> Tokenize(string text)
    {
        var tokens = new List<Token>();
        Regex regex = TokenRegex();
        int i = 0;
        while (i < text.Length)
        {
            Match m = regex.Match(text, i);
            if (!m.Success || m.Index != i)
            {
                int ctxStart = Math.Max(0, i - 20);
                int ctxLen = Math.Min(text.Length - ctxStart, 40);
                throw new InvalidDataException(
                    $"Unexpected character '{text[i]}' at offset {i} near '{text.Substring(ctxStart, ctxLen)}'.");
            }

            i = m.Index + m.Length;
            if (m.Groups["ws"].Success)
            {
                continue;
            }

            TokenKind kind =
                m.Groups["comment"].Success ? TokenKind.Comment :
                m.Groups["str"].Success ? TokenKind.String :
                m.Groups["op"].Success ? TokenKind.Operator :
                TokenKind.Word;
            tokens.Add(new Token(kind, m.Value, m.Index, m.Index + m.Length));
        }

        return tokens;
    }

    private sealed class Reader
    {
        private readonly string _text;
        private readonly List<Token> _tokens;
        private int _index;

        public Reader(string text, List<Token> tokens)
        {
            _text = text;
            _tokens = tokens;
        }

        public bool IsDone => _index >= _tokens.Count;

        public void Advance(int count = 1) => _index += count;

        public string? Value(int offset = 0)
        {
            int j = _index + offset;
            return j < _tokens.Count ? _tokens[j].Value : null;
        }

        public TokenKind? Kind(int offset = 0)
        {
            int j = _index + offset;
            return j < _tokens.Count ? _tokens[j].Kind : null;
        }

        public TokenKind? NextNonCommentKind(int offset = 0)
        {
            int j = NextNonCommentIndex(_index + offset);
            return j < _tokens.Count ? _tokens[j].Kind : null;
        }

        public string ReadExtendsTarget(List<ObjEntry> output)
        {
            int targetIdx = NextNonCommentIndex(_index + 1);
            if (targetIdx >= _tokens.Count || _tokens[targetIdx].Kind is not (TokenKind.String or TokenKind.Word))
            {
                throw new InvalidDataException("Expected parent path after 'extends'.");
            }

            CollectComments(_index + 1, targetIdx, output);
            string target = _tokens[targetIdx].Value;
            _index = targetIdx + 1;
            return target;
        }

        private int NextNonCommentIndex(int start)
        {
            int j = start;
            while (j < _tokens.Count && _tokens[j].Kind == TokenKind.Comment)
            {
                j++;
            }

            return j;
        }

        private int FindClosingBrace()
        {
            int depth = 0;
            for (int j = _index; j < _tokens.Count; j++)
            {
                if (_tokens[j].Kind == TokenKind.Operator)
                {
                    if (_tokens[j].Value == "{")
                    {
                        depth++;
                    }
                    else if (_tokens[j].Value == "}")
                    {
                        depth--;
                        if (depth == 0)
                        {
                            return j;
                        }
                    }
                }
            }

            throw new InvalidDataException("Unbalanced braces in object file.");
        }

        private string ReadScriptSource()
        {
            int close = FindClosingBrace();
            string src = _text[_tokens[_index].End.._tokens[close].Start];
            _index = close + 1;
            return src;
        }

        public void ReadEntries(List<ObjEntry> output, int depth)
        {
            if (depth > MaxNestingDepth)
            {
                throw new InvalidDataException($"Object section nesting depth exceeds maximum of {MaxNestingDepth}.");
            }

            while (!IsDone && !(Kind() == TokenKind.Operator && Value() == "}"))
            {
                if (Kind() == TokenKind.Comment)
                {
                    output.Add(new ObjCommentEntry(Value()!));
                    _index++;
                    continue;
                }

                TokenKind? k = Kind();
                string v = Value()!;
                if (k == TokenKind.Operator)
                {
                    throw new InvalidDataException($"Unexpected '{v}' near {Around()}.");
                }

                _index++;
                int nextIdx = NextNonCommentIndex(_index);
                if (nextIdx < _tokens.Count && _tokens[nextIdx].Kind == TokenKind.Operator && _tokens[nextIdx].Value == "=")
                {
                    CollectComments(_index, nextIdx, output);
                    _index = nextIdx + 1;
                    output.Add(ReadAssignment(v, output));
                }
                else if (nextIdx < _tokens.Count && _tokens[nextIdx].Kind == TokenKind.Operator && _tokens[nextIdx].Value == "{")
                {
                    CollectComments(_index, nextIdx, output);
                    _index = nextIdx + 1;
                    var childEntries = new List<ObjEntry>();
                    ReadEntries(childEntries, depth + 1);
                    ExpectClosingBrace(childEntries);
                    output.Add(new ObjSectionEntry(v, childEntries));
                }
                else
                {
                    output.Add(new ObjWordEntry(v));
                }
            }
        }

        private void CollectComments(int from, int to, List<ObjEntry> output)
        {
            for (int c = from; c < to; c++)
            {
                if (_tokens[c].Kind == TokenKind.Comment)
                {
                    output.Add(new ObjCommentEntry(_tokens[c].Value));
                }
            }
        }

        private void ExpectClosingBrace(List<ObjEntry> output)
        {
            while (!IsDone && Kind() == TokenKind.Comment)
            {
                output.Add(new ObjCommentEntry(Value()!));
                _index++;
            }

            if (!(Kind() == TokenKind.Operator && Value() == "}"))
            {
                throw new InvalidDataException($"Missing '}}' near {Around()}.");
            }

            _index++;
        }

        private ObjEntry ReadAssignment(string key, List<ObjEntry> output)
        {
            int nextIdx = NextNonCommentIndex(_index);
            CollectComments(_index, nextIdx, output);
            _index = nextIdx;
            TokenKind? k = Kind();
            string? v = Value();
            if (k is null || v is null)
            {
                throw new InvalidDataException($"Incomplete assignment '{key} =' at end of object file.");
            }

            if (k == TokenKind.Operator && v == "{")
            {
                string src = ReadScriptSource();
                return new ObjScriptEntry(key, GealAstCodec.Parse(src));
            }

            if (k == TokenKind.Operator)
            {
                throw new InvalidDataException($"Unexpected operator '{v}' in '{key} = {v}' near {Around()}.");
            }

            _index++;
            return new ObjKeyValueEntry(key, v);
        }

        public string Around()
        {
            int start = Math.Max(0, _index - 5);
            int end = Math.Min(_tokens.Count, _index + 5);
            var slice = new List<string>(end - start);
            for (int k = start; k < end; k++)
            {
                slice.Add(_tokens[k].Value);
            }

            return $"'{string.Join(' ', slice)}'";
        }
    }
}
