using System.Text.Json;
using Xunit;

namespace LocalExile.Client.Waypoint.Tests;

public sealed class RuntimeEffectTests : IDisposable
{
    private static readonly string[] Versions = ["0.8.0-beta"];
    private const string Effect = "Metadata/Effects/Mods/test-aura/glow.epk";
    private readonly string _root = Directory.CreateTempSubdirectory("runtime-effects-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private ValidationReport Audit(string? declarations = null, string? assembly = "managed", string path = Effect)
    {
        var client = new Dictionary<string, object> { ["datPatches"] = new[] { "patches/a.datpatch.json" } };
        if (declarations is not null)
            client["runtimeAssets"] = JsonSerializer.Deserialize<JsonElement>(declarations);
        if (assembly is not null)
        {
            const string name = "test-aura.Client.dll";
            client["assembly"] = name;
            if (assembly == "managed")
                File.Copy(typeof(RuntimeEffectTests).Assembly.Location, Path.Combine(_root, name), overwrite: true);
            if (assembly == "invalid")
                File.WriteAllText(Path.Combine(_root, name), "not a DLL");
        }

        File.WriteAllText(Path.Combine(_root, "mod.json"), JsonSerializer.Serialize(new
        {
            id = "test-aura", name = "Aura", version = "1.0.0", compatibleClientVersions = Versions,
            nativeClient = client
        }));
        string dir = Directory.CreateDirectory(Path.Combine(_root, "client", "patches")).FullName;
        var row = new { key = "glow", cloneFromId = "celestial_spectres",
            fields = new { Id = "test_glow", EPKFile = path, EPKFiles1 = new[] { path } } };
        File.WriteAllText(Path.Combine(dir, "a.datpatch.json"), JsonSerializer.Serialize(new
        {
            schemaVersion = 1, modId = "test-aura", tables = new { BuffVisuals = new { append = new[] { row } } }
        }));
        return DualModPackageValidator.ValidatePackageDirectory(_root);
    }

    [Fact]
    public void PayloadReferencesRespectExactRuntimeDeclarations()
    {
        const string particle = "Metadata/Effects/Mods/test-aura/spark.pet";
        string file = Path.Combine(_root, "client", Effect);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, $"ParticleEffect \"a\" \"{particle}\"\r\n", System.Text.Encoding.Unicode);
        Assert.Contains(Audit().Warnings, d => d.Code == "VFX003");
        Assert.Empty(Audit(JsonSerializer.Serialize(new[] { particle })).Diagnostics);
        Assert.Contains(Audit("[]").Errors, d => d.Code == "VFX003");
        Assert.Contains(Audit(JsonSerializer.Serialize(new[] { Effect })).Errors, d => d.Code == "VFX004");
    }

    [Fact]
    public void LegacyDllWarnsOnlyOnceForRepeatedReferences()
    {
        var result = Audit();
        Assert.Empty(result.Errors);
        Assert.Single(result.Warnings, d => d.Code == "VFX005");
    }

    [Fact]
    public void StrictListOnlyAcceptsNamedEffects()
    {
        var result = Audit(JsonSerializer.Serialize(new[] { Effect }));
        Assert.Empty(result.Diagnostics);
        Assert.Contains(Audit("[]").Errors, d => d.Code == "DAT035");
        Assert.Contains(Audit("""["Mods/test-aura/different.epk"]""").Errors, d => d.Code == "DAT035");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("missing")]
    [InlineData("invalid")]
    public void NoManagedClientCannotClaimRuntimeAssets(string? assembly)
    {
        Assert.Contains(Audit(assembly: assembly).Errors, d => d.Code == "DAT035");
        Assert.Contains(Audit(JsonSerializer.Serialize(new[] { Effect }), assembly).Errors, d => d.Code == "VFX004");
    }

