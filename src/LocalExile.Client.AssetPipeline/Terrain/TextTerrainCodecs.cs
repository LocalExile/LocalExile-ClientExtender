using System.Globalization;
using System.Text;
using LocalExile.Client.AssetPipeline.Codecs;

namespace LocalExile.Client.AssetPipeline.Terrain;

/// <summary>A single space-delimited token in a PoE text terrain file, preserving whether it was quoted.</summary>
public readonly record struct TerrainToken(string Value, bool Quoted)
{
    /// <summary>Returns <see langword="true"/> when this unquoted token parses as an invariant floating-point number.</summary>
    public bool IsNumber => !Quoted && double.TryParse(
        Value.EndsWith('f') ? Value[..^1] : Value,
        NumberStyles.Float,
        CultureInfo.InvariantCulture,
        out _);

    /// <summary>Returns <see langword="true"/> when this unquoted token parses as an invariant 32-bit integer.</summary>
    public bool IsInt => !Quoted && int.TryParse(Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _);

    /// <summary>Parses this token as an invariant 32-bit integer.</summary>
    public int AsInt() => int.Parse(Value, NumberStyles.Integer, CultureInfo.InvariantCulture);

    /// <summary>Formats this token back to wire syntax.</summary>
    public string ToWireString() => Quoted ? $"\"{Value}\"" : Value;
}

/// <summary>Shared tokenizer and formatter helpers for PoE line-based text terrain files.</summary>
public static class TerrainTextTokenizer
{
    /// <summary>Splits decoded text into LF-normalized lines.</summary>
    public static string[] SplitLines(string text)
        => AssetTextEncoding.NormalizeToLf(text).Split('\n');

    /// <summary>Tokenizes a single line into space-separated quoted/unquoted <see cref="TerrainToken"/> values.</summary>
    public static List<TerrainToken> TokenizeLine(string line, bool throwOnUnclosedQuote = true)
    {
        var tokens = new List<TerrainToken>();
        int i = 0;
        while (i < line.Length)
        {
            char c = line[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (c == '"')
            {
                int end = line.IndexOf('"', i + 1);
                if (end < 0)
                {
                    if (throwOnUnclosedQuote)
                    {
                        throw new InvalidDataException($"Unclosed quoted string in terrain line: '{line}'.");
                    }

                    end = line.Length;
                }

                tokens.Add(new TerrainToken(line[(i + 1)..end], Quoted: true));
                i = end < line.Length ? end + 1 : line.Length;
                continue;
            }

            int start = i;
            while (i < line.Length && !char.IsWhiteSpace(line[i]) && line[i] != '"')
            {
                i++;
            }

            tokens.Add(new TerrainToken(line[start..i], Quoted: false));
        }

        return tokens;
    }

    /// <summary>Formats a list of tokens back into a single space-separated line.</summary>
    public static string FormatLine(IReadOnlyList<TerrainToken> tokens)
        => string.Join(' ', tokens.Select(static t => t.ToWireString()));
}

#region .dgr / .tgr (GraphFileCodec)

/// <summary>A header key/value entry in a <c>.dgr</c>/<c>.tgr</c> terrain graph (e.g. <c>Size: 4 4</c>).</summary>
public sealed record TerrainGraphHeaderEntry(string Key, IReadOnlyList<TerrainToken> Values);

/// <summary>A node row in a <c>.dgr</c>/<c>.tgr</c> terrain graph.</summary>
public sealed record TerrainGraphNode(
    int X,
    int Y,
    IReadOnlyList<int> EdgeTargets,
    string Tag,
    IReadOnlyList<TerrainToken> Rest);

/// <summary>An edge row in a <c>.dgr</c>/<c>.tgr</c> terrain graph.</summary>
public sealed record TerrainGraphEdge(IReadOnlyList<TerrainToken> Tokens);

/// <summary>Structured representation of a PoE <c>.dgr</c> or <c>.tgr</c> terrain graph file (preserves data tokens and structure; strips <c>//</c> comment and blank lines).</summary>
public sealed record TerrainGraphDocument(
    int? Version,
    IReadOnlyList<TerrainGraphHeaderEntry> Headers,
    IReadOnlyList<IReadOnlyList<TerrainToken>> StringLines,
    IReadOnlyList<IReadOnlyList<TerrainToken>> DefaultLines,
    IReadOnlyList<TerrainGraphNode> Nodes,
    IReadOnlyList<TerrainGraphEdge> Edges,
    IReadOnlyList<IReadOnlyList<TerrainToken>> TrailingLines);

/// <summary>
/// Structured UTF-16LE BOM + CRLF parser, writer, and validator for PoE <c>.dgr</c> and <c>.tgr</c> terrain graphs
/// (preserves all data tokens and structure; strips <c>//</c> comment and blank lines).
/// </summary>
public sealed class TerrainGraphCodec : IAssetCodec<TerrainGraphDocument>
{
    /// <summary>Shared stateless singleton instance.</summary>
    public static TerrainGraphCodec Instance { get; } = new();

    /// <inheritdoc/>
    public TerrainGraphDocument Parse(ReadOnlyMemory<byte> bytes, string path)
        => ParseText(AssetTextEncoding.Decode(bytes.Span));

    /// <summary>Parses decoded <c>.dgr</c>/<c>.tgr</c> text into a <see cref="TerrainGraphDocument"/>.</summary>
    public static TerrainGraphDocument ParseText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var nonEmptyLines = new List<List<TerrainToken>>();
        foreach (string rawLine in TerrainTextTokenizer.SplitLines(text))
        {
            string trimmed = rawLine.TrimStart();
            if (trimmed.StartsWith("//", StringComparison.Ordinal))
            {
                continue;
            }

            List<TerrainToken> tokens = TerrainTextTokenizer.TokenizeLine(rawLine);
            if (tokens.Count > 0)
            {
                nonEmptyLines.Add(tokens);
            }
        }

