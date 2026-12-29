using System.Buffers.Binary;
using System.Text;
using System.Xml.Linq;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Text;
using LocalExile.Client.Host;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Waypoint;
using Xunit;

namespace LocalExile.Client.Waypoint.Tests;

[CollectionDefinition("LeceCacheBridgeSerial", DisableParallelization = true)]
public sealed class LeceCacheBridgeSerialCollection;

[Collection("LeceCacheBridgeSerial")]
public sealed class UiFontsTests
{
    private const string SampleUiSettings = """
<?xml version="1.0"?>
<!-- stock settings comment -->
<Props id="PathOfExile">

	<Point id="ScreenBufferPercentage" x="0" y="0"/>
	<!-- Fonts to install -->
	<InstalledFont id="FontinRegular" typeface="Fontin" value="Art/2DArt/Fonts/Fontin-Regular.ttf"/>
	<Font id="Normal" typeface="Fontin" size="33"/>

	<Props id="Button">
		<Font id="Normal" typeface="OptimusPrincepsSemiBold" size="32"/>
	</Props>
</Props>
""";

    [Fact]
    public void DualModManifest_ParsesAndRoundTripsUiFontsDeclarations()
    {
        const string json = """
        {
          "id": "font-mod",
          "name": "Font Mod",
          "version": "1.0.0",
          "compatibleClientVersions": ["0.5.2-beta"],
          "kind": "feature",
          "nativeClient": {
            "required": true,
            "sdkVersionRange": ">=1.0.0 <2.0.0",
            "supportedBuilds": ["3.29.3d"],
            "payloadDir": "client",
            "uiFonts": [
              {
                "id": "ModRegular",
                "typeface": "Mod Font",
                "file": "Art/2DArt/Fonts/Mods/font-mod/ModFont.ttf",
                "ignoredUnknownProperty": 123
              },
              {
                "id": "ModBold",
                "typeface": "Mod Font",
                "file": "Art/2DArt/Fonts/Mods/font-mod/ModFont-Bold.otf",
                "size": 40,
                "style": "bold",
                "bold": true,
                "italic": true,
                "typefaceId": "ModBoldInstalled"
              }
            ]
          }
        }
        """;

        DualModManifest manifest = DualModManifest.Parse(json);
        Assert.NotNull(manifest.NativeClient);
        Assert.Equal(2, manifest.NativeClient!.UiFonts.Count);

        UiFontDeclaration regular = manifest.NativeClient.UiFonts[0];
        Assert.Equal("ModRegular", regular.Id);
        Assert.Equal("Mod Font", regular.Typeface);
        Assert.Equal("Art/2DArt/Fonts/Mods/font-mod/ModFont.ttf", regular.File);
        Assert.Equal(33, regular.Size);
        Assert.True(string.IsNullOrEmpty(regular.Style));
        Assert.False(regular.Bold);
        Assert.False(regular.Italic);
        Assert.Equal("ModRegular", regular.EffectiveTypefaceId);

        UiFontDeclaration bold = manifest.NativeClient.UiFonts[1];
        Assert.Equal("ModBold", bold.Id);
        Assert.Equal(40, bold.Size);
        Assert.Equal("bold", bold.Style);
        Assert.True(bold.Bold);
        Assert.True(bold.Italic);
        Assert.Equal("ModBoldInstalled", bold.EffectiveTypefaceId);

        string serialized = manifest.ToJson();
        Assert.Contains("\"uiFonts\"", serialized, StringComparison.Ordinal);
        DualModManifest reparsed = DualModManifest.Parse(serialized);
        Assert.Equal(2, reparsed.NativeClient!.UiFonts.Count);
        Assert.Equal("ModBoldInstalled", reparsed.NativeClient.UiFonts[1].EffectiveTypefaceId);
        Assert.Equal(40, reparsed.NativeClient.UiFonts[1].Size);
    }

    [Fact]
    public void ValidatePackageDirectory_AcceptsValidUiFontsAndNamespacedFontPayloadFiles()
    {
        string tempRoot = CreateTempDir("font-valid");
        try
        {
            string packageDir = Path.Combine(tempRoot, "font-mod");
            WriteModPackage(packageDir, "font-mod", """
                "uiFonts": [
                  { "id": "ModRegular", "typeface": "Mod Font", "file": "Art/2DArt/Fonts/Mods/font-mod/ModFont.ttf" },
                  {
                    "id": "ModBold", "typeface": "Mod Font",
                    "file": "Art/2DArt/Fonts/Mods/font-mod/ModFont-Bold.otf",
                    "size": 40, "style": "bold", "bold": true, "typefaceId": "ModBoldInstalled"
                  }
                ]
                """);
            WritePayloadFont(packageDir, "Art/2DArt/Fonts/Mods/font-mod/ModFont.ttf");
            WritePayloadFont(packageDir, "Art/2DArt/Fonts/Mods/font-mod/ModFont-Bold.otf");

            ValidationReport report = DualModPackageValidator.ValidatePackageDirectory(packageDir, new SemVer(1, 7, 2));
            Assert.True(report.IsValid, string.Join(Environment.NewLine, report.Errors.Select(e => $"{e.Code}: {e.Message}")));
            Assert.DoesNotContain(report.Errors, e => e.Code.StartsWith("FNT", StringComparison.Ordinal));
            Assert.DoesNotContain(report.Errors, e => e.Code == "PAY003");
        }
        finally
        {
            DeleteTempDir(tempRoot);
        }
    }

    [Fact]
    public void ValidatePackageDirectory_RejectsInvalidUiFontDeclarationsWithFntDiagnostics()
    {
        string tempRoot = CreateTempDir("font-invalid");
        try
        {
            var cases = new (string Name, string FontsJson, string? PayloadFile, string ExpectedCode)[]
            {
                (
                    "missing-file",
                    """
                    "uiFonts": [ { "id": "ModFont", "typeface": "Mod Font", "file": "Art/2DArt/Fonts/Mods/font-bad/ModFont.ttf" } ]
                    """,
                    null,
                    "FNT003"),
                (
                    "bad-extension",
                    """
                    "uiFonts": [ { "id": "ModFont", "typeface": "Mod Font", "file": "Art/2DArt/Fonts/Mods/font-bad/ModFont.txt" } ]
                    """,
                    "Art/2DArt/Fonts/Mods/font-bad/ModFont.txt",
                    "FNT002"),
                (
                    "bad-id",
                    """
                    "uiFonts": [ { "id": "Bad<Id", "typeface": "Mod Font", "file": "Art/2DArt/Fonts/Mods/font-bad/ModFont.ttf" } ]
                    """,
                    "Art/2DArt/Fonts/Mods/font-bad/ModFont.ttf",
                    "FNT001"),
                (
                    "bad-typeface",
                    """
                    "uiFonts": [ { "id": "ModFont", "typeface": "Bad&Typeface", "file": "Art/2DArt/Fonts/Mods/font-bad/ModFont.ttf" } ]
                    """,
                    "Art/2DArt/Fonts/Mods/font-bad/ModFont.ttf",
                    "FNT001"),
                (
                    "path-traversal",
                    """
                    "uiFonts": [ { "id": "ModFont", "typeface": "Mod Font", "file": "../outside.ttf" } ]
                    """,
                    null,
                    "FNT002"),
                (
                    "rooted-path",
                    """
                    "uiFonts": [ { "id": "ModFont", "typeface": "Mod Font", "file": "/Art/2DArt/Fonts/Mods/font-bad/ModFont.ttf" } ]
                    """,
                    null,
                    "FNT002"),
                (
                    "wrong-namespace",
                    """
                    "uiFonts": [ { "id": "ModFont", "typeface": "Mod Font", "file": "Art/2DArt/Fonts/Mods/other-mod/ModFont.ttf" } ]
                    """,
                    "Art/2DArt/Fonts/Mods/other-mod/ModFont.ttf",
                    "FNT002"),
                (
                    "size-out-of-range",
                    """
                    "uiFonts": [ { "id": "ModFont", "typeface": "Mod Font", "file": "Art/2DArt/Fonts/Mods/font-bad/ModFont.ttf", "size": 513 } ]
                    """,
                    "Art/2DArt/Fonts/Mods/font-bad/ModFont.ttf",
                    "FNT004"),
                (
                    "invalid-style",
                    """
                    "uiFonts": [ { "id": "ModFont", "typeface": "Mod Font", "file": "Art/2DArt/Fonts/Mods/font-bad/ModFont.ttf", "style": "underline" } ]
                    """,
                    "Art/2DArt/Fonts/Mods/font-bad/ModFont.ttf",
                    "FNT004"),
                (
                    "duplicate-font-id",
                    """
                    "uiFonts": [
                      { "id": "ModFont", "typeface": "Mod Font", "file": "Art/2DArt/Fonts/Mods/font-bad/ModFont.ttf" },
                      { "id": "ModFont", "typeface": "Mod Font", "file": "Art/2DArt/Fonts/Mods/font-bad/ModFont2.ttf" }
                    ]
                    """,
                    "Art/2DArt/Fonts/Mods/font-bad/ModFont.ttf",
                    "FNT005"),
                (
                    "duplicate-installed-font-id",
                    """
                    "uiFonts": [
                      { "id": "ModFontA", "typeface": "Mod Font", "file": "Art/2DArt/Fonts/Mods/font-bad/ModFont.ttf", "typefaceId": "SharedInstalled" },
                      { "id": "ModFontB", "typeface": "Mod Font", "file": "Art/2DArt/Fonts/Mods/font-bad/ModFont.ttf", "typefaceId": "SharedInstalled" }
                    ]
                    """,
                    "Art/2DArt/Fonts/Mods/font-bad/ModFont.ttf",
                    "FNT005")
            };

            foreach (var c in cases)
            {
                string packageDir = Path.Combine(tempRoot, c.Name);
                WriteModPackage(packageDir, "font-bad", c.FontsJson);
                if (c.PayloadFile is not null)
                {
                    WritePayloadFont(packageDir, c.PayloadFile);
                }

                ValidationReport report = DualModPackageValidator.ValidatePackageDirectory(packageDir, new SemVer(1, 7, 2));
                Assert.False(report.IsValid, $"Case '{c.Name}' unexpectedly validated.");
                Assert.Contains(report.Errors, e => e.Code == c.ExpectedCode);
            }
        }
        finally
        {
            DeleteTempDir(tempRoot);
        }
    }

