using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using LocalExile.Client.Sdk.Addresses;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Sdk.Extend;
using LocalExile.Client.Sdk.Raw;

namespace LocalExile.Client.Sdk;

/// <summary>
/// Version constants and compatibility checks for the LECE (LocalExile Client Extender) Client SDK.
/// </summary>
public static class SdkVersion
{
    /// <summary>The current semantic version string of the Client SDK.</summary>
    public const string Current = "1.9.0";

    /// <summary>The current binary/envelope wire protocol version.</summary>
    public const int ProtocolVersion = 1;

    /// <summary>The parsed major.minor.patch version of the Client SDK.</summary>
    public static Version Parsed { get; } = new(1, 9, 0);

    /// <summary>
    /// Evaluates whether <see cref="Current"/> satisfies a simplified SemVer range string
    /// (supports <c>*</c>, exact versions, <c>^x.y.z</c>, <c>~x.y.z</c>, and comparators
    /// <c>&gt;=</c>, <c>&lt;=</c>, <c>&gt;</c>, <c>&lt;</c>, <c>=</c> separated by spaces or commas).
    /// </summary>
    /// <param name="versionRange">The requested SDK version range, or null/empty for any.</param>
    /// <returns><c>true</c> if the current SDK satisfies the range; otherwise <c>false</c>.</returns>
    public static bool IsCompatible(string? versionRange)
    {
        if (string.IsNullOrWhiteSpace(versionRange))
        {
            return true;
        }

        string trimmed = versionRange.Trim();
        if (trimmed is "*" or "any")
        {
            return true;
        }

        string[] clauses = trimmed.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string clause in clauses)
        {
            if (!EvaluateClause(clause))
            {
                return false;
            }
        }

