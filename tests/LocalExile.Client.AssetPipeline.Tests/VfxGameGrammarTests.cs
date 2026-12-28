using System.Text;
using System.Text.Json.Nodes;
using LocalExile.Client.AssetPipeline.Vfx;
using Xunit;

namespace LocalExile.Client.AssetPipeline.Tests;

// Synthetic samples shaped like the 3.29.3d client's own .pet/.trl/.epk files (UTF-16LE with a BOM; JSON blocks in LF).
public sealed class VfxGameGrammarTests
{
    private static byte[] Utf16(string text) => [0xFF, 0xFE, .. Encoding.Unicode.GetBytes(text)];

    private const string Emitter = "{\r\n\tPointEmitter\r\n\t\"Art/Particles/spark.mat\"\r\n\tlifetime 1.5\r\n}\r\n";
    private const string GpuJson =
        "{\n  \"gpu_emitters\": [\n    { \"name\": \"a\", \"update_material\": \"Art/Particles/update.mat\", " +
        "\"render_passes\": [ { \"render_material\": \"Art/Particles/render.mat\" } ] },\n  ]\n}";

    [Fact]
    public void PetWithVersionLineIsValidAndKeepsTheVersion()
    {
        byte[] bytes = Utf16("version 4\r\n2\r\n" + Emitter + Emitter);

        VfxValidationResult r = VfxAssetParser.ValidatePet(bytes);
        PetDocument doc = VfxAssetParser.ParsePet(bytes);

        Assert.True(r.IsValid, string.Join(" | ", r.Errors));
        Assert.Empty(r.Warnings);
        Assert.Equal(4, doc.Version);
        Assert.Equal(2, doc.Emitters.Count);
        Assert.Equal(["Art/Particles/spark.mat", "Art/Particles/spark.mat"], r.ReferencedMaterials);
    }

    [Fact]
    public void PetWithoutVersionLineHasVersionZero()
    {
        PetDocument doc = VfxAssetParser.ParsePet(Utf16("1\r\n" + Emitter));

        Assert.Equal(0, doc.Version);
        Assert.Equal("PointEmitter", Assert.Single(doc.Emitters).EmitterType);
        Assert.Equal(new KeyValuePair<string, string>("lifetime", "1.5"), Assert.Single(doc.Emitters[0].Properties));
    }

    [Theory]
    [InlineData("6\r\n" + Emitter, 6, 1)]
    [InlineData("version 2\r\n0\r\n" + Emitter, 0, 1)]
    [InlineData("1\r\n" + Emitter + Emitter, 1, 2)]
    public void PetCountLineThatDiffersFromTheBlocksIsAnError(string text, int declared, int actual)
    {
        VfxValidationResult r = VfxAssetParser.ValidatePet(Utf16(text));

        Assert.False(r.IsValid);
        Assert.Contains($"count line says {declared} but the file has {actual} emitter block(s)", Assert.Single(r.Errors));
        Assert.Throws<InvalidDataException>(() => VfxAssetParser.ParsePet(Utf16(text)));
    }

    [Theory]
    [InlineData("-1\r\n")]
    [InlineData("+1\r\n" + Emitter)]
    [InlineData("version x\r\n1\r\n" + Emitter)]
    [InlineData("PointEmitter\r\n")]
    public void PetWithABadHeaderIsAnError(string text)
    {
        Assert.False(VfxAssetParser.ValidatePet(Utf16(text)).IsValid);
    }

    [Fact]
    public void GpuOnlyPetInBareLfIsValidAndTheJsonIsNotCountedAsAnEmitter()
    {
        byte[] bytes = Utf16("version 5\n0\n" + GpuJson + "\n");

        VfxValidationResult r = VfxAssetParser.ValidatePet(bytes);
        PetDocument doc = VfxAssetParser.ParsePet(bytes);

        Assert.True(r.IsValid, string.Join(" | ", r.Errors));
        Assert.Empty(r.Warnings);
        Assert.Empty(doc.Emitters);
        Assert.Contains("\"gpu_emitters\"", doc.GpuJson);
    }

