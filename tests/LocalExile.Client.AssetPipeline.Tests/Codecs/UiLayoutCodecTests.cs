using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.UI;
using Xunit;

namespace LocalExile.Client.AssetPipeline.Tests.Codecs;

public sealed class UiLayoutCodecTests
{
    private static readonly UiLayoutCodec Codec = UiLayoutCodec.Instance;

    [Fact]
    public void RoundTrip_ValidUiLayout_PreservesAstAndUtf16LeBomCrlf()
    {
        const string source = """
            <DEFINITIONS>
            // Shared panel styling
            const $PanelWidth = 420;

            template StyledButton based on Button
                width = 120;
                height = 32;
            end

            <LAYOUT>
            begin Frame
                id = root_panel;
                width = $PanelWidth;
                height = 300;
                background_colour = argb(220, 12, 14, 18);

                begin StyledButton
                    id = confirm_btn;
                    text = "Confirm";
                end

                begin Label
                    id = title_lbl;
                    font = Fonts.Normal;
                    text = "Editor";
                end
            end
            """;

        byte[] input = AssetTextEncoding.EncodeUtf16LeCrlf(source, includeBom: true);
        UiLayoutDocument doc = Codec.Parse(input, "Metadata/UI/Test.ui");
        Assert.Empty(Codec.Validate(doc, "Metadata/UI/Test.ui"));

        byte[] written = Codec.Write(doc);
        Assert.Empty(AssetTextEncoding.ValidateUtf16LeCrlf(written, expectBom: true, "Metadata/UI/Test.ui"));
        string writtenText = AssetTextEncoding.Decode(written);
        Assert.False(writtenText.StartsWith("<DEFINITIONS>", StringComparison.Ordinal),
            "PoE 3.29 client crashes when <DEFINITIONS> starts at character 0 after the BOM.");

        UiLayoutDocument reparsed = Codec.Parse(written, "Metadata/UI/Test.ui");
        Assert.Equal(UiLayoutCodec.Format(doc), UiLayoutCodec.Format(reparsed));
    }

    [Fact]
    public void ParseAndValidate_TokenizerCoverageFontSpacingChildPropertiesAndDepthCap()
    {
        // Unclosed quote must throw instead of being silently skipped.
        Assert.Throws<InvalidDataException>(() => UiLayoutCodec.ParseText("begin Frame\n\ttext = \"unclosed;\nend\n"));

        // Fonts["Scope"].Normal must not gain spaces around the quoted string.
        UiLayoutDocument fontDoc = UiLayoutCodec.ParseText("""
            begin Label
                font = Fonts["Scope"].Normal;
                stack.pic:source = "Art/Textures/icon.dds";
            end
            """);
        string formatted = UiLayoutCodec.Format(fontDoc);
        Assert.Contains("font = Fonts[\"Scope\"].Normal;", formatted, StringComparison.Ordinal);
        Assert.Empty(Codec.Validate(fontDoc, "font.ui"));

        // Unknown child-scoped property on stock control must emit UI003 error.
        UiLayoutDocument badChildProp = UiLayoutCodec.ParseText("""
            begin Frame
                stack.pic:not_a_real_prop = 1;
            end
            """);
        Assert.Contains(Codec.Validate(badChildProp, "bad_child.ui"),
            d => d.Code == "UI003" && d.Severity == AssetDiagnosticSeverity.Error);

        // Template/custom property is downgraded to Warning, not Error.
        UiLayoutDocument templateProp = UiLayoutCodec.ParseText("""
            template CustomCard based on Frame
                custom_card_prop = "Card";
            end
            """);
        IReadOnlyList<AssetDiagnostic> tplDiags = Codec.Validate(templateProp, "tpl.ui");
        Assert.DoesNotContain(tplDiags, d => d.Severity == AssetDiagnosticSeverity.Error);
        Assert.Contains(tplDiags, d => d.Code == "UI003" && d.Severity == AssetDiagnosticSeverity.Warning);

        // Excessive nesting depth must throw InvalidDataException instead of StackOverflowException.
        string deepUi = string.Concat(Enumerable.Repeat("begin Frame\n", 200))
                        + string.Concat(Enumerable.Repeat("end\n", 200));
        Assert.Throws<InvalidDataException>(() => UiLayoutCodec.ParseText(deepUi));
    }

    [Fact]
    public void NegativeControls_InvalidSyntaxAndValidationRules()
    {
        Assert.Throws<InvalidDataException>(() => UiLayoutCodec.ParseText("begin Frame\n\tid = a;\n"));
        Assert.Throws<InvalidDataException>(() => UiLayoutCodec.ParseText("end\n"));
        Assert.Throws<InvalidDataException>(() => UiLayoutCodec.ParseText("begin Frame\n\twidth = 100\nend\n"));

        UiLayoutDocument invalidDoc = UiLayoutCodec.ParseText("""
            begin UnknownWidget
                id = dup;
                not_a_real_prop = 1;
                background_colour = rgba(255, 0, 0, 128);
                width = $MissingConst;
            end
            begin Label
                id = dup;
            end
            """);

        IReadOnlyList<AssetDiagnostic> diags = Codec.Validate(invalidDoc, "bad.ui");
        Assert.Contains(diags, d => d.Code == "UI002" && d.Severity == AssetDiagnosticSeverity.Warning);
        Assert.Contains(diags, d => d.Code == "UI003" && d.Severity == AssetDiagnosticSeverity.Error);
        Assert.Contains(diags, d => d.Code == "UI004" && d.Severity == AssetDiagnosticSeverity.Error);
        Assert.Contains(diags, d => d.Code == "UI005" && d.Severity == AssetDiagnosticSeverity.Error);
        Assert.Contains(diags, d => d.Code == "UI006" && d.Severity == AssetDiagnosticSeverity.Warning);
    }

