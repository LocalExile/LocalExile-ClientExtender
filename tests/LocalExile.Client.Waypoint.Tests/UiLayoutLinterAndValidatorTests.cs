using LocalExile.Client.Waypoint;
using Xunit;

namespace LocalExile.Client.Waypoint.Tests;

public sealed class UiLayoutLinterAndValidatorTests
{
    [Fact]
    public void UiLinter_CatchesLeadingDefinitionsWithoutWhitespace()
    {
        const string ui = """
<DEFINITIONS>
begin Frame
    id = test_frame;
    size = 100, 100;
end
""";
        var diags = UiLayoutLinter.Lint(ui, "test.ui");
        Assert.Contains(diags, d => d.Severity == DiagnosticSeverity.Error && d.Code == "UI002");
    }

    [Fact]
    public void UiLinter_CatchesDuplicateSiblingIds()
    {
        const string ui = """
// Valid header comment
<DEFINITIONS>
begin Frame
    id = root_window;
    begin Button
        id = action_btn;
        text = "First";
    end
    begin Button
        id = action_btn;
        text = "Second";
    end
end
""";
        var diags = UiLayoutLinter.Lint(ui, "dup.ui");
        Assert.Contains(diags, d => d.Severity == DiagnosticSeverity.Error && d.Code == "UI016");
    }

    [Fact]
    public void UiLinter_CatchesPictureWithMarginInsideStackLayoutInfiniteSpinHazard()
    {
        // Verified client hang from 07-spike-results.md
        const string ui = """
// Hang hazard test
<DEFINITIONS>
begin Frame
    id = win;
    begin StackLayout
        id = body;
        begin Picture
            id = bad_divider;
            source = "Art/2DArt/UIImages/InGame/Divider";
            margin = 0, 0, 0, 12;
        end
    end
end
""";
        var diags = UiLayoutLinter.Lint(ui, "hang.ui");
        Assert.Contains(diags, d => d.Severity == DiagnosticSeverity.Error && d.Code == "UI008");
    }

    [Fact]
    public void UiLinter_CatchesUnknownControlUnknownPropertyAndUnbalancedEnd()
    {
        const string ui = """
// Broken layout
<DEFINITIONS>
begin Frame
    id = win;
    nonexistent_prop = 42;
    begin FakeControlType
        id = child;
    end
""";
        var diags = UiLayoutLinter.Lint(ui, "broken.ui");
        Assert.Contains(diags, d => d.Severity == DiagnosticSeverity.Error && d.Code == "UI013"); // unknown prop
        Assert.Contains(diags, d => d.Severity == DiagnosticSeverity.Error && d.Code == "UI006"); // unknown control
        Assert.Contains(diags, d => d.Severity == DiagnosticSeverity.Error && d.Code == "UI007"); // unclosed Frame
    }

    [Theory]
    [InlineData("CheckBox", "checked = true;")]
    [InlineData("TextBox", "max_length = 4;")]
    [InlineData("Button", "tooltip = \"hi\";")]
    [InlineData("TextBox", "multiline = true;")]
    [InlineData("ProgressBar", "progress = 0;")]
    [InlineData("Label", "Text = \"case matters\";")]
    [InlineData("Picture", "file = \"x\";")]
    [InlineData("TutorialArticle", "title = \"x\";")]
    public void UiLinter_ReportsPropertiesTheGameParserDoesNotKnow(string control, string line)
    {
        // The 3.29.3d parser logs "Unrecognised property" and the load throws, leaving the panel dead.
        string ui = $"""
// Dead property
<DEFINITIONS>
begin Frame
    id = win;
    begin {control}
        id = box;
        {line}
    end
end
""";
        var diags = UiLayoutLinter.Lint(ui, "dead.ui");
        Assert.Contains(diags, d => d.Severity == DiagnosticSeverity.Error && d.Code == "UI013");
    }

    [Theory]
    [InlineData("Button", "tip_text = \"hi\";")]
    [InlineData("ComboBox", "gamepad_highlight_border = true;")]
    public void UiLinter_AcceptsPropertiesUsedByStockLayouts(string control, string line)
    {
        string ui = $"""
// Stock property
<DEFINITIONS>
begin Frame
    id = win;
    begin {control}
        id = box;
        {line}
    end
end
""";
        var diags = UiLayoutLinter.Lint(ui, "stock.ui");
        Assert.DoesNotContain(diags, d => d.Code == "UI013");
    }