        return true;
    }

    private static bool EvaluateClause(string clause)
    {
        if (string.Equals(clause, Current, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (clause.StartsWith(">=", StringComparison.Ordinal))
        {
            return TryParseCoreVersion(clause[2..], out Version? target) && Parsed >= target;
        }

        if (clause.StartsWith("<=", StringComparison.Ordinal))
        {
            return TryParseCoreVersion(clause[2..], out Version? target) && Parsed <= target;
        }

        if (clause.StartsWith('>'))
        {
            return TryParseCoreVersion(clause[1..], out Version? target) && Parsed > target;
        }

        if (clause.StartsWith('<'))
        {
            return TryParseCoreVersion(clause[1..], out Version? target) && Parsed < target;
        }

        if (clause.StartsWith('='))
        {
            string rest = clause[1..];
            if (string.Equals(rest, Current, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return TryParseCoreVersion(rest, out Version? target) && Parsed == target;
        }

        if (clause.StartsWith('^'))
        {
            if (!TryParseCoreVersion(clause[1..], out Version? target))
            {
                return false;
            }

            if (target.Major > 0)
            {
                return Parsed >= target && Parsed.Major == target.Major;
            }

            if (target.Minor > 0)
            {
                return Parsed >= target && Parsed.Major == 0 && Parsed.Minor == target.Minor;
            }

            return Parsed == target;
        }

        if (clause.StartsWith('~'))
        {
            if (!TryParseCoreVersion(clause[1..], out Version? target))
            {
                return false;
            }

            return Parsed >= target && Parsed.Major == target.Major && Parsed.Minor == target.Minor;
        }

        return TryParseCoreVersion(clause, out Version? exact) && Parsed == exact;
    }

    private static bool TryParseCoreVersion(string text, [NotNullWhen(true)] out Version? version)
    {
        string core = text.Trim();
        int dash = core.IndexOf('-');
        if (dash >= 0)
        {
            core = core[..dash];
        }

        int plus = core.IndexOf('+');
        if (plus >= 0)
        {
            core = core[..plus];
        }

        string[] parts = core.Split('.');
        if (parts.Length == 1 && int.TryParse(parts[0], out int maj))
        {
            version = new Version(maj, 0, 0);
            return true;
        }

        if (parts.Length == 2 && int.TryParse(parts[0], out maj) && int.TryParse(parts[1], out int min))
        {
            version = new Version(maj, min, 0);
            return true;
        }

        if (parts.Length >= 3 && int.TryParse(parts[0], out maj) && int.TryParse(parts[1], out min) && int.TryParse(parts[2], out int pat))
        {
            version = new Version(maj, min, pat);
            return true;
        }

        version = null;
        return false;
    }
}

/// <summary>
/// Entry point implemented by every managed LocalExile client mod assembly.
/// </summary>
public interface IClientMod
{
    /// <summary>
    /// Called once on the game thread when the client host loads the mod.
    /// </summary>
    /// <param name="context">The scoped mod context providing engine, extend, networking, and raw services.</param>
    void Load(IClientContext context);

    /// <summary>
    /// Optional callback invoked before the host disposes tracked resources and unloads the mod's load context.
    /// </summary>
    void Unload() { }
}

/// <summary>
/// Metadata describing a client mod, parsed from either a standalone client manifest or a LocalExile dual-side <c>mod.json</c>.
/// </summary>
/// <param name="Id">Unique lowercase mod identifier matching its folder name.</param>
/// <param name="Name">Human-readable display name.</param>
/// <param name="Version">Semantic version of the mod.</param>
/// <param name="Author">Mod author attribution.</param>
/// <param name="Description">Short one-sentence description.</param>
/// <param name="SdkVersionRange">Compatible <see cref="SdkVersion"/> range (for example <c>&gt;=0.1.0-poc &lt;0.2.0</c>).</param>
/// <param name="Assembly">Optional client DLL filename relative to the mod folder.</param>
/// <param name="PayloadDir">Optional loose client asset directory relative to the mod folder.</param>
/// <param name="Depends">Optional mod identifiers that must load before this mod.</param>
/// <param name="Replaces">Stock virtual paths overridden by this mod's overlays.</param>
/// <param name="RawAccess">Whether this mod explicitly requests access to <see cref="IRawMemory"/>.</param>
/// <param name="RawAccessJustification">Human-readable justification shown to players when <see cref="RawAccess"/> is <c>true</c>.</param>
/// <param name="PayloadHash">Optional SHA-256 digest of the managed client mod assembly DLL (<c>payloadHash</c>/<c>assemblyPayloadHash</c>/<c>assemblySha256</c>).</param>
/// <param name="Enabled">Whether the mod is enabled by default.</param>
/// <param name="BundleSha256">Optional SHA-256 digest of the packed client <c>.bundle.bin</c> asset archive (<c>bundleSha256</c>/<c>integrity.packageSha256</c>).</param>
/// <param name="DatPatches">Optional list of declarative <c>.datpatch.json</c> relative paths under the mod's client payload.</param>
public sealed record ClientModManifest(
    string Id,
    string Name,
    string Version,
    string Author = "",
    string Description = "",
    string SdkVersionRange = "*",
    string? Assembly = null,
    string? PayloadDir = null,
    IReadOnlyList<string>? Depends = null,
    IReadOnlyList<string>? Replaces = null,
    bool RawAccess = false,
    string? RawAccessJustification = null,
    string? PayloadHash = null,
    bool Enabled = true,
    string? BundleSha256 = null,
    IReadOnlyList<string>? DatPatches = null)
{
    /// <summary>Optional display names by language tag (for example <c>zh-Hans</c>); the upstream <see cref="Name"/> stays the default.</summary>
    public IReadOnlyDictionary<string, string>? LocalizedNames { get; init; }

    /// <summary>Optional descriptions by language tag (for example <c>zh-Hans</c>); the upstream <see cref="Description"/> stays the default.</summary>
    public IReadOnlyDictionary<string, string>? LocalizedDescriptions { get; init; }

    /// <summary>Optional soft dependency mod identifiers that load before this mod when present, without preventing load when absent (SDK 1.6.0+).</summary>
    public IReadOnlyList<string>? OptionalDepends { get; init; }

    /// <summary>Optional mod identifiers that are incompatible with this mod (SDK 1.6.0+).</summary>
    public IReadOnlyList<string>? Conflicts { get; init; }

    /// <summary>Optional ordering hints requesting this mod to load after the listed mod identifiers when present (SDK 1.6.0+).</summary>
    public IReadOnlyList<string>? LoadAfter { get; init; }

    /// <summary>Optional ordering hints requesting this mod to load before the listed mod identifiers when present (SDK 1.6.0+).</summary>
    public IReadOnlyList<string>? LoadBefore { get; init; }

    /// <summary>Gets the non-null dependency list.</summary>
    public IReadOnlyList<string> EffectiveDepends => Depends ?? [];

    /// <summary>Gets the non-null list of replaced stock paths.</summary>
    public IReadOnlyList<string> EffectiveReplaces => Replaces ?? [];

    /// <summary>Gets the non-null list of declarative <c>.datpatch.json</c> paths.</summary>
    public IReadOnlyList<string> EffectiveDatPatches => DatPatches ?? [];

    /// <summary>Factories to register while this mod is loaded.</summary>
    public IReadOnlyList<ActionAliasDeclaration> ActionAliases { get; init; } = [];

    /// <summary>Optional declarative loading-screen pools declared in <c>mod.json</c>.</summary>
    public LoadingScreenManifestConfig? LoadingScreens { get; init; }

    /// <summary>Gets the non-null optional dependency list.</summary>
    public IReadOnlyList<string> EffectiveOptionalDepends => OptionalDepends ?? [];

    /// <summary>Gets the non-null conflicting mod id list.</summary>
    public IReadOnlyList<string> EffectiveConflicts => Conflicts ?? [];

    /// <summary>Gets the non-null <c>loadAfter</c> ordering hint list.</summary>
    public IReadOnlyList<string> EffectiveLoadAfter => LoadAfter ?? [];

    /// <summary>Gets the non-null <c>loadBefore</c> ordering hint list.</summary>
    public IReadOnlyList<string> EffectiveLoadBefore => LoadBefore ?? [];

    /// <summary>
    /// Reads and parses a <see cref="ClientModManifest"/> from a JSON file on disk.
    /// </summary>
    /// <param name="path">Path to the manifest JSON file.</param>
    /// <returns>The parsed manifest.</returns>
    public static ClientModManifest LoadFromFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Parse(File.ReadAllText(path));
    }

    /// <summary>
    /// Parses a <see cref="ClientModManifest"/> from JSON, supporting both flat client manifests and
    /// LocalExile dual-side <c>mod.json</c> files containing a <c>nativeClient</c> object.
    /// </summary>
    /// <param name="json">JSON document content.</param>
    /// <returns>The parsed manifest.</returns>
    public static ClientModManifest Parse(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        using JsonDocument doc = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip,
        });

        JsonElement root = doc.RootElement;
        bool hasNativeClient = root.TryGetProperty("nativeClient", out JsonElement nc) && nc.ValueKind == JsonValueKind.Object;
        JsonElement clientSection = hasNativeClient ? nc : root;

        string id = GetString(root, "id") ?? GetString(clientSection, "id")
            ?? throw new FormatException("Client mod manifest is missing required property 'id'.");
        string name = GetString(root, "name") ?? id;
        string version = GetString(root, "version") ?? "0.0.0";
        string author = GetString(root, "author") ?? string.Empty;
        string description = GetString(root, "description") ?? string.Empty;
        IReadOnlyDictionary<string, string> localizedNames = ReadLocalizedStrings(root, "localizedNames");
        IReadOnlyDictionary<string, string> localizedDescriptions = ReadLocalizedStrings(root, "localizedDescriptions");
        string sdkRange = GetString(clientSection, "sdkVersionRange")
            ?? GetString(root, "sdkVersionRange")
            ?? "*";
        // For dual-side manifests (nativeClient present), root "assembly" is the server DLL; never fall back to it for the client half.
        string? assembly = GetString(clientSection, "assembly");
        string? payloadDir = GetString(clientSection, "payloadDir") ?? GetString(root, "payloadDir");
        IReadOnlyList<string> depends;
        if (hasNativeClient && TryGetStringList(clientSection, "depends", out List<string> clientDepends))
        {
            depends = clientDepends;
        }
        else
        {
            List<string> rootDepends = GetStringList(root, "depends");
            if (hasNativeClient)
            {
                rootDepends.RemoveAll(d => string.Equals(d, "Game", StringComparison.OrdinalIgnoreCase));
            }

            depends = rootDepends;
        }

        List<string> replaces = GetStringList(clientSection, "replaces");
        if (replaces.Count == 0)
        {
            replaces = GetStringList(root, "replaces");
        }

        bool rawAccess = GetBool(clientSection, "rawAccess") ?? GetBool(root, "rawAccess") ?? false;
        string? rawJustification = GetString(clientSection, "rawAccessJustification")
            ?? GetString(root, "rawAccessJustification");
        string? payloadHash = GetString(clientSection, "payloadHash")
            ?? GetString(clientSection, "assemblyPayloadHash")
            ?? GetString(clientSection, "assemblySha256")
            ?? GetString(root, "payloadHash")
            ?? GetString(root, "assemblyPayloadHash")
            ?? GetString(root, "assemblySha256");

        string? bundleSha256 = GetString(clientSection, "bundleSha256")
            ?? GetString(root, "bundleSha256");
        if (bundleSha256 is null
            && clientSection.TryGetProperty("integrity", out JsonElement integrityElem)
            && integrityElem.ValueKind == JsonValueKind.Object)
        {
            bundleSha256 = GetString(integrityElem, "packageSha256");
        }
        List<string> datPatches = GetStringList(clientSection, "datPatches");
        if (datPatches.Count == 0)
        {
            datPatches = GetStringList(root, "datPatches");
        }

        IReadOnlyList<string> optionalDepends = ReadModIdList(root, clientSection, hasNativeClient, "optionalDepends");
        IReadOnlyList<string> conflicts = ReadModIdList(root, clientSection, hasNativeClient, "conflicts");
        IReadOnlyList<string> loadAfter = ReadModIdList(root, clientSection, hasNativeClient, "loadAfter");
        IReadOnlyList<string> loadBefore = ReadModIdList(root, clientSection, hasNativeClient, "loadBefore");

        bool enabled = (GetBool(root, "enabled") ?? true) && (GetBool(clientSection, "enabled") ?? true);

        ActionAliasDeclaration[] actionAliases = [];
        if (TryGetPropertyIgnoreCase(clientSection, "actionAliases", out JsonElement aliasesElement))
        {
            actionAliases = aliasesElement.Deserialize<ActionAliasDeclaration[]>(s_caseInsensitiveJson) is { } parsed &&
                            parsed.All(a => a is not null)
                ? parsed
                : throw new JsonException("actionAliases requires an array of non-null objects.");
        }

        LoadingScreenManifestConfig? loadingScreens = null;
        if (TryGetPropertyIgnoreCase(clientSection, "loadingScreens", out JsonElement lsElement) ||
            (hasNativeClient && TryGetPropertyIgnoreCase(root, "loadingScreens", out lsElement)))
        {
            loadingScreens = ParseLoadingScreens(lsElement);
        }

        return new ClientModManifest(
            Id: id,
            Name: name,
            Version: version,
            Author: author,
            Description: description,
            SdkVersionRange: sdkRange,
            Assembly: assembly,
            PayloadDir: payloadDir,
            Depends: depends,
            Replaces: replaces,
            RawAccess: rawAccess,
            RawAccessJustification: rawJustification,
            PayloadHash: payloadHash,
            Enabled: enabled,
            BundleSha256: bundleSha256,
            DatPatches: datPatches)
        {
            ActionAliases = actionAliases,
            LoadingScreens = loadingScreens,
            OptionalDepends = optionalDepends,
            Conflicts = conflicts,
            LoadAfter = loadAfter,
            LoadBefore = loadBefore,
            LocalizedNames = localizedNames,
            LocalizedDescriptions = localizedDescriptions,
        };
    }

    private static LoadingScreenManifestConfig ParseLoadingScreens(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("loadingScreens must be a JSON object.");
        }

        List<string>? globalPool = null;
        if (TryGetPropertyIgnoreCase(element, "globalPool", out JsonElement gpElem))
        {
            globalPool = ParseNonNullStringArray(gpElem, "loadingScreens.globalPool");
        }

        Dictionary<string, IReadOnlyList<string>>? byAreaId = null;
        if (TryGetPropertyIgnoreCase(element, "byAreaId", out JsonElement areaElem))
        {
            if (areaElem.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException("loadingScreens.byAreaId must be a JSON object.");
            }

            byAreaId = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonProperty prop in areaElem.EnumerateObject())
            {
                string key = prop.Name.Trim();
                if (string.IsNullOrWhiteSpace(key))
                {
                    continue;
                }

                byAreaId[key] = ParseNonNullStringArray(prop.Value, $"loadingScreens.byAreaId.{key}");
            }
        }

        Dictionary<int, IReadOnlyList<string>>? byAct = null;
        if (TryGetPropertyIgnoreCase(element, "byAct", out JsonElement actElem))
        {
            if (actElem.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException("loadingScreens.byAct must be a JSON object.");
            }

            byAct = new Dictionary<int, IReadOnlyList<string>>();
            foreach (JsonProperty prop in actElem.EnumerateObject())
            {
                if (!int.TryParse(
                        prop.Name.Trim(),
                        System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture,
                        out int act))
                {
                    throw new JsonException($"loadingScreens.byAct key '{prop.Name}' must be an integer act number.");
                }

                byAct[act] = ParseNonNullStringArray(prop.Value, $"loadingScreens.byAct.{act}");
            }
        }

        LoadingScreenSelectionMode mode = LoadingScreenSelectionMode.Random;
        if (TryGetPropertyIgnoreCase(element, "mode", out JsonElement modeElem))
        {
            if (modeElem.ValueKind == JsonValueKind.String)
            {
                string? rawMode = modeElem.GetString()?.Trim();
                if (string.Equals(rawMode, "random", StringComparison.OrdinalIgnoreCase))
                {
                    mode = LoadingScreenSelectionMode.Random;
                }
                else if (string.Equals(rawMode, "sequential", StringComparison.OrdinalIgnoreCase))
                {
                    mode = LoadingScreenSelectionMode.Sequential;
                }
                else
                {
                    throw new JsonException(
                        $"loadingScreens.mode '{rawMode}' is invalid (expected 'random' or 'sequential').");
                }
            }
            else if (modeElem.ValueKind == JsonValueKind.Number
                && modeElem.TryGetInt32(out int modeInt)
                && Enum.IsDefined(typeof(LoadingScreenSelectionMode), modeInt))
            {
                mode = (LoadingScreenSelectionMode)modeInt;
            }
            else
            {
                throw new JsonException("loadingScreens.mode must be 'random' or 'sequential'.");
            }
        }

        bool overrideStock = true;
        if (TryGetPropertyIgnoreCase(element, "overrideStock", out JsonElement overrideElem))
        {
            if (overrideElem.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                throw new JsonException("loadingScreens.overrideStock must be a boolean.");
            }

            overrideStock = overrideElem.GetBoolean();
        }

        int priority = 0;
        if (TryGetPropertyIgnoreCase(element, "priority", out JsonElement prioElem))
        {
            if (prioElem.ValueKind != JsonValueKind.Number || !prioElem.TryGetInt32(out priority))
            {
                throw new JsonException("loadingScreens.priority must be an integer.");
            }
        }

        return new LoadingScreenManifestConfig
        {
            GlobalPool = globalPool,
            ByAreaId = byAreaId,
            ByAct = byAct,
            Mode = mode,
            OverrideStock = overrideStock,
            Priority = priority,
        };
    }

    private static List<string> ParseNonNullStringArray(JsonElement element, string fieldName)
    {
        if (element.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException($"{fieldName} must be an array of strings.");
        }

        var result = new List<string>();
        foreach (JsonElement item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                throw new JsonException($"{fieldName} entries must be strings.");
            }

            string? val = item.GetString();
            if (!string.IsNullOrWhiteSpace(val))
            {
                result.Add(val.Trim());
            }
        }

        return result;
    }

    private static Dictionary<string, string> ReadLocalizedStrings(JsonElement root, string propertyName)
    {
        if (!TryGetPropertyIgnoreCase(root, propertyName, out JsonElement element) || element.ValueKind != JsonValueKind.Object)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (JsonProperty prop in element.EnumerateObject())
        {
            string key = prop.Name.Trim();
            if (prop.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(key))
            {
                string? value = prop.Value.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    result[key] = value;
                }
            }
        }

        return result;
    }

    /// <summary>Returns the localized display name for a language tag, or the upstream English name when absent.</summary>
    public string DisplayNameFor(string? language) => LocalizedName(language) ?? Name;

    /// <summary>Returns the localized description for a language tag, or the upstream English description when absent.</summary>
    public string DescriptionFor(string? language) => LocalizedDescription(language) ?? Description;

    /// <summary>
    /// Looks up a localized display name by exact tag, then by canonical Simplified Chinese tag
    /// (<c>zh-Hans</c> for <c>zh-Hans-*</c>, <c>zh-CN</c> and <c>zh-SG</c>), then by a non-Chinese language prefix,
    /// without changing the upstream name.
    /// </summary>
    public string? LocalizedName(string? language) => LookupLocalized(LocalizedNames, language);

    /// <summary>
    /// Looks up a localized description by exact tag, then by canonical Simplified Chinese tag
    /// (<c>zh-Hans</c> for <c>zh-Hans-*</c>, <c>zh-CN</c> and <c>zh-SG</c>), then by a non-Chinese language prefix,
    /// without changing the upstream description.
    /// </summary>
    public string? LocalizedDescription(string? language) => LookupLocalized(LocalizedDescriptions, language);

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="language"/> matches the strict Simplified Chinese
    /// BCP-47 allowlist (<c>zh-Hans</c>, <c>zh-Hans-*</c>, <c>zh-CN</c>, or <c>zh-SG</c>).
    /// Traditional Chinese tags (<c>zh-Hant</c>, <c>zh-TW</c>, <c>zh-HK</c>, <c>zh-MO</c>), POSIX underscore
    /// tags, and trailing hyphens (<c>zh-Hans-</c>) return <see langword="false"/>.
    /// </summary>
    public static bool IsSimplifiedChineseLanguageTag(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
        {
            return false;
        }

        string tag = language.Trim();
        return tag.Equals("zh-Hans", StringComparison.OrdinalIgnoreCase)
            || (tag.Length > "zh-Hans-".Length && tag.StartsWith("zh-Hans-", StringComparison.OrdinalIgnoreCase))
            || tag.Equals("zh-CN", StringComparison.OrdinalIgnoreCase)
            || tag.Equals("zh-SG", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Looks up a localized value by exact tag, then by canonical Simplified Chinese tag
    /// (<c>zh-Hans</c> for <c>zh-Hans-*</c>, <c>zh-CN</c> and <c>zh-SG</c>), then by a non-Chinese language prefix.
    /// Traditional Chinese and other <c>zh-*</c> locales are not mapped onto Simplified Chinese or the bare <c>zh</c> key.
    /// </summary>
    private static string? LookupLocalized(IReadOnlyDictionary<string, string>? values, string? language)
    {
        if (values is null || values.Count == 0 || string.IsNullOrWhiteSpace(language))
        {
            return null;
        }

        string tag = language.Trim();
        if (values.TryGetValue(tag, out string? exact))
        {
            return exact;
        }

        if (IsSimplifiedChineseLanguageTag(tag) && values.TryGetValue("zh-Hans", out string? hans))
        {
            return hans;
        }

        int dash = tag.IndexOf('-');
        if (dash > 0
            && !tag.StartsWith("zh-", StringComparison.OrdinalIgnoreCase)
            && values.TryGetValue(tag[..dash], out string? prefix))
        {
            return prefix;
        }

        return null;
    }

    private static List<string> ReadModIdList(JsonElement root, JsonElement clientSection, bool hasNativeClient, string propertyName)
    {
        if (hasNativeClient && TryGetStringList(clientSection, propertyName, out List<string> clientList))
        {
            clientList.RemoveAll(d => string.IsNullOrWhiteSpace(d) || string.Equals(d, "Game", StringComparison.OrdinalIgnoreCase));
            return clientList;
        }

        List<string> rootList = GetStringList(root, propertyName);
        if (hasNativeClient)
        {
            rootList.RemoveAll(d => string.IsNullOrWhiteSpace(d) || string.Equals(d, "Game", StringComparison.OrdinalIgnoreCase));
        }

        return rootList;
    }

    private static readonly JsonSerializerOptions s_caseInsensitiveJson = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private static bool TryGetPropertyIgnoreCase(JsonElement element, string propertyName, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in element.EnumerateObject())
            {
                if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static string? GetString(JsonElement element, string propertyName)
    {
        foreach (JsonProperty prop in element.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase)
                && prop.Value.ValueKind == JsonValueKind.String)
            {
                return prop.Value.GetString();
            }
        }

        return null;
    }

    private static bool? GetBool(JsonElement element, string propertyName)
    {
        foreach (JsonProperty prop in element.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase)
                && (prop.Value.ValueKind == JsonValueKind.True || prop.Value.ValueKind == JsonValueKind.False))
            {
                return prop.Value.GetBoolean();
            }
        }

        return null;
    }

    private static bool TryGetStringList(JsonElement element, string propertyName, out List<string> values)
    {
        foreach (JsonProperty prop in element.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase)
                && prop.Value.ValueKind == JsonValueKind.Array)
            {
                values = [];
                foreach (JsonElement item in prop.Value.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { } text)
                    {
                        values.Add(text);
                    }
                }

                return true;
            }
        }

        values = [];
        return false;
    }

    private static List<string> GetStringList(JsonElement element, string propertyName) =>
        TryGetStringList(element, propertyName, out List<string> values) ? values : [];
}

