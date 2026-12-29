using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Graphs;
using Xunit;

namespace LocalExile.Client.AssetPipeline.Tests.Codecs;

public sealed class PassiveSkillGraphCodecTests
{
    private static readonly PassiveSkillGraphCodec Codec = PassiveSkillGraphCodec.Instance;

    private static PassiveSkillGraphDocument BuildSampleGraph() => new(
        Version: 3,
        Kind: 0,
        Orbits: [1, 6, 12, 12, 40],
        Roots: [100u],
        Groups:
        [
            new PassiveSkillGraphGroup(
                X: 0f,
                Y: 0f,
                Association: 0u,
                BackgroundOverride: 0u,
                JewelPositionReference: 0,
                Nodes:
                [
                    new PassiveSkillGraphNode(100u, 0u, 0u, [101u, 102u]),
                    new PassiveSkillGraphNode(101u, 1u, 0u, [102u]),
                ]),
            new PassiveSkillGraphGroup(
                X: 250.5f,
                Y: -120.25f,
                Association: 1u,
                BackgroundOverride: 2u,
                JewelPositionReference: 1,
                Nodes:
                [
                    new PassiveSkillGraphNode(102u, 2u, 3u, []),
                ]),
        ]);

    [Fact]
    public void RoundTrip_SyntheticV3_IsByteIdenticalAndValid()
    {
        PassiveSkillGraphDocument doc = BuildSampleGraph();
        byte[] bytes = Codec.Write(doc);

        PassiveSkillGraphDocument parsed = Codec.Parse(bytes, "Metadata/PassiveSkillGraph.psg");
        byte[] rewritten = Codec.Write(parsed);

        Assert.Equal(bytes, rewritten);
        Assert.Empty(Codec.Validate(parsed, "Metadata/PassiveSkillGraph.psg"));

        IReadOnlyDictionary<uint, uint[]> adj = parsed.BuildAdjacency();
        Assert.Equal([101u, 102u], adj[100u]);
        Assert.Equal([100u, 102u], adj[101u]);
        Assert.Equal([100u, 101u], adj[102u]);
    }

    [Fact]
    public void Parse_RejectsWrongVersionTruncatedAndTrailingBytes()
    {
        byte[] valid = Codec.Write(BuildSampleGraph());

        byte[] wrongVersion = (byte[])valid.Clone();
        wrongVersion[0] = 2;
        Assert.Throws<InvalidDataException>(() => Codec.Parse(wrongVersion, "bad.psg"));

        byte[] truncated = valid[..^2];
        Assert.Throws<InvalidDataException>(() => Codec.Parse(truncated, "trunc.psg"));

        byte[] trailing = [.. valid, 0x00];
        Assert.Throws<InvalidDataException>(() => Codec.Parse(trailing, "trailing.psg"));
    }

    [Fact]
    public void Validate_DetectsDuplicateNodeMissingRootDanglingEdgeAndNonFiniteCoords()
    {
        var broken = new PassiveSkillGraphDocument(
            Version: 3,
            Kind: 0,
            Orbits: [1, 6],
            Roots: [999u],
            Groups:
            [
                new PassiveSkillGraphGroup(
                    X: float.NaN,
                    Y: 10f,
                    Association: 0u,
                    BackgroundOverride: 0u,
                    JewelPositionReference: 0,
                    Nodes:
                    [
                        new PassiveSkillGraphNode(1u, 5u, 0u, [777u]),
                        new PassiveSkillGraphNode(1u, 0u, 0u, []),
                    ]),
            ]);

        IReadOnlyList<AssetDiagnostic> diags = Codec.Validate(broken, "broken.psg");
        Assert.Contains(diags, d => d.Code == "PSG003" && d.Severity == AssetDiagnosticSeverity.Error);
        Assert.Contains(diags, d => d.Code == "PSG004" && d.Severity == AssetDiagnosticSeverity.Error);
        Assert.Contains(diags, d => d.Code == "PSG005" && d.Severity == AssetDiagnosticSeverity.Error);
        Assert.Contains(diags, d => d.Code == "PSG006" && d.Severity == AssetDiagnosticSeverity.Error);
        Assert.Contains(diags, d => d.Code == "PSG007" && d.Severity == AssetDiagnosticSeverity.Warning);
    }

