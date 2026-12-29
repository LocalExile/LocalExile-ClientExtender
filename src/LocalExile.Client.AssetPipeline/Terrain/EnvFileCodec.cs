using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using LocalExile.Client.AssetPipeline.Codecs;

namespace LocalExile.Client.AssetPipeline.Terrain;

/// <summary>Structured in-memory representation of a Path of Exile JSON environment (<c>.env</c>) file.</summary>
public sealed record EnvFileDocument(JsonObject Root);

/// <summary>
/// Lossless UTF-16LE BOM + CRLF JSON codec and validator for Path of Exile <c>.env</c> environment files.
/// </summary>
public sealed class EnvFileCodec : IAssetCodec<EnvFileDocument>
{
    /// <summary>Shared stateless singleton instance.</summary>
    public static EnvFileCodec Instance { get; } = new();

    private static readonly JsonDocumentOptions ReadDocOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
        AllowDuplicateProperties = false,
    };

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <inheritdoc/>
    public EnvFileDocument Parse(ReadOnlyMemory<byte> bytes, string path)
        => ParseText(AssetTextEncoding.Decode(bytes.Span));

    /// <summary>Parses decoded <c>.env</c> JSON text into an <see cref="EnvFileDocument"/>.</summary>
    public static EnvFileDocument ParseText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        string cleaned = text.TrimStart('\uFEFF').Trim();
        if (cleaned.Length == 0)
        {
            throw new InvalidDataException(".env file is empty.");
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(cleaned, nodeOptions: null, documentOptions: ReadDocOptions);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            throw new InvalidDataException($"Malformed .env JSON: {ex.Message}", ex);
        }

        if (node is not JsonObject obj)
        {
            throw new InvalidDataException(".env root JSON value must be an object.");
        }

        return new EnvFileDocument(obj);
    }

    /// <summary>Formats an <see cref="EnvFileDocument"/> to indented JSON (LF newlines).</summary>
    public static string Format(EnvFileDocument model)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(model.Root);
        return model.Root.ToJsonString(WriteOptions) + "\n";
    }

    /// <inheritdoc/>
    public byte[] Write(EnvFileDocument model)
        => AssetTextEncoding.EncodeUtf16LeCrlf(Format(model), includeBom: true);

    /// <inheritdoc/>
    public IReadOnlyList<AssetDiagnostic> Validate(EnvFileDocument model, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        var diagnostics = new List<AssetDiagnostic>();

        if (model.Root is null)
        {
            diagnostics.Add(new AssetDiagnostic(
                AssetDiagnosticSeverity.Error,
                "ENV001",
                ".env root object is null.",
                path,
                "$"));
            return diagnostics;
        }

        if (model.Root.Count == 0)
        {
            diagnostics.Add(new AssetDiagnostic(
                AssetDiagnosticSeverity.Warning,
                "ENV002",
                ".env root object has no properties.",
                path,
                "$"));
        }

        ValidateNode(model.Root, "$", diagnostics, path);
        return diagnostics;
    }

    private static void ValidateNode(JsonNode? node, string pointer, List<AssetDiagnostic> diagnostics, string? path)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (KeyValuePair<string, JsonNode?> kv in obj)
                {
                    ValidateNode(kv.Value, $"{pointer}.{kv.Key}", diagnostics, path);
                }
                break;

            case JsonArray arr:
                for (int i = 0; i < arr.Count; i++)
                {
                    ValidateNode(arr[i], $"{pointer}[{i}]", diagnostics, path);
                }
                break;

            case JsonValue val:
                if ((val.TryGetValue(out double d) && !double.IsFinite(d))
                    || (val.TryGetValue(out float f) && !float.IsFinite(f)))
                {
                    diagnostics.Add(new AssetDiagnostic(
                        AssetDiagnosticSeverity.Error,
                        "ENV003",
                        $"Non-finite numeric value at '{pointer}'.",
                        path,
                        pointer));
                }
                break;
        }
    }
}