    [Fact]
    public void UiLinter_UnknownPropertyOnCustomControlIsOnlyAWarning()
    {
        // Custom controls receive their own properties through on_property (e.g. HarvestGarden's GrowthGauge "progress").
        const string ui = """
// Custom property
<DEFINITIONS>
begin Frame
    id = win;
    begin GrowthGauge
        id = gauge;
        progress = 0;
    end
end
""";
        var diags = UiLayoutLinter.Lint(ui, "custom.ui", customControls: ["GrowthGauge"]);
        Assert.Contains(diags, d => d.Severity == DiagnosticSeverity.Warning && d.Code == "UI013");
        Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void UiLinter_EveryExampleUiLayoutHasNoErrors()
    {
        string examplesDir = Path.Combine(FindRepoRoot(), "examples");
        string[] uiFiles = Directory.GetFiles(examplesDir, "*.ui", SearchOption.AllDirectories);
        Assert.NotEmpty(uiFiles);

        foreach (string uiFile in uiFiles)
        {
            var diags = UiLayoutLinter.Lint(File.ReadAllText(uiFile), uiFile, customControls: ReadCustomControls(uiFile));
            Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
        }
    }

    [Fact]
    public void UiLinter_BuiltInLayoutsHaveNoErrors()
    {
        string root = FindRepoRoot();
        var layouts = new List<(string Name, string Ui)>();

        // Example fallback layouts: raw-string consts (dedented like the compiler does).
        foreach (string cs in Directory.GetFiles(Path.Combine(root, "examples"), "*ClientMod.cs", SearchOption.AllDirectories))
        {
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(
                File.ReadAllText(cs), "const string (\\w+) = \"\"\"\\r?\\n(.*?)\\r?\\n([ \\t]*)\"\"\"",
                System.Text.RegularExpressions.RegexOptions.Singleline))
            {
                string indent = m.Groups[3].Value;
                string body = string.Join('\n', m.Groups[2].Value.Split('\n').Select(l => l.StartsWith(indent, StringComparison.Ordinal) ? l[indent.Length..] : l.TrimStart()));
                if (body.Contains("<DEFINITIONS>", StringComparison.Ordinal))
                    layouts.Add(($"{Path.GetFileName(cs)}:{m.Groups[1].Value}", body));
            }
        }
        Assert.Equal(5, layouts.Count); // LootTools, StashQol x2, SkipCampaign, IdolsVault

        // Host overlays built with StringBuilder / string literals (including 1.6.0 ModConfigMenu.ui & EscapeModsButton.ui).
        foreach (var (type, method) in new[]
        {
            (typeof(LocalExile.Client.Host.Services.ToastService), "BuildToastOverlayUi"),
            (typeof(LocalExile.Client.Host.Services.TooltipService), "BuildTooltipOverlayUi"),
            (typeof(LocalExile.Client.Host.Services.TooltipService), "BuildSimpleTooltipOverlayUi"),
            (typeof(LocalExile.Client.Host.Services.ModConfigMenuService), "BuildNativeFallbackUi"),
            (typeof(LocalExile.Client.Host.Services.ModConfigMenuService), "BuildFallbackModsButtonUi"),
        })
        {
            var builder = type.GetMethod(method, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static, Type.EmptyTypes);
            Assert.True(builder is not null, $"{type.Name}.{method}() not found (renamed or signature changed?); update this test.");
            layouts.Add((method, (string)builder.Invoke(null, null)!));
        }

        // Screens slot button: a single interpolated literal; holes become 1.
        string screens = File.ReadAllText(Path.Combine(root, "src", "LocalExile.Client.Host", "Services", "ScreensService.cs"));
        var slot = System.Text.RegularExpressions.Regex.Match(screens, "\\$\"(// NativeMods slot button(?:[^\"\\\\]|\\\\.)*)\"");
        Assert.True(slot.Success);
        layouts.Add(("RegisterSlotButton", System.Text.RegularExpressions.Regex.Replace(System.Text.RegularExpressions.Regex.Unescape(slot.Groups[1].Value), "\\{\\w+\\}", "1")));

        var errors = layouts
            .SelectMany(l => UiLayoutLinter.Lint(l.Ui, l.Name).Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => $"{l.Name}: {d.Code} line {d.Line}: {d.Message}"))
            .ToList();
        Assert.True(errors.Count == 0, string.Join("\n", errors));
    }

    // customControls declared in the nearest ancestor mod.json.
    private static List<string> ReadCustomControls(string uiFile)
    {
        for (string? dir = Path.GetDirectoryName(uiFile); dir is not null; dir = Path.GetDirectoryName(dir))
        {
            string manifest = Path.Combine(dir, "mod.json");
            if (!File.Exists(manifest))
                continue;
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(manifest));
            return doc.RootElement.TryGetProperty("nativeClient", out var nc) && nc.TryGetProperty("customControls", out var cc)
                ? cc.EnumerateArray().Select(e => e.GetString()!).ToList()
                : [];
        }
        return [];
    }

    [Fact]
    public void UiLinter_AcceptsCustomDeclaredControlAndVerifiedSpikeLayout()
    {
        string repoRoot = FindRepoRoot();
        string spikeUi = Path.Combine(repoRoot, "spikes", "overlay-src", "metadata", "ui", "mods", "spike", "garden.ui");
        Assert.True(File.Exists(spikeUi), $"Expected spike UI at {spikeUi}");

        var spikeDiags = UiLayoutLinter.Lint(File.ReadAllText(spikeUi), spikeUi);
        Assert.DoesNotContain(spikeDiags, d => d.Severity == DiagnosticSeverity.Error);

        string harvestUi = Path.Combine(repoRoot, "examples", "DualMod.HarvestGarden", "client", "Metadata", "UI", "Mods", "Garden", "Stockpile.ui");
        Assert.True(File.Exists(harvestUi), $"Expected HarvestGarden Stockpile.ui at {harvestUi}");

        // Without declaring GrowthGauge it must error; WITH declaring GrowthGauge it must pass cleanly
        var withoutCustom = UiLayoutLinter.Lint(File.ReadAllText(harvestUi), harvestUi);
        Assert.Contains(withoutCustom, d => d.Severity == DiagnosticSeverity.Error && d.Code == "UI006");

        var withCustom = UiLayoutLinter.Lint(File.ReadAllText(harvestUi), harvestUi, customControls: ["GrowthGauge"]);
        Assert.DoesNotContain(withCustom, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void ValidatePackageDirectory_ValidatesRealHarvestGardenExampleCleanly()
    {
        string harvestDir = Path.Combine(FindRepoRoot(), "examples", "DualMod.HarvestGarden");
        var report = DualModPackageValidator.ValidatePackageDirectory(harvestDir, SemVer.Parse("0.1.0-poc"));

        Assert.True(report.IsValid, string.Join(Environment.NewLine, report.Errors.Select(e => $"{e.Code}: {e.Message}")));
    }

    [Fact]
    public void ValidatePackageDirectory_EnforcesNamespaceAndDeclaredReplacesRules()
    {
        string temp = Path.Combine(Path.GetTempPath(), "nm-val-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            // Package places a file in stock path Metadata/UI/InGameState/EscapeMenu.ui WITHOUT declaring it in replaces,
            // AND declares a replace that does not exist on disk!
            var manifest = new DualModManifest
            {
                Id = "sneaky-mod",
                Name = "Sneaky Mod",
                Version = "1.0.0",
                CompatibleClientVersions = ["0.5.2-beta"],
                NativeClient = new NativeClientManifest
                {
                    SdkVersionRange = ">=0.1.0-poc <2.0.0",
                    PayloadDir = "client",
                    Replaces = ["Metadata/UI/InGameState/ConfirmationWindow.ui"]
                }
            };
            File.WriteAllText(Path.Combine(temp, "mod.json"), manifest.ToJson());
            string stockOverride = Path.Combine(temp, "client", "Metadata", "UI", "InGameState", "EscapeMenu.ui");
            Directory.CreateDirectory(Path.GetDirectoryName(stockOverride)!);
            File.WriteAllText(stockOverride, "// override\n<DEFINITIONS>\nbegin Frame\n id = f;\nend\n");

            var report = DualModPackageValidator.ValidatePackageDirectory(temp, SemVer.Parse("0.1.0-poc"));

            Assert.False(report.IsValid);
            Assert.Contains(report.Errors, d => d.Code == "PAY003"); // undeclared stock path
            Assert.Contains(report.Errors, d => d.Code == "PAY005"); // declared replace missing on disk
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void ValidatePackageDirectory_VerifiesSha256IntegrityAndUtf16LeUiFiles()
    {
        string temp = Path.Combine(Path.GetTempPath(), "nm-int-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            string uiRel = "client/Metadata/UI/Mods/Integrity/Panel.ui";
            string uiFull = Path.Combine(temp, "client", "Metadata", "UI", "Mods", "Integrity", "Panel.ui");
            Directory.CreateDirectory(Path.GetDirectoryName(uiFull)!);
            File.WriteAllBytes(uiFull, ModBundlePacker.EncodeClientText("// utf16\n<DEFINITIONS>\nbegin Frame\n\tid = ok_panel;\nend\n"));

            string asmPath = Path.Combine(temp, "integrity.Client.dll");
            File.WriteAllBytes(asmPath, "CLIENT_DLL_BYTES"u8.ToArray());

            var manifest = new DualModManifest
            {
                Id = "integrity",
                Name = "Integrity Test",
                Version = "1.0.0",
                CompatibleClientVersions = ["0.5.2-beta"],
                NativeClient = new NativeClientManifest
                {
                    SdkVersionRange = ">=0.1.0-poc <2.0.0",
                    Assembly = "integrity.Client.dll",
                    AssemblySha256 = new string('0', 64), // deliberate mismatch
                    PayloadDir = "client",
                    Overlays = ["Metadata/UI/Mods/Integrity/Panel.ui", "Metadata/UI/Mods/Integrity/Missing.ui"],
                    Integrity = new PackageIntegrity(Files: new Dictionary<string, string>
                    {
                        [uiRel] = new string('a', 64) // deliberate mismatch
                    })
                }
            };
            File.WriteAllText(Path.Combine(temp, "mod.json"), manifest.ToJson());

            var report = DualModPackageValidator.ValidatePackageDirectory(temp, SemVer.Parse("0.1.0-poc"));

            Assert.False(report.IsValid);
            Assert.Contains(report.Errors, d => d.Code == "INT001"); // assembly SHA-256 mismatch
            Assert.Contains(report.Errors, d => d.Code == "INT005"); // file SHA-256 mismatch
            Assert.Contains(report.Errors, d => d.Code == "PAY006"); // missing declared overlay
            // UTF-16LE UI file itself must lint with zero UI errors
            Assert.DoesNotContain(report.Errors, d => d.Code.StartsWith("UI", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void ValidatePackageDirectory_EmitsInt001AndInt002WhenHashedAssemblyOrBundleIsMissing()
    {
        string temp = Path.Combine(Path.GetTempPath(), "nm-missing-hash-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var manifest = new DualModManifest
            {
                Id = "missing-bins",
                Name = "Missing Binaries",
                Version = "1.0.0",
                CompatibleClientVersions = ["0.5.2-beta"],
                NativeClient = new NativeClientManifest
                {
                    SdkVersionRange = ">=0.1.0-poc <2.0.0",
                    Assembly = "missing-bins.Client.dll",
                    AssemblySha256 = new string('b', 64),
                    BundleFile = "missing-bins-1234567890ab.bundle.bin",
                    BundleSha256 = new string('c', 64)
                }
            };
            File.WriteAllText(Path.Combine(temp, "mod.json"), manifest.ToJson());

            var report = DualModPackageValidator.ValidatePackageDirectory(temp, SemVer.Parse("0.1.0-poc"));

            Assert.False(report.IsValid);
            Assert.Contains(report.Errors, d => d.Code == "INT001");
            Assert.Contains(report.Errors, d => d.Code == "INT002");
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void Validator_RejectsBomInSmMatAmdFiles_WithEnc001_AndAllowsBomlessUtf16Le()
    {
        string temp = Path.Combine(AppContext.BaseDirectory, "val-enc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            string clientDir = Path.Combine(temp, "client", "Art", "Models");
            Directory.CreateDirectory(clientDir);

            File.WriteAllBytes(Path.Combine(clientDir, "bad_le.sm"), [0xFF, 0xFE, (byte)'v', 0x00]);
            File.WriteAllBytes(Path.Combine(clientDir, "bad_be.mat"), [0xFE, 0xFF, 0x00, (byte)'m']);
            File.WriteAllBytes(Path.Combine(clientDir, "bad_u8.amd"), [0xEF, 0xBB, 0xBF, (byte)'a']);
            File.WriteAllBytes(Path.Combine(clientDir, "good_le.sm"), [(byte)'v', 0x00, (byte)'\r', 0x00, (byte)'\n', 0x00]);

            var manifest = new DualModManifest
            {
                Id = "enc-check",
                Name = "Encoding Check",
                Version = "1.0.0",
                CompatibleClientVersions = ["0.5.2-beta"],
                NativeClient = new NativeClientManifest
                {
                    SdkVersionRange = ">=0.1.0-poc <2.0.0",
                    PayloadDir = "client",
                    Overlays =
                    [
                        "Art/Models/bad_le.sm",
                        "Art/Models/bad_be.mat",
                        "Art/Models/bad_u8.amd",
                        "Art/Models/good_le.sm"
                    ]
                }
            };
            File.WriteAllText(Path.Combine(temp, "mod.json"), manifest.ToJson());

            var report = DualModPackageValidator.ValidatePackageDirectory(temp, SemVer.Parse("0.1.0-poc"));

            Assert.False(report.IsValid);
            var encErrors = report.Errors.Where(d => d.Code == "ENC001").ToList();
            Assert.Equal(3, encErrors.Count);
            Assert.Contains(encErrors, d => d.FilePath == "Art/Models/bad_le.sm");
            Assert.Contains(encErrors, d => d.FilePath == "Art/Models/bad_be.mat");
            Assert.Contains(encErrors, d => d.FilePath == "Art/Models/bad_u8.amd");
            Assert.DoesNotContain(encErrors, d => d.FilePath == "Art/Models/good_le.sm");
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    private static string FindRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir, "NativeMods.slnx")))
                return dir;
            dir = Path.GetDirectoryName(dir);
        }
        throw new DirectoryNotFoundException("Could not locate NativeMods repository root.");
    }
}
