using System.Collections.Frozen;
using System.Text.Json;

namespace LocalExile.Client.AssetPipeline.Dat64;

/// <summary>
/// Canonical locale normalization and column-safety rules for <c>.datpatch.json</c> <c>localizedFields</c>.
/// Maps BCP-47 tags and PoE <c>Data/&lt;Locale&gt;/</c> folder names to one canonical PoE language name.
/// </summary>
public static class DatLocaleMap
{
    public const string English = "English";
    public const string TraditionalChinese = "Traditional Chinese";
    public const string SimplifiedChinese = "Simplified Chinese";
    public const string Japanese = "Japanese";
    public const string Russian = "Russian";
    public const string Korean = "Korean";
    public const string German = "German";
    public const string French = "French";
    public const string Spanish = "Spanish";
    public const string Portuguese = "Portuguese";
    public const string Thai = "Thai";

    /// <summary>Stock <c>BaseItemTypes.Id</c> used for exact-match primary-table locale detection.</summary>
    public const string ChaosOrbStockId = "Metadata/Items/Currency/CurrencyRerollRare";

    /// <summary>Diagnostic code for invalid, duplicate, or null locale keys in <c>localizedFields</c>.</summary>
    public const string InvalidLocaleDiagnosticCode = "DAT040";

    /// <summary>Diagnostic code for invalid, disallowed, or non-string columns in <c>localizedFields</c>.</summary>
    public const string InvalidFieldDiagnosticCode = "DAT041";

    private static readonly FrozenDictionary<string, string> AliasToCanonical = BuildAliasMap();
    private static readonly FrozenDictionary<string, string> ChaosOrbNameToLocale = BuildChaosOrbProbeMap();

