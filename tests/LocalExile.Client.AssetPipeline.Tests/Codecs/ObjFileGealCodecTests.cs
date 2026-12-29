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
        Assert.Throws<InvalidDataException>(() => GealAstCodec.Parse("f(});"));
        Assert.Throws<InvalidDataException>(() => GealAstCodec.Parse("f(]);"));
        Assert.Throws<InvalidDataException>(() => GealAstCodec.Parse("foo((,) { return; });"));
        Assert.Throws<InvalidDataException>(() => GealAstCodec.Parse("local 123 = 1;"));
        Assert.Throws<InvalidDataException>(() => GealAstCodec.Parse("a.123;"));
        Assert.Throws<InvalidDataException>(() => ObjFileCodec.ParseText("Base { key = \"val\""));
        Assert.Throws<InvalidDataException>(() => ObjFileCodec.ParseText("Base { } }"));

        // Excessive nesting depth must throw InvalidDataException instead of StackOverflowException.
        string deepGeal = new string('(', 200) + "1" + new string(')', 200) + ";";
        Assert.Throws<InvalidDataException>(() => GealAstCodec.Parse(deepGeal));
        string deepBlocks = string.Concat(Enumerable.Repeat("{ ", 200)) + string.Concat(Enumerable.Repeat("} ", 200));
        Assert.Throws<InvalidDataException>(() => GealAstCodec.Parse(deepBlocks));
        string deepObj = string.Concat(Enumerable.Repeat("A { ", 200)) + string.Concat(Enumerable.Repeat("} ", 200));
        Assert.Throws<InvalidDataException>(() => ObjFileCodec.ParseText(deepObj));
    }

    [Fact]
    public void Geal_FloatSuffixAndConstructedBinaryPrecedenceParens()
    {
        GealScript floatScript = GealAstCodec.Parse("local x = 1f;");
        GealLocalStatement local = Assert.IsType<GealLocalStatement>(Assert.Single(floatScript.Statements));
        Assert.IsType<GealFloatLiteral>(local.Value);

        // Constructed a * (b + c) and a - (b - c) must emit parentheses so precedence survives round-trip.
        var mulAdd = new GealBinaryExpression(
            "*",
            new GealNameExpression("a"),
            new GealBinaryExpression("+", new GealNameExpression("b"), new GealNameExpression("c")));
        var subSub = new GealBinaryExpression(
            "-",
            new GealNameExpression("a"),
            new GealBinaryExpression("-", new GealNameExpression("b"), new GealNameExpression("c")));

        string formatted = GealAstCodec.Format(new GealScript([new GealExprStatement(mulAdd), new GealExprStatement(subSub)]));
        Assert.Contains("a * (b + c);", formatted, StringComparison.Ordinal);
        Assert.Contains("a - (b - c);", formatted, StringComparison.Ordinal);

        GealScript reparsed = GealAstCodec.Parse(formatted);
        Assert.Equal(2, reparsed.Statements.Count);
        GealBinaryExpression reparsedMul = Assert.IsType<GealBinaryExpression>(
            Assert.IsType<GealExprStatement>(reparsed.Statements[0]).Value);
        Assert.Equal("*", reparsedMul.Op);
        Assert.IsType<GealParenExpression>(reparsedMul.Right);
    }

    [Fact]
    public void ObjFile_PreservesCommentsAroundDelimitersAndGuardsHeaderKeywords()
    {
        const string source = """
            Base /* before brace */ {
                key /* before eq */ = /* before val */ 1
                // trailing before close
            }
            """;

        ObjFileDocument doc = ObjFileCodec.ParseText(source);
        string formatted = ObjFileCodec.Format(doc);
        Assert.Contains("/* before brace */", formatted, StringComparison.Ordinal);
        Assert.Contains("/* before eq */", formatted, StringComparison.Ordinal);
        Assert.Contains("/* before val */", formatted, StringComparison.Ordinal);
        Assert.Contains("// trailing before close", formatted, StringComparison.Ordinal);

        // Quoted header keywords must not be parsed as header directives.
        ObjFileDocument quotedDoc = ObjFileCodec.ParseText("\"abstract\"\nBase { k = 1 }\n");
        Assert.False(quotedDoc.IsAbstract);
    }

    [Fact]
    public void ReviewRegressions_AttachedCommentsHeaderGuardsGealDepthPostfixDelimitersAndDanglingElse()
    {
        // ObjFileCodec: inline comment attached without whitespace must not expose '}' and truncate GEAL body.
        const string attachedCommentObj = """
            GEAL
            {
                on_spawn =
                {
                    local x = 1;//comment with }
                    PlayEffect("a", x);
                }
            }
            """;
        ObjFileDocument objDoc = ObjFileCodec.ParseText(attachedCommentObj);
        ObjSectionEntry gealSec = Assert.IsType<ObjSectionEntry>(Assert.Single(objDoc.Entries));
        ObjScriptEntry scriptEntry = Assert.IsType<ObjScriptEntry>(Assert.Single(gealSec.Entries));
        Assert.Equal(2, scriptEntry.Script.Statements.Count);
        Assert.Contains("PlayEffect", GealAstCodec.Format(scriptEntry.Script), StringComparison.Ordinal);
        Assert.Empty(ObjCodec.Validate(objDoc, "attached.ot"));

        // ObjFileCodec: 'abstract' / 'extends' followed by '=' or '{' must parse as entries, not header directives.
        ObjFileDocument abstractKv = ObjFileCodec.ParseText("abstract = true\n");
        Assert.False(abstractKv.IsAbstract);
        Assert.IsType<ObjKeyValueEntry>(Assert.Single(abstractKv.Entries));

        ObjFileDocument abstractSec = ObjFileCodec.ParseText("abstract { k = 1 }\n");
        Assert.False(abstractSec.IsAbstract);
        Assert.IsType<ObjSectionEntry>(Assert.Single(abstractSec.Entries));

        ObjFileDocument extendsKv = ObjFileCodec.ParseText("extends = \"foo\"\n");
        Assert.Empty(extendsKv.Extends);
        Assert.IsType<ObjKeyValueEntry>(Assert.Single(extendsKv.Entries));

        ObjFileDocument extendsSec = ObjFileCodec.ParseText("extends { k = 1 }\n");
        Assert.Empty(extendsSec.Extends);
        Assert.IsType<ObjSectionEntry>(Assert.Single(extendsSec.Entries));

        Assert.Throws<InvalidDataException>(() => ObjFileCodec.ParseText("extends\n"));
        Assert.Throws<InvalidDataException>(() => ObjFileCodec.ParseText("extends // comment\n"));

        // ObjFileCodec: comments between 'extends' and its parent path must be preserved and the target parsed.
        ObjFileDocument extendsBlockComment = ObjFileCodec.ParseText("extends /* comment */ \"Metadata/Base\"\n");
        Assert.Equal(["Metadata/Base"], extendsBlockComment.Extends);
        ObjCommentEntry blockCommentEntry = Assert.IsType<ObjCommentEntry>(Assert.Single(extendsBlockComment.Entries));
        Assert.Equal("/* comment */", blockCommentEntry.Text);

        ObjFileDocument extendsLineComment = ObjFileCodec.ParseText("extends // comment\n\"Metadata/Base\"\n");
        Assert.Equal(["Metadata/Base"], extendsLineComment.Extends);
        ObjCommentEntry lineCommentEntry = Assert.IsType<ObjCommentEntry>(Assert.Single(extendsLineComment.Entries));
        Assert.Equal("// comment", lineCommentEntry.Text);

        // GealAstCodec: MaxNestingDepth inside call arguments must throw instead of falling back to GealRawTokensExpression.
        string deepArg = "foo(" + new string('(', 200) + "1" + new string(')', 200) + ");";
        Assert.Throws<InvalidDataException>(() => GealAstCodec.Parse(deepArg));

        // GealAstCodec: >128 chained postfixes must throw during Parse instead of crashing Format/Validate.
        string deepMembers = "a" + string.Concat(Enumerable.Repeat(".b", 200)) + ";";
        string deepIndices = "a" + string.Concat(Enumerable.Repeat("[0]", 200)) + ";";
        string deepCalls = "a" + string.Concat(Enumerable.Repeat("()", 200)) + ";";
        Assert.Throws<InvalidDataException>(() => GealAstCodec.Parse(deepMembers));
        Assert.Throws<InvalidDataException>(() => GealAstCodec.Parse(deepIndices));
        Assert.Throws<InvalidDataException>(() => GealAstCodec.Parse(deepCalls));

        // GealAstCodec: >128 chained binary expressions must throw during Parse instead of crashing Format/Validate.
        string deepAdd = "a" + string.Concat(Enumerable.Repeat(" + b", 200)) + ";";
        string deepAnd = "a" + string.Concat(Enumerable.Repeat(" && b", 200)) + ";";
        Assert.Throws<InvalidDataException>(() => GealAstCodec.Parse(deepAdd));
        Assert.Throws<InvalidDataException>(() => GealAstCodec.Parse(deepAnd));

        // GealAstCodec: mismatched delimiters inside call arguments must throw.
        Assert.Throws<InvalidDataException>(() => GealAstCodec.Parse("foo(a(b], c);"));
        Assert.Throws<InvalidDataException>(() => GealAstCodec.Parse("foo(a[b), c);"));

        // GealAstCodec: dangling-else AST must brace inner 'if' so 'else' stays bound to outer 'if' on re-parse.
        var danglingElse = new GealScript(
        [
            new GealIfStatement(
                new GealNameExpression("a"),
                new GealIfStatement(
                    new GealNameExpression("b"),
                    new GealExprStatement(new GealNameExpression("c")),
                    Else: null),
                Else: new GealExprStatement(new GealNameExpression("d"))),
        ]);
        string formatted = GealAstCodec.Format(danglingElse);
        GealScript reparsed = GealAstCodec.Parse(formatted);
        GealIfStatement outerIf = Assert.IsType<GealIfStatement>(Assert.Single(reparsed.Statements));
        Assert.NotNull(outerIf.Else);
        GealBlockStatement wrappedThen = Assert.IsType<GealBlockStatement>(outerIf.Then);
        GealIfStatement innerIf = Assert.IsType<GealIfStatement>(Assert.Single(wrappedThen.Body));
        Assert.Null(innerIf.Else);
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
