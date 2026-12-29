using System.Globalization;
using System.Text;
using System.Text.Json;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Text;
using LocalExile.Client.Waypoint;
using Xunit;

namespace LocalExile.Client.Waypoint.Tests;

[Collection("LeceCacheBridgeSerial")]
public sealed class Lece160WaypointTests
{
    [Fact]
    public void WaypointModInstaller_UpgradePreservesUserSettingsJsonAndUserOverridesEvenWhenV2ShipsDefaults()
    {
        string tempRoot = CreateTempDir("settings-upgrade");
        string localExileRoot = Path.Combine(tempRoot, "LocalExile");
        string v1Dir = Path.Combine(tempRoot, "pkg-v1");
        string v2Dir = Path.Combine(tempRoot, "pkg-v2");
        try
        {
            Directory.CreateDirectory(v1Dir);
            Directory.CreateDirectory(v2Dir);

            WriteSimpleServerMod(v1Dir, "settings-mod", "1.0.0", """
            {
              "enabled": true,
              "alertThreshold": 10,
              "label": "Default V1"
            }
            """);

            WriteSimpleServerMod(v2Dir, "settings-mod", "2.0.0", """
            {
              "enabled": true,
              "alertThreshold": 10,
              "label": "Default V2",
              "newV2Feature": true
            }
            """);

            var installer = new WaypointModInstaller();
            var r1 = installer.Install(v1Dir, localExileRoot);
            Assert.True(r1.Succeeded, r1.FailureReason);

            // Simulate player customizing settings.json AND adding a separate settings.user.json override
            string installedSettingsPath = Path.Combine(localExileRoot, "Mods", "Binaries", "settings-mod", "settings.json");
            string installedUserOverridesPath = Path.Combine(localExileRoot, "Mods", "Binaries", "settings-mod", "settings.user.json");
            File.WriteAllText(installedSettingsPath, """
            {
              "enabled": false,
              "alertThreshold": 77,
              "label": "My Custom Label"
            }
            """);
            File.WriteAllText(installedUserOverridesPath, """{ "customOverride": 999 }""");

            // Upgrade to v2 which ships its OWN settings.json with default values + a brand-new setting!
            var r2 = installer.Install(v2Dir, localExileRoot);
            Assert.True(r2.Succeeded, r2.FailureReason);
            Assert.True(r2.IsUpgrade);
            Assert.Equal("1.0.0", r2.PreviousVersion);

            // CRITICAL REGRESSION ASSERTION: user customizations MUST survive upgrade, while v2's new key is added!
            using JsonDocument mergedDoc = JsonDocument.Parse(File.ReadAllText(installedSettingsPath));
            Assert.False(mergedDoc.RootElement.GetProperty("enabled").GetBoolean());
            Assert.Equal(77, mergedDoc.RootElement.GetProperty("alertThreshold").GetInt32());
            Assert.Equal("My Custom Label", mergedDoc.RootElement.GetProperty("label").GetString());
            Assert.True(mergedDoc.RootElement.GetProperty("newV2Feature").GetBoolean());

            // Pristine incoming defaults saved separately in settings.defaults.json
            string defaultsPath = Path.Combine(localExileRoot, "Mods", "Binaries", "settings-mod", "settings.defaults.json");
            Assert.True(File.Exists(defaultsPath));
            using JsonDocument defaultsDoc = JsonDocument.Parse(File.ReadAllText(defaultsPath));
            Assert.Equal("Default V2", defaultsDoc.RootElement.GetProperty("label").GetString());

            // Separate settings.user.json override preserved untouched
            Assert.True(File.Exists(installedUserOverridesPath));
            Assert.Contains("999", File.ReadAllText(installedUserOverridesPath), StringComparison.Ordinal);
        }
        finally
        {
            DeleteTempDir(tempRoot);
        }
    }

