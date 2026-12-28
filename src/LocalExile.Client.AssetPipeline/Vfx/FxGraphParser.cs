using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Client.AssetPipeline.Vfx;

/// <summary>Typed parameter entry inside an <c>.fxgraph</c> node.</summary>
public sealed record FxGraphParameter(
    JsonElement Value,
    JsonElement? Layout = null,
    IReadOnlyDictionary<string, JsonElement>? ExtraFields = null);

/// <summary>Typed node entry inside an <c>.fxgraph</c> document.</summary>
public sealed record FxGraphNode(
    string Type,
    int Index = 0,
    string? Stage = null,
    IReadOnlyList<double>? UiPosition = null,
    IReadOnlyList<FxGraphParameter>? Parameters = null,
    IReadOnlyDictionary<string, JsonElement>? ExtraFields = null);

/// <summary>Typed source or destination socket endpoint inside an <c>.fxgraph</c> link.</summary>
public sealed record FxGraphEndpoint(
    string Type,
    int Index = 0,
    string? Stage = null,
    string? Variable = null,
    string? Swizzle = null,
    int? Socket = null,
    IReadOnlyDictionary<string, JsonElement>? ExtraFields = null);

/// <summary>Typed connection between two <c>.fxgraph</c> node endpoints.</summary>
public sealed record FxGraphLink(
    FxGraphEndpoint Src,
    FxGraphEndpoint Dst,
    IReadOnlyDictionary<string, JsonElement>? ExtraFields = null);

/// <summary>Typed representation of a Path of Exile 3.29 <c>.fxgraph</c> shader graph.</summary>
public sealed record FxGraphDocument(
    int Version,
    IReadOnlyList<string> ShaderGroup,
    IReadOnlyList<FxGraphNode> Nodes,
    IReadOnlyList<FxGraphLink> Links,
    IReadOnlyDictionary<string, JsonElement>? CustomParameters = null,
    IReadOnlyDictionary<string, JsonElement>? ExtraRootFields = null);

/// <summary>
/// Validation options for <see cref="FxGraphParser.Validate"/> and <see cref="FxGraphParser.ValidateDocument"/>.
/// </summary>
public sealed record FxGraphValidationOptions(
    IReadOnlySet<string>? KnownNodeTypes = null,
    Func<string, bool>? MaterialExists = null,
    Func<string, bool>? TextureExists = null,
    bool RequireStrictEncoding = true);

/// <summary>Validation result for a Path of Exile 3.29 <c>.fxgraph</c> asset.</summary>
public sealed record FxGraphValidationResult(
    bool IsValid,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> ReferencedMaterials,
    IReadOnlyList<string> ReferencedTextures,
    IReadOnlyList<string> UsedNodeTypes);

/// <summary>
/// Typed parser, validator, and UTF-16LE BOM+CRLF writer for Path of Exile 3.29 <c>.fxgraph</c> shader graphs.
/// Preserves unknown fields for lossless round-tripping of stock and mod-authored graphs.
/// </summary>
public static class FxGraphParser
{
    private static readonly Encoding StrictUtf16Le =
        new UnicodeEncoding(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true);