/// <summary>
/// Per-mod host context passed to <see cref="IClientMod.Load"/>.
/// </summary>
public interface IClientContext
{
    /// <summary>Action aliases and lifecycle callbacks scoped to this mod.</summary>
    IActionRegistry Actions => Game.Actions;

    /// <summary>Client animation and projectile policies scoped to this mod.</summary>
    IActionPresentationService ActionPresentation => Game.ActionPresentation;

    /// <summary>The parsed manifest for this client mod.</summary>
    ClientModManifest Manifest { get; }

    /// <summary>The root directory on disk containing this mod's files.</summary>
    string ModDirectory { get; }

    /// <summary>
    /// Writable persistent data directory scoped to this mod (<c>&lt;ModsRoot&gt;/.data/&lt;modId&gt;/</c>),
    /// stored outside <see cref="ModDirectory"/> so mod upgrades never overwrite user data or settings (SDK 1.6.0+).
    /// </summary>
    string ModDataDirectory => Path.Combine(ModDirectory, ".data");

    /// <summary>
    /// Per-mod persistent settings service backed by <c>settings.json</c> defaults and <c>&lt;ModDataDirectory&gt;/user-settings.json</c> (SDK 1.6.0+).
    /// </summary>
    IModSettingsService Settings => NullModSettingsService.Instance;