        int i = 0;
        int? version = null;
        if (i < nonEmptyLines.Count && !nonEmptyLines[i][0].Quoted && nonEmptyLines[i][0].Value == "version")
        {
            if (nonEmptyLines[i].Count != 2 || !nonEmptyLines[i][1].IsInt)
            {
                throw new InvalidDataException("Invalid 'version' line in terrain graph.");
            }

            version = nonEmptyLines[i][1].AsInt();
            i++;
        }

        var headers = new List<TerrainGraphHeaderEntry>();
        int declaredNodes = 0;
        int declaredEdges = 0;
        while (i < nonEmptyLines.Count
               && !nonEmptyLines[i][0].Quoted
               && nonEmptyLines[i][0].Value.EndsWith(':')
               && nonEmptyLines[i][0].Value != "Default%:")
        {
            List<TerrainToken> line = nonEmptyLines[i++];
            string key = line[0].Value[..^1];
            List<TerrainToken> vals = line.Skip(1).ToList();
            headers.Add(new TerrainGraphHeaderEntry(key, vals));
            if (key == "Nodes" && vals.Count > 0 && vals[0].IsInt)
            {
                declaredNodes = vals[0].AsInt();
            }
            else if (key == "Edges" && vals.Count > 0 && vals[0].IsInt)
            {
                declaredEdges = vals[0].AsInt();
            }
        }

        var stringLines = new List<IReadOnlyList<TerrainToken>>();
        while (i < nonEmptyLines.Count && nonEmptyLines[i].All(static t => t.Quoted))
        {
            stringLines.Add(nonEmptyLines[i++]);
        }

        var defaultLines = new List<IReadOnlyList<TerrainToken>>();
        while (i < nonEmptyLines.Count && !nonEmptyLines[i][0].Quoted && nonEmptyLines[i][0].Value.EndsWith(':'))
        {
            defaultLines.Add(nonEmptyLines[i++]);
        }

        while (i < nonEmptyLines.Count && nonEmptyLines[i].Count == 1 && nonEmptyLines[i][0].IsNumber)
        {
            defaultLines.Add(nonEmptyLines[i++]);
        }

        if (declaredNodes < 0 || declaredNodes > nonEmptyLines.Count - i)
        {
            throw new InvalidDataException($"Invalid terrain graph Nodes count {declaredNodes} (remaining lines: {nonEmptyLines.Count - i}).");
        }

        var nodes = new List<TerrainGraphNode>(declaredNodes);
        for (int n = 0; n < declaredNodes; n++)
        {
            if (i >= nonEmptyLines.Count)
            {
                throw new InvalidDataException($"Unexpected end of terrain graph: expected {declaredNodes} nodes, found {n}.");
            }

            List<TerrainToken> t = nonEmptyLines[i++];
            if (t.Count < 4 || !t[0].IsInt || !t[1].IsInt || !t[2].IsInt)
            {
                throw new InvalidDataException($"Malformed terrain graph node {n}: '{TerrainTextTokenizer.FormatLine(t)}'.");
            }

            int edgeCount = t[2].AsInt();
            if (edgeCount < 0 || edgeCount >= t.Count - 3 || !t[3 + edgeCount].Quoted)
            {
                throw new InvalidDataException($"Malformed terrain graph node {n} edge list or tag: '{TerrainTextTokenizer.FormatLine(t)}'.");
            }

            var edgeTargets = new int[edgeCount];
            for (int e = 0; e < edgeCount; e++)
            {
                if (!t[3 + e].IsInt)
                {
                    throw new InvalidDataException($"Non-integer edge index in terrain graph node {n}.");
                }

                edgeTargets[e] = t[3 + e].AsInt();
            }

            string tag = t[3 + edgeCount].Value;
            List<TerrainToken> rest = t.Skip(4 + edgeCount).ToList();
            nodes.Add(new TerrainGraphNode(t[0].AsInt(), t[1].AsInt(), edgeTargets, tag, rest));
        }

        if (declaredEdges < 0 || declaredEdges > nonEmptyLines.Count - i)
        {
            throw new InvalidDataException($"Invalid terrain graph Edges count {declaredEdges} (remaining lines: {nonEmptyLines.Count - i}).");
        }

        var edges = new List<TerrainGraphEdge>(declaredEdges);
        for (int e = 0; e < declaredEdges; e++)
        {
            if (i >= nonEmptyLines.Count)
            {
                throw new InvalidDataException($"Unexpected end of terrain graph: expected {declaredEdges} edges, found {e}.");
            }

            edges.Add(new TerrainGraphEdge(nonEmptyLines[i++]));
        }

        var trailing = new List<IReadOnlyList<TerrainToken>>();
        while (i < nonEmptyLines.Count)
        {
            trailing.Add(nonEmptyLines[i++]);
        }

        return new TerrainGraphDocument(version, headers, stringLines, defaultLines, nodes, edges, trailing);
    }

