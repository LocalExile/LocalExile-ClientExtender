using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LocalExile.Client.Host.Loading;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Client.Host.Services;

/// <summary>Rendering backend currently hosting the LECE Mod Configuration Menu.</summary>
public enum McmRenderMode
{
    /// <summary>MCM is closed.</summary>
    Closed = 0,

    /// <summary>MCM is rendered via the native DX12/Vulkan Dear ImGui overlay (<see cref="IOverlayService"/>).</summary>
    ImGui = 1,

    /// <summary>MCM is rendered via the native PoE <c>.ui</c> fallback panel (<see cref="IUiService"/>).</summary>
    NativeUiFallback = 2,
}

/// <summary>Setting widget kind rendered in the LECE Mod Configuration Menu.</summary>
public enum McmSettingKind
{
    /// <summary>Boolean toggle rendered as a checkbox.</summary>
    Bool = 0,

    /// <summary>Whole integer value rendered as an integer slider or step input.</summary>
    Integer = 1,

    /// <summary>Floating-point number rendered as a float slider or numeric input.</summary>
    Number = 2,

    /// <summary>UTF-8 string rendered as a text input.</summary>
    String = 3,

    /// <summary>Single-select option rendered as a dropdown combo box.</summary>
    Choice = 4,

    /// <summary>Multi-select option set rendered as per-option checkboxes.</summary>
    Choices = 5,

    /// <summary>Two-element <c>[low, high]</c> numeric interval rendered as linked low/high controls.</summary>
    Range = 6,

    /// <summary>Arbitrary structured JSON value (lists/maps/objects) rendered as an editable JSON input.</summary>
    Json = 7,
}

/// <summary>Single selectable option inside a <see cref="McmSettingKind.Choice"/> or <see cref="McmSettingKind.Choices"/> setting.</summary>
/// <param name="Value">Wire/persisted string value.</param>
/// <param name="Label">Human-readable label shown in the MCM UI.</param>
public sealed record McmChoiceOption(string Value, string Label);

/// <summary>Schema metadata for one editable setting displayed by <see cref="ModConfigMenuService"/>.</summary>
public sealed record McmSettingField(
    string Key,
    string Label,
    McmSettingKind Kind,
    JsonNode? DefaultValue = null,
    string? Description = null,
    string? Category = null,
    double? Min = null,
    double? Max = null,
    double? Step = null,
    string? Unit = null,
    string? Format = null,
    string? Applies = null,
    bool Advanced = false,
    bool IsIntegerRange = false,
    IReadOnlyList<McmChoiceOption>? Options = null,
    IReadOnlyDictionary<string, JsonNode?>? When = null,
    int? MinLength = null,
    int? MaxLength = null)
{
    /// <summary>Gets the non-null options list for choice/multi-choice fields.</summary>
    public IReadOnlyList<McmChoiceOption> EffectiveOptions => Options ?? [];
}

/// <summary>Parsed <c>settings.json</c> schema for a single mod or built-in host settings page.</summary>
public sealed record McmSettingsSchema(
    string ModId,
    string Title,
    IReadOnlyList<McmSettingField> Fields,
    IReadOnlyDictionary<string, string>? Renamed = null)
{
    /// <summary>Gets the non-null renamed-key migration map (old key → new key).</summary>
    public IReadOnlyDictionary<string, string> EffectiveRenamed =>
        Renamed ?? EmptyRenamed;

    private static readonly IReadOnlyDictionary<string, string> EmptyRenamed =
        new Dictionary<string, string>(StringComparer.Ordinal);
}

/// <summary>Read-only metadata snapshot describing one mod entry shown in the MCM sidebar.</summary>
public sealed record McmModEntry(
    string Id,
    string Name,
    string Version,
    string Author,
    string Description,
    string ModDirectory,
    string ModDataDirectory,
    int Generation,
    bool Enabled,
    bool IsDisabled,
    string? DisabledReason,
    int FaultCount,
    string? LastFaultMessage,
    IReadOnlyList<string> Depends,
    IReadOnlyList<string> OptionalDepends,
    IReadOnlyList<string> Conflicts,
    bool HasSettings,
    bool IsHostBuiltIn = false,
    double AvgFrameMicroseconds = 0.0,
    double PeakFrameMicroseconds = 0.0,
    double AvgOverlayMicroseconds = 0.0)
{
    /// <summary>Canonical (non-localized) mod name used alongside <see cref="Name"/> for search matching.</summary>
    public string? CanonicalName { get; init; }

    /// <summary>Canonical (non-localized) mod description used alongside <see cref="Description"/> for search matching.</summary>
    public string? CanonicalDescription { get; init; }
}

/// <summary>
/// Abstraction allowing <see cref="ModConfigMenuService"/> to read live mod metadata and read/save/reset
/// mod settings from either <c>IModRegistryService</c>/<c>IModSettingsService</c> or the default
/// <see cref="LoaderMcmHostAdapter"/> with zero duplicate state.
/// </summary>
public interface IMcmHostAdapter
{
    /// <summary>Returns snapshots of all mods (plus optional built-in host entry) to list in MCM.</summary>
    IReadOnlyList<McmModEntry> GetMods();

    /// <summary>Returns the parsed settings schema for <paramref name="modId"/>, or <c>null</c> if the mod declares no settings.</summary>
    McmSettingsSchema? GetSettingsSchema(string modId);

    /// <summary>Returns the current committed setting values (defaults merged with persisted user overrides) for <paramref name="modId"/>.</summary>
    IReadOnlyDictionary<string, JsonNode?> GetCommittedSettings(string modId);

    /// <summary>Validates, persists, and notifies listeners of updated setting values for <paramref name="modId"/>.</summary>
    void SaveSettings(string modId, IReadOnlyDictionary<string, JsonNode?> values);

    /// <summary>Resets all settings for <paramref name="modId"/> back to schema defaults, persists, and notifies listeners.</summary>
    void ResetSettings(string modId);

    /// <summary>Raised when the set of loaded mods or their status changes.</summary>
    event Action? ModsChanged;
}

/// <summary>Optional wiring options supplied when constructing <see cref="ModConfigMenuService"/> from <see cref="ClientHostRuntime"/>.</summary>
public sealed record McmServiceOptions
{
    /// <summary>Optional custom host adapter (for example backed by <c>IModRegistryService</c> + <c>IModSettingsService</c>).</summary>
    public IMcmHostAdapter? HostAdapter { get; init; }

    /// <summary>Optional provider returning the live native <c>EscapeMenu</c> root control while the pause menu is open.</summary>
    public Func<IUiControl?>? EscapeMenuControlProvider { get; init; }

    /// <summary>
    /// Optional composable text patch registrar matching <c>IFileOverlayService.RegisterTextPatch(virtualPath, patcher, priority)</c>.
    /// When <c>null</c>, falls back to reading stock <c>EscapeMenu.ui</c> and registering a virtual text overlay.
    /// </summary>
    public Func<string, Func<string, string>, int, IDisposable>? TextPatchRegistrar { get; init; }

    /// <summary>Optional <see cref="StartupChatBannerService"/> exposed as a live toggle inside the built-in LECE Host settings page.</summary>
    public StartupChatBannerService? StartupBanner { get; init; }

    /// <summary>Optional <c>Client/Mods</c> root directory used to resolve <c>.data/&lt;modId&gt;/user-settings.json</c>.</summary>
    public string? ModsRootDirectory { get; init; }

    /// <summary>Whether to automatically patch <c>Metadata/UI/InGameState/EscapeMenu.ui</c> on startup (default <c>true</c>).</summary>
    public bool InjectEscapeMenuButton { get; init; } = true;

    /// <summary>Whether to include the built-in <c>LECE Host</c> configuration entry in MCM (default <c>true</c> when <see cref="StartupBanner"/> is provided).</summary>
    public bool? IncludeHostSettingsEntry { get; init; }
}

/// <summary>
/// Pure, idempotent, multi-mod-safe <c>EscapeMenu.ui</c> text patcher that appends a native
/// <c>TEMPLATE_ESCAPE_BUTTON</c>-styled <c>Mods</c> button into <c>buttons_layout</c>.
/// </summary>
public static class EscapeMenuPatcher
{
    /// <summary>Primary PC Escape Menu virtual path in PoE 3.29.</summary>
    public const string EscapeMenuVirtualPath = "Metadata/UI/InGameState/EscapeMenu.ui";

    /// <summary>Alternate publisher Escape Menu virtual path in PoE 3.29.</summary>
    public const string HotCoolEscapeMenuVirtualPath = "Metadata/UI/InGameState/HotCoolEscapeMenu.ui";

    /// <summary>Control ID of the injected Escape Menu button.</summary>
    public const string ModsButtonId = "lece_mods_button";

    /// <summary>Canonical dot-separated control path inside <c>EscapeMenu.ui</c>.</summary>
    public const string ModsButtonControlPath = "escape_menu_inner.buttons_layout.lece_mods_button";

    /// <summary>Display text shown on the Pause Menu button.</summary>
    public const string ModsButtonLabel = "Mods";

    /// <summary>Optional host-UI caption; public ModsButtonLabel stays the upstream English const for API/ABI compatibility.</summary>
    public static string LocalizedModsButtonLabel => LeceText.T(ModsButtonLabel, "模组");