    private static readonly JsonDocumentOptions ReadOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Indented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// Built-in graph intrinsic node types that exist in PoE's graph runtime outside
    /// <c>shaders/renderer/nodes/*.ffx</c> <c>FRAGMENT</c> definitions.
    /// </summary>
    public static readonly IReadOnlySet<string> BuiltInIntrinsicNodeTypes =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "InputAlbedoColor",
            "AlbedoColor",
            "InputNormal",
            "Normal",
            "InputOpacity",
            "Opacity",
            "InputEmissive",
            "Emissive",
            "InputRoughness",
            "Roughness",
            "InputMetallic",
            "Metallic",
            "InputPosition",
            "Position",
            "InputUv",
            "ConstantFloat",
            "ConstantFloat2",
            "ConstantFloat3",
            "ConstantFloat4",
            "ConstantInt",
            "ConstantBool",
            "Texture2D",
            "Sampler",
            "CustomParameter",
        };

    /// <summary>Parses a <c>.fxgraph</c> asset from raw bytes.</summary>
    public static FxGraphDocument Parse(ReadOnlySpan<byte> bytes, bool requireStrictEncoding = true)
    {
        if (bytes.IsEmpty)
        {
            throw new InvalidDataException(".fxgraph file is empty.");
        }

        bool hasUtf16Bom = bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE;
        if (requireStrictEncoding && !hasUtf16Bom)
        {
            throw new InvalidDataException(
                ".fxgraph must be UTF-16LE with BOM (0xFF 0xFE) per PoE 3.29 text encoding rules.");
        }

        if (hasUtf16Bom && (bytes.Length & 1) != 0)
        {
            throw new InvalidDataException($".fxgraph UTF-16LE file has odd byte length ({bytes.Length}).");
        }

        string text = DecodeFxGraphBytes(bytes, hasUtf16Bom, requireStrictEncoding);
        return ParseText(text);
    }

    private static string DecodeFxGraphBytes(ReadOnlySpan<byte> bytes, bool hasUtf16Bom, bool requireStrictEncoding)
    {
        if (hasUtf16Bom && requireStrictEncoding)
        {
            try
            {
                return StrictUtf16Le.GetString(bytes[2..]);
            }
            catch (DecoderFallbackException ex)
            {
                throw new InvalidDataException(".fxgraph contains invalid UTF-16LE surrogate sequence.", ex);
            }
        }

        return ClientTextEncoding.DecodeText(bytes);
    }

    private static void RejectDuplicatePropertyNames(JsonElement element, string path)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (JsonProperty prop in element.EnumerateObject())
                {
                    string propName;
                    try
                    {
                        propName = prop.Name;
                    }
                    catch (InvalidOperationException ex)
                    {
                        throw new InvalidDataException($"Invalid JSON property name in {path}: {ex.Message}", ex);
                    }

                    if (!seen.Add(propName))
                    {
                        throw new InvalidDataException(
                            $"Duplicate JSON property '{propName}' in {path}.");
                    }

                    RejectDuplicatePropertyNames(prop.Value, $"{path}.{propName}");
                }

                break;
            }
            case JsonValueKind.Array:
            {
                int idx = 0;
                foreach (JsonElement item in element.EnumerateArray())
                {
                    RejectDuplicatePropertyNames(item, $"{path}[{idx}]");
                    idx++;
                }

                break;
            }
            case JsonValueKind.String:
            {
                try
                {
                    _ = element.GetString();
                }
                catch (InvalidOperationException ex)
                {
                    throw new InvalidDataException($"Invalid JSON string value in {path}: {ex.Message}", ex);
                }

                break;
            }
        }
    }

    /// <summary>Parses a <c>.fxgraph</c> JSON document from decoded text.</summary>
    public static FxGraphDocument ParseText(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new InvalidDataException(".fxgraph document is empty.");
        }

        using JsonDocument doc = JsonDocument.Parse(json.TrimStart('\uFEFF'), ReadOptions);
        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException(".fxgraph root must be a JSON object.");
        }

        RejectDuplicatePropertyNames(root, ".fxgraph");

        int version = ReadIntProperty(root, "version", 0, ".fxgraph");

        var shaderGroup = new List<string>();
        if (root.TryGetProperty("shader_group", out JsonElement sgEl))
        {
            if (sgEl.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException(".fxgraph 'shader_group' must be an array.");
            }

            foreach (JsonElement item in sgEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                {
                    throw new InvalidDataException(
                        $".fxgraph 'shader_group' entries must be strings (got {item.ValueKind}).");
                }

                shaderGroup.Add(item.GetString() ?? string.Empty);
            }
        }

        var nodes = new List<FxGraphNode>();
        if (root.TryGetProperty("nodes", out JsonElement nodesEl))
        {
            if (nodesEl.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException(".fxgraph 'nodes' must be an array.");
            }

            foreach (JsonElement nodeEl in nodesEl.EnumerateArray())
            {
                nodes.Add(ParseNode(nodeEl, nodes.Count));
            }
        }

        var links = new List<FxGraphLink>();
        if (root.TryGetProperty("links", out JsonElement linksEl))
        {
            if (linksEl.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException(".fxgraph 'links' must be an array.");
            }

            foreach (JsonElement linkEl in linksEl.EnumerateArray())
            {
                links.Add(ParseLink(linkEl, links.Count));
            }
        }

        Dictionary<string, JsonElement>? customParameters = null;
        if (root.TryGetProperty("custom_parameter", out JsonElement cpEl))
        {
            if (cpEl.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException(".fxgraph 'custom_parameter' must be a JSON object.");
            }

            customParameters = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (JsonProperty prop in cpEl.EnumerateObject())
            {
                customParameters[prop.Name] = prop.Value.Clone();
            }
        }

        Dictionary<string, JsonElement>? extras = null;
        foreach (JsonProperty prop in root.EnumerateObject())
        {
            if (prop.Name is "version" or "shader_group" or "nodes" or "links" or "custom_parameter")
            {
                continue;
            }

            extras ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            extras[prop.Name] = prop.Value.Clone();
        }

        return new FxGraphDocument(version, shaderGroup, nodes, links, customParameters, extras);
    }

    /// <summary>Serializes a <see cref="FxGraphDocument"/> as UTF-16LE with BOM + CRLF bytes.</summary>
    public static byte[] Write(FxGraphDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", doc.Version);

            writer.WritePropertyName("shader_group");
            writer.WriteStartArray();
            foreach (string group in doc.ShaderGroup)
            {
                writer.WriteStringValue(group);
            }

            writer.WriteEndArray();

            writer.WritePropertyName("nodes");
            writer.WriteStartArray();
            foreach (FxGraphNode node in doc.Nodes)
            {
                WriteNode(writer, node);
            }

            writer.WriteEndArray();

            writer.WritePropertyName("links");
            writer.WriteStartArray();
            foreach (FxGraphLink link in doc.Links)
            {
                WriteLink(writer, link);
            }

            writer.WriteEndArray();

            if (doc.CustomParameters is not null)
            {
                writer.WritePropertyName("custom_parameter");
                writer.WriteStartObject();
                foreach (var (key, value) in doc.CustomParameters)
                {
                    writer.WritePropertyName(key);
                    value.WriteTo(writer);
                }

                writer.WriteEndObject();
            }

            if (doc.ExtraRootFields is not null)
            {
                foreach (var (key, value) in doc.ExtraRootFields)
                {
                    if (key is "version" or "shader_group" or "nodes" or "links" or "custom_parameter")
                    {
                        throw new InvalidDataException(
                            $".fxgraph ExtraRootFields cannot overwrite reserved root property '{key}'.");
                    }

                    writer.WritePropertyName(key);
                    value.WriteTo(writer);
                }
            }

            writer.WriteEndObject();
        }

        string json = Encoding.UTF8.GetString(stream.ToArray());
        return ClientTextEncoding.EncodeUtf16LeBomCrlf(json);
    }

    /// <summary>Validates raw <c>.fxgraph</c> bytes.</summary>
    public static FxGraphValidationResult Validate(ReadOnlySpan<byte> bytes, FxGraphValidationOptions? options = null)
    {
        options ??= new FxGraphValidationOptions();
        var errors = new List<string>();
        var warnings = new List<string>();

        if (bytes.IsEmpty)
        {
            return new FxGraphValidationResult(false, [".fxgraph file is empty."], [], [], [], []);
        }

        bool hasUtf16Bom = bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE;
        if (!hasUtf16Bom)
        {
            if (options.RequireStrictEncoding)
            {
                errors.Add(".fxgraph must be UTF-16LE with BOM (0xFF 0xFE) per PoE 3.29 text encoding rules.");
            }
            else
            {
                warnings.Add(
                    ".fxgraph does not have a UTF-16LE BOM (0xFF 0xFE); PoE 3.29 stock graphs use UTF-16LE BOM.");
            }
        }
        else if ((bytes.Length & 1) != 0)
        {
            return new FxGraphValidationResult(
                false,
                [$".fxgraph UTF-16LE file has odd byte length ({bytes.Length})."],
                warnings,
                [],
                [],
                []);
        }

        FxGraphDocument doc;
        try
        {
            doc = ParseText(DecodeFxGraphBytes(bytes, hasUtf16Bom, options.RequireStrictEncoding));
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or FormatException
            or OverflowException or InvalidOperationException)
        {
            errors.Add($"Invalid .fxgraph JSON: {ex.Message}");
            return new FxGraphValidationResult(false, errors, warnings, [], [], []);
        }

        FxGraphValidationResult inner = ValidateDocument(doc, options);
        errors.AddRange(inner.Errors);
        warnings.AddRange(inner.Warnings);
        return inner with { IsValid = errors.Count == 0, Errors = errors, Warnings = warnings };
    }

    /// <summary>
    /// Validates a parsed <see cref="FxGraphDocument"/>: version, shader groups, node types (when
    /// <see cref="FxGraphValidationOptions.KnownNodeTypes"/> is supplied), broken links (missing node IDs
    /// or negative socket indices), and referenced <c>.mat</c> / <c>.dds</c> / <c>.png</c> paths.
    /// </summary>
    public static FxGraphValidationResult ValidateDocument(
        FxGraphDocument doc,
        FxGraphValidationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(doc);
        options ??= new FxGraphValidationOptions();

        var errors = new List<string>();
        var warnings = new List<string>();
        var materials = new List<string>();
        var textures = new List<string>();
        var usedNodeTypes = new List<string>();

        if (doc.Version <= 0)
        {
            errors.Add($".fxgraph 'version' must be a positive integer (got {doc.Version}).");
        }

        if (doc.ShaderGroup.Count == 0)
        {
            errors.Add(".fxgraph must declare at least one entry in 'shader_group'.");
        }
        else
        {
            for (int i = 0; i < doc.ShaderGroup.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(doc.ShaderGroup[i]))
                {
                    errors.Add($".fxgraph shader_group[{i}] must be a non-empty string.");
                }
            }
        }

        if (doc.Nodes.Count == 0)
        {
            warnings.Add(".fxgraph declares zero nodes.");
        }

        var nodeKeys = new HashSet<NodeKey>(NodeKeyComparer.Instance);
        var nodeTypeIndexKeys = new HashSet<NodeKey>(NodeKeyComparer.Instance);
        var seenTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < doc.Nodes.Count; i++)
        {
            FxGraphNode node = doc.Nodes[i];
            if (string.IsNullOrWhiteSpace(node.Type))
            {
                errors.Add($".fxgraph nodes[{i}] is missing required 'type'.");
                continue;
            }

            if (node.Index < 0)
            {
                errors.Add($".fxgraph nodes[{i}] ('{node.Type}') has negative index {node.Index}.");
            }

            if (node.UiPosition is not null)
            {
                for (int c = 0; c < node.UiPosition.Count; c++)
                {
                    if (!double.IsFinite(node.UiPosition[c]))
                    {
                        errors.Add(
                            $".fxgraph nodes[{i}] ('{node.Type}') ui_position[{c}] must be a finite number.");
                    }
                }
            }

            NodeKey exactKey = BuildNodeKey(node.Type, node.Index, node.Stage);
            NodeKey baseKey = BuildNodeKey(node.Type, node.Index, null);
            if (!nodeKeys.Add(exactKey))
            {
                errors.Add($".fxgraph contains duplicate node '{node.Type}' index {node.Index}" +
                           (node.Stage is null ? "." : $" stage '{node.Stage}'."));
            }

            nodeTypeIndexKeys.Add(baseKey);

            if (seenTypes.Add(node.Type))
            {
                usedNodeTypes.Add(node.Type);
            }

            if (options.KnownNodeTypes is not null
                && !options.KnownNodeTypes.Contains(node.Type)
                && !BuiltInIntrinsicNodeTypes.Contains(node.Type))
            {
                errors.Add(
                    $".fxgraph node '{node.Type}' (nodes[{i}]) is unknown " +
                    "(not in known stock fragments or mod shaderNodes).");
            }

            if (node.Parameters is not null)
            {
                foreach (FxGraphParameter param in node.Parameters)
                {
                    CollectAssetReferences(param.Value, materials, textures, errors);
                }
            }

            if (node.ExtraFields is not null)
            {
                foreach (JsonElement value in node.ExtraFields.Values)
                {
                    CollectAssetReferences(value, materials, textures, errors);
                }
            }
        }

        if (doc.CustomParameters is not null)
        {
            foreach (JsonElement value in doc.CustomParameters.Values)
            {
                CollectAssetReferences(value, materials, textures, errors);
            }
        }

        if (doc.ExtraRootFields is not null)
        {
            foreach (JsonElement value in doc.ExtraRootFields.Values)
            {
                CollectAssetReferences(value, materials, textures, errors);
            }
        }

        for (int i = 0; i < doc.Links.Count; i++)
        {
            FxGraphLink link = doc.Links[i];
            ValidateEndpoint(link.Src, "src", i, nodeKeys, nodeTypeIndexKeys, errors);
            ValidateEndpoint(link.Dst, "dst", i, nodeKeys, nodeTypeIndexKeys, errors);
        }

        var distinctMaterials = materials.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var distinctTextures = textures.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        if (options.MaterialExists is not null)
        {
            foreach (string mat in distinctMaterials)
            {
                if (!options.MaterialExists(mat))
                {
                    errors.Add($".fxgraph references missing material '{mat}'.");
                }
            }
        }

        if (options.TextureExists is not null)
        {
            foreach (string tex in distinctTextures)
            {
                if (!options.TextureExists(tex))
                {
                    errors.Add($".fxgraph references missing texture '{tex}'.");
                }
            }
        }

        return new FxGraphValidationResult(
            errors.Count == 0,
            errors,
            warnings,
            distinctMaterials,
            distinctTextures,
            usedNodeTypes);
    }

    private static void ValidateEndpoint(
        FxGraphEndpoint endpoint,
        string side,
        int linkIndex,
        HashSet<NodeKey> exactKeys,
        HashSet<NodeKey> baseKeys,
        List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(endpoint.Type))
        {
            errors.Add($".fxgraph links[{linkIndex}].{side} is missing required 'type'.");
            return;
        }

        if (endpoint.Socket is < 0)
        {
            errors.Add(
                $".fxgraph links[{linkIndex}].{side} ('{endpoint.Type}') has negative socket index {endpoint.Socket}.");
        }

        if (endpoint.ExtraFields is not null
            && endpoint.ExtraFields.TryGetValue("socket_index", out JsonElement skiEl)
            && skiEl.ValueKind != JsonValueKind.Null)
        {
            if (skiEl.ValueKind != JsonValueKind.Number || !skiEl.TryGetInt32(out int skiVal))
            {
                errors.Add(
                    $".fxgraph links[{linkIndex}].{side} ('{endpoint.Type}') has non-integer socket_index.");
            }
            else if (skiVal < 0)
            {
                errors.Add(
                    $".fxgraph links[{linkIndex}].{side} ('{endpoint.Type}') has negative socket_index {skiVal}.");
            }
        }

        NodeKey exactKey = BuildNodeKey(endpoint.Type, endpoint.Index, endpoint.Stage);
        bool exists = endpoint.Stage is not null
            ? exactKeys.Contains(exactKey)
            : baseKeys.Contains(BuildNodeKey(endpoint.Type, endpoint.Index, null));

        if (!exists)
        {
            string stagePart = endpoint.Stage is null ? string.Empty : $" (stage '{endpoint.Stage}')";
            errors.Add(
                $".fxgraph links[{linkIndex}].{side} references missing node " +
                $"'{endpoint.Type}' index {endpoint.Index}{stagePart}.");
        }
    }

    private readonly record struct NodeKey(string Type, int Index, string? Stage);

    private sealed class NodeKeyComparer : IEqualityComparer<NodeKey>
    {
        public static readonly NodeKeyComparer Instance = new();

        public bool Equals(NodeKey x, NodeKey y) =>
            x.Index == y.Index
            && string.Equals(x.Type, y.Type, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Stage, y.Stage, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode(NodeKey obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Type),
                obj.Index,
                obj.Stage is null ? 0 : StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Stage));
    }

    private static NodeKey BuildNodeKey(string type, int index, string? stage) =>
        new(type, index, stage);

    private static void CollectAssetReferences(
        JsonElement element,
        List<string> materials,
        List<string> textures,
        List<string> errors)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                string? s;
                try
                {
                    s = element.GetString();
                }
                catch (InvalidOperationException ex)
                {
                    errors.Add($"Invalid .fxgraph JSON string value: {ex.Message}");
                    return;
                }

                if (string.IsNullOrWhiteSpace(s))
                {
                    return;
                }

                if (s.EndsWith(".mat", StringComparison.OrdinalIgnoreCase))
                {
                    materials.Add(s);
                }
                else if (s.EndsWith(".dds", StringComparison.OrdinalIgnoreCase)
                         || s.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                {
                    textures.Add(s);
                }

                break;

            case JsonValueKind.Array:
                foreach (JsonElement item in element.EnumerateArray())
                {
                    CollectAssetReferences(item, materials, textures, errors);
                }

                break;

            case JsonValueKind.Object:
                foreach (JsonProperty prop in element.EnumerateObject())
                {
                    CollectAssetReferences(prop.Value, materials, textures, errors);
                }

                break;
        }
    }

    private static FxGraphNode ParseNode(JsonElement el, int idx)
    {
        if (el.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException($".fxgraph nodes[{idx}] must be an object.");
        }

        string type = ReadStringProperty(el, "type", string.Empty, $".fxgraph nodes[{idx}]");
        int index = ReadIntProperty(el, "index", 0, $".fxgraph nodes[{idx}]");
        string? stage = el.TryGetProperty("stage", out JsonElement s) && s.ValueKind != JsonValueKind.Null
            ? (s.ValueKind == JsonValueKind.String
                ? s.GetString()
                : throw new InvalidDataException($".fxgraph nodes[{idx}].stage must be a string (got {s.ValueKind})."))
            : null;

        List<double>? uiPosition = null;
        if (el.TryGetProperty("ui_position", out JsonElement posEl))
        {
            if (posEl.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException($".fxgraph nodes[{idx}].ui_position must be an array.");
            }

            uiPosition = new List<double>();
            foreach (JsonElement n in posEl.EnumerateArray())
            {
                if (n.ValueKind != JsonValueKind.Number || !n.TryGetDouble(out double coord) || !double.IsFinite(coord))
                {
                    throw new InvalidDataException(
                        $".fxgraph nodes[{idx}].ui_position entries must be finite numbers.");
                }

                uiPosition.Add(coord);
            }
        }

        List<FxGraphParameter>? parameters = null;
        if (el.TryGetProperty("parameters", out JsonElement pEl))
        {
            if (pEl.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException($".fxgraph nodes[{idx}].parameters must be an array.");
            }

            parameters = new List<FxGraphParameter>();
            int pIdx = 0;
            foreach (JsonElement paramEl in pEl.EnumerateArray())
            {
                if (paramEl.ValueKind != JsonValueKind.Object)
                {
                    throw new InvalidDataException($".fxgraph nodes[{idx}].parameters[{pIdx}] must be an object.");
                }

                JsonElement value = paramEl.TryGetProperty("value", out JsonElement vEl)
                    ? vEl.Clone()
                    : JsonSerializer.SerializeToElement<object?>(null);
                JsonElement? layout = paramEl.TryGetProperty("layout", out JsonElement lEl)
                    ? lEl.Clone()
                    : null;

                Dictionary<string, JsonElement>? pExtras = null;
                foreach (JsonProperty prop in paramEl.EnumerateObject())
                {
                    if (prop.Name is "value" or "layout")
                    {
                        continue;
                    }

                    pExtras ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                    pExtras[prop.Name] = prop.Value.Clone();
                }

                parameters.Add(new FxGraphParameter(value, layout, pExtras));
                pIdx++;
            }
        }

        Dictionary<string, JsonElement>? extras = null;
        foreach (JsonProperty prop in el.EnumerateObject())
        {
            if (prop.Name is "type" or "index" or "stage" or "ui_position" or "parameters")
            {
                continue;
            }

            extras ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            extras[prop.Name] = prop.Value.Clone();
        }

        return new FxGraphNode(type, index, stage, uiPosition, parameters, extras);
    }

    private static FxGraphLink ParseLink(JsonElement el, int idx)
    {
        if (el.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException($".fxgraph links[{idx}] must be an object.");
        }

        if (!el.TryGetProperty("src", out JsonElement srcEl) || srcEl.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException($".fxgraph links[{idx}] is missing required object 'src'.");
        }

        if (!el.TryGetProperty("dst", out JsonElement dstEl) || dstEl.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException($".fxgraph links[{idx}] is missing required object 'dst'.");
        }

        Dictionary<string, JsonElement>? extras = null;
        foreach (JsonProperty prop in el.EnumerateObject())
        {
            if (prop.Name is "src" or "dst")
            {
                continue;
            }

            extras ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            extras[prop.Name] = prop.Value.Clone();
        }

        return new FxGraphLink(ParseEndpoint(srcEl), ParseEndpoint(dstEl), extras);
    }

    private static FxGraphEndpoint ParseEndpoint(JsonElement el)
    {
        string type = ReadStringProperty(el, "type", string.Empty, ".fxgraph endpoint");
        int index = ReadIntProperty(el, "index", 0, ".fxgraph endpoint");
        string? stage = el.TryGetProperty("stage", out JsonElement s) && s.ValueKind != JsonValueKind.Null
            ? (s.ValueKind == JsonValueKind.String
                ? s.GetString()
                : throw new InvalidDataException($".fxgraph endpoint 'stage' must be a string (got {s.ValueKind})."))
            : null;
        string? variable = el.TryGetProperty("variable", out JsonElement v) && v.ValueKind != JsonValueKind.Null
            ? (v.ValueKind == JsonValueKind.String
                ? v.GetString()
                : throw new InvalidDataException(
                    $".fxgraph endpoint 'variable' must be a string (got {v.ValueKind})."))
            : null;
        string? swizzle = el.TryGetProperty("swizzle", out JsonElement sw) && sw.ValueKind != JsonValueKind.Null
            ? (sw.ValueKind == JsonValueKind.String
                ? sw.GetString()
                : throw new InvalidDataException($".fxgraph endpoint 'swizzle' must be a string (got {sw.ValueKind})."))
            : null;
        int? socket = el.TryGetProperty("socket", out JsonElement sk) && sk.ValueKind != JsonValueKind.Null
            ? ReadIntElement(sk, ".fxgraph endpoint 'socket'")
            : null;
        if (el.TryGetProperty("socket_index", out JsonElement ski) && ski.ValueKind != JsonValueKind.Null)
        {
            _ = ReadIntElement(ski, ".fxgraph endpoint 'socket_index'");
        }

        Dictionary<string, JsonElement>? extras = null;
        foreach (JsonProperty prop in el.EnumerateObject())
        {
            if (prop.Name is "type" or "index" or "stage" or "variable" or "swizzle" or "socket")
            {
                continue;
            }

            extras ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            extras[prop.Name] = prop.Value.Clone();
        }

        return new FxGraphEndpoint(type, index, stage, variable, swizzle, socket, extras);
    }

    private static string ReadStringProperty(JsonElement el, string name, string fallback, string context)
    {
        if (!el.TryGetProperty(name, out JsonElement prop))
        {
            return fallback;
        }

        if (prop.ValueKind != JsonValueKind.String)
        {
            throw new InvalidDataException($"{context} '{name}' must be a string (got {prop.ValueKind}).");
        }

        return prop.GetString() ?? fallback;
    }

    private static int ReadIntProperty(JsonElement el, string name, int fallback, string context)
    {
        if (!el.TryGetProperty(name, out JsonElement prop))
        {
            return fallback;
        }

        return ReadIntElement(prop, $"{context} '{name}'");
    }

    private static int ReadIntElement(JsonElement prop, string context)
    {
        if (prop.ValueKind != JsonValueKind.Number || !prop.TryGetInt32(out int value))
        {
            throw new InvalidDataException($"{context} must be a 32-bit integer (got {prop}).");
        }

        return value;
    }

    private static void WriteNode(Utf8JsonWriter writer, FxGraphNode node)
    {
        writer.WriteStartObject();
        writer.WriteString("type", node.Type);
        writer.WriteNumber("index", node.Index);
        if (node.Stage is not null)
        {
            writer.WriteString("stage", node.Stage);
        }

        if (node.Parameters is not null)
        {
            writer.WritePropertyName("parameters");
            writer.WriteStartArray();
            foreach (FxGraphParameter param in node.Parameters)
            {
                writer.WriteStartObject();
                writer.WritePropertyName("value");
                param.Value.WriteTo(writer);
                if (param.Layout is { } layout)
                {
                    writer.WritePropertyName("layout");
                    layout.WriteTo(writer);
                }

                if (param.ExtraFields is not null)
                {
                    foreach (var (k, v) in param.ExtraFields)
                    {
                        if (k is "value" or "layout")
                        {
                            throw new InvalidDataException(
                                $".fxgraph parameter ExtraFields cannot overwrite reserved property '{k}'.");
                        }

                        writer.WritePropertyName(k);
                        v.WriteTo(writer);
                    }
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        if (node.UiPosition is not null)
        {
            writer.WritePropertyName("ui_position");
            writer.WriteStartArray();
            foreach (double coord in node.UiPosition)
            {
                if (!double.IsFinite(coord))
                {
                    throw new InvalidDataException(
                        $".fxgraph node '{node.Type}' ui_position coordinate must be finite.");
                }

                writer.WriteNumberValue(coord);
            }

            writer.WriteEndArray();
        }

        if (node.ExtraFields is not null)
        {
            foreach (var (k, v) in node.ExtraFields)
            {
                if (k is "type" or "index" or "stage" or "parameters" or "ui_position")
                {
                    throw new InvalidDataException(
                        $".fxgraph node ExtraFields cannot overwrite reserved property '{k}'.");
                }

                writer.WritePropertyName(k);
                v.WriteTo(writer);
            }
        }

        writer.WriteEndObject();
    }

    private static void WriteLink(Utf8JsonWriter writer, FxGraphLink link)
    {
        writer.WriteStartObject();
        writer.WritePropertyName("src");
        WriteEndpoint(writer, link.Src);
        writer.WritePropertyName("dst");
        WriteEndpoint(writer, link.Dst);
        if (link.ExtraFields is not null)
        {
            foreach (var (k, v) in link.ExtraFields)
            {
                if (k is "src" or "dst")
                {
                    throw new InvalidDataException(
                        $".fxgraph link ExtraFields cannot overwrite reserved property '{k}'.");
                }

                writer.WritePropertyName(k);
                v.WriteTo(writer);
            }
        }

        writer.WriteEndObject();
    }

    private static void WriteEndpoint(Utf8JsonWriter writer, FxGraphEndpoint endpoint)
    {
        writer.WriteStartObject();
        writer.WriteString("type", endpoint.Type);
        writer.WriteNumber("index", endpoint.Index);
        if (endpoint.Stage is not null)
        {
            writer.WriteString("stage", endpoint.Stage);
        }

        if (endpoint.Variable is not null)
        {
            writer.WriteString("variable", endpoint.Variable);
        }

        if (endpoint.Swizzle is not null)
        {
            writer.WriteString("swizzle", endpoint.Swizzle);
        }

        if (endpoint.Socket is { } socket)
        {
            writer.WriteNumber("socket", socket);
        }

        if (endpoint.ExtraFields is not null)
        {
            foreach (var (k, v) in endpoint.ExtraFields)
            {
                if (k is "type" or "index" or "stage" or "variable" or "swizzle" or "socket")
                {
                    throw new InvalidDataException(
                        $".fxgraph endpoint ExtraFields cannot overwrite reserved property '{k}'.");
                }

                writer.WritePropertyName(k);
                v.WriteTo(writer);
            }
        }

        writer.WriteEndObject();
    }
}