    [Fact]
    public void PetEmittersFollowedByAJsonBlockRoundTrip()
    {
        PetDocument doc = VfxAssetParser.ParsePet(Utf16("version 3\r\n1\r\n" + Emitter + GpuJson + "\n"));
        PetDocument again = VfxAssetParser.ParsePet(VfxAssetParser.WritePet(doc));

        Assert.Equal(3, again.Version);
        Assert.Single(again.Emitters);
        Assert.Equal(doc.Emitters[0].Properties, again.Emitters[0].Properties);
        Assert.NotNull(again.GpuJson);
        Assert.Equal(doc.GpuJson!.ReplaceLineEndings(), again.GpuJson!.ReplaceLineEndings());
    }

    [Theory]
    [InlineData("1\r\n" + Emitter + "{\n  \"gpu_emitters\": [\n}\n")]
    [InlineData("0\r\n" + GpuJson + "\n" + GpuJson + "\n")]
    [InlineData("0\r\n" + GpuJson + "\nstray\n")]
    public void PetWithBrokenOrExtraJsonIsAnError(string text)
    {
        Assert.False(VfxAssetParser.ValidatePet(Utf16(text)).IsValid);
    }

    [Fact]
    public void PetWithNoEmittersAndNoJsonWarns()
    {
        VfxValidationResult r = VfxAssetParser.ValidatePet(Utf16("0\r\n"));

        Assert.True(r.IsValid);
        Assert.Contains("draws nothing", Assert.Single(r.Warnings));
    }

    [Fact]
    public void PetWithAnUnknownEmitterTypeIsAnError()
    {
        VfxValidationResult r = VfxAssetParser.ValidatePet(Utf16("1\r\n{\r\n\tPointEmiter\r\n\t\"a/b.mat\"\r\n}\r\n"));

        Assert.False(r.IsValid);
        Assert.Contains("'PointEmiter' is not one the game's own .pet files use", Assert.Single(r.Errors));
    }

    [Theory]
    [InlineData("1\r\n" + GpuJson + "\n" + Emitter)]
    [InlineData("2\r\n" + Emitter + GpuJson + "\n" + Emitter)]
    public void PetEmitterAfterTheJsonBlockIsAnError(string text)
    {
        VfxValidationResult r = VfxAssetParser.ValidatePet(Utf16(text));

        Assert.False(r.IsValid);
        Assert.Contains("follows the JSON block", Assert.Single(r.Errors));
    }

    [Theory]
    [InlineData("version 1\r\n1\r\n" + Emitter)]
    [InlineData("version 6\r\n1\r\n" + Emitter)]
    public void PetVersionTheGameDoesNotUseWarns(string text)
    {
        VfxValidationResult r = VfxAssetParser.ValidatePet(Utf16(text));

        Assert.True(r.IsValid, string.Join(" | ", r.Errors));
        Assert.Contains("(2 to 5)", Assert.Single(r.Warnings));
    }

    [Fact]
    public void PetInBareLfWithCommentsANestedBlockAndBracesInJsonStringsRoundTrips()
    {
        const string json = "{\n  \"gpu_emitters\": [ { \"name\": \"x}\\\"y\", \"update_material\": \"a/u.mat\" } ]\n}";
        string text = "// header comment\nversion 3\n1\n// before the block\n{\n\tPointEmitter\n\t\"a/b.mat\"\n\t{\n\tcurve 1\n\t}\n}\n" + json + "\n";

        PetDocument doc = VfxAssetParser.ParsePet(Utf16(text));
        PetDocument again = VfxAssetParser.ParsePet(VfxAssetParser.WritePet(doc));

        Assert.True(VfxAssetParser.ValidatePet(Utf16(text)).IsValid);
        Assert.Equal("a/b.mat", Assert.Single(doc.Emitters).MaterialPath);
        Assert.Equal(json, doc.GpuJson);
        Assert.Equal(json, again.GpuJson);
        Assert.Equal(doc.Emitters[0].Properties, again.Emitters[0].Properties);
    }

