using System.Text;
using System.Text.Json;
using LocalExile.Client.AssetPipeline.Text;
using LocalExile.Client.AssetPipeline.Vfx;
using LocalExile.Client.Sdk.Engine;
using Xunit;

namespace LocalExile.Client.AssetPipeline.Tests;

public sealed class LiveEffectsAssetTests
{
    private const string SampleStockFfx = """
        DECLARATIONS base_helpers
        {{
            float3 HelperTint(float3 c) { return c; }
        }}

        FRAGMENT StockTint
            cost: cheap
            in float3 in_color
            out float3 out_color
        {{
            out_color = HelperTint(in_color);
        }}
        """;

    [Theory]
    [InlineData("shaders/renderer/nodes/effects.ffx")]
    [InlineData("Metadata/Effects/Mods/my-mod/glow.fxgraph")]
    [InlineData("SHADERS/RENDERER/NODES/CUSTOM.FFX")]
    public void ClientTextEncodingTreatsFfxAndFxGraphAsUtf16LeBomCrlf(string virtualPath)
    {
        Assert.True(ClientTextEncoding.RequiresUtf16LeBomCrlf(virtualPath));
        Assert.False(ClientTextEncoding.RequiresUtf16LeNoBomCrlf(virtualPath));

        byte[] encoded = ClientTextEncoding.EncodeTextForPath(virtualPath, "line1\nline2\n");
        Assert.True(encoded.Length >= 2);
        Assert.Equal(0xFF, encoded[0]);
        Assert.Equal(0xFE, encoded[1]);
        Assert.Equal("line1\r\nline2\r\n", ClientTextEncoding.DecodeText(encoded));

        (byte[] patchedBytes, bool hasBom) = TextAssetPatcher.EncodeForPoEPath(virtualPath, "a\nb");
        Assert.True(hasBom);
        Assert.Equal(0xFF, patchedBytes[0]);
        Assert.Equal(0xFE, patchedBytes[1]);
    }

    [Fact]
    public void ShaderNodeMergerAppendsDeclarationsAndFragmentsWithUtf16Bom()
    {
        byte[] stockBytes = ClientTextEncoding.EncodeUtf16LeBomCrlf(SampleStockFfx);
        const string snippet = """
            DECLARATIONS my_boss_helpers
            {{
                float3 BossScale(float3 c) { return c * 2.0f; }
            }}

            FRAGMENT my_boss_GlowTint
                cost: cheap
                in float3 in_color
                out float3 out_color
            {{
                out_color = BossScale(in_color);
            }}
            """;

        ShaderNodeMergeResult result = ShaderNodeMerger.Merge(
            "Shaders/Renderer/Nodes/Effects.ffx",
            stockBytes,
            [new ShaderNodeSnippet("my-boss", "shaders/renderer/nodes/effects.ffx", "snippets/boss.ffx", snippet)]);

        Assert.Equal("shaders/renderer/nodes/effects.ffx", result.TargetPath);
        Assert.Equal(0xFF, result.EncodedBytes[0]);
        Assert.Equal(0xFE, result.EncodedBytes[1]);
        Assert.Contains("StockTint", result.StockFragments);
        Assert.Equal(["my_boss_GlowTint"], result.AddedFragments);
        Assert.Equal(["my_boss_helpers"], result.AddedDeclarations);

        string mergedText = ClientTextEncoding.DecodeText(result.EncodedBytes);
        Assert.Contains("FRAGMENT StockTint", mergedText);
        Assert.Contains("FRAGMENT my_boss_GlowTint", mergedText);
        Assert.Contains("\r\n", mergedText);
    }

    [Fact]
    public void ShaderNodeMergerRejectsMissingModPrefix()
    {
        byte[] stockBytes = ClientTextEncoding.EncodeUtf16LeBomCrlf(SampleStockFfx);
        const string badSnippet = """
            FRAGMENT UnprefixedNode
                cost: cheap
                in float3 in_color
                out float3 out_color
            {{
                out_color = in_color;
            }}
            """;

        InvalidDataException ex = Assert.Throws<InvalidDataException>(() =>
            ShaderNodeMerger.Merge(
                "shaders/renderer/nodes/effects.ffx",
                stockBytes,
                [new ShaderNodeSnippet("my-boss", "shaders/renderer/nodes/effects.ffx", "bad.ffx", badSnippet)]));

        Assert.Contains("my_boss_", ex.Message);
        Assert.Contains("UnprefixedNode", ex.Message);
    }