    private static readonly Regex ExistingModsButtonPattern = new(
        @"\bid\s*=\s*lece_mods_button\s*;",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex ButtonBeginPattern = new(
        @"^([ \t]*)begin\s+Button\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex BlockBeginPattern = new(
        @"^[ \t]*begin\s+\w+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex BlockEndPattern = new(
        @"^[ \t]*end\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex ControlIdPattern = new(
        @"\bid\s*=\s*([A-Za-z0-9_]+)\s*;",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// Returns <c>true</c> if <paramref name="uiText"/> already declares <see cref="ModsButtonId"/>.
    /// </summary>
    public static bool HasModsButton(string? uiText) =>
        !string.IsNullOrWhiteSpace(uiText) && ExistingModsButtonPattern.IsMatch(uiText);

    /// <summary>
    /// Inserts a native <c>TEMPLATE_ESCAPE_BUTTON</c>-styled <c>"Mods"</c> button into PoE 3.29's
    /// <c>EscapeMenu.ui</c> <c>buttons_layout</c> immediately after <c>options</c> (idempotent).
    /// </summary>
    /// <param name="stockUiText">Stock or previously-patched <c>EscapeMenu.ui</c> text.</param>
    /// <param name="buttonLabel">Optional button text override (defaults to <c>"Mods"</c>).</param>
    /// <returns>The patched <c>.ui</c> text preserving line endings and existing buttons.</returns>
    public static string PatchEscapeMenuUi(string stockUiText, string buttonLabel = ModsButtonLabel)
    {
        ArgumentNullException.ThrowIfNull(stockUiText);
        if (string.IsNullOrWhiteSpace(stockUiText) || HasModsButton(stockUiText))
        {
            return stockUiText;
        }

        string eol = stockUiText.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        string normalized = stockUiText.Replace("\r\n", "\n", StringComparison.Ordinal);
        string[] lines = normalized.Split('\n');

        string escapedLabel = SanitizeUiQuotedText(string.IsNullOrWhiteSpace(buttonLabel) ? ModsButtonLabel : buttonLabel);
        bool usesTemplate = stockUiText.Contains("TEMPLATE_ESCAPE_BUTTON", StringComparison.OrdinalIgnoreCase);

        int optionsEndLine = -1;
        string optionsIndent = "\t\t";

        int fallbackBeforeLine = -1;
        string fallbackBeforeIndent = "\t\t";

        int buttonsLayoutEndLine = -1;
        string buttonsLayoutIndent = "\t";

        int depth = 0;
        int buttonsLayoutDepth = -1;

        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            if (BlockBeginPattern.IsMatch(line))
            {
                depth++;
                if (ButtonBeginPattern.Match(line) is { Success: true } btnMatch)
                {
                    int blockStart = i;
                    int blockDepth = depth;
                    string indent = btnMatch.Groups[1].Value;
                    string? foundId = null;

                    int j = i + 1;
                    for (; j < lines.Length; j++)
                    {
                        if (BlockBeginPattern.IsMatch(lines[j]))
                        {
                            depth++;
                        }
                        else if (BlockEndPattern.IsMatch(lines[j]))
                        {
                            depth--;
                            if (depth < blockDepth)
                            {
                                break;
                            }
                        }
                        else if (foundId is null && ControlIdPattern.Match(lines[j]) is { Success: true } idMatch)
                        {
                            foundId = idMatch.Groups[1].Value;
                        }
                    }

                    if (j < lines.Length)
                    {
                        if (string.Equals(foundId, "options", StringComparison.OrdinalIgnoreCase))
                        {
                            optionsEndLine = j;
                            optionsIndent = indent;
                            break;
                        }

                        if (fallbackBeforeLine < 0 &&
                            (string.Equals(foundId, "option_shop_panel", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(foundId, "exit_to_login", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(foundId, "exit_to_character_selection", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(foundId, "exit_game", StringComparison.OrdinalIgnoreCase)))
                        {
                            fallbackBeforeLine = blockStart;
                            fallbackBeforeIndent = indent;
                        }

                        i = j;
                    }
                }
            }
            else if (BlockEndPattern.IsMatch(line))
            {
                if (depth == buttonsLayoutDepth)
                {
                    buttonsLayoutEndLine = i;
                    buttonsLayoutDepth = -1;
                }

                depth = Math.Max(0, depth - 1);
            }
            else if (buttonsLayoutDepth < 0 && ControlIdPattern.Match(line) is { Success: true } idMatch &&
                     string.Equals(idMatch.Groups[1].Value, "buttons_layout", StringComparison.OrdinalIgnoreCase))
            {
                buttonsLayoutDepth = depth;
                int wsLen = 0;
                while (wsLen < line.Length && (line[wsLen] == '\t' || line[wsLen] == ' '))
                {
                    wsLen++;
                }

                buttonsLayoutIndent = wsLen > 0 ? line[..wsLen] : "\t\t";
            }
        }

        string BuildButtonSnippet(string indent)
        {
            string innerIndent = indent.Contains('\t', StringComparison.Ordinal) ? indent + "\t" : indent + "    ";
            string header = usesTemplate
                ? $"{indent}begin Button based on TEMPLATE_ESCAPE_BUTTON"
                : $"{indent}begin Button";
            var sb = new StringBuilder();
            sb.Append(header).Append(eol);
            sb.Append(innerIndent).Append("id = ").Append(ModsButtonId).Append(';').Append(eol);
            if (!usesTemplate)
            {
                sb.Append(innerIndent).Append("height = 59;").Append(eol);
                sb.Append(innerIndent).Append("float = centre;").Append(eol);
                sb.Append(innerIndent).Append("margin = 0, 1, 0, 1;").Append(eol);
                if (LeceText.IsZh)
                {
                    sb.Append(innerIndent).Append("font = Fonts.NormalSC;").Append(eol);
                }
            }

            sb.Append(innerIndent).Append("width = 90%;").Append(eol);
            sb.Append(innerIndent).Append("text = \"").Append(escapedLabel).Append("\";").Append(eol);
            sb.Append(indent).Append("end");
            return sb.ToString();
        }

        var outputLines = new List<string>(lines.Length + 8);
        if (optionsEndLine >= 0)
        {
            for (int i = 0; i < lines.Length; i++)
            {
                outputLines.Add(lines[i]);
                if (i == optionsEndLine)
                {
                    outputLines.Add(string.Empty);
                    outputLines.Add(BuildButtonSnippet(optionsIndent));
                }
            }
        }
        else if (fallbackBeforeLine >= 0)
        {
            for (int i = 0; i < lines.Length; i++)
            {
                if (i == fallbackBeforeLine)
                {
                    outputLines.Add(BuildButtonSnippet(fallbackBeforeIndent));
                    outputLines.Add(string.Empty);
                }

                outputLines.Add(lines[i]);
            }
        }
        else if (buttonsLayoutEndLine >= 0)
        {
            for (int i = 0; i < lines.Length; i++)
            {
                if (i == buttonsLayoutEndLine)
                {
                    outputLines.Add(string.Empty);
                    outputLines.Add(BuildButtonSnippet(buttonsLayoutIndent));
                }

                outputLines.Add(lines[i]);
            }
        }
        else
        {
            return stockUiText;
        }

        return string.Join(eol, outputLines);
    }

    internal static string SanitizeUiQuotedText(string text) =>
        (text ?? string.Empty).Replace('"', '\'').Replace('\r', ' ').Replace('\n', ' ');
}

/// <summary>
/// Pure, collectible-ALC-safe parser and validator for LocalExile / LECE <c>settings.json</c> schemas
/// (uses <see cref="JsonNode"/> and <see cref="Utf8JsonWriter"/> exclusively; zero static <c>JsonSerializer&lt;T&gt;</c> caching).
/// </summary>
public static class McmSettingsSchemaParser
{
    private static readonly JsonDocumentOptions ParseOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    /// <summary>
    /// Parses a <c>settings.json</c> document into a structured <see cref="McmSettingsSchema"/>.
    /// Supports both LocalExile's <c>version: 1</c> <c>{ "settings": { ... }, "renamed": { ... } }</c> format
    /// (including nested <c>group</c>, <c>choice</c>, <c>choices</c>, <c>range</c>, <c>integer</c>, <c>number</c>, <c>bool</c>,
    /// <c>string</c>/<c>text</c>, <c>list</c>, <c>map</c>, <c>when</c>, and <c>{"value","label"}</c> options)
    /// and flat default-value JSON objects.
    /// </summary>
    public static McmSettingsSchema? Parse(string modId, string title, string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modId);
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json, documentOptions: ParseOptions);
        }
        catch (JsonException)
        {
            return null;
        }

        if (root is not JsonObject rootObj)
        {
            return null;
        }

        var renamed = new Dictionary<string, string>(StringComparer.Ordinal);
        if (rootObj["renamed"] is JsonObject renamedObj)
        {
            foreach (KeyValuePair<string, JsonNode?> kv in renamedObj)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) &&
                    kv.Value is JsonValue rv &&
                    rv.TryGetValue(out string? newName) &&
                    !string.IsNullOrWhiteSpace(newName))
                {
                    renamed[kv.Key] = newName;
                }
            }
        }

        var fields = new List<McmSettingField>();
        if (rootObj["settings"] is JsonObject settingsObj)
        {
            ParseGroup(settingsObj, keyPrefix: string.Empty, category: null, fields);
        }
        else
        {
            // Support both root-level schema descriptor maps (e.g. { "maxPlots": { "type": "int", "default": 6 } })
            // and flat key -> default-value fallback objects.
            foreach (KeyValuePair<string, JsonNode?> kv in rootObj)
            {
                if (string.IsNullOrWhiteSpace(kv.Key) ||
                    kv.Key.Equals("version", StringComparison.OrdinalIgnoreCase) ||
                    kv.Key.Equals("title", StringComparison.OrdinalIgnoreCase) ||
                    kv.Key.Equals("renamed", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (kv.Value is JsonObject decl && LooksLikeFieldDescriptor(decl))
                {
                    string? rawType = ReadString(decl, "type");
                    if (string.Equals(rawType, "group", StringComparison.OrdinalIgnoreCase))
                    {
                        string groupLabel = ReadString(decl, "label") ?? HumanizeKey(kv.Key);
                        if (decl["settings"] is JsonObject nested)
                        {
                            ParseGroup(nested, kv.Key, groupLabel, fields);
                        }
                        else if (decl["children"] is JsonObject children)
                        {
                            ParseGroup(children, kv.Key, groupLabel, fields);
                        }
                    }
                    else
                    {
                        fields.Add(ParseDeclaration(kv.Key, kv.Key, decl, category: null));
                    }
                }
                else
                {
                    fields.Add(InferFieldFromDefault(kv.Key, kv.Value));
                }
            }
        }

        if (fields.Count == 0)
        {
            return null;
        }

        return new McmSettingsSchema(
            modId,
            string.IsNullOrWhiteSpace(title) ? modId : title,
            fields,
            renamed);
    }

    /// <summary>Loads and merges persisted user overrides onto schema defaults, applying <c>renamed</c> migrations.</summary>
    public static Dictionary<string, JsonNode?> LoadCommittedValues(McmSettingsSchema schema, string? userSettingsPath)
    {
        ArgumentNullException.ThrowIfNull(schema);
        var values = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach (McmSettingField field in schema.Fields)
        {
            values[field.Key] = field.DefaultValue?.DeepClone();
        }

        if (string.IsNullOrWhiteSpace(userSettingsPath) || !File.Exists(userSettingsPath))
        {
            return values;
        }

        try
        {
            string raw = File.ReadAllText(userSettingsPath);
            if (JsonNode.Parse(raw, documentOptions: ParseOptions) is not JsonObject obj)
            {
                return values;
            }

            var fieldMap = schema.Fields.ToDictionary(static f => f.Key, StringComparer.Ordinal);
            foreach (KeyValuePair<string, JsonNode?> kv in FlattenPersistedObject(obj, prefix: string.Empty))
            {
                string key = schema.EffectiveRenamed.TryGetValue(kv.Key, out string? mapped) ? mapped : kv.Key;
                if (fieldMap.TryGetValue(key, out McmSettingField? field) &&
                    ValidateValue(field, kv.Value) is null)
                {
                    values[key] = NormalizeValue(field, kv.Value);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Fall back cleanly to schema defaults on corrupted or unreadable user override file.
        }

        return values;
    }

    /// <summary>Atomically writes user-modified setting overrides (relative to defaults) using <see cref="Utf8JsonWriter"/>.</summary>
    public static void SaveUserOverrides(
        McmSettingsSchema schema,
        string userSettingsPath,
        IReadOnlyDictionary<string, JsonNode?> values)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentException.ThrowIfNullOrWhiteSpace(userSettingsPath);
        ArgumentNullException.ThrowIfNull(values);

        var overridesRoot = new JsonObject();
        foreach (McmSettingField field in schema.Fields)
        {
            if (!values.TryGetValue(field.Key, out JsonNode? candidate))
            {
                continue;
            }

            JsonNode? normalized = NormalizeValue(field, candidate);
            if (!AreJsonValuesEqual(normalized, field.DefaultValue))
            {
                SetNestedProperty(overridesRoot, field.Key, normalized?.DeepClone());
            }
        }

        string fullPath = Path.GetFullPath(userSettingsPath);
        string? dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        byte[] utf8Bytes;
        using (var ms = new MemoryStream())
        {
            using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
            {
                overridesRoot.WriteTo(writer);
            }

            utf8Bytes = ms.ToArray();
        }

        string tempPath = fullPath + ".tmp." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(tempPath, utf8Bytes);
            File.Move(tempPath, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); }
                catch (IOException) { }
            }
        }
    }

    /// <summary>Validates <paramref name="value"/> against <paramref name="field"/>; returns <c>null</c> when valid or an error description.</summary>
    public static string? ValidateValue(McmSettingField field, JsonNode? value)
    {
        ArgumentNullException.ThrowIfNull(field);
        if (value is null)
        {
            return LeceText.T("Value cannot be null.", "值不能为空。");
        }

        switch (field.Kind)
        {
            case McmSettingKind.Bool:
                return value.GetValueKind() is JsonValueKind.True or JsonValueKind.False
                    ? null
                    : LeceText.T("Must be true or false.", "必须为 true 或 false。");

            case McmSettingKind.Integer:
                if (!TryReadDouble(value, out double intNum) || !double.IsFinite(intNum) || Math.Floor(intNum) != intNum)
                {
                    return LeceText.T("Must be a whole integer.", "必须是整数。");
                }

                return ValidateRangeLimits(field, intNum);

            case McmSettingKind.Number:
                if (!TryReadDouble(value, out double fltNum) || !double.IsFinite(fltNum))
                {
                    return LeceText.T("Must be a finite number.", "必须是有限数值。");
                }

                return ValidateRangeLimits(field, fltNum);

            case McmSettingKind.String:
                if (value.GetValueKind() != JsonValueKind.String)
                {
                    return LeceText.T("Must be text.", "必须是文本。");
                }

                string text = value.GetValue<string>();
                if (field.MinLength is int minLen && text.Length < minLen)
                {
                    return LeceText.IsZh
                        ? string.Create(CultureInfo.InvariantCulture, $"至少需要 {minLen} 个字符。")
                        : string.Create(CultureInfo.InvariantCulture, $"Must be at least {minLen} character(s).");
                }

                if (field.MaxLength is int maxLen && text.Length > maxLen)
                {
                    return LeceText.IsZh
                        ? string.Create(CultureInfo.InvariantCulture, $"最多 {maxLen} 个字符。")
                        : string.Create(CultureInfo.InvariantCulture, $"Must be at most {maxLen} character(s).");
                }

                return null;

            case McmSettingKind.Choice:
                string choiceStr = NodeToScalarString(value);
                if (field.EffectiveOptions.Count > 0 &&
                    !field.EffectiveOptions.Any(o => string.Equals(o.Value, choiceStr, StringComparison.Ordinal)))
                {
                    return LeceText.IsZh ? $"'{choiceStr}' 不是有效选项。" : $"'{choiceStr}' is not a valid option.";
                }

                return null;

            case McmSettingKind.Choices:
                if (value is not JsonArray choiceArr)
                {
                    return LeceText.T("Must be an array of options.", "必须是选项数组。");
                }

                if (field.EffectiveOptions.Count > 0)
                {
                    foreach (JsonNode? item in choiceArr)
                    {
                        string val = NodeToScalarString(item);
                        if (!field.EffectiveOptions.Any(o => string.Equals(o.Value, val, StringComparison.Ordinal)))
                        {
                            return LeceText.IsZh ? $"'{val}' 不是有效选项。" : $"'{val}' is not a valid option.";
                        }
                    }
                }

                return null;

            case McmSettingKind.Range:
                if (value is not JsonArray { Count: 2 } pair ||
                    !TryReadDouble(pair[0], out double low) ||
                    !TryReadDouble(pair[1], out double high) ||
                    !double.IsFinite(low) || !double.IsFinite(high))
                {
                    return LeceText.T("Must be a [low, high] numeric pair.", "必须是 [下限, 上限] 数值对。");
                }

                if (field.IsIntegerRange && (Math.Floor(low) != low || Math.Floor(high) != high))
                {
                    return LeceText.T("Range endpoints must be whole integers.", "范围端点必须为整数。");
                }

                if (low > high)
                {
                    return LeceText.T("Low bound cannot exceed high bound.", "下限不能大于上限。");
                }

                return ValidateRangeLimits(field, low) ?? ValidateRangeLimits(field, high);

            case McmSettingKind.Json:
                return null;

            default:
                return null;
        }
    }

    /// <summary>Evaluates whether a field's <see cref="McmSettingField.When"/> condition is satisfied by <paramref name="currentValues"/>.</summary>
    public static bool IsConditionSatisfied(McmSettingField field, IReadOnlyDictionary<string, JsonNode?> currentValues)
    {
        if (field.When is null || field.When.Count == 0)
        {
            return true;
        }

        string keyPrefix = string.Empty;
        int dot = field.Key.LastIndexOf('.');
        if (dot > 0)
        {
            keyPrefix = field.Key[..(dot + 1)];
        }

        foreach (KeyValuePair<string, JsonNode?> req in field.When)
        {
            if (!currentValues.TryGetValue(req.Key, out JsonNode? actual) &&
                (keyPrefix.Length == 0 || !currentValues.TryGetValue(keyPrefix + req.Key, out actual)))
            {
                return false;
            }

            if (!AreJsonValuesEqual(actual, req.Value))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Normalizes a valid value node to match <paramref name="field"/>'s canonical JSON representation.</summary>
    public static JsonNode? NormalizeValue(McmSettingField field, JsonNode? value)
    {
        if (value is null)
        {
            return field.DefaultValue?.DeepClone();
        }

        return field.Kind switch
        {
            McmSettingKind.Integer when TryReadDouble(value, out double d) => JsonValue.Create((long)Math.Round(d)),
            McmSettingKind.Number when TryReadDouble(value, out double d) => JsonValue.Create(d),
            McmSettingKind.Range when value is JsonArray { Count: 2 } arr && TryReadDouble(arr[0], out double l) && TryReadDouble(arr[1], out double h) =>
                field.IsIntegerRange
                    ? new JsonArray(JsonValue.Create((long)Math.Round(l)), JsonValue.Create((long)Math.Round(h)))
                    : new JsonArray(JsonValue.Create(l), JsonValue.Create(h)),
            _ => value.DeepClone(),
        };
    }

    /// <summary>Performs structural JSON equality with numeric normalization (<c>1</c> equals <c>1.0</c>).</summary>
    public static bool AreJsonValuesEqual(JsonNode? a, JsonNode? b)
    {
        if (a is null && b is null)
        {
            return true;
        }

        if (a is null || b is null)
        {
            return false;
        }

        if (TryReadDouble(a, out double da) && TryReadDouble(b, out double db))
        {
            return Math.Abs(da - db) <= 1e-9;
        }

        if (a is JsonArray arrA && b is JsonArray arrB)
        {
            if (arrA.Count != arrB.Count)
            {
                return false;
            }

            for (int i = 0; i < arrA.Count; i++)
            {
                if (!AreJsonValuesEqual(arrA[i], arrB[i]))
                {
                    return false;
                }
            }

            return true;
        }

        if (a is JsonObject objA && b is JsonObject objB)
        {
            if (objA.Count != objB.Count)
            {
                return false;
            }

            foreach (KeyValuePair<string, JsonNode?> kv in objA)
            {
                if (!objB.TryGetPropertyValue(kv.Key, out JsonNode? other) || !AreJsonValuesEqual(kv.Value, other))
                {
                    return false;
                }
            }

            return true;
        }

        return JsonNode.DeepEquals(a, b);
    }

    internal static bool TryReadDouble(JsonNode? node, out double result)
    {
        result = 0;
        if (node is not JsonValue jv || jv.GetValueKind() != JsonValueKind.Number)
        {
            return false;
        }

        if (jv.TryGetValue(out double d))
        {
            result = d;
            return true;
        }

        if (jv.TryGetValue(out long l))
        {
            result = l;
            return true;
        }

        return double.TryParse(jv.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out result);
    }

    internal static string NodeToScalarString(JsonNode? node)
    {
        if (node is null)
        {
            return string.Empty;
        }

        if (node is JsonValue jv && jv.GetValueKind() == JsonValueKind.String && jv.TryGetValue(out string? s))
        {
            return s;
        }

        return node.ToJsonString();
    }

    private static string? ValidateRangeLimits(McmSettingField field, double value)
    {
        if (field.Min is double min && value < min)
        {
            return LeceText.IsZh
                ? string.Create(CultureInfo.InvariantCulture, $"必须 >= {min}。")
                : string.Create(CultureInfo.InvariantCulture, $"Must be >= {min}.");
        }

        if (field.Max is double max && value > max)
        {
            return LeceText.IsZh
                ? string.Create(CultureInfo.InvariantCulture, $"必须 <= {max}。")
                : string.Create(CultureInfo.InvariantCulture, $"Must be <= {max}.");
        }

        return null;
    }

    private static void ParseGroup(
        JsonObject settingsObj,
        string keyPrefix,
        string? category,
        List<McmSettingField> output)
    {
        foreach (KeyValuePair<string, JsonNode?> kv in settingsObj)
        {
            if (string.IsNullOrWhiteSpace(kv.Key))
            {
                continue;
            }

            string fullKey = keyPrefix.Length == 0 ? kv.Key : $"{keyPrefix}.{kv.Key}";
            if (kv.Value is not JsonObject decl)
            {
                output.Add(InferFieldFromDefault(fullKey, kv.Value, category));
                continue;
            }

            string? rawType = ReadString(decl, "type");
            if (string.Equals(rawType, "group", StringComparison.OrdinalIgnoreCase))
            {
                string groupLabel = ReadString(decl, "label") ?? HumanizeKey(kv.Key);
                string nextCategory = string.IsNullOrWhiteSpace(category) ? groupLabel : $"{category} / {groupLabel}";
                if (decl["settings"] is JsonObject nested)
                {
                    ParseGroup(nested, fullKey, nextCategory, output);
                }

                continue;
            }

            output.Add(ParseDeclaration(fullKey, kv.Key, decl, category));
        }
    }

    private static McmSettingField ParseDeclaration(
        string fullKey,
        string leafKey,
        JsonObject decl,
        string? category)
    {
        string rawType = (ReadString(decl, "type") ?? string.Empty).Trim().ToLowerInvariant();
        string label = ReadString(decl, "label") ?? HumanizeKey(leafKey);
        string? description = ReadString(decl, "description");
        string? unit = ReadString(decl, "unit");
        string? format = ReadString(decl, "format");
        string? applies = ReadString(decl, "applies");
        bool advanced = ReadBool(decl, "advanced") ?? false;
        double? min = ReadDouble(decl, "min");
        double? max = ReadDouble(decl, "max");
        double? step = ReadDouble(decl, "step");
        int? minLength = ReadInt(decl, "minLength");
        int? maxLength = ReadInt(decl, "maxLength");
        string? rangeOf = ReadString(decl, "of");
        bool isIntegerRange = string.Equals(rangeOf, "integer", StringComparison.OrdinalIgnoreCase)
            || string.Equals(rangeOf, "int", StringComparison.OrdinalIgnoreCase);

        JsonNode? defaultVal = decl["default"]?.DeepClone();

        List<McmChoiceOption>? options = null;
        if (decl["options"] is JsonArray optArray && optArray.Count > 0)
        {
            options = new List<McmChoiceOption>(optArray.Count);
            foreach (JsonNode? entry in optArray)
            {
                if (entry is JsonObject optObj && optObj.ContainsKey("value"))
                {
                    string val = NodeToScalarString(optObj["value"]);
                    string lbl = ReadString(optObj, "label") ?? val;
                    options.Add(new McmChoiceOption(val, lbl));
                }
                else if (entry is not null)
                {
                    string val = NodeToScalarString(entry);
                    options.Add(new McmChoiceOption(val, val));
                }
            }
        }

        Dictionary<string, JsonNode?>? whenMap = null;
        if (decl["when"] is JsonObject whenObj && whenObj.Count > 0)
        {
            whenMap = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, JsonNode?> wkv in whenObj)
            {
                whenMap[wkv.Key] = wkv.Value?.DeepClone();
            }
        }

        McmSettingKind kind = rawType switch
        {
            "bool" or "boolean" => McmSettingKind.Bool,
            "integer" or "int" => McmSettingKind.Integer,
            "number" or "float" or "double" => DetermineNumericKind(defaultVal, min, max, step),
            "string" or "text" => McmSettingKind.String,
            "choice" or "enum" => McmSettingKind.Choice,
            "choices" or "multichoice" => McmSettingKind.Choices,
            "range" => McmSettingKind.Range,
            "list" or "map" or "json" => McmSettingKind.Json,
            _ => InferKindFromValue(defaultVal),
        };

        defaultVal ??= kind switch
        {
            McmSettingKind.Bool => JsonValue.Create(false),
            McmSettingKind.Integer => JsonValue.Create((long)Math.Round(min ?? 0)),
            McmSettingKind.Number => JsonValue.Create(min ?? 0.0),
            McmSettingKind.String => JsonValue.Create(string.Empty),
            McmSettingKind.Choice => JsonValue.Create(options is { Count: > 0 } ? options[0].Value : string.Empty),
            McmSettingKind.Choices => new JsonArray(),
            McmSettingKind.Range => isIntegerRange
                ? new JsonArray(JsonValue.Create((long)Math.Round(min ?? 0)), JsonValue.Create((long)Math.Round(max ?? 100)))
                : new JsonArray(JsonValue.Create(min ?? 0.0), JsonValue.Create(max ?? 100.0)),
            _ => new JsonArray(),
        };

        return new McmSettingField(
            Key: fullKey,
            Label: label,
            Kind: kind,
            DefaultValue: defaultVal,
            Description: description,
            Category: category,
            Min: min,
            Max: max,
            Step: step,
            Unit: unit,
            Format: format,
            Applies: applies,
            Advanced: advanced,
            IsIntegerRange: isIntegerRange,
            Options: options,
            When: whenMap,
            MinLength: minLength,
            MaxLength: maxLength);
    }

    private static McmSettingKind DetermineNumericKind(JsonNode? defaultVal, double? min, double? max, double? step)
    {
        // Keep "number" with fractional step or fractional default/bounds as floating-point Number;
        // if explicit step is fractional or default has decimals, definitely Number.
        if (step is double s && Math.Floor(s) != s)
        {
            return McmSettingKind.Number;
        }

        if (min is double lo && Math.Floor(lo) != lo)
        {
            return McmSettingKind.Number;
        }

        if (max is double hi && Math.Floor(hi) != hi)
        {
            return McmSettingKind.Number;
        }

        if (defaultVal is JsonValue jv && jv.GetValueKind() == JsonValueKind.Number)
        {
            string raw = jv.ToJsonString();
            if (raw.Contains('.', StringComparison.Ordinal) || raw.Contains('e', StringComparison.OrdinalIgnoreCase))
            {
                return McmSettingKind.Number;
            }
        }

        return McmSettingKind.Number;
    }

    private static bool LooksLikeFieldDescriptor(JsonObject obj)
    {
        if (obj.ContainsKey("default"))
        {
            return true;
        }

        string? rawType = ReadString(obj, "type");
        return rawType is not null && rawType.ToLowerInvariant() is
            "bool" or "boolean" or "int" or "integer" or "number" or "float" or "double" or
            "string" or "text" or "choice" or "enum" or "choices" or "multichoice" or
            "range" or "list" or "map" or "json" or "group";
    }

    private static McmSettingField InferFieldFromDefault(string key, JsonNode? value, string? category = null)
    {
        McmSettingKind kind = InferKindFromValue(value);
        return new McmSettingField(
            Key: key,
            Label: HumanizeKey(key),
            Kind: kind,
            DefaultValue: value?.DeepClone(),
            Category: category);
    }

    private static McmSettingKind InferKindFromValue(JsonNode? value)
    {
        if (value is null)
        {
            return McmSettingKind.String;
        }

        return value.GetValueKind() switch
        {
            JsonValueKind.True or JsonValueKind.False => McmSettingKind.Bool,
            JsonValueKind.Number when TryReadDouble(value, out double d) && Math.Floor(d) == d && !value.ToJsonString().Contains('.', StringComparison.Ordinal) => McmSettingKind.Integer,
            JsonValueKind.Number => McmSettingKind.Number,
            JsonValueKind.String => McmSettingKind.String,
            _ => McmSettingKind.Json,
        };
    }

    private static IEnumerable<KeyValuePair<string, JsonNode?>> FlattenPersistedObject(JsonObject obj, string prefix)
    {
        foreach (KeyValuePair<string, JsonNode?> kv in obj)
        {
            string key = prefix.Length == 0 ? kv.Key : $"{prefix}.{kv.Key}";
            if (kv.Value is JsonObject childObj)
            {
                yield return new KeyValuePair<string, JsonNode?>(key, childObj);
                foreach (KeyValuePair<string, JsonNode?> nested in FlattenPersistedObject(childObj, key))
                {
                    yield return nested;
                }
            }
            else
            {
                yield return new KeyValuePair<string, JsonNode?>(key, kv.Value);
            }
        }
    }

    private static void SetNestedProperty(JsonObject root, string dottedKey, JsonNode? value)
    {
        string[] parts = dottedKey.Split('.');
        JsonObject cur = root;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            if (cur[parts[i]] is not JsonObject next)
            {
                next = new JsonObject();
                cur[parts[i]] = next;
            }

            cur = next;
        }

        cur[parts[^1]] = value;
    }

    private static string? ReadString(JsonObject obj, string prop) =>
        obj[prop] is JsonValue jv && jv.GetValueKind() == JsonValueKind.String && jv.TryGetValue(out string? s) ? s : null;

    private static bool? ReadBool(JsonObject obj, string prop) =>
        obj[prop] is JsonValue jv && jv.GetValueKind() is JsonValueKind.True or JsonValueKind.False ? jv.GetValue<bool>() : null;

    private static double? ReadDouble(JsonObject obj, string prop) =>
        TryReadDouble(obj[prop], out double d) ? d : null;

    private static int? ReadInt(JsonObject obj, string prop) =>
        TryReadDouble(obj[prop], out double d) && Math.Floor(d) == d ? (int)d : null;

    private static string HumanizeKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(key.Length + 8);
        for (int i = 0; i < key.Length; i++)
        {
            char c = key[i];
            if (c is '_' or '-' or '.')
            {
                if (sb.Length > 0 && sb[^1] != ' ')
                {
                    sb.Append(' ');
                }

                continue;
            }

            if (i > 0 && char.IsUpper(c) && char.IsLower(key[i - 1]))
            {
                sb.Append(' ');
            }

            sb.Append(sb.Length == 0 || sb[^1] == ' ' ? char.ToUpperInvariant(c) : c);
        }

        return sb.ToString();
    }
}