    /// <summary>Mod-to-mod service registry for typed and ALC-safe JSON IPC contracts (SDK 1.6.0+).</summary>
    IServiceRegistry Services => Game.Services;

    /// <summary>ALC-safe mod-to-mod publish/subscribe event bus (SDK 1.6.0+).</summary>
    IModEventBus Events => Game.Events;

    /// <summary>Structured mod registry exposing loaded mod metadata, health/fault diagnostics, and profiler stats (SDK 1.6.0+).</summary>
    IModRegistryService Mods => Game.Mods;

    /// <summary>Atlas cluster jewel extension registration service.</summary>
    IAtlasExtensionService AtlasExtensions => Game.AtlasExtensions;

    /// <summary>ALC-safe state preservation bag retained across hot reloads of this mod (SDK 1.6.0+).</summary>
    IModReloadState ReloadState => NullModReloadState.Instance;

    /// <summary>The active Client SDK version string.</summary>
    string SdkVersion { get; }

    /// <summary>Structured logger scoped to this mod's identifier.</summary>
    IModLogger Logger { get; }

    /// <summary>Game-thread work queue scheduler.</summary>
    IModScheduler Scheduler { get; }

    /// <summary>The build-matched address library for the running 3.29 client.</summary>
    IAddressLibrary Addresses { get; }

