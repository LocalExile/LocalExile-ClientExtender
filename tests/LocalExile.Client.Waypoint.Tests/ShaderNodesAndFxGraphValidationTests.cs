using System.Text.Json;
using LocalExile.Client.AssetPipeline.Vfx;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Waypoint;
using Xunit;

namespace LocalExile.Client.Waypoint.Tests;

public sealed class ShaderNodesAndFxGraphValidationTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"lece-shd-tests-{Guid.NewGuid():N}");

    public ShaderNodesAndFxGraphValidationTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void ValidatorAcceptsValidShaderNodesAndFxGraph()
    {
        string pkgDir = Path.Combine(_tempDir, "valid-mod");
        string snippetPath = Path.Combine(pkgDir, "client", "shaders", "boss_tint.ffx");
        string graphPath = Path.Combine(pkgDir, "client", "Metadata", "Effects", "Mods", "my-boss", "glow.fxgraph");
        Directory.CreateDirectory(Path.GetDirectoryName(snippetPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(graphPath)!);

        File.WriteAllBytes(snippetPath, ClientTextEncoding.EncodeUtf16LeBomCrlf("""
            FRAGMENT my_boss_Tint
                cost: cheap
                in float3 in_color
                out float3 out_color
            {{
                out_color = in_color * 2.0f;
            }}
            """));

        byte[] graphBytes = FxGraphParser.Write(new FxGraphDocument(
            Version: 3,
            ShaderGroup: ["Material"],
            Nodes:
            [
                new FxGraphNode("InputAlbedoColor", 0, "PreLighting"),
                new FxGraphNode("my_boss_Tint", 0),
                new FxGraphNode("AlbedoColor", 0, "PreLighting"),
            ],
            Links:
            [
                new FxGraphLink(
                    new FxGraphEndpoint("InputAlbedoColor", 0, "PreLighting", "output", "xyz"),
                    new FxGraphEndpoint("my_boss_Tint", 0, null, "in_color")),
                new FxGraphLink(
                    new FxGraphEndpoint("my_boss_Tint", 0, null, "out_color"),
                    new FxGraphEndpoint("AlbedoColor", 0, "PreLighting", "input", "xyz")),
            ]));
        File.WriteAllBytes(graphPath, graphBytes);

        var manifest = new DualModManifest
        {
            Id = "my-boss",
            Name = "My Boss",
            Version = "1.0.0",
            CompatibleClientVersions = ["1.0.0"],
            NativeClient = new NativeClientManifest
            {
                ShaderNodes = new Dictionary<string, IReadOnlyList<string>>
                {
                    ["shaders/renderer/nodes/effects.ffx"] = ["shaders/boss_tint.ffx"],
                },
            },
        };
        File.WriteAllText(Path.Combine(pkgDir, "mod.json"), manifest.ToJson());

        ValidationReport report = DualModPackageValidator.ValidatePackageDirectory(pkgDir);
        Assert.True(report.IsValid, string.Join(" | ", report.Errors.Select(e => $"{e.Code}: {e.Message}")));
    }

    [Fact]
    public void ValidatorRejectsInvalidShaderNodePrefixAndDuplicateAndBadFxGraph()
    {
        string pkgDir = Path.Combine(_tempDir, "invalid-mod");
        string snippetPath = Path.Combine(pkgDir, "client", "shaders", "bad.ffx");
        string graphPath = Path.Combine(pkgDir, "client", "Metadata", "Effects", "Mods", "my-boss", "broken.fxgraph");
        Directory.CreateDirectory(Path.GetDirectoryName(snippetPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(graphPath)!);

        File.WriteAllBytes(snippetPath, ClientTextEncoding.EncodeUtf16LeBomCrlf("""
            FRAGMENT WrongPrefix
            {{
                out_color = in_color;
            }}
            FRAGMENT my_boss_Dup
            {{
                out_color = in_color;
            }}
            FRAGMENT my_boss_Dup
            {{
                out_color = in_color;
            }}
            """));

        byte[] badGraph = FxGraphParser.Write(new FxGraphDocument(
            Version: 3,
            ShaderGroup: ["Material"],
            Nodes: [new FxGraphNode("AlbedoColor", 0, "PreLighting")],
            Links:
            [
                new FxGraphLink(
                    new FxGraphEndpoint("MissingNode", 0, null, "output"),
                    new FxGraphEndpoint("AlbedoColor", 0, "PreLighting", "input")),
            ]));
        File.WriteAllBytes(graphPath, badGraph);

        var manifest = new DualModManifest
        {
            Id = "my-boss",
            Name = "My Boss",
            Version = "1.0.0",
            CompatibleClientVersions = ["1.0.0"],
            NativeClient = new NativeClientManifest
            {
                ShaderNodes = new Dictionary<string, IReadOnlyList<string>>
                {
                    ["shaders/renderer/nodes/effects.ffx"] = ["shaders/bad.ffx"],
                },
            },
        };
        File.WriteAllText(Path.Combine(pkgDir, "mod.json"), manifest.ToJson());

        ValidationReport report = DualModPackageValidator.ValidatePackageDirectory(pkgDir);
        Assert.False(report.IsValid);
        Assert.Contains(report.Errors, e => e.Code == "SHD004");
        Assert.Contains(report.Errors, e => e.Code == "SHD005");
        Assert.Contains(report.Errors, e => e.Code == "FXG001");
    }

    [Fact]
    public void LeceCacheBridgeMergesShaderNodesIntoMergedCache()
    {
        string clientDir = Path.Combine(_tempDir, "client");
        string stockEffectsPath = Path.Combine(clientDir, "shaders", "renderer", "nodes", "effects.ffx");
        Directory.CreateDirectory(Path.GetDirectoryName(stockEffectsPath)!);
        File.WriteAllBytes(stockEffectsPath, ClientTextEncoding.EncodeUtf16LeBomCrlf("""
            FRAGMENT StockEffect
            {{
                out_color = in_color;
            }}
            """));

        string modsDir = Path.Combine(clientDir, "Mods");
        string modDir = Path.Combine(modsDir, "my-boss");
        string snippetPath = Path.Combine(modDir, "client", "shaders", "boss_node.ffx");
        Directory.CreateDirectory(Path.GetDirectoryName(snippetPath)!);
        File.WriteAllBytes(snippetPath, ClientTextEncoding.EncodeUtf16LeBomCrlf("""
            FRAGMENT my_boss_CyanTint
            {{
                out_color = float3(0, 8, 8);
            }}
            """));

        var manifest = new DualModManifest
        {
            Id = "my-boss",
            Name = "My Boss",
            Version = "1.0.0",
            CompatibleClientVersions = ["1.0.0"],
            NativeClient = new NativeClientManifest
            {
                ShaderNodes = new Dictionary<string, IReadOnlyList<string>>
                {
                    ["shaders/renderer/nodes/effects.ffx"] = ["shaders/boss_node.ffx"],
                },
            },
        };
        File.WriteAllText(Path.Combine(modDir, "mod.json"), manifest.ToJson());

        LeceCacheBridge.BridgeResponse res = LeceCacheBridge.RebuildCache(new LeceCacheBridge.BridgeRequest
        {
            Action = "rebuild-cache",
            ClientDirectory = clientDir,
            ModsDirectory = modsDir,
            StockClientDirectory = clientDir,
        });

        Assert.True(res.Ok, res.Error);
        string mergedPath = Path.Combine(modsDir, ".merged-cache", "shaders", "renderer", "nodes", "effects.ffx");
        Assert.True(File.Exists(mergedPath));

        byte[] mergedBytes = File.ReadAllBytes(mergedPath);
        Assert.Equal(0xFF, mergedBytes[0]);
        Assert.Equal(0xFE, mergedBytes[1]);
        string mergedText = ClientTextEncoding.DecodeText(mergedBytes);
        Assert.Contains("FRAGMENT StockEffect", mergedText);
        Assert.Contains("FRAGMENT my_boss_CyanTint", mergedText);
    }

    [Fact]
    public void ValidatorRejectsUnprefixedDeclarationsUnknownNodeMissingAssetAndBomlessFxGraph()
    {
        string pkgDir = Path.Combine(_tempDir, "strict-invalid-mod");
        string snippetPath = Path.Combine(pkgDir, "client", "shaders", "bad_decl.ffx");
        string graphPath = Path.Combine(pkgDir, "client", "Metadata", "Effects", "Mods", "my-boss", "strict.fxgraph");
        string bomlessPath = Path.Combine(pkgDir, "client", "Metadata", "Effects", "Mods", "my-boss", "nobom.fxgraph");
        Directory.CreateDirectory(Path.GetDirectoryName(snippetPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(graphPath)!);

        File.WriteAllBytes(snippetPath, ClientTextEncoding.EncodeUtf16LeBomCrlf("""
            DECLARATIONS helpers
            {{
                float3 Help(float3 c) { return c; }
            }}
            """));

        byte[] strictGraph = FxGraphParser.Write(new FxGraphDocument(
            Version: 3,
            ShaderGroup: ["Material"],
            Nodes:
            [
                new FxGraphNode(
                    "my_boss_DoesNotExist",
                    0,
                    Parameters:
                    [
                        new FxGraphParameter(JsonSerializer.SerializeToElement("Metadata/Effects/Mods/my-boss/missing.dds")),
                        new FxGraphParameter(JsonSerializer.SerializeToElement("Metadata/Effects/Mods/my-boss/missing.mat")),
                    ]),
            ],
            Links: []));
        File.WriteAllBytes(graphPath, strictGraph);

        File.WriteAllText(bomlessPath, """
            { "version": 3, "shader_group": ["Material"], "nodes": [], "links": [] }
            """);

        var manifest = new DualModManifest
        {
            Id = "my-boss",
            Name = "My Boss",
            Version = "1.0.0",
            CompatibleClientVersions = ["1.0.0"],
            NativeClient = new NativeClientManifest
            {
                ShaderNodes = new Dictionary<string, IReadOnlyList<string>>
                {
                    ["shaders/renderer/nodes/effects.ffx"] = ["shaders/bad_decl.ffx"],
                },
            },
        };
        File.WriteAllText(Path.Combine(pkgDir, "mod.json"), manifest.ToJson());

        ValidationReport report = DualModPackageValidator.ValidatePackageDirectory(pkgDir);
        Assert.False(report.IsValid);
        Assert.Contains(report.Errors, e => e.Code == "SHD004" && e.Message.Contains("Declarations 'helpers'", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(report.Errors, e => e.Code == "FXG001" && e.Message.Contains("my_boss_DoesNotExist"));
        Assert.Contains(report.Errors, e => e.Code == "FXG001" && e.Message.Contains("missing.dds"));
        Assert.Contains(report.Errors, e => e.Code == "FXG001" && e.Message.Contains("missing.mat"));
        Assert.Contains(report.Errors, e => e.Code == "FXG001" && e.Message.Contains("UTF-16LE with BOM"));
    }

    [Fact]
    public void LeceCacheBridgeRejectsTextPatchAndShaderNodeCollision()
    {
        string clientDir = Path.Combine(_tempDir, "collide-client");
        string stockEffectsPath = Path.Combine(clientDir, "shaders", "renderer", "nodes", "effects.ffx");
        Directory.CreateDirectory(Path.GetDirectoryName(stockEffectsPath)!);
        File.WriteAllBytes(stockEffectsPath, ClientTextEncoding.EncodeUtf16LeBomCrlf("""
            FRAGMENT StockEffect
            {{
                out_color = in_color;
            }}
            """));

        string modsDir = Path.Combine(clientDir, "Mods");
        string modDir = Path.Combine(modsDir, "my-boss");
        string snippetPath = Path.Combine(modDir, "client", "shaders", "boss_node.ffx");
        string patchPath = Path.Combine(modDir, "client", "patches", "effects.txtpatch.json");
        Directory.CreateDirectory(Path.GetDirectoryName(snippetPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(patchPath)!);

        File.WriteAllBytes(snippetPath, ClientTextEncoding.EncodeUtf16LeBomCrlf("""
            FRAGMENT my_boss_CyanTint
            {{
                out_color = float3(0, 8, 8);
            }}
            """));

        File.WriteAllText(patchPath, """
            {
              "schemaVersion": 1,
              "modId": "my-boss",
              "targetPath": "shaders/renderer/nodes/effects.ffx",
              "format": "text",
              "ops": [ { "op": "replaceOnce", "find": "StockEffect", "value": "StockEffect" } ]
            }
            """);

        var manifest = new DualModManifest
        {
            Id = "my-boss",
            Name = "My Boss",
            Version = "1.0.0",
            CompatibleClientVersions = ["1.0.0"],
            NativeClient = new NativeClientManifest
            {
                TextPatches = ["patches/effects.txtpatch.json"],
                ShaderNodes = new Dictionary<string, IReadOnlyList<string>>
                {
                    ["shaders/renderer/nodes/effects.ffx"] = ["shaders/boss_node.ffx"],
                },
            },
        };
        File.WriteAllText(Path.Combine(modDir, "mod.json"), manifest.ToJson());

        LeceCacheBridge.BridgeResponse res = LeceCacheBridge.RebuildCache(new LeceCacheBridge.BridgeRequest
        {
            Action = "rebuild-cache",
            ClientDirectory = clientDir,
            ModsDirectory = modsDir,
            StockClientDirectory = clientDir,
        });

        Assert.False(res.Ok);
        Assert.Contains("Conflicting shaderNodes overlay", res.Error);
    }

    [Fact]
    public void WaypointModInstallerInstallsShaderNodesOnlyModIntoMergedCache()
    {
        string localExileRoot = Path.Combine(_tempDir, "install-root");
        string stockDir = Path.Combine(_tempDir, "stock-client");
        string stockEffectsPath = Path.Combine(stockDir, "shaders", "renderer", "nodes", "effects.ffx");
        Directory.CreateDirectory(Path.GetDirectoryName(stockEffectsPath)!);
        File.WriteAllBytes(stockEffectsPath, ClientTextEncoding.EncodeUtf16LeBomCrlf("""
            FRAGMENT StockEffect
            {{
                out_color = in_color;
            }}
            """));

        string pkgDir = Path.Combine(_tempDir, "pkg-shd-only");
        string snippetPath = Path.Combine(pkgDir, "client", "shaders", "boss_node.ffx");
        Directory.CreateDirectory(Path.GetDirectoryName(snippetPath)!);
        File.WriteAllBytes(snippetPath, ClientTextEncoding.EncodeUtf16LeBomCrlf("""
            FRAGMENT my_boss_CyanTint
            {{
                out_color = float3(0, 8, 8);
            }}
            """));

        var manifest = new DualModManifest
        {
            Id = "my-boss",
            Name = "My Boss",
            Version = "1.0.0",
            CompatibleClientVersions = ["1.0.0"],
            NativeClient = new NativeClientManifest
            {
                ShaderNodes = new Dictionary<string, IReadOnlyList<string>>
                {
                    ["shaders/renderer/nodes/effects.ffx"] = ["shaders/boss_node.ffx"],
                },
            },
        };
        File.WriteAllText(Path.Combine(pkgDir, "mod.json"), manifest.ToJson());

        var installer = new WaypointModInstaller();
        InstallAuditReport res = installer.Install(
            pkgDir,
            localExileRoot,
            new InstallOptions { StockClientDirectory = stockDir });

        Assert.True(res.Succeeded, res.ToHumanReadableSummary());
        string mergedPath = Path.Combine(localExileRoot, "Client", "Mods", ".merged-cache", "shaders", "renderer", "nodes", "effects.ffx");
        Assert.True(File.Exists(mergedPath));
        string mergedText = ClientTextEncoding.DecodeText(File.ReadAllBytes(mergedPath));
        Assert.Contains("FRAGMENT StockEffect", mergedText);
        Assert.Contains("FRAGMENT my_boss_CyanTint", mergedText);
    }

    [Fact]
    public void ValidatorAcceptsStockFragmentNodesWithoutShaderNodesDeclaration()
    {
        string pkgDir = Path.Combine(_tempDir, "stock-nodes-only-mod");
        string graphPath = Path.Combine(pkgDir, "client", "Metadata", "Effects", "Mods", "my-boss", "stock_only.fxgraph");
        Directory.CreateDirectory(Path.GetDirectoryName(graphPath)!);

        byte[] graphBytes = FxGraphParser.Write(new FxGraphDocument(
            Version: 3,
            ShaderGroup: ["Material"],
            Nodes:
            [
                new FxGraphNode("InputAlbedoColor", 0, "PreLighting"),
                new FxGraphNode("ColorMultiply", 0),
                new FxGraphNode("TextureSample", 0),
                new FxGraphNode("Emission", 0),
                new FxGraphNode("AlbedoColor", 0, "PreLighting"),
            ],
            Links:
            [
                new FxGraphLink(
                    new FxGraphEndpoint("InputAlbedoColor", 0, "PreLighting", "output", "xyz"),
                    new FxGraphEndpoint("ColorMultiply", 0, null, "in_a")),
                new FxGraphLink(
                    new FxGraphEndpoint("ColorMultiply", 0, null, "out_color"),
                    new FxGraphEndpoint("AlbedoColor", 0, "PreLighting", "input", "xyz")),
            ]));
        File.WriteAllBytes(graphPath, graphBytes);

        var manifest = new DualModManifest
        {
            Id = "my-boss",
            Name = "My Boss",
            Version = "1.0.0",
            CompatibleClientVersions = ["1.0.0"],
            NativeClient = new NativeClientManifest(),
        };
        File.WriteAllText(Path.Combine(pkgDir, "mod.json"), manifest.ToJson());

        ValidationReport report = DualModPackageValidator.ValidatePackageDirectory(pkgDir);
        Assert.True(report.IsValid, string.Join(" | ", report.Errors.Select(e => $"{e.Code}: {e.Message}")));
    }

    [Fact]
    public void ValidatorAcceptsStockFragmentNodesAlongsideDeclaredModFragmentNode()
    {
        string pkgDir = Path.Combine(_tempDir, "mixed-nodes-mod");
        string snippetPath = Path.Combine(pkgDir, "client", "shaders", "boss_tint.ffx");
        string graphPath = Path.Combine(pkgDir, "client", "Metadata", "Effects", "Mods", "my-boss", "mixed.fxgraph");
        Directory.CreateDirectory(Path.GetDirectoryName(snippetPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(graphPath)!);

        File.WriteAllBytes(snippetPath, ClientTextEncoding.EncodeUtf16LeBomCrlf("""
            FRAGMENT my_boss_Tint
                in float3 in_color
                out float3 out_color
            {{
                out_color = in_color * 2.0f;
            }}
            """));

        byte[] graphBytes = FxGraphParser.Write(new FxGraphDocument(
            Version: 3,
            ShaderGroup: ["Material"],
            Nodes:
            [
                new FxGraphNode("InputAlbedoColor", 0, "PreLighting"),
                new FxGraphNode("ColorMultiply", 0),
                new FxGraphNode("my_boss_Tint", 0),
                new FxGraphNode("AlbedoColor", 0, "PreLighting"),
            ],
            Links:
            [
                new FxGraphLink(
                    new FxGraphEndpoint("InputAlbedoColor", 0, "PreLighting", "output", "xyz"),
                    new FxGraphEndpoint("ColorMultiply", 0, null, "in_a")),
                new FxGraphLink(
                    new FxGraphEndpoint("ColorMultiply", 0, null, "out_color"),
                    new FxGraphEndpoint("my_boss_Tint", 0, null, "in_color")),
                new FxGraphLink(
                    new FxGraphEndpoint("my_boss_Tint", 0, null, "out_color"),
                    new FxGraphEndpoint("AlbedoColor", 0, "PreLighting", "input", "xyz")),
            ]));
        File.WriteAllBytes(graphPath, graphBytes);

        var manifest = new DualModManifest
        {
            Id = "my-boss",
            Name = "My Boss",
            Version = "1.0.0",
            CompatibleClientVersions = ["1.0.0"],
            NativeClient = new NativeClientManifest
            {
                ShaderNodes = new Dictionary<string, IReadOnlyList<string>>
                {
                    ["shaders/renderer/nodes/effects.ffx"] = ["shaders/boss_tint.ffx"],
                },
            },
        };
        File.WriteAllText(Path.Combine(pkgDir, "mod.json"), manifest.ToJson());

        ValidationReport report = DualModPackageValidator.ValidatePackageDirectory(pkgDir);
        Assert.True(report.IsValid, string.Join(" | ", report.Errors.Select(e => $"{e.Code}: {e.Message}")));
    }

    [Fact]
    public void ModBundlePackerEncodesFfxAndFxGraphAsUtf16LeBomCrlf()
    {
        string pkgDir = Path.Combine(_tempDir, "bundle-ffx-mod");
        string ffxPath = Path.Combine(pkgDir, "client", "shaders", "boss.ffx");
        string graphPath = Path.Combine(pkgDir, "client", "Metadata", "Effects", "Mods", "my-boss", "g.fxgraph");
        Directory.CreateDirectory(Path.GetDirectoryName(ffxPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(graphPath)!);
        File.WriteAllText(ffxPath, "FRAGMENT my_boss_A\n{{\n    out_color = in_color;\n}}\n");
        File.WriteAllText(graphPath, "{\"version\":3,\"shader_group\":[\"Material\"],\"nodes\":[],\"links\":[]}\n");

        var manifest = new DualModManifest
        {
            Id = "my-boss",
            Name = "My Boss",
            Version = "1.0.0",
            CompatibleClientVersions = ["1.0.0"],
            NativeClient = new NativeClientManifest(),
        };
        File.WriteAllText(Path.Combine(pkgDir, "mod.json"), manifest.ToJson());

        string outDir = Path.Combine(_tempDir, "bundle-out");
        PackedBundleResult packed = ModBundlePacker.Pack("my-boss", "1.0.0", Path.Combine(pkgDir, "client"), outDir);
        Assert.Equal(2, packed.Manifest.Files.Count);
        Assert.All(packed.Manifest.Files, f => Assert.Equal("utf-16le-bom-crlf", f.Encoding));
    }

    [Fact]
    public void WaypointModInstallerDoesNotWipeExistingMergedCacheWhenShaderNodeStockIsMissing()
    {
        string localExileRoot = Path.Combine(_tempDir, "le-root-missing-stock");
        string cacheDir = Path.Combine(localExileRoot, "Client", "Mods", ".merged-cache");
        Directory.CreateDirectory(cacheDir);
        string sentinel = Path.Combine(cacheDir, "sentinel.txt");
        File.WriteAllText(sentinel, "keep-me");

        string pkgDir = Path.Combine(_tempDir, "shader-mod-no-stock");
        string snippetPath = Path.Combine(pkgDir, "client", "shaders", "boss.ffx");
        Directory.CreateDirectory(Path.GetDirectoryName(snippetPath)!);
        File.WriteAllBytes(snippetPath, ClientTextEncoding.EncodeUtf16LeBomCrlf(
            "FRAGMENT my_boss_Tint\n{{\n    out_color = in_color;\n}}\n"));

        var manifest = new DualModManifest
        {
            Id = "my-boss",
            Name = "My Boss",
            Version = "1.0.0",
            CompatibleClientVersions = ["1.0.0"],
            NativeClient = new NativeClientManifest
            {
                ShaderNodes = new Dictionary<string, IReadOnlyList<string>>
                {
                    ["shaders/renderer/nodes/effects.ffx"] = ["shaders/boss.ffx"],
                },
            },
        };
        File.WriteAllText(Path.Combine(pkgDir, "mod.json"), manifest.ToJson());

        var installer = new WaypointModInstaller();
        InstallAuditReport res = installer.Install(pkgDir, localExileRoot);
        Assert.False(res.Succeeded);
        Assert.Contains("shaderNodes", res.FailureReason ?? string.Empty);
        Assert.True(File.Exists(sentinel));
    }

    [Fact]
    public void ValidatorDetectsSameModShaderNodesReplacesTextPatchAndCrossModCollisions()
    {
        string pkgDir = Path.Combine(_tempDir, "same-mod-collision");
        string snippetPath = Path.Combine(pkgDir, "client", "shaders", "boss.ffx");
        string replacePath = Path.Combine(pkgDir, "client", "shaders", "renderer", "nodes", "effects.ffx");
        string textPatchPath = Path.Combine(pkgDir, "client", "patches", "fx.textpatch.json");
        Directory.CreateDirectory(Path.GetDirectoryName(snippetPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(replacePath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(textPatchPath)!);

        File.WriteAllBytes(snippetPath, ClientTextEncoding.EncodeUtf16LeBomCrlf(
            "FRAGMENT my_boss_Tint\n{{\n    out_color = in_color;\n}}\n"));
        File.WriteAllBytes(replacePath, ClientTextEncoding.EncodeUtf16LeBomCrlf(
            "FRAGMENT StockTint\n{{\n    out_color = in_color;\n}}\n"));
        File.WriteAllText(textPatchPath, """
            {
              "formatVersion": 1,
              "modId": "my-boss",
              "targetPath": "shaders/renderer/nodes/effects.ffx",
              "operations": []
            }
            """);

        var manifest = new DualModManifest
        {
            Id = "my-boss",
            Name = "My Boss",
            Version = "1.0.0",
            CompatibleClientVersions = ["1.0.0"],
            NativeClient = new NativeClientManifest
            {
                Replaces = ["shaders/renderer/nodes/effects.ffx"],
                TextPatches = ["patches/fx.textpatch.json"],
                ShaderNodes = new Dictionary<string, IReadOnlyList<string>>
                {
                    ["shaders/renderer/nodes/effects.ffx"] = ["shaders/boss.ffx"],
                },
            },
        };
        File.WriteAllText(Path.Combine(pkgDir, "mod.json"), manifest.ToJson());

        ValidationReport report = DualModPackageValidator.ValidatePackageDirectory(pkgDir);
        Assert.False(report.IsValid);
        Assert.True(report.Errors.Count(e => e.Code == "SHD006") >= 2);

        // Cross-mod manifest conflicts: colliding normalized prefix & shaderNodes vs replaces
        var m1 = new DualModManifest
        {
            Id = "my-mod",
            Name = "M1",
            Version = "1.0.0",
            CompatibleClientVersions = ["1.0.0"],
            NativeClient = new NativeClientManifest
            {
                ShaderNodes = new Dictionary<string, IReadOnlyList<string>>
                {
                    ["shaders/renderer/nodes/effects.ffx"] = ["shaders/a.ffx"],
                },
            },
        };
        var m2 = new DualModManifest
        {
            Id = "my_mod",
            Name = "M2",
            Version = "1.0.0",
            CompatibleClientVersions = ["1.0.0"],
            NativeClient = new NativeClientManifest
            {
                ShaderNodes = new Dictionary<string, IReadOnlyList<string>>
                {
                    ["shaders/renderer/nodes/effects.ffx"] = ["shaders/b.ffx"],
                },
            },
        };
        IReadOnlyList<CrossModConflict> manifestConflicts = DualModPackageValidator.DetectConflicts([m1, m2]);
        Assert.Contains(manifestConflicts, c => c.Code == "CNF016");

        // Cross-mod snippet conflicts: prefix squatting and duplicate fragments
        IReadOnlyList<CrossModConflict> snippetConflicts = DualModPackageValidator.DetectShaderNodeConflicts(
        [
            new ShaderNodeSnippet(
                "foo", "shaders/renderer/nodes/effects.ffx", "a.ffx",
                "FRAGMENT foo_bar_Tint\n{{\n    out_color = in_color;\n}}\n"),
            new ShaderNodeSnippet(
                "foo-bar", "shaders/renderer/nodes/effects.ffx", "b.ffx",
                "FRAGMENT foo_bar_Tint\n{{\n    out_color = in_color;\n}}\n"),
        ]);
        Assert.Contains(snippetConflicts, c => c.Kind == "ShaderNodeNamespace");
        Assert.Contains(snippetConflicts, c => c.Kind == "ShaderNodeBlock");
    }

    [Fact]
    public void LeceCacheBridgeFingerprintDetectsMixedCaseStockFfxChanges()
    {
        string clientDir = Path.Combine(_tempDir, "le-root-fp");
        string stockFfx = Path.Combine(clientDir, "Shaders", "Renderer", "Nodes", "Effects.ffx");
        Directory.CreateDirectory(Path.GetDirectoryName(stockFfx)!);
        File.WriteAllBytes(stockFfx, ClientTextEncoding.EncodeUtf16LeBomCrlf(
            "FRAGMENT StockA\n{{\n    out_color = in_color;\n}}\n"));

        string modsDir = Path.Combine(clientDir, "Mods");
        string modDir = Path.Combine(modsDir, "my-boss");
        string snippetPath = Path.Combine(modDir, "client", "shaders", "boss.ffx");
        Directory.CreateDirectory(Path.GetDirectoryName(snippetPath)!);
        File.WriteAllBytes(snippetPath, ClientTextEncoding.EncodeUtf16LeBomCrlf(
            "FRAGMENT my_boss_Tint\n{{\n    out_color = in_color;\n}}\n"));

        var manifest = new DualModManifest
        {
            Id = "my-boss",
            Name = "My Boss",
            Version = "1.0.0",
            CompatibleClientVersions = ["1.0.0"],
            NativeClient = new NativeClientManifest
            {
                ShaderNodes = new Dictionary<string, IReadOnlyList<string>>
                {
                    ["shaders/renderer/nodes/effects.ffx"] = ["shaders/boss.ffx"],
                },
            },
        };
        File.WriteAllText(Path.Combine(modDir, "mod.json"), manifest.ToJson());

        LeceCacheBridge.BridgeResponse r1 = LeceCacheBridge.RebuildCache(new LeceCacheBridge.BridgeRequest
        {
            Action = "rebuild-cache",
            ClientDirectory = clientDir,
            ModsDirectory = modsDir,
            StockClientDirectory = clientDir,
        });
        Assert.True(r1.Ok, r1.Error);

        File.WriteAllBytes(stockFfx, ClientTextEncoding.EncodeUtf16LeBomCrlf(
            "FRAGMENT StockA\n{{\n    out_color = in_color * 3.0f;\n}}\n"));

        LeceCacheBridge.BridgeResponse checkAfterEdit = LeceCacheBridge.CheckCache(new LeceCacheBridge.BridgeRequest
        {
            Action = "check-cache",
            ClientDirectory = clientDir,
            ModsDirectory = modsDir,
            StockClientDirectory = clientDir,
        });
        Assert.True(checkAfterEdit.Ok, checkAfterEdit.Error);
        Assert.False(checkAfterEdit.IsCurrent);

        LeceCacheBridge.BridgeResponse r2 = LeceCacheBridge.RebuildCache(new LeceCacheBridge.BridgeRequest
        {
            Action = "rebuild-cache",
            ClientDirectory = clientDir,
            ModsDirectory = modsDir,
            StockClientDirectory = clientDir,
        });
        Assert.True(r2.Ok, r2.Error);
        Assert.True(r2.Rebuilt);
    }
}