/// <summary>
/// Default <see cref="IMcmHostAdapter"/> backed by <see cref="ClientModLoader"/>, each mod's <c>settings.json</c>,
/// <c>&lt;ModsRoot&gt;/.data/&lt;modId&gt;/user-settings.json</c> persistence, and optional live <see cref="StartupChatBannerService"/> host settings.
/// </summary>
public sealed class LoaderMcmHostAdapter : IMcmHostAdapter, IDisposable
{
    /// <summary>Built-in virtual mod identifier for host-level LECE settings inside MCM.</summary>
    public const string HostModId = "lece.host";

    /// <summary>Setting key controlling <see cref="StartupChatBannerService.Enabled"/>.</summary>
    public const string StartupBannerSettingKey = "startupChatBannerEnabled";

    private readonly ClientModLoader _loader;
    private readonly StartupChatBannerService? _startupBanner;
    private readonly string? _modsRootDirectory;
    private readonly bool _includeHostEntry;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, McmSettingsSchema?> _schemaCache = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    /// <summary>Creates a new <see cref="LoaderMcmHostAdapter"/>.</summary>
    public LoaderMcmHostAdapter(
        ClientModLoader loader,
        string? modsRootDirectory = null,
        StartupChatBannerService? startupBanner = null,
        bool? includeHostEntry = null)
    {
        _loader = loader ?? throw new ArgumentNullException(nameof(loader));
        _modsRootDirectory = string.IsNullOrWhiteSpace(modsRootDirectory) ? null : Path.GetFullPath(modsRootDirectory);
        _startupBanner = startupBanner;
        _includeHostEntry = includeHostEntry ?? (startupBanner is not null);

        _loader.ModLoaded += OnLoaderModChanged;
        _loader.ModUnloaded += OnLoaderModUnloaded;
        _loader.ModFaulted += OnLoaderModFaulted;

        // Hydrate persisted host settings (such as startupChatBannerEnabled) across restarts
        // unless the caller or LECE_STARTUP_CHAT_BANNER explicitly overrode startup enablement.
        if (_startupBanner is not null && _modsRootDirectory is not null && !_startupBanner.HasExplicitEnableOverride)
        {
            string hostSettingsPath = ResolveUserSettingsPath(HostModId, _modsRootDirectory);
            if (File.Exists(hostSettingsPath) && BuildHostSchema() is { } hostSchema)
            {
                Dictionary<string, JsonNode?> loaded = McmSettingsSchemaParser.LoadCommittedValues(hostSchema, hostSettingsPath);
                if (loaded.TryGetValue(StartupBannerSettingKey, out JsonNode? node) &&
                    node is JsonValue jv &&
                    jv.GetValueKind() is JsonValueKind.True or JsonValueKind.False)
                {
                    _startupBanner.Enabled = jv.GetValue<bool>();
                }
            }
        }
    }

    /// <inheritdoc/>
    public event Action? ModsChanged;

    internal bool IsModReloading(string modId) => _loader.IsModReloading(modId);

    /// <inheritdoc/>
    public IReadOnlyList<McmModEntry> GetMods()
    {
        var list = new List<McmModEntry>();

        if (_includeHostEntry)
        {
            string hostDataDir = ResolveDataDirectory(HostModId, AppContext.BaseDirectory);
            list.Add(new McmModEntry(
                Id: HostModId,
                Name: LeceText.T("LECE Host", "LECE 宿主"),
                Version: SdkVersion.Current,
                Author: "LocalExile Contributors",
                Description: LeceText.T("Core LocalExile Client Extender runtime settings (startup chat greeting, Pause Menu MCM).", "LocalExile 客户端扩展核心运行时设置（启动聊天问候、暂停菜单 MCM）。"),
                ModDirectory: _modsRootDirectory ?? AppContext.BaseDirectory,
                ModDataDirectory: hostDataDir,
                Generation: 1,
                Enabled: true,
                IsDisabled: false,
                DisabledReason: null,
                FaultCount: 0,
                LastFaultMessage: null,
                Depends: [],
                OptionalDepends: [],
                Conflicts: [],
                HasSettings: _startupBanner is not null,
                IsHostBuiltIn: true)
            {
                CanonicalName = "LECE Host",
                CanonicalDescription = "Core LocalExile Client Extender runtime settings (startup chat greeting, Pause Menu MCM).",
            });
        }

        foreach (LoadedClientMod mod in _loader.LoadedMods.OrderBy(static m => m.Manifest.Name, StringComparer.OrdinalIgnoreCase))
        {
            McmSettingsSchema? schema = GetSettingsSchema(mod.Manifest.Id);
            list.Add(new McmModEntry(
                Id: mod.Manifest.Id,
                Name: LeceModText.Name(mod.Manifest),
                Version: mod.Manifest.Version,
                Author: mod.Manifest.Author,
                Description: LeceModText.Description(mod.Manifest),
                ModDirectory: mod.ModDirectory,
                ModDataDirectory: ResolveDataDirectory(mod.Manifest.Id, mod.ModDirectory),
                Generation: mod.Generation,
                Enabled: mod.Manifest.Enabled && !mod.IsDisabled,
                IsDisabled: mod.IsDisabled,
                DisabledReason: mod.DisabledReason,
                FaultCount: mod.FaultCount,
                LastFaultMessage: mod.LastFault is null ? null : $"{mod.LastFault.GetType().Name}: {mod.LastFault.Message}",
                Depends: mod.Manifest.EffectiveDepends,
                OptionalDepends: [],
                Conflicts: [],
                HasSettings: schema is not null && schema.Fields.Count > 0,
                IsHostBuiltIn: false)
            {
                CanonicalName = mod.Manifest.Name,
                CanonicalDescription = mod.Manifest.Description,
            });
        }

        return list;
    }

    /// <inheritdoc/>
    public McmSettingsSchema? GetSettingsSchema(string modId)
    {
        if (string.IsNullOrWhiteSpace(modId))
        {
            return null;
        }

        if (string.Equals(modId, HostModId, StringComparison.OrdinalIgnoreCase))
        {
            return BuildHostSchema();
        }

        LoadedClientMod? mod = _loader.GetMod(modId);
        if (mod is null)
        {
            return null;
        }

        lock (_gate)
        {
            if (_schemaCache.TryGetValue(mod.Manifest.Id, out McmSettingsSchema? cached))
            {
                return cached;
            }
        }

        McmSettingsSchema? parsed = null;
        string schemaPath = Path.Combine(mod.ModDirectory, "settings.json");
        if (File.Exists(schemaPath))
        {
            try
            {
                parsed = McmSettingsSchemaParser.Parse(mod.Manifest.Id, LeceModText.Name(mod.Manifest), File.ReadAllText(schemaPath));
            }
            catch (IOException)
            {
                parsed = null;
            }
        }

        lock (_gate)
        {
            _schemaCache[mod.Manifest.Id] = parsed;
        }

        return parsed;
    }

    /// <inheritdoc/>
    public IReadOnlyDictionary<string, JsonNode?> GetCommittedSettings(string modId)
    {
        McmSettingsSchema? schema = GetSettingsSchema(modId);
        if (schema is null)
        {
            return new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        }

        if (string.Equals(modId, HostModId, StringComparison.OrdinalIgnoreCase))
        {
            var hostValues = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
            if (_startupBanner is not null)
            {
                hostValues[StartupBannerSettingKey] = JsonValue.Create(_startupBanner.Enabled);
            }

            return hostValues;
        }

        LoadedClientMod? mod = _loader.GetMod(modId);
        string? userPath = mod is null ? null : ResolveUserSettingsPath(mod.Manifest.Id, mod.ModDirectory);
        return McmSettingsSchemaParser.LoadCommittedValues(schema, userPath);
    }

    /// <inheritdoc/>
    public void SaveSettings(string modId, IReadOnlyDictionary<string, JsonNode?> values)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modId);
        ArgumentNullException.ThrowIfNull(values);

        McmSettingsSchema? schema = GetSettingsSchema(modId);
        if (schema is null)
        {
            return;
        }

        if (string.Equals(modId, HostModId, StringComparison.OrdinalIgnoreCase))
        {
            if (_startupBanner is not null &&
                values.TryGetValue(StartupBannerSettingKey, out JsonNode? node) &&
                node is JsonValue jv &&
                jv.GetValueKind() is JsonValueKind.True or JsonValueKind.False)
            {
                _startupBanner.Enabled = jv.GetValue<bool>();
            }

            string? hostSettingsPath = _modsRootDirectory is not null
                ? ResolveUserSettingsPath(HostModId, _modsRootDirectory)
                : null;
            if (hostSettingsPath is not null)
            {
                McmSettingsSchemaParser.SaveUserOverrides(schema, hostSettingsPath, values);
            }

            return;
        }

        LoadedClientMod? mod = _loader.GetMod(modId);
        if (mod is null)
        {
            return;
        }

        string userPath = ResolveUserSettingsPath(mod.Manifest.Id, mod.ModDirectory);
        McmSettingsSchemaParser.SaveUserOverrides(schema, userPath, values);
    }

    /// <inheritdoc/>
    public void ResetSettings(string modId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modId);
        McmSettingsSchema? schema = GetSettingsSchema(modId);
        if (schema is null)
        {
            return;
        }

        var defaults = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach (McmSettingField field in schema.Fields)
        {
            defaults[field.Key] = field.DefaultValue?.DeepClone();
        }

        SaveSettings(modId, defaults);
    }

    /// <summary>Resolves the persisted <c>user-settings.json</c> path for <paramref name="modId"/>.</summary>
    public string ResolveUserSettingsPath(string modId, string modDirectory) =>
        Path.Combine(ResolveDataDirectory(modId, modDirectory), "user-settings.json");

    private string ResolveDataDirectory(string modId, string modDirectory)
    {
        string safeId = SanitizePathSegment(modId);
        if (!string.IsNullOrWhiteSpace(_modsRootDirectory))
        {
            return Path.Combine(_modsRootDirectory, ".data", safeId);
        }

        return Path.Combine(modDirectory, ".data");
    }

    private McmSettingsSchema? BuildHostSchema()
    {
        if (_startupBanner is null)
        {
            return null;
        }

        return new McmSettingsSchema(
            HostModId,
            LeceText.T("LECE Host", "LECE 宿主"),
            [
                new McmSettingField(
                    Key: StartupBannerSettingKey,
                    Label: LeceText.T("Startup World-Entry Chat Greeting", "启动时世界进入聊天问候"),
                    Kind: McmSettingKind.Bool,
                    DefaultValue: JsonValue.Create(true),
                    Description: LeceText.T("Show the local client-side LECE initialization greeting in chat once per login session.", "每次登录会话在聊天中显示一次本地客户端 LECE 初始化问候。"),
                    Category: "General",
                    Applies: "now"),
            ]);
    }

    private void OnLoaderModChanged(LoadedClientMod mod)
    {
        lock (_gate)
        {
            _schemaCache.Remove(mod.Manifest.Id);
        }

        ModsChanged?.Invoke();
    }

    private void OnLoaderModUnloaded(ModUnloadResult result)
    {
        lock (_gate)
        {
            _schemaCache.Remove(result.ModId);
        }

        ModsChanged?.Invoke();
    }

    private void OnLoaderModFaulted(string modId, Exception ex, bool disabled)
    {
        ModsChanged?.Invoke();
    }

    private static string SanitizePathSegment(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            sb.Append(char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_');
        }

        return sb.Length > 0 ? sb.ToString() : "mod";
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _loader.ModLoaded -= OnLoaderModChanged;
        _loader.ModUnloaded -= OnLoaderModUnloaded;
        _loader.ModFaulted -= OnLoaderModFaulted;
    }
}

/// <summary>
/// Centralized Skyrim-MCM-style Mod Configuration Menu and Pause Menu (<c>EscapeMenu</c>) <c>"Mods"</c> button service.
/// Patches PoE 3.29's <c>Metadata/UI/InGameState/EscapeMenu.ui</c> cleanly, binds click handling across zone transitions,
/// and renders a searchable mod list, details, rebindable <see cref="IKeybindRegistry"/> keybinds, and schema-driven
/// live editable settings via Dear ImGui (<see cref="IOverlayService"/>) with a full native <c>.ui</c> fallback panel
/// when no graphics overlay backend is active.
/// </summary>
public sealed class ModConfigMenuService : IDisposable
{
    /// <summary>Shared Mod-Tab Hub identifier (replaces built-in fallback tab when registered).</summary>
    public const string OverlayTabId = "lece.mod_settings";

    /// <summary>Dedicated ImGui renderer identifier for the pause-menu-triggered MCM window.</summary>
    public const string OverlayRendererId = "lece.mcm.window";

    /// <summary>Virtual path of the native <c>.ui</c> fallback MCM panel.</summary>
    public const string NativeFallbackUiPath = "Metadata/UI/Mods/LECE/ModConfigMenu.ui";

    /// <summary>Virtual path of the fallback dynamic Escape Menu <c>"Mods"</c> button <c>.ui</c> fragment.</summary>
    public const string FallbackModsButtonUiPath = "Metadata/UI/Mods/LECE/EscapeModsButton.ui";

    /// <summary>Window identifier assigned to the native <c>.ui</c> fallback panel.</summary>
    public const string NativeFallbackWindowId = "lece_mcm_fallback_window";

    private const int NativeModSlots = 8;
    private const int NativeSettingSlots = 6;