    /// <summary>High-level engine and script-extender services.</summary>
    IGameServices Game { get; }

    /// <summary>Typed bidirectional networking channel scoped to this mod's id.</summary>
    INetChannel Net { get; }

    /// <summary>
    /// Low-level memory, hook, and native call surface.
    /// Accessing this property throws <see cref="RawAccessDeniedException"/> unless
    /// <see cref="ClientModManifest.RawAccess"/> is <c>true</c>.
    /// </summary>
    /// <exception cref="RawAccessDeniedException">Thrown when the mod manifest does not declare <c>rawAccess: true</c>.</exception>
    IRawMemory Raw { get; }

    /// <summary>
    /// Registers an <see cref="IDisposable"/> handle owned by this mod so the host disposes it automatically on unload or reload.
    /// </summary>
    /// <param name="resource">The resource to track.</param>
    void TrackDisposable(IDisposable resource);
}

/// <summary>
/// Aggregate surface exposing all engine wrappers and script-extender registries.
/// </summary>
public interface IGameServices
{
    /// <summary>Action aliases and lifecycle callbacks scoped to this mod.</summary>
    IActionRegistry Actions => throw new NotSupportedException();

    /// <summary>Client animation and projectile policies scoped to this mod.</summary>
    IActionPresentationService ActionPresentation => throw new NotSupportedException();