    [Fact]
    public void DetectConflicts_RejectsDuplicateUiFontAndInstalledFontIdsAcrossModsWithCnf012()
    {
        var modA = new DualModManifest
        {
            Id = "font-a",
            Version = "1.0.0",
            NativeClient = new NativeClientManifest
            {
                UiFonts = [new("SharedFont", "Type A", "Art/2DArt/Fonts/Mods/font-a/A.ttf", TypefaceId: "SharedInstalled")]
            }
        };
        var modB = new DualModManifest
        {
            Id = "font-b",
            Version = "1.0.0",
            NativeClient = new NativeClientManifest
            {
                UiFonts = [new("SharedFont", "Type B", "Art/2DArt/Fonts/Mods/font-b/B.ttf", TypefaceId: "SharedInstalled")]
            }
        };

        IReadOnlyList<CrossModConflict> conflicts = DualModPackageValidator.DetectConflicts([modA, modB]);
        Assert.Contains(conflicts, c => c.Code == "CNF012" && c.Kind == "UiFont" &&
            c.Resource == "Fonts.SharedFont" && c.Message.Contains("SharedFont", StringComparison.Ordinal));
        Assert.Contains(conflicts, c => c.Code == "CNF012" && c.Kind == "UiFont" &&
            c.Resource == "InstalledFont.SharedInstalled" && c.Message.Contains("SharedInstalled", StringComparison.Ordinal));

        // Different Fonts.<id> but colliding InstalledFont id (typefaceId) also conflicts.
        var modC = new DualModManifest
        {
            Id = "font-c",
            Version = "1.0.0",
            NativeClient = new NativeClientManifest
            {
                UiFonts = [new("FontC", "Type C", "Art/2DArt/Fonts/Mods/font-c/C.ttf", TypefaceId: "SharedInstalledC")]
            }
        };
        var modD = new DualModManifest
        {
            Id = "font-d",
            Version = "1.0.0",
            NativeClient = new NativeClientManifest
            {
                UiFonts = [new("FontD", "Type D", "Art/2DArt/Fonts/Mods/font-d/D.ttf", TypefaceId: "SharedInstalledC")]
            }
        };

        IReadOnlyList<CrossModConflict> installedConflicts = DualModPackageValidator.DetectConflicts([modC, modD]);
        Assert.Contains(installedConflicts, c => c.Code == "CNF012" && c.Kind == "UiFont" &&
            c.Resource == "InstalledFont.SharedInstalledC" && c.Message.Contains("SharedInstalledC", StringComparison.Ordinal));
    }