    private sealed class ModDraftState
    {
        public required McmSettingsSchema Schema { get; init; }
        public Dictionary<string, JsonNode?> Committed { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, JsonNode?> Draft { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> TextBuffers { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> ValidationErrors { get; } = new(StringComparer.Ordinal);
        public bool IsDirty { get; set; }
    }

    private readonly INativeBridge _bridge;
    private readonly FileOverlayService _files;
    private readonly UiService _ui;
    private readonly OverlayService _overlay;
    private readonly InputService _input;
    private readonly KeybindRegistry _keybinds;
    private readonly IMcmHostAdapter _hostAdapter;
    private readonly bool _ownsHostAdapter;
    private readonly Func<IUiControl?>? _escapeMenuControlProvider;
    private readonly Func<string, Func<string, string>, int, IDisposable>? _textPatchRegistrar;
    private readonly Action<string, string, string>? _log;
    private readonly bool _injectEscapeMenuButton;
    private readonly LeceCjkFont _cjkFont;

    private readonly Lock _gate = new();
    private readonly List<IDisposable> _lifetimeSubs = [];
    private readonly Dictionary<string, ModDraftState> _drafts = new(StringComparer.OrdinalIgnoreCase);

    private IDisposable? _escapeMenuPatchSub;
    private IDisposable? _hotCoolEscapeMenuPatchSub;
    private IDisposable? _modsButtonClickSub;
    private IUiWindow? _fallbackEscapeModsButtonWindow;
    private IUiControl? _boundEscapeMenuControl;
    private nint _boundEscapeMenuHandle;
    private nint _boundModsButtonHandle;
    private IUiControl? _hiddenEscapeInnerFrame;

    private bool _escapeMenuPatched;
    private bool _isOpen;
    private bool _pendingWindowFocus;
    private bool _turnedOverlayVisibleOnOpen;
    private McmRenderMode _activeRenderMode = McmRenderMode.Closed;
    private string _searchQuery = string.Empty;
    private bool _faultedOnlyFilter;
    private string? _selectedModId;
    private string? _capturingKeybindId;
    private string? _statusBannerText;
    private bool _statusBannerIsError;

    // Native .ui fallback state
    private IUiWindow? _fallbackWindow;
    private int _nativeModPage;
    private int _nativeSettingPage;
    private bool _suppressNativeUiEvents;
    private readonly List<McmModEntry> _nativeDisplayedMods = [];
    private readonly List<McmSettingField> _nativeDisplayedFields = [];
    private IDisposable? _nativeKeyCaptureSub;

    private volatile bool _disposed;

    /// <summary>Creates a new <see cref="ModConfigMenuService"/> attached to <paramref name="runtime"/>.</summary>
    public ModConfigMenuService(ClientHostRuntime runtime, McmServiceOptions? options = null)
        : this(
            (runtime ?? throw new ArgumentNullException(nameof(runtime))).Bridge,
            runtime.FileOverlayService,
            runtime.Ui,
            runtime.Overlay,
            runtime.Input,
            runtime.Keybinds,
            runtime.Loader,
            runtime.Log,
            options)
    {
    }

    /// <summary>Creates a new <see cref="ModConfigMenuService"/> from explicit host services.</summary>
    public ModConfigMenuService(
        INativeBridge bridge,
        FileOverlayService files,
        UiService ui,
        OverlayService overlay,
        InputService input,
        KeybindRegistry keybinds,
        ClientModLoader loader,
        Action<string, string, string>? log = null,
        McmServiceOptions? options = null)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        _files = files ?? throw new ArgumentNullException(nameof(files));
        _ui = ui ?? throw new ArgumentNullException(nameof(ui));
        _overlay = overlay ?? throw new ArgumentNullException(nameof(overlay));
        _input = input ?? throw new ArgumentNullException(nameof(input));
        _keybinds = keybinds ?? throw new ArgumentNullException(nameof(keybinds));
        ArgumentNullException.ThrowIfNull(loader);
        _log = log;
        _cjkFont = new LeceCjkFont(_overlay, log);

        McmServiceOptions opts = options ?? new McmServiceOptions();
        _escapeMenuControlProvider = opts.EscapeMenuControlProvider;
        _textPatchRegistrar = opts.TextPatchRegistrar;
        _injectEscapeMenuButton = opts.InjectEscapeMenuButton;

        if (opts.HostAdapter is not null)
        {
            _hostAdapter = opts.HostAdapter;
            _ownsHostAdapter = false;
        }
        else
        {
            _hostAdapter = new LoaderMcmHostAdapter(
                loader,
                opts.ModsRootDirectory,
                opts.StartupBanner,
                opts.IncludeHostSettingsEntry);
            _ownsHostAdapter = true;
        }

        _hostAdapter.ModsChanged += HandleModsChanged;

        // Register virtual .ui assets (BOM UTF-16LE CRLF via FileOverlayService).
        _lifetimeSubs.Add(_files.RegisterVirtualTextFileForMod(
            "lece.mcm",
            NativeFallbackUiPath,
            BuildNativeFallbackUi(),
            priority: 100));
        _lifetimeSubs.Add(_files.RegisterVirtualTextFileForMod(
            "lece.mcm",
            FallbackModsButtonUiPath,
            BuildFallbackModsButtonUi(),
            priority: 100));

        // Register both Mod-Tab Hub entry (replacing built-in fallback) and dedicated pause-menu window renderer.
        _lifetimeSubs.Add(_overlay.RegisterTab(
            new OverlayTabDescriptor(
                Id: OverlayTabId,
                Label: LeceText.T("Mods (MCM)", "模组 (MCM)"),
                Group: "MODS",
                Order: 0,
                Summary: LeceText.T("Centralized Mod List, Settings & Keybinds", "集中管理模组列表、设置与按键绑定"),
                OwnerModId: LoaderMcmHostAdapter.HostModId),
            DrawMcmTabBody));

        _lifetimeSubs.Add(_overlay.RegisterRenderer(
            OverlayRendererId,
            DrawMcmWindow,
            priority: 50,
            drawWhenHidden: false));

        // Loopback playtest control actions.
        _lifetimeSubs.Add(_overlay.RegisterControlAction("mcm.state", _ => BuildControlStateJson()));
        _lifetimeSubs.Add(_overlay.RegisterControlAction("mcm.open", req => HandleControlOpen(req)));
        _lifetimeSubs.Add(_overlay.RegisterControlAction("mcm.close", _ =>
        {
            Close();
            return BuildControlStateJson();
        }));

        _overlay.VisibilityChanged += OnOverlayVisibilityChanged;
        _overlay.ShortcutPressed += OnOverlayShortcutPressed;
        _overlay.HotkeyCaptured += OnOverlayHotkeyCaptured;

        if (_injectEscapeMenuButton)
        {
            EnsureEscapeMenuPatched();
        }
    }

    /// <summary>Gets whether the Mod Configuration Menu is currently open.</summary>
    public bool IsOpen
    {
        get { lock (_gate) { return _isOpen; } }
    }

    internal int CjkFontLoadAttempts => _cjkFont.LoadAttempts;

    internal bool HasCjkFont => _cjkFont.HasFont;

    /// <summary>Gets the active rendering mode (<see cref="McmRenderMode.ImGui"/>, <see cref="McmRenderMode.NativeUiFallback"/>, or <see cref="McmRenderMode.Closed"/>).</summary>
    public McmRenderMode ActiveRenderMode
    {
        get { lock (_gate) { return _activeRenderMode; } }
    }

    /// <summary>Gets whether <c>EscapeMenu.ui</c> has been patched with the <c>"Mods"</c> button.</summary>
    public bool IsEscapeMenuPatched
    {
        get { lock (_gate) { return _escapeMenuPatched; } }
    }

    /// <summary>Gets whether a live <c>EscapeMenu</c> <c>"Mods"</c> button click handler is currently bound.</summary>
    public bool IsEscapeMenuButtonBound
    {
        get { lock (_gate) { return _modsButtonClickSub is not null; } }
    }

    /// <summary>Gets or sets the live sidebar search query.</summary>
    public string SearchQuery
    {
        get { lock (_gate) { return _searchQuery; } }
        set
        {
            lock (_gate)
            {
                _searchQuery = value ?? string.Empty;
                _nativeModPage = 0;
            }

            if (_fallbackWindow is { IsOpen: true })
            {
                RefreshNativeFallbackUi();
            }
        }
    }

    /// <summary>Gets the currently selected mod identifier in MCM, if any.</summary>
    public string? SelectedModId
    {
        get { lock (_gate) { return _selectedModId; } }
    }

    /// <summary>Gets the keybind ID currently awaiting physical key capture, or <c>null</c>.</summary>
    public string? CapturingKeybindId
    {
        get { lock (_gate) { return _capturingKeybindId; } }
    }

    /// <summary>Gets the currently open native <c>.ui</c> fallback window (for diagnostics and tests).</summary>
    public IUiWindow? NativeFallbackWindow => _fallbackWindow;

    /// <summary>Raised when MCM opens (passing the active <see cref="McmRenderMode"/>).</summary>
    public event Action<McmRenderMode>? Opened;

    /// <summary>Raised when MCM closes.</summary>
    public event Action? Closed;

    /// <summary>Raised when the user selects a mod in MCM.</summary>
    public event Action<string>? ModSelected;

    /// <summary>Raised after a mod's settings are validated and saved via Apply/Save.</summary>
    public event Action<string, IReadOnlyDictionary<string, JsonNode?>>? SettingsSaved;

    /// <summary>Raised after a mod's settings are reset to schema defaults.</summary>
    public event Action<string>? SettingsReset;

    /// <summary>
    /// Ensures <c>Metadata/UI/InGameState/EscapeMenu.ui</c> has the <c>"Mods"</c> button patch registered.
    /// Safe to call multiple times; retries lazily when stock files mount later.
    /// </summary>
    public bool EnsureEscapeMenuPatched()
    {
        if (_disposed)
        {
            return false;
        }

        lock (_gate)
        {
            if (_escapeMenuPatched)
            {
                return true;
            }
        }

        if (_textPatchRegistrar is not null)
        {
            IDisposable sub = _textPatchRegistrar(
                EscapeMenuPatcher.EscapeMenuVirtualPath,
                static text => EscapeMenuPatcher.PatchEscapeMenuUi(text, EscapeMenuPatcher.LocalizedModsButtonLabel),
                50);
            IDisposable hotCoolSub = _textPatchRegistrar(
                EscapeMenuPatcher.HotCoolEscapeMenuVirtualPath,
                static text => EscapeMenuPatcher.PatchEscapeMenuUi(text, EscapeMenuPatcher.LocalizedModsButtonLabel),
                50);

            lock (_gate)
            {
                _escapeMenuPatchSub?.Dispose();
                _hotCoolEscapeMenuPatchSub?.Dispose();
                _escapeMenuPatchSub = sub;
                _hotCoolEscapeMenuPatchSub = hotCoolSub;
                _escapeMenuPatched = true;
            }

            _files.Invalidate(EscapeMenuPatcher.EscapeMenuVirtualPath);
            _files.Invalidate(EscapeMenuPatcher.HotCoolEscapeMenuVirtualPath);
            _log?.Invoke("INFO", "mcm", "Registered composable EscapeMenu.ui 'Mods' button text patch.");
            return true;
        }

        // Direct virtual-overlay fallback when IFileOverlayService.RegisterTextPatch is unavailable.
        byte[]? stockBytes = _files.ReadStockGameFile(EscapeMenuPatcher.EscapeMenuVirtualPath);
        string? stockText = stockBytes is not null
            ? ClientTextEncoding.DecodeText(stockBytes)
            : _files.ReadAllText(EscapeMenuPatcher.EscapeMenuVirtualPath);

        if (string.IsNullOrWhiteSpace(stockText))
        {
            return false;
        }

        string patched = EscapeMenuPatcher.PatchEscapeMenuUi(stockText, EscapeMenuPatcher.LocalizedModsButtonLabel);
        IDisposable overlaySub = _files.RegisterVirtualTextFileForMod(
            "lece.mcm",
            EscapeMenuPatcher.EscapeMenuVirtualPath,
            patched,
            priority: 50);

        IDisposable? hotCoolOverlay = null;
        byte[]? hotCoolStock = _files.ReadStockGameFile(EscapeMenuPatcher.HotCoolEscapeMenuVirtualPath);
        if (hotCoolStock is not null)
        {
            string hotCoolPatched = EscapeMenuPatcher.PatchEscapeMenuUi(ClientTextEncoding.DecodeText(hotCoolStock), EscapeMenuPatcher.LocalizedModsButtonLabel);
            hotCoolOverlay = _files.RegisterVirtualTextFileForMod(
                "lece.mcm",
                EscapeMenuPatcher.HotCoolEscapeMenuVirtualPath,
                hotCoolPatched,
                priority: 50);
        }

        lock (_gate)
        {
            _escapeMenuPatchSub?.Dispose();
            _hotCoolEscapeMenuPatchSub?.Dispose();
            _escapeMenuPatchSub = overlaySub;
            _hotCoolEscapeMenuPatchSub = hotCoolOverlay;
            _escapeMenuPatched = true;
        }

        _files.Invalidate(EscapeMenuPatcher.EscapeMenuVirtualPath);
        if (hotCoolOverlay is not null)
        {
            _files.Invalidate(EscapeMenuPatcher.HotCoolEscapeMenuVirtualPath);
        }

        _log?.Invoke("INFO", "mcm", "Patched EscapeMenu.ui with native 'Mods' button.");
        return true;
    }

    /// <summary>
    /// Polls live <c>EscapeMenu</c> visibility/handle on the game thread to bind or rebind the <c>"Mods"</c>
    /// button click handler cleanly across repeated opens and area transitions.
    /// </summary>
    public void Tick()
    {
        if (_disposed)
        {
            return;
        }

        if (_injectEscapeMenuButton && !_escapeMenuPatched)
        {
            EnsureEscapeMenuPatched();
        }

        if (_escapeMenuControlProvider is null)
        {
            return;
        }

        IUiControl? currentEscapeMenu;
        try
        {
            currentEscapeMenu = _escapeMenuControlProvider();
        }
        catch (Exception ex)
        {
            _log?.Invoke("WARN", "mcm", $"EscapeMenu control provider failed: {ex.Message}");
            return;
        }

        if (currentEscapeMenu is null)
        {
            if (_boundEscapeMenuControl is not null || _boundEscapeMenuHandle != nint.Zero)
            {
                DetachEscapeMenu();
            }

            return;
        }

        nint handle = currentEscapeMenu.NativeHandle;
        bool sameControl = handle != nint.Zero
            ? handle == _boundEscapeMenuHandle
            : ReferenceEquals(currentEscapeMenu, _boundEscapeMenuControl);

        if (!sameControl || _modsButtonClickSub is null)
        {
            AttachToEscapeMenu(currentEscapeMenu);
        }
    }

    /// <summary>
    /// Binds the click handler of <see cref="EscapeMenuPatcher.ModsButtonId"/> inside an open <c>EscapeMenu</c> tree
    /// (injecting a dynamic fallback button into <c>buttons_layout</c> if another mod replaced <c>EscapeMenu.ui</c> without it).
    /// </summary>
    /// <param name="escapeMenuRoot">Root control of the active <c>EscapeMenu</c>.</param>
    /// <returns><c>true</c> if the <c>"Mods"</c> button was found or injected and bound; otherwise <c>false</c>.</returns>
    public bool AttachToEscapeMenu(IUiControl escapeMenuRoot)
    {
        ArgumentNullException.ThrowIfNull(escapeMenuRoot);
        ObjectDisposedException.ThrowIf(_disposed, this);

        DetachEscapeMenu();

        IUiControl? modsButton = FindEscapeModsButton(escapeMenuRoot, out nint modsButtonHandle);

        if (modsButton is null && modsButtonHandle == nint.Zero)
        {
            // Fallback: if another mod completely replaced EscapeMenu.ui and omitted lece_mods_button,
            // dynamically attach our fallback button into buttons_layout so MCM stays reachable.
            IUiControl? buttonsLayout = escapeMenuRoot.Find("escape_menu_inner.buttons_layout")
                ?? escapeMenuRoot.Find("buttons_layout");
            if (buttonsLayout is not null)
            {
                string winId = $"__lece_escape_mods_{Environment.TickCount64}";
                IUiWindow dynamicBtnWin = _ui.CreateWindowInto(buttonsLayout, FallbackModsButtonUiPath, winId);
                _fallbackEscapeModsButtonWindow = dynamicBtnWin;
                modsButton = dynamicBtnWin.Find(EscapeMenuPatcher.ModsButtonId) ?? dynamicBtnWin;
                modsButtonHandle = modsButton.NativeHandle;
            }
        }

        IDisposable? clickSub = null;
        if (modsButton is IButton managedBtn &&
            (modsButton is not UiControlNode node || !node.IsNativeStockControl))
        {
            managedBtn.Clicked += HandleModsButtonClicked;
            clickSub = new ActionDisposable(() => managedBtn.Clicked -= HandleModsButtonClicked);
        }
        else if (modsButtonHandle != nint.Zero)
        {
            clickSub = _bridge.SubscribeNativeUiClick(modsButtonHandle, HandleModsButtonClicked);
        }
        else if (modsButton is IButton fallbackBtn)
        {
            fallbackBtn.Clicked += HandleModsButtonClicked;
            clickSub = new ActionDisposable(() => fallbackBtn.Clicked -= HandleModsButtonClicked);
        }

        if (clickSub is null)
        {
            return false;
        }

        lock (_gate)
        {
            _boundEscapeMenuControl = escapeMenuRoot;
            _boundEscapeMenuHandle = escapeMenuRoot.NativeHandle;
            _boundModsButtonHandle = modsButtonHandle;
            _modsButtonClickSub = clickSub;
        }

        _log?.Invoke("INFO", "mcm", "Bound Pause Menu 'Mods' button click handler.");
        return true;
    }

    /// <summary>Detaches any currently bound <c>EscapeMenu</c> click subscription and restores hidden frame visibility.</summary>
    public void DetachEscapeMenu()
    {
        IDisposable? clickSub;
        IUiWindow? dynamicBtn;
        IUiControl? hiddenInner;
        lock (_gate)
        {
            clickSub = _modsButtonClickSub;
            _modsButtonClickSub = null;
            dynamicBtn = _fallbackEscapeModsButtonWindow;
            _fallbackEscapeModsButtonWindow = null;
            _boundEscapeMenuControl = null;
            _boundEscapeMenuHandle = nint.Zero;
            _boundModsButtonHandle = nint.Zero;
            hiddenInner = _hiddenEscapeInnerFrame;
            _hiddenEscapeInnerFrame = null;
        }

        clickSub?.Dispose();

        if (dynamicBtn is { IsOpen: true })
        {
            try { dynamicBtn.Close(); }
            catch { }
        }

        if (hiddenInner is not null)
        {
            try { hiddenInner.Visible = true; }
            catch { }
        }
    }

    /// <summary>
    /// Opens the centralized Mod Configuration Menu, preferring Dear ImGui when <see cref="IOverlayService.IsAvailable"/>
    /// is <c>true</c> and automatically using the native <c>.ui</c> fallback panel otherwise.
    /// </summary>
    /// <param name="selectModId">Optional mod identifier to pre-select upon opening.</param>
    public void Open(string? selectModId = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        EnsureValidSelection(selectModId);

        McmRenderMode mode;
        if (_overlay.IsAvailable)
        {
            CloseNativeFallbackWindow();
            bool wasOverlayVisible = _overlay.IsVisible;
            lock (_gate)
            {
                _isOpen = true;
                _pendingWindowFocus = true;
                _turnedOverlayVisibleOnOpen = !wasOverlayVisible;
                _activeRenderMode = McmRenderMode.ImGui;
            }

            if (!wasOverlayVisible)
            {
                _overlay.IsVisible = true;
            }

            mode = McmRenderMode.ImGui;
        }
        else
        {
            lock (_gate)
            {
                _isOpen = true;
                _activeRenderMode = McmRenderMode.NativeUiFallback;
            }

            OpenNativeFallbackWindow();
            mode = McmRenderMode.NativeUiFallback;
        }

        _log?.Invoke("INFO", "mcm", $"Opened LECE Mod Configuration Menu ({mode}).");
        Opened?.Invoke(mode);
    }

    /// <summary>Closes the Mod Configuration Menu and cancels any active keybind capture.</summary>
    public void Close()
    {
        CancelKeybindCapture();

        bool wasOpen;
        McmRenderMode prevMode;
        bool shouldHideOverlay;
        lock (_gate)
        {
            wasOpen = _isOpen;
            prevMode = _activeRenderMode;
            shouldHideOverlay = _turnedOverlayVisibleOnOpen && prevMode == McmRenderMode.ImGui;
            _isOpen = false;
            _pendingWindowFocus = false;
            _turnedOverlayVisibleOnOpen = false;
            _activeRenderMode = McmRenderMode.Closed;
        }

        if (shouldHideOverlay && _overlay.IsVisible)
        {
            _overlay.IsVisible = false;
        }

        if (prevMode == McmRenderMode.NativeUiFallback || _fallbackWindow is not null)
        {
            CloseNativeFallbackWindow();
        }

        if (wasOpen)
        {
            Closed?.Invoke();
        }
    }

    /// <summary>Toggles the Mod Configuration Menu open or closed.</summary>
    public void Toggle()
    {
        if (IsOpen)
        {
            Close();
        }
        else
        {
            Open();
        }
    }

    /// <summary>Selects <paramref name="modId"/> in the MCM sidebar and loads its settings draft if not yet cached.</summary>
    public bool SelectMod(string modId)
    {
        if (string.IsNullOrWhiteSpace(modId))
        {
            return false;
        }

        IReadOnlyList<McmModEntry> mods = _hostAdapter.GetMods();
        McmModEntry? match = mods.FirstOrDefault(m => string.Equals(m.Id, modId, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            return false;
        }

        CancelKeybindCapture();
        lock (_gate)
        {
            _selectedModId = match.Id;
            _nativeSettingPage = 0;
            _statusBannerText = null;
        }

        EnsureDraftLoaded(match.Id);
        ModSelected?.Invoke(match.Id);

        if (_fallbackWindow is { IsOpen: true })
        {
            RefreshNativeFallbackUi();
        }

        return true;
    }

    /// <summary>Returns all mods matching the current <see cref="SearchQuery"/> (and optional faulted filter).</summary>
    public IReadOnlyList<McmModEntry> GetFilteredMods(string? overrideQuery = null)
    {
        IReadOnlyList<McmModEntry> all = _hostAdapter.GetMods();
        string query;
        bool faultedOnly;
        lock (_gate)
        {
            query = (overrideQuery ?? _searchQuery).Trim();
            faultedOnly = _faultedOnlyFilter;
        }

        if (query.Length == 0 && !faultedOnly)
        {
            return all;
        }

        var filtered = new List<McmModEntry>(all.Count);
        foreach (McmModEntry mod in all)
        {
            if (faultedOnly && mod.FaultCount == 0 && !mod.IsDisabled)
            {
                continue;
            }

            if (query.Length == 0 ||
                mod.Id.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                mod.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                (mod.CanonicalName?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                mod.Author.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                mod.Description.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                (mod.CanonicalDescription?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false))
            {
                filtered.Add(mod);
            }
        }

        return filtered;
    }

    /// <summary>Returns the parsed settings schema for <paramref name="modId"/>, or <c>null</c> if none exists.</summary>
    public McmSettingsSchema? GetModSchema(string modId) => _hostAdapter.GetSettingsSchema(modId);

    /// <summary>Returns the current committed setting values for <paramref name="modId"/>.</summary>
    public IReadOnlyDictionary<string, JsonNode?> GetCommittedValues(string modId) =>
        _hostAdapter.GetCommittedSettings(modId);

    /// <summary>Returns a cloned snapshot of the current in-memory draft values for <paramref name="modId"/>.</summary>
    public IReadOnlyDictionary<string, JsonNode?> GetDraftValues(string modId)
    {
        ModDraftState? state = EnsureDraftLoaded(modId);
        if (state is null)
        {
            return new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        }

        lock (_gate)
        {
            var copy = new Dictionary<string, JsonNode?>(state.Draft.Count, StringComparer.Ordinal);
            foreach (KeyValuePair<string, JsonNode?> kv in state.Draft)
            {
                copy[kv.Key] = kv.Value?.DeepClone();
            }

            return copy;
        }
    }

    /// <summary>Gets whether <paramref name="modId"/> has uncommitted draft edits in MCM.</summary>
    public bool HasUnsavedChanges(string modId)
    {
        lock (_gate)
        {
            return _drafts.TryGetValue(modId, out ModDraftState? state) && state.IsDirty;
        }
    }

    /// <summary>Gets current per-field validation errors for <paramref name="modId"/>.</summary>
    public IReadOnlyDictionary<string, string> GetValidationErrors(string modId)
    {
        lock (_gate)
        {
            return _drafts.TryGetValue(modId, out ModDraftState? state)
                ? new Dictionary<string, string>(state.ValidationErrors, StringComparer.Ordinal)
                : new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    /// <summary>Updates a single draft setting value for <paramref name="modId"/> and validates it against the schema.</summary>
    public bool SetDraftValue(string modId, string key, JsonNode? value) =>
        SetDraftValueCore(modId, key, value, preserveTextBuffer: false);

    private bool SetDraftValueCore(string modId, string key, JsonNode? value, bool preserveTextBuffer)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modId);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        ModDraftState? state = EnsureDraftLoaded(modId);
        if (state is null)
        {
            return false;
        }

        McmSettingField? field = state.Schema.Fields.FirstOrDefault(f => string.Equals(f.Key, key, StringComparison.Ordinal));
        if (field is null)
        {
            return false;
        }

        string? error = McmSettingsSchemaParser.ValidateValue(field, value);
        lock (_gate)
        {
            state.Draft[key] = error is null ? McmSettingsSchemaParser.NormalizeValue(field, value) : value?.DeepClone();
            if (error is not null)
            {
                state.ValidationErrors[key] = error;
            }
            else
            {
                state.ValidationErrors.Remove(key);
            }

            if (!preserveTextBuffer)
            {
                state.TextBuffers.Remove(key);
            }

            state.IsDirty = ComputeDirtyLocked(state);
        }

        return error is null;
    }

    /// <summary>Validates and persists all draft edits for <paramref name="modId"/> via <see cref="IMcmHostAdapter.SaveSettings"/>.</summary>
    public bool ApplyAndSave(string modId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modId);
        ModDraftState? state = EnsureDraftLoaded(modId);
        if (state is null)
        {
            return false;
        }

        Dictionary<string, JsonNode?> toSave;
        lock (_gate)
        {
            state.ValidationErrors.Clear();
            foreach (McmSettingField field in state.Schema.Fields)
            {
                state.Draft.TryGetValue(field.Key, out JsonNode? val);
                if (McmSettingsSchemaParser.ValidateValue(field, val) is { } err)
                {
                    state.ValidationErrors[field.Key] = err;
                }
            }

            if (state.ValidationErrors.Count > 0)
            {
                _statusBannerText = LeceText.IsZh
                    ? $"无法保存：{state.ValidationErrors.Count} 项设置无效。"
                    : $"Cannot save: {state.ValidationErrors.Count} invalid setting(s).";
                _statusBannerIsError = true;
                return false;
            }

            toSave = new Dictionary<string, JsonNode?>(state.Draft.Count, StringComparer.Ordinal);
            foreach (McmSettingField field in state.Schema.Fields)
            {
                state.Draft.TryGetValue(field.Key, out JsonNode? val);
                toSave[field.Key] = McmSettingsSchemaParser.NormalizeValue(field, val);
            }
        }

        _hostAdapter.SaveSettings(modId, toSave);

        lock (_gate)
        {
            state.Committed = CloneMap(toSave);
            state.Draft = CloneMap(toSave);
            state.TextBuffers.Clear();
            state.IsDirty = false;
            _statusBannerText = LeceText.IsZh
                ? $"已保存「{state.Schema.Title}」的设置。"
                : $"Saved settings for '{state.Schema.Title}'.";
            _statusBannerIsError = false;
        }

        _log?.Invoke("INFO", "mcm", $"Saved MCM settings for mod '{modId}'.");
        SettingsSaved?.Invoke(modId, toSave);

        if (_fallbackWindow is { IsOpen: true })
        {
            RefreshNativeFallbackUi();
        }

        return true;
    }

    /// <summary>Discards unsaved draft edits for <paramref name="modId"/>, reverting to committed values.</summary>
    public void DiscardDraft(string modId)
    {
        lock (_gate)
        {
            if (_drafts.TryGetValue(modId, out ModDraftState? state))
            {
                state.Draft = CloneMap(state.Committed);
                state.ValidationErrors.Clear();
                state.TextBuffers.Clear();
                state.IsDirty = false;
                _statusBannerText = LeceText.T("Discarded unsaved changes.", "已放弃未保存的更改。");
                _statusBannerIsError = false;
            }
        }

        if (_fallbackWindow is { IsOpen: true })
        {
            RefreshNativeFallbackUi();
        }
    }

    /// <summary>Resets all settings for <paramref name="modId"/> to schema defaults and persists immediately.</summary>
    public bool ResetToDefaults(string modId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modId);
        ModDraftState? state = EnsureDraftLoaded(modId);
        if (state is null)
        {
            return false;
        }

        _hostAdapter.ResetSettings(modId);
        IReadOnlyDictionary<string, JsonNode?> fresh = _hostAdapter.GetCommittedSettings(modId);

        lock (_gate)
        {
            state.Committed = CloneMap(fresh);
            state.Draft = CloneMap(fresh);
            state.ValidationErrors.Clear();
            state.TextBuffers.Clear();
            state.IsDirty = false;
            _statusBannerText = LeceText.IsZh
                ? $"已将「{state.Schema.Title}」的设置恢复为默认值。"
                : $"Reset '{state.Schema.Title}' settings to defaults.";
            _statusBannerIsError = false;
        }

        _log?.Invoke("INFO", "mcm", $"Reset MCM settings to defaults for mod '{modId}'.");
        SettingsReset?.Invoke(modId);

        if (_fallbackWindow is { IsOpen: true })
        {
            RefreshNativeFallbackUi();
        }

        return true;
    }

    /// <summary>Returns all registered keybinds belonging to <paramref name="modId"/>.</summary>
    public IReadOnlyList<KeybindEntry> GetModKeybinds(string modId) =>
        [.. _keybinds.Entries.Where(e => string.Equals(e.ModId, modId, StringComparison.OrdinalIgnoreCase))];

    /// <summary>Enters interactive key capture mode for <paramref name="keybindId"/>.</summary>
    public bool StartKeybindCapture(string keybindId)
    {
        if (string.IsNullOrWhiteSpace(keybindId) ||
            !_keybinds.Entries.Any(e => string.Equals(e.Id, keybindId, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        string trimmedId = keybindId.Trim();
        CancelKeybindCapture();

        bool needNativeKeySub;
        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }

            _capturingKeybindId = trimmedId;
            _statusBannerText = LeceText.T("Press any key (with optional Ctrl/Shift/Alt), or Escape to cancel...", "请按任意键（可带 Ctrl/Shift/Alt），按 Esc 取消…");
            _statusBannerIsError = false;
            needNativeKeySub = _activeRenderMode == McmRenderMode.NativeUiFallback;
        }

        // In native fallback mode, also listen directly to InputService.OnKey so rebinding works without ImGui!
        // Subscribe outside _gate to avoid lock-order inversion, then re-verify state under _gate to prevent leaks on concurrent Cancel/Dispose.
        if (needNativeKeySub)
        {
            IDisposable sub = _input.OnKey(HandleNativeKeybindCaptureKey, priority: -1000, allowWhenTextInputFocused: true);
            IDisposable? displaced = null;
            bool aborted = false;
            lock (_gate)
            {
                if (_disposed ||
                    _activeRenderMode != McmRenderMode.NativeUiFallback ||
                    !string.Equals(_capturingKeybindId, trimmedId, StringComparison.OrdinalIgnoreCase))
                {
                    aborted = true;
                }
                else
                {
                    displaced = _nativeKeyCaptureSub;
                    _nativeKeyCaptureSub = sub;
                }
            }

            displaced?.Dispose();
            if (aborted)
            {
                sub.Dispose();
                return false;
            }
        }

        return true;
    }

    /// <summary>Cancels any in-progress keybind capture.</summary>
    public void CancelKeybindCapture()
    {
        IDisposable? nativeSub;
        lock (_gate)
        {
            _capturingKeybindId = null;
            nativeSub = _nativeKeyCaptureSub;
            _nativeKeyCaptureSub = null;
        }

        nativeSub?.Dispose();
    }

    /// <summary>Completes an active keybind capture with <paramref name="chord"/> and persists via <see cref="IKeybindRegistry"/>.</summary>
    public bool CompleteKeybindCapture(KeyChord chord)
    {
        string? targetId;
        lock (_gate)
        {
            targetId = _capturingKeybindId;
        }

        if (string.IsNullOrWhiteSpace(targetId))
        {
            return false;
        }

        CancelKeybindCapture();
        return RebindKeybind(targetId, chord, out _);
    }

    /// <summary>Rebinds <paramref name="keybindId"/> via <see cref="IKeybindRegistry.Rebind"/>.</summary>
    public bool RebindKeybind(string keybindId, KeyChord newChord, out IReadOnlyList<KeybindConflict> conflicts)
    {
        bool ok = _keybinds.Rebind(keybindId, newChord, out conflicts);
        lock (_gate)
        {
            if (ok)
            {
                _statusBannerText = conflicts.Count > 0
                    ? (LeceText.IsZh
                        ? $"已将「{keybindId}」绑定为 {newChord}（与「{conflicts[0].ConflictingKeybindId}」冲突）。"
                        : $"Bound '{keybindId}' to {newChord} (conflict with '{conflicts[0].ConflictingKeybindId}').")
                    : (LeceText.IsZh
                        ? $"已将「{keybindId}」绑定为 {newChord}。"
                        : $"Bound '{keybindId}' to {newChord}.");
                _statusBannerIsError = conflicts.Count > 0;
            }
        }

        if (_fallbackWindow is { IsOpen: true })
        {
            RefreshNativeFallbackUi();
        }

        return ok;
    }

    /// <summary>Resets <paramref name="keybindId"/> to its default chord via <see cref="IKeybindRegistry.ResetBinding"/>.</summary>
    public bool ResetKeybind(string keybindId)
    {
        bool ok = _keybinds.ResetBinding(keybindId);
        if (ok)
        {
            lock (_gate)
            {
                _statusBannerText = LeceText.IsZh
                    ? $"已将按键绑定「{keybindId}」恢复默认。"
                    : $"Reset keybind '{keybindId}' to default.";
                _statusBannerIsError = false;
            }

            if (_fallbackWindow is { IsOpen: true })
            {
                RefreshNativeFallbackUi();
            }
        }

        return ok;
    }

    private void HandleModsButtonClicked()
    {
        if (_disposed)
        {
            return;
        }

        Open();
    }

    private IUiControl? FindEscapeModsButton(IUiControl escapeMenuRoot, out nint nativeHandle)
    {
        IUiControl? found = escapeMenuRoot.Find(EscapeMenuPatcher.ModsButtonControlPath)
            ?? escapeMenuRoot.Find("buttons_layout." + EscapeMenuPatcher.ModsButtonId)
            ?? escapeMenuRoot.Find(EscapeMenuPatcher.ModsButtonId);

        if (found is not null)
        {
            nativeHandle = found.NativeHandle;
            return found;
        }

        if (escapeMenuRoot.NativeHandle != nint.Zero)
        {
            nint h = _bridge.FindNativeUiChild(escapeMenuRoot.NativeHandle, EscapeMenuPatcher.ModsButtonControlPath);
            if (h == nint.Zero)
            {
                h = _bridge.FindNativeUiChild(escapeMenuRoot.NativeHandle, "buttons_layout." + EscapeMenuPatcher.ModsButtonId);
            }

            if (h == nint.Zero)
            {
                h = _bridge.FindNativeUiChild(escapeMenuRoot.NativeHandle, EscapeMenuPatcher.ModsButtonId);
            }

            if (h != nint.Zero)
            {
                nativeHandle = h;
                return _ui.WrapControl(h);
            }
        }

        nativeHandle = nint.Zero;
        return null;
    }

    private void HandleModsChanged()
    {
        var activeModIds = new HashSet<string>(
            _hostAdapter.GetMods().Select(static m => m.Id), StringComparer.OrdinalIgnoreCase);
        var loaderAdapter = _hostAdapter as LoaderMcmHostAdapter;
        lock (_gate)
        {
            // Drop clean cached schemas AND drafts belonging to permanently unloaded mods
            // (preserve dirty drafts during an active hot-reload cycle).
            string[] evictKeys =
            [
                .. _drafts
                    .Where(kv => !kv.Value.IsDirty
                        || (!activeModIds.Contains(kv.Key)
                            && !(loaderAdapter?.IsModReloading(kv.Key) ?? false)))
                    .Select(static kv => kv.Key),
            ];
            foreach (string key in evictKeys)
            {
                _drafts.Remove(key);
            }
        }

        if (_fallbackWindow is { IsOpen: true })
        {
            RefreshNativeFallbackUi();
        }
    }

    private void EnsureValidSelection(string? preferredModId = null)
    {
        IReadOnlyList<McmModEntry> mods = _hostAdapter.GetMods();
        if (mods.Count == 0)
        {
            lock (_gate) { _selectedModId = null; }
            return;
        }

        string? chosen = null;
        if (!string.IsNullOrWhiteSpace(preferredModId))
        {
            chosen = mods.FirstOrDefault(m => string.Equals(m.Id, preferredModId, StringComparison.OrdinalIgnoreCase))?.Id;
        }

        lock (_gate)
        {
            if (chosen is not null)
            {
                _selectedModId = chosen;
            }
            else if (_selectedModId is null || !mods.Any(m => string.Equals(m.Id, _selectedModId, StringComparison.OrdinalIgnoreCase)))
            {
                _selectedModId = mods[0].Id;
            }

            chosen = _selectedModId;
        }

        if (chosen is not null)
        {
            EnsureDraftLoaded(chosen);
        }
    }

    private ModDraftState? EnsureDraftLoaded(string modId)
    {
        lock (_gate)
        {
            if (_drafts.TryGetValue(modId, out ModDraftState? existing))
            {
                return existing;
            }
        }

        McmSettingsSchema? schema = _hostAdapter.GetSettingsSchema(modId);
        if (schema is null)
        {
            return null;
        }

        IReadOnlyDictionary<string, JsonNode?> committed = _hostAdapter.GetCommittedSettings(modId);
        var state = new ModDraftState
        {
            Schema = schema,
            Committed = CloneMap(committed),
            Draft = CloneMap(committed),
        };

        lock (_gate)
        {
            if (_drafts.TryGetValue(modId, out ModDraftState? raced))
            {
                return raced;
            }

            _drafts[modId] = state;
            return state;
        }
    }

    private static bool ComputeDirtyLocked(ModDraftState state)
    {
        foreach (McmSettingField field in state.Schema.Fields)
        {
            state.Committed.TryGetValue(field.Key, out JsonNode? committed);
            state.Draft.TryGetValue(field.Key, out JsonNode? draft);
            if (!McmSettingsSchemaParser.AreJsonValuesEqual(committed, draft))
            {
                return true;
            }
        }

        return false;
    }

    private static Dictionary<string, JsonNode?> CloneMap(IReadOnlyDictionary<string, JsonNode?> source)
    {
        var copy = new Dictionary<string, JsonNode?>(source.Count, StringComparer.Ordinal);
        foreach (KeyValuePair<string, JsonNode?> kv in source)
        {
            copy[kv.Key] = kv.Value?.DeepClone();
        }

        return copy;
    }

    // ── Dear ImGui Rendering (Primary Path when IOverlayService.IsAvailable == true) ───────────

    private void DrawMcmWindow(IOverlayDraw ui)
    {
        bool open;
        lock (_gate)
        {
            open = !_disposed && _isOpen && _activeRenderMode == McmRenderMode.ImGui;
        }

        if (!open)
        {
            return;
        }

        bool pushed = _cjkFont.Push(ui);
        try
        {
            DrawMcmWindowCore(ui);
        }
        finally
        {
            if (pushed)
            {
                ui.PopFont();
            }
        }
    }

    internal void DrawMcmTabBody(IOverlayDraw ui)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
        }

        bool pushed = _cjkFont.Push(ui);
        try
        {
            DrawMcmTabBodyCore(ui);
        }
        finally
        {
            if (pushed)
            {
                ui.PopFont();
            }
        }
    }

