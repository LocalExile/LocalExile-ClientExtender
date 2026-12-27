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
}
