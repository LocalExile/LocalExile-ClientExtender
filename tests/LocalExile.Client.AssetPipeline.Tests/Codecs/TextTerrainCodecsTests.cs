using System.Text;
using System.Text.Json.Nodes;
using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Terrain;
using Xunit;

namespace LocalExile.Client.AssetPipeline.Tests.Codecs;

public sealed class TextTerrainCodecsTests
{
    [Fact]
    public void EnvFile_RoundTrip_HandlesTrailingCommasAndUtf16LeBomCrlf()
    {
        const string json = """
            {
              "version": 3,
              "fog": {
                "color": [0.1, 0.2, 0.3],
                "density": 0.05,
              },
            }
            """;

        byte[] input = AssetTextEncoding.EncodeUtf16LeCrlf(json, includeBom: true);
        EnvFileDocument doc = EnvFileCodec.Instance.Parse(input, "Metadata/EnvironmentSettings/test.env");
        Assert.Empty(EnvFileCodec.Instance.Validate(doc, "Metadata/EnvironmentSettings/test.env"));

        byte[] written = EnvFileCodec.Instance.Write(doc);
        Assert.Empty(AssetTextEncoding.ValidateUtf16LeCrlf(written, expectBom: true, "test.env"));

        EnvFileDocument reparsed = EnvFileCodec.Instance.Parse(written, "Metadata/EnvironmentSettings/test.env");
        Assert.Equal(EnvFileCodec.Format(doc), EnvFileCodec.Format(reparsed));

        Assert.Throws<InvalidDataException>(() => EnvFileCodec.ParseText(""));
        Assert.Throws<InvalidDataException>(() => EnvFileCodec.ParseText("[1, 2, 3]"));
        Assert.Throws<InvalidDataException>(() => EnvFileCodec.ParseText("{ bad json"));
    }

    [Fact]
    public void TerrainGraph_RoundTrip_AndNegativeControls()
    {
        const string dgr = """
            version 18
            Size: 4 4
            MasterFile: "Metadata/Terrain/Act1/Area1/master.tsi"
            Nodes: 2
            Edges: 1
            "Metadata/Terrain/Act1/Area1/rooms.rs"
            Default%: 0 0
            1 1 1 0 "start" N 1 "entrance" 0
            3 2 1 0 "exit" N 0 0
            0 1 0 100 0 "road" 0
            """;

        byte[] input = AssetTextEncoding.EncodeUtf16LeCrlf(dgr, includeBom: true);
        TerrainGraphDocument doc = TerrainGraphCodec.Instance.Parse(input, "Metadata/Terrain/test.dgr");
        Assert.Empty(TerrainGraphCodec.Instance.Validate(doc, "Metadata/Terrain/test.dgr"));

        byte[] written = TerrainGraphCodec.Instance.Write(doc);
        Assert.Empty(AssetTextEncoding.ValidateUtf16LeCrlf(written, expectBom: true, "test.dgr"));

        TerrainGraphDocument reparsed = TerrainGraphCodec.Instance.Parse(written, "Metadata/Terrain/test.dgr");
        Assert.Equal(TerrainGraphCodec.Format(doc), TerrainGraphCodec.Format(reparsed));

        // Negative control: invalid neighbor index and mismatched counts.
        var badDoc = doc with
        {
            Nodes =
            [
                new TerrainGraphNode(1, 1, [99], "start", []),
            ],
        };
        IReadOnlyList<AssetDiagnostic> diags = TerrainGraphCodec.Instance.Validate(badDoc, "bad.dgr");
        Assert.Contains(diags, d => d.Code == "DGR002" && d.Severity == AssetDiagnosticSeverity.Error);
        Assert.Contains(diags, d => d.Code == "DGR004" && d.Severity == AssetDiagnosticSeverity.Error);
    }