    private void DrawMcmWindowCore(IOverlayDraw ui)
    {
        bool open;
        bool focus;
        lock (_gate)
        {
            open = _isOpen && _activeRenderMode == McmRenderMode.ImGui;
            focus = _pendingWindowFocus;
            _pendingWindowFocus = false;
        }

        if (!open)
        {
            return;
        }

        float displayW = ui.State.DisplayWidth > 0 ? ui.State.DisplayWidth : 1920f;
        float displayH = ui.State.DisplayHeight > 0 ? ui.State.DisplayHeight : 1080f;
        float winW = Math.Clamp(displayW * 0.68f, 760f, 1180f);
        float winH = Math.Clamp(displayH * 0.72f, 520f, 820f);

        ui.SetNextWindowSize(winW, winH, focus ? OverlayCond.Appearing : OverlayCond.FirstUseEver);
        ui.SetNextWindowPos(displayW * 0.5f, displayH * 0.5f, OverlayCond.FirstUseEver, pivotX: 0.5f, pivotY: 0.5f);
        ui.SetNextWindowSizeConstraints(680f, 440f, displayW * 0.96f, displayH * 0.94f);
        ui.SetNextWindowBgAlpha(1.0f);

        bool stillOpen = true;
        ui.BeginWindow(LeceText.IsZh
            ? $"LECE 模组配置菜单 (v{SdkVersion.Current})###lece_mcm_window"
            : $"LECE Mod Configuration Menu (v{SdkVersion.Current})###lece_mcm_window", ref stillOpen);
        DrawMcmTabBodyCore(ui);
        ui.EndWindow();

        if (!stillOpen)
        {
            Close();
        }
    }

    /// <summary>Renders the full Skyrim-MCM two-pane interface into any <see cref="IOverlayDraw"/> container.</summary>
    internal void DrawMcmTabBodyCore(IOverlayDraw ui)
    {
        EnsureValidSelection();

        string? capturingId;
        lock (_gate)
        {
            capturingId = _capturingKeybindId;
        }

        ui.SetHotkeyCapture(capturingId is not null);

        IReadOnlyList<McmModEntry> allMods = _hostAdapter.GetMods();
        int faultedCount = allMods.Count(static m => m.FaultCount > 0 || m.IsDisabled);
        int keybindCount = _keybinds.Entries.Count;

        // Top summary header strip
        ui.BadgeChip(LeceText.IsZh
            ? string.Create(CultureInfo.InvariantCulture, $"{allMods.Count} 个模组")
            : string.Create(CultureInfo.InvariantCulture, $"{allMods.Count} Mod(s)"), OverlayColors.ChipOkBg, OverlayColors.Ok);
        ui.SameLine();
        if (faultedCount > 0)
        {
            ui.BadgeChip(LeceText.IsZh
                ? string.Create(CultureInfo.InvariantCulture, $"{faultedCount} 个异常")
                : string.Create(CultureInfo.InvariantCulture, $"{faultedCount} Issue(s)"), OverlayColors.ChipBadBg, OverlayColors.Bad);
            ui.SameLine();
        }

        ui.BadgeChip(LeceText.IsZh
            ? string.Create(CultureInfo.InvariantCulture, $"{keybindCount} 个按键绑定")
            : string.Create(CultureInfo.InvariantCulture, $"{keybindCount} Keybind(s)"), OverlayColors.ChipBg, OverlayColors.Accent);
        ui.SameLine();
        if (ui.SmallButton(LeceText.T("Refresh##mcm_refresh", "刷新##mcm_refresh")))
        {
            HandleModsChanged();
        }

        if (IsOpen)
        {
            ui.SameLine();
            if (ui.SmallButton(LeceText.T("Close##mcm_close_top", "关闭##mcm_close_top")))
            {
                Close();
            }
        }

        string? statusText;
        bool statusIsErr;
        lock (_gate)
        {
            statusText = _statusBannerText;
            statusIsErr = _statusBannerIsError;
        }

        if (!string.IsNullOrWhiteSpace(statusText))
        {
            ui.SameLine();
            ui.TextColored(statusIsErr ? OverlayColors.Warn : OverlayColors.Ok, statusText);
        }

        ui.Separator();

        // Left Sidebar: searchable mod list
        ui.BeginChild("mcm_sidebar", 290f, 0f, OverlayChildFlags.Borders);
        string search = SearchQuery;
        ui.SetNextItemWidth(-1f);
        OverlayInputTextResult searchRes = ui.InputText("##mcm_search", ref search, hint: LeceText.T("Search mods...", "搜索模组…"), maxLength: 128);
        if (searchRes.Changed)
        {
            SearchQuery = search;
        }

        if (faultedCount > 0)
        {
            bool onlyFaulted;
            lock (_gate) { onlyFaulted = _faultedOnlyFilter; }
            if (ui.Checkbox(LeceText.T("Show issues only##mcm_fault_filter", "仅显示异常##mcm_fault_filter"), ref onlyFaulted))
            {
                lock (_gate) { _faultedOnlyFilter = onlyFaulted; }
            }
        }

        ui.Separator();

        IReadOnlyList<McmModEntry> filtered = GetFilteredMods();
        string? selectedId = SelectedModId;
        if (filtered.Count == 0)
        {
            ui.TextDisabled(LeceText.T("No matching mods.", "没有匹配的模组。"));
        }
        else
        {
            foreach (McmModEntry mod in filtered)
            {
                ui.PushId(mod.Id);
                bool isSelected = string.Equals(mod.Id, selectedId, StringComparison.OrdinalIgnoreCase);
                bool hasUnsaved = HasUnsavedChanges(mod.Id);
                string suffix = hasUnsaved ? " *" : string.Empty;
                string statusTag = mod.IsDisabled ? LeceText.T(" [DISABLED]", " [已禁用]")
                    : mod.FaultCount > 0 ? (LeceText.IsZh
                        ? string.Create(CultureInfo.InvariantCulture, $" [故障 x{mod.FaultCount}]")
                        : string.Create(CultureInfo.InvariantCulture, $" [FAULT x{mod.FaultCount}]"))
                    : mod.IsHostBuiltIn ? LeceText.T(" [HOST]", " [宿主]")
                    : string.Empty;
                string rowLabel = $"{mod.Name} v{mod.Version}{statusTag}{suffix}##sel_{mod.Id}";

                if (ui.Selectable(rowLabel, isSelected))
                {
                    SelectMod(mod.Id);
                    selectedId = mod.Id;
                }

                ui.BeginItemTooltip();
                ui.TextColored(OverlayColors.Gold, $"{mod.Name} ({mod.Id})");
                if (!string.IsNullOrWhiteSpace(mod.Author))
                {
                    ui.TextDisabled(LeceText.IsZh ? $"作者：{mod.Author}" : $"Author: {mod.Author}");
                }

                if (!string.IsNullOrWhiteSpace(mod.Description))
                {
                    ui.TextWrapped(mod.Description);
                }

                ui.EndTooltip();
                ui.PopId();
            }
        }

        ui.EndChild();
        ui.SameLine();

        // Right Detail Pane: mod metadata, live editable settings, and rebindable keybinds
        ui.BeginChild("mcm_detail", 0f, 0f, OverlayChildFlags.Borders);
        McmModEntry? selectedMod = allMods.FirstOrDefault(m => string.Equals(m.Id, selectedId, StringComparison.OrdinalIgnoreCase));
        if (selectedMod is null)
        {
            ui.TextDisabled(LeceText.T("Select a mod from the list to inspect metadata, keybinds, and settings.", "从左侧列表选择一个模组，查看元数据、按键绑定与设置。"));
        }
        else
        {
            DrawModDetailPane(ui, selectedMod);
        }

        ui.EndChild();
    }