    /// <summary>
    /// Normalizes a BCP-47 locale tag or PoE <c>Data/&lt;Locale&gt;/</c> folder name to a canonical PoE language name.
    /// Rejects unknown locales, control characters, and path separators.
    /// </summary>
    public static bool TryNormalizeLocale(string? rawLocale, out string canonicalLocale)
    {
        canonicalLocale = string.Empty;
        if (string.IsNullOrWhiteSpace(rawLocale))
        {
            return false;
        }

        string trimmed = rawLocale.Trim();
        foreach (char c in trimmed)
        {
            if (char.IsControl(c) || c is '/' or '\\' or ':')
            {
                return false;
            }
        }

        if (trimmed.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        if (AliasToCanonical.TryGetValue(trimmed, out string? mapped))
        {
            canonicalLocale = mapped;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Returns the PoE <c>Data/&lt;Folder&gt;/</c> directory name for a canonical locale, or <see langword="null"/>
    /// for <see cref="English"/> (which lives directly under <c>Data/</c>).
    /// </summary>
    public static string? GetDataFolderName(string canonicalLocale) =>
        TryNormalizeLocale(canonicalLocale, out string normalized) &&
        !normalized.Equals(English, StringComparison.OrdinalIgnoreCase)
            ? normalized
            : null;

    /// <summary>
    /// Attempts to identify an in-place localized primary <c>BaseItemTypes.datc64</c> from the exact stock
    /// <c>CurrencyRerollRare</c> (<c>Chaos Orb</c>) display name.
    /// <see cref="Thai"/> is intentionally omitted from stock probing and must be selected explicitly via
    /// <c>LECE_LANGUAGE</c> or <c>PreferredPrimaryLocale</c> (<c>"Thai"</c> / <c>"th"</c>).
    /// </summary>
    public static bool TryDetectLocaleFromCurrencyName(string? chaosOrbName, out string canonicalLocale)
    {
        canonicalLocale = string.Empty;
        if (string.IsNullOrWhiteSpace(chaosOrbName))
        {
            return false;
        }

        if (ChaosOrbNameToLocale.TryGetValue(chaosOrbName.Trim(), out string? detected))
        {
            canonicalLocale = detected;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="column"/> must NOT be overridden by <c>localizedFields</c>
    /// (non-string, array, unnamed, primary ID, hash source, unique key, or not an allowlisted display-text column).
    /// </summary>
    public static bool IsForbiddenLocalizedColumn(
        Dat64TableSchema schema,
        Dat64ColumnSchema column,
        out string reason)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(column);

        if (column.IsArray || column.Type != Dat64ColumnType.String)
        {
            reason = $"column '{column.Name}' is not a scalar string column";
            return true;
        }

        if (column.Name.StartsWith("__col", StringComparison.OrdinalIgnoreCase))
        {
            reason = $"column '{column.Name}' is an unnamed schema column";
            return true;
        }

        if (schema.PrimaryIdColumn is { } primary && column.Offset == primary.Offset)
        {
            reason = $"column '{column.Name}' is the table primary ID column";
            return true;
        }

        if (column.Name.Equals("Id", StringComparison.OrdinalIgnoreCase))
        {
            reason = "column 'Id' is an identity column";
            return true;
        }

        Dat64TablePolicy policy = schema.Policy;
        if ((!string.IsNullOrEmpty(policy.Hash32SourceColumn) &&
             column.Name.Equals(policy.Hash32SourceColumn, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrEmpty(policy.Hash16SourceColumn) &&
             column.Name.Equals(policy.Hash16SourceColumn, StringComparison.OrdinalIgnoreCase)) ||
            policy.AdditionalHashes.Any(h =>
                column.Name.Equals(h.Source, StringComparison.OrdinalIgnoreCase)))
        {
            reason = $"column '{column.Name}' is a hash source column";
            return true;
        }

        if (schema.Name.Equals("MtxTypes", StringComparison.OrdinalIgnoreCase) &&
            column.Offset == Dat64SchemaRegistry.MtxTypesShortIdOffset)
        {
            reason = $"column '{column.Name}' is the MtxTypes short-ID column";
            return true;
        }

        if (schema.UniqueColumns.Any(u => u.Offset == column.Offset) ||
            schema.CompositeUniqueColumns.Contains(column.Name, StringComparer.OrdinalIgnoreCase))
        {
            reason = $"column '{column.Name}' is a unique key column";
            return true;
        }

        if (!Dat64TableClassification.IsLocalizedDisplayColumn(column.Name))
        {
            reason = $"column '{column.Name}' is not an allowlisted display-text column";
            return true;
        }

        reason = string.Empty;
        return false;
    }

    /// <summary>
    /// Validates and normalizes a <c>localizedFields</c> dictionary for a single <c>append</c> or <c>modify</c> entry.
    /// Reports every validation error via <paramref name="onError"/> with a stable code (<c>DAT040</c>/<c>DAT041</c>).
    /// </summary>
    public static Dictionary<string, Dictionary<int, string>> ValidateAndNormalize(
        Dat64TableSchema schema,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, JsonElement>>? localizedFields,
        string modId,
        string entryContext,
        Action<string, string> onError)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(onError);

        var normalized = new Dictionary<string, Dictionary<int, string>>(StringComparer.OrdinalIgnoreCase);
        if (localizedFields is null || localizedFields.Count == 0)
        {
            return normalized;
        }

        var seenRawLocaleByCanonical = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (rawLocale, fields) in localizedFields)
        {
            if (!TryNormalizeLocale(rawLocale, out string canonicalLocale))
            {
                onError(
                    InvalidLocaleDiagnosticCode,
                    $"Invalid or unsupported locale key '{rawLocale}' in localizedFields for {entryContext} " +
                    $"on '{schema.Name}' in mod '{modId}'.");
                continue;
            }

            if (canonicalLocale.Equals(English, StringComparison.OrdinalIgnoreCase))
            {
                onError(
                    InvalidLocaleDiagnosticCode,
                    $"Locale '{rawLocale}' ('{English}') is not valid in localizedFields for {entryContext} " +
                    $"on '{schema.Name}' in mod '{modId}'; put canonical English display text in 'fields' instead.");
                continue;
            }

            if (seenRawLocaleByCanonical.TryGetValue(canonicalLocale, out string? priorRaw))
            {
                onError(
                    InvalidLocaleDiagnosticCode,
                    $"Duplicate locale alias '{rawLocale}' (conflicts with '{priorRaw}' -> '{canonicalLocale}') " +
                    $"in localizedFields for {entryContext} on '{schema.Name}' in mod '{modId}'.");
                continue;
            }

            seenRawLocaleByCanonical[canonicalLocale] = rawLocale;

            if (fields is null)
            {
                onError(
                    InvalidLocaleDiagnosticCode,
                    $"localizedFields['{rawLocale}'] cannot be null for {entryContext} on '{schema.Name}' " +
                    $"in mod '{modId}'.");
                continue;
            }

            var colMap = new Dictionary<int, string>();
            var seenColNames = new Dictionary<int, string>();
            foreach (var (rawField, rawValue) in fields)
            {
                if (!schema.TryResolveColumn(rawField, out Dat64ColumnSchema? col) || col is null)
                {
                    onError(
                        InvalidFieldDiagnosticCode,
                        $"Unknown column '{rawField}' in localizedFields['{rawLocale}'] for {entryContext} " +
                        $"on '{schema.Name}' in mod '{modId}'.");
                    continue;
                }

                if (seenColNames.TryGetValue(col.Offset, out string? priorField))
                {
                    onError(
                        InvalidFieldDiagnosticCode,
                        $"Column '{col.Name}' specified more than once ('{priorField}' and '{rawField}') in " +
                        $"localizedFields['{rawLocale}'] for {entryContext} on '{schema.Name}' in mod '{modId}'.");
                    continue;
                }

                seenColNames[col.Offset] = rawField;

                if (IsForbiddenLocalizedColumn(schema, col, out string reason))
                {
                    onError(
                        InvalidFieldDiagnosticCode,
                        $"Cannot localize {reason} in localizedFields['{rawLocale}'] for {entryContext} " +
                        $"on '{schema.Name}' in mod '{modId}'.");
                    continue;
                }

                if (rawValue.ValueKind != JsonValueKind.String)
                {
                    onError(
                        InvalidFieldDiagnosticCode,
                        $"localizedFields['{rawLocale}']['{rawField}'] must be a JSON string (got " +
                        $"{rawValue.ValueKind}) for {entryContext} on '{schema.Name}' in mod '{modId}'.");
                    continue;
                }

                string value;
                try
                {
                    value = rawValue.GetString() ?? string.Empty;
                }
                catch (InvalidOperationException)
                {
                    onError(
                        InvalidFieldDiagnosticCode,
                        $"localizedFields['{rawLocale}']['{rawField}'] contains invalid UTF-16 for " +
                        $"{entryContext} on '{schema.Name}' in mod '{modId}'.");
                    continue;
                }

                colMap[col.Offset] = value;
            }

            if (colMap.Count > 0)
            {
                normalized[canonicalLocale] = colMap;
            }
        }

        return normalized;
    }

    private static FrozenDictionary<string, string> BuildAliasMap()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Add(string canonical, params string[] aliases)
        {
            map[canonical] = canonical;
            foreach (string alias in aliases)
            {
                map[alias] = canonical;
            }
        }

        Add(English, "en", "en-US", "en-GB");
        Add(TraditionalChinese, "zh-TW", "zh-Hant", "zh-Hant-TW", "zh-HK", "zh-MO");
        Add(SimplifiedChinese, "zh-CN", "zh-Hans", "zh-Hans-CN", "zh-SG");
        Add(Japanese, "ja", "ja-JP");
        Add(Russian, "ru", "ru-RU");
        Add(Korean, "ko", "ko-KR");
        Add(German, "de", "de-DE");
        Add(French, "fr", "fr-FR");
        Add(Spanish, "es", "es-ES");
        Add(Portuguese, "pt", "pt-BR", "pt-PT");
        Add(Thai, "th", "th-TH");
        return map.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    // Thai is intentionally omitted from stock Chaos Orb probing; select Thai explicitly via LECE_LANGUAGE / PreferredPrimaryLocale.
    private static FrozenDictionary<string, string> BuildChaosOrbProbeMap() =>
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Chaos Orb"] = English,
            ["混沌石"] = SimplifiedChinese,
            ["渾沌石"] = TraditionalChinese,
            ["カオスのオーブ"] = Japanese,
            ["Сфера хаоса"] = Russian,
            ["카오스 오브"] = Korean,
            ["Chaos-Sphäre"] = German,
            ["Orbe du chaos"] = French,
            ["Orbe del caos"] = Spanish,
            ["Orbe do Caos"] = Portuguese,
        }.ToFrozenDictionary(StringComparer.Ordinal);
}