    /// <summary>Formats a <see cref="TerrainGraphDocument"/> back to canonical <c>.dgr</c>/<c>.tgr</c> text (LF newlines).</summary>
    public static string Format(TerrainGraphDocument model)
    {
        ArgumentNullException.ThrowIfNull(model);
        var sb = new StringBuilder();
        if (model.Version.HasValue)
        {
            sb.Append("version ").Append(model.Version.Value.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        foreach (TerrainGraphHeaderEntry hdr in model.Headers)
        {
            sb.Append(hdr.Key).Append(':');
            if (hdr.Values.Count > 0)
            {
                sb.Append(' ').Append(TerrainTextTokenizer.FormatLine(hdr.Values));
            }
            sb.Append('\n');
        }

        foreach (IReadOnlyList<TerrainToken> line in model.StringLines)
        {
            sb.Append(TerrainTextTokenizer.FormatLine(line)).Append('\n');
        }

        foreach (IReadOnlyList<TerrainToken> line in model.DefaultLines)
        {
            sb.Append(TerrainTextTokenizer.FormatLine(line)).Append('\n');
        }

        foreach (TerrainGraphNode node in model.Nodes)
        {
            sb.Append(node.X.ToString(CultureInfo.InvariantCulture)).Append(' ')
                .Append(node.Y.ToString(CultureInfo.InvariantCulture)).Append(' ')
                .Append(node.EdgeTargets.Count.ToString(CultureInfo.InvariantCulture));
            foreach (int target in node.EdgeTargets)
            {
                sb.Append(' ').Append(target.ToString(CultureInfo.InvariantCulture));
            }

            sb.Append(" \"").Append(node.Tag).Append('"');
            if (node.Rest.Count > 0)
            {
                sb.Append(' ').Append(TerrainTextTokenizer.FormatLine(node.Rest));
            }
            sb.Append('\n');
        }

        foreach (TerrainGraphEdge edge in model.Edges)
        {
            sb.Append(TerrainTextTokenizer.FormatLine(edge.Tokens)).Append('\n');
        }

        foreach (IReadOnlyList<TerrainToken> line in model.TrailingLines)
        {
            sb.Append(TerrainTextTokenizer.FormatLine(line)).Append('\n');
        }

        return sb.ToString();
    }

    /// <inheritdoc/>
    public byte[] Write(TerrainGraphDocument model)
        => AssetTextEncoding.EncodeUtf16LeCrlf(Format(model), includeBom: true);

    /// <inheritdoc/>
    public IReadOnlyList<AssetDiagnostic> Validate(TerrainGraphDocument model, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        var diagnostics = new List<AssetDiagnostic>();

        if (model.Version is < 0)
        {
            diagnostics.Add(new AssetDiagnostic(AssetDiagnosticSeverity.Error, "DGR005", $"Negative graph version {model.Version}.", path, "header.version"));
        }

        foreach (TerrainGraphHeaderEntry hdr in model.Headers)
        {
            if (hdr.Key == "Size" && hdr.Values.Count >= 2 && hdr.Values[0].IsInt && hdr.Values[1].IsInt)
            {
                if (hdr.Values[0].AsInt() <= 0 || hdr.Values[1].AsInt() <= 0)
                {
                    diagnostics.Add(new AssetDiagnostic(AssetDiagnosticSeverity.Error, "DGR001", "Terrain graph Size dimensions must be positive.", path, "header.Size"));
                }
            }
            else if (hdr.Key == "Nodes" && hdr.Values.Count > 0 && hdr.Values[0].IsInt && hdr.Values[0].AsInt() != model.Nodes.Count)
            {
                diagnostics.Add(new AssetDiagnostic(
                    AssetDiagnosticSeverity.Error,
                    "DGR002",
                    $"Header declares {hdr.Values[0].AsInt()} nodes, but document contains {model.Nodes.Count}.",
                    path,
                    "header.Nodes"));
            }
            else if (hdr.Key == "Edges" && hdr.Values.Count > 0 && hdr.Values[0].IsInt && hdr.Values[0].AsInt() != model.Edges.Count)
            {
                diagnostics.Add(new AssetDiagnostic(
                    AssetDiagnosticSeverity.Error,
                    "DGR003",
                    $"Header declares {hdr.Values[0].AsInt()} edges, but document contains {model.Edges.Count}.",
                    path,
                    "header.Edges"));
            }
        }

        for (int n = 0; n < model.Nodes.Count; n++)
        {
            TerrainGraphNode node = model.Nodes[n];
            foreach (int edgeIndex in node.EdgeTargets)
            {
                if (edgeIndex < 0 || edgeIndex >= model.Edges.Count)
                {
                    diagnostics.Add(new AssetDiagnostic(
                        AssetDiagnosticSeverity.Error,
                        "DGR004",
                        $"Node {n} references out-of-range edge index {edgeIndex} (edge count: {model.Edges.Count}).",
                        path,
                        $"nodes[{n}]"));
                }
            }
        }

        return diagnostics;
    }
}

#endregion

#region .arm (RoomFileCodec)

/// <summary>Base record for a single slot cell in an <c>.arm</c> room grid row.</summary>
public abstract record RoomSlotCell;

/// <summary>A tile key slot (<c>k width height ...values...</c>).</summary>
public sealed record RoomKeySlotCell(IReadOnlyList<int> Values) : RoomSlotCell
{
    public int Width => Values.Count > 0 ? Values[0] : 0;
    public int Height => Values.Count > 1 ? Values[1] : 0;
}

/// <summary>A fill tag slot (<c>f tagIndex</c>).</summary>
public sealed record RoomFillSlotCell(int TagIndex) : RoomSlotCell;

/// <summary>A simple single-letter slot (<c>n</c>, <c>s</c>, or <c>o</c>).</summary>
public sealed record RoomSimpleSlotCell(string Kind) : RoomSlotCell;

/// <summary>A single row of slot cells in an <c>.arm</c> room file.</summary>
public sealed record RoomSlotRow(IReadOnlyList<RoomSlotCell> Cells);

/// <summary>Structured representation of a PoE <c>.arm</c> room layout file (preserves data tokens and structure; strips <c>//</c> comment and blank lines).</summary>
public sealed record RoomFileDocument(
    int? Version,
    IReadOnlyList<string> Dictionary,
    IReadOnlyList<IReadOnlyList<TerrainToken>> PreGridLines,
    RoomSlotCell? RoomKey,
    IReadOnlyList<RoomSlotRow> GridRows,
    IReadOnlyList<IReadOnlyList<TerrainToken>> PostGridLines,
    IReadOnlyList<IReadOnlyList<TerrainToken>>? PostKeyPreGridLines = null)
{
    /// <summary>Expected room grid width derived from <see cref="RoomKey"/>.</summary>
    public int ExpectedWidth => RoomKey switch
    {
        RoomKeySlotCell k => k.Width,
        RoomFillSlotCell or RoomSimpleSlotCell => 1,
        _ => 0,
    };

    /// <summary>Expected room grid height derived from <see cref="RoomKey"/>.</summary>
    public int ExpectedHeight => RoomKey switch
    {
        RoomKeySlotCell k => k.Height,
        RoomFillSlotCell or RoomSimpleSlotCell => 1,
        _ => 0,
    };
}

/// <summary>
/// Structured UTF-16LE BOM + CRLF parser, writer, and validator for PoE <c>.arm</c> room files
/// (preserves all data tokens and structure; strips <c>//</c> comment and blank lines).
/// </summary>
public sealed class RoomFileCodec : IAssetCodec<RoomFileDocument>
{
    /// <summary>Shared stateless singleton instance.</summary>
    public static RoomFileCodec Instance { get; } = new();

    /// <inheritdoc/>
    public RoomFileDocument Parse(ReadOnlyMemory<byte> bytes, string path)
        => ParseText(AssetTextEncoding.Decode(bytes.Span));

    /// <summary>Parses decoded <c>.arm</c> text into a <see cref="RoomFileDocument"/>.</summary>
    public static RoomFileDocument ParseText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var lines = new List<List<TerrainToken>>();
        foreach (string rawLine in TerrainTextTokenizer.SplitLines(text))
        {
            string trimmed = rawLine.TrimStart();
            if (trimmed.StartsWith("//", StringComparison.Ordinal))
            {
                continue;
            }

            List<TerrainToken> tokens = TerrainTextTokenizer.TokenizeLine(rawLine);
            if (tokens.Count > 0)
            {
                lines.Add(tokens);
            }
        }

        int at = 0;
        int? version = null;
        if (at < lines.Count && !lines[at][0].Quoted && lines[at][0].Value == "version")
        {
            if (lines[at].Count != 2 || !lines[at][1].IsInt)
            {
                throw new InvalidDataException("Invalid 'version' line in .arm file.");
            }

            version = lines[at][1].AsInt();
            at++;
        }

        if (at >= lines.Count || lines[at].Count != 1 || !lines[at][0].IsInt)
        {
            throw new InvalidDataException("Expected string dictionary count in .arm file.");
        }

        int dictCount = lines[at][0].AsInt();
        at++;
        if (dictCount < 0 || dictCount > lines.Count - at)
        {
            throw new InvalidDataException($"Invalid .arm dictionary count {dictCount} (remaining lines: {lines.Count - at}).");
        }

        var dict = new List<string>(dictCount);
        for (int k = 0; k < dictCount; k++)
        {
            if (at >= lines.Count || lines[at].Count != 1 || !lines[at][0].Quoted)
            {
                throw new InvalidDataException($"Expected quoted dictionary string {k} of {dictCount} in .arm file.");
            }

            dict.Add(lines[at++][0].Value);
        }

        // Locate the room key line and its contiguous slot grid.
        // Prefer a 'k' tile key with a matching grid, then 's'/'f' with a matching 1x1 grid,
        // and only fall back to a gridless 'k' tile key (never a stray 's'/'f' line).
        RoomSlotCell? roomKey = null;
        int roomKeyLineIdx = -1;
        int gridStart = -1;
        List<RoomSlotRow>? gridRows = null;

        int firstGridlessKIdx = -1;
        RoomKeySlotCell? firstGridlessK = null;

        for (int pass = 0; pass < 2 && roomKey is null; pass++)
        {
            bool matchTileKeyPass = pass == 0;
            for (int k = at; k < lines.Count; k++)
            {
                if (!TryParseSingleRoomKey(lines[k], out RoomSlotCell? parsedKey) || parsedKey is null)
                {
                    continue;
                }

                bool isTileKey = parsedKey is RoomKeySlotCell;
                if (isTileKey != matchTileKeyPass)
                {
                    continue;
                }

                if (isTileKey && firstGridlessK is null)
                {
                    firstGridlessK = (RoomKeySlotCell)parsedKey;
                    firstGridlessKIdx = k;
                }

                int expectedWidth = parsedKey is RoomKeySlotCell kCell ? kCell.Width : 1;
                int expectedHeight = parsedKey is RoomKeySlotCell kCell2 ? kCell2.Height : 1;
                int keyValueCount = parsedKey is RoomKeySlotCell kCell3 ? kCell3.Values.Count : 0;

                if (expectedWidth > 0 && expectedHeight > 0)
                {
                    for (int g = k + 1; expectedHeight <= lines.Count - g; g++)
                    {
                        if (TryParseGrid(lines, g, expectedWidth, expectedHeight, keyValueCount, out List<RoomSlotRow>? candidate))
                        {
                            roomKey = parsedKey;
                            roomKeyLineIdx = k;
                            gridStart = g;
                            gridRows = candidate;
                            break;
                        }
                    }
                }

                if (roomKey is not null)
                {
                    break;
                }
            }
        }

        if (roomKey is null && firstGridlessK is not null)
        {
            roomKey = firstGridlessK;
            roomKeyLineIdx = firstGridlessKIdx;
        }

        int expectedHeightFinal = roomKey switch
        {
            RoomKeySlotCell k => k.Height,
            RoomFillSlotCell or RoomSimpleSlotCell => 1,
            _ => 0,
        };

        var preGrid = new List<IReadOnlyList<TerrainToken>>();
        var postKeyPreGrid = new List<IReadOnlyList<TerrainToken>>();
        var postGrid = new List<IReadOnlyList<TerrainToken>>();
        if (roomKeyLineIdx >= 0)
        {
            for (int k = at; k < roomKeyLineIdx; k++)
            {
                preGrid.Add(lines[k]);
            }

            if (gridStart >= 0 && gridRows is not null)
            {
                for (int k = roomKeyLineIdx + 1; k < gridStart; k++)
                {
                    postKeyPreGrid.Add(lines[k]);
                }

                for (int k = gridStart + expectedHeightFinal; k < lines.Count; k++)
                {
                    postGrid.Add(lines[k]);
                }
            }
            else
            {
                for (int k = roomKeyLineIdx + 1; k < lines.Count; k++)
                {
                    postKeyPreGrid.Add(lines[k]);
                }
            }
        }
        else
        {
            for (int k = at; k < lines.Count; k++)
            {
                preGrid.Add(lines[k]);
            }
        }

        return new RoomFileDocument(version, dict, preGrid, roomKey, gridRows ?? [], postGrid, postKeyPreGrid);
    }

    /// <summary>Formats a <see cref="RoomFileDocument"/> back to canonical <c>.arm</c> text (LF newlines).</summary>
    public static string Format(RoomFileDocument model)
    {
        ArgumentNullException.ThrowIfNull(model);
        var sb = new StringBuilder();
        if (model.Version.HasValue)
        {
            sb.Append("version ").Append(model.Version.Value.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        sb.Append(model.Dictionary.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        foreach (string entry in model.Dictionary)
        {
            sb.Append('"').Append(entry).Append("\"\n");
        }

        foreach (IReadOnlyList<TerrainToken> line in model.PreGridLines)
        {
            sb.Append(TerrainTextTokenizer.FormatLine(line)).Append('\n');
        }

        if (model.RoomKey is not null)
        {
            AppendSlotCell(sb, model.RoomKey);
            sb.Append('\n');
        }

        if (model.PostKeyPreGridLines is not null)
        {
            foreach (IReadOnlyList<TerrainToken> line in model.PostKeyPreGridLines)
            {
                sb.Append(TerrainTextTokenizer.FormatLine(line)).Append('\n');
            }
        }

        foreach (RoomSlotRow row in model.GridRows)
        {
            sb.Append(FormatSlotRow(row)).Append('\n');
        }

        foreach (IReadOnlyList<TerrainToken> line in model.PostGridLines)
        {
            sb.Append(TerrainTextTokenizer.FormatLine(line)).Append('\n');
        }

        return sb.ToString();
    }

    /// <inheritdoc/>
    public byte[] Write(RoomFileDocument model)
        => AssetTextEncoding.EncodeUtf16LeCrlf(Format(model), includeBom: true);

    /// <inheritdoc/>
    public IReadOnlyList<AssetDiagnostic> Validate(RoomFileDocument model, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        var diagnostics = new List<AssetDiagnostic>();

        if (model.Version is < 0)
        {
            diagnostics.Add(new AssetDiagnostic(AssetDiagnosticSeverity.Error, "ARM006", $"Negative .arm version {model.Version}.", path, "header.version"));
        }

        if (model.RoomKey is null || model.ExpectedWidth <= 0 || model.ExpectedHeight <= 0)
        {
            diagnostics.Add(new AssetDiagnostic(
                AssetDiagnosticSeverity.Error,
                "ARM001",
                "Room file is missing a valid room key or has non-positive grid dimensions.",
                path,
                "roomKey"));
            return diagnostics;
        }

        if (model.RoomKey is RoomKeySlotCell roomKeyCell)
        {
            ValidateTileKey(roomKeyCell, model.Dictionary.Count, diagnostics, path, "roomKey");
        }
        else if (model.RoomKey is RoomFillSlotCell roomFillCell && (roomFillCell.TagIndex < 0 || roomFillCell.TagIndex > model.Dictionary.Count))
        {
            diagnostics.Add(new AssetDiagnostic(
                AssetDiagnosticSeverity.Error,
                "ARM005",
                $"Fill slot dictionary index {roomFillCell.TagIndex} is out of range [0..{model.Dictionary.Count}].",
                path,
                "roomKey"));
        }

        if (model.GridRows.Count != model.ExpectedHeight)
        {
            diagnostics.Add(new AssetDiagnostic(
                AssetDiagnosticSeverity.Error,
                "ARM002",
                $"Room grid has {model.GridRows.Count} row(s), expected {model.ExpectedHeight} from room key.",
                path,
                "grid"));
        }

        for (int r = 0; r < model.GridRows.Count; r++)
        {
            RoomSlotRow row = model.GridRows[r];
            if (row.Cells.Count != model.ExpectedWidth)
            {
                diagnostics.Add(new AssetDiagnostic(
                    AssetDiagnosticSeverity.Error,
                    "ARM003",
                    $"Room grid row {r} has {row.Cells.Count} slot(s), expected {model.ExpectedWidth}.",
                    path,
                    $"grid[{r}]"));
            }

            for (int c = 0; c < row.Cells.Count; c++)
            {
                if (row.Cells[c] is RoomKeySlotCell kCell)
                {
                    ValidateTileKey(kCell, model.Dictionary.Count, diagnostics, path, $"grid[{r}][{c}]");
                }
                else if (row.Cells[c] is RoomFillSlotCell fCell && (fCell.TagIndex < 0 || fCell.TagIndex > model.Dictionary.Count))
                {
                    diagnostics.Add(new AssetDiagnostic(
                        AssetDiagnosticSeverity.Error,
                        "ARM005",
                        $"Fill slot dictionary index {fCell.TagIndex} is out of range [0..{model.Dictionary.Count}].",
                        path,
                        $"grid[{r}][{c}]"));
                }
            }
        }

        return diagnostics;
    }

    private static void ValidateTileKey(
        RoomKeySlotCell cell,
        int dictCount,
        List<AssetDiagnostic> diagnostics,
        string? path,
        string location)
    {
        if (cell.Values.Count < 23)
        {
            diagnostics.Add(new AssetDiagnostic(
                AssetDiagnosticSeverity.Error,
                "ARM004",
                $"Tile key 'k' has {cell.Values.Count} values; minimum is 23.",
                path,
                location));
            return;
        }

        // Indices into string dictionary (1-based, 0 = none): edges [2..5], grounds [14..17], tag [22].
        int[] dictIndexPositions = [2, 3, 4, 5, 14, 15, 16, 17, 22];
        foreach (int idxPos in dictIndexPositions)
        {
            int dictIdx = cell.Values[idxPos];
            if (dictIdx < 0 || dictIdx > dictCount)
            {
                diagnostics.Add(new AssetDiagnostic(
                    AssetDiagnosticSeverity.Error,
                    "ARM005",
                    $"Tile key field [{idxPos}] dictionary index {dictIdx} is out of range [0..{dictCount}].",
                    path,
                    location));
            }
        }
    }

    private static bool TryParseSingleRoomKey(List<TerrainToken> line, out RoomSlotCell? cell)
    {
        cell = null;
        if (line.Count == 0 || line[0].Quoted)
        {
            return false;
        }

        if (line[0].Value == "k" && line.Count > 3)
        {
            var vals = new List<int>(line.Count - 1);
            for (int i = 1; i < line.Count; i++)
            {
                if (!line[i].IsInt)
                {
                    return false;
                }

                vals.Add(line[i].AsInt());
            }

            if (vals.Count >= 23)
            {
                cell = new RoomKeySlotCell(vals);
                return true;
            }
        }
        else if (line.Count == 1 && line[0].Value == "s")
        {
            cell = new RoomSimpleSlotCell("s");
            return true;
        }
        else if (line.Count == 2 && line[0].Value == "f" && line[1].IsInt)
        {
            cell = new RoomFillSlotCell(line[1].AsInt());
            return true;
        }

        return false;
    }

    private static bool TryParseGrid(
        List<List<TerrainToken>> lines,
        int firstRow,
        int expectedWidth,
        int expectedHeight,
        int expectedKeyValues,
        out List<RoomSlotRow>? rows)
    {
        rows = null;
        var parsedRows = new List<RoomSlotRow>(expectedHeight);
        for (int r = 0; r < expectedHeight; r++)
        {
            List<TerrainToken> t = lines[firstRow + r];
            var cells = new List<RoomSlotCell>(Math.Min(expectedWidth, t.Count));
            int i = 0;
            while (i < t.Count)
            {
                if (t[i].Quoted)
                {
                    return false;
                }

                string kind = t[i].Value;
                if (kind == "k")
                {
                    i++;
                    var vals = new List<int>();
                    int limit = expectedKeyValues > 0 ? expectedKeyValues : int.MaxValue;
                    while (i < t.Count && vals.Count < limit && t[i].IsInt)
                    {
                        vals.Add(t[i].AsInt());
                        i++;
                    }

                    if (vals.Count < 23 || (expectedKeyValues > 0 && vals.Count != expectedKeyValues))
                    {
                        return false;
                    }

                    cells.Add(new RoomKeySlotCell(vals));
                }
                else if (kind == "f")
                {
                    if (i + 1 >= t.Count || !t[i + 1].IsInt)
                    {
                        return false;
                    }

                    cells.Add(new RoomFillSlotCell(t[i + 1].AsInt()));
                    i += 2;
                }
                else if (kind is "n" or "s" or "o")
                {
                    cells.Add(new RoomSimpleSlotCell(kind));
                    i++;
                }
                else
                {
                    return false;
                }
            }

            if (cells.Count != expectedWidth)
            {
                return false;
            }

            parsedRows.Add(new RoomSlotRow(cells));
        }

        rows = parsedRows;
        return true;
    }

    private static string FormatSlotRow(RoomSlotRow row)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < row.Cells.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(' ');
            }

            AppendSlotCell(sb, row.Cells[i]);
        }

        return sb.ToString();
    }

    private static void AppendSlotCell(StringBuilder sb, RoomSlotCell cell)
    {
        switch (cell)
        {
            case RoomKeySlotCell k:
                sb.Append('k');
                foreach (int v in k.Values)
                {
                    sb.Append(' ').Append(v.ToString(CultureInfo.InvariantCulture));
                }
                break;

            case RoomFillSlotCell f:
                sb.Append("f ").Append(f.TagIndex.ToString(CultureInfo.InvariantCulture));
                break;

            case RoomSimpleSlotCell s:
                sb.Append(s.Kind);
                break;
        }
    }
}

#endregion

#region .tsi (TsiFileCodec)

/// <summary>A single key-value entry in a PoE <c>.tsi</c> terrain settings file.</summary>
public sealed record TsiEntry(string Key, IReadOnlyList<TerrainToken> Values);

/// <summary>Structured representation of a PoE <c>.tsi</c> file (preserves data tokens and structure; strips <c>//</c> comment and blank lines).</summary>
public sealed record TsiFileDocument(int? Version, IReadOnlyList<TsiEntry> Entries);

/// <summary>
/// Structured UTF-16LE BOM + CRLF parser, writer, and validator for PoE <c>.tsi</c> files
/// (preserves all data tokens and structure; strips <c>//</c> comment and blank lines).
/// </summary>
public sealed class TsiFileCodec : IAssetCodec<TsiFileDocument>
{
    /// <summary>Shared stateless singleton instance.</summary>
    public static TsiFileCodec Instance { get; } = new();

