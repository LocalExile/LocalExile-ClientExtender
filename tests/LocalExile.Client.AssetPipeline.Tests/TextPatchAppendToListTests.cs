using System.Text;
using LocalExile.Client.AssetPipeline.Text;
using Xunit;

namespace LocalExile.Client.AssetPipeline.Tests;

public sealed class TextPatchAppendToListTests
{
    private const string ActPath = "Metadata/Monsters/SkeletonSoldier/skeletonsoldier2.act";

    // Shaped like the stock 3.29.3d skeletonsoldier2.act (spacing, `;` placement and an alias as in the game file).
    private const string StockAct =
        "animated_object \"Metadata/Monsters/SkeletonSoldier/skeletonsoldier2.ao\"\r\n" +
        "{\r\n" +
        "\tIdle = \"idle\" ;\r\n" +
        "\tMelee = \"attack1, attack2\" ;\r\n" +
        "\tMeleeWithStep = \"attack1\";\r\n" +
        "\tOffMelee = \"attack2\";\r\n" +
        "\tDeath = \"death1_arm_dismember, death4,\" ;\r\n" +
        "\tTaunt = \"\";\r\n" +
        "\tPuncture = \"@Melee\";\r\n" +
        "\tRevive = \"delete\";\r\n" +
        "}\r\n" +
        "movement_speed 100\r\n";

    private static TextPatchOperation Append(string key, string items, int occurrence = 1, bool required = true) => new()
    {
        Kind = TextPatchOperationKind.AppendToList,
        Anchor = key,
        Content = items,
        Occurrence = occurrence,
        Required = required,
    };

    private static string Apply(params TextPatchOperation[] ops) => TextAssetPatcher.ApplyText(ActPath, StockAct, ops);

    [Fact]
    public void AppendsToThePoolAndLeavesEverythingElse()
    {
        string patched = Apply(Append("Melee", "zz_attack3:weight=2"));

        Assert.Equal(StockAct.Replace("\"attack1, attack2\"", "\"attack1, attack2, zz_attack3:weight=2\""), patched);
    }

    [Fact]
    public void MatchesTheWholeKeyAtTheStartOfALine()
    {
        // `MeleeWithStep` and `OffMelee` contain "Melee" but are other keys.
        string patched = Apply(Append("MeleeWithStep", "zz"), Append("OffMelee", "zz"));

        Assert.Contains("\tMeleeWithStep = \"attack1, zz\";", patched);
        Assert.Contains("\tOffMelee = \"attack2, zz\";", patched);
        Assert.Contains("\tMelee = \"attack1, attack2\" ;", patched);
    }

    [Fact]
    public void KeepsTheListsOwnSpelling()
    {
        string patched = Apply(Append("Death", "zz_death"), Append("Taunt", "a, b"));

        Assert.Contains("\tDeath = \"death1_arm_dismember, death4, zz_death\" ;", patched); // trailing comma reused
        Assert.Contains("\tTaunt = \"a, b\";", patched); // empty list
    }

    [Fact]
    public void SkipsItemsAlreadyInTheList()
    {
        string patched = Apply(Append("Melee", "attack2, zz, zz"), Append("Melee", "zz"));

        Assert.Contains("\tMelee = \"attack1, attack2, zz\" ;", patched);
    }

    [Fact]
    public void ComposesAcrossModsInModIdOrder()
    {
        TextAssetPatchDocument b = Doc("mod-b", Append("Melee", "b_attack"));
        TextAssetPatchDocument a = Doc("mod-a", Append("Melee", "a_attack, b_attack"));

        TextAssetPatchResult result = TextAssetPatcher.Apply(ActPath, Encode(StockAct), [b, a]);

        Assert.Contains("\tMelee = \"attack1, attack2, a_attack, b_attack\" ;\r\n", result.DecodedText);
        Assert.Equal(1, result.AppliedOperations); // mod-b's item was already there
        Assert.True(result.HasBom);
    }

    [Fact]
    public void ParsesTheCamelCaseKind()
    {
        TextAssetPatchDocument doc = TextAssetPatchDocument.Parse("""
        {
          "schemaVersion": 1,
          "modId": "pool-mod",
          "targetPath": "Metadata/Monsters/SkeletonSoldier/skeletonsoldier2.act",
          "operations": [ { "kind": "appendToList", "anchor": "Idle", "content": "emerge:weight=1000" } ]
        }
        """);

        Assert.Equal(TextPatchOperationKind.AppendToList, doc.Operations[0].Kind);
        Assert.Contains("\tIdle = \"idle, emerge:weight=1000\" ;", TextAssetPatcher.Apply(ActPath, Encode(StockAct), [doc]).DecodedText);
    }