    /// <summary>Native UI window and control bridge.</summary>
    IUiService Ui { get; }

    /// <summary>System clipboard UTF-8/UTF-16 text service.</summary>
    IClipboardService Clipboard { get; }

    /// <summary>Client chat command and S→C chat interceptor service.</summary>
    IChatService Chat { get; }

    /// <summary>Virtual, loose-directory, and bundle file overlay service.</summary>
    IFileOverlayService Files { get; }

    /// <summary>GEAL script invocation, validation, and built-in enumeration service.</summary>
    IScriptService Scripts { get; }

    /// <summary>FMOD Studio event and <c>.ogg</c> audio playback service.</summary>
    IAudioService Audio { get; }

    /// <summary>Client stat reader and display-only local stat writer.</summary>
    IStatsService Stats { get; }

    /// <summary>Current area world object inspection, client-only object spawning, and effects.</summary>
    IWorldService World { get; }

    /// <summary>Client frame, area, and connection lifecycle events.</summary>
    IGameLifecycle Lifecycle { get; }

    /// <summary>In-game and pre-game screen/panel state, active stash tab metadata, and managed auto-flow toolbar slots.</summary>
    IScreensService Screens { get; }

    /// <summary>Low-level suppressible keyboard/mouse hooks, text-input focus detection, and centralized keybind registry.</summary>
    IInputService Input { get; }