    [Fact]
    public void UiLayoutLinter_FlagsQuotedIdAsFatalError_AndValidatesConstColorAndStrictEncoding()
    {
        const string badUi = """
        // Bad UI test
        <DEFINITIONS>
        const $w = 400;
        const $w = 500;
        begin Frame
            id = "quoted_root";
            size = $w, $undeclared_h;
            background_colour = rgb( 300, 0, 0 );
            foreground_colour = argb( 255, 10, 20 );
            outline_colour = #FF00AA;
            begin Label
                id = 'single_quoted';
                text = "Price: $50";
                foreground_colour = Colours.White;
            end
        end
        """;

        var diags = UiLayoutLinter.Lint(badUi, "bad.ui");
        Assert.Contains(diags, d => d.Severity == DiagnosticSeverity.Error && d.Code == "UI018" && d.Message.Contains("quoted_root", StringComparison.Ordinal));
        Assert.Contains(diags, d => d.Severity == DiagnosticSeverity.Error && d.Code == "UI018" && d.Message.Contains("single_quoted", StringComparison.Ordinal));
        Assert.Contains(diags, d => d.Severity == DiagnosticSeverity.Error && d.Code == "UI022"); // duplicate const $w
        Assert.Contains(diags, d => d.Severity == DiagnosticSeverity.Error && d.Code == "UI021" && d.Message.Contains("$undeclared_h", StringComparison.Ordinal));
        Assert.DoesNotContain(diags, d => d.Code == "UI021" && d.Message.Contains("$50", StringComparison.Ordinal)); // inside quotes ignored
        Assert.True(diags.Count(d => d.Severity == DiagnosticSeverity.Error && d.Code == "UI023") >= 3); // rgb >255, argb 3 args, #hex

        // Strict BOM/CRLF validation via LintBytes
        const string goodUi = "// Valid\r\n<DEFINITIONS>\r\nconst $c = 200;\r\nbegin Frame\r\n\tid = ok_frame;\r\n\tforeground_colour = rgb( $c, 180, 140 );\r\nend\r\n";

        byte[] goodUtf16BomCrlf = ModBundlePacker.EncodeClientText(goodUi);
        Assert.Empty(UiLayoutLinter.LintBytes(goodUtf16BomCrlf, "good.ui", requireStrictPoeEncoding: true));

        // Leading underscore / digit IDs fail PoE 3.29's Coco/R .ui scanner (UI024)
        const string leadingUnderscoreUi = "// Bad id\n<DEFINITIONS>\nbegin Frame\n  id = __bad_root;\n  begin Label\n    id = 0_digit;\n  end\nend\n";
        var idDiags = UiLayoutLinter.Lint(leadingUnderscoreUi, "bad_id.ui");
        Assert.Contains(idDiags, d => d.Severity == DiagnosticSeverity.Error && d.Code == "UI024" && d.Message.Contains("__bad_root", StringComparison.Ordinal));
        Assert.Contains(idDiags, d => d.Severity == DiagnosticSeverity.Error && d.Code == "UI024" && d.Message.Contains("0_digit", StringComparison.Ordinal));

        // UTF-8 with bare LF fails strict mode (ENC002 + ENC003)
        byte[] utf8Lf = Encoding.UTF8.GetBytes(goodUi.Replace("\r\n", "\n", StringComparison.Ordinal));
        var strictUtf8Diags = UiLayoutLinter.LintBytes(utf8Lf, "utf8.ui", requireStrictPoeEncoding: true);
        Assert.Contains(strictUtf8Diags, d => d.Code == "ENC002" && d.Severity == DiagnosticSeverity.Error);
        Assert.Contains(strictUtf8Diags, d => d.Code == "ENC003" && d.Severity == DiagnosticSeverity.Error);

        // BOM-less UTF-16LE ALWAYS fails ENC002 even when requireStrictPoeEncoding=false
        byte[] bomlessUtf16 = new UnicodeEncoding(false, false).GetBytes(goodUi);
        var bomlessDiags = UiLayoutLinter.LintBytes(bomlessUtf16, "nobom.ui", requireStrictPoeEncoding: false);
        Assert.Contains(bomlessDiags, d => d.Code == "ENC002" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void UiLayoutLinter_RejectsRgbaAndBorderColour_AndHostGeneratedUiTemplatesPassStrictly()
    {
        // Regression test for live 3.29.3d crash: rgba(...) and border_colour throw native RuntimeError.
        const string crashyUi = """
        // Invalid syntax regression
        <DEFINITIONS>
        begin Frame
            id = bad_toast;
            background_colour = rgba(18, 18, 22, 235);
            border_colour = rgb(120, 105, 80);
        end
        """;
        var crashDiags = UiLayoutLinter.Lint(crashyUi, "crashy.ui");
        Assert.Contains(crashDiags, d => d.Severity == DiagnosticSeverity.Error && d.Code == "UI023" && d.Message.Contains("rgba", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(crashDiags, d => d.Severity == DiagnosticSeverity.Error && d.Code == "UI013" && d.Message.Contains("border_colour", StringComparison.OrdinalIgnoreCase));

        // Verify ALL host-generated virtual .ui templates pass strict UTF-16LE BOM + CRLF linting
        // and declare explicit font + foreground_colour on every Label and TextBox.
        using var bridge = new LocalExile.Client.Host.Native.SimulatedNativeBridge();
        using var runtime = new LocalExile.Client.Host.ClientHostRuntime(bridge, new LocalExile.Client.Host.ClientHostOptions
        {
            AutoMountMergedCache = false,
            EnableModConfigMenu = true,
        });

        string[] hostUiPaths =
        [
            LocalExile.Client.Host.Services.ToastService.OverlayVirtualPath,
            LocalExile.Client.Host.Services.TooltipService.OverlayVirtualPath,
            LocalExile.Client.Host.Services.ModConfigMenuService.NativeFallbackUiPath,
            LocalExile.Client.Host.Services.ModConfigMenuService.FallbackModsButtonUiPath,
        ];

        foreach (string vpath in hostUiPaths)
        {
            byte[]? raw = runtime.FileOverlayService.ReadAllBytes(vpath);
            Assert.NotNull(raw);
            var diags = UiLayoutLinter.LintBytes(raw!, vpath, requireStrictPoeEncoding: true);
            Assert.True(diags.Count == 0, $"Host template '{vpath}' failed UiLayoutLinter: {string.Join("; ", diags.Select(d => $"{d.Code}@L{d.Line}: {d.Message}"))}");

            string text = runtime.FileOverlayService.ReadAllText(vpath)!;
            Assert.DoesNotContain("rgba(", text, StringComparison.OrdinalIgnoreCase);
            Assert.False(System.Text.RegularExpressions.Regex.IsMatch(text, @"(?<![A-Za-z0-9_])border_colour\s*=", System.Text.RegularExpressions.RegexOptions.IgnoreCase));

            // Every Label and TextBox block must declare explicit font and foreground_colour so PoE 3.29 renders visible text.
            string[] lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
            var blockTypes = new Stack<string>();
            var hasFont = new Stack<bool>();
            var hasFg = new Stack<bool>();
            foreach (string rawLine in lines)
            {
                string line = rawLine.Trim();
                if (line.StartsWith("begin ", StringComparison.Ordinal))
                {
                    blockTypes.Push(line[6..].Split(' ', StringSplitOptions.RemoveEmptyEntries)[0]);
                    hasFont.Push(false);
                    hasFg.Push(false);
                }
                else if (line.Equals("end", StringComparison.Ordinal) && blockTypes.Count > 0)
                {
                    string kind = blockTypes.Pop();
                    bool sawFont = hasFont.Pop();
                    bool sawFg = hasFg.Pop();
                    if (kind is "Label" or "TextBox")
                    {
                        Assert.True(sawFont, $"{vpath}: {kind} block missing explicit 'font =' property.");
                        Assert.True(sawFg, $"{vpath}: {kind} block missing explicit 'foreground_colour =' property.");
                    }
                }
                else if (blockTypes.Count > 0)
                {
                    if (line.StartsWith("font =", StringComparison.OrdinalIgnoreCase))
                    {
                        hasFont.Pop();
                        hasFont.Push(true);
                    }
                    else if (line.StartsWith("foreground_colour =", StringComparison.OrdinalIgnoreCase))
                    {
                        hasFg.Pop();
                        hasFg.Push(true);
                    }
                }
            }
        }
    }

    [Fact]
    public void DualModPackageValidator_SupportsConfigurableLimitsAndDetectsModifyAndSpriteConflicts()
    {
        string tempDir = CreateTempDir("val-limits");
        try
        {
            WriteSimpleServerMod(tempDir, "limit-mod", "1.0.0", """{ "a": 1 }""");
            File.WriteAllBytes(Path.Combine(tempDir, "extra.bin"), new byte[4096]);

            // Passes with default 64 MB / 512 file limits
            var defaultReport = DualModPackageValidator.ValidatePackageDirectory(tempDir);
            Assert.True(defaultReport.IsValid);

            // Fails with tighter configured limits (MaxPackageBytes=1024, MaxPackageFiles=2)
            var tightOpts = new PackageValidationOptions(MaxPackageBytes: 1024, MaxPackageFiles: 2, MaxManifestBytes: 128);
            var manifestLimitReport = DualModPackageValidator.ValidatePackageDirectory(tempDir, null, tightOpts);
            Assert.Contains(manifestLimitReport.Errors, e => e.Code == "PKG008");

            var sizeAndCountOpts = new PackageValidationOptions(MaxPackageBytes: 1024, MaxPackageFiles: 2);
            var tightReport = DualModPackageValidator.ValidatePackageDirectory(tempDir, null, sizeAndCountOpts);
            Assert.Contains(tightReport.Errors, e => e.Code == "PKG006");
            Assert.Contains(tightReport.Errors, e => e.Code == "PKG007");

            // Cross-mod DatPatch modify conflict detection (CNF010)
            DatPatchDocument pA = DatPatchDocument.Parse("""
            {
              "schemaVersion": 1,
              "modId": "mod-a",
              "tables": {
                "CurrencyItems": {
                  "modify": [ { "id": "Metadata/Items/Currency/CurrencyRerollRare", "fields": { "StackSize": 50 } } ]
                }
              }
            }
            """);
            DatPatchDocument pB = DatPatchDocument.Parse("""
            {
              "schemaVersion": 1,
              "modId": "mod-b",
              "tables": {
                "CurrencyItems": {
                  "modify": [ { "id": "Metadata/Items/Currency/CurrencyRerollRare", "fields": { "StackSize": 99 } } ]
                }
              }
            }
            """);
            DatPatchDocument pDisjoint = DatPatchDocument.Parse("""
            {
              "schemaVersion": 1,
              "modId": "mod-c",
              "tables": {
                "CurrencyItems": {
                  "modify": [ { "id": "Metadata/Items/Currency/CurrencyRerollRare", "fields": { "Description": "Other col" } } ]
                }
              }
            }
            """);

            var conflictsSameCol = DualModPackageValidator.DetectDatPatchConflicts([pA, pB]);
            Assert.Contains(conflictsSameCol, c => c.Code == "CNF010" && c.Kind == "DatPatchModify");

            var conflictsDisjointCol = DualModPackageValidator.DetectDatPatchConflicts([pA, pDisjoint]);
            Assert.DoesNotContain(conflictsDisjointCol, c => c.Code == "CNF010");

            // DualModPackageValidator validates localizedFields (DAT040/DAT041) on append and modify.
            ValidationReport badLocReport = DualModPackageValidator.ValidateDatPatchJson("""
            {
              "schemaVersion": 1,
              "modId": "bad-loc",
              "tables": {
                "BaseItemTypes": {
                  "append": [
                    {
                      "key": "orb",
                      "cloneFromRow": 0,
                      "fields": { "Id": "Metadata/Items/Currency/Mods/bad-loc/Orb", "Name": "Orb" },
                      "localizedFields": { "Klingon": { "Name": "X" } }
                    }
                  ],
                  "modify": [
                    {
                      "rowIndex": 0,
                      "localizedFields": { "zh-TW": { "InheritsFrom": "Bad" } }
                    }
                  ]
                }
              }
            }
            """);
            Assert.False(badLocReport.IsValid);
            Assert.Contains(badLocReport.Diagnostics, d => d.Code == "DAT040");
            Assert.Contains(badLocReport.Diagnostics, d => d.Code == "DAT041");

            // Cross-mod localizedFields modify conflict detection (CNF010), including alias canonicalization.
            DatPatchDocument locA = DatPatchDocument.Parse("""
            {
              "schemaVersion": 1,
              "modId": "loc-a",
              "tables": {
                "BaseItemTypes": {
                  "modify": [ { "rowIndex": 0, "localizedFields": { "zh-TW": { "Name": "A" } } } ]
                }
              }
            }
            """);
            DatPatchDocument locB = DatPatchDocument.Parse("""
            {
              "schemaVersion": 1,
              "modId": "loc-b",
              "tables": {
                "BaseItemTypes": {
                  "modify": [ { "rowIndex": 0, "localizedFields": { "Traditional Chinese": { "Name": "B" } } } ]
                }
              }
            }
            """);
            DatPatchDocument locC = DatPatchDocument.Parse("""
            {
              "schemaVersion": 1,
              "modId": "loc-c",
              "tables": {
                "BaseItemTypes": {
                  "modify": [ { "rowIndex": 0, "localizedFields": { "ja": { "Name": "C" } } } ]
                }
              }
            }
            """);
            var locSame = DualModPackageValidator.DetectDatPatchConflicts([locA, locB]);
            Assert.Contains(locSame, c =>
                c.Code == "CNF010" && c.Message.Contains("Traditional Chinese", StringComparison.Ordinal));
            var locDisjoint = DualModPackageValidator.DetectDatPatchConflicts([locA, locC]);
            Assert.DoesNotContain(locDisjoint, c => c.Code == "CNF010");

            // Cross-mod spritePatches conflict detection (CNF011)
            var m1 = new DualModManifest
            {
                Id = "sprite-a",
                Version = "1.0.0",
                CompatibleClientVersions = ["0.5.2-beta"],
                NativeClient = new NativeClientManifest
                {
                    SdkVersionRange = ">=1.0.0 <2.0.0",
                    SupportedBuilds = ["3.29.3d"],
                    SpritePatches = [new("Art/2DArt/UIImages/Mods/SharedIcon", "Art/Textures/Mods/a.dds", 1, 1, 32, 32)],
                },
            };
            var m2 = new DualModManifest
            {
                Id = "sprite-b",
                Version = "1.0.0",
                CompatibleClientVersions = ["0.5.2-beta"],
                NativeClient = new NativeClientManifest
                {
                    SdkVersionRange = ">=1.0.0 <2.0.0",
                    SupportedBuilds = ["3.29.3d"],
                    SpritePatches = [new("Art/2DArt/UIImages/Mods/SharedIcon", "Art/Textures/Mods/b.dds", 1, 1, 32, 32)],
                },
            };
            var spriteConflicts = DualModPackageValidator.DetectConflicts([m1, m2]);
            Assert.Contains(spriteConflicts, c => c.Code == "CNF011" && c.Kind == "SpriteSheetEntry");
        }
        finally
        {
            DeleteTempDir(tempDir);
        }
    }

    [Theory]
    [InlineData(BundleCompressionMode.Stored, "stored")]
    [InlineData(BundleCompressionMode.Deflate, "deflate")]
    [InlineData(BundleCompressionMode.Brotli, "brotli")]
    public void ModBundlePacker_RoundTripsAndVerifiesStoredDeflateAndBrotliModes(
        BundleCompressionMode mode,
        string expectedName)
    {
        string tempDir = CreateTempDir($"pack-{expectedName}");
        string srcDir = Path.Combine(tempDir, "client");
        string outDir = Path.Combine(tempDir, "out");
        string unpackDir = Path.Combine(tempDir, "unpack");
        try
        {
            string uiPath = Path.Combine(srcDir, "Metadata", "UI", "Mods", "comp-mod", "Big.ui");
            Directory.CreateDirectory(Path.GetDirectoryName(uiPath)!);
            var sb = new StringBuilder();
            sb.AppendLine("// Compressible UI payload");
            sb.AppendLine("<DEFINITIONS>");
            for (int i = 0; i < 400; i++)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"// Repeated line {i % 10} for high compression ratio test");
            }

            File.WriteAllText(uiPath, sb.ToString());

            PackedBundleResult packed = ModBundlePacker.Pack("comp-mod", "1.0.0", srcDir, outDir, encodeTextAsUtf16Le: true, compression: mode);
            Assert.Equal(expectedName, packed.Manifest.Compression);

            BundleVerificationResult ver = ModBundlePacker.Verify(packed.BundlePath, packed.ManifestPath);
            Assert.True(ver.IsValid, string.Join("; ", ver.Errors));

            byte[] readBack = ModBundlePacker.ReadEntry(packed.BundlePath, packed.ManifestPath, "metadata/ui/mods/comp-mod/big.ui");
            Assert.Equal(0xFF, readBack[0]);
            Assert.Equal(0xFE, readBack[1]);

            var unpacked = ModBundlePacker.Unpack(packed.BundlePath, packed.ManifestPath, unpackDir);
            Assert.Single(unpacked);

            if (mode != BundleCompressionMode.Stored)
            {
                // Compressed bundle must be dramatically smaller than uncompressed size!
                var entry = Assert.Single(packed.Manifest.Files);
                Assert.True(entry.StoredSize < entry.UncompressedSize / 4,
                    $"Expected {mode} stored size ({entry.StoredSize}) << uncompressed ({entry.UncompressedSize}).");

                // Tampering a compressed payload byte MUST fail verification!
                byte[] tampered = File.ReadAllBytes(packed.BundlePath);
                tampered[^2] ^= 0xFF;
                File.WriteAllBytes(packed.BundlePath, tampered);
                BundleVerificationResult badVer = ModBundlePacker.Verify(packed.BundlePath, packed.ManifestPath);
                Assert.False(badVer.IsValid);
            }
        }
        finally
        {
            DeleteTempDir(tempDir);
        }
    }

    [Fact]
    public void WaypointModInstaller_MergesMultiModSpritePatchesAndTextPatchesIntoMergedCache()
    {
        string tempRoot = CreateTempDir("merged-sprites-text");
        string localExileRoot = Path.Combine(tempRoot, "LocalExile");
        string stockClient = Path.Combine(localExileRoot, "Client");
        string modADir = Path.Combine(tempRoot, "mod-sprite-a");
        string modBDir = Path.Combine(tempRoot, "mod-sprite-b");
        try
        {
            // Provide loose stock art/uiimages1.txt (No-BOM UTF-16LE CRLF) & Metadata/Items/Sample.ot (BOM UTF-16LE CRLF)
            Directory.CreateDirectory(Path.Combine(stockClient, "art"));
            Directory.CreateDirectory(Path.Combine(stockClient, "Metadata", "Items"));
            File.WriteAllBytes(
                Path.Combine(stockClient, "art", "uiimages1.txt"),
                ModBundlePacker.EncodeClientTextNoBom("\"Art/2DArt/UIImages/Common/Base\" \"Art/Textures/Base.dds\" 1 1 32 32\r\n"));
            File.WriteAllBytes(
                Path.Combine(stockClient, "Metadata", "Items", "Sample.ot"),
                ModBundlePacker.EncodeClientText("version 3\r\nextends \"Metadata/Items/Item\"\r\n\r\nPositioned\r\n{\r\n\tscale = 100\r\n}\r\n"));

            // Mod A declares a spritePatch + a textPatch
            Directory.CreateDirectory(Path.Combine(modADir, "client", "patches"));
            File.WriteAllText(Path.Combine(modADir, "mod.json"), """
            {
              "id": "mod-sprite-a",
              "name": "Sprite Mod A",
              "version": "1.0.0",
              "compatibleClientVersions": ["0.5.2-beta"],
              "kind": "feature",
              "assembly": "mod-sprite-a.dll",
              "nativeClient": {
                "required": true,
                "sdkVersionRange": ">=1.0.0 <2.0.0",
                "supportedBuilds": ["3.29.3d"],
                "payloadDir": "client",
                "spritePatches": [
                  { "name": "Art/2DArt/UIImages/Mods/mod-sprite-a/Gem", "texture": "Art/Textures/Mods/mod-sprite-a/atlas.dds", "x1": 1, "y1": 1, "x2": 64, "y2": 64 }
                ],
                "textPatches": [ "patches/sample.textpatch.json" ]
              }
            }
            """);
            File.WriteAllText(Path.Combine(modADir, "client", "patches", "sample.textpatch.json"), """
            {
              "schemaVersion": 1,
              "modId": "mod-sprite-a",
              "targetPath": "Metadata/Items/Sample.ot",
              "operations": [
                { "kind": "MergeBlock", "anchor": "Positioned", "content": "\tmod_flag = true" }
              ]
            }
            """);
            WriteSpriteTexturePair(modADir, "Art/Textures/Mods/mod-sprite-a/atlas.dds");

            // Mod B declares a second non-conflicting spritePatch
            Directory.CreateDirectory(Path.Combine(modBDir, "client"));
            File.WriteAllText(Path.Combine(modBDir, "mod.json"), """
            {
              "id": "mod-sprite-b",
              "name": "Sprite Mod B",
              "version": "1.0.0",
              "compatibleClientVersions": ["0.5.2-beta"],
              "kind": "feature",
              "assembly": "mod-sprite-b.dll",
              "nativeClient": {
                "required": true,
                "sdkVersionRange": ">=1.0.0 <2.0.0",
                "supportedBuilds": ["3.29.3d"],
                "payloadDir": "client",
                "spritePatches": [
                  { "name": "Art/2DArt/UIImages/Mods/mod-sprite-b/Orb", "texture": "Art/Textures/Mods/mod-sprite-b/atlas.dds", "x1": 65, "y1": 1, "x2": 128, "y2": 64 }
                ]
              }
            }
            """);
            WriteSpriteTexturePair(modBDir, "Art/Textures/Mods/mod-sprite-b/atlas.dds");

            var installer = new WaypointModInstaller();
            var opts = new InstallOptions { CurrentSdkVersion = new SemVer(1, 6, 0), StockClientDirectory = stockClient };
            var rA = installer.Install(modADir, localExileRoot, opts);
            Assert.True(rA.Succeeded, rA.FailureReason);
            var rB = installer.Install(modBDir, localExileRoot, opts);
            Assert.True(rB.Succeeded, rB.FailureReason);

            // Verify merged art/uiimages1.txt (strict No-BOM UTF-16LE CRLF with stock + both mods!)
            string mergedSpritesPath = Path.Combine(localExileRoot, "Client", "Mods", ".merged-cache", "art", "uiimages1.txt");
            Assert.True(File.Exists(mergedSpritesPath));
            byte[] spriteBytes = File.ReadAllBytes(mergedSpritesPath);
            Assert.False(spriteBytes[0] == 0xFF && spriteBytes[1] == 0xFE);
            IReadOnlyList<SpriteSheetEntry> parsedSprites = SpriteSheetMerger.Parse(spriteBytes);
            Assert.Equal(3, parsedSprites.Count);
            Assert.Contains(parsedSprites, s => s.Name == "Art/2DArt/UIImages/Mods/mod-sprite-a/Gem");
            Assert.Contains(parsedSprites, s => s.Name == "Art/2DArt/UIImages/Mods/mod-sprite-b/Orb");

            // Verify merged Metadata/Items/Sample.ot (strict BOM UTF-16LE CRLF with structural merge applied!)
            string mergedOtPath = Path.Combine(localExileRoot, "Client", "Mods", ".merged-cache", "Metadata", "Items", "Sample.ot");
            Assert.True(File.Exists(mergedOtPath));
            byte[] otBytes = File.ReadAllBytes(mergedOtPath);
            Assert.Equal(0xFF, otBytes[0]);
            Assert.Equal(0xFE, otBytes[1]);
            string otText = Encoding.Unicode.GetString(otBytes[2..]);
            Assert.Contains("mod_flag = true", otText, StringComparison.Ordinal);

            // A text patch that is only locked is not dropped from the cache: the uninstall fails and changes nothing.
            string installedTextPatch = Assert.Single(Directory.GetFiles(localExileRoot, "sample.textpatch.json", SearchOption.AllDirectories));
            using (new FileStream(installedTextPatch, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.False(installer.Install(modBDir, localExileRoot, opts).Succeeded);
                Assert.ThrowsAny<IOException>(() => installer.RebuildMergedCache(localExileRoot, stockClient));
                Assert.False(installer.Uninstall("mod-sprite-b", localExileRoot, opts).Succeeded);
            }
            Assert.Equal(otBytes, File.ReadAllBytes(mergedOtPath));
            Assert.Equal(spriteBytes, File.ReadAllBytes(mergedSpritesPath));
            Assert.True(installer.Uninstall("mod-sprite-b", localExileRoot, opts).RemovedClientDir);
            Assert.Contains("mod_flag = true", Encoding.Unicode.GetString(File.ReadAllBytes(mergedOtPath)), StringComparison.Ordinal);
        }
        finally
        {
            DeleteTempDir(tempRoot);
        }
    }

    [Fact]
    public void DualModPackageValidator_RejectsTextPatchTraversal_AndInstallerSkipsEmptyMergedCacheWhenStockMissing()
    {
        string tempRoot = CreateTempDir("traversal-and-nostock");
        string badPkgDir = Path.Combine(tempRoot, "bad-textpatch");
        string spriteOnlyPkgDir = Path.Combine(tempRoot, "sprite-only");
        string localExileRoot = Path.Combine(tempRoot, "LocalExile");
        try
        {
            // Finding #2: .textpatch.json with traversal targetPath MUST fail validation with TXT003!
            Directory.CreateDirectory(Path.Combine(badPkgDir, "client", "patches"));
            File.WriteAllText(Path.Combine(badPkgDir, "mod.json"), """
            {
              "id": "bad-textpatch",
              "name": "Bad TextPatch",
              "version": "1.0.0",
              "compatibleClientVersions": ["0.5.2-beta"],
              "kind": "feature",
              "assembly": "bad-textpatch.dll",
              "nativeClient": {
                "required": true,
                "sdkVersionRange": ">=1.0.0 <2.0.0",
                "supportedBuilds": ["3.29.3d"],
                "payloadDir": "client",
                "textPatches": [ "patches/escape.textpatch.json" ]
              }
            }
            """);
            File.WriteAllText(Path.Combine(badPkgDir, "client", "patches", "escape.textpatch.json"), """
            {
              "schemaVersion": 1,
              "modId": "bad-textpatch",
              "targetPath": "../../outside.ot",
              "operations": [
                { "kind": "InsertAfter", "anchor": "x", "content": "y" }
              ]
            }
            """);

            ValidationReport badReport = DualModPackageValidator.ValidatePackageDirectory(badPkgDir, new SemVer(1, 6, 0));
            Assert.False(badReport.IsValid);
            Assert.Contains(badReport.Errors, e => e.Code == "TXT003");

            string alias = Path.Combine(badPkgDir, "client", "patches", "Escape.textpatch.json");
            if (!File.Exists(alias))
            {
                File.WriteAllText(alias, "{}");
                var aliasReport = DualModPackageValidator.ValidatePackageDirectory(badPkgDir, new SemVer(1, 6, 0));
                Assert.Contains(aliasReport.Errors, e => e.Code == "PAY009");
            }

            // Finding #7: Installing a sprite-patch mod WITHOUT stock art/uiimages1.txt MUST NOT emit a wiped-out art/uiimages1.txt or empty .merged-cache!
            Directory.CreateDirectory(Path.Combine(spriteOnlyPkgDir, "client"));
            File.WriteAllText(Path.Combine(spriteOnlyPkgDir, "mod.json"), """
            {
              "id": "sprite-only",
              "name": "Sprite Only",
              "version": "1.0.0",
              "compatibleClientVersions": ["0.5.2-beta"],
              "kind": "feature",
              "assembly": "sprite-only.dll",
              "nativeClient": {
                "required": true,
                "sdkVersionRange": ">=1.0.0 <2.0.0",
                "supportedBuilds": ["3.29.3d"],
                "payloadDir": "client",
                "spritePatches": [
                  { "name": "Art/2DArt/UIImages/Mods/sprite-only/Gem", "texture": "Art/Textures/Mods/sprite-only/atlas.dds", "x1": 1, "y1": 1, "x2": 32, "y2": 32 }
                ]
              }
            }
            """);
            WriteSpriteTexturePair(spriteOnlyPkgDir, "Art/Textures/Mods/sprite-only/atlas.dds");

            var installer = new WaypointModInstaller();
            var res = installer.Install(spriteOnlyPkgDir, localExileRoot, new InstallOptions { CurrentSdkVersion = new SemVer(1, 6, 0) });
            Assert.True(res.Succeeded, res.FailureReason);
            Assert.Null(res.MergedCacheDigest);
            Assert.False(File.Exists(Path.Combine(localExileRoot, "Client", "Mods", ".merged-cache", "art", "uiimages1.txt")));
            Assert.False(Directory.Exists(Path.Combine(localExileRoot, "Client", "Mods", ".merged-cache")));
        }
        finally
        {
            DeleteTempDir(tempRoot);
        }
    }

    [Fact]
    public void WaypointModInstaller_ExpandsVoiceLinesFromTwoModsIntoMergedCache()
    {
        string tempRoot = CreateTempDir("voice-waypoint");
        string localExileRoot = Path.Combine(tempRoot, "LocalExile");
        string stockDir = Path.Combine(localExileRoot, "Client", "Data");
        try
        {
            Directory.CreateDirectory(stockDir);
            Dat64SchemaRegistry schema = Dat64SchemaRegistry.LoadDefault329();
            File.WriteAllBytes(Path.Combine(stockDir, "NPCs.datc64"), BuildStringTable(schema.GetRequiredTable("NPCs"), "Metadata/NPC/Act1/Nessa"));
            File.WriteAllBytes(Path.Combine(stockDir, "NPCTextAudio.datc64"), BuildNessaLine());
            Directory.CreateDirectory(Path.Combine(stockDir, "German"));
            File.WriteAllBytes(Path.Combine(stockDir, "German", "NPCTextAudio.datc64"), BuildNessaLine());

            var installer = new WaypointModInstaller();
            foreach (string id in new[] { "voice-a", "voice-b" })
            {
                string pkgDir = Path.Combine(tempRoot, id);
                Directory.CreateDirectory(Path.Combine(pkgDir, "client", "patches"));
                File.WriteAllText(Path.Combine(pkgDir, "mod.json"), $$"""
                {
                  "id": "{{id}}", "name": "{{id}}", "version": "1.0.0",
                  "compatibleClientVersions": ["0.5.2-beta"], "kind": "feature", "assembly": "{{id}}.dll",
                  "nativeClient": { "required": true, "sdkVersionRange": ">=1.0.0 <2.0.0", "supportedBuilds": ["3.29.3d"],
                    "payloadDir": "client", "datPatches": [ "patches/voice.datpatch.json" ] }
                }
                """);
                File.WriteAllText(Path.Combine(pkgDir, "client", "patches", "voice.datpatch.json"), $$"""
                { "schemaVersion": 1, "modId": "{{id}}",
                  "voiceLines": [ { "id": "{{id}}_Hi", "npc": "Metadata/NPC/Act1/Nessa", "file": "Audio/Dialogue/NPC/Nessa/Mods/{{id}}/Hi.ogg" } ] }
                """);

                var res = installer.Install(pkgDir, localExileRoot, new InstallOptions { CurrentSdkVersion = new SemVer(1, 6, 0) });
                Assert.True(res.Succeeded, res.FailureReason);
            }

            string cache = Path.Combine(localExileRoot, "Client", "Mods", ".merged-cache");
            Dat64Table merged = Dat64Table.Parse(File.ReadAllBytes(Path.Combine(cache, "Data", "NPCTextAudio.datc64")));
            Assert.Equal(3, merged.RowCount);
            Assert.Equal(merged.RowCount, Dat64Table.Load(Path.Combine(cache, "Data", "German", "NPCTextAudio.datc64")).RowCount);
            Assert.Equal(
                ["Audio/Dialogue/NPC/Nessa/Mods/voice-a/Hi.ogg", "Audio/Dialogue/NPC/Nessa/Mods/voice-b/Hi.ogg"],
                new[] { merged.ReadString(1, 32), merged.ReadString(2, 32) }.Order(StringComparer.Ordinal));
            string rowMap = File.ReadAllText(Path.Combine(cache, "content-row-map.json"));
            Assert.Contains("voice-a_Hi", rowMap, StringComparison.Ordinal);
            Assert.Contains("voice-b_Hi", rowMap, StringComparison.Ordinal);
        }
        finally
        {
            DeleteTempDir(tempRoot);
        }
    }

    [Fact]
    public void WaypointValidatorAndInstaller_RejectInvalidVoiceLinesAndDetectCrossModAndMultiPatchCollisions()
    {
        // 1. Standalone JSON validation: bad shape, null item, and clash with tables.NPCTextAudio.append -> DAT032.
        ValidationReport badReport = DualModPackageValidator.ValidateDatPatchJson("""
        {
          "schemaVersion": 1,
          "modId": "bad-voice",
          "tables": {
            "NPCTextAudio": {
              "append": [ { "key": "SharedId", "cloneFromRow": 0, "fields": { "Id": "SharedId" } } ]
            }
          },
          "voiceLines": [
            null,
            { "id": "BadPath", "npc": "Metadata/NPC/Act1/Nessa", "file": "/Audio/Dialogue/NPC/Nessa/root.ogg" },
            { "id": "  SharedId  ", "npc": "Metadata/NPC/Act1/Nessa", "file": "Audio/Dialogue/NPC/Nessa/ok.ogg" }
          ]
        }
        """, expectedModId: "bad-voice");
        Assert.False(badReport.IsValid);
        Assert.True(badReport.Errors.Count(e => e.Code == "DAT032") >= 3);

        // 2. AuditPackage & Install reject malformed voiceLines BEFORE deploying files, and catch CNF007 on colliding cross-mod voiceLines.
        string tempRoot = CreateTempDir("voice-conflicts");
        string localExileRoot = Path.Combine(tempRoot, "LocalExile");
        string stockDir = Path.Combine(localExileRoot, "Client", "Data");
        try
        {
            Directory.CreateDirectory(stockDir);
            Dat64SchemaRegistry schema = Dat64SchemaRegistry.LoadDefault329();
            File.WriteAllBytes(Path.Combine(stockDir, "NPCs.datc64"), BuildStringTable(schema.GetRequiredTable("NPCs"), "Metadata/NPC/Act1/Nessa"));
            File.WriteAllBytes(Path.Combine(stockDir, "NPCTextAudio.datc64"), BuildNessaLine());

            var installer = new WaypointModInstaller();

            // Malformed voiceLines package fails AuditPackage and Install with zero deployed files.
            string badPkg = Path.Combine(tempRoot, "bad-pkg");
            Directory.CreateDirectory(Path.Combine(badPkg, "client", "patches"));
            File.WriteAllText(Path.Combine(badPkg, "mod.json"), """
            {
              "id": "bad-pkg", "name": "Bad Pkg", "version": "1.0.0",
              "compatibleClientVersions": ["0.5.2-beta"], "kind": "feature", "assembly": "bad-pkg.dll",
              "nativeClient": { "required": true, "sdkVersionRange": ">=1.0.0 <2.0.0", "supportedBuilds": ["3.29.3d"],
                "payloadDir": "client", "datPatches": [ "patches/voice.datpatch.json" ] }
            }
            """);
            File.WriteAllText(Path.Combine(badPkg, "client", "patches", "voice.datpatch.json"), """
            { "schemaVersion": 1, "modId": "bad-pkg",
              "voiceLines": [ { "id": "Bad_Hi", "npc": "Metadata/NPC/Act1/Nessa", "file": "Audio/Music/NotDialogue.wav" } ] }
            """);

            InstallAuditReport badAudit = installer.AuditPackage(badPkg, localExileRoot, new InstallOptions { CurrentSdkVersion = new SemVer(1, 6, 0) });
            Assert.False(badAudit.Succeeded);
            Assert.Contains(badAudit.Validation.Errors, e => e.Code == "DAT032");
            InstallAuditReport badInstall = installer.Install(badPkg, localExileRoot, new InstallOptions { CurrentSdkVersion = new SemVer(1, 6, 0) });
            Assert.False(badInstall.Succeeded);
            Assert.False(Directory.Exists(Path.Combine(localExileRoot, "Client", "Mods", "bad-pkg")));

            // Multi-patch intra-mod voiceLines collision -> DAT007.
            string dupMultiPkg = Path.Combine(tempRoot, "dup-multi");
            Directory.CreateDirectory(Path.Combine(dupMultiPkg, "client", "patches"));
            File.WriteAllText(Path.Combine(dupMultiPkg, "mod.json"), """
            {
              "id": "dup-multi", "name": "Dup Multi", "version": "1.0.0",
              "compatibleClientVersions": ["0.5.2-beta"], "kind": "feature", "assembly": "dup-multi.dll",
              "nativeClient": { "required": true, "sdkVersionRange": ">=1.0.0 <2.0.0", "supportedBuilds": ["3.29.3d"],
                "payloadDir": "client", "datPatches": [ "patches/a.datpatch.json", "patches/b.datpatch.json" ] }
            }
            """);
            File.WriteAllText(Path.Combine(dupMultiPkg, "client", "patches", "a.datpatch.json"), """
            { "schemaVersion": 1, "modId": "dup-multi",
              "voiceLines": [ { "id": "DupLine", "npc": "Metadata/NPC/Act1/Nessa", "file": "Audio/Dialogue/NPC/Nessa/Mods/dup-multi/a.ogg" } ] }
            """);
            File.WriteAllText(Path.Combine(dupMultiPkg, "client", "patches", "b.datpatch.json"), """
            { "schemaVersion": 1, "modId": "dup-multi",
              "voiceLines": [ { "id": "DupLine", "npc": "Metadata/NPC/Act1/Nessa", "file": "Audio/Dialogue/NPC/Nessa/Mods/dup-multi/b.ogg" } ] }
            """);
            ValidationReport multiReport = DualModPackageValidator.ValidatePackageDirectory(dupMultiPkg, new SemVer(1, 6, 0));
            Assert.False(multiReport.IsValid);
            Assert.Contains(multiReport.Errors, e => e.Code == "DAT007" && e.Message.Contains("NPCTextAudio", StringComparison.Ordinal));

            // Cross-mod voiceLines collision: install mod-a, then audit mod-b sharing the same voiceLine id -> CNF007.
            foreach ((string modId, bool expectOk) in new[] { ("voice-first", true), ("voice-second", false) })
            {
                string pkg = Path.Combine(tempRoot, modId);
                Directory.CreateDirectory(Path.Combine(pkg, "client", "patches"));
                File.WriteAllText(Path.Combine(pkg, "mod.json"), $$"""
                {
                  "id": "{{modId}}", "name": "{{modId}}", "version": "1.0.0",
                  "compatibleClientVersions": ["0.5.2-beta"], "kind": "feature", "assembly": "{{modId}}.dll",
                  "nativeClient": { "required": true, "sdkVersionRange": ">=1.0.0 <2.0.0", "supportedBuilds": ["3.29.3d"],
                    "payloadDir": "client", "datPatches": [ "patches/voice.datpatch.json" ] }
                }
                """);
                File.WriteAllText(Path.Combine(pkg, "client", "patches", "voice.datpatch.json"), $$"""
                { "schemaVersion": 1, "modId": "{{modId}}",
                  "voiceLines": [ { "id": "Colliding_VoiceId", "npc": "Metadata/NPC/Act1/Nessa", "file": "Audio/Dialogue/NPC/Nessa/Mods/{{modId}}/Hi.ogg" } ] }
                """);

                if (expectOk)
                {
                    InstallAuditReport okRes = installer.Install(pkg, localExileRoot, new InstallOptions { CurrentSdkVersion = new SemVer(1, 6, 0) });
                    Assert.True(okRes.Succeeded, okRes.FailureReason);
                }
                else
                {
                    InstallAuditReport conflictAudit = installer.AuditPackage(pkg, localExileRoot, new InstallOptions { CurrentSdkVersion = new SemVer(1, 6, 0) });
                    Assert.False(conflictAudit.Succeeded);
                    Assert.Contains(conflictAudit.Conflicts, c => c.Code == "CNF007" && c.Resource.Contains("NPCTextAudio:Colliding_VoiceId", StringComparison.OrdinalIgnoreCase));
                    InstallAuditReport conflictInstall = installer.Install(pkg, localExileRoot, new InstallOptions { CurrentSdkVersion = new SemVer(1, 6, 0) });
                    Assert.False(conflictInstall.Succeeded);
                }
            }
        }
        finally
        {
            DeleteTempDir(tempRoot);
        }
    }

    private static byte[] BuildStringTable(Dat64TableSchema schema, string id)
    {
        using var varMs = new MemoryStream();
        byte[] sent = new byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(sent, Dat64Table.Sentinel);
        varMs.Write(sent);
        ulong emptyOff = (ulong)varMs.Length;
        varMs.Write([0, 0, 0, 0]);
        byte[] row = new byte[schema.RowStride];
        foreach (Dat64ColumnSchema col in schema.Columns.Where(c => c.Type == Dat64ColumnType.String && !c.IsArray))
        {
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(col.Offset, 8), emptyOff);
        }

        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(schema.PrimaryIdColumn!.Offset, 8), (ulong)varMs.Length);
        varMs.Write(Encoding.Unicode.GetBytes(id));
        varMs.Write([0, 0, 0, 0]);
        return new Dat64Table(1, schema.RowStride, row, varMs.ToArray()).Serialize();
    }

    private static byte[] BuildNessaLine()
    {
        // One NPCTextAudio row (127 B): Id @0, Text @24, Mono @32, Stereo @40, Video @50, NPCs array @70 = [0].
        using var varMs = new MemoryStream();
        byte[] sent = new byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(sent, Dat64Table.Sentinel);
        varMs.Write(sent);
        byte[] row = new byte[127];
        foreach ((int offset, string text) in new[] { (0, "NessaIntro1"), (24, "stock"), (32, "Audio/Dialogue/NPC/Nessa/ne01c.ogg"), (40, ""), (50, "") })
        {
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(offset, 8), (ulong)varMs.Length);
            varMs.Write(Encoding.Unicode.GetBytes(text));
            varMs.Write([0, 0, 0, 0]);
        }

        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(70, 8), 1UL);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(78, 8), (ulong)varMs.Length);
        varMs.Write(new byte[16]); // foreign row 0, key 0
        return new Dat64Table(1, 127, row, varMs.ToArray()).Serialize();
    }

    [Fact]
    public void WaypointModInstaller_PreservesStandaloneMultiStatDescriptionsInMergedCache()
    {
        // Finding #3: ConsolidateModDatPatches must preserve doc.StatDescriptions when rebuilding .merged-cache/!
        string tempRoot = CreateTempDir("multistat-waypoint");
        string localExileRoot = Path.Combine(tempRoot, "LocalExile");
        string stockDir = Path.Combine(localExileRoot, "Client", "Data");
        string pkgDir = Path.Combine(tempRoot, "multistat-mod");
        try
        {
            Directory.CreateDirectory(stockDir);
            Dat64SchemaRegistry schema = Dat64SchemaRegistry.LoadDefault329();
            Dat64TableSchema statsSchema = schema.GetRequiredTable("Stats");
            int rowCount = Dat64SchemaRegistry.StockStatsRowCount329;
            using var varMs = new MemoryStream(8192);
            byte[] sent = new byte[8];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(sent, Dat64Table.Sentinel);
            varMs.Write(sent);
            ulong emptyOff = (ulong)varMs.Length;
            varMs.Write([0, 0, 0, 0]);
            byte[] fixedRows = new byte[rowCount * statsSchema.RowStride];
            for (int r = 0; r < rowCount; r++)
            {
                System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(fixedRows.AsSpan(r * statsSchema.RowStride, 8), emptyOff);
            }

            foreach (int slot in Dat64SchemaRegistry.DeadStatSlots)
            {
                string id = $"old_do_not_use_slot_{slot}";
                ulong off = (ulong)varMs.Length;
                varMs.Write(Encoding.Unicode.GetBytes(id));
                varMs.Write([0, 0, 0, 0]);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(fixedRows.AsSpan(slot * statsSchema.RowStride, 8), off);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(fixedRows.AsSpan((slot * statsSchema.RowStride) + 34, 4), PoeHashing.Hash32(id));
            }

            File.WriteAllBytes(Path.Combine(stockDir, "Stats.datc64"), new Dat64Table(rowCount, statsSchema.RowStride, fixedRows, varMs.ToArray()).Serialize());

            Directory.CreateDirectory(Path.Combine(pkgDir, "client", "patches"));
            File.WriteAllText(Path.Combine(pkgDir, "mod.json"), """
            {
              "id": "multistat-mod",
              "name": "MultiStat Mod",
              "version": "1.0.0",
              "compatibleClientVersions": ["0.5.2-beta"],
              "kind": "feature",
              "assembly": "multistat-mod.dll",
              "nativeClient": {
                "required": true,
                "sdkVersionRange": ">=1.0.0 <2.0.0",
                "supportedBuilds": ["3.29.3d"],
                "payloadDir": "client",
                "datPatches": [ "patches/multistat.datpatch.json" ]
              }
            }
            """);
            File.WriteAllText(Path.Combine(pkgDir, "client", "patches", "multistat.datpatch.json"), """
            {
              "schemaVersion": 1,
              "modId": "multistat-mod",
              "allocateDeadStat": [
                { "key": "fire_min", "isPublic": true, "semantics": 1 },
                { "key": "fire_max", "isPublic": true, "semantics": 1 }
              ],
              "statDescriptions": [
                {
                  "stats": [ "$ref:Stats:fire_min", "$ref:Stats:fire_max" ],
                  "description": {
                    "variants": [
                      { "condition": "# #", "text": "Adds {0} to {1} Fire Damage" }
                    ]
                  }
                }
              ],
              "tables": {}
            }
            """);

            var installer = new WaypointModInstaller();
            var res = installer.Install(pkgDir, localExileRoot, new InstallOptions { CurrentSdkVersion = new SemVer(1, 6, 0) });
            Assert.True(res.Succeeded, res.FailureReason);

            string statDescFile = Path.Combine(localExileRoot, "Client", "Mods", ".merged-cache", "Metadata", "StatDescriptions", "multistat-mod_custom_stats.txt");
            Assert.True(File.Exists(statDescFile));
            string descText = Encoding.Unicode.GetString(File.ReadAllBytes(statDescFile)[2..]);
            Assert.Contains("\t2 old_do_not_use_slot_99 old_do_not_use_slot_101", descText, StringComparison.Ordinal);
            Assert.Contains("Adds {0} to {1} Fire Damage", descText, StringComparison.Ordinal);
        }
        finally
        {
            DeleteTempDir(tempRoot);
        }
    }

    private static void WriteSimpleServerMod(string dir, string id, string version, string settingsJson)
    {
        File.WriteAllText(Path.Combine(dir, "mod.json"), $$"""
        {
          "id": "{{id}}",
          "name": "{{id}}",
          "version": "{{version}}",
          "compatibleClientVersions": ["0.5.2-beta"],
          "kind": "script",
          "assembly": "{{id}}.dll"
        }
        """);
        File.WriteAllText(Path.Combine(dir, "settings.json"), settingsJson);
    }

    private static void WriteSpriteTexturePair(string packageDir, string virtualPath)
    {
        string full = Path.Combine(packageDir, "client", Path.Combine(virtualPath.Split('/')));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, "DDS "u8.ToArray());
        File.WriteAllBytes(full + ".header", "header"u8.ToArray());
    }

    private static string CreateTempDir(string suffix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"waypoint-lece160-{suffix}-{Guid.NewGuid():N}");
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