    private void DrawModDetailPane(IOverlayDraw ui, McmModEntry mod)
    {
        ui.PushId($"detail_{mod.Id}");

        // Header & status badges
        ui.TextColored(OverlayColors.Gold, mod.Name);
        ui.SameLine();
        ui.BadgeChip($"v{mod.Version}", OverlayColors.ChipBg, OverlayColors.Text);
        ui.SameLine();
        if (mod.IsDisabled)
        {
            ui.BadgeChip(LeceText.T("DISABLED", "已禁用"), OverlayColors.ChipBadBg, OverlayColors.Bad);
        }
        else if (mod.FaultCount > 0)
        {
            ui.BadgeChip(LeceText.IsZh
                ? string.Create(CultureInfo.InvariantCulture, $"故障 x{mod.FaultCount}")
                : string.Create(CultureInfo.InvariantCulture, $"FAULT x{mod.FaultCount}"), OverlayColors.ChipWarnBg, OverlayColors.Warn);
        }
        else if (mod.IsHostBuiltIn)
        {
            ui.BadgeChip(LeceText.T("HOST", "宿主"), OverlayColors.ChipBg, OverlayColors.Accent);
        }
        else
        {
            ui.BadgeChip(LeceText.T("ACTIVE", "已启用"), OverlayColors.ChipOkBg, OverlayColors.Ok);
        }

        if (!string.IsNullOrWhiteSpace(mod.Author))
        {
            ui.TextDisabled(LeceText.IsZh
                ? $"ID：{mod.Id}  |  作者：{mod.Author}  |  世代：{mod.Generation}"
                : $"ID: {mod.Id}  |  Author: {mod.Author}  |  Gen: {mod.Generation}");
        }
        else
        {
            ui.TextDisabled(LeceText.IsZh
                ? $"ID：{mod.Id}  |  世代：{mod.Generation}"
                : $"ID: {mod.Id}  |  Gen: {mod.Generation}");
        }

        if (!string.IsNullOrWhiteSpace(mod.Description))
        {
            ui.Spacing();
            ui.TextWrapped(mod.Description);
        }

        if (mod.Depends.Count > 0)
        {
            ui.TextDisabled(LeceText.IsZh
                ? $"依赖：{string.Join("、", mod.Depends)}"
                : $"Depends: {string.Join(", ", mod.Depends)}");
        }

        if (mod.AvgFrameMicroseconds > 0.0 || mod.PeakFrameMicroseconds > 0.0)
        {
            ui.TextDisabled(LeceText.IsZh
                ? string.Create(CultureInfo.InvariantCulture, $"帧 CPU：平均 {mod.AvgFrameMicroseconds:F1} 微秒 / 峰值 {mod.PeakFrameMicroseconds:F1} 微秒")
                : string.Create(CultureInfo.InvariantCulture, $"Frame CPU: avg {mod.AvgFrameMicroseconds:F1} us / peak {mod.PeakFrameMicroseconds:F1} us"));
        }

        if (mod.IsDisabled && !string.IsNullOrWhiteSpace(mod.DisabledReason))
        {
            ui.TextColored(OverlayColors.Bad, LeceText.IsZh ? $"已禁用：{mod.DisabledReason}" : $"Disabled: {mod.DisabledReason}");
        }
        else if (!string.IsNullOrWhiteSpace(mod.LastFaultMessage))
        {
            ui.TextColored(OverlayColors.Warn, LeceText.IsZh ? $"上次故障：{mod.LastFaultMessage}" : $"Last fault: {mod.LastFaultMessage}");
        }

        ui.Separator();

        // Section 1: Settings
        DrawModSettingsSection(ui, mod);

        ui.Spacing();
        ui.Separator();

        // Section 2: Keybinds
        DrawModKeybindsSection(ui, mod);

        ui.PopId();
    }

    private void DrawModSettingsSection(IOverlayDraw ui, McmModEntry mod)
    {
        ModDraftState? state = EnsureDraftLoaded(mod.Id);
        ui.SeparatorText(LeceText.T("Settings", "设置"));
        if (state is null || state.Schema.Fields.Count == 0)
        {
            ui.TextDisabled(LeceText.T("This mod does not declare any editable settings (no settings.json).", "此模组没有声明任何可编辑的设置（无 settings.json）。"));
            return;
        }

        // Group fields by Category preserving declaration order.
        var categories = new List<(string Name, List<McmSettingField> Fields)>();
        var catLookup = new Dictionary<string, List<McmSettingField>>(StringComparer.OrdinalIgnoreCase);
        foreach (McmSettingField field in state.Schema.Fields)
        {
            string catName = string.IsNullOrWhiteSpace(field.Category) ? "General" : field.Category;
            if (!catLookup.TryGetValue(catName, out List<McmSettingField>? list))
            {
                list = [];
                catLookup[catName] = list;
                categories.Add((catName, list));
            }

            list.Add(field);
        }

        IReadOnlyDictionary<string, JsonNode?> draftSnapshot = GetDraftValues(mod.Id);

        foreach ((string catName, List<McmSettingField> fields) in categories)
        {
            bool useHeader = categories.Count > 1 || !string.Equals(catName, "General", StringComparison.OrdinalIgnoreCase);
            if (useHeader)
            {
                string displayName = string.Equals(catName, "General", StringComparison.OrdinalIgnoreCase)
                    ? LeceText.T("General", "通用")
                    : catName;
                // LOV1 BeginCollapsingHeader uses a skip-offset jump in the native replayer;
                // always emit body commands between BeginCollapsingHeader and EndCollapsingHeader.
                ui.BeginCollapsingHeader($"{displayName}##cat_{mod.Id}_{catName}", OverlayTreeNodeFlags.DefaultOpen);
            }

            foreach (McmSettingField field in fields)
            {
                bool conditionMet = McmSettingsSchemaParser.IsConditionSatisfied(field, draftSnapshot);
                if (!conditionMet)
                {
                    ui.BeginDisabled(true);
                }

                DrawSettingFieldControl(ui, mod.Id, state, field);

                if (!conditionMet)
                {
                    ui.EndDisabled();
                }
            }

            if (useHeader)
            {
                ui.EndCollapsingHeader();
            }
        }

        ui.Spacing();
        bool isDirty = HasUnsavedChanges(mod.Id);
        int errorCount = GetValidationErrors(mod.Id).Count;

        ui.BeginDisabled(!isDirty || errorCount > 0);
        if (ui.Button(LeceText.IsZh ? $"应用/保存##save_{mod.Id}" : $"Apply / Save##save_{mod.Id}", 135f, 0f))
        {
            ApplyAndSave(mod.Id);
        }

        ui.EndDisabled();

        ui.SameLine();
        ui.BeginDisabled(!isDirty);
        if (ui.Button(LeceText.IsZh ? $"放弃##discard_{mod.Id}" : $"Discard##discard_{mod.Id}", 95f, 0f))
        {
            DiscardDraft(mod.Id);
        }

        ui.EndDisabled();

        ui.SameLine();
        if (ui.Button(LeceText.IsZh ? $"恢复默认##reset_{mod.Id}" : $"Reset to Defaults##reset_{mod.Id}", 155f, 0f))
        {
            ResetToDefaults(mod.Id);
        }

        if (isDirty)
        {
            ui.SameLine();
            ui.TextColored(OverlayColors.Warn, LeceText.T("Unsaved changes", "有未保存的更改"));
        }
    }

    private void DrawSettingFieldControl(IOverlayDraw ui, string modId, ModDraftState state, McmSettingField field)
    {
        ui.PushId(field.Key);

        JsonNode? current;
        string? validationError;
        lock (_gate)
        {
            state.Draft.TryGetValue(field.Key, out current);
            state.ValidationErrors.TryGetValue(field.Key, out validationError);
        }

        string labelWithUnit = string.IsNullOrWhiteSpace(field.Unit)
            ? field.Label
            : $"{field.Label} ({field.Unit})";

        switch (field.Kind)
        {
            case McmSettingKind.Bool:
            {
                bool val = current is JsonValue jv && jv.GetValueKind() is JsonValueKind.True or JsonValueKind.False
                    ? jv.GetValue<bool>()
                    : false;
                if (ui.Checkbox($"{labelWithUnit}##v", ref val))
                {
                    SetDraftValue(modId, field.Key, JsonValue.Create(val));
                }

                DrawFieldTooltip(ui, field);
                break;
            }

            case McmSettingKind.Integer:
            {
                int val = McmSettingsSchemaParser.TryReadDouble(current, out double d) ? (int)Math.Round(d) : 0;
                ui.SetNextItemWidth(240f);
                bool changed;
                if (field.Min is double min && field.Max is double max && max > min && (max - min) <= 100_000.0)
                {
                    changed = ui.SliderInt($"{labelWithUnit}##v", ref val, (int)Math.Round(min), (int)Math.Round(max));
                }
                else
                {
                    int step = field.Step is double st && st >= 1.0 ? (int)Math.Round(st) : 1;
                    changed = ui.InputInt($"{labelWithUnit}##v", ref val, step);
                }

                DrawFieldTooltip(ui, field);
                if (changed)
                {
                    SetDraftValue(modId, field.Key, JsonValue.Create(val));
                }

                break;
            }

            case McmSettingKind.Number:
            {
                float val = McmSettingsSchemaParser.TryReadDouble(current, out double d) ? (float)d : 0f;
                ui.SetNextItemWidth(240f);
                if (field.Min is double min && field.Max is double max && max > min && (max - min) <= 100_000.0)
                {
                    if (ui.SliderFloat($"{labelWithUnit}##v", ref val, (float)min, (float)max, "%.2f"))
                    {
                        double rounded = field.Step is double st && st > 0
                            ? Math.Round(val / st) * st
                            : Math.Round(val, 4);
                        SetDraftValue(modId, field.Key, JsonValue.Create(rounded));
                    }
                }
                else
                {
                    string buf = GetOrCreateTextBuffer(state, field.Key, val.ToString("G", CultureInfo.InvariantCulture));
                    OverlayInputTextResult res = ui.InputText($"{labelWithUnit}##v", ref buf, maxLength: 64, flags: OverlayInputTextFlags.CharsDecimal);
                    if (res.Changed)
                    {
                        StoreTextBuffer(state, field.Key, buf);
                        if (double.TryParse(buf, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) &&
                            double.IsFinite(parsed))
                        {
                            SetDraftValueCore(modId, field.Key, JsonValue.Create(parsed), preserveTextBuffer: true);
                        }
                        else
                        {
                            lock (_gate)
                            {
                                state.ValidationErrors[field.Key] = LeceText.T("Must be a finite number.", "必须是有限数值。");
                                state.IsDirty = true;
                            }
                        }
                    }
                }

                DrawFieldTooltip(ui, field);
                break;
            }

            case McmSettingKind.Choice:
            {
                IReadOnlyList<McmChoiceOption> opts = field.EffectiveOptions;
                if (opts.Count > 0)
                {
                    string curVal = McmSettingsSchemaParser.NodeToScalarString(current);
                    int idx = 0;
                    string[] labels = new string[opts.Count];
                    for (int i = 0; i < opts.Count; i++)
                    {
                        labels[i] = opts[i].Label;
                        if (string.Equals(opts[i].Value, curVal, StringComparison.Ordinal))
                        {
                            idx = i;
                        }
                    }

                    ui.SetNextItemWidth(260f);
                    if (ui.Combo($"{labelWithUnit}##v", ref idx, labels) && idx >= 0 && idx < opts.Count)
                    {
                        SetDraftValue(modId, field.Key, JsonValue.Create(opts[idx].Value));
                    }
                }
                else
                {
                    string text = McmSettingsSchemaParser.NodeToScalarString(current);
                    ui.SetNextItemWidth(260f);
                    OverlayInputTextResult res = ui.InputText($"{labelWithUnit}##v", ref text, maxLength: 256);
                    if (res.Changed)
                    {
                        SetDraftValue(modId, field.Key, JsonValue.Create(text));
                    }
                }

                DrawFieldTooltip(ui, field);
                break;
            }

            case McmSettingKind.Choices:
            {
                ui.Text(labelWithUnit);
                DrawFieldTooltip(ui, field);
                var selectedSet = new HashSet<string>(StringComparer.Ordinal);
                if (current is JsonArray arr)
                {
                    foreach (JsonNode? elem in arr)
                    {
                        selectedSet.Add(McmSettingsSchemaParser.NodeToScalarString(elem));
                    }
                }

                ui.Indent(14f);
                foreach (McmChoiceOption opt in field.EffectiveOptions)
                {
                    bool isChecked = selectedSet.Contains(opt.Value);
                    if (ui.Checkbox($"{opt.Label}##opt_{opt.Value}", ref isChecked))
                    {
                        if (isChecked)
                        {
                            selectedSet.Add(opt.Value);
                        }
                        else
                        {
                            selectedSet.Remove(opt.Value);
                        }

                        var updated = new JsonArray();
                        foreach (McmChoiceOption ordered in field.EffectiveOptions)
                        {
                            if (selectedSet.Contains(ordered.Value))
                            {
                                updated.Add(JsonValue.Create(ordered.Value));
                            }
                        }

                        SetDraftValue(modId, field.Key, updated);
                    }
                }

                ui.Unindent(14f);
                break;
            }

            case McmSettingKind.Range:
            {
                double low = field.Min ?? 0.0;
                double high = field.Max ?? 100.0;
                if (current is JsonArray { Count: 2 } pair)
                {
                    if (McmSettingsSchemaParser.TryReadDouble(pair[0], out double l)) low = l;
                    if (McmSettingsSchemaParser.TryReadDouble(pair[1], out double h)) high = h;
                }

                ui.Text(labelWithUnit);
                DrawFieldTooltip(ui, field);

                if (field.IsIntegerRange)
                {
                    int lo = (int)Math.Round(low);
                    int hi = (int)Math.Round(high);
                    bool changedLo;
                    bool changedHi;
                    ui.SetNextItemWidth(130f);
                    if (field.Min is double rMin && field.Max is double rMax && rMax > rMin && (rMax - rMin) <= 100_000.0)
                    {
                        changedLo = ui.SliderInt(LeceText.T("Min##lo", "最小##lo"), ref lo, (int)Math.Round(rMin), (int)Math.Round(rMax));
                        ui.SameLine();
                        ui.SetNextItemWidth(130f);
                        changedHi = ui.SliderInt(LeceText.T("Max##hi", "最大##hi"), ref hi, (int)Math.Round(rMin), (int)Math.Round(rMax));
                    }
                    else
                    {
                        changedLo = ui.InputInt(LeceText.T("Min##lo", "最小##lo"), ref lo);
                        ui.SameLine();
                        ui.SetNextItemWidth(130f);
                        changedHi = ui.InputInt(LeceText.T("Max##hi", "最大##hi"), ref hi);
                    }

                    if (changedLo || changedHi)
                    {
                        if (lo > hi)
                        {
                            if (changedLo) hi = lo;
                            else lo = hi;
                        }

                        SetDraftValue(modId, field.Key, new JsonArray(JsonValue.Create(lo), JsonValue.Create(hi)));
                    }
                }
                else
                {
                    float lo = (float)low;
                    float hi = (float)high;
                    (float rMin, float rMax) = ComputeFloatRangeSliderBounds(field, low, high);
                    ui.SetNextItemWidth(130f);
                    bool changedLo = ui.SliderFloat(LeceText.T("Min##lo", "最小##lo"), ref lo, rMin, rMax, "%.2f");
                    ui.SameLine();
                    ui.SetNextItemWidth(130f);
                    bool changedHi = ui.SliderFloat(LeceText.T("Max##hi", "最大##hi"), ref hi, rMin, rMax, "%.2f");
                    if (changedLo || changedHi)
                    {
                        if (lo > hi)
                        {
                            if (changedLo) hi = lo;
                            else lo = hi;
                        }

                        SetDraftValue(modId, field.Key, new JsonArray(JsonValue.Create((double)lo), JsonValue.Create((double)hi)));
                    }
                }

                break;
            }

            case McmSettingKind.String:
            {
                string val = McmSettingsSchemaParser.NodeToScalarString(current);
                int maxLen = Math.Clamp(field.MaxLength ?? 512, 32, 16384);
                ui.SetNextItemWidth(300f);
                OverlayInputTextResult res = ui.InputText($"{labelWithUnit}##v", ref val, maxLength: maxLen);
                DrawFieldTooltip(ui, field);
                if (res.Changed)
                {
                    SetDraftValue(modId, field.Key, JsonValue.Create(val));
                }

                break;
            }

            case McmSettingKind.Json:
            {
                string raw = GetOrCreateTextBuffer(state, field.Key, current?.ToJsonString() ?? "[]");
                ui.SetNextItemWidth(320f);
                OverlayInputTextResult res = ui.InputText($"{labelWithUnit}##v", ref raw, maxLength: 16384);
                DrawFieldTooltip(ui, field);
                if (res.Changed)
                {
                    StoreTextBuffer(state, field.Key, raw);
                    try
                    {
                        JsonNode? parsed = JsonNode.Parse(raw);
                        SetDraftValueCore(modId, field.Key, parsed, preserveTextBuffer: true);
                    }
                    catch (JsonException ex)
                    {
                        lock (_gate)
                        {
                            state.ValidationErrors[field.Key] = LeceText.IsZh ? $"无效的 JSON：{ex.Message}" : $"Invalid JSON: {ex.Message}";
                            state.IsDirty = true;
                        }
                    }
                }

                break;
            }
        }

        if (!string.IsNullOrWhiteSpace(validationError))
        {
            ui.TextColored(OverlayColors.Bad, $"  {validationError}");
        }

        ui.PopId();
    }

