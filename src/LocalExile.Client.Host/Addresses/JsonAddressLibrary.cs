using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk.Addresses;

namespace LocalExile.Client.Host.Addresses;

/// <summary>
/// Recognized client executable build metadata from <c>data/addresses/*.json</c>.
/// </summary>
public sealed record KnownBuildRecord(
    int BuildNumber,
    string Label,
    string ExecutableSha256,
    long ExecutableSize,
    string? SteamIndexSha256 = null,
    string Source = "");

/// <summary>
/// Address library implementation loading <c>data/addresses/3.29.3d.json</c> / <c>3.29.3c.json</c>
/// conforming to <c>data/addresses/address-library.schema.json</c> (schemaVersion 1).
/// </summary>
public sealed class JsonAddressLibrary : IAddressLibrary
{
    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    private readonly Dictionary<string, AddressEntry> _entries;
    private readonly Dictionary<string, StructOffsetEntry> _offsets;
    private readonly Dictionary<string, uint> _offsetValues;
    private readonly Dictionary<string, string> _constants;
    private readonly List<KnownBuildRecord> _builds;
    private readonly INativeBridge? _bridge;

    /// <inheritdoc/>
    public ClientBuildId Build { get; }

    /// <inheritdoc/>
    public string BuildVersion { get; }

    /// <inheritdoc/>
    public string? ExecutableSha256 { get; }

    /// <inheritdoc/>
    public nint ImageBase { get; }

    /// <inheritdoc/>
    public IReadOnlyCollection<AddressEntry> Entries => _entries.Values;

    /// <summary>Struct field offsets declared in the database.</summary>
    public IReadOnlyCollection<StructOffsetEntry> Offsets => _offsets.Values;

    IReadOnlyDictionary<string, uint> IAddressLibrary.Offsets => _offsetValues;

    /// <summary>Protocol and engine constants declared in the database.</summary>
    public IReadOnlyDictionary<string, string> Constants => _constants;

    /// <summary>Known executable builds covered by this database.</summary>
    public IReadOnlyList<KnownBuildRecord> KnownBuilds => _builds;

    /// <summary>Creates an address library directly from in-memory entries.</summary>
    public JsonAddressLibrary(
        ClientBuildId build,
        string buildVersion,
        nint imageBase,
        IEnumerable<AddressEntry> entries,
        string? executableSha256 = null,
        IEnumerable<StructOffsetEntry>? offsets = null,
        IDictionary<string, string>? constants = null,
        IEnumerable<KnownBuildRecord>? knownBuilds = null,
        INativeBridge? bridge = null)
    {
        Build = build;
        BuildVersion = buildVersion;
        ImageBase = imageBase;
        ExecutableSha256 = executableSha256;
        _bridge = bridge;
        _entries = new Dictionary<string, AddressEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (AddressEntry entry in entries)
        {
            _entries[entry.Name] = entry;
        }

        _offsets = new Dictionary<string, StructOffsetEntry>(StringComparer.OrdinalIgnoreCase);
        _offsetValues = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
        if (offsets is not null)
        {
            foreach (StructOffsetEntry off in offsets)
            {
                _offsets[off.Name] = off;
                _offsetValues[off.Name] = unchecked((uint)off.Offset);
            }
        }

        _constants = constants is not null
            ? new Dictionary<string, string>(constants, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        _builds = knownBuilds is not null ? [.. knownBuilds] : [];
    }

    /// <summary>Builds a <see cref="JsonAddressLibrary"/> directly from an active <see cref="INativeBridge"/>.</summary>
    public static JsonAddressLibrary FromBridge(INativeBridge bridge)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        return new JsonAddressLibrary(
            bridge.DetectedBuild,
            bridge.BuildVersion,
            bridge.ImageBase,
            bridge.EnumerateSymbols(),
            bridge.ExecutableSha256,
            bridge: bridge);
    }

    /// <summary>Loads an address library from a JSON file conforming to <c>address-library.schema.json</c>.</summary>
    public static JsonAddressLibrary LoadFromFile(
        string jsonPath,
        nint? runtimeImageBase = null,
        string? executableSha256 = null) =>
        LoadFromFile(jsonPath, runtimeImageBase, executableSha256, bridge: null);