    /// <inheritdoc/>
    public TsiFileDocument Parse(ReadOnlyMemory<byte> bytes, string path)
        => ParseText(AssetTextEncoding.Decode(bytes.Span));

    /// <summary>Parses decoded <c>.tsi</c> text into a <see cref="TsiFileDocument"/>.</summary>
    public static TsiFileDocument ParseText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        int? version = null;
        var entries = new List<TsiEntry>();
        bool seenFirst = false;

        foreach (string rawLine in TerrainTextTokenizer.SplitLines(text))
        {
            string trimmed = rawLine.TrimStart();
            if (trimmed.Length == 0 || trimmed.StartsWith("//", StringComparison.Ordinal))
            {
                continue;
            }

            List<TerrainToken> tokens = TerrainTextTokenizer.TokenizeLine(rawLine);
            if (tokens.Count == 0)
            {
                continue;
            }

            if (!seenFirst && !tokens[0].Quoted && tokens[0].Value == "version")
            {
                if (tokens.Count != 2 || !tokens[1].IsInt)
                {
                    throw new InvalidDataException("Invalid 'version' line in .tsi file.");
                }

                version = tokens[1].AsInt();
                seenFirst = true;
                continue;
            }

            seenFirst = true;
            if (tokens.Count < 2 || tokens[0].Quoted)
            {
                throw new InvalidDataException($"Expected 'Key value' in .tsi line: '{rawLine}'.");
            }

            entries.Add(new TsiEntry(tokens[0].Value, tokens.Skip(1).ToList()));
        }