    [Fact]
    public void PetWriterPutsASingleLineGpuJsonInTheShapeItReads()
    {
        PetDocument doc = new(0, []) { GpuJson = "{\"gpu_emitters\": []}" };

        byte[] bytes = VfxAssetParser.WritePet(doc);
        PetDocument again = VfxAssetParser.ParsePet(bytes);

        Assert.True(VfxAssetParser.ValidatePet(bytes).IsValid);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(doc.GpuJson!), JsonNode.Parse(again.GpuJson!)));
        Assert.StartsWith("{\n", again.GpuJson);
        Assert.Throws<ArgumentException>(() => VfxAssetParser.WritePet(doc with { GpuJson = "hello" }));
        Assert.Throws<ArgumentException>(() => VfxAssetParser.WritePet(doc with { GpuJson = "[1]" }));
        Assert.Throws<ArgumentException>(() => VfxAssetParser.WritePet(doc with { GpuJson = "{}" }));
    }

    [Theory]
    [InlineData("", "a/b.mat", "k")]
    [InlineData("Point Emitter", "a/b.mat", "k")]
    [InlineData("PointEmitter", "a/\"b.mat", "k")]
    [InlineData("PointEmitter", "a/b\n.mat", "k")]
    [InlineData("PointEmitter", "a/b.mat", "two words")]
    [InlineData("PointEmitter", "a/b.mat", "a=b")]
    [InlineData("Point{Emitter", "a/b.mat", "k")]
    [InlineData("Point\"Emitter", "a/b.mat", "k")]
    [InlineData("PointEmiter", "a/b.mat", "k")]
    [InlineData("PointEmitter", "", "\"x.mat\"")]
    [InlineData("PointEmitter", "a/b.mat", "//k")]
    public void PetWriterRejectsFieldsThatWouldBreakTheFile(string type, string material, string key)
    {
        var doc = new PetDocument(3, [new PetEmitterBlock(type, material, [new(key, "1")])]);

        ArgumentException ex = Assert.Throws<ArgumentException>(() => VfxAssetParser.WritePet(doc));
        Assert.Equal("doc", ex.ParamName);
    }

    [Theory]
    [InlineData("a\nb")]
    [InlineData("=1")]
    public void PetWriterRejectsAValueThatWouldReadBackDifferently(string value)
    {
        var doc = new PetDocument(3, [new PetEmitterBlock("PointEmitter", "a/b.mat", [new("k", value)])]);

        Assert.Equal("doc", Assert.Throws<ArgumentException>(() => VfxAssetParser.WritePet(doc)).ParamName);
    }

    [Fact]
    public void PetWriterKeepsBalancedNestedBlocks()
    {
        var doc = new PetDocument(3, [new PetEmitterBlock("PointEmitter", "a/b.mat", [new("curve", ""), new("{", ""), new("0", "1"), new("}", "")])]);

        PetDocument again = VfxAssetParser.ParsePet(VfxAssetParser.WritePet(doc));

        Assert.Equal(doc.Emitters[0].Properties, again.Emitters[0].Properties);
    }

    [Theory]
    [InlineData("}", "", "{", "")]
    [InlineData("{", "", "}", "x")]
    [InlineData("{", "x", "}", "")]
    [InlineData("{", " ", "}", "x")]
    public void WritersRejectNestedBlockLinesThatDoNotBalance(string k1, string v1, string k2, string v2)
    {
        var pet = new PetDocument(3, [new PetEmitterBlock("PointEmitter", "a/b.mat", [new(k1, v1), new(k2, v2)])]);
        var trl = new TrlDocument(2, [new TrlTrailBlock("a/t.mat", [new(k1, v1), new(k2, v2)])]);

        Assert.Equal("doc", Assert.Throws<ArgumentException>(() => VfxAssetParser.WritePet(pet)).ParamName);
        Assert.Equal("doc", Assert.Throws<ArgumentException>(() => VfxAssetParser.WriteTrl(trl)).ParamName);
    }

    [Fact]
    public void ABraceKeyWithAValueIsAnOrdinaryProperty()
    {
        var doc = new PetDocument(3, [new PetEmitterBlock("PointEmitter", "a/b.mat", [new("{", "x")])]);
        var trl = new TrlDocument(2, [new TrlTrailBlock("a/t.mat", [new("{", "x")])]);
        var blank = new PetDocument(3, [new PetEmitterBlock("PointEmitter", "a/b.mat", [new("{", " "), new("0", "1"), new("}", "")])]);

        PetDocument again = VfxAssetParser.ParsePet(VfxAssetParser.WritePet(doc));
        TrlDocument trlAgain = VfxAssetParser.ParseTrl(VfxAssetParser.WriteTrl(trl));
        PetDocument blankAgain = VfxAssetParser.ParsePet(VfxAssetParser.WritePet(blank));

        Assert.Equal(doc.Emitters[0].Properties, again.Emitters[0].Properties);
        Assert.Equal(trl.Trails[0].Properties, trlAgain.Trails[0].Properties);
        Assert.Equal([new("{", ""), new("0", "1"), new("}", "")], blankAgain.Emitters[0].Properties);
    }

    [Fact]
    public void ReindentedGpuJsonKeepsNonAsciiTextUnescaped()
    {
        PetDocument doc = new(0, []) { GpuJson = "{\"name\": \"é<\"}" };

        string text = Encoding.Unicode.GetString(VfxAssetParser.WritePet(doc)[2..]);

        Assert.Contains("\"é<\"", text);
    }

    [Fact]
    public void PetAndTrlListNoReferencedFiles()
    {
        Assert.Empty(VfxAssetParser.ValidatePet(Utf16("1\r\n" + Emitter)).ReferencedFiles);
        Assert.Empty(VfxAssetParser.ValidateTrl(Utf16("1\r\n{\r\n\tmaterial \"a/t.mat\"\r\n}\r\n")).ReferencedFiles);
    }

    [Fact]
    public void PetWriterWritesTheCountFromTheBlocksAndRejectsANegativeVersion()
    {
        var doc = new PetDocument(0, [new PetEmitterBlock("PointEmitter", "a/b.mat", [])]);

        string text = Encoding.Unicode.GetString(VfxAssetParser.WritePet(doc)[2..]);

        Assert.StartsWith("1\r\n{\r\n", text);
        Assert.Throws<ArgumentOutOfRangeException>(() => VfxAssetParser.WritePet(doc with { Version = -1 }));
    }

    [Fact]
    public void TrlJsonBlockIsNotCountedAndRoundTrips()
    {
        byte[] bytes = Utf16("1\r\nversion 3\r\n{\r\n\tmaterial \"a/t.mat\"\r\n\twidth 4\r\n}\r\n" + GpuJson + "\n");

        VfxValidationResult r = VfxAssetParser.ValidateTrl(bytes);
        TrlDocument doc = VfxAssetParser.ParseTrl(bytes);
        TrlDocument again = VfxAssetParser.ParseTrl(VfxAssetParser.WriteTrl(doc));

        Assert.True(r.IsValid, string.Join(" | ", r.Errors));
        Assert.Single(doc.Trails);
        Assert.Equal(GpuJson, doc.GpuJson);
        Assert.Equal(3, again.Version);
        Assert.Equal("a/t.mat", Assert.Single(again.Trails).MaterialPath);
        Assert.Equal(GpuJson, again.GpuJson);
    }

    [Fact]
    public void TrlWithoutAVersionLineKeepsNoneWhenRewritten()
    {
        TrlDocument doc = VfxAssetParser.ParseTrl(Utf16("1\r\n{\r\n\tmaterial \"a/t.mat\"\r\n}\r\n"));

        string text = Encoding.Unicode.GetString(VfxAssetParser.WriteTrl(doc)[2..]);

        Assert.Equal(0, doc.Version);
        Assert.StartsWith("1\r\n{\r\n", text);
    }

    [Theory]
    [InlineData("version 2\r\n{\r\n\tmaterial \"a/t.mat\"\r\n}\r\n", "trail count line")]
    [InlineData("{\r\n\tmaterial \"a/t.mat\"\r\n}\r\n", "trail count line")]
    [InlineData("2\r\n{\r\n\tmaterial \"a/t.mat\"\r\n}\r\n", "does not match")]
    [InlineData("1\r\n" + GpuJson + "\n{\r\n\tmaterial \"a/t.mat\"\r\n}\r\n", "follows the JSON block")]
    public void TrlWithAMissingOrWrongCountOrABlockAfterTheJsonIsAnError(string text, string message)
    {
        VfxValidationResult r = VfxAssetParser.ValidateTrl(Utf16(text));

        Assert.False(r.IsValid);
        Assert.Contains(message, Assert.Single(r.Errors));
    }

    [Theory]
    [InlineData("a/\"t.mat", "width", "4")]
    [InlineData("a/t.mat", "two words", "4")]
    [InlineData("a/t.mat", "width", "4\r\n5")]
    [InlineData("a/t.mat", "Material", "\"b/t.mat\"")]
    [InlineData("a/t.mat", "{", "")]
    [InlineData("a/t.mat", "width", "=4")]
    public void TrlWriterRejectsFieldsThatWouldBreakTheFile(string material, string key, string value)
    {
        var doc = new TrlDocument(2, [new TrlTrailBlock(material, [new(key, value)])]);

        Assert.Equal("doc", Assert.Throws<ArgumentException>(() => VfxAssetParser.WriteTrl(doc)).ParamName);
    }

    [Theory]
    [InlineData("version 3\r\n", true)]
    [InlineData("version 4\r\n", false)]
    [InlineData("", false)]
    public void TrlVersionTheGameDoesNotUseWarns(string versionLine, bool warns)
    {
        VfxValidationResult r = VfxAssetParser.ValidateTrl(Utf16("1\r\n" + versionLine + "{\r\n\tmaterial \"a/t.mat\"\r\n}\r\n"));

        Assert.True(r.IsValid);
        Assert.Equal(warns, r.Warnings.Any(w => w.Contains("(2 or 4)", StringComparison.Ordinal)));
    }

    [Fact]
    public void TrlWithNoTrailsAndNoJsonWarnsInsteadOfFailing()
    {
        VfxValidationResult r = VfxAssetParser.ValidateTrl(Utf16("0\r\nversion 4\r\n"));

        Assert.True(r.IsValid);
        Assert.Contains("zero trail blocks", Assert.Single(r.Warnings));
    }

    [Fact]
    public void EpkWithOnlyAnAttachedObjectIsValidAndListsTheFile()
    {
        byte[] bytes = Utf16("AttachedObject \"<root>\" \"Metadata/Effects/x/loop.ao\"\r\n");

        VfxValidationResult r = VfxAssetParser.ValidateEpk(bytes);

        Assert.True(r.IsValid, string.Join(" | ", r.Errors));
        Assert.Empty(r.Warnings);
        Assert.Equal(["Metadata/Effects/x/loop.ao"], r.ReferencedFiles);
    }

    [Fact]
    public void EpkMixingRenderPassesAndStatementsRoundTrips()
    {
        const string text =
            "RenderPasses\r\n{\n  \"passes\": [\n    { \"is_main\": true, \"type\": \"Append\", \"filename\": \"\" },\n" +
            "    { \"is_main\": false, \"type\": \"StandAlone\", \"filename\": \"a/skin.mat\", \"apply_on_children\": false },\n  ]\n}\n" +
            "ParticleEffect \"grp_*\" \"Metadata/x/sand.pet\" \"limit\" 12 16\r\n" +
            "TrailEffect \"jnt_a\"\r\n\"Metadata/x/t.trl\"\r\n";

        VfxValidationResult r = VfxAssetParser.ValidateEpk(Utf16(text));
        EpkDocument doc = VfxAssetParser.ParseEpk(Utf16(text));
        EpkDocument again = VfxAssetParser.ParseEpk(VfxAssetParser.WriteEpk(doc));

        Assert.True(r.IsValid, string.Join(" | ", r.Errors));
        Assert.Contains("has no 'filename' material", Assert.Single(r.Warnings));
        Assert.Equal(["a/skin.mat"], r.ReferencedMaterials);
        Assert.Equal(["Metadata/x/sand.pet", "Metadata/x/t.trl"], r.ReferencedFiles);
        Assert.Equal(new EpkStatement("TrailEffect", "\"jnt_a\" \"Metadata/x/t.trl\""), doc.Statements![1]);
        Assert.Equal(2, again.Passes.Count);
        Assert.Equal(doc.Statements, again.Statements);
    }

    [Theory]
    [InlineData("\"Metadata/x.ao\"\r\n")]
    [InlineData("RenderPasses\r\nAttachedObject \"<root>\" \"a/b.ao\"\r\n")]
    [InlineData("{\n}\n")]
    [InlineData("RenderPasses\r\n{\n \"passes\": [\n}\n")]
    [InlineData("RenderPasses\r\n{\n}\nRenderPasses\r\n{\n}\n")]
    public void BrokenEpkIsAnError(string text)
    {
        Assert.False(VfxAssetParser.ValidateEpk(Utf16(text)).IsValid);
    }

    [Fact]
    public void EpkBlockWithoutRenderPassesNamesTheProblem()
    {
        VfxValidationResult r = VfxAssetParser.ValidateEpk(Utf16("{\n}\n"));

        Assert.Contains("opens a block that follows no RenderPasses line", Assert.Single(r.Errors));
    }

    [Fact]
    public void EpkRenderPassesLineMustBeFollowedByJson()
    {
        VfxValidationResult r = VfxAssetParser.ValidateEpk(Utf16("RenderPasses\r\nAttachedObject \"<root>\" \"a/b.ao\"\r\n"));

        Assert.Contains("RenderPasses must be followed by a JSON object", Assert.Single(r.Errors));
    }

    [Theory]
    [InlineData("SpawnDragon \"a/b.ao\"\r\n", "'SpawnDragon', which is not a statement")]
    [InlineData("hello world\r\n", "'hello', which is not a statement")]
    [InlineData("AttachedObject \"<root>\" \"a/b.ao\r\n", "unclosed quote")]
    [InlineData("RenderPasses\r\n{\n \"passes\": [ { \"type\": 3 } ]\n}\n", "'type' must be a string")]
    [InlineData("RenderPasses\r\n{\n \"passes\": [],\n \"extra\": 1\n}\n", "Unsupported .epk RenderPasses member 'extra'")]
    public void EpkWithAnUnknownStatementOrBadFieldIsAnError(string text, string message)
    {
        VfxValidationResult r = VfxAssetParser.ValidateEpk(Utf16(text));

        Assert.False(r.IsValid);
        Assert.Contains(message, Assert.Single(r.Errors));
    }

    [Fact]
    public void EpkWithOnlyABomWarnsAndIsWrittenBackEmpty()
    {
        VfxValidationResult empty = VfxAssetParser.ValidateEpk(Utf16("\r\n"));
        byte[] written = VfxAssetParser.WriteEpk(VfxAssetParser.ParseEpk(Utf16("\r\n")));

        Assert.True(empty.IsValid);
        Assert.Contains("shows nothing", Assert.Single(empty.Warnings));
        Assert.Equal(new byte[] { 0xFF, 0xFE }, written);
    }

    [Fact]
    public void EpkWithEmptyPassesAndStatementsKeepsTheRenderPassesBlock()
    {
        byte[] bytes = Utf16("RenderPasses\r\n{\n  \"passes\": []\n}\nAttachedObject \"<root>\" \"a/b.ao\"\r\n");

        string text = Encoding.Unicode.GetString(VfxAssetParser.WriteEpk(VfxAssetParser.ParseEpk(bytes))[2..]);

        Assert.StartsWith("RenderPasses\r\n{", text);
        Assert.EndsWith("AttachedObject \"<root>\" \"a/b.ao\"\r\n", text);
    }

    [Theory]
    [InlineData("SpawnDragon", "\"a/b.ao\"")]
    [InlineData("AttachedObject", "\"<root>\"\r\n\"a/b.ao\"")]
    [InlineData("AttachedObject", "\"<root>\" \"a/b.ao")]
    public void EpkWriterRejectsStatementsThatWouldBreakTheFile(string keyword, string arguments)
    {
        var doc = new EpkDocument(string.Empty, []) { Statements = [new EpkStatement(keyword, arguments)] };

        Assert.Throws<ArgumentException>(() => VfxAssetParser.WriteEpk(doc));
    }

    [Theory]
    [InlineData("Foo")]
    [InlineData("renderpasses")]
    [InlineData("RenderPasses\r\nX")]
    public void EpkWriterRejectsAHeaderOtherThanRenderPasses(string header)
    {
        Assert.Throws<ArgumentException>(() => VfxAssetParser.WriteEpk(new EpkDocument(header, [])));
    }

    [Theory]
    [InlineData("type")]
    [InlineData("filename")]
    [InlineData("is_main")]
    public void EpkWriterRejectsExtraFieldsThatShadowThePassFields(string key)
    {
        var pass = new EpkRenderPass(true, "Append", "a/b.mat", new Dictionary<string, object?> { [key] = 5 });

        Assert.Throws<ArgumentException>(() => VfxAssetParser.WriteEpk(new EpkDocument("RenderPasses", [pass])));
    }

    [Theory]
    [InlineData("", "a/b.mat")]
    [InlineData(" ", "a/b.mat")]
    [InlineData("Append", null)]
    public void EpkWriterRejectsAPassWithoutATypeOrFilename(string type, string? filename)
    {
        var pass = new EpkRenderPass(true, type, filename!);

        Assert.Equal("doc", Assert.Throws<ArgumentException>(() => VfxAssetParser.WriteEpk(new EpkDocument("RenderPasses", [pass]))).ParamName);
    }

    [Fact]
    public void EpkWriterTreatsNullArgumentsAsEmptyAndKeepsTextUnescaped()
    {
        var pass = new EpkRenderPass(true, "Append", "a/é<.mat");
        var doc = new EpkDocument("", [pass]) { Statements = [new EpkStatement("ParticleEffect", null!)] };

        byte[] bytes = VfxAssetParser.WriteEpk(doc);
        string text = Encoding.Unicode.GetString(bytes[2..]);

        Assert.Contains("a/é<.mat", text);
        Assert.EndsWith("\r\nParticleEffect\r\n", text);
        Assert.Equal("a/é<.mat", Assert.Single(VfxAssetParser.ParseEpk(bytes).Passes).Filename);
    }

    [Fact]
    public void EpkRejectsQuoteContinuationImmediatelyAfterRenderPassesBlock()
    {
        const string epk = """
            AttachedObject "<root>" "Metadata/Effects/x/loop.ao"
            RenderPasses
            {
                "passes": [ { "type": "Append", "filename": "a/b.mat" } ]
            }
            "stray_after_render_passes"
            """;

        VfxValidationResult res = VfxAssetParser.ValidateEpk(Utf16(epk));
        Assert.False(res.IsValid);
        Assert.Contains("follows no statement", Assert.Single(res.Errors));
    }
}