    [Fact]
    public void ShaderNodeMergerRejectsDuplicateFragmentsAcrossMods()
    {
        byte[] stockBytes = ClientTextEncoding.EncodeUtf16LeBomCrlf(SampleStockFfx);
        const string snippetA = """
            FRAGMENT my_boss_Shared
            {{
                out_color = in_color;
            }}
            """;
        const string snippetB = """
            FRAGMENT my_boss_Shared
            {{
                out_color = in_color * 2.0f;
            }}
            """;

        InvalidDataException ex = Assert.Throws<InvalidDataException>(() =>
            ShaderNodeMerger.Merge(
                "shaders/renderer/nodes/effects.ffx",
                stockBytes,
                [
                    new ShaderNodeSnippet("my-boss", "shaders/renderer/nodes/effects.ffx", "a.ffx", snippetA),
                    new ShaderNodeSnippet("my-boss", "shaders/renderer/nodes/effects.ffx", "b.ffx", snippetB),
                ]));

        Assert.Contains("Duplicate FRAGMENT 'my_boss_Shared'", ex.Message);
    }

    [Fact]
    public void ShaderNodeMergerRejectsModifyingStockNodesAndNonBlockContent()
    {
        byte[] stockBytes = ClientTextEncoding.EncodeUtf16LeBomCrlf(SampleStockFfx);
        const string overrideStock = """
            FRAGMENT StockTint
            {{
                out_color = float3(0, 0, 0);
            }}
            """;

        InvalidDataException ex1 = Assert.Throws<InvalidDataException>(() =>
            ShaderNodeMerger.Merge(
                "shaders/renderer/nodes/effects.ffx",
                stockBytes,
                [new ShaderNodeSnippet("StockTint", "shaders/renderer/nodes/effects.ffx", "override.ffx", overrideStock)]));
        Assert.Contains("StockTint", ex1.Message);

        InvalidDataException ex2 = Assert.Throws<InvalidDataException>(() =>
            ShaderNodeMerger.Merge(
                "shaders/renderer/nodes/effects.ffx",
                stockBytes,
                [new ShaderNodeSnippet("my-mod", "shaders/renderer/nodes/effects.ffx", "delete.ffx", "DELETE StockTint")]));
        Assert.Contains("only 'DECLARATIONS <Name>' and 'FRAGMENT <Name>' blocks are allowed", ex2.Message);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    public void PetGpuEmittersRoundTripsTypedV4AndV5(int version)
    {
        var gpuDoc = new GpuEmittersDocument(
        [
            new GpuEmitterDefinition(
                UpdateMaterial: "Metadata/Effects/Mods/my-mod/update.mat",
                RenderPasses:
                [
                    new GpuRenderPass("Metadata/Effects/Mods/my-mod/render.mat", "Old_Velocity_Camera"),
                ])
            {
                EmitterDurationMin = 0.2,
                EmitterDurationMax = 0.8,
                ParticleDurationMin = 0.5,
                ParticleDurationMax = 1.5,
                CountType = "PPS",
                IsContinuous = true,
                EmitBurst = 10.0,
                BoundingSize = 400.0,
                Interval = new GpuEmitterInterval(0.5, 0.75, 0.0, 0.0, 0.0, 0.0),
                ParticlesPerSecond = new GpuCurve(2.0, [new GpuCurvePoint(0.0, 15.0), new GpuCurvePoint(1.0, 30.0)]),
                ExtraFields = new Dictionary<string, JsonElement>
                {
                    ["culling_prio"] = JsonSerializer.SerializeToElement("Gameplay"),
                },
            },
        ]);

        string gpuJson = VfxAssetParser.SerializeGpuEmitters(gpuDoc);
        byte[] petBytes = VfxAssetParser.WritePet(new PetDocument(version, []) { GpuJson = gpuJson });

        VfxValidationResult validation = VfxAssetParser.ValidatePet(petBytes);
        Assert.True(validation.IsValid, string.Join(" | ", validation.Errors));
        Assert.Contains("Metadata/Effects/Mods/my-mod/update.mat", validation.ReferencedMaterials);
        Assert.Contains("Metadata/Effects/Mods/my-mod/render.mat", validation.ReferencedMaterials);

        PetDocument parsedPet = VfxAssetParser.ParsePet(petBytes);
        Assert.Equal(version, parsedPet.Version);

        GpuEmittersDocument? parsedGpu = parsedPet.ParseGpuEmitters();
        Assert.NotNull(parsedGpu);
        GpuEmitterDefinition em = Assert.Single(parsedGpu.Emitters);
        Assert.Equal("Metadata/Effects/Mods/my-mod/update.mat", em.UpdateMaterial);
        Assert.Equal("Old_Velocity_Camera", Assert.Single(em.RenderPasses).FaceLock);
        Assert.Equal(2, em.ParticlesPerSecond!.Points.Count);
        Assert.Equal("Gameplay", em.ExtraFields!["culling_prio"].GetString());
    }

    [Fact]
    public void PetGpuEmittersRejectsInvalidEmitterFields()
    {
        const string badJson = """
            {
              "gpu_emitters": [
                {
                  "emitter_duration_min": 2.0,
                  "emitter_duration_max": 1.0,
                  "update_material": "",
                  "render_passes": [
                    { "render_material": "" }
                  ]
                }
              ]
            }
            """;

        byte[] bytes = VfxAssetParser.WritePet(new PetDocument(5, []) { GpuJson = badJson });
        VfxValidationResult result = VfxAssetParser.ValidatePet(bytes);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("invalid emitter duration range"));
        Assert.Contains(result.Errors, e => e.Contains("missing required 'update_material'"));
        Assert.Contains(result.Errors, e => e.Contains("missing required 'render_material'"));
    }