        return new TsiFileDocument(version, entries);
    }

    /// <summary>Formats a <see cref="TsiFileDocument"/> back to canonical <c>.tsi</c> text (LF newlines).</summary>
    public static string Format(TsiFileDocument model)
    {
        ArgumentNullException.ThrowIfNull(model);
        var sb = new StringBuilder();
        if (model.Version.HasValue)
        {
            sb.Append("version ").Append(model.Version.Value.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        foreach (TsiEntry entry in model.Entries)
        {
            sb.Append(entry.Key);
            if (entry.Values.Count > 0)
            {
                sb.Append(' ').Append(TerrainTextTokenizer.FormatLine(entry.Values));
            }
            sb.Append('\n');
        }

        return sb.ToString();
    }

    /// <inheritdoc/>
    public byte[] Write(TsiFileDocument model)
        => AssetTextEncoding.EncodeUtf16LeCrlf(Format(model), includeBom: true);

    /// <inheritdoc/>
    public IReadOnlyList<AssetDiagnostic> Validate(TsiFileDocument model, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        var diagnostics = new List<AssetDiagnostic>();

        if (model.Version is < 0)
        {
            diagnostics.Add(new AssetDiagnostic(AssetDiagnosticSeverity.Error, "TSI003", $"Negative .tsi version {model.Version}.", path, "header.version"));
        }

        for (int i = 0; i < model.Entries.Count; i++)
        {
            TsiEntry entry = model.Entries[i];
            if (string.IsNullOrWhiteSpace(entry.Key))
            {
                diagnostics.Add(new AssetDiagnostic(AssetDiagnosticSeverity.Error, "TSI001", "Empty key in .tsi entry.", path, $"entries[{i}]"));
            }

            if (entry.Values.Count == 0)
            {
                diagnostics.Add(new AssetDiagnostic(AssetDiagnosticSeverity.Error, "TSI002", $"Entry '{entry.Key}' has no values.", path, $"entries[{i}]"));
            }
        }

        return diagnostics;
    }
}

#endregion

#region General Text Terrain Formats (.rs, .tst, .gft, .et, .gt, .ddt, .cht, .ecf, .dct, .clt, .tmo, .tgt)

/// <summary>A single line in a general PoE text terrain file (blank line, comment, or tokenized row).</summary>
public sealed record TerrainLine(IReadOnlyList<TerrainToken> Tokens, string? Comment = null)
{
    public bool IsBlank => Tokens.Count == 0 && Comment is null;
}

/// <summary>
/// Lossless structured representation for PoE line-based terrain text formats
/// (<c>.rs</c>, <c>.tst</c>, <c>.gft</c>, <c>.et</c>, <c>.gt</c>, <c>.ddt</c>, <c>.cht</c>,
/// <c>.ecf</c>, <c>.dct</c>, <c>.clt</c>, <c>.tmo</c>, <c>.tgt</c>).
/// </summary>
public sealed record TerrainLineDocument(
    string VirtualPath,
    int? Version,
    IReadOnlyList<TerrainLine> Lines,
    IReadOnlyList<string>? LeadingComments = null);

/// <summary>
/// Lossless parser, writer, and validator for PoE line-based text terrain files
/// (<c>.rs</c>, <c>.tst</c>, <c>.gft</c>, <c>.et</c>, <c>.gt</c>, <c>.ddt</c>, <c>.cht</c>,
/// <c>.ecf</c>, <c>.dct</c>, <c>.clt</c>, <c>.tmo</c>, <c>.tgt</c>).
/// Automatically emits UTF-16LE <b>no-BOM + CRLF</b> for <c>.tgt</c> and UTF-16LE <b>BOM + CRLF</b> for all others.
/// </summary>
public sealed class TerrainLineCodec : IAssetCodec<TerrainLineDocument>
{
    /// <summary>Shared stateless singleton instance.</summary>
    public static TerrainLineCodec Instance { get; } = new();

    /// <summary>Extensions handled by <see cref="TerrainLineCodec"/>.</summary>
    public static readonly IReadOnlySet<string> SupportedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".rs", ".tst", ".gft", ".et", ".gt", ".ddt", ".cht", ".ecf", ".dct", ".clt", ".tmo", ".tgt",
    };

    /// <inheritdoc/>
    public TerrainLineDocument Parse(ReadOnlyMemory<byte> bytes, string path)
        => ParseText(AssetTextEncoding.DecodeForPath(bytes.Span, path), path);

    /// <summary>Parses decoded text into a lossless <see cref="TerrainLineDocument"/>.</summary>
    public static TerrainLineDocument ParseText(string text, string path)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        string[] rawLines = TerrainTextTokenizer.SplitLines(text);
        int lineCount = rawLines.Length;
        // Trim a single trailing empty element produced by a final newline so Write doesn't double-newline.
        if (lineCount > 0 && rawLines[lineCount - 1].Length == 0)
        {
            lineCount--;
        }

        int? version = null;
        var leadingComments = new List<string>();
        var parsedLines = new List<TerrainLine>(lineCount);
        bool seenNonBlank = false;

        for (int i = 0; i < lineCount; i++)
        {
            string rawLine = rawLines[i];
            string trimmed = rawLine.Trim();
            if (trimmed.Length == 0)
            {
                if (seenNonBlank)
                {
                    parsedLines.Add(new TerrainLine([]));
                }
                continue;
            }

            if (trimmed.StartsWith("//", StringComparison.Ordinal))
            {
                if (!seenNonBlank)
                {
                    leadingComments.Add(trimmed);
                }
                else
                {
                    parsedLines.Add(new TerrainLine([], Comment: trimmed));
                }
                continue;
            }

            List<TerrainToken> tokens = TerrainTextTokenizer.TokenizeLine(rawLine);
            if (!seenNonBlank && tokens.Count == 2 && !tokens[0].Quoted && tokens[0].Value == "version" && tokens[1].IsInt)
            {
                version = tokens[1].AsInt();
                seenNonBlank = true;
                continue;
            }

            if (!seenNonBlank && leadingComments.Count > 0)
            {
                foreach (string c in leadingComments)
                {
                    parsedLines.Add(new TerrainLine([], Comment: c));
                }

                leadingComments.Clear();
            }

            seenNonBlank = true;
            parsedLines.Add(new TerrainLine(tokens));
        }

        if (!version.HasValue && leadingComments.Count > 0)
        {
            foreach (string c in leadingComments)
            {
                parsedLines.Add(new TerrainLine([], Comment: c));
            }

            leadingComments.Clear();
        }

        return new TerrainLineDocument(path, version, parsedLines, leadingComments.Count > 0 ? leadingComments : null);
    }