    [Fact]
    public void ReviewRegressions_TitlePropertyQuotedLiteralsAndAttachedComments()
    {
        // Unverified "title" property must not be in KnownProperties and must emit UI003 on stock controls.
        Assert.DoesNotContain("title", UiLayoutCodec.KnownProperties);
        UiLayoutDocument titleDoc = UiLayoutCodec.ParseText("""
            begin Frame
                title = "Window";
            end
            """);
        Assert.Contains(Codec.Validate(titleDoc, "title.ui"),
            d => d.Code == "UI003" && d.Severity == AssetDiagnosticSeverity.Error);

        // Quoted string literals containing rgba(...) or $const must not trigger UI005 or UI006.
        UiLayoutDocument quotedDoc = UiLayoutCodec.ParseText("""
            begin Label
                text = "Use rgba(255,0,0,1) for $price";
            end
            """);
        IReadOnlyList<AssetDiagnostic> quotedDiags = Codec.Validate(quotedDoc, "quoted.ui");
        Assert.DoesNotContain(quotedDiags, d => d.Code == "UI005");
        Assert.DoesNotContain(quotedDiags, d => d.Code == "UI006");

        // Backslash-terminated quoted strings must still close at '"' (matching TokenRegex) so trailing tokens are validated.
        UiLayoutDocument backslashQuotedDoc = UiLayoutCodec.ParseText("""
            begin Label
                text = "foo\\" rgba(255, 0, 0, 128) $MissingConst;
                caption = "C:\" rgba(1, 2, 3, 4) $OtherMissing;
            end
            """);
        IReadOnlyList<AssetDiagnostic> backslashDiags = Codec.Validate(backslashQuotedDoc, "backslash.ui");
        Assert.Contains(backslashDiags, d => d.Code == "UI005" && d.Location == "root.begin[Label].text");
        Assert.Contains(backslashDiags, d => d.Code == "UI006" && d.Location == "root.begin[Label].text");
        Assert.Contains(backslashDiags, d => d.Code == "UI005" && d.Location == "root.begin[Label].caption");
        Assert.Contains(backslashDiags, d => d.Code == "UI006" && d.Location == "root.begin[Label].caption");

        // Inline comments attached without whitespace must not be swallowed into tokens.
        UiLayoutDocument attachedCommentDoc = UiLayoutCodec.ParseText("""
            begin Frame
                width = 100/*inline*/;
                height = 50;//trailing
            end//close
            """);
        UiBlockNode block = Assert.IsType<UiBlockNode>(Assert.Single(attachedCommentDoc.Items, static n => n is UiBlockNode));
        Assert.Equal("Frame", block.TypeName);
        Assert.Contains(block.Items, static n => n is UiPropertyNode p && p.Key == "width" && p.Value == "100");
        Assert.Contains(block.Items, static n => n is UiPropertyNode p && p.Key == "height" && p.Value == "50");
        Assert.Empty(Codec.Validate(attachedCommentDoc, "attached.ui"));
    }

    [Fact]
    public void RoundTrip_Real329Bundles2UiFiles_WhenClientPresent()
    {
        string? clientDir = PassiveSkillGraphCodecTests.ResolveStockClientDir();
        if (clientDir is null)
        {
            return;
        }

        using var reader = Bundles2Reader.Open(clientDir, bundleCacheBudgetBytes: 16L * 1024 * 1024);
        int checkedCount = 0;
        foreach (string path in reader.ListPaths("Metadata/UI/"))
        {
            if (!path.EndsWith(".ui", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!reader.TryReadFile(path, out byte[] raw) || raw.Length == 0)
            {
                continue;
            }

            UiLayoutDocument doc = Codec.Parse(raw, path);
            IReadOnlyList<AssetDiagnostic> valDiags = Codec.Validate(doc, path);
            // Stock metadata/ui/ingamestate/tutorials/*.ui files contain legacy 'title' on TutorialArticle,
            // which is intentionally absent from the 3.29.3d scanner keyword table (matching UiLayoutLinter).
            Assert.DoesNotContain(valDiags, d =>
                d.Code == "UI003"
                && d.Severity == AssetDiagnosticSeverity.Error
                && !(path.StartsWith("metadata/ui/ingamestate/tutorials/", StringComparison.OrdinalIgnoreCase)
                     && d.Location == "root.begin[TutorialArticle].title"));

            byte[] written = Codec.Write(doc);
            Assert.Empty(AssetTextEncoding.ValidateUtf16LeCrlf(written, expectBom: true, path));
            Assert.False(AssetTextEncoding.Decode(written).StartsWith("<DEFINITIONS>", StringComparison.Ordinal));

            UiLayoutDocument reparsed = Codec.Parse(written, path);
            Assert.Equal(UiLayoutCodec.Format(doc), UiLayoutCodec.Format(reparsed));

            checkedCount++;
        }

        Assert.True(checkedCount > 0, "Expected to round-trip stock .ui files.");
    }
}
