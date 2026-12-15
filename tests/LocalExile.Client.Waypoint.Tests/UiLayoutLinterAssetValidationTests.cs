using LocalExile.Client.Waypoint;
using Xunit;

namespace LocalExile.Client.Waypoint.Tests;

public sealed class UiLayoutLinterAssetValidationTests
{
    [Fact]
    public void UiLinter_ValidatesMultilineBorderAndAllImageProperties()
    {
        const string ui = """
        // Image property validation
        <DEFINITIONS>
        begin Frame
            id = root;
            background = "Art/2DArt/UIImages/Mods/dashmod/Bg", stretch;
            border = normal,
                "Art/2DArt/UIImages/Mods/dashmod/BorderTopLeft", "Art/2DArt/UIImages/Mods/dashmod/BorderTop", "Art/2DArt/UIImages/Mods/dashmod/BorderTopRight",
                "Art/2DArt/UIImages/Mods/dashmod/BorderLeft", "Art/2DArt/UIImages/Mods/dashmod/BorderRight",
                "Art/2DArt/UIImages/Mods/dashmod/BorderBottomLeft", "Art/2DArt/UIImages/Mods/dashmod/BorderBottom", "Art/2DArt/UIImages/Mods/dashmod/BorderBottomRight";
            border_position = outside;

            begin Picture
                id = sprite_picture;
                source = "Art/2DArt/UIImages/Mods/dashmod/Picture", true, false, true;
            end

            begin Picture
                id = client_string_picture;
                source = "{TutorialPanelHelpTitle}";
            end

            begin Picture
                id = texture_picture;
                source_texture = "Art/Textures/Mods/dashmod/Picture.dds";
            end

            begin Button
                id = action_button;
                draw_mode = DrawModeStretched;
                normal_image = "Art/2DArt/UIImages/Mods/dashmod/BtnNormal";
                hover_image = "Art/2DArt/UIImages/Mods/dashmod/BtnHover";
                pressed_image = "Art/2DArt/UIImages/Mods/dashmod/BtnDown";
            end
        end
        """;

        var knownSprites = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Art/2DArt/UIImages/Mods/dashmod/Bg",
            "Art/2DArt/UIImages/Mods/dashmod/BorderTopLeft",
            "Art/2DArt/UIImages/Mods/dashmod/BorderTop",
            "Art/2DArt/UIImages/Mods/dashmod/BorderTopRight",
            "Art/2DArt/UIImages/Mods/dashmod/BorderLeft",
            "Art/2DArt/UIImages/Mods/dashmod/BorderRight",
            "Art/2DArt/UIImages/Mods/dashmod/BorderBottomLeft",
            "Art/2DArt/UIImages/Mods/dashmod/BorderBottom",
            "Art/2DArt/UIImages/Mods/dashmod/BorderBottomRight",
            "Art/2DArt/UIImages/Mods/dashmod/Picture",
            "Art/2DArt/UIImages/Mods/dashmod/BtnNormal",
            "Art/2DArt/UIImages/Mods/dashmod/BtnHover",
            "Art/2DArt/UIImages/Mods/dashmod/BtnDown",
        };
        var knownAssets = new HashSet<string>(StringComparer.Ordinal)
        {
            "art/textures/mods/dashmod/picture.dds",
            "art/textures/mods/dashmod/picture.dds.header",
        };

        var diagnostics = UiLayoutLinter.Lint(ui, "panel.ui", customControls: null, knownAssets, knownSprites);