    private static void DrawFieldTooltip(IOverlayDraw ui, McmSettingField field)
    {
        if (string.IsNullOrWhiteSpace(field.Description) && string.IsNullOrWhiteSpace(field.Applies))
        {
            return;
        }

        ui.BeginItemTooltip();
        if (!string.IsNullOrWhiteSpace(field.Description))
        {
            ui.TextWrapped(field.Description);
        }

        if (field.DefaultValue is not null)
        {
            ui.TextDisabled(LeceText.IsZh
                ? $"默认值：{field.DefaultValue.ToJsonString()}"
                : $"Default: {field.DefaultValue.ToJsonString()}");
        }

        if (!string.IsNullOrWhiteSpace(field.Applies))
        {
            string applies = string.Equals(field.Applies, "now", StringComparison.OrdinalIgnoreCase)
                ? LeceText.T("now", "立即")
                : field.Applies;
            ui.TextDisabled(LeceText.IsZh ? $"适用于：{applies}" : $"Applies: {applies}");
        }

        ui.EndTooltip();
    }

    private void DrawModKeybindsSection(IOverlayDraw ui, McmModEntry mod)
    {
        ui.SeparatorText(LeceText.T("Keybinds", "按键绑定"));
        IReadOnlyList<KeybindEntry> modKeybinds = GetModKeybinds(mod.Id);
        if (modKeybinds.Count == 0)
        {
            ui.TextDisabled(LeceText.T("No registered keybinds for this mod.", "此模组没有注册任何按键绑定。"));
            return;
        }

        string? capturingId;
        lock (_gate) { capturingId = _capturingKeybindId; }

        IReadOnlyList<KeybindConflict> allConflicts = _keybinds.Conflicts;

        ui.BeginTable($"kb_table_{mod.Id}", 4, OverlayTableFlags.DataTable, outerWidth: 0f, outerHeight: Math.Min(220f, 34f + (modKeybinds.Count * 28f)));
        ui.TableSetupColumn(LeceText.T("Action", "动作"), OverlayTableColumnFlags.WidthStretch, 0.36f);
        ui.TableSetupColumn(LeceText.T("Binding", "绑定"), OverlayTableColumnFlags.WidthStretch, 0.24f);
        ui.TableSetupColumn(LeceText.T("Default", "默认"), OverlayTableColumnFlags.WidthStretch, 0.18f);
        ui.TableSetupColumn(LeceText.T("Controls", "控制"), OverlayTableColumnFlags.WidthStretch, 0.22f);
        ui.TableHeadersRow();

        foreach (KeybindEntry entry in modKeybinds)
        {
            ui.PushId(entry.Id);
            ui.TableNextRow();

            ui.TableNextColumn();
            ui.Text(entry.DisplayName);

            ui.TableNextColumn();
            bool isCapturing = string.Equals(capturingId, entry.Id, StringComparison.OrdinalIgnoreCase);
            bool hasConflict = allConflicts.Any(c =>
                string.Equals(c.KeybindId, entry.Id, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(c.ConflictingKeybindId, entry.Id, StringComparison.OrdinalIgnoreCase));

            if (isCapturing)
            {
                ui.BadgeChip(LeceText.T("Press key...", "请按键…"), OverlayColors.ChipWarnBg, OverlayColors.Warn);
            }
            else if (hasConflict)
            {
                ui.TextColored(OverlayColors.Warn, $"{entry.CurrentChord} (!)");
            }
            else
            {
                ui.Text(entry.CurrentChord.ToString());
            }

            ui.TableNextColumn();
            ui.TextDisabled(entry.DefaultChord.ToString());

            ui.TableNextColumn();
            if (isCapturing)
            {
                if (ui.SmallButton(LeceText.T("Cancel##cancel", "取消##cancel")))
                {
                    CancelKeybindCapture();
                }
            }
            else
            {
                if (ui.SmallButton(LeceText.T("Rebind##rebind", "重新绑定##rebind")))
                {
                    StartKeybindCapture(entry.Id);
                }

                ui.SameLine();
                if (ui.SmallButton(LeceText.T("Reset##reset", "重置##reset")))
                {
                    ResetKeybind(entry.Id);
                }
            }

            ui.PopId();
        }

        ui.EndTable();
    }

    private string GetOrCreateTextBuffer(ModDraftState state, string key, string fallback)
    {
        lock (_gate)
        {
            if (state.TextBuffers.TryGetValue(key, out string? existing))
            {
                return existing;
            }

            state.TextBuffers[key] = fallback;
            return fallback;
        }
    }

    private void StoreTextBuffer(ModDraftState state, string key, string value)
    {
        lock (_gate)
        {
            state.TextBuffers[key] = value;
        }
    }

    // ── Overlay Event Handlers ─────────────────────────────────────────────────────────────────

    private void OnOverlayVisibilityChanged(bool visible)
    {
        // Guard against stale queued VisibilityChanged(false) events drained after a subsequent Open().
        if (!visible && !_overlay.IsVisible && ActiveRenderMode == McmRenderMode.ImGui)
        {
            Close();
        }
    }

    private void OnOverlayShortcutPressed(OverlayShortcut shortcut)
    {
        if (shortcut != OverlayShortcut.Escape)
        {
            return;
        }

        if (CapturingKeybindId is not null)
        {
            CancelKeybindCapture();
        }
        else if (ActiveRenderMode == McmRenderMode.ImGui && IsOpen)
        {
            Close();
        }
    }

    private void OnOverlayHotkeyCaptured(ushort virtualKey)
    {
        if (CapturingKeybindId is null)
        {
            return;
        }

        // Escape cancels capture; ignore bare modifier keys (Shift/Ctrl/Alt).
        if (virtualKey == 0x1B)
        {
            CancelKeybindCapture();
            return;
        }

        if (IsModifierVirtualKey(virtualKey))
        {
            return;
        }

        KeyChord chord = KeyChord.FromKey(virtualKey, _input.ActiveModifiers);
        CompleteKeybindCapture(chord);
    }

    private void HandleNativeKeybindCaptureKey(KeyEventArgs args)
    {
        if (CapturingKeybindId is null || !args.IsDown || args.IsRepeat)
        {
            return;
        }

        args.Handled = true;
        if (args.VirtualKey == 0x1B)
        {
            CancelKeybindCapture();
            return;
        }

        if (IsModifierVirtualKey(args.VirtualKey))
        {
            return;
        }

        CompleteKeybindCapture(KeyChord.FromKey(args.VirtualKey, args.Modifiers));
    }

    private static bool IsModifierVirtualKey(int vk) =>
        vk is 0x10 or 0x11 or 0x12 or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5 or 0x5B or 0x5C;

    // ── Native .ui Fallback Panel (when IOverlayService.IsAvailable == false) ──────────────────

    private void OpenNativeFallbackWindow()
    {
        if (_fallbackWindow is { IsOpen: true })
        {
            _fallbackWindow.Visible = true;
            RefreshNativeFallbackUi();
            return;
        }

        // If EscapeMenu is currently open, hide escape_menu_inner while the native MCM panel is open
        // so the pause state remains active without overlapping click targets.
        IUiControl? escapeRoot;
        lock (_gate) { escapeRoot = _boundEscapeMenuControl; }
        IUiControl? parentForFallback = escapeRoot;
        if (escapeRoot is not null)
        {
            IUiControl? inner = string.Equals(escapeRoot.Id, "escape_menu_inner", StringComparison.OrdinalIgnoreCase)
                ? escapeRoot
                : escapeRoot.Find("escape_menu_inner");
            if (inner is not null)
            {
                if (ReferenceEquals(inner, escapeRoot))
                {
                    // Do not parent the fallback window under a control we are about to hide.
                    parentForFallback = null;
                }

                try
                {
                    inner.Visible = false;
                    lock (_gate) { _hiddenEscapeInnerFrame = inner; }
                }
                catch { }
            }
        }

        IUiWindow win = parentForFallback is not null
            ? _ui.CreateWindowInto(parentForFallback, NativeFallbackUiPath, NativeFallbackWindowId)
            : _ui.Load(NativeFallbackUiPath, NativeFallbackWindowId);

        _fallbackWindow = win;
        WireNativeFallbackControls(win);
        RefreshNativeFallbackUi();
    }

    private void CloseNativeFallbackWindow()
    {
        IUiWindow? win = _fallbackWindow;
        _fallbackWindow = null;

        if (win is { IsOpen: true })
        {
            try { win.Close(); }
            catch { }
        }

        IUiControl? hiddenInner;
        lock (_gate)
        {
            hiddenInner = _hiddenEscapeInnerFrame;
            _hiddenEscapeInnerFrame = null;
        }

        if (hiddenInner is not null)
        {
            try { hiddenInner.Visible = true; }
            catch { }
        }
    }

    private void WireNativeFallbackControls(IUiWindow win)
    {
        if (win.Find<IButton>("mcm_close_btn") is { } closeBtn)
        {
            closeBtn.Clicked += Close;
        }

        if (win.Find<IButton>("mcm_close_footer_btn") is { } closeFooter)
        {
            closeFooter.Clicked += Close;
        }

        if (win.Find<ITextBox>("mcm_search_box") is { } searchBox)
        {
            searchBox.TextChanged += text =>
            {
                if (_suppressNativeUiEvents) return;
                SearchQuery = text;
            };
        }

        if (win.Find<IButton>("mcm_mod_prev") is { } modPrev)
        {
            modPrev.Clicked += () =>
            {
                if (_nativeModPage > 0)
                {
                    _nativeModPage--;
                    RefreshNativeFallbackUi();
                }
            };
        }

        if (win.Find<IButton>("mcm_mod_next") is { } modNext)
        {
            modNext.Clicked += () =>
            {
                IReadOnlyList<McmModEntry> filtered = GetFilteredMods();
                int maxPage = Math.Max(0, (filtered.Count - 1) / NativeModSlots);
                if (_nativeModPage < maxPage)
                {
                    _nativeModPage++;
                    RefreshNativeFallbackUi();
                }
            };
        }

        for (int i = 0; i < NativeModSlots; i++)
        {
            int slotIndex = i;
            if (win.Find<IButton>($"mcm_mod_btn_{slotIndex}") is { } modBtn)
            {
                modBtn.Clicked += () =>
                {
                    if (slotIndex < _nativeDisplayedMods.Count)
                    {
                        SelectMod(_nativeDisplayedMods[slotIndex].Id);
                    }
                };
            }
        }

        if (win.Find<IButton>("mcm_set_prev") is { } setPrev)
        {
            setPrev.Clicked += () =>
            {
                if (_nativeSettingPage > 0)
                {
                    _nativeSettingPage--;
                    RefreshNativeFallbackUi();
                }
            };
        }

        if (win.Find<IButton>("mcm_set_next") is { } setNext)
        {
            setNext.Clicked += () =>
            {
                if (SelectedModId is { } mid && GetModSchema(mid) is { } schema)
                {
                    int maxPage = Math.Max(0, (schema.Fields.Count - 1) / NativeSettingSlots);
                    if (_nativeSettingPage < maxPage)
                    {
                        _nativeSettingPage++;
                        RefreshNativeFallbackUi();
                    }
                }
            };
        }

        for (int i = 0; i < NativeSettingSlots; i++)
        {
            int rowIndex = i;
            if (win.Find<ICheckBox>($"mcm_set_chk_{rowIndex}") is { } chk)
            {
                chk.CheckedChanged += isChecked =>
                {
                    if (_suppressNativeUiEvents || SelectedModId is not { } mid || rowIndex >= _nativeDisplayedFields.Count)
                    {
                        return;
                    }

                    McmSettingField field = _nativeDisplayedFields[rowIndex];
                    if (field.Kind == McmSettingKind.Bool)
                    {
                        SetDraftValue(mid, field.Key, JsonValue.Create(isChecked));
                        RefreshNativeStatusLabel();
                    }
                };
            }

            if (win.Find<ITextBox>($"mcm_set_txt_{rowIndex}") is { } txt)
            {
                txt.TextChanged += text =>
                {
                    if (_suppressNativeUiEvents || SelectedModId is not { } mid || rowIndex >= _nativeDisplayedFields.Count)
                    {
                        return;
                    }

                    ApplyNativeTextBoxEdit(mid, _nativeDisplayedFields[rowIndex], text);
                    RefreshNativeStatusLabel();
                };
            }

            if (win.Find<IButton>($"mcm_set_cycle_{rowIndex}") is { } cycleBtn)
            {
                cycleBtn.Clicked += () =>
                {
                    if (_suppressNativeUiEvents || SelectedModId is not { } mid || rowIndex >= _nativeDisplayedFields.Count)
                    {
                        return;
                    }

                    CycleNativeChoiceSetting(mid, _nativeDisplayedFields[rowIndex]);
                    RefreshNativeFallbackUi();
                };
            }
        }

        if (win.Find<IButton>("mcm_apply_btn") is { } applyBtn)
        {
            applyBtn.Clicked += () =>
            {
                if (SelectedModId is { } mid)
                {
                    ApplyAndSave(mid);
                }
            };
        }

        if (win.Find<IButton>("mcm_reset_btn") is { } resetBtn)
        {
            resetBtn.Clicked += () =>
            {
                if (SelectedModId is { } mid)
                {
                    ResetToDefaults(mid);
                }
            };
        }
    }

    private void ApplyNativeTextBoxEdit(string modId, McmSettingField field, string text)
    {
        switch (field.Kind)
        {
            case McmSettingKind.Integer:
                if (long.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long iv))
                {
                    SetDraftValue(modId, field.Key, JsonValue.Create(iv));
                }

                break;

            case McmSettingKind.Number:
                if (double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double dv))
                {
                    SetDraftValue(modId, field.Key, JsonValue.Create(dv));
                }

                break;

            case McmSettingKind.Range:
            {
                if (TryParseRangeText(text, out double lo, out double hi))
                {
                    JsonNode pair = field.IsIntegerRange
                        ? new JsonArray(JsonValue.Create((long)Math.Round(lo)), JsonValue.Create((long)Math.Round(hi)))
                        : new JsonArray(JsonValue.Create(lo), JsonValue.Create(hi));
                    SetDraftValue(modId, field.Key, pair);
                }

                break;
            }

            case McmSettingKind.Json:
            case McmSettingKind.Choices:
                try
                {
                    SetDraftValue(modId, field.Key, JsonNode.Parse(text));
                }
                catch (JsonException)
                {
                }

                break;

            default:
                SetDraftValue(modId, field.Key, JsonValue.Create(text));
                break;
        }
    }

    private void CycleNativeChoiceSetting(string modId, McmSettingField field)
    {
        if (field.EffectiveOptions.Count == 0)
        {
            return;
        }

        IReadOnlyDictionary<string, JsonNode?> draft = GetDraftValues(modId);
        draft.TryGetValue(field.Key, out JsonNode? cur);
        string curVal = McmSettingsSchemaParser.NodeToScalarString(cur);
        int idx = 0;
        for (int i = 0; i < field.EffectiveOptions.Count; i++)
        {
            if (string.Equals(field.EffectiveOptions[i].Value, curVal, StringComparison.Ordinal))
            {
                idx = (i + 1) % field.EffectiveOptions.Count;
                break;
            }
        }

        SetDraftValue(modId, field.Key, JsonValue.Create(field.EffectiveOptions[idx].Value));
    }

    private void RefreshNativeFallbackUi()
    {
        IUiWindow? win = _fallbackWindow;
        if (win is null || !win.IsOpen)
        {
            return;
        }

        _suppressNativeUiEvents = true;
        try
        {
            EnsureValidSelection();
            IReadOnlyList<McmModEntry> filtered = GetFilteredMods();
            int maxModPage = Math.Max(0, (filtered.Count - 1) / NativeModSlots);
            _nativeModPage = Math.Clamp(_nativeModPage, 0, maxModPage);

            if (win.Find<ILabel>("mcm_title") is { } titleLabel)
            {
                titleLabel.Text = LeceText.IsZh
                    ? $"LECE 模组配置菜单 v{SdkVersion.Current}（{filtered.Count} 个模组）"
                    : $"LECE Mod Configuration Menu v{SdkVersion.Current} ({filtered.Count} mod(s))";
            }

            if (win.Find<ITextBox>("mcm_search_box") is { } searchBox && !string.Equals(searchBox.Text, SearchQuery, StringComparison.Ordinal))
            {
                searchBox.Text = SearchQuery;
            }

            _nativeDisplayedMods.Clear();
            int modStart = _nativeModPage * NativeModSlots;
            string? selectedId = SelectedModId;
            for (int i = 0; i < NativeModSlots; i++)
            {
                if (win.Find<IButton>($"mcm_mod_btn_{i}") is not { } btn)
                {
                    continue;
                }

                int idx = modStart + i;
                if (idx < filtered.Count)
                {
                    McmModEntry mod = filtered[idx];
                    _nativeDisplayedMods.Add(mod);
                    string prefix = string.Equals(mod.Id, selectedId, StringComparison.OrdinalIgnoreCase) ? "> " : "";
                    string badge = mod.IsDisabled
                        ? LeceText.T(" [OFF]", " [已禁用]")
                        : mod.FaultCount > 0 ? LeceText.T(" [!]", " [故障]") : "";
                    btn.Text = $"{prefix}{mod.Name} v{mod.Version}{badge}";
                    btn.Visible = true;
                }
                else
                {
                    btn.Visible = false;
                }
            }

            McmModEntry? selected = _hostAdapter.GetMods()
                .FirstOrDefault(m => string.Equals(m.Id, selectedId, StringComparison.OrdinalIgnoreCase));

            if (win.Find<ILabel>("mcm_detail_name") is { } nameLabel)
            {
                nameLabel.Text = selected is null ? LeceText.T("No mod selected", "未选择模组") : $"{selected.Name} v{selected.Version}";
            }

            if (win.Find<ILabel>("mcm_detail_meta") is { } metaLabel)
            {
                metaLabel.Text = selected is null
                    ? string.Empty
                    : LeceText.IsZh
                        ? $"ID：{selected.Id} | 作者：{(string.IsNullOrWhiteSpace(selected.Author) ? "未知" : selected.Author)} | 状态：{(selected.IsDisabled ? "已禁用" : selected.FaultCount > 0 ? $"故障 x{selected.FaultCount}" : "已启用")}"
                        : $"ID: {selected.Id} | Author: {(string.IsNullOrWhiteSpace(selected.Author) ? "Unknown" : selected.Author)} | Status: {(selected.IsDisabled ? "Disabled" : selected.FaultCount > 0 ? $"Fault x{selected.FaultCount}" : "Active")}";
            }

            if (win.Find<ILabel>("mcm_detail_desc") is { } descLabel)
            {
                descLabel.Text = selected?.Description ?? string.Empty;
            }

            _nativeDisplayedFields.Clear();
            McmSettingsSchema? schema = selected is null ? null : GetModSchema(selected.Id);
            IReadOnlyDictionary<string, JsonNode?> draft = selected is null
                ? new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                : GetDraftValues(selected.Id);

            int fieldCount = schema?.Fields.Count ?? 0;
            int maxSetPage = Math.Max(0, (fieldCount - 1) / NativeSettingSlots);
            _nativeSettingPage = Math.Clamp(_nativeSettingPage, 0, maxSetPage);
            int setStart = _nativeSettingPage * NativeSettingSlots;

            for (int i = 0; i < NativeSettingSlots; i++)
            {
                IUiControl? row = win.Find($"mcm_setting_row_{i}");
                if (row is null)
                {
                    continue;
                }

                int fIdx = setStart + i;
                if (schema is not null && fIdx < schema.Fields.Count)
                {
                    McmSettingField field = schema.Fields[fIdx];
                    _nativeDisplayedFields.Add(field);
                    row.Visible = true;
                    draft.TryGetValue(field.Key, out JsonNode? cur);

                    if (row.Find<ILabel>($"mcm_set_lbl_{i}") is { } lbl)
                    {
                        lbl.Text = field.Label;
                    }

                    ICheckBox? chk = row.Find<ICheckBox>($"mcm_set_chk_{i}");
                    ITextBox? txt = row.Find<ITextBox>($"mcm_set_txt_{i}");
                    IButton? cycle = row.Find<IButton>($"mcm_set_cycle_{i}");

                    if (field.Kind == McmSettingKind.Bool)
                    {
                        if (chk is not null)
                        {
                            chk.Visible = true;
                            chk.IsChecked = cur is JsonValue jv && jv.GetValueKind() is JsonValueKind.True or JsonValueKind.False && jv.GetValue<bool>();
                        }

                        if (txt is not null) txt.Visible = false;
                        if (cycle is not null) cycle.Visible = false;
                    }
                    else if (field.Kind == McmSettingKind.Choice && field.EffectiveOptions.Count > 0)
                    {
                        if (chk is not null) chk.Visible = false;
                        if (txt is not null) txt.Visible = false;
                        if (cycle is not null)
                        {
                            string curVal = McmSettingsSchemaParser.NodeToScalarString(cur);
                            string label = field.EffectiveOptions.FirstOrDefault(o => string.Equals(o.Value, curVal, StringComparison.Ordinal))?.Label ?? curVal;
                            cycle.Text = label;
                            cycle.Visible = true;
                        }
                    }
                    else
                    {
                        if (chk is not null) chk.Visible = false;
                        if (cycle is not null) cycle.Visible = false;
                        if (txt is not null)
                        {
                            txt.Visible = true;
                            txt.Text = FormatNodeForNativeTextBox(field, cur);
                        }
                    }
                }
                else
                {
                    row.Visible = false;
                }
            }

            if (win.Find<ILabel>("mcm_keybinds_summary") is { } kbLabel)
            {
                if (selected is null)
                {
                    kbLabel.Text = string.Empty;
                }
                else
                {
                    IReadOnlyList<KeybindEntry> kbs = GetModKeybinds(selected.Id);
                    kbLabel.Text = kbs.Count == 0
                        ? LeceText.T("Keybinds: None", "按键绑定：无")
                        : LeceText.T("Keybinds: ", "按键绑定：") + string.Join(" | ", kbs.Select(static k => $"{k.DisplayName}: {k.CurrentChord}"));
                }
            }

            RefreshNativeStatusLabel();
        }
        finally
        {
            _suppressNativeUiEvents = false;
        }
    }