    [Fact]
    public void TerrainGraph_Validate_ChecksEdgeIndicesAgainstEdgesCount()
    {
        // Edges.Count (3) > Nodes.Count (2): edge index 2 must be valid.
        const string moreEdges = """
            version 18
            Size: 4 4
            Nodes: 2
            Edges: 3
            1 1 2 0 2 "start" N 0
            3 2 2 1 2 "exit" N 0
            0 1 0 100 0 "e0" 0
            0 1 0 100 0 "e1" 0
            0 1 0 100 0 "e2" 0
            """;

        TerrainGraphDocument validDoc = TerrainGraphCodec.ParseText(moreEdges);
        Assert.Empty(TerrainGraphCodec.Instance.Validate(validDoc, "more_edges.dgr"));

        // Edges.Count (1) < Nodes.Count (3): edge index 1 (< Nodes.Count, >= Edges.Count) must emit DGR004.
        const string fewerEdges = """
            version 18
            Size: 4 4
            Nodes: 3
            Edges: 1
            1 1 1 1 "a" N 0
            2 1 1 0 "b" N 0
            3 1 0 "c" N 0
            0 1 0 100 0 "e0" 0
            """;

        TerrainGraphDocument invalidDoc = TerrainGraphCodec.ParseText(fewerEdges);
        IReadOnlyList<AssetDiagnostic> diags = TerrainGraphCodec.Instance.Validate(invalidDoc, "fewer_edges.dgr");
        Assert.Contains(diags, d => d.Code == "DGR004" && d.Severity == AssetDiagnosticSeverity.Error);
    }

    [Fact]
    public void RoomFile_Format_SerializesMutatedRoomKey()
    {
        const string arm = """
            version 34
            2
            "Metadata/Terrain/ground.gt"
            "Metadata/Terrain/edge.et"
            "test_room"
            k 2 1 0 0 0 0 3 3 3 3 3 3 3 3 1 1 1 1 0 0 0 0 0
            -1
            k 1 1 2 0 0 0 3 3 3 3 3 3 3 3 1 1 1 1 0 0 0 0 0 f 1
            """;

        RoomFileDocument doc = RoomFileCodec.ParseText(arm);
        RoomFileDocument mutated = doc with
        {
            RoomKey = new RoomSimpleSlotCell("s"),
            GridRows = [new RoomSlotRow([new RoomSimpleSlotCell("n")])],
        };

        byte[] written = RoomFileCodec.Instance.Write(mutated);
        RoomFileDocument reparsed = RoomFileCodec.Instance.Parse(written, "mutated.arm");
        Assert.Equal(new RoomSimpleSlotCell("s"), reparsed.RoomKey);
        Assert.Empty(RoomFileCodec.Instance.Validate(reparsed, "mutated.arm"));
    }

    [Fact]
    public void EnvFile_RejectsDuplicateKeysAndNonFiniteFloat()
    {
        Assert.Throws<InvalidDataException>(() => EnvFileCodec.ParseText("{\"a\": 1, \"a\": 2}"));

        var nanDoc = new EnvFileDocument(new JsonObject { ["x"] = JsonValue.Create(float.NaN) });
        IReadOnlyList<AssetDiagnostic> diags = EnvFileCodec.Instance.Validate(nanDoc, "nan.env");
        Assert.Contains(diags, d => d.Code == "ENV003" && d.Severity == AssetDiagnosticSeverity.Error);
    }