    /// <summary>Hovered UI control, hovered inventory item, and cursor-held/use-mode item inspection service.</summary>
    IHoverService Hover { get; }

    /// <summary>NativeMods-owned HUD toast notification overlay service anchored to <see cref="ScreenSlot.HudTopRight"/>.</summary>
    IToastService Toasts { get; }

    /// <summary>Pre-game character creation option injection (<c>C→S 0x12</c>) and creation result (<c>S→C 0x13</c>) service.</summary>
    IPreGameService PreGame { get; }

    /// <summary>Client item-filter visibility, style inspection, on-demand evaluation, and reload service.</summary>
    IItemFilterService ItemFilter { get; }

    /// <summary>Live camera projection, world-to-screen coordinate transform, and zoom override service.</summary>
    ICameraService Camera { get; }

    /// <summary>Stock item tooltip augmentation and custom anchored mod tooltip overlay service.</summary>
    ITooltipService Tooltips { get; }

    /// <summary>Ctrl+Click custom stash affinity routing and stock affinity bitset extension service.</summary>
    IStashAffinityService StashAffinity { get; }

    /// <summary>Extended 32-bit stack deserialization (&gt; 65,535), millions stack formatting, and per-entity stack size override service.</summary>
    IStackExtensionService StackExtension { get; }

    /// <summary>Registry for extending the GEAL VM with custom built-in functions.</summary>
    IGealBuiltinRegistry GealBuiltins { get; }

    /// <summary>Registry for extending the UI parser with custom control types.</summary>
    IUiControlRegistry UiControls { get; }

    /// <summary>Registry for registering custom per-area client rulesets (0x2c9/0x2ca).</summary>
    IRulesetRegistry Rulesets { get; }

    /// <summary>Registry for custom reserved network opcode handlers (0x2fc+).</summary>
    IOpcodeRegistry Opcodes { get; }

    /// <summary>Registry for append-only content declarations (dat rows, item bases, world objects, overlays).</summary>
    IContentRegistry Content { get; }

    /// <summary>Generic Dear ImGui + ImPlot in-game overlay and shared Mod-Tab Hub service (SDK 1.5.0+).</summary>
    IOverlayService Overlay => NullOverlayService.Instance;

    /// <summary>Mod-to-mod service registry for typed and ALC-safe JSON IPC contracts (SDK 1.6.0+).</summary>
    IServiceRegistry Services => NullServiceRegistry.Instance;

    /// <summary>ALC-safe mod-to-mod publish/subscribe event bus (SDK 1.6.0+).</summary>
    IModEventBus Events => NullModEventBus.Instance;

    /// <summary>Structured mod registry exposing loaded mod metadata, health/fault diagnostics, and profiler stats (SDK 1.6.0+).</summary>
    IModRegistryService Mods => NullModRegistryService.Instance;

    /// <summary>Read-only runtime <c>.datc64</c>, <c>ClientStrings</c>, and active PoE language service (SDK 1.6.0+).</summary>
    IDatTableService DatTables => NullDatTableService.Instance;

    /// <summary>Inventory, stash tabs, and deep item inspection (mods, sockets, gems, defences) service (SDK 1.6.0+).</summary>
    IInventoryService Inventory => NullInventoryService.Instance;

    /// <summary>Live entity buffs, debuffs, and active flask tracking service (SDK 1.6.0+).</summary>
    IBuffsService Buffs => NullBuffsService.Instance;

    /// <summary>Player identity, class/ascendancy, death/respawn/level-up lifecycle, and actor skills/cooldowns service (SDK 1.6.0+).</summary>
    IPlayerService Player => NullPlayerService.Instance;

    /// <summary>Terrain walkability grid, elevation height, and world minimap icon service (SDK 1.6.0+).</summary>
    ITerrainService Terrain => NullTerrainService.Instance;

    /// <summary>Character and Atlas passive skill tree allocation and search highlight service (SDK 1.6.0+).</summary>
    IPassiveTreeService PassiveTree => NullPassiveTreeService.Instance;

    /// <summary>Custom Central Atlas beacons and counter plaques service (SDK 1.8.1+).</summary>
    IAtlasWidgetService AtlasWidgets => NullAtlasWidgetService.Instance;

    /// <summary>Native Atlas ascendancy wheels in the Atlas passive tree (unreleased, requires matching SDK, host and shim; 3.29.3d).</summary>
    IAtlasAscendancyService AtlasAscendancy => NullAtlasAscendancyService.Instance;

    /// <summary>Atlas cluster jewel extension registration service.</summary>
    IAtlasExtensionService AtlasExtensions => NullAtlasExtensionService.Instance;