    [Theory]
    [InlineData("""[ { "kind": 7, "anchor": "Idle", "content": "x" } ]""")]
    [InlineData("""[ { "kind": 7, "Kind": "Delete", "anchor": "base" } ]""")]
    [InlineData("""[ { "kind": "InsertAfter", "kind": "Delete", "anchor": "base", "content": "new" } ]""")]
    [InlineData("""[ { "kind": "InsertAfter, MergeBlock", "anchor": "base" } ]""")]
    [InlineData("""[ { "kind": "5", "anchor": "base" } ]""")]
    [InlineData("[ null ]")]
    [InlineData("null")]
    public void ParseRejectsOperationsThePatcherCannotApply(string operations)
    {
        string json = $$"""{ "schemaVersion": 1, "modId": "pool-mod", "targetPath": "Metadata/a.act", "operations": {{operations}} }""";

        Assert.Throws<InvalidDataException>(() => TextAssetPatchDocument.Parse(json));
    }

    [Fact]
    public void LoadFromFile_IsBoundedAndUsesStrictDecoding()
    {
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            const string json = """{ "schemaVersion": 1, "modId": "m", "targetPath": "Metadata/a.act", "operations": [] }""";
            string utf16Path = Path.Combine(dir, "utf16.textpatch.json");
            File.WriteAllText(utf16Path, json, new UnicodeEncoding(bigEndian: false, byteOrderMark: true));
            Assert.Equal("m", TextAssetPatchDocument.LoadFromFile(utf16Path).ModId);

            string malformedPath = Path.Combine(dir, "malformed.textpatch.json");
            File.WriteAllBytes(malformedPath, [0x7B, 0xFF, 0x7D]);
            var malformed = Assert.Throws<InvalidDataException>(() => TextAssetPatchDocument.LoadFromFile(malformedPath));
            Assert.Contains("malformed text encoding", malformed.Message);

            string oversizedPath = Path.Combine(dir, "oversized.textpatch.json");
            using (FileStream stream = File.Create(oversizedPath))
                stream.SetLength((16 * 1024 * 1024) + 1);
            var oversized = Assert.Throws<InvalidDataException>(() => TextAssetPatchDocument.LoadFromFile(oversizedPath));
            Assert.Contains("16 MiB", oversized.Message);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ParseRejectsDuplicateDocumentPropertiesCaseInsensitively()
    {
        const string json = """
        {
          "schemaVersion": 1,
          "modId": "pool-mod",
          "ModId": "other-mod",
          "targetPath": "Metadata/a.act",
          "operations": []
        }
        """;

        Assert.Throws<InvalidDataException>(() => TextAssetPatchDocument.Parse(json));
    }

    [Fact]
    public void ParseAcceptsSingleMixedCaseKeysAndValidNamedOrNumericKinds()
    {
        TextAssetPatchDocument doc = TextAssetPatchDocument.Parse("""
        {
          "SchemaVersion": 1,
          "ModId": "pool-mod",
          "TargetPath": "Metadata/a.act",
          "Operations": [
            { "Kind": "InsertAfter", "Anchor": "base", "Content": "a" },
            { "kind": "mergeBlock", "anchor": "base", "content": "b" },
            { "KIND": "DELETE", "ANCHOR": "base" },
            { "kind": 1, "anchor": "base", "content": "c" },
            { "kind": 4, "anchor": "base", "content": "d" },
            { "kind": 5, "anchor": "base" }
          ]
        }
        """);

        Assert.Equal(
            [
                TextPatchOperationKind.InsertAfter,
                TextPatchOperationKind.MergeBlock,
                TextPatchOperationKind.Delete,
                TextPatchOperationKind.InsertAfter,
                TextPatchOperationKind.MergeBlock,
                TextPatchOperationKind.Delete,
            ],
            doc.Operations.Select(op => op.Kind).ToArray());
    }

    [Theory]
    [InlineData("")]
    [InlineData("  \n")]
    public void ParseReportsAnEmptyPatchFileAsInvalidData(string json)
    {
        Assert.Throws<InvalidDataException>(() => TextAssetPatchDocument.Parse(json));
        Assert.Throws<InvalidDataException>(() => LocalExile.Client.AssetPipeline.Dat64.DatPatchDocument.Parse(json));
    }

    [Fact]
    public void ANewKeyGoesInWithMergeBlockThenTakesAppends()
    {
        // The docs send a key the file lacks to mergeBlock on the animated_object block.
        string patched = Apply(
            new TextPatchOperation { Kind = TextPatchOperationKind.MergeBlock, Anchor = "animated_object", Content = "\tTaunt2 = \"zz_taunt\";" },
            Append("Taunt2", "zz_taunt_b"));

        Assert.Contains("\tRevive = \"delete\";\r\n\tTaunt2 = \"zz_taunt, zz_taunt_b\";\r\n}\r\nmovement_speed 100", patched);
    }

    [Fact]
    public void OccurrencePicksTheNthAssignment()
    {
        const string twice = "a\n{\n\tRun = \"walk\";\n\tif x\n\tthen\n\t{\n\t\tRun = \"run\";\n\t}\n}\n";

        string patched = TextAssetPatcher.ApplyText(ActPath, twice, [Append("Run", "zz", occurrence: 2)]);

        Assert.Contains("\tRun = \"walk\";", patched);
        Assert.Contains("\t\tRun = \"run, zz\";", patched);
    }

    [Fact]
    public void BlockCommentsDoNotCountTowardsOccurrence()
    {
        const string text = "/*\nRun = \"unused\";\n*/\nRun = \"walk\";\n";
        string patched = TextAssetPatcher.ApplyText(ActPath, text, [Append("Run", "zz")]);
        Assert.Equal("/*\r\nRun = \"unused\";\r\n*/\r\nRun = \"walk, zz\";\r\n", patched);
    }

    [Fact]
    public void UnbalancedActIsRejected()
    {
        Assert.Throws<InvalidDataException>(() => TextAssetPatcher.ApplyText(ActPath, "{\nRun = \"walk\";", [Append("Run", "zz")]));
    }

    [Fact]
    public void MissingKeyFailsUnlessOptional()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Apply(Append("Charge", "zz")));
        Assert.Contains("Charge = \"...\"", ex.Message);

