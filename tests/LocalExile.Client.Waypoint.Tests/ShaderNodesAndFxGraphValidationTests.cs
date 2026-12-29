using System.Text.Json;
using LocalExile.Client.AssetPipeline.Vfx;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Waypoint;
using Xunit;

namespace LocalExile.Client.Waypoint.Tests;

[Collection("LeceCacheBridgeSerial")]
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
                        new FxGraphParameter(
                            JsonSerializer.SerializeToElement("Metadata/Effects/Mods/my-boss/missing.dds")),
                        new FxGraphParameter(
                            JsonSerializer.SerializeToElement("Metadata/Effects/Mods/my-boss/missing.mat")),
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
        Assert.Contains(
            report.Errors,
            e => e.Code == "SHD004"
                && e.Message.Contains("Declarations 'helpers'", StringComparison.OrdinalIgnoreCase));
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
        string mergedPath = Path.Combine(
            localExileRoot, "Client", "Mods", ".merged-cache", "shaders", "renderer", "nodes", "effects.ffx");
        Assert.True(File.Exists(mergedPath));
        string mergedText = ClientTextEncoding.DecodeText(File.ReadAllBytes(mergedPath));
        Assert.Contains("FRAGMENT StockEffect", mergedText);
        Assert.Contains("FRAGMENT my_boss_CyanTint", mergedText);
    }

    [Fact]
    public void ValidatorAcceptsStockFragmentNodesWithoutShaderNodesDeclaration()
    {
        string pkgDir = Path.Combine(_tempDir, "stock-nodes-only-mod");
        string graphPath = Path.Combine(
            pkgDir, "client", "Metadata", "Effects", "Mods", "my-boss", "stock_only.fxgraph");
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

    [Fact]
    public void CrossModShaderNodeConflictsEnforcedAcrossFilesAndInAuditValidateRebuild()
    {
        // Duplicate FRAGMENT across two different target .ffx files is rejected globally
        IReadOnlyList<CrossModConflict> crossFile = DualModPackageValidator.DetectShaderNodeConflicts(
        [
            new ShaderNodeSnippet(
                "foo", "shaders/renderer/nodes/effects.ffx", "a.ffx",
                "FRAGMENT foo_bar_Tint\n{{\n    out_color = in_color;\n}}\n"),
            new ShaderNodeSnippet(
                "foo-bar", "shaders/renderer/nodes/lighting.ffx", "b.ffx",
                "FRAGMENT foo_bar_Tint\n{{\n    out_color = in_color;\n}}\n"),
        ]);
        Assert.Contains(crossFile, c => c.Code == "CNF016" && c.Kind == "ShaderNodeBlock");
        Assert.Contains(crossFile, c => c.Code == "CNF016" && c.Kind == "ShaderNodeNamespace");

        // Wire check: AuditPackage, ValidatePackage, and RebuildCache all catch prefix squatting
        string root = Path.Combine(_tempDir, "le-root-conflict");
        string stockFfx = Path.Combine(root, "Client", "Shaders", "Renderer", "Nodes", "Effects.ffx");
        Directory.CreateDirectory(Path.GetDirectoryName(stockFfx)!);
        File.WriteAllBytes(stockFfx, ClientTextEncoding.EncodeUtf16LeBomCrlf(
            "FRAGMENT StockA\n{{\n    out_color = in_color;\n}}\n"));

        string pkgFooBar = Path.Combine(_tempDir, "pkg-foo-bar");
        string snipFooBar = Path.Combine(pkgFooBar, "client", "shaders", "fb.ffx");
        Directory.CreateDirectory(Path.GetDirectoryName(snipFooBar)!);
        File.WriteAllBytes(snipFooBar, ClientTextEncoding.EncodeUtf16LeBomCrlf(
            "FRAGMENT foo_bar_Glow\n{{\n    out_color = in_color;\n}}\n"));
        File.WriteAllText(Path.Combine(pkgFooBar, "mod.json"), new DualModManifest
        {
            Id = "foo-bar",
            Name = "Foo Bar",
            Version = "1.0.0",
            CompatibleClientVersions = ["1.0.0"],
            NativeClient = new NativeClientManifest
            {
                ShaderNodes = new Dictionary<string, IReadOnlyList<string>>
                {
                    ["shaders/renderer/nodes/effects.ffx"] = ["shaders/fb.ffx"],
                },
            },
        }.ToJson());

        var installer = new WaypointModInstaller();
        InstallAuditReport installFirst = installer.Install(pkgFooBar, root);
        Assert.True(installFirst.Succeeded, installFirst.FailureReason);

        string pkgFoo = Path.Combine(_tempDir, "pkg-foo-squat");
        string snipFoo = Path.Combine(pkgFoo, "client", "shaders", "f.ffx");
        Directory.CreateDirectory(Path.GetDirectoryName(snipFoo)!);
        File.WriteAllBytes(snipFoo, ClientTextEncoding.EncodeUtf16LeBomCrlf(
            "FRAGMENT foo_bar_Glow\n{{\n    out_color = in_color;\n}}\n"));
        File.WriteAllText(Path.Combine(pkgFoo, "mod.json"), new DualModManifest
        {
            Id = "foo",
            Name = "Foo",
            Version = "1.0.0",
            CompatibleClientVersions = ["1.0.0"],
            NativeClient = new NativeClientManifest
            {
                ShaderNodes = new Dictionary<string, IReadOnlyList<string>>
                {
                    ["shaders/renderer/nodes/effects.ffx"] = ["shaders/f.ffx"],
                },
            },
        }.ToJson());

        InstallAuditReport audit = installer.AuditPackage(pkgFoo, root);
        Assert.Contains(audit.Conflicts, c => c.Code == "CNF016" && c.Kind == "ShaderNodeNamespace");
        Assert.Contains(audit.Conflicts, c => c.Code == "CNF016" && c.Kind == "ShaderNodeBlock");

        LeceCacheBridge.BridgeResponse bridgeValidate = LeceCacheBridge.ValidatePackage(
            new LeceCacheBridge.BridgeRequest
            {
                Action = "validate-package",
                PackageDirectory = pkgFoo,
                RootDirectory = root,
            });
        Assert.False(bridgeValidate.Ok);
        Assert.Contains(bridgeValidate.Conflicts, c => c.Code == "CNF016" && c.Kind == "ShaderNodeNamespace");

        // Place second conflicting mod directly under Client/Mods and verify RebuildCache fails
        string directModDir = Path.Combine(root, "Client", "Mods", "foo");
        string directSnip = Path.Combine(directModDir, "files", "shaders", "f.ffx");
        Directory.CreateDirectory(Path.GetDirectoryName(directSnip)!);
        File.WriteAllBytes(directSnip, ClientTextEncoding.EncodeUtf16LeBomCrlf(
            "FRAGMENT foo_bar_Glow\n{{\n    out_color = in_color;\n}}\n"));
        File.WriteAllText(Path.Combine(directModDir, "mod.json"), new DualModManifest
        {
            Id = "foo",
            Name = "Foo",
            Version = "1.0.0",
            CompatibleClientVersions = ["1.0.0"],
            NativeClient = new NativeClientManifest
            {
                ShaderNodes = new Dictionary<string, IReadOnlyList<string>>
                {
                    ["shaders/renderer/nodes/effects.ffx"] = ["shaders/f.ffx"],
                },
            },
        }.ToJson());

        LeceCacheBridge.BridgeResponse rebuild = LeceCacheBridge.RebuildCache(new LeceCacheBridge.BridgeRequest
        {
            Action = "rebuild-cache",
            RootDirectory = root,
            IncludeStandaloneMods = true,
        });
        Assert.False(rebuild.Ok);
        Assert.Contains(rebuild.Conflicts, c => c.Code == "CNF016");
    }

    [Fact]
    public void LeceCacheBridgeFailsClosedOnMissingStockFfxAndCheckCacheVerifiesShaderNodes()
    {
        string clientDir = Path.Combine(_tempDir, "le-root-failclosed");
        string stockEffects = Path.Combine(clientDir, "Shaders", "Renderer", "Nodes", "Effects.ffx");
        Directory.CreateDirectory(Path.GetDirectoryName(stockEffects)!);
        File.WriteAllBytes(stockEffects, ClientTextEncoding.EncodeUtf16LeBomCrlf(
            "FRAGMENT StockA\n{{\n    out_color = in_color;\n}}\n"));

        string modsDir = Path.Combine(clientDir, "Mods");
        string modADir = Path.Combine(modsDir, "mod-a");
        string snipA = Path.Combine(modADir, "client", "shaders", "a.ffx");
        Directory.CreateDirectory(Path.GetDirectoryName(snipA)!);
        File.WriteAllBytes(snipA, ClientTextEncoding.EncodeUtf16LeBomCrlf(
            "FRAGMENT mod_a_Tint\n{{\n    out_color = in_color;\n}}\n"));
        File.WriteAllText(Path.Combine(modADir, "mod.json"), new DualModManifest
        {
            Id = "mod-a",
            Name = "Mod A",
            Version = "1.0.0",
            CompatibleClientVersions = ["1.0.0"],
            NativeClient = new NativeClientManifest
            {
                ShaderNodes = new Dictionary<string, IReadOnlyList<string>>
                {
                    ["shaders/renderer/nodes/effects.ffx"] = ["shaders/a.ffx"],
                },
            },
        }.ToJson());

        // First rebuild succeeds and writes .merged-cache
        LeceCacheBridge.BridgeResponse first = LeceCacheBridge.RebuildCache(new LeceCacheBridge.BridgeRequest
        {
            Action = "rebuild-cache",
            ClientDirectory = clientDir,
            ModsDirectory = modsDir,
        });
        Assert.True(first.Ok, first.Error);
        Assert.Equal("loose", first.StockDatSourceKind);

        string mergedCacheDir = Path.Combine(modsDir, WaypointModInstaller.MergedCacheDirectoryName);
        string sentinel = Path.Combine(mergedCacheDir, "sentinel.txt");
        File.WriteAllText(sentinel, "keep-existing-cache");

        // Add second mod targeting a missing stock .ffx; RebuildCache must fail without touching .merged-cache
        string modBDir = Path.Combine(modsDir, "mod-b");
        string snipB = Path.Combine(modBDir, "client", "shaders", "b.ffx");
        Directory.CreateDirectory(Path.GetDirectoryName(snipB)!);
        File.WriteAllBytes(snipB, ClientTextEncoding.EncodeUtf16LeBomCrlf(
            "FRAGMENT mod_b_Glow\n{{\n    out_color = in_color;\n}}\n"));
        File.WriteAllText(Path.Combine(modBDir, "mod.json"), new DualModManifest
        {
            Id = "mod-b",
            Name = "Mod B",
            Version = "1.0.0",
            CompatibleClientVersions = ["1.0.0"],
            NativeClient = new NativeClientManifest
            {
                ShaderNodes = new Dictionary<string, IReadOnlyList<string>>
                {
                    ["shaders/renderer/nodes/missing_target.ffx"] = ["shaders/b.ffx"],
                },
            },
        }.ToJson());

        LeceCacheBridge.BridgeResponse second = LeceCacheBridge.RebuildCache(new LeceCacheBridge.BridgeRequest
        {
            Action = "rebuild-cache",
            ClientDirectory = clientDir,
            ModsDirectory = modsDir,
        });
        Assert.False(second.Ok);
        Assert.Contains("missing_target.ffx", second.Error ?? string.Empty);
        Assert.True(File.Exists(sentinel));

        // CheckCache must report IsCurrent == false because missing_target.ffx is absent from GeneratedOverlays
        LeceCacheBridge.BridgeResponse check = LeceCacheBridge.CheckCache(new LeceCacheBridge.BridgeRequest
        {
            Action = "check-cache",
            ClientDirectory = clientDir,
            ModsDirectory = modsDir,
        });
        Assert.True(check.Ok, check.Error);
        Assert.False(check.IsCurrent);
    }

    [Fact]
    public void WaypointModInstallerAndBridgeDetectLooseShadersAndMixedCaseStockFfx()
    {
        string root = Path.Combine(_tempDir, "le-root-mixedcase");
        string stockFfx = Path.Combine(root, "Client", "Shaders", "Renderer", "Nodes", "Effects.ffx");
        Directory.CreateDirectory(Path.GetDirectoryName(stockFfx)!);
        File.WriteAllBytes(stockFfx, ClientTextEncoding.EncodeUtf16LeBomCrlf(
            "FRAGMENT StockMixed\n{{\n    out_color = in_color;\n}}\n"));

        string pkgDir = Path.Combine(_tempDir, "pkg-mixedcase");
        string snip = Path.Combine(pkgDir, "client", "shaders", "mc.ffx");
        Directory.CreateDirectory(Path.GetDirectoryName(snip)!);
        File.WriteAllBytes(snip, ClientTextEncoding.EncodeUtf16LeBomCrlf(
            "FRAGMENT mixed_mod_Tint\n{{\n    out_color = in_color;\n}}\n"));
        File.WriteAllText(Path.Combine(pkgDir, "mod.json"), new DualModManifest
        {
            Id = "mixed-mod",
            Name = "Mixed Mod",
            Version = "1.0.0",
            CompatibleClientVersions = ["1.0.0"],
            NativeClient = new NativeClientManifest
            {
                ShaderNodes = new Dictionary<string, IReadOnlyList<string>>
                {
                    ["shaders/renderer/nodes/effects.ffx"] = ["shaders/mc.ffx"],
                },
            },
        }.ToJson());

        // Install without explicit StockClientDirectory — auto-detects loose Shaders/Renderer/Nodes
        // and resolves mixed-case Effects.ffx on case-sensitive Linux filesystems too.
        var installer = new WaypointModInstaller();
        InstallAuditReport res = installer.Install(pkgDir, root);
        Assert.True(res.Succeeded, res.FailureReason);
        string mergedFfx = Path.Combine(
            root, "Client", "Mods", ".merged-cache", "shaders", "renderer", "nodes", "effects.ffx");
        Assert.True(File.Exists(mergedFfx));

        LeceCacheBridge.BridgeResponse check = LeceCacheBridge.CheckCache(new LeceCacheBridge.BridgeRequest
        {
            Action = "check-cache",
            RootDirectory = root,
        });
        Assert.True(check.Ok, check.Error);
        Assert.Equal("loose", check.StockDatSourceKind);
        Assert.Contains("shaders/renderer/nodes/effects.ffx", check.GeneratedOverlays);
    }

    [Fact]
    public void ValidatorRejectsUnpairedSurrogateEscapeInFxGraphWithoutThrowing()
    {
        string pkgDir = Path.Combine(_tempDir, "fxgraph-surrogate");
        string graphPath = Path.Combine(
            pkgDir, "client", "Metadata", "Effects", "Mods", "my-boss", "bad_surrogate.fxgraph");
        Directory.CreateDirectory(Path.GetDirectoryName(graphPath)!);

        const string badJson = """
            {
              "version": 3,
              "shader_group": ["Material"],
              "nodes": [
                { "type": "ConstantFloat", "index": 0, "parameters": [ { "value": "\uD800" } ] }
              ],
              "links": [],
              "custom_parameter": { "bad": "\uD800" }
            }
            """;
        File.WriteAllBytes(graphPath, ClientTextEncoding.EncodeUtf16LeBomCrlf(badJson));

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
        Assert.False(report.IsValid);
        Assert.Contains(report.Errors, e => e.Code == "FXG001");
    }

    [Fact]
    public void ValidatorAndConflictDetectorsHandleNonAlphanumericModIdWithoutThrowing()
    {
        string pkgDir = Path.Combine(_tempDir, "bad-mod-id");
        string snippetPath = Path.Combine(pkgDir, "client", "shaders", "dash.ffx");
        string graphPath = Path.Combine(pkgDir, "client", "Metadata", "Effects", "Mods", "dash", "g.fxgraph");
        Directory.CreateDirectory(Path.GetDirectoryName(snippetPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(graphPath)!);

        File.WriteAllBytes(snippetPath, ClientTextEncoding.EncodeUtf16LeBomCrlf(
            "FRAGMENT dash_Glow\n{{\n    out_color = in_color;\n}}\n"));
        File.WriteAllBytes(graphPath, FxGraphParser.Write(new FxGraphDocument(
            Version: 3,
            ShaderGroup: ["Material"],
            Nodes: [new FxGraphNode("AlbedoColor", 0, "PreLighting")],
            Links: [])));

        var manifest = new DualModManifest
        {
            Id = "---",
            Name = "Dash Mod",
            Version = "1.0.0",
            CompatibleClientVersions = ["1.0.0"],
            NativeClient = new NativeClientManifest
            {
                ShaderNodes = new Dictionary<string, IReadOnlyList<string>>
                {
                    ["shaders/renderer/nodes/effects.ffx"] = ["shaders/dash.ffx"],
                },
            },
        };
        File.WriteAllText(Path.Combine(pkgDir, "mod.json"), manifest.ToJson());

        ValidationReport report = DualModPackageValidator.ValidatePackageDirectory(pkgDir);
        Assert.False(report.IsValid);
        Assert.Contains(report.Errors, e => e.Code == "MAN001");
        Assert.Contains(report.Errors, e => e.Code == "SHD004");

        IReadOnlyList<CrossModConflict> manifestConflicts = DualModPackageValidator.DetectConflicts([manifest]);
        Assert.NotNull(manifestConflicts);

        IReadOnlyList<CrossModConflict> shaderConflicts = DualModPackageValidator.DetectShaderNodeConflicts(
        [
            new ShaderNodeSnippet(
                "---",
                "shaders/renderer/nodes/effects.ffx",
                "shaders/dash.ffx",
                "FRAGMENT dash_Glow\n{{\n    out_color = in_color;\n}}\n"),
        ]);
        Assert.Contains(shaderConflicts, c => c.Code == "CNF016" && c.Kind == "InvalidShaderNode");
    }

    [Fact]
    public void ValidatorRejectsDuplicateShaderNodeFragmentAcrossDifferentTargetsWithShd005()
    {
        string pkgDir = Path.Combine(_tempDir, "dup-cross-target");
        string snipA = Path.Combine(pkgDir, "client", "shaders", "a.ffx");
        string snipB = Path.Combine(pkgDir, "client", "shaders", "b.ffx");
        Directory.CreateDirectory(Path.GetDirectoryName(snipA)!);

        const string body = "FRAGMENT my_boss_Glow\n{{\n    out_color = in_color;\n}}\n";
        File.WriteAllBytes(snipA, ClientTextEncoding.EncodeUtf16LeBomCrlf(body));
        File.WriteAllBytes(snipB, ClientTextEncoding.EncodeUtf16LeBomCrlf(body));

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
                    ["shaders/renderer/nodes/a.ffx"] = ["shaders/a.ffx"],
                    ["shaders/renderer/nodes/b.ffx"] = ["shaders/b.ffx"],
                },
            },
        };
        File.WriteAllText(Path.Combine(pkgDir, "mod.json"), manifest.ToJson());

        ValidationReport report = DualModPackageValidator.ValidatePackageDirectory(pkgDir);
        Assert.False(report.IsValid);
        Assert.Contains(report.Errors, e => e.Code == "SHD005");
    }

    [Fact]
    public void LoadShaderNodesResolvesMixedCasePathsAndSkipsSymlinkedSnippets()
    {
        string root = Path.Combine(_tempDir, "load-shd-root");
        string existingModDir = Path.Combine(root, "Client", "Mods", "foo-bar");
        string existingSnip = Path.Combine(existingModDir, "client", "shaders", "fb.ffx");
        Directory.CreateDirectory(Path.GetDirectoryName(existingSnip)!);
        File.WriteAllBytes(existingSnip, ClientTextEncoding.EncodeUtf16LeBomCrlf(
            "FRAGMENT foo_bar_Tint\n{{\n    out_color = in_color;\n}}\n"));
        File.WriteAllText(Path.Combine(existingModDir, "mod.json"), new DualModManifest
        {
            Id = "foo-bar",
            Name = "Foo Bar",
            Version = "1.0.0",
            CompatibleClientVersions = ["1.0.0"],
            NativeClient = new NativeClientManifest
            {
                ShaderNodes = new Dictionary<string, IReadOnlyList<string>>
                {
                    ["shaders/renderer/nodes/effects.ffx"] = ["shaders/fb.ffx"],
                },
            },
        }.ToJson());

        // Candidate mod stores mixed-case Shaders/Boss_Tint.ffx while manifest declares shaders/boss_tint.ffx.
        string pkgDir = Path.Combine(_tempDir, "load-shd-mixedcase");
        string mixedSnippet = Path.Combine(pkgDir, "client", "Shaders", "Boss_Tint.ffx");
        Directory.CreateDirectory(Path.GetDirectoryName(mixedSnippet)!);
        File.WriteAllBytes(mixedSnippet, ClientTextEncoding.EncodeUtf16LeBomCrlf(
            "FRAGMENT foo_bar_Squat\n{{\n    out_color = in_color;\n}}\n"));
        var candidateManifest = new DualModManifest
        {
            Id = "foo",
            Name = "Foo",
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
        File.WriteAllText(Path.Combine(pkgDir, "mod.json"), candidateManifest.ToJson());

        LeceCacheBridge.BridgeResponse mixedRes = LeceCacheBridge.ValidatePackage(new LeceCacheBridge.BridgeRequest
        {
            Action = "validate-package",
            RootDirectory = root,
            PackageDirectory = pkgDir,
            IncludeStandaloneMods = true,
        });
        Assert.False(mixedRes.Ok);
        Assert.Contains(mixedRes.Conflicts, c => c.Code == "CNF016" && c.Kind == "ShaderNodeNamespace");

        // Verify symlinked snippet is skipped by LoadShaderNodes without reading its external target.
        string outsideFile = Path.Combine(_tempDir, "outside_secret.ffx");
        File.WriteAllBytes(outsideFile, ClientTextEncoding.EncodeUtf16LeBomCrlf(
            "FRAGMENT foo_bar_FromSymlink\n{{\n    out_color = in_color;\n}}\n"));
        string symPkgDir = Path.Combine(_tempDir, "load-shd-symlink");
        string symDir = Path.Combine(symPkgDir, "client", "shaders");
        Directory.CreateDirectory(symDir);
        File.WriteAllText(Path.Combine(symPkgDir, "mod.json"), candidateManifest.ToJson());
        string symPath = Path.Combine(symDir, "boss_tint.ffx");
        try
        {
            File.CreateSymbolicLink(symPath, outsideFile);
        }
        catch (Exception ex) when (OperatingSystem.IsWindows()
            && ex is IOException or UnauthorizedAccessException)
        {
            // Windows without SeCreateSymbolicLinkPrivilege; exercised on Linux/WSL.
            return;
        }

        LeceCacheBridge.BridgeResponse symRes = LeceCacheBridge.ValidatePackage(new LeceCacheBridge.BridgeRequest
        {
            Action = "validate-package",
            RootDirectory = root,
            PackageDirectory = symPkgDir,
            IncludeStandaloneMods = true,
        });
        Assert.False(symRes.Ok);
        Assert.Contains(symRes.Diagnostics, d => d.Code == "PKG005");
        Assert.DoesNotContain(symRes.Conflicts, c => c.Code == "CNF016");
    }

    [Fact]
    public void LoadShaderNodesRejectsCaseInsensitiveCollisionsOnCaseSensitiveFilesystems()
    {
        string fileCollisionPayload = Path.Combine(_tempDir, "case-collision-file", "client");
        string shadersDir = Path.Combine(fileCollisionPayload, "shaders");
        Directory.CreateDirectory(shadersDir);
        string lowerFile = Path.Combine(shadersDir, "boss.ffx");
        string upperFile = Path.Combine(shadersDir, "Boss.ffx");
        File.WriteAllBytes(lowerFile, ClientTextEncoding.EncodeUtf16LeBomCrlf(
            "FRAGMENT my_mod_A\n{{\n    out_color = in_color;\n}}\n"));
        File.WriteAllBytes(upperFile, ClientTextEncoding.EncodeUtf16LeBomCrlf(
            "FRAGMENT my_mod_B\n{{\n    out_color = in_color;\n}}\n"));

        if (Directory.EnumerateFiles(shadersDir).Count() < 2)
        {
            // Case-insensitive filesystem (Windows/macOS default); exercised on Linux/ext4.
            return;
        }

        var manifest = new DualModManifest
        {
            Id = "my-mod",
            Name = "My Mod",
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

        var loadMethod = typeof(DualModPackageValidator).GetMethod(
            "LoadShaderNodes",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;

        var fileTie = Assert.Throws<System.Reflection.TargetInvocationException>(() =>
            loadMethod.Invoke(null, [fileCollisionPayload, manifest]));
        var fileEx = Assert.IsType<InvalidDataException>(fileTie.InnerException);
        Assert.Contains("Ambiguous shader node path", fileEx.Message);

        string dirCollisionPayload = Path.Combine(_tempDir, "case-collision-dir", "client");
        string lowerDir = Path.Combine(dirCollisionPayload, "shaders");
        string upperDir = Path.Combine(dirCollisionPayload, "Shaders");
        Directory.CreateDirectory(lowerDir);
        Directory.CreateDirectory(upperDir);
        File.WriteAllBytes(Path.Combine(lowerDir, "boss.ffx"), ClientTextEncoding.EncodeUtf16LeBomCrlf(
            "FRAGMENT my_mod_A\n{{\n    out_color = in_color;\n}}\n"));
        File.WriteAllBytes(Path.Combine(upperDir, "boss.ffx"), ClientTextEncoding.EncodeUtf16LeBomCrlf(
            "FRAGMENT my_mod_B\n{{\n    out_color = in_color;\n}}\n"));

        var dirTie = Assert.Throws<System.Reflection.TargetInvocationException>(() =>
            loadMethod.Invoke(null, [dirCollisionPayload, manifest]));
        var dirEx = Assert.IsType<InvalidDataException>(dirTie.InnerException);
        Assert.Contains("Ambiguous shader node path", dirEx.Message);
    }

    [Fact]
    public void ValidatePackageRejectsEmptyCaseCollidingSiblingDirOnCaseSensitiveFs()
    {
        string pkgDir = Path.Combine(_tempDir, "empty-dir-collision-pkg");
        string payloadDir = Path.Combine(pkgDir, "client");
        string lowerDir = Path.Combine(payloadDir, "shaders");
        string upperDir = Path.Combine(payloadDir, "Shaders");
        Directory.CreateDirectory(lowerDir);
        Directory.CreateDirectory(upperDir);

        if (Directory.EnumerateDirectories(payloadDir).Count() < 2)
        {
            // Case-insensitive filesystem (Windows/macOS default); exercised on Linux/ext4.
            return;
        }

        File.WriteAllBytes(Path.Combine(lowerDir, "boss.ffx"), ClientTextEncoding.EncodeUtf16LeBomCrlf(
            "FRAGMENT my_mod_Tint\n{{\n    out_color = in_color;\n}}\n"));
        string sharedReplace = Path.Combine(payloadDir, "art", "shared.dds");
        Directory.CreateDirectory(Path.GetDirectoryName(sharedReplace)!);
        File.WriteAllBytes(sharedReplace, [1, 2, 3, 4]);

        var candidateManifest = new DualModManifest
        {
            Id = "my-mod",
            Name = "My Mod",
            Version = "1.0.0",
            CompatibleClientVersions = ["1.0.0"],
            NativeClient = new NativeClientManifest
            {
                Replaces = ["art/shared.dds"],
                ShaderNodes = new Dictionary<string, IReadOnlyList<string>>
                {
                    ["shaders/renderer/nodes/effects.ffx"] = ["shaders/boss.ffx"],
                },
            },
        };
        File.WriteAllText(Path.Combine(pkgDir, "mod.json"), candidateManifest.ToJson());

        ValidationReport report = DualModPackageValidator.ValidatePackageDirectory(pkgDir);
        Assert.False(report.IsValid);
        Assert.NotEmpty(report.Errors);
        Assert.Contains(report.Errors, e => e.Code == "PAY009");
        Assert.Contains(report.Errors, e => e.Code == "SHD003");

        string root = Path.Combine(_tempDir, "empty-dir-collision-root");
        string existingModDir = Path.Combine(root, "Client", "Mods", "other-mod");
        string existingReplace = Path.Combine(existingModDir, "client", "art", "shared.dds");
        Directory.CreateDirectory(Path.GetDirectoryName(existingReplace)!);
        File.WriteAllBytes(existingReplace, [5, 6, 7, 8]);
        File.WriteAllText(Path.Combine(existingModDir, "mod.json"), new DualModManifest
        {
            Id = "other-mod",
            Name = "Other Mod",
            Version = "1.0.0",
            CompatibleClientVersions = ["1.0.0"],
            NativeClient = new NativeClientManifest
            {
                Replaces = ["art/shared.dds"],
            },
        }.ToJson());

        LeceCacheBridge.BridgeResponse res = LeceCacheBridge.ValidatePackage(new LeceCacheBridge.BridgeRequest
        {
            Action = "validate-package",
            RootDirectory = root,
            PackageDirectory = pkgDir,
            IncludeStandaloneMods = true,
        });
        Assert.False(res.Ok);
        Assert.False(string.IsNullOrWhiteSpace(res.Error));
        Assert.Contains(res.Diagnostics, d => d.Code == "PAY009");
        Assert.Contains(res.Diagnostics, d => d.Code == "SHD001");
        Assert.NotEmpty(res.Conflicts);
    }

    [Fact]
    public void ValidatePackageRejectsSymlinkedShaderNodeSnippetUnderSkippedDirectory()
    {
        string outsideFile = Path.Combine(_tempDir, "outside_bin_secret.ffx");
        File.WriteAllBytes(outsideFile, ClientTextEncoding.EncodeUtf16LeBomCrlf(
            "FRAGMENT my_mod_FromBinSymlink\n{{\n    out_color = in_color;\n}}\n"));

        string pkgDir = Path.Combine(_tempDir, "symlink-bin-shd-pkg");
        string binDir = Path.Combine(pkgDir, "client", "shaders", "bin");
        Directory.CreateDirectory(binDir);
        string symPath = Path.Combine(binDir, "boss.ffx");
        try
        {
            File.CreateSymbolicLink(symPath, outsideFile);
        }
        catch (Exception ex) when (OperatingSystem.IsWindows()
            && ex is IOException or UnauthorizedAccessException)
        {
            // Windows without SeCreateSymbolicLinkPrivilege; exercised on Linux/WSL.
            return;
        }

        var manifest = new DualModManifest
        {
            Id = "my-mod",
            Name = "My Mod",
            Version = "1.0.0",
            CompatibleClientVersions = ["1.0.0"],
            NativeClient = new NativeClientManifest
            {
                ShaderNodes = new Dictionary<string, IReadOnlyList<string>>
                {
                    ["shaders/renderer/nodes/effects.ffx"] = ["shaders/bin/boss.ffx"],
                },
            },
        };
        File.WriteAllText(Path.Combine(pkgDir, "mod.json"), manifest.ToJson());

        ValidationReport report = DualModPackageValidator.ValidatePackageDirectory(pkgDir);
        Assert.False(report.IsValid);
        Assert.Contains(report.Errors, e => e.Code == "SHD003");

        string root = Path.Combine(_tempDir, "symlink-bin-shd-root");
        Directory.CreateDirectory(Path.Combine(root, "Client", "Mods"));
        LeceCacheBridge.BridgeResponse res = LeceCacheBridge.ValidatePackage(new LeceCacheBridge.BridgeRequest
        {
            Action = "validate-package",
            RootDirectory = root,
            PackageDirectory = pkgDir,
            IncludeStandaloneMods = true,
        });
        Assert.False(res.Ok);
        Assert.Contains(res.Diagnostics, d => d.Code == "SHD003");
        Assert.Contains(res.Diagnostics, d => d.Code == "SHD001");
    }

    [Fact]
    public void ValidatePackageRejectsFileVsDirectoryCaseCollisionOnCaseSensitiveFs()
    {
        string pkgDir = Path.Combine(_tempDir, "file-dir-collision-pkg");
        string payloadDir = Path.Combine(pkgDir, "client");
        string dirPath = Path.Combine(payloadDir, "Mods", "my-mod", "Foo");
        string filePath = Path.Combine(payloadDir, "Mods", "my-mod", "foo");
        Directory.CreateDirectory(dirPath);

        if (Directory.Exists(filePath))
        {
            // Case-insensitive filesystem (Windows/macOS default); exercised on Linux/ext4.
            return;
        }

        File.WriteAllBytes(filePath, [1, 2, 3, 4]);
        var manifest = new DualModManifest
        {
            Id = "my-mod",
            Name = "My Mod",
            Version = "1.0.0",
            CompatibleClientVersions = ["1.0.0"],
            NativeClient = new NativeClientManifest
            {
                Replaces = ["Mods/my-mod/foo"],
            },
        };
        File.WriteAllText(Path.Combine(pkgDir, "mod.json"), manifest.ToJson());

        ValidationReport report = DualModPackageValidator.ValidatePackageDirectory(pkgDir);
        Assert.False(report.IsValid);
        Assert.Contains(report.Errors, e => e.Code == "PAY009"
            && e.Message.Contains("collides with a payload directory", StringComparison.Ordinal));
    }

    [Fact]
    public void ValidatorReportsShd004BeforeShd005ForDuplicateUnprefixedBlocks()
    {
        string pkgDir = Path.Combine(_tempDir, "shd004-before-shd005");
        string snippetPath = Path.Combine(pkgDir, "client", "shaders", "dup_unprefixed.ffx");
        Directory.CreateDirectory(Path.GetDirectoryName(snippetPath)!);

        File.WriteAllBytes(snippetPath, ClientTextEncoding.EncodeUtf16LeBomCrlf("""
            FRAGMENT BadPrefix
            {{
                out_color = in_color;
            }}
            FRAGMENT BadPrefix
            {{
                out_color = in_color;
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
                    ["shaders/renderer/nodes/effects.ffx"] = ["shaders/dup_unprefixed.ffx"],
                },
            },
        };
        File.WriteAllText(Path.Combine(pkgDir, "mod.json"), manifest.ToJson());

        ValidationReport report = DualModPackageValidator.ValidatePackageDirectory(pkgDir);
        Assert.False(report.IsValid);
        Assert.Equal(["SHD004", "SHD004", "SHD005"], report.Errors.Select(e => e.Code).ToArray());
    }

    [Fact]
    public void LeceCacheBridgeRejectsSymlinkedShaderNodeWithoutFallingBackToShadowedCopy()
    {
        string root = Path.Combine(_tempDir, "bridge-symlink-shadow-root");
        string stockDir = Path.Combine(root, "Stock", "shaders", "renderer", "nodes");
        Directory.CreateDirectory(stockDir);
        File.WriteAllBytes(
            Path.Combine(stockDir, "effects.ffx"),
            ClientTextEncoding.EncodeUtf16LeBomCrlf("FRAGMENT StockA\n{{\n    out_color = in_color;\n}}\n"));

        string outsideFile = Path.Combine(_tempDir, "outside_shader_secret.ffx");
        File.WriteAllBytes(
            outsideFile,
            ClientTextEncoding.EncodeUtf16LeBomCrlf("FRAGMENT sym_mod_Outside\n{{\n    out_color = in_color;\n}}\n"));

        string modDir = Path.Combine(root, "Client", "Mods", "sym-mod");
        string filesShaderDir = Path.Combine(modDir, "files", "shaders");
        string shadowedShaderDir = Path.Combine(modDir, "client", "shaders");
        Directory.CreateDirectory(filesShaderDir);
        Directory.CreateDirectory(shadowedShaderDir);

        // Place a valid shadowed copy in modDir/client/shaders/glow.ffx so a fallback would succeed silently.
        File.WriteAllBytes(
            Path.Combine(shadowedShaderDir, "glow.ffx"),
            ClientTextEncoding.EncodeUtf16LeBomCrlf("FRAGMENT sym_mod_Shadowed\n{{\n    out_color = in_color;\n}}\n"));

        string symlinkPath = Path.Combine(filesShaderDir, "glow.ffx");
        try
        {
            File.CreateSymbolicLink(symlinkPath, outsideFile);
        }
        catch (Exception ex) when (OperatingSystem.IsWindows()
            && ex is IOException or UnauthorizedAccessException)
        {
            // Windows without SeCreateSymbolicLinkPrivilege; exercised on Linux/WSL.
            return;
        }

        var manifest = new DualModManifest
        {
            Id = "sym-mod",
            Name = "Symlink Mod",
            Version = "1.0.0",
            CompatibleClientVersions = ["1.0.0"],
            NativeClient = new NativeClientManifest
            {
                PayloadDir = "client",
                ShaderNodes = new Dictionary<string, IReadOnlyList<string>>
                {
                    ["shaders/renderer/nodes/effects.ffx"] = ["shaders/glow.ffx"],
                },
            },
        };
        File.WriteAllText(Path.Combine(modDir, "mod.json"), manifest.ToJson());

        LeceCacheBridge.BridgeResponse res = LeceCacheBridge.RebuildCache(new LeceCacheBridge.BridgeRequest
        {
            Action = "rebuild-cache",
            ClientDirectory = Path.Combine(root, "Stock"),
            ModsDirectory = Path.Combine(root, "Client", "Mods"),
            StockClientDirectory = Path.Combine(root, "Stock"),
        });

        Assert.False(res.Ok);
        Assert.Contains("symbolic link or junction", res.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("declares missing shaderNodes snippet", res.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // Also verify a dangling symlink at modDir/client is rejected as a symlink by IsPhysicalUnderRoot.
        string danglingRoot = Path.Combine(_tempDir, "bridge-dangling-client-root");
        string danglingStockDir = Path.Combine(danglingRoot, "Stock", "shaders", "renderer", "nodes");
        Directory.CreateDirectory(danglingStockDir);
        File.WriteAllBytes(
            Path.Combine(danglingStockDir, "effects.ffx"),
            ClientTextEncoding.EncodeUtf16LeBomCrlf("FRAGMENT StockA\n{{\n    out_color = in_color;\n}}\n"));

        string danglingModDir = Path.Combine(danglingRoot, "Client", "Mods", "dangling-mod");
        Directory.CreateDirectory(danglingModDir);
        Directory.CreateSymbolicLink(
            Path.Combine(danglingModDir, "client"),
            Path.Combine(_tempDir, "nonexistent_target_dir"));
        File.WriteAllText(Path.Combine(danglingModDir, "mod.json"), new DualModManifest
        {
            Id = "dangling-mod",
            Name = "Dangling Mod",
            Version = "1.0.0",
            CompatibleClientVersions = ["1.0.0"],
            NativeClient = new NativeClientManifest
            {
                PayloadDir = "client",
                ShaderNodes = new Dictionary<string, IReadOnlyList<string>>
                {
                    ["shaders/renderer/nodes/effects.ffx"] = ["shaders/glow.ffx"],
                },
            },
        }.ToJson());

        LeceCacheBridge.BridgeResponse danglingRes = LeceCacheBridge.RebuildCache(new LeceCacheBridge.BridgeRequest
        {
            Action = "rebuild-cache",
            ClientDirectory = Path.Combine(danglingRoot, "Stock"),
            ModsDirectory = Path.Combine(danglingRoot, "Client", "Mods"),
            StockClientDirectory = Path.Combine(danglingRoot, "Stock"),
        });

        Assert.False(danglingRes.Ok);
        Assert.Contains("symbolic link or junction", danglingRes.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }
}
