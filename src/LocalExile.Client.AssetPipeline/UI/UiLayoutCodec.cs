using System.Text;
using System.Text.RegularExpressions;
using LocalExile.Client.AssetPipeline.Codecs;

namespace LocalExile.Client.AssetPipeline.UI;

/// <summary>Base record for AST nodes inside a Path of Exile <c>.ui</c> layout file.</summary>
public abstract record UiNode;

/// <summary>A section header such as <c>&lt;DEFINITIONS&gt;</c> or <c>&lt;LAYOUT&gt;</c>.</summary>
public sealed record UiSectionNode(string Name) : UiNode;

/// <summary>An <c>include "path"</c> directive.</summary>
public sealed record UiIncludeNode(string Path, bool HasSemicolon = false) : UiNode;

/// <summary>A <c>const $Name = value;</c> declaration.</summary>
public sealed record UiConstNode(string Name, string Value) : UiNode;

/// <summary>A <c>begin Type [based on Base] ... end</c> or <c>template Name [based on Base] ... end</c> block.</summary>
public sealed record UiBlockNode(
    string Keyword,
    string TypeName,
    string? BasedOn,
    IReadOnlyList<UiNode> Items,
    bool HasBasedOnKeyword = true) : UiNode;

/// <summary>A <c>key = value;</c> property assignment.</summary>
public sealed record UiPropertyNode(string Key, string Value) : UiNode;

/// <summary>Any other semicolon-terminated statement.</summary>
public sealed record UiStatementNode(string Statement) : UiNode;

/// <summary>A preserved line or block comment (<c>// ...</c> or <c>/* ... */</c>).</summary>
public sealed record UiCommentNode(string Text) : UiNode;

/// <summary>Structured AST representation of a Path of Exile <c>.ui</c> layout document.</summary>
public sealed record UiLayoutDocument(IReadOnlyList<UiNode> Items);

/// <summary>
/// Lossless AST parser, canonical writer, and validator for Path of Exile 3.29 <c>.ui</c> layout files,
/// aligned with <c>UiLayoutLinter</c>'s registered control types and scanner property table.
/// Always emits UTF-16LE with BOM (<c>FF FE</c>) and CRLF line endings.
/// </summary>
public sealed partial class UiLayoutCodec : IAssetCodec<UiLayoutDocument>
{
    /// <summary>Shared stateless singleton instance.</summary>
    public static UiLayoutCodec Instance { get; } = new();

    /// <summary>Maximum allowed block nesting depth to prevent stack overflow on hostile inputs.</summary>
    public const int MaxNestingDepth = 128;

    private readonly record struct UiToken(string Value, int Start, int End);