    /// <summary>Formats a <see cref="TerrainLineDocument"/> back to canonical text (LF newlines).</summary>
    public static string Format(TerrainLineDocument model)
    {
        ArgumentNullException.ThrowIfNull(model);
        var sb = new StringBuilder();
        if (model.LeadingComments is not null)
        {
            foreach (string comment in model.LeadingComments)
            {
                sb.Append(comment).Append('\n');
            }
        }

        if (model.Version.HasValue)
        {
            sb.Append("version ").Append(model.Version.Value.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        foreach (TerrainLine line in model.Lines)
        {
            if (line.Comment is not null)
            {
                sb.Append(line.Comment).Append('\n');
            }
            else if (line.Tokens.Count == 0)
            {
                sb.Append('\n');
            }
            else
            {
                sb.Append(TerrainTextTokenizer.FormatLine(line.Tokens)).Append('\n');
            }
        }

        return sb.ToString();
    }

    /// <inheritdoc/>
    public byte[] Write(TerrainLineDocument model)
    {
        ArgumentNullException.ThrowIfNull(model);
        return AssetTextEncoding.EncodeForPath(model.VirtualPath, Format(model));
    }

    /// <inheritdoc/>
    public IReadOnlyList<AssetDiagnostic> Validate(TerrainLineDocument model, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        string targetPath = path ?? model.VirtualPath;
        var diagnostics = new List<AssetDiagnostic>();

        if (model.Version is < 0)
        {
            diagnostics.Add(new AssetDiagnostic(AssetDiagnosticSeverity.Error, "TER001", $"Negative version {model.Version}.", targetPath, "header.version"));
        }

        var dataLines = model.Lines.Where(static l => l.Tokens.Count > 0).ToList();
        if (dataLines.Count == 0 && !model.Version.HasValue)
        {
            diagnostics.Add(new AssetDiagnostic(AssetDiagnosticSeverity.Warning, "TER003", "Terrain text file contains no data lines.", targetPath, "root"));
        }

        string ext = Path.GetExtension(targetPath);
        if (ext.Equals(".tgt", StringComparison.OrdinalIgnoreCase))
        {
            ValidateTgt(dataLines, diagnostics, targetPath);
        }

        return diagnostics;
    }

    private static void ValidateTgt(List<TerrainLine> dataLines, List<AssetDiagnostic> diagnostics, string targetPath)
    {
        for (int i = 0; i < dataLines.Count; i++)
        {
            IReadOnlyList<TerrainToken> tokens = dataLines[i].Tokens;
            if (!tokens[0].Quoted
                && tokens[0].Value.EndsWith("Materials", StringComparison.Ordinal)
                && tokens.Count == 2
                && tokens[1].IsInt)
            {
                int count = tokens[1].AsInt();
                if (count < 0 || count >= dataLines.Count - i)
                {
                    diagnostics.Add(new AssetDiagnostic(
                        AssetDiagnosticSeverity.Error,
                        "TER002",
                        $"'{tokens[0].Value} {count}' declares more material lines than remain in the file.",
                        targetPath,
                        $"line:{i + 1}"));
                    continue;
                }

                for (int m = 1; m <= count; m++)
                {
                    if (!dataLines[i + m].Tokens[0].Quoted)
                    {
                        diagnostics.Add(new AssetDiagnostic(
                            AssetDiagnosticSeverity.Error,
                            "TER002",
                            $"Expected quoted material path at entry {m} of '{tokens[0].Value}'.",
                            targetPath,
                            $"line:{i + m + 1}"));
                    }
                }

                i += count;
            }
        }
    }
}

#endregion
