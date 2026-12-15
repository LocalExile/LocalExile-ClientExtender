using System.Globalization;
using System.Text;

namespace LocalExile.Client.Sdk.Engine;

/// <summary>
/// One inline run of native Path of Exile rich-text markup, produced by <see cref="UiRichText.Format"/> and
/// applied through <see cref="IUiControl.Text"/> (or <see cref="IUiControl.SetRichText"/>).
/// </summary>
/// <param name="Text">Run text content.</param>
/// <param name="ColorRgba">Optional foreground color in the SDK's <c>0xRRGGBBAA</c> convention.</param>
/// <param name="FontSize">Optional native point size in virtual units (1..512).</param>
/// <param name="Bold">Whether the run is bold.</param>
/// <param name="Italic">Whether the run is italic.</param>
/// <param name="BackgroundRgba">Optional background color in <c>0xRRGGBBAA</c>.</param>
/// <param name="OutlineRgba">Optional outline color in <c>0xRRGGBBAA</c>.</param>
public readonly record struct UiTextRun(
    string Text,
    uint? ColorRgba = null,
    float? FontSize = null,
    bool Bold = false,
    bool Italic = false,
    uint? BackgroundRgba = null,
    uint? OutlineRgba = null)
{
    /// <summary>Optional stable identifier reported when an interactive rich-text run is clicked or hovered.</summary>
    public string? Id { get; init; }

    /// <summary>Optional left-click callback invoked by an <see cref="IUiRichTextWidget"/> when this run is clicked.</summary>
    public Action? OnClick { get; init; }

    /// <summary>Optional right-click callback invoked by an <see cref="IUiRichTextWidget"/> when this run is right-clicked.</summary>
    public Action? OnRightClick { get; init; }

    /// <summary>Optional run background colour (SDK <c>0xRRGGBBAA</c>) shown while the pointer hovers the run in an <see cref="IUiRichTextWidget"/>.</summary>
    public uint? HoverBackgroundRgba { get; init; }

    /// <summary>Optional caller payload associated with an interactive run.</summary>
    public object? Tag { get; init; }

    /// <summary>Whether the run requests pointer consumption and hover feedback in an <see cref="IUiRichTextWidget"/>.</summary>
    public bool Interactive => OnClick is not null || OnRightClick is not null || HoverBackgroundRgba.HasValue;
}

/// <summary>
/// Builds Path of Exile's native rich-text label markup for multi-colour/multi-style lines. One native
/// <c>Label</c> can contain several colour spans, sizes, bold/italic runs, backgrounds, and outlines; spacing and
/// layout are computed by the game's own text renderer.
/// </summary>
public static class UiRichText
{
    /// <summary>Escapes literal text for use inside a label markup span (replaces grouping braces with parentheses).</summary>
    /// <param name="text">Literal text.</param>
    /// <returns>Text safe to embed inside a markup span.</returns>
    public static string Escape(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var sb = new StringBuilder(text.Length);
        foreach (char ch in text)
        {
            sb.Append(ch switch
            {
                '{' => '(',
                '}' => ')',
                _ => ch,
            });
        }

        return sb.ToString();
    }

    /// <summary>Wraps <paramref name="text"/> in a native foreground colour span.</summary>
    /// <param name="text">Literal text or nested markup.</param>
    /// <param name="rgbaColor">Color in <c>0xRRGGBBAA</c>.</param>
    /// <returns>Rich-text markup string.</returns>
    public static string Color(string text, uint rgbaColor) =>
        Format([new UiTextRun(text, ColorRgba: rgbaColor)]);

    /// <summary>Formats a sequence of styled runs into one native rich-text markup string.</summary>
    /// <param name="runs">Runs to join, in display order.</param>
    /// <returns>Markup suitable for <see cref="IUiControl.Text"/>.</returns>
    public static string Format(IEnumerable<UiTextRun> runs)
    {
        ArgumentNullException.ThrowIfNull(runs);
        var sb = new StringBuilder();
        foreach (UiTextRun run in runs)
        {
            string raw = run.Text ?? string.Empty;
            if (raw.Length == 0) continue;

            bool hasBackground = run.BackgroundRgba.HasValue;
            bool hasOutline = run.OutlineRgba.HasValue;
            bool hasColor = run.ColorRgba.HasValue;
            bool hasSize = run.FontSize.HasValue;
            if (!hasBackground && !hasOutline && !hasColor && !hasSize && !run.Bold && !run.Italic)
            {
                sb.Append(raw);
                continue;
            }

            int closes = 0;
            if (hasBackground)
            {
                AppendArgbTag(sb, "bg", run.BackgroundRgba!.Value);
                closes++;
            }

            if (hasOutline)
            {
                AppendArgbTag(sb, "outlinecolour", run.OutlineRgba!.Value);
                closes++;
            }

            if (hasColor)
            {
                AppendRgbTag(sb, run.ColorRgba!.Value);
                closes++;
            }

            if (hasSize)
            {
                float size = run.FontSize!.Value;
                if (!float.IsFinite(size) || size < 1f || size > 512f)
                {
                    throw new ArgumentOutOfRangeException(nameof(runs), size, "Run font size must be between 1 and 512 virtual units.");
                }

                sb.Append("<size:")
                    .Append(Math.Clamp((int)MathF.Round(size, MidpointRounding.AwayFromZero), 1, 512).ToString(CultureInfo.InvariantCulture))
                    .Append(">{");
                closes++;
            }

            if (run.Bold)
            {
                sb.Append("<bold>{");
                closes++;
            }

            if (run.Italic)
            {
                sb.Append("<italic>{");
                closes++;
            }

            sb.Append(Escape(raw));
            sb.Append('}', closes);
        }

        return sb.ToString();
    }

    private static void AppendRgbTag(StringBuilder sb, uint rgba)
    {
        uint r = (rgba >> 24) & 0xFFu;
        uint g = (rgba >> 16) & 0xFFu;
        uint b = (rgba >> 8) & 0xFFu;
        sb.Append("<rgb(")
            .Append(r.ToString(CultureInfo.InvariantCulture)).Append(", ")
            .Append(g.ToString(CultureInfo.InvariantCulture)).Append(", ")
            .Append(b.ToString(CultureInfo.InvariantCulture)).Append(")>{");
    }

    private static void AppendArgbTag(StringBuilder sb, string tagName, uint rgba)
    {
        uint r = (rgba >> 24) & 0xFFu;
        uint g = (rgba >> 16) & 0xFFu;
        uint b = (rgba >> 8) & 0xFFu;
        uint a = rgba & 0xFFu;
        sb.Append('<').Append(tagName).Append(":argb(")
            .Append(a.ToString(CultureInfo.InvariantCulture)).Append(", ")
            .Append(r.ToString(CultureInfo.InvariantCulture)).Append(", ")
            .Append(g.ToString(CultureInfo.InvariantCulture)).Append(", ")
            .Append(b.ToString(CultureInfo.InvariantCulture)).Append(")>{");
    }
}