        Assert.Equal(StockAct, Apply(Append("Charge", "zz", required: false)));
        Assert.Throws<InvalidOperationException>(() => Apply(Append("Melee", "zz", occurrence: 2)));
    }

    [Theory]
    [InlineData("Puncture", "zz", "alias or a delete")]
    [InlineData("Revive", "zz", "alias or a delete")]
    [InlineData("Melee =", "zz", "anchor must be a key name")]
    [InlineData("Melee\n", "zz", "anchor must be a key name")]
    [InlineData("Melee", "a,\r\nb", "may not contain")]
    [InlineData("Taunt", "delete", "may not contain")]
    [InlineData("Melee", " , ", "lists no items")]
    [InlineData("Melee", "a\"b", "may not contain")]
    [InlineData("Melee", "a; b", "may not contain")]
    [InlineData("Melee", "@Idle", "may not contain")]
    public void RejectsWhatIsNotAPlainList(string key, string items, string error)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Apply(Append(key, items)));
        Assert.Contains(error, ex.Message);
    }

    /// <summary>
    /// With <c>LECE_STOCK_ACT</c> set to an extracted stock folder, appends to every plain list of every <c>.act</c> under
    /// it: each patch must change exactly that line and the file must still decode and balance.
    /// </summary>
    [Fact]
    public void EveryStockActListTakesAnAppend()
    {
        string? root = Environment.GetEnvironmentVariable("LECE_STOCK_ACT");
        if (string.IsNullOrEmpty(root))
        {
            return;
        }

        var assignment = new System.Text.RegularExpressions.Regex(
            @"^[ \t]*([A-Za-z_][A-Za-z0-9_]*)[ \t]*=[ \t]*""([^""\n]*)""", System.Text.RegularExpressions.RegexOptions.Multiline);
        int files = 0, appended = 0;
        foreach (string path in Directory.EnumerateFiles(root, "*.act", SearchOption.AllDirectories))
        {
            string stock = Encoding.Unicode.GetString(File.ReadAllBytes(path)).TrimStart('\uFEFF').Replace("\r\n", "\n");
            string[] stockLines = stock.Split('\n');
            files++;
            var seen = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (System.Text.RegularExpressions.Match m in assignment.Matches(stock))
            {
                string key = m.Groups[1].Value;
                int occurrence = seen[key] = seen.GetValueOrDefault(key) + 1;
                string value = m.Groups[2].Value;
                if (value.Contains('@') || value.Trim() == "delete")
                {
                    continue;
                }

                string[] lines = TextAssetPatcher.ApplyText(path, stock, [Append(key, "zz_probe", occurrence)]).Replace("\r\n", "\n").Split('\n');
                Assert.Equal(stockLines.Length, lines.Length);
                int changed = Enumerable.Range(0, lines.Length).Single(i => lines[i] != stockLines[i]);
                Assert.Equal(stock[..m.Groups[1].Index].Count(c => c == '\n'), changed); // the matched line
                Assert.Contains("zz_probe\"", lines[changed]);
                appended++;
            }
        }

        Assert.True(files > 0, $"no .act files under '{root}'");
        Console.WriteLine($"{files} stock .act files, {appended} lists appended to");
    }

    [Fact]
    public void KindStillWorksAsDictionaryKey()
    {
        var map = new Dictionary<TextPatchOperationKind, int> { [TextPatchOperationKind.Delete] = 1 };
        string json = System.Text.Json.JsonSerializer.Serialize(map);
        Assert.Equal("""{"Delete":1}""", json);
        Assert.Equal(map, System.Text.Json.JsonSerializer.Deserialize<Dictionary<TextPatchOperationKind, int>>(json));
    }

    private static TextAssetPatchDocument Doc(string modId, params TextPatchOperation[] ops) => new()
    {
        ModId = modId,
        TargetPath = ActPath,
        Operations = ops,
    };

    private static byte[] Encode(string text) => [0xFF, 0xFE, .. Encoding.Unicode.GetBytes(text)];
}