    [Fact]
    public void TextTerrainCodecs_RejectHostileCountsAndIntegerOverflows()
    {
        Assert.Throws<InvalidDataException>(() => TerrainGraphCodec.ParseText("Nodes: -1\n"));
        Assert.Throws<InvalidDataException>(() => TerrainGraphCodec.ParseText("Nodes: 2000000000\n"));
        Assert.Throws<InvalidDataException>(() => TerrainGraphCodec.ParseText("Nodes: 0\nEdges: -1\n"));
        Assert.Throws<InvalidDataException>(() => TerrainGraphCodec.ParseText("Nodes: 0\nEdges: 2000000000\n"));

        Assert.Throws<InvalidDataException>(() => RoomFileCodec.ParseText("-1\n"));
        Assert.Throws<InvalidDataException>(() => RoomFileCodec.ParseText("2000000000\n"));

        // Huge room key dimensions must not overflow or OOM.
        const string hugeArm = """
            version 34
            0
            "room"
            k 2147483647 2147483647 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0
            n
            """;
        RoomFileDocument hugeDoc = RoomFileCodec.ParseText(hugeArm);
        Assert.Empty(hugeDoc.GridRows);

        // .tgt NormalMaterials int.MaxValue must emit TER002 instead of throwing ArgumentOutOfRangeException.
        TerrainLineDocument overflowTgt = TerrainLineCodec.ParseText(
            "version 7\nSize 1 1\nNormalMaterials 2147483647\n\"a.mat\"\n",
            "overflow.tgt");
        IReadOnlyList<AssetDiagnostic> tgtDiags = TerrainLineCodec.Instance.Validate(overflowTgt);
        Assert.Contains(tgtDiags, d => d.Code == "TER002" && d.Severity == AssetDiagnosticSeverity.Error);
    }

    [Fact]
    public void AssetTextEncoding_DecodesBomlessUtf16LeAndDetectsBareCrAndUnpairedSurrogate()
    {
        // 2-byte BOM-less UTF-16LE
        Assert.Equal("a", AssetTextEncoding.Decode(Encoding.Unicode.GetBytes("a")));

        // Non-ASCII-prefixed BOM-less UTF-16LE
        const string cjkPrefixed = "\u4E2Dversion 7\r\n";
        Assert.Equal(cjkPrefixed, AssetTextEncoding.Decode(Encoding.Unicode.GetBytes(cjkPrefixed)));

        // Path-aware decode for purely non-ASCII BOM-less .tgt
        Assert.Equal("\u4E2D\u6587", AssetTextEncoding.DecodeForPath(Encoding.Unicode.GetBytes("\u4E2D\u6587"), "Art/tile.tgt"));

        // Bare CR detection
        byte[] bareCr = Encoding.Unicode.GetBytes("a\rb");
        Assert.Contains(AssetTextEncoding.ValidateUtf16LeCrlf(bareCr, expectBom: false), d => d.Code == "ENC004");

        // Unpaired high surrogate detection
        byte[] unpairedSurrogate = [0x00, 0xD8];
        Assert.Contains(AssetTextEncoding.ValidateUtf16LeCrlf(unpairedSurrogate, expectBom: false), d => d.Code == "ENC003");
    }

    [Fact]
    public void RoomFile_Arm_RoundTrip_AndNegativeControls()
    {
        const string arm = """
            version 34
            2
            "Metadata/Terrain/ground.gt"
            "Metadata/Terrain/edge.et"
            "test_room"
            k 2 1 0 0 0 0 3 3 3 3 3 3 3 3 1 1 1 1 0 0 0 0 0
            -1
            k 1 1 2 0 0 0 3 3 3 3 3 3 3 3 1 1 1 1 0 0 0 0 0 f 1
            """;

        byte[] input = AssetTextEncoding.EncodeUtf16LeCrlf(arm, includeBom: true);
        RoomFileDocument doc = RoomFileCodec.Instance.Parse(input, "Metadata/Terrain/room.arm");
        Assert.Empty(RoomFileCodec.Instance.Validate(doc, "Metadata/Terrain/room.arm"));
        Assert.Equal(2, doc.ExpectedWidth);
        Assert.Equal(1, doc.ExpectedHeight);
        Assert.Single(doc.GridRows);

        byte[] written = RoomFileCodec.Instance.Write(doc);
        Assert.Empty(AssetTextEncoding.ValidateUtf16LeCrlf(written, expectBom: true, "room.arm"));

        RoomFileDocument reparsed = RoomFileCodec.Instance.Parse(written, "Metadata/Terrain/room.arm");
        Assert.Equal(RoomFileCodec.Format(doc), RoomFileCodec.Format(reparsed));

        // Negative control: wrong grid dimensions & out-of-range dictionary index.
        var badRoom = doc with
        {
            GridRows =
            [
                new RoomSlotRow([new RoomFillSlotCell(99)]),
                new RoomSlotRow([new RoomSimpleSlotCell("n")]),
            ],
        };
        IReadOnlyList<AssetDiagnostic> diags = RoomFileCodec.Instance.Validate(badRoom, "bad.arm");
        Assert.Contains(diags, d => d.Code == "ARM002" && d.Severity == AssetDiagnosticSeverity.Error);
        Assert.Contains(diags, d => d.Code == "ARM003" && d.Severity == AssetDiagnosticSeverity.Error);
        Assert.Contains(diags, d => d.Code == "ARM005" && d.Severity == AssetDiagnosticSeverity.Error);
    }