        Assert.DoesNotContain(diagnostics, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void UiLinter_ReportsMissingModImagesAndMissingDdsHeader()
    {
        const string ui = """
        // Missing mod assets
        <DEFINITIONS>
        begin Frame
            id = root;
            background = "Art/2DArt/UIImages/Mods/dashmod/MissingBg", tile;
            border = normal,
                "Art/2DArt/UIImages/Mods/dashmod/Ok", "Art/2DArt/UIImages/Mods/dashmod/Ok", "Art/2DArt/UIImages/Mods/dashmod/MissingCorner",
                "Art/2DArt/UIImages/Mods/dashmod/Ok", "Art/2DArt/UIImages/Mods/dashmod/Ok",
                "Art/2DArt/UIImages/Mods/dashmod/Ok", "Art/2DArt/UIImages/Mods/dashmod/Ok", "Art/2DArt/UIImages/Mods/dashmod/Ok";

            begin Picture
                id = sprite_picture;
                source = "Art/2DArt/UIImages/Mods/dashmod/MissingSource";
            end

            begin Picture
                id = texture_picture;
                source_texture = "Art/Textures/Mods/dashmod/Picture.dds";
            end

            begin Picture
                id = missing_texture_picture;
                source_texture = "Art/Textures/Mods/dashmod/Missing.dds";
            end

            begin Button
                id = action_button;
                normal_image = "Art/2DArt/UIImages/Mods/dashmod/Ok";
                hover_image = "Art/2DArt/UIImages/Mods/dashmod/MissingHover";
                pressed_image = "Art/2DArt/UIImages/Mods/dashmod/Ok";
            end
        end
        """;

        // The DDS file exists, but its .dds.header is missing. The "Ok" sprite is declared.
        var knownSprites = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Art/2DArt/UIImages/Mods/dashmod/Ok",
        };
        var knownAssets = new HashSet<string>(StringComparer.Ordinal)
        {
            "art/textures/mods/dashmod/picture.dds",
        };

        var diagnostics = UiLayoutLinter.Lint(ui, "missing.ui", customControls: null, knownAssets, knownSprites);

        Assert.Contains(diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.Code == "UI025" && d.Message.Contains("MissingBg", StringComparison.Ordinal));
        Assert.Contains(diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.Code == "UI025" && d.Message.Contains("MissingCorner", StringComparison.Ordinal) && d.Message.Contains("TopRight", StringComparison.Ordinal));
        Assert.Contains(diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.Code == "UI025" && d.Message.Contains("MissingSource", StringComparison.Ordinal));
        Assert.Contains(diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.Code == "UI025" && d.Message.Contains("Missing.dds", StringComparison.Ordinal));
        Assert.Contains(diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.Code == "UI025" && d.Message.Contains("MissingHover", StringComparison.Ordinal));
        Assert.Contains(diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.Code == "UI026" && d.Message.Contains("Picture.dds.header", StringComparison.Ordinal));
    }

    [Fact]
    public void UiLinter_AcceptsDeclaredSpritesCaseInsensitivelyAndDoesNotFlagStockSprites()
    {
        const string ui = """
        // Stock + declared sprite names
        <DEFINITIONS>
        begin Frame
            id = root;
            background = "Art/2DArt/UIImages/Common/Background1", tile;

            begin Picture
                id = stock_picture;
                source = "Art/2DArt/UIImages/InGame/Divider";
            end

            begin Picture
                id = declared_picture;
                source = "art/2dart/uiimages/ingame/custombuttonnormal";
            end

            begin Button
                id = button;
                normal_image = "Art/2DArt/UIImages/InGame/StockButtonNormal";
            end
        end
        """;

        var knownSprites = new HashSet<string>(StringComparer.Ordinal)
        {
            "Art/2DArt/UIImages/InGame/CustomButtonNormal",
        };
        var knownAssets = new HashSet<string>(StringComparer.Ordinal);

        var diagnostics = UiLayoutLinter.Lint(ui, "stock.ui", customControls: null, knownAssets, knownSprites);

        Assert.DoesNotContain(diagnostics, d => d.Code is "UI025" or "UI026" or "UI027" or "UI028");
    }

