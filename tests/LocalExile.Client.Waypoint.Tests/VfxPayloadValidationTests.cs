using System.Text;
using LocalExile.Client.Waypoint;
using Xunit;

namespace LocalExile.Client.Waypoint.Tests;

// The package validator runs the VFX parser over a mod's payload .pet/.epk/.trl files.
public sealed class VfxPayloadValidationTests
{
    private const string Dir = "Metadata/Effects/Mods/vfx-check";
    private const string Emitter = "{\r\n\tPointEmitter\r\n\t\"Art/Particles/spark.mat\"\r\n\tlifetime 1.5\r\n}\r\n";
    private static readonly byte[] GoodPet = Utf16("1\r\n" + Emitter);

    private static byte[] Utf16(string text) => [0xFF, 0xFE, .. Encoding.Unicode.GetBytes(text)];

    private static ValidationReport Validate(params (string Path, byte[] Bytes)[] files)
    {
        string temp = Path.Combine(AppContext.BaseDirectory, "val-vfx-" + Guid.NewGuid().ToString("N"));
        try
        {
            foreach ((string path, byte[] bytes) in files)
            {
                string full = Path.Combine([temp, "client", .. path.Split('/')]);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllBytes(full, bytes);
            }

            Directory.CreateDirectory(Path.Combine(temp, "client"));
            var manifest = new DualModManifest
            {
                Id = "vfx-check",
                Name = "VFX Check",
                Version = "1.0.0",
                CompatibleClientVersions = ["0.5.2-beta"],
                NativeClient = new NativeClientManifest
                {
                    SdkVersionRange = ">=0.1.0-poc <2.0.0",
                    PayloadDir = "client",
                },
            };
            File.WriteAllText(Path.Combine(temp, "mod.json"), manifest.ToJson());
            return DualModPackageValidator.ValidatePackageDirectory(temp, SemVer.Parse("0.1.0-poc"));
        }
        finally
        {
            if (Directory.Exists(temp))
            {
                Directory.Delete(temp, recursive: true);
            }
        }
    }

    private static List<ValidationDiagnostic> Vfx(ValidationReport report) =>
        report.Diagnostics.Where(d => d.Code.StartsWith("VFX", StringComparison.Ordinal)).ToList();

    [Fact]
    public void GoodFilesGetNoVfxDiagnostics()
    {
        ValidationReport report = Validate(
            ($"{Dir}/orb.pet", GoodPet),
            ($"{Dir}/orb.epk", Utf16(
                $"ParticleEffect \"a\" \"{Dir}/orb.pet\"\r\n" +
                "ParticleEffect \"b\" \"Metadata/Chests/AtlasPass/pet/box.pet\"\r\n")));

        Assert.Empty(Vfx(report));
        Assert.True(report.IsValid, string.Join(" | ", report.Errors.Select(e => e.Message)));
    }

    [Theory]
    [InlineData("bad.pet")]
    [InlineData("BAD.PET")]
    public void AParserErrorIsAVfx001Error(string name)
    {
        ValidationReport report = Validate(($"{Dir}/{name}", Utf16("2\r\n" + Emitter)));

        ValidationDiagnostic d = Assert.Single(Vfx(report));
        Assert.Equal(("VFX001", DiagnosticSeverity.Error, $"{Dir}/{name}"), (d.Code, d.Severity, d.FilePath));
        Assert.Contains($"VFX file '{Dir}/{name}':", d.Message);
        Assert.Contains("count line says 2 but the file has 1 emitter block(s)", d.Message);
        Assert.False(report.IsValid);
    }

    [Theory]
    [InlineData("a.epk", "RenderPasses\r\nAttachedObject \"<root>\" \"a/b.ao\"\r\n", "RenderPasses must be followed by a JSON object")]
    [InlineData("a.trl", "2\r\n{\r\n\tmaterial \"a/t.mat\"\r\n}\r\n", "does not match")]
    public void EachExtensionGoesToItsOwnParser(string name, string text, string message)
    {
        ValidationReport report = Validate(($"{Dir}/{name}", Utf16(text)));

        ValidationDiagnostic d = Assert.Single(Vfx(report));
        Assert.Equal("VFX001", d.Code);
        Assert.Contains(message, d.Message, StringComparison.Ordinal);
        Assert.False(report.IsValid);
    }

