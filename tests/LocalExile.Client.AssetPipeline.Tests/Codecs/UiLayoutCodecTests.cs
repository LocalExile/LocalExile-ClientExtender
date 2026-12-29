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

        UiLayoutDocument reparsed = Codec.Parse(written, "Metadata/UI/Test.ui");
        Assert.Equal(UiLayoutCodec.Format(doc), UiLayoutCodec.Format(reparsed));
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
            byte[] written = Codec.Write(doc);
            Assert.Empty(AssetTextEncoding.ValidateUtf16LeCrlf(written, expectBom: true, path));

            UiLayoutDocument reparsed = Codec.Parse(written, path);
            Assert.Equal(UiLayoutCodec.Format(doc), UiLayoutCodec.Format(reparsed));

            if (++checkedCount >= 10)
            {
                break;
            }
        }

        Assert.True(checkedCount > 0, "Expected to round-trip stock .ui files.");
    }
}
