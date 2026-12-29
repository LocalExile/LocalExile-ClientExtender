using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Objects;
using Xunit;

namespace LocalExile.Client.AssetPipeline.Tests.Codecs;

public sealed class ObjFileGealCodecTests
{
    private static readonly ObjFileCodec ObjCodec = ObjFileCodec.Instance;

    [Fact]
    public void Geal_RoundTrip_AllConstructsPreserveTokenStream()
    {
        const string scriptSrc = """
            local count = 0;
            local offset = [-1, 2];
            if (!IsDead() && (count + 2 * 3 >= 5 || flag [+] 1 != 0))
            {
                count += 1;
                DoAction(<root>, = 0, (x, y) { return x - y; },) {
                    Emit("hit", arr[0].value, 1.5f);
                };
            }
            else
                return;
            ;
            """;

        IReadOnlyList<GealToken> originalTokens = GealAstCodec.Tokenize(scriptSrc);
        GealScript parsed = GealAstCodec.Parse(scriptSrc);
        Assert.Empty(GealAstCodec.Validate(parsed, "test.ot"));

        string formatted = GealAstCodec.Format(parsed);
        IReadOnlyList<GealToken> roundTrippedTokens = GealAstCodec.Tokenize(formatted);

        Assert.Equal(
            originalTokens.Select(static t => (t.Kind, t.Value)),
            roundTrippedTokens.Select(static t => (t.Kind, t.Value)));
    }

    [Fact]
    public void ObjFile_RoundTrip_PreservesEncodingCommentsExtendsAndGeal()
    {
        const string source = """
            version 2
            abstract
            extends "Metadata/Monsters/Monster"

            // Header comment
            Base
            {
                tag = "undead"
                base_flag
            }

            GEAL
            {
                on_spawn =
                {
                    local x = 1;
                    PlayEffect("Art/Effects/spawn.pet", x);
                }
            }
            """;

        byte[] inputBytes = AssetTextEncoding.EncodeUtf16LeCrlf(source, includeBom: true);
        ObjFileDocument doc = ObjCodec.Parse(inputBytes, "Metadata/Monsters/Zombie.ot");
        Assert.Empty(ObjCodec.Validate(doc, "Metadata/Monsters/Zombie.ot"));

        Assert.Equal(2, doc.Version);
        Assert.True(doc.IsAbstract);
        Assert.Equal(["Metadata/Monsters/Monster"], doc.Extends);
        Assert.Contains(doc.Entries, static e => e is ObjCommentEntry c && c.Text == "// Header comment");

        byte[] written = ObjCodec.Write(doc);
        Assert.Empty(AssetTextEncoding.ValidateUtf16LeCrlf(written, expectBom: true, "Metadata/Monsters/Zombie.ot"));

        ObjFileDocument reparsed = ObjCodec.Parse(written, "Metadata/Monsters/Zombie.ot");
        Assert.Equal(ObjFileCodec.Format(doc), ObjFileCodec.Format(reparsed));
    }

    [Fact]
    public void ObjFile_ResolveInheritance_MergesAndDetectsCycles()
    {
        var files = new Dictionary<string, ObjFileDocument>(StringComparer.OrdinalIgnoreCase)
        {
            ["Metadata/Base.ot"] = ObjFileCodec.ParseText("""
                version 2
                Base
                {
                    tag = "base"
                    life = 100
                }
                """),
            ["Metadata/Derived.ot"] = ObjFileCodec.ParseText("""
                version 2
                extends "Metadata/Base"
                Base
                {
                    life = 250
                }
                """),
            ["Metadata/CycleA.ot"] = ObjFileCodec.ParseText("""
                version 2
                extends "Metadata/CycleB"
                """),
            ["Metadata/CycleB.ot"] = ObjFileCodec.ParseText("""
                version 2
                extends "Metadata/CycleA"
                """),
        };

        ObjFileDocument? merged = ObjFileCodec.ResolveInheritance(
            "Metadata/Derived.ot",
            p => files.GetValueOrDefault(p),
            out IReadOnlyList<AssetDiagnostic> mergeDiags);

        Assert.NotNull(merged);
        Assert.Empty(mergeDiags);
        ObjSectionEntry baseSec = Assert.IsType<ObjSectionEntry>(Assert.Single(merged.Entries));
        Assert.Contains(baseSec.Entries, static e => e is ObjKeyValueEntry kv && kv.Key == "tag" && kv.Value == "\"base\"");
        Assert.Contains(baseSec.Entries, static e => e is ObjKeyValueEntry kv && kv.Key == "life" && kv.Value == "250");

        _ = ObjFileCodec.ResolveInheritance(
            "Metadata/CycleA.ot",
            p => files.GetValueOrDefault(p),
            out IReadOnlyList<AssetDiagnostic> cycleDiags);
        Assert.Contains(cycleDiags, d => d.Code == "OBJ002" && d.Severity == AssetDiagnosticSeverity.Error);
    }

    [Fact]
    public void NegativeControls_MalformedGealAndObjThrow()
    {
        Assert.Throws<InvalidDataException>(() => GealAstCodec.Parse("if (x { return; }"));
        Assert.Throws<InvalidDataException>(() => GealAstCodec.Parse("local x = 1"));
        Assert.Throws<InvalidDataException>(() => GealAstCodec.Parse("foo @ bar;"));
        Assert.Throws<InvalidDataException>(() => ObjFileCodec.ParseText("Base { key = \"val\""));
        Assert.Throws<InvalidDataException>(() => ObjFileCodec.ParseText("Base { } }"));
    }

    [Fact]
    public void RoundTrip_Real329Bundles2ObjFiles_WhenClientPresent()
    {
        string? clientDir = PassiveSkillGraphCodecTests.ResolveStockClientDir();
        if (clientDir is null)
        {
            return;
        }

        using var reader = Bundles2Reader.Open(clientDir, bundleCacheBudgetBytes: 16L * 1024 * 1024);
        string[] extensions = [".ot", ".ao", ".aoc", ".it"];
        int totalChecked = 0;

        foreach (string ext in extensions)
        {
            int countForExt = 0;
            foreach (string path in reader.ListPaths("Metadata/"))
            {
                if (!path.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!reader.TryReadFile(path, out byte[] raw) || raw.Length == 0)
                {
                    continue;
                }

                ObjFileDocument doc = ObjCodec.Parse(raw, path);
                Assert.DoesNotContain(ObjCodec.Validate(doc, path), d => d.Severity == AssetDiagnosticSeverity.Error);

                byte[] written = ObjCodec.Write(doc);
                Assert.Empty(AssetTextEncoding.ValidateUtf16LeCrlf(written, expectBom: true, path));

                ObjFileDocument reparsed = ObjCodec.Parse(written, path);
                Assert.Equal(ObjFileCodec.Format(doc), ObjFileCodec.Format(reparsed));

                totalChecked++;
                if (++countForExt >= 5)
                {
                    break;
                }
            }
        }

        Assert.True(totalChecked >= 10, $"Expected to round-trip stock object files; checked {totalChecked}.");
    }
}