    /// <summary>
    /// Loads an address library from a JSON file conforming to <c>address-library.schema.json</c>,
    /// binding <paramref name="bridge"/> for live symbol resolution when non-null.
    /// </summary>
    public static JsonAddressLibrary LoadFromFile(
        string jsonPath,
        nint? runtimeImageBase,
        string? executableSha256,
        INativeBridge? bridge)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jsonPath);
        return Parse(File.ReadAllText(jsonPath), runtimeImageBase, executableSha256, bridge);
    }

    /// <summary>
    /// Scans a directory containing <c>3.29.3d.json</c> / <c>3.29.3c.json</c> and loads the database
    /// whose <c>builds[].executableSha256</c> matches <paramref name="executableSha256"/>.
    /// </summary>
    public static JsonAddressLibrary? TryLoadForExecutableSha256(string directoryPath, string executableSha256, nint? runtimeImageBase = null)
    {
        if (!Directory.Exists(directoryPath) || string.IsNullOrWhiteSpace(executableSha256))
        {
            return null;
        }

        return TryLoadMatchingFile(directoryPath, executableSha256, runtimeImageBase, null, null);
    }

    internal static JsonAddressLibrary? TryLoadMatchingFile(
        string directoryPath, string? executableSha256, nint? runtimeImageBase, int? buildNumber, string? versionFile,
        Action<string, string, string>? log = null)
    {
        string? targetSha = executableSha256?.Trim();
        JsonAddressLibrary? fallback = null;
        foreach (string file in Directory.EnumerateFiles(directoryPath, "*.json"))
        {
            bool isVersionFile = string.Equals(file, versionFile,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
            if (file.EndsWith(".schema.json", StringComparison.OrdinalIgnoreCase) || (!isVersionFile && string.IsNullOrEmpty(targetSha)))
            {
                continue;
            }

            try
            {
                // Only materialize symbols and offsets for a candidate the host can actually use.
                using FileStream stream = File.OpenRead(file);
                using JsonDocument doc = JsonDocument.Parse(stream, DocumentOptions);
                List<KnownBuildRecord> builds = ReadKnownBuilds(doc.RootElement);
                if (buildNumber.HasValue && (builds.Count != 1 || builds[0].BuildNumber != buildNumber))
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(targetSha) && builds.Any(b =>
                    string.Equals(b.ExecutableSha256, targetSha, StringComparison.OrdinalIgnoreCase)))
                {
                    return Parse(doc.RootElement, runtimeImageBase, targetSha, builds);
                }

                if (isVersionFile)
                {
                    fallback = Parse(doc.RootElement, runtimeImageBase, targetSha, builds);
                }
            }
            catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                if (isVersionFile)
                {
                    log?.Invoke("WARN", "addresses", $"Failed to load '{file}': {ex.Message}");
                }
            }
        }

        return fallback;
    }

    /// <summary>Parses a JSON address library document conforming to <c>address-library.schema.json</c>.</summary>
    public static JsonAddressLibrary Parse(
        string json,
        nint? runtimeImageBase = null,
        string? executableSha256 = null) =>
        Parse(json, runtimeImageBase, executableSha256, bridge: null);

    /// <summary>
    /// Parses a JSON address library document conforming to <c>address-library.schema.json</c>,
    /// binding <paramref name="bridge"/> for live symbol resolution when non-null.
    /// </summary>
    public static JsonAddressLibrary Parse(
        string json,
        nint? runtimeImageBase,
        string? executableSha256,
        INativeBridge? bridge)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        using JsonDocument doc = JsonDocument.Parse(json, DocumentOptions);
        return Parse(doc.RootElement, runtimeImageBase, executableSha256, ReadKnownBuilds(doc.RootElement), bridge);
    }

    private static JsonAddressLibrary Parse(
        JsonElement root,
        nint? runtimeImageBase,
        string? executableSha256,
        List<KnownBuildRecord> builds,
        INativeBridge? bridge = null)
    {
        if (root.TryGetProperty("schemaVersion", out JsonElement sv) && sv.ValueKind == JsonValueKind.Number && sv.GetInt32() != 1)
        {
            throw new FormatException($"Unsupported address library schemaVersion {sv.GetInt32()}; expected 1.");
        }

        string gameVersion = root.TryGetProperty("gameVersion", out JsonElement gv) && gv.ValueKind == JsonValueKind.String
            ? gv.GetString() ?? "unknown"
            : "unknown";

        ClientBuildId buildId = gameVersion switch
        {
            "3.29.3d" => ClientBuildId.Build3293d,
            "3.29.3c" => ClientBuildId.Build3293c,
            _ => ClientBuildId.Unknown,
        };

        ulong nominalBase = NativeShimConstants.NominalImageBase;
        if (root.TryGetProperty("imageBase", out JsonElement ib) && ib.ValueKind == JsonValueKind.String)
        {
            ParseHexUInt64(ib.GetString(), out nominalBase);
        }

        nint effectiveBase = runtimeImageBase ?? unchecked((nint)nominalBase);

        var entries = new List<AddressEntry>();
        if (root.TryGetProperty("symbols", out JsonElement symsElem) && symsElem.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement s in symsElem.EnumerateArray())
            {
                string name = GetOptString(s, "name")
                    ?? throw new FormatException("Address library symbol is missing required 'name'.");
                string category = GetOptString(s, "category") ?? "unknown";
                string kind = GetOptString(s, "kind") ?? "code";
                string status = GetOptString(s, "status") ?? "unverified";
                string? expectedBytes = GetOptString(s, "expectedBytes");
                string? source = GetOptString(s, "source");
                string? signature = GetOptString(s, "signature");

                ulong? rva = null;
                if (s.TryGetProperty("rva", out JsonElement rvaElem))
                {
                    if (rvaElem.ValueKind == JsonValueKind.String && ParseHexUInt64(rvaElem.GetString(), out ulong parsedHex))
                    {
                        rva = parsedHex;
                    }
                    else if (rvaElem.ValueKind == JsonValueKind.Number)
                    {
                        rva = rvaElem.GetUInt64();
                    }
                }

                entries.Add(new AddressEntry(name, rva, category, status, expectedBytes, SourceDoc: source, Signature: signature, Kind: kind));
            }
        }

        var offsets = new List<StructOffsetEntry>();
        if (root.TryGetProperty("offsets", out JsonElement offElem) && offElem.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement o in offElem.EnumerateArray())
            {
                string name = GetOptString(o, "name") ?? string.Empty;
                string structName = GetOptString(o, "struct") ?? string.Empty;
                ulong offset = 0;
                if (o.TryGetProperty("offset", out JsonElement ov) && ov.ValueKind == JsonValueKind.String)
                {
                    ParseHexUInt64(ov.GetString(), out offset);
                }

                string type = GetOptString(o, "type") ?? string.Empty;
                string status = GetOptString(o, "status") ?? "unverified";
                offsets.Add(new StructOffsetEntry(name, structName, offset, type, status, GetOptString(o, "notes"), GetOptString(o, "source")));
            }
        }

        var constants = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("constants", out JsonElement constElem) && constElem.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in constElem.EnumerateObject())
            {
                constants[prop.Name] = prop.Value.ValueKind == JsonValueKind.String
                    ? prop.Value.GetString() ?? string.Empty
                    : prop.Value.GetRawText();
            }
        }

        string? effectiveSha = executableSha256 ?? builds.FirstOrDefault()?.ExecutableSha256;
        return new JsonAddressLibrary(
            buildId, gameVersion, effectiveBase, entries, effectiveSha, offsets, constants, builds, bridge);
    }

    private static List<KnownBuildRecord> ReadKnownBuilds(JsonElement root)
    {
        var builds = new List<KnownBuildRecord>();
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("builds", out JsonElement records)
            || records.ValueKind != JsonValueKind.Array)
        {
            return builds;
        }

        string gameVersion = GetOptString(root, "gameVersion") ?? "unknown";
        foreach (JsonElement b in records.EnumerateArray())
        {
            int buildNum = b.TryGetProperty("buildNumber", out JsonElement bn) && bn.ValueKind == JsonValueKind.Number ? bn.GetInt32() : 0;
            string label = GetOptString(b, "label") ?? gameVersion;
            string sha = GetOptString(b, "executableSha256") ?? string.Empty;
            long size = b.TryGetProperty("executableSize", out JsonElement sz) && sz.ValueKind == JsonValueKind.Number ? sz.GetInt64() : 0;
            builds.Add(new KnownBuildRecord(buildNum, label, sha, size, GetOptString(b, "steamIndexSha256"), GetOptString(b, "source") ?? string.Empty));
        }

        return builds;
    }

    internal JsonAddressLibrary WithBridge(INativeBridge bridge) =>
        _bridge is not null
            ? this
            : new JsonAddressLibrary(
                Build, BuildVersion, ImageBase, _entries.Values, ExecutableSha256,
                _offsets.Values, _constants, _builds, bridge);

    /// <summary>Returns <c>true</c> if any build record in this library matches <paramref name="sha256"/>.</summary>
    public bool MatchesExecutableSha256(string sha256)
    {
        if (string.IsNullOrWhiteSpace(sha256))
        {
            return false;
        }

        return _builds.Any(b => string.Equals(b.ExecutableSha256, sha256.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Attempts to retrieve a struct field offset entry by canonical name; same as <see cref="TryGetOffsetEntry"/>.</summary>
    public bool TryGetOffset(string offsetName, out StructOffsetEntry? offset) =>
        TryGetOffsetEntry(offsetName, out offset);

    /// <inheritdoc/>
    public bool TryGetOffsetEntry(string offsetName, [NotNullWhen(true)] out StructOffsetEntry? entry)
    {
        entry = null;
        return !string.IsNullOrWhiteSpace(offsetName) && _offsets.TryGetValue(offsetName, out entry);
    }

    /// <inheritdoc/>
    public bool TryGetOffset(string offsetName, out uint offset)
    {
        offset = 0;
        if (string.IsNullOrWhiteSpace(offsetName))
        {
            return false;
        }

        if (_offsetValues.TryGetValue(offsetName, out offset))
        {
            return true;
        }

        return _bridge is not null && _bridge.LookupOffset(offsetName, out offset);
    }

    /// <inheritdoc/>
    public bool TryGetIntConstant(string constantName, out long value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(constantName))
        {
            return false;
        }

        if (_constants.TryGetValue(constantName, out string? raw) && !string.IsNullOrWhiteSpace(raw))
        {
            string s = raw.Trim();
            if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                return long.TryParse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
            }

            if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
            {
                return true;
            }
        }

        if (_bridge is not null && _bridge.LookupConstant(constantName, out long iv, out string? sv, out bool isStr))
        {
            if (!isStr)
            {
                value = iv;
                return true;
            }

            if (!string.IsNullOrWhiteSpace(sv))
            {
                string s = sv.Trim();
                return s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                    ? long.TryParse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value)
                    : long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
            }
        }

        return false;
    }

    /// <inheritdoc/>
    public bool TryGetStringConstant(string constantName, out string value)
    {
        value = string.Empty;
        if (string.IsNullOrWhiteSpace(constantName))
        {
            return false;
        }

        if (_constants.TryGetValue(constantName, out string? raw))
        {
            value = raw;
            return true;
        }

        if (_bridge is not null && _bridge.LookupConstant(constantName, out long iv, out string? sv, out bool isStr))
        {
            value = isStr ? (sv ?? string.Empty) : iv.ToString(CultureInfo.InvariantCulture);
            return true;
        }

        return false;
    }

    /// <inheritdoc/>
    public bool VerifyExpectedBytes(string symbolName)
    {
        if (_bridge is null || string.IsNullOrWhiteSpace(symbolName))
        {
            return false;
        }

        if (!TryGetEntry(symbolName, out AddressEntry? entry) || entry is null ||
            string.IsNullOrWhiteSpace(entry.ExpectedBytes) ||
            !TryResolveAddress(symbolName, out nint addr))
        {
            return false;
        }

        return _bridge.VerifyExpectedBytes(addr, Services.PatternScanner.Compact(entry.ExpectedBytes));
    }

    /// <inheritdoc/>
    public bool VerifyExpectedBytes(nint address, string expectedBytesHex) =>
        _bridge is not null && address != nint.Zero && !string.IsNullOrWhiteSpace(expectedBytesHex) &&
        _bridge.VerifyExpectedBytes(address, Services.PatternScanner.Compact(expectedBytesHex));

    /// <inheritdoc/>
    public bool TryGetEntry(string symbolName, out AddressEntry? entry) =>
        _entries.TryGetValue(symbolName, out entry);

    /// <inheritdoc/>
    public bool TryResolveRva(string symbolName, out ulong rva)
    {
        rva = 0;
        if (!_entries.TryGetValue(symbolName, out AddressEntry? entry) || !entry.IsVerified || !entry.Rva.HasValue)
        {
            return false;
        }

        rva = entry.Rva.Value;
        return true;
    }

    /// <inheritdoc/>
    public bool TryResolveAddress(string symbolName, out nint address)
    {
        address = nint.Zero;
        if (!TryResolveRva(symbolName, out ulong rva))
        {
            return false;
        }

        address = unchecked((nint)((ulong)ImageBase + rva));
        return true;
    }

    /// <inheritdoc/>
    public nint ResolveAddress(string symbolName)
    {
        if (!_entries.TryGetValue(symbolName, out AddressEntry? entry))
        {
            throw new KeyNotFoundException($"Address library symbol '{symbolName}' does not exist for build {BuildVersion}.");
        }

        if (!entry.IsVerified || !entry.Rva.HasValue)
        {
            throw new InvalidOperationException(
                $"Address library symbol '{symbolName}' is not verified on build {BuildVersion} (status='{entry.Status}').");
        }

        return unchecked((nint)((ulong)ImageBase + entry.Rva.Value));
    }

    private static string? GetOptString(JsonElement elem, string prop) =>
        elem.TryGetProperty(prop, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool ParseHexUInt64(string? text, out ulong value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        string s = text.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            s = s[2..];
        }

        return ulong.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }
}
