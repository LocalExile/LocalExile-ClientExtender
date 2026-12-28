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
                [
                    new ShaderNodeSnippet(
                        "StockTint",
                        "shaders/renderer/nodes/effects.ffx",
                        "override.ffx",
                        overrideStock),
                ]));
        Assert.Contains("StockTint", ex1.Message);

        InvalidDataException ex2 = Assert.Throws<InvalidDataException>(() =>
            ShaderNodeMerger.Merge(
                "shaders/renderer/nodes/effects.ffx",
                stockBytes,
                [
                    new ShaderNodeSnippet(
                        "my-mod",
                        "shaders/renderer/nodes/effects.ffx",
                        "delete.ffx",
                        "DELETE StockTint"),
                ]));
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
                        new FxGraphParameter(
                            JsonSerializer.SerializeToElement("Metadata/Effects/Mods/my-boss/tex.dds")),
                        new FxGraphParameter(
                            JsonSerializer.SerializeToElement("Metadata/Effects/Mods/my-boss/sub.mat")),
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
    public void ShaderNodeMergerHandlesAdjacentClosingBracesNestedBracesAndSingleLineComments()
    {
        byte[] stockBytes = ClientTextEncoding.EncodeUtf16LeBomCrlf(SampleStockFfx);
        const string snippet = """
            FRAGMENT my_boss_Nested
            {{
                const char* s = "}} // /* not a comment";
                const char c = '}';
                if (1) { if (2) { out_color = in_color; }}
                if (1) {{ out_color = in_color; }}
            }} /* closed trailing comment */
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
    public void ShaderNodeMergerRejectsUnclosedBlockCommentsAfterClosingBracesAndAtEof()
    {
        byte[] stockBytes = ClientTextEncoding.EncodeUtf16LeBomCrlf(SampleStockFfx);
        const string unclosedAfterClose = """
            FRAGMENT my_boss_Poison
            {{
                out_color = in_color;
            }} /* unclosed across block boundary
            still commented */
            FRAGMENT my_boss_Next
            {{
                out_color = in_color;
            }}
            """;

        InvalidDataException ex1 = Assert.Throws<InvalidDataException>(() =>
            ShaderNodeMerger.Merge(
                "shaders/renderer/nodes/effects.ffx",
                stockBytes,
                [new ShaderNodeSnippet("my-boss", "shaders/renderer/nodes/effects.ffx", "p.ffx", unclosedAfterClose)]));
        Assert.Contains("unclosed '/*' block comment", ex1.Message);

        const string unclosedAtEof = """
            FRAGMENT my_boss_Good
            {{
                out_color = in_color;
            }}
            /* unclosed at eof
            """;

        InvalidDataException ex2 = Assert.Throws<InvalidDataException>(() =>
            ShaderNodeMerger.Merge(
                "shaders/renderer/nodes/effects.ffx",
                stockBytes,
                [new ShaderNodeSnippet("my-boss", "shaders/renderer/nodes/effects.ffx", "eof.ffx", unclosedAtEof)]));
        Assert.Contains("unclosed '/*' block comment at end of file", ex2.Message);
    }

    [Fact]
    public void ShaderNodeMergerHandlesDigitLeadingIdsAndRejectsPrefixCollisionsAndSquatting()
    {
        byte[] stockBytes = ClientTextEncoding.EncodeUtf16LeBomCrlf(SampleStockFfx);
        Assert.Equal("_2d_vfx", ShaderNodeMerger.NormalizeModIdPrefix("2d-vfx"));
        Assert.True(ShaderNodeMerger.HasModIdPrefix("_2d_vfx_Glow", "2d-vfx"));

        const string digitSnippet = """
            FRAGMENT _2d_vfx_Glow
            {{
                out_color = in_color;
            }}
            """;
        ShaderNodeMergeResult digitMerged = ShaderNodeMerger.Merge(
            "shaders/renderer/nodes/effects.ffx",
            stockBytes,
            [new ShaderNodeSnippet("2d-vfx", "shaders/renderer/nodes/effects.ffx", "d.ffx", digitSnippet)]);
        Assert.Equal(["_2d_vfx_Glow"], digitMerged.AddedFragments);

        InvalidDataException collisionEx = Assert.Throws<InvalidDataException>(() =>
            ShaderNodeMerger.Merge(
                "shaders/renderer/nodes/effects.ffx",
                stockBytes,
                [
                    new ShaderNodeSnippet(
                        "my-mod", "shaders/renderer/nodes/effects.ffx", "a.ffx",
                        "FRAGMENT my_mod_A\n{{\n    out_color = in_color;\n}}\n"),
                    new ShaderNodeSnippet(
                        "my_mod", "shaders/renderer/nodes/effects.ffx", "b.ffx",
                        "FRAGMENT my_mod_B\n{{\n    out_color = in_color;\n}}\n"),
                ]));
        Assert.Contains("prefix collision", collisionEx.Message);

        InvalidDataException squatEx = Assert.Throws<InvalidDataException>(() =>
            ShaderNodeMerger.Merge(
                "shaders/renderer/nodes/effects.ffx",
                stockBytes,
                [
                    new ShaderNodeSnippet(
                        "foo", "shaders/renderer/nodes/effects.ffx", "a.ffx",
                        "FRAGMENT foo_bar_Tint\n{{\n    out_color = in_color;\n}}\n"),
                    new ShaderNodeSnippet(
                        "foo-bar", "shaders/renderer/nodes/effects.ffx", "b.ffx",
                        "FRAGMENT foo_bar_Glow\n{{\n    out_color = in_color;\n}}\n"),
                ]));
        Assert.Contains("collides with mod 'foo-bar' namespace prefix", squatEx.Message);
    }

    [Fact]
    public void ShaderNodeMergerRejectsStockFragmentDuplicateViaOwnerCheckAndExtractsCaseInsensitively()
    {
        const string stockWithPrefixed = """
            FRAGMENT my_boss_StockExisting
            {{
                out_color = in_color;
            }}
            """;
        byte[] stockBytes = ClientTextEncoding.EncodeUtf16LeBomCrlf(stockWithPrefixed);

        InvalidDataException ex = Assert.Throws<InvalidDataException>(() =>
            ShaderNodeMerger.Merge(
                "shaders/renderer/nodes/effects.ffx",
                stockBytes,
                [new ShaderNodeSnippet(
                    "my-boss", "shaders/renderer/nodes/effects.ffx", "dup.ffx",
                    "FRAGMENT my_boss_StockExisting\n{{\n    out_color = in_color;\n}}\n")]));
        Assert.Contains("cannot modify or duplicate stock FRAGMENT 'my_boss_StockExisting'", ex.Message);

        IReadOnlySet<string> extracted = ShaderNodeMerger.ExtractFragmentNames(stockWithPrefixed);
        Assert.Contains("MY_BOSS_STOCKEXISTING", extracted);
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

    [Fact]
    public void NeutralVfxBuilderNormalizesCasingEmitsTrailMatPreservesFlipbooksAndValidatesFields()
    {
        var spec = new NeutralVfxSpec
        {
            Name = "BossBeam",
            NamespaceRoot = "Metadata/Effects/Mods/MyBoss",
            Emitters =
            [
                new NeutralEmitterSpec
                {
                    Name = "Core",
                    Flipbook = new NeutralFlipbookSpec("art/a.dds"),
                },
                new NeutralEmitterSpec
                {
                    Name = "Sparks",
                    Flipbook = new NeutralFlipbookSpec("art/b.dds"),
                },
            ],
            Trails = [new NeutralTrailSpec { Name = "Ribbon", Segments = 8 }],
            Graph = new NeutralGraphSpec { ShaderGroup = ["Material"] },
        };

        NeutralVfxBuildResult built = NeutralVfxBuilder.Build(spec);
        Assert.Equal("metadata/effects/mods/myboss/bossbeam.pet", built.PetVirtualPath);
        Assert.Equal("metadata/effects/mods/myboss/bossbeam.fxgraph", built.GraphVirtualPath);
        Assert.Equal("metadata/effects/mods/myboss/bossbeam.trl", built.TrailVirtualPath);
        Assert.Contains("metadata/effects/mods/myboss/bossbeam_core_r.mat", built.Files.Keys);
        Assert.Contains("metadata/effects/mods/myboss/bossbeam_sparks_r.mat", built.Files.Keys);
        Assert.Contains("metadata/effects/mods/myboss/bossbeam_r.mat", built.Files.Keys);

        string coreMat = ClientTextEncoding.DecodeText(
            built.Files["metadata/effects/mods/myboss/bossbeam_core_r.mat"]);
        string sparksMat = ClientTextEncoding.DecodeText(
            built.Files["metadata/effects/mods/myboss/bossbeam_sparks_r.mat"]);
        Assert.Contains("art/a.dds", coreMat);
        Assert.Contains("art/b.dds", sparksMat);

        string tempOut = Path.Combine(Path.GetTempPath(), $"lece-nvfx-case-{Guid.NewGuid():N}");
        try
        {
            NeutralVfxBuilder.WriteToDirectory(built, tempOut);
            string expectedPet = Path.Combine(tempOut, Path.Combine(built.PetVirtualPath.Split('/')));
            Assert.True(File.Exists(expectedPet));
        }
        finally
        {
            if (Directory.Exists(tempOut)) Directory.Delete(tempOut, recursive: true);
        }

        // Trail without graph still emits its referenced material
        NeutralVfxBuildResult trailOnly = NeutralVfxBuilder.Build(new NeutralVfxSpec
        {
            Name = "TrailOnly",
            NamespaceRoot = "Metadata/Effects/Mods/MyBoss",
            Trails = [new NeutralTrailSpec { Name = "T1", Segments = 4 }],
        });
        Assert.Contains("metadata/effects/mods/myboss/trailonly_r.mat", trailOnly.Files.Keys);

        // Duplicate emitter names rejected
        Assert.Throws<ArgumentException>(() => NeutralVfxBuilder.Build(new NeutralVfxSpec
        {
            Name = "dup",
            NamespaceRoot = "Metadata/Effects/Mods/MyBoss",
            Emitters = [new NeutralEmitterSpec { Name = "A" }, new NeutralEmitterSpec { Name = "a" }],
        }));

        // Bad TintRgb count rejected
        Assert.Throws<ArgumentException>(() => NeutralVfxBuilder.Build(new NeutralVfxSpec
        {
            Name = "tint",
            NamespaceRoot = "Metadata/Effects/Mods/MyBoss",
            Emitters = [new NeutralEmitterSpec()],
            Graph = new NeutralGraphSpec { TintRgb = [1.0, 0.5] },
        }));

        // Non-positive trail segments rejected
        Assert.Throws<ArgumentException>(() => NeutralVfxBuilder.Build(new NeutralVfxSpec
        {
            Name = "seg",
            NamespaceRoot = "Metadata/Effects/Mods/MyBoss",
            Trails = [new NeutralTrailSpec { Segments = 0 }],
        }));

        // Explicit JSON null collections do not throw NullReferenceException
        NeutralVfxSpec parsedNulls = NeutralVfxSpec.Parse("""
            {
              "name": "nulls",
              "namespaceRoot": "Metadata/Effects/Mods/MyBoss",
              "emitters": [ { "name": "e1", "rateCurve": null } ],
              "trails": null,
              "graph": { "shaderGroup": null }
            }
            """);
        NeutralVfxBuildResult nullResult = NeutralVfxBuilder.Build(parsedNulls);
        Assert.True(nullResult.PetValidation.IsValid);
    }

    [Fact]
    public void VfxAssetParserRejectsMalformedIntervalPpsAndNegativeBounds()
    {
        const string badIntervalType = """
            { "gpu_emitters": [ { "update_material": "a/u.mat", "interval": 42 } ] }
            """;
        Assert.False(VfxAssetParser.ValidatePet(
            VfxAssetParser.WritePet(new PetDocument(5, []) { GpuJson = badIntervalType })).IsValid);

        const string badPpsType = """
            { "gpu_emitters": [ { "update_material": "a/u.mat", "particles_per_second": "fast" } ] }
            """;
        Assert.False(VfxAssetParser.ValidatePet(
            VfxAssetParser.WritePet(new PetDocument(5, []) { GpuJson = badPpsType })).IsValid);

        const string badBounds = """
            {
              "gpu_emitters": [
                {
                  "update_material": "a/u.mat",
                  "group_size": -1,
                  "bounding_size": -5.0,
                  "emit_burst": -2.0,
                  "interval": { "min_active": 2.0, "max_active": 1.0 },
                  "particles_per_second": { "variance": -0.5, "points": [] }
                }
              ]
            }
            """;
        VfxValidationResult res = VfxAssetParser.ValidatePet(
            VfxAssetParser.WritePet(new PetDocument(5, []) { GpuJson = badBounds }));
        Assert.False(res.IsValid);
        Assert.Contains(res.Errors, e => e.Contains("group_size"));
        Assert.Contains(res.Errors, e => e.Contains("bounding_size"));
        Assert.Contains(res.Errors, e => e.Contains("emit_burst"));
        Assert.Contains(res.Errors, e => e.Contains("interval active range"));
        Assert.Contains(res.Errors, e => e.Contains("variance"));
    }

    [Fact]
    public void FxGraphParserHandlesSocketIndexSurrogatesDuplicateKeysAndEmptyRoundTrip()
    {
        // Preserve socket_index, empty custom_parameter, parameters, ui_position, and variable: ""
        const string roundTripJson = """
            {
              "version": 3,
              "shader_group": ["Material"],
              "nodes": [
                { "type": "InputAlbedoColor", "index": 0, "stage": "PreLighting", "parameters": [], "ui_position": [] },
                { "type": "AlbedoColor", "index": 0, "stage": "PreLighting" }
              ],
              "links": [
                {
                  "src": {
                    "type": "InputAlbedoColor",
                    "index": 0,
                    "stage": "PreLighting",
                    "variable": "",
                    "socket_index": 2
                  },
                  "dst": { "type": "AlbedoColor", "index": 0, "stage": "PreLighting", "variable": "input", "socket": 0 }
                }
              ],
              "custom_parameter": {}
            }
            """;
        FxGraphDocument parsed = FxGraphParser.ParseText(roundTripJson);
        byte[] written = FxGraphParser.Write(parsed);
        string decoded = ClientTextEncoding.DecodeText(written);
        Assert.Contains("\"socket_index\": 2", decoded);
        Assert.Contains("\"custom_parameter\": {}", decoded);
        Assert.Contains("\"parameters\": []", decoded);
        Assert.Contains("\"ui_position\": []", decoded);
        Assert.Contains("\"variable\": \"\"", decoded);

        // Reject negative socket_index even when socket is also present
        const string badSocketIndex = """
            {
              "version": 3,
              "shader_group": ["Material"],
              "nodes": [
                { "type": "InputAlbedoColor", "index": 0 },
                { "type": "AlbedoColor", "index": 0 }
              ],
              "links": [
                {
                  "src": { "type": "InputAlbedoColor", "index": 0, "socket": 0, "socket_index": -1 },
                  "dst": { "type": "AlbedoColor", "index": 0, "socket": 0 }
                }
              ]
            }
            """;
        Assert.False(FxGraphParser.Validate(ClientTextEncoding.EncodeUtf16LeBomCrlf(badSocketIndex)).IsValid);

        // Reject duplicate JSON property names
        const string dupPropJson = """
            {
              "version": 3,
              "version": 4,
              "shader_group": ["Material"],
              "nodes": [],
              "links": []
            }
            """;
        Assert.False(FxGraphParser.Validate(ClientTextEncoding.EncodeUtf16LeBomCrlf(dupPropJson)).IsValid);

        // Reject lone UTF-16LE surrogate under RequireStrictEncoding: true
        byte[] loneSurrogate = [0xFF, 0xFE, 0x00, 0xD8];
        var strictOpts = new FxGraphValidationOptions(RequireStrictEncoding: true);
        Assert.False(FxGraphParser.Validate(loneSurrogate, strictOpts).IsValid);
    }

    [Fact]
    public void ShaderNodeMergerRejectsHeaderInjectionBeforeOpenBracesAndCommentDelimiterFusion()
    {
        // Reject unprefixed/stock header injected between prefixed header and '{{'
        const string injectedHeader = """
            FRAGMENT my_mod_a
            FRAGMENT StockTint
            {{
                out_color = float3(0, 0, 0);
            }}
            """;
        Assert.Throws<InvalidDataException>(() =>
            ShaderNodeMerger.ParseBlocks(injectedHeader, "hostile.ffx", strictBlocksOnly: true));

        const string sameLineInjected = """
            FRAGMENT my_mod_a
            FRAGMENT StockTint {{
                out_color = float3(0, 0, 0);
            }}
            """;
        Assert.Throws<InvalidDataException>(() =>
            ShaderNodeMerger.ParseBlocks(sameLineInjected, "hostile2.ffx", strictBlocksOnly: true));

        // Blank lines and comments between header and '{{' remain valid
        const string validWithComment = """
            FRAGMENT my_mod_a
            /* allowed comment before open */
            // another comment
            {{
                out_color = in_color;
            }}
            """;
        IReadOnlyList<ShaderNodeBlock> validBlocks =
            ShaderNodeMerger.ParseBlocks(validWithComment, "ok.ffx", strictBlocksOnly: true);
        Assert.Single(validBlocks);

        // Block comments must not fuse '}' + '}' or '{' + '{' into delimiters
        const string fusedClose = """
            FRAGMENT my_mod_a
            {{
                out_color = in_color;
            }/*c*/}
            """;
        Assert.Throws<InvalidDataException>(() =>
            ShaderNodeMerger.ParseBlocks(fusedClose, "fused_close.ffx", strictBlocksOnly: true));

        const string fusedOpen = """
            FRAGMENT my_mod_a
            {/*c*/{
                out_color = in_color;
            }}
            """;
        Assert.Throws<InvalidDataException>(() =>
            ShaderNodeMerger.ParseBlocks(fusedOpen, "fused_open.ffx", strictBlocksOnly: true));
    }

    [Fact]
    public void ParsersRejectUnpairedJsonSurrogatesAndDuplicateGpuEmitterKeys()
    {
        const string badFxGraphSurrogate = """
            {"version":3,"shader_group":["\uD800"],"nodes":[],"links":[]}
            """;
        FxGraphValidationResult fxRes = FxGraphParser.Validate(
            ClientTextEncoding.EncodeUtf16LeBomCrlf(badFxGraphSurrogate));
        Assert.False(fxRes.IsValid);
        Assert.NotEmpty(fxRes.Errors);

        const string badPetSurrogate = """
            {
              "gpu_emitters": [ { "update_material": "\uD800" } ]
            }
            """;
        byte[] rawSurrogatePet = ClientTextEncoding.EncodeUtf16LeBomCrlf($"version 5\n0\n{badPetSurrogate}\n");
        VfxValidationResult petSurrogateRes = VfxAssetParser.ValidatePet(rawSurrogatePet);
        Assert.False(petSurrogateRes.IsValid);
        Assert.Contains(petSurrogateRes.Errors, e => e.Contains("gpu_emitters invalid"));

        const string dupGpuKey = """
            {
              "gpu_emitters": [ { "update_material": "a.mat", "update_material": "b.mat" } ]
            }
            """;
        Assert.Throws<InvalidDataException>(() => VfxAssetParser.ParseGpuEmitters(dupGpuKey));
        byte[] rawDupPet = ClientTextEncoding.EncodeUtf16LeBomCrlf($"version 5\n0\n{dupGpuKey}\n");
        VfxValidationResult dupRes = VfxAssetParser.ValidatePet(rawDupPet);
        Assert.False(dupRes.IsValid);
        Assert.Contains(dupRes.Errors, e => e.Contains("Duplicate JSON property"));
    }

    [Fact]
    public void NeutralVfxBuilderValidatesFlipbookFieldsAndShaderGroupEntries()
    {
        NeutralVfxSpec missingFlipbookTex = NeutralVfxSpec.Parse("""
            {
              "name": "fb",
              "namespaceRoot": "Metadata/Effects/Mods/MyBoss",
              "emitters": [ { "name": "e1", "flipbook": { "rows": 4, "columns": 4 } } ]
            }
            """);
        Assert.Throws<ArgumentException>(() => NeutralVfxBuilder.Build(missingFlipbookTex));

        Assert.Throws<ArgumentException>(() => NeutralVfxBuilder.Build(new NeutralVfxSpec
        {
            Name = "fb_zero",
            NamespaceRoot = "Metadata/Effects/Mods/MyBoss",
            Emitters =
            [
                new NeutralEmitterSpec
                {
                    Name = "e1",
                    Flipbook = new NeutralFlipbookSpec("Art/tex.dds", Rows: 0, Columns: 4),
                },
            ],
        }));

        Assert.Throws<ArgumentException>(() => NeutralVfxBuilder.Build(new NeutralVfxSpec
        {
            Name = "fb_col_zero",
            NamespaceRoot = "Metadata/Effects/Mods/MyBoss",
            Emitters =
            [
                new NeutralEmitterSpec
                {
                    Name = "e1",
                    Flipbook = new NeutralFlipbookSpec("Art/tex.dds", Rows: 4, Columns: 0),
                },
            ],
        }));

        Assert.Throws<ArgumentException>(() => NeutralVfxBuilder.Build(new NeutralVfxSpec
        {
            Name = "blank_sg",
            NamespaceRoot = "Metadata/Effects/Mods/MyBoss",
            Emitters = [new NeutralEmitterSpec { Name = "e1" }],
            Graph = new NeutralGraphSpec { ShaderGroup = ["Material", "   "] },
        }));
    }

    [Fact]
    public void FxGraphParserRejectsUnpairedSurrogateEscapesInParametersExtraFieldsAndCustomParameters()
    {
        string[] payloads =
        [
            """
            {
              "version": 3,
              "shader_group": ["Material"],
              "nodes": [
                { "type": "ConstantFloat", "index": 0, "parameters": [ { "value": "\uD800" } ] }
              ],
              "links": []
            }
            """,
            """
            {
              "version": 3,
              "shader_group": ["Material"],
              "nodes": [ { "type": "ConstantFloat", "index": 0, "extra_note": "\uD800" } ],
              "links": []
            }
            """,
            """
            {"version":3,"shader_group":["Material"],"nodes":[],"links":[],"custom_parameter":{"bad":"\uD800"}}
            """,
        ];

        foreach (string json in payloads)
        {
            Assert.Throws<InvalidDataException>(() => FxGraphParser.ParseText(json));
            byte[] utf16 = ClientTextEncoding.EncodeUtf16LeBomCrlf(json);
            FxGraphValidationResult res = FxGraphParser.Validate(utf16);
            Assert.False(res.IsValid);
            Assert.NotEmpty(res.Errors);
        }
    }

    [Fact]
    public void ShaderNodeMergerHandlesNonAlphanumericModIdWithoutThrowing()
    {
        Assert.False(ShaderNodeMerger.TryNormalizeModIdPrefix("---", out string emptyPrefix));
        Assert.Equal(string.Empty, emptyPrefix);
        Assert.False(ShaderNodeMerger.TryNormalizeModIdPrefix("   ", out _));
        Assert.False(ShaderNodeMerger.TryNormalizeModIdPrefix(null, out _));
        Assert.True(ShaderNodeMerger.TryNormalizeModIdPrefix("2d-vfx", out string validPrefix));
        Assert.Equal("_2d_vfx", validPrefix);

        Assert.False(ShaderNodeMerger.HasModIdPrefix("my_boss_Glow", "---"));
        Assert.False(ShaderNodeMerger.HasModIdPrefix("___Glow", "---"));
    }

    [Fact]
    public void ShaderNodeMergerStripsClosedMultilineCommentPrefixBeforeBlockHeader()
    {
        const string snippet = """
            /* leading multi-line comment
            */ FRAGMENT my_boss_Glow
            {{
                out_color = in_color;
            }}
            /* another comment
            */ DECLARATIONS my_boss_Helpers
            {{
                float3 Helper(float3 c) { return c; }
            }}
            """;

        IReadOnlyList<ShaderNodeBlock> blocks = ShaderNodeMerger.ParseBlocks(
            snippet,
            "shaders/comment_header.ffx",
            strictBlocksOnly: true);

        Assert.Equal(2, blocks.Count);
        Assert.All(blocks, b => Assert.DoesNotContain("*/", b.RawText, StringComparison.Ordinal));
        Assert.StartsWith("FRAGMENT my_boss_Glow", blocks[0].RawText, StringComparison.Ordinal);
        Assert.StartsWith("DECLARATIONS my_boss_Helpers", blocks[1].RawText, StringComparison.Ordinal);

        const string stock = "FRAGMENT StockNode\n{{\n    out_color = in_color;\n}}\n";
        ShaderNodeMergeResult merged = ShaderNodeMerger.Merge(
            "shaders/renderer/nodes/effects.ffx",
            ClientTextEncoding.EncodeUtf16LeBomCrlf(stock),
            [new ShaderNodeSnippet("my-boss", "shaders/renderer/nodes/effects.ffx", "shaders/c.ffx", snippet)]);

        string mergedText = ClientTextEncoding.DecodeText(merged.EncodedBytes);
        Assert.DoesNotContain("*/", mergedText, StringComparison.Ordinal);
        Assert.Contains("FRAGMENT my_boss_Glow", mergedText, StringComparison.Ordinal);
        Assert.Contains("DECLARATIONS my_boss_Helpers", mergedText, StringComparison.Ordinal);
    }

    [Fact]
    public void ShaderNodeMergerRejectsArbitraryTextBeforeOpeningBraces()
    {
        const string badDirectiveBetweenHeaderAndOpen = """
            FRAGMENT my_mod_A
            delete StockFragment;
            {{
                out_color = in_color;
            }}
            """;

        InvalidDataException ex1 = Assert.Throws<InvalidDataException>(() =>
            ShaderNodeMerger.ParseBlocks(badDirectiveBetweenHeaderAndOpen, "bad1.ffx", strictBlocksOnly: true));
        Assert.Contains("unexpected text", ex1.Message);

        const string badInlineBeforeOpen = """
            FRAGMENT my_mod_A
            delete StockFragment; {{ out_color = in_color; }}
            """;

        InvalidDataException ex2 = Assert.Throws<InvalidDataException>(() =>
            ShaderNodeMerger.ParseBlocks(badInlineBeforeOpen, "bad2.ffx", strictBlocksOnly: true));
        Assert.Contains("unexpected text", ex2.Message);

        const string badDeclHeaderClause = """
            DECLARATIONS my_mod_Helpers
                cost: cheap
            {{
                float3 Helper(float3 c) { return c; }
            }}
            """;

        InvalidDataException ex3 = Assert.Throws<InvalidDataException>(() =>
            ShaderNodeMerger.ParseBlocks(badDeclHeaderClause, "bad3.ffx", strictBlocksOnly: true));
        Assert.Contains("unexpected text", ex3.Message);

        const string validFragmentHeaderClauses = """
            FRAGMENT my_mod_Valid
                cost: cheap
                in float3 in_color
                out float3 out_color
            {{
                out_color = in_color;
            }}
            """;

        IReadOnlyList<ShaderNodeBlock> validBlocks = ShaderNodeMerger.ParseBlocks(
            validFragmentHeaderClauses,
            "valid.ffx",
            strictBlocksOnly: true);
        Assert.Single(validBlocks);
        Assert.Equal("my_mod_Valid", validBlocks[0].Name);
    }

    [Fact]
    public void VfxAssetParserRejectsUnpairedUtf16SurrogatesAndJsonSurrogateEscapes()
    {
        static byte[] WithLoneSurrogate(string validAsciiPrefix)
        {
            byte[] encoded = ClientTextEncoding.EncodeUtf16LeBomCrlf(validAsciiPrefix);
            byte[] withSurrogate = new byte[encoded.Length + 2];
            Buffer.BlockCopy(encoded, 0, withSurrogate, 0, encoded.Length);
            withSurrogate[^2] = 0x00;
            withSurrogate[^1] = 0xD8; // U+D800 unpaired high surrogate in UTF-16LE
            return withSurrogate;
        }

        byte[] badPet = WithLoneSurrogate("version 5\n0\n// ");
        VfxValidationResult petVal = VfxAssetParser.ValidatePet(badPet, requireStrictEncoding: true);
        Assert.False(petVal.IsValid);
        Assert.Contains(petVal.Errors, e => e.Contains("invalid UTF-16LE surrogate sequence"));
        Assert.Throws<InvalidDataException>(() => VfxAssetParser.ParsePet(badPet, requireStrictEncoding: true));

        byte[] badEpk = WithLoneSurrogate("ParticleEffect \"a.pet\"\n// ");
        VfxValidationResult epkVal = VfxAssetParser.ValidateEpk(badEpk, requireStrictEncoding: true);
        Assert.False(epkVal.IsValid);
        Assert.Contains(epkVal.Errors, e => e.Contains("invalid UTF-16LE surrogate sequence"));
        Assert.Throws<InvalidDataException>(() => VfxAssetParser.ParseEpk(badEpk, requireStrictEncoding: true));

        byte[] badTrl = WithLoneSurrogate("version 4\n0\n// ");
        VfxValidationResult trlVal = VfxAssetParser.ValidateTrl(badTrl, requireStrictEncoding: true);
        Assert.False(trlVal.IsValid);
        Assert.Contains(trlVal.Errors, e => e.Contains("invalid UTF-16LE surrogate sequence"));
        Assert.Throws<InvalidDataException>(() => VfxAssetParser.ParseTrl(badTrl, requireStrictEncoding: true));

        const string badPropNameJson = """
            {
              "gpu_emitters": [
                { "update_material": "a/u.mat", "\uD800": 1 }
              ]
            }
            """;
        Assert.Throws<InvalidDataException>(() => VfxAssetParser.ParseGpuEmitters(badPropNameJson));
        VfxValidationResult petBadProp = VfxAssetParser.ValidatePet(
            VfxAssetParser.WritePet(new PetDocument(5, []) { GpuJson = badPropNameJson }));
        Assert.False(petBadProp.IsValid);

        const string badStrValJson = """
            {
              "gpu_emitters": [
                { "update_material": "a/u.mat", "note": "\uD800" }
              ]
            }
            """;
        Assert.Throws<InvalidDataException>(() => VfxAssetParser.ParseGpuEmitters(badStrValJson));
        VfxValidationResult petBadStr = VfxAssetParser.ValidatePet(
            VfxAssetParser.WritePet(new PetDocument(5, []) { GpuJson = badStrValJson }));
        Assert.False(petBadStr.IsValid);
    }

    [Fact]
    public void FxGraphParserRejectsBlankOrWhitespaceShaderGroupEntries()
    {
        const string emptyEntryJson = """
            {
              "version": 3,
              "shader_group": [""],
              "nodes": [],
              "links": []
            }
            """;
        FxGraphValidationResult resEmpty = FxGraphParser.Validate(
            ClientTextEncoding.EncodeUtf16LeBomCrlf(emptyEntryJson));
        Assert.False(resEmpty.IsValid);
        Assert.Contains(resEmpty.Errors, e => e.Contains("shader_group[0]"));

        const string whitespaceEntryJson = """
            {
              "version": 3,
              "shader_group": ["Material", "   "],
              "nodes": [],
              "links": []
            }
            """;
        FxGraphValidationResult resWs = FxGraphParser.Validate(
            ClientTextEncoding.EncodeUtf16LeBomCrlf(whitespaceEntryJson));
        Assert.False(resWs.IsValid);
        Assert.Contains(resWs.Errors, e => e.Contains("shader_group[1]"));

        FxGraphValidationResult resNull = FxGraphParser.ValidateDocument(
            new FxGraphDocument(3, [null!], [], []));
        Assert.False(resNull.IsValid);
        Assert.Contains(resNull.Errors, e => e.Contains("shader_group[0]"));
    }

    [Fact]
    public void NeutralVfxBuilderGeneratesValidatedVolumetricAssetsAndRoundTripsJson()
    {
        var spec = new NeutralVfxSpec
        {
            Name = "boss_smoke",
            NamespaceRoot = "Metadata/Effects/Mods/my-boss/smoke",
            Volumetric = new NeutralVolumetricSpec
            {
                Mass = 2.5,
                Temperature = 800.0,
                Velocity = [0.25, 4.5, -0.5],
                Viscosity = 0.35,
                DensityTexturePath = "Art/Textures/Mods/my-boss/smoke_density.dds",
            },
        };

        NeutralVfxSpec reparsed = NeutralVfxSpec.Parse(spec.ToJson());
        NeutralVfxBuildResult built = NeutralVfxBuilder.Build(reparsed);

        Assert.True(built.PetValidation.IsValid);
        Assert.NotNull(built.GraphVirtualPath);
        Assert.NotNull(built.GraphValidation);
        Assert.True(built.GraphValidation.IsValid, string.Join(" | ", built.GraphValidation.Errors));
        Assert.Contains("Art/Textures/Mods/my-boss/smoke_density.dds", built.GraphValidation.ReferencedTextures);

        byte[] graphBytes = built.Files[built.GraphVirtualPath];
        Assert.Equal(0xFF, graphBytes[0]);
        Assert.Equal(0xFE, graphBytes[1]);
        Assert.Contains("\r\n", ClientTextEncoding.DecodeText(graphBytes));

        FxGraphDocument graphDoc = FxGraphParser.Parse(graphBytes);
        Assert.Equal(["Volumetric"], graphDoc.ShaderGroup);
        Assert.NotNull(graphDoc.CustomParameters);
        Assert.Equal(2.5, graphDoc.CustomParameters["volumetric_mass"][0].GetDouble());
        Assert.Equal(800.0, graphDoc.CustomParameters["volumetric_temperature"][0].GetDouble());
        Assert.Equal(4.5, graphDoc.CustomParameters["volumetric_velocity"][1].GetDouble());
        Assert.Equal(0.35, graphDoc.CustomParameters["volumetric_viscosity"][0].GetDouble());

        string matKey = built.Files.Keys.First(k => k.EndsWith(".mat", StringComparison.OrdinalIgnoreCase));
        byte[] matBytes = built.Files[matKey];
        Assert.False(matBytes[0] == 0xFF && matBytes[1] == 0xFE);
        string matText = ClientTextEncoding.DecodeText(matBytes);
        Assert.Contains("volumetric_density \"Art/Textures/Mods/my-boss/smoke_density.dds\"", matText);
        Assert.Contains("volumetric_mass 2.5", matText);
        Assert.Contains("volumetric_temperature 800", matText);
        Assert.Contains("volumetric_velocity 0.25 4.5 -0.5", matText);
        Assert.Contains("volumetric_viscosity 0.35", matText);
    }

    [Fact]
    public void NeutralVfxBuilderGeneratesShaderNodeMergerCompatibleVatAssets()
    {
        var spec = new NeutralVfxSpec
        {
            Name = "pillar-shatter",
            NamespaceRoot = "Metadata/Effects/Mods/my-boss/shatter",
            Vat = new NeutralVatSpec
            {
                ModId = "my-boss",
                PositionTexturePath = "Art/Textures/Mods/my-boss/shatter_pos.dds",
                NormalTexturePath = "Art/Textures/Mods/my-boss/shatter_nrm.dds",
                FrameCount = 90,
                Fps = 60.0,
                BoundsMin = [-150.0, -20.0, -150.0],
                BoundsMax = [150.0, 220.0, 150.0],
            },
        };

        NeutralVfxBuildResult built = NeutralVfxBuilder.Build(
            spec,
            knownNodeTypes: new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        Assert.NotNull(built.ShaderNodeVirtualPath);
        Assert.Equal("my_boss_pillar_shatter_VatSample", built.VatFragmentName);
        Assert.NotNull(built.GraphVirtualPath);
        Assert.NotNull(built.GraphValidation);
        Assert.True(built.GraphValidation.IsValid, string.Join(" | ", built.GraphValidation.Errors));
        Assert.Contains("Art/Textures/Mods/my-boss/shatter_pos.dds", built.GraphValidation.ReferencedTextures);
        Assert.Contains("Art/Textures/Mods/my-boss/shatter_nrm.dds", built.GraphValidation.ReferencedTextures);
        Assert.Contains("my_boss_pillar_shatter_VatSample", built.GraphValidation.UsedNodeTypes);

        byte[] ffxBytes = built.Files[built.ShaderNodeVirtualPath];
        Assert.Equal(0xFF, ffxBytes[0]);
        Assert.Equal(0xFE, ffxBytes[1]);
        string ffxText = ClientTextEncoding.DecodeText(ffxBytes);
        Assert.Contains("\r\n", ffxText);
        Assert.Contains("FRAGMENT my_boss_pillar_shatter_VatSample", ffxText);

        byte[] stockBytes = ClientTextEncoding.EncodeUtf16LeBomCrlf(SampleStockFfx);
        ShaderNodeMergeResult merged = ShaderNodeMerger.Merge(
            "shaders/renderer/nodes/effects.ffx",
            stockBytes,
            [
                new ShaderNodeSnippet(
                    "my-boss",
                    "shaders/renderer/nodes/effects.ffx",
                    built.ShaderNodeVirtualPath,
                    ffxText),
            ]);
        Assert.Equal(["my_boss_pillar_shatter_VatSample"], merged.AddedFragments);

        string matKey = built.Files.Keys.First(k => k.EndsWith(".mat", StringComparison.OrdinalIgnoreCase));
        string matText = ClientTextEncoding.DecodeText(built.Files[matKey]);
        Assert.Contains("vat_position \"Art/Textures/Mods/my-boss/shatter_pos.dds\"", matText);
        Assert.Contains("vat_normal \"Art/Textures/Mods/my-boss/shatter_nrm.dds\"", matText);
        Assert.Contains("vat_frame_count 90", matText);
        Assert.Contains("vat_fps 60", matText);
        Assert.Contains("vat_bounds_min -150 -20 -150", matText);
        Assert.Contains("vat_bounds_max 150 220 150", matText);
    }

    [Fact]
    public void NeutralVfxBuilderRejectsInvalidVolumetricAndVatInputs()
    {
        Assert.Throws<ArgumentException>(() => NeutralVfxBuilder.Build(new NeutralVfxSpec
        {
            Name = "bad_vol",
            NamespaceRoot = "Metadata/Effects/Mods/my-boss",
            Volumetric = new NeutralVolumetricSpec { Mass = -1.0 },
        }));

        Assert.Throws<ArgumentException>(() => NeutralVfxBuilder.Build(new NeutralVfxSpec
        {
            Name = "bad_vol",
            NamespaceRoot = "Metadata/Effects/Mods/my-boss",
            Volumetric = new NeutralVolumetricSpec { Temperature = double.NaN },
        }));

        Assert.Throws<ArgumentException>(() => NeutralVfxBuilder.Build(new NeutralVfxSpec
        {
            Name = "bad_vol",
            NamespaceRoot = "Metadata/Effects/Mods/my-boss",
            Volumetric = new NeutralVolumetricSpec { Velocity = [1.0, 2.0] },
        }));

        Assert.Throws<ArgumentException>(() => NeutralVfxBuilder.Build(new NeutralVfxSpec
        {
            Name = "bad_vol",
            NamespaceRoot = "Metadata/Effects/Mods/my-boss",
            Volumetric = new NeutralVolumetricSpec { DensityTexturePath = "a.dds\"\ninjected" },
        }));

        NeutralVfxBuildResult digitModVat = NeutralVfxBuilder.Build(new NeutralVfxSpec
        {
            Name = "digit_vat",
            NamespaceRoot = "Metadata/Effects/Mods/123-mod",
            Vat = new NeutralVatSpec
            {
                ModId = "123-mod",
                PositionTexturePath = "pos.dds",
            },
        });
        Assert.Equal("_123_mod_digit_vat_VatSample", digitModVat.VatFragmentName);

        Assert.Throws<ArgumentException>(() => NeutralVfxBuilder.Build(new NeutralVfxSpec
        {
            Name = "bad_vat",
            NamespaceRoot = "Metadata/Effects/Mods/my-boss",
            Vat = new NeutralVatSpec
            {
                ModId = "   ",
                PositionTexturePath = "pos.dds",
            },
        }));

        Assert.Throws<ArgumentException>(() => NeutralVfxBuilder.Build(new NeutralVfxSpec
        {
            Name = "bad_vat",
            NamespaceRoot = "Metadata/Effects/Mods/my-boss",
            Vat = new NeutralVatSpec
            {
                ModId = "my-boss",
                PositionTexturePath = "pos.dds",
                FrameCount = 0,
            },
        }));

        Assert.Throws<ArgumentException>(() => NeutralVfxBuilder.Build(new NeutralVfxSpec
        {
            Name = "bad_vat",
            NamespaceRoot = "Metadata/Effects/Mods/my-boss",
            Vat = new NeutralVatSpec
            {
                ModId = "my-boss",
                PositionTexturePath = "pos.dds",
                Fps = -30.0,
            },
        }));

        Assert.Throws<ArgumentException>(() => NeutralVfxBuilder.Build(new NeutralVfxSpec
        {
            Name = "bad_vat",
            NamespaceRoot = "Metadata/Effects/Mods/my-boss",
            Vat = new NeutralVatSpec
            {
                ModId = "my-boss",
                PositionTexturePath = "pos.dds",
                BoundsMin = [10.0, 0.0, 0.0],
                BoundsMax = [5.0, 10.0, 10.0],
            },
        }));

        Assert.Throws<ArgumentException>(() => NeutralVfxBuilder.Build(new NeutralVfxSpec
        {
            Name = "bad_vat",
            NamespaceRoot = "Metadata/Effects/Mods/my-boss",
            Vat = new NeutralVatSpec
            {
                ModId = "my-boss",
                PositionTexturePath = "pos.dds\"\ninjected",
            },
        }));

        Assert.Throws<ArgumentException>(() => NeutralVfxBuilder.Build(new NeutralVfxSpec
        {
            Name = "bad_vat",
            NamespaceRoot = "Metadata/Effects/Mods/my-boss",
            Vat = new NeutralVatSpec
            {
                ModId = "my-boss",
                PositionTexturePath = "Art/Textures/pos.dds\\",
            },
        }));

        Assert.Throws<ArgumentException>(() => NeutralVfxBuilder.Build(new NeutralVfxSpec
        {
            Name = "bad_vat",
            NamespaceRoot = "Metadata/Effects/Mods/my-boss",
            Vat = new NeutralVatSpec
            {
                ModId = "my-boss",
                PositionTexturePath = "Art/Textures/pos.dds",
                NormalTexturePath = "Art/Textures/nrm.dds\\",
            },
        }));

        Assert.Throws<ArgumentException>(() => NeutralVfxBuilder.Build(new NeutralVfxSpec
        {
            Name = "bad_vat",
            NamespaceRoot = "Metadata/Effects/Mods/my-boss",
            Vat = new NeutralVatSpec
            {
                ModId = "my-boss",
                PositionTexturePath = "Art/Textures/pos\u2028.dds",
            },
        }));

        Assert.Throws<ArgumentException>(() => NeutralVfxBuilder.Build(new NeutralVfxSpec
        {
            Name = "bad_vat",
            NamespaceRoot = "Metadata/Effects/Mods/my-boss",
            Vat = new NeutralVatSpec
            {
                ModId = "my-boss",
                PositionTexturePath = "pos.dds",
                Fps = 1e40,
            },
        }));

        Assert.Throws<ArgumentException>(() => NeutralVfxBuilder.Build(new NeutralVfxSpec
        {
            Name = "bad_vat",
            NamespaceRoot = "Metadata/Effects/Mods/my-boss",
            Vat = new NeutralVatSpec
            {
                ModId = "my-boss",
                PositionTexturePath = "pos.dds",
                Fps = 1e-50,
            },
        }));

        Assert.Throws<ArgumentException>(() => NeutralVfxBuilder.Build(new NeutralVfxSpec
        {
            Name = "bad_vat",
            NamespaceRoot = "Metadata/Effects/Mods/my-boss",
            Vat = new NeutralVatSpec
            {
                ModId = "my-boss",
                PositionTexturePath = "pos.dds",
                BoundsMax = [1e40, 0.0, 0.0],
            },
        }));

        NeutralVfxBuildResult smallFpsResult = NeutralVfxBuilder.Build(new NeutralVfxSpec
        {
            Name = "small_fps_vat",
            NamespaceRoot = "Metadata/Effects/Mods/my-boss",
            Vat = new NeutralVatSpec
            {
                ModId = "my-boss",
                PositionTexturePath = "Art/Textures/pos.dds",
                Fps = 1e-7,
            },
        });
        string smallFpsFfx = ClientTextEncoding.DecodeText(smallFpsResult.Files[smallFpsResult.ShaderNodeVirtualPath!]);
        Assert.DoesNotContain("* 0f", smallFpsFfx);
        Assert.DoesNotContain("* 0.0f", smallFpsFfx);
        Assert.Contains("1E-07f", smallFpsFfx);
    }

    [Fact]
    public void NeutralVfxBuilderHandlesExplicitJsonNullsCleanly()
    {
        NeutralVfxSpec emptyNulls = NeutralVfxSpec.Parse("""
            { "name": "x", "namespaceRoot": "Metadata/Effects/Mods/m", "emitters": null, "trails": null }
            """);
        Assert.Throws<ArgumentException>(() => NeutralVfxBuilder.Build(emptyNulls));

        NeutralVfxSpec nullEmittersWithVol = NeutralVfxSpec.Parse("""
            { "name": "x", "namespaceRoot": "Metadata/Effects/Mods/m", "emitters": null, "volumetric": {} }
            """);
        Assert.True(NeutralVfxBuilder.Build(nullEmittersWithVol).PetValidation.IsValid);

        NeutralVfxSpec nullEmitterElement = NeutralVfxSpec.Parse("""
            { "name": "x", "namespaceRoot": "Metadata/Effects/Mods/m", "emitters": [ null ] }
            """);
        Assert.Throws<ArgumentException>(() => NeutralVfxBuilder.Build(nullEmitterElement));

        NeutralVfxSpec nullTrailElement = NeutralVfxSpec.Parse("""
            { "name": "x", "namespaceRoot": "Metadata/Effects/Mods/m", "trails": [ null ] }
            """);
        Assert.Throws<ArgumentException>(() => NeutralVfxBuilder.Build(nullTrailElement));

        NeutralVfxSpec nullRateCurve = NeutralVfxSpec.Parse("""
            {
              "name": "x",
              "namespaceRoot": "Metadata/Effects/Mods/m",
              "emitters": [ { "name": "e", "rateCurve": null } ]
            }
            """);
        Assert.True(NeutralVfxBuilder.Build(nullRateCurve).PetValidation.IsValid);

        NeutralVfxSpec nullRatePoint = NeutralVfxSpec.Parse("""
            {
              "name": "x",
              "namespaceRoot": "Metadata/Effects/Mods/m",
              "emitters": [ { "name": "e", "rateCurve": [ null ] } ]
            }
            """);
        Assert.Throws<ArgumentException>(() => NeutralVfxBuilder.Build(nullRatePoint));
    }

    [Fact]
    public void NeutralVfxBuilderWriteToDirectoryRejectsRootedPathsSymlinksAndPartialWrites()
    {
        var okVal = new VfxValidationResult(true, "pet", [], [], []);
        string tempRoot = Directory.CreateTempSubdirectory("lece-nvfx-safe-").FullName;
        try
        {
            string outDir = Path.Combine(tempRoot, "out");
            string[] unsafePaths =
            [
                "/abs/evil.pet",
                "\\abs\\evil.pet",
                "//server/share/evil.pet",
                "sub/CON.pet",
                "sub/CON .pet",
                "sub /a.pet",
                "sub./a.pet",
                "sub/a\u2028.pet",
            ];
            foreach (string unsafePath in unsafePaths)
            {
                var unsafeResult = new NeutralVfxBuildResult(
                    new Dictionary<string, byte[]> { [unsafePath] = [1, 2, 3] },
                    unsafePath,
                    null,
                    null,
                    okVal,
                    null,
                    null);
                Assert.Throws<InvalidDataException>(() =>
                    NeutralVfxBuilder.WriteToDirectory(unsafeResult, outDir));
            }

            var partialResult = new NeutralVfxBuildResult(
                new Dictionary<string, byte[]>
                {
                    ["good/first.pet"] = [1, 2, 3],
                    ["../escape.pet"] = [4, 5, 6],
                },
                "good/first.pet",
                null,
                null,
                okVal,
                null,
                null);
            Assert.Throws<InvalidDataException>(() => NeutralVfxBuilder.WriteToDirectory(partialResult, outDir));
            Assert.False(File.Exists(Path.Combine(outDir, "good", "first.pet")));

            string mixedOut = Path.Combine(tempRoot, "mixed");
            NeutralVfxBuildResult mixedBuilt = NeutralVfxBuilder.Build(new NeutralVfxSpec
            {
                Name = "BossBeam",
                NamespaceRoot = "Metadata/Effects/Mods/my-boss",
                Emitters = [new NeutralEmitterSpec { Name = "Embers" }],
            });
            NeutralVfxBuilder.WriteToDirectory(mixedBuilt, mixedOut);
            string expectedMixedPet = Path.Combine(
                mixedOut, "metadata", "effects", "mods", "my-boss", "bossbeam.pet");
            Assert.True(File.Exists(expectedMixedPet));

            string linkOut = Directory.CreateDirectory(Path.Combine(tempRoot, "link-out")).FullName;
            string externalDir = Directory.CreateDirectory(Path.Combine(tempRoot, "external")).FullName;
            string linkPath = Path.Combine(linkOut, "metadata");
            if (TryCreateDirectoryLink(linkPath, externalDir))
            {
                try
                {
                    var linkResult = new NeutralVfxBuildResult(
                        new Dictionary<string, byte[]> { ["metadata/pwn.pet"] = [9, 9, 9] },
                        "metadata/pwn.pet",
                        null,
                        null,
                        okVal,
                        null,
                        null);
                    Assert.Throws<InvalidDataException>(() => NeutralVfxBuilder.WriteToDirectory(linkResult, linkOut));
                    Assert.False(File.Exists(Path.Combine(externalDir, "pwn.pet")));

                    // Trailing separator on symlinked root and symlinked ancestor must also be rejected.
                    var directResult = new NeutralVfxBuildResult(
                        new Dictionary<string, byte[]> { ["pwn.pet"] = [9, 9, 9] },
                        "pwn.pet",
                        null,
                        null,
                        okVal,
                        null,
                        null);
                    Assert.Throws<InvalidDataException>(() =>
                        NeutralVfxBuilder.WriteToDirectory(directResult, linkPath + Path.DirectorySeparatorChar));
                    Assert.Throws<InvalidDataException>(() =>
                        NeutralVfxBuilder.WriteToDirectory(directResult, Path.Combine(linkPath, "nested")));
                    Assert.False(File.Exists(Path.Combine(externalDir, "pwn.pet")));
                }
                finally
                {
                    if (Directory.Exists(linkPath))
                    {
                        Directory.Delete(linkPath, recursive: false);
                    }
                }
            }
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void ShaderNodeMergerLoadStockFragmentNamesIsCaseInsensitiveAndBounded()
    {
        string tempRoot = Directory.CreateTempSubdirectory("lece-ffx-scan-").FullName;
        try
        {
            File.WriteAllBytes(
                Path.Combine(tempRoot, "UPPER.FFX"),
                ClientTextEncoding.EncodeUtf16LeBomCrlf(
                    "FRAGMENT UpperCaseNode\n{{\n    out_color = in_color;\n}}\n"));

            IReadOnlySet<string> names = ShaderNodeMerger.LoadStockFragmentNames(tempRoot);
            Assert.Contains("UpperCaseNode", names);

            string hugeFfx = Path.Combine(tempRoot, "huge.ffx");
            using (FileStream fs = File.Create(hugeFfx))
            {
                fs.SetLength(33L * 1024 * 1024);
            }

            Assert.Throws<InvalidDataException>(() => ShaderNodeMerger.LoadStockFragmentNames(tempRoot));
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void NeutralVfxBuilderHardensPathsNumbersCollisionsAndReservedParams()
    {
        // Texture path validation: rejects traversal, rooted, colon/ADS, empty segments, whitespace; normalizes '\'.
        string[] badTexPaths =
        [
            "../../secret.dds",
            "/etc/passwd",
            "//server/share/x.dds",
            "C:/foo.dds",
            "art/tex.dds:stream",
            "Art//tex.dds",
            " Art/tex.dds ",
            "Art/CON .dds",
            "Art/foo. /bar.dds",
        ];
        foreach (string badPath in badTexPaths)
        {
            Assert.Throws<ArgumentException>(() => NeutralVfxBuilder.Build(new NeutralVfxSpec
            {
                Name = "tex_check",
                NamespaceRoot = "Metadata/Effects/Mods/my-mod",
                Volumetric = new NeutralVolumetricSpec { DensityTexturePath = badPath },
            }));
        }

        NeutralVfxBuildResult backslashResult = NeutralVfxBuilder.Build(new NeutralVfxSpec
        {
            Name = "tex_ok",
            NamespaceRoot = "Metadata/Effects/Mods/my-mod",
            Volumetric = new NeutralVolumetricSpec { DensityTexturePath = @"Art\Textures\smoke.dds" },
        });
        string matText = ClientTextEncoding.DecodeText(
            backslashResult.Files["metadata/effects/mods/my-mod/tex_ok_r.mat"]);
        Assert.Contains("volumetric_density \"Art/Textures/smoke.dds\"", matText);

        // Safe name & namespace root hardening: leading slash, U+2028/U+2029, Win32 reserved, trailing dot.
        foreach (string badNs in new[]
        {
            "/Metadata/Effects/Mods/my-mod",
            @"\Metadata\Effects\Mods\my-mod",
            "Metadata/CON /beam",
            "Metadata/foo /beam",
            "Metadata/foo. /beam",
        })
        {
            Assert.Throws<ArgumentException>(() => NeutralVfxBuilder.Build(new NeutralVfxSpec
            {
                Name = "ok",
                NamespaceRoot = badNs,
                Emitters = [new NeutralEmitterSpec { Name = "main" }],
            }));
        }

        string[] badNames =
            ["CON", "CON .foo", "nul.txt", "COM1", "LPT9", "bad.", "bad\u2028name", "bad\u2029name"];
        foreach (string badName in badNames)
        {
            Assert.Throws<ArgumentException>(() => NeutralVfxBuilder.Build(new NeutralVfxSpec
            {
                Name = badName,
                NamespaceRoot = "Metadata/Effects/Mods/my-mod",
                Emitters = [new NeutralEmitterSpec { Name = "main" }],
            }));
        }

        // Volumetric float32 finiteness and -0.0 normalization in .mat and .fxgraph.
        Assert.Throws<ArgumentException>(() => NeutralVfxBuilder.Build(new NeutralVfxSpec
        {
            Name = "overflow_vol",
            NamespaceRoot = "Metadata/Effects/Mods/my-mod",
            Volumetric = new NeutralVolumetricSpec { Mass = 1e300 },
        }));

        NeutralVfxBuildResult negZeroResult = NeutralVfxBuilder.Build(new NeutralVfxSpec
        {
            Name = "neg_zero",
            NamespaceRoot = "Metadata/Effects/Mods/my-mod",
            Volumetric = new NeutralVolumetricSpec
            {
                Mass = -0.0,
                Temperature = -0.0,
                Viscosity = -0.0,
                Velocity = [-0.0, 1.0, -0.0],
            },
        });
        string negMat = ClientTextEncoding.DecodeText(
            negZeroResult.Files["metadata/effects/mods/my-mod/neg_zero_r.mat"]);
        string negGraph = ClientTextEncoding.DecodeText(negZeroResult.Files[negZeroResult.GraphVirtualPath!]);
        Assert.DoesNotContain("-0", negMat);
        Assert.DoesNotContain("-0", negGraph);

        // VAT fragment name collision with knownNodeTypes throws InvalidDataException.
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "my_mod_pillar_VatSample" };
        Assert.Throws<InvalidDataException>(() => NeutralVfxBuilder.Build(
            new NeutralVfxSpec
            {
                Name = "pillar",
                NamespaceRoot = "Metadata/Effects/Mods/my-mod",
                Vat = new NeutralVatSpec
                {
                    ModId = "my-mod",
                    PositionTexturePath = "Art/Textures/pos.dds",
                },
            },
            known));

        // Colliding reserved volumetric_* / vat_* customParameters keys throw ArgumentException.
        Assert.Throws<ArgumentException>(() => NeutralVfxBuilder.Build(new NeutralVfxSpec
        {
            Name = "param_clash",
            NamespaceRoot = "Metadata/Effects/Mods/my-mod",
            Graph = new NeutralGraphSpec
            {
                CustomParameters = new Dictionary<string, double[]> { ["volumetric_mass"] = [5.0] },
            },
            Volumetric = new NeutralVolumetricSpec { Mass = 1.0 },
        }));
    }

    [Fact]
    public void ShaderNodeMergerLoadStockFragmentNamesRejectsNonBomAndBareLf()
    {
        string tempRoot = Directory.CreateTempSubdirectory("lece-ffx-enc-").FullName;
        try
        {
            string utf8Path = Path.Combine(tempRoot, "bad_utf8.ffx");
            File.WriteAllText(utf8Path, "FRAGMENT BadUtf8\r\n{{\r\n    out_color = in_color;\r\n}}\r\n");
            Assert.Throws<InvalidDataException>(() => ShaderNodeMerger.LoadStockFragmentNames(tempRoot));

            File.Delete(utf8Path);
            string lfPath = Path.Combine(tempRoot, "bad_lf.ffx");
            byte[] payload = System.Text.Encoding.Unicode.GetBytes(
                "FRAGMENT BadLf\n{{\n    out_color = in_color;\n}}\n");
            byte[] withBom = new byte[payload.Length + 2];
            withBom[0] = 0xFF;
            withBom[1] = 0xFE;
            Buffer.BlockCopy(payload, 0, withBom, 2, payload.Length);
            File.WriteAllBytes(lfPath, withBom);
            Assert.Throws<InvalidDataException>(() => ShaderNodeMerger.LoadStockFragmentNames(tempRoot));
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void NeutralVfxSpecParseRejectsDuplicateJsonProperties()
    {
        string[] duplicatePayloads =
        [
            """
            {
              "name": "safe",
              "name": "other",
              "namespaceRoot": "Metadata/Effects/Mods/m",
              "emitters": [ { "name": "e1" } ]
            }
            """,
            """
            {
              "name": "vol",
              "namespaceRoot": "Metadata/Effects/Mods/m",
              "volumetric": { "mass": 1.0, "mass": 99.0 }
            }
            """,
            """
            {
              "name": "vat",
              "namespaceRoot": "Metadata/Effects/Mods/m",
              "vat": { "modId": "my-mod", "positionTexturePath": "Art/p.dds", "fps": 30.0, "fps": 60.0 }
            }
            """,
            """
            {
              "name": "graph",
              "namespaceRoot": "Metadata/Effects/Mods/m",
              "emitters": [ { "name": "e1" } ],
              "graph": { "customParameters": { "p": [1.0], "p": [2.0] } }
            }
            """,
        ];

        foreach (string json in duplicatePayloads)
        {
            Assert.Throws<JsonException>(() => NeutralVfxSpec.Parse(json));
        }
    }

    [Fact]
    public void NeutralVfxBuilderTrailFallbackMaterialIncludesVolumetricAndVatWithMultipleEmitters()
    {
        var spec = new NeutralVfxSpec
        {
            Name = "multi_beam",
            NamespaceRoot = "Metadata/Effects/Mods/my-boss/beam",
            Emitters =
            [
                new NeutralEmitterSpec { Name = "core" },
                new NeutralEmitterSpec { Name = "sparks" },
            ],
            Trails =
            [
                new NeutralTrailSpec { Name = "ribbon", Width = 12.0, Lifetime = 0.4, Segments = 16 },
            ],
            Volumetric = new NeutralVolumetricSpec
            {
                Mass = 3.25,
                DensityTexturePath = "Art/Textures/Mods/my-boss/smoke.dds",
            },
            Vat = new NeutralVatSpec
            {
                ModId = "my-boss",
                PositionTexturePath = "Art/Textures/Mods/my-boss/pos.dds",
                FrameCount = 48,
                Fps = 30.0,
            },
        };

        NeutralVfxBuildResult built = NeutralVfxBuilder.Build(spec);
        string trailMatPath = "metadata/effects/mods/my-boss/beam/multi_beam_r.mat";
        Assert.True(built.Files.TryGetValue(trailMatPath, out byte[]? matBytes));
        string matText = ClientTextEncoding.DecodeText(matBytes);
        Assert.Contains("volumetric_mass 3.25", matText);
        Assert.Contains("volumetric_density \"Art/Textures/Mods/my-boss/smoke.dds\"", matText);
        Assert.Contains("vat_position \"Art/Textures/Mods/my-boss/pos.dds\"", matText);
        Assert.Contains("vat_frame_count 48", matText);
    }

    [Fact]
    public void NeutralVfxBuilderRejectsCaseInsensitiveReservedAndDuplicateCustomParameters()
    {
        foreach (string reservedVolKey in new[] { "Volumetric_Mass", "VOLUMETRIC_TEMPERATURE", "Volumetric_Velocity" })
        {
            Assert.Throws<ArgumentException>(() => NeutralVfxBuilder.Build(new NeutralVfxSpec
            {
                Name = "vol_case_clash",
                NamespaceRoot = "Metadata/Effects/Mods/my-mod",
                Graph = new NeutralGraphSpec
                {
                    CustomParameters = new Dictionary<string, double[]> { [reservedVolKey] = [2.0] },
                },
                Volumetric = new NeutralVolumetricSpec { Mass = 1.0 },
            }));
        }

        foreach (string reservedVatKey in new[] { "Vat_Frame_Count", "VAT_FPS", "Vat_Bounds_Min" })
        {
            Assert.Throws<ArgumentException>(() => NeutralVfxBuilder.Build(new NeutralVfxSpec
            {
                Name = "vat_case_clash",
                NamespaceRoot = "Metadata/Effects/Mods/my-mod",
                Graph = new NeutralGraphSpec
                {
                    CustomParameters = new Dictionary<string, double[]> { [reservedVatKey] = [60.0] },
                },
                Vat = new NeutralVatSpec
                {
                    ModId = "my-mod",
                    PositionTexturePath = "Art/Textures/pos.dds",
                },
            }));
        }

        Assert.Throws<ArgumentException>(() => NeutralVfxBuilder.Build(new NeutralVfxSpec
        {
            Name = "dup_case_param",
            NamespaceRoot = "Metadata/Effects/Mods/my-mod",
            Emitters = [new NeutralEmitterSpec { Name = "main" }],
            Graph = new NeutralGraphSpec
            {
                CustomParameters = new Dictionary<string, double[]>
                {
                    ["my_param"] = [1.0],
                    ["MY_PARAM"] = [2.0],
                },
            },
        }));
    }

    [Fact]
    public void ShaderNodeMergerLoadStockFragmentNamesRejectsSymlinkRootAndNonRegularFiles()
    {
        string tempRoot = Directory.CreateTempSubdirectory("lece-ffx-guard-").FullName;
        try
        {
            string realDir = Directory.CreateDirectory(Path.Combine(tempRoot, "real")).FullName;
            File.WriteAllBytes(
                Path.Combine(realDir, "stock.ffx"),
                ClientTextEncoding.EncodeUtf16LeBomCrlf("FRAGMENT StockOk\n{{\n    out_color = in_color;\n}}\n"));

            string linkDir = Path.Combine(tempRoot, "link-stock");
            if (TryCreateDirectoryLink(linkDir, realDir))
            {
                try
                {
                    Assert.Throws<InvalidDataException>(() => ShaderNodeMerger.LoadStockFragmentNames(linkDir));
                }
                finally
                {
                    if (Directory.Exists(linkDir))
                    {
                        Directory.Delete(linkDir, recursive: false);
                    }
                }
            }

            if (OperatingSystem.IsLinux())
            {
                string fifoDir = Directory.CreateDirectory(Path.Combine(tempRoot, "fifo-stock")).FullName;
                string fifoPath = Path.Combine(fifoDir, "hang.ffx");
                using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "mkfifo",
                    ArgumentList = { fifoPath },
                    UseShellExecute = false,
                });
                Assert.NotNull(proc);
                proc.WaitForExit();
                Assert.Equal(0, proc.ExitCode);

                Assert.Throws<InvalidDataException>(() => ShaderNodeMerger.LoadStockFragmentNames(fifoDir));
            }
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void VfxFileGuardsOpenRegularNonSymlinkFileForReadAndFailClosedStatx()
    {
        string tempRoot = Directory.CreateTempSubdirectory("lece-open-guard-").FullName;
        try
        {
            string regularPath = Path.Combine(tempRoot, "regular.txt");
            byte[] expected = "atomic-open-ok"u8.ToArray();
            File.WriteAllBytes(regularPath, expected);

            using (FileStream fs = VfxFileGuards.OpenRegularNonSymlinkFileForRead(regularPath, "Test file"))
            {
                byte[] actual = new byte[expected.Length];
                fs.ReadExactly(actual);
                Assert.Equal(expected, actual);
            }

            string missingPath = Path.Combine(tempRoot, "missing.txt");
            Assert.Throws<FileNotFoundException>(
                () => VfxFileGuards.OpenRegularNonSymlinkFileForRead(missingPath, "Test file"));

            Assert.Throws<InvalidDataException>(
                () => VfxFileGuards.OpenRegularNonSymlinkFileForRead(tempRoot, "Test file"));

            string linkFile = Path.Combine(tempRoot, "link.txt");
            if (TryCreateFileSymlink(linkFile, regularPath))
            {
                InvalidDataException ex = Assert.Throws<InvalidDataException>(
                    () => VfxFileGuards.OpenRegularNonSymlinkFileForRead(linkFile, "Test file"));
                Assert.Contains("symbolic link or reparse point", ex.Message);
            }

            if (OperatingSystem.IsLinux())
            {
                string fifoPath = Path.Combine(tempRoot, "unbacked.fifo");
                using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "mkfifo",
                    ArgumentList = { fifoPath },
                    UseShellExecute = false,
                });
                Assert.NotNull(proc);
                proc.WaitForExit();
                Assert.Equal(0, proc.ExitCode);

                InvalidDataException fifoEx = Assert.Throws<InvalidDataException>(
                    () => VfxFileGuards.OpenRegularNonSymlinkFileForRead(fifoPath, "Test file"));
                Assert.Contains("regular file", fifoEx.Message);

                using var invalidHandle = new Microsoft.Win32.SafeHandles.SafeFileHandle(new nint(-1), false);
                Assert.Throws<InvalidDataException>(
                    () => VfxFileGuards.ValidateLinuxOpenedRegularHandle(invalidHandle, regularPath, "Test file"));
            }

            // Fail-closed Linux statx validation on errors (e.g. ENOSYS / EPERM).
            Assert.Throws<InvalidDataException>(
                () => VfxFileGuards.EnsureLinuxStatxDirectory(tempRoot, "Test dir", false, 0, 38));
            Assert.Throws<DirectoryNotFoundException>(
                () => VfxFileGuards.EnsureLinuxStatxDirectory(tempRoot, "Test dir", false, 0, 2));
            Assert.Throws<InvalidDataException>(
                () => VfxFileGuards.EnsureLinuxStatxRegularFd(regularPath, "Test file", false, 0));
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void FxGraphParserValidatesNonFiniteUiPositionExtraRootRefsAndReservedKeys()
    {
        // 1. Non-finite UiPosition rejected in ValidateDocument and Write.
        var badPosDoc = new FxGraphDocument(
            Version: 3,
            ShaderGroup: ["Material"],
            Nodes: [new FxGraphNode("AlbedoColor", 0, "PreLighting", UiPosition: [double.NaN, 10.0])],
            Links: []);
        FxGraphValidationResult posResult = FxGraphParser.ValidateDocument(badPosDoc);
        Assert.False(posResult.IsValid);
        Assert.Contains(posResult.Errors, e => e.Contains("ui_position[0]", StringComparison.Ordinal));
        Assert.Throws<InvalidDataException>(() => FxGraphParser.Write(badPosDoc));

        // 2. ExtraRootFields asset references are collected during validation.
        var extraRefDoc = new FxGraphDocument(
            Version: 3,
            ShaderGroup: ["Material"],
            Nodes: [new FxGraphNode("AlbedoColor", 0, "PreLighting")],
            Links: [],
            ExtraRootFields: new Dictionary<string, JsonElement>
            {
                ["custom_tex"] = JsonSerializer.SerializeToElement("Art/Textures/Mods/my-mod/extra.dds"),
                ["custom_mat"] = JsonSerializer.SerializeToElement("Metadata/Effects/Mods/my-mod/extra.mat"),
            });
        FxGraphValidationResult extraResult = FxGraphParser.ValidateDocument(extraRefDoc);
        Assert.True(extraResult.IsValid, string.Join("; ", extraResult.Errors));
        Assert.Contains("Art/Textures/Mods/my-mod/extra.dds", extraResult.ReferencedTextures);
        Assert.Contains("Metadata/Effects/Mods/my-mod/extra.mat", extraResult.ReferencedMaterials);

        // 3. Reserved root keys in ExtraRootFields are rejected on Write.
        foreach (string reserved in new[] { "version", "shader_group", "nodes", "links", "custom_parameter" })
        {
            var reservedDoc = new FxGraphDocument(
                Version: 3,
                ShaderGroup: ["Material"],
                Nodes: [new FxGraphNode("AlbedoColor", 0, "PreLighting")],
                Links: [],
                ExtraRootFields: new Dictionary<string, JsonElement>
                {
                    [reserved] = JsonSerializer.SerializeToElement(123),
                });
            Assert.Throws<InvalidDataException>(() => FxGraphParser.Write(reservedDoc));
        }
    }

    [Fact]
    public void ShaderNodeMergerRejectsPunctuationOnlyModIdAndHandlesApostrophesInComments()
    {
        byte[] stockBytes = ClientTextEncoding.EncodeUtf16LeBomCrlf(
            "FRAGMENT StockA\n{{\n    out_color = in_color;\n}}\n");

        // Punctuation-only ModId has no alphanumeric characters -> InvalidDataException.
        Assert.Throws<InvalidDataException>(() => ShaderNodeMerger.Merge(
            "shaders/renderer/nodes/effects.ffx",
            stockBytes,
            [new ShaderNodeSnippet("---", "shaders/renderer/nodes/effects.ffx", "bad.ffx", "FRAGMENT _Glow\n{{\n    out_color = in_color;\n}}\n")]));

        // Unmatched apostrophes both inside comments and outside comments (before closing '}}'
        // on the same line) must not break brace scanning.
        string apostropheSnippet =
            "FRAGMENT my_mod_Apostrophe\n" +
            "{{\n" +
            "    // don't break brace scanning when an apostrophe appears in a comment\n" +
            "    /* it's also fine inside block comments */\n" +
            "    #define MY_MOD_NOTE don't\n" +
            "    out_color = in_color; #pragma note don't }}\n";
        ShaderNodeMergeResult merged = ShaderNodeMerger.Merge(
            "shaders/renderer/nodes/effects.ffx",
            stockBytes,
            [new ShaderNodeSnippet("my-mod", "shaders/renderer/nodes/effects.ffx", "ok.ffx", apostropheSnippet)]);
        Assert.Contains("my_mod_Apostrophe", merged.AddedFragments);
    }

    [Fact]
    public void NeutralVfxBuilderTrimsAndValidatesOptionalMaterialAndMeshPaths()
    {
        NeutralVfxBuildResult built = NeutralVfxBuilder.Build(new NeutralVfxSpec
        {
            Name = "trimmed_paths",
            NamespaceRoot = "Metadata/Effects/Mods/my-mod/trimmed",
            Emitters =
            [
                new NeutralEmitterSpec
                {
                    Name = "main",
                    UpdateMaterial = "  Art/Materials/Mods/my-mod/update.mat  ",
                    RenderMaterial = "  Art/Materials/Mods/my-mod/render.mat  ",
                    ParticleMesh = "  Art/Models/Mods/my-mod/shard.sm  ",
                },
            ],
            Trails =
            [
                new NeutralTrailSpec
                {
                    Name = "ribbon",
                    Material = "  Art/Materials/Mods/my-mod/trail.mat  ",
                },
            ],
        });

        PetDocument pet = VfxAssetParser.ParsePet(built.Files[built.PetVirtualPath]);
        GpuEmittersDocument gpu = VfxAssetParser.ParseGpuEmitters(pet.GpuJson!);
        GpuEmitterDefinition em = Assert.Single(gpu.Emitters);
        Assert.Equal("art/materials/mods/my-mod/update.mat", em.UpdateMaterial);
        Assert.Equal("art/materials/mods/my-mod/render.mat", em.RenderPasses[0].RenderMaterial);
        Assert.Equal("art/models/mods/my-mod/shard.sm", em.ParticleMesh);

        TrlDocument trl = VfxAssetParser.ParseTrl(built.Files[built.TrailVirtualPath!]);
        TrlTrailBlock block = Assert.Single(trl.Trails);
        Assert.Equal("art/materials/mods/my-mod/trail.mat", block.MaterialPath);

        // Invalid optional paths (traversal, absolute, control chars) must be rejected.
        Assert.Throws<ArgumentException>(() => NeutralVfxBuilder.Build(new NeutralVfxSpec
        {
            Name = "bad_mat",
            NamespaceRoot = "Metadata/Effects/Mods/my-mod/bad",
            Emitters = [new NeutralEmitterSpec { Name = "main", UpdateMaterial = "../escape.mat" }],
        }));
        Assert.Throws<ArgumentException>(() => NeutralVfxBuilder.Build(new NeutralVfxSpec
        {
            Name = "bad_trail_ctrl",
            NamespaceRoot = "Metadata/Effects/Mods/my-mod/bad",
            Emitters = [new NeutralEmitterSpec { Name = "main" }],
            Trails = [new NeutralTrailSpec { Name = "ribbon", Material = " \n " }],
        }));
    }

    private static bool TryCreateFileSymlink(string linkPath, string targetFile)
    {
        try
        {
            File.CreateSymbolicLink(linkPath, targetFile);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool TryCreateDirectoryLink(string linkPath, string targetDir)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetDir);
            return true;
        }
        catch (Exception) when (OperatingSystem.IsWindows())
        {
            using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{linkPath}\" \"{targetDir}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            proc?.WaitForExit();
            return proc?.ExitCode == 0 && Directory.Exists(linkPath);
        }
        catch (Exception)
        {
            return false;
        }
    }
}