    [Fact]
    public void WriteAndValidate_GuardNullCollections()
    {
        var nullOrbits = new PassiveSkillGraphDocument(3, 0, null!, [], []);
        Assert.Throws<ArgumentNullException>(() => Codec.Write(nullOrbits));
        Assert.Contains(Codec.Validate(nullOrbits, "null.psg"), d => d.Code == "PSG008" && d.Severity == AssetDiagnosticSeverity.Error);

        var nullRoots = new PassiveSkillGraphDocument(3, 0, [1], null!, []);
        Assert.Throws<ArgumentNullException>(() => Codec.Write(nullRoots));
        Assert.Contains(Codec.Validate(nullRoots, "null.psg"), d => d.Code == "PSG008" && d.Severity == AssetDiagnosticSeverity.Error);

        var nullGroups = new PassiveSkillGraphDocument(3, 0, [1], [], null!);
        Assert.Throws<ArgumentNullException>(() => Codec.Write(nullGroups));
        Assert.Contains(Codec.Validate(nullGroups, "null.psg"), d => d.Code == "PSG008" && d.Severity == AssetDiagnosticSeverity.Error);

        // Empty Orbits table must still emit PSG007 when a node references any orbit.
        var emptyOrbits = new PassiveSkillGraphDocument(
            Version: 3,
            Kind: 0,
            Orbits: [],
            Roots: [1u],
            Groups:
            [
                new PassiveSkillGraphGroup(0f, 0f, 0u, 0u, 0, [new PassiveSkillGraphNode(1u, 0u, 0u, [])]),
            ]);
        Assert.Contains(Codec.Validate(emptyOrbits, "empty_orbits.psg"),
            d => d.Code == "PSG007" && d.Severity == AssetDiagnosticSeverity.Warning);
    }

    [Fact]
    public void RoundTrip_Real329Bundles2PsgFiles_WhenClientPresent()
    {
        string? clientDir = ResolveStockClientDir();
        if (clientDir is null)
        {
            return;
        }

        using var reader = Bundles2Reader.Open(clientDir, bundleCacheBudgetBytes: 16L * 1024 * 1024);
        string[] candidates =
        [
            "Metadata/PassiveSkillGraph.psg",
            "Metadata/AtlasSkillGraph.psg",
        ];

        int verified = 0;
        foreach (string path in candidates)
        {
            if (!reader.TryReadFile(path, out byte[] raw))
            {
                continue;
            }

            PassiveSkillGraphDocument parsed = Codec.Parse(raw, path);
            byte[] rewritten = Codec.Write(parsed);
            Assert.Equal(raw, rewritten);

            IReadOnlyList<AssetDiagnostic> diags = Codec.Validate(parsed, path);
            Assert.DoesNotContain(diags, d => d.Severity == AssetDiagnosticSeverity.Error);
            verified++;
        }

        Assert.True(verified > 0, "Expected at least one .psg file in stock Bundles2.");
    }

    internal static string? ResolveStockClientDir()
    {
        string? env = Environment.GetEnvironmentVariable("POE_BUNDLES_DIR");
        if (!string.IsNullOrWhiteSpace(env))
        {
            string dir = Directory.Exists(Path.Combine(env, "Bundles2")) ? env : Path.GetDirectoryName(env) ?? env;
            if (File.Exists(Path.Combine(dir, "Bundles2", "_.index.bin")))
            {
                return dir;
            }
        }

        const string defaultDir = @"F:\Games\LocalExile Client";
        return File.Exists(Path.Combine(defaultDir, "Bundles2", "_.index.bin")) ? defaultDir : null;
    }
}