    [Fact]
    public void TsiFile_RoundTrip_AndNegativeControls()
    {
        const string tsi = """
            version 1
            RoomSet "Metadata/Terrain/rooms.rs"
            OuterBufferSize 4 4 4 4
            """;

        byte[] input = AssetTextEncoding.EncodeUtf16LeCrlf(tsi, includeBom: true);
        TsiFileDocument doc = TsiFileCodec.Instance.Parse(input, "Metadata/Terrain/master.tsi");
        Assert.Empty(TsiFileCodec.Instance.Validate(doc, "Metadata/Terrain/master.tsi"));

        byte[] written = TsiFileCodec.Instance.Write(doc);
        Assert.Empty(AssetTextEncoding.ValidateUtf16LeCrlf(written, expectBom: true, "master.tsi"));

        TsiFileDocument reparsed = TsiFileCodec.Instance.Parse(written, "Metadata/Terrain/master.tsi");
        Assert.Equal(TsiFileCodec.Format(doc), TsiFileCodec.Format(reparsed));

        var badTsi = new TsiFileDocument(-1, [new TsiEntry("", [])]);
        IReadOnlyList<AssetDiagnostic> diags = TsiFileCodec.Instance.Validate(badTsi, "bad.tsi");
        Assert.Contains(diags, d => d.Code == "TSI001");
        Assert.Contains(diags, d => d.Code == "TSI002");
        Assert.Contains(diags, d => d.Code == "TSI003");
    }

    [Fact]
    public void TerrainLineCodec_TgtUsesNoBom_WhileTstUsesBomAndPreservesBlankGroups()
    {
        const string tgt = """
            version 7
            Size 1 1
            TileMeshRoot "Art/Models/Terrain/tile.tgm"
            NormalMaterials 1
            "Art/Models/Terrain/tile.mat"
            SubTileMaterialIndices
            0
            """;

        TerrainLineDocument tgtDoc = TerrainLineCodec.ParseText(tgt, "Metadata/Terrain/tile.tgt");
        Assert.Empty(TerrainLineCodec.Instance.Validate(tgtDoc));
        byte[] tgtBytes = TerrainLineCodec.Instance.Write(tgtDoc);
        Assert.Empty(AssetTextEncoding.ValidateUtf16LeCrlf(tgtBytes, expectBom: false, "tile.tgt"));

        const string tst = """
            version 1
            10 "Metadata/Terrain/a.tdt"

            20 "Metadata/Terrain/b.tdt"
            """;

        TerrainLineDocument tstDoc = TerrainLineCodec.ParseText(tst, "Metadata/Terrain/set.tst");
        Assert.Contains(tstDoc.Lines, static l => l.IsBlank);
        byte[] tstBytes = TerrainLineCodec.Instance.Write(tstDoc);
        Assert.Empty(AssetTextEncoding.ValidateUtf16LeCrlf(tstBytes, expectBom: true, "set.tst"));

        TerrainLineDocument tstReparsed = TerrainLineCodec.Instance.Parse(tstBytes, "Metadata/Terrain/set.tst");
        Assert.Equal(TerrainLineCodec.Format(tstDoc), TerrainLineCodec.Format(tstReparsed));

        // Negative control for malformed .tgt NormalMaterials block.
        TerrainLineDocument badTgt = TerrainLineCodec.ParseText("version 7\nNormalMaterials 2\n\"only_one.mat\"\n", "bad.tgt");
        Assert.Contains(TerrainLineCodec.Instance.Validate(badTgt), d => d.Code == "TER002" && d.Severity == AssetDiagnosticSeverity.Error);
    }