    [Fact]
    public void UiLayoutLinter_RecognizesCustomUiFontsAndKeepsStockFontReferencesAccepted()
    {
        const string ui = """
        // Custom font references
        <DEFINITIONS>
        begin Frame
            id = font_win;
            begin Label
                id = custom_label;
                font = Fonts.ModFont;
            end
            begin TextBox
                id = custom_box;
                font = Fonts[ "ModFont" ].Bold;
            end
            begin Label
                id = stock_label;
                font = Fonts.Normal;
            end
            begin TextBox
                id = stock_box;
                font = Fonts[ "TextBox" ].Normal;
            end
        end
        """;

        var knownDiags = UiLayoutLinter.Lint(ui, "fonts.ui", knownFontIds: ["ModFont"]);
        Assert.DoesNotContain(knownDiags, d => d.Code == "UI025");
        Assert.DoesNotContain(knownDiags, d => d.Severity == DiagnosticSeverity.Error);

        string unknownUi = ui.Replace("font = Fonts.ModFont;", "font = Fonts.UnknownFont;", StringComparison.Ordinal);
        var unknownDiags = UiLayoutLinter.Lint(unknownUi, "fonts.ui", knownFontIds: ["ModFont"]);
        Assert.Contains(unknownDiags, d => d.Severity == DiagnosticSeverity.Warning && d.Code == "UI025" &&
            d.Message.Contains("UnknownFont", StringComparison.Ordinal));
        Assert.DoesNotContain(unknownDiags, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void ValidatePackageDirectory_AcceptsUiLayoutReferencingDeclaredUiFonts()
    {
        string tempRoot = CreateTempDir("font-ui-ref");
        try
        {
            string packageDir = Path.Combine(tempRoot, "font-ui");
            WriteModPackage(packageDir, "font-ui", """
                "uiFonts": [
                  { "id": "ModFont", "typeface": "Mod Font", "file": "Art/2DArt/Fonts/Mods/font-ui/ModFont.ttf" }
                ]
                """);
            WritePayloadFont(packageDir, "Art/2DArt/Fonts/Mods/font-ui/ModFont.ttf");
            string uiPath = Path.Combine(packageDir, "client", "Metadata", "UI", "Mods", "font-ui", "Panel.ui");
            Directory.CreateDirectory(Path.GetDirectoryName(uiPath)!);
            File.WriteAllText(uiPath, """
                // Mod panel using custom font
                <DEFINITIONS>
                begin Frame
                    id = panel;
                    begin Label
                        id = title;
                        font = Fonts.ModFont;
                        text = "Hello";
                    end
                end
                """, new UTF8Encoding(false));

            ValidationReport report = DualModPackageValidator.ValidatePackageDirectory(packageDir, new SemVer(1, 7, 2));
            Assert.True(report.IsValid, string.Join(Environment.NewLine, report.Errors.Select(e => $"{e.Code}: {e.Message}")));
            Assert.DoesNotContain(report.Diagnostics, d => d.Code == "UI025");
        }
        finally
        {
            DeleteTempDir(tempRoot);
        }
    }

    [Fact]
    public void WaypointInstaller_MergesUiFontsIntoMergedCacheWithExactEncodingAndHostMount()
    {
        string tempRoot = CreateTempDir("font-merged");
        string localExileRoot = Path.Combine(tempRoot, "LocalExile");
        string stockClient = Path.Combine(localExileRoot, "Client");
        string packageDir = Path.Combine(tempRoot, "font-mod");
        try
        {
            WriteStockUiSettings(stockClient);
            WriteModPackage(packageDir, "font-mod", """
                "uiFonts": [
                  {
                    "id": "ModFont",
                    "typeface": "Mod Font",
                    "file": "Art/2DArt/Fonts/Mods/font-mod/ModFont.ttf",
                    "size": 40,
                    "style": "italic",
                    "bold": true,
                    "italic": true,
                    "typefaceId": "ModFontInstalled"
                  }
                ]
                """);
            WritePayloadFont(packageDir, "Art/2DArt/Fonts/Mods/font-mod/ModFont.ttf", [0x00, 0x01, 0x00, 0x00, 0x4D, 0x4F, 0x44, 0x46]);

            var installer = new WaypointModInstaller();
            InstallAuditReport report = installer.Install(packageDir, localExileRoot, new InstallOptions
            {
                CurrentSdkVersion = new SemVer(1, 7, 2)
            });
            Assert.True(report.Succeeded, report.FailureReason);
            Assert.False(string.IsNullOrWhiteSpace(report.MergedCacheDigest));

            string mergedUiSettingsPath = Path.Combine(
                localExileRoot, "Client", "Mods", ".merged-cache", "Metadata", "UI", "UISettings.xml");
            Assert.True(File.Exists(mergedUiSettingsPath));

            byte[] bytes = File.ReadAllBytes(mergedUiSettingsPath);
            Assert.True(bytes.Length > 2);
            Assert.Equal(0xFF, bytes[0]);
            Assert.Equal(0xFE, bytes[1]);
            string text = Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
            Assert.Contains("<?xml version=\"1.0\"?>", text, StringComparison.Ordinal);
            Assert.Contains("<!-- stock settings comment -->", text, StringComparison.Ordinal);
            Assert.Contains("FontinRegular", text, StringComparison.Ordinal);
            Assert.DoesNotContain("\n", text.Replace("\r\n", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);

            XDocument doc = XDocument.Parse(text);
            XElement root = Assert.IsType<XElement>(doc.Root);
            Assert.Equal("Props", root.Name.LocalName);
            Assert.Equal("PathOfExile", (string?)root.Attribute("id"));

            XElement installedFont = Assert.Single(root.Elements("InstalledFont"), e => (string?)e.Attribute("id") == "ModFontInstalled");
            Assert.Equal("Mod Font", (string?)installedFont.Attribute("typeface"));
            Assert.Equal("italic", (string?)installedFont.Attribute("style"));
            Assert.Equal("Art/2DArt/Fonts/Mods/font-mod/ModFont.ttf", (string?)installedFont.Attribute("value"));

            XElement font = Assert.Single(root.Elements("Font"), e => (string?)e.Attribute("id") == "ModFont");
            Assert.Equal("Mod Font", (string?)font.Attribute("typeface"));
            Assert.Equal("40", (string?)font.Attribute("size"));
            Assert.Equal("true", (string?)font.Attribute("bold"));
            Assert.Equal("true", (string?)font.Attribute("italic"));
            Assert.Single(root.Elements("InstalledFont"), e => (string?)e.Attribute("id") == "FontinRegular");
            Assert.Single(root.Elements("Props"), e => (string?)e.Attribute("id") == "Button");

            MergedCacheBuildResult rebuild = installer.RebuildMergedCache(localExileRoot, stockClient);
            Assert.True(rebuild.Built);
            Assert.Contains(UiFontSettingsPatcher.UiSettingsVirtualPath, rebuild.GeneratedOverlays);
            Assert.Contains("font-mod", rebuild.IncludedMods);
            Assert.Equal(report.MergedCacheDigest, rebuild.Digest);
            Assert.Equal(bytes, File.ReadAllBytes(mergedUiSettingsPath));

            // The host mounts .merged-cache at t=0, so the merged UISettings.xml is served before game UI loads.
            using var bridge = new SimulatedNativeBridge();
            using var host = new ClientHostRuntime(bridge, new ClientHostOptions
            {
                ModsRootDirectory = Path.Combine(localExileRoot, "Client", "Mods"),
                AutoMountMergedCache = true,
                EnableModConfigMenu = false
            });
            Assert.NotNull(host.MergedCacheMount);
            Assert.True(host.MergedCacheMount!.Mounted);
            Assert.Equal(bytes, host.FileOverlayService.ReadAllBytes(UiFontSettingsPatcher.UiSettingsVirtualPath));
        }
        finally
        {
            DeleteTempDir(tempRoot);
        }
    }

    [Fact]
    public void WaypointInstaller_ComposesMultipleFontModsDeterministicallyAndCleansUpOnUninstall()
    {
        string tempRoot = CreateTempDir("font-compose");
        string localExileRoot = Path.Combine(tempRoot, "LocalExile");
        string stockClient = Path.Combine(tempRoot, "stock-client");
        string packageADir = Path.Combine(tempRoot, "mod-font-a");
        string packageBDir = Path.Combine(tempRoot, "mod-font-b");
        try
        {
            WriteStockUiSettings(stockClient);
            WriteModPackage(packageADir, "mod-font-a", """
                "uiFonts": [
                  { "id": "FontA", "typeface": "Font A", "file": "Art/2DArt/Fonts/Mods/mod-font-a/A.ttf" }
                ]
                """);
            WritePayloadFont(packageADir, "Art/2DArt/Fonts/Mods/mod-font-a/A.ttf");
            WriteModPackage(packageBDir, "mod-font-b", """
                "uiFonts": [
                  { "id": "FontB", "typeface": "Font B", "file": "Art/2DArt/Fonts/Mods/mod-font-b/B.ttf" }
                ]
                """);
            WritePayloadFont(packageBDir, "Art/2DArt/Fonts/Mods/mod-font-b/B.ttf");

            var installer = new WaypointModInstaller();
            var options = new InstallOptions
            {
                CurrentSdkVersion = new SemVer(1, 7, 2),
                StockClientDirectory = stockClient
            };

            // Install B before A; deterministic merge must still order A before B by mod id.
            Assert.True(installer.Install(packageBDir, localExileRoot, options).Succeeded);
            Assert.True(installer.Install(packageADir, localExileRoot, options).Succeeded);

            string mergedUiSettingsPath = Path.Combine(
                localExileRoot, "Client", "Mods", ".merged-cache", "Metadata", "UI", "UISettings.xml");
            string text = DecodeMergedUiSettings(mergedUiSettingsPath);
            int indexA = text.IndexOf("id=\"FontA\"", StringComparison.Ordinal);
            int indexB = text.IndexOf("id=\"FontB\"", StringComparison.Ordinal);
            Assert.True(indexA >= 0 && indexB > indexA, text);
            Assert.Contains("value=\"Art/2DArt/Fonts/Mods/mod-font-a/A.ttf\"", text, StringComparison.Ordinal);
            Assert.Contains("value=\"Art/2DArt/Fonts/Mods/mod-font-b/B.ttf\"", text, StringComparison.Ordinal);

            byte[] firstRebuildBytes = File.ReadAllBytes(mergedUiSettingsPath);
            MergedCacheBuildResult rebuild1 = installer.RebuildMergedCache(localExileRoot, stockClient);
            byte[] bytes1 = File.ReadAllBytes(mergedUiSettingsPath);
            MergedCacheBuildResult rebuild2 = installer.RebuildMergedCache(localExileRoot, stockClient);
            byte[] bytes2 = File.ReadAllBytes(mergedUiSettingsPath);
            Assert.True(rebuild1.Built);
            Assert.Equal(rebuild1.Digest, rebuild2.Digest);
            Assert.Equal(bytes1, bytes2);
            Assert.Equal(firstRebuildBytes, bytes1);
            Assert.Contains("mod-font-a", rebuild1.IncludedMods);
            Assert.Contains("mod-font-b", rebuild1.IncludedMods);

            // Removing one font mod rebuilds the merged UISettings.xml with only the remaining mod's entries.
            UninstallResult uninstallB = installer.Uninstall("mod-font-b", localExileRoot, options);
            Assert.True(uninstallB.Succeeded, uninstallB.Message);
            string afterB = DecodeMergedUiSettings(mergedUiSettingsPath);
            Assert.Contains("id=\"FontA\"", afterB, StringComparison.Ordinal);
            Assert.DoesNotContain("id=\"FontB\"", afterB, StringComparison.Ordinal);
            Assert.DoesNotContain("mod-font-b", afterB, StringComparison.Ordinal);

            // Removing the last font mod removes the stale merged UISettings.xml (and empty cache directory).
            UninstallResult uninstallA = installer.Uninstall("mod-font-a", localExileRoot, options);
            Assert.True(uninstallA.Succeeded, uninstallA.Message);
            Assert.False(File.Exists(mergedUiSettingsPath));
            Assert.False(Directory.Exists(Path.Combine(localExileRoot, "Client", "Mods", ".merged-cache")));
        }
        finally
        {
            DeleteTempDir(tempRoot);
        }
    }

    [Fact]
    public void WaypointInstaller_NoFontModsDoesNotCreateMergedUiSettingsXml()
    {
        string tempRoot = CreateTempDir("font-none");
        string localExileRoot = Path.Combine(tempRoot, "LocalExile");
        string stockClient = Path.Combine(tempRoot, "stock-client");
        string packageDir = Path.Combine(tempRoot, "sprite-mod");
        try
        {
            WriteStockUiSettings(stockClient);
            string uiImagesPath = Path.Combine(stockClient, "art", "uiimages1.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(uiImagesPath)!);
            File.WriteAllBytes(uiImagesPath, ModBundlePacker.EncodeClientTextNoBom(
                "\"Art/2DArt/UIImages/Common/Base\" \"Art/Textures/Base.dds\" 1 1 32 32\r\n"));

            WriteModPackage(packageDir, "sprite-mod", """
                "spritePatches": [
                  { "name": "Art/2DArt/UIImages/Mods/sprite-mod/Icon", "texture": "Art/Textures/Mods/sprite-mod/icon.dds", "x1": 1, "y1": 1, "x2": 32, "y2": 32 }
                ]
                """);
            string spriteTextureDir = Path.Combine(packageDir, "client", "Art", "Textures", "Mods", "sprite-mod");
            Directory.CreateDirectory(spriteTextureDir);
            File.WriteAllBytes(Path.Combine(spriteTextureDir, "icon.dds"), [0x44, 0x44, 0x53, 0x20]);
            File.WriteAllBytes(Path.Combine(spriteTextureDir, "icon.dds.header"), [0x00, 0x01, 0x02, 0x03]);

            var installer = new WaypointModInstaller();
            InstallAuditReport report = installer.Install(packageDir, localExileRoot, new InstallOptions
            {
                CurrentSdkVersion = new SemVer(1, 7, 2),
                StockClientDirectory = stockClient
            });
            Assert.True(report.Succeeded, report.FailureReason);

            string cacheDir = Path.Combine(localExileRoot, "Client", "Mods", ".merged-cache");
            Assert.True(File.Exists(Path.Combine(cacheDir, "art", "uiimages1.txt")));
            Assert.False(File.Exists(Path.Combine(cacheDir, "Metadata", "UI", "UISettings.xml")));
        }
        finally
        {
            DeleteTempDir(tempRoot);
        }
    }

    [Fact]
    public void WaypointInstaller_FailsLoudlyWhenUiFontsDeclaredButStockUiSettingsIsUnavailable()
    {
        string tempRoot = CreateTempDir("font-no-stock");
        string localExileRoot = Path.Combine(tempRoot, "LocalExile");
        string emptyStockDir = Path.Combine(tempRoot, "empty-stock");
        string packageDir = Path.Combine(tempRoot, "font-mod");
        try
        {
            Directory.CreateDirectory(emptyStockDir);
            WriteModPackage(packageDir, "font-mod", """
                "uiFonts": [
                  { "id": "ModFont", "typeface": "Mod Font", "file": "Art/2DArt/Fonts/Mods/font-mod/ModFont.ttf" }
                ]
                """);
            WritePayloadFont(packageDir, "Art/2DArt/Fonts/Mods/font-mod/ModFont.ttf");

            var installer = new WaypointModInstaller();
            var report = installer.Install(packageDir, localExileRoot, new InstallOptions
            {
                CurrentSdkVersion = new SemVer(1, 7, 2),
                StockClientDirectory = emptyStockDir
            });
            Assert.False(report.Succeeded);
            Assert.NotNull(report.FailureReason);
            Assert.Contains("UISettings.xml", report.FailureReason, StringComparison.Ordinal);
            Assert.False(Directory.Exists(Path.Combine(localExileRoot, "Client", "Mods", "font-mod")));
        }
        finally
        {
            DeleteTempDir(tempRoot);
        }
    }

    [Fact]
    public void UiFontSettingsPatcher_HandlesSelfClosingRootAndRejectsDuplicateIds()
    {
        byte[] selfClosingStock = ModBundlePacker.EncodeClientText(
            "<?xml version=\"1.0\"?>\r\n<Props id=\"PathOfExile\"/>\r\n");
        var entry = new UiFontSettingsEntry(
            "mod-a",
            "ModFont",
            "Mod Font",
            "Art\\2DArt\\Fonts\\Mods\\mod-a\\ModFont.ttf",
            Size: 33,
            Style: "bold",
            Bold: true,
            TypefaceId: "ModFontInstalled");

        UiFontSettingsMergeResult result = UiFontSettingsPatcher.Merge(selfClosingStock, [entry]);
        Assert.Equal(0xFF, result.EncodedBytes[0]);
        Assert.Equal(0xFE, result.EncodedBytes[1]);
        string text = Encoding.Unicode.GetString(result.EncodedBytes, 2, result.EncodedBytes.Length - 2);
        XDocument doc = XDocument.Parse(text);
        Assert.Equal("Props", doc.Root!.Name.LocalName);
        Assert.Contains(doc.Root.Elements("InstalledFont"), e => (string?)e.Attribute("id") == "ModFontInstalled");
        Assert.Contains(doc.Root.Elements("Font"), e => (string?)e.Attribute("id") == "ModFont");
        Assert.Contains("value=\"Art/2DArt/Fonts/Mods/mod-a/ModFont.ttf\"", text, StringComparison.Ordinal);

        Assert.Throws<InvalidOperationException>(() =>
            UiFontSettingsPatcher.Merge(selfClosingStock, [entry, entry with { ModId = "mod-b" }]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartupWaitsForDeploymentAndRediscoversInputs(bool clean)
    {
        string root = CreateTempDir("bridge-lock");
        string client = Path.Combine(root, "Client");
        string mods = WaypointModInstaller.GetClientModsRoot(root);
        string mod = Path.Combine(mods, "font-a");
        string staged = Path.Combine(root, "staged");
        try
        {
            WriteStockUiSettings(client);
            WriteModPackage(mod, "font-a", """
                "uiFonts": [
                  { "id": "CurrentFont", "typeface": "Current Font", "file": "Art/2DArt/Fonts/Mods/font-a/A.ttf", "size": 28 }
                ]
                """);
            WritePayloadFont(mod, "Art/2DArt/Fonts/Mods/font-a/A.ttf");
            var built = LeceCacheBridge.EnsureMergedCacheUpToDate(client);
            Assert.NotNull(built);
            Assert.True(built.Rebuilt, built.Error);
            Assert.NotNull(built.ContentRowMapDigest);
            Directory.Move(mod, staged);
            if (!clean)
            {
                WriteModPackage(mod, "font-a", """
                    "uiFonts": [
                      { "id": "OldFont", "typeface": "Old Font", "file": "Art/2DArt/Fonts/Mods/font-a/A.ttf", "size": 24 }
                    ]
                    """);
                WritePayloadFont(mod, "Art/2DArt/Fonts/Mods/font-a/A.ttf");
            }

            Task<LeceCacheBridge.BridgeResponse?> startup;
            using (File.Open(Path.Combine(root, ".lece-deployment.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                startup = Task.Run(() =>
                {
                    started.SetResult();
                    return LeceCacheBridge.EnsureMergedCacheUpToDate(client, mods);
                });
                await started.Task;
                await Task.Delay(250);
                Assert.False(startup.IsCompleted);
                if (!clean) Directory.Delete(mod, recursive: true);
                Directory.Move(staged, mod);
                var ledger = new DeploymentLedger(1, DateTimeOffset.UtcNow, [], built.ContentRowMapDigest);
                File.WriteAllText(WaypointModInstaller.GetLedgerPath(root), System.Text.Json.JsonSerializer.Serialize(ledger));
            }
            Assert.Null(await startup.WaitAsync(TimeSpan.FromSeconds(5)));
            var status = LeceCacheBridge.CheckCache(new() { Action = "check-cache", RootDirectory = root });
            Assert.True(status.IsCurrent);
            Assert.Equal(WaypointModInstaller.ReadLedger(root).MergedCacheDigest, status.ContentRowMapDigest);
            string xml = Path.Combine(mods, ".merged-cache", "Metadata", "UI", "UISettings.xml");
            Assert.Contains("CurrentFont", DecodeMergedUiSettings(xml), StringComparison.Ordinal);
        }
        finally { DeleteTempDir(root); }
    }

    [Fact]
    public void LeceCacheBridge_MergesUiFontsTracksFreshnessAndRejectsMissingStockOrConflicts()
    {
        string tempRoot = CreateTempDir("bridge-fonts");
        string clientDir = Path.Combine(tempRoot, "Client");
        string modsDir = Path.Combine(clientDir, "Mods");
        string modADir = Path.Combine(modsDir, "font-a");
        string modBDir = Path.Combine(modsDir, "font-b");
        try
        {
            WriteStockUiSettings(clientDir);
            WriteModPackage(modADir, "font-a", """
                "uiFonts": [
                  { "id": "BridgeFontA", "typeface": "Bridge Font A", "file": "Art/2DArt/Fonts/Mods/font-a/A.ttf", "size": 28 }
                ]
                """);
            WritePayloadFont(modADir, "Art/2DArt/Fonts/Mods/font-a/A.ttf");

            // First EnsureMergedCacheUpToDate builds .merged-cache/Metadata/UI/UISettings.xml.
            LeceCacheBridge.BridgeResponse? built = LeceCacheBridge.EnsureMergedCacheUpToDate(clientDir, modsDir);
            Assert.NotNull(built);
            Assert.True(built!.Ok, built.Error);
            Assert.True(built.Rebuilt);
            Assert.Contains(UiFontSettingsPatcher.UiSettingsVirtualPath, built.GeneratedOverlays, StringComparer.OrdinalIgnoreCase);

            string mergedXmlPath = Path.Combine(modsDir, ".merged-cache", "Metadata", "UI", "UISettings.xml");
            Assert.True(File.Exists(mergedXmlPath));
            string mergedXml = DecodeMergedUiSettings(mergedXmlPath);
            Assert.Contains("id=\"BridgeFontA\"", mergedXml, StringComparison.Ordinal);

            // Second check sees cache is already current (returns null).
            Assert.Null(LeceCacheBridge.EnsureMergedCacheUpToDate(clientDir, modsDir));

            // Colliding font id from a second mod fails loudly with CNF012.
            WriteModPackage(modBDir, "font-b", """
                "uiFonts": [
                  { "id": "BridgeFontA", "typeface": "Bridge Font B", "file": "Art/2DArt/Fonts/Mods/font-b/B.ttf", "size": 30 }
                ]
                """);
            WritePayloadFont(modBDir, "Art/2DArt/Fonts/Mods/font-b/B.ttf");
            LeceCacheBridge.BridgeResponse conflict = LeceCacheBridge.RebuildCache(new LeceCacheBridge.BridgeRequest
            {
                Action = "rebuild-cache",
                ClientDirectory = clientDir,
                ModsDirectory = modsDir,
            });
            Assert.False(conflict.Ok);
            Assert.Contains(conflict.Conflicts, c => c.Code == "CNF012");

            // Missing stock UISettings.xml fails cleanly without silently dropping fonts.
            Directory.Delete(modBDir, recursive: true);
            File.Delete(Path.Combine(clientDir, "Metadata", "UI", "UISettings.xml"));
            LeceCacheBridge.BridgeResponse missingStock = LeceCacheBridge.RebuildCache(new LeceCacheBridge.BridgeRequest
            {
                Action = "rebuild-cache",
                ClientDirectory = clientDir,
                ModsDirectory = modsDir,
            });
            Assert.False(missingStock.Ok);
            Assert.Contains("UISettings.xml", missingStock.Error ?? string.Empty, StringComparison.Ordinal);
        }
        finally
        {
            DeleteTempDir(tempRoot);
        }
    }

    [Fact]
    public void LeceCacheBridge_UiFontsBaseMergesOntoDeclaredLocalePackUiSettingsAndInvalidatesOnChange()
    {
        string tempRoot = CreateTempDir("locale-uisettings-merge");
        string clientDir = Path.Combine(tempRoot, "Client");
        string modsDir = Path.Combine(clientDir, "Mods");
        try
        {
            WriteStockUiSettings(clientDir);

            // Locale pack declaring Metadata/UI/UISettings.xml via nativeClient.replaces.
            string localeModDir = Path.Combine(modsDir, "locale-zh");
            Directory.CreateDirectory(Path.Combine(localeModDir, "files", "Metadata", "UI"));
            File.WriteAllText(Path.Combine(localeModDir, "mod.json"), """
                {
                  "id": "locale-zh",
                  "name": "Locale ZH",
                  "version": "1.0.0",
                  "compatibleClientVersions": ["0.5.2-beta"],
                  "kind": "feature",
                  "nativeClient": {
                    "required": true,
                    "sdkVersionRange": ">=1.0.0 <2.0.0",
                    "supportedBuilds": ["3.29.3d"],
                    "payloadDir": "client",
                    "replaces": ["Metadata/UI/UISettings.xml"]
                  }
                }
                """, new UTF8Encoding(false));

            string localeUiSettingsPath = Path.Combine(localeModDir, "files", "Metadata", "UI", "UISettings.xml");
            const string LocaleUiSettingsV1 = """
                <?xml version="1.0"?>
                <Props id="PathOfExile">
                  <InstalledFont id="LocaleCjk" typeface="NotoSansSC" value="Art/2DArt/Fonts/NotoSansSC.ttf"/>
                  <Font id="Normal" typeface="NotoSansSC" size="34"/>
                </Props>
                """;
            File.WriteAllBytes(localeUiSettingsPath, ModBundlePacker.EncodeClientText(LocaleUiSettingsV1));

            // Second mod declaring nativeClient.uiFonts.
            string fontModDir = Path.Combine(modsDir, "font-mod");
            WriteModPackage(fontModDir, "font-mod", """
                "uiFonts": [
                  {
                    "id": "CustomUiFont",
                    "typeface": "Custom Face",
                    "file": "Art/2DArt/Fonts/Mods/font-mod/Custom.ttf"
                  }
                ]
                """);
            WritePayloadFont(fontModDir, "Art/2DArt/Fonts/Mods/font-mod/Custom.ttf");

            LeceCacheBridge.BridgeResponse rebuilt = LeceCacheBridge.RebuildCache(new LeceCacheBridge.BridgeRequest
            {
                Action = "rebuild-cache",
                ClientDirectory = clientDir,
                ModsDirectory = modsDir,
            });
            Assert.True(rebuilt.Ok, rebuilt.Error);
            Assert.True(rebuilt.Rebuilt);

            string mergedPath = Path.Combine(modsDir, ".merged-cache", "Metadata", "UI", "UISettings.xml");
            string mergedText = DecodeMergedUiSettings(mergedPath);
            // Preserves locale pack's base entries AND appends font-mod's uiFonts entries.
            Assert.Contains("id=\"LocaleCjk\"", mergedText, StringComparison.Ordinal);
            Assert.Contains("typeface=\"NotoSansSC\"", mergedText, StringComparison.Ordinal);
            Assert.Contains("id=\"CustomUiFont\"", mergedText, StringComparison.Ordinal);
            Assert.DoesNotContain("id=\"FontinRegular\"", mergedText, StringComparison.Ordinal);

            LeceCacheBridge.BridgeResponse current = LeceCacheBridge.CheckCache(new LeceCacheBridge.BridgeRequest
            {
                Action = "check-cache",
                ClientDirectory = clientDir,
                ModsDirectory = modsDir,
            });
            Assert.True(current.Ok);
            Assert.True(current.IsCurrent);

            // Editing the locale pack's UISettings.xml invalidates .merge-fingerprint.json.
            string localeUiSettingsV2 = LocaleUiSettingsV1.Replace(
                "size=\"34\"", "size=\"36\"", StringComparison.Ordinal);
            File.WriteAllBytes(localeUiSettingsPath, ModBundlePacker.EncodeClientText(localeUiSettingsV2));

            LeceCacheBridge.BridgeResponse stale = LeceCacheBridge.CheckCache(new LeceCacheBridge.BridgeRequest
            {
                Action = "check-cache",
                ClientDirectory = clientDir,
                ModsDirectory = modsDir,
            });
            Assert.True(stale.Ok);
            Assert.False(stale.IsCurrent);
        }
        finally
        {
            DeleteTempDir(tempRoot);
        }
    }

    [Fact]
    public void UiFontSettingsPatcher_TrailingCommentContainingClosingRootTag_InsertsIntoLiveRoot()
    {
        const string StockWithTrailingComment = """
<?xml version="1.0"?>
<Props id="PathOfExile">
	<InstalledFont id="LocaleCjk" typeface="NotoSansSC" value="Art/2DArt/Fonts/NotoSansSC.ttf"/>
</Props>
<!-- </Props> -->
""";
        var entry = new UiFontSettingsEntry(
            "font-mod",
            "CustomUiFont",
            "Custom UI Font",
            "Art/2DArt/Fonts/Mods/font-mod/Custom.ttf",
            Size: 28);

        UiFontSettingsMergeResult result = UiFontSettingsPatcher.Merge(
            ModBundlePacker.EncodeClientText(StockWithTrailingComment),
            [entry]);

        string xml = Encoding.Unicode.GetString(result.EncodedBytes, 2, result.EncodedBytes.Length - 2);
        XDocument doc = XDocument.Parse(xml);
        Assert.NotNull(doc.Root);
        Assert.Contains(doc.Root.Elements("InstalledFont"), e => (string?)e.Attribute("id") == "CustomUiFont");
        Assert.Contains(doc.Root.Elements("Font"), e => (string?)e.Attribute("id") == "CustomUiFont");
    }

    [Fact]
    public void LeceCacheBridge_PreferredPrimaryLocaleAndEnvVar_ForwardInvalidateAndRejectInvalid()
    {
        string tempRoot = CreateTempDir("primary-locale-bridge");
        string? priorLang = Environment.GetEnvironmentVariable("LECE_LANGUAGE");
        try
        {
            Environment.SetEnvironmentVariable("LECE_LANGUAGE", null);
            string clientDir = Path.Combine(tempRoot, "client");
            string modsDir = Path.Combine(tempRoot, "mods");
            Dat64TableSchema schema = Dat64SchemaRegistry.LoadDefault329().GetRequiredTable("BaseItemTypes");
            int idOff = schema.PrimaryIdColumn!.Offset;
            int nameOff = schema.TryResolveColumn("Name", out Dat64ColumnSchema? nc) && nc is not null ? nc.Offset : -1;
            int hashOff = schema.Hash32Column!.Offset;
            Assert.True(nameOff >= 0);

            using var variable = new MemoryStream();
            variable.Write([0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB]);
            byte[] fixedData = new byte[schema.RowStride];
            ulong idPtr = (ulong)variable.Position;
            variable.Write(Encoding.Unicode.GetBytes(DatLocaleMap.ChaosOrbStockId));
            variable.Write([0, 0, 0, 0]);
            ulong namePtr = (ulong)variable.Position;
            variable.Write(Encoding.Unicode.GetBytes("Chaos Orb"));
            variable.Write([0, 0, 0, 0]);
            BinaryPrimitives.WriteUInt64LittleEndian(fixedData.AsSpan(idOff), idPtr);
            BinaryPrimitives.WriteUInt64LittleEndian(fixedData.AsSpan(nameOff), namePtr);
            BinaryPrimitives.WriteUInt32LittleEndian(
                fixedData.AsSpan(hashOff), PoeHashing.Hash32Seed0(DatLocaleMap.ChaosOrbStockId));
            byte[] stockBit = new Dat64Table(1, schema.RowStride, fixedData, variable.ToArray()).Serialize();

            string stockDataDir = Path.Combine(clientDir, "Data");
            Directory.CreateDirectory(stockDataDir);
            File.WriteAllBytes(Path.Combine(stockDataDir, "BaseItemTypes.datc64"), stockBit);

            string modDir = Path.Combine(modsDir, "loc-mod");
            Directory.CreateDirectory(Path.Combine(modDir, "files"));
            File.WriteAllText(Path.Combine(modDir, "mod.json"), """
            {
              "id": "loc-mod",
              "name": "loc-mod",
              "version": "1.0.0",
              "compatibleClientVersions": ["0.5.2-beta"],
              "kind": "feature",
              "assembly": "loc-mod.dll",
              "nativeClient": {
                "required": true,
                "sdkVersionRange": ">=1.0.0 <2.0.0",
                "supportedBuilds": ["3.29.3d"],
                "payloadDir": "files",
                "datPatches": ["patch.datpatch.json"]
              }
            }
            """, new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(modDir, "files", "patch.datpatch.json"), """
            {
              "schemaVersion": 1,
              "modId": "loc-mod",
              "tables": {
                "BaseItemTypes": {
                  "modify": [
                    {
                      "rowIndex": 0,
                      "localizedFields": {
                        "zh-CN": { "Name": "混沌石改" },
                        "ja": { "Name": "カオス改" }
                      }
                    }
                  ]
                }
              }
            }
            """, new UTF8Encoding(false));

            // 1. Explicit invalid PreferredPrimaryLocale must fail cleanly (not fall back to English).
            LeceCacheBridge.BridgeResponse invalidRebuild = LeceCacheBridge.RebuildCache(
                new LeceCacheBridge.BridgeRequest
                {
                    Action = "rebuild-cache",
                    ClientDirectory = clientDir,
                    ModsDirectory = modsDir,
                    PreferredPrimaryLocale = "Klingon",
                });
            Assert.False(invalidRebuild.Ok);
            Assert.Contains("PreferredPrimaryLocale", invalidRebuild.Error ?? string.Empty, StringComparison.Ordinal);

            LeceCacheBridge.BridgeResponse invalidCheck = LeceCacheBridge.CheckCache(
                new LeceCacheBridge.BridgeRequest
                {
                    Action = "check-cache",
                    ClientDirectory = clientDir,
                    ModsDirectory = modsDir,
                    PreferredPrimaryLocale = "Klingon",
                });
            Assert.False(invalidCheck.Ok);
            Assert.Contains("PreferredPrimaryLocale", invalidCheck.Error ?? string.Empty, StringComparison.Ordinal);

            // 2. LECE_LANGUAGE forwards Simplified Chinese into primary BaseItemTypes.datc64.
            Environment.SetEnvironmentVariable("LECE_LANGUAGE", "zh-CN");
            LeceCacheBridge.BridgeResponse zhRebuild = LeceCacheBridge.RebuildCache(new LeceCacheBridge.BridgeRequest
            {
                Action = "rebuild-cache",
                ClientDirectory = clientDir,
                ModsDirectory = modsDir,
            });
            Assert.True(zhRebuild.Ok, zhRebuild.Error);
            string mergedBitPath = Path.Combine(modsDir, ".merged-cache", "Data", "BaseItemTypes.datc64");
            Assert.Equal("混沌石改", Dat64Table.Parse(File.ReadAllBytes(mergedBitPath)).ReadString(0, nameOff));

            // 3. Changing locale invalidates .merge-fingerprint.json (primary-locale:<canonical>).
            LeceCacheBridge.BridgeResponse zhCurrent = LeceCacheBridge.CheckCache(new LeceCacheBridge.BridgeRequest
            {
                Action = "check-cache",
                ClientDirectory = clientDir,
                ModsDirectory = modsDir,
            });
            Assert.True(zhCurrent.Ok && zhCurrent.IsCurrent);

            LeceCacheBridge.BridgeResponse jaStale = LeceCacheBridge.CheckCache(new LeceCacheBridge.BridgeRequest
            {
                Action = "check-cache",
                ClientDirectory = clientDir,
                ModsDirectory = modsDir,
                PreferredPrimaryLocale = "ja",
            });
            Assert.True(jaStale.Ok);
            Assert.False(jaStale.IsCurrent);

            // 4. Explicit PreferredPrimaryLocale="ja" overrides LECE_LANGUAGE and emits Japanese primary table.
            LeceCacheBridge.BridgeResponse jaRebuild = LeceCacheBridge.RebuildCache(new LeceCacheBridge.BridgeRequest
            {
                Action = "rebuild-cache",
                ClientDirectory = clientDir,
                ModsDirectory = modsDir,
                PreferredPrimaryLocale = "ja",
            });
            Assert.True(jaRebuild.Ok, jaRebuild.Error);
            Assert.Equal("カオス改", Dat64Table.Parse(File.ReadAllBytes(mergedBitPath)).ReadString(0, nameOff));
        }
        finally
        {
            Environment.SetEnvironmentVariable("LECE_LANGUAGE", priorLang);
            DeleteTempDir(tempRoot);
        }
    }

    [Fact]
    public void WaypointInstaller_UiSettingsOverride_RejectsClientDirTraversal()
    {
        string tempRoot = CreateTempDir("uisettings-traversal");
        string localExileRoot = Path.Combine(tempRoot, "LocalExile");
        string stockClient = Path.Combine(tempRoot, "stock-client");
        string fontPkgDir = Path.Combine(tempRoot, "font-pkg");
        string localePkgDir = Path.Combine(tempRoot, "locale-pkg");
        try
        {
            WriteStockUiSettings(stockClient);
            WriteModPackage(fontPkgDir, "mod-font", """
                "uiFonts": [
                  { "id": "FontA", "typeface": "Font A", "file": "Art/2DArt/Fonts/Mods/mod-font/A.ttf", "size": 32 }
                ]
                """);
            WritePayloadFont(fontPkgDir, "Art/2DArt/Fonts/Mods/mod-font/A.ttf");

            WriteModPackage(localePkgDir, "mod-locale", """
                "replaces": ["Metadata/UI/UISettings.xml"]
                """);
            string localeUiDir = Path.Combine(localePkgDir, "client", "Metadata", "UI");
            Directory.CreateDirectory(localeUiDir);
            File.WriteAllBytes(
                Path.Combine(localeUiDir, "UISettings.xml"),
                ModBundlePacker.EncodeClientText("<Props id=\"PathOfExile\"/>"));

            var installer = new WaypointModInstaller();
            var options = new InstallOptions
            {
                CurrentSdkVersion = new SemVer(1, 7, 2),
                StockClientDirectory = stockClient,
            };
            Assert.True(installer.Install(fontPkgDir, localExileRoot, options).Succeeded);
            Assert.True(installer.Install(localePkgDir, localExileRoot, options).Succeeded);

            // Plant an outside UISettings.xml and tamper the ledger's clientDir to escape Client/Mods/.
            string outsideUiDir = Path.Combine(localExileRoot, "outside-mod", "files", "Metadata", "UI");
            Directory.CreateDirectory(outsideUiDir);
            File.WriteAllBytes(
                Path.Combine(outsideUiDir, "UISettings.xml"),
                ModBundlePacker.EncodeClientText("<Props id=\"PathOfExile\"/>"));

            string ledgerPath = WaypointModInstaller.GetLedgerPath(localExileRoot);
            string ledgerJson = File.ReadAllText(ledgerPath)
                .Replace("Client/Mods/mod-locale", "Client/Mods/../../outside-mod", StringComparison.Ordinal);
            Assert.Contains("Client/Mods/../../outside-mod", ledgerJson, StringComparison.Ordinal);
            File.WriteAllText(ledgerPath, ledgerJson, new UTF8Encoding(false));

            InvalidDataException ex = Assert.Throws<InvalidDataException>(() =>
                installer.RebuildMergedCache(localExileRoot, stockClient));
            Assert.Contains("escapes", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            DeleteTempDir(tempRoot);
        }
    }

    [Fact]
    public void UiSettingsOverride_RejectsOversizedAndReparsePointInBridgeAndInstaller()
    {
        string tempRoot = CreateTempDir("uisettings-bounds-symlink");
        string clientDir = Path.Combine(tempRoot, "Client");
        string modsDir = Path.Combine(clientDir, "Mods");
        string outsideTarget = Path.Combine(tempRoot, "outside-ui");
        try
        {
            WriteStockUiSettings(clientDir);
            Directory.CreateDirectory(outsideTarget);
            File.WriteAllBytes(
                Path.Combine(outsideTarget, "UISettings.xml"),
                ModBundlePacker.EncodeClientText("<Props id=\"PathOfExile\"/>"));

            string fontModDir = Path.Combine(modsDir, "font-mod");
            WriteModPackage(fontModDir, "font-mod", """
                "uiFonts": [
                  { "id": "CustomUiFont", "typeface": "Custom Face", "file": "Art/2DArt/Fonts/Mods/font-mod/Custom.ttf" }
                ]
                """);
            WritePayloadFont(fontModDir, "Art/2DArt/Fonts/Mods/font-mod/Custom.ttf");

            string localeModDir = Path.Combine(modsDir, "locale-mod");
            Directory.CreateDirectory(Path.Combine(localeModDir, "files", "Metadata", "UI"));
            File.WriteAllText(Path.Combine(localeModDir, "mod.json"), """
                {
                  "id": "locale-mod",
                  "name": "Locale Mod",
                  "version": "1.0.0",
                  "compatibleClientVersions": ["0.5.2-beta"],
                  "kind": "feature",
                  "nativeClient": {
                    "required": true,
                    "sdkVersionRange": ">=1.0.0 <2.0.0",
                    "supportedBuilds": ["3.29.3d"],
                    "payloadDir": "client",
                    "replaces": ["Metadata/UI/UISettings.xml"]
                  }
                }
                """, new UTF8Encoding(false));

            // 1. Oversized UISettings.xml (> 4 MiB) is rejected via bounded stream read.
            string localeUiPath = Path.Combine(localeModDir, "files", "Metadata", "UI", "UISettings.xml");
            File.WriteAllBytes(localeUiPath, new byte[(4 * 1024 * 1024) + 1]);

            LeceCacheBridge.BridgeResponse oversized = LeceCacheBridge.RebuildCache(new LeceCacheBridge.BridgeRequest
            {
                Action = "rebuild-cache",
                ClientDirectory = clientDir,
                ModsDirectory = modsDir,
            });
            Assert.False(oversized.Ok);
            Assert.Contains("exceeds maximum size", oversized.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            // 2. Reparse point (Windows directory junction / symlink) for Metadata/UI must fail, not fall back to stock.
            Directory.Delete(Path.Combine(localeModDir, "files", "Metadata", "UI"), recursive: true);
            string linkUiDir = Path.Combine(localeModDir, "files", "Metadata", "UI");
            bool createdLink = TryCreateDirectoryLink(linkUiDir, outsideTarget);
            if (createdLink)
            {
                LeceCacheBridge.BridgeResponse symlinkBridge = LeceCacheBridge.RebuildCache(
                    new LeceCacheBridge.BridgeRequest
                    {
                        Action = "rebuild-cache",
                        ClientDirectory = clientDir,
                        ModsDirectory = modsDir,
                    });
                Assert.False(symlinkBridge.Ok);
                Assert.Contains("reparse", symlinkBridge.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            string linkUiDir = Path.Combine(modsDir, "locale-mod", "files", "Metadata", "UI");
            if (Directory.Exists(linkUiDir))
            {
                try { Directory.Delete(linkUiDir, recursive: false); } catch { }
            }
            DeleteTempDir(tempRoot);
        }
    }

    [Fact]
    public void LeceCacheBridge_ConflictingUiSettingsReplacesWithUiFonts_EmitsCnf002()
    {
        string tempRoot = CreateTempDir("bridge-uisettings-cnf002");
        string clientDir = Path.Combine(tempRoot, "Client");
        string modsDir = Path.Combine(clientDir, "Mods");
        try
        {
            WriteStockUiSettings(clientDir);

            foreach ((string modId, string typeface) in new[] { ("locale-a", "NotoSansA"), ("locale-b", "NotoSansB") })
            {
                string localeDir = Path.Combine(modsDir, modId);
                Directory.CreateDirectory(Path.Combine(localeDir, "files", "Metadata", "UI"));
                File.WriteAllText(Path.Combine(localeDir, "mod.json"), $$"""
                    {
                      "id": "{{modId}}",
                      "name": "{{modId}}",
                      "version": "1.0.0",
                      "compatibleClientVersions": ["0.5.2-beta"],
                      "kind": "feature",
                      "nativeClient": {
                        "required": true,
                        "sdkVersionRange": ">=1.0.0 <2.0.0",
                        "supportedBuilds": ["3.29.3d"],
                        "payloadDir": "client",
                        "replaces": ["Metadata/UI/UISettings.xml"]
                      }
                    }
                    """, new UTF8Encoding(false));
                File.WriteAllBytes(
                    Path.Combine(localeDir, "files", "Metadata", "UI", "UISettings.xml"),
                    ModBundlePacker.EncodeClientText($$"""
                        <?xml version="1.0"?>
                        <Props id="PathOfExile">
                          <InstalledFont id="{{typeface}}" typeface="{{typeface}}" value="Art/2DArt/Fonts/{{typeface}}.ttf"/>
                        </Props>
                        """));
            }

            string fontModDir = Path.Combine(modsDir, "font-mod");
            WriteModPackage(fontModDir, "font-mod", """
                "uiFonts": [
                  { "id": "CustomUiFont", "typeface": "Custom Face", "file": "Art/2DArt/Fonts/Mods/font-mod/Custom.ttf" }
                ]
                """);
            WritePayloadFont(fontModDir, "Art/2DArt/Fonts/Mods/font-mod/Custom.ttf");

            LeceCacheBridge.BridgeResponse rebuilt = LeceCacheBridge.RebuildCache(new LeceCacheBridge.BridgeRequest
            {
                Action = "rebuild-cache",
                ClientDirectory = clientDir,
                ModsDirectory = modsDir,
            });
            Assert.False(rebuilt.Ok);
            Assert.Contains(rebuilt.Conflicts, c =>
                c.Code == "CNF002" &&
                c.Resource.Equals(UiFontSettingsPatcher.UiSettingsVirtualPath, StringComparison.OrdinalIgnoreCase));

            LeceCacheBridge.BridgeResponse? startup = LeceCacheBridge.EnsureMergedCacheUpToDate(clientDir, modsDir);
            Assert.NotNull(startup);
            Assert.False(startup!.Ok);
            Assert.Contains(startup.Conflicts, c =>
                c.Code == "CNF002" &&
                c.Resource.Equals(UiFontSettingsPatcher.UiSettingsVirtualPath, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            DeleteTempDir(tempRoot);
        }
    }

    [Fact]
    public void WaypointInstaller_UiFontsWithInstalledLocaleUiSettingsOverride_SucceedsWithoutStockDirectory()
    {
        string tempRoot = CreateTempDir("installer-locale-no-stock");
        string localExileRoot = Path.Combine(tempRoot, "LocalExile");
        string localePkgDir = Path.Combine(tempRoot, "locale-zh");
        string fontPkgDir = Path.Combine(tempRoot, "font-mod");
        try
        {
            WriteModPackage(localePkgDir, "locale-zh", """
                "replaces": ["Metadata/UI/UISettings.xml"]
                """);
            string localeUiDir = Path.Combine(localePkgDir, "client", "Metadata", "UI");
            Directory.CreateDirectory(localeUiDir);
            File.WriteAllBytes(
                Path.Combine(localeUiDir, "UISettings.xml"),
                ModBundlePacker.EncodeClientText("""
                    <?xml version="1.0"?>
                    <Props id="PathOfExile">
                      <InstalledFont id="LocaleCjk" typeface="NotoSansSC" value="Art/2DArt/Fonts/NotoSansSC.ttf"/>
                      <Font id="Normal" typeface="NotoSansSC" size="34"/>
                    </Props>
                    """));

            WriteModPackage(fontPkgDir, "font-mod", """
                "uiFonts": [
                  { "id": "CustomUiFont", "typeface": "Custom Face", "file": "Art/2DArt/Fonts/Mods/font-mod/Custom.ttf" }
                ]
                """);
            WritePayloadFont(fontPkgDir, "Art/2DArt/Fonts/Mods/font-mod/Custom.ttf");

            var installer = new WaypointModInstaller();
            var optionsWithoutStock = new InstallOptions
            {
                CurrentSdkVersion = new SemVer(1, 7, 2),
                StockClientDirectory = null,
            };

            // Installing uiFonts alone without stock or a locale override must still fail loudly.
            InstallAuditReport fontOnly = installer.Install(fontPkgDir, localExileRoot, optionsWithoutStock);
            Assert.False(fontOnly.Succeeded);
            Assert.Contains("UISettings.xml", fontOnly.FailureReason ?? string.Empty, StringComparison.Ordinal);

            // Installing the locale pack first allows uiFonts to compose onto its UISettings.xml without stockDir.
            InstallAuditReport localeReport = installer.Install(localePkgDir, localExileRoot, optionsWithoutStock);
            Assert.True(localeReport.Succeeded, localeReport.FailureReason);

            InstallAuditReport fontReport = installer.Install(fontPkgDir, localExileRoot, optionsWithoutStock);
            Assert.True(fontReport.Succeeded, fontReport.FailureReason);

            string mergedPath = Path.Combine(
                localExileRoot, "Client", "Mods", ".merged-cache", "Metadata", "UI", "UISettings.xml");
            Assert.True(File.Exists(mergedPath));
            string mergedText = DecodeMergedUiSettings(mergedPath);
            Assert.Contains("id=\"LocaleCjk\"", mergedText, StringComparison.Ordinal);
            Assert.Contains("typeface=\"NotoSansSC\"", mergedText, StringComparison.Ordinal);
            Assert.Contains("id=\"CustomUiFont\"", mergedText, StringComparison.Ordinal);
        }
        finally
        {
            DeleteTempDir(tempRoot);
        }
    }

    [Fact]
    public void WaypointInstaller_UiFontsWithDatPatchesAndNoStockOrOverride_FailsLoudly()
    {
        string tempRoot = CreateTempDir("installer-uifonts-datpatches-no-stock");
        string localExileRoot = Path.Combine(tempRoot, "LocalExile");
        string modPkgDir = Path.Combine(tempRoot, "font-and-dat-mod");
        try
        {
            WriteModPackage(modPkgDir, "font-and-dat-mod", """
                "datPatches": ["patch.datpatch.json"],
                "uiFonts": [
                  { "id": "CustomUiFont", "typeface": "Custom Face", "file": "Art/2DArt/Fonts/Mods/font-and-dat-mod/Custom.ttf" }
                ]
                """);
            File.WriteAllText(Path.Combine(modPkgDir, "client", "patch.datpatch.json"), """
            {
              "schemaVersion": 1,
              "modId": "font-and-dat-mod",
              "tables": {
                "BaseItemTypes": {
                  "modify": [
                    {
                      "rowIndex": 0,
                      "fields": { "Name": "Patched Orb" }
                    }
                  ]
                }
              }
            }
            """, new UTF8Encoding(false));
            WritePayloadFont(modPkgDir, "Art/2DArt/Fonts/Mods/font-and-dat-mod/Custom.ttf");

            var installer = new WaypointModInstaller();
            var optionsWithoutStock = new InstallOptions
            {
                CurrentSdkVersion = new SemVer(1, 7, 2),
                StockClientDirectory = null,
            };

            InstallAuditReport report = installer.Install(modPkgDir, localExileRoot, optionsWithoutStock);
            Assert.False(report.Succeeded);
            Assert.Contains("Metadata/UI/UISettings.xml", report.FailureReason ?? string.Empty, StringComparison.Ordinal);
        }
        finally
        {
            DeleteTempDir(tempRoot);
        }
    }

    private static bool TryCreateDirectoryLink(string linkPath, string targetPath)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                });
                proc?.WaitForExit(5000);
                return proc?.ExitCode == 0;
            }

            Directory.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void WriteModPackage(string packageDir, string modId, string nativeClientBody)
    {
        Directory.CreateDirectory(Path.Combine(packageDir, "client"));
        string extra = string.IsNullOrWhiteSpace(nativeClientBody) ? string.Empty : ",\n    " + nativeClientBody.Trim();
        string json = $$"""
        {
          "id": "{{modId}}",
          "name": "{{modId}}",
          "version": "1.0.0",
          "compatibleClientVersions": ["0.5.2-beta"],
          "kind": "feature",
          "assembly": "{{modId}}.dll",
          "nativeClient": {
            "required": true,
            "sdkVersionRange": ">=1.0.0 <2.0.0",
            "supportedBuilds": ["3.29.3d"],
            "payloadDir": "client"{{extra}}
          }
        }
        """;
        File.WriteAllText(Path.Combine(packageDir, "mod.json"), json, new UTF8Encoding(false));
    }

    private static void WritePayloadFont(string packageDir, string relativePath, byte[]? bytes = null)
    {
        string fullPath = Path.Combine(packageDir, "client", Path.Combine(relativePath.Replace('\\', '/').Split('/')));
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllBytes(fullPath, bytes ?? [0x00, 0x01, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00]);
    }

    private static void WriteStockUiSettings(string stockClientDir)
    {
        string path = Path.Combine(stockClientDir, "Metadata", "UI", "UISettings.xml");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, ModBundlePacker.EncodeClientText(SampleUiSettings));
    }

    private static string DecodeMergedUiSettings(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        Assert.Equal(0xFF, bytes[0]);
        Assert.Equal(0xFE, bytes[1]);
        return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
    }

    private static string CreateTempDir(string suffix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"waypoint-fonts-{suffix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void DeleteTempDir(string dir)
    {
        if (Directory.Exists(dir))
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