    [Theory]
    [InlineData("Metadata/Effects/Mods/aura/glow.epk")]
    [InlineData("Mods/other/Mods/test-aura/glow.epk")]
    [InlineData("Mods/test-aura/Mods/other/glow.epk")]
    [InlineData("Mods/test-aura/../other/glow.epk")]
    [InlineData("Mods/test-aura/glow.epk.exe")]
    [InlineData("Mods/test-aura/trick\".epk")]
    [InlineData("Mods/test-aura/glow.dds")]
    public void ForeignUnsafeAndNonEffectPathsStayBlocked(string path)
    {
        Assert.Contains(Audit(path: path).Errors, d => d.Code == "DAT035");
        Assert.Contains(Audit(JsonSerializer.Serialize(new[] { path })).Errors, d => d.Code == "VFX004");
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[null]")]
    [InlineData("false")]
    [InlineData("""["Mods/test-aura/file.pet","Mods/test-aura/FILE.pet"]""")]
    public void BadListsCannotFallBackToLegacy(string declarations)
    {
        var result = Audit(declarations);
        Assert.False(result.IsValid);
        Assert.DoesNotContain(result.Warnings, d => d.Code == "VFX005");
    }

    [Fact]
    public void ValidateManifestEnforcesRuntimeAssetsWithoutDuplicatesInPackageAudit()
    {
        var baseManifest = new DualModManifest
        {
            Id = "test-aura", Name = "Aura", Version = "1.0.0", CompatibleClientVersions = Versions,
            NativeClient = new NativeClientManifest { RuntimeAssets = [] }
        };
        Assert.Empty(DualModPackageValidator.ValidateManifest(baseManifest).Errors);

        var noAsm = baseManifest with
        {
            NativeClient = new NativeClientManifest { RuntimeAssets = [Effect] }
        };
        Assert.Single(DualModPackageValidator.ValidateManifest(noAsm).Errors, d => d.Code == "VFX004");

        var badPaths = baseManifest with
        {
            NativeClient = new NativeClientManifest
            {
                Assembly = "test-aura.Client.dll",
                RuntimeAssets =
                [
                    "Metadata\\Effects\\Mods\\test-aura\\glow.epk",
                    " Mods/test-aura/glow.epk",
                    "/Mods/test-aura/glow.epk",
                    "Mods/test-aura//glow.epk",
                    "Mods/test-aura/./glow.epk",
                    "Mods/test-aura/.epk",
                    "Mods/test-aura/trail.trl",
                    "MODS/TEST-AURA/TRAIL.TRL",
                ]
            }
        };
        Assert.Equal(7, DualModPackageValidator.ValidateManifest(badPaths).Errors.Count(d => d.Code == "VFX004"));

        // Package audit must not duplicate manifest-level VFX004 diagnostics.
        var noAsmPkg = Audit(JsonSerializer.Serialize(new[] { Effect }), assembly: null);
        Assert.Single(noAsmPkg.Errors, d => d.Code == "VFX004");

        // Stock effects pass cleanly under strict empty runtimeAssets.
        var stockEffect = Audit("[]", path: "Metadata/Effects/Spells/fireball/fireball.epk");
        Assert.Empty(stockEffect.Diagnostics);

        // Case-insensitive matching works for declared effects.
        var mixedCase = Audit(JsonSerializer.Serialize(new[] { Effect.ToUpperInvariant() }));
        Assert.Empty(mixedCase.Diagnostics);
    }

    [Fact]
    public void ModNamedModsCanOwnEffectsWithoutAllowingNestedModsSegment()
    {
        var valid = new DualModManifest
        {
            Id = "mods", Name = "Mods", Version = "1.0.0", CompatibleClientVersions = Versions,
            NativeClient = new NativeClientManifest { Assembly = "mods.Client.dll", RuntimeAssets = ["Mods/mods/glow.trl"] }
        };
        Assert.Empty(DualModPackageValidator.ValidateManifest(valid).Errors);

        var nested = valid with
        {
            NativeClient = new NativeClientManifest { Assembly = "mods.Client.dll", RuntimeAssets = ["Mods/mods/Mods/other/glow.trl"] }
        };
        Assert.Single(DualModPackageValidator.ValidateManifest(nested).Errors, d => d.Code == "VFX004");
    }
}