    [Fact]
    public void ReviewRegressions_VersionExtraTokensLeadingCommentsAndRoomCodecGaps()
    {
        // Extra trailing tokens on version line must be rejected (not silently dropped).
        Assert.Throws<InvalidDataException>(() => TerrainGraphCodec.ParseText("version 18 extra\nNodes: 0\nEdges: 0\n"));
        Assert.Throws<InvalidDataException>(() => RoomFileCodec.ParseText("version 34 extra\n0\n"));
        Assert.Throws<InvalidDataException>(() => TsiFileCodec.ParseText("version 1 extra\nRoomSet \"a.rs\"\n"));

        // TerrainLineCodec preserves lines with extra tokens after 'version N' instead of dropping them.
        TerrainLineDocument extraVerLine = TerrainLineCodec.ParseText("version 7 extra\nSize 1 1\n", "extra.tst");
        Assert.Null(extraVerLine.Version);
        Assert.Contains("version 7 extra", TerrainLineCodec.Format(extraVerLine), StringComparison.Ordinal);

        // TerrainLineCodec must not reorder leading comments below 'version N'.
        const string commentedTst = "// leading comment\nversion 1\n10 \"a.tdt\"\n";
        TerrainLineDocument commentedDoc = TerrainLineCodec.ParseText(commentedTst, "commented.tst");
        Assert.Equal(1, commentedDoc.Version);
        Assert.Equal(commentedTst, TerrainLineCodec.Format(commentedDoc));

        // RoomFileCodec.Validate must check negative version.
        var negVersionRoom = new RoomFileDocument(-1, [], [], new RoomSimpleSlotCell("s"), [new RoomSlotRow([new RoomSimpleSlotCell("n")])], []);
        Assert.Contains(RoomFileCodec.Instance.Validate(negVersionRoom, "neg.arm"),
            d => d.Code == "ARM006" && d.Severity == AssetDiagnosticSeverity.Error);

        // RoomFileCodec.ParseText must not let a stray 's' or 'f <int>' hijack a real 'k' room key.
        const string strayBeforeK = """
            version 34
            1
            "Metadata/Terrain/ground.gt"
            s
            f 0
            k 2 1 0 0 0 0 3 3 3 3 3 3 3 3 1 1 1 1 0 0 0 0 0
            -1
            n n
            """;
        RoomFileDocument strayDoc = RoomFileCodec.ParseText(strayBeforeK);
        Assert.IsType<RoomKeySlotCell>(strayDoc.RoomKey);
        Assert.Equal(2, strayDoc.ExpectedWidth);
        Assert.Empty(RoomFileCodec.Instance.Validate(strayDoc, "stray_before_k.arm"));

        // Stray 's' or 'f <int>' with no following valid grid must not be accepted as RoomKey.
        const string strayNoGrid = """
            version 34
            0
            s
            not_a_grid_row
            """;
        RoomFileDocument strayNoGridDoc = RoomFileCodec.ParseText(strayNoGrid);
        Assert.Null(strayNoGridDoc.RoomKey);
        Assert.Contains(RoomFileCodec.Instance.Validate(strayNoGridDoc, "stray_no_grid.arm"),
            d => d.Code == "ARM001" && d.Severity == AssetDiagnosticSeverity.Error);

        // RoomFileCodec.Validate must check RoomFillSlotCell.TagIndex (ARM005) on model.RoomKey as well as grid cells.
        const string fillKeyHigh = """
            version 34
            1
            "Metadata/Terrain/ground.gt"
            f 99
            n
            """;
        RoomFileDocument fillKeyHighDoc = RoomFileCodec.ParseText(fillKeyHigh);
        Assert.IsType<RoomFillSlotCell>(fillKeyHighDoc.RoomKey);
        Assert.Contains(RoomFileCodec.Instance.Validate(fillKeyHighDoc, "fill_key_high.arm"),
            d => d.Code == "ARM005" && d.Severity == AssetDiagnosticSeverity.Error && d.Location == "roomKey");

        RoomFileDocument fillKeyNegDoc = fillKeyHighDoc with { RoomKey = new RoomFillSlotCell(-1) };
        Assert.Contains(RoomFileCodec.Instance.Validate(fillKeyNegDoc, "fill_key_neg.arm"),
            d => d.Code == "ARM005" && d.Severity == AssetDiagnosticSeverity.Error && d.Location == "roomKey");
    }