    [Fact]
    public void UiLinter_ReportsMalformedBorderImageReferencesAndUnsupportedBackgroundMode()
    {
        const string ui = """
        // Malformed image references
        <DEFINITIONS>
        begin Frame
            id = root;
            background = "Art/2DArt/UIImages/Mods/dashmod/Bg", shrink;
            border = normal,
                "Art/2DArt/UIImages/Mods/dashmod/TL", "Art/2DArt/UIImages/Mods/dashmod/T", "Art/2DArt/UIImages/Mods/dashmod/TR",
                "Art/2DArt/UIImages/Mods/dashmod/L", "Art/2DArt/UIImages/Mods/dashmod/R",
                "Art/2DArt/UIImages/Mods/dashmod/BL", "Art/2DArt/UIImages/Mods/dashmod/B";

            begin Picture
                id = bad_ext;
                source_texture = "Art/2DArt/Mods/dashmod/picture.png";
            end

            begin Button
                id = bad_button;
                normal_image = 123;
            end

            begin Frame
                id = child;
                border = normal, "Art/2DArt/UIImages/Mods/dashmod/OnlyOne";
            end
        end
        """;

        var diagnostics = UiLayoutLinter.Lint(ui, "malformed.ui");

        Assert.Contains(diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.Code == "UI028" && d.Message.Contains("8 sprite", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.Code == "UI027" && d.Message.Contains("shrink", StringComparison.Ordinal));
        Assert.Contains(diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.Code == "UI027" && d.Message.Contains(".png", StringComparison.Ordinal));
        Assert.Contains(diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.Code == "UI027" && d.Message.Contains("normal_image", StringComparison.Ordinal));
    }

    [Fact]
    public void UiLinter_SupportsStockIncludeAndTemplateDirectives()
    {
        const string ui = """
        // Stock-style include + template
        include "Metadata/UI/InGameState/TutorialPanel/TutorialHelper.ui"

        <DEFINITIONS>

        template Label
            id = TITLE;
            font = Fonts.NormalSC;
            foreground_colour = Colours.White;
        end

        begin Frame
            id = root;
            begin Label based on TITLE
                id = heading;
                text = {SomeClientText};
            end
        end
        """;

        var diagnostics = UiLayoutLinter.Lint(ui, "templated.ui");

        Assert.DoesNotContain(diagnostics, d => d.Code is "UI004" or "UI009" or "UI010" or "UI012" or "UI013");
    }

    [Fact]
    public void ValidatePackageDirectory_AcceptsDeclaredSpriteNamesAndValidatesSpriteTexturePairs()
    {
        string temp = Path.Combine(Path.GetTempPath(), "nm-ui-assets-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            string texture = "Art/Textures/Mods/dashmod/PanelBg.dds";
            string textureFull = Path.Combine(temp, "client", "Art", "Textures", "Mods", "dashmod", "PanelBg.dds");
            WriteFile(textureFull, "DDS "u8.ToArray());
            WriteFile(textureFull + ".header", "header"u8.ToArray());

            string uiFull = Path.Combine(temp, "client", "Metadata", "UI", "Mods", "dashmod", "Panel.ui");
            WriteFile(uiFull, ModBundlePacker.EncodeClientText("""
            // Declared sprite validation
            <DEFINITIONS>
            begin Frame
                id = panel;
                background = "Art/2DArt/UIImages/Mods/dashmod/PanelBg", stretch;
                border = normal,
                    "Art/2DArt/UIImages/Mods/dashmod/PanelBg", "Art/2DArt/UIImages/Mods/dashmod/PanelBg", "Art/2DArt/UIImages/Mods/dashmod/PanelBg",
                    "Art/2DArt/UIImages/Mods/dashmod/PanelBg", "Art/2DArt/UIImages/Mods/dashmod/PanelBg",
                    "Art/2DArt/UIImages/Mods/dashmod/PanelBg", "Art/2DArt/UIImages/Mods/dashmod/PanelBg", "Art/2DArt/UIImages/Mods/dashmod/PanelBg";

                begin Picture
                    id = texture_picture;
                    source_texture = "Art/Textures/Mods/dashmod/PanelBg.dds";
                end

                begin Button
                    id = action_button;
                    normal_image = "Art/2DArt/UIImages/InGame/CustomButtonNormal";
                end
            end
            """));

            var manifest = new DualModManifest
            {
                Id = "dashmod",
                Name = "Dash Mod",
                Version = "1.0.0",
                CompatibleClientVersions = ["0.5.2-beta"],
                NativeClient = new NativeClientManifest
                {
                    SdkVersionRange = ">=0.1.0-poc <2.0.0",
                    PayloadDir = "client",
                    SpritePatches =
                    [
                        new SpritePatchDeclaration("Art/2DArt/UIImages/Mods/dashmod/PanelBg", texture, 0, 0, 64, 64),
                        new SpritePatchDeclaration("Art/2DArt/UIImages/InGame/CustomButtonNormal", texture, 0, 0, 64, 64),
                        new SpritePatchDeclaration("Art/2DArt/UIImages/InGame/StockSprite", "Art/Textures/Interface/2D/2DArt/UIImages/InGame/Stock.dds", 0, 0, 32, 32),
                    ]
                }
            };
            File.WriteAllText(Path.Combine(temp, "mod.json"), manifest.ToJson());

            ValidationReport validReport = DualModPackageValidator.ValidatePackageDirectory(temp, SemVer.Parse("1.6.0"));
            Assert.True(validReport.IsValid, string.Join(Environment.NewLine, validReport.Errors.Select(e => $"{e.Code}: {e.Message}")));
            Assert.DoesNotContain(validReport.Diagnostics, d => d.Code is "UI025" or "UI026" or "UI027" or "UI028");

            // Missing .dds.header must be reported (UI026).
            File.Delete(textureFull + ".header");
            ValidationReport missingHeader = DualModPackageValidator.ValidatePackageDirectory(temp, SemVer.Parse("1.6.0"));
            Assert.False(missingHeader.IsValid);
            Assert.Contains(missingHeader.Errors, e => e.Code == "UI026" && e.Message.Contains("PanelBg.dds.header", StringComparison.Ordinal));

            // Missing .dds must be reported (UI025).
            File.Delete(textureFull);
            ValidationReport missingTexture = DualModPackageValidator.ValidatePackageDirectory(temp, SemVer.Parse("1.6.0"));
            Assert.False(missingTexture.IsValid);
            Assert.Contains(missingTexture.Errors, e => e.Code == "UI025" && e.Message.Contains("PanelBg.dds", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(temp))
            {
                Directory.Delete(temp, recursive: true);
            }
        }
    }

    private static void WriteFile(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
    }
}