    /// <summary>League category overrides for single parts of the client (SDK 1.9.0+).</summary>
    ILeagueCategoryService LeagueCategory => NullLeagueCategoryService.Instance;

    /// <summary>The Crucible Forge popup of the 3.21 league (unreleased).</summary>
    ICrucibleForgeService CrucibleForge => NullCrucibleForgeService.Instance;
    /// <summary>Custom loading-screen pools and dynamic area-transition resolvers.</summary>
    ILoadingScreenService LoadingScreens => NullLoadingScreenService.Instance;

    /// <summary>Read-only stock S→C / C→S packet and ruleset observer service (SDK 1.6.0+).</summary>
    IPacketObserverService PacketObserver => NullPacketObserverService.Instance;

    /// <summary>
    /// Raised once per game frame on the game thread with the elapsed frame delta in seconds.
    /// Convenience alias for <see cref="IGameLifecycle.Frame"/>.
    /// </summary>
    event Action<float>? Frame;
}

/// <summary>
/// Structured logger available to each client mod.
/// </summary>
public interface IModLogger
{
    /// <summary>Writes a diagnostic debug message.</summary>
    void Debug(string message);

    /// <summary>Writes an informational message.</summary>
    void Info(string message);

    /// <summary>Writes a warning message.</summary>
    void Warn(string message);

    /// <summary>Writes an error message with an optional exception.</summary>
    void Error(string message, Exception? exception = null);
}

/// <summary>
/// Marshals callbacks onto the game's main frame thread so UI, audio, stats, and native hooks obey the 3.29 threading contract.
/// </summary>
public interface IModScheduler
{
    /// <summary>Gets whether the calling thread is currently the game's main thread.</summary>
    bool IsOnGameThread { get; }

    /// <summary>Enqueues an action to run on the next game-thread frame drain (or immediately if already on the game thread).</summary>
    /// <param name="action">The callback to execute on the game thread.</param>
    void RunOnGameThread(Action action);

    /// <summary>Asynchronously executes an action on the game thread.</summary>
    /// <param name="action">The callback to execute on the game thread.</param>
    /// <param name="cancellationToken">Optional cancellation token.</param>
    Task RunOnGameThreadAsync(Action action, CancellationToken cancellationToken = default);

    /// <summary>Asynchronously evaluates a function on the game thread and returns its result.</summary>
    /// <typeparam name="T">The return type.</typeparam>
    /// <param name="func">The function to execute on the game thread.</param>
    /// <param name="cancellationToken">Optional cancellation token.</param>
    Task<T> RunOnGameThreadAsync<T>(Func<T> func, CancellationToken cancellationToken = default);

    /// <summary>
    /// Schedules <paramref name="action"/> to execute once on the game thread after <paramref name="delay"/> has elapsed (SDK 1.6.0+).
    /// Disposing the returned handle cancels the pending invocation.
    /// </summary>
    /// <param name="delay">Delay before executing <paramref name="action"/>.</param>
    /// <param name="action">Callback invoked on the game thread.</param>
    IDisposable RunAfter(TimeSpan delay, Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        var cts = new CancellationTokenSource();
        _ = Task.Delay(delay < TimeSpan.Zero ? TimeSpan.Zero : delay, cts.Token).ContinueWith(t =>
        {
            if (!t.IsCanceled && !cts.IsCancellationRequested)
            {
                RunOnGameThread(action);
            }
        }, TaskScheduler.Default);
        return cts;
    }

    /// <summary>
    /// Schedules <paramref name="action"/> to execute repeatedly on the game thread every <paramref name="interval"/> (SDK 1.6.0+).
    /// Disposing the returned handle stops future invocations.
    /// </summary>
    /// <param name="interval">Repeat interval (clamped to positive).</param>
    /// <param name="action">Callback invoked on the game thread.</param>
    IDisposable RunEvery(TimeSpan interval, Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        TimeSpan effective = interval <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(16) : interval;
        var cts = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(effective);
            try
            {
                while (await timer.WaitForNextTickAsync(cts.Token).ConfigureAwait(false))
                {
                    RunOnGameThread(action);
                }
            }
            catch (OperationCanceledException)
            {
            }
        });
        return cts;
    }

    /// <summary>
    /// Enqueues <paramref name="action"/> to execute on the next game-thread frame tick (never synchronously inline, even if called from the game thread) (SDK 1.6.0+).
    /// </summary>
    /// <param name="action">Callback invoked on the next game frame.</param>
    void NextFrame(Action action) => _ = RunOnGameThreadAsync(action);
}

/// <summary>
/// Exception thrown when a client mod attempts to access <see cref="IRawMemory"/> without declaring <c>rawAccess: true</c> in its manifest.
/// </summary>
public sealed class RawAccessDeniedException : UnauthorizedAccessException
{
    /// <summary>Gets the identifier of the mod that was denied raw access.</summary>
    public string ModId { get; }

    /// <summary>Creates a new <see cref="RawAccessDeniedException"/> for the given mod.</summary>
    /// <param name="modId">The mod identifier.</param>
    public RawAccessDeniedException(string modId)
        : base($"Client mod '{modId}' requested IRawMemory access without declaring 'rawAccess: true' in its manifest.")
    {
        ModId = modId;
    }
}
