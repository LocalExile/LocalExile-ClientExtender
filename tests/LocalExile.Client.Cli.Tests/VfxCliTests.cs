using LocalExile.Client.AssetPipeline.Vfx;
using LocalExile.Client.Sdk.Engine;
using Xunit;

namespace LocalExile.Client.Cli.Tests;

public sealed class VfxCliTests
{
    [Fact]
    public void BuildVfxAndValidateVfxRoundTripDirectory()
    {
        string tempRoot = Directory.CreateTempSubdirectory("lece-vfx-cli-").FullName;
        try
        {
            string specPath = Path.Combine(tempRoot, "boss_beam.vfx.json");
            string outDir = Path.Combine(tempRoot, "out");
            var spec = new NeutralVfxSpec
            {
                Name = "boss_beam",
                NamespaceRoot = "Metadata/Effects/Mods/my-boss/beam",
                Emitters =
                [
                    new NeutralEmitterSpec
                    {
                        Name = "embers",
                        EmitterDurationMin = 0.25,
                        EmitterDurationMax = 0.75,
                    },
                ],
                Trails = [new NeutralTrailSpec { Name = "ribbon", Width = 10.0, Lifetime = 0.3, Segments = 12 }],
                Volumetric = new NeutralVolumetricSpec
                {
                    Mass = 1.5,
                    Temperature = 600.0,
                    Velocity = [0.0, 2.0, 0.0],
                    Viscosity = 0.2,
                    DensityTexturePath = "Art/Textures/Mods/my-boss/smoke.dds",
                },
                Vat = new NeutralVatSpec
                {
                    ModId = "my-boss",
                    PositionTexturePath = "Art/Textures/Mods/my-boss/vat_pos.dds",
                    NormalTexturePath = "Art/Textures/Mods/my-boss/vat_nrm.dds",
                    FrameCount = 60,
                    Fps = 30.0,
                },
            };
            File.WriteAllText(specPath, spec.ToJson());

            using var buildOut = new StringWriter();
            using var buildErr = new StringWriter();
            int buildCode = NativeModsCliApp.Run(["build-vfx", specPath, "--out", outDir], buildOut, buildErr);

            Assert.Equal(NativeModsCliApp.ExitSuccess, buildCode);
            Assert.Empty(buildErr.ToString());
            string buildSummary = buildOut.ToString();
            Assert.Contains("Built VFX 'boss_beam'", buildSummary);
            Assert.Contains("boss_beam.pet", buildSummary);
            Assert.Contains("boss_beam.fxgraph", buildSummary);
            Assert.Contains("boss_beam.trl", buildSummary);
            Assert.Contains("boss_beam_vat.ffx", buildSummary);

            string petFile = Path.Combine(outDir, "metadata", "effects", "mods", "my-boss", "beam", "boss_beam.pet");
            string graphFile = Path.Combine(
                outDir, "metadata", "effects", "mods", "my-boss", "beam", "boss_beam.fxgraph");
            Assert.True(File.Exists(petFile));
            Assert.True(File.Exists(graphFile));

            using var valDirOut = new StringWriter();
            using var valDirErr = new StringWriter();
            int valDirCode = NativeModsCliApp.Run(["validate-vfx", outDir], valDirOut, valDirErr);

            Assert.Equal(NativeModsCliApp.ExitSuccess, valDirCode);
            Assert.Empty(valDirErr.ToString());
            Assert.Contains("VFX validation VALID: 3 file(s), 0 error(s)", valDirOut.ToString());

            using var valSingleOut = new StringWriter();
            using var valSingleErr = new StringWriter();
            int valSingleCode = NativeModsCliApp.Run(["validate-vfx", petFile], valSingleOut, valSingleErr);
            Assert.Equal(NativeModsCliApp.ExitSuccess, valSingleCode);
            Assert.Contains("VFX validation VALID: 1 file(s), 0 error(s)", valSingleOut.ToString());
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void BuildVfxRejectsTraversalAndUnknownStockNodes()
    {
        string tempRoot = Directory.CreateTempSubdirectory("lece-vfx-cli-err-").FullName;
        try
        {
            string outDir = Path.Combine(tempRoot, "out");
            string traversalSpec = Path.Combine(tempRoot, "evil.json");
            File.WriteAllText(traversalSpec, """
                {
                  "name": "../escape",
                  "namespaceRoot": "Metadata/Effects/Mods/my-boss",
                  "emitters": [ { "name": "main" } ]
                }
                """);

            using var err1 = new StringWriter();
            int code1 = NativeModsCliApp.Run(["build-vfx", traversalSpec, "--out", outDir], TextWriter.Null, err1);
            Assert.Equal(NativeModsCliApp.ExitFailure, code1);
            Assert.Contains("Error:", err1.ToString());
            Assert.False(Directory.Exists(outDir));

            string stockNodesDir = Directory.CreateDirectory(Path.Combine(tempRoot, "stock-nodes")).FullName;
            File.WriteAllBytes(
                Path.Combine(stockNodesDir, "effects.ffx"),
                ClientTextEncoding.EncodeUtf16LeBomCrlf(
                    "FRAGMENT StockOnly\n{{\n    out_color = in_color;\n}}\n"));

            string unknownNodeSpec = Path.Combine(tempRoot, "unknown.json");
            File.WriteAllText(unknownNodeSpec, """
                {
                  "name": "custom_glow",
                  "namespaceRoot": "Metadata/Effects/Mods/my-boss",
                  "emitters": [ { "name": "main" } ],
                  "graph": { "customNodeType": "MissingFragment" }
                }
                """);

            using var err2 = new StringWriter();
            int code2 = NativeModsCliApp.Run(
                ["build-vfx", unknownNodeSpec, "--out", outDir, "--stock-nodes", stockNodesDir],
                TextWriter.Null,
                err2);
            Assert.Equal(NativeModsCliApp.ExitFailure, code2);
            Assert.Contains("MissingFragment", err2.ToString());

            using var err3 = new StringWriter();
            int code3 = NativeModsCliApp.Run(["build-vfx", unknownNodeSpec], TextWriter.Null, err3);
            Assert.Equal(NativeModsCliApp.ExitUsageError, code3);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void ValidateVfxReportsPerFileErrorsAndChecksStockNodes()
    {
        string tempRoot = Directory.CreateTempSubdirectory("lece-vfx-val-").FullName;
        try
        {
            string stockNodesDir = Directory.CreateDirectory(Path.Combine(tempRoot, "stock-nodes")).FullName;
            File.WriteAllBytes(
                Path.Combine(stockNodesDir, "effects.ffx"),
                ClientTextEncoding.EncodeUtf16LeBomCrlf(
                    "FRAGMENT StockKnown\n{{\n    out_color = in_color;\n}}\n"));

            string vfxDir = Directory.CreateDirectory(Path.Combine(tempRoot, "vfx")).FullName;
            string badGraph = Path.Combine(vfxDir, "bad.fxgraph");
            File.WriteAllBytes(badGraph, FxGraphParser.Write(new FxGraphDocument(
                Version: 3,
                ShaderGroup: ["Material"],
                Nodes: [new FxGraphNode("UnknownCustomNode", 0)],
                Links: [])));

            string badPet = Path.Combine(vfxDir, "bad.pet");
            File.WriteAllText(badPet, "version 5\n0\n");

            using var outDir = new StringWriter();
            using var errDir = new StringWriter();
            int code = NativeModsCliApp.Run(
                ["validate-vfx", vfxDir, "--stock-nodes", stockNodesDir],
                outDir,
                errDir);

            Assert.Equal(NativeModsCliApp.ExitFailure, code);
            string errors = errDir.ToString();
            Assert.Contains("[ERROR] bad.fxgraph:", errors);
            Assert.Contains("UnknownCustomNode", errors);
            Assert.Contains("[ERROR] bad.pet:", errors);
            Assert.Contains("VFX validation FAILED: 2 file(s)", outDir.ToString());

            string txtFile = Path.Combine(tempRoot, "notes.txt");
            File.WriteAllText(txtFile, "not a vfx file");
            using var errExt = new StringWriter();
            Assert.Equal(
                NativeModsCliApp.ExitFailure,
                NativeModsCliApp.Run(["validate-vfx", txtFile], TextWriter.Null, errExt));
            Assert.Contains("Unsupported VFX extension", errExt.ToString());

            using var helpOut = new StringWriter();
            Assert.Equal(
                NativeModsCliApp.ExitSuccess,
                NativeModsCliApp.Run(["validate-vfx", "--help"], helpOut, TextWriter.Null));
            Assert.Contains("nativemods validate-vfx", helpOut.ToString());
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void BuildVfxAndValidateVfxVatBundleWithStockNodesRoundTrip()
    {
        string tempRoot = Directory.CreateTempSubdirectory("lece-vfx-vat-cli-").FullName;
        try
        {
            string stockNodesDir = Directory.CreateDirectory(Path.Combine(tempRoot, "stock-nodes")).FullName;
            File.WriteAllBytes(
                Path.Combine(stockNodesDir, "EFFECTS.FFX"),
                ClientTextEncoding.EncodeUtf16LeBomCrlf(
                    "FRAGMENT StockOnly\n{{\n    out_color = in_color;\n}}\n"));

            string specPath = Path.Combine(tempRoot, "pillar.vfx.json");
            string outDir = Path.Combine(tempRoot, "out");
            var spec = new NeutralVfxSpec
            {
                Name = "PillarShatter",
                NamespaceRoot = "Metadata/Effects/Mods/my-boss/shatter",
                Vat = new NeutralVatSpec
                {
                    ModId = "my-boss",
                    PositionTexturePath = "Art/Textures/Mods/my-boss/shatter_pos.dds",
                    NormalTexturePath = "Art/Textures/Mods/my-boss/shatter_nrm.dds",
                    FrameCount = 60,
                    Fps = 30.0,
                },
            };
            File.WriteAllText(specPath, spec.ToJson());

            using var buildOut = new StringWriter();
            using var buildErr = new StringWriter();
            int buildCode = NativeModsCliApp.Run(
                ["build-vfx", specPath, "--out", outDir, "--stock-nodes", stockNodesDir],
                buildOut,
                buildErr);
            Assert.Equal(NativeModsCliApp.ExitSuccess, buildCode);
            Assert.Empty(buildErr.ToString());

            string upperPet = Path.Combine(outDir, "EXTRA.PET");
            File.WriteAllBytes(
                upperPet,
                VfxAssetParser.WritePet(new PetDocument(5, []) { GpuJson = "{\"gpu_emitters\":[]}" }));

            using var valOut = new StringWriter();
            using var valErr = new StringWriter();
            int valCode = NativeModsCliApp.Run(
                ["validate-vfx", outDir, "--stock-nodes", stockNodesDir],
                valOut,
                valErr);
            Assert.Equal(NativeModsCliApp.ExitSuccess, valCode);
            Assert.Empty(valErr.ToString());
            Assert.Contains("VFX validation VALID: 3 file(s), 0 error(s)", valOut.ToString());
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void BuildAndValidateVfxRejectJsonNullsAndOversizedFiles()
    {
        string tempRoot = Directory.CreateTempSubdirectory("lece-vfx-limits-").FullName;
        try
        {
            string outDir = Path.Combine(tempRoot, "out");
            string nullElemSpec = Path.Combine(tempRoot, "null_elem.json");
            File.WriteAllText(nullElemSpec, """
                {
                  "name": "x",
                  "namespaceRoot": "Metadata/Effects/Mods/m",
                  "emitters": [ null ]
                }
                """);

            using var err1 = new StringWriter();
            int code1 = NativeModsCliApp.Run(["build-vfx", nullElemSpec, "--out", outDir], TextWriter.Null, err1);
            Assert.Equal(NativeModsCliApp.ExitFailure, code1);
            Assert.Contains("Error:", err1.ToString());

            string dupKeySpec = Path.Combine(tempRoot, "dup_keys.json");
            File.WriteAllText(dupKeySpec, """
                {
                  "name": "safe",
                  "name": "other",
                  "namespaceRoot": "Metadata/Effects/Mods/m",
                  "emitters": [ { "name": "e1" } ]
                }
                """);
            using var errDup = new StringWriter();
            int codeDup = NativeModsCliApp.Run(["build-vfx", dupKeySpec, "--out", outDir], TextWriter.Null, errDup);
            Assert.Equal(NativeModsCliApp.ExitFailure, codeDup);
            Assert.Contains("Error:", errDup.ToString());

            string hugeSpec = Path.Combine(tempRoot, "huge.vfx.json");
            using (FileStream fs = File.Create(hugeSpec))
            {
                fs.SetLength(17L * 1024 * 1024);
            }

            using var err2 = new StringWriter();
            int code2 = NativeModsCliApp.Run(["build-vfx", hugeSpec, "--out", outDir], TextWriter.Null, err2);
            Assert.Equal(NativeModsCliApp.ExitFailure, code2);
            Assert.Contains("exceeds maximum allowed size", err2.ToString());

            string hugePet = Path.Combine(tempRoot, "huge.pet");
            using (FileStream fs = File.Create(hugePet))
            {
                fs.SetLength(33L * 1024 * 1024);
            }

            using var err3 = new StringWriter();
            int code3 = NativeModsCliApp.Run(["validate-vfx", hugePet], TextWriter.Null, err3);
            Assert.Equal(NativeModsCliApp.ExitFailure, code3);
            Assert.Contains("exceeds maximum allowed size", err3.ToString());
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void ValidateVfxReportsSiblingFfxErrorsWithoutAbortingRemainingFiles()
    {
        string tempRoot = Directory.CreateTempSubdirectory("lece-vfx-ffx-err-").FullName;
        try
        {
            string stockDir = Directory.CreateDirectory(Path.Combine(tempRoot, "stock")).FullName;
            File.WriteAllBytes(
                Path.Combine(stockDir, "stock.ffx"),
                ClientTextEncoding.EncodeUtf16LeBomCrlf("FRAGMENT StockA\n{{\n    out_color = in_color;\n}}\n"));

            string vfxDir = Directory.CreateDirectory(Path.Combine(tempRoot, "vfx")).FullName;
            // Bad encoding (UTF-8 without BOM)
            File.WriteAllText(
                Path.Combine(vfxDir, "bad_enc.ffx"),
                "FRAGMENT BadEnc\r\n{{\r\n    out_color = in_color;\r\n}}\r\n");
            // Bad syntax (unclosed block)
            File.WriteAllBytes(
                Path.Combine(vfxDir, "bad_syntax.ffx"),
                ClientTextEncoding.EncodeUtf16LeBomCrlf("FRAGMENT BrokenNode\n{{\n    out_color = in_color;\n"));
            // Valid .pet plus invalid .pet so we prove remaining files are still validated.
            File.WriteAllBytes(
                Path.Combine(vfxDir, "ok.pet"),
                VfxAssetParser.WritePet(new PetDocument(5, []) { GpuJson = "{\"gpu_emitters\":[]}" }));
            File.WriteAllText(Path.Combine(vfxDir, "bad.pet"), "version 5\n0\n");

            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            int code = NativeModsCliApp.Run(["validate-vfx", vfxDir, "--stock-nodes", stockDir], stdout, stderr);

            Assert.Equal(NativeModsCliApp.ExitFailure, code);
            string err = stderr.ToString();
            Assert.Contains("[ERROR] bad_enc.ffx:", err);
            Assert.Contains("[ERROR] bad_syntax.ffx:", err);
            Assert.DoesNotContain("<memory>", err);
            Assert.Contains("[ERROR] bad.pet:", err);
            Assert.Contains("VFX validation FAILED: 2 file(s)", stdout.ToString());
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }
}
