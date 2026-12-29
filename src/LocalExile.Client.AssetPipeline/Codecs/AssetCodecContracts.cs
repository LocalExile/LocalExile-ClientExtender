using System.Text;

namespace LocalExile.Client.AssetPipeline.Codecs;

/// <summary>Severity level for codec validation diagnostics.</summary>
public enum AssetDiagnosticSeverity
{
    Info = 0,
    Warning = 1,
    Error = 2,
}

/// <summary>Structured validation diagnostic produced by an <see cref="IAssetCodec{TModel}"/>.</summary>
public sealed record AssetDiagnostic(
    AssetDiagnosticSeverity Severity,
    string Code,
    string Message,
    string? AssetPath = null,
    string? Location = null,
    string? SuggestedFix = null);

/// <summary>
/// Shared lossless editor codec contract for Path of Exile 3.29 assets.
/// </summary>
/// <typeparam name="TModel">Structured in-memory model representing the asset.</typeparam>
public interface IAssetCodec<TModel>
{
    /// <summary>Parses raw asset bytes into a structured <typeparamref name="TModel"/>.</summary>
    TModel Parse(ReadOnlyMemory<byte> bytes, string path);

    /// <summary>Serializes <paramref name="model"/> back to wire bytes using PoE 3.29's exact format and encoding rules.</summary>
    byte[] Write(TModel model);

    /// <summary>Validates <paramref name="model"/> and returns structured diagnostics.</summary>
    IReadOnlyList<AssetDiagnostic> Validate(TModel model, string? path = null);
}