    private void RefreshNativeStatusLabel()
    {
        if (_fallbackWindow is not { IsOpen: true } win)
        {
            return;
        }

        if (win.Find<ILabel>("mcm_detail_status") is { } statusLabel)
        {
            string? banner;
            lock (_gate) { banner = _statusBannerText; }
            if (!string.IsNullOrWhiteSpace(banner))
            {
                statusLabel.Text = banner;
            }
            else if (SelectedModId is { } mid && HasUnsavedChanges(mid))
            {
                statusLabel.Text = LeceText.T("Unsaved changes — click Apply / Save.", "有未保存的更改 — 点击「应用/保存」。");
            }
            else
            {
                statusLabel.Text = LeceText.T("Ready", "就绪");
            }
        }
    }

    internal static (float Min, float Max) ComputeFloatRangeSliderBounds(McmSettingField field, double low, double high)
    {
        double lo = Math.Min(low, high);
        double hi = Math.Max(low, high);
        double minBound = field.Min ?? Math.Min(0.0, lo);
        double maxBound = field.Max ?? Math.Max(minBound + 100.0, Math.Max(100.0, hi));
        if (maxBound <= minBound)
        {
            maxBound = minBound + 1.0;
        }

        return ((float)minBound, (float)maxBound);
    }

    internal static bool TryParseRangeText(string? text, out double low, out double high)
    {
        low = 0.0;
        high = 0.0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        string trimmed = text.Trim();
        string[] parts;
        if (trimmed.Contains(',', StringComparison.Ordinal))
        {
            parts = trimmed.Split(',', StringSplitOptions.TrimEntries);
        }
        else if (trimmed.Contains("..", StringComparison.Ordinal))
        {
            parts = trimmed.Split("..", StringSplitOptions.TrimEntries);
        }
        else if (trimmed.Contains(" - ", StringComparison.Ordinal))
        {
            parts = trimmed.Split(" - ", StringSplitOptions.TrimEntries);
        }
        else
        {
            return false;
        }

        return parts.Length == 2
            && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out low)
            && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out high)
            && double.IsFinite(low)
            && double.IsFinite(high);
    }

    private static string FormatNodeForNativeTextBox(McmSettingField field, JsonNode? node)
    {
        if (node is null)
        {
            return string.Empty;
        }

        if (field.Kind == McmSettingKind.Range && node is JsonArray { Count: 2 } arr)
        {
            return $"{arr[0]?.ToJsonString() ?? "0"}, {arr[1]?.ToJsonString() ?? "0"}";
        }

        if (field.Kind == McmSettingKind.String)
        {
            return McmSettingsSchemaParser.NodeToScalarString(node);
        }

        return node.ToJsonString();
    }

    private string HandleControlOpen(string? requestJson)
    {
        string? modId = null;
        if (!string.IsNullOrWhiteSpace(requestJson))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(requestJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("modId", out JsonElement elem) &&
                    elem.ValueKind == JsonValueKind.String)
                {
                    modId = elem.GetString();
                }
            }
            catch (JsonException)
            {
            }
        }

        Open(modId);
        return BuildControlStateJson();
    }

    private string BuildControlStateJson()
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteBoolean("isOpen", IsOpen);
            w.WriteString("renderMode", ActiveRenderMode.ToString());
            w.WriteBoolean("escapeMenuPatched", IsEscapeMenuPatched);
            w.WriteBoolean("escapeMenuButtonBound", IsEscapeMenuButtonBound);
            w.WriteString("selectedModId", SelectedModId ?? string.Empty);
            w.WriteString("searchQuery", SearchQuery);
            w.WriteNumber("modCount", _hostAdapter.GetMods().Count);
            w.WriteBoolean("hasUnsavedChanges", SelectedModId is { } mid && HasUnsavedChanges(mid));
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    // ── Native .ui Layout Generators (strict PoE 3.29 syntax: comment before <DEFINITIONS>, unquoted IDs, semicolons) ──

    internal static string BuildFallbackModsButtonUi() =>
        "// LECE Escape Menu fallback Mods button\n" +
        "<DEFINITIONS>\n\n" +
        "begin Frame\n" +
        "  id = lece_mods_button_wrapper;\n" +
        "  size = 450, 59;\n" +
        "  float = centre;\n" +
        "  margin = 0, 1, 0, 1;\n" +
        "  visible = true;\n" +
        "  mouse_enabled = true;\n\n" +
        "  begin Button\n" +
        "    id = lece_mods_button;\n" +
        "    location = 0, 0;\n" +
        "    size = 450, 59;\n" +
        (LeceText.IsZh ? "    font = Fonts.NormalSC;\n" : "") +
        LeceText.T("    text = \"Mods\";\n", "    text = \"模组\";\n") +
        "  end\n" +
        "end\n";

    internal static string BuildNativeFallbackUi()
    {
        var sb = new StringBuilder();
        bool isZh = LeceText.IsZh;
        string normalFont = isZh ? "Fonts.NormalSC" : "Fonts.Normal";
        string smallFont = isZh ? "Fonts.SmallNormalSC" : "Fonts.SmallNormal";
        void AppendButtonFont(string indent = "    ")
        {
            if (isZh)
            {
                sb.AppendLine(indent + "font = Fonts.NormalSC;");
            }
        }

        sb.AppendLine("// LECE Mod Configuration Menu native fallback panel");
        sb.AppendLine("<DEFINITIONS>");
        sb.AppendLine();
        sb.AppendLine("begin Frame");
        sb.AppendLine("  id = lece_mcm_root;");
        sb.AppendLine("  location = 480, 220;");
        sb.AppendLine("  size = 1600, 1080;");
        sb.AppendLine("  visible = true;");
        sb.AppendLine("  mouse_enabled = true;");
        sb.AppendLine("  background = \"Art/2DArt/UIImages/Common/Background1\", tile;");
        sb.AppendLine("  border = normal,");
        sb.AppendLine("    \"Art/2DArt/UIImages/Common/OrnateTopLeft\", \"Art/2DArt/UIImages/Common/OrnateTop\", \"Art/2DArt/UIImages/Common/OrnateTopRight\",");
        sb.AppendLine("    \"Art/2DArt/UIImages/Common/OrnateLeft\", \"Art/2DArt/UIImages/Common/OrnateRight\",");
        sb.AppendLine("    \"Art/2DArt/UIImages/Common/OrnateBottomLeft\", \"Art/2DArt/UIImages/Common/OrnateBottom\", \"Art/2DArt/UIImages/Common/OrnateBottomRight\";");
        sb.AppendLine("  border_position = inside;");
        sb.AppendLine();
        sb.AppendLine("  begin Label");
        sb.AppendLine("    id = mcm_title;");
        sb.AppendLine("    location = 40, 28;");
        sb.AppendLine("    size = 1360, 44;");
        sb.AppendLine("    auto_size = false;");
        sb.AppendLine("    text_align = MiddleLeft;");
        sb.AppendLine("    font = Fonts.NormalSC;");
        sb.AppendLine("    foreground_colour = rgb( 255, 224, 130 );");
        sb.AppendLine(LeceText.T("    text = \"LECE Mod Configuration Menu\";", "    text = \"LECE 模组配置菜单\";"));
        sb.AppendLine("  end");
        sb.AppendLine();
        sb.AppendLine("  begin Button");
        sb.AppendLine("    id = mcm_close_btn;");
        sb.AppendLine("    location = 1430, 24;");
        sb.AppendLine("    size = 130, 48;");
        AppendButtonFont();
        sb.AppendLine(LeceText.T("    text = \"Close\";", "    text = \"关闭\";"));
        sb.AppendLine("  end");
        sb.AppendLine();
        sb.AppendLine("  begin TextBox");
        sb.AppendLine("    id = mcm_search_box;");
        sb.AppendLine("    location = 40, 88;");
        sb.AppendLine("    size = 420, 44;");
        sb.AppendLine(CultureInfo.InvariantCulture, $"    font = {normalFont};");
        sb.AppendLine("    foreground_colour = rgb( 245, 245, 245 );");
        sb.AppendLine("    caret_colour = Colours.White;");
        sb.AppendLine("    background_colour = argb( 230, 8, 9, 13 );");
        sb.AppendLine("    pixel_border_colour = rgb( 120, 96, 68 );");
        sb.AppendLine("    text = \"\";");
        sb.AppendLine("  end");
        sb.AppendLine();

        for (int i = 0; i < NativeModSlots; i++)
        {
            int y = 148 + (i * 68);
            sb.AppendLine("  begin Button");
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"    id = mcm_mod_btn_{i};"));
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"    location = 40, {y};"));
            sb.AppendLine("    size = 420, 58;");
            AppendButtonFont();
            sb.AppendLine("    visible = false;");
            sb.AppendLine("    text = \"\";");
            sb.AppendLine("  end");
        }

        sb.AppendLine("  begin Button");
        sb.AppendLine("    id = mcm_mod_prev;");
        sb.AppendLine("    location = 40, 710;");
        sb.AppendLine("    size = 200, 48;");
        AppendButtonFont();
        sb.AppendLine(LeceText.T("    text = \"Prev Mods\";", "    text = \"上一页模组\";"));
        sb.AppendLine("  end");
        sb.AppendLine("  begin Button");
        sb.AppendLine("    id = mcm_mod_next;");
        sb.AppendLine("    location = 260, 710;");
        sb.AppendLine("    size = 200, 48;");
        AppendButtonFont();
        sb.AppendLine(LeceText.T("    text = \"Next Mods\";", "    text = \"下一页模组\";"));
        sb.AppendLine("  end");
        sb.AppendLine();

        sb.AppendLine("  begin Label");
        sb.AppendLine("    id = mcm_detail_name;");
        sb.AppendLine("    location = 500, 88;");
        sb.AppendLine("    size = 1050, 40;");
        sb.AppendLine("    auto_size = false;");
        sb.AppendLine("    text_align = MiddleLeft;");
        sb.AppendLine("    font = Fonts.NormalSC;");
        sb.AppendLine("    foreground_colour = rgb( 255, 224, 130 );");
        sb.AppendLine("    text = \"\";");
        sb.AppendLine("  end");
        sb.AppendLine("  begin Label");
        sb.AppendLine("    id = mcm_detail_meta;");
        sb.AppendLine("    location = 500, 132;");
        sb.AppendLine("    size = 1050, 32;");
        sb.AppendLine("    auto_size = false;");
        sb.AppendLine("    text_align = MiddleLeft;");
        sb.AppendLine(CultureInfo.InvariantCulture, $"    font = {smallFont};");
        sb.AppendLine("    foreground_colour = rgb( 186, 198, 214 );");
        sb.AppendLine("    text = \"\";");
        sb.AppendLine("  end");
        sb.AppendLine("  begin Label");
        sb.AppendLine("    id = mcm_detail_desc;");
        sb.AppendLine("    location = 500, 170;");
        sb.AppendLine("    size = 1050, 54;");
        sb.AppendLine("    auto_size = false;");
        sb.AppendLine("    text_align = MiddleLeft;");
        sb.AppendLine(CultureInfo.InvariantCulture, $"    font = {normalFont};");
        sb.AppendLine("    foreground_colour = rgb( 224, 222, 216 );");
        sb.AppendLine("    text = \"\";");
        sb.AppendLine("  end");
        sb.AppendLine();

        for (int i = 0; i < NativeSettingSlots; i++)
        {
            int y = 244 + (i * 76);
            sb.AppendLine("  begin Frame");
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"    id = mcm_setting_row_{i};"));
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"    location = 500, {y};"));
            sb.AppendLine("    size = 1050, 66;");
            sb.AppendLine("    background_colour = argb( 185, 16, 18, 26 );");
            sb.AppendLine("    pixel_border_colour = rgb( 92, 74, 54 );");
            sb.AppendLine("    visible = false;");
            sb.AppendLine("    begin Label");
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"      id = mcm_set_lbl_{i};"));
            sb.AppendLine("      location = 12, 14;");
            sb.AppendLine("      size = 552, 38;");
            sb.AppendLine("      auto_size = false;");
            sb.AppendLine("      text_align = MiddleLeft;");
            sb.AppendLine(CultureInfo.InvariantCulture, $"      font = {normalFont};");
            sb.AppendLine("      foreground_colour = rgb( 236, 232, 224 );");
            sb.AppendLine("      text = \"\";");
            sb.AppendLine("    end");
            sb.AppendLine("    begin CheckBox");
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"      id = mcm_set_chk_{i};"));
            sb.AppendLine("      location = 580, 10;");
            sb.AppendLine("      size = 440, 46;");
            sb.AppendLine("      font = Fonts.NormalSC;");
            sb.AppendLine("      foreground_colour = Colours.LabelTextColour;");
            sb.AppendLine("      text_side = right;");
            sb.AppendLine("      visible = false;");
            sb.AppendLine(LeceText.T("      text = \"Enabled\";", "      text = \"启用\";"));
            sb.AppendLine("    end");
            sb.AppendLine("    begin TextBox");
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"      id = mcm_set_txt_{i};"));
            sb.AppendLine("      location = 580, 10;");
            sb.AppendLine("      size = 440, 46;");
            sb.AppendLine(CultureInfo.InvariantCulture, $"      font = {normalFont};");
            sb.AppendLine("      foreground_colour = rgb( 245, 245, 245 );");
            sb.AppendLine("      caret_colour = Colours.White;");
            sb.AppendLine("      background_colour = argb( 230, 8, 9, 13 );");
            sb.AppendLine("      pixel_border_colour = rgb( 120, 96, 68 );");
            sb.AppendLine("      visible = false;");
            sb.AppendLine("      text = \"\";");
            sb.AppendLine("    end");
            sb.AppendLine("    begin Button");
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"      id = mcm_set_cycle_{i};"));
            sb.AppendLine("      location = 580, 10;");
            sb.AppendLine("      size = 440, 46;");
            AppendButtonFont("      ");
            sb.AppendLine("      visible = false;");
            sb.AppendLine("      text = \"\";");
            sb.AppendLine("    end");
            sb.AppendLine("  end");
        }

        sb.AppendLine("  begin Button");
        sb.AppendLine("    id = mcm_set_prev;");
        sb.AppendLine("    location = 500, 710;");
        sb.AppendLine("    size = 200, 48;");
        AppendButtonFont();
        sb.AppendLine(LeceText.T("    text = \"Prev Page\";", "    text = \"上一页\";"));
        sb.AppendLine("  end");
        sb.AppendLine("  begin Button");
        sb.AppendLine("    id = mcm_set_next;");
        sb.AppendLine("    location = 720, 710;");
        sb.AppendLine("    size = 200, 48;");
        AppendButtonFont();
        sb.AppendLine(LeceText.T("    text = \"Next Page\";", "    text = \"下一页\";"));
        sb.AppendLine("  end");
        sb.AppendLine();
        sb.AppendLine("  begin Label");
        sb.AppendLine("    id = mcm_keybinds_summary;");
        sb.AppendLine("    location = 500, 780;");
        sb.AppendLine("    size = 1050, 80;");
        sb.AppendLine("    auto_size = false;");
        sb.AppendLine("    text_align = MiddleLeft;");
        sb.AppendLine(CultureInfo.InvariantCulture, $"    font = {smallFont};");
        sb.AppendLine("    foreground_colour = rgb( 196, 210, 224 );");
        sb.AppendLine("    text = \"\";");
        sb.AppendLine("  end");
        sb.AppendLine("  begin Label");
        sb.AppendLine("    id = mcm_detail_status;");
        sb.AppendLine("    location = 500, 875;");
        sb.AppendLine("    size = 1050, 44;");
        sb.AppendLine("    auto_size = false;");
        sb.AppendLine("    text_align = MiddleLeft;");
        sb.AppendLine(CultureInfo.InvariantCulture, $"    font = {normalFont};");
        sb.AppendLine("    foreground_colour = rgb( 168, 228, 176 );");
        sb.AppendLine(LeceText.T("    text = \"Ready\";", "    text = \"就绪\";"));
        sb.AppendLine("  end");
        sb.AppendLine();
        sb.AppendLine("  begin Button");
        sb.AppendLine("    id = mcm_apply_btn;");
        sb.AppendLine("    location = 500, 945;");
        sb.AppendLine("    size = 240, 56;");
        AppendButtonFont();
        sb.AppendLine(LeceText.T("    text = \"Apply / Save\";", "    text = \"应用/保存\";"));
        sb.AppendLine("  end");
        sb.AppendLine("  begin Button");
        sb.AppendLine("    id = mcm_reset_btn;");
        sb.AppendLine("    location = 770, 945;");
        sb.AppendLine("    size = 260, 56;");
        AppendButtonFont();
        sb.AppendLine(LeceText.T("    text = \"Reset to Defaults\";", "    text = \"恢复默认\";"));
        sb.AppendLine("  end");
        sb.AppendLine("  begin Button");
        sb.AppendLine("    id = mcm_close_footer_btn;");
        sb.AppendLine("    location = 1320, 945;");
        sb.AppendLine("    size = 230, 56;");
        AppendButtonFont();
        sb.AppendLine(LeceText.T("    text = \"Close\";", "    text = \"关闭\";"));
        sb.AppendLine("  end");
        sb.AppendLine("end");
        return sb.ToString();
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        Close();
        DetachEscapeMenu();

        _overlay.VisibilityChanged -= OnOverlayVisibilityChanged;
        _overlay.ShortcutPressed -= OnOverlayShortcutPressed;
        _overlay.HotkeyCaptured -= OnOverlayHotkeyCaptured;
        _hostAdapter.ModsChanged -= HandleModsChanged;

        IDisposable? p1;
        IDisposable? p2;
        lock (_gate)
        {
            p1 = _escapeMenuPatchSub;
            _escapeMenuPatchSub = null;
            p2 = _hotCoolEscapeMenuPatchSub;
            _hotCoolEscapeMenuPatchSub = null;
            _escapeMenuPatched = false;
        }

        p1?.Dispose();
        p2?.Dispose();

        foreach (IDisposable sub in _lifetimeSubs)
        {
            sub.Dispose();
        }

        _lifetimeSubs.Clear();

        // Release the font only after the renderer and tab callbacks above are unregistered.
        _cjkFont.Dispose();

        if (_ownsHostAdapter && _hostAdapter is IDisposable dispAdapter)
        {
            dispAdapter.Dispose();
        }
    }
}