    [Fact]
    public void RoundTrip_Real329Bundles2TerrainAndEnvFiles_WhenClientPresent()
    {
        string? clientDir = PassiveSkillGraphCodecTests.ResolveStockClientDir();
        if (clientDir is null)
        {
            return;
        }

        using var reader = Bundles2Reader.Open(clientDir, bundleCacheBudgetBytes: 16L * 1024 * 1024);
        int envChecked = 0, dgrChecked = 0, tgrChecked = 0, armChecked = 0, tsiChecked = 0, tgtChecked = 0, rsChecked = 0;

        foreach (string path in reader.ListPaths("Metadata/"))
        {
            if (envChecked < 3 && path.EndsWith(".env", StringComparison.OrdinalIgnoreCase))
            {
                if (reader.TryReadFile(path, out byte[] raw) && raw.Length > 0)
                {
                    EnvFileDocument doc = EnvFileCodec.Instance.Parse(raw, path);
                    byte[] written = EnvFileCodec.Instance.Write(doc);
                    Assert.Empty(AssetTextEncoding.ValidateUtf16LeCrlf(written, expectBom: true, path));
                    EnvFileDocument reparsed = EnvFileCodec.Instance.Parse(written, path);
                    Assert.Equal(EnvFileCodec.Format(doc), EnvFileCodec.Format(reparsed));
                    envChecked++;
                }
            }
            else if (dgrChecked < 20 && path.EndsWith(".dgr", StringComparison.OrdinalIgnoreCase))
            {
                if (reader.TryReadFile(path, out byte[] raw) && raw.Length > 0)
                {
                    TerrainGraphDocument doc = TerrainGraphCodec.Instance.Parse(raw, path);
                    Assert.DoesNotContain(TerrainGraphCodec.Instance.Validate(doc, path), d => d.Severity == AssetDiagnosticSeverity.Error);
                    byte[] written = TerrainGraphCodec.Instance.Write(doc);
                    Assert.Empty(AssetTextEncoding.ValidateUtf16LeCrlf(written, expectBom: true, path));
                    TerrainGraphDocument reparsed = TerrainGraphCodec.Instance.Parse(written, path);
                    Assert.Equal(TerrainGraphCodec.Format(doc), TerrainGraphCodec.Format(reparsed));
                    dgrChecked++;
                }
            }
            else if (tgrChecked < 20 && path.EndsWith(".tgr", StringComparison.OrdinalIgnoreCase))
            {
                if (reader.TryReadFile(path, out byte[] raw) && raw.Length > 0)
                {
                    TerrainGraphDocument doc = TerrainGraphCodec.Instance.Parse(raw, path);
                    Assert.DoesNotContain(TerrainGraphCodec.Instance.Validate(doc, path), d => d.Severity == AssetDiagnosticSeverity.Error);
                    byte[] written = TerrainGraphCodec.Instance.Write(doc);
                    Assert.Empty(AssetTextEncoding.ValidateUtf16LeCrlf(written, expectBom: true, path));
                    TerrainGraphDocument reparsed = TerrainGraphCodec.Instance.Parse(written, path);
                    Assert.Equal(TerrainGraphCodec.Format(doc), TerrainGraphCodec.Format(reparsed));
                    tgrChecked++;
                }
            }
            else if (armChecked < 3 && path.EndsWith(".arm", StringComparison.OrdinalIgnoreCase))
            {
                if (reader.TryReadFile(path, out byte[] raw) && raw.Length > 0)
                {
                    RoomFileDocument doc = RoomFileCodec.Instance.Parse(raw, path);
                    byte[] written = RoomFileCodec.Instance.Write(doc);
                    Assert.Empty(AssetTextEncoding.ValidateUtf16LeCrlf(written, expectBom: true, path));
                    RoomFileDocument reparsed = RoomFileCodec.Instance.Parse(written, path);
                    Assert.Equal(RoomFileCodec.Format(doc), RoomFileCodec.Format(reparsed));
                    armChecked++;
                }
            }
            else if (tsiChecked < 3 && path.EndsWith(".tsi", StringComparison.OrdinalIgnoreCase))
            {
                if (reader.TryReadFile(path, out byte[] raw) && raw.Length > 0)
                {
                    TsiFileDocument doc = TsiFileCodec.Instance.Parse(raw, path);
                    byte[] written = TsiFileCodec.Instance.Write(doc);
                    Assert.Empty(AssetTextEncoding.ValidateUtf16LeCrlf(written, expectBom: true, path));
                    TsiFileDocument reparsed = TsiFileCodec.Instance.Parse(written, path);
                    Assert.Equal(TsiFileCodec.Format(doc), TsiFileCodec.Format(reparsed));
                    tsiChecked++;
                }
            }
            else if (rsChecked < 3 && path.EndsWith(".rs", StringComparison.OrdinalIgnoreCase))
            {
                if (reader.TryReadFile(path, out byte[] raw) && raw.Length > 0)
                {
                    TerrainLineDocument doc = TerrainLineCodec.Instance.Parse(raw, path);
                    byte[] written = TerrainLineCodec.Instance.Write(doc);
                    Assert.Empty(AssetTextEncoding.ValidateUtf16LeCrlf(written, expectBom: true, path));
                    TerrainLineDocument reparsed = TerrainLineCodec.Instance.Parse(written, path);
                    Assert.Equal(TerrainLineCodec.Format(doc), TerrainLineCodec.Format(reparsed));
                    rsChecked++;
                }
            }

            if (envChecked >= 3 && dgrChecked >= 20 && tgrChecked >= 20 && armChecked >= 3 && tsiChecked >= 3 && rsChecked >= 3)
            {
                break;
            }
        }

        foreach (string path in reader.ListPaths("Art/"))
        {
            if (path.EndsWith(".tgt", StringComparison.OrdinalIgnoreCase) && reader.TryReadFile(path, out byte[] raw) && raw.Length > 0)
            {
                TerrainLineDocument doc = TerrainLineCodec.Instance.Parse(raw, path);
                byte[] written = TerrainLineCodec.Instance.Write(doc);
                Assert.Empty(AssetTextEncoding.ValidateUtf16LeCrlf(written, expectBom: false, path));
                TerrainLineDocument reparsed = TerrainLineCodec.Instance.Parse(written, path);
                Assert.Equal(TerrainLineCodec.Format(doc), TerrainLineCodec.Format(reparsed));
                if (++tgtChecked >= 3)
                {
                    break;
                }
            }
        }

        Assert.True(envChecked > 0 && dgrChecked > 0 && tgrChecked > 0 && armChecked > 0 && tsiChecked > 0 && tgtChecked > 0 && rsChecked > 0,
            $"Expected stock corpus coverage across all formats (env={envChecked}, dgr={dgrChecked}, tgr={tgrChecked}, arm={armChecked}, tsi={tsiChecked}, tgt={tgtChecked}, rs={rsChecked}).");
    }
}