    /// <summary>
    /// Verified 47 built-in control types registered in the 3.29.3d client (both qualified and short names),
    /// matching <c>LocalExile.Client.Waypoint.UiLayoutLinter.KnownControlTypes</c>.
    /// </summary>
    public static readonly IReadOnlySet<string> KnownControlTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "InGame::Ancestral::AncestralTrialRespawnTotemHealthDisplay",
        "InGame::BuffDisplay",
        "InGame::Clock",
        "InGame::ExertedAttackDisplay",
        "InGame::ExperienceBar",
        "InGame::FlaskBar",
        "InGame::FlaskBar_Console",
        "InGame::MapView",
        "InGame::MicrotransactionContextMenu",
        "InGame::MinionDisplay",
        "InGame::MOTDDisplay",
        "InGame::Orb",
        "InGame::PbrPanel",
        "InGame::PlayerShield",
        "InGame::SigilDisplay",
        "InGame::SkillBinder_Console",
        "InGame::SkillsBar",
        "InGame::SkillsBar_Console",
        "InGame::SkillsList",
        "InGame::TrinitySupportHudDisplay",
        "InGame::TutorialArticle",
        "InGame::UnholyTrinitySupportHudDisplay",
        "Layout::FlowLayout",
        "Layout::StackLayout",
        "SkillControls::SkillIcon",
        "Standard::BasicButton",
        "Standard::Button",
        "Standard::CheckBox",
        "Standard::CollapsableFrame",
        "Standard::ComboBox",
        "Standard::ContextMenu",
        "Standard::ControlListBox",
        "Standard::CreditsPicture",
        "Standard::Frame",
        "Standard::GreenButton",
        "Standard::IconLabelButton",
        "Standard::ImageButton",
        "Standard::Label",
        "Standard::Picture",
        "Standard::Popup",
        "Standard::ProgressBar",
        "Standard::ScalableTextLabel",
        "Standard::ScrollableFrame",
        "Standard::TabContainer",
        "Standard::Table",
        "Standard::TextBox",
        "Standard::VideoDisplay",
        "AncestralTrialRespawnTotemHealthDisplay",
        "BuffDisplay",
        "Clock",
        "ExertedAttackDisplay",
        "ExperienceBar",
        "FlaskBar",
        "FlaskBar_Console",
        "MapView",
        "MicrotransactionContextMenu",
        "MinionDisplay",
        "MOTDDisplay",
        "Orb",
        "PbrPanel",
        "PlayerShield",
        "SigilDisplay",
        "SkillBinder_Console",
        "SkillsBar",
        "SkillsBar_Console",
        "SkillsList",
        "TrinitySupportHudDisplay",
        "TutorialArticle",
        "UnholyTrinitySupportHudDisplay",
        "FlowLayout",
        "StackLayout",
        "SkillIcon",
        "BasicButton",
        "Button",
        "CheckBox",
        "CollapsableFrame",
        "ComboBox",
        "ContextMenu",
        "ControlListBox",
        "CreditsPicture",
        "Frame",
        "GreenButton",
        "IconLabelButton",
        "ImageButton",
        "Label",
        "Picture",
        "Popup",
        "ProgressBar",
        "ScalableTextLabel",
        "ScrollableFrame",
        "TabContainer",
        "Table",
        "TextBox",
        "VideoDisplay",
    };

    /// <summary>
    /// Case-sensitive property keywords recognized by the 3.29.3d <c>.ui</c> parser,
    /// matching <c>LocalExile.Client.Waypoint.UiLayoutLinter.KnownProperties</c>.
    /// </summary>
    public static readonly IReadOnlySet<string> KnownProperties = new HashSet<string>(StringComparer.Ordinal)
    {
        "id", "gamepad_highlight_border",
        "clip", "tag", "visible", "priority_image_loading", "can_focus_with_controller", "accepts_focus",
        "font", "font_size", "font_italic", "font_bold", "enabled", "text", "empty_text", "text_align",
        "tip_text", "text_side", "location", "size", "x", "y", "width", "height", "max_size", "min_size",
        "auto_span", "auto_size", "padding", "margin", "float", "horizontal_float", "vertical_float",
        "aspect_mode", "background", "background_colour", "background_display_type", "source",
        "source_texture", "border", "border_position", "border_offset", "pixel_border_colour", "glow",
        "glow_colour", "foreground_colour", "outline_colour", "selection_box_colour", "caret_colour",
        "brightness", "zoom", "circle_mouse_area", "mouse_enabled", "keyboard_enabled", "drop_height",
        "draw_mode", "normal_image", "hover_image", "pressed_image", "mode", "virtual_keyboard_title",
        "password", "list", "textfield_margin", "combo", "combo_mode", "tab_index", "propagate_properties",
        "vertical", "horizontal", "orb_mode", "shield_mode", "experience_bar_mode", "pbr_textures",
        "video_path", "map_properties", "play_when_fully_visible", "loop",
    };

    [GeneratedRegex(@"(?<ws>\s+)|//[^\r\n]*|/\*[\s\S]*?\*/|""[^""]*""|<[A-Za-z_][A-Za-z0-9_]*>|[=;]|(?:(?!//|/\*)[^\s=;""])+", RegexOptions.CultureInvariant)]
    private static partial Regex TokenRegex();

    [GeneratedRegex(@"\brgba\s*\(", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex InvalidRgbaRegex();

    [GeneratedRegex(@"\$(?<name>[A-Za-z_][A-Za-z0-9_]*)", RegexOptions.CultureInvariant)]
    private static partial Regex ConstRefRegex();

    /// <inheritdoc/>
    public UiLayoutDocument Parse(ReadOnlyMemory<byte> bytes, string path)
        => ParseText(AssetTextEncoding.Decode(bytes.Span));

    /// <summary>Parses decoded <c>.ui</c> layout text into a <see cref="UiLayoutDocument"/> AST.</summary>
    public static UiLayoutDocument ParseText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        string cleaned = AssetTextEncoding.NormalizeToLf(text);
        var tokens = new List<UiToken>();
        Regex regex = TokenRegex();
        int pos = 0;
        while (pos < cleaned.Length)
        {
            Match m = regex.Match(cleaned, pos);
            if (!m.Success || m.Index != pos)
            {
                int ctxStart = Math.Max(0, pos - 20);
                int ctxLen = Math.Min(cleaned.Length - ctxStart, 40);
                throw new InvalidDataException(
                    $"Unexpected .ui character '{cleaned[pos]}' at offset {pos} near '{cleaned.Substring(ctxStart, ctxLen)}'.");
            }

            pos = m.Index + m.Length;
            if (m.Groups["ws"].Success)
            {
                continue;
            }

            tokens.Add(new UiToken(m.Value, m.Index, m.Index + m.Length));
        }

        var rootItems = new List<UiNode>();
        var stack = new Stack<(string Keyword, string TypeName, string? BasedOn, bool HasOn, List<UiNode> Items)>();
        List<UiNode> CurrentList() => stack.Count == 0 ? rootItems : stack.Peek().Items;

        int i = 0;
        while (i < tokens.Count)
        {
            string tok = tokens[i].Value;
            if (tok.StartsWith("//", StringComparison.Ordinal) || tok.StartsWith("/*", StringComparison.Ordinal))
            {
                CurrentList().Add(new UiCommentNode(tok));
                i++;
                continue;
            }

            if (tok == "end")
            {
                if (stack.Count == 0)
                {
                    throw new InvalidDataException($"Unexpected 'end' without matching 'begin'/'template' at token {i}.");
                }

                var frame = stack.Pop();
                CurrentList().Add(new UiBlockNode(frame.Keyword, frame.TypeName, frame.BasedOn, frame.Items, frame.HasOn));
                i++;
                continue;
            }

            if (tok is "begin" or "template")
            {
                if (stack.Count >= MaxNestingDepth)
                {
                    throw new InvalidDataException($"UI layout nesting depth exceeds maximum of {MaxNestingDepth}.");
                }

                if (i + 1 >= tokens.Count)
                {
                    throw new InvalidDataException($"Expected type name after '{tok}' at token {i}.");
                }

                string typeName = tokens[i + 1].Value;
                i += 2;
                string? basedOn = null;
                bool hasOn = true;
                if (i < tokens.Count && tokens[i].Value == "based")
                {
                    i++;
                    if (i < tokens.Count && tokens[i].Value == "on")
                    {
                        hasOn = true;
                        i++;
                    }
                    else
                    {
                        hasOn = false;
                    }

                    if (i >= tokens.Count)
                    {
                        throw new InvalidDataException($"Expected base name after 'based' in '{tok} {typeName}'.");
                    }

                    basedOn = tokens[i].Value;
                    i++;
                }

                stack.Push((tok, typeName, basedOn, hasOn, new List<UiNode>()));
                continue;
            }

            if (tok.Length > 2 && tok[0] == '<' && tok[^1] == '>')
            {
                CurrentList().Add(new UiSectionNode(tok[1..^1]));
                i++;
                continue;
            }

            if (tok == "include")
            {
                if (i + 1 >= tokens.Count)
                {
                    throw new InvalidDataException($"Expected path after 'include' at token {i}.");
                }

                string incPath = tokens[i + 1].Value.Trim('"');
                i += 2;
                bool hasSemi = false;
                if (i < tokens.Count && tokens[i].Value == ";")
                {
                    hasSemi = true;
                    i++;
                }

                CurrentList().Add(new UiIncludeNode(incPath, hasSemi));
                continue;
            }

            if (tok == "const" && i + 2 < tokens.Count && tokens[i + 2].Value == "=")
            {
                string constName = tokens[i + 1].Value;
                int j = i + 3;
                var valueTokens = new List<UiToken>();
                while (j < tokens.Count && tokens[j].Value != ";")
                {
                    if (!IsCommentToken(tokens[j].Value))
                    {
                        valueTokens.Add(tokens[j]);
                    }

                    j++;
                }

                if (j >= tokens.Count)
                {
                    throw new InvalidDataException($"Missing ';' after const declaration '{constName}'.");
                }

                CurrentList().Add(new UiConstNode(constName, JoinPreservingAdjacency(valueTokens)));
                i = j + 1;
                continue;
            }

            if (i + 1 < tokens.Count && tokens[i + 1].Value == "=")
            {
                int j = i + 2;
                var valueTokens = new List<UiToken>();
                while (j < tokens.Count && tokens[j].Value != ";")
                {
                    if (!IsCommentToken(tokens[j].Value))
                    {
                        valueTokens.Add(tokens[j]);
                    }

                    j++;
                }

                if (j >= tokens.Count)
                {
                    throw new InvalidDataException($"Missing ';' after property '{tok}'.");
                }

                CurrentList().Add(new UiPropertyNode(tok, JoinPreservingAdjacency(valueTokens)));
                i = j + 1;
                continue;
            }

            // Other semicolon-terminated statement.
            int stmtEnd = i;
            var stmtTokens = new List<UiToken>();
            while (stmtEnd < tokens.Count && tokens[stmtEnd].Value is not (";" or "begin" or "end" or "template"))
            {
                if (!IsCommentToken(tokens[stmtEnd].Value))
                {
                    stmtTokens.Add(tokens[stmtEnd]);
                }

                stmtEnd++;
            }

            if (stmtEnd >= tokens.Count || tokens[stmtEnd].Value != ";")
            {
                throw new InvalidDataException($"Unexpected token '{tok}' at index {i} (expected ';').");
            }

            CurrentList().Add(new UiStatementNode(JoinPreservingAdjacency(stmtTokens)));
            i = stmtEnd + 1;
        }

        if (stack.Count > 0)
        {
            var unclosed = stack.Peek();
            throw new InvalidDataException($"{stack.Count} unclosed .ui block(s); innermost is '{unclosed.Keyword} {unclosed.TypeName}'.");
        }

        return new UiLayoutDocument(rootItems);
    }

    private static string JoinPreservingAdjacency(List<UiToken> tokens)
    {
        if (tokens.Count == 0)
        {
            return string.Empty;
        }

        if (tokens.Count == 1)
        {
            return tokens[0].Value;
        }

        var sb = new StringBuilder();
        sb.Append(tokens[0].Value);
        for (int k = 1; k < tokens.Count; k++)
        {
            if (tokens[k].Start > tokens[k - 1].End)
            {
                sb.Append(' ');
            }

            sb.Append(tokens[k].Value);
        }

        return sb.ToString();
    }

    /// <summary>Formats a <see cref="UiLayoutDocument"/> to canonical <c>.ui</c> text (LF newlines).</summary>
    public static string Format(UiLayoutDocument model)
    {
        ArgumentNullException.ThrowIfNull(model);
        var sb = new StringBuilder();
        // PoE 3.29 client parser crashes if <DEFINITIONS> starts at character 0 after the BOM.
        if (model.Items.Count > 0
            && model.Items[0] is UiSectionNode firstSection
            && string.Equals(firstSection.Name, "DEFINITIONS", StringComparison.Ordinal))
        {
            sb.Append('\n');
        }

        FormatNodes(sb, model.Items, depth: 0);
        return sb.ToString();
    }

    /// <inheritdoc/>
    public byte[] Write(UiLayoutDocument model)
        => AssetTextEncoding.EncodeUtf16LeCrlf(Format(model), includeBom: true);

    /// <inheritdoc/>
    public IReadOnlyList<AssetDiagnostic> Validate(UiLayoutDocument model, string? path = null)
        => Validate(model, path, customControls: null);

    /// <summary>
    /// Validates a <see cref="UiLayoutDocument"/> against PoE 3.29.3d control types, scanner property keywords,
    /// duplicate sibling IDs, color functions, and <c>$const</c> references.
    /// </summary>
    public static IReadOnlyList<AssetDiagnostic> Validate(
        UiLayoutDocument model,
        string? path,
        IEnumerable<string>? customControls)
    {
        ArgumentNullException.ThrowIfNull(model);
        var diagnostics = new List<AssetDiagnostic>();

        if (model.Items.Count == 0)
        {
            diagnostics.Add(new AssetDiagnostic(
                AssetDiagnosticSeverity.Error,
                "UI001",
                "UI layout document is empty.",
                path,
                "root"));
            return diagnostics;
        }

        var declaredTemplates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var declaredConsts = new HashSet<string>(StringComparer.Ordinal);
        bool hasIncludes = false;
        CollectDeclarations(model.Items, declaredTemplates, declaredConsts, ref hasIncludes, depth: 0);

        HashSet<string>? customSet = customControls is not null
            ? new HashSet<string>(customControls, StringComparer.OrdinalIgnoreCase)
            : null;

        ValidateNodes(model.Items, diagnostics, path, "root", declaredTemplates, declaredConsts, hasIncludes, customSet, inCustomOrTemplateBlock: false, depth: 0);
        return diagnostics;
    }

    private static void CollectDeclarations(
        IReadOnlyList<UiNode> nodes,
        HashSet<string> templates,
        HashSet<string> consts,
        ref bool hasIncludes,
        int depth)
    {
        if (depth > MaxNestingDepth)
        {
            throw new InvalidDataException($"UI layout nesting depth exceeds maximum of {MaxNestingDepth}.");
        }

        foreach (UiNode node in nodes)
        {
            switch (node)
            {
                case UiIncludeNode:
                    hasIncludes = true;
                    break;

                case UiConstNode c:
                    consts.Add(c.Name.TrimStart('$'));
                    break;

                case UiBlockNode b:
                    if (string.Equals(b.Keyword, "template", StringComparison.Ordinal))
                    {
                        templates.Add(b.TypeName);
                    }
                    CollectDeclarations(b.Items, templates, consts, ref hasIncludes, depth + 1);
                    break;
            }
        }
    }

    private static void ValidateNodes(
        IReadOnlyList<UiNode> nodes,
        List<AssetDiagnostic> diagnostics,
        string? path,
        string scope,
        HashSet<string> declaredTemplates,
        HashSet<string> declaredConsts,
        bool hasIncludes,
        HashSet<string>? customControls,
        bool inCustomOrTemplateBlock,
        int depth)
    {
        if (depth > MaxNestingDepth)
        {
            throw new InvalidDataException($"UI layout nesting depth exceeds maximum of {MaxNestingDepth}.");
        }

        var siblingIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < nodes.Count; i++)
        {
            switch (nodes[i])
            {
                case UiBlockNode block:
                {
                    string blockScope = $"{scope}.{block.Keyword}[{block.TypeName}]";
                    if (block.Keyword is not ("begin" or "template"))
                    {
                        diagnostics.Add(new AssetDiagnostic(
                            AssetDiagnosticSeverity.Error,
                            "UI002",
                            $"Unsupported .ui block keyword '{block.Keyword}'; expected 'begin' or 'template'.",
                            path,
                            blockScope));
                    }

                    if (block.Keyword == "begin")
                    {
                        bool knownType = KnownControlTypes.Contains(block.TypeName)
                                         || declaredTemplates.Contains(block.TypeName)
                                         || (customControls?.Contains(block.TypeName) ?? false);
                        if (!knownType && !hasIncludes)
                        {
                            diagnostics.Add(new AssetDiagnostic(
                                AssetDiagnosticSeverity.Warning,
                                "UI002",
                                $"Unknown UI control type '{block.TypeName}'.",
                                path,
                                blockScope));
                        }

                        // Check duplicate sibling IDs among direct child blocks.
                        foreach (UiNode child in block.Items)
                        {
                            if (child is UiPropertyNode prop && string.Equals(prop.Key, "id", StringComparison.Ordinal))
                            {
                                string idValue = prop.Value.Trim().Trim('"');
                                if (!string.IsNullOrEmpty(idValue) && !siblingIds.Add(idValue))
                                {
                                    diagnostics.Add(new AssetDiagnostic(
                                        AssetDiagnosticSeverity.Error,
                                        "UI004",
                                        $"Duplicate sibling control id '{idValue}' in '{scope}'.",
                                        path,
                                        blockScope));
                                }
                                break;
                            }
                        }
                    }

                    bool childIsCustomOrTemplate = block.Keyword == "template"
                                                   || declaredTemplates.Contains(block.TypeName)
                                                   || (customControls?.Contains(block.TypeName) ?? false)
                                                   || (hasIncludes && !KnownControlTypes.Contains(block.TypeName));
                    ValidateNodes(block.Items, diagnostics, path, blockScope, declaredTemplates, declaredConsts, hasIncludes, customControls, childIsCustomOrTemplate, depth + 1);
                    break;
                }

                case UiPropertyNode prop:
                {
                    int colon = prop.Key.LastIndexOf(':');
                    string propName = colon >= 0 ? prop.Key[(colon + 1)..] : prop.Key;
                    if (!KnownProperties.Contains(propName))
                    {
                        diagnostics.Add(new AssetDiagnostic(
                            inCustomOrTemplateBlock ? AssetDiagnosticSeverity.Warning : AssetDiagnosticSeverity.Error,
                            "UI003",
                            $"Unrecognised .ui property '{prop.Key}' (Game.exe 3.29.3d rejects unknown property keywords).",
                            path,
                            $"{scope}.{prop.Key}"));
                    }

                    string unquoted = StripQuotedLiterals(prop.Value);
                    if (InvalidRgbaRegex().IsMatch(unquoted))
                    {
                        diagnostics.Add(new AssetDiagnostic(
                            AssetDiagnosticSeverity.Error,
                            "UI005",
                            $"Invalid color function 'rgba(...)' in property '{prop.Key}'; PoE uses 'argb(a, r, g, b)' or 'rgb(r, g, b)'.",
                            path,
                            $"{scope}.{prop.Key}",
                            "Replace rgba(r, g, b, a) with argb(a, r, g, b)."));
                    }

                    foreach (Match m in ConstRefRegex().Matches(unquoted))
                    {
                        string name = m.Groups["name"].Value;
                        if (!declaredConsts.Contains(name))
                        {
                            diagnostics.Add(new AssetDiagnostic(
                                hasIncludes ? AssetDiagnosticSeverity.Info : AssetDiagnosticSeverity.Warning,
                                "UI006",
                                $"Reference to undeclared constant '${name}' in property '{prop.Key}'.",
                                path,
                                $"{scope}.{prop.Key}"));
                        }
                    }

                    break;
                }
            }
        }
    }

    private static string StripQuotedLiterals(string input)
    {
        if (!input.Contains('"', StringComparison.Ordinal))
        {
            return input;
        }

        var sb = new StringBuilder(input.Length);
        bool inQuotes = false;
        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (c == '"' && (i == 0 || input[i - 1] != '\\'))
            {
                inQuotes = !inQuotes;
                sb.Append(' ');
                continue;
            }

            if (!inQuotes)
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    private static void FormatNodes(StringBuilder sb, IReadOnlyList<UiNode> nodes, int depth)
    {
        if (depth > MaxNestingDepth)
        {
            throw new InvalidDataException($"UI layout nesting depth exceeds maximum of {MaxNestingDepth}.");
        }

        string pad = new('\t', depth);
        foreach (UiNode node in nodes)
        {
            switch (node)
            {
                case UiCommentNode c:
                    sb.Append(pad).Append(c.Text).Append('\n');
                    break;

                case UiSectionNode s:
                    sb.Append(pad).Append('<').Append(s.Name).Append(">\n");
                    break;

                case UiIncludeNode inc:
                    sb.Append(pad).Append("include \"").Append(inc.Path).Append('"');
                    if (inc.HasSemicolon)
                    {
                        sb.Append(';');
                    }
                    sb.Append('\n');
                    break;

                case UiConstNode c:
                    sb.Append(pad).Append("const ").Append(c.Name).Append(" = ").Append(c.Value).Append(";\n");
                    break;

                case UiPropertyNode p:
                    sb.Append(pad).Append(p.Key).Append(" = ").Append(p.Value).Append(";\n");
                    break;

                case UiStatementNode st:
                    sb.Append(pad).Append(st.Statement).Append(";\n");
                    break;

                case UiBlockNode b:
                    sb.Append(pad).Append(b.Keyword).Append(' ').Append(b.TypeName);
                    if (!string.IsNullOrEmpty(b.BasedOn))
                    {
                        sb.Append(b.HasBasedOnKeyword ? " based on " : " based ").Append(b.BasedOn);
                    }
                    sb.Append('\n');
                    FormatNodes(sb, b.Items, depth + 1);
                    sb.Append(pad).Append("end\n");
                    break;
            }
        }
    }

    private static bool IsCommentToken(string token)
        => token.StartsWith("//", StringComparison.Ordinal) || token.StartsWith("/*", StringComparison.Ordinal);
}