    private static readonly double[] IntensityParamValues = [1.0, 2.0];

    [Fact]
    public void FxGraphRoundTripsAndValidatesNodesLinksAndAssets()
    {
        var graph = new FxGraphDocument(
            Version: 3,
            ShaderGroup: ["Material"],
            Nodes:
            [
                new FxGraphNode("InputAlbedoColor", 0, "PreLighting", [800, 20]),
                new FxGraphNode(
                    "my_boss_Tint",
                    0,
                    null,
                    [1050, 20],
                    [
                        new FxGraphParameter(JsonSerializer.SerializeToElement("Metadata/Effects/Mods/my-boss/tex.dds")),
                        new FxGraphParameter(JsonSerializer.SerializeToElement("Metadata/Effects/Mods/my-boss/sub.mat")),
                    ]),
                new FxGraphNode("AlbedoColor", 0, "PreLighting", [1300, 20]),
            ],
            Links:
            [
                new FxGraphLink(
                    new FxGraphEndpoint("InputAlbedoColor", 0, "PreLighting", "output", "xyz"),
                    new FxGraphEndpoint("my_boss_Tint", 0, null, "in_color")),
                new FxGraphLink(
                    new FxGraphEndpoint("my_boss_Tint", 0, null, "out_color"),
                    new FxGraphEndpoint("AlbedoColor", 0, "PreLighting", "input", "xyz")),
            ],
            CustomParameters: new Dictionary<string, JsonElement>
            {
                ["intensity"] = JsonSerializer.SerializeToElement(IntensityParamValues),
            });

        byte[] bytes = FxGraphParser.Write(graph);
        Assert.Equal(0xFF, bytes[0]);
        Assert.Equal(0xFE, bytes[1]);

        FxGraphValidationResult ok = FxGraphParser.Validate(bytes, new FxGraphValidationOptions(
            KnownNodeTypes: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "my_boss_Tint" },
            MaterialExists: m => m.EndsWith("sub.mat", StringComparison.OrdinalIgnoreCase),
            TextureExists: t => t.EndsWith("tex.dds", StringComparison.OrdinalIgnoreCase)));
        Assert.True(ok.IsValid, string.Join(" | ", ok.Errors));
        Assert.Contains("Metadata/Effects/Mods/my-boss/sub.mat", ok.ReferencedMaterials);
        Assert.Contains("Metadata/Effects/Mods/my-boss/tex.dds", ok.ReferencedTextures);