/// <summary>
/// Path of Exile 3.29 text encoding helpers enforcing strict UTF-16LE BOM+CRLF vs UTF-16LE No-BOM+CRLF contracts.
/// </summary>
public static class AssetTextEncoding
{
    private static readonly Encoding Utf16LeNoBom = new UnicodeEncoding(bigEndian: false, byteOrderMark: false);
    private static readonly Encoding Utf16LeNoBomStrict = new UnicodeEncoding(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true);
    private static readonly Encoding Utf16BeNoBom = new UnicodeEncoding(bigEndian: true, byteOrderMark: false);
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private static readonly HashSet<string> NoBomExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".tgt", ".sm", ".amd", ".mat",
    };

    private static readonly HashSet<string> NoBomPaths = new(StringComparer.OrdinalIgnoreCase)
    {
        "art/uiimages1.txt",
    };

    /// <summary>
    /// Returns <see langword="true"/> when PoE 3.29 expects UTF-16LE with BOM (<c>FF FE</c>) for <paramref name="virtualPath"/>,
    /// or <see langword="false"/> for BOM-less UTF-16LE formats (<c>.tgt</c>, <c>.sm</c>, <c>.amd</c>, <c>.mat</c>, <c>art/uiimages1.txt</c>).
    /// </summary>
    public static bool RequiresUtf16LeBom(string virtualPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);
        string normalized = virtualPath.Replace('\\', '/').Trim().TrimStart('/');
        if (NoBomPaths.Contains(normalized))
        {
            return false;
        }

        string ext = Path.GetExtension(normalized);
        return !NoBomExtensions.Contains(ext);
    }

    /// <summary>
    /// Decodes a PoE text asset buffer (UTF-16LE BOM, UTF-16BE BOM, UTF-8 BOM, BOM-less UTF-16LE, or UTF-8).
    /// </summary>
    public static string Decode(ReadOnlySpan<byte> bytes, out bool hadUtf16LeBom)
    {
        hadUtf16LeBom = false;
        if (bytes.IsEmpty)
        {
            return string.Empty;
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            hadUtf16LeBom = true;
            return Utf16LeNoBom.GetString(bytes[2..]);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return Utf16BeNoBom.GetString(bytes[2..]);
        }

        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return Utf8NoBom.GetString(bytes[3..]);
        }

        if ((bytes.Length & 1) == 0 && LooksLikeBomlessUtf16Le(bytes))
        {
            return Utf16LeNoBom.GetString(bytes);
        }

        return Utf8NoBom.GetString(bytes);
    }

    /// <summary>Decodes a PoE text asset buffer without returning BOM metadata.</summary>
    public static string Decode(ReadOnlySpan<byte> bytes) => Decode(bytes, out _);

    /// <summary>
    /// Decodes a PoE text asset buffer using the expected encoding for <paramref name="virtualPath"/>
    /// (honoring any explicit BOM, and decoding even-length buffers as UTF-16LE for known BOM-less formats).
    /// </summary>
    public static string DecodeForPath(ReadOnlySpan<byte> bytes, string virtualPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(virtualPath);
        if (bytes.IsEmpty)
        {
            return string.Empty;
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return Utf16LeNoBom.GetString(bytes[2..]);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return Utf16BeNoBom.GetString(bytes[2..]);
        }

        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return Utf8NoBom.GetString(bytes[3..]);
        }

        if (!RequiresUtf16LeBom(virtualPath) && (bytes.Length & 1) == 0)
        {
            return Utf16LeNoBom.GetString(bytes);
        }

        return Decode(bytes);
    }

    private static bool LooksLikeBomlessUtf16Le(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 2)
        {
            return bytes[1] == 0 && bytes[0] != 0;
        }

        int sampleLen = Math.Min(bytes.Length, 128) & ~1;
        int zeroOdd = 0;
        int zeroEven = 0;
        for (int i = 0; i < sampleLen; i += 2)
        {
            if (bytes[i] == 0)
            {
                zeroEven++;
            }

            if (bytes[i + 1] == 0)
            {
                zeroOdd++;
            }
        }

        return zeroOdd > 0 && zeroEven == 0;
    }

    /// <summary>Normalizes any line-ending style (<c>\r\n</c>, <c>\r</c>, <c>\n</c>) to LF (<c>\n</c>).</summary>
    public static string NormalizeToLf(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return text.TrimStart('\uFEFF')
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("\r", "\n", StringComparison.Ordinal);
    }

    /// <summary>Normalizes any line-ending style to CRLF (<c>\r\n</c>).</summary>
    public static string NormalizeToCrlf(string text)
        => NormalizeToLf(text).Replace("\n", "\r\n", StringComparison.Ordinal);

    /// <summary>Encodes <paramref name="text"/> as UTF-16LE with CRLF line endings and optional <c>FF FE</c> BOM.</summary>
    public static byte[] EncodeUtf16LeCrlf(string text, bool includeBom)
    {
        ArgumentNullException.ThrowIfNull(text);
        string crlf = NormalizeToCrlf(text);
        byte[] payload = Utf16LeNoBom.GetBytes(crlf);
        if (!includeBom)
        {
            return payload;
        }

        byte[] result = new byte[2 + payload.Length];
        result[0] = 0xFF;
        result[1] = 0xFE;
        Buffer.BlockCopy(payload, 0, result, 2, payload.Length);
        return result;
    }

    /// <summary>Encodes <paramref name="text"/> using the PoE 3.29 BOM/No-BOM rule for <paramref name="virtualPath"/>.</summary>
    public static byte[] EncodeForPath(string virtualPath, string text)
        => EncodeUtf16LeCrlf(text, RequiresUtf16LeBom(virtualPath));

    /// <summary>Validates raw bytes against PoE 3.29's UTF-16LE BOM/No-BOM + CRLF contract.</summary>
    public static IReadOnlyList<AssetDiagnostic> ValidateUtf16LeCrlf(
        ReadOnlySpan<byte> bytes,
        bool expectBom,
        string? path = null)
    {
        var diagnostics = new List<AssetDiagnostic>();
        bool hasLeBom = bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE;
        bool hasBeBom = bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF;
        bool hasUtf8Bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;

        if (hasBeBom)
        {
            diagnostics.Add(new AssetDiagnostic(
                AssetDiagnosticSeverity.Error,
                "ENC001",
                "File uses UTF-16BE BOM (FE FF); PoE 3.29 requires UTF-16LE.",
                path,
                "byte:0"));
            return diagnostics;
        }

        if (hasUtf8Bom)
        {
            diagnostics.Add(new AssetDiagnostic(
                AssetDiagnosticSeverity.Error,
                "ENC001",
                "File uses UTF-8 BOM (EF BB BF); PoE 3.29 requires UTF-16LE.",
                path,
                "byte:0"));
            return diagnostics;
        }

        if (expectBom && !hasLeBom)
        {
            diagnostics.Add(new AssetDiagnostic(
                AssetDiagnosticSeverity.Error,
                "ENC002",
                "File is missing the required UTF-16LE BOM (FF FE).",
                path,
                "byte:0"));
        }
        else if (!expectBom && hasLeBom)
        {
            diagnostics.Add(new AssetDiagnostic(
                AssetDiagnosticSeverity.Error,
                "ENC002",
                "File must NOT contain a UTF-16LE BOM (FF FE).",
                path,
                "byte:0"));
        }

        if ((bytes.Length & 1) != 0)
        {
            diagnostics.Add(new AssetDiagnostic(
                AssetDiagnosticSeverity.Error,
                "ENC003",
                $"UTF-16LE byte length ({bytes.Length}) must be even.",
                path));
            return diagnostics;
        }

        ReadOnlySpan<byte> payload = hasLeBom ? bytes[2..] : bytes;
        string decoded;
        try
        {
            decoded = Utf16LeNoBomStrict.GetString(payload);
        }
        catch (DecoderFallbackException ex)
        {
            diagnostics.Add(new AssetDiagnostic(
                AssetDiagnosticSeverity.Error,
                "ENC003",
                $"Invalid UTF-16LE byte sequence: {ex.Message}",
                path));
            return diagnostics;
        }

        for (int i = 0; i < decoded.Length; i++)
        {
            char ch = decoded[i];
            if (ch == '\0')
            {
                diagnostics.Add(new AssetDiagnostic(
                    AssetDiagnosticSeverity.Error,
                    "ENC003",
                    "UTF-16LE text payload contains an embedded NUL character.",
                    path,
                    $"char:{i}"));
                break;
            }

            if ((ch == '\n' && (i == 0 || decoded[i - 1] != '\r'))
                || (ch == '\r' && (i + 1 >= decoded.Length || decoded[i + 1] != '\n')))
            {
                diagnostics.Add(new AssetDiagnostic(
                    AssetDiagnosticSeverity.Error,
                    "ENC004",
                    "File contains non-CRLF line endings (bare LF or bare CR); PoE 3.29 requires CRLF (\\r\\n).",
                    path,
                    $"char:{i}"));
                break;
            }
        }

        return diagnostics;
    }
}