    [Theory]
    [InlineData("a.epk", "VFX002")]
    [InlineData("a.pet", "VFX001")]
    [InlineData("a.trl", "VFX001")]
    public void AnEmptyEpkIsOnlyAWarningButAnEmptyPetOrTrlIsAnError(string name, string code)
    {
        ValidationReport report = Validate(($"{Dir}/{name}", []));

        Assert.Equal(code, Assert.Single(Vfx(report)).Code);
        Assert.Equal(code == "VFX002", report.IsValid);
    }

    private static byte[] Encode(string encoding, string text) => encoding switch
    {
        "utf-16be-bom" => [0xFE, 0xFF, .. Encoding.BigEndianUnicode.GetBytes(text)],
        "utf-16le-no-bom" => Encoding.Unicode.GetBytes(text),
        "utf-16be-no-bom" => Encoding.BigEndianUnicode.GetBytes(text),
        "utf-8-bom" => [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(text)],
        _ => throw new ArgumentOutOfRangeException(nameof(encoding)),
    };

    [Theory]
    [InlineData("utf-16be-bom")]
    [InlineData("utf-16le-no-bom")]
    [InlineData("utf-16be-no-bom")]
    [InlineData("utf-8-bom")]
    public void EveryEncodingThePackerAcceptsIsCheckedAsTheGameGetsIt(string encoding)
    {
        ValidationReport report = Validate(
            ($"{Dir}/good.pet", Encode(encoding, "1\r\n" + Emitter)),
            ($"{Dir}/bad.pet", Encode(encoding, "2\r\n" + Emitter)));

        ValidationDiagnostic d = Assert.Single(Vfx(report));
        Assert.Equal(("VFX001", $"{Dir}/bad.pet"), (d.Code, d.FilePath));
        Assert.Contains("count line says 2", d.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void StockRainEmitterIsAllowed()
    {
        string rain = Emitter.Replace("PointEmitter", "CameraFrustumPlaneEmitter");
        Assert.Empty(Vfx(Validate(($"{Dir}/rain.pet", Utf16("1\r\n" + rain)))));
    }

    [Fact]
    public void AParserWarningIsAVfx002Warning()
    {
        ValidationReport report = Validate(($"{Dir}/empty.pet", Utf16("0\r\n")));

        ValidationDiagnostic d = Assert.Single(Vfx(report));
        Assert.Equal(("VFX002", DiagnosticSeverity.Warning), (d.Code, d.Severity));
        Assert.Contains("draws nothing", d.Message);
        Assert.True(report.IsValid);
    }

    [Fact]
    public void AUtf8FileIsReadLikeTheOverlayServesIt()
    {
        ValidationReport report = Validate(
            ($"{Dir}/utf8.pet", Encoding.UTF8.GetBytes("1\r\n" + Emitter)),
            ($"{Dir}/bad8.pet", Encoding.UTF8.GetBytes("2\r\n" + Emitter)));

        ValidationDiagnostic d = Assert.Single(Vfx(report));
        Assert.Equal(("VFX001", $"{Dir}/bad8.pet"), (d.Code, d.FilePath));
    }

    [Fact]
    public void AMissingFileInTheModsOwnNamespaceIsAVfx003Warning()
    {
        ValidationReport report = Validate(
            ($"{Dir}/orb.pet", GoodPet),
            ($"{Dir}/orb.epk", Utf16(
                $"ParticleEffect \"a\" \"{Dir}/missing.pet\"\r\n" +
                "ParticleEffect \"b\" \"metadata/effects/mods/VFX-CHECK/ORB.pet\"\r\n" +
                "ParticleEffect \"c\" \"Metadata/Effects/Mods/check/gone.pet\"\r\n" +
                "ParticleEffect \"d\" \"Metadata/Effects/Mods/other-mod/gone.pet\"\r\n" +
                "ParticleEffect \"e\" \"Metadata/Chests/stock.pet\"\r\n")));

        List<ValidationDiagnostic> vfx = Vfx(report);
        Assert.All(vfx, d => Assert.Equal(("VFX003", DiagnosticSeverity.Warning, $"{Dir}/orb.epk"), (d.Code, d.Severity, d.FilePath)));
        Assert.Collection(
            vfx,
            d => Assert.Contains($"references '{Dir}/missing.pet'", d.Message),
            d => Assert.Contains("references 'Metadata/Effects/Mods/check/gone.pet'", d.Message));
        Assert.True(report.IsValid);
    }

    [Fact]
    public void AMissingMaterialInTheModsOwnNamespaceIsAVfx003Warning()
    {
        string pet = "2\r\n" + Emitter + Emitter.Replace("Art/Particles/spark.mat", "Art/Particles/Mods/vfx-check/glow.mat");
        ValidationReport report = Validate(($"{Dir}/glow.pet", Utf16(pet)));

        ValidationDiagnostic d = Assert.Single(Vfx(report));
        Assert.Equal("VFX003", d.Code);
        Assert.Contains("references 'Art/Particles/Mods/vfx-check/glow.mat'", d.Message);

        report = Validate(($"{Dir}/glow.pet", Utf16(pet)), ("Art/Particles/Mods/vfx-check/glow.mat", [1, 2]));
        Assert.Empty(Vfx(report));
    }

    // each file references Mods/vfx-check/<x>; "present" is the file put in the payload when it exists
    [Theory]
    [InlineData("a.pet", "1\r\n{\r\n\tPointEmitter\r\n\t\"Art\\Particles\\Mods\\vfx-check\\b.mat\"\r\n}\r\n", "Art/Particles/Mods/vfx-check/b.mat")]
    [InlineData("a.epk", "ParticleEffect \"a\" \"Metadata\\Effects\\Mods\\vfx-check\\x.pet\"\r\n", "Metadata/Effects/Mods/vfx-check/x.pet")]
    [InlineData("a.epk", "ParticleEffect \"a\" \"/Metadata/Effects/Mods/vfx-check/x.pet\"\r\n", "Metadata/Effects/Mods/vfx-check/x.pet")]
    [InlineData("a.trl", "1\r\n{\r\n\tmaterial \"Art/Particles/Mods/vfx-check/t.mat\"\r\n}\r\n", "Art/Particles/Mods/vfx-check/t.mat")]
    [InlineData("a.epk", "RenderPasses\r\n{\n  \"passes\": [\n    { \"is_main\": false, \"type\": \"StandAlone\", \"filename\": \"Art/Particles/Mods/vfx-check/skin.mat\" }\n  ]\n}\n", "Art/Particles/Mods/vfx-check/skin.mat")]
    [InlineData("a.pet", "1\r\n{\r\n\tPointEmitter\r\n\t\"Art/Particles/Mods/vfx-check/Glow.mat\"\r\n}\r\n", "art/particles/mods/VFX-CHECK/glow.MAT")]
    public void EveryReferenceFormIsLookedUpInThePayload(string name, string text, string present)
    {
        ValidationReport missing = Validate(($"{Dir}/{name}", Utf16(text)));
        ValidationReport found = Validate(($"{Dir}/{name}", Utf16(text)), (present, present.EndsWith(".pet", StringComparison.Ordinal) ? GoodPet : [1, 2]));

        Assert.Equal("VFX003", Assert.Single(Vfx(missing)).Code);
        Assert.Empty(Vfx(found));
    }

    [Fact]
    public void InvalidEscapedUnicodeInARenderPassReportsAVfxError()
    {
        const string epk = "RenderPasses\r\n{\r\n\"passes\":[{\"type\":\"Append\",\"filename\":\"\\uD800\"}]\r\n}\r\n";
        ValidationReport report = Validate(($"{Dir}/bad.epk", Utf16(epk)));

        Assert.Equal("VFX001", Assert.Single(Vfx(report)).Code);
        Assert.False(report.IsValid);
    }

    [Fact]
    public void RepeatedReferencesAreComparedAfterPathNormalization()
    {
        string epk = $"ParticleEffect \"a\" \"/{Dir}/missing.pet\"\r\nParticleEffect \"b\" \"{Dir}/missing.pet\"\r\n";
        ValidationReport report = Validate(($"{Dir}/orb.epk", Utf16(epk)));

        Assert.Equal("VFX003", Assert.Single(Vfx(report)).Code);
    }

    [Fact]
    public void ARepeatedReferenceIsReportedOnce()
    {
        string pet = "2\r\n" + string.Concat(Enumerable.Repeat(Emitter.Replace("Art/Particles/spark.mat", "Art/Particles/Mods/vfx-check/glow.mat"), 2));
        ValidationReport report = Validate(($"{Dir}/glow.pet", Utf16(pet)));

        Assert.Single(Vfx(report));
    }
}