        FxGraphValidationResult bad = FxGraphParser.Validate(bytes, new FxGraphValidationOptions(
            KnownNodeTypes: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            MaterialExists: _ => false,
            TextureExists: _ => false));
        Assert.False(bad.IsValid);
        Assert.Contains(bad.Errors, e => e.Contains("my_boss_Tint") && e.Contains("unknown"));
        Assert.Contains(bad.Errors, e => e.Contains("missing material"));
        Assert.Contains(bad.Errors, e => e.Contains("missing texture"));
    }

    [Fact]
    public void FxGraphValidatorDetectsBrokenLinks()
    {
        var graph = new FxGraphDocument(
            Version: 3,
            ShaderGroup: ["Material"],
            Nodes: [new FxGraphNode("AlbedoColor", 0, "PreLighting")],
            Links:
            [
                new FxGraphLink(
                    new FxGraphEndpoint("DoesNotExist", 0, null, "output"),
                    new FxGraphEndpoint("AlbedoColor", 0, "PreLighting", "input", Socket: -1)),
            ]);

        FxGraphValidationResult result = FxGraphParser.ValidateDocument(graph);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("DoesNotExist"));
        Assert.Contains(result.Errors, e => e.Contains("negative socket index"));
    }

    [Fact]
    public void NeutralVfxBuilderGeneratesAndValidatesAllAssets()
    {
        var spec = new NeutralVfxSpec
        {
            Name = "boss_beam",
            NamespaceRoot = "Metadata/Effects/Mods/my-boss/beam",
            PetVersion = 5,
            Emitters =
            [
                new NeutralEmitterSpec
                {
                    Name = "embers",
                    EmitterDurationMin = 0.25,
                    EmitterDurationMax = 0.75,
                    ParticleDurationMin = 0.5,
                    ParticleDurationMax = 1.5,
                    RateCurve = [new(0.0, 12.0), new(1.0, 24.0)],
                    Forces = new NeutralForcesSpec(Gravity: -9.8, Drag: 0.2, CurlNoiseStrength: 1.5),
                    Flipbook = new NeutralFlipbookSpec(
                        TexturePath: "Metadata/Effects/Mods/my-boss/beam/smoke.dds",
                        Rows: 8,
                        Columns: 8,
                        MotionVectors: true,
                        MotionVectorTexturePath: "Metadata/Effects/Mods/my-boss/beam/smoke_mv.dds"),
                },
            ],
            Trails =
            [
                new NeutralTrailSpec { Name = "ribbon", Width = 14.0, Lifetime = 0.35, Segments = 20 },
            ],
            Graph = new NeutralGraphSpec
            {
                ShaderGroup = ["Material"],
                CustomNodeType = "my_boss_BeamTint",
                CustomParameters = new Dictionary<string, double[]>
                {
                    ["phase"] = [0.0, 1.0],
                },
            },
        };

        NeutralVfxBuildResult built = NeutralVfxBuilder.Build(
            spec,
            knownNodeTypes: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "my_boss_BeamTint" });

        Assert.True(built.PetValidation.IsValid);
        Assert.NotNull(built.GraphValidation);
        Assert.True(built.GraphValidation.IsValid);
        Assert.NotNull(built.TrailValidation);
        Assert.True(built.TrailValidation.IsValid);
        Assert.Contains(built.PetVirtualPath, built.Files.Keys);
        Assert.Contains(built.GraphVirtualPath!, built.Files.Keys);
        Assert.Contains(built.TrailVirtualPath!, built.Files.Keys);

        // .mat file must be BOM-less UTF-16LE
        string matKey = built.Files.Keys.First(k => k.EndsWith(".mat", StringComparison.OrdinalIgnoreCase));
        byte[] matBytes = built.Files[matKey];
        Assert.False(matBytes[0] == 0xFF && matBytes[1] == 0xFE);
    }

    [Theory]
    [InlineData("shaders/renderer/nodes/./effects.ffx")]
    [InlineData("shaders/renderer/nodes//effects.ffx")]
    [InlineData("shaders/renderer/nodes/.ffx")]
    [InlineData("shaders/renderer/nodes/../effects.ffx")]
    public void ShaderNodeMergerRejectsNonCanonicalTargetPaths(string targetPath)
    {
        Assert.False(ShaderNodeMerger.IsValidTargetNodePath(targetPath));
    }

    [Fact]
    public void ShaderNodeMergerRejectsTrailingDirectivesAfterClosingBraces()
    {
        byte[] stockBytes = ClientTextEncoding.EncodeUtf16LeBomCrlf(SampleStockFfx);
        const string injected = """
            FRAGMENT my_boss_A
            {{
                out_color = in_color;
            }} FRAGMENT StockTint {{ out_color = float3(0, 0, 0); }}
            """;

        Assert.Throws<InvalidDataException>(() =>
            ShaderNodeMerger.Merge(
                "shaders/renderer/nodes/effects.ffx",
                stockBytes,
                [new ShaderNodeSnippet("my-boss", "shaders/renderer/nodes/effects.ffx", "inject.ffx", injected)]));

        const string deleted = """
            FRAGMENT my_boss_A
            {{
                out_color = in_color;
            }} DELETE StockTint
            """;

        Assert.Throws<InvalidDataException>(() =>
            ShaderNodeMerger.Merge(
                "shaders/renderer/nodes/effects.ffx",
                stockBytes,
                [new ShaderNodeSnippet("my-boss", "shaders/renderer/nodes/effects.ffx", "del.ffx", deleted)]));
    }

    [Fact]
    public void ShaderNodeMergerCarriesBlockCommentAcrossClosingLineAndHandlesNestedBracesAndLiterals()
    {
        byte[] stockBytes = ClientTextEncoding.EncodeUtf16LeBomCrlf(SampleStockFfx);
        const string snippet = """
            FRAGMENT my_boss_Nested
            {{
                const char* s = "}} // /* not a comment";
                const char c = '}';
                // nested {{ }} pair inside block
                if (1) {{ out_color = in_color; }}
            }} /* trailing comment
            still commented out */
            FRAGMENT my_boss_AfterComment
            {{
                out_color = in_color * 2.0f;
            }}
            """;

        ShaderNodeMergeResult merged = ShaderNodeMerger.Merge(
            "shaders/renderer/nodes/effects.ffx",
            stockBytes,
            [new ShaderNodeSnippet("my-boss", "shaders/renderer/nodes/effects.ffx", "nested.ffx", snippet)]);

        Assert.Equal(["my_boss_Nested", "my_boss_AfterComment"], merged.AddedFragments);
    }

    [Fact]
    public void ShaderNodeMergerRejectsUnprefixedDeclarations()
    {
        byte[] stockBytes = ClientTextEncoding.EncodeUtf16LeBomCrlf(SampleStockFfx);
        const string snippet = """
            DECLARATIONS helpers
            {{
                float3 Help(float3 c) { return c; }
            }}
            """;

        InvalidDataException ex = Assert.Throws<InvalidDataException>(() =>
            ShaderNodeMerger.Merge(
                "shaders/renderer/nodes/effects.ffx",
                stockBytes,
                [new ShaderNodeSnippet("my-boss", "shaders/renderer/nodes/effects.ffx", "decl.ffx", snippet)]));

        Assert.Contains("DECLARATIONS 'helpers'", ex.Message);
        Assert.Contains("my_boss_", ex.Message);
    }

    [Fact]
    public void PetGpuEmittersValidationHandlesMalformedTypesOverflowNaNAndSparseBlocks()
    {
        const string badNumericJson = """
            {
              "gpu_emitters": [
                {
                  "group_size": 1.5,
                  "particles_count_min": 5,
                  "particles_count_max": 2,
                  "update_material": "a/u.mat"
                }
              ]
            }
            """;
        VfxValidationResult badNum = VfxAssetParser.ValidatePet(
            VfxAssetParser.WritePet(new PetDocument(5, []) { GpuJson = badNumericJson }));
        Assert.False(badNum.IsValid);

        const string overflowJson = """
            {
              "gpu_emitters": [
                { "group_size": 999999999999, "update_material": "a/u.mat" }
              ]
            }
            """;
        VfxValidationResult overflow = VfxAssetParser.ValidatePet(
            VfxAssetParser.WritePet(new PetDocument(5, []) { GpuJson = overflowJson }));
        Assert.False(overflow.IsValid);

        const string invertedCountJson = """
            {
              "gpu_emitters": [
                { "particles_count_min": 5, "particles_count_max": 2, "update_material": "a/u.mat" }
              ]
            }
            """;
        VfxValidationResult invertedCount = VfxAssetParser.ValidatePet(
            VfxAssetParser.WritePet(new PetDocument(5, []) { GpuJson = invertedCountJson }));
        Assert.False(invertedCount.IsValid);
        Assert.Contains(invertedCount.Errors, e => e.Contains("particles_count"));

        const string badPassJson = """
            {
              "gpu_emitters": [
                { "update_material": "a/u.mat", "render_passes": [ "not-an-object" ] }
              ]
            }
            """;
        VfxValidationResult badPass = VfxAssetParser.ValidatePet(
            VfxAssetParser.WritePet(new PetDocument(5, []) { GpuJson = badPassJson }));
        Assert.False(badPass.IsValid);

        const string badPointJson = """
            {
              "gpu_emitters": [
                { "update_material": "a/u.mat", "particles_per_second": { "points": [ 42 ] } }
              ]
            }
            """;
        VfxValidationResult badPoint = VfxAssetParser.ValidatePet(
            VfxAssetParser.WritePet(new PetDocument(5, []) { GpuJson = badPointJson }));
        Assert.False(badPoint.IsValid);

        const string sparseJson = """
            { "gpu_emitters": [ { "name": "minimal" } ] }
            """;
        VfxValidationResult sparse = VfxAssetParser.ValidatePet(
            VfxAssetParser.WritePet(new PetDocument(5, []) { GpuJson = sparseJson }));
        Assert.True(sparse.IsValid, string.Join(" | ", sparse.Errors));
        Assert.Contains(sparse.Warnings, w => w.Contains("omits 'update_material'"));
    }

    [Fact]
    public void FxGraphValidatorRejectsWrongTypedFields()
    {
        const string badParamJson = """
            {
              "version": 3,
              "shader_group": ["Material"],
              "nodes": [ { "type": "AlbedoColor", "parameters": [ "not-an-object" ] } ],
              "links": []
            }
            """;
        Assert.False(FxGraphParser.Validate(ClientTextEncoding.EncodeUtf16LeBomCrlf(badParamJson)).IsValid);

        const string badPosJson = """
            {
              "version": 3,
              "shader_group": ["Material"],
              "nodes": [ { "type": "AlbedoColor", "ui_position": [ "bad", 10 ] } ],
              "links": []
            }
            """;
        Assert.False(FxGraphParser.Validate(ClientTextEncoding.EncodeUtf16LeBomCrlf(badPosJson)).IsValid);

        const string badVersionJson = """
            {
              "version": 1.5,
              "shader_group": ["Material"],
              "nodes": [],
              "links": []
            }
            """;
        Assert.False(FxGraphParser.Validate(ClientTextEncoding.EncodeUtf16LeBomCrlf(badVersionJson)).IsValid);
    }

    [Fact]
    public void NeutralVfxBuilderRejectsTraversalNonFiniteAndMaterialInjection()
    {
        Assert.Throws<ArgumentException>(() => NeutralVfxBuilder.Build(new NeutralVfxSpec
        {
            Name = "../../evil",
            NamespaceRoot = "Metadata/Effects/Mods/my-boss",
            Emitters = [new NeutralEmitterSpec()],
        }));

        Assert.Throws<ArgumentException>(() => NeutralVfxBuilder.Build(new NeutralVfxSpec
        {
            Name = "safe",
            NamespaceRoot = "Metadata/../../escape",
            Emitters = [new NeutralEmitterSpec()],
        }));

        Assert.Throws<ArgumentException>(() => NeutralVfxBuilder.Build(new NeutralVfxSpec
        {
            Name = "safe",
            NamespaceRoot = "Metadata/Effects/Mods/my-boss",
            Emitters = [new NeutralEmitterSpec { Name = "../bad" }],
        }));

        Assert.Throws<ArgumentException>(() => NeutralVfxBuilder.Build(new NeutralVfxSpec
        {
            Name = "safe",
            NamespaceRoot = "Metadata/Effects/Mods/my-boss",
            Emitters = [new NeutralEmitterSpec { EmitterDurationMin = double.NaN }],
        }));

        Assert.Throws<ArgumentException>(() => NeutralVfxBuilder.Build(new NeutralVfxSpec
        {
            Name = "safe",
            NamespaceRoot = "Metadata/Effects/Mods/my-boss",
            Emitters = [new NeutralEmitterSpec { EmitterDurationMax = double.PositiveInfinity }],
        }));

        Assert.Throws<ArgumentException>(() => NeutralVfxBuilder.Build(new NeutralVfxSpec
        {
            Name = "safe",
            NamespaceRoot = "Metadata/Effects/Mods/my-boss",
            Emitters =
            [
                new NeutralEmitterSpec
                {
                    Flipbook = new NeutralFlipbookSpec("tex.dds\"\ninjected \"bad"),
                },
            ],
        }));

        var escapedResult = new NeutralVfxBuildResult(
            new Dictionary<string, byte[]> { ["../escape.pet"] = [1, 2, 3] },
            "../escape.pet",
            null,
            null,
            new VfxValidationResult(true, "pet", [], [], []),
            null,
            null);
        string tempOut = Path.Combine(Path.GetTempPath(), $"lece-nvfx-{Guid.NewGuid():N}");
        try
        {
            Assert.Throws<InvalidDataException>(() => NeutralVfxBuilder.WriteToDirectory(escapedResult, tempOut));
        }
        finally
        {
            if (Directory.Exists(tempOut)) Directory.Delete(tempOut, recursive: true);
        }
    }
}
